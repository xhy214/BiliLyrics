using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BiliLyrics.Models;
using BiliLyrics.Presentation;
using BiliLyrics.Services;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;
using WpfMessageBox = System.Windows.MessageBox;

namespace BiliLyrics;

public partial class MainWindow : Window
{
    private static readonly string[] TextColorPalette =
    {
        "#EEEEEE", "#FFE7B3", "#FBD3CB", "#FDD1EA",
        "#E2DDFE", "#C2E6FF", "#B6ECF7", "#E3F7BA",
    };

    private static readonly string[] HighlightColorPalette =
    {
        "#F5E147", "#FFA057", "#FF9592", "#FF8DCC",
        "#BAA7FF", "#70B8FF", "#4CCCE6", "#3DD68C",
    };

    private static readonly string[] PreferredFontNames =
    {
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "DengXian",
        "SimHei",
        "SimSun",
        "KaiTi",
        "FangSong",
    };

    private static readonly StylePreset[] StylePresets =
    {
        new("small", 24, 500),
        new("standard", 34, 600),
        new("large", 44, 600),
        new("xlarge", 56, 700),
    };

    private const double HomeWindowWidth = 500;
    private const double SettingsWindowWidth = 840;

    private readonly ConfigService _config;
    private readonly StartupService _startup;
    private readonly BilibiliClientService _client;
    private readonly LyricsController _lyrics;
    private readonly OverlayWindow _overlay;
    private readonly DispatcherTimer _saveTimer;
    private readonly RectangleGeometry _previewHighlightClip = new(new Rect(0, 0, 0, 0));
    private readonly RectangleGeometry _previewStageClip = new(new Rect(0, 0, 0, 0), 12, 12);
    private readonly DispatcherTimer _previewTimer;

    private long _previewStartedAt;

    private bool _actionRunning;
    private bool _exitAllowed;
    private bool _suppressSettings;
    private bool _adjusting;
    private bool _centered;

    public MainWindow(
        ConfigService config,
        StartupService startup,
        BilibiliClientService client,
        LyricsController lyrics,
        OverlayWindow overlay)
    {
        _config = config;
        _startup = startup;
        _client = client;
        _lyrics = lyrics;
        _overlay = overlay;

        _saveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _config.Save();
        };

        InitializeComponent();

        PreviewLight.IsChecked = true;

        PreviewCurrentHighlight.Clip = _previewHighlightClip;
        PreviewStage.Clip = _previewStageClip;
        PreviewStage.SizeChanged += OnPreviewStageSizeChanged;
        PreviewSection.SizeChanged += OnPreviewSectionSizeChanged;
        _previewTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _previewTimer.Tick += OnPreviewTick;

        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;

        _suppressSettings = true;
        LoadSettingsUi();
        _suppressSettings = false;

        _client.StateChanged += OnClientStateChanged;
        _lyrics.StatusChanged += OnLyricsStatusChanged;

