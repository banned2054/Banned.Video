using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    // ===== M6 共享显存合成呈现验收状态 =====
    private bool _m6SharedSupported;
    private (long Presented, VideoRenderOptions Options, int HookGeneration) _m6BeforeSwitch;
    private long _m6DeliveredAtChange;

    private PixelSize _m6ExtentBeforeResize;
    private (PixelSize Extent, long Delivered) _m6Resized;
    private long _m6PresentedBeforeReturn;
    private CapturedImage? _m6OverlayOffCapture;
    private PixelRect _m6OverlayRect;

    // ===== M6 共享显存合成呈现验收 =====

    // 共享模式没有 Swapchain，呈现帧计数不增长，因此门控一律改用合成器已交付的共享帧数。
    private const int M6MinSharedFrames = 3;
    private const int M6MinSteadyFrames = 80;
    private const string M6UnsupportedSkipReason = "device does not support D3D11 NT handle + KeyedMutex, so shared composition is skipped";
    private const string M6SharedResizeCheck = "M6_SharedResize";
    private const string M6SharedWindowCloseCheck = "M6_SharedWindowClose";

    // 叠层取证：控制栏与视频同列上部的通道差下限（8-bit 码值），足以区分半透明混合与纯视频内容。
    private const int M6OverlayMinChannelDelta = 6;

    // 圆角取证：四角取样点距角点的逻辑像素间距（换算为物理像素后使用）。
    // 半径 R 的圆角在角点对角线方向上的边界位于距角点 R·(1 − 1/√2) ≈ 0.293R 处：24 逻辑单位圆角对应约 7 逻辑像素，
    // 取 4 逻辑像素保证 5×5 取样窗口整体落在被裁掉的区域，因此四角读数必然不同于容器填充色。
    private const int M6CornerInsetPixels = 4;

    // 中心纯色区域允许的通道互差上限（8-bit 码值），用于区分纯色填充与四角透出的视频内容。
    private const double M6ClipFillSpreadTolerance = 6.0;

    // 控制栏的源色与不透明度，必须与 CompositionOverlay.axaml 中 Background="#B3121A22" 保持一致。
    // 该字符串按 #AARRGGBB 解析：A=0xB3、R=0x12、G=0x1A、B=0x22。
    // 混合判据按这组值计算期望像素，因此把控制栏改成完全不透明会让实测明显偏离期望。
    private const byte   M6OverlayBarSourceR     = 0x12;
    private const byte   M6OverlayBarSourceG     = 0x1A;
    private const byte   M6OverlayBarSourceB     = 0x22;
    private const double M6OverlayBarSourceAlpha = 0xB3 / 255.0;

    // 单点允许的最大混合偏差（8-bit 码值）：容纳 8-bit 量化、sRGB 混合与合成器舍入。
    private const int M6AlphaBlendTolerance = 10;

    // 允许超差采样点占全部已覆盖采样点的比例上限。
    private const double M6AlphaBlendViolationRatio = 0.02;

    // 诊断时留档的采样点数量上限。
    private const int DiagnosticSampleCount = 12;

    // 纯背景取样带的高度（物理像素）：控制栏 52 逻辑单位高，两条带分别贴上下边缘。
    private const int BandHeight = 4;

    // 叠层取证前等待的拍数：等合成器把带叠层的视觉树提交上屏。
    private const int M6OverlayCaptureSettleTicks = 8;

    // 通道序取证：SMPTE 红条索引 5、蓝条索引 6；容差与既有彩条判据一致。
    private const int SmpteRedBarIndex  = 5;
    private const int SmpteBlueBarIndex = 6;
    private const int SmpteBarTolerance = 12;

    // 主导通道判据的余量：红条 R 通道须比另外两个通道至少高这么多码值，蓝条同理。
    private const double SmpteDominanceMargin = 20.0;

    private const int M6ChannelCaptureSettleTicks = 10;

    private void AppendM6Steps()
    {
        // M6 的第一批取证都在共享模式下进行，而共享目标在切换图案时会 resize。为了让通道序取证有稳定的彩条来源，
        // 先在直出模式下把场景恢复为 SMPTE，再进入共享模式，后续各行就不再切换图案。
        _steps.Add(new TestStep("M6SceneRestore", M4CaptureWaitTicks, RestoreM6Scene, () => { }, ScenePresented));

        _steps.Add(new TestStep("M6_SharedTextureSupportProbe", 0, () => { }, VerifyM6SharedTextureSupport));
        _steps.Add(new TestStep("M6_SharedCompositionAttach", 6, SetupM6SharedCompositionAttach, VerifyM6SharedCompositionAttach,
                                M6SharedFramesReady));
        _steps.Add(new TestStep("M6_SharedZeroAllocSteady", 0, SetupM6SharedZeroAlloc, VerifyM6SharedZeroAlloc,
                                () => !_m6SharedSupported || ReadSharedSteadySample().Ready));

        // 不产生报告行的取基准步骤：叠层显示后先等一拍让布局落定，再记下控制栏屏幕矩形（隐藏后 Bounds 归零），
        // 随后隐藏叠层并等若干拍，使基准图确实是不含叠层的视频内容。
        _steps.Add(new TestStep("M6OverlayRect", 2, SetupM6OverlayRect, TakeM6OverlayRect, M6SharedFramesReady));
        _steps.Add(new TestStep("M6OverlayBaseline", M6OverlayCaptureSettleTicks, () => _window.SetOverlayVisible(false), CaptureM6OverlayBaseline,
                                M6SharedFramesReady));

        _steps.Add(new TestStep("M6_SharedOverlayAlphaBlend", M6OverlayCaptureSettleTicks, SetupM6OverlayAlphaBlend, VerifyM6OverlayAlphaBlend,
                                M6FramesAfterChange));
        _steps.Add(new TestStep("M6_SharedRoundedClipCorners", M6OverlayCaptureSettleTicks, SetupM6RoundedClip, VerifyM6RoundedClipCorners,
                                M6FramesAfterChange));
        _steps.Add(new TestStep("M6_SharedTextureChannelOrder", M6ChannelCaptureSettleTicks, SetupM6ChannelOrder, VerifyM6ChannelOrder,
                                M6FramesAfterChange));
        _steps.Add(new TestStep(M6SharedResizeCheck, 0, SetupM6SharedResize, VerifyM6SharedResize, M6SharedResizeReady));
        _steps.Add(new TestStep("M6_SharedValidationLayer", 0, () => { }, VerifyM6SharedValidationLayer, M6FramesAfterChange));
        _steps.Add(new TestStep("M6_ReturnToDirectSwapchain", 6, SetupM6ReturnToDirect, VerifyM6ReturnToDirect, M6DirectFramesReady));
    }

    // 把场景恢复为 SMPTE 彩条：通道序取证依赖红条与蓝条的已知真值。
    private void RestoreM6Scene()
    {
        _window.SetOverlayVisible(false);
        _window.SetClipScenario(false);
        _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.Yuv420P10Le, ColorMatrix.Bt709, ColorRange.Limited,
                                   ScalingFilter.CatmullRom, false, SandboxHdrOptions.Default, null, SandboxQualityOptions.Default, null);
        _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
    }

    private void SetupM6SharedCompositionAttach()
    {
        if (!_m6SharedSupported) return;

        VulkanRenderEngine engine = _window.Engine;
        _m6BeforeSwitch = (engine.PresentedFrameCount, engine.RenderOptions, engine.HookShaderGeneration);
        _window.ApplyPresentationMode(VideoPresentationMode.SharedComposition);
    }

    private void VerifyM6SharedTextureSupport()
    {
        const string resultName = "M6_SharedTextureSupportProbe";
        try
        {
            _m6SharedSupported = _window.Engine.IsSharedTextureSupported(SharedTextureHandleKind.D3D11NtHandle,
                                                                         SharedTextureSyncKind.Win32KeyedMutex);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"{exception.GetType().Name}: {exception.Message}");
            RequestClose();
            return;
        }

        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        RecordResult(resultName, true,
                     string.Format(CultureInfo.InvariantCulture,
                                   "handle={0}, sync={1}, engineInitialized={2}",
                                   SharedTextureHandleKind.D3D11NtHandle,
                                   SharedTextureSyncKind.Win32KeyedMutex,
                                   _window.Engine.IsInitialized));
    }

    private void VerifyM6SharedCompositionAttach()
    {
        const string resultName = "M6_SharedCompositionAttach";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanRenderEngine engine = _window.Engine;
        long delivered = _window.SharedFramesDelivered;
        bool attached = engine.IsSharedTargetAttached;
        bool active   = _window.IsSharedCompositionActive;
        int slotCount = active ? engine.GetSharedTextureSlots().Count : 0;
        string? error = _window.CompositionError;
        bool slotRangeOk = slotCount is >= 2 and <= 4;

        bool passed = active && error is null && delivered >= M6MinSharedFrames && attached && slotRangeOk;
        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "attached={0}, active={1}, delivered={2} (need >= {3}), slots={4} (need in [2, 4]), submitted={5}, presentedBefore={6} presentedAfter={7} (shared mode never presents via swapchain), error={8}",
                                   attached, active, delivered, M6MinSharedFrames, slotCount, engine.SharedFrameCount,
                                   _m6BeforeSwitch.Presented, engine.PresentedFrameCount, error ?? "none"));
    }

    // 预热已完成，切换模式后统计已按 SwitchPresentationMode 清零；这里只恢复自动渲染并让引擎进入共享热路径。
    private void SetupM6SharedZeroAlloc()
    {
        if (!_m6SharedSupported) return;

        _m6DeliveredAtChange = _window.SharedFramesDelivered;
        _window.SetRenderPaused(false);
    }

    /// <summary>
    ///     <para>模式切换重置稳态统计，合成器完成交付的计数独立累加，两者都须覆盖共享采样窗口。</para>
    ///     <para>Mode switches reset steady statistics. Independently counted compositor deliveries must also cover the shared sample window.</para>
    /// </summary>
    private readonly record struct SharedSteadySample(VideoPresentationMode Mode, bool Active, bool Attached, int Frames, long Delivered, string? Error)
    {
        /// <summary>
        ///     <para>共享宿主与引擎仍附着，且有效稳态帧和新增交付均已达标。</para>
        ///     <para>Both endpoints remain attached and enough steady samples and new deliveries have been observed.</para>
        /// </summary>
        internal bool Ready => Mode == VideoPresentationMode.SharedComposition &&
                               Active &&
                               Attached &&
                               Error is null &&
                               Frames >= M6MinSteadyFrames &&
                               Delivered >= M6MinSteadyFrames;
    }

    /// <summary>
    ///     <para>为等待门控和最终判定读取相同的共享取证项。</para>
    ///     <para>Reads the same shared evidence for the readiness gate and final verdict.</para>
    /// </summary>
    private SharedSteadySample ReadSharedSteadySample() =>
        new(_window.CurrentPresentationMode, _window.IsSharedCompositionActive, _window.Engine.IsSharedTargetAttached,
            _window.SteadyStateFrames, _window.SharedFramesDelivered - _m6DeliveredAtChange, _window.CompositionError);

    private void VerifyM6SharedZeroAlloc()
    {
        const string resultName = "M6_SharedZeroAllocSteady";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        SharedSteadySample sample = ReadSharedSteadySample();
        long maxAlloc = _window.MaxAllocatedBytesSteadyState;
        RecordResult(resultName, sample.Ready && maxAlloc == 0,
                     string.Create(CultureInfo.InvariantCulture,
                                   $"maxAlloc={maxAlloc} B (need 0), steadyFrames={sample.Frames} (need >= {M6MinSteadyFrames}), " +
                                   $"lastAlloc={_window.AllocatedBytesLastFrame} B, deliveredSinceStart={sample.Delivered} (need >= {M6MinSteadyFrames}), " +
                                   $"mode={sample.Mode}, active={sample.Active}, targetAttached={sample.Attached}, error={sample.Error ?? "none"}, " +
                                   $"sharedUpdateAlloc={_window.SharedUpdateAllocations} B (diagnostics only, not gated)"));
    }

    // 叠层混合取证第一步：叠层可见时记下控制栏屏幕矩形并打开 50% 进度，随后由下一步隐藏叠层并截取基准图。
    private void SetupM6OverlayRect()
    {
        _m6OverlayOffCapture = null;
        if (!_m6SharedSupported) return;

        _window.SetClipScenario(false);
        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
    }

    private void TakeM6OverlayRect()
    {
        if (!_m6SharedSupported) return;

        _m6OverlayRect = _window.TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height)
            ? new PixelRect(topLeft, new PixelSize(width, height))
            : default;
    }

    private void CaptureM6OverlayBaseline()
    {
        if (!_m6SharedSupported || _m6OverlayRect is not { Width: > 0, Height: > 0 }) return;

        _m6OverlayOffCapture = CaptureRegionSafe(_m6OverlayRect.Position, _m6OverlayRect.Width, _m6OverlayRect.Height);
    }

    // 叠层混合取证第二步：重新打开叠层与 50% 进度，等合成器把叠层提交上屏。
    private void SetupM6OverlayAlphaBlend()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6OverlayAlphaBlend()
    {
        const string resultName = "M6_SharedOverlayAlphaBlend";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (TakeCapture(ref _m6OverlayOffCapture) is not { } offCapture)
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle was unavailable before enabling the overlay");
            return;
        }

        if (!_window.TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle is unavailable after enabling the overlay");
            return;
        }

        if (new PixelRect(topLeft, new PixelSize(width, height)) != _m6OverlayRect)
        {
            RecordResult(resultName, false,
                         string.Format(CultureInfo.InvariantCulture,
                                       "not evaluated: control bar geometry changed between captures (before={0}x{1} at {2},{3}, after={4}x{5} at {6},{7})",
                                       _m6OverlayRect.Width, _m6OverlayRect.Height, _m6OverlayRect.X, _m6OverlayRect.Y,
                                       width, height, topLeft.X, topLeft.Y));
            return;
        }

        CapturedImage onCapture;
        try
        {
            onCapture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 结构判据：控制栏区域的像素必须与"关掉叠层时同一位置的视频内容"存在可测通道差，证明叠层被真实合成而不是 Airspace 遮挡。
        int    sampled  = 0;
        int    changed  = 0;
        double sumDelta = 0.0;
        int    maxDelta = 0;

        for (int y = 0; y < onCapture.Height; y++)
        {
            int rowOffset = y * onCapture.Width * 4;
            for (int x = 0; x < onCapture.Width; x += 3)
            {
                int idx = rowOffset + x * 4;
                int delta = 0;
                for (int c = 0; c < 3; c++)
                    delta = Math.Max(delta, Math.Abs(onCapture.BgraPixels[idx + c] - offCapture.BgraPixels[idx + c]));

                sampled++;
                sumDelta += delta;
                if (delta > maxDelta) maxDelta = delta;
                if (delta >= M6OverlayMinChannelDelta) changed++;
            }
        }

        double changedRatio = sampled > 0 ? changed / (double)sampled : 0.0;
        double meanDelta    = sampled > 0 ? sumDelta / sampled : 0.0;

        // 混合判据：不只要求"像素变了"，而是要求实测值符合 source-over 公式 out = src*a + dst*(1-a)。
        // 底色取控制栏实际使用的不透明 RGB，alpha 取其声明值；凡与公式偏差过大的采样点都计入违规，
        // 因此把控制栏改成完全不透明会让实测值偏离公式而必然测不过。
        var blendDiagnostics = new StringBuilder();
        AlphaBlendCheck blend = MeasureAlphaBlend(onCapture, offCapture, blendDiagnostics);

        bool structural = sampled > 0 && maxDelta >= M6OverlayMinChannelDelta && changedRatio >= 0.5;
        bool blendOk    = blend.Sampled >= 64 && blend.ViolatingRatio <= M6AlphaBlendViolationRatio;
        bool passed     = structural && blendOk && _window.SharedFramesDelivered > _m6DeliveredAtChange;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "bar={0}x{1}, sampled={2}, changedRatio={3:F3} (need >= 0.500), meanDelta={4:F2}, maxDelta={5} (need >= {6}), " +
                                   "blendSamples={7}, blendViolating={8:F4} (need <= {9}), blendMeanErr={10:F2}, blendMaxErr={11}, src=({12},{13},{14}) a={15:F3}, delivered={16}",
                                   width, height, sampled, changedRatio, meanDelta, maxDelta, M6OverlayMinChannelDelta,
                                   blend.Sampled, blend.ViolatingRatio, M6AlphaBlendViolationRatio, blend.MeanError, blend.MaxError,
                                   M6OverlayBarSourceR, M6OverlayBarSourceG, M6OverlayBarSourceB, M6OverlayBarSourceAlpha,
                                   _window.SharedFramesDelivered) + "; samples:" + blendDiagnostics);
    }

    // 逐采样点验证 source-over 混合：按 out = src*a + dst*(1-a) 在 8-bit 码值上比对。
    // 采样范围是预先划定的纯背景带：控制栏上下边缘各一条窄带，横向避开左侧图标与右侧时间文本，
    // 因此这些点只含"纯色底 + 下方视频"，不含文字、滑块与边框，混合公式才有确定期望值。
    private static AlphaBlendCheck MeasureAlphaBlend(CapturedImage onCapture, CapturedImage offCapture, StringBuilder Diagnostics)
    {
        // 上下两条窄带：避开垂直居中的图标/滑块/文本，以及 1 像素边框与圆角。
        int bandOffset = Math.Max(2, onCapture.Height / 8);
        int bandHeight = Math.Min(BandHeight, Math.Max(1, onCapture.Height / 4));

        // 横向留白：左侧播放图标与右侧时间文本分别占据两端。
        int leftEdge  = Math.Max(4, onCapture.Width / 6);
        int rightEdge = onCapture.Width - leftEdge;

        int    samples  = 0;
        int    violating = 0;
        double sumError  = 0.0;
        int    maxError  = 0;

        double alpha  = M6OverlayBarSourceAlpha;
        int[]  source = [M6OverlayBarSourceB, M6OverlayBarSourceG, M6OverlayBarSourceR];

        for (int band = 0; band < 2; band++)
        {
            int bandStart = band == 0 ? bandOffset : onCapture.Height - bandOffset - bandHeight;
            int bandEnd   = Math.Min(bandStart + bandHeight, onCapture.Height);

            for (int y = Math.Max(0, bandStart); y < bandEnd; y++)
            {
                int rowOffset = y * onCapture.Width * 4;

                for (int x = leftEdge; x < rightEdge; x += 3)
                {
                    int idx       = rowOffset + x * 4;
                    int pointError = 0;

                    for (int c = 0; c < 3; c++)
                    {
                        int video    = offCapture.BgraPixels[idx + c];
                        int expected = (int)Math.Round(source[c] * alpha + video * (1.0 - alpha));
                        int actual   = onCapture.BgraPixels[idx + c];
                        int error    = Math.Abs(actual - expected);
                        if (error > pointError) pointError = error;
                        sumError += error;
                    }

                    // 前若干点留档，供诊断判断偏差是系统性偏亮/偏暗还是个别区域异常。
                    if (samples < DiagnosticSampleCount)
                    {
                        Diagnostics.Append(string.Create(CultureInfo.InvariantCulture,
                                                         $" [{x},{y}] off=({offCapture.BgraPixels[idx + 2]},{offCapture.BgraPixels[idx + 1]},{offCapture.BgraPixels[idx]}) " +
                                                         $"on=({onCapture.BgraPixels[idx + 2]},{onCapture.BgraPixels[idx + 1]},{onCapture.BgraPixels[idx]})"));
                    }

                    samples++;
                    if (pointError > M6AlphaBlendTolerance) violating++;
                    if (pointError > maxError) maxError = pointError;
                }
            }
        }

        double violatingRatio = samples > 0 ? violating / (double)samples : 1.0;
        double meanError      = samples > 0 ? sumError / (samples * 3.0) : double.MaxValue;

        return new AlphaBlendCheck(samples, violatingRatio, meanError, maxError);
    }

    private void SetupM6RoundedClip()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(false);
        _window.SetClipScenario(true);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6RoundedClipCorners()
    {
        const string resultName = "M6_SharedRoundedClipCorners";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetOverlayClipScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the rounded clip container rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        int cornerInset = Math.Max(2, (int)Math.Round(M6CornerInsetPixels * (_window.RenderScaling > 0 ? _window.RenderScaling : 1.0)));

        // 相对判据：中心落在圆角内的纯色矩形内，四角落在圆角之外应透出下方视频。
        // 完全不写死绝对色值，只要求四角与中心存在可测通道差（证明四角被裁掉）。
        Vector3 center = Sample5x5AverageRgb(capture, width / 2, height / 2);

        int cornersClipped = 0;
        double minCornerDelta = double.MaxValue;
        cornersClipped += MeasureCornerDelta(capture, cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);

        int half = (int)(Math.Min(width, height) * 0.08);
        double centerSpread = MeasureRegionChannelSpread(capture, width / 2, height / 2, half, M6ClipFillSpreadTolerance,
                                                         out string? diagnostics);

        // 中心必须是稳定的纯色填充（区域通道互差很小），四角必须与中心明显不同；两者同时成立才说明圆角裁剪生效。
        bool centerIsFill = centerSpread <= M6ClipFillSpreadTolerance;

        bool passed = centerIsFill && cornersClipped == 4 && _window.SharedFramesDelivered > _m6DeliveredAtChange;
        string detail = string.Format(CultureInfo.InvariantCulture,
                                      "clip={0}x{1}, radius={2}, center=({3:F0},{4:F0},{5:F0}), centerSpread={6:F2} (need <= {7}), cornersClipped={8}/4, minCornerDelta={9:F1} (need >= {10}), inset={11} px, delivered={12}",
                                      width, height, _window.ClipCornerRadius, center.X, center.Y, center.Z, centerSpread,
                                      M6ClipFillSpreadTolerance, cornersClipped, cornersClipped > 0 ? minCornerDelta : 0.0,
                                      M6OverlayMinChannelDelta, cornerInset, _window.SharedFramesDelivered);

        if (diagnostics is not null) detail += "; " + diagnostics;

        RecordResult(resultName, passed, detail);
    }

    // 角点与中心填充色的最大通道差超过阈值时计为 1（该角被裁掉），同时刷新最小角差供报告记录。
    private static int MeasureCornerDelta(CapturedImage capture, int x, int y, Vector3 center, ref double minDelta)
    {
        Vector3 corner = Sample5x5AverageRgb(capture, x, y);
        double delta = Math.Max(Math.Abs(corner.X - center.X), Math.Max(Math.Abs(corner.Y - center.Y), Math.Abs(corner.Z - center.Z)));
        if (delta < minDelta) minDelta = delta;
        return delta >= M6OverlayMinChannelDelta ? 1 : 0;
    }

    // 通道序取证：关叠层、关 hook，用 SMPTE 彩条的红条与蓝条各自对已知真值取样。
    // 只有共享模式下的红条真的偏红、蓝条真的偏蓝，才能排除视频纹理的 R/B 互换；
    // 随后回切直出再测一次，两种模式对同一真值的一致性构成模式间对照。
    private void SetupM6ChannelOrder()
    {
        if (!_m6SharedSupported) return;

        // 只关叠层与裁剪，不切换测试图：切换图案会在共享模式下触发目标 resize，
        // 而回切直出需要一个已正确重建的交换链，额外 resize 会让该前提变得脆弱。
        // 启动时的默认图案本身就是 SMPTE 彩条，红条与蓝条已经可用。
        _window.SetOverlayVisible(false);
        _window.SetClipScenario(false);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6ChannelOrder()
    {
        const string resultName = "M6_SharedTextureChannelOrder";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the video view screen rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 复用既有 SMPTE 度量：它对全部 7 条彩条逐条比对 CPU 参考色，因此红蓝两条是否落位正确一目了然。
        SmpteMetrics metrics = MeasureSmpte(capture);

        Vector3 redExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteRedBarIndex) * 255f;
        Vector3 blueExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteBlueBarIndex) * 255f;

        (Vector3 redActual, Vector3 blueActual) = SampleSmpteBars(capture, SmpteRedBarIndex, SmpteBlueBarIndex);

        double redError  = MaxChannelError(redActual, redExpected);
        double blueError = MaxChannelError(blueActual, blueExpected);

        // 红蓝互换时这两条会分别命中对方的期望值，因此额外断言"红条的主导通道是 R、蓝条的主导通道是 B"。
        bool redDominant  = redActual.X > redActual.Y + SmpteDominanceMargin && redActual.X > redActual.Z + SmpteDominanceMargin;
        bool blueDominant = blueActual.Z > blueActual.Y + SmpteDominanceMargin && blueActual.Z > blueActual.X + SmpteDominanceMargin;

        bool passed = metrics.MaxBarDiff <= SmpteBarTolerance &&
                      redError <= SmpteBarTolerance && blueError <= SmpteBarTolerance &&
                      redDominant && blueDominant &&
                      _window.SharedFramesDelivered > _m6DeliveredAtChange;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "shared: allBarsMaxDiff={0} (need <= {1}), redExcess=({2:F0},{3:F0},{4:F0}) vs expected ({5:F0},{6:F0},{7:F0}), redErr={8:F1}, " +
                                   "blueSample=({9:F0},{10:F0},{11:F0}) vs expected ({12:F0},{13:F0},{14:F0}), blueErr={15:F1}, " +
                                   "redDominantR={16}, blueDominantB={17}, delivered={18}",
                                   metrics.MaxBarDiff, SmpteBarTolerance,
                                   redActual.X, redActual.Y, redActual.Z, redExpected.X, redExpected.Y, redExpected.Z, redError,
                                   blueActual.X, blueActual.Y, blueActual.Z, blueExpected.X, blueExpected.Y, blueExpected.Z, blueError,
                                   redDominant, blueDominant, _window.SharedFramesDelivered));
    }

    // 共享路径的验证层断言：整个共享附着期间累积的 Error/Warning 必须仍然为零。
    // 该行位于全部共享取证之后，因此覆盖了导入外部图像、提交共享帧与合成器消费的整条路径。
    private void SetupM6SharedResize()
    {
        if (!_m6SharedSupported) return;

        _m6ExtentBeforeResize = _window.VideoViewPixelExtent;
        if (!M6SharedExtentMatches(_m6ExtentBeforeResize, out _))
        {
            _m6ExtentBeforeResize = default;
            return;
        }

        SetWindowSizeSafe(_window.ClientSize.Width - 96, _window.ClientSize.Height);
    }

    private bool M6SharedResizeReady() =>
        !_m6SharedSupported || ObserveM6SharedResize(out _, out _, out _);

    private bool ObserveM6SharedResize(out PixelSize viewExtent, out PixelSize slotExtent, out long delivered)
    {
        viewExtent = _window.VideoViewPixelExtent;
        bool slotsMatch = M6SharedExtentMatches(viewExtent, out slotExtent);
        delivered = 0;
        if (_m6ExtentBeforeResize == default || viewExtent == _m6ExtentBeforeResize || !slotsMatch)
        {
            _m6Resized = default;
            return false;
        }

        long currentDelivered = _window.SharedFramesDelivered;
        if (_m6Resized.Extent != viewExtent)
        {
            // 新纹理只能在旧附件排空后导入；从确认新尺寸起计数可排除旧附件交还的帧。
            _m6Resized = (viewExtent, currentDelivered);
        }

        delivered = currentDelivered - _m6Resized.Delivered;
        return delivered > 0 && _window.CompositionError is null;
    }

    private bool M6SharedExtentMatches(PixelSize viewExtent, out PixelSize slotExtent)
    {
        slotExtent = default;
        if (_window.CurrentPresentationMode != VideoPresentationMode.SharedComposition ||
            !_window.IsSharedCompositionActive)
        {
            return false;
        }

        IReadOnlyList<SharedTextureSlotExport> slots = _window.Engine.GetSharedTextureSlots();
        if (slots.Count == 0) return false;

        slotExtent = new PixelSize(slots[0].PixelWidth, slots[0].PixelHeight);
        if (slotExtent != viewExtent || _window.SharedSlotCount != slots.Count) return false;

        foreach (SharedTextureSlotExport slot in slots)
        {
            if (slot.PixelWidth != viewExtent.Width || slot.PixelHeight != viewExtent.Height) return false;
        }

        return true;
    }

    private void VerifyM6SharedResize()
    {
        if (!_m6SharedSupported)
        {
            RecordSkip(M6SharedResizeCheck, M6UnsupportedSkipReason);
            return;
        }

        bool passed = ObserveM6SharedResize(out PixelSize viewExtent, out PixelSize slotExtent, out long delivered);
        RecordResult(M6SharedResizeCheck, passed,
                     $"scale={_window.RenderScaling}, beforePx={_m6ExtentBeforeResize}, viewPx={viewExtent}, slotsPx={slotExtent}, " +
                     $"deliveredAtNewExtent={delivered}, compositionError={_window.CompositionError ?? "none"}");
    }

    private void VerifyM6SharedValidationLayer()
    {
        const string resultName = "M6_SharedValidationLayer";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;

        if (!diagnostics.ValidationEnabled)
        {
#if DEBUG
            RecordResult(resultName, false, "Vulkan Validation Layer was not enabled in the Debug build.");
#else
            RecordSkip(resultName, "Vulkan Validation Layer is disabled in this build (Debug-only feature)");
#endif
            return;
        }

        bool passed = diagnostics.ValidationErrorCount == 0 && diagnostics.ValidationWarningCount == 0;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "enabled={0}, errors={1}, warnings={2}, lastError=\"{3}\", delivered={4}",
                                   diagnostics.ValidationEnabled, diagnostics.ValidationErrorCount, diagnostics.ValidationWarningCount,
                                   string.IsNullOrEmpty(diagnostics.LastError) ? "none" : diagnostics.LastError,
                                   _window.SharedFramesDelivered));
    }

    private void SetupM6ReturnToDirect()
    {
        _window.SetClipScenario(false);
        _window.SetOverlayVisible(false);

        if (!_m6SharedSupported) return;

        _m6PresentedBeforeReturn = _window.Engine.PresentedFrameCount;
        _window.ApplyPresentationMode(VideoPresentationMode.DirectSwapchain);
    }

    private void VerifyM6ReturnToDirect()
    {
        const string resultName = "M6_ReturnToDirectSwapchain";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanRenderEngine engine = _window.Engine;
        bool active   = _window.IsSharedCompositionActive;
        bool attached = engine.IsSharedTargetAttached;
        bool optionsPreserved = engine.RenderOptions == _m6BeforeSwitch.Options;
        bool generationPreserved = engine.HookShaderGeneration == _m6BeforeSwitch.HookGeneration;
        long presentedDelta = engine.PresentedFrameCount - _m6PresentedBeforeReturn;

        bool passed = !active && !attached && optionsPreserved && generationPreserved && presentedDelta >= M6MinSharedFrames;
        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "active={0}, attached={1}, renderOptionsPreserved={2}, hookGenerationBefore={3} after={4} preserved={5}, presentedBefore={6} after={7} delta={8} (need >= {9}), mode={10}, error={11}",
                                   active, attached, optionsPreserved, _m6BeforeSwitch.HookGeneration, engine.HookShaderGeneration,
                                   generationPreserved, _m6PresentedBeforeReturn, engine.PresentedFrameCount, presentedDelta,
                                   M6MinSharedFrames, _window.CurrentPresentationMode, _window.CompositionError ?? "none"));
    }

    // 共享模式的门控：合成器已交付足够帧，且引擎确实附着了共享目标；能力不足时立即放行，由校验记录跳过原因。
    private bool M6SharedFramesReady() =>
        !_m6SharedSupported ||
        (_window.IsSharedCompositionActive &&
         _window.SharedFramesDelivered >= M6MinSharedFrames &&
         _window.Engine.IsSharedTargetAttached);

    private bool SharedCloseFramesReady() =>
        M6SharedFramesReady() && _window.SharedFramesDelivered - _sharedFramesBeforeCloseSetup >= M6MinSharedFrames;

    // 切回直出后的门控：Swapchain 呈现计数重新增长即证明直出路径恢复。
    private bool M6DirectFramesReady() =>
        !_m6SharedSupported ||
        (!_window.IsSharedCompositionActive &&
         _window.Engine.PresentedFrameCount - _m6PresentedBeforeReturn >= M6MinSharedFrames);

    // 叠层、圆角与通道序依次切换，各自至少再交付一帧；resize 另按新尺寸取证。
    private bool M6FramesAfterChange() => !_m6SharedSupported || _window.SharedFramesDelivered > _m6DeliveredAtChange;

    // 截图失败只返回 null：取证步骤据此记录失败原因，不让异常打断整轮自检。
    private static CapturedImage? CaptureRegionSafe(PixelPoint topLeft, int width, int height)
    {
        try
        {
            return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 叠层截图失败: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    // 叠层混合度量：参与比对的采样点数、超差比例、平均与最大通道偏差（8-bit 码值）。
    private readonly record struct AlphaBlendCheck(int Sampled, double ViolatingRatio, double MeanError, int MaxError);
}
