using System.IO;

namespace BiliLyrics.Services;

public static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "data");

    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");

    public static string LyricsDirectory => Path.Combine(DataDirectory, "lyrics");

    public static string CalibrationLogPath => Path.Combine(DataDirectory, "calibration-debug.log");

    public static void MigrateLegacyData()
    {
        try
        {
            var legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BiliLyrics");

            if (!Directory.Exists(legacy)
                || string.Equals(
                    Path.GetFullPath(legacy),
                    Path.GetFullPath(DataDirectory),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(DataDirectory);

            var legacyConfig = Path.Combine(legacy, "config.json");
            if (File.Exists(legacyConfig) && !File.Exists(ConfigPath))
            {
                File.Copy(legacyConfig, ConfigPath);
            }

            var legacyLyrics = Path.Combine(legacy, "lyrics");
            if (Directory.Exists(legacyLyrics) && !Directory.Exists(LyricsDirectory))
            {
                CopyDirectory(legacyLyrics, LyricsDirectory);
            }

            var legacyLog = Path.Combine(legacy, "calibration-debug.log");
            if (File.Exists(legacyLog) && !File.Exists(CalibrationLogPath))
            {
                File.Copy(legacyLog, CalibrationLogPath);
            }
        }
        catch
        {
            // 迁移失败时使用全新的数据目录
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
