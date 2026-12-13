using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证有界帧队列的容量校验、队满唤醒与非阻塞出队，以及中止后已排队帧不丢失。等待只作防挂起保护，并用受控状态确认已到达竞争点。</para>
///     <para>Checks capacity validation, producer wake-ups and nonblocking dequeue, and that queued frames survive an abort. Waits only guard against hangs; controlled state confirms the race point was reached.</para>
/// </summary>
[TestFixture]
public sealed class BoundedFrameQueueTests
{
    /// <summary>
    ///     <para>容量小于 1 或同步对象为空时抛出异常。</para>
    ///     <para>A capacity below 1 or a null sync object throws.</para>
    /// </summary>
    [Test]
    public void Constructor_InvalidCapacityOrGate_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedFrameQueue<PlaybackTestFrame>(0, new object()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedFrameQueue<PlaybackTestFrame>(-1, new object()));
        Assert.Throws<ArgumentNullException>(() => new BoundedFrameQueue<PlaybackTestFrame>(1, null!));
        Assert.That(new BoundedFrameQueue<PlaybackTestFrame>(1, new object()).Capacity, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>非阻塞入队在队满时返回 false 且不改变队列；出队保持先进先出并带回呈现时间与字节数。</para>
    ///     <para>A non-blocking enqueue returns false without changing a full queue; dequeuing stays in FIFO order and carries the timing and byte count.</para>
    /// </summary>
    [Test]
    public void TryEnqueue_RejectsWhenFull_AndDequeueKeepsFifoOrder()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(2, new object());
        var first = new PlaybackTestFrame(0);
        var second = new PlaybackTestFrame(1);
        var third = new PlaybackTestFrame(2);

        Assert.Throws<ArgumentNullException>(() => queue.TryEnqueue(null!, Timing(0, 0), 0));
        Assert.That(queue.TryEnqueue(first, Timing(0, 100), 10), Is.True);
        Assert.That(queue.TryEnqueue(second, Timing(1, 200), 20), Is.True);
        Assert.That(queue.TryEnqueue(third, Timing(2, 300), 30), Is.False);
        Assert.That(queue.Count, Is.EqualTo(2));

        Assert.That(queue.TryPeek(out QueuedFrame<PlaybackTestFrame> head), Is.True);
        Assert.That(head.Frame, Is.SameAs(first));
        Assert.That(head.Timing.StartTicks, Is.EqualTo(100));
        Assert.That(queue.Count, Is.EqualTo(2), "查看队首不取出帧。");

        Assert.That(queue.TryDequeue(out QueuedFrame<PlaybackTestFrame> taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(first));
        Assert.That(taken.Frame.Index, Is.EqualTo(0));
        Assert.That(taken.Timing.FrameIndex, Is.EqualTo(0));
        Assert.That(taken.Timing.StartTicks, Is.EqualTo(100));
        Assert.That(taken.FrameBytes, Is.EqualTo(10));

        Assert.That(queue.TryDequeue(out taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(second));
        Assert.That(taken.FrameBytes, Is.EqualTo(20));

        Assert.That(queue.TryDequeue(out taken), Is.False);
        Assert.That(taken.Frame, Is.Null);
        Assert.That(queue.TryPeek(out _), Is.False);
        Assert.That(queue.Count, Is.Zero);
        Assert.That(queue.PeakCount, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>生产端关闭后不再接受入队，已排队帧仍可出队。</para>
    ///     <para>Enqueueing is refused once the producer side is closed; queued frames can still be dequeued.</para>
    /// </summary>
    [Test]
    public void CompleteProducer_RefusesFurtherEnqueue_ButKeepsQueuedFrames()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(2, new object());
        var frame = new PlaybackTestFrame(0);
        Assert.That(queue.TryEnqueue(frame, Timing(0, 0), 0), Is.True);

        queue.CompleteProducer();

        Assert.That(queue.IsProducerCompleted, Is.True);
        Assert.That(queue.TryEnqueue(new PlaybackTestFrame(1), Timing(1, 0), 0), Is.False);
        Assert.That(queue.Enqueue(new PlaybackTestFrame(2), Timing(2, 0), 0, CancellationToken.None), Is.EqualTo(FrameQueueWaitStatus.Aborted));
        Assert.That(queue.TryDequeue(out QueuedFrame<PlaybackTestFrame> taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(frame));
    }

    /// <summary>
    ///     <para>队满时阻塞等待，腾出空位后被唤醒并完成入队。</para>
    ///     <para>A full queue blocks the enqueue, which wakes up and completes once space is freed.</para>
    /// </summary>
    [Test]
    public void Enqueue_WhenFull_BlocksUntilSpaceIsFreed()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        var first = new PlaybackTestFrame(0);
        var second = new PlaybackTestFrame(1);
        Assert.That(queue.TryEnqueue(first, Timing(0, 0), 0), Is.True);

        Task<FrameQueueWaitStatus> blocked = Task.Run(() => queue.Enqueue(second, Timing(1, 0), 0, CancellationToken.None));
        PlaybackTestWait.Until(() => queue.WaitingProducers == 1, "生产者等待空位", () => $"WaitingProducers={queue.WaitingProducers}，Count={queue.Count}");

        // 期望：此时任务不可能完成，因为队列仍满且没有人能腾出空位。
        Assert.That(blocked.IsCompleted, Is.False);
        Assert.That(queue.Count, Is.EqualTo(1));

        Assert.That(queue.TryDequeue(out QueuedFrame<PlaybackTestFrame> taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(first));

        Assert.That(blocked.Wait(PlaybackTestWait.Timeout), Is.True);
        Assert.That(blocked.Result, Is.EqualTo(FrameQueueWaitStatus.Accepted));
        Assert.That(queue.WaitingProducers, Is.Zero);
        Assert.That(queue.Count, Is.EqualTo(1));
        Assert.That(queue.TryPeek(out QueuedFrame<PlaybackTestFrame> head), Is.True);
        Assert.That(head.Frame, Is.SameAs(second));
    }

    /// <summary>
    ///     <para>队满等待可被取消唤醒：返回 <see cref="FrameQueueWaitStatus.Canceled" />，帧未入队，所有权仍在调用方。</para>
    ///     <para>A full-queue wait is woken by cancellation: it returns <see cref="FrameQueueWaitStatus.Canceled" />, the frame is not enqueued and ownership stays with the caller.</para>
    /// </summary>
    [Test]
    public void Enqueue_WhenFull_TokenCancellationWakesWaiter()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        Assert.That(queue.TryEnqueue(new PlaybackTestFrame(0), Timing(0, 0), 0), Is.True);
        using var cancellation = new CancellationTokenSource();

        Task<FrameQueueWaitStatus> blocked = Task.Run(() => queue.Enqueue(new PlaybackTestFrame(1), Timing(1, 0), 0, cancellation.Token));
        PlaybackTestWait.Until(() => queue.WaitingProducers == 1, "生产者等待空位", () => $"WaitingProducers={queue.WaitingProducers}");

        cancellation.Cancel();

        Assert.That(blocked.Wait(PlaybackTestWait.Timeout), Is.True);
        Assert.That(blocked.Result, Is.EqualTo(FrameQueueWaitStatus.Canceled));
        Assert.That(queue.WaitingProducers, Is.Zero);
        Assert.That(queue.Count, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>队满时取消不丢引用：被取消的帧留在调用方手里由调用方释放恰好一次，已排队帧仍可取出并释放恰好一次。</para>
    ///     <para>Cancelling a full queue loses no reference: the cancelled frame stays with its caller, which releases it exactly once, and the queued frame is still taken and released exactly once.</para>
    /// </summary>
    [Test]
    public void Enqueue_WhenFull_CancelKeepsEveryReferenceWithItsOwner()
    {
        var tracker = new PlaybackFrameTracker();
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        PlaybackTestFrame queued = tracker.Create(0);
        PlaybackTestFrame cancelled = tracker.Create(1);
        Assert.That(queue.TryEnqueue(queued, Timing(0, 0), 100), Is.True);
        using var cancellation = new CancellationTokenSource();

        Task<FrameQueueWaitStatus> blocked = Task.Run(() => queue.Enqueue(cancelled, Timing(1, 0), 200, cancellation.Token));
        PlaybackTestWait.Until(() => queue.WaitingProducers == 1, "生产者等待空位", () => $"WaitingProducers={queue.WaitingProducers}");
        cancellation.Cancel();
        Assert.That(blocked.Wait(PlaybackTestWait.Timeout), Is.True);
        Assert.That(blocked.Result, Is.EqualTo(FrameQueueWaitStatus.Canceled));

        // 期望：取消之后两帧都还没有被释放；队列没有替任何一方释放帧。
        Assert.That(queued.DisposeCount, Is.Zero);
        Assert.That(cancelled.DisposeCount, Is.Zero);
        Assert.That(tracker.Live, Is.EqualTo(2));

        cancelled.Dispose();
        Assert.That(queue.TryDequeue(out QueuedFrame<PlaybackTestFrame> taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(queued));
        Assert.That(taken.FrameBytes, Is.EqualTo(100));
        queued.Dispose();

        Assert.That(queued.DisposeCount, Is.EqualTo(1));
        Assert.That(cancelled.DisposeCount, Is.EqualTo(1));
        Assert.That(tracker.Live, Is.Zero);
        Assert.That(queue.Count, Is.Zero);
    }

    /// <summary>
    ///     <para>生产完成或中止唤醒队满的生产者，保留原有队首。</para>
    ///     <para>Completion or abort wakes a blocked producer and preserves the original head.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Enqueue_WhenFull_TerminationWakesProducer(bool abort)
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        using var first = new PlaybackTestFrame(0);
        using var second = new PlaybackTestFrame(1);
        Assert.That(queue.Enqueue(first, Timing(0, 0), 10, CancellationToken.None), Is.EqualTo(FrameQueueWaitStatus.Accepted));
        Task<FrameQueueWaitStatus> blocked = Task.Run(() => queue.Enqueue(second, Timing(1, 0), 20, CancellationToken.None));
        PlaybackTestWait.Until(() => queue.WaitingProducers == 1, "生产者等待空位", () => $"WaitingProducers={queue.WaitingProducers}");

        if (abort) queue.Abort();
        else queue.CompleteProducer();

        Assert.That(blocked.Wait(PlaybackTestWait.Timeout), Is.True);
        Assert.That(blocked.Result, Is.EqualTo(FrameQueueWaitStatus.Aborted));
        Assert.That(queue.WaitingProducers, Is.Zero);
        Assert.That(queue.IsAborted, Is.EqualTo(abort));
        Assert.That(queue.IsProducerCompleted, Is.EqualTo(!abort));
        Assert.That(second.DisposeCount, Is.Zero);
        Assert.That(queue.TryDequeue(out var taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(first));
        Assert.That(queue.TryDequeue(out _), Is.False);
    }

    /// <summary>
    ///     <para>空队列立即返回，之后可查看并取走新帧。</para>
    ///     <para>An empty poll returns immediately and a later frame can be peeked and taken.</para>
    /// </summary>
    [Test]
    public void TryDequeue_WhenEmpty_CanRetryAfterFrameArrives()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        using var frame = new PlaybackTestFrame(0);
        Assert.That(queue.TryPeek(out _), Is.False);
        Assert.That(queue.TryDequeue(out var taken), Is.False);
        Assert.That(taken.Frame, Is.Null);
        Assert.That(queue.Enqueue(frame, Timing(0, 500), 7, CancellationToken.None), Is.EqualTo(FrameQueueWaitStatus.Accepted));
        Assert.That(queue.TryPeek(out var head), Is.True);
        Assert.That(head.Frame, Is.SameAs(frame));
        Assert.That(queue.TryDequeue(out taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(frame));
        Assert.That(taken.FrameBytes, Is.EqualTo(7));
        Assert.That(queue.Count, Is.Zero);
    }

    /// <summary>
    ///     <para>中止不丢引用：已排队帧保留给清理方出队，之后队列不再接受入队也不再给出帧。</para>
    ///     <para>An abort loses no reference: queued frames stay available for the cleaner, after which the queue neither accepts nor yields frames.</para>
    /// </summary>
    [Test]
    public void Abort_KeepsQueuedFramesAvailableForCleanup()
    {
        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        var queued = new PlaybackTestFrame(0);
        Assert.That(queue.TryEnqueue(queued, Timing(0, 0), 0), Is.True);

        queue.Abort();

        Assert.That(queue.Count, Is.EqualTo(1));
        Assert.That(queue.TryEnqueue(new PlaybackTestFrame(1), Timing(1, 0), 0), Is.False);
        Assert.That(queue.Enqueue(new PlaybackTestFrame(2), Timing(2, 0), 0, CancellationToken.None), Is.EqualTo(FrameQueueWaitStatus.Aborted));
        Assert.That(queue.TryDequeue(out QueuedFrame<PlaybackTestFrame> taken), Is.True);
        Assert.That(taken.Frame, Is.SameAs(queued));
        Assert.That(queue.TryDequeue(out _), Is.False);
    }

    /// <summary>
    ///     <para>非阻塞入队在队列已中止或令牌已取消时不阻塞、不丢帧。</para>
    ///     <para>With an aborted queue or an already cancelled token, enqueueing neither blocks nor loses the frame.</para>
    /// </summary>
    [Test]
    public void Enqueue_AbortedOrPreCancelled_DoesNotBlock()
    {
        var frame = new PlaybackTestFrame(0);
        var aborted = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        aborted.Abort();
        Assert.That(aborted.Enqueue(frame, Timing(0, 0), 0, CancellationToken.None), Is.EqualTo(FrameQueueWaitStatus.Aborted));

        var queue = new BoundedFrameQueue<PlaybackTestFrame>(1, new object());
        Assert.That(queue.Enqueue(frame, Timing(0, 0), 0, new CancellationToken(true)), Is.EqualTo(FrameQueueWaitStatus.Canceled));
        Assert.That(queue.Count, Is.Zero);
        Assert.That(frame.DisposeCount, Is.Zero);
    }

    /// <summary>
    ///     <para>构造带序号与起点的呈现时间。</para>
    ///     <para>Builds a presentation timing with an index and a start.</para>
    /// </summary>
    private static FrameTiming Timing(long frameIndex, long startTicks) =>
        new(frameIndex, frameIndex, 1, 1000, startTicks, 0, TimestampCorrection.None);
}
