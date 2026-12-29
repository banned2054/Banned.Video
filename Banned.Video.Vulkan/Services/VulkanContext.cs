using Banned.Video.Core.Models;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>封装 Vulkan Loader、Instance、调试回调与逻辑设备的创建与释放，并向渲染引擎暴露队列与设备能力。</para>
///     <para>Encapsulates creation and release of the Vulkan loader, instance, debug messenger and logical device, exposing queues and device capabilities to the render engine.</para>
/// </summary>
/// <remarks>
///     <para>
///         初始化阶段只枚举并排序候选物理设备（离散 GPU 优先）。直出按表面校验交换链扩展、队列族与表面格式/呈现模式。
///         离屏回读只需要图形队列，共享模式另行校验适配器与外部资源。目标不兼容时由调用方先释放设备相关资源，
///         再调用 <see cref="DestroyDevice" /> 并重建。所有销毁入口都按句柄是否为空防重复。逻辑设备在设备丢失后可被标记为不可用，
///         此时必须先销毁才能重建；完成态无法确认的在途子对象由上下文登记托管，确认终结后才清理。
///     </para>
///     <para>
///         Initialization only enumerates and orders candidate physical devices (discrete GPUs first) without touching a surface.
///         Direct presentation validates the swapchain extension, queues, formats and modes against the actual surface.
///         Readback only requires a graphics queue, while sharing also checks adapter identity and external resources.
///         For incompatible targets the caller releases device-owned resources first, then calls
///         <see cref="DestroyDevice" /> and recreates it. Every destroy path is idempotent. A logical device can be marked
///         unusable after device loss and must then be destroyed before it can be recreated; in-flight child objects whose
///         completion is unconfirmed are retained by this context and cleaned up only after termination is confirmed.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanContext : IDisposable
{
    private const string ValidationLayerName = "VK_LAYER_KHRONOS_validation";
    private const string SurfaceExtensionName = "VK_KHR_surface";
    private const string Win32SurfaceExtensionName = "VK_KHR_win32_surface";
    private const string DebugUtilsExtensionName = "VK_EXT_debug_utils";
    private const string SwapchainExtensionName = "VK_KHR_swapchain";
    private const string ExternalMemoryWin32ExtensionName = "VK_KHR_external_memory_win32";
    private const string KeyedMutexExtensionName = "VK_KHR_win32_keyed_mutex";
    private const string ExternalMemoryFdExtensionName = "VK_KHR_external_memory_fd";
    private const string ExternalSemaphoreFdExtensionName = "VK_KHR_external_semaphore_fd";

    private const string PortabilityEnumeration = "VK_KHR_portability_enumeration";
    private const string PortabilitySubset = "VK_KHR_portability_subset";

    // Vortice 的加载器是进程共享的，最后一个上下文退出后才可卸载。
    private static readonly Lock LoaderLock = new();
    private static int s_loaderUsers;
    private GCHandle _validationHandle;
    private int _validationErrorCount;
    private int _validationWarningCount;
    private string? _firstValidationError;

    private VkInstance _instance = VkInstance.Null;
    private VkInstanceApi? _instanceApi;
    private VkDebugUtilsMessengerEXT _debugMessenger = VkDebugUtilsMessengerEXT.Null;
    private DeviceCandidate[] _candidates = Array.Empty<DeviceCandidate>();
    private VkPhysicalDevice _physicalDevice = VkPhysicalDevice.Null;
    private VkDevice _device = VkDevice.Null;
    private VkDeviceApi? _deviceApi;
    private VkQueue _graphicsQueue = VkQueue.Null;
    private VkQueue _presentQueue = VkQueue.Null;
    private uint _graphicsQueueFamily;
    private uint _presentQueueFamily;
    private bool _vulkanInitialized;
    private bool _disposed;

    // 仅在"设备丢失后完成态无法确认"的错误路径上首次登记时才分配，正常路径保持零分配。
    private List<Action>? _retainedPendingResources;
    private bool _deviceUnusable;
    private string[] _enabledDeviceExtensions = [];

    /// <summary>
    ///     <para>获取实例是否启用了直出所需的两个 Win32 表面扩展。</para>
    ///     <para>Gets whether both surface extensions required for Win32 presentation were enabled.</para>
    /// </summary>
    internal bool Win32SurfaceEnabled { get; private set; }

    /// <summary>
    ///     <para>获取创建实例时请求的 Vulkan API 版本（Vulkan 编码格式）。</para>
    ///     <para>Gets the Vulkan API version requested at instance creation, in Vulkan encoding.</para>
    /// </summary>
    internal uint InstanceApiVersion { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备报告的 Vulkan API 版本（Vulkan 编码格式）。</para>
    ///     <para>Gets the Vulkan API version reported by the selected physical device, in Vulkan encoding.</para>
    /// </summary>
    internal uint DeviceApiVersion { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备的驱动版本号，编码方式由厂商定义。</para>
    ///     <para>Gets the driver version of the selected physical device; its encoding is vendor defined.</para>
    /// </summary>
    internal uint DriverVersion { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备名称。</para>
    ///     <para>Gets the name of the selected physical device.</para>
    /// </summary>
    internal string DeviceName { get; private set; } = "n/a";

    /// <summary>
    ///     <para>获取所选物理设备是否支持 <c>R16_UNORM</c> 作为采样与传输目标纹理。</para>
    ///     <para>Gets whether the selected physical device supports <c>R16_UNORM</c> as a sampled and transfer-destination texture.</para>
    /// </summary>
    internal bool NativeR16UnormTextureSupported { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备的 <c>R16_UNORM</c> 格式特性是否包含硬件线性过滤（<c>SampledImageFilterLinear</c>）。</para>
    ///     <para>Gets whether the <c>R16_UNORM</c> format features of the selected physical device include hardware linear filtering (<c>SampledImageFilterLinear</c>).</para>
    /// </summary>
    internal bool NativeR16UnormLinearFilterSupported { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备是否支持 <c>R16G16_UNORM</c> 作为采样与传输目标纹理。</para>
    ///     <para>Gets whether the selected physical device supports <c>R16G16_UNORM</c> as a sampled and transfer-destination texture.</para>
    /// </summary>
    internal bool NativeR16G16UnormTextureSupported { get; private set; }

    /// <summary>
    ///     <para>获取所选物理设备的 <c>R16G16_UNORM</c> 格式特性是否包含硬件线性过滤（<c>SampledImageFilterLinear</c>）。</para>
    ///     <para>Gets whether the <c>R16G16_UNORM</c> format features of the selected physical device include hardware linear filtering (<c>SampledImageFilterLinear</c>).</para>
    /// </summary>
    internal bool NativeR16G16UnormLinearFilterSupported { get; private set; }

    /// <summary>
    ///     <para>获取是否启用了 Khronos 验证层。</para>
    ///     <para>Gets whether the Khronos validation layer is enabled.</para>
    /// </summary>
    internal bool ValidationEnabled { get; private set; }

    /// <summary>
    ///     <para>获取最近一次初始化或设备创建错误描述。</para>
    ///     <para>Gets the most recent initialization or device-creation error description.</para>
    /// </summary>
    internal string? LastError { get; private set; }

    /// <summary>
    ///     <para>获取验证层累计报告的 Error 级消息数量。</para>
    ///     <para>Gets the accumulated number of Error-severity messages reported by the validation layer.</para>
    /// </summary>
    internal uint ValidationErrorCount => (uint)Volatile.Read(ref _validationErrorCount);

    /// <summary>
    ///     <para>获取验证层累计报告的 Warning 级消息数量。</para>
    ///     <para>Gets the accumulated number of Warning-severity messages reported by the validation layer.</para>
    /// </summary>
    internal uint ValidationWarningCount => (uint)Volatile.Read(ref _validationWarningCount);

    /// <summary>
    ///     <para>获取实例级函数表；未初始化时抛出 <see cref="InvalidOperationException" />。</para>
    ///     <para>Gets the instance-level function table; throws <see cref="InvalidOperationException" /> before initialization.</para>
    /// </summary>
    internal VkInstanceApi InstanceApi => _instanceApi ?? throw new InvalidOperationException("Vulkan Instance 尚未初始化。");

    /// <summary>
    ///     <para>获取所选物理设备句柄。</para>
    ///     <para>Gets the selected physical device handle.</para>
    /// </summary>
    internal VkPhysicalDevice PhysicalDevice => _physicalDevice;

    /// <summary>
    ///     <para>获取逻辑设备是否已创建。</para>
    ///     <para>Gets whether the logical device has been created.</para>
    /// </summary>
    internal bool HasDevice => _device.IsNotNull;

    /// <summary>
    ///     <para>获取逻辑设备是否已被标记为不可用。</para>
    ///     <para>Gets whether the logical device has been marked unusable.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         被标记的设备上可能仍有完成态未确认的在途工作，不得再向其提交命令；<see cref="InitializeDevice" /> 拒绝在其上重建，
    ///         调用方必须先 <see cref="DestroyDevice" />。标志在逻辑设备销毁后复位。
    ///     </para>
    ///     <para>
    ///         A marked device may still carry in-flight work whose completion is unconfirmed, and no further commands may be
    ///         submitted to it. <see cref="InitializeDevice" /> refuses to recreate on top of it; the caller must call
    ///         <see cref="DestroyDevice" /> first. The flag resets once the logical device is destroyed.
    ///     </para>
    /// </remarks>
    internal bool IsDeviceUnusable => _deviceUnusable;

    /// <summary>
    ///     <para>获取逻辑设备函数表；设备未创建时抛出 <see cref="InvalidOperationException" />。</para>
    ///     <para>Gets the device-level function table; throws <see cref="InvalidOperationException" /> when no device exists.</para>
    /// </summary>
    internal VkDeviceApi DeviceApi => _deviceApi ?? throw new InvalidOperationException("Vulkan 逻辑设备尚未创建。");

    /// <summary>
    ///     <para>获取当前环境是否存在同时支持外部内存扩展与图形队列的候选物理设备。</para>
    ///     <para>Gets whether any candidate physical device supports the external memory extension together with a graphics queue.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         这是设备创建前的静态能力判断，不表示当前逻辑设备已启用相应扩展；附着共享目标前必须使用
    ///         <see cref="IsDeviceCompatibleForShared" /> 确认逻辑设备本身可用。
    ///     </para>
    ///     <para>
    ///         This is a static capability check made before device creation and does not mean the current logical device enables the
    ///         extension; <see cref="IsDeviceCompatibleForShared" /> must confirm the logical device itself before attaching a shared target.
    ///     </para>
    /// </remarks>
    internal bool CanUseSharedTextures
    {
        get
        {
            if (_instance.IsNull || (!OperatingSystem.IsWindows() && !SupportsPosixFdSharing)) return false;

            foreach (DeviceCandidate candidate in _candidates)
            {
                if (TrySelectSharedDevice(InstanceApi, candidate, out _)) return true;
            }

            return false;
        }
    }

    /// <summary>
    ///     <para>获取当前系统是否属于支持 POSIX FD 共享的目标平台。</para>
    ///     <para>Gets whether the current OS is a target platform for POSIX FD sharing.</para>
    /// </summary>
    internal static bool SupportsPosixFdSharing => OperatingSystem.IsAndroid() || OperatingSystem.IsLinux();

    /// <summary>
    ///     <para>获取图形队列。</para>
    ///     <para>Gets the graphics queue.</para>
    /// </summary>
    internal VkQueue GraphicsQueue => _graphicsQueue;

    /// <summary>
    ///     <para>获取呈现队列；队列族共用时与图形队列相同。</para>
    ///     <para>Gets the present queue; it equals the graphics queue when the queue family is shared.</para>
    /// </summary>
    internal VkQueue PresentQueue => _presentQueue;

    /// <summary>
    ///     <para>获取图形队列族索引。</para>
    ///     <para>Gets the graphics queue family index.</para>
    /// </summary>
    internal uint GraphicsQueueFamily => _graphicsQueueFamily;

    /// <summary>
    ///     <para>获取呈现队列族索引。</para>
    ///     <para>Gets the present queue family index.</para>
    /// </summary>
    internal uint PresentQueueFamily => _presentQueueFamily;

    /// <summary>
    ///     <para>加载 Vulkan Loader、创建 Instance（Debug 构建启用验证层与调试回调），并枚举满足 Vulkan 1.1 的候选物理设备。</para>
    ///     <para>Loads the Vulkan loader, creates the instance (with validation layer and debug messenger in Debug builds) and enumerates Vulkan 1.1-capable candidate physical devices.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         重复调用是幂等的。加载器就绪后的任何失败（版本、扩展、验证层、Instance 或物理设备枚举）都会立即释放
    ///         已建立的 Vulkan 状态再抛出，因此对象不会停留在半初始化状态。此阶段不接触呈现表面，只按离散 GPU 优先的顺序
    ///         记录候选设备；实际呈现能力在 <see cref="InitializeDevice" /> 中按表面逐个校验。Debug 构建缺少
    ///         <c>VK_LAYER_KHRONOS_validation</c> 时记录 <see cref="LastError" /> 并抛出
    ///         <see cref="InvalidOperationException" />，以便宿主明确暂停验收；Release 构建不启用验证层。
    ///     </para>
    ///     <para>
    ///         Repeated calls are idempotent. Any failure after the loader is ready (version, extensions, validation layer,
    ///         instance creation or physical-device enumeration) releases the Vulkan state established so far before throwing,
    ///         so the object never stays half-initialized. This stage does not touch a presentation surface; it only records
    ///         candidate devices in discrete-GPU-first order, and actual presentation capability is validated per surface in
    ///         <see cref="InitializeDevice" />. In Debug builds a missing <c>VK_LAYER_KHRONOS_validation</c> records
    ///         <see cref="LastError" /> and throws <see cref="InvalidOperationException" /> so the host can explicitly pause
    ///         validation; Release builds do not enable the validation layer.
    ///     </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    ///     <para>Loader 版本低于 1.1、缺少必需扩展，或没有满足要求的物理设备。</para>
    ///     <para>The loader is older than 1.1, a required extension is missing, or no matching physical device exists.</para>
    /// </exception>
    internal void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_instance.IsNotNull) return;

        lock (LoaderLock)
        {
            if (s_loaderUsers == 0) VulkanApi.CheckResult(VulkanApi.vkInitialize(), "初始化 Vulkan Loader 失败。");
            s_loaderUsers++;
            _vulkanInitialized = true;
        }

        try
        {
            VkVersion loaderVersion = VulkanApi.vkEnumerateInstanceVersion();
            if (loaderVersion.Value < VulkanApi.VK_API_VERSION_1_1.Value)
            {
                throw new NotSupportedException($"Vulkan Loader 版本 {loaderVersion} 低于要求的 1.1。");
            }

            InstanceApiVersion = VulkanApi.VK_API_VERSION_1_1.Value;
            _validationErrorCount = 0;
            _validationWarningCount = 0;
            _firstValidationError = null;
            LastError = null;

            List<string> extensionNames = [];
            Win32SurfaceEnabled = OperatingSystem.IsWindows() &&
                                  HasInstanceExtension(SurfaceExtensionName) &&
                                  HasInstanceExtension(Win32SurfaceExtensionName);
            if (Win32SurfaceEnabled)
            {
                extensionNames.Add(SurfaceExtensionName);
                extensionNames.Add(Win32SurfaceExtensionName);
            }

            bool portability = HasInstanceExtension(PortabilityEnumeration);
            if (portability) extensionNames.Add(PortabilityEnumeration);

#if DEBUG
            ValidationEnabled = true;
            RequireInstanceLayer(ValidationLayerName);
            RequireInstanceExtension(DebugUtilsExtensionName);
            extensionNames.Add(DebugUtilsExtensionName);
            _validationHandle = GCHandle.Alloc(this);
            string[] layerNames = { ValidationLayerName };
#else
            ValidationEnabled = false;
            string[] layerNames = Array.Empty<string>();
#endif

            using VkStringArray extensions = new(extensionNames.ToArray());
            using VkStringArray layers = new(layerNames);

            VkApplicationInfo applicationInfo = new()
            {
                applicationVersion = new VkVersion(1, 0, 0),
                engineVersion = new VkVersion(1, 0, 0),
                apiVersion = VulkanApi.VK_API_VERSION_1_1,
            };

            VkInstanceCreateInfo createInfo = new()
            {
                flags = portability ? VkInstanceCreateFlags.EnumeratePortabilityKHR : 0,
                pApplicationInfo = &applicationInfo,
                enabledLayerCount = layers.Length,
                ppEnabledLayerNames = layers,
                enabledExtensionCount = extensions.Length,
                ppEnabledExtensionNames = extensions,
            };

#if DEBUG
            VkDebugUtilsMessengerCreateInfoEXT instanceDebugInfo = new()
            {
                messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
                messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation |
                              VkDebugUtilsMessageTypeFlagsEXT.Performance,
                pfnUserCallback = &OnDebugMessage,
                pUserData = (void*)GCHandle.ToIntPtr(_validationHandle),
            };
            createInfo.pNext = &instanceDebugInfo;
#endif

            VkInstance instance = VkInstance.Null;
            VulkanApi.CheckResult(VulkanApi.vkCreateInstance(in createInfo, out instance), "创建 Vulkan Instance 失败。");
            _instance = instance;
            _instanceApi = VulkanApi.GetApi(instance);

#if DEBUG
            CreateDebugMessenger();
#endif
            SelectPhysicalDevice();
        }
        catch
        {
            // 加载器就绪后的任何失败都立即释放，避免宿主 Dispose 前留下半初始化的 loader 状态。
            Dispose();
            _disposed = false;
            throw;
        }
    }

    /// <summary>
    ///     <para>基于实际呈现表面，从全部 Vulkan 1.1 候选设备中选出首个具备呈现能力的设备并创建逻辑设备，启用 <c>VK_KHR_swapchain</c>。</para>
    ///     <para>Selects the first Vulkan 1.1 candidate device that can present to the actual surface and creates the logical device with <c>VK_KHR_swapchain</c> enabled.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>已创建的呈现表面句柄。</para>
    ///     <para>The created presentation surface handle.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         候选设备按 <see cref="Initialize" /> 预选顺序（离散 GPU 优先）逐个校验：图形队列、<c>VK_KHR_swapchain</c> 扩展、
    ///         该表面的图形/呈现队列族支持，以及表面格式与呈现模式非空。首个通过全部检查的设备被选用，并覆盖
    ///         <see cref="DeviceName" /> 等诊断字段；全部失败时 <see cref="LastError" /> 列出每个设备缺失的能力。
    ///     </para>
    ///     <para>
    ///         Candidates are checked in the preselection order from <see cref="Initialize" /> (discrete GPUs first):
    ///         graphics queue, the <c>VK_KHR_swapchain</c> extension, graphics/present queue-family support for this surface,
    ///         and non-empty surface formats and present modes. The first fully capable device is used and overwrites the
    ///         diagnostic fields such as <see cref="DeviceName" />; when every candidate fails, <see cref="LastError" /> lists
    ///         the missing capability per device.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <para>Instance 尚未初始化；或逻辑设备已存在且已被标记为不可用（可复用的既有设备直接返回）。</para>
    ///     <para>The instance is not initialized, or a logical device already exists and is marked unusable (a reusable existing device simply returns).</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>没有任何候选设备能同时满足图形、呈现与交换链要求。</para>
    ///     <para>No candidate device satisfies the graphics, presentation and swapchain requirements together.</para>
    /// </exception>
    internal void InitializeDevice(VkSurfaceKHR surface)
    {
        if (_instance.IsNull) throw new InvalidOperationException("必须先初始化 Vulkan Instance 才能创建逻辑设备。");
        if (_device.IsNotNull)
        {
            // 已被标记为不可用的设备上可能仍有未终结的工作，在显式销毁前不能叠加新设备。
            if (_deviceUnusable)
                throw new InvalidOperationException("当前逻辑设备已不可用，必须先调用 DestroyDevice() 才能重新创建逻辑设备。");

            return;
        }

        if (surface.IsNull) throw new ArgumentException("呈现表面句柄不能为空。", nameof(surface));

        VkInstanceApi api = InstanceApi;
        StringBuilder failures = new();

        for (int i = 0; i < _candidates.Length; i++)
        {
            DeviceCandidate candidate = _candidates[i];
            if (!TrySelectForSurface(api, candidate, surface, out QueueSelection selection, out string reason))
            {
                failures.AppendLine().Append("- ").Append(DescribeDevice(candidate))
                        .Append('：').Append(reason);
                continue;
            }

            try
            {
                CreateDevice(api, candidate, selection, [SwapchainExtensionName]);
                return;
            }
            catch (Exception exception)
            {
                // 单个设备的逻辑设备创建失败（如显存不足）仍可尝试后续候选设备；先清掉可能的部分状态。
                if (_device.IsNotNull) DestroyDevice();

                failures.AppendLine().Append("- ").Append(DescribeDevice(candidate))
                        .Append("：创建逻辑设备失败：").Append(exception.Message);
            }
        }

        LastError = "没有可呈现当前表面的 Vulkan 物理设备。" + failures;
        throw new NotSupportedException(LastError);
    }

    /// <summary>
    ///     <para>Android 共享在 Vulkan 1.1 核心集之外需要的设备扩展。</para>
    ///     <para>Device extensions required for Android sharing beyond Vulkan 1.1 core.</para>
    /// </summary>
    private static readonly string[] AndroidExtensions =
    [
        "VK_ANDROID_external_memory_android_hardware_buffer", "VK_EXT_queue_family_foreign",
        ExternalSemaphoreFdExtensionName,
    ];

    /// <summary>
    ///     <para>检查 Android 外部内存扩展与双向同步能力。</para>
    ///     <para>Checks Android external memory extensions and bidirectional synchronization.</para>
    /// </summary>
    private bool SupportsAndroidSharing(VkPhysicalDevice device)
    {
        foreach (string extension in AndroidExtensions)
            if (!HasDeviceExtension(InstanceApi, device, extension)) return false;

        VkPhysicalDeviceExternalSemaphoreInfo info = new() { handleType = VkExternalSemaphoreHandleTypeFlags.SyncFD };
        VkExternalSemaphoreProperties properties = new();
        InstanceApi.vkGetPhysicalDeviceExternalSemaphoreProperties(device, &info, &properties);
        const VkExternalSemaphoreFeatureFlags required = VkExternalSemaphoreFeatureFlags.Importable | VkExternalSemaphoreFeatureFlags.Exportable;
        return (properties.externalSemaphoreFeatures & required) == required &&
               VulkanSharedTextureTarget.SupportsAndroidImage(InstanceApi, device);
    }

    /// <summary>
    ///     <para>查询是否存在符合条件的 Android 图形设备。</para>
    ///     <para>Checks for a compatible Android graphics device.</para>
    /// </summary>
    internal bool CanUseAndroidSharing => OperatingSystem.IsAndroid() && Array.Exists(_candidates, c => SupportsAndroidSharing(c.Device));

    /// <summary>
    ///     <para>按目标能力建立离屏逻辑设备。</para>
    ///     <para>Creates an offscreen logical device with target-specific capabilities.</para>
    /// </summary>
    internal void InitializeDeviceWithoutSurface(GpuAdapterIdentity preferredAdapter, bool shared, bool android = false)
    {
        if (_instance.IsNull || HasDevice) throw new InvalidOperationException("需要已初始化且尚未创建逻辑设备的实例。");
        bool windows = OperatingSystem.IsWindows();
        if (shared && !windows && !SupportsPosixFdSharing) throw new NotSupportedException("当前平台不支持共享纹理。");

        string[] extensions = android ? AndroidExtensions : !shared ? [] : windows
            ? [ExternalMemoryWin32ExtensionName, KeyedMutexExtensionName]
            : [ExternalMemoryFdExtensionName, ExternalSemaphoreFdExtensionName];

        VkInstanceApi api = InstanceApi;
        StringBuilder failures = new();

        foreach (DeviceCandidate candidate in _candidates)
        {
            if (android && !SupportsAndroidSharing(candidate.Device)) continue;
            if (shared && !TrySelectSharedDevice(api, candidate, out string reason))
            {
                failures.AppendLine().Append("- ").Append(DescribeDevice(candidate)).Append('：').Append(reason);
                continue;
            }

            GpuAdapterIdentity identity = new(candidate.LuidValid ? candidate.Luid : 0, candidate.Uuid);
            if (shared && !MatchesSharedAdapter(identity, preferredAdapter, usePosixFd: !windows))
            {
                failures.AppendLine().Append("- ").Append(DescribeDevice(candidate)).Append("：适配器标识不匹配");
                continue;
            }

            uint family = FindGraphicsQueueFamily(api, candidate.Device);
            try
            {
                CreateDevice(api, candidate, new QueueSelection(family, family, true), extensions);
                return;
            }
            catch (VkException exception) when (IsUnsupportedCapability(exception.Result))
            {
                if (HasDevice) DestroyDevice();
                failures.AppendLine().Append("- ").Append(DescribeDevice(candidate)).Append('：').Append(exception.Message);
            }
            catch
            {
                if (HasDevice) DestroyDevice();
                throw;
            }
        }

        string detail = shared ? "没有可创建共享纹理逻辑设备的 Vulkan 物理设备。" : "没有可建立离屏图形设备的 Vulkan 适配器。";
        if (shared && windows && preferredAdapter.HasLuid)
            detail = $"未找到 LUID 0x{preferredAdapter.Luid:X16} 的共享兼容设备。候选：" + DescribeAdapterLuids();
        else if (shared && !windows && preferredAdapter.HasUuid)
            detail = $"未找到 UUID 0x{preferredAdapter.Uuid:X32} 的共享兼容设备。";

        LastError = detail + failures;
        throw new NotSupportedException(LastError);
    }

    /// <summary>
    ///     <para>只有明确的能力缺失可触发兼容合成，设备丢失和内存不足必须独立上报。</para>
    ///     <para>Only explicit capability failures allow fallback. Device loss and allocation failures must propagate separately.</para>
    /// </summary>
    internal static bool IsUnsupportedCapability(VkResult result) =>
        result is VkResult.ErrorExtensionNotPresent or VkResult.ErrorFeatureNotPresent or
                  VkResult.ErrorFormatNotSupported or VkResult.ErrorInvalidExternalHandle;

    /// <summary>
    ///     <para>按共享方式匹配适配器。D3D11 要求设备拥有有效 LUID，POSIX FD 共享使用 UUID。</para>
    ///     <para>Matches an adapter for the chosen sharing mode. D3D11 requires a usable device LUID, and POSIX FD sharing uses the UUID.</para>
    /// </summary>
    internal static bool MatchesSharedAdapter(GpuAdapterIdentity device, GpuAdapterIdentity preferred, bool usePosixFd = false) =>
        usePosixFd
            ? device.HasUuid && (preferred.IsAny || device.Uuid == preferred.Uuid)
            : device.HasLuid && (preferred.IsAny || device.Matches(preferred));

    /// <summary>
    ///     <para>获取当前逻辑设备（尚未创建设备时为预选候选设备）的 LUID 与 UUID 标识。</para>
    ///     <para>Gets the LUID and UUID identity of the current logical device, or of the preselected candidate before device creation.</para>
    /// </summary>
    /// <returns>
    ///     <para>物理适配器标识；取不到标识时各字段为 <c>0</c>。</para>
    ///     <para>The physical adapter identity, with zero fields when no identifier is available.</para>
    /// </returns>
    internal GpuAdapterIdentity GetDeviceAdapterIdentity()
    {
        for (int i = 0; i < _candidates.Length; i++)
        {
            if (_candidates[i].Device != _physicalDevice) continue;
            return new GpuAdapterIdentity(_candidates[i].LuidValid ? _candidates[i].Luid : 0, _candidates[i].Uuid);
        }

        return GpuAdapterIdentity.Any;
    }

    /// <summary>
    ///     <para>检查现有设备是否可用、匹配共享适配器并已启用平台所需的外部内存和同步扩展。</para>
    ///     <para>Checks that the existing device is usable, matches the shared adapter, and enables the platform's external memory and synchronization extensions.</para>
    /// </summary>
    /// <param name="preferredAdapter">
    ///     <para>目标适配器标识；<see cref="GpuAdapterIdentity.Any" /> 接受具有有效平台标识的任意共享设备。</para>
    ///     <para>Target adapter identity. <see cref="GpuAdapterIdentity.Any" /> accepts any shared device with a valid platform identifier.</para>
    /// </param>
    /// <returns>
    ///     <para>满足共享纹理要求时为 <see langword="true" />；否则为 <see langword="false" />，调用方需销毁并重建逻辑设备。</para>
    ///     <para><see langword="true" /> when the shared texture requirements hold; otherwise <see langword="false" /> and the caller must destroy and recreate the logical device.</para>
    /// </returns>
    internal bool IsDeviceCompatibleForShared(GpuAdapterIdentity preferredAdapter)
    {
        if (!HasDevice || IsDeviceUnusable) return false;

        if (!MatchesSharedAdapter(GetDeviceAdapterIdentity(), preferredAdapter, SupportsPosixFdSharing)) return false;

        return OperatingSystem.IsWindows()
            ? HasEnabledDeviceExtension(ExternalMemoryWin32ExtensionName) && HasEnabledDeviceExtension(KeyedMutexExtensionName)
            : SupportsPosixFdSharing &&
              HasEnabledDeviceExtension(ExternalMemoryFdExtensionName) &&
              HasEnabledDeviceExtension(ExternalSemaphoreFdExtensionName);
    }

    /// <summary>
    ///     <para>判断当前逻辑设备是否已启用指定名称的设备扩展。</para>
    ///     <para>Determines whether the current logical device enabled the named device extension.</para>
    /// </summary>
    /// <param name="name">
    ///     <para>设备扩展名称，例如 <c>VK_KHR_external_memory_win32</c>。</para>
    ///     <para>Device extension name such as <c>VK_KHR_external_memory_win32</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>设备存在且创建时启用了该扩展时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a device exists and was created with that extension enabled.</para>
    /// </returns>
    internal bool HasEnabledDeviceExtension(string name) =>
        HasDevice && Array.IndexOf(_enabledDeviceExtensions, name) >= 0;

    /// <summary>
    ///     <para>检查图形设备是否具备当前平台共享所需的标识与扩展。</para>
    ///     <para>Checks whether a graphics device has the identifiers and extensions needed for platform sharing.</para>
    /// </summary>
    private static bool TrySelectSharedDevice(VkInstanceApi api, in DeviceCandidate candidate, out string reason)
    {
        bool windows = OperatingSystem.IsWindows();
        if (windows ? !candidate.LuidValid || candidate.Luid == 0 : candidate.Uuid == UInt128.Zero)
        {
            reason = windows ? "缺少有效的 LUID" : "缺少有效的 UUID";
            return false;
        }

        string memoryExtension = windows ? ExternalMemoryWin32ExtensionName : ExternalMemoryFdExtensionName;
        if (!HasDeviceExtension(api, candidate.Device, memoryExtension))
        {
            reason = $"缺少设备扩展 {memoryExtension}";
            return false;
        }

        string syncExtension = windows ? KeyedMutexExtensionName : ExternalSemaphoreFdExtensionName;
        if (!HasDeviceExtension(api, candidate.Device, syncExtension))
        {
            reason = $"缺少设备扩展 {syncExtension}";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static uint FindGraphicsQueueFamily(VkInstanceApi api, VkPhysicalDevice physicalDevice)
    {
        uint familyCount = 0;
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, out familyCount);
        if (familyCount == 0) throw new NotSupportedException("设备未报告任何队列族。");

        VkQueueFamilyProperties[] families = new VkQueueFamilyProperties[familyCount];
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, families);

        for (int i = 0; i < families.Length; i++)
        {
            if ((families[i].queueFlags & VkQueueFlags.Graphics) != 0) return (uint)i;
        }

        throw new NotSupportedException("设备没有图形队列族。");
    }

    // 诊断用：把各候选的 LUID 拼成一行，便于定位首选适配器为何匹配失败。
    private string DescribeAdapterLuids()
    {
        StringBuilder builder = new();
        for (int i = 0; i < _candidates.Length; i++)
        {
            if (i > 0) builder.Append("、");
            builder.Append(DescribeDevice(_candidates[i]));
            builder.Append(" [LUID 0x");
            builder.Append(_candidates[i].LuidValid ? _candidates[i].Luid.ToString("X16") : "无效");
            builder.Append(']');
        }

        return builder.ToString();
    }

    /// <summary>
    ///     <para>获取验证层报告的第一条 Error 级消息原文；没有 Error 时为 <see langword="null" />。</para>
    ///     <para>Gets the raw text of the first Error-severity message reported by the validation layer, or <see langword="null" /> when none exists.</para>
    /// </summary>
    internal string? FirstValidationError => Volatile.Read(ref _firstValidationError);

    /// <summary>
    ///     <para>判断现有逻辑设备及其物理设备能否呈现该表面，从而决定重附着时能否复用设备。</para>
    ///     <para>Determines whether the existing logical device and its physical device can present to the surface, deciding whether the device can be reused on reattachment.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>待检查的呈现表面句柄。</para>
    ///     <para>The presentation surface handle to check.</para>
    /// </param>
    /// <returns>
    ///     <para>设备存在、物理设备具备交换链扩展与该表面的呈现队列、格式和呈现模式时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a device exists and its physical device provides the swapchain extension plus presentation queues, formats and present modes for the surface.</para>
    /// </returns>
    internal bool IsDeviceCompatibleWith(VkSurfaceKHR surface)
    {
        if (_device.IsNull || surface.IsNull) return false;

        VkInstanceApi api = InstanceApi;
        if (!HasDeviceExtension(api, _physicalDevice, SwapchainExtensionName)) return false;

        // 复用要求已建好的呈现队列族本身支持该表面，不能改用另一个未创建队列的队列族。
        VkResult result = api.vkGetPhysicalDeviceSurfaceSupportKHR(
            _physicalDevice, _presentQueueFamily, surface, out VkBool32 supported);
        if (result != VkResult.Success || !supported) return false;

        return HasSurfaceFormatAndPresentMode(api, _physicalDevice, surface, out _);
    }

    /// <summary>
    ///     <para>确认并释放全部已登记的在途子对象后，等待设备空闲并销毁逻辑设备，保留 Instance 以便后续重建。</para>
    ///     <para>Confirms and releases every retained in-flight child object, then waits for device idle and destroys the logical device while keeping the instance for later recreation.</para>
    /// </summary>
    /// <param name="completionConfirmed">
    ///     <para>调用方已确认所有提交完成或设备丢失时可省去再次等待。</para>
    ///     <para>Skips another wait when the caller has confirmed all submissions completed or the device was lost.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>仍有完成态无法确认的在途资源；此时不销毁逻辑设备，待确认后需再次调用。</para>
    ///     <para>In-flight resources whose completion is still unconfirmed remain; the logical device is not destroyed and the call must be repeated after confirmation.</para>
    /// </exception>
    internal void DestroyDevice(bool completionConfirmed = false)
    {
        if (_device.IsNull) return;

        // 登记的在途句柄完成态未确认时保留逻辑设备，否则后续清理会落在已销毁的设备上。
        if (!TryReleaseRetainedResources())
            throw new InvalidOperationException("仍有完成态无法确认的在途资源，逻辑设备暂不能销毁。");

        if (_deviceApi is not null)
        {
            if (!completionConfirmed) _deviceApi.vkDeviceWaitIdle();
            _deviceApi.vkDestroyDevice();
        }

        _device = VkDevice.Null;
        _deviceApi = null;
        _graphicsQueue = VkQueue.Null;
        _presentQueue = VkQueue.Null;
        _graphicsQueueFamily = 0;
        _presentQueueFamily = 0;
        NativeR16UnormTextureSupported = false;
        NativeR16UnormLinearFilterSupported = false;
        NativeR16G16UnormTextureSupported = false;
        NativeR16G16UnormLinearFilterSupported = false;
        _deviceUnusable = false;
        _enabledDeviceExtensions = [];
    }

    /// <summary>
    ///     <para>把当前逻辑设备标记为不可用；仅置位标志，不销毁任何对象，重复调用是幂等的。</para>
    ///     <para>Marks the current logical device as unusable; only sets a flag without destroying any object, and repeated calls are idempotent.</para>
    /// </summary>
    internal void MarkDeviceUnusable() => _deviceUnusable = true;

    /// <summary>
    ///     <para>预先为挂起在途子对象清理队列扩容至少一个槽位，确保后续在提交失败回滚路径上调用 <see cref="RetainPendingResources" /> 时不产生托管堆分配。</para>
    ///     <para>Pre-reserves at least one slot in the retained pending-resource queue so a subsequent <see cref="RetainPendingResources" /> call on a submit-failure rollback path performs zero managed allocations.</para>
    /// </summary>
    internal void ReservePendingResourceSlot()
    {
        _retainedPendingResources ??= new List<Action>(1);
        _retainedPendingResources.EnsureCapacity(_retainedPendingResources.Count + 1);
    }

    /// <summary>
    ///     <para>登记一个完成态尚未确认的在途子对象的清理动作，由本上下文在确认 GPU 终结后代为执行。</para>
    ///     <para>Registers the cleanup action of an in-flight child object whose completion is unconfirmed; this context runs it on the object's behalf once GPU termination is confirmed.</para>
    /// </summary>
    /// <param name="releasePendingResources">
    ///     <para>销毁该子对象全部句柄的动作；执行时逻辑设备必须仍然存在。</para>
    ///     <para>The action that destroys every handle of that child object; the logical device must still exist when it runs.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="releasePendingResources" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="releasePendingResources" /> is <see langword="null" />.</para>
    /// </exception>
    internal void RetainPendingResources(Action releasePendingResources)
    {
        ArgumentNullException.ThrowIfNull(releasePendingResources);

        _retainedPendingResources ??= new List<Action>();
        _retainedPendingResources.Add(releasePendingResources);
    }

    /// <summary>
    ///     <para>尝试释放全部已登记的在途子对象：先确认 GPU 已终结，再按登记的逆序执行清理动作。</para>
    ///     <para>Attempts to release every retained in-flight child object: confirms GPU termination first, then runs the cleanup actions in reverse registration order.</para>
    /// </summary>
    /// <returns>
    ///     <para>当前没有任何未确认的挂起资源时为 <see langword="true" />（包括从未登记、设备已不存在，或本次已全部释放）；完成态仍无法确认、登记保持不变时为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when no unconfirmed pending resource remains (never registered, device already gone, or all released now); <see langword="false" /> when completion is still unconfirmed and the registrations are kept.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         没有任何登记时直接返回，不产生额外的设备等待。<c>vkDeviceWaitIdle</c> 返回 <c>VK_ERROR_DEVICE_LOST</c>
    ///         同样视为全部已提交操作均已终结，允许销毁子对象；其他失败则不执行任何清理动作。
    ///     </para>
    ///     <para>
    ///         Returns immediately without any extra device wait when nothing is registered. <c>VK_ERROR_DEVICE_LOST</c> from
    ///         <c>vkDeviceWaitIdle</c> is equally treated as "all submitted operations have terminated", permitting child objects
    ///         to be destroyed; any other failure leaves every cleanup action unexecuted.
    ///     </para>
    /// </remarks>
    internal bool TryReleaseRetainedResources()
    {
        List<Action>? pending = _retainedPendingResources;
        if (pending is null || pending.Count == 0) return true;

        // 设备已不存在时登记的句柄随之失效，直接丢弃登记。
        if (_device.IsNull || _deviceApi is null)
        {
            _retainedPendingResources = null;
            return true;
        }

        VkResult idleResult = _deviceApi.vkDeviceWaitIdle();
        if (idleResult != VkResult.Success && idleResult != VkResult.ErrorDeviceLost) return false;

        // 先出队再执行：每个动作至多执行一次，执行期间再次进入本方法也不会重复销毁。
        while (pending.Count > 0)
        {
            Action releasePendingResources = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            releasePendingResources();
        }

        return true;
    }

    /// <summary>
    ///     <para>按设备、调试回调、Instance、Loader 的顺序释放全部 Vulkan 资源；仍有完成态无法确认的在途资源时，保留设备、调试回调与 Instance 并记录 <see cref="LastError" />。</para>
    ///     <para>Releases all Vulkan resources in device, debug messenger, instance and loader order; when in-flight resources remain whose completion is unconfirmed, it keeps the device, debug messenger and instance and records <see cref="LastError" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         保留分支有意选择泄漏而不是在设备销毁后清理在途句柄；对象同样视为已释放，后续调用为空操作。
    ///     </para>
    ///     <para>
    ///         The retaining branch deliberately leaks rather than cleaning in-flight handles after device destruction; the object is
    ///         still treated as disposed and later calls are no-ops.
    ///     </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 在途句柄的完成态仍无法确认时保留设备、调试回调与 Instance：泄漏优于在设备销毁后清理句柄。
        if (!TryReleaseRetainedResources())
        {
            LastError = "仍有完成态无法确认的在途资源，已保留逻辑设备、调试回调与 Instance，未执行 Vulkan 关闭。";
            return;
        }

        DestroyDevice();

        if (_debugMessenger.IsNotNull && _instanceApi is not null)
        {
            _instanceApi.vkDestroyDebugUtilsMessengerEXT(_debugMessenger);
            _debugMessenger = VkDebugUtilsMessengerEXT.Null;
        }

        if (_instance.IsNotNull && _instanceApi is not null)
        {
            _instanceApi.vkDestroyInstance();
            _instance = VkInstance.Null;
            _instanceApi = null;
        }

        if (_validationHandle.IsAllocated) _validationHandle.Free();
        if (_vulkanInitialized)
        {
            lock (LoaderLock)
            {
                if (--s_loaderUsers == 0) VulkanApi.vkShutdown();
                _vulkanInitialized = false;
            }
        }
    }

    // 每个实例独立记录诊断，避免第二个控件初始化时重置第一个控件的计数。
    // 任何异常都必须吞掉，不能让验证回调影响驱动状态。
    [UnmanagedCallersOnly]
    private static uint OnDebugMessage(
        VkDebugUtilsMessageSeverityFlagsEXT severity,
        VkDebugUtilsMessageTypeFlagsEXT type,
        VkDebugUtilsMessengerCallbackDataEXT* callbackData,
        void* userData)
    {
        _ = type;

        try
        {
            if (userData is null || GCHandle.FromIntPtr((nint)userData).Target is not VulkanContext context) return 0;
            bool isError = (severity & VkDebugUtilsMessageSeverityFlagsEXT.Error) != 0;
            if (isError)
            {
                Interlocked.Increment(ref context._validationErrorCount);
            }
            else if ((severity & VkDebugUtilsMessageSeverityFlagsEXT.Warning) != 0)
            {
                Interlocked.Increment(ref context._validationWarningCount);
            }
            else
            {
                return 0;
            }

            string? message = ReadMessage(callbackData);
            if (message is null) return 0;

            // 只保留首条 Error，避免后续消息覆盖最早的根因。
            if (isError) Interlocked.CompareExchange(ref context._firstValidationError, message, null);

            Console.Error.WriteLine($"[Vulkan] {message}");
        }
        catch (Exception exception)
        {
            // 回调不能向外抛异常；写 stderr 有再次失败的可能，这里只做尽力而为的记录。
            try
            {
                Console.Error.WriteLine($"[Vulkan] 验证回调异常: {exception.GetType().Name}: {exception.Message}");
            }
            catch
            {
                // 忽略。
            }
        }

        return 0;
    }

    private static string? ReadMessage(VkDebugUtilsMessengerCallbackDataEXT* callbackData)
    {
        if (callbackData is null || callbackData->pMessage is null) return null;

        string? message = Marshal.PtrToStringUTF8((nint)callbackData->pMessage);
        return string.IsNullOrEmpty(message) ? null : message;
    }

#if DEBUG
    private void CreateDebugMessenger()
    {
        VkDebugUtilsMessengerCreateInfoEXT createInfo = new()
        {
            messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
            messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation |
                          VkDebugUtilsMessageTypeFlagsEXT.Performance,
            pfnUserCallback = &OnDebugMessage,
            pUserData = (void*)GCHandle.ToIntPtr(_validationHandle),
        };

        VkDebugUtilsMessengerEXT messenger = VkDebugUtilsMessengerEXT.Null;
        VulkanApi.CheckResult(InstanceApi.vkCreateDebugUtilsMessengerEXT(in createInfo, out messenger), "创建调试消息回调失败。");
        _debugMessenger = messenger;
    }
#endif

    // 按 apiVersion 与图形队列过滤候选设备，并按离散 GPU 优先的稳定顺序保存，供附着表面时逐个校验呈现能力。
    private void SelectPhysicalDevice()
    {
        VkInstanceApi api = InstanceApi;

        uint deviceCount = 0;
        VkResult result;
        do
        {
            result = api.vkEnumeratePhysicalDevices(out deviceCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举 Vulkan 物理设备失败。");
        if (deviceCount == 0) throw new NotSupportedException("未找到任何 Vulkan 物理设备。");

        VkPhysicalDevice[] devices = new VkPhysicalDevice[deviceCount];
        do
        {
            result = api.vkEnumeratePhysicalDevices(devices);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举 Vulkan 物理设备失败。");

        DeviceCandidate[] eligible = new DeviceCandidate[devices.Length];
        int eligibleCount = 0;

        for (int i = 0; i < devices.Length; i++)
        {
            VkPhysicalDeviceProperties properties = api.vkGetPhysicalDeviceProperties(devices[i]);
            if (properties.apiVersion.Value < VulkanApi.VK_API_VERSION_1_1.Value) continue;
            if (!HasGraphicsQueue(api, devices[i])) continue;

            eligible[eligibleCount++] = new DeviceCandidate(devices[i], properties, ReadAdapterIdentity(api, devices[i]));
        }

        if (eligibleCount == 0)
        {
            LastError = "未找到 API 版本不低于 1.1 且具备图形队列的 Vulkan 物理设备。";
            throw new NotSupportedException(LastError);
        }

        // 两趟稳定排序：先离散 GPU，再其余设备，各自保持枚举顺序。
        DeviceCandidate[] ordered = new DeviceCandidate[eligibleCount];
        int index = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantDiscrete = pass == 0;
            for (int i = 0; i < eligibleCount; i++)
            {
                bool discrete = eligible[i].Properties.deviceType == VkPhysicalDeviceType.DiscreteGpu;
                if (discrete == wantDiscrete) ordered[index++] = eligible[i];
            }
        }

        _candidates = ordered;
        _physicalDevice = ordered[0].Device;
        ApplyDeviceProperties(ordered[0].Properties);
        Probe16BitTextureCapabilities(api, ordered[0].Device);
    }

    /// <summary>
    ///     <para>按目标所需的扩展和队列创建逻辑设备，记录实际启用的扩展。</para>
    ///     <para>Creates a logical device with target-specific extensions and queues, recording the enabled extensions.</para>
    /// </summary>
    private void CreateDevice(
        VkInstanceApi api, in DeviceCandidate candidate, QueueSelection selection, string[] extensions)
    {
        float* priorities = stackalloc float[1] { 1.0f };
        VkDeviceQueueCreateInfo* queueInfos = stackalloc VkDeviceQueueCreateInfo[selection.Shared ? 1 : 2];

        queueInfos[0] = new VkDeviceQueueCreateInfo
        {
            queueFamilyIndex = selection.GraphicsFamily,
            queueCount = 1,
            pQueuePriorities = priorities,
        };

        if (!selection.Shared)
        {
            queueInfos[1] = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = selection.PresentFamily,
                queueCount = 1,
                pQueuePriorities = priorities,
            };
        }

        if (HasDeviceExtension(api, candidate.Device, PortabilitySubset)) extensions = [.. extensions, PortabilitySubset];
        using VkStringArray deviceExtensions = new(extensions);
        VkDeviceCreateInfo createInfo = new()
        {
            queueCreateInfoCount = selection.Shared ? 1u : 2u,
            pQueueCreateInfos = queueInfos,
            enabledExtensionCount = deviceExtensions.Length,
            ppEnabledExtensionNames = deviceExtensions,
        };

        VkDevice device = VkDevice.Null;
        VulkanApi.CheckResult(api.vkCreateDevice(candidate.Device, in createInfo, out device), "创建 Vulkan 逻辑设备失败。");
        _device = device;
        _enabledDeviceExtensions = extensions;
        LastError = null;
        _deviceApi = VulkanApi.GetApi(_instance, device);
        _physicalDevice = candidate.Device;
        ApplyDeviceProperties(candidate.Properties);
        Probe16BitTextureCapabilities(api, candidate.Device);
        _graphicsQueueFamily = selection.GraphicsFamily;
        _presentQueueFamily = selection.PresentFamily;

        VkQueue graphicsQueue = VkQueue.Null;
        _deviceApi.vkGetDeviceQueue(_graphicsQueueFamily, 0, out graphicsQueue);
        _graphicsQueue = graphicsQueue;

        if (selection.Shared)
        {
            _presentQueue = graphicsQueue;
        }
        else
        {
            VkQueue presentQueue = VkQueue.Null;
            _deviceApi.vkGetDeviceQueue(_presentQueueFamily, 0, out presentQueue);
            _presentQueue = presentQueue;
        }
    }

    // 逐个校验候选设备对当前表面的呈现能力；失败原因用于汇总诊断，不抛异常。
    private static bool TrySelectForSurface(
        VkInstanceApi api, in DeviceCandidate candidate, VkSurfaceKHR surface,
        out QueueSelection selection, out string reason)
    {
        selection = default;

        if (!HasDeviceExtension(api, candidate.Device, SwapchainExtensionName))
        {
            reason = $"缺少设备扩展 {SwapchainExtensionName}";
            return false;
        }

        if (!TrySelectQueueFamilies(api, candidate.Device, surface, out selection, out reason)) return false;

        if (!HasSurfaceFormatAndPresentMode(api, candidate.Device, surface, out reason)) return false;

        reason = string.Empty;
        return true;
    }

    // 表面必须至少提供一个格式与一个呈现模式，否则无法建立 Swapchain。
    private static bool HasSurfaceFormatAndPresentMode(
        VkInstanceApi api, VkPhysicalDevice physicalDevice, VkSurfaceKHR surface, out string reason)
    {
        uint formatCount = 0;
        VkResult result;
        do
        {
            result = api.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out formatCount);
        } while (result == VkResult.Incomplete);

        if (result != VkResult.Success || formatCount == 0)
        {
            reason = "表面未提供任何 Swapchain 格式";
            return false;
        }

        uint modeCount = 0;
        do
        {
            result = api.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out modeCount);
        } while (result == VkResult.Incomplete);

        if (result != VkResult.Success || modeCount == 0)
        {
            reason = "表面未提供任何呈现模式";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static bool TrySelectQueueFamilies(
        VkInstanceApi api, VkPhysicalDevice physicalDevice, VkSurfaceKHR surface,
        out QueueSelection selection, out string reason)
    {
        selection = default;

        uint familyCount = 0;
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, out familyCount);
        if (familyCount == 0)
        {
            reason = "设备未报告任何队列族";
            return false;
        }

        VkQueueFamilyProperties[] families = new VkQueueFamilyProperties[familyCount];
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, families);

        int graphicsOnly = -1;
        int presentOnly = -1;

        for (int i = 0; i < families.Length; i++)
        {
            bool hasGraphics = (families[i].queueFlags & VkQueueFlags.Graphics) != 0;

            VkResult result = api.vkGetPhysicalDeviceSurfaceSupportKHR(
                physicalDevice, (uint)i, surface, out VkBool32 supported);
            if (result != VkResult.Success)
            {
                reason = "查询队列族的表面呈现支持失败";
                return false;
            }

            bool hasPresent = supported;
            if (hasGraphics && hasPresent)
            {
                selection = new QueueSelection((uint)i, (uint)i, true);
                reason = string.Empty;
                return true;
            }

            if (hasGraphics && graphicsOnly < 0) graphicsOnly = i;
            if (hasPresent && presentOnly < 0) presentOnly = i;
        }

        if (graphicsOnly >= 0 && presentOnly >= 0)
        {
            selection = new QueueSelection((uint)graphicsOnly, (uint)presentOnly, false);
            reason = string.Empty;
            return true;
        }

        reason = "没有队列族同时支持图形与表面呈现";
        return false;
    }

    private void ApplyDeviceProperties(VkPhysicalDeviceProperties properties)
    {
        DeviceApiVersion = properties.apiVersion.Value;
        DriverVersion = properties.driverVersion;
        DeviceName = VkStringInterop.ConvertToManaged(properties.deviceName) ?? "n/a";
    }

    // 四个能力位独立记录：R16_UNORM 承载全部 10-bit 亮度平面与 Yuv420P10Le 的色度平面，
    // R16G16_UNORM 只被 P010 的交错色度需要；线性过滤只决定色度能否交给 sampler 插值。
    // 各像素格式按自己实际用到的格式判断，不在这里捆绑成单一开关。
    private void Probe16BitTextureCapabilities(VkInstanceApi api, VkPhysicalDevice physicalDevice)
    {
        const VkFormatFeatureFlags required = VkFormatFeatureFlags.SampledImage | VkFormatFeatureFlags.TransferDst;

        api.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.R16Unorm, out VkFormatProperties r16Props);
        api.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.R16G16Unorm, out VkFormatProperties r16G16Props);

        NativeR16UnormTextureSupported = (r16Props.optimalTilingFeatures & required) == required;
        NativeR16UnormLinearFilterSupported = (r16Props.optimalTilingFeatures & VkFormatFeatureFlags.SampledImageFilterLinear) != 0;
        NativeR16G16UnormTextureSupported = (r16G16Props.optimalTilingFeatures & required) == required;
        NativeR16G16UnormLinearFilterSupported = (r16G16Props.optimalTilingFeatures & VkFormatFeatureFlags.SampledImageFilterLinear) != 0;
    }

    private static string DescribeDevice(in DeviceCandidate candidate)
    {
        // deviceName 是固定缓冲区，需先复制到本地结构再读取。
        VkPhysicalDeviceProperties properties = candidate.Properties;
        string name = VkStringInterop.ConvertToManaged(properties.deviceName) ?? "n/a";
        return $"{name} ({properties.deviceType})";
    }

    private static bool HasGraphicsQueue(VkInstanceApi api, VkPhysicalDevice physicalDevice)
    {
        uint familyCount = 0;
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, out familyCount);
        if (familyCount == 0) return false;

        VkQueueFamilyProperties[] families = new VkQueueFamilyProperties[familyCount];
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, families);

        for (int i = 0; i < families.Length; i++)
        {
            if ((families[i].queueFlags & VkQueueFlags.Graphics) != 0) return true;
        }

        return false;
    }

    private void RequireInstanceExtension(string name)
    {
        if (HasInstanceExtension(name)) return;

        LastError = $"当前 Vulkan 实现缺少必需实例扩展 {name}。";
        throw new NotSupportedException(LastError);
    }

