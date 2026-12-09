using System.Globalization;
using System.Text.Json;

namespace BiliLyrics.Services;

// 客户端重启后没有公开的“打开某个视频”的命令行入口，但客户端页面自带的原生桥
// （biliBridgePc.callNative）可以打开播放器窗口，播放器页的 biliPlayer 可以 seek。
internal static class PlaybackRestorer
{
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PlayerReadyTimeout = TimeSpan.FromSeconds(12);

    private const string HistoryScript = """
        (async () => {
          try {
            const response = await fetch('https://api.bilibili.com/x/web-interface/history/cursor?ps=10', { credentials: 'include' });
            if (!response.ok) return JSON.stringify({ ok: false, reason: 'http' + response.status });
            const body = await response.json();
            if (!body || body.code !== 0) return JSON.stringify({ ok: false, reason: 'code' + (body && body.code) });
            const list = [];
            for (const item of (body.data && body.data.list) || []) {
              const history = item.history || {};
              const business = item.business || history.business;
              if (business !== 'archive') continue;
              const bvid = item.bvid || history.bvid;
              if (!bvid) continue;
              const progress = Number(item.progress);
              const duration = Number(item.duration);
              list.push({
                title: String(item.title || ''),
                bvid: String(bvid),
                cid: Number(item.cid || history.cid || 0),
                aid: Number(item.aid || history.oid || 0),
                page: Number(item.page || history.page || 1),
                progress: Number.isFinite(progress) ? progress : -1,
                duration: Number.isFinite(duration) ? duration : 0
              });
            }
            return JSON.stringify({ ok: true, list: list });
          } catch (error) {
            return JSON.stringify({ ok: false, reason: String(error) });
          }
        })()
        """;

    private const string PlayerStateScript = """
        (() => {
          try {
            const player = window.biliPlayer;
            if (!player) return JSON.stringify({ ready: false, time: 0, duration: 0, paused: true });
            const time = Number(player.getCurrentTime());
            const duration = Number(player.getDuration());
            let paused = true;
            try { paused = !!player.isPaused(); } catch (error) { }
            return JSON.stringify({
              ready: Number.isFinite(duration) && duration > 0,
              time: Number.isFinite(time) ? time : 0,
              duration: Number.isFinite(duration) ? duration : 0,
              paused: paused
            });
          } catch (error) {
            return JSON.stringify({ ready: false, time: 0, duration: 0, paused: true });
          }
        })()
        """;

