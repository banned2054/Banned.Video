# M7 普通控件合成与原生依赖

**状态　[ ] 设计稿，尚未实施。** [项目总计划](../PLAN.md#4-里程碑) · [M6 设计与 Windows 验收](Archive/M6-SharedTextureComposition.md)

## 1. 完成 M7 后，开发者能做什么

**当前主线**　按 [总计划的平台验收规则](../PLAN.md#platform-acceptance)，Windows 完成实机闭环，Android 完成 ARM64 应用打包和原生依赖检查。其他平台保留适配边界与复测场景。缺少真机时，安装和运行保持待验。

**五端目标体验**　新建一个 Avalonia 应用，只添加一个 Banned.Video 入口包。在普通 `Grid` 内放置 `VideoView`、弹幕层和半透明按钮，持续显示变化的合成帧，按钮可以点击，窗口缩放或页面切换后仍能正常绘制。应用沿用自己的 Avalonia 图形后端，无需同步移动额外窗口。

M7 分开验收两条路径，便于区分渲染、宿主和依赖问题。

| 路径 | 输入与交付 | 验收边界 |
| --- | --- | --- |
| 控件合成 | `SyntheticTestBench` → `SubmitFrame` → Vulkan → Avalonia 控件 | 不加载 FFmpeg 也能完成。验证画面、UI、资源归还与设备恢复 |
| 原生依赖 | 本地 NuGet → FFmpeg.AutoGen → DevEnvy LGPLv3 → 受控媒体样本 | 在独立应用中查询版本、读取媒体信息并解出一帧。验证 ABI、AOT、打包和清理 |

M7 允许测试应用显式创建引擎和提交合成帧。持续解码、帧队列和 PTS 调度属于 M8，音频与同步属于 M9，绑定 `Source` 即可播放属于 M10。M14 处理硬解帧到渲染器的互操作，控件叠加能力在 M7 交付。

## 2. 从现有实现出发

| 现有位置 | 已有能力或限制 | M7 要做的改动 |
| --- | --- | --- |
| [VideoView](../Banned.Video.Avalonia/Presentation/Controls/VideoView.cs) | 构造时添加直出宿主，默认 `DirectSwapchain` | 默认使用合成。仅在显式请求直出时创建和附着原生宿主，保留 Windows 直出回归 |
| [SharedCompositionHost](../Banned.Video.Avalonia/Presentation/Controls/SharedCompositionHost.cs) | 依赖 D3D11 NT Handle、KeyedMutex 和 LUID | 把能力选择与纹理导入分开，复用已有的视觉对象、槽位及异步排空流程 |
| [VulkanContext](../Banned.Video.Vulkan/Services/VulkanContext.cs) 与 [共享目标](../Banned.Video.Vulkan/Services/VulkanRenderEngine.Shared.cs) | 初始化要求 Win32 表面扩展，共享设备选择也绑定 Win32 | 基础实例、直出表面和外部资源分别探测。离屏合成无需为视频创建窗口或 Swapchain |
| [Core 共享模型](../Banned.Video.Core/Models/SharedTextureModels.cs) | 已有跨平台句柄枚举，槽位导出仍只有句柄和两把互斥键 | 以实测支持的资源类型补足描述和所有权。枚举值只表达候选能力 |
| [Sandbox](../Banned.Video.Sandbox/Presentation/Views/MainWindow.axaml.cs) | 切换前写死 D3D11 支持检查，启动入口使用桌面生命周期 | 使用控件的实际协商结果。桌面复用沙盒，移动端用薄入口承载同一组测试场景 |

保持 `Core` 零 UI、零图形 API、零 FFmpeg 依赖。Vulkan 负责渲染和导出，Avalonia 负责导入、布局、输入及合成。新增的 `Banned.Video.FFmpeg` 仅负责原生适配与探测。只在第二条路径出现实际重复时提取共用代码，避免为每个平台复制整套控件或提前建立通用 RHI。

## 3. 执行顺序与阶段出口

以下项目均待实施。先完成 M7.1，再以 M7.2 建立 Windows 基线，并行推进 M7.5 的 Android 打包和 M7.7～M7.8 的依赖实验。M7.6 在可运行的宿主上验收。M7.3、M7.4 先梳理适配边界和缺口，环境就绪再补平台实现及验证，无需等待它们才能进入 M8。

| 任务 | 实施内容 | 进入下一步的证据 |
| --- | --- | --- |
| [ ] M7.1 控件契约 | 默认合成、延迟创建直出宿主，分离 Win32 初始化，记录能力协商结果，建立五端共用测试画面 | 默认路径不创建视频子窗口。能力不足、视图未就绪、设备丢失有不同诊断 |
| [ ] M7.2 Windows | 复用 M6 共享纹理，验证默认 ANGLE、显式直出及不支持共享时的行为 | 控件首次加载、半透明交互、关闭、显式模式回切通过，M1～M6 无新增回归 |
| [ ] M7.3 Linux | 检查共享代码中的 Win32 假设，梳理 X11 / Wayland 宿主、纹理格式及同步差异。条件允许时交叉构建 | 记录已实现范围和缺口。后续区分原生会话与 XWayland，实测合成路径及降级原因 |
| [ ] M7.4 Apple | 分别梳理 macOS 和 iOS 的 MoltenVK、Framework、签名与生命周期边界 | 记录工具链与实现缺口。具备环境后分端安装、实测，按 §5 判断是否提前启动 Metal |
| [ ] M7.5 Android | 构建 ARM64 宿主，打包合成测试页与原生依赖探测，检查最终应用包 | 必验产物与检查项见 §7.3。真机可用时补加载、旋转、暂停和 Activity 重建后的画面与输入 |
| [ ] M7.6 生命周期 | 统一尺寸变化、异步分离、设备恢复、多控件和异常回滚，验证必要的兼容合成 | §4 的所有权规则与 §7 的压力场景通过，无挂起消费者或持续资源增长 |
| [ ] M7.7 原生依赖 | 锁定匹配的绑定和运行时，做首帧探测、失败注入与音频、字幕依赖选型 | Windows 验证加载、首帧和释放，Android 检查发布包中的库及 ABI。保留版本、许可和探测结果 |
| [ ] M7.8 独立消费 | 生成本地包，在仓库项目引用之外还原。Windows 发布运行，Android 构建打包 | 形成 §7 的逐平台验收表，记录体积、异常、未验证项与证据位置 |

## 4. 控件和渲染接口草案

### 4.1 对外行为

保留现有 `VideoView.Engine`、`PresentationMode`、`SetHookShaders` 和 `DetachEngineAsync()`。调整控件的初始值，保持枚举数值不变。下例展示 M7 测试宿主的布局，宿主仍负责给控件设置引擎。

```xml
<Grid ClipToBounds="True">
    <video:VideoView x:Name="Player" />
    <TextBlock Text="弹幕" IsHitTestVisible="False" />
    <Button HorizontalAlignment="Center" VerticalAlignment="Bottom"
            Background="#B3000000" Content="切换测试图" />
</Grid>
```

- 默认控件在同一视觉树完成合成。显式直出仅在受支持的宿主启用，兼容路径不得静默切换为子窗口或另开覆盖窗口。
- 区分请求模式和实际路径。先用内部诊断快照记录实际后端、GPU 标识、图像及同步类型、物理尺寸、附着世代、失败原因与降级路径。共享失败时不能把 CPU 合成计为共享成功。
- `Bounds × RenderScaling` 得到实际像素尺寸。零尺寸暂停提交，合并连续 resize 请求，恢复时只重建最新目标。拖动期间持续更新视频和弹幕，控制栏按当前布局响应输入。

### 4.2 能力协商

1. 控件进入视觉树后取得合成器和 [ICompositionGpuInterop](https://docs.avaloniaui.net/api/avalonia/rendering/composition/icompositiongpuinterop)。视觉对象尚未建立时等附着事件，避免每帧重建。
2. 比对宿主的图像句柄、格式、同步类型和设备标识，与 Vulkan 的实际导出能力取交集。按需校验 LUID、UUID 或平台等价信息。同样使用 Vulkan 也要确认资源与同步兼容。
3. 沿用 [ISharedTextureRenderEngine](../Banned.Video.Core/Services/ISharedTextureRenderEngine.cs) 的 `IsSharedTextureSupported`、`AttachSharedTarget`、`GetSharedTextureSlots`。每次附着只导入一次各槽位。全部导入成功再发布视觉对象，部分失败逆序释放。
4. `SharedTextureTargetRequest` 保留尺寸、格式、设备和缓冲数。若实测需要扩展 `SharedTextureSlotExport`，分别描述图像布局、同步对象及句柄借用或转移规则。不得把信号量塞进 KeyedMutex 的键值字段。新增公开契约前同步总计划和双语文档。
5. 若没有可用共享组合，验证 Vulkan 离屏输出 → 预分配回读缓冲 → Avalonia 位图。复用最终量化结果，按行距和通道序复制，以完成信号保护缓冲复用，禁止 UI 线程逐帧阻塞等待 GPU。独立报告回读量和延迟。连离屏 Vulkan 也无法初始化时，报告设备或驱动错误。

### 4.3 帧与资源所有权

```text
附着并导入 → RenderSharedFrame → 合成器消费 → CompleteSharedFrame
   ↑                                             │
   └──────── 目标仍有效且同步完成后复用槽位 ─────────┘
```

- 保留 `Generation + SlotIndex`。无空闲槽位时跳过提交。每个有效令牌恰好归还一次，过期回调只能完成原附着的清理。失败槽位隔离，不能立即重用。
- 更新任务、跨 API 同步信号和 Vulkan 提交完成分别跟踪。引擎等待空闲不能证明 UI 已结束使用。共享对象和文件描述符明确谁关闭、何时关闭，覆盖导入失败、取消和重复分离。
- 关闭、换页或切换引擎时先停止提交，等待消费者归还并释放导入对象，再等待 `DetachSharedTargetAsync()` 成功。重复分离等待同一任务。排空期间保持 UI 调度可用，失败时保留归属，禁止强制复用或提前销毁。
- 合成器丢失时废弃旧协商结果，待新宿主可用后重新探测。保留画质选项、Hook 快照和有效帧，恢复后重新提交。设备完成状态不明时沿用隔离策略。

## 5. 五平台实验与决策

以下为候选实现。获得运行环境后，各平台先跑一张已知颜色的动态测试图，再验证遮罩、输入、同步和资源回收。记录 Avalonia 实际后端及导入结果，不能仅凭 API 名称、设备扩展列表或模拟器结果宣布支持。

| 平台与首测目标 | 首选实验 | 必须核实的差异 |
| --- | --- | --- |
| Windows · `win-x64` | D3D11 NT Handle + KeyedMutex，复用 M6 | 默认 ANGLE 路径匹配 LUID。另测 Avalonia Vulkan 下的外部句柄与信号量、软件宿主的兼容合成 |
| Linux · `linux-x64` | DMA-BUF 或 Vulkan 外部 FD | DMA-BUF 的格式、modifier、stride、offset 和同步。区分 DMA-BUF 与 opaque FD，逐一核对导入后所有权 |
| macOS · `osx-arm64` | MoltenVK 离屏图像与 IOSurface | 核实可导出的底层资源、Avalonia 导入能力及同步机制，验证 Retina 缩放和窗口重建 |
| iOS · `ios-arm64` | 独立签名宿主，复用 Apple 平台实验 | 真机 Framework 嵌入、方向变化、挂起恢复与跨页销毁。模拟器单列，不能替代真机 |
| Android · `android-arm64` | 评估 AHardwareBuffer 的导出、宿主导入和同步 | Core 已有同名枚举，须先确认 Avalonia 实际导入接口。验证 API 29+ 基线与 [16 KB 内存页](https://developer.android.com/guide/practices/page-sizes)原生依赖兼容性 |

**平台支持判据。** 每个平台至少实测一种保持普通控件行为的可用路径后，才能标记该平台控件可用。Windows 已有的 GPU 共享不能退化。其他平台若暂用 CPU 合成，记录触发原因、性能、缺失能力和复测条件，GPU 共享项保持未通过。独立列出各 RID 的实测范围。

**提前启动 Metal 的条件。** 在可复现的签名应用中，分别验证 MoltenVK 初始化、离屏渲染、导出、宿主导入与同步。若即使采用可行的兼容路径仍无法满足合成、交互或持续播放需求，记录失败步骤、最小样例与原生 Metal 对照结果，提前开展受阻平台的工作。缺少开发机或签名环境时标记待验，不能推断技术不可行。Direct3D 仍按 M19 规划，M6 的 D3D11 共享不等同于原生 Direct3D 渲染器。

## 6. FFmpeg 与单包交付

### 6.1 绑定和原生库

- 以 [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) 和 [DevEnvy 分平台包](https://github.com/devenvy/ffmpeg-dotnet) 为候选版本来源。锁定同一 FFmpeg 主次版本系列的确切包版本，记录实际依赖树、RID、原生库名称及 ABI 主版本。默认选择 `DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.*`，核对实际构建标志与传递依赖，排除 GPL 和 nonfree 构建。
- 首先在独立探测应用中验证桌面动态库、Android 打包的原生库和 iOS 签名 Framework 的加载。区分绑定初始化失败、文件缺失、架构错误、符号缺失和 ABI 不匹配。使用发行产物验证裁剪与 AOT，避免依赖开发机 PATH 或已安装的 FFmpeg。
- 建议内部探测入口接收样本路径与取消信号，返回各库版本、构建与许可摘要、流信息、首帧尺寸、格式、时间戳和错误阶段。使用自制短片核对已知尺寸和首帧内容，成功、损坏文件、取消三条路径都要释放原生对象。禁止向 UI 或 Core 传递原生指针。
- **实施前的规则边界**　[AGENTS.md §4](../AGENTS.md) 目前仅允许 Vulkan 互操作与上传层使用 `unsafe`。先验证无需新增指针代码的版本查询和绑定加载。若首帧调用确需自写 `unsafe`，须先经人工确认调整规则，范围仅限 FFmpeg 互操作层。不得把解码逻辑塞入 Vulkan 或擅改仓库规则。

### 6.2 本地 NuGet 实验

1. 将当前工作区的库打入独立本地包源，以唯一预览版本还原。消费者在解决方案外创建，使用干净的包缓存，保留 Avalonia 平台启动依赖，只添加一个 `Banned.Video.Avalonia` 入口。禁止用 `ProjectReference`、手工复制动态库或全局搜索路径补齐依赖。
2. 先验证包级传递依赖。保持控件代码仅依赖 Core 中的渲染契约，检查生成的 nuspec、消费者资产清单与最终安装包。分别测量指定 RID 和未指定 RID 的还原量、发布量与重复库。若需平台专用打包，记录所需的最小差异，避免要求应用逐个安装依赖。
3. 消费端只需要目标平台正常的图形驱动和系统运行条件。内置 SPIR-V 随包交付，不要求安装 Vulkan SDK 或 `glslc`。外部 Hook 单独检查 `shaderc` 的加载和缺失诊断，基础画面不因其缺失而失败。
4. 核对 [FFmpeg 许可清单](https://ffmpeg.org/legal.html)、[LGPLv3 第 4 条](https://spdx.org/licenses/LGPL-3.0-only.html)及 [GPLv3 第 6 条](https://spdx.org/licenses/GPL-3.0-only.html)。逐版本保存第三方声明、许可证全文、对应源码及构建材料的交付方式。桌面验证兼容库替换，移动端检查实际随包声明、签名与重新链接条件。功能验收和最终分发合规分别记录。
5. M7 仅验证本地消费，不上传包。打包实验要证明可加载和调用，M10 再验收面向开发者的完整播放 API。

### 6.3 音频与字幕选型输出

对音频的 miniaudio、SDL3 Audio、平台原生接口，以及字幕的 libass、字体与回退依赖，按同一组指标评估。记录五端原生资产、许可证、AOT、体积、维护成本和缺失能力。音频补查输出延迟、设备切换与移动端中断，字幕补查 ASS、内嵌字体与合成方式。为 M9、M12 各给出首选、备选和未验证事项，M7 不引入完整业务实现。

## 7. 验收步骤与记录

### 7.1 开发机回归

以下为仓库已有命令。Windows 真窗口验收使用空闲的 2560×1600、150% 副屏，运行前确认显示器选择器仍匹配。若桌面布局已变化，先更新选择器，避免占用主屏。

```powershell
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.slnx -c Debug --no-build
dotnet build Banned.Video.slnx -c Release
dotnet test Banned.Video.slnx -c Release --no-build
dotnet run --project Banned.Video.Sandbox -c Debug --no-build -- --selftest=m7-debug.txt --selftest-screen=2560x1600
dotnet publish Banned.Video.Sandbox -c Release -r win-x64 -p:PublishAot=true
```

再从实际发布目录启动 NativeAOT 产物，用相同选屏参数生成独立报告。Windows 沙盒显式保留直出回归入口，避免更改控件默认值后漏测 M1～M6。其他平台使用对应原生宿主执行相同的合成场景，Android 首版允许 Mono AOT。移动端报告记录设备型号、系统版本、ABI、签名安装与退出结果。

### 7.2 新增用例与通过标准

| 测试组 | 操作 | 通过标准 |
| --- | --- | --- |
| NUnit 契约 | 模拟适配器不匹配、无同步、部分导入失败、过期回调、重复分离及取消 | 路径选择确定，回滚无重复释放，旧世代不影响新目标，排空失败不允许重新附着 |
| 合成与输入 | 动态帧计数、四色图、半透明控制栏（Alpha = 0xB3）、圆角、弹幕和点击按钮 | 帧号持续前进，四区颜色与通道序正确。复用 [M6 自检](../Banned.Video.Sandbox/Services/SelfTestRunner.Composition.cs) 的混合与裁剪判据，混合有效采样至少 64 个，超差比例不超过 2%。按钮命中且视频不遮挡 UI |
| 布局与生命周期 | 双控件并存，反复切页、零尺寸、恢复、缩放、旋转、后台恢复及关闭 | 两个控件互不影响。建议每个适用场景至少 20 轮，恢复后画面更新，排空后无在途令牌和遗留句柄 |
| 失败恢复 | 禁用共享能力、模拟上下文丢失、切换引擎、制造槽位耗尽 | 暂停或跳过当前提交，有明确诊断，恢复或降级后仍可交互。默认路径从不创建原生视频子窗口 |
| 性能与验证层 | 固定尺寸预热后记录帧耗时、引擎和 UI 分配、GPU 复制与 CPU 回读 | 构建零错误零警告。Debug 验证层零 Error / Warning，渲染引擎稳态 0 B/frame。GPU 共享路径零 CPU 回读，UI 分配、GPU 内部复制和兼容路径成本单独报告 |
| 原生依赖与消费 | 干净还原、目标设备安装、首帧探测、缺库和不匹配版本 | 正常样本结果符合预期，失败时能定位到库与阶段。没有手工补库、开发机隐式依赖或未说明的许可材料缺口 |

### 7.3 当前关闭 M7 的条件

- [ ] 通用契约和 NUnit 回归通过，音频与字幕选型有记录。共享代码没有新增 Win32、桌面生命周期或特定动态库文件名假设。
- [ ] Windows 真机完成 §7.1 和 §7.2 适用项，独立消费者通过本地包运行合成、交互和 FFmpeg 首帧探测，记录发布与 NativeAOT 结果。
- [ ] Android 独立消费者使用同一入口包生成 ARM64 APK 或 AAB。保存构建日志、产物位置和清单，核对目标 ABI、实际包含的 FFmpeg 及其依赖、绑定版本、重复或缺失库、原生库对齐与许可材料。只有构建日志而无应用包不能通过。无真机时，动态加载、首帧、旋转恢复与 16 KB 设备运行均保留待验。
- [ ] Linux、macOS、iOS 逐项记录现有实现、尚缺的适配、可取得的构建证据及复测条件。不能运行的测试保留具体原因。

以上必验项通过即可归档 M7 并进入 M8。将未完成的平台实现与补验项连同证据位置转入 [总计划 §5](../PLAN.md#deferred)，归档时更新总计划的文档链接和里程碑状态。独立平台的运行结果继续保留各自的状态。

### 7.4 逐平台验收表

各格按子项分别填写“未实现 / 已实现待验 / 通过 / 失败 / 不适用”，不适用须注明依据。结果附版本、设备、实际路径和报告位置。模拟器、交叉编译和实机各自记录，跳过项不计通过。历史 M6 通过记录不替代 M7 实测。

| 目标 | 编译 / 打包 | 安装 / 实机 | 合成 / 输入 | GPU 共享 | 生命周期 | FFmpeg / AOT | 单包与许可材料 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Windows | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |
| Linux X11 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |
| Linux Wayland | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |
| macOS | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |
| Android | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |
| iOS | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 | 待验 |

环境就绪后按“安装与加载 → 动态帧和 UI → 生命周期 → FFmpeg 首帧”补验。结果追加至当前阶段记录，并回填总计划的平台支持范围，归档文档保持只读。
