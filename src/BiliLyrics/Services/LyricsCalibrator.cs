using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BiliLyrics.Models;

namespace BiliLyrics.Services;

public sealed record CalibrationCorrection(int Index, string Before, string After, double Similarity);

public sealed record CalibrationLine(string Text, double? From = null, double? To = null);

public sealed record CalibrationResult(
    IReadOnlyDictionary<int, IReadOnlyList<CalibrationLine>> Replacements,
    IReadOnlyList<CalibrationCorrection> Corrections,
    double OverallSimilarity,
    int AlignedLines,
    int TotalLines,
    IReadOnlyList<string> Sources,
    string LyricTitle,
    bool FromCache = false,
    IReadOnlyList<LyricLine>? Timeline = null,
    double TimelineShift = 0);

public sealed record OnlineConsensus(
    IReadOnlyList<LyricsCacheLine> Lines,
    IReadOnlyList<string> Sources,
    string Title,
    string Artist,
    bool FromCache,
    double Duration = 0);

public static class OnlineLyricsCalibrator
{
    private const double LinePairFloor = 0.5;
    private const double SourceAgreementFloor = 0.8;
    private const double MergeGain = 0.05;
    private const double MergeSimilarityFloor = 0.3;
    private const int MaxMergeLines = 3;

    // 现场/翻唱版的歌词断行与结构和录音室版差别很大，选版本时降权；
    // 有 AI 字幕时以其整体相似度为准，但同样保留少量版本惩罚。
    private const double VariantSourceWeight = 0.85;
    private const double VariantConsensusPenalty = 0.08;

    // 缓存版本与视频字幕明显对不上时（如缓存了错误的现场版），
    // 重新联网寻找更吻合的版本；只有更好到一定程度才替换缓存。
    private const double CacheRecheckFloor = 0.85;
    private const double CacheImprovementMargin = 0.03;

