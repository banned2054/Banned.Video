using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>单次运行的整体看门狗：到时取消令牌，解码会话在各次原生调用之间检查令牌并通过中断回调打断阻塞中的读取；它只发取消信号，不从其他线程释放会话。</para>
///     <para>Whole-run watchdog: on expiry it cancels a token which the decode session checks between native calls and which aborts a blocking read through the interrupt callback; it only signals cancellation and never releases the session from another thread.</para>
/// </summary>
/// <remarks>
///     <para>
///         这是合作式超时：会话在下一次检查点以「取消」返回，随后仍由运行线程自己释放并复核原生对象。
///         不响应中断回调的原生调用不会被它打断，那种情况下运行线程不会自行结束。
///     </para>
///     <para>
///         This is a cooperative timeout: the session returns "canceled" at its next checkpoint and the running thread still
///         releases the session and rechecks native objects itself. A native call that ignores the interrupt callback is not
///         interrupted, and in that case the running thread does not end on its own.
///     </para>
/// </remarks>
internal sealed class M8Watchdog : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TimeSpan _timeout;
    private long? _armedAt;

    /// <summary>
    ///     <para>创建尚未武装的看门狗。</para>
    ///     <para>Creates an unarmed watchdog.</para>
    /// </summary>
    /// <param name="timeout">
    ///     <para>时限；为零时武装后立即过期，用于不做真实等待地走一遍超时路径。</para>
    ///     <para>Limit; zero expires immediately once armed, which walks the timeout path without any real waiting.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="timeout" /> 为负。</para>
    ///     <para><paramref name="timeout" /> is negative.</para>
    /// </exception>
    internal M8Watchdog(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        _timeout = timeout;
    }

    /// <summary>
    ///     <para>交给解码会话检查的令牌。</para>
    ///     <para>Token handed to the decode session for checking.</para>
    /// </summary>
    internal CancellationToken Token => _cancellation.Token;

    /// <summary>
    ///     <para>配置的时限。</para>
    ///     <para>Configured limit.</para>
    /// </summary>
    internal TimeSpan Timeout => _timeout;

    /// <summary>
    ///     <para>令牌已取消或武装后已达时限，即使定时器回调仍在排队。</para>
    ///     <para>Whether the token was canceled or the limit elapsed since arming, even if the timer callback is still queued.</para>
    /// </summary>
    internal bool HasExpired => _cancellation.IsCancellationRequested ||
                                (_armedAt is long start && Stopwatch.GetElapsedTime(start) >= _timeout);

    /// <summary>
    ///     <para>武装看门狗：时限为零立即过期，否则到时由定时器取消令牌。</para>
    ///     <para>Arms the watchdog: a zero limit expires immediately, otherwise a timer cancels the token when the limit elapses.</para>
    /// </summary>
    internal void Arm()
    {
        _armedAt = Stopwatch.GetTimestamp();
        if (_timeout == TimeSpan.Zero) _cancellation.Cancel();
        else _cancellation.CancelAfter(_timeout);
    }

    /// <summary>
    ///     <para>释放看门狗；不取消令牌，避免把正常结束误记为超时。</para>
    ///     <para>Disposes the watchdog without canceling the token, so a normal end is never recorded as a timeout.</para>
    /// </summary>
    public void Dispose() => _cancellation.Dispose();
}

/// <summary>
///     <para>M8 decode 模式运行器：在调用线程同步读完整个视频，逐帧计算有效像素哈希并立即归还帧，最后释放会话并复核原生对象与未归还引用；全程不触碰 Avalonia、Vulkan 或音频。</para>
///     <para>M8 decode mode runner: reads the whole video synchronously on the calling thread, hashes each frame and returns it immediately, then releases the session and rechecks native objects and outstanding references; Avalonia, Vulkan and audio are never touched.</para>
/// </summary>
/// <remarks>
///     <para>
///         调用顺序固定：基线净存活数 → 打开 → 逐帧读取 → 流结束、失败或取消 → 释放 → 复核净存活数与未归还引用。
///         预期内的失败不抛异常，一律转为报告中的失败结论；取消或超时不得冒充正常结束。
///         返回的报告不含参数校验与「报告已写出」两个检查项，也没有最终结论，三者由入口补齐。
///     </para>
///     <para>
///         The order is fixed: baseline live count → open → read frame by frame → end of stream, failure or cancellation →
///         release → recheck the live count and outstanding references. Expected failures do not throw; they become failed
///         conclusions in the report, and a cancellation or timeout never passes as a normal end. The returned report carries
///         neither the argument-validation and "report written" checks nor the final outcome; the entry point adds all three.
///     </para>
/// </remarks>
internal static class M8DecodeRunner
{
    private const int HashBufferBytes = 64 * 1024;

