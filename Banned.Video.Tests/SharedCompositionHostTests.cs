using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证共享合成宿主的附着与排空行为。</para>
///     <para>Verifies shared composition host attachment and drain behavior.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SharedCompositionHostTests
{
    private static readonly SharedTextureTargetRequest InitialRequest =
        new(640, 360, PreferredHandleKind: SharedTextureHandleKind.D3D11NtHandle,
            PreferredSyncKind: SharedTextureSyncKind.Win32KeyedMutex, BufferCount: 2);

    /// <summary>
    ///     <para>公开分离入口等待消费者和引擎，且等待期间 UI 调度仍可运行。</para>
    ///     <para>The public detach waits for consumers and the engine while the UI dispatcher remains available.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void VideoViewDetachEngineAsync_WaitsForConsumersAndAsyncEngineDetach(bool failEngineDetach)
    {
        Dispatcher.UIThread.VerifyAccess();
        var view = new VideoView { PresentationMode = VideoPresentationMode.SharedComposition };
        SharedCompositionHost host = GetSharedHost(view);
        var first = new ControlledImage();
        var second = new ControlledImage();
        var allowEngineDetach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("Async device detach failed.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased)
        {
            DetachGate = allowEngineDetach.Task,
            DetachFailure = failEngineDetach ? failure : null,
        };
        var replacement = new FakeEngine(() => true);

        try
        {
            view.Engine = engine;
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            Task drain = view.DetachEngineAsync();
            Assert.That(view.Engine, Is.Null);
            Assert.That(view.IsCompositionAttached, Is.False);
            Assert.That(drain, Is.SameAs(host.DrainAsync()));
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(engine.DetachStarted.IsCompleted, Is.False);
            Assert.That(drain.IsCompleted, Is.False);

            first.CompleteRelease();
            Assert.That(engine.DetachStarted.IsCompleted, Is.False);
            second.CompleteRelease();
            PumpUntilCompleted(engine.DetachStarted);

            Assert.That(first.DisposedOnUiThread && second.DisposedOnUiThread, Is.True);
            Assert.That(engine.DetachStartedOnUiThread, Is.True);
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(drain.IsCompleted, Is.False);

            var uiWork = new TaskCompletionSource();
            Dispatcher.UIThread.Post(() => uiWork.SetResult());
            PumpUntilCompleted(uiWork.Task);
            view.Engine = replacement;
            Assert.That(host.TryAttachTarget(replacement, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(replacement.AttachRequests, Is.Empty);
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(drain.IsCompleted, Is.False);
            if (failEngineDetach) view.AbandonForProcessExit();

            allowEngineDetach.SetResult();
            PumpUntilCompleted(drain);
            Assert.That(drain.IsCompletedSuccessfully, Is.EqualTo(!failEngineDetach));
            if (failEngineDetach) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            Assert.That(engine.IsSharedTargetAttached, Is.EqualTo(failEngineDetach));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));

            view.Engine = replacement;
            Assert.That(view.Engine, Is.Null);
        }
        finally
        {
            allowEngineDetach.TrySetResult();
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>公开分离入口分离直出表面一次，并保留分离失败。</para>
    ///     <para>The public detach releases the direct surface once and preserves any detach failure.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void VideoViewDetachEngineAsync_DetachesDirectSurfaceAndPreservesResult(bool failDirectDetach)
    {
        Dispatcher.UIThread.VerifyAccess();
        var failure = new InvalidOperationException("Direct surface detach failed.");
        var engine = new FakeEngine(() => true) { DirectDetachFailure = failDirectDetach ? failure : null };
        var view = new VideoView { PresentationMode = VideoPresentationMode.DirectSwapchain, Engine = engine };
        DirectSurfaceAttached(view) = true;

        Task drain = view.DetachEngineAsync();

        Assert.That(drain.IsCompletedSuccessfully, Is.EqualTo(!failDirectDetach));
        if (failDirectDetach) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
        Assert.That(view.Engine, Is.Null);
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
        Assert.That(engine.DirectDetachCalls, Is.EqualTo(1));
        Assert.That(engine.DetachCalls, Is.Zero);
    }

    /// <summary>
    ///     <para>直出只跳过引擎明确拒绝的源帧，其他渲染异常仍停止调度。</para>
    ///     <para>Direct rendering skips only explicit source frame rejections. Other rendering failures still stop scheduling.</para>
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    [Platform("Win")]
    public void DirectTick_OnlyFrameRejectionKeepsScheduling(bool rejected, bool useFrameTick)
    {
        var cause = new NotSupportedException("Unsupported frame or target");
        var engine = new MeasuredDirectEngine { Failure = rejected ? new FrameRejectedException(cause) : cause };
        var tick = useFrameTick ? new RecoveringTickRecorder() : null;
        var view = new VideoView { Engine = engine, PresentationMode = VideoPresentationMode.DirectSwapchain, FrameTick = tick };
        SetHostHandle((DirectSwapchainHost)view.Children.Single(), 1);
        DirectTick(view, engine, 640, 360);
        Assert.That(engine.RenderCalls, Is.EqualTo(1));
        Assert.That(view.PendingFrame, Is.Null);
        Assert.That(engine.PresentedFrameCount, Is.Zero);
        Assert.That(ScheduleFailed(view), Is.EqualTo(!rejected));
        if (tick is not null)
            Assert.That(tick.Events, Is.EqualTo(new[]
            {
                (rejected ? "reject" : "fail", new VideoFrameStamp(7, 1), VideoPresentationPath.None)
            }));

        if (rejected)
        {
            engine.Failure = null;
            DirectTick(view, engine, 640, 360);
            Assert.That(engine.RenderCalls, Is.EqualTo(2));
            Assert.That(view.LastPresentationError, Is.Null);
            Assert.That(engine.PresentedFrameCount, Is.EqualTo(1));
            if (tick is not null)
            {
                var next = new VideoFrameStamp(7, 2);
                const VideoPresentationPath path = VideoPresentationPath.DirectSwapchain;
                Assert.That(tick.Events, Is.EqualTo(new[]
                {
                    ("reject", new VideoFrameStamp(7, 1), VideoPresentationPath.None), ("submit", next, path), ("deliver", next, path)
                }));
            }
        }
        else Assert.That(view.LastPresentationError, Does.Contain(cause.Message));

        CompleteDrain(view.DetachEngineAsync());
        Assert.That(engine.DirectDetachCalls, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>外部引擎用公开契约拒帧后可继续渲染，连续拒绝时限制重试频率。</para>
    ///     <para>External engines can resume after public-contract rejections, with bounded retries for repeated failures.</para>
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    [Platform("Win")]
    public void DirectTick_ExternalRejectionRecoversAfterValidSubmission(bool unsupported, bool persistent)
    {
        var engine = new DirectEngine { Failure = unsupported ? new NotSupportedException() : new ArgumentException() };
        var view = new VideoView { Engine = engine, PresentationMode = VideoPresentationMode.DirectSwapchain };
        SetHostHandle((DirectSwapchainHost)view.Children.Single(), 1);
        for (int tick = 0; tick < (persistent ? 200 : 1); tick++) DirectTick(view, engine, 640, 360);

        Assert.That(ScheduleFailed(view), Is.False);
        Assert.That(engine.RenderCalls, Is.InRange(1, 20));
        Assert.That(engine.PresentedFrameCount, Is.Zero);
        Assert.That(view.SteadyStateFrames, Is.Zero);
        SubmitDirectP010(engine);
        for (int tick = 0; tick < (persistent ? 16 : 1); tick++) DirectTick(view, engine, 640, 360);
        Assert.That(engine.PresentedFrameCount, Is.Positive);
        Assert.That(view.LastPresentationError, Is.Null);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>内置后端的非拒帧参数异常和外部后端的致命错误都必须停止调度。</para>
    ///     <para>Unmarked argument errors in built-in engines and fatal external errors must stop scheduling.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    [Platform("Win")]
    public void DirectTick_FatalRenderFailureStopsScheduling(bool builtIn)
    {
        DirectEngine engine = builtIn ? new MeasuredDirectEngine() : new DirectEngine();
        engine.Failure = builtIn ? new ArgumentException("target") : new InvalidOperationException("device");
        var view = new VideoView { Engine = engine, PresentationMode = VideoPresentationMode.DirectSwapchain };
        SetHostHandle((DirectSwapchainHost)view.Children.Single(), 1);
        DirectTick(view, engine, 640, 360);
        Assert.That(ScheduleFailed(view), Is.True);
        Assert.That(view.LastPresentationError, Does.Contain(engine.Failure.Message));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>直出静默等待时不计入预热或稳态，恢复呈现后重新预热。</para>
    ///     <para>Silent waits do not count toward direct warmup or steady state. Presenting again restarts warmup.</para>
    /// </summary>
    [Test]
    [Platform("Win")]
    public void DirectTick_WaitingAfterRejectionDoesNotCountAsPresentation()
    {
        var engine = new MeasuredDirectEngine();
        var view = new VideoView { Engine = engine, PresentationMode = VideoPresentationMode.DirectSwapchain };
        SetHostHandle((DirectSwapchainHost)view.Children.Single(), 1);
        for (int tick = 0; tick < 122; tick++) DirectTick(view, engine, 640, 360);
        Assert.That(view.SteadyStateFrames, Is.EqualTo(1));
        long presented = engine.PresentedFrameCount;
        engine.Failure = new FrameRejectedException(new NotSupportedException());
        DirectTick(view, engine, 640, 360);
        engine.Failure = null;
        engine.WaitingForInput = true;
        for (int tick = 0; tick < 200; tick++) DirectTick(view, engine, 640, 360);
        Assert.That(ScheduleFailed(view), Is.False);
        Assert.That(engine.PresentedFrameCount, Is.EqualTo(presented));
        Assert.That(view.SteadyStateFrames, Is.Zero);

        SubmitDirectP010(engine);
        for (int tick = 0; tick < 120; tick++) DirectTick(view, engine, 640, 360);
        Assert.That(view.SteadyStateFrames, Is.Zero);
        for (int tick = 0; tick < 80; tick++) DirectTick(view, engine, 640, 360);
        Assert.That(engine.PresentedFrameCount, Is.EqualTo(presented + 200));
        Assert.That(view.SteadyStateFrames, Is.EqualTo(80));
        Assert.That(view.MaxAllocatedBytesSteadyState, Is.Zero);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>共享缩放等待暂忙帧提交并被消费，再分离旧目标。</para>
    ///     <para>Shared resize waits for a busy frame to submit and drain before detaching.</para>
    /// </summary>
    [Test]
    public void SharedResize_WaitsForBusyFrameAndConsumption()
    {
        var tick = new TickRecorder();
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0), BusySlot = 0 };
        var view = new VideoView { Engine = engine, FrameTick = tick };
        var update = new TaskCompletionSource();
        var import = new TaskCompletionSource();
        BeginImport(GetSharedHost(view), engine, InitialRequest, import.Task, update.Task);
        import.SetResult();
        SharedTick(view, engine, 640, 360);
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        Assert.That(tick.Events, Is.Empty);
        engine.BusySlot = null;
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        Assert.That(tick.Events, Has.Count.EqualTo(1));
        Assert.That(GetSharedHost(view).IsAttached, Is.True);
        update.SetResult();
        SharedTick(view, engine, 800, 450);
        Assert.That(GetSharedHost(view).IsAttached, Is.False);
        Assert.That(tick.Requests, Is.EqualTo(1));
        var stamp = new VideoFrameStamp(7, 1);
        const VideoPresentationPath path = VideoPresentationPath.GpuShared;
        Assert.That(tick.Events, Is.EqualTo(new[] { ("submit", stamp, path), ("deliver", stamp, path) }));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>重挂优先使用新帧，仅为原会话重绘一次，重绘只归还令牌。</para>
    ///     <para>Resize prefers new input and redraws only once for the same session, returning just the token.</para>
    /// </summary>
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    public void SharedResize_RedrawsOnlyRetainedFrame(bool replaceTick, bool due, bool busy)
    {
        var tick = new TickRecorder();
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine, FrameTick = tick };
        SharedCompositionHost host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        SharedTick(view, engine, 640, 360);
        tick.Due = false;
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        Assert.That(host.IsAttached, Is.False);
        CompleteDrain(host.Detach());
        Assert.That(tick.Events, Has.Count.EqualTo(2));

        var replacement = new TickRecorder { Due = false };
        if (replaceTick) view.FrameTick = replacement;
        tick.Due = due;
        var token = new SharedTextureFrameToken(43, 0);
        engine.NextToken = token;
        if (busy) engine.BusySlot = 0;
        import = new TaskCompletionSource();
        var resized = InitialRequest with { PixelWidth = 800, PixelHeight = 450 };
        BeginImport(host, engine, resized, import.Task, Task.CompletedTask);
        import.SetResult();
        SharedTick(view, engine, 800, 450);
        tick.Due = false;
        engine.BusySlot = null;
        for (int i = 0; i < 10; i++) SharedTick(view, engine, 800, 450);

        Assert.That(host.IsAttached, Is.True);
        Assert.That(engine.RenderAttempts, Is.EqualTo(replaceTick ? 1 : busy ? 3 : 2));
        Assert.That(engine.Returns, Has.Count.EqualTo(replaceTick ? 1 : 2));
        if (!replaceTick) Assert.That(engine.Returns[1], Is.EqualTo((token, true)));
        Assert.That(host.FramesDelivered, Is.EqualTo(due ? 2 : 1));
        Assert.That(tick.Events, Has.Count.EqualTo(due ? 4 : 2));
        Assert.That(replacement.Events, Is.Empty);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>拒绝新帧后，尺寸重建仍能重绘上一帧，且只归还共享令牌。</para>
    ///     <para>After rejecting new input, resize can still redraw the last frame and only return its shared token.</para>
    /// </summary>
    [Test]
    public void SharedResize_RedrawsDeliveredFrameAfterRejectingNextInput()
    {
        var tick = new RecoveringTickRecorder();
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine, FrameTick = tick };
        SharedCompositionHost host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        SharedTick(view, engine, 640, 360);

        engine.FrameRejected = true;
        SharedTick(view, engine, 640, 360);
        engine.FrameRejected = false;
        tick.Due = false;
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        Assert.That(host.IsAttached, Is.False);
        CompleteDrain(host.Detach());

        var token = new SharedTextureFrameToken(43, 0);
        engine.NextToken = token;
        var resized = InitialRequest with { PixelWidth = 800, PixelHeight = 450 };
        import = new TaskCompletionSource();
        BeginImport(host, engine, resized, import.Task, Task.CompletedTask);
        import.SetResult();
        for (int i = 0; i < 3; i++) SharedTick(view, engine, 800, 450);

        const VideoPresentationPath path = VideoPresentationPath.GpuShared;
        var delivered = new VideoFrameStamp(7, 1);
        Assert.That(tick.Events, Is.EqualTo(new[]
        {
            ("submit", delivered, path), ("deliver", delivered, path),
            ("reject", new VideoFrameStamp(7, 2), VideoPresentationPath.None)
        }));
        Assert.That(view.PendingFrame, Is.Null);
        Assert.That(host.FramesDelivered, Is.EqualTo(1));
        Assert.That(engine.RenderAttempts, Is.EqualTo(3));
        Assert.That(engine.Returns, Has.Count.EqualTo(2));
        Assert.That(engine.Returns[1], Is.EqualTo((token, true)));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>连续拖动时两条合成路径都在旧目标持续取帧。</para>
    ///     <para>Both composition paths keep consuming input on the old target during continuous resize.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ContinuousResize_KeepsPlayingUntilStable(bool readback)
    {
        using var scope = AvaloniaLocator.EnterScope();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new ReadbackBitmapFactory());
        var tick = new TickRecorder();
        var engine = new SlowReadbackEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine, FrameTick = tick, ForceCompatibility = readback };
        if (!readback)
        {
            var import = new TaskCompletionSource();
            BeginImport(GetSharedHost(view), engine, InitialRequest, import.Task, Task.CompletedTask);
            import.SetResult();
        }

        for (int width = 640; width <= 655; width++) SharedTick(view, engine, width, 360);
        Assert.That(view.PresentationDiagnostics.PixelWidth, Is.EqualTo(640));
        Assert.That(view.PresentationDiagnostics.FramesDelivered, Is.EqualTo(readback ? 3 : 16));
        Assert.That(tick.Requests, Is.EqualTo(readback ? 4 : 16));
        for (int i = 0; i < 5 && view.IsCompositionAttached; i++) SharedTick(view, engine, 655, 360);
        Assert.That(view.IsCompositionAttached, Is.False);
        Assert.That(tick.Events, Has.Count.EqualTo(readback ? 8 : 32));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>异步导入回滚后回读重试重绘，换会话时不得发布旧画面。</para>
    ///     <para>Retries a redraw after asynchronous import rollback without publishing across sessions.</para>
    /// </summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void SharedResize_ReadbackAfterRollback(bool due, bool replaceDuringCopy)
    {
        using var scope = AvaloniaLocator.EnterScope();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new ReadbackBitmapFactory());
        var tick = new TickRecorder();
        var engine = new SlowReadbackEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine, FrameTick = tick };
        var host = GetSharedHost(view);
        CachedInterop(host) = new ControlledInterop();
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        SharedTick(view, engine, 640, 360);
        tick.Due = false;
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        CompleteDrain(host.DrainAsync());

        var failed = new TaskCompletionSource();
        var image = new ControlledImage { ImportCompleted = failed.Task };
        var resized = InitialRequest with { PixelWidth = 800, PixelHeight = 450 };
        var ready = new ControlledImage();
        ready.CompleteRelease();
        Assert.That(host.TryAttachTarget(engine, resized, slot => slot.SlotIndex == 0 ? image : ready), Is.False);
        failed.SetException(new NotSupportedException("Import unsupported"));
        SharedTick(view, engine, 800, 450);
        Assert.That(host.DrainAsync().IsCompleted, Is.False);
        Assert.That(view.IsCompositionAttached, Is.False);
        image.CompleteRelease();
        CompleteDrain(host.DrainAsync());

        engine.Busy = true;
        SharedTick(view, engine, 800, 450);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.CpuReadback));
        Assert.That(tick.Events, Has.Count.EqualTo(2));
        engine.Busy = false;
        tick.Due = due;
        SharedTick(view, engine, 800, 450);
        Assert.That(tick.Events, Has.Count.EqualTo(due ? 3 : 2));
        tick.Due = false;
        if (replaceDuringCopy) view.FrameTick = new TickRecorder { Due = false };
        for (int i = 0; i < 12; i++) SharedTick(view, engine, 800, 450);

        Assert.That(engine.DeliveredBytes, Is.EqualTo(800 * 450 * 4));
        Assert.That(view.PresentationDiagnostics.ReadbackBytes, Is.EqualTo(replaceDuringCopy ? 0 : engine.DeliveredBytes));
        Assert.That(view.PresentationDiagnostics.FramesDelivered, Is.EqualTo(due ? 2 : 1));
        Assert.That(tick.Events, Has.Count.EqualTo(due ? 4 : 2));
        Assert.That(view.Children.Count, Is.EqualTo(replaceDuringCopy ? 0 : 1));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>回读拒帧后重试暂忙的新帧，缩放和恢复只重绘同一会话的画面。</para>
    ///     <para>Retries busy input after rejection and redraws only within the same session on resize and recovery.</para>
    /// </summary>
    [Test]
    public void ReadbackResize_RetriesOnlyBusyInput()
    {
        using var scope = AvaloniaLocator.EnterScope();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new ReadbackBitmapFactory());
        var tick = new RecoveringTickRecorder();
        var engine = new SlowReadbackEngine { RejectInput = true };
        var view = new VideoView { Engine = engine, ForceCompatibility = true, FrameTick = tick };
        SharedTick(view, engine, 640, 360);
        Assert.That(view.PendingFrame, Is.Null);
        engine.RejectInput = false;
        engine.Busy = true;
        SharedTick(view, engine, 640, 360);
        SharedTick(view, engine, 800, 450);
        SharedTick(view, engine, 800, 450);
        Assert.That(engine.ReadbackDetachCalls, Is.Zero);
        engine.Busy = false;
        for (int i = 0; i < 5; i++) SharedTick(view, engine, 800, 450);
        Assert.That(engine.ReadbackDetachCalls, Is.Zero);
        SharedTick(view, engine, 800, 450);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        Assert.That(tick.Requests, Is.EqualTo(2));
        tick.Due = false;
        for (int i = 0; i < 12; i++) SharedTick(view, engine, 800, 360);
        Assert.That(engine.LastDeliveredSize, Is.EqualTo(new PixelSize(800, 360)));
        view.SimulateContextLoss();
        for (int i = 0; i < 72; i++) SharedTick(view, engine, 800, 360);
        view.FrameTick = new TickRecorder { Due = false };
        for (int i = 0; i < 12; i++) SharedTick(view, engine, 640, 360);
        Assert.That(engine.DeliveredBytes, Is.EqualTo((640 + 2 * 800) * 360 * 4));
        Assert.That(view.PresentationDiagnostics.FramesDelivered, Is.EqualTo(1));

        var stamp = new VideoFrameStamp(7, 2);
        const VideoPresentationPath path = VideoPresentationPath.CpuReadback;
        Assert.That(tick.Events, Is.EqualTo(new[]
        {
            ("reject", new VideoFrameStamp(7, 1), VideoPresentationPath.None), ("submit", stamp, path), ("deliver", stamp, path)
        }));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>记录单帧通知的顺序及标识。</para>
    ///     <para>Records the order and identity of frame notifications.</para>
    /// </summary>
    private class TickRecorder : IVideoFrameTick
    {
        internal readonly List<(string Event, VideoFrameStamp Stamp, VideoPresentationPath Path)> Events = [];
        internal int Requests;
        internal bool Due = true;

        /// <inheritdoc />
        public void OnTickSkipped(VideoTickSkipReason reason) { }

        /// <inheritdoc />
        public bool BeforeRender(out VideoFrameStamp stamp)
        {
            stamp = new VideoFrameStamp(7, ++Requests);
            return Due;
        }

        /// <inheritdoc />
        public void OnSubmitted(VideoFrameStamp stamp, VideoPresentationPath path) => Events.Add(("submit", stamp, path));

        /// <inheritdoc />
        public void OnDelivered(VideoFrameStamp stamp, VideoPresentationPath path) => Events.Add(("deliver", stamp, path));

        /// <inheritdoc />
        public void OnFailed(VideoFrameStamp stamp, string reason) => Events.Add(("fail", stamp, VideoPresentationPath.None));
    }

    /// <summary>
    ///     <para>显式记录可恢复的源帧拒绝。</para>
    ///     <para>Explicitly records recoverable source frame rejections.</para>
    /// </summary>
    private sealed class RecoveringTickRecorder : TickRecorder, IVideoFrameTick
    {
        /// <inheritdoc />
        void IVideoFrameTick.OnRejected(VideoFrameStamp stamp, string reason) => Events.Add(("reject", stamp, VideoPresentationPath.None));
    }

    /// <summary>
    ///     <para>未实现拒帧回调的节拍仍收到原失败通知。</para>
    ///     <para>Ticks that omit the rejection callback still receive the original failure notification.</para>
    /// </summary>
    [Test]
    public void FrameTick_DefaultRejectionDispatchesToFailure()
    {
        var tick = new TickRecorder();
        var stamp = new VideoFrameStamp(7, 1);
        ((IVideoFrameTick)tick).OnRejected(stamp, "Source rejected.");
        Assert.That(tick.Events, Is.EqualTo(new[] { ("fail", stamp, VideoPresentationPath.None) }));
    }

    /// <summary>
    ///     <para>直出须等呈现计数增加，空拍不重复渲染。</para>
    ///     <para>Direct delivery requires a count increase and idle ticks do not redraw.</para>
    /// </summary>
    [Test]
    public void DirectTick_ConfirmsOnlyAnActualPresentation()
    {
        var tick = new TickRecorder();
        var engine = new MeasuredDirectEngine { WaitingForInput = true };
        var view = new VideoView { Engine = engine, PresentationMode = VideoPresentationMode.DirectSwapchain, FrameTick = tick };
        SetHostHandle((DirectSwapchainHost)view.Children.Single(), 1);
        DirectTick(view, engine, 640, 360);
        Assert.That(tick.Events, Is.Empty);
        engine.WaitingForInput = false;
        DirectTick(view, engine, 640, 360);
        Assert.That(tick.Requests, Is.EqualTo(1));
        tick.Due = false;
        DirectTick(view, engine, 640, 360);
        Assert.That(engine.PresentedFrameCount, Is.EqualTo(1));
        var stamp = new VideoFrameStamp(7, 1);
        const VideoPresentationPath path = VideoPresentationPath.DirectSwapchain;
        Assert.That(tick.Events, Is.EqualTo(new[] { ("submit", stamp, path), ("deliver", stamp, path) }));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>导入完成后才取帧，忙时保留帧，消费完成后再确认并处理同槽拒帧。</para>
    ///     <para>Waits for import, retries busy frames and confirms consumption before handling rejection on the same slot.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void SharedTick_TracksConsumptionAcrossRetries(bool synchronous)
    {
        var tick = new RecoveringTickRecorder();
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0), BusySlot = 0 };
        var view = new VideoView { Engine = engine, FrameTick = tick };
        var import = new TaskCompletionSource();
        var update = new TaskCompletionSource();
        BeginImport(GetSharedHost(view), engine, InitialRequest, import.Task, update.Task);
        SharedTick(view, engine, 640, 360);
        Assert.That(tick.Requests, Is.Zero);
        import.SetResult();
        SharedTick(view, engine, 640, 360);
        Assert.That(tick.Events, Is.Empty);
        engine.BusySlot = null;
        if (synchronous) update.SetResult();
        SharedTick(view, engine, 640, 360);
        if (!synchronous)
        {
            SharedTick(view, engine, 640, 360);
            Assert.That(tick.Events, Has.Count.EqualTo(1));
            Assert.That(tick.Requests, Is.EqualTo(1));
            update.SetResult();
        }
        engine.FrameRejected = true;
        SharedTick(view, engine, 640, 360);
        var stamp = new VideoFrameStamp(7, 1);
        const VideoPresentationPath path = VideoPresentationPath.GpuShared;
        Assert.That(tick.Events, Is.EqualTo(new[]
        {
            ("submit", stamp, path), ("deliver", stamp, path), ("reject", new VideoFrameStamp(7, 2), VideoPresentationPath.None)
        }));
        Assert.That(view.PendingFrame, Is.Null);
        Assert.That(view.LastPresentationError, Is.Null);
        engine.FrameRejected = false;
        engine.NextToken = new SharedTextureFrameToken(43, 0);
        SharedTick(view, engine, 640, 360);
        Assert.That(tick.Events, Does.Contain(("submit", new VideoFrameStamp(7, 3), path)));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>旧消费完成不能确认新钩子在同一槽位提交的帧。</para>
    ///     <para>A late completion cannot confirm the replacement hook's frame on the same slot.</para>
    /// </summary>
    [Test]
    public void SharedTick_LateReturnDoesNotConfirmReplacement()
    {
        var old = new TickRecorder();
        var current = new TickRecorder();
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine, FrameTick = old };
        var import = new TaskCompletionSource();
        var update = new TaskCompletionSource();
        BeginImport(GetSharedHost(view), engine, InitialRequest, import.Task, update.Task);
        import.SetResult();
        SharedTick(view, engine, 640, 360);
        view.FrameTick = current;
        update.SetResult();
        engine.NextToken = new SharedTextureFrameToken(43, 0);
        SharedTick(view, engine, 640, 360);
        var stamp = new VideoFrameStamp(7, 1);
        const VideoPresentationPath path = VideoPresentationPath.GpuShared;
        Assert.That(old.Events, Is.EqualTo(new[] { ("submit", stamp, path), ("fail", stamp, VideoPresentationPath.None) }));
        Assert.That(current.Events, Is.EqualTo(new[] { ("submit", stamp, path), ("deliver", stamp, path) }));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>回读在复制完成后确认，等待时不取新帧。</para>
    ///     <para>Readback confirms only after copying and requests no frame while waiting.</para>
    /// </summary>
    [Test]
    public void ReadbackTick_WaitsForPresenter()
    {
        using var scope = AvaloniaLocator.EnterScope();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new ReadbackBitmapFactory());
        var tick = new TickRecorder();
        var engine = new SlowReadbackEngine();
        var view = new VideoView { Engine = engine, ForceCompatibility = true, FrameTick = tick };
        for (int i = 0; i < 5; i++) SharedTick(view, engine, 640, 360);
        Assert.That(tick.Events, Has.Count.EqualTo(1));
        Assert.That(tick.Requests, Is.EqualTo(1));
        tick.Due = false;
        SharedTick(view, engine, 640, 360);
        var stamp = new VideoFrameStamp(7, 1);
        const VideoPresentationPath path = VideoPresentationPath.CpuReadback;
        Assert.That(tick.Events, Is.EqualTo(new[] { ("submit", stamp, path), ("deliver", stamp, path) }));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>更换节拍时用独立位图排空旧帧，保留已经显示的位图。</para>
    ///     <para>Drains a stale frame into a separate bitmap and retains the displayed bitmap when the tick changes.</para>
    /// </summary>
    [Test]
    public void ReadbackTick_ReplacementDrainsIntoUnpublishedBitmap()
    {
        using var scope = AvaloniaLocator.EnterScope();
        var factory = new ReadbackBitmapFactory { StorePixels = true };
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(factory);
        var tick = new TickRecorder();
        var engine = new SlowReadbackEngine { WritePixelMarkers = true };
        var view = new VideoView { Engine = engine, ForceCompatibility = true, FrameTick = tick };
        for (int i = 0; i < 6; i++) SharedTick(view, engine, 640, 360);

        var displayed = factory.Bitmaps.Single();
        var presenter = view.Children.Single();
        long displayedBytes = view.PresentationDiagnostics.ReadbackBytes;
        Assert.That(displayedBytes, Is.Positive);
        Assert.That(view.PendingFrame, Is.EqualTo(new VideoFrameStamp(7, 2)));
        using (ILockedFramebuffer pixels = displayed.Lock())
            Assert.That(Marshal.ReadInt32(pixels.Address), Is.EqualTo(1));

        var replacement = new TickRecorder { Due = false };
        view.FrameTick = replacement;
        for (int i = 0; i < 5; i++) SharedTick(view, engine, 640, 360);

        Assert.That(engine.DeliveredBytes, Is.EqualTo(2 * displayedBytes));
        Assert.That(view.PresentationDiagnostics.ReadbackBytes, Is.EqualTo(displayedBytes));
        Assert.That(view.PresentationDiagnostics.FramesDelivered, Is.EqualTo(1));
        Assert.That(view.Children.Single(), Is.SameAs(presenter));
        Assert.That(factory.Bitmaps, Has.Count.EqualTo(2));
        Assert.That(displayed.DisposeCalls, Is.Zero);
        Assert.That(replacement.Events, Is.Empty);
        using (ILockedFramebuffer pixels = displayed.Lock())
            Assert.That(Marshal.ReadInt32(pixels.Address), Is.EqualTo(1));
        using (ILockedFramebuffer pixels = factory.Bitmaps[1].Lock())
            Assert.That(Marshal.ReadInt32(pixels.Address), Is.EqualTo(2));

        CompleteDrain(view.DetachEngineAsync());
        Assert.That(factory.Bitmaps.Select(bitmap => bitmap.DisposeCalls), Is.All.EqualTo(1));
    }

    /// <summary>
    ///     <para>通过公共接口提交有效的双平面 P010 输入。</para>
    ///     <para>Submits a valid two-plane P010 input via the public interface.</para>
    /// </summary>
    private static void SubmitDirectP010(IVideoRenderEngine engine)
    {
        var descriptor = new VideoFrameDescriptor(2, 2, Core.Models.PixelFormat.P010, ColorMatrix.Bt709,
                                                  ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited);
        engine.SubmitFrame(new VideoFrameData(descriptor, new VideoFramePlane(new byte[8], 4), new VideoFramePlane(new byte[4], 4)));
    }

    /// <summary>
    ///     <para>终止进程时保留共享目标及原排空任务，跳过尚未开始的清理。</para>
    ///     <para>Process exit retains the shared target and any original drain, skipping teardown that has not started.</para>
    /// </summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ProcessExit_PreservesSharedDrainAndSkipsNewTeardown(bool startDrain, bool failImageRelease)
    {
        Dispatcher.UIThread.VerifyAccess();
        var view = new VideoView { PresentationMode = VideoPresentationMode.SharedComposition };
        SharedCompositionHost host = GetSharedHost(view);
        var first = new ControlledImage();
        var second = new ControlledImage();
        var failure = new InvalidOperationException("Image release failed during exit.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            view.Engine = engine;
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            Task? original = startDrain ? view.DetachEngineAsync() : null;
            view.AbandonForProcessExit();
            Task drain = view.DetachEngineAsync();
            Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);

            if (startDrain)
            {
                Assert.That(drain, Is.SameAs(original));
                Assert.That(drain.IsCompleted, Is.False);
                if (failImageRelease) first.FailRelease(failure);
                else first.CompleteRelease();
                second.CompleteRelease();
                PumpUntilCompleted(drain);
            }
            else
            {
                Assert.That(first.DisposeCalls, Is.Zero);
                Assert.That(second.DisposeCalls, Is.Zero);
            }

            if (failImageRelease) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            else Assert.That(drain.IsCanceled, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>终止进程时原生子窗口销毁回调跳过直出分离。</para>
    ///     <para>The native child window destruction callback skips direct detach on process exit.</para>
    /// </summary>
    [Test]
    public void ProcessExit_NativeHandleDestroyedDoesNotDetachDirectSurface()
    {
        Dispatcher.UIThread.VerifyAccess();
        var engine = new FakeEngine(() => true);
        var view = new VideoView { PresentationMode = VideoPresentationMode.DirectSwapchain, Engine = engine };
        DirectSurfaceAttached(view) = true;

        view.AbandonForProcessExit();
        if (OperatingSystem.IsWindows()) ((DirectSwapchainHost)view.Children[0]).HandleDestroyed?.Invoke();
        Task drain = view.DetachEngineAsync();

        Assert.That(drain.IsCanceled, Is.True);
        Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
        Assert.That(engine.DirectDetachCalls, Is.Zero);
    }

    /// <summary>
    ///     <para>分离和释放共享同一个排空任务，并等待所有导入图像释放。</para>
    ///     <para>Detach and dispose share one drain task and wait for every imported image to be released.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DetachAndDispose_RetainTheSameDrainTask(bool disposeFirst)
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);
            Assert.That(host.IsAttached, Is.True);

            if (disposeFirst) host.Dispose();
            Task drain = disposeFirst ? host.DrainAsync() : host.Detach();

            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(host.IsAttached, Is.False);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));

            host.Dispose();
            host.Dispose();
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
            Assert.That(host.Detach(), Is.SameAs(drain));

            first.CompleteRelease();
            PumpUntilCompleted(second.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            second.CompleteRelease();
            CompleteDrain(drain);

            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
            Assert.That(first.DisposeCalls, Is.EqualTo(1));
            Assert.That(second.DisposeCalls, Is.EqualTo(1));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>旧图像仍在释放时拒绝缩放重建和更换引擎，排空后可以重试。</para>
    ///     <para>Resize and engine replacement are rejected during image release, and resize can be retried after the drain.</para>
    /// </summary>
    [Test]
    public void ReplaceWhileImageReleaseIsPending_BlocksResizeAndNewEngineUntilDrainCompletes()
    {
        SharedCompositionHost host = CreateHost();
        var oldImage = new ControlledImage();
        var otherOldImage = new ControlledImage();
        var newImage = new ControlledImage();
        var otherNewImage = new ControlledImage();
        var engine = new FakeEngine(() => oldImage.IsReleased && otherOldImage.IsReleased);
        var otherEngine = new FakeEngine(() => true);
        SharedTextureTargetRequest resized = InitialRequest with { PixelWidth = 1280, PixelHeight = 720 };
        try
        {
            otherOldImage.CompleteRelease();
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? oldImage : otherOldImage), Is.True, host.LastError);

            Assert.That(host.TryAttachTarget(engine, resized, UnexpectedImport), Is.False);
            Task drain = host.DrainAsync();
            PumpUntilCompleted(oldImage.DisposalStarted);

            Assert.That(host.Resize(resized.PixelWidth, resized.PixelHeight), Is.False);
            Assert.That(host.TryAttachTarget(engine, resized, UnexpectedImport), Is.False);
            Assert.That(host.TryAttachTarget(otherEngine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.IsAttached, Is.False);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.AttachRequests, Is.EqualTo(new[] { InitialRequest }));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));
            Assert.That(otherEngine.AttachRequests, Is.Empty);
            Assert.That(otherEngine.SlotQueries, Is.Zero);

            oldImage.CompleteRelease();
            CompleteDrain(drain);
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);

            Assert.That(host.TryAttachTarget(engine, resized, slot => slot.SlotIndex == 0 ? newImage : otherNewImage), Is.True, host.LastError);
            Assert.That(host.IsAttached, Is.True);
            Assert.That(engine.AttachRequests, Is.EqualTo(new[] { InitialRequest, resized }));
            Assert.That(engine.SlotQueries, Is.EqualTo(2));
        }
        finally
        {
            FinishHost(host, oldImage, otherOldImage, newImage, otherNewImage);
        }
    }

    /// <summary>
    ///     <para>第二个槽位导入失败时保留回滚任务，已导入图像释放后才分离引擎。</para>
    ///     <para>A second-slot import failure keeps the rollback task and detaches the engine after the imported image is released.</para>
    /// </summary>
    [Test]
    public void SecondImportFails_RollbackKeepsItsDrainTaskAndReleasesImageBeforeEngineDetach()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var engine = new FakeEngine(() => first.IsReleased);
        var importFailure = new InvalidOperationException("Second slot import failed.");
        List<int> requestedSlots = [];
        try
        {
            bool attached = host.TryAttachTarget(engine, InitialRequest, slot =>
            {
                requestedSlots.Add(slot.SlotIndex);
                return slot.SlotIndex == 0 ? first : throw importFailure;
            });

            Assert.That(attached, Is.False);
            Assert.That(requestedSlots, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(host.IsAttached, Is.False);
            Assert.That(host.LastError, Does.Contain(importFailure.Message));

            Task rollback = host.DrainAsync();
            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(rollback.IsCompleted, Is.False);
            Assert.That(host.Detach(), Is.SameAs(rollback));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.DrainAsync(), Is.SameAs(rollback));
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));

            first.CompleteRelease();
            CompleteDrain(rollback);

            Assert.That(host.Detach(), Is.SameAs(rollback));
            Assert.That(first.DisposeCalls, Is.EqualTo(1));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);
        }
        finally
        {
            FinishHost(host, first);
        }
    }

    /// <summary>
    ///     <para>引擎分离失败时，保留原始异常并持续拒绝附着。</para>
    ///     <para>An engine detach failure preserves the original exception and keeps attachments blocked.</para>
    /// </summary>
    [Test]
    public void EngineDetachThrows_DrainPreservesTheOriginalExceptionAndBlocksFutureAttach()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var detachFailure = new InvalidOperationException("Engine target detach failed.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased) { DetachFailure = detachFailure };
        var otherEngine = new FakeEngine(() => true);
        try
        {
            second.CompleteRelease();
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);
            Task drain = host.Detach();
            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            first.CompleteRelease();
            PumpUntilCompleted(drain);
            Assert.That(drain.IsFaulted, Is.True);
            Assert.That(drain.Exception?.InnerException, Is.SameAs(detachFailure));
            Assert.That(host.LastError, Does.Contain(detachFailure.Message));
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);

            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.TryAttachTarget(otherEngine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.IsAttached, Is.False);
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));
            Assert.That(otherEngine.AttachRequests, Is.Empty);
            Assert.That(otherEngine.SlotQueries, Is.Zero);
            Assert.That(engine.DetachCalls, Is.EqualTo(1));

            host.Dispose();
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>导入对象释放失败时仍等待其余释放，并保留引擎目标。</para>
    ///     <para>An image release failure still awaits the remaining releases and retains the engine target.</para>
    /// </summary>
    [Test]
    public void ImageReleaseFails_DrainsOtherImagesAndRetainsEngineTarget()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var failure = new InvalidOperationException("The first image could not be released.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            first.FailRelease(failure);
            Task drain = host.Detach();
            PumpUntilCompleted(second.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            second.CompleteRelease();
            PumpUntilCompleted(drain);
            Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            Assert.That(second.IsReleased, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>默认模式不创建原生宿主，强制回读和模拟丢失也不会隐式直出。</para>
    ///     <para>No native host is created by default, on forced readback, or on simulated context loss.</para>
    /// </summary>
    [Test]
    public void DefaultMode_DoesNotCreateNativeHost()
    {
        var view = new VideoView { Engine = new FakeEngine(() => true) };
        Assert.That(view.PresentationMode, Is.EqualTo(VideoPresentationMode.SharedComposition));
        Assert.That(view.Children, Is.Empty);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.None));
        Assert.That(view.DirectSurfaceHwnd, Is.EqualTo(nint.Zero));

        view.ForceCompatibility = true;
        view.SimulateContextLoss();
        Assert.That(view.LastPresentationError, Does.Contain("上下文"));
        Assert.That(view.Children, Is.Empty);
        view.PresentationMode = VideoPresentationMode.DirectSwapchain;
        if (OperatingSystem.IsWindows()) Assert.That(view.Children.Single(), Is.TypeOf<DirectSwapchainHost>());
        else Assert.That(view.Children, Is.Empty);
        view.PresentationMode = VideoPresentationMode.SharedComposition;
        Assert.That(view.Children, Is.Empty);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>视觉未建立时等候，不能据此判定宿主不支持共享。</para>
    ///     <para>An absent visual means wait, not that the host lacks sharing.</para>
    /// </summary>
    [Test]
    public void NoVisual_WaitsWithoutAttachingOrFallingBack()
    {
        using SharedCompositionHost host = CreateHost();
        var engine = new FakeEngine(() => true);
        Assert.That(host.TryAttach(engine, 320, 180), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.NotReady));
        Assert.That(host.CanFallBack, Is.False);
        Assert.That(engine.AttachRequests, Is.Empty);
    }

    /// <summary>
    ///     <para>导入、同步、设备标识和导出四项能力缺一不可。</para>
    ///     <para>Import, synchronization, identity, and export must all be available.</para>
    /// </summary>
    [Test]
    public void Negotiation_RequiresHandleMutexAndMatchingAdapter()
    {
        using SharedCompositionHost host = CreateHost();
        var engine = new FakeEngine(() => true) { Adapter = GpuAdapterIdentity.FromLuid(9) };
        const CompositionGpuImportedImageSynchronizationCapabilities mutex = CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex;
        byte[] luid = BitConverter.GetBytes(7UL);
        Assert.That(host.TryNegotiate(engine, false, mutex, luid, out _), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.HandleTypeUnsupported));
        Assert.That(host.TryNegotiate(engine, true, default, luid, out _), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.SyncUnsupported));
        Assert.That(host.TryNegotiate(engine, true, mutex, new byte[8], out _), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.AdapterMismatch));
        var unavailable = new FakeEngine(() => true) { CanExport = false };
        Assert.That(host.TryNegotiate(unavailable, true, mutex, luid, out _), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.ExportUnsupported));

        Assert.That(host.TryNegotiate(engine, true, mutex, luid, out var adapter), Is.True);
        Assert.That(adapter.Luid, Is.EqualTo(7UL));
        Assert.That(host.TryAttachTarget(engine, InitialRequest with { PreferredAdapter = adapter }, UnexpectedImport), Is.False);
        Assert.That(host.LastError, Does.Contain("Adapter mismatch"));
        Assert.That(host.CanFallBack, Is.True);
        Assert.That(host.RejectedTargetSize, Is.EqualTo(new PixelSize(640, 360)));
        Assert.That(engine.AttachRequests, Is.Empty);
        Assert.That(engine.DetachCalls, Is.Zero);
    }

    /// <summary>
    ///     <para>扩展枚举的驱动错误必须传递到控件，只有能力缺失允许回读。</para>
    ///     <para>Driver errors during extension enumeration reach the host. Only missing capabilities permit readback.</para>
    /// </summary>
    [TestCase(VkResult.Success, true)]
    [TestCase(VkResult.ErrorExtensionNotPresent, true)]
    [TestCase(VkResult.ErrorOutOfHostMemory, false)]
    [TestCase(VkResult.ErrorOutOfDeviceMemory, false)]
    [TestCase(VkResult.ErrorDeviceLost, false)]
    [TestCase(VkResult.ErrorUnknown, false)]
    public void Negotiation_DistinguishesMissingExtensionFromFailedEnumeration(VkResult result, bool fallback)
    {
        int probes = 0;
        using var engine = new VulkanRenderEngine(() =>
        {
            probes++;
            VulkanApi.CheckResult(result, "枚举设备扩展失败。");
            return false;
        });
        using SharedCompositionHost host = CreateHost();
        const CompositionGpuImportedImageSynchronizationCapabilities mutex = CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex;

        Assert.That(engine.IsSharedTextureSupported(SharedTextureHandleKind.D3D11NtHandle, SharedTextureSyncKind.Win32KeyedMutex), Is.False);
        Assert.That(host.TryNegotiate(engine, true, mutex, BitConverter.GetBytes(7UL), out _), Is.False);
        Assert.That(probes, Is.EqualTo(2));
        Assert.That(host.CanFallBack, Is.EqualTo(fallback));
        var failure = fallback ? SharedCompositionFailureKind.ExportUnsupported : SharedCompositionFailureKind.ExportProbeFailed;
        Assert.That(host.Failure, Is.EqualTo(failure));
        if (!fallback) Assert.That(host.LastError, Does.Contain(result.ToString()).And.Contain("枚举设备扩展失败"));
    }

    /// <summary>
    ///     <para>消费者占满槽位或同奇偶上传资源持续忙时仅跳帧，恢复后在原世代继续提交。</para>
    ///     <para>Resumes on the same generation after consumer backpressure or a busy upload slot of matching parity.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SharedBackpressure_ResumesWithoutReattachment(bool gpuBusy)
    {
        var engine = new FencedEngine();
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        var update = new TaskCompletionSource();
        try
        {
            var request = InitialRequest with { BufferCount = gpuBusy ? 3 : 2 };
            BeginImport(host, engine, request, import.Task, update.Task);
            import.SetResult();
            engine.NextToken = new SharedTextureFrameToken(42, 0);
            SharedTick(view, engine, 640, 360);
            long generation = view.PresentationDiagnostics.Generation;
            engine.NextToken = new SharedTextureFrameToken(42, 1);
            SharedTick(view, engine, 640, 360);
            Assert.That(host.SlotCount, Is.EqualTo(request.BufferCount));
            engine.NextToken = gpuBusy ? new SharedTextureFrameToken(42, 2) : SharedTextureFrameToken.Invalid;
            if (gpuBusy) engine.BusySlot = 0;
            for (int i = 0; i < 32; i++) SharedTick(view, engine, 640, 360);

            Assert.That(host.HoldFrames, Is.False);
            Assert.That(host.FramesSkipped, Is.EqualTo(32));
            Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.None));
            Assert.That(engine.Returns, Is.Empty);
            if (gpuBusy)
            {
                engine.BusySlot = null;
                SharedTick(view, engine, 640, 360);
            }

            update.SetResult();
            Assert.That(host.FramesDelivered, Is.EqualTo(request.BufferCount));
            if (!gpuBusy)
            {
                engine.NextToken = new SharedTextureFrameToken(42, 0);
                SharedTick(view, engine, 640, 360);
            }

            Assert.That(host.FramesDelivered, Is.EqualTo(3));
            Assert.That(engine.Returns, Has.Count.EqualTo(3));
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(view.PresentationDiagnostics.Generation, Is.EqualTo(generation));
            Assert.That(view.LastPresentationError, Is.Null);
            Assert.That(engine.DetachCalls, Is.Zero);
        }
        finally
        {
            update.TrySetResult();
            CompleteDrain(view.DetachEngineAsync());
        }
    }

    /// <summary>
    ///     <para>只提供公开接口的引擎可在消费者归还后继续忙，恢复时沿用原目标。</para>
    ///     <para>A public-only engine may stay busy after consumer return and resume on the same target.</para>
    /// </summary>
    [Test]
    public void PublicEngine_BackpressureAfterReturnResumesOnSameTarget()
    {
        var first = new SharedTextureFrameToken(42, 0);
        var next = new SharedTextureFrameToken(42, 1);
        var engine = new PublicSharedEngine(() => true) { NextToken = first };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        try
        {
            SharedTick(view, engine, 640, 360);
            long generation = view.PresentationDiagnostics.Generation;
            Assert.That(engine.Returns, Is.EqualTo(new[] { (first, true) }));

            engine.NextToken = SharedTextureFrameToken.Invalid;
            for (int tick = 1; tick <= 32; tick++)
            {
                SharedTick(view, engine, 640, 360);
                Assert.That(host.IsAttached, Is.True, $"tick {tick}: {view.LastPresentationError}");
            }

            Assert.That(host.FramesSkipped, Is.EqualTo(32));
            Assert.That(host.FramesDelivered, Is.EqualTo(1));
            Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.None));
            engine.NextToken = next;
            SharedTick(view, engine, 640, 360);
            Assert.That(host.FramesDelivered, Is.EqualTo(2));
            Assert.That(engine.Returns, Is.EqualTo(new[] { (first, true), (next, true) }));
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(view.PresentationDiagnostics.Generation, Is.EqualTo(generation));
            Assert.That(view.LastPresentationError, Is.Null);
        }
        finally
        {
            CompleteDrain(view.DetachEngineAsync());
        }
    }

    /// <summary>
    ///     <para>公开接口引擎跳帧后抛出的提交异常仍触发控件排空。</para>
    ///     <para>A submission exception after a skipped public-engine frame still triggers a drain.</para>
    /// </summary>
    [Test]
    public void PublicEngine_SubmissionFailureAfterSkipDrainsTarget()
    {
        var engine = new PublicSharedEngine(() => true) { NextToken = SharedTextureFrameToken.Invalid };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        try
        {
            SharedTick(view, engine, 640, 360);
            Assert.That(host.FramesSkipped, Is.EqualTo(1));
            engine.NextToken = null;
            SharedTick(view, engine, 640, 360);
            Assert.That(view.LastPresentationError, Does.Contain(nameof(NotSupportedException)));
            Assert.That(host.IsAttached, Is.False);
            CompleteDrain(host.DrainAsync());
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.Returns, Is.Empty);
        }
        finally
        {
            CompleteDrain(view.DetachEngineAsync());
        }
    }

    /// <summary>
    ///     <para>没有消费者在途时，拒绝同一源帧不触发停帧，下一帧仍由原附着交付。</para>
    ///     <para>With no pending consumers, a rejected source does not stall the target or displace its next delivery.</para>
    /// </summary>
    [Test]
    public void RejectedFrame_WaitsForNewSubmissionWithoutStalling()
    {
        var engine = new FencedEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        try
        {
            SharedTick(view, engine, 640, 360);
            long generation = view.PresentationDiagnostics.Generation;
            engine.FrameRejected = true;
            for (int i = 0; i < 32; i++) SharedTick(view, engine, 640, 360);

            Assert.That(host.FramesSkipped, Is.EqualTo(32));
            Assert.That(host.FramesDelivered, Is.EqualTo(1));
            Assert.That(host.IsAttached, Is.True);
            Assert.That(view.LastPresentationError, Is.Null);
            engine.FrameRejected = false;
            SharedTick(view, engine, 640, 360);
            Assert.That(host.FramesDelivered, Is.EqualTo(2));
            Assert.That(engine.Returns, Has.Count.EqualTo(2));
            Assert.That(view.PresentationDiagnostics.Generation, Is.EqualTo(generation));
            Assert.That(engine.DetachCalls, Is.Zero);
        }
        finally
        {
            CompleteDrain(view.DetachEngineAsync());
        }
    }

    /// <summary>
    ///     <para>支持提交诊断的引擎无跳帧原因且无消费者占用时，连续无效令牌仍触发停帧保护。</para>
    ///     <para>With submission diagnostics, consecutive invalid tokens still trigger stall protection without a skip reason or pending consumer.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EmptySlots_DetectStallEvenWhenReturnGateIsEnabled(bool hold)
    {
        using SharedCompositionHost host = CreateHost();
        var engine = new FencedEngine { NextToken = SharedTextureFrameToken.Invalid };
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        import.SetResult();
        Assert.That(host.TryAttach(engine, 640, 360), Is.True);
        host.HoldFrames = hold;
        for (int i = 0; i < 17; i++) Assert.That(host.RenderFrame(), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.None));
        Assert.That(host.RenderFrame(), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.EngineStalled));
        Assert.That(host.FramesSkipped, Is.EqualTo(18));
        Assert.That(engine.Returns, Is.Empty);
        CompleteDrain(host.Detach());
    }

    /// <summary>
    ///     <para>连续缩放保留未完成的导入，在拖动中出帧并在停止后收敛到最新尺寸。</para>
    ///     <para>Continuous resize preserves pending imports, delivers while dragging and converges to the final size.</para>
    /// </summary>
    [Test]
    public void ResizeDuringImport_PublishesOnceThenConverges()
    {
        var engine = new FakeEngine(() => true) { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest, import.Task, Task.CompletedTask);
        for (int i = 1; i <= 30; i++) SharedTick(view, engine, 640 + i, 360 + i);
        Assert.That(host.IsAttached, Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.NotReady));
        Assert.That(engine.DetachCalls, Is.Zero);
        Assert.That(host.FramesDelivered, Is.Zero);

        import.SetResult();
        for (int i = 31; i <= 60; i++) SharedTick(view, engine, 640 + i, 360 + i);
        var published = view.PresentationDiagnostics;
        Assert.That(published.Path, Is.EqualTo(VideoPresentationPath.GpuShared));
        Assert.That((published.PixelWidth, published.PixelHeight), Is.EqualTo((640, 360)));
        Assert.That(published.FramesDelivered, Is.EqualTo(30));
        Assert.That(engine.SlotQueries, Is.EqualTo(1));
        Assert.That(engine.DetachCalls, Is.Zero);

        SharedTick(view, engine, 700, 420);
        CompleteDrain(host.DrainAsync());
        Assert.That(engine.DetachCalls, Is.EqualTo(1));
        var latest = InitialRequest with { PixelWidth = 700, PixelHeight = 420 };
        var resized = new TaskCompletionSource();
        BeginImport(host, engine, latest, resized.Task, Task.CompletedTask);
        resized.SetResult();
        SharedTick(view, engine, 700, 420);
        var final = view.PresentationDiagnostics;
        Assert.That((final.PixelWidth, final.PixelHeight), Is.EqualTo((700, 420)));
        Assert.That(final.Generation, Is.EqualTo(published.Generation + 1));
        Assert.That(final.FramesDelivered, Is.EqualTo(31));
        Assert.That(engine.AttachRequests, Is.EqualTo(new[] { InitialRequest, latest }));
        Assert.That(engine.SlotQueries, Is.EqualTo(2));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>仅超出共享上限时降级，缩回原尺寸后排空回读并再次交付共享帧。</para>
    ///     <para>Falls back only above the sharing limit, drains readback and delivers shared frames again after shrinking.</para>
    /// </summary>
    [Test]
    public void ResizeAfterSizeRejection_ReturnsFromReadbackToSharing()
    {
        using var scope = AvaloniaLocator.EnterScope();
        var factory = new ReadbackBitmapFactory();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(factory);
        var engine = new SizeLimitedEngine { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var interop = new ControlledInterop();
        CachedInterop(host) = interop;
        var small = InitialRequest with { PixelWidth = 3840 };
        var large = InitialRequest with { PixelWidth = 5120 };
        var first = new TaskCompletionSource();
        BeginImport(host, engine, small, first.Task, Task.CompletedTask);
        first.SetResult();
        SharedTick(view, engine, 3840, 360);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.GpuShared));
        SharedTick(view, engine, 5120, 360);
        SharedTick(view, engine, 5120, 360);
        CompleteDrain(host.DrainAsync());

        // 无窗口环境从目标附着注入拒绝，复用实际回退缓存、回读和重挂流程。
        Assert.That(host.TryAttachTarget(engine, large, UnexpectedImport), Is.False);
        Assert.That(host.CanFallBack, Is.True);
        Assert.That(host.RejectedTargetSize, Is.EqualTo(new PixelSize(5120, 360)));
        FallbackReason(view) = host.LastError;
        for (int tick = 0; tick < 12; tick++) SharedTick(view, engine, 5120, 360);
        var readback = view.PresentationDiagnostics;
        Assert.That(readback.Path, Is.EqualTo(VideoPresentationPath.CpuReadback));
        Assert.That(readback.ReadbackBytes, Is.Positive);
        Assert.That(readback.FallbackReason, Does.Contain("4096"));
        Assert.That(factory.Bitmaps, Has.Count.EqualTo(1));

        for (int tick = 0; tick < 8 && engine.ReadbackDetachCalls == 0; tick++) SharedTick(view, engine, 3840, 360);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        CompleteDrain(ReadbackDrain(view)!);
        long bytes = view.PresentationDiagnostics.ReadbackBytes;
        SharedTick(view, engine, 3840, 360);
        Assert.That(view.PresentationDiagnostics.FallbackReason, Is.Null);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.NotReady));
        Assert.That(CachedInterop(host), Is.SameAs(interop));
        Assert.That(factory.Bitmaps.Single().DisposeCalls, Is.Zero);

        var next = new TaskCompletionSource();
        BeginImport(host, engine, small, next.Task, Task.CompletedTask);
        next.SetResult();
        SharedTick(view, engine, 3840, 360);
        var restored = view.PresentationDiagnostics;
        Assert.That(restored.Path, Is.EqualTo(VideoPresentationPath.GpuShared));
        Assert.That(restored.Generation, Is.EqualTo(readback.Generation + 1));
        Assert.That(restored.ReadbackBytes, Is.EqualTo(bytes));
        Assert.That(host.FramesDelivered, Is.EqualTo(3));
        Assert.That(host.RejectedTargetSize, Is.Null);
        Assert.That(engine.AttachRequests, Is.EqualTo(new[] { small, small }));
        Assert.That(factory.Bitmaps.Single().DisposeCalls, Is.EqualTo(1));
        Assert.That(view.Children, Is.Empty);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>宿主缺少互操作时，尺寸变化仅重建回读目标，保留能力探测结果。</para>
    ///     <para>When host interop is unavailable, resizing only rebuilds readback and preserves the capability decision.</para>
    /// </summary>
    [Test]
    public void ResizeWithoutInterop_ReusesSoftwareFallback()
    {
        using var scope = AvaloniaLocator.EnterScope();
        var factory = new ReadbackBitmapFactory();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(factory);
        var engine = new SizeLimitedEngine();
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        ApplyMissingInterop(host, InteropVersion(host), null, null, null);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.InteropUnavailable));
        Assert.That(host.RejectedTargetSize, Is.Null);
        FallbackReason(view) = host.LastError;

        for (int tick = 0; tick < 12; tick++) SharedTick(view, engine, 5120, 360);
        for (int tick = 0; tick < 32; tick++) SharedTick(view, engine, 3840, 360);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.CpuReadback));
        Assert.That(engine.LastDeliveredSize, Is.EqualTo(new PixelSize(3840, 360)));
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.InteropUnavailable));
        Assert.That(view.PresentationDiagnostics.FallbackReason, Is.SameAs(host.LastError));
        Assert.That(engine.AttachRequests, Is.Empty);
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>回读等待四拍、布局每两拍变化。旧帧保留到替换帧可用，停止拖动后按最新尺寸出图。</para>
    ///     <para>Readback waits four ticks while layout changes every two. The old frame survives until replacement and the latest size wins.</para>
    /// </summary>
    [Test]
    public void SlowReadback_DeliversDuringResizeAndReplacesOnlyOnSuccess()
    {
        using var scope = AvaloniaLocator.EnterScope();
        var factory = new ReadbackBitmapFactory();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(factory);
        var engine = new SlowReadbackEngine();
        var view = new VideoView { Engine = engine, ForceCompatibility = true };
        ReadbackBitmapFactory.TrackedBitmap? displayed = null;
        long delivered = 0;
        for (int tick = 0; tick < 60; tick++)
        {
            SharedTick(view, engine, 640 + tick / 2, 360);
            Assert.That(view.LastPresentationError, Is.Null);
            long frames = view.PresentationDiagnostics.FramesDelivered;
            if (frames != delivered)
            {
                Assert.That(frames, Is.EqualTo(delivered + 1));
                if (displayed is not null && displayed != factory.Bitmaps[^1])
                    Assert.That(displayed.DisposeCalls, Is.EqualTo(1));
                displayed = factory.Bitmaps[^1];
                delivered = frames;
            }
            if (tick < 5) continue;

            Assert.That(view.Children, Has.Count.EqualTo(1));
            Assert.That(displayed, Is.Not.Null);
            Assert.That(displayed!.DisposeCalls, Is.Zero);
        }

        Assert.That(delivered, Is.GreaterThanOrEqualTo(9));
        Assert.That(engine.ReadbackDetachCalls, Is.GreaterThan(1));
        Assert.That(factory.Bitmaps.Count, Is.LessThanOrEqualTo(delivered + 1));
        for (int i = 0; i < 15; i++) SharedTick(view, engine, 720, 400);
        var final = view.PresentationDiagnostics;
        Assert.That((final.PixelWidth, final.PixelHeight), Is.EqualTo((720, 400)));
        Assert.That(final.FramesDelivered, Is.GreaterThan(delivered));
        Assert.That(engine.LastDeliveredSize, Is.EqualTo(new PixelSize(720, 400)));
        Assert.That(final.ReadbackBytes, Is.EqualTo(engine.DeliveredBytes));
        CompleteDrain(view.DetachEngineAsync());
        Assert.That(view.Children, Is.Empty);
        Assert.That(factory.Bitmaps.Select(bitmap => bitmap.DisposeCalls), Is.All.EqualTo(1));
    }

    /// <summary>
    ///     <para>尺寸重建中途解绑或重挂失败时，保留的旧位图和未交付的位图都须释放。</para>
    ///     <para>Unbinding during resize or failing to reattach releases both retained and unpublished bitmaps.</para>
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void SlowReadback_InterruptedResizeReleasesAllBitmaps(bool duringDrain, bool failAttach)
    {
        using var scope = AvaloniaLocator.EnterScope();
        var factory = new ReadbackBitmapFactory();
        AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(factory);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new SlowReadbackEngine { ReadbackDetach = gate.Task };
        var view = new VideoView { Engine = engine, ForceCompatibility = true };
        SharedTick(view, engine, 640, 360);
        for (int i = 0; i < 5; i++) SharedTick(view, engine, 720, 400);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        Assert.That(view.Children, Has.Count.EqualTo(1));
        Assert.That(factory.Bitmaps.Single().DisposeCalls, Is.Zero);

        if (!duringDrain)
        {
            gate.SetResult();
            CompleteDrain(ReadbackDrain(view)!);
            engine.FailAttach = failAttach;
            SharedTick(view, engine, 740, 410);
            Assert.That(factory.Bitmaps, Has.Count.EqualTo(failAttach ? 1 : 2));
            if (failAttach)
            {
                Assert.That(view.Children, Is.Empty);
                Assert.That(view.LastPresentationError, Does.Contain("Attach failed"));
            }
            else Assert.That(factory.Bitmaps[0].DisposeCalls, Is.Zero);
        }

        Task drain = view.DetachEngineAsync();
        Assert.That(view.Children, Is.Empty);
        Assert.That(factory.Bitmaps.Select(bitmap => bitmap.DisposeCalls), Is.All.EqualTo(1));
        Assert.That(drain.IsCompleted, Is.EqualTo(!duringDrain));
        gate.TrySetResult();
        CompleteDrain(drain);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(duringDrain || failAttach ? 1 : 2));
    }

    /// <summary>
    ///     <para>用可控的导入和消费任务驱动共享目标，保留真实槽位归还流程。</para>
    ///     <para>Drives a shared target with controlled imports and updates while retaining the real slot return path.</para>
    /// </summary>
    private static void BeginImport(
        SharedCompositionHost host, ISharedTextureRenderEngine engine, SharedTextureTargetRequest request, Task import, Task update)
    {
        bool ready = host.TryAttachTarget(engine, request, _ =>
        {
            var image = new ControlledImage { ImportCompleted = import };
            image.CompleteRelease();
            return image;
        }, updateImage: (_, _, _) => update);
        Assert.That(ready, Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.NotReady));
    }

    /// <summary>
    ///     <para>异步导入取消时逆序释放，全部导入成功才发布，轮询不重复导入。</para>
    ///     <para>Cancellation unwinds imports in reverse. Publication requires all imports and polling never imports twice.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void PendingImport_DelaysPublicationAndReleasesInReverseOrder(bool cancel)
    {
        using SharedCompositionHost host = CreateHost();
        var pending = new TaskCompletionSource();
        List<int> order = [];
        var first = new ControlledImage { OnRelease = () => order.Add(0) };
        var second = new ControlledImage { ImportCompleted = pending.Task, OnRelease = () => order.Add(1) };
        first.CompleteRelease();
        second.CompleteRelease();
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.False);
        Assert.That(host.IsAttached, Is.False);
        Assert.That(host.SlotCount, Is.Zero);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.NotReady));
        if (cancel) pending.SetCanceled();
        else pending.SetResult();
        Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.EqualTo(!cancel));
        Assert.That(host.IsAttached, Is.EqualTo(!cancel));
        Assert.That(host.CanFallBack, Is.False);
        Assert.That(host.Failure, Is.EqualTo(cancel ? SharedCompositionFailureKind.ImportCanceled : SharedCompositionFailureKind.None));
        if (cancel) Assert.That(engine.DetachCalls, Is.EqualTo(1));
        CompleteDrain(host.Detach());
        Assert.That(order, Is.EqualTo(new[] { 1, 0 }));
        Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
        Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
        Assert.That(engine.SlotQueries, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>导入取消或资源故障需逆序排空并重新协商，恢复后只归还新令牌。</para>
    ///     <para>Canceled imports and resource faults drain in reverse order and renegotiate, returning only the new token.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void TransientImportFailure_RetriesSharingAfterDrain(bool cancel)
    {
        List<int> order = [];
        var pending = new TaskCompletionSource();
        var first = new ControlledImage { OnRelease = () => order.Add(0) };
        var second = new ControlledImage { ImportCompleted = pending.Task, OnRelease = () => order.Add(1) };
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        try
        {
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.False);
            if (cancel) pending.SetCanceled();
            else pending.SetException(new OutOfMemoryException("Import allocation failed"));
            SharedTick(view, engine, 640, 360);

            var failure = view.PresentationDiagnostics;
            Assert.That(failure.Error, Does.Contain(cancel ? nameof(TaskCanceledException) : "Import allocation failed"));
            Assert.That(failure.FallbackReason, Is.Null);
            Assert.That(failure.Path, Is.EqualTo(VideoPresentationPath.None));
            Assert.That(failure.Generation, Is.Zero);
            Assert.That(order, Is.EqualTo(new[] { 1, 0 }));
            Assert.That(engine.Returns, Is.Empty);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);

            second.CompleteRelease();
            first.CompleteRelease();
            CompleteDrain(host.DrainAsync());
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(view.LastPresentationError, Is.EqualTo(failure.Error));
            for (int i = 0; i < 60; i++) SharedTick(view, engine, 640, 360);

            var retry = new TaskCompletionSource();
            BeginImport(host, engine, InitialRequest, retry.Task, Task.CompletedTask);
            retry.SetResult();
            var token = new SharedTextureFrameToken(43, 0);
            engine.NextToken = token;
            SharedTick(view, engine, 640, 360);
            Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.GpuShared));
            Assert.That(view.PresentationDiagnostics.Generation, Is.EqualTo(1));
            Assert.That(view.LastPresentationError, Is.Null);
            Assert.That(engine.Returns, Is.EqualTo(new[] { (token, true) }));
        }
        finally
        {
            second.CompleteRelease();
            first.CompleteRelease();
            CompleteDrain(view.DetachEngineAsync());
        }

        Assert.That(first.DisposeCalls, Is.EqualTo(1));
        Assert.That(second.DisposeCalls, Is.EqualTo(1));
        Assert.That(engine.Returns, Has.Count.EqualTo(1));
        Assert.That(engine.AttachRequests, Has.Count.EqualTo(2));
        Assert.That(engine.DetachCalls, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>同步和异步导入都只对明确的能力缺失启用回退。</para>
    ///     <para>Only explicit capability failures allow fallback for synchronous and asynchronous imports.</para>
    /// </summary>
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public void ImportFailure_FallsBackOnlyWhenUnsupported(bool asynchronous, bool unsupported, bool lost)
    {
        using SharedCompositionHost host = CreateHost();
        var engine = new FakeEngine(() => true);
        Exception error = unsupported ? new NotSupportedException("Unsupported format") : new OutOfMemoryException("Allocation failed");
        var image = new ControlledImage { ImportCompleted = asynchronous ? Task.FromException(error) : Task.CompletedTask, IsLost = lost };
        image.CompleteRelease();
        bool attached = host.TryAttachTarget(engine, InitialRequest, slot =>
        {
            if (slot.SlotIndex == 1) return asynchronous ? image : throw error;
            var first = new ControlledImage();
            first.CompleteRelease();
            return first;
        });

        Assert.That(attached, Is.False);
        CompleteDrain(host.Detach());
        Assert.That(host.CanFallBack, Is.EqualTo(unsupported && !lost));
        var expected = unsupported ? SharedCompositionFailureKind.ImportUnsupported : SharedCompositionFailureKind.ImportFailed;
        Assert.That(host.Failure, Is.EqualTo(lost ? SharedCompositionFailureKind.ContextLost : expected));
        Assert.That(host.LastError, Does.Contain(error.Message));
        Assert.That(engine.DetachCalls, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>通道顺序与协商不符时停止导入，已导入的槽位仍须释放。</para>
    ///     <para>A channel order mismatch aborts import and releases the previously imported slot.</para>
    /// </summary>
    [Test]
    public void FormatMismatch_RollsBackBeforeImportingBadSlot()
    {
        using SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        first.CompleteRelease();
        var engine = new FakeEngine(() => first.IsReleased) { InvalidFormat = true };
        int imported = 0;
        Assert.That(host.TryAttachTarget(engine, InitialRequest, _ =>
        {
            imported++;
            return first;
        }), Is.False);
        CompleteDrain(host.Detach());
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.ImportFailed));
        Assert.That(imported, Is.EqualTo(1));
        Assert.That(first.DisposeCalls, Is.EqualTo(1));
        Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
    }

    /// <summary>
    ///     <para>旧令牌只能归还给原引擎。取消的消费以失败归还，排空会解除测试挂起。</para>
    ///     <para>Old tokens return only to the original engine. Canceled updates return as failures and drain releases the test gate.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void LateCompletion_ReturnsOnceToOriginalEngine(bool cancel)
    {
        var original = new FakeEngine(() => true);
        var replacement = new FakeEngine(() => true);
        var view = new VideoView { Engine = original };
        var host = GetSharedHost(view);
        var first = new ControlledImage();
        var second = new ControlledImage();
        first.CompleteRelease();
        second.CompleteRelease();
        Assert.That(host.TryAttachTarget(original, InitialRequest, s => s.SlotIndex == 0 ? first : second), Is.True);
        var token = new SharedTextureFrameToken(42, 0);
        var pending = new TaskCompletionSource();
        view.HoldSharedFrames = true;
        host.TrackConsumption(token, cancel ? pending.Task : Task.CompletedTask);
        if (!cancel) Assert.That(view.SharedFramesHeld, Is.EqualTo(1));

        view.Engine = replacement;
        Task drain = host.DrainAsync();
        if (cancel)
        {
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(host.TryAttachTarget(replacement, InitialRequest, UnexpectedImport), Is.False);
            pending.SetCanceled();
        }

        CompleteDrain(drain);
        Assert.That(view.SharedFramesHeld, Is.Zero);
        Assert.That(original.Returns, Is.EqualTo(new[] { (token, !cancel) }));
        Assert.That(original.DetachCalls, Is.EqualTo(1));
        Assert.That(replacement.Returns, Is.Empty);
        Assert.That(host.FramesDelivered, Is.EqualTo(cancel ? 0 : 1));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>自动回读期间互操作对象丢失，排空后在同一控件上重新协商共享。</para>
    ///     <para>When interop is lost during automatic readback, the same control renegotiates sharing after draining.</para>
    /// </summary>
    [Test]
    public void LostInterop_InvalidatesAutomaticFallbackAndAllowsSharing()
    {
        var engine = new FakeEngine(() => true) { NextToken = new SharedTextureFrameToken(42, 0) };
        var view = new VideoView { Engine = engine };
        var host = GetSharedHost(view);
        var old = new ControlledInterop();
        CachedInterop(host) = old;
        const CompositionGpuImportedImageSynchronizationCapabilities mutex = CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex;
        Assert.That(host.TryNegotiate(engine, true, mutex, old.DeviceLuid, out _), Is.False);
        Assert.That(host.Failure, Is.EqualTo(SharedCompositionFailureKind.AdapterMismatch));
        Assert.That(host.IsFallbackCurrent, Is.True);

        // 无窗口环境只注入回读归属，实际位图交付由沙盒验证。
        FallbackReason(view) = host.LastError;
        ReadbackOwner(view) = engine;
        old.IsLost = true;
        Assert.That(host.IsFallbackCurrent, Is.False);
        SharedTick(view, engine, 640, 360);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        Assert.That(ReadbackOwner(view), Is.Null);
        Assert.That(view.LastPresentationError, Does.Contain("上下文"));
        Assert.That(view.PresentationDiagnostics.FallbackReason, Is.Null);
        Assert.That(CachedInterop(host), Is.Null);

        var current = new ControlledInterop { DeviceLuid = BitConverter.GetBytes(7UL) };
        CachedInterop(host) = current;
        Assert.That(host.TryNegotiate(engine, true, mutex, current.DeviceLuid, out var adapter), Is.True);
        var import = new TaskCompletionSource();
        BeginImport(host, engine, InitialRequest with { PreferredAdapter = adapter }, import.Task, Task.CompletedTask);
        import.SetResult();
        for (int i = 0; i <= 60; i++) SharedTick(view, engine, 640, 360);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.GpuShared));
        Assert.That(host.FramesDelivered, Is.EqualTo(1));
        Assert.That(view.LastPresentationError, Is.Null);
        Assert.That(engine.ReadbackDetachCalls, Is.EqualTo(1));
        CompleteDrain(view.DetachEngineAsync());
    }

    /// <summary>
    ///     <para>排空回读时只向旧引擎发起一次分离，取消或失败时阻止目标重用。</para>
    ///     <para>Draining readback detaches the old engine once. Cancellation and failure block reuse.</para>
    /// </summary>
    [TestCase(TaskStatus.RanToCompletion)]
    [TestCase(TaskStatus.Canceled)]
    [TestCase(TaskStatus.Faulted)]
    public void ReadbackDrain_PreservesIdentityAndOwnership(TaskStatus outcome)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new FakeEngine(() => true) { ReadbackDetach = gate.Task };
        var replacement = new FakeEngine(() => true);
        var view = new VideoView { Engine = original };
        ReadbackOwner(view) = original;

        Task drain = view.DetachEngineAsync();
        Assert.That(drain.IsCompleted, Is.False);
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        view.Engine = replacement;
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        Assert.That(ReadbackOwner(view), Is.SameAs(original));
        Assert.That(original.ReadbackDetachCalls, Is.EqualTo(1));
        Assert.That(original.DetachCalls, Is.Zero);
        Assert.That(replacement.ReadbackDetachCalls, Is.Zero);

        if (outcome == TaskStatus.Faulted) gate.SetException(new InvalidOperationException("GPU completion unknown"));
        else if (outcome == TaskStatus.Canceled) gate.SetCanceled();
        else gate.SetResult();

        PumpUntilCompleted(drain);
        Assert.That(drain.Status, Is.EqualTo(outcome));
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        if (outcome == TaskStatus.RanToCompletion)
        {
            Assert.That(ReadbackOwner(view), Is.Null);
            Assert.That(view.LastPresentationError, Is.Null);
            return;
        }

        view.PresentationMode = VideoPresentationMode.DirectSwapchain;
        Assert.That(view.Children, Is.Empty);
        Assert.That(view.LastPresentationError, Is.Not.Null.And.Not.Empty);
        Assert.That(ReadbackOwner(view), Is.SameAs(original));
        Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
    }

    private static SharedCompositionHost CreateHost()
    {
        Dispatcher.UIThread.VerifyAccess();
        return new SharedCompositionHost(new Control());
    }

    private static void PumpUntilCompleted(Task task)
    {
        Dispatcher dispatcher = Dispatcher.UIThread;
        var timeout = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (!task.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            dispatcher.RunJobs();
            spin.SpinOnce();
        }

        Assert.That(task.IsCompleted, Is.True, "Timed out waiting for shared composition work.");
    }

    private static void CompleteDrain(Task drain)
    {
        PumpUntilCompleted(drain);
        drain.GetAwaiter().GetResult();
    }

    private static void FinishHost(SharedCompositionHost host, params ControlledImage[] images)
    {
        foreach (ControlledImage image in images) image.CompleteRelease();

        host.Dispose();
        Task drain = host.DrainAsync();
        PumpUntilCompleted(drain);
        _ = drain.Exception;
    }

    private static ICompositionImportedGpuImage UnexpectedImport(SharedTextureSlotExport slot) =>
        throw new InvalidOperationException($"Unexpected import of slot {slot.SlotIndex}.");

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_shared")]
    private static extern ref SharedCompositionHost GetSharedHost(VideoView view);

    /// <summary>
    ///     <para>用指定物理尺寸驱动一次控件的合成节拍。</para>
    ///     <para>Drives one composition tick with the specified physical size.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnSharedTick")]
    private static extern void SharedTick(VideoView view, IVideoRenderEngine engine, int width, int height);

    /// <summary>
    ///     <para>在无窗口环境中驱动直出节拍。</para>
    ///     <para>Drives a direct presentation tick without a window.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnDirectTick")]
    private static extern void DirectTick(VideoView view, IVideoRenderEngine engine, int width, int height);

    /// <summary>
    ///     <para>设置仅供模拟引擎识别的非零句柄。</para>
    ///     <para>Sets a nonzero handle used exclusively by the simulated engine.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Hwnd")]
    private static extern void SetHostHandle(DirectSwapchainHost host, nint handle);

    /// <summary>
    ///     <para>读取控件是否因致命错误停止调度。</para>
    ///     <para>Checks whether a fatal failure has stopped scheduling.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_scheduleFailed")]
    private static extern ref bool ScheduleFailed(VideoView view);

    /// <summary>
    ///     <para>取得尺寸重建发起的异步排空任务。</para>
    ///     <para>Gets the asynchronous drain started by a resize.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_readbackDrain")]
    private static extern ref Task? ReadbackDrain(VideoView view);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_surfaceAttached")]
    private static extern ref bool DirectSurfaceAttached(VideoView view);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_readback")]
    private static extern ref IReadbackRenderEngine? ReadbackOwner(VideoView view);

    /// <summary>
    ///     <para>设置已协商的回读原因。</para>
    ///     <para>Sets the negotiated reason for readback.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_fallbackReason")]
    private static extern ref string? FallbackReason(VideoView view);

    /// <summary>
    ///     <para>替换合成器缓存的互操作对象。</para>
    ///     <para>Replaces the cached compositor interop.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_interop")]
    private static extern ref ICompositionGpuInterop? CachedInterop(SharedCompositionHost host);

    /// <summary>
    ///     <para>模拟无窗口宿主返回空互操作对象。</para>
    ///     <para>Simulates a windowless host returning no GPU interop.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyInteropResult")]
    private static extern void ApplyMissingInterop(
        SharedCompositionHost host, int version, Compositor? compositor, ICompositionGpuInterop? interop, string? error);

    /// <summary>
    ///     <para>获取当前互操作探测的世代。</para>
    ///     <para>Gets the current interop probe generation.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_interopVersion")]
    private static extern ref int InteropVersion(SharedCompositionHost host);

    /// <summary>
    ///     <para>只提供设备标识和可控的丢失状态，不执行平台导入。</para>
    ///     <para>Provides device identity and a controllable loss signal without importing platform objects.</para>
    /// </summary>
    private sealed class ControlledInterop : ICompositionGpuInterop
    {
        /// <inheritdoc />
        public bool IsLost { get; set; }
        /// <inheritdoc />
        public byte[]? DeviceLuid { get; set; }
        /// <inheritdoc />
        public byte[]? DeviceUuid { get; set; }
        /// <inheritdoc />
        public IReadOnlyList<string> SupportedImageHandleTypes => throw new NotSupportedException();
        /// <inheritdoc />
        public IReadOnlyList<string> SupportedSemaphoreTypes => throw new NotSupportedException();
        /// <inheritdoc />
        public CompositionGpuImportedImageSynchronizationCapabilities GetSynchronizationCapabilities(string handleType) =>
            throw new NotSupportedException();
        /// <inheritdoc />
        public ICompositionImportedGpuImage ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties) =>
            throw new NotSupportedException();
        /// <inheritdoc />
        public ICompositionImportedGpuImage ImportImage(ICompositionImportableSharedGpuContextImage image) => throw new NotSupportedException();
        /// <inheritdoc />
        public ICompositionImportedGpuSemaphore ImportSemaphore(IPlatformHandle handle) => throw new NotSupportedException();
        /// <inheritdoc />
        public ICompositionImportedGpuImage ImportSemaphore(ICompositionImportableSharedGpuContextSemaphore semaphore) =>
            throw new NotSupportedException();
    }

    private sealed class ControlledImage : ICompositionImportedGpuImage
    {
        private readonly TaskCompletionSource _disposalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;

        public Task ImportCompleted { get; init; } = Task.CompletedTask;
        public Action? OnRelease { get; init; }
        /// <inheritdoc />
        public bool IsLost { get; init; }
        public Task DisposalStarted => _disposalStarted.Task;
        public bool IsReleased => _disposalStarted.Task.IsCompletedSuccessfully && _release.Task.IsCompletedSuccessfully;
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool DisposedOnUiThread { get; private set; }

        public void CompleteRelease() => _release.TrySetResult();

        public void FailRelease(Exception exception) => _release.TrySetException(exception);

        public ValueTask DisposeAsync()
        {
            OnRelease?.Invoke();
            DisposedOnUiThread = Dispatcher.UIThread.CheckAccess();
            Interlocked.Increment(ref _disposeCalls);
            _disposalStarted.TrySetResult();
            return new ValueTask(_release.Task);
        }
    }

    /// <summary>
    ///     <para>模拟两个上传资源按槽位奇偶复用，消费者仍可持有其他槽位。</para>
    ///     <para>Simulates two upload resources reused by slot parity while consumers may still hold other slots.</para>
    /// </summary>
    private sealed class FencedEngine() : FakeEngine(() => true), ISharedFrameSubmission
    {
        internal int RenderAttempts;

        /// <summary>
        ///     <para>尚未收到完成信号的上传槽位。</para>
        ///     <para>Upload slot whose completion signal is pending.</para>
        /// </summary>
        internal int? BusySlot { get; set; }

        /// <summary>
        ///     <para>当前源帧已被拒绝，等待下一次提交。</para>
        ///     <para>The current source frame was rejected and a new submission is required.</para>
        /// </summary>
        internal bool FrameRejected { get; set; }

        /// <inheritdoc />
        SharedTextureFrameToken ISharedFrameSubmission.RenderSharedFrame(out SharedFrameSkipReason skipReason)
        {
            RenderAttempts++;
            SharedTextureFrameToken token = ((ISharedTextureRenderEngine)this).RenderSharedFrame();
            bool busy = token.IsValid && BusySlot is int slot && (slot & 1) == (token.SlotIndex & 1);
            skipReason = FrameRejected ? SharedFrameSkipReason.FrameRejected :
                         busy ? SharedFrameSkipReason.GpuBusy : SharedFrameSkipReason.None;
            return skipReason == SharedFrameSkipReason.None ? token : SharedTextureFrameToken.Invalid;
        }
    }

    /// <summary>
    ///     <para>注入直出渲染异常，不调用真实窗口系统。</para>
    ///     <para>Injects direct rendering failures without using a native window system.</para>
    /// </summary>
    private class DirectEngine() : FakeEngine(() => true), IVideoRenderEngine
    {
        /// <summary>
        ///     <para>下次渲染时抛出的异常。</para>
        ///     <para>Exception to throw on the next render.</para>
        /// </summary>
        internal Exception? Failure { get; set; }

        /// <summary>
        ///     <para>渲染调用次数，包含失败的调用。</para>
        ///     <para>Number of rendering calls, including failures.</para>
        /// </summary>
        internal int RenderCalls { get; private set; }

        /// <summary>
        ///     <para>模拟静默跳过已隔离的输入。</para>
        ///     <para>Simulates silently skipping an isolated input.</para>
        /// </summary>
        internal bool WaitingForInput { get; set; }

        /// <summary>
        ///     <para>只记录实际呈现的模拟帧。</para>
        ///     <para>Counts only simulated frames that were presented.</para>
        /// </summary>
        public long PresentedFrameCount { get; private set; }

        /// <inheritdoc />
        void IVideoRenderEngine.SubmitFrame(VideoFrameData frame)
        {
            frame.Validate();
            Failure = null;
            WaitingForInput = false;
        }

        /// <inheritdoc />
        void IVideoRenderEngine.AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight) =>
            Assert.That(surface.IsValid, Is.True);

        /// <inheritdoc />
        void IVideoRenderEngine.RenderFrame()
        {
            RenderCalls++;
            if (Failure is not null) throw Failure;
            if (!WaitingForInput) PresentedFrameCount++;
        }
    }

    /// <summary>
    ///     <para>使用内置后端的精确拒帧和呈现计数契约。</para>
    ///     <para>Uses the built-in backend contract for explicit rejection and presentation counts.</para>
    /// </summary>
    private sealed class MeasuredDirectEngine : DirectEngine, IDirectFrameSubmission;

    /// <summary>
    ///     <para>单槽回读模拟引擎，提交后前四次轮询均未完成。</para>
    ///     <para>Simulates a single readback slot that is not ready for the first four polls after submission.</para>
    /// </summary>
    private class SlowReadbackEngine() : FakeEngine(() => true), IReadbackRenderEngine
    {
        private PixelSize _size;
        private int _polls;
        internal bool RejectInput;
        internal bool Busy;
        internal bool WritePixelMarkers;

        /// <inheritdoc />
        bool IReadbackRenderEngine.LastReadbackFrameRejected => RejectInput;

        /// <summary>
        ///     <para>设置下一次附着是否失败。</para>
        ///     <para>Sets whether the next attachment fails.</para>
        /// </summary>
        internal bool FailAttach { get; set; }

        /// <summary>
        ///     <para>最近一次已交付的物理尺寸。</para>
        ///     <para>Physical size of the most recently delivered frame.</para>
        /// </summary>
        internal PixelSize LastDeliveredSize { get; private set; }

        /// <summary>
        ///     <para>实际交付的像素字节数。</para>
        ///     <para>Number of delivered pixel bytes.</para>
        /// </summary>
        internal long DeliveredBytes { get; private set; }

        /// <inheritdoc />
        bool IReadbackRenderEngine.IsReadbackTargetAttached => false;

        /// <inheritdoc />
        void IReadbackRenderEngine.AttachReadbackTarget(int pixelWidth, int pixelHeight)
        {
            if (FailAttach) throw new InvalidOperationException("Attach failed");
            if (pixelWidth > 8192) throw new NotSupportedException("Readback width exceeds 8192");
            _size = new PixelSize(pixelWidth, pixelHeight);
            _polls = 0;
        }

        /// <inheritdoc />
        bool IReadbackRenderEngine.RenderReadbackFrame()
        {
            if (RejectInput || Busy || _polls != 0) return false;
            _polls = 5;
            return true;
        }

        /// <inheritdoc />
        bool IReadbackRenderEngine.TryCopyReadbackFrame(nint destination, int rowBytes)
        {
            if (_polls == 0 || --_polls != 0) return false;
            Assert.That(rowBytes, Is.EqualTo(_size.Width * 4 + 16));
            if (WritePixelMarkers)
            {
                Assert.That(destination, Is.Not.EqualTo(nint.Zero));
                Marshal.WriteInt32(destination, DeliveredBytes == 0 ? 1 : 2);
            }
            LastDeliveredSize = _size;
            DeliveredBytes += (long)_size.Width * _size.Height * 4;
            return true;
        }
    }

    /// <summary>
    ///     <para>模拟共享纹理宽度上限低于回读目标的后端。</para>
    ///     <para>Simulates a backend with a lower width limit for shared textures than for readback.</para>
    /// </summary>
    private sealed class SizeLimitedEngine : SlowReadbackEngine, ISharedTextureProbe
    {
        /// <inheritdoc />
        bool ISharedTextureProbe.ProbeSharedTexture(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind, out string? error)
        {
            error = null;
            return ((ISharedTextureRenderEngine)this).IsSharedTextureSupported(handleKind, syncKind);
        }

        /// <inheritdoc />
        public override void AttachSharedTarget(SharedTextureTargetRequest request)
        {
            if (request.PixelWidth > 4096) throw new SharedTextureSizeUnsupportedException("Shared width exceeds 4096");
            base.AttachSharedTarget(request);
        }
    }

    /// <summary>
    ///     <para>模拟同时支持共享和内部回读契约的引擎。</para>
    ///     <para>Simulates an engine supporting both sharing and the internal readback contract.</para>
    /// </summary>
    private class FakeEngine(Func<bool> imagesReleased) : PublicSharedEngine(imagesReleased), IReadbackRenderEngine
    {
        /// <summary>
        ///     <para>可选的回读分离任务。</para>
        ///     <para>Optional readback detach task.</para>
        /// </summary>
        public Task? ReadbackDetach { get; init; }

        /// <summary>
        ///     <para>回读分离调用次数。</para>
        ///     <para>Number of readback detach calls.</para>
        /// </summary>
        public int ReadbackDetachCalls { get; private set; }

        /// <inheritdoc />
        bool IReadbackRenderEngine.IsReadbackTargetAttached => ReadbackDetach is { IsCompletedSuccessfully: false };

        /// <inheritdoc />
        bool IReadbackRenderEngine.IsDeviceUnusable => false;

        /// <inheritdoc />
        string IReadbackRenderEngine.AdapterName => "Test";

        /// <inheritdoc />
        long IReadbackRenderEngine.ReadbackFrameCount => 0;

        /// <inheritdoc />
        long IReadbackRenderEngine.ReadbackBytes => 0;

        /// <inheritdoc />
        TimeSpan IReadbackRenderEngine.LastReadbackLatency => TimeSpan.Zero;

        /// <inheritdoc />
        void IReadbackRenderEngine.AttachReadbackTarget(int pixelWidth, int pixelHeight) => throw new NotSupportedException();

        /// <inheritdoc />
        bool IReadbackRenderEngine.RenderReadbackFrame() => throw new NotSupportedException();

        /// <inheritdoc />
        bool IReadbackRenderEngine.TryCopyReadbackFrame(nint destination, int rowBytes) => throw new NotSupportedException();

        /// <inheritdoc />
        Task IReadbackRenderEngine.DetachReadbackTargetAsync()
        {
            ReadbackDetachCalls++;
            return ReadbackDetach ?? Task.CompletedTask;
        }
    }

    /// <summary>
    ///     <para>仅实现公开共享接口，模拟无法提供内部提交诊断的第三方引擎。</para>
    ///     <para>Implements only the public sharing interface to simulate a third-party engine without internal submission diagnostics.</para>
    /// </summary>
    private class PublicSharedEngine(Func<bool> imagesReleased) : ISharedTextureRenderEngine
    {
        private readonly TaskCompletionSource _detachStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<SharedTextureTargetRequest> AttachRequests { get; } = [];
        public List<(SharedTextureFrameToken Token, bool Success)> Returns { get; } = [];
        public GpuAdapterIdentity Adapter { get; init; }
        public bool CanExport { get; init; } = true;

        /// <summary>
        ///     <para>设置下一次提交返回的共享帧令牌。</para>
        ///     <para>Sets the shared frame token returned by the next submission.</para>
        /// </summary>
        public SharedTextureFrameToken? NextToken { get; set; }

        public bool InvalidFormat { get; init; }
        public int SlotQueries { get; private set; }
        public int DetachCalls { get; private set; }
        public int DirectDetachCalls { get; private set; }
        public bool ImagesReleasedAtLastDetach { get; private set; }
        public bool DetachStartedOnUiThread { get; private set; }
        public Task DetachStarted => _detachStarted.Task;
        public Task? DetachGate { get; init; }
        public InvalidOperationException? DetachFailure { get; init; }
        public InvalidOperationException? DirectDetachFailure { get; init; }
        public bool IsSharedTargetAttached { get; private set; }

        public virtual void AttachSharedTarget(SharedTextureTargetRequest request)
        {
            if (!Adapter.IsAny && !Adapter.Matches(request.PreferredAdapter)) throw new NotSupportedException("Adapter mismatch");
            AttachRequests.Add(request);
            IsSharedTargetAttached = true;
        }

        public IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()
        {
            SlotQueries++;
            SharedTextureTargetRequest request = AttachRequests[^1];
            var second = CreateExport(1, request);
            if (InvalidFormat) second = second with { Format = SharedTexturePixelFormat.R8G8B8A8UNorm };
            if (request.BufferCount == 3) return [CreateExport(0, request), second, CreateExport(2, request)];
            return [CreateExport(0, request), second];
        }

        public void DetachSharedTarget()
        {
            if (DetachGate is not null) throw new InvalidOperationException("Use asynchronous detach for this engine.");
            DetachCalls++;
            ImagesReleasedAtLastDetach = imagesReleased();
            FinishDetach();
        }

        public async Task DetachSharedTargetAsync()
        {
            if (DetachGate is not { } gate)
            {
                DetachSharedTarget();
                return;
            }

            DetachCalls++;
            ImagesReleasedAtLastDetach = imagesReleased();
            DetachStartedOnUiThread = Dispatcher.UIThread.CheckAccess();
            _detachStarted.TrySetResult();
            await gate.ConfigureAwait(false);
            FinishDetach();
        }

        private void FinishDetach()
        {
            if (DetachFailure is not null) throw DetachFailure;

            IsSharedTargetAttached = false;
        }

        bool ISharedTextureRenderEngine.IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind) =>
            CanExport && handleKind == SharedTextureHandleKind.D3D11NtHandle && syncKind == SharedTextureSyncKind.Win32KeyedMutex;

        void ISharedTextureRenderEngine.ResizeSharedTarget(int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        SharedTextureFrameToken ISharedTextureRenderEngine.RenderSharedFrame() => NextToken ?? throw new NotSupportedException();
        void ISharedTextureRenderEngine.CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded) => Returns.Add((token, succeeded));
        string IVideoRenderEngine.BackendName => nameof(FakeEngine);
        bool IVideoRenderEngine.IsInitialized => true;
        VideoRenderOptions IVideoRenderEngine.RenderOptions { get; set; }
        void IVideoRenderEngine.SetHookShaders(IReadOnlyList<MpvHookShader> shaders) => throw new NotSupportedException();
        void IVideoRenderEngine.Initialize() => throw new NotSupportedException();
        void IVideoRenderEngine.AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        void IVideoRenderEngine.DetachSurface()
        {
            DirectDetachCalls++;
            if (DirectDetachFailure is not null) throw DirectDetachFailure;
        }
        void IVideoRenderEngine.SubmitFrame(VideoFrameData frame) => throw new NotSupportedException();
        void IVideoRenderEngine.RenderFrame() => throw new NotSupportedException();
        void IVideoRenderEngine.Resize(int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        void IDisposable.Dispose() => throw new NotSupportedException();

        private static SharedTextureSlotExport CreateExport(int slot, SharedTextureTargetRequest request) =>
            new(slot, slot + 1, request.PreferredHandleKind, request.Format, request.PixelWidth, request.PixelHeight, 1, 0);
    }
}
