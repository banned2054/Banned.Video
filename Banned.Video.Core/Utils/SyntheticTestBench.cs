using Banned.Video.Core.Models;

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
