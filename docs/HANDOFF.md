# Luma Lyrics 开发交接

## v1.0.2 的两条同步路径

歌曲卡片显示的进度来源和歌词来源分别处理。先确认歌曲是否匹配，再看播放进度是否跟随播放器，最后检查逐字时间。可以在「同步」页分别关闭直读和补全来定位问题。

| 入口 | 用途 |
| --- | --- |
| [CloudClock.cs](../src/CloudClock.cs)、[Media.cs](../src/Media.cs) | 只读采样、曲目核对、失效回退 |
| [Core.cs](../src/Core.cs)、[Program.cs](../src/Program.cs) | 播放时钟、手动对齐、取消过期任务、显示来源 |
| [ClientLyrics.cs](../src/ClientLyrics.cs)、[Catalog.cs](../src/Catalog.cs) | 网易云本地识别、原始歌词、手选与导入 |
| [WordSources.cs](../src/WordSources.cs)、[WordUpgrade.cs](../src/WordUpgrade.cs) | QQ 音乐和酷狗查询、匹配校验、补全缓存 |
| [Verify.cs](../src/Verify.cs) | 仅 Debug 版包含测试入口 |

### 播放进度

直读限定在已验证的网易云 3.1.45.205680 x64 模块。客户端升级后先验证布局和实际读数，再决定是否增加适配。仅放宽版本或文件校验可能读到错误的时间。播放时目标采样间隔 233 毫秒，暂停时约 1 秒。直读不可用时，依次尝试系统时间轴、底部播放栏和本地时钟。手动对齐可跨普通采样保留，单曲偏移独立保存。

### 逐字补全

1. 先显示原词。仅在自动匹配到网易云逐行歌词且时长已知时补全。保留原生逐字、手选、导入、静态及纯音乐内容。
2. 先校验独立缓存，未命中时并行查询 QQ 音乐和酷狗，优先采用通过校验的 QQ 音乐结果。两路共用 5 秒等待预算。歌名和歌手会发送给查询平台。
3. 核对歌名、歌手和时长，按顺序比对演唱文本和每句起唱时间。允许分行不同。对至少 20 行的歌曲，最多容许一个仍落在演唱片段内的中间行时间戳偏晚，偏差上限 2.5 秒。无法确认时保留原词。
4. 只给原词添加时间信息。关闭补全、切歌、手选或导入会取消旧任务。补全缓存位于 `lyrics/words`，与原词、客户端副本分开。再次命中仍需通过文本校验。

## 构建与验证

使用 Windows 11 x64、.NET 10 SDK 和 PowerShell。首次还原需要 NuGet。运行 `.\build.ps1 -Preview` 可在独立目录构建。运行 `.\build.ps1` 会生成 `dist\LumaLyrics.exe`，构建前应退出占用该文件的实例。发布使用未压缩、自包含的单文件。

在仓库根目录按需运行以下测试。每个测试目录都应独立于日常设置目录。调试版根据输出目录的后缀选择测试。

```powershell
dotnet build .\src\LumaLyrics.csproj -c Debug -r win-x64 --self-contained true
$exe = '.\src\bin\Debug\net10.0-windows10.0.19041.0\win-x64\LumaLyrics.exe'
$run = Start-Process -FilePath $exe -ArgumentList '--verify','.build\check-ui' -Wait -PassThru
Get-Content .\.build\check-ui\test.log
if ($run.ExitCode) { throw 'Verification failed' }
```

| 目录后缀 | 验证范围 |
| --- | --- |
| `-logic` | 离线校验解析、时钟、跨源匹配和缓存 |
| `-ui` | 离线逻辑及隔离窗口、开关、手选、动效和穿透 |
| `-words` | 联网查询公开样本《小胡同》，校验补全和离线复用 |
| `-clock` | 需要已运行的兼容网易云客户端，只读检查进度、回退及恢复 |
| `-fps` | 模拟歌词重绘频率，不代表实际屏幕刷新率 |

### 已验证与待复测

- 隔离测试通过 160 项。联网样本有 63 行网易云原词，其中 48 行演唱内容通过补全，另 15 行署名保留。在线目录可能变化，一首样本不能代表曲库覆盖率。
- 实机已观察到暂停、恢复播放和直读重新连接。仍需进一步验证实际拖动后立即最小化、同名歌曲切换和长时间播放。尚未测量声音与歌词的绝对延迟。
- Edge 浅色页面滚动偶发灰框仍待定位。本轮保留原有背景柔焦、90 FPS 调度及逐行估算算法。

## 发布

README 的[最新版下载](https://github.com/tjzy850120-code/LumaLyrics/releases/latest/download/LumaLyrics.exe)依赖附件名 `LumaLyrics.exe`。发布前核对项目版本、目标提交和标签。上传草稿后核对 SHA-256，再设为 Latest，最后通过 README 的链接匿名下载复核。保留旧版供回退。
