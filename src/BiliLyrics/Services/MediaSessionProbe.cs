using Windows.Media.Control;

namespace BiliLyrics.Services;

public sealed record MediaSessionCapture(string Title, bool WasPlaying);

public static class MediaSessionProbe
{
    // 客户端只在暂停/关闭时把播放进度写回云端历史；重启前先暂停一下，
    // 重启后就能从历史接口拿回进度，把歌续在原位置。
    private static readonly TimeSpan FlushDelay = TimeSpan.FromMilliseconds(1500);

    public static async Task<MediaSessionCapture?> PauseAndCaptureAsync(CancellationToken cancellationToken)
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var session in manager.GetSessions())
            {
                var appId = session.SourceAppUserModelId ?? "";
                if (!appId.Contains("bilibili", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var status = session.GetPlaybackInfo()?.PlaybackStatus;
                var playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                if (!playing && status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
                {
                    continue;
                }

                var properties = await session.TryGetMediaPropertiesAsync();
                var title = properties?.Title;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                if (playing)
                {
                    try
                    {
                        if (await session.TryPauseAsync())
                        {
                            await Task.Delay(FlushDelay, cancellationToken);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }

                return new MediaSessionCapture(title, playing);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        return null;
    }
}
