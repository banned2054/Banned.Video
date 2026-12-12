using Avalonia;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Views;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using System.Diagnostics;
using System.Globalization;
using Screen = Avalonia.Platform.Screen;

namespace Banned.Video.Sandbox.Services;

/// <summary>
///     <para>驱动沙盒主窗口执行端到端画质、缩放、回退路径、表面生命周期、稳态零分配与 HDR 转 SDR 色调映射自动化验收的状态机。</para>
///     <para>State machine that drives the sandbox main window through end-to-end visual quality, scaling, fallback path, surface lifecycle, steady-state zero-allocation, and HDR-to-SDR tone mapping verification.</para>
/// </summary>
internal sealed partial class SelfTestRunner
{
    private const int SteadyStateTargetFrames = 80;
    // 步骤就绪门控（稳态帧数或场景切换后的呈现证据）的超时；超时后交给校验按证据不足判失败。
    private const double SteadyStateTimeoutSeconds = 15.0;

    // 场景切换后采样前至少要呈交呈现引擎的帧数：两个在途帧槽各完成一次当前场景的上传与呈现，再加一帧确认。
    // 以引擎只在 vkQueuePresentKHR 成功时递增的帧计数为准，稳态帧计数只用作预热条件。
    private const int MinPresentedFramesAfterSwitch = 3;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(20);

    private readonly MainWindow _window;
    private readonly string _reportPath;
    private readonly string? _screenSelector;
    private readonly Action<int> _onCompleted;
    private readonly DispatcherTimer _timer;
    private readonly List<TestStep> _steps = [];
    private readonly List<string> _reportLines = [];
    private readonly Stopwatch _phaseStopwatch = new();

    private int _stepIndex;
    private int _waitTicksRemaining;
    private bool _stepStarted;
    // 结果分项计数：SUMMARY 行按实际考核情况如实给出通过、失败与跳过，跳过不计入通过数。
    private int _passedCount;
    private int _failedCount;
    private int _skippedCount;
    private bool _finished;
    private bool _closeRequested;
    private bool _closeObserved;
    private bool _verifySharedClose;
    private long _sharedFramesBeforeCloseSetup;
    private long? _sharedFramesWhenDrainStarted;
    private bool _sharedAtClose;
    private string? _sharedCloseEvidence;
    private string? _hookState;
    private string? _shadercState;
    private long _presentedFramesAtSceneSwitch;

    /// <summary>
    ///     <para>使用目标主窗口、报告输出路径、可选的目标屏选择器与完成回调初始化自动化验收运行器。</para>
    ///     <para>Initializes the automated self-test runner with the target main window, report output path, optional target display selector, and completion callback.</para>
    /// </summary>
    /// <param name="window">
    ///     <para>被驱动的沙盒主窗口实例。</para>
    ///     <para>The sandbox main window instance being driven.</para>
    /// </param>
    /// <param name="reportPath">
    ///     <para>验收报告文本文件的目标路径。</para>
    ///     <para>Destination path for the verification report text file.</para>
    /// </param>
    /// <param name="screenSelector">
    ///     <para>可选的目标屏选择器（<c>primary</c> 或像素尺寸 <c>WxH</c>）；为 <see langword="null" /> 时工作区与报告取证沿用主屏。</para>
    ///     <para>Optional target display selector (<c>primary</c> or a pixel size <c>WxH</c>); when <see langword="null" />, the working area and report forensics use the primary screen.</para>
    /// </param>
    /// <param name="onCompleted">
    ///     <para>验收全部结束并落盘后的回调，参数为进程退出码（<c>0</c> 通过，<c>1</c> 失败）。</para>
    ///     <para>Callback invoked after the report is written, receiving the process exit code (<c>0</c> for pass, <c>1</c> for fail).</para>
    /// </param>
    public SelfTestRunner(MainWindow window, string reportPath, string? screenSelector, Action<int> onCompleted)
    {
        _window         = window;
        _reportPath     = reportPath;
        _screenSelector = screenSelector;
        _onCompleted    = onCompleted;

        _timer       = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TickInterval };
        _timer.Tick += OnTick;

