using System.Globalization;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>参考计算使用的 YUV→RGB 矩阵系数标准。</para>
///     <para>YUV-to-RGB matrix coefficient standard used by the reference computation.</para>
/// </summary>
internal enum M8ReferenceMatrix
{
    /// <summary>
    ///     <para>ITU-R BT.601：Kr = 0.299，Kg = 0.587，Kb = 0.114。</para>
    ///     <para>ITU-R BT.601: Kr = 0.299, Kg = 0.587, Kb = 0.114.</para>
    /// </summary>
    Bt601,

    /// <summary>
    ///     <para>ITU-R BT.709：Kr = 0.2126，Kg = 0.7152，Kb = 0.0722。</para>
    ///     <para>ITU-R BT.709: Kr = 0.2126, Kg = 0.7152, Kb = 0.0722.</para>
    /// </summary>
    Bt709,

    /// <summary>
    ///     <para>ITU-R BT.2020 非恒定亮度：Kr = 0.2627，Kg = 0.6780，Kb = 0.0593。</para>
    ///     <para>ITU-R BT.2020 non-constant luminance: Kr = 0.2627, Kg = 0.6780, Kb = 0.0593.</para>
    /// </summary>
    Bt2020
}

/// <summary>
///     <para>参考计算使用的三原色色域。</para>
///     <para>Color primaries used by the reference computation.</para>
/// </summary>
internal enum M8ReferencePrimaries
{
    /// <summary>
    ///     <para>ITU-R BT.601 的 625 行三原色（与 ITU-R BT.470 System B、G 相同）。</para>
    ///     <para>The 625-line primaries of ITU-R BT.601, identical to ITU-R BT.470 System B and G.</para>
    /// </summary>
    Bt601,

    /// <summary>
    ///     <para>ITU-R BT.709 三原色（与 sRGB 相同）。</para>
    ///     <para>ITU-R BT.709 primaries, identical to sRGB.</para>
    /// </summary>
    Bt709,

    /// <summary>
    ///     <para>ITU-R BT.2020 三原色。</para>
    ///     <para>ITU-R BT.2020 primaries.</para>
    /// </summary>
    Bt2020
}

/// <summary>
///     <para>参考计算支持的源传输函数。</para>
///     <para>Source transfer functions the reference computation supports.</para>
/// </summary>
internal enum M8ReferenceTransfer
{
    /// <summary>
    ///     <para>ITU-R BT.1886，参考黑位 L_B = 0、参考白位 L_W = 1。</para>
    ///     <para>ITU-R BT.1886 with reference black L_B = 0 and reference white L_W = 1.</para>
    /// </summary>
    Bt1886,

    /// <summary>
    ///     <para>IEC 61966-2-1 sRGB。</para>
    ///     <para>IEC 61966-2-1 sRGB.</para>
    /// </summary>
    Srgb,

    /// <summary>
    ///     <para>SMPTE ST.2084 PQ。</para>
    ///     <para>SMPTE ST.2084 PQ.</para>
    /// </summary>
    Pq
}

/// <summary>
///     <para>参考计算使用的量化量程。</para>
///     <para>Quantization range used by the reference computation.</para>
/// </summary>
internal enum M8ReferenceRange
{
    /// <summary>
    ///     <para>有限量程（narrow / TV range）：8 位亮度 16–235、色度 16–240；10 位亮度 64–940、色度 64–960。</para>
    ///     <para>Limited (narrow / TV) range: 8-bit luma 16–235 and chroma 16–240; 10-bit luma 64–940 and chroma 64–960.</para>
    /// </summary>
    Limited,

    /// <summary>
    ///     <para>全量程（full / PC range）：码值满刻度。</para>
    ///     <para>Full (PC) range: the codes span the full scale.</para>
    /// </summary>
    Full
}

/// <summary>
///     <para>参考计算的色彩输入：矩阵、原色、传输、量程、位深，以及色调映射使用的源峰值与目标峰值（nit）。</para>
///     <para>Color input of the reference computation: matrix, primaries, transfer, range, bit depth, and the source and target peaks in nits used by tone mapping.</para>
/// </summary>
/// <param name="Matrix">
///     <para>YUV→RGB 矩阵系数标准。</para>
///     <para>YUV-to-RGB matrix coefficient standard.</para>
/// </param>
/// <param name="Primaries">
///     <para>源三原色色域。</para>
///     <para>Source color primaries.</para>
/// </param>
/// <param name="Transfer">
///     <para>源传输函数。</para>
///     <para>Source transfer function.</para>
/// </param>
/// <param name="Range">
///     <para>量化量程。</para>
///     <para>Quantization range.</para>
/// </param>
/// <param name="BitDepth">
///     <para>分量位深，只支持 8 或 10。</para>
///     <para>Component bit depth; only 8 or 10 are supported.</para>
/// </param>
/// <param name="SourcePeakNits">
///     <para>色调映射的源峰值 L_W（nit）；SDR 源等于目标峰值。</para>
///     <para>Source peak L_W of tone mapping in nits; equals the target peak for SDR sources.</para>
/// </param>
/// <param name="TargetPeakNits">
///     <para>色调映射的目标峰值 L_max 与目标显示参考白（nit）。</para>
///     <para>Target peak L_max of tone mapping and the reference white of the target display in nits.</para>
/// </param>
internal readonly record struct M8ReferenceColor(
    M8ReferenceMatrix Matrix, M8ReferencePrimaries Primaries, M8ReferenceTransfer Transfer, M8ReferenceRange Range,
    int BitDepth, double SourcePeakNits, double TargetPeakNits);

