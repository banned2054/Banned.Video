using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Utils;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>基于 Vulkan 1.1 的 <see cref="IVideoRenderEngine" /> 实现：管理 Instance、逻辑设备、Win32 呈现表面、Swapchain、帧同步与呈现回收。</para>
///     <para>Vulkan 1.1 implementation of <see cref="IVideoRenderEngine" /> managing the instance, logical device, Win32 presentation surface, swapchain, frame synchronization and presentation retirement.</para>
/// </summary>
/// <remarks>
///     <para>
///         宿主拥有原生窗口句柄，本类型拥有全部 Vulkan 对象。初始化分两步：<see cref="Initialize" /> 建立 Instance 与诊断，
///         <see cref="AttachSurface" /> 依据实际表面的队列支持建立逻辑设备与呈现资源。提交、尺寸变更与卸载都在同一串行调用路径上推进，
///         异步分离期间暂停其他呈现操作，GPU 等待由工作线程执行。
///     </para>
///     <para>
///         The host owns the native window handle while this type owns every Vulkan object. Initialization has two stages:
///         <see cref="Initialize" /> creates the instance and diagnostics, and <see cref="AttachSurface" /> creates the logical
///         device and presentation resources based on the actual surface's queue support. Submission, resize and teardown all
///         run on one serial call path. Asynchronous detach pauses other presentation operations and waits on a worker thread.
///     </para>
///     <para>
///         每帧渲染热路径不产生托管分配：命令缓冲、提交信息与呈现信息均使用预分配对象或栈上结构。
///     </para>
///     <para>
///         The per-frame hot path performs no managed allocation: command buffers, submit info and present info all use
///         preallocated objects or stack-only structures.
///     </para>
/// </remarks>
public sealed unsafe partial class VulkanRenderEngine : ISharedTextureRenderEngine, IReadbackRenderEngine, IDirectFrameSubmission
{
    private const string Backend = "Vulkan 1.1";

    // 直出设备必须启用了交换链扩展；共享兼容设备不启用它，因此模式切回时必须先重建逻辑设备。
    private const string SwapchainDeviceExtensionName = "VK_KHR_swapchain";

    private readonly VulkanContext _context = new();
    private readonly StagingFrameUploader _uploader;

    private VideoRenderOptions _renderOptions = VideoRenderOptions.Default;
    private VkSurfaceKHR _surface = VkSurfaceKHR.Null;
    private VulkanSwapchain? _swapchain;
    private VulkanFrameSync? _frameSync;
    private VulkanRenderer? _renderer;
    private string? _lastError;
    private string? _frameError;
    private string? _rejectedFrameError;
    private uint _pendingWidth;
    private uint _pendingHeight;
    private int _frameIndex;
    // 快照通过 Volatile.Read 读取、Interlocked.CompareExchange 发布；字段本身不加 volatile，才能以 ref 形式交给这些原子操作。
    private HookShaderSet _hookSnapshot = HookShaderSet.Empty;
    private bool _initialized;
    private bool _hasPendingResize;
    private bool _recreateRequested;
    private bool _newSwapchainAwaitingFirstPresent;
    private bool _frameFailed;
    private bool _targetHasVideoFrame;
    private bool _waitingForNewFrame;
    private bool _disposed;

    /// <summary>
    ///     <para>创建基于 Vulkan 1.1 的视频渲染引擎实例。</para>
    ///     <para>Creates a Vulkan 1.1 video render engine instance.</para>
    /// </summary>
    public VulkanRenderEngine() => _uploader = new StagingFrameUploader(_context);

    /// <summary>
    ///     <para>获取后端标识名称。</para>
    ///     <para>Gets the backend identifier name.</para>
    /// </summary>
    public string BackendName => Backend;

    /// <summary>
    ///     <para>获取后端是否已完成初始化并可以接受呈现表面；逻辑设备在附着表面后建立。</para>
    ///     <para>Gets whether the backend is initialized and able to accept a presentation surface; the logical device is created when a surface is attached.</para>
    /// </summary>
    public bool IsInitialized => _initialized && !_disposed;

    /// <summary>
    ///     <para>获取或设置当前生效的视频渲染管线选项。</para>
    ///     <para>Gets or sets the active video rendering pipeline options.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>设置的 <see cref="VideoRenderOptions" /> 未通过 <see cref="VideoRenderOptions.Validate" />：缩放滤镜或目标传输函数不是已定义的有效值，<see cref="VideoRenderOptions.PeakNits" />、<see cref="VideoRenderOptions.TargetNits" /> 不是有限值或超出允许范围，<see cref="VideoRenderOptions.DebandIterations" /> 超出 <c>[1, 4]</c>，或 <see cref="VideoRenderOptions.DebandThreshold" />、<see cref="VideoRenderOptions.DebandRange" /> 不是有限值或超出各自允许范围。</para>
    ///     <para>The specified <see cref="VideoRenderOptions" /> fails <see cref="VideoRenderOptions.Validate" />: the scaling filter or target transfer function is not a defined valid value, <see cref="VideoRenderOptions.PeakNits" /> / <see cref="VideoRenderOptions.TargetNits" /> is non-finite or outside its allowed range, <see cref="VideoRenderOptions.DebandIterations" /> is outside <c>[1, 4]</c>, or <see cref="VideoRenderOptions.DebandThreshold" /> / <see cref="VideoRenderOptions.DebandRange" /> is non-finite or outside its allowed range.</para>
    /// </exception>
    public VideoRenderOptions RenderOptions
    {
        get => _renderOptions;
        set
        {
            value.Validate();
            _renderOptions = value;
        }
    }

