using System.Diagnostics;
using System.Runtime.InteropServices;
using BiliLyrics.Core;
using Windows.Media.Control;

namespace BiliLyrics.Windows;

internal sealed record ClientPlayback(bool InForeground, PlaybackStatus? Status, TimeSpan? Position);

internal sealed class BilibiliPlaybackMonitor
{
    private GlobalSystemMediaTransportControlsSessionManager? sessions;

    public async Task<ClientPlayback?> ReadAsync()
    {
        var processes = Process.GetProcessesByName("bilibili");
        if (processes.Length == 0)
            return null;

        bool inForeground;
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint foreground);
            inForeground = processes.Any(process => process.Id == foreground);
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

        try
        {
            sessions ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = sessions.GetSessions().FirstOrDefault(candidate => IsBilibili(candidate.SourceAppUserModelId));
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

    private static bool IsBilibili(string source) =>
        source.Equals("bilibili", StringComparison.OrdinalIgnoreCase) ||
        source.StartsWith("bilibili.", StringComparison.OrdinalIgnoreCase) ||
        System.IO.Path.GetFileName(source).Equals("bilibili.exe", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
