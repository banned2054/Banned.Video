namespace Banned.Video.Playback;

/// <summary>
///     <para>播放会话的生命周期状态。任一活动状态都可经取消或故障直接进入终态；三个终态互斥，进入后不再改变。</para>
///     <para>Lifecycle state of a playback session. Any active state may go straight to a terminal state via cancellation or a fault; the three terminal states are mutually exclusive and never change once entered.</para>
/// </summary>
internal enum PlaybackState
{
    /// <summary>
    ///     <para>生产者线程正在打开帧源。</para>
    ///     <para>The producer thread is opening the frame source.</para>
    /// </summary>
    Opening,

    /// <summary>
    ///     <para>帧源已打开，首帧尚未被呈现端取出，媒体时间原点尚未确立。</para>
    ///     <para>The frame source is open, but the first frame has not been taken by the presenter and the media time origin is not established yet.</para>
    /// </summary>
    Priming,

    /// <summary>
    ///     <para>首帧已被取出，呈现端按媒体时间调度。</para>
    ///     <para>The first frame has been taken and the presenter schedules by media time.</para>
    /// </summary>
    Running,

    /// <summary>
    ///     <para>生产端已完成，仍在呈现已排队的帧并等待末帧交付。</para>
    ///     <para>The producer side is complete; queued frames are still being presented while the last frame's delivery is pending.</para>
    /// </summary>
    Draining,

    /// <summary>
    ///     <para>终态：末帧交付已确认且保持时长已过。</para>
    ///     <para>Terminal: the last frame's delivery is confirmed and its hold duration has elapsed.</para>
    /// </summary>
    Ended,

    /// <summary>
    ///     <para>终态：被主动取消。</para>
    ///     <para>Terminal: stopped by an explicit cancellation.</para>
    /// </summary>
    Canceled,

    /// <summary>
    ///     <para>终态：发生故障，首个原因保存在 <see cref="PlaybackFault" />。</para>
    ///     <para>Terminal: a fault occurred; the first cause is kept in the <see cref="PlaybackFault" />.</para>
    /// </summary>
    Faulted
}

/// <summary>
///     <para>播放故障发生的阶段。</para>
///     <para>The stage in which a playback fault occurred.</para>
/// </summary>
internal enum PlaybackFaultStage
{
    /// <summary>
    ///     <para>打开帧源。</para>
    ///     <para>Opening the frame source.</para>
    /// </summary>
    Open,

    /// <summary>
    ///     <para>从帧源读取。</para>
    ///     <para>Reading from the frame source.</para>
    /// </summary>
    Read,

    /// <summary>
    ///     <para>时间戳换算与归一化。</para>
    ///     <para>Timestamp conversion and normalization.</para>
    /// </summary>
    Timeline,

    /// <summary>
    ///     <para>向提交端提交帧。</para>
    ///     <para>Submitting a frame to the submitter.</para>
    /// </summary>
    Submit,

    /// <summary>
    ///     <para>等待末帧交付确认。</para>
    ///     <para>Waiting for the last frame's delivery confirmation.</para>
    /// </summary>
    EndDelivery,

    /// <summary>
    ///     <para>清理与释放。</para>
    ///     <para>Cleanup and release.</para>
    /// </summary>
    Cleanup,

    /// <summary>
    ///     <para>调度核心内部错误。</para>
    ///     <para>An internal error of the scheduling core.</para>
    /// </summary>
    Internal
}

/// <summary>
///     <para>播放过程中记录的首个故障原因。</para>
///     <para>The first fault cause recorded during playback.</para>
/// </summary>
/// <param name="Stage">
///     <para>故障发生的阶段。</para>
///     <para>The stage where the fault occurred.</para>
/// </param>
/// <param name="Message">
///     <para>人可读的故障说明，写明停在哪一步。</para>
///     <para>A human-readable fault description that names the step it stopped at.</para>
/// </param>
/// <param name="Exception">
///     <para>引发故障的异常；没有底层异常时为 <see langword="null" />。</para>
///     <para>The exception that caused the fault; <see langword="null" /> when there is no underlying exception.</para>
/// </param>
/// <param name="NativeErrorCode">
///     <para>原生错误码；非原生故障为 0。</para>
///     <para>Native error code; 0 for non-native faults.</para>
/// </param>
internal sealed record PlaybackFault(PlaybackFaultStage Stage, string Message, Exception? Exception, int NativeErrorCode);

/// <summary>
///     <para>判定末帧「交付已确认」所依据的通知方式。</para>
///     <para>The notification that counts as the last frame's delivery confirmation.</para>
/// </summary>
internal enum PlaybackDeliveryConfirmation
{
    /// <summary>
    ///     <para>窗口呈现：末帧经 <c>NotifyPresented</c> 确认。</para>
    ///     <para>Window presentation: the last frame is confirmed through <c>NotifyPresented</c>.</para>
    /// </summary>
    Presented,

    /// <summary>
    ///     <para>离屏回读：末帧经 <c>NotifyReadback</c> 确认。</para>
    ///     <para>Offscreen readback: the last frame is confirmed through <c>NotifyReadback</c>.</para>
    /// </summary>
    Readback
}

