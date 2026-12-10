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
public sealed unsafe partial class VulkanRenderEngine : ISharedTextureRenderEngine
{
    private const string Backend = "Vulkan 1.1 (Win32)";

    // 直出设备必须启用了交换链扩展；共享兼容设备不启用它，因此模式切回时必须先重建逻辑设备。
    private const string SwapchainDeviceExtensionName = "VK_KHR_swapchain";

    private const string ConsumerFrameFailedMessage = "UI 合成器未能完成共享纹理帧的提交，该槽位已停止复用。";
    private const uint SharedMutexTimeoutMilliseconds = 100;
    private const ulong SharedFenceTimeoutNanoseconds = 2_000_000_000;

    private readonly VulkanContext _context = new();
    private readonly StagingFrameUploader _uploader;

    private VideoRenderOptions _renderOptions = VideoRenderOptions.Default;
    private VkSurfaceKHR _surface = VkSurfaceKHR.Null;
    private VulkanSwapchain? _swapchain;
    private VulkanFrameSync? _frameSync;
    private VulkanRenderer? _renderer;
    private VulkanSharedTextureTarget? _sharedTarget;
    private VkFence[] _sharedSlotFences = Array.Empty<VkFence>();
    private VkCommandPool _sharedCommandPool = VkCommandPool.Null;
    private VkCommandBuffer[] _sharedCommandBuffers = Array.Empty<VkCommandBuffer>();
    private bool[] _sharedSlotSubmitted = Array.Empty<bool>();
    private VkFence _sharedLastSubmittedFence;
    private Task? _sharedDetachTask;
    private bool _sharedDeviceLost;
    private GpuAdapterIdentity _sharedAdapter;
    private string? _lastError;
    private uint _pendingWidth;
    private uint _pendingHeight;
    private int _frameIndex;
    // 快照通过 Volatile.Read 读取、Interlocked.CompareExchange 发布；字段本身不加 volatile，才能以 ref 形式交给这些原子操作。
    private HookShaderSet _hookSnapshot = HookShaderSet.Empty;
    private long _sharedFrameCount;

    // 每附着一次共享目标就取一个新值作为新环的起始世代，使旧附着的在途令牌无法匹配到新环。
    private long _sharedGenerationSeed;
    private bool _initialized;
    private bool _hasPendingResize;
    private bool _recreateRequested;
    private bool _newSwapchainAwaitingFirstPresent;
    private bool _frameFailed;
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
        _lastError ?? _context.LastError ?? _context.FirstValidationError,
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
        ThrowIfSharedDetachPending();

        if (IsSharedTargetAttached)
            throw new InvalidOperationException("共享目标附着期间不能附着直出表面，请先 DetachSharedTarget。");

        if (surface.Kind != NativeSurfaceKind.Win32)
        {
            throw new ArgumentException($"当前平台后端只支持 Win32 表面，实际为 {surface.Kind}。", nameof(surface));
        }

        if (!surface.IsValid) throw new ArgumentException("原生 Win32 表面句柄无效。", nameof(surface));
        if (pixelWidth <= 0) throw new ArgumentOutOfRangeException(nameof(pixelWidth), "物理像素宽度必须为正。");
        if (pixelHeight <= 0) throw new ArgumentOutOfRangeException(nameof(pixelHeight), "物理像素高度必须为正。");

        Initialize();

        // 重新附着时先释放旧表面资源；设备在呈现能力兼容时保留复用。
        if (_surface.IsNotNull) DetachSurface();

        try
        {
            nint hinstance = surface.SecondaryHandle != nint.Zero ? surface.SecondaryHandle : GetModuleHandleW(0);
            CreateSurface(hinstance, surface.PrimaryHandle);
            EnsureDevice();
            CreatePresentationResources((uint)pixelWidth, (uint)pixelHeight);

            _frameFailed = false;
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

        // 共享目标附着期间没有直出表面；分离入口保持幂等，不能顺带释放共享模式的渲染器与上传绑定。
        if (IsSharedTargetAttached || _sharedDetachTask is { IsCompleted: false }) return;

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
        _uploader.SubmitFrame(frame);
    }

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
        ThrowIfSharedDetachPending();
        if (IsSharedTargetAttached)
            throw new InvalidOperationException("共享目标附着期间不能调用 RenderFrame，请改用 RenderSharedFrame。");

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

        if (_recreateRequested || _hasPendingResize)
        {
            if (!RecreateSwapchain(swapchain, renderer)) return;

            swapchain = _swapchain;
            if (swapchain is null) return;
        }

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

