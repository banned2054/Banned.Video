using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Views;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Screen = Avalonia.Platform.Screen;

namespace Banned.Video.Sandbox.Services;

/// <summary>
///     <para>驱动沙盒主窗口执行端到端画质、缩放、回退路径、表面生命周期、稳态零分配与 HDR 转 SDR 色调映射自动化验收的状态机。</para>
///     <para>State machine that drives the sandbox main window through end-to-end visual quality, scaling, fallback path, surface lifecycle, steady-state zero-allocation, and HDR-to-SDR tone mapping verification.</para>
/// </summary>
internal sealed class SelfTestRunner
{
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;
    private const int HdrChartWidth = 1280;
    private const int HdrChartHeight = 720;
    private const int SteadyStateTargetFrames = 80;
    // 步骤就绪门控（稳态帧数或场景切换后的呈现证据）的超时；超时后交给校验按证据不足判失败。
    private const double SteadyStateTimeoutSeconds = 15.0;
    private const string PrimaryScreenSelector = "primary";

    // HDR 灰阶与 CPU 参考的最大单通道误差（8-bit 码值）；色块经色域映射与去饱和，容差略宽。
    private const int HdrGrayTolerance = 3;
    private const int HdrColorTolerance = 10;
    private const int HdrCaptureWaitTicks = 16;

    // 中性灰采样点三通道互差的上限（8-bit 码值）：逐通道与参考比对之外再约束通道平衡，以暴露灰阶偏色。
    private const int HdrGrayChannelSpreadTolerance = 2;

    // 场景切换后采样前至少要呈交呈现引擎的帧数：两个在途帧槽各完成一次当前场景的上传与呈现，再加一帧确认。
    // 以引擎只在 vkQueuePresentKHR 成功时递增的帧计数为准，稳态帧计数只用作预热条件。
    private const int MinPresentedFramesAfterSwitch = 3;

    // 窗口客户区左右两侧留给根 Grid 边距的合计宽度（逻辑单位），用于确认视频控件恢复拉伸填充。
    private const double WindowContentSideMargin = 20.0;

    // Letterbox 预置窗口（逻辑单位）：横向铺开、纵向适中，使视频控件在扣除顶部面板后仍宽于 16/9。
    // 客户区 1400x560 时控件自然宽约 1380，自然高至多 530（560 减上下边距 20 与控件上边距 10），1380×9 > 530×16，
    // 宽度约束分支必然被选中；工作区不足时按实测工作区分别夹取宽高，不做宽高联动收窄。
    private const double LetterboxWindowWidth  = 1400.0;
    private const double LetterboxWindowHeight = 560.0;

    private const string LetterboxCenteringFailure = "video view is not horizontally centered in the window client area (left and right gaps differ by more than 1 px)";

    // HDR 测试图为上 75% 顶区、下 25% 底区，采样点取两区的竖直中线。
    private const float HdrTopRegionFraction = 0.375f;
    private const float HdrBottomRegionFraction = 0.875f;

    // PQ 阶梯中参与定向断言的阶梯索引（nits 依次为 0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000）。
    private const int PqStep100Nits   = 6;
    private const int PqStep203Nits   = 7;
    private const int PqStep400Nits   = 8;
    private const int PqStep1000Nits  = 10;
    private const int PqStep2000Nits  = 11;
    private const int PqStep4000Nits  = 12;
    private const int PqStep10000Nits = 13;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(20);

    // HDR 基准调优取值：BT.2390 开启、强制 Peak=10000 nits、Target=203 nits、sRGB 输出。
    private static readonly SandboxHdrOptions HdrBaselineOptions = new(10000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: true);

    // 底区色块顺序与 SyntheticTestBench.HdrColorPatchCount 一致。
    private static readonly string[] HdrColorPatchNames = ["white", "yellow", "cyan", "green", "magenta", "red", "blue"];

    private readonly MainWindow _window;
    private readonly string _reportPath;
    private readonly string? _screenSelector;
    private readonly Action<int> _onCompleted;
    private readonly DispatcherTimer _timer;
    private readonly List<TestStep> _steps = [];
    private readonly List<string> _reportLines = [];
    private readonly Stopwatch _phaseStopwatch = new();

    private CapturedImage? _nativeYuv420P10Capture;
    private CapturedImage? _nativeP010Capture;
    private CapturedImage? _bilinearGridCapture;

    private int _stepIndex;
    private int _waitTicksRemaining;
    private bool _stepStarted;
    private bool _allPassed = true;
    private bool _finished;
    private bool _letterboxWidthConstrained;
    private long _presentedFramesAtSceneSwitch;
    private double _letterboxTargetWidth;
    private double _letterboxTargetHeight;
    private LetterboxConstraintPlan _letterboxPlan;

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

