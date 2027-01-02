using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Playback.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Banned.Video.Sandbox.Android.Services.M9;

/// <summary>
///     <para>专用输出线程独占 AAudio 流与环形读端，控制端串行提交命令，零 unsafe。</para>
///     <para>Dedicated output thread owns the AAudio stream and ring reader while control commands are serialized, with zero unsafe code.</para>
/// </summary>
internal sealed class AAudioOutput : IAudioOutput, IAudioGainControl
{
    private const int DefaultTimeoutMs = 2000;
    private const long WriteTimeoutNanos = 0L;
    private const long StateWaitNanos = 50_000_000;
    private readonly Lock _gate = new();
    private readonly IPlaybackClock _clock;
    private readonly IAAudioNative _native;
    private readonly int _timeoutMs;
    private readonly bool _muted;
    private AudioPositionSnapshot _snapshot, _previousPosition;
    private long _generation, _monotonicBaseNanos, _framesReadBase, _underrunBase;
    private Thread? _thread;
    private nint _stream;
    private GCHandle _pinned;
    private byte[]? _scratch;
    private volatile PcmRingBuffer? _ring;
    private AudioGain? _gain;
    private volatile Action? _command;
    private volatile Exception? _failure;
    private volatile bool _closing;
    private TaskCompletionSource? _drain;
    private bool _running;
    private long _accepted, _consumed, _submitted, _tail, _pauseCount, _maxBufferedInDevice;
    private long _writeCount, _writeTotalTicks, _writeMaxTicks;
    private long _nativeSampleCount, _nativeSampleTotalTicks, _nativeSampleMaxTicks;
    private long _invokeWaitCount, _invokeWaitTotalTicks, _invokeWaitMaxTicks;
    private int _capacity, _reportedCapacity, _burstFrames, _pumpChunkFrames, _pendingOffset, _pendingFrames, _pendingContent;

    /// <summary>
    ///     <para>仅显式打开时建立资源；可注入托管原生替身与有界超时用于离线测试。</para>
    ///     <para>Creates resources only on explicit open; accepts a managed native double and bounded timeout for offline tests.</para>
    /// </summary>
    public AAudioOutput(
        IPlaybackClock clock, bool initiallyMuted = false, IAAudioNative? native = null, int timeoutMs = DefaultTimeoutMs)
    {
        _clock = clock;
        _muted = initiallyMuted;
        _native = native ?? new AAudioNative();
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
    }

    /// <summary>
    ///     <para>仅已完成打开且尚未关闭或故障的输出可申请宿主焦点。</para>
    ///     <para>Only an open output that is neither closing nor faulted can request host focus.</para>
    /// </summary>
    internal bool IsOpen
    {
        get
        {
            lock (_gate) return _thread != null && _ring != null && !_closing && _failure == null;
        }
    }

    /// <summary>
    ///     <para>当前代次的 AAudio 失败分类，健康时为 None。</para>
    ///     <para>Classified AAudio failure of the current generation, or None when healthy.</para>
    /// </summary>
    internal AAudioFailureKind FailureKind => _failure switch
    {
        null => AAudioFailureKind.None,
        AAudioException error => AAudioErrors.Classify(error.Result),
        _ => AAudioFailureKind.Other
    };

    /// <summary>
    ///     <para>最近一次采样到的只读位置快照，供故障退出诊断使用。</para>
    ///     <para>Most recently sampled read-only position snapshot for fault-exit diagnostics.</para>
    /// </summary>
    internal AudioPositionSnapshot LastPositionSnapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    /// <summary>
    ///     <para>当前代次累计欠载补零帧数。</para>
    ///     <para>Cumulative zero-filled underrun frames for the current generation.</para>
    /// </summary>
    internal long UnderrunFrames => _ring?.UnderrunFrames ?? 0;

    /// <summary>
    ///     <para>当前代次已从环缓冲消费的内容帧数。</para>
    ///     <para>Content frames consumed from the ring buffer for the current generation.</para>
    /// </summary>
    internal long ConsumedFrames => Volatile.Read(ref _consumed);

