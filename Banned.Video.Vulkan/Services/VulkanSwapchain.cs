using System.Text;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>封装 Swapchain、其图像视图与按图像索引分配的呈现 Semaphore，并负责呈现边界的图像布局转换。</para>
///     <para>Encapsulates the swapchain, its image views and the per-image present semaphores, and owns the image layout transitions at the presentation boundaries.</para>
/// </summary>
/// <remarks>
///     <para>
///         呈现模式固定为 <c>FIFO</c>，只接受 <c>B8G8R8A8_UNORM</c> / <c>R8G8B8A8_UNORM</c> 与 <c>SRGB_NONLINEAR</c> 的组合。
///         实例本身在重建期间保持稳定，使持有本对象的渲染器无需更换引用；旧 Swapchain 句柄、图像视图与呈现 Semaphore
///         在重建时进入退役列表，直到调用方确认新 Swapchain 首次呈现成功后由 <see cref="CollectRetired" /> 回收。
///         渲染器的最终 Pass 首尾布局固定为 <c>COLOR_ATTACHMENT_OPTIMAL</c>，与本类型记录的获取/呈现转换配对。
///     </para>
///     <para>
///         The present mode is always <c>FIFO</c> and only <c>B8G8R8A8_UNORM</c> / <c>R8G8B8A8_UNORM</c> paired with
///         <c>SRGB_NONLINEAR</c> is accepted. The instance stays stable across rebuilds so renderers holding it never see a stale reference.
///         Old swapchain handles, image views and present semaphores are retired during a rebuild and released by
///         <see cref="CollectRetired" /> once the caller confirms the new swapchain presented successfully for the first time.
///         A renderer's final pass keeps <c>COLOR_ATTACHMENT_OPTIMAL</c> at both ends, pairing with the acquire and present
///         transitions this type records.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanSwapchain : IDisposable
{
    private const uint UndefinedExtent = uint.MaxValue;

    private readonly VulkanContext _context;
    private readonly List<RetiredSwapchain> _retired = new(4);

    private VkSwapchainKHR _swapchain = VkSwapchainKHR.Null;
    private VkImage[] _images = Array.Empty<VkImage>();
    private VkImageView[] _views = Array.Empty<VkImageView>();
    private VkSemaphore[] _presentSemaphores = Array.Empty<VkSemaphore>();
    private bool[] _imagePresented = Array.Empty<bool>();
    private uint _imageCount;
    private bool _disposed;

    /// <summary>
    ///     <para>绑定上下文并准备空的 Swapchain 状态。</para>
    ///     <para>Binds the context and prepares empty swapchain state.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    internal VulkanSwapchain(VulkanContext context) => _context = context;

    /// <summary>
    ///     <para>获取底层 Swapchain 句柄。</para>
    ///     <para>Gets the underlying swapchain handle.</para>
    /// </summary>
    internal VkSwapchainKHR Handle => _swapchain;

    /// <summary>
    ///     <para>获取实际选用的 Swapchain 图像范围。</para>
    ///     <para>Gets the image extent actually selected for the swapchain.</para>
    /// </summary>
    internal VkExtent2D Extent { get; private set; }

    /// <summary>
    ///     <para>获取实际选用的 Swapchain 图像格式。</para>
    ///     <para>Gets the image format actually selected for the swapchain.</para>
    /// </summary>
    internal VkFormat Format { get; private set; } = VkFormat.Undefined;

    /// <summary>
    ///     <para>获取 Swapchain 图像句柄，用于在命令缓冲中记录布局转换。</para>
    ///     <para>Gets the swapchain image handles used to record layout transitions in a command buffer.</para>
    /// </summary>
    internal VkImage[] Images => _images;

    /// <summary>
    ///     <para>获取与 Swapchain 图像一一对应的图像视图。</para>
    ///     <para>Gets the image views matching the swapchain images one to one.</para>
    /// </summary>
    internal VkImageView[] Views => _views;

    /// <summary>
    ///     <para>获取按 Swapchain 图像索引分配的呈现 Semaphore。</para>
    ///     <para>Gets the present semaphores allocated per swapchain image index.</para>
    /// </summary>
    internal VkSemaphore[] PresentSemaphores => _presentSemaphores;

    /// <summary>
    ///     <para>获取 Swapchain 图像数量。</para>
    ///     <para>Gets the swapchain image count.</para>
    /// </summary>
    internal uint ImageCount => _imageCount;

    /// <summary>
    ///     <para>获取可用于诊断输出的格式与色彩空间描述。</para>
    ///     <para>Gets a format and color-space description suitable for diagnostics.</para>
    /// </summary>
    internal string FormatName { get; private set; } = "n/a";

    /// <summary>
    ///     <para>按表面能力创建 Swapchain、图像视图与呈现 Semaphore；对象必须尚未持有 Swapchain。</para>
    ///     <para>Creates the swapchain, image views and present semaphores according to the surface capabilities; the object must not hold a swapchain yet.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>呈现表面句柄。</para>
    ///     <para>The presentation surface handle.</para>
    /// </param>
    /// <param name="requestedWidth">
    ///     <para>期望的物理像素宽度；表面自定尺寸时被忽略。</para>
    ///     <para>The desired physical pixel width; ignored when the surface dictates the extent.</para>
    /// </param>
    /// <param name="requestedHeight">
    ///     <para>期望的物理像素高度；表面自定尺寸时被忽略。</para>
    ///     <para>The desired physical pixel height; ignored when the surface dictates the extent.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>已存在 Swapchain，应改用 <see cref="Rebuild" />。</para>
    ///     <para>A swapchain already exists; use <see cref="Rebuild" /> instead.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>请求尺寸为零。</para>
    ///     <para>The requested size is zero.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>表面不支持颜色附着或 <c>FIFO</c> 呈现，或没有 <c>B8G8R8A8_UNORM</c> / <c>R8G8B8A8_UNORM</c> 与 <c>SRGB_NONLINEAR</c> 的格式组合。</para>
    ///     <para>The surface does not support color attachment, <c>FIFO</c> presentation, or a <c>B8G8R8A8_UNORM</c> / <c>R8G8B8A8_UNORM</c> format combined with <c>SRGB_NONLINEAR</c>.</para>
    /// </exception>
    internal void Create(VkSurfaceKHR surface, uint requestedWidth, uint requestedHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_swapchain.IsNotNull) throw new InvalidOperationException("Swapchain 已创建，应改用 Rebuild。");

        CreateResources(surface, requestedWidth, requestedHeight, VkSwapchainKHR.Null);
    }

    /// <summary>
    ///     <para>查询表面当前能力并判断能否按正的像素尺寸建立或重建 Swapchain；窗口最小化等情况下表面尺寸为 <c>0×0</c> 时返回 <see langword="false" />。</para>
    ///     <para>Queries current surface capabilities and checks whether a swapchain can be created or rebuilt with a positive extent; returns <see langword="false" /> when the surface extent is <c>0×0</c> (for example while minimized).</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>呈现表面句柄。</para>
    ///     <para>The presentation surface handle.</para>
    /// </param>
    /// <param name="requestedWidth">
    ///     <para>期望的物理像素宽度。</para>
    ///     <para>The desired physical pixel width.</para>
    /// </param>
    /// <param name="requestedHeight">
    ///     <para>期望的物理像素高度。</para>
    ///     <para>The desired physical pixel height.</para>
    /// </param>
    /// <returns>
    ///     <para>表面能力有效且最终选定的宽高均为正时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when surface capabilities succeed and the selected width and height are both positive.</para>
    /// </returns>
    internal bool HasPresentableExtent(VkSurfaceKHR surface, uint requestedWidth, uint requestedHeight)
    {
        if (_disposed || surface.IsNull || requestedWidth == 0 || requestedHeight == 0) return false;

        VkResult result = _context.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
            _context.PhysicalDevice, surface, out VkSurfaceCapabilitiesKHR capabilities);
        if (result != VkResult.Success) return false;

        VkExtent2D extent = SelectExtent(capabilities, requestedWidth, requestedHeight);
        return extent.width > 0 && extent.height > 0;
    }

    /// <summary>
    ///     <para>等待设备空闲后把当前 Swapchain 移入退役列表，并按新尺寸创建新的 Swapchain；调用前必须确保设备空闲。</para>
    ///     <para>Moves the current swapchain into the retired list after the device is idle and creates a new one at the new size; the device must be idle before calling.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>呈现表面句柄。</para>
    ///     <para>The presentation surface handle.</para>
    /// </param>
    /// <param name="requestedWidth">
    ///     <para>期望的物理像素宽度。</para>
    ///     <para>The desired physical pixel width.</para>
    /// </param>
    /// <param name="requestedHeight">
    ///     <para>期望的物理像素高度。</para>
    ///     <para>The desired physical pixel height.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>当前没有可重建的 Swapchain。</para>
    ///     <para>There is no swapchain to rebuild.</para>
    /// </exception>
    internal void Rebuild(VkSurfaceKHR surface, uint requestedWidth, uint requestedHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_swapchain.IsNull) throw new InvalidOperationException("当前没有可重建的 Swapchain。");

        VkSwapchainKHR retiredHandle = _swapchain;
        _retired.Add(new RetiredSwapchain(retiredHandle, _views, _presentSemaphores));
        _swapchain = VkSwapchainKHR.Null;
        _images = Array.Empty<VkImage>();
        _views = Array.Empty<VkImageView>();
        _presentSemaphores = Array.Empty<VkSemaphore>();
        _imageCount = 0;

        // 通过 oldSwapchain 交接旧句柄，避免同名原生窗口仍被旧 Swapchain 占用时创建失败。
        CreateResources(surface, requestedWidth, requestedHeight, retiredHandle);
    }

    /// <summary>
    ///     <para>销毁全部退役 Swapchain 及其视图与呈现 Semaphore；仅在新 Swapchain 首次呈现成功后被调用，确保呈现引擎不再引用这些 Semaphore。</para>
    ///     <para>Destroys all retired swapchains with their views and present semaphores; call it only after the new swapchain presented successfully so the presentation engine no longer references those semaphores.</para>
    /// </summary>
    internal void CollectRetired()
    {
        if (_retired.Count == 0) return;

        if (_context.HasDevice) DestroyRetiredResources();

        _retired.Clear();
    }

    /// <summary>
    ///     <para>销毁当前 Swapchain、全部退役 Swapchain 及其视图与 Semaphore；句柄为空的部分自动跳过。</para>
    ///     <para>Destroys the current swapchain, every retired swapchain and their views and semaphores, skipping null handles.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_context.HasDevice) return;

        DestroyCurrentResources();
        DestroyRetiredResources();
        _retired.Clear();
    }

    private void CreateResources(
        VkSurfaceKHR surface, uint requestedWidth, uint requestedHeight, VkSwapchainKHR oldSwapchain)
    {
        if (requestedWidth == 0 || requestedHeight == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedWidth), "Swapchain 请求尺寸必须为正。");
        }

        VkInstanceApi api = _context.InstanceApi;
        VkDeviceApi deviceApi = _context.DeviceApi;

        api.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
            _context.PhysicalDevice, surface, out VkSurfaceCapabilitiesKHR capabilities);

        if ((capabilities.supportedUsageFlags & VkImageUsageFlags.ColorAttachment) == 0)
        {
            throw new NotSupportedException("呈现表面不支持 VK_IMAGE_USAGE_COLOR_ATTACHMENT。");
        }

        VkSurfaceFormatKHR surfaceFormat = SelectSurfaceFormat(api, _context.PhysicalDevice, surface);
        VkPresentModeKHR presentMode = SelectPresentMode(api, _context.PhysicalDevice, surface);
        VkExtent2D extent = SelectExtent(capabilities, requestedWidth, requestedHeight);
        if (extent.width == 0 || extent.height == 0)
        {
            throw new InvalidOperationException("呈现表面当前尺寸为零，无法创建 Swapchain。");
        }

        uint imageCount = SelectImageCount(capabilities);
        VkSurfaceTransformFlagsKHR preTransform = SelectPreTransform(capabilities);
        VkCompositeAlphaFlagsKHR compositeAlpha = SelectCompositeAlpha(capabilities);

        bool sharedQueues = _context.GraphicsQueueFamily == _context.PresentQueueFamily;
        uint* familyIndices = stackalloc uint[2];
        familyIndices[0] = _context.GraphicsQueueFamily;
        familyIndices[1] = _context.PresentQueueFamily;

        VkSwapchainCreateInfoKHR createInfo = new()
        {
            surface = surface,
            minImageCount = imageCount,
            imageFormat = surfaceFormat.format,
            imageColorSpace = surfaceFormat.colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment,
            imageSharingMode = sharedQueues ? VkSharingMode.Exclusive : VkSharingMode.Concurrent,
            queueFamilyIndexCount = sharedQueues ? 0u : 2u,
            pQueueFamilyIndices = sharedQueues ? null : familyIndices,
            preTransform = preTransform,
            compositeAlpha = compositeAlpha,
            presentMode = presentMode,
            clipped = true,
            oldSwapchain = oldSwapchain,
        };

        VkSwapchainKHR swapchain = VkSwapchainKHR.Null;
        VkResult result = deviceApi.vkCreateSwapchainKHR(in createInfo, out swapchain);
        VulkanApi.CheckResult(result, "创建 Swapchain 失败。");

        uint actualImageCount = 0;
        do
        {
            result = deviceApi.vkGetSwapchainImagesKHR(swapchain, out actualImageCount);
        } while (result == VkResult.Incomplete);

        if (result != VkResult.Success || actualImageCount == 0)
        {
            deviceApi.vkDestroySwapchainKHR(swapchain);
            VulkanApi.CheckResult(result, "查询 Swapchain 图像数量失败。");
            throw new InvalidOperationException("Swapchain 未包含任何图像。");
        }

        VkImage[] images = new VkImage[actualImageCount];
        do
        {
            result = deviceApi.vkGetSwapchainImagesKHR(swapchain, images);
        } while (result == VkResult.Incomplete);

        if (result != VkResult.Success)
        {
            deviceApi.vkDestroySwapchainKHR(swapchain);
            VulkanApi.CheckResult(result, "获取 Swapchain 图像失败。");
        }

        _swapchain = swapchain;
        Format = surfaceFormat.format;
        Extent = extent;
        FormatName = surfaceFormat.format + " / " + surfaceFormat.colorSpace;
        _imageCount = actualImageCount;
        _images = images;
        _views = new VkImageView[images.Length];
        _imagePresented = new bool[images.Length];
        _presentSemaphores = new VkSemaphore[images.Length];

        try
        {
            for (int i = 0; i < images.Length; i++)
            {
                _views[i] = CreateImageView(deviceApi, images[i], surfaceFormat.format);
                _presentSemaphores[i] = CreatePresentSemaphore(deviceApi);
            }
        }
        catch
        {
            // 创建中途失败时立刻回收本实例的半成品，避免调用方猜测部分状态。
            DestroyCurrentResources();
            throw;
        }
    }

    private void DestroyCurrentResources()
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        for (int i = 0; i < _views.Length; i++)
        {
            if (_views[i].IsNotNull) deviceApi.vkDestroyImageView(_views[i]);
        }

        for (int i = 0; i < _presentSemaphores.Length; i++)
        {
            if (_presentSemaphores[i].IsNotNull) deviceApi.vkDestroySemaphore(_presentSemaphores[i]);
        }

        if (_swapchain.IsNotNull) deviceApi.vkDestroySwapchainKHR(_swapchain);

        _swapchain = VkSwapchainKHR.Null;
        _images = Array.Empty<VkImage>();
        _views = Array.Empty<VkImageView>();
        _presentSemaphores = Array.Empty<VkSemaphore>();
        _imagePresented = Array.Empty<bool>();
        _imageCount = 0;
        Extent = default;
        Format = VkFormat.Undefined;
        FormatName = "n/a";
    }

    private void DestroyRetiredResources()
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        for (int r = 0; r < _retired.Count; r++)
        {
            RetiredSwapchain retired = _retired[r];

            for (int i = 0; i < retired.Views.Length; i++)
            {
                if (retired.Views[i].IsNotNull) deviceApi.vkDestroyImageView(retired.Views[i]);
            }

            for (int i = 0; i < retired.PresentSemaphores.Length; i++)
            {
                if (retired.PresentSemaphores[i].IsNotNull) deviceApi.vkDestroySemaphore(retired.PresentSemaphores[i]);
            }

            if (retired.Handle.IsNotNull) deviceApi.vkDestroySwapchainKHR(retired.Handle);
        }
    }

    /// <summary>
    ///     <para>在命令缓冲中把已获取的 Swapchain 图像从呈现布局转换到颜色附着布局，供渲染器绘制。</para>
    ///     <para>Records a transition of the acquired swapchain image from its present layout into the color-attachment layout for the renderer.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>正在录制的命令缓冲。</para>
    ///     <para>The command buffer being recorded.</para>
    /// </param>
    /// <param name="imageIndex">
    ///     <para>本次获取到的 Swapchain 图像索引。</para>
    ///     <para>The swapchain image index acquired for this frame.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         图像首次被呈现前布局视为 <c>UNDEFINED</c>，之后固定为 <c>PRESENT_SRC_KHR</c>；
    ///         因此渲染器的 Swapchain RenderPass 必须使用 <c>initialLayout = finalLayout = COLOR_ATTACHMENT_OPTIMAL</c>，
    ///         首尾布局转换由引擎负责。
    ///     </para>
    ///     <para>
    ///         An image's layout is <c>UNDEFINED</c> until it has been presented once and <c>PRESENT_SRC_KHR</c> afterwards,
    ///         so a renderer's swapchain render pass must use <c>initialLayout = finalLayout = COLOR_ATTACHMENT_OPTIMAL</c>;
    ///         the engine owns both boundary transitions.
    ///     </para>
    /// </remarks>
    internal void RecordAcquireTransition(VkCommandBuffer cmd, uint imageIndex)
    {
        VkImageLayout oldLayout = _imagePresented[imageIndex]
            ? VkImageLayout.PresentSrcKHR
            : VkImageLayout.Undefined;

        VkImageMemoryBarrier barrier = new()
        {
            srcAccessMask = VkAccessFlags.None,
            dstAccessMask = VkAccessFlags.ColorAttachmentWrite,
            oldLayout = oldLayout,
            newLayout = VkImageLayout.ColorAttachmentOptimal,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image = _images[imageIndex],
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlags.Color,
                baseMipLevel = 0,
                levelCount = 1,
                baseArrayLayer = 0,
                layerCount = 1,
            },
        };

        _context.DeviceApi.vkCmdPipelineBarrier(
            cmd,
            VkPipelineStageFlags.ColorAttachmentOutput,
            VkPipelineStageFlags.ColorAttachmentOutput,
            VkDependencyFlags.None,
            Span<VkMemoryBarrier>.Empty,
            Span<VkBufferMemoryBarrier>.Empty,
            new Span<VkImageMemoryBarrier>(&barrier, 1));
    }

    /// <summary>
    ///     <para>在命令缓冲中把绘制完成的 Swapchain 图像转换到呈现布局。</para>
    ///     <para>Records a transition of the drawn swapchain image into the present layout.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>正在录制的命令缓冲。</para>
    ///     <para>The command buffer being recorded.</para>
    /// </param>
    /// <param name="imageIndex">
    ///     <para>本帧绘制的 Swapchain 图像索引。</para>
    ///     <para>The swapchain image index drawn this frame.</para>
    /// </param>
    internal void RecordPresentTransition(VkCommandBuffer cmd, uint imageIndex)
    {
        VkImageMemoryBarrier barrier = new()
        {
            srcAccessMask = VkAccessFlags.ColorAttachmentWrite,
            dstAccessMask = VkAccessFlags.None,
            oldLayout = VkImageLayout.ColorAttachmentOptimal,
            newLayout = VkImageLayout.PresentSrcKHR,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image = _images[imageIndex],
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlags.Color,
                baseMipLevel = 0,
                levelCount = 1,
                baseArrayLayer = 0,
                layerCount = 1,
            },
        };

        _context.DeviceApi.vkCmdPipelineBarrier(
            cmd,
            VkPipelineStageFlags.ColorAttachmentOutput,
            VkPipelineStageFlags.BottomOfPipe,
            VkDependencyFlags.None,
            Span<VkMemoryBarrier>.Empty,
            Span<VkBufferMemoryBarrier>.Empty,
            new Span<VkImageMemoryBarrier>(&barrier, 1));
    }

    /// <summary>
    ///     <para>在 <c>vkQueuePresentKHR</c> 成功后把该图像标记为已呈现，使下一次获取以 <c>PRESENT_SRC_KHR</c> 作为源布局。</para>
    ///     <para>Marks the image as presented after a successful <c>vkQueuePresentKHR</c> so its next acquisition uses <c>PRESENT_SRC_KHR</c> as the source layout.</para>
    /// </summary>
    /// <param name="imageIndex">
    ///     <para>本次呈现的 Swapchain 图像索引。</para>
    ///     <para>The swapchain image index that was presented.</para>
    /// </param>
    internal void MarkImagePresented(uint imageIndex) => _imagePresented[imageIndex] = true;

    private static VkImageView CreateImageView(VkDeviceApi deviceApi, VkImage image, VkFormat format)
    {
        VkImageSubresourceRange range = new()
        {
            aspectMask = VkImageAspectFlags.Color,
            baseMipLevel = 0,
            levelCount = 1,
            baseArrayLayer = 0,
            layerCount = 1,
        };

        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            components = default,
            subresourceRange = range,
        };

        VkImageView view = VkImageView.Null;
        VulkanApi.CheckResult(deviceApi.vkCreateImageView(in createInfo, out view), "创建 Swapchain 图像视图失败。");
        return view;
    }

    private static VkSemaphore CreatePresentSemaphore(VkDeviceApi deviceApi)
    {
        VkSemaphoreCreateInfo createInfo = new();
        VkSemaphore semaphore = VkSemaphore.Null;
        VulkanApi.CheckResult(deviceApi.vkCreateSemaphore(in createInfo, out semaphore), "创建呈现 Semaphore 失败。");
        return semaphore;
    }

    private static VkSurfaceFormatKHR SelectSurfaceFormat(
        VkInstanceApi api, VkPhysicalDevice physicalDevice, VkSurfaceKHR surface)
    {
        uint formatCount = 0;
        VkResult result;
        do
        {
            result = api.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out formatCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "查询表面格式失败。");
        if (formatCount == 0) throw new NotSupportedException("呈现表面未提供任何可用格式。");

        VkSurfaceFormatKHR[] formats = new VkSurfaceFormatKHR[formatCount];
        do
        {
            result = api.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "查询表面格式失败。");

        // 最终 Pass 在着色器内固定做 sRGB OETF 编码，因此只接受 UNORM 格式与 SRGB_NONLINEAR 色彩空间的组合：
        // *_SRGB 格式会再解码一次，非 sRGB 色彩空间则按错误的传递函数上屏，两者都会导致偏色。
        for (int i = 0; i < formats.Length; i++)
        {
            if (IsPreferredFormat(formats[i], VkFormat.B8G8R8A8Unorm)) return formats[i];
        }

        for (int i = 0; i < formats.Length; i++)
        {
            if (IsPreferredFormat(formats[i], VkFormat.R8G8B8A8Unorm)) return formats[i];
        }

        // 只有单个 UNDEFINED 条目时，规范允许实现接受任意格式，此时使用首选项。
        if (formats.Length == 1 && formats[0].format == VkFormat.Undefined)
        {
            return new VkSurfaceFormatKHR { format = VkFormat.B8G8R8A8Unorm, colorSpace = VkColorSpaceKHR.SrgbNonLinear };
        }

        throw new NotSupportedException(
            "呈现表面未提供 8-bit UNORM 与 SRGB_NONLINEAR 的 Swapchain 格式组合，无法保证 sRGB 编码正确上屏；" +
            $"表面提供的组合：{DescribeSurfaceFormats(formats)}。");
    }

    private static bool IsPreferredFormat(VkSurfaceFormatKHR candidate, VkFormat format) =>
        candidate.format == format && candidate.colorSpace == VkColorSpaceKHR.SrgbNonLinear;

    // 仅在失败的诊断路径调用，允许分配；逐项拼接以保持与渲染路径一致的显式循环风格。
    private static string DescribeSurfaceFormats(VkSurfaceFormatKHR[] formats)
    {
        StringBuilder builder = new();
        for (int i = 0; i < formats.Length; i++)
        {
            if (i > 0) builder.Append(", ");
            builder.Append(formats[i].format).Append(" / ").Append(formats[i].colorSpace);
        }

        return builder.ToString();
    }

    private static VkPresentModeKHR SelectPresentMode(
        VkInstanceApi api, VkPhysicalDevice physicalDevice, VkSurfaceKHR surface)
    {
        uint modeCount = 0;
        VkResult result;
        do
        {
            result = api.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out modeCount);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "查询表面呈现模式失败。");
        if (modeCount == 0) throw new NotSupportedException("呈现表面未提供任何呈现模式。");

        VkPresentModeKHR[] modes = new VkPresentModeKHR[modeCount];
        do
        {
            result = api.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, modes);
        } while (result == VkResult.Incomplete);

        VulkanApi.CheckResult(result, "查询表面呈现模式失败。");

        // FIFO 是规范保证存在的模式，仍显式校验以便在不合规实现上给出明确诊断。
        for (int i = 0; i < modes.Length; i++)
        {
            if (modes[i] == VkPresentModeKHR.Fifo) return VkPresentModeKHR.Fifo;
        }

        throw new NotSupportedException("呈现表面未提供 VK_PRESENT_MODE_FIFO_KHR。");
    }

    private static VkExtent2D SelectExtent(VkSurfaceCapabilitiesKHR capabilities, uint requestedWidth, uint requestedHeight)
    {
        if (capabilities.currentExtent.width != UndefinedExtent &&
            capabilities.currentExtent.height != UndefinedExtent)
        {
            return capabilities.currentExtent;
        }

        return new VkExtent2D
        {
            width = uint.Clamp(requestedWidth, capabilities.minImageExtent.width, capabilities.maxImageExtent.width),
            height = uint.Clamp(requestedHeight, capabilities.minImageExtent.height, capabilities.maxImageExtent.height),
        };
    }

    private static uint SelectImageCount(VkSurfaceCapabilitiesKHR capabilities)
    {
        uint desired = Math.Max(capabilities.minImageCount, 2);
        if (capabilities.maxImageCount > 0) desired = Math.Min(desired, capabilities.maxImageCount);
        return desired;
    }

    private static VkSurfaceTransformFlagsKHR SelectPreTransform(VkSurfaceCapabilitiesKHR capabilities)
    {
        if ((capabilities.supportedTransforms & VkSurfaceTransformFlagsKHR.Identity) != 0)
        {
            return VkSurfaceTransformFlagsKHR.Identity;
        }

        return capabilities.currentTransform;
    }

    private static VkCompositeAlphaFlagsKHR SelectCompositeAlpha(VkSurfaceCapabilitiesKHR capabilities)
    {
        if ((capabilities.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) != 0)
        {
            return VkCompositeAlphaFlagsKHR.Opaque;
        }

        VkCompositeAlphaFlagsKHR supported = capabilities.supportedCompositeAlpha;
        for (uint bit = 1; bit <= (uint)VkCompositeAlphaFlagsKHR.Inherit; bit <<= 1)
        {
            VkCompositeAlphaFlagsKHR candidate = (VkCompositeAlphaFlagsKHR)bit;
            if ((supported & candidate) != 0) return candidate;
        }

        return VkCompositeAlphaFlagsKHR.Opaque;
    }

    private readonly record struct RetiredSwapchain(
        VkSwapchainKHR Handle, VkImageView[] Views, VkSemaphore[] PresentSemaphores);
}
