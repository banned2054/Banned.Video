#if false
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>一次 readback 请求：已通过参数校验的取值。</para>
///     <para>One readback request: values that already passed argument validation.</para>
/// </summary>
/// <param name="InputPath">
///     <para>本地输入文件的完全限定路径。</para>
///     <para>Fully qualified path of the local input file.</para>
/// </param>
/// <param name="Width">
///     <para>离屏目标的物理像素宽度。</para>
///     <para>Physical pixel width of the offscreen target.</para>
/// </param>
/// <param name="Height">
///     <para>离屏目标的物理像素高度。</para>
///     <para>Physical pixel height of the offscreen target.</para>
/// </param>
/// <param name="Expect">
///     <para>受控样本标识，<see cref="M8Arguments.NoExpect" /> 表示不声明样本、只做通用检查。</para>
///     <para>Controlled sample id, or <see cref="M8Arguments.NoExpect" /> for no declared sample and general checks only.</para>
/// </param>
/// <param name="Dither">
///     <para>抖动是否开启。</para>
///     <para>Whether dithering is on.</para>
/// </param>
/// <param name="Deband">
///     <para>去色带是否开启。</para>
///     <para>Whether debanding is on.</para>
/// </param>
/// <param name="Timeout">
///     <para>整体看门狗时限。</para>
///     <para>Whole-run watchdog limit.</para>
/// </param>
internal sealed record M8ReadbackRequest(string InputPath, int Width, int Height, string Expect, bool Dither, bool Deband, TimeSpan Timeout);

/// <summary>
///     <para>M8 readback 模式运行器：在一条专用后台线程上同步跑完整条链路（真实解码 → 调度 → <c>SubmitFrame</c> → <c>RenderReadbackFrame</c> → 回读像素 → 校验），全程不触碰 Avalonia、不开窗口、不碰音频；调用线程只负责看门狗，超时后不从别的线程释放仍在使用的引擎或会话。</para>
///     <para>M8 readback mode runner: on one dedicated background thread it runs the whole chain synchronously (real decode → scheduling → <c>SubmitFrame</c> → <c>RenderReadbackFrame</c> → pixel read-back → verification), never touching Avalonia, opening a window or using audio; the calling thread only runs the watchdog and never releases an engine or session still in use from another thread after a timeout.</para>
/// </summary>
/// <remarks>
///     <para>
///         时钟由运行器手动推进（每帧到期后推进到下一帧的到期时刻），媒体时间不受真实解码耗时影响，因此不会出现迟到跳帧。
///         预期内的失败不抛异常，一律转为报告中的失败结论；取消或超时不得冒充正常结束。
///         返回的报告不含参数校验与「报告已写出」两个检查项，也没有最终结论，三者由入口补齐。
///     </para>
///     <para>
///         The clock is advanced manually by the runner (to each next frame's due time), so media time is independent of the real
///         decode cost and no frame is skipped as late. Expected failures do not throw; they become failed conclusions in the
///         report, and a cancellation or timeout never passes as a normal end. The returned report carries neither the
///         argument-validation and "report written" checks nor the final outcome; the entry point adds all three.
///     </para>
/// </remarks>
internal static class M8ReadbackRunner
{
    /// <summary>
    ///     <para>后台渲染线程的名称，独立于 <c>Main</c>。</para>
    ///     <para>Name of the background render thread, independent of <c>Main</c>.</para>
    /// </summary>
    internal const string ThreadName = "Banned.Video.Sandbox.M8.Readback";

    /// <summary>
    ///     <para>稳态分配测量的预热帧数：之后的帧才计入稳态。</para>
    ///     <para>Warm-up frames of the steady-state allocation measurement; only later frames count as steady state.</para>
    /// </summary>
    internal const int WarmUpFrames = 16;

    /// <summary>
    ///     <para>同一帧的渲染请求连续不被接受、以及 <c>Busy</c> 节拍连续出现的上限，超过即按失败处理。</para>
    ///     <para>Upper bound of consecutive refusals to render one frame and of consecutive <c>Busy</c> ticks; exceeding it is a failure.</para>
    /// </summary>
    internal const int MaxConsecutiveRefusals = 10;

    /// <summary>
    ///     <para>每次 Tick 入口最多一帧，避免同一时刻到期的帧互相替换。</para>
    ///     <para>Limits each tick to one queued frame so frames due together cannot replace one another.</para>
    /// </summary>
    internal const int QueueCapacity = 1;

    /// <summary>
    ///     <para>带填充行距一遍在每行末尾附加的字节数。</para>
    ///     <para>Bytes appended to every row in the padded-stride pass.</para>
    /// </summary>
    internal const int PaddingBytes = 64;

    /// <summary>
    ///     <para>带填充行距一遍预填到整块缓冲的哨兵值。</para>
    ///     <para>Sentinel value prefilled into the whole buffer of the padded-stride pass.</para>
    /// </summary>
    internal const byte PaddingSentinel = 0xA5;

    /// <summary>
    ///     <para>两遍之间直接逐字节比对时最多保留的帧数（覆盖全部受控样本）。</para>
    ///     <para>Most frames retained for a direct byte-wise comparison between the two passes for controlled samples.</para>
    /// </summary>
    internal const int MaxRetainedFrames = 8;

    /// <summary>
    ///     <para>单帧从渲染被接受到复制完成的默认等待上限。</para>
    ///     <para>Default limit on waiting for one frame from an accepted render to a completed copy.</para>
    /// </summary>
    internal static readonly TimeSpan DefaultCopyWaitLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     <para>看门狗时限到期后，调用线程等待渲染线程自然返回的宽限期。</para>
    ///     <para>Grace period the calling thread waits for the render thread to return on its own once the watchdog limit elapsed.</para>
    /// </summary>
    internal static readonly TimeSpan GraceAfterTimeout = TimeSpan.FromSeconds(5);