        BuildSteps();
    }

    /// <summary>
    ///     <para>启动自动化验收状态机定时器。</para>
    ///     <para>Starts the automated self-test state machine timer.</para>
    /// </summary>
    public void Start() => _timer.Start();

    /// <summary>
    ///     <para>停止自动化验收状态机定时器。</para>
    ///     <para>Stops the automated self-test state machine timer.</para>
    /// </summary>
    public void Stop() => _timer.Stop();

    private void BuildSteps()
    {
        // 1. 初始化就绪
        _steps.Add(new TestStep(
            "InitReady",
            25,
            () => { },
            VerifyInitReady));

        // 2. 4 种像素格式 SMPTE 彩条验证（原生路径）
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Yuv420P, 18, false, null));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Nv12, 18, false, null));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.Yuv420P10Le, 18, false, img => _nativeYuv420P10Capture = img));
        _steps.Add(CreateSmpteFormatStep(PixelFormat.P010, 18, false, img => _nativeP010Capture = img));

        // 3. 10-bit 强制 R8G8_UNORM 回退一致性对比
        _steps.Add(CreateFallbackCompareStep(PixelFormat.Yuv420P10Le, () => _nativeYuv420P10Capture));
        _steps.Add(CreateFallbackCompareStep(PixelFormat.P010, () => _nativeP010Capture));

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
        _steps.Add(new TestStep(
            "DiagonalGrid_Pillarbox_Bilinear",
            20,
            () =>
            {
                SetWindowSizeSafe(1200, 520);
                _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.Bilinear, false);
            },
            VerifyPillarboxBilinear));

        _steps.Add(new TestStep(
            "DiagonalGrid_Pillarbox_CatmullRom",
            18,
            () => _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false),
            VerifyPillarboxCatmullRom));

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

        AppendHdrSteps();
    }

    // HDR 验收步骤。每个场景的定义（结果项名、测试图、帧侧预期、调优取值）全部是常量：既用于下发配置，
    // 也是状态断言的预期与 CPU 参考值的唯一来源，任何一步都不从被检验的活状态反推期望。
    private void AppendHdrSteps()
    {
        SandboxHdrOptions baseline       = HdrBaselineOptions;
        // HLG 测试图不带静态元数据，有效峰值即 PeakNits=1000 nits（系统伽马 1.2）。
        SandboxHdrOptions hlg = new(1000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: false);

        HdrScene pqBaselineScene = new("HdrPq14Step_ToneMapped",
                                       ["HdrPq14Step_DarkNotGray", "HdrPq14Step_Accuracy", "HdrPq14Step_HighlightRollOff", "HdrPq_ColorPatches"],
                                       SandboxPattern.PqStepChart,
                                       CreatePqFrameExpectation(PixelFormat.Yuv420P10Le),
                                       baseline);
        HdrScene p010Scene = pqBaselineScene with
        {
            StepName    = "HdrPq14Step_P010",
            ResultNames = ["HdrPq14Step_P010"],
            Frame       = CreatePqFrameExpectation(PixelFormat.P010),
        };
        HdrScene hlgScene = new("HdrHlg_TestChart",
                                ["HdrHlg10Step_Ramp", "HdrHlg_ColorBars"],
                                SandboxPattern.HlgTestChart,
                                CreateHlgFrameExpectation(PixelFormat.Yuv420P10Le),
                                hlg);
        _steps.Add(CreateHdrCaptureStep(pqBaselineScene, VerifyHdrPqBaseline));
        _steps.Add(CreateHdrCaptureStep(p010Scene, VerifyHdrPqP010));
        _steps.Add(CreateHdrCaptureStep(hlgScene, VerifyHdrHlgChart));
    }

    // HDR 采样步骤：固定等待之后还要等呈现证据成立（就绪门控）才校验；超时则由场景守卫按证据不足判失败。
    private TestStep CreateHdrCaptureStep(HdrScene scene, Action<HdrScene> verify) =>
        new(scene.StepName,
            HdrCaptureWaitTicks,
            () => ApplyHdrScene(scene),
            () => verify(scene),
            () => HasPresentedSinceSwitch(_presentedFramesAtSceneSwitch, _window.Engine.PresentedFrameCount, MinPresentedFramesAfterSwitch));

    // 下发场景配置（帧侧状态连同描述符原色一并交给入口），并记下切换时刻引擎的已呈现帧计数：
    // 该计数只在 vkQueuePresentKHR 成功时递增且永不清零，切换后每加一即表示又有一帧当前场景被呈交呈现引擎。
    private void ApplyHdrScene(HdrScene scene)
    {
        _window.ApplyConfiguration(scene.Pattern, scene.Frame.PixelFormat, scene.Frame.ColorMatrix, scene.Frame.ColorRange, ScalingFilter.CatmullRom, false, scene.Options, scene.Frame.ColorPrimaries);
        _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
    }

    private TestStep CreateSmpteFormatStep(
        PixelFormat format,
        int waitTicks,
        bool forceFallback,
        Action<CapturedImage>? saveCapture) =>
        new(
            $"Smpte_{format}",
            waitTicks,
            () => _window.ApplyConfiguration(SandboxPattern.Smpte, format, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, forceFallback),
            () =>
            {
                CapturedImage capture = CaptureVideoView();
                saveCapture?.Invoke(capture);
                SmpteMetrics metrics = MeasureSmpte(capture);
                VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;

                bool passed = metrics.MaxBarDiff <= 4 &&
                              metrics.BlackMaxChannel <= 2 &&
                              metrics.WhiteMinChannel >= 252;

                string detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "uploadPath=\"{0}\", maxBarDiff={1}, blackMax={2}, whiteMin={3}",
                    diagnostics.ActiveUploadPath,
                    metrics.MaxBarDiff,
                    metrics.BlackMaxChannel,
                    metrics.WhiteMinChannel);

                RecordResult($"Smpte_{format}", passed, detail);
            });

    private TestStep CreateFallbackCompareStep(PixelFormat format, Func<CapturedImage?> getNativeCapture) =>
        new(
            $"FallbackCompare_{format}",
            18,
            () => _window.ApplyConfiguration(SandboxPattern.Smpte, format, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, true),
            () =>
            {
                CapturedImage fallbackCapture = CaptureVideoView();
                CapturedImage? nativeCapture  = getNativeCapture();
                SmpteMetrics metrics          = MeasureSmpte(fallbackCapture);
                VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;

                bool pathMatched = string.Equals(diagnostics.ActiveUploadPath, "R8G8_UNORM fallback (forced)", StringComparison.Ordinal);
                bool smpteOk     = metrics.MaxBarDiff <= 4 && metrics.BlackMaxChannel <= 2 && metrics.WhiteMinChannel >= 252;

                int interiorMaxDiff = int.MaxValue;
                int fullMaxDiff     = int.MaxValue;
                double rmse         = double.MaxValue;

                if (nativeCapture is { } native &&
                    native.Width == fallbackCapture.Width &&
                    native.Height == fallbackCapture.Height)
                {
                    (interiorMaxDiff, fullMaxDiff, rmse) = CompareSmpteCaptures(native, fallbackCapture);
                }

                bool passed = pathMatched && smpteOk && interiorMaxDiff <= 2 && rmse < 2.0;

                string detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "uploadPath=\"{0}\", maxBarDiff={1}, blackMax={2}, whiteMin={3}, interiorMaxDiff={4}, fullMaxDiff={5}, rmse={6:F3}",
                    diagnostics.ActiveUploadPath,
                    metrics.MaxBarDiff,
                    metrics.BlackMaxChannel,
                    metrics.WhiteMinChannel,
                    interiorMaxDiff,
                    fullMaxDiff,
                    rmse);

                RecordResult($"FallbackCompare_{format}", passed, detail);
            });

    private TestStep CreateMatrixRangeStep(ColorMatrix matrix, ColorRange range) =>
        new(
            $"MatrixRange_{matrix}_{range}",
            15,
            () => _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.Yuv420P, matrix, range, ScalingFilter.CatmullRom, false),
            () =>
            {
                CapturedImage capture = CaptureVideoView();
                HdrToneMapParameters toneMapParameters =
                    ColorPipelineMath.ComputeHdrToneMapParameters(_window.LastSubmittedDescriptor, _window.Engine.RenderOptions);
                SmpteMetrics metrics = MeasureSmpte(capture, in toneMapParameters);
                bool passed = metrics.MaxBarDiff <= 4 &&
                              metrics.BlackMaxChannel <= 2 &&
                              metrics.WhiteMinChannel >= 252;

                string detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "maxBarDiff={0}, blackMax={1}, whiteMin={2}",
                    metrics.MaxBarDiff,
                    metrics.BlackMaxChannel,
                    metrics.WhiteMinChannel);

                RecordResult($"MatrixRange_{matrix}_{range}", passed, detail);
            });

    private TestStep CreateResizeStep(string name, double width, double height) =>
        new(
            name,
            10,
            () => SetWindowSizeSafe(width, height),
            () =>
            {
                bool hasRect = _window.TryGetVideoViewScreenRect(out _, out int viewW, out int viewH);
                RecordResult(name, hasRect && viewW > 0 && viewH > 0, $"view={viewW}x{viewH}");
            });

    // Letterbox 要求 VideoView 宽高比大于 16/9（即控件本身比 16:9 更宽），宽度约束分支才会被选中。
    // 顶部面板（含 HDR 调行）在窄宽下折行后的高度只能实测，因此按横向铺开的窗口落位，并让宽高各自独立按工作区夹取：
    // 宽高联动收窄会把窗口变成竖条，视频控件转而成为上下黑边比例，约束分支永远不执行。
    private void SetLetterboxWindowSizeSafe(double requestedWidth, double requestedHeight)
    {
        double targetWidth  = requestedWidth;
        double targetHeight = requestedHeight;

        PixelRect? workingArea = GetWorkingArea();
        if (workingArea is { Width: > 0, Height: > 0 } area)
        {
            double scaling = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
            targetWidth  = Math.Min(requestedWidth, Math.Max(360, area.Width / scaling - 24));
            targetHeight = Math.Min(requestedHeight, Math.Max(240, area.Height / scaling - 24));
        }

        _letterboxTargetWidth  = targetWidth;
        _letterboxTargetHeight = targetHeight;
        SetWindowSizeSafe(targetWidth, targetHeight);    }

    // 窗口请求尺寸已落地为实测客户区：宽高各自与请求值相差不超过 1 逻辑单位换算的物理像素，
    // 否则说明量到的是落位前的布局，宽度约束判定不成立。
    private bool LetterboxWindowSizeApplied(out string detail)
    {
        double scaling = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
        bool   hasWindow = _window.TryGetWindowScreenRect(out _, out int width, out int height);
        int    expectedWidth  = (int)Math.Round(_letterboxTargetWidth * scaling);
        int    expectedHeight = (int)Math.Round(_letterboxTargetHeight * scaling);
        int    widthDelta     = hasWindow ? Math.Abs(width - expectedWidth) : int.MaxValue;
        int    heightDelta    = hasWindow ? Math.Abs(height - expectedHeight) : int.MaxValue;

        detail = string.Format(
            CultureInfo.InvariantCulture,
            "requested={0}x{1} logical, expectedClient={2}x{3} px, actualClient={4}x{5} px, widthDelta={6}, heightDelta={7}",
            _letterboxTargetWidth,
            _letterboxTargetHeight,
            expectedWidth,
            expectedHeight,
            width,
            height,
            widthDelta,
            heightDelta);

        return hasWindow && widthDelta <= 2 && heightDelta <= 2;
    }

    // 实测窗口是否仍有足够的横向空间让视频控件宽于 16/9；不足时说明工作区过窄，宽度约束分支无法被选中。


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

    // 未给 selector 时沿用主屏；给定 selector 时按当前显示器列表重解析，目标屏消失即抛错，不回退主屏。
    private Screen? GetSelfTestScreen()
    {
        if (_screenSelector is null)
            return _window.Screens.Primary;

        if (!TrySelectScreen(_window.Screens, _screenSelector, out Screen? screen, out string failure))
            throw new InvalidOperationException($"Self-test screen \"{_screenSelector}\" is unavailable: {failure}");

        return screen;
    }

    private PixelRect? GetWorkingArea() => GetSelfTestScreen()?.WorkingArea;

    private void OnTick(object? sender, EventArgs e)
    {
        if (_finished) return;

        try
        {
            // 给定 selector 时每拍确认目标屏仍在：目标屏消失时 GetSelfTestScreen 抛错终止，避免系统把窗口迁回主屏后继续取证。
            if (_screenSelector is not null)
                GetSelfTestScreen();

            if (_stepIndex >= _steps.Count)
            {
                CompleteAndWriteReport();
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
            CompleteAndWriteReport();
        }
    }

    private void AdvanceStep()
    {
        _stepIndex++;
        _stepStarted = false;

        if (_stepIndex >= _steps.Count)
            CompleteAndWriteReport();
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
        string screenText = screen is null ? "n/a" : FormatScreenBounds(screen.Bounds);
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

    private void VerifyRangeMismatchElevatedBlack()
    {
        CapturedImage capture = CaptureVideoView();
        SmpteMetrics metrics  = MeasureSmpte(capture);
        bool passed           = metrics.BlackMaxChannel >= 12 && metrics.BlackMaxChannel <= 20;

        RecordResult(
            "RangeMismatchCheck_LimitedAsFull",
            passed,
            $"blackMax={metrics.BlackMaxChannel} (expected 12..20)");
    }

    private void VerifyRangeRestoredBlack()
    {
        CapturedImage capture = CaptureVideoView();
        SmpteMetrics metrics  = MeasureSmpte(capture);
        bool passed           = metrics.BlackMaxChannel <= 2;

        RecordResult(
            "RangeMismatchCheck_RestoredLimited",
            passed,
            $"blackMax={metrics.BlackMaxChannel} (expected <= 2)");
    }

    private void VerifyPillarboxBilinear()
    {
        CapturedImage capture = CaptureVideoView();
        _bilinearGridCapture  = capture;

        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DiagonalGridWidth, DiagonalGridHeight, capture.Width, capture.Height);
        int leftBarWidth  = (int)MathF.Floor(rect.X * capture.Width);
        int rightBarStart = (int)MathF.Ceiling(rect.Z * capture.Width);

        int leftMax  = leftBarWidth >= 6 ? SampleRegionMaxChannel(capture, 2, 2, leftBarWidth - 2, capture.Height - 2) : 255;
        int rightMax = capture.Width - rightBarStart >= 6 ? SampleRegionMaxChannel(capture, rightBarStart + 2, 2, capture.Width - 2, capture.Height - 2) : 255;

        int contentX0  = Math.Clamp((int)MathF.Ceiling(rect.X * capture.Width) + 2, 0, capture.Width - 1);
        int contentY0  = Math.Clamp((int)MathF.Ceiling(rect.Y * capture.Height) + 2, 0, capture.Height - 1);
        int contentX1  = Math.Clamp((int)MathF.Floor(rect.Z * capture.Width) - 2, contentX0 + 1, capture.Width);
        int contentY1  = Math.Clamp((int)MathF.Floor(rect.W * capture.Height) - 2, contentY0 + 1, capture.Height);
        int contentMax = SampleRegionMaxChannel(capture, contentX0, contentY0, contentX1, contentY1);

        bool passed = leftBarWidth >= 6 &&
                      capture.Width - rightBarStart >= 6 &&
                      leftMax <= 1 &&
                      rightMax <= 1 &&
                      contentMax >= 80;
        RecordResult(
            "DiagonalGrid_Pillarbox_Bilinear",
            passed,
            $"view={capture.Width}x{capture.Height}, leftBarW={leftBarWidth}, leftMax={leftMax}, rightMax={rightMax}, contentMax={contentMax}");
    }

    private void VerifyPillarboxCatmullRom()
    {
        CapturedImage catmullCapture = CaptureVideoView();
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DiagonalGridWidth, DiagonalGridHeight, catmullCapture.Width, catmullCapture.Height);

        int leftBarWidth  = (int)MathF.Floor(rect.X * catmullCapture.Width);
        int rightBarStart = (int)MathF.Ceiling(rect.Z * catmullCapture.Width);
        int leftMax       = leftBarWidth >= 6 ? SampleRegionMaxChannel(catmullCapture, 2, 2, leftBarWidth - 2, catmullCapture.Height - 2) : 255;
        int rightMax      = catmullCapture.Width - rightBarStart >= 6 ? SampleRegionMaxChannel(catmullCapture, rightBarStart + 2, 2, catmullCapture.Width - 2, catmullCapture.Height - 2) : 255;

        int contentX0 = Math.Clamp((int)MathF.Ceiling(rect.X * catmullCapture.Width) + 2, 0, catmullCapture.Width - 1);
        int contentY0 = Math.Clamp((int)MathF.Ceiling(rect.Y * catmullCapture.Height) + 2, 0, catmullCapture.Height - 1);
        int contentX1 = Math.Clamp((int)MathF.Floor(rect.Z * catmullCapture.Width) - 2, contentX0 + 1, catmullCapture.Width);
        int contentY1 = Math.Clamp((int)MathF.Floor(rect.W * catmullCapture.Height) - 2, contentY0 + 1, catmullCapture.Height);

        int filterMaxDiff       = 0;
        double bilinearEnergy   = 0;
        double catmullRomEnergy = ComputeLaplacianEnergy(catmullCapture, contentX0, contentY0, contentX1, contentY1);

        if (_bilinearGridCapture is { } bilinear &&
            bilinear.Width == catmullCapture.Width &&
            bilinear.Height == catmullCapture.Height)
        {
            filterMaxDiff  = ComputeRegionMaxDiff(bilinear, catmullCapture, contentX0, contentY0, contentX1, contentY1);
            bilinearEnergy = ComputeLaplacianEnergy(bilinear, contentX0, contentY0, contentX1, contentY1);
        }

        bool passed = leftMax <= 1 &&
                      rightMax <= 1 &&
                      filterMaxDiff > 5 &&
                      catmullRomEnergy > bilinearEnergy;

        string detail = string.Format(
            CultureInfo.InvariantCulture,
            "leftMax={0}, rightMax={1}, filterMaxDiff={2}, bilinearSharpness={3:F2}, catmullRomSharpness={4:F2}",
            leftMax,
            rightMax,
            filterMaxDiff,
            bilinearEnergy,
            catmullRomEnergy);

        RecordResult("DiagonalGrid_Pillarbox_CatmullRom", passed, detail);
    }

    // 约束后的几何必须逐项成立：约束分支确实被选中（widthConstrained），预期宽度是自然高度扣除上下黑边后的 16:9 宽度，
    // 实测控件宽度等于该预期，截图区域有效且水平居中，几何一律取自约束落位后的活状态。
    private void VerifyLetterboxWidthConstraintGeometry()
    {
        // 预期宽度：自然高度扣除上下黑边后按 16:9 取整，纯几何算式。
        int  expectedWidth        = (int)Math.Floor((_letterboxPlan.NaturalHeightPx - 2 * LetterboxConstraintPlan.BarPx) * 16.0 / 9.0);
        bool expectedPositive     = expectedWidth > 0;
        bool hasView              = _window.TryGetVideoViewScreenRect(out PixelPoint viewTopLeft, out int viewWidth, out int viewHeight);
        bool hasWindow            = _window.TryGetWindowScreenRect(out PixelPoint windowTopLeft, out int windowWidth, out int windowHeight);
        bool sizeApplied          = LetterboxWindowSizeApplied(out string sizeDetail);

        PixelRect view   = hasView ? new PixelRect(viewTopLeft.X, viewTopLeft.Y, viewWidth, viewHeight) : default;
        PixelRect window = hasWindow ? new PixelRect(windowTopLeft.X, windowTopLeft.Y, windowWidth, windowHeight) : default;

        // 自然宽高比必须允许约束：自然宽度不小于自然高度的 16/9，否则约束分支本就不该被选中。
        bool naturalAspectAllowsConstraint = _letterboxPlan.NaturalWidthPx > 0 &&
                                             _letterboxPlan.NaturalHeightPx > 0 &&
                                             _letterboxPlan.NaturalWidthPx * 9L >= _letterboxPlan.NaturalHeightPx * 16L;
        bool planWidthIsExpected = _letterboxPlan.ConstrainedWidthPx == expectedWidth;
        bool viewWidthIsIntended = hasView && viewWidth == expectedWidth;
        bool viewInsideWindow    = hasView && hasWindow && IsCaptureRegionValid(view, window, _letterboxPlan, true, out _);
        bool viewCentered        = viewInsideWindow && IsHorizontallyCentered(view, window, 1);

        bool passed = _letterboxWidthConstrained &&
                      sizeApplied &&
                      expectedPositive &&
                      naturalAspectAllowsConstraint &&
                      planWidthIsExpected &&
                      viewWidthIsIntended &&
                      viewInsideWindow &&
                      viewCentered;

        string detail = string.Format(
            CultureInfo.InvariantCulture,
            "widthConstrained={0}, naturalView={1}x{2} px, expectedWidth=floor(({2} - 2x{3}) x 16/9)={4} px, planConstrainedWidth={5} px, actualViewWidth={6} px, viewRect=({7},{8})-({9},{10}) {11}x{12} px, windowClientRect=({13},{14})-({15},{16}) {17}x{18} px, scaling={19}, naturalAspectAllowsConstraint={20}, planWidthIsExpected={21}, viewWidthIsIntended={22}, insideWindow={23}, centered={24}, windowSizeApplied={25} [{26}]",
            _letterboxWidthConstrained,
            _letterboxPlan.NaturalWidthPx,
            _letterboxPlan.NaturalHeightPx,
            LetterboxConstraintPlan.BarPx,
            expectedWidth,
            _letterboxPlan.ConstrainedWidthPx,
            viewWidth,
            view.X,
            view.Y,
            view.Right,
            view.Bottom,
            view.Width,
            view.Height,
            window.X,
            window.Y,
            window.Right,
            window.Bottom,
            window.Width,
            window.Height,
            _window.RenderScaling,
            naturalAspectAllowsConstraint,
            planWidthIsExpected,
            viewWidthIsIntended,
            viewInsideWindow,
            viewCentered,
            sizeApplied,
            sizeDetail);

        // 失败时给出首个不成立项的具体原因，便于从报告直接定位是窗口几何还是布局取整问题。
        if (passed)
        {
            RecordResult("DiagonalGrid_Letterbox_WidthConstraint", true, detail);
            return;
        }

        string reason = !_letterboxWidthConstrained     ? $"width constraint was not applied (natural view {_letterboxPlan.NaturalWidthPx}x{_letterboxPlan.NaturalHeightPx} px is not wider than 16:9, or the view has no valid size)"
                        : !sizeApplied                  ? $"window client size has not settled on the requested size ({sizeDetail})"
                        : !expectedPositive             ? $"natural height {_letterboxPlan.NaturalHeightPx} px cannot hold two {LetterboxConstraintPlan.BarPx} px bars"
                        : !naturalAspectAllowsConstraint ? $"natural view {_letterboxPlan.NaturalWidthPx}x{_letterboxPlan.NaturalHeightPx} px is not wider than 16:9"
                        : !planWidthIsExpected          ? $"plan width {_letterboxPlan.ConstrainedWidthPx} px differs from the computed {expectedWidth} px"
                        : !hasView                      ? "video view screen rectangle is unavailable"
                        : !viewWidthIsIntended          ? $"actual view width {viewWidth} px differs from the intended {expectedWidth} px"
                        : !viewInsideWindow             ? "video view rectangle does not lie inside the window client rectangle"
                        : LetterboxCenteringFailure;
        RecordResult("DiagonalGrid_Letterbox_WidthConstraint", false, detail + "; invalid: " + reason);
    }

    // Letterbox 像素验收：截图区域先经几何校验，无效时判失败且不采样；约束在 finally 中清除，校验抛异常或提前返回都不会残留。
    private void VerifyLetterbox()
    {
        try
        {
            VerifyLetterboxCore();
        }
        finally
        {
            _window.ResetVideoViewConstraint();
        }
    }

    private void VerifyLetterboxCore()
    {
        if (!TryValidateLetterboxCaptureRegion(out PixelPoint topLeft, out int width, out int height, out string geometryDetail))
        {
            RecordResult("DiagonalGrid_Letterbox_Geometry", false, geometryDetail);
            RecordResult("DiagonalGrid_Letterbox", false, $"not evaluated: invalid capture region ({geometryDetail})");
            return;
        }

        RecordResult("DiagonalGrid_Letterbox_Geometry", true, geometryDetail);

        CapturedImage capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DiagonalGridWidth, DiagonalGridHeight, capture.Width, capture.Height);

        int topBarHeight   = (int)MathF.Floor(rect.Y * capture.Height);
        int bottomBarStart = (int)MathF.Ceiling(rect.W * capture.Height);

        int topMax    = topBarHeight >= 6 ? SampleRegionMaxChannel(capture, 2, 2, capture.Width - 2, topBarHeight - 2) : 255;
        int bottomMax = capture.Height - bottomBarStart >= 6 ? SampleRegionMaxChannel(capture, 2, bottomBarStart + 2, capture.Width - 2, capture.Height - 2) : 255;

        int contentX0  = Math.Clamp((int)MathF.Ceiling(rect.X * capture.Width) + 2, 0, capture.Width - 1);
        int contentY0  = Math.Clamp((int)MathF.Ceiling(rect.Y * capture.Height) + 2, 0, capture.Height - 1);
        int contentX1  = Math.Clamp((int)MathF.Floor(rect.Z * capture.Width) - 2, contentX0 + 1, capture.Width);
        int contentY1  = Math.Clamp((int)MathF.Floor(rect.W * capture.Height) - 2, contentY0 + 1, capture.Height);
        int contentMax = SampleRegionMaxChannel(capture, contentX0, contentY0, contentX1, contentY1);

        // 黑边验收只在宽度约束生效的前提下有意义：没有约束时的自然黑边与约束后的上下黑边像素上无法区分。
        bool passed = _letterboxWidthConstrained &&
                      topBarHeight >= 6 &&
                      capture.Height - bottomBarStart >= 6 &&
                      topMax <= 1 &&
                      bottomMax <= 1 &&
                      contentMax >= 80;
        RecordResult(
            "DiagonalGrid_Letterbox",
            passed,
            $"view={capture.Width}x{capture.Height}, topBarH={topBarHeight}, topMax={topMax}, bottomMax={bottomMax}, contentMax={contentMax}, widthConstrained={_letterboxWidthConstrained}");
    }

    // 取窗口客户区与视频控件的屏幕矩形做截图区域校验；通过时返回可直接用于截图的左上角与尺寸。
    private bool TryValidateLetterboxCaptureRegion(out PixelPoint topLeft, out int width, out int height, out string detail)
    {
        topLeft = default;
        width   = 0;
        height  = 0;

        bool hasWindow = _window.TryGetWindowScreenRect(out PixelPoint windowTopLeft, out int windowWidth, out int windowHeight);
        bool hasView   = _window.TryGetVideoViewScreenRect(out topLeft, out width, out height);

        PixelRect window = hasWindow ? new PixelRect(windowTopLeft.X, windowTopLeft.Y, windowWidth, windowHeight) : default;
        PixelRect view   = hasView ? new PixelRect(topLeft.X, topLeft.Y, width, height) : default;

        // 取不到矩形时以默认矩形送入纯函数判定：窗口矩形为零即“窗口客户区不可用”，视频矩形为零即“视频控件矩形为空”。
        bool valid    = IsCaptureRegionValid(view, window, _letterboxPlan, _letterboxWidthConstrained, out string failure);
        bool centered = valid && IsHorizontallyCentered(view, window, 1);

        string geometry = string.Format(
            CultureInfo.InvariantCulture,
            "widthConstrained={0}, naturalView={1}x{2} px, intendedWidth={3} px, viewRect=({4},{5})-({6},{7}) {8}x{9} px, windowClientRect=({10},{11})-({12},{13}) {14}x{15} px, scaling={16}, insideWindow={17}, widthMatchesIntent={18}, centered={19}",
            _letterboxWidthConstrained,
            _letterboxPlan.NaturalWidthPx,
            _letterboxPlan.NaturalHeightPx,
            _letterboxPlan.ConstrainedWidthPx,
            view.X,
            view.Y,
            view.Right,
            view.Bottom,
            view.Width,
            view.Height,
            window.X,
            window.Y,
            window.Right,
            window.Bottom,
            window.Width,
            window.Height,
            _window.RenderScaling,
            valid,
            valid && (!_letterboxWidthConstrained || view.Width == _letterboxPlan.ConstrainedWidthPx),
            centered);

        detail = valid && centered
            ? geometry
            : geometry + "; invalid: " + (valid ? LetterboxCenteringFailure : failure);
        return valid && centered;
    }

    // 截图区域有效性判定（纯函数）：区域非空且完全落在窗口客户区内；施加了宽度约束时，视频控件宽度必须等于约束意图的物理宽度。
    private static bool IsCaptureRegionValid(PixelRect view, PixelRect window, LetterboxConstraintPlan plan, bool widthConstrained, out string failure)
    {
        failure = string.Empty;
        if (window.Width <= 0 || window.Height <= 0)
        {
            failure = "window client rectangle is unavailable";
            return false;
        }

        if (view.Width <= 0 || view.Height <= 0)
        {
            failure = $"video view rectangle is empty ({view.Width}x{view.Height} px)";
            return false;
        }

        if (view.X < window.X || view.Y < window.Y || view.Right > window.Right || view.Bottom > window.Bottom)
        {
            failure = $"video view rectangle ({view.X},{view.Y})-({view.Right},{view.Bottom}) lies outside the window client rectangle ({window.X},{window.Y})-({window.Right},{window.Bottom})";
            return false;
        }

        if (widthConstrained && view.Width != plan.ConstrainedWidthPx)
        {
            failure = $"constrained video width {view.Width} px does not equal the intended {plan.ConstrainedWidthPx} px (16:9 width of {plan.NaturalHeightPx} px height minus 2x{LetterboxConstraintPlan.BarPx} px bars)";
            return false;
        }

        return true;
    }

    // 视频控件是否在窗口客户区内水平居中：左右留白之差不超过 tolerancePx。
    private static bool IsHorizontallyCentered(PixelRect view, PixelRect window, int tolerancePx) =>
        Math.Abs((view.X - window.X) - (window.Right - view.Right)) <= tolerancePx;

    // 约束清除后的布局恢复验收：控件不再带任何约束，并重新横向填满窗口内容区（扣除根 Grid 的左右边距）。
    private void VerifyLetterboxConstraintReset()
    {
        bool constraintCleared = !_window.IsVideoViewConstraintActive;
        int  viewWidth         = 0;
        int  viewHeight        = 0;
        bool hasRects          = _window.TryGetWindowScreenRect(out _, out int windowWidth, out int windowHeight) &&
                                 _window.TryGetVideoViewScreenRect(out _, out viewWidth, out viewHeight);
        double scaling         = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;

        // 边距换算到物理像素后取整，与 Avalonia 布局对边距的取整方式一致。
        int  expectedViewWidth = hasRects ? windowWidth - (int)Math.Round(WindowContentSideMargin * scaling) : 0;
        int  widthDelta        = hasRects ? viewWidth - expectedViewWidth : int.MinValue;
        bool restored          = constraintCleared && hasRects && viewHeight > 0 && Math.Abs(widthDelta) <= 2;

        RecordResult(
            "LetterboxConstraintReset",
            restored,
            $"constraintCleared={constraintCleared}, view={viewWidth}x{viewHeight}, windowClient={windowWidth}x{windowHeight}, expectedViewWidth={expectedViewWidth} (±2 px), widthDelta={widthDelta}");
    }

    private void VerifySurfaceReattachRecovered()
    {
        CapturedImage capture = CaptureVideoView();
        int maxPixel          = SampleRegionMaxChannel(capture, 4, 4, capture.Width - 4, capture.Height - 4);
        bool passed           = _window.IsSurfaceAttached && maxPixel >= 80;

        RecordResult(
            "SurfaceReattach",
            passed,
            $"attached={_window.IsSurfaceAttached}, maxContentPixel={maxPixel}");
    }

    // statsResetObserved 为 false 表示分配统计未经表面重建清零、无法证明只覆盖当前配置，稳态零分配项按失败处理；context 追加在两条结果末尾。
    private void VerifySteadyStateAndValidation(string validationName, string zeroAllocName, string context, bool statsResetObserved)
    {
        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
        int  steadyFrames = _window.SteadyStateFrames;
        long maxAlloc     = _window.MaxAllocatedBytesSteadyState;
        long lastAlloc    = _window.AllocatedBytesLastFrame;

        bool validationPassed = diagnostics.ValidationErrorCount == 0 &&
                                diagnostics.ValidationWarningCount == 0 &&
                                string.IsNullOrEmpty(diagnostics.LastError);

        bool zeroAllocPassed = statsResetObserved &&
                               steadyFrames >= SteadyStateTargetFrames &&
                               maxAlloc == 0 &&
                               lastAlloc == 0;

        RecordResult(
            validationName,
            validationPassed,
            $"enabled={diagnostics.ValidationEnabled}, errors={diagnostics.ValidationErrorCount}, warnings={diagnostics.ValidationWarningCount}, lastError=\"{diagnostics.LastError ?? "none"}\"{context}");

        RecordResult(
            zeroAllocName,
            zeroAllocPassed,
            $"steadyFrames={steadyFrames}, maxAlloc={maxAlloc} B, lastAlloc={lastAlloc} B, native16Bit={diagnostics.Native16BitTextureSupported}, uploadPath=\"{diagnostics.ActiveUploadPath}\", presentedFrames={diagnostics.PresentedFrameCount}{context}");
    }

    // HDR 验收的场景守卫：采样之前先以活的帧描述符与引擎渲染选项对照场景常量逐字段断言，并确认切换后的呈现证据。
    // 期望值一律由场景常量经 Core 的 CPU 参考管线生成，再辅以不依赖参考实现的方向性与绝对上界断言。

    // PQ 阶梯场景预期的帧侧状态：1280×720、BT.2020 矩阵与原色、PQ 传输函数、Limited 范围，MaxCLL 与母版峰值均为 10000 nits。
    private static HdrFrameExpectation CreatePqFrameExpectation(PixelFormat format) =>
        new(HdrChartWidth, HdrChartHeight, format, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
            MaxContentLightLevel: 10000f, MasteringDisplayMaxLuminance: 10000f);

    // HLG 测试图场景预期的帧侧状态：1280×720、BT.2020 矩阵与原色、HLG 传输函数、Limited 范围，不带 HDR 静态元数据。
    private static HdrFrameExpectation CreateHlgFrameExpectation(PixelFormat format) =>
        new(HdrChartWidth, HdrChartHeight, format, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Hlg, ColorRange.Limited,
            MaxContentLightLevel: 0f, MasteringDisplayMaxLuminance: 0f);

    // 读取活对象（MainWindow 当前描述符、引擎 RenderOptions 与上传路径诊断、引擎已呈现帧计数）做场景守卫判定并记录独立检查项；
    // 未通过时该场景的全部检查项按失败记录且不采样，返回 false。
    private bool VerifyHdrStateGuard(HdrScene scene, bool requirePresentation)
    {
        long presentedAtSwitch = _presentedFramesAtSceneSwitch;
        long presentedNow      = _window.Engine.PresentedFrameCount;
        HdrSceneGuardResult result = EvaluateHdrSceneGuard(
            _window.LastSubmittedDescriptor,
            _window.Engine.RenderOptions,
            _window.Engine.Diagnostics.ActiveUploadPath,
            presentedAtSwitch,
            presentedNow,
            requirePresentation,
            scene);

        string presentation = requirePresentation
            ? $"presentedAtSwitch={presentedAtSwitch}, presentedNow={presentedNow} (need >= {MinPresentedFramesAfterSwitch} since the switch)"
            : $"presentedAtSwitch={presentedAtSwitch}, presentedNow={presentedNow} (not required)";
        RecordResult(
            scene.StepName + "_StateGuard",
            result.MaySample,
            string.Format(
                CultureInfo.InvariantCulture,
                "mismatchedFields={0}{1}, {2}, presentedSinceSwitch={3}, engineHoldsSceneFrame={4}, uploadPath=\"{5}\"",
                result.MismatchCount,
                result.MismatchCount == 0 ? string.Empty : " [" + result.Differences + "]",
                presentation,
                result.PresentedSinceSwitch,
                result.EngineHoldsSceneFrame,
                result.UploadPath));

        if (result.MaySample) return true;

        RecordSceneSkipped(scene, result.SkipReason);
        return false;
    }

    // 场景守卫判定（纯函数）：逐字段比较活状态与场景常量，判定切换后的呈现证据，并核对引擎上传路径与场景位深是否自洽。
    private static HdrSceneGuardResult EvaluateHdrSceneGuard(
        VideoFrameDescriptor liveFrame, VideoRenderOptions liveOptions, string uploadPath,
        long presentedAtSwitch, long presentedNow, bool requirePresentation, HdrScene scene)
    {
        StringBuilder differences = new();
        int           mismatchCount = CompareHdrSceneState(liveFrame, liveOptions, scene, differences);

        return new HdrSceneGuardResult(
            mismatchCount,
            differences.ToString(),
            presentedNow - presentedAtSwitch,
            !requirePresentation || HasPresentedSinceSwitch(presentedAtSwitch, presentedNow, MinPresentedFramesAfterSwitch),
            MatchesUploadPath(uploadPath, scene.Frame.PixelFormat),
            uploadPath);
    }

    // 逐字段比较活渲染状态与场景预期；不一致的字段按“字段: expected=预期 actual=实际”追加到 differences，返回不一致的字段数。
    private static int CompareHdrSceneState(VideoFrameDescriptor liveFrame, VideoRenderOptions liveOptions, HdrScene scene, StringBuilder differences)
    {
        HdrFrameExpectation expected     = scene.Frame;
        int                mismatchCount = 0;

        void Report(string field, object expectedValue, object actualValue)
        {
            if (mismatchCount++ > 0) differences.Append("; ");
            differences.Append(field)
                       .Append(": expected=").Append(Convert.ToString(expectedValue, CultureInfo.InvariantCulture))
                       .Append(" actual=").Append(Convert.ToString(actualValue, CultureInfo.InvariantCulture));
        }

        if (liveFrame.Width != expected.Width) Report("width", expected.Width, liveFrame.Width);
        if (liveFrame.Height != expected.Height) Report("height", expected.Height, liveFrame.Height);
        if (liveFrame.PixelFormat != expected.PixelFormat) Report("pixelFormat", expected.PixelFormat, liveFrame.PixelFormat);
        if (liveFrame.ColorMatrix != expected.ColorMatrix) Report("colorMatrix", expected.ColorMatrix, liveFrame.ColorMatrix);
        if (liveFrame.ColorPrimaries != expected.ColorPrimaries) Report("colorPrimaries", expected.ColorPrimaries, liveFrame.ColorPrimaries);
        if (liveFrame.TransferFunction != expected.TransferFunction) Report("transfer", expected.TransferFunction, liveFrame.TransferFunction);
        if (liveFrame.ColorRange != expected.ColorRange) Report("range", expected.ColorRange, liveFrame.ColorRange);
        if (liveFrame.HdrMetadata.MaxContentLightLevel != expected.MaxContentLightLevel)
            Report("maxContentLightLevel", expected.MaxContentLightLevel, liveFrame.HdrMetadata.MaxContentLightLevel);
        if (liveFrame.HdrMetadata.MasteringDisplayMaxLuminance != expected.MasteringDisplayMaxLuminance)
            Report("masteringDisplayMaxLuminance", expected.MasteringDisplayMaxLuminance, liveFrame.HdrMetadata.MasteringDisplayMaxLuminance);

        SandboxHdrOptions options = scene.Options;
        if (liveOptions.PeakNits != options.PeakNits) Report("peakNits", options.PeakNits, liveOptions.PeakNits);
        if (liveOptions.TargetNits != options.TargetNits) Report("targetNits", options.TargetNits, liveOptions.TargetNits);
        if (liveOptions.TargetTransfer != options.TargetTransfer) Report("targetTransfer", options.TargetTransfer, liveOptions.TargetTransfer);
        if (liveOptions.ToneMappingEnabled != options.ToneMappingEnabled) Report("toneMappingEnabled", options.ToneMappingEnabled, liveOptions.ToneMappingEnabled);
        if (liveOptions.OverrideContentPeakNits != options.OverridePeakNits) Report("overrideContentPeakNits", options.OverridePeakNits, liveOptions.OverrideContentPeakNits);

        return mismatchCount;
    }

    // 呈现证据判定（纯函数）：切换时刻到当前的已呈现帧数增量达到 minFrames，即认为两个在途帧槽都已用当前场景的帧完成呈现并再多呈交一帧。
    // 引擎只在 vkQueuePresentKHR 返回 Success / Suboptimal 时递增该计数且永不清零，未呈现就返回的帧不计数；
    // 增量为 0（表面重建、呈现失败或未在渲染）或为负（计数倒退）都说明切换后没有足够的呈现证据。
    private static bool HasPresentedSinceSwitch(long presentedAtSwitch, long presentedNow, long minFrames) =>
        presentedNow - presentedAtSwitch >= minFrames;

    // 引擎上传路径诊断与场景位深是否自洽：8-bit 帧只走 R8_UNORM，10-bit 帧走 R16_UNORM 原生或 R8G8_UNORM 回退路径。
    private static bool MatchesUploadPath(string uploadPath, PixelFormat pixelFormat) =>
        pixelFormat switch
        {
            PixelFormat.Yuv420P or PixelFormat.Nv12 => string.Equals(uploadPath, "R8_UNORM", StringComparison.Ordinal),
            _ => uploadPath.StartsWith("R16_UNORM", StringComparison.Ordinal) || uploadPath.StartsWith("R8G8_UNORM", StringComparison.Ordinal),
        };

    // 场景守卫未通过：该场景的全部检查项按失败记录且不采样，保持各步骤的报告行集合稳定。
    private void RecordSceneSkipped(HdrScene scene, string reason)
    {
        foreach (string resultName in scene.ResultNames)
            RecordResult(resultName, false, $"not evaluated: {reason}");
    }

    // 场景守卫通过后才截图并测量灰阶；守卫未过（已记录失败）或视频控件矩形无效时不采样并返回 false。
    private bool TryCaptureHdrScene(HdrScene scene, out CapturedImage capture, out GrayCode[] measured)
    {
        capture = default;
        measured = [];

        if (!VerifyHdrStateGuard(scene, requirePresentation: true))
            return false;

        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordSceneSkipped(scene, "video view screen rectangle is unavailable");
            return false;
        }

        capture  = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        measured = MeasureHdrStepGrays(capture, GetHdrStepCount(scene.Pattern));
        return true;
    }

    private static int GetHdrStepCount(SandboxPattern pattern) =>
        pattern == SandboxPattern.HlgTestChart ? SyntheticTestBench.HlgStepCount : SyntheticTestBench.PqStepCount;

    private void VerifyHdrPqBaseline(HdrScene scene)
    {
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] reference       = ComputePqReferenceCodes(scene.Frame, scene.Options);
        int   blackMax        = MeasureHdrBlackBandMax(capture);

        RecordResult(
            "HdrPq14Step_DarkNotGray",
            blackMax <= 2 && measured[0].Max <= 2,
            $"blackBandMax={blackMax}, step0={FormatGrayCode(measured[0])} (expected <= 2)");

        (int overallMaxDiff, int overallSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);
        int darkMidMaxDiff = MeasureGrayAccuracy(measured, reference, 1, PqStep100Nits).MaxChannelDiff;
        RecordResult(
            "HdrPq14Step_Accuracy",
            overallMaxDiff <= HdrGrayTolerance && darkMidMaxDiff <= HdrGrayTolerance && overallSpread <= HdrGrayChannelSpreadTolerance,
            string.Format(
                CultureInfo.InvariantCulture,
                "peak={0} -> target={1} nits, toneMap={2}, maxDiff={3}, maxChannelSpread={4} (tolerance {5}), darkMidMaxDiff(1..100nits)={6} (tolerance {7}), steps(nits=measured/ref)=[{8}]",
                scene.Options.PeakNits,
                scene.Options.TargetNits,
                scene.Options.ToneMappingEnabled,
                overallMaxDiff,
                overallSpread,
                HdrGrayChannelSpreadTolerance,
                darkMidMaxDiff,
                HdrGrayTolerance,
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference)));

        // 高光不过早饱和：400 / 1000 / 2000 nits 的码值上界依次取 235 / 250 / 253（CPU 参考值 219 / 241 / 250），源峰值 10000 nits 接近纯白；
        // 4000 与 10000 nits 两阶还必须可分辨（CPU 参考 254 / 255），两阶同为 255 说明高光被硬切。
        int[] means                  = ToMeanCodes(measured);
        bool  monotonic              = IsMonotonicRamp(means, reference);
        bool  topPairDistinguishable = AreTopHighlightStepsDistinguishable(measured, reference);
        bool  highlightOk            = monotonic &&
                                       topPairDistinguishable &&
                                       measured[PqStep400Nits].Max <= 235 &&
                                       measured[PqStep1000Nits].Max <= 250 &&
                                       measured[PqStep2000Nits].Max <= 253 &&
                                       measured[PqStep10000Nits].Min >= 252;
        RecordResult(
            "HdrPq14Step_HighlightRollOff",
            highlightOk,
            string.Format(
                CultureInfo.InvariantCulture,
                "monotonic={0}, topPairDistinguishable={1}, highlightCeiling=[400:{2}<=235 1000:{3}<=250 2000:{4}<=253 10000:{5}>=252], keySteps(measured/ref)=[0nits:{6}/{7} 100nits:{8}/{9} 203nits:{10}/{11} 1000nits:{12}/{13} 4000nits:{14}/{15} 10000nits:{16}/{17}]",
                monotonic,
                topPairDistinguishable,
                measured[PqStep400Nits].Max,
                measured[PqStep1000Nits].Max,
                measured[PqStep2000Nits].Max,
                measured[PqStep10000Nits].Min,
                FormatGrayCode(measured[0]),
                reference[0],
                FormatGrayCode(measured[PqStep100Nits]),
                reference[PqStep100Nits],
                FormatGrayCode(measured[PqStep203Nits]),
                reference[PqStep203Nits],
                FormatGrayCode(measured[PqStep1000Nits]),
                reference[PqStep1000Nits],
                FormatGrayCode(measured[PqStep4000Nits]),
                reference[PqStep4000Nits],
                FormatGrayCode(measured[PqStep10000Nits]),
                reference[PqStep10000Nits]));

        Vector3[] patches        = MeasureHdrColorPatches(capture);
        Vector3[] patchReference = ComputePqPatchReference(scene.Frame, scene.Options);
        int       patchMaxDiff   = MaxChannelDiff(patches, patchReference);
        bool      hueConsistent  = AreHdrPatchHuesConsistent(patches);
        RecordResult(
            "HdrPq_ColorPatches",
            patchMaxDiff <= HdrColorTolerance && hueConsistent,
            string.Format(
                CultureInfo.InvariantCulture,
                "maxDiff={0} (tolerance {1}), hueConsistent={2}, patches=[{3}] (ref [{4}])",
                patchMaxDiff,
                HdrColorTolerance,
                hueConsistent,
                FormatPatches(patches),
                FormatPatches(patchReference)));
    }

    private void VerifyHdrPqP010(HdrScene scene)
    {
        const string resultName = "HdrPq14Step_P010";
        if (!TryCaptureHdrScene(scene, out _, out GrayCode[] measured)) return;

        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);
        bool monotonic              = IsMonotonicRamp(ToMeanCodes(measured), reference);
        bool topPairDistinguishable = AreTopHighlightStepsDistinguishable(measured, reference);

        RecordResult(
            resultName,
            maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && monotonic && topPairDistinguishable,
            string.Format(
                CultureInfo.InvariantCulture,
                "uploadPath=\"{0}\", maxDiff={1} (tolerance {2}), maxChannelSpread={3} (tolerance {4}), monotonic={5}, topPairDistinguishable={6}, steps(nits=measured/ref)=[{7}]",
                _window.Engine.Diagnostics.ActiveUploadPath,
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                monotonic,
                topPairDistinguishable,
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference)));
    }

    private void VerifyHdrHlgChart(HdrScene scene)
    {
        string rampName = scene.ResultNames[0];
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] reference = ComputeHlgReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);
        bool monotonic = IsMonotonicRamp(ToMeanCodes(measured), reference);

        RecordResult(
            rampName,
            maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && monotonic,
            string.Format(
                CultureInfo.InvariantCulture,
                "maxDiffVsRef={0} (tolerance {1}), maxChannelSpread={2} (tolerance {3}), monotonic={4}, steps(scene=measured/ref)=[{5}]",
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                monotonic,
                FormatStepComparison(SyntheticTestBench.HlgStepSceneLinear, measured, reference)));

        Vector3[] bars         = MeasureHdrColorPatches(capture);
        Vector3[] barReference = ComputeHlgPatchReference(scene.Frame, scene.Options);
        int  barMaxDiff        = MaxChannelDiff(bars, barReference);
        bool hueConsistent     = AreHdrPatchHuesConsistent(bars);
        RecordResult(
            "HdrHlg_ColorBars",
            barMaxDiff <= HdrColorTolerance && hueConsistent,
            string.Format(
                CultureInfo.InvariantCulture,
                "maxDiff={0} (tolerance {1}), hueConsistent={2}, bars=[{3}] (ref [{4}])",
                barMaxDiff,
                HdrColorTolerance,
                hueConsistent,
                FormatPatches(bars),
                FormatPatches(barReference)));
    }

    private CapturedImage CaptureVideoView()
    {
        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
            throw new InvalidOperationException("VideoView screen rectangle is unavailable.");

        return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
    }

    private static SmpteMetrics MeasureSmpte(CapturedImage capture, in HdrToneMapParameters toneMapParameters = default)
    {
        Vector4 rect  = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, capture.Width, capture.Height);
        float contentX = rect.X * capture.Width;
        float contentY = rect.Y * capture.Height;
        float contentW = (rect.Z - rect.X) * capture.Width;
        float contentH = (rect.W - rect.Y) * capture.Height;

        int maxBarDiff = 0;
        for (int i = 0; i < SyntheticTestBench.SmpteBarCount; i++)
        {
            int cx = (int)MathF.Round(contentX + ((i + 0.5f) / SyntheticTestBench.SmpteBarCount) * contentW);
            int cy = (int)MathF.Round(contentY + 0.35f * contentH);
            Vector3 actual      = Sample5x5AverageRgb(capture, cx, cy);
            Vector3 expectedRgb = SyntheticTestBench.GetSmpteBarRgb(i);
            // 源色域或传输函数与目标 BT.709/sRGB 不一致时，管线会经过色域/传输变换，期望彩条同步经 CPU 参考变换。
            if (toneMapParameters.NeedsPass)
                expectedRgb = ColorPipelineMath.TransformHdrToSdr(expectedRgb, in toneMapParameters);

            Vector3 expected = expectedRgb * 255f;

            int dr = (int)MathF.Round(MathF.Abs(actual.X - expected.X));
            int dg = (int)MathF.Round(MathF.Abs(actual.Y - expected.Y));
            int db = (int)MathF.Round(MathF.Abs(actual.Z - expected.Z));
            maxBarDiff = Math.Max(maxBarDiff, Math.Max(dr, Math.Max(dg, db)));
        }

        int blackX = (int)MathF.Round(contentX + (0.5f / 4f) * contentW);
        int whiteX = (int)MathF.Round(contentX + (3.5f / 4f) * contentW);
        int rampY  = (int)MathF.Round(contentY + 0.88f * contentH);

        Vector3 blackAvg = Sample5x5AverageRgb(capture, blackX, rampY);
        Vector3 whiteAvg = Sample5x5AverageRgb(capture, whiteX, rampY);

        int blackMax = (int)MathF.Round(MathF.Max(blackAvg.X, MathF.Max(blackAvg.Y, blackAvg.Z)));
        int whiteMin = (int)MathF.Round(MathF.Min(whiteAvg.X, MathF.Min(whiteAvg.Y, whiteAvg.Z)));

        return new SmpteMetrics(maxBarDiff, blackMax, whiteMin);
    }

    private static (int InteriorMaxDiff, int FullMaxDiff, double Rmse) CompareSmpteCaptures(
        CapturedImage native,
        CapturedImage fallback)
    {
        Vector4 rect  = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, native.Width, native.Height);
        int x0 = Math.Clamp((int)MathF.Ceiling(rect.X * native.Width) + 2, 0, native.Width - 1);
        int y0 = Math.Clamp((int)MathF.Ceiling(rect.Y * native.Height) + 2, 0, native.Height - 1);
        int x1 = Math.Clamp((int)MathF.Floor(rect.Z * native.Width) - 2, x0 + 1, native.Width);
        int y1 = Math.Clamp((int)MathF.Floor(rect.W * native.Height) - 2, y0 + 1, native.Height);

        int fullMaxDiff = 0;
        double sumSq    = 0;
        long sampleCount = 0;

        for (int y = y0; y < y1; y++)
        {
            int rowOffset = y * native.Width * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int diff = Math.Abs(native.BgraPixels[idx + c] - fallback.BgraPixels[idx + c]);
                    if (diff > fullMaxDiff) fullMaxDiff = diff;
                    sumSq += (double)diff * diff;
                    sampleCount++;
                }
            }
        }

        float contentX = rect.X * native.Width;
        float contentY = rect.Y * native.Height;
        float contentW = (rect.Z - rect.X) * native.Width;
        float contentH = (rect.W - rect.Y) * native.Height;

        int barY0 = Math.Clamp((int)MathF.Ceiling(contentY + 0.05f * contentH), y0, y1 - 1);
        int barY1 = Math.Clamp((int)MathF.Floor(contentY + 0.70f * contentH), barY0 + 1, y1);
        int interiorMaxDiff = 0;

        for (int bar = 0; bar < SyntheticTestBench.SmpteBarCount; bar++)
        {
            int bx0 = Math.Clamp((int)MathF.Ceiling(contentX + (bar / (float)SyntheticTestBench.SmpteBarCount) * contentW) + 8, x0, x1 - 1);
            int bx1 = Math.Clamp((int)MathF.Floor(contentX + ((bar + 1) / (float)SyntheticTestBench.SmpteBarCount) * contentW) - 8, bx0 + 1, x1);

            for (int y = barY0; y < barY1; y++)
            {
                int rowOffset = y * native.Width * 4;
                for (int x = bx0; x < bx1; x++)
                {
                    int idx = rowOffset + x * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        int diff = Math.Abs(native.BgraPixels[idx + c] - fallback.BgraPixels[idx + c]);
                        if (diff > interiorMaxDiff) interiorMaxDiff = diff;
                    }
                }
            }
        }

        double rmse = sampleCount > 0 ? Math.Sqrt(sumSq / sampleCount) : double.MaxValue;
        return (interiorMaxDiff, fullMaxDiff, rmse);
    }

    private static Vector3 Sample5x5AverageRgb(CapturedImage image, int centerX, int centerY)
    {
        float sumR = 0f;
        float sumG = 0f;
        float sumB = 0f;
        int count  = 0;

        for (int dy = -2; dy <= 2; dy++)
        {
            int y = Math.Clamp(centerY + dy, 0, image.Height - 1);
            int rowOffset = y * image.Width * 4;
            for (int dx = -2; dx <= 2; dx++)
            {
                int x   = Math.Clamp(centerX + dx, 0, image.Width - 1);
                int idx = rowOffset + x * 4;
                sumB += image.BgraPixels[idx];
                sumG += image.BgraPixels[idx + 1];
                sumR += image.BgraPixels[idx + 2];
                count++;
            }
        }

        return new Vector3(sumR / count, sumG / count, sumB / count);
    }

    private static int SampleRegionMaxChannel(CapturedImage image, int x0, int y0, int x1, int y1)
    {
        int clampedX0 = Math.Clamp(x0, 0, image.Width - 1);
        int clampedY0 = Math.Clamp(y0, 0, image.Height - 1);
        int clampedX1 = Math.Clamp(x1, clampedX0 + 1, image.Width);
        int clampedY1 = Math.Clamp(y1, clampedY0 + 1, image.Height);

        int maxChannel = 0;
        for (int y = clampedY0; y < clampedY1; y++)
        {
            int rowOffset = y * image.Width * 4;
            for (int x = clampedX0; x < clampedX1; x++)
            {
                int idx = rowOffset + x * 4;
                int b   = image.BgraPixels[idx];
                int g   = image.BgraPixels[idx + 1];
                int r   = image.BgraPixels[idx + 2];
                int m   = Math.Max(r, Math.Max(g, b));
                if (m > maxChannel) maxChannel = m;
            }
        }

        return maxChannel;
    }

    private static int ComputeRegionMaxDiff(CapturedImage a, CapturedImage b, int x0, int y0, int x1, int y1)
    {
        int maxDiff = 0;
        for (int y = y0; y < y1; y++)
        {
            int rowOffset = y * a.Width * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int diff = Math.Abs(a.BgraPixels[idx + c] - b.BgraPixels[idx + c]);
                    if (diff > maxDiff) maxDiff = diff;
                }
            }
        }

        return maxDiff;
    }

    private static double ComputeLaplacianEnergy(CapturedImage image, int x0, int y0, int x1, int y1)
    {
        int startX = Math.Max(x0, 1);
        int startY = Math.Max(y0, 1);
        int endX   = Math.Min(x1, image.Width - 1);
        int endY   = Math.Min(y1, image.Height - 1);

        double sum = 0;
        long count = 0;
        int stride = image.Width * 4;

        for (int y = startY; y < endY; y++)
        {
            for (int x = startX; x < endX; x++)
            {
                double center = SampleLuma(image.BgraPixels, y * stride + x * 4);
                double left   = SampleLuma(image.BgraPixels, y * stride + (x - 1) * 4);
                double right  = SampleLuma(image.BgraPixels, y * stride + (x + 1) * 4);
                double top    = SampleLuma(image.BgraPixels, (y - 1) * stride + x * 4);
                double bottom = SampleLuma(image.BgraPixels, (y + 1) * stride + x * 4);

                double laplacian = 4.0 * center - left - right - top - bottom;
                sum += Math.Abs(laplacian);
                count++;
            }
        }

        return count > 0 ? sum / count : 0;
    }

    private static double SampleLuma(byte[] bgra, int offset) =>
        0.2126 * bgra[offset + 2] + 0.7152 * bgra[offset + 1] + 0.0722 * bgra[offset];

    // HDR 截屏测量与 CPU 参考。

    // 截屏中 16:9 内容矩形的像素位置与尺寸。
    private static (float X, float Y, float Width, float Height) GetHdrContentRect(CapturedImage capture)
    {
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(HdrChartWidth, HdrChartHeight, capture.Width, capture.Height);
        return (rect.X * capture.Width, rect.Y * capture.Height, (rect.Z - rect.X) * capture.Width, (rect.W - rect.Y) * capture.Height);
    }

    // 采样第 bandIndex 条竖带中心（5×5 均值）；bandCount 为顶区阶梯数或底区色块数。
    private static Vector3 SampleHdrBand(CapturedImage capture, int bandIndex, int bandCount, float verticalFraction)
    {
        (float x, float y, float width, float height) = GetHdrContentRect(capture);
        int centerX = (int)MathF.Round(x + ((bandIndex + 0.5f) / bandCount) * width);
        int centerY = (int)MathF.Round(y + verticalFraction * height);
        return Sample5x5AverageRgb(capture, centerX, centerY);
    }

    // 各竖带中心的三通道 8-bit 码值（5×5 均值逐通道四舍五入）。与参考值的比较必须逐通道进行：先平均成单一亮度会掩盖灰阶偏色。
    private static GrayCode[] MeasureHdrStepGrays(CapturedImage capture, int stepCount)
    {
        GrayCode[] codes = new GrayCode[stepCount];
        for (int i = 0; i < stepCount; i++)
        {
            Vector3 rgb = SampleHdrBand(capture, i, stepCount, HdrTopRegionFraction);
            codes[i]    = new GrayCode((int)MathF.Round(rgb.X), (int)MathF.Round(rgb.Y), (int)MathF.Round(rgb.Z));
        }

        return codes;
    }

    // 只供场景之间的相对比较（趋势、开关对照）使用的亮度码值：三通道均值的四舍五入。
    private static int[] ToMeanCodes(ReadOnlySpan<GrayCode> codes)
    {
        int[] means = new int[codes.Length];
        for (int i = 0; i < codes.Length; i++)
            means[i] = codes[i].Mean;

        return means;
    }

    // [startIndex, endIndex] 闭区间内各阶 R、G、B 各自与参考码值的最大误差，以及中性灰三通道的最大互差；索引超出长度时自动截断。
    private static (int MaxChannelDiff, int MaxChannelSpread) MeasureGrayAccuracy(
        ReadOnlySpan<GrayCode> measured, ReadOnlySpan<int> reference, int startIndex, int endIndex)
    {
        int maxDiff   = 0;
        int maxSpread = 0;
        int last      = Math.Min(endIndex, Math.Min(measured.Length, reference.Length) - 1);
        for (int i = Math.Max(startIndex, 0); i <= last; i++)
        {
            maxDiff   = Math.Max(maxDiff, Math.Max(Math.Abs(measured[i].R - reference[i]),
                                                   Math.Max(Math.Abs(measured[i].G - reference[i]), Math.Abs(measured[i].B - reference[i]))));
            maxSpread = Math.Max(maxSpread, measured[i].Spread);
        }

        return (maxDiff, maxSpread);
    }

    // 最左侧 0 nits 阶整块的通道最大值（四周各留 2 像素避开阶梯与区域边界），用于确认暗部整块不发灰。
    private static int MeasureHdrBlackBandMax(CapturedImage capture)
    {
        (float x, float y, float width, float height) = GetHdrContentRect(capture);
        float topFraction = SyntheticTestBench.GetHdrChartTopHeight(HdrChartHeight) / (float)HdrChartHeight;
        return SampleRegionMaxChannel(capture,
                                      (int)MathF.Ceiling(x + 2f),
                                      (int)MathF.Ceiling(y + 2f),
                                      (int)MathF.Floor(x + width / SyntheticTestBench.PqStepCount - 2f),
                                      (int)MathF.Floor(y + topFraction * height - 2f));
    }

    private static Vector3[] MeasureHdrColorPatches(CapturedImage capture)
    {
        Vector3[] patches = new Vector3[SyntheticTestBench.HdrColorPatchCount];
        for (int i = 0; i < patches.Length; i++)
            patches[i] = SampleHdrBand(capture, i, SyntheticTestBench.HdrColorPatchCount, HdrBottomRegionFraction);

        return patches;
    }

    private static VideoRenderOptions BuildHdrRenderOptions(SandboxHdrOptions hdrOptions) => new(ScalingFilter.CatmullRom)
    {
        PeakNits                = hdrOptions.PeakNits,
        TargetNits              = hdrOptions.TargetNits,
        TargetTransfer          = hdrOptions.TargetTransfer,
        ToneMappingEnabled      = hdrOptions.ToneMappingEnabled,
        OverrideContentPeakNits = hdrOptions.OverridePeakNits,
    };

    // 参考值只由场景常量生成：帧描述符取写死的帧侧预期（像素格式不影响参考值），调优值即场景定义的取值，不读取任何活对象。
    private static HdrToneMapParameters ComputeHdrParameters(HdrFrameExpectation frame, SandboxHdrOptions options) =>
        ColorPipelineMath.ComputeHdrToneMapParameters(frame.ToDescriptor(), BuildHdrRenderOptions(options));

    // 以 Core 的 CPU 参考管线（逆传输函数、色调映射、色域映射与目标 OETF）逐阶求期望的 8-bit 灰度码值。
    // 参考只由传入的场景帧侧预期与调优取值生成，不绑定任何静态参考帧。
    private static int[] ComputePqReferenceCodes(HdrFrameExpectation frame, SandboxHdrOptions options)
    {
        HdrToneMapParameters parameters = ComputeHdrParameters(frame, options);
        int[] codes = new int[SyntheticTestBench.PqStepCount];
        for (int i = 0; i < codes.Length; i++)
        {
            float pqCode = ColorPipelineMath.PqOetf(SyntheticTestBench.GetPqStepNits(i));
            codes[i]     = To8BitCode(ColorPipelineMath.TransformHdrToSdr(new Vector3(pqCode), in parameters).X);
        }

        return codes;
    }

    private static int[] ComputeHlgReferenceCodes(HdrFrameExpectation frame, SandboxHdrOptions options)
    {
        HdrToneMapParameters parameters = ComputeHdrParameters(frame, options);
        int[] codes = new int[SyntheticTestBench.HlgStepCount];
        for (int i = 0; i < codes.Length; i++)
        {
            float hlgSignal = ColorPipelineMath.HlgOetf(SyntheticTestBench.GetHlgStepSceneLinear(i));
            codes[i]        = To8BitCode(ColorPipelineMath.TransformHdrToSdr(new Vector3(hlgSignal), in parameters).X);
        }

        return codes;
    }

    // 底区色块的期望 8-bit RGB：PQ 色块由绝对亮度 nits 经 PQ OETF、HLG 彩条由场景线性光经 HLG OETF 进入同一参考管线。
    private static Vector3[] ComputeHdrPatchReference(
        HdrFrameExpectation frame,
        SandboxHdrOptions options,
        Func<int, Vector3> sourceNonLinearRgb)
    {
        HdrToneMapParameters parameters = ComputeHdrParameters(frame, options);
        Vector3[] reference = new Vector3[SyntheticTestBench.HdrColorPatchCount];
        for (int i = 0; i < reference.Length; i++)
            reference[i] = ColorPipelineMath.TransformHdrToSdr(sourceNonLinearRgb(i), in parameters) * 255f;

        return reference;
    }

    // 以指定的帧侧预期生成 PQ 底区色块的期望 8-bit RGB。
    private static Vector3[] ComputePqPatchReference(HdrFrameExpectation frame, SandboxHdrOptions options) =>
        ComputeHdrPatchReference(frame, options, i =>
        {
            Vector3 nits = SyntheticTestBench.GetPqColorPatchLinearNits(i);
            return new Vector3(ColorPipelineMath.PqOetf(nits.X), ColorPipelineMath.PqOetf(nits.Y), ColorPipelineMath.PqOetf(nits.Z));
        });

    private static Vector3[] ComputeHlgPatchReference(HdrFrameExpectation frame, SandboxHdrOptions options) =>
        ComputeHdrPatchReference(frame, options, i =>
        {
            Vector3 sceneLinear = SyntheticTestBench.GetHlgColorPatchSceneLinear(i);
            return new Vector3(ColorPipelineMath.HlgOetf(sceneLinear.X), ColorPipelineMath.HlgOetf(sceneLinear.Y), ColorPipelineMath.HlgOetf(sceneLinear.Z));
        });

    private static int To8BitCode(float normalized) => (int)MathF.Round(normalized * 255f);

    private static int MaxChannelDiff(ReadOnlySpan<Vector3> measured, ReadOnlySpan<Vector3> reference)
    {
        int max = 0;
        for (int i = 0; i < measured.Length && i < reference.Length; i++)
            max = Math.Max(max, PatchMaxChannelDiff(measured[i], reference[i]));

        return max;
    }

    // 单个色块 R、G、B 各自与期望码值（四舍五入到 8-bit）的最大误差。
    private static int PatchMaxChannelDiff(Vector3 measured, Vector3 expected) =>
        Math.Max(Math.Abs((int)MathF.Round(measured.X) - (int)MathF.Round(expected.X)),
                 Math.Max(Math.Abs((int)MathF.Round(measured.Y) - (int)MathF.Round(expected.Y)),
                          Math.Abs((int)MathF.Round(measured.Z) - (int)MathF.Round(expected.Z))));

    // 相邻阶梯码值须非递减（容忍 1 码的量化或抖动噪声）；CPU 参考值相差 3 码以上的相邻阶梯在 8-bit 下可分辨，还须严格递增。
    private static bool IsMonotonicRamp(ReadOnlySpan<int> measured, ReadOnlySpan<int> reference)
    {
        for (int i = 1; i < measured.Length; i++)
        {
            if (measured[i] < measured[i - 1] - 1) return false;
            if (reference[i] - reference[i - 1] >= 3 && measured[i] <= measured[i - 1]) return false;
        }

        return true;
    }

    // 4000 与 10000 nits 两阶的可分辨性：CPU 参考必须严格递增（参考自身分不开两阶同样判失败），实测也须严格递增；
    // 两阶同为 255 说明源峰值附近的高光层次被硬切。
    private static bool AreTopHighlightStepsDistinguishable(ReadOnlySpan<GrayCode> measured, ReadOnlySpan<int> reference) =>
        reference[PqStep4000Nits] < reference[PqStep10000Nits] &&
        measured[PqStep4000Nits].Max < measured[PqStep10000Nits].Min;

    // 色相健全性与幅度无关：白色三通道互差不超过 8；其余色块中点亮通道须比熄灭通道高出至少 30 码值，点亮通道之间互差不超过 40。
    private static bool AreHdrPatchHuesConsistent(ReadOnlySpan<Vector3> patches)
    {
        Span<float> value  = stackalloc float[3];
        Span<float> active = stackalloc float[3];
        for (int i = 0; i < patches.Length; i++)
        {
            value[0] = patches[i].X;
            value[1] = patches[i].Y;
            value[2] = patches[i].Z;

            if (i == 0)
            {
                float spread = MathF.Max(value[0], MathF.Max(value[1], value[2])) - MathF.Min(value[0], MathF.Min(value[1], value[2]));
                if (spread > 8f) return false;
                continue;
            }

            Vector3 mask = SyntheticTestBench.GetPqColorPatchLinearNits(i);
            active[0] = mask.X;
            active[1] = mask.Y;
            active[2] = mask.Z;

            float activeMin   = float.MaxValue;
            float activeMax   = float.MinValue;
            float inactiveMax = float.MinValue;
            for (int c = 0; c < 3; c++)
            {
                if (active[c] > 0f)
                {
                    activeMin = MathF.Min(activeMin, value[c]);
                    activeMax = MathF.Max(activeMax, value[c]);
                }
                else
                {
                    inactiveMax = MathF.Max(inactiveMax, value[c]);
                }
            }

            if (activeMin - inactiveMax < 30f || activeMax - activeMin > 40f) return false;
        }

        return true;
    }

    // 各阶梯“真值:采样/参考”的紧凑列表；stepValues 为 PQ 的 nits 或 HLG 的场景线性光。
    // 采样为三通道码值时，三通道一致只写公共值，否则按 R|G|B 写出，使通道互差直接可见。
    private static string FormatStepComparison(ReadOnlySpan<float> stepValues, ReadOnlySpan<GrayCode> measured, ReadOnlySpan<int> reference)
    {
        StringBuilder builder = new(256);
        for (int i = 0; i < measured.Length; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(stepValues[i].ToString("0.###", CultureInfo.InvariantCulture))
                   .Append(':').Append(FormatGrayCode(measured[i])).Append('/').Append(reference[i]);
        }

        return builder.ToString();
    }

    // 三通道一致时为公共码值，否则为 R|G|B。
    private static string FormatGrayCode(GrayCode code) =>
        code.Spread == 0 ? code.R.ToString(CultureInfo.InvariantCulture) : $"{code.R}|{code.G}|{code.B}";

    private static string FormatPatches(ReadOnlySpan<Vector3> patches)
    {
        StringBuilder builder = new(192);
        for (int i = 0; i < patches.Length && i < HdrColorPatchNames.Length; i++)
        {
            if (i > 0) builder.Append(' ');
            Vector3 patch = patches[i];
            builder.Append(HdrColorPatchNames[i]).Append(":(")
                   .Append(MathF.Round(patch.X)).Append(',').Append(MathF.Round(patch.Y)).Append(',').Append(MathF.Round(patch.Z))
                   .Append(')');
        }

        return builder.ToString();
    }

    private void RecordResult(string name, bool passed, string detail)
    {
        if (!passed) _allPassed = false;
        _reportLines.Add($"[{(passed ? "PASS" : "FAIL")}] {name}: {detail}");
    }

    private void CompleteAndWriteReport()
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();

        if (!WriteReport(_reportPath, _reportLines, _allPassed))
            _allPassed = false;

        _onCompleted(_allPassed ? 0 : 1);
    }

    // 按既有报告格式落盘；返回 false 表示写入失败，由调用方按失败处理。
    private static bool WriteReport(string reportPath, IReadOnlyList<string> resultLines, bool allPassed)
    {
        StringBuilder report = new(2048);
        report.AppendLine("Banned.Video Sandbox Self-Test Report");
        report.AppendLine($"Timestamp (UTC): {DateTime.UtcNow:O}");
        report.AppendLine();

        foreach (string line in resultLines)
            report.AppendLine(line);

        report.AppendLine();
        report.AppendLine($"OVERALL: {(allPassed ? "PASS" : "FAIL")}");

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 写入自检报告失败: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    ///     <para>按标准报告格式向报告路径写入单行 <c>[FAIL] ScreenSelection</c> 结果，供启动阶段选屏失败、不展示窗口直接退出时使用。</para>
    ///     <para>Writes a single <c>[FAIL] ScreenSelection</c> result to the report path in the standard report format, used when screen selection fails at startup and the app exits without showing a window.</para>
    /// </summary>
    /// <param name="reportPath">
    ///     <para>验收报告文本文件的目标路径。</para>
    ///     <para>Destination path for the verification report text file.</para>
    /// </param>
    /// <param name="failure">
    ///     <para>由 <see cref="TrySelectScreen" /> 给出的选屏失败原因。</para>
    ///     <para>The screen-selection failure reason reported by <see cref="TrySelectScreen" />.</para>
    /// </param>
    internal static void WriteScreenSelectionFailure(string reportPath, string failure) =>
        WriteReport(reportPath, [$"[FAIL] ScreenSelection: {failure}"], false);

    /// <summary>
    ///     <para>按选择器在当前显示器列表中解析自检目标屏：<c>primary</c> 取主屏，<c>WxH</c> 按 <see cref="Screen.Bounds" /> 像素宽高精确匹配且必须唯一。</para>
    ///     <para>Resolves the self-test target display from the current display list by selector: <c>primary</c> picks the primary screen, and <c>WxH</c> matches the <see cref="Screen.Bounds" /> pixel dimensions exactly and must be unique.</para>
    /// </summary>
    /// <param name="screens">
    ///     <para>当前显示器列表。</para>
    ///     <para>The current display list.</para>
    /// </param>
    /// <param name="selector">
    ///     <para>命令行给出的原始选择器。</para>
    ///     <para>The raw selector given on the command line.</para>
    /// </param>
    /// <param name="screen">
    ///     <para>成功时返回唯一匹配的目标屏。</para>
    ///     <para>Receives the uniquely matched target display on success.</para>
    /// </param>
    /// <param name="failure">
    ///     <para>失败时返回失败原因，并逐一列出全部可用屏的矩形与缩放。</para>
    ///     <para>Receives the failure reason on failure, listing every available display with its bounds and scaling.</para>
    /// </param>
    /// <returns>
    ///     <para>唯一匹配到目标屏时返回 <see langword="true" />；选择器为空或格式无效、无匹配、匹配到多块同尺寸屏时返回 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when exactly one display matches; <see langword="false" /> when the selector is empty or malformed, matches nothing, or matches several same-sized displays.</para>
    /// </returns>
    internal static bool TrySelectScreen(Screens screens, string selector, [NotNullWhen(true)] out Screen? screen, out string failure)
    {
        screen  = null;
        failure = string.Empty;

        if (string.IsNullOrWhiteSpace(selector))
        {
            failure = "selector is empty";
        }
        else if (string.Equals(selector, PrimaryScreenSelector, StringComparison.OrdinalIgnoreCase))
        {
            screen = screens.Primary;
            if (screen is null)
                failure = "no primary screen";
        }
        else if (TryParsePixelSize(selector, out int width, out int height))
        {
            int matchCount = 0;
            foreach (Screen candidate in screens.All)
            {
                if (candidate.Bounds.Width == width && candidate.Bounds.Height == height)
                {
                    matchCount++;
                    screen = candidate;
                }
            }

            if (matchCount == 0)
                failure = $"no screen has bounds {width}x{height}";
            else if (matchCount > 1)
            {
                screen  = null;
                failure = $"{matchCount} screens have bounds {width}x{height}, selector is ambiguous";
            }
        }
        else
        {
            failure = $"invalid selector \"{selector}\" (expected \"{PrimaryScreenSelector}\" or WxH)";
        }

        if (screen is null)
            failure += $"; available screens: {DescribeScreens(screens)}";

        return screen is not null;
    }

    // 严格解析 WxH（分隔符 x 不区分大小写），不接受空白与符号，避免笔误被当成有效尺寸。
    private static bool TryParsePixelSize(string selector, out int width, out int height)
    {
        width  = 0;
        height = 0;

        int separator = selector.AsSpan().IndexOfAny('x', 'X');
        return separator > 0 &&
               separator < selector.Length - 1 &&
               int.TryParse(selector.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out width) &&
               int.TryParse(selector.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out height) &&
               width > 0 &&
               height > 0;
    }

    private static string DescribeScreens(Screens screens)
    {
        StringBuilder builder = new();
        foreach (Screen screen in screens.All)
        {
            if (builder.Length > 0)
                builder.Append(", ");

            builder.Append(FormatScreenBounds(screen.Bounds)).Append(" scale=")
                   .Append(screen.Scaling.ToString(CultureInfo.InvariantCulture));
        }

        return builder.Length > 0 ? builder.ToString() : "none";
    }

    private static string FormatScreenBounds(PixelRect bounds) =>
        $"({bounds.X},{bounds.Y})-({bounds.Right},{bounds.Bottom})";

    private readonly record struct SmpteMetrics(int MaxBarDiff, int BlackMaxChannel, int WhiteMinChannel);

    // ReadyGate 为空时固定等待结束即校验；否则等到条件成立或超时后才校验。
    private readonly record struct TestStep(string Name, int WaitTicks, Action Setup, Action Verify, Func<bool>? ReadyGate = null);

    // 灰阶采样点的 8-bit 通道码值。
    private readonly record struct GrayCode(int R, int G, int B)
    {
        // 三通道均值的四舍五入，只供场景之间的相对比较使用。
        public int Mean => (int)MathF.Round((R + G + B) / 3f);

        // 三通道中的最大值，用于“全通道不超过上界”一类断言。
        public int Max => Math.Max(R, Math.Max(G, B));

        // 三通道中的最小值，用于“全通道不低于下界”一类断言。
        public int Min => Math.Min(R, Math.Min(G, B));

        // 中性灰的通道互差 max(R,G,B) − min(R,G,B)。
        public int Spread => Max - Min;
    }

    // HDR 验收场景预期的帧侧状态：尺寸与色彩元数据逐项写死，只取自常量，不取自任何活对象或合成器的推荐描述符。
    private readonly record struct HdrFrameExpectation(
        int              Width,
        int              Height,
        PixelFormat      PixelFormat,
        ColorMatrix      ColorMatrix,
        ColorPrimaries   ColorPrimaries,
        TransferFunction TransferFunction,
        ColorRange       ColorRange,
        float            MaxContentLightLevel,
        float            MasteringDisplayMaxLuminance)
    {
        // 由预期常量重建供 CPU 参考计算使用的帧描述符。
        public VideoFrameDescriptor ToDescriptor() =>
            new(Width, Height, PixelFormat, ColorMatrix, ColorPrimaries, TransferFunction, ColorRange,
                new HdrMetadata(MasteringDisplayMaxLuminance, 0f, MaxContentLightLevel, 0f));
    }

    // HDR 验收场景定义：步骤名、结果项名、测试图、帧侧预期与调优取值全部为常量，同时用于下发配置、断言活状态与生成参考值。
    private readonly record struct HdrScene(
        string              StepName,
        string[]            ResultNames,
        SandboxPattern      Pattern,
        HdrFrameExpectation Frame,
        SandboxHdrOptions   Options);

    // 场景守卫的判定结果（纯数据）。
    private readonly record struct HdrSceneGuardResult(
        int    MismatchCount,
        string Differences,
        long   PresentedDelta,
        bool   PresentedSinceSwitch,
        bool   EngineHoldsSceneFrame,
        string UploadPath)
    {
        // 活状态与场景预期逐字段一致、呈现证据成立且引擎持有该场景位深的帧时，才允许采样。
        public bool MaySample => MismatchCount == 0 && PresentedSinceSwitch && EngineHoldsSceneFrame;

        // 不允许采样时的原因，按状态、呈现证据、引擎持帧的顺序给出首个不满足项。
        public string SkipReason
        {
            get
            {
                if (MismatchCount > 0) return "live render state does not match the scene [" + Differences + "]";
                if (!PresentedSinceSwitch)
                {
                    return PresentedDelta < 0
                        ? $"presented frame count went backwards since the scene switch (delta {PresentedDelta})"
                        : $"only {PresentedDelta} frames presented since the scene switch (need >= {MinPresentedFramesAfterSwitch})";
                }

                return "engine upload path does not match the scene pixel format";
            }
        }
    }
}