    /// <summary>
    ///     <para>设置当前激活的 mpv <c>.hook</c> 着色器列表；传空集合表示清除所有外部着色器。</para>
    ///     <para>Sets the active mpv <c>.hook</c> shaders; an empty collection clears all external hook shaders.</para>
    /// </summary>
    /// <param name="shaders">
    ///     <para>按加载顺序排列的着色器模型；本方法复制引用快照，不保留调用方的集合。</para>
    ///     <para>Shader models in load order; this method copies a snapshot of the references and never retains the caller's collection.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         世代号只在快照内容（引用序列）变化时递增：传入与当前快照同序且同引用的列表不改变任何状态。
    ///         方法可由任意线程调用：并发写入通过比较并交换重试，不会丢失更新或回退世代号，
    ///         渲染线程读到的是始终一致的不可变快照。
    ///     </para>
    ///     <para>
    ///         The generation increments only when the snapshot content (the reference sequence) changes: passing a list with
    ///         the same references in the same order changes nothing. The method may be called from any thread: concurrent
    ///         writes retry through compare-and-swap, so updates are never lost and the generation never regresses, and the
    ///         rendering thread always observes a consistent immutable snapshot.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="shaders" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="shaders" /> is <see langword="null" />.</para>
    /// </exception>
    public void SetHookShaders(IReadOnlyList<MpvHookShader> shaders)
    {
        ArgumentNullException.ThrowIfNull(shaders);

        HookShaderSet current = Volatile.Read(ref _hookSnapshot);

        // 读-改-写不是原子操作：CAS 失败说明快照已被其他线程更新，重新读取后基于最新世代重试，避免丢失更新或世代号回退。
        while (true)
        {
            HookShaderSet updated = current.With(shaders);
            if (ReferenceEquals(updated, current)) return;

            if (ReferenceEquals(Interlocked.CompareExchange(ref _hookSnapshot, updated, current), current)) return;

            current = Volatile.Read(ref _hookSnapshot);
        }
    }

    /// <summary>
    ///     <para>获取外部 mpv <c>.hook</c> 的建图诊断；引擎或沙盒可在任意时刻读取最近一次建图结果。</para>
    ///     <para>Gets the graph-build diagnostics of the external mpv <c>.hook</c> shaders; the engine or sandbox may read the latest build result at any time.</para>
    /// </summary>
    internal IReadOnlyList<HookDiagnostic> HookDiagnostics => _renderer?.LastHookDiagnostics ?? Array.Empty<HookDiagnostic>();

    internal (int CacheMisses, int CompileCount, string? LoadedPath) HookCompilerDiagnostics =>
        _renderer?.HookCompilerDiagnostics ?? default;

    internal VkExtent2D SwapchainExtent => _swapchain?.Extent ?? default;

    /// <summary>
    ///     <para>获取直出目标尚未回收的退役交换链数量。</para>
    ///     <para>Gets the number of retired swapchains pending collection for the direct target.</para>
    /// </summary>
    internal int RetiredSwapchainCount => _swapchain?.RetiredCount ?? 0;

    /// <summary>
    ///     <para>获取 <c>LUMA</c> 阶段是否有可执行 Pass，即 Stage 1 当前是否在采样 hook 输出。</para>
    ///     <para>Gets whether the <c>LUMA</c> stage has executable passes, that is, whether Stage 1 currently samples the hook output.</para>
    /// </summary>
    internal bool IsLumaHookActive => _renderer?.IsLumaHookActive ?? false;

    /// <summary>
    ///     <para>获取 <c>MAIN</c> 阶段是否有可执行 Pass，即 Stage 4/5 当前是否在采样 hook 输出。</para>
    ///     <para>Gets whether the <c>MAIN</c> stage has executable passes, that is, whether Stage 4/5 currently sample the hook output.</para>
    /// </summary>
    internal bool IsMainHookActive => _renderer?.IsMainHookActive ?? false;

    /// <summary>
    ///     <para>获取 <c>LUMA</c> 阶段最终输出尺寸；阶段未激活时为 0×0。</para>
    ///     <para>Gets the <c>LUMA</c> stage's final output size, or 0×0 when the stage is inactive.</para>
    /// </summary>
    internal VkExtent2D LumaOutputExtent => _renderer?.LumaOutputExtent ?? default;

    /// <summary>
    ///     <para>获取 <c>MAIN</c> 阶段最终输出尺寸；阶段未激活时为 0×0。</para>
    ///     <para>Gets the <c>MAIN</c> stage's final output size, or 0×0 when the stage is inactive.</para>
    /// </summary>
    internal VkExtent2D MainOutputExtent => _renderer?.MainOutputExtent ?? default;

    /// <summary>
    ///     <para>获取外部着色器渲染图已重建的次数。</para>
    ///     <para>Gets how many times the external shader graph has been rebuilt.</para>
    /// </summary>
    internal int HookGraphRebuildCount => _renderer?.HookRebuildCount ?? 0;

    /// <summary>
    ///     <para>获取最近一次外部着色器建图是否因 GPU 图构建失败（编译失败、规划异常等）而整体回退；单个 Pass 因尺寸非法被跳过时为 <see langword="false" />。</para>
    ///     <para>Gets whether the most recent external-shader graph build failed as a whole (compilation failure, planning exception, and so on); it is <see langword="false" /> when individual passes were merely skipped for an illegal size.</para>
    /// </summary>
    internal bool HookGraphBuildFailed => _renderer?.HookGraphBuildFailed ?? false;

    /// <summary>
    ///     <para>获取当前渲染图中 <c>LUMA</c> 阶段声明的 Pass 总数；无图时为 0。</para>
    ///     <para>Gets the total number of passes the current graph declares for the <c>LUMA</c> stage, or 0 when no graph exists.</para>
    /// </summary>
    internal int LumaDeclaredPassCount => _renderer?.LumaDeclaredPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 <c>LUMA</c> 阶段仅因 <c>//!WHEN</c> 求值为假被剪除的 Pass 数；无图时为 0。</para>
    ///     <para>Gets how many passes of the <c>LUMA</c> stage the current graph pruned solely because <c>//!WHEN</c> evaluated to false, or 0 when no graph exists.</para>
    /// </summary>
    internal int LumaWhenPrunedPassCount => _renderer?.LumaWhenPrunedPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 <c>MAIN</c> 阶段声明的 Pass 总数；无图时为 0。</para>
    ///     <para>Gets the total number of passes the current graph declares for the <c>MAIN</c> stage, or 0 when no graph exists.</para>
    /// </summary>
    internal int MainDeclaredPassCount => _renderer?.MainDeclaredPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 <c>MAIN</c> 阶段仅因 <c>//!WHEN</c> 求值为假被剪除的 Pass 数；无图时为 0。</para>
    ///     <para>Gets how many passes of the <c>MAIN</c> stage the current graph pruned solely because <c>//!WHEN</c> evaluated to false, or 0 when no graph exists.</para>
    /// </summary>
    internal int MainWhenPrunedPassCount => _renderer?.MainWhenPrunedPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前激活的外部着色器数量。</para>
    ///     <para>Gets the number of active external hook shaders.</para>
    /// </summary>
    public int HookShaderCount => Volatile.Read(ref _hookSnapshot).Shaders.Count;

