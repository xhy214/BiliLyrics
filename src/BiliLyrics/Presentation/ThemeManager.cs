using System.Windows;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BiliLyrics.Presentation;

public static class ThemeManager
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string LightTokensSource = "Themes/LightTokens.xaml";
    private const string DarkTokensSource = "Themes/DarkTokens.xaml";

    private static string _currentMode = "system";
    private static bool _isDark;
    private static bool _listening;

    public static bool IsDark => _isDark;

    public static event Action<bool>? ThemeChanged;

    public static void Initialize(string? mode)
    {
        _currentMode = NormalizeMode(mode);
        ApplyInternal();

        if (!_listening)
        {
            _listening = true;
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        }
    }

    public static void SetMode(string? mode)
    {
        _currentMode = NormalizeMode(mode);
        ApplyInternal();
    }

    public static void Shutdown()
    {
        if (_listening)
        {
            _listening = false;
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        }
    }

    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            var value = key?.GetValue("AppsUseLightTheme");
            if (value is int intValue)
            {
                return intValue == 0;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string NormalizeMode(string? mode)
    {
        return (mode ?? "system").ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system",
        };
    }

    private static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!string.Equals(_currentMode, "system", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(ApplyInternal));
    }

    private static void ApplyInternal()
    {
        var dark = _currentMode switch
        {
            "dark" => true,
            "light" => false,
            _ => IsSystemDark(),
        };

        _isDark = dark;

        try
        {
            var appTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            ApplicationThemeManager.Apply(appTheme, WindowBackdropType.Mica, updateAccent: false);
            ApplicationAccentColorManager.Apply(
                System.Windows.Media.Color.FromRgb(0x00, 0xAE, 0xEC),
                appTheme);
        }
        catch
        {
            // 非 Win11 或初始化早期静默降级
        }

        SwapTokenDictionary(dark);
        ThemeChanged?.Invoke(dark);
    }

    private static void SwapTokenDictionary(bool dark)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        var targetUri = new Uri(dark ? DarkTokensSource : LightTokensSource, UriKind.Relative);

        for (var i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString;
            if (src != null
                && (src.EndsWith(LightTokensSource, StringComparison.OrdinalIgnoreCase)
                    || src.EndsWith(DarkTokensSource, StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Add(new ResourceDictionary { Source = targetUri });
    }
}
