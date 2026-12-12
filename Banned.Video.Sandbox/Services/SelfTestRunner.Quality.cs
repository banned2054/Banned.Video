using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using System.Globalization;
using System.Numerics;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;
using static Banned.Video.Sandbox.Utils.DarkChartMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    private CapturedImage? _m4DitherOffCapture;
    private CapturedImage? _m4DebandOffCapture;
    private CapturedImage? _m4HdrBandedOffCapture;
    // ===== 画质核心（Deband 与蓝噪声抖动）验收 =====

    // SDR 暗场图顶区最左侧精确黑的源列数：Y(x) = round(64 + 876·(32/255)·x/1279) 在 x ≤ 5 时恒为 64，x = 6 起为 65。
    private const int DarkExactBlackSourceColumns = 6;

    // 抖动图案自检采用的平铺相位（屏幕像素）。
    private static readonly int[] DitherPatternPhases = [0, 37];

    // 画质验收预置窗口（逻辑单位）：100% 缩放下视频区高约 680、内容宽约 1210（150% 下约 1180×664），缩放比接近 1:1，
    // Catmull-Rom 缩放不会把 2 LSB 的阶跃与 1 px 细线预先抹平。
    private const double M4WindowWidth  = 1400.0;
    private const double M4WindowHeight = 1000.0;

    // 画质截图步骤的固定等待（拍）：呈现证据由就绪门控保证，这里只留给界面布局与合成器刷新。
    private const int M4CaptureWaitTicks = 8;

    // 静止帧时间稳定性对照：无重提交连续推进至少 20 帧；奇偶帧标记取右下角 24×24 源像素，
    // 像素对比时避开右下角 96×96 源像素（与标记留足 72 px 隔离，大于 2 轮 Deband 最大半径 32 px 与缩放抽头）。
    private const int M4TemporalCrawlMinFrames     = 20;
    private const int M4TemporalMarkerSourceSize   = 24;
    private const int M4TemporalMarkerExcludeSize  = 96;
    private const int M4TemporalStepSettleTicks    = 6;
    private const double M4TemporalBrightMarkerMin = 180.0;
    private const double M4TemporalDarkMarkerMax   = 25.0;

    // 细线文字 ROI 相对名义矩形的外扩量（物理像素）。
    private const int DarkTextRoiPadPx = 3;

    // Deband 验收取值：2 轮、阈值 0.016、半径 16 px（最大采样半径 32 px）；低阈值对照取 0.004，低于 2 LSB 阶跃 2/255。
    private const int   M4DebandIterations   = 2;
    private const float M4DebandThreshold    = 0.016f;
    private const float M4DebandRange        = 16f;
    private const float M4DebandLowThreshold = 0.004f;

    // 抖动对照阈值（LSB）。关闭抖动时，同一列绝大多数像素落为单一码值（列内标准差 0），但在恰好踩中 k + 0.5 半整数舍入边界的列上，
    // Catmull-Rom 垂直权重求和的 ±1 ULP 浮点差异或不同实现的 UNORM 舍入规则会让该列分落相邻两码（二值列标准差至多 0.5）；
    // 未抖动时的列均值 RMSE 落在量化误差量级（理论上界 1/√12 ≈ 0.289）。因此判据只要求关闭时每列起伏属于单/双码量化（≤ 0.5），
    // 且列均值 RMSE 落在该量级区间；真正要证明的是开启抖动后残差显著下降。
    private const double M4DitherOffMaxColumnStd  = 0.5001;
    private const double M4DitherOffColumnRmseMin = 0.15;
    private const double M4DitherOffColumnRmseMax = 0.45;

    // 开启抖动：有垂直起伏的列占比下限 50%，列均值 RMSE 与块均值 RMSE 相对关闭时的比值上限。
    private const double M4DitheredColumnFraction = 0.5;
    private const double M4DitherColumnRmseRatio  = 0.65;
    private const double M4DitherPatchRmseMax     = 0.08;
    private const double M4DitherPatchRmseRatio   = 0.5;

    // 开启抖动时的中性灰：通道互差不超过 1 个码值，出现互差的像素不超过 1%。中性色度在 GPU 上以浮点求差，
    // 舍入误差在个别的进位边界上会让单通道差 1 码；系统性偏色会让远超 1% 的像素带互差，仍然会被检出。
    private const int    M4GrayMaxChannelSpread    = 1;
    private const double M4GraySpreadPixelFraction = 1e-2;

    // Deband 对照阈值（LSB）：关闭时相邻列最大跃变落在 [1.2, 2.6]（理想 2，下界证明输入确实是硬阶梯），
    // 轮廓相对理想斜坡的 RMSE 落在 [0.35, 2.0]（理论 1/√12 ≈ 0.577），开启后同时受比值与绝对上限约束。
    private const double M4BandedJumpOffMin  = 1.2;
    private const double M4BandedJumpOffMax  = 2.6;
    private const double M4BandedRmseOffMin  = 0.35;
    private const double M4BandedRmseOffMax  = 2.0;
    private const double M4BandedJumpOnRatio = 0.5;
    private const double M4BandedRmseOnRatio = 0.6;
    private const double M4BandedRmseOnMax   = 0.8;

    // 阈值响应：低阈值 0.004 的跃变相对关闭时的下限比例，默认阈值 0.016 相对低阈值的跃变与 RMSE 比值上限。
    private const double M4LowThresholdJumpRatio = 0.7;
    private const double M4ThresholdJumpRatio    = 0.5;
    private const double M4ThresholdRmseRatio    = 0.6;

    // HDR 暗场图对照（输出端 LSB）：关闭与开启 Deband 均受绝对 RMSE 上限与比值约束，防止关闭侧严重偏亮或开启侧整体变黑时误报通过。
    private const double M4HdrBandedJumpOffMin  = 0.8;
    private const double M4HdrBandedRmseOffMin  = 0.15;
    private const double M4HdrBandedRmseOffMax  = 3.0;
    private const double M4HdrBandedJumpOnRatio = 0.5;
    private const double M4HdrBandedRmseOnRatio = 0.85;
    private const double M4HdrBandedRmseOnMax   = 1.0;

    // 画质验收步骤。状态切换与截图必须拆成不同步骤：校验在同一拍内同步执行，等不到切换后的新帧，
    // 因此每个截图步骤都以“切换后已呈现足够帧数”为就绪门控，对照所需的上一状态截图保存在字段中。
    private void AppendM4Steps()
    {
        // 纯逻辑自检不依赖窗口状态。
        _steps.Add(new TestStep("M4MetricHelperRules", 0, () => { }, VerifyM4MetricHelperRules));
        _steps.Add(new TestStep("M4StateGuardRules", 0, () => { }, VerifyM4StateGuardRules));

        // 窗口放大到内容缩放比接近 1:1，并等尺寸落位与呈现推进。该准备步骤不产生报告行：
        // 尺寸不足时后续守卫的 ROI 前提不成立，相应各行按失败记录。
        _steps.Add(new TestStep("M4Presize", 12,
                                () =>
                                {
                                    SetWindowSizeSafe(M4WindowWidth, M4WindowHeight);
                                    _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
                                },
                                () => { },
                                () => M4WindowSizeSettled() && ScenePresented()));

        // 抖动对照：SDR 暗场图，Deband 关闭，色调映射不介入。
        _steps.Add(new TestStep("M4DitherOff", M4CaptureWaitTicks, () => ApplyM4Scene(M4SdrDarkScene, M4DitherOffQuality), VerifyM4DitherOff, ScenePresented));

        // 抖动开启后的状态同时是 Deband 对照的关闭侧（Deband 关、抖动开）：同一张截图两用。
        _steps.Add(new TestStep("M4DitherOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOffQuality), VerifyM4DitherOn, ScenePresented));

        // Deband 开启后的截图供阶梯对照与细线文字保持使用，也是阈值响应的默认阈值侧。
        _steps.Add(new TestStep("M4DebandOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOnQuality), VerifyM4DebandOn, ScenePresented));

        // 静止帧时间稳定性：
        // 1) 先在无重提交状态下连续推进 ≥ 20 帧截静帧（验证跳过上传路径零蠕变）；
        // 2) 暂停自动渲染，分别单步呈交“亮角标帧 N”与严格连续的“暗角标帧 N+1”，用截图内可见角标证实 BitBlt 实际抓到了奇偶两帧，再比对非角标区 maxDiff == 0。
        _steps.Add(new TestStep("M4TemporalCrawlStatic", 0, () => { }, CaptureM4TemporalStaticAndStepBrightMarker,
                                () => HasPresentedSinceSwitch(_m4PresentedAtDebandOnCapture, _window.Engine.PresentedFrameCount, M4TemporalCrawlMinFrames)));
        _steps.Add(new TestStep("M4TemporalCrawlParityFirst", M4TemporalStepSettleTicks, () => { }, CaptureM4TemporalBrightAndStepDarkMarker));
        _steps.Add(new TestStep("M4TemporalCrawl", M4TemporalStepSettleTicks, () => { }, VerifyM4TemporalCrawl));

        // 阈值响应的低阈值侧。
        _steps.Add(new TestStep("M4LowThreshold", M4CaptureWaitTicks, () => SwitchM4Quality(M4LowThresholdQuality), VerifyM4LowThreshold, ScenePresented));
        _steps.Add(new TestStep("M4QualityResetAfterSdr", 0, ResetM4Quality, () => { }));

        // HDR 全管线中的 Deband：PQ 暗场图，色调映射介入。
        _steps.Add(new TestStep("M4PqDarkDebandOff", M4CaptureWaitTicks, () => ApplyM4Scene(M4PqDarkScene, M4DebandOffQuality), VerifyM4PqDarkDebandOff, ScenePresented));
        _steps.Add(new TestStep("M4PqDarkDebandOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOnQuality), VerifyM4PqDarkDebandOn, ScenePresented));
        _steps.Add(new TestStep("M4QualityResetAfterPqDark", 0, ResetM4Quality, () => { }));

        // 全管线精度：PQ 阶梯图，Deband、色调映射与抖动全开。
        _steps.Add(new TestStep("M4PqStepFullPipeline", M4CaptureWaitTicks, () => ApplyM4Scene(M4PqStepScene, M4DebandOnQuality), VerifyM4PqStepFullPipeline, ScenePresented));

        // 稳态零分配与验证层：分配统计只在表面重建时清零，先微调窗口尺寸，再在该配置下等稳态帧。
        bool statsReset = false;
        _steps.Add(new TestStep("M4SteadyResize", 12, ResizeForAllocationReset, () => { }));
        _steps.Add(new TestStep("M4FullPipelineSteadyStateAndValidation", 0,
                                () =>
                                {
                                    ApplyM4Scene(M4PqStepScene, M4DebandOnQuality);
                                    // 表面重建后统计清零并进入预热，此时稳态帧数应为 0；否则说明未触发重建，后续零分配结论不成立。
                                    statsReset = _window.SteadyStateFrames == 0;
                                },
                                () => VerifyM4FullPipelineSteadyStateAndValidation(statsReset),
                                () => _window.SteadyStateFrames >= SteadyStateTargetFrames));
        _steps.Add(new TestStep("M4QualityResetAtEnd", 0, ResetM4Quality, () => { }));
    }

    // 下发画质场景（帧侧状态连同画质选项一并交给入口），并记下切换时刻引擎的已呈现帧计数：
    // 该计数只在呈现成功时递增且永不清零，切换后每加一即表示又有一帧按当前配置完成呈现。
    private void ApplyM4Scene(M4Scene scene, SandboxQualityOptions quality)
    {
        // PQ 暗场图的传输函数与静态元数据只由描述符模板携带；其余场景按测试图的推荐描述符取传输函数，原色显式给出。
        VideoFrameDescriptor? descriptorTemplate = scene.UsesDescriptorTemplate
            ? SyntheticTestBench.CreateDarkGradientChartDescriptor(scene.Frame.PixelFormat, scene.Frame.TransferFunction)
            : null;
        _window.ApplyConfiguration(scene.Pattern, scene.Frame.PixelFormat, scene.Frame.ColorMatrix, scene.Frame.ColorRange, ScalingFilter.CatmullRom, false,
                                   scene.Hdr, scene.UsesDescriptorTemplate ? null : scene.Frame.ColorPrimaries, quality, descriptorTemplate);
        _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
    }

    // 只切换画质选项（不重新提交帧），并记下切换时刻的已呈现帧计数。
    private void SwitchM4Quality(SandboxQualityOptions quality)
    {
        _window.ApplyQualityOptions(quality);
        _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
    }

    // Deband 开启的场景结束后复位画质状态：既有回归项假定 Deband 关闭、抖动开启。
    private void ResetM4Quality() => _window.ApplyQualityOptions(SandboxQualityOptions.Default);

    // 窗口客户区已落到 SetWindowSizeSafe 写入的尺寸：宽高各自与请求值换算的物理像素相差不超过 2 px。
    private bool M4WindowSizeSettled()
    {
        double width  = _window.Width;
        double height = _window.Height;
        if (double.IsNaN(width) || double.IsNaN(height) || !_window.TryGetWindowScreenRect(out _, out int clientWidth, out int clientHeight))
            return false;

        double scaling = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
        return Math.Abs(clientWidth - width * scaling) <= 2 &&
               Math.Abs(clientHeight - height * scaling) <= 2;
    }

    // ===== 画质场景守卫 =====

    // 守卫逐字段断言的全部字段名（帧侧 11 项、调优 5 项、缩放滤镜 1 项、画质 5 项）；纯逻辑自检按它逐项注入漂移，确认没有漏掉任何字段。
    private static readonly string[] M4GuardedFieldNames =
    [
        "width", "height", "pixelFormat", "colorMatrix", "colorPrimaries", "transfer", "range",
        "masteringDisplayMaxLuminance", "masteringDisplayMinLuminance", "maxContentLightLevel", "maxFrameAverageLightLevel",
        "peakNits", "targetNits", "targetTransfer", "toneMappingEnabled", "overrideContentPeakNits",
        "scalingFilter",
        "debandEnabled", "debandIterations", "debandThreshold", "debandRange", "ditherEnabled",
    ];

    // 画质场景守卫判定（纯函数）：活的帧描述符与渲染选项对照场景常量逐字段断言，核对上传路径、引擎初始化与截图 ROI 前提，
    // 判定切换后的呈现证据，并把该行声称覆盖的两个分支前提写成断言。期望值一律取自场景常量，不取自任何活对象。
    private static M4SceneGuardResult EvaluateM4SceneGuard(
        VideoFrameDescriptor liveFrame, VideoRenderOptions liveOptions, string uploadPath,
        long presentedAtSwitch, long presentedNow, bool requirePresentation, bool engineInitialized, bool roiReady,
        M4Scene scene, SandboxQualityOptions quality, bool expectDebandPass, bool expectToneMapPass)
    {
        SceneDifferences differences = CompareSceneState(liveFrame, liveOptions, scene.Frame, scene.Hdr);
        HdrMetadata expected = scene.Frame.HdrMetadata;
        HdrMetadata actual = liveFrame.HdrMetadata;
        differences.Check("masteringDisplayMinLuminance", expected.MasteringDisplayMinLuminance, actual.MasteringDisplayMinLuminance);
        differences.Check("maxFrameAverageLightLevel", expected.MaxFrameAverageLightLevel, actual.MaxFrameAverageLightLevel);
        differences.Check("scalingFilter", ScalingFilter.CatmullRom, liveOptions.ScalingFilter);
        differences.Check("debandEnabled", quality.DebandEnabled, liveOptions.DebandEnabled);
        differences.Check("debandIterations", quality.DebandIterations, liveOptions.DebandIterations);
        differences.Check("debandThreshold", quality.DebandThreshold, liveOptions.DebandThreshold);
        differences.Check("debandRange", quality.DebandRange, liveOptions.DebandRange);
        differences.Check("ditherEnabled", quality.DitherEnabled, liveOptions.DitherEnabled);
        differences.Check("engineInitialized", true, engineInitialized);
        if (!roiReady)
            differences.Check("darkChartRoi", "top and middle regions each hold a 64-row block", "view too small");

        // 分支前提由同一份活状态推导，确认行名声称的组合确实生效。
        bool deband = ColorPipelineMath.ComputeDebandParameters(liveOptions).NeedsPass;
        bool toneMap = ColorPipelineMath.ComputeHdrToneMapParameters(liveFrame, liveOptions).NeedsPass;
        differences.Check("deband.NeedsPass", expectDebandPass, deband);
        differences.Check("toneMap.NeedsPass", expectToneMapPass, toneMap);

        SceneGuardResult guard = differences.Evaluate(scene.Frame.PixelFormat, uploadPath, presentedAtSwitch, presentedNow, requirePresentation);
        return new M4SceneGuardResult(guard, deband, toneMap);
    }

    // 读取活对象做画质场景守卫并记录独立的守卫行，返回判定结果；调用方在 MaySample 为 false 时把该场景的检查项按未评估记为失败且不采样。
    private M4SceneGuardResult VerifyM4StateGuard(
        string resultName, M4Scene scene, SandboxQualityOptions quality,
        bool expectDebandPass, bool expectToneMapPass, bool requirePresentation, bool requireDarkChartRoi)
    {
        long presentedAtSwitch    = _presentedFramesAtSceneSwitch;
        long presentedNow         = _window.Engine.PresentedFrameCount;
        bool captureReady         = TryGetM4CaptureRegion(out PixelRect captureRegion);
        bool roiReady             = !requireDarkChartRoi || (captureReady && M4DarkChartRoiReady(captureRegion));
        M4SceneGuardResult result = EvaluateM4SceneGuard(_window.LastSubmittedDescriptor, _window.Engine.RenderOptions, _window.Engine.Diagnostics.ActiveUploadPath,
                                                         presentedAtSwitch, presentedNow, requirePresentation, _window.Engine.IsInitialized, roiReady,
                                                         scene, quality, expectDebandPass, expectToneMapPass);

        _window.TryGetVideoViewScreenRect(out _, out int viewWidth, out int viewHeight);
        var extent = _window.Engine.SwapchainExtent;
        string detail = string.Create(CultureInfo.InvariantCulture,
                                      $"{result.Guard.Describe(presentedAtSwitch, presentedNow, requirePresentation)}, " +
                                      $"deband.NeedsPass={result.DebandNeedsPass} (expected {expectDebandPass}), " +
                                      $"toneMap.NeedsPass={result.ToneMapNeedsPass} (expected {expectToneMapPass}), " +
                                      $"layout={viewWidth}x{viewHeight}, client=({captureRegion.X},{captureRegion.Y}) {captureRegion.Width}x{captureRegion.Height}, " +
                                      $"swapchain={extent.width}x{extent.height}");

        RecordResult(resultName, result.MaySample, detail);
        return result;
    }

    // 使用直出子窗口的原生像素矩形。高 DPI 下，Avalonia 布局坐标换算出的边界可能与原生客户区相差一像素。
    private bool TryGetM4CaptureRegion(out PixelRect region)
    {
        if (!_window.TryGetDirectVideoScreenRect(out region)) return false;

        var extent = _window.Engine.SwapchainExtent;
        return region.Width == extent.width && region.Height == extent.height;
    }

    private CapturedImage CaptureM4VideoView()
    {
        if (!TryGetM4CaptureRegion(out PixelRect region))
            throw new InvalidOperationException("The direct video client rectangle is unavailable or does not match the swapchain.");

        return ScreenCapture.CaptureRegion(region.X, region.Y, region.Width, region.Height);
    }

    // 顶区与中区各自至少放得下一个 64 行块。
    private static bool M4DarkChartRoiReady(PixelRect region)
    {
        DarkCaptureGeometry geometry = GetDarkCaptureGeometry(region.Width, region.Height);
        return TryGetDarkTopRoi(geometry, region.Width, out _, out _, out _, out _) &&
               TryGetDarkBandedRoi(geometry, region.Width, out _, out _, out _, out _);
    }

    // 由场景常量重建画质场景对应的渲染选项，供纯逻辑自检使用，不读取任何活对象。
    private static VideoRenderOptions BuildM4RenderOptions(M4Scene scene, SandboxQualityOptions quality) =>
        BuildHdrRenderOptions(scene.Hdr) with
        {
            DebandEnabled    = quality.DebandEnabled,
            DebandIterations = quality.DebandIterations,
            DebandThreshold  = quality.DebandThreshold,
            DebandRange      = quality.DebandRange,
            DitherEnabled    = quality.DitherEnabled,
        };

    // ===== 画质验收：抖动对照 =====

    // 关闭抖动的对照截图：守卫通过才截图，并留给开启抖动后的步骤比较。
    private void VerifyM4DitherOff()
    {
        M4SceneGuardResult guard =
            VerifyM4StateGuard("Dither_DarkGradient_OffVsOn_OffStateGuard", M4SdrDarkScene, M4DitherOffQuality,
                               expectDebandPass: false, expectToneMapPass: false, requirePresentation: true, requireDarkChartRoi: true);
        _m4DitherOffCapture = guard.MaySample ? CaptureM4VideoView() : null;
    }

    // 抖动开启后的同一活状态（Deband 关、抖动开）同时是 Deband 对照的关闭侧：三个守卫行都针对它记录，截图两用。
    private void VerifyM4DitherOn()
    {
        const string ditherResultName = "Dither_DarkGradient_OffVsOn";
        CapturedImage? saved = TakeCapture(ref _m4DitherOffCapture);
        M4SceneGuardResult ditherGuard = VerifyM4StateGuard(ditherResultName + "_OnStateGuard", M4SdrDarkScene, M4DebandOffQuality, false, false, true, true);
        VerifyM4StateGuard("Deband_BandedGradient_OffVsOn_OffStateGuard", M4SdrDarkScene, M4DebandOffQuality, false, false, true, true);
        VerifyM4StateGuard("Deband_FineTextPreservation_OffStateGuard", M4SdrDarkScene, M4DebandOffQuality, false, false, true, true);

        if (!ditherGuard.MaySample)
        {
            _m4DebandOffCapture = null;
            RecordResult(ditherResultName, false, $"not evaluated: {ditherGuard.SkipReason}");
            return;
        }

        CapturedImage onCapture = CaptureM4VideoView();
        _m4DebandOffCapture = onCapture;

        // 关闭抖动的对照截图由上一步保存；缺失或尺寸不同（窗口在两步之间被改动）时无法比较。
        if (saved is not { } offCapture ||
            offCapture.Width != onCapture.Width ||
            offCapture.Height != onCapture.Height)
        {
            RecordResult(ditherResultName, false, "not evaluated: dither-off capture is unavailable or has a different size");
            return;
        }

        DarkCaptureGeometry geometry = GetDarkCaptureGeometry(onCapture.Width, onCapture.Height);
        if (!TryGetDarkTopRoi(geometry, onCapture.Width, out int columnStart, out int columnCount, out int rowStart, out int rowCount))
        {
            RecordResult(ditherResultName, false, "not evaluated: top-region ROI is empty");
            return;
        }

        float[] topColumns = BuildDarkDecodedColumns(M4SdrDarkScene.Frame, x => SyntheticTestBench.GetDarkGradientTopValue(x, DarkChartWidth, TransferFunction.Srgb));
        float[] reference  = new float[columnCount];
        InterpolateDarkColumns(topColumns, geometry, columnStart, columnCount, reference);

        DarkDitherMetrics off = MeasureDarkTopDither(offCapture, reference, columnStart, rowStart, columnCount, rowCount);
        DarkDitherMetrics on  = MeasureDarkTopDither(onCapture, reference, columnStart, rowStart, columnCount, rowCount);
        (int offMaxSpread, int offPixelsWithSpread) = MeasureChannelSpread(offCapture, columnStart, rowStart, columnCount, rowCount);
        (int onMaxSpread, int onPixelsWithSpread)   = MeasureChannelSpread(onCapture, columnStart, rowStart, columnCount, rowCount);
        int    blackOff            = CountLeadingBlackColumns(offCapture, columnStart, rowStart, rowCount);
        int    blackOn             = CountLeadingBlackColumns(onCapture, columnStart, rowStart, rowCount);
        int    exactBlackColumns   = CountExactBlackColumns(geometry, columnStart, CountLeadingZeroColumns(topColumns));
        double varianceFraction     = (double)on.ColumnsWithVariance / on.ColumnCount;
        int    pixelCount          = columnCount * rowCount;
        int    maxPixelsWithSpread = (int)(pixelCount * M4GraySpreadPixelFraction);

        // 挂载 MAIN hook 时，Stage 5 采样的是 hook 输出而不是 Catmull-Rom 直通源；
        // 插值核的负瓣会在源图边界列留下远小于半个 LSB 的非零值，抖动会把它正确抬到 1 码，
        // 于是"开启抖动后仍有全零列"不再成立。此时改用"关闭抖动侧仍保有精确黑列"作为黑电平未抬升的证据，
        // 并要求两态的前导黑列关系不倒置（抖动只能减少全零列，不能把已黑的列点亮）。
        bool mainHookActive = _window.Engine.IsMainHookActive;
        bool blackEdgeOk = mainHookActive
            ? blackOff >= 1 && blackOn <= blackOff
            : blackOn >= 1 && blackOn >= exactBlackColumns;

        // 关闭抖动：输出是硬阶梯（列内无起伏），列均值相对参考值留有量化误差；误差落在未抖动量化误差的理论量级，证明输入含分数电平。
        bool offOk = off.MaxColumnStd < M4DitherOffMaxColumnStd &&
                     off.ColumnRmse >= M4DitherOffColumnRmseMin &&
                     off.ColumnRmse <= M4DitherOffColumnRmseMax;

        // 开启抖动：多数列出现垂直起伏；列均值与块均值残差显著下降；最左侧精确黑不被抬亮；中性灰通道平衡。
        // 精确黑：源图最左 6 列为精确黑，其后紧跟 0.29 LSB 的分数电平列。关闭抖动时这些分数电平列被就近舍入为 0，
        // 因此关闭状态的全零前导列数（含精确黑与舍入后的分数电平列）不小于开启状态（抖动把分数电平列为 1，只剩精确黑的列）；
        // 开启后仍全零的列必须至少覆盖全部抽头都落在精确黑源列内的那些列，保证最左端没有黑电平抬升。
        bool onOk = varianceFraction >= M4DitheredColumnFraction &&
                    on.ColumnRmse < off.ColumnRmse * M4DitherColumnRmseRatio &&
                    on.PatchRmse < M4DitherPatchRmseMax &&
                    on.PatchRmse < off.PatchRmse * M4DitherPatchRmseRatio &&
                    blackEdgeOk &&
                    blackOff >= blackOn &&
                    onMaxSpread <= M4GrayMaxChannelSpread &&
                    onPixelsWithSpread <= maxPixelsWithSpread;

        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "ditherOff: maxColumnStd={0:F4} (expected < {1}), colRmse={2:F4} (expected {3}..{4}), patchRmse={5:F4}, leadingBlackColumns={6}, maxChannelSpread={7}, pixelsWithSpread={8}; " +
                          "ditherOn: columnsWithStdOver{9}={10}/{11} ({12:P1}, expected >= {13:P0}), colRmse={14:F4} (ratio {15:F3} expected < {16}), " +
                          "patchRmse={17:F4} (expected < {18} and ratio < {19}, ratio {20:F3}, patchMeanMaxAbs={21:F4}), leadingBlackColumns={22} (expected {40}), " +
                          "maxChannelSpread={24} (expected <= {25}), pixelsWithSpread={26}/{27} (expected <= {28}); roi=columns[{29}..{30}) rows[{31}..{32}), " +
                          "view={33}x{34}, content={37:F2}x{38:F2} at ({35:F2},{36:F2}), scaleX={39:F5}",
                          off.MaxColumnStd,
                          M4DitherOffMaxColumnStd,
                          off.ColumnRmse,
                          M4DitherOffColumnRmseMin,
                          M4DitherOffColumnRmseMax,
                          off.PatchRmse,
                          blackOff,
                          offMaxSpread,
                          offPixelsWithSpread,
                          M4DitheredColumnStd,
                          on.ColumnsWithVariance,
                          on.ColumnCount,
                          varianceFraction,
                          M4DitheredColumnFraction,
                          on.ColumnRmse,
                          on.ColumnRmse / off.ColumnRmse,
                          M4DitherColumnRmseRatio,
                          on.PatchRmse,
                          M4DitherPatchRmseMax,
                          M4DitherPatchRmseRatio,
                          on.PatchRmse / off.PatchRmse,
                          on.PatchMeanMaxAbs,
                          blackOn,
                          exactBlackColumns,
                          onMaxSpread,
                          M4GrayMaxChannelSpread,
                          onPixelsWithSpread,
                          pixelCount,
                          maxPixelsWithSpread,
                          columnStart,
                          columnStart + columnCount,
                          rowStart,
                          rowStart + rowCount,
                          onCapture.Width,
                          onCapture.Height,
                          geometry.ContentX,
                          geometry.ContentY,
                          geometry.ContentWidth,
                          geometry.ContentHeight,
                          geometry.ScaleX,
                          mainHookActive
                              ? $">= 1 on the dither-off side and <= dither-off (main hook active: interpolation lobe leaves sub-LSB values that dither correctly lifts)"
                              : $">= 1 and >= {exactBlackColumns} exact-black columns");

        RecordResult(ditherResultName, offOk && onOk, detail);
    }

    // 逐源列参考值中从头起连续为精确 0 的列数（顶区最左侧的精确黑源列）。
    private static int CountLeadingZeroColumns(ReadOnlySpan<float> columns)
    {
        int count = 0;
        while (count < columns.Length && columns[count] == 0f)
            count++;

        return count;
    }

    // ===== 画质验收：HDR 全管线与稳态 =====

    // PQ 暗场图、Deband 关闭的对照截图：守卫通过才截图，并留给开启 Deband 后的步骤比较。
    private void VerifyM4PqDarkDebandOff()
    {
        M4SceneGuardResult guard =
            VerifyM4StateGuard("M4_HdrPq_DebandBanded_OffVsOn_OffStateGuard", M4PqDarkScene, M4DebandOffQuality,
                               expectDebandPass: false, expectToneMapPass: true, requirePresentation: true, requireDarkChartRoi: true);
        _m4HdrBandedOffCapture = guard.MaySample ? CaptureM4VideoView() : null;
    }

    // PQ 暗场图中区理想斜坡经色调映射后的逐源列参考值（输出端 LSB）：PQ 码值 → 色调映射 → 目标 OETF。
    private static float[] BuildDarkToneMappedBandedIdealColumns(M4Scene scene, SandboxQualityOptions quality)
    {
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(scene.Frame, BuildM4RenderOptions(scene, quality));
        float[] columns = new float[DarkChartWidth];
        for (int x = 0; x < columns.Length; x++)
        {
            float pqCode = SyntheticTestBench.GetDarkBandedIdealValue(x, DarkChartWidth, TransferFunction.Pq);
            columns[x]   = ColorPipelineMath.TransformHdrToSdr(new Vector3(pqCode), in parameters).X * 255f;
        }

        return columns;
    }

    // HDR 全管线中的 Deband：中区阶梯在输出端的相邻列最大跃变，开启 Deband 后必须显著下降。
    private void VerifyM4PqDarkDebandOn()
    {
        const string resultName = "M4_HdrPq_DebandBanded_OffVsOn";
        CapturedImage? saved = TakeCapture(ref _m4HdrBandedOffCapture);
        M4SceneGuardResult guard = VerifyM4StateGuard(resultName + "_OnStateGuard", M4PqDarkScene, M4DebandOnQuality, true, true, true, true);
        if (!guard.MaySample)
        {
            RecordResult(resultName, false, $"not evaluated: {guard.SkipReason}");
            return;
        }

        if (saved is not { } offCapture)
        {
            RecordResult(resultName, false, "not evaluated: hdr deband-off capture is unavailable");
            return;
        }

        CapturedImage onCapture = CaptureM4VideoView();
        if (offCapture.Width != onCapture.Width || offCapture.Height != onCapture.Height)
        {
            RecordResult(resultName, false, "not evaluated: captures differ in size");
            return;
        }

        DarkCaptureGeometry geometry = GetDarkCaptureGeometry(onCapture.Width, onCapture.Height);
        if (!TryGetDarkBandedRoi(geometry, onCapture.Width, out int columnStart, out int columnCount, out int rowStart, out int rowCount))
        {
            RecordResult(resultName, false, "not evaluated: middle-region ROI is empty");
            return;
        }

        // 参考值取理想斜坡经色调映射后的输出：Deband 位于色调映射之前，输出端的跃变是阶梯经色调映射拉伸后的幅度。
        float[] idealColumns = BuildDarkToneMappedBandedIdealColumns(M4PqDarkScene, M4DebandOnQuality);
        float[] reference    = new float[columnCount];
        InterpolateDarkColumns(idealColumns, geometry, columnStart, columnCount, reference);

        DarkBandedMetrics off = MeasureDarkBanded(offCapture, reference, columnStart, rowStart, columnCount, rowCount);
        DarkBandedMetrics on = MeasureDarkBanded(onCapture, reference, columnStart, rowStart, columnCount, rowCount);

        bool offOk = off.MaxJump >= M4HdrBandedJumpOffMin &&
                     off.Rmse >= M4HdrBandedRmseOffMin &&
                     off.Rmse <= M4HdrBandedRmseOffMax;
        bool onOk = on.MaxJump < off.MaxJump * M4HdrBandedJumpOnRatio &&
                    on.Rmse < off.Rmse * M4HdrBandedRmseOnRatio &&
                    on.Rmse <= M4HdrBandedRmseOnMax;

        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "debandOff: jump={0:F4} LSB (expected >= {1}), rmse={2:F4} LSB (expected {21}..{23}); debandOn({3}/{4}/{5}): jump={6:F4} LSB (ratio {7:F3} expected < {8}), rmse={9:F4} LSB (ratio {10:F3} expected < {22}, abs <= {24}); " +
                          "peak={11} -> target={12} nits, toneMap={13}, roi=screenColumns[{14}..{15}) rows[{16}..{17}), view={18}x{19}, scaleX={20:F5}",
                          off.MaxJump,
                          M4HdrBandedJumpOffMin,
                          off.Rmse,
                          M4DebandIterations,
                          M4DebandThreshold,
                          M4DebandRange,
                          on.MaxJump,
                          on.MaxJump / off.MaxJump,
                          M4HdrBandedJumpOnRatio,
                          on.Rmse,
                          on.Rmse / off.Rmse,
                          M4PqDarkScene.Hdr.PeakNits,
                          M4PqDarkScene.Hdr.TargetNits,
                          M4PqDarkScene.Hdr.ToneMappingEnabled,
                          columnStart,
                          columnStart + columnCount,
                          rowStart,
                          rowStart + rowCount,
                          onCapture.Width,
                          onCapture.Height,
                          geometry.ScaleX,
                          M4HdrBandedRmseOffMin,
                          M4HdrBandedRmseOnRatio,
                          M4HdrBandedRmseOffMax,
                          M4HdrBandedRmseOnMax);

        RecordResult(resultName, offOk && onOk, detail);
    }

    // 全管线精度：Deband、色调映射与抖动全开时，PQ 阶梯图 14 阶灰阶仍与既有 CPU 参考一致。
    private void VerifyM4PqStepFullPipeline()
    {
        const string resultName = "M4_FullPipeline_PqStepAccuracy";
        M4SceneGuardResult guard = VerifyM4StateGuard(resultName + "_StateGuard", M4PqStepScene, M4DebandOnQuality, true, true, true, false);
        if (!guard.MaySample)
        {
            RecordResult(resultName, false, $"not evaluated: {guard.SkipReason}");
            return;
        }

        CapturedImage capture  = CaptureM4VideoView();
        GrayCode[]    measured  = MeasureHdrStepGrays(capture, SyntheticTestBench.PqStepCount);
        int[]         reference = ComputePqReferenceCodes(PqStepChartFrame, HdrBaselineOptions);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);
        bool monotonic              = IsMonotonicRamp(ToMeanCodes(measured), reference);
        bool topPairDistinguishable = AreTopHighlightStepsDistinguishable(measured, reference);

        bool passed = maxDiff <= HdrGrayTolerance &&
                      channelSpread <= HdrGrayChannelSpreadTolerance &&
                      monotonic &&
                      topPairDistinguishable;

        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "deband=on/{0}/{1}/{2}, dither=on, uploadPath=\"{3}\", maxDiff={4} (tolerance {5}), maxChannelSpread={6} (tolerance {7}), monotonic={8}, topPairDistinguishable={9}, " +
                          "view={10}x{11}, steps(nits=measured/ref)=[{12}]",
                          M4DebandIterations,
                          M4DebandThreshold,
                          M4DebandRange,
                          _window.Engine.Diagnostics.ActiveUploadPath,
                          maxDiff,
                          HdrGrayTolerance,
                          channelSpread,
                          HdrGrayChannelSpreadTolerance,
                          monotonic,
                          topPairDistinguishable,
                          capture.Width,
                          capture.Height,
                          FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference));

        RecordResult(resultName, passed, detail);
    }

    // 全管线的验证层与稳态零分配：守卫通过（不要求呈现证据）后按既有判据给出两项结论。
    private void VerifyM4FullPipelineSteadyStateAndValidation(bool statsReset)
    {
        const string guardName = "M4_FullPipeline_SteadyStateAndValidation_StateGuard";
        M4SceneGuardResult guard = VerifyM4StateGuard(guardName, M4PqStepScene, M4DebandOnQuality, true, true, false, false);
        if (!guard.MaySample)
        {
            RecordResult("M4_FullPipeline_ValidationLayer", false, $"not evaluated: {guard.SkipReason}");
            RecordResult("M4_FullPipeline_SteadyStateZeroAlloc", false, $"not evaluated: {guard.SkipReason}");
            return;
        }

        string context =
            string.Format(CultureInfo.InvariantCulture,
                          ", pattern={0}, transfer={1}->{2}, peak={3} -> target={4} nits, toneMap={5}, deband={6}/{7}/{8}/{9}, dither={10}, statsResetAfterResize={11}",
                          M4PqStepScene.Pattern,
                          M4PqStepScene.Frame.TransferFunction,
                          M4PqStepScene.Hdr.TargetTransfer,
                          M4PqStepScene.Hdr.PeakNits,
                          M4PqStepScene.Hdr.TargetNits,
                          M4PqStepScene.Hdr.ToneMappingEnabled,
                          M4DebandOnQuality.DebandEnabled,
                          M4DebandOnQuality.DebandIterations,
                          M4DebandOnQuality.DebandThreshold,
                          M4DebandOnQuality.DebandRange,
                          M4DebandOnQuality.DitherEnabled,
                          statsReset);
        VerifySteadyStateAndValidation("M4_FullPipeline_ValidationLayer", "M4_FullPipeline_SteadyStateZeroAlloc", context, statsReset);
    }
}