    // 读取没有开始（打开即失败或运行器异常）时写进汇总的读取状态。
    private const string NotRunStatus = "NotRun";

    /// <summary>
    ///     <para>限时等待后台解码，超时后仍由工作者释放会话与看门狗。</para>
    ///     <para>Bounds the wait for decoding while leaving session and watchdog disposal to the worker.</para>
    /// </summary>
    internal static M8Report RunBounded(string path, TimeSpan timeout, Func<string, M8Watchdog, M8Report> decode)
    {
        var watchdog = new M8Watchdog(timeout);
        watchdog.Arm();
        Task<M8Report> worker = Task.Run(() =>
        {
            using (watchdog) return decode(path, watchdog);
        });
        if (worker.Wait(timeout + M8ReadbackRunner.GraceAfterTimeout)) return worker.Result;

        var report = new M8Report
        {
            Mode = M8Arguments.ToText(M8Mode.Decode),
            Input = new M8InputSection(path, null, null, null, null, null, null, null, null, null, null),
            Summary = new M8DecodeSummary { TimedOut = true, EndStatus = "Abandoned", OutstandingFrames = -1 },
        };
        report.SetCheck(M8CheckNames.RunTimedOut, M8CheckStatus.Fail,
                        "解码线程在宽限期后仍未返回，帧数与清理结果未知。 / Decode worker exceeded the grace period. Frame counts and cleanup are unknown.");
        return report;
    }

