using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiliLyrics.Services;

public sealed record LyricCandidate(
    string Source,
    string Title,
    string Artist,
    string Album,
    string LrcText,
    double Duration = 0);

public interface ILyricsSource
{
    string Name { get; }

    Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken);
}

public static class LyricsLookup
{
    private static readonly ILyricsSource[] Sources =
    {
        new NetEaseLyricsSource(),
        new QqMusicLyricsSource(),
        new KugouLyricsSource(),
        new LrclibLyricsSource(),
        new BaiduSearchLyricsSource(),
    };

    public static async Task<IReadOnlyList<LyricCandidate>> FindAsync(
        SongQuery query,
        CancellationToken cancellationToken)
    {
        var tasks = Sources
            .Select(source => FindSafeAsync(source, query, cancellationToken))
            .ToArray();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var candidates = new List<LyricCandidate>();
        foreach (var result in results)
        {
            if (result != null)
            {
                candidates.Add(result);
            }
        }

        return candidates;
    }

    private static async Task<LyricCandidate?> FindSafeAsync(
        ILyricsSource source,
        SongQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            return await source.FindAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

internal static class LyricsHttp
{
    public static readonly HttpClient Client = CreateClient();

    public static async Task<string> GetAsync(
        string url,
        string? referer,
        CancellationToken cancellationToken,
        string? userAgent = null,
        string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(referer))
        {
            request.Headers.Referrer = new Uri(referer);
        }

        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await Client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> PostFormAsync(
        string url,
        IEnumerable<KeyValuePair<string, string>> values,
        string? referer,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(values),
        };
        if (!string.IsNullOrWhiteSpace(referer))
        {
            request.Headers.Referrer = new Uri(referer);
        }

        using var response = await Client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(6),
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        return client;
    }
}

internal static class LyricsMatch
{
    private static readonly char[] ArtistSeparators =
    {
        '/', '\\', '、', ',', '，', '&', '＆', ';', '；', '|', '｜', '+',
    };

