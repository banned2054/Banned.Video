using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Playback.Utils;

namespace Banned.Video.Sandbox.Services.M9.Windows;

/// <summary>
///     <para>WASAPI 共享输出的只读诊断快照，关闭后仍保留末次累计与位置读数。</para>
///     <para>Read-only diagnostic snapshot of a WASAPI shared output, retaining final counters and position readings after close.</para>
/// </summary>
internal readonly record struct WasapiOutputDiagnostics(
    int OpenCount,
    int CloseCount,
    long Generation,
    AudioFormat? NegotiatedFormat,
    long AcceptedFrames,
    long ConsumedFrames,
    long NativeSubmittedFrames,
    long UnderrunFrames,
    bool Started,
    AudioPositionSnapshot LastSnapshot,
    WasapiFailureKind FailureKind,
    string? LastError);

/// <summary><para>控制端串行提交命令，专用线程独占 COM 与环形缓冲读端。</para>
/// <para>Serializes control commands while a dedicated thread owns COM and the ring reader.</para></summary>
internal sealed class WasapiAudioOutput : IAudioOutput
{
    private const int TimeoutMs = 2000;
    private sealed class FormatBox(AudioFormat value) { public readonly AudioFormat Value = value; }
    private readonly Lock _gate = new();
    private readonly Func<ISharedEndpoint> _create;
    private readonly bool _muted;
    private readonly Action _sample;
    private AudioPositionSnapshot _snapshot;
    private AudioPositionSnapshot _lastSnapshot;
    private long _generation;
    private Thread? _thread;
    private ISharedEndpoint _endpoint = null!;
    private volatile PcmRingBuffer _ring = null!;
    private AudioGain _gain = null!;
    private byte[] _scratch = null!;
    private volatile Action? _command;
    private volatile Exception? _failure;
    private volatile bool _closing;
    private TaskCompletionSource? _drain;
    private bool _running;
    private volatile bool _hasStarted;
    private int _openCount, _closeCount;
    private volatile FormatBox? _negotiatedFormat;
    private int _statsSeq;
    private long _accepted, _consumed, _submitted, _tail, _underruns;
    private long _lastConsumed, _lastSubmitted, _lastUnderruns;
    private int _capacity;

