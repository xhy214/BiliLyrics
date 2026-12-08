using System.Net.Http;

namespace BiliLyrics.Services;

public sealed class CdpService : IDisposable
{
    private readonly HttpClient _http;
    private bool _disposed;

    public CdpService()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(600),
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(900),
        };
    }

    public async Task<bool> IsBilibiliClientAsync(int port, CancellationToken cancellationToken = default)
    {
        if (_disposed || port <= 0)
        {
            return false;
        }

        try
        {
            using var response = await _http
                .GetAsync($"http://127.0.0.1:{port}/json/version", cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return body.Contains("bilibili", StringComparison.OrdinalIgnoreCase)
                || body.Contains("哔哩哔哩", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
