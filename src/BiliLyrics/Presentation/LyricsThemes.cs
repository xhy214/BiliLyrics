namespace BiliLyrics.Presentation;

public sealed record LyricsTheme(
    string Id,
    string Name,
    string Subtitle,
    bool HasPanel,
    string PanelColor,
    string BorderColor,
    int DefaultOpacity,
    string RecommendedTextColor,
    string RecommendedHighlightColor,
    string? HighlightGradientEnd,
    string DefaultStrokeLevel,
    string StrokeColor,
    string? GlowColor,
    double GlowOpacity,
    string PreviewBackdrop);

public static class LyricsThemes
{
    public static LyricsTheme Borderless { get; } = new(
        Id: "borderless",
        Name: "无边框",
        Subtitle: "透明悬浮 · 清晰描边",
        HasPanel: false,
        PanelColor: "#141820",
        BorderColor: "#00FFFFFF",
        DefaultOpacity: 0,
        RecommendedTextColor: "#FFFFFF",
        RecommendedHighlightColor: "#FB7299",
        HighlightGradientEnd: "#FF9EC2",
        DefaultStrokeLevel: "thin",
        StrokeColor: "#D90A0F18",
        GlowColor: "#000000",
        GlowOpacity: 0.45,
        PreviewBackdrop: "#1E293B");

    public static LyricsTheme Frosted { get; } = new(
        Id: "frosted",
        Name: "磨砂琉璃",
        Subtitle: "通透深蓝 · 高光细边",
        HasPanel: true,
        PanelColor: "#141C2B",
        BorderColor: "#40FFFFFF",
        DefaultOpacity: 64,
        RecommendedTextColor: "#F8FAFC",
        RecommendedHighlightColor: "#38BDF8",
        HighlightGradientEnd: "#818CF8",
        DefaultStrokeLevel: "none",
        StrokeColor: "#CC0A0F18",
        GlowColor: "#000000",
        GlowOpacity: 0.32,
        PreviewBackdrop: "#0F172A");

    public static LyricsTheme Bilibili { get; } = new(
        Id: "bilibili",
        Name: "B 站经典",
        Subtitle: "暗夜底框 · 蓝粉流光",
        HasPanel: true,
        PanelColor: "#18191C",
        BorderColor: "#45FB7299",
        DefaultOpacity: 74,
        RecommendedTextColor: "#FFFFFF",
        RecommendedHighlightColor: "#00AEEC",
        HighlightGradientEnd: "#FB7299",
        DefaultStrokeLevel: "none",
        StrokeColor: "#CC000000",
        GlowColor: "#00AEEC",
        GlowOpacity: 0.25,
        PreviewBackdrop: "#111318");

    public static LyricsTheme Light { get; } = new(
        Id: "light",
        Name: "晴空浅色",
        Subtitle: "柔雾白底 · 清爽阅读",
        HasPanel: true,
        PanelColor: "#F8FAFC",
        BorderColor: "#260F172A",
        DefaultOpacity: 86,
        RecommendedTextColor: "#1E293B",
        RecommendedHighlightColor: "#00AEEC",
        HighlightGradientEnd: "#0284C7",
        DefaultStrokeLevel: "none",
        StrokeColor: "#80FFFFFF",
        GlowColor: null,
        GlowOpacity: 0,
        PreviewBackdrop: "#CBD5E1");

    public static LyricsTheme Neon { get; } = new(
        Id: "neon",
        Name: "霓虹流光",
        Subtitle: "无底框 · 霓虹外发光",
        HasPanel: false,
        PanelColor: "#140D26",
        BorderColor: "#00FFFFFF",
        DefaultOpacity: 0,
        RecommendedTextColor: "#FFFFFF",
        RecommendedHighlightColor: "#FF6EC7",
        HighlightGradientEnd: "#60EFFF",
        DefaultStrokeLevel: "thin",
        StrokeColor: "#CC120926",
        GlowColor: "#A855F7",
        GlowOpacity: 0.72,
        PreviewBackdrop: "#0D0B1A");

    public static LyricsTheme Minimal { get; } = new(
        Id: "minimal",
        Name: "极简墨影",
        Subtitle: "轻盈黑底 · 暖金高亮",
        HasPanel: true,
        PanelColor: "#09090B",
        BorderColor: "#22FFFFFF",
        DefaultOpacity: 50,
        RecommendedTextColor: "#F4F4F5",
        RecommendedHighlightColor: "#FDE047",
        HighlightGradientEnd: "#FB923C",
        DefaultStrokeLevel: "none",
        StrokeColor: "#CC000000",
        GlowColor: "#000000",
        GlowOpacity: 0.35,
        PreviewBackdrop: "#27272A");

    public static IReadOnlyList<LyricsTheme> All { get; } = new[]
    {
        Borderless,
        Frosted,
        Bilibili,
        Light,
        Neon,
        Minimal,
    };

    public static LyricsTheme Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Borderless;
        }

        var exact = All.FirstOrDefault(theme => string.Equals(theme.Id, id, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        // 平滑迁移旧版本主题 ID
        return id.ToLowerInvariant() switch
        {
            "classic" or "graphite" or "caramel" or "amber" => Minimal,
            "midnight" or "peacock" or "navy" or "teal" or "forest" or "olive" => Frosted,
            "wine" or "royal" or "plum" or "sakura" => Bilibili,
            _ => Borderless,
        };
    }

    public static double ResolveStrokeWidth(string? strokeLevel, double fontSize)
    {
        var factor = (strokeLevel ?? "thin").ToLowerInvariant() switch
        {
            "none" => 0.0,
            "thick" => 0.095,
            _ => 0.055,
        };

        return factor <= 0 ? 0 : Math.Clamp(fontSize * factor, 1.2, 5.0);
    }
}
