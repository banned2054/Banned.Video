using System.Numerics;

namespace Banned.Video.Core.Models;

/// <summary>
///     <para>CPU 侧输入视频帧的像素内存布局格式。</para>
///     <para>Pixel memory layout format of a CPU-side input video frame.</para>
/// </summary>
public enum PixelFormat
{
    /// <summary>
    ///     <para>3 平面 8-bit 4:2:0 布局（Y、U、V 独立平面，每采样 1 字节）。</para>
    ///     <para>Three-plane 8-bit 4:2:0 layout (separate Y, U, and V planes at 1 byte per sample).</para>
    /// </summary>
    Yuv420P = 0,

    /// <summary>
    ///     <para>2 平面 8-bit 4:2:0 半平面布局（Y 平面与 UV 交错平面，每采样 1 字节）。</para>
    ///     <para>Two-plane 8-bit 4:2:0 semi-planar layout (Y plane and interleaved UV plane at 1 byte per sample).</para>
    /// </summary>
    Nv12 = 1,

    /// <summary>
    ///     <para>3 平面 10-bit 小端 4:2:0 布局（有效数据位于 16-bit 容器低 10 位，范围 <c>0..1023</c>）。</para>
    ///     <para>Three-plane 10-bit little-endian 4:2:0 layout (active data in the low 10 bits of a 16-bit container, range <c>0..1023</c>).</para>
    /// </summary>
    Yuv420P10Le = 2,

    /// <summary>
    ///     <para>2 平面 10-bit 小端 4:2:0 半平面布局（有效数据位于 16-bit 容器高 10 位，UV 交错存储）。</para>
    ///     <para>Two-plane 10-bit little-endian 4:2:0 semi-planar layout (active data in the high 10 bits of a 16-bit container with interleaved UV).</para>
    /// </summary>
    P010 = 3,
}

/// <summary>
///     <para>Y'CbCr 与 R'G'B' 之间转换所采用的 ITU-R 色彩矩阵标准。</para>
///     <para>ITU-R color matrix standard used for Y'CbCr to R'G'B' conversion.</para>
/// </summary>
public enum ColorMatrix
{
    /// <summary>
    ///     <para>ITU-R BT.601 标准色彩矩阵。</para>
    ///     <para>ITU-R BT.601 standard color matrix.</para>
    /// </summary>
    Bt601 = 0,

    /// <summary>
    ///     <para>ITU-R BT.709 高清标准色彩矩阵。</para>
    ///     <para>ITU-R BT.709 high-definition standard color matrix.</para>
    /// </summary>
    Bt709 = 1,

    /// <summary>
    ///     <para>ITU-R BT.2020 超高清广色域色彩矩阵。</para>
    ///     <para>ITU-R BT.2020 ultra-high-definition wide-gamut color matrix.</para>
    /// </summary>
    Bt2020 = 2,
}

/// <summary>
///     <para>视频信号所对应的三原色色域标准。</para>
///     <para>Color primaries standard associated with a video signal.</para>
/// </summary>
public enum ColorPrimaries
{
    /// <summary>
    ///     <para>ITU-R BT.601 标清色域。</para>
    ///     <para>ITU-R BT.601 standard-definition primaries.</para>
    /// </summary>
    Bt601 = 0,

    /// <summary>
    ///     <para>ITU-R BT.709 高清色域。</para>
    ///     <para>ITU-R BT.709 high-definition primaries.</para>
    /// </summary>
    Bt709 = 1,

    /// <summary>
    ///     <para>ITU-R BT.2020 超高清广色域。</para>
    ///     <para>ITU-R BT.2020 ultra-high-definition wide primaries.</para>
    /// </summary>
    Bt2020 = 2,
}

/// <summary>
///     <para>视频信号的光电传输特性（EOTF/OETF）标准。</para>
///     <para>Electro-optical transfer function standard of a video signal.</para>
/// </summary>
public enum TransferFunction
{
    /// <summary>
    ///     <para>标准 sRGB 传输函数。</para>
    ///     <para>Standard sRGB transfer function.</para>
    /// </summary>
    Srgb = 0,

    /// <summary>
    ///     <para>ITU-R BT.1886 参考显示器传输函数。</para>
    ///     <para>ITU-R BT.1886 reference display transfer function.</para>
    /// </summary>
    Bt1886 = 1,

    /// <summary>
    ///     <para>SMPTE ST.2084 感知量化（PQ）HDR 传输函数。</para>
    ///     <para>SMPTE ST.2084 Perceptual Quantizer (PQ) HDR transfer function.</para>
    /// </summary>
    Pq = 2,

