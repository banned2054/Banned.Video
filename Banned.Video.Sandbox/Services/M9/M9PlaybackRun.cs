using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Sandbox.Services.M9;

/// <summary>
///     <para>M9 桌面播放运行的终态类别。</para>
///     <para>Terminal outcome kind of an M9 desktop playback run.</para>
/// </summary>
internal enum M9TerminalKind
{
    /// <summary>
    ///     <para>自然播放至媒体结束。</para>
    ///     <para>Played naturally to the end of the media.</para>
    /// </summary>
    NaturalEnd,

    /// <summary>
    ///     <para>达到命令行指定的有效播放时长上限。</para>
    ///     <para>Reached the specified effective playback duration limit.</para>
    /// </summary>
    DurationLimit,

    /// <summary>
    ///     <para>达到命令行指定的已确认呈现帧数上限。</para>
    ///     <para>Reached the specified confirmed presented frame limit.</para>
    /// </summary>
    FrameLimit,

    /// <summary>
    ///     <para>用户提前关闭窗口。</para>
    ///     <para>Closed early by the user window close.</para>
    /// </summary>
    WindowClosed,

    /// <summary>
    ///     <para>外部或内部取消。</para>
    ///     <para>Canceled externally or internally.</para>
    /// </summary>
    Canceled,

    /// <summary>
    ///     <para>播放、设备、呈现、验证或清理发生故障。</para>
    ///     <para>Faulted during playback, output, presentation, validation or cleanup.</para>
    /// </summary>
    Faulted
}

/// <summary>
///     <para>有界同步统计的只读摘要，明确标注为软件调度偏差而非物理声画偏差，并包含直方图量化精度、溢出统计及首末一分钟媒体时间窗口中位数差。</para>
///     <para>Read-only summary of bounded synchronization statistics, explicitly labeled as software scheduling skew with histogram quantization, overflow counts and first/last 60-second median drift.</para>
/// </summary>
internal readonly record struct M9SyncSummary(
    long ValidSamples,
    double? SignedMedianMs,
    double? AbsP95Ms,
    double? AbsMaxMs,
    double? MinMs,
    double? MaxMs,
    double? FirstMinuteMedianMs,
    double? LastMinuteMedianMs,
    double? DriftMs,
    double HistogramQuantizationMs,
    long OverflowLowCount,
    long OverflowHighCount,
    bool OverflowTruncated,
    long PrebufferOrWaitingSamples,
    long PausedSamples,
    long InvalidClockSamples,
    long MonotonicHandoffSamples);

/// <summary>
///     <para>固定内存占用的软件调度偏差统计器：采用 1 ms 分辨率全局有界直方图与按媒体时间划分的首末 60 秒有界直方图窗口，支持 2h22m 以上长片零逐帧堆增长。</para>
///     <para>Constant-memory software scheduling skew tracker using a 1 ms global bounded histogram and media-time first/last 60-second bounded histogram windows, safe for multi-hour media without per-frame allocation.</para>
/// </summary>
internal sealed class M9SyncStatistics
{
    private const int HalfRangeMs = 500;
    private const int BucketCount = HalfRangeMs * 2 + 1;
    private const int WindowSeconds = 60;

    private sealed class SecondHistogramSlot
    {
        public readonly int[] Buckets = new int[BucketCount];
        public long Second = -1;
        public long Count;
        public long Underflow;
        public long Overflow;
        public double MinMs = double.PositiveInfinity;
        public double MaxMs = double.NegativeInfinity;
    }

    private readonly long[] _buckets = new long[BucketCount];
    private readonly long[] _absBuckets = new long[HalfRangeMs + 2];
    private readonly long[] _firstMinBuckets = new long[BucketCount];
    private readonly SecondHistogramSlot[] _lastMinSlots = new SecondHistogramSlot[WindowSeconds];

    private long _validSamples;
    private long _underflow;
    private long _overflow;
    private long _firstMinCount;
    private long _firstMinUnderflow;
    private long _firstMinOverflow;
    private double _firstMinMinMs = double.PositiveInfinity;
    private double _firstMinMaxMs = double.NegativeInfinity;
    private long _prebufferOrWaiting;
    private long _paused;
    private long _invalidClock;
    private long _monotonicHandoff;
    private bool _hasFirstMediaTime;
    private double _firstMediaTimeMs;
    private long _maxRelativeSecond;
    private double _minMs = double.PositiveInfinity;
    private double _maxMs = double.NegativeInfinity;
    private double _absMaxMs;

