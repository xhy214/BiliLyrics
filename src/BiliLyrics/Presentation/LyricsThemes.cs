namespace BiliLyrics.Presentation;

public sealed record LyricsTheme(
    string Id,
    string Name,
    string PanelColor,
    string BorderColor,
    bool HasPanel,
    string PreviewBackground,
    string PreviewForeground);

public static class LyricsThemes
{
    public static LyricsTheme Graphite { get; } =
        new("graphite", "石墨黑", "#222222", "#26FFFFFF", true, "#222222", "#FFFFFF");

    public static LyricsTheme Wine { get; } =
        new("wine", "酒红色", "#3B1219", "#26FFFFFF", true, "#3B1219", "#FFFFFF");

    public static LyricsTheme Caramel { get; } =
        new("caramel", "焦糖棕", "#28211D", "#26FFFFFF", true, "#28211D", "#FFFFFF");

    public static LyricsTheme Amber { get; } =
        new("amber", "琥珀棕", "#302008", "#26FFFFFF", true, "#302008", "#FFFFFF");

    public static LyricsTheme Olive { get; } =
        new("olive", "橄榄绿", "#1F2917", "#26FFFFFF", true, "#1F2917", "#FFFFFF");

    public static LyricsTheme Forest { get; } =
        new("forest", "森林绿", "#132D21", "#26FFFFFF", true, "#132D21", "#FFFFFF");

    public static LyricsTheme DeepTeal { get; } =
        new("teal", "深海青", "#0D2D2A", "#26FFFFFF", true, "#0D2D2A", "#FFFFFF");

    public static LyricsTheme Navy { get; } =
        new("navy", "海军蓝", "#0D2847", "#26FFFFFF", true, "#0D2847", "#FFFFFF");

    public static LyricsTheme Royal { get; } =
        new("royal", "皇家紫", "#291F43", "#26FFFFFF", true, "#291F43", "#FFFFFF");

    public static LyricsTheme Plum { get; } =
        new("plum", "梅子紫", "#351A35", "#26FFFFFF", true, "#351A35", "#FFFFFF");

    public static IReadOnlyList<LyricsTheme> All { get; } = new[]
    {
        Graphite, Wine, Caramel, Amber, Olive, Forest, DeepTeal, Navy, Royal, Plum,
    };

    public static LyricsTheme Get(string? id)
    {
        if (string.Equals(id, "midnight", StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, "peacock", StringComparison.OrdinalIgnoreCase))
        {
            return Navy;
        }

        return All.FirstOrDefault(theme => string.Equals(theme.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? Graphite;
    }
}
