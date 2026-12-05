using Banned.Video.Core.Models;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>视频色彩空间变换、HDR 传输函数与色调映射、色域映射、位深归一化、缩放核函数、平面拷贝，以及单 Pass 多半径 Deband 的参数解析、PCG 空间哈希、对称采样偏移、保边评估、累积解析与 2D CPU 参考的无状态数学工具。</para>
///     <para>Stateless math utilities for video color space transforms, HDR transfer functions and tone mapping, gamut mapping, bit-depth normalization, scaling kernels, plane copies, and single-pass multi-radius Deband: parameter resolution, PCG spatial hashing, symmetric sample offsets, edge-preserving evaluation, accumulation resolve, and the 2D CPU reference.</para>
/// </summary>
/// <remarks>
///     <para>
///         所有色彩公式与立方卷积核均依据 ITU-R BT.601 / BT.709 / BT.2020、SMPTE ST.2084、ITU-R BT.2100、
///         ITU-R BT.2390、ITU-R BT.1886、IEC 61966-2-1、CIE 1931 色度坐标及 Keys (1981) Catmull-Rom 公开标准独立实现，
///         供 CPU 侧合成帧生成、单元测试与 GPU 管线共享同一套数值定义。
///     </para>
///     <para>
///         All color formulas and cubic convolution kernels are independently implemented from the public ITU-R BT.601 / BT.709 / BT.2020,
///         SMPTE ST.2084, ITU-R BT.2100, ITU-R BT.2390, ITU-R BT.1886, IEC 61966-2-1, CIE 1931 chromaticity specifications,
///         and Keys (1981) Catmull-Rom standards, providing a single numeric definition shared by CPU synthesis, unit tests, and GPU pipelines.
///     </para>
/// </remarks>
public static class ColorPipelineMath
{
    // SMPTE ST.2084 PQ 标准常数，以分数形式书写以保持二进制精确可表示。
    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = 2523.0 / 4096.0 * 128.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = 2413.0 / 4096.0 * 32.0;
    private const double PqC3 = 2392.0 / 4096.0 * 32.0;

    // ITU-R BT.2100 HLG OETF 常数：a、c 取标准给定值，b = 1 − 4a。
    private const double HlgA = 0.17883277;
    private const double HlgB = 1.0 - 4.0 * HlgA;
    private const double HlgC = 0.55991073;

    // CIE 1931 D65 白点色度坐标。
    private const double D65X = 0.3127;
    private const double D65Y = 0.3290;

    /// <summary>
    ///     <para>获取指定 ITU-R 色彩矩阵标准对应的亮度权重系数 <c>(Kr, Kg, Kb)</c>。</para>
    ///     <para>Gets the luma weighting coefficients <c>(Kr, Kg, Kb)</c> defined by the specified ITU-R color matrix standard.</para>
    /// </summary>
    /// <param name="matrix">
    ///     <para>ITU-R 色彩矩阵标准。</para>
    ///     <para>ITU-R color matrix standard.</para>
    /// </param>
    /// <returns>
    ///     <para>满足 <c>Kr + Kg + Kb = 1</c> 的三元组亮度系数。</para>
    ///     <para>Luma coefficient tuple satisfying <c>Kr + Kg + Kb = 1</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="matrix" /> 不是已定义的有效枚举值。</para>
    ///     <para><paramref name="matrix" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public static (float Kr, float Kg, float Kb) GetLumaCoefficients(ColorMatrix matrix) => matrix switch
    {
        ColorMatrix.Bt601  => (0.299f, 0.587f, 0.114f),
        ColorMatrix.Bt709  => (0.2126f, 0.7152f, 0.0722f),
        ColorMatrix.Bt2020 => (0.2627f, 0.6780f, 0.0593f),
        _                  => throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined color matrix."),
    };

    /// <summary>
    ///     <para>计算指定色彩矩阵、量化范围与位深对应的 Y'CbCr 到 R'G'B' 仿射变换参数。</para>
    ///     <para>Computes the Y'CbCr-to-R'G'B' affine transform parameters for the specified color matrix, quantization range, and bit depth.</para>
    /// </summary>
    /// <param name="matrix">
    ///     <para>ITU-R 色彩矩阵标准。</para>
    ///     <para>ITU-R color matrix standard.</para>
    /// </param>
    /// <param name="range">
    ///     <para>量化数值范围（Limited 或 Full）。</para>
    ///     <para>Quantized sample value range (Limited or Full).</para>
    /// </param>
    /// <param name="bitDepth">
    ///     <para>分量位深，仅支持 <c>8</c> 或 <c>10</c>。</para>
    ///     <para>Component bit depth; only <c>8</c> or <c>10</c> is supported.</para>
    /// </param>
    /// <returns>
    ///     <para>包含预融合范围缩放矩阵行向量与电平偏移的 <see cref="YuvToRgbTransform" />。</para>
    ///     <para>A <see cref="YuvToRgbTransform" /> containing range-folded matrix rows and level offsets.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>矩阵或范围枚举未定义，或位深既不是 8 也不是 10。</para>
    ///     <para>The matrix or range enum is undefined, or the bit depth is neither 8 nor 10.</para>
    /// </exception>
    public static YuvToRgbTransform ComputeYuvToRgbMatrix(ColorMatrix matrix, ColorRange range, int bitDepth)
    {
        (double kr, double kg, double kb) = GetLumaCoefficientsDouble(matrix);
        (double yOff, double yScale, double cOff, double cScale) = GetRangeNormalizationParameters(range, bitDepth);

        double rCr = 2.0 * (1.0 - kr) * cScale;
        double gCb = -2.0 * kb * (1.0 - kb) / kg * cScale;
        double gCr = -2.0 * kr * (1.0 - kr) / kg * cScale;
        double bCb = 2.0 * (1.0 - kb) * cScale;

        return new YuvToRgbTransform(new Vector3((float)yScale, 0f, (float)rCr),
                                     new Vector3((float)yScale, (float)gCb, (float)gCr),
                                     new Vector3((float)yScale, (float)bCb, 0f),
                                     new Vector3((float)yOff, (float)cOff, (float)cOff));
    }

    /// <summary>
    ///     <para>将非线性 R'G'B' 分量按指定色彩矩阵、量化范围与位深编码为量化整数 Y'CbCr 码值。</para>
    ///     <para>Encodes non-linear R'G'B' components into quantized integer Y'CbCr codes for the specified matrix, range, and bit depth.</para>
    /// </summary>
    /// <param name="r">
    ///     <para>非线性红色分量（超界值将裁切至 <c>[0, 1]</c>）。</para>
    ///     <para>Non-linear red component (out-of-range values are clamped to <c>[0, 1]</c>).</para>
    /// </param>
    /// <param name="g">
    ///     <para>非线性绿色分量（超界值将裁切至 <c>[0, 1]</c>）。</para>
    ///     <para>Non-linear green component (out-of-range values are clamped to <c>[0, 1]</c>).</para>
    /// </param>
    /// <param name="b">
    ///     <para>非线性蓝色分量（超界值将裁切至 <c>[0, 1]</c>）。</para>
    ///     <para>Non-linear blue component (out-of-range values are clamped to <c>[0, 1]</c>).</para>
    /// </param>
    /// <param name="matrix">
    ///     <para>ITU-R 色彩矩阵标准。</para>
    ///     <para>ITU-R color matrix standard.</para>
    /// </param>
    /// <param name="range">
    ///     <para>目标量化数值范围（Limited 或 Full）。</para>
    ///     <para>Target quantized sample range (Limited or Full).</para>
    /// </param>
    /// <param name="bitDepth">
    ///     <para>目标位深，仅支持 <c>8</c> 或 <c>10</c>。</para>
    ///     <para>Target bit depth; only <c>8</c> or <c>10</c> is supported.</para>
    /// </param>
    /// <returns>
    ///     <para>四舍五入并裁切至位深有效范围的 <c>(Y, Cb, Cr)</c> 整数码值。</para>
    ///     <para>Rounded <c>(Y, Cb, Cr)</c> integer codes clamped to the valid range of the bit depth.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>矩阵或范围枚举未定义，或位深既不是 8 也不是 10。</para>
    ///     <para>The matrix or range enum is undefined, or the bit depth is neither 8 nor 10.</para>
    /// </exception>
    public static (ushort Y, ushort Cb, ushort Cr) RgbToYuvCode(
        float r, float g, float b, ColorMatrix matrix, ColorRange range, int bitDepth)
    {
        (double kr, double kg, double kb) = GetLumaCoefficientsDouble(matrix);
        ValidateRangeAndBitDepth(range, bitDepth);

        double rc = Math.Clamp((double)r, 0.0, 1.0);
        double gc = Math.Clamp((double)g, 0.0, 1.0);
        double bc = Math.Clamp((double)b, 0.0, 1.0);

        double y  = kr * rc + kg * gc + kb * bc;
        double cb = (bc - y) / (2.0 * (1.0 - kb));
        double cr = (rc - y) / (2.0 * (1.0 - kr));

        (double yBias, double ySpan, double cBias, double cSpan, int maxCode) = (bitDepth, range) switch
        {
            (8, ColorRange.Limited)  => (16.0, 219.0, 128.0, 224.0, 255),
            (8, ColorRange.Full)     => (0.0, 255.0, 128.0, 255.0, 255),
            (10, ColorRange.Limited) => (64.0, 876.0, 512.0, 896.0, 1023),
            (10, ColorRange.Full)    => (0.0, 1023.0, 512.0, 1023.0, 1023),
            _                        => throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Bit depth must be 8 or 10."),
        };

        ushort yCode  = QuantizeCode(yBias + y * ySpan, maxCode);
        ushort cbCode = QuantizeCode(cBias + cb * cSpan, maxCode);
        ushort crCode = QuantizeCode(cBias + cr * cSpan, maxCode);

        return (yCode, cbCode, crCode);
    }

    /// <summary>
    ///     <para>将 10-bit 有效码值编码为指定 10-bit 像素格式的 16-bit 内存存储值。</para>
    ///     <para>Encodes a 10-bit sample code into the 16-bit memory storage representation of the specified 10-bit pixel format.</para>
    /// </summary>
    /// <param name="code10">
    ///     <para>范围在 <c>[0, 1023]</c> 的 10-bit 有效码值。</para>
    ///     <para>10-bit sample code in the range <c>[0, 1023]</c>.</para>
    /// </param>
    /// <param name="format">
    ///     <para>目标 10-bit 像素格式（<see cref="PixelFormat.Yuv420P10Le" /> 或 <see cref="PixelFormat.P010" />）。</para>
    ///     <para>Target 10-bit pixel format (<see cref="PixelFormat.Yuv420P10Le" /> or <see cref="PixelFormat.P010" />).</para>
    /// </param>
    /// <returns>
    ///     <para>可直接按小端字节序写入平面缓冲的 16-bit 存储值。</para>
    ///     <para>16-bit storage value ready to be written in little-endian byte order.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="code10" /> 超出 <c>[0, 1023]</c>，或 <paramref name="format" /> 不是 10-bit 像素格式。</para>
    ///     <para><paramref name="code10" /> exceeds <c>1023</c>, or <paramref name="format" /> is not a 10-bit pixel format.</para>
    /// </exception>
    public static ushort Encode10BitStorage(ushort code10, PixelFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(code10, (ushort)1023);

        return format switch
        {
            PixelFormat.Yuv420P10Le => code10,
            PixelFormat.P010        => (ushort)(code10 << 6),
            _                       => throw new ArgumentOutOfRangeException(nameof(format), format, "Pixel format is not a 10-bit format."),
        };
    }

    /// <summary>
    ///     <para>将 10-bit 像素格式的 16-bit 原始存储值归一化到 <c>[0, 1]</c> 浮点域。</para>
    ///     <para>Normalizes a raw 16-bit storage value of a 10-bit pixel format into the <c>[0, 1]</c> floating-point domain.</para>
    /// </summary>
    /// <param name="raw">
    ///     <para>从平面内存中读取的 16-bit 无符号原始采样值。</para>
    ///     <para>Raw 16-bit unsigned sample value read from plane memory.</para>
    /// </param>
    /// <param name="format">
    ///     <para>源 10-bit 像素格式（<see cref="PixelFormat.Yuv420P10Le" /> 或 <see cref="PixelFormat.P010" />）。</para>
    ///     <para>Source 10-bit pixel format (<see cref="PixelFormat.Yuv420P10Le" /> or <see cref="PixelFormat.P010" />).</para>
    /// </param>
    /// <returns>
    ///     <para>归一化后的浮点采样值。</para>
    ///     <para>The normalized floating-point sample value.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="format" /> 不是 10-bit 像素格式。</para>
    ///     <para><paramref name="format" /> is not a 10-bit pixel format.</para>
    /// </exception>
    public static float Normalize10BitSample(ushort raw, PixelFormat format) => format switch
    {
        PixelFormat.Yuv420P10Le => raw / 1023.0f,
        PixelFormat.P010        => raw / 65472.0f,
        _                       => throw new ArgumentOutOfRangeException(nameof(format), format, "Pixel format is not a 10-bit format."),
    };

