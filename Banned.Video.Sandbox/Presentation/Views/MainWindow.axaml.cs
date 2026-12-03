using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Services;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System;
using System.Diagnostics;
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
}

/// <summary>
///     <para>沙盒主窗口：组装 Vulkan 渲染后端与原生视频宿主控件，提供画质参数切换并实时展示后端诊断与热路径分配统计。</para>
///     <para>Sandbox main window that assembles the Vulkan render backend with the native video host control, exposes visual verification controls, and continuously reports backend diagnostics and hot-path allocation statistics.</para>
/// </summary>
public sealed partial class MainWindow : Window
{
    private const byte PaddingSentinel = 0xAA;
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;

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
    private ScalingFilter _currentFilter = ScalingFilter.CatmullRom;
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
            _engine.RenderOptions = new VideoRenderOptions(_currentFilter);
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
    ///     <para>以编程方式切换测试图、像素格式、色彩矩阵、采样范围、缩放滤镜与 10-bit 强制回退开关，并同步更新界面控件与渲染后端。</para>
    ///     <para>Programmatically applies the test pattern, pixel format, color matrix, color range, scaling filter, and 10-bit forced fallback toggle, updating both UI controls and the render backend.</para>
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
        bool forcePacked10BitFallback)
    {
        bool frameChanged =
            _currentPattern != pattern ||
            _currentFormat != format ||
            _currentMatrix != matrix ||
            _currentRange != range;

        _currentPattern = pattern;
        _currentFormat  = format;
        _currentMatrix  = matrix;
        _currentRange   = range;
        _currentFilter  = filter;

        _suppressUiEvents = true;
        try
        {
            PatternComboBox.SelectedIndex   = (int)pattern;
            FormatComboBox.SelectedIndex    = (int)format;
            MatrixComboBox.SelectedIndex    = (int)matrix;
            RangeComboBox.SelectedIndex     = (int)range;
            FilterComboBox.SelectedIndex    = filter == ScalingFilter.CatmullRom ? 0 : 1;
            ForceFallbackCheckBox.IsChecked = forcePacked10BitFallback;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        if (_engine.IsInitialized)
        {
            _engine.RenderOptions            = new VideoRenderOptions(filter);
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

        _currentPattern = PatternComboBox.SelectedIndex == 1 ? SandboxPattern.DiagonalGrid : SandboxPattern.Smpte;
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

        if (_engine.IsInitialized)
            SubmitCurrentTestFrame();

        UpdateDiagnostics();
    }

    private void OnFilterOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        _currentFilter = FilterComboBox.SelectedIndex == 1 ? ScalingFilter.Bilinear : ScalingFilter.CatmullRom;

        if (_engine.IsInitialized)
            _engine.RenderOptions = new VideoRenderOptions(_currentFilter);

        UpdateDiagnostics();
    }

    private void OnForceFallbackChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _closed) return;

        if (_engine.IsInitialized)
            _engine.ForcePacked10BitFallback = ForceFallbackCheckBox.IsChecked == true;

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
        VideoFrameDescriptor descriptor = CreateDescriptor(_currentPattern, _currentFormat, _currentMatrix, _currentRange);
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

        if (pattern == SandboxPattern.Smpte)
        {
            SyntheticTestBench.GenerateSmpteBars(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
        }
        else
        {
            SyntheticTestBench.GenerateDiagonalGrid(encodeDescriptor, span0, stride0, span1, stride1, span2, stride2);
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
        ColorRange range)
    {
        (int width, int height) = pattern == SandboxPattern.Smpte
            ? (SmpteWidth, SmpteHeight)
            : (DiagonalGridWidth, DiagonalGridHeight);

        ColorPrimaries primaries = matrix switch
        {
            ColorMatrix.Bt601  => ColorPrimaries.Bt601,
            ColorMatrix.Bt2020 => ColorPrimaries.Bt2020,
            _                  => ColorPrimaries.Bt709,
        };

        return new VideoFrameDescriptor(width, height, format, matrix, primaries, TransferFunction.Srgb, range);
    }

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
