# Luma Lyrics 开发交接

Windows 11 x64 · C# / WPF · .NET 10。功能和操作见 [README](../README.md)。[v1.0.4](https://github.com/tjzy850120-code/LumaLyrics/releases/tag/v1.0.4) 汇总了上次公开发布 v1.0.2 之后的改动，v1.0.3 仅在本机验证。

## 代码入口

排查不同步时，先核对歌曲版本，再看播放进度来源，最后检查逐字时间。「同步」页的直读和补全开关可以分别关闭。

| 任务 | 主要文件 | 维护要点 |
| --- | --- | --- |
| 识别歌曲 | [ClientLyrics](../src/ClientLyrics.cs)、[Catalog](../src/Catalog.cs) | 手选和导入优先。网易云 ID 有歧义时回退到缓存或在线搜索。 |
| 手动匹配 | [PickSong](../src/PickSong.xaml.cs)、[ManualSearch](../src/ManualSearch.cs) | 只查当前标签。切换来源、更改搜索词或关窗时取消等待，应用前复核曲目。 |
| 逐字补全 | [WordSources](../src/WordSources.cs)、[WordUpgrade](../src/WordUpgrade.cs) | 仅补全自动匹配且时长已知的网易云逐行歌词。按句核对，保留原文，未通过的行沿用原时间。 |
| 播放进度 | [CloudClock](../src/CloudClock.cs)、[Media](../src/Media.cs)、[PlaybackBar](../src/PlaybackBar.cs) | 依次尝试直读、系统时间轴、播放栏和本地估时。 |
| 状态与设置 | [Program](../src/Program.cs)、[Core](../src/Core.cs)、[PanelWindow](../src/PanelWindow.xaml.cs) | 切歌、手选和导入时取消旧任务。单曲偏移独立于手动对齐。 |
| 歌词显示 | [Reveal](../src/Reveal.cs)、[Overlay](../src/Overlay.cs)、[Backdrop](../src/Backdrop.cs)、[FrameScheduler](../src/FrameScheduler.cs) | 逐字效果仅在轻雾模式生效。背景独立合成，90 FPS 是重绘目标。 |

**缓存分开保存。** `Controller.Apply` 将手选结果标为 `Manual`，在 `lyrics/` 保存完整正文和时间。客户端副本在 `lyrics/client/`，自动补全在 `lyrics/words/`。复用补全前需重新核对曲目、时长并对齐原文。

**网易云升级时**，先检查 `CloudClock.Layout`。每个受支持的版本独立校验模块大小和 SHA-256。播放状态和进度的位置可能分别变化，核实后再添加版本并运行 `-clock`。未知版本保持自动回退。

## 柔焦边缘与 Edge 滚动

v1.0.4 的 [Backdrop](../src/Backdrop.cs) 先用 `Filter.Mix` 合成三层柔焦，再用 `Filter.Resolve` 在柔焦覆盖的区域下方补入清晰背景。让清晰背景铺满整个窗口会导致外围画面滞后，过早切断又会让滚动中的网页显出一圈分界。

设三层合成后的覆盖率为 `a`（0 到 1），清晰背景的补入权重为 `clamp(255 × a − 5, 0, 1)`。从中心向外，权重在覆盖率从 `6/255` 降至 `5/255` 时过渡到零。这个约 2% 的切换位置与歌词透明度、模糊半径互相独立。系统不支持组合效果时，`Build` 会回退到分层遮罩。

复测时将歌词靠近 Edge 右侧滚动条，在浅色页面上连续滚动再停下。分别检查柔焦边缘的灰框和外围清晰区域的错位。静态截图可能看不到短暂的分界。记录显示缩放、显卡和停止滚动后的变化，必要时用外部相机拍摄。

## 构建与验证

在项目根目录运行 PowerShell。脚本优先使用 `.sdk\dotnet.exe` 和 `.sdk\offline`，没有本地工具时需安装 .NET 10 SDK，缺少离线包时需连接 NuGet。

| 命令 | 结果 |
| --- | --- |
| `.\build.ps1 -Preview` | 生成 `dist\words-preview\LumaLyrics.exe`，与正式版共用单实例、设置和缓存。 |
| `.\build.ps1` | 覆盖 `dist\LumaLyrics.exe`，先从托盘退出正式版。 |
| `.\build.ps1 -Test` | 运行窗口、媒体会话及联网检查，成功后同样覆盖正式版。 |
| `.\build.ps1 -Benchmark` | 只跑模拟字幕性能测试，结果在 `.build\bench\test.log`。 |

只做隔离测试时，用 Debug 版运行 [Verify](../src/Verify.cs)。以下命令不会覆盖正式版。

```powershell
$dotnet = 'dotnet'
$restore = @()
if (Test-Path .\.sdk\dotnet.exe) {
    $dotnet = '.\.sdk\dotnet.exe'
    $env:DOTNET_CLI_HOME = "$PWD\.build"
    $env:NUGET_PACKAGES = "$PWD\.build\packages"
}
if (Test-Path .\.sdk\offline) { $restore += "-p:RestoreSources=$PWD\.sdk\offline" }
& $dotnet build .\src\LumaLyrics.csproj -c Debug -r win-x64 --self-contained true @restore
if ($LASTEXITCODE) { throw 'Debug build failed' }
$exe = '.\src\bin\Debug\net10.0-windows10.0.19041.0\win-x64\LumaLyrics.exe'
$out = '.build\check-mix-ui'
$run = Start-Process -FilePath $exe -ArgumentList '--verify',$out -WindowStyle Hidden -Wait -PassThru
Get-Content "$out\test.log"
if ($run.ExitCode) { throw 'Verification failed' }
```

修改 `$out` 的目录后缀可切换测试，每轮使用新目录。

| 后缀 | 验证内容 |
| --- | --- |
| `-logic`、`-ui` | 离线逻辑，或逻辑加窗口测试。 |
| `-mix-ui` | 在支持柔焦的桌面上，额外检查开关、缩放、双行、跳转、换行和字号变化后的合成状态。v1.0.4 本机通过 206 项，末行为 `DONE`。 |
| `-fps` | 模拟逐字播放。检查 `Single mixed backdrop`、帧间隔和暂停重绘数。成功时日志以 `Paused paints=0` 结束。 |
| `-search`、`-words` | 联网检查三源搜索，或逐字补全与缓存。 |
| `-clock` | 只读检查正在运行的网易云客户端，验证直读、回退和重新接入。 |

发布前还需人工检查切歌时取消旧搜索、同名歌曲选取、手选结果在重启后复用，以及 Edge 滚动表现。自动测试只能确认合成路径和重绘情况。

## 发布

同步更新 [项目版本](../src/LumaLyrics.csproj)、[应用清单](../src/app.manifest) 和 README。确认新增源码已纳入 Git，正式程序的 `ProductVersion` 与标签一致，且不含试用标记。推送 `main` 和对应的 `vX.Y.Z` 标签。将 `LumaLyrics.exe` 上传至 GitHub 发布草稿，校验 SHA-256 后设为 Latest，再匿名复核 [README 下载入口](https://github.com/tjzy850120-code/LumaLyrics/releases/latest/download/LumaLyrics.exe)。保留旧版供回退。
