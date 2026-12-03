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
///     <para>驱动沙盒主窗口执行端到端画质、缩放、回退路径、表面生命周期与稳态零分配自动化验收的状态机。</para>
///     <para>State machine that drives the sandbox main window through end-to-end visual quality, scaling, fallback path, surface lifecycle, and steady-state zero-allocation verification.</para>
/// </summary>
internal sealed class SelfTestRunner
{
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;
    private const int SteadyStateTargetFrames = 80;
    private const double SteadyStateTimeoutSeconds = 15.0;
    private const string PrimaryScreenSelector = "primary";

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(20);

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
    private bool _waitingSteadyState;
    private bool _stepStarted;
    private bool _allPassed = true;
    private bool _finished;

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

        _steps.Add(new TestStep(
            "DiagonalGrid_Letterbox",
            20,
            () =>
            {
                SetLetterboxWindowSizeSafe(480, 680);
                _window.ApplyConfiguration(SandboxPattern.DiagonalGrid, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
            },
            VerifyLetterbox));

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
            () =>
            {
                _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.P010, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
                _waitingSteadyState = true;
                _phaseStopwatch.Restart();
            },
            VerifySteadyStateAndValidation));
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
                SmpteMetrics metrics  = MeasureSmpte(capture);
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

    // Letterbox 要求 VideoView 宽高比 < 16/9：顶部面板在窄宽下折行会占用约 325px 高度，
    // 因此使用竖向紧凑尺寸；工作区高度不足时按 0.72 比例同步收窄宽度，避免退化为左右黑边。
    private void SetLetterboxWindowSizeSafe(double requestedWidth, double requestedHeight)
    {
        double targetWidth  = requestedWidth;
        double targetHeight = requestedHeight;

        PixelRect? workingArea = GetWorkingArea();
        if (workingArea is { Width: > 0, Height: > 0 } area)
        {
            double scaling    = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
            double safeHeight = Math.Min(requestedHeight, Math.Max(240, area.Height / scaling - 24));
            targetWidth       = Math.Min(requestedWidth, Math.Max(360, safeHeight * 0.72));
            targetHeight      = safeHeight;
        }

        SetWindowSizeSafe(targetWidth, targetHeight);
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
                step.Setup();
                return;
            }

            if (_waitingSteadyState)
            {
                if (_window.SteadyStateFrames < SteadyStateTargetFrames &&
                    _phaseStopwatch.Elapsed.TotalSeconds < SteadyStateTimeoutSeconds)
                {
                    return;
                }

                _waitingSteadyState = false;
                step.Verify();
                AdvanceStep();
                return;
            }

            if (_waitTicksRemaining > 0)
            {
                _waitTicksRemaining--;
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

    private void VerifyLetterbox()
    {
        CapturedImage capture = CaptureVideoView();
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

        bool passed = topBarHeight >= 6 &&
                      capture.Height - bottomBarStart >= 6 &&
                      topMax <= 1 &&
                      bottomMax <= 1 &&
                      contentMax >= 80;
        RecordResult(
            "DiagonalGrid_Letterbox",
            passed,
            $"view={capture.Width}x{capture.Height}, topBarH={topBarHeight}, topMax={topMax}, bottomMax={bottomMax}, contentMax={contentMax}");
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

    private void VerifySteadyStateAndValidation()
    {
        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
        int steadyFrames              = _window.SteadyStateFrames;
        long maxAlloc                 = _window.MaxAllocatedBytesSteadyState;
        long lastAlloc                = _window.AllocatedBytesLastFrame;

        bool validationPassed = diagnostics.ValidationErrorCount == 0 &&
                                diagnostics.ValidationWarningCount == 0 &&
                                string.IsNullOrEmpty(diagnostics.LastError);

        bool zeroAllocPassed = steadyFrames >= SteadyStateTargetFrames &&
                               maxAlloc == 0 &&
                               lastAlloc == 0;

        RecordResult(
            "ValidationLayer",
            validationPassed,
            $"enabled={diagnostics.ValidationEnabled}, errors={diagnostics.ValidationErrorCount}, warnings={diagnostics.ValidationWarningCount}, lastError=\"{diagnostics.LastError ?? "none"}\"");

        RecordResult(
            "SteadyStateZeroAlloc",
            zeroAllocPassed,
            $"steadyFrames={steadyFrames}, maxAlloc={maxAlloc} B, lastAlloc={lastAlloc} B, native16Bit={diagnostics.Native16BitTextureSupported}, uploadPath=\"{diagnostics.ActiveUploadPath}\"");
    }

    private CapturedImage CaptureVideoView()
    {
        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
            throw new InvalidOperationException("VideoView screen rectangle is unavailable.");

        return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
    }

    private static SmpteMetrics MeasureSmpte(CapturedImage capture)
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
            Vector3 actual   = Sample5x5AverageRgb(capture, cx, cy);
            Vector3 expected = SyntheticTestBench.GetSmpteBarRgb(i) * 255f;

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

    private readonly record struct TestStep(string Name, int WaitTicks, Action Setup, Action Verify);
}
