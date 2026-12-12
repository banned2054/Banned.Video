using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Views;
using System.Globalization;
using System.Numerics;
using System.Text;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;
using static Banned.Video.Sandbox.Utils.DarkChartMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    // 纯逻辑守卫自检：以写死的正负例确认场景守卫、呈现证据、Letterbox 约束判定与截图区域校验会接受正确输入并拒绝错误输入。
    // 全部是对纯函数的调用，不依赖窗口与渲染状态；任一负例被放行或正例被拒绝都判失败。
    private void VerifyPureLogicGuards()
    {
        HdrScene pqScene   = new("SelfCheck_Pq", [], SandboxPattern.PqStepChart, CreatePqFrameExpectation(PixelFormat.Yuv420P10Le), HdrBaselineOptions);
        HdrScene p010Scene = pqScene with { Frame = CreatePqFrameExpectation(PixelFormat.P010) };
        HdrScene hlgScene  = new("SelfCheck_Hlg", [], SandboxPattern.HlgTestChart, CreateHlgFrameExpectation(PixelFormat.Yuv420P10Le), new SandboxHdrOptions(1000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: false));

        VideoFrameDescriptor pqFrame   = pqScene.Frame;
        VideoFrameDescriptor p010Frame = p010Scene.Frame;
        VideoRenderOptions   pqOptions = BuildHdrRenderOptions(pqScene.Options);

        // 正例：活状态与场景常量完全一致。
        SceneGuardResult exactMatch = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 519, true, pqScene);
        RecordResult("SelfCheck_HdrStateGuard_ExactMatchAccepted", exactMatch.MaySample, $"maySample={exactMatch.MaySample}, mismatchedFields={exactMatch.MismatchCount}");

        // 负例：HLG 图案的活描述符被误标为 sRGB 传输函数。
        VideoFrameDescriptor hlgLabeledSrgbFrame = hlgScene.Frame with { TransferFunction = TransferFunction.Srgb };
        SceneGuardResult     hlgLabeledSrgb      = EvaluateHdrSceneGuard(hlgLabeledSrgbFrame, BuildHdrRenderOptions(hlgScene.Options), "R16_UNORM", 500, 519, true, hlgScene);
        bool                 hlgRejected         = !hlgLabeledSrgb.MaySample && hlgLabeledSrgb.Differences.Contains("transfer: expected=Hlg actual=Srgb", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrStateGuard_HlgLabeledSrgbRejected", hlgRejected, $"maySample={hlgLabeledSrgb.MaySample}, differences=[{hlgLabeledSrgb.Differences}]");

        // 负例：切到 P010 场景后，活描述符仍是上一场景的 YUV420P10LE 帧。
        SceneGuardResult staleFrame    = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 519, true, p010Scene);
        bool             staleRejected = !staleFrame.MaySample && staleFrame.Differences.Contains("pixelFormat: expected=P010 actual=Yuv420P10Le", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrSceneGuard_StaleYuv420P10LeNotSampled", staleRejected, $"maySample={staleFrame.MaySample}, differences=[{staleFrame.Differences}]");

        // 负例：活描述符已是 P010，但切换后引擎只呈交了 2 帧，在途帧槽尚未各完成一次呈现。
        SceneGuardResult notPresented         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 502, true, p010Scene);
        bool             notPresentedRejected = !notPresented.MaySample && notPresented.MismatchCount == 0 && notPresented.EngineHoldsSceneFrame && !notPresented.PresentedSinceSwitch;
        RecordResult("SelfCheck_HdrSceneGuard_P010WithoutPresentedFramesNotSampled", notPresentedRejected, $"maySample={notPresented.MaySample}, presentedDelta={notPresented.PresentedDelta} (need >= {MinPresentedFramesAfterSwitch}), presentedSinceSwitch={notPresented.PresentedSinceSwitch}, skipReason={notPresented.SkipReason}");

        // 负例：活描述符已是 P010 且呈交帧数充足，但引擎上传路径表明它仍持有 8-bit 帧。
        SceneGuardResult engine8Bit         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R8_UNORM", 500, 503, true, p010Scene);
        bool             engine8BitRejected = !engine8Bit.MaySample && engine8Bit.MismatchCount == 0 && engine8Bit.PresentedSinceSwitch && !engine8Bit.EngineHoldsSceneFrame;
        RecordResult("SelfCheck_HdrSceneGuard_EngineHoldsOtherBitDepthNotSampled", engine8BitRejected, $"maySample={engine8Bit.MaySample}, engineHoldsSceneFrame={engine8Bit.EngineHoldsSceneFrame}, skipReason={engine8Bit.SkipReason}");

        // 负例：切换后已呈现帧计数倒退，呈现证据不成立，且跳过原因指明计数倒退而非帧数不足。
        SceneGuardResult backwards         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 499, true, p010Scene);
        bool             backwardsRejected = !backwards.MaySample && backwards.MismatchCount == 0 && backwards.PresentedDelta == -1 &&
                                                backwards.SkipReason.Contains("went backwards", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrSceneGuard_BackwardsCounterNotSampled", backwardsRejected, $"maySample={backwards.MaySample}, presentedDelta={backwards.PresentedDelta}, skipReason={backwards.SkipReason}");

        // 正例：稳态场景不要求呈现证据，计数与切换时刻相同也允许采样，但状态仍须逐字段一致。
        SceneGuardResult noPresentation = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 500, false, pqScene);
        RecordResult("SelfCheck_HdrSceneGuard_PresentationNotRequiredMaySample", noPresentation.MaySample, $"maySample={noPresentation.MaySample}, presentedDelta={noPresentation.PresentedDelta}, mismatchedFields={noPresentation.MismatchCount}");

        // 正例：P010 帧、切换后已呈交 3 帧、引擎走 10-bit 原生上传路径。
        SceneGuardResult p010Presented = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 503, true, p010Scene);
        RecordResult("SelfCheck_HdrSceneGuard_P010PresentedMaySample", p010Presented.MaySample, $"maySample={p010Presented.MaySample}, mismatchedFields={p010Presented.MismatchCount}");

        VerifyEveryGuardedFieldDetectsDrift(pqFrame, pqOptions, pqScene);

        // 呈现证据规则（最小呈交帧数取 MinPresentedFramesAfterSwitch）：引擎只在 vkQueuePresentKHR 成功时递增帧计数且永不清零，
        // 切换时刻到当前的增量达到阈值才算数；增量为 0（表面重建、呈现失败或未在渲染）或为负（计数倒退）都不算。
        const long switchAt    = 500;
        long       atThreshold = switchAt + MinPresentedFramesAfterSwitch;
        RecordRuleTable("SelfCheck_PresentedSinceSwitch_Rules",
        [
            new RuleCase($"({switchAt} -> {atThreshold}) exactly the threshold", true, HasPresentedSinceSwitch(switchAt, atThreshold, MinPresentedFramesAfterSwitch)),
            new RuleCase("(500 -> 519) well past the threshold", true, HasPresentedSinceSwitch(500, 519, MinPresentedFramesAfterSwitch)),
            new RuleCase($"({switchAt} -> {atThreshold - 1}) one short of the threshold", false, HasPresentedSinceSwitch(switchAt, atThreshold - 1, MinPresentedFramesAfterSwitch)),
            new RuleCase("(500 -> 500) none presented since the switch", false, HasPresentedSinceSwitch(500, 500, MinPresentedFramesAfterSwitch)),
            new RuleCase("(500 -> 499) counter went backwards", false, HasPresentedSinceSwitch(500, 499, MinPresentedFramesAfterSwitch)),
            new RuleCase($"({0} -> {MinPresentedFramesAfterSwitch}) first frames after start", true, HasPresentedSinceSwitch(0, MinPresentedFramesAfterSwitch, MinPresentedFramesAfterSwitch)),
            new RuleCase("(0 -> 0)", false, HasPresentedSinceSwitch(0, 0, MinPresentedFramesAfterSwitch)),
        ]);

        // 上传路径与场景位深自洽：8-bit 帧只接受 R8_UNORM；10-bit 帧接受 R16_UNORM（原生或手动色度插值）与 R8G8_UNORM 回退路径，
        // 不接受 8-bit 上传路径，也不接受 n/a（尚未提交帧）。
        RecordRuleTable("SelfCheck_UploadPath_Rules",
        [
            new RuleCase("8-bit YUV420P on R8_UNORM", true, MatchesUploadPath("R8_UNORM", PixelFormat.Yuv420P)),
            new RuleCase("8-bit NV12 on R8_UNORM", true, MatchesUploadPath("R8_UNORM", PixelFormat.Nv12)),
            new RuleCase("8-bit YUV420P on a 10-bit path", false, MatchesUploadPath("R16_UNORM", PixelFormat.Yuv420P)),
            new RuleCase("10-bit YUV420P10LE on R16_UNORM", true, MatchesUploadPath("R16_UNORM", PixelFormat.Yuv420P10Le)),
            new RuleCase("10-bit P010 on manual-chroma R16 path", true, MatchesUploadPath("R16_UNORM (manual chroma)", PixelFormat.P010)),
            new RuleCase("10-bit P010 on forced R8G8 fallback", true, MatchesUploadPath("R8G8_UNORM fallback (forced)", PixelFormat.P010)),
            new RuleCase("10-bit YUV420P10LE on R8_UNORM", false, MatchesUploadPath("R8_UNORM", PixelFormat.Yuv420P10Le)),
            new RuleCase("10-bit P010 before any frame was submitted", false, MatchesUploadPath("n/a", PixelFormat.P010)),
        ]);

        VerifySameGamutClipPureLogic();

        // Letterbox 约束判定：约束宽度 = floor((高度 − 2×16) × 16 / 9)，自然布局已是上下黑边比例时不约束。
        RecordRuleTable("SelfCheck_LetterboxPlan_HandComputed",
        [
            new RuleCase("(460x250 -> 387)", true, MatchesLetterboxPlan(460, 250, 387)),
            new RuleCase("(690x358 -> 579)", true, MatchesLetterboxPlan(690, 358, 579)),
            new RuleCase("(640x360 exactly 16:9 -> 583)", true, MatchesLetterboxPlan(640, 360, 583)),
            new RuleCase("(690x450 already letterboxed -> unconstrained)", true, MatchesLetterboxPlan(690, 450, 0)),
            new RuleCase("(690x32 height fits only the bars -> unconstrained)", true, MatchesLetterboxPlan(690, 32, 0)),
            new RuleCase("(0x250 invalid size -> unconstrained)", true, MatchesLetterboxPlan(0, 250, 0)),
        ]);

        // 截图区域校验：非空、落在窗口内，且约束后的宽度等于约束意图并水平居中。
        PixelRect                 window          = new(100, 100, 1280, 700);
        LetterboxConstraintPlan   plan            = new(690, 358, 579);
        PixelRect                 constrainedView = new(100 + (1280 - 579) / 2, 150, 579, 358);
        PixelRect                 naturalView     = new(100 + (1280 - 690) / 2, 150, 690, 358);
        RecordRuleTable("SelfCheck_CaptureRegion_Rules",
        [
            new RuleCase("constrained view inside the window", true, IsCaptureRegionValid(constrainedView, window, plan, true, out _)),
            new RuleCase("zero-width view rejected", false, IsCaptureRegionValid(new PixelRect(450, 150, 0, 358), window, plan, true, out _)),
            new RuleCase("view crossing the window edge rejected", false, IsCaptureRegionValid(new PixelRect(900, 150, 579, 358), window, plan, true, out _)),
            new RuleCase("width differing from the constraint intent rejected", false, IsCaptureRegionValid(naturalView, window, plan, true, out _)),
            new RuleCase("natural width accepted when unconstrained", true, IsCaptureRegionValid(naturalView, window, plan, false, out _)),
            new RuleCase("missing window rectangle rejected", false, IsCaptureRegionValid(constrainedView, default, plan, true, out _)),
            new RuleCase("constrained view centered", true, IsHorizontallyCentered(constrainedView, window, 1)),
            new RuleCase("off-center view rejected", false, IsHorizontallyCentered(new PixelRect(500, 150, 579, 358), window, 1)),
        ]);

        // 显式逻辑宽度经 Avalonia 布局向上取整后，必须恰好落在约束意图的物理像素上（覆盖 100%–300% 与非整数的自定义缩放）。
        VerifyLetterboxLogicalWidthRules();

        VideoFrameDescriptor dark = M4SdrDarkScene.Frame;
        const SandboxPattern chart = SandboxPattern.DarkGradientChart;
        const int size = M4TemporalMarkerSourceSize;
        RecordRuleTable("SelfCheck_ParityMarker_Rules",
        [
            new RuleCase("planar limited dark chart", true, SandboxFrameSource.CanStampMarker(chart, dark, size)),
            new RuleCase("wrong pattern", false, SandboxFrameSource.CanStampMarker(SandboxPattern.Smpte, dark, size)),
            new RuleCase("P010", false, SandboxFrameSource.CanStampMarker(chart, dark with { PixelFormat = PixelFormat.P010 }, size)),
            new RuleCase("8-bit", false, SandboxFrameSource.CanStampMarker(chart, dark with { PixelFormat = PixelFormat.Yuv420P }, size)),
            new RuleCase("full range", false, SandboxFrameSource.CanStampMarker(chart, dark with { ColorRange = ColorRange.Full }, size)),
            new RuleCase("reported full", false, SandboxFrameSource.CanStampMarker(chart, dark, size, ColorRange.Full)),
            new RuleCase("zero size", false, SandboxFrameSource.CanStampMarker(chart, dark, 0)),
            new RuleCase("negative size", false, SandboxFrameSource.CanStampMarker(chart, dark, -2)),
            new RuleCase("odd size", false, SandboxFrameSource.CanStampMarker(chart, dark, 3)),
            new RuleCase("too tall", false, SandboxFrameSource.CanStampMarker(chart, dark, dark.Height + 2)),
            new RuleCase("too wide", false, SandboxFrameSource.CanStampMarker(chart, dark with { Width = 16 }, size)),
        ]);

        SharedSteadySample shared = new(VideoPresentationMode.SharedComposition, true, true, 80, 80, null);
        RecordRuleTable("SelfCheck_SharedSteady_Rules",
        [
            new RuleCase("attached and delivered", true, shared.Ready),
            new RuleCase("direct samples", false, (shared with { Mode = VideoPresentationMode.DirectSwapchain }).Ready),
            new RuleCase("detached host", false, (shared with { Active = false }).Ready),
            new RuleCase("detached target", false, (shared with { Attached = false }).Ready),
            new RuleCase("short sample", false, (shared with { Frames = 79 }).Ready),
            new RuleCase("no deliveries", false, (shared with { Delivered = 0 }).Ready),
            new RuleCase("pending delivery", false, (shared with { Delivered = 79 }).Ready),
            new RuleCase("composition error", false, (shared with { Error = "failed" }).Ready),
        ]);
    }

    // 逐字段漂移自检：每个受控字段单独改变时必须恰好被检出该字段，确认守卫没有漏掉任何断言字段。
    private void VerifyEveryGuardedFieldDetectsDrift(VideoFrameDescriptor frame, VideoRenderOptions options, HdrScene scene)
    {
        (VideoFrameDescriptor Frame, VideoRenderOptions Options)[] drifted =
        [
            (frame with { Width = frame.Width / 2 }, options),
            (frame with { Height = frame.Height / 2 }, options),
            (frame with { PixelFormat = PixelFormat.P010 }, options),
            (frame with { ColorMatrix = ColorMatrix.Bt709 }, options),
            (frame with { ColorPrimaries = ColorPrimaries.Bt709 }, options),
            (frame with { TransferFunction = TransferFunction.Srgb }, options),
            (frame with { ColorRange = ColorRange.Full }, options),
            (frame with { HdrMetadata = frame.HdrMetadata with { MaxContentLightLevel = 4000f } }, options),
            (frame with { HdrMetadata = frame.HdrMetadata with { MasteringDisplayMaxLuminance = 4000f } }, options),
            (frame, options with { PeakNits = 4000f }),
            (frame, options with { TargetNits = 100f }),
            (frame, options with { TargetTransfer = TransferFunction.Bt1886 }),
            (frame, options with { ToneMappingEnabled = false }),
            (frame, options with { OverrideContentPeakNits = false }),
        ];

        StringBuilder undetected = new();
        for (int i = 0; i < drifted.Length && i < HdrGuardedFieldNames.Length; i++)
        {
            SceneGuardResult drift    = EvaluateHdrSceneGuard(drifted[i].Frame, drifted[i].Options, "R16_UNORM", 500, 519, true, scene);
            bool             detected = drift.MismatchCount == 1 && drift.Differences.StartsWith(HdrGuardedFieldNames[i] + ":", StringComparison.Ordinal);
            if (detected) continue;

            if (undetected.Length > 0) undetected.Append("; ");
            undetected.Append(HdrGuardedFieldNames[i]).Append("->[").Append(drift.Differences).Append(']');
        }

        bool passed = drifted.Length == HdrGuardedFieldNames.Length && undetected.Length == 0;
        RecordResult(
            "SelfCheck_HdrStateGuard_EveryFieldGuarded",
            passed,
            passed ? $"all {drifted.Length} guarded fields detect their own drift" : $"tableSize={drifted.Length}, guardedFields={HdrGuardedFieldNames.Length}, undetected=[{undetected}]");
    }

    // 同色域裁切场景的纯逻辑自检：CPU 参考须与独立的字面量期望一致（参考生成有误时场景结论不成立），
    // 且字面量表必须拒绝“归一化后误走保亮度去饱和”的旧路径结果（同色域路径的回归表现），否则该场景对这类回归没有分辨力。
    private void VerifySameGamutClipPureLogic()
    {
        Vector3[] reference        = ComputePqPatchReference(SameGamutClipFrame, SameGamutClipOptions);
        int       refDiffVsLiteral = MaxChannelDiff(reference, SameGamutClipLiteralPatches);
        RecordResult(
            "SelfCheck_HdrSameGamutClip_ReferenceMatchesLiteral",
            refDiffVsLiteral <= HdrColorTolerance,
            $"refDiffVsLiteral={refDiffVsLiteral} (tolerance {HdrColorTolerance}), target={SameGamutClipTargetNits} nits, reference=[{FormatPatches(reference)}]");

        Vector3[] preFixPath      = ComputeDesaturatedSameGamutPatches(SameGamutClipTargetNits);
        int       rejected        = CountPatchesOutsideTolerance(preFixPath, SameGamutClipLiteralPatches, HdrColorTolerance);
        string    distinguishable = DescribeDistinguishablePatches(preFixPath, SameGamutClipLiteralPatches);

        // 旧路径按亮度平面压回 [0, 1]，只有品红、红、蓝三块的未激活通道被抬离 0 而可分辨，白、黄、青、绿仍等于字面量。
        string predictedNames = DescribeDistinguishablePatches(SameGamutClipDesaturationPredictions, SameGamutClipLiteralPatches);
        int    predictionDiff = MaxChannelDiff(preFixPath, SameGamutClipDesaturationPredictions);
        bool   rejectedCount  = rejected == SameGamutClipDesaturationPredictionCount;
        bool   nameSetExact   = string.Equals(distinguishable, predictedNames, StringComparison.Ordinal);
        bool   valuesExact    = predictionDiff <= HdrColorTolerance;

        RecordResult(
            "SelfCheck_HdrSameGamutClip_LiteralsRejectDesaturation",
            rejectedCount && nameSetExact && valuesExact,
            $"{rejected}/{preFixPath.Length} pre-fix patches distinguishable [{distinguishable}] (expected exactly {SameGamutClipDesaturationPredictionCount}/{preFixPath.Length} [{predictedNames}]), predictionMaxDiff={predictionDiff} (tolerance {HdrColorTolerance}), target={SameGamutClipTargetNits} nits, predicted=[{FormatPatches(SameGamutClipDesaturationPredictions)}], preFix=[{FormatPatches(preFixPath)}]");
    }

    // 规则表自检：每条用例的实际结果必须等于预期；失败时逐条列出不符的用例。
    private void RecordRuleTable(string resultName, ReadOnlySpan<RuleCase> cases)
    {
        StringBuilder failures = new();
        foreach (RuleCase ruleCase in cases)
        {
            if (ruleCase.Actual == ruleCase.Expected) continue;

            if (failures.Length > 0) failures.Append("; ");
            failures.Append(ruleCase.Text).Append(": expected ").Append(ruleCase.Expected).Append(" got ").Append(ruleCase.Actual);
        }

        RecordResult(resultName, failures.Length == 0, failures.Length == 0 ? $"{cases.Length} rule cases hold" : $"violated=[{failures}]");
    }

    // 手算用例与 Letterbox 约束判定是否一致：自然宽高原样带回，约束宽度等于期望值，且仅当期望为正时才施加约束。
    private static bool MatchesLetterboxPlan(int width, int height, int expectedConstrainedWidth)
    {
        LetterboxConstraintPlan plan = MainWindow.PlanLetterboxConstraint(width, height);
        return plan.NaturalWidthPx == width &&
               plan.NaturalHeightPx == height &&
               plan.ConstrainedWidthPx == expectedConstrainedWidth &&
               plan.ShouldConstrain == (expectedConstrainedWidth > 0);
    }

    // 显式逻辑宽度的取整规则自检：按 Avalonia 的布局向上取整规则推演，每个（缩放, 约束宽度）组合都必须回到意图的物理像素。
    private void VerifyLetterboxLogicalWidthRules()
    {
        double[] scalings = [1.0, 1.1, 1.25, 1.5, 1.75, 2.0, 2.25, 2.5, 3.0];
        StringBuilder violations = new();
        int caseCount = 0;
        foreach (double scaling in scalings)
        {
            for (int widthPx = 16; widthPx < 4000; widthPx += 19)
            {
                LetterboxConstraintPlan plan = new(0, 0, widthPx);
                caseCount++;
                int laidOutPx = (int)Math.Round(RoundUpToLayoutUnit(plan.ToLogicalWidth(scaling), scaling) * scaling);
                if (laidOutPx == widthPx) continue;

                if (violations.Length > 0) violations.Append("; ");
                violations.Append("scaling=").Append(scaling.ToString(CultureInfo.InvariantCulture))
                          .Append(" width=").Append(widthPx).Append(" -> ").Append(laidOutPx);
            }
        }

        RecordResult(
            "SelfCheck_LetterboxLogicalWidth_Rules",
            violations.Length == 0,
            violations.Length == 0 ? $"{caseCount} (scaling, width) cases land on the intended pixel" : $"violated=[{violations}]");
    }

    // 复现 Avalonia 布局对尺寸的向上取整规则（LayoutHelper.RoundLayoutSizeUp）：缩放为 1 时直接向上取整；
    // 否则先把逻辑值按 8 位小数向零截断，乘以缩放后向上取整，再除回逻辑单位。
    private static double RoundUpToLayoutUnit(double logical, double scaling) =>
        scaling == 1.0
            ? Math.Ceiling(logical)
            : Math.Ceiling(Math.Round(logical, 8, MidpointRounding.ToZero) * scaling) / scaling;

    // ===== 画质验收：纯逻辑自检 =====

    // 度量辅助函数的构造输入验证（不依赖 GPU）：期望值全部来自解析式或独立手算，不由被测函数自身产生。
    private void VerifyM4MetricHelperRules()
    {
        VerifyM4StaircaseRules();
        VerifyM4DitherPatternRules();
        VerifyM4LaplacianRules();
        VerifyM4GeometryRules();
    }

    // 理想阶梯与未抖动分数电平：跃变恰为 2 LSB；轮廓相对理想斜坡的 RMSE 等于逐像素残差平方和的闭式；未抖动图案的列 / 块均值残差等于解析值。
    private void VerifyM4StaircaseRules()
    {
        // 每列填 2·min(bar, 63 − bar)：与中区阶梯的真值一致，但不经 10-bit 量化，跃变恰好是 2 LSB。
        CapturedImage staircase = BuildDarkGrayImage(DarkChartWidth, DitherTilePeriod, 0);
        for (int x = 0; x < DarkChartWidth; x++)
        {
            int bar = SyntheticTestBench.GetDarkBandedBarIndex(x, DarkChartWidth);
            FillDarkGrayColumn(staircase, x, 2 * Math.Min(bar, SyntheticTestBench.DarkBandedStepCount - 1 - bar));
        }

        // 理想斜坡按公开公式直接写出：2·max(0, min(x, 1280 − x)·64/1280 − 0.5)。
        const int firstColumn = M4BandedSourceInset;
        const int columnCount = DarkChartWidth - 2 * M4BandedSourceInset;
        float[] ideal = new float[columnCount];
        for (int i = 0; i < ideal.Length; i++)
        {
            int x = firstColumn + i;
            ideal[i] = (float)(2 * Math.Max(0.0, Math.Min(x, DarkChartWidth - x) * 64 / (double)DarkChartWidth - 0.5));
        }

        double[] profile = new double[columnCount];
        MeasureDarkColumnProfile(staircase, firstColumn, 0, columnCount, DitherTilePeriod, profile);
        double staircaseRmse = MeasureProfileRmse(profile, ideal);

        // 残差平方和（LSB²）：完整竖条内 20 列为 4·Σ_{j=0..19}(0.5 − j/20)² = 4·670/400 = 6.7；条 3 只取 j = 4..19（4·376/400），
        // 条 60 只取 j = 0..15（4·440/400）；中间 56 条完整。
        double expectedStaircaseRmse = Math.Sqrt((56 * 6.7 + 4 * 376 / 400.0 + 4 * 440 / 400.0) / columnCount);

        // 未抖动的分数电平：列 x 的电平 (x mod 8)/8，输出为就近舍入的整数码值，残差 0、−1/8、−2/8、−3/8、+4/8、+3/8、+2/8、+1/8，
        // 每周期残差平方和 44/64 = 11/16、残差和 1/2。
        CapturedImage fractional = BuildDarkGrayImage(DitherTilePeriod, DitherTilePeriod, 0);
        float[] level = new float[DitherTilePeriod];
        for (int x = 0; x < DitherTilePeriod; x++)
        {
            level[x] = (x % 8) / 8f;
            FillDarkGrayColumn(fractional, x, (int)MathF.Round(level[x], MidpointRounding.AwayFromZero));
        }

        DarkDitherMetrics undithered = MeasureDarkTopDither(fractional, level, 0, 0, DitherTilePeriod, DitherTilePeriod);

        // 通道互差：整图中性灰，只有一个像素的 B 通道高 1。
        CapturedImage offNeutral = BuildDarkGrayImage(8, 64, 10);
        offNeutral.BgraPixels[3 * 4] = 11;
        (int offNeutralMaxSpread, int offNeutralPixels) = MeasureChannelSpread(offNeutral, 0, 0, 8, 64);

        RecordRuleTable("SelfCheck_M4_MetricHelpers_Rules",
        [
            new RuleCase("ideal staircase: adjacent-column jump is exactly 2 LSB", true, MeasureProfileMaxJump(profile) == 2.0),
            new RuleCase($"ideal staircase: RMSE vs the ideal ramp equals sqrt(383.36/1152) = {expectedStaircaseRmse:F6}", true, Math.Abs(staircaseRmse - expectedStaircaseRmse) < 1e-6),
            new RuleCase("undithered fractional levels: column RMSE equals sqrt(11/128) = 0.293060", true, Math.Abs(undithered.ColumnRmse - Math.Sqrt(11.0 / 128.0)) < 1e-9),
            new RuleCase("undithered fractional levels: 8x64 patch RMSE equals 1/16 = 0.0625", true, Math.Abs(undithered.PatchRmse - 1.0 / 16.0) < 1e-9),
            new RuleCase("undithered fractional levels: patch mean residual never exceeds 1/16", true, Math.Abs(undithered.PatchMeanMaxAbs - 1.0 / 16.0) < 1e-9),
            new RuleCase("undithered fractional levels: every column is flat (max column std 0)", true, undithered.MaxColumnStd < 1e-12 && undithered.ColumnsWithVariance == 0),
            new RuleCase("profile max jump of [0,2,4,3] is 2", true, MeasureProfileMaxJump([0.0, 2.0, 4.0, 3.0]) == 2.0),
            new RuleCase("profile RMSE of [3,5] vs [0,4] is sqrt(5)", true, Math.Abs(MeasureProfileRmse([3.0, 5.0], [0f, 4f]) - Math.Sqrt(5.0)) < 1e-12),
            new RuleCase("profile RMSE without columns is not a number to compare against", true, MeasureProfileRmse([], []) == double.MaxValue),
            new RuleCase("channel spread counts a single off-neutral pixel (max 1, count 1)", true, offNeutralMaxSpread == 1 && offNeutralPixels == 1),
        ]);
    }

    // 蓝噪声抖动图案：按指定平铺相位，用公开的秩表与偏移公式独立推出每列进位数，列 / 块均值残差必须与度量结果一致。
    private void VerifyM4DitherPatternRules()
    {
        // 电平 f = 10 + 1/8（LSB）：像素在 d ≥ 0.5 − 1/8 = 0.375 时进位，即 rank + 0.5 ≥ (1 − 1/8)·4096，rank ≥ 3584；
        // 秩表是 0..4095 的排列，这样的纹素恰有 512 个，平均每列 8 个。列均值残差 = (进位数 − 8)/64，
        // 8 列块的均值残差 = (块内进位数 − 64)/512。
        const float levelLsb             = 10.125f;
        const int   roundUpRankFloor     = 3584;
        const int   expectedUpsPerColumn = 8;
        ReadOnlySpan<ushort> ranks = BlueNoiseLut.Ranks64x64;
        StringBuilder failures = new();
        int caseCount = 0;
        // 每列进位数在遍历相位时复用同一块栈缓冲：放在循环外分配，循环内清零。
        Span<int> ups = stackalloc int[DitherTilePeriod];
        foreach (int phase in DitherPatternPhases)
        {
            ups.Clear();
            for (int column = 0; column < DitherTilePeriod; column++)
            {
                int count = 0;
                for (int row = 0; row < DitherTilePeriod; row++)
                {
                    if (ranks[((row + phase) & 63) * DitherTilePeriod + ((column + phase) & 63)] >= roundUpRankFloor) count++;
                }

                ups[column] = count;
            }

            double columnSumSquares = 0;
            double patchSumSquares  = 0;
            for (int column = 0; column < DitherTilePeriod; column++)
            {
                double residual = (ups[column] - expectedUpsPerColumn) / 64.0;
                columnSumSquares += residual * residual;
            }

            for (int patch = 0; patch < DitherTilePeriod / DitherPatchWidth; patch++)
            {
                int sum = 0;
                for (int dx = 0; dx < DitherPatchWidth; dx++)
                    sum += ups[patch * DitherPatchWidth + dx];

                double residual = (sum - expectedUpsPerColumn * DitherPatchWidth) / (64.0 * DitherPatchWidth);
                patchSumSquares += residual * residual;
            }

            double expectedColumnRmse = Math.Sqrt(columnSumSquares / DitherTilePeriod);
            double expectedPatchRmse  = Math.Sqrt(patchSumSquares / (DitherTilePeriod / DitherPatchWidth));
            float[] reference = new float[DitherTilePeriod];
            Array.Fill(reference, levelLsb);
            DarkDitherMetrics measured = MeasureDarkTopDither(BuildDitherPatternImage(levelLsb, phase), reference, 0, 0, DitherTilePeriod, DitherTilePeriod);
            caseCount++;

            if (Math.Abs(measured.ColumnRmse - expectedColumnRmse) < 1e-9 &&
                Math.Abs(measured.PatchRmse - expectedPatchRmse) < 1e-9 &&
                measured.MaxColumnStd > M4DitheredColumnStd &&
                measured.ColumnsWithVariance == DitherTilePeriod)
                continue;

            failures.Append($"phase={phase}: columnRmse={measured.ColumnRmse:F6} expected {expectedColumnRmse:F6}, patchRmse={measured.PatchRmse:F6} expected {expectedPatchRmse:F6}, columnsWithVariance={measured.ColumnsWithVariance}; ");
        }

        RecordResult("SelfCheck_M4_DitherPattern_HandComputed", failures.Length == 0,
                     failures.Length == 0 ? $"{caseCount} phases: column / patch mean residuals match the rank-table count" : $"violated=[{failures}]");
    }

    // 用蓝噪声按指定平铺相位抖动后的中性灰图案：屏幕列 c、行 r 对应纹素 (c + phase, r + phase)，输出为就近舍入的 8-bit 码值。
    private static CapturedImage BuildDitherPatternImage(float levelLsb, int phase)
    {
        CapturedImage image = BuildDarkGrayImage(DitherTilePeriod, DitherTilePeriod, 0);
        for (int y = 0; y < DitherTilePeriod; y++)
        {
            for (int x = 0; x < DitherTilePeriod; x++)
            {
                Vector3 dithered = BlueNoiseLut.ApplyOrderedDither(new Vector3(levelLsb / 255f), x + phase, y + phase);
                SetDarkGrayPixel(image, x, y, (byte)MathF.Round(dithered.X * 255f, MidpointRounding.AwayFromZero));
            }
        }

        return image;
    }

    // 拉普拉斯锐度：16×8 图在 12 的底上画一条 1 px 亮线（y = 4，x = 4..11，值 220）。内部像素共 14×6 = 84 个，
    // 线两端 2 个像素各 624、线内 6 个像素各 416、线上下 16 个与两端外侧 2 个像素各 208，能量 = 7488/84。
    // 同一份手算能量再驱动细线保持判据的正负例：两侧一致才通过，锐度、峰值或笔画像素任一项退化都必须失败。
    private void VerifyM4LaplacianRules()
    {
        const int expectedSum  = 2 * 624 + 6 * 416 + 18 * 208;
        const int strokeCode   = 220;
        const int strokePixels = 12;
        CapturedImage flat = BuildDarkGrayImage(16, 8, 12);
        CapturedImage line = BuildDarkGrayImage(16, 8, 12);
        for (int x = 4; x <= 11; x++)
            SetDarkGrayPixel(line, x, 4, strokeCode);

        double flatEnergy         = ComputeLaplacianEnergy(flat, 0, 0, 16, 8);
        double lineEnergy         = ComputeLaplacianEnergy(line, 0, 0, 16, 8);
        double expectedLineEnergy = expectedSum / 84.0;

        DarkTextMetrics sharp      = new(strokePixels, expectedLineEnergy, strokeCode);
        DarkTextComparison kept    = new("sharp", strokeCode, sharp, sharp);
        DarkTextComparison blurred = new("sharp", strokeCode, sharp,
                                         new DarkTextMetrics(strokePixels, expectedLineEnergy * 0.94, strokeCode));
        DarkTextComparison dimmed  = new("sharp", strokeCode, sharp,
                                         new DarkTextMetrics(strokePixels, expectedLineEnergy, strokeCode - 3));
        DarkTextComparison sparse  = new("sharp", strokeCode, new DarkTextMetrics(9, expectedLineEnergy, strokeCode), sharp);

        RecordRuleTable("SelfCheck_M4_LaplacianRules",
        [
            new RuleCase($"1 px line energy equals {expectedSum}/84 = {expectedLineEnergy:F4}", true, Math.Abs(lineEnergy - expectedLineEnergy) < 1e-6),
            new RuleCase("flat background energy is 0", true, flatEnergy < 1e-9),
            new RuleCase("equal sharpness and peak on both sides passes with retention 1", true, kept.Passed && kept.Retention == 1.0),
            new RuleCase("sharpness retention 0.94 is rejected", true, !blurred.Passed && Math.Abs(blurred.Retention - 0.94) < 1e-12),
            new RuleCase("a 3 LSB peak decay is rejected", true, dimmed.PeakDecay == 3 && !dimmed.Passed),
            new RuleCase("9 stroke pixels in the off-side ROI is rejected", true, !sparse.Passed),
        ]);
    }

    // 像素计数与几何换算：全零列、笔画像素、解码参考值、行块、列范围、参考值插值、文字矩形映射与精确黑列数，期望值均由公式手算。
    private void VerifyM4GeometryRules()
    {
        // 列 0..2 为精确黑，其余列为 1；把 (2, 10) 抬为 1 后连续全零列只剩 2。
        CapturedImage blackColumns = BuildDarkGrayImage(16, 64, 1);
        for (int x = 0; x < 3; x++)
            FillDarkGrayColumn(blackColumns, x, 0);

        int leadingBlack = CountLeadingBlackColumns(blackColumns, 0, 0, 64);
        SetDarkGrayPixel(blackColumns, 2, 10, 1);
        int leadingBlackAfterLift = CountLeadingBlackColumns(blackColumns, 0, 0, 64);

        CapturedImage nearValue = BuildDarkGrayImage(4, 1, 0);
        SetDarkGrayPixel(nearValue, 0, 0, 46);
        SetDarkGrayPixel(nearValue, 1, 0, 48);
        SetDarkGrayPixel(nearValue, 2, 0, 50);
        SetDarkGrayPixel(nearValue, 3, 0, 51);

        // SDR 暗场图顶区：Y(x) = round(64 + 876·(32/255)·x/1279)，x ≤ 5 时为 64，x = 6 时上到 65。
        float[] topColumns = BuildDarkDecodedColumns(M4SdrDarkScene.Frame, x => SyntheticTestBench.GetDarkGradientTopValue(x, DarkChartWidth, TransferFunction.Srgb));

        // 行块：[0, 272) 避让后为 [4, 268)，放 4 个周期；[272, 509.5) 避让后为 [276, 505]，放 3 个周期；[0, 60) 放不下。
        bool rowsTop      = TryGetDarkRegionRows(0, 272, out int topRowStart, out int topRowCount) && topRowStart == 4 && topRowCount == 256;
        bool rowsMiddle   = TryGetDarkRegionRows(272, 509.5, out int middleRowStart, out int middleRowCount) && middleRowStart == 276 && middleRowCount == 192;
        bool rowsTooSmall = !TryGetDarkRegionRows(0, 60, out _, out _);

        DarkCaptureGeometry letterbox = new(85.56, 0, 1208.89, 680);
        GetDarkContentColumns(letterbox, 1380, out int contentStart, out int contentCount);

        // 缩放比 0.5：源列 [64, 1216) 对应列中心 [cx + 64.5·0.5, cx + 1216.5·0.5)，即 [132, 708)。
        DarkCaptureGeometry half = new(100, 50, 640, 360);
        GetDarkSourceColumns(half, M4BandedSourceInset, DarkChartWidth - M4BandedSourceInset, out int sourceStart, out int sourceCount);

        float[] columns = [0f, 10f, 20f];
        float[] interpolated = new float[5];
        InterpolateDarkColumns(columns, new DarkCaptureGeometry(10, 0, DarkChartWidth, DarkChartHeight), 9, 5, interpolated);

        (int roiX, int roiY, int roiWidth, int roiHeight) = MapDarkSourceRect(half, 8, 548, 341, 7, DarkTextRoiPadPx);

        // 6 个精确黑源列、缩放比 0.5：列 100（抽头 −1..2）与 101（抽头 1..4）全黑，列 102 的抽头到 6。
        int exactBlack = CountExactBlackColumns(half, 100, 6);

        RecordRuleTable("SelfCheck_M4_HelperGeometryRules",
        [
            new RuleCase("leading all-black columns counted (3)", true, leadingBlack == 3),
            new RuleCase("a single lifted pixel ends the black run (2)", true, leadingBlackAfterLift == 2),
            new RuleCase("pixels within ±2 of 48 among [46,48,50,51] counted (3)", true, CountPixelsNearValue(nearValue, 0, 0, 4, 1, 48, 2) == 3),
            new RuleCase($"SDR dark chart top ramp starts with exactly {DarkExactBlackSourceColumns} all-black source columns", true, CountLeadingZeroColumns(topColumns) == DarkExactBlackSourceColumns),
            new RuleCase("rows [0,272) -> start 4, 256 rows", true, rowsTop),
            new RuleCase("rows [272,509.5) -> start 276, 192 rows", true, rowsMiddle),
            new RuleCase("rows [0,60) hold no 64-row block", true, rowsTooSmall),
            new RuleCase("content columns of cx=85.56 cw=1208.89 in 1380 px -> [86, 1294)", true, contentStart == 86 && contentCount == 1208),
            new RuleCase("source columns [64,1216) at scale 0.5 -> [132, 708)", true, sourceStart == 132 && sourceCount == 576),
            new RuleCase("reference interpolation clamps at both ends -> [0,0,10,20,20]", true, interpolated[0] == 0f && interpolated[1] == 0f && interpolated[2] == 10f && interpolated[3] == 20f && interpolated[4] == 20f),
            new RuleCase("text rect (8,548,341,7) + 3 px at cx=100 scale 0.5 -> (101,321) 177x10", true, roiX == 101 && roiY == 321 && roiWidth == 177 && roiHeight == 10),
            new RuleCase("exact-black screen columns for 6 black source columns at scale 0.5 -> 2", true, exactBlack == 2),
        ]);
    }

    // 构造中性灰测试图：每个像素三通道同为 backgroundCode，alpha 置 255。
    private static CapturedImage BuildDarkGrayImage(int width, int height, int backgroundCode)
    {
        CapturedImage image = new(width, height, new byte[width * height * 4]);
        for (int i = 0; i < image.BgraPixels.Length; i += 4)
        {
            image.BgraPixels[i]     = (byte)backgroundCode;
            image.BgraPixels[i + 1] = (byte)backgroundCode;
            image.BgraPixels[i + 2] = (byte)backgroundCode;
            image.BgraPixels[i + 3] = 255;
        }

        return image;
    }

    // 把一整列写成同一中性灰码值。
    private static void FillDarkGrayColumn(CapturedImage image, int x, int code)
    {
        for (int y = 0; y < image.Height; y++)
            SetDarkGrayPixel(image, x, y, code);
    }

    // 写入单个中性灰像素。
    private static void SetDarkGrayPixel(CapturedImage image, int x, int y, int code)
    {
        int idx = (y * image.Width + x) * 4;
        image.BgraPixels[idx]     = (byte)code;
        image.BgraPixels[idx + 1] = (byte)code;
        image.BgraPixels[idx + 2] = (byte)code;
        image.BgraPixels[idx + 3] = 255;
    }

    // 画质场景守卫的纯逻辑自检：正负例确认守卫接受逐字段一致且分支前提成立的活状态，并拒绝字段漂移、分支前提不符、
    // 呈现证据不足、上传路径不符、引擎未初始化与截图 ROI 不足。期望全部由场景常量构造，不依赖窗口状态。
    private void VerifyM4StateGuardRules()
    {
        // 以 PQ 暗场图、Deband 开启的场景为基准：HDR 元数据非零，各字段的漂移都是真实变化。
        M4Scene               scene   = M4PqDarkScene;
        SandboxQualityOptions quality = M4DebandOnQuality;
        VideoRenderOptions    options = BuildM4RenderOptions(scene, quality);

        // 正例：活状态与场景常量完全一致。
        M4SceneGuardResult exact = EvaluateM4SceneGuard(scene.Frame, options, "R16_UNORM", 500, 503, true, true, true, scene, quality, true, true);
        RecordResult("SelfCheck_M4_StateGuard_ExactMatchAccepted", exact.MaySample, $"maySample={exact.MaySample}, mismatchedFields={exact.Guard.MismatchCount}, deband.NeedsPass={exact.DebandNeedsPass}, toneMap.NeedsPass={exact.ToneMapNeedsPass}");

        VerifyEveryM4GuardedFieldDetectsDrift(scene, quality);

        VideoRenderOptions   sdrOnOptions  = BuildM4RenderOptions(M4SdrDarkScene, M4DebandOnQuality);
        VideoRenderOptions   sdrOffOptions = BuildM4RenderOptions(M4SdrDarkScene, M4DitherOffQuality);
        VideoRenderOptions   pqOffOptions  = BuildM4RenderOptions(M4PqDarkScene, M4DebandOffQuality);
        VideoFrameDescriptor sdrFrame      = M4SdrDarkScene.Frame;
        VideoFrameDescriptor pqFrame       = scene.Frame;

        // 负例：行的分支前提写错——SDR 场景声称色调映射介入，或 Deband 开启 / 关闭的状态互相对调。
        M4SceneGuardResult sdrAsToneMapped = EvaluateM4SceneGuard(sdrFrame, sdrOffOptions, "R16_UNORM", 500, 503, true, true, true, M4SdrDarkScene, M4DitherOffQuality, false, true);
        M4SceneGuardResult onAsDebandOff   = EvaluateM4SceneGuard(pqFrame, options, "R16_UNORM", 500, 503, true, true, true, scene, quality, false, true);
        M4SceneGuardResult offAsDebandOn   = EvaluateM4SceneGuard(pqFrame, pqOffOptions, "R16_UNORM", 500, 503, true, true, true, scene, M4DebandOffQuality, true, true);

        // 负例：帧描述符与选项都已切换，但切换后只呈交了 2 帧。
        M4SceneGuardResult notPresented = EvaluateM4SceneGuard(pqFrame, options, "R16_UNORM", 500, 502, true, true, true, scene, quality, true, true);

        // 负例：10-bit 帧却走 8-bit 上传路径。
        M4SceneGuardResult wrongUploadPath = EvaluateM4SceneGuard(pqFrame, options, "R8_UNORM", 500, 503, true, true, true, scene, quality, true, true);

        // 负例：窗口太小放不下 64 行块，或引擎尚未初始化。
        M4SceneGuardResult roiTooSmall    = EvaluateM4SceneGuard(pqFrame, options, "R16_UNORM", 500, 503, true, true, false, scene, quality, true, true);
        M4SceneGuardResult notInitialized = EvaluateM4SceneGuard(pqFrame, options, "R16_UNORM", 500, 503, true, false, true, scene, quality, true, true);

        // 正例：稳态场景不要求呈现证据，计数与切换时刻相同也允许采样，但状态仍须逐字段一致。
        M4SceneGuardResult presentationNotRequired = EvaluateM4SceneGuard(pqFrame, options, "R16_UNORM", 500, 500, false, true, true, scene, quality, true, true);

        // 其余三种 (deband.NeedsPass, toneMap.NeedsPass) 组合的活状态都被接受，且两个实际值如实带出。
        M4SceneGuardResult sdrOff = EvaluateM4SceneGuard(sdrFrame, sdrOffOptions, "R16_UNORM", 500, 503, true, true, true, M4SdrDarkScene, M4DitherOffQuality, false, false);
        M4SceneGuardResult sdrOn  = EvaluateM4SceneGuard(sdrFrame, sdrOnOptions, "R16_UNORM", 500, 503, true, true, true, M4SdrDarkScene, M4DebandOnQuality, true, false);
        M4SceneGuardResult pqOff  = EvaluateM4SceneGuard(pqFrame, pqOffOptions, "R16_UNORM", 500, 503, true, true, true, scene, M4DebandOffQuality, false, true);

        RecordRuleTable("SelfCheck_M4_StateGuard_Rules",
        [
            new RuleCase("SDR scene claiming tone-map pass rejected on toneMap.NeedsPass only", true, !sdrAsToneMapped.MaySample && sdrAsToneMapped.Guard.MismatchCount == 1 && sdrAsToneMapped.Guard.Differences.Contains("toneMap.NeedsPass: expected=True actual=False", StringComparison.Ordinal)),
            new RuleCase("deband-on state claiming deband off rejected on deband.NeedsPass only", true, !onAsDebandOff.MaySample && onAsDebandOff.Guard.MismatchCount == 1 && onAsDebandOff.Guard.Differences.Contains("deband.NeedsPass: expected=False actual=True", StringComparison.Ordinal)),
            new RuleCase("deband-off state claiming deband on rejected on deband.NeedsPass only", true, !offAsDebandOn.MaySample && offAsDebandOn.Guard.MismatchCount == 1 && offAsDebandOn.Guard.Differences.Contains("deband.NeedsPass: expected=True actual=False", StringComparison.Ordinal)),
            new RuleCase("only 2 frames since the switch not sampled", true, !notPresented.MaySample && notPresented.Guard.PresentedDelta == 2 && notPresented.Guard.MismatchCount == 0),
            new RuleCase("8-bit upload path for a 10-bit frame not sampled", true, !wrongUploadPath.MaySample && !wrongUploadPath.Guard.EngineHoldsSceneFrame && wrongUploadPath.Guard.MismatchCount == 0),
            new RuleCase("view too small for the ROIs rejected on darkChartRoi", true, !roiTooSmall.MaySample && roiTooSmall.Guard.Differences.Contains("darkChartRoi:", StringComparison.Ordinal)),
            new RuleCase("engine not initialized rejected on engineInitialized", true, !notInitialized.MaySample && notInitialized.Guard.Differences.Contains("engineInitialized:", StringComparison.Ordinal)),
            new RuleCase("steady-state guard without presentation evidence may sample", true, presentationNotRequired.MaySample),
            new RuleCase("branch premises reported: (deband, toneMap) = (false, false) / (true, false) / (false, true) / (true, true)", true, !sdrOff.DebandNeedsPass && !sdrOff.ToneMapNeedsPass && sdrOff.MaySample && sdrOn.DebandNeedsPass && !sdrOn.ToneMapNeedsPass && sdrOn.MaySample && !pqOff.DebandNeedsPass && pqOff.ToneMapNeedsPass && pqOff.MaySample && exact.DebandNeedsPass && exact.ToneMapNeedsPass),
        ]);
    }

    // 逐字段漂移自检：每个受控字段单独改变时必须恰好被检出该字段，确认守卫没有漏掉任何断言字段。
    // Deband 开关的漂移同时改变了它自己的分支前提，期望前提随漂移值给出，使不一致项恰好只有该字段。
    private void VerifyEveryM4GuardedFieldDetectsDrift(M4Scene scene, SandboxQualityOptions quality)
    {
        VideoFrameDescriptor frame   = scene.Frame;
        VideoRenderOptions   options = BuildM4RenderOptions(scene, quality);
        (VideoFrameDescriptor Frame, VideoRenderOptions Options, bool DebandPass)[] drifted =
        [
            (frame with { Width = frame.Width / 2 }, options, true),
            (frame with { Height = frame.Height / 2 }, options, true),
            (frame with { PixelFormat = PixelFormat.P010 }, options, true),
            (frame with { ColorMatrix = ColorMatrix.Bt709 }, options, true),
            (frame with { ColorPrimaries = ColorPrimaries.Bt709 }, options, true),
            (frame with { TransferFunction = TransferFunction.Srgb }, options, true),
            (frame with { ColorRange = ColorRange.Full }, options, true),
            (frame with { HdrMetadata = frame.HdrMetadata with { MasteringDisplayMaxLuminance = 4000f } }, options, true),
            (frame with { HdrMetadata = frame.HdrMetadata with { MasteringDisplayMinLuminance = 0.01f } }, options, true),
            (frame with { HdrMetadata = frame.HdrMetadata with { MaxContentLightLevel = 4000f } }, options, true),
            (frame with { HdrMetadata = frame.HdrMetadata with { MaxFrameAverageLightLevel = 0f } }, options, true),
            (frame, options with { PeakNits = 1000f }, true),
            (frame, options with { TargetNits = 100f }, true),
            (frame, options with { TargetTransfer = TransferFunction.Bt1886 }, true),
            (frame, options with { ToneMappingEnabled = false }, true),
            (frame, options with { OverrideContentPeakNits = false }, true),
            (frame, options with { ScalingFilter = ScalingFilter.Bilinear }, true),
            (frame, options with { DebandEnabled = false }, false),
            (frame, options with { DebandIterations = 1 }, true),
            (frame, options with { DebandThreshold = M4DebandLowThreshold }, true),
            (frame, options with { DebandRange = 8f }, true),
            (frame, options with { DitherEnabled = false }, true),
        ];

        StringBuilder undetected = new();
        for (int i = 0; i < drifted.Length && i < M4GuardedFieldNames.Length; i++)
        {
            M4SceneGuardResult drift    = EvaluateM4SceneGuard(drifted[i].Frame, drifted[i].Options, "R16_UNORM", 500, 519, true, true, true, scene, quality, drifted[i].DebandPass, true);
            bool             detected = drift.Guard.MismatchCount == 1 && drift.Guard.Differences.StartsWith(M4GuardedFieldNames[i] + ":", StringComparison.Ordinal);
            if (detected) continue;

            if (undetected.Length > 0) undetected.Append("; ");
            undetected.Append(M4GuardedFieldNames[i]).Append("->[").Append(drift.Guard.Differences).Append(']');
        }

        bool passed = drifted.Length == M4GuardedFieldNames.Length && undetected.Length == 0;
        RecordResult("SelfCheck_M4_StateGuard_EveryFieldGuarded", passed,
                     passed ? $"all {drifted.Length} guarded fields detect their own drift" : $"tableSize={drifted.Length}, guardedFields={M4GuardedFieldNames.Length}, undetected=[{undetected}]");
    }

    // 纯逻辑规则表的用例：描述、预期结果与被测函数的实际结果。
    private readonly record struct RuleCase(string Text, bool Expected, bool Actual);
}
