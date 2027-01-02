using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>双轨会话内部的阶段观察点，仅供离线测试同步并发交错场景。</para>
///     <para>Internal stage observation points of a dual-track session for deterministic offline concurrency tests.</para>
/// </summary>
internal enum AvSessionStage
{
    /// <summary>
    ///     <para>解复用与选轨准备完成。</para>
    ///     <para>Demux open and track selection completed.</para>
    /// </summary>
    Prepared,

    /// <summary>
    ///     <para>视频帧进入启动暂存或桥接之前。</para>
    ///     <para>Before a video frame enters startup staging or the bridge.</para>
    /// </summary>
    BeforeVideoStage,

    /// <summary>
    ///     <para>音频块进入启动暂存或写入之前。</para>
    ///     <para>Before an audio block enters startup staging or writing.</para>
    /// </summary>
    BeforeAudioStage,

    /// <summary>
    ///     <para>首帧或首块完成启动提交之后。</para>
    ///     <para>After startup commits with the shared origin.</para>
    /// </summary>
    StartupCommitted,

    /// <summary>
    ///     <para>音频正常 EOF 排空暂存之前。</para>
    ///     <para>Before draining staged audio on normal audio EOF.</para>
    /// </summary>
    BeforeAudioEof,

    /// <summary>
    ///     <para>解复用线程退出后、开始等待在途 Tick 退出之前。</para>
    ///     <para>After demux workers exit and before awaiting in-flight Tick calls.</para>
    /// </summary>
    WaitingInFlightTicks,

    /// <summary>
    ///     <para>关闭路径完成暂存资源清理之后。</para>
    ///     <para>After shutdown finishes disposing staged resources.</para>
    /// </summary>
    StagedDisposed
}

/// <summary>
///     <para>双轨会话的有界启动暂存与共同原点状态机，负责首帧/首块收集、原点推导、暂存音频泵送、迟到更早时间戳诊断与暂存资源回收。</para>
///     <para>Bounded startup staging and shared-origin state machine for dual-track sessions, managing first-frame/block collection, origin resolution, staged audio pumping, late-earlier-PTS diagnostics and staged cleanup.</para>
/// </summary>
/// <remarks>
///     <para>状态读写须在宿主会话锁下串行调用；<see cref="TryPumpAudio" /> 与 <see cref="DrainAudioBlocking" /> 始终先获取音频写入锁再短持会话锁，不产生锁反转。</para>
///     <para>State mutations must be serialized under the owning session lock; <see cref="TryPumpAudio" /> and <see cref="DrainAudioBlocking" /> always acquire the audio write lock before briefly taking the session lock.</para>
/// </remarks>
internal sealed class AvStartupBuffer
{
    /// <summary>
    ///     <para>默认音频启动暂存上限（块）。</para>
    ///     <para>Default audio startup staging cap in blocks.</para>
    /// </summary>
    internal const int DefaultAudioLimit = 8;

    private readonly int _videoCapacity;
    private readonly int _audioLimit;
    private readonly Queue<DecodedVideoFrame> _stagedVideo = new();
    private readonly Queue<AudioBlock> _stagedAudio = new();

    private MediaAvOpenInfo _openInfo;
    private long? _actualVideoPtsTicks;
    private long? _actualAudioPtsTicks;
    private long? _earliestLatePtsTicks;
    private string? _originDiagnostic;
    private long _originTicks;
    private int _earlierPtsAfterStartCount;
    private int _stagedAudioOffset;
    private int _hasPendingAudioFlag;
    private bool _committed;
    private bool _originEstimated;
    private bool _sawVideoFrame;
    private bool _sawAudioBlock;
    private bool _videoEofBeforeStart;
    private bool _audioEofBeforeStart;
    private bool _audioEofPending;

