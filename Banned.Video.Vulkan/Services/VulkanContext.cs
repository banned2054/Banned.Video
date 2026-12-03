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
///         初始化阶段只枚举并排序候选物理设备（离散 GPU 优先），不接触呈现表面；逻辑设备在附着表面后创建，选择时按实际表面
///         逐个校验交换链扩展、图形/呈现队列族与表面格式/呈现模式。重新附着到呈现能力不兼容的表面时由调用方先释放设备相关资源，
///         再调用 <see cref="DestroyDevice" /> 并重建。所有销毁入口都按句柄是否为空防重复。
///     </para>
///     <para>
///         Initialization only enumerates and orders candidate physical devices (discrete GPUs first) without touching a surface.
///         The logical device is created after a presentation surface is attached, validating the swapchain extension,
///         graphics/present queue families and surface formats/present modes for that actual surface. When reattaching to a
///         surface with incompatible presentation capabilities, the caller releases device-owned resources first, then calls
///         <see cref="DestroyDevice" /> and recreates it. Every destroy path is idempotent.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanContext : IDisposable
{
    private const string ValidationLayerName = "VK_LAYER_KHRONOS_validation";
    private const string SurfaceExtensionName = "VK_KHR_surface";
    private const string Win32SurfaceExtensionName = "VK_KHR_win32_surface";
    private const string DebugUtilsExtensionName = "VK_EXT_debug_utils";
    private const string SwapchainExtensionName = "VK_KHR_swapchain";

    // 验证层回调可能来自驱动线程，计数使用 Interlocked 保证可见性与原子性。
    private static int s_validationErrorCount;
    private static int s_validationWarningCount;

    // 回调是静态方法，首条 Error 原文通过静态字段带出，供诊断读取。
    private static string? s_firstValidationError;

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
    internal uint ValidationErrorCount => (uint)Volatile.Read(ref s_validationErrorCount);

    /// <summary>
    ///     <para>获取验证层累计报告的 Warning 级消息数量。</para>
    ///     <para>Gets the accumulated number of Warning-severity messages reported by the validation layer.</para>
    /// </summary>
    internal uint ValidationWarningCount => (uint)Volatile.Read(ref s_validationWarningCount);

    /// <summary>
    ///     <para>获取 Vulkan 实例句柄；未初始化时为 <see cref="VkInstance.Null" />。</para>
    ///     <para>Gets the Vulkan instance handle, or <see cref="VkInstance.Null" /> before initialization.</para>
    /// </summary>
    internal VkInstance Instance => _instance;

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
    ///     <para>获取逻辑设备函数表；设备未创建时抛出 <see cref="InvalidOperationException" />。</para>
    ///     <para>Gets the device-level function table; throws <see cref="InvalidOperationException" /> when no device exists.</para>
    /// </summary>
    internal VkDeviceApi DeviceApi => _deviceApi ?? throw new InvalidOperationException("Vulkan 逻辑设备尚未创建。");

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

        VulkanApi.CheckResult(VulkanApi.vkInitialize(), "初始化 Vulkan Loader 失败。");
        _vulkanInitialized = true;

        try
        {
            VkVersion loaderVersion = VulkanApi.vkEnumerateInstanceVersion();
            if (loaderVersion.Value < VulkanApi.VK_API_VERSION_1_1.Value)
            {
                throw new NotSupportedException($"Vulkan Loader 版本 {loaderVersion} 低于要求的 1.1。");
            }

            InstanceApiVersion = VulkanApi.VK_API_VERSION_1_1.Value;
            Interlocked.Exchange(ref s_validationErrorCount, 0);
            Interlocked.Exchange(ref s_validationWarningCount, 0);
            Volatile.Write(ref s_firstValidationError, null);

            RequireInstanceExtension(SurfaceExtensionName);
            RequireInstanceExtension(Win32SurfaceExtensionName);

#if DEBUG
            ValidationEnabled = true;
            RequireInstanceLayer(ValidationLayerName);
            RequireInstanceExtension(DebugUtilsExtensionName);
            string[] extensionNames = { SurfaceExtensionName, Win32SurfaceExtensionName, DebugUtilsExtensionName };
            string[] layerNames = { ValidationLayerName };
#else
            ValidationEnabled = false;
            string[] extensionNames = { SurfaceExtensionName, Win32SurfaceExtensionName };
            string[] layerNames = Array.Empty<string>();
#endif

            using VkStringArray extensions = new(extensionNames);
            using VkStringArray layers = new(layerNames);

            VkApplicationInfo applicationInfo = new()
            {
                applicationVersion = new VkVersion(1, 0, 0),
                engineVersion = new VkVersion(1, 0, 0),
                apiVersion = VulkanApi.VK_API_VERSION_1_1,
            };

            VkInstanceCreateInfo createInfo = new()
            {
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
    ///     <para>Instance 尚未初始化，或已存在逻辑设备。</para>
    ///     <para>The instance is not initialized, or a logical device already exists.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>没有任何候选设备能同时满足图形、呈现与交换链要求。</para>
    ///     <para>No candidate device satisfies the graphics, presentation and swapchain requirements together.</para>
    /// </exception>
    internal void InitializeDevice(VkSurfaceKHR surface)
    {
        if (_instance.IsNull) throw new InvalidOperationException("必须先初始化 Vulkan Instance 才能创建逻辑设备。");
        if (_device.IsNotNull) return;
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
                CreateDevice(api, candidate, selection);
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
    ///     <para>获取验证层报告的第一条 Error 级消息原文；没有 Error 时为 <see langword="null" />。</para>
    ///     <para>Gets the raw text of the first Error-severity message reported by the validation layer, or <see langword="null" /> when none exists.</para>
    /// </summary>
    internal string? FirstValidationError => Volatile.Read(ref s_firstValidationError);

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
    ///     <para>等待设备空闲后销毁逻辑设备，保留 Instance 以便后续重建。</para>
    ///     <para>Waits for device idle and destroys the logical device while keeping the instance for later recreation.</para>
    /// </summary>
    internal void DestroyDevice()
    {
        if (_device.IsNull) return;

        if (_deviceApi is not null)
        {
            _deviceApi.vkDeviceWaitIdle();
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
    }

    /// <summary>
    ///     <para>按设备、调试回调、Instance、Loader 的顺序释放全部 Vulkan 资源。</para>
    ///     <para>Releases all Vulkan resources in device, debug messenger, instance and loader order.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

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

        if (_vulkanInitialized)
        {
            VulkanApi.vkShutdown();
            _vulkanInitialized = false;
        }
    }

    // 回调来自驱动线程：Warning/Error 原文写入 stderr 便于运行时定位 VUID，同时首条 Error 存入静态字段供诊断读取。
    // 任何异常都必须吞掉，不能让验证回调影响驱动状态。
    [UnmanagedCallersOnly]
    private static uint OnDebugMessage(
        VkDebugUtilsMessageSeverityFlagsEXT severity,
        VkDebugUtilsMessageTypeFlagsEXT type,
        VkDebugUtilsMessengerCallbackDataEXT* callbackData,
        void* userData)
    {
        _ = type;
        _ = userData;

        try
        {
            bool isError = (severity & VkDebugUtilsMessageSeverityFlagsEXT.Error) != 0;
            if (isError)
            {
                Interlocked.Increment(ref s_validationErrorCount);
            }
            else if ((severity & VkDebugUtilsMessageSeverityFlagsEXT.Warning) != 0)
            {
                Interlocked.Increment(ref s_validationWarningCount);
            }
            else
            {
                return 0;
            }

            string? message = ReadMessage(callbackData);
            if (message is null) return 0;

            // 只保留首条 Error，避免后续消息覆盖最早的根因。
            if (isError && Volatile.Read(ref s_firstValidationError) is null)
            {
                Volatile.Write(ref s_firstValidationError, message);
            }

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

            eligible[eligibleCount++] = new DeviceCandidate(devices[i], properties);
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

    private void CreateDevice(VkInstanceApi api, in DeviceCandidate candidate, QueueSelection selection)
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

        using VkStringArray deviceExtensions = new(new[] { SwapchainExtensionName });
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

    private readonly record struct DeviceCandidate(VkPhysicalDevice Device, VkPhysicalDeviceProperties Properties);
}
