using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliLyrics.Models;
using BiliLyrics.Presentation;
using BiliLyrics.Services;
using Wpf.Ui.Controls;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;
using WpfMessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using TextBlock = System.Windows.Controls.TextBlock;
using Button = System.Windows.Controls.Button;

namespace BiliLyrics;

public partial class MainWindow : FluentWindow
{
    private static readonly string[] TextColorPalette =
    {
        "#FFFFFF", "#F8FAFC", "#FFE7B3", "#FBD3CB",
        "#FDD1EA", "#C2E6FF", "#B6ECF7", "#1E293B",
    };

    private static readonly string[] HighlightColorPalette =
    {
        "#FB7299", "#00AEEC", "#38BDF8", "#FDE047",
        "#FFA057", "#FF6EC7", "#A78BFA", "#3DD68C",
    };

    private static readonly string[] PreferredFontNames =
    {
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "HarmonyOS Sans SC",
        "MiSans",
        "Source Han Sans SC",
        "Noto Sans SC",
        "PingFang SC",
        "DengXian",
        "SimHei",
        "KaiTi",
        "SimSun",
        "FangSong",
    };

    private static readonly StylePreset[] StylePresets =
    {
        new("small", 24, 500),
        new("standard", 34, 600),
        new("large", 44, 600),
        new("xlarge", 56, 700),
    };

    private readonly ConfigService _config;
    private readonly StartupService _startup;
    private readonly BilibiliClientService _client;
    private readonly LyricsController _lyrics;
    private readonly OverlayWindow _overlay;
    private readonly UpdateService _updater;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly RectangleGeometry _previewHighlightClip = new(new Rect(0, 0, 0, 0));
    private readonly Dictionary<string, Border> _themeCards = new(StringComparer.OrdinalIgnoreCase);