    /// <summary>
    ///     <para>ITU-R BT.2100 混合对数伽马（HLG）HDR 传输函数。</para>
    ///     <para>ITU-R BT.2100 Hybrid Log-Gamma (HLG) HDR transfer function.</para>
    /// </summary>
    Hlg = 3,
}

/// <summary>
///     <para>视频分量的量化数值范围约定。</para>
///     <para>Quantized sample value range convention for video components.</para>
/// </summary>
public enum ColorRange
{
    /// <summary>
    ///     <para>受限（TV/Studio）范围（8-bit 亮度 <c>16..235</c>，10-bit 亮度 <c>64..940</c>）。</para>
    ///     <para>Limited (TV/Studio) range (8-bit luma <c>16..235</c>, 10-bit luma <c>64..940</c>).</para>
    /// </summary>
    Limited = 0,

    /// <summary>
    ///     <para>全（PC/Full）范围（8-bit <c>0..255</c>，10-bit <c>0..1023</c>）。</para>
    ///     <para>Full (PC) range (8-bit <c>0..255</c>, 10-bit <c>0..1023</c>).</para>
    /// </summary>
    Full = 1,
}

/// <summary>
///     <para>图像分辨率缩放采用的插值核滤镜类型。</para>
///     <para>Interpolation kernel filter used for image resolution scaling.</para>
/// </summary>
public enum ScalingFilter
{
    /// <summary>
    ///     <para>双线性插值缩放。</para>
    ///     <para>Bilinear interpolation scaling.</para>
    /// </summary>
    Bilinear = 0,

    /// <summary>
    ///     <para>Catmull-Rom 立方卷积（Bicubic）缩放。</para>
    ///     <para>Catmull-Rom cubic convolution (bicubic) scaling.</para>
    /// </summary>
    CatmullRom = 1,
}

/// <summary>
///     <para>随视频帧传递的 HDR 静态元数据（母版显示亮度与内容亮度级别），各字段单位均为 nits。</para>
///     <para>HDR static metadata carried with a video frame (mastering display and content light levels); every field is expressed in nits.</para>
/// </summary>
/// <param name="MasteringDisplayMaxLuminance">
///     <para>母版显示器最大亮度（nits），<c>0</c> 表示未提供。</para>
///     <para>Mastering display maximum luminance in nits; <c>0</c> when absent.</para>
/// </param>
/// <param name="MasteringDisplayMinLuminance">
///     <para>母版显示器最小亮度（nits），<c>0</c> 表示未提供。</para>
///     <para>Mastering display minimum luminance in nits; <c>0</c> when absent.</para>
/// </param>
/// <param name="MaxContentLightLevel">
///     <para>最大内容亮度级别 MaxCLL（nits），<c>0</c> 表示未提供。</para>
///     <para>Maximum Content Light Level (MaxCLL) in nits; <c>0</c> when absent.</para>
/// </param>
/// <param name="MaxFrameAverageLightLevel">
///     <para>最大帧平均亮度级别 MaxFALL（nits），<c>0</c> 表示未提供。</para>
///     <para>Maximum Frame-Average Light Level (MaxFALL) in nits; <c>0</c> when absent.</para>
/// </param>
public readonly record struct HdrMetadata(
    float MasteringDisplayMaxLuminance,
    float MasteringDisplayMinLuminance,
    float MaxContentLightLevel,
    float MaxFrameAverageLightLevel)
{
    /// <summary>
    ///     <para>获取未提供任何 HDR 元数据的默认实例（四个字段均为 <c>0</c>）。</para>
    ///     <para>Gets the default instance carrying no HDR metadata (all four fields are <c>0</c>).</para>
    /// </summary>
    public static HdrMetadata None => default;

    /// <summary>
    ///     <para>校验四个亮度字段均为有限非负值，且已提供母版最大亮度时最小亮度严格小于最大亮度。</para>
    ///     <para>Validates that the four luminance fields are finite and non-negative, and that the mastering minimum is strictly below the maximum when the maximum is provided.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>任一字段为 <see cref="float.NaN" />、无穷大或负值，或 <see cref="MasteringDisplayMaxLuminance" /> 大于 <c>0</c> 时 <see cref="MasteringDisplayMinLuminance" /> 不小于它。</para>
    ///     <para>Any field is <see cref="float.NaN" />, infinite, or negative, or <see cref="MasteringDisplayMinLuminance" /> is not below <see cref="MasteringDisplayMaxLuminance" /> when the latter is greater than <c>0</c>.</para>
    /// </exception>
    public void Validate()
    {
        ValidateField(nameof(MasteringDisplayMaxLuminance), MasteringDisplayMaxLuminance);
        ValidateField(nameof(MasteringDisplayMinLuminance), MasteringDisplayMinLuminance);
        ValidateField(nameof(MaxContentLightLevel), MaxContentLightLevel);
        ValidateField(nameof(MaxFrameAverageLightLevel), MaxFrameAverageLightLevel);

        if (MasteringDisplayMaxLuminance > 0f && MasteringDisplayMinLuminance >= MasteringDisplayMaxLuminance)
            throw new ArgumentOutOfRangeException(nameof(MasteringDisplayMinLuminance), MasteringDisplayMinLuminance, "MasteringDisplayMinLuminance must be less than MasteringDisplayMaxLuminance.");
    }

    // NaN 不满足 < 0，须先用 IsFinite 拦截，避免非法亮度流入后续峰值解析。
    private static void ValidateField(string paramName, float value)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(paramName, value, "HDR luminance metadata must be finite and non-negative.");
    }
}

