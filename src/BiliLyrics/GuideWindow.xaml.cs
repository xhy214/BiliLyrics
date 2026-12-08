using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using BiliLyrics.Presentation;

namespace BiliLyrics;

public partial class GuideWindow : Window
{
    private static readonly Brush NormalLineBrush = CreateBrush("#8C00AEEC");
    private static readonly Brush ActiveLineBrush = CreateBrush("#FF00AEEC");

    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);

    private bool _snapX;
    private bool _snapY;
    private bool _cornerTopLeft;
    private bool _cornerTopRight;
    private bool _cornerBottomLeft;
    private bool _cornerBottomRight;

    public GuideWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyWindowStyles();
    }

    public void ShowGuides()
    {
        SetSnapState(false, false);
        SetCornerState(false, false, false, false);
        ApplyGeometry();
        if (!IsVisible)
        {
            Show();
        }

        EnsureTopmost();
    }

    public void SetSnapState(bool snapX, bool snapY)
    {
        if (_snapX == snapX && _snapY == snapY)
        {
            return;
        }

        _snapX = snapX;
        _snapY = snapY;
        VerticalGuide.Fill = snapX ? ActiveLineBrush : NormalLineBrush;
        HorizontalGuide.Fill = snapY ? ActiveLineBrush : NormalLineBrush;
    }

    public void SetCornerState(bool topLeft, bool topRight, bool bottomLeft, bool bottomRight)
    {
        if (_cornerTopLeft == topLeft
            && _cornerTopRight == topRight
            && _cornerBottomLeft == bottomLeft
            && _cornerBottomRight == bottomRight)
        {
            return;
        }

        _cornerTopLeft = topLeft;
        _cornerTopRight = topRight;
        _cornerBottomLeft = bottomLeft;
        _cornerBottomRight = bottomRight;
        CornerTopLeft.Stroke = topLeft ? ActiveLineBrush : NormalLineBrush;
        CornerTopRight.Stroke = topRight ? ActiveLineBrush : NormalLineBrush;
        CornerBottomLeft.Stroke = bottomLeft ? ActiveLineBrush : NormalLineBrush;
        CornerBottomRight.Stroke = bottomRight ? ActiveLineBrush : NormalLineBrush;
    }

    public void HideGuides()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    public void Shutdown()
    {
        try
        {
            Close();
        }
        catch
        {
        }
    }

    private static Brush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private void ApplyGeometry()
    {
        var bounds = ScreenGeometry.GetPrimaryBounds(this);
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;

        var work = ScreenGeometry.GetPrimaryWorkArea(this);
        var x0 = work.Left - bounds.Left;
        var y0 = work.Top - bounds.Top;
        var x1 = work.Right - bounds.Left;
        var y1 = work.Bottom - bounds.Top;

        Canvas.SetLeft(CornerTopLeft, x0);
        Canvas.SetTop(CornerTopLeft, y0);
        Canvas.SetLeft(CornerTopRight, x1);
        Canvas.SetTop(CornerTopRight, y0);
        Canvas.SetLeft(CornerBottomLeft, x0);
        Canvas.SetTop(CornerBottomLeft, y1);
        Canvas.SetLeft(CornerBottomRight, x1);
        Canvas.SetTop(CornerBottomRight, y1);
    }

    private void ApplyWindowStyles()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var style = GetWindowLong(handle, GwlExStyle);
        style |= WsExLayered | WsExTransparent | WsExNoActivate | WsExToolWindow;
        SetWindowLong(handle, GwlExStyle, style);
    }

    private void EnsureTopmost()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
