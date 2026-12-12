# M7 普通控件合成与原生依赖

**状态　[x] 2026-12-12 主线验收通过，已归档。** [项目总计划](../../PLAN.md#4-里程碑) · [M6 设计与 Windows 验收](M6-SharedTextureComposition.md) · [逐平台验收](#m7-results)

## 1. 完成 M7 后，开发者能做什么

**当前主线**　按 [总计划的平台验收规则](../../PLAN.md#platform-acceptance)，Windows 完成实机闭环，Android 完成 ARM64 应用打包和原生依赖检查。其他平台保留适配边界与复测场景。缺少真机时，安装和运行保持待验。

**五端目标体验**　新建一个 Avalonia 应用，只添加一个 Banned.Video 入口包。在普通 `Grid` 内放置 `VideoView`、弹幕层和半透明按钮，持续显示变化的合成帧，按钮可以点击，窗口缩放或页面切换后仍能正常绘制。应用沿用自己的 Avalonia 图形后端，无需同步移动额外窗口。

M7 分开验收两条路径，便于区分渲染、宿主和依赖问题。

| 路径 | 输入与交付 | 验收边界 |
| --- | --- | --- |
| 控件合成 | `SyntheticTestBench` → `SubmitFrame` → Vulkan → Avalonia 控件 | 不加载 FFmpeg 也能完成。验证画面、UI、资源归还与设备恢复 |
| 原生依赖 | 本地 NuGet → FFmpeg.AutoGen → DevEnvy LGPLv3 → 受控媒体样本 | 在独立应用中查询版本、读取媒体信息并解出一帧。验证 ABI、AOT、打包和清理 |

M7 允许测试应用显式创建引擎和提交合成帧。持续解码、帧队列和 PTS 调度属于 M8，音频与同步属于 M9，绑定 `Source` 即可播放属于 M10。M14 处理硬解帧到渲染器的互操作，控件叠加能力在 M7 交付。

## 2. M6 基线与 M7 改动范围

| 代码位置 | M6 基线及限制 | M7 改动范围 |
| --- | --- | --- |
| [VideoView](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.cs) | 构造时添加直出宿主，默认 `DirectSwapchain` | 默认使用合成。仅在显式请求直出时创建和附着原生宿主，保留 Windows 直出回归 |
| [SharedCompositionHost](../../Banned.Video.Avalonia/Presentation/Controls/SharedCompositionHost.cs) | 依赖 D3D11 NT Handle、KeyedMutex 和 LUID | 把能力选择与纹理导入分开，复用已有的视觉对象、槽位及异步排空流程 |
| [VulkanContext](../../Banned.Video.Vulkan/Services/VulkanContext.cs) 与 [共享目标](../../Banned.Video.Vulkan/Services/VulkanRenderEngine.Shared.cs) | 初始化要求 Win32 表面扩展，共享设备选择也绑定 Win32 | 基础实例、直出表面和外部资源分别探测。离屏合成无需为视频创建窗口或 Swapchain |
| [Core 共享模型](../../Banned.Video.Core/Models/SharedTextureModels.cs) | 已有跨平台句柄枚举，槽位导出仍只有句柄和两把互斥键 | 以实测支持的资源类型补足描述和所有权。枚举值只表达候选能力 |
| [Sandbox](../../Banned.Video.Sandbox/Presentation/Views/MainWindow.axaml.cs) | 切换前写死 D3D11 支持检查，启动入口使用桌面生命周期 | 使用控件的实际协商结果。桌面复用沙盒，移动端用薄入口承载同一组测试场景 |

保持 `Core` 零 UI、零图形 API、零 FFmpeg 依赖。Vulkan 负责渲染和导出，Avalonia 负责导入、布局、输入及合成。新增的 `Banned.Video.FFmpeg` 仅负责原生适配与探测。只在第二条路径出现实际重复时提取共用代码，避免为每个平台复制整套控件或提前建立通用 RHI。

## 3. 执行顺序与阶段出口

先完成 M7.1，再以 M7.2 建立 Windows 基线，并行推进 M7.5 的 Android 打包和 M7.7～M7.8 的依赖实验。M7.6 在可运行的宿主上验收。M7.3、M7.4 先梳理适配边界和缺口，环境就绪再补平台实现及验证，无需等待它们才能进入 M8。下表勾选表示达到本阶段出口。M7.3、M7.4 完成的是适配边界、缺口与复测条件的核查，平台运行状态见 §7.4。

| 任务 | 实施内容 | 进入下一步的证据 |
| --- | --- | --- |
| [x] M7.1 控件契约 | 默认合成、延迟创建直出宿主，分离 Win32 初始化，记录能力协商结果，建立五端共用测试画面 | 默认路径不创建视频子窗口。能力不足、视图未就绪、设备丢失有不同诊断 |
| [x] M7.2 Windows | 复用 M6 共享纹理，验证默认 ANGLE、显式直出及不支持共享时的行为 | 控件首次加载、半透明交互、关闭、显式模式回切通过，M1～M6 无新增回归 |
| [x] M7.3 Linux | 检查共享代码中的 Win32 假设，梳理 X11 / Wayland 宿主、纹理格式及同步差异。条件允许时交叉构建 | 记录已实现范围和缺口。后续区分原生会话与 XWayland，实测合成路径及降级原因 |
| [x] M7.4 Apple | 分别梳理 macOS 和 iOS 的 MoltenVK、Framework、签名与生命周期边界 | 记录工具链与实现缺口。具备环境后分端安装、实测，按 §5 判断是否提前启动 Metal |
| [x] M7.5 Android | 构建 ARM64 宿主，打包合成测试页与原生依赖探测，检查最终应用包 | 必验产物与检查项见 §7.3。真机可用时补加载、旋转、暂停和 Activity 重建后的画面与输入 |
| [x] M7.6 生命周期 | 统一尺寸变化、异步分离、设备恢复、多控件和异常回滚，验证必要的兼容合成 | §4 的所有权规则与 §7 的压力场景通过，无挂起消费者或持续资源增长 |
| [x] M7.7 原生依赖 | 锁定匹配的绑定和运行时，做首帧探测、失败注入与音频、字幕依赖选型 | Windows 验证加载、首帧和释放，Android 检查发布包中的库及 ABI。保留版本、许可和探测结果 |
| [x] M7.8 独立消费 | 生成本地包，在仓库项目引用之外还原。Windows 发布运行，Android 构建打包 | 形成 §7 的逐平台验收表，记录体积、异常、未验证项与证据位置 |

## 4. 控件和渲染接口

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
3. 沿用 [ISharedTextureRenderEngine](../../Banned.Video.Core/Services/ISharedTextureRenderEngine.cs) 的 `IsSharedTextureSupported`、`AttachSharedTarget`、`GetSharedTextureSlots`。每次附着只导入一次各槽位。全部导入成功再发布视觉对象，部分失败逆序释放。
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

### 4.4 核查实际路径

- [VideoView](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.cs) 默认请求 `SharedComposition`。按 [PresentationDiagnostics](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.Composition.cs) 的 `Path` 区分 `GpuShared`、`CpuReadback`、`DirectSwapchain` 和无活动目标的 `None`。同一控件切换路径时按世代记录帧数和回读字节的增量，累计值跨附着保留。
- [VulkanContext](../../Banned.Video.Vulkan/Services/VulkanContext.cs) 单独探测 Win32 表面扩展。`InitializeDeviceWithoutSurface` 的离屏分支只需图形队列，无需呈现队列或 Swapchain。已接入可移植设备枚举和 `VK_KHR_portability_subset` 探测。D3D11 导出与显式直出仍限 Windows。
- [内部回读契约](../../Banned.Video.Core/Services/IReadbackRenderEngine.cs)与共享目标互斥。[VulkanReadbackTarget](../../Banned.Video.Vulkan/Services/VulkanReadbackTarget.cs) 复用一个受 Fence 保护的槽位，要求颜色附件可作传输源、回读内存可见且一致。优先 BGRA8，RGBA8 在复制时交换红蓝。宿主先尝试把已完成帧写到不透明 `Bgra8888` 位图，按实际行距逐行复制，再尝试提交。槽位忙则跳过。排空成功前不重新附着。
- 每次有效回读计 `宽 × 高 × 4` 字节，排除行尾填充。`LastReadbackLatency` 从提交计到宿主复制结束，包含轮询间隔。另测合成器更新、UI 分配和实际帧耗时，不能由该值推断端到端显示延迟。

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

### 5.1 平台代码边界与复测顺序

[独立消费者入口](../../Banned.Video.Consumer/Program.cs)按桌面或 Android 生命周期挂载[同一测试页](../../Banned.Video.Consumer/Presentation/Controls/ConsumerPage.cs)。分别保存合成和探测结果。即使 FFmpeg 尚未适配，也要记录已运行的合成用例；不能把整页成功从中推导出来。[原生加载器](../../Banned.Video.FFmpeg/Utils/FFmpegLibraries.cs)只接受 Windows x64 和 Android ARM64，Linux、macOS、iOS 都还缺对应的原生资产、加载策略与替换实验。

| 平台 | 现有边界与缺口 | 环境就绪后的复测 |
| --- | --- | --- |
| Linux X11 | Avalonia.Desktop 12.2.1 带 Avalonia.X11。可复用无表面 Vulkan 和位图宿主。未接入 DMA-BUF 或 opaque FD 导出、导入和同步 | 在原生 X11 记录会话、显示服务、实际 GLX / 软件后端及 Vulkan 设备。先验位图，再按下述 FD 清单验证共享。加载对应 SONAME，核对动态依赖及搜索路径 |
| Linux Wayland | [Avalonia Linux 说明](https://docs.avaloniaui.net/docs/platform-specific-guides/linux)中默认桌面探测走 XWayland。当前消费者未引入 `Avalonia.Wayland` 或显式调用 `UseWayland()`，没有原生 Wayland 构建证据 | 独立 Linux 宿主显式选择 Wayland，记录合成器、连接协议、EGL 后端和分数缩放。在禁止 X11 回退的会话运行，另存 XWayland 对照。不能仅以 `WAYLAND_DISPLAY` 或宿主自身的 DMA-BUF Swapchain 判定视频共享 |
| macOS | 有桌面入口、Avalonia.Native 和 Vulkan portability 探测。未交付 MoltenVK、FFmpeg 动态库、签名应用或 IOSurface 互操作 | 在 Apple Silicon 上按 [MoltenVK 指南](https://github.com/KhronosGroup/MoltenVK/blob/main/Docs/MoltenVK_Runtime_UserGuide.md)选择加载器和正确切片。核对应用包内依赖、`@rpath` 与签名。先测枚举和离屏回读，再验 IOSurface 格式、设备一致性、跨 API 完成信号和最后引用释放。覆盖 Retina 缩放与窗口重建 |
| iOS | 无 `net10.0-ios` 应用入口或签名配置。桌面生命周期和 Android Activity 不能充当 iOS 宿主。尚缺 MoltenVK、FFmpeg Framework、IOSurface 导入与同步 | 在配套 Xcode、iOS workload 和签名环境中用单视图生命周期挂载测试页，分开构建模拟器和 `ios-arm64`。核对 XCFramework 切片、动态 Framework 嵌入签名、裁剪后符号与重新链接条件。真机验证冷启动、旋转、挂起恢复、跨页销毁、重建和首帧 |
| Android | [应用项目](../../Banned.Video.Consumer/Banned.Video.Consumer.csproj)指定 API 29 起的 Android 目标，由应用与 Activity 提供宿主。AHardwareBuffer 尚无生产者和消费者实现 | 先按 §7.3 检查 ARM64 包。安装前记录 ABI、API、页大小和 Vulkan 版本。采集 `VideoConsumer` 日志，复测触控、旋转、暂停、Activity 重建、退出及资源归还。模拟器记录宿主转译和实际 ABI，另测 16 KB 真机 |

Linux 外部资源逐槽核对设备 UUID、格式与内存类型。DMA-BUF 另记 DRM fourcc、modifier、各平面的 FD、offset 和 stride。opaque FD 按 Vulkan 对应句柄类型单独协商。记录同步 FD 或外部信号量的类型、导入是否消耗所有权、图像布局与队列归属转换。正常提交、部分导入失败、取消和关窗后分别核对进程 FD 数与未归还槽位。两种 Linux 宿主均执行 §7.2，分别记录兼容路径成本。

## 6. FFmpeg 与单包交付

### 6.1 绑定和原生库

- 以 [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) 和 [DevEnvy 分平台包](https://github.com/devenvy/ffmpeg-dotnet) 为候选版本来源。锁定同一 FFmpeg 主次版本系列的确切包版本，记录实际依赖树、RID、原生库名称及 ABI 主版本。默认选择 `DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.*`，核对实际构建标志与传递依赖，排除 GPL 和 nonfree 构建。
- 首先在独立探测应用中验证桌面动态库、Android 打包的原生库和 iOS 签名 Framework 的加载。区分绑定初始化失败、文件缺失、架构错误、符号缺失和 ABI 不匹配。使用发行产物验证裁剪与 AOT，避免依赖开发机 PATH 或已安装的 FFmpeg。
- 建议内部探测入口接收样本路径与取消信号，返回各库版本、构建与许可摘要、流信息、首帧尺寸、格式、时间戳和错误阶段。使用自制短片核对已知尺寸和首帧内容，成功、损坏文件、取消三条路径都要释放原生对象。禁止向 UI 或 Core 传递原生指针。
- **实施前的规则边界**　[AGENTS.md §4](../../AGENTS.md) 目前仅允许 Vulkan 互操作与上传层使用 `unsafe`。先验证无需新增指针代码的版本查询和绑定加载。若首帧调用确需自写 `unsafe`，须先经人工确认调整规则，范围仅限 FFmpeg 互操作层。不得把解码逻辑塞入 Vulkan 或擅改仓库规则。

#### 已选依赖与所有权

- [入口包](../../Banned.Video.Avalonia/Banned.Video.Avalonia.csproj)引入 Avalonia 12.2.1、Core、Vulkan（Vortice.Vulkan 3.4.0）和 [FFmpeg 适配包](../../Banned.Video.FFmpeg/Banned.Video.FFmpeg.csproj)。绑定使用 `FFmpeg.AutoGen.Abstractions` 和 `FFmpeg.AutoGen.Bindings.DynamicallyLinked`，均锁定 9.0.1.1。`DevEnvy.FFmpeg.Binaries` 与 `DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.{win-x64,android-arm64}` 均锁定 9.0.2.1800，对应 FFmpeg 9.0.2。
- **交付七库**　依次核对 `avutil 61`、`swresample 7`、`swscale 10`、`avcodec 63`、`avformat 63`、`avfilter 12`、`avdevice 63`。两套运行时的声明均列出 `--enable-shared --enable-version3`、`--disable-gpl` 和 `--disable-nonfree`。
- **文件首帧探测**　Windows x64 加载全部七库，只查应用目录和应用内 `runtimes/win-x64/native` 的 `<名称>-<主版本>.dll`。Android ARM64 [按顺序加载前六库](../../Banned.Video.FFmpeg/Utils/FFmpegLibraries.cs)，使用 `lib<名称>.so`。本地文件不需要设备采集，跳过依赖 `libcamera2ndk.so` 的 `libavdevice.so`，避免初始化相机栈。逐项核对已加载库的许可、配置、ABI 和所需符号。APK 仍须检查七库完整性，Android 设备库的动态加载未验。
- [FFmpegProbe.ReadFirstFrame](../../Banned.Video.FFmpeg/Utils/FFmpegProbe.cs) 限本地单视频流 Y4M，在原生调用之间检查取消。通过绑定的结构布局和 `Marshal` 读取数据，无新增 `unsafe`。返回前依次释放帧、包、解码器上下文和输入。绑定缓存入口地址，模块随进程存活，替换库和失败注入必须在独立新进程验证。

### 6.2 本地 NuGet 实验

1. 将当前工作区的库打入独立本地包源，以唯一预览版本还原。消费者在解决方案外创建，使用干净的包缓存，保留 Avalonia 平台启动依赖，只添加一个 `Banned.Video.Avalonia` 入口。禁止用 `ProjectReference`、手工复制动态库或全局搜索路径补齐依赖。
2. 先验证包级传递依赖。保持控件代码仅依赖 Core 中的渲染契约，检查生成的 nuspec、消费者资产清单与最终安装包。分别测量指定 RID 和未指定 RID 的还原量、发布量与重复库。若需平台专用打包，记录所需的最小差异，避免要求应用逐个安装依赖。
3. 消费端只需要目标平台正常的图形驱动和系统运行条件。内置 SPIR-V 随包交付，不要求安装 Vulkan SDK 或 `glslc`。外部 Hook 单独检查 `shaderc` 的加载和缺失诊断，基础画面不因其缺失而失败。
4. 核对 [FFmpeg 许可清单](https://ffmpeg.org/legal.html)、[LGPLv3 第 4 条](https://spdx.org/licenses/LGPL-3.0-only.html)及 [GPLv3 第 6 条](https://spdx.org/licenses/GPL-3.0-only.html)。逐版本保存第三方声明、许可证全文、对应源码及构建材料的交付方式。桌面验证兼容库替换，移动端检查实际随包声明、签名与重新链接条件。功能验收和最终分发合规分别记录。
5. M7 仅验证本地消费，不上传包。打包实验要证明可加载和调用，M10 再验收面向开发者的完整播放 API。

**许可材料核对**　[项目声明](../../Banned.Video.FFmpeg/Notices/FFmpeg.txt)记录托管绑定与 DevEnvy 托管包的 MIT 文本、原生 LGPLv3 库、兼容替换和修改调试说明。[传递打包规则](../../Banned.Video.FFmpeg/buildTransitive/Banned.Video.FFmpeg.targets)配合原生包交付两类文件。桌面查 `Notices/FFmpeg.txt` 和库旁的 `FFmpeg-THIRD-PARTY-NOTICES.txt`，无 RID 时分别查两套原生目录，Android 查 `assets/Notices/` 下两份文件。按 RID 与供应包根目录的 `THIRD-PARTY-NOTICES.txt` 比较 SHA-256，核对 LGPLv3、GPLv3 全文、组件清单、配置和补丁。

供应方声明指向 [9.0.2.18 对应源码包](https://github.com/devenvy/ffmpeg/releases/download/9.0.2.18/ffmpeg-9.0.2-sources.tar.gz)及[构建定义](https://github.com/devenvy/ffmpeg/tree/80f33ee5a69dbd58ef998b9c7adbeadd7759604d)。本地核对声明与库替换只覆盖 M7 实验。分发前仍需逐版本验证源码归档、补丁与二进制对应关系，随产物提供可持续取得的源码和重建说明，核对各组件许可、应用条款、修改调试、重新链接及适用的安装与签名材料。

### 6.3 音频与字幕选型输出

M7 只做选型。下表的体积指相对同一 RID、同一发布配置的新增资产。候选库未单独打包或跑 AOT，不能从 FFmpeg 总体积推算新增字节数。M9、M12 需各自保留基线与增量的压缩包、去符号安装体积、重复库和启动工作集，逐 RID 在裁剪后的实际应用中验证加载、调用与释放。

#### M9 音频输出

| 方案 | 五端资产、许可与体积 | AOT、设备行为与维护成本 |
| --- | --- | --- |
| **首选 [miniaudio](https://miniaud.io/)**，只做 PCM 输出 | 选 MIT-0。按 RID 自建精简 C 接口库，Windows 用 WASAPI，Linux 试 PulseAudio / ALSA，Android 试 AAudio，macOS 与 iOS 用 Core Audio。关闭重复的解码、编码与引擎模块 | 由原生端消费预分配环形缓冲，托管端批量送帧，避免音频实时线程逐帧回调托管代码。只维护一套接口，仍需维护五端构建、断开通知和设备重开。核验[实际协商的周期和格式](https://miniaud.io/docs/manual/index.html) |
| **备选 [SDL3 Audio](https://wiki.libsdl.org/SDL3/CategoryAudio)** | [zlib 许可](https://www.libsdl.org/license.php)。五端需匹配的 SDL3 动态库或 Apple Framework，若宿主已有兼容版本先测复用，否则核算整库与平台启动依赖 | 用 C 音频流送入 PCM。默认逻辑设备支持自动迁移，指定物理设备需处理拔出。验证裁剪、事件分发、移动端初始化与 Avalonia 共存。[排队字节](https://wiki.libsdl.org/SDL3/SDL_GetAudioStreamQueued)仅反映流内输入 |
| 平台原生接口，供时钟精度或路由受限的平台替换 | Windows [WASAPI](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclock-getposition)、Linux [PipeWire](https://docs.pipewire.org/group__pw__stream.html)、Android [AAudio](https://developer.android.com/ndk/guides/audio/aaudio/aaudio)、macOS / iOS [Core Audio](https://developer.apple.com/documentation/coreaudio)。优先调用系统库，按平台 SDK 条款核查，另带 Linux 客户端库时核对[随库许可](https://github.com/PipeWire/pipewire/blob/master/COPYING) | 额外资产以绑定和适配层为主。需分别验证静态 COM 绑定、C ABI 和 Apple 平台绑定。可单独读设备位置和处理路由，维护成本最高 |

选择 miniaudio 是为了共用输出接口，并把解码与重采样留给 FFmpeg。先验证能否稳定获得已播放位置。以带时间标记的音视频脉冲测回环延迟、长时漂移和欠载，分别记录应用队列、设备缓冲和硬件时间戳。缺少可靠时间戳时校准估计误差，不能把已提交帧数当作已播放帧数。切换蓝牙或默认设备、拔出指定设备时停送、重开、重新协商格式和时钟。移动端额外测 [Android 音频焦点](https://developer.android.com/media/optimize/audio-focus)与 [iOS 会话中断](https://developer.apple.com/documentation/avfaudio/avaudiosession/interruptionnotification)，只在系统允许且用户仍请求播放时恢复。

#### M12 字幕与字体

**首选独立 [libass](https://github.com/libass/libass) 渲染 ASS/SSA。** 以播放时钟和字幕延迟驱动[公开 API](https://github.com/libass/libass/blob/master/libass/ass.h)。按轨道加载样式、事件和容器字体附件，调用 `ass_add_font` 注册内存字体。按 `ass_render_frame` 返回顺序、位置、覆盖率和颜色透明度合成，下一次渲染前完成必要的复制。缓存未变化区域，按视频显示矩形和物理像素定位，独立字幕层位于视频上方、交互控件下方，避免读回视频纹理。图形字幕另走位图层。

**备选为宿主文本排版与位图叠加。** 复用 Avalonia 的文本、字体和位图 API，新增原生资产最少，需验证发布后字体资源与排版结果。可用于纯文本或已解码的图形字幕，无法完整保留 ASS 动画、绘图、卡拉 OK 与复杂样式。降级必须可见，完整 ASS 验收仍需通过。

| 核查项 | 交付与复测要求 |
| --- | --- |
| 依赖与体积 | 两个已选 DevEnvy RID 的 `THIRD-PARTY-NOTICES.txt` 均列出静态链接的 libass 0.17.5、FreeType 2.15.0、HarfBuzz 15.1.0、FriBidi 1.0.18。`--enable-libass` 只能证明 FFmpeg 构建启用了该组件。单独调用 libass 仍须交付可绑定的 ABI，检查与 FFmpeg 及宿主重复的字体引擎 |
| 许可 | libass 保留 [ISC 声明](https://github.com/libass/libass/blob/master/COPYING)，[FreeType](https://freetype.org/license.html) 选 FTL 并署名，[HarfBuzz](https://github.com/harfbuzz/harfbuzz/blob/main/COPYING) 保留 MIT 类及数据声明，[FriBidi](https://github.com/fribidi/fribidi) 按所选构建的 LGPL-2.1-or-later 核查源码、修改与重新链接。字体文件独立核查嵌入及再分发权，媒体附件仅限该媒体使用 |
| 五端字体回退 | Windows DLL 试 DirectWrite，Linux SO 试 [Fontconfig](https://fontconfig.pages.freedesktop.org/fontconfig/fontconfig-user.html) 并检查字体配置与缓存，macOS 动态库试 CoreText。Android ARM64 SO 与 iOS 签名 Framework 先用附件和授权后备字体，另验系统字体访问及提供器支持。桌面结果不能外推移动端 |
| AOT 与维护 | 直接绑定稳定 C 接口，核对结构布局、内存寿命与裁剪后符号。多库需随 RID 维护构建、版本和许可。验证缺字、中日韩混排、阿拉伯文双向排版、字体重名、切轨与定位后的缓存失效，以及多实例附件隔离。对照自制样本的字形、位置和透明度，记录字体包大小与峰值内存 |

## 7. 验收步骤与记录

### 7.1 开发机回归

Windows 真窗口验收只使用空闲的 2560×1600、150% 副屏。运行前确认唯一匹配且为副屏，首帧前定位、禁止激活，沙盒与消费者串行执行。若布局变化、选屏不确定或可能影响 1080p 主屏，停止窗口测试并重新核实。

```powershell
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.slnx -c Debug --no-build
dotnet build Banned.Video.slnx -c Release
dotnet test Banned.Video.slnx -c Release --no-build
dotnet run --project Banned.Video.Sandbox -c Debug --no-build -- --selftest=m7-debug.txt --selftest-screen=2560x1600@150%
dotnet publish Banned.Video.Sandbox -c Release -r win-x64 -p:PublishAot=true
```

再从实际发布目录启动 NativeAOT 产物，用相同选屏参数生成独立报告。Windows 沙盒显式保留直出回归入口，避免更改控件默认值后漏测 M1～M6。其他平台使用对应原生宿主执行相同的合成场景，Android 首版允许 Mono AOT。移动端报告记录设备型号、系统版本、ABI、签名安装与退出结果。

另起三个进程，分别追加 `--selftest-m7-only` 和 `--selftest-backend=angle`、`--selftest-backend=vulkan` 或 `--selftest-backend=software`，各用不同报告路径。专项不替代全量自检。每次核对实际路径、失败原因、退出码和跳过原因。

**独立消费者复测**　从仓库根目录用 PowerShell 7.4+ 运行 [Test-Packages.ps1](../../Banned.Video.Consumer/Test-Packages.ps1)。同一轮共用唯一预览版本。Android 步骤要求已配置对应 workload、`ANDROID_HOME` 与 `JAVA_HOME`。

```powershell
$version = "0.1.0-m7.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))"
foreach ($target in 'Pack', 'Portable', 'Windows', 'NativeAOT', 'Android') {
    ./Banned.Video.Consumer/Test-Packages.ps1 $target $version
}
```

在 `artifacts/m7/<版本>/<目标>/` 核对 `build.log`、`app/obj/project.assets.json`、`packages.txt`、`output.csv` 和 `summary.json`。[资产检查](../../Banned.Video.Consumer/Test-Assets.ps1)验证独立缓存、版本、重复库和声明。逐目标框架核对直接依赖，Banned.Video 系列仅允许 Avalonia 入口，不能直接补入 FFmpeg 绑定或原生包。[Android 检查](../../Banned.Video.Consumer/Test-AndroidAssets.ps1)还需逐项复核 APK 内 ELF 架构、`DT_NEEDED`、`PT_LOAD`、ZIP 对齐、签名与清单，并与锁定版本的原生 nupkg 逐库比较 SHA-256。

桌面从各自 `output/` 启动 `Banned.Video.Consumer.exe --probe <报告路径>`，再用 `--selftest <独立报告路径> "2560x1600@1.5,1920,0"` 验合成和首帧，选屏参数仅限上次核实的副屏位置。要求报告中的交付帧在按钮命中前后均前进，无直出句柄，路径和回读字节一致。`--probe` 单独成功不能证明 GUI 工作。基础画面另在没有开发机 SDK 和 shaderc 的运行环境验证，单独记录外部 Hook 缺库诊断。

Android 安装前后比对签名包哈希。按 `VideoConsumer` 日志的 `Page`、`Run` 分组，区分自动命中 `AutoClick` 和输入事件 `InputClick`。首轮成功后继续观察 `Frame`、`Delivered`、`Swapped` 和实际画面。暂停后检查 `Drained EngineDisposed=True`、`Attached=False`，恢复后核对新一轮出帧。分别测试同页恢复、旋转及 Activity 重建，保留退出和清理结果。

### 7.2 新增用例与通过标准

| 测试组 | 操作 | 通过标准 |
| --- | --- | --- |
| NUnit 契约 | 模拟适配器不匹配、无同步、部分导入失败、过期回调、重复分离及取消 | 路径选择确定，回滚无重复释放，旧世代不影响新目标，排空失败不允许重新附着 |
| 合成与输入 | 动态帧计数、四色图、半透明控制栏（Alpha = 0xB3）、圆角、弹幕和点击按钮 | 帧号持续前进，四区颜色与通道序正确。复用 [M6 自检](../../Banned.Video.Sandbox/Services/SelfTestRunner.Composition.cs) 的混合与裁剪判据，混合有效采样至少 64 个，超差比例不超过 2%。按钮命中且视频不遮挡 UI |
| 布局与生命周期 | 双控件并存，反复切页、零尺寸、恢复、缩放、旋转、后台恢复及关闭 | 两个控件互不影响。建议每个适用场景至少 20 轮，恢复后画面更新，排空后无在途令牌和遗留句柄 |
| 失败恢复 | 禁用共享能力、模拟上下文丢失、切换引擎、制造槽位耗尽 | 暂停或跳过当前提交，有明确诊断，恢复或降级后仍可交互。默认路径从不创建原生视频子窗口 |
| 性能与验证层 | 固定尺寸预热后记录帧耗时、引擎和 UI 分配、GPU 复制与 CPU 回读 | 构建零错误零警告。Debug 验证层零 Error / Warning，渲染引擎稳态 0 B/frame。GPU 共享路径零 CPU 回读，UI 分配、GPU 内部复制和兼容路径成本单独报告 |
| 原生依赖与消费 | 干净还原、目标设备安装、首帧探测、缺库和不匹配版本 | 正常样本结果符合预期，失败时能定位到库与阶段。没有手工补库、开发机隐式依赖或未说明的许可材料缺口 |

### 7.3 M7 关闭条件与验收结果

- [x] 通用契约和 NUnit 回归通过，音频与字幕选型有记录。共享代码没有新增 Win32、桌面生命周期或特定动态库文件名假设。
- [x] Windows 真机完成 §7.1 和 §7.2 适用项，独立消费者通过本地包运行合成、交互和 FFmpeg 首帧探测，记录发布与 NativeAOT 结果。
- [x] Android 独立消费者使用同一入口包生成 ARM64 APK 或 AAB。保存构建日志、产物位置和清单，核对目标 ABI、实际包含的 FFmpeg 及其依赖、绑定版本、重复或缺失库、原生库对齐与许可材料。只有构建日志而无应用包不能通过。无真机时，动态加载、首帧、旋转恢复与 16 KB 设备运行均保留待验。
- [x] Linux、macOS、iOS 逐项记录现有实现、尚缺的适配、可取得的构建证据及复测条件。不能运行的测试保留具体原因。

以上四项已通过，M7 主线完成。未完成的平台实现和补验项已登记在[总计划 §5](../../PLAN.md#deferred)。各平台运行结论以 §7.4 为准。

<a id="m7-results"></a>

### 7.4 逐平台验收表

各格按子项分别填写“未实现 / 已实现待验 / 通过 / 失败 / 不适用”，不适用须注明依据。结果附版本、设备、实际路径和报告位置。模拟器、交叉编译和实机各自记录，跳过项不计通过。历史 M6 通过记录不替代 M7 实测。

**2026-12-12 验收结论。** 全量构建、NUnit、Windows Debug 与 NativeAOT 沙盒均通过。本地包 `0.1.0-m7.final1` 已通过三种桌面消费者实测和 Android ARM64 打包核验。REDMI K Pad 同版实测完成，CPU 回读有明显性能限制，详见 §7.10。

| 目标 | 编译 / 打包 | 安装 / 实机 | 合成 / 输入 | GPU 共享 | 生命周期 | FFmpeg / AOT | 单包与许可材料 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Windows x64 | Debug / Release 通过 | 沙盒与三种消费者实机通过 | 共享、回读与应用内按钮命中通过 | ANGLE 通过，Vulkan 与软件宿主走回读 | 沙盒两条路径各 20 轮，消费者排空通过 | 七库、首帧与 NativeAOT 运行通过 | 四库传递还原与声明核对通过 |
| Android ARM64 | 签名 APK 通过 | K Pad 安装、启动和卸载通过 | 回读、输入及换色状态通过，像素待验 | 未实现 | 旋转、同页恢复和重建各 1 轮，7 次排空通过 | Mono AOT，六库首帧通过 | 七库、依赖、声明和对齐通过 |
| MuMu · x86_64 转译 ARM64 | 使用 ARM64 包 | 安装和冷启动通过 | 无 Vulkan 物理设备，合成失败，输入待验 | 未实现 | 待验 | `a6` 崩溃，`b1a` 首帧通过 | 复用 Android 产物 |
| Linux X11 | x64 交叉编译通过 | 待验 | 通用回读已实现待验 | 未实现 | 待验 | 原生库未适配，AOT 待验 | 仅交叉构建 |
| Linux 原生 Wayland | 专用宿主未实现 | 待验 | 通用回读待验 | 未实现 | 待验 | 原生库未适配，AOT 待验 | 待验 |
| macOS ARM64 | 交叉编译通过，签名打包待验 | 待验 | MoltenVK 集成待补 | 未实现 | 待验 | 原生库未适配，AOT 待验 | 仅交叉构建 |
| iOS ARM64 | 宿主未实现 | 模拟器和真机均待验 | MoltenVK 集成待补 | 未实现 | 待验 | Framework 未适配，AOT 待验 | 待验 |

### 7.5 构建与 Windows 实机

**构建。** 证据目录为 `artifacts/m7-final/20261212-212115031/reports/`。Debug、Release 均零警告、零错误，`Debug.trx` 和 `Release.trx` 各 995/995，测试清单一致。140 个输入文件在构建、测试及发布阶段的 10 次哈希快照一致。`assemblies.csv` 确认 Core 无 UI、图形或 FFmpeg 引用，Vulkan 无 UI 引用。`AOT-publish.log` 和 `shaders.csv` 记录 win-x64 NativeAOT 发布成功，七个内置 SPIR-V 均通过 Vulkan 1.1 校验且已内嵌。

**实机。** NVIDIA GeForce RTX 5070 Ti Laptop GPU，Avalonia 12.2.1，2560×1600、150% 副屏，物理左上角 `(1920, 0)`。报告位于 `artifacts/m7-sandbox/`，同名 `.monitor.log` 记录实际命令、窗口位置和退出码。以下进程均退出 0。

| 报告 | 主路径 | 通过 / 失败 / 跳过 |
| --- | --- | --- |
| `r3-final-full-debug-20261212-212449792.txt` | 默认共享，含 M1～M6 与直出回归 | 159 / 0 / 0 |
| `r3-final-full-aot-20261212-212758680.txt` | `win-x64/` 发布目录，默认共享 | 157 / 0 / 2 |
| `r3-final-angle-20261212-212152806.txt` | D3D11 NT Handle、KeyedMutex、LUID 匹配 | 25 / 0 / 0 |
| `r3-final-vulkan-20261212-211940242.txt` | 不支持所需 D3D11 句柄，回读 | 21 / 0 / 4 |
| `r3-final-software-20261212-212046091.txt` | 合成器未提供 GPU 互操作，回读 | 21 / 0 / 4 |

NativeAOT 仅跳过 M5、M6 的 Debug 专用验证层检查，两项均在 Debug 全量通过。Vulkan 和软件宿主均跳过自动回退后恢复共享、共享槽位耗尽、共享坏帧恢复和恢复 GPU 共享。两者恢复默认回读路径时按世代验证回读增量。三组专项共 3,378 次窗口检查，未发现越界或抢焦点。

- **画面与交互。** 每组默认和禁用共享场景各取 1,712 个 `0xB3` 混合样本，超差比例均为 0。四色、帧号、圆角裁剪与[按钮命中](../../Banned.Video.Sandbox/Presentation/Controls/CompositionScene.cs)通过，使用应用内点击逻辑，未注入系统鼠标事件。
- **生命周期。** 双控件切页、零尺寸、缩放、隐藏恢复、排空、销毁和交换各 20 轮。销毁前无残留回读目标，Debug 验证层零错误、零警告。模拟上下文失效后保持画质选项、MAIN Hook 激活和红蓝互换像素。ANGLE 自动回读后重新协商恢复共享，世代 1 → 2，回读量不再增长。`IsLost` 用 NUnit 注入，未制造物理设备故障或测试跨屏 DPI 切换。
- **背压和坏帧。** 三个共享槽位占满 30 拍后原世代恢复，持有数归零。共享路径拒绝超宽 NV12 后跳过 32 拍，下一拍提交 P010，原世代恢复交付。回读路径也在下一张合法帧恢复，两条路径彩条最大偏差为 0。

| 全量稳态（960×540） | 帧间隔 ms | 引擎最大 B/帧 | UI 含测试逻辑 B/帧 | 总回读 B | 最后一帧回读延迟 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Debug 共享（80 帧） | 16.921 | 0 | 8,964.9 | 0 | 不适用 |
| Debug 回读（80 帧） | 17.724 | 0 | 9,615.7 | 165,888,000 | 16.465 |
| NativeAOT 共享（81 帧） | 23.908 | 0 | 7,730.3 | 0 | 不适用 |
| NativeAOT 回读（81 帧） | 21.977 | 0 | 7,640.2 | 167,961,600 | 16.072 |

按交付字节折算，共享路径没有图像到缓冲区复制，兼容路径每交付一帧复制一次，未直接测量合成器或驱动内部复制。

### 7.6 独立消费与原生资产

证据根目录为 `artifacts/m7/0.1.0-m7.final1/`。打包清单 `frozen-inputs.sha256` 的 85 个文件与 §7.5 构建快照逐项一致。`feed.csv` 和 `restore-audit.json` 记录四组独立空缓存、零后备目录，四个预览包的 SHA-256 各自与包源一致。直接引用的 Banned.Video 包仅有 Avalonia，各组 `direct-dependencies.log` 合计拒绝 32 个[错误依赖组合](../../Banned.Video.Consumer/Test-DirectDependencies.ps1)。

| 目标 | 缓存包数 | 还原 MiB | 发布 MiB |
| --- | ---: | ---: | ---: |
| Portable（无 RID） | 35 | 378.72 | 498.51 |
| Windows（win-x64） | 38 | 466.46 | 161.12 |
| NativeAOT（win-x64） | 42 | 507.52 | 167.88 |
| Android（android-arm64） | 90 | 341.29 | 56.02 |

数据取自 `summary.json`。还原量为缓存内 nupkg 字节合计，桌面发布量扣除 PDB，Android 仅计签名 APK。`native-assets.csv` 中 43 个原生文件均与供应包哈希一致。无 RID 产物同时带 Windows 与 Android 资产。三个桌面目标均无 `glslc` 或 `shaderc`。沙盒 Debug 全量运行从 SDK 加载了 `shaderc_shared.dll`，见 §7.5 构建目录的 `gui-debug-modules.csv`，独立缺库验证见 §7.9。

**Windows 独立消费者。** 从各目标 `output/` 串行启动，EXE 哈希与 `executables.csv` 一致。三组均以 `GpuShared` 交付 1200×675 画面，回读 0 B，应用内自动点击一次后 `Swapped=True`。均已排空、释放引擎并分离控件，`Composition=True FFmpeg=True`，退出 0。报告位于 `artifacts/m7-sandbox/`，同名 `.monitor.log` 共 54 次检查，窗口均留在 §7.5 副屏，未抢前台。交付按呈现回调计，同一源帧可交付多次。

| 报告 | 提交源帧 | 交付计数 |
| --- | ---: | ---: |
| `consumer-final1-Portable-20261212-213232609.txt` | 15 | 17 |
| `consumer-final1-Windows-20261212-213235676.txt` | 16 | 18 |
| `consumer-final1-NativeAOT-20261212-213238805.txt` | 11 | 17 |

**桌面首帧。** 三组窗口报告及各目标的 `probe.txt` 均记录七库加载成功。[受控样本](../../Banned.Video.Consumer/Utils/MediaSample.cs)解出 16×16、`yuv420p`、PTS 0，亮度和 20,736。七库按 §6.1 顺序为 61.1.102、7.1.102、10.1.102、63.1.102、63.1.102、12.1.102、63.1.102，均自报 LGPL v3 或更高版本。单独的 NativeAOT 故障实验见 `Banned.Video.FFmpeg/obj/check/FFmpeg-probe.txt`。兼容替换 9.0.1.900 后首帧一致，损坏输入在 `OpenInput` 返回 -22，取消返回 `Cancelled`，主版本 60 的 avutil 和缺库分别触发 `Compatibility` 与 `MissingLibrary`。

**Android 包。** `Android/output/org.banned.video.consumer-Signed.apk` 为 58,737,921 B，SHA-256 为 `7CE7231896BDBF3AF686FFC398D9CE66914E93D847DD830346D9931C7E30A50F`。minSdk 29、targetSdk 36，仅 `arm64-v8a`，v3 签名通过。85 个 ELF 含 65 个 Mono AOT 镜像、七个 FFmpeg SO 和 `libc++_shared.so`，未发现重复库或未解析的非系统依赖。ELF 与 ZIP 16 KB 对齐通过，`assets/Notices/` 含两份声明。详见 `Android/apk.*`。`apk.ffmpeg.json` 七库哈希全部匹配，`library-swap.log` 成功识别[两库互换与七库轮换](../../Banned.Video.Consumer/Test-AndroidLibrarySwap.ps1)。声明和包内容核验仅覆盖本地实验，分发前核查见 §6.2。

### 7.7 Linux 与 Apple 的构建证据

在 Windows 上使用 .NET SDK 11.0.101，复制 `0.1.0-m7.a6` 版 `Portable/app/` 源文件、项目与清单到独立临时目录，复用 `Portable/packages/` 和本机缓存。对 `linux-x64` 和 `osx-arm64` 分别执行 `dotnet build Banned.Video.Consumer.csproj -c Release -r <RID> --no-self-contained -p:PreviewVersion=0.1.0-m7.a6 -p:RuntimeFrameworkVersion=10.0.15`。两次均为 0 警告、0 错误。10.0.15 为本次离线验证使用的 apphost 版本。以下为临时构建的 `bin/Release/net10.0/<RID>/Banned.Video.Consumer` 记录，仅证明交叉编译及目标资产选择。

| RID | apphost 字节 | SHA-256 | 本次输出 |
| --- | ---: | --- | --- |
| `linux-x64` | 78,192 | `D547D36EE8EACB129B4DFCF2E737431E3ABFA72CFF718EA167383F3FC1E9F03C` | Avalonia.X11、SkiaSharp 与 HarfBuzzSharp SO，无原生 Wayland 启动依赖或 FFmpeg SO |
| `osx-arm64` | 123,976 | `CA8D7E8F969200DE58658ABE8E98317B997EB57277863377C5066CFE953F52B9` | AvaloniaNative、SkiaSharp 与 HarfBuzzSharp 动态库，无 MoltenVK 或 FFmpeg 动态库 |

本轮没有在 Linux 原生图形会话运行。Windows 环境缺少 Xcode、iOS workload 和 Apple 签名环境，未构建 iOS 应用或运行 Apple 宿主。复测条件及未实现部分见 §5.1。上述交叉构建仅覆盖 `a6`，未验证 `final1` 在这些 RID 上的运行。

### 7.8 三轮审查与回归索引

下表列出影响验收结论的修复。证据目录相对 `artifacts/`，定向测试已包含在全量回归中，不累加计数。

| 轮次 | 修复与复验重点 | 证据目录 |
| --- | --- | --- |
| 1 | 区分背压和停帧，保留缩放中的导入进度，校验回读尺寸和探测错误。跟踪排空、附着世代和回读增量，拒绝合成专项与 Hook 混用。补缺库诊断，调整 Android 加载顺序 | `m7-r1-render/`、`m7-r1-consumer/`、`m7-shaderc/r1/` |
| 2 | 区分 GPU 忙、导入取消和确定不支持，回读坏帧后保持目标。清除已恢复的瞬时错误，验证非默认画质、Hook 和排空状态。宿主有界等待，核对 APK 七库 | `m7-r2-render/`、`m7-r2-diagnostics/`、`m7-r2-sandbox/`、`m7-r2-consumer/` |
| 3 | 修复同拍诊断残留、共享坏帧误判和自动回读后重新协商，区分默认路径与 GPU 恢复。Android 持续提交，暂停排空、恢复重启，区分探测取消与失败，逐框架验证唯一入口包 | Debug / Release 定向 NUnit 均通过。`m7-r3-render/` 298/298，`m7-r3-view/` 45/45，`m7-r3-consumer/` 39/39 |

### 7.9 外部 Hook 缺库与补充对照

**缺库回退通过。** 在 Windows 独立进程中排除应用目录、PATH 和 SDK 环境变量，宿主解析器跳过默认 SDK 目录发现，确认系统加载失败。开发机仍安装 SDK。首轮 `artifacts/m7-shaderc/r1/pixels-missing*.log` 使用直接引用入口包 `0.1.0-m7.shaderc1` 的 NativeAOT 离屏程序。基础帧不加载编译器，外部 Hook 请求两帧仅尝试加载一次，公开错误指明缺库和回退。两种缩放模式下彩条、网格共 903,168 B 均与基础画面完全一致。

**诊断恢复通过。** 第二轮 `artifacts/m7-r2-diagnostics/reports/cpu-pixels-*.log` 验证坏帧恢复后新缺库错误可见。第三轮 `artifacts/m7-r3-render/reports/before-pixels.log` 复现同一拍清空 Hook 并从 NV12 切换到同尺寸 P010 后错误残留。修复后同目录 `cpu-pixels-bilinear.log` 和 `cpu-pixels-catmull.log` 均在 SwiftShader 上连续三帧匹配 P010 基线，诊断数为 0、`HookGraphBuildFailed=False`、`LastError=null`。以上为专项实验，未覆盖全新无 SDK 系统部署。

**有库严格纯色对照失败。** `artifacts/m7-shaderc/` 下的 `r1/pixels-control.log` 与 `check174/check.log` 记录 RTX 5070 Ti Laptop GPU 上 Hook 编译激活成功。默认 Catmull-Rom 加抖动时，每帧 112,896 个像素中 174 个红、蓝各低 1 码，退出 3。仅关抖动或仅改用双线性缩放均为 0 偏差。独立重放发现 1,396 处权重累加略低于 1，存入半精度后为 0.99951171875。用同一 GPU 实测该邻值的抖动量化结果，重建的 174 个位置和整帧字节完全匹配。未直接抓取原中间附件，不能据此推断驱动内部舍入实现。`a6` 与首轮结果相同，未直接运行 M7 前版本。本项为补充实验，严格纯色对照仍记失败，不影响 §6.2 的加载和缺库验收。§7.2 的 2% 仅适用于半透明混合。

### 7.10 Android 运行记录

日志目录为 `artifacts/m7-android/logs/`。合成和受控文件首帧分别判定。

**REDMI K Pad · final1。** 25079RPDCC，Android 17 / API 37，arm64-v8a，4 KB 页，Mali-G925-Immortalis MC12，设备 Vulkan 1.3.278。见 `kpad-final1-20261212-device.txt`、`kpad-final1-20261212-VideoConsumer.txt` 和 `kpad-final1-20261212-summary.txt`。安装包哈希与 §7.6 一致，冷启动 `TotalTime` 为 671 ms，测试后卸载成功。

- **持续交付与首帧。** 同一进程 7 次启动渲染、暂停和排空，均记录引擎已释放、控件已分离。其中 6 次合成和六库探测均通过，首帧 16×16、`yuv420p`、PTS 0、亮度和 20,736。另一次在第 4 帧暂停，未完成验收，不计通过。
- **输入。** 按 `Page/Run` 定位，冷启动 1/1 至少交付 665 帧。1/1 的 ADB 触屏注入和 2/2 的手动输入均触发 `InputClick`，下一帧均记录 `Swapped=True → False`。用户观察到疑似换色和竖屏，未截图比对颜色。
- **恢复。** 横竖屏往返 1 轮，3/1 竖屏 1880×3008 至少交付 136 帧，4/1 回横 3008×1880 至少交付 556 帧。同页暂停排空后，4/2 恢复到世代 2 并交付至少 136 帧。显式重建 Activity 后 5/1 交付至少 76 帧。中间版 `kpad-r2-20261212-device.txt` 中 20 次新建 Activity 仅验证短时交付，不能替代最终版多轮压力测试。
- **回读成本。** 合成器不支持 `D3D11TextureNtHandle`，全程走 `CpuReadback`，每帧回读 22,620,160 B。32 条周期及事件日志中的 `ReadbackMs` 范围为 190.57～284.65 ms。第 4 页首次运行在 92.926 秒内增加 480 帧，约 5.17 帧/秒。§7.2 要求持续交付并记录兼容路径成本，未设最低帧率。回读性能明显受限，不能据此认定播放流畅。未测物理刷新率或实际媒体播放性能。

**MuMu。** Android 12 / API 32，x86_64 转译 ARM64，4 KB 页。`mumu-a6-20261212-201114509.txt` 记录首帧探测发生 SIGSEGV，栈顶为系统 `libimg_utils.so` 的 `TiffWriter` 静态初始化。`mumu-b1a-20261212-202219123.txt` 中，隔离消费者跳过设备库、加载六库后首帧亮度和 20,736，崩溃未再出现。两次均无 Vulkan 物理设备，合成失败。该对照不能确定系统库内部根因。

### 7.11 平台补验范围

Android 仍需验证 16 KB 页设备运行、屏幕像素、持续负载下的多轮生命周期和 AHardwareBuffer 共享。16 KB 包对齐仅为静态检查。Linux 和 Apple 的宿主、运行与 GPU 互操作按 §5.1 分项补验，见[总计划 §5](../../PLAN.md#deferred)。