    private static readonly Regex TimestampPrefix = new(
        @"^\s*\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled);
    private static readonly Regex TimestampAnywhere = new(
        @"\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\]",
        RegexOptions.Compiled);
    private static readonly Regex MetadataLine = new(
        @"^\s*\[(ti|ar|al|by|offset|id|hash|sign|qq|total|length|language|kana|re|ve|tool|encoding)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex InlineTag = new(@"<[^<>]{1,40}>", RegexOptions.Compiled);
    private static readonly Regex CreditLine = new(
        @"^\s*[^:：\n]{0,20}?(?:作词|作曲|词曲|编曲|填词|谱曲|词|曲|制作人|制作|监制|出品人|出品|发行|录音室|录音师|录音|混音|母带|吉他|贝斯|低音吉他|鼓|键盘|和声编写|和声|和音|合声|弦乐编写|弦乐|原唱|演唱|配唱|制作协力|制作统筹|人声|op|sp)[^:：\n]{0,60}[:：]"
        + @"|^\s*[^:：\n]{0,20}?(?:lyrics?|composer?|arranger?|producer|written\s+by)[^:：\n]{0,30}[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VariantMarker = new(
        @"(?i)(?<![a-z])(?:live|cover|remix|dj|karaoke|instrumental|acoustic)(?![a-z])"
        + @"|现场|演唱会|翻唱|翻自|改编|混音|伴奏|纯音乐",
        RegexOptions.Compiled);

    public static async Task<CalibrationResult?> CalibrateAsync(
        string? videoKey,
        string? documentTitle,
        IReadOnlyList<LyricLine> lines,
        CancellationToken cancellationToken)
    {
        if (lines.Count < 3)
        {
            return null;
        }

        var aiItems = new List<LineItem>();
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = (lines[i].Text ?? "").Trim();
            var normalized = LyricsText.Normalize(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            aiItems.Add(new LineItem(i, raw, normalized, 0, lines[i].From, lines[i].To));
        }

        if (aiItems.Count < 3)
        {
            return null;
        }

        var query = SongQuery.Parse(documentTitle);
        var songKey = query == null ? null : LyricsCache.BuildSongKey(query);
        if (songKey is { Length: 0 })
        {
            songKey = null;
        }

        var cached = LyricsCache.TryLoad(videoKey, songKey);
        CalibrationResult? cachedResult = null;
        var cachedScore = double.NegativeInfinity;
        if (cached != null)
        {
            var cachedItems = new List<LineItem>(cached.Lines.Count);
            for (var i = 0; i < cached.Lines.Count; i++)
            {
                var raw = cached.Lines[i].Text.Trim();
                var normalized = LyricsText.Normalize(raw);
                if (normalized.Length == 0)
                {
                    continue;
                }

                cachedItems.Add(new LineItem(i, raw, normalized, cached.Lines[i].Time));
            }

            cachedResult = UseOfficialLyrics(
                aiItems,
                cachedItems,
                cached.Sources,
                cached.Title,
                cached.Artist,
                true);
            if (cachedResult != null)
            {
                cachedScore = VersionSimilarity(aiItems, cachedItems, cached.Title, cached.Artist)
                    - (IsVariantSource(cached.Title, cached.Album) ? VariantConsensusPenalty : 0);
                if (cachedScore >= CacheRecheckFloor)
                {
                    LyricsCache.Link(videoKey, songKey, cached);
                    return cachedResult;
                }
            }

            // 缓存的版本与字幕明显对不上（例如缓存了现场版）：联网重新挑
            // 版本；网络失败或没有更好的版本时仍回退到缓存。
        }

        if (query == null)
        {
            return ReturnCached(videoKey, songKey, cached, cachedResult);
        }

        List<Consensus> consensuses;
        try
        {
            var candidates = await LyricsLookup.FindAsync(query, cancellationToken).ConfigureAwait(false);
            var parsed = new List<CandidateLyrics>();
            foreach (var candidate in candidates)
            {
                var items = ParseCandidateLines(candidate);
                if (items.Count >= 3)
                {
                    parsed.Add(new CandidateLyrics(candidate, items));
                }
            }

            if (parsed.Count < 2)
            {
                return ReturnCached(videoKey, songKey, cached, cachedResult);
            }

            consensuses = BuildConsensusCandidates(parsed);
        }
        catch (Exception) when (cachedResult != null && !cancellationToken.IsCancellationRequested)
        {
            return ReturnCached(videoKey, songKey, cached, cachedResult);
        }

        Consensus? chosen = null;
        CalibrationResult? chosenResult = null;
        var chosenScore = double.NegativeInfinity;
        foreach (var consensus in consensuses)
        {
            var candidateResult = UseOfficialLyrics(
                aiItems,
                consensus.Lines,
                consensus.Sources,
                consensus.Candidate.Title,
                consensus.Candidate.Artist,
                false);
            if (candidateResult == null)
            {
                continue;
            }

            // 有字幕时直接以字幕整体相似度判定版本；现场/翻唱版小幅降权，
            // 视频本身就是现场版时仍可靠相似度胜出。
            var score = VersionSimilarity(
                    aiItems,
                    consensus.Lines,
                    consensus.Candidate.Title,
                    consensus.Candidate.Artist)
                - (IsVariantCandidate(consensus.Candidate) ? VariantConsensusPenalty : 0);
            if (score > chosenScore)
            {
                chosenScore = score;
                chosen = consensus;
                chosenResult = candidateResult;
            }
        }

        if (chosen == null || chosenResult == null)
        {
            return ReturnCached(videoKey, songKey, cached, cachedResult);
        }

        // 缓存版本只有明显更差时才替换，避免同分版本来回换。
        if (cachedResult != null
            && chosenScore < cachedScore + CacheImprovementMargin)
        {
            return ReturnCached(videoKey, songKey, cached, cachedResult);
        }

        if (songKey != null)
        {
            var cacheLines = new List<LyricsCacheLine>(chosen.Lines.Count);
            foreach (var line in chosen.Lines)
            {
                cacheLines.Add(new LyricsCacheLine(line.Raw, line.Time));
            }

            LyricsCache.Store(
                videoKey,
                songKey,
                chosen.Candidate,
                chosen.Sources,
                cacheLines,
                chosen.Duration);
        }

        return chosenResult;
    }

    private static CalibrationResult? ReturnCached(
        string? videoKey,
        string? songKey,
        CachedLyrics? cached,
        CalibrationResult? cachedResult)
    {
        if (cached != null && cachedResult != null)
        {
            LyricsCache.Link(videoKey, songKey, cached);
        }

        return cachedResult;
    }

    // 版本判定用整段歌词的编辑距离：AI 字幕按停顿切行，和官方断行天然
    // 不同，逐行相似度会把正确版本压到 0.8 左右，整段比对则能清楚分开
    // 录音室版和现场版。
    private static double VersionSimilarity(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        string title,
        string artist)
    {
        var titleNorm = LyricsText.Normalize(title);
        var artistNorm = LyricsText.Normalize(artist);
        var aiBuilder = new StringBuilder();
        foreach (var line in ai)
        {
            if (!IsCreditLine(line.Raw, line.Norm, titleNorm, artistNorm))
            {
                aiBuilder.Append(line.Norm);
            }
        }

        var officialBuilder = new StringBuilder();
        foreach (var line in official)
        {
            if (!IsCreditLine(line.Raw, line.Norm, titleNorm, artistNorm))
            {
                officialBuilder.Append(line.Norm);
            }
        }

        return LyricsText.Similarity(aiBuilder.ToString(), officialBuilder.ToString());
    }

    public static async Task<OnlineConsensus?> FetchConsensusAsync(
        string? videoKey,
        string? documentTitle,
        CancellationToken cancellationToken)
    {
        var query = SongQuery.Parse(documentTitle);
        var songKey = query == null ? null : LyricsCache.BuildSongKey(query);
        if (songKey is { Length: 0 })
        {
            songKey = null;
        }

        var cached = LyricsCache.TryLoad(videoKey, songKey);
        if (cached != null)
        {
            LyricsCache.Link(videoKey, songKey, cached);
            return new OnlineConsensus(
                cached.Lines,
                cached.Sources,
                cached.Title,
                cached.Artist,
                true,
                cached.Duration);
        }

        if (query == null)
        {
            return null;
        }

        var candidates = await LyricsLookup.FindAsync(query, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return null;
        }

        var parsed = new List<CandidateLyrics>();
        foreach (var candidate in candidates)
        {
            var items = ParseCandidateLines(candidate);
            if (items.Count >= 3)
            {
                parsed.Add(new CandidateLyrics(candidate, items));
            }
        }

        if (parsed.Count < 2)
        {
            return null;
        }

        var consensus = BuildConsensus(parsed);
        if (consensus == null)
        {
            return null;
        }

        var cacheLines = new List<LyricsCacheLine>(consensus.Lines.Count);
        foreach (var line in consensus.Lines)
        {
            cacheLines.Add(new LyricsCacheLine(line.Raw, line.Time));
        }

        if (songKey != null)
        {
            LyricsCache.Store(
                videoKey,
                songKey,
                consensus.Candidate,
                consensus.Sources,
                cacheLines,
                consensus.Duration);
        }

        return new OnlineConsensus(
            cacheLines,
            consensus.Sources,
            consensus.Candidate.Title,
            consensus.Candidate.Artist,
            false,
            consensus.Duration);
    }

    public static List<LyricLine> BuildTimelineFromConsensus(OnlineConsensus consensus, double shift)
    {
        var items = new List<LineItem>(consensus.Lines.Count);
        for (var i = 0; i < consensus.Lines.Count; i++)
        {
            var raw = (consensus.Lines[i].Text ?? "").Trim();
            var normalized = LyricsText.Normalize(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            items.Add(new LineItem(i, raw, normalized, consensus.Lines[i].Time));
        }

        return BuildTimeline(items, consensus.Title, consensus.Artist, shift);
    }

    private static List<LineItem> ParseCandidateLines(LyricCandidate candidate)
    {
        var lyricLines = ParseLrc(candidate.LrcText);
        var items = new List<LineItem>();
        if (lyricLines.Count < 3)
        {
            return items;
        }

        for (var i = 0; i < lyricLines.Count; i++)
        {
            var raw = lyricLines[i].Text.Trim();
            var normalized = LyricsText.Normalize(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            items.Add(new LineItem(i, raw, normalized, lyricLines[i].Time));
        }

        return items;
    }

    private static CalibrationResult? UseOfficialLyrics(
        IReadOnlyList<LineItem> aiItems,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<string> sources,
        string title,
        string artist,
        bool fromCache)
    {
        if (official.Count < 3)
        {
            return null;
        }

        var alignment = Align(aiItems, official);
        var correspondences = BuildCorrespondences(
            aiItems,
            official,
            alignment.Pairs,
            out _);

        // 制作名单、标题行不可能与 AI 字幕对应，不能拿来判断歌词语种。
        var titleNorm = LyricsText.Normalize(title);
        var artistNorm = LyricsText.Normalize(artist);
        var sungOfficial = new List<LineItem>(official.Count);
        for (var i = 0; i < official.Count; i++)
        {
            var line = official[i];
            if (line.Time > 0 && !IsCreditLine(line.Raw, line.Norm, titleNorm, artistNorm))
            {
                sungOfficial.Add(line);
            }
        }

        // 歌词文本和断行一律以外源官方歌词为准；AI 字幕只负责锚定时间，
        // 不再按字幕行把官方整句二次切开（避免“牵着手”变成“牵/着手”）。
        // 这样有字幕和无字幕两条路径显示的是同一套歌词断行。
        var shift = EstimateTimelineShift(aiItems, official, alignment.Pairs);
        var anchors = BuildTimelineAnchors(aiItems, official, correspondences);
        var timeline = BuildTimeline(official, title, artist, shift, anchors);
        var scriptOk = SameDominantScript(aiItems, sungOfficial);
        if (timeline.Count < 3 || !scriptOk)
        {
            return null;
        }

        return new CalibrationResult(
            new Dictionary<int, IReadOnlyList<CalibrationLine>>(),
            Array.Empty<CalibrationCorrection>(),
            alignment.OverallSimilarity,
            alignment.Pairs.Count,
            aiItems.Count,
            sources,
            title,
            fromCache,
            timeline,
            shift);
    }

    private static CalibrationResult BuildReplacements(
        IReadOnlyList<LineItem> aiItems,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<string> sources,
        string title,
        bool fromCache,
        IReadOnlyList<LinePair> correspondences,
        IReadOnlyList<int> droppedAi,
        double overallSimilarity)
    {
        var replacements = new Dictionary<int, IReadOnlyList<CalibrationLine>>();
        var corrections = new List<CalibrationCorrection>();
        var previousShownNorm = "";
        foreach (var group in correspondences.GroupBy(pair => pair.AIndex))
        {
            var ai = aiItems[group.Key];
            var pieces = new List<CalibrationLine>();
            var singlePair = group.Count() == 1;
            foreach (var pair in group)
            {
                var officialRaw = pair.TextOverride ?? official[pair.BIndex].Raw;
                var officialNorm = pair.TextOverride == null
                    ? official[pair.BIndex].Norm
                    : LyricsText.Normalize(pair.TextOverride);
                if (string.Equals(ai.Norm, officialNorm, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!pair.FromGap && officialNorm.Length - ai.Norm.Length > 2)
                {
                    continue;
                }

                var replacement = WrapDecorations(
                    ai.Raw,
                    KeepVerifiedPrefix(ai, official, pair, officialRaw, officialNorm, previousShownNorm, singlePair));
                pieces.Add(new CalibrationLine(replacement, pair.From, pair.To));
                corrections.Add(new CalibrationCorrection(ai.SourceIndex, ai.Raw, replacement, pair.Similarity));
            }

            if (pieces.Count > 0)
            {
                replacements[ai.SourceIndex] = pieces;
                previousShownNorm = string.Concat(
                    pieces.Select(piece => LyricsText.Normalize(piece.Text)));
            }
            else
            {
                previousShownNorm = ai.Norm;
            }
        }

        foreach (var index in droppedAi)
        {
            replacements[aiItems[index].SourceIndex] = Array.Empty<CalibrationLine>();
        }

        return new CalibrationResult(
            replacements,
            corrections,
            overallSimilarity,
            correspondences.Select(pair => pair.AIndex).Distinct().Count(),
            aiItems.Count,
            sources,
            title,
            fromCache);
    }

    private static double EstimateTimelineShift(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<LinePair> pairs)
    {
        if (pairs.Count == 0)
        {
            return 0;
        }

        var deltas = new List<double>(pairs.Count);
        foreach (var pair in pairs)
        {
            var aiFrom = ai[pair.AIndex].From;
            var officialTime = official[pair.BIndex].Time;
            if (aiFrom <= 0 || officialTime <= 0)
            {
                continue;
            }

            deltas.Add(aiFrom - officialTime);
        }

        if (deltas.Count == 0)
        {
            return 0;
        }

        deltas.Sort();
        return deltas.Count % 2 == 1
            ? deltas[deltas.Count / 2]
            : (deltas[deltas.Count / 2 - 1] + deltas[deltas.Count / 2]) / 2;
    }

    // 字幕的每行时间来自这个视频本身的音轨，是在线歌词不具备的证据。只要
    // 某行有对应关系（文本相同或足够相似，含合并行的拆分边界），就把官方
    // 歌词这一行锚到字幕给出的时间；别让翻唱版/不同母带的在线时间把它带偏。
    private static IReadOnlyDictionary<int, double> BuildTimelineAnchors(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<LinePair> correspondingPairs)
    {
        // 字幕按停顿切行，经常把上一句的尾巴并到下一行开头。这种行的时间
        // 只代表它开头那个字的时刻；如果官方行是这行字幕的后半截，直接
        // 拿字幕行起点做锚点会把整句提前。合并行（一个字幕行含多句官方
        // 歌词）的第一个边界同样来自字幕行起点，需要整组一起检查。
        var groupStart = new Dictionary<int, LinePair>();
        foreach (var pair in correspondingPairs)
        {
            if (!pair.From.HasValue || pair.AIndex < 0 || pair.AIndex >= ai.Count)
            {
                continue;
            }

            if (!groupStart.TryGetValue(pair.AIndex, out var existing)
                || pair.From.Value < existing.From!.Value)
            {
                groupStart[pair.AIndex] = pair;
            }
        }

        var brokenGroups = new HashSet<int>();
        foreach (var entry in groupStart)
        {
            var pair = entry.Value;
            if (pair.BIndex >= 0
                && pair.BIndex < official.Count
                && Math.Abs(pair.From!.Value - ai[entry.Key].From) < 0.001
                && !StartsLine(ai[entry.Key], official[pair.BIndex]))
            {
                brokenGroups.Add(entry.Key);
            }
        }

        Dictionary<int, double>? anchors = null;
        foreach (var pair in correspondingPairs)
        {
            if (pair.AIndex < 0 || pair.AIndex >= ai.Count
                || pair.BIndex < 0 || pair.BIndex >= official.Count)
            {
                continue;
            }

            if (brokenGroups.Contains(pair.AIndex))
            {
                continue;
            }

            // 没有明确拆分边界的对应，只有字幕行和官方行从同一个字开头时
            // 字幕行起点才等于官方行起点；否则交给相邻锚点按官方相对时间
            // 插值，宁可用在线时间，也不用提前的锚点。
            if (!pair.From.HasValue
                && !StartsLine(ai[pair.AIndex], official[pair.BIndex]))
            {
                continue;
            }

            var time = pair.From ?? ai[pair.AIndex].From;
            if (time <= 0)
            {
                continue;
            }

            anchors ??= new Dictionary<int, double>();
            var key = official[pair.BIndex].SourceIndex;
            if (!anchors.TryGetValue(key, out var existing) || time < existing)
            {
                anchors[key] = time;
            }
        }

        return anchors ?? new Dictionary<int, double>();
    }

    // 容忍 ASR 错字，但要求字幕行开头和官方行开头大部分一致；一边是另一
    // 边的完整开头前缀也算。只比较开头，避免字幕行开头是上一句尾巴时被
    // 误判成同一句的起点。
    private static bool StartsLine(LineItem aiLine, LineItem officialLine)
    {
        var left = aiLine.Norm;
        var right = officialLine.Norm;
        var shorter = Math.Min(left.Length, right.Length);
        if (shorter == 0)
        {
            return false;
        }

        var common = 0;
        while (common < shorter && left[common] == right[common])
        {
            common++;
        }

        return common == shorter
            || (shorter >= 4 && common * 2 > shorter);
    }

    private static List<LyricLine> BuildTimeline(
        IReadOnlyList<LineItem> official,
        string title,
        string artist,
        double shift,
        IReadOnlyDictionary<int, double>? anchors = null)
    {
        var titleNorm = LyricsText.Normalize(title);
        var artistNorm = LyricsText.Normalize(artist);
        var entries = new List<(string Text, double Online, double Time, bool Anchored)>();
        foreach (var line in official)
        {
            if (line.Time <= 0 || IsCreditLine(line.Raw, line.Norm, titleNorm, artistNorm))
            {
                continue;
            }

            var baseTime = Math.Max(0, line.Time + shift);
            var anchored = false;
            var time = baseTime;
            if (anchors != null && anchors.TryGetValue(line.SourceIndex, out var anchor))
            {
                anchored = true;
                time = Math.Max(0, anchor);
            }

            entries.Add((line.Raw, line.Time, time, anchored));
        }

        if (entries.Count < 3)
        {
            return new List<LyricLine>();
        }

        var times = new double[entries.Count];
        var firstAnchored = -1;
        var lastAnchored = -1;
        for (var i = 0; i < entries.Count; i++)
        {
            times[i] = entries[i].Time;
            if (!entries[i].Anchored)
            {
                continue;
            }

            if (firstAnchored < 0)
            {
                firstAnchored = i;
            }

            lastAnchored = i;
        }

        // 锚点之间的行按在线歌词的相对间隔插值，锚点之外的行沿用最近锚点的
        // 局部偏移。这样整条时间轴跟随视频字幕，在线歌词只补缺口。
        if (firstAnchored >= 0)
        {
            var headShift = entries[firstAnchored].Time - entries[firstAnchored].Online;
            for (var i = 0; i < firstAnchored; i++)
            {
                times[i] = Math.Max(0, entries[i].Online + headShift);
            }

            var tailShift = entries[lastAnchored].Time - entries[lastAnchored].Online;
            for (var i = lastAnchored + 1; i < entries.Count; i++)
            {
                times[i] = Math.Max(0, entries[i].Online + tailShift);
            }

            var start = firstAnchored;
            while (start < lastAnchored)
            {
                var end = start + 1;
                while (end < lastAnchored && !entries[end].Anchored)
                {
                    end++;
                }

                var span = end - start;
                var onlineSpan = entries[end].Online - entries[start].Online;
                for (var k = 1; k < span; k++)
                {
                    var index = start + k;
                    var fraction = onlineSpan > 0.001
                        ? (entries[index].Online - entries[start].Online) / onlineSpan
                        : k / (double)span;
                    fraction = Math.Clamp(fraction, 0, 1);
                    times[index] = entries[start].Time + (entries[end].Time - entries[start].Time) * fraction;
                }

                start = end;
            }
        }

        // 官方歌词的排列顺序就是演唱顺序。多来源时间戳偶有对调（同一句被不同
        // 来源切成多行后时间贴错行），只修复时间，不按时间重排歌词，避免错句、
        // 跳句；锚定到 AI 字幕的时间不动。
        var changed = true;
        while (changed)
        {
            changed = false;
            var start = 0;
            while (start < times.Length)
            {
                var end = start;
                while (end + 1 < times.Length && times[end + 1] <= times[end])
                {
                    end++;
                }

                if (end > start)
                {
                    var free = new List<double>(end - start + 1);
                    for (var i = start; i <= end; i++)
                    {
                        if (!entries[i].Anchored)
                        {
                            free.Add(times[i]);
                        }
                    }

                    free.Sort();
                    var next = 0;
                    for (var i = start; i <= end; i++)
                    {
                        if (entries[i].Anchored)
                        {
                            continue;
                        }

                        if (times[i] != free[next])
                        {
                            times[i] = free[next];
                            changed = true;
                        }

                        next++;
                    }
                }

                start = end + 1;
            }
        }

        for (var i = 1; i < times.Length; i++)
        {
            var minimum = times[i - 1] + 0.2;
            if (times[i] < minimum)
            {
                times[i] = minimum;
            }
        }

        var timeline = new List<LyricLine>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var from = times[i];
            var to = i + 1 < entries.Count ? times[i + 1] : from + 4.0;
            if (to <= from)
            {
                to = from + 0.2;
            }

            timeline.Add(new LyricLine(from, to, entries[i].Text));
        }

        return timeline;
    }

    private static bool IsCreditLine(string raw, string norm, string titleNorm, string artistNorm)
    {
        if (CreditLine.IsMatch(raw))
        {
            return true;
        }

        if (titleNorm.Length == 0 || artistNorm.Length == 0)
        {
            return false;
        }

        return string.Equals(norm, titleNorm + artistNorm, StringComparison.Ordinal)
            || string.Equals(norm, artistNorm + titleNorm, StringComparison.Ordinal);
    }

    // 去掉标题、制作名单后的整段歌词文本，用来按整体而非逐行比对来源。
    private static string SungText(CandidateLyrics candidate)
    {
        var titleNorm = LyricsText.Normalize(candidate.Candidate.Title);
        var artistNorm = LyricsText.Normalize(candidate.Candidate.Artist);
        var builder = new StringBuilder();
        foreach (var line in candidate.Lines)
        {
            if (IsCreditLine(line.Raw, line.Norm, titleNorm, artistNorm))
            {
                continue;
            }

            builder.Append(line.Norm);
        }

        return builder.ToString();
    }

    private static bool SameDominantScript(
        IReadOnlyList<LineItem> left,
        IReadOnlyList<LineItem> right)
    {
        var a = DominantScript(left);
        var b = DominantScript(right);
        return a == ScriptKind.Unknown || b == ScriptKind.Unknown || a == b;
    }

    private static ScriptKind DominantScript(IReadOnlyList<LineItem> lines)
    {
        var cjk = 0;
        var latin = 0;
        var arabic = 0;
        var cyrillic = 0;
        var hangul = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line.Raw)
            {
                if ((ch >= 0x4E00 && ch <= 0x9FFF)
                    || (ch >= 0x3400 && ch <= 0x4DBF)
                    || (ch >= 0x3040 && ch <= 0x30FF))
                {
                    cjk++;
                }
                else if (char.IsLetter(ch) && ch <= 0x024F)
                {
                    latin++;
                }
                else if (ch >= 0x0600 && ch <= 0x06FF)
                {
                    arabic++;
                }
                else if (ch >= 0x0400 && ch <= 0x04FF)
                {
                    cyrillic++;
                }
                else if ((ch >= 0xAC00 && ch <= 0xD7AF)
                         || (ch >= 0x1100 && ch <= 0x11FF))
                {
                    hangul++;
                }
            }
        }

        var max = Math.Max(cjk, Math.Max(latin, Math.Max(arabic, Math.Max(cyrillic, hangul))));
        if (max == 0)
        {
            return ScriptKind.Unknown;
        }

        var top = 0;
        var result = ScriptKind.Unknown;
        void Consider(int count, ScriptKind kind)
        {
            if (count == max)
            {
                top++;
                result = kind;
            }
        }

        Consider(cjk, ScriptKind.Cjk);
        Consider(latin, ScriptKind.Latin);
        Consider(arabic, ScriptKind.Arabic);
        Consider(cyrillic, ScriptKind.Cyrillic);
        Consider(hangul, ScriptKind.Hangul);
        return top == 1 ? result : ScriptKind.Unknown;
    }

    private static List<LinePair> BuildCorrespondences(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<LinePair> anchors,
        out List<int> droppedAi)
    {
        var result = new List<LinePair>(anchors.Count);
        var dropped = new List<int>();
        var coverage = new List<int[]>(anchors.Count);
        var previousCovered = -1;

        // AI 字幕可能把前后两句官方歌词并进自己一行，而比对时这一行可能被
        // 锚到其中任意一句（常见是后一句）。在前后各 MaxMergeLines 行内找
        // 最贴合整行文本的连续窗口，避免只替换半句、把另半句弄丢。
        for (var i = 0; i < anchors.Count; i++)
        {
            var anchor = anchors[i];
            var aiNorm = ai[anchor.AIndex].Norm;
            var limit = i + 1 < anchors.Count ? anchors[i + 1].BIndex : official.Count;
            var bestStart = anchor.BIndex;
            var bestEnd = anchor.BIndex;
            var bestScore = anchor.Similarity;
            var first = Math.Max(previousCovered + 1, anchor.BIndex - MaxMergeLines + 1);
            for (var start = first; start <= anchor.BIndex; start++)
            {
                for (var end = anchor.BIndex; end < limit && end - start + 1 <= MaxMergeLines; end++)
                {
                    if (start == anchor.BIndex && end == anchor.BIndex)
                    {
                        continue;
                    }

                    var count = end - start + 1;
                    var score = LyricsText.Similarity(aiNorm, ConcatNorm(official, start, count));
                    if (score < MergeSimilarityFloor || score < bestScore + MergeGain)
                    {
                        continue;
                    }

                    var single = 0.0;
                    for (var j = 0; j < count; j++)
                    {
                        single = Math.Max(single, LyricsText.Similarity(aiNorm, official[start + j].Norm));
                    }

                    if (score < single + MergeGain)
                    {
                        continue;
                    }

                    bestStart = start;
                    bestEnd = end;
                    bestScore = score;
                }
            }

            var indexes = new int[bestEnd - bestStart + 1];
            for (var j = 0; j < indexes.Length; j++)
            {
                indexes[j] = bestStart + j;
            }

            coverage.Add(indexes);
            if (indexes.Length == 1)
            {
                result.Add(anchor);
            }
            else
            {
                AddMergedPairs(anchor.AIndex, ai[anchor.AIndex], official, indexes, bestScore, result);
            }

            previousCovered = bestEnd;
        }

        var previousAi = -1;
        var previousOfficial = -1;
        for (var i = 0; i < anchors.Count; i++)
        {
            var anchor = anchors[i];
            var indexes = coverage[i];
            var aiGap = RangeList(previousAi + 1, anchor.AIndex);
            var officialGap = RangeList(previousOfficial + 1, indexes[0]);
            AddGapPairs(ai, official, aiGap, officialGap, result, dropped);
            if (indexes.Length == 1)
            {
                AddPrefixPair(ai, official, aiGap, officialGap, anchor, result);
            }

            if (i > 0 && officialGap.Count == 0 && aiGap.Count > 0)
            {
                TrySplitPreviousOfficialToGap(
                    ai,
                    official,
                    aiGap,
                    anchors[i - 1],
                    coverage[i - 1],
                    result);
            }

            previousAi = anchor.AIndex;
            previousOfficial = indexes[^1];
        }

        AddGapPairs(
            ai,
            official,
            RangeList(previousAi + 1, ai.Count),
            RangeList(previousOfficial + 1, official.Count),
            result,
            dropped);

        AssignUnpairedSplits(ai, official, result, dropped);

        result.Sort((left, right) =>
        {
            var compare = left.AIndex.CompareTo(right.AIndex);
            return compare != 0 ? compare : left.BIndex.CompareTo(right.BIndex);
        });

        droppedAi = dropped.Distinct().OrderBy(index => index).ToList();
        return result;
    }

    private static void AddGapPairs(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> aiGap,
        IReadOnlyList<int> officialGap,
        List<LinePair> result,
        List<int> dropped)
    {
        if (aiGap.Count == 0 || officialGap.Count == 0)
        {
            return;
        }

        if (officialGap.Count == 1 && aiGap.Count > 1)
        {
            var segments = SplitSegments(official[officialGap[0]].Raw);
            if (segments.Length != aiGap.Count)
            {
                return;
            }

            // 段数凑巧相等不代表一一对应：字幕行可能实际是下一句的开头
            // （换气处被切成两行），这时按顺序对段会把下一句的词顶到这一句
            // 的时间上，真正的那句反而被覆盖。内容对不上就放弃捷径，
            // 留给后面的字符级对齐重新分配。
            var similarities = new double[aiGap.Count];
            for (var i = 0; i < aiGap.Count; i++)
            {
                var segmentNorm = LyricsText.Normalize(segments[i]);
                if (segmentNorm.Length == 0)
                {
                    return;
                }

                similarities[i] = LyricsText.Similarity(ai[aiGap[i]].Norm, segmentNorm);
                if (similarities[i] < MergeSimilarityFloor)
                {
                    return;
                }
            }

            for (var i = 0; i < aiGap.Count; i++)
            {
                result.Add(new LinePair(aiGap[i], officialGap[0], similarities[i], true, segments[i]));
            }

            return;
        }

        if (aiGap.Count > officialGap.Count)
        {
            return;
        }

        AddGapDpPairs(ai, official, aiGap, officialGap, result, dropped);
    }

    private static void AddGapDpPairs(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> aiGap,
        IReadOnlyList<int> officialGap,
        List<LinePair> result,
        List<int> dropped)
    {
        var n = aiGap.Count;
        var m = officialGap.Count;
        var scores = new double[n + 1, m + 1];
        var counts = new byte[n + 1, m + 1];

        for (var i = 1; i <= n; i++)
        {
            var aiLine = ai[aiGap[i - 1]];
            for (var j = 1; j <= m; j++)
            {
                var best = double.NegativeInfinity;
                byte bestK = 0;
                for (var k = 1; k <= Math.Min(MaxMergeLines, j); k++)
                {
                    var similarity = LyricsText.Similarity(
                        aiLine.Norm,
                        ConcatNorm(official, officialGap[j - k], k));
                    if (similarity < MergeSimilarityFloor)
                    {
                        continue;
                    }

                    if (k > 1)
                    {
                        var single = 0.0;
                        for (var t = 0; t < k; t++)
                        {
                            single = Math.Max(
                                single,
                                LyricsText.Similarity(aiLine.Norm, official[officialGap[j - k + t]].Norm));
                        }

                        if (similarity < single + MergeGain)
                        {
                            continue;
                        }
                    }

                    var candidate = scores[i - 1, j - k] + similarity;
                    if (candidate > best)
                    {
                        best = candidate;
                        bestK = (byte)k;
                    }
                }

                if (scores[i - 1, j] >= best)
                {
                    best = scores[i - 1, j];
                    bestK = 0;
                }

                scores[i, j] = best;
                counts[i, j] = bestK;
            }
        }

        var groups = new List<(int AiIndex, int[] Official)>();
        var skipped = new List<int>();
        var x = n;
        var y = m;
        while (x > 0 && y > 0)
        {
            var k = counts[x, y];
            if (k == 0)
            {
                skipped.Add(aiGap[x - 1]);
                x--;
                continue;
            }

            var indexes = new int[k];
            for (var t = 0; t < k; t++)
            {
                indexes[t] = officialGap[y - k + t];
            }

            groups.Add((aiGap[x - 1], indexes));
            x--;
            y -= k;
        }

        groups.Reverse();
        foreach (var group in groups)
        {
            if (group.Official.Length == 1)
            {
                var similarity = LyricsText.Similarity(
                    ai[group.AiIndex].Norm,
                    official[group.Official[0]].Norm);
                result.Add(new LinePair(group.AiIndex, group.Official[0], similarity, true));
            }
            else
            {
                var similarity = LyricsText.Similarity(
                    ai[group.AiIndex].Norm,
                    ConcatOfficialNorm(official, group.Official));
                AddMergedPairs(group.AiIndex, ai[group.AiIndex], official, group.Official, similarity, result);
            }
        }

        dropped.AddRange(skipped);
    }

    private static void AddMergedPairs(
        int aiIndex,
        LineItem aiLine,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> indexes,
        double similarity,
        List<LinePair> result)
    {
        var boundaries = SplitTimes(aiLine, official, indexes);
        for (var i = 0; i < indexes.Count; i++)
        {
            result.Add(new LinePair(
                aiIndex,
                indexes[i],
                similarity,
                true,
                official[indexes[i]].Raw,
                boundaries[i],
                boundaries[i + 1]));
        }
    }

    private static double[] SplitTimes(
        LineItem aiLine,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> indexes)
    {
        var count = indexes.Count;
        var boundaries = new double[count + 1];
        var from = aiLine.From;
        var to = aiLine.To;
        boundaries[0] = from;
        boundaries[count] = to;
        var duration = to - from;
        if (duration <= 0)
        {
            return boundaries;
        }

        var minDuration = Math.Min(0.25, duration / (count * 2.0));
        var useTimes = official[indexes[0]].Time > 0;
        if (useTimes)
        {
            var first = official[indexes[0]].Time;
            for (var i = 1; i < count; i++)
            {
                var time = official[indexes[i]].Time;
                var boundary = from + (time - first);
                if (time <= first
                    || boundary < boundaries[i - 1] + minDuration
                    || boundary > to - minDuration * (count - i))
                {
                    useTimes = false;
                    break;
                }

                boundaries[i] = boundary;
            }
        }

        if (!useTimes)
        {
            var total = 0.0;
            var lengths = new double[count];
            for (var i = 0; i < count; i++)
            {
                lengths[i] = Math.Max(1, official[indexes[i]].Norm.Length);
                total += lengths[i];
            }

            var accumulated = 0.0;
            for (var i = 0; i < count; i++)
            {
                accumulated += lengths[i];
                boundaries[i + 1] = i == count - 1 ? to : from + duration * accumulated / total;
            }
        }

        return boundaries;
    }

    private static string ConcatNorm(IReadOnlyList<LineItem> lines, int start, int count)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append(lines[start + i].Norm);
        }

        return builder.ToString();
    }

