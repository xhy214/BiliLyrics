using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BiliLyrics.Core;
using Forms = System.Windows.Forms;

namespace BiliLyrics.Windows;

internal sealed class ControlWindow : Window
{
    private readonly Forms.NotifyIcon tray;
    private bool exiting;
    private readonly CancellationTokenSource lifetime = new();
    private readonly BilibiliPlaybackMonitor bilibili = new();
    private readonly BilibiliSubtitleReader subtitles = new();
    private readonly Button connect = new() { Content = "启动 B 站并连接字幕", Padding = new Thickness(12, 6, 12, 6) };
    private readonly TextBlock connectionHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly DispatcherTimer clientTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBlock clientStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock updateStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button updateNotes = new() { Content = "查看更新说明", Visibility = Visibility.Collapsed };
    private readonly Button updateInstall = new() { Content = "下载并安装", Visibility = Visibility.Collapsed };
    private ReleaseUpdate? availableUpdate;
    private Preferences preferences = Preferences.Load();
    private bool adjusting;
    private readonly Button adjust = new() { Content = "调整歌词位置", Padding = new Thickness(12, 6, 12, 6) };
    private readonly TextBlock settingsError = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox mode = new() { ItemsSource = new[] { "单行", "双行", "卡拉 OK" }, SelectedIndex = 1 };
    private readonly Slider offset = new() { Minimum = -2000, Maximum = 2000, TickFrequency = 10, IsSnapToTickEnabled = true };
    private readonly TextBlock offsetLabel = new();
    private readonly LyricOverlay overlay = new();
    private readonly OverlayPlayback playback = new();
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly LyricTimeline sample = new([
        new("让音乐留在后台", TimeSpan.Zero, TimeSpan.FromSeconds(4)),
        new("让歌词跟上旋律", TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)),
        new("下一句已经准备好", TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(12))
    ]);

    public ControlWindow()
    {
        Title = "BiliLyrics";
        Width = 520;
        MinWidth = 410;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(21, 26, 37));
        Foreground = Brushes.WhiteSmoke;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        overlay.ApplyBounds(preferences.Bounds);
        overlay.ApplyStyle(preferences);
        mode.SelectedIndex = preferences.Mode;
        offset.Value = preferences.Offset;

        var tabs = new TabControl { Margin = new Thickness(24) };
        tabs.Items.Add(new TabItem { Header = "主页", Content = CreateHome() });
        tabs.Items.Add(new TabItem
        {
            Header = "设置",
            Content = new ScrollViewer
            {
                Content = CreateSettings(),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 160)
            }
        });
        Content = tabs;

        tray = CreateTray();
        Closing += (_, args) =>
        {
            if (exiting)
                return;

            args.Cancel = true;
            FinishAdjustment();
            StopSample();
            Hide();
        };
        clientTimer.Tick += async (_, _) => await RefreshClientStatusAsync();
        Dispatcher.BeginInvoke(() =>
        {
            _ = CheckUpdatesAsync();
            _ = RefreshClientStatusAsync();
        });
        timer.Tick += (_, _) => RenderSample();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                FinishAdjustment();
            else
                StopSample();
        };
        Closed += (_, _) =>
        {
            FinishAdjustment();
            clientTimer.Stop();
            lifetime.Cancel();
            subtitles.Dispose();
            StopSample();
            overlay.Close();
            tray.Dispose();
            tray.ContextMenuStrip?.Dispose();
            Application.Current.Shutdown();
        };
    }

    private Forms.NotifyIcon CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 BiliLyrics", null, (_, _) => ShowControls());
        menu.Items.Add("退出", null, (_, _) =>
        {
            exiting = true;
            Close();
        });
        var icon = new Forms.NotifyIcon
        {
            Text = "BiliLyrics",
            Icon = System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => ShowControls();
        return icon;
    }

    internal void ShowControls()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private StackPanel CreateHome()
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "BiliLyrics", FontSize = 26, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(clientStatus);
        panel.Children.Add(new TextBlock
        {
            Text = "通过本机连接读取客户端提供的原生字幕。字幕会在 B 站后台播放且此窗口关闭时显示。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 20)
        });

        var preview = new Button
        {
            Content = "播放样例",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(16, 6, 16, 6)
        };
        preview.Click += (_, _) =>
        {
            WindowState = WindowState.Minimized;
            clock.Restart();
            RenderSample();
            timer.Start();
        };
        var controls = new WrapPanel();
        connect.Margin = new Thickness(0, 0, 8, 0);
        connect.Click += async (_, _) => await ConnectSubtitlesAsync();
        controls.Children.Add(connect);
        preview.Margin = new Thickness(0, 0, 8, 0);
        controls.Children.Add(preview);
        adjust.Click += (_, _) =>
        {
            if (adjusting)
            {
                FinishAdjustment();
                return;
            }

            StopSample();
            adjusting = true;
            adjust.Content = "完成调整";
            overlay.SetAdjusting(true);
        };
        controls.Children.Add(adjust);
        panel.Children.Add(controls);
        panel.Children.Add(connectionHint);
        panel.Children.Add(new TextBlock
        {
            Text = "从任务栏恢复窗口即可结束演示。",
            Margin = new Thickness(0, 10, 0, 0)
        });
        updateStatus.Margin = new Thickness(0, 14, 0, 0);
        var updateActions = new WrapPanel();
        updateActions.Children.Add(updateNotes);
        updateActions.Children.Add(updateInstall);
        updateNotes.Click += (_, _) => OpenUpdateNotes();
        updateInstall.Click += async (_, _) => await InstallUpdateAsync();
        panel.Children.Add(updateStatus);
        panel.Children.Add(updateActions);
        return panel;
    }

    private async Task ConnectSubtitlesAsync()
    {
        connect.IsEnabled = false;
        try
        {
            if (await bilibili.ReadAsync() is not null)
            {
                connectionHint.Text = "请先退出正在运行的 B 站客户端（包括系统托盘中的实例），再点击连接。";
                return;
            }

            string? executable = BilibiliPlaybackMonitor.RegisteredExecutable();
            if (executable is null || !subtitles.Start(executable))
            {
                connectionHint.Text = "无法启动已安装的 B 站客户端。";
                return;
            }

            connectionHint.Text = "已请求启动 B 站并建立本机字幕连接。";
            clientTimer.Interval = TimeSpan.FromMilliseconds(160);
        }
        finally
        {
            connect.IsEnabled = true;
        }
    }

    private async Task RefreshClientStatusAsync()
    {
        clientTimer.Stop();
        try
        {
            var state = await bilibili.ReadAsync();
            var snapshot = state is null || !subtitles.Enabled ? null :
                await subtitles.ReadAsync(state.InForeground, lifetime.Token);
            if (lifetime.IsCancellationRequested)
                return;

            if (!clock.IsRunning && !adjusting)
                RenderLyrics(snapshot, IsVisible && WindowState != WindowState.Minimized);

            clientStatus.Text = (state, snapshot) switch
            {
                (null, _) => "正在等待 B 站客户端启动。",
                (_, { Timeline.HasCues: true, ClientInForeground: true }) => "字幕已连接。把 B 站切到后台即可显示歌词。",
                (_, { Timeline.HasCues: true, Status: PlaybackStatus.Playing }) => "已读取当前视频的字幕。",
                (_, { Status: PlaybackStatus.Paused }) => "B 站播放已暂停。",
                (_, { Timeline.HasCues: false } or { Timeline: null }) => "当前视频没有可读取的官方字幕。",
                ({ Status: PlaybackStatus.Playing }, null) when subtitles.Enabled => "检测到播放，暂时无法读取当前视频字幕。",
                (_, null) when subtitles.Enabled => "正在等待 B 站播放或字幕连接。",
                _ => "已检测到 B 站。通过本窗口启动 B 站以连接字幕。"
            };
        }
        finally
        {
            if (!lifetime.IsCancellationRequested)
                clientTimer.Start();
        }
    }

    private async Task CheckUpdatesAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            availableUpdate = await ReleaseUpdates.CheckAsync(timeout.Token);
            if (availableUpdate is null)
                return;

            updateStatus.Text = $"发现新版本 {availableUpdate.Version}";
            updateNotes.Visibility = Visibility.Visible;
            updateInstall.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
                                      InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested)
                updateStatus.Text = "暂时无法检查更新。";
        }
    }

    private void OpenUpdateNotes()
    {
        if (availableUpdate is null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(availableUpdate.Notes.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            updateStatus.Text = "无法打开更新说明。";
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (availableUpdate is null ||
            MessageBox.Show(this, $"下载并启动 {availableUpdate.Version} 的安装程序？", "更新 BiliLyrics",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;

        updateInstall.IsEnabled = false;
        updateStatus.Text = "正在下载并校验安装包…";
        try
        {
            await ReleaseUpdates.DownloadAndLaunchAsync(availableUpdate, lifetime.Token);
            exiting = true;
            Close();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or
                                      Win32Exception or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested)
                updateStatus.Text = error is InvalidDataException ? "更新包校验失败。" : "下载或启动安装包失败。";
        }
        finally
        {
            updateInstall.IsEnabled = true;
        }
    }

    private StackPanel CreateSettings()
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "歌词显示模式", Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(mode);
        offsetLabel.Margin = new Thickness(0, 16, 0, 6);
        UpdateOffsetLabel();
        mode.SelectionChanged += (_, _) => SavePreferences(preferences with { Mode = mode.SelectedIndex });
        offset.ValueChanged += (_, _) =>
        {
            UpdateOffsetLabel();
            SavePreferences(preferences with { Offset = (int)offset.Value });
        };
        panel.Children.Add(offsetLabel);
        panel.Children.Add(offset);
        var startupStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var startup = new CheckBox
        {
            Content = "登录 Windows 后启动 BiliLyrics",
            IsChecked = StartupRegistration.IsEnabled(),
            Margin = new Thickness(0, 16, 0, 4)
        };
        startup.Click += (_, _) =>
        {
            bool saved = StartupRegistration.TrySetEnabled(startup.IsChecked == true);
            if (!saved)
                startup.IsChecked = StartupRegistration.IsEnabled();
            startupStatus.Text = saved ? "" : "无法修改自启动设置。";
        };
        var reset = new Button { Content = "重置偏移", HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += (_, _) => offset.Value = 0;
        panel.Children.Add(reset);
        panel.Children.Add(startup);
        panel.Children.Add(startupStatus);
        panel.Children.Add(settingsError);
        AddAppearanceSettings(panel);
        return panel;
    }

    private void UpdateOffsetLabel() =>
        offsetLabel.Text = $"歌词时间偏移：{offset.Value:+0;-0;0} 毫秒";

    private void AddAppearanceSettings(StackPanel panel)
    {
        var themes = new ComboBox
        {
            ItemsSource = new[] { "透明", "深夜", "暮紫" },
            SelectedIndex = preferences.Theme
        };
        themes.SelectionChanged += (_, _) => SavePreferences(preferences with { Theme = themes.SelectedIndex });

        var fontNames = Fonts.SystemFontFamilies.Select(font => font.Source)
            .Append(preferences.Font).Distinct().Order().ToArray();
        var fonts = new ComboBox { ItemsSource = fontNames, SelectedItem = preferences.Font };
        fonts.SelectionChanged += (_, _) => SavePreferences(preferences with { Font = (string)fonts.SelectedItem });

        var weights = new ComboBox
        {
            ItemsSource = new[] { "常规", "半粗", "粗体" },
            SelectedIndex = preferences.Weight
        };
        weights.SelectionChanged += (_, _) => SavePreferences(preferences with { Weight = weights.SelectedIndex });

        var size = new Slider { Minimum = 14, Maximum = 72, TickFrequency = 1, IsSnapToTickEnabled = true, Value = preferences.FontSize };
        var sizeLabel = new TextBlock { Text = $"字号：{preferences.FontSize}" };
        size.ValueChanged += (_, _) =>
        {
            sizeLabel.Text = $"字号：{(int)size.Value}";
            SavePreferences(preferences with { FontSize = (int)size.Value });
        };

        AddSetting(panel, "悬浮窗主题", themes);
        AddSetting(panel, "字体", fonts);
        AddSetting(panel, "粗细", weights);
        panel.Children.Add(sizeLabel);
        panel.Children.Add(size);
        panel.Children.Add(CreateColorButton("普通歌词颜色", false));
        panel.Children.Add(CreateColorButton("卡拉 OK 高亮颜色", true));
    }

    private Button CreateColorButton(string label, bool isHighlight)
    {
        var button = new Button { Margin = new Thickness(0, 8, 0, 0) };
        string Value() => isHighlight ? preferences.Highlight : preferences.Foreground;
        void UpdateLabel() => button.Content = $"{label}  {Value()}";

        UpdateLabel();
        button.Click += (_, _) =>
        {
            using var picker = new Forms.ColorDialog
            {
                FullOpen = true,
                Color = System.Drawing.ColorTranslator.FromHtml(Value())
            };
            var owner = new System.Windows.Interop.WindowInteropHelper(this);
            if (picker.ShowDialog(new DialogOwner(owner.Handle)) != Forms.DialogResult.OK)
                return;

            var color = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
            SavePreferences(isHighlight ? preferences with { Highlight = color } : preferences with { Foreground = color });
            UpdateLabel();
        };
        return button;
    }

    private static void AddSetting(Panel panel, string name, Control control)
    {
        panel.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 8, 0, 4) });
        panel.Children.Add(control);
    }

    private void FinishAdjustment()
    {
        if (!adjusting)
            return;

        adjusting = false;
        adjust.Content = "调整歌词位置";
        overlay.ApplyBounds(overlay.Bounds);
        overlay.SetAdjusting(false);
        SavePreferences(preferences with { Bounds = overlay.Bounds });
    }

    private void SavePreferences(Preferences updated)
    {
        preferences = updated;
        overlay.ApplyStyle(preferences);
        settingsError.Text = preferences.TrySave() ? "" : "无法保存设置。当前更改仍会在本次运行期间生效。";
    }

    private sealed record DialogOwner(nint Handle) : Forms.IWin32Window;

    private void RenderSample()
    {
        var position = TimeSpan.FromTicks(clock.Elapsed.Ticks % TimeSpan.FromSeconds(12).Ticks);
        var snapshot = new PlaybackSnapshot(false, PlaybackStatus.Playing, position, "sample", "sample", sample);
        RenderLyrics(snapshot, WindowState != WindowState.Minimized);
    }

    private void RenderLyrics(PlaybackSnapshot? snapshot, bool controlsVisible)
    {
        var frame = playback.Update(snapshot, controlsVisible, TimeSpan.FromMilliseconds(offset.Value));
        if (frame is null)
        {
            overlay.Hide();
            return;
        }

        overlay.Render(frame, mode.SelectedIndex);
        if (!overlay.IsVisible)
            overlay.Show();
    }

    private void StopSample()
    {
        timer.Stop();
        clock.Reset();
        overlay.Hide();
        playback.Update(null, true, TimeSpan.Zero);
    }
}
