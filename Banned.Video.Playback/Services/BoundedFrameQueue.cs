using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>队列中的一个帧条目：帧引用、归一化后的呈现时间与平面字节数。</para>
///     <para>One queued entry: the frame reference, its normalized presentation timing and its plane bytes.</para>
/// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
internal readonly struct QueuedFrame<TFrame> where TFrame : class
{
    /// <summary>
    ///     <para>创建帧条目。</para>
    ///     <para>Creates a queued entry.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>帧引用，不为空。</para>
    ///     <para>The frame reference; not null.</para>
    /// </param>
    /// <param name="timing">
    ///     <para>归一化后的呈现时间。</para>
    ///     <para>The normalized presentation timing.</para>
    /// </param>
    /// <param name="frameBytes">
    ///     <para>该帧持有的平面字节数。</para>
    ///     <para>Plane bytes held by the frame.</para>
    /// </param>
    public QueuedFrame(TFrame frame, in FrameTiming timing, long frameBytes)
    {
        Frame = frame;
        Timing = timing;
        FrameBytes = frameBytes;
    }

    /// <summary>
    ///     <para>帧引用。仅在由队列成功返回的条目上有效。</para>
    ///     <para>The frame reference; valid only on entries the queue returned successfully.</para>
    /// </summary>
    public TFrame Frame { get; }

    /// <summary>
    ///     <para>归一化后的呈现时间。</para>
    ///     <para>The normalized presentation timing.</para>
    /// </summary>
    public FrameTiming Timing { get; }

    /// <summary>
    ///     <para>该帧持有的平面字节数。</para>
    ///     <para>Plane bytes held by the frame.</para>
    /// </summary>
    public long FrameBytes { get; }
}

/// <summary>
///     <para>阻塞式入队等待的结局。</para>
///     <para>The outcome of a blocking enqueue wait.</para>
/// </summary>
internal enum FrameQueueWaitStatus
{
    /// <summary>
    ///     <para>条目已入队。</para>
    ///     <para>The entry was enqueued.</para>
    /// </summary>
    Accepted,

    /// <summary>
    ///     <para>队列已中止：条目未入队，所有权仍在调用方。已在队列中的条目不受影响。</para>
    ///     <para>The queue was aborted: the entry was not enqueued and ownership stays with the caller. Entries already queued are unaffected.</para>
    /// </summary>
    Aborted,

    /// <summary>
    ///     <para>等待被取消令牌中断：条目未入队，所有权仍在调用方。</para>
    ///     <para>The wait was interrupted by the cancellation token: the entry was not enqueued and ownership stays with the caller.</para>
    /// </summary>
    Canceled
}

/// <summary>
///     <para>有界帧队列：环形缓冲，容量即排队帧数上限。队列只搬运帧所有权，从不释放帧。</para>
///     <para>A bounded frame queue backed by a ring buffer whose capacity is the queued-frame limit. The queue only moves frame ownership and never releases frames.</para>
/// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
/// <remarks>
///     <para>
///         所有状态变更都在调用方提供的同步对象上进行；阻塞等待期间释放该锁，因此持锁方不会被等待者拖住。
///         队满的入队等待可被 <c>Abort</c>、<c>CompleteProducer</c> 或取消令牌立即唤醒，不做定时轮询。
///         取消令牌上的唤醒回调需要取得同步对象，因此它的注册与注销一律在锁外进行，只在确实需要阻塞时才注册。
///     </para>
///     <para>
///         All state changes happen on the caller-supplied sync object; blocking waits release that lock, so a lock holder is never held up by waiters.
///         Waits for space are woken immediately by <c>Abort</c>, <c>CompleteProducer</c> or the cancellation token, without timed polling.
///         The wake-up callback registered on the token needs the sync object itself, so it is registered and disposed strictly outside the lock, and only once blocking is really needed.
///     </para>
/// </remarks>
internal sealed class BoundedFrameQueue<TFrame> where TFrame : class
{
    private static readonly Action<object?> PulseCallback = static state => ((BoundedFrameQueue<TFrame>)state!).PulseWaiters();

    private readonly object _gate;
    private readonly QueuedFrame<TFrame>[] _ring;
    private int _head;
    private int _count;
    private int _peakCount;
    private bool _producerCompleted;
    private bool _aborted;
    private int _waitingProducers;

