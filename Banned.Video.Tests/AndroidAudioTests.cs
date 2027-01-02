using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Android.Services.M9;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>Android 音频会话策略与 AAudio 输出、位置/错误分类的纯离线单测。</para>
///     <para>Offline unit tests for Android audio session policy, AAudio output, and position and error classification.</para>
/// </summary>
[TestFixture]
internal sealed class AndroidAudioTests
{
    /// <summary>
    ///     <para>验证设备时间戳丢失和恢复期间媒体时钟保持连续。</para>
    ///     <para>Checks media clock continuity across device timestamp loss and recovery.</para>
    /// </summary>
    [Test]
    public async Task TimestampFallbackAndRecoveryKeepMediaClockRunning()
    {
        var time = new ManualPlaybackClock();
        var native = new FakeAAudioNative { CapacityFrames = 4800 };
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            var clock = new AudioMediaClock(time, 0);
            clock.Reanchor(new(1, 48000, 0, 48000, 0, TimeSpan.TicksPerSecond));
            long previous = 0;
            foreach (var (ms, timestamp, reliability) in new[]
                     {
                         (10, 480, AudioClockReliability.DeviceTimestamp),
                         (20, -1, AudioClockReliability.CalibratedEstimate),
                         (30, -1, AudioClockReliability.CalibratedEstimate),
                         (40, 0, AudioClockReliability.CalibratedEstimate),
                         (50, 1920, AudioClockReliability.DeviceTimestamp),
                         (60, 2400, AudioClockReliability.DeviceTimestamp)
                     })
            {
                time.Set(ms * TimeSpan.TicksPerMillisecond);
                native.SetPosition(ms, ms * 48 + 4200, timestamp);
                var sample = output.GetPositionSnapshot(1);
                Assert.That(sample.Reliability, Is.EqualTo(reliability));
                Assert.That(sample.Position, Is.InRange(previous, previous + 528));
                Assert.That(clock.Update(sample, true), Is.True);
                Assert.That(clock.State, Is.EqualTo(AudioClockState.Running));
                Assert.That(clock.NeedsReanchor, Is.False);
                if (timestamp < 0) Assert.That(sample.EstimatedLatency, Is.GreaterThan(TimeSpan.Zero));
                previous = sample.Position;
            }
            Assert.That(previous, Is.EqualTo(2400));
            native.SetPosition(60, 7080, 0);
            Assert.That(clock.Update(output.GetPositionSnapshot(1), true), Is.False);
            Assert.That(clock.State, Is.EqualTo(AudioClockState.CounterReset));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>联合验证真实协调器的中断控制、降音样本及禁止误续播。</para>
    ///     <para>Checks coordinator interruptions, ducked samples and prevention of unwanted resume.</para>
    /// </summary>
    [Test]
    public async Task CoordinatorAndOutputFollowSessionPolicy()
    {
        var native = new FakeAAudioNative { CapacityFrames = 96, WriteCeiling = 480 };
        var time = new ManualPlaybackClock();
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
                                            PlaybackSourceStep.Frame(PlaybackTimingSamples.Ms(0, 40)),
                                            PlaybackSourceStep.End);
        await using var coordinator = new AudioPlaybackCoordinator<PlaybackTestFrame>(
            output, 1, native.Format, source, new PlaybackSubmitterScript(), time, 0, new());
        PlaybackTestWait.WaitForProducer(coordinator.Video, 1);
        using var block = CreateBlock(1, native.Format, 4800);
        Assert.That(coordinator.TryWrite(block), Is.EqualTo(4800));
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        policy.ApplyTo(coordinator, output);
        time.Advance(100_000);
        coordinator.Tick();
        Assert.That(SpinWait.SpinUntil(() => native.WrittenSamples.Length == 480, 2000), Is.True);
        Assert.That(native.WrittenSamples[^1], Is.EqualTo(1f));

        policy.OnFocusChange(AndroidAudioFocusState.TransientLossCanDuck);
        policy.ApplyTo(coordinator, output);
        time.Advance(100_000);
        native.WriteCeiling = 960;
        Assert.That(SpinWait.SpinUntil(() => native.WrittenSamples.Length == 960, 2000), Is.True);
        Assert.That(native.WrittenSamples[^1], Is.EqualTo(0.2f).Within(0.001f));
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        policy.ApplyTo(coordinator, output);
        time.Advance(100_000);
        native.WriteCeiling = 1440;
        Assert.That(SpinWait.SpinUntil(() => native.WrittenSamples.Length == 1440, 2000), Is.True);
        Assert.That(native.WrittenSamples[^1], Is.EqualTo(1f));
        Assert.That(native.Calls, Does.Not.Contain("requestPause"));

        policy.OnFocusChange(AndroidAudioFocusState.TransientLoss);
        policy.ApplyTo(coordinator, output);
        coordinator.Tick();
        Assert.That(native.State(1), Is.EqualTo(6));
        Assert.That(policy.WantsPlay, Is.True);
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        policy.ApplyTo(coordinator, output);
        coordinator.Tick();
        Assert.That(native.State(1), Is.EqualTo(4));

        policy.SetPlayIntent(false);
        policy.ApplyTo(coordinator, output);
        coordinator.Tick();
        Assert.That(native.State(1), Is.EqualTo(6));
        foreach (bool unplug in new[] { false, true })
        {
            policy.SetPlayIntent(true);
            policy.ApplyTo(coordinator, output);
            coordinator.Tick();
            Assert.That(native.State(1), Is.EqualTo(4));
            if (unplug) policy.OnRouteChange(AndroidRouteState.NoisyUnplugged);
            else policy.OnFocusChange(AndroidAudioFocusState.PermanentLoss);
            policy.ApplyTo(coordinator, output);
            policy.OnRouteChange(AndroidRouteState.Ready);
            policy.OnFocusChange(AndroidAudioFocusState.Granted);
            policy.ApplyTo(coordinator, output);
            coordinator.Tick();
            Assert.That(policy.WantsPlay, Is.False);
            Assert.That(native.State(1), Is.EqualTo(6));
        }
    }

