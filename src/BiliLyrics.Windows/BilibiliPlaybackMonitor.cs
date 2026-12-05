using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BiliLyrics.Core;
using Microsoft.Win32;
using Windows.Media.Control;

namespace BiliLyrics.Windows;

internal sealed record ClientPlayback(bool InForeground, PlaybackStatus? Status, TimeSpan? Position);

internal sealed class BilibiliPlaybackMonitor
{
    private GlobalSystemMediaTransportControlsSessionManager? sessions;

    public async Task<ClientPlayback?> ReadAsync()
    {
        string? registered = RegisteredExecutable();
        var (found, inForeground) = DetectWindows(registered);
        if (!found)
            return null;

        try
        {
            sessions ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = sessions.GetSessions().FirstOrDefault(candidate => IsBilibili(candidate.SourceAppUserModelId, registered));
            if (session is null)
                return new(inForeground, null, null);

            PlaybackStatus? status = session.GetPlaybackInfo().PlaybackStatus switch
            {
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlaybackStatus.Playing,
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlaybackStatus.Paused,
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped or
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => PlaybackStatus.Stopped,
                _ => null
            };
            return new(inForeground, status, session.GetTimelineProperties().Position);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            sessions = null;
            return new(inForeground, null, null);
        }
    }

    internal static (bool Found, bool InForeground) DetectWindows() => DetectWindows(RegisteredExecutable());

    private static (bool Found, bool InForeground) DetectWindows(string? registered)
    {
        string[] names = registered is null ? ["bilibili", "哔哩哔哩"] :
            [Path.GetFileNameWithoutExtension(registered), "bilibili", "哔哩哔哩"];
        GetWindowThreadProcessId(GetForegroundWindow(), out uint foreground);
        bool found = false;
        bool inForeground = false;
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (!IsClientProcess(process, registered))
                        continue;

                    found = true;
                    inForeground |= process.Id == foreground;
                }
            }
        }
        return (found, inForeground);
    }

    internal static string? RegisteredExecutable()
    {
        using var key = Registry.ClassesRoot.OpenSubKey(@"bilipc\shell\open\command");
        if (key?.GetValue(null) is not string command)
            return null;

        command = Environment.ExpandEnvironmentVariables(command.Trim());
        int end = command.StartsWith('"') ? command.IndexOf('"', 1) :
            command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + 4;
        var path = end > 4 ? command[..end].Trim('"') : "";
        return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    private static bool IsClientProcess(Process process, string? installedExecutable)
    {
        if (installedExecutable is null)
            return !process.HasExited;

        try
        {
            string? running = process.MainModule?.FileName;
            return string.Equals(running, installedExecutable, StringComparison.OrdinalIgnoreCase) ||
                (running is not null &&
                 string.Equals(Path.GetDirectoryName(running), Path.GetDirectoryName(installedExecutable), StringComparison.OrdinalIgnoreCase) &&
                 (process.ProcessName.Equals("bilibili", StringComparison.OrdinalIgnoreCase) || process.ProcessName == "哔哩哔哩"));
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsBilibili(string source, string? registered) =>
        source.Equals("bilibili", StringComparison.OrdinalIgnoreCase) ||
        source.StartsWith("bilibili.", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("哔哩哔哩", StringComparison.Ordinal) ||
        Path.GetFileName(source).Equals("bilibili.exe", StringComparison.OrdinalIgnoreCase) ||
        (registered is not null && source.Equals(registered, StringComparison.OrdinalIgnoreCase));

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
