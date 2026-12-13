using Banned.Video.FFmpeg.Models;

namespace Banned.Video.FFmpeg;

/// <summary>
///     <para>一帧独立持有的解码视频：像素数据位于本会话的托管缓冲，调用方取得唯一所有权并在用完后释放。</para>
///     <para>A decoded video frame held independently: pixel data lives in a managed buffer of this session, and the caller takes sole ownership and disposes it after use.</para>
/// </summary>
/// <remarks>
///     <para>
///         数据在解码器交出帧的那一刻已逐行复制到托管缓冲，不保留任何接收对象指针。同一时间只有一个
///         <see cref="DecodedVideoFrame" /> 占用一个池槽；释放后池槽可被后续帧复用，调用方不得再访问先前的跨度。
///         本层不引用核心层：<see cref="GetPlaneWidth" />、<see cref="GetPlaneHeight" /> 与 <see cref="GetPlaneRowBytes" />
///         逐项镜像核心层 <c>VideoFrameDescriptor</c> 的同名方法，核心层描述符与 <c>VideoFrameData</c> 视图由提交侧在同步
///         提交期间构造。释放可在任意线程调用且重复调用无害。
///     </para>
///     <para>
///         Pixel data is copied row by row into the managed buffer at the moment the decoder yields the frame; no receiving-object
///         pointer is kept. A pool slot is occupied by exactly one <see cref="DecodedVideoFrame" /> at a time and becomes reusable
///         after it is disposed, so the caller must not touch earlier spans afterwards. This layer does not reference the core
///         layer: <see cref="GetPlaneWidth" />, <see cref="GetPlaneHeight" /> and <see cref="GetPlaneRowBytes" /> mirror the
///         same-named methods of the core <c>VideoFrameDescriptor</c> item by item, and the submitting side builds the core
///         descriptor and the <c>VideoFrameData</c> view during the synchronous submission. Disposal may be called from any
///         thread and is harmless when repeated.
///     </para>
/// </remarks>
internal sealed class DecodedVideoFrame : IDisposable
{
    private MediaFrameSlot? _slot;

    /// <summary>
    ///     <para>由会话在填充完池槽后构造。</para>
    ///     <para>Constructed by the session after the pool slot has been filled.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>已填充像素数据的池槽，所有权随之转移。</para>
    ///     <para>The pool slot holding the pixel data; ownership transfers with it.</para>
    /// </param>
    /// <param name="hdr">
    ///     <para>合并并通过有效性检查的 HDR 静态元数据；非 PQ / HLG 帧为 <see cref="MediaHdrMetadata.None" />。</para>
    ///     <para>Merged and validated HDR static metadata; <see cref="MediaHdrMetadata.None" /> for non-PQ / HLG frames.</para>
    /// </param>
    /// <param name="rawPts">
    ///     <para>流时间基单位的原始呈现时间戳，未知为 <see cref="long.MinValue" />。</para>
    ///     <para>Raw presentation timestamp in stream time base units, or <see cref="long.MinValue" /> when unknown.</para>
    /// </param>
    /// <param name="timeBaseNumerator">
    ///     <para>流时间基分子。</para>
    ///     <para>Numerator of the stream time base.</para>
    /// </param>
    /// <param name="timeBaseDenominator">
    ///     <para>流时间基分母。</para>
    ///     <para>Denominator of the stream time base.</para>
    /// </param>
    /// <param name="duration">
    ///     <para>流时间基单位的帧时长，零表示未知。</para>
    ///     <para>Frame duration in stream time base units; zero means unknown.</para>
    /// </param>
    /// <param name="nominalRateNumerator">
    ///     <para>标称帧率分子，零表示未知。</para>
    ///     <para>Numerator of the nominal frame rate; zero means unknown.</para>
    /// </param>
    /// <param name="nominalRateDenominator">
    ///     <para>标称帧率分母，零表示未知。</para>
    ///     <para>Denominator of the nominal frame rate; zero means unknown.</para>
    /// </param>
    /// <param name="sarNumerator">
    ///     <para>约分后的像素宽高比分子，零表示未知。</para>
    ///     <para>Reduced numerator of the sample aspect ratio; zero means unknown.</para>
    /// </param>
    /// <param name="sarDenominator">
    ///     <para>约分后的像素宽高比分母，零表示未知。</para>
    ///     <para>Reduced denominator of the sample aspect ratio; zero means unknown.</para>
    /// </param>
    /// <param name="color">
    ///     <para>已合并默认值、逐字段带来源的颜色信息。</para>
    ///     <para>Color information with defaults applied and a per-field source.</para>
    /// </param>
    /// <param name="diagnostic">
    ///     <para>已明确但无法表示的值等诊断，无则为 null。</para>
    ///     <para>Diagnostics such as explicit but unrepresentable values; null when there is none.</para>
    /// </param>
    internal DecodedVideoFrame(
        MediaFrameSlot slot, MediaHdrMetadata hdr, long rawPts, int timeBaseNumerator, int timeBaseDenominator, long duration,
        int nominalRateNumerator, int nominalRateDenominator, int sarNumerator, int sarDenominator,
        MediaColorInfo color, string? diagnostic)
    {
        _slot = slot;
        Hdr = hdr;
        RawPts = rawPts;
        TimeBaseNumerator = timeBaseNumerator;
        TimeBaseDenominator = timeBaseDenominator;
        Duration = duration;
        NominalRateNumerator = nominalRateNumerator;
        NominalRateDenominator = nominalRateDenominator;
        SarNumerator = sarNumerator;
        SarDenominator = sarDenominator;
        Color = color;
        Diagnostic = diagnostic;
    }