    /// <summary>
    ///     <para>验证短暂失焦与恢复条件。</para>
    ///     <para>Checks transient loss and resume conditions.</para>
    /// </summary>
    [Test]
    public void TransientLossPausesAndResumesOnlyWithAllAxesReady()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        Assert.That(policy.Decision, Is.EqualTo(new AndroidAudioDecision(true, false, 1.0f, AndroidBlockReason.None)));
        policy.OnFocusChange(AndroidAudioFocusState.TransientLoss);
        Assert.That(policy.WantsPlay, Is.True);
        Assert.That(policy.Decision, Is.EqualTo(new AndroidAudioDecision(false, true, 1.0f, AndroidBlockReason.FocusTransientLoss)));
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        Assert.That(policy.Decision.ShouldPlay, Is.True);
    }

    /// <summary>
    ///     <para>验证降音时继续播放。</para>
    ///     <para>Checks continued playback while ducking.</para>
    /// </summary>
    [Test]
    public void TransientLossCanDuckReducesGainWithoutPausing()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        policy.OnFocusChange(AndroidAudioFocusState.TransientLossCanDuck);
        Assert.That(policy.Decision, Is.EqualTo(new AndroidAudioDecision(true, false, AndroidAudioSessionPolicy.DuckGain,
                                                                        AndroidBlockReason.None)));
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        Assert.That(policy.Decision.ShouldPlay, Is.True);
        Assert.That(policy.Decision.DuckGainMultiplier, Is.EqualTo(1.0f));
    }

    /// <summary>
    ///     <para>验证永久失焦清除播放意图。</para>
    ///     <para>Checks intent clearing on permanent focus loss.</para>
    /// </summary>
    [Test]
    public void PermanentLossClearsIntentAndBlocksAutoResume()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        policy.OnFocusChange(AndroidAudioFocusState.PermanentLoss);
        Assert.That(policy.WantsPlay, Is.False);
        Assert.That(policy.Decision.BlockReason, Is.EqualTo(AndroidBlockReason.FocusPermanentLoss));
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        policy.OnVisibilityChange(AndroidHostVisibility.Background);
        policy.OnVisibilityChange(AndroidHostVisibility.Foreground);
        Assert.That(policy.WantsPlay, Is.False);
        Assert.That(policy.Decision.ShouldPlay, Is.False);
        policy.SetPlayIntent(true);
        Assert.That(policy.Decision.ShouldPlay, Is.True);
    }

    /// <summary>
    ///     <para>验证拔出耳机禁止自动恢复。</para>
    ///     <para>Checks that unplugging prevents automatic resume.</para>
    /// </summary>
    [Test]
    public void NoisyUnpluggedClearsIntentAndBlocksAutoResume()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        policy.OnRouteChange(AndroidRouteState.NoisyUnplugged);
        Assert.That(policy.WantsPlay, Is.False);
        Assert.That(policy.Decision.BlockReason, Is.EqualTo(AndroidBlockReason.NoisyUnplugged));
        policy.OnRouteChange(AndroidRouteState.Ready);
        policy.OnVisibilityChange(AndroidHostVisibility.Background);
        policy.OnVisibilityChange(AndroidHostVisibility.Foreground);
        Assert.That(policy.Decision.ShouldPlay, Is.False);
        policy.SetPlayIntent(true);
        Assert.That(policy.Decision.ShouldPlay, Is.True);
    }

    /// <summary>
    ///     <para>验证进入后台保留播放意图。</para>
    ///     <para>Checks retained playback intent in the background.</para>
    /// </summary>
    [Test]
    public void BackgroundBlocksWithoutDroppingIntent()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);
        policy.OnVisibilityChange(AndroidHostVisibility.Background);
        Assert.That(policy.WantsPlay, Is.True);
        Assert.That(policy.Decision, Is.EqualTo(new AndroidAudioDecision(false, true, 1.0f, AndroidBlockReason.Background)));
        policy.OnVisibilityChange(AndroidHostVisibility.Foreground);
        Assert.That(policy.Decision.ShouldPlay, Is.True);
    }

    /// <summary>
    ///     <para>验证恢复焦点尊重用户暂停。</para>
    ///     <para>Checks that focus regain respects user pause.</para>
    /// </summary>
    [Test]
    public void FocusGrantWhilePausedDoesNotAutoResume()
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(false);
        policy.OnFocusChange(AndroidAudioFocusState.TransientLoss);
        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        Assert.That(policy.WantsPlay, Is.False);
        Assert.That(policy.Decision.BlockReason, Is.EqualTo(AndroidBlockReason.UserPaused));
        Assert.That(policy.Decision.ShouldPlay, Is.False);
    }

    /// <summary>
    ///     <para>验证阻塞原因优先级。</para>
    ///     <para>Checks blocking priority.</para>
    /// </summary>
    [TestCase(AndroidAudioFocusState.PermanentLoss, AndroidHostVisibility.Foreground, AndroidRouteState.Ready, true, AndroidBlockReason.FocusPermanentLoss)]
    [TestCase(AndroidAudioFocusState.Granted, AndroidHostVisibility.Foreground, AndroidRouteState.NoisyUnplugged, true, AndroidBlockReason.NoisyUnplugged)]
    [TestCase(AndroidAudioFocusState.Granted, AndroidHostVisibility.Background, AndroidRouteState.Ready, true, AndroidBlockReason.Background)]
    [TestCase(AndroidAudioFocusState.Granted, AndroidHostVisibility.Foreground, AndroidRouteState.DeviceLost, true, AndroidBlockReason.RouteLost)]
    [TestCase(AndroidAudioFocusState.TransientLoss, AndroidHostVisibility.Background, AndroidRouteState.DeviceLost, true, AndroidBlockReason.RouteLost)]
    [TestCase(AndroidAudioFocusState.TransientLoss, AndroidHostVisibility.Background, AndroidRouteState.Ready, true, AndroidBlockReason.FocusTransientLoss)]
    [TestCase(AndroidAudioFocusState.Granted, AndroidHostVisibility.Foreground, AndroidRouteState.Ready, false, AndroidBlockReason.UserPaused)]
    [TestCase(AndroidAudioFocusState.TransientLossCanDuck, AndroidHostVisibility.Foreground, AndroidRouteState.Ready, true, AndroidBlockReason.None)]
    public void DecisionMatrixRespectsBlockPriority(
        AndroidAudioFocusState focus, AndroidHostVisibility visibility, AndroidRouteState route,
        bool wantsPlay, AndroidBlockReason expected)
    {
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(wantsPlay);
        policy.OnFocusChange(focus);
        policy.OnVisibilityChange(visibility);
        policy.OnRouteChange(route);
        Assert.That(policy.Decision.BlockReason, Is.EqualTo(expected));
        Assert.That(policy.Decision.ShouldPlay, Is.EqualTo(expected == AndroidBlockReason.None));
        Assert.That(policy.Decision.IsBlocked, Is.EqualTo(expected != AndroidBlockReason.None));
    }

    /// <summary>
    ///     <para>验证零写和短写后的双声道内容及排空。</para>
    ///     <para>Checks stereo continuity and drain after zero and partial writes.</para>
    /// </summary>
    [Test]
    public async Task ShortAndZeroWritesPreserveAllPcmAndDrain()
    {
        var native = new FakeAAudioNative { CapacityFrames = 64, WriteLimit = 7, ZeroWrites = 3 };
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native, timeoutMs: 5000);
        var format = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        await output.OpenAsync(1, format);
        float[] expected = new float[200];
        for (int frame = 0; frame < 100; frame++)
        {
            expected[frame * 2] = frame / 200.0f;
            expected[frame * 2 + 1] = -frame / 200.0f;
        }
        byte[] bytes = new byte[expected.Length * sizeof(float)];
        Buffer.BlockCopy(expected, 0, bytes, 0, bytes.Length);
        using var block = new AudioBlock(1, default, format, bytes);
        Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(100));
        Task drain = output.DrainAsync(1);
        output.Start(1);
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(native.WrittenSamples, Is.EqualTo(expected));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证暂停、清空顺序与计数基线。</para>
    ///     <para>Checks pause and flush order and counter baselines.</para>
    /// </summary>
    [Test]
    public async Task DiscardFollowsPauseFlushOrderAndResetsBaselines()
    {
        var native = new FakeAAudioNative { CapacityFrames = 64 };
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native, timeoutMs: 5000);
        var format = new AudioFormat(48000, 1, AudioSampleFormat.Float32);
        await output.OpenAsync(1, format);
        using var initial = CreateBlock(1, format, 10);
        Assert.That(output.TryWrite(initial).AcceptedFrames, Is.EqualTo(10));
        output.Start(1);
        long deadline = Environment.TickCount64 + 2000;
        while (native.WrittenSamples.Length < 64 && Environment.TickCount64 < deadline) Thread.Sleep(1);
        AudioPositionSnapshot before = output.GetPositionSnapshot(1);
        Assert.That(before.Reliability, Is.EqualTo(AudioClockReliability.CalibratedEstimate));
        Assert.That(before.EstimatedLatency, Is.EqualTo(TimeSpan.FromTicks(13_334)));
        Assert.That(before.DownstreamLatencyDeducted, Is.False);
        Assert.That(before.Source, Is.EqualTo(AAudioPositionMath.FramesEstimateSource));
        Assert.That(before.UnderrunFrames, Is.GreaterThan(0));

        using var pending = CreateBlock(1, format, 40);
        Assert.That(output.TryWrite(pending).AcceptedFrames, Is.EqualTo(40));
        output.Discard(1);
        List<string> calls = native.Calls;
        int pause = calls.IndexOf("requestPause");
        int firstWait = calls.IndexOf("waitForStateChange", pause + 1);
        int flush = calls.IndexOf("requestFlush");
        int secondWait = calls.IndexOf("waitForStateChange", flush + 1);
        Assert.That(pause, Is.GreaterThanOrEqualTo(0));
        Assert.That(firstWait, Is.EqualTo(pause + 1));
        Assert.That(flush, Is.EqualTo(firstWait + 1));
        Assert.That(secondWait, Is.EqualTo(flush + 1));
        Assert.That(calls.IndexOf("requestStop"), Is.EqualTo(-1));

        AudioPositionSnapshot after = output.GetPositionSnapshot(1);
        Assert.That(after.Position, Is.EqualTo(0));
        Assert.That(after.UnderrunFrames, Is.EqualTo(0));
        await WriteAndDrainAsync(output, format, 20);
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证关闭超时后仍保留所有权。</para>
    ///     <para>Checks retained ownership after close timeout.</para>
    /// </summary>
    [Test]
    public async Task CloseTimeoutRetainsResourcesUntilWorkerExits()
    {
        using var gate = new ManualResetEventSlim(false);
        var native = new FakeAAudioNative { CloseGate = gate };
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native, timeoutMs: 60);
        await output.OpenAsync(1, new AudioFormat(48000, 1, AudioSampleFormat.Float32));
        Assert.That(async () => await output.CloseAsync(1), Throws.TypeOf<TimeoutException>());
        Assert.That(native.CloseCalls, Is.EqualTo(1));
        Assert.That(() => output.OpenAsync(2, native.Format), Throws.InvalidOperationException);
        gate.Set();
        await output.CloseAsync(1);
        Assert.That(native.CloseCalls, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证策略无分配地调整实际样本与静音。</para>
    ///     <para>Checks allocation-free policy updates and output samples including mute.</para>
    /// </summary>
    [Test]
    public async Task DuckingApplyToModulatesActualOutputPcmGain()
    {
        var native = new FakeAAudioNative { CapacityFrames = 256 };
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native, timeoutMs: 5000);
        var format = new AudioFormat(48000, 1, AudioSampleFormat.Float32);
        await output.OpenAsync(1, format);
        var policy = new AndroidAudioSessionPolicy();
        policy.SetPlayIntent(true);

        policy.ApplyTo(output);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) policy.ApplyTo(output);
        long delta = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.That(delta, Is.Zero);
        await WriteAndDrainAsync(output, format, 600);
        Assert.That(TailAverage(native.WrittenSamples, 600, 50), Is.EqualTo(1.0f).Within(0.01f));

        policy.OnFocusChange(AndroidAudioFocusState.TransientLossCanDuck);
        policy.ApplyTo(output);
        await WriteAndDrainAsync(output, format, 600);
        Assert.That(TailAverage(native.WrittenSamples, 1200, 50), Is.EqualTo(0.2f).Within(0.01f));

        policy.OnFocusChange(AndroidAudioFocusState.Granted);
        policy.ApplyTo(output);
        await WriteAndDrainAsync(output, format, 600);
        Assert.That(TailAverage(native.WrittenSamples, 1800, 50), Is.EqualTo(1.0f).Within(0.01f));
        policy.SetPlayIntent(false);
        policy.ApplyTo(output);
        await WriteAndDrainAsync(output, format, 600);
        Assert.That(TailAverage(native.WrittenSamples, 2400, 50), Is.Zero);
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证单次等待超时后继续确认暂停。</para>
    ///     <para>Checks pause confirmation after a wait slice timeout.</para>
    /// </summary>
    [Test]
    public async Task PauseRetriesSliceTimeoutAndConfirmsPaused()
    {
        var native = new FakeAAudioNative { WaitTimeouts = 1, WriteLimit = 0 };
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            output.Start(1);
            output.Pause(1);
            Assert.That(native.State(1), Is.EqualTo(6));
            Assert.That(native.Calls.TakeLast(3), Is.EqualTo(new[] { "requestPause", "waitForStateChange", "waitForStateChange" }));
            output.Discard(1);
            Assert.That(native.State(1), Is.EqualTo(8));
            Assert.That(native.Calls.Count(call => call == "requestPause"), Is.EqualTo(1));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>验证原生查询先于单调采时。</para>
    ///     <para>Checks native queries precede clock sampling.</para>
    /// </summary>
    [Test]
    public async Task PositionSnapshotQueriesNativeBeforeMonotonicClock()
    {
        var native = new FakeAAudioNative();
        var output = new AAudioOutput(new SystemPlaybackClock(), native: native);
        await output.OpenAsync(1, new AudioFormat(48000, 1, AudioSampleFormat.Float32));
        output.GetPositionSnapshot(1);
        List<string> calls = native.Calls;
        Assert.That(calls.FindLastIndex(call => call == "getFramesRead"),
                    Is.LessThan(calls.FindLastIndex(call => call == "monotonicNanos")));
        Assert.That(calls.FindLastIndex(call => call == "getTimestamp"),
                    Is.LessThan(calls.FindLastIndex(call => call == "monotonicNanos")));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证有效设备时间戳优先。</para>
    ///     <para>Checks preference for valid device timestamps.</para>
    /// </summary>
    [Test]
    public void AAudioPositionMathUsesDeviceTimestampWhenMonotonicAgeIsValid()
    {
        var snapshot = AAudioPositionMath.Sample(3, 48000, 1_000_000_000L, 52000,
                                                 1_000_000_500L, 500, 48000, 7, 960);
        Assert.That(snapshot.DeviceGeneration, Is.EqualTo(3));
        Assert.That(snapshot.Position, Is.EqualTo(48000));
        Assert.That(snapshot.Frequency, Is.EqualTo(48000));
        Assert.That(snapshot.SampledAtClockTicks, Is.EqualTo(495));
        Assert.That(snapshot.IsValid, Is.True);
        Assert.That(snapshot.Reliability, Is.EqualTo(AudioClockReliability.DeviceTimestamp));
        Assert.That(snapshot.Source, Is.EqualTo(AAudioPositionMath.TimestampSource));
        Assert.That(snapshot.DownstreamLatencyDeducted, Is.True);
        Assert.That(snapshot.UnderrunFrames, Is.EqualTo(7));
    }

    /// <summary>
    ///     <para>验证流容量对应的缓冲误差估计。</para>
    ///     <para>Checks buffer error estimates from stream capacity.</para>
    /// </summary>
    [TestCase(0L, 500L)]
    [TestCase(1_000_000_600L, 500L)]
    [TestCase(900_000_000L, 500L)]
    public void AAudioPositionMathBoundsFramesReadEstimateByStreamCapacity(long timestampNanos, long nowClockTicks)
    {
        var snapshot = AAudioPositionMath.Sample(2, -1, timestampNanos, 9600,
                                                 1_000_000_500L, nowClockTicks, 48000, 2, 960);
        Assert.That(snapshot.Position, Is.EqualTo(9600));
        Assert.That(snapshot.SampledAtClockTicks, Is.EqualTo(nowClockTicks));
        Assert.That(snapshot.IsValid, Is.True);
        Assert.That(snapshot.Reliability, Is.EqualTo(AudioClockReliability.CalibratedEstimate));
        Assert.That(snapshot.Source, Is.EqualTo(AAudioPositionMath.FramesEstimateSource));
        Assert.That(snapshot.EstimatedLatency, Is.EqualTo(TimeSpan.FromMilliseconds(20)));
        Assert.That(snapshot.DownstreamLatencyDeducted, Is.False);
    }

    /// <summary>
    ///     <para>验证无可靠依据时禁用估计。</para>
    ///     <para>Checks unavailable estimates for invalid inputs.</para>
    /// </summary>
    [TestCase(-1, 48000, 960)]
    [TestCase(9600, 0, 960)]
    [TestCase(9600, 48000, 0)]
    public void AAudioPositionMathMarksUnavailableWhenClockOrBoundInvalid(long framesRead, int sampleRate, int capacity)
    {
        var snapshot = AAudioPositionMath.Sample(1, -1, 0, framesRead,
                                                 1_000_000_500L, 500, sampleRate, 0, capacity);
        Assert.That(snapshot.IsValid, Is.False);
        Assert.That(snapshot.Reliability, Is.EqualTo(AudioClockReliability.Unavailable));
    }

    /// <summary>
    ///     <para>验证独立数值的错误分类。</para>
    ///     <para>Checks error classification against literal values.</para>
    /// </summary>
    [TestCase(0, AAudioFailureKind.None)]
    [TestCase(-899, AAudioFailureKind.DeviceDisconnected)]
    [TestCase(-898, AAudioFailureKind.Other)]
    [TestCase(-896, AAudioFailureKind.Transient)]
    [TestCase(-895, AAudioFailureKind.Other)]
    [TestCase(-894, AAudioFailureKind.Other)]
    [TestCase(-892, AAudioFailureKind.DeviceUnavailable)]
    [TestCase(-890, AAudioFailureKind.Other)]
    [TestCase(-889, AAudioFailureKind.DeviceUnavailable)]
    [TestCase(-888, AAudioFailureKind.DeviceUnavailable)]
    [TestCase(-887, AAudioFailureKind.Other)]
    [TestCase(-886, AAudioFailureKind.Other)]
    [TestCase(-885, AAudioFailureKind.Transient)]
    [TestCase(-884, AAudioFailureKind.Transient)]
    [TestCase(-883, AAudioFailureKind.FormatMismatch)]
    [TestCase(-882, AAudioFailureKind.FormatMismatch)]
    [TestCase(-881, AAudioFailureKind.DeviceUnavailable)]
    [TestCase(-880, AAudioFailureKind.FormatMismatch)]
    public void AAudioErrorsClassifiesLiteralNdkResultCodes(int result, AAudioFailureKind expected)
    {
        Assert.That(AAudioErrors.Classify(result), Is.EqualTo(expected));
        Assert.That(AAudioErrors.IsRecoverable(result),
                    Is.EqualTo(expected is AAudioFailureKind.DeviceDisconnected or AAudioFailureKind.DeviceUnavailable
                                         or AAudioFailureKind.Transient));
        Assert.That(AAudioErrors.Describe(result), Does.Contain(expected.ToString()));
    }

    /// <summary>
    ///     <para>核对原生常量字面量。</para>
    ///     <para>Checks literal native constants.</para>
    /// </summary>
    [Test]
    public void AAudioErrorsMatchLiteralNdkConstants()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AAudioErrors.ErrorBase, Is.EqualTo(-900));
            Assert.That(AAudioErrors.Disconnected, Is.EqualTo(-899));
            Assert.That(AAudioErrors.IllegalArgument, Is.EqualTo(-898));
            Assert.That(AAudioErrors.Internal, Is.EqualTo(-896));
            Assert.That(AAudioErrors.InvalidState, Is.EqualTo(-895));
            Assert.That(AAudioErrors.InvalidHandle, Is.EqualTo(-892));
            Assert.That(AAudioErrors.Unimplemented, Is.EqualTo(-890));
            Assert.That(AAudioErrors.Unavailable, Is.EqualTo(-889));
            Assert.That(AAudioErrors.NoFreeHandles, Is.EqualTo(-888));
            Assert.That(AAudioErrors.NoMemory, Is.EqualTo(-887));
            Assert.That(AAudioErrors.Null, Is.EqualTo(-886));
            Assert.That(AAudioErrors.Timeout, Is.EqualTo(-885));
            Assert.That(AAudioErrors.WouldBlock, Is.EqualTo(-884));
            Assert.That(AAudioErrors.InvalidFormat, Is.EqualTo(-883));
            Assert.That(AAudioErrors.OutOfRange, Is.EqualTo(-882));
            Assert.That(AAudioErrors.NoService, Is.EqualTo(-881));
            Assert.That(AAudioErrors.InvalidRate, Is.EqualTo(-880));
        });
    }

    /// <summary>
    ///     <para>验证非安卓宿主拒绝打开。</para>
    ///     <para>Checks rejection on non-Android hosts.</para>
    /// </summary>
    [Test]
    public async Task AAudioOutputRejectsNonAndroidOpenWithoutLoadingNativeLibrary()
    {
        if (OperatingSystem.IsAndroid()) Assert.Ignore("Native AAudio check applies to offline non-Android hosts.");
        var output = new AAudioOutput(new SystemPlaybackClock());
        var format = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        Assert.That(AAudioInterop.IsSupported, Is.False);
        Assert.That(async () => await output.OpenAsync(1, format),
                    Throws.TypeOf<PlatformNotSupportedException>());
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证 Android 11 AAudio 返回陈旧设备时间戳（超过 80 ms）时自动回退到帧计数校准估计，不触发 100 ms 时钟超时。</para>
    ///     <para>Verifies stale AAudio device timestamps (&gt; 80 ms old) fall back to frame-count estimates instead of tripping the 100 ms audio clock timeout.</para>
    /// </summary>
    [Test]
    public void StaleDeviceTimestampBeyondAgeLimit_FallsBackToFramesEstimateWithoutClockTimeout()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);

        // 模拟 t=200 ms 时 AAudioStream_getTimestamp 返回 150 ms 前的旧时间戳（age=150 ms > 80 ms）
        time.Set(200 * TimeSpan.TicksPerMillisecond);
        long nowNanos = 2_000_000_000L;
        long staleTimestampNanos = nowNanos - 150_000_000L;
        AudioPositionSnapshot sample = AAudioPositionMath.Sample(
            generation: 1,
            timestampFrames: 2400,
            timestampNanos: staleTimestampNanos,
            framesRead: 9600,
            nowMonotonicNanos: nowNanos,
            nowClockTicks: time.Now,
            sampleRate: 48000,
            underruns: 0,
            capacityFrames: 4800);

        Assert.That(sample.Reliability, Is.EqualTo(AudioClockReliability.CalibratedEstimate));
        Assert.That(sample.Source, Is.EqualTo(AAudioPositionMath.FramesEstimateSource));
        Assert.That(sample.SampledAtClockTicks, Is.EqualTo(time.Now));

        // 新鲜设备时间戳（age=15 ms <= 80 ms）仍正常采用 DeviceTimestamp
        AudioPositionSnapshot fresh = AAudioPositionMath.Sample(
            generation: 1,
            timestampFrames: 8880,
            timestampNanos: nowNanos - 15_000_000L,
            framesRead: 9600,
            nowMonotonicNanos: nowNanos,
            nowClockTicks: time.Now,
            sampleRate: 48000,
            underruns: 0,
            capacityFrames: 4800);

        Assert.That(fresh.Reliability, Is.EqualTo(AudioClockReliability.DeviceTimestamp));
        Assert.That(fresh.Source, Is.EqualTo(AAudioPositionMath.TimestampSource));
        Assert.That(fresh.SampledAtClockTicks, Is.EqualTo(time.Now - 15 * TimeSpan.TicksPerMillisecond));

        // 验证陈旧时间戳回退样本可被默认 100 ms 时钟正常采纳（先以 t=200 ms 建锚再推进 20 ms）
        clock.Reanchor(new(1, 48000, 0, 48000, 0, TimeSpan.TicksPerSecond));
        time.Advance(20 * TimeSpan.TicksPerMillisecond);
        AudioPositionSnapshot fallbackAt220 = AAudioPositionMath.Sample(
            1, 2400, nowNanos - 150_000_000L, 10560, nowNanos, time.Now, 48000, 0, 4800);
        Assert.That(clock.Update(fallbackAt220, running: true), Is.True);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.Running));
    }

    /// <summary>
    ///     <para>验证配置 AudioClockTimeoutTicks=1000 ms 时可安全越过 400 ms 渲染冷启动停顿，同时超过 1000 ms 的真实卡死仍准确触发 TimedOut。</para>
    ///     <para>Verifies AudioClockTimeoutTicks=1000 ms survives a 400 ms render cold-start stall while still catching a true &gt; 1000 ms hang with TimedOut.</para>
    /// </summary>
    [Test]
    public async Task ConfiguredAudioClockTimeout_SurvivesColdStartStall_AndStillCatchesTrueHang()
    {
        var native = new FakeAAudioNative { CapacityFrames = 4800, WriteCeiling = 0 };
        var time = new ManualPlaybackClock();
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        var source = new PlaybackFakeSource(
            new PlaybackFrameTracker(),
            PlaybackSourceStep.Frame(PlaybackTimingSamples.Ms(0, 40)),
            PlaybackSourceStep.Frame(PlaybackTimingSamples.Ms(40, 40)),
            PlaybackSourceStep.End);
        var options = new PlaybackCoreOptions { AudioClockTimeoutTicks = TimeSpan.FromMilliseconds(1000).Ticks };
        await using var coordinator = new AudioPlaybackCoordinator<PlaybackTestFrame>(
            output, 1, native.Format, source, new PlaybackSubmitterScript(), time, 0, options);
        PlaybackTestWait.WaitForProducer(coordinator.Video, 2);

        using var block = CreateBlock(1, native.Format, 48000);
        Assert.That(coordinator.TryWrite(block), Is.EqualTo(9600));
        time.Set(10 * TimeSpan.TicksPerMillisecond);
        native.SetPosition(10, 480, -1);
        coordinator.Tick();
        Assert.That(coordinator.ClockState, Is.EqualTo(AudioClockState.Running));

        // 模拟 Adreno 640 / Skia 首帧冷启动阻塞 UI 线程 400 ms：采样间隔 < 1000 ms，恢复正常推进
        time.Set(410 * TimeSpan.TicksPerMillisecond);
        native.SetPosition(410, 4800, -1);
        coordinator.Tick();
        Assert.That(coordinator.ClockState, Is.EqualTo(AudioClockState.Running));
        Assert.That(output.LastPositionSnapshot.IsValid, Is.True);

        // 超过 1000 ms 的真实卡死仍准确触发 TimedOut
        time.Set(1510 * TimeSpan.TicksPerMillisecond);
        native.SetPosition(1510, 9600, -1);
        InvalidOperationException? fault = Assert.Throws<InvalidOperationException>(() => coordinator.Tick());
        Assert.That(fault!.Message, Does.Contain("TimedOut"));
    }

    /// <summary>
    ///     <para>验证大容量共享流（200 ms / 9600 帧）仅预缓冲 80 ms + 零散尾块时按小节拍消费，零假欠载且全部内容帧准确提交。</para>
    ///     <para>Verifies a large-capacity stream (200 ms / 9600 frames) with 80 ms prebuffer plus a partial tail pumps in bounded chunks with zero false underruns.</para>
    /// </summary>
    [Test]
    public async Task LargeCapacityStream_With80MsPrebuffer_PumpsChunkedWithZeroFalseUnderruns()
    {
        var native = new FakeAAudioNative { CapacityFrames = 9600, WriteCeiling = 4000 };
        var time = new ManualPlaybackClock();
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            using var prebuffer = CreateBlock(1, native.Format, 3840);
            using var partialTail = CreateBlock(1, native.Format, 320);
            Assert.That(output.TryWrite(prebuffer).AcceptedFrames, Is.EqualTo(3840));
            Assert.That(output.TryWrite(partialTail).AcceptedFrames, Is.EqualTo(320));

            // 先在非排空期启动消费 4000 帧（4×960 + 部分 320 帧，留 160 帧在 _pendingFrames），验证零假欠载
            output.Start(1);
            Assert.That(SpinWait.SpinUntil(() => output.ConsumedFrames == 4000, 2000), Is.True);
            Assert.That(output.UnderrunFrames, Is.Zero);
            Assert.That(output.SubmittedFrames, Is.EqualTo(4000));

            Task drain = output.DrainAsync(1);
            native.WriteCeiling = int.MaxValue;
            await drain.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(output.UnderrunFrames, Is.Zero);
            Assert.That(output.ConsumedFrames, Is.EqualTo(4160));
            Assert.That(output.SubmittedFrames, Is.EqualTo(4160));
            Assert.That(output.PauseCount, Is.Zero);
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>验证非排空期环缓冲真正为空时产生不超过 20 ms 的有界补零欠载，而非整条流容量补零。</para>
    ///     <para>Verifies an actually empty ring buffer during non-draining playback zero-fills a bounded &lt;= 20 ms burst rather than full stream capacity.</para>
    /// </summary>
    [Test]
    public async Task EmptyRingDuringPlayback_GeneratesBoundedUnderrunBurst()
    {
        var native = new FakeAAudioNative { CapacityFrames = 9600, WriteCeiling = 480 };
        var time = new ManualPlaybackClock();
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            output.Start(1);
            Assert.That(SpinWait.SpinUntil(() => output.SubmittedFrames >= 480, 2000), Is.True);
            output.Pause(1);

            Assert.That(output.SubmittedFrames, Is.EqualTo(480));
            Assert.That(output.ConsumedFrames, Is.Zero);
            Assert.That(output.UnderrunFrames, Is.GreaterThanOrEqualTo(480));
            Assert.That(output.UnderrunFrames, Is.LessThan(9600));
            Assert.That(output.PauseCount, Is.EqualTo(1));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>验证 80 ms 预缓冲被高速写入 AAudio 内部缓冲后，只要 bufferedInDevice &gt; 0（即便小于单个 chunk）就不补零；播放头追平至 0 才触发有界真欠载。</para>
    ///     <para>Verifies zero false underruns while device buffer still holds any audio (even &lt;= one chunk), triggering bounded underrun only once the head catches up to 0.</para>
    /// </summary>
    [Test]
    public async Task DeviceBufferedAudio_WhenRingEmpty_AvoidsFalseUnderrunUntilHeadCatchesUp()
    {
        var native = new FakeAAudioNative { CapacityFrames = 9600, HoldFramesRead = true };
        var time = new ManualPlaybackClock();
        var output = new AAudioOutput(time, native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            using var prebuffer = CreateBlock(1, native.Format, 3840);
            Assert.That(output.TryWrite(prebuffer).AcceptedFrames, Is.EqualTo(3840));
            output.Start(1);

            // 确认工作线程已进入空环缓冲冷分支并观测到设备内缓冲，且保持零假欠载
            Assert.That(SpinWait.SpinUntil(() => output.MaxBufferedInDeviceFrames > 0, 2000), Is.True);
            await Task.Delay(20);
            Assert.That(output.UnderrunFrames, Is.Zero);
            Assert.That(output.SubmittedFrames, Is.EqualTo(3840));
            Assert.That(output.PauseCount, Is.Zero);

            // 即使剩余设备缓冲降到 100 帧（<= chunk），只要仍 > 0 也不提前补零
            native.SetPosition(78, 3740, -1);
            await Task.Delay(20);
            Assert.That(output.UnderrunFrames, Is.Zero);

            // 模拟硬件播放头完全追平写入头（bufferedInDevice == 0）且环缓冲仍空，触发有界真欠载补零
            native.SetPosition(80, 3840, -1);
            Assert.That(SpinWait.SpinUntil(() => output.UnderrunFrames >= output.PumpChunkFrames, 2000), Is.True);
            output.Pause(1);
            Assert.That(output.UnderrunFrames, Is.LessThan(9600));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>验证 40 ms 级小容量流（1924 帧）按 burst 优先并受限于流容量的 1/4 与 10 ms。</para>
    ///     <para>Verifies small 40 ms streams (1924 frames) prefer burst and cap PumpChunkFrames to both capacity/4 and 10 ms.</para>
    /// </summary>
    [TestCase(192, 192)]
    [TestCase(0, 480)]
    public async Task SmallCapacityStream_CapsPumpChunkToQuarterCapacityAnd10Ms(int burst, int expectedChunk)
    {
        var native = new FakeAAudioNative { CapacityFrames = 1924, BurstFrames = burst };
        var output = new AAudioOutput(new ManualPlaybackClock(), native: native);
        await output.OpenAsync(1, native.Format);
        try
        {
            Assert.That(output.StreamCapacityFrames, Is.EqualTo(1924));
            Assert.That(output.BurstFrames, Is.EqualTo(burst));
            Assert.That(output.PumpChunkFrames, Is.EqualTo(expectedChunk));
            Assert.That(output.PumpChunkFrames, Is.LessThanOrEqualTo(1924 / 4));
            Assert.That(output.PumpChunkFrames, Is.LessThanOrEqualTo(480));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>生成单位幅度浮点样本。</para>
    ///     <para>Creates unit amplitude floating point samples.</para>
    /// </summary>
    private static AudioBlock CreateBlock(long generation, AudioFormat format, int frames)
    {
        byte[] bytes = new byte[frames * format.BytesPerFrame];
        float[] samples = new float[frames * format.Channels];
        Array.Fill(samples, 1.0f);
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return new AudioBlock(generation, default, format, bytes);
    }

    /// <summary>
    ///     <para>写入样本并等待工作线程排空。</para>
    ///     <para>Writes samples and waits for worker drain.</para>
    /// </summary>
    private static async Task WriteAndDrainAsync(AAudioOutput output, AudioFormat format, int frames)
    {
        using var block = CreateBlock(1, format, frames);
        Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(frames));
        Task drain = output.DrainAsync(1);
        output.Start(1);
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    ///     <para>计算尾部平均幅度。</para>
    ///     <para>Computes mean tail amplitude.</para>
    /// </summary>
    private static float TailAverage(float[] samples, int total, int tail)
    {
        float sum = 0;
        for (int i = total - tail; i < total; i++) sum += samples[i];
        return sum / tail;
    }

    /// <summary>
    ///     <para>驱动 AAudioOutput 工作线程的托管原生替身，完全不加载 libaaudio.so。</para>
    ///     <para>Managed native double driving the AAudioOutput worker thread without loading libaaudio.so.</para>
    /// </summary>
    private sealed class FakeAAudioNative : IAAudioNative
    {
        private readonly object _sync = new();
        private readonly List<string> _calls = [];
        private readonly List<float> _written = [];
        private int _state = 4;
        private int _pendingState = 4;
        private long _monotonicNanos = 1_000_000_000;
        private long _framesRead;
        private long _timestamp = -1;
        private int _writeCeiling = int.MaxValue;

        /// <summary>
        ///     <para>限制累计可写帧数以模拟设备背压。</para>
        ///     <para>Limits cumulative writes to simulate device backpressure.</para>
        /// </summary>
        internal int WriteCeiling
        {
            get => Volatile.Read(ref _writeCeiling);
            set => Volatile.Write(ref _writeCeiling, value);
        }

        /// <summary>
        ///     <para>设置读头和设备时间戳，负值表示时间戳不可用。</para>
        ///     <para>Sets the read head and timestamp, with negative values indicating unavailable timestamps.</para>
        /// </summary>
        internal void SetPosition(int milliseconds, long read, long timestamp)
        {
            lock (_sync)
            {
                _monotonicNanos = 1_000_000_000 + milliseconds * 1_000_000L;
                _framesRead = read;
                _timestamp = timestamp;
            }
        }

        /// <summary>
        ///     <para>模拟容量帧数。</para>
        ///     <para>Simulated capacity in frames.</para>
        /// </summary>
        internal int CapacityFrames { get; set; } = 256;
        /// <summary>
        ///     <para>模拟硬件突发帧数，0 表示未报告。</para>
        ///     <para>Simulated hardware burst size in frames, or 0 when unspecified.</para>
        /// </summary>
        internal int BurstFrames { get; set; }
        /// <summary>
        ///     <para>单次写入上限。</para>
        ///     <para>Maximum frames per write.</para>
        /// </summary>
        internal int WriteLimit { get; set; } = int.MaxValue;
        /// <summary>
        ///     <para>剩余等待超时次数。</para>
        ///     <para>Remaining wait timeouts.</para>
        /// </summary>
        internal int WaitTimeouts { get; set; }

        /// <summary>
        ///     <para>为真时 Write 不自动推进 FramesRead，用于模拟 AAudio 底层缓冲暂存未播放帧。</para>
        ///     <para>When true, Write does not auto-advance FramesRead to simulate audio buffered inside AAudio.</para>
        /// </summary>
        internal bool HoldFramesRead { get; set; }
        /// <summary>
        ///     <para>剩余零写次数。</para>
        ///     <para>Remaining zero writes.</para>
        /// </summary>
        internal int ZeroWrites { get; set; }
        /// <summary>
        ///     <para>控制关闭返回时机。</para>
        ///     <para>Controls when close returns.</para>
        /// </summary>
        internal ManualResetEventSlim? CloseGate { get; set; }
        /// <summary>
        ///     <para>模拟流格式。</para>
        ///     <para>Simulated stream format.</para>
        /// </summary>
        internal AudioFormat Format { get; private set; } = new(48000, 1, AudioSampleFormat.Float32);

        /// <summary>
        ///     <para>获取调用记录副本。</para>
        ///     <para>Gets a copy of the call log.</para>
        /// </summary>
        internal List<string> Calls
        {
            get { lock (_sync) return [.. _calls]; }
        }

        /// <summary>
        ///     <para>获取写出样本副本。</para>
        ///     <para>Gets a copy of submitted samples.</para>
        /// </summary>
        internal float[] WrittenSamples
        {
            get { lock (_sync) return _written.ToArray(); }
        }

        /// <summary>
        ///     <para>获取关闭调用次数。</para>
        ///     <para>Gets the close call count.</para>
        /// </summary>
        internal int CloseCalls
        {
            get { lock (_sync) return _calls.FindAll(call => call == "close").Count; }
        }

        /// <summary>
        ///     <para>打开共享输出流并返回句柄。</para>
        ///     <para>Opens a shared output stream and returns its handle.</para>
        /// </summary>
        public nint OpenStream(AudioFormat requested)
        {
            lock (_sync)
            {
                Format = requested;
                _state = 2;
                _pendingState = 2;
                _framesRead = 0;
                _calls.Add("openStream");
                return 1;
            }
        }

        /// <summary>
        ///     <para>读取流容量帧数。</para>
        ///     <para>Reads the stream capacity in frames.</para>
        /// </summary>
        public int Capacity(nint stream) => CapacityFrames;

        /// <summary>
        ///     <para>读取模拟硬件突发帧数。</para>
        ///     <para>Reads simulated hardware burst frames.</para>
        /// </summary>
        public int FramesPerBurst(nint stream) => BurstFrames;

        /// <summary>
        ///     <para>写出交错 PCM，返回写出帧数或负错误码。</para>
        ///     <para>Writes interleaved PCM, returning frames written or a negative error code.</para>
        /// </summary>
        public int Write(nint stream, nint pinnedBuffer, int frames, long timeoutNanos)
        {
            lock (_sync)
            {
                _calls.Add("write");
                if (ZeroWrites > 0) { ZeroWrites--; return 0; }
                int writtenFrames = Format.Channels > 0 ? _written.Count / Format.Channels : (int)_framesRead;
                int count = (int)Math.Min(Math.Min(frames, WriteLimit), Math.Max(0, WriteCeiling - writtenFrames));
                if (count == 0) return 0;
                if (Format.SampleFormat == AudioSampleFormat.Float32)
                {
                    float[] samples = new float[count * Format.Channels];
                    Marshal.Copy(pinnedBuffer, samples, 0, samples.Length);
                    _written.AddRange(samples);
                }
                if (!HoldFramesRead) _framesRead += count;
                _monotonicNanos += count * 1_000_000_000L / Format.SampleRate;
                return count;
            }
        }

        /// <summary>
        ///     <para>读取单调时间戳及对应帧位置。</para>
        ///     <para>Reads a monotonic timestamp and its corresponding frame position.</para>
        /// </summary>
        public bool TryGetTimestamp(nint stream, out long framePosition, out long timeNanos)
        {
            lock (_sync)
            {
                _calls.Add("getTimestamp");
                framePosition = _timestamp;
                timeNanos = _monotonicNanos;
                return framePosition >= 0;
            }
        }

        /// <summary>
        ///     <para>读取累计消费帧数。</para>
        ///     <para>Reads cumulative frames consumed.</para>
        /// </summary>
        public long FramesRead(nint stream)
        {
            lock (_sync) _calls.Add("getFramesRead");
            return Volatile.Read(ref _framesRead);
        }

        /// <summary>
        ///     <para>读取 CLOCK_MONOTONIC 纳秒读数。</para>
        ///     <para>Reads CLOCK_MONOTONIC in nanoseconds.</para>
        /// </summary>
        public long MonotonicNanos()
        {
            lock (_sync) _calls.Add("monotonicNanos");
            return Volatile.Read(ref _monotonicNanos);
        }

        /// <summary>
        ///     <para>读取当前流状态。</para>
        ///     <para>Reads the current stream state.</para>
        /// </summary>
        public int State(nint stream)
        {
            lock (_sync) return _state;
        }

        /// <summary>
        ///     <para>请求启动。</para>
        ///     <para>Requests start.</para>
        /// </summary>
        public int Start(nint stream)
        {
            lock (_sync)
            {
                _calls.Add("requestStart");
                _state = 4;
                _pendingState = 4;
                return AAudioErrors.Ok;
            }
        }

        /// <summary>
        ///     <para>请求暂停。</para>
        ///     <para>Requests pause.</para>
        /// </summary>
        public int Pause(nint stream)
        {
            lock (_sync)
            {
                _calls.Add("requestPause");
                _state = 5;
                _pendingState = AAudioErrors.StatePaused;
                return AAudioErrors.Ok;
            }
        }

        /// <summary>
        ///     <para>请求停止。</para>
        ///     <para>Requests stop.</para>
        /// </summary>
        public int Stop(nint stream)
        {
            lock (_sync)
            {
                _calls.Add("requestStop");
                _state = 9;
                _pendingState = AAudioErrors.StateStopped;
                return AAudioErrors.Ok;
            }
        }

        /// <summary>
        ///     <para>请求清空队列。</para>
        ///     <para>Requests flush.</para>
        /// </summary>
        public int Flush(nint stream)
        {
            lock (_sync)
            {
                if (_state != 6) return -895;
                _calls.Add("requestFlush");
                _state = 7;
                _pendingState = AAudioErrors.StateFlushed;
                return AAudioErrors.Ok;
            }
        }

        /// <summary>
        ///     <para>有界等待流状态离开输入状态。</para>
        ///     <para>Waits with a bound for the stream state to leave the input state.</para>
        /// </summary>
        public int WaitForStateChange(nint stream, int inputState, out int nextState, long timeoutNanos)
        {
            lock (_sync)
            {
                _calls.Add("waitForStateChange");
                if (WaitTimeouts > 0)
                {
                    WaitTimeouts--;
                    nextState = _state;
                    return -885;
                }
                nextState = _state == inputState ? _pendingState : _state;
                _state = nextState;
                return AAudioErrors.Ok;
            }
        }

        /// <summary>
        ///     <para>关闭流句柄。</para>
        ///     <para>Closes the stream handle.</para>
        /// </summary>
        public int Close(nint stream)
        {
            ManualResetEventSlim? gate;
            lock (_sync)
            {
                _calls.Add("close");
                gate = CloseGate;
            }
            gate?.Wait(2000);
            return AAudioErrors.Ok;
        }
    }
}
