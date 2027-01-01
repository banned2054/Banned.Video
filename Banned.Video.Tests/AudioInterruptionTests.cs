using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using System.Runtime.InteropServices;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;
using Session = Banned.Video.Playback.Services.AudioPlaybackCoordinator<Banned.Video.Tests.PlaybackTestFrame>;

namespace Banned.Video.Tests;

/// <summary>
///     <para>纯离线验证 Windows 路由变更、设备失效与共享模式中断恢复。</para>
///     <para>Offline verification of Windows route changes, device invalidation and shared-mode interruption recovery.</para>
/// </summary>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class AudioInterruptionTests
{
    private static readonly AudioFormat Format = new(48000, 2, AudioSampleFormat.Float32);
    /// <summary>
    ///     <para>记录代次与启动次数的托管输出替身，不打开真实设备。</para>
    ///     <para>Managed output substitute tracking generations and starts without opening a real device.</para>
    /// </summary>
    internal sealed class RouteTestOutput(Func<long, Task>? onClose = null) : IAudioOutput
    {
        private readonly SimulatedAudioOutput _inner = new();
        private readonly List<long> _opened = [], _closed = [];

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
        ///     <para>设备启动调用次数。</para>
        ///     <para>Number of device start calls.</para>
        /// </summary>
        public int StartCalls { get; private set; }

        /// <summary>
        ///     <para>按代次打开托管输出并记录代次。</para>
        ///     <para>Opens the managed output for a generation and records it.</para>
        /// </summary>
        public async ValueTask<AudioFormat> OpenAsync(
            long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            var format = await _inner.OpenAsync(generation, requested, cancellationToken);
            _opened.Add(generation);
            return format;
        }

        /// <summary>
        ///     <para>提交交错 PCM 块。</para>
        ///     <para>Submits an interleaved PCM block.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0) => _inner.TryWrite(block, frameOffset);

        /// <summary>
        ///     <para>启动指定代次并累计启动次数。</para>
        ///     <para>Starts the specified generation and counts start calls.</para>
        /// </summary>
        public void Start(long generation)
        {
            StartCalls++;
            _inner.Start(generation);
        }

        /// <summary>
        ///     <para>暂停指定代次。</para>
        ///     <para>Pauses the specified generation.</para>
        /// </summary>
        public void Pause(long generation) => _inner.Pause(generation);

        /// <summary>
        ///     <para>清空指定代次的排队内容。</para>
        ///     <para>Discards queued content of the specified generation.</para>
        /// </summary>
        public void Discard(long generation) => _inner.Discard(generation);

        /// <summary>
        ///     <para>等待指定代次排空。</para>
        ///     <para>Waits for the specified generation to drain.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default) =>
            _inner.DrainAsync(generation, cancellationToken);

        /// <summary>
        ///     <para>读取指定代次的位置快照。</para>
        ///     <para>Reads a position snapshot of the specified generation.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation) => _inner.GetPositionSnapshot(generation);

        /// <summary>
        ///     <para>关闭指定代次并记录关闭，支持注入关闭屏障。</para>
        ///     <para>Closes the specified generation and records it, with an optional close barrier.</para>
        /// </summary>
        public async ValueTask CloseAsync(long generation)
        {
            if (onClose is not null) await onClose(generation);
            await _inner.CloseAsync(generation);
            _closed.Add(generation);
        }

        /// <summary>
        ///     <para>按测试推进指定代次的模拟播放头。</para>
        ///     <para>Advances the simulated playback head of the specified generation.</para>
        /// </summary>
        public void Advance(long generation, int frames) => _inner.Advance(generation, frames);
    }

    /// <summary>
    ///     <para>可注入恢复失败、屏障和位置校验的协调器控制面替身。</para>
    ///     <para>Substitute coordinator control surface with injectable failure, barrier and position validation.</para>
    /// </summary>
    internal sealed class RouteTestSession(
        Func<long, CancellationToken, Task>? onRecover = null,
        Func<AudioPositionSnapshot, bool>? confirm = null) : IAudioRouteSession
    {
        private readonly List<long> _lost = [], _recovered = [];
        private readonly List<bool> _transitions = [];
        private long _activeGeneration = 1;

        /// <summary>
        ///     <para>被标记失效的代次序列。</para>
        ///     <para>Sequence of generations marked as interrupted.</para>
        /// </summary>
        public IReadOnlyList<long> LostGenerations => _lost;

        /// <summary>
        ///     <para>执行过恢复的代次序列。</para>
        ///     <para>Sequence of generations passed to recovery.</para>
        /// </summary>
        public IReadOnlyList<long> RecoveredGenerations => _recovered;

        /// <summary>
        ///     <para>系统阻塞状态切换序列。</para>
        ///     <para>Sequence of system blocking transitions.</para>
        /// </summary>
        public IReadOnlyList<bool> BlockTransitions => _transitions;

        /// <summary>
        ///     <para>当前已被恢复持有的代次。</para>
        ///     <para>Generation currently held after recovery.</para>
        /// </summary>
        public long ActiveGeneration => _activeGeneration;

        /// <summary>
        ///     <para>已确认播放帧数。</para>
        ///     <para>Confirmed playback frame count.</para>
        /// </summary>
        public long ConfirmedFrames { get; set; }

        /// <summary>
        ///     <para>已提交内容末端帧数。</para>
        ///     <para>Submitted content end frame count.</para>
        /// </summary>
        public long WrittenFrames { get; set; }

        /// <summary>
        ///     <para>重放窗口容量（帧）。</para>
        ///     <para>Replay window capacity in frames.</para>
        /// </summary>
        public long ReplayWindowFrames { get; set; } = 96000;

        /// <summary>
        ///     <para>当前系统阻塞状态。</para>
        ///     <para>Current system blocking state.</para>
        /// </summary>
        public bool Blocked { get; private set; }

        /// <summary>
        ///     <para>最近一次恢复收到的取消令牌。</para>
        ///     <para>Cancellation token received by the most recent recovery.</para>
        /// </summary>
        public CancellationToken LastToken { get; private set; }

        /// <summary>
        ///     <para>记录失效代次。</para>
        ///     <para>Records an interrupted generation.</para>
        /// </summary>
        public void MarkRouteInterrupted(long generation) => _lost.Add(generation);

        /// <summary>
        ///     <para>记录恢复代次并执行可注入恢复钩子。</para>
        ///     <para>Records the recovered generation and runs the injectable recovery hook.</para>
        /// </summary>
        public async Task RecoverAsync(long generation, CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            _recovered.Add(generation);
            _activeGeneration = generation;
            if (onRecover != null) await onRecover(generation, cancellationToken);
        }

        /// <summary>
        ///     <para>记录阻塞切换。</para>
        ///     <para>Records a blocking transition.</para>
        /// </summary>
        public void SetBlocked(bool blocked)
        {
            Blocked = blocked;
            _transitions.Add(blocked);
        }

        /// <summary>
        ///     <para>执行可注入的位置可信校验。</para>
        ///     <para>Runs the injectable trusted-position validation.</para>
        /// </summary>
        public bool TryConfirmSnapshot(AudioPositionSnapshot snapshot) =>
            confirm?.Invoke(snapshot) ??
            (snapshot.IsValid && snapshot.Reliability != AudioClockReliability.Unavailable);
    }

    /// <summary>
    ///     <para>可注入提交失败并统计释放次数的托管 WASAPI 端点替身。</para>
    ///     <para>Managed WASAPI endpoint substitute with injectable submit failure and release counting.</para>
    /// </summary>
    internal sealed class ManagedSharedEndpoint(int? submitHResult = null, int submitFailAt = 1) : ISharedEndpoint
    {
        private readonly AudioFormat _format = new(48000, 2, AudioSampleFormat.Float32);
        private int _submits;

        /// <summary>
        ///     <para>端点释放次数。</para>
        ///     <para>Number of endpoint releases.</para>
        /// </summary>
        public int ReleaseCount { get; private set; }

        /// <summary>
        ///     <para>事件句柄关闭次数。</para>
        ///     <para>Number of event handle closes.</para>
        /// </summary>
        public int CloseEventCount { get; private set; }

        /// <summary>
        ///     <para>提交调用次数。</para>
        ///     <para>Number of submit calls.</para>
        /// </summary>
        public int SubmitCount => Volatile.Read(ref _submits);

        /// <summary>
        ///     <para>返回协商格式与缓冲帧数。</para>
        ///     <para>Returns the negotiated format and buffer frame count.</para>
        /// </summary>
        public (AudioFormat Format, int Frames) Open() => (_format, 480);

        /// <summary>
        ///     <para>模拟等待缓冲区。</para>
        ///     <para>Simulates waiting for the buffer.</para>
        /// </summary>
        public void Wait() => Thread.Sleep(1);

        /// <summary>
        ///     <para>唤醒等待线程。</para>
        ///     <para>Wakes the waiting thread.</para>
        /// </summary>
        public void Wake() { }

        /// <summary>
        ///     <para>启动端点。</para>
        ///     <para>Starts the endpoint.</para>
        /// </summary>
        public void Start() { }

        /// <summary>
        ///     <para>停止端点。</para>
        ///     <para>Stops the endpoint.</para>
        /// </summary>
        public void Stop() { }

        /// <summary>
        ///     <para>重置端点。</para>
        ///     <para>Resets the endpoint.</para>
        /// </summary>
        public void Reset() { }

        /// <summary>
        ///     <para>返回可用填充帧数。</para>
        ///     <para>Returns the available padding frames.</para>
        /// </summary>
        public int Padding() => 0;

        /// <summary>
        ///     <para>按配置在指定提交次数注入 HRESULT 故障。</para>
        ///     <para>Injects the configured HRESULT failure at the specified submit count.</para>
        /// </summary>
        public void Submit(byte[] bytes, int frames)
        {
            if (Interlocked.Increment(ref _submits) >= submitFailAt && submitHResult is { } hr)
                WasapiInterop.Check(hr);
        }

        /// <summary>
        ///     <para>返回可注入欠载帧数的位置快照。</para>
        ///     <para>Returns a position snapshot with the specified underrun frame count.</para>
        /// </summary>
        public AudioPositionSnapshot Position(long generation, long underruns) =>
            new(generation, 0, _format.SampleRate, 0, true, AudioClockReliability.DeviceTimestamp,
                "Managed endpoint", TimeSpan.Zero, true, underruns);

        /// <summary>
        ///     <para>累计一次端点释放。</para>
        ///     <para>Increments the endpoint release count.</para>
        /// </summary>
        public void Release() => ReleaseCount++;

        /// <summary>
        ///     <para>累计一次事件句柄关闭。</para>
        ///     <para>Increments the event handle close count.</para>
        /// </summary>
        public void CloseEvent() => CloseEventCount++;
    }

    /// <summary>
    ///     <para>创建双轨协调器与路由控制器的托管测试组合。</para>
    ///     <para>Creates a managed coordinator and route controller pair for tests.</para>
    /// </summary>
    private static async Task<(ManualPlaybackClock Time, RouteTestOutput Output, Session Coordinator,
                               WasapiRouteController Controller)> CreatePair(
        int maxRetries = 3, Func<AudioFormat, AudioFormat, ReadOnlyMemory<byte>, byte[]>? converter = null)
    {
        var time = new ManualPlaybackClock();
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)),
                                            PlaybackSourceStep.End);
        var coordinator = new Session(output, 1, Format, source, new PlaybackSubmitterScript(), time, 0,
                                      new(), converter);
        WaitForProducer(coordinator.Video, 1);
        var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator), 1, maxRetries);
        return (time, output, coordinator, controller);
    }

    /// <summary>
    ///     <para>提交指定毫秒数的静音内容。</para>
    ///     <para>Writes silent content of the specified duration in milliseconds.</para>
    /// </summary>
    private static void Write(Session coordinator, int ms, int start = 0, int generation = 1)
    {
        AudioFormat format = new(48000, 2, AudioSampleFormat.Float32);
        int frames = ms * format.SampleRate / 1000;
        using var block = new AudioBlock(generation, TimeSpan.FromMilliseconds(start), format,
                                         new byte[frames * format.BytesPerFrame]);
        Assert.That(coordinator.TryWrite(block), Is.EqualTo(frames));
    }

    /// <summary>
    ///     <para>默认设备迁移时递增代次、隔离旧代并在两秒窗口内无缝重放。</para>
    ///     <para>Default device migration increments generation, isolates stale callbacks and replays seamlessly within the two-second window.</para>
    /// </summary>
    [Test]
    public async Task DefaultDeviceMigrationReplaysWithinWindow()
    {
        var (time, output, coordinator, controller) = await CreatePair();
        await using (controller)
        await using (coordinator)
        {
            Write(coordinator, 90);
            coordinator.FinishAudio(1);
            coordinator.Tick();
            Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
            time.Advance(30 * MsTicks);
            output.Advance(1, 30 * Format.SampleRate / 1000);
            coordinator.Tick();
            controller.RecordPosition(output.GetPositionSnapshot(1));

            var routeEvent = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
            Assert.That(routeEvent.Reason, Is.EqualTo(AudioRouteReason.DefaultDeviceChanged));
            Assert.That(routeEvent.OldGeneration, Is.EqualTo(1));
            Assert.That(routeEvent.NewGeneration, Is.EqualTo(2));
            Assert.That(routeEvent.Attempts, Is.EqualTo(1));
            Assert.That(routeEvent.LastTrustedFrame, Is.EqualTo(30 * Format.SampleRate / 1000));
            Assert.That(controller.Generation, Is.EqualTo(2));
            Assert.That(controller.IsBlocked, Is.False);
            Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2 }));

            using var stale = new AudioBlock(1, default, Format, new byte[Format.BytesPerFrame]);
            Assert.That(coordinator.TryWrite(stale), Is.Zero);
            coordinator.Tick();
            time.Advance(60 * MsTicks);
            output.Advance(2, 60 * Format.SampleRate / 1000);
            coordinator.Tick();
            Assert.That(coordinator.Video.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(output.GetPositionSnapshot(2).UnderrunFrames, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>指定设备失效与默认设备迁移产生不同的诊断原因。</para>
    ///     <para>Specific device invalidation and default device change produce distinct diagnostic reasons.</para>
    /// </summary>
    [Test]
    public async Task DistinguishesInvalidationFromDefaultChange()
    {
        var output = new RouteTestOutput();
        var session = new RouteTestSession((generation, _) => output.OpenAsync(generation, Format).AsTask());
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        var invalidation = await controller.HandleHresultAsync(unchecked((int)0x88890004));
        Assert.That(invalidation.Reason, Is.EqualTo(AudioRouteReason.SpecificDeviceInvalidated));
        Assert.That(invalidation.HResult, Is.EqualTo(unchecked((int)0x88890004)));
        Assert.That(session.LostGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2 }));

        var migration = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
        Assert.That(migration.Reason, Is.EqualTo(AudioRouteReason.DefaultDeviceChanged));
        Assert.That(migration.OldGeneration, Is.EqualTo(2));
        Assert.That(migration.NewGeneration, Is.EqualTo(3));
        Assert.That(controller.LastEvent?.Reason, Is.EqualTo(AudioRouteReason.DefaultDeviceChanged));
        Assert.That(session.BlockTransitions, Is.EqualTo(new[] { true, false, true, false }));
    }

    /// <summary>
    ///     <para>重试耗尽时保留阻塞并抛出明确错误，不无限重试。</para>
    ///     <para>Exhausted retries keep blocking and throw an explicit error without retrying forever.</para>
    /// </summary>
    [Test]
    public async Task RetryExhaustionReturnsDiagnosticError()
    {
        var session = new RouteTestSession(
            (_, _) => throw new COMException("WASAPI failure", unchecked((int)0x88890004)));
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session, maxRetries: 3);

        var error = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.SpecificDeviceInvalidated,
                                                     unchecked((int)0x88890004)));
        Assert.That(error!.RouteEvent.Attempts, Is.EqualTo(3));
        Assert.That(error.RouteEvent.NewGeneration, Is.EqualTo(4));
        Assert.That(error.Message, Does.Contain("attempts=3").And.Contain("0x88890004"));
        Assert.That(error.InnerException, Is.InstanceOf<COMException>());
        Assert.That(session.RecoveredGenerations, Is.EqualTo(new long[] { 2, 3, 4 }));
        Assert.That(controller.IsBlocked, Is.True);
    }

    /// <summary>
    ///     <para>超出两秒重放窗口立即报告不可恢复，不消耗重试预算。</para>
    ///     <para>Exceeding the two-second replay window immediately reports an unrecoverable error without consuming retries.</para>
    /// </summary>
    [Test]
    public async Task ExpiredWindowIsUnrecoverable()
    {
        var (_, output, coordinator, controller) = await CreatePair();
        await using (controller)
        await using (coordinator)
        {
            Write(coordinator, 2001);
            var error = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
                async () => await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0));
            Assert.That(error!.RouteEvent.Attempts, Is.Zero);
            Assert.That(error.Message, Does.Contain("Unrecoverable"));
            Assert.That(controller.IsBlocked, Is.True);
            Assert.That(controller.Generation, Is.EqualTo(1));
            Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1 }));
        }
    }

    /// <summary>
    ///     <para>用户已暂停时发生路由变更，恢复后不误自动续播。</para>
    ///     <para>Route changes while user-paused never auto-resume playback after recovery.</para>
    /// </summary>
    [Test]
    public async Task PausedSessionDoesNotAutoResume()
    {
        var (time, output, coordinator, controller) = await CreatePair();
        await using (controller)
        await using (coordinator)
        {
            Write(coordinator, 90);
            coordinator.FinishAudio(1);
            coordinator.Tick();
            Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
            coordinator.SetPaused(true);
            coordinator.Tick();
            controller.RecordPosition(output.GetPositionSnapshot(1));
            int startsBefore = output.StartCalls;

            var routeEvent = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
            Assert.That(routeEvent.Attempts, Is.EqualTo(1));
            Assert.That(controller.IsBlocked, Is.False);
            Assert.That(coordinator.Video.State, Is.Not.EqualTo(PlaybackState.Ended));
            time.Advance(100 * MsTicks);
            coordinator.Tick();
            Assert.That(output.StartCalls, Is.EqualTo(startsBefore));
            Assert.That(output.GetPositionSnapshot(2).Position, Is.Zero);
            Assert.That(coordinator.Video.State, Is.Not.EqualTo(PlaybackState.Ended));
        }
    }

    /// <summary>
    ///     <para>可信位置校验失败时显式拒绝恢复，不回退猜值。</para>
    ///     <para>Failed trusted-position validation explicitly rejects recovery without guessing a position.</para>
    /// </summary>
    [Test]
    public async Task UntrustedPositionRejectsRecovery()
    {
        var session = new RouteTestSession(confirm: _ => false);
        var output = new RouteTestOutput();
        await output.OpenAsync(1, Format);
        await using var controller = new WasapiRouteController(output, session);

        var error = await Assert.ThrowsAsync<AudioRouteInterruptionException>(
            async () => await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0));
        Assert.That(error.Message, Does.Contain("not trustworthy"));
        Assert.That(session.RecoveredGenerations, Is.Empty);
        Assert.That(session.LostGenerations, Is.EqualTo(new long[] { 1 }));
        Assert.That(session.BlockTransitions, Is.EqualTo(new[] { true }));
        Assert.That(controller.Generation, Is.EqualTo(1));
        Assert.That(controller.IsBlocked, Is.True);
        Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1 }));
    }
    /// <summary>
    ///     <para>真实 WasapiAudioOutput 播放中失效时触发隔离与恢复链，完全使用托管端点替身。</para>
    ///     <para>Triggers isolation and recovery when a real WasapiAudioOutput fails during playback using managed endpoints only.</para>
    /// </summary>
    [Test]
    public async Task LiveWasapiInvalidationIsolatesAndRecovers()
    {
        int hr = unchecked((int)0x88890004);
        var failing = new ManagedSharedEndpoint(hr, submitFailAt: 3);
        var healthy = new ManagedSharedEndpoint();
        var endpoints = new Queue<ManagedSharedEndpoint>(new[] { failing, healthy });
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), initiallyMuted: true,
                                           create: () => endpoints.Dequeue());
        await output.OpenAsync(1, Format);
        var time = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        await using var coordinator = new Session(output, 1, Format, source,
                                                  new PlaybackSubmitterScript(), time, 0, new());
        WaitForProducer(coordinator.Video, 1);
        await using var controller = new WasapiRouteController(output,
            new AudioRouteSessionAdapter<PlaybackTestFrame>(coordinator));

        int frames = 90 * Format.SampleRate / 1000;
        using (var block = new AudioBlock(1, TimeSpan.Zero, Format, new byte[frames * Format.BytesPerFrame]))
            Assert.That(coordinator.TryWrite(block), Is.EqualTo(frames));
        coordinator.FinishAudio(1);
        controller.RecordPosition(output.GetPositionSnapshot(1));
        // 播放中设备失效：Tick 上报可恢复 HRESULT，宿主据此进入路由恢复。
        Assert.Throws<InvalidOperationException>(() => coordinator.Tick());
        Assert.That(SpinWait.SpinUntil(() => output.FailureKind == WasapiFailureKind.DeviceInvalidated,
                                       TimeSpan.FromSeconds(2)), Is.True);
        Assert.DoesNotThrow(() => output.Pause(1));

        var routeEvent = await controller.HandleHresultAsync(hr);
        Assert.That(routeEvent.Reason, Is.EqualTo(AudioRouteReason.SpecificDeviceInvalidated));
        Assert.That(routeEvent.NewGeneration, Is.EqualTo(2));
        Assert.That(routeEvent.Attempts, Is.EqualTo(1));
        Assert.That(failing.ReleaseCount, Is.EqualTo(1));
        Assert.That(failing.CloseEventCount, Is.EqualTo(1));
        Assert.That(output.FailureKind, Is.EqualTo(WasapiFailureKind.None));
        Assert.That(output.GetPositionSnapshot(2).DeviceGeneration, Is.EqualTo(2));
        Assert.That(controller.IsBlocked, Is.False);
        coordinator.Tick();
        Assert.That(healthy.SubmitCount, Is.GreaterThan(0));
        Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
    }

    /// <summary>
    ///     <para>独立字面量 HRESULT 分类正确区分可恢复失效、占用、格式不支持与健康状态。</para>
    ///     <para>Literal HRESULT classification separates recoverable invalidation, busy, unsupported format and healthy state.</para>
    /// </summary>
    [TestCase(0, (int)WasapiFailureKind.None, false)]
    [TestCase(unchecked((int)0x88890004), (int)WasapiFailureKind.DeviceInvalidated, true)]
    [TestCase(unchecked((int)0x88890026), (int)WasapiFailureKind.DeviceInvalidated, true)]
    [TestCase(unchecked((int)0x80070037), (int)WasapiFailureKind.DeviceInvalidated, true)]
    [TestCase(unchecked((int)0x800701B1), (int)WasapiFailureKind.DeviceInvalidated, true)]
    [TestCase(unchecked((int)0x8007048F), (int)WasapiFailureKind.DeviceInvalidated, true)]
    [TestCase(unchecked((int)0x8889000A), (int)WasapiFailureKind.DeviceInUse, true)]
    [TestCase(unchecked((int)0x88890018), (int)WasapiFailureKind.Other, false)]
    [TestCase(unchecked((int)0x88890008), (int)WasapiFailureKind.UnsupportedFormat, false)]
    [TestCase(unchecked((int)0x80004005), (int)WasapiFailureKind.Other, false)]
    public void ClassifiesWasapiHresults(int hr, int expected, bool recoverable)
    {
        Assert.That((int)WasapiErrors.Classify(hr), Is.EqualTo(expected));
        Assert.That(WasapiErrors.IsRecoverable(hr), Is.EqualTo(recoverable));
        Assert.That(WasapiErrors.Describe(hr), Does.Contain($"0x{hr:X8}"));
        if (hr < 0)
        {
            var error = Assert.Throws<COMException>(() => WasapiInterop.Check(hr));
            Assert.That(error!.HResult, Is.EqualTo(hr));
            Assert.That((int)WasapiErrors.Classify(new InvalidOperationException("wrapped", error)),
                        Is.EqualTo(expected));
        }
    }

    /// <summary>
    ///     <para>WasapiAudioOutput 保留 AUDCLNT_E_DEVICE_INVALIDATED 并支持重复关闭。</para>
    ///     <para>WasapiAudioOutput preserves AUDCLNT_E_DEVICE_INVALIDATED and supports idempotent close.</para>
    /// </summary>
    [Test]
    public async Task WasapiAudioOutputPreservesInvalidationAndClosesIdempotently()
    {
        int hr = unchecked((int)0x88890004);
        var endpoint = new ManagedSharedEndpoint(hr);
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), initiallyMuted: true, create: () => endpoint);
        Assert.That(await output.OpenAsync(1, Format), Is.EqualTo(Format));
        using (var block = new AudioBlock(1, default, Format, new byte[Format.BytesPerFrame]))
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(1));
        Assert.Throws<InvalidOperationException>(() => output.Start(1));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await output.CloseAsync(1));
        Assert.That(output.FailureKind, Is.EqualTo(WasapiFailureKind.DeviceInvalidated));
        Assert.That(error!.InnerException, Is.InstanceOf<COMException>());
        Assert.That(error.InnerException!.HResult, Is.EqualTo(hr));
        Assert.That(WasapiErrors.IsRecoverable(error), Is.True);
        await output.CloseAsync(1);
        Assert.That(endpoint.ReleaseCount, Is.EqualTo(1));
        Assert.That(endpoint.CloseEventCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>连续两次路由切换时按各代设备相对坐标确认位置，不跨代混用全局帧数。</para>
    ///     <para>Two consecutive route switches confirm positions in each generation's device-relative coordinates without mixing global frames across generations.</para>
    /// </summary>
    [Test]
    public async Task ConsecutiveRouteSwitchesKeepTrustedCoordinates()
    {
        var (time, output, coordinator, controller) = await CreatePair();
        await using (controller)
        await using (coordinator)
        {
            int total = 150 * Format.SampleRate / 1000;
            int played1 = 50 * Format.SampleRate / 1000;
            int played2 = 30 * Format.SampleRate / 1000;
            int played3 = 70 * Format.SampleRate / 1000;
            Write(coordinator, 150);
            coordinator.FinishAudio(1);
            coordinator.Tick();
            Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
            time.Advance(50 * MsTicks);
            output.Advance(1, played1);
            coordinator.Tick();
            controller.RecordPosition(output.GetPositionSnapshot(1));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played1));

            var first = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
            Assert.That(first.OldGeneration, Is.EqualTo(1));
            Assert.That(first.NewGeneration, Is.EqualTo(2));
            Assert.That(first.LastTrustedFrame, Is.EqualTo(played1));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played1));

            coordinator.Tick();
            time.Advance(30 * MsTicks);
            output.Advance(2, played2);
            coordinator.Tick();
            controller.RecordPosition(output.GetPositionSnapshot(2));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played1 + played2));

            var second = await controller.HandleAsync(AudioRouteReason.DefaultDeviceChanged, 0);
            Assert.That(second.OldGeneration, Is.EqualTo(2));
            Assert.That(second.NewGeneration, Is.EqualTo(3));
            Assert.That(second.LastTrustedFrame, Is.EqualTo(played2));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played1 + played2));

            coordinator.Tick();
            time.Advance(70 * MsTicks);
            output.Advance(3, played3);
            coordinator.Tick();
            Assert.That(coordinator.Video.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(total));
            Assert.That(output.GetPositionSnapshot(3).UnderrunFrames, Is.Zero);
            Assert.That(output.OpenedGenerations, Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(output.ClosedGenerations, Is.EqualTo(new long[] { 1, 1, 2, 2 }));
        }
    }

    /// <summary>
    ///     <para>支持真实 PCM 读写、关闭超时注入与释放的托管输出替身。</para>
    ///     <para>Managed output substitute with real PCM accounting, injectable close timeout and release.</para>
    /// </summary>
    internal sealed class RealCloseTimeoutOutput : IAudioOutput
    {
        private readonly SimulatedAudioOutput _inner = new();
        private readonly List<long> _opened = [], _closed = [];
        private long _generation = 1;
        private bool _released;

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
        ///     <para>释放旧资源，使后续关闭与重开能够成功。</para>
        ///     <para>Releases old resources so subsequent closes and opens can succeed.</para>
        /// </summary>
        public void Release() => _released = true;

        /// <summary>
        ///     <para>仅在旧资源释放后允许打开新代次。</para>
        ///     <para>Opens a new generation only after old resources are released.</para>
        /// </summary>
        public async ValueTask<AudioFormat> OpenAsync(
            long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            if (generation > 1 && !_released) throw new InvalidOperationException("Old device still active.");
            var format = await _inner.OpenAsync(generation, requested, cancellationToken);
            _generation = generation;
            _opened.Add(generation);
            return format;
        }

        /// <summary>
        ///     <para>提交交错 PCM 块。</para>
        ///     <para>Submits an interleaved PCM block.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0) => _inner.TryWrite(block, frameOffset);

        /// <summary>
        ///     <para>启动指定代次。</para>
        ///     <para>Starts the specified generation.</para>
        /// </summary>
        public void Start(long generation) => _inner.Start(generation);

        /// <summary>
        ///     <para>暂停指定代次。</para>
        ///     <para>Pauses the specified generation.</para>
        /// </summary>
        public void Pause(long generation) => _inner.Pause(generation);

        /// <summary>
        ///     <para>清空指定代次排队。</para>
        ///     <para>Discards queued frames of the specified generation.</para>
        /// </summary>
        public void Discard(long generation) => _inner.Discard(generation);

        /// <summary>
        ///     <para>等待指定代次排空。</para>
        ///     <para>Waits for the specified generation to drain.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default) =>
            _inner.DrainAsync(generation, cancellationToken);

        /// <summary>
        ///     <para>读取指定代次位置快照。</para>
        ///     <para>Reads a position snapshot of the specified generation.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation) => _inner.GetPositionSnapshot(generation);

        /// <summary>
        ///     <para>旧资源未释放时对当前代次抛出关闭超时。</para>
        ///     <para>Throws a close timeout for the current generation while old resources remain held.</para>
        /// </summary>
        public async ValueTask CloseAsync(long generation)
        {
            if (!_released && generation == _generation)
                throw new TimeoutException("WASAPI worker still active.");
            await _inner.CloseAsync(generation);
            _closed.Add(generation);
        }

        /// <summary>
        ///     <para>推进模拟播放头。</para>
        ///     <para>Advances the simulated playback head.</para>
        /// </summary>
        public void Advance(long generation, int frames) => _inner.Advance(generation, frames);
    }

    /// <summary>
    /// <summary>
    ///     <para>时钟致命拒绝的快照不得判为可信，迟到同代与微小回退可沿用已确认位置。</para>
    ///     <para>Snapshots fatally rejected by the clock must not be trusted, while late same-generation samples and tiny rollbacks keep the confirmed position.</para>
    /// </summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    public async Task SnapshotTrustFollowsClockVerdict(int scenario)
    {
        var (time, output, coordinator, _) = await CreatePair();
        await using (coordinator)
        {
            int played = 30 * Format.SampleRate / 1000;
            Write(coordinator, 90);
            coordinator.FinishAudio(1);
            coordinator.Tick();
            Assert.That(coordinator.Video.NotifyPresented(coordinator.Video.SessionId, 0), Is.True);
            time.Advance(30 * MsTicks);
            output.Advance(1, played);
            coordinator.Tick();
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played));

            AudioPositionSnapshot sample = scenario switch
            {
                0 => new(1, Format.SampleRate, Format.SampleRate, 40 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Jump", TimeSpan.Zero, true, 0),
                1 => new(1, 0, Format.SampleRate, 30 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Reset", TimeSpan.Zero, true, 0),
                2 => new(1, 1500, Format.SampleRate, 60 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Future", TimeSpan.Zero, true, 0),
                3 => new(1, 1440, Format.SampleRate, 30 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Timeout", TimeSpan.Zero, true, 0),
                4 => new(1, 1500, Format.SampleRate, 40 * MsTicks, false,
                         AudioClockReliability.Unavailable, "Invalid", TimeSpan.Zero, true, 0),
                5 => new(1, 1430, Format.SampleRate, 30 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Rollback", TimeSpan.Zero, true, 0),
                _ => new(1, 1440, Format.SampleRate, 25 * MsTicks, true,
                         AudioClockReliability.DeviceTimestamp, "Late", TimeSpan.Zero, true, 0)
            };
            if (scenario == 3) time.Advance(150 * MsTicks);
            Assert.That(coordinator.TryConfirmSnapshot(sample), Is.EqualTo(scenario >= 5));
            Assert.That(coordinator.ConfirmedFrames, Is.EqualTo(played));
        }
    }

    /// <summary>
    ///     <para>首次预缓冲未映射阶段仅接受零起始且报告时间未超前的快照。</para>
    ///     <para>The initial unmapped prebuffering stage accepts only a zero-start snapshot without a future timestamp.</para>
    /// </summary>
    [Test]
    public async Task UnmappedPrebufferingRejectsNonZeroAndFutureSnapshots()
    {
        var (time, _, coordinator, _) = await CreatePair();
        await using (coordinator)
        {
            AudioPositionSnapshot At(long position, long ticks) =>
                new(1, position, Format.SampleRate, ticks, true, AudioClockReliability.DeviceTimestamp,
                    "Prebuffer", TimeSpan.Zero, true, 0);
            Assert.That(coordinator.TryConfirmSnapshot(At(960, 10 * MsTicks)), Is.False);
            Assert.That(coordinator.TryConfirmSnapshot(At(0, time.Now + MsTicks)), Is.False);
            Assert.That(coordinator.TryConfirmSnapshot(At(0, time.Now)), Is.True);
            Assert.That(coordinator.ConfirmedFrames, Is.Zero);
        }
    }
}