    /// <summary>
    ///     <para>创建有界帧队列。</para>
    ///     <para>Creates a bounded frame queue.</para>
    /// </summary>
    /// <param name="capacity">
    ///     <para>排队帧数上限，至少为 1。</para>
    ///     <para>The queued-frame limit; at least 1.</para>
    /// </param>
    /// <param name="gate">
    ///     <para>保护队列状态的同步对象。调用方可用它把队列状态与自己的状态放在同一把锁下原子更新。</para>
    ///     <para>The sync object protecting queue state. Callers may share it to update queue state and their own state atomically under one lock.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="capacity" /> 小于 1。</para>
    ///     <para><paramref name="capacity" /> is less than 1.</para>
    /// </exception>
    public BoundedFrameQueue(int capacity, object gate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
        _ring = new QueuedFrame<TFrame>[capacity];
    }

    /// <summary>
    ///     <para>排队帧数上限。</para>
    ///     <para>The queued-frame limit.</para>
    /// </summary>
    public int Capacity
    {
        get
        {
            lock (_gate) return _ring.Length;
        }
    }

    /// <summary>
    ///     <para>当前排队帧数。</para>
    ///     <para>Frames currently queued.</para>
    /// </summary>
    public int Count
    {
        get
        {
            lock (_gate) return _count;
        }
    }

    /// <summary>
    ///     <para>入队时记录的最大队深。</para>
    ///     <para>Maximum queue depth recorded at insertion.</para>
    /// </summary>
    internal int PeakCount
    {
        get
        {
            lock (_gate) return _peakCount;
        }
    }

    /// <summary>
    ///     <para>生产端是否已关闭。</para>
    ///     <para>Whether the producer side is closed.</para>
    /// </summary>
    public bool IsProducerCompleted
    {
        get
        {
            lock (_gate) return _producerCompleted;
        }
    }

    /// <summary>
    ///     <para>队列是否已中止。</para>
    ///     <para>Whether the queue was aborted.</para>
    /// </summary>
    public bool IsAborted
    {
        get
        {
            lock (_gate) return _aborted;
        }
    }

    /// <summary>
    ///     <para>当前因队满而等待的生产者数。</para>
    ///     <para>Producers currently waiting because the queue is full.</para>
    /// </summary>
    public int WaitingProducers
    {
        get
        {
            lock (_gate) return _waitingProducers;
        }
    }

