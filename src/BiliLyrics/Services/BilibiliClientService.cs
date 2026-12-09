using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BiliLyrics.Models;

namespace BiliLyrics.Services;

public sealed class BilibiliClientService : IDisposable
{
    private readonly ConfigService _config;
    private readonly CdpService _cdp;
    private readonly SemaphoreSlim _actionLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private volatile ClientSnapshot _current;
    private volatile string? _exePath;
    private bool _disposed;

    public BilibiliClientService(ConfigService config, CdpService cdp)
    {
        _config = config;
        _cdp = cdp;

        var configured = config.Config.BilibiliExePath;
        _exePath = !string.IsNullOrWhiteSpace(configured) && File.Exists(configured) ? configured : null;
        _current = new ClientSnapshot(ClientState.NotRunning, 0, config.Config.DebugPort, HasExePath());
    }

    public event Action<ClientSnapshot>? StateChanged;

    public ClientSnapshot Current => _current;

    public string? ExePath => _exePath;

    public void StartMonitoring()
    {
        _ = Task.Run(MonitorLoopAsync);
    }

    public string? EnsureExePath()
    {
        var path = _exePath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            return path;
        }

        var found = ClientLocator.FindRunningClientPath() ?? ClientLocator.FindInstalledClientPath();
        if (!string.IsNullOrWhiteSpace(found))
        {
            SetExePathCore(found);
            return found;
        }