    /// <summary>
    ///     <para>当前代次已提交给 AAudio 的总帧数。</para>
    ///     <para>Total frames submitted to AAudio for the current generation.</para>
    /// </summary>
    internal long SubmittedFrames => Volatile.Read(ref _submitted);

    /// <summary>
    ///     <para>当前代次实际执行原生流暂停的次数。</para>
    ///     <para>Number of native AAudio stream pauses executed for the current generation.</para>
    /// </summary>
    internal long PauseCount => Volatile.Read(ref _pauseCount);

    /// <summary>
    ///     <para>当前代次 AAudio 原生流缓冲总容量（帧）。</para>
    ///     <para>Total native AAudio stream buffer capacity in frames for the current generation.</para>
    /// </summary>
    internal int StreamCapacityFrames => Volatile.Read(ref _capacity);

    /// <summary>
    ///     <para>当前代次单次泵送分块上限（帧）。</para>
    ///     <para>Maximum frames pumped per chunk for the current generation.</para>
    /// </summary>
    internal int PumpChunkFrames => Volatile.Read(ref _pumpChunkFrames);

    /// <summary>
    ///     <para>当前代次 AAudio 原生报告的硬件突发帧数。</para>
    ///     <para>Native hardware burst size in frames reported by AAudio for the current generation.</para>
    /// </summary>
    internal int BurstFrames => Volatile.Read(ref _burstFrames);

    /// <summary>
    ///     <para>冷分支观测到的设备内部最高待播缓冲帧数。</para>
    ///     <para>Maximum device-buffered frames observed on empty-ring checks.</para>
    /// </summary>
    internal long MaxBufferedInDeviceFrames => Volatile.Read(ref _maxBufferedInDevice);

    /// <summary>
    ///     <para>无锁读取原生写、原生位置采样与控制命令自旋等待的均值与峰值毫秒耗时。</para>
    ///     <para>Reads lock-free average and peak millisecond timings for native write, native position sampling and invoke spin-wait.</para>
    /// </summary>
    internal (double WriteAvgMs, double WriteMaxMs, double NativeSampleAvgMs, double NativeSampleMaxMs, double InvokeWaitAvgMs, double InvokeWaitMaxMs) GetTimingSummary()
    {
        double toMs = 1000.0 / Stopwatch.Frequency;
        long wc = Volatile.Read(ref _writeCount);
        long sc = Volatile.Read(ref _nativeSampleCount);
        long ic = Volatile.Read(ref _invokeWaitCount);
        return (wc > 0 ? Volatile.Read(ref _writeTotalTicks) * toMs / wc : 0, Volatile.Read(ref _writeMaxTicks) * toMs,
                sc > 0 ? Volatile.Read(ref _nativeSampleTotalTicks) * toMs / sc : 0, Volatile.Read(ref _nativeSampleMaxTicks) * toMs,
                ic > 0 ? Volatile.Read(ref _invokeWaitTotalTicks) * toMs / ic : 0, Volatile.Read(ref _invokeWaitMaxTicks) * toMs);
    }