    /// <summary>
    ///     <para>以调用方提供并已武装的看门狗执行 decode 运行；看门狗由调用方负责武装与释放，其令牌被取消时本次运行记为超时。</para>
    ///     <para>Runs the decode with a caller-provided, already armed watchdog; the caller owns arming and disposing it, and a canceled token makes this run record a timeout.</para>
    /// </summary>
    /// <param name="inputPath">
    ///     <para>本地输入文件的完全限定路径，已通过参数校验。</para>
    ///     <para>Fully qualified path of the local input file, already validated.</para>
    /// </param>
    /// <param name="watchdog">
    ///     <para>已武装的看门狗。</para>
    ///     <para>An armed watchdog.</para>
    /// </param>
    /// <returns>
    ///     <para>已填充的报告模型，尚未设置参数校验与「报告已写出」检查项，也没有最终结论。</para>
    ///     <para>The filled report model; the argument-validation and "report written" checks and the final outcome are not set yet.</para>
    /// </returns>
    internal static M8Report Run(string inputPath, M8Watchdog watchdog)
    {
        ArgumentNullException.ThrowIfNull(inputPath);
        ArgumentNullException.ThrowIfNull(watchdog);

        long started = Stopwatch.GetTimestamp();
        var report = new M8Report { Mode = M8Arguments.ToText(M8Mode.Decode) };

        M8InputSection input = DescribeInput(inputPath, watchdog.Token);

        var state = new RunState { LiveBeforeOpen = MediaNativeObjectTracker.LiveCount };
        MediaVideoReader? reader = null;
        try
        {
            reader = new MediaVideoReader();

            state.OpenStarted = Stopwatch.GetTimestamp();
            MediaOpenResult opened = reader.Open(inputPath, watchdog.Token);
            state.OpenElapsed = MicrosecondsSince(state.OpenStarted);

            // 原生库由会话在打开时加载，这里只读取诊断；打开失败时同样如实记录加载失败的原因。
            (report.Libraries, report.LibrariesError) = DescribeLibraries();
            input = WithOpenResult(input, opened);
            MediaTrackSnapshot? snapshot = opened.Tracks;

            if (!opened.Succeeded)
            {
                state.Error = opened.Error;
            }
            else
            {
                state.Opened = true;
                report.VideoTrack = DescribeVideoTrack(snapshot!);
                ReadToEnd(reader, report.Frames, state, watchdog.Token);
            }

            state.DecodeElapsed = MicrosecondsSince(state.OpenStarted);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 解码层的预期失败不抛异常；走到这里的是运行器或会话的未预期异常，如实记为运行器故障。
            state.RunnerFault = DescribeException(exception);
            if (state.OpenStarted != 0) state.DecodeElapsed = MicrosecondsSince(state.OpenStarted);
        }
        finally
        {
            // 释放与复核只在调用线程上、由运行器自己执行；无论读取如何结束，会话都在这里释放。
            Release(reader, state);
        }

        bool canceledOutcome = state.Error.Kind == MediaErrorKind.Canceled;
        bool timedOut = watchdog.HasExpired;
        bool canceled = canceledOutcome && !timedOut;

        int? openedDecoderCount = reader?.OpenedDecoderCount;
        (int? audioDecodersOpened, string audioBasis, string audioDetail) = DescribeAudioDecoders(openedDecoderCount);
        report.Input = input;
        var summary = new M8DecodeSummary
        {
            FramesDecoded = state.FramesDecoded,
            EndStatus = state.EndStatus,
            EndOfStreamReached = state.EndStatus == nameof(MediaReadStatus.EndOfStream),
            Error = state.Error.Kind == MediaErrorKind.None ? null : state.Error,
            FirstFrame = state.FirstFrame,
            LastFrame = state.LastFrame,
            OpenElapsedMicroseconds = state.OpenElapsed,
            DecodeElapsedMicroseconds = state.DecodeElapsed,
            DisposeElapsedMicroseconds = state.DisposeElapsed,
            TotalElapsedMicroseconds = MicrosecondsSince(started),
            NativeObjectsLive = new M8NativeObjectCounts(state.LiveBeforeOpen, state.LiveAfterRun, state.LiveAfterDispose),
            OutstandingFrames = state.OutstandingFrames,
            DisposeCount = state.DisposeCount,
            OpenedDecoderCount = openedDecoderCount,
            AudioDecodersOpened = audioDecodersOpened,
            AudioDecodersOpenedBasis = audioBasis,
            AudioDecodersOpenedDetail = audioDetail,
            Canceled = canceled,
            TimedOut = timedOut,
            RunnerFault = state.RunnerFault,
            CleanupFault = state.CleanupFault,
            DisposeFault = state.DisposeFault,
        };
        report.Summary = summary;

        ApplyChecks(report, summary, state);
        if (canceled)
        {
            report.SetCheck(M8CheckNames.RunCanceled, M8CheckStatus.Fail,
                            "运行被取消，没有读到流结束，不得计为正常结束。 / The run was canceled before end of stream and does not count as a normal end.");
        }

        if (timedOut)
        {
            report.SetCheck(M8CheckNames.RunTimedOut, M8CheckStatus.Fail,
                            $"运行超过 {watchdog.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s 的看门狗时限。 / The run exceeded the {watchdog.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s watchdog limit.");
        }

        if (state.RunnerFault is not null)
        {
            report.SetCheck(M8CheckNames.RunnerFault, M8CheckStatus.Fail,
                            $"运行器自身发生未预期异常：{state.RunnerFault} / The runner itself hit an unexpected exception: {state.RunnerFault}");
        }

        return report;
    }

