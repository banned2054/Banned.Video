using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>以真实解码会话为后台帧源：把 <see cref="MediaVideoReader" /> 的一次打开与逐帧读取适配成调度核心的帧源契约。</para>
///     <para>A background frame source backed by a real decoding session: it adapts one open and the frame-by-frame reads of a <see cref="MediaVideoReader" /> to the frame source contract of the scheduling core.</para>
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Open" /> 与 <see cref="ReadNext" /> 由调度核心在生产者线程上串行调用，并直接转给解码会话，两者共用同一条线程契约。
///         从帧源取得的每一帧由调度核心取得唯一所有权并恰好释放一次。<see cref="Dispose" /> 可从任意线程调用：解码会话正在打开或
///         读取时，释放被推迟到该次调用返回之后，绝不在原生调用进行期间释放仍在使用的上下文。稳态读取路径零堆分配，故障对象只在实际出错时分配。
///     </para>
///     <para>
///         <see cref="Open" /> and <see cref="ReadNext" /> are called serially by the scheduling core on its producer thread and are forwarded
///         straight to the decoding session, so both share its threading contract. The scheduling core takes sole ownership of every frame
///         obtained from the source and disposes it exactly once. <see cref="Dispose" /> may be called from any thread: while the decoding
///         session is opening or reading, the release is deferred until that call returns, so a context still in use is never released during a
///         native call. The steady-state read path does not allocate, and fault objects are allocated only when something actually fails.
///     </para>
/// </remarks>
internal sealed class MediaVideoFrameSource : IFrameSource<DecodedVideoFrame>
{
    // 状态字的两个位：解码会话正被调用 / 已请求释放。进入、退出与释放各是一次原子读改写，并以同一份「之前的值」判定先后，
    // 因而「进入调用」与「请求释放」并发时至少有一方看到对方，原生调用与释放不会重叠。
    private const int InCall = 1;
    private const int DisposeRequested = 2;

    private readonly string _path;
    private readonly MediaVideoReader _reader;

    // 打开结果以单个引用发布，其他线程读到的 Tracks 与 OpenResult 因此始终是同一份完整快照。
    private OpenOutcome? _outcome;
    private int _nominalRateNumerator;
    private int _nominalRateDenominator;
    private int _state;
    private int _readerReleased;

    /// <summary>
    ///     <para>创建尚未打开的帧源，并取得解码会话的所有权。</para>
    ///     <para>Creates a frame source that has not opened anything yet and takes ownership of the decoding session.</para>
    /// </summary>
    /// <param name="path">
    ///     <para>本地媒体文件的路径；是否可用由打开时的解码会话判定，这里不访问文件系统。</para>
    ///     <para>Path of a local media file; whether it is usable is decided by the decoding session at open time, and the file system is not touched here.</para>
    /// </param>
    /// <param name="reader">
    ///     <para>仅供测试注入的解码会话，用于在会话结束后读取诊断；省略时新建。</para>
    ///     <para>The decoding session, injectable for tests only so that diagnostics stay readable after the session; a new one is created when omitted.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="path" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="path" /> is <see langword="null" />.</para>
    /// </exception>
    public MediaVideoFrameSource(string path, MediaVideoReader? reader = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        _path = path;
        _reader = reader ?? new MediaVideoReader();
    }

    /// <summary>
    ///     <para>最近一次打开得到的轨道快照；打开成功后非空，尚未打开或打开失败时为 <see langword="null" />。</para>
    ///     <para>The track snapshot of the most recent open; non-null once an open succeeded, and <see langword="null" /> before any open or after a failed one.</para>
    /// </summary>
    public MediaTrackSnapshot? Tracks => Volatile.Read(ref _outcome)?.Result.Tracks;

    /// <summary>
    ///     <para>最近一次打开的完整结果，含失败原因；<see cref="Open" /> 返回之前为 <see langword="null" />。</para>
    ///     <para>The complete result of the most recent open, including the failure reason; <see langword="null" /> until <see cref="Open" /> has returned.</para>
    /// </summary>
    public MediaOpenResult? OpenResult => Volatile.Read(ref _outcome)?.Result;