    private const int BytesPerPixel = 4;
    private const int OpenPollMilliseconds = 20;
    private const string FrameReadbackCheck = "Readback";
    private const string ControlledClockName = "controlled";
    private const string NotRunState = "NotRun";
    private const string AbandonedState = "Abandoned";
    private const string TargetFormatNote =
        "离屏目标的格式不在 IReadbackRenderEngine 契约上，报告不猜测；回读像素按契约的自顶向下、不透明 BGRA8888 逐通道比对，通道顺序与不透明度另有检查项。 / " +
        "The offscreen target format is not part of the IReadbackRenderEngine contract and is not guessed here; the read-back pixels are compared channel by channel as the top-down opaque BGRA8888 of the contract, with separate checks for channel order and opacity.";

    private static readonly string[] FlowChecks =
    [
        M8CheckNames.InputOpened, M8CheckNames.GpuAdapterReady, M8CheckNames.ReadbackTargetAttached, M8CheckNames.FirstCopySucceeded,
        M8CheckNames.FrameIndexesContinuous, M8CheckNames.NoLateSkips, M8CheckNames.NoRejectedFrames, M8CheckNames.EverySubmittedFrameReadBack,
        M8CheckNames.LastFrameMatched, M8CheckNames.EndedExactlyOnce, M8CheckNames.AllFramesWithinTolerance, M8CheckNames.ChannelOrderCorrect,
        M8CheckNames.LayoutWithinOnePixel, M8CheckNames.BarsPureBlack, M8CheckNames.AlphaOpaque, M8CheckNames.PaddedStridePreserved,
        M8CheckNames.ValidationLayerZeroErrors, M8CheckNames.ValidationLayerZeroWarnings, M8CheckNames.DetachReadbackCompleted,
        M8CheckNames.NoOutstandingReferences, M8CheckNames.NativeObjectsReleased, M8CheckNames.RenderHotPathZeroAllocSteady,
    ];

    /// <summary>
    ///     <para>执行一次 readback 运行并返回已填充的报告模型（不写文件），整体看门狗为请求自带的时限，引擎为真实 Vulkan 后端。</para>
    ///     <para>Runs one readback pass and returns the filled report model without writing files; the whole-run watchdog is the request's own limit and the engine is the real Vulkan backend.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>已通过参数校验的请求。</para>
    ///     <para>The request that already passed argument validation.</para>
    /// </param>
    /// <returns>
    ///     <para>已填充的报告模型，尚未设置参数校验与「报告已写出」检查项，也没有最终结论。</para>
    ///     <para>The filled report model; the argument-validation and "report written" checks and the final outcome are not set yet.</para>
    /// </returns>
    internal static M8Report Run(M8ReadbackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var watchdog = new M8Watchdog(request.Timeout);
        watchdog.Arm();
        return Run(request, watchdog, null, null);
    }

    /// <summary>
    ///     <para>以调用方提供并已武装的看门狗执行 readback 运行；看门狗由渲染线程负责释放，其令牌被取消时本次运行记为超时。引擎工厂与复制等待上限仅供测试注入。</para>
    ///     <para>Runs the readback with a caller-provided, already armed watchdog; the render thread disposes it and a canceled token makes this run record a timeout. The engine factory and copy wait limit are injection points for tests only.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>已通过参数校验的请求。</para>
    ///     <para>The request that already passed argument validation.</para>
    /// </param>
    /// <param name="watchdog">
    ///     <para>已武装的看门狗。</para>
    ///     <para>An armed watchdog.</para>
    /// </param>
    /// <param name="engineFactory">
    ///     <para>引擎工厂；为 null 时在渲染线程上创建 <see cref="VulkanRenderEngine" />。</para>
    ///     <para>The engine factory; when null a <see cref="VulkanRenderEngine" /> is created on the render thread.</para>
    /// </param>
    /// <param name="copyWaitLimit">
    ///     <para>单帧回读等待上限；为 null 时取 <see cref="DefaultCopyWaitLimit" />。</para>
    ///     <para>Per-frame read-back wait limit; <see cref="DefaultCopyWaitLimit" /> when null.</para>
    /// </param>
    /// <returns>
    ///     <para>已填充的报告模型，尚未设置参数校验与「报告已写出」检查项，也没有最终结论。</para>
    ///     <para>The filled report model; the argument-validation and "report written" checks and the final outcome are not set yet.</para>
    /// </returns>
    internal static M8Report Run(M8ReadbackRequest request, M8Watchdog watchdog, Func<IReadbackRenderEngine>? engineFactory, TimeSpan? copyWaitLimit)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(watchdog);
        RenderWorker worker = RenderWorker.Start(request, watchdog, engineFactory, copyWaitLimit ?? DefaultCopyWaitLimit);

