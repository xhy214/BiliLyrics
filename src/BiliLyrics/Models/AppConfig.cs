namespace BiliLyrics.Models;

public sealed class AppConfig
{
    public string? BilibiliExePath { get; set; }

    public int DebugPort { get; set; }

    public bool AutoStart { get; set; } = true;

    public bool TrayHintShown { get; set; }

    public string DisplayMode { get; set; } = "double";

    public string Theme { get; set; } = "classic";

    public int OverlayBackgroundOpacity { get; set; }

    public string LyricsFontFamily { get; set; } = "Microsoft YaHei UI";

    public double LyricsFontSize { get; set; } = 34;

    public int LyricsFontWeight { get; set; } = 600;

    public string LyricsTextColor { get; set; } = "#FFFFFF";

    public string LyricsHighlightColor { get; set; } = "#FB7299";

    public int TimeOffsetMs { get; set; }

    public double? OverlayLeft { get; set; }

    public double? OverlayTop { get; set; }

    public double? OverlayWidth { get; set; } = 760;

    public double? OverlayHeight { get; set; } = 170;

    public bool OverlayAutoHeight { get; set; } = true;
}
