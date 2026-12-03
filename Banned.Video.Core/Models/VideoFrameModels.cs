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
    ///     <para>校验帧尺寸、4:2:0 偶数宽高约束以及全部色彩枚举字段的合法性。</para>
    ///     <para>Validates frame dimensions, 4:2:0 even-dimension requirements, and all color metadata enum fields.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、4:2:0 宽高不为偶数，或任一枚举字段为未定义值。</para>
    ///     <para>Width or height is non-positive, odd for 4:2:0 formats, or any enum field is undefined.</para>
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
public readonly record struct VideoRenderOptions
{
    /// <summary>
    ///     <para>使用默认渲染选项初始化实例。</para>
    ///     <para>Initializes an instance with default rendering options.</para>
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
    ///     <para>获取或初始化分辨率缩放采用的插值滤镜，默认为 <see cref="ScalingFilter.CatmullRom" />。</para>
    ///     <para>Gets or initializes the interpolation filter used for resolution scaling; defaults to <see cref="ScalingFilter.CatmullRom" />.</para>
    /// </summary>
    public ScalingFilter ScalingFilter { get; init; } = ScalingFilter.CatmullRom;

    /// <summary>
    ///     <para>获取推荐的默认渲染选项配置。</para>
    ///     <para>Gets the recommended default rendering options configuration.</para>
    /// </summary>
    public static VideoRenderOptions Default => new(ScalingFilter.CatmullRom);
}