    /// <summary>
    ///     <para>初始化有界同步统计器并预分配 60 个滚动秒级直方图槽位。</para>
    ///     <para>Initializes the bounded synchronization tracker and preallocates 60 rolling 1-second histogram slots.</para>
    /// </summary>
    internal M9SyncStatistics()
    {
        for (int i = 0; i < _lastMinSlots.Length; i++) _lastMinSlots[i] = new SecondHistogramSlot();
    }

    /// <summary>
    ///     <para>按时钟状态分类记录一帧软件调度偏差（音频媒体时间减视频目标媒体时间，正值表示视频迟到）及对应媒体时间（毫秒）；仅当样本计入有效 Running 同步集时返回真。</para>
    ///     <para>Records one frame's software scheduling skew and media time in milliseconds, returning true only when accepted into the active Running sync sample set.</para>
    /// </summary>
    internal bool Record(double skewMs, double mediaTimeMs, AudioClockState clockState, bool clockValid, bool isPaused)
    {
        if (isPaused || clockState == AudioClockState.Paused)
        {
            _paused++;
            return false;
        }
        if (clockState == AudioClockState.Monotonic)
        {
            _monotonicHandoff++;
            return false;
        }
        if (clockState == AudioClockState.Waiting)
        {
            _prebufferOrWaiting++;
            return false;
        }
        if (!clockValid || clockState != AudioClockState.Running || !double.IsFinite(skewMs))
        {
            _invalidClock++;
            return false;
        }

        _validSamples++;
        if (skewMs < _minMs) _minMs = skewMs;
        if (skewMs > _maxMs) _maxMs = skewMs;
        double abs = Math.Abs(skewMs);
        if (abs > _absMaxMs) _absMaxMs = abs;

        int rounded = (int)Math.Clamp(Math.Round(skewMs), int.MinValue / 2, int.MaxValue / 2);
        if (rounded < -HalfRangeMs) _underflow++;
        else if (rounded > HalfRangeMs) _overflow++;
        else _buckets[rounded + HalfRangeMs]++;

        int absBucket = (int)Math.Min(HalfRangeMs + 1, Math.Round(abs));
        _absBuckets[absBucket]++;

        double validMediaMs = double.IsFinite(mediaTimeMs) ? mediaTimeMs : 0.0;
        if (!_hasFirstMediaTime)
        {
            _firstMediaTimeMs = validMediaMs;
            _hasFirstMediaTime = true;
        }
        long relSec = Math.Max(0L, (long)Math.Floor((validMediaMs - _firstMediaTimeMs) / 1000.0));
        if (relSec > _maxRelativeSecond) _maxRelativeSecond = relSec;

        if (relSec < WindowSeconds)
        {
            _firstMinCount++;
            if (skewMs < _firstMinMinMs) _firstMinMinMs = skewMs;
            if (skewMs > _firstMinMaxMs) _firstMinMaxMs = skewMs;
            if (rounded < -HalfRangeMs) _firstMinUnderflow++;
            else if (rounded > HalfRangeMs) _firstMinOverflow++;
            else _firstMinBuckets[rounded + HalfRangeMs]++;
        }

        SecondHistogramSlot slot = _lastMinSlots[(int)(relSec % WindowSeconds)];
        if (slot.Second != relSec)
        {
            Array.Clear(slot.Buckets);
            slot.Second = relSec;
            slot.Count = 0;
            slot.Underflow = 0;
            slot.Overflow = 0;
            slot.MinMs = double.PositiveInfinity;
            slot.MaxMs = double.NegativeInfinity;
        }
        slot.Count++;
        if (skewMs < slot.MinMs) slot.MinMs = skewMs;
        if (skewMs > slot.MaxMs) slot.MaxMs = skewMs;
        if (rounded < -HalfRangeMs) slot.Underflow++;
        else if (rounded > HalfRangeMs) slot.Overflow++;
        else slot.Buckets[rounded + HalfRangeMs]++;
        return true;
    }

