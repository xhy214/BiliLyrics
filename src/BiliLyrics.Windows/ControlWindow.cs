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
    private readonly TextBlock updateStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button updateNotes = new() { Content = "查看更新说明", Visibility = Visibility.Collapsed };
    private readonly Button updateInstall = new() { Content = "下载并安装", Visibility = Visibility.Collapsed };
    private ReleaseUpdate? availableUpdate;
    private readonly Preferences preferences = Preferences.Load();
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
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(21, 26, 37));
        Foreground = Brushes.WhiteSmoke;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        mode.SelectedIndex = preferences.Mode;
        offset.Value = preferences.Offset;

        var tabs = new TabControl { Margin = new Thickness(24) };
        tabs.Items.Add(new TabItem { Header = "主页", Content = CreateHome() });
        tabs.Items.Add(new TabItem { Header = "设置", Content = CreateSettings() });
        Content = tabs;

        tray = CreateTray();
        Closing += (_, args) =>
        {
            if (exiting)
                return;

            args.Cancel = true;
            StopSample();
            Hide();
        };
        _ = CheckUpdatesAsync();
        timer.Tick += (_, _) => RenderSample();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
                StopSample();
        };
        Closed += (_, _) =>
        {
            lifetime.Cancel();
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
        panel.Children.Add(new TextBlock
        {
            Text = "Bilibili 官方客户端接入待验证。当前可用内置样例查看桌面歌词效果。",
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
        panel.Children.Add(preview);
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
        mode.SelectionChanged += (_, _) => SavePreferences(panel);
        offset.ValueChanged += (_, _) =>
        {
            UpdateOffsetLabel();
            SavePreferences(panel);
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
        return panel;
    }

    private void UpdateOffsetLabel() =>
        offsetLabel.Text = $"歌词时间偏移：{offset.Value:+0;-0;0} 毫秒";

    private void SavePreferences(StackPanel panel)
    {
        const string error = "无法保存设置。当前更改仍会在本次运行期间生效。";
        bool saved = new Preferences(mode.SelectedIndex, (int)offset.Value).TrySave();
        if (!saved && !panel.Children.OfType<TextBlock>().Any(item => item.Text == error))
            panel.Children.Add(new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap });
    }

    private void RenderSample()
    {
        var position = TimeSpan.FromTicks(clock.Elapsed.Ticks % TimeSpan.FromSeconds(12).Ticks);
        var snapshot = new PlaybackSnapshot(false, PlaybackStatus.Playing, position, "sample", "sample", sample);
        var frame = playback.Update(snapshot, WindowState != WindowState.Minimized, TimeSpan.FromMilliseconds(offset.Value));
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