    private static string ConcatOfficialNorm(IReadOnlyList<LineItem> official, IReadOnlyList<int> indexes)
    {
        var builder = new StringBuilder();
        foreach (var index in indexes)
        {
            builder.Append(official[index].Norm);
        }

        return builder.ToString();
    }

    private static void AddPrefixPair(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> aiGap,
        IReadOnlyList<int> officialGap,
        LinePair anchor,
        List<LinePair> result)
    {
        if (aiGap.Count != 1 || officialGap.Count != 0)
        {
            return;
        }

        var anchorAi = ai[anchor.AIndex];
        var anchorOfficial = official[anchor.BIndex];
        if (anchorAi.Norm.Length < 2
            || anchorOfficial.Norm.Length <= anchorAi.Norm.Length
            || !anchorOfficial.Norm.EndsWith(anchorAi.Norm, StringComparison.Ordinal))
        {
            return;
        }

        if (!TrySplitBeforeSuffix(anchorOfficial.Raw, anchorAi.Norm, out var prefix, out var suffix))
        {
            return;
        }

        var prefixNorm = LyricsText.Normalize(prefix);
        var suffixNorm = LyricsText.Normalize(suffix);
        if (prefixNorm.Length == 0 || suffixNorm.Length == 0)
        {
            return;
        }

        var prefixSimilarity = LyricsText.Similarity(ai[aiGap[0]].Norm, prefixNorm);
        result.Add(new LinePair(aiGap[0], anchor.BIndex, prefixSimilarity, true, prefix));

        var suffixSimilarity = LyricsText.Similarity(anchorAi.Norm, suffixNorm);
        var anchorIndex = result.FindIndex(pair =>
            pair.AIndex == anchor.AIndex && pair.BIndex == anchor.BIndex);
        if (anchorIndex >= 0)
        {
            result[anchorIndex] = anchor with
            {
                Similarity = suffixSimilarity,
                FromGap = true,
                TextOverride = suffix
            };
        }
    }

