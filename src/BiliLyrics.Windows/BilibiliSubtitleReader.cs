using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using BiliLyrics.Core;

namespace BiliLyrics.Windows;

internal enum SubtitleConnection
{
    Disconnected,
    Player
}

internal sealed class BilibiliSubtitleReader : IDisposable
{
    // Read media state without changing track modes or player settings.
    private const string ReadPlayer = """
        (() => {
          if (location.origin !== 'https://bilipc.bilibili.com') return null;
          const videos = [];
          const playerWindow = location.pathname.endsWith('/player.html');
          let resume;
          if (playerWindow && typeof window.getPlayerResumeInfo === 'function') {
            try { resume = window.getPlayerResumeInfo(); } catch {}
          }
          const clip = resume?.cid && (resume.bvid || resume.aid) ?
            `${resume.bvid || resume.aid}:${resume.cid}` : '';
          const readVideoElements = (root, depth = 0) => {
            for (const media of root.querySelectorAll(playerWindow ? 'video, bwp-video' : 'video')) {
              const source = media.currentSrc || media.src || clip;
              if (source && Number.isFinite(media.currentTime)) videos.push({ media, source });
            }
            if (depth >= 4) return;
            for (const frame of root.querySelectorAll('iframe'))
              if (frame.contentDocument) readVideoElements(frame.contentDocument, depth + 1);
            if (videos.length === 0 && playerWindow) {
              for (const element of root.querySelectorAll('*'))
                if (element.shadowRoot) readVideoElements(element.shadowRoot, depth + 1);
            }
          };
          readVideoElements(document);
          const active = videos.find(({ media }) => media.paused === false && !media.ended) ?? videos[0];
          if (!active) return { idle: true };
          const { media: video, source } = active;
          const tracks = Array.from(video.textTracks || [], (track, index) => ({
            id: track.id || `${track.language}:${track.label}:${index}`,
            kind: track.kind, mode: track.mode, cues: track.cues
          })).filter(track => track.kind === 'captions' || track.kind === 'subtitles');
          return {
            video: source,
            position: video.currentTime,
            status: video.paused !== false || video.ended ? 'paused' :
              video.seeking ? 'seeking' : video.readyState < 3 ? 'buffering' : 'playing',
            tracks: tracks.map(track => ({
              id: track.id, mode: track.mode,
              body: track.cues ? Array.from(track.cues, cue => ({
                from: cue.startTime, to: cue.endTime, content: cue.text
              })) : null
            }))
          };
        })()
        """;

    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(350)
    });
    private int port;

    internal BilibiliSubtitleReader(int diagnosticPort = 0)
    {
        port = diagnosticPort;
    }

    private Uri? endpoint;
    private ClientWebSocket? socket;
    private (string Video, string Track)? selected;
    private string? previousPayload;
    private LyricTimeline? timeline;
    private int requestId;

    public bool Enabled => port != 0;

    public SubtitleConnection Connection { get; private set; }

    public bool Start(string executable)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }

        try
        {
            var info = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
            info.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            info.ArgumentList.Add($"--remote-debugging-port={port}");
            using var process = Process.Start(info);
            if (process is not null)
                return true;
        }
        catch (Win32Exception)
        {
            // The client may have been uninstalled after it was located.
        }

        port = 0;
        return false;
    }

    public async Task<PlaybackSnapshot?> ReadAsync(bool foreground, CancellationToken cancellation)
    {
        if (!Enabled)
            return null;

        Connection = SubtitleConnection.Disconnected;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(400));
            using var targets = JsonDocument.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/json/list", timeout.Token));
            var endpoints = targets.RootElement.EnumerateArray()
                .Select(ReadEndpoint)
                .OfType<PlayerEndpoint>()
                .OrderByDescending(target => target.IsPlayerWindow)
                .ThenByDescending(target => target.Address == endpoint);
            (JsonElement State, PlayerEndpoint Target)? best = null;
            int bestScore = 0;

            foreach (var target in endpoints)
            {
                if (cancellation.IsCancellationRequested)
                    break;

                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(500));
                try
                {
                    var state = await EvaluateAsync(target.Address, attempt.Token);
                    if (state.ValueKind != JsonValueKind.Object)
                        continue;

                    Connection = SubtitleConnection.Player;
                    if (state.TryGetProperty("idle", out _))
                        continue;

                    var status = state.GetProperty("status").GetString();
                    int score = (status is "playing" or "seeking" or "buffering" ? 2 : 0) +
                                (target.IsPlayerWindow ? 4 : 0) + 1;
                    if (score > bestScore)
                    {
                        best = (state, target);
                        bestScore = score;
                    }
                    if (bestScore == 7)
                        break;
                }
                catch (Exception error) when (error is WebSocketException or IOException or JsonException or
                                              InvalidOperationException or KeyNotFoundException or OperationCanceledException)
                {
                    Disconnect();
                }
            }

            if (best is { } match)
                return Snapshot(match.State, foreground, match.Target.Address.AbsolutePath);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
                                      InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            Disconnect();
        }

        selected = null;
        previousPayload = null;
        timeline = null;
        return null;
    }

    private sealed record PlayerEndpoint(Uri Address, bool IsPlayerWindow);

    private PlayerEndpoint? ReadEndpoint(JsonElement target)
    {
        if (!target.TryGetProperty("type", out var type) || type.GetString() != "page" ||
            !target.TryGetProperty("url", out var page) ||
            !Uri.TryCreate(page.GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host != "bilipc.bilibili.com" || !uri.IsDefaultPort ||
            !target.TryGetProperty("webSocketDebuggerUrl", out var websocket) ||
            !Uri.TryCreate(websocket.GetString(), UriKind.Absolute, out var candidate) ||
            candidate.Scheme != "ws" || candidate.Host != "127.0.0.1" || candidate.Port != port ||
            candidate.UserInfo.Length != 0 || !candidate.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal))
            return null;

        return new(candidate, uri.AbsolutePath.EndsWith("/player.html", StringComparison.Ordinal));
    }

    private async Task<JsonElement> EvaluateAsync(Uri address, CancellationToken cancellation)
    {
        if (endpoint != address || socket?.State != WebSocketState.Open)
        {
            Disconnect();
            socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            await socket.ConnectAsync(address, cancellation);
            endpoint = address;
        }

        int id = ++requestId;
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id,
            method = "Runtime.evaluate",
            @params = new { expression = ReadPlayer, returnByValue = true }
        });
        await socket.SendAsync(request, WebSocketMessageType.Text, true, cancellation);

        byte[] buffer = new byte[8192];
        using var reply = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), cancellation);
            if (part.MessageType != WebSocketMessageType.Text || reply.Length + part.Count > 4 * 1024 * 1024)
                throw new IOException("Invalid response from the local player.");

            reply.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage)
                continue;

            using var message = JsonDocument.Parse(reply.GetBuffer().AsMemory(0, (int)reply.Length));
            var root = message.RootElement;
            if (root.TryGetProperty("id", out var replyId) && replyId.GetInt32() == id)
            {
                if (root.TryGetProperty("result", out var result) &&
                    !result.TryGetProperty("exceptionDetails", out _) &&
                    result.TryGetProperty("result", out var value) && value.TryGetProperty("value", out var state))
                    return state.Clone();

                return default;
            }

            reply.SetLength(0);
        }
    }

    private PlaybackSnapshot Snapshot(JsonElement state, bool foreground, string page)
    {
        string video = page + state.GetProperty("video").GetString();
        double seconds = state.GetProperty("position").GetDouble();
        var position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, TimeSpan.FromDays(30).TotalSeconds));
        var status = state.GetProperty("status").GetString() switch
        {
            "playing" => PlaybackStatus.Playing,
            "buffering" => PlaybackStatus.Buffering,
            "seeking" => PlaybackStatus.Seeking,
            _ => PlaybackStatus.Paused
        };

        var tracks = state.GetProperty("tracks").EnumerateArray().ToArray();
        var showing = tracks.Where(track => track.GetProperty("mode").GetString() == "showing").ToArray();
        var track = showing.Length == 1 ? showing[0] : default;
        if (showing.Length == 0 && selected is { } previous && previous.Video == video)
            track = tracks.FirstOrDefault(candidate => candidate.GetProperty("id").GetString() == previous.Track);
        if (showing.Length == 0 && track.ValueKind == JsonValueKind.Undefined)
        {
            var hidden = tracks.Where(candidate => candidate.GetProperty("mode").GetString() == "hidden").ToArray();
            if (hidden.Length == 1)
                track = hidden[0];
        }

        if (track.ValueKind == JsonValueKind.Undefined)
        {
            selected = null;
            previousPayload = null;
            timeline = null;
            return new(foreground, status, position, video, null, null);
        }

        string trackId = track.GetProperty("id").GetString()!;
        var source = (video, trackId);
        if (source != selected)
        {
            selected = source;
            timeline = null;
            previousPayload = null;
        }

        if (track.GetProperty("body").ValueKind == JsonValueKind.Array)
        {
            string payload = track.GetRawText();
            if (payload != previousPayload)
            {
                timeline = NativeSubtitlePayload.Parse(track);
                previousPayload = payload;
            }
        }

        return new(foreground, status, position, video, trackId, timeline);
    }

    private void Disconnect()
    {
        socket?.Dispose();
        socket = null;
        endpoint = null;
    }

    public void Dispose()
    {
        Disconnect();
        client.Dispose();
    }
}
