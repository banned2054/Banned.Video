using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Services;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System;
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
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;
    private const int HdrChartWidth = 1280;
    private const int HdrChartHeight = 720;

    private static readonly TimeSpan DiagnosticsInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReattachDelay = TimeSpan.FromMilliseconds(500);

    private readonly VulkanRenderEngine _engine = new();
    private readonly DispatcherTimer _diagnosticsTimer;
    private readonly DispatcherTimer _reattachTimer;
    private readonly EventHandler _diagnosticsTickHandler;
    private readonly EventHandler _reattachTickHandler;

    private readonly Panel? _videoHost;
    private readonly StringBuilder _diagnosticsBuilder = new(768);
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
    // 显式指定的描述符原色；为 null 时按色彩矩阵推导（界面只提供矩阵，推导规则见 CreateDescriptor）。
    private ColorPrimaries? _currentDescriptorPrimaries;
    private ScalingFilter _currentFilter = ScalingFilter.CatmullRom;
    private float _currentPeakNits = SandboxHdrOptions.Default.PeakNits;
    private float _currentTargetNits = SandboxHdrOptions.Default.TargetNits;
    private TransferFunction _currentTargetTransfer = SandboxHdrOptions.Default.TargetTransfer;
    private bool _currentToneMappingEnabled = SandboxHdrOptions.Default.ToneMappingEnabled;
    private bool _currentOverridePeakNits = SandboxHdrOptions.Default.OverridePeakNits;
    private VideoFrameDescriptor _lastSubmittedDescriptor;

    private SelfTestRunner? _selfTestRunner;
    private string? _startupError;
    private bool _suppressUiEvents;
    private bool _reattachPending;
    private bool _closed;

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
        UpdateDiagnostics();

        _diagnosticsTimer.Start();
        Opened += OnWindowOpened;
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
    ///     <para>以编程方式切换测试图、像素格式、色彩矩阵、采样范围、缩放滤镜、10-bit 强制回退开关与 HDR 调优项，并同步更新界面控件与渲染后端。</para>
    ///     <para>Programmatically applies the test pattern, pixel format, color matrix, color range, scaling filter, 10-bit forced fallback toggle, and HDR tuning values, updating both UI controls and the render backend.</para>
    /// </summary>
    /// <remarks>
    ///     <para>HDR 调优项只进入渲染选项；仅当测试图、像素格式、色彩矩阵、采样范围或描述符原色变化时才重新生成并上传测试帧。</para>
    ///     <para>HDR tuning values only feed the render options; the test frame is regenerated and uploaded only when the pattern, pixel format, color matrix, color range, or descriptor primaries change.</para>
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
    ///     <para>可选：提交帧的描述符所声明的三原色色域；为 <see langword="null" /> 时按 <paramref name="matrix" /> 的常规搭配推导。</para>
    ///     <para>Optional: the color primaries declared by the submitted frame descriptor; when <see langword="null" />, they are derived from the conventional pairing of <paramref name="matrix" />.</para>
    /// </param>
    internal void ApplyConfiguration(
        SandboxPattern pattern,
        PixelFormat format,
        ColorMatrix matrix,
        ColorRange range,
        ScalingFilter filter,
        bool forcePacked10BitFallback,
        SandboxHdrOptions hdrOptions,
        ColorPrimaries? descriptorPrimaries = null)
    {
        bool frameChanged =
            _currentPattern != pattern ||
            _currentFormat != format ||
            _currentMatrix != matrix ||
            _currentRange != range ||
            _currentDescriptorPrimaries != descriptorPrimaries;

        _currentPattern             = pattern;
        _currentFormat              = format;
        _currentMatrix              = matrix;
        _currentRange               = range;
        _currentDescriptorPrimaries = descriptorPrimaries;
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
    ///     <para>立即将视频呈现控件重新加入宿主视觉树，触发原生子窗口重建与呈现表面重新附着。</para>
    ///     <para>Immediately re-adds the video view to the host visual tree, triggering native child window recreation and surface reattachment.</para>
    /// </summary>
    internal void ReattachSurfaceNow()
    {
        if (_videoHost is null || _closed || ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Add(VideoView);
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

        _selfTestRunner = new SelfTestRunner(this, _selfTestReportPath, _selfTestScreenSelector, OnSelfTestFinished);
        _selfTestRunner.Start();
    }

    private void OnSelfTestFinished(int exitCode)
    {
        _selfTestCompleted?.Invoke(exitCode);
        if (!_closed) Close();
    }

    private void OnFrameOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        SandboxPattern pattern = PatternComboBox.SelectedIndex switch
        {
            1 => SandboxPattern.DiagonalGrid,
            2 => SandboxPattern.PqStepChart,
            3 => SandboxPattern.HlgTestChart,
            _ => SandboxPattern.Smpte,
        };

        // 切到 PQ / HLG 测试图时套用推荐的 10-bit + BT.2020 + Limited；期间屏蔽事件避免逐项触发重复提交，之后用户仍可手动修改。
        if (ReferenceEquals(sender, PatternComboBox) &&
            pattern != _currentPattern &&
            pattern is SandboxPattern.PqStepChart or SandboxPattern.HlgTestChart)
        {
            _suppressUiEvents = true;
            try
            {
                FormatComboBox.SelectedIndex = (int)PixelFormat.Yuv420P10Le;
                MatrixComboBox.SelectedIndex = (int)ColorMatrix.Bt2020;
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
        // 界面没有原色选项：用户改动帧选项后，描述符原色回到按矩阵推导。
        _currentDescriptorPrimaries = null;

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
        ApplyHdrOptions();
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
        ApplyHdrOptions();
    }

    private void OnHdrToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentOverridePeakNits    = OverridePeakCheckBox.IsChecked == true;
        _currentToneMappingEnabled  = ToneMappingCheckBox.IsChecked == true;
        ApplyHdrOptions();
    }

    // HDR 调优项只影响渲染选项，无需重新生成或上传测试帧。
    private void ApplyHdrOptions()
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

        if (_videoHost is null || _closed || ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Add(VideoView);
        SurfaceToggleButton.Content = "分离表面 / Detach Surface";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _selfTestRunner?.Stop();
        _diagnosticsTimer.Stop();
        _reattachTimer.Stop();
        Closed -= OnClosed;

        // 关闭时视觉树分离顺序不确定，此处显式分离表面，保证 Dispose 前不再持有原生句柄。
        VideoView.Engine = null;
        try
        {
            _engine.DetachSurface();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 关闭时分离表面失败: {exception.GetType().Name}: {exception.Message}");
        }

        _engine.Dispose();
    }

    private void SubmitCurrentTestFrame()
    {
        VideoFrameDescriptor descriptor = CreateDescriptor(_currentPattern, _currentFormat, _currentMatrix, _currentRange, _currentDescriptorPrimaries);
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
        ColorPrimaries? descriptorPrimaries = null)
    {
        (int width, int height) = pattern switch
        {
            SandboxPattern.DiagonalGrid => (DiagonalGridWidth, DiagonalGridHeight),
            SandboxPattern.PqStepChart  => (HdrChartWidth, HdrChartHeight),
            SandboxPattern.HlgTestChart => (HdrChartWidth, HdrChartHeight),
            _                           => (SmpteWidth, SmpteHeight),
        };

        // 原色未显式指定时取矩阵的常规搭配：BT.601 / BT.2020 矩阵配同号原色，其余（BT.709）配 BT.709 原色。
        ColorPrimaries primaries = descriptorPrimaries ?? (matrix switch
        {
            ColorMatrix.Bt601  => ColorPrimaries.Bt601,
            ColorMatrix.Bt2020 => ColorPrimaries.Bt2020,
            _                  => ColorPrimaries.Bt709,
        });

        // HDR 测试图的传输函数与静态元数据取自 SyntheticTestBench 的推荐描述符，与合成内容保持自洽；SDR 图为 sRGB 且无 HDR 元数据。
        VideoFrameDescriptor recommended = pattern switch
        {
            SandboxPattern.PqStepChart  => SyntheticTestBench.CreatePqStepChartDescriptor(format),
            SandboxPattern.HlgTestChart => SyntheticTestBench.CreateHlgTestChartDescriptor(format),
            _                           => default,
        };

        return new VideoFrameDescriptor(width, height, format, matrix, primaries, recommended.TransferFunction, range, recommended.HdrMetadata);
    }

    // HDR 调优项与缩放滤镜共同构成渲染选项；所有下发路径统一经此构造，避免切换单项时重置其余项。
    private VideoRenderOptions BuildRenderOptions() => new(_currentFilter)
    {
        PeakNits                = _currentPeakNits,
        TargetNits              = _currentTargetNits,
        TargetTransfer          = _currentTargetTransfer,
        ToneMappingEnabled      = _currentToneMappingEnabled,
        OverrideContentPeakNits = _currentOverridePeakNits,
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
                   .Append(" | pattern: ").Append(_currentPattern).AppendLine();
            AppendHdrDiagnostics(builder, BuildRenderOptions());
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
               .Append("hot-path last alloc: ").Append(VideoView.AllocatedBytesLastFrame).Append(" B");

        DiagnosticsText.Text = builder.ToString();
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
