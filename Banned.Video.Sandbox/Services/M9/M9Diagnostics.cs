namespace Banned.Video.Sandbox.Services.M9;

/// <summary>
///     <para>M9 环形诊断事件类别（全值类型，零热路径字符串分配）。</para>
///     <para>Event kind for the M9 diagnostic ring buffer (value-type only, zero hot-path string allocations).</para>
/// </summary>
internal enum M9DiagEventKind : byte
{
    /// <summary>
    ///     <para>空槽位。</para>
    ///     <para>Empty slot.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>帧已提交给呈现端。</para>
    ///     <para>Frame submitted to the presenter.</para>
    /// </summary>
    Submitted,

    /// <summary>
    ///     <para>帧已确认呈现交付。</para>
    ///     <para>Frame presentation delivery confirmed.</para>
    /// </summary>
    Delivered,

    /// <summary>
    ///     <para>帧在呈现前被拒绝。</para>
    ///     <para>Frame rejected before presentation.</para>
    /// </summary>
    Rejected,

    /// <summary>
    ///     <para>帧呈现失败。</para>
    ///     <para>Frame presentation failed.</para>
    /// </summary>
    Failed,

    /// <summary>
    ///     <para>窗口发起停止流程。</para>
    ///     <para>Shutdown requested.</para>
    /// </summary>
    StopRequested,

    /// <summary>
    ///     <para>优雅音频淡出完成。</para>
    ///     <para>Graceful audio fade-out completed.</para>
    /// </summary>
    GracefulStopDone,

    /// <summary>
    ///     <para>双轨播放会话已销毁。</para>
    ///     <para>Playback session disposed.</para>
    /// </summary>
    SessionDisposed,

    /// <summary>
    ///     <para>双轨播放会话回收超时或失败。</para>
    ///     <para>Playback session disposal timed out or failed.</para>
    /// </summary>
    SessionDisposeFailed,

    /// <summary>
    ///     <para>共享或回读呈现目标已分离。</para>
    ///     <para>Shared or readback visual target detached.</para>
    /// </summary>
    VisualDetached,

    /// <summary>
    ///     <para>已清空视图 FrameTick 引用。</para>
    ///     <para>View FrameTick reference cleared.</para>
    /// </summary>
    FrameTickCleared
}

/// <summary>
///     <para>呈现路径轻量枚举（供无 Avalonia 依赖的环形诊断缓冲使用）。</para>
///     <para>Lightweight presentation path enum for Avalonia-free diagnostic ring storage.</para>
/// </summary>
internal enum M9DiagPath : byte
{
    /// <summary>
    ///     <para>无呈现路径。</para>
    ///     <para>No presentation path.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>GPU 共享纹理直出合成。</para>
    ///     <para>GPU shared texture composition.</para>
    /// </summary>
    GpuShared,

    /// <summary>
    ///     <para>CPU 兼容回读路径。</para>
    ///     <para>CPU compatibility readback path.</para>
    /// </summary>
    CpuReadback
}

/// <summary>
///     <para>单条调度/呈现诊断事件（全值类型，零堆分配）。</para>
///     <para>Single scheduling or presentation diagnostic event (value type only, zero heap allocation).</para>
/// </summary>
internal readonly record struct M9DiagEvent(
    long MonotonicTicks,
    M9DiagEventKind EventKind,
    long FrameIndex,
    long? RawPts,
    long? NormalizedStartTicks,
    long? AudioMediaTicks,
    double TickGapMs,
    double DueToSubmitMs,
    double SubmitToDeliveredMs,
    double DeliveredSkewMs,
    double AudioQueryMs,
    long LateSkippedDelta,
    M9DiagPath PresentationPath);

/// <summary>
///     <para>单分段耗时的有界 1 ms 直方图汇总（中位数 / P95 / 最大值）。</para>
///     <para>Bounded 1 ms histogram summary (median, P95, max) for one timing breakdown metric.</para>
/// </summary>
internal readonly record struct M9MetricSummary(long Count, double? MedianMs, double? P95Ms, double? MaxMs);

/// <summary>
///     <para>整次运行中最大绝对确认偏差时刻的现场快照。</para>
///     <para>Snapshot captured at the peak absolute confirmed skew during the run.</para>
/// </summary>
internal readonly record struct M9MaxSkewSnapshot(
    long FrameIndex,
    long AtMs,
    double DeliveredSkewMs,
    double DueToSubmitMs,
    double SubmitToDeliveredMs,
    double TickGapMs,
    double AudioQueryMs,
    long LateSkippedTotal);

