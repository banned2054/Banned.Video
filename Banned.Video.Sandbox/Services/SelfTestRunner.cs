using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Presentation.Views;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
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

    // A/B 回退分支自检：基准脚本把 LUMA 亮度减半，效果可辨识且 1× 输出不改变尺寸，输入资源因此保持原样；
    // 热换脚本解析合法但 GLSL 类型不匹配（vec4 + mat4 没有可用运算符），编译必然失败。
    internal const string HookFallbackGoodScript =
        """
        //!DESC hot swap baseline luminance halving
        //!HOOK LUMA
        //!BIND HOOKED
        vec4 hook()
        {
            return HOOKED_texOff(0) * 0.5;
        }
        """;

    internal const string HookFallbackBrokenScript =
        """
        //!DESC hot swap broken compile
        //!HOOK LUMA
        //!BIND HOOKED
        vec4 hook()
        {
            return HOOKED_texOff(0) + mat4(1.0);
        }
        """;

    // 逻辑名不带扩展名：两份脚本都不是磁盘上的真实文件，避免与外部加载的脚本混淆。
    private const string HookFallbackGoodName   = "HotSwapGood";
    private const string HookFallbackBrokenName = "HotSwapBroken";

    // 基准场景的像素格式：8-bit 三平面，B 步骤再切到同尺寸的 P010，使回退只由源资源重建触发。
    private const PixelFormat HookFallbackBaseFormat = PixelFormat.Yuv420P;

    // A、B 两步的结果行名固定不变，便于在报告中检索回退分支证据。
    private const string HookHotSwapStepName       = "HookHotSwapFailure_KeepsOldGraph";
    private const string HookSourceRebuildStepName = "HookSourceRebuildFailure_FallsBackToBasePipeline";

    private const string ExternalHookSkipReason =
        "skipped because --hook loaded an external shader; this step installs its own scripts and would overwrite it";

    // 装载与切换后的等待拍数：下一拍内视频控件必然已呈现若干帧，建图尝试与失败指纹抑制都有帧可观测。
    private const int HookFallbackSettleTicks = 10;

    // 观察窗口覆盖十余帧：失败指纹抑制生效时重建增量恒为 1，逐帧重试缺陷会让增量随帧数增长。
    private const int HookFallbackObservationTicks = 10;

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

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(20);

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
    private static readonly HdrFrameExpectation SameGamutClipFrame =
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
    private static readonly HdrFrameExpectation PqStepChartFrame = CreatePqFrameExpectation(PixelFormat.Yuv420P10Le);

    // 场景守卫逐字段断言的全部字段名；纯逻辑自检按它逐项注入漂移，确认没有漏掉任何字段。
    private static readonly string[] HdrGuardedFieldNames =
    [
        "width", "height", "pixelFormat", "colorMatrix", "colorPrimaries", "transfer", "range",
        "maxContentLightLevel", "masteringDisplayMaxLuminance",
        "peakNits", "targetNits", "targetTransfer", "toneMappingEnabled", "overrideContentPeakNits",
    ];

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
    private CapturedImage? _hdrPqBaselineCapture;
    private CapturedImage? _hdrPqPeak1000Capture;

    // 画质验收跨步骤保存的截图与计数：校验在同一拍内同步执行，等不到切换后的新帧，对照所需的上一状态截图必须留到后续步骤。
    private CapturedImage? _m4DitherOffCapture;
    private CapturedImage? _m4DebandOffCapture;
    private CapturedImage? _m4DebandOnCapture;
    private CapturedImage? _m4TemporalStaticCapture;
    private CapturedImage? _m4TemporalParityFirstCapture;
    private CapturedImage? _m4HdrBandedOffCapture;
    private long _m4PresentedAtSwitch;
    private long _m4PresentedAtDebandOnCapture;
    private long _m4PresentedAtTemporalStatic;
    private long _m4PresentedAtTemporalParityFirst;
    private long _m4PresentedAtTemporalParitySecond;
    private double _m4BandedJumpOff = double.NaN;
    private double _m4BandedRmseOff = double.NaN;
    private double _m4BandedJumpOn = double.NaN;
    private double _m4BandedRmseOn = double.NaN;
    // 中区阶梯度量登记时的截图尺寸：等待窗口尺寸落定的步骤之间若发生尺寸变化，后续对照不再可比。
    private int _m4BandedCaptureWidth;
    private int _m4BandedCaptureHeight;
    private bool _m4SteadyStatsReset;

    // ===== M6 共享显存合成呈现验收状态 =====
    private bool _m6SharedSupported;
    private VideoRenderOptions _m6RenderOptionsBeforeSwitch;
    private int _m6HookGenerationBeforeSwitch;
    private long _m6PresentedBeforeSwitch;
    private long _m6FramesAtOverlayOn;
    private long _m6FramesAtClipOn;

    // 圆角裁剪判据失配时记录的中心区域通道诊断，仅在失败路径填充，用于区分采样越界与叠层遮挡。
    private string? _m6ClipDiagnostics;

    // 通道序取证：切换前记录的共享帧数，用于确认取样发生在该场景的帧上。
    private long _m6FramesAtChannelOn;

    // 场景恢复为 SMPTE 时的直出呈现帧计数，用于确认恢复已上屏再进入共享模式。
    private long _m6PresentedAtSceneRestore;
    private long _m6SharedDeliveredAtSteadyStart;
    private PixelSize _m6ExtentBeforeResize;
    private PixelSize _m6ObservedResizedExtent;
    private long _m6DeliveredAtResizedExtent;
    private long _m6PresentedBeforeReturn;
    private CapturedImage? _m6OverlayOffCapture;
    private PixelPoint _m6OverlayOffTopLeft;
    private int _m6OverlayOffWidth;
    private int _m6OverlayOffHeight;

    private int _stepIndex;
    private int _waitTicksRemaining;
    private bool _stepStarted;
    private bool _allPassed = true;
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
    private bool _letterboxWidthConstrained;
    private bool _hdrSteadyStatsReset;
    private long _presentedFramesAtSceneSwitch;
    private double _letterboxTargetWidth;
    private double _letterboxTargetHeight;
    private LetterboxConstraintPlan _letterboxPlan;

    // A/B 回退分支的基线：热换前与切格式前的呈现帧数、重建次数与像素格式，以及切换前是否已确认 hook 生效。
    private long _hookFallbackPresentedBeforeSwap;
    private int _hookFallbackRebuildsBeforeSwap;
    private bool _hookFallbackBaselineActive;
    private string _hookFallbackBaselineFailure = string.Empty;
    private string _hookFallbackSwapFailure = string.Empty;
    private long _hookFallbackPresentedBeforeFormat;
    private int _hookFallbackRebuildsBeforeFormat;
    private uint _hookFallbackValidationErrorsBefore;
    private uint _hookFallbackValidationWarningsBefore;
    private bool _hookFallbackLumaActiveBeforeFormat;
    private PixelFormat _hookFallbackFormatBeforeRebuild;
    private PixelFormat _hookFallbackFormatAfterRebuild;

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
    ///     <para>专项自检暂时借用主窗口引擎时为真。</para>
    ///     <para>True while the hook self-test is borrowing the main window's engine.</para>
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

        CaptureHookState();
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

    // A/B 回退分支的自检步骤：两步都自行装载脚本，显式传入 --hook 时整体跳过——它们会覆盖用户脚本，
    // 使 HookRequirement 的现场与断言对象不再一致。B 步骤收尾清空快照，后续步骤仍以无 hook 状态运行。
    private void AppendHookFallbackSteps()
    {
        if (Program.HookPath is not null || Program.HookArgumentError is not null)
        {
            _steps.Add(CreateSkippedStep(HookHotSwapStepName));
            _steps.Add(CreateSkippedStep(HookSourceRebuildStepName));
            return;
        }

        // 基准场景固定为 Smpte 1280×720 + YUV420P，与 B 步骤的 P010 目标同尺寸：换格式不能混入尺寸变化。
        // 本准备步骤不产生报告行：好脚本是否真的激活由热换步骤的断言统一给出，前提不成立也只在那里失败。
        _steps.Add(new TestStep(
            "HookFallbackBaseline",
            HookFallbackSettleTicks,
            () =>
            {
                _window.ApplyConfiguration(SandboxPattern.Smpte, HookFallbackBaseFormat, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
                _hookFallbackBaselineFailure = ApplyHookScript(HookFallbackGoodName, HookFallbackGoodScript);
            },
            () => { }));

        _steps.Add(new TestStep(
            HookHotSwapStepName,
            HookFallbackObservationTicks,
            CaptureBaselineAndSwapToBrokenHook,
            VerifyHotSwapKeepsOldGraph));

        _steps.Add(new TestStep(
            HookSourceRebuildStepName,
            HookFallbackObservationTicks,
            SwitchHookSourceToP010,
            VerifySourceRebuildFallsBackToBasePipeline));
    }

    // 显式 --hook 时以跳过行占位：结果项名与正常执行时一致，报告里能直接看出这一步为何没有取证。
    private TestStep CreateSkippedStep(string name) =>
        new(name, 0, () => RecordSkip(name, ExternalHookSkipReason), () => { });

    // 步骤 A 的 Setup：先在好脚本已激活的状态下记录基线，再热换为编译必败脚本。
    // 只调 SetHookShaders，不改格式与尺寸，输入资源因此保持不变，落到 Spec §4.3 情况 A。
    private void CaptureBaselineAndSwapToBrokenHook()
    {
        VulkanRenderEngine engine = _window.Engine;

        _hookFallbackBaselineActive      = engine.IsLumaHookActive;
        _hookFallbackPresentedBeforeSwap = engine.PresentedFrameCount;
        _hookFallbackRebuildsBeforeSwap  = engine.HookGraphRebuildCount;
        _hookFallbackSwapFailure         = ApplyHookScript(HookFallbackBrokenName, HookFallbackBrokenScript);
    }

    // 解析失败只返回文本而不抛出：一份脚本语法错误不该让整轮自检中断，失败应由断言带着原因记录。
    private string ApplyHookScript(string name, string source)
    {
        try
        {
            MpvHookShader shader = MpvHookParser.Parse(name, source);
            _window.Engine.SetHookShaders([shader]);
            return string.Empty;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or ArgumentException)
        {
            return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    // 情况 A：热换脚本编译失败时，输入资源未重建、旧图视图仍存活，因此必须继续用旧图呈现，且只尝试一次重建。
    private void VerifyHotSwapKeepsOldGraph()
    {
        VulkanRenderEngine engine = _window.Engine;
        int  errorCount     = CountHookDiagnostics(engine, HookDiagnosticSeverity.Error);
        bool lumaActive     = engine.IsLumaHookActive;
        long presentedDelta = engine.PresentedFrameCount - _hookFallbackPresentedBeforeSwap;
        int  rebuildDelta   = engine.HookGraphRebuildCount - _hookFallbackRebuildsBeforeSwap;

        List<string> failures = [];
        if (_hookFallbackBaselineFailure.Length > 0)
            failures.Add($"baseline script parse failed ({_hookFallbackBaselineFailure})");
        if (!_hookFallbackBaselineActive)
            failures.Add("the baseline LUMA hook never activated before the hot swap");
        if (_hookFallbackSwapFailure.Length > 0)
            failures.Add($"hot-swap script parse failed ({_hookFallbackSwapFailure})");
        if (errorCount == 0)
            failures.Add("no compile error was recorded, so the hot swap never attempted a rebuild");
        if (!lumaActive)
            failures.Add("the old graph was dropped instead of being kept for presentation");
        if (presentedDelta <= 0)
            failures.Add("no frame was presented after the hot swap");
        if (rebuildDelta != 1)
        {
            failures.Add(rebuildDelta == 0
                             ? "no graph rebuild happened after the hot swap (increase the observation window)"
                             : $"the graph was rebuilt {rebuildDelta} times instead of once (per-frame retry)");
        }

        string detail = string.Create(
            CultureInfo.InvariantCulture,
            $"errors={errorCount}, lumaActive={lumaActive}, presentedDelta={presentedDelta}, rebuildDelta={rebuildDelta}, baselineLumaActive={_hookFallbackBaselineActive}");

        RecordResult(HookHotSwapStepName, failures.Count == 0, failures.Count == 0 ? detail : detail + "; " + string.Join("; ", failures));
    }

    // 情况 B：同分辨率换格式会重建源资源，旧图视图随之悬垂；新图仍编译失败时必须回退基础管线而不是沿用旧图。
    private void SwitchHookSourceToP010()
    {
        VulkanRenderEngine engine      = _window.Engine;
        VulkanDiagnostics  diagnostics = engine.Diagnostics;

        _hookFallbackPresentedBeforeFormat      = engine.PresentedFrameCount;
        _hookFallbackRebuildsBeforeFormat       = engine.HookGraphRebuildCount;
        _hookFallbackValidationErrorsBefore     = diagnostics.ValidationErrorCount;
        _hookFallbackValidationWarningsBefore   = diagnostics.ValidationWarningCount;
        _hookFallbackLumaActiveBeforeFormat     = engine.IsLumaHookActive;
        _hookFallbackFormatBeforeRebuild        = _window.LastSubmittedDescriptor.PixelFormat;

        // 只改像素格式，图、矩阵、范围与窗口尺寸都不动：源资源重建必须来自格式变化，而不是尺寸变化。
        _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.P010, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
        _hookFallbackFormatAfterRebuild = _window.LastSubmittedDescriptor.PixelFormat;
    }

    private void VerifySourceRebuildFallsBackToBasePipeline()
    {
        VulkanRenderEngine engine      = _window.Engine;
        VulkanDiagnostics  diagnostics = engine.Diagnostics;
        bool lumaActive         = engine.IsLumaHookActive;
        bool mainActive         = engine.IsMainHookActive;
        long presentedDelta     = engine.PresentedFrameCount - _hookFallbackPresentedBeforeFormat;
        int  rebuildDelta       = engine.HookGraphRebuildCount - _hookFallbackRebuildsBeforeFormat;
        long validationErrors   = (long)diagnostics.ValidationErrorCount - _hookFallbackValidationErrorsBefore;
        long validationWarnings = (long)diagnostics.ValidationWarningCount - _hookFallbackValidationWarningsBefore;

        List<string> failures = [];
        if (_hookFallbackFormatBeforeRebuild == _hookFallbackFormatAfterRebuild)
            failures.Add($"the pixel format stayed {_hookFallbackFormatAfterRebuild}, so the source resources were never rebuilt");

        // 只有当旧图在重建前确实活着，"旧图必须被丢弃"才有可观察的对象；否则本步只证明了没图时不呈现，
        // 与情况 B 无关。步骤 A 若失败，这里如实记录为取证前提不成立，而不是静默通过。
        if (!_hookFallbackLumaActiveBeforeFormat)
            failures.Add("no live graph existed before the source rebuild, so dropping it could not be observed (step A did not keep the old graph)");

        if (lumaActive || mainActive)
            failures.Add("the graph kept sampling views of the rebuilt source resources instead of falling back to the base pipeline");
        if (presentedDelta <= 0)
            failures.Add("no frame was presented after the source rebuild");
        if (rebuildDelta != 1)
        {
            failures.Add(rebuildDelta == 0
                             ? "the source rebuild never reached the hook graph (no rebuild attempt)"
                             : $"the graph was rebuilt {rebuildDelta} times after the source rebuild instead of once (per-frame retry)");
        }
        if (validationErrors != 0 || validationWarnings != 0)
            failures.Add($"validation layer reported new errors={validationErrors}, warnings={validationWarnings}");

        string detail = string.Create(
            CultureInfo.InvariantCulture,
            $"lumaActive={lumaActive}, mainActive={mainActive}, presentedDelta={presentedDelta}, rebuildDelta={rebuildDelta}, " +
            $"validationErrors={diagnostics.ValidationErrorCount}, validationWarnings={diagnostics.ValidationWarningCount}, " +
            $"formatBefore={_hookFallbackFormatBeforeRebuild}, formatAfter={_hookFallbackFormatAfterRebuild}, " +
            $"lumaActiveBeforeFormat={_hookFallbackLumaActiveBeforeFormat}");

        RecordResult(HookSourceRebuildStepName, failures.Count == 0, failures.Count == 0 ? detail : detail + "; " + string.Join("; ", failures));

        // 收尾清空快照：后续表面生命周期与稳态步骤必须回到无 hook 状态，不能残留本次注入的脚本。
        engine.SetHookShaders(Array.Empty<MpvHookShader>());
    }

    private static int CountHookDiagnostics(VulkanRenderEngine engine, HookDiagnosticSeverity severity)
    {
        int count = 0;
        foreach (HookDiagnostic diagnostic in engine.HookDiagnostics)
        {
            if (diagnostic.Severity == severity) count++;
        }

        return count;
    }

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

        _steps.Add(new TestStep(
            hdrSteadyScene.StepName,
            0,
            () =>
            {
                ApplyHdrScene(hdrSteadyScene);
                // 表面重建后统计清零并进入预热，此时稳态帧数应为 0；否则说明未触发重建，后续零分配结论不成立。
                _hdrSteadyStatsReset = _window.SteadyStateFrames == 0;
            },
            () => VerifyHdrSteadyStateAndValidation(hdrSteadyScene),
            () => _window.SteadyStateFrames >= SteadyStateTargetFrames));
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
        if (_finished || _closeObserved || IsHookHostActive) return;

        try
        {
            // 给定 selector 时每拍确认目标屏仍在：目标屏消失时 GetSelfTestScreen 抛错终止，避免系统把窗口迁回主屏后继续取证。
            if (_screenSelector is not null)
                GetSelfTestScreen();

            if (_stepIndex >= _steps.Count)
            {
                _ = CompleteWithHookChecksAsync();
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

    private async Task CompleteWithHookChecksAsync()
    {
        _timer.Stop();
        IsHookHostActive = true;
        try
        {
            CaptureHookState();
            if (!M6DirectFramesReady() || _window.Engine.IsSharedTargetAttached)
                throw new InvalidOperationException("The main window did not return to direct presentation before the engine handoff.");

            // 专项窗口复用同一引擎；只在直出呈现恢复后交接。
            PixelRect? area = GetWorkingArea();
            _window.ReleaseSurfaceForHookSelfTest();
            _window.Hide();
            await HookSelfTestRunner.RunAsync(_window.Engine, area,
                                              (name, passed, detail) => RecordResult(name, passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, detail, false),
                                              (name, reason) => RecordResult(name, SelfTestOutcome.Skip, reason, false));

            if (_m6SharedSupported)
            {
                _verifySharedClose = true;
                _sharedFramesBeforeCloseSetup = _window.SharedFramesDelivered;
                _steps.Add(new TestStep(M6SharedWindowCloseCheck, 0, _window.ShowSharedCompositionForCloseSelfTest,
                                        RequestClose, SharedCloseFramesReady));
                _timer.Start();
                return;
            }

            RecordSkip(M6SharedWindowCloseCheck, M6UnsupportedSkipReason);
        }
        catch (Exception exception)
        {
            RecordResult("M5_HookSelfTestHost", false, $"{exception.GetType().Name}: {exception.Message}");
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

    // 纯逻辑守卫自检：以写死的正负例确认场景守卫、呈现证据、Letterbox 约束判定与截图区域校验会接受正确输入并拒绝错误输入。
    // 全部是对纯函数的调用，不依赖窗口与渲染状态；任一负例被放行或正例被拒绝都判失败。
    private void VerifyPureLogicGuards()
    {
        HdrScene pqScene   = new("SelfCheck_Pq", [], SandboxPattern.PqStepChart, CreatePqFrameExpectation(PixelFormat.Yuv420P10Le), HdrBaselineOptions);
        HdrScene p010Scene = pqScene with { Frame = CreatePqFrameExpectation(PixelFormat.P010) };
        HdrScene hlgScene  = new("SelfCheck_Hlg", [], SandboxPattern.HlgTestChart, CreateHlgFrameExpectation(PixelFormat.Yuv420P10Le), new SandboxHdrOptions(1000f, 203f, TransferFunction.Srgb, ToneMappingEnabled: true, OverridePeakNits: false));

        VideoFrameDescriptor pqFrame   = pqScene.Frame.ToDescriptor();
        VideoFrameDescriptor p010Frame = p010Scene.Frame.ToDescriptor();
        VideoRenderOptions   pqOptions = BuildHdrRenderOptions(pqScene.Options);

        // 正例：活状态与场景常量完全一致。
        HdrSceneGuardResult exactMatch = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 519, true, pqScene);
        RecordResult("SelfCheck_HdrStateGuard_ExactMatchAccepted", exactMatch.MaySample, $"maySample={exactMatch.MaySample}, mismatchedFields={exactMatch.MismatchCount}");

        // 负例：HLG 图案的活描述符被误标为 sRGB 传输函数。
        VideoFrameDescriptor hlgLabeledSrgbFrame = hlgScene.Frame.ToDescriptor() with { TransferFunction = TransferFunction.Srgb };
        HdrSceneGuardResult  hlgLabeledSrgb      = EvaluateHdrSceneGuard(hlgLabeledSrgbFrame, BuildHdrRenderOptions(hlgScene.Options), "R16_UNORM", 500, 519, true, hlgScene);
        bool                 hlgRejected         = !hlgLabeledSrgb.MaySample && hlgLabeledSrgb.Differences.Contains("transfer: expected=Hlg actual=Srgb", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrStateGuard_HlgLabeledSrgbRejected", hlgRejected, $"maySample={hlgLabeledSrgb.MaySample}, differences=[{hlgLabeledSrgb.Differences}]");

        // 负例：切到 P010 场景后，活描述符仍是上一场景的 YUV420P10LE 帧。
        HdrSceneGuardResult staleFrame    = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 519, true, p010Scene);
        bool                staleRejected = !staleFrame.MaySample && staleFrame.Differences.Contains("pixelFormat: expected=P010 actual=Yuv420P10Le", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrSceneGuard_StaleYuv420P10LeNotSampled", staleRejected, $"maySample={staleFrame.MaySample}, differences=[{staleFrame.Differences}]");

        // 负例：活描述符已是 P010，但切换后引擎只呈交了 2 帧，在途帧槽尚未各完成一次呈现。
        HdrSceneGuardResult notPresented         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 502, true, p010Scene);
        bool                notPresentedRejected = !notPresented.MaySample && notPresented.MismatchCount == 0 && notPresented.EngineHoldsSceneFrame && !notPresented.PresentedSinceSwitch;
        RecordResult("SelfCheck_HdrSceneGuard_P010WithoutPresentedFramesNotSampled", notPresentedRejected, $"maySample={notPresented.MaySample}, presentedDelta={notPresented.PresentedDelta} (need >= {MinPresentedFramesAfterSwitch}), presentedSinceSwitch={notPresented.PresentedSinceSwitch}, skipReason={notPresented.SkipReason}");

        // 负例：活描述符已是 P010 且呈交帧数充足，但引擎上传路径表明它仍持有 8-bit 帧。
        HdrSceneGuardResult engine8Bit         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R8_UNORM", 500, 503, true, p010Scene);
        bool                engine8BitRejected = !engine8Bit.MaySample && engine8Bit.MismatchCount == 0 && engine8Bit.PresentedSinceSwitch && !engine8Bit.EngineHoldsSceneFrame;
        RecordResult("SelfCheck_HdrSceneGuard_EngineHoldsOtherBitDepthNotSampled", engine8BitRejected, $"maySample={engine8Bit.MaySample}, engineHoldsSceneFrame={engine8Bit.EngineHoldsSceneFrame}, skipReason={engine8Bit.SkipReason}");

        // 负例：切换后已呈现帧计数倒退，呈现证据不成立，且跳过原因指明计数倒退而非帧数不足。
        HdrSceneGuardResult backwards         = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 499, true, p010Scene);
        bool                backwardsRejected = !backwards.MaySample && backwards.MismatchCount == 0 && backwards.PresentedDelta == -1 &&
                                                backwards.SkipReason.Contains("went backwards", StringComparison.Ordinal);
        RecordResult("SelfCheck_HdrSceneGuard_BackwardsCounterNotSampled", backwardsRejected, $"maySample={backwards.MaySample}, presentedDelta={backwards.PresentedDelta}, skipReason={backwards.SkipReason}");

        // 正例：稳态场景不要求呈现证据，计数与切换时刻相同也允许采样，但状态仍须逐字段一致。
        HdrSceneGuardResult noPresentation = EvaluateHdrSceneGuard(pqFrame, pqOptions, "R16_UNORM", 500, 500, false, pqScene);
        RecordResult("SelfCheck_HdrSceneGuard_PresentationNotRequiredMaySample", noPresentation.MaySample, $"maySample={noPresentation.MaySample}, presentedDelta={noPresentation.PresentedDelta}, mismatchedFields={noPresentation.MismatchCount}");

        // 正例：P010 帧、切换后已呈交 3 帧、引擎走 10-bit 原生上传路径。
        HdrSceneGuardResult p010Presented = EvaluateHdrSceneGuard(p010Frame, pqOptions, "R16_UNORM", 500, 503, true, p010Scene);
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
            HdrSceneGuardResult drift    = EvaluateHdrSceneGuard(drifted[i].Frame, drifted[i].Options, "R16_UNORM", 500, 519, true, scene);
            bool                detected = drift.MismatchCount == 1 && drift.Differences.StartsWith(HdrGuardedFieldNames[i] + ":", StringComparison.Ordinal);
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

        // Validation 层消息含换行与来源列表，直接内联会把报告行折断；压成单行并压缩连续空白后仍保留全文。
        string lastError = string.IsNullOrEmpty(diagnostics.LastError)
            ? "none"
            : string.Join(" ", diagnostics.LastError!
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        RecordResult(
            validationName,
            validationPassed,
            $"enabled={diagnostics.ValidationEnabled}, errors={diagnostics.ValidationErrorCount}, warnings={diagnostics.ValidationWarningCount}, lastError=\"{lastError}\"{context}");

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
    // 只取参与渲染语义的 HDR 元数据（MaxCLL 与母版峰值决定有效源峰值），字段名与 HdrGuardedFieldNames 一一对应。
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

        _hdrPqBaselineCapture = capture;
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

        _hdrPqPeak1000Capture = capture;
        int[] reference       = ComputePqReferenceCodes(scene.Frame, scene.Options);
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
        if (_hdrPqPeak1000Capture is { } forced &&
            forced.Width == capture.Width &&
            forced.Height == capture.Height)
        {
            forcedDelta = Math.Abs(ToMeanCodes(MeasureHdrStepGrays(forced, SyntheticTestBench.PqStepCount))[PqStep203Nits] - means[PqStep203Nits]);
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
    private void VerifyHdrSteadyStateAndValidation(HdrScene scene)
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
            _hdrSteadyStatsReset);
        VerifySteadyStateAndValidation("HdrValidationLayer", "HdrSteadyStateZeroAlloc", context, _hdrSteadyStatsReset);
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
        if (_hdrPqBaselineCapture is not { } baseline ||
            baseline.Width != current.Width ||
            baseline.Height != current.Height)
            return false;

        baselineMeans = ToMeanCodes(MeasureHdrStepGrays(baseline, SyntheticTestBench.PqStepCount));
        return true;
    }

    // ===== 画质核心（Deband 与蓝噪声抖动）验收 =====

    private const int DarkChartWidth  = 1280;
    private const int DarkChartHeight = 720;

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

    // 蓝噪声平铺周期（屏幕像素）。行块高度取它的整数倍：任意连续 64 行对每个平铺行恰好各采样一次，
    // 列均值残差只取决于列相位，与行块起点无关。
    private const int DitherTilePeriod = BlueNoiseLut.Size;

    // 顶区局部块宽度（屏幕列）：8 列 × 一个平铺周期的行数。
    private const int DitherPatchWidth = 8;

    // 分区上下边界的避让量（物理像素）：Catmull-Rom 竖向抽头最远伸入相邻分区 2 源像素，缩放比接近 1 时留 4 行即可隔离。
    private const int DarkRegionMarginPx = 4;

    // 细线文字 ROI 相对名义矩形的外扩量（物理像素）。
    private const int DarkTextRoiPadPx = 3;

    // Deband 验收取值：2 轮、阈值 0.016、半径 16 px（最大采样半径 32 px）；低阈值对照取 0.004，低于 2 LSB 阶跃 2/255。
    private const int   M4DebandIterations   = 2;
    private const float M4DebandThreshold    = 0.016f;
    private const float M4DebandRange        = 16f;
    private const float M4DebandLowThreshold = 0.004f;

    // 中区轮廓 ROI 的源列范围 [64, 1216)：距左右边至少 2 倍最大采样半径，避开 CLAMP_TO_EDGE 的边缘偏移。
    private const int M4BandedSourceInset = 64;

    // 抖动对照阈值（LSB）。关闭抖动时，同一列绝大多数像素落为单一码值（列内标准差 0），但在恰好踩中 k + 0.5 半整数舍入边界的列上，
    // Catmull-Rom 垂直权重求和的 ±1 ULP 浮点差异或不同实现的 UNORM 舍入规则会让该列分落相邻两码（二值列标准差至多 0.5）；
    // 未抖动时的列均值 RMSE 落在量化误差量级（理论上界 1/√12 ≈ 0.289）。因此判据只要求关闭时每列起伏属于单/双码量化（≤ 0.5），
    // 且列均值 RMSE 落在该量级区间；真正要证明的是开启抖动后残差显著下降。
    private const double M4DitherOffMaxColumnStd  = 0.5001;
    private const double M4DitherOffColumnRmseMin = 0.15;
    private const double M4DitherOffColumnRmseMax = 0.45;

    // 开启抖动：有垂直起伏的列占比下限 50%，列均值 RMSE 与块均值 RMSE 相对关闭时的比值上限。
    private const double M4DitheredColumnStd      = 0.05;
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

    // 细线文字保持：ROI 内笔画像素数下限、拉普拉斯锐度保留率下限、笔画峰值衰减上限（LSB）。
    // 缩放比接近 1 而不等于 1 时，1 px 竖笔画只有落回整数相位的那几列才保住 ±2 LSB 内的峰值，像素数随亚像素相位与
    // 缩放比在十几到几百之间起伏，下限只取 10；ROI 是否确实含文字另由“通道最大值达到笔画码值”保证，它不随相位变化。
    private const int    M4TextMinStrokePixels    = 10;
    private const int    M4TextStrokeToleranceLsb = 2;
    private const double M4TextSharpnessRetention = 0.95;
    private const int    M4TextPeakDecayMax       = 2;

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
                                                        PqStepChartFrame.ToDescriptor() with { HdrMetadata = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P10Le).HdrMetadata },
                                                        HdrBaselineOptions,
                                                        UsesDescriptorTemplate: false);

    // 画质状态。Deband 关闭且抖动开启的状态兼作抖动对照的开启侧与 Deband 对照的关闭侧。
    private static readonly SandboxQualityOptions M4DitherOffQuality    = new(false, M4DebandIterations, M4DebandThreshold, M4DebandRange, false);
    private static readonly SandboxQualityOptions M4DebandOffQuality    = new(false, M4DebandIterations, M4DebandThreshold, M4DebandRange, true);
    private static readonly SandboxQualityOptions M4DebandOnQuality     = new(true, M4DebandIterations, M4DebandThreshold, M4DebandRange, true);
    private static readonly SandboxQualityOptions M4LowThresholdQuality = new(true, M4DebandIterations, M4DebandLowThreshold, M4DebandRange, true);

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
                                    _m4PresentedAtSwitch = _window.Engine.PresentedFrameCount;
                                },
                                () => { },
                                () => M4WindowSizeSettled() && M4ScenePresented()));

        // 抖动对照：SDR 暗场图，Deband 关闭，色调映射不介入。
        _steps.Add(new TestStep("M4DitherOff", M4CaptureWaitTicks, () => ApplyM4Scene(M4SdrDarkScene, M4DitherOffQuality), VerifyM4DitherOff, M4ScenePresented));

        // 抖动开启后的状态同时是 Deband 对照的关闭侧（Deband 关、抖动开）：同一张截图两用。
        _steps.Add(new TestStep("M4DitherOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOffQuality), VerifyM4DitherOn, M4ScenePresented));

        // Deband 开启后的截图供阶梯对照与细线文字保持使用，也是阈值响应的默认阈值侧。
        _steps.Add(new TestStep("M4DebandOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOnQuality), VerifyM4DebandOn, M4ScenePresented));

        // 静止帧时间稳定性：
        // 1) 先在无重提交状态下连续推进 ≥ 20 帧截静帧（验证跳过上传路径零蠕变）；
        // 2) 暂停自动渲染，分别单步呈交“亮角标帧 N”与严格连续的“暗角标帧 N+1”，用截图内可见角标证实 BitBlt 实际抓到了奇偶两帧，再比对非角标区 maxDiff == 0。
        _steps.Add(new TestStep("M4TemporalCrawlStatic", 0, () => { }, CaptureM4TemporalStaticAndStepBrightMarker,
                                () => HasPresentedSinceSwitch(_m4PresentedAtDebandOnCapture, _window.Engine.PresentedFrameCount, M4TemporalCrawlMinFrames)));
        _steps.Add(new TestStep("M4TemporalCrawlParityFirst", M4TemporalStepSettleTicks, () => { }, CaptureM4TemporalBrightAndStepDarkMarker));
        _steps.Add(new TestStep("M4TemporalCrawl", M4TemporalStepSettleTicks, () => { }, VerifyM4TemporalCrawl));

        // 阈值响应的低阈值侧。
        _steps.Add(new TestStep("M4LowThreshold", M4CaptureWaitTicks, () => SwitchM4Quality(M4LowThresholdQuality), VerifyM4LowThreshold, M4ScenePresented));
        _steps.Add(new TestStep("M4QualityResetAfterSdr", 0, ResetM4Quality, () => { }));

        // HDR 全管线中的 Deband：PQ 暗场图，色调映射介入。
        _steps.Add(new TestStep("M4PqDarkDebandOff", M4CaptureWaitTicks, () => ApplyM4Scene(M4PqDarkScene, M4DebandOffQuality), VerifyM4PqDarkDebandOff, M4ScenePresented));
        _steps.Add(new TestStep("M4PqDarkDebandOn", M4CaptureWaitTicks, () => SwitchM4Quality(M4DebandOnQuality), VerifyM4PqDarkDebandOn, M4ScenePresented));
        _steps.Add(new TestStep("M4QualityResetAfterPqDark", 0, ResetM4Quality, () => { }));

        // 全管线精度：PQ 阶梯图，Deband、色调映射与抖动全开。
        _steps.Add(new TestStep("M4PqStepFullPipeline", M4CaptureWaitTicks, () => ApplyM4Scene(M4PqStepScene, M4DebandOnQuality), VerifyM4PqStepFullPipeline, M4ScenePresented));

        // 稳态零分配与验证层：分配统计只在表面重建时清零，先微调窗口尺寸，再在该配置下等稳态帧。
        _steps.Add(new TestStep("M4SteadyResize", 12, ResizeForAllocationReset, () => { }));
        _steps.Add(new TestStep("M4FullPipelineSteadyStateAndValidation", 0,
                                () =>
                                {
                                    ApplyM4Scene(M4PqStepScene, M4DebandOnQuality);
                                    // 表面重建后统计清零并进入预热，此时稳态帧数应为 0；否则说明未触发重建，后续零分配结论不成立。
                                    _m4SteadyStatsReset = _window.SteadyStateFrames == 0;
                                },
                                VerifyM4FullPipelineSteadyStateAndValidation,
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
        _m4PresentedAtSwitch = _window.Engine.PresentedFrameCount;
    }

    // 只切换画质选项（不重新提交帧），并记下切换时刻的已呈现帧计数。
    private void SwitchM4Quality(SandboxQualityOptions quality)
    {
        _window.ApplyQualityOptions(quality);
        _m4PresentedAtSwitch = _window.Engine.PresentedFrameCount;
    }

    // Deband 开启的场景结束后复位画质状态：既有回归项假定 Deband 关闭、抖动开启。
    private void ResetM4Quality() => _window.ApplyQualityOptions(SandboxQualityOptions.Default);

    // ===== M6 共享显存合成呈现验收 =====

    // 共享模式没有 Swapchain，呈现帧计数不增长，因此门控一律改用合成器已交付的共享帧数。
    private const int M6MinSharedFrames = 3;
    private const int M6MinSteadyFrames = 80;
    private const string M6UnsupportedSkipReason = "device does not support D3D11 NT handle + KeyedMutex, so shared composition is skipped";
    private const string M6SharedResizeCheck = "M6_SharedResize";
    private const string M6SharedWindowCloseCheck = "M6_SharedWindowClose";

    // 叠层取证：控制栏与视频同列上部的通道差下限（8-bit 码值），足以区分半透明混合与纯视频内容。
    private const int M6OverlayMinChannelDelta = 6;

    // 圆角取证：四角取样点距角点的逻辑像素间距（换算为物理像素后使用）。
    // 半径 R 的圆角在角点对角线方向上的边界位于距角点 R·(1 − 1/√2) ≈ 0.293R 处：24 逻辑单位圆角对应约 7 逻辑像素，
    // 取 4 逻辑像素保证 5×5 取样窗口整体落在被裁掉的区域，因此四角读数必然不同于容器填充色。
    private const int M6CornerInsetPixels = 4;

    // 中心纯色区域允许的通道互差上限（8-bit 码值），用于区分纯色填充与四角透出的视频内容。
    private const double M6ClipFillSpreadTolerance = 6.0;

    // 控制栏的源色与不透明度，必须与 CompositionOverlay.axaml 中 Background="#B3121A22" 保持一致。
    // 该字符串按 #AARRGGBB 解析：A=0xB3、R=0x12、G=0x1A、B=0x22。
    // 混合判据按这组值计算期望像素，因此把控制栏改成完全不透明会让实测明显偏离期望。
    private const byte   M6OverlayBarSourceR     = 0x12;
    private const byte   M6OverlayBarSourceG     = 0x1A;
    private const byte   M6OverlayBarSourceB     = 0x22;
    private const double M6OverlayBarSourceAlpha = 0xB3 / 255.0;

    // 单点允许的最大混合偏差（8-bit 码值）：容纳 8-bit 量化、sRGB 混合与合成器舍入。
    private const int M6AlphaBlendTolerance = 10;

    // 允许超差采样点占全部已覆盖采样点的比例上限。
    private const double M6AlphaBlendViolationRatio = 0.02;

    // 诊断时留档的采样点数量上限。
    private const int DiagnosticSampleCount = 12;

    // 纯背景取样带的高度（物理像素）：控制栏 52 逻辑单位高，两条带分别贴上下边缘。
    private const int BandHeight = 4;

    // 叠层取证前等待的拍数：等合成器把带叠层的视觉树提交上屏。
    private const int M6OverlayCaptureSettleTicks = 8;

    // 通道序取证：SMPTE 红条索引 5、蓝条索引 6；容差与既有彩条判据一致。
    private const int SmpteRedBarIndex  = 5;
    private const int SmpteBlueBarIndex = 6;
    private const int SmpteBarTolerance = 12;

    // 主导通道判据的余量：红条 R 通道须比另外两个通道至少高这么多码值，蓝条同理。
    private const double SmpteDominanceMargin = 20.0;

    private const int M6ChannelCaptureSettleTicks = 10;

    private void AppendM6Steps()
    {
        // M6 的第一批取证都在共享模式下进行，而共享目标在切换图案时会 resize。为了让通道序取证有稳定的彩条来源，
        // 先在直出模式下把场景恢复为 SMPTE，再进入共享模式，后续各行就不再切换图案。
        _steps.Add(new TestStep("M6SceneRestore", M4CaptureWaitTicks, RestoreM6Scene, () => { }, M6ScenePresented));

        _steps.Add(new TestStep("M6_SharedTextureSupportProbe", 0, () => { }, VerifyM6SharedTextureSupport));
        _steps.Add(new TestStep("M6_SharedCompositionAttach", 6, SetupM6SharedCompositionAttach, VerifyM6SharedCompositionAttach,
                                M6SharedFramesReady));
        _steps.Add(new TestStep("M6_SharedZeroAllocSteady", 0, SetupM6SharedZeroAlloc, VerifyM6SharedZeroAlloc,
                                () => !_m6SharedSupported || _window.SteadyStateFrames >= M6MinSteadyFrames));

        // 不产生报告行的取基准步骤：叠层显示后先等一拍让布局落定，再记下控制栏屏幕矩形（隐藏后 Bounds 归零），
        // 随后隐藏叠层并等若干拍，使基准图确实是不含叠层的视频内容。
        _steps.Add(new TestStep("M6OverlayRect", 2, SetupM6OverlayRect, TakeM6OverlayRect, M6SharedFramesReady));
        _steps.Add(new TestStep("M6OverlayBaseline", M6OverlayCaptureSettleTicks, () => _window.SetOverlayVisible(false), CaptureM6OverlayBaseline,
                                M6SharedFramesReady));

        _steps.Add(new TestStep("M6_SharedOverlayAlphaBlend", M6OverlayCaptureSettleTicks, SetupM6OverlayAlphaBlend, VerifyM6OverlayAlphaBlend,
                                M6OverlayFramesAfterChange));
        _steps.Add(new TestStep("M6_SharedRoundedClipCorners", M6OverlayCaptureSettleTicks, SetupM6RoundedClip, VerifyM6RoundedClipCorners,
                                M6ClipFramesAfterChange));
        _steps.Add(new TestStep("M6_SharedTextureChannelOrder", M6ChannelCaptureSettleTicks, SetupM6ChannelOrder, VerifyM6ChannelOrder,
                                M6ChannelFramesAfterChange));
        _steps.Add(new TestStep(M6SharedResizeCheck, 0, SetupM6SharedResize, VerifyM6SharedResize, M6SharedResizeReady));
        _steps.Add(new TestStep("M6_SharedValidationLayer", 0, () => { }, VerifyM6SharedValidationLayer, M6ChannelFramesAfterChange));
        _steps.Add(new TestStep("M6_ReturnToDirectSwapchain", 6, SetupM6ReturnToDirect, VerifyM6ReturnToDirect, M6DirectFramesReady));
    }

    // 把场景恢复为 SMPTE 彩条：通道序取证依赖红条与蓝条的已知真值。
    private void RestoreM6Scene()
    {
        _window.SetOverlayVisible(false);
        _window.SetClipScenario(false);
        _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.Yuv420P10Le, ColorMatrix.Bt709, ColorRange.Limited,
                                   ScalingFilter.CatmullRom, false, SandboxHdrOptions.Default, null, SandboxQualityOptions.Default, null);
        _m6PresentedAtSceneRestore = _window.Engine.PresentedFrameCount;
    }

    private bool M6ScenePresented() =>
        _window.Engine.PresentedFrameCount - _m6PresentedAtSceneRestore >= MinPresentedFramesAfterSwitch;

    private void SetupM6SharedCompositionAttach()
    {
        _m6PresentedBeforeSwitch      = _window.Engine.PresentedFrameCount;
        _m6RenderOptionsBeforeSwitch  = _window.Engine.RenderOptions;
        _m6HookGenerationBeforeSwitch = _window.Engine.HookShaderGeneration;
        _window.ApplyPresentationMode(VideoPresentationMode.SharedComposition);
    }

    private void VerifyM6SharedTextureSupport()
    {
        const string resultName = "M6_SharedTextureSupportProbe";
        try
        {
            _m6SharedSupported = _window.Engine.IsSharedTextureSupported(SharedTextureHandleKind.D3D11NtHandle,
                                                                         SharedTextureSyncKind.Win32KeyedMutex);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"{exception.GetType().Name}: {exception.Message}");
            RequestClose();
            return;
        }

        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        RecordResult(resultName, true,
                     string.Format(CultureInfo.InvariantCulture,
                                   "handle={0}, sync={1}, engineInitialized={2}",
                                   SharedTextureHandleKind.D3D11NtHandle,
                                   SharedTextureSyncKind.Win32KeyedMutex,
                                   _window.Engine.IsInitialized));
    }

    private void VerifyM6SharedCompositionAttach()
    {
        const string resultName = "M6_SharedCompositionAttach";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanRenderEngine engine = _window.Engine;
        long delivered = _window.SharedFramesDelivered;
        bool attached = engine.IsSharedTargetAttached;
        bool active   = _window.IsSharedCompositionActive;
        int slotCount = active ? engine.GetSharedTextureSlots().Count : 0;
        string? error = _window.CompositionError;
        bool slotRangeOk = slotCount is >= 2 and <= 4;

        bool passed = active && error is null && delivered >= M6MinSharedFrames && attached && slotRangeOk;
        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "attached={0}, active={1}, delivered={2} (need >= {3}), slots={4} (need in [2, 4]), submitted={5}, presentedBefore={6} presentedAfter={7} (shared mode never presents via swapchain), error={8}",
                                   attached, active, delivered, M6MinSharedFrames, slotCount, engine.SharedFrameCount,
                                   _m6PresentedBeforeSwitch, engine.PresentedFrameCount, error ?? "none"));
    }

    // 预热已完成，切换模式后统计已按 SwitchPresentationMode 清零；这里只恢复自动渲染并让引擎进入共享热路径。
    private void SetupM6SharedZeroAlloc()
    {
        if (!_m6SharedSupported) return;

        _m6SharedDeliveredAtSteadyStart = _window.SharedFramesDelivered;
        _window.SetRenderPaused(false);
    }

    private void VerifyM6SharedZeroAlloc()
    {
        const string resultName = "M6_SharedZeroAllocSteady";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        long maxAlloc     = _window.MaxAllocatedBytesSteadyState;
        int  steadyFrames = _window.SteadyStateFrames;
        long lastAlloc    = _window.AllocatedBytesLastFrame;
        long updateAlloc  = _window.SharedUpdateAllocations;
        long delivered    = _window.SharedFramesDelivered - _m6SharedDeliveredAtSteadyStart;

        bool passed = steadyFrames >= M6MinSteadyFrames && maxAlloc == 0;
        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "maxAlloc={0} B (need 0), steadyFrames={1} (need >= {2}), lastAlloc={3} B, deliveredSinceStart={4}, sharedUpdateAlloc={5} B (diagnostics only, not gated)",
                                   maxAlloc, steadyFrames, M6MinSteadyFrames, lastAlloc, delivered, updateAlloc));
    }

    // 叠层混合取证第一步：叠层可见时记下控制栏屏幕矩形并打开 50% 进度，随后由下一步隐藏叠层并截取基准图。
    private void SetupM6OverlayRect()
    {
        _m6OverlayOffCapture = null;
        if (!_m6SharedSupported) return;

        _window.SetClipScenario(false);
        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
    }

    private void TakeM6OverlayRect()
    {
        if (!_m6SharedSupported) return;

        if (!_window.TryGetOverlayControlBarScreenRect(out _m6OverlayOffTopLeft, out _m6OverlayOffWidth, out _m6OverlayOffHeight))
        {
            _m6OverlayOffWidth  = 0;
            _m6OverlayOffHeight = 0;
        }
    }

    private void CaptureM6OverlayBaseline()
    {
        if (!_m6SharedSupported || _m6OverlayOffWidth <= 0 || _m6OverlayOffHeight <= 0) return;

        _m6OverlayOffCapture = CaptureRegionSafe(_m6OverlayOffTopLeft, _m6OverlayOffWidth, _m6OverlayOffHeight);
    }

    // 叠层混合取证第二步：重新打开叠层与 50% 进度，等合成器把叠层提交上屏。
    private void SetupM6OverlayAlphaBlend()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
        _m6FramesAtOverlayOn = _window.SharedFramesDelivered;
    }

    private void VerifyM6OverlayAlphaBlend()
    {
        const string resultName = "M6_SharedOverlayAlphaBlend";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (_m6OverlayOffCapture is not { } offCapture)
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle was unavailable before enabling the overlay");
            return;
        }

        if (!_window.TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle is unavailable after enabling the overlay");
            return;
        }

        if (topLeft != _m6OverlayOffTopLeft || width != _m6OverlayOffWidth || height != _m6OverlayOffHeight)
        {
            RecordResult(resultName, false,
                         string.Format(CultureInfo.InvariantCulture,
                                       "not evaluated: control bar geometry changed between captures (before={0}x{1} at {2},{3}, after={4}x{5} at {6},{7})",
                                       _m6OverlayOffWidth, _m6OverlayOffHeight, _m6OverlayOffTopLeft.X, _m6OverlayOffTopLeft.Y,
                                       width, height, topLeft.X, topLeft.Y));
            return;
        }

        CapturedImage onCapture;
        try
        {
            onCapture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 结构判据：控制栏区域的像素必须与"关掉叠层时同一位置的视频内容"存在可测通道差，证明叠层被真实合成而不是 Airspace 遮挡。
        int    sampled  = 0;
        int    changed  = 0;
        double sumDelta = 0.0;
        int    maxDelta = 0;

        for (int y = 0; y < onCapture.Height; y++)
        {
            int rowOffset = y * onCapture.Width * 4;
            for (int x = 0; x < onCapture.Width; x += 3)
            {
                int idx = rowOffset + x * 4;
                int delta = 0;
                for (int c = 0; c < 3; c++)
                    delta = Math.Max(delta, Math.Abs(onCapture.BgraPixels[idx + c] - offCapture.BgraPixels[idx + c]));

                sampled++;
                sumDelta += delta;
                if (delta > maxDelta) maxDelta = delta;
                if (delta >= M6OverlayMinChannelDelta) changed++;
            }
        }

        double changedRatio = sampled > 0 ? changed / (double)sampled : 0.0;
        double meanDelta    = sampled > 0 ? sumDelta / sampled : 0.0;

        // 混合判据：不只要求"像素变了"，而是要求实测值符合 source-over 公式 out = src*a + dst*(1-a)。
        // 底色取控制栏实际使用的不透明 RGB，alpha 取其声明值；凡与公式偏差过大的采样点都计入违规，
        // 因此把控制栏改成完全不透明会让实测值偏离公式而必然测不过。
        var blendDiagnostics = new StringBuilder();
        AlphaBlendCheck blend = MeasureAlphaBlend(onCapture, offCapture, blendDiagnostics);

        bool structural = sampled > 0 && maxDelta >= M6OverlayMinChannelDelta && changedRatio >= 0.5;
        bool blendOk    = blend.Sampled >= 64 && blend.ViolatingRatio <= M6AlphaBlendViolationRatio;
        bool passed     = structural && blendOk && _window.SharedFramesDelivered > _m6FramesAtOverlayOn;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "bar={0}x{1}, sampled={2}, changedRatio={3:F3} (need >= 0.500), meanDelta={4:F2}, maxDelta={5} (need >= {6}), " +
                                   "blendSamples={7}, blendViolating={8:F4} (need <= {9}), blendMeanErr={10:F2}, blendMaxErr={11}, src=({12},{13},{14}) a={15:F3}, delivered={16}",
                                   width, height, sampled, changedRatio, meanDelta, maxDelta, M6OverlayMinChannelDelta,
                                   blend.Sampled, blend.ViolatingRatio, M6AlphaBlendViolationRatio, blend.MeanError, blend.MaxError,
                                   M6OverlayBarSourceR, M6OverlayBarSourceG, M6OverlayBarSourceB, M6OverlayBarSourceAlpha,
                                   _window.SharedFramesDelivered) + "; samples:" + blendDiagnostics);
    }

    // 逐采样点验证 source-over 混合：按 out = src*a + dst*(1-a) 在 8-bit 码值上比对。
    // 采样范围是预先划定的纯背景带：控制栏上下边缘各一条窄带，横向避开左侧图标与右侧时间文本，
    // 因此这些点只含"纯色底 + 下方视频"，不含文字、滑块与边框，混合公式才有确定期望值。
    private static AlphaBlendCheck MeasureAlphaBlend(CapturedImage onCapture, CapturedImage offCapture, StringBuilder Diagnostics)
    {
        // 上下两条窄带：避开垂直居中的图标/滑块/文本，以及 1 像素边框与圆角。
        int bandOffset = Math.Max(2, onCapture.Height / 8);
        int bandHeight = Math.Min(BandHeight, Math.Max(1, onCapture.Height / 4));

        // 横向留白：左侧播放图标与右侧时间文本分别占据两端。
        int leftEdge  = Math.Max(4, onCapture.Width / 6);
        int rightEdge = onCapture.Width - leftEdge;

        int    samples  = 0;
        int    violating = 0;
        double sumError  = 0.0;
        int    maxError  = 0;

        double alpha  = M6OverlayBarSourceAlpha;
        int[]  source = [M6OverlayBarSourceB, M6OverlayBarSourceG, M6OverlayBarSourceR];

        for (int band = 0; band < 2; band++)
        {
            int bandStart = band == 0 ? bandOffset : onCapture.Height - bandOffset - bandHeight;
            int bandEnd   = Math.Min(bandStart + bandHeight, onCapture.Height);

            for (int y = Math.Max(0, bandStart); y < bandEnd; y++)
            {
                int rowOffset = y * onCapture.Width * 4;

                for (int x = leftEdge; x < rightEdge; x += 3)
                {
                    int idx       = rowOffset + x * 4;
                    int pointError = 0;

                    for (int c = 0; c < 3; c++)
                    {
                        int video    = offCapture.BgraPixels[idx + c];
                        int expected = (int)Math.Round(source[c] * alpha + video * (1.0 - alpha));
                        int actual   = onCapture.BgraPixels[idx + c];
                        int error    = Math.Abs(actual - expected);
                        if (error > pointError) pointError = error;
                        sumError += error;
                    }

                    // 前若干点留档，供诊断判断偏差是系统性偏亮/偏暗还是个别区域异常。
                    if (samples < DiagnosticSampleCount)
                    {
                        Diagnostics.Append(string.Create(CultureInfo.InvariantCulture,
                                                         $" [{x},{y}] off=({offCapture.BgraPixels[idx + 2]},{offCapture.BgraPixels[idx + 1]},{offCapture.BgraPixels[idx]}) " +
                                                         $"on=({onCapture.BgraPixels[idx + 2]},{onCapture.BgraPixels[idx + 1]},{onCapture.BgraPixels[idx]})"));
                    }

                    samples++;
                    if (pointError > M6AlphaBlendTolerance) violating++;
                    if (pointError > maxError) maxError = pointError;
                }
            }
        }

        double violatingRatio = samples > 0 ? violating / (double)samples : 1.0;
        double meanError      = samples > 0 ? sumError / (samples * 3.0) : double.MaxValue;

        return new AlphaBlendCheck(samples, violatingRatio, meanError, maxError);
    }

    private void SetupM6RoundedClip()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(false);
        _window.SetClipScenario(true);
        _m6FramesAtClipOn  = _window.SharedFramesDelivered;
        _m6ClipDiagnostics = null;
    }

    private void VerifyM6RoundedClipCorners()
    {
        const string resultName = "M6_SharedRoundedClipCorners";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetOverlayClipScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the rounded clip container rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        int cornerInset = Math.Max(2, (int)Math.Round(M6CornerInsetPixels * (_window.RenderScaling > 0 ? _window.RenderScaling : 1.0)));

        // 相对判据：中心落在圆角内的纯色矩形内，四角落在圆角之外应透出下方视频。
        // 完全不写死绝对色值，只要求四角与中心存在可测通道差（证明四角被裁掉）。
        Vector3 center = Sample5x5AverageRgb(capture, width / 2, height / 2);

        int cornersClipped = 0;
        double minCornerDelta = double.MaxValue;
        cornersClipped += MeasureCornerDelta(capture, cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);

        double centerSpread = MeasureRegionChannelSpread(capture, width / 2, height / 2, (int)(Math.Min(width, height) * 0.08));

        // 诊断：把中心区域的三通道极值与几个代表点写进报告，便于区分"采样越界"与"区域内混入其他元素"。
        if (centerSpread > M6ClipFillSpreadTolerance)
        {
            _m6ClipDiagnostics = DescribeRegionChannels(capture, width / 2, height / 2,
                                                        (int)(Math.Min(width, height) * 0.08));
        }

        // 中心必须是稳定的纯色填充（区域通道互差很小），四角必须与中心明显不同；两者同时成立才说明圆角裁剪生效。
        bool centerIsFill = centerSpread <= M6ClipFillSpreadTolerance;

        bool passed = centerIsFill && cornersClipped == 4 && _window.SharedFramesDelivered > _m6FramesAtClipOn;
        string detail = string.Format(CultureInfo.InvariantCulture,
                                      "clip={0}x{1}, radius={2}, center=({3:F0},{4:F0},{5:F0}), centerSpread={6:F2} (need <= {7}), cornersClipped={8}/4, minCornerDelta={9:F1} (need >= {10}), inset={11} px, delivered={12}",
                                      width, height, _window.ClipCornerRadius, center.X, center.Y, center.Z, centerSpread,
                                      M6ClipFillSpreadTolerance, cornersClipped, cornersClipped > 0 ? minCornerDelta : 0.0,
                                      M6OverlayMinChannelDelta, cornerInset, _window.SharedFramesDelivered);

        if (_m6ClipDiagnostics is { } diagnostics) detail = detail + "; " + diagnostics;

        RecordResult(resultName, passed, detail);
    }

    // 角点与中心填充色的最大通道差超过阈值时计为 1（该角被裁掉），同时刷新最小角差供报告记录。
    private static int MeasureCornerDelta(CapturedImage capture, int x, int y, Vector3 center, ref double minDelta)
    {
        Vector3 corner = Sample5x5AverageRgb(capture, x, y);
        double delta = Math.Max(Math.Abs(corner.X - center.X), Math.Max(Math.Abs(corner.Y - center.Y), Math.Abs(corner.Z - center.Z)));
        if (delta < minDelta) minDelta = delta;
        return delta >= M6OverlayMinChannelDelta ? 1 : 0;
    }

    // 以 (centerX, centerY) 为中心、半边长 half 的正方形区域内逐通道极差的最大值（0..255 码值）。
    // 必须逐通道比较：混合三通道会让"纯色但各通道值不同"的区域（如 #FF6D00）被误判为存在空间变化。
    private static double MeasureRegionChannelSpread(CapturedImage capture, int centerX, int centerY, int half)
    {
        int x0 = Math.Clamp(centerX - half, 0, capture.Width - 1);
        int x1 = Math.Clamp(centerX + half, x0, capture.Width - 1);
        int y0 = Math.Clamp(centerY - half, 0, capture.Height - 1);
        int y1 = Math.Clamp(centerY + half, y0, capture.Height - 1);

        Span<int> min = stackalloc int[3];
        Span<int> max = stackalloc int[3];
        min.Fill(255);
        max.Fill(0);

        for (int y = y0; y <= y1; y++)
        {
            int rowOffset = y * capture.Width * 4;
            for (int x = x0; x <= x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int value = capture.BgraPixels[idx + c];
                    if (value < min[c]) min[c] = value;
                    if (value > max[c]) max[c] = value;
                }
            }
        }

        int spread = 0;
        for (int c = 0; c < 3; c++)
        {
            int channelSpread = max[c] - min[c];
            if (channelSpread > spread) spread = channelSpread;
        }

        return spread;
    }

    // 输出中心区域的逐通道极值与若干代表点，用于判断失配是采样越界、通道序错位还是叠层遮挡。
    private static string DescribeRegionChannels(CapturedImage capture, int centerX, int centerY, int half)
    {
        int x0 = Math.Clamp(centerX - half, 0, capture.Width - 1);
        int x1 = Math.Clamp(centerX + half, x0, capture.Width - 1);
        int y0 = Math.Clamp(centerY - half, 0, capture.Height - 1);
        int y1 = Math.Clamp(centerY + half, y0, capture.Height - 1);

        Span<int> min = stackalloc int[3];
        Span<int> max = stackalloc int[3];
        min.Fill(255);
        max.Fill(0);

        for (int y = y0; y <= y1; y++)
        {
            int rowOffset = y * capture.Width * 4;
            for (int x = x0; x <= x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int value = capture.BgraPixels[idx + c];
                    if (value < min[c]) min[c] = value;
                    if (value > max[c]) max[c] = value;
                }
            }
        }

        static string Pixel(in CapturedImage image, int x, int y)
        {
            int idx = (y * image.Width + x) * 4;
            return string.Create(CultureInfo.InvariantCulture,
                                 $"({image.BgraPixels[idx + 2]},{image.BgraPixels[idx + 1]},{image.BgraPixels[idx]})");
        }

        int midX = Math.Clamp(centerX, 0, capture.Width - 1);
        int midY = Math.Clamp(centerY, 0, capture.Height - 1);
        int quarterX = Math.Clamp(x0 + (x1 - x0) / 4, 0, capture.Width - 1);
        int quarterY = Math.Clamp(y0 + (y1 - y0) / 4, 0, capture.Height - 1);
        int threeQuarterX = Math.Clamp(x0 + (x1 - x0) * 3 / 4, 0, capture.Width - 1);
        int threeQuarterY = Math.Clamp(y0 + (y1 - y0) * 3 / 4, 0, capture.Height - 1);

        return string.Create(CultureInfo.InvariantCulture,
                             $"region=x[{x0}..{x1}) y[{y0}..{y1}) rgbMin=({min[2]},{min[1]},{min[0]}) rgbMax=({max[2]},{max[1]},{max[0]}) "
                             + $"center={Pixel(capture, midX, midY)} q1={Pixel(capture, quarterX, quarterY)} "
                             + $"q2={Pixel(capture, threeQuarterX, quarterY)} q3={Pixel(capture, quarterX, threeQuarterY)} "
                             + $"q4={Pixel(capture, threeQuarterX, threeQuarterY)}");
    }

    // 通道序取证：关叠层、关 hook，用 SMPTE 彩条的红条与蓝条各自对已知真值取样。
    // 只有共享模式下的红条真的偏红、蓝条真的偏蓝，才能排除视频纹理的 R/B 互换；
    // 随后回切直出再测一次，两种模式对同一真值的一致性构成模式间对照。
    private void SetupM6ChannelOrder()
    {
        if (!_m6SharedSupported) return;

        // 只关叠层与裁剪，不切换测试图：切换图案会在共享模式下触发目标 resize，
        // 而回切直出需要一个已正确重建的交换链，额外 resize 会让该前提变得脆弱。
        // 启动时的默认图案本身就是 SMPTE 彩条，红条与蓝条已经可用。
        _window.SetOverlayVisible(false);
        _window.SetClipScenario(false);
        _m6FramesAtChannelOn = _window.SharedFramesDelivered;
    }

    private void VerifyM6ChannelOrder()
    {
        const string resultName = "M6_SharedTextureChannelOrder";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the video view screen rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 复用既有 SMPTE 度量：它对全部 7 条彩条逐条比对 CPU 参考色，因此红蓝两条是否落位正确一目了然。
        SmpteMetrics metrics = MeasureSmpte(capture);

        Vector3 redExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteRedBarIndex) * 255f;
        Vector3 blueExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteBlueBarIndex) * 255f;

        (Vector3 redActual, Vector3 blueActual) = SampleSmpteBars(capture, SmpteRedBarIndex, SmpteBlueBarIndex);

        double redError  = MaxChannelError(redActual, redExpected);
        double blueError = MaxChannelError(blueActual, blueExpected);

        // 红蓝互换时这两条会分别命中对方的期望值，因此额外断言"红条的主导通道是 R、蓝条的主导通道是 B"。
        bool redDominant  = redActual.X > redActual.Y + SmpteDominanceMargin && redActual.X > redActual.Z + SmpteDominanceMargin;
        bool blueDominant = blueActual.Z > blueActual.Y + SmpteDominanceMargin && blueActual.Z > blueActual.X + SmpteDominanceMargin;

        bool passed = metrics.MaxBarDiff <= SmpteBarTolerance &&
                      redError <= SmpteBarTolerance && blueError <= SmpteBarTolerance &&
                      redDominant && blueDominant &&
                      _window.SharedFramesDelivered > _m6FramesAtChannelOn;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "shared: allBarsMaxDiff={0} (need <= {1}), redExcess=({2:F0},{3:F0},{4:F0}) vs expected ({5:F0},{6:F0},{7:F0}), redErr={8:F1}, " +
                                   "blueSample=({9:F0},{10:F0},{11:F0}) vs expected ({12:F0},{13:F0},{14:F0}), blueErr={15:F1}, " +
                                   "redDominantR={16}, blueDominantB={17}, delivered={18}",
                                   metrics.MaxBarDiff, SmpteBarTolerance,
                                   redActual.X, redActual.Y, redActual.Z, redExpected.X, redExpected.Y, redExpected.Z, redError,
                                   blueActual.X, blueActual.Y, blueActual.Z, blueExpected.X, blueExpected.Y, blueExpected.Z, blueError,
                                   redDominant, blueDominant, _window.SharedFramesDelivered));
    }

    // 共享路径的验证层断言：整个共享附着期间累积的 Error/Warning 必须仍然为零。
    // 该行位于全部共享取证之后，因此覆盖了导入外部图像、提交共享帧与合成器消费的整条路径。
    private void SetupM6SharedResize()
    {
        if (!_m6SharedSupported) return;

        _m6ExtentBeforeResize = _window.VideoViewPixelExtent;
        if (!M6SharedExtentMatches(_m6ExtentBeforeResize, out _))
        {
            _m6ExtentBeforeResize = default;
            return;
        }

        SetWindowSizeSafe(_window.ClientSize.Width - 96, _window.ClientSize.Height);
    }

    private bool M6SharedResizeReady() =>
        !_m6SharedSupported || ObserveM6SharedResize(out _, out _, out _);

    private bool ObserveM6SharedResize(out PixelSize viewExtent, out PixelSize slotExtent, out long delivered)
    {
        viewExtent = _window.VideoViewPixelExtent;
        bool slotsMatch = M6SharedExtentMatches(viewExtent, out slotExtent);
        delivered = 0;
        if (_m6ExtentBeforeResize == default || viewExtent == _m6ExtentBeforeResize || !slotsMatch)
        {
            _m6ObservedResizedExtent = default;
            return false;
        }

        long currentDelivered = _window.SharedFramesDelivered;
        if (_m6ObservedResizedExtent != viewExtent)
        {
            // 新纹理只能在旧附件排空后导入；从确认新尺寸起计数可排除旧附件交还的帧。
            _m6ObservedResizedExtent = viewExtent;
            _m6DeliveredAtResizedExtent = currentDelivered;
        }

        delivered = currentDelivered - _m6DeliveredAtResizedExtent;
        return delivered > 0 && _window.CompositionError is null;
    }

    private bool M6SharedExtentMatches(PixelSize viewExtent, out PixelSize slotExtent)
    {
        slotExtent = default;
        if (_window.CurrentPresentationMode != VideoPresentationMode.SharedComposition ||
            !_window.IsSharedCompositionActive)
        {
            return false;
        }

        IReadOnlyList<SharedTextureSlotExport> slots = _window.Engine.GetSharedTextureSlots();
        if (slots.Count == 0) return false;

        slotExtent = new PixelSize(slots[0].PixelWidth, slots[0].PixelHeight);
        if (slotExtent != viewExtent || _window.SharedSlotCount != slots.Count) return false;

        foreach (SharedTextureSlotExport slot in slots)
        {
            if (slot.PixelWidth != viewExtent.Width || slot.PixelHeight != viewExtent.Height) return false;
        }

        return true;
    }

    private void VerifyM6SharedResize()
    {
        if (!_m6SharedSupported)
        {
            RecordSkip(M6SharedResizeCheck, M6UnsupportedSkipReason);
            return;
        }

        bool passed = ObserveM6SharedResize(out PixelSize viewExtent, out PixelSize slotExtent, out long delivered);
        RecordResult(M6SharedResizeCheck, passed,
                     $"scale={_window.RenderScaling}, beforePx={_m6ExtentBeforeResize}, viewPx={viewExtent}, slotsPx={slotExtent}, " +
                     $"deliveredAtNewExtent={delivered}, compositionError={_window.CompositionError ?? "none"}");
    }

    private void VerifyM6SharedValidationLayer()
    {
        const string resultName = "M6_SharedValidationLayer";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;

        if (!diagnostics.ValidationEnabled)
        {
#if DEBUG
            RecordResult(resultName, false, "Vulkan Validation Layer was not enabled in the Debug build.");
#else
            RecordSkip(resultName, "Vulkan Validation Layer is disabled in this build (Debug-only feature)");
#endif
            return;
        }

        bool passed = diagnostics.ValidationErrorCount == 0 && diagnostics.ValidationWarningCount == 0;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "enabled={0}, errors={1}, warnings={2}, lastError=\"{3}\", delivered={4}",
                                   diagnostics.ValidationEnabled, diagnostics.ValidationErrorCount, diagnostics.ValidationWarningCount,
                                   string.IsNullOrEmpty(diagnostics.LastError) ? "none" : diagnostics.LastError,
                                   _window.SharedFramesDelivered));
    }

    // 采样 SMPTE 顶区指定索引的彩条中心；坐标换算与 MeasureSmpte 保持一致。
    private static (Vector3 First, Vector3 Second) SampleSmpteBars(CapturedImage capture, int firstBar, int secondBar)
    {
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, capture.Width, capture.Height);

        float contentX = rect.X * capture.Width;
        float contentY = rect.Y * capture.Height;
        float contentW = (rect.Z - rect.X) * capture.Width;
        float contentH = (rect.W - rect.Y) * capture.Height;

        Vector3 Sample(int bar) =>
            Sample5x5AverageRgb(capture,
                                (int)MathF.Round(contentX + ((bar + 0.5f) / SyntheticTestBench.SmpteBarCount) * contentW),
                                (int)MathF.Round(contentY + 0.35f * contentH));

        return (Sample(firstBar), Sample(secondBar));
    }

    private static double MaxChannelError(Vector3 actual, Vector3 expected) =>
        Math.Max(Math.Abs(actual.X - expected.X), Math.Max(Math.Abs(actual.Y - expected.Y), Math.Abs(actual.Z - expected.Z)));

    private void SetupM6ReturnToDirect()
    {
        _window.SetClipScenario(false);
        _window.SetOverlayVisible(false);

        if (!_m6SharedSupported) return;

        _m6PresentedBeforeReturn = _window.Engine.PresentedFrameCount;
        _window.ApplyPresentationMode(VideoPresentationMode.DirectSwapchain);
    }

    private void VerifyM6ReturnToDirect()
    {
        const string resultName = "M6_ReturnToDirectSwapchain";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        VulkanRenderEngine engine = _window.Engine;
        bool active   = _window.IsSharedCompositionActive;
        bool attached = engine.IsSharedTargetAttached;
        bool optionsPreserved = engine.RenderOptions == _m6RenderOptionsBeforeSwitch;
        bool generationPreserved = engine.HookShaderGeneration == _m6HookGenerationBeforeSwitch;
        long presentedDelta = engine.PresentedFrameCount - _m6PresentedBeforeReturn;

        bool passed = !active && !attached && optionsPreserved && generationPreserved && presentedDelta >= M6MinSharedFrames;
        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "active={0}, attached={1}, renderOptionsPreserved={2}, hookGenerationBefore={3} after={4} preserved={5}, presentedBefore={6} after={7} delta={8} (need >= {9}), mode={10}, error={11}",
                                   active, attached, optionsPreserved, _m6HookGenerationBeforeSwitch, engine.HookShaderGeneration,
                                   generationPreserved, _m6PresentedBeforeReturn, engine.PresentedFrameCount, presentedDelta,
                                   M6MinSharedFrames, _window.CurrentPresentationMode, _window.CompositionError ?? "none"));
    }

    // 共享模式的门控：合成器已交付足够帧，且引擎确实附着了共享目标；能力不足时立即放行，由校验记录跳过原因。
    private bool M6SharedFramesReady() =>
        !_m6SharedSupported ||
        (_window.IsSharedCompositionActive &&
         _window.SharedFramesDelivered >= M6MinSharedFrames &&
         _window.Engine.IsSharedTargetAttached);

    private bool SharedCloseFramesReady() =>
        M6SharedFramesReady() && _window.SharedFramesDelivered - _sharedFramesBeforeCloseSetup >= M6MinSharedFrames;

    // 切回直出后的门控：Swapchain 呈现计数重新增长即证明直出路径恢复。
    private bool M6DirectFramesReady() =>
        !_m6SharedSupported ||
        (!_window.IsSharedCompositionActive &&
         _window.Engine.PresentedFrameCount - _m6PresentedBeforeReturn >= M6MinSharedFrames);

    // 打开叠层后至少又交付一帧共享帧：证明合成器拿到的是含叠层的视觉树。
    private bool M6OverlayFramesAfterChange() => !_m6SharedSupported || _window.SharedFramesDelivered > _m6FramesAtOverlayOn;

    private bool M6ClipFramesAfterChange() => !_m6SharedSupported || _window.SharedFramesDelivered > _m6FramesAtClipOn;

    private bool M6ChannelFramesAfterChange() => !_m6SharedSupported || _window.SharedFramesDelivered > _m6FramesAtChannelOn;

    // 截图失败只返回 null：取证步骤据此记录失败原因，不让异常打断整轮自检。
    private static CapturedImage? CaptureRegionSafe(PixelPoint topLeft, int width, int height)
    {
        try
        {
            return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 叠层截图失败: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    // 切换后已呈现足够帧数：所有画质截图步骤共用的就绪门控。
    private bool M4ScenePresented() =>
        HasPresentedSinceSwitch(_m4PresentedAtSwitch, _window.Engine.PresentedFrameCount, MinPresentedFramesAfterSwitch);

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
        StringBuilder differences = new();
        int           mismatchCount = CompareM4SceneState(liveFrame, liveOptions, scene, quality, differences);
        if (!engineInitialized)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "engineInitialized", true, false);
        if (!roiReady)
        {
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "darkChartRoi", "top and middle regions each hold a 64-row block", "view too small");
        }

        // 分支前提由同一份活状态推导：行名声称覆盖的 (deband.NeedsPass, toneMap.NeedsPass) 组合必须确实成立。
        DebandParameters     deband  = ColorPipelineMath.ComputeDebandParameters(liveOptions);
        HdrToneMapParameters toneMap = ColorPipelineMath.ComputeHdrToneMapParameters(liveFrame, liveOptions);
        if (deband.NeedsPass != expectDebandPass)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "deband.NeedsPass", expectDebandPass, deband.NeedsPass);
        if (toneMap.NeedsPass != expectToneMapPass)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "toneMap.NeedsPass", expectToneMapPass, toneMap.NeedsPass);

        return new M4SceneGuardResult(new HdrSceneGuardResult(mismatchCount, differences.ToString(), presentedNow - presentedAtSwitch,
                                                              !requirePresentation || HasPresentedSinceSwitch(presentedAtSwitch, presentedNow, MinPresentedFramesAfterSwitch),
                                                              MatchesUploadPath(uploadPath, scene.Frame.PixelFormat),
                                                              uploadPath),
                                      deband.NeedsPass,
                                      toneMap.NeedsPass);
    }

    // 逐字段比较活渲染状态与画质场景预期；不一致的字段按“字段: expected=预期 actual=实际”追加到 differences，返回不一致的字段数。
    // HDR 静态元数据四项全部参与：SDR 场景要求四项均为 0，PQ 场景要求与场景常量逐项相等。
    private static int CompareM4SceneState(
        VideoFrameDescriptor liveFrame, VideoRenderOptions liveOptions, M4Scene scene, SandboxQualityOptions quality, StringBuilder differences)
    {
        VideoFrameDescriptor expected         = scene.Frame;
        HdrMetadata          expectedMetadata = expected.HdrMetadata;
        HdrMetadata          liveMetadata     = liveFrame.HdrMetadata;
        SandboxHdrOptions    hdr              = scene.Hdr;
        int                  mismatchCount    = 0;

        if (liveFrame.Width != expected.Width)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "width", expected.Width, liveFrame.Width);
        if (liveFrame.Height != expected.Height)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "height", expected.Height, liveFrame.Height);
        if (liveFrame.PixelFormat != expected.PixelFormat)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "pixelFormat", expected.PixelFormat, liveFrame.PixelFormat);
        if (liveFrame.ColorMatrix != expected.ColorMatrix)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "colorMatrix", expected.ColorMatrix, liveFrame.ColorMatrix);
        if (liveFrame.ColorPrimaries != expected.ColorPrimaries)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "colorPrimaries", expected.ColorPrimaries, liveFrame.ColorPrimaries);
        if (liveFrame.TransferFunction != expected.TransferFunction)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "transfer", expected.TransferFunction, liveFrame.TransferFunction);
        if (liveFrame.ColorRange != expected.ColorRange)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "range", expected.ColorRange, liveFrame.ColorRange);
        if (liveMetadata.MasteringDisplayMaxLuminance != expectedMetadata.MasteringDisplayMaxLuminance)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "masteringDisplayMaxLuminance", expectedMetadata.MasteringDisplayMaxLuminance, liveMetadata.MasteringDisplayMaxLuminance);
        if (liveMetadata.MasteringDisplayMinLuminance != expectedMetadata.MasteringDisplayMinLuminance)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "masteringDisplayMinLuminance", expectedMetadata.MasteringDisplayMinLuminance, liveMetadata.MasteringDisplayMinLuminance);
        if (liveMetadata.MaxContentLightLevel != expectedMetadata.MaxContentLightLevel)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "maxContentLightLevel", expectedMetadata.MaxContentLightLevel, liveMetadata.MaxContentLightLevel);
        if (liveMetadata.MaxFrameAverageLightLevel != expectedMetadata.MaxFrameAverageLightLevel)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "maxFrameAverageLightLevel", expectedMetadata.MaxFrameAverageLightLevel, liveMetadata.MaxFrameAverageLightLevel);

        if (liveOptions.PeakNits != hdr.PeakNits)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "peakNits", hdr.PeakNits, liveOptions.PeakNits);
        if (liveOptions.TargetNits != hdr.TargetNits)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "targetNits", hdr.TargetNits, liveOptions.TargetNits);
        if (liveOptions.TargetTransfer != hdr.TargetTransfer)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "targetTransfer", hdr.TargetTransfer, liveOptions.TargetTransfer);
        if (liveOptions.ToneMappingEnabled != hdr.ToneMappingEnabled)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "toneMappingEnabled", hdr.ToneMappingEnabled, liveOptions.ToneMappingEnabled);
        if (liveOptions.OverrideContentPeakNits != hdr.OverridePeakNits)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "overrideContentPeakNits", hdr.OverridePeakNits, liveOptions.OverrideContentPeakNits);
        if (liveOptions.ScalingFilter != ScalingFilter.CatmullRom)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "scalingFilter", ScalingFilter.CatmullRom, liveOptions.ScalingFilter);

        if (liveOptions.DebandEnabled != quality.DebandEnabled)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "debandEnabled", quality.DebandEnabled, liveOptions.DebandEnabled);
        if (liveOptions.DebandIterations != quality.DebandIterations)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "debandIterations", quality.DebandIterations, liveOptions.DebandIterations);
        if (liveOptions.DebandThreshold != quality.DebandThreshold)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "debandThreshold", quality.DebandThreshold, liveOptions.DebandThreshold);
        if (liveOptions.DebandRange != quality.DebandRange)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "debandRange", quality.DebandRange, liveOptions.DebandRange);
        if (liveOptions.DitherEnabled != quality.DitherEnabled)
            mismatchCount = ReportM4Mismatch(differences, mismatchCount, "ditherEnabled", quality.DitherEnabled, liveOptions.DitherEnabled);

        return mismatchCount;
    }

    // 追加一条不一致项并返回更新后的不一致字段数。
    private static int ReportM4Mismatch(StringBuilder differences, int mismatchCount, string field, object expectedValue, object actualValue)
    {
        if (mismatchCount++ > 0) differences.Append("; ");
        differences.Append(field)
                   .Append(": expected=").Append(Convert.ToString(expectedValue, CultureInfo.InvariantCulture))
                   .Append(" actual=").Append(Convert.ToString(actualValue, CultureInfo.InvariantCulture));
        return mismatchCount;
    }

    // 读取活对象做画质场景守卫并记录独立的守卫行，返回判定结果；调用方在 MaySample 为 false 时把该场景的检查项按未评估记为失败且不采样。
    private M4SceneGuardResult VerifyM4StateGuard(
        string resultName, M4Scene scene, SandboxQualityOptions quality,
        bool expectDebandPass, bool expectToneMapPass, bool requirePresentation, bool requireDarkChartRoi)
    {
        long presentedAtSwitch    = _m4PresentedAtSwitch;
        long presentedNow         = _window.Engine.PresentedFrameCount;
        bool captureReady         = TryGetM4CaptureRegion(out PixelRect captureRegion);
        bool roiReady             = !requireDarkChartRoi || (captureReady && M4DarkChartRoiReady(captureRegion));
        M4SceneGuardResult result = EvaluateM4SceneGuard(_window.LastSubmittedDescriptor, _window.Engine.RenderOptions, _window.Engine.Diagnostics.ActiveUploadPath,
                                                         presentedAtSwitch, presentedNow, requirePresentation, _window.Engine.IsInitialized, roiReady,
                                                         scene, quality, expectDebandPass, expectToneMapPass);

        string presentation = requirePresentation
            ? $"presentedAtSwitch={presentedAtSwitch}, presentedNow={presentedNow} (need >= {MinPresentedFramesAfterSwitch} since the switch)"
            : $"presentedAtSwitch={presentedAtSwitch}, presentedNow={presentedNow} (not required)";
        _window.TryGetVideoViewScreenRect(out _, out int viewWidth, out int viewHeight);
        var extent = _window.Engine.SwapchainExtent;
        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "mismatchedFields={0}{1}, {2}, presentedSinceSwitch={3}, engineHoldsSceneFrame={4}, uploadPath=\"{5}\", deband.NeedsPass={6} (expected {7}), toneMap.NeedsPass={8} (expected {9}), " +
                          "layout={10}x{11}, client=({12},{13}) {14}x{15}, swapchain={16}x{17}",
                          result.Guard.MismatchCount,
                          result.Guard.MismatchCount == 0 ? string.Empty : " [" + result.Guard.Differences + "]",
                          presentation,
                          result.Guard.PresentedSinceSwitch,
                          result.Guard.EngineHoldsSceneFrame,
                          result.Guard.UploadPath,
                          result.DebandNeedsPass,
                          expectDebandPass,
                          result.ToneMapNeedsPass,
                          expectToneMapPass,
                          viewWidth,
                          viewHeight,
                          captureRegion.X,
                          captureRegion.Y,
                          captureRegion.Width,
                          captureRegion.Height,
                          extent.width,
                          extent.height);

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

    // ===== 暗场图几何与参考值 =====

    // 顶区与中区占帧高的比例（由合成测试图的分区公式给出）。
    private static readonly double DarkTopRegionFraction    = SyntheticTestBench.GetDarkGradientTopHeight(DarkChartHeight) / (double)DarkChartHeight;
    private static readonly double DarkBandedRegionFraction = SyntheticTestBench.GetDarkBandedHeight(DarkChartHeight) / (double)DarkChartHeight;

    // 列范围换算的容差：内容矩形与缩放比来自截图尺寸的实数运算，抵消乘除带来的 1e-12 量级误差，避免边界列被浮点噪声挤出。
    private const double DarkColumnEpsilon = 1e-6;

    // 截图里 16:9 内容矩形的物理像素位置与尺寸。
    private static DarkCaptureGeometry GetDarkCaptureGeometry(int viewWidth, int viewHeight)
    {
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DarkChartWidth, DarkChartHeight, viewWidth, viewHeight);
        return new DarkCaptureGeometry(rect.X * viewWidth, rect.Y * viewHeight, (rect.Z - rect.X) * viewWidth, (rect.W - rect.Y) * viewHeight);
    }

    // 分区内部行块：上下各避让 DarkRegionMarginPx 后能放下的最大 64 整数倍行数，起点对齐物理像素。
    private static bool TryGetDarkRegionRows(double regionTop, double regionBottom, out int rowStart, out int rowCount)
    {
        rowStart = (int)Math.Ceiling(regionTop + DarkRegionMarginPx);
        int last = (int)Math.Floor(regionBottom - DarkRegionMarginPx);
        rowCount = Math.Max(0, last - rowStart) / DitherTilePeriod * DitherTilePeriod;
        return rowCount > 0;
    }

    // 顶区内部 ROI：行块加上像素中心落在内容矩形内的全部屏幕列。
    private static bool TryGetDarkTopRoi(
        in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount, out int rowStart, out int rowCount)
    {
        GetDarkContentColumns(geometry, imageWidth, out columnStart, out columnCount);
        return TryGetDarkRegionRows(geometry.ContentY, geometry.ContentY + DarkTopRegionFraction * geometry.ContentHeight, out rowStart, out rowCount) &&
               columnCount > 0;
    }

    // 中区内部 ROI：源列 [64, 1216) 对应的屏幕列，行块取法与顶区相同。
    private static bool TryGetDarkBandedRoi(
        in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount, out int rowStart, out int rowCount)
    {
        GetDarkSourceColumns(geometry, M4BandedSourceInset, DarkChartWidth - M4BandedSourceInset, out columnStart, out columnCount);
        double regionTop = geometry.ContentY + DarkTopRegionFraction * geometry.ContentHeight;
        return TryGetDarkRegionRows(regionTop, regionTop + DarkBandedRegionFraction * geometry.ContentHeight, out rowStart, out rowCount) &&
               columnCount > 0;
    }

    // 像素中心落在内容矩形内的屏幕列 [ceil(cx − 0.5), ceil(cx + cw − 0.5))，钳位在截图宽度内。
    private static void GetDarkContentColumns(in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount)
    {
        int first = Math.Clamp((int)Math.Ceiling(geometry.ContentX - 0.5 - DarkColumnEpsilon), 0, imageWidth);
        int last  = Math.Clamp((int)Math.Ceiling(geometry.ContentX + geometry.ContentWidth - 0.5 - DarkColumnEpsilon), first, imageWidth);
        columnStart = first;
        columnCount = last - first;
    }

    // 源坐标落在 [sourceX0, sourceX1) 内的屏幕列：列中心 x + 0.5 对应源坐标 (x + 0.5 − cx) / scale − 0.5。
    private static void GetDarkSourceColumns(
        in DarkCaptureGeometry geometry, int sourceX0, int sourceX1, out int columnStart, out int columnCount)
    {
        columnStart = (int)Math.Ceiling(geometry.ContentX + (sourceX0 + 0.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        int last    = (int)Math.Ceiling(geometry.ContentX + (sourceX1 + 0.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        columnCount = Math.Max(0, last - columnStart);
    }

    // 源矩形覆盖的屏幕像素范围并各向外扩展 pad 像素，钳位在内容矩形内。
    private static (int X, int Y, int Width, int Height) MapDarkSourceRect(
        in DarkCaptureGeometry geometry, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int pad)
    {
        double scaleY = geometry.ContentHeight / DarkChartHeight;
        int left      = (int)Math.Floor(geometry.ContentX + sourceX * geometry.ScaleX) - pad;
        int top       = (int)Math.Floor(geometry.ContentY + sourceY * scaleY) - pad;
        int right     = (int)Math.Ceiling(geometry.ContentX + (sourceX + sourceWidth) * geometry.ScaleX) + pad;
        int bottom    = (int)Math.Ceiling(geometry.ContentY + (sourceY + sourceHeight) * scaleY) + pad;

        left   = Math.Max(left, (int)Math.Ceiling(geometry.ContentX - 0.5 - DarkColumnEpsilon));
        top    = Math.Max(top, (int)Math.Ceiling(geometry.ContentY - 0.5 - DarkColumnEpsilon));
        right  = Math.Min(right, (int)Math.Ceiling(geometry.ContentX + geometry.ContentWidth - 0.5 - DarkColumnEpsilon));
        bottom = Math.Min(bottom, (int)Math.Ceiling(geometry.ContentY + geometry.ContentHeight - 0.5 - DarkColumnEpsilon));
        return (left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    // 与 GPU 采样相同的解码链：非线性 RGB 码 → 10-bit Y'CbCr 码 → 归一化 → 矩阵变换，取 R 通道并换算为 8-bit LSB。
    private static float DecodeDarkGrayLsb(float codeValue, VideoFrameDescriptor frame, in YuvToRgbTransform transform)
    {
        (ushort y, ushort cb, ushort cr) = ColorPipelineMath.RgbToYuvCode(codeValue, codeValue, codeValue, frame.ColorMatrix, frame.ColorRange, frame.BitDepth);
        Vector3 sample = new(
            ColorPipelineMath.Normalize10BitSample(y, frame.PixelFormat),
            ColorPipelineMath.Normalize10BitSample(cb, frame.PixelFormat),
            ColorPipelineMath.Normalize10BitSample(cr, frame.PixelFormat));
        return transform.Transform(sample).X * 255f;
    }

    // 逐源列的解码参考值（LSB）；buildColumnValue 给出该源列的非线性码值。
    private static float[] BuildDarkDecodedColumns(VideoFrameDescriptor frame, Func<int, float> buildColumnValue)
    {
        YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(frame.ColorMatrix, frame.ColorRange, frame.BitDepth);
        float[] columns = new float[frame.Width];
        for (int x = 0; x < columns.Length; x++)
            columns[x] = DecodeDarkGrayLsb(buildColumnValue(x), frame, in transform);

        return columns;
    }

    // 把逐源列的参考值按列中心映射线性插值到屏幕列；源坐标越过两端的钳位到端列。
    private static void InterpolateDarkColumns(
        ReadOnlySpan<float> columnValues, in DarkCaptureGeometry geometry, int columnStart, int columnCount, Span<float> destination)
    {
        int last = columnValues.Length - 1;
        for (int i = 0; i < columnCount; i++)
        {
            double sourceX  = (columnStart + i + 0.5 - geometry.ContentX) / geometry.ScaleX - 0.5;
            int    index    = Math.Clamp((int)Math.Floor(sourceX), 0, last);
            int    next     = Math.Min(index + 1, last);
            double fraction = Math.Clamp(sourceX - index, 0.0, 1.0);
            destination[i]  = (float)(columnValues[index] * (1.0 - fraction) + columnValues[next] * fraction);
        }
    }

    // 四个 Catmull-Rom 竖向抽头（基准列及其后三列）全部落在精确黑源列 [0, exactBlackSourceColumns) 内的屏幕列数。
    private static int CountExactBlackColumns(in DarkCaptureGeometry geometry, int columnStart, int exactBlackSourceColumns)
    {
        // 最远抽头 base + 2 不越过 N − 1，等价于列中心 x + 0.5 < cx + (N − 1.5)·scale。
        int last = (int)Math.Ceiling(geometry.ContentX + (exactBlackSourceColumns - 1.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        return Math.Max(0, last - columnStart);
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

    // ===== 暗场图度量 =====

    // 顶区抖动度量（LSB）：逐列统计垂直标准差与列均值残差，再按 8 列 × 一个平铺周期的块统计块均值残差。
    // 残差取像素码值相对同列参考值之差；行块高度是平铺周期的整数倍，块均值因此只取决于列相位。
    // 列级统计覆盖 ROI 的全部列，块级统计只取完整的 8 列组（列数不是 8 的整数倍时尾部落单的列不参与块均值）。
    private static DarkDitherMetrics MeasureDarkTopDither(
        CapturedImage image, ReadOnlySpan<float> reference, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        int stride = image.Width * 4;
        double maxColumnStd        = 0;
        int    columnsWithVariance = 0;
        double columnSumSquares    = 0;
        double patchSumSquares     = 0;
        double patchMeanMaxAbs     = 0;
        int    patchCount          = 0;

        // 列均值先整列算出：列级统计覆盖全部列，块级统计按滚动 8 列缓冲累加，尾部落单的列不参与块均值。
        Span<double> patchBuffer = stackalloc double[DitherPatchWidth];
        int    patchFilled       = 0;
        for (int i = 0; i < columnCount; i++)
        {
            int x = columnStart + i;
            int rowOffset = rowStart * stride;
            double sum = 0;
            double sumSquares = 0;
            for (int y = 0; y < rowCount; y++)
            {
                double residual = image.BgraPixels[rowOffset + x * 4 + 2] - reference[i];
                sum += residual;
                sumSquares += residual * residual;
                rowOffset += stride;
            }

            double mean = sum / rowCount;
            double std  = Math.Sqrt(Math.Max(0.0, sumSquares / rowCount - mean * mean));
            maxColumnStd = Math.Max(maxColumnStd, std);
            if (std > M4DitheredColumnStd) columnsWithVariance++;
            columnSumSquares += mean * mean;

            patchBuffer[patchFilled++] = mean;
            if (patchFilled < DitherPatchWidth) continue;

            double patchSum = 0;
            for (int dx = 0; dx < DitherPatchWidth; dx++)
                patchSum += patchBuffer[dx];

            double patchMean = patchSum / DitherPatchWidth;
            patchSumSquares += patchMean * patchMean;
            patchMeanMaxAbs = Math.Max(patchMeanMaxAbs, Math.Abs(patchMean));
            patchCount++;
            patchFilled = 0;
        }

        // 没有可比的列或块时取无穷大，使依赖它的断言失败而不是因 0 值通过。
        double columnRmse = columnCount > 0 ? Math.Sqrt(columnSumSquares / columnCount) : double.MaxValue;
        double patchRmse  = patchCount > 0 ? Math.Sqrt(patchSumSquares / patchCount) : double.MaxValue;
        return new DarkDitherMetrics(maxColumnStd, columnsWithVariance, columnCount, columnRmse, patchRmse, patchMeanMaxAbs);
    }

    // 区域内像素三通道互差的最大值，以及互差非零的像素数。
    private static (int MaxSpread, int PixelsWithSpread) MeasureChannelSpread(CapturedImage image, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        int stride = image.Width * 4;
        int maxSpread = 0;
        int pixelsWithSpread = 0;
        for (int y = rowStart; y < rowStart + rowCount; y++)
        {
            int rowOffset = y * stride;
            for (int x = columnStart; x < columnStart + columnCount; x++)
            {
                int idx = rowOffset + x * 4;
                int b = image.BgraPixels[idx];
                int g = image.BgraPixels[idx + 1];
                int r = image.BgraPixels[idx + 2];
                int spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (spread > maxSpread) maxSpread = spread;
                if (spread > 0) pixelsWithSpread++;
            }
        }

        return (maxSpread, pixelsWithSpread);
    }

    // 自 columnStart 起连续“整列所有像素三通道全为 0”的前导列数。
    private static int CountLeadingBlackColumns(CapturedImage image, int columnStart, int rowStart, int rowCount)
    {
        int stride = image.Width * 4;
        int count = 0;
        for (int x = columnStart; x < image.Width; x++)
        {
            bool black = true;
            for (int y = rowStart; y < rowStart + rowCount && black; y++)
            {
                int idx = y * stride + x * 4;
                black = (image.BgraPixels[idx] | image.BgraPixels[idx + 1] | image.BgraPixels[idx + 2]) == 0;
            }

            if (!black) break;
            count++;
        }

        return count;
    }

    // 中区逐列均值轮廓（R 通道码值）。
    private static void MeasureDarkColumnProfile(CapturedImage image, int columnStart, int rowStart, int columnCount, int rowCount, Span<double> profile)
    {
        int stride = image.Width * 4;
        for (int i = 0; i < columnCount; i++)
        {
            long sum = 0;
            int rowOffset = rowStart * stride + (columnStart + i) * 4 + 2;
            for (int y = 0; y < rowCount; y++)
            {
                sum += image.BgraPixels[rowOffset];
                rowOffset += stride;
            }

            profile[i] = (double)sum / rowCount;
        }
    }

    // 中区轮廓度量：相邻列最大跃变，以及轮廓相对理想斜坡参考值的 RMSE。
    private static DarkBandedMetrics MeasureDarkBanded(
        CapturedImage image, ReadOnlySpan<float> reference, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        double[] profile = new double[columnCount];
        MeasureDarkColumnProfile(image, columnStart, rowStart, columnCount, rowCount, profile);
        return new DarkBandedMetrics(MeasureProfileMaxJump(profile), MeasureProfileRmse(profile, reference));
    }

    // 轮廓相邻列的最大绝对跃变。
    private static double MeasureProfileMaxJump(ReadOnlySpan<double> profile)
    {
        double maxJump = 0;
        for (int i = 1; i < profile.Length; i++)
            maxJump = Math.Max(maxJump, Math.Abs(profile[i] - profile[i - 1]));

        return maxJump;
    }

    // 轮廓相对参考值的均方根误差；没有可比的列时为无穷大，使依赖它的断言失败。
    private static double MeasureProfileRmse(ReadOnlySpan<double> profile, ReadOnlySpan<float> reference)
    {
        int count = Math.Min(profile.Length, reference.Length);
        if (count == 0) return double.MaxValue;

        double sumSquares = 0;
        for (int i = 0; i < count; i++)
        {
            double diff = profile[i] - reference[i];
            sumSquares += diff * diff;
        }

        return Math.Sqrt(sumSquares / count);
    }

    // 细线文字 ROI 度量：值落在笔画码值 ±2 LSB 内的像素数、拉普拉斯锐度、通道最大值。
    private static DarkTextMetrics MeasureDarkText(CapturedImage image, int x0, int y0, int width, int height, int strokeCode) =>
        new(CountPixelsNearValue(image, x0, y0, x0 + width, y0 + height, strokeCode, M4TextStrokeToleranceLsb),
            ComputeLaplacianEnergy(image, x0, y0, x0 + width, y0 + height),
            SampleRegionMaxChannel(image, x0, y0, x0 + width, y0 + height));

    // 区域内三通道最大值落在 [value − tolerance, value + tolerance] 的像素数。
    private static int CountPixelsNearValue(CapturedImage image, int x0, int y0, int x1, int y1, int value, int tolerance)
    {
        int stride = image.Width * 4;
        int firstY = Math.Clamp(y0, 0, image.Height);
        int lastY  = Math.Clamp(y1, firstY, image.Height);
        int firstX = Math.Clamp(x0, 0, image.Width);
        int lastX  = Math.Clamp(x1, firstX, image.Width);
        int count  = 0;
        for (int y = firstY; y < lastY; y++)
        {
            int rowOffset = y * stride;
            for (int x = firstX; x < lastX; x++)
            {
                int idx = rowOffset + x * 4;
                int max = Math.Max(image.BgraPixels[idx + 2], Math.Max(image.BgraPixels[idx + 1], image.BgraPixels[idx]));
                if (Math.Abs(max - value) <= tolerance) count++;
            }
        }

        return count;
    }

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
        if (_m4DitherOffCapture is not { } offCapture ||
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

    // ===== 画质验收：Deband 对照、细线文字保持、阈值响应、静止帧时间稳定性 =====

    private const string M4DebandOffCaptureUnavailable = "not evaluated: deband-off capture is unavailable";

    // Deband 开启（抖动开、默认阈值）：同一活状态的三个守卫行分别属于阶梯对照、细线文字保持与阈值响应的默认阈值侧；
    // 截图与上一步保存的关闭侧截图比较。
    private void VerifyM4DebandOn()
    {
        const string bandedName = "Deband_BandedGradient_OffVsOn";
        const string textName   = "Deband_FineTextPreservation";
        M4SceneGuardResult bandedGuard = VerifyM4StateGuard(bandedName + "_OnStateGuard", M4SdrDarkScene, M4DebandOnQuality, true, false, true, true);
        M4SceneGuardResult textGuard   = VerifyM4StateGuard(textName + "_OnStateGuard", M4SdrDarkScene, M4DebandOnQuality, true, false, true, true);
        VerifyM4StateGuard("Deband_ThresholdResponse_DefaultThresholdStateGuard", M4SdrDarkScene, M4DebandOnQuality, true, false, true, true);

        _m4BandedJumpOn    = double.NaN;
        _m4BandedRmseOn    = double.NaN;
        _m4DebandOnCapture = null;
        if (!bandedGuard.MaySample)
        {
            RecordResult(bandedName, false, $"not evaluated: {bandedGuard.SkipReason}");
            RecordResult(textName, false, $"not evaluated: {textGuard.SkipReason}");
            return;
        }

        if (_m4DebandOffCapture is not { } offCapture)
        {
            RecordResult(bandedName, false, M4DebandOffCaptureUnavailable);
            RecordResult(textName, false, M4DebandOffCaptureUnavailable);
            return;
        }

        CapturedImage onCapture = CaptureM4VideoView();
        _m4DebandOnCapture = onCapture;
        // 静止帧对照以这次截图时的已呈现帧计数为起点。
        _m4PresentedAtDebandOnCapture = _window.Engine.PresentedFrameCount;
        if (offCapture.Width != onCapture.Width || offCapture.Height != onCapture.Height)
        {
            RecordResult(bandedName, false, "not evaluated: captures differ in size");
            RecordResult(textName, false, "not evaluated: captures differ in size");
            return;
        }

        DarkCaptureGeometry geometry = GetDarkCaptureGeometry(onCapture.Width, onCapture.Height);
        VerifyM4BandedGradient(offCapture, onCapture, geometry, bandedName);
        VerifyM4FineText(offCapture, onCapture, geometry, textName);
    }

    // 中区阶梯对照：关闭时相邻列最大跃变接近 2 LSB 且轮廓相对理想斜坡有明显误差；开启后两者都显著下降。
    private void VerifyM4BandedGradient(CapturedImage offCapture, CapturedImage onCapture, in DarkCaptureGeometry geometry, string resultName)
    {
        if (!TryGetDarkBandedRoi(geometry, onCapture.Width, out int columnStart, out int columnCount, out int rowStart, out int rowCount))
        {
            RecordResult(resultName, false, "not evaluated: middle-region ROI is empty");
            return;
        }

        float[] idealColumns = BuildDarkDecodedColumns(M4SdrDarkScene.Frame, x => SyntheticTestBench.GetDarkBandedIdealValue(x, DarkChartWidth, TransferFunction.Srgb));
        float[] reference    = new float[columnCount];
        InterpolateDarkColumns(idealColumns, geometry, columnStart, columnCount, reference);

        DarkBandedMetrics off = MeasureDarkBanded(offCapture, reference, columnStart, rowStart, columnCount, rowCount);
        DarkBandedMetrics on  = MeasureDarkBanded(onCapture, reference, columnStart, rowStart, columnCount, rowCount);
        _m4BandedJumpOff = off.MaxJump;
        _m4BandedRmseOff = off.Rmse;
        _m4BandedJumpOn = on.MaxJump;
        _m4BandedRmseOn = on.Rmse;
        _m4BandedCaptureWidth  = onCapture.Width;
        _m4BandedCaptureHeight = onCapture.Height;

        bool offOk = off.MaxJump >= M4BandedJumpOffMin &&
                     off.MaxJump <= M4BandedJumpOffMax &&
                     off.Rmse >= M4BandedRmseOffMin &&
                     off.Rmse <= M4BandedRmseOffMax;
        bool onOk = on.MaxJump < off.MaxJump * M4BandedJumpOnRatio &&
                     on.Rmse < off.Rmse * M4BandedRmseOnRatio &&
                     on.Rmse <= M4BandedRmseOnMax;

        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "debandOff: jump={0:F4} LSB (expected {1}..{2}), rmse={3:F4} LSB (expected {4}..{18}); " +
                          "debandOn(2/0.016/16): jump={5:F4} LSB (ratio {6:F3} expected < {7}), rmse={8:F4} LSB (ratio {9:F3} expected < {10}, abs <= {19}); " +
                          "roi=sourceColumns[{11}..{12}) -> screenColumns[{13}..{14}) rows[{15}..{16}), scaleX={17:F5}",
                          off.MaxJump,
                          M4BandedJumpOffMin,
                          M4BandedJumpOffMax,
                          off.Rmse,
                          M4BandedRmseOffMin,
                          on.MaxJump,
                          on.MaxJump / off.MaxJump,
                          M4BandedJumpOnRatio,
                          on.Rmse,
                          on.Rmse / off.Rmse,
                          M4BandedRmseOnRatio,
                          M4BandedSourceInset,
                          DarkChartWidth - M4BandedSourceInset,
                          columnStart,
                          columnStart + columnCount,
                          rowStart,
                          rowStart + rowCount,
                          geometry.ScaleX,
                          M4BandedRmseOffMax,
                          M4BandedRmseOnMax);

        RecordResult(resultName, offOk && onOk, detail);
    }

    // 细线文字保持：高对比与中等对比 1 px 文字各自的外扩 ROI 内，关闭侧必须确实含笔画，开启后拉普拉斯锐度与笔画峰值基本不变。
    private void VerifyM4FineText(CapturedImage offCapture, CapturedImage onCapture, in DarkCaptureGeometry geometry, string resultName)
    {
        // 本行衡量的是 Deband 对细线的损伤，其门槛是关闭侧必须采到笔画真值 220 ± 2。任何 hook 都可能改变 Stage 1/5
        // 的重采样核（升采样会把孤立 1 px 细线的峰值压低），关闭侧就不再满足该门槛——此时得出的结论属于取证前提不成立，
        // 而不是 Deband 伤了笔画。因此挂载 hook 的会话改判本条未考核，理由只说明需要无 hook 基线；
        // LUMA 升采样路径的像素验收由 M5 的专项断言承担。
        if (_window.LoadedHookShader is not null)
        {
            RecordSkip(resultName,
                       "requires the no-hook baseline: this Deband fine-text criterion gates on the off-side stroke peak " +
                       "reaching its nominal code value, which hook resampling changes on both sides");
            return;
        }

        (int x, int y, int width, int height) = SyntheticTestBench.GetDarkTextRegion(DarkChartWidth, DarkChartHeight, SyntheticTestBench.DarkTextElement.HighContrast1Px);
        (int roiX, int roiY, int roiWidth, int roiHeight) = MapDarkSourceRect(geometry, x, y, width, height, DarkTextRoiPadPx);
        int highContrastCode = (int)MathF.Round(SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.HighContrast1Px) * 255f);
        DarkTextComparison highContrast = new("highContrast1Px", highContrastCode,
                                               MeasureDarkText(offCapture, roiX, roiY, roiWidth, roiHeight, highContrastCode),
                                               MeasureDarkText(onCapture, roiX, roiY, roiWidth, roiHeight, highContrastCode));

        (x, y, width, height) = SyntheticTestBench.GetDarkTextRegion(DarkChartWidth, DarkChartHeight, SyntheticTestBench.DarkTextElement.MidContrast1Px);
        (roiX, roiY, roiWidth, roiHeight) = MapDarkSourceRect(geometry, x, y, width, height, DarkTextRoiPadPx);
        int midContrastCode = (int)MathF.Round(SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.MidContrast1Px) * 255f);
        DarkTextComparison midContrast = new("midContrast1Px", midContrastCode,
                                             MeasureDarkText(offCapture, roiX, roiY, roiWidth, roiHeight, midContrastCode),
                                             MeasureDarkText(onCapture, roiX, roiY, roiWidth, roiHeight, midContrastCode));

        bool passed = highContrast.Passed && midContrast.Passed;
        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "highContrast1Px: strokePixelsOff={0} (expected >= {1}), sharpnessOff={2:F2} on={3:F2} retention={4:F3} (expected >= {5}), maxChannelOff={6} on={7} decay={8} (expected <= {9}); " +
                          "midContrast1Px: strokePixelsOff={10} (expected >= {1}), sharpnessOff={11:F2} on={12:F2} retention={13:F3} (expected >= {5}), maxChannelOff={14} on={15} decay={16} (expected <= {9}); " +
                          "debandOn={18}/{19}/{20}, roiPad={17} px",
                          highContrast.Off.StrokePixels,
                          M4TextMinStrokePixels,
                          highContrast.Off.LaplacianEnergy,
                          highContrast.On.LaplacianEnergy,
                          highContrast.Retention,
                          M4TextSharpnessRetention,
                          highContrast.Off.MaxChannel,
                          highContrast.On.MaxChannel,
                          highContrast.PeakDecay,
                          M4TextPeakDecayMax,
                          midContrast.Off.StrokePixels,
                          midContrast.Off.LaplacianEnergy,
                          midContrast.On.LaplacianEnergy,
                          midContrast.Retention,
                          midContrast.Off.MaxChannel,
                          midContrast.On.MaxChannel,
                          midContrast.PeakDecay,
                          DarkTextRoiPadPx,
                          M4DebandIterations,
                          M4DebandThreshold,
                          M4DebandRange);

        RecordResult(resultName, passed, detail);
    }

    // 静止帧时间稳定性第一拍：先截连续无重提交 ≥ 20 帧后的静帧，随后暂停自动渲染并单步提交带亮角标的帧 N。
    private void CaptureM4TemporalStaticAndStepBrightMarker()
    {
        _m4TemporalStaticCapture      = null;
        _m4TemporalParityFirstCapture = null;
        if (_m4DebandOnCapture is null)
            return;

        _m4PresentedAtTemporalStatic = _window.Engine.PresentedFrameCount;
        _m4TemporalStaticCapture     = CaptureM4VideoView();

        _window.SetRenderPaused(true);
        _window.SubmitDarkGradientParityMarker(M4TemporalMarkerSourceSize, brightMarker: true);
        _window.RenderSingleFrame();
        _m4PresentedAtTemporalParityFirst = _window.Engine.PresentedFrameCount;
    }

    // 静止帧时间稳定性第二拍：等待 DWM 呈现亮角标帧 N 后截图，再单步提交带暗角标的连续帧 N+1。
    private void CaptureM4TemporalBrightAndStepDarkMarker()
    {
        if (_m4TemporalStaticCapture is null)
            return;

        _m4TemporalParityFirstCapture = CaptureM4VideoView();

        _window.SubmitDarkGradientParityMarker(M4TemporalMarkerSourceSize, brightMarker: false);
        _window.RenderSingleFrame();
        _m4PresentedAtTemporalParitySecond = _window.Engine.PresentedFrameCount;
    }

    // 静止帧时间稳定性验收：
    // 1) 无重提交静态对照（baseline vs staticCapture，跨 ≥ 20 帧）全内容区 maxDiff == 0；
    // 2) 严格连续奇偶两帧（frame N 亮角标 >= 180、frame N+1 暗角标 <= 25，由截图本身证实 BitBlt 实际采到两帧）在非角标区 maxDiff == 0。
    private void VerifyM4TemporalCrawl()
    {
        const string resultName = "M4_StaticFrame_ZeroTemporalCrawl";
        try
        {
            M4SceneGuardResult guard = VerifyM4StateGuard(resultName + "_StateGuard", M4SdrDarkScene, M4DebandOnQuality, true, false, true, true);
            if (!guard.MaySample)
            {
                RecordResult(resultName, false, $"not evaluated: {guard.SkipReason}");
                return;
            }

            if (_m4DebandOnCapture is not { } baseline)
            {
                RecordResult(resultName, false, "not evaluated: deband-on baseline capture is unavailable");
                return;
            }

            if (_m4TemporalStaticCapture is not { } staticCapture || _m4TemporalParityFirstCapture is not { } parityBrightCapture)
            {
                RecordResult(resultName, false, "not evaluated: temporal-crawl intermediate captures are unavailable");
                return;
            }

            CapturedImage parityDarkCapture = CaptureM4VideoView();
            long          staticFrames      = _m4PresentedAtTemporalStatic - _m4PresentedAtDebandOnCapture;
            long          parityStep        = _m4PresentedAtTemporalParitySecond - _m4PresentedAtTemporalParityFirst;
            bool          oppositeParity    = parityStep == 1L && ((_m4PresentedAtTemporalParityFirst & 1L) != (_m4PresentedAtTemporalParitySecond & 1L));

            DarkCaptureGeometry geometry = GetDarkCaptureGeometry(parityDarkCapture.Width, parityDarkCapture.Height);
            int contentX0 = Math.Clamp((int)Math.Ceiling(geometry.ContentX - 0.5), 0, parityDarkCapture.Width);
            int contentY0 = Math.Clamp((int)Math.Ceiling(geometry.ContentY - 0.5), 0, parityDarkCapture.Height);
            int contentX1 = Math.Clamp((int)Math.Ceiling(geometry.ContentX + geometry.ContentWidth - 0.5), contentX0, parityDarkCapture.Width);
            int contentY1 = Math.Clamp((int)Math.Ceiling(geometry.ContentY + geometry.ContentHeight - 0.5), contentY0, parityDarkCapture.Height);

            // 右下角 96×96 源像素排除区：与 24×24 角标留出 72 px 隔离，确保 2 轮 Deband（最大半径 32 px）与缩放抽头均不触及角标。
            int exclX = Math.Clamp((int)Math.Floor(geometry.ContentX + (DarkChartWidth - M4TemporalMarkerExcludeSize) * geometry.ScaleX), contentX0, contentX1);
            int exclY = Math.Clamp((int)Math.Floor(geometry.ContentY + (DarkChartHeight - M4TemporalMarkerExcludeSize) * geometry.ScaleY), contentY0, contentY1);

            // 角标采样子矩形：取右下角 24×24 源像素映射到屏幕后的内缩中心，避开外缘与角标边界插值带。
            int markerX0 = Math.Clamp((int)Math.Ceiling(geometry.ContentX + (DarkChartWidth - M4TemporalMarkerSourceSize) * geometry.ScaleX) + 4, contentX0, contentX1);
            int markerY0 = Math.Clamp((int)Math.Ceiling(geometry.ContentY + (DarkChartHeight - M4TemporalMarkerSourceSize) * geometry.ScaleY) + 4, contentY0, contentY1);
            int markerX1 = Math.Clamp(contentX1 - 4, markerX0, contentX1);
            int markerY1 = Math.Clamp(contentY1 - 4, markerY0, contentY1);
            bool markerRoiValid = markerX1 > markerX0 && markerY1 > markerY0;

            bool sameSizeStatic = baseline.Width == staticCapture.Width && baseline.Height == staticCapture.Height;
            bool sameSizeBright = baseline.Width == parityBrightCapture.Width && baseline.Height == parityBrightCapture.Height;
            bool sameSizeDark   = baseline.Width == parityDarkCapture.Width && baseline.Height == parityDarkCapture.Height;

            double brightMarkerMean = sameSizeBright && sameSizeDark && markerRoiValid
                ? ComputeRegionMeanLuma(parityBrightCapture, markerX0, markerY0, markerX1, markerY1)
                : double.NaN;
            double darkMarkerMean   = sameSizeDark && markerRoiValid
                ? ComputeRegionMeanLuma(parityDarkCapture, markerX0, markerY0, markerX1, markerY1)
                : double.NaN;
            bool   markersVerified  = sameSizeBright && sameSizeDark && markerRoiValid &&
                                      brightMarkerMean >= M4TemporalBrightMarkerMin &&
                                      darkMarkerMean <= M4TemporalDarkMarkerMax;

            int maxDiffStatic = sameSizeStatic
                ? ComputeRegionMaxDiff(baseline, staticCapture, contentX0, contentY0, contentX1, contentY1)
                : int.MaxValue;
            int maxDiffParity = sameSizeBright && sameSizeDark
                ? Math.Max(ComputeRegionMaxDiff(parityBrightCapture, parityDarkCapture, contentX0, contentY0, contentX1, exclY),
                           ComputeRegionMaxDiff(parityBrightCapture, parityDarkCapture, contentX0, exclY, exclX, contentY1))
                : int.MaxValue;
            int maxDiffBaselineBright = sameSizeBright
                ? Math.Max(ComputeRegionMaxDiff(baseline, parityBrightCapture, contentX0, contentY0, contentX1, exclY),
                           ComputeRegionMaxDiff(baseline, parityBrightCapture, contentX0, exclY, exclX, contentY1))
                : int.MaxValue;
            int maxDiff = Math.Max(maxDiffStatic, Math.Max(maxDiffParity, maxDiffBaselineBright));

            bool passed = sameSizeStatic && sameSizeBright && sameSizeDark &&
                          staticFrames >= M4TemporalCrawlMinFrames &&
                          oppositeParity &&
                          markersVerified &&
                          maxDiff == 0;

            string detail =
                string.Format(CultureInfo.InvariantCulture,
                              "maxDiff={0} (static={1}, parityPair={2}, baseVsBright={3}, expected 0), staticFrames={4} (expected >= {5}), " +
                              "parityFrames=[{6}->{7}] (step={8}, oppositeParity={9}), markerMean=[bright={10:F1} >= {11}, dark={12:F1} <= {13}], " +
                              "contentRect=({14},{15})-({16},{17}), view={18}x{19}, deband=on/{20}/{21}/{22}, dither=on",
                              maxDiff,
                              maxDiffStatic,
                              maxDiffParity,
                              maxDiffBaselineBright,
                              staticFrames,
                              M4TemporalCrawlMinFrames,
                              _m4PresentedAtTemporalParityFirst,
                              _m4PresentedAtTemporalParitySecond,
                              parityStep,
                              oppositeParity,
                              brightMarkerMean,
                              M4TemporalBrightMarkerMin,
                              darkMarkerMean,
                              M4TemporalDarkMarkerMax,
                              contentX0,
                              contentY0,
                              contentX1,
                              contentY1,
                              parityDarkCapture.Width,
                              parityDarkCapture.Height,
                              M4DebandIterations,
                              M4DebandThreshold,
                              M4DebandRange);

            RecordResult(resultName, passed, detail);
        }
        finally
        {
            // 恢复无标记原图并重启自动帧调度，确保后续阈值响应步骤采到干净的暗场渐变图。
            _window.ResubmitCurrentCleanFrame();
            _window.SetRenderPaused(false);
        }
    }

    private static double ComputeRegionMeanLuma(CapturedImage image, int x0, int y0, int x1, int y1)
    {
        int stride = image.Width * 4;
        long sum = 0;
        long count = 0;
        for (int y = y0; y < y1; y++)
        {
            int rowOffset = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int offset = rowOffset + x * 4;
                sum += image.BgraPixels[offset] + image.BgraPixels[offset + 1] + image.BgraPixels[offset + 2];
                count += 3;
            }
        }

        return count > 0 ? (double)sum / count : double.NaN;
    }

    // 阈值响应：低阈值 0.004 低于 2 LSB 阶跃，Deband 基本不平滑；默认阈值 0.016 的跃变与轮廓误差都明显更低。
    private void VerifyM4LowThreshold()
    {
        const string resultName = "Deband_ThresholdResponse";
        M4SceneGuardResult guard = VerifyM4StateGuard("Deband_ThresholdResponse_LowThresholdStateGuard", M4SdrDarkScene, M4LowThresholdQuality, true, false, true, true);
        if (!guard.MaySample)
        {
            RecordResult(resultName, false, $"not evaluated: {guard.SkipReason}");
            return;
        }

        // 关闭侧与默认阈值侧的阶梯度量来自前两步保存的实测值。
        if (double.IsNaN(_m4BandedJumpOff) || double.IsNaN(_m4BandedJumpOn))
        {
            RecordResult(resultName, false, "not evaluated: deband-off or default-threshold staircase metrics are unavailable");
            return;
        }

        CapturedImage capture = CaptureM4VideoView();
        // 关闭侧与默认阈值侧的跃变、RMSE 是按它们各自截图尺寸算出的，低阈值截图必须与之一致才可比。
        if (capture.Width != _m4BandedCaptureWidth || capture.Height != _m4BandedCaptureHeight)
        {
            RecordResult(resultName, false, $"not evaluated: capture size {capture.Width}x{capture.Height} differs from the {_m4BandedCaptureWidth}x{_m4BandedCaptureHeight} of the saved staircase metrics");
            return;
        }

        DarkCaptureGeometry geometry = GetDarkCaptureGeometry(capture.Width, capture.Height);
        if (!TryGetDarkBandedRoi(geometry, capture.Width, out int columnStart, out int columnCount, out int rowStart, out int rowCount))
        {
            RecordResult(resultName, false, "not evaluated: middle-region ROI is empty");
            return;
        }

        float[] idealColumns = BuildDarkDecodedColumns(M4SdrDarkScene.Frame, x => SyntheticTestBench.GetDarkBandedIdealValue(x, DarkChartWidth, TransferFunction.Srgb));
        float[] reference    = new float[columnCount];
        InterpolateDarkColumns(idealColumns, geometry, columnStart, columnCount, reference);
        DarkBandedMetrics low = MeasureDarkBanded(capture, reference, columnStart, rowStart, columnCount, rowCount);

        bool passed = low.MaxJump >= _m4BandedJumpOff * M4LowThresholdJumpRatio &&
                      _m4BandedJumpOn < low.MaxJump * M4ThresholdJumpRatio &&
                      _m4BandedRmseOn < low.Rmse * M4ThresholdRmseRatio;

        string detail =
            string.Format(CultureInfo.InvariantCulture,
                          "jump: off={0:F4}, threshold {1}: {2:F4} (expected >= {3:P0} of off = {4:F4}), threshold {5}: {6:F4} (ratio to low {7:F3} expected < {8}); " +
                          "rmse: off={9:F4}, threshold {1}: {10:F4}, threshold {5}: {11:F4} (ratio to low {12:F3} expected < {13}); iterations={14}, range={15}",
                          _m4BandedJumpOff,
                          M4DebandLowThreshold,
                          low.MaxJump,
                          M4LowThresholdJumpRatio,
                          _m4BandedJumpOff * M4LowThresholdJumpRatio,
                          M4DebandThreshold,
                          _m4BandedJumpOn,
                          _m4BandedJumpOn / low.MaxJump,
                          M4ThresholdJumpRatio,
                          _m4BandedRmseOff,
                          low.Rmse,
                          _m4BandedRmseOn,
                          _m4BandedRmseOn / low.Rmse,
                          M4ThresholdRmseRatio,
                          M4DebandIterations,
                          M4DebandRange);

        RecordResult(resultName, passed, detail);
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

    // HDR 全管线中的 Deband：中区阶梯在输出端的相邻列最大跃变，开启 Deband 后必须显著下降。
    private void VerifyM4PqDarkDebandOn()
    {
        const string resultName = "M4_HdrPq_DebandBanded_OffVsOn";
        M4SceneGuardResult guard = VerifyM4StateGuard(resultName + "_OnStateGuard", M4PqDarkScene, M4DebandOnQuality, true, true, true, true);
        if (!guard.MaySample)
        {
            RecordResult(resultName, false, $"not evaluated: {guard.SkipReason}");
            return;
        }

        if (_m4HdrBandedOffCapture is not { } offCapture)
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
    private void VerifyM4FullPipelineSteadyStateAndValidation()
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
                          _m4SteadyStatsReset);
        VerifySteadyStateAndValidation("M4_FullPipeline_ValidationLayer", "M4_FullPipeline_SteadyStateZeroAlloc", context, _m4SteadyStatsReset);
    }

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
            bool                detected = drift.Guard.MismatchCount == 1 && drift.Guard.Differences.StartsWith(M4GuardedFieldNames[i] + ":", StringComparison.Ordinal);
            if (detected) continue;

            if (undetected.Length > 0) undetected.Append("; ");
            undetected.Append(M4GuardedFieldNames[i]).Append("->[").Append(drift.Guard.Differences).Append(']');
        }

        bool passed = drifted.Length == M4GuardedFieldNames.Length && undetected.Length == 0;
        RecordResult("SelfCheck_M4_StateGuard_EveryFieldGuarded", passed,
                     passed ? $"all {drifted.Length} guarded fields detect their own drift" : $"tableSize={drifted.Length}, guardedFields={M4GuardedFieldNames.Length}, undetected=[{undetected}]");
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

    private void RecordResult(string name, bool passed, string detail) =>
        RecordResult(name, passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, detail);

    private void RecordResult(string name, SelfTestOutcome outcome, string detail, bool includeExternalHookContext = true)
    {
        // 跳过项既不计入 PASS 也不使整体失败，但会进入报告并计入跳过数；只有失败改写整体判定。
        switch (outcome)
        {
            case SelfTestOutcome.Pass:
                _passedCount++;
                break;
            case SelfTestOutcome.Skip:
                _skippedCount++;
                break;
            default:
                _failedCount++;
                _allPassed = false;
                break;
        }

        // 挂载外部着色器时，每条结果都附上 hook 现场（激活状态、输出尺寸、重建次数），
        // 使失败行自带定位信息，而不必另行复现。
        string hookContext = includeExternalHookContext ? FormatHookContext() : string.Empty;
        _reportLines.Add($"[{FormatOutcome(outcome)}] {name}: {detail}{hookContext}");
    }

    // 明确记录一条未考核项：理由必须写清缺少哪项取证前提，使报告不会把它误读为已通过。
    private void RecordSkip(string name, string reason) =>
        RecordResult(name, SelfTestOutcome.Skip, reason);

    private static string FormatOutcome(SelfTestOutcome outcome) => outcome switch
    {
        SelfTestOutcome.Pass => "PASS",
        SelfTestOutcome.Skip => "SKIP",
        _                    => "FAIL",
    };

    // 未挂载 hook 时返回空串，保持既有报告格式不变。
    private string FormatHookContext()
    {
        if (_window.LoadedHookShader is null) return string.Empty;

        VulkanRenderEngine engine = _window.Engine;
        return string.Create(CultureInfo.InvariantCulture,
            $", hook[luma={engine.IsLumaHookActive} {engine.LumaOutputExtent.width}x{engine.LumaOutputExtent.height}, " +
            $"main={engine.IsMainHookActive} {engine.MainOutputExtent.width}x{engine.MainOutputExtent.height}, rebuilds={engine.HookGraphRebuildCount}]");
    }

    private void CaptureHookState()
    {
        if (_hookState is not null) return;

        EvaluateHookRequirement();
        _hookState = BuildHookStateLine();
        _shadercState = BuildShadercStateLine();
    }

    /// <summary>
    ///     <para>将实际关闭结果写入报告，再回调自检进程的退出码。</para>
    ///     <para>Writes the actual close result to the report before passing back the self-test process exit code.</para>
    /// </summary>
    /// <param name="failure">
    ///     <para>关闭失败原因。收到已确认的 Closed 事件时为空。</para>
    ///     <para>The reason for a failed close, or null after the confirmed Closed event.</para>
    /// </param>
    /// <param name="windowClosed">
    ///     <para>是否收到实际关窗事件。</para>
    ///     <para>Whether the actual window closed event arrived.</para>
    /// </param>
    /// <param name="drainInitiallyPending">
    ///     <para>启动排空时任务是否仍在等待，未启动则为空。</para>
    ///     <para>Whether the task was pending when drain started, or null if it never started.</para>
    /// </param>
    /// <param name="drainDelayed">
    ///     <para>是否超过常规关闭的等待提示阈值。</para>
    ///     <para>Whether the drain exceeded the normal close status threshold.</para>
    /// </param>
    /// <param name="drainStatus">
    ///     <para>生成证据时的排空任务状态，未启动则为空。</para>
    ///     <para>The drain task state when recording evidence, or null if it never started.</para>
    /// </param>
    internal void FinishAfterClose(string? failure, bool windowClosed, bool? drainInitiallyPending, bool drainDelayed, TaskStatus? drainStatus)
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();

        bool passed = false;
        string closeEvidence = $"closingCanceled={_closeObserved}, windowClosed={windowClosed}, " +
                               $"drainInitiallyPending={drainInitiallyPending?.ToString() ?? "unknown"}, drainDelayed={drainDelayed}";
        if (failure is null && windowClosed)
        {
            VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
            passed = _closeObserved && diagnostics is { ValidationErrorCount: 0, ValidationWarningCount: 0 };
            closeEvidence += $", drain=confirmed, engineDisposed=True, validationErrors={diagnostics.ValidationErrorCount}, " +
                             $"validationWarnings={diagnostics.ValidationWarningCount}";
        }
        else
        {
            closeEvidence += $", drainStatus={drainStatus?.ToString() ?? "not started"}, engineDisposal=unconfirmed, closeFailure={failure}";
        }

        RecordResult("WindowClose", passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, closeEvidence, false);
        if (_verifySharedClose)
        {
            long? deliveriesAfterDrainStarted = _window.SharedFramesDelivered - _sharedFramesWhenDrainStarted;
            RecordResult(M6SharedWindowCloseCheck, passed && _sharedAtClose ? SelfTestOutcome.Pass : SelfTestOutcome.Fail,
                         $"{_sharedCloseEvidence ?? "Shared presentation at close was not captured"}, " +
                         $"deliveredAfterDrainStarted={deliveriesAfterDrainStarted?.ToString() ?? "unknown"}, {closeEvidence}", false);
        }

        if (_hookState is not null) _reportLines.Add(_hookState);
        if (_shadercState is not null) _reportLines.Add(_shadercState);

        if (!WriteReport(_reportPath, _reportLines, _passedCount, _failedCount, _skippedCount, _allPassed))
            _allPassed = false;

        _onCompleted(_allPassed ? 0 : 1);
    }

    private string? BuildShadercStateLine()
    {
        if (Program.HookPath is null) return null;

        (int misses, int compilations, string? path) = _window.Engine.HookCompilerDiagnostics;
        return string.Create(CultureInfo.InvariantCulture,
            $"[SHADERC] cacheMisses={misses}, compileCount={compilations}, loadedPath={path ?? "none"}, dynamicCodeSupported={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
    }

    // 仅在命令行显式给出 --hook 时校验外部着色器是否真正生效；未请求 hook 的普通自检保持原有断言集合与报告内容。
    private void EvaluateHookRequirement()
    {
        if (Program.HookPath is null && Program.HookArgumentError is null) return;

        MpvHookShader?     shader     = _window.LoadedHookShader;
        VulkanRenderEngine engine     = _window.Engine;
        bool               lumaActive = engine.IsLumaHookActive;
        bool               mainActive = engine.IsMainHookActive;

        List<string> failures = [];

        // (a) 参数本身有错：路径缺失时窗口只会把错误写进状态文本，必须显式计入失败。
        if (Program.HookArgumentError is not null)
            failures.Add($"argument error: {Program.HookArgumentError}");

        // (b) 文件读取或解析失败；解析成功时 MainWindow 会清掉该错误文本。
        // 参数错误也会被窗口转存到同一字段，此时不重复追加同一条文本。
        if (_window.HookLoadError is not null &&
            !string.Equals(_window.HookLoadError, Program.HookArgumentError, StringComparison.Ordinal))
        {
            failures.Add($"load error: {_window.HookLoadError}");
        }

        // (c) 没有任何错误文本却也没有已加载脚本：脚本从未真正下发到引擎。
        if (shader is null && _window.HookLoadError is null)
            failures.Add("no hook shader is applied to the engine");

        // (d) 建图产出的 Error 分两类：单个 Pass 因尺寸非法被跳过时其余 Pass 仍工作，Spec §4.3 要求保留此前纹理结果，
// 那种 Error 只如实计入文本；只有图构建立即失败（编译失败、规划异常）才让 hook 整体回退，按失败处理。
        // 两类都是 Error 级诊断，因此必须读引擎的图构建标志，不能靠诊断级别区分。
        int graphErrorCount = 0;
        int warningCount = 0;
        string? firstGraphError = null;
        foreach (HookDiagnostic diagnostic in engine.HookDiagnostics)
        {
            switch (diagnostic.Severity)
            {
                case HookDiagnosticSeverity.Error:
                    firstGraphError ??= diagnostic.Message;
                    graphErrorCount++;
                    break;
                case HookDiagnosticSeverity.Warning:
                    warningCount++;
                    break;
            }
        }

        bool graphBuildFailed = engine.HookGraphBuildFailed;

        if (graphBuildFailed)
        {
            failures.Add(graphErrorCount > 1
                             ? $"graph build failed ({graphErrorCount}), first: {firstGraphError}"
                             : $"graph build failed: {firstGraphError ?? "no diagnostic"}");
        }

        // (e) 阶段声明了 Pass 却未激活时按成因分流：只有建图期确实因 //!WHEN 求值为假剪除了该阶段的全部声明 Pass，
        // 才是 mpv 语义下的合法条件跳过；其余未激活（含绑定缺失、尺寸非法导致的剪除）一律按失败处理。
        // 判定依据是规划器的实际剪除结果而不是脚本是否带 //!WHEN 标记——条件为真的 Pass 同样可能因绑定缺失被剔除。
        // 图构建立即失败时无法把未激活归因于 WHEN 求值，此时一律按失败处理，避免用条件跳过掩盖回退。
        bool whenSkipEligible = !graphBuildFailed;
        List<(MpvHookStage Stage, int DeclaredPasses)> skippedStages = [];
        if (shader is not null)
        {
            ClassifyStageActivation(MpvHookStage.Luma, lumaActive, ResolveDeclaredPassCount(shader, engine, MpvHookStage.Luma),
                                    engine.LumaWhenPrunedPassCount, whenSkipEligible, failures, skippedStages);
            ClassifyStageActivation(MpvHookStage.Main, mainActive, ResolveDeclaredPassCount(shader, engine, MpvHookStage.Main),
                                    engine.MainWhenPrunedPassCount, whenSkipEligible, failures, skippedStages);
        }

        string scriptName = shader?.Name ?? "none";
        if (failures.Count == 0)
        {
            RecordResult("HookRequirement", true,
                         string.Create(CultureInfo.InvariantCulture,
                                       $"script={scriptName}, lumaActive={lumaActive}, mainActive={mainActive}, errors=0, stageSkips={skippedStages.Count}"));
        }
        else
        {
            // 首个原因打头，其余命中项用 "; " 追加在同一行，失败时无需另查 [HOOK] 汇总。
            RecordResult("HookRequirement", false,
                         string.Create(CultureInfo.InvariantCulture,
                                       $"{string.Join("; ", failures)} [script={scriptName}, lumaActive={lumaActive}, mainActive={mainActive}, warnings={warningCount}]"));
        }

        // 合法跳过紧跟其后独立成行：PASS 行无法表达"某阶段根本没执行过"，失败行也不该吞掉另一阶段的跳过事实。
        foreach ((MpvHookStage skippedStage, int declaredPasses) in skippedStages)
            RecordSkip($"HookRequirement_{GetStageLabel(skippedStage)}", BuildWhenSkipReason(skippedStage, declaredPasses));
    }

    // 声明数优先取建图期统计（与图同源、覆盖快照内全部脚本）；建图未落地时退回脚本自身的静态声明数，
    // 使"图根本没建起来"的情形仍能报告该阶段声明了多少 Pass。
    private static int ResolveDeclaredPassCount(MpvHookShader shader, VulkanRenderEngine engine, MpvHookStage stage)
    {
        int engineDeclared = stage == MpvHookStage.Luma ? engine.LumaDeclaredPassCount : engine.MainDeclaredPassCount;
        if (engineDeclared > 0) return engineDeclared;

        int scriptDeclared = 0;
        foreach (MpvHookPass pass in shader.Passes)
        {
            if (pass.Stages.Contains(stage)) scriptDeclared++;
        }

        return scriptDeclared;
    }

    // 逐阶段判定"声明了 Pass 但未激活"的成因，结果分别进入失败项与合法跳过项两个列表。
    // 判定完全基于建图期实际统计：whenPruned 只统计因 //!WHEN 为假被剪除的 Pass，绑定缺失与尺寸非法不计入。
    private static void ClassifyStageActivation(
        MpvHookStage stage, bool active, int declaredPasses, int whenPrunedPasses, bool whenSkipEligible,
        List<string> failures, List<(MpvHookStage Stage, int DeclaredPasses)> skippedStages)
    {
        if (active) return;
        if (declaredPasses == 0) return;

        // 建图报错时剪除统计不可作为归因依据，直接按失败处理。
        if (!whenSkipEligible)
        {
            failures.Add(string.Format(CultureInfo.InvariantCulture,
                                       "{0} stage is declared by the script but never activated ({1} declared pass(es); " +
                                       "the graph reported errors, so this cannot be attributed to //!WHEN pruning)",
                                       GetStageLabel(stage), declaredPasses));
            return;
        }

        int notWhenPruned = declaredPasses - whenPrunedPasses;
        if (notWhenPruned == 0)
        {
            skippedStages.Add((stage, declaredPasses));
            return;
        }

        // 剩余 Pass 至少有一个不是因条件为假被剪除：可能是绑定缺失、尺寸非法，或规划器根本没走到该 Pass。
        failures.Add(string.Format(CultureInfo.InvariantCulture,
                                   "{0} stage is declared by the script but never activated " +
                                   "({1} declared pass(es), {2} pruned by a false //!WHEN); see graph diagnostics for the remaining {3}",
                                   GetStageLabel(stage), declaredPasses, whenPrunedPasses, notWhenPruned));
    }

    // 描述某阶段被 //!WHEN 全部剪除的事实与依据；跳过理由不含任何实测数值，只说明建图期求值结论。
    private static string BuildWhenSkipReason(MpvHookStage stage, int declaredPasses) =>
        string.Format(CultureInfo.InvariantCulture,
                      "all {0} declared {1} pass(es) were pruned because their //!WHEN evaluated false at plan time; " +
                      "skipping every pass is the documented mpv semantics for this stage, not a load or graph failure",
                      declaredPasses, GetStageLabel(stage));

    private static string GetStageLabel(MpvHookStage stage) =>
        stage == MpvHookStage.Luma ? "LUMA" : "MAIN";

    // 汇总已加载脚本、引擎快照世代、建图诊断与两个阶段的激活状态。
    private string BuildHookStateLine()
    {
        MpvHookShader? shader = _window.LoadedHookShader;
        if (shader is null)
        {
            return _window.HookLoadError is null
                ? "[HOOK] none: no external hook shader loaded"
                : $"[HOOK] none: load error = {_window.HookLoadError}";
        }

        VulkanRenderEngine engine = _window.Engine;
        int lumaPasses = 0;
        int mainPasses = 0;
        foreach (MpvHookPass pass in shader.Passes)
        {
            if (pass.Stages.Contains(MpvHookStage.Luma)) lumaPasses++;
            if (pass.Stages.Contains(MpvHookStage.Main)) mainPasses++;
        }

        string graphDiagnostics = engine.HookDiagnostics.Count == 0
            ? "none"
            : string.Join(" | ", engine.HookDiagnostics.Select(d => $"{d.Severity}: {d.Message}"));

        return string.Create(CultureInfo.InvariantCulture,
            $"[HOOK] script={shader.Name}, hash={shader.SourceHash[..8]}, declaredPasses={shader.Passes.Count} (luma={lumaPasses}, main={mainPasses}), " +
            $"parseDiagnostics={shader.Diagnostics.Count}, engineShaders={engine.HookShaderCount}, generation={engine.HookShaderGeneration}, " +
            $"lumaActive={engine.IsLumaHookActive} ({engine.LumaOutputExtent.width}x{engine.LumaOutputExtent.height}), " +
            $"mainActive={engine.IsMainHookActive} ({engine.MainOutputExtent.width}x{engine.MainOutputExtent.height}), " +
            $"graphDiagnostics={graphDiagnostics}, loadError={_window.HookLoadError ?? "none"}");
    }

    // 按既有报告格式落盘；返回 false 表示写入失败，由调用方按失败处理。
    // SUMMARY 显式列出跳过数，避免"全部通过"掩盖未考核项。
    private static bool WriteReport(string reportPath, IReadOnlyList<string> resultLines, int passedCount, int failedCount, int skippedCount, bool allPassed)
    {
        StringBuilder report = new(2048);
        report.AppendLine("Banned.Video Sandbox Self-Test Report");
        report.AppendLine($"Timestamp (UTC): {DateTime.UtcNow:O}");
        report.AppendLine();

        foreach (string line in resultLines)
            report.AppendLine(line);

        report.AppendLine();
        report.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY: {passedCount} passed, {failedCount} failed, {skippedCount} skipped"));
        report.AppendLine($"OVERALL: {(allPassed ? "PASS" : "FAIL")}");

        // 失败现场留档：整份报告额外复制到 %TEMP% 下的固定目录，并在原报告末尾给出复制路径。
        if (!allPassed && TryCopyFailureLog(report.ToString(), out string? failureCopyPath))
            report.AppendLine($"FAILURE_LOG_COPY: {failureCopyPath}");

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

    // 失败现场留档：把整份报告复制到 %TEMP%\bv_m6_logs\，文件名带 UTC 时间戳；任何失败都只记录日志，不影响主报告落盘。
    private static bool TryCopyFailureLog(string reportText, out string? copyPath)
    {
        copyPath = null;

        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "bv_m6_logs");
            Directory.CreateDirectory(directory);

            string fileName = $"selftest-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.txt";
            string path     = Path.GetFullPath(Path.Combine(directory, fileName));
            File.WriteAllText(path, reportText, new UTF8Encoding(false));

            copyPath = path;
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 写入失败日志副本失败: {exception.GetType().Name}: {exception.Message}");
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
        WriteReport(reportPath, [$"[FAIL] ScreenSelection: {failure}"], 0, 1, 0, false);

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

    // 单条自检结果的三态：跳过表示前提不成立、该项并未考核，既不进入通过数也不使整体失败。
    private enum SelfTestOutcome
    {
        Pass,
        Skip,
        Fail,
    }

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

    // 纯逻辑规则表的用例：描述、预期结果与被测函数的实际结果。
    private readonly record struct RuleCase(string Text, bool Expected, bool Actual);

    // 画质验收场景：测试图、帧侧预期（含 HDR 静态元数据）、调优取值，以及下发配置时是否经描述符模板携带 PQ 传输函数与元数据。
    private readonly record struct M4Scene(
        SandboxPattern       Pattern,
        VideoFrameDescriptor Frame,
        SandboxHdrOptions    Hdr,
        bool                 UsesDescriptorTemplate);

    // 画质场景守卫的判定结果：通用守卫结论之外，附带两个分支前提的实际取值，供守卫行写出。
    private readonly record struct M4SceneGuardResult(HdrSceneGuardResult Guard, bool DebandNeedsPass, bool ToneMapNeedsPass)
    {
        // 活状态与场景预期逐字段一致、分支前提成立、呈现证据成立且引擎持有该场景位深的帧时，才允许采样。
        public bool MaySample => Guard.MaySample;

        // 不允许采样时的原因（含分支前提不符的说明）。
        public string SkipReason => Guard.SkipReason;
    }

    // 截图里 16:9 内容矩形的物理像素位置与尺寸。
    private readonly record struct DarkCaptureGeometry(double ContentX, double ContentY, double ContentWidth, double ContentHeight)
    {
        // 水平与垂直缩放比（屏幕像素 / 源像素）。
        public double ScaleX => ContentWidth / DarkChartWidth;
        public double ScaleY => ContentHeight / DarkChartHeight;
    }

    // 顶区抖动度量（单位 LSB，像素码值相对参考值之差）。
    private readonly record struct DarkDitherMetrics(
        double MaxColumnStd,
        int    ColumnsWithVariance,
        int    ColumnCount,
        double ColumnRmse,
        double PatchRmse,
        double PatchMeanMaxAbs);

    // 中区列均值轮廓度量（单位 LSB）。
    private readonly record struct DarkBandedMetrics(double MaxJump, double Rmse);

    // 细线文字 ROI 的开关对照：拉普拉斯锐度保留率与笔画峰值衰减都由两侧度量直接得出。
    private readonly record struct DarkTextComparison(string Name, int StrokeCode, DarkTextMetrics Off, DarkTextMetrics On)
    {
        // 关闭侧 ROI 的通道最大值到达笔画码值（容许 2 LSB）：ROI 里确实有文字，而不是纯背景。
        public bool ReachesStroke => Off.MaxChannel >= StrokeCode - M4TextStrokeToleranceLsb;

        // 开启后的拉普拉斯锐度相对关闭时的比值；关闭侧能量为 0 时取 0，使断言失败。
        public double Retention => Off.LaplacianEnergy > 0 ? On.LaplacianEnergy / Off.LaplacianEnergy : 0;

        // 笔画通道最大值在开启后的衰减量（LSB）。
        public int PeakDecay => Off.MaxChannel - On.MaxChannel;

        // 关闭侧 ROI 确实含文字，且开启后锐度与峰值都在容差内。
        public bool Passed => ReachesStroke &&
                              Off.StrokePixels >= M4TextMinStrokePixels &&
                              Retention >= M4TextSharpnessRetention &&
                              PeakDecay <= M4TextPeakDecayMax;
    }

    // 细线文字 ROI 度量：笔画像素数、拉普拉斯锐度、通道最大值。
    private readonly record struct DarkTextMetrics(int StrokePixels, double LaplacianEnergy, int MaxChannel);

    // 叠层混合度量：参与比对的采样点数、超差比例、平均与最大通道偏差（8-bit 码值）。
    private readonly record struct AlphaBlendCheck(int Sampled, double ViolatingRatio, double MeanError, int MaxError);
}