    /// <summary>
    ///     <para>按视频桥接容量与音频暂存上限创建启动暂存器。</para>
    ///     <para>Creates a startup buffer with the specified video bridge capacity and audio staging limit.</para>
    /// </summary>
    internal AvStartupBuffer(int videoCapacity, int audioLimit = DefaultAudioLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(videoCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(audioLimit, 1);
        _videoCapacity = videoCapacity;
        _audioLimit = audioLimit;
    }

    /// <summary>
    ///     <para>启动提交时累计成功移交视频桥接源的暂存帧数。</para>
    ///     <para>Cumulative number of staged video frames transferred to the bridge on startup commit.</para>
    /// </summary>
    internal int CommittedVideoFrames { get; private set; }

    /// <summary>
    ///     <para>无锁快速判断是否存在待推送的暂存音频块或待发送的音频 EOF。</para>
    ///     <para>Lock-free fast check for whether staged audio blocks or a pending audio EOF remain.</para>
    /// </summary>
    internal bool HasPendingAudioFast => Volatile.Read(ref _hasPendingAudioFlag) != 0;

    /// <summary>
    ///     <para>已确立的共同原点（百纳秒刻度）。</para>
    ///     <para>Committed shared origin in 100 ns ticks.</para>
    /// </summary>
    internal long OriginTicks => _originTicks;

    /// <summary>
    ///     <para>共同原点是否采用了估计回退或暂存满载提前提交。</para>
    ///     <para>Whether the shared origin used an estimated fallback or a forced commit at staging capacity.</para>
    /// </summary>
    internal bool IsOriginEstimated => _originEstimated;

    /// <summary>
    ///     <para>启动提交后观察到的早于共同原点的有效时间戳次数。</para>
    ///     <para>Count of valid timestamps observed after startup that precede the committed origin.</para>
    /// </summary>
    internal int EarlierPtsAfterStartCount => _earlierPtsAfterStartCount;

    /// <summary>
    ///     <para>启动提交后观察到的最早迟到时间戳（百纳秒刻度）。</para>
    ///     <para>Earliest late timestamp observed after startup in 100 ns ticks.</para>
    /// </summary>
    internal long? EarliestLatePtsTicks => _earliestLatePtsTicks;

    /// <summary>
    ///     <para>共同原点估计或迟到更早时间戳的诊断说明。</para>
    ///     <para>Diagnostic text for estimated origin or late timestamps preceding the origin.</para>
    /// </summary>
    internal string? OriginDiagnostic => _originDiagnostic;

    /// <summary>
    ///     <para>记录解复用打开后提取的容器与双轨元数据候选起点。</para>
    ///     <para>Records container and per-track metadata start candidates extracted on demux open.</para>
    /// </summary>
    internal void SetOpenInfo(MediaAvOpenInfo openInfo) => _openInfo = openInfo;

    /// <summary>
    ///     <para>暂存启动前到达的视频帧并记录首个有效视频时间戳；调用后帧所有权归本暂存器。</para>
    ///     <para>Stages a pre-startup video frame and records the first valid video timestamp; transfers frame ownership to this buffer.</para>
    /// </summary>
    internal void StageVideo(DecodedVideoFrame frame, long? ptsTicks)
    {
        _sawVideoFrame = true;
        if (_actualVideoPtsTicks is null && ptsTicks.HasValue) _actualVideoPtsTicks = ptsTicks.Value;
        _stagedVideo.Enqueue(frame);
    }

    /// <summary>
    ///     <para>暂存启动前到达的音频块并记录首个非估计音频时间戳；调用后块所有权归本暂存器。</para>
    ///     <para>Stages a pre-startup audio block and records the first non-estimated audio timestamp; transfers block ownership to this buffer.</para>
    /// </summary>
    internal void StageAudio(AudioBlock block, bool isEstimated)
    {
        _sawAudioBlock = true;
        if (_actualAudioPtsTicks is null && !isEstimated) _actualAudioPtsTicks = block.StartMediaTime.Ticks;
        _stagedAudio.Enqueue(block);
        Volatile.Write(ref _hasPendingAudioFlag, 1);
    }

    /// <summary>
    ///     <para>标记启动提交前视频轨已正常到达流尾。</para>
    ///     <para>Marks that the video track reached normal EOF before startup commit.</para>
    /// </summary>
    internal void MarkVideoEofBeforeStart() => _videoEofBeforeStart = true;

    /// <summary>
    ///     <para>标记音频正常 EOF 待发送，并按需记录其发生在启动提交之前。</para>
    ///     <para>Marks normal audio EOF as pending and optionally records that it occurred before startup commit.</para>
    /// </summary>
    internal void MarkAudioEofPending(bool beforeStart)
    {
        _audioEofPending = true;
        if (beforeStart) _audioEofBeforeStart = true;
        Volatile.Write(ref _hasPendingAudioFlag, 1);
    }

    /// <summary>
    ///     <para>判断是否已收集到双轨真实首帧/首块（或 EOF）或触及有界暂存上限。</para>
    ///     <para>Checks whether actual first video and audio observations (or EOF) arrived or a staging limit was reached.</para>
    /// </summary>
    internal bool CanCommit() =>
        ((_sawVideoFrame || _videoEofBeforeStart) && (_sawAudioBlock || _audioEofBeforeStart)) ||
        _stagedVideo.Count >= _videoCapacity ||
        _stagedAudio.Count >= _audioLimit;

    /// <summary>
    ///     <para>一次性确立共同原点并将暂存视频帧移交桥接源；非停止状态下桥接拒帧立即报错而非静默丢帧。</para>
    ///     <para>Commits the immutable shared origin and transfers staged video frames to the bridge; throws on non-stopping bridge rejection instead of dropping frames.</para>
    /// </summary>
    internal long Commit(AvVideoFrameSource videoSource, bool isStopping)
    {
        _originTicks = ComputeOriginTicks();
        while (_stagedVideo.TryDequeue(out DecodedVideoFrame? staged))
        {
            if (videoSource.TryPush(staged))
            {
                CommittedVideoFrames++;
                continue;
            }
            staged.Dispose();
            if (!isStopping)
                throw new InvalidOperationException("Video bridge rejected a staged frame during startup commit.");
        }
        if (_videoEofBeforeStart) videoSource.Complete();
        _committed = true;
        return _originTicks;
    }

    /// <summary>
    ///     <para>在阻塞重试中排空暂存音频并触发待发送的音频 EOF，响应传入的内部链接取消令牌。</para>
    ///     <para>Drains staged audio and pending audio EOF with backpressure retry while honoring the supplied internal linked token.</para>
    /// </summary>
    internal void DrainAudioBlocking(
        AudioPlaybackCoordinator<DecodedVideoFrame> coordinator,
        long generation,
        object audioWriteGate,
        object sessionGate,
        Func<bool> isStopping,
        CancellationToken token)
    {
        while (!TryPumpAudio(coordinator, generation, audioWriteGate, sessionGate, isStopping))
        {
            token.ThrowIfCancellationRequested();
            if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    ///     <para>按 FIFO 顺序非阻塞推送暂存音频，排空后发送待处理的音频 EOF；始终先取音频写入锁再短持会话锁。</para>
    ///     <para>Pushes staged audio in FIFO order without blocking and signals pending audio EOF once empty, always acquiring the audio write lock before the session lock.</para>
    /// </summary>
    internal bool TryPumpAudio(
        AudioPlaybackCoordinator<DecodedVideoFrame> coordinator,
        long generation,
        object audioWriteGate,
        object sessionGate,
        Func<bool> isStopping)
    {
        lock (audioWriteGate)
        {
            while (true)
            {
                AudioBlock? head;
                int offset;
                bool finishAudio;
                lock (sessionGate)
                {
                    if (isStopping()) return true;
                    if (_stagedAudio.Count == 0)
                    {
                        finishAudio = _audioEofPending;
                        _audioEofPending = false;
                        Volatile.Write(ref _hasPendingAudioFlag, 0);
                        head = null;
                        offset = 0;
                    }
                    else
                    {
                        head = _stagedAudio.Peek();
                        offset = _stagedAudioOffset;
                        finishAudio = false;
                    }
                }
                if (head is null)
                {
                    if (finishAudio) coordinator.FinishAudio(generation);
                    return true;
                }
                int accepted = coordinator.TryWrite(head, offset);
                if (accepted == 0) return false;
                lock (sessionGate)
                {
                    if (isStopping()) return true;
                    if (_stagedAudio.Count > 0 && ReferenceEquals(_stagedAudio.Peek(), head))
                    {
                        _stagedAudioOffset += accepted;
                        if (_stagedAudioOffset >= head.FrameCount)
                        {
                            _stagedAudio.Dequeue().Dispose();
                            _stagedAudioOffset = 0;
                        }
                    }
                    if (_stagedAudio.Count == 0 && !_audioEofPending) Volatile.Write(ref _hasPendingAudioFlag, 0);
                }
            }
        }
    }

    /// <summary>
    ///     <para>记录启动后出现的早于共同原点的有效时间戳，保留可诊断信息而非静默截断。</para>
    ///     <para>Records valid timestamps arriving after startup that precede the origin for diagnostics rather than silent truncation.</para>
    /// </summary>
    internal void RecordLateEarlierPts(long ptsTicks, string track)
    {
        if (!_committed || ptsTicks >= _originTicks) return;
        _earlierPtsAfterStartCount++;
        if (_earliestLatePtsTicks is null || ptsTicks < _earliestLatePtsTicks.Value)
            _earliestLatePtsTicks = ptsTicks;
        _originDiagnostic = $"Observed earlier {track} PTS ({ptsTicks}) after origin ({_originTicks}) was committed.";
    }

    /// <summary>
    ///     <para>释放暂存队列中残留的全部解码视频帧与音频块。</para>
    ///     <para>Disposes all residual decoded video frames and audio blocks held in the staging queues.</para>
    /// </summary>
    internal void DisposeAll()
    {
        while (_stagedVideo.TryDequeue(out DecodedVideoFrame? frame)) frame.Dispose();
        while (_stagedAudio.TryDequeue(out AudioBlock? block)) block.Dispose();
        _stagedAudioOffset = 0;
        _audioEofPending = false;
        Volatile.Write(ref _hasPendingAudioFlag, 0);
    }

    /// <summary>
    ///     <para>按有理时间基将视频帧原始 PTS 换算为百纳秒刻度。</para>
    ///     <para>Converts a decoded video frame's raw PTS to 100 ns ticks using its rational time base.</para>
    /// </summary>
    internal static long VideoPtsToTicks(DecodedVideoFrame frame)
    {
        Int128 scaled = (Int128)frame.RawPts * frame.TimeBaseNumerator * TimeSpan.TicksPerSecond;
        return checked((long)((scaled + Int128.Sign(scaled) * (frame.TimeBaseDenominator / 2)) / frame.TimeBaseDenominator));
    }

    /// <summary>
    ///     <para>综合实际首个有效时间、流元数据起点与容器起点计算共同原点，信息不足或暂存满载提前提交时显式标记估计状态。</para>
    ///     <para>Computes the shared origin from actual first valid timestamps, stream metadata starts and container start, marking estimated state when forced early or missing timing.</para>
    /// </summary>
    private long ComputeOriginTicks()
    {
        long? effectiveVideo = _actualVideoPtsTicks ?? _openInfo.VideoStartTicks;
        long? effectiveAudio = _actualAudioPtsTicks ?? _openInfo.AudioStartTicks;
        long? container = _openInfo.ContainerStartTicks;

        bool forcedBeforeBothObserved =
            (!_sawVideoFrame && !_videoEofBeforeStart) ||
            (!_sawAudioBlock && !_audioEofBeforeStart);
        bool missingActualVideo = _sawVideoFrame && !_actualVideoPtsTicks.HasValue;
        bool missingActualAudio = _sawAudioBlock && !_actualAudioPtsTicks.HasValue;

        long? minimum = MinOptional(MinOptional(effectiveVideo, effectiveAudio), container);
        if (minimum.HasValue)
        {
            _originEstimated = forcedBeforeBothObserved || missingActualVideo || missingActualAudio;
            if (_originEstimated)
                _originDiagnostic = "Origin committed with estimated fallback or before both tracks delivered actual timestamps.";
            return minimum.Value;
        }

        _originEstimated = true;
        _originDiagnostic = "Origin fell back to zero because neither tracks nor container provided valid start times.";
        return _stagedAudio.Count > 0 ? _stagedAudio.Peek().StartMediaTime.Ticks : 0L;
    }

    /// <summary>
    ///     <para>返回两个可选刻度中的较小值。</para>
    ///     <para>Returns the smaller of two optional tick values.</para>
    /// </summary>
    private static long? MinOptional(long? first, long? second) =>
        first.HasValue && second.HasValue ? Math.Min(first.Value, second.Value) : first ?? second;
}
