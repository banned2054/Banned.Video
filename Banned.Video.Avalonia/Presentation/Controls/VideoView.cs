using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("Banned.Video.Sandbox")]

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>基于 <see cref="NativeControlHost" /> 的 Avalonia 视频渲染宿主控件：把原生子窗口句柄、物理像素尺寸与 DPI 变化桥接到渲染引擎，并以固定节拍驱动整帧渲染。</para>
///     <para>Avalonia video rendering host control based on <see cref="NativeControlHost" /> that bridges the native child window handle, physical pixel size and DPI changes to the render engine and drives whole-frame rendering on a fixed cadence.</para>
/// </summary>
/// <remarks>
///     <para>
///         控件拥有原生子窗口句柄，渲染引擎拥有图形 API 对象。离开可视树或销毁原生控件时先分离呈现表面；
///         帧回调在 UI 线程执行，除诊断统计外不产生每帧托管分配。
///     </para>
///     <para>
///         The control owns the native child window handle while the render engine owns graphics API objects.
///         The presentation surface is detached before leaving the visual tree or destroying the native control,
///         and frame callbacks run on the UI thread without per-frame managed allocations apart from diagnostics counters.
///     </para>
/// </remarks>
public sealed class VideoView : NativeControlHost
{
    // 预热帧数：跳过首帧管道建立、着色器与交换链首次提交造成的瞬时分配。
    private const int WarmupFrameCount = 120;

    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(16);

    private readonly DispatcherTimer _renderTimer;
    private readonly EventHandler _renderTickHandler;
    private readonly EventHandler _scalingChangedHandler;

    private nint _hwnd;
    private TopLevel? _topLevel;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _warmupFrames;
    private bool _surfaceAttached;
    private bool _inVisualTree;
    private bool _renderPaused;
    private bool _scheduleFailed;
    private string? _lastError;

    /// <summary>
    ///     <para>初始化帧调度定时器，并一次性创建所有回调委托，避免帧热路径产生闭包分配。</para>
    ///     <para>Initializes the frame scheduling timer and creates every callback delegate once to keep the per-frame hot path free of closure allocations.</para>
    /// </summary>
    public VideoView()
    {
        _renderTickHandler     = OnRenderTick;
        _scalingChangedHandler = OnScalingChanged;
        _renderTimer           = new DispatcherTimer(DispatcherPriority.Normal) { Interval = RenderInterval };
        _renderTimer.Tick     += _renderTickHandler;
    }

    /// <summary>
    ///     <para>获取或设置绑定的视频渲染引擎实例。</para>
    ///     <para>Gets or sets the bound video rendering engine instance.</para>
    /// </summary>
    public IVideoRenderEngine? Engine { get; set; }

    /// <summary>
    ///     <para>设置当前激活的外部 mpv <c>.hook</c> 着色器列表；传空集合表示清除。</para>
    ///     <para>Sets the active external mpv <c>.hook</c> shaders; an empty collection clears them.</para>
    /// </summary>
    /// <param name="shaders">
    ///     <para>按加载顺序排列的着色器模型；控件只把引用转发给已绑定的引擎，不解析文件也不保留列表。</para>
    ///     <para>Shader models in load order; the control only forwards the references to the bound engine without parsing files or retaining the list.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         引擎尚未绑定时调用会被忽略而不缓存，因为沙盒总是在设置引擎之后才加载脚本；
    ///         需要更早下发的外部调用方应自行在绑定 <see cref="Engine" /> 后重新调用。
    ///     </para>
    ///     <para>
    ///         Calls are ignored rather than cached while no engine is bound, because the sandbox always assigns the engine before
    ///         loading shaders; external callers that need to apply shaders earlier must call again after assigning <see cref="Engine" />.
    ///     </para>
    /// </remarks>
    public void SetHookShaders(IReadOnlyList<MpvHookShader> shaders)
    {
        Engine?.SetHookShaders(shaders);
    }

    /// <summary>
    ///     <para>获取最近一帧 <see cref="IVideoRenderEngine.RenderFrame" /> 调用在当前线程分配的字节数。</para>
    ///     <para>Gets the number of bytes allocated on the current thread by the most recent <see cref="IVideoRenderEngine.RenderFrame" /> call.</para>
    /// </summary>
    internal long AllocatedBytesLastFrame { get; private set; }

    /// <summary>
    ///     <para>获取最近一次预热结束以来、尺寸稳定期间观测到的单帧 <see cref="IVideoRenderEngine.RenderFrame" /> 最大分配字节数；附着表面或尺寸重建帧不计入统计。</para>
    ///     <para>Gets the maximum per-frame allocation in bytes observed for <see cref="IVideoRenderEngine.RenderFrame" /> since the latest warm-up completed while the surface size stayed stable; frames that attach a surface or rebuild presentation resources are excluded.</para>
    /// </summary>
    internal long MaxAllocatedBytesSteadyState { get; private set; }