/// <summary>
///     <para>参考计算得出的显示值（未取整）。</para>
///     <para>Display value produced by the reference computation, before rounding.</para>
/// </summary>
/// <param name="HasReference">
///     <para>参考链路是否适用：超出 BT.709 色域时为 false，此时引擎用自研的去饱和算法，没有独立参考。</para>
///     <para>Whether the reference chain applies: false outside the BT.709 gamut, where the engine uses its own desaturation and no independent reference exists.</para>
/// </param>
/// <param name="InGamut">
///     <para>色调映射后的三通道是否都落在 [0, 1]。</para>
///     <para>Whether all three channels after tone mapping lie within [0, 1].</para>
/// </param>
/// <param name="R">
///     <para>红通道的 8 位目标值，范围 0 到 255；不在色域内时未钳制，仅供参考。</para>
///     <para>Red channel on the 8-bit target scale from 0 to 255; unclamped and informational when out of gamut.</para>
/// </param>
/// <param name="G">
///     <para>绿通道的 8 位目标值。</para>
///     <para>Green channel on the 8-bit target scale.</para>
/// </param>
/// <param name="B">
///     <para>蓝通道的 8 位目标值。</para>
///     <para>Blue channel on the 8-bit target scale.</para>
/// </param>
internal readonly record struct M8ReferenceValue(bool HasReference, bool InGamut, double R, double G, double B);

/// <summary>
///     <para>取整后的参考 8 位码值。</para>
///     <para>Rounded reference 8-bit codes.</para>
/// </summary>
/// <param name="HasReference">
///     <para>是否有独立参考。</para>
///     <para>Whether an independent reference exists.</para>
/// </param>
/// <param name="R">
///     <para>红通道码值。</para>
///     <para>Red code.</para>
/// </param>
/// <param name="G">
///     <para>绿通道码值。</para>
///     <para>Green code.</para>
/// </param>
/// <param name="B">
///     <para>蓝通道码值。</para>
///     <para>Blue code.</para>
/// </param>
internal readonly record struct M8ReferenceCodes(bool HasReference, int R, int G, int B);

/// <summary>
///     <para>GPU 回读画面的独立数值参考：只用 <see cref="double" /> 标量、只依据公开标准，把样本定义里的 YUV 码值换算为目标为 8 位 sRGB 时应显示的值。不调用被测着色器、引擎渲染路径或 <c>ColorPipelineMath</c>。</para>
///     <para>Independent numeric reference for the GPU read-back picture: with <see cref="double" /> scalars and public standards only, it converts the YUV codes of a sample definition into the values that should be displayed on an 8-bit sRGB target. It never calls the shader under test, the engine render path or <c>ColorPipelineMath</c>.</para>
/// </summary>
/// <remarks>
///     <para>
///         链路与依据：量程展宽与 YUV→R'G'B' 依 ITU-R BT.601 / BT.709 / BT.2020（非恒定亮度）的逆矩阵；SDR 源经源传输 EOTF（BT.1886，
///         L_B = 0、L_W = 1；或 sRGB）得到线性光，参考白与目标峰值一一对应；HDR 源经 SMPTE ST.2084 PQ EOTF 得到绝对亮度，
///         取三通道最大值 M 经 ITU-R BT.2390 的 PQ 域 EETF（膝点 KS = 1.5·maxLum − 0.5，三次 Hermite），三个通道按同一比例缩放并除以目标峰值；
///         源原色不是 BT.709 时乘以由三原色色度坐标与 CIE D65 白点推导的色域矩阵；最后经 IEC 61966-2-1 sRGB OETF 编码并取整到 8 位。
///     </para>
///     <para>
///         Chain and basis: range expansion and YUV→R'G'B' follow the inverse matrix of ITU-R BT.601 / BT.709 / BT.2020 (non-constant
///         luminance); an SDR source is decoded by its EOTF (BT.1886 with L_B = 0 and L_W = 1, or sRGB) into linear light whose reference white
///         maps one to one onto the target peak; an HDR source is decoded by the SMPTE ST.2084 PQ EOTF into absolute luminance, the maximum
///         channel M goes through the PQ-domain EETF of ITU-R BT.2390 (knee KS = 1.5·maxLum − 0.5, cubic Hermite), all three channels are scaled by the
///         same ratio and divided by the target peak; when the source primaries are not BT.709 a gamut matrix derived from the primary
///         chromaticities and the CIE D65 white point follows; finally the result is encoded by the IEC 61966-2-1 sRGB OETF and rounded to 8 bits.
///     </para>
/// </remarks>
internal static class M8PixelReference
{
    /// <summary>
    ///     <para>报告 reference 段里的来源说明：依据的公开标准条文与本类的函数名。</para>
    ///     <para>Source description for the reference section of a report: the public standard clauses relied on and the function names of this class.</para>
    /// </summary>
    internal const string SourceDescription =
        "独立标量参考 M8PixelReference.ToDisplay，只依据公开标准，不调用被测着色器或引擎渲染路径：量程展宽与 YUV→R'G'B' 依 ITU-R BT.601 / BT.709 / BT.2020（非恒定亮度）；" +
        "BT.1886 EOTF（L_B=0，L_W=1）依 ITU-R BT.1886；sRGB EOTF / OETF 依 IEC 61966-2-1；PQ EOTF / OETF 依 SMPTE ST.2084；" +
        "色调映射依 ITU-R BT.2390 的 PQ 域 EETF（M8PixelReference.Bt2390Eetf，KS = 1.5·maxLum − 0.5，三次 Hermite，源与目标黑位均为 0）；" +
        "色域矩阵由三原色色度坐标与 CIE D65 白点推导（M8PixelReference.RgbToXyz / GamutMatrix，依 ITU-R BT.709 / BT.470 / BT.2020 给出的坐标）。 / " +
        "Independent scalar reference M8PixelReference.ToDisplay, public standards only, never calling the shader under test or the engine render path: range expansion and YUV→R'G'B' per ITU-R BT.601 / BT.709 / BT.2020 (non-constant luminance); " +
        "BT.1886 EOTF (L_B=0, L_W=1) per ITU-R BT.1886; sRGB EOTF / OETF per IEC 61966-2-1; PQ EOTF / OETF per SMPTE ST.2084; " +
        "tone mapping per the PQ-domain EETF of ITU-R BT.2390 (M8PixelReference.Bt2390Eetf, KS = 1.5·maxLum − 0.5, cubic Hermite, both black levels 0); " +
        "the gamut matrix is derived from the primary chromaticities and the CIE D65 white point (M8PixelReference.RgbToXyz / GamutMatrix, coordinates per ITU-R BT.709 / BT.470 / BT.2020).";

