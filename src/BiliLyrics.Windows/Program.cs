using BiliLyrics.Core;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows;

namespace BiliLyrics.Windows;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--probe-bilibili", var report])
        {
            var playback = new BilibiliPlaybackMonitor().ReadAsync().GetAwaiter().GetResult();
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            File.WriteAllText(report, JsonSerializer.Serialize(new { ClientDetected = playback is not null, Playback = playback }, options));
            return;
        }

        if (args is [var probe, var portText, var subtitleReport] &&
            probe is "--probe-bilibili-subtitles" or "--probe-bilibili-network" &&
            int.TryParse(portText, out int port) && port is >= 1024 and <= 65535)
        {
            using var reader = new BilibiliSubtitleReader(port);
            int attempts = probe == "--probe-bilibili-network" ? 60 : 1;
            PlaybackSnapshot? state = null;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                state = reader.ReadAsync(false, CancellationToken.None).GetAwaiter().GetResult();
                if (state?.Timeline?.HasCues == true || attempts == 1)
                    break;
                Thread.Sleep(150);
            }

            var result = new { PlayerObserved = state is not null, TimedSubtitlesObserved = state?.Timeline?.HasCues == true };
            File.WriteAllText(subtitleReport, JsonSerializer.Serialize(result));
            return;
        }

        bool autostart = args.Contains("--autostart", StringComparer.Ordinal);
        using var showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BiliLyrics.ShowWindow");
        using var instance = new Mutex(initiallyOwned: true, @"Local\BiliLyrics.Instance", out bool firstInstance);
        if (!firstInstance)
        {
            if (!autostart)
                showWindow.Set();
            return;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var controls = new ControlWindow();
        app.MainWindow = controls;
        if (!autostart)
            controls.Show();

        var listener = ThreadPool.RegisterWaitForSingleObject(showWindow,
            (_, _) => app.Dispatcher.BeginInvoke(controls.ShowControls), null, Timeout.Infinite, executeOnlyOnce: false);
        try
        {
            app.Run();
        }
        finally
        {
            listener.Unregister(null);
            instance.ReleaseMutex();
        }
    }
}