/// <summary>
///     <para>退出时写入报告的诊断摘要（含分段统计、最大偏差快照与末段最多 32 条事件）。</para>
///     <para>Diagnostic summary emitted to the terminal report (breakdown metrics, peak skew snapshot and up to 32 trailing events).</para>
/// </summary>
internal readonly record struct M9DiagnosticsSummary(
    int RingCapacity,
    long TotalEvents,
    M9MetricSummary DueToSubmit,
    M9MetricSummary SubmitToDelivered,
    M9MetricSummary TickGap,
    M9MetricSummary RenderTimerGap,
    M9MetricSummary AudioQuery,
    M9MaxSkewSnapshot? MaxSkew,
    M9DiagEvent[] TailEvents);

/// <summary>
///     <para>固定 256 槽位环形诊断缓冲与分段有界直方图：热路径零分配、零文件 IO，退出时一次性导出摘要。</para>
///     <para>Fixed 256-slot diagnostic ring buffer with bounded breakdown histograms: zero hot-path allocation or I/O, exported once at shutdown.</para>
/// </summary>
internal sealed class M9DiagnosticRing
{
    /// <summary>
    ///     <para>环形缓冲固定容量（条）。</para>
    ///     <para>Fixed diagnostic ring capacity in events.</para>
    /// </summary>
    internal const int Capacity = 256;

    private readonly M9DiagEvent[] _ring = new M9DiagEvent[Capacity];
    private readonly BoundedMetric _dueToSubmit = new(signed: true);
    private readonly BoundedMetric _submitToDelivered = new(signed: false);
    private readonly BoundedMetric _tickGap = new(signed: false);
    private readonly BoundedMetric _renderTimerGap = new(signed: false);
    private readonly BoundedMetric _audioQuery = new(signed: false);

    private long _totalEvents;
    private int _head;
    private M9MaxSkewSnapshot? _maxSkew;

    /// <summary>
    ///     <para>已记录的总事件数。</para>
    ///     <para>Total events recorded so far.</para>
    /// </summary>
    internal long TotalEvents => _totalEvents;

    /// <summary>
    ///     <para>记录单次实际节拍间隔、底层定时器原始回调间隔与最近一次设备位置查询耗时（每个有效 Tick 只计一次）。</para>
    ///     <para>Records per-tick interval, raw render timer callback interval and latest device query duration once per active Tick.</para>
    /// </summary>
    internal void RecordTick(double tickGapMs, double audioQueryMs, double renderTimerGapMs = double.NaN)
    {
        if (double.IsFinite(tickGapMs)) _tickGap.Add(tickGapMs);
        if (double.IsFinite(renderTimerGapMs)) _renderTimerGap.Add(renderTimerGapMs);
        if (double.IsFinite(audioQueryMs)) _audioQuery.Add(audioQueryMs);
    }

    /// <summary>
    ///     <para>写入一条事件并按事件类别无重复地更新分段直方图；仅当 <paramref name="isValidSyncSample" /> 为真时更新最大确认偏差快照。</para>
    ///     <para>Records an event and updates breakdown histograms without double-counting; updates peak confirmed skew only when <paramref name="isValidSyncSample" /> is true.</para>
    /// </summary>
    internal void Record(in M9DiagEvent ev, long atMs, long lateSkippedTotal, bool isValidSyncSample = false)
    {
        _ring[_head] = ev;
        _head = (_head + 1) % Capacity;
        _totalEvents++;

        if (ev.EventKind == M9DiagEventKind.Submitted && double.IsFinite(ev.DueToSubmitMs))
            _dueToSubmit.Add(ev.DueToSubmitMs);

        if (ev.EventKind == M9DiagEventKind.Delivered && isValidSyncSample)
        {
            if (double.IsFinite(ev.SubmitToDeliveredMs)) _submitToDelivered.Add(ev.SubmitToDeliveredMs);
            if (double.IsFinite(ev.DeliveredSkewMs) &&
                (_maxSkew is null || Math.Abs(ev.DeliveredSkewMs) > Math.Abs(_maxSkew.Value.DeliveredSkewMs)))
            {
                _maxSkew = new M9MaxSkewSnapshot(
                    ev.FrameIndex,
                    atMs,
                    ev.DeliveredSkewMs,
                    ev.DueToSubmitMs,
                    ev.SubmitToDeliveredMs,
                    ev.TickGapMs,
                    ev.AudioQueryMs,
                    lateSkippedTotal);
            }
        }
    }

