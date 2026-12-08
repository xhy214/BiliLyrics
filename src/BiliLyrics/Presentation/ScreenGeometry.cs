using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace BiliLyrics.Presentation;

public static class ScreenGeometry
{
    public static Rect GetPrimaryWorkArea(Window window)
    {
        var screen = Forms.Screen.PrimaryScreen;
        var area = screen != null ? screen.WorkingArea : default;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return new Rect(0, 0, 960, 540);
        }

        return ToRect(area, window);
    }

    public static Rect GetPrimaryBounds(Window window)
    {
        var screen = Forms.Screen.PrimaryScreen;
        var area = screen != null ? screen.Bounds : default;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return new Rect(0, 0, 960, 540);
        }

        return ToRect(area, window);
    }

    private static Rect ToRect(System.Drawing.Rectangle area, Window window)
    {
        var scale = GetDpiScale(window);
        return new Rect(
            area.Left / scale,
            area.Top / scale,
            area.Width / scale,
            area.Height / scale);
    }

    public static double GetDpiScale(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var dpi = handle == IntPtr.Zero ? 96u : GetDpiForWindow(handle);
        if (dpi == 0)
        {
            dpi = 96;
        }

        return dpi / 96.0;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);
}