    /// <summary>
    ///     <para>S01 的色彩输入：解码层按默认策略报告的 BT.601 矩阵与原色、BT.1886 传输、有限量程、8 位；SDR 源的源峰值等于目标峰值 203 nit。</para>
    ///     <para>Color input of S01: the BT.601 matrix and primaries, BT.1886 transfer, limited range and 8 bits reported by the decode layer's default policy; the SDR source peak equals the 203 nit target peak.</para>
    /// </summary>
    internal static readonly M8ReferenceColor SdrBt601Limited8 = new(M8ReferenceMatrix.Bt601, M8ReferencePrimaries.Bt601, M8ReferenceTransfer.Bt1886,
                                                                      M8ReferenceRange.Limited, 8, 203.0, 203.0);

    /// <summary>
    ///     <para>S03c 的色彩输入：BT.2020 矩阵与原色、PQ 传输、有限量程、10 位；没有 HDR 静态元数据，源峰值取默认内容峰值 1000 nit。</para>
    ///     <para>Color input of S03c: BT.2020 matrix and primaries, PQ transfer, limited range and 10 bits; without HDR static metadata the source peak is the default content peak of 1000 nits.</para>
    /// </summary>
    internal static readonly M8ReferenceColor HdrBt2020PqLimited10 = new(M8ReferenceMatrix.Bt2020, M8ReferencePrimaries.Bt2020, M8ReferenceTransfer.Pq,
                                                                         M8ReferenceRange.Limited, 10, 1000.0, 203.0);

    // SMPTE ST.2084 给出的 PQ 常数，按标准的分数形式书写。
    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = 2523.0 / 4096.0 * 128.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = 2413.0 / 4096.0 * 32.0;
    private const double PqC3 = 2392.0 / 4096.0 * 32.0;

    // CIE 1931 D65 白点的色度坐标。
    private const double D65X = 0.3127;
    private const double D65Y = 0.3290;

    // 与引擎文档化的契约一致的黑位判定：三通道最大值不高于该亮度（nit）时输出黑色。
    private const double BlackNits = 1e-6;

    /// <summary>
    ///     <para>按样本标识选择预定义的数值参考，其他样本只做非数值检查。</para>
    ///     <para>Selects the predefined numeric reference by sample id. Other samples have no numeric reference.</para>
    /// </summary>
    internal static M8ReferenceColor? ForSample(string expect) => expect switch
    {
        "s01" => SdrBt601Limited8,
        "s03c" => HdrBt2020PqLimited10,
        _ => null
    };