    // AI 字幕把官方一行拆成多行时，1:1 对齐可能只把第一行锚到整句，后面的
    // 零散行因相似度过低被忽略，而整句长度差又让订正被跳过，错字就会一直
    // 留在屏幕上。这里按官方文本的空白分段把同一官方行重新分配给锚行和紧
    // 随其后的空档行。
    private static void TrySplitPreviousOfficialToGap(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        IReadOnlyList<int> aiGap,
        LinePair previousAnchor,
        int[] previousCoverage,
        List<LinePair> result)
    {
        if (previousCoverage.Length != 1)
        {
            return;
        }

        var officialIndex = previousCoverage[0];
        foreach (var index in aiGap)
        {
            if (result.Any(pair => pair.AIndex == index))
            {
                return;
            }
        }

        var anchorPosition = result.FindIndex(pair =>
            pair.AIndex == previousAnchor.AIndex && pair.BIndex == officialIndex);
        if (anchorPosition < 0
            || result[anchorPosition].FromGap
            || result[anchorPosition].TextOverride != null)
        {
            return;
        }

        var segments = SplitSegments(official[officialIndex].Raw);
        if (segments.Length != aiGap.Count + 1)
        {
            return;
        }

        var anchorSimilarity = LyricsText.Similarity(
            ai[previousAnchor.AIndex].Norm,
            LyricsText.Normalize(segments[0]));
        if (anchorSimilarity < MergeSimilarityFloor)
        {
            return;
        }

        var gapSimilarities = new double[aiGap.Count];
        for (var j = 0; j < aiGap.Count; j++)
        {
            gapSimilarities[j] = LyricsText.Similarity(
                ai[aiGap[j]].Norm,
                LyricsText.Normalize(segments[j + 1]));
            if (gapSimilarities[j] < MergeSimilarityFloor)
            {
                return;
            }
        }

        result[anchorPosition] = result[anchorPosition] with
        {
            Similarity = anchorSimilarity,
            FromGap = true,
            TextOverride = segments[0],
        };

        for (var j = 0; j < aiGap.Count; j++)
        {
            result.Add(new LinePair(
                aiGap[j],
                officialIndex,
                gapSimilarities[j],
                true,
                segments[j + 1]));
        }
    }

