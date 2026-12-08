using System.Text.Json;
using BiliLyrics.Models;

namespace BiliLyrics.Services;

public sealed record SubtitleTrack(string Lan, string LanDoc, string Url, bool IsAi);

public sealed record SongAudioProbe(
    double Duration,
    double Onset,
    double LeadPeak = double.NaN,
    double AttackTime = double.NaN)
{
    public static readonly SongAudioProbe None = new(double.NaN, double.NaN, double.NaN, double.NaN);
}

public sealed class SubtitleService
{
    private static readonly object KeyLock = new();
    private static string? _imgKey;
    private static string? _subKey;
    private static DateTime _keysExpireAt;

    private readonly CdpSession _session;

    public SubtitleService(CdpSession session)
    {
        _session = session;
    }

    public async Task<IReadOnlyList<SubtitleTrack>> FetchTracksAsync(
        string videoParam,
        string videoId,
        string cid,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (imgKey, subKey) = await GetKeysAsync(attempt > 0, cancellationToken).ConfigureAwait(false);
            var parameters = new Dictionary<string, string>
            {
                [videoParam] = videoId,
                ["cid"] = cid,
                ["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            };

            var url = "https://api.bilibili.com/x/player/wbi/v2?" + WbiSigner.Sign(parameters, imgKey, subKey);
            try
            {
                var text = await FetchTextAsync(url, includeCredentials: true, 15000, cancellationToken)
                    .ConfigureAwait(false);
                var tracks = ParseTracks(text);
                if (tracks == null)
                {
                    throw new InvalidOperationException("字幕接口返回了无法识别的数据。");
                }

                return tracks;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                InvalidateKeys();
            }
        }

        throw lastError ?? new InvalidOperationException("无法读取字幕信息。");
    }

    public async Task<IReadOnlyList<LyricLine>> FetchLinesAsync(string url, CancellationToken cancellationToken)
    {
        var text = await FetchTextAsync(url, includeCredentials: false, 15000, cancellationToken)
            .ConfigureAwait(false);

        using var document = JsonDocument.Parse(text);
        var lines = new List<LyricLine>();
        if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Array)
        {
            return lines;
        }

        foreach (var item in body.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var content = GetString(item, "content");
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var from = GetDouble(item, "from");
            var to = GetDouble(item, "to");
            if (double.IsNaN(from) || double.IsInfinity(from))
            {
                continue;
            }

            if (double.IsNaN(to) || double.IsInfinity(to) || to <= from)
            {
                to = from + 0.8;
            }

            content = content.Replace('\r', ' ').Replace('\n', ' ').Trim();
            content = TrimMusicNotes(content);
            if (content.Length == 0)
            {
                continue;
            }

            lines.Add(new LyricLine(from, to, content));
        }

        return lines.OrderBy(line => line.From).ThenBy(line => line.To).ToList();
    }