    public static async Task<bool> RestoreAsync(int port, MediaSessionCapture capture, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + OverallTimeout;

        using var index = await ConnectAsync(port, "bilipc.bilibili.com/index", deadline, cancellationToken)
            .ConfigureAwait(false);
        if (index == null)
        {
            return false;
        }

        var entry = await FindHistoryAsync(index, capture.Title, cancellationToken).ConfigureAwait(false);
        if (entry == null)
        {
            return false;
        }

        if (!await OpenPlayerAsync(index, entry, deadline, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        using var player = await ConnectAsync(port, "bilipc.bilibili.com/player", deadline, cancellationToken)
            .ConfigureAwait(false);
        if (player == null)
        {
            return false;
        }

        await SeekAsync(player, entry, capture.WasPlaying, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<HistoryEntry?> FindHistoryAsync(
        CdpSession index,
        string title,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var raw = await index.EvaluateAsync(HistoryScript, 2500, cancellationToken).ConfigureAwait(false);
                if (TryParseHistory(raw, out var entries))
                {
                    return Pick(entries, title);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<bool> OpenPlayerAsync(
        CdpSession index,
        HistoryEntry entry,
        DateTime deadline,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object>
        {
            ["type"] = "ugc",
            ["bvid"] = entry.Bvid,
            ["page"] = entry.Page > 0 ? entry.Page : 1,
            ["fromSpmid"] = "main.mine-history.0.0.pv",
        };
        if (entry.Cid > 0)
        {
            payload["cid"] = entry.Cid;
        }
        if (entry.Aid > 0)
        {
            payload["aid"] = entry.Aid;
        }

        var script = "(() => { try { const bridge = window.biliBridgePc;"
            + " if (!bridge || typeof bridge.callNative !== 'function')"
            + " return JSON.stringify({ ok: false, reason: 'no-bridge' });"
            + " bridge.callNative('window/openPlayerWindow', " + JsonSerializer.Serialize(payload) + ");"
            + " return JSON.stringify({ ok: true });"
            + " } catch (error) { return JSON.stringify({ ok: false, reason: String(error) }); } })()";

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var raw = await index.EvaluateAsync(script, 2500, cancellationToken).ConfigureAwait(false);
                if (raw.Contains("\"ok\":true", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task SeekAsync(
        CdpSession player,
        HistoryEntry entry,
        bool wasPlaying,
        CancellationToken cancellationToken)
    {
        var readyDeadline = DateTime.UtcNow + PlayerReadyTimeout;
        var state = default(PlayerState);
        var ready = false;
        while (DateTime.UtcNow < readyDeadline)
        {
            state = await ReadPlayerStateAsync(player, cancellationToken).ConfigureAwait(false);
            if (state.Ready)
            {
                ready = true;
                break;
            }

            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }

        if (!ready)
        {
            return;
        }

        if (!wasPlaying)
        {
            await PauseAsync(player, cancellationToken).ConfigureAwait(false);
        }

        var target = entry.Progress;
        var shouldSeek = target > 3 && (entry.Duration <= 0 || target < entry.Duration - 2);
        if (shouldSeek)
        {
            var seconds = target.ToString("0.###", CultureInfo.InvariantCulture);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await EvaluateAsync(
                    player,
                    "(async () => { try { const instance = window.biliPlayer; if (!instance) return ''; await instance.seek("
                        + seconds + "); return ''; } catch (error) { return ''; } })()",
                    2500,
                    cancellationToken).ConfigureAwait(false);

                await Task.Delay(600, cancellationToken).ConfigureAwait(false);
                state = await ReadPlayerStateAsync(player, cancellationToken).ConfigureAwait(false);
                if (state.Ready && state.Time >= target - 2 && state.Time <= target + 8)
                {
                    break;
                }
            }
        }

        if (wasPlaying)
        {
            await EvaluateAsync(player, "(() => { try { window.biliPlayer && window.biliPlayer.play(); } catch (error) { } return ''; })()",
                1500, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // 刚打开播放器时客户端会自动续播，seek 之后还可能再触发一次，需要反复确认暂停状态。
            await PauseAsync(player, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PauseAsync(CdpSession player, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await EvaluateAsync(player, "(() => { try { window.biliPlayer && window.biliPlayer.pause(); } catch (error) { } return ''; })()",
                1500, cancellationToken).ConfigureAwait(false);
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);

            var state = await ReadPlayerStateAsync(player, cancellationToken).ConfigureAwait(false);
            if (state.Ready && state.Paused)
            {
                return;
            }
        }
    }

    private static async Task<PlayerState> ReadPlayerStateAsync(CdpSession player, CancellationToken cancellationToken)
    {
        try
        {
            var raw = await player.EvaluateAsync(PlayerStateScript, 2000, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            var ready = root.TryGetProperty("ready", out var readyElement)
                && readyElement.ValueKind == JsonValueKind.True;
            var paused = root.TryGetProperty("paused", out var pausedElement)
                && pausedElement.ValueKind == JsonValueKind.True;
            return new PlayerState(ready, paused, GetDouble(root, "time"), GetDouble(root, "duration"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return default;
        }
    }

    private static async Task EvaluateAsync(
        CdpSession session,
        string script,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            await session.EvaluateAsync(script, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
    }

    private static async Task<CdpSession?> ConnectAsync(
        int port,
        string targetUrlContains,
        DateTime deadline,
        CancellationToken cancellationToken)
    {
        while (DateTime.UtcNow < deadline)
        {
            var session = await CdpSession.ConnectAsync(port, targetUrlContains, cancellationToken).ConfigureAwait(false);
            if (session != null)
            {
                return session;
            }

            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static bool TryParseHistory(string raw, out IReadOnlyList<HistoryEntry> entries)
    {
        entries = Array.Empty<HistoryEntry>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ok", out var ok)
                || ok.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("list", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var result = new List<HistoryEntry>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var bvid = GetString(item, "bvid");
                if (string.IsNullOrWhiteSpace(bvid))
                {
                    continue;
                }

                result.Add(new HistoryEntry(
                    GetString(item, "title") ?? "",
                    bvid,
                    (long)GetDouble(item, "cid"),
                    (long)GetDouble(item, "aid"),
                    (int)GetDouble(item, "page"),
                    GetDouble(item, "progress"),
                    GetDouble(item, "duration")));
            }

            entries = result;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HistoryEntry? Pick(IReadOnlyList<HistoryEntry> entries, string title)
    {
        var target = title.Trim();
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Title.Trim(), target, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        foreach (var entry in entries)
        {
            if (string.Equals(entry.Title.Trim(), target, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static double GetDouble(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number)
            ? number
            : 0;
    }

    private readonly record struct PlayerState(bool Ready, bool Paused, double Time, double Duration);

    private sealed record HistoryEntry(
        string Title,
        string Bvid,
        long Cid,
        long Aid,
        int Page,
        double Progress,
        double Duration);
}