    /// <summary>
    ///     <para>帧亮度平面宽度（像素）。</para>
    ///     <para>Frame luma plane width in pixels.</para>
    /// </summary>
    public int Width => Slot.Geometry.Width;

    /// <summary>
    ///     <para>帧亮度平面高度（像素）。</para>
    ///     <para>Frame luma plane height in pixels.</para>
    /// </summary>
    public int Height => Slot.Geometry.Height;

    /// <summary>
    ///     <para>帧的像素内存布局格式。</para>
    ///     <para>Pixel memory layout format of the frame.</para>
    /// </summary>
    public MediaPixelFormat PixelFormat => Slot.Geometry.PixelFormat;

    /// <summary>
    ///     <para>合并并通过有效性检查的 HDR 静态元数据（单位 nit）；非 PQ / HLG 帧为 <see cref="MediaHdrMetadata.None" />。</para>
    ///     <para>Merged and validated HDR static metadata in nits; <see cref="MediaHdrMetadata.None" /> for non-PQ / HLG frames.</para>
    /// </summary>
    public MediaHdrMetadata Hdr { get; }

    /// <summary>
    ///     <para>像素格式包含的平面数量。</para>
    ///     <para>Number of planes of the pixel format.</para>
    /// </summary>
    public int PlaneCount => Slot.Geometry.PlaneCount;

    /// <summary>
    ///     <para>流时间基单位的原始呈现时间戳；未知为 <see cref="long.MinValue" />。</para>
    ///     <para>Raw presentation timestamp in stream time base units; <see cref="long.MinValue" /> when unknown.</para>
    /// </summary>
    public long RawPts { get; }

    /// <summary>
    ///     <para>流时间基分子。</para>
    ///     <para>Numerator of the stream time base.</para>
    /// </summary>
    public int TimeBaseNumerator { get; }

    /// <summary>
    ///     <para>流时间基分母。</para>
    ///     <para>Denominator of the stream time base.</para>
    /// </summary>
    public int TimeBaseDenominator { get; }

    /// <summary>
    ///     <para>流时间基单位的帧时长；零表示未知。</para>
    ///     <para>Frame duration in stream time base units; zero means unknown.</para>
    /// </summary>
    public long Duration { get; }

    /// <summary>
    ///     <para>标称帧率分子；零表示未知。</para>
    ///     <para>Numerator of the nominal frame rate; zero means unknown.</para>
    /// </summary>
    public int NominalRateNumerator { get; }

    /// <summary>
    ///     <para>标称帧率分母；零表示未知。</para>
    ///     <para>Denominator of the nominal frame rate; zero means unknown.</para>
    /// </summary>
    public int NominalRateDenominator { get; }

    /// <summary>
    ///     <para>约分后的像素宽高比分子；零表示未知。</para>
    ///     <para>Reduced numerator of the sample aspect ratio; zero means unknown.</para>
    /// </summary>
    public int SarNumerator { get; }

    /// <summary>
    ///     <para>约分后的像素宽高比分母；零表示未知。</para>
    ///     <para>Reduced denominator of the sample aspect ratio; zero means unknown.</para>
    /// </summary>
    public int SarDenominator { get; }

    /// <summary>
    ///     <para>已合并默认值的颜色信息：帧级有效值优先，其次流级，其次默认策略，每个字段带来源。</para>
    ///     <para>Color information with defaults applied: a valid frame value first, then the stream value, then the default policy, with a per-field source.</para>
    /// </summary>
    public MediaColorInfo Color { get; }

