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