    /// <summary>
    ///     <para>获取预热完成后已参与分配统计的热路径帧数。</para>
    ///     <para>Gets the number of hot-path frames sampled for allocation statistics after warm-up completed.</para>
    /// </summary>
    internal int SteadyStateFrames { get; private set; }

    /// <summary>
    ///     <para>暂停或恢复内部帧调度定时器，供沙盒自动化自检在单步呈现期间冻结后台帧推进。</para>
    ///     <para>Pauses or resumes the internal frame scheduling timer so sandbox self-tests can freeze background frame advancement during single-step presentation.</para>
    /// </summary>
    /// <param name="paused">
    ///     <para>为 <see langword="true" /> 时停止自动帧调度，为 <see langword="false" /> 且控件仍在可视树内时恢复调度。</para>
    ///     <para><see langword="true" /> stops automatic frame scheduling; <see langword="false" /> resumes scheduling when the control is attached to the visual tree.</para>
    /// </param>
    internal void SetRenderPaused(bool paused)
    {
        _renderPaused = paused;
        if (paused)
        {
            _renderTimer.Stop();
        }
        else if (_inVisualTree && !_scheduleFailed)
        {
            _renderTimer.Start();
        }
    }

    /// <summary>
    ///     <para>在 UI 线程同步推进并呈现单帧，供自动化自检配合 <see cref="SetRenderPaused" /> 精确控制奇偶帧提交。</para>
    ///     <para>Advances and presents a single frame synchronously on the UI thread, paired with <see cref="SetRenderPaused" /> for deterministic odd/even frame verification in self-tests.</para>
    /// </summary>
    internal void RenderSingleFrame() => OnRenderTick(null, EventArgs.Empty);

    /// <summary>
    ///     <para>创建原生子窗口控件并缓存其句柄；新句柄必须重新建立呈现表面，因此同时清空已附着状态与尺寸缓存。</para>
    ///     <para>Creates the native child window control and caches its handle; a new handle requires a fresh presentation surface, so the attached state and cached size are reset.</para>
    /// </summary>
    /// <param name="parent">
    ///     <para>宿主父级平台句柄。</para>
    ///     <para>The host parent platform handle.</para>
    /// </param>
    /// <returns>
    ///     <para>原生子窗口的平台句柄。</para>
    ///     <para>The platform handle of the native child window.</para>
    /// </returns>
    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle control = base.CreateNativeControlCore(parent);
        _hwnd = control.Handle;

