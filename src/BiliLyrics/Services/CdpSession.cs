using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BiliLyrics.Services;

public sealed class CdpSession : IDisposable
{
    private static readonly HttpClient Http = CreateHttp();
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<string>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private int _nextId;
    private int _disposed;
    private volatile bool _closed;

    private CdpSession(int port)
    {
        Port = port;
        _socket.Options.Proxy = null;
    }

    public int Port { get; }

    public static Task<CdpSession?> ConnectAsync(int port, CancellationToken cancellationToken)
    {
        return ConnectAsync(port, "bilipc.bilibili.com/player", cancellationToken);
    }

    public static async Task<CdpSession?> ConnectAsync(int port, string targetUrlContains, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http
                .GetAsync($"http://127.0.0.1:{port}/json/list", cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? webSocketUrl = null;
            foreach (var target in document.RootElement.EnumerateArray())
            {
                if (target.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!target.TryGetProperty("type", out var typeElement) || typeElement.GetString() != "page")
                {
                    continue;
                }

                if (!target.TryGetProperty("url", out var urlElement))
                {
                    continue;
                }

                var url = urlElement.GetString();
                if (string.IsNullOrWhiteSpace(url)
                    || !url.Contains(targetUrlContains, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (target.TryGetProperty("webSocketDebuggerUrl", out var wsElement)
                    && !string.IsNullOrWhiteSpace(wsElement.GetString()))
                {
                    webSocketUrl = wsElement.GetString();
                    break;
                }
            }

            if (webSocketUrl == null)
            {
                return null;
            }

            var session = new CdpSession(port);
            await session._socket.ConnectAsync(new Uri(webSocketUrl), cancellationToken).ConfigureAwait(false);
            _ = Task.Run(session.ReceiveLoopAsync);
            return session;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> EvaluateAsync(string expression, int timeoutMs, CancellationToken cancellationToken)
    {
        if (_closed)
        {
            throw new InvalidOperationException("歌词连接已关闭。");
        }

        var id = Interlocked.Increment(ref _nextId);
        var payload = "{\"id\":" + id
            + ",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":" + JsonSerializer.Serialize(expression)
            + ",\"returnByValue\":true,\"awaitPromise\":true}}";

        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            _pending[id] = completion;
        }

        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(payload);
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            return await completion.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("读取哔哩哔哩播放状态超时。");
        }
        finally
        {
            lock (_pending)
            {
                _pending.Remove(id);
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new InvalidOperationException("歌词连接已断开。");
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (message.Length == 0)
                {
                    continue;
                }

                HandleMessage(message.ToArray());
            }
        }
        catch
        {
        }
        finally
        {
            FailPending();
        }
    }

    private void HandleMessage(byte[] utf8)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8);
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var id))
            {
                return;
            }

            TaskCompletionSource<string>? completion;
            lock (_pending)
            {
                _pending.TryGetValue(id, out completion);
            }

            if (completion == null)
            {
                return;
            }

            if (root.TryGetProperty("error", out var error))
            {
                var text = error.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : null;
                completion.TrySetException(new InvalidOperationException(text ?? "歌词连接出错。"));
                return;
            }

            if (root.TryGetProperty("result", out var result))
            {
                if (result.TryGetProperty("exceptionDetails", out _))
                {
                    completion.TrySetException(new InvalidOperationException("页面脚本执行失败。"));
                    return;
                }

                if (result.TryGetProperty("result", out var inner)
                    && inner.TryGetProperty("value", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    completion.TrySetResult(value.GetString() ?? "");
                    return;
                }
            }

            completion.TrySetResult("");
        }
        catch
        {
        }
    }

    private void FailPending()
    {
        _closed = true;
        List<TaskCompletionSource<string>> pending;
        lock (_pending)
        {
            pending = _pending.Values.ToList();
            _pending.Clear();
        }

        foreach (var completion in pending)
        {
            completion.TrySetException(new InvalidOperationException("歌词连接已断开。"));
        }
    }

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(900),
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(1500),
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _closed = true;
        try { _cts.Cancel(); } catch { }
        try { _socket.Dispose(); } catch { }
        FailPending();
        _cts.Dispose();
    }
}
