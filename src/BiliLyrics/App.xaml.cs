using System.Threading;
using System.Windows;
using BiliLyrics.Models;
using BiliLyrics.Presentation;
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
    private UpdateService? _updater;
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
        ThemeManager.Initialize(_config.Config.AppThemeMode);

        _startup = new StartupService();
        SyncAutoStart();

        _cdp = new CdpService();
        _client = new BilibiliClientService(_config, _cdp);
        _client.EnsureExePath();

        _lyrics = new LyricsController(_client, _config);
        _overlay = new OverlayWindow(_config, _lyrics);
        _updater = new UpdateService();

        _tray = new TrayService(_client.Current, _config.Config.DisplayMode);
        _tray.ShowRequested += ShowMainWindow;
        _tray.ActionRequested += OnTrayAction;
        _tray.ExitRequested += ExitApp;
        _tray.ToggleHideRequested += OnTrayToggleHide;
        _tray.AdjustRequested += OnTrayAdjust;
        _tray.DisplayModeRequested += OnTrayDisplayMode;
        _tray.OffsetNudgeRequested += OnTrayOffsetNudge;

        _window = new MainWindow(_config, _startup, _client, _lyrics, _overlay, _updater);
        _window.HiddenToTray += OnWindowHidden;

        _client.StateChanged += OnClientStateChanged;
        _lyrics.NowPlayingChanged += OnNowPlayingChanged;

        ListenForShowRequests();

        var startHidden = e.Args.Any(arg => string.Equals(arg, "--startup", StringComparison.OrdinalIgnoreCase));
        if (!startHidden)
        {
            ShowMainWindow();
        }

        _client.StartMonitoring();
        _lyrics.Start();

        if (_config.Config.AutoCheckUpdates)
        {
            _ = CheckUpdatesInBackgroundAsync();
        }
    }

    private async Task CheckUpdatesInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(25)).ConfigureAwait(false);
            if (_isExiting || _updater == null || _window == null)
            {
                return;
            }

            var info = await _updater.CheckForUpdateAsync().ConfigureAwait(false);
            if (info != null && !_isExiting)
            {
                _window.ShowUpdateAvailable(info);
            }
        }
        catch
        {
        }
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

    private void OnTrayToggleHide()
    {
        if (_lyrics == null || _config == null) return;
        _lyrics.ManualHidden = !_lyrics.ManualHidden;
        _tray?.UpdateState(_lyrics.GetNowPlaying(), _lyrics.ManualHidden, _config.Config.DisplayMode);
        _window?.NotifyExternalSettingsChanged();
    }

    private void OnTrayAdjust()
    {
        _window?.ToggleAdjustmentFromExternal();
    }

    private void OnTrayDisplayMode(string mode)
    {
        if (_config == null || _overlay == null || _lyrics == null) return;
        _config.Config.DisplayMode = mode;
        _config.Save();
        _overlay.ApplySettings();
        _tray?.UpdateState(_lyrics.GetNowPlaying(), _lyrics.ManualHidden, mode);
        _window?.NotifyExternalSettingsChanged();
    }

    private void OnTrayOffsetNudge(int deltaMs)
    {
        if (_lyrics == null) return;
        var next = _lyrics.NudgeOffsetMs(deltaMs);
        _tray?.ShowBalloon("时间偏移已调整", UiText.FormatOffset(next));
        _window?.NotifyExternalSettingsChanged();
    }

    private void OnClientStateChanged(ClientSnapshot snapshot)
    {
        _tray?.Update(snapshot);
    }

    private void OnNowPlayingChanged(NowPlayingInfo info)
    {
        if (_lyrics == null || _config == null) return;
        _tray?.UpdateState(info, _lyrics.ManualHidden, _config.Config.DisplayMode);
    }

    private void OnWindowHidden(object? sender, EventArgs e)
    {
        if (_config == null || _tray == null) return;
        if (_config.Config.TrayHintShown) return;

        _tray.ShowBalloon("BiliLyrics 仍在运行", "左键单击托盘图标可打开窗口，右键可快速控制歌词。");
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
        ThemeManager.Shutdown();
        _updater?.Dispose();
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