    /// <summary>
    ///     <para>模拟 <c>R8G8_UNORM</c> 纹理回退路径，将小端高低字节解包并归一化为 10-bit 浮点采样值。</para>
    ///     <para>Mirrors the <c>R8G8_UNORM</c> fallback path by unpacking little-endian low and high bytes into a normalized 10-bit floating-point sample.</para>
    /// </summary>
    /// <param name="lowByte">
    ///     <para>16-bit 小端采样的低 8 位字节（对应纹理 R 通道）。</para>
    ///     <para>Low byte of the 16-bit little-endian sample (corresponding to the texture R channel).</para>
    /// </param>
    /// <param name="highByte">
    ///     <para>16-bit 小端采样的高 8 位字节（对应纹理 G 通道）。</para>
    ///     <para>High byte of the 16-bit little-endian sample (corresponding to the texture G channel).</para>
    /// </param>
    /// <param name="format">
    ///     <para>源 10-bit 像素格式（<see cref="PixelFormat.Yuv420P10Le" /> 或 <see cref="PixelFormat.P010" />）。</para>
    ///     <para>Source 10-bit pixel format (<see cref="PixelFormat.Yuv420P10Le" /> or <see cref="PixelFormat.P010" />).</para>
    /// </param>
    /// <returns>
    ///     <para>解包并归一化后的浮点采样值。</para>
    ///     <para>The unpacked and normalized floating-point sample value.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="format" /> 不是 10-bit 像素格式。</para>
    ///     <para><paramref name="format" /> is not a 10-bit pixel format.</para>
    /// </exception>
    public static float UnpackR8G8To10BitNormalized(byte lowByte, byte highByte, PixelFormat format)
    {
        float raw = lowByte / 255.0f * 255.0f + highByte / 255.0f * 65280.0f;
        return format switch
        {
            PixelFormat.Yuv420P10Le => raw / 1023.0f,
            PixelFormat.P010        => raw / 65472.0f,
            _                       => throw new ArgumentOutOfRangeException(nameof(format), format, "Pixel format is not a 10-bit format."),
        };
    }

    /// <summary>
    ///     <para>计算 Keys (1981) 标准 Catmull-Rom 立方卷积核（<c>a = -0.5</c>）在指定距离处的权重。</para>
    ///     <para>Evaluates the Keys (1981) standard Catmull-Rom cubic convolution kernel (<c>a = -0.5</c>) weight at the given distance.</para>
    /// </summary>
    /// <param name="distance">
    ///     <para>相对采样中心的距离（支持负值，内部取绝对值）。</para>
    ///     <para>Distance from the sample center (negative values are accepted and folded by absolute value).</para>
    /// </param>
    /// <returns>
    ///     <para>距离处的卷积核权重；<c>|distance| &gt;= 2</c> 时返回 <c>0</c>。</para>
    ///     <para>The kernel weight at the distance, or <c>0</c> when <c>|distance| &gt;= 2</c>.</para>
    /// </returns>
    public static float CatmullRomWeight(float distance)
    {
        float t = MathF.Abs(distance);
        if (t < 1f) return (1.5f * t - 2.5f) * t * t + 1f;
        if (t < 2f) return ((-0.5f * t + 2.5f) * t - 4f) * t + 2f;

        return 0f;
    }

    /// <summary>
    ///     <para>计算指定小数偏移对应的 4 抽头 Catmull-Rom 一维插值权重向量。</para>
    ///     <para>Computes the 4-tap 1D Catmull-Rom interpolation weight vector for the specified fractional offset.</para>
    /// </summary>
    /// <param name="fraction">
    ///     <para>相对基准像素中心的小数偏移量，通常位于 <c>[0, 1)</c>。</para>
    ///     <para>Fractional offset from the base pixel center, typically in <c>[0, 1)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>依次对应偏移 <c>-1, 0, +1, +2</c> 的权重向量 <c>(W(1+f), W(f), W(1-f), W(2-f))</c>。</para>
    ///     <para>Weight vector <c>(W(1+f), W(f), W(1-f), W(2-f))</c> corresponding to taps <c>-1, 0, +1, +2</c>.</para>
    /// </returns>
    public static Vector4 CatmullRomWeights(float fraction) =>
        new(CatmullRomWeight(1f + fraction),
            CatmullRomWeight(fraction),
            CatmullRomWeight(1f - fraction),
            CatmullRomWeight(2f - fraction));

    /// <summary>
    ///     <para>按 SMPTE ST.2084 PQ EOTF 将非线性码值转换为绝对线性亮度。</para>
    ///     <para>Converts a non-linear code value into absolute linear luminance using the SMPTE ST.2084 PQ EOTF.</para>
    /// </summary>
    /// <param name="pqCode">
    ///     <para>非线性 PQ 码值，超界值将裁切至 <c>[0, 1]</c>。</para>
    ///     <para>Non-linear PQ code value; out-of-range values are clamped to <c>[0, 1]</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>绝对线性亮度（nits），<c>0</c> 对应 <c>0</c> nits，<c>1</c> 对应 <c>10000</c> nits。</para>
    ///     <para>Absolute linear luminance in nits; <c>0</c> maps to <c>0</c> nits and <c>1</c> maps to <c>10000</c> nits.</para>
    /// </returns>
    public static float PqEotf(float pqCode) => (float)PqEotfCore(pqCode);

    /// <summary>
    ///     <para>按 SMPTE ST.2084 PQ 逆 EOTF（OETF）将绝对线性亮度转换为非线性码值。</para>
    ///     <para>Converts absolute linear luminance into a non-linear code value using the SMPTE ST.2084 PQ inverse EOTF (OETF).</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>绝对线性亮度（nits），超出 <c>[0, 10000]</c> 的值将裁切后再编码。</para>
    ///     <para>Absolute linear luminance in nits; values outside <c>[0, 10000]</c> are clamped before encoding.</para>
    /// </param>
    /// <returns>
    ///     <para>非线性 PQ 码值，位于 <c>[0, 1]</c>；受标准常数决定，<c>0</c> nits 编码为约 <c>7.31e-7</c> 而非精确的 <c>0</c>。</para>
    ///     <para>Non-linear PQ code value within <c>[0, 1]</c>; by the standard constants, <c>0</c> nits encodes to about <c>7.31e-7</c> rather than exactly <c>0</c>.</para>
    /// </returns>
    public static float PqOetf(float nits) => (float)PqOetfCore(nits);

    /// <summary>
    ///     <para>按 ITU-R BT.2100 HLG 逆 OETF 将信号值转换为场景线性光。</para>
    ///     <para>Converts an HLG signal value into scene linear light using the ITU-R BT.2100 inverse OETF.</para>
    /// </summary>
    /// <param name="hlgSignal">
    ///     <para>HLG 信号值；负值按 <c>0</c> 处理，大于 <c>1</c> 的值沿指数段外推。</para>
    ///     <para>HLG signal value; negative values are treated as <c>0</c> and values above <c>1</c> extrapolate along the exponential segment.</para>
    /// </param>
    /// <returns>
    ///     <para>场景线性光分量：输入不超过 <c>0.5</c> 时为 <c>E'² / 3</c>，否则为 <c>(exp((E' − c) / a) + b) / 12</c>。</para>
    ///     <para>Scene linear-light component: <c>E'² / 3</c> when the input does not exceed <c>0.5</c>, otherwise <c>(exp((E' − c) / a) + b) / 12</c>.</para>
    /// </returns>
    public static float HlgInverseOetf(float hlgSignal)
    {
        double signal = Math.Max(hlgSignal, 0.0);
        return (float)(signal <= 0.5 ? signal * signal / 3.0 : (Math.Exp((signal - HlgC) / HlgA) + HlgB) / 12.0);
    }

    /// <summary>
    ///     <para>按 ITU-R BT.2100 HLG OETF 将场景线性光转换为信号值。</para>
    ///     <para>Converts scene linear light into an HLG signal value using the ITU-R BT.2100 HLG OETF.</para>
    /// </summary>
    /// <param name="sceneLinear">
    ///     <para>场景线性光分量；负值按 <c>0</c> 处理，大于 <c>1</c> 的值沿对数段外推。</para>
    ///     <para>Scene linear-light component; negative values are treated as <c>0</c> and values above <c>1</c> extrapolate along the logarithmic segment.</para>
    /// </param>
    /// <returns>
    ///     <para>HLG 信号值：输入不超过 <c>1/12</c> 时为 <c>sqrt(3·E_S)</c>，否则为 <c>a·ln(12·E_S − b) + c</c>。</para>
    ///     <para>HLG signal value: <c>sqrt(3·E_S)</c> when the input does not exceed <c>1/12</c>, otherwise <c>a·ln(12·E_S − b) + c</c>.</para>
    /// </returns>
    public static float HlgOetf(float sceneLinear)
    {
        double linear = Math.Max(sceneLinear, 0.0);
        return (float)(linear <= 1.0 / 12.0 ? Math.Sqrt(3.0 * linear) : HlgA * Math.Log(12.0 * linear - HlgB) + HlgC);
    }

    /// <summary>
    ///     <para>计算 ITU-R BT.2100 HLG OOTF 的系统伽马，按表 5 注 5f 的分段定义取值。</para>
    ///     <para>Computes the ITU-R BT.2100 HLG OOTF system gamma by the piecewise definition of Table 5 Note 5f.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         常规制作监看范围 <c>400 ≤ L_W ≤ 2000</c>（含端点）内为 <c>γ = 1.2 + 0.42·log10(L_W / 1000)</c>；
    ///         范围之外（<c>L_W &lt; 400</c> 或 <c>L_W &gt; 2000</c>）使用扩展式 <c>γ = 1.2·κ^log2(L_W / 1000)</c>，<c>κ = 1.111</c>。
    ///         两式在边界处并不精确连续，这是标准自身的定义，不做连续化处理；标准允许舍入到三位有效数字，这里保持全精度不舍入。
    ///         两式对任意有限正的 L_W 都有定义，不存在定义域外的区间；L_W ≤ 0 或非有限值属于非法参数。
    ///     </para>
    ///     <para>
    ///         Within the usual production monitoring range <c>400 ≤ L_W ≤ 2000</c> (endpoints included) the value is
    ///         <c>γ = 1.2 + 0.42·log10(L_W / 1000)</c>; outside that range (<c>L_W &lt; 400</c> or <c>L_W &gt; 2000</c>) the extended
    ///         formula <c>γ = 1.2·κ^log2(L_W / 1000)</c> with <c>κ = 1.111</c> applies. The two formulas are not exactly continuous
    ///         at the boundaries; this is the standard's own definition and is not smoothed. The standard permits rounding to three
    ///         significant digits; full precision is kept without rounding. Both formulas are defined for every finite positive L_W,
    ///         so there is no out-of-domain interval; L_W ≤ 0 or non-finite values are invalid arguments.
    ///     </para>
    /// </remarks>
    /// <param name="peakNits">
    ///     <para>HLG 显示峰值亮度 L_W（nits），必须为有限正数；<c>1000</c> nits 时 γ 恰为 <c>1.2</c>。</para>
    ///     <para>HLG display peak luminance L_W in nits; must be finite and positive, yielding exactly γ = <c>1.2</c> at <c>1000</c> nits.</para>
    /// </param>
    /// <returns>
    ///     <para>系统伽马 γ。</para>
    ///     <para>The system gamma γ.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="peakNits" /> 不是有限正数。</para>
    ///     <para><paramref name="peakNits" /> is not a finite positive value.</para>
    /// </exception>
    public static float HlgSystemGamma(float peakNits)
    {
        ValidatePositive(nameof(peakNits), peakNits);
        return (float)HlgSystemGammaCore(peakNits);
    }

    /// <summary>
    ///     <para>按 ITU-R BT.2100 HLG OOTF 将场景线性 RGB 转换为绝对显示亮度。</para>
    ///     <para>Converts scene linear RGB into absolute display luminance using the ITU-R BT.2100 HLG OOTF.</para>
    /// </summary>
    /// <param name="sceneLinearRgb">
    ///     <para>HLG 逆 OETF 之后的场景线性 RGB 分量。</para>
    ///     <para>Scene linear RGB components produced by the HLG inverse OETF.</para>
    /// </param>
    /// <param name="peakNits">
    ///     <para>HLG 显示峰值亮度 L_W（nits），必须为有限正数；系统伽马由其计算。</para>
    ///     <para>HLG display peak luminance L_W in nits; must be finite and positive, and determines the system gamma.</para>
    /// </param>
    /// <returns>
    ///     <para>绝对线性亮度 RGB（nits）：BT.2020 亮度 Y_S 不大于 <c>0</c> 时为黑，否则为 <c>L_W · Y_S^(γ−1) · (R_S, G_S, B_S)</c>。</para>
    ///     <para>Absolute linear RGB luminance in nits: black when the BT.2020 luminance Y_S is not above <c>0</c>, otherwise <c>L_W · Y_S^(γ−1) · (R_S, G_S, B_S)</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="peakNits" /> 不是有限正数。</para>
    ///     <para><paramref name="peakNits" /> is not a finite positive value.</para>
    /// </exception>
    public static Vector3 HlgOotf(Vector3 sceneLinearRgb, float peakNits)
    {
        ValidatePositive(nameof(peakNits), peakNits);

        double r = sceneLinearRgb.X;
        double g = sceneLinearRgb.Y;
        double b = sceneLinearRgb.Z;
        double y = 0.2627 * r + 0.6780 * g + 0.0593 * b;
        if (y <= 0.0) return Vector3.Zero;

        double gain = peakNits * Math.Pow(y, HlgSystemGammaCore(peakNits) - 1.0);
        return new Vector3((float)(gain * r), (float)(gain * g), (float)(gain * b));
    }

    /// <summary>
    ///     <para>按 ITU-R BT.2390 计算滚降膝点 <c>KS = 1.5 · maxLum − 0.5</c>，不作钳制。</para>
    ///     <para>Computes the roll-off knee start <c>KS = 1.5 · maxLum − 0.5</c> following ITU-R BT.2390, without clamping.</para>
    /// </summary>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间后的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    /// <returns>
    ///     <para>归一化 PQ 域的膝点 KS。<c>maxLum &lt; 1/3</c> 时为负，此时整个源区间 <c>[0, 1]</c> 都落在滚降段内，滚降仍单调且不超过 maxLum，不需要也不应把 KS 钳到 <c>0</c>。</para>
    ///     <para>Knee start KS in the normalized PQ domain. It is negative when <c>maxLum &lt; 1/3</c>, in which case the whole source interval <c>[0, 1]</c> lies in the roll-off segment, which stays monotonic and never exceeds maxLum; KS neither needs nor should be clamped to <c>0</c>.</para>
    /// </returns>
    public static float Bt2390KneeStart(float normalizedTargetMax) => (float)Bt2390KneeStartCore(normalizedTargetMax);