    /// <summary>
    ///     <para>打开解码会话并读出轨道快照；失败时不抛出异常，而是带回 <see cref="PlaybackFaultStage.Open" /> 阶段的故障。</para>
    ///     <para>Opens the decoding session and reads the track snapshot; a failure does not throw but returns a fault at the <see cref="PlaybackFaultStage.Open" /> stage.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>取消令牌，转交给解码会话。</para>
    ///     <para>Cancellation token, forwarded to the decoding session.</para>
    /// </param>
    /// <returns>
    ///     <para>
    ///         成功时 <c>Succeeded</c> 为 true 且 <see cref="Tracks" /> 非空；失败时的故障消息保留错误类别名称、原文与补充细节，
    ///         原生错误码原样带出，完整错误同时保存在 <see cref="OpenResult" />。解码会话抛出的异常不被本方法吞掉，原样上抛给调度核心。
    ///     </para>
    ///     <para>
    ///         <c>Succeeded</c> is true and <see cref="Tracks" /> is non-null on success; on failure the fault message keeps the error category
    ///         name, the original text and the supplementary detail, the native error code is carried unchanged, and the complete error is also
    ///         kept in <see cref="OpenResult" />. An exception thrown by the decoding session is not swallowed here and propagates to the scheduling core.
    ///     </para>
    /// </returns>
    public FrameSourceOpenResult Open(CancellationToken cancellationToken)
    {
        if ((Interlocked.Or(ref _state, InCall) & DisposeRequested) != 0)
        {
            Interlocked.And(ref _state, ~InCall);
            return DisposedOpen();
        }

        try
        {
            MediaOpenResult result = _reader.Open(_path, cancellationToken);
            Volatile.Write(ref _outcome, new OpenOutcome(result));
            if (!result.Succeeded)
                return new FrameSourceOpenResult { Succeeded = false, Fault = ToFault(PlaybackFaultStage.Open, result.Error) };

            // 标称帧率取选中视频轨的流级取值，打开后缓存；逐帧读取时不再查找，也不分配。
            MediaTrackSnapshot tracks = result.Tracks!;
            MediaVideoTrackInfo? video = FindVideo(tracks, tracks.SelectedVideoIndex);
            int numerator = video?.NominalRateNumerator ?? 0, denominator = video?.NominalRateDenominator ?? 0;
            if (numerator <= 0 || denominator <= 0) numerator = denominator = 0;
            _nominalRateNumerator = numerator;
            _nominalRateDenominator = denominator;
            return new FrameSourceOpenResult { Succeeded = true };
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>
    ///     <para>读取下一帧并换算帧计时输入：原始时间戳、时间基与时长直接取自帧，标称帧率取选中视频轨，持有字节数包含平面行间填充。</para>
    ///     <para>Reads the next frame and derives its timing input: the raw timestamp, time base and duration come straight from the frame, the nominal rate from the selected video track and the held byte count from all planes including inter-row padding.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>取消令牌，转交给解码会话。</para>
    ///     <para>Cancellation token, forwarded to the decoding session.</para>
    /// </param>
    /// <returns>
    ///     <para>
    ///         取得一帧时 <c>Frame</c> 非空且调用方取得唯一所有权；正常结束为 <see cref="FrameSourceStatus.EndOfStream" />；
    ///         读取失败与取消都是 <see cref="FrameSourceStatus.Failed" />，故障阶段为 <see cref="PlaybackFaultStage.Read" />。
    ///     </para>
    ///     <para>
    ///         <c>Frame</c> is non-null when a frame was produced and the caller takes sole ownership; a normal end is
    ///         <see cref="FrameSourceStatus.EndOfStream" />; both a failed read and a cancellation are <see cref="FrameSourceStatus.Failed" />
    ///         with the fault at the <see cref="PlaybackFaultStage.Read" /> stage.
    ///     </para>
    /// </returns>
    public FrameSourceReadResult<DecodedVideoFrame> ReadNext(CancellationToken cancellationToken)
    {
        if ((Interlocked.Or(ref _state, InCall) & DisposeRequested) != 0)
        {
            Interlocked.And(ref _state, ~InCall);
            return DisposedRead();
        }

        DecodedVideoFrame? frame = null;
        try
        {
            MediaReadResult result = _reader.ReadNext(cancellationToken);
            frame = result.Frame;
            if (result.Status == MediaReadStatus.Frame && frame is not null)
            {
                long frameBytes = 0;
                for (int plane = 0; plane < frame.PlaneCount; plane++) frameBytes += frame.GetPlane(plane).Length;

                return new FrameSourceReadResult<DecodedVideoFrame>
                {
                    Status = FrameSourceStatus.Frame,
                    Frame = frame,
                    Timing = new FrameTimingInput(frame.RawPts, frame.TimeBaseNumerator, frame.TimeBaseDenominator, frame.Duration, _nominalRateNumerator, _nominalRateDenominator),
                    FrameBytes = frameBytes
                };
            }

            if (result.Status == MediaReadStatus.EndOfStream) return new FrameSourceReadResult<DecodedVideoFrame> { Status = FrameSourceStatus.EndOfStream };
            return new FrameSourceReadResult<DecodedVideoFrame>
            {
                Status = FrameSourceStatus.Failed,
                // 取消的类别保留在故障消息里；会话是否已被取消由调度核心结合自身终态解释。
                Fault = result.Status == MediaReadStatus.Failed || result.Status == MediaReadStatus.Canceled
                    ? ToFault(PlaybackFaultStage.Read, result.Error)
                    : new PlaybackFault(PlaybackFaultStage.Read, "解码会话返回了没有帧的结果。", null, 0)
            };
        }
        finally
        {
            try
            {
                ExitCall();
            }
            catch
            {
                // 延迟释放失败会中断返回，调用方无法接管本帧。
                frame?.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    ///     <para>释放帧源与解码会话；幂等，解码会话最多被释放一次。在途未归还的帧此后仍可安全读取与释放。</para>
    ///     <para>Releases the frame source and the decoding session; idempotent, and the decoding session is released at most once. Outstanding frames can still be read and disposed safely afterwards.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         解码会话正在被 <see cref="Open" /> 或 <see cref="ReadNext" /> 调用时，释放被推迟到该次调用返回之后，由调用线程执行；
    ///         其余情况下在调用线程上立即释放。
    ///     </para>
    ///     <para>
    ///         While <see cref="Open" /> or <see cref="ReadNext" /> is calling into the decoding session, the release is deferred until that
    ///         call returns and is performed by the calling thread; otherwise it happens immediately on the disposing thread.
    ///     </para>
    /// </remarks>
    public void Dispose()
    {
        if ((Interlocked.Or(ref _state, DisposeRequested) & InCall) == 0) ReleaseReader();
    }

    // 解码会话调用结束时清除「正在调用」位；期间有人请求过释放则在此归还。
    private void ExitCall()
    {
        if ((Interlocked.And(ref _state, ~InCall) & DisposeRequested) != 0) ReleaseReader();
    }

    private void ReleaseReader()
    {
        if (Interlocked.Exchange(ref _readerReleased, 1) != 0) return;
        _reader.Dispose();
        if (_reader.CleanupFault is { } fault) throw new InvalidOperationException(fault);
    }

    // 按流索引查找选中视频轨的参数；快照未收录该轨时返回 null，标称帧率随之记为未知。
    private static MediaVideoTrackInfo? FindVideo(MediaTrackSnapshot tracks, int streamIndex)
    {
        foreach (MediaTrackInfo track in tracks.Tracks)
            if (track.Index == streamIndex) return track.Video;
        return null;
    }

    // 故障消息保留错误类别名称、原文与补充细节，原生错误码原样带出；这里没有托管异常，Exception 为 null。
    private static PlaybackFault ToFault(PlaybackFaultStage stage, MediaError error) =>
        new(stage, error.Detail is null ? $"{error.Kind}: {error.Message}" : $"{error.Kind}: {error.Message} 细节: {error.Detail}", null, error.NativeErrorCode);

    private static FrameSourceOpenResult DisposedOpen() =>
        new() { Succeeded = false, Fault = new PlaybackFault(PlaybackFaultStage.Open, "帧源已释放，不再打开解码会话。", null, 0) };

    private static FrameSourceReadResult<DecodedVideoFrame> DisposedRead() =>
        new() { Status = FrameSourceStatus.Failed, Fault = new PlaybackFault(PlaybackFaultStage.Read, "帧源已释放，不再读取解码会话。", null, 0) };

    private sealed record OpenOutcome(MediaOpenResult Result);
}
