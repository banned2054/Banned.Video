using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Services;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Screen = Avalonia.Platform.Screen;

namespace Banned.Video.Sandbox.Presentation.Views;

/// <summary>
///     <para>沙盒内置合成测试图类型。</para>
///     <para>Built-in synthetic test pattern kind used by the sandbox.</para>
/// </summary>
internal enum SandboxPattern
{
    /// <summary>
    ///     <para>1280×720 SMPTE 彩条与底区灰阶测试图。</para>
    ///     <para>1280x720 SMPTE color bars and bottom gray ramp test pattern.</para>
    /// </summary>
    Smpte = 0,

    /// <summary>
    ///     <para>320×180 斜线与同心圆网格缩放测试图。</para>
    ///     <para>320x180 diagonal line and concentric ring scaling test pattern.</para>
    /// </summary>
    DiagonalGrid = 1,

    /// <summary>
    ///     <para>1280×720 PQ 亮度阶梯测试图：顶区 14 阶 0–10000 nits 中性灰，底区 7 个 1000 nits 高饱和色块。</para>
    ///     <para>1280x720 PQ luminance step chart: a 14-step 0-10000 nit neutral gray ramp on top and seven saturated 1000-nit patches at the bottom.</para>
    /// </summary>
    PqStepChart = 2,

    /// <summary>
    ///     <para>1280×720 HLG 测试图：顶区 10 阶场景线性光灰阶，底区 7 个 0.75 幅度彩条。</para>
    ///     <para>1280x720 HLG test chart: a 10-step scene-linear gray ramp on top and seven 0.75-amplitude color bars at the bottom.</para>
    /// </summary>
    HlgTestChart = 3,

    /// <summary>
    ///     <para>1280×720 暗场渐变与细线文字测试图：顶区连续暗场渐变、中区 64 条对称粗量化阶梯、底区点阵文字与细网格。</para>
    ///     <para>1280x720 dark gradient and fine-line text chart: a continuous dark gradient on top, a symmetric 64-bar coarse staircase in the middle, and dot-matrix text plus a fine grid at the bottom.</para>
    /// </summary>
    DarkGradientChart = 4,
}

/// <summary>
///     <para>沙盒 HDR 调优控件的一组取值，随缩放滤镜一并写入渲染选项下发给后端。</para>
///     <para>A set of sandbox HDR tuning control values, written into the render options together with the scaling filter and applied to the backend.</para>
/// </summary>
/// <param name="PeakNits">
///     <para>PQ / HLG 源的参考峰值亮度（nits），允许范围 <c>[100, 10000]</c>。</para>
///     <para>Reference peak luminance in nits of PQ / HLG sources, allowed within <c>[100, 10000]</c>.</para>
/// </param>
/// <param name="TargetNits">
///     <para>目标 SDR 显示峰值亮度（nits），允许范围 <c>[50, 1000]</c>。</para>
///     <para>Target SDR display peak luminance in nits, allowed within <c>[50, 1000]</c>.</para>
/// </param>
/// <param name="TargetTransfer">
///     <para>目标输出传输函数，仅允许 <see cref="TransferFunction.Srgb" /> 或 <see cref="TransferFunction.Bt1886" />。</para>
///     <para>Target output transfer function; only <see cref="TransferFunction.Srgb" /> or <see cref="TransferFunction.Bt1886" /> is permitted.</para>
/// </param>
/// <param name="ToneMappingEnabled">
///     <para>是否启用 BT.2390 高光滚降；关闭时按目标峰值归一化并直接裁切。</para>
///     <para>Whether the BT.2390 highlight roll-off is enabled; when disabled, luminance is normalized by the target peak and clipped directly.</para>
/// </param>
/// <param name="OverridePeakNits">
///     <para>是否强制以 <paramref name="PeakNits" /> 作为有效源峰值并忽略帧内 HDR 元数据。</para>
///     <para>Whether <paramref name="PeakNits" /> is forced as the effective source peak, ignoring the HDR metadata carried by the frame.</para>
/// </param>
internal readonly record struct SandboxHdrOptions(
    float            PeakNits,
    float            TargetNits,
    TransferFunction TargetTransfer,
    bool             ToneMappingEnabled,
    bool             OverridePeakNits)
{
    /// <summary>
    ///     <para>获取与渲染选项默认值一致的 HDR 调优取值：Peak 1000 nits、Target 203 nits、sRGB 输出、BT.2390 开启、不覆盖帧内峰值。</para>
    ///     <para>Gets HDR tuning values matching the render option defaults: a 1000-nit peak, 203-nit target, sRGB output, BT.2390 enabled, and no content peak override.</para>
    /// </summary>
    public static SandboxHdrOptions Default => new(1000f, 203f, TransferFunction.Srgb, true, false);
}

/// <summary>
///     <para>沙盒 Deband 与蓝噪声抖动调优控件的一组取值，随缩放滤镜与 HDR 调优项一并写入渲染选项下发给后端。</para>
///     <para>A set of sandbox Deband and blue-noise dithering tuning control values, written into the render options together with the scaling filter and HDR tuning values and applied to the backend.</para>
/// </summary>
/// <param name="DebandEnabled">
///     <para>是否启用源分辨率单 Pass 多半径随机对称 4 点采样 Deband。</para>
///     <para>Whether the source-resolution single-pass multi-radius random symmetric 4-tap Deband is enabled.</para>
/// </param>
/// <param name="DebandIterations">
///     <para>单 Pass 内的多半径采样轮数，允许范围 <c>[1, 4]</c>；第 <c>i</c> 轮（0 基）最大采样半径为 <paramref name="DebandRange" /> * (i + 1)。</para>
///     <para>Number of multi-radius sampling iterations within the single pass, allowed within <c>[1, 4]</c>; iteration <c>i</c> (0-based) samples up to <paramref name="DebandRange" /> * (i + 1).</para>
/// </param>
/// <param name="DebandThreshold">
///     <para>归一化信号域保边阈值，允许范围 <c>[0.001, 0.25]</c>；差异低于该值的相邻像素视为色带并参与平滑。</para>
///     <para>Edge-preserving threshold in the normalized signal domain, allowed within <c>[0.001, 0.25]</c>; neighbors differing by less are treated as banding and take part in smoothing.</para>
/// </param>
/// <param name="DebandRange">
///     <para>首轮基础采样最大半径（源像素单位），允许范围 <c>[1, 64]</c>。</para>
///     <para>Base maximum sampling radius of the first iteration in source pixels, allowed within <c>[1, 64]</c>.</para>
/// </param>
/// <param name="DitherEnabled">
///     <para>是否在写入最终 UNORM 呈现目标前启用 64×64 蓝噪声有序抖动。</para>
///     <para>Whether the 64x64 blue-noise ordered dithering is enabled before writing the final UNORM presentation target.</para>
/// </param>
internal readonly record struct SandboxQualityOptions(
    bool  DebandEnabled,
    int   DebandIterations,
    float DebandThreshold,
    float DebandRange,
    bool  DitherEnabled)
{
    /// <summary>
    ///     <para>获取与渲染选项默认值一致的画质调优取值：Deband 关闭（1 轮、阈值 0.016、半径 16 px），蓝噪声抖动开启。</para>
    ///     <para>Gets quality tuning values matching the render option defaults: Deband off (1 iteration, a 0.016 threshold, a 16 px range) and blue-noise dithering enabled.</para>
    /// </summary>
    public static SandboxQualityOptions Default => new(false, 1, 0.016f, 16f, true);
}

/// <summary>
///     <para>Letterbox 宽度约束的几何判定结果（物理像素）：自然布局下视频控件的宽高，以及扣除上下黑边后按 16:9 应施加的控件宽度。</para>
///     <para>Geometry decision of the letterbox width constraint in physical pixels: the naturally laid-out video view size and the 16:9 view width to apply after reserving the top and bottom bars.</para>
/// </summary>
/// <param name="NaturalWidthPx">
///     <para>自然布局（无约束、拉伸填充）下视频控件的物理像素宽度。</para>
///     <para>Physical pixel width of the video view under the natural (unconstrained, stretch) layout.</para>
/// </param>
/// <param name="NaturalHeightPx">
///     <para>自然布局下视频控件的物理像素高度。</para>
///     <para>Physical pixel height of the video view under the natural layout.</para>
/// </param>
/// <param name="ConstrainedWidthPx">
///     <para>应施加的控件物理像素宽度；无需或无法约束时为 <c>0</c>。</para>
///     <para>Physical pixel width to apply to the view; <c>0</c> when no constraint is needed or possible.</para>
/// </param>
internal readonly record struct LetterboxConstraintPlan(int NaturalWidthPx, int NaturalHeightPx, int ConstrainedWidthPx)
{
    /// <summary>
    ///     <para>Letterbox 约束在视频控件上下各预留的物理像素黑边。</para>
    ///     <para>Physical pixel height reserved for each of the top and bottom letterbox bars.</para>
    /// </summary>
    public const int BarPx = 16;

    /// <summary>
    ///     <para>显式逻辑宽度相对目标值留出的余量：远小于任何设备像素对应的逻辑宽度，只用于抵消浮点乘法误差。</para>
    ///     <para>Slack kept between the explicit logical width and its target: far smaller than any device pixel in logical units, only absorbing floating-point multiplication error.</para>
    /// </summary>
    public const double WidthSlack = 1e-7;

    /// <summary>
    ///     <para>获取是否需要施加宽度约束：约束后的物理宽度为正。</para>
    ///     <para>Gets whether the width constraint must be applied: the constrained physical width is positive.</para>
    /// </summary>
    public bool ShouldConstrain => ConstrainedWidthPx > 0;

    /// <summary>
    ///     <para>把约束宽度换算为应赋给视频控件的逻辑宽度。</para>
    ///     <para>Converts the constrained width to the logical width to assign to the video view.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         布局会把逻辑宽度向上取整到设备像素：逻辑值与缩放的乘积若因浮点误差略高于整数，会被多取整一个物理像素。
    ///         扣除 <see cref="WidthSlack" /> 后乘积必然落在目标物理像素之内，取整结果恰好是约束意图的物理宽度。
    ///     </para>
    ///     <para>
    ///         Layout rounds the logical width up to whole device pixels: if the product of the logical value and the scaling exceeds an integer
    ///         by a floating-point hair, one extra physical pixel is taken. Subtracting <see cref="WidthSlack" /> keeps the product inside the
    ///         target physical pixel, so the rounded result is exactly the intended physical width.
    ///     </para>
    /// </remarks>
    /// <param name="scaling">
    ///     <para>窗口的渲染缩放（物理像素 / 逻辑单位），必须为正。</para>
    ///     <para>The window render scaling (physical pixels per logical unit); must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>应赋给 <see cref="Layoutable.Width" /> 的逻辑宽度。</para>
    ///     <para>The logical width to assign to <see cref="Layoutable.Width" />.</para>
    /// </returns>
    public double ToLogicalWidth(double scaling) => ConstrainedWidthPx / scaling - WidthSlack;
}

/// <summary>
///     <para>沙盒主窗口：组装 Vulkan 渲染后端与原生视频宿主控件，提供画质与 HDR 调优参数切换，并实时展示后端诊断、HDR 阶段状态与热路径分配统计。</para>
///     <para>Sandbox main window that assembles the Vulkan render backend with the native video host control, exposes visual quality and HDR tuning controls, and continuously reports backend diagnostics, HDR stage state, and hot-path allocation statistics.</para>
/// </summary>
public sealed partial class MainWindow : Window
{
    private const byte PaddingSentinel = 0xAA;

    private static readonly TimeSpan CloseStatusDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SelfTestDrainTimeout = TimeSpan.FromSeconds(30);

    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;
    private const int HdrChartWidth = 1280;
    private const int HdrChartHeight = 720;
    private const int DarkChartWidth = 1280;
    private const int DarkChartHeight = 720;

    private static readonly TimeSpan DiagnosticsInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReattachDelay = TimeSpan.FromMilliseconds(500);

    private static readonly FilePickerFileType HookFileType = new("mpv hook (*.hook;*.glsl)")
    {
        Patterns = ["*.hook", "*.glsl"],
        MimeTypes = ["text/plain"],
    };

    private static readonly FilePickerFileType AllFilesFileType = new("所有文件 / All files")
    {
        Patterns = ["*.*"],
    };

    private readonly VulkanRenderEngine _engine = new();
    private readonly DispatcherTimer _diagnosticsTimer;
    private readonly DispatcherTimer _reattachTimer;
    private readonly EventHandler _diagnosticsTickHandler;
    private readonly EventHandler _reattachTickHandler;

