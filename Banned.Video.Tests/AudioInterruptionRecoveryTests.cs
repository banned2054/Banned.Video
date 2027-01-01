using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using System.Runtime.InteropServices;
using static Banned.Video.Tests.AudioInterruptionTests;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;
using Session = Banned.Video.Playback.Services.AudioPlaybackCoordinator<Banned.Video.Tests.PlaybackTestFrame>;

namespace Banned.Video.Tests;

/// <summary>
///     <para>纯离线验证 Windows 路由恢复、并发通知与关闭超时重试。</para>
///     <para>Offline verification of Windows route recovery, concurrent notifications and close-timeout retries.</para>
/// </summary>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class AudioInterruptionRecoveryTests
{
    private static readonly AudioFormat Format = new(48000, 2, AudioSampleFormat.Float32);

    /// <summary>
    ///     <para>模拟旧线程仍持有资源的关闭超时输出，不打开设备。</para>
    ///     <para>Output simulating a close timeout where the old worker still owns resources, without opening a device.</para>
    /// </summary>
    private sealed class CloseTimeoutOutput : IAudioOutput
    {
        private long _generation = 1;
        private int _closeCalls;
        private bool _released;

        /// <summary>
        ///     <para>已打开的代次序列。</para>
        ///     <para>Sequence of opened generations.</para>
        /// </summary>
        public IReadOnlyList<long> OpenedGenerations => _opened;
        private readonly List<long> _opened = [1];

        /// <summary>
        ///     <para>关闭调用次数。</para>
        ///     <para>Number of close calls.</para>
        /// </summary>
        public int CloseCalls => Volatile.Read(ref _closeCalls);

        /// <summary>
        ///     <para>释放旧线程占用的资源，使后续关闭能够成功。</para>
        ///     <para>Releases resources held by the old thread so subsequent closes can succeed.</para>
        /// </summary>
        public void Release() => _released = true;

        /// <summary>
        ///     <para>仅在旧资源已释放时允许打开更高代次。</para>
        ///     <para>Opens a higher generation only after the old resources are released.</para>
        /// </summary>
        public ValueTask<AudioFormat> OpenAsync(
            long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation <= _generation || !_released) throw new InvalidOperationException("Old device still active.");
            _generation = generation;
            _opened.Add(generation);
            return ValueTask.FromResult(requested);
        }

        /// <summary>
        ///     <para>不接收任何帧。</para>
        ///     <para>Accepts no frames.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0) => new(0);

        /// <summary>
        ///     <para>空启动实现。</para>
        ///     <para>No-op start implementation.</para>
        /// </summary>
        public void Start(long generation) { }

        /// <summary>
        ///     <para>空暂停实现。</para>
        ///     <para>No-op pause implementation.</para>
        /// </summary>
        public void Pause(long generation) { }

        /// <summary>
        ///     <para>空丢弃实现。</para>
        ///     <para>No-op discard implementation.</para>
        /// </summary>
        public void Discard(long generation) { }

        /// <summary>
        ///     <para>立即完成排空。</para>
        ///     <para>Completes draining immediately.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        /// <summary>
        ///     <para>返回零位置快照。</para>
        ///     <para>Returns a zero-position snapshot.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation) =>
            new(generation, 0, Format.SampleRate, 0, true, AudioClockReliability.DeviceTimestamp,
                "Timeout output", TimeSpan.Zero, true, 0);

        /// <summary>
        ///     <para>旧资源未释放时对当前代次抛出关闭超时。</para>
        ///     <para>Throws a close timeout for the current generation while old resources remain held.</para>
        /// </summary>
        public ValueTask CloseAsync(long generation)
        {
            Interlocked.Increment(ref _closeCalls);
            if (generation == _generation && !_released)
                throw new TimeoutException("WASAPI worker still active.");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     <para>重开时返回不同协商格式的可注入输出替身。</para>
    ///     <para>Output substitute returning a different negotiated format on reopen.</para>
    /// </summary>
    private sealed class FormatSwitchOutput(AudioFormat negotiated) : IAudioOutput
    {
        private readonly List<long> _opened = [], _closed = [];
        private readonly Dictionary<long, List<byte>> _written = [];
        private TaskCompletionSource? _empty;
        private AudioFormat _format = new(48000, 2, AudioSampleFormat.Int16);
        private long _generation, _queued, _position, _ticks;
        private bool _open, _running;

        /// <summary>
        ///     <para>已打开的代次序列。</para>
        ///     <para>Sequence of opened generations.</para>
        /// </summary>
        public IReadOnlyList<long> OpenedGenerations => _opened;

        /// <summary>
        ///     <para>已关闭的代次序列。</para>
        ///     <para>Sequence of closed generations.</para>
        /// </summary>
        public IReadOnlyList<long> ClosedGenerations => _closed;

        /// <summary>
        ///     <para>读取指定代次实际接收的交错 PCM 字节，用于逐帧内容断言。</para>
        ///     <para>Reads interleaved PCM bytes accepted by one generation for frame-by-frame content assertions.</para>
        /// </summary>
        public ReadOnlySpan<byte> Written(long generation) =>
            _written.TryGetValue(generation, out var bytes) ? bytes.ToArray() : [];

        /// <summary>
        ///     <para>按代次打开并协商格式，首代沿用请求格式，其后使用注入格式。</para>
        ///     <para>Opens a generation and negotiates its format, keeping the requested format for the first generation and using the injected one afterwards.</para>
        /// </summary>
        public ValueTask<AudioFormat> OpenAsync(
            long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_open || generation <= _generation) throw new InvalidOperationException();
            _generation = generation;
            _format = generation == 1 ? requested : negotiated;
            _open = true;
            _queued = _position = 0;
            _opened.Add(generation);
            return ValueTask.FromResult(_format);
        }

        /// <summary>
        ///     <para>接收按当前格式计数的交错 PCM 帧并原样保留字节。</para>
        ///     <para>Accepts interleaved PCM frames in the current format and retains the exact bytes.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
        {
            ReadOnlySpan<byte> data = block.GetFrames(frameOffset);
            if (!_written.TryGetValue(_generation, out var sink)) _written[_generation] = sink = [];
            sink.AddRange(data);
            int frames = data.Length / _format.BytesPerFrame;
            _queued += frames;
            return new AudioWriteResult(frames);
        }

        /// <summary>
        ///     <para>启动匹配代次。</para>
        ///     <para>Starts the matching generation.</para>
        /// </summary>
        public void Start(long generation) => _running = generation == _generation;

        /// <summary>
        ///     <para>停止播放。</para>
        ///     <para>Stops playback.</para>
        /// </summary>
        public void Pause(long generation) => _running = false;

        /// <summary>
        ///     <para>停止播放并清空排队。</para>
        ///     <para>Stops playback and clears queued frames.</para>
        /// </summary>
        public void Discard(long generation) { _running = false; _queued = 0; }

        /// <summary>
        ///     <para>等待排队帧排空。</para>
        ///     <para>Waits for queued frames to drain.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default)
        {
            if (_queued == 0) return Task.CompletedTask;
            _empty ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _empty.Task.WaitAsync(cancellationToken);
        }

        /// <summary>
        ///     <para>报告当前代次位置与累计单调报告时间。</para>
        ///     <para>Reports the current generation position and cumulative monotonic reporting clock.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation) =>
            new(generation, _position, _format.SampleRate, _ticks, true, AudioClockReliability.DeviceTimestamp,
                "Format switch", TimeSpan.Zero, true, 0);

        /// <summary>
        ///     <para>关闭匹配代次并撤销排空等待。</para>
        ///     <para>Closes the matching generation and cancels pending drain waits.</para>
        /// </summary>
        public ValueTask CloseAsync(long generation)
        {
            if (_open && generation == _generation)
            {
                _open = false;
                _running = false;
                _queued = 0;
                _empty?.TrySetCanceled();
                _empty = null;
                _closed.Add(generation);
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>
        ///     <para>运行时推进播放头并消费排队帧。</para>
        ///     <para>Advances the playback head and consumes queued frames while running.</para>
        /// </summary>
        public void Advance(long generation, int frames)
        {
            int played = _running ? frames : 0;
            long consumed = Math.Min(_queued, played);
            _queued -= consumed;
            _position += played;
            _ticks = checked(_ticks + (long)((Int128)played * TimeSpan.TicksPerSecond / _format.SampleRate));
            if (played > 0 && _queued == 0) _empty?.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>将交错 Int16 立体声转换为同采样率同帧数的 Float32 立体声。</para>
    ///     <para>Converts interleaved Int16 stereo to same-rate, same-frame-count Float32 stereo.</para>
    /// </summary>
    private static byte[] Int16ToFloat32(AudioFormat from, AudioFormat to, ReadOnlyMemory<byte> pcm)
    {
        int frames = pcm.Length / from.BytesPerFrame;
        byte[] result = new byte[frames * to.BytesPerFrame];
        for (int i = 0; i < frames; i++)
        {
            short left = BitConverter.ToInt16(pcm.Span.Slice(i * 4, 2));
            short right = BitConverter.ToInt16(pcm.Span.Slice(i * 4 + 2, 2));
            BitConverter.GetBytes(left / 32768f).CopyTo(result, i * 8);
            BitConverter.GetBytes(right / 32768f).CopyTo(result, i * 8 + 4);
        }
        return result;
    }

    /// <summary>
    ///     <para>强制两个并发请求真实重叠，完整恢复链只关闭旧设备一次并复用成功结果。</para>
    ///     <para>Forces two concurrent requests to truly overlap; the recovery chain closes the old device once and shares the result.</para>
    /// </summary>
    [Test]
    public async Task ConcurrentNotificationsCloseOldGenerationOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RouteTestSession(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> first = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged,
                                                             0, failedGeneration: 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<AudioRouteEvent> second = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged,
                                                              0, failedGeneration: 1);
        Assert.That(second.IsCompleted, Is.False);
        release.TrySetResult();

        AudioRouteEvent[] events = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(events[0], Is.EqualTo(events[1]));
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2 }));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1 }));
        await output.CloseAsync(1);
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 1 }));
    }

    /// <summary>
    ///     <para>省略显式代次的并发通知合并到在途失效代次，不把临时代次当成新失效代次。</para>
    ///     <para>Concurrent notifications omitting the generation merge into the in-flight failed generation instead of treating the transient generation as newly failed.</para>
    /// </summary>
    [Test]
    public async Task ConcurrentNotificationsWithoutGenerationShareRecovery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RouteTestSession(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> first = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<AudioRouteEvent> second = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(second.IsCompleted, Is.False);
        release.TrySetResult();

        AudioRouteEvent[] events = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(events[0], Is.EqualTo(events[1]));
        Assert.That(events[0].OldGeneration, Is.EqualTo(1));
        Assert.That(events[0].NewGeneration, Is.EqualTo(2));
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(controller.Generation, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>同代并发失败通知复用同一个异常实例，不重复执行恢复。</para>
    ///     <para>Concurrent failure notifications for one generation reuse the exact same exception instance.</para>
    /// </summary>
    [Test]
    public async Task ConcurrentDuplicateFailureReusesException()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RouteTestSession(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            throw new COMException("WASAPI failure", unchecked((int)0x88890004));
        });
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> first = controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                             unchecked((int)0x88890004), failedGeneration: 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<AudioRouteEvent> second = controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                              unchecked((int)0x88890004), failedGeneration: 1);
        release.TrySetResult();

        Exception firstError = await CaptureFailureAsync(first);
        Exception secondError = await CaptureFailureAsync(second);
        Assert.That(firstError, Is.SameAs(secondError));
        Assert.That(firstError, Is.InstanceOf<AudioRouteInterruptionException>());
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2, 3, 4 }));
    }

    /// <summary>
    ///     <para>等待任务并返回实际抛出的异常实例。</para>
    ///     <para>Awaits a task and returns the exact exception instance it threw.</para>
    /// </summary>
    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Fail("Expected an exception.");
            return null!;
        }
        catch (Exception error) when (error is not AssertionException)
        {
            return error;
        }
    }

    /// <summary>
    ///     <para>旧线程关闭超时禁止重开新设备，保留可进行再次清理的代次。</para>
    ///     <para>A close timeout forbids reopening a new device and preserves the generation for another cleanup attempt.</para>
    /// </summary>
    [Test]
    public async Task CloseTimeoutPreventsReopenAndAllowsRetry()
    {
        var output = new CloseTimeoutOutput();
        var session = new RouteTestSession((generation, _) => output.OpenAsync(generation, Format).AsTask());
        await using var controller = new WasapiRouteController(output, session);

        var error = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                     unchecked((int)0x88890004)));
        Assert.That(error.Message, Does.Contain("Close timeout"));
        Assert.That(error.InnerException, Is.InstanceOf<TimeoutException>());
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(controller.Generation, Is.EqualTo(1));
        Assert.That(controller.IsBlocked, Is.True);
        Assert.That(session.RecoveredGenerations, Is.Empty);
        Assert.That(session.LostGenerations, Is.EqualTo(new long[] { 1 }));

        output.Release();
        var recovered = await controller.RetryAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                    unchecked((int)0x88890004));
        Assert.That(recovered.NewGeneration, Is.EqualTo(2));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(controller.IsBlocked, Is.False);
    }

    /// <summary>
    ///     <para>已完成的同代或过期重复通知复用原结果，显式重试才重新打开设备。</para>
    ///     <para>Completed duplicate same-generation or stale notifications reuse the original outcome; only an explicit retry reopens the device.</para>
    /// </summary>
    [Test]
    public async Task DuplicateNotificationsReuseCompletedOutcome()
    {
        int hr = unchecked((int)0x88890004);
        var output = new CloseTimeoutOutput();
        var session = new RouteTestSession((generation, _) => output.OpenAsync(generation, Format).AsTask());
        await using var controller = new WasapiRouteController(output, session);

        var first = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated, hr));
        var duplicate = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated, hr));
        Assert.That(duplicate, Is.SameAs(first));
        Assert.That(output.CloseCalls, Is.EqualTo(1));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1 }));

        output.Release();
        var recovered = await controller.RetryAsync(AudioRouteReason.SpecificDeviceInvalidated, hr);
        Assert.That(recovered.NewGeneration, Is.EqualTo(2));
        var stale = await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated, hr, failedGeneration: 1);
        Assert.That(stale, Is.EqualTo(recovered));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));
    }

    /// <summary>
    ///     <para>取消令牌传入异步恢复，取消后回滚半递增代次并保留阻塞。</para>
    ///     <para>The cancellation token reaches async recovery; cancellation rolls back the half-incremented generation and keeps blocking.</para>
    /// </summary>
    [Test]
    public async Task RecoveryCancellationRestoresGenerationAndStops()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RouteTestSession(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        });
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> pending = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged,
                                                               0, cancellationToken: cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.That(session.LastToken.IsCancellationRequested, Is.True);
        Assert.That(controller.Generation, Is.EqualTo(2));
        Assert.That(controller.IsBlocked, Is.True);
    }

    /// <summary>
    ///     <para>释放屏障关闭后，在途恢复与新请求都不得重开设备，旧代仍被关闭。</para>
    ///     <para>Once the disposal barrier closes, neither the in-flight recovery nor new requests may reopen a device, while the old generation is still closed.</para>
    /// </summary>
    [Test]
    public async Task DisposeBarrierPreventsReopenDuringRecovery()
    {
        var enteringClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new RouteTestOutput(async _ =>
        {
            enteringClose.TrySetResult();
            await releaseClose.Task;
        });
        await output.OpenAsync(1, Format);
        var session = new RouteTestSession();
        var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> pending = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        await enteringClose.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task dispose = controller.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0));
        releaseClose.TrySetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(session.RecoveredGenerations, Is.Empty);
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 1 }));
        Assert.That(controller.Generation, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>RecordPosition 拒绝旧代次快照与同代单调时间或位置倒退。</para>
    ///     <para>RecordPosition rejects stale-generation snapshots and same-generation monotonic time or position rollback.</para>
    /// </summary>
    [Test]
    public async Task RecordPositionRejectsStaleAndRollback()
    {
        var session = new RouteTestSession();
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        var first = new AudioPositionSnapshot(1, 480, Format.SampleRate, 10 * MsTicks, true,
                                              AudioClockReliability.DeviceTimestamp, "Test", TimeSpan.Zero, true, 0);
        controller.RecordPosition(first);
        Assert.That(controller.LastTrustedPosition, Is.EqualTo(first));
        controller.RecordPosition(first with { DeviceGeneration = 0 });
        controller.RecordPosition(first with { SampledAtClockTicks = 9 * MsTicks, Position = 481 });
        controller.RecordPosition(first with { SampledAtClockTicks = 11 * MsTicks, Position = 479 });
        controller.RecordPosition(first with { IsValid = false });
        Assert.That(controller.LastTrustedPosition, Is.EqualTo(first));

        var newer = first with { SampledAtClockTicks = 11 * MsTicks, Position = 481 };
        controller.RecordPosition(newer);
        Assert.That(controller.LastTrustedPosition, Is.EqualTo(newer));
    }

    /// <summary>
    ///     <para>格式变化且注入转换器时转换重放窗口并更新映射。</para>
    ///     <para>A format change with an injected converter converts the replay window and updates the mapping.</para>
    /// </summary>
    [Test]
    public async Task FormatChangeWithConverterReplaysAndUpdatesMapping()
    {
        var negotiated = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        var output = new FormatSwitchOutput(negotiated);
        await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Int16));
        var time = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        await using var coordinator = new Session(output, 1, new AudioFormat(48000, 2, AudioSampleFormat.Int16),
                                                  source, new PlaybackSubmitterScript(), time, 0, new(),
                                                  Int16ToFloat32);
        WaitForProducer(coordinator.Video, 1);
        await using var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator));

        int frames = 90 * 48000 / 1000;
        using (var block = new AudioBlock(1, TimeSpan.Zero, new AudioFormat(48000, 2, AudioSampleFormat.Int16),
                                          new byte[frames * 4]))
            Assert.That(coordinator.TryWrite(block), Is.EqualTo(frames));
        coordinator.FinishAudio(1);
        coordinator.Tick();
        Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
        time.Advance(30 * MsTicks);
        output.Advance(1, 30 * 48000 / 1000);
        coordinator.Tick();
        controller.RecordPosition(output.GetPositionSnapshot(1));

        var routeEvent = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(routeEvent.NewGeneration, Is.EqualTo(2));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));
        coordinator.Tick();
        time.Advance(60 * MsTicks);
        output.Advance(2, 60 * 48000 / 1000);
        coordinator.Tick();
        Assert.That(coordinator.Video.State, Is.EqualTo(PlaybackState.Ended));
    }

    /// <summary>
    ///     <para>格式变化且无转换器时立即关闭刚打开的新设备并返回不可恢复诊断。</para>
    ///     <para>A format change without a converter immediately closes the new device and returns an unrecoverable diagnostic.</para>
    /// </summary>
    [Test]
    public async Task FormatChangeWithoutConverterClosesNewDevice()
    {
        var negotiated = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        var output = new FormatSwitchOutput(negotiated);
        await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Int16));
        var time = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        await using var coordinator = new Session(output, 1, new AudioFormat(48000, 2, AudioSampleFormat.Int16),
                                                  source, new PlaybackSubmitterScript(), time, 0, new());
        WaitForProducer(coordinator.Video, 1);
        await using var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator));

        int frames = 90 * 48000 / 1000;
        using (var block = new AudioBlock(1, TimeSpan.Zero, new AudioFormat(48000, 2, AudioSampleFormat.Int16),
                                          new byte[frames * 4]))
            Assert.That(coordinator.TryWrite(block), Is.EqualTo(frames));
        coordinator.FinishAudio(1);
        coordinator.Tick();
        Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
        time.Advance(30 * MsTicks);
        output.Advance(1, 30 * 48000 / 1000);
        coordinator.Tick();
        controller.RecordPosition(output.GetPositionSnapshot(1));

        var error = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0));
        Assert.That(error.Message, Does.Contain("Unrecoverable").And.Contain("cannot convert"));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(controller.IsBlocked, Is.True);
    }

    /// <summary>
    ///     <para>生成逐帧不同的非零 Int16 立体声 PCM 内容。</para>
    ///     <para>Creates distinct nonzero Int16 stereo PCM content per frame.</para>
    /// </summary>
    private static byte[] CreateInt16Pattern(int frames)
    {
        byte[] pcm = new byte[frames * 4];
        for (int frame = 0; frame < frames; frame++)
        {
            short left = (short)((frame * 37) % 32767 + 1);
            short right = (short)(-((frame * 53) % 32767 + 1));
            BitConverter.GetBytes(left).CopyTo(pcm, frame * 4);
            BitConverter.GetBytes(right).CopyTo(pcm, frame * 4 + 2);
        }
        return pcm;
    }

    /// <summary>
    ///     <para>格式转换后再次中断仍按新格式环形窗口逐帧重放非零转换内容。</para>
    ///     <para>A second interruption after format conversion still replays converted nonzero content frame by frame from the rebuilt circular window.</para>
    /// </summary>
    [Test]
    public async Task FormatConversionSurvivesSecondInterruptionWithExactPcm()
    {
        var int16 = new AudioFormat(48000, 2, AudioSampleFormat.Int16);
        var float32 = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        var output = new FormatSwitchOutput(float32);
        await output.OpenAsync(1, int16);
        var time = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        await using var coordinator = new Session(output, 1, int16, source,
                                                  new PlaybackSubmitterScript(), time, 0, new(), Int16ToFloat32);
        WaitForProducer(coordinator.Video, 1);
        await using var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator));

        int total = 120 * 48000 / 1000;
        int played1 = 30 * 48000 / 1000;
        int played2 = 20 * 48000 / 1000;
        int played3 = 70 * 48000 / 1000;
        byte[] input = CreateInt16Pattern(total);
        byte[] expected = Int16ToFloat32(int16, float32, input);
        using (var block = new AudioBlock(1, TimeSpan.Zero, int16, input))
            Assert.That(coordinator.TryWrite(block), Is.EqualTo(total));
        coordinator.FinishAudio(1);
        coordinator.Tick();
        Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
        time.Advance(30 * MsTicks);
        output.Advance(1, played1);
        coordinator.Tick();
        controller.RecordPosition(output.GetPositionSnapshot(1));

        var first = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(first.NewGeneration, Is.EqualTo(2));
        coordinator.Tick();
        Assert.That(output.Written(2).ToArray(), Is.EqualTo(expected.AsSpan(played1 * 8).ToArray()));

        time.Advance(20 * MsTicks);
        output.Advance(2, played2);
        coordinator.Tick();
        controller.RecordPosition(output.GetPositionSnapshot(2));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played1 + played2));

        var second = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(second.OldGeneration, Is.EqualTo(2));
        Assert.That(second.NewGeneration, Is.EqualTo(3));
        Assert.That(second.LastTrustedFrame, Is.EqualTo(played2));
        coordinator.Tick();
        byte[] replay3 = output.Written(3).ToArray();
        Assert.That(replay3, Is.EqualTo(expected.AsSpan((played1 + played2) * 8, played3 * 8).ToArray()));
        Assert.That(replay3, Has.Some.Not.EqualTo((byte)0));

        time.Advance(70 * MsTicks);
        output.Advance(3, played3);
        coordinator.Tick();
        Assert.That(coordinator.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(total));
        Assert.That(output.GetPositionSnapshot(3).UnderrunFrames, Is.Zero);
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2, 3 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 2 }));
    }

    ///     <para>真实协调器在关闭超时并释放旧资源后，复用已验证恢复点重试成功。</para>
    ///     <para>A real coordinator reuses the verified recovery point and succeeds on retry after close timeout and resource release.</para>
    /// </summary>
    [Test]
    public async Task CloseTimeoutWithRealCoordinatorRetriesSuccessfully()
    {
        int hr = unchecked((int)0x88890004);
        var output = new RealCloseTimeoutOutput();
        await output.OpenAsync(1, Format);
        var time = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        await using var coordinator = new Session(output, 1, Format, source,
                                                  new PlaybackSubmitterScript(), time, 0, new());
        WaitForProducer(coordinator.Video, 1);
        await using var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator));

        int total = 90 * Format.SampleRate / 1000;
        int played = 30 * Format.SampleRate / 1000;
        using (var block = new AudioBlock(1, TimeSpan.Zero, Format, new byte[total * Format.BytesPerFrame]))
            Assert.That(coordinator.TryWrite(block), Is.EqualTo(total));
        coordinator.FinishAudio(1);
        coordinator.Tick();
        Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
        time.Advance(30 * MsTicks);
        output.Advance(1, played);
        coordinator.Tick();
        controller.RecordPosition(output.GetPositionSnapshot(1));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played));

        var timeout = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated, hr));
        Assert.That(timeout!.Message, Does.Contain("Close timeout"));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played));
        Assert.That(controller.Generation, Is.EqualTo(1));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1 }));

        output.Release();
        var recovered = await controller.RetryAsync(AudioRouteReason.SpecificDeviceInvalidated, hr);
        Assert.That(recovered.OldGeneration, Is.EqualTo(1));
        Assert.That(recovered.NewGeneration, Is.EqualTo(2));
        Assert.That(recovered.Attempts, Is.EqualTo(1));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));

        coordinator.Tick();
        time.Advance(60 * MsTicks);
        output.Advance(2, 60 * Format.SampleRate / 1000);
        coordinator.Tick();
        Assert.That(coordinator.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(total));
        Assert.That(output.GetPositionSnapshot(2).UnderrunFrames, Is.Zero);
    }

    /// <summary>
    ///     <para>重开设备期间开始释放时关闭新设备并抛释放异常，禁止发布成功事件与解除阻塞。</para>
    ///     <para>Disposal during device reopen closes the new device and throws ObjectDisposedException without publishing success or unblocking.</para>
    /// </summary>
    [Test]
    public async Task DisposeBarrierDuringReopenClosesNewDevice()
    {
        var enteredRecover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        var session = new RouteTestSession(async (generation, token) =>
        {
            await output.OpenAsync(generation, Format, token);
            enteredRecover.TrySetResult();
            await releaseRecover.Task.WaitAsync(token);
        });
        var controller = new WasapiRouteController(output, session);

        Task<AudioRouteEvent> pending = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        await enteredRecover.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task dispose = controller.DisposeAsync().AsTask();
        releaseRecover.TrySetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(output.ClosedGenerations, Does.Contain(2));
        Assert.That(session.BlockTransitions, Does.Not.Contain(false));
        Assert.That(controller.LastEvent?.Detail, Does.Not.Contain("Recovered"));
    }

    /// <summary>
    ///     <para>排队取消的显式代次通知不得清空在途恢复的 _pendingOrigin 或残留 _outcomes，后续无代次通知仍复用恢复 1，第 2 代真正失效可继续恢复。</para>
    ///     <para>A queued-and-canceled explicit-generation notification must not clear the in-flight recovery's _pendingOrigin or leave a stale _outcomes entry; later notifications still reuse recovery 1 and a real generation-2 failure recovers to generation 3.</para>
    /// </summary>
    [Test]
    public async Task CanceledQueuedNotificationKeepsInFlightRecoveryOrigin()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        var session = new RouteTestSession(async (generation, token) =>
        {
            await output.OpenAsync(generation, Format, token);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        await using var controller = new WasapiRouteController(output, session);
        Task<AudioRouteEvent> first = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(controller.Generation, Is.EqualTo(2));

        using var canceled = new CancellationTokenSource();
        Task<AudioRouteEvent> queued = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged,
                                                              0, failedGeneration: 2, canceled.Token);
        canceled.Cancel();
        await Task.WhenAny(queued, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.That(queued.IsCanceled, Is.True);

        Task<AudioRouteEvent> duplicate = controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(duplicate.IsCompleted, Is.False);
        release.TrySetResult();

        AudioRouteEvent[] events = await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(events[0], Is.EqualTo(events[1]));
        Assert.That(events[0].OldGeneration, Is.EqualTo(1));
        Assert.That(events[0].NewGeneration, Is.EqualTo(2));
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1 }));

        var migration = await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                     unchecked((int)0x88890004));
        Assert.That(migration.OldGeneration, Is.EqualTo(2));
        Assert.That(migration.NewGeneration, Is.EqualTo(3));
        Assert.That(controller.Generation, Is.EqualTo(3));
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 2 }));
    }

    /// <summary>
    ///     <para>无异常与健康输出分类为 None，且不可恢复。</para>
    ///     <para>Null errors and healthy outputs classify as None and are not recoverable.</para>
    /// </summary>
    [Test]
    public async Task HealthyStateClassifiesAsNone()
    {
        Assert.That(WasapiErrors.Classify((Exception?)null), Is.EqualTo(WasapiFailureKind.None));
        Assert.That(WasapiErrors.IsRecoverable((Exception?)null), Is.False);
        var endpoint = new ManagedSharedEndpoint();
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), initiallyMuted: true, create: () => endpoint);
        await output.OpenAsync(1, Format);
        Assert.That(output.FailureKind, Is.EqualTo(WasapiFailureKind.None));
        await output.CloseAsync(1);
    }
}
