using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace BiliLyrics.Windows;

internal sealed record ReleaseUpdate(Version Version, Uri Notes, Uri Download, string Digest);

internal static class ReleaseUpdates
{
    private const string Repository = "xhy214/BiliLyrics";
    private const string Installer = "BiliLyrics-Setup-win-x64.exe";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(5) };

    static ReleaseUpdates()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("BiliLyrics");
    }

    public static async Task<ReleaseUpdate?> CheckAsync(CancellationToken cancel)
    {
        using var response = await Client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", cancel);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancel));
        var root = release.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        if (tag is null || !Version.TryParse(tag.TrimStart('v'), out var version) ||
            version <= typeof(ReleaseUpdates).Assembly.GetName().Version)
            return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Installer ||
                !asset.TryGetProperty("digest", out var value) ||
                value.GetString() is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                !digest.AsSpan(7).ContainsOnlyHex())
                continue;

            return new(version, new($"https://github.com/{Repository}/releases/tag/{tag}"),
                new($"https://github.com/{Repository}/releases/download/{tag}/{Installer}"), digest[7..]);
        }

        return null;
    }

    public static async Task DownloadAndLaunchAsync(ReleaseUpdate update, CancellationToken cancel)
    {
        var directory = Directory.CreateTempSubdirectory("BiliLyrics-update-");
        string destination = Path.Combine(directory.FullName, Installer);
        try
        {
            using var response = await Client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancel);
            await using (var output = File.Create(destination))
            {
                await input.CopyToAsync(output, cancel);
                output.Position = 0;
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(output, cancel));
                if (!actual.Equals(update.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包校验失败。");
            }

            Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true })?.Dispose();
        }
        catch
        {
            Directory.Delete(directory.FullName, recursive: true);
            throw;
        }
    }

    private static bool ContainsOnlyHex(this ReadOnlySpan<char> value)
    {
        foreach (char digit in value)
        {
            if (!Uri.IsHexDigit(digit))
                return false;
        }

        return true;
    }
}
