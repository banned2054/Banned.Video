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
}
