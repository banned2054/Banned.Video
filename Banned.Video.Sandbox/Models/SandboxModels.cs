using Avalonia.Layout;
using Banned.Video.Core.Models;

namespace Banned.Video.Sandbox.Models;

/// <summary>
///     <para>沙盒内置合成测试图类型。</para>
///     <para>Built-in synthetic test pattern kind used by the sandbox.</para>
/// </summary>
internal enum SandboxPattern
{
    /// <summary>
    ///     <para>1280×720 SMPTE 彩条与底区灰阶测试图。</para>
    ///     <para>1280x720 SMPTE color bars and bottom gray ramp test pattern.</para>
    /// </summary>
    Smpte = 0,

    /// <summary>
    ///     <para>320×180 斜线与同心圆网格缩放测试图。</para>
    ///     <para>320x180 diagonal line and concentric ring scaling test pattern.</para>
    /// </summary>
    DiagonalGrid = 1,

    /// <summary>
    ///     <para>1280×720 PQ 亮度阶梯测试图：顶区 14 阶 0–10000 nits 中性灰，底区 7 个 1000 nits 高饱和色块。</para>
    ///     <para>1280x720 PQ luminance step chart: a 14-step 0-10000 nit neutral gray ramp on top and seven saturated 1000-nit patches at the bottom.</para>
    /// </summary>
    PqStepChart = 2,

    /// <summary>
    ///     <para>1280×720 HLG 测试图：顶区 10 阶场景线性光灰阶，底区 7 个 0.75 幅度彩条。</para>
    ///     <para>1280x720 HLG test chart: a 10-step scene-linear gray ramp on top and seven 0.75-amplitude color bars at the bottom.</para>
    /// </summary>
    HlgTestChart = 3,

    /// <summary>
    ///     <para>1280×720 暗场渐变与细线文字测试图：顶区连续暗场渐变、中区 64 条对称粗量化阶梯、底区点阵文字与细网格。</para>
    ///     <para>1280x720 dark gradient and fine-line text chart: a continuous dark gradient on top, a symmetric 64-bar coarse staircase in the middle, and dot-matrix text plus a fine grid at the bottom.</para>
    /// </summary>
    DarkGradientChart = 4,
}

/// <summary>
///     <para>沙盒 HDR 调优控件的一组取值，随缩放滤镜一并写入渲染选项下发给后端。</para>
///     <para>A set of sandbox HDR tuning control values, written into the render options together with the scaling filter and applied to the backend.</para>
/// </summary>
/// <param name="PeakNits">
///     <para>PQ / HLG 源的参考峰值亮度（nits），允许范围 <c>[100, 10000]</c>。</para>
///     <para>Reference peak luminance in nits of PQ / HLG sources, allowed within <c>[100, 10000]</c>.</para>
/// </param>
/// <param name="TargetNits">
///     <para>目标 SDR 显示峰值亮度（nits），允许范围 <c>[50, 1000]</c>。</para>
///     <para>Target SDR display peak luminance in nits, allowed within <c>[50, 1000]</c>.</para>
/// </param>
/// <param name="TargetTransfer">
///     <para>目标输出传输函数，仅允许 <see cref="TransferFunction.Srgb" /> 或 <see cref="TransferFunction.Bt1886" />。</para>
///     <para>Target output transfer function; only <see cref="TransferFunction.Srgb" /> or <see cref="TransferFunction.Bt1886" /> is permitted.</para>
/// </param>
/// <param name="ToneMappingEnabled">
///     <para>是否启用 BT.2390 高光滚降；关闭时按目标峰值归一化并直接裁切。</para>
///     <para>Whether the BT.2390 highlight roll-off is enabled; when disabled, luminance is normalized by the target peak and clipped directly.</para>
/// </param>
/// <param name="OverridePeakNits">
///     <para>是否强制以 <paramref name="PeakNits" /> 作为有效源峰值并忽略帧内 HDR 元数据。</para>
///     <para>Whether <paramref name="PeakNits" /> is forced as the effective source peak, ignoring the HDR metadata carried by the frame.</para>
/// </param>
internal readonly record struct SandboxHdrOptions(
    float            PeakNits,
    float            TargetNits,
    TransferFunction TargetTransfer,
    bool             ToneMappingEnabled,
    bool             OverridePeakNits)
{
    /// <summary>
    ///     <para>获取与渲染选项默认值一致的 HDR 调优取值：Peak 1000 nits、Target 203 nits、sRGB 输出、BT.2390 开启、不覆盖帧内峰值。</para>
    ///     <para>Gets HDR tuning values matching the render option defaults: a 1000-nit peak, 203-nit target, sRGB output, BT.2390 enabled, and no content peak override.</para>
    /// </summary>
    public static SandboxHdrOptions Default => new(1000f, 203f, TransferFunction.Srgb, true, false);
}