        // 调用线程只负责看门狗：时限到期后最多再等一个宽限期，仍不返回就按「看门狗触发」记为失败；不从本线程释放引擎或会话。
        TimeSpan limit = request.Timeout > TimeSpan.MaxValue - GraceAfterTimeout ? Timeout.InfiniteTimeSpan : request.Timeout + GraceAfterTimeout;
        return worker.Done.Wait(limit) ? worker.Report! : worker.Abandon();
    }

    // 看门狗触发后抛出的内部信号：由渲染线程在下一个检查点自行收尾，不是故障。
    private sealed class RunTimeoutException() : Exception("The M8 readback run exceeded its watchdog limit.");

    // 渲染线程发布的进度快照（不可变）：看门狗触发后的失败报告只能依赖它，不能读取仍在被渲染线程写入的对象。
    private sealed record M8Progress(string Phase, M8InputSection? Input, M8VideoTrackSection? VideoTrack, PlaybackStatistics Statistics,
                                     long SessionId, long Submitted, long ReadBack)
    {
        internal static readonly M8Progress Empty = new("starting", null, null, default, 0, 0, 0);
    }

    // 渲染线程的宿主：报告只在线程内构建，调用线程只在线程结束（完成事件置位）后读取它。
    private sealed class RenderWorker
    {
        private readonly M8ReadbackRequest _request;
        private readonly M8Watchdog _watchdog;
        private readonly Func<IReadbackRenderEngine>? _engineFactory;
        private readonly TimeSpan _copyWaitLimit;
        private readonly ManualResetEventSlim _done = new(false);
        private M8Progress _progress = M8Progress.Empty;

        private RenderWorker(M8ReadbackRequest request, M8Watchdog watchdog, Func<IReadbackRenderEngine>? engineFactory, TimeSpan copyWaitLimit)
        {
            _request = request;
            _watchdog = watchdog;
            _engineFactory = engineFactory;
            _copyWaitLimit = copyWaitLimit;
        }

        // 完成事件不在任何线程上释放：看门狗触发后渲染线程可能仍在运行，释放后它再调用 Set 会使进程崩溃。
        internal ManualResetEventSlim Done => _done;

        internal M8Report? Report { get; private set; }

        internal static RenderWorker Start(M8ReadbackRequest request, M8Watchdog watchdog, Func<IReadbackRenderEngine>? engineFactory, TimeSpan copyWaitLimit)
        {
            var worker = new RenderWorker(request, watchdog, engineFactory, copyWaitLimit);
            var thread = new Thread(worker.RunOnThread) { IsBackground = true, Name = ThreadName };
            thread.Start();
            return worker;
        }

        // 看门狗触发后调用线程不再等待渲染线程：失败报告只能来自已发布的进度快照。
        internal M8Report Abandon() => Interrupted(timedOut: true, runnerFault: null);

        private M8Report Interrupted(bool timedOut, string? runnerFault)
        {
            M8Progress progress = Volatile.Read(ref _progress);
            var report = new M8Report { Mode = M8Arguments.ToText(M8Mode.Readback), Input = progress.Input, VideoTrack = progress.VideoTrack };
            PlaybackStatistics statistics = progress.Statistics;
            report.Playback = new M8PlaybackSection(AbandonedState, progress.SessionId, ControlledClockName, QueueCapacity, statistics,
                "渲染线程最后发布的快照，非最终数据。 / Last published render snapshot, not final statistics.");
            report.Readback = new M8ReadbackSummary
            {
                FramesSubmitted = progress.Submitted,
                FramesReadBack = progress.ReadBack,
                EndState = AbandonedState,
                TimedOut = timedOut,
                RunnerFault = runnerFault,
            };
            string snapshot =
                $"非最终快照：已提交 {progress.Submitted} 帧，已回读 {progress.ReadBack} 帧，队列深度 {statistics.QueueDepth}，剩余引用 {statistics.OutstandingReferences}。 / " +
                $"Non-final snapshot: {progress.Submitted} frames submitted, {progress.ReadBack} read back, queue depth {statistics.QueueDepth}, {statistics.OutstandingReferences} references outstanding.";
            if (timedOut)
            {
                string timeout = _request.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
                string grace = GraceAfterTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
                report.SetCheck(M8CheckNames.RunTimedOut, M8CheckStatus.Fail,
                                $"看门狗触发：渲染线程在 {timeout} s 时限加 {grace} s 宽限期后仍未返回，停在阶段「{progress.Phase}」；{snapshot}引擎与会话没有从其他线程释放。 / " +
                                $"The watchdog fired: the render thread had not returned {timeout} s limit plus a {grace} s grace period later and stopped in phase \"{progress.Phase}\"; {snapshot}The engine and session were not released from another thread.");
            }

            if (runnerFault is not null)
            {
                report.SetCheck(M8CheckNames.RunnerFault, M8CheckStatus.Fail,
                                $"运行器自身发生未预期异常（阶段「{progress.Phase}」）：{runnerFault} / The runner itself hit an unexpected exception (phase \"{progress.Phase}\"): {runnerFault}");
            }

            const string notRun = "渲染线程没有完成运行，该项没有执行。 / The render thread did not finish its run, so this check did not run.";
            foreach (string name in FlowChecks) report.SetCheck(name, M8CheckStatus.NotRun, notRun);
            return report;
        }

        private void RunOnThread()
        {
            try
            {
                Report = Execute(_request, _watchdog, _engineFactory, _copyWaitLimit, Publish, out var deferred);
                if (deferred is { } release)
                {
                    // 先交付超时报告，再由原渲染线程等待排空，避免销毁仍在使用的资源。
                    _done.Set();
                    try
                    {
                        release.Drain.GetAwaiter().GetResult();
                        release.Engine.Dispose();
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        Trace.TraceError(Describe(error));
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Execute 已把预期内的失败转成结论；走到这里的是它自身的缺陷，同样不向调用线程抛出。
                Report = Interrupted(timedOut: false, runnerFault: M8DecodeRunner.DescribeException(exception));
            }
            finally
            {
                // 看门狗由渲染线程释放；释放不取消令牌，正常结束不会被误记为超时。
                _watchdog.Dispose();
                _done.Set();
            }
        }

        private void Publish(string phase, RunState state)
        {
            PassState pass = state.Padded ?? state.Compact;
            TakeStatistics(pass.Session, pass);
            Volatile.Write(ref _progress, new M8Progress(phase, state.Input, state.VideoTrack, pass.Statistics,
                                                        pass.SessionId, pass.FramesSubmitted, pass.FramesReadBack));
        }
    }

    // 渲染线程上的主体：建立引擎与离屏目标 → 紧凑行距一遍 →（声明了受控样本时）分离后重新附着再跑带填充行距一遍 → 释放并复核。
    private static M8Report Execute(M8ReadbackRequest request, M8Watchdog watchdog, Func<IReadbackRenderEngine>? engineFactory, TimeSpan copyWaitLimit,
                                    Action<string, RunState> publish, out (Task Drain, IReadbackRenderEngine Engine)? deferred)
    {
        long started = Stopwatch.GetTimestamp();
        var report = new M8Report { Mode = M8Arguments.ToText(M8Mode.Readback) };
        var state = new RunState(report, publish);
        IReadbackRenderEngine? engine = null;
        try
        {
            state.LiveBeforeOpen = MediaNativeObjectTracker.LiveCount;
            state.Phase = "input";
            publish(state.Phase, state);
            state.Input = M8DecodeRunner.DescribeInput(request.InputPath, watchdog.Token);
            publish("input", state);
            ThrowIfExpired(watchdog);
            (report.Libraries, report.LibrariesError) = M8DecodeRunner.DescribeLibraries();

            ThrowIfExpired(watchdog);
            state.Phase = "engine create";
            engine = engineFactory is null ? new VulkanRenderEngine() : engineFactory();
            engine.RenderOptions = new VideoRenderOptions { DitherEnabled = request.Dither, DebandEnabled = request.Deband };

            state.Phase = "engine initialize and attach";
            long attachStarted = Stopwatch.GetTimestamp();
            engine.Initialize();
            ThrowIfExpired(watchdog);
            engine.AttachReadbackTarget(request.Width, request.Height);
            state.AttachElapsed = M8DecodeRunner.MicrosecondsSince(attachStarted);
            state.TargetAttached = true;
            state.Gpu = DescribeGpu(engine, request);
            publish("attached", state);

            ResolveReference(request.Expect, state);
            RunPass(request, engine, watchdog, copyWaitLimit, state, padded: false);
            if (request.Expect == M8Arguments.NoExpect)
                state.PaddedSkipped = "未声明受控样本。 / No controlled sample declared.";
            else if (state.Compact.EndState != nameof(PlaybackState.Ended) || state.Compact.Failure is not null)
                state.PaddedSkipped = "紧凑行距回读失败。 / The compact pass failed.";
            if (state.PaddedSkipped is null)
            {
                // 两遍之间必须分离成功再重新附着：验证「无窗口附着 → 首次复制 → 排空 → 重挂」。
                state.Phase = "detach between passes";
                publish(state.Phase, state);
                DetachTarget(engine, state, copyWaitLimit);
                if (state.DetachCompleted != 1)
                {
                    state.PaddedSkipped = "两遍之间的分离没有成功完成，带填充行距的一遍没有执行。 / The detach between the two passes did not complete, so the padded-stride pass did not run.";
                }
            }

            if (state.PaddedSkipped is null)
            {
                ThrowIfExpired(watchdog);
                state.Phase = "reattach";
                engine.AttachReadbackTarget(request.Width, request.Height);
                RunPass(request, engine, watchdog, copyWaitLimit, state, padded: true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RecordException(exception, state, watchdog);
        }
        finally
        {
            publish("release", state);
            Release(engine, state, copyWaitLimit);
        }

        deferred = state.DeferredRelease;
        state.TimedOut |= watchdog.HasExpired;
        state.TotalElapsed = M8DecodeRunner.MicrosecondsSince(started);
        return BuildReport(report, request, state);
    }

    // 整条链路跑一遍：新建会话（真实解码帧源 + 可控时钟 + 渲染引擎提交端），逐节拍提交、渲染、回读并校验，最后按需先取消会话。
    private static void RunPass(M8ReadbackRequest request, IReadbackRenderEngine engine, M8Watchdog watchdog, TimeSpan copyWaitLimit, RunState state, bool padded)
    {
        int compactRowBytes = checked(request.Width * BytesPerPixel);
        int rowBytes = checked(compactRowBytes + (padded ? PaddingBytes : 0));
        var buffer = new byte[checked(rowBytes * request.Height)];
        if (padded) buffer.AsSpan().Fill(PaddingSentinel);
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        PassState pass = padded ? state.Padded = new PassState { Padded = true } : state.Compact;
        pass.RowBytes = rowBytes;
        pass.CompactRowBytes = compactRowBytes;
        var context = new PassContext(request, engine, watchdog, copyWaitLimit, state, pass, buffer, rowBytes, pin.AddrOfPinnedObject());
        pass.Reader = context.Reader;
        long deliveredBefore = engine.ReadbackFrameCount;
        long started = Stopwatch.GetTimestamp();
        try
        {
            ThrowIfExpired(watchdog);
            context.Session = VideoPlaybackSession.Create(request.InputPath, engine, context.Clock,
                                                          new PlaybackCoreOptions { QueueCapacity = QueueCapacity, DeliveryConfirmation = PlaybackDeliveryConfirmation.Readback },
                                                          context.Capture.BeforeSubmit, context.Reader);
            pass.Session = context.Session;
            pass.SessionId = context.Session.SessionId;
            state.Phase = padded ? "padded pass: open" : "compact pass: open";
            state.PublishProgress();
            if (!Open(context)) return;

            state.Phase = padded ? "padded pass: frames" : "compact pass: frames";
            state.PublishProgress();
            TickLoop(context);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not RunTimeoutException)
        {
            // 引擎或会话在逐帧处理中抛出的异常按运行失败记录；会话随后由取消终止，帧由会话自己清理。
            pass.Failure ??= M8DecodeRunner.DescribeException(exception);
            CancelQuietly(context.Session, pass);
            pass.EndState = AbortedState;
        }
        finally
        {
            pass.RenderElapsed = M8DecodeRunner.MicrosecondsSince(started);
            TakeStatistics(context.Session, pass);

            // 尚未进入终态（超时、中止）的会话先取消并等待清理；已终态的会话留到引擎释放之后再释放。
            if (context.Session is { } pending && !pending.Core.Completion.IsCompleted) Quiesce(pending, pass, copyWaitLimit + GraceAfterTimeout);
            context.Capture.Dispose();
            pin.Free();
        }

        pass.EngineDelivered = engine.ReadbackFrameCount - deliveredBefore;
    }

    // 等待后台打开完成；成功时并入输入段并取得视频轨，失败时把原因留在这一遍的过程状态里。
    private static bool Open(PassContext context)
    {
        PassState pass = context.Pass;
        long started = Stopwatch.GetTimestamp();
        Task opening = context.Session!.Core.Opening;
        try
        {
            while (!opening.Wait(OpenPollMilliseconds)) ThrowIfExpired(context.Watchdog);
        }
        catch (AggregateException) when (opening.IsCompleted)
        {
            // 打开失败或打开前被取消：原因随后从帧源的打开结果读出。
        }

        pass.OpenElapsed = M8DecodeRunner.MicrosecondsSince(started);
        MediaOpenResult? opened = context.Session.Source.OpenResult;
        if (opened is { Succeeded: true } result)
        {
            pass.Opened = true;
            context.State.Input = M8DecodeRunner.WithOpenResult(context.State.Input!, result);
            context.State.VideoTrack = M8DecodeRunner.DescribeVideoTrack(result.Tracks!);
            return true;
        }

        pass.OpenFault = opened is { } failure
            ? $"{failure.Error.Kind}: {failure.Error.Message} {failure.Error.Detail}".TrimEnd()
            : "打开完成之前会话已被取消。 / The session was canceled before the open completed.";
        return false;
    }

    // 取消未进入终态的会话并等待清理完成；等待有上限，超时只记录，不再触碰会话。
    private static void Quiesce(VideoPlaybackSession session, PassState pass, TimeSpan limit)
    {
        try
        {
            if (!session.DisposeAsync().AsTask().Wait(limit))
            {
                pass.QuiesceTimedOut = true;
                pass.Failure ??= $"会话取消后清理在 {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s 内没有完成。 / The session cleanup did not complete within {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s after cancellation.";
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            pass.Failure ??= $"释放会话时抛出异常：{M8DecodeRunner.DescribeException(exception)} / Releasing the session threw: {M8DecodeRunner.DescribeException(exception)}";
        }
    }

    private static void CancelQuietly(VideoPlaybackSession? session, PassState pass)
    {
        try
        {
            session?.Cancel();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            pass.Failure ??= $"取消会话时抛出异常：{M8DecodeRunner.DescribeException(exception)} / Canceling the session threw: {M8DecodeRunner.DescribeException(exception)}";
        }
    }

    private static void TakeStatistics(VideoPlaybackSession? session, PassState pass)
    {
        if (session is null) return;
        pass.Statistics = session.Core.Statistics;
        pass.StatisticsTaken = true;
    }

    // 停止提交后分离离屏目标：异步排空在途帧，等待有上限；成功后才能重新附着或释放引擎。
    private static void DetachTarget(IReadbackRenderEngine engine, RunState state, TimeSpan limit)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            Task detach = engine.DetachReadbackTargetAsync();
            state.DetachTask = detach;
            if (!detach.Wait(limit))
            {
                state.DetachTimedOut = true;
                state.DetachFault ??= $"分离在 {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s 的等待上限内没有完成。 / The detach did not complete within the wait limit of {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.";
                return;
            }

            if (engine.IsReadbackTargetAttached)
            {
                state.DetachFault ??= "分离任务已完成，但引擎仍持有离屏目标。 / The detach task completed but the engine still owns the offscreen target.";
                return;
            }

            state.DetachCompleted++;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            state.DetachFault ??= exception is AggregateException aggregate ? Describe(aggregate.InnerException ?? aggregate) : Describe(exception);
        }
        finally
        {
            state.DetachElapsed += M8DecodeRunner.MicrosecondsSince(started);
        }
    }

    // 引擎计数在释放前读取，释放后再核对验证层计数、未归还引用与净存活数。
    private static void Release(IReadbackRenderEngine? engine, RunState state, TimeSpan copyWaitLimit)
    {
        state.LiveAfterRun = MediaNativeObjectTracker.LiveCount;
        if (engine is not null)
        {
            state.TargetAttachedAtEnd = state.DetachTask is { IsCompleted: false } || engine.IsReadbackTargetAttached;

            if (state.DetachFault is null && state.TargetAttachedAtEnd) DetachTarget(engine, state, copyWaitLimit);
            if (state.DetachTask is not { IsCompleted: false })
            {
                state.ValidationAfter = DescribeValidation(engine);
                state.CountersAfter = DescribeCounters(engine);
            }
        }

        long disposeStarted = Stopwatch.GetTimestamp();
        try
        {
            if (engine is not null && state.DetachTask is { IsCompleted: false } pending)
            {
                state.DisposeFault = "分离超时，排空成功后再释放引擎。 / Detach timed out. Disposal deferred until successful drain.";
                state.DeferredRelease = (pending, engine);
            }
            else if (state.DetachFault is null || state.DetachTask is { IsCompletedSuccessfully: true })
            {
                engine?.Dispose();
                // Vulkan 上下文保留累计计数，覆盖销毁设备期间的消息。
                if (engine is VulkanRenderEngine) state.ValidationAfter = DescribeValidation(engine) ?? state.ValidationAfter;
            }
            else
            {
                state.DisposeFault = state.DetachFault;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            state.DisposeFault ??= $"释放引擎时抛出异常：{Describe(exception)} / Releasing the engine threw: {Describe(exception)}";
        }
        state.DisposeElapsed = M8DecodeRunner.MicrosecondsSince(disposeStarted);

        // 会话清理独立于引擎分离结果。
        foreach (PassState pass in state.Passes())
        {
            if (pass.Session is null) continue;
            try
            {
                if (!pass.Session.DisposeAsync().AsTask().Wait(copyWaitLimit + GraceAfterTimeout))
                {
                    state.DisposeFault ??= "会话释放的清理在等待上限内没有完成。 / The session cleanup did not complete within the wait limit while releasing.";
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                state.DisposeFault ??= $"释放会话时抛出异常：{Describe(exception)} / Releasing a session threw: {Describe(exception)}";
            }

            TakeStatistics(pass.Session, pass);
            pass.OutstandingReferences = pass.Statistics.OutstandingReferences;
            pass.OutstandingFrames = pass.Reader!.OutstandingFrameCount;
            pass.ReaderDisposeCount = pass.Reader.DisposeCount;
            pass.ReaderCleanupFault = pass.Reader.CleanupFault;
        }

        state.LiveAfterDispose = MediaNativeObjectTracker.LiveCount;
    }

    // 节拍循环：先消费已完成帧，再 Tick；有帧提交则渲染并等待回读、逐帧校验；直到会话进入终态或运行器中止。
    private static void TickLoop(PassContext context)
    {
        VideoPlaybackSession session = context.Session!;
        IReadbackRenderEngine engine = context.Engine;
        PassState pass = context.Pass;
        var spin = new SpinWait();
        int busyStreak = 0;
        long idleStarted = -1;
        while (true)
        {
            ThrowIfExpired(context.Watchdog);

            // 正常流程里每一步都已取回结果；这里仍取到说明有结果滞留，计入异常消费。
            while (engine.TryCopyReadbackFrame(context.Destination, context.RowBytes))
            {
                pass.UnexpectedCopies++;
                ThrowIfExpired(context.Watchdog);
            }

            // 稳态分配测量区间：只包住「Core.Tick() 内的 SubmitFrame + RenderReadbackFrame()」这一对调用。
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            PlaybackTickResult tick = session.Core.Tick();
            if ((tick.Kind is PlaybackTickKind.FrameSubmitted or PlaybackTickKind.Busy) || tick.NextDueTicks >= 0) pass.OriginClockTicks ??= context.Clock.Now;

            switch (tick.Kind)
            {
                case PlaybackTickKind.FrameSubmitted:
                {
                    busyStreak = 0;
                    idleStarted = -1;

                    // 只重试暂时忙碌。源帧已被拒绝时，再次渲染可能返回上一帧。
                    spin.Reset();
                    string? renderFailure = null;
                    for (int attempt = 1; !engine.RenderReadbackFrame(); attempt++)
                    {
                        if (engine.LastReadbackFrameRejected)
                        {
                            pass.SourceRejections++;
                            renderFailure = "回读引擎拒绝了源帧。 / Readback engine rejected the source frame.";
                            break;
                        }

                        bool deviceUnusable = engine.IsDeviceUnusable;
                        if (deviceUnusable || attempt >= MaxConsecutiveRefusals)
                        {
                            renderFailure = deviceUnusable ? "设备不可用。 / Device unusable." : "渲染未被接受。 / Render refused.";
                            break;
                        }

                        ThrowIfExpired(context.Watchdog);
                        if (engine.TryCopyReadbackFrame(context.Destination, context.RowBytes)) pass.StaleCopies++;
                        spin.SpinOnce(sleep1Threshold: 16);
                    }

                    long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();
                    if (!HandleSubmitted(context, tick.FrameIndex, renderFailure, allocatedAfter - allocatedBefore)) return;
                    continue;
                }

                case PlaybackTickKind.NoDueFrame:
                {
                    busyStreak = 0;
                    if (tick.NextDueTicks >= 0)
                    {
                        // 下一帧尚未到期：把可控时钟推进到它的到期时刻。
                        context.Clock.AdvanceTo(pass.OriginClockTicks!.Value + tick.NextDueTicks);
                        idleStarted = -1;
                        continue;
                    }

                    PlaybackStatistics pending = session.Core.Statistics;
                    if (pending.ProducerCompleted && pending.LastFrameSubmitted)
                    {
                        // 生产端已完成、帧已全部出队：把媒体时间推进到末帧保持时长结束（末帧未确认时推进过交付确认超时），
                        // 由会话自己判定自然结束或 EndDelivery 故障。
                        long target = pending.LastFrameConfirmed ? Math.Max(0, pending.EndHoldUntilTicks) : pass.LastSubmittedMediaTicks + DeliveryTimeoutTicks + 1;
                        context.Clock.AdvanceTo(pass.OriginClockTicks!.Value + target);
                        idleStarted = -1;
                        continue;
                    }

                    // 队列为空而生产端没有完成：不推进媒体时间（否则后到的帧会被判迟到），只等待下一帧。
                    long now = Stopwatch.GetTimestamp();
                    if (idleStarted < 0) idleStarted = now;
                    else if (Stopwatch.GetElapsedTime(idleStarted) > MaxIdle)
                    {
                        string seconds = MaxIdle.TotalSeconds.ToString(CultureInfo.InvariantCulture);
                        pass.Failure ??= $"队列连续 {seconds} s 为空而生产端没有完成：已读 {pending.FramesRead} 帧，入队 {pending.FramesEnqueued} 帧。 / The queue stayed empty for {seconds} s while the producer had not completed: {pending.FramesRead} frames read, {pending.FramesEnqueued} enqueued.";
                        CancelQuietly(session, pass);
                        pass.EndState = AbortedState;
                        return;
                    }

                    spin.SpinOnce(sleep1Threshold: 16);
                    continue;
                }

                case PlaybackTickKind.Busy:
                {
                    // 待提交帧原样保留：下一节拍重试，不重复计交付。
                    idleStarted = -1;
                    if (++busyStreak >= MaxConsecutiveRefusals)
                    {
                        pass.Failure ??= $"提交端连续 {busyStreak} 次返回 Busy，帧 {tick.FrameIndex} 一直没有被接受。 / The submitter returned Busy {busyStreak} times in a row and frame {tick.FrameIndex} was never accepted.";
                        CancelQuietly(session, pass);
                        pass.EndState = AbortedState;
                        return;
                    }

                    spin.SpinOnce(sleep1Threshold: 16);
                    continue;
                }

                default:
                {
                    pass.EndState = tick.Kind.ToString();
                    pass.PlaybackFault = tick.Fault is { } fault ? $"{fault.Stage}: {fault.Message}" : null;
                    return;
                }
            }
        }
    }

    // 一帧已提交：渲染被接受后等待回读，确认交付，再在测量区间之外做哈希、填充比对与画面校验并写逐帧记录。返回 false 表示运行必须停止。
    private static bool HandleSubmitted(PassContext context, long frameIndex, string? failure, long hotPathAllocated)
    {
        RunState state = context.State;
        PassState pass = context.Pass;
        IReadbackRenderEngine engine = context.Engine;
        VideoPlaybackSession session = context.Session!;
        pass.FramesSubmitted++;
        if (pass.FirstIndex < 0) pass.FirstIndex = frameIndex;
        if (frameIndex != pass.NextExpectedIndex) pass.IndexBreaks++;
        pass.NextExpectedIndex = frameIndex + 1;
        pass.LastSubmittedMediaTicks = context.Clock.Now - pass.OriginClockTicks!.Value;

        bool measured = pass.FramesSubmitted > WarmUpFrames;
        if (measured)
        {
            pass.HotPathMeasuredFrames++;
            pass.HotPathTotalAllocatedBytes += hotPathAllocated;
            if (hotPathAllocated > pass.HotPathMaxAllocatedBytes) pass.HotPathMaxAllocatedBytes = hotPathAllocated;
            if (hotPathAllocated != 0) pass.HotPathNonZeroFrames++;
        }

        if (context.Request.Expect != M8Arguments.NoExpect && pass.FramesSubmitted > MaxRetainedFrames)
            throw new InvalidDataException("Controlled sample exceeds the maximum frame count.");
        if (context.Capture.SarRejected != 0 || !context.Capture.Hashed)
            pass.Failure ??= $"帧 {frameIndex} 的 SAR 或哈希无效。 / Invalid SAR or hash for frame {frameIndex}.";
        var source = context.Capture;
        if (!M8PixelChecks.MatchesSource(context.Request.Expect, source.Width, source.Height, source.SarNumerator, source.SarDenominator,
                                         source.PixelFormat, source.Color, source.Hdr))
            pass.Failure ??= $"帧 {frameIndex} 的元数据与样本定义不符。 / Metadata mismatch at frame {frameIndex}.";

        if (failure is not null) pass.RenderRefusals++;
        state.PublishProgress();
        long started = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var spin = new SpinWait();
        while (failure is null && !engine.TryCopyReadbackFrame(context.Destination, context.RowBytes))
        {
            ThrowIfExpired(context.Watchdog);
            if (engine.IsDeviceUnusable) failure = "设备不可用。 / Device unusable.";
            else if (Stopwatch.GetElapsedTime(started) >= context.CopyWaitLimit)
                failure = $"回读超时。 / Readback timed out after {context.CopyWaitLimit}.";
            else spin.SpinOnce(sleep1Threshold: 16);
        }

        long copyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (failure is not null)
        {
            string detail = $"帧 / Frame {frameIndex}: {failure}";
            pass.Failure ??= detail;
            AddRecord(context, frameIndex, new M8ReadbackInfo(false, null, hotPathAllocated, measured, copyAllocated, null,
                                                              [new M8Check(FrameReadbackCheck, M8CheckStatus.Fail, detail)], null));
            CancelQuietly(session, pass);
            pass.EndState = AbortedState;
            return false;
        }

        pass.FramesReadBack++;
        pass.CopyAllocatedBytesTotal += copyAllocated;
        double latencyMs = engine.LastReadbackLatency.TotalMilliseconds;
        pass.FirstLatencyMs ??= latencyMs;
        pass.LastLatencyMs = latencyMs;
        bool notified = session.Core.NotifyReadback(session.SessionId, frameIndex);
        state.PublishProgress();
        if (!notified) pass.Failure ??= $"帧 {frameIndex} 交付确认被拒绝。 / Confirmation rejected for frame {frameIndex}.";
        if (pass.Padded)
        {
            CompareWithCompact(context, frameIndex);
            return true;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        M8PixelHash.AppendPlane(hash, context.Buffer, pass.CompactRowBytes, context.Request.Height, context.RowBytes);
        string bgraSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (context.Request.Expect != M8Arguments.NoExpect) pass.Retained.Add(context.Buffer.ToArray());
        var frame = new M8BgraFrame(context.Buffer, context.RowBytes, context.Request.Width, context.Request.Height);
        var evaluation = M8PixelChecks.Evaluate(frame, context.Request.Expect, (int)frameIndex, state.ReferenceColor, pass.PreviousMarker);
        if (context.Request.Expect == S01 && evaluation.Samples.Count > 0) pass.PreviousMarker = evaluation.Samples[0];
        Accumulate(context, evaluation, frameIndex);
        string confirmation = notified ? "交付已确认。 / Delivery confirmed." : "交付确认被拒绝。 / Confirmation rejected.";
        evaluation.Checks.Insert(0, new M8Check(FrameReadbackCheck, notified ? M8CheckStatus.Pass : M8CheckStatus.Fail, confirmation));
        AddRecord(context, frameIndex, new M8ReadbackInfo(true, bgraSha256, hotPathAllocated, measured, copyAllocated, latencyMs,
                                                          evaluation.Checks, evaluation.Samples));
        return true;
    }

    /// <summary>
    ///     <para>逐行比对有效像素并检查行尾哨兵，不复制或重新分析画面。</para>
    ///     <para>Compares active pixels and checks row padding without copying or reanalyzing the picture.</para>
    /// </summary>
    private static void CompareWithCompact(PassContext context, long frameIndex)
    {
        PassState pass = context.Pass;
        var retained = context.State.Compact.Retained;
        long index = pass.FramesCompared++;
        byte[]? expected = index < retained.Count ? retained[(int)index] : null;
        bool identical = expected is not null;
        if (identical) pass.FramesComparedByteWise++;
        pass.PaddingChecked++;
        int width = pass.CompactRowBytes;
        for (int y = 0; y < context.Request.Height; y++)
        {
            ReadOnlySpan<byte> row = context.Buffer.AsSpan(y * context.RowBytes, context.RowBytes);
            if (expected is not null && !row[..width].SequenceEqual(expected.AsSpan(y * width, width))) identical = false;
            var padding = row[width..];
            int changed = padding.Length - padding.Count(PaddingSentinel);
            if (changed == 0) continue;
            pass.ChangedPaddingBytes += changed;
            pass.FirstPaddingChange ??= $"帧 / frame {frameIndex}, 行 / row {y}, 字节 / byte {padding.IndexOfAnyExcept(PaddingSentinel)}";
        }

        if (identical) return;
        pass.PixelMismatches++;
        pass.FirstMismatchFrame ??= frameIndex;
    }

    /// <summary>
    ///     <para>只记录紧凑行距的逐帧结果，保留色彩与峰值变化。</para>
    ///     <para>Records compact frames only, including changes in color and HDR metadata.</para>
    /// </summary>
    private static void AddRecord(PassContext context, long frameIndex, M8ReadbackInfo readback)
    {
        if (context.Pass.Padded) return;
        FrameCapture capture = context.Capture;
        long? rawPts = capture.RawPts == long.MinValue ? null : capture.RawPts;
        context.OriginRawPts ??= rawPts;
        (long? ptsTicks, long? durationTicks) = M8DecodeRunner.ConvertTiming(rawPts, context.OriginRawPts, capture.Duration,
                                                                           capture.TimeBaseNumerator, capture.TimeBaseDenominator);
        MediaColorInfo? color = capture.Color != context.PreviousColor ? capture.Color : null;
        MediaHdrMetadata? hdr = capture.Hdr != context.PreviousHdr ? capture.Hdr : null;
        context.PreviousColor = capture.Color;
        context.PreviousHdr = capture.Hdr;
        string? peakBasis = context.Engine is VulkanRenderEngine vulkan ? DescribeRendererPeakBasis(capture, vulkan.RenderOptions) : null;
        context.State.Report.Frames.Add(new M8FrameRecord(frameIndex, rawPts, new M8Ratio(capture.TimeBaseNumerator, capture.TimeBaseDenominator),
                                                          ptsTicks, ptsTicks is { } ticks ? M8TimeMath.ToMillisecondsText(ticks) : null,
                                                          capture.Duration > 0 ? capture.Duration : null, durationTicks,
                                                          capture.Hashed ? Convert.ToHexStringLower(capture.Digest) : string.Empty,
                                                          capture.TotalBytes, capture.Width, capture.Height, capture.PixelFormat.ToString(), color, hdr,
                                                          capture.Diagnostic, readback, peakBasis));
    }

    /// <summary>
    ///     <para>按渲染器峰值输入优先级标注 SDR 参考白或 HDR 峰值来源。</para>
    ///     <para>Labels SDR reference white or HDR peak provenance using the renderer's input precedence.</para>
    /// </summary>
    private static string DescribeRendererPeakBasis(FrameCapture frame, VideoRenderOptions options)
    {
        // 对应 ColorPipelineMath.ComputeHdrToneMapParameters 和 ResolveSourcePeakNits 的输入选择。
        if (frame.Color.Transfer.Value is not (MediaColorValue.Pq or MediaColorValue.Hlg)) return "sdrTargetReferenceWhite";
        if (options.OverrideContentPeakNits) return "optionsOverride";
        if (frame.Hdr.MaxContentLightLevel > 0) return $"maxContentLightLevel/{frame.Hdr.MaxContentLightLevelSource}";
        if (frame.Hdr.MasteringDisplayMaxLuminance > 0) return $"masteringDisplayMaxLuminance/{frame.Hdr.MasteringDisplayMaxLuminanceSource}";
        return "optionsFallback";
    }
#endif