    /// <summary>
    ///     <para>尝试入队：队列已满、已中止或生产端已关闭时立即返回 false，帧的所有权不变。</para>
    ///     <para>Tries to enqueue; returns false immediately when the queue is full, aborted or producer-completed, leaving frame ownership unchanged.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待入队的帧。</para>
    ///     <para>The frame to enqueue.</para>
    /// </param>
    /// <param name="timing">
    ///     <para>该帧归一化后的呈现时间。</para>
    ///     <para>The frame's normalized presentation timing.</para>
    /// </param>
    /// <param name="frameBytes">
    ///     <para>该帧持有的平面字节数。</para>
    ///     <para>Plane bytes held by the frame.</para>
    /// </param>
    /// <returns>
    ///     <para>是否已入队。</para>
    ///     <para>Whether the frame was enqueued.</para>
    /// </returns>
    public bool TryEnqueue(TFrame frame, in FrameTiming timing, long frameBytes)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            if (_aborted || _producerCompleted || _count == _ring.Length) return false;
            Push(frame, in timing, frameBytes);
            return true;
        }
    }

    /// <summary>
    ///     <para>入队；队满时阻塞等待空位，直到成功、队列中止或令牌取消。等待期间不持有同步对象。</para>
    ///     <para>Enqueues, blocking for space while the queue is full until it succeeds, the queue is aborted or the token is cancelled. The sync object is not held while waiting.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待入队的帧。</para>
    ///     <para>The frame to enqueue.</para>
    /// </param>
    /// <param name="timing">
    ///     <para>该帧归一化后的呈现时间。</para>
    ///     <para>The frame's normalized presentation timing.</para>
    /// </param>
    /// <param name="frameBytes">
    ///     <para>该帧持有的平面字节数。</para>
    ///     <para>Plane bytes held by the frame.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>用于中断队满等待的令牌。</para>
    ///     <para>A token that interrupts the wait for space.</para>
    /// </param>
    /// <returns>
    ///     <para>已入队为 <see cref="FrameQueueWaitStatus.Accepted" />，此时队列取得帧的所有权；其余结局下所有权仍在调用方。</para>
    ///     <para><see cref="FrameQueueWaitStatus.Accepted" /> once enqueued, at which point the queue owns the frame; ownership otherwise stays with the caller.</para>
    /// </returns>
    public FrameQueueWaitStatus Enqueue(TFrame frame, in FrameTiming timing, long frameBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);

        // 快速路径：有空位（或队列已不可用）时不涉及令牌注册。
        lock (_gate)
        {
            if (_aborted || _producerCompleted) return FrameQueueWaitStatus.Aborted;
            if (cancellationToken.IsCancellationRequested) return FrameQueueWaitStatus.Canceled;
            if (_count < _ring.Length)
            {
                Push(frame, in timing, frameBytes);
                return FrameQueueWaitStatus.Accepted;
            }
        }

        // 队满：确实需要阻塞。唤醒回调的注册与注销都必须在锁外进行——取消回调要拿同一把锁来唤醒等待者，
        // 持锁注销会等待正在执行的回调，而回调又在等这把锁，两者互相等待。
        using CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(PulseCallback, this);
        lock (_gate)
        {
            while (true)
            {
                // 令牌若在注册前已取消，注册会同步触发回调（此时尚无人等待，脉冲落空），所以每轮都重新检查全部条件。
                if (_aborted || _producerCompleted) return FrameQueueWaitStatus.Aborted;
                if (cancellationToken.IsCancellationRequested) return FrameQueueWaitStatus.Canceled;
                if (_count < _ring.Length)
                {
                    Push(frame, in timing, frameBytes);
                    return FrameQueueWaitStatus.Accepted;
                }

                _waitingProducers++;
                try
                {
                    Monitor.Wait(_gate);
                }
                finally
                {
                    _waitingProducers--;
                }
            }
        }
    }

    /// <summary>
    ///     <para>查看队首而不取出。</para>
    ///     <para>Looks at the head without taking it.</para>
    /// </summary>
    /// <param name="entry">
    ///     <para>队首条目；队列为空时为默认值。</para>
    ///     <para>The head entry; the default value when the queue is empty.</para>
    /// </param>
    /// <returns>
    ///     <para>队列非空时为 true。</para>
    ///     <para>True when the queue is not empty.</para>
    /// </returns>
    public bool TryPeek(out QueuedFrame<TFrame> entry)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                entry = default;
                return false;
            }
            entry = _ring[_head];
            return true;
        }
    }

    /// <summary>
    ///     <para>尝试出队并唤醒等待空位的生产者。队列中止后仍可出队，已排队帧不会丢失。</para>
    ///     <para>Tries to dequeue and wakes producers waiting for space. Dequeueing still works after an abort, so queued frames are never lost.</para>
    /// </summary>
    /// <param name="entry">
    ///     <para>出队的条目，调用方取得帧的所有权；队列为空时为默认值。</para>
    ///     <para>The dequeued entry, whose frame ownership passes to the caller; the default value when the queue is empty.</para>
    /// </param>
    /// <returns>
    ///     <para>是否取出了一帧。</para>
    ///     <para>Whether a frame was taken.</para>
    /// </returns>
    public bool TryDequeue(out QueuedFrame<TFrame> entry)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                entry = default;
                return false;
            }

            entry = Take();
            if (_waitingProducers > 0) Monitor.PulseAll(_gate);
            return true;
        }
    }

    /// <summary>
    ///     <para>关闭生产端并唤醒全部等待者。之后不再接受入队；已排队帧仍可出队。</para>
    ///     <para>Closes the producer side and wakes all waiters. Enqueueing is refused afterwards; queued frames can still be dequeued.</para>
    /// </summary>
    public void CompleteProducer()
    {
        lock (_gate)
        {
            _producerCompleted = true;
            if (_waitingProducers > 0) Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    ///     <para>中止队列并唤醒全部等待者。之后不再接受入队；已在队列中的帧保留给清理方出队，不会丢失。</para>
    ///     <para>Aborts the queue and wakes all waiters. Enqueueing is refused afterwards; frames already queued stay available for the cleaner to dequeue and are never lost.</para>
    /// </summary>
    public void Abort()
    {
        lock (_gate)
        {
            _aborted = true;
            if (_waitingProducers > 0) Monitor.PulseAll(_gate);
        }
    }

    private void Push(TFrame frame, in FrameTiming timing, long frameBytes)
    {
        _ring[(_head + _count) % _ring.Length] = new QueuedFrame<TFrame>(frame, in timing, frameBytes);
        _count++;
        _peakCount = Math.Max(_peakCount, _count);
    }

    private QueuedFrame<TFrame> Take()
    {
        QueuedFrame<TFrame> entry = _ring[_head];
        // 清空槽位，避免环形缓冲在空置期间继续持有帧引用。
        _ring[_head] = default;
        _head = (_head + 1) % _ring.Length;
        _count--;
        return entry;
    }

    private void PulseWaiters()
    {
        lock (_gate) Monitor.PulseAll(_gate);
    }
}