    /// <summary>
    ///     <para>把一组 YUV 码值换算为目标为 8 位 sRGB 时应显示的三通道值（0 到 255，未取整）。</para>
    ///     <para>Converts one set of YUV codes into the three channel values (0 to 255, unrounded) that an 8-bit sRGB target should display.</para>
    /// </summary>
    /// <param name="color">
    ///     <para>参考计算的色彩输入。</para>
    ///     <para>Color input of the reference computation.</para>
    /// </param>
    /// <param name="y">
    ///     <para>亮度码值。</para>
    ///     <para>Luma code.</para>
    /// </param>
    /// <param name="cb">
    ///     <para>蓝色差色度码值。</para>
    ///     <para>Blue-difference chroma code.</para>
    /// </param>
    /// <param name="cr">
    ///     <para>红色差色度码值。</para>
    ///     <para>Red-difference chroma code.</para>
    /// </param>
    /// <returns>
    ///     <para>未取整的显示值，以及参考是否适用。</para>
    ///     <para>The unrounded display value and whether the reference applies.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="color" /> 的位深不是 8 或 10，或源峰值、目标峰值不是有限正数。</para>
    ///     <para>The bit depth of <paramref name="color" /> is neither 8 nor 10, or its source or target peak is not a finite positive number.</para>
    /// </exception>
    internal static M8ReferenceValue ToDisplay(in M8ReferenceColor color, int y, int cb, int cr)
    {
        Validate(color);
        (double rSignal, double gSignal, double bSignal) = ToNonLinearRgb(in color, y, cb, cr);

        // 源传输 EOTF：SDR 的参考白（线性 1.0）对应目标峰值，HDR 得到绝对亮度（nit）。
        double r, g, b, sourcePeak;
        switch (color.Transfer)
        {
            case M8ReferenceTransfer.Pq:
                r = PqEotf(rSignal);
                g = PqEotf(gSignal);
                b = PqEotf(bSignal);
                sourcePeak = color.SourcePeakNits;
                break;
            case M8ReferenceTransfer.Srgb:
                r = SrgbEotf(Math.Max(rSignal, 0.0)) * color.TargetPeakNits;
                g = SrgbEotf(Math.Max(gSignal, 0.0)) * color.TargetPeakNits;
                b = SrgbEotf(Math.Max(bSignal, 0.0)) * color.TargetPeakNits;
                sourcePeak = color.TargetPeakNits;
                break;
            default:
                r = Bt1886Eotf(rSignal) * color.TargetPeakNits;
                g = Bt1886Eotf(gSignal) * color.TargetPeakNits;
                b = Bt1886Eotf(bSignal) * color.TargetPeakNits;
                sourcePeak = color.TargetPeakNits;
                break;
        }

        // maxRGB 色调映射：负分量按 0，取三通道最大值经 EETF，三个通道按同一比例缩放并除以目标峰值。
        r = Math.Max(r, 0.0);
        g = Math.Max(g, 0.0);
        b = Math.Max(b, 0.0);
        double peak = Math.Max(r, Math.Max(g, b));
        if (peak <= BlackNits) return new M8ReferenceValue(HasReference: true, InGamut: true, 0.0, 0.0, 0.0);

        double mapped = Bt2390Eetf(peak, sourcePeak, color.TargetPeakNits) / color.TargetPeakNits;
        // 各色域共用 D65，等分量灰阶经色域变换仍是同一灰阶，避免白点矩阵舍入越界。
        if (r == g && g == b && InUnit(mapped))
        {
            double grey = SrgbOetf(mapped) * 255.0;
            return new M8ReferenceValue(true, true, grey, grey, grey);
        }

        double scale = mapped / peak;
        double nr = r * scale, ng = g * scale, nb = b * scale;

        // 源原色不是 BT.709 时换到 BT.709；换算后落在色域外说明引擎将启用自研的去饱和，参考不再适用。
        bool inGamut = true;
        if (color.Primaries != M8ReferencePrimaries.Bt709)
        {
            Span<double> gamut = stackalloc double[9];
            GamutMatrix(color.Primaries, M8ReferencePrimaries.Bt709, gamut);
            (double gr, double gg, double gb) = (Multiply(gamut, 0, nr, ng, nb), Multiply(gamut, 1, nr, ng, nb), Multiply(gamut, 2, nr, ng, nb));
            inGamut = InUnit(gr) && InUnit(gg) && InUnit(gb);
            (nr, ng, nb) = (gr, gg, gb);
        }

        const double eightBitScale = 255.0;
        return new M8ReferenceValue(inGamut, inGamut,
                                    SrgbOetf(Math.Clamp(nr, 0.0, 1.0)) * eightBitScale,
                                    SrgbOetf(Math.Clamp(ng, 0.0, 1.0)) * eightBitScale,
                                    SrgbOetf(Math.Clamp(nb, 0.0, 1.0)) * eightBitScale);
    }

