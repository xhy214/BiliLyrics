# BiliLyrics

BiliLyrics 是面向 Bilibili 官方 Windows 客户端的桌面歌词应用。首版范围和验收标准见 [产品文档](产品文档.md)。

## Windows 安装与启动

在 [GitHub Actions 的 Windows installer](https://github.com/xhy214/BiliLyrics/actions/workflows/windows-preview.yml) 成功运行的构建中，下载 `BiliLyrics-Setup-win-x64` 构建产物，解压后运行安装程序。安装向导支持选择目录，完成后可启动主窗口。安装默认开启登录自启动，应用设置页可关闭。更新检查读取 GitHub Releases 的正式版本，用户确认后才下载并校验安装包。

### 连接实际播放

在 BiliLyrics 主页点击“启动 B 站并连接字幕”。如果 B 站已运行，先从托盘退出该客户端，再点击连接。该操作在本次 B 站进程开启只监听本机的调试端口，退出 B 站后关闭端口。播放带字幕的视频后，把 B 站切到后台并关闭 BiliLyrics 主窗口。

当前实现读取官方播放器暴露的定时字幕轨道。实时接入属于兼容性验证阶段，1.21.0 的 CC、AI 字幕及关闭画面字幕后的行为需要分别验证。

### 从源码启动

在 Windows 安装 .NET 10 SDK，并在仓库根目录运行：

```powershell
dotnet run --project src/BiliLyrics.Windows --configuration Release
```

在主页选择“播放样例”查看置顶歌词悬浮窗，从任务栏恢复主窗口即可结束播放。在主页可以拖动悬浮窗口和边缘，位置和尺寸会保存。在设置页可以选择单行、双行或卡拉 OK 模式，分别调整主题、文字样式和时间偏移。关闭主窗口后，可从系统托盘重新打开窗口或退出。预览使用内置样例。

## 当前进度

已实现与 Windows 客户端接入方式无关的歌词同步核心。它根据播放位置定位当前句和下一句，支持毫秒偏移、原始逐字时间戳及按整句时间进行的本地估算。核心也处理暂停、切换视频或轨道、短暂缓冲以及主窗口打开时的悬浮窗状态。输入尚未接入真实客户端。

首版实机验证目标为 Bilibili 官方 Windows 客户端 1.21.0。应用已接入 Windows 前台窗口和系统媒体会话接口，并通过本地调试连接读取播放器暴露的定时字幕。需要在 Windows 10/11 上确认 1.21.0 暴露的会话、实际播放位置和当前轨道，并用 CC 和 AI 字幕样例验证关闭画面字幕后的读取行为。

暂时隐藏缺少整句时间轴的字幕。取得真实样例后再判断能否可靠同步。已提供含主页、设置页和歌词悬浮窗的 Windows 桌面预览。安装、自启动和更新检查已实现。真实客户端联动仍待验证。

## 验证同步核心

安装 .NET 10 SDK，在仓库根目录运行：

```sh
dotnet run --project tests/BiliLyrics.Core.Checks --configuration Release
```

这个命令可在 Linux 和 Windows 上运行，使用固定输入检查同步、逐字时间与悬浮窗显示条件。
