using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Controls;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Services;
using Banned.Video.Vulkan.Utils;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    private const int LifecycleRounds = 20;
    private static readonly TimeSpan CompositionTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     <para>交替切页、零尺寸、隐藏、缩放及交换引擎，同时确认另一控件仍交付独立画面。</para>
    ///     <para>Cycles pages, zero size, visibility, resize and engine swaps while checking independent peer output.</para>
    /// </summary>
    private async Task VerifyLifecycleAsync(
        Grid host, CompositionScene scene, CompositionScene peer, VulkanRenderEngine engine, VulkanRenderEngine second, string name)
    {
        var player = scene.Player;
        var other = peer.Player;
        var path = player.PresentationDiagnostics.Path;
        int checkedReadbacks = 0;
        var baseline = D3D11TextureSharing.HandleCounts;
        long previous = baseline.Closed;
        var handlePairs = new StringBuilder();
        for (int round = 1; round <= LifecycleRounds; round++)
        {
            GetSelfTestScreen();
            long peerGeneration = other.PresentationDiagnostics.Generation;
            long originalGeneration = player.PresentationDiagnostics.Generation;
            host.Children.Remove(scene);
            await WaitUntilAsync(player, () => !player.IsCompositionAttached, "page removal");
            peer.Advance(second);
            await WaitForFramesAsync(other);
            host.Children.Add(scene);
            scene.Advance(engine);
            await WaitForFramesAsync(player, originalGeneration);

            scene.Width = scene.Height = 0;
            await WaitUntilAsync(player, () => player.Bounds.Size == default, "zero layout");
            await VerifyPausedAsync(player, other);
            long beforeResize = player.PresentationDiagnostics.Generation;
            scene.Width = 512;
            scene.Height = 288;
            await WaitForFramesAsync(player, beforeResize);
            beforeResize = player.PresentationDiagnostics.Generation;
            scene.IsVisible = false;
            await VerifyPausedAsync(player, other);
            scene.IsVisible = true;
            scene.Width = 640;
            scene.Height = 360;
            scene.Advance(engine);
            await WaitForFramesAsync(player, beforeResize);
            if (other.PresentationDiagnostics.Generation != peerGeneration ||
                player.PresentationDiagnostics.Path != path ||
                !scene.TryClick())
                throw new InvalidOperationException($"Round {round}: peer recreated, path changed or input missed.");

            int slots = player.SharedSlotCount + other.SharedSlotCount;
            var active = D3D11TextureSharing.HandleCounts;
            if (active.Created - active.Closed != slots || active.Failed != 0)
                throw new InvalidOperationException($"Round {round}: active NT handles={active}, slots={slots}.");
            await Task.WhenAll(player.DetachEngineAsync(), other.DetachEngineAsync()).WaitAsync(CompositionTimeout);
            if (!IsDrained(player, engine) || !IsDrained(other, second))
                throw new InvalidOperationException($"Round {round}: residual target or token after drain.");

            var drained = D3D11TextureSharing.HandleCounts;
            if (drained.Created != drained.Closed || drained.Failed != 0 || drained.Closed - active.Closed != slots)
                throw new InvalidOperationException($"Round {round}: NT handles after pair drain={drained}, before={active}.");

            if (await VerifyViewShutdownAsync(host, player, engine, path)) checkedReadbacks++;
            var shutdown = D3D11TextureSharing.HandleCounts;
            if (shutdown.Created != shutdown.Closed ||
                shutdown.Failed != 0 ||
                (path == VideoPresentationPath.GpuShared && shutdown.Created == drained.Created))
                throw new InvalidOperationException($"Round {round}: NT handles after view shutdown={shutdown}, before={drained}.");
            if (round > 1) handlePairs.Append(',');
            handlePairs.Append(shutdown.Created - previous).Append('/').Append(shutdown.Closed - previous);
            previous = shutdown.Closed;
            (engine, second) = (second, engine);
            scene.Advance(engine);
            peer.Advance(second);
            player.Engine = engine;
            other.Engine = second;
            await WaitForFramesAsync(player);
            await WaitForFramesAsync(other);
            await VerifyPictureAsync(scene);
            await VerifyPictureAsync(peer);
        }

        RecordResult($"M7_{name}_Lifecycle", player.PresentationDiagnostics.Path == path,
                     $"rounds={LifecycleRounds}, path={path}, page/zero/resize/hide/restore/drain/viewShutdown/swap, " +
                     $"sharedNT(created/closed per drain cycle, includes initial live slots)=[{handlePairs}], balance=0, failed=0, " +
                     $"liveReadbackRejected={checkedReadbacks}, pendingCopyDrains={checkedReadbacks}, " +
                     $"frames={scene.FrameNumber}/{peer.FrameNumber}, clicks={scene.ClickCount}, generation={player.PresentationDiagnostics.Generation}");
    }

    /// <summary>
    ///     <para>在主窗口内执行控件终止排空，返回是否验证过回读目标残留的反例。</para>
    ///     <para>Drains a terminal view in the main window and reports whether the live readback counterexample was tested.</para>
    /// </summary>
    private async Task<bool> VerifyViewShutdownAsync(
        Grid host, VideoView detached, VulkanRenderEngine engine, VideoPresentationPath expected)
    {
        var view = new VideoView { Width = 320, Height = 180, ForceCompatibility = detached.ForceCompatibility, Engine = engine };
        var start = engine.TransferCounts;
        host.Children.Add(view);
        try
        {
            await WaitForFramesAsync(view);
            if (view.PresentationDiagnostics.Path != expected)
                throw new InvalidOperationException($"Unexpected path before shutdown: {view.PresentationDiagnostics}");

            // 用已排空的旧控件和当前仍持有回读目标的引擎，模拟分离提前报告成功的状态。
            if (expected != VideoPresentationPath.CpuReadback) return false;
            if (!engine.IsReadbackTargetAttached || IsDrained(detached, engine))
                throw new InvalidOperationException("The drain check missed a live readback target.");

            // 重挂后始终使用同一张三平面源帧。最后一次提交还在引擎内，关闭后不会再交给 CPU。
            var end = engine.TransferCounts;
            long delivered = view.PresentationDiagnostics.FramesDelivered;
            if (end.Uploads - start.Uploads != 3 ||
                end.Submitted - start.Submitted != delivered + 1 ||
                end.Readbacks - start.Readbacks != delivered + 1 ||
                end.Delivered - start.Delivered != delivered)
                throw new InvalidOperationException($"Repeated frame transfers: {start}→{end}, view deliveries={delivered}.");
            return true;
        }
        finally
        {
            var submitted = engine.TransferCounts;
            await view.BeginShutdownDrain().WaitAsync(CompositionTimeout);
            if (engine.TransferCounts != submitted)
                throw new InvalidOperationException($"Transfers changed during shutdown: {submitted}→{engine.TransferCounts}.");
            if (!IsDrained(view, engine) || !IsDrained(detached, engine))
                throw new InvalidOperationException("Shutdown left a target or token attached.");
            host.Children.Remove(view);
        }
    }

    /// <summary>
    ///     <para>留出在途交付时间后，以另一控件继续交付为计时依据验证暂停。</para>
    ///     <para>Allows pending deliveries to settle and uses ongoing peer deliveries to verify suspension.</para>
    /// </summary>
    private async Task VerifyPausedAsync(VideoView player, VideoView peer)
    {
        await WaitForFramesAsync(peer);
        long before = player.PresentationDiagnostics.FramesDelivered;
        await WaitForFramesAsync(peer);
        if (player.PresentationDiagnostics.FramesDelivered != before)
            throw new InvalidOperationException("Hidden or zero-sized player continued delivering frames.");
    }

    /// <summary>
    ///     <para>仅在控件和引擎均无共享或回读目标、令牌与子窗口时确认排空。</para>
    ///     <para>Confirms both sides released shared and readback targets, tokens and child surfaces.</para>
    /// </summary>
    private static bool IsDrained(VideoView player, VulkanRenderEngine engine) =>
        player.Engine is null &&
        !player.IsCompositionAttached &&
        player.SharedFramesHeld == 0 &&
        player.SharedSlotCount == 0 &&
        player.DirectSurfaceHwnd == 0 &&
        !engine.IsSharedTargetAttached &&
        !engine.IsReadbackTargetAttached;

    /// <summary>
    ///     <para>先等待布局和目标像素尺寸一致，再按本次附着的新增交付计数。</para>
    ///     <para>Waits for the layout and target to agree before counting fresh deliveries on this attachment.</para>
    /// </summary>
    private async Task WaitForFramesAsync(VideoView player, long previousGeneration = -1)
    {
        await Task.Delay(24);
        await WaitUntilAsync(player, () =>
        {
            var current = player.PresentationDiagnostics;
            return player.IsCompositionAttached &&
                   current.Generation > previousGeneration &&
                   current.PixelWidth == Math.Round(player.Bounds.Width * _window.RenderScaling) &&
                   current.PixelHeight == Math.Round(player.Bounds.Height * _window.RenderScaling);
        }, "attachment");
        var start = player.PresentationDiagnostics;
        await WaitUntilAsync(player, () => player.PresentationDiagnostics.FramesDelivered - start.FramesDelivered >= 3, "delivery");
        var end = player.PresentationDiagnostics;
        if (start.Generation != end.Generation ||
            end.PixelWidth != Math.Round(player.Bounds.Width * _window.RenderScaling) ||
            end.PixelHeight != Math.Round(player.Bounds.Height * _window.RenderScaling) ||
            end.RequestedMode != VideoPresentationMode.SharedComposition ||
            end.Path is not (VideoPresentationPath.GpuShared or VideoPresentationPath.CpuReadback) ||
            player.DirectSurfaceHwnd != 0 ||
            player.Children.OfType<NativeControlHost>().Any() ||
            player.LastPresentationError is not null)
            throw new InvalidOperationException($"Unexpected composition state from generation {start.Generation} " +
                                                $"at {start.PixelWidth}x{start.PixelHeight}: {end}");
    }

    /// <summary>
    ///     <para>异步等待自检条件，超时时附上呈现诊断。</para>
    ///     <para>Waits asynchronously for a check and reports presentation diagnostics on timeout.</para>
    /// </summary>
    private static async Task WaitUntilAsync(VideoView player, Func<bool> ready, string phase)
    {
        long start = Stopwatch.GetTimestamp();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start) > CompositionTimeout)
                throw new TimeoutException($"{phase}: {player.PresentationDiagnostics}");
            await Task.Delay(16);
        }
    }

    /// <summary>
    ///     <para>读取屏幕中的四色和八位帧号，允许合成器异步提交最近一帧。</para>
    ///     <para>Reads colors and the eight-bit frame number from screen, allowing asynchronous compositor delivery.</para>
    /// </summary>
    private async Task VerifyPictureAsync(CompositionScene scene, bool swapRedBlue = false)
    {
        int marker = 0;
        float error = 0;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(32);
            var image = Capture(Region(scene.Player));
            marker = 0;
            error = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                var sample = Sample5x5AverageRgb(image, (104 + bit * 16) * image.Width / 320, image.Height / 6);
                if (sample.X > 127) marker |= 1 << bit;
            }
            for (int row = 0; row < 2; row++)
            {
                for (int column = 0; column < 2; column++)
                {
                    var rgb = SyntheticTestBench.GetPatternColor(column ^ (scene.ClickCount & 1), row, 2, 2);
                    var sample = Sample5x5AverageRgb(image, (1 + column * 2) * image.Width / 4, (1 + row * 2) * image.Height / 4);
                    var expected = swapRedBlue ? new Vector3(rgb.B, rgb.G, rgb.R) : new Vector3(rgb.R, rgb.G, rgb.B);
                    var diff = Vector3.Abs(sample - expected * 255);
                    error = Math.Max(error, Math.Max(diff.X, Math.Max(diff.Y, diff.Z)));
                }
            }
            if (marker == (scene.FrameNumber & 255) && error <= SmpteBarTolerance) return;
        }
        throw new InvalidOperationException($"Frame expected={scene.FrameNumber & 255}, actual={marker}, maxColorError={error:F1}.");
    }

    /// <summary>
    ///     <para>将布局边界换算为物理像素。</para>
    ///     <para>Converts layout bounds to physical pixels.</para>
    /// </summary>
    private static PixelRect Region(Control control) =>
        new(control.PointToScreen(default), control.PointToScreen(new Point(control.Bounds.Width, control.Bounds.Height)));

    /// <summary>
    ///     <para>仅在目标屏内部进行像素取证。</para>
    ///     <para>Captures evidence only inside the selected display.</para>
    /// </summary>
    private CapturedImage Capture(PixelRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0 || !GetSelfTestScreen().Bounds.Contains(rect))
            throw new InvalidOperationException($"Invalid composition capture: {rect}");
        return ScreenCapture.CaptureRegion(rect.X, rect.Y, rect.Width, rect.Height);
    }
}