    // 读取循环：每帧算哈希、写有界记录后立即归还，运行器任何时刻至多持有一帧。
    private static void ReadToEnd(MediaVideoReader reader, M8FrameLog frames, RunState state, CancellationToken token)
    {
        long? originRawPts = null;
        MediaColorInfo? previousColor = null;
        MediaHdrMetadata? previousHdr = null;
        while (true)
        {
            MediaReadResult result = reader.ReadNext(token);
            if (result.Status != MediaReadStatus.Frame)
            {
                state.EndStatus = result.Status.ToString();
                state.Error = result.Error;
                return;
            }

            DecodedVideoFrame frame = result.Frame!;
            long index = state.FramesDecoded++;
            M8FramePoint point;
            try
            {
                long? rawPts = frame.RawPts == long.MinValue ? null : frame.RawPts;
                // 归零基准取首个有效时间戳；按原始时间戳之差换算，不累加已舍入的帧间隔。
                originRawPts ??= rawPts;
                (long? ptsTicks, long? durationTicks) = ConvertTiming(rawPts, originRawPts, frame.Duration, frame.TimeBaseNumerator, frame.TimeBaseDenominator);
                string hash = M8PixelHash.Compute(frame);
                string? ptsMs = ptsTicks is { } ticks ? M8TimeMath.ToMillisecondsText(ticks) : null;
                point = new M8FramePoint(index, rawPts, ptsTicks, ptsMs, hash);

                // 色彩与 HDR 只在相对上一帧变化时写入逐帧记录；首帧必写，切回没有元数据同样算变化。
                MediaColorInfo? color = frame.Color != previousColor ? frame.Color : null;
                MediaHdrMetadata? hdr = frame.Hdr != previousHdr ? frame.Hdr : null;
                previousColor = frame.Color;
                previousHdr = frame.Hdr;
                frames.Add(new M8FrameRecord(index, rawPts, new M8Ratio(frame.TimeBaseNumerator, frame.TimeBaseDenominator), ptsTicks, ptsMs,
                                             frame.Duration > 0 ? frame.Duration : null, durationTicks, hash, frame.TotalBytes, frame.Width, frame.Height,
                                             frame.PixelFormat.ToString(), color, hdr, frame.Diagnostic));
            }
            finally
            {
                frame.Dispose();
            }

            state.FirstFrame ??= point;
            state.LastFrame = point;
        }
    }

    /// <summary>
    ///     <para>把一帧的原始时间戳换算为以首帧归零后的 100 ns 滴答数，并换算帧时长；decode 与 readback 运行器共用同一套规则。</para>
    ///     <para>Converts a frame's raw timestamp into 100 ns ticks zeroed to the first frame and converts its duration; the decode and readback runners share this one rule.</para>
    /// </summary>
    /// <param name="rawPts">
    ///     <para>流时间基单位的原始呈现时间戳，未知为 null。</para>
    ///     <para>Raw presentation timestamp in stream time base units, or null when unknown.</para>
    /// </param>
    /// <param name="originRawPts">
    ///     <para>作为归零基准的首个有效时间戳，尚未取得为 null。</para>
    ///     <para>The first valid timestamp used as the zero point, or null before it is obtained.</para>
    /// </param>
    /// <param name="duration">
    ///     <para>流时间基单位的帧时长，0 表示未知。</para>
    ///     <para>Frame duration in stream time base units; 0 means unknown.</para>
    /// </param>
    /// <param name="timeBaseNumerator">
    ///     <para>流时间基分子。</para>
    ///     <para>Stream time base numerator.</para>
    /// </param>
    /// <param name="timeBaseDenominator">
    ///     <para>流时间基分母。</para>
    ///     <para>Stream time base denominator.</para>
    /// </param>
    /// <returns>
    ///     <para>归零后的 PTS 滴答数与帧时长滴答数，无法换算时对应项为 null。</para>
    ///     <para>The zero-based PTS ticks and the duration ticks; either is null when it cannot be converted.</para>
    /// </returns>
    internal static (long? PtsTicks, long? DurationTicks) ConvertTiming(long? rawPts, long? originRawPts, long duration, int timeBaseNumerator, int timeBaseDenominator)
    {
        long? ptsTicks = null;
        if (rawPts is { } value && originRawPts is { } origin)
        {
            try
            {
                // 差值在检查溢出的上下文里计算：超出 64 位时写 null，不输出回绕后的假时间戳。
                ptsTicks = M8TimeMath.ToTicks(checked(value - origin), timeBaseNumerator, timeBaseDenominator);
            }
            catch (OverflowException)
            {
                ptsTicks = null;
            }
        }

        return (ptsTicks, duration > 0 ? M8TimeMath.ToTicks(duration, timeBaseNumerator, timeBaseDenominator) : null);
    }