    /// <summary>
    ///     <para>按时间正序复制最近不超过目标长度的事件快照。</para>
    ///     <para>Copies up to the destination length of the most recent events in chronological order.</para>
    /// </summary>
    internal int CopyLatest(Span<M9DiagEvent> destination)
    {
        int available = (int)Math.Min(_totalEvents, Capacity);
        int count = Math.Min(destination.Length, available);
        int start = (_head - count + Capacity) % Capacity;
        for (int i = 0; i < count; i++)
            destination[i] = _ring[(start + i) % Capacity];
        return count;
    }

    /// <summary>
    ///     <para>退出时一次性汇总分段指标、最大偏差快照与末段最多 <paramref name="maxTailEvents" /> 条事件。</para>
    ///     <para>Builds the terminal diagnostic summary with breakdown metrics, peak skew snapshot and up to <paramref name="maxTailEvents" /> trailing events.</para>
    /// </summary>
    internal M9DiagnosticsSummary Summarize(int maxTailEvents = 32)
    {
        int available = (int)Math.Min(_totalEvents, Capacity);
        int count = Math.Min(Math.Max(0, maxTailEvents), available);
        var tail = count > 0 ? new M9DiagEvent[count] : [];
        if (count > 0) CopyLatest(tail);
        return new M9DiagnosticsSummary(
            Capacity,
            _totalEvents,
            _dueToSubmit.Summarize(),
            _submitToDelivered.Summarize(),
            _tickGap.Summarize(),
            _renderTimerGap.Summarize(),
            _audioQuery.Summarize(),
            _maxSkew,
            tail);
    }

    /// <summary>
    ///     <para>恒定内存 1 ms 有界直方图，支持有符号（[-500, +500] ms）或非负（[0, 1000] ms）分段耗时。</para>
    ///     <para>Constant-memory 1 ms bounded histogram supporting signed ([-500, +500] ms) or non-negative ([0, 1000] ms) timing metrics.</para>
    /// </summary>
    private sealed class BoundedMetric(bool signed)
    {
        private const int MaxIndex = 1000;
        private readonly int _offset = signed ? 500 : 0;
        private readonly long[] _buckets = new long[MaxIndex + 1];
        private long _count, _underflow;
        private double _min = double.PositiveInfinity;
        private double _max = double.NegativeInfinity;

        /// <summary>
        ///     <para>记录单个有限毫秒样本。</para>
        ///     <para>Records one finite millisecond sample.</para>
        /// </summary>
        internal void Add(double valueMs)
        {
            _count++;
            if (valueMs < _min) _min = valueMs;
            if (valueMs > _max) _max = valueMs;
            int idx = (int)Math.Clamp(Math.Round(valueMs) + _offset, int.MinValue / 2, int.MaxValue / 2);
            if (idx < 0) _underflow++;
            else if (idx <= MaxIndex) _buckets[idx]++;
        }

        /// <summary>
        ///     <para>计算中位数、P95 与最大值。</para>
        ///     <para>Computes median, P95 and maximum.</para>
        /// </summary>
        internal M9MetricSummary Summarize()
        {
            if (_count == 0) return new M9MetricSummary(0, null, null, null);
            double low = Lookup((_count + 1) / 2);
            double high = Lookup((_count + 2) / 2);
            double p95 = Lookup(Math.Max(1L, (long)Math.Ceiling(_count * 0.95)));
            return new M9MetricSummary(_count, (low + high) * 0.5, p95, _max);
        }

        /// <summary>
        ///     <para>按 1 基秩查询分位值（毫秒）。</para>
        ///     <para>Looks up a 1-based rank value in milliseconds.</para>
        /// </summary>
        private double Lookup(long rank)
        {
            long acc = _underflow;
            if (acc >= rank) return _min;
            for (int i = 0; i <= MaxIndex; i++)
            {
                acc += _buckets[i];
                if (acc >= rank) return i - _offset;
            }
            return _max;
        }
    }
}
