using System.Runtime.InteropServices;
using System.Text;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg;

/// <summary>
///     <para>本地媒体的持续视频软解会话：打开并选取视频轨，逐帧返回独立持有的解码帧，最后排空并释放。</para>
///     <para>Continuous video software decoding session for local media: opens and selects a video track, yields independently held decoded frames one by one, then drains and releases.</para>
/// </summary>
/// <remarks>
///     <para>
///         <b>线程契约</b>：<see cref="Open" />、<see cref="ReadNext" />、<see cref="Dispose" /> 与
///         <see cref="SetStageHook" /> 只在同一个生产者线程上串行调用，彼此不得并发；调用方必须保证
///         <see cref="Dispose" /> 不与 <see cref="ReadNext" /> 并发，也不从其他线程释放仍在使用的上下文。
///         <see cref="DecodedVideoFrame.Dispose" /> 可在任意线程调用。本层只解码选中的视频轨：不初始化音频
///         解码器、重采样器或输出设备，非目标轨的数据包读到后立即解除引用并丢弃。
///     </para>
///     <para>
///         <b>Threading contract</b>: <see cref="Open" />, <see cref="ReadNext" />, <see cref="Dispose" /> and
///         <see cref="SetStageHook" /> are called serially on one producer thread and never concurrently; the caller must
///         guarantee that <see cref="Dispose" /> does not overlap <see cref="ReadNext" /> and that a context still in use is
///         never released from another thread. <see cref="DecodedVideoFrame.Dispose" /> may be called from any thread. Only
///         the selected video track is decoded: no audio decoder, resampler or output device is initialized, and packets of
///         other tracks are unreferenced and dropped as soon as they are read.
///     </para>
/// </remarks>
internal sealed class MediaVideoReader : IDisposable
{
    /// <summary>
    ///     <para>允许解复用的容器格式（FFmpeg 公开解复用器名称，逗号分隔）。</para>
    ///     <para>Container formats allowed for demuxing (FFmpeg public demuxer names, comma separated).</para>
    /// </summary>
    internal const string AllowedFormats = "yuv4mpegpipe,matroska,webm,mov,mp4,m4a,m4v,3gp,3g2,mj2";

    /// <summary>
    ///     <para>允许访问的协议，只允许本地文件。</para>
    ///     <para>Protocols allowed for access; local files only.</para>
    /// </summary>
    internal const string AllowedProtocols = "file";

    private const int ErrorTextCapacity = 128;
    private const int ProbeBufferBytes = 64 * 1024;

    /// <summary>
    ///     <para>解码器「暂时没有输出」与「暂不接受输入」的返回值，即 FFmpeg 公开头文件 <c>libavutil/error.h</c> 的 <c>AVERROR(EAGAIN)</c>。</para>
    ///     <para>Return value for "no output yet" and "input not accepted yet" of the decoder, i.e. <c>AVERROR(EAGAIN)</c> of the public FFmpeg header <c>libavutil/error.h</c>.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>EAGAIN</c> 是正的 errno 值（Darwin 为 35，其余平台为 11），解码接口返回的是取负后的值；
    ///         与正的 <c>EAGAIN</c> 比较会把正常的「需要更多输入」误判为解码错误。
    ///     </para>
    ///     <para>
    ///         <c>EAGAIN</c> is a positive errno value (35 on Darwin, 11 elsewhere) and the decoding API returns its negation;
    ///         comparing against the positive <c>EAGAIN</c> mistakes a normal "more input needed" for a decoding error.
    ///     </para>
    /// </remarks>
    private static readonly int Again = ffmpeg.AVERROR(ffmpeg.EAGAIN);

    private nint _input, _decoder, _decoderContext, _packet, _frame;
    private int _targetIndex = -1;
    private int _openedDecoderCount;
    private int _openedFrameDelay;
    private MediaTrackSnapshot? _tracks;
    private MediaColorInfo _streamColor;
    private MediaHdrSideData _streamHdr;
    private (int Numerator, int Denominator) _streamSampleAspect;
    private (int Numerator, int Denominator) _streamTimeBase;
    private (int Numerator, int Denominator) _nominalRate;
    private bool _inputEof, _drainSent, _packetPending, _decoderNeedsInput;
    private bool _hasTerminal, _interruptInstalled;
    private MediaError _terminal;
    private MediaReadStatus _terminalStatus;
    private MediaDecodeStage _currentStage;
    private Action<MediaDecodeStage>? _stageHook;
    private MediaFramePool _pool = new();
    private int _disposeCount;
    private CancellationToken _activeToken;
    private MediaError _decoderFailure;

    // 中断回调委托由本字段强引用，防止原生代码回调期间被回收；对应的函数指针每个实例只生成一次。
    private readonly MediaInterruptCallback _interruptCallback;
    private readonly nint _interruptPointer;

    /// <summary>
    ///     <para>创建尚未打开任何输入的会话。</para>
    ///     <para>Creates a session that has not opened any input yet.</para>
    /// </summary>
    public MediaVideoReader()
    {
        _interruptCallback = Interrupt;
        _interruptPointer = Marshal.GetFunctionPointerForDelegate(_interruptCallback);
    }

    /// <summary>
    ///     <para>最近一次成功打开得到的轨道快照；未成功打开时为 null。</para>
    ///     <para>Track snapshot of the last successful open, or null when no open succeeded.</para>
    /// </summary>
    public MediaTrackSnapshot? Tracks => _tracks;

    /// <summary>
    ///     <para>实际执行释放的次数，重复调用只计一次。</para>
    ///     <para>Number of disposals performed, counting repeated calls only once.</para>
    /// </summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>
    ///     <para>诊断用：已交给调用方且尚未归还的帧数量。</para>
    ///     <para>For diagnostics: number of frames handed to the caller and not yet returned.</para>
    /// </summary>
    public int OutstandingFrameCount => _pool.InUseCount;

    /// <summary>
    ///     <para>诊断用：当前会话帧池保留的槽数量。</para>
    ///     <para>For diagnostics: number of slots retained by the frame pool of the current session.</para>
    /// </summary>
    public int PoolSlotCount => _pool.AllocatedCount;

    /// <summary>
    ///     <para>诊断用：应用为持续解码打开的解码器个数，只涉及选中的视频轨，因此恒为 0 或 1。FFmpeg 内部流探测不计入。</para>
    ///     <para>For diagnostics: application-owned decoders opened for continuous decoding, zero or one for the selected video track. FFmpeg internal stream probing is outside this count.</para>
    /// </summary>
    public int OpenedDecoderCount => _openedDecoderCount;

    /// <summary>
    ///     <para>诊断用：本会话已解出并交给调用方的帧总数。</para>
    ///     <para>For diagnostics: total number of frames decoded and handed to the caller by this session.</para>
    /// </summary>
    public long DecodedFrameCount { get; private set; }