    /// <summary><para>仅由专用参数显式触发，预静音提交约百毫秒测试帧并核对设备位置。</para>
    /// <para>Explicit opt-in only, submitting about 100 ms of pre-muted frames and checking device position.</para></summary>
    internal static async Task<int> ProbeAsync()
    {
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), initiallyMuted: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32), timeout.Token);
            byte[] data = new byte[format.BytesPerFrame * (format.SampleRate / 10)];
            Array.Fill(data, (byte)1);
            using var block = new AudioBlock(1, default, format, data);
            if (output.TryWrite(block).AcceptedFrames != block.FrameCount) return 1;
            output.Start(1);
            await output.DrainAsync(1, timeout.Token);
            return output.GetPositionSnapshot(1) is { IsValid: true, Position: > 0 } ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            await output.CloseAsync(1);
        }
    }

    /// <summary><para>仅显式打开时创建端点，测试可注入托管替身。</para>
    /// <para>Creates an endpoint only on explicit open and accepts a managed test substitute.</para></summary>
    public WasapiAudioOutput(IPlaybackClock clock, bool initiallyMuted = false, Func<ISharedEndpoint>? create = null)
    {
        _create = create ?? (() => new WasapiInterop(clock));
        _muted = initiallyMuted;
        _sample = () => _snapshot = _endpoint.Position(_generation, _ring.UnderrunFrames);
    }

    /// <summary><para>按设备实际格式建立新代次，打开失败时等待资源回收。</para>
    /// <para>Opens a new generation at the device format and awaits cleanup on failure.</para></summary>
    public ValueTask<AudioFormat> OpenAsync(
        long generation, AudioFormat requested, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!requested.IsInterleaved) throw new ArgumentException("Expected interleaved PCM.", nameof(requested));
        lock (_gate)
        {
            if (_thread != null || generation <= _generation) throw new InvalidOperationException();
            _endpoint = _create();
            _generation = generation;
            _failure = null;
            _closing = _running = false;
            _command = null;
            _drain = null;
            Volatile.Write(ref _statsSeq, 0);
            Volatile.Write(ref _accepted, 0);
            Volatile.Write(ref _consumed, 0);
            Volatile.Write(ref _submitted, 0);
            Volatile.Write(ref _underruns, 0);
            _lastConsumed = _lastSubmitted = _lastUnderruns = 0;
            _tail = 0;
            _hasStarted = false;
            _negotiatedFormat = null;
            _snapshot = default;
            _lastSnapshot = default;
            var ready = new TaskCompletionSource<AudioFormat>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "WASAPI Shared" };
            thread.Start();
            _thread = thread;
            return AwaitOpen(ready.Task, generation, cancellationToken);
        }
    }

    /// <summary><para>当前代次的设备失效分类，健康时为 None。</para>
    /// <para>Classified device failure of the current generation, or None when healthy.</para></summary>
    internal WasapiFailureKind FailureKind => WasapiErrors.Classify(_failure);

    /// <summary>
    ///     <para>读取当前或最近一次关闭前的只读诊断快照，不触发原生调用，且绝不阻塞实时音频线程。</para>
    ///     <para>Reads the current or last pre-close read-only diagnostic snapshot without invoking native calls or locking the real-time audio thread.</para>
    /// </summary>
    internal WasapiOutputDiagnostics GetDiagnostics()
    {
        lock (_gate)
        {
            ReadWorkerCounters(out long consumed, out long submitted, out long underruns);
            return new WasapiOutputDiagnostics(
                Volatile.Read(ref _openCount),
                _closeCount,
                _generation,
                _negotiatedFormat?.Value,
                Volatile.Read(ref _accepted),
                consumed,
                submitted,
                underruns,
                _hasStarted,
                _lastSnapshot,
                WasapiErrors.Classify(_failure),
                _failure?.Message);
        }
    }

    /// <summary>
    ///     <para>由实时音频线程以无锁 seqlock 序列号发布消费、提交与欠载计数，零锁零分配。</para>
    ///     <para>Publishes consumed, submitted and underrun counters from the real-time audio thread via a lock-free seqlock without allocations.</para>
    /// </summary>
    private void PublishWorkerCounters(long consumed, long submitted, long underruns)
    {
        int seq = Volatile.Read(ref _statsSeq);
        Volatile.Write(ref _statsSeq, seq + 1);
        Interlocked.MemoryBarrier();
        Volatile.Write(ref _consumed, consumed);
        Volatile.Write(ref _submitted, submitted);
        Volatile.Write(ref _underruns, underruns);
        Volatile.Write(ref _statsSeq, seq + 2);
    }

    /// <summary>
    ///     <para>在控制端按 seqlock 有界重试读取一致的实时计数；16 次重试均遇写入时回退至上一次已验证的一致快照。</para>
    ///     <para>Reads a consistent counter tuple on the control side using bounded seqlock retries, falling back to the last verified tuple if all 16 attempts observe concurrent writes.</para>
    /// </summary>
    private void ReadWorkerCounters(out long consumed, out long submitted, out long underruns)
    {
        if (_thread == null)
        {
            consumed = _lastConsumed = Volatile.Read(ref _consumed);
            submitted = _lastSubmitted = Volatile.Read(ref _submitted);
            underruns = _lastUnderruns = Volatile.Read(ref _underruns);
            return;
        }
        for (int attempt = 0; attempt < 16; attempt++)
        {
            int seq1 = Volatile.Read(ref _statsSeq);
            if ((seq1 & 1) != 0) continue;
            long c = Volatile.Read(ref _consumed);
            long s = Volatile.Read(ref _submitted);
            long u = Volatile.Read(ref _underruns);
            Interlocked.MemoryBarrier();
            if (seq1 == Volatile.Read(ref _statsSeq))
            {
                consumed = _lastConsumed = c;
                submitted = _lastSubmitted = s;
                underruns = _lastUnderruns = u;
                return;
            }
        }
        consumed = _lastConsumed;
        submitted = _lastSubmitted;
        underruns = _lastUnderruns;
    }

    /// <summary><para>取消打开时也须等待所有者线程退出。</para>
    /// <para>Waits for owner exit even on open cancellation.</para></summary>
    private async ValueTask<AudioFormat> AwaitOpen(Task<AudioFormat> ready, long generation, CancellationToken token)
    {
        try
        {
            return await ready.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            try { await CloseAsync(generation).ConfigureAwait(false); }
            catch (InvalidOperationException) when (ready.IsFaulted) { }
            throw;
        }
    }

    /// <summary><para>拒绝未打开、已故障或旧代请求。</para>
    /// <para>Rejects unopened, faulted or stale requests.</para></summary>
    private void Require(long generation)
    {
        if (_thread == null || generation != _generation) throw new InvalidOperationException("Inactive generation.");
        if (_failure != null) throw new InvalidOperationException("Output failed.", _failure);
        if (_closing) throw new InvalidOperationException("Closing.");
        if (_ring == null) throw new InvalidOperationException("Opening.");
    }

    /// <summary><para>控制端持锁等待命令确认，音频线程不取控制锁。</para>
    /// <para>Waits under the control lock for acknowledgement without locking the audio thread.</para></summary>
    private void Invoke(Action action)
    {
        _command = action;
        _endpoint.Wake();
        long start = Environment.TickCount64;
        SpinWait wait = default;
        while (_command != null && _failure == null)
        {
            if (Environment.TickCount64 - start >= TimeoutMs)
            {
                _closing = true;
                var error = new TimeoutException("WASAPI command timed out.");
                _failure = error;
                _drain?.TrySetException(error);
                throw error;
            }
            wait.SpinOnce();
        }
        Require(_generation);
    }

    /// <summary><para>同步写入可用空间，排空期间返回零。</para>
    /// <para>Writes available space synchronously and returns zero while draining.</para></summary>
    public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
    {
        lock (_gate)
        {
            Require(block.Generation);
            if (block.Format != _ring.Format) throw new ArgumentException("Format mismatch.", nameof(block));
            var frames = block.GetFrames(frameOffset);
            if (_drain is { Task.IsCompleted: false }) return default;
            int written = _ring.Write(frames);
            Volatile.Write(ref _accepted, _accepted + written);
            return new AudioWriteResult(written);
        }
    }

    /// <summary><para>设置当前代次的运行期增益。</para>
    /// <para>Sets runtime gain for the current generation.</para></summary>
    internal void SetGain(long generation, float volume, bool muted)
    {
        lock (_gate)
        {
            Require(generation);
            _gain.Volume = volume;
            _gain.IsMuted = muted;
        }
    }

    /// <summary><para>预填后启动或续播。</para>
    /// <para>Primes before starting or resuming.</para></summary>
    public void Start(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            Invoke(() =>
            {
                if (_running) return;
                Pump();
                _endpoint.Start();
                _running = true;
                _hasStarted = true;
            });
        }
    }

    /// <summary><para>暂停并保留设备与软件队列；设备已故障时只唤醒所有者线程退出。</para>
    /// <para>Pauses while preserving queues; on a failed device only wakes the owner thread to exit.</para></summary>
    public void Pause(long generation)
    {
        lock (_gate)
        {
            if (_thread == null || generation != _generation) throw new InvalidOperationException("Inactive generation.");
            if (_failure != null && WasapiErrors.IsRecoverable(_failure))
            {
                // 设备失效时不再等待停流确认，避免阻塞后续隔离与关闭。
                _closing = true;
                if (_ring != null) _endpoint.Wake();
                return;
            }
            Require(generation);
            Invoke(Stop);
        }
    }

    /// <summary><para>仅在所有者线程停流。</para>
    /// <para>Stops streaming on the owner thread only.</para></summary>
    private void Stop()
    {
        if (_running) _endpoint.Stop();
        _running = false;
    }

    /// <summary><para>停流并清空两级队列，撤销自然排空。</para>
    /// <para>Stops and clears both queues, cancelling natural drain.</para></summary>
    public void Discard(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            Invoke(() =>
            {
                Stop();
                _endpoint.Reset();
                _ring.Discard();
                Volatile.Write(ref _accepted, 0);
                _tail = 0;
                PublishWorkerCounters(0, 0, _ring.UnderrunFrames);
                _drain?.TrySetCanceled();
                _drain = null;
            });
        }
    }

    /// <summary><para>等待有效尾帧到达播放头，取消单个等待不清空队列。</para>
    /// <para>Waits for the playback head to reach the last content frame without flushing on waiter cancellation.</para></summary>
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

    /// <summary><para>从所有者线程读取同流时钟。</para>
    /// <para>Reads the same stream clock on its owner thread.</para></summary>
    public AudioPositionSnapshot GetPositionSnapshot(long generation)
    {
        lock (_gate)
        {
            Require(generation);
            Invoke(_sample);
            _lastSnapshot = _snapshot;
            return _lastSnapshot;
        }
    }

    /// <summary><para>只关闭匹配代次，等待所有者退出后释放事件和托管引用。</para>
    /// <para>Closes only a matching generation and releases event and managed references after owner exit.</para></summary>
    public ValueTask CloseAsync(long generation) => new(Task.Run(() =>
    {
        lock (_gate)
        {
            if (_thread == null || _generation != generation) return;
            _closing = true;
            if (_ring != null) _endpoint.Wake();
            // 超时保留线程及其资源，退出后可再次关闭。
            if (!_thread.Join(TimeoutMs))
            {
                var error = new TimeoutException("WASAPI worker still active.");
                _failure ??= error;
                _drain?.TrySetException(error);
                throw error;
            }
            _endpoint.CloseEvent();
            if (_ring != null) Volatile.Write(ref _underruns, _ring.UnderrunFrames);
            _closeCount++;
            _thread = null;
            _ring = null!;
            _gain = null!;
            _scratch = null!;
            _endpoint = null!;
            _command = null;
            if (_failure != null) throw new InvalidOperationException("Output terminated with an error.", _failure);
        }
    }));

    /// <summary><para>在专用线程完成打开、事件循环和停流后的 COM 释放。</para>
    /// <para>Opens, runs the event loop and releases COM after stopping on the dedicated thread.</para></summary>
    private void Run(TaskCompletionSource<AudioFormat> ready)
    {
        try
        {
            var (format, frames) = _endpoint.Open();
            _capacity = frames;
            _scratch = new byte[checked(frames * format.BytesPerFrame)];
            _gain = new AudioGain(format, initiallyMuted: _muted);
            _ring = new PcmRingBuffer(format, Math.Max(1, format.SampleRate / 5));
            _negotiatedFormat = new FormatBox(format);
            Interlocked.Increment(ref _openCount);
            if (_closing) ready.TrySetCanceled();
            else ready.SetResult(format);
            while (!_closing)
            {
                _endpoint.Wait();
                if (_closing) break;
                if (_command is { } action)
                {
                    action();
                    _command = null;
                }
                if (_running && !_closing) Pump();
            }
        }
        catch (Exception error)
        {
            // 保留原始 HRESULT，供路由控制器区分设备失效与格式/占用失败。
            _failure = error;
            ready.TrySetException(error);
            _drain?.TrySetException(error);
        }
        finally
        {
            try
            {
                Stop();
            }
            catch (Exception error)
            {
                _failure ??= error;
            }
            _drain?.TrySetCanceled();
            try
            {
                _endpoint.Release();
            }
            catch (Exception error)
            {
                _failure ??= error;
            }
        }
    }

    /// <summary><para>只按实际内容尾端判断完成，排除后续欠载补零。</para>
    /// <para>Checks only the content tail for completion, excluding subsequent underrun silence.</para></summary>
    private void CheckTail()
    {
        if (_drain is not { Task.IsCompleted: false } || _consumed != _accepted) return;
        var sample = _endpoint.Position(_generation, _ring.UnderrunFrames);
        if (_tail != 0 &&
            (!sample.IsValid ||
             AudioPositionMath.Scale(sample.Position, sample.Frequency, _ring.Format.SampleRate) < _tail)) return;
        Stop();
        _drain.TrySetResult();
    }

    /// <summary><para>根据设备空位填充预分配缓冲，记录最后有效帧的设备坐标。</para>
    /// <para>Fills preallocated storage up to available space and tracks the device coordinate of the last content frame.</para></summary>
    private void Pump()
    {
        if (_drain is { Task.IsCompleted: false } && _accepted == _consumed)
        {
            CheckTail();
            return;
        }
        int frames = _capacity - _endpoint.Padding();
        if (frames <= 0) return;
        if (_drain is { Task.IsCompleted: false }) frames = (int)Math.Min(frames, _accepted - _consumed);
        if (frames == 0) return;
        var bytes = _scratch.AsSpan(0, frames * _ring.Format.BytesPerFrame);
        var result = _ring.Read(bytes);
        _gain.Apply(bytes);
        _endpoint.Submit(_scratch, frames);
        long nextConsumed = _consumed + result.ContentFrames;
        if (result.ContentFrames > 0) _tail = _submitted + result.ContentFrames;
        long nextSubmitted = _submitted + frames;
        PublishWorkerCounters(nextConsumed, nextSubmitted, _ring.UnderrunFrames);
    }
}
