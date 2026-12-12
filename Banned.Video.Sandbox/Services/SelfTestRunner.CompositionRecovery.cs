using Avalonia.Controls;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Controls;
using Banned.Video.Vulkan.Services;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    /// <summary>
    ///     <para>直出首帧被拒后连续缩放，检查退役资源、最新尺寸和首张合法画面。</para>
    ///     <para>Checks retired resources, the latest size and the first valid picture during resizing after direct first-frame rejection.</para>
    /// </summary>
    private async Task VerifyRejectedFirstFrameResizeAsync(Grid host)
    {
        var engine = new VulkanRenderEngine();
        var player = new VideoView { Width = 320, Height = 180, PresentationMode = VideoPresentationMode.DirectSwapchain };
        try
        {
            engine.Initialize();
            player.Engine = engine;
            host.Children.Add(player);
            string error = await RejectFrameAsync(player, engine);
            var initial = engine.SwapchainExtent;
            for (int i = 1; i <= 100; i++)
            {
                engine.Resize(320 + i, 180 + i);
                player.RenderSingleFrame();
                if (engine.RetiredSwapchainCount != 0)
                    throw new InvalidOperationException($"Resize {i} without valid input: retired={engine.RetiredSwapchainCount}");
            }

            if (!ReferenceEquals(engine.Diagnostics.LastError, error))
                throw new InvalidOperationException($"Repeated rejection without new input: {engine.Diagnostics}");
            error = VerifyRepeatedRejectionDuringResize(player, engine);

            // 通过真实布局产生最后一次请求，让窗口系统决定实际可呈现尺寸。
            player.Width = 384;
            player.Height = 216;
            await WaitUntilAsync(player, () => player.PresentationDiagnostics.PixelWidth != initial.width, "direct resize");
            var latest = player.PresentationDiagnostics;
            if (engine.PresentedFrameCount != 0 ||
                engine.RetiredSwapchainCount != 0 ||
                !ReferenceEquals(engine.Diagnostics.LastError, error))
                throw new InvalidOperationException($"Unexpected progress before valid input: {engine.Diagnostics}");

            int diff = await VerifyDirectBarsAsync(player, engine);
            var final = engine.SwapchainExtent;
            bool passed = final.width == latest.PixelWidth &&
                          final.height == latest.PixelHeight &&
                          engine.RetiredSwapchainCount == 0 &&
                          diff <= SmpteBarTolerance;
            RecordResult("M7_RejectedFirstFrameResize", passed,
                         $"requests=100, retiredWhileWaiting=0, extent={initial.width}x{initial.height}→{final.width}x{final.height}, " +
                         $"requested={latest.PixelWidth}x{latest.PixelHeight}, presents={engine.PresentedFrameCount}, " +
                         $"rejectedResizes=100, retiredAfterPresent={engine.RetiredSwapchainCount}, P010 maxDiff={diff}");

            error = VerifyRepeatedRejectionDuringResize(player, engine);
            long presented = engine.PresentedFrameCount;
            player.Width = 416;
            player.Height = 234;
            await WaitUntilAsync(player, () => player.PresentationDiagnostics.PixelWidth != latest.PixelWidth &&
                                              engine.PresentedFrameCount > presented, "direct resize redraw");
            var resized = player.PresentationDiagnostics;
            int redrawDiff = await MeasureRecoveryBarsAsync(player);
            var redrawn = engine.SwapchainExtent;
            bool restored = redrawn.width == resized.PixelWidth &&
                            redrawn.height == resized.PixelHeight &&
                            engine.RetiredSwapchainCount == 0 &&
                            ReferenceEquals(engine.Diagnostics.LastError, error) &&
                            redrawDiff <= SmpteBarTolerance;
            int resumedDiff = await VerifyDirectBarsAsync(player, engine);
            RecordResult("M7_RepeatedRejectedFrameResize", restored && resumedDiff <= SmpteBarTolerance,
                         $"rejectedResizes=100, retiredWhileRejected=0, extent={redrawn.width}x{redrawn.height}, " +
                         $"requested={resized.PixelWidth}x{resized.PixelHeight}, retiredAfterPresent={engine.RetiredSwapchainCount}, " +
                         $"P010 maxDiff retained={redrawDiff}, resumed={resumedDiff}");
        }
        finally
        {
            await player.DetachEngineAsync().WaitAsync(CompositionTimeout);
            host.Children.Remove(player);
            engine.Dispose();
            var diagnostics = engine.Diagnostics;
            if (diagnostics.ValidationErrorCount != 0 || diagnostics.ValidationWarningCount != 0)
                throw new InvalidOperationException($"Rejected first frame validation failure: {diagnostics}");
        }
    }

    /// <summary>
    ///     <para>每次缩放都提交新的超限帧，通过控件逐拍验证拒帧不会使交换链退役。</para>
    ///     <para>Submits fresh oversized input on each resize and checks through the control that no swapchain is retired on rejection.</para>
    /// </summary>
    private static string VerifyRepeatedRejectionDuringResize(VideoView player, VulkanRenderEngine engine)
    {
        long presented = engine.PresentedFrameCount;
        string? error = engine.Diagnostics.LastError;
        for (int i = 1; i <= 100; i++)
        {
            engine.Resize(420 + i, 280 + i);
            SandboxFrameSource.SubmitOversizedNv12(engine);
            player.RenderSingleFrame();
            string? current = engine.Diagnostics.LastError;
            if (engine.RetiredSwapchainCount != 0 ||
                engine.PresentedFrameCount != presented ||
                player.LastPresentationError is not null ||
                ReferenceEquals(current, error) ||
                current?.Contains("超过设备上限", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"Rejected resize {i}: retired={engine.RetiredSwapchainCount}, " +
                                                    $"presents={presented}→{engine.PresentedFrameCount}, {current}, {player.LastPresentationError}");
            error = current;
        }
        return error!;
    }

    /// <summary>
    ///     <para>分别在首次拒帧前后切换目标，覆盖新目标尚未呈现过有效帧的情况。</para>
    ///     <para>Switches targets both before and after rejection, including a new target with no prior presentation.</para>
    /// </summary>
    private async Task VerifyRejectedFrameHandoffAsync(string name, CompositionScene scene, VulkanRenderEngine engine)
    {
        await VerifyRejectionOrderAsync(name, scene, engine, pending: false);
        await VerifyRejectionOrderAsync(name + "Pending", scene, engine, pending: true);
    }

    /// <summary>
    ///     <para>不提交新帧，核对重挂和显式直出恢复的旧帧，再以 P010 验证控件自动调度。</para>
    ///     <para>Checks the retained frame after reattachment and direct handoff without new input, then verifies automatic scheduling with P010.</para>
    /// </summary>
    private async Task VerifyRejectionOrderAsync(string name, CompositionScene scene, VulkanRenderEngine engine, bool pending)
    {
        var player = scene.Player;
        var initial = player.PresentationDiagnostics;
        string error = await RejectFrameAsync(player, engine, player.SimulateContextLoss, pending);
        await WaitForFramesAsync(player, initial.Generation);
        await VerifyPictureAsync(scene);
        var restored = player.PresentationDiagnostics;
        if (restored.Path != initial.Path || !ReferenceEquals(engine.Diagnostics.LastError, error))
            throw new InvalidOperationException($"Rejected frame after reattachment: {restored}, {engine.Diagnostics.LastError}");

        SubmitRecoveryBars(engine);
        await WaitForFramesAsync(player);
        int diff = await MeasureRecoveryBarsAsync(player);
        RecordResult($"M7_{name}_RejectedContext", engine.Diagnostics.LastError is null && diff <= SmpteBarTolerance,
                     $"generation={initial.Generation}→{restored.Generation}, retainedFrame={scene.FrameNumber}, " +
                     $"rejection retained until new P010, allBarsMaxDiff={diff}");

        scene.Advance(engine);
        await WaitForFramesAsync(player);
        await VerifyPictureAsync(scene);
        if (!OperatingSystem.IsWindows())
        {
            RecordSkip($"M7_{name}_RejectedDirect", "Direct child surfaces require Windows.");
            return;
        }

        // 模式切换和合法帧恢复由控件计时器调度，不重新挂载或重启计时器。
        long presented = engine.PresentedFrameCount;
        error = await RejectFrameAsync(player, engine, () => player.PresentationMode = VideoPresentationMode.DirectSwapchain, pending);
        await WaitUntilAsync(player, () => engine.PresentedFrameCount >= presented + 3, "direct redraw");
        await VerifyPictureAsync(scene);
        nint hwnd = player.DirectSurfaceHwnd;
        if (hwnd == 0 ||
            player.PresentationDiagnostics.Path != VideoPresentationPath.DirectSwapchain ||
            !ReferenceEquals(engine.Diagnostics.LastError, error) ||
            player.LastPresentationError is not null)
            throw new InvalidOperationException($"Direct redraw: {player.PresentationDiagnostics}, {engine.Diagnostics.LastError}");

        int handoffDiff = await VerifyDirectBarsAsync(player, engine);
        scene.Advance(engine);
        await VerifyPictureAsync(scene);
        error = await RejectFrameAsync(player, engine);
        long idleStart = engine.PresentedFrameCount;
        // 同一 UI 回合内推进超过预热长度的空拍，不让计时器或新输入干扰计数。
        for (int tick = 0; tick < 200; tick++) player.RenderSingleFrame();
        long idlePresents = engine.PresentedFrameCount - idleStart;
        int idleSamples = player.SteadyStateFrames;
        if (idlePresents != 0 || idleSamples != 0 || !ReferenceEquals(engine.Diagnostics.LastError, error))
            throw new InvalidOperationException($"Rejected direct frame: presents={idlePresents}, samples={idleSamples}, {engine.Diagnostics.LastError}");

        int directDiff = await VerifyDirectBarsAsync(player, engine);
        await WaitUntilAsync(player, () => player.SteadyStateFrames > 0, "direct warmup after rejection");
        bool passed = handoffDiff <= SmpteBarTolerance &&
                      directDiff <= SmpteBarTolerance &&
                      player.MaxAllocatedBytesSteadyState == 0 &&
                      player.DirectSurfaceHwnd == hwnd &&
                      player.LastPresentationError is null &&
                      engine.Diagnostics.LastError is null;
        RecordResult($"M7_{name}_RejectedDirect", passed,
                     $"retainedFrame={scene.FrameNumber - 1}, presented={presented}→{engine.PresentedFrameCount}, " +
                     $"idleTicks=200, idlePresents={idlePresents}, idleSamples={idleSamples}, resumedSamples={player.SteadyStateFrames}, " +
                     $"engineMax={player.MaxAllocatedBytesSteadyState} B/frame, sameWindow={player.DirectSurfaceHwnd == hwnd}, " +
                     $"P010 maxDiff after handoff={handoffDiff}, after direct rejection={directDiff}");

        player.PresentationMode = VideoPresentationMode.SharedComposition;
        scene.Advance(engine);
        await WaitForFramesAsync(player, restored.Generation);
        await VerifyPictureAsync(scene);
        if (player.PresentationDiagnostics.Path != initial.Path)
            throw new InvalidOperationException($"Unexpected path after direct handoff: {player.PresentationDiagnostics}");
    }

    /// <summary>
    ///     <para>按指定顺序切换目标并等待设备拒绝超宽输入，排除调度故障或旧错误。</para>
    ///     <para>Orders the handoff around actual rejection of oversized input, excluding scheduling failures and stale errors.</para>
    /// </summary>
    private static async Task<string> RejectFrameAsync(
        VideoView player, VulkanRenderEngine engine, Action? handoff = null, bool pending = false)
    {
        if (engine.Diagnostics.LastError is { } prior) throw new InvalidOperationException(prior);
        SandboxFrameSource.SubmitOversizedNv12(engine);
        // 提交后不让出 UI 线程，确保第一次设备校验发生在新目标；模拟失效期间控件会暂报上下文丢失。
        if (pending) handoff?.Invoke();
        await WaitUntilAsync(player, () => engine.Diagnostics.LastError is not null || (!pending && player.LastPresentationError is not null),
                             "automatic NV12 rejection");
        string? error = engine.Diagnostics.LastError;
        if (player.LastPresentationError is not null || error?.Contains("超过设备上限", StringComparison.Ordinal) != true)
            throw new InvalidOperationException($"Unexpected rejection: {player.PresentationDiagnostics}, {error}");
        if (!pending) handoff?.Invoke();
        return error;
    }

    /// <summary>
    ///     <para>要求新彩条通过自动调度实际呈现且旧错误已清除。</para>
    ///     <para>Requires fresh bars to be presented by the automatic scheduler with the old error cleared.</para>
    /// </summary>
    private async Task<int> VerifyDirectBarsAsync(VideoView player, VulkanRenderEngine engine)
    {
        long before = engine.PresentedFrameCount;
        SubmitRecoveryBars(engine);
        await WaitUntilAsync(player, () => engine.PresentedFrameCount >= before + 3 && engine.Diagnostics.LastError is null,
                             "automatic P010 presentation");
        return await MeasureRecoveryBarsAsync(player);
    }

    /// <summary>
    ///     <para>以不同格式和图案验证拒帧后接受了新输入。</para>
    ///     <para>Uses a distinct format and pattern to verify acceptance after a rejected frame.</para>
    /// </summary>
    private static void SubmitRecoveryBars(VulkanRenderEngine engine)
    {
        var descriptor = SandboxFrameSource.CreateDescriptor(SandboxPattern.Smpte, PixelFormat.P010,
                                                             ColorMatrix.Bt709, ColorRange.Limited);
        new SandboxFrameSource().Submit(engine, SandboxPattern.Smpte, descriptor);
    }

    /// <summary>
    ///     <para>等待屏幕更新并测量七条彩条的最大通道偏差。</para>
    ///     <para>Allows display updates and measures the maximum channel difference across seven bars.</para>
    /// </summary>
    private async Task<int> MeasureRecoveryBarsAsync(VideoView player)
    {
        int diff = int.MaxValue;
        for (int attempt = 0; attempt < 12 && diff > SmpteBarTolerance; attempt++)
        {
            await Task.Delay(32);
            diff = MeasureSmpte(Capture(Region(player))).MaxBarDiff;
        }
        return diff;
    }

    /// <summary>
    ///     <para>每两拍改变一次布局，每个提交推迟四次轮询。检查切换中的旧位图、拖动期间的交付及最终尺寸。</para>
    ///     <para>Changes layout every two ticks and defers four polls per submission. Checks retained pixels, delivery during drag and final size.</para>
    /// </summary>
    private async Task VerifySlowReadbackResizeAsync(CompositionScene scene, VulkanRenderEngine engine)
    {
        var player = scene.Player;
        var initial = player.PresentationDiagnostics;
        if (initial.Path != VideoPresentationPath.CpuReadback || !player.ForceCompatibility)
            throw new InvalidOperationException($"Expected forced readback: {initial}");

        int retained = 0;
        int deferred = 0;
        player.SetRenderPaused(true);
        try
        {
            engine.DeferredReadbackPolls = 4;
            for (int step = 0; step < 20; step++)
            {
                int scale = 32 + 2 * (step % 4);
                scene.Width = 16 * scale;
                scene.Height = 9 * scale;
                await WaitUntilAsync(player, () => player.Bounds.Width == scene.Width && player.Bounds.Height == scene.Height, "drag layout");
                for (int tick = 0; tick < 2; tick++)
                {
                    var before = engine.TransferCounts;
                    int pending = engine.DeferredReadbackPolls;
                    player.RenderSingleFrame();
                    if (engine.DeferredReadbackPolls < pending) deferred++;
                    if (engine.TransferCounts.Submitted > before.Submitted) engine.DeferredReadbackPolls = 4;
                    if (player.LastPresentationError is not null || player.Children.Count == 0)
                        throw new InvalidOperationException($"Lost readback picture on drag step {step}: {player.PresentationDiagnostics}");

                    if (!player.IsCompositionAttached)
                    {
                        // 暂不推进调度，确保取证时仍未交付下一世代的位图。
                        await VerifyPictureAsync(scene);
                        retained++;
                    }
                    await Task.Delay(16);
                }
            }
        }
        finally
        {
            engine.DeferredReadbackPolls = 0;
            scene.Width = 640;
            scene.Height = 360;
            player.SetRenderPaused(false);
        }

        var dragging = player.PresentationDiagnostics;
        scene.Advance(engine);
        await WaitForFramesAsync(player, initial.Generation);
        await VerifyPictureAsync(scene);
        var final = player.PresentationDiagnostics;
        long delivered = dragging.FramesDelivered - initial.FramesDelivered;
        bool passed = retained >= 2 &&
                      delivered >= 3 &&
                      dragging.Generation > initial.Generation &&
                      deferred >= 12 &&
                      final.Path == VideoPresentationPath.CpuReadback &&
                      final.PixelWidth == initial.PixelWidth &&
                      final.PixelHeight == initial.PixelHeight;
        RecordResult("M7_SlowReadbackResize", passed,
                     $"steps=20, deferredPolls={deferred}, retainedPictures={retained}, deliveredDuringDrag={delivered}, " +
                     $"generation={initial.Generation}→{dragging.Generation}→{final.Generation}, final={final.PixelWidth}x{final.PixelHeight}");
    }
}
