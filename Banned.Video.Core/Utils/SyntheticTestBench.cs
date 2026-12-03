using Banned.Video.Core.Models;
using System.Buffers.Binary;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>合成测试图案的固定调色板与 CPU 侧参考生成，供 NUnit 对照 GPU 管线语义。</para>
///     <para>Fixed palette and CPU-side reference generation for the synthetic test pattern, used by NUnit to mirror the GPU pipeline semantics.</para>
/// </summary>
/// <remarks>
///     <para>
///         参考管线依次为：四象限图案（左上红、右上绿、左下蓝、右下白）、水平翻转、线性分量乘以
///         <see cref="PassThreeScale" />。翻转后的最终屏幕从左上起按行是绿、红、白、蓝。
///         所有方法只写入调用方提供的 <see cref="Span{T}" />，不产生托管分配，也不参与 GPU 热路径。
///     </para>
///     <para>
///         The reference pipeline is: quadrant pattern (top-left red, top-right green, bottom-left blue,
///         bottom-right white), horizontal flip, then linear components multiplied by <see cref="PassThreeScale" />.
///         After the flip the final screen reads green, red, white, blue from the top-left row-major.
///         Every method writes only into the caller-provided <see cref="Span{T}" />, allocates nothing,
///         and never participates in the GPU hot path.
///     </para>
/// </remarks>
public static class SyntheticTestBench
{
    /// <summary>
    ///     <para>第三个 Pass 对线性 RGB 应用的亮度缩放系数。</para>
    ///     <para>Luminance scale applied to linear RGB by the third pass.</para>
    /// </summary>
    public const float PassThreeScale = 0.5f;

    /// <summary>
    ///     <para>SMPTE 彩条图案顶区的垂直彩条数量。</para>
    ///     <para>Number of vertical color bars in the top region of the SMPTE color bars pattern.</para>
    /// </summary>
    public const int SmpteBarCount = 7;

    /// <summary>
    ///     <para>获取左上象限的线性颜色（纯红）。</para>
    ///     <para>Gets the linear color of the top-left quadrant (pure red).</para>
    /// </summary>
    public static ColorRgbLinear TopLeftColor => new(1f, 0f, 0f);

    /// <summary>
    ///     <para>获取右上象限的线性颜色（纯绿）。</para>
    ///     <para>Gets the linear color of the top-right quadrant (pure green).</para>
    /// </summary>
    public static ColorRgbLinear TopRightColor => new(0f, 1f, 0f);

    /// <summary>
    ///     <para>获取左下象限的线性颜色（纯蓝）。</para>
    ///     <para>Gets the linear color of the bottom-left quadrant (pure blue).</para>
    /// </summary>
    public static ColorRgbLinear BottomLeftColor => new(0f, 0f, 1f);

    /// <summary>
    ///     <para>获取右下象限的线性颜色（纯白）。</para>
    ///     <para>Gets the linear color of the bottom-right quadrant (pure white).</para>
    /// </summary>
    public static ColorRgbLinear BottomRightColor => new(1f, 1f, 1f);

    /// <summary>
    ///     <para>获取指定象限对应的固定线性颜色。</para>
    ///     <para>Gets the fixed linear color mapped to the specified quadrant.</para>
    /// </summary>
    /// <param name="quadrant">
    ///     <para>目标象限。</para>
    ///     <para>Target quadrant.</para>
    /// </param>
    /// <returns>
    ///     <para>该象限的线性 RGB 颜色。</para>
    ///     <para>The linear RGB color of that quadrant.</para>
    /// </returns>
    public static ColorRgbLinear GetQuadrantColor(SyntheticQuadrant quadrant) => quadrant switch
    {
        SyntheticQuadrant.TopLeft     => TopLeftColor,
        SyntheticQuadrant.TopRight    => TopRightColor,
        SyntheticQuadrant.BottomLeft  => BottomLeftColor,
        SyntheticQuadrant.BottomRight => BottomRightColor,
        _                             => throw new ArgumentOutOfRangeException(nameof(quadrant), quadrant, "Undefined synthetic quadrant."),
    };