    private long _previewStartedAt;
    private string? _loadedCoverUrl;
    private UpdateInfo? _latestUpdate;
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
        OverlayWindow overlay,
        UpdateService updater)
    {
        _config = config;
        _startup = startup;
        _client = client;
        _lyrics = lyrics;
        _overlay = overlay;
        _updater = updater;

        _saveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _config.Save();
            ShowSavedToast("已自动保存");
        };

        _toastTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1400),
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            SavedToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)));
        };

        InitializeComponent();

        PreviewCurrentHighlight.Clip = _previewHighlightClip;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(60),
        };
        _uiTimer.Tick += OnUiTick;

        Loaded += OnLoaded;
        IsVisibleChanged += (_, _) => UpdateUiTimer();

        _suppressSettings = true;
        BuildThemeCards();
        LoadSettingsUi();
        _suppressSettings = false;

        _client.StateChanged += OnClientStateChanged;
        _lyrics.StatusChanged += OnLyricsStatusChanged;
        _lyrics.NowPlayingChanged += OnNowPlayingChanged;

        AboutVersionText.Text = UpdateService.CurrentVersionText;
        DataDirText.Text = AppPaths.DataDirectory;

        CheckStorageHealth();
        UpdateSnapshot(_client.Current);
        UpdateLyricsStatus(_lyrics.Status);
        UpdateNowPlayingUi(_lyrics.GetNowPlaying());
        UpdatePreviewStageBackdrop();
        UpdatePreviewAppearance();
        UpdateUiTimer();
    }

    public event EventHandler? HiddenToTray;

    public void NotifyExternalSettingsChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _suppressSettings = true;
            LoadSettingsUi();
            _suppressSettings = false;
            UpdatePreviewAppearance();
            UpdateNowPlayingUi(_lyrics.GetNowPlaying());
            UpdateHideLyricsButton();
        }));
    }

    public void ShowUpdateAvailable(UpdateInfo info)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _latestUpdate = info;
            if (string.Equals(_config.Config.SkippedUpdateVersion, info.TagName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            UpdateBannerTitle.Text = $"发现新版本 {info.TagName}";
            UpdateBanner.Visibility = Visibility.Visible;
        }));
    }

    private void CheckStorageHealth()
    {
        var health = AppPaths.CheckStorageHealth();
        if (!string.IsNullOrWhiteSpace(health.WarningMessage))
        {
            StorageWarningText.Text = health.WarningMessage;
            StorageWarningCard.Visibility = Visibility.Visible;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_centered)
        {
            return;
        }

        _centered = true;
        CenterWindow();
    }

    private void CenterWindow()
    {
        var workArea = ScreenGeometry.GetPrimaryWorkArea(this);
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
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

    public void ToggleAdjustmentFromExternal()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_adjusting)
            {
                EndAdjustment();
            }
            else
            {
                BeginAdjustment();
            }
        }));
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

        UpdateSnapshot(_client.Current);
        UpdateLyricsStatus(_lyrics.Status);
        UpdateNowPlayingUi(_lyrics.GetNowPlaying());
        UpdateHideLyricsButton();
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

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (PageHome == null)
        {
            return;
        }

        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageStyle.Visibility = NavStyle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSync.Visibility = NavSync.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = NavAbout.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavStyle.IsChecked == true)
        {
            _previewStartedAt = Environment.TickCount64;
            UpdatePreviewAppearance();
        }
        else if (NavSync.IsChecked == true)
        {
            UpdateOffsetUi();
        }
    }

    private void BuildThemeCards()
    {
        ThemeGrid.Children.Clear();
        _themeCards.Clear();

        foreach (var theme in LyricsThemes.All)
        {
            var stageBg = new Border
            {
                Height = 46,
                CornerRadius = new CornerRadius(7),
                Background = CreateBrush(theme.PreviewBackdrop),
                ClipToBounds = true,
                Padding = new Thickness(6, 4, 6, 4),
            };

            var miniPanel = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = theme.DefaultOpacity > 0
                    ? CreateAlphaBrush(theme.PanelColor, theme.DefaultOpacity / 100.0)
                    : Brushes.Transparent,
                BorderBrush = theme.HasPanel
                    ? CreateAlphaBrush(theme.BorderColor, 0.85)
                    : Brushes.Transparent,
                BorderThickness = theme.HasPanel ? new Thickness(1) : new Thickness(0),
            };

            var miniText = new OutlinedTextBlock
            {
                Text = "桌面歌词",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Fill = OverlayWindow.CreateHighlightBrush(theme.RecommendedHighlightColor, theme),
                Stroke = CreateBrush(theme.StrokeColor),
                StrokeThickness = LyricsThemes.ResolveStrokeWidth(theme.DefaultStrokeLevel, 15),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (!string.IsNullOrWhiteSpace(theme.GlowColor) && theme.GlowOpacity > 0)
            {
                miniText.Effect = new DropShadowEffect
                {
                    Color = ParseColor(theme.GlowColor, Colors.Black),
                    BlurRadius = string.Equals(theme.Id, "neon", StringComparison.OrdinalIgnoreCase) ? 8 : 4,
                    ShadowDepth = 0,
                    Opacity = theme.GlowOpacity,
                };
            }

            miniPanel.Child = miniText;
            stageBg.Child = miniPanel;

            var nameText = new TextBlock
            {
                Text = theme.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(2, 7, 0, 0),
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var subText = new TextBlock
            {
                Text = theme.Subtitle,
                FontSize = 11,
                Margin = new Thickness(2, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            subText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var stack = new StackPanel();
            stack.Children.Add(stageBg);
            stack.Children.Add(nameText);
            stack.Children.Add(subText);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1.6),
                Padding = new Thickness(8),
                Margin = new Thickness(4),
                Cursor = Cursors.Hand,
                Child = stack,
                Tag = theme.Id,
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "SurfaceBorderBrush");

            card.MouseLeftButtonUp += (_, _) => SelectTheme(theme);
            _themeCards[theme.Id] = card;
            ThemeGrid.Children.Add(card);
        }
    }

    private void SelectTheme(LyricsTheme theme)
    {
        _config.Config.Theme = theme.Id;
        _config.Config.LyricsTextColor = theme.RecommendedTextColor;
        _config.Config.LyricsHighlightColor = theme.RecommendedHighlightColor;
        _config.Config.StrokeLevel = theme.DefaultStrokeLevel;
        if (!_config.Config.BackgroundOpacityCustomized)
        {
            _config.Config.OverlayBackgroundOpacity = theme.DefaultOpacity;
        }

        _suppressSettings = true;
        HighlightSelectedThemeCard(theme.Id);
        SyncStyleControlsWithConfig();
        _suppressSettings = false;

        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void HighlightSelectedThemeCard(string themeId)
    {
        foreach (var pair in _themeCards)
        {
            var isSelected = string.Equals(pair.Key, themeId, StringComparison.OrdinalIgnoreCase);
            if (isSelected)
            {
                pair.Value.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
                pair.Value.BorderBrush = CreateBrush("#00AEEC");
            }
            else
            {
                pair.Value.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
                pair.Value.SetResourceReference(Border.BorderBrushProperty, "SurfaceBorderBrush");
            }
        }
    }

    private void LoadSettingsUi()
    {
        AutoStartSwitch.IsChecked = _config.Config.AutoStart;
        FadeOnHoverSwitch.IsChecked = _config.Config.FadeOnHover;
        ReduceMotionSwitch.IsChecked = _config.Config.ReduceMotion;
        AutoUpdateSwitch.IsChecked = _config.Config.AutoCheckUpdates;

        var appTheme = (_config.Config.AppThemeMode ?? "system").ToLowerInvariant();
        AppThemeLight.IsChecked = appTheme == "light";
        AppThemeDark.IsChecked = appTheme == "dark";
        AppThemeSystem.IsChecked = appTheme is not ("light" or "dark");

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
        HighlightSelectedThemeCard(theme.Id);

        var installedFonts = Fonts.SystemFontFamilies
            .SelectMany(family => family.FamilyNames.Values.Append(family.Source))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var fonts = PreferredFontNames.Where(installedFonts.Contains).ToList();
        var configuredFont = _config.Config.LyricsFontFamily;
        if (!string.IsNullOrWhiteSpace(configuredFont)
            && !fonts.Any(name => string.Equals(name, configuredFont, StringComparison.OrdinalIgnoreCase)))
        {
            fonts.Insert(0, configuredFont);
        }

        FontCombo.ItemsSource = fonts;
        FontCombo.SelectedItem = fonts.FirstOrDefault(
            name => string.Equals(name, configuredFont, StringComparison.OrdinalIgnoreCase))
            ?? fonts.FirstOrDefault();

        SyncStyleControlsWithConfig();

        BoxWidthSlider.Value = Math.Clamp(_config.Config.OverlayWidth ?? 760, BoxWidthSlider.Minimum, BoxWidthSlider.Maximum);
        BoxHeightSlider.Value = Math.Clamp(_config.Config.OverlayHeight ?? 170, BoxHeightSlider.Minimum, BoxHeightSlider.Maximum);
        AutoHeightSwitch.IsChecked = _config.Config.OverlayAutoHeight;
        BoxHeightRow.Visibility = _config.Config.OverlayAutoHeight ? Visibility.Collapsed : Visibility.Visible;
        UpdateSizeLabels();

        UpdateOffsetUi();
        UpdateHideLyricsButton();
    }

    private void SyncStyleControlsWithConfig()
    {
        var theme = LyricsThemes.Get(_config.Config.Theme);
        var effectiveOpacity = _config.Config.BackgroundOpacityCustomized
            ? _config.Config.OverlayBackgroundOpacity
            : theme.DefaultOpacity;
        BackgroundOpacitySlider.Value = Math.Clamp(effectiveOpacity, 0, 100);
        BackgroundOpacityValue.Text = $"{Math.Round(BackgroundOpacitySlider.Value):0}%";
        OpacityHintText.Text = theme.HasPanel
            ? $"当前主题推荐不透明度为 {theme.DefaultOpacity}%，拖动滑块可自由覆盖。"
            : "当前主题为无边框风格（0%）；调高不透明度可临时叠加底框。";

        FontSizeSlider.Value = Math.Clamp(_config.Config.LyricsFontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
        FontSizeValue.Text = $"{Math.Round(FontSizeSlider.Value):0}";

        var matchedPreset = StylePresets.FirstOrDefault(p => Math.Abs(p.Size - _config.Config.LyricsFontSize) < 1);
        StyleSmall.IsChecked = matchedPreset.Tag == "small";
        StyleStandard.IsChecked = matchedPreset.Tag == "standard";
        StyleLarge.IsChecked = matchedPreset.Tag == "large";
        StyleXLarge.IsChecked = matchedPreset.Tag == "xlarge";

        var stroke = (_config.Config.StrokeLevel ?? theme.DefaultStrokeLevel).ToLowerInvariant();
        StrokeNone.IsChecked = stroke == "none";
        StrokeThick.IsChecked = stroke == "thick";
        StrokeThin.IsChecked = stroke is not ("none" or "thick");

        BuildSwatches(TextColorPanel, TextColorPalette, _config.Config.LyricsTextColor, OnTextColorPicked);
        BuildSwatches(HighlightColorPanel, HighlightColorPalette, _config.Config.LyricsHighlightColor, OnHighlightColorPicked);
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

        Border? selectedBorder = null;
        foreach (var color in colors)
        {
            var swatch = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = CreateBrush(color),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 0, 8, 6),
                Cursor = Cursors.Hand,
                ToolTip = color,
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, "SurfaceBorderBrush");

            swatch.MouseLeftButtonUp += (_, _) =>
            {
                onPick(color);
                if (selectedBorder != null)
                {
                    selectedBorder.SetResourceReference(Border.BorderBrushProperty, "SurfaceBorderBrush");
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

    private void OnNowPlayingChanged(NowPlayingInfo info)
    {
        Dispatcher.BeginInvoke(new Action(() => UpdateNowPlayingUi(info)));
    }

    private void UpdateSnapshot(ClientSnapshot snapshot)
    {
        var view = UiText.Describe(snapshot);
        var connected = snapshot.State == ClientState.Connected;

        SidebarDot.Fill = CreateBrush(view.Accent);
        SidebarStatusText.Text = view.Title;

        ConnectCard.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        NowPlayingCard.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;

        StatusTitle.Text = view.Title;
        StatusDetail.Text = view.Detail;
        StatusDetail.Visibility = string.IsNullOrEmpty(view.Detail) ? Visibility.Collapsed : Visibility.Visible;
        StatusDot.Fill = CreateBrush(view.Accent);
        ActionButton.Content = view.Action;
        ActionButton.Background = CreateBrush(view.Accent);
        ActionButton.IsEnabled = view.ActionEnabled && !_actionRunning;

        var path = _client.ExePath;
        var found = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        MissingClientRow.Visibility = found ? Visibility.Collapsed : Visibility.Visible;

        if (found)
        {
            PathText.Text = path;
            PathText.ToolTip = path;
        }
        else
        {
            PathText.Text = "未找到哔哩哔哩客户端，请点击“浏览”手动选择。";
            PathText.ToolTip = null;
        }
    }

    private void UpdateLyricsStatus(LyricsStatus status)
    {
        LyricsStatusText.Text = UiText.DescribeLyricsStatus(status);
        var accent = status switch
        {
            LyricsStatus.Showing or LyricsStatus.WaitingForLyrics => "#22C55E",
            LyricsStatus.Loading or LyricsStatus.WaitingForPlayer or LyricsStatus.Adjusting => "#00AEEC",
            LyricsStatus.Paused or LyricsStatus.ClientForeground or LyricsStatus.HiddenManually => "#F59E0B",
            LyricsStatus.SubtitleError => "#EF4444",
            _ => "#94A3B8",
        };
        LyricsDot.Fill = CreateBrush(accent);
        UpdateHideLyricsButton();
    }

    private void UpdateNowPlayingUi(NowPlayingInfo info)
    {
        if (!info.HasVideo)
        {
            TrackInfoGrid.Visibility = Visibility.Collapsed;
            LiveSnippetBox.Visibility = Visibility.Collapsed;
            EmptyTrackState.Visibility = Visibility.Visible;
            SourceBadgeBorder.Visibility = Visibility.Collapsed;
            CalibratedBadge.Visibility = Visibility.Collapsed;
            SyncTrackLabel.Text = "未播放视频";
            UpdateOffsetUi();
            return;
        }

        TrackInfoGrid.Visibility = Visibility.Visible;
        LiveSnippetBox.Visibility = Visibility.Visible;
        EmptyTrackState.Visibility = Visibility.Collapsed;

        var displaySong = !string.IsNullOrWhiteSpace(info.SongTitle)
            ? info.SongTitle
            : (!string.IsNullOrWhiteSpace(info.RawTitle) ? info.RawTitle : "未知视频");
        SongTitleText.Text = displaySong;

        if (!string.IsNullOrWhiteSpace(info.Artist))
        {
            ArtistText.Text = info.Artist;
            ArtistText.Visibility = Visibility.Visible;
        }
        else
        {
            ArtistText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(info.RawTitle) && !string.Equals(info.RawTitle, displaySong, StringComparison.Ordinal))
        {
            RawTitleText.Text = info.RawTitle;
            RawTitleText.Visibility = Visibility.Visible;
        }
        else
        {
            RawTitleText.Visibility = Visibility.Collapsed;
        }

        var badge = UiText.DescribeSource(info.SourceKind, info.ConsensusSourceCount);
        SourceBadgeText.Text = badge.Label;
        SourceBadgeText.Foreground = CreateBrush(badge.Accent);
        SourceBadgeBorder.Background = CreateAlphaBrush(badge.Accent, 0.14);
        SourceBadgeBorder.Visibility = Visibility.Visible;

        CalibratedBadge.Visibility = info.HasCustomOffset ? Visibility.Visible : Visibility.Collapsed;

        SyncTrackLabel.Text = !string.IsNullOrWhiteSpace(info.Artist)
            ? $"{displaySong} – {info.Artist}"
            : displaySong;

        LoadCoverIfNeeded(info.CoverUrl);
        UpdateOffsetUi();
    }

    private void LoadCoverIfNeeded(string? coverUrl)
    {
        if (string.Equals(_loadedCoverUrl, coverUrl, StringComparison.Ordinal))
        {
            return;
        }

        _loadedCoverUrl = coverUrl;
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            CoverImage.Source = null;
            return;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(coverUrl, UriKind.Absolute);
            bitmap.DecodePixelWidth = 140;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            CoverImage.Source = bitmap;
        }
        catch
        {
            CoverImage.Source = null;
        }
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        var state = _lyrics.GetRenderState();
        var nowPlaying = _lyrics.GetNowPlaying();

        // 1. 主页实时歌词和进度
        if (PageHome.Visibility == Visibility.Visible && nowPlaying.HasVideo)
        {
            HomeCurrentLyric.Text = state.Current?.Text ?? (nowPlaying.Paused ? "已暂停" : "等待歌词…");
            HomeNextLyric.Text = state.Next?.Text ?? "";
            HomeNextLyric.Visibility = string.IsNullOrEmpty(HomeNextLyric.Text) ? Visibility.Collapsed : Visibility.Visible;
            HomeTimeCurrent.Text = UiText.FormatTime(nowPlaying.CurrentTime);
            HomeTimeTotal.Text = UiText.FormatTime(nowPlaying.Duration);
            HomeProgressBar.Value = nowPlaying.Duration > 0
                ? Math.Clamp(nowPlaying.CurrentTime / nowPlaying.Duration * 100.0, 0, 100)
                : 0;
        }

        // 2. 同步页实时歌词监视
        if (PageSync.Visibility == Visibility.Visible)
        {
            if (nowPlaying.HasVideo)
            {
                SyncCurrentLyric.Text = state.Current?.Text ?? "等待歌词开始…";
                SyncNextLyric.Text = state.Next?.Text ?? "";
            }
            else
            {
                SyncCurrentLyric.Text = "播放视频后这里会实时显示当前歌词";
                SyncNextLyric.Text = "";
            }
        }

        // 3. 样式页吸顶实时预览镜像
        if (PageStyle.Visibility == Visibility.Visible)
        {
            UpdateStylePreviewTick(state, nowPlaying);
        }
    }

    private void UpdateStylePreviewTick(LyricsRenderState state, NowPlayingInfo nowPlaying)
    {
        var hasLiveLyrics = nowPlaying.HasVideo && state.Current != null;
        PreviewModeBadgeText.Text = hasLiveLyrics ? "实时镜像" : "示例预览";

        var currentText = hasLiveLyrics ? state.Current!.Text : "时间再按下许多次快门";
        var nextText = hasLiveLyrics ? (state.Next?.Text ?? "") : "沉默里听见转动的秒针";

        if (PreviewCurrentBase.Text != currentText)
        {
            PreviewCurrentBase.Text = currentText;
            PreviewCurrentHighlight.Text = currentText;
        }

        if (PreviewNextText.Text != nextText)
        {
            PreviewNextText.Text = nextText;
        }

        var mode = LyricsController.ParseMode(_config.Config.DisplayMode);
        PreviewNextText.Visibility = mode == LyricsDisplayMode.SingleLine || string.IsNullOrEmpty(nextText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (mode == LyricsDisplayMode.Karaoke)
        {
            double progress;
            if (hasLiveLyrics && state.Current != null)
            {
                var dur = Math.Max(0.2, state.Current.Duration);
                progress = Math.Clamp((state.Time - state.Current.From) / Math.Min(dur, 6.0), 0, 1);
            }
            else
            {
                var elapsed = Math.Max(0, Environment.TickCount64 - _previewStartedAt);
                progress = (elapsed % 3200) / 3200.0;
            }

            PreviewCurrentHighlight.Visibility = Visibility.Visible;
            var width = Math.Max(0, PreviewCurrentHighlight.ActualWidth * progress);
            var height = Math.Max(1, PreviewCurrentHighlight.ActualHeight);
            _previewHighlightClip.Rect = new Rect(0, 0, width, height);
        }
        else
        {
            PreviewCurrentHighlight.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdatePreviewAppearance()
    {
        var theme = LyricsThemes.Get(_config.Config.Theme);
        var effectiveOpacity = _config.Config.BackgroundOpacityCustomized
            ? _config.Config.OverlayBackgroundOpacity
            : theme.DefaultOpacity;
        var opacity = Math.Clamp(effectiveOpacity, 0, 100) / 100.0;

        if (opacity <= 0)
        {
            PreviewPanel.Background = Brushes.Transparent;
            PreviewPanel.BorderThickness = new Thickness(0);
        }
        else
        {
            PreviewPanel.Background = CreateAlphaBrush(theme.PanelColor, opacity);
            PreviewPanel.BorderBrush = CreateAlphaBrush(theme.BorderColor, Math.Min(1.0, opacity + 0.15));
            PreviewPanel.BorderThickness = theme.HasPanel ? new Thickness(1) : new Thickness(0);
        }

        var fontName = string.IsNullOrWhiteSpace(_config.Config.LyricsFontFamily)
            ? "Microsoft YaHei UI"
            : _config.Config.LyricsFontFamily;
        var fontFamily = new FontFamily(fontName);
        var previewSize = Math.Clamp(_config.Config.LyricsFontSize * 0.72, 16, 36);
        var nextPreviewSize = Math.Max(12, Math.Round(previewSize * 0.76));
        var weight = FontWeight.FromOpenTypeWeight(Math.Clamp(_config.Config.LyricsFontWeight, 100, 900));

        var strokeLevel = string.IsNullOrWhiteSpace(_config.Config.StrokeLevel)
            ? theme.DefaultStrokeLevel
            : _config.Config.StrokeLevel;
        var strokeWidth = LyricsThemes.ResolveStrokeWidth(strokeLevel, previewSize);
        var nextStrokeWidth = LyricsThemes.ResolveStrokeWidth(strokeLevel, nextPreviewSize);
        var strokeBrush = strokeWidth > 0 ? CreateBrush(theme.StrokeColor) : Brushes.Transparent;

        var textBrush = CreateBrush(_config.Config.LyricsTextColor);
        var highlightBrush = OverlayWindow.CreateHighlightBrush(_config.Config.LyricsHighlightColor, theme);

        PreviewCurrentBase.FontFamily = fontFamily;
        PreviewCurrentBase.FontSize = previewSize;
        PreviewCurrentBase.FontWeight = weight;
        PreviewCurrentBase.Fill = textBrush;
        PreviewCurrentBase.Stroke = strokeBrush;
        PreviewCurrentBase.StrokeThickness = strokeWidth;

        PreviewCurrentHighlight.FontFamily = fontFamily;
        PreviewCurrentHighlight.FontSize = previewSize;
        PreviewCurrentHighlight.FontWeight = weight;
        PreviewCurrentHighlight.Fill = highlightBrush;
        PreviewCurrentHighlight.Stroke = strokeBrush;
        PreviewCurrentHighlight.StrokeThickness = strokeWidth;

        PreviewNextText.FontFamily = fontFamily;
        PreviewNextText.FontSize = nextPreviewSize;
        PreviewNextText.FontWeight = weight;
        PreviewNextText.Fill = textBrush;
        PreviewNextText.Stroke = strokeBrush;
        PreviewNextText.StrokeThickness = nextStrokeWidth;

        if (!string.IsNullOrWhiteSpace(theme.GlowColor) && theme.GlowOpacity > 0)
        {
            var glowColor = ParseColor(theme.GlowColor, Colors.Black);
            PreviewCurrentBase.Effect = new DropShadowEffect
            {
                Color = glowColor,
                BlurRadius = string.Equals(theme.Id, "neon", StringComparison.OrdinalIgnoreCase) ? 10 : 5,
                ShadowDepth = 0,
                Opacity = theme.GlowOpacity,
            };
        }
        else
        {
            PreviewCurrentBase.Effect = null;
        }
    }

    private void UpdatePreviewStageBackdrop()
    {
        if (PreviewStage == null)
        {
            return;
        }

        if (PreviewLight.IsChecked == true)
        {
            PreviewStage.Background = CreateBrush("#F8FAFC");
        }
        else if (PreviewDark.IsChecked == true)
        {
            PreviewStage.Background = CreateBrush("#0B0F19");
        }
        else
        {
            var gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
            };
            gradient.GradientStops.Add(new GradientStop(ParseColor("#1E1B4B", Colors.DarkBlue), 0));
            gradient.GradientStops.Add(new GradientStop(ParseColor("#312E81", Colors.Indigo), 0.45));
            gradient.GradientStops.Add(new GradientStop(ParseColor("#0F766E", Colors.Teal), 1));
            PreviewStage.Background = gradient;
        }
    }

    private void UpdateUiTimer()
    {
        if (IsVisible)
        {
            if (!_uiTimer.IsEnabled)
            {
                _previewStartedAt = Environment.TickCount64;
                _uiTimer.Start();
            }
        }
        else if (_uiTimer.IsEnabled)
        {
            _uiTimer.Stop();
        }
    }

    private void UpdateOffsetUi()
    {
        var activeMs = _lyrics.GetActiveOffsetMs(out var isCustom);
        OffsetValue.Text = UiText.FormatOffset(activeMs);
        var hasVideo = _lyrics.GetNowPlaying().HasVideo;
        OffsetScopeText.Text = hasVideo
            ? (isCustom ? "仅对当前视频生效（已独立记忆）" : "当前视频使用全局默认值")
            : "当前无播放视频，调整将修改全局默认值";
        ApplyOffsetGlobalButton.Visibility = hasVideo ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSizeLabels()
    {
        BoxWidthValue.Text = $"{Math.Round(BoxWidthSlider.Value):0}px";
        BoxHeightValue.Text = $"{Math.Round(BoxHeightSlider.Value):0}px";
    }

    private void UpdateHideLyricsButton()
    {
        var hidden = _lyrics.ManualHidden;
        ToggleHideText.Text = hidden ? "显示歌词" : "隐藏歌词";
        ToggleHideIcon.Symbol = hidden ? SymbolRegular.Eye24 : SymbolRegular.EyeOff24;
    }

    private void BeginAdjustment()
    {
        _adjusting = true;
        AdjustButtonText.Text = "完成调整";
        _lyrics.IsAdjusting = true;
        _overlay.BeginAdjustment();
    }

    private void EndAdjustment()
    {
        if (!_adjusting)
        {
            return;
        }

        _adjusting = false;
        AdjustButtonText.Text = "调整歌词位置";
        _lyrics.IsAdjusting = false;
        _overlay.EndAdjustment();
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

    private void ShowSavedToast(string message)
    {
        SavedToastText.Text = message;
        SavedToast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ==================== Event Handlers ====================

    private async void OnActionClick(object sender, RoutedEventArgs e) => await RunPrimaryActionAsync();

    private void OnAdjustClick(object sender, RoutedEventArgs e)
    {
        if (_adjusting) EndAdjustment();
        else BeginAdjustment();
    }

    private void OnToggleHideLyricsClick(object sender, RoutedEventArgs e)
    {
        _lyrics.ManualHidden = !_lyrics.ManualHidden;
        UpdateHideLyricsButton();
        ShowSavedToast(_lyrics.ManualHidden ? "已临时隐藏歌词" : "已恢复显示歌词");
    }

    private void OnJumpToSyncClick(object sender, RoutedEventArgs e)
    {
        NavSync.IsChecked = true;
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择哔哩哔哩客户端",
            Filter = "哔哩哔哩客户端 (*.exe)|*.exe",
            FileName = "哔哩哔哩.exe",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _client.SetExePath(dialog.FileName);
        UpdateSnapshot(_client.Current);
        ShowSavedToast("已更新客户端路径");
    }

    private void OnPreviewBackdropChanged(object sender, RoutedEventArgs e)
    {
        UpdatePreviewStageBackdrop();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings) return;
        _config.Config.DisplayMode = ModeSingle.IsChecked == true
            ? "single"
            : ModeKaraoke.IsChecked == true
                ? "karaoke"
                : "double";
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettings || FontCombo.SelectedItem is not string font || string.IsNullOrWhiteSpace(font)) return;
        _config.Config.LyricsFontFamily = font;
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnStylePresetChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings || sender is not RadioButton { Tag: string tag }) return;
        var preset = StylePresets.FirstOrDefault(p => p.Tag == tag);
        if (preset.Size <= 0) return;

        _config.Config.LyricsFontSize = preset.Size;
        _config.Config.LyricsFontWeight = preset.Weight;
        _suppressSettings = true;
        FontSizeSlider.Value = preset.Size;
        FontSizeValue.Text = $"{preset.Size:0}";
        _suppressSettings = false;

        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnFontSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FontSizeValue != null)
        {
            FontSizeValue.Text = $"{Math.Round(e.NewValue):0}";
        }
        if (_suppressSettings) return;

        var size = Math.Round(e.NewValue);
        _config.Config.LyricsFontSize = size;
        _suppressSettings = true;
        StyleSmall.IsChecked = Math.Abs(size - 24) < 1;
        StyleStandard.IsChecked = Math.Abs(size - 34) < 1;
        StyleLarge.IsChecked = Math.Abs(size - 44) < 1;
        StyleXLarge.IsChecked = Math.Abs(size - 56) < 1;
        _suppressSettings = false;

        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnStrokeLevelChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings || sender is not RadioButton { Tag: string level }) return;
        _config.Config.StrokeLevel = level;
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnTextColorPicked(string color)
    {
        _config.Config.LyricsTextColor = color;
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnHighlightColorPicked(string color)
    {
        _config.Config.LyricsHighlightColor = color;
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnBoxWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BoxWidthValue != null) UpdateSizeLabels();
        if (_suppressSettings) return;
        _config.Config.OverlayWidth = Math.Round(e.NewValue);
        _overlay.ApplySize();
        ScheduleSave();
    }

    private void OnBoxHeightChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BoxHeightValue != null) UpdateSizeLabels();
        if (_suppressSettings) return;
        _config.Config.OverlayHeight = Math.Round(e.NewValue);
        _overlay.ApplySize();
        ScheduleSave();
    }

    private void OnAutoHeightChanged(object sender, RoutedEventArgs e)
    {
        var auto = AutoHeightSwitch.IsChecked == true;
        BoxHeightRow.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
        if (_suppressSettings) return;
        _config.Config.OverlayAutoHeight = auto;
        _overlay.ApplySize();
        ScheduleSave();
    }

    private void OnBackgroundOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var value = (int)Math.Round(e.NewValue);
        if (BackgroundOpacityValue != null) BackgroundOpacityValue.Text = $"{value}%";
        if (_suppressSettings) return;
        _config.Config.OverlayBackgroundOpacity = value;
        _config.Config.BackgroundOpacityCustomized = true;
        _overlay.ApplySettings();
        UpdatePreviewAppearance();
        ScheduleSave();
    }

    private void OnOffsetNudgeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw } || !int.TryParse(raw, out var delta)) return;
        _lyrics.NudgeOffsetMs(delta);
        UpdateOffsetUi();
        ShowSavedToast(UiText.FormatOffset(_lyrics.GetActiveOffsetMs(out _)));
    }

    private void OnOffsetReset(object sender, RoutedEventArgs e)
    {
        _lyrics.ResetCurrentOffset();
        UpdateOffsetUi();
        ShowSavedToast("已重置时间偏移");
    }

    private void OnApplyOffsetGlobalClick(object sender, RoutedEventArgs e)
    {
        var active = _lyrics.GetActiveOffsetMs(out _);
        _lyrics.SetGlobalOffsetMs(active);
        UpdateOffsetUi();
        ShowSavedToast("已设为全局默认偏移");
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings) return;
        var enabled = AutoStartSwitch.IsChecked == true;
        try
        {
            _startup.SetEnabled(enabled);
            _config.Config.AutoStart = enabled;
            ScheduleSave();
        }
        catch (Exception ex)
        {
            _suppressSettings = true;
            AutoStartSwitch.IsChecked = !enabled;
            _suppressSettings = false;
            WpfMessageBox.Show(this, $"无法修改开机自启：{ex.Message}", "BiliLyrics", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAppThemeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings || sender is not RadioButton { Tag: string mode }) return;
        _config.Config.AppThemeMode = mode;
        ThemeManager.SetMode(mode);
        ScheduleSave();
    }

    private void OnFadeOnHoverChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings) return;
        _config.Config.FadeOnHover = FadeOnHoverSwitch.IsChecked == true;
        _overlay.ApplySettings();
        ScheduleSave();
    }

    private void OnReduceMotionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings) return;
        _config.Config.ReduceMotion = ReduceMotionSwitch.IsChecked == true;
        ScheduleSave();
    }

    private void OnAutoUpdateChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettings) return;
        _config.Config.AutoCheckUpdates = AutoUpdateSwitch.IsChecked == true;
        ScheduleSave();
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "检查中…";
        try
        {
            var info = await _updater.CheckForUpdateAsync();
            if (info == null)
            {
                ShowSavedToast($"当前已是最新版本 {UpdateService.CurrentVersionText}");
            }
            else
            {
                _latestUpdate = info;
                _config.Config.SkippedUpdateVersion = null;
                UpdateBannerTitle.Text = $"发现新版本 {info.TagName}";
                UpdateBanner.Visibility = Visibility.Visible;
                NavHome.IsChecked = true;
            }
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
            CheckUpdateButton.Content = "检查更新";
        }
    }

    private void OnOpenUpdateUrlClick(object sender, RoutedEventArgs e)
    {
        var url = _latestUpdate?.HtmlUrl ?? "https://github.com/xhy214/BiliLyrics/releases/latest";
        OpenExternalUrl(url);
    }

    private void OnDismissUpdateClick(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
        if (_latestUpdate != null)
        {
            _config.Config.SkippedUpdateVersion = _latestUpdate.TagName;
            _config.Save();
        }
    }

    private void OnOpenDataDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.DataDirectory) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl("https://github.com/xhy214/BiliLyrics");
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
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

    private static SolidColorBrush CreateBrush(string? hex)
    {
        var brush = new SolidColorBrush(ParseColor(hex, Colors.White));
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

    private readonly record struct StylePreset(string Tag, double Size, int Weight);
}
