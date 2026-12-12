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
    ///     <para>在同一窗口内比较默认路径和禁用共享的兼容路径。</para>
    ///     <para>Compares default and forced compatibility paths in a single window.</para>
    /// </summary>
    private async Task VerifyCompositionPagesAsync()
    {
        SetWindowSizeSafe(1200, 680);
        var host = new Grid();
        _window.Content = host;
        var scene = new CompositionScene
        {
            Width = 640, Height = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var peer = new CompositionScene
        {
            Width = 480, Height = 270,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };
        var engine = new VulkanRenderEngine();
        var second = new VulkanRenderEngine();
        try
        {
            engine.Initialize();
            second.Initialize();
            if (OperatingSystem.IsWindows()) await VerifyRejectedFirstFrameResizeAsync(host);
            bool expectShared = Program.SelfTestBackend is null or Win32RenderingMode.AngleEgl;
            if (expectShared)
                await VerifyFallbackInvalidationAsync(host, peer);
            else
                RecordSkip("M7_AutomaticFallbackRecovery", $"No GPU sharing on {Program.SelfTestBackend}.");

            scene.Advance(engine);
            peer.Advance(second);
            scene.Player.Engine = engine;
            peer.Player.Engine = second;
            host.Children.Add(scene);
            host.Children.Add(peer);
            await WaitForFramesAsync(scene.Player);
            await WaitForFramesAsync(peer.Player);
            var screen = GetSelfTestScreen();
            var actual = scene.Player.PresentationDiagnostics;
            bool correctPath = expectShared ? actual.Path == VideoPresentationPath.GpuShared :
                               actual.Path == VideoPresentationPath.CpuReadback && !string.IsNullOrEmpty(actual.FallbackReason);
            RecordResult("M7_DefaultComposition", correctPath && !_window.ShowActivated && !_window.IsActive,
                         $"host={Program.SelfTestBackend?.ToString() ?? "default"}, screen={screen.Bounds}, scale={screen.Scaling}, " +
                         $"active={_window.IsActive}, showActivated={_window.ShowActivated}, {actual}");

            await VerifyPathAsync("Default", scene, engine);
            if (actual.Path == VideoPresentationPath.GpuShared)
            {
                await VerifySlotExhaustionAsync(scene.Player);
                await VerifyFrameRecoveryAsync(scene, engine, VideoPresentationPath.GpuShared);
                await VerifyRejectedFrameHandoffAsync("Shared", scene, engine);
            }
            else
            {
                RecordSkip("M7_SharedSlotExhaustion", $"No shared slots on {actual.Path}.");
                RecordSkip("M7_SharedFrameRecovery", $"No shared slots on {actual.Path}.");
            }

            await VerifyLifecycleAsync(host, scene, peer, engine, second, "Default");
            long generation = scene.Player.PresentationDiagnostics.Generation;
            scene.Player.ForceCompatibility = true;
            await WaitForFramesAsync(scene.Player, generation);
            var fallback = scene.Player.PresentationDiagnostics;
            RecordResult("M7_DisabledSharing", fallback.Path == VideoPresentationPath.CpuReadback &&
                         !string.IsNullOrEmpty(fallback.FallbackReason) && !engine.IsSharedTargetAttached, fallback.ToString());
            await VerifyPathAsync("Compatibility", scene, engine);
            await VerifyFrameRecoveryAsync(scene, engine, VideoPresentationPath.CpuReadback);
            await VerifyRejectedFrameHandoffAsync("Readback", scene, engine);
            await VerifySlowReadbackResizeAsync(scene, engine);
            await VerifyLifecycleAsync(host, scene, peer, engine, second, "Compatibility");

            var baseline = scene.Player.PresentationDiagnostics;
            scene.Player.ForceCompatibility = false;
            await WaitForFramesAsync(scene.Player, baseline.Generation);
            await VerifyPictureAsync(scene);
            var restored = scene.Player.PresentationDiagnostics;
            long delivered = restored.FramesDelivered - baseline.FramesDelivered;
            long bytes = restored.ReadbackBytes - baseline.ReadbackBytes;
            bool shared = restored.Path == VideoPresentationPath.GpuShared;
            bool resumed = restored.Generation == baseline.Generation + 1 &&
                           restored.Path == actual.Path &&
                           delivered >= 3 &&
                           bytes == (shared ? 0 : delivered * restored.PixelWidth * restored.PixelHeight * 4) &&
                           scene.TryClick();
            string evidence = $"delivered={delivered}, readbackDelta={bytes} B, {restored}";
            RecordResult("M7_DefaultPathRestored", resumed, evidence);
            if (actual.Path == VideoPresentationPath.GpuShared)
                RecordResult("M7_SharingRestored", resumed && shared && engine.IsSharedTargetAttached, evidence);
            else
                RecordSkip("M7_SharingRestored", $"Initial path was {actual.Path}: {actual.FallbackReason}");
        }
        finally
        {
            // 两个控件可能刚交换引擎。任一排空未确认时，两个引擎都不能提前销毁。
            await Task.WhenAll(scene.Player.BeginShutdownDrain(), peer.Player.BeginShutdownDrain()).WaitAsync(CompositionTimeout);
            bool released = IsDrained(scene.Player, engine) && IsDrained(peer.Player, second);
            string readbackTargets = $"{engine.IsReadbackTargetAttached}/{second.IsReadbackTargetAttached}";
            if (released)
            {
                engine.Dispose();
                second.Dispose();
            }
            var a = engine.Diagnostics;
            var b = second.Diagnostics;
            bool clean = a.ValidationErrorCount + b.ValidationErrorCount == 0 &&
                         a.ValidationWarningCount + b.ValidationWarningCount == 0;
#if DEBUG
            clean &= a.ValidationEnabled && b.ValidationEnabled;
#endif
            var handles = D3D11TextureSharing.HandleCounts;
            bool balanced = handles.Created == handles.Closed && handles.Failed == 0;
            RecordResult("M7_DrainAndValidation", released && clean && balanced,
                         $"drained={released}, readbackBeforeDispose={readbackTargets}, " +
                         $"sharedNT(created/closed/failed)={handles.Created}/{handles.Closed}/{handles.Failed}, " +
                         $"validationEnabled={a.ValidationEnabled}/{b.ValidationEnabled}, " +
                         $"errors={a.ValidationErrorCount}/{b.ValidationErrorCount}, warnings={a.ValidationWarningCount}/{b.ValidationWarningCount}");
        }
    }

    /// <summary>
    ///     <para>仅首次探测报告共享能力不足，验证自动回读后无需重挂即可重新协商共享。</para>
    ///     <para>Rejects the first sharing probe and verifies renegotiation after automatic readback without reattaching the view.</para>
    /// </summary>
    private async Task VerifyFallbackInvalidationAsync(Grid host, CompositionScene scene)
    {
        int probes = 0;
        var engine = new VulkanRenderEngine(() => ++probes > 1);
        var player = scene.Player;
        try
        {
            engine.Initialize();
            scene.Advance(engine);
            player.Engine = engine;
            host.Children.Add(scene);
            await WaitForFramesAsync(player);
            await VerifyPictureAsync(scene);
            var fallback = player.PresentationDiagnostics;
            if (probes != 1 ||
                fallback.Path != VideoPresentationPath.CpuReadback ||
                string.IsNullOrEmpty(fallback.FallbackReason) ||
                fallback.ReadbackBytes == 0 ||
                !engine.IsReadbackTargetAttached)
                throw new InvalidOperationException($"Expected automatic readback: probes={probes}, {fallback}");

            player.SimulateContextLoss();
            player.RenderSingleFrame();
            string? reason = player.LastPresentationError;
            await WaitForFramesAsync(player, fallback.Generation);
            await VerifyPictureAsync(scene);
            var restored = player.PresentationDiagnostics;
            bool passed = probes == 2 &&
                          !string.IsNullOrEmpty(reason) &&
                          restored.Generation == fallback.Generation + 1 &&
                          restored.Path == VideoPresentationPath.GpuShared &&
                          restored.FallbackReason is null &&
                          restored.ReadbackBytes == fallback.ReadbackBytes &&
                          engine.IsSharedTargetAttached &&
                          !engine.IsReadbackTargetAttached &&
                          scene.TryClick();
            RecordResult("M7_AutomaticFallbackRecovery", passed,
                         $"probes={probes}, reason={reason}, path={fallback.Path}→{restored.Path}, " +
                         $"generation={fallback.Generation}→{restored.Generation}, readback={fallback.ReadbackBytes}→{restored.ReadbackBytes} B");
        }
        finally
        {
            await player.DetachEngineAsync().WaitAsync(CompositionTimeout);
            host.Children.Remove(scene);
            if (!IsDrained(player, engine)) throw new InvalidOperationException("Fallback recovery failed to drain.");
            engine.Dispose();
            var diagnostics = engine.Diagnostics;
            if (diagnostics.ValidationErrorCount != 0 || diagnostics.ValidationWarningCount != 0)
                throw new InvalidOperationException($"Automatic fallback validation failure: {diagnostics}");
        }
    }

    /// <summary>
    ///     <para>验证像素帧号、输入、裁剪、透明度、模拟上下文丢失和稳态成本。</para>
    ///     <para>Checks pixel frame numbers, input, clipping, opacity, simulated context loss and steady costs.</para>
    /// </summary>
    private async Task VerifyPathAsync(string name, CompositionScene scene, VulkanRenderEngine engine)
    {
        var player = scene.Player;
        var initial = player.PresentationDiagnostics;
        await VerifyPictureAsync(scene);
        bool hit = scene.TryClick();
        scene.Advance(engine);
        await VerifyPictureAsync(scene);
        RecordResult($"M7_{name}_ColorsAndInput", hit,
                     $"path={initial.Path}, frame={scene.FrameNumber}, clicks={scene.ClickCount}, four patches and frame bits matched");

        PixelRect bar = Region(scene.Toolbar);
        scene.Toolbar.IsVisible = false;
        await WaitForFramesAsync(player);
        var off = Capture(bar);
        scene.Toolbar.IsVisible = true;
        await WaitForFramesAsync(player);
        if (Region(scene.Toolbar) != bar) throw new InvalidOperationException("Toolbar moved between captures.");
        var blend = MeasureAlphaBlend(Capture(bar), off, new StringBuilder());
        RecordResult($"M7_{name}_Alpha", blend.Sampled >= 64 && blend.ViolatingRatio <= M6AlphaBlendViolationRatio,
                     $"alpha=0xB3, {blend}");

        var badge = Capture(Region(scene.Badge));
        int inset = (int)Math.Round(M6CornerInsetPixels * _window.RenderScaling);
        var center = Sample5x5AverageRgb(badge, badge.Width / 2, badge.Height / 2);
        double delta = double.MaxValue;
        int clipped = 0;
        foreach (int x in new[] { inset, badge.Width - 1 - inset })
            foreach (int y in new[] { inset, badge.Height - 1 - inset })
                clipped += MeasureCornerDelta(badge, x, y, center, ref delta);
        double spread = MeasureRegionChannelSpread(badge, badge.Width / 2, badge.Height / 2, badge.Height / 12,
                                                   M6ClipFillSpreadTolerance, out _);
        RecordResult($"M7_{name}_RoundedClip", clipped == 4 && spread <= M6ClipFillSpreadTolerance,
                     $"clipped={clipped}/4, minDelta={delta:F2}, spread={spread:F2}");

        await VerifyContextRecoveryAsync(name, scene, engine);

        await WaitUntilAsync(player, () => player.SteadyStateFrames > 0, "warmup");
        var before = player.PresentationDiagnostics;
        var transfers = engine.TransferCounts;
        int start = player.SteadyStateFrames;
        long uiBytes = GC.GetAllocatedBytesForCurrentThread();
        long timestamp = Stopwatch.GetTimestamp();
        while (player.PresentationDiagnostics.FramesDelivered - before.FramesDelivered < SteadyStateTargetFrames ||
               player.SteadyStateFrames - start < SteadyStateTargetFrames)
        {
            if (Stopwatch.GetElapsedTime(timestamp) > CompositionTimeout)
                throw new TimeoutException($"Steady delivery stalled: {player.PresentationDiagnostics}");
            scene.Advance(engine);
            await Task.Delay(16);
        }
        var elapsed = Stopwatch.GetElapsedTime(timestamp);
        uiBytes = GC.GetAllocatedBytesForCurrentThread() - uiBytes;
        var after = player.PresentationDiagnostics;
        long delivered = after.FramesDelivered - before.FramesDelivered;
        long bytes = after.ReadbackBytes - before.ReadbackBytes;
        long expectedBytes = after.Path == VideoPresentationPath.GpuShared ? 0 : delivered * after.PixelWidth * after.PixelHeight * 4;
        var totals = engine.TransferCounts;
        long submitted = totals.Submitted - transfers.Submitted;
        long uploads = totals.Uploads - transfers.Uploads;
        long copies = totals.Readbacks - transfers.Readbacks;
        long cpuFrames = totals.Delivered - transfers.Delivered;
        bool readback = after.Path == VideoPresentationPath.CpuReadback;
        // 测试源为三平面 YUV。重复渲染同一源帧时允许跳过已上传的帧槽。
        bool passed = before.Generation == after.Generation &&
                      after.Path == initial.Path &&
                      player.MaxAllocatedBytesSteadyState == 0 &&
                      submitted == player.SteadyStateFrames - start &&
                      uploads > 0 && uploads % 3 == 0 && uploads <= submitted * 3 &&
                      copies == (readback ? submitted : 0) &&
                      cpuFrames == (readback ? delivered : 0) &&
                      (after.Path != VideoPresentationPath.CpuReadback || after.LastReadbackLatency > TimeSpan.Zero) &&
                      bytes == expectedBytes;
        RecordResult($"M7_{name}_Steady", passed,
                     $"path={after.Path}, frames={delivered}, interval={elapsed.TotalMilliseconds / delivered:F3} ms/frame, " +
                     $"engineMax={player.MaxAllocatedBytesSteadyState} B/frame, UIIncludingHarness={uiBytes / (double)delivered:F1} B/frame, " +
                     $"update={after.UpdateAllocations - before.UpdateAllocations} B, readback={bytes} B, lastLatency={after.LastReadbackLatency}, " +
                     $"submitted={submitted}, bufferToImageCopies={uploads}, imageToBufferCopies={copies}, " +
                     $"cpuDeliveries={cpuFrames} (video frame commands only, excludes compositor)");
        await VerifyPictureAsync(scene);
    }

    /// <summary>
    ///     <para>用非默认画质和交换红蓝的 MAIN 脚本检查重挂前后的同一帧。</para>
    ///     <para>Checks the same frame before and after reattachment using nondefault options and a red-blue swap MAIN hook.</para>
    /// </summary>
    private async Task VerifyContextRecoveryAsync(string name, CompositionScene scene, VulkanRenderEngine engine)
    {
        const string source = """
            //!HOOK MAIN
            //!BIND HOOKED
            vec4 hook() { return HOOKED_texOff(0).bgra; }
            """;
        var player = scene.Player;
        var initial = player.PresentationDiagnostics;
        var original = engine.RenderOptions;
        var options = original with { ScalingFilter = ScalingFilter.Bilinear, DitherEnabled = false };
        try
        {
            engine.RenderOptions = options;
            player.SetHookShaders([MpvHookParser.Parse("Composition recovery", source)]);
            int hooks = engine.HookShaderGeneration;
            await WaitForFramesAsync(player);
            if (player.PresentationDiagnostics.Generation != initial.Generation ||
                engine.RenderOptions != options ||
                engine.HookShaderCount != 1)
                throw new InvalidOperationException($"Unexpected state before context loss: {player.PresentationDiagnostics}");
            string? error = engine.Diagnostics.LastError;
            bool missing = engine.HookGraphBuildFailed &&
                           !engine.IsMainHookActive &&
                           error?.Contains("无法加载 shaderc", StringComparison.Ordinal) == true;
            bool active = engine.IsMainHookActive && !engine.HookGraphBuildFailed;
            await VerifyPictureAsync(scene, swapRedBlue: !missing);

            player.SimulateContextLoss();
            player.RenderSingleFrame();
            string? reason = player.LastPresentationError;
            await WaitForFramesAsync(player, initial.Generation);
            // 不重新提交帧、画质或脚本，验证旧帧号及脚本改变过的像素。
            await VerifyPictureAsync(scene, swapRedBlue: !missing);
            var restored = player.PresentationDiagnostics;
            bool recovered = restored.Path == initial.Path &&
                             !string.IsNullOrEmpty(reason) &&
                             options != VideoRenderOptions.Default &&
                             engine.RenderOptions == options &&
                             hooks > 0 &&
                             engine.HookShaderGeneration == hooks &&
                             engine.HookShaderCount == 1 &&
                             scene.TryClick();
            RecordResult($"M7_{name}_ContextRecovery", recovered,
                         $"reason={reason}, generation={initial.Generation}→{restored.Generation}, frame={scene.FrameNumber}, " +
                         $"filter={engine.RenderOptions.ScalingFilter}, dither={engine.RenderOptions.DitherEnabled}, " +
                         $"hookGeneration={hooks}→{engine.HookShaderGeneration}");
            if (missing)
            {
                bool fallback = engine.HookGraphBuildFailed &&
                                !engine.IsMainHookActive &&
                                engine.Diagnostics.LastError == error;
                RecordResult($"M7_{name}_ShadercFallback", fallback, error!);
                RecordSkip($"M7_{name}_HookRecovery", error!);
            }
            else
            {
                RecordResult($"M7_{name}_HookRecovery", active && engine.IsMainHookActive && !engine.HookGraphBuildFailed,
                             $"MAIN={active}→{engine.IsMainHookActive}, red/blue swap and frame bits matched before and after recovery");
            }
        }
        finally
        {
            player.SetHookShaders([]);
            engine.RenderOptions = original;
        }
        scene.Advance(engine);
        await WaitForFramesAsync(player);
        await VerifyPictureAsync(scene);
    }

    /// <summary>
    ///     <para>在共享和回读目标上单步提交超宽 NV12 和合法 P010，确认下一拍仍可提交且彩条实际交付。</para>
    ///     <para>Steps through oversized NV12 and valid P010 on both targets, checking next-tick submission and visible bars.</para>
    /// </summary>
    private async Task VerifyFrameRecoveryAsync(CompositionScene scene, VulkanRenderEngine engine, VideoPresentationPath path)
    {
        var player = scene.Player;
        var before = player.PresentationDiagnostics;
        bool shared = path == VideoPresentationPath.GpuShared;
        if (before.Path != path || engine.Diagnostics.LastError is not null)
            throw new InvalidOperationException($"Expected healthy {path} before invalid frame: {before}, {engine.Diagnostics.LastError}");

        player.SetRenderPaused(true);
        try
        {
            // 共享目标仍由同一控件独占。先等此前的消费者全部完成，以免将旧回调误计为新帧。
            if (shared)
                await WaitUntilAsync(player, () => player.SharedFramesDelivered == engine.SharedFrameCount, "shared consumers");

            int submitted = player.SteadyStateFrames;
            SandboxFrameSource.SubmitOversizedNv12(engine);
            // 上一帧可能仍在 GPU 上。直到槽位可用并实际尝试超宽帧，才开始核算恢复的节拍。
            await WaitUntilAsync(player, () =>
            {
                player.RenderSingleFrame();
                return engine.Diagnostics.LastError is not null || player.LastPresentationError is not null;
            }, "oversized NV12 rejection");
            string? error = engine.Diagnostics.LastError;
            var rejected = player.PresentationDiagnostics;
            if (error?.Contains("超过设备上限", StringComparison.Ordinal) != true ||
                player.LastPresentationError is not null ||
                !(shared ? engine.IsSharedTargetAttached : engine.IsReadbackTargetAttached) ||
                rejected.Path != before.Path ||
                rejected.Generation != before.Generation ||
                player.SteadyStateFrames != submitted)
                throw new InvalidOperationException($"Unexpected invalid-frame state: {rejected}, {error}");

            long skipped = player.SharedFramesSkipped;
            if (shared)
            {
                for (int tick = 0; tick < 32; tick++)
                {
                    await Task.Delay(16);
                    player.RenderSingleFrame();
                    // 每次重建失败都会生成新的含尺寸错误文本，原引用应保持不变。
                    if (!ReferenceEquals(error, engine.Diagnostics.LastError) ||
                        !engine.IsSharedTargetAttached ||
                        player.PresentationDiagnostics != rejected ||
                        player.SharedFramesSkipped != skipped + tick + 1)
                        throw new InvalidOperationException($"Repeated rejection or lost target on tick {tick + 1}: {player.PresentationDiagnostics}");
                }
            }

            SubmitRecoveryBars(engine);
            player.RenderSingleFrame();
            if (player.SteadyStateFrames != submitted + 1 ||
                engine.Diagnostics.LastError is not null ||
                (!shared && player.PresentationDiagnostics.FramesDelivered != rejected.FramesDelivered))
                throw new InvalidOperationException($"P010 was not submitted on the next tick: {player.PresentationDiagnostics}, {engine.Diagnostics.LastError}");

            await WaitUntilAsync(player, () =>
            {
                // 共享由异步回调交付；仅回读需要另一个节拍取回像素。
                if (!shared) player.RenderSingleFrame();
                return player.PresentationDiagnostics.FramesDelivered > rejected.FramesDelivered;
            }, "P010 delivery");
            int diff = await MeasureRecoveryBarsAsync(player);
            var after = player.PresentationDiagnostics;
            bool recovered = after.Generation == before.Generation &&
                             after.Path == before.Path &&
                             after.FramesDelivered == rejected.FramesDelivered + 1 &&
                             (shared ? engine.IsSharedTargetAttached && after.ReadbackBytes == before.ReadbackBytes :
                              engine.IsReadbackTargetAttached) &&
                             engine.Diagnostics.LastError is null &&
                             player.LastPresentationError is null &&
                             diff <= SmpteBarTolerance;
            RecordResult(shared ? "M7_SharedFrameRecovery" : "M7_ReadbackFrameRecovery", recovered,
                         $"NV12 rejected={error}, skippedAfterRejection={player.SharedFramesSkipped - skipped}, " +
                         $"next tick submitted P010, generation={before.Generation}→{after.Generation}, " +
                         $"delivered={rejected.FramesDelivered}→{after.FramesDelivered}, allBarsMaxDiff={diff}");
        }
        finally
        {
            player.SetRenderPaused(false);
        }
        scene.Advance(engine);
        await WaitForFramesAsync(player);
        await VerifyPictureAsync(scene);
    }

    /// <summary>
    ///     <para>占满槽位至少 30 个节拍，验证释放后同一世代继续交付。</para>
    ///     <para>Holds all slots for at least 30 ticks and verifies delivery resumes on the same generation.</para>
    /// </summary>
    private async Task VerifySlotExhaustionAsync(VideoView player)
    {
        int slots = player.SharedSlotCount;
        long generation = player.PresentationDiagnostics.Generation;
        long skipped;
        player.HoldSharedFrames = true;
        try
        {
            await WaitUntilAsync(player, () => player.SharedFramesHeld == slots, "slot exhaustion");
            long start = player.SharedFramesSkipped;
            await WaitUntilAsync(player, () => player.SharedFramesHeld == slots && player.SharedFramesSkipped - start >= 30,
                                 "sustained slot exhaustion");
            skipped = player.SharedFramesSkipped - start;
        }
        finally
        {
            player.HoldSharedFrames = false;
        }

        await WaitForFramesAsync(player);
        var resumed = player.PresentationDiagnostics;
        bool passed = slots > 0 &&
                      player.SharedFramesHeld == 0 &&
                      resumed.Path == VideoPresentationPath.GpuShared &&
                      resumed.Generation == generation;
        RecordResult("M7_SharedSlotExhaustion", passed,
                     $"slots={slots}, skipped={skipped}, heldAfterResume={player.SharedFramesHeld}, " +
                     $"generation={generation}->{resumed.Generation}");
    }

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
