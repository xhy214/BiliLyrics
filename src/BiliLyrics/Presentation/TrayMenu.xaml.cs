using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using BiliLyrics.Models;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;

namespace BiliLyrics.Presentation;

public partial class TrayMenu : ContextMenu, IDisposable
{
    private const int SwpNoSize = 0x0001;
    private const int SwpNoZOrder = 0x0004;
    private const int SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int WsExToolWindow = 0x00000080;

    private readonly HwndSource _foregroundHook;

    public TrayMenu()
    {
        InitializeComponent();
        _foregroundHook = new HwndSource(new HwndSourceParameters("BiliLyrics.TrayMenuHook")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = WsExToolWindow,
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
        });
    }

    public event Action? ShowRequested;

    public event Action? ActionRequested;

    public event Action? ExitRequested;

    public event Action? ToggleHideRequested;

    public event Action? AdjustRequested;

    public event Action<string>? DisplayModeRequested;

    public event Action<int>? OffsetNudgeRequested;

    public void Apply(
        StatusView view,
        bool showAction,
        NowPlayingInfo? nowPlaying,
        bool manualHidden,
        string displayMode)
    {
        if (!showAction && nowPlaying != null && nowPlaying.HasVideo)
        {
            var title = !string.IsNullOrWhiteSpace(nowPlaying.SongTitle)
                ? nowPlaying.SongTitle
                : nowPlaying.RawTitle ?? view.Title;
            StatusText.Text = !string.IsNullOrWhiteSpace(nowPlaying.Artist)
                ? $"{title} – {nowPlaying.Artist}"
                : title;
            var badge = UiText.DescribeSource(nowPlaying.SourceKind, nowPlaying.ConsensusSourceCount);
            StatusSubText.Text = badge.Label;
            StatusSubText.Visibility = Visibility.Visible;
        }
        else
        {
            StatusText.Text = view.Title;
            StatusSubText.Visibility = Visibility.Collapsed;
        }

        StatusDot.Fill = new SolidColorBrush(ParseColor(view.Accent));
        ActionItem.Header = view.Action;
        ActionItem.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
        ActionItem.IsEnabled = view.ActionEnabled;

        ToggleHideItem.Header = manualHidden ? "显示桌面歌词" : "隐藏桌面歌词";
        ToggleHideGlyph.Symbol = manualHidden ? SymbolRegular.Eye24 : SymbolRegular.EyeOff24;

        ModeSingleItem.IsChecked = string.Equals(displayMode, "single", StringComparison.OrdinalIgnoreCase);
        ModeKaraokeItem.IsChecked = string.Equals(displayMode, "karaoke", StringComparison.OrdinalIgnoreCase);
        ModeDoubleItem.IsChecked = !ModeSingleItem.IsChecked && !ModeKaraokeItem.IsChecked;
    }

    public void ShowAtCursor()
    {
        if (IsOpen)
        {
            IsOpen = false;
            return;
        }

        // 应用必须先成为前台窗口，点其他地方时 WPF 菜单才能收到失去激活的消息并自动关闭
        ForceForeground(_foregroundHook.Handle);

        PlacementTarget = null;
        Placement = PlacementMode.MousePoint;
        HorizontalOffset = 0;
        VerticalOffset = 0;
        IsOpen = true;
    }

    public void Dispose()
    {
        _foregroundHook.Dispose();
    }

    protected override void OnOpened(RoutedEventArgs e)
    {
        base.OnOpened(e);
        MoveToCursor();
    }

    private void MoveToCursor()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.Handle == IntPtr.Zero)
        {
            return;
        }

        if (!GetCursorPos(out var cursor) || !GetWindowRect(source.Handle, out var rect))
        {
            return;
        }

        var monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var work = info.Work;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var x = cursor.X - width;
        var y = cursor.Y - height;

        if (x + width > work.Right) x = work.Right - width;
        if (y + height > work.Bottom) y = work.Bottom - height;
        if (x < work.Left) x = work.Left;
        if (y < work.Top) y = work.Top;

        SetWindowPos(source.Handle, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private static void ForceForeground(IntPtr hwnd)
    {
        if (SetForegroundWindow(hwnd))
        {
            return;
        }

        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return;
        }

        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == currentThread)
        {
            return;
        }

        if (!AttachThreadInput(currentThread, foregroundThread, true))
        {
            return;
        }

        try
        {
            SetForegroundWindow(hwnd);
        }
        finally
        {
            AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return Color.FromRgb(0x00, 0xAE, 0xEC);
        }
    }

    private void OnActionClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke();

    private void OnShowClick(object sender, RoutedEventArgs e) => ShowRequested?.Invoke();

    private void OnExitClick(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();

    private void OnToggleHideClick(object sender, RoutedEventArgs e) => ToggleHideRequested?.Invoke();

    private void OnAdjustClick(object sender, RoutedEventArgs e) => AdjustRequested?.Invoke();

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
            DisplayModeRequested?.Invoke(mode);
        }
    }

    private void OnOffsetClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string raw } && int.TryParse(raw, out var delta))
        {
            OffsetNudgeRequested?.Invoke(delta);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);
}
