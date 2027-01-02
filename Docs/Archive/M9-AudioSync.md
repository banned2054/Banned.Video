# M9　音频解码、输出与音画同步

**2027-01-02 主线验收通过并归档（平台与专项补验见 [PLAN.md §5](../../PLAN.md#deferred)）。** M8.5 主线已完成，共享合成与 CpuReadback 均纳入回归。目标是让 M8 本地视频在正常速度下有声播放，视频跟随实际音频进度。队列与测量门槛为初值，调整时保留依据。

依据为 [总计划](../../PLAN.md)、[M7 音频选型](M7-CrossPlatformComposition.md)、[M8 调度与验收](M8-VideoDecoding.md)。[M10](../M10-PlaybackControls.md) 负责用户命令和公开入口。M9 需要内部暂停、重建与排空能力，保持沙盒可独立验证，不提前冻结公开 API。

## 1. 执行顺序

按表中依赖顺序推进核心 12 个 Batch（9.01–9.12）及后续生产接线/优化批次（9.13–9.16），每批新增与删除合计 ≤ 1,000 行，含文档和测试。每批独立回归，后台离线、真实设备、前台专项分开取证，未运行项不得推定通过。

| Batch | 成果与进入下一批的条件 |
| --- | --- |
| 9.01 | 内部契约与纯托管模拟设备，验证部分写入、位置、取消和代次隔离 |
| 9.02 | 有界 PCM 缓冲与增益，验证环绕、静音和欠载补零 |
| 9.03 | WASAPI Shared 探针，区分写入、取走、播放位置与误差 |
| 9.04 | swresample 真实导出、转换及释放实证 |
| 9.05 | 提取单一解复用路径，M8 视频回归 |
| 9.06 | 音频解码与时间戳，核对声道、样本数和首尾 |
| 9.07 | 双流有界生产，验证单侧突发、停滞诊断和取消 |
| 9.08 | 音频媒体时钟，验证位置映射、欠载和漂移 |
| 9.09 | 视频调度接入，验证起播偏移、迟到及末帧确认 |
| 9.10 | 双轨会话与恢复，验证不同轨长、唯一终态与有限重放 |
| 9.11 | 平台路由及中断，验证旧回调隔离与恢复意图 |
| 9.12 | 集成验收，按 §7 汇总实机、包体积和分平台证据 |

## 2. 模块与内部接口

```text
本地文件 → 单一解复用器 ┬→ 视频包 → 视频解码 → 有界帧队列 → PlaybackCore.Tick → 渲染器
                        └→ 音频包 → 音频解码 → 重采样 → PCM 环形缓冲 → 输出设备
                                               播放位置映射 ← 设备位置与单调时间戳
                                                       ↓
                                             同一媒体时钟驱动视频
```

| 归属 | 拟定职责与改动位置 |
| --- | --- |
| Banned.Video.FFmpeg | 从 [MediaVideoReader](../../Banned.Video.FFmpeg/Services/MediaVideoReader.cs) 提取共同的打开、选流、读包、取消和清理路径。保留 M8 视频入口，新增双流适配。复用已绑定的 swresample 版本，逐项核对所需函数与各 RID 资产 |
| Banned.Video.Playback | 在 [VideoPlaybackSession](../../Banned.Video.Playback/Services/VideoPlaybackSession.cs) 外围协调双流。沿用 [PlaybackCore](../../Banned.Video.Playback/Services/PlaybackCore.cs) 的视频提交与确认。调度核心仅接触可注入的帧、设备和时钟契约，不引入 UI、FFmpeg 原生指针或 GPU 类型 |
| 音频输出适配 | 模拟设备与 Windows 直连 WASAPI Shared 分离，限制为 PCM 输出与设备管理，原生侧消费预分配缓冲。托管侧批量写入和读取快照。单独核算原生资产，不提前决定新增公开包 |
| Avalonia 与沙盒 | 转发生命周期和测试输入，显示采样后的诊断。设备时钟不依赖 UI 定时器或视频呈现回调，音频不经过渲染引擎 |
| Core、Vulkan | 保持整帧提交契约。共享合成与 CpuReadback 分别回归，音频测量独立于呈现路径 |

Core 零图形 API、UI、FFmpeg 依赖。Playback 引用 Core 与 FFmpeg，仅通过托管适配接入，零 UI、GPU 和 FFmpeg 指针。FFmpeg 不反向引用 Playback。Avalonia 引用 Core、Vulkan、FFmpeg，未引用 Playback，由桌面和 Android Sandbox 驱动内部会话。

每个文件仅一个 demux 所有者。视频单轨与双轨、离线验证与真实播放共享生产管线，仅替换下游消费者。原生帧在 FFmpeg 层内结算，托管 PCM 块由接收方独占，写入同步复制已接收部分，完成、取消或异常时由所有者释放。

### 内部接口

- `AudioFormat` 包含采样率、声道数、独立于 FFmpeg 的声道布局、样本类型和交错方式。布局须与声道数一致，只有单声道和立体声可省略布局。下文一帧 PCM 指同一时刻所有声道的样本，所有计数都注明采样率。
- `AudioBlock` 携带代次、首帧媒体时间、有效帧数、格式和缓冲所有权。写入返回实际接收帧数，剩余部分仍归调用方，释放或取消后不得重用旧引用。
- `IAudioOutput` 提供打开并返回协商格式、批量尝试写入、开始、暂停、丢弃、自然排空、位置快照和异步关闭。停止并清空与自然播完分开，打开与排空可取消，关闭须等待回调退出。
- `AudioPositionSnapshot` 返回设备代次、位置单位与频率、位置采样的单调时间、有效性、计数来源、延迟估计及欠载量。明确位置是否已经扣除下游延迟。
- `AudioMediaClock` 将位置快照映射到媒体时间。保留 [IPlaybackClock](../../Banned.Video.Playback/Services/PlaybackContracts.cs) 的单调时间用于超时和测量，媒体时间可暂停、重锚。禁止把绝对 PTS 直接代入仍会减起点的旧调度逻辑。

## 3. 先解决输出和位置测量

1. 用相同的短脉冲、左右声道交替音和静音段驱动模拟设备与原生探针。记录请求及协商格式、缓冲周期、回调帧数、写入量、消费量、位置和设备重开次数。
2. 后台仅用纯托管模拟设备。Windows 直连 WASAPI Shared，位置取自同一输出流，禁止用写入量、回调计数或另一条流替代。M7 的 miniaudio 暂缓为跨平台候选。因 AGENTS.md §4 禁止在 Sandbox 使用 unsafe，Windows COM 采用零 unsafe 的 DllImport、显式 nint 虚表及缓存委托，按依赖逆序释放接口，不依赖动态 COM 封送。
3. 区分设备时间戳、校准估计和不可用三种可信度。估计必须列出计入的应用队列、设备缓冲、采样时点及实测误差。无法界定误差时保留降级诊断，不宣称精确同步。
4. 实时线程只取 PCM、施加预先准备的增益变化、补零和更新原子计数。禁止分配、阻塞锁、文件访问、解码、日志、调用 UI 和逐帧回调托管代码。关闭时先停止回调并确认退出，再释放环形缓冲。
5. 记录原生库来源、版本、构建开关、许可材料和替换办法。对照 M8 分 RID 比较压缩包、去符号安装体积、重复库和启动工作集，验证裁剪及 AOT 后真实调用与释放。

## 4. 从文件到 PCM

- **Batch 9.04 硬门槛**。沿用 FFmpeg.AutoGen（Abstractions 与 Bindings.DynamicallyLinked）9.0.1.1、DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.* 9.0.2.1800，swresample 预期 ABI 主版本 7。按 RID 核对实际加载库版本和所需导出，执行已知 PCM 转换、冲洗和释放，核对样本与帧数。仅绑定编译通过不得放行对应平台。
- **选流**。沿用 M8 视频规则。音频优先可解码的默认音轨，再按流索引试选，记录排除理由。无音轨时输出初始化次数为零。存在音轨却无法解码、设备打开失败和用户静音分别上报。建议有声文件默认显式报错，允许测试模式选择无声继续。纯音频文件沿用 M8 无视频结果，是否支持独立音频播放另行决策。
- **解复用**。一个读包所有者按流分派，每个解码上下文串行使用。发送遇到 EAGAIN 时先取帧再重送同一包。取消、中断、切代和异常路径逐包归还引用。EOF 依次排空两个解码器、重采样延迟和设备缓冲。
- **背压**。视频先沿用 M8 的 4 帧容量。PCM 初值为 200 ms 容量、80 ms 起播、40 ms 低水位，按实际设备周期和短文件长度修正。每轨压缩包队列初限 256 包、16 MiB、2 秒，任一触顶即背压，时长未知仍受包数和字节约束。单包超界或两轨互等无法推进时返回停滞错误，附轨号、三项水位和最后进度，不无限缓存、不静默丢音频包。视频端阻塞时仍允许音频补给，必要时跳过已过期的解码视频帧，不能任意丢参考包。极端交错触顶时明确记录停滞并可取消，避免等待尚未读到的另一轨导致死锁。用单侧长突发样本检验。
- **格式转换**。优先以交错浮点 PCM 作为内部候选，输出以协商值为准。覆盖 planar、整数、浮点、单声道、立体声和多声道降混。按声道布局验证映射与峰值。5.1 Side 与 5.1 Back 须显式区分，设备拒写与协商布局不符的 PCM，转换端先按目标布局重排，避免重复转换。依据重采样器延迟计算容量，以实际产出帧数推进时间。格式突变先结算旧段，再重建转换器。
- **有效样本**。核对编码器预留、尾部填充、解码器已处理的跳过信息，避免二次裁剪。保留负起始时间和首个有效 PTS。以有理数换算并累计样本数，禁止每块独立取整累积误差。

## 5. 共同时间线与视频调度

### 建立锚点

统一使用 TimeSpan ticks 表示媒体时间。按容器有效起点与两轨首个有效时间确定共同原点，保留原始时间以便回查。首段时间戳缺失时用已知流起点或连续样本数推算并标注。共同原点注入 PlaybackTimeline，禁止两轨分别归零或视频再次减首帧时间。内部新增媒体时间源驱动到期判断，IPlaybackClock 保持单调，仅负责超时、测量和无音轨兼容。双轨会话统一协调终态，视频完成仅表示该轨完成。无音轨保持 M8 原点和结束行为。

例如视频从 0 开始，音频从 250 ms 开始，在 48 kHz 下前置 12,000 帧有时间意义的静音。音频先开始时按时出声，视频保持背景直到其首帧到期。长间隙分块生成，不按整个间隙分配内存。

### 从设备位置计算媒体时间

为每段实际提交的输出保存设备起点、输出帧数、对应媒体起点和有效媒体时长。设备位置先用报告频率转换为同一输出帧坐标，再查所属段。连续正常段在 1× 下可用下式核对。

```text
媒体时间 = 段起始 PTS + (设备已播放帧位置 − 段起始帧位置) / 输出采样率
视频偏差 = 视频帧 PTS − 当前媒体时间
```

以秒表示上式。设备若已提供播放位置，不再扣一次排队延迟。两次位置采样间只在设备运行且数据有效时做有界插值，不越过已知可播放尾端。相同代次内过滤微小倒退，设备计数复位、跳变或长时间无有效采样时停止外推，记录原因并重锚。

| 场景 | 媒体时钟与动作 |
| --- | --- |
| 起播 | 视频首帧可调度、音频够预缓冲或已到短文件尾端后启动。位置尚未有效时保持起点，等待有超时 |
| 视频提前或迟到 | 提前则保持上一帧，多帧到期只交最新到期帧。保留 M8 的暂忙、拒帧和末帧确认，记录调度误差与实际呈现延迟 |
| 预期静音、静音键 | 时间照常推进。音量归零不关闭设备，不切换主时钟 |
| 欠载补零 | 标记无媒体内容的设备区段，播放头经过该段时冻结对应媒体时间。持续欠载进入再缓冲，恢复后从有效段续接，不把补零算入内容 |
| 时间戳缺口或重叠 | 依据样本边界填预期静音或裁掉重复样本。大幅不连续单独记录并重建锚点，不生成无界静音 |
| 无音轨、音频先结束 | 无音轨沿用 M8 单调时钟。音频实际播完后从最后媒体位置平滑交给单调时钟，继续视频 |
| 视频先结束 | 确认并保留末帧，继续输出剩余音频。两轨有效终点均到达、设备有效尾样本已播放、视频交付已确认后仅发一次 Ended |

音频优先，先通过视频等待和跳帧消化调度偏差。记录长期漂移后再决定是否需要额外补偿。M10 变速时按每段实际媒体时长映射，避免重复乘速率。

## 6. 音量、设备与中断

- 建议应用音量 0～1，静音独立保存，解除静音恢复当前音量。对突变做短增益渐变，检查削波和爆音。禁止修改系统音量、默认设备或其他会话。
- 分离用户播放意图、宿主可见性、系统许可和设备就绪状态。暂停时冻结媒体位置并保留未播放内容或从同位置重建。恢复要求所有阻塞原因清除，且用户仍要求播放。
- 路由变化时记录最后可信播放位置，停止送入，隔离旧设备回调，关闭后重新协商格式。每次重开递增设备代次，拒绝旧代写入、快照和排空结果。以最后可信位置为起点保留有限 PCM 重放窗口（初限 2 秒，含未播部分），仅在位置可信、窗口覆盖且格式可转换时重放，超窗显式报不可恢复，不提前实现 M10 完整 seek，重建映射和预缓冲。默认设备迁移与指定设备消失分别记录，重试有上限，失败向会话返回可诊断错误。
- 以下为各平台待验范围。Android 评估 AAudio，验证音频焦点、短暂丢失、永久丢失、耳机拔出和后台恢复。Windows 验证默认设备变化、设备失效和共享模式共存。Linux 验证 PulseAudio / ALSA 路由，Apple 两端分别记录 Core Audio 和 iOS 会话中断。蓝牙延迟单列。

## 7. 验证与交付

遵守 [验收隔离约定](../../PLAN.md#acceptance-isolation)。默认后台不打开设备。真实输出提前说明设备与时长，听感、回环、切换设备和前台画面确认方便后单独进行。

- [x] **离线数据**。自制带帧号和同步闪白、脉冲的样本。覆盖 44.1/48 kHz、PCM 与压缩音频、声道交换、正负 250 ms 起始差、无音轨、极短文件、VFR、两种尾长、损坏包和取消。无损基准逐样本核对，重采样核对冲激位置、总帧数和容差，压缩样本按有效区间和能量核对。（核心自制样本与离线用例已通过，含 9.16a 补齐；55 ms 长音频尾帧保持等真机补验转 [PLAN.md §5](../../PLAN.md#deferred)）
- [x] **模拟设备**。注入不规则回调、位置抖动、计数归零、时钟快慢、连续欠载、阻塞与中断。模拟至少 30 分钟，检查已知锚点误差、无累计漂移、缓冲上限、无死锁、资源归零和恰好一次终态。无音轨重跑 M8 末帧与时序用例。（30 分钟模拟长跑、20 轮取消、无音轨、两种尾长与路由注入已通过）
- [ ] **同步测量**。在相同时间基准记录可见闪白和对应脉冲，计算画面出现时间减声音出现时间，正值表示画面晚。记录测量工具、时间分辨率、校准误差、有效样本数、中位数、绝对偏差 P95、最大值和首尾漂移。只采集软件回调时仅报告调度误差。系统混音不能单独证明本应用声画同步。（仅软件调度偏差已采集；外部光学/声学物理同步仪测转 [PLAN.md §5](../../PLAN.md#deferred)）
- [ ] **拟定门槛**。无阻塞模拟下到期提交误差不超过一个调度周期加时钟量化误差。稳定有线输出先以 30 分钟、每 5 秒一次标记、绝对偏差 P95 ≤ 50 ms、首末各一分钟偏差中位数之差绝对值 ≤ 20 ms 为目标。起播、恢复、欠载和蓝牙分组报告，记录所有异常点。测量精度不足时标记待验。（离线模拟满足模拟门槛；稳定有线 30 分钟外部实测门槛保留待验，转 [PLAN.md §5](../../PLAN.md#deferred)）
- [x] **集成**。Windows Debug、Release、NativeAOT 实机，Android ARM64 打包检查与可用真机验证。两种呈现路径对比音频欠载、掉帧、资源与热路径分配。重复打开、取消和销毁至少 20 轮，验证设备关闭、回调退出与帧引用归零。（Windows Debug/Release/NativeAOT 三产物短跑与 Android ARM64 打包 + Xperia 1 双轨自然结束已通过；23 min+ 完整片长、Android 中断/多机型 HAL 与 Linux/macOS/iOS 转 [PLAN.md §5](../../PLAN.md#deferred)）
- [x] **交接 M10**。记录可暂停位置、设备清空与自然排空、时钟代次、最后有效样本、可恢复错误及不可取消区间。将结果、样本哈希、构建标识、设备和日志路径补入本文件，按总计划分别记录各平台证据并归档。（契约已交接，Batch 10.1a 纯托管状态机已落地 `05edb7a`、`8dc7cb1`）

### 统一命令与证据矩阵

~~~powershell
# D
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.Tests/Banned.Video.Tests.csproj -c Debug --no-build
# R
dotnet build Banned.Video.slnx -c Release
dotnet test Banned.Video.Tests/Banned.Video.Tests.csproj -c Release --no-build
# N
dotnet publish Banned.Video.Sandbox -c Release -r win-x64 -p:PublishAot=true
# A
dotnet publish Banned.Video.Sandbox.Android -c Release -r android-arm64
~~~

记录退出码、警告、失败和跳过项。模拟或 Windows 构建通过均不能单独关闭 M9，仍须满足总计划 §1.1 的通用回归、Windows 实机和 Android ARM64 打包必验项。

| 证据 | 当前状态 |
| --- | --- |
| D / R 全量 | Windows x64，.NET SDK 11.0.101。Debug（@ `e4b5469`）：构建退出 0，0 警告、0 错误；NUnit 退出 0，**1937/1937** 通过（0 失败、0 跳过，1 m 36 s）。Release（@ `e4b5469`）：构建退出 0，0 警告、0 错误；NUnit 退出 0，**1937/1937** 通过（0 失败、0 跳过，1 m 25 s）。 |
| N 发布 | `win-x64` NativeAOT 发布（@ `e4b5469`）退出 0，0 AOT 警告，包含原生代码生成。 |
| 双流解码与模拟设备 | [M9IntegrationTests](../../Banned.Video.Tests/M9IntegrationTests.cs) 与离线双轨/路由/连续性单测全部通过（含 20 轮取消、无音轨、两种尾长、30 分钟软件调度测量、路由恢复与 9.16a P2 回归）。 |
| Windows 实机真实媒体（`--m9-play`） | 30 s 有声/静音、无音轨与异常长帧、9.14a 8 ms 节拍、9.14b 回归（9 份 Release 报告）及 `@ e4b5469` **Debug（含 Vulkan Validation `True / 0 Error / 0 Warning`）、Release 与 NativeAOT** 三产物 30 s 有声实测（共 12 份报告，详见下节，均为**软件调度偏差**，非外部光学/声学仪测）：**11 份退出 0，1 份负向用例 `video-only-hold-123231.json` 按预期退出 1**；完整片长（23 min+）、55 ms 长尾保持及物理热切设备待验。 |
| Android ARM64 包、ABI 与依赖 | 已通过 `D:\Program Files\Android\Sdk`（`platforms;android-36` `android.jar` SHA-256 `D9EB9DA824D9E247A352F570F01E1169E725B2954BCA9E283A71786C59B59F9A`、`build-tools;36.0.0`、`platform-tools` r37.0.3）+ Microsoft OpenJDK 21（`jdk-21.0.13.103-hotspot`）完成 `net10.0-android` Release ARM64 **完整打包并签名**（64/64 AOT 程序集、仅 `arm64-v8a`、含 7 个 FFmpeg LGPLv3 `.so` 库与 `Notices/`，`apksigner verify`、`zipalign -c 4` 及 **`zipalign -c -P 16 4`（16 KB 页对齐，仅证明 APK 对应对齐检查通过，不能推导 16 KB 页真机兼容性）**均退出 `0`；最新 APK `93,872,549` 字节，SHA-256 `03E3522477F8AC3D875D714619F3BFA3EBAA74EF02E042308F088D3C45BA834C`）。 |
| Android 真机输出与中断恢复 | 已部署到 **Sony Xperia 1 (`J9110`, Android 11 / API 30, `arm64-v8a`, `Adreno 640`, OpenGL ES 3.2)** 实测通过默认纯视频回归与 `audio=true` 双轨自然结束（见下节）；真机焦点/来电/耳机拔出中断与多机型 HAL 回归仍待补验。 |
| Linux、macOS、iOS | 音频输出、路由、中断及平台包均待验。 |

### Batch 9.13–9.16 实机与接线证据

以下 12 份 Windows `--m9-play` 报告位于未跟踪本地目录 `artifacts/m9-913/`、`artifacts/m9-914a/`、`artifacts/m9-914b/`（9 份 Release）与 `artifacts/m9-win-postfix/`（`@ e4b5469` Debug / Release / NativeAOT 各 1 份）；偏差均为**软件调度偏差**，定义与 `M9Window.cs` / 报告 JSON `sync.definition` 一致：`audioMediaTimeMs - videoTargetMediaTimeMs`（正值表示视频晚），不包含外部光学/声学仪器实测；30 s 短跑因首末 1 分钟窗口重叠，`drift=0` 不能证明长期无漂移。

- **Fix C 有声与边界验证（`artifacts/m9-913/`）**：
  - `diary-30s-audible-fixc-135315.json`（《异国日记 E03.mkv》，185 MB，HEVC Main 10 1080p23.976 + AAC 44.1 kHz 立体声 `fltp`，30 s 有声 `GpuShared`）：退出 `0`、`DurationLimit`、`720/720`、`0` 跳帧/拒帧/欠载、`reanch=0`、`ins=0`、`skpOv=0`、`maxRes=2.0204 ms`、`med=+44 ms`、`absP95=60 ms`、`max=63.125 ms`、`drift=0 ms`、`fade=Applied`、`ndelta=0`；用户实听确认无爆音、无退出闪烁。
  - `kaguya-dialogue-30s-audible-postfix-132636.json`（`kaguya-dialogue-clip.mkv`，H.264 8-bit 1080p23.976 + E-AC-3 48 kHz `5.1(side)`，30 s 有声 `GpuShared`）：退出 `0`、`DurationLimit`、`715/715`、`skip=4`、`0` 拒帧/欠载、`med=+43 ms`、`absP95=60 ms`、`max=186.0208 ms`、`drift=0 ms`、`fade=Applied`、`ndelta=0`；用户确认画面与人声正常。
  - `video-only-sample-123238.json`（无音轨 `sample.mkv`）：退出 `0`、`NaturalEnd`、`open=0`、`529/529`、`skip=11`、`ndelta=0`。
  - `video-only-hold-123231.json`（异常长帧 `hold.mkv`）：预期退出 `1`、`Faulted`、`open=0`、`ndelta=0`。
- **9.14a 8 ms 节拍实测（30 s 静音，`artifacts/m9-914a/`；4 份报告仅直接支持 8 ms 配置下两种呈现路径对照，未在同批单独跑 16 ms 基线做严格因果隔离）**：
  - `diary-shared-30s-160359.json`（`GpuShared`）：退出 `0`、`720/720`、`0` 跳/欠/重锚、`med=+23 ms`、`absP95=32 ms`、`max=37.5833 ms`、`drift=0 ms`、`rtgP95=21 ms`、`ndelta=0`。
  - `diary-readback-30s-160359.json`（`CpuReadback`）：退出 `0`、`720/720`、`0` 跳/欠/重锚、`med=+23 ms`、`absP95=33 ms`、`max=40.2708 ms`、`drift=0 ms`、`rtgP95=21 ms`、`ndelta=0`。
  - `kaguya-shared-30s-160359.json`（`GpuShared`）：退出 `0`、`719/719`、`0` 跳/欠/重锚、`ins=528`、`med=+22 ms`、`absP95=32 ms`、`max=36.625 ms`、`drift=0 ms`、`rtgP95=21 ms`、`ndelta=0`。
  - `kaguya-readback-30s-160359.json`（`CpuReadback`）：退出 `0`、`719/719`、`0` 跳/欠/重锚、`ins=528`、`med=+24 ms`、`absP95=34 ms`、`max=48.6666 ms`、`drift=0 ms`、`rtgP95=21 ms`、`ndelta=0`。
- **9.14b 路由恢复接入回归（`artifacts/m9-914b/`；`routeRecoveryCount=0` 仅证明接线后的正常播放回归，实际路由恢复由离线注入单测验证）**：
  - `diary-30s-muted-914b-165904.json`（30 s 静音 `GpuShared`）：退出 `0`、`720/720`、`0` 跳/欠/重锚、`med=+23 ms`、`absP95=33 ms`、`max=47.9374 ms`、`drift=0 ms`、`route=0/None/null`、`ndelta=0`。
- **Windows Debug / Release / NativeAOT 30 s 有声三产物回归（`@ e4b5469`，`artifacts/m9-win-postfix/`，样本《异国日记 E03.mkv》；因 PowerShell `& WinExe` 未等待退出，三实例实际并发运行；三实例并发条件下短时功能回归通过，未观察到欠载或清理异常；未进行同负载性能对照，并发有声运行亦不能独立证明每个实例的听感）**：
  - `diary-30s-audible-debug-224343.json`（Debug）：退出 `0`、`DurationLimit`、`GpuShared`、`721/721`、`0` 跳/拒/欠/重锚、`med=+22 ms`、`absP95=32 ms`、`max=46.875 ms`、`drift=0 ms`、`fade=Applied`、**Vulkan Validation `True / 0 Error / 0 Warning`**、`ndelta=0`、`route=0`。
  - `diary-30s-audible-release-224343.json`（Release）：退出 `0`、`DurationLimit`、`GpuShared`、`720/720`、`0` 跳/拒/欠/重锚、`med=+22 ms`、`absP95=31 ms`、`max=40.875 ms`、`drift=0 ms`、`fade=Applied`、`ndelta=0`、`route=0`。
  - `diary-30s-audible-aot-224343.json`（NativeAOT）：退出 `0`、`DurationLimit`、`GpuShared`、`720/720`、`0` 跳/拒/欠/重锚、`med=+23 ms`、`absP95=33 ms`、`max=47.9375 ms`、`drift=0 ms`、`fade=Applied`、`ndelta=0`、`route=0`；产物 `Banned.Video.Sandbox\bin\Release\net10.0\win-x64\publish\Banned.Video.Sandbox.exe`，`23,239,168` 字节，SHA-256 `B44A553FA809A4B41B800EECC5CDF49BC4C121D4A64ABCBBFB77D5B6E2A3769A`（JSON 内 `input.build=Release`，无法单凭报告文件区分普通 Release 与 NativeAOT）。
- **9.16a 测试债补齐（`fe4895a`）**：已补齐 `AudioResamplerTests`、`MediaVideoReaderTests`、`MediaAudioDecoderTests`、`AudioContinuityTests` 中 4 组非阻塞 P2 测试债；仅保留 `avcodec_send_packet` 直接原生返回 `EAGAIN` 一项因不侵入生产代码未加钩子。
- **剩余 5 项待验项（已转入 [PLAN.md §5](../../PLAN.md#deferred)）**：
  1. 完整片长（23 min+）实机长跑及 55 ms 长音频尾帧保持实测；
  2. 物理热切换音频设备/蓝牙路由与听感验证（及 `IMMNotificationClient` 主动默认设备监听延后）；
  3. 外部光学/声学仪器校准的物理声画同步偏差测量（当前仅软件调度偏差）；
  4. **Android 真机系统中断（来电/焦点/拔耳机/后台）与多机型 HAL 回归**；
  5. Linux、macOS、iOS 音频输出、路由与中断待验。

### Batch 9.15b–9.15i Android 真机实测与修复（Xperia 1 J9110）

以下真机日志位于未跟踪本地目录 `artifacts/m9-android/`，运行设备为 **Sony Xperia 1 (`J9110`, Android 11 / API 30, Snapdragon 855, `Adreno 640`, OpenGL ES 3.2)**，测试样本为 `kaguya-dialogue-clip.mkv`（H.264 1080p23.976 + E-AC-3 48 kHz `5.1(side)` → AAudio 48 kHz 立体声 `Float32`）。

- **默认纯视频对照回归（`xperia1-d-skia-videoonly.log`，`audio=false`，8.11 s）**：`AHardwareBuffer` + `PosixFdSemaphore`、`fallbacks=0`、`maxEngineBytes=0`、`fd=112`、`uiTicks=40.4/s`、`fps=19.356`、`delivered=157`（末态仍为 `Running`，仅证明约 8.11 s 纯视频对照运行，不代表完整自然结束回归）。
- **双轨 `audio=true` 演进与最终实证**：

| 批次 / 提交 | 修复内容 | 真机表现 |
| --- | --- | --- |
| `d8106ba` | 初始双轨接线 | `requestStart` 后 +349–375 ms 触发 `Audio clock: TimedOut` |
| `1a736e9` | 80 ms 陈旧时间戳上限 + Android 1000 ms 冷启动采样窗口 | 脱离超时崩溃，但 `Pump()` 整容量索取触发高频假欠载 |
| `6c56365` / `138e4b4` | 按需分块泵送 + 空环查设备已缓冲帧 | 仍因默认 `audioCap=1924`、`audioChunk=960` 与同拍闪停闪启出现 172 次暂停 |
| `dcd054b` | 申请 200 ms 流容量（`audioCap=9600`）、`burst=4800`/`chunk=480`、`bufferedInDevice > 0` 不补零、同拍欠载跳过 `Pump()` | `audioUnder=0`、`audioPauses=0`、`Terminal=Ended`，用户实听确认音频正常；但 `fps=8.2` |
| `2003ce1` / `3018caf` / `166e112` / `1c89644` | `Video.Tick()` 解耦出 `coordinator._gate`（`TickMediaClockSnapshot` 维持 `L5 < L6` 严格无环）、`TryWrite` 50 ms 采样节流、**非阻塞 `WriteTimeoutNanos=0L`** 与 `_reportedCapacity` | 见下方 `xperia1-d-skia-audio-fix915i.log` 终态实证 |

- **最终通过日志（`xperia1-d-skia-audio-fix915i.log`，@ `1c89644`）**：读取 `1121` 帧、**`delivered=961`**、**`skipped=160`**（约占读取帧数 **14.3%**）、**`fps=20.228`**、`uiTicks=40.5/s`、`avgTickMs=11.37`、`lockWaitMs=0.08`、`sampleMs=1.24`（`maxQueryMs=3.66`）、`wrAvgMs=0.01`、`nsAvgMs=0.04`、`videoMs=10.00`、`IntervalsMs p50=49.70 / p95=67.77 / p99=71.00 / maxGap=1`、`audioUnder=0`、`audioPauses=0`、`requestPause=0`（来自日志中无匹配调用记录）、`2,244,624==2,244,624`（46.763 s）、`Terminal=Ended`（47.508 s，`confirmed=True`）、`queue=0/4`、`refs=0`、`fallbacks=0`、`maxEngineBytes=0`、`disposed=True`、`fd=94`。限制说明：① **用户本次将手机媒体音量归零**，仅认定 AAudio 输出链路、调度与自然排空经真机验证，不能认定本次实际声音、声道与听感正确（历史 `dcd054b` 曾由用户实听确认音频正常，但本次 `1c89644` 为静音状态）；② 存在约 14.3% 跳帧（`fps=20.228`），保留为性能限制，不得表述为满帧流畅播放。

### Batch 9.12 离线测量

本轮本地日志目录为 `artifacts/m9-912/`。构建及全量结果见 `D-build.log`、`D-test.log`、`R-build.log`、`R-test.log`。在 D 后运行以下命令可复核 `integration.log` 中的样本 SHA-256、统计和每项结果。

~~~powershell
dotnet test Banned.Video.Tests/Banned.Video.Tests.csproj -c Debug --no-build --filter FullyQualifiedName~M9IntegrationTests --logger "console;verbosity=detailed"
~~~

- 在同一模拟设备上依次打开第 1～20 代，双流真实解码回调各持有一份数据时取消，视频调度队列另用可计数测试帧。20 次打开、20 次关闭，旧代访问被拒绝，未完成的排空随关闭取消。每轮回调、队列、等待生产者、帧引用归零，原生对象相对基线增量为 0，无额外播放或清理故障。
- 无音轨 S02 通过双流读取器验证音频包、解码器打开、按首块触发的模拟输出打开均为 0。再用 M8 视频会话提交 50 帧，在 2000 ms 确认末帧，保持至 2040 ms，恰好一次 Ended。
- 两轨各 2 s。音频起点减视频起点为 +250 / −250 ms 时，闪白减脉冲分别为 −250 / +250 ms。前者在视频结束后保持已确认末帧至音频播完，后者在音频播完后由单调钟继续视频。两者均于 2250 ms 唯一结束。
- 长跑样本为 1800 s、32×32、4 fps FFV1 和 8 kHz 单声道 PCM S16。真实 FFmpeg 双流解码后，保留视频时间及亮度标记和 PCM，分段喂给真实协调器与模拟设备。首个标记在第 1 秒，之后每 5 秒一次。固定种子 912，回调间隔 7～19 ms，设备快 100 ppm，位置读数抖动 ±8 帧。用白帧提交并立即确认的时刻减去满幅脉冲在实际消费区间内的插值时刻，正值表示视频晚。
- 7200 帧、14400000 个采样、138303 次设备推进。视频队列峰值 8 帧，设备待播峰值 2399 帧，零欠载、零迟到跳帧、一次 Ended。视频队列峰值不含离线解码数据集。
- 360 对测点的有符号中位数 +6.500 ms，绝对偏差最近秩 P95 15.500 ms、最大 18.000 ms。首末各 12 对中位数 +7.750 / +8.500 ms，差 +0.750 ms。均满足本节模拟门槛。宿主分辨率 1 ms，样本间隔 0.125 ms。两轨共用模拟单调时基，无外部仪器校准，只反映软件调度，不能推断物理显示或耳机出声时间。

长跑容器 SHA-256 为 `A78B287023E700D0855C6BBDAB34958DF32B7636AA3A47435BA53C54B350F22D`。其余样本摘要见专项日志，临时生成的双轨文件在测试后清理。

### Windows NativeAOT 证据

- 发布时仅在命令进程 PATH 补入 Visual Studio Installer 目录供查找 vswhere。日志为 `publish.log`。产物目录 `Banned.Video.Sandbox/bin/Release/net10.0/win-x64/publish/` 共 29 个文件、380097758 字节，排除 PDB 后 181392498 字节。主程序 22722560 字节，SHA-256 为 `5130F58BDC9AEC15BEEEC9F4D8CA9CA23CA8C208DE39643282CE034698B02E83`。
- 按文件版本核对 FFmpeg 9.0.2 共享库。avcodec、avdevice、avformat 为 63.1.102，avfilter 为 12.1.102，avutil 为 61.1.102，swresample 为 7.1.102，swscale 为 10.1.102。`Notices/FFmpeg.txt`（2832 字节）含版本、来源及动态库替换说明，发布根目录 `FFmpeg-THIRD-PARTY-NOTICES.txt`（653829 字节）标明 LGPLv3。
- 实际运行发布目录中的 `Banned.Video.Sandbox.exe --m9-wasapi-silent`。默认输出由用户确认为有线耳机 `耳机(senary audio)`，程序未回报端点名称。约 100 ms 内容从第一帧开始静音，未改系统音量或默认设备。进程启动至退出 351.702 ms，退出 0，`probe.stdout`、`probe.stderr` 均 0 字节，计时见 `probe.log`。该分支要求整块写入、排空完成且位置有效并大于零，未输出位置数值。进程总时长不代表设备延迟。

### 9.13 生产集成契约（双轨会话适配）

1. **单次解复用与无音轨零打开**：`MediaAvReader` 在 `OpenCore` 之后、`demux.OpenAudio` 之前通过托管回调完成音频格式协商；容器无音轨时不调用设备工厂、不打开输出设备、不创建音频解码器，直接使用纯视频 `PlaybackCore` 路径。有音轨时在设备对象创建后立即登记所有权；全部候选解码失败时默认显式报错并立即关闭已登记输出。
2. **共同原点与有界启动暂存**：`MediaDemuxer` 以 `Int128` 提取容器、选中视频流与选中音频流的有效 `start_time`（`AV_NOPTS_VALUE` 为未知，负 PTS 有效）。双轨启动不依赖单一元数据提前提交，而是经有界启动暂存（视频上限 3 帧、音频上限 8 块，音视频回调互不阻塞等待）核对真实首帧与首块后，综合流起点、实际首时间戳与容器起点取最小值一次性确立 `originTicks`；若触及暂存上限或缺少有效时间则显式标记估计状态，并对启动后出现的更早有效 PTS 记录诊断而非静默截断。启动后原点不可重写，视频保留原始 `RawPts` 与时间基，音频保留绝对 `StartMediaTime`。
3. **视频推拉桥接、帧所有权与音频背压**：`AvVideoFrameSource` 实现 `IFrameSource<DecodedVideoFrame>`，以单写单读有界 `Channel<DecodedVideoFrame>`（默认容量 3、满时等待、禁止 `DropOldest`）桥接解码推送与 `PlaybackCore`（默认 6 帧队列）。视频帧进入暂存或桥接通道后所有权即归会话，移交后的启动或音频故障通过会话故障通道传播，不得重抛给 `ConsumeVideo` 触发二次释放。音频背压复用音频解码线程对 `AudioPlaybackCoordinator.TryWrite(block, offset)` 循环重试：部分写入推进 `offset`，零写入不持锁调用 `token.WaitHandle.WaitOne(2)` 后重试，保持 80 ms 预缓冲。
4. **分轨正常 EOF 与可重试三态关闭**：分轨正常 EOF 回调携带读取器内部链接取消令牌（`Action<CancellationToken>`），视频 EOF 封口桥接通道，音频 EOF 在排空暂存后调用 `coordinator.FinishAudio`，任一轨故障可经内部链接令牌立即唤醒另一轨而无需外部取消。`AvPlaybackSession` 与 `AudioPlaybackCoordinator` 均采用「未清理 / 清理中 / 已完成」三态关闭：关闭超时或失败时保留设备所有权与清理故障诊断，再次调用 `DisposeAsync()` 重新尝试关闭设备。
5. **Windows 桌面播放入口（`--m9-play`）**：独立于 `--m8*` / `--selftest*` / `--hook*` / `--m9-wasapi-silent`，必填 `--input <path>` 与 `--report <new.json>`（`FileMode.CreateNew` 零反射 `Utf8JsonWriter` 输出，不读取或哈希整文件），可选 `--duration-ms`（从有效播放开始计时）、`--max-frames`（按确认呈现帧计）、`--muted`、`--screen`、`--force-readback` / `--expect-shared`（互斥）。默认请求 48 kHz / Stereo / Float32 并服从 WASAPI 实际协商格式，不修改系统音量或默认设备；长片无短时总看门狗，采用固定内存有界直方图与首尾窗统计软件调度偏差（所有累计计数使用 `long`）。退出码：`0` 自然结束或达到指定限制且清理/验证正常；`1` 播放/设备/呈现/验证/清理失败；`2` 参数错误、报告冲突或选屏失败；`3` 用户提前关窗且资源正常回收。

### M10 交接契约

1. 暂停时保留播放意图与系统阻塞两个独立状态，暂停设备并采样冻结媒体时钟。恢复以当前代最后可信内容位置为准，不能把已接收帧数当作已播放位置。切至单调钟后也要冻结和恢复。
2. 定位或放弃旧队列用 `Discard`，废弃旧排空结果，重建位置基线和时间映射。自然 EOF 用 `DrainAsync`，等待最后有效内容帧越过播放头。内容中的静音计时，欠载补零不推进媒体时间。仅在音频尾部确认且视频末帧已交付并保持足够时长后发一次 Ended。
3. 重开设备严格递增代次，隔离旧回调、写入、快照和完成通知。计数归零、跳变、超时或换代使旧锚失效。按快照频率与单调采时重新映射，校准估计保持来源及误差标记。
4. 对断连、路由变化和暂时不可用做有界恢复。先关闭旧代，按最后可信内容帧重放最多 2 秒的未播后缀。位置不可信、超窗或协商格式无法转换时报告恢复失败，禁止跳过内容继续。
5. 打开和排空等待可取消。取消等待不代表原生调用已退出。回调持有的块、帧和设备句柄必须等工作线程归还。关闭、等待在途重开退出及失败后的资源清理不接受外部取消，关闭超时保留所有权并阻止新旧设备重叠。

### 9.14a Windows 呈现节拍与确认延迟优化契约

- `VideoView` 保留默认 `16 ms` 定时器间隔不变；新增实例级 `internal SetRenderInterval(TimeSpan)`（校验 UI 线程及正值，直接更新内部 `_renderTimer.Interval`，不新建定时器、不改优先级、不修改系统计时器 `timeBeginPeriod`）与零分配 `TryConsumeRenderTimerGapMs(out double)`（仅记录自动定时器原始回调间隔，手动 `RenderSingleFrame()` 不计入，暂停/恢复/脱离/重挂接重置采样基准）。
- `M9Window` 仅在自身实例加入可视树前配置 `8 ms` 渲染节拍，并将 `requestedRenderIntervalMs` 与 `diagnostics.renderTimerGap`（与 `tickGap` 分开统计）写入终态报告，供 `--muted` A/B 实测评估 `dueToSubmit` / `submitToDelivered` 长尾改善；不改变音频时钟、不提前提交帧。

### 9.14b 实时双流接入 `WasapiRouteController` 契约与锁序

- `Playback` 层保持零 WASAPI 依赖：通过 `IAudioRouteHandler`（`Attach` / `TryHandleOutputError` / `StopAsync`）与 `AudioFormatUnavailableException` 解耦；Windows 侧由 `WasapiRouteSessionHost` 封装 `WasapiRouteController`、故障回调派发、在途续体排空与只读诊断 `WasapiRouteDiagnostics`。
- 严格遵守 7 级无环锁序：`WasapiRouteController._recovery` (`L1`) < `WasapiRouteController._gate` / `WasapiRouteSessionHost._gate` (`L2`) < `AvPlaybackSession._audioWriteGate` (`L3`) < `AvPlaybackSession._gate` (`L4`) < `AudioPlaybackCoordinator._gate` (`L5`) < `PlaybackCore._gate` / `MediaAvReader._gate` (`L6`) < `WasapiAudioOutput._gate` (`L7`)。
- `AvPlaybackSession` 在 `L4` 外构造协调器并绑定路由宿主，在 `L4` 外先 `StopRouteRecoveryAsync()` 再销毁；写入路径按 `(Generation, Format, ReadyForWrite)` 适配音频块（同代同格式零拷贝、同采样率格式变化经缓存 `AudioResampler` 转换、跨采样率立即按 `FormatUnavailable` 终止）；音频 EOF 仅在 `TryFinishAudio` 返回 `true` 后才清除待发标志。
- 延后边界：系统默认设备热切换的主动 COM `IMMNotificationClient` 监听留待后续批次，本批通过 `WasapiAudioOutput.SetFaultHandler`（`AUDCLNT_E_DEVICE_INVALIDATED`）与 `WasapiRouteSessionHost.NotifyRouteChanged` 覆盖路由切换与离线验证。

### 9.15 Android 可选双轨启动接线契约

- **默认零干扰**：`PlaybackRun` 末尾新增默认参数 `bool Audio = false`，`PlaybackActivity.OnCreate` 读取 `Intent.GetBooleanExtra("audio", false)`；未显式传入 `audio=true` 时 100% 沿用既有 M8/M8.5 纯视频 `VideoPlaybackSession` 路径。
- **UI 线程延迟绑定与无焦点阻断**：`audio=true` 时通过 `AvPlaybackSession` + `AAudioOutput` + `AndroidAudioSessionPolicy` 启动；在 UI 线程 `BeforeRender` 中待 `AudioCoordinator` 就绪后，按 `SelectedAudioIndex` 精确匹配音轨并绑定宿主焦点与耳机拔出广播。有音轨且协调器已就绪但未完成绑定前阻断 `_avSession.Tick()`；绑定异常或前置条件满足却失败时立即置失败标志并终止，不逐帧重试。
- **统一策略与状态防错**：`AndroidAudioHostBridge` 回调统一经 `ApplyAudioPolicy()` 先冻结/解冻解复用包队列（防 5 s 停滞误报），再 `ApplyTo(coordinator, output)` 还原协调器独立 `paused`/`blocked` 状态与 AAudio 增益/静音，并在 UI 线程同步暂停态与计时器；`NoisyUnplugged` 下拒绝触控误恢复。
- **弱引用所有权与清理顺序**：`PlaybackPage` 通过绑定时返回的 `WeakReference<PlaybackActivity>`（`_boundActivity`）解绑与重申焦点，避免活动旋转/重建覆写全局引用导致旧桥接漏解绑。`CleanupAsync` 必须在 UI 线程、首个 `await` 前同步解绑接收器并归还焦点，再 `DisposeAsync()` 核验 `Completion.IsCompleted`、`CleanupFault == null`、`OutstandingReferences == 0`、`QueueDepth == 0` 及 `VideoBridgeQueuedCount == 0`，最后分离呈现目标与释放引擎。