    // 释放会话并复核：未归还引用与清理故障取自会话自己的诊断，净存活数在释放前后各读一次。
    private static void Release(MediaVideoReader? reader, RunState state)
    {
        state.LiveAfterRun = MediaNativeObjectTracker.LiveCount;
        if (reader is not null)
        {
            state.OutstandingFrames = reader.OutstandingFrameCount;
            state.CleanupFault = reader.CleanupFault;
        }

        long disposeStarted = Stopwatch.GetTimestamp();
        try
        {
            reader?.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            state.DisposeFault = DescribeException(exception);
        }

        state.DisposeElapsed = MicrosecondsSince(disposeStarted);
        state.DisposeCount = reader?.DisposeCount ?? 0;
        if (reader is not null) state.CleanupFault ??= reader.CleanupFault;
        state.LiveAfterDispose = MediaNativeObjectTracker.LiveCount;
    }

    private static void ApplyChecks(M8Report report, M8DecodeSummary summary, RunState state)
    {
        // 失败原因优先取解码层的错误；没有错误文本时退到运行器故障。
        string problem = summary.Error is { } failure ? $"{failure.Kind} {failure.Message} {failure.Detail}".TrimEnd() : state.RunnerFault ?? "unknown";
        report.SetCheck(M8CheckNames.InputOpened, state.Opened ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        state.Opened
                            ? "输入已打开并建立持续解码状态。 / The input was opened and the continuous decode state was established."
                            : $"输入打开失败：{problem} / Opening the input failed: {problem}");

        int? selectedIndex = report.Input?.SelectedVideoIndex;
        bool selected = selectedIndex is >= 0;
        report.SetCheck(M8CheckNames.VideoTrackSelected, selected ? M8CheckStatus.Pass : state.Opened ? M8CheckStatus.Fail : M8CheckStatus.NotRun,
                        selected
                            ? $"选中的视频轨流索引为 {selectedIndex}。 / The selected video track is stream index {selectedIndex}."
                            : state.Opened
                                ? "已打开但没有选中任何视频轨。 / The input opened but no video track was selected."
                                : "输入未打开，选轨没有执行。 / The input was not opened, so track selection did not run.");

        report.SetCheck(M8CheckNames.FramesDecoded, state.FramesDecoded > 0 ? M8CheckStatus.Pass : state.Opened ? M8CheckStatus.Fail : M8CheckStatus.NotRun,
                        state.FramesDecoded > 0
                            ? $"解出 {state.FramesDecoded} 帧。 / {state.FramesDecoded} frames were decoded."
                            : state.Opened
                                ? $"没有解出任何帧，读取状态为 {state.EndStatus}。 / No frame was decoded; the read status is {state.EndStatus}."
                                : "输入未打开，解码没有执行。 / The input was not opened, so decoding did not run.");

        // 打开即被取消（例如看门狗已过期）时读取没有开始，同样不算读到流结束。
        bool endOfStream = summary.EndOfStreamReached;
        report.SetCheck(M8CheckNames.EndOfStreamReached, endOfStream ? M8CheckStatus.Pass : state.Opened ? M8CheckStatus.Fail : M8CheckStatus.NotRun,
                        endOfStream
                            ? "读到流结束。 / End of stream was reached."
                            : state.Opened
                                ? $"没有读到流结束，读取状态为 {state.EndStatus}：{problem} / End of stream was not reached; the read status is {state.EndStatus}: {problem}"
                                : "输入未打开，读取没有执行。 / The input was not opened, so reading did not run.");

        report.SetCheck(M8CheckNames.FramesAllReturned, state.OutstandingFrames == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        state.OutstandingFrames == 0
                            ? "释放前未归还的帧引用数为 0。 / Zero frame references were outstanding before disposal."
                            : $"释放前仍有 {state.OutstandingFrames} 个帧引用未归还。 / {state.OutstandingFrames} frame references were still outstanding before disposal.");

        report.SetCheck(M8CheckNames.NativeObjectsReleased, state.LiveAfterDispose == state.LiveBeforeOpen ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        state.LiveAfterDispose == state.LiveBeforeOpen
                            ? $"原生对象净存活数：打开前 {state.LiveBeforeOpen}，释放后 {state.LiveAfterDispose}。 / Native objects alive: {state.LiveBeforeOpen} before open, {state.LiveAfterDispose} after disposal."
                            : $"原生对象净存活数没有回到打开前的值：打开前 {state.LiveBeforeOpen}，释放后 {state.LiveAfterDispose}。 / Native objects alive did not return to the pre-open value: {state.LiveBeforeOpen} before open, {state.LiveAfterDispose} after disposal.");

        // 释放本身抛出异常，或会话在释放原生对象时记录了清理故障，都不能算已完整释放。
        string? disposeProblem = state.DisposeFault ?? state.CleanupFault;
        bool disposed = state.DisposeCount >= 1 && disposeProblem is null;
        string releaseFailure = state.DisposeCount < 1
            ? "会话未创建或未被释放。 / the session was not created or was not disposed."
            : $"释放时记录到异常或清理故障：{disposeProblem} / an exception or cleanup fault was recorded while releasing: {disposeProblem}";
        report.SetCheck(M8CheckNames.ReaderDisposed, disposed ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        disposed
                            ? $"解码会话已完整释放，DisposeCount={state.DisposeCount}。 / The decode session was fully disposed, DisposeCount={state.DisposeCount}."
                            : $"解码会话未能完整释放（DisposeCount={state.DisposeCount}）：{releaseFailure} / The decode session was not fully released (DisposeCount={state.DisposeCount}): {releaseFailure}");
    }

