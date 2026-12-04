namespace Banned.Video.Core.Models;

/// <summary>
///     <para>一帧输入视频的尺寸、像素格式与色彩空间元数据描述。</para>
///     <para>Metadata descriptor specifying dimensions, pixel format, and color space of an input video frame.</para>
/// </summary>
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
/// <param name="ColorMatrix">
///     <para>Y'CbCr 到 R'G'B' 转换矩阵标准。</para>
///     <para>Y'CbCr-to-R'G'B' conversion matrix standard.</para>
/// </param>
/// <param name="ColorPrimaries">
///     <para>帧内容所属的三原色色域标准。</para>
///     <para>Color primaries standard of the frame content.</para>
/// </param>
/// <param name="TransferFunction">
///     <para>帧内容采用的传输函数标准。</para>
///     <para>Transfer function standard of the frame content.</para>
/// </param>
/// <param name="ColorRange">
///     <para>帧分量的量化数值范围。</para>
///     <para>Quantized sample value range of the frame.</para>
/// </param>
/// <remarks>
///     <para>
///         主构造函数与 <c>Deconstruct</c> 固定为上述七个字段；HDR 静态元数据经八参数构造函数、<c>with</c> 表达式或
///         <see cref="HdrMetadata" /> 属性设置，不参与解构。
///     </para>
///     <para>
///         The primary constructor and <c>Deconstruct</c> always cover exactly the seven fields above; HDR static metadata is set through
///         the eight-parameter constructor, a <c>with</c> expression, or the <see cref="HdrMetadata" /> property and is not deconstructed.
///     </para>
/// </remarks>
public readonly record struct VideoFrameDescriptor(
    int              Width,
    int              Height,
    PixelFormat      PixelFormat,
    ColorMatrix      ColorMatrix,
    ColorPrimaries   ColorPrimaries,
    TransferFunction TransferFunction,
    ColorRange       ColorRange)
{
    /// <summary>
    ///     <para>获取或初始化可选的 HDR 静态元数据；SDR 帧保持默认值 <see cref="HdrMetadata.None" />。</para>
    ///     <para>Gets or initializes the optional HDR static metadata; SDR frames keep the default <see cref="HdrMetadata.None" />.</para>
    /// </summary>
    public HdrMetadata HdrMetadata { get; init; }

    /// <summary>
    ///     <para>使用七个基础字段与指定的 HDR 静态元数据初始化实例。</para>
    ///     <para>Initializes an instance from the seven base fields and the specified HDR static metadata.</para>
    /// </summary>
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
    /// <param name="ColorMatrix">
    ///     <para>Y'CbCr 到 R'G'B' 转换矩阵标准。</para>
    ///     <para>Y'CbCr-to-R'G'B' conversion matrix standard.</para>
    /// </param>
    /// <param name="ColorPrimaries">
    ///     <para>帧内容所属的三原色色域标准。</para>
    ///     <para>Color primaries standard of the frame content.</para>
    /// </param>
    /// <param name="TransferFunction">
    ///     <para>帧内容采用的传输函数标准。</para>
    ///     <para>Transfer function standard of the frame content.</para>
    /// </param>
    /// <param name="ColorRange">
    ///     <para>帧分量的量化数值范围。</para>
    ///     <para>Quantized sample value range of the frame.</para>
    /// </param>
    /// <param name="HdrMetadata">
    ///     <para>帧携带的 HDR 静态元数据；SDR 帧传 <see cref="HdrMetadata.None" />。</para>
    ///     <para>HDR static metadata carried by the frame; pass <see cref="HdrMetadata.None" /> for SDR frames.</para>
    /// </param>
    public VideoFrameDescriptor(
        int              Width,
        int              Height,
        PixelFormat      PixelFormat,
        ColorMatrix      ColorMatrix,
        ColorPrimaries   ColorPrimaries,
        TransferFunction TransferFunction,
        ColorRange       ColorRange,
        HdrMetadata      HdrMetadata)
        : this(Width, Height, PixelFormat, ColorMatrix, ColorPrimaries, TransferFunction, ColorRange)
    {
        this.HdrMetadata = HdrMetadata;
    }

    /// <summary>
    ///     <para>获取当前像素格式包含的独立内存平面数量。</para>
    ///     <para>Gets the number of distinct memory planes for the pixel format.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="PixelFormat" /> 不是已定义的有效枚举值。</para>
    ///     <para><see cref="PixelFormat" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public int PlaneCount => PixelFormat switch
    {
        PixelFormat.Yuv420P or PixelFormat.Yuv420P10Le => 3,
        PixelFormat.Nv12 or PixelFormat.P010           => 2,
        _                                              => throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format."),
    };

    /// <summary>
    ///     <para>获取当前像素格式的每分量有效位深（8 或 10）。</para>
    ///     <para>Gets the effective bit depth per component for the pixel format (8 or 10).</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="PixelFormat" /> 不是已定义的有效枚举值。</para>
    ///     <para><see cref="PixelFormat" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public int BitDepth => PixelFormat switch
    {
        PixelFormat.Yuv420P or PixelFormat.Nv12        => 8,
        PixelFormat.Yuv420P10Le or PixelFormat.P010    => 10,
        _                                              => throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format."),
    };

    /// <summary>
    ///     <para>获取当前像素格式每个分量的存储字节数（1 或 2）。</para>
    ///     <para>Gets the storage size in bytes for each component sample (1 or 2).</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="PixelFormat" /> 不是已定义的有效枚举值。</para>
    ///     <para><see cref="PixelFormat" /> is not a defined valid enumeration value.</para>
    /// </exception>
    public int BytesPerSample => BitDepth == 8 ? 1 : 2;

    /// <summary>
    ///     <para>获取 4:2:0 色度平面的像素宽度（<c>Width / 2</c>）。</para>
    ///     <para>Gets the 4:2:0 chroma plane width in pixels (<c>Width / 2</c>).</para>
    /// </summary>
    public int ChromaWidth => Width / 2;

    /// <summary>
    ///     <para>获取 4:2:0 色度平面的像素高度（<c>Height / 2</c>）。</para>
    ///     <para>Gets the 4:2:0 chroma plane height in pixels (<c>Height / 2</c>).</para>
    /// </summary>
    public int ChromaHeight => Height / 2;

    /// <summary>
    ///     <para>校验帧尺寸、4:2:0 偶数宽高约束、全部色彩枚举字段以及 HDR 元数据的合法性。</para>
    ///     <para>Validates frame dimensions, 4:2:0 even-dimension requirements, all color metadata enum fields, and HDR metadata.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、任一枚举字段为未定义值，或 <see cref="HdrMetadata" /> 不满足 <see cref="HdrMetadata.Validate" /> 的约束。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, any enum field is undefined, or <see cref="HdrMetadata" /> violates the constraints of <see cref="HdrMetadata.Validate" />.</para>
    /// </exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);

        if (PixelFormat is not (PixelFormat.Yuv420P or PixelFormat.Nv12 or PixelFormat.Yuv420P10Le or PixelFormat.P010))
            throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format.");

        if (ColorMatrix is not (ColorMatrix.Bt601 or ColorMatrix.Bt709 or ColorMatrix.Bt2020))
            throw new ArgumentOutOfRangeException(nameof(ColorMatrix), ColorMatrix, "Undefined color matrix.");

        if (ColorPrimaries is not (ColorPrimaries.Bt601 or ColorPrimaries.Bt709 or ColorPrimaries.Bt2020))
            throw new ArgumentOutOfRangeException(nameof(ColorPrimaries), ColorPrimaries, "Undefined color primaries.");

        if (TransferFunction is not (TransferFunction.Srgb or TransferFunction.Bt1886 or TransferFunction.Pq or TransferFunction.Hlg))
            throw new ArgumentOutOfRangeException(nameof(TransferFunction), TransferFunction, "Undefined transfer function.");

        if (ColorRange is not (ColorRange.Limited or ColorRange.Full))
            throw new ArgumentOutOfRangeException(nameof(ColorRange), ColorRange, "Undefined color range.");

        ValidateEvenDimensions();
        HdrMetadata.Validate();
    }

    /// <summary>
    ///     <para>获取指定平面的有效像素宽度；尺寸与平面索引约束由本方法自行校验。</para>
    ///     <para>Gets the active pixel width of the specified plane; dimension and plane index constraints are validated by this method itself.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从 0 开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度宽度，有效色度平面返回色度宽度。</para>
    ///     <para>Luma width for plane 0, or chroma width for valid chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    public int GetPlaneWidth(int planeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        ValidatePlaneIndex(planeIndex);
        ValidateEvenDimensions();

        return planeIndex == 0 ? Width : ChromaWidth;
    }

    /// <summary>
    ///     <para>获取指定平面的有效像素高度；尺寸与平面索引约束由本方法自行校验。</para>
    ///     <para>Gets the active pixel height of the specified plane; dimension and plane index constraints are validated by this method itself.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从 0 开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度高度，有效色度平面返回色度高度。</para>
    ///     <para>Luma height for plane 0, or chroma height for valid chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    public int GetPlaneHeight(int planeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        ValidatePlaneIndex(planeIndex);
        ValidateEvenDimensions();

        return planeIndex == 0 ? Height : ChromaHeight;
    }

    /// <summary>
    ///     <para>获取指定平面每行不含行尾对齐填充的有效字节数；尺寸与平面索引约束由本方法自行校验。</para>
    ///     <para>Gets the active byte count per row of the specified plane, excluding trailing stride padding; dimension and plane index constraints are validated by this method itself.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从 0 开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>该平面单行有效像素所占用的字节数。</para>
    ///     <para>Number of active pixel bytes per row in the plane.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>计算得到的行字节数超出 <see cref="int" /> 表示范围。</para>
    ///     <para>The computed row byte count overflows <see cref="int" />.</para>
    /// </exception>
    public int GetPlaneRowBytes(int planeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        ValidatePlaneIndex(planeIndex);
        ValidateEvenDimensions();

        return PixelFormat switch
        {
            PixelFormat.Yuv420P     => planeIndex == 0 ? Width : ChromaWidth,
            PixelFormat.Nv12        => planeIndex == 0 ? Width : checked(ChromaWidth * 2),
            PixelFormat.Yuv420P10Le => checked((planeIndex == 0 ? Width : ChromaWidth) * 2),
            PixelFormat.P010        => planeIndex == 0 ? checked(Width * 2) : checked(ChromaWidth * 4),
            _                       => throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Undefined pixel format."),
        };
    }

    /// <summary>
    ///     <para>获取指定平面在紧凑布局（无行尾填充）下的总字节数；尺寸与平面索引约束由本方法自行校验。</para>
    ///     <para>Gets the total byte size of the specified plane in compact layout without trailing row padding; dimension and plane index constraints are validated by this method itself.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从 0 开始的平面索引。</para>
    ///     <para>Zero-based plane index.</para>
    /// </param>
    /// <returns>
    ///     <para>该平面的紧凑字节总数。</para>
    ///     <para>Compact byte size of the plane.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数、像素格式未定义或平面索引越界。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, the pixel format is undefined, or the plane index is out of range.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>计算得到的平面大小超出 <see cref="int" /> 表示范围。</para>
    ///     <para>The computed plane size overflows <see cref="int" />.</para>
    /// </exception>
    public int GetCompactPlaneSize(int planeIndex) => checked(GetPlaneRowBytes(planeIndex) * GetPlaneHeight(planeIndex));

    /// <summary>
    ///     <para>获取当前帧全部有效平面在紧凑布局下的总字节数；尺寸约束由本方法自行校验。</para>
    ///     <para>Gets the combined byte size of all active planes of this frame in compact layout; dimension constraints are validated by this method itself.</para>
    /// </summary>
    /// <returns>
    ///     <para>整帧所有有效平面的紧凑字节总数。</para>
    ///     <para>Combined compact byte size across all active planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数或像素格式未定义。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, or the pixel format is undefined.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>计算得到的总字节数超出 <see cref="int" /> 表示范围。</para>
    ///     <para>The computed total byte size overflows <see cref="int" />.</para>
    /// </exception>
    public int GetCompactTotalBytes()
    {
        int total = 0;
        int count = PlaneCount;

        for (int i = 0; i < count; i++) total = checked(total + GetCompactPlaneSize(i));

        return total;
    }

    // 4:2:0 奇偶规则只在此维护一份，供 Validate 与各平面几何方法共用，避免两处各写一套后再次漂移；成功路径不产生分配。
    private void ValidateEvenDimensions()
    {
        if ((Width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(Width), Width, "4:2:0 pixel formats require an even frame width.");

        if ((Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(Height), Height, "4:2:0 pixel formats require an even frame height.");
    }

    private void ValidatePlaneIndex(int planeIndex)
    {
        if ((uint)planeIndex >= (uint)PlaneCount)
            throw new ArgumentOutOfRangeException(nameof(planeIndex), planeIndex, "Plane index is out of range for the pixel format.");
    }
}

/// <summary>
///     <para>指向单个 CPU 侧视频平面字节缓冲及其行步长的零分配视图。</para>
///     <para>Zero-allocation view over a single CPU-side video plane byte buffer and its row stride.</para>
/// </summary>
public readonly ref struct VideoFramePlane
{
    /// <summary>
    ///     <para>使用指定的只读字节切片与行步长构造平面视图。</para>
    ///     <para>Constructs a plane view from the specified read-only byte span and row stride.</para>
    /// </summary>
    /// <param name="data">
    ///     <para>包含平面像素数据的只读字节切片。</para>
    ///     <para>Read-only byte span containing the plane pixel data.</para>
    /// </param>
    /// <param name="stride">
    ///     <para>相邻两行起始地址之间的字节跨度，允许大于有效行字节数以兼容对齐填充。</para>
    ///     <para>Byte distance between consecutive row starts; may exceed active row bytes for alignment padding.</para>
    /// </param>
    public VideoFramePlane(ReadOnlySpan<byte> data, int stride)
    {
        Data   = data;
        Stride = stride;
    }

    /// <summary>
    ///     <para>获取平面像素数据的只读字节切片。</para>
    ///     <para>Gets the read-only byte span of the plane pixel data.</para>
    /// </summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>
    ///     <para>获取相邻两行起始位置之间的字节步长。</para>
    ///     <para>Gets the row stride in bytes between consecutive scanlines.</para>
    /// </summary>
    public int Stride { get; }
}

/// <summary>
///     <para>携带元数据描述与多平面像素视图的零分配 CPU 侧视频帧载体。</para>
///     <para>Zero-allocation CPU-side video frame carrier bundling a metadata descriptor with multi-plane pixel views.</para>
/// </summary>
public readonly ref struct VideoFrameData
{
    /// <summary>
    ///     <para>构造包含帧描述符与平面视图的视频帧数据。</para>
    ///     <para>Constructs video frame data from a frame descriptor and plane views.</para>
    /// </summary>
    /// <param name="descriptor">
    ///     <para>帧尺寸、像素格式与色彩空间元数据描述。</para>
    ///     <para>Frame dimension, pixel format, and color space metadata descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）视图。</para>
    ///     <para>Plane 0 (luma Y) view.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）视图。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) view.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）视图；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) view; may remain default for two-plane formats.</para>
    /// </param>
    public VideoFrameData(
        VideoFrameDescriptor descriptor,
        VideoFramePlane      plane0,
        VideoFramePlane      plane1,
        VideoFramePlane      plane2 = default)
    {
        Descriptor = descriptor;
        Plane0     = plane0;
        Plane1     = plane1;
        Plane2     = plane2;
    }

    /// <summary>
    ///     <para>获取帧的尺寸、像素格式与色彩元数据描述。</para>
    ///     <para>Gets the frame dimension, pixel format, and color metadata descriptor.</para>
    /// </summary>
    public VideoFrameDescriptor Descriptor { get; }

    /// <summary>
    ///     <para>获取平面 0（亮度 Y）视图。</para>
    ///     <para>Gets the plane 0 (luma Y) view.</para>
    /// </summary>
    public VideoFramePlane Plane0 { get; }

    /// <summary>
    ///     <para>获取平面 1（U 平面或交错 UV 平面）视图。</para>
    ///     <para>Gets the plane 1 (U plane or interleaved UV plane) view.</para>
    /// </summary>
    public VideoFramePlane Plane1 { get; }

    /// <summary>
    ///     <para>获取平面 2（V 平面）视图。</para>
    ///     <para>Gets the plane 2 (V plane) view.</para>
    /// </summary>
    public VideoFramePlane Plane2 { get; }

    /// <summary>
    ///     <para>按索引获取对应的平面视图。</para>
    ///     <para>Gets the plane view at the specified index.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>平面索引（0、1 或 2）。</para>
    ///     <para>Plane index (0, 1, or 2).</para>
    /// </param>
    /// <returns>
    ///     <para>对应的 <see cref="VideoFramePlane" /> 视图。</para>
    ///     <para>The corresponding <see cref="VideoFramePlane" /> view.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="planeIndex" /> 不在 0..2 范围内。</para>
    ///     <para><paramref name="planeIndex" /> is outside the range 0..2.</para>
    /// </exception>
    public VideoFramePlane GetPlane(int planeIndex) => planeIndex switch
    {
        0 => Plane0,
        1 => Plane1,
        2 => Plane2,
        _ => throw new ArgumentOutOfRangeException(nameof(planeIndex), planeIndex, "Plane index must be 0, 1, or 2."),
    };

    /// <summary>
    ///     <para>校验帧描述符以及全部有效平面的行步长与缓冲区长度约束。</para>
    ///     <para>Validates the frame descriptor and the row stride and buffer length constraints of all active planes.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，或任一有效平面的 <see cref="VideoFramePlane.Stride" /> 小于该平面的有效行字节数。</para>
    ///     <para>The frame descriptor is invalid, or any active plane has a <see cref="VideoFramePlane.Stride" /> smaller than its active row byte count.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的缓冲区长度不足以覆盖 <c>Stride * (planeHeight - 1) + rowBytes</c>。</para>
    ///     <para>Any active plane buffer is shorter than <c>Stride * (planeHeight - 1) + rowBytes</c>.</para>
    /// </exception>
    public void Validate()
    {
        Descriptor.Validate();

        int planeCount = Descriptor.PlaneCount;
        for (int i = 0; i < planeCount; i++)
        {
            VideoFramePlane plane       = GetPlane(i);
            int             rowBytes    = Descriptor.GetPlaneRowBytes(i);
            int             planeHeight = Descriptor.GetPlaneHeight(i);

            if (plane.Stride < rowBytes)
                throw new ArgumentOutOfRangeException($"Plane{i}.Stride", plane.Stride, $"Plane {i} stride must be at least {rowBytes} bytes.");

            long required = (long)plane.Stride * (planeHeight - 1) + rowBytes;
            if (plane.Data.Length < required)
                throw new ArgumentException($"Plane {i} buffer is too small; expected at least {required} bytes.", $"Plane{i}");
        }
    }
}

/// <summary>
///     <para>控制视频渲染管线行为的可配置选项集合。</para>
///     <para>Configurable option set controlling video rendering pipeline behavior.</para>
/// </summary>
/// <remarks>
///     <para>
///         经构造函数或 <see cref="Default" /> 得到的实例携带推荐值。全零实例 <c>default(VideoRenderOptions)</c> 不执行属性初始化器，
///         表示"未设置"，并保持 HDR 选项加入之前的含义：<see cref="ScalingFilter.Bilinear" /> 缩放与 sRGB 目标传输函数，
///         因此 BT.709 + sRGB 源的色调映射阶段被跳过（直通）。全零实例的零值字段由使用期回退：为 <c>0</c> 的
///         <see cref="PeakNits" /> 与 <see cref="TargetNits" /> 取推荐值 1000 / 203 nits。
///     </para>
///     <para>
///         Instances obtained through a constructor or <see cref="Default" /> carry the recommended values. The all-zero instance
///         <c>default(VideoRenderOptions)</c> skips the property initializers, means "unset", and keeps the meaning it had before the HDR options
///         existed: <see cref="ScalingFilter.Bilinear" /> scaling and an sRGB target transfer, so the tone mapping stage is skipped (pass-through)
///         for BT.709 + sRGB sources. Zero fields of the all-zero instance are resolved at use time: a <see cref="PeakNits" /> or
///         <see cref="TargetNits" /> of <c>0</c> falls back to the recommended 1000 / 203 nits.
///     </para>
/// </remarks>
public readonly record struct VideoRenderOptions
{
    /// <summary>
    ///     <para>使用推荐渲染选项初始化实例：Catmull-Rom 缩放、源峰值 1000 nits、目标峰值 203 nits、sRGB 目标传输函数、启用 BT.2390。</para>
    ///     <para>Initializes an instance with the recommended rendering options: Catmull-Rom scaling, 1000-nit source peak, 203-nit target peak, sRGB target transfer, and BT.2390 enabled.</para>
    /// </summary>
    public VideoRenderOptions()
    {
    }

    /// <summary>
    ///     <para>使用指定的缩放滤镜初始化渲染选项。</para>
    ///     <para>Initializes rendering options with the specified scaling filter.</para>
    /// </summary>
    /// <param name="scalingFilter">
    ///     <para>分辨率缩放使用的插值滤镜。</para>
    ///     <para>Interpolation filter used for resolution scaling.</para>
    /// </param>
    public VideoRenderOptions(ScalingFilter scalingFilter)
    {
        ScalingFilter = scalingFilter;
    }

    /// <summary>
    ///     <para>获取或初始化分辨率缩放采用的插值滤镜；经构造函数得到的实例默认为 <see cref="ScalingFilter.CatmullRom" />，全零实例 <c>default</c> 中为 <see cref="ScalingFilter.Bilinear" />。</para>
    ///     <para>Gets or initializes the interpolation filter used for resolution scaling; constructed instances default to <see cref="ScalingFilter.CatmullRom" />, while the all-zero <c>default</c> instance holds <see cref="ScalingFilter.Bilinear" />.</para>
    /// </summary>
    public ScalingFilter ScalingFilter { get; init; } = ScalingFilter.CatmullRom;

    /// <summary>
    ///     <para>
    ///         获取或初始化 PQ / HLG 源的参考峰值亮度（nits），允许范围 <c>[100, 10000]</c>，经构造函数得到的实例默认 <c>1000</c>；
    ///         全零实例 <c>default</c> 中为 <c>0</c>，表示未设置并在使用期回退为 <c>1000</c>。
    ///         它是 BT.2390 滚降内容峰值的回退值：帧内缺少 MaxCLL 与母版最大亮度时使用，<see cref="OverrideContentPeakNits" /> 为
    ///         <see langword="true" /> 时强制生效。HLG 源另以它作为 OOTF 的参考显示峰值 L_W：覆盖开关开启或帧内缺少母版最大亮度时取此值
    ///         （该角色不读取 MaxCLL）。SDR 源不受此值影响。
    ///     </para>
    ///     <para>
    ///         Gets or initializes the reference peak luminance in nits for PQ / HLG sources, allowed within <c>[100, 10000]</c> and defaulting to
    ///         <c>1000</c> for constructed instances; the all-zero <c>default</c> instance holds <c>0</c>, meaning unset and falling back to
    ///         <c>1000</c> at use time. It is the fallback content peak of the BT.2390 roll-off — used when the frame carries neither MaxCLL nor
    ///         mastering maximum luminance and forced when <see cref="OverrideContentPeakNits" /> is <see langword="true" />. HLG sources also take
    ///         it as the OOTF reference display peak L_W: when the override is on or the frame carries no mastering maximum luminance (MaxCLL is
    ///         never read for that role). SDR sources are not affected by this value.
    ///     </para>
    /// </summary>
    public float PeakNits { get; init; } = 1000f;

    /// <summary>
    ///     <para>
    ///         获取或初始化目标 SDR 显示峰值亮度（nits），遵循 ITU-R BT.2408 参考白 <c>203</c> nits，允许范围 <c>[50, 1000]</c>；
    ///         全零实例 <c>default</c> 中为 <c>0</c>，表示未设置并在使用期回退为 <c>203</c>。
    ///     </para>
    ///     <para>
    ///         Gets or initializes the target SDR display peak luminance in nits, following the ITU-R BT.2408 reference white of <c>203</c> nits
    ///         and allowed within <c>[50, 1000]</c>; the all-zero <c>default</c> instance holds <c>0</c>, meaning unset and falling back to
    ///         <c>203</c> at use time.
    ///     </para>
    /// </summary>
    public float TargetNits { get; init; } = 203f;

    /// <summary>
    ///     <para>获取或初始化目标输出传输函数，默认 <see cref="TransferFunction.Srgb" />；仅允许 <see cref="TransferFunction.Srgb" /> 或 <see cref="TransferFunction.Bt1886" />。</para>
    ///     <para>Gets or initializes the target output transfer function, defaulting to <see cref="TransferFunction.Srgb" />; only <see cref="TransferFunction.Srgb" /> or <see cref="TransferFunction.Bt1886" /> is permitted.</para>
    /// </summary>
    public TransferFunction TargetTransfer { get; init; } = TransferFunction.Srgb;

    /// <summary>
    ///     <para>
    ///         获取或初始化是否启用 BT.2390 高光滚降，经构造函数得到的实例默认启用；全零实例 <c>default</c> 中该值为 <see langword="false" />。
    ///         需要执行 Stage 4 时，关闭它只跳过滚降计算，EOTF、色域映射与目标 OETF 照常执行：同色域时按目标峰值归一化后逐通道硬裁切到
    ///         <c>[0, 1]</c>，跨色域时仍乘色域矩阵并做保亮度去饱和，因此关闭滚降不会退化成简单裁切。
    ///     </para>
    ///     <para>
    ///         Gets or initializes whether the BT.2390 highlight roll-off is enabled, on by default for constructed instances; the all-zero
    ///         <c>default</c> instance holds <see langword="false" />. When Stage 4 runs, disabling it skips only the roll-off computation; the EOTF,
    ///         gamut mapping, and target OETF still run. Within the same gamut each channel is hard-clipped into <c>[0, 1]</c> after normalization by
    ///         the target peak; across gamuts the gamut matrix and luminance-preserving desaturation still apply, so disabling the roll-off never
    ///         degrades into plain clipping.
    ///     </para>
    /// </summary>
    public bool ToneMappingEnabled { get; init; } = true;

    /// <summary>
    ///     <para>
    ///         获取或初始化是否强制使用 <see cref="PeakNits" /> 作为有效源峰值，默认 <see langword="false" />。为 <see langword="true" /> 时忽略帧内
    ///         <see cref="HdrMetadata" /> 中的 MaxCLL 与母版最大亮度；为 <see langword="false" /> 时按 MaxCLL、母版最大亮度、<see cref="PeakNits" />
    ///         的顺序取首个大于 <c>0</c> 的值。该开关同时作用于 HLG OOTF 的参考显示峰值（仅比较母版最大亮度）。
    ///     </para>
    ///     <para>
    ///         Gets or initializes whether <see cref="PeakNits" /> is forced as the effective source peak, <see langword="false" /> by default.
    ///         When <see langword="true" />, MaxCLL and mastering maximum luminance from the frame <see cref="HdrMetadata" /> are ignored; when
    ///         <see langword="false" />, the first value above <c>0</c> among MaxCLL, mastering maximum luminance, and <see cref="PeakNits" /> is used.
    ///         The switch also governs the HLG OOTF reference display peak (only the mastering maximum luminance is compared there).
    ///     </para>
    /// </summary>
    public bool OverrideContentPeakNits { get; init; } = false;

    /// <summary>
    ///     <para>
    ///         校验渲染选项。恰好等于 <c>default</c> 的全零实例表示"未设置"，直接通过；
    ///         其余实例一律按文档区间严格校验：<see cref="ScalingFilter" /> 与 <see cref="TargetTransfer" /> 必须是已定义的枚举值
    ///         （目标传输函数仅限 sRGB 或 BT.1886），<see cref="PeakNits" /> 有限且位于 <c>[100, 10000]</c>，
    ///         <see cref="TargetNits" /> 有限且位于 <c>[50, 1000]</c>；NaN、无穷大、负数与越界值一律拒绝。
    ///     </para>
    ///     <para>
    ///         Validates the render options. The all-zero instance exactly equal to <c>default</c> means "unset" and passes as is;
    ///         every other instance is validated strictly against the documented ranges: <see cref="ScalingFilter" /> and
    ///         <see cref="TargetTransfer" /> must be defined enumeration values (the target transfer function limited to sRGB or BT.1886),
    ///         <see cref="PeakNits" /> must be finite and within <c>[100, 10000]</c>, and <see cref="TargetNits" /> must be finite and
    ///         within <c>[50, 1000]</c>; NaN, infinity, negative, and out-of-range values are all rejected.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         豁免只针对整体等于 <c>default</c> 的值：只改动其中部分字段的实例（例如仅把 <see cref="ToneMappingEnabled" /> 置为
    ///         <see langword="true" />）不再等于 <c>default</c>，仍按区间校验，并因 <see cref="PeakNits" /> 为 <c>0</c> 被拒绝。
    ///         全零实例的零值字段在使用期回退，见 <see cref="Banned.Video.Core.Utils.ColorPipelineMath.ComputeHdrToneMapParameters" />。
    ///     </para>
    ///     <para>
    ///         The exemption applies only to a value equal to <c>default</c> as a whole: an instance that changes only some of its fields
    ///         (for example, only <see cref="ToneMappingEnabled" /> set to <see langword="true" />) is no longer <c>default</c>, is still
    ///         validated against the ranges, and is rejected because <see cref="PeakNits" /> is <c>0</c>.
    ///         The zero fields of the all-zero instance are resolved at use time; see
    ///         <see cref="Banned.Video.Core.Utils.ColorPipelineMath.ComputeHdrToneMapParameters" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>实例不等于 <c>default</c>，且 <see cref="ScalingFilter" /> 为未定义值、<see cref="TargetTransfer" /> 不是 sRGB 或 BT.1886，或 <see cref="PeakNits" />、<see cref="TargetNits" /> 不是有限值或超出各自允许范围。</para>
    ///     <para>The instance is not <c>default</c> and <see cref="ScalingFilter" /> is undefined, <see cref="TargetTransfer" /> is neither sRGB nor BT.1886, or <see cref="PeakNits" /> / <see cref="TargetNits" /> is non-finite or outside its allowed range.</para>
    /// </exception>
    public void Validate()
    {
        // 全零实例（default）表示未设置：Bilinear + sRGB 目标，零峰值留待使用期回退。豁免按整体相等判定，局部改动的实例仍走严格校验。
        if (this == default)
            return;

        if (ScalingFilter is not (ScalingFilter.Bilinear or ScalingFilter.CatmullRom))
            throw new ArgumentOutOfRangeException(nameof(ScalingFilter), ScalingFilter, "Undefined scaling filter.");

        if (TargetTransfer is not (TransferFunction.Srgb or TransferFunction.Bt1886))
            throw new ArgumentOutOfRangeException(nameof(TargetTransfer), TargetTransfer, "Target transfer must be sRGB or BT.1886.");

        if (!float.IsFinite(PeakNits) || PeakNits < 100f || PeakNits > 10000f)
            throw new ArgumentOutOfRangeException(nameof(PeakNits), PeakNits, "PeakNits must be finite and within [100, 10000].");

        if (!float.IsFinite(TargetNits) || TargetNits < 50f || TargetNits > 1000f)
            throw new ArgumentOutOfRangeException(nameof(TargetNits), TargetNits, "TargetNits must be finite and within [50, 1000].");
    }

    /// <summary>
    ///     <para>获取推荐的默认渲染选项配置（Catmull-Rom 缩放、1000 / 203 nits、sRGB 目标传输函数、启用 BT.2390）；需要"未设置"语义时使用全零实例 <c>default</c>。</para>
    ///     <para>Gets the recommended default rendering options (Catmull-Rom scaling, 1000 / 203 nits, sRGB target transfer, BT.2390 enabled); use the all-zero <c>default</c> instance for the "unset" semantics.</para>
    /// </summary>
    public static VideoRenderOptions Default => new(ScalingFilter.CatmullRom);
}
