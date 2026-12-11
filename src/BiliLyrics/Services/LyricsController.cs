using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using BiliLyrics.Models;

namespace BiliLyrics.Services;

public sealed record LyricsRenderState(
    LyricsStatus Status,
    bool ShouldShow,
    LyricLine? Current,
    LyricLine? Next,
    double Time,
    LyricsDisplayMode Mode);

public sealed class LyricsController : IDisposable
{
    private enum LoadState
    {
        None,
        Loading,
        Loaded,
        NoSubtitles,
        Error,
    }

    // 快速 Alt-Tab 经过客户端时不要把悬浮框闪掉；前台状态持续一小段时间才隐藏。
    private const long ForegroundGraceMs = 500;

    // “无歌词”后再自动重查的次数；外源瞬时失败不该让整首歌一直空着。
    private const int MaxNoResultRetries = 2;

    // 音频里最强的 RMS 起音多半是鼓/镲，人声感知起点比它稍晚；50ms 来自
    // 《心跳》的听感校准，只修正无字幕算法，不影响 AI 字幕时间。
    private const double VocalAttackLag = 0.05;

    private const string PlayerSnapshotJs = """
        (() => {
          try {
            const player = window.biliPlayer;
            if (!player) return JSON.stringify({ ok: false, reason: 'no-player' });
            const number = (getter) => { try { const value = Number(getter()); return Number.isFinite(value) ? value : 0; } catch (error) { return 0; } };
            const time = number(() => player.getCurrentTime());
            const duration = number(() => player.getDuration());
            let paused = true;
            try { paused = !!player.isPaused(); } catch (error) { }
            let rate = 1;
            try { rate = Number(player.getPlaybackRate ? player.getPlaybackRate() : 1) || 1; } catch (error) { }
            let preferred = null;
            try {
              const raw = localStorage.getItem('bpx_player_profile');
              if (raw) {
                const profile = JSON.parse(raw);
                preferred = profile && profile.subtitle ? profile.subtitle.preferred_language : null;
              }
            } catch (error) { }
            let manifest = null;
            try { manifest = player.getManifest ? player.getManifest() : null; } catch (error) { }
            const fromManifest = (key) => {
              const value = manifest ? manifest[key] : null;
              return value === null || value === undefined ? null : String(value);
            };
            const url = new URL(location.href);
            let cover = fromManifest('cover') || fromManifest('pic');
            if (!cover) {
              try {
                const og = document.querySelector('meta[property="og:image"]');
                if (og && og.content) cover = og.content;
              } catch (error) { }
            }
            return JSON.stringify({
              ok: true,
              t: time,
              d: duration,
              paused: paused,
              rate: rate,
              title: (document.title || '').slice(0, 300),
              cover: cover ? String(cover).slice(0, 500) : null,
              bvid: fromManifest('bvid') || url.searchParams.get('bvid'),
              aid: fromManifest('aid') || url.searchParams.get('aid'),
              cid: fromManifest('cid') || url.searchParams.get('cid'),
              pref: preferred
            });
          } catch (error) {
            return JSON.stringify({ ok: false, reason: String(error) });
          }
        })()
        """;

    private readonly BilibiliClientService _client;
    private readonly ConfigService _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private CdpSession? _session;
    private SubtitleService? _subtitleService;
    private Task? _loop;
    private bool _disposed;

    private LyricsStatus _status = LyricsStatus.NotConnected;
    private List<LyricLine> _lines = new();
    private string? _videoKey;
    private string? _prefKey;
    private string? _rawTitle;
    private string? _songTitle;
    private string? _artist;
    private string? _coverUrl;
    private LyricsSourceKind _sourceKind = LyricsSourceKind.None;
    private int _consensusSourceCount;
    private volatile LoadState _loadState = LoadState.None;
    private int _loadAttempts;
    private int _noResultAttempts;
    private DateTime _nextLoadAt = DateTime.MinValue;

    private CancellationTokenSource? _calibrationCts;
    private int _calibrationGeneration;

    private double _sampleTime;
    private double _duration;
    private double _rate = 1;
    private bool _paused = true;
    private long _sampleAt;
    private bool _hasSample;
    private bool _clientForeground;
    private long _foregroundPendingAt;
    private int _snapshotFailures;