/// <summary>
///     <para>预融合范围缩放系数后的 Y'CbCr 到 R'G'B' 仿射变换参数（3×3 行向量与 3 元偏移）。</para>
///     <para>Affine Y'CbCr-to-R'G'B' transform parameters with range scaling pre-folded (3x3 row vectors and 3-component offset).</para>
/// </summary>
/// <param name="Row0">
///     <para>输出 R' 分量对应的变换矩阵第 0 行。</para>
///     <para>Row 0 of the transform matrix producing the R' component.</para>
/// </param>
/// <param name="Row1">
///     <para>输出 G' 分量对应的变换矩阵第 1 行。</para>
///     <para>Row 1 of the transform matrix producing the G' component.</para>
/// </param>
/// <param name="Row2">
///     <para>输出 B' 分量对应的变换矩阵第 2 行。</para>
///     <para>Row 2 of the transform matrix producing the B' component.</para>
/// </param>
/// <param name="Offset">
///     <para>在乘以矩阵之前从归一化 Y'CbCr 中减去的电平偏移向量。</para>
///     <para>Level offset vector subtracted from normalized Y'CbCr before matrix multiplication.</para>
/// </param>
public readonly record struct YuvToRgbTransform(
    Vector3 Row0,
    Vector3 Row1,
    Vector3 Row2,
    Vector3 Offset)
{
    /// <summary>
    ///     <para>将归一化的 Y'CbCr 采样值变换为非线性的 R'G'B' 向量。</para>
    ///     <para>Transforms a normalized Y'CbCr sample into a non-linear R'G'B' vector.</para>
    /// </summary>
    /// <param name="yuvNormalized">
    ///     <para>各分量归一化到 <c>[0, 1]</c> 的 Y'CbCr 向量。</para>
    ///     <para>Y'CbCr vector with each component normalized to <c>[0, 1]</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>变换得到的未裁切 R'G'B' 向量。</para>
    ///     <para>The transformed unclamped R'G'B' vector.</para>
    /// </returns>
    public Vector3 Transform(Vector3 yuvNormalized)
    {
        Vector3 shifted = yuvNormalized - Offset;
        return new Vector3(Vector3.Dot(Row0, shifted),
                           Vector3.Dot(Row1, shifted),
                           Vector3.Dot(Row2, shifted));
    }
}

