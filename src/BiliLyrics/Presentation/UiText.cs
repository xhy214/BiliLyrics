using BiliLyrics.Models;

namespace BiliLyrics.Presentation;

public sealed record StatusView(
    string Title,
    string Detail,
    string Action,
    string Accent,
    bool ActionEnabled);

public static class UiText
{
    public static StatusView Describe(ClientSnapshot snapshot)
    {
        return snapshot.State switch
        {
            ClientState.Connected => new StatusView(
                "歌词连接已开启",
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
            LyricsStatus.WaitingForPlayer => "正在等待 B 站播放",
            LyricsStatus.Loading => "正在读取歌词…",
            LyricsStatus.NoSubtitles => "当前视频没有可用字幕或歌词",
            LyricsStatus.SubtitleError => "暂时无法读取当前视频字幕",
            LyricsStatus.Paused => "播放已暂停",
            LyricsStatus.Ended => "播放已结束",
            LyricsStatus.ClientForeground => "B 站正在前台，歌词已隐藏",
            LyricsStatus.MainWindowOpen => "主窗口打开时歌词会隐藏",
            LyricsStatus.WaitingForLyrics => "正在等待歌词开始",
            LyricsStatus.Showing => "正在显示歌词",
            LyricsStatus.Adjusting => "正在调整歌词位置",
            _ => "尚未连接 B 站",
        };
    }
}
