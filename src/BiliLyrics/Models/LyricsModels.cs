namespace BiliLyrics.Models;

public enum LyricsDisplayMode
{
    SingleLine,
    DoubleLine,
    Karaoke,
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
}