    /// <summary>
    ///     <para>按像素中心所在象限返回 Pass 1 图案颜色。</para>
    ///     <para>Returns the Pass 1 pattern color for the quadrant containing the pixel center.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based pixel row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该像素在 Pass 1 中的线性颜色。</para>
    ///     <para>The linear color of that pixel in Pass 1.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         判定使用像素中心：当 <c>x &lt; width / 2</c> 时属于左半，当 <c>y &lt; height / 2</c> 时属于上半；
    ///         宽或高为奇数时多出的列或行归入右半或下半，与着色器 <c>vUv &lt; 0.5</c> 的判定一致。
    ///     </para>
    ///     <para>
    ///         Classification uses pixel centers: a pixel is on the left when <c>x &lt; width / 2</c> and on the top
    ///         when <c>y &lt; height / 2</c>; odd widths or heights leave the extra column or row on the right or bottom,
    ///         matching the shader test <c>vUv &lt; 0.5</c>.
    ///     </para>
    /// </remarks>
    public static ColorRgbLinear GetPatternColor(int x, int y, int width, int height)
    {
        ValidateSize(width, height);
        ValidatePixel(x, y, width, height);

        return GetQuadrantColor(GetQuadrant(x, y, width, height));
    }

    /// <summary>
    ///     <para>返回指定像素在 Pass 1 图案中所属的象限。</para>
    ///     <para>Returns the quadrant that contains the specified pixel in the Pass 1 pattern.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based pixel row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该像素所属象限。</para>
    ///     <para>The quadrant containing the pixel.</para>
    /// </returns>
    public static SyntheticQuadrant GetQuadrant(int x, int y, int width, int height)
    {
        ValidateSize(width, height);
        ValidatePixel(x, y, width, height);

        bool isLeft = x < width / 2;
        bool isTop  = y < height / 2;

        if (isTop) return isLeft ? SyntheticQuadrant.TopLeft : SyntheticQuadrant.TopRight;

        return isLeft ? SyntheticQuadrant.BottomLeft : SyntheticQuadrant.BottomRight;
    }

    /// <summary>
    ///     <para>生成 Pass 1 的四象限图案像素。</para>
    ///     <para>Generates the Pass 1 four-quadrant pattern pixels.</para>
    /// </summary>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major destination buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void CreatePatternPixels(Span<ColorRgbLinear> destination, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(destination, width, height);