        // 帧格式、分辨率或 10-bit 回退路径变化时，在获取图像与录制前同步等待 GPU 空闲并重建源资源。
        EnsureFrameGpuResources(renderer);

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
        if (_uploader.HasSubmittedFrame)
        {
            UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(commandBuffer, slot);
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

        VkResult presentResult = deviceApi.vkQueuePresentKHR(
            _context.PresentQueue, presentSemaphore, swapchainHandle, imageIndex);

        if (presentResult == VkResult.Success || presentResult == VkResult.SuboptimalKHR)
        {
            // 两种结果都表示图像已提交给呈现引擎，下一次获取该图像时源布局为 PRESENT_SRC_KHR。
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
        ThrowIfSharedDetachPending();
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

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
        ThrowIfSharedDetachPending();

        if (_sharedTarget is not null)
        {
            BeginSharedDetach();
            FinishSharedDetach(WaitForSharedSubmissions(), disposing: true);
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
        return true;
    }

    private void ReleasePresentationResources()
    {
        // 先释放上传器 GPU 资源并解除设备与布局引用（保留 CPU 暂存帧以供重挂表面恢复），再释放渲染器、Swapchain 与帧同步对象。
        _uploader.DetachDevice();

        // 渲染器持有尺寸相关的 Framebuffer 与纹理池，必须先于 Swapchain 释放。
        _renderer?.Dispose();
        _renderer = null;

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

    // 直出与共享两条录制路径共用的帧资源维护段：上传器重建与 hook 建图都要求 GPU 空闲，失败语义也保持一致。
    private void EnsureFrameGpuResources(VulkanRenderer renderer)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        // 帧格式、分辨率或 10-bit 回退路径变化时，在录制前同步等待 GPU 空闲并重建源资源。
        if (_uploader.HasSubmittedFrame && _uploader.NeedsGpuRebuild())
        {
            VkResult idleResult = IsSharedTargetAttached ? WaitForSharedSubmissions() : deviceApi.vkDeviceWaitIdle();
            if (idleResult != VkResult.Success)
            {
                FailFrameAndThrow(idleResult, "等待设备空闲以重建视频帧上传资源");
                return;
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
                _lastError = exception.Message;
                if (!IsFrameScopedRebuildFailure(exception)) _frameFailed = true;
                throw;
            }

            // 源域图像与上传器描述符集都换了新对象，旧渲染图引用已悬垂，必须一并重建。
            renderer.InvalidateHookGraph();
        }

        // 外部着色器渲染图在 GPU 空闲期重建：失败只记录诊断并回退直通，不中断帧调度。
        if (_uploader.HasSubmittedFrame && renderer.NeedsHookGraphRebuild(_renderOptions.DebandEnabled))
        {
            VkResult hookIdleResult = IsSharedTargetAttached ? WaitForSharedSubmissions() : deviceApi.vkDeviceWaitIdle();
            if (hookIdleResult != VkResult.Success)
            {
                FailFrameAndThrow(hookIdleResult, "等待设备空闲以重建外部着色器渲染图");
                return;
            }

            renderer.RebuildHookGraph(_renderOptions.DebandEnabled);
        }
    }

    /// <summary>
    ///     <para>获取当前是否已附着共享纹理呈现目标。</para>
    ///     <para>Gets whether a shared texture presentation target is currently attached.</para>
    /// </summary>
    public bool IsSharedTargetAttached => _sharedTarget is { IsCreated: true };

    /// <summary>
    ///     <para>获取已提交到共享纹理槽位的累计帧数；跳帧与提交失败不计入。</para>
    ///     <para>Gets the cumulative number of frames submitted into shared texture slots; skipped frames and failed submissions are excluded.</para>
    /// </summary>
    public long SharedFrameCount => Volatile.Read(ref _sharedFrameCount);

    /// <summary>
    ///     <para>查询当前平台与驱动是否支持指定的共享句柄与同步类型组合；查询不抛异常，也不分配大对象。</para>
    ///     <para>Queries whether the current platform and driver support the specified shared handle and sync kind combination; the query neither throws nor allocates large objects.</para>
    /// </summary>
    /// <param name="handleKind">
    ///     <para>待查询的共享句柄类型；<see cref="SharedTextureHandleKind.None" /> 表示默认的 D3D11 NT 句柄。</para>
    ///     <para>Shared handle kind to query; <see cref="SharedTextureHandleKind.None" /> means the default D3D11 NT handle.</para>
    /// </param>
    /// <param name="syncKind">
    ///     <para>待查询的同步类型；<see cref="SharedTextureSyncKind.None" /> 表示默认的 Win32 Keyed Mutex。</para>
    ///     <para>Synchronization kind to query; <see cref="SharedTextureSyncKind.None" /> means the default Win32 keyed mutex.</para>
    /// </param>
    /// <returns>
    ///     <para>存在同时具备图形队列与外部内存、Keyed Mutex 扩展的候选物理设备，且本平台可加载 D3D11/DXGI 时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a candidate physical device provides a graphics queue plus the external memory and keyed mutex extensions and D3D11/DXGI are loadable on this platform.</para>
    /// </returns>
    public bool IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind)
    {
        if (_disposed) return false;
        if (handleKind is not (SharedTextureHandleKind.None or SharedTextureHandleKind.D3D11NtHandle)) return false;
        if (syncKind is not (SharedTextureSyncKind.None or SharedTextureSyncKind.Win32KeyedMutex)) return false;
        if (!D3D11TextureSharing.IsAvailable) return false;

        // 能力查询是宿主可随时调用的探测入口：扩展枚举失败按"不支持"回答，不把驱动的 VkResult 变成宿主侧异常。
        try
        {
            return _context.CanUseSharedTextures;
        }
        catch (VkException)
        {
            return false;
        }
    }

    /// <summary>
    ///     <para>获取共享纹理环使用的适配器标识；未附着时为 <see cref="GpuAdapterIdentity.Any" />。</para>
    ///     <para>Gets the adapter identity used by the shared texture ring, or <see cref="GpuAdapterIdentity.Any" /> when no target is attached.</para>
    /// </summary>
    internal GpuAdapterIdentity SharedAdapterIdentity => _sharedAdapter;

    /// <summary>
    ///     <para>按请求附着共享纹理呈现目标：按需建立共享兼容逻辑设备，创建纹理环、Stage 6 目标资源与逐槽同步对象。</para>
    ///     <para>Attaches a shared texture presentation target from the request, creating a shared-compatible logical device when needed plus the texture ring, Stage 6 target resources, and per-slot synchronization objects.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>目标尺寸、格式、首选句柄与同步类型、首选适配器及缓冲环大小。</para>
    ///     <para>Target size, format, preferred handle and sync kinds, preferred adapter, and ring size.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         宿主的 CPU 暂存帧、渲染选项与 <c>.hook</c> 快照在附着与分离期间保持不变，切回直出模式后可立即继续渲染。
    ///         任一创建步骤失败都会先释放已建成的半成品再抛出，不泄漏句柄。
    ///     </para>
    ///     <para>
    ///         The host's CPU staging frame, render options, and <c>.hook</c> snapshot survive attaching and detaching, so switching back
    ///         to direct mode resumes rendering immediately. Any failing creation step releases the partial resources before throwing.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="request" /> 未通过 <see cref="SharedTextureTargetRequest.Validate" />。</para>
    ///     <para><paramref name="request" /> fails <see cref="SharedTextureTargetRequest.Validate" />.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>共享目标已附着，或直出表面仍处于附着状态。</para>
    ///     <para>A shared target is already attached, or a direct surface is still attached.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>当前平台、驱动或适配器无法满足请求的句柄与同步组合。</para>
    ///     <para>The current platform, driver, or adapter cannot satisfy the requested handle and sync combination.</para>
    /// </exception>
    public void AttachSharedTarget(SharedTextureTargetRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfSharedDetachPending();
        request.Validate();

        if (_sharedTarget is not null)
            throw new InvalidOperationException("共享纹理目标已附着，请先调用 DetachSharedTarget。");

        if (_surface.IsNotNull)
            throw new InvalidOperationException("直出表面仍处于附着状态，请先调用 DetachSurface 再附着共享纹理目标。");

        EnsureInitializedForShared(request.PreferredAdapter);

        // 请求未指定适配器时由上下文报告当前物理设备，再作为合成器侧同一适配器的校验输入。
        GpuAdapterIdentity targetAdapter = request.PreferredAdapter.IsAny
            ? _context.GetDeviceAdapterIdentity()
            : request.PreferredAdapter;

        VulkanSharedTextureTarget? target = null;
        VulkanRenderer? renderer = null;

        try
        {
            target = new VulkanSharedTextureTarget(_context);

            // 世代号跨目标单调递增：上一个环可能在途持有旧令牌，新环必须从更大的世代起步才不会撞号。
            long initialGeneration = Math.Max(1, Interlocked.Increment(ref _sharedGenerationSeed));
            target.Create(request, targetAdapter, initialGeneration);

            VkImageView[] views = new VkImageView[target.SlotCount];
            for (int i = 0; i < views.Length; i++) views[i] = target.GetSlotView(i);

            renderer = new VulkanRenderer(_context, swapchain: null);
            renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));
            renderer.CreateTargetResources(target.VkTargetFormat,
                                           new VkExtent2D(target.Width, target.Height),
                                           views,
                                           external: true);

            // 蓝噪声抖动查找表每次附着只上传一次；渲染器已就地登记，失败时由下面的回滚路径销毁。
            renderer.UploadStaticResources();

            _uploader.AttachDevice(_context, renderer.YuvDescriptorSetLayout);
            CreateSharedSyncObjects(target.SlotCount);

            bool[] slotSubmitted = new bool[target.SlotCount];
            _renderer = renderer;
            _sharedTarget = target;
            _sharedAdapter = targetAdapter;
            _sharedSlotSubmitted = slotSubmitted;
            _frameFailed = false;
            _recreateRequested = false;
            _hasPendingResize = false;
            _newSwapchainAwaitingFirstPresent = false;
        }
        catch
        {
            // 半成品按"同步对象 → 上传器绑定 → 渲染器 → 纹理环"的逆序释放，再复位字段供宿主重试。
            DestroySharedSyncObjects();
            _uploader.DetachDevice();
            renderer?.Dispose();
            target?.Dispose();

            _renderer = null;
            _sharedTarget = null;
            _sharedSlotSubmitted = Array.Empty<bool>();
            _sharedAdapter = GpuAdapterIdentity.Any;
            throw;
        }
    }

    /// <summary>
    ///     <para>按新的物理像素尺寸重建共享纹理环与 Stage 6 目标资源，并递增帧令牌世代。</para>
    ///     <para>Rebuilds the shared texture ring and Stage 6 target resources at the new physical pixel size and advances the frame token generation.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的目标物理宽度（像素）；非正时直接忽略。</para>
    ///     <para>New physical target width in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的目标物理高度（像素）；非正时直接忽略。</para>
    ///     <para>New physical target height in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未附着共享目标、分离正在进行，或仍有消费者持有帧令牌。</para>
    ///     <para>No shared target is attached, detach is in progress, or consumers still hold frame tokens.</para>
    /// </exception>
    public void ResizeSharedTarget(int pixelWidth, int pixelHeight)
    {
        if (_disposed) return;
        ThrowIfSharedDetachPending();
        if (!IsSharedTargetAttached)
            throw new InvalidOperationException("尚未附着共享纹理目标，不能调整共享目标尺寸。");

        // 宿主最小化时会以 0×0 调用本方法，这里直接忽略，避免把纹理环置于非法尺寸。
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

        VulkanSharedTextureTarget target = _sharedTarget!;
        if ((uint)pixelWidth == target.Width && (uint)pixelHeight == target.Height) return;

        VulkanRenderer renderer = _renderer ?? throw new InvalidOperationException("共享渲染器尚未建立，不能调整共享目标尺寸。");
        RequireSharedConsumersReturned();

        VkResult waitResult = WaitForSharedSubmissions();
        if (waitResult != VkResult.Success) FailFrameAndThrow(waitResult, "等待共享呈现提交完成以调整尺寸");
        if (_context.IsDeviceUnusable) throw new InvalidOperationException("逻辑设备已不可用，须重新附着共享目标。");

        VulkanSharedTextureTarget? replacement = null;

        try
        {
            long nextGeneration = Interlocked.Increment(ref _sharedGenerationSeed);
            replacement = target.CreateResized(pixelWidth, pixelHeight, _sharedAdapter, nextGeneration);

            VkImageView[] views = new VkImageView[replacement.SlotCount];
            for (int i = 0; i < views.Length; i++) views[i] = replacement.GetSlotView(i);

            renderer.CreateTargetResources(replacement.VkTargetFormat,
                                           new VkExtent2D(replacement.Width, replacement.Height), views, external: true);
        }
        catch (Exception exception)
        {
            replacement?.Dispose();
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
            throw;
        }

        // 渲染器已切换帧缓冲，旧视图可释放。所有消费者已归还，回调只能忽略旧世代的令牌。
        _sharedTarget = replacement;
        Array.Clear(_sharedSlotSubmitted);
        target.Dispose();
    }

    /// <summary>
    ///     <para>分离共享纹理呈现目标并释放纹理环、导出句柄与逐槽同步对象；CPU 暂存帧、渲染选项与 <c>.hook</c> 快照保留。</para>
    ///     <para>Detaches the shared texture presentation target and releases the ring, exported handles, and per-slot synchronization objects while keeping the CPU staging frame, render options, and <c>.hook</c> snapshot.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>分离正在进行、还有消费者持有帧令牌，或 GPU 工作未确认终结。引擎保留共享目标及其资源。</para>
    ///     <para>Detach is in progress, consumers still hold frame tokens, or GPU completion is unconfirmed. The engine retains the shared target and its resources.</para>
    /// </exception>
    public void DetachSharedTarget()
    {
        ThrowIfSharedDetachPending();
        if (_sharedTarget is null) return;

        BeginSharedDetach();
        FinishSharedDetach(WaitForSharedSubmissions());
    }

    /// <summary>
    ///     <para>异步等待共享提交完成再分离目标。必须先归还全部帧令牌并释放导入图像。</para>
    ///     <para>Waits asynchronously for shared submissions to finish before detaching. Return all frame tokens and release imported images first.</para>
    /// </summary>
    /// <remarks>
    ///     <para>在渲染与目标管理的串行调用路径上发起。若有同步上下文，则在该上下文释放资源。分离期间的重复调用共用同一任务。</para>
    ///     <para>Start on the serial rendering and target-management path. Cleanup runs on the calling synchronization context when available. Repeated calls during a detach share its task.</para>
    /// </remarks>
    public Task DetachSharedTargetAsync()
    {
        if (_sharedDetachTask is { IsCompleted: false } pending) return pending;
        if (_sharedTarget is null) return Task.CompletedTask;

        BeginSharedDetach();
        TaskScheduler scheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();

        _sharedDetachTask = Task.Run(WaitForSharedSubmissions).ContinueWith(
            wait => FinishSharedDetach(wait.GetAwaiter().GetResult()), CancellationToken.None, TaskContinuationOptions.None, scheduler);
        return _sharedDetachTask;
    }

    /// <summary>
    ///     <para>获取本次附着导出的全部槽位描述，供宿主在合成器中各导入一次；未附着时返回空数组。</para>
    ///     <para>Gets the slot descriptions exported by the current attach so the host can import each once; returns an empty array when detached.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出槽位只读列表。</para>
    ///     <para>A read-only list of exported slots ordered by slot index.</para>
    /// </returns>
    public IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()
    {
        ThrowIfSharedDetachPending();
        VulkanSharedTextureTarget? target = _sharedTarget;
        return target is { IsCreated: true } ? target.GetSlotExports() : Array.Empty<SharedTextureSlotExport>();
    }

    /// <summary>
    ///     <para>录制并提交一帧到空闲共享槽位；没有空闲槽位、设备不可用或早期录制失败时返回 <see cref="SharedTextureFrameToken.Invalid" /> 并跳帧。</para>
    ///     <para>Records and submits one frame into a free shared slot; returns <see cref="SharedTextureFrameToken.Invalid" /> and skips the frame when no slot is free, the device is unusable, or early recording fails.</para>
    /// </summary>
    /// <returns>
    ///     <para>指向被写入槽位的有效令牌，或表示跳帧的 <see cref="SharedTextureFrameToken.Invalid" />。</para>
    ///     <para>A valid token pointing at the written slot, or <see cref="SharedTextureFrameToken.Invalid" /> when the frame is skipped.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         稳态零托管堆分配：命令缓冲、槽位 Fence 与 Keyed Mutex 键全部来自预分配对象或栈上局部变量。帧资源维护
    ///         （上传器重建、hook 建图）若需重建会等待设备空闲，属于非稳态路径。
    ///     </para>
    ///     <para>
    ///         Steady state allocates nothing on the managed heap: command buffers, slot fences, and keyed mutex keys come from preallocated
    ///         objects or stack locals. Frame-resource maintenance (uploader rebuild, hook graph build) waits for device idle when a rebuild is
    ///         needed and belongs to non-steady paths.
    ///     </para>
    /// </remarks>
    public SharedTextureFrameToken RenderSharedFrame()
    {
        if (_sharedDetachTask is { IsCompleted: false }) return SharedTextureFrameToken.Invalid;
        if (_disposed || _frameFailed || !IsSharedTargetAttached) return SharedTextureFrameToken.Invalid;

        VulkanSharedTextureTarget target = _sharedTarget!;
        VulkanRenderer? renderer = _renderer;
        if (renderer is null) return SharedTextureFrameToken.Invalid;

        // 外部着色器快照在这里交给渲染器：只比较引用，世代未变时不触发任何重建。
        renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));

        if (_context.IsDeviceUnusable)
        {
            _frameFailed = true;
            return SharedTextureFrameToken.Invalid;
        }

        SharedTextureFrameToken token = target.TryAcquireFreeSlot();
        if (!token.IsValid) return SharedTextureFrameToken.Invalid;

        int slot = token.SlotIndex;

        // 空闲槽位理论上对应已完成的 GPU 工作，仍做非阻塞复核：消费者归还早于驱动发信号时不得覆写在途图像。
        if (!IsSharedSlotGpuIdle(slot))
        {
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        bool firstUse = !_sharedSlotSubmitted[slot];

        try
        {
            EnsureFrameGpuResources(renderer);
        }
        catch (Exception exception)
        {
            // 维护段已回滚并写入诊断（非帧级失败同时置位 _frameFailed）；共享路径运行在 UI 节拍上，不向宿主抛异常。
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        VkCommandBuffer commandBuffer = _sharedCommandBuffers[slot];
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkResult recordResult = deviceApi.vkResetCommandBuffer(commandBuffer, VkCommandBufferResetFlags.None);
        if (recordResult == VkResult.Success)
            recordResult = deviceApi.vkBeginCommandBuffer(commandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);

        if (recordResult != VkResult.Success)
        {
            // 尚未更新上传与布局状态，非设备丢失错误可在下一帧重试。
            target.AbandonAcquire(token);
            if (recordResult == VkResult.ErrorDeviceLost) FailFrame(recordResult, "重置共享呈现命令缓冲");
            else _lastError = $"重置共享呈现命令缓冲失败：{recordResult}。";
            return SharedTextureFrameToken.Invalid;
        }

        VkImage slotImage = target.GetSlotImage(slot);
        VkExtent2D extent = new(target.Width, target.Height);

        try
        {
            // 在 RenderPass 外执行队列族所有权移交。
            renderer.RecordExternalAcquireBarrier(commandBuffer, slotImage, firstUse);

            if (_uploader.HasSubmittedFrame)
            {
                // 纹理池只有两个帧槽，环槽位以奇偶映射到帧槽；呈现 Framebuffer 仍按环槽位索引。
                UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(commandBuffer, slot & 1);
                renderer.Render(commandBuffer, slot & 1, extent, (uint)slot, in binding, _renderOptions);
            }
            else
            {
                renderer.RenderEmpty(commandBuffer, extent, (uint)slot);
            }

            renderer.RecordExternalReleaseBarrier(commandBuffer, slotImage);
        }
        catch (Exception exception)
        {
            // 录制时已更新上传世代和图像布局簿记。未提交的命令不能使 GPU 状态跟进，须重新附着重建这些资源。
            _frameFailed = true;
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        recordResult = deviceApi.vkEndCommandBuffer(commandBuffer);
        if (recordResult != VkResult.Success)
        {
            target.AbandonAcquire(token);
            FailFrame(recordResult, "结束共享呈现命令录制");
            return SharedTextureFrameToken.Invalid;
        }

        // Fence 紧邻提交前重置：录制失败时该槽 Fence 保持已信号状态，槽位可安全重试。
        VkFence fence = _sharedSlotFences[slot];
        // 若复用最后一次提交的 Fence，前面的状态检查已确认该提交及更早的队列工作完成。
        if (_sharedLastSubmittedFence == fence) _sharedLastSubmittedFence = VkFence.Null;
        VkResult fenceResult = deviceApi.vkResetFences(fence);
        if (fenceResult != VkResult.Success)
        {
            // 重置失败后 Fence 状态不确定，槽位无法再安全复用，按致命错误锁死等待宿主重新附着。
            target.AbandonAcquire(token);
            FailFrame(fenceResult, "重置共享槽位 Fence");
            return SharedTextureFrameToken.Invalid;
        }

        VkDeviceMemory slotMemory = target.GetSlotMemory(slot);

        // 引擎侧键值与消费者侧相反：获取 0 等待消费者归还，释放 1 移交给下一方；全部取自栈上局部变量，不产生托管分配。
        ulong acquireKey = VulkanSharedTextureTarget.EngineAcquireKey;
        ulong releaseKey = VulkanSharedTextureTarget.EngineReleaseKey;
        uint acquireTimeout = SharedMutexTimeoutMilliseconds;

        VkWin32KeyedMutexAcquireReleaseInfoKHR keyedMutex = new()
        {
            acquireCount = 1,
            pAcquireSyncs = &slotMemory,
            pAcquireKeys = &acquireKey,
            pAcquireTimeouts = &acquireTimeout,
            releaseCount = 1,
            pReleaseSyncs = &slotMemory,
            pReleaseKeys = &releaseKey,
        };

        VkSubmitInfo submitInfo = new()
        {
            pNext = &keyedMutex,
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
        };

        VkResult submitResult = deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, fence);
        if (submitResult != VkResult.Success)
        {
            // 内存分配失败保证提交不改变资源状态。其他未知结果须保留 Fence 供分离确认。
            if (submitResult is not (VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorDeviceLost))
                _sharedLastSubmittedFence = fence;

            target.AbandonAcquire(token);
            FailFrame(submitResult, "提交共享呈现命令");
            return SharedTextureFrameToken.Invalid;
        }

        _sharedLastSubmittedFence = fence;
        target.MarkSubmitted(token);
        _sharedSlotSubmitted[slot] = true;
        Interlocked.Increment(ref _sharedFrameCount);
        return token;
    }

    /// <summary>
    ///     <para>通知引擎消费者已结束对令牌所指共享槽位的使用；可从任意线程调用，不阻塞、不等待、不分配。</para>
    ///     <para>Notifies the engine that the consumer finished the slot of the token; may be called from any thread without blocking, waiting, or allocating.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="RenderSharedFrame" /> 返回的帧令牌。</para>
    ///     <para>Frame token returned by <see cref="RenderSharedFrame" />.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否成功完成该帧。失败通知归还令牌，并禁用该槽位。</para>
    ///     <para>Whether the consumer completed the frame successfully. A failure returns the token and disables the slot.</para>
    /// </param>
    public void CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded)
    {
        VulkanSharedTextureTarget? target = _sharedTarget;
        if (target is null || !token.IsValid) return;

        // 世代已过期的令牌按契约忽略；只有当前世代的失败归还才需要记录诊断。
        if (target.CompleteFrame(token, succeeded) && !succeeded) Volatile.Write(ref _lastError, ConsumerFrameFailedMessage);
    }

    private void EnsureInitializedForShared(GpuAdapterIdentity preferredAdapter)
    {
        Initialize();

        // 已有逻辑设备不满足共享要求（缺扩展、LUID 不匹配或已不可用）时必须先释放设备侧资源再整体重建。
        if (_context.HasDevice && !_context.IsDeviceCompatibleForShared(preferredAdapter))
        {
            ReleasePresentationResources();
            _context.DestroyDevice();
        }

        if (!_context.HasDevice) _context.InitializeDeviceWithoutSurface(preferredAdapter, requireKeyedMutex: true);
    }

    private void ThrowIfSharedDetachPending()
    {
        if (_sharedDetachTask is { IsCompleted: false })
            throw new InvalidOperationException("共享纹理目标正在分离，请等待分离任务完成。");
    }

    private void BeginSharedDetach()
    {
        _frameFailed = true;
        RequireSharedConsumersReturned();
    }

    private void RequireSharedConsumersReturned()
    {
        if (_sharedTarget is not { HasOutstandingConsumers: true }) return;

        _lastError = "仍有消费者持有共享纹理帧令牌。";
        throw new InvalidOperationException(_lastError);
    }

    private VkResult WaitForSharedSubmissions()
    {
        if (_sharedDeviceLost) return VkResult.ErrorDeviceLost;
        if (!_context.HasDevice) return VkResult.ErrorInitializationFailed;

        VkDeviceApi deviceApi = _context.DeviceApi;
        if (_sharedLastSubmittedFence.IsNotNull)
            return deviceApi.vkWaitForFences(_sharedLastSubmittedFence, true, SharedFenceTimeoutNanoseconds);

        // 正常设备上没有未确认的共享提交。设备仅被标记不可用时，仍须取得明确的终态。
        if (!_context.IsDeviceUnusable) return VkResult.Success;
        return deviceApi.vkGetFenceStatus(_sharedSlotFences[0]) == VkResult.ErrorDeviceLost
            ? VkResult.ErrorDeviceLost
            : VkResult.ErrorUnknown;
    }

    private void FinishSharedDetach(VkResult waitResult, bool disposing = false)
    {
        if (waitResult != VkResult.Success)
        {
            FailFrame(waitResult, "等待共享呈现提交完成以分离目标");
            if (waitResult != VkResult.ErrorDeviceLost) throw new InvalidOperationException(_lastError);
        }

        ReleaseSharedTargetResources();
        if (disposing || _context.IsDeviceUnusable) _context.DestroyDevice(completionConfirmed: true);

        _frameFailed = false;
        _recreateRequested = false;
        _hasPendingResize = false;
        _newSwapchainAwaitingFirstPresent = false;
    }

    private void ReleaseSharedTargetResources()
    {
        // 呈现 Framebuffer 引用槽位视图，必须先于纹理环释放；上传器只解除设备绑定，CPU 暂存帧保留。
        DestroySharedSyncObjects();
        _uploader.DetachDevice();
        _renderer?.Dispose();
        _renderer = null;

        _sharedTarget?.Dispose();
        _sharedTarget = null;
        _sharedSlotSubmitted = Array.Empty<bool>();
        _sharedAdapter = GpuAdapterIdentity.Any;
        _sharedDeviceLost = false;
    }

    // 纹理池按两个帧槽（奇偶）组织上传资源，因此环槽位复用前必须确认同奇偶槽位的 GPU 工作都已完成，
    // 否则新的 CPU 暂存写入会与旧提交仍在读取的 Staging 缓冲冲突。
    private bool IsSharedSlotGpuIdle(int slot)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        int parity = slot & 1;

        for (int i = 0; i < _sharedSlotFences.Length; i++)
        {
            if ((i & 1) != parity) continue;

            VkResult fenceResult = deviceApi.vkGetFenceStatus(_sharedSlotFences[i]);
            if (fenceResult == VkResult.Success) continue;

            // 未完成只是本帧跳帧；其他结果（含设备丢失）说明完成态不可信，必须停止共享帧调度。
            if (fenceResult != VkResult.NotReady) FailFrame(fenceResult, "查询共享槽位 Fence 状态");
            return false;
        }

        return true;
    }

    // 逐槽 Fence 初始为已信号，使首次获取无需等待；命令池支持重置单条命令缓冲，避免每次录制重建池。
    private void CreateSharedSyncObjects(int slotCount)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
            queueFamilyIndex = _context.GraphicsQueueFamily,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateCommandPool(in poolInfo, out VkCommandPool pool), "创建共享呈现命令池失败。");
        _sharedCommandPool = pool;

        // 先登记容器再填充句柄：任一步失败时统一销毁路径都能按 IsNotNull 回收已建成的部分。
        VkCommandBuffer[] commandBuffers = new VkCommandBuffer[slotCount];
        VkFence[] fences = new VkFence[slotCount];
        _sharedCommandBuffers = commandBuffers;
        _sharedSlotFences = fences;

        try
        {
            VkCommandBufferAllocateInfo allocateInfo = new()
            {
                commandPool = pool,
                level = VkCommandBufferLevel.Primary,
                commandBufferCount = (uint)slotCount,
            };

            fixed (VkCommandBuffer* buffers = commandBuffers)
            {
                VulkanApi.CheckResult(deviceApi.vkAllocateCommandBuffers(&allocateInfo, buffers), "分配共享呈现命令缓冲失败。");
            }

            VkFenceCreateInfo fenceInfo = new() { flags = VkFenceCreateFlags.Signaled };

            for (int i = 0; i < slotCount; i++)
            {
                VkFence fence = VkFence.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateFence(in fenceInfo, out fence), "创建共享槽位 Fence 失败。");
                fences[i] = fence;
            }
        }
        catch
        {
            DestroySharedSyncObjects();
            throw;
        }
    }

    private void DestroySharedSyncObjects()
    {
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            for (int i = 0; i < _sharedSlotFences.Length; i++)
            {
                if (_sharedSlotFences[i].IsNotNull) deviceApi.vkDestroyFence(_sharedSlotFences[i]);
            }

            // 命令缓冲由命令池统一回收；此时没有待完成的 GPU 提交。
            if (_sharedCommandPool.IsNotNull) deviceApi.vkDestroyCommandPool(_sharedCommandPool);
        }

        _sharedSlotFences = Array.Empty<VkFence>();
        _sharedCommandBuffers = Array.Empty<VkCommandBuffer>();
        _sharedCommandPool = VkCommandPool.Null;
        _sharedLastSubmittedFence = VkFence.Null;
    }

    // 仅把"当前帧参数或尺寸与设备能力不兼容"视为单帧失败：调用方换一帧合法数据即可恢复。
    // 设备丢失、显存不足等其他异常仍按致命错误锁死，不扩大放行范围。
    private static bool IsFrameScopedRebuildFailure(Exception exception) =>
        exception is NotSupportedException or ArgumentException;

    // 错误路径允许分配；热路径正常执行时不会进入。
    private void FailFrame(VkResult result, string operation)
    {
        _frameFailed = true;
        _lastError = $"{operation}失败：{result}。";
        if (_sharedTarget is not null && result == VkResult.ErrorDeviceLost) MarkSharedDeviceLost();
    }

    private void MarkSharedDeviceLost()
    {
        _frameFailed = true;
        _sharedDeviceLost = true;
        _context.MarkDeviceUnusable();
    }

    // 需要宿主感知的致命错误：记录诊断后交由 CheckResult 抛出，使帧调度停止。
    private void FailFrameAndThrow(VkResult result, string operation)
    {
        FailFrame(result, operation);
        if (_sharedTarget is not null) throw new VkException(result, _lastError!);
        VulkanApi.CheckResult(result, _lastError!);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandleW(nint moduleName);
}
