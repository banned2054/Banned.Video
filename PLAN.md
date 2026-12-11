# PLAN.md — 全局架构与里程碑总表

> 本文件只记录 **顶层目标、模块边界、核心契约与各 Milestone 状态**。
> 具体阶段的设计、接口草案与验收步骤请写入 `Docs/`；完成后的阶段文档归档到 `Docs/Archive/`。
> 行为规范见 `AGENTS.md`，冲突时以 `AGENTS.md` 为准。

---

## 1. 项目愿景与定位

**`Banned.Video`**（Apache-2.0 协议）——基于 **.NET 10 NativeAOT** 与 **Vulkan 1.1 核心集** 的原生高画质视频渲染引擎，兼容 mpv `.hook` 着色器、现代 HDR/去色带管线，并支持在 UI 上方无遮挡叠加界面。

核心定位：

- **原生**：不托管在浏览器、不引入 WebGPU，直接对接 Vulkan 1.1 与各平台原生窗口/合成系统。
- **高画质**：以 mpv/libplacebo 级别为目标，提供 YUV 矩阵转换、HDR 色调映射、去色带、Bicubic 缩放、蓝噪声抖动。
- **可扩展**：mpv `.hook` 生态着色器（Anime4K、FSRCNNX、NNEDI3 等）可直接加载，用户运行时自行提供本地文件。
- **UI 友好与解耦**：核心引擎零 UI 依赖；首版以 Avalonia 12+ 为主宿主，并规划直出 Swapchain 与无 Airspace 共享显存合成双呈现路径，支持在视频上叠加半透明控制栏、OSD 与弹幕，同时可轻松扩展 WPF / WinForms / Uno 适配包。
- **五平台覆盖**：
  - Windows / Linux：原生 Vulkan 1.1，启动时动态探测纹理格式、用法与 Swapchain 能力。
  - Android：图形门槛参考 API 29+（Vulkan 1.1）；首版发布运行时可选 Mono AOT，同时保持共享库 100% NativeAOT & Trimming 兼容。
  - macOS / iOS：过渡期共用 MoltenVK（经 `CAMetalLayer` 呈现）；iOS 合成帧上屏与打包为可选并行验证项，待环境就绪后执行，再决定原生 `Banned.Video.Metal` 后端优先级。
- **洁净室**：所有算法依据公开标准独立实现，不翻译 LGPL 源码。

---

## 2. 多项目架构与职责边界

```
Banned.Video.slnx
├── Banned.Video.Core        # 零图形 API 与零 UI 依赖的核心层
├── Banned.Video.Vulkan      # Vulkan 1.1 渲染后端（严禁引用 UI 框架）
├── Banned.Video.Avalonia    # Avalonia 12+ 薄 UI 适配层
├── Banned.Video.Sandbox     # Avalonia 画质验收沙盒
└── Banned.Video.Tests       # NUnit 单元测试
```

所有项目平铺在仓库根目录，不设 `src/` 与 `tests/` 中间层。

### 2.1 `Banned.Video.Core`（零图形 API / 零 UI 依赖）

