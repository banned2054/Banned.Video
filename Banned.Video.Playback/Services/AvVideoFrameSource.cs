using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback.Models;
using System.Threading.Channels;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>双轨视频有界推拉桥接源：单写单读有界通道在队满时背压等待，绝不丢弃旧帧。</para>
///     <para>Bounded push-to-pull video bridge using a single-writer single-reader channel that waits when full without dropping frames.</para>
/// </summary>
internal sealed class AvVideoFrameSource : IFrameSource<DecodedVideoFrame>
{
    /// <summary>
    ///     <para>默认视频桥接通道容量（帧）。</para>
    ///     <para>Default video bridge channel capacity in frames.</para>
    /// </summary>
    internal const int DefaultCapacity = 3;

    private readonly Channel<DecodedVideoFrame> _channel;
    private int _nominalRateNumerator;
    private int _nominalRateDenominator;
    private int _disposed;
    private PlaybackFault? _fault;

    /// <summary>
    ///     <para>创建指定容量的有界视频桥接源。</para>
    ///     <para>Creates a bounded video bridge source with the specified capacity.</para>
    /// </summary>
    internal AvVideoFrameSource(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _channel = Channel.CreateBounded<DecodedVideoFrame>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    /// <summary>
    ///     <para>桥接通道容量（帧）。</para>
    ///     <para>Bridge channel capacity in frames.</para>
    /// </summary>
    internal int Capacity { get; }

    /// <summary>
    ///     <para>当前滞留在桥接通道内的帧数。</para>
    ///     <para>Number of frames currently queued in the bridge channel.</para>
    /// </summary>
    internal int QueuedCount => _channel.Reader.Count;

    /// <summary>
    ///     <para>记录选中视频轨的标称帧率，供后续逐帧构造计时输入。</para>
    ///     <para>Caches the selected video track nominal frame rate for per-frame timing input.</para>
    /// </summary>
    internal void SetTrackSnapshot(MediaTrackSnapshot tracks)
    {
        int numerator = 0;
        int denominator = 0;
        for (int i = 0; i < tracks.Tracks.Count; i++)
        {
            MediaTrackInfo track = tracks.Tracks[i];
            if (track.Index != tracks.SelectedVideoIndex || track.Video is not { } video) continue;
            if (video.NominalRateNumerator > 0 && video.NominalRateDenominator > 0)
            {
                numerator = video.NominalRateNumerator;
                denominator = video.NominalRateDenominator;
            }
            break;
        }
        _nominalRateNumerator = numerator;
        _nominalRateDenominator = denominator;
    }

    /// <summary>
    ///     <para>返回已就绪的打开结果，不重新打开任何文件。</para>
    ///     <para>Returns an already-open result without reopening any file.</para>
    /// </summary>
    public FrameSourceOpenResult Open(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new FrameSourceOpenResult
            {
                Succeeded = false,
                Fault = new PlaybackFault(PlaybackFaultStage.Open, "视频桥接源已释放。", null, 0)
            };
        }
        if (Volatile.Read(ref _fault) is { } fault)
        {
            return new FrameSourceOpenResult { Succeeded = false, Fault = fault };
        }
        return new FrameSourceOpenResult { Succeeded = true };
    }

    /// <summary>
    ///     <para>非阻塞尝试入队一帧；成功时帧所有权转交桥接通道。</para>
    ///     <para>Attempts a non-blocking enqueue; transfers frame ownership to the bridge channel on success.</para>
    /// </summary>
    internal bool TryPush(DecodedVideoFrame frame) => _channel.Writer.TryWrite(frame);

    /// <summary>
    ///     <para>阻塞推入一帧，队满时响应取消；返回时帧所有权转交通道，抛出异常时所有权仍归调用方。</para>
    ///     <para>Pushes a frame with cancellable backpressure; ownership transfers on return and remains with the caller on throw.</para>
    /// </summary>
    internal void Push(DecodedVideoFrame frame, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_channel.Writer.TryWrite(frame)) return;
            if (!_channel.Writer.WaitToWriteAsync(cancellationToken).AsTask().GetAwaiter().GetResult())
                throw new OperationCanceledException(cancellationToken.IsCancellationRequested ? cancellationToken : default);
        }
    }

    /// <summary>
    ///     <para>标记视频轨正常到达流尾。</para>
    ///     <para>Marks normal video end-of-stream.</para>
    /// </summary>
    internal void Complete() => _channel.Writer.TryComplete();

    /// <summary>
    ///     <para>记录首个故障并立即唤醒等待中的读写两端。</para>
    ///     <para>Records the first fault and wakes blocked writer and reader immediately.</para>
    /// </summary>
    internal void Fail(PlaybackFault fault)
    {
        Interlocked.CompareExchange(ref _fault, fault, null);
        _channel.Writer.TryComplete();
    }

    /// <summary>
    ///     <para>中止桥接写入以唤醒阻塞的读写两端。</para>
    ///     <para>Aborts bridge writing to wake blocked writer and reader.</para>
    /// </summary>
    internal void Abort() => _channel.Writer.TryComplete();

    /// <summary>
    ///     <para>由调度生产者串行取出下一帧并保留原始时间戳与时间基。</para>
    ///     <para>Reads the next frame serially for the scheduler producer while preserving raw PTS and time base.</para>
    /// </summary>
    public FrameSourceReadResult<DecodedVideoFrame> ReadNext(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (Volatile.Read(ref _fault) is { } fault)
                return new FrameSourceReadResult<DecodedVideoFrame> { Status = FrameSourceStatus.Failed, Fault = fault };
            if (_channel.Reader.TryRead(out DecodedVideoFrame? frame))
                return ToReadResult(frame);
            if (!_channel.Reader.WaitToReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult())
            {
                return Volatile.Read(ref _fault) is { } terminal
                    ? new FrameSourceReadResult<DecodedVideoFrame> { Status = FrameSourceStatus.Failed, Fault = terminal }
                    : new FrameSourceReadResult<DecodedVideoFrame> { Status = FrameSourceStatus.EndOfStream };
            }
        }
    }

    /// <summary>
    ///     <para>关闭通道并释放残留帧；仅在读取端退出或从未启动后执行一次。</para>
    ///     <para>Completes the channel and disposes residual frames once the reader has exited or never started.</para>
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _channel.Writer.TryComplete();
        while (_channel.Reader.TryRead(out DecodedVideoFrame? frame))
        {
            frame.Dispose();
        }
    }

    /// <summary>
    ///     <para>将解码帧封装为调度帧读取结果，保留原始 PTS 与时间基。</para>
    ///     <para>Wraps a decoded frame into a read result while preserving raw PTS and time base.</para>
    /// </summary>
    private FrameSourceReadResult<DecodedVideoFrame> ToReadResult(DecodedVideoFrame frame)
    {
        long frameBytes = 0;
        for (int i = 0; i < frame.PlaneCount; i++) frameBytes += frame.GetPlane(i).Length;
        bool hasRate = frame.NominalRateNumerator > 0 && frame.NominalRateDenominator > 0;
        return new FrameSourceReadResult<DecodedVideoFrame>
        {
            Status = FrameSourceStatus.Frame,
            Frame = frame,
            Timing = new FrameTimingInput(
                frame.RawPts,
                frame.TimeBaseNumerator,
                frame.TimeBaseDenominator,
                frame.Duration,
                hasRate ? frame.NominalRateNumerator : _nominalRateNumerator,
                hasRate ? frame.NominalRateDenominator : _nominalRateDenominator),
            FrameBytes = frameBytes
        };
    }
}
