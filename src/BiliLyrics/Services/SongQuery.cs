using System.Text.RegularExpressions;

namespace BiliLyrics.Services;

public sealed class SongQuery
{
    private static readonly Regex BookTitleRegex = new("《([^》]{1,60})》", RegexOptions.Compiled);
    private static readonly Regex BracketRegex = new("【[^】]{0,80}】|\\[[^\\]]{0,80}\\]", RegexOptions.Compiled);
    private static readonly Regex SiteSuffixRegex = new(
        @"[\s\-–—_|｜]*哔哩哔哩[\s\-–—_|｜]*bilibili\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BilibiliSuffixRegex = new(
        @"[\s\-–—_|｜]*(?:bilibili|哔哩哔哩)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GenericCutRegex = new(
        @"(?i)(?<![a-z])(?:official|offical|music\s*video|mv|live|hi-?res|hires|hd|hq|4k|8k|1080p|720p|music|video|song|audio)(?![a-z])"
        + "|官方|高清|超清|无损|音质|高音质|中字|字幕|歌词|完整版|纯享|翻唱|原唱|动态歌词|预告|花絮|收藏|搬运|视频|现场",
        RegexOptions.Compiled);
    private static readonly Regex SpacedDashRegex = new(@"\s+[-–—]\s+", RegexOptions.Compiled);
    private static readonly Regex ArtistTailSplitRegex = new(@"\s+[-–—]\s*", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    private SongQuery(
        string cleanTitle,
        IReadOnlyList<string> searchQueries,
        IReadOnlyList<string> songTitles,
        IReadOnlyList<string> artists)
    {
        CleanTitle = cleanTitle;
        SearchQueries = searchQueries;
        SongTitles = songTitles;
        Artists = artists;
    }

    public string CleanTitle { get; }

    public IReadOnlyList<string> SearchQueries { get; }

    public IReadOnlyList<string> SongTitles { get; }

    public IReadOnlyList<string> Artists { get; }

    public static SongQuery? Parse(string? documentTitle)
    {
        if (string.IsNullOrWhiteSpace(documentTitle))
        {
            return null;
        }

        var text = documentTitle.Trim();
        for (var i = 0; i < 2; i++)
        {
            text = SiteSuffixRegex.Replace(text, "");
            text = BilibiliSuffixRegex.Replace(text, "");
        }

        text = text.Trim(' ', '\t', '_', '-', '–', '—', '|', '｜', ':', '：');
        if (text.Length == 0)
        {
            return null;
        }

        var songs = new List<string>();
        var artists = new List<string>();
        var queries = new List<string>();

        var book = BookTitleRegex.Match(text);
        if (book.Success)
        {
            var song = book.Groups[1].Value.Trim();
            if (song.Length > 0)
            {
                songs.Add(song);
            }

            AddArtist(artists, ParseArtist(text[..book.Index]));

            var after = ParseArtistAfter(text[(book.Index + book.Length)..]);
            if (after != null && !artists.Contains(after, StringComparer.Ordinal))
            {
                artists.Add(after);
            }

            if (songs.Count > 0 && artists.Count > 0)
            {
                queries.Add(songs[0] + " " + artists[0]);
            }

            if (songs.Count > 0)
            {
                queries.Add(songs[0]);
            }
        }
        else
        {
            var plain = BracketRegex.Replace(text, " ");
            plain = WhitespaceRegex.Replace(plain, " ").Trim();
            plain = plain.Trim(' ', '\t', '_', '-', '–', '—', '|', '｜', ':', '：');

            var parts = SpacedDashRegex.Split(plain)
                .Select(part => ParseArtist(part))
                .Where(part => part != null)
                .Select(part => part!)
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToList();

            if (parts.Count == 2)
            {
                songs.Add(parts[0]);
                songs.Add(parts[1]);
                artists.Add(parts[1]);
                artists.Add(parts[0]);
                queries.Add(parts[0] + " " + parts[1]);
            }
            else if (parts.Count == 1)
            {
                songs.Add(parts[0]);
                queries.Add(parts[0]);
            }

            if (queries.Count == 0 && plain.Length > 0)
            {
                queries.Add(plain);
            }
        }

        var uniqueQueries = queries
            .Select(query => WhitespaceRegex.Replace(query, " ").Trim())
            .Where(query => query.Length is > 0 and <= 80)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();
        if (uniqueQueries.Count == 0)
        {
            return null;
        }

        return new SongQuery(
            text,
            uniqueQueries,
            songs.Distinct(StringComparer.Ordinal).ToList(),
            artists.Distinct(StringComparer.Ordinal).ToList());
    }

    private static string? ParseArtist(string value)
    {
        var text = BracketRegex.Replace(value, " ");
        text = WhitespaceRegex.Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var cut = GenericCutRegex.Match(text);
        var head = cut.Success ? text[..cut.Index] : text;
        head = head.Trim(' ', '\t', '_', '-', '–', '—', '|', '｜', ':', '：', '~', '～', '·', '　');
        if (head.Length is < 1 or > 30)
        {
            return null;
        }

        if (head.All(ch => char.IsDigit(ch) || char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
        {
            return null;
        }

        return head;
    }

    private static string? ParseArtistAfter(string after)
    {
        var text = after.TrimStart(' ', '\t', '_', '-', '–', '—', '|', '｜', ':', '：', '~', '～', '　');
        if (text.Length == 0)
        {
            return null;
        }

        var segment = ArtistTailSplitRegex.Split(text)[0];
        return ParseArtist(segment);
    }

    private static void AddArtist(List<string> artists, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var tokens = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2)
        {
            var last = tokens[^1];
            var prefix = string.Join(" ", tokens[..^1]);
            if (last.Length is >= 2 and <= 8
                && ContainsCjk(last)
                && prefix.Length >= last.Length * 2
                && !artists.Contains(last, StringComparer.Ordinal))
            {
                artists.Add(last);
            }
        }

        if (!artists.Contains(value, StringComparer.Ordinal))
        {
            artists.Add(value);
        }
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '一' and <= '鿿')
            {
                return true;
            }
        }

        return false;
    }
}