    // 视频标题没标版本时，优先选原版歌词：翻唱、现场、改编等版本常把
    // 段落结构改掉，拿它们的词去订正字幕会错位。
    private static readonly Regex VersionMarkerRegex = new(
        @"翻唱|翻自|改编|重制|现场|演唱会|伴奏|纯音乐|片段|剪辑|加速|慢速|降调|升调"
        + @"|(?<![a-z])(?:cover|live|remix|dj|instrumental|karaoke|acoustic)(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int? Score(SongQuery query, string name, string artist, int index)
    {
        var normalizedName = LyricsText.Normalize(name);
        if (normalizedName.Length == 0)
        {
            return null;
        }

        var score = 0;
        if (query.SongTitles.Count > 0)
        {
            var bestTitle = 0;
            foreach (var song in query.SongTitles)
            {
                var normalizedSong = LyricsText.Normalize(song);
                if (normalizedSong.Length == 0)
                {
                    continue;
                }

                if (normalizedName == normalizedSong)
                {
                    bestTitle = Math.Max(bestTitle, 150);
                }
                else if (normalizedName.Contains(normalizedSong))
                {
                    bestTitle = Math.Max(bestTitle, 110);
                }
                else if (normalizedName.Length >= 2 && normalizedSong.Contains(normalizedName))
                {
                    bestTitle = Math.Max(bestTitle, 90);
                }
                else if (LyricsText.Similarity(normalizedName, normalizedSong) >= 0.7)
                {
                    bestTitle = Math.Max(bestTitle, 50);
                }
            }

            if (bestTitle == 0)
            {
                return null;
            }

            score += bestTitle;
        }

        if (query.Artists.Count > 0 && !string.IsNullOrWhiteSpace(artist))
        {
            // 歌手对不上就宁可不订正：翻唱、改编版的歌词套到原曲上会错位。
            if (!ArtistMatches(query, artist))
            {
                return null;
            }

            score += 40;
        }

        foreach (Match marker in VersionMarkerRegex.Matches(name))
        {
            if (!query.CleanTitle.Contains(marker.Value, StringComparison.OrdinalIgnoreCase))
            {
                score -= 60;
            }
        }

        return score * 10 - index;
    }

    private static bool ArtistMatches(SongQuery query, string artist)
    {
        var tokens = artist
            .Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(LyricsText.Normalize)
            .Where(token => token.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tokens.Count == 0)
        {
            return true;
        }

        foreach (var queryArtist in query.Artists)
        {
            var normalized = LyricsText.Normalize(queryArtist);
            if (normalized.Length == 0)
            {
                continue;
            }

            if (normalized.Length == 1)
            {
                if (tokens.Contains(normalized, StringComparer.Ordinal))
                {
                    return true;
                }

                continue;
            }

            foreach (var token in tokens)
            {
                if (token.Contains(normalized, StringComparison.Ordinal)
                    || normalized.Contains(token, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static T? Pick<T>(SongQuery query, IReadOnlyList<T> items, Func<T, string> name, Func<T, string> artist)
        where T : class
    {
        T? best = null;
        var bestScore = int.MinValue;
        for (var i = 0; i < items.Count; i++)
        {
            var score = Score(query, name(items[i]), artist(items[i]), i);
            if (score == null)
            {
                continue;
            }

            if (score.Value > bestScore)
            {
                bestScore = score.Value;
                best = items[i];
            }
        }

        return best;
    }
}

internal static class JsonValue
{
    public static double Number(JsonElement element, string name)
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

    public static string? Scalar(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    public static JsonElement? Object(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;
    }

    public static IEnumerable<JsonElement> Array(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray();
        }

        return System.Array.Empty<JsonElement>();
    }
}

internal sealed class NetEaseLyricsSource : ILyricsSource
{
    private sealed record SongHit(string Id, string Name, string Artist, string Album, double Duration);

    public string Name => "网易云";

    public async Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken)
    {
        foreach (var keyword in query.SearchQueries)
        {
            var songs = await SearchAsync(keyword, cancellationToken).ConfigureAwait(false);
            var best = LyricsMatch.Pick(query, songs, song => song.Name, song => song.Artist);
            if (best == null)
            {
                continue;
            }

            var lrc = await FetchLyricAsync(best.Id, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(lrc))
            {
                continue;
            }

            return new LyricCandidate(Name, best.Name, best.Artist, best.Album, lrc, best.Duration);
        }

        return null;
    }

    private static async Task<List<SongHit>> SearchAsync(string keyword, CancellationToken cancellationToken)
    {
        var hits = new List<SongHit>();
        try
        {
            var text = await LyricsHttp.PostFormAsync(
                "https://music.163.com/api/cloudsearch/pc",
                new[]
                {
                    new KeyValuePair<string, string>("s", keyword),
                    new KeyValuePair<string, string>("type", "1"),
                    new KeyValuePair<string, string>("limit", "8"),
                    new KeyValuePair<string, string>("offset", "0"),
                },
                "https://music.163.com/",
                cancellationToken).ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            var result = JsonValue.Object(document.RootElement, "result");
            if (result == null)
            {
                return hits;
            }

            foreach (var item in JsonValue.Array(result.Value, "songs"))
            {
                var id = JsonValue.Scalar(item, "id");
                var name = JsonValue.Scalar(item, "name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var artists = new List<string>();
                var artistArray = JsonValue.Array(item, "ar").ToList();
                if (artistArray.Count == 0)
                {
                    artistArray = JsonValue.Array(item, "artists").ToList();
                }

                foreach (var artist in artistArray)
                {
                    var artistName = JsonValue.Scalar(artist, "name");
                    if (!string.IsNullOrWhiteSpace(artistName))
                    {
                        artists.Add(WebUtility.HtmlDecode(artistName));
                    }
                }

                var album = "";
                var albumObject = JsonValue.Object(item, "al") ?? JsonValue.Object(item, "album");
                if (albumObject != null)
                {
                    album = JsonValue.Scalar(albumObject.Value, "name") ?? "";
                }

                hits.Add(new SongHit(
                    id!,
                    WebUtility.HtmlDecode(name!),
                    string.Join(",", artists),
                    WebUtility.HtmlDecode(album),
                    JsonValue.Number(item, "dt") / 1000.0));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            hits.Clear();
        }

        return hits;
    }

    private static async Task<string?> FetchLyricAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://music.163.com/api/song/lyric?id=" + Uri.EscapeDataString(id)
                + "&lv=-1&kv=-1&tv=-1";
            var text = await LyricsHttp
                .GetAsync(url, "https://music.163.com/", cancellationToken)
                .ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            var lrc = JsonValue.Object(document.RootElement, "lrc");
            if (lrc == null)
            {
                return null;
            }

            return JsonValue.Scalar(lrc.Value, "lyric");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class QqMusicLyricsSource : ILyricsSource
{
    private sealed record SongHit(string Mid, string Name, string Artist, string Album, double Duration);

    private static readonly Regex Base64Regex = new("^[A-Za-z0-9+/=\\s]+$", RegexOptions.Compiled);

    public string Name => "QQ音乐";

    public async Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken)
    {
        foreach (var keyword in query.SearchQueries)
        {
            var songs = await SearchAsync(keyword, cancellationToken).ConfigureAwait(false);
            var best = LyricsMatch.Pick(query, songs, song => song.Name, song => song.Artist);
            if (best == null)
            {
                continue;
            }

            var lrc = await FetchLyricAsync(best.Mid, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(lrc))
            {
                continue;
            }

            return new LyricCandidate(Name, best.Name, best.Artist, best.Album, lrc, best.Duration);
        }

        return null;
    }

    private static async Task<List<SongHit>> SearchAsync(string keyword, CancellationToken cancellationToken)
    {
        var hits = new List<SongHit>();
        try
        {
            var url = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?"
                + "p=1&n=8&format=json&w=" + Uri.EscapeDataString(keyword);
            var text = await LyricsHttp
                .GetAsync(url, "https://y.qq.com/", cancellationToken)
                .ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            var data = JsonValue.Object(document.RootElement, "data");
            var song = data == null ? null : JsonValue.Object(data.Value, "song");
            if (song == null)
            {
                return hits;
            }

            foreach (var item in JsonValue.Array(song.Value, "list"))
            {
                var mid = JsonValue.Scalar(item, "songmid");
                var name = JsonValue.Scalar(item, "songname");
                if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var artists = new List<string>();
                foreach (var singer in JsonValue.Array(item, "singer"))
                {
                    var artistName = JsonValue.Scalar(singer, "name");
                    if (!string.IsNullOrWhiteSpace(artistName))
                    {
                        artists.Add(WebUtility.HtmlDecode(artistName));
                    }
                }

                hits.Add(new SongHit(
                    mid!,
                    WebUtility.HtmlDecode(name!),
                    string.Join(",", artists),
                    WebUtility.HtmlDecode(JsonValue.Scalar(item, "albumname") ?? ""),
                    JsonValue.Number(item, "interval")));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            hits.Clear();
        }

        return hits;
    }

    private static async Task<string?> FetchLyricAsync(string mid, CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?"
                + "songmid=" + Uri.EscapeDataString(mid)
                + "&g_tk=5381&format=json&inCharset=utf8&outCharset=utf-8&nobase64=1";
            var text = await LyricsHttp
                .GetAsync(url, "https://y.qq.com/portal/player.html", cancellationToken)
                .ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            var lyric = JsonValue.Scalar(document.RootElement, "lyric");
            if (string.IsNullOrWhiteSpace(lyric))
            {
                return null;
            }

            var decoded = WebUtility.HtmlDecode(lyric).Trim();
            if (!decoded.Contains('[') && !decoded.Contains('\n')
                && decoded.Length > 16
                && decoded.Length % 4 == 0
                && Base64Regex.IsMatch(decoded))
            {
                try
                {
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(decoded));
                }
                catch
                {
                }
            }

            return decoded;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class KugouLyricsSource : ILyricsSource
{
    private sealed record SongHit(string Hash, string Name, string Artist, string Duration);

    private static readonly Regex TagRegex = new("<[^>]+>", RegexOptions.Compiled);

    public string Name => "酷狗";

    public async Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken)
    {
        foreach (var keyword in query.SearchQueries)
        {
            var songs = await SearchAsync(keyword, cancellationToken).ConfigureAwait(false);
            var best = LyricsMatch.Pick(query, songs, song => song.Name, song => song.Artist);
            if (best == null)
            {
                continue;
            }

            var lrc = await FetchLyricAsync(best, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(lrc))
            {
                continue;
            }

            var seconds = double.TryParse(
                best.Duration,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : 0;
            return new LyricCandidate(Name, best.Name, best.Artist, "", lrc, seconds);
        }

        return null;
    }

    private static async Task<List<SongHit>> SearchAsync(string keyword, CancellationToken cancellationToken)
    {
        var hits = new List<SongHit>();
        try
        {
            var url = "https://songsearch.kugou.com/song_search_v2?"
                + "keyword=" + Uri.EscapeDataString(keyword)
                + "&page=1&pagesize=8&platform=WebFilter&userid=0&clientver=2000"
                + "&iscorrection=1&privilege_filter=0&filter=10";
            var text = await LyricsHttp
                .GetAsync(url, null, cancellationToken)
                .ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            var data = JsonValue.Object(document.RootElement, "data");
            if (data == null)
            {
                return hits;
            }

            foreach (var item in JsonValue.Array(data.Value, "lists"))
            {
                var hash = JsonValue.Scalar(item, "FileHash");
                var name = JsonValue.Scalar(item, "SongName");
                if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                name = TagRegex.Replace(WebUtility.HtmlDecode(name), "");
                var artist = TagRegex.Replace(WebUtility.HtmlDecode(JsonValue.Scalar(item, "SingerName") ?? ""), "");
                hits.Add(new SongHit(hash!, name.Trim(), artist.Trim(), JsonValue.Scalar(item, "Duration") ?? ""));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            hits.Clear();
        }

        return hits;
    }

    private static async Task<string?> FetchLyricAsync(SongHit song, CancellationToken cancellationToken)
    {
        try
        {
            var searchUrl = "https://lyrics.kugou.com/search?"
                + "ver=1&man=yes&client=pc"
                + "&keyword=" + Uri.EscapeDataString((song.Name + " " + song.Artist).Trim())
                + "&duration=" + Uri.EscapeDataString(song.Duration)
                + "&hash=" + Uri.EscapeDataString(song.Hash);
            var searchText = await LyricsHttp
                .GetAsync(searchUrl, null, cancellationToken)
                .ConfigureAwait(false);

            string? id = null;
            string? accessKey = null;
            using (var document = JsonDocument.Parse(searchText))
            {
                foreach (var candidate in JsonValue.Array(document.RootElement, "candidates"))
                {
                    id = JsonValue.Scalar(candidate, "id");
                    accessKey = JsonValue.Scalar(candidate, "accesskey");
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(accessKey))
                    {
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey))
            {
                return null;
            }

            var downloadUrl = "https://lyrics.kugou.com/download?"
                + "ver=1&client=pc&fmt=lrc&charset=utf8"
                + "&id=" + Uri.EscapeDataString(id)
                + "&accesskey=" + Uri.EscapeDataString(accessKey);
            var downloadText = await LyricsHttp
                .GetAsync(downloadUrl, null, cancellationToken)
                .ConfigureAwait(false);

            using var downloadDocument = JsonDocument.Parse(downloadText);
            var content = JsonValue.Scalar(downloadDocument.RootElement, "content");
            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            var bytes = Convert.FromBase64String(content);
            return Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class LrclibLyricsSource : ILyricsSource
{
    private sealed record SongHit(string Name, string Artist, string Album, string Lrc, double Duration);

    public string Name => "LRCLIB";

    public async Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken)
    {
        foreach (var keyword in query.SearchQueries)
        {
            var hits = await SearchAsync(keyword, cancellationToken).ConfigureAwait(false);
            var best = LyricsMatch.Pick(query, hits, song => song.Name, song => song.Artist);
            if (best == null)
            {
                continue;
            }

            return new LyricCandidate(Name, best.Name, best.Artist, best.Album, best.Lrc, best.Duration);
        }

        return null;
    }

    private static async Task<List<SongHit>> SearchAsync(string keyword, CancellationToken cancellationToken)
    {
        var hits = new List<SongHit>();
        try
        {
            var url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(keyword);
            var text = await LyricsHttp
                .GetAsync(url, "https://lrclib.net/", cancellationToken)
                .ConfigureAwait(false);

            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return hits;
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = JsonValue.Scalar(item, "trackName");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var lrc = JsonValue.Scalar(item, "syncedLyrics");
                if (string.IsNullOrWhiteSpace(lrc))
                {
                    lrc = JsonValue.Scalar(item, "plainLyrics");
                }

                if (string.IsNullOrWhiteSpace(lrc))
                {
                    continue;
                }

                hits.Add(new SongHit(
                    name!,
                    JsonValue.Scalar(item, "artistName") ?? "",
                    JsonValue.Scalar(item, "albumName") ?? "",
                    lrc!,
                    JsonValue.Number(item, "duration")));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            hits.Clear();
        }

        return hits;
    }
}

// 百度搜索结果里的音乐卡片带有完整歌词（通常来自百度百科/曲库），且不
// 像百科站那样有安全验证。把它作为额外的一路文本来源，主站接口失败或
// 只回来一份歌词时仍能凑成共识。
internal sealed class BaiduSearchLyricsSource : ILyricsSource
{
    private const string DesktopUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    // 百度搜索结果页不带这个 BFESS 指纹 cookie 会跳“百度安全验证”，
    // 从首页新领的 BAIDUID 不够用。
    private const string BaiduCookies =
        "BAIDUID_BFESS=CBC6954ED00F458D16BAE13D470913CE:FG=1; "
        + "PSTM=1796655966; BIDUPSID=CBC6954ED00F458D16BAE13D470913CE; "
        + "BAIDUID=CBC6954ED00F458D4CE528C6B3975E8A:FG=1";

    private static readonly Regex LyricsArrayPattern = new(
        "\"lyrics\"\\s*:\\s*\\[(.*?)\\]",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NamePattern = new(
        "\"name\"\\s*:\\s*\"([^\"]*)\"",
        RegexOptions.Compiled);
    private static readonly Regex SingerPattern = new(
        "\"singer\"\\s*:\\s*\"([^\"]*)\"",
        RegexOptions.Compiled);

    private const string SourceName = "百度";

    public string Name => SourceName;

    public async Task<LyricCandidate?> FindAsync(SongQuery query, CancellationToken cancellationToken)
    {
        foreach (var keyword in BuildQueries(query))
        {
            string html;
            try
            {
                html = await LyricsHttp.GetAsync(
                    "https://www.baidu.com/s?wd=" + Uri.EscapeDataString(keyword),
                    "https://www.baidu.com/",
                    cancellationToken,
                    DesktopUserAgent,
                    BaiduCookies).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            var candidate = Parse(query, html);
            if (candidate != null)
            {
                return candidate;
            }
        }

        return null;
    }

    private static List<string> BuildQueries(SongQuery query)
    {
        var queries = new List<string>();
        foreach (var search in query.SearchQueries)
        {
            if (string.IsNullOrWhiteSpace(search))
            {
                continue;
            }

            var keyword = search.Trim() + " 歌词";
            if (!queries.Contains(keyword))
            {
                queries.Add(keyword);
            }
        }

        return queries;
    }

    private static LyricCandidate? Parse(SongQuery query, string html)
    {
        var decoded = WebUtility.HtmlDecode(html);
        LyricCandidate? best = null;
        var bestScore = int.MinValue;
        foreach (Match match in LyricsArrayPattern.Matches(decoded))
        {
            var lines = ParseLines(match.Groups[1].Value);
            if (lines.Count < 3)
            {
                continue;
            }

            var prefix = decoded[Math.Max(0, match.Index - 4000)..match.Index];
            var name = LastValue(NamePattern, prefix);
            var singer = LastValue(SingerPattern, prefix);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // 搜索结果里认不出歌手的卡片不可信，宁可不订正也不能套错版本。
            if (query.Artists.Count > 0 && string.IsNullOrWhiteSpace(singer))
            {
                continue;
            }

            var score = LyricsMatch.Score(query, name, singer ?? "", 0);
            if (score == null)
            {
                continue;
            }

            if (lines.Count > 0
                && lines[0].Contains(" - ", StringComparison.Ordinal)
                && (lines[0].Contains(name, StringComparison.Ordinal)
                    || (!string.IsNullOrWhiteSpace(singer)
                        && lines[0].Contains(singer, StringComparison.Ordinal))))
            {
                lines.RemoveAt(0);
            }

            if (lines.Count < 3)
            {
                continue;
            }

            if (best != null && score.Value <= bestScore)
            {
                continue;
            }

            best = new LyricCandidate(SourceName, name, singer ?? "", "", string.Join("\n", lines));
            bestScore = score.Value;
        }

        return best;
    }

    private static string? LastValue(Regex pattern, string text)
    {
        string? value = null;
        foreach (Match match in pattern.Matches(text))
        {
            value = match.Groups[1].Value;
        }

        return value;
    }

    private static List<string> ParseLines(string arrayBody)
    {
        var lines = new List<string>();
        try
        {
            using var document = JsonDocument.Parse("[" + arrayBody + "]");
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return lines;
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var text = item.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var trimmed = text.Trim();
                if (trimmed.StartsWith("ISRC", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                lines.Add(trimmed);
            }
        }
        catch
        {
            lines.Clear();
        }

        return lines;
    }
}
