# M2 Staging 帧上传、色彩矩阵与 Bicubic 缩放

M2 在 M1 的 Vulkan 1.1 底座上打通真实视频帧从 CPU 上传到 GPU、经色彩矩阵转换到 `RGBA16F`、再经 Catmull-Rom Bicubic 缩放到呈现目标的完整链路。全程不依赖 FFmpeg，由 `SyntheticTestBench` 生成 8-bit / 10-bit 合成视频帧作为输入，并在 NUnit 与 Avalonia 沙盒中完成数值与画质验收。 [项目总计划](../PLAN.md#4-6-个大里程碑)

---

## 1. 目标与项目职责边界

M2 覆盖 [PLAN.md](../PLAN.md#3-固定渲染管线数据流) 中的 **Stage 0（YUV/P010 上传）→ Stage 1（YUV→RGB 矩阵）→ Stage 5（Catmull-Rom Bicubic 缩放）→ 呈现输出**，为后续 M3（HDR）、M4（Deband / 蓝噪声抖动）预留清晰接缝。

| 项目 | M2 职责与目录归属 |
| --- | --- |
| `Banned.Video.Core` | `Models/`：定义帧与色彩元数据值类型模型（`PixelFormat`、`ColorMatrix`、`ColorPrimaries`、`TransferFunction`、`ColorRange`、`ScalingFilter`、`VideoFrameDescriptor`、`VideoFramePlane`、`VideoFrameData`、`VideoRenderOptions`）；`Services/`：扩展 `IVideoRenderEngine`；`Utils/`：实现 `ColorPipelineMath`（BT.601/709/2020 + Limited/Full + 10-bit 归一化与打包解包）并扩展 `SyntheticTestBench` 生成 8-bit/10-bit SMPTE 彩条与斜线网格 YUV 帧。 |
| `Banned.Video.Vulkan` | `Models/`：扩展 `VulkanDiagnostics`；`Services/`：实现 `StagingFrameUploader`（多平面 Stride 对齐上传、`R16_UNORM` 探测与 `R8G8_UNORM` 自动回退），扩展 `VulkanTexturePool`、`VulkanRenderer`、`VulkanRenderEngine`；`Utils/`：更新 `BuiltInShaders`；`Shaders/`：新增 GLSL 450 着色器（`yuv_to_rgb.frag`、`scale.frag`、`present_video.frag`）。 |
| `Banned.Video.Avalonia` | `Presentation/Controls/VideoView.cs` 保持薄适配职责不变；不引入任何色彩或格式逻辑。 |
| `Banned.Video.Sandbox` | 升级 `Presentation/Views/MainWindow.axaml(.cs)`（若引入 MVVM，ViewModel 放 `ViewModels/`，样式放 `Presentation/Styles/`）：支持切换测试图（SMPTE 彩条 / 斜线网格）、像素格式（`YUV420P` / `NV12` / `YUV420P10LE` / `P010`）、色彩矩阵（BT.601 / BT.709 / BT.2020）、色彩范围（Limited / Full）、缩放滤镜（Bilinear / Catmull-Rom），并展示实际上传路径（`R16_UNORM` 或 `R8G8_UNORM` 回退）与热路径分配统计。 |
| `Banned.Video.Tests` | 新增 `ColorPipelineMathTests` 与扩展 `SyntheticTestBenchTests`：覆盖 BT.601/709/2020 矩阵往返与数值容差断言、Limited/Full Range 展宽、8-bit/10-bit（`YUV420P10LE` vs `P010`）归一化与 `R8G8_UNORM` 打包解包精度、Catmull-Rom 核函数数学性质（权值和为 1、整数点插值保真）、零分配约束。 |

**硬性约束**：
- `Banned.Video.Core` 严禁引用任何图形 API 或 UI 框架；`Banned.Video.Vulkan` 严禁引用 UI 框架。
- 全程锁定 Vulkan 1.1 核心集（无 Dynamic Rendering、无 Synchronization2）。
- 100% NativeAOT & Trimming 兼容，热路径（`SubmitFrame` + `RenderFrame` 稳态）严格零托管堆分配。

---

## 2. `Banned.Video.Core` 公开契约设计

### 2.1 帧与色彩元数据模型

全部为纯值类型（`enum` / `readonly record struct` / `readonly ref struct`），位于 `Banned.Video.Core/Models/`（命名空间 `Banned.Video.Core.Models`）：

- `PixelFormat`：
  - `Yuv420P`：3 平面 8-bit（Y：`W×H`，U：`W/2 × H/2`，V：`W/2 × H/2`，每采样 1 字节）。
  - `Nv12`：2 平面 8-bit（Y：`W×H` 每采样 1 字节，UV 交错：`W/2 × H/2` 每像素 2 字节 `[U, V]`）。
  - `Yuv420P10Le`：3 平面 10-bit 小端存储于 16-bit 容器**低 10 位**（有效值 `0..1023`，每采样 2 字节）。
  - `P010`：2 平面 10-bit 小端存储于 16-bit 容器**高 10 位**（有效值 `code10 << 6`，范围 `0..65472`，每采样 2 字节，UV 交错每像素 4 字节 `[U16, V16]`）。
- `ColorMatrix`：`Bt601`、`Bt709`、`Bt2020`。
- `ColorPrimaries`：`Bt601`、`Bt709`、`Bt2020`（为 M3 色域映射预留）。
- `TransferFunction`：`Srgb`、`Bt1886`、`Pq`、`Hlg`（为 M3 HDR 预留）。
- `ColorRange`：`Limited`、`Full`。
- `ScalingFilter`：`Bilinear`、`CatmullRom`。
- `VideoFrameDescriptor`（`readonly record struct`）：
  - 字段：`int Width`, `int Height`, `PixelFormat PixelFormat`, `ColorMatrix ColorMatrix`, `ColorPrimaries ColorPrimaries`, `TransferFunction TransferFunction`, `ColorRange ColorRange`。
  - 校验规则：`Width > 0 && Height > 0`；对于 4:2:0 格式，`Width` 与 `Height` 必须为偶数（或色度平面尺寸统一按 `(Width + 1) / 2` 与 `(Height + 1) / 2` 计算，M2 约定 4:2:0 要求偶数宽高，非法时抛出 `ArgumentOutOfRangeException`）。
- `VideoFramePlane`（`readonly ref struct`）：
  - 字段：`ReadOnlySpan<byte> Data`, `int Stride`（行步长，单位字节，允许大于有效行宽以支持 FFmpeg 等外部解码器的 32/64 字节行对齐）。
- `VideoFrameData`（`readonly ref struct`）：
  - 字段：`VideoFrameDescriptor Descriptor`, `VideoFramePlane Plane0`, `VideoFramePlane Plane1`, `VideoFramePlane Plane2`（2 平面格式 `Nv12`/`P010` 中 `Plane2` 为 `default`）。
- `VideoRenderOptions`（`readonly record struct`）：
  - 字段：`ScalingFilter ScalingFilter = ScalingFilter.CatmullRom`（后续 M3/M4 在此结构上扩展 `PeakNits`、`TargetNits`、`DebandEnabled` 等，避免反复破坏 `IVideoRenderEngine` 签名）。

### 2.2 `IVideoRenderEngine` 扩展

在保留 M1 全部现有成员的基础上新增：

```csharp
/// <summary>获取或设置当前渲染选项。</summary>
VideoRenderOptions RenderOptions { get; set; }

/// <summary>
/// 提交一帧 CPU 侧视频数据供后续渲染使用；方法返回后调用方可立即复用或释放源缓冲区。
/// </summary>
void SubmitFrame(VideoFrameData frame);
```

- 语义要求：
  - `SubmitFrame` 负责校验 `Descriptor` 与每个平面的 `Stride` 和 `Data.Length`（`Stride >= rowBytes` 且 `Data.Length >= Stride * (planeHeight - 1) + rowBytes`），并将有效像素逐行紧凑复制到引擎内部暂存缓冲；方法返回后不保留任何指向调用方内存的引用。
  - 若尚未调用过 `SubmitFrame`，`RenderFrame()` 安全静默返回（或保持清屏黑底），不触发验证层错误。
  - 同一帧提交后，允许连续调用多次 `RenderFrame()`（例如窗口缩放或静态测试图重绘）而无需重复 `SubmitFrame`。

---

## 3. 洁净室算法与数学规范

所有公式均依据公开标准独立实现，不得参考或翻译 LGPL/GPL 源码。

### 3.1 ITU-R 色彩矩阵与 Range 展宽（`ColorPipelineMath`）

公开标准亮度权重常数（$K_G = 1 - K_R - K_B$）：

| 矩阵 | 标准来源 | $K_R$ | $K_G$ | $K_B$ |
| --- | --- | --- | --- | --- |
| `Bt601` | ITU-R BT.601 | `0.299` | `0.587` | `0.114` |
| `Bt709` | ITU-R BT.709 | `0.2126` | `0.7152` | `0.0722` |
| `Bt2020` | ITU-R BT.2020 | `0.2627` | `0.6780` | `0.0593` |

设归一化且去偏移后的 $Y \in [0, 1]$，$Cb, Cr \in [-0.5, 0.5]$，标准 Y'CbCr → R'G'B' 变换为：

$$
\begin{aligned}
R' &= Y + 2(1 - K_R)\,Cr \\
G' &= Y - \frac{2 K_B (1 - K_B)}{K_G}\,Cb - \frac{2 K_R (1 - K_R)}{K_G}\,Cr \\
B' &= Y + 2(1 - K_B)\,Cb
\end{aligned}
$$

对应反向 RGB → Y'CbCr（供 `SyntheticTestBench` 生成精确的 YUV 测试帧）：

$$
\begin{aligned}
Y  &= K_R R' + K_G G' + K_B B' \\
Cb &= \frac{B' - Y}{2(1 - K_B)} \\
Cr &= \frac{R' - Y}{2(1 - K_R)}
\end{aligned}
$$

**Range 展宽与位深归一化**（$n \in \{8, 10\}$，$M = 2^n - 1$）：
- **Limited Range**：
  - 8-bit（$M = 255$）：$Y \in [16, 235]$（跨度 `219`），$Cb/Cr \in [16, 240]$（中心 `128`，跨度 `224`）：
    - $Y = (y_{\text{norm}} - \frac{16}{255}) \cdot \frac{255}{219}$，$\; C = (c_{\text{norm}} - \frac{128}{255}) \cdot \frac{255}{224}$
  - 10-bit（$M = 1023$）：$Y \in [64, 940]$（跨度 `876`），$Cb/Cr \in [64, 960]$（中心 `512`，跨度 `896`）：
    - $Y = (y_{\text{norm}} - \frac{64}{1023}) \cdot \frac{1023}{876}$，$\; C = (c_{\text{norm}} - \frac{512}{1023}) \cdot \frac{1023}{896}$
- **Full Range**：
  - $Y = y_{\text{norm}}$，$\; C = c_{\text{norm}} - \frac{2^{n-1}}{2^n - 1}$（8-bit 为 `128/255`，10-bit 为 `512/1023`）。

`ColorPipelineMath` 提供：
- `ComputeYuvToRgbMatrix(ColorMatrix, ColorRange, int bitDepth)`：返回 3×3 矩阵与 3 元偏移（或预融合的 `Matrix4x4` / 3 个 `Vector4` 行向量），CPU 单元测试与 GPU Push Constant 共用同一套数值计算，保证 CPU/GPU 零偏差。
- `RgbToYuvCode(float r, float g, float b, ColorMatrix, ColorRange, int bitDepth)`：生成量化后的 8-bit / 10-bit Y/Cb/Cr 整数码值。
- `Normalize10BitSample(ushort raw, PixelFormat format)` 与 `UnpackR8G8To10BitNormalized(byte lowByte, byte highByte, PixelFormat format)`：明确覆盖 `Yuv420P10Le`（低 10 位 `/ 1023.0`）与 `P010`（高 10 位 `(raw >> 6) / 1023.0` 等价于 `raw / 65472.0`）。

### 3.2 10-bit 纹理格式探测与 `R8G8_UNORM` 回退策略

10-bit 上传前，在 `StagingFrameUploader`（或 `VulkanContext` 能力探测中）通过 `vkGetPhysicalDeviceFormatProperties` 检查：
- `VK_FORMAT_R16_UNORM` 与 `VK_FORMAT_R16G16_UNORM` 的 `optimalTilingFeatures` 是否同时包含：
  - `VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT`
  - `VK_FORMAT_FEATURE_TRANSFER_DST_BIT`
  - `VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT`（仅用于原生 16-bit 线性色度采样；若仅缺失线性过滤特征，也可退化为着色器手动双线性）

根据探测结果决策上传路径（同时允许在诊断快照与测试中显式强制回退以验证两条路径）：

| 像素格式 | 原生路径（支持 `R16_UNORM` / `R16G16_UNORM`） | 回退路径（不支持 16-bit UNORM） |
| --- | --- | --- |
| `Yuv420P` | 3 张 `R8_UNORM`（Y / U / V） | 同左 |
| `Nv12` | 1 张 `R8_UNORM`（Y）+ 1 张 `R8G8_UNORM`（UV） | 同左 |
| `Yuv420P10Le` | 3 张 `R16_UNORM`；着色器乘 `65535.0 / 1023.0` | 3 张 `R8G8_UNORM`（`r=LSB, g=MSB`）；**强制 `NEAREST` 采样**，着色器重组 `(r*255 + g*255*256) / 1023.0` 并手动双线性插值色度 |
| `P010` | 1 张 `R16_UNORM`（Y）+ 1 张 `R16G16_UNORM`（UV）；着色器乘 `65535.0 / 65472.0` | 1 张 `R8G8_UNORM`（Y）+ 1 张 `R8G8B8A8_UNORM`（UV：`rg=U, ba=V`）；**强制 `NEAREST` 采样**，着色器重组并 `/ 65472.0` |

> **关键约束**：`R8G8_UNORM` / `R8G8B8A8_UNORM` 打包路径**严禁使用 `VK_FILTER_LINEAR`**，因为对高低字节独立线性插值会在进位边界产生严重噪点。回退路径必须使用 `VK_FILTER_NEAREST`（或 `texelFetch`）并在着色器解包后再做浮点双线性插值。

### 3.3 Catmull-Rom Bicubic 缩放（Keys 1981，$a = -0.5$）

公开标准 1D 立方卷积核（$t = |x|$）：

$$
W(t) = \begin{cases}
1.5\,t^3 - 2.5\,t^2 + 1, & 0 \le t < 1 \\
-0.5\,t^3 + 2.5\,t^2 - 4\,t + 2, & 1 \le t < 2 \\
0, & t \ge 2
\end{cases}
$$

- 数学性质（必须在 NUnit 中断言）：
  - $W(0) = 1$，$W(1) = W(2) = 0$；
  - 对任意小数偏移 $f \in [0, 1)$，4 点权重之和 $W(1+f) + W(f) + W(1-f) + W(2-f) \equiv 1$（误差 $< 10^{-6}$）。
- GPU 实现：
  - `scale.frag` 采样 Stage 1 产出的源分辨率 `RGBA16F` 纹理，以 Push Constant 传入源尺寸、目标尺寸、滤镜模式（`0 = Bilinear`，`1 = CatmullRom`）以及保持源宽高比的 Letterbox/Pillarbox 归一化内容矩形（内容区域外输出纯黑 `(0, 0, 0, 1)`）。
  - `CatmullRom` 模式下，对目标 UV 映射到的源像素坐标 `p = uv * srcSize - 0.5`，取中心 `base = floor(p)` 与小数 `f = p - base`，计算 4×4 邻域坐标（`clamp` 到 `[0, srcSize - 1]`），通过 `texelFetch` 采样并按 $W_x(i) \cdot W_y(j)$ 加权求和，输出到目标分辨率 `RGBA16F` 中间纹理。

---

## 4. Vulkan 1.1 渲染管线与同步设计

### 4.1 帧上传与双帧槽零竞争机制（`StagingFrameUploader`）

为同时满足 **2 Frames in Flight 无数据竞争**、**热路径 0 B/frame** 以及 **提交一次静态帧后可反复重绘**：

1. **CPU 暂存缓冲（紧凑布局）**：
   - `SubmitFrame(VideoFrameData frame)` 将传入的各平面按 `rowBytes` 逐行剥离 `Stride` padding 拷贝进引擎持有的紧凑 `byte[]`（仅在 `Width`/`Height`/`PixelFormat` 变化时重新分配，稳态 0 分配），记录 `_submittedDescriptor` 并递增 `_submittedGeneration`。
2. **每帧槽独立 GPU 上传资源（`slot = 0, 1`）**：
   - 每个帧槽独立持有：
     - 1 个持久映射的 `HOST_VISIBLE | HOST_COHERENT` Staging `VkBuffer`（按当前帧总紧凑字节数按需重建，单 Buffer 内按 16 字节对齐切分 Plane 0 / Plane 1 / Plane 2 偏移）。
     - 对应当前格式与探测结果的 2 或 3 张 `DEVICE_LOCAL` 平面 `VkImage` + `VkImageView` + `VkSampler` + `VkDescriptorSet`（最多 3 个 `CombinedImageSampler` 绑定：`binding = 0, 1, 2`，2 平面格式下 `binding = 2` 绑定占位/复用 `binding = 1` 的视图，满足 Vulkan 描述符静态有效性要求）。
     - `ulong _uploadedGeneration[2]`，记录每个帧槽已同步到 GPU 的帧世代。
3. **录制期同步（位于 `RenderFrame` 的 `WaitForFrame(slot)` 之后）**：
   - 若 `_uploadedGeneration[slot] != _submittedGeneration`：
     - 若分辨率或格式变化，在 `vkDeviceWaitIdle()` 后重建两槽的 Staging Buffer 与平面纹理，并通知 `VulkanRenderer` 同步源尺寸中间纹理。
     - 将紧凑 CPU 缓冲一次性 `Buffer.MemoryCopy` 写入当前槽的持久映射 Staging 指针。
     - 对每张平面纹理插入屏障：`UNDEFINED / SHADER_READ_ONLY_OPTIMAL` → `TRANSFER_DST_OPTIMAL`（`srcStage = TopOfPipe / FragmentShader`, `dstStage = Transfer`, `dstAccess = TransferWrite`）。
     - 调用 `vkCmdCopyBufferToImage` 上传各平面。
     - 插入屏障：`TRANSFER_DST_OPTIMAL` → `SHADER_READ_ONLY_OPTIMAL`（`srcStage = Transfer`, `srcAccess = TransferWrite`, `dstStage = FragmentShader`, `dstAccess = ShaderRead`）。
     - 更新 `_uploadedGeneration[slot] = _submittedGeneration`。

### 4.2 多 Pass 数据流（M2 实际执行序列）

```text
[Stage 0] Staging Upload (仅在帧世代变化时录制)
    Staging VkBuffer --vkCmdCopyBufferToImage--> Plane0 / Plane1 / (Plane2) 纹理 (SHADER_READ_ONLY_OPTIMAL)
        |
[Stage 1] YUV-to-RGB Pass (yuv_to_rgb.frag)
    输入: set=0, binding=0/1/2 (YUV 平面纹理) + PushConstant (矩阵、偏移、10-bit 缩放、格式/回退标志、色度尺寸)
    输出: Intermediate[0] (srcWidth × srcHeight, VK_FORMAT_R16G16B16A16_SFLOAT)
    屏障: COLOR_ATTACHMENT_OPTIMAL -> SHADER_READ_ONLY_OPTIMAL
        |
[Stage 5] Scaling Pass (scale.frag)
    输入: set=0, binding=0 (Intermediate[0]) + PushConstant (srcSize, dstSize, filterMode, contentRect)
    输出: Intermediate[1] (swapchainWidth × swapchainHeight, VK_FORMAT_R16G16B16A16_SFLOAT)
    屏障: COLOR_ATTACHMENT_OPTIMAL -> SHADER_READ_ONLY_OPTIMAL
        |
[Present] Final Present Pass (present_video.frag)
    输入: set=0, binding=0 (Intermediate[1])
    输出: Swapchain Image (B8G8R8A8_UNORM / R8G8B8A8_UNORM, clamp to [0, 1]，不做二次 sRGB OETF)
```

> **为何 M2 的 `present_video.frag` 不做 sRGB OETF**：`YUV → RGB` 矩阵产出的是已完成非线性编码的 R'G'B' 视频信号；若再叠加 sRGB OETF 会导致画面二次提亮偏灰。完整 EOTF → 线性域处理 → OETF 在 M3 落地时统一接入 Stage 4。

### 4.3 `VulkanDiagnostics` 扩展

在 `VulkanDiagnostics` 中新增两个只读诊断字段（或描述字符串），供沙盒面板核实：
- `bool Native16BitTextureSupported`：物理设备是否支持 `R16_UNORM` / `R16G16_UNORM` 原生采样。
- `string ActiveUploadPath`：当前实际生效的上传路径描述（例如 `R16_UNORM`、`R8G8_UNORM fallback`、`R8_UNORM`、`n/a`）。

---

## 5. `SyntheticTestBench` 合成测试帧规范

在 `Banned.Video.Core/Utils/SyntheticTestBench.cs` 中保留既有四象限参考基准（不破坏已有 17 个 NUnit 用例），新增两种面向 M2 验收的 CPU 合成 YUV 帧生成器（写入调用方提供的 `Span<byte>`，稳态零堆分配）：

1. **SMPTE 彩条帧（`GenerateSmpteBars`）**：
   - 支持全部 4 种 `PixelFormat`（`Yuv420P` / `Nv12` / `Yuv420P10Le` / `P010`）、3 种 `ColorMatrix`（BT.601/709/2020）与 2 种 `ColorRange`（Limited/Full）。
   - 顶区（75% 高度）按 7 等分垂直条依次为 **75% 灰白、黄、青、绿、品红、红、蓝**（R'G'B' 幅度 `0.75`）；底区（25% 高度）为黑/白/灰阶块，方便同时核验色度准确度与 Limited/Full 黑白电平（16/235 与 64/940 不发灰、不裁切）。
   - 使用 `ColorPipelineMath.RgbToYuvCode` 生成各平面字节，4:2:0 色度采用 2×2 块均值或左上像素精确编码，同时支持调用方传入带 Padding 的 `Stride`（用于单测与沙盒验证非紧凑 Stride 上传）。
2. **斜线网格帧（`GenerateDiagonalGrid`）**：
   - 在深灰背景上绘制多角度细斜线（15°、30°、45°）、同心圆/棋盘网格与 1px 高对比度白线。
   - 默认生成低分辨率（如 `320×180` 或 `640×360`），在 1280×720+ 沙盒窗口中放大显示，直观对比 `Bilinear`（模糊/锯齿）与 `CatmullRom`（边缘锐利、无明显锯齿或过强振铃）。

---

## 6. 验收标准与验证命令

### 6.1 构建、着色器与单元测试（必须全部 0 警告 0 错误）

```powershell
dotnet build Banned.Video.slnx -c Debug
dotnet build Banned.Video.slnx -c Release
dotnet test Banned.Video.slnx -c Debug --no-build
```

- 新增全部 `.frag` 着色器在构建期通过 `glslc --target-env=vulkan1.1` 编译并嵌入程序集，另用 `spirv-val --target-env vulkan1.1` 逐个校验 exit=0。
- NUnit 测试（数值容差明确，不得只测“不抛异常”）：
  - **色彩矩阵数值精度**：BT.601 / BT.709 / BT.2020 × Limited / Full × 8-bit / 10-bit 对 7 个 SMPTE 标准色及纯黑/纯白执行 `RGB → YUV 量化 → YUV→RGB 还原`，还原误差：
    - 8-bit：$|R' - R'_{ref}| \le 1.5 / 255$（约 `0.006`）
    - 10-bit：$|R' - R'_{ref}| \le 1.5 / 1023$（约 `0.0015`）
  - **10-bit 布局与回退一致性**：`Yuv420P10Le` 与 `P010` 分别走原生归一化与 `R8G8_UNORM` 字节解包，两者差异 $< 10^{-6}$。
  - **Catmull-Rom 核函数**：$W(0)=1$、$W(1)=0$、$W(2)=0$，1000 个采样点 4 权重之和与 `1.0` 误差 $< 10^{-6}$。
  - **Stride 与零分配**：非紧凑 Stride（行尾填充哨兵字节 `0xAA`）生成的测试帧像素精确且哨兵不越界；稳态帧生成 0 B 托管分配。

### 6.2 沙盒运行时验收（Windows 必验）

```powershell
dotnet run --project Banned.Video.Sandbox -c Debug --no-build
```

| 验收项 | 通过标准 |
| --- | --- |
| 4 种格式切换 | 依次切换 `YUV420P`、`NV12`、`YUV420P10LE`、`P010`，SMPTE 7 色彩条颜色准确、无绿屏/紫屏/条纹错位。 |
| 10-bit 回退验证 | 在强制开启 `R8G8_UNORM` 回退路径时，`YUV420P10LE` 与 `P010` 画面与原生 `R16_UNORM` 路径视觉一致，无进位噪点。 |
| 矩阵与 Range | 切换 BT.601 / BT.709 / BT.2020 与 Limited / Full，黑白电平与色度表现符合预期（Limited 黑电平为纯黑而非灰底）。 |
| Bicubic 缩放 | 切换到斜线网格图，拖动窗口缩放并切换 `Bilinear` / `CatmullRom`，Catmull-Rom 边缘清晰、保持宽高比居中（黑边正确）、无明显锯齿或过强振铃。 |
| 同步、回收与零分配 | 切换格式/分辨率/窗口连续缩放/分离重挂期间，Khronos 验证层 **0 Error / 0 Warning**；稳态 `hot-path max alloc: 0 B/frame`。 |
