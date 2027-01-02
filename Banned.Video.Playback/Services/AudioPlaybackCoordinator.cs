using Banned.Video.Playback.Models;
using System.Diagnostics;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>音频播放协调器节拍与写入路径的累计分段计时诊断快照。</para>
///     <para>Cumulative segmented timing diagnostics snapshot for audio coordinator tick and write paths.</para>
/// </summary>
/// <param name="TickCalls"><para>协调器节拍调用总次数。</para><para>Total coordinator tick invocations.</para></param>
/// <param name="TickLockWaitTicks"><para>节拍等待协调器锁累计耗时（Stopwatch 刻度）。</para><para>Cumulative time waiting for the coordinator lock in Stopwatch ticks.</para></param>
/// <param name="TickSampleTicks"><para>节拍内位置采样累计耗时（Stopwatch 刻度）。</para><para>Cumulative time spent in Sample() during ticks in Stopwatch ticks.</para></param>
/// <param name="TickPumpTicks"><para>节拍内音频泵送累计耗时（Stopwatch 刻度）。</para><para>Cumulative time spent in Pump() during ticks in Stopwatch ticks.</para></param>
/// <param name="TickVideoTicks"><para>节拍内视频调度累计耗时（Stopwatch 刻度）。</para><para>Cumulative time spent in Video.Tick() during ticks in Stopwatch ticks.</para></param>
/// <param name="TryWriteCalls"><para>音频块写入尝试总次数。</para><para>Total TryWrite invocations.</para></param>
/// <param name="TryWriteSamples"><para>写入路径触发位置采样次数。</para><para>Number of Sample() calls triggered by TryWrite.</para></param>
/// <param name="TryWriteZeroCalls"><para>写入路径返回零消耗帧的次数。</para><para>Number of TryWrite calls returning zero consumed frames.</para></param>
/// <param name="TryWriteHoldTicks"><para>写入路径持有协调器锁累计耗时（Stopwatch 刻度）。</para><para>Cumulative time TryWrite held the coordinator lock in Stopwatch ticks.</para></param>
/// <param name="TryWriteSampleTicks"><para>写入路径内位置采样累计耗时（Stopwatch 刻度）。</para><para>Cumulative time spent in Sample() inside TryWrite in Stopwatch ticks.</para></param>
internal readonly record struct AudioCoordinatorTimingDiagnostics(
    long TickCalls,
    long TickLockWaitTicks,
    long TickSampleTicks,
    long TickPumpTicks,
    long TickVideoTicks,
    long TryWriteCalls,
    long TryWriteSamples,
    long TryWriteZeroCalls,
    long TryWriteHoldTicks,
    long TryWriteSampleTicks);

/// <summary>
///     <para>接管已打开的输出和连续 PCM 时间线，由调度端推进双轨会话。</para>
///     <para>Owns an open output and a continuous PCM timeline for scheduler-driven dual-track playback.</para>
/// </summary>
internal sealed class AudioPlaybackCoordinator<TFrame> : IAsyncDisposable where TFrame : class, IDisposable
{
    private const long TryWriteSampleIntervalTicks = TimeSpan.TicksPerMillisecond * 50;
    private readonly object _gate = new();
    private readonly IAudioOutput _output;
    private readonly IPlaybackClock _time;
    private readonly Func<AudioFormat, AudioFormat, ReadOnlyMemory<byte>, byte[]>? _replayConverter;
    private AudioFormat _format;
    private byte[] _window;
    private readonly CancellationTokenSource _stop = new();
    private readonly AudioMediaClock _clock;
    private readonly TickMediaClockSnapshot _tickClock = new();
    private long _generation, _written, _confirmed, _deviceBase, _sent, _zeros;
    private long _insertedSilenceFrames, _skippedOverlapFrames, _lastSampleClockTicks;
    private long _tickCalls, _tickLockWaitTicks, _tickSampleTicks, _tickPumpTicks, _tickVideoTicks;
    private long _tryWriteCalls, _tryWriteSamples, _tryWriteZeroCalls, _tryWriteHoldTicks, _tryWriteSampleTicks;
    private bool _paused, _blocked, _lost, _running, _mapped, _eof, _done, _disposed, _videoDisposed;

