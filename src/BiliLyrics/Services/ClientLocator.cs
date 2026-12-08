using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace BiliLyrics.Services;

public static class ClientLocator
{
    private static readonly string[] KnownProcessNames = ["哔哩哔哩", "bilibili"];

    public static string? FindRunningClientPath()
    {
        foreach (var name in KnownProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var process in processes)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        return path;
                    }
                }
                catch
                {
                    // 部分系统进程无法读取模块路径
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return null;
    }

    public static string? FindInstalledClientPath()
    {
        return FindFromUninstallRegistry() ?? FindInCommonLocations();
    }

    private static string? FindFromUninstallRegistry()
    {
        RegistryKey[] roots = [Registry.CurrentUser, Registry.LocalMachine];
        string[] uninstallPaths =
        [
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
            @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        ];

        foreach (var root in roots)
        {
            foreach (var uninstallPath in uninstallPaths)
            {
                try
                {
                    using var uninstall = root.OpenSubKey(uninstallPath);
                    if (uninstall == null) continue;

                    foreach (var subKeyName in uninstall.GetSubKeyNames())
                    {
                        try
                        {
                            using var app = uninstall.OpenSubKey(subKeyName);
                            if (app == null) continue;

                            var displayName = app.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(displayName) || !IsBilibiliClient(displayName))
                            {
                                continue;
                            }

                            var path = ResolveExecutableFromEntry(app);
                            if (path != null)
                            {
                                return path;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private static bool IsBilibiliClient(string displayName)
    {
        if (displayName.Contains("直播", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return displayName.Contains("哔哩哔哩", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("bilibili", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveExecutableFromEntry(RegistryKey app)
    {
        foreach (var valueName in new[] { "DisplayIcon", "InstallLocation" })
        {
            var raw = app.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var path = raw.Trim();
            var comma = path.LastIndexOf(',');
            if (comma > 2 && int.TryParse(path[(comma + 1)..].Trim(), out _))
            {
                path = path[..comma];
            }

            path = path.Trim().Trim('"');
            if (path.Length == 0) continue;

            if (File.Exists(path))
            {
                return path;
            }

            if (!Directory.Exists(path)) continue;

            foreach (var fileName in new[] { "哔哩哔哩.exe", "bilibili.exe" })
            {
                var candidate = Path.Combine(path, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string? FindInCommonLocations()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates =
        [
            Path.Combine(programFiles, "bilibili", "哔哩哔哩.exe"),
            Path.Combine(programFilesX86, "bilibili", "哔哩哔哩.exe"),
            Path.Combine(localAppData, "Programs", "bilibili", "哔哩哔哩.exe"),
            Path.Combine(localAppData, "bilibili", "哔哩哔哩.exe"),
            @"D:\Program Files\bilibili\哔哩哔哩.exe",
            @"D:\Program Files (x86)\bilibili\哔哩哔哩.exe",
        ];

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }
}