    /// <summary>
    ///     <para>在归一化 PQ 域应用 ITU-R BT.2390 分段三次 Hermite 样条滚降。</para>
    ///     <para>Applies the piecewise ITU-R BT.2390 cubic Hermite spline roll-off in the normalized PQ domain.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         输入不高于膝点时原样输出，膝点以上以三次 Hermite 样条平滑压至目标最大亮度，
    ///         两端斜率分别为 1 与 0，保证膝点处数值与一阶导数连续；不含黑电平调节。
    ///         膝点取标准的 <c>KS = 1.5 · maxLum − 0.5</c>（无论正负）时，滚降段等价于 <c>maxLum + 0.5 · (1 − maxLum) · (T − 1)³</c>，
    ///         对 <c>T</c> 的导数 <c>1.5 · (1 − maxLum) · (T − 1)²</c> 恒非负，因此对 <c>maxLum ∈ [0, 1]</c> 单调不减并恰好止于 maxLum。
    ///     </para>
    ///     <para>
    ///         Inputs at or below the knee pass through unchanged; above the knee a cubic Hermite spline eases toward the target maximum
    ///         with end slopes of 1 and 0, keeping the value and first derivative continuous at the knee. Black-level lift is not included.
    ///         With the standard knee <c>KS = 1.5 · maxLum − 0.5</c> (of either sign) the roll-off segment equals
    ///         <c>maxLum + 0.5 · (1 − maxLum) · (T − 1)³</c>, whose derivative in <c>T</c>, <c>1.5 · (1 − maxLum) · (T − 1)²</c>, is never negative,
    ///         so for <c>maxLum ∈ [0, 1]</c> it is non-decreasing and ends exactly at maxLum.
    ///     </para>
    /// </remarks>
    /// <param name="normalizedSourcePq">
    ///     <para>归一化到源 PQ 区间的输入 E1（源黑电平为 0、源峰值为 1）。</para>
    ///     <para>Input E1 normalized to the source PQ interval (source black at 0 and source peak at 1).</para>
    /// </param>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的膝点 KS，由 <see cref="Bt2390KneeStart" /> 计算。</para>
    ///     <para>Knee start KS in the normalized PQ domain, computed by <see cref="Bt2390KneeStart" />.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    /// <returns>
    ///     <para>滚降后的归一化 PQ 值 E2；输入不小于 <c>1</c> 时恰为 maxLum。</para>
    ///     <para>Rolled-off normalized PQ value E2; exactly maxLum when the input is not below <c>1</c>.</para>
    /// </returns>
    public static float ApplyBt2390RollOff(float normalizedSourcePq, float kneeStart, float normalizedTargetMax) =>
        (float)Bt2390RollOffCore(normalizedSourcePq, kneeStart, normalizedTargetMax);

    /// <summary>
    ///     <para>对单一亮度分量执行完整的 ITU-R BT.2390 PQ 域 EETF：源峰值不高于目标峰值时原样透传，否则经膝点与三次 Hermite 样条滚降压入目标范围。</para>
    ///     <para>Applies the complete ITU-R BT.2390 PQ-domain EETF to a single luminance component: passes through unchanged when the source peak does not exceed the target peak, otherwise rolls highlights into the target range through the knee and cubic Hermite spline.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         膝点 <c>KS = 1.5 · maxLum − 0.5</c> 不钳制。膝点以下的暗部与中灰在 PQ 感知域严格 1:1 保真；
    ///         <c>KS &lt; 0</c>（<c>maxLum &lt; 1/3</c>，即目标峰值的 PQ 码值不足源区间的三分之一）时整个源区间都在滚降段内，
    ///         曲线平滑升到目标峰值而没有平台。滚降全程单调不减，目标黑电平不高于源黑电平时输出不超过目标峰值。
    ///     </para>
    ///     <para>
    ///         目标黑电平高于源黑电平时（<c>minLum &gt; 0</c>）先把滚降结果钳到 <c>[0, 1]</c>，再按 <c>minLum · (1 − E2)^4</c> 抬升黑位，
    ///         低于源黑位的输入落在目标黑电平上。<c>minLum &gt; 1/4</c> 时该式在黑位附近非单调，此处以 <c>minLum</c> 为下限保证单调，
    ///         这是对标准公式在退化区间的单调性保障；<c>minLum ≤ 1/4</c> 时与标准式逐值一致。抬升会使高光略高于目标峰值，属于标准行为。
    ///     </para>
    ///     <para>
    ///         以上单调性、连续性与上限保证以 <c>0 ≤ L_B &lt; L_W</c>、<c>0 ≤ L_min &lt; L_max</c> 且 <c>L_max ≥ L_B</c> 为前提。
    ///     </para>
    ///     <para>
    ///         The knee <c>KS = 1.5 · maxLum − 0.5</c> is not clamped. Shadows and midtones below the knee stay strictly 1:1 in the perceptually uniform PQ domain;
    ///         when <c>KS &lt; 0</c> (<c>maxLum &lt; 1/3</c>, i.e. the PQ code of the target peak spans less than a third of the source interval) the whole
    ///         source interval lies in the roll-off segment and the curve rises smoothly to the target peak without a plateau.
    ///         The roll-off is non-decreasing throughout, and the output never exceeds the target peak when the target black level does not exceed the source black level.
    ///     </para>
    ///     <para>
    ///         When the target black level exceeds the source black level (<c>minLum &gt; 0</c>), the rolled-off value is first clamped to <c>[0, 1]</c> and the black
    ///         level is then lifted by <c>minLum · (1 − E2)^4</c>, so inputs below the source black land on the target black level.
    ///         For <c>minLum &gt; 1/4</c> that formula is non-monotonic near black; flooring the result at <c>minLum</c> restores monotonicity as a guarantee
    ///         for this degenerate interval of the standard formula, and for <c>minLum ≤ 1/4</c> the result equals the standard formula value by value.
    ///         The lift makes highlights slightly exceed the target peak, which is the standard behaviour.
    ///     </para>
    ///     <para>
    ///         These monotonicity, continuity, and upper-bound guarantees assume <c>0 ≤ L_B &lt; L_W</c>, <c>0 ≤ L_min &lt; L_max</c>, and <c>L_max ≥ L_B</c>.
    ///     </para>
    /// </remarks>
    /// <param name="sourceNits">
    ///     <para>绝对线性源亮度（nits），负值按 <c>0</c> 处理。</para>
    ///     <para>Absolute linear source luminance in nits; negative values are treated as <c>0</c>.</para>
    /// </param>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits），必须为有限正数。</para>
    ///     <para>Source peak luminance L_W in nits; must be finite and positive.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits），必须为有限正数。</para>
    ///     <para>Target peak luminance L_max in nits; must be finite and positive.</para>
    /// </param>
    /// <param name="sourceMinNits">
    ///     <para>源黑电平 L_B（nits），默认 <c>0</c>；作为源 PQ 区间的起点参与归一化。</para>
    ///     <para>Source black level L_B in nits, <c>0</c> by default; serves as the start of the source PQ interval for normalization.</para>
    /// </param>
    /// <param name="targetMinNits">
    ///     <para>目标黑电平 L_min（nits），默认 <c>0</c>；高于源黑电平时按 BT.2390 抬升输出黑位。</para>
    ///     <para>Target black level L_min in nits, <c>0</c> by default; the output black level is lifted following BT.2390 when it exceeds the source black level.</para>
    /// </param>
    /// <returns>
    ///     <para>映射后的绝对线性亮度（nits）。</para>
    ///     <para>The mapped absolute linear luminance in nits.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="sourcePeakNits" /> 或 <paramref name="targetPeakNits" /> 不是有限正数，或任一黑电平不是有限非负值。</para>
    ///     <para><paramref name="sourcePeakNits" /> or <paramref name="targetPeakNits" /> is not a finite positive value, or either black level is not finite and non-negative.</para>
    /// </exception>
    public static float ApplyBt2390ToneMap(
        float sourceNits, float sourcePeakNits, float targetPeakNits, float sourceMinNits = 0f, float targetMinNits = 0f)
    {
        ValidatePositive(nameof(sourcePeakNits), sourcePeakNits);
        ValidatePositive(nameof(targetPeakNits), targetPeakNits);
        ValidateNonNegative(nameof(sourceMinNits), sourceMinNits);
        ValidateNonNegative(nameof(targetMinNits), targetMinNits);

        if (sourcePeakNits <= targetPeakNits) return Math.Max(sourceNits, 0f);

        double sourcePqMin = PqOetfCore(sourceMinNits);
        double span = Math.Max(PqOetfCore(sourcePeakNits) - sourcePqMin, 1e-6);
        double normalizedTargetMax = (PqOetfCore(targetPeakNits) - sourcePqMin) / span;
        double normalizedSource = (PqOetfCore(Math.Max(sourceNits, 0f)) - sourcePqMin) / span;

        double rolledOff = Bt2390RollOffCore(normalizedSource, Bt2390KneeStartCore(normalizedTargetMax), normalizedTargetMax);

        double lifted = rolledOff;
        double normalizedTargetMin = (PqOetfCore(targetMinNits) - sourcePqMin) / span;
        if (normalizedTargetMin > 0.0)
        {
            // 目标黑电平高于源黑电平时抬升黑位；先把滚降结果钳到 [0, 1]，否则偶次幂会把低于源黑位的输入反向抬高。
            double capped = Math.Clamp(rolledOff, 0.0, 1.0);

            // minLum > 1/4 时标准抬升式在黑位附近的导数为负，以 minLum 为下限保持单调；minLum ≤ 1/4 时下限不起作用，与标准式逐值一致。
            lifted = Math.Max(capped + normalizedTargetMin * Math.Pow(1.0 - capped, 4.0), normalizedTargetMin);
        }

        return (float)PqEotfCore(lifted * span + sourcePqMin);
    }

