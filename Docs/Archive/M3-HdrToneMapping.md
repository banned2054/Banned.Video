# M3 HDR 转 SDR 核心管线（PQ/HLG + BT.2390）

M3 在 M2 的帧上传、色彩矩阵与 Bicubic 缩放管线之上，插入完整的 **HDR 转 SDR 色彩与色调映射管线（Stage 4）**：覆盖 SMPTE ST.2084（PQ）与 ITU-R BT.2100（HLG）EOTF、ITU-R BT.2390 PQ 域 Hermite 样条高光滚降、CIE 1931 推导的 BT.2020 → BT.709 线性色域映射（含保亮度去饱和），以及 BT.1886 / sRGB OETF。全程依据公开标准洁净室独立实现，不依赖 FFmpeg，由 `SyntheticTestBench` 生成 10-bit PQ 阶梯图与 HLG 测试帧，在 NUnit 与 Avalonia 沙盒中独立验收。[项目总计划](../../PLAN.md#4-6-个大里程碑)

---

## 1. 目标与项目职责边界

M3 严格按 [PLAN.md](../../PLAN.md#3-固定渲染管线数据流) 的固定管线顺序，在 **Stage 1（YUV→RGB 矩阵）** 与 **Stage 5（Bicubic Scaling）** 之间落地 **Stage 4（HDR EOTF + BT.2390 + Gamut + OETF）**：

```
[Stage 0] YUV/P010 Staging Upload
    |
[Stage 1] YUV-to-RGB Matrix              -> 源分辨率 RGBA16F (SourceA)
    |
[Stage 4] HDR EOTF + BT.2390 + Gamut + OETF -> 源分辨率 RGBA16F (SourceB)  [M3 新增]
    |     (SDR 同色域同传输函数时直通跳过，零损耗)
[Stage 5] Bicubic Scaling                -> 目标分辨率 RGBA16F (Target)
    |
[Stage 6] Present                        -> Swapchain UNORM
```

| 项目 | M3 职责与目录归属 |
| --- | --- |
| `Banned.Video.Core` | `Models/`：新增 `HdrMetadata`、`HdrToneMapParameters`，扩展 `VideoFrameDescriptor`（可选 `HdrMetadata`）与 `VideoRenderOptions`（`PeakNits`、`TargetNits`、`TargetTransfer`、`ToneMappingEnabled`、`OverrideContentPeakNits`）；`Utils/`：在 `ColorPipelineMath` 中实现 PQ EOTF/OETF、HLG 逆 OETF/OETF/OOTF、BT.2390 Hermite EETF、CIE 1931 色域矩阵推导与保亮度去饱和、sRGB/BT.1886 OETF；在 `SyntheticTestBench` 中新增 10-bit PQ 0–10000 nits 阶梯图与 HLG 测试帧生成。 |
| `Banned.Video.Vulkan` | `Services/`：将 `VulkanTexturePool` 源分辨率域扩展为 Ping-Pong 双缓冲（`SourceA` / `SourceB`，供 M3 及后续 M4/M5 复用）；在 `VulkanRenderer` 中新增 Stage 4 `hdr_tonemap` 管线与 Push Constant，实现 HDR/跨色域执行与 SDR 同域直通；`Utils/`：在 `BuiltInShaders` 中加载 `hdr_tonemap.frag.spv`；`Shaders/`：新增 GLSL 450 着色器 `hdr_tonemap.frag`。 |
| `Banned.Video.Avalonia` | `Presentation/Controls/VideoView.cs` 保持薄适配职责不变，不引入色彩或 HDR 逻辑。 |
| `Banned.Video.Sandbox` | 升级 `Presentation/Views/MainWindow.axaml(.cs)` 与 `Services/SelfTestRunner.cs`：新增测试图选项（`PQ 阶梯 (0-10000 nits)`、`HLG 测试图`）、实时可调参数（`PeakNits`、`TargetNits`、`TargetTransfer`、`ToneMapping` 开关），并扩展自动化自检验证 PQ 阶梯单调性、高光层次保留、暗部保真与 BT.2390 开关对照。 |
| `Banned.Video.Tests` | 新增 `HdrToneMappingTests`（并补充 `CoreContractTests`、`SyntheticTestBenchTests`）：对 PQ/HLG 往返精度、BT.2390 膝点连续性/一阶导连续性/高光单调性/暗部线性保真、BT.2020→BT.709 矩阵精确性与 D65 白点不变性、sRGB/BT.1886 OETF 精度、以及 PQ/HLG 合成帧数值做严格容差断言。 |

**硬性约束**：
- 严禁参考或翻译任何 LGPL/GPL 实现（如 `libplacebo`），所有公式严格来源于下方公开标准。
- 严格锁定 Vulkan 1.1 核心集（无 Dynamic Rendering、无 Synchronization2），显式 `vkCmdPipelineBarrier` 管理 `SourceA` / `SourceB` 布局转换。
- 100% NativeAOT & Trimming 兼容，热路径（稳态 `RenderFrame`）严格零托管堆分配（`0 B/frame`）。
- 公开 API 必须带中英双语 `<para>` XML 文档注释，遵循 `AGENTS.md` §4 与 `Docs/code-style.md`。

---

## 2. `Banned.Video.Core` 公开契约设计

### 2.1 新增与扩展值类型（`Banned.Video.Core/Models/VideoColorModels.cs` 与 `VideoFrameModels.cs`）

1. **`HdrMetadata`**（`readonly record struct`）：
   - `float MasteringDisplayMaxLuminance`（单位 nits，`0` 表示未提供）
   - `float MasteringDisplayMinLuminance`（单位 nits，`0` 表示未提供）
   - `float MaxContentLightLevel`（MaxCLL，单位 nits，`0` 表示未提供）
   - `float MaxFrameAverageLightLevel`（MaxFALL，单位 nits，`0` 表示未提供）
   - 静态属性 `HdrMetadata.None => default`。
   - `Validate()`：四个字段必须有限（非 `NaN` / 非 `Infinity`）且 `>= 0`；若 `MasteringDisplayMaxLuminance > 0`，则要求 `MasteringDisplayMinLuminance < MasteringDisplayMaxLuminance`。

2. **`VideoFrameDescriptor`**（向后兼容扩展）：
   - 在现有主构造函数末尾增加可选参数 `HdrMetadata HdrMetadata = default`。
   - `Validate()` 中增加 `HdrMetadata.Validate()` 调用。

3. **`VideoRenderOptions`**（向后兼容扩展）：
   - `ScalingFilter ScalingFilter { get; init; } = ScalingFilter.CatmullRom;`
   - `float PeakNits { get; init; } = 1000f;`（参考源峰值亮度，单位 nits，允许范围 `[100, 10000]`）
   - `float TargetNits { get; init; } = 203f;`（目标 SDR 显示峰值亮度，遵循 ITU-R BT.2408 参考白 203 nits，允许范围 `[50, 1000]`）
   - `TransferFunction TargetTransfer { get; init; } = TransferFunction.Srgb;`（目标输出传输函数，仅允许 `TransferFunction.Srgb` 或 `TransferFunction.Bt1886`）
   - `bool ToneMappingEnabled { get; init; } = true;`（是否启用 BT.2390 色调映射；关闭时直接以目标峰值归一化并裁切，便于对照）
   - `bool OverrideContentPeakNits { get; init; } = false;`（为 `true` 时强制使用 `PeakNits`，忽略帧内 `HdrMetadata` 中的 MaxCLL / MasteringMaxLuminance）
   - `Validate()`：校验 `ScalingFilter`、`TargetTransfer`（仅 `Srgb` / `Bt1886`）、`PeakNits`（有限且 `100 <= PeakNits <= 10000`）与 `TargetNits`（有限且 `50 <= TargetNits <= 1000`），非法时抛出 `ArgumentOutOfRangeException`。
   - `VulkanRenderEngine.RenderOptions` setter 调用 `value.Validate()`。

4. **`HdrToneMapParameters`**（`readonly record struct`）：
   - 封装 CPU 预计算好的 Stage 4 参数，供 NUnit 与 GPU Push Constant 共享：
     - `bool NeedsPass`（是否需要执行 Stage 4；SDR 同色域同传输函数时为 `false` 直接跳过）
     - `TransferFunction SourceTransfer` / `TransferFunction TargetTransfer`
     - `float SourcePeakNits` / `float TargetPeakNits` / `float SourceMinNits` / `float TargetMinNits`
     - `float HlgSystemGamma`（HLG OOTF 系统伽马，按有效源峰值亮度计算）
     - `bool ToneMappingEnabled`
     - `Vector3 GamutRow0` / `Vector3 GamutRow1` / `Vector3 GamutRow2`（源色域线性 RGB → BT.709 线性 RGB 的 3×3 矩阵行向量）

**有效源峰值亮度解析规则（`ResolveSourcePeakNits`）**：
- 若 `options.OverrideContentPeakNits` 为 `true`：直接使用 `options.PeakNits`。
- 否则按优先级取有效值：
  1. `frame.HdrMetadata.MaxContentLightLevel > 0` → 取 `MaxContentLightLevel`；
  2. `frame.HdrMetadata.MasteringDisplayMaxLuminance > 0` → 取 `MasteringDisplayMaxLuminance`；
  3. 否则回退到 `options.PeakNits`（默认 `1000f`）。
- 最终钳制到 `[100f, 10000f]`。

---

## 3. 洁净室算法与数学规范（`ColorPipelineMath`）

所有公式严格依据公开标准独立推导与实现，CPU 参考函数与 GLSL 450 着色器保持逐项一致。

### 3.1 SMPTE ST.2084（PQ）EOTF / OETF

标准常数：
- $m_1 = \dfrac{2610}{16384} = 0.1593017578125$
- $m_2 = \dfrac{2523}{4096} \times 128 = 78.84375$
- $c_1 = \dfrac{3424}{4096} = 0.8359375$
- $c_2 = \dfrac{2413}{4096} \times 32 = 18.8515625$
- $c_3 = \dfrac{2392}{4096} \times 32 = 18.6875$

**PQ EOTF**（非线性码值 $E' \in [0, 1]$ → 绝对线性亮度 $L \in [0, 10000]\text{ nits}$）：

$$
p = (\operatorname{clamp}(E', 0, 1))^{1 / m_2}, \quad
L = 10000 \cdot \left(\frac{\max(p - c_1,\; 0)}{\max(c_2 - c_3\,p,\; 10^{-12})}\right)^{1 / m_1}
$$

**PQ OETF / InvEOTF**（绝对线性亮度 $L \in [0, 10000]\text{ nits}$ → 非线性码值 $E' \in [0, 1]$）：

$$
Y = \operatorname{clamp}\left(\frac{L}{10000},\; 0,\; 1\right), \quad
Y_{m_1} = Y^{m_1}, \quad
E' = \left(\frac{c_1 + c_2\,Y_{m_1}}{1 + c_3\,Y_{m_1}}\right)^{m_2}
$$

### 3.2 ITU-R BT.2100（HLG）OETF / 逆 OETF / OOTF / EOTF

标准常数：
- $a = 0.17883277$
- $b = 1 - 4a = 0.28466892$
- $c = 0.5 - a \ln(4a) = 0.55991073$

**HLG 逆 OETF**（信号 $E' \in [0, 1]$ → 场景线性光 $E_S \in [0, 1]$）：

$$
E_S = \begin{cases}
\dfrac{{E'}^2}{3}, & 0 \le E' \le 0.5 \\[8pt]
\dfrac{\exp\!\left((E' - c) / a\right) + b}{12}, & 0.5 < E' \le 1
\end{cases}
$$

**HLG OOTF**（BT.2100 Table 5，将场景线性光映射为绝对显示亮度 $L_D \in [0, L_W]\text{ nits}$）：
- 系统伽马：$\gamma = 1.2 + 0.42 \log_{10}(L_W / 1000)$（当 $L_W = 1000\text{ nits}$ 时 $\gamma = 1.2$）。
- 场景亮度（BT.2020 权重）：$Y_S = 0.2627\,R_S + 0.6780\,G_S + 0.0593\,B_S$。
- 当 $Y_S \le 0$ 时输出 $(0, 0, 0)$；否则：

$$
(R_D, G_D, B_D) = L_W \cdot Y_S^{\gamma - 1} \cdot (R_S, G_S, B_S)
$$

**HLG OETF**（供 `SyntheticTestBench` 编码场景线性光 $E_S \in [0, 1]$ → 信号 $E' \in [0, 1]$）：

$$
E' = \begin{cases}
\sqrt{3 E_S}, & 0 \le E_S \le \dfrac{1}{12} \\[8pt]
a \ln(12 E_S - b) + c, & \dfrac{1}{12} < E_S \le 1
\end{cases}
$$

### 3.3 ITU-R BT.2390 EETF（PQ 域 Hermite 样条高光滚降）

严格按 ITU-R BT.2390 §5.4.1 在 PQ 感知均匀域执行滚降，**禁止**以线性压缩或简单 clamp 冒充：

1. 将源范围 $[L_B, L_W]$（M3 默认 $L_B = 0$，$L_W = \text{SourcePeakNits}$）与目标范围 $[L_{\min}, L_{\max}]$（M3 默认 $L_{\min} = 0$，$L_{\max} = \text{TargetPeakNits}$）通过 $\text{PQ\_InvEOTF}$ 转为 $L_B', L_W', L_{\min}', L_{\max}'$。
2. 当 $L_W \le L_{\max}$ 时无需滚降，直接透传。
3. 归一化到源 PQ 区间（$D = \max(L_W' - L_B', 10^{-6})$）：
   $$
   E_1 = \frac{E_{\text{PQ}} - L_B'}{D}, \quad
   \min\text{Lum} = \frac{L_{\min}' - L_B'}{D}, \quad
   \max\text{Lum} = \frac{L_{\max}' - L_B'}{D}
   $$
4. 膝点（Knee Start）：
   $$
   KS = 1.5 \cdot \max\text{Lum} - 0.5
   $$
   （若 $KS < 0$ 则取 $0$，保证极端高压缩比下依然单调无负拐点）。
5. 分段映射 $E_2(E_1)$：
   - 若 $E_1 < KS$：$E_2 = E_1$（暗部与中灰段严格 1:1 保真，不发灰）。
   - 若 $KS \le E_1 \le 1$：令 $T = \dfrac{E_1 - KS}{1 - KS}$，执行三次 Hermite 样条：
     $$
     E_2 = (2T^3 - 3T^2 + 1) \cdot KS + (T^3 - 2T^2 + T)(1 - KS) + (-2T^3 + 3T^2) \cdot \max\text{Lum}
     $$
   - 若 $E_1 > 1$：$E_2 = \max\text{Lum}$。
6. 黑电平调节（当 $\min\text{Lum} > 0$）：
   $$
   E_3 = E_2 + \min\text{Lum} \cdot (1 - E_2)^4
   $$
7. 反归一化并转回绝对线性亮度（nits）：
   $$
   E_4 = E_3 \cdot D + L_B', \quad L_{\text{out}} = \text{PQ\_EOTF}(E_4)
   $$

**RGB 通道应用方式（保色相 maxRGB 缩放）**：
- 对输入线性 RGB（单位 nits，负值先钳制至 $0$），取 $M = \max(R, G, B)$。
- 若 $M \le 10^{-6}$ 输出 $(0, 0, 0)$；否则计算 $L_{\text{out}} = \text{BT2390}(M)$，令缩放系数 $s = L_{\text{out}} / M$，输出 $(s R,\; s G,\; s B)$，再除以 $\text{TargetPeakNits}$ 归一化至 SDR 线性 $[0, 1]$ 域。
- 该方式同时保证：① 暗部与中灰零色偏；② 高光滚降保持 RGB 比例不偏色；③ 输出最大分量严格 $\le 1.0$，不产生高光硬切。

### 3.4 色域映射（CIE 1931 线性矩阵 + 保亮度去饱和）

依据公开 CIE 1931 $(x, y)$ 原色坐标与 D65 白点 $(0.3127, 0.3290)$ 独立推导 $M_{\text{RGB}\to\text{XYZ}}$ 与 $M_{\text{XYZ}\to\text{RGB}}$：

| 色域标准 | R $(x, y)$ | G $(x, y)$ | B $(x, y)$ | 白点 |
| --- | --- | --- | --- | --- |
| `Bt709`（目标 SDR） | `(0.640, 0.330)` | `(0.300, 0.600)` | `(0.150, 0.060)` | D65 `(0.3127, 0.3290)` |
| `Bt2020` | `(0.708, 0.292)` | `(0.170, 0.797)` | `(0.131, 0.046)` | D65 `(0.3127, 0.3290)` |
| `Bt601`（625-line EBU） | `(0.640, 0.330)` | `(0.290, 0.600)` | `(0.150, 0.060)` | D65 `(0.3127, 0.3290)` |

- 源色域线性 RGB → 目标 BT.709 线性 RGB 矩阵：$M = M_{\text{XYZ}\to\text{BT.709}} \cdot M_{\text{Src}\to\text{XYZ}}$（在 `ColorPipelineMath` 中用 `double` 推导并输出为 `float` 行向量，D65 白点映射满足 $M \cdot (1, 1, 1)^T = (1, 1, 1)^T$）。
- **保亮度去饱和（处理超 BT.709 色域负分量）**：
  - 矩阵变换后设 BT.709 线性亮度 $Y = 0.2126 R + 0.7152 G + 0.0722 B$。
  - 若 $Y \le 0$，直接钳制为 $(0, 0, 0)$。
  - 若存在负分量 $m = \min(R, G, B) < 0$，按亮度平面向灰轴 $(Y, Y, Y)$ 线性插值直至最小分量恰好为 $0$：
    $$
    t = \frac{Y}{Y - m}, \quad \text{rgb}' = Y + t \cdot (\text{rgb} - Y)
    $$
  - 若存在超 1 分量，再做同样保亮度压缩或最终钳制到 $[0, 1]$，避免硬截断负通道造成高饱和红/绿/蓝发紫或色相偏移。

### 3.5 SDR 传输函数（EOTF 与 OETF）

- **sRGB**（IEC 61966-2-1）：
  - EOTF：$L = E'/12.92$（$E' \le 0.04045$）；否则 $((E' + 0.055)/1.055)^{2.4}$。
  - OETF：$E' = 12.92 L$（$L \le 0.0031308$）；否则 $1.055 L^{1/2.4} - 0.055$。
- **BT.1886**（ITU-R BT.1886，参考黑电平 $L_B = 0$）：
  - EOTF：$L = (\max(E', 0))^{2.4}$。
  - OETF：$E' = (\max(L, 0))^{1/2.4}$。

---

## 4. `Banned.Video.Vulkan` 渲染管线与着色器设计

### 4.1 `VulkanTexturePool` 源分辨率域 Ping-Pong 扩展

- 将源分辨率域每帧槽从 1 张 `RGBA16F` 扩展为 **2 张 `RGBA16F`（`pingPong = 0, 1`）**，总计 `FrameSlotCount * 2 = 4` 张源域纹理（2 槽 × 2 张），独立追踪各自的 `VkImageLayout`。
- 暴露带索引的访问方法：`GetSourceImage(slot, index)`、`GetSourceView(slot, index)`、`GetSourceDescriptor(slot, index)`、`GetSourceLayout(slot, index)`、`SetSourceLayout(slot, index, layout)`（默认 index=0 保持与原有单索引语义清晰对应）。
- `VulkanRenderer` 为源域建立 `_sourceFramebuffers[slot, index]`（2 × 2 = 4 个 `VkFramebuffer`），均复用现有的 `_intermediateRenderPass`（`R16G16B16A16_SFLOAT`）。

### 4.2 Stage 4 着色器：`Banned.Video.Vulkan/Shaders/hdr_tonemap.frag`

- 标准 GLSL 450，经 `Banned.Video.Vulkan.csproj` 的 `glslc --target-env=vulkan1.1 -O` 编译为嵌入资源 `Banned.Video.Vulkan.Shaders.hdr_tonemap.frag.spv`。
- 输入：`layout(set = 0, binding = 0) uniform sampler2D uSource;`（复用 `_singleTextureDescriptorSetLayout`）。
- Push Constant 布局（严格 `<= 128` 字节，实测 **80 字节**，C# 构造时用 `sizeof(HdrToneMapPushConstants) == 80` 断言）：

```glsl
layout(push_constant) uniform HdrToneMapPushConstants
{
    vec4  gamutRow0AndSrcPeak;  // xyz = 色域矩阵第 0 行，w = 有效源峰值亮度 (nits)
    vec4  gamutRow1AndDstPeak;  // xyz = 色域矩阵第 1 行，w = 目标峰值亮度 (nits)
    vec4  gamutRow2AndHlgGamma; // xyz = 色域矩阵第 2 行，w = HLG 系统伽马
    vec4  minLuminance;         // x = sourceMinNits, y = targetMinNits, zw = 0
    ivec4 flags;                // x = srcTransfer (0=sRGB,1=BT.1886,2=PQ,3=HLG)
                                // y = dstTransfer (0=sRGB,1=BT.1886)
                                // z = toneMappingEnabled (0/1)
                                // w = applyGamutMatrix (0/1)
} pc;
```
（总计 `5 * 16 = 80` 字节，远小于 Vulkan 1.1 保证的 128 字节上限；C# `HdrToneMapPushConstants` 以 `[StructLayout(LayoutKind.Sequential)]` 严格对齐 80 字节并在构造函数中验证 `sizeof`。）

### 4.3 `VulkanRenderer` 录制顺序与直通优化

在 `VulkanRenderer.Render` 中：
1. 调用 `ColorPipelineMath.ComputeHdrToneMapParameters(desc, options)`（纯值类型计算，零堆分配）。
2. **Stage 1（YUV → RGB）**：写入 `Source[slot, 0]`，转换至 `ShaderReadOnlyOptimal`。
3. **Stage 4（HDR Tone Mapping）**：
   - 若 `toneMapParams.NeedsPass` 为 `true`：
     - 将 `Source[slot, 1]` 转为 `ColorAttachmentOptimal`；
     - 绑定 `_hdrToneMapPipeline`、采样 `Source[slot, 0]`、推送 `HdrToneMapPushConstants`、绘制全屏三角形；
     - 将 `Source[slot, 1]` 转为 `ShaderReadOnlyOptimal`；
     - `scaleInputIndex = 1`。
   - 若 `toneMapParams.NeedsPass` 为 `false`（例如 SDR BT.709 sRGB → sRGB 直通）：
     - 跳过 Stage 4，`scaleInputIndex = 0`（保持 M2 路径零额外开销与 0/255 像素一致性）。
4. **Stage 5（Bicubic Scaling）**：采样 `Source[slot, scaleInputIndex]`，写入 `Target[slot]`。
5. **Stage 6（Present）**：采样 `Target[slot]`，写入 Swapchain UNORM。

---

## 5. `SyntheticTestBench` 与 Sandbox 验收扩展

### 5.1 合成测试帧（`Banned.Video.Core/Utils/SyntheticTestBench.cs`）

1. **`GeneratePqStepChart`**：
   - 默认参数：1280×720、`Yuv420P10Le` / `P010`、`ColorMatrix.Bt2020`、`ColorPrimaries.Bt2020`、`TransferFunction.Pq`、`ColorRange.Limited`、`HdrMetadata(10000f, 0f, 10000f, 400f)`。
   - 顶区（75% 高度）：14 阶中性灰 PQ 亮度阶梯，从左到右依次为：`0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000` nits（通过 `ColorPipelineMath.PqOetf(nits)` 编码为非线性 R'=G'=B'，再经 BT.2020 Limited 10-bit 编码写入 Y/Cb/Cr）。
   - 底区（25% 高度）：7 个高饱和 BT.2020 色块（白、黄、青、绿、品红、红、蓝）在 1000 nits 下的 PQ 编码，用于验证 BT.2020 → BT.709 色域映射与高光不偏色。
   - 公开常量/查询方法 `PqStepNits`（14 阶标准亮度数组或方法 `GetPqStepNits(int index)`），供 NUnit 与 `SelfTestRunner` 共享精确真值。
2. **`GenerateHlgTestChart`**：
   - 默认参数：1280×720、`Yuv420P10Le` / `P010`、`ColorMatrix.Bt2020`、`ColorPrimaries.Bt2020`、`TransferFunction.Hlg`、`ColorRange.Limited`。
   - 顶区：10 阶场景线性光灰阶（`0.0, 0.02, 0.05, 0.1, 0.2, 0.35, 0.5, 0.7, 0.85, 1.0`）经 HLG OETF 编码。
   - 底区：7 个 BT.2020 彩条（场景线性光幅度 `0.75`）经 HLG OETF 编码。

### 5.2 Avalonia Sandbox 界面与自动化自检

- `MainWindow.axaml(.cs)` 新增：
  - `Pattern` 下拉新增：`PQ 阶梯 (0-10000 nits)`、`HLG 测试图`（切换至 PQ/HLG 时自动切换推荐的 10-bit + BT.2020 + Limited，用户仍可手动改）。
  - `PeakNits` 数值调节（`Slider` 或 `ComboBox`/数值步进，覆盖 `400 / 1000 / 4000 / 10000` nits，支持连续滑块调参）+ `Override Peak` 开关。
  - `TargetNits` 数值调节（覆盖 `100 / 203 / 300 / 400` nits，默认 `203`）。
  - `Output OETF` 下拉：`sRGB` / `BT.1886`。
  - `BT.2390 Tone Mapping` 复选框（默认勾选）。
  - 诊断面板追加当前 HDR 状态：`transfer: PQ -> sRGB | tone-map: BT.2390 (peak=10000 -> target=203 nits)` 或 `pass-through`。
- `SelfTestRunner` 扩展 M3 端到端验收步骤（保留 M2 全部回归检查）：
  1. **PQ 0–10000 nits 阶梯单调性与高光滚降验收**：开启 BT.2390（`Peak=10000, Target=203`）截屏采样 14 阶亮度：
     - 0 nits 阶纯黑（RGB ≤ 2/255，暗部不发灰）；
     - 1–100 nits 暗部/中灰与 CPU 参考值误差 ≤ 3/255；
     - 400 → 1000 → 2000 → 4000 → 10000 nits 严格单调递增且 10000 nits 接近纯白不过早饱和（证明高光保留层次而非硬切）。
  2. **BT.2390 开关对照**：关闭 `ToneMappingEnabled` 时，400/1000/4000/10000 nits 全部硬切至 255；开启后高光层次恢复。
  3. **PeakNits / TargetNits 实时响应**：切换 `TargetNits`（100 vs 203 vs 400）与 `PeakNits`（1000 vs 10000），验证中灰/高光采样亮度按预期变化。
  4. **HLG 测试图验收**：10 阶单调递增、底区彩条无异常色偏。
  5. **BT.1886 vs sRGB OETF 对照**：在 $(0, 1)$ 线性输入区间内，BT.1886 纯 2.4 幂 OETF（$L^{1/2.4}$）输出码值不低于 sRGB OETF（中灰与暗部码值在 BT.1886 下更高，符合 2.4 纯幂与 sRGB 线性暗段的标准差异）。
  6. **M2 回归 + 验证层 + 零分配**：原有 M2 检查全通过、Debug Validation Layer 0 Error / 0 Warning、HDR 模式下稳态渲染热路径 `0 B/frame`。

---

## 6. 单元测试与验收标准

### 6.1 NUnit 单元测试（`Banned.Video.Tests`）

- **PQ EOTF/OETF**：边界点（`0 -> 0`、`1 -> 10000`）、关键点（`100 nits`、`203 nits`、`1000 nits`、`4000 nits`）及全区间往返误差 `< 1e-4`。
- **HLG OETF/逆 OETF/OOTF**：分段衔接点 $E' = 0.5$（$E_S = 1/12$）左右连续、`0 -> 0`、`1 -> L_W`、往返误差 `< 1e-5`、$\gamma(1000) = 1.2$。
- **BT.2390 Hermite EETF**：
  - 暗部/中灰段（$E_1 < KS$）输出精确等于输入（误差 `< 1e-6`）；
  - 膝点 $KS$ 处 $C^0$ 值连续与 $C^1$ 一阶导数数值连续；
  - 滚降段（$KS \le E_1 \le 1$）严格单调递增且末端精确落在 $\max\text{Lum}$（误差 `< 1e-6`）；
  - $L_W \le L_{\max}$ 时直通无失真。
- **色域矩阵与去饱和**：
  - BT.709 → BT.709 为单位矩阵（误差 `< 1e-6`）；
  - BT.2020 → BT.709 与 BT.601 → BT.709 保持 D65 白点 $(1, 1, 1) \mapsto (1, 1, 1)$（误差 `< 1e-5`）；
  - 高饱和 BT.2020 原色经保亮度去饱和后所有分量 $\in [0, 1]$ 且 BT.709 亮度 $Y$ 守恒。
- **sRGB / BT.1886 OETF**：关键点与往返精度 `< 1e-5`。
- **SPIR-V 校验**：`hdr_tonemap.frag.spv` 及全部内置着色器经 `spirv-val --target-env vulkan1.1` 通过。

### 6.2 M3 完成验收清单

- [x] Debug 与 Release 冷构建零 Error、零 Warning。
- [x] NUnit 全部测试通过（覆盖 M1/M2 回归 + M3 全部数值断言）。
- [x] `spirv-val --target-env vulkan1.1` 校验全部 5 个内置着色器通过。
- [x] Avalonia 沙盒窗口实测 PQ 0–10000 nits 阶梯图与 HLG 测试图，所有自动化自检项 PASS。
- [x] Debug 构建下 Vulkan Validation Layer 零 Error / 零 Warning。
- [x] HDR 管线开启状态下稳态渲染热路径 `0 B/frame`。
- [x] 完成后将本文件归档至 `Docs/Archive/M3-HdrToneMapping.md`，并在 `PLAN.md` 中标记 M3 为 `[x]`，同步更新 `README.md` 与 `Docs/README.zh-CN.md`。

---

## 7. M3 实测验收记录

- **构建**：`dotnet build Banned.Video.slnx -c Debug` 与 `Release` 均为 0 Error、0 Warning。
- **SPIR-V 校验**：5 个内置着色器（`fullscreen.vert.spv`、`yuv_to_rgb.frag.spv`、`hdr_tonemap.frag.spv`、`scale.frag.spv`、`present_video.frag.spv`）均通过 `spirv-val --target-env vulkan1.1`。
- **NUnit 单元测试**：Debug / Release 均为 **317 / 317 PASS**（原 45 + M3 新增 272）。
- **Sandbox 自动化自检**：Debug / Release 均为 **40 / 40 PASS**（保留全部 24 条 M2 回归项 + 新增 16 条 M3 HDR 自检项；其中 `MatrixRange_Bt601_Limited` / `MatrixRange_Bt2020_Limited` 经色域映射参考比对 `maxBarDiff=1`）。
- **PQ 14 阶采样（Peak=10000 → Target=203 nits，sRGB，BT.2390 开启）**：`maxDiff=0`，关键阶梯实测/参考：`0 nits -> 0/0`、`100 nits -> 164/164`、`203 nits -> 195/195`、`1000 nits -> 241/241`、`10000 nits -> 255/255`（`P010` 路径完全一致）。
- **Validation Layer**：Debug 模式下 `ValidationLayer` 与 `HdrValidationLayer` 均为 `0 Error / 0 Warning`。
- **稳态渲染热路径**：HDR（PQ 10000→203）与 SDR 均为 `0 B/frame`（80 帧稳态统计）。
- **Push Constant**：`HdrToneMapPushConstants` 为 **80 字节**（5 × `vec4` / `ivec4`）。