    /// <summary>
    ///     <para>读取输入文件的标识并建立只含文件信息的输入段；打开结果随后由 <see cref="WithOpenResult" /> 并入。decode 与 readback 运行器共用。</para>
    ///     <para>Reads the identity of the input file and builds an input section carrying the file information only; the open result is merged later by <see cref="WithOpenResult" />. Shared by the decode and readback runners.</para>
    /// </summary>
    /// <param name="path">
    ///     <para>本地输入文件的完全限定路径，已通过参数校验。</para>
    ///     <para>Fully qualified path of the local input file, already validated.</para>
    /// </param>
    /// <param name="token">
    ///     <para>看门狗取消时停止读取，不报告部分摘要。</para>
    ///     <para>Stops reading without reporting a partial digest when the watchdog cancels.</para>
    /// </param>
    /// <returns>
    ///     <para>只含路径、字节数与 SHA-256 的输入段。</para>
    ///     <para>An input section carrying the path, the byte count and the SHA-256 only.</para>
    /// </returns>
    internal static M8InputSection DescribeInput(string path, CancellationToken token)
    {
        (long? lengthBytes, string? sha256, string? fileError) = DescribeFile(path, token);
        return new M8InputSection(path, lengthBytes, sha256, fileError, null, null, null, null, null, null, null);
    }

    /// <summary>
    ///     <para>把打开结果并入输入段：容器名称、轨道清单、选中的视频轨、被排除的候选与打开失败的原因；打开失败时轨道信息保持为 null。</para>
    ///     <para>Merges the open result into an input section: container names, the track list, the selected video track, the rejected candidates and the open error; the track information stays null when the open failed.</para>
    /// </summary>
    /// <param name="input">
    ///     <para>已带文件信息的输入段。</para>
    ///     <para>An input section already carrying the file information.</para>
    /// </param>
    /// <param name="opened">
    ///     <para>解码会话的打开结果。</para>
    ///     <para>The open result of the decode session.</para>
    /// </param>
    /// <returns>
    ///     <para>并入后的输入段。</para>
    ///     <para>The merged input section.</para>
    /// </returns>
    internal static M8InputSection WithOpenResult(M8InputSection input, MediaOpenResult opened)
    {
        MediaTrackSnapshot? snapshot = opened.Tracks;
        return input with
        {
            FormatName = snapshot?.FormatName,
            FormatLongName = snapshot?.FormatLongName,
            ContainerDurationMicroseconds = snapshot?.ContainerDurationInTimeBase,
            Tracks = snapshot?.Tracks.Select(static track => new M8TrackInfo(track)).ToArray(),
            SelectedVideoIndex = snapshot is { SelectedVideoIndex: >= 0 } ? snapshot.SelectedVideoIndex : null,
            RejectedVideoCandidates = snapshot?.RejectedVideoCandidates,
            OpenError = opened.Succeeded ? null : opened.Error,
        };
    }