    /// <summary>
    ///     <para>以严格递增代次打开共享输出流并返回协商格式。</para>
    ///     <para>Opens a shared output stream with a strictly increasing generation.</para>
    /// </summary>
    public ValueTask<AudioFormat> OpenAsync(
        long generation, AudioFormat requested, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!requested.IsInterleaved) throw new ArgumentException("Expected interleaved PCM.", nameof(requested));
        lock (_gate)
        {
            if (_thread != null || generation <= _generation) throw new InvalidOperationException("Output active or stale generation.");
            _generation = generation;
            _failure = null;
            _closing = _running = false;
            _command = null; _drain = null;
            _accepted = _tail = _pauseCount = 0;
            Volatile.Write(ref _consumed, 0);
            Volatile.Write(ref _submitted, 0);
            Volatile.Write(ref _maxBufferedInDevice, 0);
            Volatile.Write(ref _burstFrames, 0);
            Volatile.Write(ref _writeCount, 0); Volatile.Write(ref _writeTotalTicks, 0); Volatile.Write(ref _writeMaxTicks, 0);
            Volatile.Write(ref _nativeSampleCount, 0); Volatile.Write(ref _nativeSampleTotalTicks, 0); Volatile.Write(ref _nativeSampleMaxTicks, 0);
            Volatile.Write(ref _invokeWaitCount, 0); Volatile.Write(ref _invokeWaitTotalTicks, 0); Volatile.Write(ref _invokeWaitMaxTicks, 0);
            _framesReadBase = _underrunBase = 0;
            _snapshot = _previousPosition = default;
            _pendingOffset = _pendingFrames = _pendingContent = 0;
            var ready = new TaskCompletionSource<AudioFormat>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => Run(requested, ready)) { IsBackground = true, Name = "AAudio Output" };
            thread.Start();
            _thread = thread;
            return AwaitOpen(ready.Task, generation, cancellationToken);
        }
    }

    /// <summary>
    ///     <para>取消打开时也等待所有者线程退出。</para>
    ///     <para>Waits for owner exit even when opening is cancelled.</para>
    /// </summary>
    private async ValueTask<AudioFormat> AwaitOpen(Task<AudioFormat> ready, long generation, CancellationToken token)
    {
        try { return await ready.WaitAsync(token).ConfigureAwait(false); }
        catch
        {
            try { await CloseAsync(generation).ConfigureAwait(false); }
            catch (InvalidOperationException) when (ready.IsFaulted) { }
            throw;
        }
    }

    /// <summary>
    ///     <para>拒绝未打开、已故障或旧代请求。</para>
    ///     <para>Rejects unopened, faulted or stale requests.</para>
    /// </summary>
    private void Require(long generation)
    {
        if (_thread == null || generation != _generation) throw new InvalidOperationException("Inactive generation.");
        if (_failure != null) throw new InvalidOperationException("Output failed.", _failure);
        if (_closing) throw new InvalidOperationException("Closing.");
        if (_ring == null) throw new InvalidOperationException("Opening.");
    }

    /// <summary>
    ///     <para>控制端持锁等待命令确认，音频线程不取控制锁。</para>
    ///     <para>Waits under the control lock for acknowledgement without locking the audio thread.</para>
    /// </summary>
    private void Invoke(Action action)
    {
        _command = action;
        long waitStart = Stopwatch.GetTimestamp();
        long start = Environment.TickCount64;
        SpinWait wait = default;
        while (_command != null && _failure == null)
        {
            if (Environment.TickCount64 - start >= _timeoutMs)
            {
                _closing = true;
                var error = new TimeoutException("AAudio command timed out.");
                _failure = error;
                _drain?.TrySetException(error);
                throw error;
            }
            wait.SpinOnce();
        }
        long waitElapsed = Stopwatch.GetTimestamp() - waitStart;
        Volatile.Write(ref _invokeWaitCount, _invokeWaitCount + 1);
        Volatile.Write(ref _invokeWaitTotalTicks, _invokeWaitTotalTicks + waitElapsed);
        if (waitElapsed > _invokeWaitMaxTicks) Volatile.Write(ref _invokeWaitMaxTicks, waitElapsed);
        Require(_generation);
    }

    /// <summary>
    ///     <para>同步写入可用空间，排空期间返回零。</para>
    ///     <para>Writes available space synchronously and returns zero while draining.</para>
    /// </summary>
    public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
    {
        lock (_gate)
        {
            Require(block.Generation);
            if (block.Format != _ring!.Format) throw new ArgumentException("Format mismatch.", nameof(block));
            if (_drain is { Task.IsCompleted: false }) return default;
            int written = _ring.Write(block.GetFrames(frameOffset));
            _accepted += written;
            return new AudioWriteResult(written);
        }
    }

    /// <summary>
    ///     <para>线程安全地设置运行时 PCM 增益倍率与静音，由 AudioGain 平滑渐变。</para>
    ///     <para>Thread-safely sets runtime PCM gain multiplier and mute, ramped smoothly by AudioGain.</para>
    /// </summary>
    public void SetGain(float multiplier, bool muted = false)
    {
        lock (_gate)
        {
            Require(_generation);
            // 单次发布有效倍率，避免音频线程读到音量与静音的中间组合。
            _gain!.Volume = muted ? 0 : multiplier;
        }
    }

    /// <summary>
    ///     <para>启动或恢复消费。</para>
    ///     <para>Starts or resumes consumption.</para>
    /// </summary>
    public void Start(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            Invoke(() =>
            {
                if (_running) return;
                AAudioInterop.Check(_native.Start(_stream), "AAudioStream_requestStart");
                _running = true;
            });
        }
    }

    /// <summary>
    ///     <para>请求暂停并有界等待进入稳定暂停态，保留未播数据。</para>
    ///     <para>Requests pause and waits with a bound for a stable paused state, retaining unplayed data.</para>
    /// </summary>
    public void Pause(long generation)
    {
        lock (_gate)
        {
            if (_thread == null || generation != _generation) throw new InvalidOperationException("Inactive generation.");
            if (_failure is AAudioException { Result: < 0 } error && AAudioErrors.IsRecoverable(error.Result))
            {
                // 设备失效时不等待停流确认，避免阻塞隔离与关闭。
                _closing = true;
                return;
            }
            Require(generation);
            Invoke(PauseStream);
        }
    }

    /// <summary>
    ///     <para>按 requestPause → 等待 PAUSED → requestFlush → 确认 FLUSHED 顺序清空，并重建帧与欠载基线。</para>
    ///     <para>Flushes via requestPause → wait PAUSED → requestFlush → confirm FLUSHED, then resets frame and underrun baselines.</para>
    /// </summary>
    public void Discard(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            Invoke(() =>
            {
                PauseStream();
                if (_native.State(_stream) == AAudioErrors.StatePaused)
                {
                    AAudioInterop.Check(_native.Flush(_stream), "AAudioStream_requestFlush");
                    WaitUntilState(AAudioErrors.StateFlushed, "AAudioStream_requestFlush");
                }
                _framesReadBase = _native.FramesRead(_stream);
                if (_framesReadBase < 0) throw new IOException("Invalid AAudio frame baseline.");
                _previousPosition = default;
                _underrunBase = _ring!.UnderrunFrames;
                _ring.Discard();
                _accepted = _tail = 0;
                Volatile.Write(ref _consumed, 0);
                Volatile.Write(ref _submitted, 0);
                _pendingOffset = _pendingFrames = _pendingContent = 0;
                _drain?.TrySetCanceled();
                _drain = null;
            });
        }
    }

    /// <summary>
    ///     <para>等待自然播完，取消等待不清空数据。</para>
    ///     <para>Waits for natural completion without discarding data on cancellation.</para>
    /// </summary>
    public Task DrainAsync(long generation, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Require(generation);
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (_drain == null || _drain.Task.IsCompleted)
            {
                var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Invoke(() =>
                {
                    _drain = drain;
                    CheckTail();
                });
            }
            return _drain!.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    ///     <para>在所有者线程先查原生位置再采单调时间，生成可信度分明的快照。</para>
    ///     <para>Queries native position before monotonic time on the owner thread, producing a reliability-tagged snapshot.</para>
    /// </summary>
    public AudioPositionSnapshot GetPositionSnapshot(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            AudioPositionSnapshot sampled = default;
            Invoke(() => sampled = SamplePosition(generation));
            _snapshot = sampled;
            return sampled;
        }
    }

    /// <summary>
    ///     <para>幂等关闭指定代次，2 秒内有界等待线程退出并释放固定缓冲。</para>
    ///     <para>Idempotently closes a generation with a two-second join bound.</para>
    /// </summary>
    public ValueTask CloseAsync(long generation) => new(Task.Run(() =>
    {
        lock (_gate)
        {
            if (_thread == null || _generation != generation) return;
            _closing = true;
            // 超时保留线程及其原生资源，退出后仍可再次关闭。
            if (!_thread.Join(_timeoutMs))
            {
                var error = new TimeoutException("AAudio worker still active.");
                _drain?.TrySetException(error);
                throw error;
            }
            _thread = null; _ring = null; _gain = null;
            _scratch = null; _command = null;
            if (_failure != null) throw new InvalidOperationException("Output terminated with an error.", _failure);
        }
    }));

    /// <summary>
    ///     <para>空流无需暂停，活动流必须确认暂停完成。</para>
    ///     <para>Skips idle streams and confirms pause completion for active streams.</para>
    /// </summary>
    private void PauseStream()
    {
        int state = _native.State(_stream);
        if (state == AAudioErrors.StateDisconnected)
            throw new AAudioException(AAudioErrors.Disconnected, "AAudioStream_getState");
        if (_running || state is not (AAudioErrors.StateOpen or AAudioErrors.StatePaused or
                                      AAudioErrors.StateFlushed or AAudioErrors.StateStopped))
        {
            Interlocked.Increment(ref _pauseCount);
            AAudioInterop.Check(_native.Pause(_stream), "AAudioStream_requestPause");
            WaitUntilState(AAudioErrors.StatePaused, "AAudioStream_requestPause");
        }
        _running = false;
    }

    /// <summary>
    ///     <para>按总期限等待指定状态，单次超时后重新查询。</para>
    ///     <para>Waits for the exact state under one deadline, rechecking after each slice timeout.</para>
    /// </summary>
    private void WaitUntilState(int target, string operation)
    {
        long deadline = Environment.TickCount64 + Math.Min(_timeoutMs, 500);
        int state = _native.State(_stream);
        while (state != target)
        {
            if (state == AAudioErrors.StateDisconnected)
                throw new AAudioException(AAudioErrors.Disconnected, operation);
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new TimeoutException($"{operation} state transition timed out.");
            int result = _native.WaitForStateChange(_stream, state, out int next,
                                                    Math.Min(StateWaitNanos, remaining * 1_000_000));
            if (result != AAudioErrors.Timeout) AAudioInterop.Check(result, operation);
            state = result == AAudioErrors.Timeout ? _native.State(_stream) : next;
        }
    }

    /// <summary>
    ///     <para>所有者线程完成打开、命令循环和停流后的原生资源回收。</para>
    ///     <para>Owner thread performs opening, command loop and native cleanup.</para>
    /// </summary>
    private void Run(AudioFormat requested, TaskCompletionSource<AudioFormat> ready)
    {
        nint stream = 0;
        GCHandle pinned = default;
        try
        {
            stream = _native.OpenStream(requested);
            _stream = stream;
            int capacity = _native.Capacity(stream);
            _reportedCapacity = capacity > 0 ? capacity : 0;
            int resolvedCapacity = capacity > 0 ? capacity : Math.Max(1, requested.SampleRate / 20);
            int burst = Math.Max(0, _native.FramesPerBurst(stream));
            Volatile.Write(ref _capacity, resolvedCapacity);
            Volatile.Write(ref _burstFrames, burst);
            // 泵送分块优先取 burst 并限制在 <= 10 ms 且 <= 流容量的 1/4，避免在 40 ms 级小缓冲流上过早触发欠载。
            int maxChunk = Math.Max(1, Math.Min(resolvedCapacity, Math.Max(64, Math.Min(resolvedCapacity / 4, requested.SampleRate / 100))));
            int preferred = burst > 0 ? burst : maxChunk;
            Volatile.Write(ref _pumpChunkFrames, Math.Clamp(preferred, Math.Min(64, maxChunk), maxChunk));
            byte[] scratch = new byte[checked(_capacity * requested.BytesPerFrame)];
            pinned = GCHandle.Alloc(scratch, GCHandleType.Pinned);
            _pinned = pinned;
            _scratch = scratch;
            _gain = new AudioGain(requested, initialVolume: _muted ? 0 : 1);
            _ring = new PcmRingBuffer(requested, Math.Max(1, requested.SampleRate / 5));
            _monotonicBaseNanos = _native.MonotonicNanos() - _clock.Now * 100;
            if (_closing) { ready.TrySetCanceled(); return; }
            ready.SetResult(requested);
            while (!_closing)
            {
                if (_command is { } action)
                {
                    action();
                    _command = null;
                    if (_closing) break;
                }
                if (_running) Pump();
                else Thread.Sleep(1);
            }
        }
        catch (Exception error)
        {
            _failure = error;
            ready.TrySetException(error);
            _drain?.TrySetException(error);
        }
        finally
        {
            try { if (_running && stream != 0) AAudioInterop.Check(_native.Stop(stream), "AAudioStream_requestStop"); }
            catch (Exception error) { _failure ??= error; }
            _drain?.TrySetCanceled();
            try { AAudioInterop.Check(_native.Close(stream), "AAudioStream_close"); }
            catch (Exception error) { _failure ??= error; }
            if (pinned.IsAllocated) pinned.Free();
            _stream = 0; _pinned = default; _scratch = null;
        }
    }

    /// <summary>
    ///     <para>结合 CLOCK_MONOTONIC 时间戳与帧计数生成可信度分明的相对快照。</para>
    ///     <para>Combines CLOCK_MONOTONIC timestamp and frame count into a relative, reliability-tagged snapshot.</para>
    /// </summary>
    private AudioPositionSnapshot SamplePosition(long generation)
    {
        // 必须先完成原生查询，再读取单调时间，避免把查询耗时算进设备时间戳年龄。
        long sampleStart = Stopwatch.GetTimestamp();
        long framesRead = _native.FramesRead(_stream);
        bool hasTimestamp = _native.TryGetTimestamp(_stream, out long timestampFrames, out long timestampNanos);
        long sampleElapsed = Stopwatch.GetTimestamp() - sampleStart;
        Volatile.Write(ref _nativeSampleCount, _nativeSampleCount + 1);
        Volatile.Write(ref _nativeSampleTotalTicks, _nativeSampleTotalTicks + sampleElapsed);
        if (sampleElapsed > _nativeSampleMaxTicks) Volatile.Write(ref _nativeSampleMaxTicks, sampleElapsed);
        long nowNanos = _native.MonotonicNanos();
        long nowTicks = Math.Max(0, (nowNanos - _monotonicBaseNanos) / 100);
        long relativeFrames = framesRead >= 0 ? Math.Max(0, framesRead - _framesReadBase) : -1;
        long relativeTimestamp = hasTimestamp && timestampFrames >= 0
            ? Math.Max(0, timestampFrames - _framesReadBase) : -1;
        long relativeUnderruns = Math.Max(0, _ring!.UnderrunFrames - _underrunBase - (_pendingFrames - _pendingContent));
        var sample = AAudioPositionMath.Sample(generation, relativeTimestamp,
                                         hasTimestamp ? timestampNanos : 0, relativeFrames,
                                         nowNanos, nowTicks, _ring.Format.SampleRate, relativeUnderruns,
                                         _reportedCapacity);
        if (!sample.IsValid) return sample;
        _previousPosition = AAudioPositionMath.Transition(_previousPosition, sample);
        return _previousPosition;
    }

    /// <summary>
    ///     <para>只在有效尾帧到达播放头后完成自然排空，排除欠载补零。</para>
    ///     <para>Completes natural drain only after the content tail reaches the playback head.</para>
    /// </summary>
    private void CheckTail()
    {
        if (_drain is not { Task.IsCompleted: false } || _consumed != _accepted) return;
        AudioPositionSnapshot sample = SamplePosition(_generation);
        if (_tail != 0 && (!sample.IsValid || sample.Position < _tail)) return;
        if (_running)
        {
            AAudioInterop.Check(_native.Stop(_stream), "AAudioStream_requestStop");
            WaitUntilState(AAudioErrors.StateStopped, "AAudioStream_requestStop");
        }
        _running = false;
        _drain.TrySetResult();
    }

    /// <summary>
    ///     <para>按容量填充固定缓冲，短写或零写时仅推进实际写出帧并保留未写后缀。</para>
    ///     <para>Fills pinned storage and advances only by frames actually written, preserving any unwritten suffix.</para>
    /// </summary>
    private void Pump()
    {
        PcmRingBuffer ring = _ring!;
        byte[] scratch = _scratch!;
        int stride = ring.Format.BytesPerFrame;
        if (_drain is { Task.IsCompleted: false })
        {
            // 排空只提交内容，未提交的欠载补零无需等待设备接收。
            _underrunBase += _pendingFrames - _pendingContent;
            _pendingFrames = _pendingContent;
            if (_accepted == _consumed)
            {
                CheckTail();
                if (_running) Thread.Sleep(1);
                return;
            }
        }
        if (_pendingFrames == 0)
        {
            bool draining = _drain is { Task.IsCompleted: false };
            int maxFrames = _pumpChunkFrames;
            if (draining)
            {
                maxFrames = (int)Math.Min(maxFrames, _accepted - _consumed);
                if (maxFrames <= 0) return;
            }
            var chunk = scratch.AsSpan(0, maxFrames * stride);
            // 有可用内容时按实际可用量直接提交，绝不为凑满流容量或整块而补零递增欠载计数。
            int available = ring.ReadAvailable(chunk);
            if (available > 0)
            {
                var filled = chunk[..(available * stride)];
                _gain!.Apply(filled);
                _pendingFrames = available;
                _pendingContent = available;
                _pendingOffset = 0;
            }
            else if (!draining)
            {
                // 仅在环缓冲暂时为空的冷分支查询原生播放头：只要 AAudio 内部缓冲仍有未播完的有效音频，等待解码补充而非补零制造假欠载。
                long framesRead = _native.FramesRead(_stream);
                long bufferedInDevice = framesRead >= 0
                    ? Math.Max(0, _submitted - Math.Max(0, framesRead - _framesReadBase))
                    : 0;
                if (bufferedInDevice > _maxBufferedInDevice)
                    Volatile.Write(ref _maxBufferedInDevice, bufferedInDevice);
                if (bufferedInDevice > 0)
                {
                    if (_command == null) Thread.Sleep(1);
                    return;
                }

                var result = ring.Read(chunk);
                _gain!.Apply(chunk);
                _pendingFrames = maxFrames;
                _pendingContent = result.ContentFrames;
                _pendingOffset = 0;
            }
            else return;
        }

        long writeStart = Stopwatch.GetTimestamp();
        int written = _native.Write(_stream, _pinned.AddrOfPinnedObject() + _pendingOffset,
                                    _pendingFrames, WriteTimeoutNanos);
        long writeElapsed = Stopwatch.GetTimestamp() - writeStart;
        Volatile.Write(ref _writeCount, _writeCount + 1);
        Volatile.Write(ref _writeTotalTicks, _writeTotalTicks + writeElapsed);
        if (writeElapsed > _writeMaxTicks) Volatile.Write(ref _writeMaxTicks, writeElapsed);
        // 零写或背压不消费待写块，保留未写后缀等待下一轮；若有挂起控制命令则立即返回处理，不额外休眠。
        if (written == AAudioErrors.WouldBlock || written == AAudioErrors.Timeout || written == 0)
        {
            if (_command == null) Thread.Sleep(1);
            return;
        }
        AAudioInterop.Check(written, "AAudioStream_write");
        if (written > _pendingFrames) throw new InvalidDataException("AAudio write exceeded requested frames.");
        int content = Math.Min(written, _pendingContent);
        if (content > 0) _tail = _submitted + content;
        Volatile.Write(ref _consumed, _consumed + content);
        _pendingContent -= content;
        Volatile.Write(ref _submitted, _submitted + written);
        _pendingOffset += written * stride;
        _pendingFrames -= written;
    }
}
