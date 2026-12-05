using System.IO;
using System.Text.Json;

namespace BiliLyrics.Windows;

internal sealed record Preferences(
    int Mode = 1,
    int Offset = 0,
    int Theme = 0,
    string Font = "Microsoft YaHei UI",
    int FontSize = 38,
    int Weight = 1,
    string Foreground = "#FFFFFF",
    string Highlight = "#72DEFF",
    OverlayBounds? Bounds = null)
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BiliLyrics", "settings.json");

    public static Preferences Load()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath));
            if (saved is
                {
                    Mode: >= 0 and <= 2, Offset: >= -2000 and <= 2000, Theme: >= 0 and <= 2,
                    Font: { Length: > 0 }, FontSize: >= 14 and <= 72, Weight: >= 0 and <= 2
                } && IsColor(saved.Foreground) && IsColor(saved.Highlight))
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Defaults are usable when settings are missing, unreadable, or malformed.
        }

        return new();
    }

    private static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    public bool TrySave()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string temporary = SettingsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal sealed record OverlayBounds(double Left, double Top, double Width, double Height);
