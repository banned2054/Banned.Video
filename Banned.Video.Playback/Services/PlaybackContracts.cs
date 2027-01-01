using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>调度线程读取的媒体时间源，与单调测量时钟独立。</para>
///     <para>Scheduler media time source independent of the monotonic measurement clock.</para>
/// </summary>
internal interface IMediaClockSource
{
    /// <summary>
    ///     <para>读取相对共同原点的百纳秒刻度，无有效位置时返回假。</para>
    ///     <para>Reads 100 ns ticks relative to the shared origin, returning false without a valid position.</para>
    /// </summary>
    bool TryGetMediaTicks(out long ticks);
}

/// <summary>
///     <para>播放调度使用的单调时钟。只要求读数单调不减，测试可注入手动推进的实现。</para>
///     <para>The monotonic clock used by playback scheduling. Readings only need to be non-decreasing; tests may inject a manually advanced implementation.</para>
/// </summary>
internal interface IPlaybackClock
{
    /// <summary>
    ///     <para>当前单调读数（100 ns 滴答）。</para>
    ///     <para>The current monotonic reading in 100 ns ticks.</para>
    /// </summary>
    long Now { get; }
}

/// <summary>
///     <para>帧源打开的结果。</para>
///     <para>The result of opening a frame source.</para>
/// </summary>
internal struct FrameSourceOpenResult
{
    /// <summary>
    ///     <para>是否打开成功。</para>
    ///     <para>Whether the open succeeded.</para>
    /// </summary>
    public bool Succeeded;

    /// <summary>
    ///     <para>仅打开失败时非空。</para>
    ///     <para>Non-null only when the open failed.</para>
    /// </summary>
    public PlaybackFault? Fault;
}

/// <summary>
///     <para>单次读取的结果类别。</para>
///     <para>The outcome of a single read.</para>
/// </summary>
internal enum FrameSourceStatus
{
    /// <summary>
    ///     <para>取得一帧。</para>
    ///     <para>A frame was produced.</para>
    /// </summary>
    Frame,

    /// <summary>
    ///     <para>流已正常读完。</para>
    ///     <para>The stream ended normally.</para>
    /// </summary>
    EndOfStream,

    /// <summary>
    ///     <para>读取失败。</para>
    ///     <para>The read failed.</para>
    /// </summary>
    Failed
}

/// <summary>
///     <para>单次读取的结果。</para>
///     <para>The result of a single read.</para>
    /// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
internal struct FrameSourceReadResult<TFrame>
{
    /// <summary>
    ///     <para>结果类别。</para>
    ///     <para>The outcome category.</para>
    /// </summary>
    public FrameSourceStatus Status;

    /// <summary>
    ///     <para>仅 <see cref="FrameSourceStatus.Frame" /> 时非空，调用方取得唯一所有权，用完必须 <c>Dispose</c>。</para>
    ///     <para>Non-null only for <see cref="FrameSourceStatus.Frame" />; the caller takes sole ownership and must <c>Dispose</c> it when done.</para>
    /// </summary>
    public TFrame? Frame;

    /// <summary>
    ///     <para>该帧的原始时间信息。</para>
    ///     <para>Raw timing information of the frame.</para>
    /// </summary>
    public FrameTimingInput Timing;

    /// <summary>
    ///     <para>该帧持有的平面字节数，用于峰值统计。</para>
    ///     <para>Plane bytes held by the frame, used for peak statistics.</para>
    /// </summary>
    public long FrameBytes;

    /// <summary>
    ///     <para>仅 <see cref="FrameSourceStatus.Failed" /> 时非空。</para>
    ///     <para>Non-null only for <see cref="FrameSourceStatus.Failed" />.</para>
    /// </summary>
    public PlaybackFault? Fault;
}

/// <summary>
///     <para>帧源：由生产者线程打开并循环读取。实现负责原生对象的生命周期，只把可释放的帧所有权交给调用方。</para>
///     <para>A frame source, opened and read in a loop by the producer thread. Implementations own the native object lifetime and hand releasable frame ownership to the caller.</para>
/// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
internal interface IFrameSource<TFrame> : IDisposable where TFrame : class, IDisposable
{
    /// <summary>
    ///     <para>打开源并完成读取前的准备。由生产者线程调用一次。</para>
    ///     <para>Opens the source and prepares it for reading. Called once by the producer thread.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>取消令牌；取消时应尽快返回。</para>
    ///     <para>A cancellation token; return promptly once it is cancelled.</para>
    /// </param>
    /// <returns>
    ///     <para>打开结果，失败时带故障信息。</para>
    ///     <para>The open result, carrying the fault on failure.</para>
    /// </returns>
    FrameSourceOpenResult Open(CancellationToken cancellationToken);