    /// <summary>
    ///     <para>按 IEC 61966-2-1 sRGB EOTF 将非线性码值转换为线性光。</para>
    ///     <para>Converts a non-linear code value into linear light using the IEC 61966-2-1 sRGB EOTF.</para>
    /// </summary>
    /// <param name="code">
    ///     <para>非线性 sRGB 码值；不高于 <c>0.04045</c> 时走线性段（负值沿线性段外推为负），不设上界。</para>
    ///     <para>Non-linear sRGB code value; values not above <c>0.04045</c> use the linear segment (negatives extrapolate negative) with no upper clamp.</para>
    /// </param>
    /// <returns>
    ///     <para>线性光分量：码值不高于 <c>0.04045</c> 时为 <c>E' / 12.92</c>，否则为 <c>((E' + 0.055) / 1.055)^2.4</c>。</para>
    ///     <para>Linear-light component: <c>E' / 12.92</c> when the code does not exceed <c>0.04045</c>, otherwise <c>((E' + 0.055) / 1.055)^2.4</c>.</para>
    /// </returns>
    public static float SrgbEotf(float code)
    {
        double value = code;
        return (float)(value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4));
    }

    /// <summary>
    ///     <para>按 IEC 61966-2-1 sRGB OETF 将线性光转换为非线性码值。</para>
    ///     <para>Converts linear light into a non-linear code value using the IEC 61966-2-1 sRGB OETF.</para>
    /// </summary>
    /// <param name="linear">
    ///     <para>线性光分量；不高于 <c>0.0031308</c> 时走线性段（负值沿线性段外推为负），不设上界。</para>
    ///     <para>Linear-light component; values not above <c>0.0031308</c> use the linear segment (negatives extrapolate negative) with no upper clamp.</para>
    /// </param>
    /// <returns>
    ///     <para>非线性 sRGB 码值：线性光不高于 <c>0.0031308</c> 时为 <c>12.92·L</c>，否则为 <c>1.055·L^(1/2.4) − 0.055</c>。</para>
    ///     <para>Non-linear sRGB code value: <c>12.92·L</c> when the linear light does not exceed <c>0.0031308</c>, otherwise <c>1.055·L^(1/2.4) − 0.055</c>.</para>
    /// </returns>
    public static float SrgbOetf(float linear)
    {
        double value = linear;
        return (float)(value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1.0 / 2.4) - 0.055);
    }

    /// <summary>
    ///     <para>按 ITU-R BT.1886（参考黑电平 <c>0</c>）EOTF 将非线性码值转换为线性光。</para>
    ///     <para>Converts a non-linear code value into linear light using the ITU-R BT.1886 EOTF with reference black level <c>0</c>.</para>
    /// </summary>
    /// <param name="code">
    ///     <para>非线性码值；负值按 <c>0</c> 处理，不设上界。</para>
    ///     <para>Non-linear code value; negative values are treated as <c>0</c> with no upper clamp.</para>
    /// </param>
    /// <returns>
    ///     <para>线性光分量 <c>max(E', 0)^2.4</c>。</para>
    ///     <para>The linear-light component <c>max(E', 0)^2.4</c>.</para>
    /// </returns>
    public static float Bt1886Eotf(float code) => (float)Math.Pow(Math.Max(code, 0.0), 2.4);

    /// <summary>
    ///     <para>按 ITU-R BT.1886（参考黑电平 <c>0</c>）OETF 将线性光转换为非线性码值。</para>
    ///     <para>Converts linear light into a non-linear code value using the ITU-R BT.1886 OETF with reference black level <c>0</c>.</para>
    /// </summary>
    /// <param name="linear">
    ///     <para>线性光分量；负值按 <c>0</c> 处理，不设上界。</para>
    ///     <para>Linear-light component; negative values are treated as <c>0</c> with no upper clamp.</para>
    /// </param>
    /// <returns>
    ///     <para>非线性码值 <c>max(L, 0)^(1/2.4)</c>。</para>
    ///     <para>The non-linear code value <c>max(L, 0)^(1/2.4)</c>.</para>
    /// </returns>
    public static float Bt1886Oetf(float linear) => (float)Math.Pow(Math.Max(linear, 0.0), 1.0 / 2.4);

    /// <summary>
    ///     <para>依据 CIE 1931 色度坐标与 D65 白点 <c>(0.3127, 0.3290)</c> 推导源色域线性 RGB 到目标色域线性 RGB 的 3×3 矩阵。</para>
    ///     <para>Derives the 3x3 matrix from source-primaries linear RGB to target-primaries linear RGB from CIE 1931 chromaticities and the D65 white point <c>(0.3127, 0.3290)</c>.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         矩阵在 <see cref="double" /> 精度下由 <c>M_XYZ→目标 · M_源→XYZ</c> 求得后转为 <see cref="float" />；
    ///         源与目标色域相同时直接返回精确单位矩阵，D65 白点 <c>(1, 1, 1)</c> 映射为 <c>(1, 1, 1)</c>。
    ///     </para>
    ///     <para>
    ///         The matrix is derived as <c>M_XYZ→target · M_source→XYZ</c> in <see cref="double" /> precision and narrowed to <see cref="float" />;
    ///         identical source and target primaries yield an exact identity matrix, and the D65 white point <c>(1, 1, 1)</c> maps to <c>(1, 1, 1)</c>.
    ///     </para>
    /// </remarks>
    /// <param name="sourcePrimaries">
    ///     <para>源三原色色域标准。</para>
    ///     <para>Source color primaries standard.</para>
    /// </param>
    /// <param name="targetPrimaries">
    ///     <para>目标三原色色域标准。</para>
    ///     <para>Target color primaries standard.</para>
    /// </param>
    /// <returns>
    ///     <para>矩阵的三个行向量，依次与 <c>(R, G, B)</c> 列向量点乘得到目标线性 RGB。</para>
    ///     <para>The three matrix rows; each is dotted with the <c>(R, G, B)</c> column vector to produce the target linear RGB.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="sourcePrimaries" /> 或 <paramref name="targetPrimaries" /> 不是已定义的有效枚举值。</para>
    ///     <para><paramref name="sourcePrimaries" /> or <paramref name="targetPrimaries" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public static (Vector3 Row0, Vector3 Row1, Vector3 Row2) ComputeGamutMatrix(
        ColorPrimaries sourcePrimaries, ColorPrimaries targetPrimaries)
    {
        (double sourceRx, double sourceRy, double sourceGx, double sourceGy, double sourceBx, double sourceBy) =
            GetPrimariesChromaticities(sourcePrimaries, nameof(sourcePrimaries));
        if (sourcePrimaries == targetPrimaries) return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);

        (double targetRx, double targetRy, double targetGx, double targetGy, double targetBx, double targetBy) =
            GetPrimariesChromaticities(targetPrimaries, nameof(targetPrimaries));

        Span<double> sourceToXyz = stackalloc double[9];
        Span<double> targetToXyz = stackalloc double[9];
        Span<double> xyzToTarget = stackalloc double[9];
        Span<double> result      = stackalloc double[9];

        ComputeRgbToXyzMatrix(sourceRx, sourceRy, sourceGx, sourceGy, sourceBx, sourceBy, sourceToXyz);
        ComputeRgbToXyzMatrix(targetRx, targetRy, targetGx, targetGy, targetBx, targetBy, targetToXyz);
        Invert3x3(targetToXyz, xyzToTarget);
        Multiply3x3(xyzToTarget, sourceToXyz, result);

        return (new Vector3((float)result[0], (float)result[1], (float)result[2]),
                new Vector3((float)result[3], (float)result[4], (float)result[5]),
                new Vector3((float)result[6], (float)result[7], (float)result[8]));
    }

    /// <summary>
    ///     <para>对 BT.709 线性 RGB 执行保亮度去饱和：向灰轴插值消除负分量并压回超 <c>1</c> 分量，全程保持 BT.709 亮度不变。</para>
    ///     <para>Applies luminance-preserving desaturation to BT.709 linear RGB: interpolates toward the gray axis to remove negative components and pull back components above <c>1</c> while keeping the BT.709 luminance constant.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         亮度不大于 <c>0</c> 时输出黑色；亮度本身已达到或超过 <c>1</c>、无法在保持亮度的前提下压回时，退化为钳制。
    ///         相比直接裁切负通道，该方式避免高饱和原色出现色相偏移。
    ///     </para>
    ///     <para>
    ///         Black is returned when the luminance is not above <c>0</c>; when the luminance itself reaches or exceeds <c>1</c> and cannot be preserved,
    ///         the operation degrades to clamping. Compared with hard-clipping negative channels, this avoids hue shifts for saturated primaries.
    ///     </para>
    /// </remarks>
    /// <param name="linearRgb">
    ///     <para>BT.709 线性 RGB 分量，允许含负分量或超过 <c>1</c> 的分量。</para>
    ///     <para>BT.709 linear RGB components; negative components and components above <c>1</c> are permitted.</para>
    /// </param>
    /// <returns>
    ///     <para>全部分量位于 <c>[0, 1]</c> 的去饱和结果，其 BT.709 亮度与输入一致（退化情形除外）。</para>
    ///     <para>The desaturated result with every component in <c>[0, 1]</c>, keeping the BT.709 luminance of the input except in the degraded case.</para>
    /// </returns>
    public static Vector3 ApplyLuminancePreservingDesaturation(Vector3 linearRgb)
    {
        const float Kr = 0.2126f, Kg = 0.7152f, Kb = 0.0722f;

        float luma = Kr * linearRgb.X + Kg * linearRgb.Y + Kb * linearRgb.Z;
        if (luma <= 0f) return Vector3.Zero;

        Vector3 rgb = linearRgb;
        float min = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
        if (min < 0f)
        {
            // 向灰轴 (Y, Y, Y) 插值到最小分量恰好为 0；亮度是分量的线性组合，插值前后保持不变。
            float t = luma / (luma - min);
            rgb = new Vector3(luma + t * (rgb.X - luma), luma + t * (rgb.Y - luma), luma + t * (rgb.Z - luma));
        }

        float max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        if (max > 1f)
        {
            if (luma >= 1f || max <= luma) return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);

            // 消除负分量后最大分量可能被抬过 1，以同样方式把最大分量恰好压到 1。
            float scale = (1f - luma) / (max - luma);
            rgb = new Vector3(luma + scale * (rgb.X - luma), luma + scale * (rgb.Y - luma), luma + scale * (rgb.Z - luma));
        }

        return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
    }

    /// <summary>
    ///     <para>按帧内 HDR 元数据与渲染选项解析 PQ / HLG 源参与色调映射的内容峰值亮度（nits）。</para>
    ///     <para>Resolves the content peak luminance in nits feeding tone mapping for a PQ / HLG source from the frame HDR metadata and the render options.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         优先级：<see cref="VideoRenderOptions.OverrideContentPeakNits" /> 为 <see langword="true" /> 时直接取 <see cref="VideoRenderOptions.PeakNits" />；
    ///         否则依次取大于 <c>0</c> 的 MaxCLL、大于 <c>0</c> 的母版最大亮度，均缺失时回退到 <see cref="VideoRenderOptions.PeakNits" />；
    ///         <see cref="VideoRenderOptions.PeakNits" /> 非正时（如 <c>default</c> 实例）视为未设置，按默认的 <c>1000</c> nits 处理；
    ///         最终钳制到 <c>[100, 10000]</c>。该值只作为 BT.2390 滚降的源峰值，HLG 的 OOTF 不使用它。
    ///     </para>
    ///     <para>
    ///         Priority: <see cref="VideoRenderOptions.PeakNits" /> is used directly when <see cref="VideoRenderOptions.OverrideContentPeakNits" /> is <see langword="true" />;
    ///         otherwise the first positive value among MaxCLL and mastering maximum luminance is used, falling back to <see cref="VideoRenderOptions.PeakNits" />;
    ///         a non-positive <see cref="VideoRenderOptions.PeakNits" /> (as in a <c>default</c> instance) counts as unset and is treated as the default <c>1000</c> nits;
    ///         the result is clamped to <c>[100, 10000]</c>. It is only the source peak of the BT.2390 roll-off; the HLG OOTF does not use it.
    ///     </para>
    /// </remarks>
    /// <param name="frame">
    ///     <para>提供 HDR 元数据的帧描述符。</para>
    ///     <para>Frame descriptor supplying the HDR metadata.</para>
    /// </param>
    /// <param name="options">
    ///     <para>提供回退峰值与覆盖开关的渲染选项。</para>
    ///     <para>Render options supplying the fallback peak and the override switch.</para>
    /// </param>
    /// <returns>
    ///     <para>钳制到 <c>[100, 10000]</c> 的内容峰值亮度（nits）。</para>
    ///     <para>The content peak luminance in nits, clamped to <c>[100, 10000]</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>渲染选项不合法，或帧内 <see cref="HdrMetadata" /> 不满足 <see cref="HdrMetadata.Validate" /> 的约束。</para>
    ///     <para>The render options are invalid, or the frame <see cref="HdrMetadata" /> violates the constraints of <see cref="HdrMetadata.Validate" />.</para>
    /// </exception>
    public static float ResolveSourcePeakNits(VideoFrameDescriptor frame, VideoRenderOptions options)
    {
        options.Validate();
        frame.HdrMetadata.Validate();

        float optionPeak = options.PeakNits > 0f ? options.PeakNits : VideoRenderOptions.Default.PeakNits;
        float peak;
        if (options.OverrideContentPeakNits) peak = optionPeak;
        else if (frame.HdrMetadata.MaxContentLightLevel > 0f) peak = frame.HdrMetadata.MaxContentLightLevel;
        else if (frame.HdrMetadata.MasteringDisplayMaxLuminance > 0f) peak = frame.HdrMetadata.MasteringDisplayMaxLuminance;
        else peak = optionPeak;

        return Math.Clamp(peak, 100f, 10000f);
    }

    /// <summary>
    ///     <para>根据帧描述符与渲染选项预计算 HDR 转 SDR 色调映射阶段参数。</para>
    ///     <para>Precomputes the HDR-to-SDR tone mapping stage parameters from a frame descriptor and render options.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         PQ / HLG 源的内容峰值取 <see cref="ResolveSourcePeakNits" />；SDR 源的参考白与目标峰值一一对应，
    ///         取 <see cref="VideoRenderOptions.TargetNits" />，仅跨色域或传输函数时灰阶不会被滚降改变。
    ///         HLG OOTF 的参考显示峰值与内容峰值独立解析：覆盖开关开启时取 <see cref="VideoRenderOptions.PeakNits" />，
    ///         否则取帧内大于 <c>0</c> 的母版最大亮度，均缺失时回退到 <see cref="VideoRenderOptions.PeakNits" />，不读取 MaxCLL；系统伽马只由它计算。
    ///         全零实例 <c>default</c> 的各字段均表示未设置，就色调映射参数而言在使用期等价于
    ///         <c>new VideoRenderOptions { ScalingFilter = ScalingFilter.Bilinear }</c>：PQ / HLG 源启用 BT.2390 滚降并按 <c>1000 -> 203</c> nits、sRGB 目标处理，
    ///         BT.709 + sRGB 源仍为直通。绕过校验的非法输入若峰值为非正，同样按未设置分别回退到 <c>1000</c> 与 <c>203</c> nits。
    ///         源与目标的色域及传输函数完全一致时 <see cref="HdrToneMapParameters.NeedsPass" /> 为 <see langword="false" />。
    ///         计算为纯值类型且零堆分配，可在每帧渲染热路径调用。
    ///     </para>
    ///     <para>
    ///         PQ / HLG sources take their content peak from <see cref="ResolveSourcePeakNits" />; SDR sources map reference white one-to-one onto
    ///         <see cref="VideoRenderOptions.TargetNits" />, so a primaries- or transfer-only conversion never alters the gray ramp through roll-off.
    ///         The HLG OOTF reference display peak is resolved independently of the content peak: <see cref="VideoRenderOptions.PeakNits" /> when the override switch is on,
    ///         otherwise the positive mastering maximum luminance from the frame, falling back to <see cref="VideoRenderOptions.PeakNits" />; MaxCLL is never read,
    ///         and the system gamma is derived from it alone. Every field of the all-zero <c>default</c> instance means unset, which at use time, as far as tone mapping parameters go, is equivalent to
    ///         <c>new VideoRenderOptions { ScalingFilter = ScalingFilter.Bilinear }</c>: PQ / HLG sources get the BT.2390 roll-off at <c>1000 -> 203</c> nits
    ///         with an sRGB target, while BT.709 + sRGB sources stay pass-through. An invalid input that bypasses validation and carries a non-positive
    ///         peak likewise counts as unset and falls back to <c>1000</c> and <c>203</c> nits respectively.
    ///         <see cref="HdrToneMapParameters.NeedsPass" /> is <see langword="false" /> when source and target share the same primaries and transfer function.
    ///         The computation is pure value-type arithmetic with zero heap allocation and is safe to call on the per-frame rendering hot path.
    ///     </para>
    /// </remarks>
    /// <param name="frame">
    ///     <para>提供传输函数、色域与 HDR 元数据的帧描述符。</para>
    ///     <para>Frame descriptor supplying the transfer function, primaries, and HDR metadata.</para>
    /// </param>
    /// <param name="options">
    ///     <para>提供峰值亮度、目标传输函数与色调映射开关的渲染选项。</para>
    ///     <para>Render options supplying the peak luminance, target transfer function, and tone mapping switch.</para>
    /// </param>
    /// <returns>
    ///     <para>色调映射阶段参数；源与目标黑电平均为 <c>0</c>，色域矩阵把源色域线性 RGB 映射到 BT.709。</para>
    ///     <para>The tone mapping stage parameters; both black levels are <c>0</c> and the gamut matrix maps source-primaries linear RGB to BT.709.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符或渲染选项未通过各自的 <c>Validate</c> 校验。</para>
    ///     <para>The frame descriptor or the render options fail their respective <c>Validate</c> checks.</para>
    /// </exception>
    public static HdrToneMapParameters ComputeHdrToneMapParameters(VideoFrameDescriptor frame, VideoRenderOptions options)
    {
        frame.Validate();
        options.Validate();

        // 就色调映射参数而言，全零实例的各字段一律表示"未设置"，使用期取推荐默认值：等价于只保留 Bilinear 缩放的推荐选项，
        // 因此 PQ / HLG 源启用 BT.2390 且为 1000 -> 203 nits，BT.709 + sRGB 源仍为直通。
        if (options == default)
            options = new VideoRenderOptions { ScalingFilter = ScalingFilter.Bilinear };

        // 绕过 Validate 的非法输入以非正峰值表示未设置：回退到推荐值，避免后续按目标峰值归一化时除零。
        float targetPeakNits = options.TargetNits > 0f ? options.TargetNits : VideoRenderOptions.Default.TargetNits;

        // SDR 源的参考白与目标峰值一一对应，仅跨色域或传输函数时灰阶不因 PeakNits 被滚降改变。
        bool isHdrSource = frame.TransferFunction is TransferFunction.Pq or TransferFunction.Hlg;
        float sourcePeakNits = isHdrSource ? ResolveSourcePeakNits(frame, options) : targetPeakNits;
        float hlgReferencePeakNits = ResolveHlgReferencePeakNits(frame.HdrMetadata, options);
        float hlgSystemGamma = frame.TransferFunction == TransferFunction.Hlg ? HlgSystemGamma(hlgReferencePeakNits) : 1f;

        bool needsPass = frame.TransferFunction != options.TargetTransfer ||
                         frame.ColorPrimaries != ColorPrimaries.Bt709;

        (Vector3 row0, Vector3 row1, Vector3 row2) = ComputeGamutMatrix(frame.ColorPrimaries, ColorPrimaries.Bt709);

        return new HdrToneMapParameters(needsPass,
                                        frame.TransferFunction,
                                        options.TargetTransfer,
                                        sourcePeakNits,
                                        targetPeakNits,
                                        0f,
                                        0f,
                                        hlgSystemGamma,
                                        options.ToneMappingEnabled,
                                        row0,
                                        row1,
                                        row2,
                                        hlgReferencePeakNits);
    }

    // HLG OOTF 的参考显示峰值与内容峰值相互独立：覆盖开关优先，其次取母版最大亮度，均缺失时回退 PeakNits；不读取 MaxCLL。
    private static float ResolveHlgReferencePeakNits(HdrMetadata metadata, VideoRenderOptions options)
    {
        float optionPeak = options.PeakNits > 0f ? options.PeakNits : VideoRenderOptions.Default.PeakNits;
        float peak = !options.OverrideContentPeakNits && metadata.MasteringDisplayMaxLuminance > 0f
            ? metadata.MasteringDisplayMaxLuminance
            : optionPeak;

        return Math.Clamp(peak, 100f, 10000f);
    }

    /// <summary>
    ///     <para>对源色域的绝对线性 RGB 亮度（nits）应用保色相 maxRGB 色调映射，跨色域时再做色域矩阵与保亮度去饱和，得到 BT.709 归一化线性 RGB。</para>
    ///     <para>Applies hue-preserving maxRGB tone mapping to source-primaries absolute linear RGB in nits, followed by the gamut matrix and luminance-preserving desaturation only when crossing gamuts, yielding normalized BT.709 linear RGB.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         取三通道最大值 M 经 BT.2390 EETF（<see cref="HdrToneMapParameters.ToneMappingEnabled" /> 为 <see langword="false" /> 时保持 M 不变）
    ///         得到输出亮度后，按同一比例缩放三个通道并除以目标峰值。源与目标原色相同（色域矩阵为精确单位矩阵）时不做任何色域类去饱和：
    ///         关闭滚降即按目标峰值归一化后逐通道硬裁切到 <c>[0, 1]</c>，开启滚降时 maxRGB 等比缩放的结果本身已落在 <c>[0, 1]</c>。
    ///         跨色域时随后乘色域矩阵并做保亮度去饱和。输入负分量按 <c>0</c> 处理，三通道最大值不大于 <c>1e-6</c> 时输出黑色。
    ///     </para>
    ///     <para>
    ///         The maximum channel M is mapped through the BT.2390 EETF (kept unchanged when <see cref="HdrToneMapParameters.ToneMappingEnabled" /> is <see langword="false" />);
    ///         all three channels are scaled by the same ratio and divided by the target peak. When source and target share the same primaries
    ///         (the gamut matrix is an exact identity) no gamut-style desaturation is applied: with roll-off disabled each channel is hard-clipped
    ///         into <c>[0, 1]</c> after normalization by the target peak, and with roll-off enabled the maxRGB-proportional result already lies within <c>[0, 1]</c>.
    ///         Across gamuts the gamut matrix and luminance-preserving desaturation follow. Negative inputs are treated as <c>0</c>,
    ///         and black is returned when the maximum channel does not exceed <c>1e-6</c>.
    ///     </para>
    /// </remarks>
    /// <param name="linearRgbNits">
    ///     <para>源色域的绝对线性 RGB 亮度（nits）。</para>
    ///     <para>Absolute linear RGB luminance in nits in the source primaries.</para>
    /// </param>
    /// <param name="parameters">
    ///     <para>由 <see cref="ComputeHdrToneMapParameters" /> 预计算的阶段参数。</para>
    ///     <para>Stage parameters precomputed by <see cref="ComputeHdrToneMapParameters" />.</para>
    /// </param>
    /// <returns>
    ///     <para>BT.709 归一化线性 RGB，全部分量位于 <c>[0, 1]</c>。</para>
    ///     <para>Normalized BT.709 linear RGB with every component in <c>[0, 1]</c>.</para>
    /// </returns>
    public static Vector3 ApplyHdrToneMap(Vector3 linearRgbNits, in HdrToneMapParameters parameters)
    {
        Vector3 clamped = Vector3.Max(linearRgbNits, Vector3.Zero);
        float peak = MathF.Max(clamped.X, MathF.Max(clamped.Y, clamped.Z));
        if (peak <= 1e-6f) return Vector3.Zero;

        float mappedPeak = parameters.ToneMappingEnabled
            ? ApplyBt2390ToneMap(peak, parameters.SourcePeakNits, parameters.TargetPeakNits, parameters.SourceMinNits, parameters.TargetMinNits)
            : peak;

        // 三通道按同一比例缩放后再除以目标峰值归一化，缩放系数对暗部与高光一致。
        Vector3 normalized = clamped * (mappedPeak / (peak * parameters.TargetPeakNits));

        // 源与目标原色相同（色域矩阵为精确单位矩阵）时不做色域类去饱和：关闭滚降即逐通道硬裁切，开启滚降时 maxRGB 等比缩放的结果已落在 [0, 1]。
        if (parameters.GamutRow0 == Vector3.UnitX && parameters.GamutRow1 == Vector3.UnitY && parameters.GamutRow2 == Vector3.UnitZ)
            return Vector3.Clamp(normalized, Vector3.Zero, Vector3.One);

        Vector3 inTargetGamut = new(Vector3.Dot(parameters.GamutRow0, normalized),
                                    Vector3.Dot(parameters.GamutRow1, normalized),
                                    Vector3.Dot(parameters.GamutRow2, normalized));

        return ApplyLuminancePreservingDesaturation(inTargetGamut);
    }

    /// <summary>
    ///     <para>对源色域的非线性 R'G'B' 执行完整的 HDR 转 SDR 参考管线：逆传输函数、色调映射、色域映射与目标 OETF。</para>
    ///     <para>Runs the complete HDR-to-SDR reference pipeline on source-primaries non-linear R'G'B': inverse transfer function, tone mapping, gamut mapping, and target OETF.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         PQ 源经 PQ EOTF、HLG 源经逆 OETF 与 OOTF（显示峰值取 <see cref="HdrToneMapParameters.HlgReferencePeakNits" />）、
    ///         SDR 源按目标峰值缩放后得到绝对线性亮度，随后交给 <see cref="ApplyHdrToneMap" />，最后按目标传输函数编码；
    ///         该函数是 GPU 色调映射着色器的逐项 CPU 参考实现。
    ///     </para>
    ///     <para>
    ///         PQ sources are decoded by the PQ EOTF, HLG sources by the inverse OETF followed by the OOTF (display peak taken from
    ///         <see cref="HdrToneMapParameters.HlgReferencePeakNits" />), and SDR sources by scaling with the target peak into absolute linear luminance;
    ///         <see cref="ApplyHdrToneMap" /> follows and the result is encoded with the target transfer function.
    ///         This function is the per-step CPU reference for the GPU tone mapping shader.
    ///     </para>
    /// </remarks>
    /// <param name="sourceNonLinearRgb">
    ///     <para>按源传输函数与源色域编码的非线性 R'G'B'，允许略超 <c>[0, 1]</c>。</para>
    ///     <para>Non-linear R'G'B' encoded with the source transfer function in the source primaries; slightly exceeding <c>[0, 1]</c> is permitted.</para>
    /// </param>
    /// <param name="parameters">
    ///     <para>由 <see cref="ComputeHdrToneMapParameters" /> 预计算的阶段参数。</para>
    ///     <para>Stage parameters precomputed by <see cref="ComputeHdrToneMapParameters" />.</para>
    /// </param>
    /// <returns>
    ///     <para>按目标传输函数编码的 BT.709 非线性 RGB，全部分量位于 <c>[0, 1]</c>。</para>
    ///     <para>BT.709 non-linear RGB encoded with the target transfer function, with every component in <c>[0, 1]</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="HdrToneMapParameters.SourceTransfer" /> 或 <see cref="HdrToneMapParameters.TargetTransfer" /> 不是已定义的有效枚举值。</para>
    ///     <para><see cref="HdrToneMapParameters.SourceTransfer" /> or <see cref="HdrToneMapParameters.TargetTransfer" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public static Vector3 TransformHdrToSdr(Vector3 sourceNonLinearRgb, in HdrToneMapParameters parameters)
    {
        Vector3 linearNits = DecodeToLinearNits(sourceNonLinearRgb, in parameters);
        Vector3 linear709 = ApplyHdrToneMap(linearNits, in parameters);
        return EncodeTargetTransfer(linear709, parameters.TargetTransfer);
    }

    /// <summary>
    ///     <para>按保持源宽高比居中适配规则计算归一化内容矩形（Letterbox 或 Pillarbox）。</para>
    ///     <para>Computes the aspect-preserving centered normalized content rectangle (letterbox or pillarbox).</para>
    /// </summary>
    /// <param name="srcWidth">
    ///     <para>源图像像素宽度，必须大于 0。</para>
    ///     <para>Source image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="srcHeight">
    ///     <para>源图像像素高度，必须大于 0。</para>
    ///     <para>Source image height in pixels; must be positive.</para>
    /// </param>
    /// <param name="dstWidth">
    ///     <para>目标视口像素宽度，必须大于 0。</para>
    ///     <para>Destination viewport width in pixels; must be positive.</para>
    /// </param>
    /// <param name="dstHeight">
    ///     <para>目标视口像素高度，必须大于 0。</para>
    ///     <para>Destination viewport height in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>以 <c>(minX, minY, maxX, maxY)</c> 表示的归一化目标内容矩形，分量位于 <c>[0, 1]</c>。</para>
    ///     <para>Normalized destination content rectangle <c>(minX, minY, maxX, maxY)</c> with components in <c>[0, 1]</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>任一尺寸参数小于或等于 0。</para>
    ///     <para>Any dimension parameter is less than or equal to zero.</para>
    /// </exception>
    public static Vector4 ComputeLetterboxRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstHeight);

        double srcAspect = (double)srcWidth / srcHeight;
        double dstAspect = (double)dstWidth / dstHeight;

        if (Math.Abs(srcAspect - dstAspect) <= 1e-6) return new Vector4(0f, 0f, 1f, 1f);

        if (srcAspect > dstAspect)
        {
            float padY = (float)(0.5 * (1.0 - dstAspect / srcAspect));
            return new Vector4(0f, padY, 1f, 1f - padY);
        }

        float padX = (float)(0.5 * (1.0 - srcAspect / dstAspect));
        return new Vector4(padX, 0f, 1f - padX, 1f);
    }

    /// <summary>
    ///     <para>将可能含行尾对齐填充的源平面逐行剥离填充并紧凑复制到目标缓冲区。</para>
    ///     <para>Copies a plane that may contain trailing stride padding into a compact destination buffer row by row.</para>
    /// </summary>
    /// <param name="source">
    ///     <para>源平面只读字节切片，长度至少为 <c>sourceStride * (height - 1) + rowBytes</c>。</para>
    ///     <para>Source plane read-only byte span whose length is at least <c>sourceStride * (height - 1) + rowBytes</c>.</para>
    /// </param>
    /// <param name="sourceStride">
    ///     <para>源平面行步长（字节），必须不小于 <paramref name="rowBytes" />。</para>
    ///     <para>Source plane row stride in bytes; must be at least <paramref name="rowBytes" />.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>目标紧凑缓冲区，长度至少为 <c>rowBytes * height</c>。</para>
    ///     <para>Compact destination buffer whose length is at least <c>rowBytes * height</c>.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行有效像素数据的字节数，必须大于 0。</para>
    ///     <para>Active pixel byte count per row; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>平面有效行数，必须大于 0。</para>
    ///     <para>Active row count of the plane; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="rowBytes" /> 或 <paramref name="height" /> 非正，或 <paramref name="sourceStride" /> 小于 <paramref name="rowBytes" />。</para>
    ///     <para><paramref name="rowBytes" /> or <paramref name="height" /> is non-positive, or <paramref name="sourceStride" /> is less than <paramref name="rowBytes" />.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>源或目标缓冲区长度不足。</para>
    ///     <para>The source or destination buffer is too small.</para>
    /// </exception>
    public static void CopyPlaneCompact(
        ReadOnlySpan<byte> source, int sourceStride, Span<byte> destination, int rowBytes, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceStride, rowBytes);

        long requiredSource = (long)sourceStride * (height - 1) + rowBytes;
        if (source.Length < requiredSource)
            throw new ArgumentException("The source buffer is smaller than the required plane footprint.", nameof(source));

        long requiredDestination = (long)rowBytes * height;
        if (destination.Length < requiredDestination)
            throw new ArgumentException("The destination buffer is smaller than rowBytes * height.", nameof(destination));

        if (sourceStride == rowBytes)
        {
            // 源数据已紧凑排列，直接整块拷贝以减少循环开销。
            source[..checked(rowBytes * height)].CopyTo(destination);
            return;
        }

        // 逐行仅读取有效字节，避免越界访问最后一行之后可能不存在的 padding 区域。
        for (int y = 0; y < height; y++)
            source.Slice(y * sourceStride, rowBytes).CopyTo(destination.Slice(y * rowBytes, rowBytes));
    }

    private static (double Kr, double Kg, double Kb) GetLumaCoefficientsDouble(ColorMatrix matrix) => matrix switch
    {
        ColorMatrix.Bt601  => (0.299, 0.587, 0.114),
        ColorMatrix.Bt709  => (0.2126, 0.7152, 0.0722),
        ColorMatrix.Bt2020 => (0.2627, 0.6780, 0.0593),
        _                  => throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined color matrix."),
    };

    private static void ValidateRangeAndBitDepth(ColorRange range, int bitDepth)
    {
        if (range is not (ColorRange.Limited or ColorRange.Full))
            throw new ArgumentOutOfRangeException(nameof(range), range, "Undefined color range.");

        if (bitDepth is not (8 or 10))
            throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Bit depth must be 8 or 10.");
    }

    private static (double YOff, double YScale, double COff, double CScale) GetRangeNormalizationParameters(ColorRange range, int bitDepth)
    {
        ValidateRangeAndBitDepth(range, bitDepth);

        return (bitDepth, range) switch
        {
            (8, ColorRange.Limited)  => (16.0 / 255.0, 255.0 / 219.0, 128.0 / 255.0, 255.0 / 224.0),
            (8, ColorRange.Full)     => (0.0, 1.0, 128.0 / 255.0, 1.0),
            (10, ColorRange.Limited) => (64.0 / 1023.0, 1023.0 / 876.0, 512.0 / 1023.0, 1023.0 / 896.0),
            (10, ColorRange.Full)    => (0.0, 1.0, 512.0 / 1023.0, 1.0),
            _                        => throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Bit depth must be 8 or 10."),
        };
    }

    private static ushort QuantizeCode(double value, int maxCode)
    {
        int rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return (ushort)Math.Clamp(rounded, 0, maxCode);
    }

    // 传输函数内部以 double 求值，仅在公开边界收窄为 float，避免低亮度端幂运算放大舍入误差。
    private static double PqEotfCore(double pqCode)
    {
        double p = Math.Pow(Math.Clamp(pqCode, 0.0, 1.0), 1.0 / PqM2);
        double numerator = Math.Max(p - PqC1, 0.0);
        double denominator = Math.Max(PqC2 - PqC3 * p, 1e-12);
        return 10000.0 * Math.Pow(numerator / denominator, 1.0 / PqM1);
    }

    private static double PqOetfCore(double nits)
    {
        double y = Math.Pow(Math.Clamp(nits / 10000.0, 0.0, 1.0), PqM1);
        return Math.Pow((PqC1 + PqC2 * y) / (1.0 + PqC3 * y), PqM2);
    }

    // ITU-R BT.2100 表 5 注 5f 的分段系统伽马：400–2000 nits（含端点）为常规制作监看范围，范围之外用扩展式；两式在边界处按标准定义并不连续。
    private static double HlgSystemGammaCore(double peakNits) =>
        peakNits is >= 400.0 and <= 2000.0
            ? 1.2 + 0.42 * Math.Log10(peakNits / 1000.0)
            : 1.2 * Math.Pow(1.111, Math.Log2(peakNits / 1000.0));

    // ITU-R BT.2390 的膝点原式，不钳制：KS 为负时整个源区间都在滚降段内，滚降段等价于 maxLum + 0.5·(1 − maxLum)·(T − 1)³，对任意 maxLum ∈ [0, 1] 单调不减。
    private static double Bt2390KneeStartCore(double normalizedTargetMax) => 1.5 * normalizedTargetMax - 0.5;

    // 先判透传与饱和再除以 (1 − KS)：KS 达到 1 时不会出现除零。
    private static double Bt2390RollOffCore(double normalizedSourcePq, double kneeStart, double normalizedTargetMax)
    {
        if (normalizedSourcePq <= kneeStart) return normalizedSourcePq;
        if (normalizedSourcePq >= 1.0) return normalizedTargetMax;

        double t = (normalizedSourcePq - kneeStart) / (1.0 - kneeStart);
        double t2 = t * t;
        double t3 = t2 * t;

        return (2.0 * t3 - 3.0 * t2 + 1.0) * kneeStart +
               (t3 - 2.0 * t2 + t) * (1.0 - kneeStart) +
               (-2.0 * t3 + 3.0 * t2) * normalizedTargetMax;
    }

    // CIE 1931 三原色色度坐标 (Rx, Ry, Gx, Gy, Bx, By)；paramName 取公开方法的参数名以保持异常一致。
    private static (double Rx, double Ry, double Gx, double Gy, double Bx, double By) GetPrimariesChromaticities(
        ColorPrimaries primaries, string paramName) => primaries switch
    {
        ColorPrimaries.Bt601  => (0.640, 0.330, 0.290, 0.600, 0.150, 0.060),
        ColorPrimaries.Bt709  => (0.640, 0.330, 0.300, 0.600, 0.150, 0.060),
        ColorPrimaries.Bt2020 => (0.708, 0.292, 0.170, 0.797, 0.131, 0.046),
        _                     => throw new ArgumentOutOfRangeException(paramName, primaries, "Undefined color primaries."),
    };

    // 由色度坐标推导 RGB→XYZ：先按 D65 白点解出各原色的缩放配比，再以配比缩放各原色的 XYZ 色度向量；矩阵按行主序写入。
    private static void ComputeRgbToXyzMatrix(
        double rx, double ry, double gx, double gy, double bx, double by, Span<double> matrix)
    {
        double rX = rx / ry, rZ = (1.0 - rx - ry) / ry;
        double gX = gx / gy, gZ = (1.0 - gx - gy) / gy;
        double bX = bx / by, bZ = (1.0 - bx - by) / by;

        Span<double> primaries = stackalloc double[9];
        primaries[0] = rX; primaries[1] = gX; primaries[2] = bX;
        primaries[3] = 1.0; primaries[4] = 1.0; primaries[5] = 1.0;
        primaries[6] = rZ; primaries[7] = gZ; primaries[8] = bZ;

        Span<double> inverse = stackalloc double[9];
        Invert3x3(primaries, inverse);

        double whiteX = D65X / D65Y;
        double whiteZ = (1.0 - D65X - D65Y) / D65Y;

        // [Sr Sg Sb]^T 为逆矩阵与白点 XYZ 列向量的乘积。
        double scaleR = inverse[0] * whiteX + inverse[1] + inverse[2] * whiteZ;
        double scaleG = inverse[3] * whiteX + inverse[4] + inverse[5] * whiteZ;
        double scaleB = inverse[6] * whiteX + inverse[7] + inverse[8] * whiteZ;

        matrix[0] = scaleR * rX; matrix[1] = scaleG * gX; matrix[2] = scaleB * bX;
        matrix[3] = scaleR;       matrix[4] = scaleG;       matrix[5] = scaleB;
        matrix[6] = scaleR * rZ; matrix[7] = scaleG * gZ; matrix[8] = scaleB * bZ;
    }

    // 3×3 矩阵按伴随矩阵除以行列式求逆，输入与输出均为行主序。
    private static void Invert3x3(ReadOnlySpan<double> matrix, Span<double> inverse)
    {
        double a = matrix[0], b = matrix[1], c = matrix[2];
        double d = matrix[3], e = matrix[4], f = matrix[5];
        double g = matrix[6], h = matrix[7], i = matrix[8];

        double cofactorA = e * i - f * h;
        double cofactorB = -(d * i - f * g);
        double cofactorC = d * h - e * g;
        double determinant = a * cofactorA + b * cofactorB + c * cofactorC;
        if (determinant == 0.0 || !double.IsFinite(determinant))
            throw new InvalidOperationException("A singular matrix cannot be inverted.");

        double scale = 1.0 / determinant;
        inverse[0] = cofactorA * scale;
        inverse[1] = -(b * i - c * h) * scale;
        inverse[2] = (b * f - c * e) * scale;
        inverse[3] = cofactorB * scale;
        inverse[4] = (a * i - c * g) * scale;
        inverse[5] = -(a * f - c * d) * scale;
        inverse[6] = cofactorC * scale;
        inverse[7] = -(a * h - b * g) * scale;
        inverse[8] = (a * e - b * d) * scale;
    }

    private static void Multiply3x3(ReadOnlySpan<double> left, ReadOnlySpan<double> right, Span<double> result)
    {
        for (int row = 0; row < 3; row++)
        {
            int offset = row * 3;
            for (int column = 0; column < 3; column++)
                result[offset + column] = left[offset] * right[column] + left[offset + 1] * right[3 + column] + left[offset + 2] * right[6 + column];
        }
    }

    // NaN 不满足比较运算，须先用 IsFinite 拦截。
    private static void ValidatePositive(string paramName, float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be a finite positive number.");
    }

    private static void ValidateNonNegative(string paramName, float value)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be finite and non-negative.");
    }

    private static Vector3 DecodeToLinearNits(Vector3 sourceNonLinearRgb, in HdrToneMapParameters parameters)
    {
        float r = sourceNonLinearRgb.X;
        float g = sourceNonLinearRgb.Y;
        float b = sourceNonLinearRgb.Z;

        switch (parameters.SourceTransfer)
        {
            // SDR 参考白（线性 1.0）与目标峰值一一对应，只做色域与传输函数转换而不改变灰阶。
            case TransferFunction.Srgb:
                return new Vector3(SrgbEotf(r), SrgbEotf(g), SrgbEotf(b)) * parameters.TargetPeakNits;
            case TransferFunction.Bt1886:
                return new Vector3(Bt1886Eotf(r), Bt1886Eotf(g), Bt1886Eotf(b)) * parameters.TargetPeakNits;
            case TransferFunction.Pq:
                return new Vector3(PqEotf(r), PqEotf(g), PqEotf(b));
            case TransferFunction.Hlg:
                return HlgOotf(new Vector3(HlgInverseOetf(r), HlgInverseOetf(g), HlgInverseOetf(b)), parameters.HlgReferencePeakNits);
            default:
                throw new ArgumentOutOfRangeException(nameof(parameters), parameters.SourceTransfer, "Undefined source transfer function.");
        }
    }

    private static Vector3 EncodeTargetTransfer(Vector3 linearRgb, TransferFunction targetTransfer)
    {
        float r = linearRgb.X;
        float g = linearRgb.Y;
        float b = linearRgb.Z;

        return targetTransfer switch
        {
            TransferFunction.Srgb   => new Vector3(SrgbOetf(r), SrgbOetf(g), SrgbOetf(b)),
            TransferFunction.Bt1886 => new Vector3(Bt1886Oetf(r), Bt1886Oetf(g), Bt1886Oetf(b)),
            _                       => throw new ArgumentOutOfRangeException(nameof(targetTransfer), targetTransfer, "Target transfer must be sRGB or BT.1886."),
        };
    }

    // Deband 阶段：空间确定性哈希、源像素坐标空间对称采样几何、三重保边评估与加权融合；CPU 参考与 Deband 着色器逐项一致。

    /// <summary>
    ///     <para>根据渲染选项解析 Deband 阶段参数。</para>
    ///     <para>Resolves the Deband stage parameters from render options.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         判断一律基于传入的原始 <paramref name="options" />，共三种分支：全零实例 <c>default</c> 或 <see cref="VideoRenderOptions.DebandEnabled" />
    ///         关闭时 <see cref="DebandParameters.NeedsPass" /> 为 <see langword="false" />，其余字段填充回退默认值 <c>1 / 0.016f / 16f</c> 且不执行校验；
    ///         开启时先调用 <see cref="VideoRenderOptions.Validate" />，再原样返回已校验的轮数、阈值与半径。
    ///         计算为纯值类型且成功路径零堆分配，可在每帧渲染热路径调用。
    ///     </para>
    ///     <para>
    ///         The decision always uses the original <paramref name="options" /> and has three branches: for the all-zero <c>default</c> instance, or when
    ///         <see cref="VideoRenderOptions.DebandEnabled" /> is off, <see cref="DebandParameters.NeedsPass" /> is <see langword="false" /> and the other fields
    ///         hold the fallback defaults <c>1 / 0.016f / 16f</c> without validation; when enabled, <see cref="VideoRenderOptions.Validate" /> runs first and the
    ///         validated iteration count, threshold, and radius are returned as is.
    ///         The computation is pure value-type arithmetic with zero heap allocation on the success path and is safe to call on the per-frame hot path.
    ///     </para>
    /// </remarks>
    /// <param name="options">
    ///     <para>提供 Deband 开关与参数的渲染选项。</para>
    ///     <para>Render options supplying the Deband switch and parameters.</para>
    /// </param>
    /// <returns>
    ///     <para>Deband 阶段参数；阶段被跳过时 <see cref="DebandParameters.NeedsPass" /> 为 <see langword="false" />。</para>
    ///     <para>The Deband stage parameters; <see cref="DebandParameters.NeedsPass" /> is <see langword="false" /> when the stage is skipped.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="VideoRenderOptions.DebandEnabled" /> 开启且 <paramref name="options" /> 未通过 <see cref="VideoRenderOptions.Validate" /> 校验。</para>
    ///     <para><see cref="VideoRenderOptions.DebandEnabled" /> is on and <paramref name="options" /> fails <see cref="VideoRenderOptions.Validate" />.</para>
    /// </exception>
    public static DebandParameters ComputeDebandParameters(VideoRenderOptions options)
    {
        // 回退默认值只用于填充被跳过的阶段，不校验：全零实例与显式关闭 Deband 的实例行为完全一致。
        if (options == default || !options.DebandEnabled)
            return new DebandParameters(false, 1, 0.016f, 16f);

        options.Validate();
        return new DebandParameters(true, options.DebandIterations, options.DebandThreshold, options.DebandRange);
    }

    /// <summary>
    ///     <para>计算 PCG-RXS-M-XS-32 确定性整数哈希，为 Deband 采样位置提供不依赖三角函数精度的伪随机数。</para>
    ///     <para>Computes the PCG-RXS-M-XS-32 deterministic integer hash that supplies the Deband sample positions with pseudo-random numbers independent of trigonometric precision.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         算法取自 M. E. O'Neill 的公开描述（Jarzynski &amp; Olano, JCGT 2020），全部乘加按模 2^32 回绕且不检查溢出，与 GLSL <c>uint</c> 运算逐位一致。
    ///         返回值的低 24 位除以 2^24 得到可在 <c>float</c> 中无舍入误差表示的 <c>[0, 1)</c> 均匀随机数。
    ///     </para>
    ///     <para>
    ///         The algorithm follows M. E. O'Neill's published description (Jarzynski &amp; Olano, JCGT 2020); every multiply and add wraps modulo 2^32 without
    ///         overflow checking, bit-identical to GLSL <c>uint</c> arithmetic. The low 24 bits of the result divided by 2^24 give a uniform <c>[0, 1)</c> random
    ///         number that a <c>float</c> represents without rounding error.
    ///     </para>
    /// </remarks>
    /// <param name="value">
    ///     <para>参与哈希的 32 位无符号整数。</para>
    ///     <para>The 32-bit unsigned integer to hash.</para>
    /// </param>
    /// <returns>
    ///     <para>32 位无符号哈希值。</para>
    ///     <para>The 32-bit unsigned hash value.</para>
    /// </returns>
    public static uint PcgHash(uint value)
    {
        unchecked
        {
            uint state = value * 747796405u + 2891336453u;
            uint word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
            return (word >> 22) ^ word;
        }
    }

    /// <summary>
    ///     <para>按源像素坐标与轮次索引计算单轮 Deband 采样的空间确定性哈希。</para>
    ///     <para>Computes the spatially deterministic hash of one Deband sampling iteration from the source pixel coordinates and the iteration index.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         哈希只取决于 <c>(x, y, iteration, seed)</c> 而与帧序号无关：默认种子 <c>0</c> 下静态帧的采样位置逐帧不变，不产生随时间蠕动的噪点。
    ///         随机数按 <c>uR = (h0 &amp; 0x00FFFFFF) / 2^24</c> 与 <c>uTheta = (PcgHash(h0 ^ 0x9E3779B9) &amp; 0x00FFFFFF) / 2^24</c> 取出。
    ///     </para>
    ///     <para>
    ///         The hash depends only on <c>(x, y, iteration, seed)</c> and never on the frame counter: with the default seed <c>0</c> the sample positions of a
    ///         static frame stay identical from frame to frame, so no temporally crawling noise appears. The random numbers are taken as
    ///         <c>uR = (h0 &amp; 0x00FFFFFF) / 2^24</c> and <c>uTheta = (PcgHash(h0 ^ 0x9E3779B9) &amp; 0x00FFFFFF) / 2^24</c>.
    ///     </para>
    /// </remarks>
    /// <param name="x">
    ///     <para>像素列索引。</para>
    ///     <para>Pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引。</para>
    ///     <para>Pixel row index.</para>
    /// </param>
    /// <param name="iteration">
    ///     <para>0 基轮次索引。</para>
    ///     <para>Zero-based iteration index.</para>
    /// </param>
    /// <param name="seed">
    ///     <para>空间哈希种子。</para>
    ///     <para>Spatial hash seed.</para>
    /// </param>
    /// <returns>
    ///     <para>本轮的 32 位无符号哈希值 <c>h0</c>。</para>
    ///     <para>The 32-bit unsigned hash value <c>h0</c> of this iteration.</para>
    /// </returns>
    public static uint ComputeDebandIterationHash(int x, int y, int iteration, uint seed)
    {
        unchecked
        {
            return PcgHash((uint)x + PcgHash((uint)y + PcgHash((uint)iteration * 1664525u + seed)));
        }
    }

    /// <summary>
    ///     <para>由两个均匀随机数计算一轮 Deband 采样的正交对称偏移向量（源像素坐标空间）。</para>
    ///     <para>Computes the orthogonal symmetric offset vectors of one Deband sampling iteration in source pixel coordinates from two uniform random numbers.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         半径按面积均匀的圆盘分布取 <c>r = max(1, sqrt(uR) * maxRadius)</c>，角度取 <c>theta = uTheta * (PI / 2)</c>；
    ///         <paramref name="delta1Px" /> 为 <c>(r * cos(theta), r * sin(theta))</c>，<paramref name="delta2Px" /> 为 <c>(-r * sin(theta), r * cos(theta))</c>，
    ///         两者正交且等长（点积与模长差在 <c>float</c> 中精确为 0），模长为 <c>r</c>；<c>float</c> 三角函数的舍入使模长偏离
    ///         <c>[1, maxRadius]</c> 边界不超过 1e-7，按区间断言时需自带容差。
    ///     </para>
    ///     <para>
    ///         The radius follows the area-uniform disk distribution as <c>r = max(1, sqrt(uR) * maxRadius)</c> and the angle is <c>theta = uTheta * (PI / 2)</c>;
    ///         <paramref name="delta1Px" /> is <c>(r * cos(theta), r * sin(theta))</c> and <paramref name="delta2Px" /> is <c>(-r * sin(theta), r * cos(theta))</c>,
    ///         orthogonal and of equal length (the dot product and the length difference are exactly 0 in <c>float</c>) with magnitude <c>r</c>;
    ///         rounding of the <c>float</c> trigonometric functions keeps the magnitude within 1e-7 of the <c>[1, maxRadius]</c> bounds,
    ///         so callers asserting that interval must allow a tolerance.
    ///     </para>
    /// </remarks>
    /// <param name="uR">
    ///     <para>面积均匀圆盘半径的均匀随机数，位于 <c>[0, 1)</c>。</para>
    ///     <para>Uniform random number in <c>[0, 1)</c> for the area-uniform disk radius.</para>
    /// </param>
    /// <param name="uTheta">
    ///     <para>旋转角的均匀随机数，位于 <c>[0, 1)</c>，映射到 <c>[0, PI / 2)</c>。</para>
    ///     <para>Uniform random number in <c>[0, 1)</c> for the rotation angle, mapped onto <c>[0, PI / 2)</c>.</para>
    /// </param>
    /// <param name="maxRadius">
    ///     <para>本轮最大采样半径（源像素单位），即 <see cref="DebandParameters.Range" /> * (轮次 + 1)。</para>
    ///     <para>Maximum sampling radius of this iteration in source pixels, i.e. <see cref="DebandParameters.Range" /> * (iteration + 1).</para>
    /// </param>
    /// <param name="delta1Px">
    ///     <para>第一个偏移向量（源像素单位）。</para>
    ///     <para>The first offset vector in source pixels.</para>
    /// </param>
    /// <param name="delta2Px">
    ///     <para>与第一个偏移向量正交的第二个偏移向量（源像素单位）。</para>
    ///     <para>The second offset vector in source pixels, orthogonal to the first.</para>
    /// </param>
    public static void ComputeDebandSampleOffsets(
        float uR, float uTheta, float maxRadius, out Vector2 delta1Px, out Vector2 delta2Px)
    {
        float radius = MathF.Max(1f, MathF.Sqrt(uR) * maxRadius);
        float theta = uTheta * (MathF.PI / 2f);
        float cosTheta = MathF.Cos(theta);
        float sinTheta = MathF.Sin(theta);

        delta1Px = new Vector2(radius * cosTheta, radius * sinTheta);
        delta2Px = new Vector2(-radius * sinTheta, radius * cosTheta);
    }

    /// <summary>
    ///     <para>对一轮对称 4 点采样做三重保边评估，得到相对原始中心像素的差异度量、混合权重与样本均值。</para>
    ///     <para>Evaluates one symmetric 4-tap sampling iteration with the triple edge-preserving metric, yielding the difference from the original center pixel, the blending weight, and the sample mean.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         令 <c>T = max(threshold, 1e-6)</c>，逐通道计算均值偏差 <c>|srcCenter - mean|</c>、对称对中点偏差
    ///         <c>max(|(s0 + s1) / 2 - srcCenter|, |(s2 + s3) / 2 - srcCenter|)</c> 与最大单点偏差 <c>max(|srcCenter - sk|)</c>；
    ///         <see cref="DebandIterationEvaluation.M" /> 为三者各取 RGB 最大值后分别除以 <c>T</c>、<c>T</c>、<c>2T</c> 的最大值，
    ///         <see cref="DebandIterationEvaluation.Weight" /> 为 <c>1 - SmoothStep(0.5, 1, M)</c>：<see cref="DebandIterationEvaluation.M" /> 不大于 <c>0.5</c> 时
    ///         精确为 <c>1</c>，不小于 <c>1</c> 时精确为 <c>0</c>。
    ///     </para>
    ///     <para>
    ///         Let <c>T = max(threshold, 1e-6)</c>. Per channel the mean deviation <c>|srcCenter - mean|</c>, the symmetric midpoint deviation
    ///         <c>max(|(s0 + s1) / 2 - srcCenter|, |(s2 + s3) / 2 - srcCenter|)</c>, and the maximum single-sample deviation <c>max(|srcCenter - sk|)</c> are computed;
    ///         <see cref="DebandIterationEvaluation.M" /> is the largest of their per-channel maxima divided by <c>T</c>, <c>T</c>, and <c>2T</c> respectively, and
    ///         <see cref="DebandIterationEvaluation.Weight" /> is <c>1 - SmoothStep(0.5, 1, M)</c>: exactly <c>1</c> while <see cref="DebandIterationEvaluation.M" />
    ///         does not exceed <c>0.5</c> and exactly <c>0</c> from <c>1</c> onward.
    ///     </para>
    /// </remarks>
    /// <param name="srcCenter">
    ///     <para>不可变的原始中心像素，全部轮次的保边基准。</para>
    ///     <para>The immutable original center pixel that every iteration is weighted against.</para>
    /// </param>
    /// <param name="sample0">
    ///     <para>沿第一个偏移向量的正向样本。</para>
    ///     <para>The sample in the positive direction of the first offset vector.</para>
    /// </param>
    /// <param name="sample1">
    ///     <para>沿第一个偏移向量的反向样本。</para>
    ///     <para>The sample in the negative direction of the first offset vector.</para>
    /// </param>
    /// <param name="sample2">
    ///     <para>沿第二个偏移向量的正向样本。</para>
    ///     <para>The sample in the positive direction of the second offset vector.</para>
    /// </param>
    /// <param name="sample3">
    ///     <para>沿第二个偏移向量的反向样本。</para>
    ///     <para>The sample in the negative direction of the second offset vector.</para>
    /// </param>
    /// <param name="threshold">
    ///     <para>归一化保边阈值。</para>
    ///     <para>Normalized edge-preserving threshold.</para>
    /// </param>
    /// <returns>
    ///     <para>本轮的差异度量、混合权重与样本均值。</para>
    ///     <para>The difference metric, blending weight, and sample mean of this iteration.</para>
    /// </returns>
    public static DebandIterationEvaluation EvaluateDebandIteration(
        in Vector3 srcCenter, in Vector3 sample0, in Vector3 sample1, in Vector3 sample2, in Vector3 sample3, float threshold)
    {
        // 阈值下限防止除零：公开区间最小为 0.001，下限只为容错未经校验的调用方。
        float effectiveThreshold = MathF.Max(threshold, 1e-6f);

        Vector3 mean = (sample0 + sample1 + sample2 + sample3) * 0.25f;

        // 三重差异分别捕获孤立杂点、沿单一轴延伸的 1 px 细线与阶跃边缘；各取 RGB 最大值统一为标量，避免彩色细节的通道分离。
        Vector3 deltaAvg = Vector3.Abs(srcCenter - mean);
        Vector3 deltaMid = Vector3.Max(Vector3.Abs((sample0 + sample1) * 0.5f - srcCenter),
                                       Vector3.Abs((sample2 + sample3) * 0.5f - srcCenter));
        Vector3 deltaMax = Vector3.Max(Vector3.Max(Vector3.Abs(srcCenter - sample0), Vector3.Abs(srcCenter - sample1)),
                                       Vector3.Max(Vector3.Abs(srcCenter - sample2), Vector3.Abs(srcCenter - sample3)));

        float m = MathF.Max(MaxComponent(deltaAvg) / effectiveThreshold,
                            MathF.Max(MaxComponent(deltaMid) / effectiveThreshold, MaxComponent(deltaMax) / (2f * effectiveThreshold)));

        // SmoothStep 在端点处精确：m <= 0.5 时插值参数为 0 得权重 1，m >= 1 时插值参数为 1 得权重 0。
        float smooth = Math.Clamp((m - 0.5f) / 0.5f, 0f, 1f);
        float weight = 1f - smooth * smooth * (3f - 2f * smooth);

        return new DebandIterationEvaluation(m, weight, mean);
    }

    /// <summary>
    ///     <para>把一轮保边评估结果累加进跨轮次的加权累积量。</para>
    ///     <para>Accumulates one edge-preserving evaluation into the cross-iteration weighted accumulators.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         依次执行 <c>accumColor += Weight * Mean</c>、<c>accumWeight += Weight</c>、<c>maxWeight = max(maxWeight, Weight)</c>；
    ///         被拒收的轮次权重为 <c>0</c>，对累积量没有贡献。
    ///     </para>
    ///     <para>
    ///         Performs <c>accumColor += Weight * Mean</c>, <c>accumWeight += Weight</c>, and <c>maxWeight = max(maxWeight, Weight)</c> in that order;
    ///         a rejected iteration carries weight <c>0</c> and contributes nothing to the accumulators.
    ///     </para>
    /// </remarks>
    /// <param name="accumColor">
    ///     <para>跨轮次累积的加权颜色，调用前须初始化为零并跨轮次保留。</para>
    ///     <para>Weighted color accumulated across iterations; initialize to zero before the first iteration and carry it across iterations.</para>
    /// </param>
    /// <param name="accumWeight">
    ///     <para>跨轮次累积的权重和，调用前须初始化为零并跨轮次保留。</para>
    ///     <para>Sum of weights accumulated across iterations; initialize to zero before the first iteration and carry it across iterations.</para>
    /// </param>
    /// <param name="maxWeight">
    ///     <para>全部轮次出现过的最大权重，调用前须初始化为零并跨轮次保留。</para>
    ///     <para>Largest weight seen over all iterations; initialize to zero before the first iteration and carry it across iterations.</para>
    /// </param>
    /// <param name="evaluation">
    ///     <para>由 <see cref="EvaluateDebandIteration" /> 得到的单轮评估结果。</para>
    ///     <para>The single-iteration evaluation produced by <see cref="EvaluateDebandIteration" />.</para>
    /// </param>
    public static void AccumulateDebandIteration(
        ref Vector3 accumColor, ref float accumWeight, ref float maxWeight, in DebandIterationEvaluation evaluation)
    {
        accumColor += evaluation.Weight * evaluation.Mean;
        accumWeight += evaluation.Weight;
        maxWeight = MathF.Max(maxWeight, evaluation.Weight);
    }

    /// <summary>
    ///     <para>由跨轮次加权累积量解出最终输出颜色。</para>
    ///     <para>Resolves the final output color from the cross-iteration weighted accumulators.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <paramref name="accumWeight" /> 大于 <c>1e-6</c> 时返回 <c>srcCenter * (1 - maxWeight) + (accumColor / accumWeight) * maxWeight</c>，
    ///         否则原样返回 <paramref name="srcCenter" />：全部轮次被拒收时输出逐位等于输入。
    ///     </para>
    ///     <para>
    ///         Returns <c>srcCenter * (1 - maxWeight) + (accumColor / accumWeight) * maxWeight</c> when <paramref name="accumWeight" /> exceeds <c>1e-6</c>,
    ///         and <paramref name="srcCenter" /> unchanged otherwise, so a pixel rejected by every iteration is reproduced bit-for-bit.
    ///     </para>
    /// </remarks>
    /// <param name="srcCenter">
    ///     <para>不可变的原始中心像素。</para>
    ///     <para>The immutable original center pixel.</para>
    /// </param>
    /// <param name="accumColor">
    ///     <para>跨轮次累积的加权颜色。</para>
    ///     <para>Weighted color accumulated across iterations.</para>
    /// </param>
    /// <param name="accumWeight">
    ///     <para>跨轮次累积的权重和。</para>
    ///     <para>Sum of weights accumulated across iterations.</para>
    /// </param>
    /// <param name="maxWeight">
    ///     <para>全部轮次出现过的最大权重，决定与中心像素的混合比例。</para>
    ///     <para>Largest weight seen over all iterations; it sets the blend ratio against the center pixel.</para>
    /// </param>
    /// <returns>
    ///     <para>最终输出颜色。</para>
    ///     <para>The final output color.</para>
    /// </returns>
    public static Vector3 ResolveDeband(in Vector3 srcCenter, in Vector3 accumColor, float accumWeight, float maxWeight)
    {
        // 全部轮次被拒收时不做任何算术，输出逐位等于中心像素。
        if (accumWeight <= 1e-6f)
            return srcCenter;

        return srcCenter * (1f - maxWeight) + (accumColor / accumWeight) * maxWeight;
    }

    /// <summary>
    ///     <para>按 Vulkan 双线性过滤配合 <c>CLAMP_TO_EDGE</c> 寻址模式的语义，在行主序 RGB 图像的像素坐标 <c>(px, py)</c> 处采样。</para>
    ///     <para>Samples the row-major RGB image at pixel coordinates <c>(px, py)</c> following the semantics of Vulkan linear filtering with the <c>CLAMP_TO_EDGE</c> address mode.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         纹素 <c>(i, j)</c> 的中心位于 <c>(i + 0.5, j + 0.5)</c>：先平移半个纹素并取整得到左上角纹素索引与分数权重，四个纹素索引分别钳制到
    ///         <c>[0, width - 1]</c> 与 <c>[0, height - 1]</c>，再按 <c>(1-ty)·((1-tx)·c00 + tx·c10) + ty·((1-tx)·c01 + tx·c11)</c> 插值。
    ///     </para>
    ///     <para>
    ///         Texel <c>(i, j)</c> is centered at <c>(i + 0.5, j + 0.5)</c>: the coordinate is shifted by half a texel and floored into the upper-left texel index
    ///         and fractional weights, the four texel indices are clamped to <c>[0, width - 1]</c> and <c>[0, height - 1]</c>, and the result is interpolated as
    ///         <c>(1-ty)·((1-tx)·c00 + tx·c10) + ty·((1-tx)·c01 + tx·c11)</c>.
    ///     </para>
    /// </remarks>
    /// <param name="image">
    ///     <para>行主序排列的 RGB 图像，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major RGB image whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像宽度（像素），必须为正。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像高度（像素），必须为正。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <param name="px">
    ///     <para>采样位置的像素横坐标，纹素中心位于半整数处。</para>
    ///     <para>Horizontal pixel coordinate of the sample position, with texel centers at half-integers.</para>
    /// </param>
    /// <param name="py">
    ///     <para>采样位置的像素纵坐标，纹素中心位于半整数处。</para>
    ///     <para>Vertical pixel coordinate of the sample position, with texel centers at half-integers.</para>
    /// </param>
    /// <returns>
    ///     <para>插值得到的 RGB 颜色。</para>
    ///     <para>The interpolated RGB color.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="width" /> 或 <paramref name="height" /> 非正。</para>
    ///     <para><paramref name="width" /> or <paramref name="height" /> is non-positive.</para>
    /// </exception>
    public static Vector3 SampleBilinearClampToEdge(ReadOnlySpan<Vector3> image, int width, int height, float px, float py)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        // 纹素 (i, j) 的中心位于 (i + 0.5, j + 0.5)，与 Vulkan 双线性采样约定一致。
        float fx = px - 0.5f;
        float fy = py - 0.5f;
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;

        // 越界一侧的纹素索引钳取到边缘纹素，对应 CLAMP_TO_EDGE。
        int x0Clamped = Math.Clamp(x0, 0, width - 1);
        int x1Clamped = Math.Clamp(x0 + 1, 0, width - 1);
        int y0Clamped = Math.Clamp(y0, 0, height - 1);
        int y1Clamped = Math.Clamp(y0 + 1, 0, height - 1);

        Vector3 c00 = image[y0Clamped * width + x0Clamped];
        Vector3 c10 = image[y0Clamped * width + x1Clamped];
        Vector3 c01 = image[y1Clamped * width + x0Clamped];
        Vector3 c11 = image[y1Clamped * width + x1Clamped];

        return (1f - ty) * ((1f - tx) * c00 + tx * c10) + ty * ((1f - tx) * c01 + tx * c11);
    }

    /// <summary>
    ///     <para>在源分辨率 RGB 图像上执行完整的单 Pass 多半径随机对称 4 点采样 Deband，是 Deband 着色器的逐项 CPU 参考。</para>
    ///     <para>Runs the complete single-pass multi-radius random symmetric 4-tap Deband on a source-resolution RGB image; it is the per-step CPU reference of the Deband shader.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         对每个像素，全部轮次都从 <paramref name="source" /> 取以像素中心 <c>(x + 0.5, y + 0.5)</c> 为原点、最大半径为
    ///         <see cref="DebandParameters.Range" /> * (轮次 + 1) 的旋转正交对称 4 点，逐轮以原始中心像素做保边评估后按权重融合；
    ///         越界采样钳取到边缘纹素，所有轮次均被拒收的像素输出逐位等于其输入。
    ///         <see cref="DebandParameters.NeedsPass" /> 为 <see langword="false" /> 时逐元素复制 <c>width * height</c> 个像素后返回。
    ///         逐像素计算不产生任何堆分配。
    ///     </para>
    ///     <para>
    ///         For every pixel, each iteration takes four rotated orthogonal symmetric samples from <paramref name="source" /> about the pixel center
    ///         <c>(x + 0.5, y + 0.5)</c> with the maximum radius <see cref="DebandParameters.Range" /> * (iteration + 1); every iteration is evaluated against the
    ///         original center pixel and blended by weight. Out-of-range samples are clamped to the edge texels, and a pixel rejected by every iteration is
    ///         reproduced bit-for-bit. When <see cref="DebandParameters.NeedsPass" /> is <see langword="false" />, the first <c>width * height</c> pixels are copied
    ///         element by element. The per-pixel computation performs no heap allocation.
    ///     </para>
    /// </remarks>
    /// <param name="source">
    ///     <para>行主序排列的源图像，长度至少为 <c>width * height</c>，不得与 <paramref name="destination" /> 重叠。</para>
    ///     <para>Row-major source image whose length is at least <c>width * height</c>; it must not overlap <paramref name="destination" />.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像宽度（像素），必须为正。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像高度（像素），必须为正。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>目标缓冲区，长度至少为 <c>width * height</c>，仅前 <c>width * height</c> 个元素被写入。</para>
    ///     <para>Destination buffer whose length is at least <c>width * height</c>; only its first <c>width * height</c> elements are written.</para>
    /// </param>
    /// <param name="parameters">
    ///     <para>由 <see cref="ComputeDebandParameters" /> 解析的阶段参数。</para>
    ///     <para>Stage parameters resolved by <see cref="ComputeDebandParameters" />.</para>
    /// </param>
    /// <param name="seed">
    ///     <para>空间哈希种子，默认 <c>0</c>。</para>
    ///     <para>Spatial hash seed, <c>0</c> by default.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="width" /> 或 <paramref name="height" /> 非正。</para>
    ///     <para><paramref name="width" /> or <paramref name="height" /> is non-positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="source" /> 或 <paramref name="destination" /> 的长度小于 <c>width * height</c>。</para>
    ///     <para>The length of <paramref name="source" /> or <paramref name="destination" /> is smaller than <c>width * height</c>.</para>
    /// </exception>
    public static void ApplyDeband(
        ReadOnlySpan<Vector3> source, int width, int height, Span<Vector3> destination, in DebandParameters parameters, uint seed = 0u)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        long pixelCount = (long)width * height;
        if (source.Length < pixelCount)
            throw new ArgumentException("The source buffer is smaller than width * height.", nameof(source));

        if (destination.Length < pixelCount)
            throw new ArgumentException("The destination buffer is smaller than width * height.", nameof(destination));

        if (!parameters.NeedsPass)
        {
            source[..(int)pixelCount].CopyTo(destination);
            return;
        }

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                Vector3 srcCenter = source[rowOffset + x];
                Vector3 accumColor = Vector3.Zero;
                float accumWeight = 0f;
                float maxWeight = 0f;

                for (int iteration = 0; iteration < parameters.Iterations; iteration++)
                {
                    uint h0 = ComputeDebandIterationHash(x, y, iteration, seed);
                    float uR = (h0 & 0x00FFFFFFu) / 16777216f;
                    uint h1 = PcgHash(h0 ^ 0x9E3779B9u);
                    float uTheta = (h1 & 0x00FFFFFFu) / 16777216f;

                    // 各轮最大半径按轮次线性放大，让大半径轮次负责较宽的色带。
                    float maxRadius = parameters.Range * (iteration + 1);
                    ComputeDebandSampleOffsets(uR, uTheta, maxRadius, out Vector2 delta1Px, out Vector2 delta2Px);

                    // 以当前像素中心为原点，在未经修改的输入上取旋转正交的对称 4 点。
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    Vector3 sample0 = SampleBilinearClampToEdge(source, width, height, px + delta1Px.X, py + delta1Px.Y);
                    Vector3 sample1 = SampleBilinearClampToEdge(source, width, height, px - delta1Px.X, py - delta1Px.Y);
                    Vector3 sample2 = SampleBilinearClampToEdge(source, width, height, px + delta2Px.X, py + delta2Px.Y);
                    Vector3 sample3 = SampleBilinearClampToEdge(source, width, height, px - delta2Px.X, py - delta2Px.Y);

                    AccumulateDebandIteration(ref accumColor, ref accumWeight, ref maxWeight,
                                              EvaluateDebandIteration(in srcCenter, in sample0, in sample1, in sample2, in sample3, parameters.Threshold));
                }

                destination[rowOffset + x] = ResolveDeband(in srcCenter, in accumColor, accumWeight, maxWeight);
            }
        }
    }

    // 逐通道差异取 RGB 最大值统一为标量度量，避免彩色细线的通道分离。
    private static float MaxComponent(in Vector3 value) => MathF.Max(value.X, MathF.Max(value.Y, value.Z));
}
