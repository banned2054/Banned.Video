namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>一帧 4:2:0 视频的平面几何：宽高与像素布局，以及各平面的宽、高与行字节数。</para>
///     <para>Plane geometry of a 4:2:0 video frame: width, height and pixel layout, plus the width, height and row byte count of every plane.</para>
/// </summary>
/// <remarks>
///     <para>
///         本类型是对核心层 <c>VideoFrameDescriptor</c> 中 <c>PlaneCount</c>、<c>GetPlaneWidth</c>、<c>GetPlaneHeight</c>、
///         <c>GetPlaneRowBytes</c> 与 <c>Validate</c> 对 4:2:0 约束的逐项镜像：FFmpeg 层不引用核心层，规则必须保持一致，
///         提交侧据此在同步提交时构造核心层描述符。各方法自行校验：宽高必须为正偶数、平面索引不得越界。
///     </para>
///     <para>
///         This type mirrors, item by item, the 4:2:0 rules of <c>PlaneCount</c>, <c>GetPlaneWidth</c>, <c>GetPlaneHeight</c>,
///         <c>GetPlaneRowBytes</c> and <c>Validate</c> of the core <c>VideoFrameDescriptor</c>: the FFmpeg layer does not reference
///         the core layer, so the rules must stay identical and the submitting side builds the core descriptor during the
///         synchronous submission on this basis. Every method validates on its own: dimensions must be positive and even,
///         and the plane index must be in range.
///     </para>
/// </remarks>
/// <param name="Width">
///     <para>帧亮度平面宽度（像素），4:2:0 格式必须为正偶数。</para>
///     <para>Frame luma plane width in pixels; must be a positive even integer for 4:2:0 formats.</para>
/// </param>
/// <param name="Height">
///     <para>帧亮度平面高度（像素），4:2:0 格式必须为正偶数。</para>
///     <para>Frame luma plane height in pixels; must be a positive even integer for 4:2:0 formats.</para>
/// </param>
/// <param name="PixelFormat">
///     <para>帧的像素内存布局格式。</para>
///     <para>Pixel memory layout format of the frame.</para>
/// </param>
internal readonly record struct MediaPlaneGeometry(int Width, int Height, MediaPixelFormat PixelFormat)
{
    /// <summary>
    ///     <para>获取像素格式包含的独立内存平面数量。</para>
    ///     <para>Gets the number of distinct memory planes for the pixel format.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="PixelFormat" /> 不是已定义的有效枚举值。</para>
    ///     <para><see cref="PixelFormat" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public int PlaneCount => PixelFormat switch
    {
        MediaPixelFormat.Yuv420P or MediaPixelFormat.Yuv420P10Le => 3,
        MediaPixelFormat.Nv12 or MediaPixelFormat.P010        => 2,
        _                                                   => throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format.")
    };

    /// <summary>
    ///     <para>校验帧尺寸与 4:2:0 偶数宽高约束以及像素格式的合法性。</para>
    ///     <para>Validates the frame dimensions, the 4:2:0 even-dimension requirement and the pixel format.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数，或像素格式为未定义值。</para>
    ///     <para>Width or height is non-positive or odd for 4:2:0 formats, or the pixel format is undefined.</para>
    /// </exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        if (PixelFormat is not (MediaPixelFormat.Yuv420P or MediaPixelFormat.Nv12 or MediaPixelFormat.Yuv420P10Le or MediaPixelFormat.P010))
            throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format.");
        ValidateEvenDimensions();
    }

    /// <summary>
    ///     <para>获取指定平面的有效像素宽度。</para>
    ///     <para>Gets the active pixel width of the specified plane.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度宽度，色度平面返回色度宽度。</para>
    ///     <para>Luma width for plane 0, or chroma width for chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive or odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    public int GetPlaneWidth(int planeIndex)
    {
        ValidateDimensions(planeIndex);
        return planeIndex == 0 ? Width : Width / 2;
    }

    /// <summary>
    ///     <para>获取指定平面的有效像素高度。</para>
    ///     <para>Gets the active pixel height of the specified plane.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度高度，色度平面返回色度高度。</para>
    ///     <para>Luma height for plane 0, or chroma height for chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive or odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    public int GetPlaneHeight(int planeIndex)
    {
        ValidateDimensions(planeIndex);
        return planeIndex == 0 ? Height : Height / 2;
    }

    /// <summary>
    ///     <para>获取指定平面每行不含行尾对齐填充的有效字节数。</para>
    ///     <para>Gets the active byte count per row of the specified plane, excluding trailing stride padding.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>该平面单行有效像素所占用的字节数。</para>
    ///     <para>Number of active pixel bytes per row in the plane.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive or odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>计算得到的行字节数超出 <see cref="int" /> 表示范围。</para>
    ///     <para>The computed row byte count overflows <see cref="int" />.</para>
    /// </exception>
    public int GetPlaneRowBytes(int planeIndex)
    {
        ValidateDimensions(planeIndex);
        return PixelFormat switch
        {
            MediaPixelFormat.Yuv420P     => planeIndex == 0 ? Width : Width / 2,
            MediaPixelFormat.Nv12        => planeIndex == 0 ? Width : checked(Width / 2 * 2),
            MediaPixelFormat.Yuv420P10Le => checked((planeIndex == 0 ? Width : Width / 2) * 2),
            MediaPixelFormat.P010        => planeIndex == 0 ? checked(Width * 2) : checked(Width / 2 * 4),
            _                            => throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format.")
        };
    }

    // 校验顺序与核心层一致：宽、高、平面索引，最后是偶数约束。
    private void ValidateDimensions(int planeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        if ((uint)planeIndex >= (uint)PlaneCount)
            throw new ArgumentOutOfRangeException(nameof(planeIndex), planeIndex, "Plane index is out of range for the pixel format.");

        ValidateEvenDimensions();
    }

    private void ValidateEvenDimensions()
    {
        if ((Width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(Width), Width, "4:2:0 pixel formats require an even frame width.");

        if ((Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(Height), Height, "4:2:0 pixel formats require an even frame height.");
    }
}
