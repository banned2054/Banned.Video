# PLAN.md — 全局架构与里程碑总表

> 本文件只记录 **顶层目标、模块边界、核心契约与各 Milestone 状态**。
> 具体阶段的设计、接口草案与验收步骤请写入 `Docs/`；完成后的阶段文档归档到 `Docs/Archive/`。
> 行为规范见 `AGENTS.md`，冲突时以 `AGENTS.md` 为准。

---

## 1. 项目愿景与定位

**`Banned.Video`** 的目标是面向 .NET 开发者的跨平台嵌入式媒体播放引擎。应用只需引用对应 GUI 框架的一个 NuGet 包（首个为 `Banned.Video.Avalonia`），即可通过普通控件播放视频，在同一窗口叠加半透明控制栏、字幕和弹幕。项目原创代码采用 Apache-2.0，第三方依赖保留各自许可。

**当前进度**　M1～M9 主线已完成。[M8 验收归档](Docs/Archive/M8-VideoDecoding.md) 与 [M8.5 Android 共享纹理合成](Docs/Archive/Android-SharedTextureComposition.md) 已收编视频解码与 Skia 三槽直采；[M9 验收归档](Docs/Archive/M9-AudioSync.md) 已完成双流音频解码/重采样/同步与路由恢复，并覆盖 Windows Debug/Release/NativeAOT 三产物实机回归、Android ARM64 完整打包签名与 Xperia 1 双轨自然结束（剩余 5 项平台与专项补验转入 [§5](#deferred)）。下一阶段推进 M10（Batch 10.1a 纯托管播放状态机已先期落地），交付本地音视频播放与 Avalonia 单包接入，M17 按已验证的支持范围准备稳定版 NuGet。

核心定位：

- **原生**：不托管在浏览器、不引入 WebGPU，直接对接 Vulkan 1.1 与各平台原生窗口/合成系统。
- **高画质**：以 mpv/libplacebo 级别为目标，提供 YUV 矩阵转换、HDR 色调映射、去色带、Bicubic 缩放、蓝噪声抖动。
- **可扩展**：mpv `.hook` 生态着色器（Anime4K、FSRCNNX、NNEDI3 等）可直接加载，用户运行时自行提供本地文件。
- **UI 解耦**：以 Avalonia 12 为首个宿主。控件适配应用已有的图形后端，开发者无需切换整个应用的渲染模式或自行管理视频子窗口。
- **五平台优先**：先用 Vulkan 1.1 建立共同的播放基线，再依次优化 Apple 和 Windows。共享库保持 .NET 10 NativeAOT 与 Trimming 兼容，Android 首版可用 Mono AOT。
- **洁净室**：所有算法依据公开标准独立实现，不翻译 LGPL 源码。

| 平台 | 五平台基线 | 原生优化目标 |
| --- | --- | --- |
| Windows | Vulkan | Direct3D（M19，届时评估 D3D11 / D3D12） |
| Linux | Vulkan（X11 / Wayland） | 继续使用 Vulkan |
| Android | Vulkan（参考 API 29+） | 继续使用 Vulkan |
| macOS / iOS | Vulkan 经 MoltenVK | Metal（M18） |

若 Apple 实机验证表明 MoltenVK 无法满足普通控件合成需求，可提前启动对应平台的 Metal 工作。自动模式优先使用已验证的平台原生后端，兼容时可回退 Vulkan。开发者也可显式选择后端。

<a id="platform-acceptance"></a>

### 1.1 平台验收与阶段完成（M7 起）

五个平台共用接口与行为目标。Windows 和 Android 是当前主开发平台。每个里程碑分别记录**主线交付状态**和**各平台验证结果**。

| 平台 | 当前验收范围 | 环境就绪后补验 |
| --- | --- | --- |
| Windows | 适用功能必须在实机运行，覆盖 Debug、发布产物及适用的 NativeAOT 回归 | 其他设备、驱动与显示环境 |
| Android | 必须构建并打包 ARM64 应用，检查 ABI、原生依赖和包内容。有真机时优先安装运行 | 加载、合成、生命周期及对应阶段功能 |
| Linux | 保持平台边界，条件允许时交叉构建或在 Linux 环境测试 | X11 / Wayland、GPU 互操作与实际播放 |
| macOS / iOS | 分别保留宿主、MoltenVK 和原生依赖适配边界。有 Apple 工具链时补构建、签名或模拟器验证 | 两端分别实测合成、播放和资源恢复 |

- **主线完成**：阶段交付、通用回归及适用的 Windows 实机、Android 打包必验项通过后，可标记 `[x]`、归档并进入下一阶段。缺少外部环境的工作按平台转入 §5。已知缺陷保留失败记录，不能以缺设备为由跳过必验项。
- **平台支持**：分开记录尚未实现、已实现待验、编译、打包、模拟器与实机结果。归档时注明具体能力、证据和复测条件。M17 的支持清单只列有相应验证证据的能力，不能从里程碑勾选推断五端均已可用。
- **平台专项目标**：M18 Metal 仍优先于 M19 Direct3D。缺少 Apple 环境时保留 M18 未完成，允许推进互不依赖的 Windows 工作。各专用后端都须在对应平台实测后才能完成。

<a id="acceptance-isolation"></a>

### 1.2 播放验收与日常使用（M8 起）

默认运行后台验收。真实设备与前台专项分开启动，运行前说明占用的屏幕、音频设备及预计时长。各组独立报告，阶段完成仍须满足 §1.1 和既有真窗口回归要求。

| 验收组 | 边界与证据 |
| --- | --- |
| 后台 | 不抢焦点、不开可见窗口、不截桌面、不打开音频设备。用帧数据、可控时钟、离屏回读，以及 M9 起的 PCM 和模拟设备验证功能，允许用户切屏、截图和播放其他媒体。 |
| 真实设备 | 单独验证实际呈现和设备时钟。M9 起 Windows 默认用 WASAPI 共享模式，不改系统音量、默认设备或其他应用会话。静音测试只验证实际经过的输出路径，不能证明声音正确。 |
| 前台专项 | 最终窗口像素、实际听感、回环测量与设备切换单独安排。先告知影响，确认用户方便再运行。系统混音录音不作为本应用音频正确性的默认依据。 |

性能与功能分开报告。仅在有证据表明取证受干扰时将对应项记为「受干扰，待复验」，保留原始结果并单独复验。未运行或受干扰的必验项均不能算通过。

---

## 2. 多项目架构与职责边界

```
Banned.Video.slnx
├── Banned.Video.Core        # 零图形 API 与零 UI 依赖的核心层
├── Banned.Video.Vulkan      # Vulkan 1.1 渲染后端（严禁引用 UI 框架）
├── Banned.Video.FFmpeg      # 原生依赖加载与受控首帧探测
├── Banned.Video.Avalonia    # Avalonia 12+ 薄 UI 适配层
├── Banned.Video.Sandbox     # Avalonia 画质验收沙盒
└── Banned.Video.Tests       # NUnit 单元测试
```

所有项目平铺在仓库根目录，不设 `src/` 与 `tests/` 中间层。
`Banned.Video.Consumer` 是解决方案外的独立验收应用，仅通过本地 NuGet 消费框架入口包。

### 2.1 `Banned.Video.Core`（零图形 API / 零 UI 依赖）

| 组件 | 职责 |
| --- | --- |
| `IVideoRenderEngine` | 粗粒度渲染后端契约：初始化、附着/分离呈现表面、渲染一帧、尺寸变更、释放、`SetHookShaders` 设置外部 `.hook` 着色器快照。`IsInitialized` 表示基础初始化完成（Vulkan 后端为 Instance 与诊断就绪），设备与呈现资源在附着对应目标时按需建立。 |
| `ISharedTextureRenderEngine` | 可选共享纹理呈现能力，管理目标与帧槽位交还。宿主释放消费者后调用 `DetachSharedTargetAsync()`，任务成功后方可重新附着或销毁引擎。 |
| `ISharedTextureProbe` / `ISharedFrameSubmission`（内部） | 区分共享能力缺失与探测故障，区分 GPU 暂忙、源帧被拒绝与异常停帧。 |
| `SharedTextureSlotExport` | Windows NT 句柄与 Keyed Mutex 键，或 Vulkan 不透明 POSIX 内存 FD、分配与布局信息、两枚消费同步信号量的 FD。成功导入前，POSIX FD 由获取导出的调用方持有。 |
| `IReadbackRenderEngine`（内部） | 可选离屏合成。宿主先取已完成帧，再尝试提交下一帧，分离排空成功后才能重用引擎。 |
| `NativeSurfaceHandle` | 纯值类型跨平台原生表面句柄（Win32 `HWND`/`HINSTANCE`、Xlib `Display`/`Window`、Wayland `Display`/`Surface`、Android `ANativeWindow`、Apple `CAMetalLayer`），用于解耦 UI 框架与渲染后端。 |
| `ColorPipelineMath` | BT.601/709/2020 矩阵、Limited/Full Range 展宽、10-bit 归一化与 `R8G8_UNORM` 解包、Catmull-Rom 权重、SMPTE ST.2084 PQ EOTF/OETF、BT.2100 HLG OETF/逆 OETF/OOTF、BT.2390 PQ 域 Hermite 滚降、CIE 1931 色域矩阵推导（BT.2020/BT.601 → BT.709）与保亮度去饱和、sRGB/BT.1886 EOTF/OETF、`ComputeHdrToneMapParameters` 与内容峰值、HLG OOTF 参考显示峰值的独立解析，以及 Deband 阶段参数解析（`ComputeDebandParameters`）、PCG-RXS-M-XS-32 空间哈希、源像素空间旋转正交对称采样偏移、三重保边度量与多半径累积解析、双线性 `CLAMP_TO_EDGE` 参考采样与 2D CPU 参考 `ApplyDeband`（SIMD 友好、零堆分配）。 |
| `MpvHookParser` | mpv `.hook` 文件解析（`//!DESC`、`//!HOOK`、`//!BIND`、`//!SAVE`、`//!WIDTH`、`//!HEIGHT`、`//!WHEN`、`//!COMPONENTS`、`//!OFFSET`）；`//!COMPUTE`、`//!TEXTURE`、`//!PARAM` 与未知指令显式报错并附带行号；跳过首个 `//!` 之前的注释头与 BOM、同一 Pass 支持多行 `//!HOOK` 累加、行尾 `//` 注释剥离、`//!BIND NATIVE` 与表达式运行时变量在解析期显式拒绝，并为不支持的挂接阶段产出 `HookDiagnostic`。`[GeneratedRegex]` + `ReadOnlySpan<char>`，源码 SHA-256 摘要随结果返回。 |
| `RpnEvaluator` | `.hook` 指令参数与 `//!WHEN` 条件的逆波兰表达式求值器：加载期 `Compile` 为 `RpnToken[]`，建图期 `stackalloc double[64]` 零托管堆分配求值，`//!WHEN` 按非零且非 `NaN` 为真。 |
| `MpvHookModels` | `.hook` 不可变模型：`MpvHookStage`、`MpvHookPass`（含与 `Stages` 对应的原始阶段名 `StageNames`）、`MpvHookShader`、`MpvHookShader.Diagnostics`（解析期信息/警告诊断）、`RpnToken`、`RpnOperator`、`HookSizeVariable`、`HookEvaluationContext`（含命名纹理尺寸回调）与 `HookDiagnostic`。 |
| `HookShaderSet` | 外部 `.hook` 着色器的不可变快照：按加载顺序保存引用，`With` 仅在引用序列变化时返回新实例并递增世代号，供 `SetHookShaders` 与渲染图失效判定共用。 |
| `SyntheticTestBench` | 合成测试帧生成（SMPTE 彩条、10-bit PQ 0–10000 nits 14 阶阶梯图与 1000 nits BT.2020 色块、10-bit HLG 阶梯与彩条图、斜线网格、1280×720 暗场渐变与细线文字画质验收图）；暗场图三分区为连续暗场渐变、64 条 2-LSB 粗量化对称阶梯与自研 5×7 点阵细线文字（高/中对比 1 px 与 2 px 笔画、细网格），支持四种像素格式与 SDR/PQ 两种模式，并暴露分区边界、逐列 / 逐条真值、理想中心对齐斜坡、文字元素矩形与字模像素查询供单元测试与真窗口自检共享。 |
| 帧与色彩元数据模型 | `VideoFrameDescriptor`（含可选 `HdrMetadata`）、`VideoFramePlane`、`VideoFrameData`、`VideoRenderOptions`（`ScalingFilter`、`PeakNits`、`TargetNits`、`TargetTransfer`、`ToneMappingEnabled`、`OverrideContentPeakNits`、`DebandEnabled`、`DebandIterations`、`DebandThreshold`、`DebandRange`、`DitherEnabled`）、`HdrMetadata`（MasteringDisplayMax/MinLuminance、MaxCLL、MaxFALL）、`HdrToneMapParameters`（Stage 4 预计算参数与直通判定，含与内容峰值独立的 `HlgReferencePeakNits`）、`DebandParameters`（Stage 2 参数与直通判定）、`DebandIterationEvaluation`（单轮保边评估结果）、`PixelFormat`（YUV420P/NV12/YUV420P10LE/P010）、`ScalingFilter`、`ColorPrimaries`、`TransferFunction`、`ColorRange`。 |

**约束**：不得引用 `Vortice.Vulkan`、Avalonia 或任何图形/UI API 程序集；必须可在纯控制台与单元测试环境中运行。

### 2.2 `Banned.Video.Vulkan`（Vulkan 1.1 渲染后端）

| 组件 | 职责 |
| --- | --- |
| `VulkanContext` | Instance / Device / Queue / 1.1 能力探测 / Validation Layer 启停；设备不可用标记（`IsDeviceUnusable` / `MarkDeviceUnusable`）与完成态未确认的在途资源托管队列（`RetainPendingResources` / `TryReleaseRetainedResources`），状态未确认期间禁止复用与销毁逻辑设备。 |
| `VulkanSwapchain` / `VulkanFrameSync` | 基于 `NativeSurfaceHandle` 的平台表面创建、Swapchain 重建、2 Frames in Flight、呈现同步（直出模式）。 |
| `VulkanSharedTextureTarget` | 供 UI 合成器导入的共享纹理呈现目标。M6 已验证 Windows DXGI，其他平台的共享路径从 M7 起分别验证。 |
| `VulkanReadbackTarget` | 无需窗口表面的离屏呈现目标，向宿主位图交付已完成的最终量化帧。 |
| `VulkanTexturePool` | 中间纹理与 Staging Buffer 生命周期、格式协商、按尺寸复用；源分辨率域 Ping-Pong 双缓冲 `RGBA16F`（`SourceA` / `SourceB`，按 `(帧槽, Ping-Pong 索引)` 平铺、各自独立跟踪布局；Deband 关闭时索引 1 存放色调映射输出，两者同时开启时 Deband 写索引 1、色调映射回写索引 0）与目标分辨率域 `RGBA16F` 中间纹理。 |
| `VulkanBlueNoiseTexture` | 64×64 `VK_FORMAT_R32_SFLOAT` 蓝噪声纹理：构造期创建图像 / 内存 / 视图 / 采样器（`Nearest` + `Repeat`）与容量 1 的独立描述符池并预填 Staging，`Upload()` 用一次性 `Transient` 命令池与 Fence 提交上传，按 `vkQueueSubmit` / `vkWaitForFences` 结果分流清理；设备丢失或完成态无法确认时标记设备不可用并把在途句柄登记到 `VulkanContext` 的挂起资源队列，禁止复用与该设备销毁直到完成态确认。常驻 `ShaderReadOnlyOptimal`，热路径零更新、零分配。 |
| `RenderPassCache` | `VkRenderPass` 按附件配置缓存与失效策略；`VkFramebuffer` 与实际附件视图、尺寸同生命周期。 |
| `StagingFrameUploader` | YUV/P010 平面上传、Stride 对齐、双帧槽持久映射 Staging Buffer、按帧世代跳过重复上传、按像素格式探测 16-bit 能力（`YUV420P10LE` 仅需 `R16_UNORM`，`P010` 另需 `R16G16_UNORM`）、缺失时回退 `R8G8_UNORM`。 |
| `VulkanGlsl450Rewriter` | 外部 `.hook` GLSL 改写：补全 `layout(set=0, binding=N)`、UBO/PushConstant、版本与扩展声明。 |
| `ShadercCompiler` | `[LibraryImport]` 调用 `shaderc`，SPIR-V 哈希缓存与持久化。 |
| `BlueNoiseLut` | 洁净室 Ulichney (1993) Void-and-Cluster 64×64 蓝噪声：进程内以环面高斯核与 `ArrayPool` 临时缓冲一次性构造 `0..4095` 秩表并缓存，暴露零均值居中偏移表（`(rank + 0.5)/4096 − 0.5`）、按 64 周期环绕的偏移查询与逐通道显式保住 `0.0` / `1.0` 端点的 CPU 有序抖动参考 `ApplyOrderedDither`；访问零分配。 |
| 内置 GLSL 450 着色器 | `Shaders/` 下的矩阵、Deband、HDR、缩放、抖动着色器源码与 MSBuild `glslc` 编译管线（含 `deband.frag` 单 Pass 多半径对称 4 点采样，与 `present_video.frag` 的同尺寸 `texelFetch` + `set = 1` 蓝噪声 + 逐通道端点保真抖动）。 |

**约束**：通过 `IVideoRenderEngine` 及其可选能力提供整帧渲染；严禁引用任何 UI 框架包；不向 Core 泄漏任何 Vulkan 类型。

### 2.3 `Banned.Video.Avalonia`（Avalonia 12+ 薄 UI 适配层）

- 包版本策略：锁定 Avalonia 12 大版本区间（`[12.0.0, 13.0.0)`），不兼容 Avalonia 11。
- 负责向操作系统/Avalonia 申请原生渲染宿主或合成视觉层，并将逻辑 `Bounds` 乘以 `RenderScaling` 转换为物理像素转发给渲染引擎（含最小化 0×0 保护）。
- 提供两种承载模式：
  - **直出宿主（M1 起步）**：基于 `NativeControlHost` 获取原生句柄并封装为 `NativeSurfaceHandle`，零拷贝直连 Swapchain，用于核心画质验证与全屏低延迟播放。
  - **合成宿主（M6）**：使用 Avalonia 12 的 `CompositionSurfaceVisual`、`CompositionDrawingSurface` 和 `ICompositionImportedGpuImage` 导入共享显存纹理，使视频成为支持半透明控制栏、OSD、圆角裁剪与弹幕叠加的合成层。
- **M7 控件契约**　默认合成，优先共享 GPU 纹理，无法共享时通过离屏回读合成，保持 UI 叠加、裁剪与输入行为。直出仅供显式选择和沙盒对照，禁止自动回退到遮挡 UI 的原生子窗口。控件只依赖 Core 渲染契约，入口包传递引入 Vulkan 和 FFmpeg。

### 2.4 `Banned.Video.Sandbox`（Avalonia 验收沙盒）

- 引用 `Core` + `Vulkan` + `Avalonia`（锁定具体 Avalonia 12.x 版本，确保构建可重复）。
- 提供实时开关与参数调优面板：管线各阶段开关、`PeakNits` / `TargetNits`、Deband 强度、缩放滤镜、测试图切换；M6 起增加视频上方半透明 UI / OSD / 弹幕叠加验收场景。
- 各阶段保留独立于 FFmpeg 的 `SyntheticTestBench` 合成帧回归和 `--selftest` 真窗口自检，可用 `--selftest-screen=<WxH>` 指定显示器。播放功能另用真实媒体和独立 NuGet 消费者应用验收。

### 2.5 `Banned.Video.Tests`（NUnit）

覆盖色彩数学、10-bit 归一化与回退决策、RPN 求值器、`.hook` 解析器、GLSL 450 改写器、`NativeSurfaceHandle` 契约校验。核心算法必须有数值断言（容差明确），不得只测"不抛异常"。

### 2.6 原生依赖、播放器与后续后端

- `Banned.Video.FFmpeg` 在 M7 负责原生库加载、版本校验与受控样本首帧探测，M8 扩展至持续解复用、解码和原生帧生命周期。配套使用同一 FFmpeg 版本系列的 `FFmpeg.AutoGen` 托管绑定和 `DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.*` 原生包，排除 GPL 和 nonfree 构建。
- `Banned.Video.Playback` 统一管理播放状态、时钟、队列、音画同步和轨道。GUI 适配包只处理控件、绑定、输入和宿主生命周期。Core 与渲染后端保持独立于 FFmpeg。
- 图形 API、硬件解码和控件呈现分别选择，按实际互操作能力组合。Vulkan、Metal、Direct3D 共用 `IVideoRenderEngine` 整帧契约、帧模型、色彩数学、画质配置与 Hook 解析。引入第二个后端时按实际重复提取共用逻辑，避免预建细粒度 RHI。

---

## 3. 固定渲染管线数据流

```
[Stage 0]   YUV/P010 Staging Upload    CPU -> staging buffer -> R8/R16 平面纹理
    |
[Stage 0.5] mpv .hook (LUMA)           用户外部亮度着色器，作用于原始亮度平面（YUV -> RGB 之前）
    |                                   -> R16F（或原精度亮度纹理）
[Stage 1]   YUV-to-RGB Matrix          BT.601/709/2020 + Limited/Full Range
    |                                   -> RGBA16F
[Stage 2]   Deband                     随机对称 4 点采样，缩放与 MAIN hook 之前
    |                                   -> RGBA16F
[Stage 3]   mpv .hook (MAIN)           用户外部 RGB 着色器，多 Pass 动态图
    |                                   -> RGBA16F
[Stage 4]   HDR EOTF + BT.2390 + Gamut + OETF
    |   ST.2084 PQ / HLG EOTF -> BT.2390 PQ 域 Hermite 滚降
    |   -> BT.2020 -> BT.709 色域映射 -> BT.1886 / sRGB OETF
    |                                   -> RGBA16F
[Stage 5]   Bicubic Scaling            Catmull-Rom 核
    |                                   -> RGBA16F
[Stage 6]   Blue-Noise Dithering       64x64 蓝噪声有序抖动，写入最终呈现目标前的最后一步
    |                                   -> Swapchain、共享纹理或离屏回读目标 (B8G8R8A8_UNORM / R8G8B8A8_UNORM)
```

**精度契约**：

- 所有中间 Pass 默认 `VK_FORMAT_R16G16B16A16_SFLOAT`；单通道用 `R16_SFLOAT`，双通道用 `R16G16_SFLOAT`。
- 10-bit 上传前按像素格式探测 16-bit 纹理能力（`YUV420P10LE` 需 `VK_FORMAT_R16_UNORM`；`P010` 另需 `VK_FORMAT_R16G16_UNORM`）；缺失时回退 `R8G8_UNORM` 打包采样。
- 只有 Stage 6 输出到最终 8-bit 呈现目标时才发生最终量化，兼容路径直接回读该结果。

---

<a id="4-6-个大里程碑"></a>

## 4. 里程碑

### Milestone 1：Vulkan 1.1 底座、RenderPass 池与 Avalonia 直出宿主 `[x]`

- [x] `VulkanContext`：Instance / Device / Queue 创建，Vulkan 1.1 能力探测，Debug 下 Validation Layer。
- [x] `VulkanSwapchain` / `VulkanFrameSync`：基于 `NativeSurfaceHandle` 创建平台表面、Swapchain 创建/重建、2 Frames in Flight。
- [x] `Banned.Video.Avalonia`：基于 `NativeControlHost` 的 `VideoView` 直出宿主、DPI 物理像素换算与 0×0 最小化保护。
- [x] `VulkanTexturePool`：`RGBA16F` 中间纹理池化与复用。
- [x] `RenderPassCache`：`VkRenderPass` + `VkFramebuffer` 缓存。
- [x] 全屏三角形 Pass 与构建期 `glslc` 编译管线（`.spv` 嵌入程序集）。
- [x] 沙盒窗口显示 3 个 `RGBA16F` 中间 Pass 串联后的测试图案。

**验收标准**：3 个 `RGBA16F` 中间 Pass 串联输出测试图案；Validation Layer 零 Error / 零 Warning；窗口反复缩放与 DPI 切换无显存泄漏。

**验收状态**：Windows 必验项已通过（Debug/Release 冷构建零警告零错误、NUnit 17/17、验证层零 Error / 零 Warning、稳定态 0 B/frame）；受环境限制尚未执行的取证项见 §5。

### Milestone 2：Staging 帧上传、色彩矩阵与 Bicubic 缩放 `[x]`

- [x] YUV420P / NV12 / YUV420P10LE / P010 上传与 Stride 对齐。
- [x] `R16_UNORM` 缺失时自动回退 `R8G8_UNORM` 打包采样。
- [x] BT.601 / BT.709 / BT.2020 矩阵 + Limited/Full Range 展宽。
- [x] Catmull-Rom Bicubic 缩放。
- [x] `SyntheticTestBench` 合成 SMPTE 彩条与斜线网格帧。

**验收标准**：8-bit / 10-bit 合成 SMPTE 彩条色彩准确（数值容差内）；斜线缩放边缘清晰无明显锯齿或振铃。

**验收状态**：Windows 必验项已通过——Debug/Release 冷构建零警告零错误；NUnit 45/45 通过；4 个内置着色器 SPIR-V 经 `spirv-val --target-env vulkan1.1` 全部通过；真窗口自检 24/24 PASS（Debug 验证层 0 Error / 0 Warning，Release 复核一致），连续多轮复测通过，稳态 0 B/frame；4 格式 SMPTE 彩条误差 8-bit ≤ 1/255、10-bit 0/255，10-bit 原生与强制 `R8G8_UNORM` 回退内部差 0（全帧 RMSE 0.018 `YUV420P10LE` / 0.000 `P010`），Catmull-Rom 锐度 51.53 高于 Bilinear 39.32，Letterbox/Pillarbox 黑边纯黑。受环境限制尚未执行的取证项见 §5。评审修复轮复核（2026-12-03）：Debug/Release 冷构建零警告零错误，NUnit 45/45（Debug / Release）；自检以 `--selftest-screen` 在 150% 缩放副屏运行 24/24 PASS（Debug 验证层 0 Error / 0 Warning，稳态 0 B/frame）。

### Milestone 3：HDR 转 SDR 核心管线（PQ/HLG + BT.2390）`[x]`

- [x] ST.2084 PQ EOTF / OETF 与 HLG EOTF。
- [x] BT.2020 → BT.709 色域映射。
- [x] BT.2390 PQ 域 Hermite 样条高光滚降（真实 EETF 实现）。
- [x] BT.1886 / sRGB OETF。
- [x] 沙盒实时调节 `PeakNits` / `TargetNits`。

**验收标准**：0–10000 nits PQ 阶梯图高光保留层次不过曝；暗部不发灰、无硬切。

**验收状态**：Windows 必验项已通过——Debug/Release 冷构建 0 Error、0 Warning；5 个内置着色器（`fullscreen.vert.spv`、`yuv_to_rgb.frag.spv`、`hdr_tonemap.frag.spv`、`scale.frag.spv`、`present_video.frag.spv`）全部通过 `spirv-val --target-env vulkan1.1`；NUnit 409/409 PASS（Debug / Release，原 45 + M3 新增 364）；Sandbox 自动化自检 72/72 PASS（Debug / Release，保留全部 24 条 M2 回归项、新增 16 条 M3 HDR 自检项，并补充场景守卫、同色域裁切与 Letterbox 宽度约束等 32 条检查）；PQ 14 阶采样（Peak=10000 → Target=203 nits，sRGB，BT.2390 开启）`maxDiff=0`（`0 nits -> 0/0`、`100 nits -> 164/164`、`203 nits -> 195/195`、`1000 nits -> 241/241`、`10000 nits -> 255/255`，`P010` 路径完全一致）；Letterbox 宽度约束实测 `widthConstrained=True`，视频区由 2070 px 收窄至预期 652 px 并保持水平居中，上下黑边最大通道值为 0，清除约束后恢复 2070 px；Debug 模式下 `ValidationLayer` 与 `HdrValidationLayer` 均为 0 Error / 0 Warning；稳态渲染热路径 HDR（PQ 10000→203）与 SDR 均为 0 B/frame（80 帧稳态统计）；`HdrToneMapPushConstants` 为 80 字节（5 × `vec4` / `ivec4`）。受环境限制尚未执行的取证项见 §5。

### Milestone 4：动漫画质核心（Deband + 蓝噪声 Dithering）`[x]`

- [x] 随机对称 4 点采样 Deband，置于缩放与 `MAIN` `.hook` 之前。
- [x] 内嵌 64×64 蓝噪声有序抖动，置于写入呈现目标前最后一步。
- [x] 沙盒实时开关与强度调节。

**验收标准**：10-bit 暗场渐变图色带消除；细线文字不糊、无蠕变噪点。

**验收状态**：Windows 必验项已通过——6 个内置着色器（新增 `deband.frag.spv`、升级 `present_video.frag.spv`）全部通过 `spirv-val --target-env vulkan1.1`（Debug / Release 各 6/6）；Debug 与 Release 全解决方案构建 0 Error、0 Warning；NUnit 564/564 PASS（Debug / Release，原 409 + M4 新增 155）；Sandbox 自动化自检 **101/101 PASS**（Debug、Release 与 NativeAOT 单文件产物各一次，保留全部 72 条 M2/M3 回归项，新增 9 条 M4 设计行、5 条画质场景守卫行与 5 条纯逻辑自检行）；10-bit 暗场渐变开抖动后列均值 RMSE 由 0.2851 LSB 降至 0.0585（比值 0.205，阈值 0.65）、8×64 块均值 RMSE 0.0447 LSB（阈值 0.08），96.8% 的列出现垂直起伏；2-LSB 粗量化阶梯开 Deband 后行平均轮廓最大跃变由 0.007843 降至 0.000616（比值 0.079，阈值 0.5）；高/中对比 1 px 细线文字笔画峰值衰减 ≤ 2 码、拉普拉斯锐度保留率 ≥ 0.95；静态帧跨 ≥ 20 帧逐像素最大差异 `maxDiff == 0`；PQ 全管线 `(deband, toneMap) = (true, true)` 与其余三种组合均由守卫行实证执行；Debug 模式 Validation Layer 0 Error / 0 Warning；全管线开启稳态热路径 0 B/frame（80 帧统计）；NativeAOT 发布成功并实际启动自检 101/101 PASS。受环境限制尚未执行的取证项见 §5。归档设计见 `Docs/Archive/M4-DebandAndDithering.md`。

### Milestone 5：mpv `.hook` 编译器与动态多 Pass 渲染图 `[x]`

- [x] `MpvHookParser` 与 `RpnEvaluator` 支持规范定义的 mpv `.hook` 子集。
- [x] `VulkanGlsl450Rewriter` 与 `ShadercCompiler` 提供 Vulkan 1.1 GLSL 改写、运行时编译与缓存。
- [x] `LUMA` / `MAIN` 动态多 Pass、分阶段偏移、热换回退和沙盒运行时加载。
- [x] Windows 真窗口常驻自检、真实外部 Anime4K / FSRCNNX 2× 执行出图与 1× 条件跳过、`win-x64` NativeAOT 旁路库冷编译。

**验收状态**：Debug 真窗口自检 123/123，包含 20/20 hook 专项，Vulkan Validation Layer 零错误、零警告；NUnit 763/763。真实脚本均在 2× 目标激活出图、1× 按 `WHEN` 跳过；NativeAOT `--selftest` 成功退出，并验证旁路 `shaderc` 加载及冷编译。详见 [M5 归档设计与验收记录](Docs/Archive/M5-MpvHookSpec.md#6-windows-验收记录)。

### Milestone 6：无 Airspace UI 叠加合成呈现（Shared Texture Composition）`[x]`

- [x] `Banned.Video.Vulkan` 支持 Windows D3D11 NT Handle 共享纹理，以 `VK_KHR_external_memory_win32` 和 `VK_KHR_win32_keyed_mutex` 完成跨 API 共享与同步。
- [x] `Banned.Video.Avalonia` 接入共享显存合成宿主，提供统一的 `VideoView`、双呈现模式与异步排空。
- [x] `Banned.Video.Sandbox` 支持半透明控制栏、进度条、圆角裁剪与动态 OSD/弹幕，并验证共享 resize、模式回切与共享关窗。

**验收标准**：视频上方半透明 Avalonia 控件、动画与弹幕正常混合无 Airspace 遮挡；全程零 CPU 纹理回读；Validation Layer 零 Error / 零 Warning。

Windows 首版 M6 专项通过。NUnit 861/861，Debug 真窗口 M6 10/10，Vulkan 验证层 0 错误、0 警告，NativeAOT M6 9 通过、1 项仅 Debug 验证层检查跳过。归档时全量真窗口自检唯一的失败是 M4 的暗场抖动行，根因是 Sandbox 取证矩形在 150% 缩放下比原生视频区高 1 像素，已改为按原生客户区取证。1920×1080、100% 和 2560×1600、150% 两块物理屏幕的全量真窗口自检均通过，Debug 各 134/134，NativeAOT 各 132 通过、2 跳过，四轮退出码均为 0，见 [M6 归档验收记录](Docs/Archive/M6-SharedTextureComposition.md#7-windows-验收记录)和 [M4 抖动回归验收记录](Docs/Archive/M4-DitherRegressionPlan.md#双屏实机复验)。

---

### M7～M10　跨平台基础播放器

以下各阶段均按 [§1.1](#platform-acceptance) 验收。设备可用后，按依赖顺序补测前置阶段。

- [x] **[M7　普通控件合成与原生依赖](Docs/Archive/M7-CrossPlatformComposition.md)**。2026-12-12 主线验收通过。各平台实现和运行范围见[验收表](Docs/Archive/M7-CrossPlatformComposition.md#m7-results)，补验见 [§5](#deferred)。
  - [x] M7.1 控件契约。默认合成，显式选择直出。
  - [x] M7.2 Windows。验证 GPU 共享、兼容回读与直出回归。
  - [x] M7.3 Linux。核查 X11、原生 Wayland 边界与缺口，完成 x64 交叉构建。
  - [x] M7.4 Apple。核查 macOS 与 iOS 的适配和工具链缺口，完成 macOS ARM64 交叉构建。
  - [x] M7.5 Android。完成 ARM64 打包和 K Pad 回读、输入、生命周期与首帧实测。
  - [x] M7.6 生命周期。验证异步排空、异常回滚与模拟上下文恢复。
  - [x] M7.7 原生依赖。验证 FFmpeg 文件首帧和错误诊断，完成音频与字幕选型。
  - [x] M7.8 独立消费。通过单一 Avalonia 入口包还原并验证 Windows 与 Android 产物。
- [x] **[M8　解复用与视频软解](Docs/Archive/M8-VideoDecoding.md)**。读取本地媒体和轨道，只播放视频，不打开音频设备。按时间戳调度有界帧队列，将真实 8/10-bit 视频帧、色彩及 HDR 元数据接入现有渲染管线，验证变帧率、宽高比和播放结束。
- [x] **[M8.5　Android 共享纹理合成](Docs/Archive/Android-SharedTextureComposition.md)**。2026-12-29 主线验收通过并归档。Skia 三槽直采（Vulkan → AHardwareBuffer → EGLImage → `AndroidSkiaVisual`）已收编入 `Banned.Video.Avalonia` 并设为 Android EGL 宿主默认优先路径（保留自动回读回退）。6 场景 `SyntheticTestBench` 像素对照逐像素零误差、144 分区条码零回跳零混帧、32 轮 A/B/C/D 矩阵全屏 C/D 均 539～540 帧且 ≥29.58 fps（零回读零回退）、10 分钟 D 组长稳（34 轮 / 18,359 帧）无泄漏无回退、Windows Debug（170/170）/ NativeAOT（168/2 跳过）与独立消费者回归全部通过。受设备条件限制的仅 GLES 3.0 / GLES 2.0 回退 / 16 KB 页设备补验见 §5。
- [x] **[M9　音频与音画同步](Docs/Archive/M9-AudioSync.md)**。2027-01-02 主线验收通过并归档（受限与待补验范围见 [§5](#deferred)）。已完成音频解码、重采样、WASAPI / AAudio 输出、音量与静音、音频主时钟同步及路由恢复，覆盖 Windows 三产物实机回归、Android ARM64 打包签名与 Xperia 1 双轨自然结束。
- [ ] **[M10　播放控制与 Avalonia 单包接入](Docs/M10-PlaybackControls.md)**。统一异步打开、取消、播放、暂停、停止、定位、变速、循环和状态通知。独立应用只引用 `Banned.Video.Avalonia` 即可通过可绑定的 `VideoView` 播放本地音视频，按平台记录接入结果。

### M11～M14　媒体能力与硬件加速

- [ ] **M11　网络与自定义输入**。支持 HTTPS 点播、HLS、DASH 和 .NET `Stream`，处理请求配置、证书与主机名校验、缓存、取消、弱网恢复及直播定位限制。
- [ ] **M12　字幕与多轨道**。支持内封和外挂字幕、ASS 字体与样式、图形字幕、延迟调整、音视频及字幕轨切换和章节导航。
- [ ] **M13　跨平台硬解**。实现能力探测、硬件帧回读、解码器重建与软解回退。优先 D3D11VA 和 MediaCodec，VAAPI 与 VideoToolbox 按平台环境推进。
- [ ] **M14　硬件解码到渲染的零拷贝**。按平台验证 D3D11 纹理、DMA-BUF、AHardwareBuffer、CVPixelBuffer / IOSurface 导入与同步，测量实际复制次数并保留复制回退。渲染结果到 GUI 的控件合成由 M7 先行交付。

### M15～M17　开发者稳定版

- [ ] **M15　API 与可靠性**。稳定公共契约、错误诊断和多实例行为，验证长时间播放、频繁切源与定位、设备丢失、内存上限、渲染热路径零分配及首帧延迟。
- [ ] **M16　多 GUI 框架**。先提供 WPF、WinForms，再按宿主能力扩展 MAUI、Uno、WinUI。每个框架提供独立的单包入口，共用播放逻辑与渲染后端。
- [ ] **M17　稳定版 NuGet**。按已验证的支持范围完成包体积与平台依赖检查、原生库替换验证、LGPL 对应源码与许可材料交付、API 兼容性检查、AOT 消费者验收及多语言文档和示例。仅构建或打包通过的平台单独列明。

### M18～M20+　平台原生优化与扩展

- [ ] **M18　原生 Metal**。为 macOS / iOS 实现 `Banned.Video.Metal`，保持画质和控件契约，优化 VideoToolbox、IOSurface、原生 HDR 与移动端功耗。
- [ ] **M19　原生 Direct3D**。为 Windows 实现 `Banned.Video.Direct3D`，根据硬解、DXGI 合成、HDR 和 GUI 互操作实测选择 D3D11 或 D3D12。
- [ ] **M20+　高级画质与播放能力**。按实际需求从 §5 选择后续专题，分别设计和验收。

---

<a id="deferred"></a>

<a id="deferred-items"></a>

## 5. 延后项清单（Explicitly Deferred）

- 高级画质与播放：ICC 3D LUT、Lanczos / EWA、更多 mpv Hook 指令、插帧、音频滤镜、逐帧后退、缩略图与离屏输出。
- OpenGL / GLES 自研后端仅在出现明确的设备或宿主兼容需求时评估，暂不排期。
- 非默认 FFmpeg 构建（如 LGPLv2.1）按实际分发需求评估。
- Android 经 Avalonia Vulkan 后端直接导入 AHardwareBuffer 的方案待上游接口可用后评估。M8.5 的 GLES 呈现适配与 M14 的硬解帧输入分别验收。
- 共享合成中，在呈现目标仍附着时切换内部 `FrameTick` 可能短暂显示旧帧。现有 Windows 与 Android 播放宿主均在会话交替前排空。支持同一附件内切换时补齐帧隔离。
- 可恢复拒帧已有计数，部分路径未保留逐帧原因和索引。逐帧诊断留待后续完善。
- Windows 系统默认音频设备热切换的主动 COM `IMMNotificationClient` 监听（受 Sandbox 零 `unsafe` 与 NativeAOT 回调生命周期风险限制延后；当前由流失效 HRESULT 与可注入 `NotifyRouteChanged` 覆盖路由恢复）。
- **M9 补验与受限项**（详见 [M9 归档](Docs/Archive/M9-AudioSync.md)）：
  - 完整片长（23 min+）实机长跑及 55 ms 长音频尾帧保持实测（需在用户方便时单实例连续播放完整剧集核验长期漂移与尾帧保持）。
  - 物理热切换音频设备/蓝牙路由与听感验证（需在物理插拔/切换输出设备条件下单实例有声实测；前述 `IMMNotificationClient` 主动监听另行延后）。
  - 外部光学/声学仪器校准的物理声画同步偏差测量与 30 分钟稳定有线门槛（当前仅软件调度偏差；需外部光电/麦克风同步采集设备补测）。
  - Android 真机系统中断（来电/焦点/拔耳机/后台）、多机型 HAL 回归及 16 KB 页真机验证（`zipalign -c -P 16 4` 仅证明对齐检查通过；另注 Xperia 1 `1c89644` 运行时媒体音量归零仅验证链路/排空，且存在约 14.3% 跳帧的性能限制）。
  - Linux、macOS、iOS 音频输出、路由与中断待验（待对应平台环境就绪后按下方平台顺序补验）。

**M7 起跨阶段的平台补验**　[平台边界与复测条件](Docs/Archive/M7-CrossPlatformComposition.md#51-平台代码边界与复测顺序) · [逐平台结果与证据](Docs/Archive/M7-CrossPlatformComposition.md#m7-results)

- Windows 的上下文失效采用模拟与注入，物理设备故障仍待实测。M8 已实测共享播放窗口跨屏 DPI 切换。补验全新无 Vulkan SDK 环境部署。保留 [Catmull-Rom 严格纯色对照失败](Docs/Archive/M7-CrossPlatformComposition.md#79-外部-hook-缺库与补充对照)，复测缩放、半精度和抖动组合。
- Windows 后台解码已通过受控 CPU 负载共存检查。真实游戏、并行音频及长时间 GPU 争用留待专项补验。
- Linux x64 与 macOS ARM64 交叉构建仅覆盖 `a6`，未验证原生运行。iOS 应用尚未构建。非 Windows GPU 共享均未实现。

| 平台 | 补验条件 | 优先次序 |
| --- | --- | --- |
| Android | ARM64 真机，仅 GLES 3.0 / GLES 2.0 回退 / 16 KB 页设备单列 | [M8.5 共享合成归档](Docs/Archive/Android-SharedTextureComposition.md)（4 KB 页 GLES 3.2 已验收）→ 补验仅 GLES 3.0 设备、GLES 2.0 上下文回退及 16 KB 页真机 → 后续对应功能 |
| Linux | Linux 构建环境及 X11、原生 Wayland 会话 | 对应 RID 的 FFmpeg 与单包还原 → 分宿主验证离屏合成、外部 FD 和同步，XWayland 单列 → 播放与 VAAPI |
| macOS | Apple 工具链、Apple Silicon 与签名环境 | MoltenVK 和 FFmpeg 加载 → Retina 合成、IOSurface 同步与窗口重建 → 播放与 VideoToolbox → Metal 专项 |
| iOS | iOS workload、Xcode、签名与 ARM64 真机 | 移动宿主与 Framework 嵌入 → MoltenVK、FFmpeg、合成与挂起恢复 → 播放与 VideoToolbox → Metal 专项 |

以下 M1 取证项受当前环境限制尚未执行，待环境就绪后补做，不改变 M1 的 Windows 必验结论：

- 跨显示器 DPI 切换验证（已完成 150% 缩放副屏上的静态运行自检；窗口在 100% / 150% 显示器之间移动时的运行中切换仍未验证）。
- RenderDoc 等 GPU 帧捕获逐 Pass 像素取证（当前以屏幕实测四象限颜色与线性分量 0.5029 代替）。
- 应用级 GPU 对象计数（当前以外部显存采样代替）。
- iOS / MoltenVK 合成帧上屏、签名安装与前后台恢复纳入 M7 平台补验，待具备 Apple 环境后执行。

以下 M2/M3 受限与未测项待环境或工具就绪后补做，不改变 M2/M3 的 Windows 必验结论：

- Linux / Android / macOS(MoltenVK) 平台未实测（当前仅 Windows + Vulkan 1.1）。
- 未接入 FFmpeg 真实解码帧；验收帧全部由 `SyntheticTestBench` 合成。
- `R8G8_UNORM` 回退路径仅在支持 `R16_UNORM` 的硬件上通过强制开关验证，未在真实缺失该格式的设备上验证。
- 跨显示器 DPI 运行中切换未验证（已完成 150% 缩放副屏上的静态运行自检；窗口在 100% / 150% 显示器之间移动时的 DPI 切换仍未验证）。
- 自检以屏幕截屏取证，受外部置顶浮层遮挡影响（可用 `--selftest-screen=<WxH>` 把自检窗口放到空闲显示器上规避）；截屏失败现场落盘、自动重试加固与 GPU 离屏回读替代方案延后。**已确认的具体污染源**：QQ 截图（Ctrl+Alt+A）会在全部显示器上盖一层置顶半透明取景遮罩并暂停桌面合成，自检若在此之前完成一次取证，读数会整体被压低（白电平 255→153 量级、阶梯跃变被压缩到 60 LSB 量级），表现为大量截屏类检查同时失败。判据：同时满足"Validation Layer 0 Error / 0 Warning、稳态 0 B/frame、状态守卫 `mismatchedFields=0`、纯逻辑自检全绿"而只有截屏类检查失败时，应首先怀疑外部遮罩而非渲染缺陷（2026-12-08 M5 真窗口联调中实际发生过一次，此后连续 18 次无遮罩运行全部通过）。

以下 M4 受限与未测项待环境或工具就绪后补做，不改变 M4 的 Windows 必验结论：

- Linux / Android / macOS(MoltenVK) 平台未实测（当前仅 Windows + Vulkan 1.1）；`VulkanBlueNoiseTexture` 的一次性提交与设备丢失分流清理只在 Windows 驱动上运行过。
- 设备丢失 / 完成态无法确认的分支（`MarkDeviceUnusable` → 挂起资源托管）只做了静态走查与编译验证，未在真实设备丢失场景下触发。
- 既有设备丢失路径（`WaitForFrame` 失败、`RenderFrame` 中 `vkDeviceWaitIdle` 非成功、Swapchain 重建异常）仍未标记设备不可用，仅蓝噪声上传路径接入；该扩展待后续里程碑处理。
- 自检的抖动关闭判据兼容 `k + 0.5` 半整数舍入边界（Catmull-Rom 垂直权重 `±1 ULP` 差异）与 Vulkan 非整数 UNORM 舍入实现差异；居中蓝噪声偏移 `[-0.5, +0.5)` 按 Vulkan 规范推荐的就近舍入保持零偏置（若个别驱动采用向下截断转换，非 `0/1` 内部值理论均值存在约 `-0.5 LSB` 偏移，精确 `0`/`1` 端点仍由着色器显式保真），尚未在多厂商显卡上交叉验证。
- GPU 上 Deband 与 CPU 参考 `ApplyDeband` 的数值一致性只通过屏幕度量的比值断言间接验证，未做逐像素离屏回读比对。
- **挂载外部 `.hook` 后，MAIN 阶段的放大改变了 Deband 与抖动的取证几何**：MAIN hook 做 2× 升采样时，Stage 5 从放大后的纹理采样，插值核的负瓣会在源图边界列留下远小于半个 LSB 的非零值，抖动会把这些值正确抬到 1 码，因此 `Dither_DarkGradient_OffVsOn` 的"开启抖动后仍有全零前导列"判据不再成立。现按 `IsMainHookActive` 分支放宽为"关闭抖动侧仍有前导黑列、且开启侧不超过关闭侧"，并在结果文本中写明放宽原因；该分支的绝对黑电平保证弱于无 hook 路径，仅在真窗口截屏层面验证过。
- **`LUMA` 做升采样时 `Deband_FineTextPreservation` 的关闭侧前置条件不成立**（2026-12-08 第二轮修复的真窗口复验中发现）：该检查项的门槛是 `ReachesStroke`——关闭 Deband 侧的 ROI 内必须至少有 10 个像素落在高对比笔画真值 `220 ± 2`，用来证明 ROI 里确实有文字而不是纯背景；`PeakDecay = Off.MaxChannel - On.MaxChannel` 衡量的是**打开 Deband 后额外损失了多少**。`LUMA` 输出 2× 时，Stage 1 按 `vUv` 采回源分辨率：2× 输出像素中心映回源纹理落在源像素中心左右 **¼ 像素**处，每个轴上的两次线性采样合起来等价于 `[⅛, ¾, ⅛]` 核。该核对称，会压低孤立 1 px 细线的峰值但保持位置，因此关闭侧 `maxChannelOff` 就从 220 降到 202，`strokePixelsOff=0`；两侧同为 202，`PeakDecay=0`，即 **Deband 本身并未损伤笔画**，扩大 ROI 也救不回已被重采样滤掉的峰值。**已实测确认与跨阶段 `//!BIND LUMA` 无关**：无 hook 时 PASS 101/101，`LUMA` 恒等 1× 时 PASS 102/102，`LUMA` 2×（含与 `MAIN` 跨阶段绑定）时该行失败（101/102），而把 2× 放大改成"显式取源像素中心 + 最近邻"（输出值是源像素的 2×2 复制）后 PASS 102/102——这符合线性升采样再线性回采的模型，没有证据表明 `HOOKED_pos` 需要补偿。
- **`Deband_FineTextPreservation` 的考核范围**：该行衡量的是 Deband 对细线的损伤，因此应固定在**无 hook 基线**上验证，不得在挂载 hook 的会话中作为 Deband 结论。仅判断 `LUMA == 1×` 不足以放行，因为同尺寸脚本同样可以改变笔画。`LUMA` 2× 的像素验收应在 M5 自检中单独成立（恒等 1× 保值、2× 最近邻回采保值、2× 双线性符合参考权重、非对称测试图检查偏移与整幅覆盖），见 §4 的 M5 未完成项。
- **M5 若要求 2× 细节一路保留到呈现，需要重新评估 Stage 1 固定回到源分辨率的设计**：`yuv_to_rgb.frag` 在 `LumaMode == 2` 时按 `vUv` 采样 LUMA 输出、画布仍是源尺寸，因此 2× 升采样的细节在 Stage 1 就被降回源分辨率，无法传递到 Stage 5。这不是 `HOOKED_pos` 常量偏移能解决的问题，属于跨阶段尺寸契约层面的设计取舍。
- 挂载 hook 时的 `--selftest` 结论以**逐检查项内置渲染侧健康判据**为准：Validation Layer 0 Error / 0 Warning、稳态 0 B/frame 与状态守卫 `mismatchedFields=0` 全部通过、而只有截屏类检查失败时，应先排除外部置顶遮罩（见 §5 中 M2/M3 条目的 QQ 截图说明），不要直接判定为渲染缺陷。