    private readonly Panel? _videoHost;
    private readonly StringBuilder _diagnosticsBuilder = new(1024);
    private readonly StringBuilder _hookStatusBuilder = new(256);
    private readonly string? _selfTestReportPath;
    private readonly string? _selfTestScreenSelector;
    private readonly Action<int>? _selfTestCompleted;

    private byte[] _plane0Buffer = [];
    private byte[] _plane1Buffer = [];
    private byte[] _plane2Buffer = [];

    private SandboxPattern _currentPattern = SandboxPattern.Smpte;
    private PixelFormat _currentFormat = PixelFormat.Yuv420P;
    private ColorMatrix _currentMatrix = ColorMatrix.Bt709;
    private ColorRange _currentRange = ColorRange.Limited;
    // 显式指定的描述符原色；为 null 时取描述符模板的原色，模板也为 null 时按色彩矩阵推导（界面只提供矩阵，推导规则见 CreateDescriptor）。
    private ColorPrimaries? _currentDescriptorPrimaries;
    // 显式指定的描述符模板；非空时提交帧的传输函数与 HDR 元数据取自它（见 CreateDescriptor），为 null 时按图案取推荐描述符。
    private VideoFrameDescriptor? _currentDescriptorTemplate;
    private ScalingFilter _currentFilter = ScalingFilter.CatmullRom;
    private float _currentPeakNits = SandboxHdrOptions.Default.PeakNits;
    private float _currentTargetNits = SandboxHdrOptions.Default.TargetNits;
    private TransferFunction _currentTargetTransfer = SandboxHdrOptions.Default.TargetTransfer;
    private bool _currentToneMappingEnabled = SandboxHdrOptions.Default.ToneMappingEnabled;
    private bool _currentOverridePeakNits = SandboxHdrOptions.Default.OverridePeakNits;
    private bool _currentDebandEnabled = SandboxQualityOptions.Default.DebandEnabled;
    private int _currentDebandIterations = SandboxQualityOptions.Default.DebandIterations;
    private float _currentDebandThreshold = SandboxQualityOptions.Default.DebandThreshold;
    private float _currentDebandRange = SandboxQualityOptions.Default.DebandRange;
    private bool _currentDitherEnabled = SandboxQualityOptions.Default.DitherEnabled;
    private VideoFrameDescriptor _lastSubmittedDescriptor;

    private SelfTestRunner? _selfTestRunner;
    private MpvHookShader? _loadedHookShader;
    private string? _hookLoadError;
    private string? _startupError;
    private string? _presentationModeNote;
    private bool _suppressUiEvents;
    private bool _reattachPending;
    private ClosePhase _closePhase;
    private Task? _closeDrain;
    private string? _closeFailure;
    private bool? _closeDrainInitiallyPending;
    private bool _closeDrainDelayed;
    private bool _closed;

    private bool CloseStarted => _closePhase != ClosePhase.Open;

    /// <summary>
    ///     <para>以常规交互模式初始化沙盒主窗口。</para>
    ///     <para>Initializes the sandbox main window in normal interactive mode.</para>
    /// </summary>
    public MainWindow()
        : this(null, null, null)
    {
    }

    /// <summary>
    ///     <para>初始化窗口组件、渲染后端、首帧测试图与诊断定时器；指定自检报告路径时自动进入端到端自检模式，并可指定目标屏。</para>
    ///     <para>Initializes window components, the render backend, the initial test frame, and the diagnostics timer; enters automated end-to-end self-test mode when a report path is provided, optionally targeting a selected display.</para>
    /// </summary>
    /// <param name="selfTestReportPath">
    ///     <para>可选的自动化验收报告输出路径；为 <see langword="null" /> 或空白时保持常规交互模式。</para>
    ///     <para>Optional output path for the automated self-test report; stays in normal interactive mode when <see langword="null" /> or whitespace.</para>
    /// </param>
    /// <param name="selfTestScreenSelector">
    ///     <para>可选的自检目标屏选择器（<c>primary</c> 或像素尺寸 <c>WxH</c>）；仅在给出报告路径时生效，无法唯一匹配时中止启动并置 <see cref="SelfTestStartupAborted" />。</para>
    ///     <para>Optional self-test target display selector (<c>primary</c> or a pixel size <c>WxH</c>); only takes effect when a report path is given, and aborts startup with <see cref="SelfTestStartupAborted" /> set when no unique match exists.</para>
    /// </param>
    /// <param name="selfTestCompleted">
    ///     <para>自检完成时的退出码回调（<c>0</c> 表示全部通过，<c>1</c> 表示存在失败项）。</para>
    ///     <para>Exit-code callback invoked when the self-test completes (<c>0</c> when all checks pass, <c>1</c> when any check fails).</para>
    /// </param>
    internal MainWindow(string? selfTestReportPath, string? selfTestScreenSelector, Action<int>? selfTestCompleted)
    {
        _selfTestReportPath     = string.IsNullOrWhiteSpace(selfTestReportPath) ? null : selfTestReportPath;
        _selfTestScreenSelector = selfTestScreenSelector;
        _selfTestCompleted      = selfTestCompleted;

        if (_selfTestReportPath is not null)
        {
            Topmost               = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _suppressUiEvents = true;
        InitializeComponent();
        _suppressUiEvents = false;

        _videoHost              = VideoView.Parent as Panel;
        _diagnosticsTickHandler = OnDiagnosticsTick;
        _reattachTickHandler    = OnReattachTick;

        _diagnosticsTimer       = new DispatcherTimer(DispatcherPriority.Background) { Interval = DiagnosticsInterval };
        _diagnosticsTimer.Tick += _diagnosticsTickHandler;

        _reattachTimer       = new DispatcherTimer(DispatcherPriority.Normal) { Interval = ReattachDelay };
        _reattachTimer.Tick += _reattachTickHandler;

        if (_selfTestReportPath is not null)
        {
            Screen? startupScreen = null;
            if (selfTestScreenSelector is not null &&
                !SelfTestRunner.TrySelectScreen(Screens, selfTestScreenSelector, out startupScreen, out string failure))
            {
                // 选屏失败不展示窗口：写入失败报告并回调失败码后直接返回，跳过引擎初始化、定时器启动与事件订阅，由 App 决定不指派主窗口。
                SelfTestRunner.WriteScreenSelectionFailure(_selfTestReportPath, failure);
                _engine.Dispose();
                _selfTestCompleted?.Invoke(1);
                SelfTestStartupAborted = true;
                return;
            }

            // 非主屏必须在 Show 之前定位：窗口尚未布局，按 XAML 尺寸与目标屏 Scaling 估算物理尺寸后在工作区内居中，首帧即落在目标屏而不在主屏闪现。
            if (startupScreen is { IsPrimary: false })
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position               = CenterInWorkingArea(startupScreen);
            }
        }

        try
        {
            _engine.Initialize();
            _engine.RenderOptions = BuildRenderOptions();
            SubmitCurrentTestFrame();
        }
        catch (Exception exception)
        {
            _startupError = exception.GetType().Name + ": " + exception.Message;
            Debug.WriteLine($"[Sandbox] Vulkan 后端初始化失败: {_startupError}");
        }

        VideoView.Engine = _engine;
        ApplyStartupHook();
        UpdateDiagnostics();

        _diagnosticsTimer.Start();
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += OnClosed;
    }

    /// <summary>
    ///     <para>获取当前主窗口持有的 Vulkan 渲染后端实例。</para>
    ///     <para>Gets the Vulkan render backend instance owned by the main window.</para>
    /// </summary>
    internal VulkanRenderEngine Engine => _engine;

    /// <summary>
    ///     <para>获取启动阶段初始化 Vulkan 后端失败时记录的错误信息；初始化成功时为 <see langword="null" />。</para>
    ///     <para>Gets the error message recorded if Vulkan backend initialization failed at startup, or <see langword="null" /> when initialization succeeded.</para>
    /// </summary>
    internal string? StartupError => _startupError;

    /// <summary>
    ///     <para>获取最近一次提交给渲染后端的帧描述符；尚未提交过帧时为宽高为 0 的默认描述符。</para>
    ///     <para>Gets the frame descriptor most recently submitted to the render backend, or a default descriptor with zero width and height before any frame has been submitted.</para>
    /// </summary>
    internal VideoFrameDescriptor LastSubmittedDescriptor => _lastSubmittedDescriptor;

    /// <summary>
    ///     <para>获取自检选屏失败导致的启动中止状态；为 <see langword="true" /> 时窗口保持未激活（引擎未初始化、定时器未启动）且不得展示，应用应直接以失败码退出。</para>
    ///     <para>Gets whether startup was aborted because self-test screen selection failed; when <see langword="true" />, the window stays inactive (engine uninitialized, timers stopped), must not be shown, and the application should exit with the failure code.</para>
    /// </summary>
    internal bool SelfTestStartupAborted { get; private set; }

    /// <summary>
    ///     <para>获取视频呈现控件当前是否已挂载在宿主视觉树中。</para>
    ///     <para>Gets whether the video presentation control is currently attached to the host visual tree.</para>
    /// </summary>
    internal bool IsSurfaceAttached => _videoHost is not null && ReferenceEquals(VideoView.Parent, _videoHost);

    /// <summary>
    ///     <para>尝试获取直出子窗口客户区在物理屏幕坐标中的矩形。</para>
    ///     <para>Attempts to get the direct child window's client rectangle in physical screen coordinates.</para>
    /// </summary>
    internal bool TryGetDirectVideoScreenRect(out PixelRect rect) => ScreenCapture.TryGetClientScreenRect(VideoView.DirectSurfaceHwnd, out rect);

    /// <summary>
    ///     <para>获取视频呈现控件在稳态阶段已统计的连续渲染帧数。</para>
    ///     <para>Gets the number of consecutive rendered frames measured during steady state by the video view.</para>
    /// </summary>
    internal int SteadyStateFrames => VideoView.SteadyStateFrames;

    /// <summary>
    ///     <para>获取稳态阶段观测到的单帧渲染热路径最大托管分配字节数。</para>
    ///     <para>Gets the maximum managed allocation in bytes observed on the render hot path per frame during steady state.</para>
    /// </summary>
    internal long MaxAllocatedBytesSteadyState => VideoView.MaxAllocatedBytesSteadyState;

    /// <summary>
    ///     <para>获取最近一帧渲染热路径产生的托管分配字节数。</para>
    ///     <para>Gets the managed allocation in bytes produced on the render hot path during the most recent frame.</para>
    /// </summary>
    internal long AllocatedBytesLastFrame => VideoView.AllocatedBytesLastFrame;

    /// <summary>
    ///     <para>以编程方式切换测试图、像素格式、色彩矩阵、采样范围、缩放滤镜与 10-bit 强制回退开关，HDR 调优项恢复默认，并同步更新界面控件与渲染后端。</para>
    ///     <para>Programmatically applies the test pattern, pixel format, color matrix, color range, scaling filter, and 10-bit forced fallback toggle, restores default HDR tuning values, and updates both UI controls and the render backend.</para>
    /// </summary>
    /// <param name="pattern">
    ///     <para>目标合成测试图类型。</para>
    ///     <para>Target synthetic test pattern kind.</para>
    /// </param>
    /// <param name="format">
    ///     <para>目标 YUV 像素格式。</para>
    ///     <para>Target YUV pixel format.</para>
    /// </param>
    /// <param name="matrix">
    ///     <para>目标 YUV 转 RGB 色彩矩阵。</para>
    ///     <para>Target YUV-to-RGB color matrix.</para>
    /// </param>
    /// <param name="range">
    ///     <para>目标量化范围（Limited 或 Full）。</para>
    ///     <para>Target quantization range (Limited or Full).</para>
    /// </param>
    /// <param name="filter">
    ///     <para>目标缩放滤波算法。</para>
    ///     <para>Target scaling filter.</para>
    /// </param>
    /// <param name="forcePacked10BitFallback">
    ///     <para>是否强制 10-bit 格式走 <c>R8G8_UNORM</c> 打包回退上传路径。</para>
    ///     <para>Whether to force 10-bit formats onto the packed <c>R8G8_UNORM</c> fallback upload path.</para>
    /// </param>
    internal void ApplyConfiguration(
        SandboxPattern pattern,
        PixelFormat format,
        ColorMatrix matrix,
        ColorRange range,
        ScalingFilter filter,
        bool forcePacked10BitFallback) =>
        ApplyConfiguration(pattern, format, matrix, range, filter, forcePacked10BitFallback, SandboxHdrOptions.Default);