| 组件 | 职责 |
| --- | --- |
| `IVideoRenderEngine` | 粗粒度渲染后端契约：初始化、附着/分离呈现表面、渲染一帧、尺寸变更、释放、`SetHookShaders` 设置外部 `.hook` 着色器快照。`IsInitialized` 表示基础初始化完成（Vulkan 后端为 Instance 与诊断就绪），设备与呈现资源在附着表面后建立。 |
| `ISharedTextureRenderEngine` | 可选共享纹理呈现能力，管理目标与帧槽位交还。宿主释放消费者后调用 `DetachSharedTargetAsync()`，任务成功后方可重新附着或销毁引擎。 |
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
| `VulkanSharedTextureTarget` | 外部可导出共享纹理呈现目标（Win32 DXGI / Linux DMA-BUF / Apple IOSurface / Android AHardwareBuffer），供 UI 合成器零拷贝叠加渲染（合成模式，M6）。 |
| `VulkanTexturePool` | 中间纹理与 Staging Buffer 生命周期、格式协商、按尺寸复用；源分辨率域 Ping-Pong 双缓冲 `RGBA16F`（`SourceA` / `SourceB`，按 `(帧槽, Ping-Pong 索引)` 平铺、各自独立跟踪布局；Deband 关闭时索引 1 存放色调映射输出，两者同时开启时 Deband 写索引 1、色调映射回写索引 0）与目标分辨率域 `RGBA16F` 中间纹理。 |
| `VulkanBlueNoiseTexture` | 64×64 `VK_FORMAT_R32_SFLOAT` 蓝噪声纹理：构造期创建图像 / 内存 / 视图 / 采样器（`Nearest` + `Repeat`）与容量 1 的独立描述符池并预填 Staging，`Upload()` 用一次性 `Transient` 命令池与 Fence 提交上传，按 `vkQueueSubmit` / `vkWaitForFences` 结果分流清理；设备丢失或完成态无法确认时标记设备不可用并把在途句柄登记到 `VulkanContext` 的挂起资源队列，禁止复用与该设备销毁直到完成态确认。常驻 `ShaderReadOnlyOptimal`，热路径零更新、零分配。 |
| `RenderPassCache` | `VkRenderPass` 按附件配置缓存与失效策略；`VkFramebuffer` 与实际附件视图、尺寸同生命周期。 |
| `StagingFrameUploader` | YUV/P010 平面上传、Stride 对齐、双帧槽持久映射 Staging Buffer、按帧世代跳过重复上传、按像素格式探测 16-bit 能力（`YUV420P10LE` 仅需 `R16_UNORM`，`P010` 另需 `R16G16_UNORM`）、缺失时回退 `R8G8_UNORM`。 |
| `VulkanGlsl450Rewriter` | 外部 `.hook` GLSL 改写：补全 `layout(set=0, binding=N)`、UBO/PushConstant、版本与扩展声明。 |
| `ShadercCompiler` | `[LibraryImport]` 调用 `shaderc`，SPIR-V 哈希缓存与持久化。 |
| `BlueNoiseLut` | 洁净室 Ulichney (1993) Void-and-Cluster 64×64 蓝噪声：进程内以环面高斯核与 `ArrayPool` 临时缓冲一次性构造 `0..4095` 秩表并缓存，暴露零均值居中偏移表（`(rank + 0.5)/4096 − 0.5`）、按 64 周期环绕的偏移查询与逐通道显式保住 `0.0` / `1.0` 端点的 CPU 有序抖动参考 `ApplyOrderedDither`；访问零分配。 |
| 内置 GLSL 450 着色器 | `Shaders/` 下的矩阵、Deband、HDR、缩放、抖动着色器源码与 MSBuild `glslc` 编译管线（含 `deband.frag` 单 Pass 多半径对称 4 点采样，与 `present_video.frag` 的同尺寸 `texelFetch` + `set = 1` 蓝噪声 + 逐通道端点保真抖动）。 |

**约束**：只通过 `IVideoRenderEngine` 对外暴露；严禁引用任何 UI 框架包；不向 Core 泄漏任何 Vulkan 类型。

### 2.3 `Banned.Video.Avalonia`（Avalonia 12+ 薄 UI 适配层）

- 包版本策略：锁定 Avalonia 12 大版本区间（`[12.0.0, 13.0.0)`），不兼容 Avalonia 11。
- 负责向操作系统/Avalonia 申请原生渲染宿主或合成视觉层，并将逻辑 `Bounds` 乘以 `RenderScaling` 转换为物理像素转发给渲染引擎（含最小化 0×0 保护）。
- 提供两种承载模式：
  - **直出宿主（M1 起步）**：基于 `NativeControlHost` 获取原生句柄并封装为 `NativeSurfaceHandle`，零拷贝直连 Swapchain，用于核心画质验证与全屏低延迟播放。
  - **合成宿主（M6）**：使用 Avalonia 12 的 `CompositionSurfaceVisual`、`CompositionDrawingSurface` 和 `ICompositionImportedGpuImage` 导入共享显存纹理，使视频成为支持半透明控制栏、OSD、圆角裁剪与弹幕叠加的合成层。

