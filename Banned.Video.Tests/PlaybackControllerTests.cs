using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线验证 M10.1a 纯托管播放命令与状态机：竞态换源、取消打断、三轴暂停隔离、唯一结束、锁外重入、三轴转发收敛与清理所有权重试。</para>
///     <para>Offline verification of the M10.1a pure-managed playback command state machine: racing opens, cancellation, three-axis pause isolation, single Ended, reentrant dispatch, axis forwarding convergence and cleanup ownership retry.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackControllerTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     <para>退出断言 1：Open A -> B -> C 且 A 最晚完成，仅 C 生效，旧任务以取消结束，旧完成/错误/释放故障不覆盖 C；销毁时自动重试回收残留的 A。</para>
    ///     <para>Exit assertion 1: Open A -> B -> C with A finishing last leaves only C active; stale tasks cancel, stale errors never overwrite C, and Dispose retries stale A cleanup.</para>
    /// </summary>
    [Test]
    public async Task OpenSequence_AThenBThenC_WithALast_OnlyCWinsAndStaleErrorsIgnored()
    {
        var openA = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openB = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openC = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var instA = new FakeSessionInstance("A") { FailCloseAttempts = 1 };
        var instB = new FakeSessionInstance("B");
        var instC = new FakeSessionInstance("C");

        await using var controller = new PlaybackController(new FakeSessionBackend((path, _, _) => path switch
        {
            "A" => openA.Task,
            "B" => openB.Task,
            "C" => openC.Task,
            _ => throw new InvalidOperationException(path)
        }));

        Task taskA = controller.OpenAsync("A");
        Task taskB = controller.OpenAsync("B");
        Task taskC = controller.OpenAsync("C");

        openC.SetResult(Result(instC, 30));
        await taskC.WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, controller.Snapshot.SourcePath), Is.EqualTo((PlayerState.Playing, "C")));

        openB.SetException(new InvalidOperationException("stale B error"));
        openA.SetResult(Result(instA, 10));
        await Assert.CatchAsync<OperationCanceledException>(async () => await taskB.WaitAsync(Guard));
        await Assert.CatchAsync<OperationCanceledException>(async () => await taskA.WaitAsync(Guard));

        controller.NotifyFailed(1, instA, new PlayerFaultInfo(PlaybackFaultStage.Read, "late A fault", 1));
        controller.NotifyEnded(2, instB);

        PlayerSnapshot snap = controller.Snapshot;
        Assert.That((snap.State, snap.SourcePath, snap.Fault, snap.EndedCount),
            Is.EqualTo((PlayerState.Playing, "C", (PlayerFaultInfo?)null, 0)));
        Assert.That((instA.CloseCalls, instC.CloseCalls), Is.EqualTo((1, 0)));

        // DisposeAsync 重试清理残留的 instA 与当前 instC，确保全部归零
        await controller.DisposeAsync().AsTask().WaitAsync(Guard);
        Assert.That((instA.CloseCalls, instC.CloseCalls, controller.Snapshot.HasActiveSession), Is.EqualTo((2, 1, false)));
    }

    /// <summary>
    ///     <para>退出断言 2：Stop 与 Close 可打断等待中的 Open，取消不产生 Failed 或 Ended。</para>
    ///     <para>Exit assertion 2: Stop and Close interrupt a pending Open with cancellation and never produce Failed or Ended.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StopOrClose_InterruptsPendingOpen_WithoutFailedOrEnded(bool close)
    {
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = new PlaybackController(new FakeSessionBackend(async (_, _, ct) =>
        {
            openEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result(new FakeSessionInstance("X"), 5);
        }));
        List<PlayerSnapshot> history = [];
        controller.SnapshotChanged += history.Add;

        Task openTask = controller.OpenAsync("video.mkv");
        await openEntered.Task.WaitAsync(Guard);
        if (close) await controller.CloseAsync().WaitAsync(Guard);
        else await controller.StopAsync().WaitAsync(Guard);

        await Assert.CatchAsync<OperationCanceledException>(async () => await openTask.WaitAsync(Guard));
        Assert.That(controller.Snapshot.State, Is.EqualTo(close ? PlayerState.Empty : PlayerState.Stopped));
        Assert.That(controller.Snapshot.SourcePath, Is.EqualTo(close ? null : "video.mkv"));
        Assert.That(history.Any(s => s.State is PlayerState.Failed or PlayerState.Ended), Is.False);
        Assert.That(controller.Snapshot.EndedCount, Is.Zero);
    }

    /// <summary>
    ///     <para>退出断言 3：用户主动暂停后，系统焦点恢复、重新附着与缓冲恢复均绝不自动播放；后端三轴转发值保持一致。</para>
    ///     <para>Exit assertion 3: After explicit user pause, clearing system block, reattaching or ending buffering never auto-resumes; backend axis values match.</para>
    /// </summary>
    [Test]
    public async Task ThreeAxisState_UserPauseNeverAutoResumes_SystemBlockTogglesBuffering()
    {
        var inst = new FakeSessionInstance("A");
        await using var controller = CreateImmediate(inst);

        await controller.OpenAsync("A", autoPlay: true).WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, inst.LastUserPaused, inst.LastSystemBlocked, inst.LastDetached),
            Is.EqualTo((PlayerState.Playing, false, false, false)));

        controller.SetSystemBlocked(true);
        Assert.That((controller.Snapshot.State, controller.Snapshot.BufferingReason, inst.LastSystemBlocked),
            Is.EqualTo((PlayerState.Buffering, BufferingReason.SystemInterrupted, true)));
        controller.SetSystemBlocked(false);
        Assert.That((controller.Snapshot.State, controller.Snapshot.BufferingReason, inst.LastSystemBlocked),
            Is.EqualTo((PlayerState.Playing, BufferingReason.None, false)));

        await controller.PauseAsync().WaitAsync(Guard);
        controller.NotifyPosition(controller.Snapshot.SessionGeneration, inst, TimeSpan.FromSeconds(5));
        Assert.That((controller.Snapshot.Position, inst.LastUserPaused), Is.EqualTo((TimeSpan.Zero, true)));

        controller.SetSystemBlocked(true);
        controller.SetSystemBlocked(false);
        controller.SetDetached(true);
        controller.SetDetached(false);
        controller.NotifyBuffering(controller.Snapshot.SessionGeneration, inst, BufferingReason.Underrun);
        controller.NotifyBuffering(controller.Snapshot.SessionGeneration, inst, BufferingReason.None);

        Assert.That((controller.Snapshot.State, controller.Snapshot.IsPausedByUser, inst.LastUserPaused, inst.LastSystemBlocked, inst.LastDetached),
            Is.EqualTo((PlayerState.Paused, true, true, false, false)));
    }

    /// <summary>
    ///     <para>退出断言 4：自然结束仅通知一次 Ended 且冻结后续位置推送，Stop 与 Close 不触发 Ended。</para>
    ///     <para>Exit assertion 4: Natural end notifies Ended once and freezes subsequent position updates, while Stop and Close never emit Ended.</para>
    /// </summary>
    [Test]
    public async Task NaturalEnd_NotifiesOnceAndFreezesPosition_StopOrCloseNeverEmitsEnded()
    {
        var inst = new FakeSessionInstance("A");
        await using var controller = CreateImmediate(inst);
        int endedEvents = 0;
        controller.SnapshotChanged += s => { if (s.State == PlayerState.Ended) endedEvents++; };

        await controller.OpenAsync("A").WaitAsync(Guard);
        long gen = controller.Snapshot.SessionGeneration;
        controller.NotifyPosition(gen, inst, TimeSpan.FromSeconds(9));
        controller.NotifyEnded(gen, inst);
        controller.NotifyEnded(gen, inst);
        controller.NotifyPosition(gen, inst, TimeSpan.FromSeconds(10));

        Assert.That((controller.Snapshot.State, controller.Snapshot.EndedCount, endedEvents, controller.Snapshot.Position),
            Is.EqualTo((PlayerState.Ended, 1, 1, TimeSpan.FromSeconds(9))));

        await controller.OpenAsync("B").WaitAsync(Guard);
        await controller.StopAsync().WaitAsync(Guard);
        await controller.CloseAsync().WaitAsync(Guard);
        Assert.That((endedEvents, controller.Snapshot.EndedCount), Is.EqualTo((1, 0)));
    }

    /// <summary>
    ///     <para>退出断言 5：先发布完整不可变快照再派发事件，允许事件回调内同步重入 PauseAsync 无死锁且顺序严格单调。</para>
    ///     <para>Exit assertion 5: Publishes the complete snapshot before raising events and supports synchronous reentrant commands without deadlock or out-of-order delivery.</para>
    /// </summary>
    [Test]
    public async Task SnapshotChanged_PublishesBeforeDispatch_AndAllowsReentrantCommandsWithoutDeadlock()
    {
        var inst = new FakeSessionInstance("A");
        await using var controller = CreateImmediate(inst);
        List<PlayerSnapshot> observed = [];
        bool pausedOnPlaying = false;

        controller.SnapshotChanged += snap =>
        {
            if (observed.Count > 0) Assert.That(snap.CommandId, Is.GreaterThanOrEqualTo(observed[^1].CommandId));
            observed.Add(snap);
            if (snap.State == PlayerState.Playing && !pausedOnPlaying)
            {
                Assert.That(controller.Snapshot, Is.EqualTo(snap));
                pausedOnPlaying = true;
                controller.PauseAsync().GetAwaiter().GetResult();
            }
        };

        await controller.OpenAsync("A").WaitAsync(Guard);
        Assert.That(pausedOnPlaying, Is.True);
        Assert.That((controller.Snapshot.State, inst.LastUserPaused), Is.EqualTo((PlayerState.Paused, true)));
        Assert.That((observed[^2].State, observed[^1].State), Is.EqualTo((PlayerState.Playing, PlayerState.Paused)));
    }

    /// <summary>
    ///     <para>退出断言 6：不可取消清理失败时保留旧会话所有权并阻止新会话重叠打开，再次 CloseAsync/DisposeAsync 重试成功后归零。</para>
    ///     <para>Exit assertion 6: Non-cancellable cleanup failure retains ownership and blocks overlapping opens until a retry via CloseAsync/DisposeAsync succeeds.</para>
    /// </summary>
    [Test]
    public async Task CleanupFailure_RetainsOwnershipBlocksOverlap_AndRetrySucceeds()
    {
        var instA = new FakeSessionInstance("A") { FailCloseAttempts = 2 };
        int openCalls = 0;
        var controller = new PlaybackController(new FakeSessionBackend((path, _, _) =>
        {
            openCalls++;
            return Task.FromResult(Result(path == "A" ? instA : new FakeSessionInstance(path), 10));
        }));
        await controller.OpenAsync("A").WaitAsync(Guard);

        await Assert.ThrowsAsync<IOException>(async () => await controller.CloseAsync().WaitAsync(Guard));
        Assert.That((controller.Snapshot.HasActiveSession, controller.Snapshot.State, controller.Snapshot.Fault?.Stage),
            Is.EqualTo((true, PlayerState.Failed, PlaybackFaultStage.Cleanup)));

        await Assert.ThrowsAsync<IOException>(async () => await controller.OpenAsync("B").WaitAsync(Guard));
        Assert.That((openCalls, controller.Snapshot.HasActiveSession), Is.EqualTo((1, true)));

        await controller.DisposeAsync().AsTask().WaitAsync(Guard);
        Assert.That((controller.Snapshot.HasActiveSession, controller.Snapshot.State), Is.EqualTo((false, PlayerState.Empty)));
        await controller.DisposeAsync().AsTask().WaitAsync(Guard);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await controller.OpenAsync("C"));
    }

    /// <summary>
    ///     <para>P0/P1 回归：NotifyFailed 后 PlayAsync 重开新代次；调用方取消时后端抛 IOException 不卡 Opening；Empty/Stopped 下更新外部轴刷新快照。</para>
    ///     <para>P0/P1 regression: PlayAsync reopens after NotifyFailed; caller cancel with backend IOException does not stick in Opening; external axis changes publish in Empty/Stopped.</para>
    /// </summary>
    [Test]
    public async Task P1Regressions_ReopenAfterFault_CancelWithNonCancelError_AxisPublishesWhenIdle()
    {
        int opens = 0;
        var inst1 = new FakeSessionInstance("1");
        var inst2 = new FakeSessionInstance("2");
        using var cancelOpen = new CancellationTokenSource();
        var backend = new FakeSessionBackend((path, _, ct) =>
        {
            opens++;
            if (path == "cancel-io")
            {
                cancelOpen.Cancel();
                return Task.FromException<PlayerOpenResult>(new IOException("native read aborted"));
            }
            return Task.FromResult(Result(opens == 1 ? inst1 : inst2, 10));
        });
        await using var controller = new PlaybackController(backend);
        List<PlayerSnapshot> idleSnaps = [];
        controller.SnapshotChanged += idleSnaps.Add;

        // Empty 态下更新外部轴必须刷新快照
        controller.SetSystemBlocked(true);
        controller.SetDetached(true);
        Assert.That(idleSnaps.Count, Is.EqualTo(2));
        Assert.That((controller.Snapshot.IsBlockedBySystem, controller.Snapshot.IsDetached), Is.EqualTo((true, true)));
        controller.SetSystemBlocked(false);
        controller.SetDetached(false);

        // NotifyFailed（_activeInstance 仍非空）后 PlayAsync 必须重新打开新代次
        await controller.OpenAsync("A").WaitAsync(Guard);
        long gen1 = controller.Snapshot.SessionGeneration;
        controller.NotifyFailed(gen1, inst1, new PlayerFaultInfo(PlaybackFaultStage.Read, "decode error", gen1));
        Assert.That(controller.Snapshot.State, Is.EqualTo(PlayerState.Failed));
        await controller.PlayAsync().WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, controller.Snapshot.SessionGeneration, inst1.CloseCalls),
            Is.EqualTo((PlayerState.Playing, gen1 + 1, 1)));

        // Stopped 态下更新外部轴刷新快照
        await controller.StopAsync().WaitAsync(Guard);
        int countBefore = idleSnaps.Count;
        controller.SetDetached(true);
        Assert.That(idleSnaps.Count, Is.EqualTo(countBefore + 1));

        // 调用方取消时后端抛非取消异常（IOException），不得卡在 Opening
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await controller.OpenAsync("cancel-io", cancellationToken: cancelOpen.Token).WaitAsync(Guard));
        Assert.That(controller.Snapshot.State, Is.EqualTo(PlayerState.Stopped));
    }

    /// <summary>
    ///     <para>P0-2 &amp; P0-3 回归：DisposeAsync 等待在途 OpenAsync 退出并保留迟到关闭失败的所有权，再次 DisposeAsync 成功回收；采纳瞬间并发 PauseAsync 时后端最终状态必为 Paused。</para>
    ///     <para>P0-2/P0-3 regression: DisposeAsync drains in-flight opens and retains failed stale close for retry; concurrent PauseAsync during open adoption converges backend to Paused.</para>
    /// </summary>
    [Test]
    public async Task P0Regressions_DisposeDrainsInFlightOpenWithRetry_AndConcurrentPauseConverges()
    {
        // 1. DisposeAsync 等待在途 OpenAsync 退出，迟到关闭失败时保留所有权，再次 DisposeAsync 重试成功
        var openGate = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateInst = new FakeSessionInstance("late") { FailCloseAttempts = 2 };
        var c1 = new PlaybackController(new FakeSessionBackend((_, _, _) => openGate.Task));
        Task openTask = c1.OpenAsync("slow.mkv");

        Task dispose1 = c1.DisposeAsync().AsTask();
        Assert.That(dispose1.IsCompleted, Is.False);
        openGate.SetResult(Result(lateInst, 10));
        await Assert.CatchAsync<OperationCanceledException>(async () => await openTask.WaitAsync(Guard));
        await Assert.ThrowsAsync<IOException>(async () => await dispose1.WaitAsync(Guard));
        Assert.That((c1.Snapshot.HasActiveSession, lateInst.CloseCalls), Is.EqualTo((true, 2)));

        await c1.DisposeAsync().AsTask().WaitAsync(Guard);
        Assert.That((c1.Snapshot.HasActiveSession, lateInst.CloseCalls), Is.EqualTo((false, 3)));

        // 2. 采纳瞬间并发 PauseAsync：在 SetUserPaused(false) 回调中同步触发 PauseAsync，验证单消费者循环最终收敛至 Paused
        FakeSessionInstance? racingInst = null;
        PlaybackController? c2 = null;
        bool triggeredPause = false;
        racingInst = new FakeSessionInstance("race", onUserPaused: paused =>
        {
            if (!paused && !triggeredPause)
            {
                triggeredPause = true;
                c2!.PauseAsync().GetAwaiter().GetResult();
            }
        });
        c2 = CreateImmediate(racingInst);
        await using (c2)
        {
            await c2.OpenAsync("race.mkv", autoPlay: true).WaitAsync(Guard);
            Assert.That((c2.Snapshot.State, racingInst.LastUserPaused), Is.EqualTo((PlayerState.Paused, true)));
        }
    }

    /// <summary>
    ///     <para>补充边界：Opening 中暂停、无源播放报错、Stopped 后重开、非法空路径不破坏当前源。</para>
    ///     <para>Additional edges: pause during Opening, PlayAsync without source throws, reopen after Stopped, invalid empty path preserves current source.</para>
    /// </summary>
    [Test]
    public async Task EdgeCases_PauseDuringOpen_ReopenAfterStop_InvalidPathPreservesState()
    {
        var gate = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        await using var controller = new PlaybackController(new FakeSessionBackend((path, _, _) =>
        {
            opens++;
            return opens == 1 ? gate.Task : Task.FromResult(Result(new FakeSessionInstance(path), 10));
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await controller.PlayAsync());

        Task open1 = controller.OpenAsync("A", autoPlay: true);
        await controller.PauseAsync().WaitAsync(Guard);
        gate.SetResult(Result(new FakeSessionInstance("A"), 10));
        await open1.WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, controller.Snapshot.IsPausedByUser), Is.EqualTo((PlayerState.Paused, true)));

        await Assert.ThrowsAsync<ArgumentException>(async () => await controller.OpenAsync("   "));
        Assert.That((controller.Snapshot.SourcePath, controller.Snapshot.State), Is.EqualTo(("A", PlayerState.Paused)));

        await controller.StopAsync().WaitAsync(Guard);
        await controller.PlayAsync().WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, opens), Is.EqualTo((PlayerState.Playing, 2)));
    }

    /// <summary>
    ///     <para>Fix2 回归 1：在 Opening 与 Playing 的 SnapshotChanged 回调内同步重入 StopAsync，验证无自死锁。</para>
    ///     <para>Fix2 regression 1: Synchronous StopAsync reentrancy inside Opening and Playing SnapshotChanged callbacks completes without deadlock.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task SnapshotChanged_SyncReentrantStopDuringOpeningOrPlaying_DoesNotDeadlock(bool stopOnOpening)
    {
        await using var controller = CreateImmediate(new FakeSessionInstance("A"));
        bool stopped = false;
        controller.SnapshotChanged += snap =>
        {
            if (stopped) return;
            if ((stopOnOpening && snap.State == PlayerState.Opening) ||
                (!stopOnOpening && snap.State == PlayerState.Playing))
            {
                stopped = true;
                controller.StopAsync().GetAwaiter().GetResult();
            }
        };

        if (stopOnOpening)
            await Assert.CatchAsync<OperationCanceledException>(async () => await controller.OpenAsync("A").WaitAsync(Guard));
        else
            await controller.OpenAsync("A").WaitAsync(Guard);

        Assert.That((stopped, controller.Snapshot.State, controller.Snapshot.HasActiveSession),
            Is.EqualTo((true, PlayerState.Stopped, false)));
    }

    /// <summary>
    ///     <para>Fix2/Fix3 回归 2：Open A 在途（instA 关闭失败）→ StopAsync → Open B 保持未完成，验证 StopAsync 不被未完成 Open B 阻塞且不覆写 B；随后 Open D 重试回收 instA 并在失败时阻止重叠。</para>
    ///     <para>Fix2/Fix3 regression 2: Open A in-flight (failing close) -> StopAsync -> pending Open B verifies StopAsync is not blocked by pending Open B and does not overwrite B; Open D retries instA and blocks overlap.</para>
    /// </summary>
    [Test]
    public async Task GenerationScopedStop_DoesNotBlockOrOverwriteNewerOpen_AndNextOpenRetriesStaleClose()
    {
        var openA = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openB = new TaskCompletionSource<PlayerOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var instA = new FakeSessionInstance("A") { FailCloseAttempts = 2 };
        var instB = new FakeSessionInstance("B");
        int openDCalls = 0;

        var controller = new PlaybackController(new FakeSessionBackend((path, _, _) => path switch
        {
            "A" => openA.Task,
            "B" => openB.Task,
            "D" => Task.FromResult(Result(new FakeSessionInstance($"D{++openDCalls}"), 10)),
            _ => throw new InvalidOperationException(path)
        }));

        Task taskA = controller.OpenAsync("A");
        Task stopTask = controller.StopAsync();
        Task taskB = controller.OpenAsync("B");

        // 在 Open B 仍未完成时放行 A：stopTask 仅等待更早的 Open A，绝不被晚发未完成的 Open B 阻塞
        openA.SetResult(Result(instA, 10));
        await Assert.CatchAsync<OperationCanceledException>(async () => await taskA.WaitAsync(Guard));
        await stopTask.WaitAsync(Guard);
        Assert.That(taskB.IsCompleted, Is.False);

        // 随后放行 B，验证 B 正常进入 Playing 且未被过期 stopTask 覆写
        openB.SetResult(Result(instB, 20));
        await taskB.WaitAsync(Guard);
        Assert.That((controller.Snapshot.State, controller.Snapshot.SourcePath, controller.Snapshot.Fault),
            Is.EqualTo((PlayerState.Playing, "B", (PlayerFaultInfo?)null)));

        // 随后 Open D 会先关闭 B 并重试回收 _stalePendingClose 中的 instA；instA 再次失败时阻止打开 D
        await Assert.ThrowsAsync<IOException>(async () => await controller.OpenAsync("D").WaitAsync(Guard));
        Assert.That((openDCalls, controller.Snapshot.HasActiveSession, instA.CloseCalls), Is.EqualTo((0, true, 2)));

        // DisposeAsync 第三次重试清理 instA 成功并归零
        await controller.DisposeAsync().AsTask().WaitAsync(Guard);
        Assert.That((controller.Snapshot.HasActiveSession, instA.CloseCalls), Is.EqualTo((false, 3)));
    }

    /// <summary>
    ///     <para>Fix3 回归：OpenAsync("B") 清理旧会话 instA 失败触发 Failed 快照时，回调内同步重入 CloseAsync 重试清理不死锁。</para>
    ///     <para>Fix3 regression: Synchronous CloseAsync retry inside SnapshotChanged(Failed) when OpenAsync("B") fails closing instA completes without deadlock.</para>
    /// </summary>
    [Test]
    public async Task CleanupFailureDuringOpen_SyncReentrantCloseRetryInSnapshotChanged_DoesNotDeadlock()
    {
        var instA = new FakeSessionInstance("A") { FailCloseAttempts = 1 };
        await using var controller = new PlaybackController(new FakeSessionBackend((path, _, _) =>
            Task.FromResult(Result(path == "A" ? instA : new FakeSessionInstance(path), 10))));

        await controller.OpenAsync("A").WaitAsync(Guard);
        bool retriedClose = false;
        controller.SnapshotChanged += snap =>
        {
            if (snap.State == PlayerState.Failed && snap.Fault?.Stage == PlaybackFaultStage.Cleanup && !retriedClose)
            {
                retriedClose = true;
                controller.CloseAsync().GetAwaiter().GetResult();
            }
        };

        await Assert.ThrowsAsync<IOException>(async () => await controller.OpenAsync("B").WaitAsync(Guard));
        Assert.That((retriedClose, controller.Snapshot.State, controller.Snapshot.HasActiveSession, instA.CloseCalls),
            Is.EqualTo((true, PlayerState.Empty, false, 2)));
    }

    /// <summary>
    ///     <para>Fix2 回归 3：后端在无取消请求时抛出 OperationCanceledException 必须落入 Failed，不得卡在 Opening。</para>
    ///     <para>Fix2 regression 3: Unsolicited OperationCanceledException from backend transitions to Failed rather than sticking in Opening.</para>
    /// </summary>
    [Test]
    public async Task BackendUnsolicitedOperationCanceledException_TransitionsToFailed()
    {
        await using var controller = new PlaybackController(new FakeSessionBackend((_, _, _) =>
            Task.FromException<PlayerOpenResult>(new OperationCanceledException("unsolicited backend cancel"))));

        await Assert.CatchAsync<OperationCanceledException>(async () => await controller.OpenAsync("A").WaitAsync(Guard));
        Assert.That((controller.Snapshot.State, controller.Snapshot.Fault?.Stage),
            Is.EqualTo((PlayerState.Failed, PlaybackFaultStage.Open)));
    }

    /// <summary>
    ///     <para>构造同步返回指定会话实例的控制器。</para>
    ///     <para>Creates a controller backed by an immediately completing fake session instance.</para>
    /// </summary>
    private static PlaybackController CreateImmediate(FakeSessionInstance instance) =>
        new(new FakeSessionBackend((_, _, _) => Task.FromResult(Result(instance, 20))));

    /// <summary>
    ///     <para>构造指定时长的模拟打开结果。</para>
    ///     <para>Constructs a mock open result with the specified duration in seconds.</para>
    /// </summary>
    private static PlayerOpenResult Result(IPlayerSessionInstance instance, int seconds) =>
        new(instance, TimeSpan.FromSeconds(seconds), CanSeek: true, InitialPosition: TimeSpan.Zero);

    /// <summary>
    ///     <para>可控离线模拟会话后端。</para>
    ///     <para>Controllable offline mock session backend.</para>
    /// </summary>
    private sealed class FakeSessionBackend(Func<string, long, CancellationToken, Task<PlayerOpenResult>> onOpen) : IPlayerSessionBackend
    {
        /// <inheritdoc />
        public Task<PlayerOpenResult> OpenAsync(string path, long sessionGeneration, CancellationToken cancellationToken) =>
            onOpen(path, sessionGeneration, cancellationToken);
    }

    /// <summary>
    ///     <para>可控离线模拟会话实例，记录三轴转发值并支持按次数注入清理故障。</para>
    ///     <para>Controllable offline mock session instance recording forwarded axes and supporting deterministic cleanup failure injection.</para>
    /// </summary>
    private sealed class FakeSessionInstance(string name, Action<bool>? onUserPaused = null) : IPlayerSessionInstance
    {
        /// <summary>
        ///     <para>剩余需要失败的关闭尝试次数。</para>
        ///     <para>Remaining CloseAsync attempts that should fail.</para>
        /// </summary>
        internal int FailCloseAttempts { get; set; }

        /// <summary>
        ///     <para>累计收到的关闭调用次数。</para>
        ///     <para>Total CloseAsync invocations observed.</para>
        /// </summary>
        internal int CloseCalls { get; private set; }

        /// <summary>
        ///     <para>最近一次收到的用户暂停转发值。</para>
        ///     <para>Most recent forwarded user-paused value.</para>
        /// </summary>
        internal bool LastUserPaused { get; private set; }

        /// <summary>
        ///     <para>最近一次收到的系统阻塞转发值。</para>
        ///     <para>Most recent forwarded system-blocked value.</para>
        /// </summary>
        internal bool LastSystemBlocked { get; private set; }

        /// <summary>
        ///     <para>最近一次收到的视觉树脱离转发值。</para>
        ///     <para>Most recent forwarded detached value.</para>
        /// </summary>
        internal bool LastDetached { get; private set; }

        /// <inheritdoc />
        public void SetUserPaused(bool paused)
        {
            LastUserPaused = paused;
            onUserPaused?.Invoke(paused);
        }

        /// <inheritdoc />
        public void SetSystemBlocked(bool blocked) => LastSystemBlocked = blocked;

        /// <inheritdoc />
        public void SetDetached(bool detached) => LastDetached = detached;

        /// <inheritdoc />
        public void RequestStop() { }

        /// <inheritdoc />
        public ValueTask CloseAsync()
        {
            CloseCalls++;
            if (FailCloseAttempts > 0)
            {
                FailCloseAttempts--;
                throw new IOException($"Simulated close failure for {name}.");
            }
            return ValueTask.CompletedTask;
        }
    }
}