    /// <summary>
    ///     <para>获取外部着色器快照的世代号；仅在快照内容（引用序列）变化时递增，同一引用序列重复设置保持原值。</para>
    ///     <para>Gets the generation of the external shader snapshot; it increments only when the snapshot content (the reference sequence) changes, so re-applying an identical list keeps the current value.</para>
    /// </summary>
    public int HookShaderGeneration => Volatile.Read(ref _hookSnapshot).Generation;

    /// <summary>
    ///     <para>获取或设置是否强制 10-bit 像素格式走 <c>R8G8_UNORM</c> / <c>R8G8B8A8_UNORM</c> 打包回退路径，便于在支持 16-bit 纹理的设备上对比验收。</para>
    ///     <para>Gets or sets whether 10-bit pixel formats are forced onto the <c>R8G8_UNORM</c> / <c>R8G8B8A8_UNORM</c> packed fallback path for comparison and verification on 16-bit-capable GPUs.</para>
    /// </summary>
    public bool ForcePacked10BitFallback
    {
        get => _uploader.ForcePacked10BitFallback;
        set => _uploader.ForcePacked10BitFallback = value;
    }

    /// <summary>
    ///     <para>获取已呈交给呈现引擎的累计帧数：仅当 <see cref="RenderFrame" /> 内 <c>vkQueuePresentKHR</c> 返回 <c>Success</c> 或 <c>SuboptimalKHR</c> 时递增。</para>
    ///     <para>Gets the cumulative number of frames queued to the presentation engine: it increments only when <c>vkQueuePresentKHR</c> returns <c>Success</c> or <c>SuboptimalKHR</c> inside <see cref="RenderFrame" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         未呈现就返回的帧（引擎未就绪、Swapchain 重建、获取图像失败）、提交失败与呈现失败都不计数；计数永不清零，
    ///         呈现表面分离与重建后继续累计，宿主因此可以用任意两个时刻读数之差作为“其间确有帧被呈交”的证据。计数不做跨线程同步。
    ///     </para>
    ///     <para>
    ///         Frames that return without presenting (engine not ready, swapchain rebuild, image acquisition failure) as well as submit and present
    ///         failures are not counted; the counter is never reset and keeps accumulating across presentation-surface detach and rebuild,
    ///         so a host may take the difference between any two readings as evidence that frames were actually queued in between.
    ///         The counter is not synchronized across threads.
    ///     </para>
    /// </remarks>
    public long PresentedFrameCount { get; private set; }

    /// <summary>
    ///     <para>获取当前 Vulkan 运行状态快照，用于宿主诊断展示；设备字段反映最终选用的物理设备。</para>
    ///     <para>Gets a snapshot of the current Vulkan runtime state for host diagnostics; the device fields reflect the physical device finally selected.</para>
    /// </summary>
    public VulkanDiagnostics Diagnostics => new(
        _context.InstanceApiVersion,
        _context.DeviceApiVersion,
        _context.DriverVersion,
        _context.DeviceName,
        _swapchain?.FormatName ?? "n/a",
        _context.ValidationEnabled,
        _context.ValidationErrorCount,
        _context.ValidationWarningCount,
        _lastError ?? _context.LastError ?? _context.FirstValidationError ??
        (_sharedTarget is { HasConsumerFailure: true } ? ConsumerFrameFailedMessage : _frameError ?? _rejectedFrameError),
        _context.NativeR16UnormTextureSupported && _context.NativeR16G16UnormTextureSupported,
        _uploader.ActiveUploadPath)
    {
        NativeR16UnormTextureSupported         = _context.NativeR16UnormTextureSupported,
        NativeR16UnormLinearFilterSupported    = _context.NativeR16UnormLinearFilterSupported,
        NativeR16G16UnormTextureSupported      = _context.NativeR16G16UnormTextureSupported,
        NativeR16G16UnormLinearFilterSupported = _context.NativeR16G16UnormLinearFilterSupported,
        PresentedFrameCount                    = PresentedFrameCount,
    };

    /// <summary>
    ///     <para>加载 Vulkan Loader、创建 Instance（Debug 构建启用验证层与调试回调）并枚举候选物理设备；不创建逻辑设备。</para>
    ///     <para>Loads the Vulkan loader, creates the instance (with validation layer and debug messenger in Debug builds) and enumerates candidate physical devices without creating a logical device.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         重复调用是幂等的。Debug 构建缺少验证层或必需扩展时抛出异常并写入 <see cref="VulkanDiagnostics.LastError" />，
    ///         以便宿主明确暂停验收。
    ///     </para>
    ///     <para>
    ///         Repeated calls are idempotent. In Debug builds a missing validation layer or required extension throws and
    ///         records <see cref="VulkanDiagnostics.LastError" /> so the host can explicitly pause validation.
    ///     </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    ///     <para>引擎已释放。</para>
    ///     <para>The engine has been disposed.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>Loader、扩展或物理设备不满足 Vulkan 1.1 要求。</para>
    ///     <para>The loader, extensions or physical devices do not satisfy the Vulkan 1.1 requirements.</para>
    /// </exception>
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;