    /// <summary>
    ///     <para>已明确但无法表示的值等诊断；无则为 null。</para>
    ///     <para>Diagnostics such as explicit but unrepresentable values; null when there is none.</para>
    /// </summary>
    public string? Diagnostic { get; }

    /// <summary>
    ///     <para>全部平面的有效像素字节总数，不含行尾填充。</para>
    ///     <para>Total active pixel bytes of all planes, excluding row padding.</para>
    /// </summary>
    public long TotalBytes => Slot.ActiveBytes;

    /// <summary>
    ///     <para>帧是否已释放。</para>
    ///     <para>Whether the frame has been disposed.</para>
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _slot) is null;

    private MediaFrameSlot Slot => Volatile.Read(ref _slot) ?? throw new ObjectDisposedException(nameof(DecodedVideoFrame));

    /// <summary>
    ///     <para>获取指定平面的有效像素宽度；逐项镜像核心层 <c>VideoFrameDescriptor.GetPlaneWidth</c> 的规则。</para>
    ///     <para>Gets the active pixel width of the specified plane, mirroring the rules of the core <c>VideoFrameDescriptor.GetPlaneWidth</c> item by item.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Plane index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度宽度，色度平面返回色度宽度。</para>
    ///     <para>Luma width for plane 0, or chroma width for chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>平面索引越界。</para>
    ///     <para>The plane index is out of range.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    public int GetPlaneWidth(int planeIndex) => Slot.Geometry.GetPlaneWidth(planeIndex);

    /// <summary>
    ///     <para>获取指定平面的有效像素高度；逐项镜像核心层 <c>VideoFrameDescriptor.GetPlaneHeight</c> 的规则。</para>
    ///     <para>Gets the active pixel height of the specified plane, mirroring the rules of the core <c>VideoFrameDescriptor.GetPlaneHeight</c> item by item.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Plane index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>平面 0 返回亮度高度，色度平面返回色度高度。</para>
    ///     <para>Luma height for plane 0, or chroma height for chroma planes.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>平面索引越界。</para>
    ///     <para>The plane index is out of range.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    public int GetPlaneHeight(int planeIndex) => Slot.Geometry.GetPlaneHeight(planeIndex);

    /// <summary>
    ///     <para>获取指定平面每行不含行尾填充的有效字节数；逐项镜像核心层 <c>VideoFrameDescriptor.GetPlaneRowBytes</c> 的规则。</para>
    ///     <para>Gets the active byte count per row of the specified plane, excluding padding, mirroring the rules of the core <c>VideoFrameDescriptor.GetPlaneRowBytes</c> item by item.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>从零开始的平面索引。</para>
    ///     <para>Plane index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>该平面单行有效像素所占用的字节数。</para>
    ///     <para>Number of active pixel bytes per row in the plane.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>平面索引越界。</para>
    ///     <para>The plane index is out of range.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    public int GetPlaneRowBytes(int planeIndex) => Slot.Geometry.GetPlaneRowBytes(planeIndex);

    /// <summary>
    ///     <para>获取指定平面的有效字节，长度为 <c>(行数 − 1) × 步长 + 行字节数</c>。</para>
    ///     <para>Gets the active bytes of the given plane, <c>(rows − 1) × stride + rowBytes</c> long.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>平面索引，从零开始。</para>
    ///     <para>Plane index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>平面数据跨度，行间可含步长填充。</para>
    ///     <para>Span of the plane data; rows may be separated by stride padding.</para>
    /// </returns>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    public ReadOnlySpan<byte> GetPlane(int planeIndex) => Slot.Planes[planeIndex];

    /// <summary>
    ///     <para>获取指定平面的托管步长，恒为非负。</para>
    ///     <para>Gets the managed stride of the given plane; never negative.</para>
    /// </summary>
    /// <param name="planeIndex">
    ///     <para>平面索引，从零开始。</para>
    ///     <para>Plane index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>步长字节数。</para>
    ///     <para>Stride in bytes.</para>
    /// </returns>
    public int GetPlaneStride(int planeIndex) => Slot.Strides[planeIndex];

    /// <summary>
    ///     <para>归还池槽；重复调用无害，但只归还一次。会话已释放时槽被直接丢弃。</para>
    ///     <para>Returns the pool slot; repeated calls are harmless but it is returned only once. The slot is dropped when the session is already disposed.</para>
    /// </summary>
    public void Dispose()
    {
        MediaFrameSlot? slot = Interlocked.Exchange(ref _slot, null);
        slot?.Owner.Return(slot);
    }
}