        UpdateSnapshot(_client.Current);
        UpdateLyricsStatus(_lyrics.Status);
        UpdatePreview();
    }

    public event EventHandler? HiddenToTray;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        MaxHeight = Math.Max(320, Math.Min(workArea.Height - 8, 760));
        MaxWidth = Math.Max(360, workArea.Width - 8);

        if (_centered)
        {
            return;
        }

        _centered = true;
        CenterWindow();
    }

    private void CenterWindow()
    {
        UpdateLayout();
        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - ActualHeight) / 2);
    }

    private void CenterAfterLayout()
    {
        Dispatcher.BeginInvoke(new Action(CenterWindow), DispatcherPriority.Loaded);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_centered)
        {
            return;
        }

        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        var maxTop = workArea.Bottom - ActualHeight;
        if (Top > maxTop)
        {
            Top = Math.Max(workArea.Top, maxTop);
        }
    }

    public async Task RunPrimaryActionAsync()
    {
        if (_actionRunning)
        {
            return;
        }

        var state = _client.Current.State;
        if (state is ClientState.Busy or ClientState.Connected)
        {
            return;
        }

        _actionRunning = true;
        UpdateSnapshot(_client.Current);
        try
        {
            var result = state == ClientState.RunningNormal
                ? await _client.RestartAsync()
                : await _client.StartAsync();

            if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
            {
                WpfMessageBox.Show(this, result.Error, "BiliLyrics", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, $"操作失败：{ex.Message}", "BiliLyrics", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _actionRunning = false;
            UpdateSnapshot(_client.Current);
        }
    }

    public void AllowExit()
    {
        FlushPendingSave();
        _exitAllowed = true;
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        CenterWindow();

        UpdateSnapshot(_client.Current);
        UpdateLyricsStatus(_lyrics.Status);
        _ = _client.RefreshAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exitAllowed)
        {
            EndAdjustment();
            FlushPendingSave();
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }

        base.OnClosing(e);
    }

    private void LoadSettingsUi()
    {
        AutoStartCheck.IsChecked = _config.Config.AutoStart;

        var mode = _config.Config.DisplayMode;
        ModeSingle.IsChecked = string.Equals(mode, "single", StringComparison.OrdinalIgnoreCase);
        ModeKaraoke.IsChecked = string.Equals(mode, "karaoke", StringComparison.OrdinalIgnoreCase);
        ModeDouble.IsChecked = ModeSingle.IsChecked != true && ModeKaraoke.IsChecked != true;

        var theme = LyricsThemes.Get(_config.Config.Theme);
        if (!string.Equals(_config.Config.Theme, theme.Id, StringComparison.OrdinalIgnoreCase))
        {
            _config.Config.Theme = theme.Id;
            _config.Save();
            _overlay.ApplySettings();
        }

        var themeRadio = theme.Id switch
        {
            "wine" => ThemeWine,
            "caramel" => ThemeCaramel,
            "amber" => ThemeAmber,
            "olive" => ThemeOlive,
            "forest" => ThemeForest,
            "teal" => ThemeTeal,
            "navy" => ThemeNavy,
            "royal" => ThemeRoyal,
            "plum" => ThemePlum,
            _ => ThemeGraphite,
        };
        themeRadio.IsChecked = true;

        BackgroundOpacitySlider.Value = Math.Clamp(_config.Config.OverlayBackgroundOpacity, 0, 100);
        BackgroundOpacityValue.Text = $"{Math.Round(BackgroundOpacitySlider.Value):0}%";

        var installedFonts = Fonts.SystemFontFamilies
            .SelectMany(family => family.FamilyNames.Values.Append(family.Source))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var fonts = PreferredFontNames
            .Where(installedFonts.Contains)
            .ToList();

        var configuredFont = _config.Config.LyricsFontFamily;
        if (!string.IsNullOrWhiteSpace(configuredFont)
            && !fonts.Any(name => string.Equals(name, configuredFont, StringComparison.OrdinalIgnoreCase)))
        {
            fonts.Insert(0, configuredFont);
        }

        FontCombo.ItemsSource = fonts;
        FontCombo.SelectedItem = fonts.FirstOrDefault(
            name => string.Equals(name, configuredFont, StringComparison.OrdinalIgnoreCase));

        var currentPreset = StylePresets.MinBy(preset =>
            Math.Abs(preset.Size - _config.Config.LyricsFontSize) / 24.0
            + Math.Abs(preset.Weight - _config.Config.LyricsFontWeight) / 300.0);
        var styleRadio = currentPreset.Tag switch
        {
            "small" => StyleSmall,
            "large" => StyleLarge,
            "xlarge" => StyleXLarge,
            _ => StyleStandard,
        };
        styleRadio.IsChecked = true;

        if (_config.Config.LyricsFontSize != currentPreset.Size
            || _config.Config.LyricsFontWeight != currentPreset.Weight)
        {
            _config.Config.LyricsFontSize = currentPreset.Size;
            _config.Config.LyricsFontWeight = currentPreset.Weight;
            _config.Save();
            _overlay.ApplySettings();
        }

        BoxWidthSlider.Value = Math.Clamp(
            _config.Config.OverlayWidth ?? 760,
            BoxWidthSlider.Minimum,
            BoxWidthSlider.Maximum);
        BoxHeightSlider.Value = Math.Clamp(
            _config.Config.OverlayHeight ?? 170,
            BoxHeightSlider.Minimum,
            BoxHeightSlider.Maximum);
        AutoHeightCheck.IsChecked = _config.Config.OverlayAutoHeight;
        BoxHeightSlider.IsEnabled = !_config.Config.OverlayAutoHeight;
        UpdateSizeLabels();

        var textColor = NearestColor(_config.Config.LyricsTextColor, TextColorPalette);
        var highlightColor = NearestColor(_config.Config.LyricsHighlightColor, HighlightColorPalette);
        if (!string.Equals(textColor, _config.Config.LyricsTextColor, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(highlightColor, _config.Config.LyricsHighlightColor, StringComparison.OrdinalIgnoreCase))
        {
            _config.Config.LyricsTextColor = textColor;
            _config.Config.LyricsHighlightColor = highlightColor;
            _config.Save();
            _overlay.ApplySettings();
        }

        BuildSwatches(TextColorPanel, TextColorPalette, _config.Config.LyricsTextColor, OnTextColorPicked);
        BuildSwatches(HighlightColorPanel, HighlightColorPalette, _config.Config.LyricsHighlightColor, OnHighlightColorPicked);

        OffsetSlider.Value = Math.Clamp(
            _config.Config.TimeOffsetMs,
            (int)OffsetSlider.Minimum,
            (int)OffsetSlider.Maximum);
        UpdateOffsetLabel();
    }

    private void BuildSwatches(
        WrapPanel host,
        string[] palette,
        string selectedColor,
        Action<string> onPick)
    {
        host.Children.Clear();

        var colors = palette.ToList();
        if (!string.IsNullOrWhiteSpace(selectedColor)
            && !colors.Any(color => string.Equals(color, selectedColor, StringComparison.OrdinalIgnoreCase)))
        {
            colors.Insert(0, selectedColor);
        }

        var idleBorder = CreateBrush("#E2E8F0");
        Border? selectedBorder = null;

        foreach (var color in colors)
        {
            var swatch = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = CreateBrush(color),
                BorderThickness = new Thickness(2),
                BorderBrush = idleBorder,
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                ToolTip = color,
            };

            swatch.MouseLeftButtonUp += (_, _) =>
            {
                onPick(color);
                if (selectedBorder != null)
                {
                    selectedBorder.BorderBrush = idleBorder;
                }

                swatch.BorderBrush = CreateBrush("#00AEEC");
                selectedBorder = swatch;
            };

            if (string.Equals(color, selectedColor, StringComparison.OrdinalIgnoreCase))
            {
                swatch.BorderBrush = CreateBrush("#00AEEC");
                selectedBorder = swatch;
            }

            host.Children.Add(swatch);
        }
    }

    private void OnClientStateChanged(ClientSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(new Action(() => UpdateSnapshot(snapshot)));
    }

    private void OnLyricsStatusChanged(LyricsStatus status)
    {
        Dispatcher.BeginInvoke(new Action(() => UpdateLyricsStatus(status)));
    }

    private void UpdateSnapshot(ClientSnapshot snapshot)
    {
        var view = UiText.Describe(snapshot);
        StatusTitle.Text = view.Title;
        StatusDetail.Text = view.Detail;
        StatusDetail.Visibility = string.IsNullOrEmpty(view.Detail)
            ? Visibility.Collapsed
            : Visibility.Visible;
        StatusDot.Fill = CreateBrush(view.Accent);
        ActionButton.Content = view.Action;
        ActionButton.Background = CreateBrush(view.Accent);
        ActionButton.IsEnabled = view.ActionEnabled && !_actionRunning;

        var path = _client.ExePath;
        var found = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        BrowseButton.Visibility = found ? Visibility.Collapsed : Visibility.Visible;

        if (found)
        {
            PathText.Text = path;
            PathText.ToolTip = path;
            PathText.Foreground = CreateBrush("#475569");
        }
        else
        {
            PathText.Text = "未找到哔哩哔哩客户端，请点击“浏览”手动选择。";
            PathText.ToolTip = null;
            PathText.Foreground = CreateBrush("#B45309");
        }
    }

    private void UpdateLyricsStatus(LyricsStatus status)
    {
        LyricsStatusText.Text = UiText.DescribeLyricsStatus(status);
        LyricsDot.Fill = CreateBrush(status switch
        {
            LyricsStatus.Showing => "#22C55E",
            LyricsStatus.WaitingForLyrics => "#22C55E",
            LyricsStatus.Loading => "#00AEEC",
            LyricsStatus.WaitingForPlayer => "#00AEEC",
            LyricsStatus.Adjusting => "#00AEEC",
            LyricsStatus.Paused => "#F59E0B",
            LyricsStatus.ClientForeground => "#F59E0B",
            LyricsStatus.MainWindowOpen => "#F59E0B",
            LyricsStatus.SubtitleError => "#EF4444",
            _ => "#94A3B8",
        });
    }

    private static string NearestColor(string color, string[] palette)
    {
        if (palette.Any(hex => string.Equals(hex, color, StringComparison.OrdinalIgnoreCase)))
        {
            return color;
        }

        try
        {
            var target = (MediaColor)MediaColorConverter.ConvertFromString(color);
            return palette
                .OrderBy(hex =>
                {
                    var candidate = (MediaColor)MediaColorConverter.ConvertFromString(hex);
                    var dr = candidate.R - target.R;
                    var dg = candidate.G - target.G;
                    var db = candidate.B - target.B;
                    return dr * dr + dg * dg + db * db;
                })
                .First();
        }
        catch
        {
            return palette[0];
        }
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        try
        {
            var brush = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Colors.White);
        }
    }

    private static SolidColorBrush CreateAlphaBrush(string? hex, double alphaScale)
    {
        try
        {
            var color = (MediaColor)MediaColorConverter.ConvertFromString(hex ?? "#000000");
            var alpha = (byte)Math.Round(Math.Clamp(alphaScale, 0, 1) * color.A);
            var brush = new SolidColorBrush(MediaColor.FromArgb(alpha, color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Colors.Transparent);
        }
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushPendingSave()
    {
        if (_saveTimer.IsEnabled)
        {
            _saveTimer.Stop();
            _config.Save();
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        await RunPrimaryActionAsync();
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择哔哩哔哩客户端",
            Filter = "哔哩哔哩客户端 (哔哩哔哩.exe)|哔哩哔哩.exe|可执行文件 (*.exe)|*.exe",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            _client.SetExePath(dialog.FileName);
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        EndAdjustment();
        HomePanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Visible;
        SetWindowWidth(SettingsWindowWidth);
        CenterAfterLayout();
        _previewStartedAt = Environment.TickCount64;
        UpdatePreview();
        _previewTimer.Start();
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        _previewTimer.Stop();
        SettingsPanel.Visibility = Visibility.Collapsed;
        HomePanel.Visibility = Visibility.Visible;
        SetWindowWidth(HomeWindowWidth);
        CenterAfterLayout();
    }

    private void OnPreviewStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _previewStageClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    private void OnPreviewBackdropChanged(object sender, RoutedEventArgs e)
    {
        if (PreviewStage == null || PreviewDark == null)
        {
            return;
        }

        var dark = PreviewDark.IsChecked == true;
        PreviewStage.Background = CreateBrush(dark ? "#000000" : "#FFFFFF");
        PreviewStage.BorderBrush = CreateBrush(dark ? "#334155" : "#E7EBF1");
    }

    private void OnPreviewSectionSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5)
        {
            return;
        }

        UpdatePreview();
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        if (!IsVisible || SettingsPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        if (LyricsController.ParseMode(_config.Config.DisplayMode) == LyricsDisplayMode.Karaoke)
        {
            UpdatePreviewSweep();
        }
    }

    private void UpdatePreview()
    {
        var theme = LyricsThemes.Get(_config.Config.Theme);
        var backgroundOpacity = Math.Clamp(_config.Config.OverlayBackgroundOpacity, 0, 100) / 100.0;
        if (backgroundOpacity <= 0)
        {
            PreviewPanel.Background = Brushes.Transparent;
            PreviewPanel.BorderThickness = new Thickness(0);
        }
        else
        {
            PreviewPanel.Background = CreateAlphaBrush(theme.PanelColor, backgroundOpacity);
            PreviewPanel.BorderBrush = CreateAlphaBrush(theme.BorderColor, backgroundOpacity);
            PreviewPanel.BorderThickness = theme.HasPanel ? new Thickness(1) : new Thickness(0);
        }
        var textBrush = CreateBrush(_config.Config.LyricsTextColor);
        PreviewCurrentBase.Foreground = textBrush;
        PreviewNextText.Foreground = textBrush;
        PreviewCurrentHighlight.Foreground = CreateBrush(_config.Config.LyricsHighlightColor);

        var fontName = string.IsNullOrWhiteSpace(_config.Config.LyricsFontFamily)
            ? "Microsoft YaHei UI"
            : _config.Config.LyricsFontFamily;
        var fontFamily = new FontFamily(fontName);
        var fontSize = Math.Clamp(_config.Config.LyricsFontSize, 12, 120);
        var weight = FontWeight.FromOpenTypeWeight(Math.Clamp(_config.Config.LyricsFontWeight, 100, 900));

        PreviewCurrentBase.FontFamily = fontFamily;
        PreviewCurrentBase.FontSize = fontSize;
        PreviewCurrentBase.FontWeight = weight;
        PreviewCurrentHighlight.FontFamily = fontFamily;
        PreviewCurrentHighlight.FontSize = fontSize;
        PreviewCurrentHighlight.FontWeight = weight;
        PreviewNextText.FontFamily = fontFamily;
        PreviewNextText.FontSize = Math.Max(12, fontSize * 0.7);
        PreviewNextText.FontWeight = weight;

        var horizontalMargin = PreviewPanel.Margin.Left + PreviewPanel.Margin.Right;
        var verticalMargin = PreviewPanel.Margin.Top + PreviewPanel.Margin.Bottom;
        var chrome = PreviewStage.BorderThickness.Left + PreviewStage.BorderThickness.Right;
        var sectionWidth = PreviewSection.ActualWidth;
        var availableWidth = sectionWidth > 40
            ? sectionWidth - chrome - horizontalMargin
            : SettingsWindowWidth - 48 - chrome - horizontalMargin;
        var boxWidth = Math.Clamp(_config.Config.OverlayWidth ?? 760, 240, 1400);
        PreviewPanel.Width = Math.Max(80, Math.Min(boxWidth - horizontalMargin, availableWidth));

        if (SettingsPanel.Visibility == Visibility.Visible && sectionWidth > 40)
        {
            var maxBoxWidth = Math.Max(320, Math.Floor((availableWidth + horizontalMargin) / 10) * 10);
            if (Math.Abs(BoxWidthSlider.Maximum - maxBoxWidth) >= 1)
            {
                BoxWidthSlider.Maximum = maxBoxWidth;
            }
        }

        if (_config.Config.OverlayAutoHeight)
        {
            PreviewPanel.ClearValue(HeightProperty);
            if (SettingsPanel.Visibility == Visibility.Visible && sectionWidth > 40)
            {
                Dispatcher.BeginInvoke(new Action(SyncHeightSliderToOverlay), DispatcherPriority.Loaded);
            }
        }
        else
        {
            var boxHeight = Math.Clamp(_config.Config.OverlayHeight ?? 170, 60, 800);
            PreviewPanel.Height = Math.Max(40, boxHeight - verticalMargin);
        }

        var mode = LyricsController.ParseMode(_config.Config.DisplayMode);
        PreviewNextText.Visibility = mode == LyricsDisplayMode.SingleLine
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (mode == LyricsDisplayMode.Karaoke)
        {
            PreviewCurrentHighlight.Visibility = Visibility.Visible;
            UpdatePreviewSweep();
        }
        else
        {
            PreviewCurrentHighlight.Visibility = Visibility.Collapsed;
            _previewHighlightClip.Rect = new Rect(0, 0, 0, 0);
        }
    }

    private void UpdatePreviewSweep()
    {
        var elapsed = (Environment.TickCount64 - _previewStartedAt) % 3400;
        var progress = Math.Clamp(elapsed / 3000.0, 0, 1);
        var width = Math.Max(0, PreviewCurrentHighlight.ActualWidth * progress);
        var height = Math.Max(1, PreviewCurrentHighlight.ActualHeight);
        _previewHighlightClip.Rect = new Rect(0, 0, width, height);
    }

    private void SetWindowWidth(double width)
    {
        Width = Math.Min(width, MaxWidth);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings)
        {
            return;
        }

        var mode = ModeSingle.IsChecked == true
            ? "single"
            : ModeKaraoke.IsChecked == true
                ? "karaoke"
                : "double";

        if (string.Equals(_config.Config.DisplayMode, mode, StringComparison.Ordinal))
        {
            return;
        }

        _config.Config.DisplayMode = mode;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnThemeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings || sender is not RadioButton radio || radio.Tag is not string themeId)
        {
            return;
        }

        if (string.Equals(_config.Config.Theme, themeId, StringComparison.Ordinal))
        {
            return;
        }

        _config.Config.Theme = themeId;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnBackgroundOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BackgroundOpacityValue == null)
        {
            return;
        }

        var value = (int)Math.Round(e.NewValue);
        BackgroundOpacityValue.Text = $"{value}%";

        if (_suppressSettings || _config.Config.OverlayBackgroundOpacity == value)
        {
            return;
        }

        _config.Config.OverlayBackgroundOpacity = value;
        _overlay.ApplySettings();
        UpdatePreview();
        ScheduleSave();
    }

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettings || FontCombo.SelectedItem is not string family || string.IsNullOrWhiteSpace(family))
        {
            return;
        }

        if (string.Equals(_config.Config.LyricsFontFamily, family, StringComparison.Ordinal))
        {
            return;
        }

        _config.Config.LyricsFontFamily = family;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnStylePresetChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings || sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        var index = Array.FindIndex(StylePresets, preset => preset.Tag == tag);
        if (index < 0)
        {
            return;
        }

        var preset = StylePresets[index];
        if (_config.Config.LyricsFontSize == preset.Size
            && _config.Config.LyricsFontWeight == preset.Weight)
        {
            return;
        }

        _config.Config.LyricsFontSize = preset.Size;
        _config.Config.LyricsFontWeight = preset.Weight;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnTextColorPicked(string color)
    {
        if (string.Equals(_config.Config.LyricsTextColor, color, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _config.Config.LyricsTextColor = color;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnHighlightColorPicked(string color)
    {
        if (string.Equals(_config.Config.LyricsHighlightColor, color, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _config.Config.LyricsHighlightColor = color;
        _config.Save();
        _overlay.ApplySettings();
        UpdatePreview();
    }

    private void OnOffsetChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OffsetValue == null)
        {
            return;
        }

        UpdateOffsetLabel();
        if (_suppressSettings)
        {
            return;
        }

        var value = (int)Math.Round(e.NewValue);
        if (_config.Config.TimeOffsetMs == value)
        {
            return;
        }

        _config.Config.TimeOffsetMs = value;
        ScheduleSave();
    }

    private void OnOffsetReset(object sender, RoutedEventArgs e)
    {
        OffsetSlider.Value = 0;
    }

    private void UpdateOffsetLabel()
    {
        var value = (int)Math.Round(OffsetSlider.Value);
        OffsetValue.Text = value == 0
            ? "不偏移"
            : value > 0
                ? $"提前 {value / 1000.0:0.00} 秒"
                : $"延后 {-value / 1000.0:0.00} 秒";
    }

    private void OnBoxWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BoxWidthValue == null)
        {
            return;
        }

        UpdateSizeLabels();
        if (_suppressSettings)
        {
            return;
        }

        var value = Math.Round(e.NewValue);
        if ((_config.Config.OverlayWidth ?? 760) == value)
        {
            return;
        }

        _config.Config.OverlayWidth = value;
        _overlay.ApplySize();
        UpdatePreview();
        ScheduleSave();
    }

    private void OnBoxHeightChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BoxHeightValue == null)
        {
            return;
        }

        UpdateSizeLabels();
        if (_suppressSettings || AutoHeightCheck.IsChecked == true)
        {
            return;
        }

        var value = Math.Round(e.NewValue);
        if ((_config.Config.OverlayHeight ?? 170) == value)
        {
            return;
        }

        _config.Config.OverlayHeight = value;
        _overlay.ApplySize();
        UpdatePreview();
        ScheduleSave();
    }

    private void OnAutoHeightChanged(object sender, RoutedEventArgs e)
    {
        if (AutoHeightCheck == null)
        {
            return;
        }

        var auto = AutoHeightCheck.IsChecked == true;
        BoxHeightSlider.IsEnabled = !auto;

        if (_suppressSettings || _config.Config.OverlayAutoHeight == auto)
        {
            UpdateSizeLabels();
            return;
        }

        if (!auto)
        {
            SyncHeightSliderToOverlay();
            _config.Config.OverlayHeight = Math.Round(BoxHeightSlider.Value);
        }

        _config.Config.OverlayAutoHeight = auto;
        UpdateSizeLabels();
        _overlay.ApplySize();
        UpdatePreview();
        ScheduleSave();

        if (auto)
        {
            Dispatcher.BeginInvoke(new Action(SyncHeightSliderToOverlay), DispatcherPriority.Loaded);
        }
    }

    private void SyncHeightSliderToOverlay()
    {
        var rendered = _overlay.RenderedHeight;
        if (rendered <= 0 && PreviewPanel.ActualHeight > 0)
        {
            rendered = PreviewPanel.ActualHeight + 8;
        }

        if (rendered <= 0)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(rendered), BoxHeightSlider.Minimum, BoxHeightSlider.Maximum);
        if (Math.Abs(BoxHeightSlider.Value - value) < 0.5)
        {
            return;
        }

        BoxHeightSlider.Value = value;
        UpdateSizeLabels();
    }

    private void UpdateSizeLabels()
    {
        BoxWidthValue.Text = Math.Round(BoxWidthSlider.Value).ToString("0");
        BoxHeightValue.Text = AutoHeightCheck.IsChecked == true
            ? "自动"
            : Math.Round(BoxHeightSlider.Value).ToString("0");
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings)
        {
            return;
        }

        var enabled = AutoStartCheck.IsChecked == true;
        if (_config.Config.AutoStart == enabled)
        {
            return;
        }

        _config.Config.AutoStart = enabled;
        _config.Save();

        try
        {
            _startup.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, $"设置开机启动失败：{ex.Message}", "BiliLyrics", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAdjustClick(object sender, RoutedEventArgs e)
    {
        if (_adjusting)
        {
            EndAdjustment();
            return;
        }

        _adjusting = true;
        _lyrics.IsAdjusting = true;
        AdjustButton.Content = "完成调整";
        _overlay.BeginAdjustment();
    }

    private void EndAdjustment()
    {
        if (!_adjusting)
        {
            return;
        }

        _adjusting = false;
        _lyrics.IsAdjusting = false;
        AdjustButton.Content = "调整位置";
        _overlay.EndAdjustment();
    }

    private readonly record struct StylePreset(string Tag, int Size, int Weight);
}
