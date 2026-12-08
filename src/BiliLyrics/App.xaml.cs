using System.Threading;
using System.Windows;
using BiliLyrics.Models;
using BiliLyrics.Services;

namespace BiliLyrics;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\BiliLyrics.SingleInstance";
    private const string ShowEventName = @"Local\BiliLyrics.ShowWindow";

    private Mutex? _mutex;
    private bool _isFirstInstance;
    private EventWaitHandle? _showEvent;
    private ConfigService? _config;
    private StartupService? _startup;
    private CdpService? _cdp;
    private BilibiliClientService? _client;
    private LyricsController? _lyrics;
    private OverlayWindow? _overlay;
    private TrayService? _tray;
    private MainWindow? _window;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _mutex = new Mutex(initiallyOwned: true, MutexName, out _isFirstInstance);
        if (!_isFirstInstance)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        AppPaths.MigrateLegacyData();
        _config = new ConfigService();
        _startup = new StartupService();
        SyncAutoStart();

        _cdp = new CdpService();
        _client = new BilibiliClientService(_config, _cdp);
        _client.EnsureExePath();

        _lyrics = new LyricsController(_client, _config);
        _overlay = new OverlayWindow(_config, _lyrics);

        _tray = new TrayService(_client.Current);
        _tray.ShowRequested += ShowMainWindow;
        _tray.ActionRequested += OnTrayAction;
        _tray.ExitRequested += ExitApp;

        _window = new MainWindow(_config, _startup, _client, _lyrics, _overlay);
        _window.HiddenToTray += OnWindowHidden;
        _window.IsVisibleChanged += OnMainWindowIsVisibleChanged;
        _window.StateChanged += OnMainWindowStateChanged;

        _client.StateChanged += OnClientStateChanged;

        ListenForShowRequests();

        var startHidden = e.Args.Any(arg => string.Equals(arg, "--startup", StringComparison.OrdinalIgnoreCase));
        if (!startHidden)
        {
            ShowMainWindow();
        }

        UpdateOverlaySuppression();

        _client.StartMonitoring();
        _lyrics.Start();
    }

    private void SyncAutoStart()
    {
        if (_config == null || _startup == null) return;

        try
        {
            if (_config.Config.AutoStart != _startup.IsEnabled())
            {
                _startup.SetEnabled(_config.Config.AutoStart);
            }
        }
        catch
        {
            // 注册表不可写时不影响主功能
        }
    }

    private void SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var handle))
            {
                handle.Set();
                handle.Dispose();
            }
        }
        catch
        {
        }
    }

    private void ListenForShowRequests()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!_showEvent!.WaitOne())
                    {
                        continue;
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (ThreadInterruptedException)
                {
                    return;
                }

                Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            }
        })
        {
            IsBackground = true,
            Name = "BiliLyrics single-instance listener",
        };
        thread.Start();
    }

    private void ShowMainWindow()
    {
        _window?.ShowFromTray();
    }

    private void OnTrayAction()
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_window == null) return;
            ShowMainWindow();
            await _window.RunPrimaryActionAsync();
        }));
    }

    private void OnClientStateChanged(ClientSnapshot snapshot)
    {
        _tray?.Update(snapshot);
    }

    private void OnMainWindowIsVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateOverlaySuppression();
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateOverlaySuppression();
    }

    private void UpdateOverlaySuppression()
    {
        if (_lyrics == null || _window == null) return;
        _lyrics.MainWindowVisible = _window.IsVisible && _window.WindowState != WindowState.Minimized;
    }

    private void OnWindowHidden(object? sender, EventArgs e)
    {
        if (_config == null || _tray == null) return;
        if (_config.Config.TrayHintShown) return;

        _tray.ShowBalloon("BiliLyrics 仍在运行", "左键单击托盘图标可以重新打开窗口。");
        _config.Config.TrayHintShown = true;
        _config.Save();
    }

    private void ExitApp()
    {
        if (_isExiting) return;
        _isExiting = true;
        _window?.AllowExit();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _lyrics?.Dispose();
        _overlay?.Shutdown();
        _client?.Dispose();
        _tray?.Dispose();
        _cdp?.Dispose();

        try { _showEvent?.Dispose(); } catch { }

        if (_isFirstInstance)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();

        base.OnExit(e);
    }
}