    public async Task<SongAudioProbe> ProbeSongAudioAsync(
        string videoParam,
        string videoId,
        string cid,
        double duration,
        double anchorLineTime,
        CancellationToken cancellationToken)
    {
        if (duration <= 0 || duration > 900)
        {
            return SongAudioProbe.None;
        }

        var (imgKey, subKey) = await GetKeysAsync(false, cancellationToken).ConfigureAwait(false);
        var parameters = new Dictionary<string, string>
        {
            [videoParam] = videoId,
            ["cid"] = cid,
            ["fnval"] = "16",
            ["fnver"] = "0",
            ["fourk"] = "1",
            ["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
        };

        var url = "https://api.bilibili.com/x/player/wbi/playurl?" + WbiSigner.Sign(parameters, imgKey, subKey);
        var anchor = JsonSerializer.Serialize(
            double.IsFinite(anchorLineTime) ? Math.Max(0, anchorLineTime) : 0);
        var script = "(async () => { try {"
            + " const anchor = " + anchor + ";"
            + " const response = await fetch(" + JsonSerializer.Serialize(url) + ", { credentials: 'include' });"
            + " const data = await response.json();"
            + " if (data.code !== 0) return JSON.stringify({ ok: false, code: data.code });"
            + " const audios = ((data.data && data.data.dash && data.data.dash.audio) || []).slice();"
            + " if (!audios.length) return JSON.stringify({ ok: false, reason: 'no-audio' });"
            + " audios.sort((left, right) => (left.id - right.id) || (left.bandwidth - right.bandwidth));"
            + " const audioUrl = audios[0].baseUrl || audios[0].base_url;"
            + " const audioResponse = await fetch(audioUrl);"
            + " if (!audioResponse.ok) return JSON.stringify({ ok: false, reason: 'audio-' + audioResponse.status });"
            + " const buffer = await audioResponse.arrayBuffer();"
            + " const context = new OfflineAudioContext(1, 1, 8000);"
            + " const decoded = await context.decodeAudioData(buffer.slice(0));"
            + " const pcm = decoded.getChannelData(0);"
            + " const rate = decoded.sampleRate;"
            + " const windowSize = Math.max(1, Math.round(rate * 0.05));"
            + " const threshold = 0.0056;"
            + " let onset = -1;"
            + " let run = 0;"
            + " let lead = 0;"
            + " for (let i = 0; i + windowSize <= pcm.length; i += windowSize) {"
            + "   let sum = 0;"
            + "   for (let j = 0; j < windowSize; j++) { const sample = pcm[i + j]; sum += sample * sample; }"
            + "   const rms = Math.sqrt(sum / windowSize);"
            + "   if (rms > threshold) {"
            + "     run++;"
            + "     if (run >= 3) { onset = (i - (run - 1) * windowSize) / rate; break; }"
            + "   } else { run = 0; lead = Math.max(lead, rms); }"
            + " }"
            + " let attack = -1;"
            + " if (onset >= 0 && anchor > 0) {"
            + "   const step = Math.max(1, Math.round(rate * 0.05));"
            + "   const from = Math.max(step, Math.round(rate * (anchor + onset - 0.5)));"
            + "   const to = Math.min(pcm.length, Math.round(rate * (anchor + onset + 0.5)));"
            + "   const rmsAt = (start) => { let sum = 0; for (let j = 0; j < step; j++) { const sample = pcm[start + j]; sum += sample * sample; } return Math.sqrt(sum / step); };"
            + "   if (to - from >= step * 2) {"
            + "     let prev = rmsAt(from);"
            + "     let peak = prev;"
            + "     let best = 0;"
            + "     let bestAt = -1;"
            + "     for (let i = from + step; i + step <= to; i += step) {"
            + "       const current = rmsAt(i);"
            + "       peak = Math.max(peak, current);"
            + "       const jump = current - prev;"
            + "       if (jump > best) { best = jump; bestAt = i / rate; }"
            + "       prev = current;"
            + "     }"
            + "     if (bestAt >= 0 && best >= Math.max(0.02, peak * 0.2)) attack = bestAt;"
            + "   }"
            + " }"
            + " return JSON.stringify({ ok: true, duration: decoded.duration, onset: onset, lead: lead, attack: attack });"
            + " } catch (error) { return JSON.stringify({ ok: false, reason: String(error) }); } })()";

        var result = await _session.EvaluateAsync(script, 30000, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result))
        {
            return SongAudioProbe.None;
        }

        var audioDuration = double.NaN;
        var onset = double.NaN;
        var leadPeak = double.NaN;
        var attackTime = double.NaN;
        try
        {
            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var okElement)
                && okElement.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("duration", out var durationElement)
                    && durationElement.ValueKind == JsonValueKind.Number
                    && durationElement.TryGetDouble(out var decodedDuration)
                    && decodedDuration > 0)
                {
                    audioDuration = decodedDuration;
                }

                if (root.TryGetProperty("onset", out var onsetElement)
                    && onsetElement.ValueKind == JsonValueKind.Number
                    && onsetElement.TryGetDouble(out var detectedOnset)
                    && detectedOnset >= 0)
                {
                    onset = detectedOnset;
                }

                if (root.TryGetProperty("lead", out var leadElement)
                    && leadElement.ValueKind == JsonValueKind.Number
                    && leadElement.TryGetDouble(out var detectedLead)
                    && detectedLead >= 0)
                {
                    leadPeak = detectedLead;
                }

