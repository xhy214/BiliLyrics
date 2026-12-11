using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace BiliLyrics.Services;

public sealed record UpdateInfo(
    Version Version,
    string TagName,
    string ReleaseNotes,
    string HtmlUrl,
    string? InstallerUrl);

public sealed class UpdateService : IDisposable
{
    private const string LatestReleaseApi = "https://api.github.com/repos/xhy214/BiliLyrics/releases/latest";

    private readonly HttpClient _http;

    public UpdateService()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BiliLyrics/0.3");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static Version CurrentVersion
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null
                ? new Version(0, 3, 0)
                : new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        }
    }

    public static string CurrentVersionText => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _http.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || !TryParseVersion(tag, out var latest))
            {
                return null;
            }

            if (latest <= CurrentVersion)
            {
                return null;
            }

            var htmlUrl = root.TryGetProperty("html_url", out var urlEl)
                ? urlEl.GetString() ?? "https://github.com/xhy214/BiliLyrics/releases/latest"
                : "https://github.com/xhy214/BiliLyrics/releases/latest";
            var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";

            string? installerUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                    var dl = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name)
                        && !string.IsNullOrWhiteSpace(dl)
                        && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = dl;
                        break;
                    }
                }
            }

            return new UpdateInfo(latest, tag, notes, htmlUrl, installerUrl);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseVersion(string tag, out Version version)
    {
        var cleaned = tag.Trim().TrimStart('v', 'V');
        var dash = cleaned.IndexOf('-');
        if (dash >= 0)
        {
            cleaned = cleaned[..dash];
        }

        if (Version.TryParse(cleaned, out var parsed))
        {
            version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