    /// <summary>
    ///     <para>以编程方式切换测试图、像素格式、色彩矩阵、采样范围、缩放滤镜、10-bit 强制回退开关与 HDR 调优项，并可选地更新 Deband / 蓝噪声抖动调优项与描述符模板，随后同步界面控件与渲染后端。</para>
    ///     <para>Programmatically applies the test pattern, pixel format, color matrix, color range, scaling filter, 10-bit forced fallback toggle, and HDR tuning values, optionally updates the Deband / blue-noise dithering tuning values and the descriptor template, and then updates both UI controls and the render backend.</para>
    /// </summary>
    /// <remarks>
    ///     <para>HDR 与 Deband / 蓝噪声抖动调优项只进入渲染选项；仅当测试图、像素格式、色彩矩阵、采样范围、描述符原色或描述符模板变化时才重新生成并上传测试帧。</para>
    ///     <para>HDR and Deband / blue-noise dithering tuning values only feed the render options; the test frame is regenerated and uploaded only when the pattern, pixel format, color matrix, color range, descriptor primaries, or descriptor template changes.</para>
    /// </remarks>
    /// <param name="pattern">
    ///     <para>目标合成测试图类型。</para>
    ///     <para>Target synthetic test pattern kind.</para>
    /// </param>
    /// <param name="format">
    ///     <para>目标 YUV 像素格式。</para>
    ///     <para>Target YUV pixel format.</para>
    /// </param>
    /// <param name="matrix">
    ///     <para>目标 YUV 转 RGB 色彩矩阵。</para>
    ///     <para>Target YUV-to-RGB color matrix.</para>
    /// </param>
    /// <param name="range">
    ///     <para>目标量化范围（Limited 或 Full）。</para>
    ///     <para>Target quantization range (Limited or Full).</para>
    /// </param>
    /// <param name="filter">
    ///     <para>目标缩放滤波算法。</para>
    ///     <para>Target scaling filter.</para>
    /// </param>
    /// <param name="forcePacked10BitFallback">
    ///     <para>是否强制 10-bit 格式走 <c>R8G8_UNORM</c> 打包回退上传路径。</para>
    ///     <para>Whether to force 10-bit formats onto the packed <c>R8G8_UNORM</c> fallback upload path.</para>
    /// </param>
    /// <param name="hdrOptions">
    ///     <para>目标 HDR 调优取值。</para>
    ///     <para>Target HDR tuning values.</para>
    /// </param>
    /// <param name="descriptorPrimaries">
    ///     <para>可选：提交帧的描述符所声明的三原色色域；为 <see langword="null" /> 时依次取 <paramref name="descriptorTemplate" /> 的原色、再按 <paramref name="matrix" /> 的常规搭配推导。</para>
    ///     <para>Optional: the color primaries declared by the submitted frame descriptor; when <see langword="null" />, the primaries of <paramref name="descriptorTemplate" /> are used if it is given, and otherwise they are derived from the conventional pairing of <paramref name="matrix" />.</para>
    /// </param>
    /// <param name="qualityOptions">
    ///     <para>可选：Deband 与蓝噪声抖动的调优取值；为 <see langword="null" /> 时这组字段保持现值，对应的界面控件也不改动。</para>
    ///     <para>Optional: the Deband and blue-noise dithering tuning values; when <see langword="null" />, these fields keep their current values and the corresponding controls are left untouched.</para>
    /// </param>
    /// <param name="descriptorTemplate">
    ///     <para>可选：提交帧描述符的模板，只借用其传输函数、HDR 静态元数据与原色回退值；宽高、像素格式、矩阵与范围仍由其余参数决定。为 <see langword="null" /> 时清除已有模板，传输函数与 HDR 元数据按图案取推荐描述符。</para>
    ///     <para>Optional: the template for the submitted frame descriptor; only its transfer function, static HDR metadata, and fallback primaries are borrowed, while the size, pixel format, matrix, and range still come from the other parameters. When <see langword="null" />, any existing template is cleared and the transfer function and HDR metadata are taken from the recommended descriptor of the pattern.</para>
    /// </param>
    internal void ApplyConfiguration(
        SandboxPattern pattern,
        PixelFormat format,
        ColorMatrix matrix,
        ColorRange range,
        ScalingFilter filter,
        bool forcePacked10BitFallback,
        SandboxHdrOptions hdrOptions,
        ColorPrimaries? descriptorPrimaries = null,
        SandboxQualityOptions? qualityOptions = null,
        VideoFrameDescriptor? descriptorTemplate = null)
    {
        bool frameChanged =
            _currentPattern != pattern ||
            _currentFormat != format ||
            _currentMatrix != matrix ||
            _currentRange != range ||
            _currentDescriptorPrimaries != descriptorPrimaries ||
            _currentDescriptorTemplate != descriptorTemplate;

        _currentPattern             = pattern;
        _currentFormat              = format;
        _currentMatrix              = matrix;
        _currentRange               = range;
        _currentDescriptorPrimaries = descriptorPrimaries;
        _currentDescriptorTemplate  = descriptorTemplate;
        _currentFilter              = filter;

        _currentPeakNits           = hdrOptions.PeakNits;
        _currentTargetNits         = hdrOptions.TargetNits;
        _currentTargetTransfer     = hdrOptions.TargetTransfer;
        _currentToneMappingEnabled = hdrOptions.ToneMappingEnabled;
        _currentOverridePeakNits   = hdrOptions.OverridePeakNits;

        _suppressUiEvents = true;
        try
        {
            PatternComboBox.SelectedIndex   = (int)pattern;
            FormatComboBox.SelectedIndex    = (int)format;
            MatrixComboBox.SelectedIndex    = (int)matrix;
            RangeComboBox.SelectedIndex     = (int)range;
            FilterComboBox.SelectedIndex    = filter == ScalingFilter.CatmullRom ? 0 : 1;
            ForceFallbackCheckBox.IsChecked = forcePacked10BitFallback;

            PeakNitsSlider.Value                 = PeakNitsToSlider(hdrOptions.PeakNits);
            PeakNitsValueText.Text               = FormatPeakNits(hdrOptions.PeakNits);
            OverridePeakCheckBox.IsChecked       = hdrOptions.OverridePeakNits;
            TargetNitsComboBox.SelectedIndex     = ToTargetNitsIndex(hdrOptions.TargetNits);
            TargetTransferComboBox.SelectedIndex = hdrOptions.TargetTransfer == TransferFunction.Bt1886 ? 1 : 0;
            ToneMappingCheckBox.IsChecked        = hdrOptions.ToneMappingEnabled;

            // 未给出画质调优项时保持字段与控件的现值。
            if (qualityOptions is { } quality)
                WriteQualityState(quality);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        if (_engine.IsInitialized)
        {
            _engine.RenderOptions            = BuildRenderOptions();
            _engine.ForcePacked10BitFallback = forcePacked10BitFallback;

            if (frameChanged)
                SubmitCurrentTestFrame();
        }

        UpdateDiagnostics();
    }

    /// <summary>
    ///     <para>不重新提交帧，仅更新 Deband 与蓝噪声抖动的调优状态：写入字段、同步界面的 5 个画质控件，并把新的渲染选项下发给已初始化的后端；窗口与当前测试图保持不变。</para>
    ///     <para>Updates the Deband and blue-noise dithering tuning state without resubmitting the frame: writes the fields, synchronizes the five quality controls, and pushes the new render options to an initialized backend; the window and the current test pattern stay unchanged.</para>
    /// </summary>
    /// <remarks>
    ///     <para>渲染选项先按传入取值构造并校验，成功后才改动字段与控件；取值非法时抛出异常，窗口保持调用前的状态而不留下半套更新。</para>
    ///     <para>The render options are built and validated from the given values first, and the fields and controls change only after that succeeds; invalid values throw and leave the window in its pre-call state instead of a half-applied update.</para>
    /// </remarks>
    /// <param name="options">
    ///     <para>目标 Deband 与蓝噪声抖动调优取值。</para>
    ///     <para>Target Deband and blue-noise dithering tuning values.</para>
    /// </param>
    /// <exception cref="ObjectDisposedException">
    ///     <para>窗口已关闭。</para>
    ///     <para>The window has been closed.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="options" /> 未通过 <see cref="VideoRenderOptions.Validate" />：迭代轮数不在 <c>[1, 4]</c>，或阈值、半径不是有限值或超出各自允许范围。</para>
    ///     <para><paramref name="options" /> fails <see cref="VideoRenderOptions.Validate" />: the iteration count is outside <c>[1, 4]</c>, or the threshold or range is non-finite or outside its allowed range.</para>
    /// </exception>
    internal void ApplyQualityOptions(SandboxQualityOptions options)
    {
        ObjectDisposedException.ThrowIf(_closed, this);

        // 先按候选值构造并校验渲染选项：非法值在改动任何字段与控件之前抛出；校验通过后下发的就是这个实例，字段、控件与后端取值保持一致。
        VideoRenderOptions renderOptions = BuildRenderOptions() with
        {
            DebandEnabled    = options.DebandEnabled,
            DebandIterations = options.DebandIterations,
            DebandThreshold  = options.DebandThreshold,
            DebandRange      = options.DebandRange,
            DitherEnabled    = options.DitherEnabled,
        };
        renderOptions.Validate();

        _suppressUiEvents = true;
        try
        {
            WriteQualityState(options);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        if (_engine.IsInitialized)
            _engine.RenderOptions = renderOptions;

        UpdateDiagnostics();
    }

    /// <summary>
    ///     <para>暂停或恢复视频控件的自动帧推进，供自动化自检执行单步奇偶帧验证。</para>
    ///     <para>Pauses or resumes automatic frame advancement on the video control for single-step odd/even frame verification in self-tests.</para>
    /// </summary>
    internal void SetRenderPaused(bool paused) => VideoView.SetRenderPaused(paused);

    /// <summary>
    ///     <para>同步推进一帧视频渲染，用于自动化自检在暂停自动渲染后精确步进单个 Swapchain 帧。</para>
    ///     <para>Synchronously renders one video frame while automatic scheduling is paused to step a single swapchain frame during self-tests.</para>
    /// </summary>
    internal void RenderSingleFrame() => VideoView.RenderSingleFrame();

    /// <summary>
    ///     <para>获取视频呈现控件当前使用的呈现模式。</para>
    ///     <para>Gets the presentation mode currently used by the video view.</para>
    /// </summary>
    internal VideoPresentationMode CurrentPresentationMode => VideoView.PresentationMode;

    /// <summary>
    ///     <para>切换视频呈现模式：共享合成模式下不给原生子窗口留任何位置，切回直出时保证叠层仍在视觉树最上层；相同模式重复调用为幂等操作。</para>
    ///     <para>Switches the presentation mode: shared composition leaves no room for a native child window, and switching back to direct keeps the overlay as the topmost visual; repeated calls with the same mode are idempotent.</para>
    /// </summary>
    /// <param name="mode">
    ///     <para>目标呈现模式。</para>
    ///     <para>Target presentation mode.</para>
    /// </param>
    internal void ApplyPresentationMode(VideoPresentationMode mode)
    {
        if (_closed) return;

        // 能力不足时只记录原因并保持当前模式：切到不支持的共享路径会让宿主进入不可恢复的停止态。
        if (mode == VideoPresentationMode.SharedComposition &&
            !_engine.IsSharedTextureSupported(SharedTextureHandleKind.D3D11NtHandle, SharedTextureSyncKind.Win32KeyedMutex))
        {
            _presentationModeNote = "shared composition unsupported: device lacks D3D11 NT handle + KeyedMutex (D3D11NtHandle/Win32KeyedMutex)";
            SyncPresentationModeSelection();
            UpdateDiagnostics();
            return;
        }

        _presentationModeNote = null;
        VideoView.PresentationMode = mode;
        RaiseOverlayToTop();

        // 自检会直接调用本方法：把下拉框同步到实际生效模式，避免界面与实际呈现模式不一致。
        SyncPresentationModeSelection();
        UpdateDiagnostics();
    }

    private void SyncPresentationModeSelection()
    {
        _suppressUiEvents = true;
        try
        {
            PresentationModeComboBox.SelectedIndex = VideoView.PresentationMode == VideoPresentationMode.SharedComposition ? 1 : 0;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    /// <summary>
    ///     <para>设置叠层控制栏与 OSD 的整体显隐，并同步勾选状态。</para>
    ///     <para>Sets whether the overlay control bar and OSD are shown and synchronizes the check state.</para>
    /// </summary>
    /// <param name="visible">
    ///     <para>为 <see langword="true" /> 时显示控制栏与 OSD。</para>
    ///     <para><see langword="true" /> shows the control bar and OSD.</para>
    /// </param>
    internal void SetOverlayVisible(bool visible)
    {
        _suppressUiEvents = true;
        try
        {
            OverlayToggleCheckBox.IsChecked = visible;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        CompositionOverlay.SetOverlayVisible(visible);
    }

    /// <summary>
    ///     <para>启用或收起圆角裁剪场景，并同步勾选状态。</para>
    ///     <para>Enables or collapses the rounded clipping scenario and synchronizes the check state.</para>
    /// </summary>
    /// <param name="enabled">
    ///     <para>为 <see langword="true" /> 时显示圆角裁剪容器。</para>
    ///     <para><see langword="true" /> shows the rounded clip container.</para>
    /// </param>
    internal void SetClipScenario(bool enabled)
    {
        _suppressUiEvents = true;
        try
        {
            ClipScenarioCheckBox.IsChecked = enabled;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        CompositionOverlay.SetClipScenarioEnabled(enabled);
    }

    /// <summary>
    ///     <para>设置叠层进度条百分比。</para>
    ///     <para>Sets the overlay progress percentage.</para>
    /// </summary>
    /// <param name="percent">
    ///     <para>进度条百分比，允许范围 <c>[0, 100]</c>。</para>
    ///     <para>Progress percentage within <c>[0, 100]</c>.</para>
    /// </param>
    internal void SetProgress(double percent) => CompositionOverlay.SetProgressValue(percent);

    /// <summary>
    ///     <para>确定性推进叠层动画；不依赖真实时间，供自动化自检复现同一组位置。</para>
    ///     <para>Advances the overlay animation deterministically without wall-clock time so self-tests reproduce the same positions.</para>
    /// </summary>
    /// <param name="seconds">
    ///     <para>推进的秒数。</para>
    ///     <para>Seconds to advance.</para>
    /// </param>
    internal void AdvanceOverlay(double seconds) => CompositionOverlay.AdvanceOverlay(seconds);

    /// <summary>
    ///     <para>获取最近一次共享合成失败的可读描述；没有失败时为 <see langword="null" />。</para>
    ///     <para>Gets a readable description of the latest shared composition failure, or <see langword="null" /> when none occurred.</para>
    /// </summary>
    internal string? CompositionError => VideoView.LastPresentationError;

    /// <summary>
    ///     <para>获取共享合成视觉层当前是否已成功挂载。</para>
    ///     <para>Gets whether the shared composition visual layer is currently attached.</para>
    /// </summary>
    internal bool IsSharedCompositionActive => VideoView.IsCompositionAttached;

    /// <summary>
    ///     <para>获取已成功交付给合成器的共享帧数量。</para>
    ///     <para>Gets the number of shared frames successfully delivered to the compositor.</para>
    /// </summary>
    internal long SharedFramesDelivered => VideoView.SharedFramesDelivered;

    /// <summary>
    ///     <para>获取合成提交路径累计分配的字节数；仅用于诊断，不参与引擎零分配考核。</para>
    ///     <para>Gets the cumulative bytes allocated by the shared submission path; diagnostics only and never part of the engine zero-allocation budget.</para>
    /// </summary>
    internal long SharedUpdateAllocations => VideoView.SharedUpdateAllocations;

    /// <summary>
    ///     <para>获取合成器当前导入的共享纹理槽位数量。</para>
    ///     <para>Gets the number of shared texture slots currently imported into the compositor.</para>
    /// </summary>
    internal int SharedSlotCount => VideoView.SharedSlotCount;

    /// <summary>
    ///     <para>按当前布局和 DPI 计算视频控件的物理像素尺寸。</para>
    ///     <para>Computes the video view's physical pixel extent from its current layout and DPI.</para>
    /// </summary>
    internal PixelSize VideoViewPixelExtent => new((int)Math.Round(VideoView.Bounds.Width * RenderScaling),
                                                   (int)Math.Round(VideoView.Bounds.Height * RenderScaling));

    /// <summary>
    ///     <para>尝试获取叠层控制栏在物理屏幕坐标系中的矩形，供自检在控制栏区域取样。</para>
    ///     <para>Attempts to obtain the overlay control bar rectangle in physical screen coordinates so self-tests can sample inside it.</para>
    /// </summary>
    /// <param name="topLeft">
    ///     <para>成功时返回控制栏左上角的物理屏幕像素坐标。</para>
    ///     <para>When successful, receives the physical screen coordinates of the control bar's top-left corner.</para>
    /// </param>
    /// <param name="width">
    ///     <para>成功时返回控制栏的物理像素宽度。</para>
    ///     <para>When successful, receives the control bar's physical pixel width.</para>
    /// </param>
    /// <param name="height">
    ///     <para>成功时返回控制栏的物理像素高度。</para>
    ///     <para>When successful, receives the control bar's physical pixel height.</para>
    /// </param>
    /// <returns>
    ///     <para>控制栏已布局且尺寸为正时返回 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the control bar is laid out with a positive size.</para>
    /// </returns>
    internal bool TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height) =>
        TryGetOverlayLocalRectOnScreen(CompositionOverlay.GetControlBarRectInLocal(), out topLeft, out width, out height);

    /// <summary>
    ///     <para>尝试获取圆角裁剪容器在物理屏幕坐标系中的矩形，供自检验证四角裁剪。</para>
    ///     <para>Attempts to obtain the rounded clip container rectangle in physical screen coordinates so self-tests can verify corner clipping.</para>
    /// </summary>
    /// <param name="topLeft">
    ///     <para>成功时返回裁剪容器左上角的物理屏幕像素坐标。</para>
    ///     <para>When successful, receives the physical screen coordinates of the clip container's top-left corner.</para>
    /// </param>
    /// <param name="width">
    ///     <para>成功时返回裁剪容器的物理像素宽度。</para>
    ///     <para>When successful, receives the clip container's physical pixel width.</para>
    /// </param>
    /// <param name="height">
    ///     <para>成功时返回裁剪容器的物理像素高度。</para>
    ///     <para>When successful, receives the clip container's physical pixel height.</para>
    /// </param>
    /// <returns>
    ///     <para>裁剪容器已显示且布局有效时返回 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the clip container is visible with a valid layout.</para>
    /// </returns>
    internal bool TryGetOverlayClipScreenRect(out PixelPoint topLeft, out int width, out int height) =>
        TryGetOverlayLocalRectOnScreen(CompositionOverlay.GetClipRectInLocal(), out topLeft, out width, out height);

    /// <summary>
    ///     <para>获取叠层圆角裁剪容器使用的逻辑圆角半径。</para>
    ///     <para>Gets the logical corner radius used by the overlay's rounded clip container.</para>
    /// </summary>
    internal double ClipCornerRadius => CompositionOverlay.ClipCornerRadius;

    // 叠层局部矩形换算到屏幕物理像素矩形：两个角各自经 PointToScreen 换算，DPI 缩放由 Avalonia 处理。
    private bool TryGetOverlayLocalRectOnScreen(Rect localRect, out PixelPoint topLeft, out int width, out int height)
    {
        topLeft = default;
        width   = 0;
        height  = 0;

        if (_closed || localRect.Width <= 0.0 || localRect.Height <= 0.0) return false;
        if (!IsVisible) return false;

        PixelPoint tl = CompositionOverlay.PointToScreen(localRect.TopLeft);
        PixelPoint br = CompositionOverlay.PointToScreen(localRect.BottomRight);
        int w = br.X - tl.X;
        int h = br.Y - tl.Y;
        if (w <= 0 || h <= 0) return false;

        topLeft = tl;
        width   = w;
        height  = h;
        return true;
    }

    /// <summary>
    ///     <para>获取当前已加载的外部 mpv 着色器；未加载或已清除时为 <see langword="null" />。</para>
    ///     <para>Gets the currently loaded external mpv shader, or <see langword="null" /> when none is loaded or after clearing.</para>
    /// </summary>
    internal MpvHookShader? LoadedHookShader => _loadedHookShader;

    /// <summary>
    ///     <para>获取最近一次加载或清除操作记录的错误文本；成功加载或清除后为 <see langword="null" />。</para>
    ///     <para>Gets the error text recorded by the most recent load or clear operation, or <see langword="null" /> after a successful load or clear.</para>
    /// </summary>
    internal string? HookLoadError => _hookLoadError;

    /// <summary>
    ///     <para>按磁盘路径加载并应用一个外部 mpv 着色器脚本；路径无效或解析失败时只记录错误文本，保持当前已加载脚本不变。</para>
    ///     <para>Loads and applies one external mpv shader script from a file path; an invalid path or a parse failure only records error text and keeps the currently loaded shader unchanged.</para>
    /// </summary>
    /// <param name="path">
    ///     <para>脚本文件路径；目录或不存在的路径按加载失败处理并给出明确错误文本。</para>
    ///     <para>Script file path; a directory or a missing path is treated as a load failure with explicit error text.</para>
    /// </param>
    /// <returns>
    ///     <para>脚本解析成功并已下发给引擎时返回 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the script parsed successfully and was applied to the engine.</para>
    /// </returns>
    internal bool LoadHookFile(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                _hookLoadError = $"路径是目录而不是脚本文件 / The path is a directory, not a shader file: {path}";
                UpdateDiagnostics();
                return false;
            }

            if (!File.Exists(path))
            {
                _hookLoadError = $"脚本文件不存在 / Shader file not found: {path}";
                UpdateDiagnostics();
                return false;
            }

            // 直接按字节解码 UTF-8，保留 BOM 供解析器剥离，源码摘要与文件原文保持一致。
            string source = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            return TryApplyHookSource(Path.GetFileName(path), source);
        }
        catch (Exception exception)
        {
            _hookLoadError = $"读取脚本失败 / Failed to read the shader: {exception.GetType().Name}: {exception.Message}";
            UpdateDiagnostics();
            return false;
        }
    }

    /// <summary>
    ///     <para>清除当前已加载的外部 mpv 着色器并恢复无外部 Pass 的直通管线。</para>
    ///     <para>Clears the currently loaded external mpv shader and restores the pass-through pipeline without external passes.</para>
    /// </summary>
    internal void ClearHookShaders()
    {
        _loadedHookShader = null;
        _hookLoadError    = null;
        VideoView.SetHookShaders(Array.Empty<MpvHookShader>());
        UpdateDiagnostics();
    }

    // 解析失败只更新错误文本，已加载脚本与引擎快照都保持调用前状态，避免半途切换。
    private bool TryApplyHookSource(string name, string source)
    {
        MpvHookShader shader;
        try
        {
            shader = MpvHookParser.Parse(name, source);
        }
        catch (Exception exception)
        {
            _hookLoadError = $"解析失败 / Parse failed ({name}): {exception.Message}";
            UpdateDiagnostics();
            return false;
        }

        _loadedHookShader = shader;
        _hookLoadError    = null;
        VideoView.SetHookShaders([shader]);
        UpdateDiagnostics();
        return true;
    }

    // 启动参数只在构造期处理一次：参数错误或文件无效都以状态文本展示，不阻止窗口启动。
    private void ApplyStartupHook()
    {
        if (Program.HookArgumentError is not null)
        {
            _hookLoadError = Program.HookArgumentError;
            return;
        }

        string? path = Program.HookPath;
        if (path is not null) LoadHookFile(path);
    }

    private async void OnLoadHookClick(object? sender, RoutedEventArgs e)
    {
        if (CloseStarted || _closed) return;

        try
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title           = "选择 mpv 着色器脚本 / Select an mpv hook shader",
                AllowMultiple   = false,
                FileTypeFilter  = [HookFileType, AllFilesFileType],
            });

            if (files.Count == 0 || CloseStarted || _closed) return;

            IStorageFile file = files[0];
            await using Stream stream = await file.OpenReadAsync();
            using MemoryStream buffer = new();
            await stream.CopyToAsync(buffer);
            if (CloseStarted || _closed) return;

            TryApplyHookSource(file.Name, Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (Exception exception)
        {
            if (CloseStarted || _closed) return;

            _hookLoadError = $"打开脚本失败 / Failed to open the shader: {exception.GetType().Name}: {exception.Message}";
            UpdateDiagnostics();
        }
    }

    private void OnClearHookClick(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;

        ClearHookShaders();
    }

    /// <summary>
    ///     <para>以当前暗场渐变测试图为基础，在右下角指定源像素区域写入亮/暗亮度标记并重新提交，供自检从截屏像素中直接确认捕获到了奇偶两帧。</para>
    ///     <para>Resubmits the current dark gradient test chart with a bright or dark luma marker stamped in the bottom-right corner so self-tests can confirm directly from screenshot pixels that both odd and even frames were captured.</para>
    /// </summary>
    /// <param name="markerSize">
    ///     <para>右下角正方形标记的源像素边长（必须为正偶数）。</para>
    ///     <para>Side length of the square bottom-right marker in source pixels (must be a positive even integer).</para>
    /// </param>
    /// <param name="brightMarker">
    ///     <para>为 <see langword="true" /> 写入 10-bit Limited 白峰值（940），为 <see langword="false" /> 写入黑电平（64）。</para>
    ///     <para><see langword="true" /> writes the 10-bit limited-range white peak (940); <see langword="false" /> writes the black level (64).</para>
    /// </param>
    internal void SubmitDarkGradientParityMarker(int markerSize, bool brightMarker)
    {
        ObjectDisposedException.ThrowIf(_closed, this);

        VideoFrameDescriptor descriptor =
            CreateDescriptor(_currentPattern, _currentFormat, _currentMatrix, _currentRange, _currentDescriptorPrimaries, _currentDescriptorTemplate);

        int rowBytes0 = descriptor.GetPlaneRowBytes(0);
        int height0   = descriptor.GetPlaneHeight(0);
        int stride0   = ComputePaddedStride(rowBytes0);
        int size0     = checked(stride0 * height0);
        EnsureBuffer(ref _plane0Buffer, size0);
        Span<byte> span0 = _plane0Buffer.AsSpan(0, size0);
        FillTrailingPadding(span0, rowBytes0, stride0, height0);

        int rowBytes1 = descriptor.GetPlaneRowBytes(1);
        int height1   = descriptor.GetPlaneHeight(1);
        int stride1   = ComputePaddedStride(rowBytes1);
        int size1     = checked(stride1 * height1);
        EnsureBuffer(ref _plane1Buffer, size1);
        Span<byte> span1 = _plane1Buffer.AsSpan(0, size1);
        FillTrailingPadding(span1, rowBytes1, stride1, height1);

        int rowBytes2 = descriptor.GetPlaneRowBytes(2);
        int height2   = descriptor.GetPlaneHeight(2);
        int stride2   = ComputePaddedStride(rowBytes2);
        int size2     = checked(stride2 * height2);
        EnsureBuffer(ref _plane2Buffer, size2);
        Span<byte> span2 = _plane2Buffer.AsSpan(0, size2);
        FillTrailingPadding(span2, rowBytes2, stride2, height2);

        SyntheticTestBench.GenerateDarkGradientChart(descriptor, span0, stride0, span1, stride1, span2, stride2);

        // 仅在右下角 markerSize × markerSize 源像素写入 10-bit Limited 白/黑标记，其余全部像素与原暗场图逐位一致。
        int startX = descriptor.Width - markerSize;
        int startY = descriptor.Height - markerSize;
        ushort lumaCode = brightMarker ? (ushort)940 : (ushort)64;
        for (int y = startY; y < descriptor.Height; y++)
        {
            int rowOffset = y * stride0;
            for (int x = startX; x < descriptor.Width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(span0.Slice(rowOffset + x * 2, 2), lumaCode);
        }

        VideoFrameData frame = new(
            descriptor,
            new VideoFramePlane(span0, stride0),
            new VideoFramePlane(span1, stride1),
            new VideoFramePlane(span2, stride2));

        _engine.SubmitFrame(frame);
        _lastSubmittedDescriptor = descriptor;
    }

    /// <summary>
    ///     <para>按当前选中测试图与参数重新提交无标记的原始合成帧。</para>
    ///     <para>Resubmits a clean unmarked synthetic frame for the currently selected pattern and parameters.</para>
    /// </summary>
    internal void ResubmitCurrentCleanFrame()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        SubmitCurrentTestFrame();
    }

    // 把 5 个画质调优值同时写入字段并同步到控件，保证 ApplyConfiguration 与 ApplyQualityOptions 两条更新路径得到完全相同的状态。
    // 调用方须已置 _suppressUiEvents，否则控件事件会再次触发下发。文本显示字段的真实取值；滑块位置超出刻度范围时由控件自行夹取。
    private void WriteQualityState(SandboxQualityOptions options)
    {
        _currentDebandEnabled    = options.DebandEnabled;
        _currentDebandIterations = options.DebandIterations;
        _currentDebandThreshold  = options.DebandThreshold;
        _currentDebandRange      = options.DebandRange;
        _currentDitherEnabled    = options.DitherEnabled;

        DebandCheckBox.IsChecked               = options.DebandEnabled;
        DebandThresholdSlider.Value            = options.DebandThreshold;
        DebandThresholdText.Text               = FormatDebandThreshold(options.DebandThreshold);
        DebandRangeSlider.Value                = options.DebandRange;
        DebandRangeText.Text                   = FormatDebandRange(options.DebandRange) + " px";
        // 迭代轮数夹到下拉项范围，越界取值不会把非法索引写进控件；取值本身是否合法仍由渲染选项校验。
        DebandIterationsComboBox.SelectedIndex = Math.Clamp(options.DebandIterations, 1, 4) - 1;
        DitherCheckBox.IsChecked               = options.DitherEnabled;
    }

    /// <summary>
    ///     <para>按指定编码范围生成 SMPTE 测试帧，但以另一量化范围描述符提交给后端，用于验证范围参数是否真实生效。</para>
    ///     <para>Generates an SMPTE test frame encoded in one color range and submits it with another descriptor range to verify that color-range handling takes effect.</para>
    /// </summary>
    /// <param name="encodeRange">
    ///     <para>生成像素数据时实际使用的量化范围。</para>
    ///     <para>Quantization range used when generating the pixel data.</para>
    /// </param>
    /// <param name="descriptorRange">
    ///     <para>随帧提交给渲染后端的描述符量化范围。</para>
    ///     <para>Quantization range reported in the frame descriptor submitted to the render backend.</para>
    /// </param>
    internal void SubmitSmpteRangeMismatchFrame(ColorRange encodeRange, ColorRange descriptorRange)
    {
        if (!_engine.IsInitialized) return;

        VideoFrameDescriptor encodeDescriptor = CreateDescriptor(
            SandboxPattern.Smpte,
            PixelFormat.Yuv420P,
            ColorMatrix.Bt709,
            encodeRange);

        VideoFrameDescriptor submitDescriptor = encodeDescriptor with { ColorRange = descriptorRange };
        GenerateAndSubmitFrame(SandboxPattern.Smpte, encodeDescriptor, submitDescriptor);
        UpdateDiagnostics();
    }

    /// <summary>
    ///     <para>立即将视频呈现控件从宿主视觉树移除，触发原生子窗口销毁与呈现表面分离。</para>
    ///     <para>Immediately removes the video view from the host visual tree, triggering native child window destruction and surface detachment.</para>
    /// </summary>
    internal void DetachSurfaceNow()
    {
        if (_videoHost is null || _closed || !ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Remove(VideoView);
        SurfaceToggleButton.Content = "重新附着 / Reattach Surface";
    }

    /// <summary>
    ///     <para>释放主窗口的呈现表面，将引擎交给后续专项自检窗口。</para>
    ///     <para>Releases the main window surface so the following hook self-test window can use the engine.</para>
    /// </summary>
    internal void ReleaseSurfaceForHookSelfTest()
    {
        VideoView.SetRenderPaused(true);
        // 原生子窗口的销毁可能延后；断开引用以免它再分离新宿主的表面。
        VideoView.Engine = null;

        _engine.DetachSurface();
        DetachSurfaceNow();
    }

    /// <summary>
    ///     <para>从专项自检借用后恢复主窗口的测试帧，显示真实的共享合成窗口供关闭验收。</para>
    ///     <para>Restores the main window's test frame after the hook checks and shows it in shared composition for close verification.</para>
    /// </summary>
    internal void ShowSharedCompositionForCloseSelfTest()
    {
        VideoView.Engine = _engine;
        _engine.ForcePacked10BitFallback = ForceFallbackCheckBox.IsChecked == true;
        _engine.RenderOptions = BuildRenderOptions();
        VideoView.SetHookShaders(_loadedHookShader is { } shader ? [shader] : []);
        SubmitCurrentTestFrame();

        ApplyPresentationMode(VideoPresentationMode.SharedComposition);
        ReattachSurfaceNow();
        Show();
        VideoView.SetRenderPaused(false);
    }

    /// <summary>
    ///     <para>立即将视频呈现控件重新加入宿主视觉树，触发原生子窗口重建与呈现表面重新附着。</para>
    ///     <para>Immediately re-adds the video view to the host visual tree, triggering native child window recreation and surface reattachment.</para>
    /// </summary>
    internal void ReattachSurfaceNow()
    {
        if (_videoHost is null || _closed || ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Add(VideoView);
        RaiseOverlayToTop();
        SurfaceToggleButton.Content = "分离表面 / Detach Surface";
    }

    /// <summary>
    ///     <para>尝试获取视频呈现控件当前在物理屏幕坐标系中的左上角位置与像素宽高。</para>
    ///     <para>Attempts to obtain the current physical screen top-left position and pixel dimensions of the video view.</para>
    /// </summary>
    /// <param name="topLeft">
    ///     <para>成功时返回视频控件左上角的物理屏幕像素坐标。</para>
    ///     <para>When successful, receives the physical screen pixel coordinates of the video view's top-left corner.</para>
    /// </param>
    /// <param name="width">
    ///     <para>成功时返回视频控件的物理像素宽度。</para>
    ///     <para>When successful, receives the physical pixel width of the video view.</para>
    /// </param>
    /// <param name="height">
    ///     <para>成功时返回视频控件的物理像素高度。</para>
    ///     <para>When successful, receives the physical pixel height of the video view.</para>
    /// </param>
    /// <returns>
    ///     <para>控件已挂载且物理尺寸有效时返回 <see langword="true" />；否则返回 <see langword="false" />。</para>
    ///     <para><see langword="true" /> if the control is attached and has positive physical dimensions; otherwise, <see langword="false" />.</para>
    /// </returns>
    internal bool TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height)
    {
        topLeft = default;
        width   = 0;
        height  = 0;

        if (!IsSurfaceAttached || VideoView.Bounds.Width <= 0 || VideoView.Bounds.Height <= 0)
            return false;

        PixelPoint tl = VideoView.PointToScreen(new Point(0, 0));
        PixelPoint br = VideoView.PointToScreen(new Point(VideoView.Bounds.Width, VideoView.Bounds.Height));
        int w = br.X - tl.X;
        int h = br.Y - tl.Y;
        if (w <= 0 || h <= 0) return false;

        topLeft = tl;
        width   = w;
        height  = h;
        return true;
    }

    /// <summary>
    ///     <para>实测视频控件当前的物理宽高：不窄于 16/9 时把控件宽度固定为按高度扣除上下黑边后的 16/9 宽度并水平居中，供自检构造 Letterbox 几何。</para>
    ///     <para>Measures the current physical size of the video view and, when it is not narrower than 16:9, fixes the view width to the 16:9 width derived from the height minus the top and bottom bars and centers it horizontally, letting the self-test build a letterbox geometry.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         宽度必须显式赋值：<see cref="NativeControlHost" /> 没有参与测量的子级，期望尺寸恒为 0，
    ///         仅靠 <see cref="Layoutable.MaxWidth" /> 配合非 Stretch 对齐会把控件压成 0 宽。调用时先清除已有约束再测量；
    ///         约束保持到 <see cref="ResetVideoViewConstraint" /> 为止，仅供自检使用。
    ///     </para>
    ///     <para>
    ///         The width must be assigned explicitly: <see cref="NativeControlHost" /> has no measurable children and always reports a
    ///         zero desired size, so <see cref="Layoutable.MaxWidth" /> combined with a non-Stretch alignment collapses the view to zero width.
    ///         Any existing constraint is cleared before measuring; the constraint lasts until <see cref="ResetVideoViewConstraint" />
    ///         and is reserved for the self-test.
    ///     </para>
    /// </remarks>
    /// <param name="plan">
    ///     <para>返回本次的几何判定：自然布局的物理宽高与应施加的物理宽度（无需约束时为 <c>0</c>）。</para>
    ///     <para>Receives the geometry decision: the natural physical size and the physical width to apply (<c>0</c> when no constraint is needed).</para>
    /// </param>
    /// <returns>
    ///     <para>已施加宽度约束时返回 <see langword="true" />；已是上下黑边比例、控件尚无有效尺寸或约束后宽度非正时返回 <see langword="false" /> 且不改动布局。</para>
    ///     <para><see langword="true" /> when the width constraint was applied; <see langword="false" /> when the layout already has top and bottom bars, the view has no valid size, or the constrained width is not positive, leaving the layout unchanged.</para>
    /// </returns>
    internal bool TryApplyLetterboxWidthConstraint(out LetterboxConstraintPlan plan)
    {
        ResetVideoViewConstraint();

        plan = default;
        if (!TryGetVideoViewScreenRect(out _, out int width, out int height))
            return false;

        plan = PlanLetterboxConstraint(width, height);
        if (!plan.ShouldConstrain)
            return false;

        try
        {
            // 约束宽度以物理像素给出，换算成逻辑宽度后由布局向上取整回设备像素网格，实测宽度与约束意图逐一相等。
            VideoView.Width                = plan.ToLogicalWidth(RenderScaling > 0 ? RenderScaling : 1.0);
            VideoView.HorizontalAlignment = HorizontalAlignment.Center;
        }
        catch
        {
            // 赋值中途失败时不留下半套约束。
            ResetVideoViewConstraint();
            throw;
        }

        return true;
    }

    /// <summary>
    ///     <para>按 Letterbox 约束的意图做几何判定（纯函数）：自然布局不窄于 16:9 时，控件宽度取“高度扣除上下黑边”后的 16:9 宽度；已是上下黑边比例或尺寸无效时不约束。</para>
    ///     <para>Makes the letterbox-constraint geometry decision as a pure function: when the natural layout is not narrower than 16:9, the view width is the 16:9 width of the height minus the top and bottom bars; no constraint is applied when the layout already has top and bottom bars or the size is invalid.</para>
    /// </summary>
    /// <param name="naturalWidthPx">
    ///     <para>自然布局下视频控件的物理像素宽度。</para>
    ///     <para>Physical pixel width of the video view under the natural layout.</para>
    /// </param>
    /// <param name="naturalHeightPx">
    ///     <para>自然布局下视频控件的物理像素高度。</para>
    ///     <para>Physical pixel height of the video view under the natural layout.</para>
    /// </param>
    /// <returns>
    ///     <para>几何判定结果；约束后宽度向下取整到物理像素，高度不足以容纳上下黑边时为 <c>0</c>。</para>
    ///     <para>The geometry decision; the constrained width is rounded down to whole physical pixels and is <c>0</c> when the height cannot hold the top and bottom bars.</para>
    /// </returns>
    internal static LetterboxConstraintPlan PlanLetterboxConstraint(int naturalWidthPx, int naturalHeightPx)
    {
        // 自然布局已是上下黑边比例（宽高比低于 16:9）时保持不约束。
        bool notTallerThan169 = naturalWidthPx > 0 &&
                                naturalHeightPx > 0 &&
                                naturalWidthPx * 9L >= naturalHeightPx * 16L;
        int constrainedWidthPx = notTallerThan169
            ? Math.Max(0, (int)Math.Floor((naturalHeightPx - 2 * LetterboxConstraintPlan.BarPx) * 16.0 / 9.0))
            : 0;

        return new LetterboxConstraintPlan(naturalWidthPx, naturalHeightPx, constrainedWidthPx);
    }

    /// <summary>
    ///     <para>清除 <see cref="TryApplyLetterboxWidthConstraint" /> 施加的视频控件宽度约束，恢复拉伸填充。</para>
    ///     <para>Clears the video view width constraint applied by <see cref="TryApplyLetterboxWidthConstraint" />, restoring stretch fill.</para>
    /// </summary>
    internal void ResetVideoViewConstraint()
    {
        VideoView.Width                 = double.NaN;
        VideoView.MaxWidth              = double.PositiveInfinity;
        VideoView.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>
    ///     <para>获取视频呈现控件当前是否仍带有宽度约束或非拉伸的水平对齐。</para>
    ///     <para>Gets whether the video presentation control still carries a width constraint or a non-stretch horizontal alignment.</para>
    /// </summary>
    internal bool IsVideoViewConstraintActive =>
        !double.IsNaN(VideoView.Width) ||
        !double.IsPositiveInfinity(VideoView.MaxWidth) ||
        VideoView.HorizontalAlignment != HorizontalAlignment.Stretch;

    /// <summary>
    ///     <para>尝试获取窗口客户区在物理屏幕坐标系中的左上角位置与像素宽高。</para>
    ///     <para>Attempts to obtain the top-left position and pixel size of the window client area in physical screen coordinates.</para>
    /// </summary>
    /// <param name="topLeft">
    ///     <para>成功时返回窗口客户区左上角的物理屏幕像素坐标。</para>
    ///     <para>When successful, receives the physical screen pixel coordinates of the window client area's top-left corner.</para>
    /// </param>
    /// <param name="width">
    ///     <para>成功时返回窗口客户区的物理像素宽度。</para>
    ///     <para>When successful, receives the physical pixel width of the window client area.</para>
    /// </param>
    /// <param name="height">
    ///     <para>成功时返回窗口客户区的物理像素高度。</para>
    ///     <para>When successful, receives the physical pixel height of the window client area.</para>
    /// </param>
    /// <returns>
    ///     <para>窗口客户区物理尺寸有效时返回 <see langword="true" />；否则返回 <see langword="false" />。</para>
    ///     <para><see langword="true" /> if the window client area has positive physical dimensions; otherwise, <see langword="false" />.</para>
    /// </returns>
    internal bool TryGetWindowScreenRect(out PixelPoint topLeft, out int width, out int height)
    {
        topLeft = default;
        width   = 0;
        height  = 0;

        if (_closed || !IsVisible)
            return false;

        Size clientSize = ClientSize;
        if (clientSize.Width <= 0 || clientSize.Height <= 0)
            return false;

        // PointToScreen 是 Visual 的扩展方法，须经实例调用；对窗口自身调用得到的是客户区的屏幕坐标。
        PixelPoint tl = this.PointToScreen(new Point(0, 0));
        PixelPoint br = this.PointToScreen(new Point(clientSize.Width, clientSize.Height));
        int w = br.X - tl.X;
        int h = br.Y - tl.Y;
        if (w <= 0 || h <= 0) return false;

        topLeft = tl;
        width   = w;
        height  = h;
        return true;
    }

    // Show 之前尚未布局，只能按 XAML 的 Width/Height 与目标屏 Scaling 估算窗口物理尺寸；窗口大于工作区时夹紧左上角，避免落到相邻屏。
    private PixelPoint CenterInWorkingArea(Screen screen)
    {
        PixelRect workingArea = screen.WorkingArea;
        PixelRect centered    = workingArea.CenterRect(new PixelRect(PixelSize.FromSize(new Size(Width, Height), screen.Scaling)));
        return new PixelPoint(Math.Max(workingArea.X, centered.X), Math.Max(workingArea.Y, centered.Y));
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        Opened -= OnWindowOpened;

        if (_selfTestReportPath is null || _closed) return;

        _selfTestRunner = new SelfTestRunner(this, _selfTestReportPath, _selfTestScreenSelector,
                                            exitCode => _selfTestCompleted?.Invoke(exitCode));
        _selfTestRunner.Start();
    }

    private void OnFrameOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        SandboxPattern pattern = PatternComboBox.SelectedIndex switch
        {
            1 => SandboxPattern.DiagonalGrid,
            2 => SandboxPattern.PqStepChart,
            3 => SandboxPattern.HlgTestChart,
            4 => SandboxPattern.DarkGradientChart,
            _ => SandboxPattern.Smpte,
        };

        // 切到 PQ / HLG 测试图时套用推荐的 10-bit + BT.2020 + Limited，切到暗场渐变图时套用 10-bit + BT.709 + Limited（其默认 SDR 内容的搭配）；
        // 期间屏蔽事件避免逐项触发重复提交，之后用户仍可手动修改。
        if (ReferenceEquals(sender, PatternComboBox) &&
            pattern != _currentPattern &&
            pattern is SandboxPattern.PqStepChart or SandboxPattern.HlgTestChart or SandboxPattern.DarkGradientChart)
        {
            _suppressUiEvents = true;
            try
            {
                FormatComboBox.SelectedIndex = (int)PixelFormat.Yuv420P10Le;
                MatrixComboBox.SelectedIndex = (int)(pattern == SandboxPattern.DarkGradientChart ? ColorMatrix.Bt709 : ColorMatrix.Bt2020);
                RangeComboBox.SelectedIndex  = (int)ColorRange.Limited;
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        _currentPattern = pattern;
        _currentFormat = FormatComboBox.SelectedIndex switch
        {
            1 => PixelFormat.Nv12,
            2 => PixelFormat.Yuv420P10Le,
            3 => PixelFormat.P010,
            _ => PixelFormat.Yuv420P,
        };
        _currentMatrix = MatrixComboBox.SelectedIndex switch
        {
            0 => ColorMatrix.Bt601,
            2 => ColorMatrix.Bt2020,
            _ => ColorMatrix.Bt709,
        };
        _currentRange = RangeComboBox.SelectedIndex == 1 ? ColorRange.Full : ColorRange.Limited;
        // 界面没有原色与描述符模板选项：用户改动帧选项后，描述符原色回到按矩阵推导，描述符模板同步清除。
        _currentDescriptorPrimaries = null;
        _currentDescriptorTemplate  = null;

        if (_engine.IsInitialized)
            SubmitCurrentTestFrame();

        UpdateDiagnostics();
    }

    private void OnFilterOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentFilter = FilterComboBox.SelectedIndex == 1 ? ScalingFilter.Bilinear : ScalingFilter.CatmullRom;

        if (_engine.IsInitialized)
            _engine.RenderOptions = BuildRenderOptions();

        UpdateDiagnostics();
    }

    private void OnForceFallbackChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        if (_engine.IsInitialized)
            _engine.ForcePacked10BitFallback = ForceFallbackCheckBox.IsChecked == true;

        UpdateDiagnostics();
    }

    private void OnPeakNitsValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentPeakNits       = SliderToPeakNits(PeakNitsSlider.Value);
        PeakNitsValueText.Text = FormatPeakNits(_currentPeakNits);
        ApplyRenderOptions();
    }

    private void OnHdrOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentTargetNits = TargetNitsComboBox.SelectedIndex switch
        {
            0 => 100f,
            2 => 300f,
            3 => 400f,
            _ => 203f,
        };
        _currentTargetTransfer = TargetTransferComboBox.SelectedIndex == 1 ? TransferFunction.Bt1886 : TransferFunction.Srgb;
        ApplyRenderOptions();
    }

    private void OnHdrToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentOverridePeakNits    = OverridePeakCheckBox.IsChecked == true;
        _currentToneMappingEnabled  = ToneMappingCheckBox.IsChecked == true;
        ApplyRenderOptions();
    }

