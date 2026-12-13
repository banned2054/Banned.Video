# M8　本地媒体解复用与视频软解

**状态**　M8 主线于 2026-12-13 完成。持续软解、播放调度和 Sandbox 验收入口已接入，验收范围见 [平台验收](../../PLAN.md#platform-acceptance) 和 [播放验收分组](../../PLAN.md#acceptance-isolation)。起点为 [M7 的原生依赖与首帧探测](M7-CrossPlatformComposition.md)。

**续验**　先读仓库根目录 AGENTS.md、PLAN.md、Docs/code-style.md，再读本文。§1～5 定义行为，§6 是唯一阶段清单，§7～12 给出执行步骤、命令和验收证据。先从 §7 核对现场，按最早未通过的步骤继续。本文不授予 Git 写入、远端操作、发布或设备操作权限。

| 阶段 | 先做出的最小可运行结果 | 通过后继续 |
| --- | --- | --- |
| M8.1 | 无窗口读完同一视频流的三个封装版本，逐帧比对 | [源码入口](#entry)、[样本](#samples)、[解码](#decode) |
| M8.2 | 无 GPU、无真实等待地重放确定性时间轴 | [调度与生命周期](#scheduler) |
| M8.3 | 把同一受控样本送至真实 Vulkan，匹配帧号和回读像素 | [渲染与工具入口](#render) |
| M8.4～6 | 逐项核对 Windows、独立消费者、Android 与历史回归 | [命令、交接和完成条件](#runbook) |

## 1. 交付边界

连续读取一个本地文件，按视频时间戳呈现至末帧。带音轨和无音轨的文件都要测。列出音轨信息，持续解复用时立即释放非选中视频轨的包。应用只持有视频播放解码器，不创建音频解码器、重采样器或输出设备，不请求音频焦点，不更改系统或应用音量。打开文件时，FFmpeg 的 `avformat_find_stream_info` 可能临时打开探测解码器以补全轨道参数。音轨比视频长时按视频结束。

M8 使用单调时钟。M9 接入音频设备已播放位置，无音轨时保留该时钟。M10 交付公开播放控制和单包入口。M8 只提供内部验收入口，保留原有合成帧入口和默认行为。

## 2. 模块与内部接口设计

| 边界 | 输入、输出与所有权 |
| --- | --- |
| Banned.Video.FFmpeg | 沿用 M7 的库加载和版本检查。Open 读取轨道快照，选默认可解码视频轨，否则取首条可解码视频轨，排除封面。ReadNext 返回持有独立引用的视频帧、正常结束或具体错误。原生对象只由该层管理。 |
| Banned.Video.Playback | 单个后台生产者持有解码会话。队列接管帧引用、时间戳、时长、像素宽高比和色彩信息。呈现端按时钟驱动播放会话，返回一帧或等待，绝不在 UI 线程等解码。取消和异步释放可重复调用。 |
| Core / Vulkan | 使用既有 IVideoRenderEngine.SubmitFrame。仅在同步提交期间构造 VideoFrameData 和 VideoFramePlane 视图，禁止跨 await 或入队。暂存复制返回或抛错后均释放源帧引用。Core 不引用 FFmpeg、图形 API 或 UI。 |
| Sandbox / Avalonia | 由宿主在渲染节拍前提交到期帧，通过现有合成、回读或显式直出路径呈现。窗口关闭或目标分离时停止取帧，取消生产并排空。独立消费者继续验证已交付的包契约。 |

内部入口为 `MediaVideoReader` 和 `VideoPlaybackSession`。原生互操作封装在适配层，播放调度只使用托管值和可释放的帧所有者。保留 NativeAOT、裁剪和稳态渲染线程零分配约束。

## 3. 解码、调度与结束

1. **读包与排空**。区分暂时需要更多输入、FFmpeg 报告的 EOF 和读取失败。解码器要求先取输出时保留当前输入包，取完可用帧后重送。输入结束后发送排空信号并取尽延迟帧，覆盖 B 帧。分别报告取消、无可用视频轨和 FFmpeg 返回的错误。受控截断样本按 S07 检查短读。
2. **有界队列**。初始容量 4 帧，允许测试改为 1。队满时生产者可取消地等待，禁止无限预读。另记生产者和消费者在手引用及峰值字节数。停播时唤醒等待者，等待生产者退出，归还所有帧并关闭会话。取消期间不得在 UI 线程同步等待。
3. **时间轴**。按解码输出的最佳可用呈现时间戳和流时间基换算，首帧归零，以首帧可提交时的单调时刻为起点。保留变帧率间隔，缺时间戳时依次用上一帧时长、有效标称帧间隔推算并计数。无法推算则明确报错。重复或回退时间戳记录原值，调度时间不倒退。
4. **呈现**。未到期保持上一帧。多帧到期时只提交最新到期帧，逐一释放并记录被跳过的帧。GPU 暂忙时保留待呈现状态，区分已解码、已提交、已呈现和已回读。窗口遮挡或最小化不作为解码错误。
5. **结束**。解码排空且队列已空后仍须确认末帧交付，按有效帧时长保持至结束，缺失时沿用最近有效间隔，单帧无时长时交付后结束。离屏验收等末帧回读，窗口验收等对应呈现完成。结束只通知一次，超时记录停在哪一步，取消或故障不得冒充正常结束。

## 4. 画面与参考数据

- 对照 Core 的 Yuv420P、Nv12、Yuv420P10Le、P010 校验平面顺序、位对齐、有效行宽和步长。至少实测一种 8-bit 和一种 10-bit 软解输出。不能直接表示的格式或尺寸明确拒绝并记录原因，禁止按错误布局上传。
- 帧级色彩信息优先于流级，记录矩阵、范围、原色、传输函数及可用 HDR 峰值的来源。缺失时记录回退依据。分别用 SDR 和 HDR 样本核对描述符及色调映射后的像素。
- 显示宽高比按可见宽度 × 像素宽高比 ÷ 可见高度计算，像素宽高比缺失时按 1:1 并记录。验证非方形像素、横竖画面和留黑边界。核对现有布局输入，若需扩展 Core 公开契约，先单独确认并同步总计划。
- 使用可复现的自制短片或用户指定的本地文件。受控样本记录生成参数、哈希、预期帧序列、时间戳、色块与末帧标记。普通影片只作兼容性实测。参考值来自样本定义或独立计算，不用被测输出反推期望值。

## 5. 验收安排

以下按验收目标分组。默认只运行后台组，不能因缺 GPU、缺媒体或回读失败而自动弹窗或转为桌面截图。既有 Sandbox `--selftest` 仍属前台专项。

| 组别 | 操作与通过条件 |
| --- | --- |
| 后台 · 解码 | 对同一视频流分别封装无音轨、带音轨和更长音轨版本。核对轨道清单、有效像素哈希序列、归零后 PTS 与视频结束点一致，音频输出初始化次数为零。另测纯音频、损坏输入、重复打开和释放。 |
| 后台 · 调度 | 用可控时钟输入 0、40、100、120 ms 四帧。分别检查 39 ms 保持首帧、40 ms 切换、99 ms 保持、100 ms 切换。另从 0 跳至 110 ms，只跳过 40 ms 帧。120 ms 交付末帧后按时长结束。测队满取消、空队列、缺失时间戳和延迟帧，结束后未归还引用为零。 |
| 后台 · GPU | 独立于窗口驱动 IReadbackRenderEngine，按已完成帧与画面标记配对，核对首、中、末帧、色块和留黑。受控平坦色块关闭抖动与去色带，避开边缘，8-bit 输出每通道与独立参考差值不超过 2 码，布局边界偏差不超过 1 像素。保留既有画质回归。 |
| 真实设备 | 单独启动无声窗口，验证真实节拍、共享合成与回读合成，记录提交和呈现进度。切屏、遮挡、最小化后恢复，确认能继续呈现或正常结束，关闭时无挂起。该项不按桌面像素判定。 |
| 前台专项 | 提前说明显示器、预计占用时间和需避免的操作。确认后运行原有合成帧自检及真实视频窗口取证。用确定的帧标记核对最终画面、UI 叠加和裁剪。可用 `--selftest-screen=<WxH>` 选择空闲屏幕，全屏截图遮罩仍可能覆盖副屏。 |

首次验收后台模式时，安排一次并行使用检查。用户可正常播放音乐、切屏、移动窗口和截图，核对受控帧结果一致、无可见测试窗口、无抢焦点和本进程音频输出。高负载下的帧率、迟到和丢帧另在空闲环境复测。不得用负载解释像素错误、资源泄漏或原生异常。

每组记录构建、平台、样本标识、时钟、呈现路径、帧计数、队列峰值、结束原因和失败证据。只有确认遮罩、错屏等污染时才把对应取证项标为待复验，保留首次失败，单独重跑受影响项。无证据时按失败排查。离屏通过不能替代真窗口验收。

## 6. 实施与完成清单

- [x] M8.1　准备样本与预期数据，完成本地轨道探测、持续软解、排空及失败清理。
- [x] M8.2　接入有界队列和单调时钟，完成 NUnit 调度、背压、取消与所有权测试。
- [x] M8.3　接入真实帧提交、色彩与宽高比，完成无窗口 GPU 回读和后台并行使用检查。
- [x] M8.4　完成 Windows 实机窗口、合成帧和独立消费者回归。覆盖 Debug、Release 和适用的 NativeAOT 产物，构建零错误零警告，Debug Vulkan 验证层零错误零警告，稳态渲染热路径 0 B/frame。
- [x] M8.5　构建 Android ARM64 包并核查 ABI 和原生依赖，有真机时验证持续播放、前后台恢复与释放。按总计划分别记录其他平台证据、未验范围与补验条件。
- [x] M8.6　汇总分组结果，核对必验项，归档本文并更新总计划链接与状态。

### Windows 最终验收（2026-12-13）

- **构建与测试**　Debug、Release 后端构建均为 0 警告、0 错误，NUnit 各通过 1608/1608。Sandbox win-x64 NativeAOT 本地发布成功。构建、测试与成功发布日志在 `artifacts/m8/closeout-20261213-143048-620/`，对应 `build-{Debug,Release}.log`、`test-{Debug,Release}.log` 和 `publish-AOT-sdk10-taskhost.log`。
- **后台矩阵**　Debug、Release、NativeAOT 各运行六组解码及六组 Vulkan 回读，共 36/36 通过。同一样本的逐帧输入哈希、适用的 BGRA 回读哈希在三种构建间一致。长样本预热 16 帧后，每种构建测得 34 个稳态帧，提交与回读最大托管分配均为 0 B。Debug 六组回读启用验证层，均为 0 错误、0 警告。[矩阵与逐项报告索引](../../artifacts/m8/closeout-20261213-143048-620/matrix-verification.json)
- **真实视频窗口**　三种构建分别走 `GpuShared` 和 `CpuReadback`，普通样本六轮均交付 50 帧并确认末帧 49，标记样本六轮均交付 60 帧并确认末帧 59。标记、半透明叠加、裁剪角和黑区的桌面像素抽样均通过。12 轮均正常结束、引用归零，全程未打开音频输出。Debug 验证层均为 0 错误、0 警告。逐轮 JSON 为 `{Debug,Release,AOT}-{regular,pixels}-{GpuShared,CpuReadback}.json`。[运行索引](../../artifacts/m8/closeout-win-prep-20261213-143248-236/launched-runs.jsonl)
- **窗口生命周期**　Debug 共享路径最小化后恢复、遮挡后揭开，以及在 100% 与 150% DPI 显示器间往返，均交付 60 帧并确认末帧 59。播放中关窗按预期进入 `Canceled`（退出码 1）。四轮终态各通知一次、引用归零、验证层均为 0 错误、0 警告。运行索引保留窗口操作记录与对应 `Debug-*.json` 报告。[运行索引](../../artifacts/m8/closeout-win-prep-20261213-143248-236/launched-runs.jsonl)
- **既有合成帧窗口自检**　Debug 170 项通过，Release 168 项通过、2 项仅限 Debug 的检查跳过。NativeAOT 首次在约 180 秒超时（退出码 124），保留启动记录。新进程复验 168 项通过、0 项失败、2 项跳过。[启动记录](../../artifacts/m8/closeout-win-prep-20261213-143248-236/launched-runs.jsonl) · [NativeAOT 复验报告](../../artifacts/m8/closeout-win-prep-20261213-143248-236/AOT-legacy-full-retry.txt)

- **后台并行使用**　NativeAOT 无窗口解码与受控 CPU 负载重叠运行 103 ms。50 帧的时间戳、时长与哈希逐项匹配空闲基线。轮询期间未观察到进程拥有的可见窗口或前台窗口变化。音频会话未枚举。真实游戏、并行音频和长时间 GPU 争用待专项补验。[共存报告](../../artifacts/m8/coexist-20261213-150256-911/result.json)

已检查的 M8 路径未发现重大缺陷。共享合成切换内部 `FrameTick` 的旧帧风险和可恢复拒帧的逐帧诊断缺口见 [总计划延后项](../../PLAN.md#deferred-items)。

### 独立消费者与最终 Android 打包（2026-12-13）

- **Windows 消费者**　离线打包四个 `0.1.0-m8.r2final` NuGet，核对嵌入的 SPIR-V。Portable、Windows RID、NativeAOT 均构建通过，编译警告及错误为零，各通过七个 FFmpeg 原生库的后台探测。Windows RID 和 NativeAOT 另通过独立应用的共享合成、叠加点击、分离清理及 FFmpeg 首帧自检。持续播放由 Sandbox 验证。[包与探测汇总](../../artifacts/m8/close-r2final/closeout.json) · [Windows 自检](../../artifacts/m8/closeout-win-prep-20261213-143248-236/Consumer-Windows-selftest.txt) · [NativeAOT 自检](../../artifacts/m8/closeout-win-prep-20261213-143248-236/Consumer-NativeAOT-selftest.txt)
- **Android 最终产物**　ARM64 独立消费者与项目引用 Sandbox 分别构建并签名，编译警告及错误为零。两者均核对原生依赖、八个锁定库的哈希、16 KB ELF 对齐、APK 对齐及许可声明，项目引用包另核对内置样本。最终 APK 均未上机。下两节分别记录较早的项目引用 APK 真机生命周期和独立测量 APK 的回读基准。AHardwareBuffer 输出共享合成按用户决定延后。[最终包检查](../../artifacts/m8/close-r2final/closeout.json)

### Android 真机生命周期（2026-12-13）

本地证据在 `artifacts/m8/android-1797138299178/`。本次真机运行使用该目录 `out5/` 下较早的 Release APK，采用项目引用和 Mono AOT。签名、样本哈希、两份许可声明、80 个 ARM64 ELF 的依赖及 16 KB 对齐、APK 对齐均已核对。八个原生运行库与锁定包的 SHA-256 一致。复用独立消费者的资产检查时，将其入口程序集检查替换为 Android 沙盒与 Playback 两项。详见 `Test-M8AndroidAssets.ps1`、`apk.*` 和 `hashes.json`。

设备 25079RPDCC，Android 17，ARM64，4 KB 页。使用 §12.3 的 12 秒、5 fps 样本，实际路径为 `CpuReadback`。原始日志为 `pause.log`、`resume.log`、`reopen.log`，汇总为 `validated.json`。

| 场景 | 进程 / 会话 | 结果 | 交付 / 迟到跳过 | 末帧 |
| --- | --- | --- | --- | --- |
| 播放中切后台 | 24285 / 1 | 5.259 秒，Canceled | 24 / 1 | 在帧 24 后中止 |
| 返回前台，从头播放 | 24285 / 2 | 12.129 秒，Ended | 60 / 0 | 59 已确认 |
| 释放后停止进程再冷启动 | 24612 / 1 | 12.206 秒，Ended | 60 / 0 | 59 已确认 |

三轮峰值队深均为 4，拒帧为零，终态通知各一次，结束时队列与引用归零，呈现目标已分离，引擎已释放。未验证最终屏幕像素、16 KB 页真机、GPU 共享和单包持续播放。5 fps 用于功能验证，不能推断常见视频帧率下的吞吐量。Linux、macOS、iOS 本轮未运行，待对应图形会话及 Apple 工具链可用后按总计划补验。

<a id="android-readback-performance"></a>

### Android 回读性能复测（2026-12-13）

同一台 25079RPDCC 平板（Android 17、ARM64、4 KB 页），使用带测量日志的独立 Release Mono AOT 测试应用、默认渲染选项和 `CpuReadback` 路径。样本为 18 秒 H.264 High、1920×1080、30 fps，共 540 帧。启用优先选用 CPU 缓存型回读内存，并在非一致型映射读取前使缓存失效。

| 实际回读视口（物理像素） | 宿主平均交付帧率，优化前 → 后 | 优化后稳态交付帧率 | 优化后交付 / 跳过 |
| --- | --- | --- | --- |
| 1920×1080 | 9.88 → 29.42 fps | 29.76 fps | 536 / 4 |
| 3008×1743（全屏） | 4.86–4.87 → 22.48 fps | 22.55 fps | 410 / 130 |

平均帧率以会话实际耗时为分母，交付以回读结果写入控件位图为准。抽样哈希确认帧内容变化。物理屏幕帧率与逐像素一致性未测。两轮皆确认末帧 539，拒帧和剩余引用归零，呈现目标已分离，引擎已释放。样本 SHA-256、原始对照、最终日志与汇总见 [回读内存性能复测报告](../../artifacts/m8/readback-opt-1797140777575/Report.md)。

<a id="entry"></a>

## 7. 开工与源码入口

### 7.1 先确认现有行为

以下路径相对仓库根。先按符号定位，若工作区已有部分实现，核对调用链和测试后复用。不要从头重写，也不要根据旧报告覆盖当前工作。

| 入口 | 现状及实施要求 |
| --- | --- |
| [FFmpegProbe](../../Banned.Video.FFmpeg/Utils/FFmpegProbe.cs) · ReadFirstFrame | 强制 yuv4mpegpipe、单流、8-bit 首帧。保留该探测及取消测试。持续解码使用 [MediaVideoReader](../../Banned.Video.FFmpeg/Services/MediaVideoReader.cs)，复用加载与错误处理，不能循环调用首帧探测。 |
| [FFmpegLibraries](../../Banned.Video.FFmpeg/Utils/FFmpegLibraries.cs)、[FFmpegNative](../../Banned.Video.FFmpeg/Utils/FFmpegNative.cs) | 先核对现有绑定、库解析及返回码。项目锁定 AutoGen 9.0.1.1、DevEnvy 9.0.2.1800，运行时继续使用锁定库。不得以外部播放器或 ffmpeg.exe 管道代替产品解码。 |
| [MediaSample](../../Banned.Video.Consumer/Utils/MediaSample.cs)、[FFmpegProbeTests](../../Banned.Video.Tests/FFmpegProbeTests.cs) | 自制样本与取消注入的参考。保留原始负例，另加多帧、多轨、延迟输出与故障测试。 |
| [VideoFrameModels](../../Banned.Video.Core/Models/VideoFrameModels.cs)、[IVideoRenderEngine](../../Banned.Video.Core/Services/IVideoRenderEngine.cs) | 检查 Validate、GetPlaneRowBytes、SubmitFrame 的同步复制契约。现有描述符不携带 SAR。 |
| [StagingFrameUploader](../../Banned.Video.Vulkan/Services/StagingFrameUploader.cs) | 核对提交时实际复制范围和重建条件。用源内存立即改写的测试验证暂存独立性。 |
| [VideoView](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.cs) · OnRenderTick、[合成分支](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.Composition.cs) | 最小化时直接返回，共享与直出走不同分支。须在真正可提交的节拍衔接播放，避免两个定时器同时写同一引擎。 |
| [MainWindow](../../Banned.Video.Sandbox/Presentation/Views/MainWindow.axaml.cs)、[Program](../../Banned.Video.Sandbox/Program.cs) | 检查启动时合成图提交、场景切换、关闭排空和退出码。真实播放期间禁止合成图覆盖视频。无窗口入口必须在启动 Avalonia 桌面生命周期前分流。 |
| [回读契约](../../Banned.Video.Core/Services/IReadbackRenderEngine.cs)、[Vulkan 回读](../../Banned.Video.Vulkan/Services/VulkanRenderEngine.Readback.cs) | 现有 [VulkanReadbackTests](../../Banned.Video.Tests/VulkanReadbackTests.cs) 包含无设备测试，不能作为实机证据。先验证无窗口附着、首次复制、排空与重挂。 |

### 7.2 项目边界

- 根目录 Banned.Video.Playback 已加入 Banned.Video.slnx。沿用 Directory.Build.props。Playback 引用 Core 和 FFmpeg，Sandbox 和 Tests 引用 Playback。FFmpeg 不反向引用 Playback。调度器只面向时钟、帧源与提交结果，测试可注入确定性实现。避免另建通用播放器框架。
- 先核对 internal 可见性，按现有友元程序集方式最小开放。Sandbox 可在内部组合会话和渲染引擎。保持 Core、Vulkan 无 FFmpeg 依赖，保持 Avalonia 控件免于处理 AVPacket、AVFrame。不得为测试将内部类型改成 public。
- Android 持续解码必须有实际编译进 APK 的入口。若 Playback 尚未进入单包传递链，先保留独立消费者原样验包，另用仓库内测试宿主引用 Playback 验证持续播放。优先复用现有 Android 宿主的独立测试构建配置，和纯包消费分目录、分报告。不能给独立消费基线加项目引用后声称单包已通过。
- 遵循仓库 unsafe 边界。沿用现有原生句柄封装，新增字段访问和拷贝检查 AOT 兼容性。业务层不持有裸指针。若出现确需修改工程铁律或公开 API 的阻塞，记录最小复现和可选方案，继续其余独立项。

<a id="samples"></a>

## 8. 样本和独立参考值

### 8.1 按用途准备

| 编号 | 建议样本 | 核验重点 |
| --- | --- | --- |
| S01 | 测试运行时生成 64×48、25 fps、8 帧 Y4M，另生成单帧版本 | 每帧 Y 平面左上 16×16 写 32 + 20 × 帧号，其余 Y=128，U=V=128。帧号从 0 开始。逐帧对照原始字节，8 帧 PTS 为 0 至 280 ms，间隔 40 ms，末帧持续到 320 ms。 |
| S02 | 同一段 2 秒视频，无音轨、等长音轨、3 秒音轨三份 MKV | 视频流直接复制，50 帧，归零后末帧 1960 ms。长音轨版本让音频占流 0。三份解码结果相同，容器总时长允许不同。 |
| S03 | 10-bit 4:2:0、BT.2020、PQ，含已知灰阶与色块 | 验证低位细节、矩阵、量程和峰值。另做含已知 MaxCLL 和母版亮度的真实码流，确认 side data 存在。仅写 PQ 标签不能证明静态元数据读取。 |
| S04 | 变帧率，时间基可精确表示 0、40、100、120 ms | 验证真实解码 PTS 和调度。另用可控帧源覆盖缺失、相同、回退和非零起点。 |
| S05 | 含 B 帧的短 MP4，末帧唯一标记 | 核对输出顺序、首末帧及排空后帧数。用探测结果证明有 B 帧，并记录排空前后实际输出数。 |
| S06 | 720×576，SAR 16:15；另有 360×640 方形像素 | 在 1280×720 目标中前者应为 960×720，左右各 160。后者应为 405×720，左右相差至多 1 像素。 |
| S07 | 仅音频、仅封面加音频、双视频轨、空文件、截断、路径含空格与中文 | 验证轨道选择、无可用视频、可诊断失败及重复打开。截断用例接受读取失败或 EOF，并断言输出少于完整样本的已知 50 帧。该短读判据依赖受控样本的已知帧数。 |
| S08 | 跨会话 8→10→8 bit、不同尺寸、同尺寸色彩变化 | 核查上一会话帧、队列、色彩和 HDR 参数均未残留。另以合成帧源测试会话内描述符切换。 |

### 8.2 本机生成示例

只在本地未跟踪的独立目录生成，禁止提交媒体、SDK、原生库或外部着色器。下面是 PowerShell 示例，先核实本机工具能力。外部 CLI 仅用于准备和核对样本。常规 NUnit 至少能在没有 CLI 时运行 S01、调度及所有权测试。

```powershell
$runId = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$run = Join-Path $PWD "artifacts/m8/$runId"
$media = Join-Path $run 'media'
New-Item -ItemType Directory -Path $media -ErrorAction Stop | Out-Null
Get-Command dotnet, glslc, ffmpeg, ffprobe
ffmpeg -version | Set-Content "$run/ffmpeg-version.txt"
function New-M8Sample {
    & ffmpeg -hide_banner -loglevel error -nostdin -n @args
    if ($LASTEXITCODE -ne 0) { throw "Sample generation failed ($LASTEXITCODE)" }
}
New-M8Sample -f lavfi -i 'testsrc2=size=320x180:rate=25:duration=2' -an -c:v ffv1 -pix_fmt yuv420p "$media/v.mkv"
New-M8Sample -i "$media/v.mkv" -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=2' -map 0:v -map 1:a -c:v copy -c:a pcm_s16le "$media/av.mkv"
New-M8Sample -i "$media/v.mkv" -f lavfi -i 'sine=frequency=880:sample_rate=48000:duration=3' -map 1:a -map 0:v -c:v copy -c:a pcm_s16le "$media/long.mkv"
New-M8Sample -f lavfi -i 'testsrc2=size=320x180:rate=50:duration=0.14' -vf 'select=eq(n\,0)+eq(n\,2)+eq(n\,5)+eq(n\,6)' -fps_mode vfr -c:v ffv1 "$media/vfr.mkv"
Get-ChildItem -LiteralPath $media -File | ForEach-Object {
    $file = $_.FullName
    & ffprobe -v error -show_streams -show_format -of json $file > "$file.streams.json"
    if ($LASTEXITCODE -ne 0) { throw "Stream probe failed for $file" }
    & ffprobe -v error -select_streams v:0 -show_frames -of json $file > "$file.frames.json"
    if ($LASTEXITCODE -ne 0) { throw "Frame probe failed for $file" }
    Get-FileHash -LiteralPath $file -Algorithm SHA256
} | Export-Csv "$run/media.csv" -NoTypeInformation
```

先用流清单检查实际索引、时间基、像素格式及颜色标签，再用帧清单核实帧数、PTS、时长和 side data。探测不符合样本定义时修样本。补充样本使用同样的清单与哈希。生成命令未覆盖的 S03、S05 等仍为必测，不能因示例只有四条便缩减覆盖。对外部影片只记录用户允许的本地标识，不搜索个人媒体库。

<a id="decode"></a>

## 9. M8.1 持续解码的实现顺序

### 9.1 打开与轨道选择

1. 在后台校验本地路径，拒绝网络地址、播放列表和间接外部资源。传给解复用器的输入同样限制为本地文件。首批覆盖受控 Y4M、Matroska 和普通 MP4。不能把允许读取一个文件扩大为扫描同目录。
2. 记录流索引、类型、编解码器、默认标记、封面标记、时间基、可用时长、语言和视频参数。缺失值保留未知，不能用 0 代表所有未知值。只保留托管快照，不让流指针随会话传出。
3. 按默认标记优先、同优先级按流索引升序试选。区分没有视频、只有封面、无可用解码器、参数无效和原生库缺失。记录候选被排除的原因。只为选中视频建立持续解码状态，不初始化音频输出。
4. 先完成 S01 全帧 CPU 验证，再扩展 S02、S04、S05，最后补 S03、S06～S08。每次对照原文件的时间基，禁止把所有流当毫秒。

### 9.2 驱动解码器

| 当前事件 | 必须采取的动作 | 测试应发现的错误 |
| --- | --- | --- |
| 读到非目标轨包 | 释放包引用后继续读 | 音频流在索引 0 时错选或泄漏 |
| 有目标包待送 | 送入成功后才解除包引用；需要先取输出时保留同一个包 | 提前释放、重复送入或丢包 |
| 取得一帧 | 在复用接收对象前独立持有帧数据，再交给队列 | 多个队列槽指向最后一帧 |
| 仍可取输出 | 继续取帧，直到需要输入或结束 | 假设一个包恰好一帧 |
| 输入正常结束 | 送入排空信号，若需先取输出则取后重试；成功接受后不重复送 | B 帧尾部缺失、空转 |
| 解码器排空完成 | 关闭生产端，允许消费已有帧 | 读到 EOF 立即销毁队列 |
| 原生错误或取消 | 保留首个原因，解除等待，按所有权清理，记录清理故障 | 故障变成正常结束、双重释放 |

每次循环都要有输入、输出、等待或状态变化。对连续无进展的异常返回组合终止并报告阶段，禁止忙等。不要用固定 sleep 掩盖队列竞态。原生调用之间检查取消，说明正在执行的调用能否中断；超时不得从其他线程释放仍在使用的上下文。

### 9.3 内存与格式

- 每个会话独占输入、解码器、待送包和接收帧。帧槽可复用独立原生引用，或复用预分配的托管平面缓冲。选择后在报告列出每次复制位置与理由。仅复制描述符、保留接收对象指针会导致悬空引用。
- 平面有效跨度按 checked((行数 − 1) × 绝对步长 + 有效行宽) 计算。拒绝空平面、步长不足、尺寸越界和整数溢出。负步长逐行归一到正向布局，禁止直接取绝对值后从原地址向前连续读取。测试填充字节用独立哨兵，逐行哈希不含填充。
- 8-bit 三平面按 Y/U/V，双平面按 Y/UV。10-bit 三平面低 10 位与 P010 高 10 位分开验证。用 0、1、64、512、940、1023 作布局测试，另用可区分 U/V 的色块探测通道对调。奇数尺寸先按现有 Validate 拒绝，禁止静默裁边。
- 元数据按字段合并，帧有效值优先，随后检查流级信息。SDR 样本缺标记时采用可追踪的默认策略，建议 SD 用 BT.601、HD 用 BT.709，YUV 默认有限范围，SDR 显示参考用现有 Bt1886。记录判定阈值与每个字段来源，不能把未知 HDR 强行标成 PQ。已明确但无法表示的值给出诊断。检查 HDR 分数的分母、单位与有效范围，切回 SDR 必须清空上一帧的峰值信息。
- 失败注入至少覆盖打开后、首个目标包后、首帧未入队、已入队、提交抛错和排空中取消。每项验证关闭次数、未归还引用和同一文件再次打开。不能仅以进程退出后操作系统回收资源作为释放证据。

<a id="scheduler"></a>

## 10. M8.2 调度和并发验收

### 10.1 状态与数据流

建议内部状态为 Opening → Priming → Running → Draining → Ended。后台读完可早于第一帧呈现，生产端完成与播放端结束分别记录。任一活动状态可经取消或故障清理进入 Canceled 或 Faulted。释放幂等，保留终态供报告读取。不要为 M8 扩展公开播放状态枚举。

- **换算**　保留原始时间戳、分子分母、归零后整数时间。先识别未知时间戳，再用足够宽的整数中间值转换，固定舍入规则。按每帧绝对 PTS 求到期时间，避免累加四舍五入后的帧间隔。用 1/90000 时间基、间隔 3003 的长序列测漂移。
- **时钟**　注入单调时间读数，测试由用例主动推进。首帧到达前的加载延迟不能计入播放进度。首次时间戳缺失时以相对 0 起步，后续首个有效时间戳与已有推算时间对齐，避免突然跳回开头。时长不可用时标明推算来源。
- **队列**　容量是排队帧数上限，另计待入队、消费中和 GPU 在途资源。队满等待必须能被取消唤醒。锁内只变更队列状态，解码、提交、等待 GPU、触发通知与释放不持队列锁。不得让 UI 同步等待后台线程。
- **提交**　等待下一到期帧时保留现有画面。一次节拍至多接收一个新帧。若已有待呈现帧且 GPU 暂忙，先完成其重试或按明确策略记录替换，禁止将其无声覆盖。末帧不可因忙而丢弃。单帧拒绝、设备故障与正常无帧分开报告。
- **最小化**　M8 无音频，建议可见性暂停期间冻结媒体时钟，恢复时扣除暂停时长。后台解码填满即等待。仅失去焦点不暂停。目标真正分离时按 §2 执行取消和排空，恢复须新建会话，旧回调按会话编号丢弃并归还引用。
- **退出**　关闭、故障或取消先阻止新工作，唤醒生产者，确保不再访问原生对象后再清理。自然结束、取消、故障只允许一个终态通知。不得吞掉真实原生错误。关闭后不得再写 UI 或访问已分离的目标。

### 10.2 NUnit 必测表

| 用例 | 控制输入 | 预期 |
| --- | --- | --- |
| T01 | §5 的四帧序列，最后一帧时长 20 ms | 119 ms 保持第三帧，120 ms 交付第四帧，139 ms 未结束，140 ms 且交付确认后只结束一次 |
| T02 | 首帧延迟 5 秒，起始 PTS 为负值，再测正偏移 | 两轮第一帧均立即呈现，相对间隔一致 |
| T03 | 已知时长、缺 PTS、相同 PTS、时间回退、无可推算间隔 | 各分支逐条断言修正值与计数。不可推算时有明确错误 |
| T04 | 1/90000 时间基，连续 100001 个时间戳 | 末点与精确有理数换算偏差不超过一个目标时间单位，不按真实时长等待 |
| T05 | 容量 1，生产者已在等待入队时取消 | 无需消费者再取一帧即可退出，峰值不超 1，所有引用归还 |
| T06 | 队空但生产者未结束；随后生产端故障 | 前者等待，后者报告故障，均不误报 Ended |
| T07 | 第一次提交抛错、连续两次 GPU 忙、末帧确认迟到 | 分开运行。异常释放一次，暂忙不重复计交付，末帧确认前绝不结束 |
| T08 | 最小化 10 秒、恢复、关闭、迟到回调、重新打开 | 按冻结策略恢复，旧会话不影响新会话，取消不死锁 |
| T09 | 同一受控样本连续打开和释放 20 轮，交替正常结束和队满取消 | 每轮终态唯一、引用归零、文件可再次打开，内存与句柄趋势可查 |

优先用受控事件确认已到达竞争点，再触发下一动作。超时只用作防挂起保护，超时报告当前阶段、最后进度与在手引用。将数值测试和真实设备用例分开，普通测试无需音频设备或可见桌面。

<a id="render"></a>

## 11. M8.3 真实帧呈现与后台工具

### 11.1 Sandbox 参数

参数由 [M8Arguments](../../Banned.Video.Sandbox/Utils/M8Arguments.cs) 校验。保留无参数启动和旧自检语义，普通 NUnit 不启动窗口。解析错误必须直接失败，禁止退回默认窗口。

| 参数 | 行为 |
| --- | --- |
| `--m8-mode=decode` | 只读完整视频，输出有效像素哈希与元数据，不初始化 Avalonia、Vulkan 或音频设备 |
| `--m8-mode=readback` | 驱动真实离屏目标，按指定帧顺序单步提交并等待复制，用于核对画面，不用于推断实时性能 |
| `--m8-mode=window` | 显式打开无声验收窗口，使用真实单调时钟。记录实际合成路径，不能以直出代替合成 |
| `--m8-input=<本地文件>`、`--m8-report=<新报告路径>` | 必填，支持带空格路径。拒绝路径冲突、重复开关、未知模式、与旧自检混用及报告覆盖。任意 M8 参数都须进入专用校验 |
| `--m8-timeout=<毫秒>` | 三种模式均可用，1000～3600000，默认 120000 |
| `--m8-size=1280x720`、`--m8-expect=<标识>` | 仅 readback。尺寸各为 64～8192 的偶数。受控样本 s01、s03a、s03c、s06a、s06b 须用默认 1280×720。`none` 仅做通用检查 |
| `--m8-dither=off`、`--m8-deband=off` | 仅 readback，分别接受 on 或 off |
| `--m8-screen=2560x1600@150%`、`--m8-force-readback` | 仅 window。按实际显示器选屏，强制回读开关不带值 |
| `--m8-expect-shared` | 仅 window，无值。要求至少交付一帧共享纹理且回读交付为零。与 `--m8-force-readback` 互斥 |
| `--m8-pixel-evidence` | 仅 window，无值。启用真实窗口的画面、UI 叠加与裁剪取证场景，按前台专项执行 |

退出码  0 代表该任务完整执行，1 代表处理或验证失败，2 代表参数或环境不满足。取消和超时必须非零。报告写入失败也必须非零。单个文件处理成功仍须按样本清单比对。报告用 AOT 兼容的源生成 JSON 或手写 Utf8JsonWriter，禁止反射序列化。对短片可保留逐帧记录，长片用汇总及有界最近事件，避免内存随时长增长。

### 11.2 回读顺序与画面校验

1. 在独立渲染线程创建引擎，附着正尺寸离屏目标。记录实际适配器和验证层状态。单步模式先只允许一帧在途，使复制结果与提交序号一一对应。
2. 先尝试 TryCopyReadbackFrame 消费已完成帧，再提交下一帧并调用 RenderReadbackFrame。提交成功后等待复制，未就绪时保留帧号，不重新提交。读取失败与设备不可用分别处理。末帧之后继续取回结果，再等待 DetachReadbackTargetAsync 完成。
3. 目标为自顶向下 BGRA8888，校验行距和缓冲区，再按实际行距取样。独立检查 B/R 顺序、透明度、黑边和中心色块。增加有填充行距用例，确认行尾未被覆盖。不把 YUV 原始码值直接与显示 RGB 作比较。
4. S01 比对每个角标，S03 比对至少暗、中、亮三档及有色区域，S06 检查两侧边界。预先写明参考输入、目标传输函数、峰值、采样坐标和预期输出。用独立标量计算或预先核对的常量表，禁止直接调用被测着色器生成期望值。超差时保留该帧局部数值、参数和帧号，不自动放宽 §5 阈值。
5. SAR 在宿主布局与离屏绘制中应用相同显示矩形算法。先定位现有按源宽高拟合的位置，必要时沿内部路径传显示比例，默认 1:1。不得篡改帧描述符的存储宽度、行距或通过预拉伸源图伪造结果。用实际输出定位边界，不能只测矩形计算函数。
6. 实时窗口分别观察帧送入、GPU 接受和宿主交付。合成回读可能滞后一帧，历史帧重绘也可能增加计数。按会话和提交序号关联，必要时补内部诊断，禁止用帧计数大于零证明末帧交付。最终可见像素只在前台专项下结论。

### 11.3 诊断与性能

- 报告头至少含运行编号、配置、RID、样本 SHA-256、模式、实际库版本、视频轨、时间基、像素格式、色彩来源和目标尺寸。缺失能力写明原因。
- 分别记录视频包、非目标包、解码帧、排空输出帧、入队、迟到跳过、拒帧、唯一提交、实际交付、回读、重复绘制、峰值队深和剩余引用。排空输出是解码帧的子集。自然结束时每个解码帧必须有唯一去向；取消时另计清理丢弃。重绘不增加唯一交付数。
- 控制样本单步模式要求无跳帧、无拒帧、帧号连续、末帧匹配。实时模式报告迟到分布和跳帧原因。不得用顺利到达 EOF 掩盖只显示一帧的故障。
- 稳态测量覆盖取帧、提交和对应渲染调用，分别记录预热、尺寸重建和稳定区间。不要把每帧记录序列化、字符串格式化或截图放在渲染热路径。后台生产者分配与 GPU 读回开销另列。性能专项记录硬件、媒体规格、时长和竞争负载，功能失败不能以机器繁忙直接豁免。

<a id="runbook"></a>

## 12. M8.4～6 执行、复验与交接

### 12.1 本地命令

从仓库根执行。开工先用 git status --short、git diff --stat 和未跟踪文件清单识别已有工作。基线失败与新增失败分列。每条原生命令结束后检查 $LASTEXITCODE，失败时先看首个实际错误。项目结构变化后重新构建，不用旧二进制跑验收。

```powershell
dotnet --info
dotnet workload list
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.slnx -c Debug --no-build
```

增量开发时按实际测试类名筛选，确认发现的测试数大于零。保留既有 FFmpegProbeTests、VulkanReadbackTests 与所有合成帧回归。完成后重新跑全量 Debug 和 Release。以下示例依赖 §8 的变量及 §11 的参数。五组受控样本取自 Debug NUnit 输出目录。

```powershell
dotnet build Banned.Video.slnx -c Release
dotnet test Banned.Video.slnx -c Release --no-build
foreach ($name in 'v','av','long','vfr') {
    dotnet run --project Banned.Video.Sandbox -c Release --no-build -- --m8-mode=decode "--m8-input=$media/$name.mkv" "--m8-report=$run/$name.decode.json"
    if ($LASTEXITCODE -ne 0) { throw "Decode failed for $name" }
}
$samples = Join-Path $PWD 'Banned.Video.Tests/bin/Debug/net10.0/m8-media'
$cases = [ordered]@{ s01='s01/s01.y4m'; s03a='s03/s03a.mkv'; s03c='s03/s03c.mkv'; s06a='s06/sar.mkv'; s06b='s06/square.mkv'; none='s02/long.mkv' }
foreach ($id in $cases.Keys) {
    dotnet run --project Banned.Video.Sandbox -c Release --no-build -- --m8-mode=readback "--m8-input=$samples/$($cases[$id])" "--m8-report=$run/$id.readback.json" "--m8-expect=$id" --m8-size=1280x720 --m8-dither=off --m8-deband=off --m8-timeout=30000
    if ($LASTEXITCODE -ne 0) { throw "Readback failed for $id" }
}
dotnet publish Banned.Video.Sandbox -c Release -r win-x64 -p:PublishAot=true -o "$run/aot"
```

先比较前三份报告的归零 PTS、逐帧有效像素哈希和结束点，再核对 VFR。另核对 S05 排空和 S03 静态元数据。NativeAOT 要直接运行发布目录下的 Banned.Video.Sandbox.exe，重复 decode 和 readback，核对实际加载的原生库。构建成功不能替代运行。Windows GUI 子系统程序从 PowerShell 启动时显式等待退出并核对进程退出码和新报告。

### 12.2 设备和前台窗口

- 后台组完成后先汇报可独立复核的结果。提前列明需要的屏幕、预计用时、窗口数量、是否影响焦点和需要避免的操作。将需配合的项目合并安排，不在用户打游戏时自行启动取证。未获前台配合时先完成所有互不依赖的后台工作。
- 真实窗口使用 §11 的 window 模式，例如将 §12.1 的运行参数换成 `--m8-mode=window "--m8-input=$media/av.mkv" "--m8-report=$run/window.json" --m8-screen=2560x1600@150% --m8-timeout=15000`。第二轮追加 `--m8-force-readback` 并换新报告路径。分别验正常结束、播放中关闭、最小化后恢复和切屏。记录实际共享路径和强制回读路径，确认 UI 可响应，退出后没有残留播放任务。不要自动操作其他软件或更改显示设置。
- 前台专项单独运行原有 `--selftest=<新报告路径>`，选屏参数按本机当次环境确认。按 [M7 验收记录](M7-CrossPlatformComposition.md) 核对原有后端专项与独立消费者。旧报告的屏幕坐标、版本号和通过数不能直接复用。仅用真实窗口静止标记帧进行像素取证，保存受影响项原始结果，复验另写报告。
- M8 全程不使用扬声器、麦克风和系统回环录音。并行播放或游戏由用户自行进行，记录是否真实观察到并行环境。仅凭自动测试成功不能宣称已完成用户侧共存实测。

### 12.3 包、Android 与其他平台

沿用 [Test-Packages.ps1](../../Banned.Video.Consumer/Test-Packages.ps1)，先阅读脚本的目标、输入和本机前置条件。以下仅为本地预览包回归，不上传、发布或切换系统环境。每次变更打包输入后使用新版本，检查脚本退出和 summary.json。

```powershell
$version = "0.1.0-m8.$runId"
foreach ($target in 'Pack','Portable','Windows','NativeAOT','Android') {
    ./Banned.Video.Consumer/Test-Packages.ps1 $target $version
}
```

- 当前脚本输出在 `artifacts/m7/<版本>/`，报告记录实际路径。先检查脚本对预览版本、包集合与依赖的断言。保持消费者仅直接引用 Avalonia 入口。核对 Portable、Windows、NativeAOT 的资产、原生库和首帧探测。区分旧消费者首帧通过与 M8 持续解码通过。
- Android 先核对 workload、ANDROID_HOME、JAVA_HOME、ARM64、原生库、对齐与声明，再核对装入的 M8 代码和样本。具备设备及授权时跑短片持续解码、显示进度、后台恢复和关闭重开，记录设备、系统、呈现路径、峰值队列和退出结果。仅打包时明确未实测。Linux 和 Apple 按总计划记录交叉编译、实际运行与缺口。
- 不得通过跳过依赖检查、复制开发机 DLL 到发布目录、移除旧测试或忽略警告取得通过。若测试预期确有问题，先给出独立依据和反例，再修正测试，并保留原来要防止的回归。

#### Android 持续播放专项

使用独立的 `Banned.Video.Sandbox.Android` 工程和应用 ID `org.banned.video.m8sandbox`。通过项目引用接入 Playback、Avalonia 和 Vulkan，保留原有单包消费者。构建属性 `M8Sample` 指向本地生成的 MKV，打包为应用资产。取样和日志只涉及测试应用，不需要访问设备媒体库。用带音轨的动态画面验证静音视频播放。

1. 在 APK 中核对样本哈希、原生库及声明。安装后检查 `BannedM8` 日志，确认帧进度持续变化、实际交付路径、末帧确认及资源释放。允许实时时钟按规则跳帧，单独记录数量。
2. 播放中回到桌面，确认旧会话取消并排空。返回前台后新会话从头播放，旧会话不得继续交付。再关闭重开，验证可再次到达末帧。记录峰值队深、剩余引用和故障。
3. 这些结果只覆盖工程引用的测试宿主。APK 对齐检查、4 KB 页设备和 16 KB 页设备分别记录。

在已配置 Android workload、SDK、JDK 和 `glslc` 的 PowerShell 进程中从仓库根执行。RID 只由宿主指定，避免给引用的通用类库强加 Android 运行时。

```powershell
$run = (New-Item -ItemType Directory "artifacts/m8/android-$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())").FullName
ffmpeg -v error -f lavfi -i testsrc2=size=480x270:rate=5 -f lavfi -i sine=frequency=440:sample_rate=16000 -t 12 -c:v ffv1 -pix_fmt yuv420p -color_range tv -colorspace bt709 -color_trc bt709 -color_primaries bt709 -c:a pcm_s16le "$run/sample.mkv"
if ($LASTEXITCODE) { throw 'Sample generation failed' }
$project = 'Banned.Video.Sandbox.Android/Banned.Video.Sandbox.Android.csproj'
$options = @("-p:ArtifactsPath=$run/build", "-p:M8Sample=$run/sample.mkv", "-p:Configuration=Release",
             "-p:AndroidSdkDirectory=$env:ANDROID_HOME", "-p:JavaSdkDirectory=$env:JAVA_HOME")
dotnet restore $project @options
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet publish $project @options --no-restore -o "$run/output"
```

使用指定设备安装 `output/*-Signed.apk`，启动 Video M8。通过 `adb -s <设备> logcat -d -s BannedM8:I '*:S'` 按进程和会话分组核对 `Progress`、`Terminal` 和 `Drained`。正常结束要求末帧 59 已确认、队列及引用归零、终态通知一次且无故障，最后确认呈现目标已分离和引擎已释放。

### 12.4 续跑和最终交接

每完成一组就记录结果，避免长任务上下文丢失。只在本轮 artifacts/m8 目录下保留运行记录，沿用 §6 清单，不另建平行计划。建议一行一项，包含阶段、输入哈希、命令、构建配置、退出码、结果、证据相对路径与下一步。结果分为通过、失败、受干扰待复验、未运行，另注明环境阻塞原因。

续跑先核对当前差异、样本哈希和上次失败现场。仅在代码、构建产物和输入匹配时复用证据。先重现失败，修复后跑受影响用例，再跑相关全量回归。缺少外部资源时继续独立任务，不重复执行相同的失败命令消耗时间。

交接时逐项回答以下问题。

1. 哪些源码和测试有变动，真实媒体从文件到画面的实际调用链是什么？
2. 哪些样本完成逐帧比对，B 帧尾部、VFR、SAR、HDR、取消和重复释放各有什么证据？
3. 哪些结果来自模拟时钟、真实 FFmpeg、真实 GPU、桌面窗口、NativeAOT 或 Android 真机？哪些只完成了构建？
4. 有没有异常、遗漏、待复验或需要用户配合的动作？下一次从哪条命令或哪个用例继续？
5. 核对 git diff --check、所有修改和新增文件。仅在总计划要求的必验项通过后勾选对应阶段。未满足条件时保持 M8 未完成，禁止提前归档或自行提交。