### 2.4 `Banned.Video.Sandbox`（Avalonia 验收沙盒）

- 引用 `Core` + `Vulkan` + `Avalonia`（锁定具体 Avalonia 12.x 版本，确保构建可重复）。
- 提供实时开关与参数调优面板：管线各阶段开关、`PeakNits` / `TargetNits`、Deband 强度、缩放滤镜、测试图切换；M6 起增加视频上方半透明 UI / OSD / 弹幕叠加验收场景。
- 所有里程碑的验收入口：不依赖 FFmpeg，只用 `SyntheticTestBench` 合成帧；内置 `--selftest` 真窗口自检，可用 `--selftest-screen=<WxH>` 指定显示器。

### 2.5 `Banned.Video.Tests`（NUnit）

覆盖色彩数学、10-bit 归一化与回退决策、RPN 求值器、`.hook` 解析器、GLSL 450 改写器、`NativeSurfaceHandle` 契约校验。核心算法必须有数值断言（容差明确），不得只测"不抛异常"。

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
    |                                   -> Swapchain 或 外部共享呈现纹理 (B8G8R8A8_UNORM / R8G8B8A8_UNORM)
```

**精度契约**：

- 所有中间 Pass 默认 `VK_FORMAT_R16G16B16A16_SFLOAT`；单通道用 `R16_SFLOAT`，双通道用 `R16G16_SFLOAT`。
- 10-bit 上传前按像素格式探测 16-bit 纹理能力（`YUV420P10LE` 需 `VK_FORMAT_R16_UNORM`；`P010` 另需 `VK_FORMAT_R16G16_UNORM`）；缺失时回退 `R8G8_UNORM` 打包采样。
- 只有 Stage 6 输出到最终 8-bit 呈现目标（Swapchain 或共享纹理）时才发生最终量化。

---

## 4. 6 个大里程碑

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

## 5. 延后项清单（Explicitly Deferred）

以下内容**明确不做**在当前 6 个里程碑内，不得以"顺手实现"的方式塞进现有阶段：

- ICC 3D LUT 屏幕校色。
- Lanczos / EWA 核采样。
- 原生 `Banned.Video.Metal` 后端（macOS/iOS 过渡期仅 MoltenVK）。
- 其他 UI 框架适配包（`Banned.Video.Wpf` / `Banned.Video.WinForms` / `Banned.Video.Uno`）。
- 硬件解码器零拷贝互操作（D3D11VA / VAAPI / MediaCodec）。
- 完整播放器上层编排：FFmpeg 解复用/解码集成、音频输出与音画同步（当前阶段引擎只接收已解码帧）。
- Avalonia Vulkan 合成器的外部信号量路线、Linux DMA-BUF、Apple IOSurface 与 Android AHardwareBuffer 共享呈现留待各平台独立验证。

以下 M1 取证项受当前环境限制尚未执行，待环境就绪后补做，不改变 M1 的 Windows 必验结论：

- 跨显示器 DPI 切换验证（已完成 150% 缩放副屏上的静态运行自检；窗口在 100% / 150% 显示器之间移动时的运行中切换仍未验证）。
- RenderDoc 等 GPU 帧捕获逐 Pass 像素取证（当前以屏幕实测四象限颜色与线性分量 0.5029 代替）。
- 应用级 GPU 对象计数（当前以外部显存采样代替）。
- iOS / MoltenVK 合成帧上屏、签名安装与前后台恢复（可选并行项）。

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