    /// <summary>
    ///     <para>诊断用：释放原生对象时发生的托管异常文本，无则为 null。</para>
    ///     <para>For diagnostics: text of a managed exception raised while releasing native objects, or null when there was none.</para>
    /// </summary>
    public string? CleanupFault { get; private set; }

    /// <summary>
    ///     <para>设置或清除阶段钩子；钩子在各阶段点被同步调用，可取消令牌或抛出异常以注入故障。</para>
    ///     <para>Sets or clears the stage hook; it is called synchronously at every stage point and may cancel the token or throw to inject a fault.</para>
    /// </summary>
    /// <param name="hook">
    ///     <para>阶段回调，传 null 表示清除。释放时自动清除。</para>
    ///     <para>Stage callback; null clears it. It is cleared automatically on dispose.</para>
    /// </param>
    public void SetStageHook(Action<MediaDecodeStage>? hook) => _stageHook = hook;

    /// <summary>
    ///     <para>校验本地路径、打开输入、读取轨道快照并只为选中的视频轨建立持续解码状态。预期内失败不抛异常。</para>
    ///     <para>Validates the local path, opens the input, reads the track snapshot and establishes the decode state only for the selected video track. Expected failures do not throw.</para>
    /// </summary>
    /// <param name="path">
    ///     <para>本地常规文件的完全限定路径。</para>
    ///     <para>Fully qualified path of a local regular file.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消令牌，在各次原生调用之间检查，并通过中断回调打断阻塞中的文件读取。</para>
    ///     <para>Cancellation token checked between native calls and used by the interrupt callback to abort a blocking file read.</para>
    /// </param>
    /// <returns>
    ///     <para>成功时携带轨道快照，失败时携带具体错误。</para>
    ///     <para>The track snapshot on success, or the specific error on failure.</para>
    /// </returns>
    /// <exception cref="ObjectDisposedException">
    ///     <para>会话已释放。</para>
    ///     <para>The session has been disposed.</para>
    /// </exception>
    public MediaOpenResult Open(string path, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(DisposeCount != 0, this);
        ReleaseNativeObjects();
        _pool.Close();
        _decoderFailure = MediaError.None;
        _pool = new MediaFramePool();
        _tracks = null;
        _openedDecoderCount = 0;
        _openedFrameDelay = 0;
        _hasTerminal = false;
        _terminal = MediaError.None;
        _terminalStatus = default;
        DecodedFrameCount = 0;

        var stage = "ValidateInput";
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return FailOpen(MediaErrorKind.Canceled, "Open was canceled.", stage);
            if (ValidateLocalPath(path, out var fullPath) is { } reason)
                return FailOpen(MediaErrorKind.RejectedInput, reason, stage);

            stage = "Binding";
            FFmpegLibraries.Load();

            stage = "OpenInput";
            cancellationToken.ThrowIfCancellationRequested();
            // 取消令牌同时驱动中断回调，使打开输入与探测流信息期间的阻塞文件读取能被打断。
            _activeToken = cancellationToken;
            _input = Required(avformat_alloc_context(), nameof(avformat_alloc_context));
            MediaNativeObjectTracker.Added();
            InstallInterruptCallback();

            nint options = 0;
            string? leftover = null;
            int code;
            try
            {
                Check(av_dict_set(ref options, "protocol_whitelist", AllowedProtocols, 0), nameof(av_dict_set));
                Check(av_dict_set(ref options, "format_whitelist", AllowedFormats, 0), nameof(av_dict_set));
                code = avformat_open_input(ref _input, fullPath, 0, ref options);
                // 只有打开成功时字典才只剩未被消费的选项；打开失败时调用方传入的字典原样保留，
                // 此时不能把字典非空当作选项无效，真实原因由返回码给出。
                if (code >= 0)
                {
                    nint entry = av_dict_get(options, string.Empty, 0, ffmpeg.AV_DICT_IGNORE_SUFFIX);
                    if (entry != 0) leftover = ReadString(Marshal.ReadIntPtr(entry, OffsetOf<AVDictionaryEntry>(nameof(AVDictionaryEntry.key))));
                }
            }
            finally
            {
                if (options != 0) av_dict_free(ref options);
            }

            // 打开失败时原生侧已释放格式上下文并把句柄清零，计数必须同步回落。
            if (code < 0 && _input == 0) MediaNativeObjectTracker.Released();
            if (code < 0)
            {
                (MediaErrorKind kind, string? detail) = DescribeOpenFailure(code, fullPath);
                return FailOpen(kind, $"{nameof(avformat_open_input)} failed ({code}).", stage, code, detail);
            }

            // 走到这里说明打开成功：字典仍有残留即选项名未被消费，必须报错而不是静默忽略。
            if (leftover is not null)
                return FailOpen(MediaErrorKind.RejectedInput, $"Option '{leftover}' was not consumed by the demuxer.", stage);

            stage = "StreamInfo";
            cancellationToken.ThrowIfCancellationRequested();
            // 保留原生探测补全轨道参数的能力。FFmpeg 在此可能临时打开探测解码器。
            int info = avformat_find_stream_info(_input, 0);
            Check(info, nameof(avformat_find_stream_info));
            cancellationToken.ThrowIfCancellationRequested();

            stage = "SelectTrack";
            MediaTrackSnapshot snapshot = ReadSnapshot();
            MediaTrackSelectionResult selection = MediaTrackSelection.Select(snapshot.Tracks, HasDecoder, MediaTrackSelection.Inspect, TryOpenDecoder);
            if (selection.SelectedIndex < 0)
                return FailOpen(selection.Failure, _decoderFailure.Kind == MediaErrorKind.None
                                    ? $"No usable video track: {selection.Failure}."
                                    : _decoderFailure.Message,
                                stage, _decoderFailure.NativeErrorCode, Join(DescribeRejections(selection.Rejected), _decoderFailure.Detail));

            // 打开解码器后得到的延迟帧数比容器声明更可靠，回填到选中轨的快照。
            MediaTrackInfo selected = snapshot.Tracks[selection.SelectedIndex];
            var tracks = new MediaTrackInfo[snapshot.Tracks.Count];
            for (int i = 0; i < tracks.Length; i++) tracks[i] = snapshot.Tracks[i];
            tracks[selection.SelectedIndex] = selected with
            {
                Video = selected.Video! with { CodecFrameDelay = Math.Max(selected.Video.CodecFrameDelay, _openedFrameDelay) }
            };
            _tracks = snapshot = snapshot with { Tracks = tracks, SelectedVideoIndex = selection.SelectedIndex, RejectedVideoCandidates = selection.Rejected };
            _targetIndex = selection.SelectedIndex;

            stage = "Allocate";
            cancellationToken.ThrowIfCancellationRequested();
            _packet = Required(av_packet_alloc(), nameof(av_packet_alloc));
            MediaNativeObjectTracker.Added();
            _frame = Required(av_frame_alloc(), nameof(av_frame_alloc));
            MediaNativeObjectTracker.Added();

            _currentStage = MediaDecodeStage.Opened;
            _stageHook?.Invoke(MediaDecodeStage.Opened);
            cancellationToken.ThrowIfCancellationRequested();
            return new MediaOpenResult(true, snapshot, MediaError.None);
        }
        catch (MediaNativeException error)
        {
            return FailOpen(error.Kind, error.Message, stage, error.Code, DescribeError(error.Code));
        }
        catch (Exception error) when (IsExpected(error))
        {
            return FailOpen(ClassifyException(error, stage), error.Message, stage);
        }
        finally
        {
            _activeToken = default;
        }
    }

    /// <summary>
    ///     <para>读取并返回下一帧；每次调用至多返回一帧，输入结束后排空解码器并最终返回 <see cref="MediaReadStatus.EndOfStream" />。</para>
    ///     <para>Reads and returns the next frame; each call yields at most one frame, the decoder is drained after the input ends and <see cref="MediaReadStatus.EndOfStream" /> is finally returned.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>取消令牌，在各次原生调用之间检查，并通过中断回调打断阻塞中的文件读取。</para>
    ///     <para>Cancellation token checked between native calls and used by the interrupt callback to abort a blocking file read.</para>
    /// </param>
    /// <returns>
    ///     <para>一帧、正常结束、具体错误或取消。</para>
    ///     <para>A frame, a normal end, a specific error or a cancellation.</para>
    /// </returns>
    /// <exception cref="ObjectDisposedException">
    ///     <para>会话已释放。</para>
    ///     <para>The session has been disposed.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未成功打开输入。</para>
    ///     <para>No input has been opened successfully yet.</para>
    /// </exception>
    public MediaReadResult ReadNext(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(DisposeCount != 0, this);
        if (_hasTerminal) return new MediaReadResult(_terminalStatus, null, _terminal);
        if (_decoderContext == 0) throw new InvalidOperationException("Open must succeed before ReadNext.");

        _activeToken = cancellationToken;
        try
        {
            // 解码循环每轮恰好执行一个原生动作，再按结果决定下一动作：取输出、送包、读包或送排空信号。
            // 返回帧是唯一的出口，之后仍从取输出开始，因为解码器内部可能还有帧，不能假设一个包恰好一帧。
            // 「送入与取出同时要求对方先动」等无进展组合立即终止并报告阶段，不忙等、不固定等待。
            DecodeAction next = DecodeAction.Receive;
            while (true)
            {
                // 原生调用之间检查取消。
                if (cancellationToken.IsCancellationRequested) return Canceled();

                if (next == DecodeAction.Receive)
                {
                    int received = avcodec_receive_frame(_decoderContext, _frame);
                    if (received == 0)
                    {
                        InvokeStage(MediaDecodeStage.FrameReceived);
                        if (cancellationToken.IsCancellationRequested) return Canceled();

                        return new MediaReadResult(MediaReadStatus.Frame, TakeFrame(), MediaError.None);
                    }

                    if (received == ffmpeg.AVERROR_EOF)
                    {
                        // 解码器排空完成：关闭生产端，此后恒返回流结束。
                        InvokeStage(MediaDecodeStage.DrainCompleted);
                        if (cancellationToken.IsCancellationRequested) return Canceled();
                        return Terminate(MediaReadStatus.EndOfStream, MediaError.None);
                    }

                    if (received != Again) return NativeFailure(received, nameof(avcodec_receive_frame), MediaErrorKind.DecoderError);

                    // 暂时没有输出，需要更多输入。排空信号已被接受后仍要求输入属于异常。
                    if (_drainSent) return Stall("the decoder requested input after the drain signal was accepted");
                    _decoderNeedsInput = true;
                    next = _packetPending ? DecodeAction.Send : _inputEof ? DecodeAction.Drain : DecodeAction.Read;
                    continue;
                }

                if (next == DecodeAction.Send)
                {
                    int sent = avcodec_send_packet(_decoderContext, _packet);
                    if (sent == 0)
                    {
                        // 送入成功后才解除包引用。
                        av_packet_unref(_packet);
                        _packetPending = false;
                        _decoderNeedsInput = false;
                        InvokeStage(MediaDecodeStage.TargetPacketSent);
                        next = DecodeAction.Receive;
                        continue;
                    }

                    if (sent == Again)
                    {
                        // 解码器要求先取输出：保留同一个包，取完输出后重送；刚取过仍无输出则是无进展。
                        if (_decoderNeedsInput) return Stall($"{nameof(avcodec_send_packet)} and {nameof(avcodec_receive_frame)} both returned EAGAIN");
                        next = DecodeAction.Receive;
                        continue;
                    }

                    if (sent == ffmpeg.AVERROR_EOF)
                    {
                        // 解码器已进入排空，不会再接受输入，这个包作废。
                        av_packet_unref(_packet);
                        _packetPending = false;
                        _drainSent = true;
                        next = DecodeAction.Receive;
                        continue;
                    }

                    return NativeFailure(sent, nameof(avcodec_send_packet), MediaErrorKind.DecoderError);
                }

                if (next == DecodeAction.Read)
                {
                    // 非目标轨的包在读取函数内解除引用后继续读；读到目标包或输入结束时返回。
                    ReadPacket(cancellationToken);
                    next = _packetPending ? DecodeAction.Send : DecodeAction.Drain;
                    continue;
                }

                // 输入正常结束：送入排空信号，被接受后不再重复送；解码器内剩余的延迟帧（含 B 帧）由取输出取尽。
                int drained = avcodec_send_packet(_decoderContext, 0);
                if (drained == 0)
                {
                    _drainSent = true;
                    _decoderNeedsInput = false;
                    InvokeStage(MediaDecodeStage.DrainRequested);
                    next = DecodeAction.Receive;
                    continue;
                }

                if (drained == ffmpeg.AVERROR_EOF)
                {
                    // 解码器早已排空。
                    _drainSent = true;
                    next = DecodeAction.Receive;
                    continue;
                }

                if (drained == Again)
                {
                    // 解码器要求先取输出再接受排空信号；刚取过仍无输出则是无进展。
                    if (_decoderNeedsInput) return Stall("the decoder rejected the drain signal after asking for input");
                    next = DecodeAction.Receive;
                    continue;
                }

                return NativeFailure(drained, "avcodec_send_packet(NULL)", MediaErrorKind.DecoderError);
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            MediaError described = DescribeException(error);
            return Terminate(described.Kind == MediaErrorKind.Canceled ? MediaReadStatus.Canceled : MediaReadStatus.Failed, described);
        }
        finally
        {
            _activeToken = default;
        }
    }

    /// <summary>
    ///     <para>释放会话的全部原生对象并关闭帧池；重复调用无效。在途未归还的帧此后仍可安全释放。</para>
    ///     <para>Releases every native object of the session and closes the frame pool; repeated calls have no effect. Outstanding frames can still be disposed safely afterwards.</para>
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeCount, 1) != 0) return;
        _stageHook = null;
        ReleaseNativeObjects();
        _pool.Close();
    }

    // 读到目标包时置位 _packetPending 并返回；读到非目标包时解除引用后继续；输入结束时置位 _inputEof 并返回。
    private void ReadPacket(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

            int read = av_read_frame(_input, _packet);
            if (read == 0)
            {
                if (Marshal.ReadInt32(_packet, OffsetOf<AVPacket>(nameof(AVPacket.stream_index))) != _targetIndex)
                {
                    av_packet_unref(_packet);
                    continue;
                }

                _packetPending = true;
                InvokeStage(MediaDecodeStage.TargetPacketRead);
                int flags = Marshal.ReadInt32(_packet, OffsetOf<AVPacket>(nameof(AVPacket.flags)));
                if ((flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                    throw new InvalidDataException($"Video stream {_targetIndex} packet has AV_PKT_FLAG_CORRUPT (flags=0x{flags:X}).");
                return;
            }

            if (read == ffmpeg.AVERROR_EOF)
            {
                _inputEof = true;
                InvokeStage(MediaDecodeStage.InputEof);
                return;
            }

            throw new MediaNativeException(read, nameof(av_read_frame));
        }
    }

    /// <summary>
    ///     <para>中断回调只查询当前原生调用所属的令牌。</para>
    ///     <para>The interrupt callback checks only the token for the current native call.</para>
    /// </summary>
    internal int Interrupt(nint opaque) => _activeToken.IsCancellationRequested ? 1 : 0;

    private void InvokeStage(MediaDecodeStage stage)
    {
        _currentStage = stage;
        _stageHook?.Invoke(stage);
    }

    private void InstallInterruptCallback()
    {
        int offset = OffsetOf<AVFormatContext>(nameof(AVFormatContext.interrupt_callback));
        Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.callback)), _interruptPointer);
        Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.opaque)), 0);
        _interruptInstalled = true;
    }

    private void ReleaseNativeObjects()
    {
        // 顺序与首帧探测一致：帧 → 包 → 解码器上下文 → 输入上下文；每一步都隔离异常并记录清理故障。
        Release(ref _frame, "frame", static (ref nint handle) => av_frame_free(ref handle));
        Release(ref _packet, "packet", static (ref nint handle) => av_packet_free(ref handle));
        Release(ref _decoderContext, "decoder context", static (ref nint handle) => avcodec_free_context(ref handle));

        if (_input != 0 && _interruptInstalled)
        {
            // 先解注册中断回调，再关闭输入，避免关闭期间回调进入已失效的托管目标。
            int offset = OffsetOf<AVFormatContext>(nameof(AVFormatContext.interrupt_callback));
            Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.callback)), 0);
            Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.opaque)), 0);
        }

        _interruptInstalled = false;
        Release(ref _input, "input context", static (ref nint handle) => avformat_close_input(ref handle));
        _decoder = 0;
        _targetIndex = -1;
        _inputEof = _drainSent = _packetPending = _decoderNeedsInput = false;
    }

    private void Release(ref nint handle, string name, RefReleaser releaser)
    {
        if (handle == 0) return;
        try
        {
            releaser(ref handle);
            MediaNativeObjectTracker.Released();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or InvalidDataException)
        {
            CleanupFault ??= $"Releasing the {name} failed: {error.Message}";
        }
    }

    private MediaOpenResult FailOpen(MediaErrorKind kind, string message, string stage, int code = 0, string? detail = null)
    {
        ReleaseNativeObjects();
        return new MediaOpenResult(false, null, new MediaError(kind, $"{message} (stage: {stage})", code, detail));
    }

    private MediaReadResult Terminate(MediaReadStatus status, MediaError error)
    {
        if (!_hasTerminal)
        {
            // 保留首个原因，之后不再改写。
            _hasTerminal = true;
            _terminal = error;
            _terminalStatus = status;
        }

        ReleaseNativeObjects();
        return new MediaReadResult(_terminalStatus, null, _terminal);
    }

    private MediaReadResult Canceled()
    {
        var error = new MediaError(MediaErrorKind.Canceled, $"Read was canceled at {_currentStage}.");
        if (_frame != 0 && Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.width))) != 0) av_frame_unref(_frame);
        return Terminate(MediaReadStatus.Canceled, error);
    }

    private MediaReadResult NativeFailure(int code, string function, MediaErrorKind kind) =>
        Terminate(MediaReadStatus.Failed,
                  new MediaError(kind, $"{function} failed ({code}) at {_currentStage}.", code, DescribeError(code)));

    private MediaReadResult Stall(string reason) =>
        Terminate(MediaReadStatus.Failed, new MediaError(MediaErrorKind.DecoderError, $"No decoding progress: {reason} (at {_currentStage}).", Again));

    private MediaError DescribeException(Exception error) => error switch
    {
        MediaNativeException native => new MediaError(native.Kind, $"{native.Message} (at {_currentStage})", native.Code, DescribeError(native.Code)),
        MediaFrameFormatException frame => new MediaError(frame.Kind, $"{frame.Message} (at {_currentStage})"),
        OperationCanceledException => new MediaError(MediaErrorKind.Canceled, $"Read was canceled at {_currentStage}."),
        IOException or UnauthorizedAccessException => new MediaError(MediaErrorKind.IoError, $"{error.Message} (at {_currentStage})"),
        InvalidDataException => new MediaError(MediaErrorKind.InvalidData, $"{error.Message} (at {_currentStage})"),
        ArgumentOutOfRangeException or OverflowException => new MediaError(MediaErrorKind.InvalidParameters, $"{error.Message} (at {_currentStage})"),
        _ => new MediaError(MediaErrorKind.Unknown, $"{error.Message} (at {_currentStage})")
    };

    private MediaTrackRejectionReason? TryOpenDecoder(MediaTrackInfo track)
    {
        MediaVideoTrackInfo video = track.Video!;
        _decoder = avcodec_find_decoder((AVCodecID)track.CodecId);
        if (_decoder == 0) return MediaTrackRejectionReason.NoDecoder;

        _decoderContext = avcodec_alloc_context3(_decoder);
        if (_decoderContext == 0)
        {
            if (_decoderFailure.Kind == MediaErrorKind.None)
                _decoderFailure = new MediaError(MediaErrorKind.DecoderError, $"{nameof(avcodec_alloc_context3)} returned null.");
            return MediaTrackRejectionReason.OpenFailed;
        }
        MediaNativeObjectTracker.Added();

        nint stream = Marshal.ReadIntPtr(Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.streams))), track.Index * IntPtr.Size);
        nint parameters = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.codecpar)));
        int code = avcodec_parameters_to_context(_decoderContext, parameters);
        bool parametersFailed = code < 0;
        if (!parametersFailed) code = avcodec_open2(_decoderContext, _decoder, 0);
        if (code < 0)
        {
            string function = parametersFailed ? nameof(avcodec_parameters_to_context) : nameof(avcodec_open2);
            if (_decoderFailure.NativeErrorCode == 0)
                _decoderFailure = new MediaError(MediaErrorKind.DecoderError, $"{function} failed ({code}).", code, DescribeError(code));
            Release(ref _decoderContext, "decoder context", static (ref nint handle) => avcodec_free_context(ref handle));
            return parametersFailed ? MediaTrackRejectionReason.OpenFailed : MediaTrackRejectionReason.DecoderOpenFailed;
        }

        _openedDecoderCount++;
        _openedFrameDelay = Math.Max(0, Marshal.ReadInt32(_decoderContext, OffsetOf<AVCodecContext>(nameof(AVCodecContext.has_b_frames))));
        _streamTimeBase = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)));
        _streamSampleAspect = ReadSampleAspect(stream);
        _nominalRate = ReadRational(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.framerate)));
        if (_nominalRate.Numerator <= 0 || _nominalRate.Denominator <= 0)
            _nominalRate = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.avg_frame_rate)));
        _streamColor = MediaColorMapping.ImplyFullRange(ReadColor(parameters), video.PixelFormatName, MediaColorFieldSource.Stream);
        _streamHdr = ReadStreamHdr(parameters);
        return null;
    }

    private bool HasDecoder(MediaTrackInfo track) => avcodec_find_decoder((AVCodecID)track.CodecId) != 0;

    private MediaHdrSideData ReadStreamHdr(nint parameters)
    {
        var result = default(MediaHdrSideData);
        nint sideData = Marshal.ReadIntPtr(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.coded_side_data)));
        int count = Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.nb_coded_side_data)));
        int stride = Marshal.SizeOf<AVPacketSideData>();
        for (int i = 0; i < count; i++)
        {
            // 流侧 coded_side_data 是连续数组，类型编号取自 AVPacketSideDataType。
            nint entry = sideData + i * stride;
            var type = (AVPacketSideDataType)Marshal.ReadInt32(entry, OffsetOf<AVPacketSideData>(nameof(AVPacketSideData.type)));
            result = ApplySideData(result,
                                   type == AVPacketSideDataType.AV_PKT_DATA_MASTERING_DISPLAY_METADATA ? HdrSideDataKind.MasteringDisplay
                                   : type == AVPacketSideDataType.AV_PKT_DATA_CONTENT_LIGHT_LEVEL ? HdrSideDataKind.ContentLight
                                   : HdrSideDataKind.None,
                                   Marshal.ReadIntPtr(entry, OffsetOf<AVPacketSideData>(nameof(AVPacketSideData.data))),
                                   (ulong)Marshal.ReadInt64(entry, OffsetOf<AVPacketSideData>(nameof(AVPacketSideData.size))));
        }

        return result;
    }

    private MediaHdrSideData ReadFrameHdr()
    {
        var result = default(MediaHdrSideData);
        nint sideData = Marshal.ReadIntPtr(_frame, OffsetOf<AVFrame>(nameof(AVFrame.side_data)));
        int count = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.nb_side_data)));
        for (int i = 0; i < count; i++)
        {
            // 帧侧 side_data 是指针数组，类型编号取自 AVFrameSideDataType，与流侧不是同一编号空间。
            nint entry = Marshal.ReadIntPtr(sideData, i * IntPtr.Size);
            var type = (AVFrameSideDataType)Marshal.ReadInt32(entry, OffsetOf<AVFrameSideData>(nameof(AVFrameSideData.type)));
            result = ApplySideData(result,
                                   type == AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA ? HdrSideDataKind.MasteringDisplay
                                   : type == AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL ? HdrSideDataKind.ContentLight
                                   : HdrSideDataKind.None,
                                   Marshal.ReadIntPtr(entry, OffsetOf<AVFrameSideData>(nameof(AVFrameSideData.data))),
                                   (ulong)Marshal.ReadInt64(entry, OffsetOf<AVFrameSideData>(nameof(AVFrameSideData.size))));
        }

        return result;
    }

    private enum HdrSideDataKind { None, MasteringDisplay, ContentLight }

    // 帧侧与流侧的静态元数据载荷布局相同，类型已由调用方归一，共用一套解析。
    private static MediaHdrSideData ApplySideData(MediaHdrSideData current, HdrSideDataKind kind, nint data, ulong size)
    {
        if (kind == HdrSideDataKind.MasteringDisplay &&
            size >= (ulong)Marshal.SizeOf<AVMasteringDisplayMetadata>() &&
            Marshal.ReadInt32(data, OffsetOf<AVMasteringDisplayMetadata>(nameof(AVMasteringDisplayMetadata.has_luminance))) != 0)
        {
            (int Numerator, int Denominator) max = ReadRational(data, OffsetOf<AVMasteringDisplayMetadata>(nameof(AVMasteringDisplayMetadata.max_luminance)));
            (int Numerator, int Denominator) min = ReadRational(data, OffsetOf<AVMasteringDisplayMetadata>(nameof(AVMasteringDisplayMetadata.min_luminance)));
            return current with
            {
                HasMasteringDisplay = true, MaxLuminanceNumerator = max.Numerator, MaxLuminanceDenominator = max.Denominator,
                MinLuminanceNumerator = min.Numerator, MinLuminanceDenominator = min.Denominator
            };
        }

        if (kind == HdrSideDataKind.ContentLight && size >= (ulong)Marshal.SizeOf<AVContentLightMetadata>())
            return current with
            {
                HasContentLight = true,
                MaxContentLightLevel = unchecked((int)(uint)Marshal.ReadInt32(data, OffsetOf<AVContentLightMetadata>(nameof(AVContentLightMetadata.MaxCLL)))),
                MaxFrameAverageLightLevel = unchecked((int)(uint)Marshal.ReadInt32(data, OffsetOf<AVContentLightMetadata>(nameof(AVContentLightMetadata.MaxFALL))))
            };

        return current;
    }

    private MediaTrackSnapshot ReadSnapshot()
    {
        nint format = Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.iformat)));
        string formatName = ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.name)))) ?? "unknown";
        long containerDuration = Marshal.ReadInt64(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.duration)));

        nint streams = Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.streams)));
        int count = checked((int)(uint)Marshal.ReadInt32(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.nb_streams))));
        var tracks = new MediaTrackInfo[count];
        for (int i = 0; i < count; i++) tracks[i] = ReadTrack(Marshal.ReadIntPtr(streams, i * IntPtr.Size));
        return new MediaTrackSnapshot(formatName, ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.long_name)))),
                                      containerDuration == ffmpeg.AV_NOPTS_VALUE || containerDuration < 0 ? null : containerDuration, tracks, -1, []);
    }

    private MediaTrackInfo ReadTrack(nint stream)
    {
        nint parameters = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.codecpar)));
        var type = (AVMediaType)Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.codec_type)));
        var codecId = (AVCodecID)Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.codec_id)));
        int disposition = Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.disposition)));
        long duration = Marshal.ReadInt64(stream, OffsetOf<AVStream>(nameof(AVStream.duration)));

        string? language = null;
        nint entry = av_dict_get(Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.metadata))), "language", 0, 0);
        if (entry != 0) language = ReadString(Marshal.ReadIntPtr(entry, OffsetOf<AVDictionaryEntry>(nameof(AVDictionaryEntry.value))));

        // 封面以 attached_pic 声明位为准；个别容器只填充 attached_pic 包而不置位，此时以包数据非空补充判定。
        nint attachedPic = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.attached_pic)) + OffsetOf<AVPacket>(nameof(AVPacket.data)));
        bool coverArt = (disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0 || attachedPic != 0;

        MediaVideoTrackInfo? video = null;
        if (type == AVMediaType.AVMEDIA_TYPE_VIDEO)
        {
            int pixelFormat = Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.format)));
            string pixelFormatName = pixelFormat < 0 ? "none" : ReadString(av_get_pix_fmt_name((AVPixelFormat)pixelFormat)) ?? $"format({pixelFormat})";
            (int Numerator, int Denominator) sampleAspect = ReadSampleAspect(stream);
            (int Numerator, int Denominator) nominal = ReadRational(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.framerate)));
            if (nominal.Numerator <= 0 || nominal.Denominator <= 0) nominal = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.avg_frame_rate)));

            // 容器的零延迟无法与「未知」区分，一律记为 -1；选中轨在解码器打开后回填确认值。
            int delay = Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.video_delay)));
            video = new MediaVideoTrackInfo(
                Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.width))),
                Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.height))),
                pixelFormatName,
                MediaPixelFormatMapping.TryMap(pixelFormatName, out MediaPixelFormat mapped, out _) ? mapped : null,
                sampleAspect.Numerator, sampleAspect.Denominator, nominal.Numerator, nominal.Denominator, delay > 0 ? delay : -1,
                MediaColorMapping.ImplyFullRange(ReadColor(parameters), pixelFormatName, MediaColorFieldSource.Stream));
        }

        return new MediaTrackInfo(
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.index))), MapKind(type),
            ReadString(avcodec_get_name(codecId)) ?? $"codec({(int)codecId})", (int)codecId,
            (disposition & ffmpeg.AV_DISPOSITION_DEFAULT) != 0, coverArt, language,
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)) + OffsetOf<AVRational>(nameof(AVRational.num))),
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)) + OffsetOf<AVRational>(nameof(AVRational.den))),
            duration == ffmpeg.AV_NOPTS_VALUE || duration < 0 ? null : duration, video);
    }

    private static MediaTrackKind MapKind(AVMediaType type) => type switch
    {
        AVMediaType.AVMEDIA_TYPE_VIDEO       => MediaTrackKind.Video,
        AVMediaType.AVMEDIA_TYPE_AUDIO      => MediaTrackKind.Audio,
        AVMediaType.AVMEDIA_TYPE_SUBTITLE   => MediaTrackKind.Subtitle,
        AVMediaType.AVMEDIA_TYPE_DATA       => MediaTrackKind.Data,
        AVMediaType.AVMEDIA_TYPE_ATTACHMENT => MediaTrackKind.Attachment,
        _                                   => MediaTrackKind.Other
    };

    private static MediaColorInfo ReadColor(nint parameters) => new(
        MediaColorMapping.MapMatrix(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_space))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapPrimaries(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_primaries))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapTransfer(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_trc))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapRange(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_range))), MediaColorFieldSource.Stream),
        MediaColorMapping.ChromaLocationName(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.chroma_location)))));

    /// <summary>
    ///     <para>把接收帧的像素数据独立复制进会话帧池的托管槽，并构造交给调用方的帧；绝不把接收对象指针写入返回的帧。</para>
    ///     <para>Copies the pixel data of the received frame independently into a managed slot of the session frame pool and builds the frame handed to the caller; the receiving pointer is never written into the returned frame.</para>
    /// </summary>
    private DecodedVideoFrame TakeFrame()
    {
        int flags = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.flags)));
        int decodeErrors = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.decode_error_flags)));
        if ((flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 || decodeErrors != 0)
            throw new InvalidDataException($"Video stream {_targetIndex} frame is corrupt (flags=0x{flags:X}, decode_error_flags=0x{decodeErrors:X}).");

        int width = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.width)));
        int height = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.height)));
        string pixelFormatName = ReadString(av_get_pix_fmt_name((AVPixelFormat)Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.format))))) ?? "unknown";

        // 解码器通常已应用裁剪；若仍残留未应用的裁剪量则拒绝该帧，禁止按错误布局上传。
        ulong cropTop = Crop(nameof(AVFrame.crop_top)), cropBottom = Crop(nameof(AVFrame.crop_bottom));
        ulong cropLeft = Crop(nameof(AVFrame.crop_left)), cropRight = Crop(nameof(AVFrame.crop_right));
        if ((cropTop | cropBottom | cropLeft | cropRight) != 0)
            throw new MediaFrameFormatException(
                $"Frame carries unapplied cropping (top={cropTop}, bottom={cropBottom}, left={cropLeft}, right={cropRight}).", MediaErrorKind.InvalidParameters);

        if (!MediaPixelFormatMapping.TryMap(pixelFormatName, out MediaPixelFormat format, out _))
            throw new MediaFrameFormatException($"Frame pixel format {pixelFormatName} is unsupported.", MediaErrorKind.UnsupportedPixelFormat);

        var frameColor = new MediaColorInfo(
            MediaColorMapping.MapMatrix(Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.colorspace))), MediaColorFieldSource.Frame),
            MediaColorMapping.MapPrimaries(Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.color_primaries))), MediaColorFieldSource.Frame),
            MediaColorMapping.MapTransfer(Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.color_trc))), MediaColorFieldSource.Frame),
            MediaColorMapping.MapRange(Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.color_range))), MediaColorFieldSource.Frame),
            MediaColorMapping.ChromaLocationName(Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.chroma_location)))));
        MediaColorInfo color = MediaColorMapping.Merge(_streamColor, MediaColorMapping.ImplyFullRange(frameColor, pixelFormatName, MediaColorFieldSource.Frame), height);
        string? diagnostic = JoinDiagnostic(color);

        // 仅 PQ / HLG 才读取 HDR 静态元数据；每帧的元数据从零构建，切回 SDR 时不继承上一帧的峰值信息。
        MediaHdrMetadata hdr = MediaHdrMetadata.None;
        if (color.Transfer.Value is MediaColorValue.Pq or MediaColorValue.Hlg)
        {
            hdr = MediaColorMapping.ToHdrMetadata(ReadFrameHdr(), _streamHdr, out var hdrDiagnostic);
            diagnostic = Join(diagnostic, hdrDiagnostic);
        }

        (int Numerator, int Denominator) frameAspect = ReadRational(_frame, OffsetOf<AVFrame>(nameof(AVFrame.sample_aspect_ratio)));
        (int Numerator, int Denominator) aspect = frameAspect.Numerator > 0 && frameAspect.Denominator > 0 ? frameAspect : _streamSampleAspect;
        (int Numerator, int Denominator) sar = MediaColorMapping.Reduce(aspect.Numerator, aspect.Denominator);

        // 尺寸规则镜像核心层对 4:2:0 的约束：宽高必须为正偶数，奇数尺寸拒绝而不是静默裁边。
        var geometry = new MediaPlaneGeometry(width, height, format);
        try
        {
            geometry.Validate();
        }
        catch (ArgumentOutOfRangeException error)
        {
            throw new MediaFrameFormatException($"Frame parameters are invalid: {error.Message}", MediaErrorKind.InvalidParameters);
        }

        long pts = Marshal.ReadInt64(_frame, OffsetOf<AVFrame>(nameof(AVFrame.best_effort_timestamp)));
        long duration = Marshal.ReadInt64(_frame, OffsetOf<AVFrame>(nameof(AVFrame.duration)));

        // 先校验全部平面的布局，再取池槽逐行填充。
        int planeCount = geometry.PlaneCount;
        int dataOffset = OffsetOf<AVFrame>(nameof(AVFrame.data));
        int linesizeOffset = OffsetOf<AVFrame>(nameof(AVFrame.linesize));
        Span<int> strides = stackalloc int[planeCount];
        Span<MediaPlaneLayout> layouts = stackalloc MediaPlaneLayout[planeCount];
        for (int i = 0; i < planeCount; i++)
        {
            nint data = Marshal.ReadIntPtr(_frame, dataOffset + i * IntPtr.Size);
            int linesize = Marshal.ReadInt32(_frame, linesizeOffset + i * sizeof(int));
            layouts[i] = MediaPlaneLayout.Create(data, linesize, geometry.GetPlaneHeight(i), geometry.GetPlaneRowBytes(i));
            strides[i] = layouts[i].Stride;
        }

        MediaFrameSlot slot = _pool.Rent(geometry, strides);
        bool filled = false;
        try
        {
            for (int i = 0; i < planeCount; i++)
                MediaPlaneCopy.Copy(in layouts[i], slot.Planes[i]);

            filled = true;
        }
        finally
        {
            // 填充失败时归还槽，避免诊断计数留下未归还引用。
            if (!filled) _pool.Return(slot);
        }

        av_frame_unref(_frame);
        DecodedFrameCount++;
        return new DecodedVideoFrame(slot, hdr, pts == ffmpeg.AV_NOPTS_VALUE ? long.MinValue : pts,
                                     _streamTimeBase.Numerator, _streamTimeBase.Denominator, duration < 0 ? 0 : duration,
                                     _nominalRate.Numerator, _nominalRate.Denominator, sar.Numerator, sar.Denominator, color, diagnostic);

        ulong Crop(string field) => (ulong)Marshal.ReadInt64(_frame, OffsetOf<AVFrame>(field));
    }


    private static string? JoinDiagnostic(MediaColorInfo color) =>
        Join(Join(Join(Join(null, color.Matrix.Diagnostic), color.Primaries.Diagnostic), color.Transfer.Diagnostic), color.Range.Diagnostic);

    private static string? Join(string? first, string? second) => first is null ? second : second is null ? first : first + " " + second;

    private static (int Numerator, int Denominator) ReadRational(nint structure, int offset) => (
        Marshal.ReadInt32(structure, offset + OffsetOf<AVRational>(nameof(AVRational.num))),
        Marshal.ReadInt32(structure, offset + OffsetOf<AVRational>(nameof(AVRational.den))));

    // 流级像素宽高比取自 AVStream.sample_aspect_ratio：容器的取值落在流的字段上，编解码参数里的副本在本机
    // FFmpeg 版本恒为未知。未指定的写法不统一（0/1 或 0/0），统一归一为 0/0 表示未知，与明确的 1:1 区分。
    private static (int Numerator, int Denominator) ReadSampleAspect(nint stream)
    {
        (int numerator, int denominator) = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.sample_aspect_ratio)));
        return MediaColorMapping.Reduce(numerator, denominator);
    }

    private static int OffsetOf<T>(string field) where T : struct => (int)Marshal.OffsetOf<T>(field);

    private static string? ReadString(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);

    private static nint Required(nint handle, string source) => handle != 0 ? handle : throw new InvalidDataException($"{source} returned null.");

    /// <summary>
    ///     <para>原生调用失败时保留函数名和返回码。</para>
    ///     <para>Preserves the function name and return code when a native call fails.</para>
    /// </summary>
    internal static void Check(int code, string function)
    {
        if (code < 0) throw new MediaNativeException(code, function);
    }

    private static bool IsExpected(Exception error) =>
        error is MediaFrameFormatException or MediaNativeException or
               IOException or OperationCanceledException or InvalidDataException or NotSupportedException or InvalidOperationException or
               ArgumentException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or KeyNotFoundException or
               TypeInitializationException or MarshalDirectiveException or OverflowException or UnauthorizedAccessException;

    // 打开失败的分类：中断为取消；探测到不允许的容器格式（播放列表等）为拒绝输入；
    // 其余按返回码区分数据无效与读取失败。细节一律带 av_strerror 原文，不把打开失败笼统归为白名单问题。
    private static (MediaErrorKind Kind, string? Detail) DescribeOpenFailure(int code, string fullPath)
    {
        string text = DescribeError(code);
        if (code == ffmpeg.AVERROR_EXIT) return (MediaErrorKind.Canceled, text);

        string? name = ProbeFormatName(fullPath);
        if (name is not null && !IsAllowedFormat(name))
            return (MediaErrorKind.RejectedInput, $"Container format '{name}' is not in the allowed list. {text}");
        return code == ffmpeg.AVERROR_INVALIDDATA ? (MediaErrorKind.InvalidData, text) : (MediaErrorKind.IoError, text);
    }

    private static MediaErrorKind ClassifyException(Exception error, string stage) => error switch
    {
        OperationCanceledException => MediaErrorKind.Canceled,
        FileNotFoundException or InvalidDataException when stage == "Binding" => MediaErrorKind.NativeLibraryUnavailable,
        DllNotFoundException or BadImageFormatException or EntryPointNotFoundException => MediaErrorKind.NativeLibraryUnavailable,
        IOException or UnauthorizedAccessException => MediaErrorKind.IoError,
        InvalidDataException => MediaErrorKind.InvalidData,
        ArgumentOutOfRangeException or OverflowException => MediaErrorKind.InvalidParameters,
        _ => MediaErrorKind.Unknown
    };

    private static string DescribeError(int code)
    {
        nint buffer = Marshal.AllocHGlobal(ErrorTextCapacity);
        try
        {
            for (int i = 0; i < ErrorTextCapacity; i++) Marshal.WriteByte(buffer, i, 0);
            if (av_strerror(code, buffer, (nuint)ErrorTextCapacity) < 0) return $"error {code}";
            return Marshal.PtrToStringUTF8(buffer) ?? $"error {code}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? DescribeRejections(IReadOnlyList<MediaTrackRejection> rejected)
    {
        if (rejected.Count == 0) return null;
        var text = new StringBuilder();
        foreach (var item in rejected)
        {
            if (text.Length > 0) text.Append("; ");
            text.Append('#').Append(item.StreamIndex).Append(' ').Append(item.Reason).Append(": ").Append(item.Detail);
        }

        return text.ToString();
    }

    /// <summary>
    ///     <para>判断探测到的容器格式是否在允许清单内；格式的公开名称可含逗号分隔的别名，任一别名命中即视为允许。</para>
    ///     <para>Decides whether a probed container format is in the allowed list; a public format name may list comma separated aliases and any matching alias counts as allowed.</para>
    /// </summary>
    private static bool IsAllowedFormat(string probedName)
    {
        foreach (string alias in probedName.Split(','))
            if (AllowedFormats.Split(',').Contains(alias, StringComparer.Ordinal)) return true;
        return false;
    }

    /// <summary>
    ///     <para>只做格式探测而不执行解复用器的打开流程，用于在打开失败时报告实际探测到的容器格式。</para>
    ///     <para>Probes the format without running the demuxer open sequence, to report the actual container format when an open fails.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>av_probe_input_format</c> 按「是否已打开」分两类解复用器：未打开时只凭文件名判断不需要自行 I/O 的
    ///         解复用器（如 concat），已打开时用已读数据判断其余解复用器（如 HLS、DASH）。播放列表类输入两者都可能，
    ///         所以先按内容再按文件名各探测一次；全程只读取这一个文件，不扫描同目录。
    ///     </para>
    ///     <para>
    ///         <c>av_probe_input_format</c> splits demuxers by whether the input is already open: when not open it decides only by
    ///         filename for demuxers that need no I/O of their own (such as concat), and when open it uses the data already read for
    ///         all others (such as HLS and DASH). Playlist-like input may be either, so the data is probed first and the filename
    ///         second; only this one file is read and the directory is never scanned.
    ///     </para>
    /// </remarks>
    private static string? ProbeFormatName(string fullPath)
    {
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[ProbeBufferBytes + ffmpeg.AVPROBE_PADDING_SIZE];
            int read = file.Read(buffer.AsSpan(0, ProbeBufferBytes));
            nint probe = Marshal.AllocHGlobal(Marshal.SizeOf<AVProbeData>());
            nint data = Marshal.AllocHGlobal(buffer.Length);
            nint name = 0;
            try
            {
                // 探测接口按 UTF-8 读取文件名，自行写入以零结尾的原生字符串。
                byte[] nameBytes = Encoding.UTF8.GetBytes(fullPath);
                name = Marshal.AllocHGlobal(nameBytes.Length + 1);
                Marshal.Copy(nameBytes, 0, name, nameBytes.Length);
                Marshal.WriteByte(name, nameBytes.Length, 0);
                Marshal.Copy(buffer, 0, data, buffer.Length);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.filename)), name);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf)), data);
                Marshal.WriteInt32(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf_size)), read);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.mime_type)), 0);
                return NameOf(av_probe_input_format(probe, 1)) ?? NameOf(av_probe_input_format(probe, 0));
            }
            finally
            {
                if (name != 0) Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(data);
                Marshal.FreeHGlobal(probe);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        static string? NameOf(nint format) =>
            format == 0 ? null : ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.name))));
    }

    /// <summary>
    ///     <para>校验本地文件路径，返回拒绝原因，成功时返回 null。</para>
    ///     <para>Validates a local file path and returns the rejection reason or null on success.</para>
    /// </summary>
    private static string? ValidateLocalPath(string path, out string fullPath)
    {
        // 播放列表与间接外部资源由协议和格式白名单拦截。
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return "The input path is empty.";
        if (path.Contains("://", StringComparison.Ordinal)) return "URL-style input is not allowed.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return "UNC and device paths are not allowed.";
        if (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
            return "Device and pseudo-filesystem paths are not allowed.";
        if (!Path.IsPathFullyQualified(path)) return "The input path must be fully qualified.";

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"The input path is invalid: {error.Message}";
        }

        // File.Exists 对目录返回 false，因此目录在此时同样被拒绝。
        return File.Exists(fullPath) ? null : $"Missing local file: {fullPath}";
    }

    private delegate void RefReleaser(ref nint handle);

    /// <summary>
    ///     <para>解码循环中每轮执行的原生动作。</para>
    ///     <para>Native action performed in one iteration of the decoding loop.</para>
    /// </summary>
    private enum DecodeAction { Receive, Send, Read, Drain }

    /// <summary>
    ///     <para>打开输入或读取数据包时的原生失败，保留 FFmpeg 的错误码以便映射为具体错误类别。</para>
    ///     <para>Native failure while opening input or reading a packet, keeping the FFmpeg error code so it can be mapped to a specific error category.</para>
    /// </summary>
    private sealed class MediaNativeException(int code, string function) : Exception($"{function} failed ({code}).")
    {
        /// <summary>
        ///     <para>原生返回码对应的错误类别。</para>
        ///     <para>Error category corresponding to the native return code.</para>
        /// </summary>
        internal MediaErrorKind Kind => Code == ffmpeg.AVERROR_EXIT ? MediaErrorKind.Canceled
            : Code == ffmpeg.AVERROR_INVALIDDATA ? MediaErrorKind.InvalidData : MediaErrorKind.IoError;

        /// <summary>
        ///     <para>FFmpeg 返回的原始错误码。</para>
        ///     <para>Original error code returned by FFmpeg.</para>
        /// </summary>
        internal int Code { get; } = code;
    }
}
