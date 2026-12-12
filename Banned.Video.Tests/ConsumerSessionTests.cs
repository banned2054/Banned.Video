using Banned.Video.Avalonia.Models;
using Banned.Video.Consumer.Presentation.Controls;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证独立消费页的异步排空、附着次序和计数边界。</para>
///     <para>Checks asynchronous drains, attachment order and counter boundaries in the independent consumer.</para>
/// </summary>
[TestFixture]
public sealed class ConsumerSessionTests
{
    /// <summary>
    ///     <para>桌面首次通过就退出，移动端继续提交至少六十帧并在暂停时排空。</para>
    ///     <para>Desktop exits at acceptance, while mobile submits at least sixty more frames and drains on pause.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task RunFrames_MobileKeepsPresentingAfterAcceptance(bool mobile)
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var evidence = new CompositionEvidence(default);
        var state = default(VideoPresentationDiagnostics) with { Generation = 1, Path = VideoPresentationPath.CpuReadback };
        int frames = 0, accepted = 0, clicks = 0;
        var samples = new List<int>();
        if (mobile)
        {
            Assert.That(session.UpdateActivity(attached: true), Is.False);
            Assert.That(session.UpdateActivity(foreground: true), Is.True);
        }

        var run = session.RunAsync(async token =>
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                Action? onReady = mobile ? () => { accepted++; samples.Add(frames); } : null;
                await ConsumerSession.RunFramesAsync(() => frames++, Observe, deadline, onReady);
                return true;
            }
            finally
            {
                await session.DrainAsync(engine, () => Task.CompletedTask, TimeSpan.FromSeconds(1));
            }
        }, TestContext.WriteLine);

        (long FramesDelivered, bool Passed) Observe()
        {
            state = state with { FramesDelivered = frames, ReadbackBytes = 256L * frames };
            var sample = evidence.Sample(state, true, () => ++clicks == 1);
            if (frames == 76)
            {
                samples.Add(frames);
                session.UpdateActivity(foreground: false);
            }
            return sample;
        }

        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(!mobile));
        Assert.That(samples, Is.EqualTo(mobile ? new[] { 16, 76 } : Array.Empty<int>()));
        Assert.That(accepted, Is.EqualTo(mobile ? 1 : 0));
        Assert.That(clicks, Is.EqualTo(1));
        Assert.That(evidence.Delivered, Is.EqualTo(mobile ? 76 : 16));
        Assert.That(frames, Is.EqualTo(evidence.Delivered));
        Assert.That(engine.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>每十帧换代时首轮仍须完整验收。通过后只要持续交付就不超时，停帧后换代也不能续期。</para>
    ///     <para>Ten-frame rebuilds cannot pass the initial check. After acceptance only actual deliveries renew the deadline.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task RunFrames_RebuildsRequireProgressAfterInitialAcceptance(bool completeFirst)
    {
        var evidence = new CompositionEvidence(default);
        var state = default(VideoPresentationDiagnostics) with { Path = VideoPresentationPath.CpuReadback };
        int ticks = 0, accepted = 0;
        using var deadline = new CancellationTokenSource(completeFirst ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1));
        var run = ConsumerSession.RunFramesAsync(() => ticks++, Observe, deadline, () => accepted++, TimeSpan.FromSeconds(1));

        (long FramesDelivered, bool Passed) Observe()
        {
            int frames = Math.Min(ticks, 56);
            int generation = completeFirst && ticks <= 16 ? 1 : 2 + (ticks - (completeFirst ? 17 : 1)) / 10;
            state = state with { Generation = generation, FramesDelivered = frames, ReadbackBytes = 256L * frames };
            return evidence.Sample(state, true, () => true);
        }

        await Assert.CatchAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(deadline.IsCancellationRequested, Is.True);
        Assert.That(accepted, Is.EqualTo(completeFirst ? 1 : 0));
        if (completeFirst) Assert.That(ticks, Is.GreaterThan(56));
        else Assert.That(ticks, Is.LessThan(56));
    }

    /// <summary>
    ///     <para>交付与分离同拍时保留累计进度，但不能用已分离的目标通过首次验收。</para>
    ///     <para>Preserves progress on a delivery followed by detachment without accepting the detached target.</para>
    /// </summary>
    [Test]
    public void Sample_DetachedDeliveryCannotCompleteInitialCheck()
    {
        var evidence = new CompositionEvidence(default);
        var state = default(VideoPresentationDiagnostics) with
        {
            Generation = 1, Path = VideoPresentationPath.CpuReadback, FramesDelivered = 8, ReadbackBytes = 2048
        };
        int clicks = 0;
        Func<bool> click = () => ++clicks > 0;
        Assert.That(evidence.Sample(state, true, click), Is.EqualTo((8L, false)));
        state = state with { Path = VideoPresentationPath.None, FramesDelivered = 16, ReadbackBytes = 4096 };
        Assert.That(evidence.Sample(state, false, click), Is.EqualTo((16L, false)));
        Assert.That(evidence.Delivered, Is.EqualTo(8));

        state = state with { Path = VideoPresentationPath.CpuReadback, Generation = 2 };
        Assert.That(evidence.Sample(state, true, click).Passed, Is.False);
        for (int i = 1; i <= 16; i++)
        {
            state = state with { FramesDelivered = 16 + i, ReadbackBytes = 4096 + 256 * i };
            Assert.That(evidence.Sample(state, true, click).Passed, Is.EqualTo(i == 16));
        }

        Assert.That(clicks, Is.EqualTo(2));
        Assert.That(evidence.ReadbackBytes, Is.EqualTo(4096));
    }

    /// <summary>
    ///     <para>多次缩放时仅在分离后观察到交付，仍应等到恢复。随后真正停帧必须超时。</para>
    ///     <para>Survives repeated resizes with deliveries observed only after detachment, then times out on a real stall.</para>
    /// </summary>
    [Test]
    public async Task RunFrames_DetachedDeliveriesRenewDeadlineUntilProgressStops()
    {
        var evidence = new CompositionEvidence(default);
        var state = default(VideoPresentationDiagnostics);
        int ticks = 0, accepted = 0, clicks = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = ConsumerSession.RunFramesAsync(() => ticks++, Observe, deadline, () => accepted++, TimeSpan.FromSeconds(1));

        (long FramesDelivered, bool Passed) Observe()
        {
            // 第 16 帧通过后，连续四次交付并分离，期间轮询只读到排空状态。重挂后再交付 16 帧。
            var (attached, generation, frames) = ticks switch
            {
                <= 16 => (true, 1, ticks),
                <= 56 => (false, 1 + (ticks - 17) / 10, 16 + (ticks - 16) / 10),
                _ => (true, 5, 20 + Math.Min(ticks - 57, 16))
            };
            state = state with
            {
                Path = attached ? VideoPresentationPath.CpuReadback : VideoPresentationPath.None,
                Generation = generation,
                FramesDelivered = frames,
                ReadbackBytes = 256L * frames
            };
            return evidence.Sample(state, attached, () => ++clicks > 0);
        }

        await Assert.CatchAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(deadline.IsCancellationRequested, Is.True);
        Assert.That(accepted, Is.EqualTo(1));
        Assert.That(clicks, Is.EqualTo(2));
        Assert.That(ticks, Is.GreaterThan(73));
        Assert.That(evidence.Delivered, Is.EqualTo(16));
    }

    /// <summary>
    ///     <para>覆盖恢复与附着的两种顺序，前后台切换或切页不得重复启动。</para>
    ///     <para>Covers both resume and attach orders without duplicate starts on foreground or page changes.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task UpdateActivity_RestartsOnlyWhenResumedAndAttached(bool pause)
    {
        var session = new ConsumerSession();
        Assert.That(session.UpdateActivity(foreground: true), Is.False);
        Assert.That(session.UpdateActivity(attached: true), Is.True);
        for (int i = 0; i < 20; i++)
        {
            var run = session.RunAsync(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return true;
            }, TestContext.WriteLine);
            Assert.That(session.UpdateActivity(foreground: true, attached: true), Is.False);
            Assert.That(run.IsCompleted, Is.False);
            Assert.That(session.UpdateActivity(foreground: !pause, attached: pause), Is.False);
            Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
            Assert.That(session.UpdateActivity(foreground: true, attached: true), Is.True);
        }
    }

    /// <summary>
    ///     <para>验收超时后，桌面须等迟到的排空结果才能退出。迟到的成功不能改写验收结果。</para>
    ///     <para>Desktop shutdown waits for late cleanup without turning a timed-out check into a pass.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task Desktop_WaitsForLateDrainBeforeShutdown(bool succeeds)
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        var exits = new List<(int Code, int Disposals)>();
        var desktop = session.RunDesktopAsync(async _ =>
        {
            await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
            return false;
        }, errors.Add, code => exits.Add((code, engine.DisposeCount)));

        Assert.That(desktop.IsCompleted, Is.False);
        Assert.That(exits, Is.Empty);
        session.Cancel();
        Assert.That(engine.DisposeCount, Is.Zero);
        if (succeeds) drain.SetResult();
        else drain.SetException(new IOException("late failure"));
        await desktop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(exits, Is.EqualTo(new[] { (1, succeeds ? 1 : 0) }));
        if (succeeds) Assert.That(errors, Is.Empty);
        else Assert.That(errors.Single(), Does.Contain("late failure"));
    }

    /// <summary>
    ///     <para>排空始终未完成时，桌面记录终止原因并失败退出，不能强制释放。</para>
    ///     <para>A stuck drain causes a logged desktop failure exit without forced disposal.</para>
    /// </summary>
    [Test]
    public async Task Desktop_StuckDrainExitsWithDiagnostic()
    {
        var session = new ConsumerSession(TimeSpan.FromMilliseconds(100));
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        var exits = new List<int>();
        var desktop = session.RunDesktopAsync(async _ =>
        {
            await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
            return false;
        }, errors.Add, exits.Add);

        await desktop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(exits, Is.EqualTo(new[] { 1 }));
        Assert.That(errors.Single(), Does.Contain("Desktop shutdown timed out"));
        Assert.That(engine.DisposeCount, Is.Zero);
        Assert.That(drain.Task.IsCompleted, Is.False);
    }

    /// <summary>
    ///     <para>移动页面等待前次验收或延迟释放时均须有界，超时后仅在原排空成功时恢复。</para>
    ///     <para>Mobile reattachment bounds both waits and may resume only once the original drain succeeds.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task Reattach_TimeoutReportsFailureWithoutTakingOwnership(bool previousRunActive)
    {
        var session = new ConsumerSession(TimeSpan.FromMilliseconds(100));
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        var statuses = new List<bool>();
        int starts = 0;
        var previous = session.RunAsync(async _ =>
        {
            if (previousRunActive)
                await session.DrainAsync(engine, () => drain.Task, TimeSpan.FromSeconds(5));
            else
                await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
            return false;
        }, errors.Add);
        if (!previousRunActive) await previous;
        session.Cancel();
        var next = session.RunAsync(_ => Task.FromResult(++starts > 0), errors.Add, statuses.Add);
        Assert.That(await next.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(errors.Single(), Does.Contain("Reattachment timed out"));
        Assert.That(statuses, Is.EqualTo(new[] { false }));
        Assert.That(starts, Is.Zero);
        Assert.That(engine.DisposeCount, Is.Zero);
        Assert.That(drain.Task.IsCompleted, Is.False);

        drain.SetResult();
        Assert.That(await previous, Is.False);
        Assert.That(await session.RunAsync(_ => Task.FromResult(++starts > 0), errors.Add, statuses.Add), Is.True);
        Assert.That(starts, Is.EqualTo(1));
        Assert.That(engine.DisposeCount, Is.EqualTo(1));
        Assert.That(statuses, Is.EqualTo(new[] { false, true }));
    }

    /// <summary>
    ///     <para>验收超时不能提前释放引擎。迟到的成功必须在重挂前完成唯一一次释放。</para>
    ///     <para>A test timeout cannot release the engine early. Late success disposes it exactly once before reattachment.</para>
    /// </summary>
    [Test]
    public async Task Drain_TimeoutKeepsOwnershipUntilLateSuccess()
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
        int disposedAtStart = -1;
        var next = session.RunAsync(_ =>
        {
            disposedAtStart = engine.DisposeCount;
            return Task.FromResult(true);
        }, TestContext.WriteLine);

        Assert.That(next.IsCompleted, Is.False);
        Assert.That(engine.DisposeCount, Is.Zero);
        drain.SetResult();
        Assert.That(await next.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(disposedAtStart, Is.EqualTo(1));
        Assert.That(engine.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>失败和取消都不能确认排空，重复附着不得再执行测试。</para>
    ///     <para>Neither failure nor cancellation confirms a drain, so repeated attachments may not run the test.</para>
    /// </summary>
    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task Drain_FailureBlocksReuse(bool cancelled, bool afterTimeout)
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (afterTimeout)
            await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
        if (cancelled) drain.SetCanceled();
        else drain.SetException(new IOException("drain failed"));
        if (!afterTimeout)
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));

        int starts = 0;
        var errors = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            bool passed = await session.RunAsync(_ => Task.FromResult(++starts > 0), errors.Add);
            Assert.That(passed, Is.False);
        }

        Assert.That(errors, Has.Count.EqualTo(2));
        Assert.That(starts, Is.Zero);
        Assert.That(engine.DisposeCount, Is.Zero);
    }

    /// <summary>
    ///     <para>排空中连续切页时，只有末次附着能交付新帧并写入状态。</para>
    ///     <para>During a drain, only the last of repeated page attachments may deliver new frames and report status.</para>
    /// </summary>
    [Test]
    public async Task Reattach_OnlyLatestRequestRunsAfterDrain()
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statuses = new List<int>();
        var starts = new List<int>();
        var runs = new List<Task<bool>>
        {
            session.RunAsync(async _ =>
            {
                await session.DrainAsync(engine, () => drain.Task, TimeSpan.FromSeconds(5));
                return true;
            }, TestContext.WriteLine, _ => statuses.Add(0))
        };
        for (int i = 1; i <= 20; i++)
        {
            int index = i;
            session.Cancel();
            runs.Add(session.RunAsync(_ =>
            {
                starts.Add(index);
                var evidence = new CompositionEvidence(default);
                var state = default(VideoPresentationDiagnostics) with { Path = VideoPresentationPath.GpuShared, Generation = 1 };
                evidence.Observe(state with { FramesDelivered = 8 }, () => true);
                return Task.FromResult(evidence.Observe(state with { FramesDelivered = 16 }, () => true));
            }, TestContext.WriteLine, passed => statuses.Add(passed ? index : -index)));
        }

        Assert.That(starts, Is.Empty);
        drain.SetResult();
        var results = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(results[..^1], Is.All.False);
        Assert.That(results[^1], Is.True);
        Assert.That(engine.DisposeCount, Is.EqualTo(1));
        Assert.That(starts, Is.EqualTo(new[] { 20 }));
        Assert.That(statuses, Is.EqualTo(new[] { 20 }));
    }

    /// <summary>
    ///     <para>等待排空的末次附着被取消时，不能提前释放引擎或继续写状态。</para>
    ///     <para>Cancelling the last queued attachment must not dispose early or publish a stale result.</para>
    /// </summary>
    [Test]
    public async Task Cancel_DropsWaitingRequestButKeepsDrain()
    {
        var session = new ConsumerSession();
        var engine = new Engine();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Assert.ThrowsAsync<TimeoutException>(() => session.DrainAsync(engine, () => drain.Task, TimeSpan.Zero));
        int starts = 0;
        var statuses = new List<bool>();
        var pending = session.RunAsync(_ => Task.FromResult(++starts > 0), TestContext.WriteLine, statuses.Add);
        session.Cancel();
        Assert.That(await pending.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(starts, Is.Zero);
        Assert.That(statuses, Is.Empty);
        Assert.That(engine.DisposeCount, Is.Zero);
        drain.SetResult();
        Assert.That(await session.RunAsync(_ => Task.FromResult(true), TestContext.WriteLine), Is.True);
        Assert.That(engine.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>模拟同一控件回读、共享、再次回读以及同路径重建，点击不能跨代累计。</para>
    ///     <para>Simulates readback, sharing, readback again and a same-path rebuild without carrying clicks across generations.</para>
    /// </summary>
    [Test]
    public void Observe_UsesOnlyCurrentGeneration()
    {
        var state = default(VideoPresentationDiagnostics) with { FramesDelivered = 100, ReadbackBytes = 1024 };
        var evidence = new CompositionEvidence(state);
        int clicks = 0;
        Func<bool> click = () => ++clicks > 0;
        VideoPresentationPath[] paths = [VideoPresentationPath.CpuReadback, VideoPresentationPath.GpuShared,
                                         VideoPresentationPath.CpuReadback, VideoPresentationPath.CpuReadback];
        foreach (var path in paths)
        {
            state = state with { Generation = state.Generation + 1, Path = path };
            Assert.That(evidence.Observe(state, click), Is.False);
            long bytes = path == VideoPresentationPath.CpuReadback ? 256 : 0;
            for (int frame = 1; frame <= 16; frame++)
            {
                state = state with { FramesDelivered = state.FramesDelivered + 1, ReadbackBytes = state.ReadbackBytes + bytes };
                Assert.That(evidence.Observe(state, click), Is.EqualTo(frame == 16));
            }

            Assert.That(evidence.ReadbackBytes, Is.EqualTo(bytes * 16));
            Assert.That(evidence.Delivered, Is.EqualTo(16));
        }

        Assert.That(clicks, Is.EqualTo(4));
    }

    /// <summary>
    ///     <para>点击后换代时需要在新世代内重新完成点击和前后帧数验证。</para>
    ///     <para>A generation change after the click requires a new click and both frame counts on the new target.</para>
    /// </summary>
    [Test]
    public void Observe_RebuildDiscardsPartialClickEvidence()
    {
        var evidence = new CompositionEvidence(default);
        var state = default(VideoPresentationDiagnostics) with
        {
            Generation = 1, Path = VideoPresentationPath.CpuReadback, FramesDelivered = 8, ReadbackBytes = 512
        };
        int clicks = 0;
        Func<bool> click = () => ++clicks > 0;
        Assert.That(evidence.Observe(state, click), Is.False);
        state = state with { Generation = 2, Path = VideoPresentationPath.GpuShared, FramesDelivered = 21, ReadbackBytes = 768 };
        Assert.That(evidence.Observe(state, click), Is.False);
        Assert.That(evidence.Observe(state with { FramesDelivered = 29 }, click), Is.False);
        Assert.That(clicks, Is.EqualTo(2));
        Assert.That(evidence.Observe(state with { FramesDelivered = 36 }, click), Is.False);
        Assert.That(evidence.Observe(state with { FramesDelivered = 37 }, click), Is.True);
        Assert.That(evidence.ReadbackBytes, Is.Zero);
    }

    /// <summary>
    ///     <para>历史回读不能掩盖当前路径错误。</para>
    ///     <para>Historical readbacks cannot mask incorrect accounting on the current path.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Observe_RejectsInconsistentReadback(bool shared)
    {
        var state = default(VideoPresentationDiagnostics) with { ReadbackBytes = 4096 };
        var evidence = new CompositionEvidence(state);
        var path = shared ? VideoPresentationPath.GpuShared : VideoPresentationPath.CpuReadback;
        state = state with { Generation = 1, Path = path, FramesDelivered = 8, ReadbackBytes = shared ? 8192 : 4096 };
        Assert.That(evidence.Observe(state, () => true), Is.False);
        Assert.Throws<InvalidOperationException>(() => evidence.Observe(state with { FramesDelivered = 16 }, () => true));
    }

    /// <summary>
    ///     <para>记录引擎释放次数。</para>
    ///     <para>Counts engine disposal calls.</para>
    /// </summary>
    private sealed class Engine : IDisposable
    {
        internal int DisposeCount;

        /// <summary>
        ///     <para>记录一次释放请求。</para>
        ///     <para>Records one disposal request.</para>
        /// </summary>
        public void Dispose() => DisposeCount++;
    }
}
