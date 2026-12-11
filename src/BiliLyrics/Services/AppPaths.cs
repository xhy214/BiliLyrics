using System.IO;

namespace BiliLyrics.Services;

public sealed record StorageHealth(bool IsInTempDirectory, bool IsWritable, string? WarningMessage);

public static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "data");

    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");

    public static string LyricsDirectory => Path.Combine(DataDirectory, "lyrics");

    public static string TempDirectory => Path.Combine(DataDirectory, "temp");

    public static string CalibrationLogPath => Path.Combine(DataDirectory, "calibration-debug.log");

    public static StorageHealth CheckStorageHealth()
    {
        var baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var inTemp = baseDir.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains(@"\Rar$", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains(@"\7zO", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);

        if (inTemp)
        {
            return new StorageHealth(
                true,
                true,
                "检测到程序运行在临时目录（可能直接从压缩包双击打开），请先解压到固定文件夹（如 D:\\BiliLyrics）再运行，否则设置和歌词缓存无法持久保存。");
        }

        try
        {
            Directory.CreateDirectory(DataDirectory);
            var probe = Path.Combine(DataDirectory, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new StorageHealth(false, true, null);
        }
        catch
        {
            return new StorageHealth(
                false,
                false,
                "当前程序目录无法写入数据，设置和歌词缓存将无法保存。请将软件移动到非受保护目录（如 D:\\BiliLyrics）。");
        }
    }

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