    /// <summary>
    ///     <para>汇总当前有界直方图与首末一分钟媒体时间窗口中位数差。</para>
    ///     <para>Summarizes current bounded histogram and first/last 60-second media-time window median drift.</para>
    /// </summary>
    internal M9SyncSummary Summarize()
    {
        if (_validSamples == 0)
        {
            return new M9SyncSummary(
                0, null, null, null, null, null, null, null, null,
                1.0, 0, 0, false,
                _prebufferOrWaiting, _paused, _invalidClock, _monotonicHandoff);
        }

        double signedMedian = ComputeSignedMedian(_buckets, _validSamples, _underflow, _minMs, _maxMs);
        double absP95 = ComputeAbsPercentile(0.95);
        double? firstMedian = _firstMinCount > 0
            ? ComputeSignedMedian(_firstMinBuckets, _firstMinCount, _firstMinUnderflow, _firstMinMinMs, _firstMinMaxMs)
            : null;
        double? lastMedian = ComputeLastMinuteMedian();
        double? drift = firstMedian.HasValue && lastMedian.HasValue ? lastMedian.Value - firstMedian.Value : null;
        return new M9SyncSummary(
            _validSamples,
            signedMedian,
            absP95,
            _absMaxMs,
            _minMs,
            _maxMs,
            firstMedian,
            lastMedian,
            drift,
            1.0,
            _underflow,
            _overflow,
            _underflow > 0 || _overflow > 0,
            _prebufferOrWaiting,
            _paused,
            _invalidClock,
            _monotonicHandoff);
    }

    /// <summary>
    ///     <para>从指定有界直方图计算有符号中位数（毫秒），偶数样本取两个中间秩的平均值。</para>
    ///     <para>Computes the signed median in milliseconds from a bounded histogram, averaging the two middle ranks for even counts.</para>
    /// </summary>
    private static double ComputeSignedMedian(long[] buckets, long total, long underflow, double minMs, double maxMs)
    {
        long lowRank = (total + 1) / 2;
        long highRank = (total + 2) / 2;
        double low = ComputeSignedRank(buckets, underflow, minMs, maxMs, lowRank);
        if (highRank == lowRank) return low;
        double high = ComputeSignedRank(buckets, underflow, minMs, maxMs, highRank);
        return (low + high) * 0.5;
    }

    /// <summary>
    ///     <para>查询有符号直方图中第 <paramref name="targetRank" /> 个样本（1 基）的值（毫秒）。</para>
    ///     <para>Looks up the 1-based <paramref name="targetRank" /> sample value in milliseconds from a signed histogram.</para>
    /// </summary>
    private static double ComputeSignedRank(long[] buckets, long underflow, double minMs, double maxMs, long targetRank)
    {
        long cumulative = underflow;
        if (cumulative >= targetRank) return minMs;
        for (int i = 0; i < buckets.Length; i++)
        {
            cumulative += buckets[i];
            if (cumulative >= targetRank) return i - HalfRangeMs;
        }
        return maxMs;
    }

    /// <summary>
    ///     <para>从绝对偏差直方图计算最近秩分位数（毫秒）。</para>
    ///     <para>Computes a nearest-rank percentile in milliseconds from the absolute skew histogram.</para>
    /// </summary>
    private double ComputeAbsPercentile(double fraction)
    {
        long target = Math.Max(1L, (long)Math.Ceiling(_validSamples * fraction));
        long cumulative = 0;
        for (int i = 0; i <= HalfRangeMs; i++)
        {
            cumulative += _absBuckets[i];
            if (cumulative >= target) return i;
        }
        return _absMaxMs;
    }

    /// <summary>
    ///     <para>合并末 60 秒滚动媒体时间槽位直方图并计算有符号中位数（毫秒）。</para>
    ///     <para>Merges active trailing 60-second media-time histogram slots and computes the signed median in milliseconds.</para>
    /// </summary>
    private double? ComputeLastMinuteMedian()
    {
        long minIncludedSec = _maxRelativeSecond - WindowSeconds + 1;
        long total = 0;
        long underflow = 0;
        double minMs = double.PositiveInfinity;
        double maxMs = double.NegativeInfinity;
        long[] merged = new long[BucketCount];
        for (int i = 0; i < _lastMinSlots.Length; i++)
        {
            SecondHistogramSlot slot = _lastMinSlots[i];
            if (slot.Count == 0 || slot.Second < minIncludedSec) continue;
            total += slot.Count;
            underflow += slot.Underflow;
            if (slot.MinMs < minMs) minMs = slot.MinMs;
            if (slot.MaxMs > maxMs) maxMs = slot.MaxMs;
            for (int b = 0; b < BucketCount; b++)
                merged[b] += slot.Buckets[b];
        }
        return total > 0 ? ComputeSignedMedian(merged, total, underflow, minMs, maxMs) : null;
    }
}