    /// <summary>
    ///     <para>读取下一帧。由生产者线程循环调用，直到返回结束或失败。</para>
    ///     <para>Reads the next frame. Called in a loop by the producer thread until it reports the end or a failure.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>取消令牌；取消时应尽快返回结束或失败。</para>
    ///     <para>A cancellation token; return the end or a failure promptly once it is cancelled.</para>
    /// </param>
    /// <returns>
    ///     <para>读取结果。返回帧时调用方取得该帧的唯一所有权。</para>
    ///     <para>The read result. When a frame is returned, the caller takes sole ownership of it.</para>
    /// </returns>
    FrameSourceReadResult<TFrame> ReadNext(CancellationToken cancellationToken);
}

/// <summary>
///     <para>单次提交的结果类别。</para>
///     <para>The outcome of a single submission.</para>
/// </summary>
internal enum FrameSubmitStatus
{
    /// <summary>
    ///     <para>提交端已接受：返回即视为源帧数据已被复制或接管。</para>
    ///     <para>Accepted by the submitter: once the call returns, the source frame data is regarded as copied or taken over.</para>
    /// </summary>
    Accepted,

    /// <summary>
    ///     <para>GPU 暂忙，帧未被接受，稍后可重试。</para>
    ///     <para>The GPU is busy; the frame was not accepted and may be retried later.</para>
    /// </summary>
    Busy,

    /// <summary>
    ///     <para>提交端拒绝该帧，且不应重试。</para>
    ///     <para>The submitter refused the frame; it should not be retried.</para>
    /// </summary>
    Rejected,

    /// <summary>
    ///     <para>提交失败。</para>
    ///     <para>The submission failed.</para>
    /// </summary>
    Failed
}

/// <summary>
///     <para>单次提交的结果。</para>
///     <para>The result of a single submission.</para>
/// </summary>
internal struct FrameSubmitResult
{
    /// <summary>
    ///     <para>结果类别。</para>
    ///     <para>The outcome category.</para>
    /// </summary>
    public FrameSubmitStatus Status;

    /// <summary>
    ///     <para>仅 <see cref="FrameSubmitStatus.Failed" /> 时非空。</para>
    ///     <para>Non-null only for <see cref="FrameSubmitStatus.Failed" />.</para>
    /// </summary>
    public PlaybackFault? Fault;
}

/// <summary>
///     <para>帧提交端。调用为同步调用：返回即视为源帧数据已被复制或接管，调用方随后释放源帧引用。</para>
///     <para>A frame submitter. Calls are synchronous: once a call returns, the source frame data is regarded as copied or taken over and the caller then releases the source frame.</para>
/// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
internal interface IFrameSubmitter<TFrame> where TFrame : class, IDisposable
{
    /// <summary>
    ///     <para>提交一帧。抛出的异常按 <see cref="FrameSubmitStatus.Failed" /> 处理并保留为首个原因。</para>
    ///     <para>Submits one frame. A thrown exception is treated as <see cref="FrameSubmitStatus.Failed" /> and kept as the first cause.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待提交的帧。</para>
    ///     <para>The frame to submit.</para>
    /// </param>
    /// <param name="frameIndex">
    ///     <para>该帧在会话内的序号。</para>
    ///     <para>The frame's index within the session.</para>
    /// </param>
    /// <returns>
    ///     <para>提交结果。</para>
    ///     <para>The submission result.</para>
    /// </returns>
    FrameSubmitResult Submit(TFrame frame, long frameIndex);
}

/// <summary>
///     <para>提供播放统计快照的来源。</para>
///     <para>A source of playback statistics snapshots.</para>
/// </summary>
internal interface IPlaybackStatisticsSource
{
    /// <summary>
    ///     <para>当前统计快照。</para>
    ///     <para>The current statistics snapshot.</para>
    /// </summary>
    PlaybackStatistics Statistics { get; }
}