        _surfaceAttached = false;
        _pixelWidth      = 0;
        _pixelHeight     = 0;
        return control;
    }

    /// <summary>
    ///     <para>销毁原生控件前先分离呈现表面：图形后端持有的表面依赖该原生句柄，必须在句柄失效前释放。</para>
    ///     <para>Detaches the presentation surface before destroying the native control because the graphics backend surface depends on that native handle and must be released while the handle is still valid.</para>
    /// </summary>
    /// <param name="control">
    ///     <para>即将销毁的原生控件句柄。</para>
    ///     <para>The native control handle being destroyed.</para>
    /// </param>
    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachEngineSurface();
        base.DestroyNativeControlCore(control);
        _hwnd = nint.Zero;
    }

    /// <summary>
    ///     <para>进入可视树后订阅 DPI 变化并启动帧调度定时器。</para>
    ///     <para>Subscribes to DPI changes and starts the frame scheduling timer after entering the visual tree.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树附加事件参数。</para>
    ///     <para>Visual tree attachment event arguments.</para>
    /// </param>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _inVisualTree   = true;
        _scheduleFailed = false;
        _lastError      = null;
        EnsureTopLevel();
        if (!_renderPaused) _renderTimer.Start();
    }

    /// <summary>
    ///     <para>离开可视树时停止帧调度并同步分离呈现表面，随后取消 DPI 订阅。</para>
    ///     <para>Stops frame scheduling and synchronously detaches the presentation surface when leaving the visual tree, then unsubscribes from DPI changes.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树分离事件参数。</para>
    ///     <para>Visual tree detachment event arguments.</para>
    /// </param>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _inVisualTree = false;
        _renderTimer.Stop();
        DetachEngineSurface();

        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= _scalingChangedHandler;
            _topLevel                  = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    // 帧热路径：除错误分支外不得产生托管分配；计时器与委托均已提前创建。
    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!_inVisualTree || _scheduleFailed) return;

        IVideoRenderEngine? engine = Engine;
        if (engine is null || _hwnd == nint.Zero || !engine.IsInitialized) return;

        TopLevel? topLevel = EnsureTopLevel();
        if (topLevel is null || !topLevel.IsVisible) return;
        if (topLevel is Window { WindowState: WindowState.Minimized }) return;

        double scaling = topLevel.RenderScaling;
        int width      = (int)Math.Round(Bounds.Width * scaling);
        int height     = (int)Math.Round(Bounds.Height * scaling);
        if (width <= 0 || height <= 0) return;

        if (!TrySyncSurfaceSize(engine, width, height, out bool surfaceChanged)) return;

        // Attach 或 Resize 后的首帧在 RenderFrame 内重建 Swapchain、纹理池与 Framebuffer，其分配不属于热路径：
        // 该帧不测量，渲染后重新进入预热，避免重建分配的峰值永久粘住 max。
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            engine.RenderFrame();
        }
        catch (Exception exception)
        {
            FailScheduling(exception);
            return;
        }

        if (surfaceChanged)
        {
            ResetAllocationStatistics();
            return;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        AllocatedBytesLastFrame = allocated;
        if (_warmupFrames < WarmupFrameCount)
        {
            _warmupFrames++;
            return;
        }

        SteadyStateFrames++;
        if (allocated > MaxAllocatedBytesSteadyState)
        {
            MaxAllocatedBytesSteadyState = allocated;
        }
    }

    // 尺寸同步只在实际像素尺寸变化时触发 AttachSurface/Resize；surfaceChanged 表示本 tick 已请求表面建立或重建。
    private bool TrySyncSurfaceSize(IVideoRenderEngine engine, int width, int height, out bool surfaceChanged)
    {
        surfaceChanged = false;
        if (_surfaceAttached && width == _pixelWidth && height == _pixelHeight) return true;

        try
        {
            if (!_surfaceAttached)
            {
                engine.AttachSurface(NativeSurfaceHandle.FromWin32(_hwnd, GetModuleHandle(nint.Zero)), width, height);
                _surfaceAttached = true;
            }
            else
            {
                engine.Resize(width, height);
            }

            _pixelWidth    = width;
            _pixelHeight   = height;
            surfaceChanged = true;
            return true;
        }
        catch (Exception exception)
        {
            FailScheduling(exception);
            return false;
        }
    }

    // 缓存 TopLevel 并只订阅一次 ScalingChanged；已在缓存时不会重复查找视觉树。
    private TopLevel? EnsureTopLevel()
    {
        TopLevel? topLevel = _topLevel ?? TopLevel.GetTopLevel(this);
        if (topLevel is null) return null;

        if (!ReferenceEquals(topLevel, _topLevel))
        {
            if (_topLevel is not null)
            {
                _topLevel.ScalingChanged -= _scalingChangedHandler;
            }

            _topLevel                = topLevel;
            topLevel.ScalingChanged += _scalingChangedHandler;
        }

        return topLevel;
    }

    // DPI 变化后强制下一次 tick 重新提交尺寸：即使逻辑 Bounds 尚未刷新，物理像素映射也已改变。
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        _pixelWidth  = 0;
        _pixelHeight = 0;
    }

    // 销毁与分离路径都要求引擎幂等：重复调用 DetachSurface 必须安全。
    private void DetachEngineSurface()
    {
        _surfaceAttached = false;
        _pixelWidth      = 0;
        _pixelHeight     = 0;

        IVideoRenderEngine? engine = Engine;
        if (engine is null) return;

        try
        {
            engine.DetachSurface();
        }
        catch (Exception exception)
        {
            // 原生控件销毁路径不允许异常逃逸到 Avalonia 清理流程。
            Debug.WriteLine($"[VideoView] 分离呈现表面失败: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private void FailScheduling(Exception exception)
    {
        _scheduleFailed = true;
        _renderTimer.Stop();
        _lastError = exception.GetType().Name + ": " + exception.Message;
        Debug.WriteLine($"[VideoView] 帧调度失败，已停止计时器: {_lastError}");
    }

    private void ResetAllocationStatistics()
    {
        _warmupFrames                = 0;
        SteadyStateFrames            = 0;
        MaxAllocatedBytesSteadyState = 0;
        AllocatedBytesLastFrame      = 0;
    }

    // LibraryImport 需要项目级 AllowUnsafeBlocks，而 unsafe 只允许出现在 Vulkan 互操作层，故此小内核调用使用 DllImport。
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true)]
    private static extern nint GetModuleHandle(nint moduleName);
}
