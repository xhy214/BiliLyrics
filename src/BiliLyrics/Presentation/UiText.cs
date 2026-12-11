using BiliLyrics.Models;

namespace BiliLyrics.Presentation;

public sealed record StatusView(
    string Title,
    string Detail,
    string Action,
    string Accent,
    bool ActionEnabled);

public sealed record SourceBadge(string Label, string Accent);

public static class UiText
{
    public static StatusView Describe(ClientSnapshot snapshot)
    {
        return snapshot.State switch
        {
            ClientState.Connected => new StatusView(
                "已连接哔哩哔哩",
                string.Empty,
                "已连接",
                "#22C55E",
                false),

            ClientState.RunningNormal => new StatusView(
                "哔哩哔哩正在运行",
                "需要重启一次客户端才能开启歌词连接，点击按钮自动完成。",
                "重启并启用歌词",
                "#F59E0B",
                true),

            ClientState.Busy => new StatusView(
                "正在处理，请稍候…",
                snapshot.BusyText ?? "正在准备哔哩哔哩…",
                "请稍候…",
                "#94A3B8",
                false),

            _ => new StatusView(
                "哔哩哔哩未运行",
                "点击按钮启动客户端，BiliLyrics 会自动建立歌词连接。",
                "启动哔哩哔哩",
                "#00AEEC",
                true),
        };
    }

    public static string DescribeLyricsStatus(LyricsStatus status)
    {
        return status switch
        {
            LyricsStatus.WaitingForPlayer => "等待 B 站播放视频",
            LyricsStatus.Loading => "正在匹配歌词…",
            LyricsStatus.NoSubtitles => "当前视频没有可用字幕或歌词",
            LyricsStatus.SubtitleError => "暂时无法读取当前视频字幕",
            LyricsStatus.Paused => "播放已暂停",
            LyricsStatus.Ended => "播放已结束",
            LyricsStatus.ClientForeground => "B 站正在前台，切到其他窗口后显示歌词",
            LyricsStatus.MainWindowOpen => "正在显示歌词",
            LyricsStatus.WaitingForLyrics => "等待歌词开始",
            LyricsStatus.Showing => "正在显示歌词",
            LyricsStatus.Adjusting => "正在调整歌词位置",
            LyricsStatus.HiddenManually => "桌面歌词已手动隐藏",
            _ => "尚未连接 B 站",
        };
    }

    public static SourceBadge DescribeSource(LyricsSourceKind kind, int sourceCount)
    {
        return kind switch
        {
            LyricsSourceKind.CcSubtitle => new SourceBadge("UP 主字幕", "#22C55E"),
            LyricsSourceKind.OnlineConsensus when sourceCount >= 2 => new SourceBadge($"网络歌词 · {sourceCount} 源一致", "#00AEEC"),
            LyricsSourceKind.OnlineConsensus => new SourceBadge("网络歌词", "#00AEEC"),
            LyricsSourceKind.AiSubtitle => new SourceBadge("B 站自动字幕", "#64748B"),
            _ => new SourceBadge("暂无歌词", "#94A3B8"),
        };
    }

    public static string FormatOffset(int offsetMs)
    {
        if (offsetMs == 0)
        {
            return "无偏移";
        }

        var seconds = Math.Abs(offsetMs) / 1000.0;
        return offsetMs > 0
            ? $"歌词提前 {seconds:0.0#} 秒"
            : $"歌词延后 {seconds:0.0#} 秒";
    }

    public static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            return "00:00";
        }

        var total = (int)Math.Floor(seconds);
        var mins = total / 60;
        var secs = total % 60;
        return $"{mins:00}:{secs:00}";
    }
}