        for (int y = 0; y < height; y++)
        {
            Span<ColorRgbLinear> row = destination.Slice(y * width, width);

            for (int x = 0; x < width; x++) row[x] = GetQuadrantColor(GetQuadrant(x, y, width, height));
        }
    }

    /// <summary>
    ///     <para>就地对一行像素执行 Pass 2 的水平翻转，列 <c>x</c> 与列 <c>width - 1 - x</c> 交换。</para>
    ///     <para>Applies the Pass 2 horizontal flip in place to one row, swapping column <c>x</c> with column <c>width - 1 - x</c>.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>待翻转的单行像素。</para>
    ///     <para>The single row of pixels to flip.</para>
    /// </param>
    /// <param name="width">
    ///     <para>该行的像素宽度，必须大于 0。</para>
    ///     <para>Pixel width of the row; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度不为正。</para>
    ///     <para>The width is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>缓冲区少于 <paramref name="width" /> 个像素。</para>
    ///     <para>The buffer holds fewer than <paramref name="width" /> pixels.</para>
    /// </exception>
    public static void ApplyHorizontalFlip(Span<ColorRgbLinear> pixels, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if (pixels.Length < width) throw new ArgumentException("The pixel span is shorter than the row width.", nameof(pixels));

        for (int x = 0; x < width / 2; x++)
        {
            int mirror = width - 1 - x;
            (pixels[x], pixels[mirror]) = (pixels[mirror], pixels[x]);
        }
    }

    /// <summary>
    ///     <para>就地对整幅图像执行 Pass 2 的水平翻转。</para>
    ///     <para>Applies the Pass 2 horizontal flip in place to a complete image.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>行主序图像缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major image buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void ApplyHorizontalFlip(Span<ColorRgbLinear> pixels, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(pixels, width, height);

        for (int y = 0; y < height; y++) ApplyHorizontalFlip(pixels.Slice(y * width, width), width);
    }

    /// <summary>
    ///     <para>就地把每个像素的线性 RGB 分量乘以指定系数，对应 Pass 3 的亮度缩放。</para>
    ///     <para>Multiplies every pixel's linear RGB components in place by the specified factor, corresponding to the Pass 3 luminance scale.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>待缩放的像素缓冲区。</para>
    ///     <para>The pixel buffer to scale.</para>
    /// </param>
    /// <param name="factor">
    ///     <para>线性分量乘数。</para>
    ///     <para>Linear component multiplier.</para>
    /// </param>
    public static void ScaleLinear(Span<ColorRgbLinear> pixels, float factor)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            ColorRgbLinear color = pixels[i];
            pixels[i] = new ColorRgbLinear(color.R * factor, color.G * factor, color.B * factor);
        }
    }

    /// <summary>
    ///     <para>生成最终屏幕上一行的 CPU 参考像素，即 Pass 2 翻转与 Pass 3 缩放的组合结果。</para>
    ///     <para>Generates one row of final-screen CPU reference pixels, combining the Pass 2 flip and the Pass 3 scale.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <param name="rowIndex">
    ///     <para>目标行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based target row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <paramref name="width" />。</para>
    ///     <para>Row-major destination buffer whose length is at least <paramref name="width" />.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>尺寸不为正或行索引越界。</para>
    ///     <para>The size is not positive or the row index is out of range.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区少于 <paramref name="width" /> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <paramref name="width" /> pixels.</para>
    /// </exception>
    public static void CreateReferenceRowPixels(int width, int height, int rowIndex, Span<ColorRgbLinear> destination)
    {
        ValidateSize(width, height);
        ArgumentOutOfRangeException.ThrowIfNegative(rowIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rowIndex, height);
        if (destination.Length < width) throw new ArgumentException("The destination span is shorter than the image width.", nameof(destination));

        for (int x = 0; x < width; x++)
        {
            ColorRgbLinear source = GetQuadrantColor(GetQuadrant(width - 1 - x, rowIndex, width, height));
            destination[x] = new ColorRgbLinear(
                source.R * PassThreeScale,
                source.G * PassThreeScale,
                source.B * PassThreeScale);
        }
    }

    /// <summary>
    ///     <para>生成整幅最终屏幕的 CPU 参考像素，即 Pass 2 翻转与 Pass 3 缩放的组合结果。</para>
    ///     <para>Generates the complete final-screen CPU reference pixels, combining the Pass 2 flip and the Pass 3 scale.</para>
    /// </summary>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major destination buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void CreateReferencePixels(Span<ColorRgbLinear> destination, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(destination, width, height);

        for (int y = 0; y < height; y++)
            CreateReferenceRowPixels(width, height, y, destination.Slice(y * width, width));
    }

    /// <summary>
    ///     <para>获取 SMPTE 顶区指定彩条（0..6）对应的非线性 R'G'B' 参考颜色（75% 幅度）。</para>
    ///     <para>Gets the non-linear R'G'B' reference color (75% amplitude) for the specified SMPTE top bar index (0..6).</para>
    /// </summary>
    /// <param name="barIndex">
    ///     <para>彩条索引，依次对应 75% 灰白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Bar index mapping in order to 75% gray-white, yellow, cyan, green, magenta, red, and blue.</para>
    /// </param>
    /// <returns>
    ///     <para>归一化非线性 R'G'B' 颜色向量。</para>
    ///     <para>Normalized non-linear R'G'B' color vector.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="barIndex" /> 不在 <c>[0, 6]</c> 范围内。</para>
    ///     <para><paramref name="barIndex" /> is outside the range <c>[0, 6]</c>.</para>
    /// </exception>
    public static Vector3 GetSmpteBarRgb(int barIndex) => barIndex switch
    {
        0 => new Vector3(0.75f, 0.75f, 0.75f),
        1 => new Vector3(0.75f, 0.75f, 0f),
        2 => new Vector3(0f, 0.75f, 0.75f),
        3 => new Vector3(0f, 0.75f, 0f),
        4 => new Vector3(0.75f, 0f, 0.75f),
        5 => new Vector3(0.75f, 0f, 0f),
        6 => new Vector3(0f, 0f, 0.75f),
        _ => throw new ArgumentOutOfRangeException(nameof(barIndex), barIndex, "SMPTE bar index must be in the range [0, 6]."),
    };

    /// <summary>
    ///     <para>获取 SMPTE 底区指定灰阶块（0..3）对应的非线性 R'G'B' 参考颜色。</para>
    ///     <para>Gets the non-linear R'G'B' reference color for the specified SMPTE bottom gray ramp step index (0..3).</para>
    /// </summary>
    /// <param name="stepIndex">
    ///     <para>灰阶索引：0 = 黑，1 = 25% 灰，2 = 50% 灰，3 = 纯白。</para>
    ///     <para>Ramp step index: 0 = black, 1 = 25% gray, 2 = 50% gray, 3 = pure white.</para>
    /// </param>
    /// <returns>
    ///     <para>归一化非线性 R'G'B' 灰阶颜色向量。</para>
    ///     <para>Normalized non-linear R'G'B' grayscale color vector.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="stepIndex" /> 不在 <c>[0, 3]</c> 范围内。</para>
    ///     <para><paramref name="stepIndex" /> is outside the range <c>[0, 3]</c>.</para>
    /// </exception>
    public static Vector3 GetSmpteRampRgb(int stepIndex) => stepIndex switch
    {
        0 => new Vector3(0f, 0f, 0f),
        1 => new Vector3(0.25f, 0.25f, 0.25f),
        2 => new Vector3(0.5f, 0.5f, 0.5f),
        3 => new Vector3(1f, 1f, 1f),
        _ => throw new ArgumentOutOfRangeException(nameof(stepIndex), stepIndex, "SMPTE ramp step index must be in the range [0, 3]."),
    };

    /// <summary>
    ///     <para>在调用方提供的平面缓冲区中生成 SMPTE 彩条与底区灰阶的 YUV 测试帧（零堆分配）。</para>
    ///     <para>Generates a SMPTE color bars and bottom gray ramp YUV test frame into caller-provided plane buffers without heap allocations.</para>
    /// </summary>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），允许大于有效行宽；行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; may exceed active row bytes without modifying trailing padding bytes.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，或任一有效平面的行步长小于其有效行字节数。</para>
    ///     <para>The descriptor is invalid, or any active plane stride is smaller than its active row byte count.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GenerateSmpteBars(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

        const int rampCount = 4;
        int       bitDepth  = descriptor.BitDepth;
        bool      is10Bit   = bitDepth == 10;

        Span<ushort> barYStorage  = stackalloc ushort[SmpteBarCount];
        Span<ushort> barCb        = stackalloc ushort[SmpteBarCount];
        Span<ushort> barCr        = stackalloc ushort[SmpteBarCount];
        Span<ushort> rampYStorage = stackalloc ushort[rampCount];
        Span<ushort> rampCb       = stackalloc ushort[rampCount];
        Span<ushort> rampCr       = stackalloc ushort[rampCount];

        for (int i = 0; i < SmpteBarCount; i++)
        {
            Vector3 rgb = GetSmpteBarRgb(i);
            (ushort yCode, ushort cbCode, ushort crCode) =
                ColorPipelineMath.RgbToYuvCode(rgb.X, rgb.Y, rgb.Z, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);

            barYStorage[i] = is10Bit ? ColorPipelineMath.Encode10BitStorage(yCode, descriptor.PixelFormat) : yCode;
            barCb[i]       = cbCode;
            barCr[i]       = crCode;
        }

        for (int i = 0; i < rampCount; i++)
        {
            Vector3 rgb = GetSmpteRampRgb(i);
            (ushort yCode, ushort cbCode, ushort crCode) =
                ColorPipelineMath.RgbToYuvCode(rgb.X, rgb.Y, rgb.Z, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);

            rampYStorage[i] = is10Bit ? ColorPipelineMath.Encode10BitStorage(yCode, descriptor.PixelFormat) : yCode;
            rampCb[i]       = cbCode;
            rampCr[i]       = crCode;
        }

        int width     = descriptor.Width;
        int height    = descriptor.Height;
        int topHeight = height == 2 ? 2 : (height * 3 / 4) & ~1;
        int rowBytes0 = descriptor.GetPlaneRowBytes(0);

        for (int y = 0; y < height; y++)
        {
            bool                 isTop     = y < topHeight;
            int                  divisions = isTop ? SmpteBarCount : rampCount;
            ReadOnlySpan<ushort> yTable    = isTop ? barYStorage : rampYStorage;
            Span<byte>           row       = plane0.Slice(y * stride0, rowBytes0);

            if (is10Bit)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = (int)((long)x * divisions / width);
                    BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 2, 2), yTable[idx]);
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = (int)((long)x * divisions / width);
                    row[x] = (byte)yTable[idx];
                }
            }
        }

        int chromaWidth     = descriptor.ChromaWidth;
        int chromaHeight    = descriptor.ChromaHeight;
        int topChromaHeight = topHeight / 2;
        int rowBytes1       = descriptor.GetPlaneRowBytes(1);
        int rowBytes2       = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        // 顶区高度为偶数，2x2 亮度块在垂直方向总处于同一区域，4 像素均值化简为水平相邻 2 像素的均值。
        for (int cy = 0; cy < chromaHeight; cy++)
        {
            bool                 isTop     = cy < topChromaHeight;
            int                  divisions = isTop ? SmpteBarCount : rampCount;
            ReadOnlySpan<ushort> cbTable   = isTop ? barCb : rampCb;
            ReadOnlySpan<ushort> crTable   = isTop ? barCr : rampCr;
            Span<byte>           row1      = plane1.Slice(cy * stride1, rowBytes1);
            Span<byte>           row2      = descriptor.PlaneCount == 3 ? plane2.Slice(cy * stride2, rowBytes2) : default;

            for (int cx = 0; cx < chromaWidth; cx++)
            {
                int    x0   = cx * 2;
                int    idx0 = (int)((long)x0 * divisions / width);
                int    idx1 = (int)((long)(x0 + 1) * divisions / width);
                ushort cb   = idx0 == idx1 ? cbTable[idx0] : (ushort)((cbTable[idx0] + cbTable[idx1] + 1) >> 1);
                ushort cr   = idx0 == idx1 ? crTable[idx0] : (ushort)((crTable[idx0] + crTable[idx1] + 1) >> 1);

                WriteChromaSample(descriptor.PixelFormat, row1, row2, cx, cb, cr);
            }
        }
    }

    /// <summary>
    ///     <para>在调用方提供的平面缓冲区中生成含多角度斜线、网格与同心圆的中性灰阶 YUV 测试帧（零堆分配）。</para>
    ///     <para>Generates a neutral-chroma YUV test frame with multi-angle diagonal lines, grid lines, and concentric circles without heap allocations.</para>
    /// </summary>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，或任一有效平面的行步长小于其有效行字节数。</para>
    ///     <para>The descriptor is invalid, or any active plane stride is smaller than its active row byte count.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GenerateDiagonalGrid(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

        int  bitDepth = descriptor.BitDepth;
        bool is10Bit  = bitDepth == 10;

        (ushort bgYCode, ushort neutralCb, ushort neutralCr) =
            ColorPipelineMath.RgbToYuvCode(0.12f, 0.12f, 0.12f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);
        (ushort gridYCode, _, _) =
            ColorPipelineMath.RgbToYuvCode(0.38f, 0.38f, 0.38f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);
        (ushort lineYCode, _, _) =
            ColorPipelineMath.RgbToYuvCode(0.95f, 0.95f, 0.95f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);

        ushort bgY   = is10Bit ? ColorPipelineMath.Encode10BitStorage(bgYCode, descriptor.PixelFormat) : bgYCode;
        ushort gridY = is10Bit ? ColorPipelineMath.Encode10BitStorage(gridYCode, descriptor.PixelFormat) : gridYCode;
        ushort lineY = is10Bit ? ColorPipelineMath.Encode10BitStorage(lineYCode, descriptor.PixelFormat) : lineYCode;

        (float sin15, float cos15) = MathF.SinCos(15f * MathF.PI / 180f);
        (float sin30, float cos30) = MathF.SinCos(30f * MathF.PI / 180f);
        (float sin45, float cos45) = MathF.SinCos(45f * MathF.PI / 180f);

        int   width           = descriptor.Width;
        int   height          = descriptor.Height;
        int   leftZoneEnd     = width / 3;
        int   middleZoneEnd   = width * 2 / 3;
        float centerX         = (width - 1) * 0.5f;
        float centerY         = (height - 1) * 0.5f;
        int   rowBytes0       = descriptor.GetPlaneRowBytes(0);

        const float linePeriod      = 16f;
        const float ringStep        = 20f;
        const float strokeHalfWidth = 0.55f;

        for (int y = 0; y < height; y++)
        {
            Span<byte> row      = plane0.Slice(y * stride0, rowBytes0);
            bool       isBorderY = y == 0 || y == height - 1;
            bool       isGridY   = (y & 15) == 0;
            float      dy        = y - centerY;
            float      dySquared = dy * dy;

            for (int x = 0; x < width; x++)
            {
                ushort sample;
                if (isBorderY || x == 0 || x == width - 1)
                {
                    sample = lineY;
                }
                else
                {
                    float sinA;
                    float cosA;
                    if (x < leftZoneEnd)
                    {
                        sinA = sin15;
                        cosA = cos15;
                    }
                    else if (x < middleZoneEnd)
                    {
                        sinA = sin30;
                        cosA = cos30;
                    }
                    else
                    {
                        sinA = sin45;
                        cosA = cos45;
                    }

                    float proj     = x * sinA - y * cosA;
                    float diagDist = MathF.Abs(proj - linePeriod * MathF.Round(proj / linePeriod));
                    float dx       = x - centerX;
                    float radius   = MathF.Sqrt(dx * dx + dySquared);
                    float ringDist = MathF.Abs(radius - ringStep * MathF.Round(radius / ringStep));

                    if (diagDist <= strokeHalfWidth || (radius >= 10f && ringDist <= strokeHalfWidth))
                        sample = lineY;
                    else if (isGridY || (x & 15) == 0)
                        sample = gridY;
                    else
                        sample = bgY;
                }

                if (is10Bit)
                    BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 2, 2), sample);
                else
                    row[x] = (byte)sample;
            }
        }

        FillConstantChroma(descriptor, plane1, stride1, plane2, stride2, neutralCb, neutralCr);
    }

    private static void ValidatePlaneBuffers(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2)
    {
        descriptor.Validate();

        ValidateSinglePlane(plane0, stride0, descriptor.GetPlaneRowBytes(0), descriptor.GetPlaneHeight(0), nameof(plane0), nameof(stride0));
        ValidateSinglePlane(plane1, stride1, descriptor.GetPlaneRowBytes(1), descriptor.GetPlaneHeight(1), nameof(plane1), nameof(stride1));

        if (descriptor.PlaneCount == 3)
            ValidateSinglePlane(plane2, stride2, descriptor.GetPlaneRowBytes(2), descriptor.GetPlaneHeight(2), nameof(plane2), nameof(stride2));
    }

    private static void ValidateSinglePlane(
        Span<byte> plane, int stride, int rowBytes, int planeHeight, string planeParamName, string strideParamName)
    {
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(strideParamName, stride, $"Plane stride must be at least {rowBytes} bytes.");

        long required = (long)stride * (planeHeight - 1) + rowBytes;
        if (plane.Length < required)
            throw new ArgumentException($"Plane buffer is too small; expected at least {required} bytes.", planeParamName);
    }

    private static void WriteChromaSample(
        PixelFormat format, Span<byte> row1, Span<byte> row2, int chromaX, ushort cbCode, ushort crCode)
    {
        switch (format)
        {
            case PixelFormat.Yuv420P:
                row1[chromaX] = (byte)cbCode;
                row2[chromaX] = (byte)crCode;
                break;

            case PixelFormat.Nv12:
            {
                int offset = chromaX * 2;
                row1[offset]     = (byte)cbCode;
                row1[offset + 1] = (byte)crCode;
                break;
            }

            case PixelFormat.Yuv420P10Le:
            {
                int offset = chromaX * 2;
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset, 2), cbCode);
                BinaryPrimitives.WriteUInt16LittleEndian(row2.Slice(offset, 2), crCode);
                break;
            }

            case PixelFormat.P010:
            {
                int offset = chromaX * 4;
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset, 2), ColorPipelineMath.Encode10BitStorage(cbCode, PixelFormat.P010));
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset + 2, 2), ColorPipelineMath.Encode10BitStorage(crCode, PixelFormat.P010));
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined pixel format.");
        }
    }

    private static void FillConstantChroma(
        VideoFrameDescriptor descriptor,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2,
        ushort cbCode, ushort crCode)
    {
        int chromaWidth  = descriptor.ChromaWidth;
        int chromaHeight = descriptor.ChromaHeight;
        int rowBytes1    = descriptor.GetPlaneRowBytes(1);
        int rowBytes2    = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        for (int cy = 0; cy < chromaHeight; cy++)
        {
            Span<byte> row1 = plane1.Slice(cy * stride1, rowBytes1);
            Span<byte> row2 = descriptor.PlaneCount == 3 ? plane2.Slice(cy * stride2, rowBytes2) : default;

            if (descriptor.PixelFormat == PixelFormat.Yuv420P)
            {
                row1.Fill((byte)cbCode);
                row2.Fill((byte)crCode);
                continue;
            }

            for (int cx = 0; cx < chromaWidth; cx++)
                WriteChromaSample(descriptor.PixelFormat, row1, row2, cx, cbCode, crCode);
        }
    }

    private static void ValidateSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }

    private static void ValidatePixel(int x, int y, int width, int height)
    {
        if ((uint)x >= (uint)width) throw new ArgumentOutOfRangeException(nameof(x), x, "The column index is outside the image.");
        if ((uint)y >= (uint)height) throw new ArgumentOutOfRangeException(nameof(y), y, "The row index is outside the image.");
    }

    private static void ValidateDestination(Span<ColorRgbLinear> destination, int width, int height)
    {
        long required = (long)width * height;
        if (destination.Length < required)
            throw new ArgumentException("The destination span is smaller than width * height pixels.", nameof(destination));
    }
}