    // 字幕断行与在线歌词不一致时（官方一句被字幕拆成多行，或字幕把几句
    // 并成一行），逐行比对只会锚住其中一部分行，夹在中间的行没有对应关
    // 系，订正就会被跳过，错字一直留在屏幕上。这里把两个已确认对应行之
    // 间的零散字幕行按字符级对齐分配到官方文本的相应片段；时间仍用字幕
    // 自己的。
    private static void AssignUnpairedSplits(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        List<LinePair> result,
        List<int> dropped)
    {
        var assigned = new bool[ai.Count];
        foreach (var pair in result)
        {
            if (pair.AIndex >= 0 && pair.AIndex < assigned.Length)
            {
                assigned[pair.AIndex] = true;
            }
        }

        // 已配对但订正时会被丢掉的字幕行（官方整句比字幕行长出不少），
        // 以及它的上一行如果已经唱出了这句官方歌词的开头，一并当作缺口
        // 重新按字符分配；否则官方句多出来的部分永远不会显示。
        var groups = result
            .Where(pair => pair.AIndex >= 0 && pair.AIndex < ai.Count)
            .GroupBy(pair => pair.AIndex)
            .ToDictionary(group => group.Key, group => group.ToList());
        var soft = new bool[ai.Count];
        foreach (var entry in groups)
        {
            var aiLine = ai[entry.Key];
            var skipped = true;
            foreach (var pair in entry.Value)
            {
                var officialNorm = pair.TextOverride == null
                    ? official[pair.BIndex].Norm
                    : LyricsText.Normalize(pair.TextOverride);
                if (pair.FromGap || officialNorm.Length - aiLine.Norm.Length <= 2)
                {
                    skipped = false;
                    break;
                }
            }

            // 首尾行不当作缺口：没有外侧锚点，缺口无法重新分配。
            if (skipped && entry.Key > 0 && entry.Key < ai.Count - 1)
            {
                soft[entry.Key] = true;
            }
        }

        for (var index = 1; index < ai.Count; index++)
        {
            if (!soft[index] || soft[index - 1])
            {
                continue;
            }

            if (!groups.TryGetValue(index - 1, out var previousPairs)
                || previousPairs.Count != 1
                || previousPairs[0].FromGap
                || previousPairs[0].TextOverride != null)
            {
                continue;
            }

            var skippedPair = groups[index].FirstOrDefault(
                pair => !pair.FromGap && pair.TextOverride == null);
            if (skippedPair == null)
            {
                continue;
            }

            if (index - 1 > 0
                && LongestSuffixPrefix(ai[index - 1].Norm, official[skippedPair.BIndex].Norm) >= 2)
            {
                soft[index - 1] = true;
            }
        }

        var isGap = new bool[ai.Count];
        for (var index = 0; index < ai.Count; index++)
        {
            isGap[index] = soft[index] || !assigned[index];
        }

        var position = 0;
        while (position < ai.Count)
        {
            if (!isGap[position])
            {
                position++;
                continue;
            }

            var runStart = position;
            while (position + 1 < ai.Count && isGap[position + 1])
            {
                position++;
            }

            var runEnd = position;
            var previous = runStart - 1;
            var next = runEnd + 1;
            if (previous >= 0 && next < ai.Count)
            {
                TryAssignRunSplits(
                    ai,
                    official,
                    result,
                    assigned,
                    soft,
                    dropped,
                    previous,
                    runStart,
                    runEnd,
                    next);
            }

            position = runEnd + 1;
        }
    }

    private static int LongestSuffixPrefix(string source, string target)
    {
        var limit = Math.Min(source.Length, target.Length);
        for (var length = limit; length >= 1; length--)
        {
            if (source.EndsWith(target[..length], StringComparison.Ordinal))
            {
                return length;
            }
        }

        return 0;
    }

    private static void TryAssignRunSplits(
        IReadOnlyList<LineItem> ai,
        IReadOnlyList<LineItem> official,
        List<LinePair> result,
        bool[] assigned,
        bool[] soft,
        List<int> dropped,
        int previous,
        int runStart,
        int runEnd,
        int next)
    {
        var previousPairs = result.Where(pair => pair.AIndex == previous).ToList();
        var nextPairs = result.Where(pair => pair.AIndex == next).ToList();
        if (previousPairs.Count == 0 || nextPairs.Count == 0)
        {
            return;
        }

        var officialStart = previousPairs.Min(pair => pair.BIndex);
        var officialEnd = nextPairs.Max(pair => pair.BIndex);
        if (officialStart < 0
            || officialEnd >= official.Count
            || officialStart > officialEnd
            || previousPairs.Max(pair => pair.BIndex) > nextPairs.Min(pair => pair.BIndex))
        {
            return;
        }

        var aiBuilder = new StringBuilder();
        var aiParts = new List<(int Index, int Start, int End, string Norm)>();
        for (var index = previous; index <= next; index++)
        {
            var raw = EffectiveLineRaw(index, ai[index], result);
            var norm = LyricsText.Normalize(raw);
            var start = aiBuilder.Length;
            aiBuilder.Append(norm);
            aiParts.Add((index, start, aiBuilder.Length, norm));
        }

        var officialBuilder = new StringBuilder();
        var officialLineOfChar = new List<int>();
        var officialRawIndexOfChar = new List<int>();
        var officialSegmentStart = new List<bool>();
        var lineRaws = new string[officialEnd - officialStart + 1];
        var lineOffsets = new int[lineRaws.Length + 1];
        for (var index = officialStart; index <= officialEnd; index++)
        {
            var raw = official[index].Raw;
            lineRaws[index - officialStart] = raw;
            lineOffsets[index - officialStart] = officialBuilder.Length;
            for (var i = 0; i < raw.Length; i++)
            {
                var normalized = LyricsText.Normalize(raw[i].ToString());
                var segmentStart = i == 0 || char.IsWhiteSpace(raw[i - 1]);
                var first = true;
                foreach (var ch in normalized)
                {
                    officialBuilder.Append(ch);
                    officialLineOfChar.Add(index - officialStart);
                    officialRawIndexOfChar.Add(i);
                    officialSegmentStart.Add(first && segmentStart);
                    first = false;
                }
            }
        }

        lineOffsets[lineRaws.Length] = officialBuilder.Length;
        var aiText = aiBuilder.ToString();
        var officialText = officialBuilder.ToString();
        if (aiText.Length == 0
            || officialText.Length == 0
            || (long)(aiText.Length + 1) * (officialText.Length + 1) > 1_000_000)
        {
            return;
        }

        var blockSimilarity = LyricsText.Similarity(aiText, officialText);
        if (blockSimilarity < 0.6)
        {
            return;
        }

        var boundaries = MapCharacterBoundaries(aiText, officialText);
        int? carriedFrom = null;
        foreach (var part in aiParts)
        {
            if (part.Index < runStart
                || part.Index > runEnd
                || (assigned[part.Index] && !soft[part.Index])
                || part.Norm.Length == 0)
            {
                continue;
            }

            var from = carriedFrom ?? boundaries[part.Start];
            var to = boundaries[part.End];
            if (to <= from || to > officialText.Length)
            {
                carriedFrom = to;
                continue;
            }

            // 英文单词正好卡在字幕换行处时（如 Oh 被拆成 O 和 h），行尾
            // 会只剩半个词；只要后面还有同一句的字幕行接着分，就把整个
            // 词留给前一行。
            while (part.Index < runEnd
                   && to > from
                   && to < officialText.Length
                   && IsAsciiLetter(officialText[to - 1])
                   && IsAsciiLetter(officialText[to])
                   && officialLineOfChar[to] == officialLineOfChar[to - 1])
            {
                to++;
            }

            // 对齐可能把下一句官方歌词开头的个别字算进上一行（字幕把换气
            // 处的字听成了另一个字），订正后会多出一个字并在后一行重复。
            // 只要切片末尾只是下一句词内被截断的残段、没有覆盖到句尾，
            // 就把残段留给后一行字幕；如果正好落在句子分段的空格处，
            // 说明本来就该这么断，保留切分。后一行的起点随之顺延。
            var lastLine = officialLineOfChar[to - 1];
            var lastLineStart = lineOffsets[lastLine];
            var lastLineEnd = lineOffsets[lastLine + 1];
            var nextStartsSegment = to < officialText.Length && officialSegmentStart[to];

            // 对齐也可能把行尾切在词中间（如“自私”只分到“自”），剩下的
            // 一两个字会成为下一行开头的孤儿。只要切片没跨出本官方行、
            // 且离下一处分句空格只有一两字，就并到前一行，让断点落在
            // 完整的词上。
            if (lastLineStart <= from && to < lastLineEnd && !nextStartsSegment)
            {
                var nextSegmentStart = to;
                while (nextSegmentStart < lastLineEnd && !officialSegmentStart[nextSegmentStart])
                {
                    nextSegmentStart++;
                }

                if (nextSegmentStart - to <= 2)
                {
                    to = nextSegmentStart;
                    nextStartsSegment = to < officialText.Length && officialSegmentStart[to];
                }
            }

            if (lastLineStart > from && to < lastLineEnd && !nextStartsSegment)
            {
                to = lastLineStart;
            }

            carriedFrom = to;
            if (to <= from)
            {
                continue;
            }

            var sliceNorm = officialText[from..to];
            if (sliceNorm.Length > part.Norm.Length + 8)
            {
                continue;
            }

            var similarity = LyricsText.Similarity(part.Norm, sliceNorm);
            if (similarity < MergeSimilarityFloor && blockSimilarity < 0.75)
            {
                continue;
            }

            var rawSlice = ExtractOfficialSlice(
                lineRaws,
                officialLineOfChar,
                officialRawIndexOfChar,
                from,
                to);
            if (rawSlice.Length == 0)
            {
                continue;
            }

            var bIndex = officialStart
                + officialLineOfChar[Math.Min(from, officialLineOfChar.Count - 1)];
            if (soft[part.Index])
            {
                result.RemoveAll(pair => pair.AIndex == part.Index);
                soft[part.Index] = false;
            }

            result.Add(new LinePair(part.Index, bIndex, similarity, true, rawSlice));
            assigned[part.Index] = true;
            dropped.Remove(part.Index);
        }
    }

