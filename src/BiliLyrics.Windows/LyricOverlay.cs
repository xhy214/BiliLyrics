using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using BiliLyrics.Core;

namespace BiliLyrics.Windows;

internal sealed class LyricOverlay : Window
{
    private readonly TextBlock current = CreateLine(38);
    private readonly TextBlock next = CreateLine(26);
    private readonly SolidColorBrush highlight = new(Color.FromRgb(114, 222, 255));

    public LyricOverlay()
    {
        var display = SystemParameters.WorkArea;
        Width = Math.Min(900, display.Width);
        Height = 125;
        Left = display.Left + (display.Width - Width) / 2;
        Top = Math.Max(display.Top, display.Bottom - Height - 42);
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        IsHitTestVisible = false;

        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(current);
        lines.Children.Add(next);
        next.Opacity = 0.76;
        Content = lines;
    }

    public void Render(LyricFrame frame, int mode)
    {
        next.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        next.Text = frame.Next;

        if (mode != 2)
        {
            current.Text = frame.Current;
            return;
        }

        current.Inlines.Clear();
        foreach (var segment in frame.Highlights)
        {
            Brush brush = segment.Progress switch
            {
                <= 0 => Brushes.White,
                >= 1 => highlight,
                _ => new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(highlight.Color, segment.Progress),
                        new(Colors.White, segment.Progress)
                    }, new Point(0, 0.5), new Point(1, 0.5))
            };
            current.Inlines.Add(new Run(segment.Text) { Foreground = brush });
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int extendedStyle = -20;
        const int clickThrough = 0x20;
        const int toolWindow = 0x80;
        const int noActivate = 0x08000000;
        var window = new WindowInteropHelper(this).Handle;
        SetWindowLong(window, extendedStyle, GetWindowLong(window, extendedStyle) | clickThrough | toolWindow | noActivate);
    }

    private static TextBlock CreateLine(double size) => new()
    {
        FontFamily = new FontFamily("Microsoft YaHei UI"),
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { ShadowDepth = 1, BlurRadius = 8, Opacity = 0.95 }
    };

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int value);
}