    private volatile bool _mainWindowVisible;
    private volatile bool _adjusting;
    private volatile bool _manualHidden;

    public LyricsController(BilibiliClientService client, ConfigService config)
    {
        _client = client;
        _config = config;
    }

    public event Action<LyricsStatus>? StatusChanged;

    public event Action<NowPlayingInfo>? NowPlayingChanged;

    public bool ManualHidden
    {
        get => _manualHidden;
        set
        {
            if (_manualHidden == value) return;
            _manualHidden = value;
            if (value && !_adjusting)
            {
                SetStatus(LyricsStatus.HiddenManually);
            }
            NotifyNowPlayingChanged();
        }
    }

    public LyricsStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public bool IsAdjusting
    {
        get => _adjusting;
        set
        {
            if (_adjusting == value)
            {
                return;
            }

            _adjusting = value;
            if (value)
            {
                SetStatus(LyricsStatus.Adjusting);
            }
        }
    }

    public bool MainWindowVisible
    {
        get => _mainWindowVisible;
        set => _mainWindowVisible = value;
    }

    public void Start()
    {
        if (_loop != null)
        {
            return;
        }

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public static LyricsDisplayMode ParseMode(string? mode)
    {
        if (string.Equals(mode, "single", StringComparison.OrdinalIgnoreCase))
        {
            return LyricsDisplayMode.SingleLine;
        }

        if (string.Equals(mode, "karaoke", StringComparison.OrdinalIgnoreCase))
        {
            return LyricsDisplayMode.Karaoke;
        }

        return LyricsDisplayMode.DoubleLine;
    }

    public int GetActiveOffsetMs(out bool isCustomForVideo)
    {
        string? videoKey;
        lock (_gate)
        {
            videoKey = _videoKey;
        }

        if (!string.IsNullOrWhiteSpace(videoKey)
            && _config.Config.VideoOffsets != null
            && _config.Config.VideoOffsets.TryGetValue(videoKey, out var custom))
        {
            isCustomForVideo = true;
            return custom;
        }

        isCustomForVideo = false;
        return _config.Config.TimeOffsetMs;
    }

    public void SetCurrentVideoOffsetMs(int offsetMs)
    {
        offsetMs = Math.Clamp(offsetMs, -5000, 5000);
        string? videoKey;
        lock (_gate)
        {
            videoKey = _videoKey;
        }

        if (!string.IsNullOrWhiteSpace(videoKey))
        {
            _config.Config.VideoOffsets ??= new Dictionary<string, int>(StringComparer.Ordinal);
            _config.Config.VideoOffsets[videoKey] = offsetMs;
            TrimVideoOffsetsIfNeeded();
        }
        else
        {
            _config.Config.TimeOffsetMs = offsetMs;
        }

        _config.Save();
        NotifyNowPlayingChanged();
    }

    public void SetGlobalOffsetMs(int offsetMs)
    {
        offsetMs = Math.Clamp(offsetMs, -5000, 5000);
        _config.Config.TimeOffsetMs = offsetMs;
        string? videoKey;
        lock (_gate)
        {
            videoKey = _videoKey;
        }

        if (!string.IsNullOrWhiteSpace(videoKey) && _config.Config.VideoOffsets != null)
        {
            _config.Config.VideoOffsets.Remove(videoKey);
        }

        _config.Save();
        NotifyNowPlayingChanged();
    }

    public void ResetCurrentOffset()
    {
        string? videoKey;
        lock (_gate)
        {
            videoKey = _videoKey;
        }

        if (!string.IsNullOrWhiteSpace(videoKey)
            && _config.Config.VideoOffsets != null
            && _config.Config.VideoOffsets.Remove(videoKey))
        {
            _config.Save();
            NotifyNowPlayingChanged();
            return;
        }

        _config.Config.TimeOffsetMs = 0;
        _config.Save();
        NotifyNowPlayingChanged();
    }

    public int NudgeOffsetMs(int deltaMs)
    {
        var current = GetActiveOffsetMs(out _);
        var next = Math.Clamp(current + deltaMs, -5000, 5000);
        SetCurrentVideoOffsetMs(next);
        return next;
    }

    private void TrimVideoOffsetsIfNeeded()
    {
        var map = _config.Config.VideoOffsets;
        if (map == null || map.Count <= 200)
        {
            return;
        }

        foreach (var key in map.Keys.Take(map.Count - 200).ToList())
        {
            map.Remove(key);
        }
    }

    public NowPlayingInfo GetNowPlaying()
    {
        string? videoKey;
        string? rawTitle;
        string? songTitle;
        string? artist;
        string? coverUrl;
        LyricsSourceKind sourceKind;
        int sourceCount;
        double sampleTime;
        double duration;
        double rate;
        bool paused;
        bool hasSample;
        long sampleAt;

        lock (_gate)
        {
            videoKey = _videoKey;
            rawTitle = _rawTitle;
            songTitle = _songTitle;
            artist = _artist;
            coverUrl = _coverUrl;
            sourceKind = _sourceKind;
            sourceCount = _consensusSourceCount;
            sampleTime = _sampleTime;
            duration = _duration;
            rate = _rate;
            paused = _paused;
            hasSample = _hasSample;
            sampleAt = _sampleAt;
        }

        var now = paused || !hasSample
            ? sampleTime
            : sampleTime + Stopwatch.GetElapsedTime(sampleAt).TotalSeconds * (rate > 0 ? rate : 1);
        if (duration > 0)
        {
            now = Math.Clamp(now, 0, duration);
        }

        var activeOffset = GetActiveOffsetMs(out var isCustom);
        return new NowPlayingInfo(
            videoKey,
            rawTitle,
            songTitle,
            artist,
            coverUrl,
            sourceKind,
            sourceCount,
            now,
            duration,
            paused,
            !string.IsNullOrWhiteSpace(videoKey) && hasSample,
            isCustom,
            activeOffset);
    }

    private void NotifyNowPlayingChanged()
    {
        NowPlayingChanged?.Invoke(GetNowPlaying());
    }

    public LyricsRenderState GetRenderState()
    {
        LyricsStatus status;
        List<LyricLine> lines;
        double sampleTime;
        double duration;
        double rate;
        bool paused;
        bool hasSample;
        bool foreground;
        long sampleAt;

        lock (_gate)
        {
            status = _status;
            lines = _lines;
            sampleTime = _sampleTime;
            duration = _duration;
            rate = _rate;
            paused = _paused;
            hasSample = _hasSample;
            foreground = _clientForeground;
            sampleAt = _sampleAt;
        }

        var adjusting = _adjusting;
        var manualHidden = _manualHidden;
        var now = paused || !hasSample
            ? sampleTime
            : sampleTime + Stopwatch.GetElapsedTime(sampleAt).TotalSeconds * (rate > 0 ? rate : 1);

        var activeOffsetMs = GetActiveOffsetMs(out _);
        var timeline = now + activeOffsetMs / 1000.0;
        if (duration > 0)
        {
            timeline = Math.Min(timeline, duration);
        }

        LyricLine? current = null;
        LyricLine? next = null;
        if (lines.Count > 0)
        {
            var index = FindIndex(lines, timeline);
            if (index >= 0)
            {
                current = lines[index];
                if (index + 1 < lines.Count)
                {
                    next = lines[index + 1];
                }
            }
            else
            {
                next = lines[0];
            }
        }

        var shouldShow = adjusting
            || (status == LyricsStatus.Showing
                && current != null
                && !paused
                && !foreground
                && !manualHidden);

        return new LyricsRenderState(
            status,
            shouldShow,
            current,
            next,
            timeline,
            ParseMode(_config.Config.DisplayMode));
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var delay = 300;
            try
            {
                var client = _client.Current;
                if (client.State != ClientState.Connected || client.DebugPort <= 0)
                {
                    ResetSession();
                    ResetVideo();
                    ResetPlayback();
                    SetStatus(LyricsStatus.NotConnected);
                    delay = 1000;
                }
                else
                {
                    delay = await StepAsync(client.DebugPort, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                delay = 800;
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<int> StepAsync(int port, CancellationToken cancellationToken)
    {
        var foreground = IsClientForeground();
        lock (_gate)
        {
            if (foreground)
            {
                if (!_clientForeground)
                {
                    if (_foregroundPendingAt == 0)
                    {
                        _foregroundPendingAt = Environment.TickCount64;
                    }
                    else if (Environment.TickCount64 - _foregroundPendingAt >= ForegroundGraceMs)
                    {
                        _clientForeground = true;
                        _foregroundPendingAt = 0;
                    }
                }
            }
            else
            {
                _clientForeground = false;
                _foregroundPendingAt = 0;
            }
        }

        if (_session == null || _session.Port != port)
        {
            ResetSession();
            _session = await CdpSession.ConnectAsync(port, cancellationToken).ConfigureAwait(false);
            if (_session == null)
            {
                ResetVideo();
                ResetPlayback();
                SetStatus(LyricsStatus.WaitingForPlayer);
                return 1000;
            }

            _subtitleService = new SubtitleService(_session);
        }

        PlayerInfo info;
        try
        {
            var raw = await _session.EvaluateAsync(PlayerSnapshotJs, 2000, cancellationToken).ConfigureAwait(false);
            var parsed = PlayerInfo.TryParse(raw);
            if (parsed == null)
            {
                throw new InvalidOperationException("无法识别播放信息。");
            }

            info = parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _snapshotFailures++;
            if (_snapshotFailures >= 3)
            {
                ResetSession();
                ResetVideo();
                ResetPlayback();
                SetStatus(LyricsStatus.WaitingForPlayer);
            }

            return 600;
        }

        _snapshotFailures = 0;

        if (!info.Ok
            || (string.IsNullOrWhiteSpace(info.Bvid) && string.IsNullOrWhiteSpace(info.Aid))
            || string.IsNullOrWhiteSpace(info.Cid))
        {
            ResetVideo();
            ResetPlayback();
            SetStatus(LyricsStatus.WaitingForPlayer);
            return 700;
        }

        var ended = info.Duration > 0 && info.Time >= info.Duration - 0.35;
        lock (_gate)
        {
            _sampleTime = info.Time;
            _duration = info.Duration;
            _rate = info.Rate > 0 ? info.Rate : 1;
            _paused = info.Paused;
            _sampleAt = Stopwatch.GetTimestamp();
            _hasSample = true;
        }

        var videoParam = string.IsNullOrWhiteSpace(info.Bvid) ? "aid" : "bvid";
        var videoId = string.IsNullOrWhiteSpace(info.Bvid) ? info.Aid! : info.Bvid!;
        var key = videoId + "|" + info.Cid;
        var pref = info.Pref ?? "";

        if (!string.Equals(key, _videoKey, StringComparison.Ordinal)
            || !string.Equals(pref, _prefKey, StringComparison.Ordinal))
        {
            ResetVideo();
            var parsedQuery = SongQuery.Parse(info.Title);
            lock (_gate)
            {
                _videoKey = key;
                _prefKey = pref;
                _rawTitle = parsedQuery?.CleanTitle ?? info.Title;
                _songTitle = parsedQuery?.SongTitles.FirstOrDefault();
                _artist = parsedQuery?.Artists.FirstOrDefault();
                _coverUrl = NormalizeCoverUrl(info.Cover);
            }

            _loadState = LoadState.Loading;
            _nextLoadAt = DateTime.MinValue;
            SetStatus(LyricsStatus.Loading);
            NotifyNowPlayingChanged();
        }
        else if (!string.IsNullOrWhiteSpace(info.Cover))
        {
            var normalizedCover = NormalizeCoverUrl(info.Cover);
            var coverUpdated = false;
            lock (_gate)
            {
                if (string.IsNullOrWhiteSpace(_coverUrl) && !string.IsNullOrWhiteSpace(normalizedCover))
                {
                    _coverUrl = normalizedCover;
                    coverUpdated = true;
                }
            }

            if (coverUpdated)
            {
                NotifyNowPlayingChanged();
            }
        }

        if ((_loadState == LoadState.Loading && DateTime.UtcNow >= _nextLoadAt)
            || (_loadState == LoadState.Error && DateTime.UtcNow >= _nextLoadAt)
            || (_loadState == LoadState.NoSubtitles && DateTime.UtcNow >= _nextLoadAt))
        {
            await LoadSubtitlesAsync(videoParam, videoId, info.Cid!, pref, info.Title, info.Duration, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_adjusting)
        {
            SetStatus(LyricsStatus.Adjusting);
            return 200;
        }

        switch (_loadState)
        {
            case LoadState.None:
            case LoadState.Loading:
                SetStatus(LyricsStatus.Loading);
                return 300;
            case LoadState.NoSubtitles:
                SetStatus(LyricsStatus.NoSubtitles);
                return 500;
            case LoadState.Error:
                SetStatus(LyricsStatus.SubtitleError);
                return 500;
        }

        if (ended)
        {
            SetStatus(LyricsStatus.Ended);
            return 500;
        }

        if (info.Paused)
        {
            SetStatus(LyricsStatus.Paused);
            return 500;
        }

        if (_clientForeground)
        {
            SetStatus(LyricsStatus.ClientForeground);
            return 250;
        }

        if (_manualHidden)
        {
            SetStatus(LyricsStatus.HiddenManually);
            return 250;
        }

        var adjusted = info.Time + GetActiveOffsetMs(out _) / 1000.0;
        SetStatus(CurrentLineAt(adjusted) != null ? LyricsStatus.Showing : LyricsStatus.WaitingForLyrics);
        return 180;
    }

    private async Task LoadSubtitlesAsync(
        string videoParam,
        string videoId,
        string cid,
        string preferredLanguage,
        string? documentTitle,
        double duration,
        CancellationToken cancellationToken)
    {
        _loadState = LoadState.Loading;
        _nextLoadAt = DateTime.MaxValue;

        var service = _subtitleService;
        if (service == null)
        {
            _loadState = LoadState.None;
            return;
        }

        try
        {
            var tracks = await service.FetchTracksAsync(videoParam, videoId, cid, cancellationToken)
                .ConfigureAwait(false);
            var track = SubtitleService.Select(tracks, preferredLanguage);
            if (track == null)
            {
                StartFallbackLookup(videoId + "|" + cid, documentTitle, videoParam, videoId, cid, duration);
                return;
            }

            var lines = await service.FetchLinesAsync(track.Url, cancellationToken).ConfigureAwait(false);
            if (lines.Count == 0)
            {
                StartFallbackLookup(videoId + "|" + cid, documentTitle, videoParam, videoId, cid, duration);
                return;
            }

            var snapshot = lines.ToList();
            _loadState = LoadState.Loaded;
            _loadAttempts = 0;
            _nextLoadAt = DateTime.MinValue;

            if (track.IsAi)
            {
                // AI 字幕只提供时间，文字要等外源官方歌词校准；校准完成前不上屏。
                StartCalibration(videoId + "|" + cid, documentTitle, snapshot);
                return;
            }

            lock (_gate)
            {
                _lines = snapshot;
                _sourceKind = LyricsSourceKind.CcSubtitle;
                _consensusSourceCount = 0;
                _noResultAttempts = 0;
            }
            NotifyNowPlayingChanged();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _loadAttempts++;
            if (_loadAttempts >= 3)
            {
                _loadState = LoadState.Error;
                _nextLoadAt = DateTime.UtcNow.AddSeconds(15);
                SetStatus(LyricsStatus.SubtitleError);
            }
            else
            {
                _loadState = LoadState.Loading;
                _nextLoadAt = DateTime.UtcNow.AddSeconds(_loadAttempts);
                SetStatus(LyricsStatus.Loading);
            }
        }
    }

    private void StartFallbackLookup(
        string videoKey,
        string? documentTitle,
        string videoParam,
        string videoId,
        string cid,
        double duration)
    {
        var service = _subtitleService;
        if (string.IsNullOrWhiteSpace(documentTitle) || service == null)
        {
            _loadState = LoadState.NoSubtitles;
            _loadAttempts = 0;
            ScheduleNoResultRetry();
            SetStatus(LyricsStatus.NoSubtitles);
            return;
        }

        try { _calibrationCts?.Cancel(); } catch { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _calibrationCts = cts;
        var generation = Interlocked.Increment(ref _calibrationGeneration);

        _loadState = LoadState.Loading;
        _nextLoadAt = DateTime.MaxValue;
        SetStatus(LyricsStatus.Loading);

        _ = Task.Run(async () =>
        {
            try
            {
                var consensus = await OnlineLyricsCalibrator
                    .FetchConsensusAsync(videoKey, documentTitle, cts.Token)
                    .ConfigureAwait(false);
                if (consensus == null || cts.IsCancellationRequested)
                {
#if DEBUG
                    DebugCalibration("fallback no-result title=" + documentTitle);
#endif
                    CompleteFallbackFailure(generation);
                    return;
                }

                var shift = 0.0;
                var shiftSource = "none";
                var shiftConfidence = "none";
                var audioDuration = double.NaN;
                var onset = double.NaN;
                var leadPeak = double.NaN;
                var attackTime = double.NaN;
                var zeroTimeline = OnlineLyricsCalibrator.BuildTimelineFromConsensus(consensus, 0);
                var firstLineTime = zeroTimeline.Count > 0 ? zeroTimeline[0].From : 0.0;
                if (duration > 0 && duration <= 900)
                {
                    try
                    {
                        var probe = await service
                            .ProbeSongAudioAsync(videoParam, videoId, cid, duration, firstLineTime, cts.Token)
                            .ConfigureAwait(false);
                        audioDuration = probe.Duration;
                        onset = probe.Onset;
                        leadPeak = probe.LeadPeak;
                        attackTime = probe.AttackTime;
                        var estimate = SongStartEstimator.Estimate(
                            audioDuration,
                            consensus.Duration,
                            onset,
                            leadPeak);
                        shift = estimate.Shift;
                        shiftSource = estimate.Source;
                        shiftConfidence = estimate.Confidence;

                        // 有声点标记的是第一个可听帧，官方音轨开头可能还有
                        // 极短的弱起；用首句人声起音做锚点，可以把这段残差修掉。
                        if (estimate.Source == "onset"
                            && firstLineTime > 0
                            && double.IsFinite(attackTime))
                        {
                            var refined = attackTime - firstLineTime;
                            if (refined >= 0
                                && refined <= 12.5
                                && Math.Abs(refined - estimate.Shift) <= 0.5)
                            {
                                shift = refined + VocalAttackLag;
                                shiftSource = "attack";
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }

                var timeline = OnlineLyricsCalibrator.BuildTimelineFromConsensus(consensus, shift);
                if (timeline.Count < 3)
                {
                    CompleteFallbackFailure(generation);
                    return;
                }

                lock (_gate)
                {
                    if (generation != Volatile.Read(ref _calibrationGeneration)
                        || _loadState != LoadState.Loading)
                    {
                        return;
                    }

                    _lines = timeline;
                    _sourceKind = LyricsSourceKind.OnlineConsensus;
                    _consensusSourceCount = consensus.Sources.Count;
                    if (!string.IsNullOrWhiteSpace(consensus.Title))
                    {
                        _songTitle = consensus.Title;
                    }
                    _loadState = LoadState.Loaded;
                    _loadAttempts = 0;
                    _noResultAttempts = 0;
                }
                NotifyNowPlayingChanged();

#if DEBUG
                DebugCalibration(
                    $"fallback cache={(consensus.FromCache ? "hit" : "miss")} "
                    + $"sources={string.Join(",", consensus.Sources)} "
                    + $"timeline={timeline.Count} "
                    + $"shift={shift:+0.00;-0.00;0.00} via={shiftSource} "
                    + $"confidence={shiftConfidence} "
                    + $"audio={(double.IsNaN(audioDuration) ? "na" : audioDuration.ToString("F2"))} "
                    + $"track={(consensus.Duration > 0 ? consensus.Duration.ToString("F2") : "na")} "
                    + $"onset={(double.IsNaN(onset) ? "na" : onset.ToString("+0.00;-0.00;0.00"))} "
                    + $"lead={(double.IsNaN(leadPeak) ? "na" : leadPeak.ToString("F4"))} "
                    + $"attack={(double.IsNaN(attackTime) ? "na" : attackTime.ToString("F2"))} "
                    + $"first={(firstLineTime > 0 ? firstLineTime.ToString("F2") : "na")} "
                    + $"title={consensus.Title}");
#endif
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                CompleteFallbackFailure(generation);
            }
            finally
            {
                Interlocked.CompareExchange(ref _calibrationCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private void CompleteFallbackFailure(int generation)
    {
        var failed = false;
        lock (_gate)
        {
            if (generation == Volatile.Read(ref _calibrationGeneration)
                && _loadState == LoadState.Loading)
            {
                _loadState = LoadState.NoSubtitles;
                failed = true;
            }
        }

        if (failed)
        {
            ScheduleNoResultRetry();
            SetStatus(LyricsStatus.NoSubtitles);
        }
    }

    private void CompleteCalibrationFailure(int generation)
    {
        var failed = false;
        lock (_gate)
        {
            if (generation == Volatile.Read(ref _calibrationGeneration)
                && _loadState == LoadState.Loaded)
            {
                _loadState = LoadState.NoSubtitles;
                failed = true;
            }
        }

        if (failed)
        {
            ScheduleNoResultRetry();
            SetStatus(LyricsStatus.NoSubtitles);
        }
    }

    // 外源瞬时失败（限流、断网）不该让整首歌卡在“无歌词”：
    // 失败后隔 10s、30s 各重查一次，仍失败才放弃；换视频时计数清零。
    private void ScheduleNoResultRetry()
    {
        _noResultAttempts++;
        _nextLoadAt = _noResultAttempts <= MaxNoResultRetries
            ? DateTime.UtcNow.AddSeconds(_noResultAttempts == 1 ? 10 : 30)
            : DateTime.MaxValue;
    }

    private void StartCalibration(string? videoKey, string? documentTitle, List<LyricLine> lines)
    {
        if (string.IsNullOrWhiteSpace(documentTitle) || lines.Count < 3)
        {
            return;
        }

        try { _calibrationCts?.Cancel(); } catch { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _calibrationCts = cts;
        var generation = Interlocked.Increment(ref _calibrationGeneration);

        _ = Task.Run(async () =>
        {
            try
            {
                // 在线检索可能瞬时失败（限流、断网），失败后短暂等待再重试；
                // 校准完成前不显示未经外源校正的 AI 识别原文。
                const int maxAttempts = 3;
                CalibrationResult? result = null;
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    result = await OnlineLyricsCalibrator
                        .CalibrateAsync(videoKey, documentTitle, lines, cts.Token)
                        .ConfigureAwait(false);
                    if (result != null || cts.IsCancellationRequested || attempt == maxAttempts)
                    {
                        break;
                    }

                    var current = false;
                    lock (_gate)
                    {
                        current = generation == Volatile.Read(ref _calibrationGeneration)
                            && _loadState == LoadState.Loaded;
                    }

                    if (!current)
                    {
                        return;
                    }

                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 5 : 15), cts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                if (result == null
                    || (result.Replacements.Count == 0 && result.Timeline == null)
                    || cts.IsCancellationRequested)
                {
#if DEBUG
                    DebugCalibration("no-result title=" + documentTitle);
#endif
                    CompleteCalibrationFailure(generation);
                    return;
                }

                lock (_gate)
                {
                    if (generation != Volatile.Read(ref _calibrationGeneration)
                        || _loadState != LoadState.Loaded)
                    {
                        return;
                    }

                    List<LyricLine> updated;
                    if (result.Timeline != null)
                    {
                        updated = result.Timeline.ToList();
                    }
                    else
                    {
                        updated = new List<LyricLine>(lines.Count);
                        for (var i = 0; i < lines.Count; i++)
                        {
                            if (!result.Replacements.TryGetValue(i, out var parts))
                            {
                                updated.Add(lines[i]);
                                continue;
                            }

                            foreach (var part in parts)
                            {
                                if (string.IsNullOrWhiteSpace(part.Text))
                                {
                                    continue;
                                }

                                updated.Add(new LyricLine(
                                    part.From ?? lines[i].From,
                                    part.To ?? lines[i].To,
                                    part.Text));
                            }
                        }
                    }

                    _lines = updated;
                    _sourceKind = LyricsSourceKind.OnlineConsensus;
                    _consensusSourceCount = result.Sources.Count;
                    if (!string.IsNullOrWhiteSpace(result.LyricTitle))
                    {
                        _songTitle = result.LyricTitle;
                    }
                    _noResultAttempts = 0;
                }
                NotifyNowPlayingChanged();

#if DEBUG
                DebugCalibration(
                    $"{(result.Timeline != null ? "timeline" : "applied")} "
                    + $"cache={(result.FromCache ? "hit" : "miss")} "
                    + $"overall={result.OverallSimilarity:F4} "
                    + $"aligned={result.AlignedLines}/{result.TotalLines} "
                    + $"sources={string.Join(",", result.Sources)} "
                    + $"corrections={result.Corrections.Count} "
                    + $"dropped={result.Replacements.Count(pair => pair.Value.Count == 0)} "
                    + (result.Timeline != null
                        ? $"timeline={result.Timeline.Count} shift={result.TimelineShift:+0.00;-0.00;0.00} "
                        : "")
                    + $"title={result.LyricTitle}");
#endif
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // 外源歌词拿不到时宁可不显示，也不显示未经校正的 AI 识别文本。
                CompleteCalibrationFailure(generation);
            }
            finally
            {
                Interlocked.CompareExchange(ref _calibrationCts, null, cts);
                cts.Dispose();
            }
        });
    }

#if DEBUG
    private static void DebugCalibration(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.AppendAllText(
                AppPaths.CalibrationLogPath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }
#endif

    private LyricLine? CurrentLineAt(double time)
    {
        List<LyricLine> lines;
        lock (_gate)
        {
            lines = _lines;
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var index = FindIndex(lines, time);
        return index >= 0 ? lines[index] : null;
    }

    private static int FindIndex(List<LyricLine> lines, double time)
    {
        var low = 0;
        var high = lines.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (lines[mid].From <= time)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private bool IsClientForeground()
    {
        var processId = NativeMethods.GetForegroundProcessId();
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName;
            if (string.Equals(name, "哔哩哔哩", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var exePath = _client.ExePath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var stem = Path.GetFileNameWithoutExtension(exePath);
                if (!string.IsNullOrWhiteSpace(stem)
                    && string.Equals(name, stem, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private void SetStatus(LyricsStatus status)
    {
        if (_adjusting)
        {
            status = LyricsStatus.Adjusting;
        }

        bool changed;
        lock (_gate)
        {
            changed = _status != status;
            if (changed)
            {
                _status = status;
            }
        }

        if (changed)
        {
            StatusChanged?.Invoke(status);
        }
    }

    private void ResetSession()
    {
        _session?.Dispose();
        _session = null;
        _subtitleService = null;
        _snapshotFailures = 0;
    }

    private void ResetVideo()
    {
        Interlocked.Increment(ref _calibrationGeneration);
        try { _calibrationCts?.Cancel(); } catch { }

        lock (_gate)
        {
            _lines = new List<LyricLine>();
            _videoKey = null;
            _prefKey = null;
            _rawTitle = null;
            _songTitle = null;
            _artist = null;
            _coverUrl = null;
            _sourceKind = LyricsSourceKind.None;
            _consensusSourceCount = 0;
        }

        _loadState = LoadState.None;
        _loadAttempts = 0;
        _noResultAttempts = 0;
        _nextLoadAt = DateTime.MinValue;
        NotifyNowPlayingChanged();
    }

    private void ResetPlayback()
    {
        lock (_gate)
        {
            _hasSample = false;
            _sampleTime = 0;
            _duration = 0;
            _paused = true;
            _rate = 1;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _cts.Cancel(); } catch { }
        ResetSession();
        try { _loop?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _cts.Dispose();
    }

    private static string? NormalizeCoverUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + trimmed;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed[7..];
        }

        return trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? trimmed : null;
    }

    private sealed record PlayerInfo(
        bool Ok,
        double Time,
        double Duration,
        bool Paused,
        double Rate,
        string? Title,
        string? Cover,
        string? Bvid,
        string? Aid,
        string? Cid,
        string? Pref)
    {
        public static PlayerInfo? TryParse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == JsonValueKind.True;
                if (!ok)
                {
                    return new PlayerInfo(false, 0, 0, true, 1, null, null, null, null, null, null);
                }

                return new PlayerInfo(
                    true,
                    GetDouble(root, "t"),
                    GetDouble(root, "d"),
                    root.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True,
                    GetDouble(root, "rate"),
                    GetString(root, "title"),
                    GetString(root, "cover"),
                    GetString(root, "bvid"),
                    GetString(root, "aid"),
                    GetString(root, "cid"),
                    GetString(root, "pref"));
            }
            catch
            {
                return null;
            }
        }

        private static string? GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static double GetDouble(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return 0;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return 0;
        }
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        public static int GetForegroundProcessId()
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero)
            {
                return 0;
            }

            GetWindowThreadProcessId(handle, out var processId);
            return unchecked((int)processId);
        }
    }
}