/// <summary>
///     <para>M9 桌面播放运行状态、退出码判定、停止条件与 Windows WASAPI 输出工厂。</para>
///     <para>M9 desktop playback runtime state, exit-code policy, stop conditions and Windows WASAPI output factory.</para>
/// </summary>
internal sealed class M9PlaybackRun
{
    /// <summary>
    ///     <para>正常完成或达到指定运行限制时的退出码。</para>
    ///     <para>Exit code on natural completion or reaching a configured run limit.</para>
    /// </summary>
    internal const int PassExitCode = 0;

    /// <summary>
    ///     <para>播放、设备、呈现、验证或清理失败时的退出码。</para>
    ///     <para>Exit code on playback, device, presentation, validation or cleanup failure.</para>
    /// </summary>
    internal const int RunFailedExitCode = 1;

    /// <summary>
    ///     <para>参数无效、报告冲突或选屏失败时的退出码。</para>
    ///     <para>Exit code on invalid arguments, report conflict or screen selection failure.</para>
    /// </summary>
    internal const int ArgumentsRejectedExitCode = 2;

    /// <summary>
    ///     <para>用户提前关闭窗口且资源正常回收时的退出码。</para>
    ///     <para>Exit code when the user closes the window early and teardown succeeds.</para>
    /// </summary>
    internal const int WindowClosedExitCode = 3;

    /// <summary>
    ///     <para>M9 桌面播放默认请求的交错音频格式（48 kHz / Stereo / Float32），实际以设备协商结果为准。</para>
    ///     <para>Default requested interleaved audio format (48 kHz / Stereo / Float32), always yielding to the device's negotiated format.</para>
    /// </summary>
    internal static readonly AudioFormat RequestedAudioFormat = new(48000, 2, AudioSampleFormat.Float32);

    /// <summary>
    ///     <para>按已校验参数初始化运行状态与有界同步统计。</para>
    ///     <para>Initializes runtime state and bounded synchronization statistics from validated arguments.</para>
    /// </summary>
    internal M9PlaybackRun(M9PlayArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Arguments = arguments;
    }

    /// <summary>
    ///     <para>本次运行的已校验参数。</para>
    ///     <para>Validated arguments for this run.</para>
    /// </summary>
    internal M9PlayArguments Arguments { get; }

    /// <summary>
    ///     <para>本次运行的有界软件调度偏差统计器。</para>
    ///     <para>Bounded software scheduling skew tracker for this run.</para>
    /// </summary>
    internal M9SyncStatistics Sync { get; } = new();

    /// <summary>
    ///     <para>本次运行的 256 槽位环形诊断缓冲与分段耗时统计器。</para>
    ///     <para>Fixed 256-slot diagnostic ring buffer and breakdown timing tracker for this run.</para>
    /// </summary>
    internal M9DiagnosticRing Diagnostics { get; } = new();

    /// <summary>
    ///     <para>本次运行的 Windows 音频路由自动恢复宿主。</para>
    ///     <para>Windows audio route automatic recovery host for this run.</para>
    /// </summary>
    internal WasapiRouteSessionHost RouteHost { get; } = new();

    /// <summary>
    ///     <para>最近一次由工厂创建的 WASAPI 输出实例（无音轨时为空）。</para>
    ///     <para>Most recently created WASAPI output instance, or null when video-only.</para>
    /// </summary>
    internal WasapiAudioOutput? AudioOutput { get; private set; }

    /// <summary>
    ///     <para>创建当前 Windows 默认共享模式的 WASAPI 输出实例，不修改系统音量与默认设备。</para>
    ///     <para>Creates a Windows default shared-mode WASAPI output without altering system volume or default device.</para>
    /// </summary>
    internal IAudioOutput CreateAudioOutput(IPlaybackClock clock)
    {
        var output = new WasapiAudioOutput(clock, initiallyMuted: Arguments.Muted);
        AudioOutput = output;
        return output;
    }

    /// <summary>
    ///     <para>判断是否已达到有效播放时长上限（从有效播放开始计时）。</para>
    ///     <para>Checks whether the effective playback duration limit has been reached.</para>
    /// </summary>
    internal bool ReachedDurationLimit(long effectivePlayingMs) =>
        Arguments.DurationMs is { } limit && effectivePlayingMs >= limit;

