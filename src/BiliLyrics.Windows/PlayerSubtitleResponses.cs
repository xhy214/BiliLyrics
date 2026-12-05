using System.Text;
using System.Text.Json;
using BiliLyrics.Core;

namespace BiliLyrics.Windows;

internal sealed class PlayerSubtitleResponses
{
    private const int MaximumRequests = 16;
    private readonly Dictionary<string, string> requests = new();
    private readonly Queue<(string Id, string Url)> finished = new();
    private readonly Dictionary<string, LyricTimeline> tracks = new();
    private string? currentVideo;
    private string? confirmedUrl;

    public void Observe(JsonElement notification)
    {
        if (!notification.TryGetProperty("method", out var method) ||
            !notification.TryGetProperty("params", out var details) ||
            !details.TryGetProperty("requestId", out var request) ||
            request.GetString() is not { } id)
            return;

        switch (method.GetString())
        {
            case "Network.responseReceived":
                if (details.TryGetProperty("response", out var response) &&
                    response.GetProperty("status").GetDouble() is >= 200 and < 300 &&
                    NormalizeSubtitleUrl(response.GetProperty("url").GetString()) is { } url)
                {
                    if (requests.Count >= MaximumRequests)
                        requests.Remove(requests.Keys.First());
                    requests[id] = url;
                }
                break;

            case "Network.loadingFinished":
                if (requests.Remove(id, out var completed) && finished.Count < MaximumRequests)
                    finished.Enqueue((id, completed));
                break;

            case "Network.loadingFailed":
                requests.Remove(id);
                break;
        }
    }

    public bool TryTakeCompleted(out (string Id, string Url) response) => finished.TryDequeue(out response);

    public void Store(string url, JsonElement reply)
    {
        if (!reply.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("body", out var encoded) ||
            encoded.GetString() is not { Length: > 0 and <= 4 * 1024 * 1024 } body)
            return;

        try
        {
            if (result.TryGetProperty("base64Encoded", out var base64) && base64.ValueKind == JsonValueKind.True)
                body = Encoding.UTF8.GetString(Convert.FromBase64String(body));

            using var document = JsonDocument.Parse(body);
            var timeline = NativeSubtitlePayload.Parse(document.RootElement);
            if (!timeline.HasCues)
                return;

            if (tracks.Count >= MaximumRequests)
                tracks.Remove(tracks.Keys.First());
            tracks[url] = timeline;
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            // An official subtitle URL can return an error response or another format.
        }
    }

    public void SetVideo(string video)
    {
        if (currentVideo == video)
            return;

        if (currentVideo is not null)
            tracks.Clear();

        currentVideo = video;
        confirmedUrl = null;
    }

    public (string Id, LyricTimeline Timeline)? Resolve(
        TimeSpan position, string? selectedUrl, string? displayedCaption)
    {
        if (NormalizeSubtitleUrl(selectedUrl) is { } explicitSelection)
        {
            confirmedUrl = explicitSelection;
            return tracks.TryGetValue(explicitSelection, out var exact) ? (explicitSelection, exact) : null;
        }

        if (!string.IsNullOrWhiteSpace(displayedCaption))
        {
            var rendered = displayedCaption.Trim();
            var matches = tracks.Where(track =>
                track.Value.At(position, TimeSpan.Zero).Current.Trim().Equals(rendered, StringComparison.Ordinal))
                .Take(2).ToArray();
            if (matches.Length == 1)
                confirmedUrl = matches[0].Key;
            else if (matches.Length == 0)
                confirmedUrl = null;
        }

        return confirmedUrl is not null && tracks.TryGetValue(confirmedUrl, out var previous) ?
            (confirmedUrl, previous) : null;
    }

    private static string? NormalizeSubtitleUrl(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        if (value.StartsWith("//", StringComparison.Ordinal))
            value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return null;

        bool bilibiliSubtitleHost = uri.Host == "subtitle.bilibili.com";
        bool cdnSubtitle = uri.Host.EndsWith(".hdslb.com", StringComparison.Ordinal) &&
            (uri.AbsolutePath.StartsWith("/bfs/subtitle/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/bfs/ai_subtitle/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/bfs/aisubtitle/", StringComparison.Ordinal));
        return bilibiliSubtitleHost || cdnSubtitle ? uri.GetLeftPart(UriPartial.Path) : null;
    }
}