    /// <summary>
    ///     <para>把一组 YUV 码值换算为源色域的非线性 R'G'B'，只做量程展宽与矩阵换算，不钳制。</para>
    ///     <para>Converts one set of YUV codes into non-linear R'G'B' in the source primaries, doing only the range expansion and the matrix conversion without clamping.</para>
    /// </summary>
    /// <param name="color">
    ///     <para>参考计算的色彩输入。</para>
    ///     <para>Color input of the reference computation.</para>
    /// </param>
    /// <param name="y">
    ///     <para>亮度码值。</para>
    ///     <para>Luma code.</para>
    /// </param>
    /// <param name="cb">
    ///     <para>蓝色差色度码值。</para>
    ///     <para>Blue-difference chroma code.</para>
    /// </param>
    /// <param name="cr">
    ///     <para>红色差色度码值。</para>
    ///     <para>Red-difference chroma code.</para>
    /// </param>
    /// <returns>
    ///     <para>(R', G', B')。</para>
    ///     <para>(R', G', B').</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="color" /> 的位深不是 8 或 10。</para>
    ///     <para>The bit depth of <paramref name="color" /> is neither 8 nor 10.</para>
    /// </exception>
    internal static (double R, double G, double B) ToNonLinearRgb(in M8ReferenceColor color, int y, int cb, int cr)
    {
        ValidateBitDepth(color.BitDepth);
        (double luma, double pb, double pr) = ExpandRange(color.Range, color.BitDepth, y, cb, cr);
        (double kr, double kg, double kb) = LumaCoefficients(color.Matrix);

        // R'G'B'→Y'CbCr 的逆变换：R' = Y + 2(1−Kr)·Cr，B' = Y + 2(1−Kb)·Cb，G' 由 Kr + Kg + Kb = 1 解出。
        return (luma + 2.0 * (1.0 - kr) * pr,
                luma - 2.0 * kr * (1.0 - kr) / kg * pr - 2.0 * kb * (1.0 - kb) / kg * pb,
                luma + 2.0 * (1.0 - kb) * pb);
    }

    /// <summary>
    ///     <para>把参考显示值取整为 8 位码值（中点远离零，并钳制到 0 到 255）；没有参考时三个码值均为 0。</para>
    ///     <para>Rounds a reference display value into 8-bit codes (midpoints away from zero, clamped to 0..255); the three codes are zero when there is no reference.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>参考显示值。</para>
    ///     <para>Reference display value.</para>
    /// </param>
    /// <returns>
    ///     <para>取整后的码值。</para>
    ///     <para>The rounded codes.</para>
    /// </returns>
    internal static M8ReferenceCodes Round(in M8ReferenceValue value)
    {
        if (!value.HasReference) return new M8ReferenceCodes(false, 0, 0, 0);
        return new M8ReferenceCodes(true, Quantize(value.R), Quantize(value.G), Quantize(value.B));
    }

    /// <summary>
    ///     <para>用文字描述一组色彩输入对应的参考链路，写入报告的 reference 段。</para>
    ///     <para>Describes in text the reference chain of one color input, for the reference section of a report.</para>
    /// </summary>
    /// <param name="color">
    ///     <para>参考计算的色彩输入。</para>
    ///     <para>Color input of the reference computation.</para>
    /// </param>
    /// <returns>
    ///     <para>中英双语的链路说明。</para>
    ///     <para>Bilingual description of the chain.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="color" /> 的位深不是 8 或 10。</para>
    ///     <para>The bit depth of <paramref name="color" /> is neither 8 nor 10.</para>
    /// </exception>
    internal static string DescribeChain(in M8ReferenceColor color)
    {
        ValidateBitDepth(color.BitDepth);
        string range = color.Range == M8ReferenceRange.Limited ? "Limited 有限量程" : "Full 全量程";
        string toneMapping = color.Transfer == M8ReferenceTransfer.Pq
            ? $"PQ EOTF（SMPTE ST.2084）→ maxRGB BT.2390 PQ 域 EETF（源峰值 {Nits(color.SourcePeakNits)} → 目标 {Nits(color.TargetPeakNits)}）"
            : $"{color.Transfer} EOTF → 参考白与目标峰值 {Nits(color.TargetPeakNits)} 一一对应（BT.2390 恒等）";
        string gamut = color.Primaries == M8ReferencePrimaries.Bt709
            ? "源原色即 BT.709，不换色域"
            : $"{color.Primaries} → BT.709 色域矩阵（三原色色度坐标与 D65 白点推导）";

        return $"{color.BitDepth} 位 {range} 量程展宽 → {color.Matrix} YUV→R'G'B' → {toneMapping} → {gamut} → sRGB OETF（IEC 61966-2-1）→ 8 位取整。 / " +
               $"{color.BitDepth}-bit {color.Range} range expansion → {color.Matrix} YUV→R'G'B' → {toneMapping} → {gamut} → sRGB OETF (IEC 61966-2-1) → 8-bit rounding.";
    }

    /// <summary>
    ///     <para>SMPTE ST.2084 PQ EOTF：非线性码值到绝对线性亮度（nit），0 对应 0 nit，1 对应 10000 nit。</para>
    ///     <para>SMPTE ST.2084 PQ EOTF: non-linear code to absolute linear luminance in nits; 0 maps to 0 nit and 1 to 10000 nits.</para>
    /// </summary>
    /// <param name="code">
    ///     <para>PQ 码值，低于 0 按 0 处理。</para>
    ///     <para>PQ code; values below 0 are treated as 0.</para>
    /// </param>
    /// <returns>
    ///     <para>线性亮度（nit）。</para>
    ///     <para>Linear luminance in nits.</para>
    /// </returns>
    internal static double PqEotf(double code)
    {
        double p = Math.Pow(Math.Max(code, 0.0), 1.0 / PqM2);
        return 10000.0 * Math.Pow(Math.Max(p - PqC1, 0.0) / Math.Max(PqC2 - PqC3 * p, 1e-12), 1.0 / PqM1);
    }