        if (!Program.CompositionOnly) BuildSteps();
    }

    /// <summary>
    ///     <para>启动自动化验收状态机定时器。</para>
    ///     <para>Starts the automated self-test state machine timer.</para>
    /// </summary>
    public void Start() => _timer.Start();

    /// <summary>
    ///     <para>专项页面接管窗口并自行报告受测引擎状态时为真。</para>
    ///     <para>True while dedicated test pages own the window and report their own engine state.</para>
    /// </summary>
    internal bool IsHookHostActive { get; private set; }

    /// <summary>
    ///     <para>在主窗口取消首次关闭时停止测试节拍并记录拆除前的现场。</para>
    ///     <para>Stops test ticks and records pre-teardown evidence when the main window cancels its first close.</para>
    /// </summary>
    internal void StopForClose()
    {
        _timer.Stop();
        _closeObserved = true;
        if (!_closeRequested)
            RecordResult("SelfTestAborted", false, "The main window was closed before the self-test finished.");

        if (!Program.CompositionOnly) CaptureHookState();
        if (!_verifySharedClose) return;

        bool visible = _window.IsVisible;
        bool nativeHandle = _window.TryGetPlatformHandle() is { Handle: not 0 };
        VideoPresentationMode mode = _window.CurrentPresentationMode;
        bool active = _window.IsSharedCompositionActive;
        bool attached = _window.Engine.IsSharedTargetAttached;
        long delivered = _window.SharedFramesDelivered - _sharedFramesBeforeCloseSetup;
        _sharedAtClose = visible && nativeHandle && mode == VideoPresentationMode.SharedComposition &&
                         active && attached && delivered >= M6MinSharedFrames;
        _sharedCloseEvidence =
            $"visible={visible}, nativeHandle={nativeHandle}, mode={mode}, active={active}, targetAttached={attached}, " +
            $"newDeliveredFrames={delivered} (need >= {M6MinSharedFrames}), compositionError={_window.CompositionError ?? "none"}";
    }

    /// <summary>
    ///     <para>在启动关窗排空前立即尝试提交一帧，并记录引擎实际提交的数量。</para>
    ///     <para>Attempts one final frame immediately before close drain and records how many frames the engine actually submitted.</para>
    /// </summary>
    internal void PrepareCloseDrainEvidence()
    {
        if (!_sharedAtClose) return;

        long submitted = _window.Engine.SharedFrameCount;
        _window.RenderSingleFrame();
        _sharedCloseEvidence += $", engineSubmittedImmediatelyBeforeDrain={_window.Engine.SharedFrameCount - submitted}";
    }

    /// <summary>
    ///     <para>调度停止后记录已交付帧数，之后增长的计数来自排空前在途的帧。</para>
    ///     <para>Samples deliveries after scheduling stops so later increases identify frames still in flight at drain start.</para>
    /// </summary>
    internal void CaptureCloseDrainBaseline()
    {
        if (_sharedAtClose) _sharedFramesWhenDrainStarted = _window.SharedFramesDelivered;
    }

    private void BuildSteps()
    {
        // 1. 初始化就绪 + 纯逻辑守卫自检（写死的正负例，不依赖窗口状态）
        _steps.Add(new TestStep(
            "InitReady",
            25,
            () => { },
            VerifyInitReady));

        _steps.Add(new TestStep(
            "SelfCheckGuards",
            0,
            () => { },
            VerifyPureLogicGuards));

        // 2. 4 种像素格式 SMPTE 彩条验证（原生路径）
        CapturedImage? nativeYuv = null;
        CapturedImage? nativeP010 = null;
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Yuv420P));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Nv12));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Yuv420P10Le, img => nativeYuv = img));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.P010, img => nativeP010 = img));

        // 3. 10-bit 强制 R8G8_UNORM 回退一致性对比
        _steps.Add(CreateFallbackCompareStep(PixelFormat.Yuv420P10Le, () => TakeCapture(ref nativeYuv)));
        _steps.Add(CreateFallbackCompareStep(PixelFormat.P010, () => TakeCapture(ref nativeP010)));

        // 4. 矩阵与 Range 切换 + Range 有效性交叉验证
        _steps.Add(CreateMatrixRangeStep(ColorMatrix.Bt601, ColorRange.Limited));
        _steps.Add(CreateMatrixRangeStep(ColorMatrix.Bt709, ColorRange.Limited));
        _steps.Add(CreateMatrixRangeStep(ColorMatrix.Bt2020, ColorRange.Limited));
        _steps.Add(CreateMatrixRangeStep(ColorMatrix.Bt709, ColorRange.Full));

        _steps.Add(new TestStep(
            "RangeMismatchCheck_LimitedAsFull",
            15,
            () =>
            {
                _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Full, ScalingFilter.CatmullRom, false);
                _window.SubmitSmpteRangeMismatchFrame(ColorRange.Limited, ColorRange.Full);
            },
            VerifyRangeMismatchElevatedBlack));

        _steps.Add(new TestStep(
            "RangeMismatchCheck_RestoredLimited",
            15,
            () => _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false),
            VerifyRangeRestoredBlack));

        // 5. 斜线网格 (320x180) + Bilinear vs Catmull-Rom + Pillarbox / Letterbox 黑边
        CapturedImage? bilinear = null;
        _steps.Add(new TestStep(
            "DiagonalGrid_Pillarbox_Bilinear",
            20,
            () =>
            {
                SetWindowSizeSafe(1200, 520);
                _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.Bilinear, false);
            },
            () => bilinear = VerifyPillarboxBilinear()));

        _steps.Add(new TestStep(
            "DiagonalGrid_Pillarbox_CatmullRom",
            18,
            () => _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false),
            () => VerifyPillarboxCatmullRom(TakeCapture(ref bilinear))));

        // Letterbox 先落位再施加宽度约束：窗口按横向铺开落位，实测自然几何后要求约束分支确实被选中。
        // 该步骤只施加约束并记下几何判定；约束后的实际宽度要等一次布局，由紧随其后的几何断言步骤独立报告。
        _steps.Add(new TestStep(
            "LetterboxPresize",
            12,
            () => SetLetterboxWindowSizeSafe(LetterboxWindowWidth, LetterboxWindowHeight),
            () => _letterboxWidthConstrained = _window.TryApplyLetterboxWidthConstraint(out _letterboxPlan)));

        _steps.Add(new TestStep(
            "LetterboxConstraintGeometry",
            12,
            () => { },
            VerifyLetterboxWidthConstraintGeometry));

        _steps.Add(new TestStep(
            "DiagonalGrid_Letterbox",
            12,
            () => _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false),
            VerifyLetterbox));

        // 宽度约束在 Letterbox 验收的 finally 中清除；这里确认布局确实回到自然拉伸，后续场景不残留 Letterbox 几何。
        _steps.Add(new TestStep(
            "LetterboxConstraintReset",
            12,
            () => { },
            VerifyLetterboxConstraintReset));

        // 6. 连续 Resize + 分离重挂 + 稳态零分配与验证层验收
        _steps.Add(CreateResizeStep("Resize_1040x620", 1040, 620));
        _steps.Add(CreateResizeStep("Resize_860x540", 860, 540));
        _steps.Add(CreateResizeStep("Resize_1320x740", 1320, 740));
        _steps.Add(CreateResizeStep("Resize_1280x720", 1280, 720));

        // 6.5 A/B 回退分支：热换失败保留旧图、源资源重建失败回退基础管线。自装脚本在收尾时清空，
        // 后续表面生命周期与稳态步骤仍以无 hook 状态运行。
        AppendHookFallbackSteps();

        _steps.Add(new TestStep(
            "SurfaceDetach",
            34,
            () => _window.DetachSurfaceNow(),
            () => RecordResult("SurfaceDetach", !_window.IsSurfaceAttached, "surface detached from visual tree")));

        _steps.Add(new TestStep(
            "SurfaceReattach",
            28,
            () => _window.ReattachSurfaceNow(),
            VerifySurfaceReattachRecovered));

        _steps.Add(new TestStep(
            "SteadyStateAndValidation",
            0,
            () => _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.P010, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false),
            () => VerifySteadyStateAndValidation("ValidationLayer", "SteadyStateZeroAlloc", string.Empty, true),
            () => _window.SteadyStateFrames >= SteadyStateTargetFrames));

        // 7. HDR 转 SDR：PQ 阶梯精度与滚降、BT.2390 开关、Peak / Target / Override 响应、HLG、输出 OETF、HDR 稳态零分配
        AppendHdrSteps();

        // 8. 画质核心：抖动对照、Deband 对照、阈值响应、细线文字保持、静止帧时间稳定性、HDR 全管线与稳态零分配
        AppendM4Steps();

        // 9. 共享显存合成呈现：能力探测、附着、引擎热路径零分配、叠层混合、圆角裁剪与切回直出
        AppendM6Steps();
    }

    private void SetWindowSizeSafe(double requestedWidth, double requestedHeight)
    {
        double targetWidth  = requestedWidth;
        double targetHeight = requestedHeight;

        PixelRect? workingArea = GetWorkingArea();
        if (workingArea is { Width: > 0, Height: > 0 } area)
        {
            double scaling = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
            double maxW    = Math.Max(320, area.Width / scaling - 24);
            double maxH    = Math.Max(240, area.Height / scaling - 24);

            targetWidth      = Math.Min(requestedWidth, maxW);
            targetHeight     = Math.Min(requestedHeight, maxH);
            _window.Position = new PixelPoint(area.Position.X + 12, area.Position.Y + 12);
        }

        _window.Width  = targetWidth;
        _window.Height = targetHeight;
    }

    // 按当前显示器列表重解析，目标屏消失即抛错，不回退主屏。
    private Screen GetSelfTestScreen()
    {
        if (!SelfTestScreens.TrySelectScreen(_window.Screens, _screenSelector ?? string.Empty, out Screen? screen, out string failure))
            throw new InvalidOperationException($"Self-test screen \"{_screenSelector}\" is unavailable: {failure}");

        if (_window.TryGetWindowScreenRect(out var origin, out int width, out int height) &&
            !screen.Bounds.Contains(new PixelRect(origin, new PixelSize(width, height))))
            throw new InvalidOperationException($"Window {origin} {width}x{height} is outside {screen.Bounds}.");

        return screen;
    }

    private PixelRect? GetWorkingArea() => GetSelfTestScreen()?.WorkingArea;

    private void OnTick(object? sender, EventArgs e)
    {
        if (_finished || _closeObserved || IsHookHostActive) return;

        try
        {
            // 给定 selector 时每拍确认目标屏仍在：目标屏消失时 GetSelfTestScreen 抛错终止，避免系统把窗口迁回主屏后继续取证。
            if (_screenSelector is not null)
                GetSelfTestScreen();

            if (_stepIndex >= _steps.Count)
            {
                _ = CompleteWithPageChecksAsync();
                return;
            }

            TestStep step = _steps[_stepIndex];
            if (!_stepStarted)
            {
                _stepStarted        = true;
                _waitTicksRemaining = step.WaitTicks;
                _phaseStopwatch.Restart();
                step.Setup();
                return;
            }

            if (_waitTicksRemaining > 0)
            {
                _waitTicksRemaining--;
                return;
            }

            // 固定等待结束后按就绪门控继续等待（稳态帧数或场景切换后的呈现证据），超时则交给校验按证据不足判失败。
            if (step.ReadyGate is not null &&
                !step.ReadyGate() &&
                _phaseStopwatch.Elapsed.TotalSeconds < SteadyStateTimeoutSeconds)
            {
                return;
            }

            step.Verify();
            AdvanceStep();
        }
        catch (Exception exception)
        {
            RecordResult($"UnhandledException_Step{_stepIndex}", false, $"{exception.GetType().Name}: {exception.Message}");
            RequestClose();
        }
    }

    private void AdvanceStep()
    {
        _stepIndex++;
        _stepStarted = false;
    }

    /// <summary>
    ///     <para>在同一窗口依次交接着色器、合成和关窗测试页。</para>
    ///     <para>Hands off the same window between shader, composition and close scenarios.</para>
    /// </summary>
    private async Task CompleteWithPageChecksAsync()
    {
        _timer.Stop();
        IsHookHostActive = true;
        string stage = "M7_Composition";
        try
        {
            object? originalPage = _window.Content;
            if (!Program.CompositionOnly)
            {
                stage = "M5_HookSelfTestHost";
                CaptureHookState();
                if (!M6DirectFramesReady() || _window.Engine.IsSharedTargetAttached)
                    throw new InvalidOperationException("The main window did not return to direct presentation before the engine handoff.");

                await _window.ReleaseSurfaceForSelfTestAsync();
                await HookSelfTestRunner.RunAsync(_window.Engine, _window,
                                                  (name, passed, detail) => RecordResult(name, passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, detail, false),
                                                  (name, reason) => RecordResult(name, SelfTestOutcome.Skip, reason, false));
                stage = "M7_Composition";
            }

            await VerifyCompositionPagesAsync();
            _window.Content = originalPage;

            if (_m6SharedSupported)
            {
                _verifySharedClose = true;
                _sharedFramesBeforeCloseSetup = _window.SharedFramesDelivered;
                _steps.Add(new TestStep(M6SharedWindowCloseCheck, 0, _window.ShowSharedCompositionForCloseSelfTest,
                                        RequestClose, SharedCloseFramesReady));
                _timer.Start();
                return;
            }

            if (Program.CompositionOnly)
            {
                _window.ShowSharedCompositionForCloseSelfTest();
                await WaitForFramesAsync(_window.CloseTestView);
                RecordResult("M7_CompositionAtClose", true, _window.CloseTestView.PresentationDiagnostics.ToString());
            }
            else RecordSkip(M6SharedWindowCloseCheck, M6UnsupportedSkipReason);
        }
        catch (Exception exception)
        {
            RecordResult(stage, false, $"{exception.GetType().Name}: {exception.Message}");
            if (_m6SharedSupported)
                RecordResult(M6SharedWindowCloseCheck, false, "The engine handoff did not complete before shared close verification.");
        }
        finally
        {
            IsHookHostActive = false;
        }

        RequestClose();
    }

    private void RequestClose()
    {
        _closeRequested = true;
        _window.Close();
    }

    private void VerifyInitReady()
    {
        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
        bool hasRect = _window.TryGetVideoViewScreenRect(out _, out int viewW, out int viewH);
        bool passed = _window.Engine.IsInitialized &&
                      string.IsNullOrEmpty(_window.StartupError) &&
                      string.IsNullOrEmpty(diagnostics.LastError) &&
                      !string.Equals(diagnostics.SwapchainFormat, "n/a", StringComparison.Ordinal) &&
                      hasRect &&
                      viewW > 0 &&
                      viewH > 0;

        Screen? screen    = GetSelfTestScreen();
        string screenText = screen is null ? "n/a" : SelfTestScreens.FormatScreenBounds(screen.Bounds);
        string scaleText  = screen is null ? "n/a" : screen.Scaling.ToString(CultureInfo.InvariantCulture);

        string detail = string.Format(
            CultureInfo.InvariantCulture,
            "initialized={0}, device=\"{1}\", swapchain=\"{2}\", view={3}x{4}, native16Bit={5}, screen=\"{6}\", scale={7}",
            _window.Engine.IsInitialized,
            diagnostics.DeviceName,
            diagnostics.SwapchainFormat,
            viewW,
            viewH,
            diagnostics.Native16BitTextureSupported,
            screenText,
            scaleText);

        RecordResult("InitReady", passed, detail);
    }

    private CapturedImage CaptureVideoView()
    {
        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
            throw new InvalidOperationException("VideoView screen rectangle is unavailable.");

        return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
    }

    /// <summary>
    ///     <para>等待直出模式下的当前场景完成足够次数的实际呈现。</para>
    ///     <para>Waits for enough actual presentations of the current direct-mode scene.</para>
    /// </summary>
    private bool ScenePresented() =>
        HasPresentedSinceSwitch(_presentedFramesAtSceneSwitch, _window.Engine.PresentedFrameCount, MinPresentedFramesAfterSwitch);

    /// <summary>
    ///     <para>取出仅供下一次对照使用的截图，让提前返回也能释放原引用。</para>
    ///     <para>Takes a single-use comparison image and clears the stored reference even on early returns.</para>
    /// </summary>
    private static CapturedImage? TakeCapture(ref CapturedImage? saved)
    {
        CapturedImage? capture = saved;
        saved = null;
        return capture;
    }

    // ReadyGate 为空时固定等待结束即校验；否则等到条件成立或超时后才校验。
    private readonly record struct TestStep(string Name, int WaitTicks, Action Setup, Action Verify, Func<bool>? ReadyGate = null);
}
