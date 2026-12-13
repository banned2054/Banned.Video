namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>播放会话统计的只读快照。所有值取自同一时刻的会话状态；计数器为累计值，深度与引用为瞬时值。</para>
///     <para>A read-only snapshot of playback session statistics. Every value is taken from the session state at one instant; counters are cumulative, depths and references are instantaneous.</para>
/// </summary>
internal readonly record struct PlaybackStatistics
{
    /// <summary>
    ///     <para>已从帧源取得的帧数。</para>
    ///     <para>Frames obtained from the frame source.</para>
    /// </summary>
    public long FramesRead { get; init; }

    /// <summary>
    ///     <para>已成功入队的帧数。</para>
    ///     <para>Frames successfully enqueued.</para>
    /// </summary>
    public long FramesEnqueued { get; init; }

    /// <summary>
    ///     <para>因多帧同时到期而被最新到期帧取代、逐一释放的帧数。</para>
    ///     <para>Frames released one by one because several frames were due at once and only the latest was submitted.</para>
    /// </summary>
    public long LateSkippedFrames { get; init; }

    /// <summary>
    ///     <para>被提交端拒绝或暂存后被宿主拒绝的唯一帧数；后者也计入 <see cref="SubmittedFrames" />。</para>
    ///     <para>Unique frames rejected by the submitter or by the host after staging. The latter also count in <see cref="SubmittedFrames" />.</para>
    /// </summary>
    public long RejectedFrames { get; init; }

    /// <summary>
    ///     <para>被新提交帧覆盖时尚未按所选交付方式确认、且未被拒绝的已提交帧数。</para>
    ///     <para>Non-rejected submitted frames that were still unconfirmed in the selected delivery mode when overwritten by a newer submission.</para>
    /// </summary>
    public long UnpresentedReplacedFrames { get; init; }

    /// <summary>
    ///     <para>被提交端接受的帧数；同一帧重试成功只计一次。</para>
    ///     <para>Frames accepted by the submitter; a retried frame is counted once.</para>
    /// </summary>
    public long SubmittedFrames { get; init; }

    /// <summary>
    ///     <para>经 <c>NotifyPresented</c> 确认的已提交帧数，重复通知不重复计数。</para>
    ///     <para>Submitted frames confirmed by <c>NotifyPresented</c>; repeated notifications are not counted twice.</para>
    /// </summary>
    public long PresentedFrames { get; init; }

    /// <summary>
    ///     <para>经 <c>NotifyReadback</c> 确认的已提交帧数，重复通知不重复计数。</para>
    ///     <para>Submitted frames confirmed by <c>NotifyReadback</c>; repeated notifications are not counted twice.</para>
    /// </summary>
    public long ReadbackFrames { get; init; }

    /// <summary>
    ///     <para>当前排队帧数。</para>
    ///     <para>Frames currently queued.</para>
    /// </summary>
    public int QueueDepth { get; init; }

    /// <summary>
    ///     <para>会话期间排队帧数的峰值。</para>
    ///     <para>Peak queued frames during the session.</para>
    /// </summary>
    public int PeakQueueDepth { get; init; }

    /// <summary>
    ///     <para>排队帧数上限。</para>
    ///     <para>Upper bound of queued frames.</para>
    /// </summary>
    public int QueueCapacity { get; init; }

    /// <summary>
    ///     <para>已从帧源取得、尚未 <c>Dispose</c> 的帧数。</para>
    ///     <para>Frames obtained from the source that have not been disposed yet.</para>
    /// </summary>
    public int OutstandingReferences { get; init; }

    /// <summary>
    ///     <para>其中由生产者持有（已取得、尚未入队）的帧数。</para>
    ///     <para>Outstanding frames held by the producer (obtained but not enqueued yet).</para>
    /// </summary>
    public int ProducerHeldReferences { get; init; }

    /// <summary>
    ///     <para>其中由消费者持有（已出队、尚未释放）的帧数。</para>
    ///     <para>Outstanding frames held by the consumer (dequeued but not released yet).</para>
    /// </summary>
    public int ConsumerHeldReferences { get; init; }

    /// <summary>
    ///     <para>未释放帧所持平面字节数的峰值。</para>
    ///     <para>Peak plane bytes held by undisposed frames.</para>
    /// </summary>
    public long PeakHeldBytes { get; init; }

    /// <summary>
    ///     <para>时间戳未知、用上一帧已知时长推算的帧数。</para>
    ///     <para>Frames with an unknown timestamp inferred from the previous frame's known duration.</para>
    /// </summary>
    public long MissingTimestampsLastDuration { get; init; }

    /// <summary>
    ///     <para>时间戳未知、用有效标称帧间隔推算的帧数。</para>
    ///     <para>Frames with an unknown timestamp inferred from the valid nominal frame interval.</para>
    /// </summary>
    public long MissingTimestampsNominalRate { get; init; }

    /// <summary>
    ///     <para>与上一帧时间戳相同的帧数。</para>
    ///     <para>Frames whose timestamp equals the previous frame's.</para>
    /// </summary>
    public long DuplicateTimestamps { get; init; }

    /// <summary>
    ///     <para>时间戳回退的帧数。</para>
    ///     <para>Frames whose timestamp regressed.</para>
    /// </summary>
    public long RegressedTimestamps { get; init; }

    /// <summary>
    ///     <para>因会话号过期而被忽略的通知次数。</para>
    ///     <para>Notifications ignored because their session id was stale.</para>
    /// </summary>
    public long StaleNotifications { get; init; }

    /// <summary>
    ///     <para>生产端是否已完成（读到结束或关闭）。</para>
    ///     <para>Whether the producer side has completed (end of stream read or the side closed).</para>
    /// </summary>
    public bool ProducerCompleted { get; init; }

    /// <summary>
    ///     <para>最近从帧源取得的帧序号，生产端完成后即末帧序号；尚无帧时为 -1。</para>
    ///     <para>Index of the most recently read frame, which is the last frame once the producer side has completed; -1 before any frame.</para>
    /// </summary>
    public long LastFrameIndex { get; init; }

    /// <summary>
    ///     <para>末帧是否已被提交端接受；生产端完成前恒为 false。</para>
    ///     <para>Whether the last frame has been accepted by the submitter; always false before the producer side completes.</para>
    /// </summary>
    public bool LastFrameSubmitted { get; init; }

    /// <summary>
    ///     <para>末帧交付是否已按 <c>DeliveryConfirmation</c> 确认；生产端完成前恒为 false。</para>
    ///     <para>Whether the last frame's delivery is confirmed per <c>DeliveryConfirmation</c>; always false before the producer side completes.</para>
    /// </summary>
    public bool LastFrameConfirmed { get; init; }

    /// <summary>
    ///     <para>末帧保持结束的媒体时刻（滴答），上限为 <see cref="long.MaxValue" />；末帧尚未确定时为 -1。</para>
    ///     <para>Media time in ticks when the final hold expires, capped at <see cref="long.MaxValue" />. It is -1 until the last frame is known.</para>
    /// </summary>
    public long EndHoldUntilTicks { get; init; }

    /// <summary>
    ///     <para>首个故障原因；仅 <c>Faulted</c> 终态时非空。</para>
    ///     <para>The first fault cause; non-null only in the <c>Faulted</c> terminal state.</para>
    /// </summary>
    public PlaybackFault? Fault { get; init; }

    /// <summary>
    ///     <para>清理阶段记录的附加错误，不覆盖 <see cref="Fault" /> 中的首个原因。</para>
    ///     <para>An additional error recorded during cleanup that never replaces the first cause in <see cref="Fault" />.</para>
    /// </summary>
    public PlaybackFault? CleanupFault { get; init; }

    /// <summary>
    ///     <para>终态通知已发出的次数，只能为 0 或 1。</para>
    ///     <para>How many times the terminal notification was issued; either 0 or 1.</para>
    /// </summary>
    public int TerminalNotifications { get; init; }

    /// <summary>
    ///     <para>当前因队满而等待入队的生产者数。</para>
    ///     <para>Producers currently waiting to enqueue because the queue is full.</para>
    /// </summary>
    public int WaitingProducers { get; init; }
}
