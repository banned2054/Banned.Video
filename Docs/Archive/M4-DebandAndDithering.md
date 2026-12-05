# M4 动漫画质核心（Deband + 蓝噪声 Dithering）

M4 在 M3 的帧上传、色彩矩阵、HDR 转 SDR 色调映射与 Bicubic 缩放管线之上，补齐面向动漫与高画质视频的两个关键画质阶段：**Stage 2（单 Pass 多半径随机对称 4 点采样 Deband）**与 **Stage 6（64×64 蓝噪声有序抖动）**。前者在源分辨率 `RGBA16F` 域消除视频压缩/低位深暗场色带同时在明确对比度边界下保护细线文字，后者在写入最终 UNORM 呈现目标前完成最后一步高频率有序抖动量化，避免 10-bit / `RGBA16F` 管线输出到 8-bit 显示器时重新产生色带。全程依据公开文献洁净室独立实现，不依赖 FFmpeg，由 `SyntheticTestBench` 生成暗场渐变与细线文字测试帧，在 NUnit 与 Avalonia 沙盒中独立验收。[项目总计划](../../PLAN.md#4-6-个大里程碑)

---

## 1. 目标与项目职责边界

M4 严格按 [PLAN.md](../../PLAN.md#3-固定渲染管线数据流) 的固定管线顺序，落地 **Stage 2（Deband，位于 YUV→RGB 之后、缩放与未来 `MAIN` `.hook` 之前）** 与 **Stage 6（Blue-Noise Dithering，写入 Swapchain 前的最后一步）**：

```
[Stage 0] YUV/P010 Staging Upload
    |
[Stage 1] YUV-to-RGB Matrix                 -> 源分辨率 RGBA16F (Source Ping-Pong 0)
    |
[Stage 2] Deband (单 Pass 多半径对称 4 点采样) -> 源分辨率 RGBA16F (Source Ping-Pong 翻转)   [M4 新增]
    |     (deband.NeedsPass == false 时整段跳过，零额外开销)
[Stage 4] HDR EOTF + BT.2390 + Gamut + OETF -> 源分辨率 RGBA16F (Source Ping-Pong 翻转)
    |     (toneMap.NeedsPass == false 时直通跳过)
[Stage 5] Bicubic Scaling (Catmull-Rom)     -> 目标分辨率 RGBA16F (Target)
    |
[Stage 6] Blue-Noise Dithering + Present    -> Swapchain UNORM (8-bit / 10-bit)          [M4 升级]
```

| 项目 | M4 职责与目录归属 |
| --- | --- |
| `Banned.Video.Core` | `Models/`：新增 `DebandParameters`，向后兼容扩展 `VideoRenderOptions`（`DebandEnabled`、`DebandIterations`、`DebandThreshold`、`DebandRange`、`DitherEnabled`）；`Utils/`：新增 `BlueNoiseLut`（洁净室 Ulichney Void-and-Cluster 64×64 蓝噪声生成、零均值偏移表与逐通道端点保真 CPU 有序抖动参考），在 `ColorPipelineMath` 中新增 `ComputeDebandParameters`、PCG-32 空间哈希、像素坐标对称 4 点采样与单 Pass 多半径保边混合 CPU 参考，在 `SyntheticTestBench` 中新增 `GenerateDarkGradientChart`（支持 SDR/PQ 的 10-bit 连续暗场渐变 + 粗量化色带区 + 洁净室 5×7 细线文字区）。 |
| `Banned.Video.Vulkan` | `Services/`：新增 `VulkanBlueNoiseTexture`（管理 64×64 `VK_FORMAT_R32_SFLOAT` 蓝噪声纹理的一次性 Staging 上传、按提交状态严格清理与独立 `set = 1` 描述符集）；在 `VulkanRenderer` 中将源域 Ping-Pong 索引追踪通用化，接入 Stage 2 `deband` 单 Pass 管线与 Push Constant，并将 Stage 6 `present_video` 管线升级为 `texelFetch` 同尺寸采样、逐通道 `0/1` 端点显式保真、双描述符集（`set = 0` Target、`set = 1` BlueNoise）+ Push Constant；`Utils/`：在 `BuiltInShaders` 中加载 `deband.frag.spv`；`Shaders/`：新增 `deband.frag`，升级 `present_video.frag`。 |
| `Banned.Video.Avalonia` | `Presentation/Controls/VideoView.cs` 保持薄适配职责不变，不引入画质算法逻辑。 |
| `Banned.Video.Sandbox` | 升级 `Presentation/Views/MainWindow.axaml(.cs)` 与 `Services/SelfTestRunner.cs`：新增测试图 `暗场渐变与细线文字 (1280×720)`，新增 Deband 开关/阈值/半径/迭代次数与蓝噪声抖动开关控件（保持顶部控制栏紧凑，不破坏 Letterbox 宽度约束），并扩展端到端自动化自检验证色带消除、细线保真、静态帧零蠕变、HDR+Deband 浅阶跃生效、4 种 `(deband.NeedsPass, toneMap.NeedsPass)` 组合与零堆分配。 |
| `Banned.Video.Tests` | 新增 `BlueNoiseLutTests` 与 `DebandTests`，补充 `CoreContractTests` 与 `SyntheticTestBenchTests`：对 64×64 蓝噪声双射性、偏移表及**实际量化后二值图案**的 2D DFT 径向功率谱低频抑制、逐通道 `0/1` 端点保持、Deband 像素空间对称几何、内部区域线性无偏与边界夹取安全、实际采样满足 $m_i \ge 1$ 细线精确保留与 $\Delta C < T$ 极低对比线预期行为、`VideoRenderOptions` 校验及暗场渐变合成帧做严格数值断言。 |

**硬性约束**：

- 严禁参考、复制或逐行翻译任何 LGPL/GPL 实现（如 `libplacebo`、`mpv` 着色器源码或现成预烘焙蓝噪声数组）；Deband 与 64×64 蓝噪声表均依据公开文献独立实现。
- 严格锁定 Vulkan 1.1 核心集（无 Dynamic Rendering、无 Synchronization2），复用 `VulkanTexturePool` 既有源域 Ping-Pong 双缓冲，不新增多余源域中间纹理，所有布局转换由显式 `vkCmdPipelineBarrier` 完成。
- 100% NativeAOT & Trimming 兼容，热路径（稳态 `RenderFrame`）严格零托管堆分配（`0 B/frame`）。
- 公开 API 必须带中英双语 `<para>` XML 文档注释，遵循 `AGENTS.md` §4 与 `Docs/code-style.md`。

---

## 2. `Banned.Video.Core` 公开契约设计

### 2.1 `VideoRenderOptions` 向后兼容扩展（`Banned.Video.Core/Models/VideoFrameModels.cs`）

在保留既有 M2/M3 字段与全零 `default(VideoRenderOptions)` 豁免语义的前提下，新增 M4 选项：

| 属性 | 类型 | `Default` 推荐值 | `default` 全零值 | 允许范围与语义 |
| --- | --- | --- | --- | --- |
| `DebandEnabled` | `bool` | `false` | `false` | 是否启用 Stage 2 单 Pass 多半径随机对称 4 点采样 Deband（默认关闭以兼顾通用片源性能与原始胶片颗粒，动漫/色带片源按需实时开启）。 |
| `DebandIterations` | `int` | `1` | `0`（使用期回退 `1`） | 单 Pass 内的多半径采样轮数，允许范围 `[1, 4]`；第 `i` 轮（0 基）最大采样半径为 `DebandRange * (i + 1)`。 |
| `DebandThreshold` | `float` | `0.016f` | `0f`（使用期回退 `0.016f`） | 归一化信号域保边阈值（约 `4.08 / 255`），允许范围 `[0.001f, 0.25f]`；值越大平滑越激进，差异低于阈值视为色带，显著高于阈值视为边缘细节。 |
| `DebandRange` | `float` | `16f` | `0f`（使用期回退 `16f`） | 首轮基础采样最大半径（源像素单位），允许范围 `[1f, 64f]`。 |
| `DitherEnabled` | `bool` | `true` | `false` | 是否在 Stage 6 写入最终 UNORM 呈现目标前启用 64×64 蓝噪声有序抖动（`Default` 默认开启；全零 `default` 保持 `false` 以延续“未设置”语义）。 |

**`Validate()` 约束**：

- `this == default` 的全零实例保持原样直接返回（未设置语义）。
- 任意非 `default` 实例除既有校验外，额外强制校验：
  - `DebandIterations` 位于 `[1, 4]`；
  - `DebandThreshold` 为有限值且位于 `[0.001f, 0.25f]`；
  - `DebandRange` 为有限值且位于 `[1f, 64f]`；
  - 越界、`NaN` 或无穷大一律抛出 `ArgumentOutOfRangeException`。
- `VulkanRenderEngine.RenderOptions` setter 继续调用 `value.Validate()`。

### 2.2 `DebandParameters`（`Banned.Video.Core/Models/VideoColorModels.cs`）

新增 `readonly record struct DebandParameters`，封装 CPU 侧解析后的 Stage 2 参数，供 NUnit 参考实现与 Vulkan Push Constant 共用：

```csharp
public readonly record struct DebandParameters(
    bool  NeedsPass,
    int   Iterations,
    float Threshold,
    float Range);
```

由 `ColorPipelineMath.ComputeDebandParameters(VideoRenderOptions options)` 纯值类型计算（零堆分配）：

- 当 `options == default` 或 `!options.DebandEnabled`：`NeedsPass = false`，其余字段填充回退默认值（`Iterations = 1, Threshold = 0.016f, Range = 16f`）。
- 当 `options.DebandEnabled == true`：先调用 `options.Validate()`，返回 `NeedsPass = true` 及对应已校验参数。

### 2.3 `BlueNoiseLut` 公开工具类（`Banned.Video.Core/Utils/BlueNoiseLut.cs`）

新增无状态静态类 `public static class BlueNoiseLut`：

- `public const int Size = 64;`
- `public const int TexelCount = Size * Size;`（`4096`）
- `public static ReadOnlySpan<ushort> Ranks64x64 { get; }`：进程内首次访问时以洁净室 Void-and-Cluster 生成并缓存的 64×64 秩表（`0..4095` 的精确置换）。
- `public static ReadOnlySpan<float> CenteredOffsets64x64 { get; }`：基于 `Ranks64x64` 预计算的零均值居中抖动偏移表，元素为 $\dfrac{\text{rank} + 0.5}{4096} - 0.5 \in [-0.49987793,\; +0.49987793]$，直接上传到 GPU `VK_FORMAT_R32_SFLOAT` 纹理。
- `public static void GenerateVoidAndCluster64x64(Span<ushort> destination)`：公开确定性构造入口，供单元测试验证构造性质与双射性（仅使用 `ArrayPool<T>` 临时缓冲，零持久化堆分配）。
- `public static float GetDitherOffset(int x, int y)`：按 `(x & 63, y & 63)` 环面平铺查询居中抖动偏移。
- `public static Vector3 ApplyOrderedDither(Vector3 rgb, int x, int y, int outputBitDepth = 8)`：与 `present_video.frag` 逐项一致的 CPU 参考函数（先逐通道钳制到 `[0, 1]`，再对严格满足 `0 < c < 1` 的通道叠加 `offset / ((1 << outputBitDepth) - 1)` 并钳制到 `[0, 1]`；`c <= 0` 或 `c >= 1` 的通道直接原样输出 `0` 或 `1`，显式保住纯黑与纯白端点；`outputBitDepth` 允许 `[1, 16]`，默认 `8`）。

---

## 3. 洁净室算法与数学规范

所有算法均严格依据公开技术文献独立推导，CPU 参考实现与 GLSL 450 着色器保持逐项一致。

### 3.1 Stage 2：单 Pass 多半径随机对称 4 点采样 Deband

**管线位置与单 Pass 语义**：
- Stage 2 紧接 Stage 1（YUV→RGB 矩阵）之后、位于 Stage 3/4/5 之前：源分辨率 `RGBA16F` 上色带阶梯处于原生像素网格，且无论 SDR（sRGB/BT.1886）还是 HDR（PQ/HLG）此时均处于感知近似均匀的非线性 `[0, 1]` 编码域。
- **单 Pass 多半径语义（明确规定）**：Stage 2 固定为 **单次全屏三角形 Draw**，仅将源域 Ping-Pong 翻转 1 次（不会随 `iterations` 增减渲染 Pass 或改变下游 Stage 4 的输入索引）。所有轮次 $i \in [0, \text{iterations} - 1]$ 的 4 个邻居均从**同一张输入纹理 `uSource`** 采样，且每一轮的保边权重一律与**不可变的原始中心像素 `srcCenter = texelFetch(uSource, coord, 0).rgb`** 比较，再对全部通过保边检验的轮次做加权均值融合（而非后一轮覆盖前一轮）。这一设计同时带来三项收益：① 多轮采样（最多 16 个对称样本）全部有效降低方差，不浪费前序轮次；② 各轮次顺序无关、不会在边缘附近逐轮漂移渗色；③ 距边缘较近的像素处大半径轮次自动拒收而小半径轮次仍可正常平滑背景。

#### 3.1.1 空间确定性整数哈希（PCG-RXS-M-XS-32）

禁止使用依赖三角函数精度、易在 4K 坐标产生斜纹且跨厂商结果漂移的 `fract(sin(...))` 伪随机。采用 M.E. O'Neill 公开算法 PCG-RXS-M-XS-32（见 Jarzynski & Olano, JCGT 2020）：

```glsl
uint PcgHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word  = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}
```

对源像素整数坐标 $(x, y)$ 与轮次索引 $i \in [0, \text{iterations} - 1]$、空间种子 $\text{seed}$（默认固定为 `0u`）：

$$
h_0 = \operatorname{PcgHash}\!\big(x + \operatorname{PcgHash}(y + \operatorname{PcgHash}(i \cdot 1664525\text{u} + \text{seed}))\big)
$$
$$
h_1 = \operatorname{PcgHash}(h_0 \oplus \text{0x9E3779B9u})
$$
$$
u_r = \frac{h_0 \mathbin{\&} \text{0x00FFFFFFu}}{16777216.0} \in [0, 1), \quad
u_\theta = \frac{h_1 \mathbin{\&} \text{0x00FFFFFFu}}{16777216.0} \in [0, 1)
$$

- 取低 24 位除以 $2^{24}$ 可在 IEEE-754 `float` 中无舍入误差表示，C# 与 GLSL 逐位一致。
- 默认 `seed = 0u`（纯空间确定性，不随重绘计数抖动），从根源上保证静态帧与动漫静止背景 **零蠕变噪点**。

#### 3.1.2 源像素坐标空间旋转正交对称 4 点采样与边界行为

第 $i$ 轮（$i = 0, 1, \dots, \text{iterations} - 1$）的最大半径为 $R_i = \text{range} \cdot (i + 1)$（源像素单位）。在**源像素坐标空间**构造面积均匀圆盘半径与正交偏移向量：

$$
r = \max\!\left(1.0,\; \sqrt{u_r} \cdot R_i\right), \quad
\theta = u_\theta \cdot \frac{\pi}{2}
$$
$$
\vec{\delta}_{1,\text{px}} = (r \cos\theta,\; r \sin\theta), \quad
\vec{\delta}_{2,\text{px}} = (-r \sin\theta,\; r \cos\theta)
$$

在像素空间中严格满足 $\vec{\delta}_{1,\text{px}} \cdot \vec{\delta}_{2,\text{px}} = 0$ 且 $|\vec{\delta}_{1,\text{px}}| = |\vec{\delta}_{2,\text{px}}| = r \in [1.0, R_i]$（CPU 契约方法 `ColorPipelineMath.ComputeDebandSampleOffsets` 直接输出像素坐标向量 $\vec{\delta}_{1,\text{px}}, \vec{\delta}_{2,\text{px}}$；在非正方形画幅如 1280×720 上，乘以 `invSrcSize` 转为归一化 UV 后两向量一般不再正交，几何验证一律在像素空间进行）。

随后换算为归一化 UV 偏移 $\vec{d}_1 = \vec{\delta}_{1,\text{px}} \odot \text{invSrcSize}$、$\vec{d}_2 = \vec{\delta}_{2,\text{px}} \odot \text{invSrcSize}$，以当前像素中心 $\vec{u} = \big((x, y) + 0.5\big) \odot \text{invSrcSize}$ 为中心，使用硬件双线性 + `CLAMP_TO_EDGE` 采样对称 4 点：

$$
S_0 = I(\vec{u} + \vec{d}_1),\quad
S_1 = I(\vec{u} - \vec{d}_1),\quad
S_2 = I(\vec{u} + \vec{d}_2),\quad
S_3 = I(\vec{u} - \vec{d}_2), \quad
\bar{S}_i = \frac{1}{4}(S_0 + S_1 + S_2 + S_3)
$$

- **内部区域线性无偏性**：对距图像四边至少 $R_{\max} = \text{range} \cdot \text{iterations}$ 像素的内部区域，4 个采样点全部落在画幅内，任意局部线性渐变满足 $\bar{S}_i = I(\vec{u})$（严格无偏）。
- **图像边缘 `CLAMP_TO_EDGE` 预期行为**：距四边小于 $R_i$ 的边缘像素在越界一侧会被夹取到边界像素，对称抵消不再严格成立，线性渐变在最外缘会产生轻微向内偏移；这是 `CLAMP_TO_EDGE` 的正常预期，要求边缘输出始终有限、无越界值域污染、无伪黑边，但不对距边 $< R_{\max}$ 的边缘像素断言零偏置。

#### 3.1.3 三重保边度量、多半径累积与细线保真成立条件

对第 $i$ 轮采样结果 $\bar{S}_i$ 与**原始中心像素** `srcCenter`，令阈值 $T = \max(\text{threshold}, 10^{-6})$，计算三项逐通道差异：

1. **均值偏差**：$\Delta_{\text{avg}} = |\text{srcCenter} - \bar{S}_i|$（捕获孤立点、杂点与强细线）
2. **对称对中点偏差**：$\Delta_{\text{mid}} = \max\!\left(\left|\frac{S_0 + S_1}{2} - \text{srcCenter}\right|,\; \left|\frac{S_2 + S_3}{2} - \text{srcCenter}\right|\right)$（捕获沿单一轴延伸的 1 px 定向细线与线条文字）
3. **最大单点偏差**：$\Delta_{\text{max}} = \max_{k \in \{0..3\}} |\text{srcCenter} - S_k|$（捕获阶跃边缘及其中点，避免跨边晕染）

取 RGB 三通道统一最大值（避免彩色细线/字幕通道分离产生彩边）：

$$
\text{max3}(v) = \max(v_R, v_G, v_B)
$$
$$
m_i = \max\!\left(
\frac{\text{max3}(\Delta_{\text{avg}})}{T},\;
\frac{\text{max3}(\Delta_{\text{mid}})}{T},\;
\frac{\text{max3}(\Delta_{\text{max}})}{2 T}
\right), \quad
w_i = 1 - \operatorname{smoothstep}(0.5,\; 1.0,\; m_i)
$$

跨全部轮次 $i = 0 \dots \text{iterations} - 1$ 累积通过检验的轮次均值并输出：

$$
\text{accumColor} = \sum_{i=0}^{K-1} w_i \bar{S}_i, \quad
\text{accumWeight} = \sum_{i=0}^{K-1} w_i, \quad
w_{\max} = \max_{0 \le i < K} w_i
$$
$$
\text{result} =
\begin{cases}
\operatorname{mix}\!\left(\text{srcCenter},\; \dfrac{\text{accumColor}}{\text{accumWeight}},\; w_{\max}\right), & \text{accumWeight} > 10^{-6} \\[8pt]
\text{srcCenter}, & \text{otherwise}
\end{cases}
$$

**边界与细线保真成立条件（以实际采样值为准的精确数值契约）**：
- **色带平滑区**：例如 2-LSB 暗场色带（阶跃高度 $2/255 \approx 0.00784$），在默认 $T = 0.016$ 下：$\Delta_{\text{avg}} \le 0.00784$、$\Delta_{\text{mid}} \le 0.00784$、$\Delta_{\text{max}} \le 0.01568$ → $m_i \le 0.49 < 0.5$ → $w_i = 1.0$，所有轮次充分参与平滑。
- **精确零模糊的充分条件**：像素输出逐位等于 `srcCenter`（精确零模糊）的充分条件是**每一轮的实际双线性采样结果均满足 $m_i \ge 1.0$**（即每轮满足 $\text{max3}(\Delta_{\text{avg}}) \ge T$、$\text{max3}(\Delta_{\text{mid}}) \ge T$ 或 $\text{max3}(\Delta_{\text{max}}) \ge 2 T$），此时恒有 $w_i = 0$，所有轮次拒收。
- **双线性插值衰减与低对比细线边界**：
  - 当原始边缘/细线对比度仅贴近 $2T$ 时（例如 $\Delta C = 2T = 0.032$ 的阶跃，在 $r \approx 1\text{ px}$、$\theta \approx 45^\circ$ 下），双线性采样会混合亮暗两侧而把实际采样差值压低至 $2T$ 以下（约 `0.025`），导致 $m_i < 1$ 并出现轻微局部混合；因此不能仅凭原始 $\Delta C \ge 2T$ 断言绝对零混合。真窗口细线验收继续以实际锐度保留率与笔画峰值容差为准（M4 测试图高对比文字 $\Delta C = 208/255 = 0.816$，中对比文字 $\Delta C = 36/255 = 0.141$，双线性衰减后仍远高于 $2T = 0.032$）。
  - 对于对比度显著低于 $T$ 的极弱 1 px 细线（例如默认 $T = 0.016$ 下对比度仅 `2/255 ≈ 0.00784` 且 4 个邻居均落入背景时），其幅值与 2-LSB 色带不可区分，会被平滑抹除；这是阈值型去色带算法的必然权衡，需通过调低 `DebandThreshold`（例如 `< 0.004`）保留。

---

### 3.2 Stage 6：64×64 蓝噪声有序抖动（Blue-Noise Ordered Dithering）

#### 3.2.1 洁净室 Void-and-Cluster 构造（Ulichney 1993）

依据 R. A. Ulichney, *"The Void-and-Cluster Method for Dither Array Generation"*（SPIE 1993）在 `Banned.Video.Core/Utils/BlueNoiseLut.cs` 中独立构造 $64 \times 64$ 周期环面蓝噪声阈值矩阵（$N = 64, M = 4096$）：

- **环面高斯核**：$\sigma = 1.5$ 像素，环面距离 $d_x = \min(|x_1 - x_2|, N - |x_1 - x_2|)$，$d_y = \min(|y_1 - y_2|, N - |y_1 - y_2|)$，核权重：
  $$
  G(d_x, d_y) = \exp\!\left(-\frac{d_x^2 + d_y^2}{2 \sigma^2}\right)
  $$
  增量能量维护采用 `double[4096]`（半径 $R = 7$ 覆盖 $4.67\sigma$，$e^{-7^2/(2\cdot 1.5^2)} < 2 \times 10^{-5}$，支持区域平移不变，确保环面总核和为严格常数）。
- **Phase 0（初始二值蓝噪声原型 $P_0$）**：
  - 使用固定种子的 PCG-32 随机置入 $N_0 = \lfloor 0.10 \times 4096 \rfloor = 410$ 个 `1`。
  - 循环执行：在所有 `1` 像素中寻找高斯能量 $E_{\text{ones}}$ 最大者（最紧聚簇）并移除；随后在所有 `0` 像素中寻找 $E_{\text{ones}}$ 最小者（最大空洞）并置为 `1`；若重新置入的像素与刚移除的像素相同（达到均衡）或达到迭代上限 `4096`，终止循环得到原型 $P_0$。
  - 所有 argmin/argmax 遇到数值相同时固定取最小行主序索引，保证跨平台 100% 确定性。
- **Phase 1（秩 `N_0 - 1` 递减至 `0`）**：
  - 从 $P_0$ 出发，每步寻找 `1` 像素中 $E_{\text{ones}}$ 最大者，移除之并赋予当前递减秩 `rank`，增量更新能量图。
- **Phase 2 & Phase 3（秩 `N_0` 递增至 `M - 1 = 4095`）**：
  - 重置工作模式回到 $P_0$。
  - 在环面上满足恒等式 $E_{\text{ones}}(p) + E_{\text{zeros}}(p) = \sum_{q} G(p - q) = C$（常数），因此 Ulichney Phase 2（在 `0` 像素中找最大空洞即 $\arg\min E_{\text{ones}}$）与 Phase 3（反转后找 `0` 的最紧聚簇即 $\arg\max E_{\text{zeros}}$）在数学上等价于统一规则：每步寻找 `0` 像素中 $E_{\text{ones}}$ 最小者，置为 `1` 并赋予当前递增秩 `rank`，直至全部 4096 个像素分配完毕。
- **性能**：总计约 $1.7 \times 10^7$ 次标量乘加，在 .NET 10 下进程内首次初始化仅需 ~10–20 ms，此后静态缓存零开销，不涉及外部不可溯源二进制表。

#### 3.2.2 居中抖动偏移与 Vulkan UNORM 端点显式保真

将 64×64 秩表 $\text{rank}(x, y) \in \{0, 1, \dots, 4095\}$ 转换为零均值居中偏移：

$$
d(x, y) = \frac{\text{rank}(x \bmod 64,\; y \bmod 64) + 0.5}{4096} - 0.5 \in \left[-0.49987793,\; +0.49987793\right]
$$

**Vulkan 浮点→UNORM 转换规则约束**：
依据 Vulkan 规范（[Floating-Point to Normalized Fixed-Point Conversion](https://docs.vulkan.org/spec/latest/chapters/fundamentals.html#fundamentals-fpfixedconv)），规范仅对精确 `0.0`（必转为 `0`）与精确 `1.0`（必转为 $Q = 2^b - 1$）给出确定性保证，而对非整数值仅建议就近舍入并允许实现差异。若对 `0.0` 或 `1.0` 仍叠加 $\pm 0.49988 / Q$，非就近舍入实现下存在纯白跌落到 `254` 或纯黑抬升到 `1` 的规范风险。

因此，Stage 6 对钳制到 $[0, 1]$ 的逐像素信号 $\text{rgb}$ 采用**逐通道显式端点保真 + 中间值单色等量抖动**：

$$
c_{\text{out}} =
\begin{cases}
0.0, & c \le 0.0 \\
1.0, & c \ge 1.0 \\
\operatorname{clamp}\!\left(c + \dfrac{d(x, y)}{Q},\; 0.0,\; 1.0\right), & 0.0 < c < 1.0
\end{cases}
$$

该构造严格保证：
1. **跨实现端点确定性**：纯黑（含 Letterbox / Pillarbox 黑边、PQ 0 nits、暗场最左端 `x = 0`）与纯白（含 PQ 10000 nits、纯色块激活通道 `1.0`）直接输出精确 IEEE `0.0` / `1.0`，任何合规 Vulkan 硬件均 100% 落地为精确 `0` / `Q`；
2. **有界均值误差与真蓝噪声频谱**：对有限 64×64 秩表（4096 级），按就近舍入时任意均匀中间色块 $v \in (0, Q)$ 的整块 64×64 量化均值误差严格有界，上界为 $\dfrac{1}{2 \times 4096} = \dfrac{1}{8192}\text{ LSB} \approx 1.22 \times 10^{-4}\text{ LSB}$，且量化后的二值/双电平图案在二维空间呈现各向同性高频蓝噪声分布；
3. **中性灰零色偏**：RGB 中间值通道施加同一标量 $d(x, y)$，暗场灰阶零彩色噪点；
4. **静态帧零蠕变**：绑定屏幕整数像素坐标 `ivec2(gl_FragCoord.xy) & 63`，静态帧无任何时间闪烁。

---

## 4. `Banned.Video.Vulkan` 渲染管线与着色器设计

### 4.1 源分辨率域 Ping-Pong 通用化与显式 Barrier 链

`VulkanTexturePool` 已在 M3 建立每帧槽 2 张源域 `RGBA16F` 纹理（`Source[slot, 0]`、`Source[slot, 1]`）与各自独立的布局追踪。M4 无需新增源域纹理，在 `VulkanRenderer.Render` 中维护当前有效源纹理索引 `currentSourceIndex`：

1. **Stage 1（YUV → RGB）**：写入 `Source[slot, 0]`，显式 Barrier 转为 `ShaderReadOnlyOptimal`，`currentSourceIndex = 0`。
2. **Stage 2（Deband，仅当 `deband.NeedsPass == true`，单 Pass）**：
   - `nextSourceIndex = 1 - currentSourceIndex`（即 `1`）；
   - `TransitionSourceForColorAttachment(cmd, frameSlot, nextSourceIndex)`；
   - 绑定 `_debandPipeline`、采样 `Source[slot, currentSourceIndex]`、推送 `DebandPushConstants`、绘制 1 次全屏三角形；
   - `TransitionSourceToShaderRead(cmd, frameSlot, nextSourceIndex)`；
   - `currentSourceIndex = nextSourceIndex`（即 `1`）。
3. **Stage 4（HDR ToneMap，仅当 `toneMap.NeedsPass == true`）**：
   - `nextSourceIndex = 1 - currentSourceIndex`（`deband.NeedsPass == false` 时为 `1`，`deband.NeedsPass == true` 时为 `0`）；
   - `TransitionSourceForColorAttachment(cmd, frameSlot, nextSourceIndex)`（当 `nextSourceIndex == 0` 且刚被 Stage 2 读取时，既有 `TransitionToColorAttachment` 会发出 `FragmentShader/ShaderRead -> ColorAttachmentOutput/ColorAttachmentWrite` 的 WAR 屏障，严格合规）；
   - 绑定 `_hdrToneMapPipeline`、采样 `Source[slot, currentSourceIndex]`、推送 `HdrToneMapPushConstants`、绘制全屏三角形；
   - `TransitionSourceToShaderRead(cmd, frameSlot, nextSourceIndex)`；
   - `currentSourceIndex = nextSourceIndex`。
4. **Stage 5（Bicubic Scaling）**：采样 `Source[slot, currentSourceIndex]`，写入 `Target[slot]`。
5. **Stage 6（Blue-Noise Dithering + Present）**：绑定 `set = 0`（`Target[slot]`）与 `set = 1`（`_blueNoiseTexture.DescriptorSet`），推送 `PresentPushConstants`，写入 Swapchain UNORM。

**4 种执行组合矩阵（严格按 `(deband.NeedsPass, toneMap.NeedsPass)` 判定）**：

| `(deband.NeedsPass, toneMap.NeedsPass)` | 典型触发条件 | GPU Pass 序列与源域 Ping-Pong 流向 |
| --- | --- | --- |
| `(false, false)` | SDR BT.709 sRGB → sRGB，`DebandEnabled = false` | `Stage1(->0) -> Stage5(0->T) -> Stage6(T+BN->SC)` |
| `(true,  false)` | SDR BT.709 sRGB → sRGB，`DebandEnabled = true` | `Stage1(->0) -> Stage2(0->1) -> Stage5(1->T) -> Stage6(T+BN->SC)` |
| `(false, true )` | HDR PQ/HLG 或跨色域/跨 OETF，`DebandEnabled = false`（注：PQ 即使关闭 BT.2390 滚降也因源/目标传输函数不同而 `toneMap.NeedsPass == true`） | `Stage1(->0) -> Stage4(0->1) -> Stage5(1->T) -> Stage6(T+BN->SC)` |
| `(true,  true )` | HDR PQ/HLG 或跨色域/跨 OETF，`DebandEnabled = true` | `Stage1(->0) -> Stage2(0->1) -> Stage4(1->0) -> Stage5(0->T) -> Stage6(T+BN->SC)` |

### 4.2 Stage 2 着色器：`Banned.Video.Vulkan/Shaders/deband.frag`

- 标准 GLSL 450，由 `Banned.Video.Vulkan.csproj` 的既有通配规则 `Shaders\*.frag` 自动经 `glslc --target-env=vulkan1.1 -O` 编译并嵌入为 `Banned.Video.Vulkan.Shaders.deband.frag.spv`。
- 输入：`layout(set = 0, binding = 0) uniform sampler2D uSource;`（复用 `_singleTextureDescriptorSetLayout`）。
- Push Constant 布局（严格 `<= 128` 字节，实测 **32 字节**，C# 构造时用 `sizeof(DebandPushConstants) == 32` 断言）：

```glsl
layout(push_constant) uniform DebandPushConstants
{
    vec2  srcSize;     // 源纹理宽度、高度（像素）
    vec2  invSrcSize;  // 1.0 / srcSize
    float threshold;   // 归一化保边阈值 [0.001, 0.25]
    float range;       // 基础采样半径（像素）[1, 64]
    int   iterations;  // 单 Pass 内的多半径采样轮数 [1, 4]
    uint  seed;        // 空间哈希种子（默认 0u，静态帧零蠕变）
} pc;
```

### 4.3 64×64 蓝噪声纹理资源管理：`VulkanBlueNoiseTexture`

新增 `Banned.Video.Vulkan/Services/VulkanBlueNoiseTexture.cs`（`internal sealed unsafe class : IDisposable`）：

- **格式选择**：`VK_FORMAT_R32_SFLOAT`（64×64×4 = 16 KB）。Vulkan 1.1 规范强制所有实现支持 `VK_FORMAT_R32_SFLOAT` 的 `TRANSFER_DST` 与 `SAMPLED_IMAGE`（配合 `VkFilter.Nearest` / `texelFetch`，不依赖线性滤波能力），无 16-bit 精度截断，也无需格式探测回退。
- **采样器**：`VkFilter.Nearest`、`VkSamplerMipmapMode.Nearest`、`VkSamplerAddressMode.Repeat`（全维度关闭各向异性与 LOD）。
- **一次性初始化上传、句柄所有权与失败清理路径**：
  - **两阶段初始化避免构造期句柄孤儿**：`VulkanRenderer` 构造仅创建不涉及队列提交的对象（或先在 `VulkanRenderEngine.CreatePresentationResources` 完成 `_renderer` 赋值登记后，再调用 `_renderer.UploadStaticResources()` 触发 `VulkanBlueNoiseTexture.Upload()`），确保无论上传在哪个环节抛出异常，`_renderer` 与 `VulkanBlueNoiseTexture` 均已登记在引擎所有权链上，不会出现构造抛错后引擎拿不到已创建句柄的问题。
  - **提交前登记临时与永久句柄**：`VulkanBlueNoiseTexture` 将永久句柄（`_image`、`_memory`、`_view`、`_sampler`、`_descriptorPool`）与临时上传句柄（`_uploadStagingBuffer`、`_uploadStagingMemory`、`_uploadCommandPool`、`_uploadFence`）全部保存为实例字段，**不以局部变量持有待提交资源**。
  - 从 `BlueNoiseLut.CenteredOffsets64x64` 写入 16 KB `HostVisible | HostCoherent` Staging Buffer，在 `GraphicsQueueFamily` 的临时 `Transient` CommandPool 录制 `Undefined -> TransferDstOptimal`、`vkCmdCopyBufferToImage`（64×64×1）、`TransferDstOptimal -> ShaderReadOnlyOptimal`（`TransferWrite -> FragmentShader / ShaderRead`），然后调用 `vkQueueSubmit`。
  - **按提交结果与 GPU 完成态严格分流清理**（遵循 Vulkan [`vkDestroyCommandPool`](https://docs.vulkan.org/refpages/latest/refpages/source/vkDestroyCommandPool.html#_valid_usage) 与 [Lost Device](https://docs.vulkan.org/spec/latest/chapters/devsandqueues.html#devsandqueues-lost-device) 规范）：
    1. **提交前失败或 `vkQueueSubmit` 返回确定未提交错误（非 `Success` 且非 `ErrorDeviceLost`，如 OOM）**：资源未在途，直接释放临时上传句柄；上抛后由 `AttachSurface` 统一 `ReleasePresentationResources()` 销毁永久子对象。
    2. **`vkQueueSubmit` 返回 `Success` 且 `vkWaitForFences(..., ulong.MaxValue)` 返回 `Success`**：GPU 执行完成，立即销毁 4 个临时上传句柄并清零。
    3. **`vkQueueSubmit` 返回 `VK_ERROR_DEVICE_LOST`（按规范资源仍可能在途），或 `vkWaitForFences` 返回非 `Success`**：
       - 立即调用 `_context.MarkDeviceUnusable()`，阻止后续 `AttachSurface` / `EnsureDevice()` 复用该异常/丢失的逻辑设备；
       - 调用 `deviceApi.vkDeviceWaitIdle()` 确认队列终结：
         - 若返回 `VkResult.Success` 或 `VkResult.ErrorDeviceLost`（依据 Vulkan Lost Device 规范，此时该逻辑设备上所有已提交操作均已终结，允许销毁子对象）：先安全销毁全部临时上传句柄，再上抛异常；`AttachSurface` 捕获后按顺序执行 `ReleasePresentationResources()`（先销毁所有子对象，含 `VulkanBlueNoiseTexture` 永久句柄、管线、Swapchain、FrameSync）→ 检测到 `_context.IsDeviceUnusable` 后调用 `_context.DestroyDevice()`（最后销毁逻辑设备）。
         - 若 `vkDeviceWaitIdle()` 返回其他错误、GPU 完成态仍无法确认：将仍在途的 `VulkanBlueNoiseTexture` 句柄转移登记到 `_context` 的待确认子对象托管队列（`RetainedPendingResources`），**在状态未确认期间既不销毁这些在途句柄，也不销毁该 `VkDevice`，且禁止复用该设备**；在后续释放或引擎 `Dispose()` 时再次调用 `vkDeviceWaitIdle()`，待确认返回 `Success` 或 `ErrorDeviceLost` 后，按“先释放全部登记子对象、最后销毁逻辑设备”的严格顺序完成清理。
- **描述符集**：拥有容量为 1 的独立 `VkDescriptorPool` 与 1 个 `VkDescriptorSet`（复用 `VulkanRenderer` 传入的 `_singleTextureDescriptorSetLayout`，`binding = 0`），常驻 `ShaderReadOnlyOptimal`，渲染热路径零更新、零分配。`Dispose()` 内同样检查 `_context.HasDevice` 后按依赖逆序销毁。

### 4.4 Stage 6 着色器升级：`Banned.Video.Vulkan/Shaders/present_video.frag`

- 描述符布局：
  - `layout(set = 0, binding = 0) uniform sampler2D uTexture;`（来自 `VulkanTexturePool.GetTargetDescriptor(slot)`，纹理池零改动）
  - `layout(set = 1, binding = 0) uniform sampler2D uBlueNoise;`（来自 `VulkanBlueNoiseTexture.DescriptorSet`）
- 管线布局：`_presentPipelineLayout` 绑定 2 个相同的 `_singleTextureDescriptorSetLayout`（Vulkan 1.1 强制保证 `maxBoundDescriptorSets >= 4`），附加 `PresentPushConstantSize = 16` 字节片段阶段 Push Constant：

```glsl
layout(push_constant) uniform PresentPushConstants
{
    float ditherScale;   // 量化步长：8-bit UNORM 为 1.0 / 255.0，10-bit UNORM 为 1.0 / 1023.0
    int   ditherEnabled; // 0 = 关闭，1 = 开启 64x64 蓝噪声有序抖动
    int   reserved0;
    int   reserved1;
} pc;
```

- 片元着色器核心逻辑（同尺寸 1:1 `texelFetch` + 逐通道显式 `0/1` 端点保真）：

```glsl
void main()
{
    ivec2 pixelCoord = ivec2(gl_FragCoord.xy);
    vec3 rgb = clamp(texelFetch(uTexture, pixelCoord, 0).rgb, vec3(0.0), vec3(1.0));
    if (pc.ditherEnabled != 0)
    {
        float offset = texelFetch(uBlueNoise, pixelCoord & 63, 0).r * pc.ditherScale;
        vec3 dithered = clamp(rgb + vec3(offset), vec3(0.0), vec3(1.0));
        // 显式保住精确 0.0 与 1.0 端点，不依赖实现相关的非整数 UNORM 舍入规则。
        bvec3 keepExact = bvec3(
            rgb.r <= 0.0 || rgb.r >= 1.0,
            rgb.g <= 0.0 || rgb.g >= 1.0,
            rgb.b <= 0.0 || rgb.b >= 1.0);
        rgb = mix(dithered, rgb, keepExact);
    }
    oColor = vec4(rgb, 1.0);
}
```

- **量化步长推导**：`VulkanRenderer` 依据 `_swapchain.Format` 计算 `ditherScale`（`B8G8R8A8Unorm` / `R8G8B8A8Unorm` 等 8-bit 格式为 `1f / 255f`；若未来接入 `A2B10G10R10UnormPack32` / `A2R10G10B10UnormPack32` 则为 `1f / 1023f`）。
- **零堆分配录制**：`BindPresentDescriptors` 使用 `stackalloc VkDescriptorSet[2]` 一次性绑定 `set = 0` 与 `set = 1`，`vkCmdPushConstants` 传入栈上 16 字节 `PresentPushConstants`。

---

## 5. `SyntheticTestBench` 与 Sandbox 验收扩展

### 5.1 合成测试帧：`GenerateDarkGradientChart`（`Banned.Video.Core/Utils/SyntheticTestBench.cs`）

新增 1280×720（支持任意合法偶数尺寸，最小宽高满足分区与字形布局要求）三分区暗场画质验收帧生成器，支持全部 4 种像素格式（`Yuv420P` / `Nv12` / `Yuv420P10Le` / `P010`）以及 SDR（`Srgb`/`Bt1886`）与 HDR（`Pq`）传输函数：

- **默认 SDR 推荐配置**：`Yuv420P10Le` + `Bt709` + `Srgb` + `Limited`。
- **HDR PQ 协同验证配置**：当传入 `TransferFunction.Pq`（配合 `Bt2020` + `HdrMetadata(10000f, 0f, 10000f, 400f)`）时，三分区直接在 PQ 非线性编码域生成对应的暗场渐变、2-LSB 粗量化浅阶跃与细线文字（位于 BT.2390 膝点之下的低亮度区间），使 Stage 2（Deband）与 Stage 4（PQ EOTF + BT.2390 + 色域 + sRGB OETF）同时对同一测试图产生清晰可测的可见效果，杜绝仅测宽条带中心时漏检 Deband 被跳过的风险。

| 分区 | 高度占比（720 px 示例） | 图案内容与数值定义 | 验收用途 |
| --- | --- | --- | --- |
| **顶区（Smooth Dark Gradient）** | `0% .. 40%`（`y ∈ [0, 288)`） | 水平连续中性灰暗场渐变，非线性 $R'=G'=B'$ 从左到右线性递增：$v(x) = \dfrac{32}{255} \cdot \dfrac{x}{W - 1} \in [0,\; 0.1255]$（PQ 模式下映射至 PQ 暗场区间 `[0, 0.25]`）。在 10-bit 下跨越超过 110 个不重复 Y 码值。 | 验收 **Stage 6 蓝噪声抖动**：关闭抖动时出现明显 8-bit 垂直量化色带；开启抖动后色带消除、局部均值相对缩放后 10-bit 参考值误差大幅下降且最左侧 `x = 0` 保持精确纯黑 `0`。 |
| **中区（Banded Dark Gradient）** | `40% .. 75%`（`y ∈ [288, 540)`） | 故意粗量化的对称暗场阶梯（模拟动漫暗场压制色带）：共 64 个等宽竖条（1280 px 下每条宽 20 px），左半 32 阶以 `2/255` 步进递增（`0, 2, 4, ..., 62` / 255），右半 32 阶对称递减（`62, 60, ..., 2, 0` / 255），相邻阶跃高度 $2/255 \approx 0.00784$（远小于默认 $T = 0.016$）。 | 验收 **Stage 2 Deband**（含 SDR 与 HDR PQ 两条路径）：仅靠抖动无法抹除源帧自带的 2-LSB 平坦阶梯；开启 Deband 后，阶梯边界跃变显著下降且轮廓贴近理想无色带三角斜坡。 |
| **底区（Fine-Line Text & Line-Art）** | `75% .. 100%`（`y ∈ [540, 720)`） | 暗灰底色（`12/255 ≈ 0.047`）上绘制三组洁净室 5×7 点阵细线图案：<br>1. 高对比 1 px 笔画文字（亮灰 `220/255`，$\Delta C = 0.816 \gg 2T$）：`"BANNED.VIDEO 10-BIT DEBAND + BLUE-NOISE DITHER 0123456789"` 与 1 px 水平/垂直/斜线细网格；<br>2. 中等对比 1 px 笔画文字（`48/255`，$\Delta C = 0.141 \gg 2T$，模拟暗景动漫细线条）；<br>3. 2 px 笔画文字（`220/255`）。 | 验收 **细线文字不糊**：Deband 开启前后，高对比与中等对比 1 px 文字以拉普拉斯锐度保留率与笔画峰值容差验收，保持清晰不退化。 |

同时暴露只读几何/真值查询常量与方法（`DarkGradientMaxValue`、`DarkBandedStepCount`、`DarkBandedStepHeight`、`DarkTextBackgroundValue`、`DarkTextHighContrastValue`、`DarkTextMidContrastValue`、分区边界计算方法与理想梯度函数），供 NUnit 与 `SelfTestRunner` 共享精确真值。内置 5×7 ASCII 位图字模表采用自研最小像素点阵（仅涵盖所需大写字母、数字与标点，约 320 字节静态只读表），零外部字体依赖、100% NativeAOT 兼容。

### 5.2 Avalonia Sandbox 界面与诊断扩展

在 `Banned.Video.Sandbox/Presentation/Views/MainWindow.axaml(.cs)` 中增量扩展：

- `PatternComboBox` 新增：`暗场渐变与细线文字 (1280×720)`（切换时自动切至推荐的 `Yuv420P10Le` + `Bt709` + `Limited`，用户仍可手动改回 8-bit 格式或切换参数对比观察）。
- 新增紧凑的 M4 调优控件行（放在现有 `WrapPanel` 下方，保持单行紧凑高度以兼容既有 `LetterboxWindowWidth/Height` 几何约束）：
  - `Deband` 复选框（对应 `DebandEnabled`，默认未勾选）；
  - `Threshold` 滑块 + 数值显示（`0.002 .. 0.080`，步进 `0.002`，默认 `0.016`）；
  - `Range` 滑块 + 数值显示（`4 .. 48 px`，步进 `2`，默认 `16 px`）；
  - `Iter` 下拉框（`1` / `2` / `3` / `4`，默认 `1`）；
  - `Blue-Noise Dither` 复选框（对应 `DitherEnabled`，默认勾选）。
- `DiagnosticsText` 追加实时 M4 状态摘要：
  - 例：`deband: on (iter=2, thr=0.016, range=16px) | dither: blue-noise 64x64` 或 `deband: off | dither: off`。

### 5.3 `SelfTestRunner` 端到端自动化验收扩展

保留全部既有 M2（24 项）与 M3（48 项）回归检查（既有检查在默认 `DitherEnabled = true, DebandEnabled = false` 下运行，验证蓝噪声抖动与显式 `0/1` 端点保真不破坏 SMPTE、回退一致性、Letterbox 黑边纯黑与 PQ/HLG 精度），新增 M4 专项自检步骤：

1. **10-bit 暗场渐变蓝噪声抖动对照（`Dither_DarkGradient_OffVsOn`）**：
   - 加载 10-bit `Yuv420P10Le` 暗场渐变图，`DebandEnabled = false`，分别截取 `DitherEnabled = false` 与 `DitherEnabled = true`。
   - **按实际内容矩形与缩放后 10-bit 输入计算参考值**：先通过 `ColorPipelineMath.ComputeLetterboxRect` 定位截图内的活动视频内容矩形，取顶区内部高度（对齐 64 px 蓝噪声周期的整数倍，例如 `128 px` 或 `192 px`，避开上下边界 4 px）；对每一屏幕列反算源归一化坐标 `u` 与对应的 10-bit Limited 编码→解码+缩放后连续理论亮度 $r_{\text{ref}}(x) \in [0, 32]$。
   - 断言关闭抖动时：列内垂直标准差接近 `0`（呈现硬阶梯），且相对 $r_{\text{ref}}(x)$ 存在明显 8-bit 量化 RMSE（约 `0.25–0.32 LSB`）。
   - 断言开启抖动后：① 分数电平列出现非零垂直空间方差（证明空间抖动生效）；② 考虑到 64×64 蓝噪声单列有限采样方差（半码值单列均值天然分布于约 `0.39–0.625 LSB`，64 行周期重复不消除单列偏差），同时评估**单列垂直均值 RMSE**（断言 `colRmseOn < colRmseOff * 0.65`）与 **`8 × 64` 二维局部块均值 RMSE**（断言 `patchRmseOn < 0.08 LSB` 且显著低于关闭抖动时的 `patchRmseOff`）；③ 最左侧精确 `0.0` 列（`x = 0`）仍为精确纯黑 `0`（`maxChannel == 0`），无黑电平抬升；④ 中性灰三通道互差为 `0`（无彩色噪点）。
2. **粗量化暗场色带 Deband 消除对照（`Deband_BandedGradient_OffVsOn`）**：
   - 保持 `DitherEnabled = true`，在中区内容矩形内部（距左右边 $\ge R_{\max}$ 的区间，避开 `CLAMP_TO_EDGE` 边界偏移）对比 `DebandEnabled = false` 与 `DebandEnabled = true`（`Iterations = 2, Threshold = 0.016, Range = 16`）。
   - 断言关闭 Deband 时阶梯边界的列间最大跃变接近 `2.0 / 255`；开启 Deband 后：① 阶梯边界最大跃变显著下降；② 垂直平均后的水平轮廓相对理想无色带三角斜坡的 RMSE 显著低于关闭 Deband 时。
3. **Deband 强度实时响应（`Deband_ThresholdResponse`）**：
   - 对比极低阈值 `Threshold = 0.004`（低于 2-LSB 阶跃 `0.00784`）与默认阈值 `Threshold = 0.016`，验证两者在中区产生显著可测差异且 `0.016` 的色带平滑效果严格优于 `0.004`。
4. **细线文字保真（`Deband_FineTextPreservation`）**：
   - 在底区高对比 1 px 文字 ROI（$\Delta C = 0.816 \gg 2T$）与中等对比 1 px 文字 ROI（$\Delta C = 0.141 \gg 2T$），对比 `DebandEnabled = false` 与 `DebandEnabled = true`（`Iterations = 2, Threshold = 0.016, Range = 16`）：
   - 断言两处文字的拉普拉斯锐度保留率 `>= 0.95`、笔画峰值亮度衰减 `<= 2/255`，证明高对比与中对比 1 px 细线文字无可见模糊。
5. **静态帧零蠕变噪点（`M4_StaticFrame_ZeroTemporalCrawl`）**：
   - 在 `DebandEnabled = true` 且 `DitherEnabled = true` 状态下保持静态暗场渐变图，记录 `PresentedFrameCount` 并等待推进至少 20 帧后截取第二帧。
   - 断言两帧在视频区域内逐像素最大差异为 **`0`**（`maxDiff == 0`），证明零时间蠕变与零闪烁。
6. **全管线共存与 4 种 `(deband.NeedsPass, toneMap.NeedsPass)` 组合验证**：
   - **`M4_HdrPq_DebandBanded_OffVsOn`（抓出 HDR 路径中 Deband 被跳过）**：加载 **PQ 暗场渐变与阶梯图**（`TransferFunction.Pq`, `ColorPrimaries.Bt2020`, `ToneMappingEnabled = true` → `toneMap.NeedsPass == true`），分别截取 `DebandEnabled = false`（`(false, true)`）与 `DebandEnabled = true`（`(true, true)`，驱动 `Stage 1 -> Stage 2(0->1) -> Stage 4(1->0) -> Stage 5(0->T) -> Stage 6`），断言中区浅阶跃边界跃变在开启 Deband 后显著下降（直接实证 Stage 2 在 HDR 全管线中确实执行且结果正确传入 Stage 4）。
   - **`M4_FullPipeline_PqStepAccuracy`**：在 PQ 14 阶图上同时开启 Deband + HDR ToneMap + Dither（`(true, true)`），验证 PQ 14 阶灰阶误差仍在 `HdrGrayTolerance = 3` 内且无异常色偏。
   - 结合 `Dither_DarkGradient_OffVsOn`（`(false, false)`）与 `Deband_BandedGradient_OffVsOn`（`(true, false)`），全部 4 种 `(deband.NeedsPass, toneMap.NeedsPass)` 组合均获得真窗口实测覆盖。
7. **稳态零堆分配与 Validation Layer**：
   - 在全管线开启状态（`(deband.NeedsPass = true, toneMap.NeedsPass = true)` + `DitherEnabled = true`）连续统计 80 帧稳态渲染，断言 `0 B/frame`；
   - Debug 模式下 Vulkan Validation Layer 全程保持 `0 Error / 0 Warning`。

---

## 6. 单元测试与验收标准

### 6.1 NUnit 单元测试（`Banned.Video.Tests`）

1. **`BlueNoiseLutTests`**：
   - **双射性与偏移表分布**：`Ranks64x64` 长度精确为 `4096`，包含 `0..4095` 每个整数恰好一次；`CenteredOffsets64x64` 均值绝对值 `< 1e-6`，所有元素严格位于 `(-0.5f, +0.5f)`。
   - **偏移表与实际量化图案双重 2D DFT 频谱断言**：
     - 对 `CenteredOffsets64x64` 自身计算周期 64×64 二维 DFT 径向功率谱，断言低频圆盘（$0 < \sqrt{k_x^2 + k_y^2} \le 8$）平均功率严格小于高频环带（$16 \le \sqrt{k_x^2 + k_y^2} \le 32$）平均功率的 `10%`；
     - 对多个典型分数码值（如 `(10 + f) / 255f`，$f \in \{0.125, 0.25, 0.5, 0.75\}$）调用 `ApplyOrderedDither` 并执行 8-bit 量化（`MathF.Round(c * 255f)`），对生成的 **实际 64×64 量化二值/双电平图案** 去掉直流分量后计算周期 2D DFT 径向功率谱，断言低频圆盘平均功率严格小于高频环带平均功率的 `15%`（实证实际量化输出具备真蓝噪声频谱，而非仅偏移表本身）。
   - **整块有界均值误差与单列有限采样方差边界**：对上述分数码值，验证整张 64×64 量化输出的均值与 `10 + f` 误差 `< 1e-3`（覆盖理论有界上界 `1/8192 ≈ 1.22e-4 LSB` 与浮点舍入），并验证 64 列各自均值的极差/分布处于合理的有限采样区间内（确认不存在退化全 0 或全 1 列）。
   - **确定性与环面平铺**：重复调用 `GenerateVoidAndCluster64x64` 输出逐字节相同；`GetDitherOffset(x, y)` 对负数与大坐标按 64 周期正确环绕。
   - **逐通道 `0.0` / `1.0` 端点显式保真**：对 `ApplyOrderedDither` 传入 `(0, 0, 0)`、`(1, 1, 1)` 以及混合端点色 `(0, 0.502f, 1)`，验证全 4096 个位置下 `0.0` 通道输出精确 `0.0f`、`1.0` 通道输出精确 `1.0f`（不受任何抖动偏移影响），而中间值 `0.502f` 正常叠加蓝噪声偏移。
2. **`DebandTests`**：
   - **PCG-32 哈希确定性与均匀性**：固定输入输出精确期望值，区间均值与分布均匀性符合 `[0, 1)`。
   - **源像素坐标空间几何正确性**：`ComputeDebandSampleOffsets` 返回的像素空间偏移向量 $\vec{\delta}_{1,\text{px}}, \vec{\delta}_{2,\text{px}}$ 严格满足正交（$|\vec{\delta}_{1,\text{px}} \cdot \vec{\delta}_{2,\text{px}}| < 10^{-4}$）、等长（$||\vec{\delta}_{1,\text{px}}| - |\vec{\delta}_{2,\text{px}}|| < 10^{-4}$）且半径位于 $[1.0,\; \text{range} \cdot (i + 1)]$。
   - **单 Pass 多半径累积与中心基准语义**：验证 `iterations > 1` 时所有轮次均以原始 `srcCenter` 计算权重且全部通过轮次共同参与平均（相比单轮降低方差）；验证部分大半径轮次跨边拒收时，小半径通过轮次仍正常生效而不向边缘渗色。
   - **内部区域阶梯平滑与线性无偏 + 边缘 `CLAMP_TO_EDGE` 安全性**：对 2-LSB 粗量化暗场阶梯的内部区域（距边 $\ge R_{\max}$）执行 CPU 参考 Deband 后，相对理想线性斜坡的 RMSE 严格下降；对无色带纯线性梯度的内部区域执行 Deband 后保持无偏；对最外缘像素（`< R_max`）验证夹取采样结果全部有限、无 NaN/越界且严格落在源图像值域 `[min, max]` 内。
   - **细线与边缘保真边界（以实际采样 $m_i \ge 1$ 为准的精确保留 + 双线性临界与低对比线预期）**：
     - 直接调用 `EvaluateDebandIteration` 构造满足 $m \ge 1$ 的实际采样输入（含孤立高/中对比细线、定向细线、抗锯齿阶跃中点）：断言混合权重精确为 `0`（输出逐位等于 `srcCenter`，误差 `0`）；
     - 2D 双线性 CPU 参考测试高/中对比 1 px 细线（如 $\Delta C = 0.816$ 与 $\Delta C = 0.141$，各轮实际双线性采样均满足 $m_i \ge 1$）：断言输出逐位保留；同时针对贴近 $\Delta C = 2T$ 的临界阶跃（双线性采样可能压低差值）不要求绝对零混合，并验证对比度 `2/255`（$\approx 0.00784 < T = 0.016$）且四点落入背景的极弱 1 px 细线在默认阈值 `0.016` 下被平滑、调低阈值至 `0.003` 后恢复精确保留。
3. **`CoreContractTests` 与 `SyntheticTestBenchTests`**：
   - `VideoRenderOptions` 新增字段的默认值、全零 `default` 豁免、越界/`NaN`/无穷大拒绝、局部改动 `default` 仍严格校验。
   - `ComputeDebandParameters` 在开启、关闭与 `default` 下的解析行为。
   - `GenerateDarkGradientChart` 在全部 4 种像素格式、SDR 与 PQ 模式、紧凑/带填充 Stride 下的分区真值（顶区单调暗场渐变、中区 2-LSB 对称阶梯、底区细线文字笔画像素可检出且行尾填充字节未被改动）。
4. **SPIR-V 静态校验**：
   - 全部 6 个内置着色器（新增 `deband.frag.spv` 与更新后的 `present_video.frag.spv`）通过 `spirv-val --target-env vulkan1.1`。

### 6.2 M4 完成验收清单

实测环境：Windows 11（10.0.26300）x64，NVIDIA RTX 5070 Ti Laptop GPU，主显示器 1920×1080 @100%，自检以 `--selftest-screen=primary` 运行；Vulkan SDK 1.4.363.1（`glslc` / `spirv-val` / `spirv-dis`）。

- [x] Debug 与 Release 冷构建零 Error、零 Warning（含 Trim / NativeAOT 分析器零警告）：全解决方案 `dotnet build Banned.Video.slnx -c Debug|Release` 均 0 个警告 / 0 个错误。
- [x] 本地 NativeAOT 发布与启动验证：`dotnet publish Banned.Video.Sandbox -c Release -r win-x64 -p:PublishAot=true` 输出 `Generating native code` 并生成 19 MB 单文件 `Banned.Video.Sandbox.exe`；实际启动该产物运行 `--selftest`，**101/101 PASS**。
- [x] NUnit 全部测试通过：**564/564 PASS**（Debug 与 Release 各一次；原 409 + M4 新增 155）。新增覆盖 `BlueNoiseLutTests`（29）、`DebandTests`（39）、`CoreContractTests`（+29）、`SyntheticTestBenchTests`（+58）。关键实测：偏移表低/高频功率比 0.00022（阈值 0.10）；四个分数码值量化图案 0.036 / 0.021 / 0.018 / 0.022（阈值 0.15）；度量有效性对照中斜条纹 163–534（阈值 > 1.0）、随机置换白噪声 0.84–1.00（阈值 > 0.5）；整块均值误差 0；逐通道 `0` / `1` 端点逐位保真；整数码值抖动恒等。
- [x] `spirv-val --target-env vulkan1.1` 校验全部 6 个内置着色器通过：Debug 6/6、Release 6/6（`fullscreen.vert`、`yuv_to_rgb.frag`、`hdr_tonemap.frag`、`scale.frag`、`present_video.frag`、`deband.frag`）；`deband.frag.spv` 的 push constant 偏移 0/8/16/20/24/28（32 字节），`present_video.frag.spv` 为 0/4/8/12（16 字节），描述符集数量与绑定符合设计。
- [x] Avalonia 沙盒窗口实测暗场渐变与细线文字测试图（SDR 与 PQ），全部自动化自检项 PASS：**101/101**（Debug、Release、NativeAOT 三次运行结果一致）。含全部 72 条 M2/M3 回归、9 条 M4 设计行、5 条画质场景守卫行与 5 条纯逻辑自检行。关键实测：
  - **10-bit 抖动对照**：关闭抖动时列均值 RMSE 0.2851 LSB、`leadingBlackColumns=17`；开启后列均值 RMSE 0.0585（比值 0.205，阈值 0.65）、8×64 块均值 RMSE 0.0447 LSB（阈值 0.08，比值 0.198）、96.8% 的列出现垂直起伏（阈值 50%）；中性灰通道互差 0。
  - **2-LSB 色带 Deband**：行平均轮廓最大跃变 0.007843 → 0.000616（比值 0.079，阈值 0.5）；相对中心对齐理想斜坡的 RMSE 同步下降。
  - **阈值响应**：`Threshold = 0.004` 时基本不平滑、`0.016` 时显著平滑（由公式 `m = 2/255 / T` 推出：1.96 与 0.49）。
  - **细线文字保真**：高对比与中对比 1 px 笔画峰值衰减 ≤ 2 码、拉普拉斯锐度保留率 ≥ 0.95。
  - **静态帧零蠕变**：跨 ≥ 20 帧逐像素最大差异 `maxDiff == 0`。
  - **HDR 路径 Deband 实证**：PQ 暗场图 `(false, true)` 与 `(true, true)` 两种组合的阶梯跃变比 < 0.5，守卫行同时断言两个 `NeedsPass` 实际取值。
  - 4 种 `(deband.NeedsPass, toneMap.NeedsPass)` 组合均被真窗口步骤覆盖。
- [x] Debug 构建下 Vulkan Validation Layer 零 Error / 零 Warning（`ValidationLayer`、`HdrValidationLayer`、`M4_FullPipeline_ValidationLayer` 三行均为 0 Error / 0 Warning）。
- [x] 全管线开启状态下稳态渲染热路径 `0 B/frame`（`M4_FullPipeline_SteadyStateZeroAlloc`：`steadyFrames=80`、`maxAlloc=0 B`、`lastAlloc=0 B`）。
- [x] 同步更新 `PLAN.md` §2.1（`VideoRenderOptions` 新增 5 字段、`DebandParameters`、`DebandIterationEvaluation`、`BlueNoiseLut`、`ColorPipelineMath` 的 Deband 职责、`SyntheticTestBench` 暗场图）与 §2.2（`VulkanBlueNoiseTexture`、`VulkanContext` 设备状态与挂起资源、`VulkanTexturePool` 的 Ping-Pong 语义、内置着色器）。
- [x] 本文件归档至 `Docs/Archive/M4-DebandAndDithering.md`，`PLAN.md` 中 M4 标记为 `[x]`，`README.md` 与 `Docs/README.zh-CN.md` 同步更新。

### 6.3 验收中确认的实现事实与保留项

- **抖动关闭判据与跨驱动 UNORM 舍入边界**：顶区内容宽 1152 px 跨越 32 LSB（每 36 px 递增 1 LSB），本机就近舍入下 `[0, 0.5)` LSB 落为 0（实测 `leadingBlackColumns = 17`，开启居中抖动后 8×64 块均值 RMSE 为 0.0447 LSB 无系统偏置）；但恰好落在 `k + 0.5` 半整数舍入边界上的个别列会因 Catmull-Rom 垂直权重求和的 `±1 ULP` 浮点差异在列内分落相邻两码（二值列标准差至多 0.5）。因此 `M4DitherOffMaxColumnStd` 取 0.5001（单/双码量化列的理论上限），判别力由 `colRmse ∈ [0.15, 0.45]`、开/关比值与开启侧方差占比承担；不放宽开启侧的任何比值断言。此外，居中偏移 `[-0.5, +0.5)` 基于 Vulkan 规范推荐的就近舍入无偏；若某些驱动对非整数采用向下截断实现，非 `0/1` 内部值均值理论上会产生约 `-0.5 LSB` 暗部偏移（`0`/`1` 端点不受影响），已登记为跨厂商保留项。
- **屏幕取证的前提**：自检窗口在 1920×1080 主屏、100% 缩放下客户区约 1380×890，顶部面板占去约 240 逻辑像素后视频区为 1380×648，暗场图内容按 Letterbox 收窄到 1152×648（`scaleX = 0.9`）。M4 各 ROI 与阈值均按该几何推导并在 CPU 预演中交叉验证过（缩放 0.47–1.5 区间内各度量均有充足余量）。
- **Deband 单 Pass 与 Ping-Pong**：四种 `(deband, toneMap)` 组合的源域索引流向与 `Docs` §4.1 矩阵一致；`(true, true)` 时色调映射回写索引 0，由既有 `ShaderRead → ColorAttachmentWrite` WAR 屏障保证顺序。
- 未测项见 `PLAN.md` §5 的 M4 条目（跨平台、真实设备丢失、多厂商 UNORM 转换差异、GPU 与 CPU 逐像素一致性）。

---

## 7. 明确不纳入 M4 的范围

以下扩展项暂不塞入 M4，避免范围蔓延：

- **动态时域抖动 / 时域 Deband 种子**：M4 明确以空间确定性消除静态帧与动漫静止帧的蠕变噪点；未来若为高帧率实拍片源提供可选时域模式，再按提交帧世代（而非重绘计数）演进。
- **Deband 额外人造颗粒注入（`grain`）**：M4 聚焦对称 4 点去色带与蓝噪声有序抖动，不额外叠加人造胶片颗粒。
- **10-bit Swapchain 输出**：当前 `VulkanSwapchain` 固定选择 8-bit UNORM，Stage 6 仅在量化步长接口上预留 10-bit 映射，不改动 Swapchain 格式协商策略。
