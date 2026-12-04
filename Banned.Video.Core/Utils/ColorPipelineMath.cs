using Banned.Video.Core.Models;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>视频色彩空间变换、位深归一化、缩放核函数与平面拷贝的无状态数学工具。</para>
///     <para>Stateless math utilities for video color space transforms, bit-depth normalization, scaling kernels, and plane copies.</para>
/// </summary>
/// <remarks>
///     <para>
///         所有色彩公式与立方卷积核均依据 ITU-R BT.601 / BT.709 / BT.2020 及 Keys (1981) Catmull-Rom 公开标准独立实现，
///         供 CPU 侧合成帧生成、单元测试与 GPU 管线共享同一套数值定义。
///     </para>
///     <para>
///         All color formulas and cubic convolution kernels are independently implemented from public ITU-R BT.601 / BT.709 / BT.2020
///         and Keys (1981) Catmull-Rom specifications, providing a single numeric definition shared by CPU synthesis, unit tests, and GPU pipelines.
///     </para>
/// </remarks>
public static class ColorPipelineMath
{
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
}
