using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BiliLyrics.Services;

public sealed record LyricsCacheLine(string Text, double Time);

public sealed record CachedLyrics(
    string Title,
    string Artist,
    string Album,
    IReadOnlyList<string> Sources,
    IReadOnlyList<LyricsCacheLine> Lines,
    string SongKey,
    string Hash,
    double Duration);

public static class LyricsCache
{
    // 共识算法（文本或行时间）或缓存内容结构变化后旧缓存会过期，提升版本使旧索引失效并重新生成。
    private const int CurrentVersion = 10;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildSongKey(SongQuery query)
    {
        var song = query.SongTitles.Count > 0 ? LyricsText.Normalize(query.SongTitles[0]) : "";
        var artist = query.Artists.Count > 0 ? LyricsText.Normalize(query.Artists[0]) : "";
        if (song.Length > 0 && artist.Length > 0)
        {
            return song + "|" + artist;
        }

        if (song.Length > 0)
        {
            return song;
        }

        if (query.SearchQueries.Count > 0)
        {
            return LyricsText.Normalize(query.SearchQueries[0]);
        }

        return LyricsText.Normalize(query.CleanTitle);
    }

    public static CachedLyrics? TryLoad(string? videoKey, string? songKey)
    {
        try
        {
            lock (Gate)
            {
                var root = EnsureRoot();
                var index = LoadIndex(root);
                string? hash = null;
                string? resolvedSongKey = null;
                if (!string.IsNullOrWhiteSpace(videoKey)
                    && index.Videos.TryGetValue(videoKey, out var mappedSong))
                {
                    resolvedSongKey = mappedSong;
                    index.Songs.TryGetValue(mappedSong, out hash);
                }

                if (hash == null
                    && !string.IsNullOrWhiteSpace(songKey)
                    && index.Songs.TryGetValue(songKey, out var songHash))
                {
                    hash = songHash;
                    resolvedSongKey ??= songKey;
                }

                if (hash == null || resolvedSongKey == null || !IsHash(hash))
                {
                    return null;
                }

                var content = ReadContent(root, hash);
                if (content?.Lines == null || content.Lines.Count < 3)
                {
                    return null;
                }

                var lines = new List<LyricsCacheLine>(content.Lines.Count);
                foreach (var line in content.Lines)
                {
                    if (line == null || string.IsNullOrWhiteSpace(line.Text))
                    {
                        continue;
                    }

                    lines.Add(new LyricsCacheLine(line.Text, line.Time));
                }

                if (lines.Count < 3)
                {
                    return null;
                }

                return new CachedLyrics(
                    content.Title ?? "",
                    content.Artist ?? "",
                    content.Album ?? "",
                    content.Sources ?? new List<string>(),
                    lines,
                    resolvedSongKey,
                    hash,
                    content.Duration);
            }
        }
        catch
        {
            return null;
        }
    }

    public static string? Store(
        string? videoKey,
        string? songKey,
        LyricCandidate candidate,
        IReadOnlyList<string> sources,
        IReadOnlyList<LyricsCacheLine> lines,
        double duration)
    {
        try
        {
            var normalized = new List<string>(lines.Count);
            foreach (var line in lines)
            {
                var norm = LyricsText.Normalize(line.Text);
                if (norm.Length > 0)
                {
                    normalized.Add(norm);
                }
            }

            if (normalized.Count < 3)
            {
                return null;
            }

            var hash = ComputeHash(normalized);
            lock (Gate)
            {
                var root = EnsureRoot();
                var index = LoadIndex(root);
                var changed = false;
                if (!string.IsNullOrWhiteSpace(songKey)
                    && (!index.Songs.TryGetValue(songKey, out var existingHash)
                        || !string.Equals(existingHash, hash, StringComparison.Ordinal)))
                {
                    index.Songs[songKey] = hash;
                    changed = true;
                }

                if (!string.IsNullOrWhiteSpace(videoKey)
                    && !string.IsNullOrWhiteSpace(songKey)
                    && (!index.Videos.TryGetValue(videoKey, out var existingSong)
                        || !string.Equals(existingSong, songKey, StringComparison.Ordinal)))
                {
                    index.Videos[videoKey] = songKey;
                    changed = true;
                }

                var content = new CacheContent
                {
                    Title = candidate.Title,
                    Artist = candidate.Artist,
                    Album = candidate.Album,
                    Duration = duration,
                    Sources = sources.ToList(),
                    Lines = lines
                        .Select(line => new CacheLine { Text = line.Text, Time = line.Time })
                        .ToList(),
                };
                WriteAtomic(
                    Path.Combine(root, hash + ".json"),
                    JsonSerializer.Serialize(content, JsonOptions));
                if (changed)
                {
                    SaveIndex(root, index);
                }
            }

            return hash;
        }
        catch
        {
            return null;
        }
    }

    public static void Link(string? videoKey, string? songKey, CachedLyrics cached)
    {
        try
        {
            lock (Gate)
            {
                var root = EnsureRoot();
                var index = LoadIndex(root);
                var changed = false;
                if (!string.IsNullOrWhiteSpace(videoKey)
                    && (!index.Videos.TryGetValue(videoKey, out var existingSong)
                        || !string.Equals(existingSong, cached.SongKey, StringComparison.Ordinal)))
                {
                    index.Videos[videoKey] = cached.SongKey;
                    changed = true;
                }

                if (!string.IsNullOrWhiteSpace(songKey)
                    && (!index.Songs.TryGetValue(songKey, out var existingHash)
                        || !string.Equals(existingHash, cached.Hash, StringComparison.Ordinal)))
                {
                    index.Songs[songKey] = cached.Hash;
                    changed = true;
                }

                if (changed)
                {
                    SaveIndex(root, index);
                }
            }
        }
        catch
        {
        }
    }

    private static string EnsureRoot()
    {
        var root = AppPaths.LyricsDirectory;
        Directory.CreateDirectory(root);
        return root;
    }

    private static CacheIndex LoadIndex(string root)
    {
        try
        {
            var path = Path.Combine(root, "index.json");
            if (!File.Exists(path))
            {
                return new CacheIndex();
            }

            var index = JsonSerializer.Deserialize<CacheIndex>(File.ReadAllText(path), JsonOptions);
            if (index == null || index.Version != CurrentVersion)
            {
                return new CacheIndex();
            }

            index.Videos ??= new Dictionary<string, string>(StringComparer.Ordinal);
            index.Songs ??= new Dictionary<string, string>(StringComparer.Ordinal);
            return index;
        }
        catch
        {
            return new CacheIndex();
        }
    }

    private static void SaveIndex(string root, CacheIndex index)
    {
        WriteAtomic(
            Path.Combine(root, "index.json"),
            JsonSerializer.Serialize(index, JsonOptions));
    }

    private static CacheContent? ReadContent(string root, string hash)
    {
        try
        {
            var path = Path.Combine(root, hash + ".json");
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<CacheContent>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    private static string ComputeHash(IEnumerable<string> lines)
    {
        var text = string.Join("\n", lines);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool IsHash(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class CacheIndex
    {
        public int Version { get; set; } = CurrentVersion;

        public Dictionary<string, string> Videos { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Songs { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CacheContent
    {
        public string? Title { get; set; }

        public string? Artist { get; set; }

        public string? Album { get; set; }

        public double Duration { get; set; }

        public List<string>? Sources { get; set; }

        public List<CacheLine>? Lines { get; set; }
    }

    private sealed class CacheLine
    {
        public string? Text { get; set; }

        public double Time { get; set; }
    }
}