    private static bool IsAsciiLetter(char value)
    {
        return (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z');
    }

    private static string EffectiveLineRaw(
        int index,
        LineItem line,
        IReadOnlyList<LinePair> pairs)
    {
        var overrides = pairs
            .Where(pair => pair.AIndex == index && pair.TextOverride != null)
            .OrderBy(pair => pair.BIndex)
            .Select(pair => pair.TextOverride!)
            .ToList();
        return overrides.Count > 0 ? string.Join(" ", overrides) : line.Raw;
    }

    private static string ExtractOfficialSlice(
        string[] lineRaws,
        List<int> lineOfChar,
        List<int> rawIndexOfChar,
        int start,
        int end)
    {
        if (start >= lineOfChar.Count || end <= start || end > lineOfChar.Count)
        {
            return "";
        }

        var parts = new List<string>();
        var position = start;
        while (position < end)
        {
            var line = lineOfChar[position];
            var lineStart = position;
            while (position < end && lineOfChar[position] == line)
            {
                position++;
            }

            var raw = lineRaws[line];
            var rawStart = rawIndexOfChar[lineStart];
            var rawEnd = position < lineOfChar.Count && lineOfChar[position] == line
                ? rawIndexOfChar[position]
                : raw.Length;
            if (rawEnd > rawStart)
            {
                var piece = raw[rawStart..rawEnd].Trim();
                if (piece.Length > 0)
                {
                    parts.Add(piece);
                }
            }
        }

        return string.Join(" ", parts);
    }

    // 在两条字符串之间做编辑距离对齐，返回字幕每个字符边界对应的官方
    // 字符位置。替换也计入对齐，因此即使个别字听错，边界仍能落准。
    private static int[] MapCharacterBoundaries(string ai, string official)
    {
        var n = ai.Length;
        var m = official.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++)
        {
            dp[i, 0] = i;
        }

        for (var j = 0; j <= m; j++)
        {
            dp[0, j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var substitution = dp[i - 1, j - 1] + (ai[i - 1] == official[j - 1] ? 0 : 1);
                var deletion = dp[i - 1, j] + 1;
                var insertion = dp[i, j - 1] + 1;
                var best = substitution < deletion ? substitution : deletion;
                dp[i, j] = insertion < best ? insertion : best;
            }
        }

        var moves = new List<byte>(n + m);
        var x = n;
        var y = m;
        while (x > 0 || y > 0)
        {
            if (x > 0
                && y > 0
                && dp[x, y] == dp[x - 1, y - 1] + (ai[x - 1] == official[y - 1] ? 0 : 1))
            {
                moves.Add(0);
                x--;
                y--;
            }
            else if (x > 0 && dp[x, y] == dp[x - 1, y] + 1)
            {
                moves.Add(1);
                x--;
            }
            else
            {
                moves.Add(2);
                y--;
            }
        }

        moves.Reverse();
        var boundaries = new int[n + 1];
        var aiPosition = 0;
        var officialPosition = 0;
        boundaries[0] = 0;
        foreach (var move in moves)
        {
            if (move == 0)
            {
                aiPosition++;
                officialPosition++;
            }
            else if (move == 1)
            {
                aiPosition++;
            }
            else
            {
                officialPosition++;
            }

            if (aiPosition <= n)
            {
                boundaries[aiPosition] = officialPosition;
            }
        }

        return boundaries;
    }

    private static bool TrySplitBeforeSuffix(
        string raw,
        string suffixNorm,
        out string prefix,
        out string suffix)
    {
        prefix = "";
        suffix = "";
        var normalizedChars = new List<char>();
        var rawIndices = new List<int>();
        for (var i = 0; i < raw.Length; i++)
        {
            var normalized = LyricsText.Normalize(raw[i].ToString());
            foreach (var ch in normalized)
            {
                normalizedChars.Add(ch);
                rawIndices.Add(i);
            }
        }

        var norm = new string(normalizedChars.ToArray());
        if (suffixNorm.Length == 0 || norm.Length <= suffixNorm.Length)
        {
            return false;
        }

        if (!norm.EndsWith(suffixNorm, StringComparison.Ordinal))
        {
            return false;
        }

        var prefixLength = norm.Length - suffixNorm.Length;
        var suffixRawStart = rawIndices[prefixLength];
        prefix = raw[..suffixRawStart].Trim();
        suffix = raw[suffixRawStart..].Trim();
        return prefix.Length > 0 && suffix.Length > 0;
    }

    private static string[] SplitSegments(string raw)
    {
        return Regex.Split(raw, @"\s+")
            .Select(segment => segment.Trim())
            .Where(segment => LyricsText.Normalize(segment).Length > 0)
            .ToArray();
    }

    private static List<int> RangeList(int start, int endExclusive)
    {
        var result = new List<int>(Math.Max(0, endExclusive - start));
        for (var i = start; i < endExclusive; i++)
        {
            result.Add(i);
        }

        return result;
    }

    private sealed record AgreementState(Alignment?[,] Alignments, double[,] Agreement, string[] SungTexts);

    private static AgreementState ComputeAgreement(List<CandidateLyrics> parsed)
    {
        var count = parsed.Count;
        var alignments = new Alignment?[count, count];
        var agreement = new double[count, count];
        var sungTexts = new string[count];

        for (var i = 0; i < count; i++)
        {
            sungTexts[i] = SungText(parsed[i]);
        }

        for (var i = 0; i < count; i++)
        {
            for (var j = i + 1; j < count; j++)
            {
                // 外源歌词互相印证只看整体文本：各站对同一句的断行经常不同
                // （一方把两句并成一行），逐行比对会把内容一致但断行不同的
                // 来源误判成不相关。行级对齐只用于后面的投票与时间采样。
                var overall = LyricsText.Similarity(sungTexts[i], sungTexts[j]);
                if (overall >= SourceAgreementFloor)
                {
                    alignments[i, j] = Align(parsed[i].Lines, parsed[j].Lines);
                    agreement[i, j] = agreement[j, i] = overall;
                }
            }
        }

        return new AgreementState(alignments, agreement, sungTexts);
    }

    // 现场/翻唱版的歌词断行和结构与录音室版差别很大，作为候选基准时降权，
    // 避免它们凭“互相一致”挤掉与视频更吻合的录音室版本。
    private static bool IsVariantSource(string? title, string? album)
    {
        return VariantMarker.IsMatch(title ?? "")
            || VariantMarker.IsMatch(album ?? "");
    }

    private static bool IsVariantCandidate(LyricCandidate candidate)
    {
        return IsVariantSource(candidate.Title, candidate.Album);
    }

    private static Consensus? BuildConsensus(List<CandidateLyrics> parsed)
    {
        var state = ComputeAgreement(parsed);
        var medoid = PickMedoid(parsed, state.Agreement);
        return medoid < 0 ? null : BuildConsensusForMedoid(parsed, state, medoid);
    }

    private static List<Consensus> BuildConsensusCandidates(List<CandidateLyrics> parsed)
    {
        var state = ComputeAgreement(parsed);
        var results = new List<Consensus>();
        for (var medoid = 0; medoid < parsed.Count; medoid++)
        {
            var hasPeer = false;
            for (var j = 0; j < parsed.Count; j++)
            {
                if (j != medoid && state.Agreement[medoid, j] >= SourceAgreementFloor)
                {
                    hasPeer = true;
                    break;
                }
            }

            if (!hasPeer)
            {
                continue;
            }

            var consensus = BuildConsensusForMedoid(parsed, state, medoid);
            if (consensus != null)
            {
                results.Add(consensus);
            }
        }

        return results;
    }

    private static int PickMedoid(List<CandidateLyrics> parsed, double[,] agreement)
    {
        var count = parsed.Count;
        var weights = new double[count];
        for (var i = 0; i < count; i++)
        {
            weights[i] = IsVariantCandidate(parsed[i].Candidate) ? VariantSourceWeight : 1.0;
        }

        var medoid = -1;
        var medoidScore = 0.0;
        for (var i = 0; i < count; i++)
        {
            var total = 0.0;
            for (var j = 0; j < count; j++)
            {
                // 一致性未达门槛的来源（如繁简写法不同）不能参与基准评选，
                // 否则会把行切分更粗的来源推成基准。现场/翻唱版整组降权，
                // 否则它们只要互相印证就能把录音室版挤出基准。
                if (i != j && agreement[i, j] >= SourceAgreementFloor)
                {
                    total += agreement[i, j] * Math.Min(weights[i], weights[j]);
                }
            }

            if (total > medoidScore)
            {
                medoidScore = total;
                medoid = i;
            }
        }

        return medoid;
    }

