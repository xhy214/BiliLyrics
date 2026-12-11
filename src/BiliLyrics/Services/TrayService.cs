using BiliLyrics.Models;
using BiliLyrics.Presentation;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BiliLyrics.Services;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayMenu _menu;
    private ClientSnapshot _lastSnapshot;
    private NowPlayingInfo? _lastNowPlaying;
    private bool _manualHidden;
    private string _displayMode = "double";
    private bool _disposed;

    public TrayService(ClientSnapshot initial, string displayMode)
    {
        _lastSnapshot = initial;
        _displayMode = displayMode;

        _menu = new TrayMenu();
        _menu.ShowRequested += () => ShowRequested?.Invoke();
        _menu.ActionRequested += () => ActionRequested?.Invoke();
        _menu.ExitRequested += () => ExitRequested?.Invoke();
        _menu.ToggleHideRequested += () => ToggleHideRequested?.Invoke();
        _menu.AdjustRequested += () => AdjustRequested?.Invoke();
        _menu.DisplayModeRequested += mode => DisplayModeRequested?.Invoke(mode);
        _menu.OffsetNudgeRequested += delta => OffsetNudgeRequested?.Invoke(delta);

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "BiliLyrics",
            Visible = true,
        };

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _notifyIcon.Icon = Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch
        {
        }

        _notifyIcon.Icon ??= Drawing.SystemIcons.Application;
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowRequested?.Invoke();
            }
            else if (e.Button == Forms.MouseButtons.Right)
            {
                RefreshMenu();
                _menu.ShowAtCursor();
            }
        };

        Apply();
    }

    public event Action? ShowRequested;

    public event Action? ActionRequested;

    public event Action? ExitRequested;

    public event Action? ToggleHideRequested;

    public event Action? AdjustRequested;

    public event Action<string>? DisplayModeRequested;

    public event Action<int>? OffsetNudgeRequested;

    public void Update(ClientSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        DispatchApply();
    }

    public void UpdateState(NowPlayingInfo nowPlaying, bool manualHidden, string displayMode)
    {
        _lastNowPlaying = nowPlaying;
        _manualHidden = manualHidden;
        _displayMode = displayMode;
        DispatchApply();
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;

        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = text;
            _notifyIcon.ShowBalloonTip(3000);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _menu.IsOpen = false;
        }
        catch
        {
        }

        try
        {
            _menu.Dispose();
        }
        catch
        {
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }

    private void DispatchApply()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(Apply));
        }
    }

    private void RefreshMenu()
    {
        Apply();
    }

    private void Apply()
    {
        if (_disposed) return;

        var view = UiText.Describe(_lastSnapshot);
        _menu.Apply(
            view,
            _lastSnapshot.State != ClientState.Connected,
            _lastNowPlaying,
            _manualHidden,
            _displayMode);

        var text = _lastSnapshot.State == ClientState.Connected
            && _lastNowPlaying is { HasVideo: true }
            && !string.IsNullOrWhiteSpace(_lastNowPlaying.SongTitle)
            ? $"BiliLyrics · {_lastNowPlaying.SongTitle}"
            : $"BiliLyrics · {view.Title}";
        if (text.Length > 63)
        {
            text = text[..63];
        }
        _notifyIcon.Text = text;
    }
}