    /// <summary>
    ///     <para>SMPTE ST.2084 PQ OETF：绝对线性亮度（nit）到非线性码值。</para>
    ///     <para>SMPTE ST.2084 PQ OETF: absolute linear luminance in nits to the non-linear code.</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>线性亮度（nit），超出 0 到 10000 的部分按边界处理。</para>
    ///     <para>Linear luminance in nits; values outside 0..10000 are treated as the nearer bound.</para>
    /// </param>
    /// <returns>
    ///     <para>PQ 码值。</para>
    ///     <para>PQ code.</para>
    /// </returns>
    internal static double PqOetf(double nits)
    {
        double y = Math.Pow(Math.Clamp(nits / 10000.0, 0.0, 1.0), PqM1);
        return Math.Pow((PqC1 + PqC2 * y) / (1.0 + PqC3 * y), PqM2);
    }

    /// <summary>
    ///     <para>IEC 61966-2-1 sRGB EOTF：码值到线性光。</para>
    ///     <para>IEC 61966-2-1 sRGB EOTF: code to linear light.</para>
    /// </summary>
    /// <param name="code">
    ///     <para>码值。</para>
    ///     <para>Code.</para>
    /// </param>
    /// <returns>
    ///     <para>线性光。</para>
    ///     <para>Linear light.</para>
    /// </returns>
    internal static double SrgbEotf(double code) => code <= 0.04045 ? code / 12.92 : Math.Pow((code + 0.055) / 1.055, 2.4);

    /// <summary>
    ///     <para>IEC 61966-2-1 sRGB OETF：线性光到码值。</para>
    ///     <para>IEC 61966-2-1 sRGB OETF: linear light to code.</para>
    /// </summary>
    /// <param name="linear">
    ///     <para>线性光。</para>
    ///     <para>Linear light.</para>
    /// </param>
    /// <returns>
    ///     <para>码值。</para>
    ///     <para>Code.</para>
    /// </returns>
    internal static double SrgbOetf(double linear) => linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;

    /// <summary>
    ///     <para>ITU-R BT.1886 EOTF，参考黑位 L_B = 0、参考白位 L_W = 1：退化为纯 2.4 次幂；负值按 0。</para>
    ///     <para>ITU-R BT.1886 EOTF with reference black L_B = 0 and reference white L_W = 1: it reduces to a pure 2.4 power; negatives are treated as 0.</para>
    /// </summary>
    /// <param name="code">
    ///     <para>码值。</para>
    ///     <para>Code.</para>
    /// </param>
    /// <returns>
    ///     <para>线性光。</para>
    ///     <para>Linear light.</para>
    /// </returns>
    internal static double Bt1886Eotf(double code) => Math.Pow(Math.Max(code, 0.0), 2.4);

    /// <summary>
    ///     <para>ITU-R BT.2390 的 PQ 域 EETF，源黑位与目标黑位均为 0：源峰值不高于目标峰值时原样透传；否则以 PQ(L_W) 归一，膝点 KS = 1.5·maxLum − 0.5 以下 1:1，KS 到 1 之间为三次 Hermite 滚降，不低于 1 时取目标峰值。</para>
    ///     <para>PQ-domain EETF of ITU-R BT.2390 with both black levels at 0: the input passes through unchanged when the source peak does not exceed the target peak; otherwise values are normalized by PQ(L_W), stay 1:1 below the knee KS = 1.5·maxLum − 0.5, roll off along a cubic Hermite between KS and 1, and land on the target peak at or above 1.</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>绝对线性输入亮度（nit），负值按 0。</para>
    ///     <para>Absolute linear input luminance in nits; negatives are treated as 0.</para>
    /// </param>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值 L_W（nit），必须为有限正数。</para>
    ///     <para>Source peak L_W in nits; must be a finite positive number.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值 L_max（nit），必须为有限正数。</para>
    ///     <para>Target peak L_max in nits; must be a finite positive number.</para>
    /// </param>
    /// <returns>
    ///     <para>映射后的绝对线性亮度（nit）。</para>
    ///     <para>The mapped absolute linear luminance in nits.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>源峰值或目标峰值不是有限正数。</para>
    ///     <para>The source or target peak is not a finite positive number.</para>
    /// </exception>
    internal static double Bt2390Eetf(double nits, double sourcePeakNits, double targetPeakNits)
    {
        ValidatePeak(nameof(sourcePeakNits), sourcePeakNits);
        ValidatePeak(nameof(targetPeakNits), targetPeakNits);
        if (sourcePeakNits <= targetPeakNits) return Math.Max(nits, 0.0);

        double sourcePq = PqOetf(sourcePeakNits);
        double maxLum = PqOetf(targetPeakNits) / sourcePq;
        double knee = 1.5 * maxLum - 0.5;
        double input = PqOetf(Math.Max(nits, 0.0)) / sourcePq;
        if (input <= knee) return Math.Max(nits, 0.0);

        // EETF 端点已知，避免 PQ 往返把目标白点推到 1 以上。
        if (input >= 1.0) return targetPeakNits;

        double t = (input - knee) / (1.0 - knee);
        double t2 = t * t;
        double t3 = t2 * t;
        double output = (2.0 * t3 - 3.0 * t2 + 1.0) * knee + (t3 - 2.0 * t2 + t) * (1.0 - knee) + (-2.0 * t3 + 3.0 * t2) * maxLum;
        return PqEotf(output * sourcePq);
    }

