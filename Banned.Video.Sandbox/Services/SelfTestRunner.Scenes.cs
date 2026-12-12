using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using System.Globalization;
using System.Numerics;
using static Banned.Video.Sandbox.Utils.DarkChartMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    // HDR 基准调优取值：BT.2390 开启、强制 Peak=10000 nits、Target=203 nits、sRGB 输出。
    private static readonly SandboxHdrOptions HdrBaselineOptions = new(10000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: true);

    // 关闭 BT.2390 滚降的调优取值：其余项与基准相同，关闭后按目标峰值归一化并直接裁切。
    private static readonly SandboxHdrOptions ToneMappingOffOptions = HdrBaselineOptions with { ToneMappingEnabled = false };

    // 同色域裁切场景的目标峰值取 507.5 nits（= 1000 × 203 ÷ 400），等比复现评审样例“1000 nits 色块 ÷ 507.5 nits 目标 = 400 ÷ 203”：
    // 底区 1000 nits 色块归一化后为 1.9704，红色块亮度约 0.419，修复前路径在红、品红、蓝三块上都与字面量期望拉开明显差距。
    private const float SameGamutClipTargetNits = 507.5f;

    // 同色域裁切场景的调优取值：在关闭滚降的基础上改用 507.5 nits 目标峰值，其余项不变。
    private static readonly SandboxHdrOptions SameGamutClipOptions = ToneMappingOffOptions with { TargetNits = SameGamutClipTargetNits };

    // 同色域裁切场景的帧侧预期：PQ 阶梯图仍按 BT.2020 矩阵编码，描述符原色却声明为 BT.709（与目标原色相同），
    // 使色调映射阶段走同色域路径；调优取值只把目标峰值换成 507.5 nits，关闭滚降这一点与 ToneMappingOffOptions 一致。
    private static readonly VideoFrameDescriptor SameGamutClipFrame =
        CreatePqFrameExpectation(PixelFormat.Yuv420P10Le) with { ColorPrimaries = ColorPrimaries.Bt709 };

    // 同色域裁切场景底区色块的独立字面量期望（8-bit RGB），不经任何参考实现推导：
    // 各激活通道 1000 nits 按目标峰值 507.5 nits 归一化后为 1.9704，超出 [0, 1] 被逐通道硬裁切为 1；未激活通道保持 0。
    private static readonly Vector3[] SameGamutClipLiteralPatches =
    [
        new(255f, 255f, 255f),   // white
        new(255f, 255f, 0f),     // yellow
        new(0f, 255f, 255f),     // cyan
        new(0f, 255f, 0f),       // green
        new(255f, 0f, 255f),     // magenta
        new(255f, 0f, 0f),       // red
        new(0f, 0f, 255f),       // blue
    ];

    // 同色域裁切场景的旧路径（归一化后误走保亮度去饱和）预测值（8-bit RGB），与字面量表一样独立于参考实现：
    // 品红、红、蓝三块按 BT.709 亮度压回 [0, 1]、未激活通道被抬离 0，因此可分辨；白、黄、青、绿仍逐通道为 0/255。
    private static readonly Vector3[] SameGamutClipDesaturationPredictions =
    [
        new(255f, 255f, 255f),   // white
        new(255f, 255f, 0f),     // yellow
        new(0f, 255f, 255f),     // cyan
        new(0f, 255f, 0f),       // green
        new(255f, 167f, 255f),   // magenta
        new(255f, 140f, 140f),   // red
        new(78f, 78f, 255f),     // blue
    ];

    // 上述预测中与字面量可分辨的色块数：恰好为品红、红、蓝三块。
    private const int SameGamutClipDesaturationPredictionCount = 3;

    // PQ 阶梯图的帧侧预期（供基准参考值显式传入）：像素格式不影响 CPU 参考值，固定取三平面 10-bit。
    private static readonly VideoFrameDescriptor PqStepChartFrame = CreatePqFrameExpectation(PixelFormat.Yuv420P10Le);

    // 场景守卫逐字段断言的全部字段名；纯逻辑自检按它逐项注入漂移，确认没有漏掉任何字段。
    private static readonly string[] HdrGuardedFieldNames =
    [
        "width", "height", "pixelFormat", "colorMatrix", "colorPrimaries", "transfer", "range",
        "maxContentLightLevel", "masteringDisplayMaxLuminance",
        "peakNits", "targetNits", "targetTransfer", "toneMappingEnabled", "overrideContentPeakNits",
    ];

    // 底区色块顺序与 SyntheticTestBench.HdrColorPatchCount 一致。
    private static readonly string[] HdrColorPatchNames = ["white", "yellow", "cyan", "green", "magenta", "red", "blue"];

    // SDR 暗场图：1280×720、BT.709 矩阵与原色、sRGB、Limited，不带 HDR 静态元数据，色调映射阶段不介入。
    private static readonly M4Scene M4SdrDarkScene = new(SandboxPattern.DarkGradientChart,
                                                         new VideoFrameDescriptor(DarkChartWidth, DarkChartHeight, PixelFormat.Yuv420P10Le, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited),
                                                         HdrBaselineOptions,
                                                         UsesDescriptorTemplate: false);

    // PQ 暗场图：内容按 PQ 模式生成，描述符经模板声明 BT.2020 矩阵与原色、PQ 传输函数与静态元数据（母版峰值与 MaxCLL 均为 10000 nits）。
    private static readonly M4Scene M4PqDarkScene = new(SandboxPattern.DarkGradientChart,
                                                        new VideoFrameDescriptor(DarkChartWidth, DarkChartHeight, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
                                                                                new HdrMetadata(10000f, 0f, 10000f, 400f)),
                                                        HdrBaselineOptions,
                                                        UsesDescriptorTemplate: true);

    // PQ 阶梯图：帧侧预期沿用既有常量（BT.2020 / PQ / Limited，MaxCLL 与母版峰值均为 10000 nits）；
    // 静态元数据四项都参与断言，MaxFALL 取合成测试图推荐描述符给出的固定值。
    private static readonly M4Scene M4PqStepScene = new(SandboxPattern.PqStepChart,
                                                        PqStepChartFrame with { HdrMetadata = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P10Le).HdrMetadata },
                                                        HdrBaselineOptions,
                                                        UsesDescriptorTemplate: false);

    // 画质状态。Deband 关闭且抖动开启的状态兼作抖动对照的开启侧与 Deband 对照的关闭侧。
    private static readonly SandboxQualityOptions M4DitherOffQuality    = new(false, M4DebandIterations, M4DebandThreshold, M4DebandRange, false);
    private static readonly SandboxQualityOptions M4DebandOffQuality    = new(false, M4DebandIterations, M4DebandThreshold, M4DebandRange, true);
    private static readonly SandboxQualityOptions M4DebandOnQuality     = new(true, M4DebandIterations, M4DebandThreshold, M4DebandRange, true);
    private static readonly SandboxQualityOptions M4LowThresholdQuality = new(true, M4DebandIterations, M4DebandLowThreshold, M4DebandRange, true);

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

    /// <summary>
    ///     <para>逐项比较固定的帧与 HDR 预期，画质场景在此基础上追加专属检查。</para>
    ///     <para>Checks fixed frame and HDR expectations before any quality-specific checks.</para>
    /// </summary>
    private static SceneDifferences CompareSceneState(
        VideoFrameDescriptor frame, VideoRenderOptions options, VideoFrameDescriptor expected, SandboxHdrOptions hdr)
    {
        SceneDifferences differences = new();
        differences.Check("width", expected.Width, frame.Width);
        differences.Check("height", expected.Height, frame.Height);
        differences.Check("pixelFormat", expected.PixelFormat, frame.PixelFormat);
        differences.Check("colorMatrix", expected.ColorMatrix, frame.ColorMatrix);
        differences.Check("colorPrimaries", expected.ColorPrimaries, frame.ColorPrimaries);
        differences.Check("transfer", expected.TransferFunction, frame.TransferFunction);
        differences.Check("range", expected.ColorRange, frame.ColorRange);
        differences.Check("maxContentLightLevel", expected.HdrMetadata.MaxContentLightLevel, frame.HdrMetadata.MaxContentLightLevel);
        differences.Check("masteringDisplayMaxLuminance", expected.HdrMetadata.MasteringDisplayMaxLuminance, frame.HdrMetadata.MasteringDisplayMaxLuminance);
        differences.Check("peakNits", hdr.PeakNits, options.PeakNits);
        differences.Check("targetNits", hdr.TargetNits, options.TargetNits);
        differences.Check("targetTransfer", hdr.TargetTransfer, options.TargetTransfer);
        differences.Check("toneMappingEnabled", hdr.ToneMappingEnabled, options.ToneMappingEnabled);
        differences.Check("overrideContentPeakNits", hdr.OverridePeakNits, options.OverrideContentPeakNits);
        return differences;
    }

    /// <summary>
    ///     <para>收集一次场景检查的字段差异，统一核对呈现和上传证据。</para>
    ///     <para>Collects field mismatches for one scene and checks presentation and upload evidence.</para>
    /// </summary>
    private sealed class SceneDifferences
    {
        private readonly List<string> _items = [];

        /// <summary>
        ///     <para>只记录与预期不符的字段及其实际值。</para>
        ///     <para>Records only fields that differ from their expected values.</para>
        /// </summary>
        internal void Check<T>(string field, T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                _items.Add(string.Create(CultureInfo.InvariantCulture, $"{field}: expected={expected} actual={actual}"));
        }

        /// <summary>
        ///     <para>按场景的预期像素格式和呈现要求生成守卫结论。</para>
        ///     <para>Evaluates the expected pixel format and presentation requirements for this scene.</para>
        /// </summary>
        internal SceneGuardResult Evaluate(PixelFormat format, string uploadPath, long atSwitch, long now, bool requirePresentation) =>
            new(_items.Count, string.Join("; ", _items), now - atSwitch,
                !requirePresentation || HasPresentedSinceSwitch(atSwitch, now, MinPresentedFramesAfterSwitch),
                MatchesUploadPath(uploadPath, format), uploadPath);
    }

    // HDR 验收场景定义：步骤名、结果项名、测试图、帧侧预期与调优取值全部为常量，同时用于下发配置、断言活状态与生成参考值。
    private readonly record struct HdrScene(
        string               StepName,
        string[]             ResultNames,
        SandboxPattern       Pattern,
        VideoFrameDescriptor Frame,
        SandboxHdrOptions    Options);

    // 场景守卫的判定结果（纯数据）。
    private readonly record struct SceneGuardResult(
        int    MismatchCount,
        string Differences,
        long   PresentedDelta,
        bool   PresentedSinceSwitch,
        bool   EngineHoldsSceneFrame,
        string UploadPath)
    {
        /// <summary>
        ///     <para>格式化两组守卫共同的差异、呈现和上传证据。</para>
        ///     <para>Formats the differences, presentation evidence and upload path shared by both guards.</para>
        /// </summary>
        internal string Describe(long atSwitch, long now, bool requirePresentation)
        {
            string diff = MismatchCount == 0 ? string.Empty : " [" + Differences + "]";
            string requirement = requirePresentation ? $"need >= {MinPresentedFramesAfterSwitch} since the switch" : "not required";
            return string.Create(CultureInfo.InvariantCulture,
                                 $"mismatchedFields={MismatchCount}{diff}, presentedAtSwitch={atSwitch}, presentedNow={now} ({requirement}), " +
                                 $"presentedSinceSwitch={PresentedSinceSwitch}, engineHoldsSceneFrame={EngineHoldsSceneFrame}, uploadPath=\"{UploadPath}\"");
        }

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

    // 画质验收场景：测试图、帧侧预期（含 HDR 静态元数据）、调优取值，以及下发配置时是否经描述符模板携带 PQ 传输函数与元数据。
    private readonly record struct M4Scene(
        SandboxPattern       Pattern,
        VideoFrameDescriptor Frame,
        SandboxHdrOptions    Hdr,
        bool                 UsesDescriptorTemplate);

    // 画质场景守卫的判定结果：通用守卫结论之外，附带两个分支前提的实际取值，供守卫行写出。
    private readonly record struct M4SceneGuardResult(SceneGuardResult Guard, bool DebandNeedsPass, bool ToneMapNeedsPass)
    {
        // 活状态与场景预期逐字段一致、分支前提成立、呈现证据成立且引擎持有该场景位深的帧时，才允许采样。
        public bool MaySample => Guard.MaySample;

        // 不允许采样时的原因（含分支前提不符的说明）。
        public string SkipReason => Guard.SkipReason;
    }
}