    /// <summary>
    ///     <para>无锁向视频调度器传递本拍在协调器锁内采集的媒体时间快照，避免 Video.Tick() 持有或反向获取协调器锁。</para>
    ///     <para>Lock-free per-tick media time snapshot captured under the coordinator lock so Video.Tick() runs outside the coordinator lock without lock inversion.</para>
    /// </summary>
    private sealed class TickMediaClockSnapshot : IMediaClockSource
    {
        private long _ticks;
        private int _valid;

        /// <summary>
        ///     <para>在协调器锁内更新本拍媒体时间快照。</para>
        ///     <para>Updates the per-tick media time snapshot under the coordinator lock.</para>
        /// </summary>
        internal void Set(bool valid, long ticks)
        {
            Volatile.Write(ref _ticks, ticks);
            Volatile.Write(ref _valid, valid ? 1 : 0);
        }

        /// <inheritdoc />
        public bool TryGetMediaTicks(out long ticks)
        {
            if (Volatile.Read(ref _valid) != 0)
            {
                ticks = Volatile.Read(ref _ticks);
                return true;
            }
            ticks = 0;
            return false;
        }
    }
    private bool _buffering = true;
    private Task? _drain, _cleanup;
    private Task _opening = Task.CompletedTask;
    private AudioBlock? _replay;
    private AudioPositionSnapshot? _lastTrustedSnapshot;
    private int _offset;

    /// <summary>
    ///     <para>使用同一原点创建调度器，音频排空后才允许自然结束；可选注入同采样率重放格式转换器。</para>
    ///     <para>Creates a scheduler with a shared origin, gating natural completion on audio drain with an optional same-rate replay format converter.</para>
    /// </summary>
    internal AudioPlaybackCoordinator(
        IAudioOutput output, long generation, AudioFormat format, IFrameSource<TFrame> source,
        IFrameSubmitter<TFrame> submitter, IPlaybackClock time, long originTicks, PlaybackCoreOptions options,
        Func<AudioFormat, AudioFormat, ReadOnlyMemory<byte>, byte[]>? replayConverter = null)
    {
        if (!format.IsInterleaved || format.BytesPerFrame <= 0) throw new ArgumentException(nameof(format));
        _output = output;
        _time = time;
        _replayConverter = replayConverter;
        _generation = generation;
        _format = format;
        _window = new byte[checked(2 * format.SampleRate * format.BytesPerFrame)];
        _clock = new AudioMediaClock(time, originTicks, options.AudioClockTimeoutTicks);
        Video = new PlaybackCore<TFrame>(source, submitter, time, options, _tickClock, originTicks, false);
    }

    /// <summary>
    ///     <para>视频提交、呈现确认和唯一终态来源。</para>
    ///     <para>Video submission, presentation confirmation and sole terminal state source.</para>
    /// </summary>
    internal PlaybackCore<TFrame> Video { get; }

    /// <summary>
    ///     <para>按累计帧数计算绝对媒体时间。</para>
    ///     <para>Computes absolute media time from cumulative frames.</para>
    /// </summary>
    private long Pts(long frames) =>
        checked(_clock.OriginTicks + (long)((Int128)frames * TimeSpan.TicksPerSecond / _format.SampleRate));