    /// <summary>
    ///     <para>由三原色的 CIE 1931 色度坐标与 D65 白点推导线性 RGB→XYZ 矩阵（行主序，列依次为 R、G、B）。</para>
    ///     <para>Derives the linear RGB→XYZ matrix (row-major, columns R, G, B in that order) from the CIE 1931 chromaticities of the primaries and the D65 white point.</para>
    /// </summary>
    /// <param name="primaries">
    ///     <para>三原色色域。</para>
    ///     <para>Color primaries.</para>
    /// </param>
    /// <param name="rowMajor">
    ///     <para>接收 9 个元素的目标跨度。</para>
    ///     <para>Destination span receiving 9 elements.</para>
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="rowMajor" /> 的长度小于 9。</para>
    ///     <para><paramref name="rowMajor" /> is shorter than 9.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="primaries" /> 不是已定义的取值。</para>
    ///     <para><paramref name="primaries" /> is not a defined value.</para>
    /// </exception>
    internal static void RgbToXyz(M8ReferencePrimaries primaries, Span<double> rowMajor)
    {
        if (rowMajor.Length < 9) throw new ArgumentException("The destination must hold 9 elements.", nameof(rowMajor));
        (double rx, double ry, double gx, double gy, double bx, double by) = Chromaticities(primaries);

        // 每个原色写成 Y = 1 的 XYZ 色度向量，三列并成矩阵 P；白点同理。
        double rX = rx / ry, rZ = (1.0 - rx - ry) / ry;
        double gX = gx / gy, gZ = (1.0 - gx - gy) / gy;
        double bX = bx / by, bZ = (1.0 - bx - by) / by;
        double wX = D65X / D65Y, wZ = (1.0 - D65X - D65Y) / D65Y;

        Span<double> primariesMatrix = stackalloc double[9];
        primariesMatrix[0] = rX; primariesMatrix[1] = gX; primariesMatrix[2] = bX;
        primariesMatrix[3] = 1.0; primariesMatrix[4] = 1.0; primariesMatrix[5] = 1.0;
        primariesMatrix[6] = rZ; primariesMatrix[7] = gZ; primariesMatrix[8] = bZ;

        // 让 R = G = B = 1 恰好等于白点：各原色的缩放是 P 的逆矩阵乘白点。
        Span<double> inverse = stackalloc double[9];
        Invert(primariesMatrix, inverse);
        double sR = inverse[0] * wX + inverse[1] + inverse[2] * wZ;
        double sG = inverse[3] * wX + inverse[4] + inverse[5] * wZ;
        double sB = inverse[6] * wX + inverse[7] + inverse[8] * wZ;

        rowMajor[0] = sR * rX; rowMajor[1] = sG * gX; rowMajor[2] = sB * bX;
        rowMajor[3] = sR;       rowMajor[4] = sG;       rowMajor[5] = sB;
        rowMajor[6] = sR * rZ; rowMajor[7] = sG * gZ; rowMajor[8] = sB * bZ;
    }

