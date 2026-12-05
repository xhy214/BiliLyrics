namespace BiliLyrics.Core;

public enum PlaybackStatus
{
    Stopped,
    Playing,
    Paused,
    Buffering,
    Seeking
}

public sealed record PlaybackSnapshot(
    bool ClientInForeground,
    PlaybackStatus Status,
    TimeSpan Position,
    string VideoId,
    string? SubtitleTrackId,
    LyricTimeline? Timeline);

public sealed class OverlayPlayback
{
    private (string Video, string Track)? previousSource;
    private LyricFrame? previousFrame;

    public LyricFrame? Update(PlaybackSnapshot? snapshot, bool controlWindowOpen, TimeSpan offset)
    {
        if (controlWindowOpen || snapshot is null || snapshot.ClientInForeground ||
            snapshot.Status is PlaybackStatus.Stopped or PlaybackStatus.Paused ||
            snapshot.SubtitleTrackId is null || snapshot.Timeline is not { HasCues: true } timeline)
        {
            previousSource = null;
            previousFrame = null;
            return null;
        }

        var source = (snapshot.VideoId, snapshot.SubtitleTrackId);
        if (source != previousSource)
        {
            previousSource = source;
            previousFrame = null;
        }

        if (snapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Seeking)
            previousFrame = timeline.At(snapshot.Position, offset);

        return previousFrame;
    }
}
