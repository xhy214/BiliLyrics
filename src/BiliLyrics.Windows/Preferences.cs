using System.IO;
using System.Text.Json;

namespace BiliLyrics.Windows;

internal sealed record Preferences(int Mode = 1, int Offset = 0)
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BiliLyrics", "settings.json");

    public static Preferences Load()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath));
            if (saved is { Mode: >= 0 and <= 2, Offset: >= -2000 and <= 2000 })
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Defaults are usable when settings are missing, unreadable, or malformed.
        }

        return new();
    }

    public bool TrySave()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