/// <summary>
///     <para>沙盒 Deband 与蓝噪声抖动调优控件的一组取值，随缩放滤镜与 HDR 调优项一并写入渲染选项下发给后端。</para>
///     <para>A set of sandbox Deband and blue-noise dithering tuning control values, written into the render options together with the scaling filter and HDR tuning values and applied to the backend.</para>
/// </summary>
/// <param name="DebandEnabled">
///     <para>是否启用源分辨率单 Pass 多半径随机对称 4 点采样 Deband。</para>
///     <para>Whether the source-resolution single-pass multi-radius random symmetric 4-tap Deband is enabled.</para>
/// </param>
/// <param name="DebandIterations">
///     <para>单 Pass 内的多半径采样轮数，允许范围 <c>[1, 4]</c>；第 <c>i</c> 轮（0 基）最大采样半径为 <paramref name="DebandRange" /> * (i + 1)。</para>
///     <para>Number of multi-radius sampling iterations within the single pass, allowed within <c>[1, 4]</c>; iteration <c>i</c> (0-based) samples up to <paramref name="DebandRange" /> * (i + 1).</para>
/// </param>
/// <param name="DebandThreshold">
///     <para>归一化信号域保边阈值，允许范围 <c>[0.001, 0.25]</c>；差异低于该值的相邻像素视为色带并参与平滑。</para>
///     <para>Edge-preserving threshold in the normalized signal domain, allowed within <c>[0.001, 0.25]</c>; neighbors differing by less are treated as banding and take part in smoothing.</para>
/// </param>
/// <param name="DebandRange">
///     <para>首轮基础采样最大半径（源像素单位），允许范围 <c>[1, 64]</c>。</para>
///     <para>Base maximum sampling radius of the first iteration in source pixels, allowed within <c>[1, 64]</c>.</para>
/// </param>
/// <param name="DitherEnabled">
///     <para>是否在写入最终 UNORM 呈现目标前启用 64×64 蓝噪声有序抖动。</para>
///     <para>Whether the 64x64 blue-noise ordered dithering is enabled before writing the final UNORM presentation target.</para>
/// </param>
internal readonly record struct SandboxQualityOptions(
    bool  DebandEnabled,
    int   DebandIterations,
    float DebandThreshold,
    float DebandRange,
    bool  DitherEnabled)
{
    /// <summary>
    ///     <para>获取与渲染选项默认值一致的画质调优取值：Deband 关闭（1 轮、阈值 0.016、半径 16 px），蓝噪声抖动开启。</para>
    ///     <para>Gets quality tuning values matching the render option defaults: Deband off (1 iteration, a 0.016 threshold, a 16 px range) and blue-noise dithering enabled.</para>
    /// </summary>
    public static SandboxQualityOptions Default => new(false, 1, 0.016f, 16f, true);
}

/// <summary>
///     <para>Letterbox 宽度约束的几何判定结果（物理像素）：自然布局下视频控件的宽高，以及扣除上下黑边后按 16:9 应施加的控件宽度。</para>
///     <para>Geometry decision of the letterbox width constraint in physical pixels: the naturally laid-out video view size and the 16:9 view width to apply after reserving the top and bottom bars.</para>
/// </summary>
/// <param name="NaturalWidthPx">
///     <para>自然布局（无约束、拉伸填充）下视频控件的物理像素宽度。</para>
///     <para>Physical pixel width of the video view under the natural (unconstrained, stretch) layout.</para>
/// </param>
/// <param name="NaturalHeightPx">
///     <para>自然布局下视频控件的物理像素高度。</para>
///     <para>Physical pixel height of the video view under the natural layout.</para>
/// </param>
/// <param name="ConstrainedWidthPx">
///     <para>应施加的控件物理像素宽度；无需或无法约束时为 <c>0</c>。</para>
///     <para>Physical pixel width to apply to the view; <c>0</c> when no constraint is needed or possible.</para>
/// </param>
internal readonly record struct LetterboxConstraintPlan(int NaturalWidthPx, int NaturalHeightPx, int ConstrainedWidthPx)
{
    /// <summary>
    ///     <para>Letterbox 约束在视频控件上下各预留的物理像素黑边。</para>
    ///     <para>Physical pixel height reserved for each of the top and bottom letterbox bars.</para>
    /// </summary>
    public const int BarPx = 16;

    /// <summary>
    ///     <para>显式逻辑宽度相对目标值留出的余量：远小于任何设备像素对应的逻辑宽度，只用于抵消浮点乘法误差。</para>
    ///     <para>Slack kept between the explicit logical width and its target: far smaller than any device pixel in logical units, only absorbing floating-point multiplication error.</para>
    /// </summary>
    public const double WidthSlack = 1e-7;

    /// <summary>
    ///     <para>获取是否需要施加宽度约束：约束后的物理宽度为正。</para>
    ///     <para>Gets whether the width constraint must be applied: the constrained physical width is positive.</para>
    /// </summary>
    public bool ShouldConstrain => ConstrainedWidthPx > 0;

    /// <summary>
    ///     <para>把约束宽度换算为应赋给视频控件的逻辑宽度。</para>
    ///     <para>Converts the constrained width to the logical width to assign to the video view.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         布局会把逻辑宽度向上取整到设备像素：逻辑值与缩放的乘积若因浮点误差略高于整数，会被多取整一个物理像素。
    ///         扣除 <see cref="WidthSlack" /> 后乘积必然落在目标物理像素之内，取整结果恰好是约束意图的物理宽度。
    ///     </para>
    ///     <para>
    ///         Layout rounds the logical width up to whole device pixels: if the product of the logical value and the scaling exceeds an integer
    ///         by a floating-point hair, one extra physical pixel is taken. Subtracting <see cref="WidthSlack" /> keeps the product inside the
    ///         target physical pixel, so the rounded result is exactly the intended physical width.
    ///     </para>
    /// </remarks>
    /// <param name="scaling">
    ///     <para>窗口的渲染缩放（物理像素 / 逻辑单位），必须为正。</para>
    ///     <para>The window render scaling (physical pixels per logical unit); must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>应赋给 <see cref="Layoutable.Width" /> 的逻辑宽度。</para>
    ///     <para>The logical width to assign to <see cref="Layoutable.Width" />.</para>
    /// </returns>
    public double ToLogicalWidth(double scaling) => ConstrainedWidthPx / scaling - WidthSlack;
}
