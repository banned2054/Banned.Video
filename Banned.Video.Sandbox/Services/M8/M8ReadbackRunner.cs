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

    /// <summary>
    ///     <para>仅依据样本定义建立独立参考，实际解码字段另记在帧报告中。</para>
    ///     <para>Builds the reference from the sample definition alone. Frame records carry the decoded fields.</para>
    /// </summary>
    private static void ResolveReference(string expect, RunState state)
    {
        state.ReferenceColor = M8PixelReference.ForSample(expect);
        if (state.ReferenceColor is not { } reference) return;

        static M8ColorFieldInfo Field(string value) => new(value, null, "SampleDefinition", null);
        state.ReferenceColorFields = new M8SampleColor(Field(reference.Matrix.ToString()), Field(reference.Primaries.ToString()),
                                                       Field(reference.Transfer.ToString()), Field(reference.Range.ToString()), null);
        state.ReferenceChain = M8PixelReference.DescribeChain(reference);
    }

    // 逐帧检查项按名称汇总到这一遍的过程状态；布局实测取首个有内容的帧作为代表，并记录首个不满足的帧。
    private static void Accumulate(PassContext context, M8FrameEvaluation evaluation, long frameIndex)
    {
        PassState pass = context.Pass;
        string expect = context.Request.Expect;
        bool declared = expect != M8Arguments.NoExpect;
        pass.MeasuredFrames++;
        M8LayoutMeasurement layout = evaluation.Layout;
        if (layout.Found)
        {
            pass.FirstBox ??= (layout.Left, layout.Top, layout.Right - layout.Left, layout.Bottom - layout.Top);
            if (declared)
            {
                int deviation = M8PixelChecks.EdgeDeviation(in layout, M8PixelChecks.ExpectedBox(expect));
                pass.MaxEdgeDeviation = Math.Max(pass.MaxEdgeDeviation, deviation);
                if (deviation <= M8PixelChecks.LayoutTolerancePixels) pass.LayoutWithin++;
                else pass.FirstLayoutMismatch ??= frameIndex;
            }
        }
        else if (declared)
        {
            pass.BoxMissing++;
            pass.FirstLayoutMismatch ??= frameIndex;
        }

        if (layout.NonBlackBarPixels > 0)
        {
            pass.FirstBarsFrame ??= frameIndex;
            pass.FirstBarsPixel ??= $"({layout.FirstNonBlackBarX}, {layout.FirstNonBlackBarY})";
        }

        if (layout.NonOpaquePixels > 0)
        {
            pass.FirstAlphaFrame ??= frameIndex;
            pass.FirstAlphaPixel ??= $"({layout.FirstNonOpaqueX}, {layout.FirstNonOpaqueY})";
        }

        foreach (M8Check check in evaluation.Checks)
        {
            if (!pass.Tallies.TryGetValue(check.Name, out Tally? tally))
            {
                tally = new Tally();
                pass.Tallies[check.Name] = tally;
            }

            tally.Add(check);
        }
    }

    private static M8GpuSection DescribeGpu(IReadbackRenderEngine engine, M8ReadbackRequest request)
    {
        VulkanDiagnostics? diagnostics = ReadDiagnostics(engine);
        bool known = diagnostics.HasValue;
        VulkanDiagnostics value = diagnostics.GetValueOrDefault();
        VideoRenderOptions options = engine.RenderOptions;
        return new M8GpuSection(
            engine.BackendName, engine.AdapterName,
            known ? FormatApiVersion(value.InstanceApiVersion) : null,
            known ? FormatApiVersion(value.DeviceApiVersion) : null,
            known ? value.DriverVersion.ToString(CultureInfo.InvariantCulture) : null,
            request.Width, request.Height, null, TargetFormatNote,
            known ? value.NativeR16UnormTextureSupported : null,
            known ? value.NativeR16G16UnormTextureSupported : null,
            known ? value.ActiveUploadPath : null,
            new M8RenderOptionsInfo(options.ScalingFilter.ToString(), options.PeakNits, options.TargetNits, options.TargetTransfer.ToString(),
                                    options.ToneMappingEnabled, options.DebandEnabled, options.DitherEnabled),
            DescribeValidation(engine),
            null, null, null, null, null, null, null, null, null);
    }

    // 非 Vulkan 引擎（测试替身）没有验证层读数，返回 null。
    private static VulkanDiagnostics? ReadDiagnostics(IReadbackRenderEngine engine)
    {
        if (engine is not VulkanRenderEngine vulkan) return null;
        try
        {
            return vulkan.Diagnostics;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static M8ValidationCounts? DescribeValidation(IReadbackRenderEngine engine)
    {
        VulkanDiagnostics? diagnostics = ReadDiagnostics(engine);
        if (!diagnostics.HasValue) return null;
        VulkanDiagnostics value = diagnostics.GetValueOrDefault();
        return new M8ValidationCounts(value.ValidationEnabled, value.ValidationErrorCount, value.ValidationWarningCount, value.LastError);
    }

    private static EngineCounters DescribeCounters(IReadbackRenderEngine engine)
    {
        long? submitted = null, uploads = null, readbacks = null;
        if (engine is VulkanRenderEngine vulkan)
        {
            (long frameSubmissions, long planeUploads, long imageReadbacks, _) = vulkan.TransferCounts;
            submitted = frameSubmissions;
            uploads = planeUploads;
            readbacks = imageReadbacks;
        }

        double? latencyMs = engine.ReadbackFrameCount > 0 ? engine.LastReadbackLatency.TotalMilliseconds : null;
        return new EngineCounters(submitted, uploads, readbacks, engine.ReadbackFrameCount, engine.ReadbackBytes, latencyMs, engine.IsDeviceUnusable);
    }

    private static string FormatApiVersion(uint version) => $"{version >> 22}.{(version >> 12) & 0x3FF}.{version & 0xFFF}";

    private static void ThrowIfExpired(M8Watchdog watchdog)
    {
        if (watchdog.HasExpired) throw new RunTimeoutException();
    }

    // 异常的归类：看门狗信号记为超时；引擎附着前的异常是环境（适配器、验证层）故障，附着后的是运行器或引擎故障。
    private static void RecordException(Exception exception, RunState state, M8Watchdog watchdog)
    {
        if (exception is RunTimeoutException || watchdog.HasExpired)
        {
            state.TimedOut = true;
            if (exception is not RunTimeoutException) state.RunnerFault ??= Describe(exception);
        }
        else if (state.TargetAttached) state.RunnerFault ??= Describe(exception);
        else state.EngineFault ??= Describe(exception);
    }

    private static string Describe(Exception exception) => M8DecodeRunner.DescribeException(exception);

    // 由过程状态得出报告的各段：图形、播放统计、回读汇总、布局实测、独立参考与带填充行距比对。
    private static M8Report BuildReport(M8Report report, M8ReadbackRequest request, RunState state)
    {
        PassState compact = state.Compact;
        PassState? padded = state.Padded;
        PlaybackStatistics statistics = compact.Statistics;
        state.RunnerFault ??= compact.Failure ?? padded?.Failure ?? padded?.OpenFault ?? padded?.PlaybackFault;
        if (state.CountersAfter is { DeviceUnusable: true })
            state.RunnerFault ??= "设备不可用。 / Device unusable.";
        string endState = compact.StatisticsTaken ? compact.EndState : NotRunState;

        report.Input = state.Input;
        report.VideoTrack = state.VideoTrack;
        report.Gpu = state.Gpu;
        if (state.Gpu is { } gpu && state.CountersAfter is { } counters && state.ValidationAfter is { } validation)
        {
            report.Gpu = gpu with
            {
                ValidationAfter = validation,
                EngineSubmittedFrames = counters.Submitted,
                EnginePlaneUploads = counters.Uploads,
                EngineReadbackCommands = counters.ReadbackCommands,
                EngineReadbackFrames = counters.FramesDelivered,
                EngineReadbackBytes = counters.Bytes,
                LastReadbackLatencyMs = counters.LatencyMs,
                DeviceUnusable = counters.DeviceUnusable,
                TargetAttachedAtEnd = state.TargetAttachedAtEnd,
            };
        }

        string note = padded is null
            ? string.Empty
            : $"带填充行距的一遍是另一个会话：终态 {padded.EndState}，提交 {padded.FramesSubmitted} 帧，回读 {padded.FramesReadBack} 帧。 / " +
              $"The padded-stride pass ran as a second session: end state {padded.EndState}, {padded.FramesSubmitted} frames submitted, {padded.FramesReadBack} read back.";
        report.Playback = new M8PlaybackSection(endState, compact.SessionId, ControlledClockName, QueueCapacity, statistics, note);
        report.Readback = new M8ReadbackSummary
        {
            FramesSubmitted = compact.FramesSubmitted,
            FramesReadBack = compact.FramesReadBack,
            RenderRefusedFrames = compact.RenderRefusals,
            EndState = endState,
            Fault = compact.PlaybackFault ?? compact.Failure,
            CleanupFault = statistics.CleanupFault is { } cleanup ? $"{cleanup.Stage}: {cleanup.Message}" : compact.ReaderCleanupFault,
            TimedOut = state.TimedOut || state.DetachTimedOut,
            RunnerFault = state.RunnerFault,
            DisposeFault = state.DisposeFault,
            OpenElapsedMicroseconds = compact.OpenElapsed,
            AttachElapsedMicroseconds = state.AttachElapsed,
            RenderElapsedMicroseconds = compact.RenderElapsed,
            DetachElapsedMicroseconds = state.DetachElapsed,
            DisposeElapsedMicroseconds = state.DisposeElapsed,
            TotalElapsedMicroseconds = state.TotalElapsed,
            NativeObjectsLive = new M8NativeObjectCounts(state.LiveBeforeOpen, state.LiveAfterRun, state.LiveAfterDispose),
            OutstandingReferences = compact.OutstandingReferences >= 0 ? compact.OutstandingReferences : padded is { OutstandingReferences: >= 0 } second ? second.OutstandingReferences : 0,
            WarmUpFrames = WarmUpFrames,
            HotPathMeasuredFrames = compact.HotPathMeasuredFrames,
            HotPathMaxAllocatedBytes = compact.HotPathMaxAllocatedBytes,
            HotPathTotalAllocatedBytes = compact.HotPathTotalAllocatedBytes,
            HotPathNonZeroFrames = compact.HotPathNonZeroFrames,
            CopyAllocatedBytesTotal = compact.CopyAllocatedBytesTotal,
            FirstFrameLatencyMs = compact.FirstLatencyMs,
            LastFrameLatencyMs = compact.LastLatencyMs,
            PaddedPassFramesReadBack = padded?.FramesReadBack,
        };
        report.Layout = BuildLayout(request.Expect, compact);
        report.Reference = BuildReference(request.Expect, state);
        report.PaddedStridePass = BuildPaddedSection(request, state);
        ApplyChecks(report, request, state);
        return report;
    }

    private static M8LayoutSection BuildLayout(string expect, PassState compact)
    {
        bool declared = expect != M8Arguments.NoExpect;
        int? left = null, top = null, width = null, height = null;
        if (compact.FirstBox is { } box) (left, top, width, height) = (box.Left, box.Top, box.Width, box.Height);
        M8PixelRect expected = declared ? M8PixelChecks.ExpectedBox(expect) : default;
        return new M8LayoutSection(
            M8PixelChecks.ContentCriterionText, left, top, width, height,
            declared ? (int?)expected.Left : null, declared ? (int?)expected.Top : null, declared ? (int?)expected.Width : null, declared ? (int?)expected.Height : null,
            declared ? M8PixelChecks.LayoutBasis(expect) : null,
            compact.MeasuredFrames,
            declared ? compact.LayoutWithin : null,
            declared && compact.FirstBox is not null ? (int?)compact.MaxEdgeDeviation : null,
            declared ? compact.FirstLayoutMismatch : null,
            declared ? compact.MeasuredFrames > 0 && compact.FirstBarsFrame is null : null,
            compact.FirstBarsFrame, compact.FirstBarsPixel,
            compact.FirstAlphaFrame is null, compact.FirstAlphaFrame, compact.FirstAlphaPixel);
    }

    private static M8ReferenceSection BuildReference(string expect, RunState state)
    {
        M8ReferenceColor? color = state.ReferenceColor;
        bool resolved = color.HasValue;
        M8ReferenceColor value = color.GetValueOrDefault();
        return new M8ReferenceSection(
            expect, M8PixelReference.SourceDescription, state.ReferenceColorFields,
            resolved ? (int?)value.BitDepth : null,
            resolved ? value.SourcePeakNits : (double?)null,
            resolved ? value.TargetPeakNits : (double?)null,
            state.ReferenceChain,
            M8PixelChecks.ChannelTolerance(expect), M8PixelChecks.LayoutTolerancePixels);
    }

    private static M8PaddedStrideSection BuildPaddedSection(M8ReadbackRequest request, RunState state)
    {
        int compactRowBytes = checked(request.Width * BytesPerPixel);
        if (state.Padded is not { } padded)
        {
            return new M8PaddedStrideSection(0, compactRowBytes, PaddingSentinel, 0, 0, null, null, 0, null,
                                             state.PaddedSkipped ?? "带填充行距的一遍没有执行。 / The padded-stride pass did not run.");
        }

        return new M8PaddedStrideSection(padded.RowBytes, compactRowBytes, PaddingSentinel, padded.FramesCompared, padded.FramesComparedByteWise,
                                         padded.FramesCompared > 0 ? (bool?)(padded.PixelMismatches == 0) : null,
                                         padded.PaddingChecked > 0 ? (bool?)(padded.ChangedPaddingBytes == 0) : null,
                                         padded.ChangedPaddingBytes, padded.FirstMismatchFrame, padded.FirstPaddingChange);
    }

    // 检查项表：流程检查按「前序步骤是否到达」记 Pass / Fail / NotRun；只对特定样本适用的检查项在不适用时记 NotRun 且不算失败。
    private static void ApplyChecks(M8Report report, M8ReadbackRequest request, RunState state)
    {
        PassState compact = state.Compact;
        PassState? padded = state.Padded;
        PlaybackStatistics statistics = compact.Statistics;
        string expect = request.Expect;
        bool declared = expect != M8Arguments.NoExpect;
        bool submitted = compact.FramesSubmitted > 0;

        if (declared)
        {
            bool complete = M8PixelChecks.MatchesFrameCount(expect, compact.FramesReadBack);
            report.SetCheck("SampleFrameCount", complete ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            $"样本 {expect} 回读 {compact.FramesReadBack} 帧。 / Sample {expect}: {compact.FramesReadBack} frames read back.");
        }

        string causeZh, causeEn;
        if (state.TimedOut) (causeZh, causeEn) = ($"看门狗触发，运行停在阶段「{state.Phase}」", $"the watchdog fired and the run stopped in phase \"{state.Phase}\"");
        else if (state.EngineFault is { } engineFault) (causeZh, causeEn) = ($"引擎建立失败：{engineFault}", $"establishing the engine failed: {engineFault}");
        else if (state.RunnerFault is { } runnerFault) (causeZh, causeEn) = ($"运行器或引擎异常：{runnerFault}", $"a runner or engine exception occurred: {runnerFault}");
        else (causeZh, causeEn) = ("前序步骤失败", "an earlier step failed");

        report.SetCheck(M8CheckNames.InputOpened, compact.Opened ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        compact.Opened
                            ? "输入已打开并建立持续解码状态。 / The input was opened and the continuous decode state was established."
                            : $"输入没有打开：{causeZh}。 / The input was not opened: {causeEn}.");

        bool adapterReady = state.TargetAttached && !string.IsNullOrEmpty(state.Gpu?.AdapterName);
        report.SetCheck(M8CheckNames.GpuAdapterReady, adapterReady ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        adapterReady
                            ? $"图形适配器与离屏目标就绪：{state.Gpu!.AdapterName}（{state.Gpu.BackendName}）。 / The graphics adapter and offscreen target are ready: {state.Gpu.AdapterName} ({state.Gpu.BackendName})."
                            : $"图形适配器没有就绪：{causeZh}。 / The graphics adapter is not ready: {causeEn}.");

        report.SetCheck(M8CheckNames.ReadbackTargetAttached, state.TargetAttached ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                        state.TargetAttached
                            ? $"离屏目标已附着，尺寸 {request.Width}×{request.Height}。 / The offscreen target was attached at {request.Width}×{request.Height}."
                            : $"离屏目标没有附着：{causeZh}。 / The offscreen target was not attached: {causeEn}.");

        if (compact.FramesReadBack > 0)
        {
            report.SetCheck(M8CheckNames.FirstCopySucceeded, M8CheckStatus.Pass,
                            "首个回读帧已复制到宿主缓冲。 / The first read-back frame was copied to the host buffer.");
        }
        else if (submitted)
        {
            string failure = FirstFrameFailure(report) ?? compact.Failure ?? "首帧没有被取回。 / The first frame was not retrieved.";
            report.SetCheck(M8CheckNames.FirstCopySucceeded, M8CheckStatus.Fail, failure);
        }
        else
        {
            NotRunAfterFailure(report, M8CheckNames.FirstCopySucceeded);
        }

        if (!submitted)
        {
            NotRunAfterFailure(report, M8CheckNames.FrameIndexesContinuous);
            NotRunAfterFailure(report, M8CheckNames.NoLateSkips);
            NotRunAfterFailure(report, M8CheckNames.NoRejectedFrames);
            NotRunAfterFailure(report, M8CheckNames.EverySubmittedFrameReadBack);
            NotRunAfterFailure(report, M8CheckNames.LastFrameMatched);
            NotRunAfterFailure(report, M8CheckNames.EndedExactlyOnce);
        }
        else
        {
            static bool Continuous(PassState pass) => pass.FirstIndex == 0 && pass.IndexBreaks == 0;
            static bool AllReadBack(PassState pass) =>
                pass.FramesSubmitted == pass.Statistics.FramesRead &&
                pass.FramesSubmitted == pass.Statistics.FramesEnqueued &&
                pass.FramesSubmitted == pass.FramesReadBack &&
                pass.FramesSubmitted == pass.Statistics.SubmittedFrames &&
                pass.FramesSubmitted == pass.Statistics.ReadbackFrames && pass.FramesSubmitted == pass.EngineDelivered &&
                pass.UnexpectedCopies == 0 && pass.StaleCopies == 0 && pass.RenderRefusals == 0;
            static bool LastMatched(PassState pass) =>
                pass.StatisticsTaken && pass.Statistics.LastFrameIndex == pass.FramesSubmitted - 1 && pass.Statistics.LastFrameSubmitted && pass.Statistics.LastFrameConfirmed;
            static bool EndedOnce(PassState pass) => pass.EndState == nameof(PlaybackState.Ended) && pass.Statistics.TerminalNotifications == 1;

            long late = compact.Statistics.LateSkippedFrames + compact.Statistics.UnpresentedReplacedFrames + (padded?.Statistics.LateSkippedFrames ?? 0) + (padded?.Statistics.UnpresentedReplacedFrames ?? 0);
            long rejected = compact.Statistics.RejectedFrames + compact.SourceRejections +
                            (padded?.Statistics.RejectedFrames ?? 0) + (padded?.SourceRejections ?? 0);
            bool continuous = Continuous(compact) && (padded is null || Continuous(padded));
            bool allReadBack = AllReadBack(compact) && (padded is null || AllReadBack(padded));
            bool lastMatched = LastMatched(compact) && (padded is null || LastMatched(padded));
            bool endedOnce = EndedOnce(compact) && (padded is null || EndedOnce(padded));

            report.SetCheck(M8CheckNames.FrameIndexesContinuous, continuous ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            continuous
                                ? $"帧号从 0 起逐帧连续，没有断号；紧凑一遍 {compact.FramesSubmitted} 帧，带填充一遍 {padded?.FramesSubmitted ?? 0} 帧。 / Frame indexes run continuously from 0 with no gap; {compact.FramesSubmitted} frames in the compact pass and {padded?.FramesSubmitted ?? 0} in the padded pass."
                                : $"出现断号或首帧号不是 0：断号 {compact.IndexBreaks + (padded?.IndexBreaks ?? 0)} 处，首帧号 {(compact.FirstIndex < 0 ? "none" : compact.FirstIndex.ToString(CultureInfo.InvariantCulture))}。 / A gap was found or the first index is not 0: {compact.IndexBreaks + (padded?.IndexBreaks ?? 0)} gaps, first index {(compact.FirstIndex < 0 ? "none" : compact.FirstIndex.ToString(CultureInfo.InvariantCulture))}.");

            report.SetCheck(M8CheckNames.NoLateSkips, late == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            late == 0
                                ? "没有帧因迟到被跳过或被未确认的替换覆盖。 / No frame was skipped as late or replaced before its confirmation."
                                : $"{late} 帧被迟到跳过或替换（LateSkippedFrames + UnpresentedReplacedFrames，两遍合计）。 / {late} frames were skipped as late or replaced (LateSkippedFrames + UnpresentedReplacedFrames over both passes).");

            report.SetCheck(M8CheckNames.NoRejectedFrames, rejected == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            rejected == 0
                                ? "没有源帧被拒绝。 / No source frame was rejected."
                                : $"两遍共拒绝 {rejected} 个源帧。 / {rejected} source frames rejected across both passes.");

            report.SetCheck(M8CheckNames.EverySubmittedFrameReadBack, allReadBack ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            allReadBack
                                ? $"每一帧提交都对应一次渲染接受与一次宿主复制：紧凑一遍 {compact.FramesSubmitted} 帧，带填充一遍 {padded?.FramesSubmitted ?? 0} 帧；引擎计数与宿主计数一致。 / Every submitted frame has exactly one accepted render and one host copy: {compact.FramesSubmitted} frames in the compact pass and {padded?.FramesSubmitted ?? 0} in the padded pass; engine counters match the host counters."
                                : $"提交、回读与引擎计数不一致：紧凑一遍 提交 {compact.FramesSubmitted} / 回读 {compact.FramesReadBack} / 引擎交付 {compact.EngineDelivered}，渲染被拒 {compact.RenderRefusals}，滞留消费 {compact.UnexpectedCopies}，残留消费 {compact.StaleCopies}；带填充一遍 提交 {padded?.FramesSubmitted ?? 0} / 回读 {padded?.FramesReadBack ?? 0} / 引擎交付 {padded?.EngineDelivered ?? 0}。 / " +
                                  $"Submission, read-back and engine counters disagree: compact pass submitted {compact.FramesSubmitted} / read back {compact.FramesReadBack} / engine delivered {compact.EngineDelivered}, refusals {compact.RenderRefusals}, unexpected copies {compact.UnexpectedCopies}, stale copies {compact.StaleCopies}; padded pass submitted {padded?.FramesSubmitted ?? 0} / read back {padded?.FramesReadBack ?? 0} / engine delivered {padded?.EngineDelivered ?? 0}.");

            report.SetCheck(M8CheckNames.LastFrameMatched, lastMatched ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            lastMatched
                                ? $"末帧已提交且交付已确认：末帧号 {statistics.LastFrameIndex}。 / The last frame was submitted and its delivery was confirmed: last frame index {statistics.LastFrameIndex}."
                                : $"末帧没有匹配：末帧号 {statistics.LastFrameIndex}，已提交={statistics.LastFrameSubmitted}，已确认={statistics.LastFrameConfirmed}，本遍回读 {compact.FramesReadBack} 帧。 / The last frame did not match: last frame index {statistics.LastFrameIndex}, submitted={statistics.LastFrameSubmitted}, confirmed={statistics.LastFrameConfirmed}, {compact.FramesReadBack} frames read back in this pass.");

            report.SetCheck(M8CheckNames.EndedExactlyOnce, endedOnce ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            endedOnce
                                ? $"会话自然结束，终态通知恰好一次。 / The session ended naturally with exactly one terminal notification."
                                : $"会话没有恰好一次地自然结束：终态 {compact.EndState}，通知 {statistics.TerminalNotifications} 次{(padded is null ? "" : $"；带填充一遍终态 {padded.EndState}")}。 / The session did not end naturally exactly once: end state {compact.EndState}, {statistics.TerminalNotifications} notifications{(padded is null ? "" : $"; padded pass end state {padded.EndState}")}.");
        }

        // 样本检查项：只对特定样本适用的项在不适用时记 NotRun 且不算失败。
        if (expect == S01 && compact.FramesReadBack > 1)
            SetTally(report, M8PixelChecks.FrameMarkerIncreasingCheck, compact.Tallies.GetValueOrDefault(M8PixelChecks.FrameMarkerIncreasingCheck),
                     "角标逐帧递增。 / The marker increases in every frame.");

        Tally? tolerance = compact.Tallies.GetValueOrDefault(M8PixelChecks.FrameWithinToleranceCheck);
        if (expect is S03a or S06a or S06b)
        {
            string why = expect == S03a
                ? "样本 s03a 按定义只做通道排序：色块超出 BT.709 色域，数值由引擎的去饱和决定，没有数值参考。 / Sample s03a is defined for channel order only: its patches exceed the BT.709 gamut and their values come from the engine's desaturation, so there is no numeric reference."
                : $"样本 {expect} 按定义只做布局（SAR 处理），没有数值参考块。 / Sample {expect} is defined for layout only (SAR handling) and has no numeric reference block.";
            report.SetCheck(M8CheckNames.AllFramesWithinTolerance, M8CheckStatus.NotRun, why, notRunIsFailure: false);
        }
        else if (!declared)
        {
            report.SetCheck(M8CheckNames.AllFramesWithinTolerance, M8CheckStatus.NotRun,
                            "--m8-expect=none：没有声明受控样本，数值比对按请求没有执行。 / --m8-expect=none: no controlled sample is declared, so the numeric comparison was not run by request.",
                            notRunIsFailure: false);
        }
        else if (tolerance is not null && tolerance.Failed == 0 && tolerance.NotRun == 0)
        {
            report.SetCheck(M8CheckNames.AllFramesWithinTolerance, M8CheckStatus.Pass,
                            $"全部 {tolerance.Passed} 个已回读帧的采样点都与独立参考逐通道相差不超过 {M8PixelChecks.ChannelTolerance(expect)} 码。 / Every sample block of all {tolerance.Passed} read-back frames stays within {M8PixelChecks.ChannelTolerance(expect)} codes per channel of the independent reference.");
        }
        else
        {
            SetTally(report, M8CheckNames.AllFramesWithinTolerance, tolerance, string.Empty);
        }

        if (expect != S03a)
        {
            report.SetCheck(M8CheckNames.ChannelOrderCorrect, M8CheckStatus.NotRun,
                            "只有 s03a 声明了通道排序采样块，该项对其他样本不适用。 / Only s03a declares channel-order sample blocks, so this check does not apply to other samples.",
                            notRunIsFailure: false);
        }
        else
        {
            SetTally(report, M8CheckNames.ChannelOrderCorrect, compact.Tallies.GetValueOrDefault(M8PixelChecks.FrameChannelOrderCheck),
                     $"全部已回读帧的左块都明显偏红、右块都明显偏蓝（差值不小于 {M8PixelChecks.ChannelOrderDominance}），通道顺序正确。 / In every read-back frame the left block is clearly red-dominant and the right block blue-dominant (difference at least {M8PixelChecks.ChannelOrderDominance}), so the channel order is correct.");
        }

        if (!declared)
        {
            report.SetCheck(M8CheckNames.LayoutWithinOnePixel, M8CheckStatus.NotRun,
                            "--m8-expect=none：没有期望矩形，布局比对按请求没有执行。 / --m8-expect=none: there is no expected rectangle, so the layout comparison was not run by request.",
                            notRunIsFailure: false);
            report.SetCheck(M8CheckNames.BarsPureBlack, M8CheckStatus.NotRun,
                            "--m8-expect=none：没有期望内容矩形，留黑检查按请求没有执行。 / --m8-expect=none: there is no expected content rectangle, so the black-bar check was not run by request.",
                            notRunIsFailure: false);
        }
        else if (compact.MeasuredFrames == 0)
        {
            NotRunAfterFailure(report, M8CheckNames.LayoutWithinOnePixel);
            NotRunAfterFailure(report, M8CheckNames.BarsPureBlack);
        }
        else
        {
            long within = compact.LayoutWithin;
            bool layout = within == compact.MeasuredFrames;
            report.SetCheck(M8CheckNames.LayoutWithinOnePixel, layout ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            layout
                                ? $"{within} 帧的非黑包围盒四条边偏差都不超过 {M8PixelChecks.LayoutTolerancePixels} 像素，最大 {compact.MaxEdgeDeviation} 像素。 / The four edges of the non-black bounding box deviate by at most {M8PixelChecks.LayoutTolerancePixels} pixel in all {within} frames; the largest deviation is {compact.MaxEdgeDeviation} pixel."
                                : $"{within} / {compact.MeasuredFrames} 帧的包围盒在容差内，其中 {compact.BoxMissing} 帧没有找到内容像素，最大边偏差 {compact.MaxEdgeDeviation} 像素，首个不符的帧号 {compact.FirstLayoutMismatch}。 / The bounding box is within tolerance in {within} of {compact.MeasuredFrames} frames; {compact.BoxMissing} frames had no content pixel, the largest edge deviation is {compact.MaxEdgeDeviation} pixel and the first mismatching frame is {compact.FirstLayoutMismatch}.");
            SetTally(report, M8CheckNames.BarsPureBlack, compact.Tallies.GetValueOrDefault(M8PixelChecks.FrameBarsPureBlackCheck),
                     "全部已回读帧在期望内容矩形之外都是纯黑不透明 (0,0,0,255)。 / Every read-back frame is pure black and opaque (0,0,0,255) outside the expected content rectangle.");
        }

        SetTally(report, M8CheckNames.AlphaOpaque, compact.Tallies.GetValueOrDefault(M8PixelChecks.FrameAlphaOpaqueCheck),
                 "全部已回读帧的每个像素 alpha 都是 255。 / Every pixel of every read-back frame has alpha 255.");

        if (!declared)
        {
            report.SetCheck(M8CheckNames.PaddedStridePreserved, M8CheckStatus.NotRun,
                            "带填充行距的一遍只在声明受控样本时执行，该项不适用。 / The padded-stride pass runs only with a declared controlled sample, so this check does not apply.",
                            notRunIsFailure: false);
        }
        else if (padded is null)
        {
            report.SetCheck(M8CheckNames.PaddedStridePreserved, M8CheckStatus.NotRun,
                            state.PaddedSkipped ?? "带填充行距的一遍没有执行。 / The padded-stride pass did not run.");
        }
        else if (padded.FramesCompared == 0)
        {
            NotRunAfterFailure(report, M8CheckNames.PaddedStridePreserved);
        }
        else
        {
            bool preserved = padded.PixelMismatches == 0 && padded.ChangedPaddingBytes == 0 && padded.FramesCompared == compact.FramesReadBack;
            string shape = $"行距 {padded.RowBytes} 字节（像素区 {padded.CompactRowBytes} + 填充 {PaddingBytes}），比对 {padded.FramesCompared} 帧，其中 {padded.FramesComparedByteWise} 帧直接逐字节比对 / row stride {padded.RowBytes} bytes (pixel region {padded.CompactRowBytes} + padding {PaddingBytes}), {padded.FramesCompared} frames compared, {padded.FramesComparedByteWise} of them byte by byte";
            report.SetCheck(M8CheckNames.PaddedStridePreserved, preserved ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            preserved
                                ? $"{shape}：像素区与紧凑一遍逐帧相同，填充区全部保持 0xA5。 / {shape}: the pixel region matches the compact pass frame by frame and the padding kept 0xA5 everywhere."
                                : $"{shape}：像素区不同的帧 {padded.PixelMismatches} 个（首个帧号 {padded.FirstMismatchFrame}），被改动的填充字节 {padded.ChangedPaddingBytes} 个（{padded.FirstPaddingChange ?? "none"}）；紧凑一遍回读 {compact.FramesReadBack} 帧。 / {shape}: {padded.PixelMismatches} frames differ in the pixel region (first frame {padded.FirstMismatchFrame}), {padded.ChangedPaddingBytes} padding bytes were changed ({padded.FirstPaddingChange ?? "none"}); the compact pass read back {compact.FramesReadBack} frames.");
        }

        // 验证层：Debug 构建启用时必须零 Error / 零 Warning；未启用（Release / NativeAOT）或引擎不是 Vulkan 后端时记 NotRun 且不算失败。
        M8ValidationCounts? validation = state.ValidationAfter ?? state.Gpu?.ValidationBefore;
        if (validation is null)
        {
            const string noCounters = "引擎不是 VulkanRenderEngine（测试替身），没有验证层读数。 / The engine is not a VulkanRenderEngine (test double), so there are no validation counters.";
            report.SetCheck(M8CheckNames.ValidationLayerZeroErrors, M8CheckStatus.NotRun, noCounters, notRunIsFailure: false);
            report.SetCheck(M8CheckNames.ValidationLayerZeroWarnings, M8CheckStatus.NotRun, noCounters, notRunIsFailure: false);
        }
        else if (!validation.Value.ValidationEnabled)
        {
            const string disabled = "本构建没有启用验证层（validationEnabled=false），该项不参与判定。 / The validation layer is not enabled in this build (validationEnabled=false), so this check takes no part in the outcome.";
            report.SetCheck(M8CheckNames.ValidationLayerZeroErrors, M8CheckStatus.NotRun, disabled, notRunIsFailure: false);
            report.SetCheck(M8CheckNames.ValidationLayerZeroWarnings, M8CheckStatus.NotRun, disabled, notRunIsFailure: false);
        }
        else
        {
            M8ValidationCounts counts = validation.Value;
            report.SetCheck(M8CheckNames.ValidationLayerZeroErrors, counts.Errors == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            counts.Errors == 0
                                ? "验证层 Error 计数为 0。 / The validation layer reported zero errors."
                                : $"验证层 Error 计数为 {counts.Errors}，最后一条：{counts.LastError ?? "none"} / The validation layer reported {counts.Errors} errors; the last one: {counts.LastError ?? "none"}.");
            report.SetCheck(M8CheckNames.ValidationLayerZeroWarnings, counts.Warnings == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            counts.Warnings == 0
                                ? "验证层 Warning 计数为 0。 / The validation layer reported zero warnings."
                                : $"验证层 Warning 计数为 {counts.Warnings}，最后一条：{counts.LastError ?? "none"} / The validation layer reported {counts.Warnings} warnings; the last message: {counts.LastError ?? "none"}.");
        }

        int expectedDetaches = state.TargetAttached ? (padded is null ? 1 : 2) : 0;
        if (expectedDetaches == 0)
        {
            NotRunAfterFailure(report, M8CheckNames.DetachReadbackCompleted);
        }
        else if (state.DetachCompleted == expectedDetaches && state.DetachFault is null && !state.DetachTimedOut)
        {
            report.SetCheck(M8CheckNames.DetachReadbackCompleted, M8CheckStatus.Pass,
                            $"离屏目标分离 {expectedDetaches} 次，均成功完成，合计 {state.DetachElapsed} µs。 / The offscreen target was detached {expectedDetaches} time(s), each completed successfully, {state.DetachElapsed} µs in total.");
        }
        else
        {
            report.SetCheck(M8CheckNames.DetachReadbackCompleted, M8CheckStatus.Fail,
                            $"离屏目标应分离 {expectedDetaches} 次，成功 {state.DetachCompleted} 次：{state.DetachFault ?? "unknown / 未知"} / The offscreen target should have been detached {expectedDetaches} time(s) and {state.DetachCompleted} completed: {state.DetachFault ?? "unknown / 未知"}.");
        }

        bool sessions = compact.Session is not null;
        if (!sessions)
        {
            NotRunAfterFailure(report, M8CheckNames.NoOutstandingReferences);
            NotRunAfterFailure(report, M8CheckNames.NativeObjectsReleased);
        }
        else
        {
            string? referenceProblem = state.DisposeFault;
            foreach (PassState pass in state.Passes())
            {
                if (pass.Session is null) continue;
                if (pass.OutstandingReferences != 0 || pass.OutstandingFrames != 0)
                {
                    referenceProblem ??= $"会话剩余引用 {pass.OutstandingReferences}，解码会话未归还帧 {pass.OutstandingFrames} / {pass.OutstandingReferences} references remain in the session and {pass.OutstandingFrames} frames are unreturned in the decode session";
                }
                else if (pass.Statistics.CleanupFault is { } cleanupFault)
                    referenceProblem ??= $"{cleanupFault.Stage}: {cleanupFault.Message}";
                else if (pass.ReaderDisposeCount != 1 || pass.ReaderCleanupFault is not null || pass.QuiesceTimedOut)
                {
                    referenceProblem ??= $"解码会话没有完整释放（DisposeCount={pass.ReaderDisposeCount}）：{pass.ReaderCleanupFault ?? "cleanup did not complete in time / 清理超时"} / The decode session was not fully released (DisposeCount={pass.ReaderDisposeCount}): {pass.ReaderCleanupFault ?? "cleanup did not complete in time"}";
                }
            }

            report.SetCheck(M8CheckNames.NoOutstandingReferences, referenceProblem is null ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            referenceProblem is null
                                ? "释放后未归还的帧引用与剩余引用都是 0，解码会话已完整释放。 / Zero frame references and zero outstanding references remain after release, and the decode session was fully released."
                                : referenceProblem);
            report.SetCheck(M8CheckNames.NativeObjectsReleased, state.LiveAfterDispose == state.LiveBeforeOpen ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            state.LiveAfterDispose == state.LiveBeforeOpen
                                ? $"原生对象净存活数：运行前 {state.LiveBeforeOpen}，释放后 {state.LiveAfterDispose}。 / Native objects alive: {state.LiveBeforeOpen} before the run, {state.LiveAfterDispose} after release."
                                : $"原生对象净存活数没有回到运行前的值：运行前 {state.LiveBeforeOpen}，释放后 {state.LiveAfterDispose}。 / Native objects alive did not return to the pre-run value: {state.LiveBeforeOpen} before the run, {state.LiveAfterDispose} after release.");
        }

        if (compact.HotPathMeasuredFrames == 0)
        {
            report.SetCheck(M8CheckNames.RenderHotPathZeroAllocSteady, M8CheckStatus.NotRun,
                            $"只提交了 {compact.FramesSubmitted} 帧，预热 {WarmUpFrames} 帧后没有可测的稳态帧，该项没有执行（逐帧分配仍记录在 frames[]）。 / Only {compact.FramesSubmitted} frames were submitted, leaving no steady-state frame after the {WarmUpFrames} warm-up frames, so this check did not run (per-frame allocations are still recorded in frames[]).",
                            notRunIsFailure: false);
        }
        else
        {
            report.SetCheck(M8CheckNames.RenderHotPathZeroAllocSteady, compact.HotPathMaxAllocatedBytes == 0 ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                            compact.HotPathMaxAllocatedBytes == 0
                                ? $"预热 {WarmUpFrames} 帧后 {compact.HotPathMeasuredFrames} 帧的「Tick 内 SubmitFrame + RenderReadbackFrame」都是零堆分配。 / All {compact.HotPathMeasuredFrames} steady-state frames after the {WarmUpFrames} warm-up frames allocated zero bytes in \"SubmitFrame inside Tick + RenderReadbackFrame\"."
                                : $"预热 {WarmUpFrames} 帧后 {compact.HotPathMeasuredFrames} 帧里有 {compact.HotPathNonZeroFrames} 帧发生堆分配，单帧最大 {compact.HotPathMaxAllocatedBytes} 字节，合计 {compact.HotPathTotalAllocatedBytes} 字节。 / {compact.HotPathNonZeroFrames} of the {compact.HotPathMeasuredFrames} steady-state frames after the {WarmUpFrames} warm-up frames allocated; the largest per-frame figure is {compact.HotPathMaxAllocatedBytes} bytes, {compact.HotPathTotalAllocatedBytes} bytes in total.");
        }

        if (state.TimedOut)
        {
            string timeout = request.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
            report.SetCheck(M8CheckNames.RunTimedOut, M8CheckStatus.Fail,
                            $"看门狗触发：运行超过 {timeout} s 的时限，渲染线程停在阶段「{state.Phase}」；已提交 {compact.FramesSubmitted} 帧，已回读 {compact.FramesReadBack} 帧，队列深度 {statistics.QueueDepth}，剩余引用 {statistics.OutstandingReferences}。 / " +
                            $"The watchdog fired: the run exceeded the {timeout} s limit and the render thread stopped in phase \"{state.Phase}\"; {compact.FramesSubmitted} frames submitted, {compact.FramesReadBack} read back, queue depth {statistics.QueueDepth}, {statistics.OutstandingReferences} references outstanding.");
        }

        if (state.RunnerFault is { } fault)
        {
            report.SetCheck(M8CheckNames.RunnerFault, M8CheckStatus.Fail,
                            $"运行器或引擎发生未预期异常：{fault} / The runner or the engine hit an unexpected exception: {fault}");
        }
    }

    // 把逐帧检查项的汇总写成报告级检查项：有失败记 Fail 并带首个失败的帧号与明细。
    private static void SetTally(M8Report report, string name, Tally? tally, string passedDetail)
    {
        if (tally is null)
        {
            NotRunAfterFailure(report, name);
        }
        else if (tally.Failed > 0)
        {
            report.SetCheck(name, M8CheckStatus.Fail, $"{Counts(tally)}；第一个失败帧的明细：{tally.FirstDetail}");
        }
        else if (tally.NotRun > 0)
        {
            report.SetCheck(name, M8CheckStatus.NotRun, $"{Counts(tally)}；{tally.FirstDetail}");
        }
        else
        {
            report.SetCheck(name, M8CheckStatus.Pass, passedDetail);
        }
    }

    private static string Counts(Tally tally) =>
        $"{tally.Passed} 帧通过 / {tally.Failed} 帧失败 / {tally.NotRun} 帧未运行（{tally.Passed} passed / {tally.Failed} failed / {tally.NotRun} not run）；";

    // 前序步骤失败后的检查项：原因取检查项表里第一个失败的明细。
    private static void NotRunAfterFailure(M8Report report, string name)
    {
        string cause = "unknown / 未知";
        foreach (M8Check check in report.Checks)
        {
            if (check.Status != M8CheckStatus.Fail) continue;
            cause = check.Detail;
            break;
        }

        report.SetCheck(name, M8CheckStatus.NotRun, $"前序步骤没有成功完成，该项没有执行：{cause} / An earlier step did not complete successfully, so this check did not run: (see the zh half)");
    }

    // 首个没有被取回的帧在逐帧记录里的失败明细。
    private static string? FirstFrameFailure(M8Report report)
    {
        foreach (M8FrameRecord record in report.Frames.Records)
        {
            if (record.Readback is { Copied: false, Checks.Count: > 0 } readback) return readback.Checks![0].Detail;
        }

        return null;
    }

    private const string S01 = "s01";
    private const string S03a = "s03a";
    private const string S06a = "s06a";
    private const string S06b = "s06b";
    private const string AbortedState = "Aborted";

    // 队列为空而生产端未完成时的最长等待；到期按失败处理，不等到看门狗。
    private static readonly TimeSpan MaxIdle = TimeSpan.FromSeconds(30);

    private static readonly long DeliveryTimeoutTicks = new PlaybackCoreOptions().DeliveryTimeoutTicks;

    // 一次运行的过程状态：渲染线程写入，报告段与检查项从中得出。
    private sealed class RunState(M8Report report, Action<string, RunState> publish)
    {
        /// <summary>
        ///     <para>发布当前遍次的进度快照。</para>
        ///     <para>Publishes a progress snapshot for the current pass.</para>
        /// </summary>
        public void PublishProgress() => publish(Phase, this);

        public M8Report Report { get; } = report;

        public PassState Compact { get; } = new();

        public PassState? Padded { get; set; }

        public string Phase = "starting";

        public int LiveBeforeOpen;
        public int LiveAfterRun;
        public int LiveAfterDispose;
        public M8InputSection? Input;
        public M8VideoTrackSection? VideoTrack;
        public string? PaddedSkipped;
        public bool TargetAttached;
        public bool TargetAttachedAtEnd;
        public long AttachElapsed;
        public long DetachElapsed;
        public long DisposeElapsed;
        public long TotalElapsed;
        public int DetachCompleted;
        public bool DetachTimedOut;
        public string? DetachFault;
        public Task? DetachTask;
        public (Task Drain, IReadbackRenderEngine Engine)? DeferredRelease;
        public M8GpuSection? Gpu;
        public M8ValidationCounts? ValidationAfter;
        public EngineCounters? CountersAfter;
        public string? EngineFault;
        public string? RunnerFault;
        public string? DisposeFault;
        public bool TimedOut;
        public M8ReferenceColor? ReferenceColor;
        public M8SampleColor? ReferenceColorFields;
        public string? ReferenceChain;


        public IEnumerable<PassState> Passes()
        {
            yield return Compact;
            if (Padded is not null) yield return Padded;
        }
    }

    // 一遍（紧凑行距或带填充行距）的过程状态。
    private sealed class PassState
    {
        public bool Padded;
        public int RowBytes;
        public int CompactRowBytes;
        public bool Opened;
        public string? OpenFault;
        public long OpenElapsed;
        public long RenderElapsed;
        public long SessionId;
        public VideoPlaybackSession? Session;
        public MediaVideoReader? Reader;
        public PlaybackStatistics Statistics;
        public bool StatisticsTaken;
        public string EndState = NotRunState;
        public string? PlaybackFault;
        public string? Failure;
        public long FramesSubmitted;
        public long FramesReadBack;
        public long RenderRefusals;
        public long SourceRejections;
        public long UnexpectedCopies;
        public long StaleCopies;
        public long EngineDelivered;
        public long FirstIndex = -1;
        public long NextExpectedIndex;
        public long IndexBreaks;
        public long? OriginClockTicks;
        public long LastSubmittedMediaTicks;
        public long HotPathMeasuredFrames;
        public long HotPathMaxAllocatedBytes;
        public long HotPathTotalAllocatedBytes;
        public long HotPathNonZeroFrames;
        public long CopyAllocatedBytesTotal;
        public double? FirstLatencyMs;
        public double? LastLatencyMs;
        public bool QuiesceTimedOut;
        public int OutstandingReferences = -1;
        public int OutstandingFrames = -1;
        public int ReaderDisposeCount;
        public string? ReaderCleanupFault;
        public long MeasuredFrames;
        public (int Left, int Top, int Width, int Height)? FirstBox;
        public long BoxMissing;
        public long LayoutWithin;
        public int MaxEdgeDeviation;
        public long? FirstLayoutMismatch;
        public long? FirstBarsFrame;
        public string? FirstBarsPixel;
        public long? FirstAlphaFrame;
        public string? FirstAlphaPixel;
        public M8SampleResult? PreviousMarker;
        public Dictionary<string, Tally> Tallies { get; } = new(StringComparer.Ordinal);

        public List<byte[]> Retained { get; } = new();
        public long FramesCompared;
        public long FramesComparedByteWise;
        public long PixelMismatches;
        public long? FirstMismatchFrame;
        public long PaddingChecked;
        public long ChangedPaddingBytes;
        public string? FirstPaddingChange;
    }

    // 逐帧检查项按名称的汇总。
    private sealed class Tally
    {
        public long Passed;
        public long Failed;
        public long NotRun;
        public string? FirstDetail;

        /// <summary>
        ///     <para>累计检查结果并保留首条未通过的明细。</para>
        ///     <para>Counts check results and keeps the first non-passing detail.</para>
        /// </summary>
        public void Add(M8Check check)
        {
            if (check.Status == M8CheckStatus.Pass)
            {
                Passed++;
                return;
            }

            if (check.Status == M8CheckStatus.Fail) Failed++;
            else NotRun++;
            FirstDetail ??= check.Detail;
        }
    }

    private readonly record struct EngineCounters(long? Submitted, long? Uploads, long? ReadbackCommands, long FramesDelivered, long Bytes, double? LatencyMs, bool DeviceUnusable);

    // 一遍的逐帧上下文：引擎、会话、可控时钟、回调状态与宿主缓冲。
    private sealed class PassContext
    {
        public PassContext(M8ReadbackRequest request, IReadbackRenderEngine engine, M8Watchdog watchdog, TimeSpan copyWaitLimit, RunState state, PassState pass,
                           byte[] buffer, int rowBytes, nint destination)
        {
            Request = request;
            Engine = engine;
            Watchdog = watchdog;
            CopyWaitLimit = copyWaitLimit;
            State = state;
            Pass = pass;
            Buffer = buffer;
            RowBytes = rowBytes;
            Destination = destination;
            Reader = new MediaVideoReader();
            Capture = new FrameCapture(engine as VulkanRenderEngine);
        }

        public M8ReadbackRequest Request { get; }
        public IReadbackRenderEngine Engine { get; }
        public M8Watchdog Watchdog { get; }
        public TimeSpan CopyWaitLimit { get; }
        public RunState State { get; }
        public PassState Pass { get; }
        public byte[] Buffer { get; }
        public int RowBytes { get; }
        public nint Destination { get; }
        public MediaVideoReader Reader { get; }
        public FrameCapture Capture { get; }
        public ControlledClock Clock { get; } = new();
        public VideoPlaybackSession? Session { get; set; }
        public long? OriginRawPts { get; set; }
        public MediaColorInfo? PreviousColor { get; set; }
        public MediaHdrMetadata? PreviousHdr { get; set; }
    }

    // 由运行器手动推进的单调时钟：媒体时间与真实耗时无关，帧一到就「到期」。
    private sealed class ControlledClock : IPlaybackClock
    {
        private long _now;

        public long Now => _now;

        public void AdvanceTo(long ticks)
        {
            if (ticks > _now) _now = ticks;
        }
    }

    // beforeSubmit 回调的状态：回调在稳态分配测量区间内同步执行，必须零堆分配，只把值复制进字段，哈希写入预分配的缓冲。
    private sealed class FrameCapture : IDisposable
    {
        private readonly M8PixelHasher _hasher = new();
        private readonly VulkanRenderEngine? _vulkan;

        internal FrameCapture(VulkanRenderEngine? vulkan) => _vulkan = vulkan;

        public byte[] Digest { get; } = new byte[M8PixelHasher.DigestBytes];


        public bool Hashed { get; private set; }

        public int SarRejected { get; private set; }

        /// <summary>
        ///     <para>源帧像素宽高比分子。</para>
        ///     <para>Source sample aspect ratio numerator.</para>
        /// </summary>
        public int SarNumerator { get; private set; }

        /// <summary>
        ///     <para>源帧像素宽高比分母。</para>
        ///     <para>Source sample aspect ratio denominator.</para>
        /// </summary>
        public int SarDenominator { get; private set; }

        public long RawPts { get; private set; } = long.MinValue;

        public int TimeBaseNumerator { get; private set; }

        public int TimeBaseDenominator { get; private set; }

        public long Duration { get; private set; }

        public int Width { get; private set; }

        public int Height { get; private set; }

        public long TotalBytes { get; private set; }

        public MediaPixelFormat PixelFormat { get; private set; }

        public MediaHdrMetadata Hdr { get; private set; }

        public MediaColorInfo Color { get; private set; }

        public string? Diagnostic { get; private set; }

        public void BeforeSubmit(DecodedVideoFrame frame)
        {
            RawPts = frame.RawPts;
            TimeBaseNumerator = frame.TimeBaseNumerator;
            TimeBaseDenominator = frame.TimeBaseDenominator;
            Duration = frame.Duration;
            Width = frame.Width;
            Height = frame.Height;
            SarNumerator = frame.SarNumerator;
            SarDenominator = frame.SarDenominator;
            TotalBytes = frame.TotalBytes;
            PixelFormat = frame.PixelFormat;
            Hdr = frame.Hdr;
            Color = frame.Color;
            Diagnostic = frame.Diagnostic;

            // 样本宽高比在 SubmitFrame 之前交给引擎；解码层以 (0,0) 表示未指定，原样传入。
            if (_vulkan is not null)
            {
                try
                {
                    _vulkan.SetSampleAspectRatio(frame.SarNumerator, frame.SarDenominator, frame.Color.ChromaLocation);
                }
                catch (Exception exception) when (exception is ArgumentException or OverflowException)
                {
                    SarRejected++;
                }
            }

            try
            {
                // 有效像素哈希与 decode 报告同一算法；可复用哈希器只在首次创建时分配，不进入稳态测量。
                _hasher.ComputeDigest(frame, Digest);
                Hashed = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Hashed = false;
            }
        }

        public void Dispose() => _hasher.Dispose();
    }
}
