using BiliLyrics.Models;
using BiliLyrics.Presentation;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BiliLyrics.Services;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayMenu _menu;
    private bool _disposed;

    public TrayService(ClientSnapshot initial)
    {
        _menu = new TrayMenu();
        _menu.ShowRequested += () => ShowRequested?.Invoke();
        _menu.ActionRequested += () => ActionRequested?.Invoke();
        _menu.ExitRequested += () => ExitRequested?.Invoke();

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
                _menu.ShowAtCursor();
            }
        };

        Apply(initial);
    }

    public event Action? ShowRequested;

    public event Action? ActionRequested;

    public event Action? ExitRequested;

    public void Update(ClientSnapshot snapshot)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            Apply(snapshot);
        }
        else
        {
            dispatcher.BeginInvoke(new Action(() => Apply(snapshot)));
        }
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

    private void Apply(ClientSnapshot snapshot)
    {
        if (_disposed) return;

        var view = UiText.Describe(snapshot);
        _menu.Apply(view, snapshot.State != ClientState.Connected);

        var text = $"BiliLyrics · {view.Title}";
        if (text.Length > 63)
        {
            text = text[..63];
        }
        _notifyIcon.Text = text;
    }
}