#if DEBUG
    private void RequireInstanceLayer(string name)
    {
        if (HasInstanceLayer(name)) return;

        LastError = $"未找到必需的 Vulkan 验证层 {name}，请安装 Vulkan SDK 后重新运行 Debug 验收。";
        throw new InvalidOperationException(LastError);
    }
#endif

    private static bool HasDeviceExtension(VkInstanceApi api, VkPhysicalDevice physicalDevice, string name)
    {
        uint extensionCount = 0;
        VkResult result;
        do
        {
            result = api.vkEnumerateDeviceExtensionProperties(physicalDevice, out extensionCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举设备扩展失败。");
        if (extensionCount == 0) return false;

        VkExtensionProperties[] properties = new VkExtensionProperties[extensionCount];
        do
        {
            result = api.vkEnumerateDeviceExtensionProperties(physicalDevice, properties);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举设备扩展失败。");

        for (int i = 0; i < properties.Length; i++)
        {
            VkExtensionProperties property = properties[i];
            string extensionName = VkStringInterop.ConvertToManaged(property.extensionName) ?? string.Empty;
            if (string.Equals(extensionName, name, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static bool HasInstanceExtension(string name)
    {
        uint extensionCount = 0;
        VkResult result;
        do
        {
            result = VulkanApi.vkEnumerateInstanceExtensionProperties(out extensionCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举实例扩展失败。");
        if (extensionCount == 0) return false;

        VkExtensionProperties[] properties = new VkExtensionProperties[extensionCount];
        do
        {
            result = VulkanApi.vkEnumerateInstanceExtensionProperties(properties);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举实例扩展失败。");

        for (int i = 0; i < properties.Length; i++)
        {
            VkExtensionProperties property = properties[i];
            string extensionName = VkStringInterop.ConvertToManaged(property.extensionName) ?? string.Empty;
            if (string.Equals(extensionName, name, StringComparison.Ordinal)) return true;
        }

        return false;
    }

#if DEBUG
    private static bool HasInstanceLayer(string name)
    {
        uint layerCount = 0;
        VkResult result;
        do
        {
            result = VulkanApi.vkEnumerateInstanceLayerProperties(out layerCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举实例层失败。");
        if (layerCount == 0) return false;

        VkLayerProperties[] properties = new VkLayerProperties[layerCount];
        do
        {
            result = VulkanApi.vkEnumerateInstanceLayerProperties(properties);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "枚举实例层失败。");

        for (int i = 0; i < properties.Length; i++)
        {
            VkLayerProperties property = properties[i];
            string layerName = VkStringInterop.ConvertToManaged(property.layerName) ?? string.Empty;
            if (string.Equals(layerName, name, StringComparison.Ordinal)) return true;
        }

        return false;
    }
#endif

    private readonly record struct QueueSelection(uint GraphicsFamily, uint PresentFamily, bool Shared);

    // LUID 与 UUID 用于把 Vulkan 物理设备与 UI 合成器所在的 D3D11 适配器对齐；
    // 二者都来自 VkPhysicalDeviceIDProperties，其中 deviceLUID 只在 Windows 上有效。
    private readonly record struct DeviceCandidate(
        VkPhysicalDevice Device, VkPhysicalDeviceProperties Properties, AdapterIdentity Identity)
    {
        internal ulong Luid => Identity.Luid;
        internal UInt128 Uuid => Identity.Uuid;
        internal bool LuidValid => Identity.LuidValid;
    }

    private readonly record struct AdapterIdentity(ulong Luid, UInt128 Uuid, bool LuidValid);

    // 通过 vkGetPhysicalDeviceProperties2 链入 VkPhysicalDeviceIDProperties 读取 LUID/UUID；
    // fixed buffer 需用 unsafe 指针读取，deviceLUIDValid 为假时按"无 LUID"处理。
    private static AdapterIdentity ReadAdapterIdentity(VkInstanceApi api, VkPhysicalDevice physicalDevice)
    {
        VkPhysicalDeviceIDProperties identityProperties = new();
        VkPhysicalDeviceProperties2 properties = new() { pNext = &identityProperties };
        api.vkGetPhysicalDeviceProperties2(physicalDevice, &properties);

        UInt128 uuid = BinaryPrimitives.ReadUInt128LittleEndian(new ReadOnlySpan<byte>(identityProperties.deviceUUID, 16));

        ulong luid = 0;
        bool luidValid = identityProperties.deviceLUIDValid;
        if (luidValid)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(identityProperties.deviceLUID, 4));
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(identityProperties.deviceLUID + 4, 4));
            luid = ((ulong)high << 32) | low;
        }

        return new AdapterIdentity(luid, uuid, luidValid);
    }
}