    private static Consensus? BuildConsensusForMedoid(
        List<CandidateLyrics> parsed,
        AgreementState state,
        int medoid)
    {
        var alignments = state.Alignments;
        var agreement = state.Agreement;
        var sungTexts = state.SungTexts;
        var count = parsed.Count;

        var cohort = new List<int> { medoid };
        for (var j = 0; j < count; j++)
        {
            if (j != medoid && agreement[medoid, j] >= SourceAgreementFloor)
            {
                cohort.Add(j);
            }
        }

        if (cohort.Count < 2)
        {
            return null;
        }

        var medoidLines = parsed[medoid].Lines;
        var votes = new List<Dictionary<string, VoteBucket>>(medoidLines.Count);
        var timeSamples = new List<double>[medoidLines.Count];
        for (var i = 0; i < medoidLines.Count; i++)
        {
            votes.Add(new Dictionary<string, VoteBucket>(StringComparer.Ordinal));
            timeSamples[i] = new List<double>();
        }

        var support = new int[medoidLines.Count];
        for (var i = 0; i < medoidLines.Count; i++)
        {
            support[i] = 1;
            AddVote(votes[i], medoidLines[i].Norm, medoidLines[i].Raw);
            if (medoidLines[i].Time > 0)
            {
                timeSamples[i].Add(medoidLines[i].Time);
            }
        }

        foreach (var peer in cohort)
        {
            if (peer == medoid)
            {
                continue;
            }

            var peerText = sungTexts[peer];
            var covered = new bool[medoidLines.Count];
            var alignment = medoid < peer ? alignments[medoid, peer] : alignments[peer, medoid];
            if (alignment != null)
            {
                var medoidFirst = medoid < peer;
                foreach (var pair in alignment.Pairs)
                {
                    var medoidIndex = medoidFirst ? pair.AIndex : pair.BIndex;
                    var peerIndex = medoidFirst ? pair.BIndex : pair.AIndex;
                    var peerLine = parsed[peer].Lines[peerIndex];
                    var medoidLine = medoidLines[medoidIndex];
                    covered[medoidIndex] = true;
                    support[medoidIndex]++;

                    // 对方把多句并成一行时，这一整行不能当作基准行的文本
                    // 候选，否则会把基准来源的断行并掉；只计印证。
                    if (peerLine.Norm.Length > medoidLine.Norm.Length + 2)
                    {
                        AddVote(votes[medoidIndex], medoidLine.Norm, medoidLine.Raw);
                        continue;
                    }

                    AddVote(votes[medoidIndex], peerLine.Norm, peerLine.Raw);
                    if (peerLine.Time > 0
                        && SharesLineStart(medoidLine.Norm, peerLine.Norm, pair.Similarity))
                    {
                        timeSamples[medoidIndex].Add(peerLine.Time);
                    }
                }
            }

            // 断行不同导致行级对齐缺行时，只要整段歌词里包含这一行的
            // 完整文本，就视为该来源印证了同一句；显示仍用基准行断行。
            for (var i = 0; i < medoidLines.Count; i++)
            {
                if (covered[i])
                {
                    continue;
                }

                var norm = medoidLines[i].Norm;
                if (norm.Length >= 2 && peerText.Contains(norm, StringComparison.Ordinal))
                {
                    support[i]++;
                    AddVote(votes[i], norm, medoidLines[i].Raw);
                }
            }
        }

        var selectedNorm = new string?[medoidLines.Count];
        var selectedRaw = new string?[medoidLines.Count];
        var selectedTime = new double[medoidLines.Count];
        for (var i = 0; i < medoidLines.Count; i++)
        {
            if (support[i] < 2)
            {
                continue;
            }

            var bestNorm = medoidLines[i].Norm;
            var bestCount = -1;
            foreach (var (norm, bucket) in votes[i])
            {
                if (bucket.Count > bestCount
                    || (bucket.Count == bestCount && string.Equals(norm, medoidLines[i].Norm, StringComparison.Ordinal)))
                {
                    bestNorm = norm;
                    bestCount = bucket.Count;
                }
            }

            bestNorm = PreferMergedVote(medoidLines, votes, support, i, bestNorm);

            var raw = string.Equals(bestNorm, medoidLines[i].Norm, StringComparison.Ordinal)
                ? medoidLines[i].Raw
                : votes[i][bestNorm].Raw;

            // 两个来源可能把同一句拆成多行再合并投票；若胜出文本与基准行
            // 互为包含关系，保留更完整的一边，避免把被拆出去的字整段丢掉。
            if (!string.Equals(bestNorm, medoidLines[i].Norm, StringComparison.Ordinal)
                && (bestNorm.Contains(medoidLines[i].Norm, StringComparison.Ordinal)
                    || medoidLines[i].Norm.Contains(bestNorm, StringComparison.Ordinal))
                && medoidLines[i].Norm.Length > bestNorm.Length)
            {
                bestNorm = medoidLines[i].Norm;
                raw = medoidLines[i].Raw;
            }

            selectedNorm[i] = bestNorm;
            selectedRaw[i] = raw;
            selectedTime[i] = timeSamples[i].Count > 0
                ? MedianTime(timeSamples[i])
                : medoidLines[i].Time;
        }

        // 一段没有来源直接对齐的基准行，可能被两侧来源分别并进了相邻句
        // （前句带前半段、后句带后半段）。两侧扩展恰好拼满这一段时，
        // 把文本补到相邻两句上，丢弃中间行就不会丢字。
        for (var i = 0; i < medoidLines.Count; i++)
        {
            if (selectedNorm[i] != null)
            {
                continue;
            }

            var end = i;
            while (end + 1 < medoidLines.Count && selectedNorm[end + 1] == null)
            {
                end++;
            }

            var prev = i - 1;
            var next = end + 1;
            if (prev >= 0
                && next < medoidLines.Count
                && selectedNorm[prev] != null
                && selectedNorm[next] != null)
            {
                var run = ConcatNorm(medoidLines, i, end - i + 1);
                var prevBase = selectedNorm[prev]!;
                var nextBase = selectedNorm[next]!;
                string? prevVote = null;
                var prevLength = 0;
                foreach (var (norm, _) in votes[prev])
                {
                    if (norm.Length <= prevBase.Length
                        || !norm.StartsWith(prevBase, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var extension = norm[prevBase.Length..];
                    if (extension.Length > prevLength
                        && run.StartsWith(extension, StringComparison.Ordinal))
                    {
                        prevVote = norm;
                        prevLength = extension.Length;
                    }
                }

                string? nextVote = null;
                var nextLength = 0;
                foreach (var (norm, _) in votes[next])
                {
                    if (norm.Length <= nextBase.Length
                        || !norm.EndsWith(nextBase, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var extension = norm[..^nextBase.Length];
                    if (extension.Length > nextLength
                        && run.EndsWith(extension, StringComparison.Ordinal))
                    {
                        nextVote = norm;
                        nextLength = extension.Length;
                    }
                }

                if (prevVote != null
                    && nextVote != null
                    && prevLength + nextLength == run.Length)
                {
                    // 后句吸收的前缀如果正好是完整的基准行（如“爱过你”），
                    // 并进后句会让这几个字拖到后句起点才显示；把整行的
                    // 部分保留为独立行，用基准行自己的时间，前句只吸收前面半段。
                    var extension = nextVote[..^nextBase.Length];
                    var remaining = extension;
                    var keepFrom = end + 1;
                    for (var k = end; k >= i; k--)
                    {
                        var part = medoidLines[k].Norm;
                        if (part.Length == 0
                            || remaining.Length < part.Length
                            || !remaining.EndsWith(part, StringComparison.Ordinal))
                        {
                            break;
                        }

                        remaining = remaining[..^part.Length];
                        keepFrom = k;
                        if (remaining.Length == 0)
                        {
                            break;
                        }
                    }

                    var wholeLines = remaining.Length == 0 && keepFrom > i;
                    selectedNorm[prev] = prevVote;
                    selectedRaw[prev] = votes[prev][prevVote].Raw;
                    if (wholeLines)
                    {
                        for (var k = keepFrom; k <= end; k++)
                        {
                            selectedNorm[k] = medoidLines[k].Norm;
                            selectedRaw[k] = medoidLines[k].Raw;
                            selectedTime[k] = medoidLines[k].Time > 0
                                ? medoidLines[k].Time
                                : selectedTime[next];
                        }
                    }
                    else if (medoidLines[end].Norm.EndsWith(extension, StringComparison.Ordinal)
                        && TryFindFragmentLine(
                            parsed,
                            cohort,
                            extension,
                            medoidLines[i].Time > 0 ? medoidLines[i].Time : selectedTime[prev],
                            selectedTime[next],
                            out var fragmentRaw,
                            out var fragmentTime))
                    {
                        // 前缀是基准行内部的切分（如“在我生命爱过你”里的“爱过你”）：
                        // 它被某个来源作为独立行收录时，用那行自己的时间和文本，
                        // 不要让“爱过你”等到“失去你……”那一行才出现。
                        selectedNorm[end] = extension;
                        selectedRaw[end] = fragmentRaw;
                        selectedTime[end] = fragmentTime;
                    }
                    else
                    {
                        selectedNorm[next] = nextVote;
                        selectedRaw[next] = votes[next][nextVote].Raw;
                    }
                }
            }

            i = end;
        }

        var consensusLines = new List<LineItem>();
        for (var i = 0; i < medoidLines.Count; i++)
        {
            if (selectedNorm[i] != null)
            {
                consensusLines.Add(new LineItem(i, selectedRaw[i]!, selectedNorm[i]!, selectedTime[i]));
                continue;
            }

            // 没有第二个来源直接对齐的基准行默认丢弃；但来源切分不同时，
            // 这些行可能只是被上一行合并（已被 PreferMergedVote 覆盖），
            // 或作为前缀并入下一行的来源整句（如“爱过你”被并进
            // “爱过你 失去你我才知道要珍惜”）。后一种情况保留原行，
            // 用基准行自己的文本和时间，避免整段丢字。
            var end = i;
            while (end + 1 < medoidLines.Count && selectedNorm[end + 1] == null)
            {
                end++;
            }

            var covered = 0;
            if (i > 0 && selectedNorm[i - 1] != null)
            {
                var previous = selectedNorm[i - 1]!;
                var offset = previous.StartsWith(medoidLines[i - 1].Norm, StringComparison.Ordinal)
                    ? medoidLines[i - 1].Norm.Length
                    : previous.Length;
                covered = CoveredPrefix(previous, offset, medoidLines, i, end);
            }

            if (covered > 0)
            {
                i += covered - 1;
                continue;
            }

            var next = end + 1;
            if (next < medoidLines.Count && selectedNorm[next] != null)
            {
                var run = ConcatNorm(medoidLines, i, end - i + 1);
                var coveredByNext = selectedNorm[next]!.StartsWith(run, StringComparison.Ordinal);
                var attested = coveredByNext;
                if (!attested)
                {
                    foreach (var (norm, _) in votes[next])
                    {
                        if (norm.Length > run.Length
                            && norm.StartsWith(run, StringComparison.Ordinal))
                        {
                            attested = true;
                            break;
                        }
                    }
                }

                if (attested)
                {
                    if (!coveredByNext)
                    {
                        for (var k = i; k <= end; k++)
                        {
                            var time = medoidLines[k].Time > 0
                                ? medoidLines[k].Time
                                : selectedTime[next];
                            consensusLines.Add(new LineItem(k, medoidLines[k].Raw, medoidLines[k].Norm, time));
                        }
                    }
                }
            }

            i = end;
        }

        if (consensusLines.Count < 3)
        {
            return null;
        }

        var sources = cohort.Select(index => parsed[index].Candidate.Source).ToList();
        var durations = new List<double>();
        foreach (var index in cohort)
        {
            var value = parsed[index].Candidate.Duration;
            if (value > 0)
            {
                durations.Add(value);
            }
        }

        var duration = 0.0;
        if (durations.Count > 0)
        {
            durations.Sort();
            // 各来源曲长明显分歧说明命中了不同版本（如现场版），无法用曲长差估计片头偏移。
            if (durations[^1] - durations[0] <= 2.0)
            {
                duration = MedianTime(durations);
            }
        }

        return new Consensus(consensusLines, sources, parsed[medoid].Candidate, duration);
    }

    // 基准来源把一句拆成多行时，后面几行没有第二个来源对齐会被丢弃；
    // 若某个来源在同一行把整句合并回来了，优先采用它的完整文本，避免丢字。
    private static string PreferMergedVote(
        IReadOnlyList<LineItem> medoidLines,
        IReadOnlyList<Dictionary<string, VoteBucket>> votes,
        IReadOnlyList<int> support,
        int index,
        string currentBest)
    {
        var end = index + 1;
        while (end < medoidLines.Count && support[end] < 2)
        {
            end++;
        }

        if (end == index + 1)
        {
            return currentBest;
        }

        var current = medoidLines[index].Norm;
        string? best = null;
        var bestCovered = 0;
        var bestCount = -1;
        foreach (var (norm, bucket) in votes[index])
        {
            if (norm.Length <= current.Length
                || !norm.StartsWith(current, StringComparison.Ordinal))
            {
                continue;
            }

            var covered = 0;
            var position = current.Length;
            for (var k = index + 1; k < end; k++)
            {
                var part = medoidLines[k].Norm;
                var found = part.Length == 0
                    ? -1
                    : norm.IndexOf(part, position, StringComparison.Ordinal);
                if (found < 0)
                {
                    break;
                }

                position = found + part.Length;
                covered++;
            }

            if (covered == 0)
            {
                continue;
            }

            // 完整的合并文本不能再吞掉后面仍有独立支持的行，否则同一句会显示两次。
            if (end < medoidLines.Count
                && medoidLines[end].Norm.Length > 0
                && norm.Contains(medoidLines[end].Norm, StringComparison.Ordinal))
            {
                continue;
            }

            if (covered > bestCovered || (covered == bestCovered && bucket.Count > bestCount))
            {
                best = norm;
                bestCovered = covered;
                bestCount = bucket.Count;
            }
        }

        return best ?? currentBest;
    }

    private static int CoveredPrefix(
        string container,
        int offset,
        IReadOnlyList<LineItem> lines,
        int start,
        int end)
    {
        var position = offset;
        var covered = 0;
        for (var k = start; k <= end; k++)
        {
            var part = lines[k].Norm;
            if (part.Length == 0)
            {
                covered++;
                continue;
            }

            var found = container.IndexOf(part, position, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            position = found + part.Length;
            covered++;
        }

        return covered;
    }

    // 官方歌词可能把 AI 字幕的一行拆成两行（如“成了你的傀儡一年两年”+
    // “才看见我有多狼狈”），对齐只认后半句。直接换成官方短句会把这行里
    // 多出来的“一年两年”整段丢掉；若这个前缀能在上一条官方歌词末尾得到
    // 证实、且之前没有显示过，就把它保留在这一行，宁可晚一点也不能缺字。
    private static string KeepVerifiedPrefix(
        LineItem ai,
        IReadOnlyList<LineItem> official,
        LinePair pair,
        string officialRaw,
        string officialNorm,
        string previousShownNorm,
        bool singlePair)
    {
        if (!singlePair
            || pair.From != null
            || ai.Norm.Length <= officialNorm.Length
            || !ai.Norm.EndsWith(officialNorm, StringComparison.Ordinal))
        {
            return officialRaw;
        }

        var prefixNorm = ai.Norm[..^officialNorm.Length];
        var previous = pair.BIndex - 1;
        if (prefixNorm.Length == 0
            || previous < 0
            || previousShownNorm.Contains(prefixNorm, StringComparison.Ordinal)
            || !official[previous].Norm.EndsWith(prefixNorm, StringComparison.Ordinal)
            || !TrySplitBeforeSuffix(ai.Raw, officialNorm, out var prefix, out _))
        {
            return officialRaw;
        }

        return prefix + officialRaw;
    }

    private static string WrapDecorations(string source, string replacement)
    {
        var prefixEnd = 0;
        while (prefixEnd < source.Length
               && LyricsText.Normalize(source[prefixEnd].ToString()).Length == 0)
        {
            prefixEnd++;
        }

        var suffixStart = source.Length;
        while (suffixStart > prefixEnd
               && LyricsText.Normalize(source[suffixStart - 1].ToString()).Length == 0)
        {
            suffixStart--;
        }

        if (prefixEnd >= suffixStart)
        {
            return replacement;
        }

        return source[..prefixEnd] + replacement + source[suffixStart..];
    }

    // 同一句被来源拆/并成不同行时，只有起点相同的行（前缀关系或高度相似的同一行首）
    // 才能代表基准行的开始时间，否则会把后一段的时间当成行首。
    private static bool SharesLineStart(string medoidNorm, string peerNorm, double similarity)
    {
        if (medoidNorm.Length == 0 || peerNorm.Length == 0)
        {
            return false;
        }

        return medoidNorm.StartsWith(peerNorm, StringComparison.Ordinal)
            || peerNorm.StartsWith(medoidNorm, StringComparison.Ordinal)
            || (similarity >= 0.9 && medoidNorm[0] == peerNorm[0]);
    }

    // 在一组来源里找与片段完全同文的独立行；时间需落在本句与下一句之间，
    // 避免把同句在别处的重复出现当成本句。
    private static bool TryFindFragmentLine(
        IReadOnlyList<CandidateLyrics> parsed,
        IReadOnlyList<int> cohort,
        string fragment,
        double lower,
        double upper,
        out string raw,
        out double time)
    {
        raw = "";
        time = 0;
        if (fragment.Length == 0)
        {
            return false;
        }

        foreach (var peer in cohort)
        {
            foreach (var line in parsed[peer].Lines)
            {
                if (line.Time <= 0
                    || !string.Equals(line.Norm, fragment, StringComparison.Ordinal)
                    || line.Time < lower - 1.0
                    || line.Time > upper + 1.0)
                {
                    continue;
                }

                raw = line.Raw;
                time = line.Time;
                return true;
            }
        }

        return false;
    }

    private static double MedianTime(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1
            ? values[middle]
            : (values[middle - 1] + values[middle]) / 2;
    }

    private static void AddVote(Dictionary<string, VoteBucket> votes, string norm, string raw)
    {
        if (!votes.TryGetValue(norm, out var bucket))
        {
            bucket = new VoteBucket { Raw = raw };
            votes[norm] = bucket;
        }

        bucket.Count++;
    }


    private static Alignment Align(IReadOnlyList<LineItem> a, IReadOnlyList<LineItem> b)
    {
        var n = a.Count;
        var m = b.Count;
        var scores = new double[n + 1, m + 1];
        var choices = new byte[n + 1, m + 1];

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var best = scores[i - 1, j];
                var how = (byte)2;
                if (scores[i, j - 1] > best)
                {
                    best = scores[i, j - 1];
                    how = 3;
                }

                var similarity = LyricsText.Similarity(a[i - 1].Norm, b[j - 1].Norm);
                if (similarity >= LinePairFloor)
                {
                    var diagonal = scores[i - 1, j - 1] + similarity;
                    if (diagonal >= best)
                    {
                        best = diagonal;
                        how = 1;
                    }
                }

                scores[i, j] = best;
                choices[i, j] = how;
            }
        }

        var pairs = new List<LinePair>();
        var x = n;
        var y = m;
        while (x > 0 && y > 0)
        {
            switch (choices[x, y])
            {
                case 1:
                    pairs.Add(new LinePair(
                        x - 1,
                        y - 1,
                        LyricsText.Similarity(a[x - 1].Norm, b[y - 1].Norm)));
                    x--;
                    y--;
                    break;
                case 2:
                    x--;
                    break;
                case 3:
                    y--;
                    break;
                default:
                    x = 0;
                    y = 0;
                    break;
            }
        }

        pairs.Reverse();

        var matched = 0.0;
        var total = 0.0;
        foreach (var pair in pairs)
        {
            var left = a[pair.AIndex].Norm;
            var right = b[pair.BIndex].Norm;
            var max = Math.Max(left.Length, right.Length);
            if (max == 0)
            {
                continue;
            }

            total += max;
            matched += max - LyricsText.Distance(left, right);
        }

        return new Alignment(pairs, total > 0 ? Math.Max(0, matched) / total : 0);
    }

    private static List<LrcLine> ParseLrc(string lrc)
    {
        var result = new List<LrcLine>();
        if (string.IsNullOrWhiteSpace(lrc))
        {
            return result;
        }

        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿').Trim();
            if (line.Length == 0 || MetadataLine.IsMatch(line))
            {
                continue;
            }

            var time = -1.0;
            var prefix = TimestampPrefix.Match(line);
            if (prefix.Success)
            {
                time = ParseTimestamp(prefix);
            }

            while (TimestampPrefix.IsMatch(line))
            {
                line = TimestampPrefix.Replace(line, "", 1);
            }

            line = TimestampAnywhere.Replace(line, " ");
            line = InlineTag.Replace(line, "");
            line = line.Trim();
            if (line.Length > 0)
            {
                result.Add(new LrcLine(time, line));
            }
        }

        return result;
    }

    private static double ParseTimestamp(Match match)
    {
        var minutes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var fraction = match.Groups[3].Value;
        var fractionValue = fraction.Length == 0
            ? 0.0
            : int.Parse(fraction, CultureInfo.InvariantCulture) / Math.Pow(10, fraction.Length);
        return minutes * 60 + seconds + fractionValue;
    }

    private enum ScriptKind
    {
        Unknown,
        Cjk,
        Latin,
        Arabic,
        Cyrillic,
        Hangul,
    }

    private sealed record LineItem(
        int SourceIndex,
        string Raw,
        string Norm,
        double Time = 0,
        double From = 0,
        double To = 0);

    private sealed record LinePair(
        int AIndex,
        int BIndex,
        double Similarity,
        bool FromGap = false,
        string? TextOverride = null,
        double? From = null,
        double? To = null);

    private sealed record LrcLine(double Time, string Text);

    private sealed record Alignment(IReadOnlyList<LinePair> Pairs, double OverallSimilarity);

    private sealed record CandidateLyrics(LyricCandidate Candidate, List<LineItem> Lines);

    private sealed record Consensus(
        List<LineItem> Lines,
        List<string> Sources,
        LyricCandidate Candidate,
        double Duration);

    private sealed class VoteBucket
    {
        public int Count { get; set; }

        public string Raw { get; set; } = "";
    }
}
