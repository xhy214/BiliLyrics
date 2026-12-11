using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BiliLyrics.Models;
using BiliLyrics.Presentation;
using BiliLyrics.Services;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;

namespace BiliLyrics;

public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const double SnapThreshold = 12;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly LyricLine PlaceholderCurrent = new(0, 4, "拖动歌词框调整位置");
    private static readonly LyricLine PlaceholderNext = new(0, 4, "完成后点击“完成调整”");

    private readonly ConfigService _config;
    private readonly LyricsController _controller;
    private readonly DispatcherTimer _timer;
    private readonly RectangleGeometry _highlightClip = new(new Rect(0, 0, 0, 0));
    private readonly GuideWindow _guide;

    private LyricLine? _displayedCurrent;
    private LyricLine? _displayedNext;
    private LyricLine? _pendingCurrent;
    private LyricLine? _pendingNext;
    private bool _fading;
    private bool _adjusting;
    private bool _windowVisible;
    private bool _interactive;
    private bool _placeholderShown;
    private bool _closing;
    private bool _cursorHoverFaded;
    private int _hideVersion;
    private long _topmostReassertAt;
    private bool _dragging;
    private double _dragScale = 1;
    private Point _dragCursorOffset;
    private Rect _dragScreenBounds;
    private Rect _dragWorkArea;

    public OverlayWindow(ConfigService config, LyricsController controller)
    {
        _config = config;
        _controller = controller;

        InitializeComponent();

        _guide = new GuideWindow();
        CurrentHighlight.Clip = _highlightClip;

        ApplyGeometry();
        ApplySettings();

        SourceInitialized += (_, _) => ApplyWindowStyles(clickThrough: !_interactive);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        _timer.Tick += OnTick;
        _timer.Start();

        Root.LostMouseCapture += (_, _) => EndDrag();

        Closed += (_, _) =>
        {
            _closing = true;
            _timer.Stop();
        };
    }

    public void ApplySettings()
    {
        var theme = LyricsThemes.Get(_config.Config.Theme);
        UpdatePanelAppearance(theme);

        var textBrush = CreateBrush(_config.Config.LyricsTextColor, theme.RecommendedTextColor);
        var highlightBrush = CreateHighlightBrush(_config.Config.LyricsHighlightColor, theme);

        var fontName = string.IsNullOrWhiteSpace(_config.Config.LyricsFontFamily)
            ? "Microsoft YaHei UI"
            : _config.Config.LyricsFontFamily;
        var fontFamily = new FontFamily(fontName);
        var fontSize = Math.Clamp(_config.Config.LyricsFontSize, 12, 120);
        var nextFontSize = Math.Max(12, Math.Round(fontSize * 0.78));
        var weight = FontWeight.FromOpenTypeWeight(Math.Clamp(_config.Config.LyricsFontWeight, 100, 900));

        var strokeLevel = string.IsNullOrWhiteSpace(_config.Config.StrokeLevel)
            ? theme.DefaultStrokeLevel
            : _config.Config.StrokeLevel;
        var strokeWidth = LyricsThemes.ResolveStrokeWidth(strokeLevel, fontSize);
        var nextStrokeWidth = LyricsThemes.ResolveStrokeWidth(strokeLevel, nextFontSize);
        var strokeBrush = strokeWidth > 0 ? CreateBrush(theme.StrokeColor, "#CC000000") : Brushes.Transparent;

        CurrentBase.Fill = textBrush;
        CurrentBase.Stroke = strokeBrush;
        CurrentBase.StrokeThickness = strokeWidth;
        CurrentBase.FontFamily = fontFamily;
        CurrentBase.FontSize = fontSize;
        CurrentBase.FontWeight = weight;

        CurrentHighlight.Fill = highlightBrush;
        CurrentHighlight.Stroke = strokeBrush;
        CurrentHighlight.StrokeThickness = strokeWidth;
        CurrentHighlight.FontFamily = fontFamily;
        CurrentHighlight.FontSize = fontSize;
        CurrentHighlight.FontWeight = weight;

        NextText.Fill = textBrush;
        NextText.Stroke = strokeBrush;
        NextText.StrokeThickness = nextStrokeWidth;
        NextText.FontFamily = fontFamily;
        NextText.FontSize = nextFontSize;
        NextText.FontWeight = weight;

        if (!string.IsNullOrWhiteSpace(theme.GlowColor) && theme.GlowOpacity > 0)
        {
            var glowColor = ParseColor(theme.GlowColor, Colors.Black);
            var blur = string.Equals(theme.Id, "neon", StringComparison.OrdinalIgnoreCase) ? 14 : 6;
            CurrentBase.Effect = new DropShadowEffect
            {
                Color = glowColor,
                BlurRadius = blur,
                ShadowDepth = 0,
                Opacity = theme.GlowOpacity,
            };
            NextText.Effect = new DropShadowEffect
            {
                Color = glowColor,
                BlurRadius = Math.Max(4, blur - 2),
                ShadowDepth = 0,
                Opacity = theme.GlowOpacity * 0.7,
            };
            CurrentHighlight.Effect = string.Equals(theme.Id, "neon", StringComparison.OrdinalIgnoreCase)
                ? new DropShadowEffect
                {
                    Color = ParseColor(_config.Config.LyricsHighlightColor, Colors.HotPink),
                    BlurRadius = 12,
                    ShadowDepth = 0,
                    Opacity = 0.6,
                }
                : null;
        }
        else
        {
            CurrentBase.Effect = null;
            NextText.Effect = null;
            CurrentHighlight.Effect = null;
        }

        if (_displayedCurrent != null)
        {
            CurrentBase.Text = _displayedCurrent.Text;
            CurrentHighlight.Text = _displayedCurrent.Text;
        }

        if (_displayedNext != null)
        {
            NextText.Text = _displayedNext.Text;
        }

        if (!_config.Config.FadeOnHover && _cursorHoverFaded)
        {
            SetHoverFaded(false);
        }
    }

    private void UpdatePanelAppearance(LyricsTheme? themeOverride = null)
    {
        var theme = themeOverride ?? LyricsThemes.Get(_config.Config.Theme);
        var configuredOpacity = _config.Config.BackgroundOpacityCustomized
            ? _config.Config.OverlayBackgroundOpacity
            : theme.DefaultOpacity;
        var opacity = Math.Clamp(configuredOpacity, 0, 100) / 100.0;

        // 调整位置时必须有可见的底框，否则全透明时用户看不到歌词框边界。
        if (_adjusting)
        {
            opacity = Math.Max(opacity, 0.5);
        }

        if (opacity <= 0)
        {
            Panel.Background = Brushes.Transparent;
            Panel.BorderThickness = new Thickness(0);
            return;
        }

        Panel.Background = CreateAlphaBrush(theme.PanelColor, opacity);
        Panel.BorderBrush = CreateAlphaBrush(theme.BorderColor, Math.Min(1.0, opacity + 0.15));
        Panel.BorderThickness = theme.HasPanel || _adjusting ? new Thickness(1) : new Thickness(0);
    }

    public void BeginAdjustment()
    {
        _adjusting = true;
        _interactive = true;
        SetHoverFaded(false);
        UpdatePanelAppearance();
        _hideVersion++;
        _windowVisible = true;
        _fading = false;
        _displayedCurrent = null;
        _displayedNext = null;

        _guide.ShowGuides();

        if (!IsVisible)
        {
            Show();
        }

        Root.BeginAnimation(OpacityProperty, null);
        Root.Opacity = 1;
        CurrentHost.BeginAnimation(OpacityProperty, null);
        CurrentHost.Opacity = 1;
        CurrentShift.BeginAnimation(TranslateTransform.YProperty, null);
        CurrentShift.Y = 0;

        SetInteractive(true);
        EnsureTopmost();
        UpdateContent(_controller.GetRenderState());
    }

    public void EndAdjustment()
    {
        if (!_adjusting)
        {
            return;
        }

        _adjusting = false;
        UpdatePanelAppearance();
        EndDrag();
        _guide.HideGuides();
        SetInteractive(false);
        SaveGeometry();
        _displayedCurrent = null;
        _displayedNext = null;

        var state = _controller.GetRenderState();
        if (state.ShouldShow)
        {
            UpdateContent(state);
        }
        else
        {
            HideOverlay();
        }
    }

    public void SaveGeometry()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (!IsFinite(Left) || !IsFinite(Top) || !IsFinite(width) || !IsFinite(height) || width <= 0 || height <= 0)
        {
            return;
        }

        _config.Config.OverlayLeft = Math.Round(Left, 1);
        _config.Config.OverlayTop = Math.Round(Top, 1);
        _config.Config.OverlayWidth = Math.Round(width, 1);
        _config.Config.OverlayHeight = Math.Round(height, 1);
        _config.Save();
    }

    public void Shutdown()
    {
        try
        {
            SaveGeometry();
        }
        catch
        {
        }

        _closing = true;
        _timer.Stop();
        _guide.Shutdown();
        try
        {
            Close();
        }
        catch
        {
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        var state = _controller.GetRenderState();
        var shouldShow = state.ShouldShow;

        if (shouldShow && !_windowVisible)
        {
            ShowOverlay();
        }
        else if (!shouldShow && _windowVisible)
        {
            HideOverlay();
        }

        if (!_windowVisible && !_adjusting)
        {
            return;
        }

        if (Environment.TickCount64 - _topmostReassertAt >= 1000)
        {
            EnsureTopmost();
        }

        UpdateHoverFade();
        UpdateContent(state);
    }

    private void UpdateHoverFade()
    {
        if (_adjusting || !_config.Config.FadeOnHover || !IsVisible)
        {
            if (_cursorHoverFaded)
            {
                SetHoverFaded(false);
            }
            return;
        }

        var scale = ScreenGeometry.GetDpiScale(this);
        if (!GetCursorPos(out var native))
        {
            return;
        }

        var cx = native.X / scale;
        var cy = native.Y / scale;
        const double pad = 10;
        var inside = cx >= Left - pad
            && cx <= Left + ActualWidth + pad
            && cy >= Top - pad
            && cy <= Top + ActualHeight + pad;

        if (inside != _cursorHoverFaded)
        {
            SetHoverFaded(inside);
        }
    }

    private void SetHoverFaded(bool faded)
    {
        _cursorHoverFaded = faded;
        var target = faded ? 0.16 : 1.0;
        var duration = _config.Config.ReduceMotion ? TimeSpan.FromMilliseconds(40) : TimeSpan.FromMilliseconds(160);
        HoverFadeHost.BeginAnimation(OpacityProperty, new DoubleAnimation(target, duration));
    }

    private void UpdateContent(LyricsRenderState state)
    {
        var current = state.Current;
        var next = state.Next;
        var usePlaceholder = _adjusting && current == null;
        if (usePlaceholder)
        {
            current = PlaceholderCurrent;
            next = PlaceholderNext;
        }

        _placeholderShown = usePlaceholder;

        var currentChanged = !ReferenceEquals(current, _displayedCurrent);
        var nextChanged = !ReferenceEquals(next, _displayedNext);

        if (currentChanged)
        {
            ScheduleLineChange(current, next);
        }
        else if (nextChanged && !_fading)
        {
            _pendingNext = next;
            _displayedNext = next;
            NextText.Text = next?.Text ?? "";
            UpdateNextVisibility();
        }

        UpdateNextVisibility();

        if (_placeholderShown)
        {
            CurrentHighlight.Visibility = Visibility.Collapsed;
            return;
        }

        if (state.Mode == LyricsDisplayMode.Karaoke && _displayedCurrent != null && !_fading)
        {
            var highlightDuration = GetHighlightDuration(_displayedCurrent);
            var progress = highlightDuration > 0
                ? (state.Time - _displayedCurrent.From) / highlightDuration
                : 0;
            progress = Math.Clamp(progress, 0, 1);

            CurrentHighlight.Visibility = Visibility.Visible;
            var width = Math.Max(0, CurrentHighlight.ActualWidth * progress);
            var height = Math.Max(1, CurrentHighlight.ActualHeight);
            _highlightClip.Rect = new Rect(0, 0, width, height);
        }
        else
        {
            CurrentHighlight.Visibility = Visibility.Collapsed;
        }
    }

    private static double GetHighlightDuration(LyricLine line)
    {
        var length = 0;
        foreach (var ch in line.Text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                length++;
            }
        }

        var paced = Math.Max(4.5, length * 0.45);
        return Math.Min(line.Duration, paced);
    }

    private void ScheduleLineChange(LyricLine? current, LyricLine? next)
    {
        _pendingCurrent = current;
        _pendingNext = next;

        if (_adjusting || !IsVisible || _displayedCurrent == null)
        {
            ApplyLineTexts();
            return;
        }

        if (_fading)
        {
            return;
        }

        _fading = true;
        CurrentHighlight.Visibility = Visibility.Collapsed;
        var reduceMotion = _config.Config.ReduceMotion;

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(100));
        fadeOut.Completed += (_, _) =>
        {
            if (_closing)
            {
                return;
            }

            ApplyLineTexts();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = ease,
            };
            fadeIn.Completed += (_, _) => _fading = false;
            CurrentHost.BeginAnimation(OpacityProperty, fadeIn);

            if (!reduceMotion)
            {
                var slideIn = new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(210))
                {
                    EasingFunction = ease,
                };
                CurrentShift.BeginAnimation(TranslateTransform.YProperty, slideIn);
            }
            else
            {
                CurrentShift.BeginAnimation(TranslateTransform.YProperty, null);
                CurrentShift.Y = 0;
            }
        };

        CurrentHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void ApplyLineTexts()
    {
        _displayedCurrent = _pendingCurrent;
        _displayedNext = _pendingNext;

        var currentText = _displayedCurrent?.Text ?? "";
        var nextText = _displayedNext?.Text ?? "";
        CurrentBase.Text = currentText;
        CurrentHighlight.Text = currentText;
        NextText.Text = nextText;
        CurrentHighlight.Visibility = Visibility.Collapsed;
        _highlightClip.Rect = new Rect(0, 0, 0, 0);
        UpdateNextVisibility();
    }

    private void UpdateNextVisibility()
    {
        var singleLine = LyricsController.ParseMode(_config.Config.DisplayMode) == LyricsDisplayMode.SingleLine;
        NextText.Visibility = !singleLine && !string.IsNullOrEmpty(NextText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ShowOverlay()
    {
        _hideVersion++;
        _windowVisible = true;
        _displayedCurrent = null;
        _displayedNext = null;
        _pendingCurrent = null;
        _pendingNext = null;
        _fading = false;
        _cursorHoverFaded = false;

        if (!IsVisible)
        {
            Show();
        }

        HoverFadeHost.BeginAnimation(OpacityProperty, null);
        HoverFadeHost.Opacity = 1;
        CurrentHost.BeginAnimation(OpacityProperty, null);
        CurrentHost.Opacity = 1;
        CurrentShift.BeginAnimation(TranslateTransform.YProperty, null);
        CurrentShift.Y = 0;

        Root.BeginAnimation(OpacityProperty, null);
        Root.Opacity = 0;
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

        ApplyWindowStyles(clickThrough: !_adjusting);
        EnsureTopmost();
    }

    private void HideOverlay()
    {
        _windowVisible = false;
        var version = ++_hideVersion;
        if (!IsVisible)
        {
            return;
        }

        // 暂停或切换时用 380ms 柔和淡出，避免画面闪烁
        var animation = new DoubleAnimation(Root.Opacity, 0, TimeSpan.FromMilliseconds(380));
        animation.Completed += (_, _) =>
        {
            if (_closing)
            {
                return;
            }

            if (version == _hideVersion && !_windowVisible && !_adjusting)
            {
                Hide();
                _displayedCurrent = null;
                _displayedNext = null;
            }
        };

        Root.BeginAnimation(OpacityProperty, animation);
    }

    private void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        ApplyWindowStyles(clickThrough: !interactive);

        var visibility = interactive ? Visibility.Visible : Visibility.Collapsed;
        AdjustHitArea.Visibility = visibility;
        AdjustFrame.Visibility = visibility;

        Root.Cursor = interactive ? Cursors.SizeAll : Cursors.Arrow;
        Focusable = interactive;
        if (interactive)
        {
            Activate();
        }
    }

    private void ApplyGeometry()
    {
        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        var maxHeight = Math.Max(80, workArea.Height - 40);
        ApplyConfiguredSize(workArea);

        var nominalHeight = Math.Min(
            _config.Config.OverlayHeight is double savedHeight && savedHeight >= 60 ? savedHeight : 170,
            maxHeight);

        var left = _config.Config.OverlayLeft ?? (workArea.Left + (workArea.Width - Width) / 2);
        var top = _config.Config.OverlayTop ?? (workArea.Top + 24);

        Left = ClampCoordinate(left, workArea.Left, workArea.Width, Width);
        Top = ClampCoordinate(top, workArea.Top, workArea.Height, nominalHeight);
    }

    public double RenderedHeight
    {
        get
        {
            UpdateLayout();
            return IsFinite(ActualHeight) ? ActualHeight : 0;
        }
    }

    public void ApplySize()
    {
        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        ApplyConfiguredSize(workArea);

        if (IsFinite(Left))
        {
            Left = ClampCoordinate(Left, workArea.Left, workArea.Width, Width);
        }
    }

    private void ApplyConfiguredSize(Rect workArea)
    {
        var maxWidth = Math.Max(240, workArea.Width - 40);
        var maxHeight = Math.Max(80, workArea.Height - 40);
        var width = _config.Config.OverlayWidth is double savedWidth && savedWidth >= 240
            ? Math.Min(savedWidth, maxWidth)
            : Math.Min(760, maxWidth);

        Width = width;
        MaxHeight = maxHeight;

        if (_config.Config.OverlayAutoHeight)
        {
            SizeToContent = System.Windows.SizeToContent.Height;
            ClearValue(HeightProperty);
        }
        else
        {
            var height = _config.Config.OverlayHeight is double savedHeight && savedHeight >= 60
                ? Math.Min(savedHeight, maxHeight)
                : Math.Min(170, maxHeight);
            SizeToContent = System.Windows.SizeToContent.Manual;
            Height = height;
        }
    }

    private static double ClampCoordinate(double value, double origin, double extent, double size)
    {
        var min = origin - size + 60;
        var max = origin + extent - 60;
        return max < min ? origin : Math.Min(Math.Max(value, min), max);
    }

    private void OnRootMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_adjusting || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _dragScale = ScreenGeometry.GetDpiScale(this);
        if (!TryGetCursorPosition(out var cursor))
        {
            return;
        }

        _dragCursorOffset = new Point(cursor.X - Left, cursor.Y - Top);
        _dragScreenBounds = ScreenGeometry.GetPrimaryBounds(this);
        _dragWorkArea = ScreenGeometry.GetPrimaryWorkArea(this);
        _dragging = true;
        Root.CaptureMouse();
        e.Handled = true;
    }

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || !_adjusting)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        if (!TryGetCursorPosition(out var cursor))
        {
            return;
        }

        var left = cursor.X - _dragCursorOffset.X;
        var top = cursor.Y - _dragCursorOffset.Y;

        var screenCenterX = _dragScreenBounds.Left + _dragScreenBounds.Width / 2;
        var screenCenterY = _dragScreenBounds.Top + _dragScreenBounds.Height / 2;
        var width = ActualWidth;
        var height = ActualHeight;

        var snapLeft = Math.Abs(left - _dragWorkArea.Left) <= SnapThreshold;
        var snapRight = Math.Abs(left + width - _dragWorkArea.Right) <= SnapThreshold;
        var snapTop = Math.Abs(top - _dragWorkArea.Top) <= SnapThreshold;
        var snapBottom = Math.Abs(top + height - _dragWorkArea.Bottom) <= SnapThreshold;

        var snapCenterX = Math.Abs(left + width / 2 - screenCenterX) <= SnapThreshold;
        var snapCenterY = Math.Abs(top + height / 2 - screenCenterY) <= SnapThreshold;

        if (snapLeft)
        {
            left = _dragWorkArea.Left;
        }
        else if (snapRight)
        {
            left = _dragWorkArea.Right - width;
        }
        else if (snapCenterX)
        {
            left = screenCenterX - width / 2;
        }

        if (snapTop)
        {
            top = _dragWorkArea.Top;
        }
        else if (snapBottom)
        {
            top = _dragWorkArea.Bottom - height;
        }
        else if (snapCenterY)
        {
            top = screenCenterY - height / 2;
        }

        Left = left;
        Top = top;
        _guide.SetSnapState(snapCenterX && !snapLeft && !snapRight, snapCenterY && !snapTop && !snapBottom);
        _guide.SetCornerState(
            snapLeft && snapTop,
            snapRight && snapTop,
            snapLeft && snapBottom,
            snapRight && snapBottom);
        e.Handled = true;
    }

    private void OnRootMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        if (Root.IsMouseCaptured)
        {
            Root.ReleaseMouseCapture();
        }

        _guide.SetSnapState(false, false);
        _guide.SetCornerState(false, false, false, false);
    }

    private bool TryGetCursorPosition(out Point position)
    {
        position = default;
        if (!GetCursorPos(out var native))
        {
            return false;
        }

        position = new Point(native.X / _dragScale, native.Y / _dragScale);
        return true;
    }

    private void ApplyWindowStyles(bool clickThrough)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var style = GetWindowLong(handle, GwlExStyle);
        style |= WsExLayered | WsExToolWindow;
        if (clickThrough)
        {
            style |= WsExTransparent | WsExNoActivate;
        }
        else
        {
            style &= ~(WsExTransparent | WsExNoActivate);
        }

        SetWindowLong(handle, GwlExStyle, style);
        EnsureTopmost();
    }

    private void EnsureTopmost()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        _topmostReassertAt = Environment.TickCount64;
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static MediaColor ParseColor(string? hex, MediaColor fallback)
    {
        try
        {
            return (MediaColor)MediaColorConverter.ConvertFromString(hex ?? "");
        }
        catch
        {
            return fallback;
        }
    }

    private static SolidColorBrush CreateBrush(string? hex, string fallbackHex = "#FFFFFF")
    {
        var color = ParseColor(hex, ParseColor(fallbackHex, Colors.White));
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Brush CreateHighlightBrush(string? selectedHex, LyricsTheme theme)
    {
        var start = ParseColor(selectedHex, ParseColor(theme.RecommendedHighlightColor, Colors.HotPink));
        if (!string.IsNullOrWhiteSpace(theme.HighlightGradientEnd)
            && string.Equals(selectedHex, theme.RecommendedHighlightColor, StringComparison.OrdinalIgnoreCase))
        {
            var end = ParseColor(theme.HighlightGradientEnd, start);
            var gradient = new LinearGradientBrush(start, end, new Point(0, 0.5), new Point(1, 0.5));
            gradient.Freeze();
            return gradient;
        }

        var brush = new SolidColorBrush(start);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateAlphaBrush(string? hex, double alphaScale)
    {
        var color = ParseColor(hex, Colors.Black);
        var alpha = (byte)Math.Round(Math.Clamp(alphaScale, 0, 1) * color.A);
        var brush = new SolidColorBrush(MediaColor.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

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
