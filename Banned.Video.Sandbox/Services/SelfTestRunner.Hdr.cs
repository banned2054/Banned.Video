using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using System.Globalization;
using System.Numerics;
using System.Text;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    private const int HdrChartWidth = 1280;
    private const int HdrChartHeight = 720;

    // HDR 灰阶与 CPU 参考的最大单通道误差（8-bit 码值）；色块经色域映射与去饱和，容差略宽。
    private const int HdrGrayTolerance = 3;
    private const int HdrColorTolerance = 10;
    private const int HdrCaptureWaitTicks = 16;

    // 中性灰采样点三通道互差的上限（8-bit 码值）：逐通道与参考比对之外再约束通道平衡，以暴露灰阶偏色。
    private const int HdrGrayChannelSpreadTolerance = 2;

    // HDR 测试图为上 75% 顶区、下 25% 底区，采样点取两区的竖直中线。
    private const float HdrTopRegionFraction = 0.375f;
    private const float HdrBottomRegionFraction = 0.875f;

    // PQ 阶梯中参与定向断言的阶梯索引（nits 依次为 0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000）。
    private const int PqStep10Nits    = 3;
    private const int PqStep25Nits    = 4;
    private const int PqStep100Nits   = 6;
    private const int PqStep203Nits   = 7;
    private const int PqStep400Nits   = 8;
    private const int PqStep1000Nits  = 10;
    private const int PqStep2000Nits  = 11;
    private const int PqStep4000Nits  = 12;
    private const int PqStep10000Nits = 13;

    // 与基准截屏比较类检查在基准缺失时的失败说明。
    private const string HdrBaselineUnavailableDetail = "baseline capture (BT.2390 on, peak=10000, target=203) unavailable";

    // 跨场景只比较同尺寸截图的已测均值。强制覆盖峰值的对照只用到 203 nits 这一阶。
    private (int Width, int Height, int[] Means)? _hdrPqBaseline;
    private (int Width, int Height, int Mean203)? _hdrPqPeak1000;

    // HDR 验收步骤。每个场景的定义（结果项名、测试图、帧侧预期、调优取值）全部是常量：既用于下发配置，
    // 也是状态断言的预期与 CPU 参考值的唯一来源，任何一步都不从被检验的活状态反推期望。
    private void AppendHdrSteps()
    {
        SandboxHdrOptions baseline       = HdrBaselineOptions;
        SandboxHdrOptions toneMappingOff = ToneMappingOffOptions;
        SandboxHdrOptions target100      = baseline with { TargetNits = 100f };
        SandboxHdrOptions target400      = baseline with { TargetNits = 400f };
        SandboxHdrOptions peak1000       = baseline with { PeakNits = 1000f };
        SandboxHdrOptions overrideOff    = peak1000 with { OverridePeakNits = false };
        SandboxHdrOptions outputBt1886   = baseline with { TargetTransfer = TransferFunction.Bt1886 };

        // HLG 测试图不带静态元数据，有效峰值即 PeakNits=1000 nits（系统伽马 1.2）。
        SandboxHdrOptions hlg = new(1000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: false);

        // PQ 阶梯自带 MaxCLL=10000，基准仍强制覆盖峰值，使基准不依赖元数据解析路径；Override 开关语义由单独场景验证。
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
        HdrScene toneOffScene = pqBaselineScene with
        {
            StepName    = "HdrPq_ToneMappingOff",
            ResultNames = ["HdrPq_ToneMappingOff_Clips", "HdrPq_ToneMappingContrast"],
            Options     = toneMappingOff,
        };

        // 同色域裁切：源原色与目标原色相同且关闭滚降，按目标峰值归一化后逐通道硬裁切，不做保亮度去饱和。
        HdrScene sameGamutClipScene = new("HdrPq_ToneMappingOff_SameGamutClip",
                                          ["HdrPq_SameGamutClip_Literal", "HdrPq_SameGamutClip_CpuReference"],
                                          SandboxPattern.PqStepChart,
                                          SameGamutClipFrame,
                                          SameGamutClipOptions);
        HdrScene target100Scene = pqBaselineScene with { StepName = "HdrPq_TargetNits_100", ResultNames = ["HdrPq_TargetNits_100"], Options = target100 };
        HdrScene target400Scene = pqBaselineScene with { StepName = "HdrPq_TargetNits_400", ResultNames = ["HdrPq_TargetNits_400"], Options = target400 };
        HdrScene peak1000Scene  = pqBaselineScene with { StepName = "HdrPq_PeakNits_1000", ResultNames = ["HdrPq_PeakNits_1000"], Options = peak1000 };
        HdrScene overrideOffScene = pqBaselineScene with
        {
            StepName    = "HdrPq_OverrideOff",
            ResultNames = ["HdrPq_OverridePeakOff_UsesMetadata"],
            Options     = overrideOff,
        };
        HdrScene hlgScene = new("HdrHlg_TestChart",
                                ["HdrHlg10Step_Ramp", "HdrHlg_ColorBars"],
                                SandboxPattern.HlgTestChart,
                                CreateHlgFrameExpectation(PixelFormat.Yuv420P10Le),
                                hlg);
        HdrScene bt1886Scene = pqBaselineScene with
        {
            StepName    = "HdrPq_OutputBt1886",
            ResultNames = ["HdrPq_OutputOETF_Bt1886"],
            Options     = outputBt1886,
        };
        HdrScene hdrSteadyScene = pqBaselineScene with
        {
            StepName    = "HdrSteadyStateAndValidation",
            ResultNames = [],
        };

        _steps.Add(CreateHdrCaptureStep(pqBaselineScene, VerifyHdrPqBaseline));
        _steps.Add(CreateHdrCaptureStep(p010Scene, VerifyHdrPqP010));
        _steps.Add(CreateHdrCaptureStep(toneOffScene, VerifyHdrToneMappingOff));
        _steps.Add(CreateHdrCaptureStep(sameGamutClipScene, VerifyHdrSameGamutClip));
        _steps.Add(CreateHdrCaptureStep(target100Scene, VerifyHdrTargetNits));
        _steps.Add(CreateHdrCaptureStep(target400Scene, VerifyHdrTargetNits));
        _steps.Add(CreateHdrCaptureStep(peak1000Scene, VerifyHdrPeakNits));
        _steps.Add(CreateHdrCaptureStep(overrideOffScene, VerifyHdrOverrideOff));
        _steps.Add(CreateHdrCaptureStep(hlgScene, VerifyHdrHlgChart));
        _steps.Add(CreateHdrCaptureStep(bt1886Scene, VerifyHdrOutputBt1886));

        // 分配统计只在表面重建时清零：先微调窗口尺寸落位，再切到 HDR 配置等待稳态帧，使统计只覆盖 HDR 帧。该准备步骤不产生报告行。
        _steps.Add(new TestStep("HdrSteadyResize", 12, ResizeForAllocationReset, () => { }));

        bool statsReset = false;
        _steps.Add(new TestStep(
            hdrSteadyScene.StepName,
            0,
            () =>
            {
                ApplyHdrScene(hdrSteadyScene);
                // 表面重建后统计清零并进入预热，此时稳态帧数应为 0；否则说明未触发重建，后续零分配结论不成立。
                statsReset = _window.SteadyStateFrames == 0;
            },
            () => VerifyHdrSteadyStateAndValidation(hdrSteadyScene, statsReset),
            () => _window.SteadyStateFrames >= SteadyStateTargetFrames));
    }

    // HDR 采样步骤：固定等待之后还要等呈现证据成立（就绪门控）才校验；超时则由场景守卫按证据不足判失败。
    private TestStep CreateHdrCaptureStep(HdrScene scene, Action<HdrScene> verify) =>
        new(scene.StepName,
            HdrCaptureWaitTicks,
            () => ApplyHdrScene(scene),
            () => verify(scene),
            ScenePresented);

    // 下发场景配置（帧侧状态连同描述符原色一并交给入口），并记下切换时刻引擎的已呈现帧计数：
    // 该计数只在 vkQueuePresentKHR 成功时递增且永不清零，切换后每加一即表示又有一帧当前场景被呈交呈现引擎。
    private void ApplyHdrScene(HdrScene scene)
    {
        _window.ApplyConfiguration(scene.Pattern, scene.Frame.PixelFormat, scene.Frame.ColorMatrix, scene.Frame.ColorRange, ScalingFilter.CatmullRom, false, scene.Options, scene.Frame.ColorPrimaries);
        _presentedFramesAtSceneSwitch = _window.Engine.PresentedFrameCount;
    }

    // HDR 验收的场景守卫：采样之前先以活的帧描述符与引擎渲染选项对照场景常量逐字段断言，并确认切换后的呈现证据。
    // 期望值一律由场景常量经 Core 的 CPU 参考管线生成，再辅以不依赖参考实现的方向性与绝对上界断言。

    // PQ 阶梯场景预期的帧侧状态：1280×720、BT.2020 矩阵与原色、PQ 传输函数、Limited 范围，MaxCLL 与母版峰值均为 10000 nits。
    private static VideoFrameDescriptor CreatePqFrameExpectation(PixelFormat format) =>
        new(HdrChartWidth, HdrChartHeight, format, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
            new HdrMetadata(10000f, 0f, 10000f, 0f));

    // HLG 测试图场景预期的帧侧状态：1280×720、BT.2020 矩阵与原色、HLG 传输函数、Limited 范围，不带 HDR 静态元数据。
    private static VideoFrameDescriptor CreateHlgFrameExpectation(PixelFormat format) =>
        new(HdrChartWidth, HdrChartHeight, format, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Hlg, ColorRange.Limited);

    // 读取活对象（MainWindow 当前描述符、引擎 RenderOptions 与上传路径诊断、引擎已呈现帧计数）做场景守卫判定并记录独立检查项；
    // 未通过时该场景的全部检查项按失败记录且不采样，返回 false。
    private bool VerifyHdrStateGuard(HdrScene scene, bool requirePresentation)
    {
        long presentedAtSwitch = _presentedFramesAtSceneSwitch;
        long presentedNow      = _window.Engine.PresentedFrameCount;
        SceneGuardResult result = EvaluateHdrSceneGuard(_window.LastSubmittedDescriptor, _window.Engine.RenderOptions,
                                                       _window.Engine.Diagnostics.ActiveUploadPath, presentedAtSwitch, presentedNow,
                                                       requirePresentation, scene);

        RecordResult(scene.StepName + "_StateGuard", result.MaySample, result.Describe(presentedAtSwitch, presentedNow, requirePresentation));

        if (result.MaySample) return true;

        RecordSceneSkipped(scene, result.SkipReason);
        return false;
    }

    // 场景守卫判定（纯函数）：逐字段比较活状态与场景常量，判定切换后的呈现证据，并核对引擎上传路径与场景位深是否自洽。
    private static SceneGuardResult EvaluateHdrSceneGuard(
        VideoFrameDescriptor liveFrame, VideoRenderOptions liveOptions, string uploadPath,
        long presentedAtSwitch, long presentedNow, bool requirePresentation, HdrScene scene)
    {
        SceneDifferences differences = CompareSceneState(liveFrame, liveOptions, scene.Frame, scene.Options);
        return differences.Evaluate(scene.Frame.PixelFormat, uploadPath, presentedAtSwitch, presentedNow, requirePresentation);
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

        int[] means = ToMeanCodes(measured);
        _hdrPqBaseline = (capture.Width, capture.Height, means);

        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        int   blackMax  = MeasureHdrBlackBandMax(capture);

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

    private void VerifyHdrToneMappingOff(HdrScene scene)
    {
        const string clipName     = "HdrPq_ToneMappingOff_Clips";
        const string contrastName = "HdrPq_ToneMappingContrast";
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);
        int[] means = ToMeanCodes(measured);

        bool allClipped = measured[PqStep400Nits].Min >= 253 &&
                          measured[PqStep1000Nits].Min >= 253 &&
                          measured[PqStep4000Nits].Min >= 253 &&
                          measured[PqStep10000Nits].Min >= 253;

        RecordResult(
            clipName,
            allClipped && maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance,
            string.Format(
                CultureInfo.InvariantCulture,
                "toneMap=off, steps=[400:{0} 1000:{1} 4000:{2} 10000:{3}] (expected 255), maxDiffVsRef={4} (tolerance {5}), maxChannelSpread={6} (tolerance {7}), steps(nits=measured/ref)=[{8}]",
                FormatGrayCode(measured[PqStep400Nits]),
                FormatGrayCode(measured[PqStep1000Nits]),
                FormatGrayCode(measured[PqStep4000Nits]),
                FormatGrayCode(measured[PqStep10000Nits]),
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference)));

        if (!TryGetHdrPqBaseline(capture, out int[] baseline))
        {
            RecordResult(contrastName, false, HdrBaselineUnavailableDetail);
            return;
        }

        // 对照基准（BT.2390 开启）：关闭后高光被抬到纯白，说明开启时的高光层次来自滚降而非硬切；0 / 1 / 5 / 10 nits 暗部两态一致。
        int  contrast400  = means[PqStep400Nits] - baseline[PqStep400Nits];
        int  contrast1000 = means[PqStep1000Nits] - baseline[PqStep1000Nits];
        int  darkMaxDelta = MaxAbsDiff(means, baseline, 0, PqStep10Nits);
        bool contrastOk   = contrast400 >= 20 && contrast1000 >= 8 && darkMaxDelta <= 2;
        RecordResult(
            contrastName,
            contrastOk,
            string.Format(
                CultureInfo.InvariantCulture,
                "offMinusOn=[400nits:{0} (expected >= 20) 1000nits:{1} (expected >= 8)], darkMaxDelta(0..10nits)={2} (expected <= 2), toneMapped=[400:{3} 1000:{4} 2000:{5} 4000:{6} 10000:{7}]",
                contrast400,
                contrast1000,
                darkMaxDelta,
                baseline[PqStep400Nits],
                baseline[PqStep1000Nits],
                baseline[PqStep2000Nits],
                baseline[PqStep4000Nits],
                baseline[PqStep10000Nits]));
    }

    // 同色域裁切验收：先以独立的字面量期望逐色块断言实测值，之后才计算 CPU 参考并比较；字面量断言不依赖参考实现。
    private void VerifyHdrSameGamutClip(HdrScene scene)
    {
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out _)) return;

        Vector3[]            patches = MeasureHdrColorPatches(capture);
        VideoFrameDescriptor live    = _window.LastSubmittedDescriptor;

        // 保亮度去饱和会把亮度不足 1 的饱和色块拉向灰轴；字面量断言只在采样与量化的通道误差（HdrColorTolerance）内接受实测值。
        int  literalMaxDiff = MaxChannelDiff(patches, SameGamutClipLiteralPatches);
        bool literalOk      = literalMaxDiff <= HdrColorTolerance;
        RecordResult(
            scene.ResultNames[0],
            literalOk,
            string.Format(
                CultureInfo.InvariantCulture,
                "descriptorMatrix={0}, descriptorPrimaries={1}, toneMap={2}, target={3} nits, transfer={4}, literalMaxDiff={5} (tolerance {6}), patches=[{7}] (literal [{8}])",
                live.ColorMatrix,
                live.ColorPrimaries,
                scene.Options.ToneMappingEnabled,
                scene.Options.TargetNits,
                scene.Options.TargetTransfer,
                literalMaxDiff,
                HdrColorTolerance,
                FormatPatches(patches),
                FormatPatches(SameGamutClipLiteralPatches)));

        // 实测值须与 CPU 参考一致，参考本身也须与字面量一致；任一不成立都说明参考管线与独立推导的期望对不上。
        Vector3[] reference        = ComputePqPatchReference(scene.Frame, scene.Options);
        int       maxDiffVsRef     = MaxChannelDiff(patches, reference);
        int       refDiffVsLiteral = MaxChannelDiff(reference, SameGamutClipLiteralPatches);
        bool      referenceOk      = maxDiffVsRef <= HdrColorTolerance && refDiffVsLiteral <= HdrColorTolerance;
        RecordResult(
            scene.ResultNames[1],
            referenceOk,
            string.Format(
                CultureInfo.InvariantCulture,
                "maxDiffVsRef={0} (tolerance {1}), refDiffVsLiteral={2} (tolerance {3}), patches=[{4}] (ref [{5}])",
                maxDiffVsRef,
                HdrColorTolerance,
                refDiffVsLiteral,
                HdrColorTolerance,
                FormatPatches(patches),
                FormatPatches(reference)));
    }

    private void VerifyHdrTargetNits(HdrScene scene)
    {
        string resultName = scene.StepName;
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);

        if (!TryGetHdrPqBaseline(capture, out int[] baseline))
        {
            RecordResult(resultName, false, HdrBaselineUnavailableDetail);
            return;
        }

        // 目标峰值是 SDR 参考白：调低则各阶同向变亮、调高则同向变暗，高光仍贴近纯白；方向性断言的松紧由 CPU 参考差决定。
        int[] means             = ToMeanCodes(measured);
        int[] baselineReference = ComputePqReferenceCodes(PqStepChartFrame, HdrBaselineOptions);
        bool  brighter          = scene.Options.TargetNits < HdrBaselineOptions.TargetNits;
        (bool trendOk, int violationIndex) = CheckDirectionalTrend(means, reference, baseline, baselineReference, brighter);
        RecordResult(
            resultName,
            maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && trendOk,
            string.Format(
                CultureInfo.InvariantCulture,
                "targetNits={0}, maxDiffVsRef={1} (tolerance {2}), maxChannelSpread={3} (tolerance {4}), trendVsTarget203={5}, firstTrendViolation={6}, mid=[100nits:{7}/ref{8} vs203:{9}], top=[10000nits:{10}], steps(nits=measured/ref)=[{11}]",
                scene.Options.TargetNits,
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                brighter ? "brighter" : "darker",
                DescribeStepViolation(violationIndex),
                FormatGrayCode(measured[PqStep100Nits]),
                reference[PqStep100Nits],
                baseline[PqStep100Nits],
                FormatGrayCode(measured[PqStep10000Nits]),
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference)));
    }

    private void VerifyHdrPeakNits(HdrScene scene)
    {
        string resultName = scene.StepName;
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        _hdrPqPeak1000 = (capture.Width, capture.Height, measured[PqStep203Nits].Mean);
        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);

        if (!TryGetHdrPqBaseline(capture, out int[] baseline))
        {
            RecordResult(resultName, false, HdrBaselineUnavailableDetail);
            return;
        }

        // 源峰值下调后膝点上移（约 23 nits -> 88 nits）：膝点以下的 0..25 nits 阶不变，高光滚降减轻而更亮，源峰值阶仍落在目标峰值（纯白）。
        int[] means             = ToMeanCodes(measured);
        int[] baselineReference = ComputePqReferenceCodes(PqStepChartFrame, HdrBaselineOptions);
        (bool trendOk, int violationIndex) = CheckDirectionalTrend(means, reference, baseline, baselineReference, brighter: true);
        int  darkMaxDelta = MaxAbsDiff(means, baseline, 0, PqStep25Nits);
        bool topAtWhite   = measured[PqStep10000Nits].Min >= 253;
        RecordResult(
            resultName,
            maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && trendOk && darkMaxDelta <= 2 && topAtWhite,
            string.Format(
                CultureInfo.InvariantCulture,
                "peakNits={0} (override), maxDiffVsRef={1} (tolerance {2}), maxChannelSpread={3} (tolerance {4}), highlightsVsPeak10000={5}, firstTrendViolation={6}, darkMaxDelta(0..25nits)={7} (expected <= 2), 1000nits={8}/ref{9} vsPeak10000:{10}, 10000nits={11}, steps(nits=measured/ref)=[{12}]",
                scene.Options.PeakNits,
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                trendOk ? "brighter" : "not-brighter",
                DescribeStepViolation(violationIndex),
                darkMaxDelta,
                FormatGrayCode(measured[PqStep1000Nits]),
                reference[PqStep1000Nits],
                baseline[PqStep1000Nits],
                FormatGrayCode(measured[PqStep10000Nits]),
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference)));
    }

    private void VerifyHdrOverrideOff(HdrScene scene)
    {
        string resultName = scene.ResultNames[0];
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] means             = ToMeanCodes(measured);
        int[] baselineReference = ComputePqReferenceCodes(PqStepChartFrame, HdrBaselineOptions);
        (int maxDiffVsRef, int channelSpread) = MeasureGrayAccuracy(measured, baselineReference, 0, measured.Length - 1);

        if (!TryGetHdrPqBaseline(capture, out int[] baseline))
        {
            RecordResult(resultName, false, HdrBaselineUnavailableDetail);
            return;
        }

        // 关闭 Override 后 PeakNits=1000 被忽略，有效峰值取帧内 MaxCLL=10000，结果应与基准一致；
        // 与“Peak=1000 强制覆盖”的截屏在 203 nits 阶拉开明显差距，才说明开关确实生效。
        int forcedDelta = -1;
        if (_hdrPqPeak1000 is { } forced &&
            forced.Width == capture.Width &&
            forced.Height == capture.Height)
        {
            forcedDelta = Math.Abs(forced.Mean203 - means[PqStep203Nits]);
        }

        int baselineMaxDiff = MaxAbsDiff(means, baseline, 0, measured.Length - 1);
        RecordResult(
            resultName,
            baselineMaxDiff <= 2 && maxDiffVsRef <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && forcedDelta >= 10,
            string.Format(
                CultureInfo.InvariantCulture,
                "peakNits={0} (ignored), maxDiffVsBaseline={1} (expected <= 2), maxDiffVsRef={2} (tolerance {3}), maxChannelSpread={4} (tolerance {5}), 203nitsDiffVsForcedPeak1000={6} (expected >= 10), steps(nits=measured/ref)=[{7}]",
                scene.Options.PeakNits,
                baselineMaxDiff,
                maxDiffVsRef,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                forcedDelta,
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, means, baselineReference)));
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

    private void VerifyHdrOutputBt1886(HdrScene scene)
    {
        string resultName = scene.ResultNames[0];
        if (!TryCaptureHdrScene(scene, out CapturedImage capture, out GrayCode[] measured)) return;

        int[] reference = ComputePqReferenceCodes(scene.Frame, scene.Options);
        (int maxDiff, int channelSpread) = MeasureGrayAccuracy(measured, reference, 0, measured.Length - 1);

        if (!TryGetHdrPqBaseline(capture, out int[] baseline))
        {
            RecordResult(resultName, false, HdrBaselineUnavailableDetail);
            return;
        }

        // 同一线性亮度下 BT.1886（2.4 纯幂）OETF 的码值处处不低于 sRGB：sRGB 幂段带 -0.055 偏移、暗段为 12.92·L，
        // 因而差距在暗部最大、向白点收敛到 0；黑点两者同为 0。
        int[] means          = ToMeanCodes(measured);
        bool  neverBelowSrgb = true;
        int   minShadowGain  = int.MaxValue;
        for (int i = 0; i < means.Length; i++)
        {
            neverBelowSrgb &= means[i] >= baseline[i] - 1;
            if (i >= 1 && i <= PqStep100Nits) minShadowGain = Math.Min(minShadowGain, means[i] - baseline[i]);
        }

        int blackDelta = Math.Abs(means[0] - baseline[0]);
        int whiteDelta = Math.Abs(means[PqStep10000Nits] - baseline[PqStep10000Nits]);
        RecordResult(
            resultName,
            maxDiff <= HdrGrayTolerance && channelSpread <= HdrGrayChannelSpreadTolerance && neverBelowSrgb && minShadowGain >= 2 && blackDelta <= 2 && whiteDelta <= 1,
            string.Format(
                CultureInfo.InvariantCulture,
                "maxDiffVsRef={0} (tolerance {1}), maxChannelSpread={2} (tolerance {3}), neverBelowSrgb={4}, minGainOverSrgb(1..100nits)={5} (expected >= 2), blackDelta={6}, whiteDelta={7}, steps(nits=measured/ref)=[{8}], srgbBaseline={9}",
                maxDiff,
                HdrGrayTolerance,
                channelSpread,
                HdrGrayChannelSpreadTolerance,
                neverBelowSrgb,
                minShadowGain,
                blackDelta,
                whiteDelta,
                FormatStepComparison(SyntheticTestBench.PqStepLuminances, measured, reference),
                FormatCodes(baseline)));
    }

    // HDR 稳态与验证层验收：先记录场景守卫（独立检查项），守卫未过即返回，不再对未处于该场景的渲染做稳态统计；
    // 守卫通过后按既有判据给出验证层与稳态零分配两项。
    private void VerifyHdrSteadyStateAndValidation(HdrScene scene, bool statsReset)
    {
        if (!VerifyHdrStateGuard(scene, requirePresentation: false)) return;

        string context = string.Format(
            CultureInfo.InvariantCulture,
            ", pattern={0}, transfer={1}->{2}, peak={3} -> target={4} nits, toneMap={5}, statsResetAfterResize={6}",
            scene.Pattern,
            scene.Frame.TransferFunction,
            scene.Options.TargetTransfer,
            scene.Options.PeakNits,
            scene.Options.TargetNits,
            scene.Options.ToneMappingEnabled,
            statsReset);
        VerifySteadyStateAndValidation("HdrValidationLayer", "HdrSteadyStateZeroAlloc", context, statsReset);
    }

    // 分配统计只在表面重建时清零；把窗口各缩小 24 逻辑像素即可触发。取不到当前尺寸时退回固定尺寸。
    private void ResizeForAllocationReset()
    {
        double width  = _window.Width;
        double height = _window.Height;
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 344 || height <= 264)
        {
            SetWindowSizeSafe(1180, 690);
            return;
        }

        SetWindowSizeSafe(width - 24, height - 24);
    }

    // 与基准截屏比较前确认两者几何一致；窗口尺寸在 HDR 截图步骤之间保持不变。返回基准截屏各灰阶的亮度码值。
    private bool TryGetHdrPqBaseline(CapturedImage current, out int[] baselineMeans)
    {
        baselineMeans = [];
        if (_hdrPqBaseline is not { } baseline ||
            baseline.Width != current.Width ||
            baseline.Height != current.Height)
            return false;

        baselineMeans = baseline.Means;
        return true;
    }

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
    private static HdrToneMapParameters ComputeHdrParameters(VideoFrameDescriptor frame, SandboxHdrOptions options) =>
        ColorPipelineMath.ComputeHdrToneMapParameters(frame, BuildHdrRenderOptions(options));

    // 以 Core 的 CPU 参考管线（逆传输函数、色调映射、色域映射与目标 OETF）逐阶求期望的 8-bit 灰度码值。
    // 参考只由传入的场景帧侧预期与调优取值生成，不绑定任何静态参考帧。
    private static int[] ComputePqReferenceCodes(VideoFrameDescriptor frame, SandboxHdrOptions options)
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

    private static int[] ComputeHlgReferenceCodes(VideoFrameDescriptor frame, SandboxHdrOptions options)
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
        VideoFrameDescriptor frame,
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
    private static Vector3[] ComputePqPatchReference(VideoFrameDescriptor frame, SandboxHdrOptions options) =>
        ComputeHdrPatchReference(frame, options, i =>
        {
            Vector3 nits = SyntheticTestBench.GetPqColorPatchLinearNits(i);
            return new Vector3(ColorPipelineMath.PqOetf(nits.X), ColorPipelineMath.PqOetf(nits.Y), ColorPipelineMath.PqOetf(nits.Z));
        });

    private static Vector3[] ComputeHlgPatchReference(VideoFrameDescriptor frame, SandboxHdrOptions options) =>
        ComputeHdrPatchReference(frame, options, i =>
        {
            Vector3 sceneLinear = SyntheticTestBench.GetHlgColorPatchSceneLinear(i);
            return new Vector3(ColorPipelineMath.HlgOetf(sceneLinear.X), ColorPipelineMath.HlgOetf(sceneLinear.Y), ColorPipelineMath.HlgOetf(sceneLinear.Z));
        });

    private static int To8BitCode(float normalized) => (int)MathF.Round(normalized * 255f);

    // [startIndex, endIndex] 闭区间内 |采样 - 参考| 的最大值；索引超出长度时自动截断。
    private static int MaxAbsDiff(ReadOnlySpan<int> measured, ReadOnlySpan<int> reference, int startIndex, int endIndex)
    {
        int max  = 0;
        int last = Math.Min(endIndex, Math.Min(measured.Length, reference.Length) - 1);
        for (int i = startIndex; i <= last; i++)
            max = Math.Max(max, Math.Abs(measured[i] - reference[i]));

        return max;
    }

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

    // 任一通道与期望码值相差超过 tolerance 的色块数。
    private static int CountPatchesOutsideTolerance(ReadOnlySpan<Vector3> measured, ReadOnlySpan<Vector3> expected, int tolerance)
    {
        int count = 0;
        for (int i = 0; i < measured.Length && i < expected.Length; i++)
        {
            if (PatchMaxChannelDiff(measured[i], expected[i]) > tolerance) count++;
        }

        return count;
    }

    // 与期望相差超过 HdrColorTolerance 的色块名称，供自检报告直接指出哪些色块仍可分辨。
    private static string DescribeDistinguishablePatches(ReadOnlySpan<Vector3> measured, ReadOnlySpan<Vector3> expected)
    {
        StringBuilder builder = new(64);
        for (int i = 0; i < measured.Length && i < expected.Length; i++)
        {
            if (PatchMaxChannelDiff(measured[i], expected[i]) <= HdrColorTolerance) continue;

            if (builder.Length > 0) builder.Append(", ");
            builder.Append(i < HdrColorPatchNames.Length ? HdrColorPatchNames[i] : i.ToString(CultureInfo.InvariantCulture));
        }

        return builder.Length > 0 ? builder.ToString() : "none";
    }

    // 同色域路径误走保亮度去饱和时的色块结果：各色块按目标峰值归一化后的线性 RGB 先送去饱和（跨色域路径的处理），再按 sRGB 编码为 8-bit 码值。
    private static Vector3[] ComputeDesaturatedSameGamutPatches(float targetNits)
    {
        Vector3[] patches = new Vector3[SyntheticTestBench.HdrColorPatchCount];
        for (int i = 0; i < patches.Length; i++)
        {
            Vector3 linear = ColorPipelineMath.ApplyLuminancePreservingDesaturation(SyntheticTestBench.GetPqColorPatchLinearNits(i) / targetNits);
            patches[i] = new Vector3(ColorPipelineMath.SrgbOetf(linear.X), ColorPipelineMath.SrgbOetf(linear.Y), ColorPipelineMath.SrgbOetf(linear.Z)) * 255f;
        }

        return patches;
    }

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

    // 比较本次与基准截屏的同一组灰阶：brighter 为 true 时本次不得低于基准，否则不得高于基准（均容忍 2 码噪声）；
    // CPU 参考值拉开 4 码以上的阶梯还须同向拉开“参考差 - 3”码以上。返回首个不满足的阶梯索引，全部满足时为 -1。
    private static (bool Passed, int FirstViolationIndex) CheckDirectionalTrend(
        ReadOnlySpan<int> measured,
        ReadOnlySpan<int> measuredReference,
        ReadOnlySpan<int> baseline,
        ReadOnlySpan<int> baselineReference,
        bool brighter)
    {
        for (int i = 0; i < measured.Length; i++)
        {
            int delta         = brighter ? measured[i] - baseline[i] : baseline[i] - measured[i];
            int expectedDelta = Math.Abs(measuredReference[i] - baselineReference[i]);
            if (delta < (expectedDelta >= 4 ? expectedDelta - 3 : -2)) return (false, i);
        }

        return (true, -1);
    }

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

    private static string FormatStepComparison(ReadOnlySpan<float> stepValues, ReadOnlySpan<int> measured, ReadOnlySpan<int> reference)
    {
        StringBuilder builder = new(256);
        for (int i = 0; i < measured.Length; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(stepValues[i].ToString("0.###", CultureInfo.InvariantCulture))
                   .Append(':').Append(measured[i]).Append('/').Append(reference[i]);
        }

        return builder.ToString();
    }

    // 三通道一致时为公共码值，否则为 R|G|B。
    private static string FormatGrayCode(GrayCode code) =>
        code.Spread == 0 ? code.R.ToString(CultureInfo.InvariantCulture) : $"{code.R}|{code.G}|{code.B}";

    private static string FormatCodes(ReadOnlySpan<int> codes)
    {
        StringBuilder builder = new(64);
        for (int i = 0; i < codes.Length; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(codes[i]);
        }

        return builder.ToString();
    }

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

    // 定向断言的失败位置：索引对应的阶梯亮度；未违反时为 none。
    private static string DescribeStepViolation(int index) =>
        index < 0 ? "none" : SyntheticTestBench.GetPqStepNits(index).ToString(CultureInfo.InvariantCulture) + "nits";
}