                if (root.TryGetProperty("attack", out var attackElement)
                    && attackElement.ValueKind == JsonValueKind.Number
                    && attackElement.TryGetDouble(out var detectedAttack)
                    && detectedAttack >= 0)
                {
                    attackTime = detectedAttack;
                }
            }
        }
        catch
        {
        }

        return new SongAudioProbe(audioDuration, onset, leadPeak, attackTime);
    }

    public static SubtitleTrack? Select(IReadOnlyList<SubtitleTrack> tracks, string? preferredLanguage)
    {
        if (tracks.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            var preferred = preferredLanguage.Trim();
            var preferredRoot = LanguageRoot(preferred);

            var manual = tracks.FirstOrDefault(track =>
                !track.IsAi
                && (string.Equals(track.Lan, preferred, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(LanguageRoot(track.Lan), preferredRoot, StringComparison.OrdinalIgnoreCase)));
            if (manual != null)
            {
                return manual;
            }

            var exact = tracks.FirstOrDefault(
                track => string.Equals(track.Lan, preferred, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }

            var prefixed = tracks.FirstOrDefault(
                track => track.Lan.StartsWith(preferred, StringComparison.OrdinalIgnoreCase));
            if (prefixed != null)
            {
                return prefixed;
            }
        }

        return tracks.FirstOrDefault(track => !track.IsAi && IsChinese(track.Lan))
            ?? tracks.FirstOrDefault(track => IsChinese(track.Lan))
            ?? tracks.FirstOrDefault(track => !track.IsAi)
            ?? tracks[0];
    }

    private static string LanguageRoot(string? language)
    {
        var value = (language ?? "").Trim();
        if (value.StartsWith("ai-", StringComparison.OrdinalIgnoreCase))
        {
            value = value[3..];
        }

        var separator = value.IndexOfAny(new[] { '-', '_' });
        return separator >= 0 ? value[..separator] : value;
    }

    private static bool IsChinese(string language)
    {
        return string.Equals(LanguageRoot(language), "zh", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string ImgKey, string SubKey)> GetKeysAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        lock (KeyLock)
        {
            if (!forceRefresh && _imgKey != null && _subKey != null && DateTime.UtcNow < _keysExpireAt)
            {
                return (_imgKey, _subKey);
            }
        }

        string text;
        try
        {
            text = await FetchTextAsync(
                    "https://api.bilibili.com/x/web-interface/nav", includeCredentials: true, 10000, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            lock (KeyLock)
            {
                if (_imgKey != null && _subKey != null)
                {
                    return (_imgKey, _subKey);
                }
            }

            throw;
        }

        using var document = JsonDocument.Parse(text);
        if (document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("wbi_img", out var wbi)
            && wbi.ValueKind == JsonValueKind.Object)
        {
            var imgUrl = GetString(wbi, "img_url");
            var subUrl = GetString(wbi, "sub_url");
            var imgKey = WbiSigner.FileNameKey(imgUrl ?? "");
            var subKey = WbiSigner.FileNameKey(subUrl ?? "");
            if (imgKey.Length > 0 && subKey.Length > 0)
            {
                lock (KeyLock)
                {
                    _imgKey = imgKey;
                    _subKey = subKey;
                    _keysExpireAt = DateTime.UtcNow.AddMinutes(30);
                }

                return (imgKey, subKey);
            }
        }

        lock (KeyLock)
        {
            if (_imgKey != null && _subKey != null)
            {
                return (_imgKey, _subKey);
            }
        }

        throw new InvalidOperationException("无法获取 B 站签名密钥。");
    }

    private static void InvalidateKeys()
    {
        lock (KeyLock)
        {
            _keysExpireAt = DateTime.MinValue;
        }
    }

    private async Task<string> FetchTextAsync(
        string url,
        bool includeCredentials,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var options = includeCredentials ? "{ credentials: 'include' }" : "{}";
        var script = "(async () => { try { const response = await fetch(" + JsonSerializer.Serialize(url)
            + ", " + options
            + "); const text = await response.text(); return JSON.stringify({ ok: response.ok, status: response.status, text: text }); }"
            + " catch (error) { return JSON.stringify({ ok: false, error: String(error) }); } })()";

        var result = await _session.EvaluateAsync(script, timeoutMs, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new InvalidOperationException("字幕请求没有返回内容。");
        }

        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "字幕请求失败。" : error);
        }

        var text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? "" : "";
        if (text.Length == 0)
        {
            throw new InvalidOperationException("字幕请求没有返回内容。");
        }

        return text;
    }

    private static List<SubtitleTrack>? ParseTracks(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (!root.TryGetProperty("code", out var code)
            || code.ValueKind != JsonValueKind.Number
            || code.GetInt32() != 0)
        {
            return null;
        }

        var tracks = new List<SubtitleTrack>();
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("subtitle", out var subtitle)
            && subtitle.ValueKind == JsonValueKind.Object
            && subtitle.TryGetProperty("subtitles", out var array)
            && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var url = GetString(item, "subtitle_url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                if (url.StartsWith("//", StringComparison.Ordinal))
                {
                    url = "https:" + url;
                }

                var lan = GetString(item, "lan") ?? "";
                var lanDoc = GetString(item, "lan_doc") ?? lan;
                var isAi = lan.StartsWith("ai-", StringComparison.OrdinalIgnoreCase)
                    || (item.TryGetProperty("ai_type", out var aiType)
                        && aiType.ValueKind == JsonValueKind.Number
                        && aiType.TryGetInt32(out var aiValue)
                        && aiValue > 0);

                tracks.Add(new SubtitleTrack(lan, lanDoc, url, isAi));
            }
        }

        return tracks;
    }

    private static readonly string[] MusicNotes = { "♩", "♪", "♫", "♬", "🎶" };

    private static string TrimMusicNotes(string text)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var note in MusicNotes)
            {
                if (text.StartsWith(note, StringComparison.Ordinal))
                {
                    text = text[note.Length..].TrimStart();
                    changed = true;
                }

                if (text.EndsWith(note, StringComparison.Ordinal))
                {
                    text = text[..^note.Length].TrimEnd();
                    changed = true;
                }
            }
        }

        return text;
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
            return double.NaN;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return double.NaN;
    }
}