    // Deband 与抖动两个复选框共用：任一开关变化都从两个复选框读回当前状态，与 OnHdrToggleChanged 的写法一致。
    private void OnQualityToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentDebandEnabled = DebandCheckBox.IsChecked == true;
        _currentDitherEnabled = DitherCheckBox.IsChecked == true;
        ApplyRenderOptions();
    }

    // 滑块刻度步进 0.002：按刻度取整后再转 float，写入的是干净的 3 位小数，而不是拖动产生的浮点尾数。
    private void OnDebandThresholdValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentDebandThreshold  = (float)(Math.Round(DebandThresholdSlider.Value / 0.002) * 0.002);
        DebandThresholdText.Text = FormatDebandThreshold(_currentDebandThreshold);
        ApplyRenderOptions();
    }

    // 滑块刻度步进 2 px，同样按刻度取整。
    private void OnDebandRangeValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentDebandRange = (float)(Math.Round(DebandRangeSlider.Value / 2.0) * 2.0);
        DebandRangeText.Text = FormatDebandRange(_currentDebandRange) + " px";
        ApplyRenderOptions();
    }

    // 下拉项依次为 1..4；没有选中项时保持字段现值，不会把 0 写进渲染选项。
    private void OnDebandIterationsChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        int selectedIndex = DebandIterationsComboBox.SelectedIndex;
        if (selectedIndex >= 0)
            _currentDebandIterations = selectedIndex + 1;

        ApplyRenderOptions();
    }

    // HDR 与 Deband / 抖动调优项只影响渲染选项，无需重新生成或上传测试帧。
    private void ApplyRenderOptions()
    {
        if (_engine.IsInitialized)
            _engine.RenderOptions = BuildRenderOptions();

        UpdateDiagnostics();
    }

    private void OnDiagnosticsTick(object? sender, EventArgs e) => UpdateDiagnostics();

    private void OnToggleSurfaceClick(object? sender, RoutedEventArgs e)
    {
        if (_videoHost is null || _closed || _reattachPending) return;

        if (ReferenceEquals(VideoView.Parent, _videoHost))
        {
            // 移出视觉树后 NativeControlHost 会销毁原生子窗口，帧回调同步分离呈现表面。
            _videoHost.Children.Remove(VideoView);
            SurfaceToggleButton.Content = "重新附着 / Reattach Surface";
            return;
        }

        // 延迟重加，确保 NativeControlHost 的排队销毁在重建原生窗口之前真实执行。
        _reattachPending              = true;
        SurfaceToggleButton.IsEnabled = false;
        _reattachTimer.Start();
    }

    private void OnReattachTick(object? sender, EventArgs e)
    {
        _reattachTimer.Stop();
        _reattachPending              = false;
        SurfaceToggleButton.IsEnabled = true;

        if (_videoHost is null || CloseStarted || _closed || ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Add(VideoView);
        RaiseOverlayToTop();
        SurfaceToggleButton.Content = "分离表面 / Detach Surface";
    }

    private void OnPresentationModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        VideoPresentationMode mode = PresentationModeComboBox.SelectedIndex == 1
            ? VideoPresentationMode.SharedComposition
            : VideoPresentationMode.DirectSwapchain;

        // 能力不足时 ApplyPresentationMode 只记录原因；下拉框随后被回写成实际生效的模式。
        ApplyPresentationMode(mode);
    }

    private void OnOverlayToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        CompositionOverlay.SetOverlayVisible(OverlayToggleCheckBox.IsChecked == true);
    }

    private void OnClipScenarioChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        CompositionOverlay.SetClipScenarioEnabled(ClipScenarioCheckBox.IsChecked == true);
    }

    // 叠层必须始终位于 VideoView 之后（即更高层）：已在末尾时不动，否则移出再加回以重新排到子级末尾。
    private void RaiseOverlayToTop()
    {
        if (_videoHost is null) return;

        int index = _videoHost.Children.IndexOf(CompositionOverlay);
        if (index < 0 || index == _videoHost.Children.Count - 1) return;

        _videoHost.Children.RemoveAt(index);
        _videoHost.Children.Add(CompositionOverlay);
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closePhase is ClosePhase.Confirmed or ClosePhase.Exiting) return;

        // Windows 注销可能由 Avalonia 作为 ApplicationShutdown 上报；两种关停均须立即放行。
        if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            ExitWithoutDisposal($"Host requested {e.CloseReason} before cleanup was confirmed.");
            return;
        }

        if (!e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing &&
            (_closePhase == ClosePhase.Failed ||
             (_closePhase == ClosePhase.Delayed && _closeDrain is { IsCompleted: false })))
        {
            ExitWithoutDisposal("The user confirmed exit while the drain was unconfirmed.");
            return;
        }

        e.Cancel = true;
        if (CloseStarted || _selfTestRunner?.IsHookHostActive == true) return;

        _closePhase = ClosePhase.Draining;
        try
        {
            _diagnosticsTimer.Stop();
            _reattachTimer.Stop();
            if (Content is Control content) content.IsEnabled = false;
            _selfTestRunner?.StopForClose();
            DiagnosticsText.Text = "正在等待视频资源排空 / Waiting for video resources to drain.";

            // 即使排空任务已经完成，也让首次 Closing 先返回，再重新调用 Close。
            await Dispatcher.Yield();
            if (_closed || _closePhase == ClosePhase.Exiting) return;

            _selfTestRunner?.PrepareCloseDrainEvidence();
            Task drain = _closeDrain = VideoView.BeginShutdownDrain();
            _selfTestRunner?.CaptureCloseDrainBaseline();
            _closeDrainInitiallyPending = !drain.IsCompleted;
            if (!drain.IsCompleted && await Task.WhenAny(drain, Task.Delay(CloseStatusDelay)) != drain)
            {
                if (_closed || _closePhase == ClosePhase.Exiting) return;

                _closePhase = ClosePhase.Delayed;
                _closeDrainDelayed = true;
                if (_selfTestReportPath is null)
                {
                    Title = "仍在清理，关闭窗口可直接退出 / Still draining. Close again to exit.";
                    DiagnosticsText.Text = Title;
                }
            }

            if (_selfTestReportPath is not null && _closeDrainDelayed)
                await drain.WaitAsync(SelfTestDrainTimeout);
            else
                await drain;

            if (_closed || _closePhase == ClosePhase.Exiting) return;

            if (_engine.IsSharedTargetAttached)
                throw new InvalidOperationException("The shared composition host still owns an attached engine target.");

            // 共享目标由合成宿主释放。此时窗口句柄仍有效，Dispose 可以释放引擎剩余资源。
            _engine.Dispose();
            if (_engine.IsInitialized)
                throw new InvalidOperationException("Engine disposal did not complete.");

            _closePhase = ClosePhase.Confirmed;
        }
        catch (Exception exception)
        {
            if (_closed || _closePhase == ClosePhase.Exiting) return;

            _closePhase = ClosePhase.Failed;
            _closeFailure = $"{exception.GetType().Name}: {exception.Message}";
            Debug.WriteLine($"[Sandbox] 关闭失败: {_closeFailure}");
            Title = "清理失败，关闭窗口可直接退出 / Cleanup failed. Close again to exit.";
            DiagnosticsText.Text = $"关闭失败 / Close failed: {_closeFailure}";

            if (_selfTestReportPath is not null)
            {
                // 保留仍可能被 GPU 使用的资源，写入失败证据后由进程退出回收。
                try
                {
                    ReportSelfTestClose(_closeFailure);
                }
                finally
                {
                    Environment.Exit(1);
                }
            }

            return;
        }

        Close();
    }

    private void ExitWithoutDisposal(string reason)
    {
        _closePhase = ClosePhase.Exiting;
        _closeFailure ??= reason;
        VideoView.AbandonForProcessExit();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _diagnosticsTimer.Stop();
        _reattachTimer.Stop();
        Closing -= OnWindowClosing;
        Closed -= OnClosed;
        ReportSelfTestClose(_closePhase == ClosePhase.Confirmed
            ? null
            : _closeFailure ?? "The window closed before drain and engine disposal were confirmed.");
    }

    private void ReportSelfTestClose(string? failure) =>
        _selfTestRunner?.FinishAfterClose(failure, _closed, _closeDrainInitiallyPending, _closeDrainDelayed, _closeDrain?.Status);

    private enum ClosePhase
    {
        Open,
        Draining,
        Delayed,
        Failed,
        Confirmed,
        Exiting,
    }

    private void SubmitCurrentTestFrame()
    {
        VideoFrameDescriptor descriptor =
            CreateDescriptor(_currentPattern, _currentFormat, _currentMatrix, _currentRange, _currentDescriptorPrimaries, _currentDescriptorTemplate);
        GenerateAndSubmitFrame(_currentPattern, descriptor, descriptor);
    }

    private void GenerateAndSubmitFrame(
        SandboxPattern pattern,
        VideoFrameDescriptor encodeDescriptor,
        VideoFrameDescriptor submitDescriptor)
    {
        int planeCount = encodeDescriptor.PlaneCount;

        int rowBytes0 = encodeDescriptor.GetPlaneRowBytes(0);
        int height0   = encodeDescriptor.GetPlaneHeight(0);
        int stride0   = ComputePaddedStride(rowBytes0);
        int size0     = checked(stride0 * height0);
        EnsureBuffer(ref _plane0Buffer, size0);
        Span<byte> span0 = _plane0Buffer.AsSpan(0, size0);
        FillTrailingPadding(span0, rowBytes0, stride0, height0);

        int rowBytes1 = encodeDescriptor.GetPlaneRowBytes(1);
        int height1   = encodeDescriptor.GetPlaneHeight(1);
        int stride1   = ComputePaddedStride(rowBytes1);
        int size1     = checked(stride1 * height1);
        EnsureBuffer(ref _plane1Buffer, size1);
        Span<byte> span1 = _plane1Buffer.AsSpan(0, size1);
        FillTrailingPadding(span1, rowBytes1, stride1, height1);

        Span<byte> span2 = default;
        int stride2 = 0;
        if (planeCount == 3)
        {
            int rowBytes2 = encodeDescriptor.GetPlaneRowBytes(2);
            int height2   = encodeDescriptor.GetPlaneHeight(2);
            stride2       = ComputePaddedStride(rowBytes2);
            int size2     = checked(stride2 * height2);
            EnsureBuffer(ref _plane2Buffer, size2);
            span2 = _plane2Buffer.AsSpan(0, size2);
            FillTrailingPadding(span2, rowBytes2, stride2, height2);
        }

        switch (pattern)
        {
            case SandboxPattern.DiagonalGrid:
                SyntheticTestBench.GenerateDiagonalGrid(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.PqStepChart:
                SyntheticTestBench.GeneratePqStepChart(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.HlgTestChart:
                SyntheticTestBench.GenerateHlgTestChart(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.DarkGradientChart:
                SyntheticTestBench.GenerateDarkGradientChart(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            default:
                SyntheticTestBench.GenerateSmpteBars(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
        }

        VideoFrameData frame = new(
            submitDescriptor,
            new VideoFramePlane(span0, stride0),
            new VideoFramePlane(span1, stride1),
            planeCount == 3 ? new VideoFramePlane(span2, stride2) : default);

        _engine.SubmitFrame(frame);
        _lastSubmittedDescriptor = submitDescriptor;
    }

    private static VideoFrameDescriptor CreateDescriptor(
        SandboxPattern pattern,
        PixelFormat format,
        ColorMatrix matrix,
        ColorRange range,
        ColorPrimaries? descriptorPrimaries = null,
        VideoFrameDescriptor? descriptorTemplate = null)
    {
        (int width, int height) = pattern switch
        {
            SandboxPattern.DiagonalGrid      => (DiagonalGridWidth, DiagonalGridHeight),
            SandboxPattern.PqStepChart       => (HdrChartWidth, HdrChartHeight),
            SandboxPattern.HlgTestChart      => (HdrChartWidth, HdrChartHeight),
            SandboxPattern.DarkGradientChart => (DarkChartWidth, DarkChartHeight),
            _                                => (SmpteWidth, SmpteHeight),
        };

        // 原色优先级：显式指定 > 描述符模板的原色 > 矩阵的常规搭配（BT.601 / BT.2020 矩阵配同号原色，其余即 BT.709 矩阵配 BT.709 原色）。
        ColorPrimaries primaries = descriptorPrimaries ?? descriptorTemplate?.ColorPrimaries ?? (matrix switch
        {
            ColorMatrix.Bt601  => ColorPrimaries.Bt601,
            ColorMatrix.Bt2020 => ColorPrimaries.Bt2020,
            _                  => ColorPrimaries.Bt709,
        });

        // 传输函数与静态 HDR 元数据取自 SyntheticTestBench 为该图案给出的推荐描述符，与合成内容保持自洽（SMPTE 与斜线网格图没有推荐描述符，
        // 即 sRGB 且无 HDR 元数据）；调用方给出描述符模板时改以模板为准，用于同一图案的 PQ 等变体。
        VideoFrameDescriptor recommended = pattern switch
        {
            SandboxPattern.PqStepChart       => SyntheticTestBench.CreatePqStepChartDescriptor(format),
            SandboxPattern.HlgTestChart      => SyntheticTestBench.CreateHlgTestChartDescriptor(format),
            SandboxPattern.DarkGradientChart => SyntheticTestBench.CreateDarkGradientChartDescriptor(format),
            _                                => default,
        };

        // 模板只出借传输函数、HDR 元数据与上面的原色回退值；宽高、像素格式、矩阵与范围一律由其余参数决定。
        VideoFrameDescriptor reference = descriptorTemplate ?? recommended;

        return new VideoFrameDescriptor(width, height, format, matrix, primaries, reference.TransferFunction, range, reference.HdrMetadata);
    }

    // HDR 调优项、Deband / 抖动调优项与缩放滤镜共同构成渲染选项；所有下发路径统一经此构造，避免切换单项时重置其余项。
    private VideoRenderOptions BuildRenderOptions() => new(_currentFilter)
    {
        PeakNits                = _currentPeakNits,
        TargetNits              = _currentTargetNits,
        TargetTransfer          = _currentTargetTransfer,
        ToneMappingEnabled      = _currentToneMappingEnabled,
        OverrideContentPeakNits = _currentOverridePeakNits,
        DebandEnabled           = _currentDebandEnabled,
        DebandIterations        = _currentDebandIterations,
        DebandThreshold         = _currentDebandThreshold,
        DebandRange             = _currentDebandRange,
        DitherEnabled           = _currentDitherEnabled,
    };

    // PeakNits 滑块为对数刻度：位置 v∈[0,1] 对应 100·100^v nits，并取整到两位有效数字，使 400 / 1000 / 4000 / 10000 可精确停留。
    private static float SliderToPeakNits(double value)
    {
        double raw = 100.0 * Math.Pow(100.0, Math.Clamp(value, 0.0, 1.0));
        return (float)(raw < 1000.0 ? Math.Round(raw / 10.0) * 10.0 : Math.Round(raw / 100.0) * 100.0);
    }

    private static double PeakNitsToSlider(float nits) =>
        Math.Clamp(Math.Log10(Math.Clamp(nits, 100f, 10000f) / 100f) / 2.0, 0.0, 1.0);

    private static string FormatPeakNits(float nits) =>
        nits.ToString("0", CultureInfo.InvariantCulture) + " nits";

    // 阈值固定显示 3 位小数（与滑块 0.002 步进一致）；控件文本与诊断摘要共用，保证两处一致。
    private static string FormatDebandThreshold(float threshold) =>
        threshold.ToString("0.000", CultureInfo.InvariantCulture);

    // 半径为整像素（滑块步进 2 px）；控件文本另加单位，诊断摘要按 range={值}px 拼接。
    private static string FormatDebandRange(float range) =>
        range.ToString("0", CultureInfo.InvariantCulture);

    // 下拉项只列出常用目标峰值；其他取值不选中任何项，渲染仍按实际值生效。
    private static int ToTargetNitsIndex(float nits) => nits switch
    {
        100f => 0,
        203f => 1,
        300f => 2,
        400f => 3,
        _    => -1,
    };

    // 刻意构造 64 字节对齐并额外追加 64 字节行尾填充的非紧凑 Stride，持续验证上传剥离无错位。
    private static int ComputePaddedStride(int rowBytes) => ((rowBytes + 63) & ~63) + 64;

    private static void EnsureBuffer(ref byte[] buffer, int requiredSize)
    {
        if (buffer.Length < requiredSize)
            buffer = new byte[requiredSize];
    }

    private static void FillTrailingPadding(Span<byte> buffer, int rowBytes, int stride, int height)
    {
        int paddingBytes = stride - rowBytes;
        if (paddingBytes <= 0) return;

        for (int y = 0; y < height; y++)
            buffer.Slice(y * stride + rowBytes, paddingBytes).Fill(PaddingSentinel);
    }

    // 诊断路径允许分配，不在渲染热路径内。
    private void UpdateDiagnostics()
    {
        StringBuilder builder = _diagnosticsBuilder;
        builder.Clear();

        try
        {
            builder.Append("backend: ").Append(_engine.BackendName)
                   .Append(" | initialized: ").Append(_engine.IsInitialized)
                   .AppendLine();

            VulkanDiagnostics diagnostics = _engine.Diagnostics;
            VideoRenderOptions options    = BuildRenderOptions();
            builder.Append("device: ").Append(diagnostics.DeviceName).AppendLine();
            builder.Append("instance API: ").Append(FormatApiVersion(diagnostics.InstanceApiVersion))
                   .Append(" | device API: ").Append(FormatApiVersion(diagnostics.DeviceApiVersion)).AppendLine();
            builder.Append("driver: ").Append(FormatDriverVersion(diagnostics.DriverVersion)).AppendLine();
            builder.Append("swapchain: ").Append(diagnostics.SwapchainFormat).AppendLine();
            builder.Append("10-bit native: ").Append(diagnostics.Native16BitTextureSupported)
                   .Append(" | upload path: ").Append(diagnostics.ActiveUploadPath).AppendLine();
            builder.Append("frame: ").Append(_lastSubmittedDescriptor.Width).Append('x').Append(_lastSubmittedDescriptor.Height)
                   .Append(' ').Append(_lastSubmittedDescriptor.PixelFormat)
                   .Append(' ').Append(_lastSubmittedDescriptor.ColorMatrix)
                   .Append(' ').Append(_lastSubmittedDescriptor.ColorRange)
                   .Append(" | filter: ").Append(_currentFilter)
                   .Append(" | pattern: ").Append(_currentPattern);
            AppendQualityDiagnostics(builder, options);
            AppendHdrDiagnostics(builder, options);
            builder.Append("validation: ").Append(diagnostics.ValidationEnabled ? "enabled" : "disabled")
                   .Append(", errors=").Append(diagnostics.ValidationErrorCount)
                   .Append(", warnings=").Append(diagnostics.ValidationWarningCount).AppendLine();

            if (!string.IsNullOrEmpty(diagnostics.LastError))
            {
                builder.Append("last error: ").Append(diagnostics.LastError).AppendLine();
            }
        }
        catch (Exception exception)
        {
            builder.Append("diagnostics unavailable: ").Append(exception.GetType().Name)
                   .Append(": ").Append(exception.Message).AppendLine();
        }

        if (!string.IsNullOrEmpty(_startupError))
        {
            builder.Append("startup error: ").Append(_startupError).AppendLine();
        }

        builder.Append("hot-path max alloc: ").Append(VideoView.MaxAllocatedBytesSteadyState)
               .Append(" B/frame (frames=").Append(VideoView.SteadyStateFrames).Append(')')
               .AppendLine()
               .Append("hot-path last alloc: ").Append(VideoView.AllocatedBytesLastFrame).Append(" B")
               .Append(" | presentation: ").Append(VideoView.PresentationMode)
               .Append(" | shared: attached=").Append(VideoView.IsCompositionAttached)
               .Append(", delivered=").Append(VideoView.SharedFramesDelivered)
               .Append(", slots=").Append(VideoView.SharedSlotCount)
               .Append(", updateAlloc=").Append(VideoView.SharedUpdateAllocations);

            if (!string.IsNullOrEmpty(_presentationModeNote))
                builder.AppendLine().Append("presentation note: ").Append(_presentationModeNote);

            if (VideoView.LastPresentationError is { } compositionError)
                builder.AppendLine().Append("composition error: ").Append(compositionError);

        DiagnosticsText.Text = builder.ToString();
        UpdateHookStatus();
    }

    // hook 状态只在加载/清除与诊断定时器触发时刷新，不进入每帧渲染路径。
    private void UpdateHookStatus()
    {
        StringBuilder builder = _hookStatusBuilder;
        builder.Clear();

        MpvHookShader? shader = _loadedHookShader;
        if (shader is null)
        {
            builder.Append("hook: 未加载外部着色器 / none loaded");
            if (_engine.IsInitialized)
                builder.Append(" | engine shaders=").Append(_engine.HookShaderCount);
        }
        else
        {
            builder.Append("hook: ").Append(shader.Name)
                   .Append(" | hash: ").Append(FormatSourceHash(shader.SourceHash))
                   .Append(" | passes: ").Append(shader.Passes.Count)
                   .Append(" | engine shaders=").Append(_engine.HookShaderCount)
                   .Append(" | generation=").Append(_engine.HookShaderGeneration);

            AppendHookDiagnostics(builder, "parse", shader.Diagnostics);

            // 建图期诊断来自 Vulkan 后端的内部契约（InternalsVisibleTo 授予沙盒）：解析通过但尺寸非法、
            // 绑定缺失或着色器编译失败都会在这里暴露，而不是只表现为画面没有变化。
            AppendHookDiagnostics(builder, "graph", _engine.HookDiagnostics);
        }

        if (!string.IsNullOrEmpty(_hookLoadError))
        {
            builder.AppendLine().Append("hook error: ").Append(_hookLoadError);
        }

        HookStatusText.Text = builder.ToString();
    }

    // 诊断逐条列出严重级别、Pass 索引与行号；parse 来自解析器，graph 来自 Vulkan 后端建图。
    private static void AppendHookDiagnostics(StringBuilder builder, string origin, IReadOnlyList<HookDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0) return;

        builder.AppendLine().Append(origin).Append(" diagnostics: ").Append(diagnostics.Count);
        for (int i = 0; i < diagnostics.Count; i++)
        {
            HookDiagnostic diagnostic = diagnostics[i];
            builder.AppendLine().Append("  [").Append(diagnostic.Severity)
                   .Append("] pass=").Append(diagnostic.PassIndex)
                   .Append(", line=").Append(diagnostic.LineNumber)
                   .Append(", ").Append(diagnostic.Message);
        }
    }

    // 摘要前 8 位足以在界面上区分不同脚本，完整摘要仍保留在模型里供缓存与失效判定。
    private static string FormatSourceHash(string sourceHash) =>
        sourceHash.Length <= 8 ? sourceHash : sourceHash[..8];

    // Deband / 抖动摘要取自当前下发的渲染选项，与后端实际使用的值一致。
    private static void AppendQualityDiagnostics(StringBuilder builder, VideoRenderOptions options)
    {
        if (options.DebandEnabled)
        {
            builder.Append(" | deband: on (iter=").Append(options.DebandIterations)
                   .Append(", thr=").Append(FormatDebandThreshold(options.DebandThreshold))
                   .Append(", range=").Append(FormatDebandRange(options.DebandRange)).Append("px)");
        }
        else
        {
            builder.Append(" | deband: off");
        }

        builder.Append(options.DitherEnabled ? " | dither: blue-noise 64x64" : " | dither: off").AppendLine();
    }

    // HDR 阶段参数由 Core 的纯函数给出，其中的有效源峰值已按 Override 开关与帧内元数据解析，与渲染后端实际使用的一致。
    private void AppendHdrDiagnostics(StringBuilder builder, VideoRenderOptions options)
    {
        builder.Append("hdr: ");
        if (_lastSubmittedDescriptor.Width <= 0)
        {
            builder.Append("n/a").AppendLine();
            return;
        }

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(_lastSubmittedDescriptor, options);
        builder.Append("transfer: ").Append(FormatTransferName(parameters.SourceTransfer))
               .Append(" -> ").Append(FormatTransferName(parameters.TargetTransfer))
               .Append(" | ");

        if (!parameters.NeedsPass)
        {
            builder.Append("pass-through").AppendLine();
            return;
        }

        builder.Append("tone-map: ").Append(parameters.ToneMappingEnabled ? "BT.2390" : "off")
               .Append(" (peak=").Append(parameters.SourcePeakNits)
               .Append(" -> target=").Append(parameters.TargetPeakNits)
               .Append(" nits)");
        // HLG 的 OOTF 不用内容峰值，而用相互独立的参考显示峰值与系统伽马；HLG 源时一并列出，便于直接看到这两项的解析结果。
        if (parameters.SourceTransfer == TransferFunction.Hlg)
        {
            builder.Append(" | hlg reference peak=").Append(parameters.HlgReferencePeakNits)
                   .Append(" nits, system gamma=").Append(parameters.HlgSystemGamma.ToString("0.###", CultureInfo.InvariantCulture));
        }

        builder.AppendLine();
    }

    // 诊断面板使用的传输函数简称。
    private static string FormatTransferName(TransferFunction transfer) => transfer switch
    {
        TransferFunction.Bt1886 => "BT.1886",
        TransferFunction.Pq     => "PQ",
        TransferFunction.Hlg    => "HLG",
        _                       => "sRGB",
    };

    // Vulkan 版本号编码为 major(10) / minor(10) / patch(12)，此处展开为可读形式。
    private static string FormatApiVersion(uint version)
    {
        uint major = version >> 22;
        uint minor = (version >> 12) & 0x3FF;
        uint patch = version & 0xFFF;
        return $"{major}.{minor}.{patch} (0x{version:X8})";
    }

    // 驱动版本号编码由厂商定义，同时给出十六进制原文与十进制值便于对照。
    private static string FormatDriverVersion(uint version) =>
        $"0x{version:X8} ({version})";
}