        return null;
    }

    public void SetExePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        SetExePathCore(path);
        _ = RefreshAsync();
    }

    public async Task<ActionResult> StartAsync()
    {
        if (_disposed) return ActionResult.Fail("程序正在退出。");

        await _actionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (CountProcesses() > 0)
            {
                await RefreshCoreAsync(force: true, CancellationToken.None).ConfigureAwait(false);
                return ActionResult.Fail("哔哩哔哩已经在运行。");
            }

            var exePath = EnsureExePath();
            if (exePath == null)
            {
                return ActionResult.Fail("未找到哔哩哔哩客户端，请点击“浏览”手动选择哔哩哔哩.exe。");
            }

            return await LaunchAsync(exePath, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Fail("操作已取消。");
        }
        catch (Exception ex)
        {
            await TryRefreshAsync().ConfigureAwait(false);
            return ActionResult.Fail($"启动失败：{ex.Message}");
        }
        finally
        {
            _actionLock.Release();
        }
    }

    public async Task<ActionResult> RestartAsync()
    {
        if (_disposed) return ActionResult.Fail("程序正在退出。");

        await _actionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var exePath = EnsureExePath();
            if (exePath == null)
            {
                return ActionResult.Fail("未找到哔哩哔哩客户端，请点击“浏览”手动选择哔哩哔哩.exe。");
            }

            MediaSessionCapture? resume = null;
            if (CountProcesses() > 0)
            {
                Update(Busy("正在记录播放状态…"));
                resume = await MediaSessionProbe.PauseAndCaptureAsync(_cts.Token).ConfigureAwait(false);
                Update(Busy("正在关闭哔哩哔哩…"));
                var killError = await KillAllAsync(_cts.Token).ConfigureAwait(false);
                if (killError != null)
                {
                    await TryRefreshAsync().ConfigureAwait(false);
                    return ActionResult.Fail(killError);
                }
            }

            return await LaunchAsync(exePath, _cts.Token, resume).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Fail("操作已取消。");
        }
        catch (Exception ex)
        {
            await TryRefreshAsync().ConfigureAwait(false);
            return ActionResult.Fail($"操作失败：{ex.Message}");
        }
        finally
        {
            _actionLock.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        if (!await _actionLock.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await RefreshCoreAsync(force: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _actionLock.Release();
        }
    }

    private async Task MonitorLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<ActionResult> LaunchAsync(
        string exePath,
        CancellationToken cancellationToken,
        MediaSessionCapture? resume = null)
    {
        int port;
        try
        {
            port = GetFreePort();
        }
        catch
        {
            return ActionResult.Fail("无法分配本地调试端口，请重试。");
        }

        Update(Busy("正在启动哔哩哔哩…"));

        try
        {
            var startInfo = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                Arguments = $"--remote-debugging-address=127.0.0.1 --remote-debugging-port={port}",
            };

            var workingDirectory = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            await TryRefreshAsync().ConfigureAwait(false);
            return ActionResult.Fail($"启动哔哩哔哩失败：{ex.Message}");
        }

        Update(Busy("正在等待哔哩哔哩启动…"));

        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);

            if (await _cdp.IsBilibiliClientAsync(port, cancellationToken).ConfigureAwait(false))
            {
                _config.Config.DebugPort = port;
                _config.Config.BilibiliExePath = exePath;
                _config.Save();

                if (resume != null)
                {
                    Update(Busy("正在恢复播放…"));
                    try
                    {
                        await PlaybackRestorer.RestoreAsync(port, resume, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }

                await RefreshCoreAsync(force: true, CancellationToken.None).ConfigureAwait(false);
                return ActionResult.Ok;
            }

            if (DateTime.UtcNow - startedAt > TimeSpan.FromSeconds(4) && CountProcesses() == 0)
            {
                await TryRefreshAsync().ConfigureAwait(false);
                return ActionResult.Fail("哔哩哔哩启动后马上退出了，请手动打开客户端确认后重试。");
            }
        }

        await TryRefreshAsync().ConfigureAwait(false);
        return ActionResult.Fail("等待哔哩哔哩启动超时，请稍后重试。");
    }

    private async Task<string?> KillAllAsync(CancellationToken cancellationToken)
    {
        for (var round = 0; round < 3; round++)
        {
            var processes = FindClientProcesses();
            if (processes.Count == 0)
            {
                return null;
            }

            foreach (var process in processes)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }
                catch (NotSupportedException)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                if (CountProcesses() == 0)
                {
                    return null;
                }
            }
        }

        return "无法关闭哔哩哔哩，请手动退出客户端后重试。";
    }

    private async Task RefreshCoreAsync(bool force, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        var processes = FindClientProcesses();
        var count = processes.Count;
        foreach (var process in processes)
        {
            process.Dispose();
        }

        if (count == 0)
        {
            if (!force && Current.State == ClientState.Busy)
            {
                return;
            }

            Update(new ClientSnapshot(ClientState.NotRunning, 0, _config.Config.DebugPort, HasExePath()));
            return;
        }

        if (!HasExePath())
        {
            var runningPath = ClientLocator.FindRunningClientPath();
            if (runningPath != null)
            {
                SetExePathCore(runningPath);
            }
        }

        var port = _config.Config.DebugPort;
        var connected = await _cdp.IsBilibiliClientAsync(port, cancellationToken).ConfigureAwait(false);
        if (_disposed) return;

        Update(new ClientSnapshot(
            connected ? ClientState.Connected : ClientState.RunningNormal,
            count,
            port,
            HasExePath()));
    }

    private async Task TryRefreshAsync()
    {
        try
        {
            await RefreshCoreAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private List<Process> FindClientProcesses()
    {
        var names = new List<string> { "哔哩哔哩" };

        var path = _exePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        var result = new List<Process>();
        foreach (var name in names)
        {
            try
            {
                result.AddRange(Process.GetProcessesByName(name));
            }
            catch
            {
            }
        }

        return result;
    }

    private int CountProcesses()
    {
        var processes = FindClientProcesses();
        foreach (var process in processes)
        {
            process.Dispose();
        }

        return processes.Count;
    }

    private bool HasExePath()
    {
        var path = _exePath;
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    private void SetExePathCore(string path)
    {
        _exePath = path;
        _config.Config.BilibiliExePath = path;
        _config.Save();
    }

    private ClientSnapshot Busy(string text)
    {
        return new ClientSnapshot(
            ClientState.Busy,
            Current.ProcessCount,
            _config.Config.DebugPort,
            HasExePath(),
            text);
    }

    private void Update(ClientSnapshot snapshot)
    {
        var previous = _current;
        _current = snapshot;
        if (previous != snapshot)
        {
            StateChanged?.Invoke(snapshot);
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
    }
}
