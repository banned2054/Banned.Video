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