/// <summary>
///     <para>CPU 侧预计算的 HDR 转 SDR 色调映射阶段参数，供单元测试参考实现与 GPU Push Constant 共享同一组数值。</para>
///     <para>CPU-precomputed parameters of the HDR-to-SDR tone mapping stage, shared by the unit-test reference implementation and GPU push constants.</para>
/// </summary>
/// <param name="NeedsPass">
///     <para>是否需要执行色调映射阶段；源与目标的色域及传输函数完全一致时为 <see langword="false" />，可直接跳过。</para>
///     <para>Whether the tone mapping stage must run; <see langword="false" /> when source and target share the same primaries and transfer function, allowing the stage to be skipped.</para>
/// </param>
/// <param name="SourceTransfer">
///     <para>帧内容采用的传输函数。</para>
///     <para>Transfer function of the frame content.</para>
/// </param>
/// <param name="TargetTransfer">
///     <para>目标输出传输函数，仅允许 <see cref="TransferFunction.Srgb" /> 或 <see cref="TransferFunction.Bt1886" />。</para>
///     <para>Target output transfer function; only <see cref="TransferFunction.Srgb" /> or <see cref="TransferFunction.Bt1886" /> is permitted.</para>
/// </param>
/// <param name="SourcePeakNits">
///     <para>参与 BT.2390 滚降的内容峰值亮度（nits）。PQ / HLG 源取自帧内 <see cref="HdrMetadata" /> 或 <c>PeakNits</c> 回退并钳制到 <c>[100, 10000]</c>；SDR 源等于 <paramref name="TargetPeakNits" />，使参考白一一对应而不触发滚降。HLG 的 OOTF 不使用该值，其显示峰值见 <paramref name="HlgReferencePeakNits" />。</para>
///     <para>Content peak luminance in nits feeding the BT.2390 roll-off. For PQ / HLG sources it comes from the frame <see cref="HdrMetadata" /> or the <c>PeakNits</c> fallback clamped to <c>[100, 10000]</c>; for SDR sources it equals <paramref name="TargetPeakNits" />, mapping reference white one-to-one without roll-off. The HLG OOTF does not use this value; its display peak is <paramref name="HlgReferencePeakNits" />.</para>
/// </param>
/// <param name="TargetPeakNits">
///     <para>目标 SDR 显示峰值亮度（nits），线性亮度按其归一化。</para>
///     <para>Target SDR display peak luminance in nits; linear luminance is normalized by it.</para>
/// </param>
/// <param name="SourceMinNits">
///     <para>源黑电平（nits），当前恒为 <c>0</c>。</para>
///     <para>Source black level in nits; currently always <c>0</c>.</para>
/// </param>
/// <param name="TargetMinNits">
///     <para>目标黑电平（nits），当前恒为 <c>0</c>。</para>
///     <para>Target black level in nits; currently always <c>0</c>.</para>
/// </param>
/// <param name="HlgSystemGamma">
///     <para>HLG OOTF 系统伽马，只由 <paramref name="HlgReferencePeakNits" /> 按 ITU-R BT.2100 表 5 注 5f 的分段定义计算；非 HLG 源为 <c>1</c>。</para>
///     <para>HLG OOTF system gamma, derived only from <paramref name="HlgReferencePeakNits" /> by the piecewise definition of ITU-R BT.2100 Table 5 Note 5f; <c>1</c> for non-HLG sources.</para>
/// </param>
/// <param name="ToneMappingEnabled">
///     <para>是否启用 BT.2390 高光滚降；为 <see langword="false" /> 时直接按目标峰值归一化并裁切。</para>
///     <para>Whether the BT.2390 highlight roll-off is enabled; when <see langword="false" />, luminance is normalized by the target peak and clipped directly.</para>
/// </param>
/// <param name="GamutRow0">
///     <para>源色域线性 RGB 到 BT.709 线性 RGB 的 3×3 矩阵第 0 行。</para>
///     <para>Row 0 of the 3x3 matrix from source-primaries linear RGB to BT.709 linear RGB.</para>
/// </param>
/// <param name="GamutRow1">
///     <para>源色域线性 RGB 到 BT.709 线性 RGB 的 3×3 矩阵第 1 行。</para>
///     <para>Row 1 of the 3x3 matrix from source-primaries linear RGB to BT.709 linear RGB.</para>
/// </param>
/// <param name="GamutRow2">
///     <para>源色域线性 RGB 到 BT.709 线性 RGB 的 3×3 矩阵第 2 行。</para>
///     <para>Row 2 of the 3x3 matrix from source-primaries linear RGB to BT.709 linear RGB.</para>
/// </param>
/// <param name="HlgReferencePeakNits">
///     <para>HLG OOTF 的参考显示峰值亮度 L_W（nits），与内容峰值 <paramref name="SourcePeakNits" /> 相互独立：覆盖开关开启时取 <c>PeakNits</c>，否则取帧内大于 <c>0</c> 的母版最大亮度，均缺失时回退 <c>PeakNits</c>，最终钳制到 <c>[100, 10000]</c>；不读取 MaxCLL，仅 HLG 源使用。省略时为 <c>1000</c>。</para>
///     <para>HLG OOTF reference display peak luminance L_W in nits, independent of the content peak <paramref name="SourcePeakNits" />: <c>PeakNits</c> when the override switch is on, otherwise the positive mastering maximum luminance from the frame, falling back to <c>PeakNits</c>, clamped to <c>[100, 10000]</c>; MaxCLL is never read, and only HLG sources use it. Defaults to <c>1000</c> when omitted.</para>
/// </param>
public readonly record struct HdrToneMapParameters(
    bool             NeedsPass,
    TransferFunction SourceTransfer,
    TransferFunction TargetTransfer,
    float            SourcePeakNits,
    float            TargetPeakNits,
    float            SourceMinNits,
    float            TargetMinNits,
    float            HlgSystemGamma,
    bool             ToneMappingEnabled,
    Vector3          GamutRow0,
    Vector3          GamutRow1,
    Vector3          GamutRow2,
    float            HlgReferencePeakNits = 1000f);