    /// <summary>
    ///     <para>判断是否已达到已确认呈现帧数上限。</para>
    ///     <para>Checks whether the confirmed presented frame limit has been reached.</para>
    /// </summary>
    internal bool ReachedFrameLimit(long confirmedFrames) =>
        Arguments.MaxFrames is { } limit && confirmedFrames >= limit;

    /// <summary>
    ///     <para>判断当前终态是否应在取消会话前执行优雅音频淡出（仅限未静音、无故障的达限或正常关窗）。</para>
    ///     <para>Checks whether graceful audio fade-out should run before session cancel (only unmuted, fault-free DurationLimit, FrameLimit or WindowClosed).</para>
    /// </summary>
    internal static bool ShouldGracefullyFadeOut(M9TerminalKind terminal, bool muted, string? failure) =>
        !muted &&
        failure is null &&
        terminal is M9TerminalKind.DurationLimit or M9TerminalKind.FrameLimit or M9TerminalKind.WindowClosed;

    /// <summary>
    ///     <para>判断优雅音频淡出结果是否构成故障（仅 Failed / SkippedFailed / TimedOut 需计入失败并阻断 0/3 退出码）。</para>
    ///     <para>Checks whether a graceful fade-out outcome constitutes a failure (only Failed, SkippedFailed or TimedOut fail the run).</para>
    /// </summary>
    internal static bool IsGracefulFadeOutFailure(AudioGracefulStopOutcome outcome) =>
        outcome is AudioGracefulStopOutcome.Failed or AudioGracefulStopOutcome.SkippedFailed or AudioGracefulStopOutcome.TimedOut;

    /// <summary>
    ///     <para>按防爆音与防闪固定顺序执行关闭：停止路由恢复 → 条件音频淡出 → 会话取消与回收 → 呈现目标排空分离；仅在确认分离后才清空 FrameTick 并释放渲染引擎。</para>
    ///     <para>Executes shutdown in anti-pop and anti-flash order: stop route recovery, conditional audio fade-out, session cancel/dispose, presentation drain/detach; clears FrameTick and disposes engine only if detach succeeds.</para>
    /// </summary>
    internal static async Task RunShutdownSequenceAsync(
        M9TerminalKind terminal,
        bool muted,
        string? failure,
        Func<Task> gracefulFadeOutAsync,
        Func<Task> disposeSessionAsync,
        Func<Task<bool>> drainAndDetachPresentationAsync,
        Action clearFrameTick,
        Func<Task> disposeEngineAsync,
        Func<Task<bool>>? stopRouteRecoveryAsync = null)
    {
        bool routeStopped = true;
        if (stopRouteRecoveryAsync is not null)
        {
            try
            {
                routeStopped = await stopRouteRecoveryAsync();
            }
            catch
            {
                routeStopped = false;
            }
        }

        // 仅在路由恢复确认停止后才执行音频淡出与会话回收，避免在途恢复超时后再次挂起或抢占已失控设备。
        if (routeStopped)
        {
            if (ShouldGracefullyFadeOut(terminal, muted, failure))
                await gracefulFadeOutAsync();

            await disposeSessionAsync();
        }

        bool detached;
        try
        {
            detached = await drainAndDetachPresentationAsync();
        }
        catch
        {
            detached = false;
        }

        // 仅在共享/回读呈现目标确认分离后才清空 FrameTick 并释放渲染引擎；分离失败时保留状态交由进程退出回收。
        if (!detached) return;
        clearFrameTick();
        await disposeEngineAsync();
    }

    /// <summary>
    ///     <para>根据终态类别、故障与清理/验证结果确定最终进程退出码。</para>
    ///     <para>Resolves the final process exit code from terminal kind, failure state and teardown/validation results.</para>
    /// </summary>
    internal static int ResolveExitCode(M9TerminalKind terminal, string? failure)
    {
        if (failure is not null) return RunFailedExitCode;
        return terminal switch
        {
            M9TerminalKind.NaturalEnd or M9TerminalKind.DurationLimit or M9TerminalKind.FrameLimit => PassExitCode,
            M9TerminalKind.WindowClosed => WindowClosedExitCode,
            _ => RunFailedExitCode
        };
    }
}