        try
        {
            _context.Initialize();
            _initialized = true;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            throw;
        }
    }

    /// <summary>
    ///     <para>创建 Win32 呈现表面，按该表面的呈现能力建立或复用逻辑设备，然后建立 Swapchain、帧同步与渲染资源。</para>
    ///     <para>Creates the Win32 presentation surface, creates or reuses the logical device according to the surface's presentation capabilities, then creates the swapchain, frame synchronization and rendering resources.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>原生 Win32 表面句柄，<c>PrimaryHandle</c> 为 <c>HWND</c>，<c>SecondaryHandle</c> 为 <c>HINSTANCE</c>。</para>
    ///     <para>The native Win32 surface handle whose <c>PrimaryHandle</c> is the <c>HWND</c> and <c>SecondaryHandle</c> is the <c>HINSTANCE</c>.</para>
    /// </param>
    /// <param name="pixelWidth">
    ///     <para>输出表面的物理宽度（像素），必须为正。</para>
    ///     <para>Physical width of the output surface in pixels; must be positive.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>输出表面的物理高度（像素），必须为正。</para>
    ///     <para>Physical height of the output surface in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <para>句柄类型不是 Win32 或不满足非空约束。</para>
    ///     <para>The handle is not Win32 or does not satisfy the non-zero constraints.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>像素尺寸不是正数。</para>
    ///     <para>The pixel size is not positive.</para>
    /// </exception>
    public void AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfOffscreenDetachPending();

        if (HasOffscreenTarget)
            throw new InvalidOperationException("附着直出表面前须先分离离屏目标。");

        if (surface.Kind != NativeSurfaceKind.Win32)
        {
            throw new ArgumentException($"当前平台后端只支持 Win32 表面，实际为 {surface.Kind}。", nameof(surface));
        }

        if (!surface.IsValid) throw new ArgumentException("原生 Win32 表面句柄无效。", nameof(surface));
        if (pixelWidth <= 0) throw new ArgumentOutOfRangeException(nameof(pixelWidth), "物理像素宽度必须为正。");
        if (pixelHeight <= 0) throw new ArgumentOutOfRangeException(nameof(pixelHeight), "物理像素高度必须为正。");

        Initialize();
        if (!_context.Win32SurfaceEnabled)
            throw new NotSupportedException("直出需要 Windows 及 VK_KHR_surface、VK_KHR_win32_surface 实例扩展。");

        // 重新附着时先释放旧表面资源；设备在呈现能力兼容时保留复用。
        if (_surface.IsNotNull) DetachSurface();

        try
        {
            nint hinstance = surface.SecondaryHandle != nint.Zero ? surface.SecondaryHandle : GetModuleHandleW(0);
            CreateSurface(hinstance, surface.PrimaryHandle);
            EnsureDevice();
            CreatePresentationResources((uint)pixelWidth, (uint)pixelHeight);

            ResetFrameStateForAttachment();
            _recreateRequested = false;
            _hasPendingResize = false;
            _newSwapchainAwaitingFirstPresent = true;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            ReleasePresentationResources();
            DestroySurface();
            throw;
        }
    }

    /// <summary>
    ///     <para>停止帧推进并释放与当前表面绑定的呈现资源，随后销毁 <c>VkSurfaceKHR</c>；逻辑设备保留以便重新附着复用。</para>
    ///     <para>Stops frame progression and releases the presentation resources bound to the current surface, then destroys the <c>VkSurfaceKHR</c>; the logical device is retained for reuse on reattachment.</para>
    /// </summary>
    public void DetachSurface()
    {
        if (_disposed) return;

        // 离屏目标附着期间没有直出表面，不能顺带释放离屏模式的渲染器与上传绑定。
        if (HasOffscreenTarget || _offscreenDetachTask is { IsCompleted: false }) return;

        _frameFailed = false;
        _recreateRequested = false;
        _hasPendingResize = false;
        _newSwapchainAwaitingFirstPresent = false;

        if (_context.HasDevice) _context.DeviceApi.vkDeviceWaitIdle();

        ReleasePresentationResources();
        DestroySurface();
    }

    /// <summary>
    ///     <para>提交一帧 CPU 侧视频数据到引擎内部紧凑暂存缓冲；可在附着表面前或分离期间调用，返回后调用方可立即复用源缓冲。</para>
    ///     <para>Submits a CPU-side video frame into internal compact staging storage; safe to call before surface attachment or while detached, and source buffers may be reused immediately on return.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待提交的视频帧元数据与多平面像素视图。</para>
    ///     <para>Video frame metadata and multi-plane pixel views to submit.</para>
    /// </param>
    /// <exception cref="ObjectDisposedException">
    ///     <para>引擎已释放。</para>
    ///     <para>The engine has been disposed.</para>
    /// </exception>
    public void SubmitFrame(VideoFrameData frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (ratio, chromaLocation) = _nextFrameMetadata;
        _nextFrameMetadata = default;
        _uploader.SubmitFrame(frame, ratio, chromaLocation);
        _waitingForNewFrame = false;
    }

    /// <summary>
    ///     <para>获取当前样本宽高比（SAR），已约分；(0, 0) 表示未知，按 1:1 布局。</para>
    ///     <para>Gets the current sample aspect ratio (SAR) in reduced form; (0, 0) means unknown and is laid out as 1:1.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         调用契约与 <see cref="SubmitFrame" /> 相同：属于同一条串行调用路径，不做跨线程同步。宽高比只在每帧录制时参与内容矩形计算，
    ///         不改变帧的存储宽高、上传范围与源纹理，变更本身不触发任何 GPU 资源重建。
    ///     </para>
    ///     <para>
    ///         Shares the call contract of <see cref="SubmitFrame" />: one serial call path without cross-thread synchronization. The ratio only
    ///         takes part in the content rectangle of each recorded frame; it never changes the stored dimensions, upload range, or source
    ///         textures of a frame, and changing it triggers no GPU resource rebuild.
    ///     </para>
    /// </remarks>
    internal (int Numerator, int Denominator) SampleAspectRatio => _uploader.SampleAspectRatio;

    private ((int Numerator, int Denominator) Ratio, string? ChromaLocation) _nextFrameMetadata;

    /// <summary>
    ///     <para>仅为下一次提交设置样本宽高比与色度位置，提交失败也会消耗设置。</para>
    ///     <para>Sets the sample aspect ratio and chroma location for one submission attempt, even if it fails.</para>
    /// </summary>
    /// <param name="numerator">
    ///     <para>样本宽高比的分子。</para>
    ///     <para>Numerator of the sample aspect ratio.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>样本宽高比的分母。</para>
    ///     <para>Denominator of the sample aspect ratio.</para>
    /// </param>
    /// <param name="chromaLocation">
    ///     <para>色度采样位置，缺失时按居中处理。</para>
    ///     <para>Chroma sample location, defaulting to centered sampling.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="numerator" /> 与 <paramref name="denominator" /> 既不同时为 0，也不同时为正数。</para>
    ///     <para><paramref name="numerator" /> and <paramref name="denominator" /> are neither both 0 nor both positive.</para>
    /// </exception>
    internal void SetSampleAspectRatio(int numerator, int denominator, string? chromaLocation = null) =>
        _nextFrameMetadata = (DisplayAspectMath.Normalize(numerator, denominator), chromaLocation);

    /// <summary>
    ///     <para>在设备与呈现目标均就绪时推进一帧；尚未就绪时静默返回；致命错误记录诊断后抛出，由宿主停止帧调度。</para>
    ///     <para>Advances one frame when both the device and presentation target are ready; returns silently when they are not, and throws after recording diagnostics on fatal errors so the host stops frame scheduling.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         尺寸变更与 Swapchain 失效在这里合并处理：先等待设备空闲并回收旧呈现资源，再按最新尺寸重建。
    ///         旧 Swapchain 及其呈现 Semaphore 保留在 Swapchain 的退役列表中，直到新 Swapchain 首次呈现成功后回收；
    ///         若在成功获取图像后、提交前发生致命错误，该帧槽的图像获取 Semaphore 无法再复用，因此引擎停止后续帧调度。
    ///     </para>
    ///     <para>
    ///         Size changes and swapchain invalidation are merged here: wait for device idle, release old presentation
    ///         resources, then rebuild at the latest size. The old swapchain and its present semaphores stay in the
    ///         swapchain's retired list until the new swapchain presents successfully for the first time. If a fatal error
    ///         happens after a successful image acquire but before submission, that slot's acquire semaphore can no longer
    ///         be reused, so the engine stops scheduling further frames.
    ///     </para>
    ///     <para>
    ///         致命错误记录诊断后抛出并停止后续帧调度。仅因当前帧的参数或尺寸与设备能力不兼容（例如超出纹理尺寸上限）
    ///         导致的源资源重建失败属于单帧错误：照常记录 <see cref="VulkanDiagnostics.LastError" /> 并抛出，但引擎不锁死，
    ///         调用方提交合法新帧后即可恢复渲染。
    ///     </para>
    ///     <para>
    ///         Fatal errors are recorded, thrown, and stop further frame scheduling. A source-resource rebuild failure caused
    ///         only by the current frame's parameters or dimensions being incompatible with device capabilities (for example
    ///         exceeding the maximum texture size) is a per-frame error: <see cref="VulkanDiagnostics.LastError" /> is recorded
    ///         and the exception is thrown, but the engine is not locked and rendering recovers once the caller submits a valid frame.
    ///     </para>
    /// </remarks>
    public void RenderFrame()
    {
        ThrowIfOffscreenDetachPending();
        if (HasOffscreenTarget)
            throw new InvalidOperationException("离屏呈现目标附着期间不能调用 RenderFrame。");

        if (_disposed || _frameFailed) return;

        VulkanSwapchain? swapchain = _swapchain;
        VulkanFrameSync? frameSync = _frameSync;
        VulkanRenderer? renderer = _renderer;
        if (swapchain is null || frameSync is null || renderer is null) return;
        if (_surface.IsNull || !_context.HasDevice) return;

        // 设备被标记为不可用后可能仍有完成态未确认的在途工作：停止帧推进并锁死，等待宿主重新附着表面。
        if (_context.IsDeviceUnusable)
        {
            _frameFailed = true;
            return;
        }

        bool rebuild = _recreateRequested || _hasPendingResize;
        if (_waitingForNewFrame && (!rebuild || !_targetHasVideoFrame)) return;

        // 每次新提交都可能再次被拒。先确认源帧可以绘制，再消耗最新尺寸请求，避免退役无法呈现的新链。
        if (!TryEnsureSourceResources(renderer)) return;
        if (rebuild && !RecreateSwapchain(swapchain, renderer)) return;

        int slot = _frameIndex & 1;
        _frameIndex = _frameIndex == int.MaxValue ? 0 : _frameIndex + 1;

        VkDeviceApi deviceApi = _context.DeviceApi;
        VkSwapchainKHR swapchainHandle = swapchain.Handle;

        // 外部着色器快照在这里交给渲染器：只比较引用，世代未变时不触发任何重建。
        renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));

        // 先等待该槽上次提交完成，保证图像获取 Semaphore 没有被未完成的等待操作引用。
        try
        {
            frameSync.WaitForFrame(slot);
        }
        catch (InvalidOperationException exception)
        {
            // 等待 Fence 失败通常意味着设备丢失，记录后停止后续帧调度。
            _frameFailed = true;
            _lastError = exception.Message;
            throw;
        }

        // Hook 的 OUTPUT_size 必须取重建后实际生效的目标尺寸。
        if (!TryEnsureHookGraph(renderer)) return;

        VkResult acquireResult = deviceApi.vkAcquireNextImageKHR(
            swapchainHandle, ulong.MaxValue, frameSync.ImageAvailableSemaphore(slot), VkFence.Null, out uint imageIndex);

        if (acquireResult == VkResult.ErrorOutOfDateKHR)
        {
            // Fence 尚未重置，保持可用；下一次 RenderFrame 先重建 Swapchain。
            _recreateRequested = true;
            return;
        }

        if (acquireResult != VkResult.Success && acquireResult != VkResult.SuboptimalKHR)
        {
            FailFrameAndThrow(acquireResult, "获取 Swapchain 图像");
            return;
        }

        if (acquireResult == VkResult.SuboptimalKHR) _recreateRequested = true;

        VkCommandBuffer commandBuffer = frameSync.CommandBuffer(slot);

        VkResult recordResult = deviceApi.vkResetCommandBuffer(commandBuffer, VkCommandBufferResetFlags.None);
        if (recordResult == VkResult.Success)
        {
            recordResult = deviceApi.vkBeginCommandBuffer(commandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);
        }

        if (recordResult != VkResult.Success)
        {
            FailFrameAndThrow(recordResult, "录制渲染命令");
            return;
        }

        // 呈现边界布局由引擎负责：渲染器的 Swapchain Pass 首尾都停留在 COLOR_ATTACHMENT_OPTIMAL。
        int uploadCopies = 0;
        if (_uploader.HasSubmittedFrame)
        {
            UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(commandBuffer, slot, out uploadCopies);
            swapchain.RecordAcquireTransition(commandBuffer, imageIndex);
            renderer.Render(commandBuffer, slot, swapchain.Extent, imageIndex, in binding, _renderOptions);
            swapchain.RecordPresentTransition(commandBuffer, imageIndex);
        }
        else
        {
            swapchain.RecordAcquireTransition(commandBuffer, imageIndex);
            renderer.RenderEmpty(commandBuffer, swapchain.Extent, imageIndex);
            swapchain.RecordPresentTransition(commandBuffer, imageIndex);
        }

        VkResult endResult = deviceApi.vkEndCommandBuffer(commandBuffer);
        if (endResult != VkResult.Success)
        {
            FailFrameAndThrow(endResult, "结束命令缓冲录制");
            return;
        }

        // Fence 紧邻提交前重置：获取或录制失败时该槽 Fence 保持可用。
        VkResult fenceResult = frameSync.ResetFence(slot);
        if (fenceResult != VkResult.Success)
        {
            FailFrameAndThrow(fenceResult, "重置帧槽 Fence");
            return;
        }

        VkSemaphore imageAvailable = frameSync.ImageAvailableSemaphore(slot);
        VkSemaphore presentSemaphore = swapchain.PresentSemaphores[imageIndex];
        VkPipelineStageFlags waitStage = VkPipelineStageFlags.ColorAttachmentOutput;
        VkSubmitInfo submitInfo = new()
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &imageAvailable,
            pWaitDstStageMask = &waitStage,
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &presentSemaphore,
        };

        VkResult submitResult = deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, frameSync.InFlightFence(slot));
        if (submitResult != VkResult.Success)
        {
            // 提交失败时 Fence 不会再被发信号，记录错误并抛出，由宿主停止帧调度以免后续无限等待。
            FailFrameAndThrow(submitResult, "提交渲染命令");
            return;
        }

        RecordSubmittedCopies(uploadCopies, 0);
        VkResult presentResult = deviceApi.vkQueuePresentKHR(
            _context.PresentQueue, presentSemaphore, swapchainHandle, imageIndex);

        if (presentResult == VkResult.Success || presentResult == VkResult.SuboptimalKHR)
        {
            // 两种结果都表示图像已提交给呈现引擎，下一次获取该图像时源布局为 PRESENT_SRC_KHR。
            RecordSuccessfulFrame(renderer.HookCompilerError);
            PresentedFrameCount++;
            swapchain.MarkImagePresented(imageIndex);
            if (presentResult == VkResult.SuboptimalKHR) _recreateRequested = true;

            if (!_newSwapchainAwaitingFirstPresent) return;

            // 新 Swapchain 首次呈现成功，退役的旧 Swapchain 及其呈现 Semaphore 已经安全。
            _newSwapchainAwaitingFirstPresent = false;
            swapchain.CollectRetired();
            return;
        }

        if (presentResult == VkResult.ErrorOutOfDateKHR)
        {
            _recreateRequested = true;
            return;
        }

        FailFrameAndThrow(presentResult, "呈现 Swapchain 图像");
    }

    /// <summary>
    ///     <para>记录新的物理像素尺寸并合并重建请求；实际重建在下一帧 <see cref="RenderFrame" /> 中执行。</para>
    ///     <para>Records the new physical pixel size and coalesces a rebuild request; the actual rebuild happens on the next <see cref="RenderFrame" />.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的物理宽度（像素），非正值会被忽略。</para>
    ///     <para>New physical width in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的物理高度（像素），非正值会被忽略。</para>
    ///     <para>New physical height in pixels; non-positive values are ignored.</para>
    /// </param>
    public void Resize(int pixelWidth, int pixelHeight)
    {
        if (_disposed) return;
        ThrowIfOffscreenDetachPending();
        if (pixelWidth <= 0 || pixelHeight <= 0) return;
        if (_readbackTarget is not null) throw new InvalidOperationException("请先异步分离回读目标，再附着最新尺寸。");

        // 共享模式在录制前完成重建，宿主每次尺寸变化都会重新导入槽位，因此这里同步执行。
        if (IsSharedTargetAttached)
        {
            ResizeSharedTarget(pixelWidth, pixelHeight);
            return;
        }

        // 多次尺寸变化只保留最新一次，避免逐帧重建 Swapchain。
        _pendingWidth = (uint)pixelWidth;
        _pendingHeight = (uint)pixelHeight;
        _hasPendingResize = true;
    }

    /// <summary>
    ///     <para>停止帧推进并等待设备空闲，随后按渲染器、Swapchain、帧同步、逻辑设备、调试回调、Instance、Loader 的顺序释放全部资源；共享目标附着时先行分离。</para>
    ///     <para>Stops frame progression, waits for device idle, then releases every resource in renderer, swapchain, frame synchronization, logical device, debug messenger, instance and loader order; an attached shared target is detached first.</para>
    /// </summary>
    /// <remarks>
    ///     <para>宿主必须先归还所有共享帧令牌并释放导入图像。分离中或共享目标完成态未确认时抛出异常，保留资源供重试。</para>
    ///     <para>The host must first return all shared frame tokens and release imported images. In-progress detach or unconfirmed shared work throws and retains resources for a retry.</para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        ThrowIfOffscreenDetachPending();

        if (HasOffscreenTarget)
        {
            BeginOffscreenDetach();
            FinishOffscreenDetach(WaitForOffscreenSubmissions(), disposing: true);
        }
        else if (_context.HasDevice) _context.DeviceApi.vkDeviceWaitIdle();

        _disposed = true;
        _frameFailed = true;

        ReleasePresentationResources();
        DestroySurface();
        _uploader.Dispose();
        _context.Dispose();

        _initialized = false;
    }

    private void CreateSurface(nint hinstance, nint hwnd)
    {
        VkWin32SurfaceCreateInfoKHR createInfo = new() { hinstance = hinstance, hwnd = hwnd };
        VkSurfaceKHR surface = VkSurfaceKHR.Null;
        VulkanApi.CheckResult(_context.InstanceApi.vkCreateWin32SurfaceKHR(in createInfo, out surface), "创建 Win32 呈现表面失败。");
        _surface = surface;
    }

    private void EnsureDevice()
    {
        // 已被标记为不可用的设备（丢失或在途资源完成态无法确认）不得复用：与不兼容新表面的设备一样整体重建。
        // 物理设备支持交换链不等于逻辑设备启用了它：共享合成路径建出的设备没有 VK_KHR_swapchain，必须重建。
        if (_context.HasDevice &&
            !_context.IsDeviceUnusable &&
            _context.HasEnabledDeviceExtension(SwapchainDeviceExtensionName) &&
            _context.IsDeviceCompatibleWith(_surface))
        {
            return;
        }

        if (_context.HasDevice)
        {
            // ReleasePresentationResources 在设备不可用时已尝试销毁它；否则先回收全部设备侧资源再销毁逻辑设备。
            // 完成态仍无法确认时 DestroyDevice 上抛，此时呈现资源已全部释放，设备与登记的在途资源留待下次释放。
            ReleasePresentationResources();
            _context.DestroyDevice();
        }

        try
        {
            _context.InitializeDevice(_surface);
        }
        catch
        {
            // 设备创建失败后不能保留半初始化的队列状态，交给上层统一清理。
            _context.DestroyDevice();
            throw;
        }
    }

    private void CreatePresentationResources(uint pixelWidth, uint pixelHeight)
    {
        VulkanSwapchain swapchain = new(_context);
        swapchain.Create(_surface, pixelWidth, pixelHeight);
        _swapchain = swapchain;

        _frameSync = new VulkanFrameSync(_context);
        _renderer = new VulkanRenderer(_context, swapchain);

        // 新渲染器的 hook 世代从"未建图"开始：把当前快照先交过去，首帧就会按需建图。
        _renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));

        // 蓝噪声抖动查找表每次挂载只上传一次；放在 _renderer 登记之后，上传失败时由统一的释放路径销毁已创建的句柄。
        _renderer.UploadStaticResources();

        _renderer.CreateSwapchainResources();
        _uploader.AttachDevice(_context, _renderer.YuvDescriptorSetLayout);
    }

    private bool RecreateSwapchain(VulkanSwapchain swapchain, VulkanRenderer renderer)
    {
        uint width = _hasPendingResize ? _pendingWidth : swapchain.Extent.width;
        uint height = _hasPendingResize ? _pendingHeight : swapchain.Extent.height;
        if (width == 0 || height == 0)
        {
            _hasPendingResize = false;
            _recreateRequested = false;
            return false;
        }

        // 窗口刚最小化时表面 currentExtent 可能已变为 0×0；延后到恢复非零尺寸再重建，避免把 Swapchain 置入永久失败态。
        if (!swapchain.HasPresentableExtent(_surface, width, height))
        {
            _recreateRequested = true;
            return false;
        }

        VkResult idleResult = _context.DeviceApi.vkDeviceWaitIdle();
        if (idleResult != VkResult.Success)
        {
            FailFrameAndThrow(idleResult, "等待设备空闲以重建 Swapchain");
            return false;
        }

        // 帧缓冲与纹理池按旧尺寸分配，必须先于 Swapchain 重建释放。
        renderer.DestroySwapchainResources();

        try
        {
            swapchain.Rebuild(_surface, width, height);
            renderer.CreateSwapchainResources();
        }
        catch (Exception exception)
        {
            // 重建失败通常是设备丢失或表面失效，继续重试只会形成每帧失败循环，交由宿主停止调度。
            _frameFailed = true;
            _lastError = exception.Message;
            throw;
        }

        _hasPendingResize = false;
        _recreateRequested = false;
        _newSwapchainAwaitingFirstPresent = true;
        ResetTargetFrameState();
        return true;
    }

    private void ReleasePresentationResources()
    {
        // 先释放上传器 GPU 资源并解除设备与布局引用（保留 CPU 暂存帧以供重挂表面恢复），再释放渲染器、Swapchain 与帧同步对象。
        _uploader.DetachDevice();

        // 渲染器持有尺寸相关的 Framebuffer 与纹理池，必须先于 Swapchain 释放。
        _renderer?.Dispose();
        _renderer = null;
        _frameError = null;

        _swapchain?.Dispose();
        _swapchain = null;

        _frameSync?.Dispose();
        _frameSync = null;

        // 设备已被标记为不可用（丢失或在途资源完成态无法确认）：子对象全部释放后最后销毁逻辑设备，避免被后续挂载复用；仍无法确认时保留设备与登记的资源等待下次释放。
        if (_context.HasDevice && _context.IsDeviceUnusable)
        {
            try { _context.DestroyDevice(); }
            catch (InvalidOperationException exception) { _lastError = exception.Message; }
        }
    }

    private void DestroySurface()
    {
        if (_surface.IsNull) return;

        _context.InstanceApi.vkDestroySurfaceKHR(_surface);
        _surface = VkSurfaceKHR.Null;
    }

    /// <summary>
    ///     <para>在 GPU 空闲时重建上传资源和 Hook 图。离屏目标拒绝当前源帧时返回 false，禁止继续录制。</para>
    ///     <para>Rebuilds upload resources and the hook graph while idle. Returns false to prevent recording a rejected offscreen frame.</para>
    /// </summary>
    private bool TryEnsureFrameGpuResources(VulkanRenderer renderer) =>
        TryEnsureSourceResources(renderer) && TryEnsureHookGraph(renderer);

    /// <summary>
    ///     <para>在替换呈现目标之前准备上传和源尺寸资源，拒帧时保留当前目标。</para>
    ///     <para>Prepares upload and source-size resources before replacing the presentation target, preserving it on rejection.</para>
    /// </summary>
    private bool TryEnsureSourceResources(VulkanRenderer renderer)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        // 帧格式、分辨率或 10-bit 回退路径变化时，在录制前同步等待 GPU 空闲并重建源资源。
        if (_uploader.HasSubmittedFrame && _uploader.NeedsGpuRebuild())
        {
            VkResult idleResult = HasOffscreenTarget ? WaitForOffscreenSubmissions() : deviceApi.vkDeviceWaitIdle();
            if (idleResult != VkResult.Success)
            {
                FailFrameAndThrow(idleResult, "等待设备空闲以重建视频帧上传资源");
                return false;
            }

            try
            {
                _uploader.RebuildGpuResources();
                VideoFrameDescriptor submitted = _uploader.SubmittedDescriptor;
                renderer.EnsureSourceResources((uint)submitted.Width, (uint)submitted.Height);
            }
            catch (Exception exception)
            {
                // 重建中途失败时上传器与渲染器都已自行回滚；这里再释放上传器侧可能已建成的资源，
                // 让两侧簿记一致回到"源资源缺失"，下一次合法帧会重新进入本分支而不是拿旧簿记继续录制。
                _uploader.ReleaseGpuResources();
                if (RecordFrameRebuildFailure(exception, HasOffscreenTarget)) return false;
                throw;
            }

            // 源域图像与上传器描述符集都换了新对象，旧渲染图引用已悬垂，必须一并重建。
            renderer.InvalidateHookGraph();
        }

        renderer.SampleAspectRatio = SampleAspectRatio;
        return true;
    }

    /// <summary>
    ///     <para>在目标尺寸确定后按需重建着色器图。</para>
    ///     <para>Rebuilds the shader graph as needed once the target extent is known.</para>
    /// </summary>
    private bool TryEnsureHookGraph(VulkanRenderer renderer)
    {
        // 外部着色器渲染图在 GPU 空闲期重建：失败只记录诊断并回退直通，不中断帧调度。
        if (_uploader.HasSubmittedFrame && renderer.NeedsHookGraphRebuild(_renderOptions.DebandEnabled))
        {
            VkResult hookIdleResult = HasOffscreenTarget ? WaitForOffscreenSubmissions() : _context.DeviceApi.vkDeviceWaitIdle();
            if (hookIdleResult != VkResult.Success)
            {
                FailFrameAndThrow(hookIdleResult, "等待设备空闲以重建外部着色器渲染图");
                return false;
            }

            renderer.RebuildHookGraph(_renderOptions.DebandEnabled);
        }

        return true;
    }

    /// <summary>
    ///     <para>附着成功后复位设备和目标状态，保留最后一次拒帧的诊断。</para>
    ///     <para>Resets device and target state on attachment while preserving the last rejection diagnostic.</para>
    /// </summary>
    private void ResetFrameStateForAttachment()
    {
        _lastError = null;
        _frameError = null;
        _frameFailed = false;
        ResetTargetFrameState();
    }

    /// <summary>
    ///     <para>新目标优先尝试待提交帧，其次重绘已提交帧。没有有效帧可恢复时保持等待。</para>
    ///     <para>A new target tries pending input first, then the committed frame. With no valid frame to restore it keeps waiting.</para>
    /// </summary>
    private void ResetTargetFrameState()
    {
        _targetHasVideoFrame = false;
        _waitingForNewFrame = _rejectedFrameError is not null && !_uploader.HasSubmittedFrame;
    }

    /// <summary>
    ///     <para>只有新输入成功提交后才解除拒帧诊断。重挂后重绘旧帧不算新输入。</para>
    ///     <para>Clears rejection diagnostics only on successful new input, excluding redraws after reattachment.</para>
    /// </summary>
    private void RecordSuccessfulFrame(string? compilerError)
    {
        if (_uploader.CommitPendingFrame()) _rejectedFrameError = null;
        _targetHasVideoFrame = _uploader.HasSubmittedFrame;
        _frameError = _rejectedFrameError ?? compilerError;
    }

    /// <summary>
    ///     <para>回滚不兼容的源帧并停止重试。离屏跳帧，直出向宿主报告可恢复的拒帧异常。</para>
    ///     <para>Rolls back incompatible input and stops retries. Offscreen targets skip it and direct presentation signals a recoverable rejection.</para>
    /// </summary>
    internal bool RecordFrameRebuildFailure(Exception exception, bool offscreen)
    {
        if (exception is NotSupportedException or ArgumentException)
        {
            // 仅空白目标需要在下一拍重绘旧帧。旧帧本身也被拒绝时不能反复重建。
            bool restored = _uploader.RejectPendingFrame();
            _waitingForNewFrame = _targetHasVideoFrame || !restored;
            _rejectedFrameError = exception.Message;
            _frameError = null;
            if (!offscreen) throw new FrameRejectedException(exception);
            return true;
        }

        _lastError = exception.Message;
        _frameFailed = true;
        return false;
    }

    // 错误路径允许分配；热路径正常执行时不会进入。
    private void FailFrame(VkResult result, string operation)
    {
        _frameFailed = true;
        _lastError = $"{operation}失败：{result}。";
        if (HasOffscreenTarget && result == VkResult.ErrorDeviceLost) MarkOffscreenDeviceLost();
    }

    // 需要宿主感知的致命错误：记录诊断后交由 CheckResult 抛出，使帧调度停止。
    private void FailFrameAndThrow(VkResult result, string operation)
    {
        FailFrame(result, operation);
        if (HasOffscreenTarget) throw new VkException(result, _lastError!);
        VulkanApi.CheckResult(result, _lastError!);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandleW(nint moduleName);
}
