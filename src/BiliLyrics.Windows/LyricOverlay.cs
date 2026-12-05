using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BiliLyrics.Core;

namespace BiliLyrics.Windows;

internal sealed class LyricOverlay : Window
{
    private static readonly LyricFrame AdjustmentSample = new("拖动歌词窗口或边缘以调整", "在主窗口中完成调整", []);
    private readonly TextBlock current = CreateLine();
    private readonly TextBlock next = CreateLine();
    private readonly TextBlock outgoing = CreateLine();
    private readonly Border background = new() { CornerRadius = new CornerRadius(14) };
    private readonly Grid handles = new() { Visibility = Visibility.Collapsed };
    private readonly RectangleGeometry clipping = new();
    private SolidColorBrush foreground = Brushes.White;
    private SolidColorBrush highlight = Brushes.LightBlue;
    private string previousLine = "";
    private const int ExtendedStyle = -20;
    private const int ClickThrough = 0x20;

    public LyricOverlay()
    {
        MinWidth = 240;
        MinHeight = 80;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        IsHitTestVisible = false;

        var firstLine = new Grid();
        firstLine.Children.Add(outgoing);
        firstLine.Children.Add(current);
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 6, 14, 6) };
        lines.Children.Add(firstLine);
        lines.Children.Add(next);
        next.Opacity = 0.76;

        var layout = new Grid { Clip = clipping };
        layout.Children.Add(background);
        layout.Children.Add(lines);
        layout.Children.Add(handles);
        Content = layout;
        SizeChanged += (_, _) => clipping.Rect = new Rect(0, 0, ActualWidth, ActualHeight);

        AddHandle(0, 0, Cursors.SizeAll);
        AddHandle(-1, 0, Cursors.SizeWE);
        AddHandle(1, 0, Cursors.SizeWE);
        AddHandle(0, -1, Cursors.SizeNS);
        AddHandle(0, 1, Cursors.SizeNS);
        AddHandle(-1, -1, Cursors.SizeNWSE);
        AddHandle(1, 1, Cursors.SizeNWSE);
        AddHandle(-1, 1, Cursors.SizeNESW);
        AddHandle(1, -1, Cursors.SizeNESW);
    }

    public OverlayBounds Bounds => new(Left, Top, Width, Height);

    public void ApplyBounds(OverlayBounds? saved)
    {
        var area = SystemParameters.WorkArea;
        var width = Math.Clamp(saved?.Width ?? 900, MinWidth, Math.Max(MinWidth, area.Width));
        var height = Math.Clamp(saved?.Height ?? 125, MinHeight, Math.Max(MinHeight, area.Height));
        Left = Math.Clamp(saved?.Left ?? area.Left + (area.Width - width) / 2, area.Left,
            Math.Max(area.Left, area.Right - width));
        Top = Math.Clamp(saved?.Top ?? area.Top + 24, area.Top, Math.Max(area.Top, area.Bottom - height));
        Width = width;
        Height = height;
    }

    public void ApplyStyle(Preferences preferences)
    {
        foreground = new((Color)ColorConverter.ConvertFromString(preferences.Foreground));
        highlight = new((Color)ColorConverter.ConvertFromString(preferences.Highlight));
        background.Background = preferences.Theme switch
        {
            1 => new SolidColorBrush(Color.FromArgb(155, 19, 25, 38)),
            2 => new SolidColorBrush(Color.FromArgb(148, 47, 24, 62)),
            _ => Brushes.Transparent
        };
        var family = new FontFamily(preferences.Font);
        var weight = preferences.Weight switch
        {
            0 => FontWeights.Normal,
            2 => FontWeights.Bold,
            _ => FontWeights.SemiBold
        };
        foreach (var line in new[] { current, next, outgoing })
        {
            line.FontFamily = family;
            line.FontWeight = weight;
            line.Foreground = foreground;
            line.FontSize = line == next ? preferences.FontSize * 0.7 : preferences.FontSize;
        }
    }

    public void SetAdjusting(bool adjusting)
    {
        handles.Visibility = adjusting ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = adjusting;
        if (adjusting)
        {
            Render(AdjustmentSample, 1);
            Show();
        }
        else
        {
            Hide();
        }
        UpdateClickThrough();
    }

    public void Render(LyricFrame frame, int mode)
    {
        next.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        next.Text = frame.Next;

        if (!string.Equals(previousLine, frame.Current, StringComparison.Ordinal))
        {
            outgoing.Text = IsVisible ? previousLine : "";
            previousLine = frame.Current;
            var duration = TimeSpan.FromMilliseconds(140);
            outgoing.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration));
            current.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration));
        }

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
                <= 0 => foreground,
                >= 1 => highlight,
                _ => new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(highlight.Color, segment.Progress),
                        new(foreground.Color, segment.Progress)
                    }, new Point(0, 0.5), new Point(1, 0.5))
            };
            current.Inlines.Add(new Run(segment.Text) { Foreground = brush });
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int toolWindow = 0x80;
        const int noActivate = 0x08000000;
        var window = new WindowInteropHelper(this).Handle;
        SetWindowLong(window, ExtendedStyle, GetWindowLong(window, ExtendedStyle) | toolWindow | noActivate);
        UpdateClickThrough();
    }

    private void UpdateClickThrough()
    {
        var window = new WindowInteropHelper(this).Handle;
        if (window == 0)
            return;

        int style = GetWindowLong(window, ExtendedStyle);
        SetWindowLong(window, ExtendedStyle, IsHitTestVisible ? style & ~ClickThrough : style | ClickThrough);
    }

    private void AddHandle(int x, int y, Cursor cursor)
    {
        var handle = new Thumb
        {
            Cursor = cursor,
            Focusable = false,
            HorizontalAlignment = x switch { -1 => HorizontalAlignment.Left, 1 => HorizontalAlignment.Right, _ => HorizontalAlignment.Stretch },
            VerticalAlignment = y switch { -1 => VerticalAlignment.Top, 1 => VerticalAlignment.Bottom, _ => VerticalAlignment.Stretch },
            Width = x == 0 ? double.NaN : 10,
            Height = y == 0 ? double.NaN : 10
        };
        var hitArea = new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty,
            new SolidColorBrush(Color.FromArgb(x == 0 && y == 0 ? (byte)40 : (byte)84, 114, 222, 255)));
        handle.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = hitArea };
        Point start = default;
        OverlayBounds original = Bounds;
        handle.DragStarted += (_, _) =>
        {
            start = PointToScreen(Mouse.GetPosition(this));
            original = Bounds;
        };
        handle.DragDelta += (_, _) =>
        {
            var screen = PointToScreen(Mouse.GetPosition(this));
            var dpi = VisualTreeHelper.GetDpi(this);
            double dx = (screen.X - start.X) / dpi.DpiScaleX;
            double dy = (screen.Y - start.Y) / dpi.DpiScaleY;
            if (x == 0 && y == 0)
            {
                Left = original.Left + dx;
                Top = original.Top + dy;
                return;
            }

            Width = Math.Max(MinWidth, original.Width + x * dx);
            Height = Math.Max(MinHeight, original.Height + y * dy);
            if (x < 0)
                Left = original.Left + original.Width - Width;
            if (y < 0)
                Top = original.Top + original.Height - Height;
        };
        handles.Children.Add(handle);
    }

    private static TextBlock CreateLine() => new()
    {
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { ShadowDepth = 1, BlurRadius = 8, Opacity = 0.95 }
    };

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int value);
}