    // 输入文件标识：字节数与 SHA-256 均为流式读取，不把整个文件读入内存。
    internal static (long? LengthBytes, string? Sha256, string? FileError) DescribeFile(string path, CancellationToken token)
    {
        if (token.IsCancellationRequested) return default;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return (stream.Length, HashInput(stream, token), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null, DescribeException(exception));
        }
    }

    /// <summary>
    ///     <para>逐块计算输入摘要，取消时丢弃不完整的哈希。</para>
    ///     <para>Hashes the input in blocks and discards the partial digest on cancellation.</para>
    /// </summary>
    internal static string? HashInput(Stream stream, CancellationToken token)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferBytes);
        try
        {
            while (!token.IsCancellationRequested)
            {
                int read = stream.Read(buffer, 0, HashBufferBytes);
                if (token.IsCancellationRequested) break;
                if (read == 0) return Convert.ToHexStringLower(hash.GetHashAndReset());
                hash.AppendData(buffer, 0, read);
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static (M8LibraryInfo[]? Libraries, string? Error) DescribeLibraries()
    {
        try
        {
            return (FFmpegLibraries.Load().Select(library => new M8LibraryInfo(library.Name, library.Path, library.Version.ToString(),
                                                                               library.Version.Major, library.License, library.Configuration)).ToArray(), null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (null, DescribeException(exception));
        }
    }

    // 仅统计应用会话持有的解码器。FFmpeg 探测流信息时可临时打开音频解码器。
    internal static (int? AudioDecodersOpened, string Basis, string Detail) DescribeAudioDecoders(int? openedDecoderCount)
    {
        if (openedDecoderCount is 0 or 1)
        {
            return (0, "derived",
                    $"应用会话的 OpenedDecoderCount={openedDecoderCount}，仅可能持有选中视频轨的解码器。FFmpeg 探测流信息时可能临时打开音频解码器。M8 不打开音频输出。 / Application-owned session OpenedDecoderCount={openedDecoderCount} can only include the selected video decoder. Native FFmpeg stream probing can open an audio decoder temporarily. M8 opens no audio output.");
        }

        return (null, "unavailable",
                openedDecoderCount is null
                    ? "会话不可读，无法判定应用持有的音频解码器数量。 / The session cannot be read, so the application-owned audio decoder count is unavailable."
                    : $"实际读数 OpenedDecoderCount={openedDecoderCount} 超出会话契约（恒为 0 或 1），无法判定。 / Actual reading OpenedDecoderCount={openedDecoderCount} is outside the session contract (always 0 or 1), so it is undecidable.");
    }

    /// <summary>
    ///     <para>按流索引查找选中视频轨，保留原始元数据和可选比例。</para>
    ///     <para>Finds the selected video by stream index and keeps its metadata and optional ratios.</para>
    /// </summary>
    internal static M8VideoTrackSection? DescribeVideoTrack(MediaTrackSnapshot snapshot)
    {
        MediaTrackInfo? track = snapshot.Tracks.FirstOrDefault(item => item.Index == snapshot.SelectedVideoIndex && item.Video is not null);
        if (track?.Video is not { } video) return null;

        return new M8VideoTrackSection(track, RatioOrNull(video.NominalRateNumerator, video.NominalRateDenominator),
                                       RatioOrNull(video.SampleAspectRatioNumerator, video.SampleAspectRatioDenominator));
    }

    /// <summary>
    ///     <para>区分未指定比例与显式比例。</para>
    ///     <para>Distinguishes an unspecified ratio from an explicit ratio.</para>
    /// </summary>
    private static M8Ratio? RatioOrNull(int numerator, int denominator) => numerator == 0 && denominator == 0 ? null : new M8Ratio(numerator, denominator);

    internal static string DescribeException(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";

    internal static long MicrosecondsSince(long timestamp) => Stopwatch.GetElapsedTime(timestamp).Ticks / (TimeSpan.TicksPerMillisecond / 1000);

    // 一次运行的过程状态：读取循环与释放阶段写入，汇总与检查项从中得出。
    private sealed class RunState
    {
        public long FramesDecoded;
        public string EndStatus = NotRunStatus;
        public MediaError Error;
        public bool Opened;
        public M8FramePoint? FirstFrame;
        public M8FramePoint? LastFrame;
        public long OpenStarted;
        public long OpenElapsed;
        public long DecodeElapsed;
        public long DisposeElapsed;
        public int LiveBeforeOpen;
        public int LiveAfterRun;
        public int LiveAfterDispose;
        public int OutstandingFrames;
        public int DisposeCount;
        public string? RunnerFault;
        public string? CleanupFault;
        public string? DisposeFault;
    }
}