    /// <summary>
    ///     <para>计算源色域到目标色域的线性色域矩阵（行主序）：M_XYZ→目标 · M_源→XYZ。源与目标相同时为精确单位矩阵，因此任何色域的中性灰都映射为相同的中性灰。</para>
    ///     <para>Computes the linear gamut matrix (row-major) from the source to the target primaries: M_XYZ→target · M_source→XYZ. Identical primaries give the exact identity matrix, so neutral greys of any gamut map to the same neutral grey.</para>
    /// </summary>
    /// <param name="source">
    ///     <para>源三原色色域。</para>
    ///     <para>Source primaries.</para>
    /// </param>
    /// <param name="target">
    ///     <para>目标三原色色域。</para>
    ///     <para>Target primaries.</para>
    /// </param>
    /// <param name="rowMajor">
    ///     <para>接收 9 个元素的目标跨度。</para>
    ///     <para>Destination span receiving 9 elements.</para>
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="rowMajor" /> 的长度小于 9。</para>
    ///     <para><paramref name="rowMajor" /> is shorter than 9.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="source" /> 或 <paramref name="target" /> 不是已定义的取值。</para>
    ///     <para><paramref name="source" /> or <paramref name="target" /> is not a defined value.</para>
    /// </exception>
    internal static void GamutMatrix(M8ReferencePrimaries source, M8ReferencePrimaries target, Span<double> rowMajor)
    {
        if (rowMajor.Length < 9) throw new ArgumentException("The destination must hold 9 elements.", nameof(rowMajor));
        if (source == target)
        {
            rowMajor.Clear();
            rowMajor[0] = rowMajor[4] = rowMajor[8] = 1.0;
            return;
        }

        Span<double> sourceToXyz = stackalloc double[9];
        Span<double> targetToXyz = stackalloc double[9];
        Span<double> xyzToTarget = stackalloc double[9];
        RgbToXyz(source, sourceToXyz);
        RgbToXyz(target, targetToXyz);
        Invert(targetToXyz, xyzToTarget);
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                rowMajor[row * 3 + column] = Multiply(xyzToTarget, row, sourceToXyz[column], sourceToXyz[3 + column], sourceToXyz[6 + column]);
            }
        }
    }

    // 各标准的亮度权重系数 Kr、Kg、Kb（Kr + Kg + Kb = 1）。
    private static (double Kr, double Kg, double Kb) LumaCoefficients(M8ReferenceMatrix matrix) => matrix switch
    {
        M8ReferenceMatrix.Bt601  => (0.299, 0.587, 0.114),
        M8ReferenceMatrix.Bt709  => (0.2126, 0.7152, 0.0722),
        M8ReferenceMatrix.Bt2020 => (0.2627, 0.6780, 0.0593),
        _                        => throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined color matrix.")
    };

    // 量程展宽：亮度以量程下沿为零点、以量程宽度为满刻度；色度以量程中心为零点。全量程的色度中心是码值的一半（2^(N−1)）。
    private static (double Y, double Pb, double Pr) ExpandRange(M8ReferenceRange range, int bitDepth, int y, int cb, int cr)
    {
        int maximum = (1 << bitDepth) - 1;
        if (range == M8ReferenceRange.Full)
        {
            double center = 1 << (bitDepth - 1);
            return (y / (double)maximum, (cb - center) / maximum, (cr - center) / maximum);
        }

        // 有限量程（ITU-R BT.601 / BT.709 / BT.2020 的 narrow range）。
        (int lumaLow, int lumaSpan, int chromaLow, int chromaSpan) = bitDepth == 8 ? (16, 219, 16, 224) : (64, 876, 64, 896);
        double chromaCenter = chromaLow + chromaSpan / 2.0;
        return ((y - lumaLow) / (double)lumaSpan, (cb - chromaCenter) / chromaSpan, (cr - chromaCenter) / chromaSpan);
    }

    // 各标准给出的三原色 CIE 1931 色度坐标 (x, y)。
    private static (double Rx, double Ry, double Gx, double Gy, double Bx, double By) Chromaticities(M8ReferencePrimaries primaries) => primaries switch
    {
        M8ReferencePrimaries.Bt709  => (0.640, 0.330, 0.300, 0.600, 0.150, 0.060),
        M8ReferencePrimaries.Bt601  => (0.640, 0.330, 0.290, 0.600, 0.150, 0.060),
        M8ReferencePrimaries.Bt2020 => (0.708, 0.292, 0.170, 0.797, 0.131, 0.046),
        _                           => throw new ArgumentOutOfRangeException(nameof(primaries), primaries, "Undefined color primaries.")
    };

    // 3×3 矩阵求逆：伴随矩阵除以行列式，输入与输出均为行主序。
    private static void Invert(ReadOnlySpan<double> matrix, Span<double> inverse)
    {
        double a = matrix[0], b = matrix[1], c = matrix[2];
        double d = matrix[3], e = matrix[4], f = matrix[5];
        double g = matrix[6], h = matrix[7], i = matrix[8];
        double determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (determinant == 0.0 || !double.IsFinite(determinant)) throw new InvalidOperationException("A singular matrix cannot be inverted.");

        double scale = 1.0 / determinant;
        inverse[0] = (e * i - f * h) * scale;
        inverse[1] = (c * h - b * i) * scale;
        inverse[2] = (b * f - c * e) * scale;
        inverse[3] = (f * g - d * i) * scale;
        inverse[4] = (a * i - c * g) * scale;
        inverse[5] = (c * d - a * f) * scale;
        inverse[6] = (d * h - e * g) * scale;
        inverse[7] = (b * g - a * h) * scale;
        inverse[8] = (a * e - b * d) * scale;
    }

    private static double Multiply(ReadOnlySpan<double> matrix, int row, double x, double y, double z) =>
        matrix[row * 3] * x + matrix[row * 3 + 1] * y + matrix[row * 3 + 2] * z;

    private static bool InUnit(double value) => value >= 0.0 && value <= 1.0;

    private static int Quantize(double value) => (int)Math.Clamp(Math.Floor(value + 0.5), 0.0, 255.0);

    private static string Nits(double value) => value.ToString("0.###", CultureInfo.InvariantCulture) + " nit";

    private static void Validate(in M8ReferenceColor color)
    {
        ValidateBitDepth(color.BitDepth);
        ValidatePeak(nameof(color.SourcePeakNits), color.SourcePeakNits);
        ValidatePeak(nameof(color.TargetPeakNits), color.TargetPeakNits);
    }

    private static void ValidateBitDepth(int bitDepth)
    {
        if (bitDepth is not (8 or 10)) throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Bit depth must be 8 or 10.");
    }

    private static void ValidatePeak(string parameterName, double nits)
    {
        if (!double.IsFinite(nits) || nits <= 0.0) throw new ArgumentOutOfRangeException(parameterName, nits, "Value must be a finite positive number.");
    }
}