    /// <summary>
    ///     <para>按时间戳补静音或裁重，返回已消耗输入帧数，剩余由调用方重试。</para>
    ///     <para>Fills gaps or trims overlaps by timestamp and returns consumed input frames. Retry the remainder.</para>
    /// </summary>
    internal int TryWrite(AudioBlock block, int offset = 0)
    {
        Interlocked.Increment(ref _tryWriteCalls);
        lock (_gate)
        {
            long holdStart = Stopwatch.GetTimestamp();
            try
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (_lost || block.Generation != _generation || _replay != null)
                {
                    Interlocked.Increment(ref _tryWriteZeroCalls);
                    return 0;
                }
                if (_eof || block.Format != _format) throw new InvalidOperationException();
                if (block.GetFrames(offset).IsEmpty)
                {
                    Interlocked.Increment(ref _tryWriteZeroCalls);
                    return 0;
                }
                // 正常节拍已高频采样，写入路径仅在尚未建锚或距上次采样超过 50 ms 时补充采样，消除每包争抢设备线程。
                if (_running && (!_mapped || _time.Now - _lastSampleClockTicks >= TryWriteSampleIntervalTicks))
                {
                    long sampleStart = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _tryWriteSamples);
                    Sample();
                    Interlocked.Add(ref _tryWriteSampleTicks, Stopwatch.GetTimestamp() - sampleStart);
                }
                // 绝对时间就近对齐样本，偏移只加一次。返回值只计消耗的输入帧。
                Int128 scaled = ((Int128)block.StartMediaTime.Ticks - _clock.OriginTicks) * _format.SampleRate;
                const long second = TimeSpan.TicksPerSecond;
                Int128 gap = (scaled + Int128.Sign(scaled) * (second / 2)) / second + offset - _written;
                if (gap > 0)
                {
                    // 每次最多补一个预缓冲周期，设备背压时调用方保留整块重试。
                    int frames = (int)Int128.Min(gap, Math.Max(1, _format.SampleRate * 80L / 1000));
                    using var silence = new AudioBlock(_generation, TimeSpan.FromTicks(Pts(_written)), _format,
                                                       new byte[checked(frames * _format.BytesPerFrame)]);
                    int acceptedSilence = Submit(silence, 0);
                    _insertedSilenceFrames += acceptedSilence;
                    if (acceptedSilence < gap)
                    {
                        Interlocked.Increment(ref _tryWriteZeroCalls);
                        return 0;
                    }
                    gap = 0;
                }
                int skip = (int)Int128.Min(-gap, block.FrameCount - offset);
                if (skip > 0) _skippedOverlapFrames += skip;
                int consumed = offset + skip == block.FrameCount ? skip : skip + Submit(block, offset + skip);
                if (consumed == 0) Interlocked.Increment(ref _tryWriteZeroCalls);
                return consumed;
            }
            finally
            {
                Interlocked.Add(ref _tryWriteHoldTicks, Stopwatch.GetTimestamp() - holdStart);
            }
        }
    }

    /// <summary>
    ///     <para>把设备接收的内容及预期静音一并纳入重放窗口。</para>
    ///     <para>Retains accepted content and intentional silence in the replay window.</para>
    /// </summary>
    private int Submit(AudioBlock block, int offset)
    {
        ReadOnlySpan<byte> data = block.GetFrames(offset);
        int count = _output.TryWrite(block, offset).AcceptedFrames;
        if (count == 0) return 0;
        int bytes = _format.BytesPerFrame;
        int keep = Math.Min(count, _window.Length / bytes);
        data = data.Slice((count - keep) * bytes, keep * bytes);
        _written += count;
        int start = WindowIndex(_written - keep);
        int split = Math.Min(data.Length, _window.Length - start);
        data[..split].CopyTo(_window.AsSpan(start));
        data[split..].CopyTo(_window);
        Commit(count);
        return count;
    }

    /// <summary>
    ///     <para>计算环形重放窗口的字节偏移。</para>
    ///     <para>Computes a byte offset in the circular replay window.</para>
    /// </summary>
    private int WindowIndex(long frame) =>
        (int)(frame % (_window.Length / _format.BytesPerFrame)) * _format.BytesPerFrame;

    /// <summary>
    ///     <para>记录当前设备实际接收的内容。</para>
    ///     <para>Records content actually accepted by this device.</para>
    /// </summary>
    private void Commit(int count)
    {
        if (_mapped && count > 0)
            _clock.Append(new(_generation, _format.SampleRate, _sent - _deviceBase + _zeros,
                              count, Pts(_sent), Pts(_sent + count) - Pts(_sent)));
        _sent += count;
    }

    /// <summary>
    ///     <para>尝试标记本代音频输入结束；若协调器处于设备失效或代次不匹配状态返回假，不丢失 EOF 信号。</para>
    ///     <para>Attempts to mark audio input EOF for the generation, returning false when lost or mismatched so EOF is not dropped.</para>
    /// </summary>
    internal bool TryFinishAudio(long generation)
    {
        lock (_gate)
        {
            if (_lost || generation != _generation) return false;
            _eof = true;
            return true;
        }
    }

    /// <summary>
    ///     <para>标记本代音频输入结束。</para>
    ///     <para>Marks the end of audio input for this generation.</para>
    /// </summary>
    internal void FinishAudio(long generation) => _ = TryFinishAudio(generation);

    /// <summary>
    ///     <para>单锁原子读取当前写入目标代次、协商格式以及是否允许直接写入。</para>
    ///     <para>Atomically reads the active write generation, negotiated format and write-readiness under a single lock.</para>
    /// </summary>
    internal (long Generation, AudioFormat Format, bool ReadyForWrite) GetWriteTarget()
    {
        lock (_gate) return (_generation, _format, !_lost && _replay == null);
    }

    /// <summary>
    ///     <para>当前代次最近一次经时钟验证通过的可信设备位置快照；跨代重开后重置为空。</para>
    ///     <para>Latest clock-verified trusted device position snapshot of the active generation, reset to null on reopen.</para>
    /// </summary>
    internal AudioPositionSnapshot? LastTrustedSnapshot
    {
        get { lock (_gate) return _lastTrustedSnapshot; }
    }

    /// <summary>
    ///     <para>设置用户暂停意图。</para>
    ///     <para>Sets user pause intent.</para>
    /// </summary>
    internal void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>设置系统阻塞状态。</para>
    ///     <para>Sets system blocking state.</para>
    /// </summary>
    internal void SetBlocked(bool blocked)
    {
        lock (_gate)
        {
            _blocked = blocked;
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>所有阻塞解除后才允许调度恢复。</para>
    ///     <para>Allows scheduling to resume only after all blockers clear.</para>
    /// </summary>
    private void ApplyPause()
    {
        if (_stop.IsCancellationRequested) return;
        bool pause = _paused || _blocked || _lost;
        _clock.PauseHandoff(pause);
        if (pause) Video.Suspend();
        else Video.Resume();
        if (pause && _running)
        {
            _output.Pause(_generation);
            _running = false;
            Sample();
        }
    }

    /// <summary>
    ///     <para>仅采信本代实测位置，欠载补零不计入内容，并返回本次设备快照查询耗时（Stopwatch 刻度）。</para>
    ///     <para>Trusts measured positions of this generation only, excludes underrun silence and returns this snapshot query duration in Stopwatch ticks.</para>
    /// </summary>
    private long Sample()
    {
        _lastSampleClockTicks = _time.Now;
        long queryStart = Stopwatch.GetTimestamp();
        var sample = _output.GetPositionSnapshot(_generation);
        long queryElapsed = Stopwatch.GetTimestamp() - queryStart;
        if (sample.DeviceGeneration != _generation) return queryElapsed;
        if (sample.UnderrunFrames > _zeros)
        {
            _clock.Append(new(_generation, _format.SampleRate, _sent - _deviceBase + _zeros,
                              sample.UnderrunFrames - _zeros, Pts(_sent), 0, true));
            _zeros = sample.UnderrunFrames;
            if (_running && !_eof)
            {
                _buffering = true;
                _output.Pause(_generation);
                _running = false;
            }
        }
        if (!_clock.Update(sample, _running))
        {
            if (_clock.NeedsReanchor) throw new InvalidOperationException($"Audio clock: {_clock.State}");
            return queryElapsed;
        }
        _lastTrustedSnapshot = sample;

        _confirmed = _deviceBase + _clock.MeasuredContentFrames;
        if (_drain?.IsCompletedSuccessfully == true && _confirmed == _written)
        {
            _clock.Handoff();
            _running = false;
            _done = true;
            _clock.PauseHandoff(_paused || _blocked);
            Video.AllowEnd();
        }
        return queryElapsed;
    }

    /// <summary>
    ///     <para>推进重放、预缓冲、自然排空和视频调度。</para>
    ///     <para>Advances replay, prebuffering, natural drain and video scheduling.</para>
    /// </summary>
    internal PlaybackTickResult Tick() => Tick(out _);

    /// <summary>
    ///     <para>推进重放、预缓冲、自然排空和视频调度，并输出本次节拍专属的设备位置查询耗时（未查询时为 NaN）。</para>
    ///     <para>Advances replay, prebuffering, natural drain and video scheduling while reporting this tick's exclusive device position query duration (NaN if none).</para>
    /// </summary>
    internal PlaybackTickResult Tick(out double audioQueryMs)
    {
        long queryTicks = -1;
        long lockStart = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            long afterLock = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _tickCalls);
            Interlocked.Add(ref _tickLockWaitTicks, afterLock - lockStart);
            _stop.Token.ThrowIfCancellationRequested();
            if (!_lost && !_done && !_paused && !_blocked)
            {
                bool pausedByUnderrun = false;
                if (_running)
                {
                    long sampleStart = Stopwatch.GetTimestamp();
                    queryTicks = Sample();
                    Interlocked.Add(ref _tickSampleTicks, Stopwatch.GetTimestamp() - sampleStart);
                    pausedByUnderrun = !_running && _buffering;
                }
                // 本拍刚因欠载暂停时跳过同拍 Pump()，防止 1 ms 内立即重启形成 Pause/Start 振荡。
                if (!_done && !pausedByUnderrun)
                {
                    long pumpStart = Stopwatch.GetTimestamp();
                    long pumpQuery = Pump();
                    Interlocked.Add(ref _tickPumpTicks, Stopwatch.GetTimestamp() - pumpStart);
                    if (pumpQuery >= 0) queryTicks = queryTicks >= 0 ? queryTicks + pumpQuery : pumpQuery;
                }
            }
            if (!_paused && !_blocked && !_lost && _clock.TryGetMediaTicks(out long mediaTicks))
                _tickClock.Set(true, mediaTicks);
            else
                _tickClock.Set(false, 0);
            audioQueryMs = queryTicks >= 0 ? queryTicks * 1000.0 / Stopwatch.Frequency : double.NaN;
        }
        // 在释放协调器锁后再执行 Video.Tick()（含渲染），彻底解耦 L5 与 L6 渲染耗时并保持 L5 < L6 严格无环。
        long videoStart = Stopwatch.GetTimestamp();
        PlaybackTickResult result = Video.Tick();
        Interlocked.Add(ref _tickVideoTicks, Stopwatch.GetTimestamp() - videoStart);
        return result;
    }

    /// <summary>
    ///     <para>无锁读取节拍锁等待、采样、泵送、视频调度与写入路径的累计分段计时诊断。</para>
    ///     <para>Reads cumulative lock-wait, sample, pump, video-tick and write-path timing diagnostics without locking.</para>
    /// </summary>
    internal AudioCoordinatorTimingDiagnostics GetTimingDiagnostics() => new(
        Interlocked.Read(ref _tickCalls),
        Interlocked.Read(ref _tickLockWaitTicks),
        Interlocked.Read(ref _tickSampleTicks),
        Interlocked.Read(ref _tickPumpTicks),
        Interlocked.Read(ref _tickVideoTicks),
        Interlocked.Read(ref _tryWriteCalls),
        Interlocked.Read(ref _tryWriteSamples),
        Interlocked.Read(ref _tryWriteZeroCalls),
        Interlocked.Read(ref _tryWriteHoldTicks),
        Interlocked.Read(ref _tryWriteSampleTicks));

    /// <summary>
    ///     <para>首帧就绪且已缓存八十毫秒或到达短尾时启动，返回本次触发的设备位置查询耗时（未查询时为 -1）。</para>
    ///     <para>Starts with video ready and eighty milliseconds buffered or a short tail, returning device query ticks or -1 when unsampled.</para>
    /// </summary>
    private long Pump()
    {
        long queryTicks = -1;
        if (_replay != null)
        {
            int accepted = _output.TryWrite(_replay, _offset).AcceptedFrames;
            Commit(accepted);
            _offset += accepted;
            if (_offset == _replay.FrameCount)
            {
                _replay.Dispose();
                _replay = null;
            }
        }
        bool tail = _eof && _replay == null;
        if (!_running)
        {
            if (Video.Statistics.FramesEnqueued == 0 && !Video.ProducerDone) return -1;
            if (_buffering && !tail && (_sent - _confirmed) * 1000 < 80L * _format.SampleRate) return -1;
            if (!_mapped)
            {
                long count = _sent - _deviceBase;
                if (count == 0)
                {
                    _clock.StartMonotonic(_written == 0 ? 0 : Pts(_confirmed) - _clock.OriginTicks);
                    _done = true;
                    Video.AllowEnd();
                    return -1;
                }
                _clock.Reanchor(new(_generation, _format.SampleRate, 0, count, Pts(_deviceBase),
                                    Pts(_sent) - Pts(_deviceBase)));
                _mapped = true;
            }
            _output.Start(_generation);
            _buffering = false;
            _running = true;
            queryTicks = Sample();
        }
        if (tail && !_done)
        {
            // 由关闭设备取消排空，直接观察设备任务，避免取消包装任务滞后一拍。
            _drain ??= _output.DrainAsync(_generation);
            if (_drain.IsCompleted)
            {
                _drain.GetAwaiter().GetResult();
                long tailQuery = Sample();
                queryTicks = queryTicks >= 0 ? queryTicks + tailQuery : tailQuery;
            }
        }
        return queryTicks;
    }

    /// <summary>
    ///     <para>当前已提交的代次，用于与路由控制器对齐所有权。</para>
    ///     <para>Currently committed generation used to align ownership with the route controller.</para>
    /// </summary>
    internal long ActiveGeneration
    {
        get { lock (_gate) return _generation; }
    }

    /// <summary>
    ///     <para>已确认播放位置，用于与路由可信位置对齐。</para>
    ///     <para>Confirmed playback position used to align trusted route positions.</para>
    /// </summary>
    internal long ConfirmedFrames
    {
        get { lock (_gate) return _confirmed; }
    }

    /// <summary>
    ///     <para>已提交内容末端，用于计算未播重放范围。</para>
    ///     <para>End of submitted content used to compute the unplayed replay range.</para>
    /// </summary>
    internal long WrittenFrames
    {
        get { lock (_gate) return _written; }
    }

    /// <summary>
    ///     <para>有限重放窗口容量，以帧计。</para>
    ///     <para>Capacity of the bounded replay window in frames.</para>
    /// </summary>
    internal long ReplayWindowFrames => _window.Length / _format.BytesPerFrame;

    /// <summary>
    ///     <para>当前生效的协商音频格式。</para>
    ///     <para>Active negotiated audio format.</para>
    /// </summary>
    internal AudioFormat Format
    {
        get { lock (_gate) return _format; }
    }

    /// <summary>
    ///     <para>双轨共用的原始时间起点（百纳秒刻度）。</para>
    ///     <para>Shared raw timeline origin in 100 ns ticks.</para>
    /// </summary>
    internal long OriginTicks => _clock.OriginTicks;

    /// <summary>
    ///     <para>当前音频时钟状态。</para>
    ///     <para>Current audio clock state.</para>
    /// </summary>
    internal AudioClockState ClockState
    {
        get { lock (_gate) return _clock.State; }
    }

    /// <summary>
    ///     <para>累计观察到的欠载补零帧数。</para>
    ///     <para>Total underrun zero-fill frames observed.</para>
    /// </summary>
    internal long UnderrunFrames
    {
        get { lock (_gate) return _zeros; }
    }

    /// <summary>
    ///     <para>因音频时间线正向间断实际补入的静音帧数（不含设备欠载补零）。</para>
    ///     <para>Total silence frames inserted for forward audio timeline gaps, excluding device underrun zero-fill.</para>
    /// </summary>
    internal long InsertedSilenceFrames
    {
        get { lock (_gate) return _insertedSilenceFrames; }
    }

    /// <summary>
    ///     <para>因音频时间线重叠实际裁剪跳过的输入帧数。</para>
    ///     <para>Total input frames trimmed for overlapping audio timestamps.</para>
    /// </summary>
    internal long SkippedOverlapFrames
    {
        get { lock (_gate) return _skippedOverlapFrames; }
    }

    /// <summary>
    ///     <para>当前代音频输入是否已收到结束信号。</para>
    ///     <para>Whether audio EOF has been signaled for the active generation.</para>
    /// </summary>
    internal bool AudioEnded
    {
        get { lock (_gate) return _eof; }
    }

    /// <summary>
    ///     <para>音频是否已排空并移交单调时钟。</para>
    ///     <para>Whether audio has drained and handed off to the monotonic clock.</para>
    /// </summary>
    internal bool AudioDrained
    {
        get { lock (_gate) return _done; }
    }

    /// <summary>
    ///     <para>无副作用只读窥视相对共同原点的当前媒体时间与时钟状态，绝不推进时钟或触发超时迁移。</para>
    ///     <para>Peeks current media time relative to the shared origin and clock state without side effects or state transitions.</para>
    /// </summary>
    internal bool TryPeekMediaTicks(out long ticks, out AudioClockState state)
    {
        lock (_gate) return _clock.TryPeekMediaTicks(out ticks, out state);
    }

    /// <summary>
    ///     <para>读取相对共同原点的当前媒体时间，无有效位置时返回假。</para>
    ///     <para>Reads the current media time relative to the shared origin, returning false when unavailable.</para>
    /// </summary>
    internal bool TryGetMediaTicks(out long ticks)
    {
        lock (_gate) return _clock.TryGetMediaTicks(out ticks);
    }

    /// <summary>
    ///     <para>按当前代设备相对坐标校验快照并经时钟映射推进已确认位置。</para>
    ///     <para>Validates a snapshot in current-generation device-relative coordinates and advances the confirmed position through the clock mapping.</para>
    /// </summary>
    internal bool TryConfirmSnapshot(AudioPositionSnapshot snapshot)
    {
        lock (_gate)
        {
            if (snapshot.DeviceGeneration != _generation || !snapshot.IsValid ||
                snapshot.Reliability == AudioClockReliability.Unavailable ||
                snapshot.Frequency <= 0 || snapshot.Position < 0 ||
                _clock.NeedsReanchor || _clock.State == AudioClockState.Monotonic) return false;
            // 快照位置相对本代设备起点，时钟内容帧也相对 _deviceBase，避免跨代混用全局坐标。
            Int128 frames = (Int128)snapshot.Position * _format.SampleRate / snapshot.Frequency;
            long submitted = _sent - _deviceBase;
            long tolerance = Math.Max(1, _format.SampleRate / 100) + _zeros;
            if (frames + tolerance < _clock.MeasuredContentFrames || frames > submitted + tolerance) return false;
            // 时钟尚无映射段时 Update 直接返回 false 且不冻结，此处单独执行严格零起始校验。
            if (!_mapped)
            {
                if (frames != 0 || submitted != 0 || snapshot.SampledAtClockTicks > _time.Now) return false;
                _confirmed = Math.Max(_confirmed, _deviceBase);
                return true;
            }
            if (_clock.Update(snapshot, _running))
            {
                _confirmed = Math.Max(_confirmed, _deviceBase + _clock.MeasuredContentFrames);
                return true;
            }
            // 致命采样冻结必须拒绝恢复；迟到同代快照或微小回退可沿用已确认位置。
            return !_clock.NeedsReanchor && _clock.State != AudioClockState.InvalidSample;
        }
    }

    /// <summary>
    ///     <para>原子标记系统阻塞与设备失效，不调用失效设备的 Pause。</para>
    ///     <para>Atomically marks system blocking and device loss without calling Pause on the failed device.</para>
    /// </summary>
    internal void MarkRouteInterrupted(long generation)
    {
        lock (_gate)
        {
            if (!_done && !_lost && generation == _generation)
            {
                _lost = true;
                _running = false;
                _clock.Invalidate();
            }
            _clock.PauseHandoff(true);
            Video.Suspend();
        }
    }

    /// <summary>
    ///     <para>隔离失效设备，忽略旧代通知，不依赖设备响应停流。</para>
    ///     <para>Isolates a failed device and ignores stale notifications without relying on device pause.</para>
    /// </summary>
    internal void DeviceLost(long generation) => MarkRouteInterrupted(generation);

    /// <summary>
    ///     <para>从最后可信位置恢复，超窗时明确拒绝跳过内容。</para>
    ///     <para>Recovers from the last trusted position and explicitly refuses to skip expired content.</para>
    /// </summary>
    internal Task RecoverAsync(long generation, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            if (!_lost || generation <= _generation || !_opening.IsCompleted) throw new InvalidOperationException();
            if (_written - _confirmed > _window.Length / _format.BytesPerFrame)
                throw new InvalidOperationException("Unrecoverable: PCM replay window exceeded.");
            return _opening = ReopenAsync(generation, cancellationToken);
        }
    }

    /// <summary>
    ///     <para>关闭旧代并重协商格式后重建未播放后缀；格式不可转换时立即关闭新设备。</para>
    ///     <para>Closes the old generation, renegotiates format and rebuilds the unplayed suffix, closing a new device immediately when conversion is unavailable.</para>
    /// </summary>
    private async Task ReopenAsync(long generation, CancellationToken cancellationToken)
    {
        await _output.CloseAsync(_generation).ConfigureAwait(false);
        lock (_gate) _generation = generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var format = await _output.OpenAsync(generation, _format, linked.Token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                int length = checked((int)(_written - _confirmed) * _format.BytesPerFrame);
                byte[]? data = length > 0 ? ExtractReplayLocked(length) : null;
                if (format != _format)
                {
                    if (_replayConverter is null || format.SampleRate != _format.SampleRate)
                        throw new AudioFormatUnavailableException(
                            "Unrecoverable: negotiated format differs and cannot convert the replay window.");
                    if (data is not null)
                    {
                        data = _replayConverter(_format, format, data);
                        int expectedBytes = length / _format.BytesPerFrame * format.BytesPerFrame;
                        if (data.Length != expectedBytes)
                            throw new InvalidOperationException(
                                "Unrecoverable: replay converter changed the frame count.");
                    }
                }
                ApplyReopenLocked(generation, format, data);
            }
        }
        catch
        {
            await CloseReopenedAsync(generation).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     <para>从环形重放窗口提取未播放字节后缀。</para>
    ///     <para>Extracts the unplayed byte suffix from the circular replay window.</para>
    /// </summary>
    private byte[] ExtractReplayLocked(int length)
    {
        int start = WindowIndex(_confirmed);
        int split = Math.Min(length, _window.Length - start);
        byte[] data = new byte[length];
        _window.AsSpan(start, split).CopyTo(data);
        _window.AsSpan(0, length - split).CopyTo(data.AsSpan(split));
        return data;
    }

    /// <summary>
    ///     <para>提交重开后的代次、格式与重放块并恢复阻塞状态。</para>
    ///     <para>Commits reopened generation, format and replay block, then restores blocking state.</para>
    /// </summary>
    private void ApplyReopenLocked(long generation, AudioFormat format, byte[]? data)
    {
        _drain = null;
        _lastTrustedSnapshot = null;
        _replay?.Dispose();
        _replay = null;
        _offset = 0;
        _sent = _deviceBase = _confirmed;
        _zeros = 0;
        _mapped = false;
        _buffering = true;
        if (format != _format)
        {
            _format = format;
            _window = new byte[checked(2 * format.SampleRate * format.BytesPerFrame)];
            // 转换后的重放内容按全局帧坐标写回新环形窗口，供下一次中断提取。
            if (data is { Length: > 0 })
            {
                int start = WindowIndex(_confirmed);
                int split = Math.Min(data.Length, _window.Length - start);
                data.AsSpan(0, split).CopyTo(_window.AsSpan(start));
                data.AsSpan(split).CopyTo(_window);
            }
        }
        if (data is { Length: > 0 })
            _replay = new AudioBlock(generation, TimeSpan.FromTicks(Pts(_confirmed)), format, data);
        _lost = false;
        ApplyPause();
    }

    /// <summary>
    ///     <para>重开失败后关闭刚打开的新设备，关闭超时必须继续上报。</para>
    ///     <para>Closes the newly opened device after a failed reopen, always propagating a close timeout.</para>
    /// </summary>
    private async Task CloseReopenedAsync(long generation)
    {
        try
        {
            await _output.CloseAsync(generation).ConfigureAwait(false);
        }
        catch (Exception error) when (AudioDeviceFailureClassifier.IsCloseTimeout(error))
        {
            throw;
        }
        catch (Exception)
        {
            // 新设备已退出并释放，保留原始恢复错误。
        }
    }

    /// <summary>
    ///     <para>取消并等待清理；若设备关闭超时则保留所有权，再次调用时重新尝试关闭。</para>
    ///     <para>Cancels and awaits cleanup; retains ownership on device close timeout so subsequent calls retry closing.</para>
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            if (_cleanup is { IsCompleted: false } inFlight) return new ValueTask(inFlight);
            Task task = CloseAsync();
            if (!task.IsCompleted) _cleanup = task;
            return new ValueTask(task);
        }
    }

    /// <summary>
    ///     <para>先取消两轨并回收视频，再等待重开退出并关闭设备；关闭失败或超时时允许重试。</para>
    ///     <para>Cancels both tracks and releases video before awaiting reopen and closing the device, allowing retry on timeout or failure.</para>
    /// </summary>
    private async Task CloseAsync()
    {
        bool closed = false;
        try
        {
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            Video.Cancel();
            await _opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _replay?.Dispose();
            _replay = null;
            if (!_videoDisposed)
            {
                await Video.DisposeAsync().ConfigureAwait(false);
                _videoDisposed = true;
            }
            long generation;
            lock (_gate) generation = _generation;
            await _output.CloseAsync(generation).ConfigureAwait(false);
            closed = true;
        }
        finally
        {
            lock (_gate)
            {
                if (closed)
                {
                    _disposed = true;
                    _stop.Dispose();
                }
                else
                {
                    // 关闭超时或失败时保留所有权并清除在途任务，允许后续调用再次尝试关闭。
                    _cleanup = null;
                }
            }
        }
    }
}
