using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace BiliLyrics.Presentation;

/// <summary>
/// 支持高质量外描边和渐变填充的歌词文本控件。
/// 使用 FormattedText.BuildGeometry 先绘底层圆角外描边，再绘顶层填充，避免描边侵蚀笔画。
/// </summary>
public sealed class OutlinedTextBlock : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily),
        typeof(FontFamily),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(new FontFamily("Microsoft YaHei UI"), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(34.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight),
        typeof(FontWeight),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(FontWeights.SemiBold, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill),
        typeof(Brush),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender, OnPenPropertyChanged));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnPenPropertyChanged));

    public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(
        nameof(TextAlignment),
        typeof(TextAlignment),
        typeof(OutlinedTextBlock),
        new FrameworkPropertyMetadata(TextAlignment.Center, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    private FormattedText? _formattedText;
    private Geometry? _geometry;
    private Pen? _strokePen;
    private double _lastMaxWidth = -1;

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public TextAlignment TextAlignment
    {
        get => (TextAlignment)GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (OutlinedTextBlock)d;
        control._formattedText = null;
        control._geometry = null;
    }

    private static void OnPenPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (OutlinedTextBlock)d;
        control._strokePen = null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (string.IsNullOrEmpty(Text))
        {
            _formattedText = null;
            _geometry = null;
            return new Size(0, 0);
        }

        var pad = Math.Max(0, StrokeThickness);
        var maxTextWidth = double.IsInfinity(availableSize.Width)
            ? 0
            : Math.Max(1, availableSize.Width - pad * 2);

        EnsureFormattedText(maxTextWidth);
        if (_formattedText == null)
        {
            return new Size(0, 0);
        }

        var width = Math.Ceiling(_formattedText.WidthIncludingTrailingWhitespace + pad * 2);
        var height = Math.Ceiling(_formattedText.Height + pad * 2);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!string.IsNullOrEmpty(Text))
        {
            var pad = Math.Max(0, StrokeThickness);
            var maxTextWidth = Math.Max(1, finalSize.Width - pad * 2);
            EnsureFormattedText(maxTextWidth);
        }

        return finalSize;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (string.IsNullOrEmpty(Text))
        {
            return;
        }

        var pad = Math.Max(0, StrokeThickness);
        var maxTextWidth = ActualWidth > 0 ? Math.Max(1, ActualWidth - pad * 2) : 0;
        EnsureFormattedText(maxTextWidth);
        if (_formattedText == null)
        {
            return;
        }

        _geometry ??= BuildTextGeometry(pad);
        if (_geometry == null)
        {
            return;
        }

        if (StrokeThickness > 0 && Stroke != null && Stroke != Brushes.Transparent)
        {
            _strokePen ??= CreateStrokePen();
            drawingContext.DrawGeometry(null, _strokePen, _geometry);
        }

        drawingContext.DrawGeometry(Fill, null, _geometry);
    }

    private void EnsureFormattedText(double maxTextWidth)
    {
        if (_formattedText != null && Math.Abs(_lastMaxWidth - maxTextWidth) < 0.5)
        {
            return;
        }

        _lastMaxWidth = maxTextWidth;
        _geometry = null;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeight, FontStretches.Normal);
        var formatted = new FormattedText(
            Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            Math.Max(8, FontSize),
            Brushes.White,
            dpi)
        {
            TextAlignment = TextAlignment,
            Trimming = TextTrimming.None,
        };

        if (maxTextWidth > 0)
        {
            formatted.MaxTextWidth = maxTextWidth;
        }

        _formattedText = formatted;
    }

    private Geometry? BuildTextGeometry(double pad)
    {
        if (_formattedText == null)
        {
            return null;
        }

        // 当 MaxTextWidth == 0 且 TextAlignment == Center 时，FormattedText 以 x=0 为中轴线向左右展开，
        // 需要把原点偏移到控件中线。
        double originX = pad;
        if (_formattedText.MaxTextWidth <= 0 && TextAlignment == TextAlignment.Center)
        {
            originX = pad + _formattedText.WidthIncludingTrailingWhitespace / 2.0;
        }

        return _formattedText.BuildGeometry(new Point(originX, pad));
    }

    private Pen CreateStrokePen()
    {
        // 双倍宽度画在底层，顶层填充覆盖内半边，得到干净的纯外描边效果
        var pen = new Pen(Stroke, StrokeThickness * 2.0)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        if (pen.CanFreeze)
        {
            pen.Freeze();
        }

        return pen;
    }
}