/// <summary>
///     <para>CPU 侧解析后的 Deband 阶段参数，供单元测试参考实现与 GPU Push Constant 共享同一组数值。</para>
///     <para>CPU-resolved Deband stage parameters, shared by the unit-test reference implementation and GPU push constants.</para>
/// </summary>
/// <param name="NeedsPass">
///     <para>是否需要执行 Deband 阶段；<see cref="VideoRenderOptions.DebandEnabled" /> 关闭（含全零实例）时为 <see langword="false" />，阶段整段跳过。</para>
///     <para>Whether the Deband stage must run; <see langword="false" /> when <see cref="VideoRenderOptions.DebandEnabled" /> is off (including the all-zero instance), skipping the stage entirely.</para>
/// </param>
/// <param name="Iterations">
///     <para>单 Pass 内的多半径采样轮数，位于 <c>[1, 4]</c>；第 <c>i</c> 轮（0 基）的最大采样半径为 <paramref name="Range" /> * (i + 1) 源像素。阶段跳过时为回退默认值 <c>1</c>。</para>
///     <para>Number of multi-radius sampling iterations within the single pass, within <c>[1, 4]</c>; iteration <c>i</c> (0-based) samples up to <paramref name="Range" /> * (i + 1) source pixels. Holds the fallback default of <c>1</c> when the stage is skipped.</para>
/// </param>
/// <param name="Threshold">
///     <para>归一化信号域的保边阈值，位于 <c>[0.001, 0.25]</c>。阶段跳过时为回退默认值 <c>0.016f</c>。</para>
///     <para>Edge-preserving threshold in the normalized signal domain, within <c>[0.001, 0.25]</c>. Holds the fallback default of <c>0.016f</c> when the stage is skipped.</para>
/// </param>
/// <param name="Range">
///     <para>首轮基础采样最大半径（源像素单位），位于 <c>[1, 64]</c>。阶段跳过时为回退默认值 <c>16f</c>。</para>
///     <para>Maximum sampling radius of the first iteration in source pixels, within <c>[1, 64]</c>. Holds the fallback default of <c>16f</c> when the stage is skipped.</para>
/// </param>
public readonly record struct DebandParameters(
    bool  NeedsPass,
    int   Iterations,
    float Threshold,
    float Range);

/// <summary>
///     <para>单轮 Deband 对称 4 点采样相对原始中心像素的保边评估结果。</para>
///     <para>Edge-preserving evaluation of one Deband symmetric 4-tap sampling iteration against the original center pixel.</para>
/// </summary>
/// <param name="M">
///     <para>归一化差异度量：均值偏差与对称对中点偏差各除以阈值、最大单点偏差除以两倍阈值后，取三者逐通道最大值中的最大者；不小于 <c>0.5</c> 时开始拒收，不小于 <c>1</c> 时完全拒收。</para>
///     <para>Normalized difference metric: the mean deviation and the symmetric midpoint deviation are each divided by the threshold and the maximum single-sample deviation by twice the threshold; the result is the largest of their per-channel maxima. Rejection starts at <c>0.5</c> and is complete from <c>1</c>.</para>
/// </param>
/// <param name="Weight">
///     <para>本轮混合权重，等于 <c>1 - SmoothStep(0.5, 1, M)</c>：<paramref name="M" /> 不大于 <c>0.5</c> 时为 <c>1</c>，不小于 <c>1</c> 时为 <c>0</c>。</para>
///     <para>Blending weight of this iteration, equal to <c>1 - SmoothStep(0.5, 1, M)</c>: <c>1</c> when <paramref name="M" /> does not exceed <c>0.5</c> and <c>0</c> from <c>1</c>.</para>
/// </param>
/// <param name="Mean">
///     <para>本轮对称 4 点采样的算术平均。</para>
///     <para>Arithmetic mean of the four symmetric samples of this iteration.</para>
/// </param>
public readonly record struct DebandIterationEvaluation(
    float   M,
    float   Weight,
    Vector3 Mean);