/// <summary>
///     <para>播放调度核心的选项。</para>
///     <para>Options of the playback scheduling core.</para>
/// </summary>
internal sealed class PlaybackCoreOptions
{
    /// <summary>
    ///     <para>排队帧数的默认上限。</para>
    ///     <para>Default upper bound of queued frames.</para>
    /// </summary>
    public const int DefaultQueueCapacity = 4;

    /// <summary>
    ///     <para>排队帧数上限，至少为 1；队满时生产者等待而不是继续预读。</para>
    ///     <para>Upper bound of queued frames, at least 1; the producer waits instead of reading ahead when the queue is full.</para>
    /// </summary>
    public int QueueCapacity { get; init; } = DefaultQueueCapacity;

    /// <summary>
    ///     <para>判定末帧交付已确认所依据的通知方式。</para>
    ///     <para>The notification that counts as the last frame's delivery confirmation.</para>
    /// </summary>
    public PlaybackDeliveryConfirmation DeliveryConfirmation { get; init; } = PlaybackDeliveryConfirmation.Presented;

    /// <summary>
    ///     <para>末帧提交后的交付确认期限，按扣除暂停的单调滴答计，必须为正。</para>
    ///     <para>Positive last-frame delivery deadline in monotonic ticks excluding suspension.</para>
    /// </summary>
    public long DeliveryTimeoutTicks { get; init; } = TimeSpan.FromSeconds(10).Ticks;

    /// <summary>
    ///     <para>音频设备位置采样的最大允许间隔（100 ns 刻度），默认 100 ms；移动宿主存在渲染冷启动停顿时可按实测上限适度放宽。</para>
    ///     <para>Maximum allowed interval between audio device position samples in 100 ns ticks (default 100 ms); may be boundedly raised for mobile cold-start render stalls.</para>
    /// </summary>
    public long AudioClockTimeoutTicks { get; init; } = TimeSpan.TicksPerSecond / 10;
}

/// <summary>
///     <para>单次呈现节拍的结果类别。</para>
///     <para>Outcome category of a single presentation tick.</para>
/// </summary>
internal enum PlaybackTickKind
{
    /// <summary>
    ///     <para>本节拍有一帧被提交端接受，宿主应随后呈现或回读。</para>
    ///     <para>A frame was accepted by the submitter in this tick; the host should present or read it back next.</para>
    /// </summary>
    FrameSubmitted,

    /// <summary>
    ///     <para>没有到期帧，宿主保持现有画面。</para>
    ///     <para>No frame is due; the host keeps the current picture.</para>
    /// </summary>
    NoDueFrame,

    /// <summary>
    ///     <para>待提交帧仍在等待 GPU，宿主下一节拍重试。</para>
    ///     <para>The pending frame is still waiting for the GPU; the host retries on the next tick.</para>
    /// </summary>
    Busy,

    /// <summary>
    ///     <para>终态：自然结束。</para>
    ///     <para>Terminal: ended naturally.</para>
    /// </summary>
    Ended,

    /// <summary>
    ///     <para>终态：已取消。</para>
    ///     <para>Terminal: canceled.</para>
    /// </summary>
    Canceled,

    /// <summary>
    ///     <para>终态：故障。</para>
    ///     <para>Terminal: faulted.</para>
    /// </summary>
    Faulted
}

/// <summary>
///     <para>单次呈现节拍的结果。</para>
///     <para>The result of a single presentation tick.</para>
/// </summary>
/// <param name="Kind">
///     <para>结果类别。</para>
///     <para>The outcome category.</para>
/// </param>
/// <param name="FrameIndex">
///     <para><see cref="PlaybackTickKind.FrameSubmitted" /> 或 <see cref="PlaybackTickKind.Busy" /> 时为对应帧序号，其余为 -1。</para>
///     <para>The frame index for <see cref="PlaybackTickKind.FrameSubmitted" /> or <see cref="PlaybackTickKind.Busy" />; -1 otherwise.</para>
/// </param>
/// <param name="NextDueTicks">
///     <para>下一帧到期的媒体时刻（滴答）；没有排队帧或结果与到期无关时为 -1。</para>
///     <para>Media time in ticks when the next frame becomes due; -1 when no frame is queued or the outcome is unrelated to due times.</para>
/// </param>
/// <param name="Fault">
///     <para>仅 <see cref="PlaybackTickKind.Faulted" /> 时非空。</para>
///     <para>Non-null only for <see cref="PlaybackTickKind.Faulted" />.</para>
/// </param>
/// <remarks>
///     <para>
///         <see cref="PlaybackTickKind.Busy" /> 表示待提交帧原样保留，不重复计交付；
///         进入终态后重复调用 <c>Tick</c> 持续返回同一终态类别。
///     </para>
///     <para>
///         <see cref="PlaybackTickKind.Busy" /> means the pending frame is kept as is and its delivery is not counted twice;
///         after a terminal state, repeated <c>Tick</c> calls keep returning the same terminal kind.
///     </para>
/// </remarks>
internal readonly record struct PlaybackTickResult(PlaybackTickKind Kind, long FrameIndex, long NextDueTicks, PlaybackFault? Fault);
