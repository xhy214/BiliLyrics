# BiliLyrics

BiliLyrics 是面向 Bilibili 官方 Windows 客户端的桌面歌词应用。首版范围和验收标准见 [产品文档](产品文档.md)。

## 启动 Windows 桌面预览

在 Windows 安装 .NET 10 SDK，并在仓库根目录运行：

```powershell
dotnet run --project src/BiliLyrics.Windows --configuration Release
```

在主页选择“播放样例”查看置顶歌词悬浮窗，从任务栏恢复主窗口即可结束播放。在设置页可以选择单行、双行或卡拉 OK 模式，并调整歌词偏移，设置保存在本机。关闭主窗口后，可从系统托盘重新打开窗口或退出。预览使用内置样例。

## 当前进度

已实现与 Windows 客户端接入方式无关的歌词同步核心。它根据播放位置定位当前句和下一句，支持毫秒偏移、原始逐字时间戳及按整句时间进行的本地估算。核心也处理暂停、切换视频或轨道、短暂缓冲以及主窗口打开时的悬浮窗状态。输入尚未接入真实客户端。

首版实机验证目标为 Bilibili 官方 Windows 客户端 1.21.0。需要在 Windows 10/11 上确认播放状态、播放位置和当前轨道，并用 CC 和 AI 字幕样例验证关闭画面字幕后的读取行为。

暂时隐藏缺少整句时间轴的字幕。取得真实样例后再判断能否可靠同步。已提供含主页、设置页和歌词悬浮窗的 Windows 桌面预览。自启动、标准安装包和更新检查仍待实现。

## 验证同步核心

安装 .NET 10 SDK，在仓库根目录运行：

```sh
dotnet run --project tests/BiliLyrics.Core.Checks --configuration Release
```

这个命令可在 Linux 和 Windows 上运行，使用固定输入检查同步、逐字时间与悬浮窗显示条件。
