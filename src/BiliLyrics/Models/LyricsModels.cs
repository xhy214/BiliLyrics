namespace BiliLyrics.Models;

public enum LyricsDisplayMode
{
    SingleLine,
    DoubleLine,
    Karaoke,
}

public enum LyricsSourceKind
{
    None,
    CcSubtitle,
    OnlineConsensus,
    AiSubtitle,
}

public sealed record LyricLine(double From, double To, string Text)
{
    public double Duration => Math.Max(0.05, To - From);
}

public sealed record LyricsFrame(
    LyricLine Current,
    LyricLine? Next,
    double Time,
    LyricsDisplayMode Mode);

public sealed record NowPlayingInfo(
    string? VideoKey,
    string? RawTitle,
    string? SongTitle,
    string? Artist,
    string? CoverUrl,
    LyricsSourceKind SourceKind,
    int ConsensusSourceCount,
    double CurrentTime,
    double Duration,
    bool Paused,
    bool HasVideo,
    bool HasCustomOffset,
    int ActiveOffsetMs);

public enum LyricsStatus
{
    NotConnected,
    WaitingForPlayer,
    Loading,
    NoSubtitles,
    SubtitleError,
    Paused,
    Ended,
    ClientForeground,
    MainWindowOpen,
    WaitingForLyrics,
    Showing,
    Adjusting,
    HiddenManually,
}
