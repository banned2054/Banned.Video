using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>持有最终量化颜色附件及其持久映射的回读缓冲。引擎确认提交终结后才能复制或释放。</para>
///     <para>Owns the final quantized attachment and its persistently mapped readback buffer. The engine confirms completion before copying or disposal.</para>
/// </summary>
internal sealed unsafe class VulkanReadbackTarget : IDisposable
{
    private const VkImageUsageFlags ImageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc;
    private readonly VkDeviceApi _api;
    private readonly VkImage _image;
    private readonly VkDeviceMemory _imageMemory;
    private readonly VkBuffer _buffer;
    private readonly VkDeviceMemory _bufferMemory;
    private readonly bool _hostCoherent;
    private readonly nint _mapped;
    private bool _disposed;

    /// <summary>
    ///     <para>获取离屏附件的物理尺寸。</para>
    ///     <para>Gets the physical extent of the offscreen attachment.</para>
    /// </summary>
    internal VkExtent2D Extent { get; }

    /// <summary>
    ///     <para>获取设备支持的八位颜色附件格式。</para>
    ///     <para>Gets the supported eight-bit color attachment format.</para>
    /// </summary>
    internal VkFormat Format { get; }

    /// <summary>
    ///     <para>获取呈现帧缓冲借用的图像视图。</para>
    ///     <para>Gets the image view borrowed by the presentation framebuffer.</para>
    /// </summary>
    internal VkImageView View { get; }

    /// <summary>
    ///     <para>获取紧密排列的回读缓冲字节数。</para>
    ///     <para>Gets the byte count of the tightly packed readback buffer.</para>
    /// </summary>
    internal int ByteCount { get; }

    /// <summary>
    ///     <para>分配一个受提交 Fence 保护的槽位。优先使用 BGRA，必要时在复制时交换红蓝通道。</para>
    ///     <para>Allocates one submission-fence-protected slot, preferring BGRA and swapping red and blue on copy when needed.</para>
    /// </summary>
    internal VulkanReadbackTarget(VulkanContext context, int width, int height)
    {
        _api = context.DeviceApi;
        Extent = new VkExtent2D((uint)width, (uint)height);
        ByteCount = checked(width * height * 4);
        context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memory);
        VkPhysicalDeviceProperties device = context.InstanceApi.vkGetPhysicalDeviceProperties(context.PhysicalDevice);
        Format = SelectFormat(Extent, device.limits, format => QueryFormat(context, format));

        try
        {
            (_image, _imageMemory, View) =
                VulkanImageOperations.CreateColorImage(_api, memory, Extent, Format, ImageUsage,
                                                       "创建离屏图像失败。", "分配离屏图像内存失败。", "绑定离屏图像失败。", "创建离屏视图失败。");

            VkBufferCreateInfo info = new()
            {
                size = (ulong)ByteCount,
                usage = VkBufferUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive,
            };
            VulkanApi.CheckResult(_api.vkCreateBuffer(in info, out VkBuffer buffer), "创建回读缓冲失败。");
            _buffer = buffer;
            _api.vkGetBufferMemoryRequirements(_buffer, out VkMemoryRequirements requirements);
            uint memoryType = SelectMemoryType(requirements.memoryTypeBits, memory, out uint? coherentFallback);
            VkMemoryAllocateInfo allocation = new()
            {
                allocationSize = requirements.size,
                memoryTypeIndex = memoryType,
            };
            VkResult allocationResult = _api.vkAllocateMemory(&allocation, out VkDeviceMemory allocated);
            if (allocationResult == VkResult.ErrorOutOfDeviceMemory && coherentFallback is uint fallback)
            {
                allocation.memoryTypeIndex = fallback;
                allocationResult = _api.vkAllocateMemory(&allocation, out allocated);
            }

            VulkanApi.CheckResult(allocationResult, "分配回读内存失败。");
            _hostCoherent = (memory.memoryTypes[(int)allocation.memoryTypeIndex].propertyFlags & VkMemoryPropertyFlags.HostCoherent) != 0;
            _bufferMemory = allocated;
            VulkanApi.CheckResult(_api.vkBindBufferMemory(buffer, allocated, 0), "绑定回读内存失败。");

            void* mapped = null;
            VulkanApi.CheckResult(_api.vkMapMemory(allocated, 0, VulkanApi.VK_WHOLE_SIZE, VkMemoryMapFlags.None, &mapped),
                                  "映射回读内存失败。");
            _mapped = (nint)mapped;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>按设备、帧缓冲及各格式的尺寸限制选择可回读的颜色附件。</para>
    ///     <para>Selects a readable color attachment within the device, framebuffer and per-format limits.</para>
    /// </summary>
    internal static VkFormat SelectFormat(
        VkExtent2D extent, in VkPhysicalDeviceLimits limits,
        Func<VkFormat, (VkFormatFeatureFlags Features, VkExtent3D MaxExtent)> query)
    {
        uint maxWidth = Math.Min(limits.maxImageDimension2D, limits.maxFramebufferWidth);
        uint maxHeight = Math.Min(limits.maxImageDimension2D, limits.maxFramebufferHeight);
        if (extent.width > maxWidth || extent.height > maxHeight)
            throw new NotSupportedException($"回读目标 {extent.width}x{extent.height} 超过设备或帧缓冲上限 {maxWidth}x{maxHeight}。");

        const VkFormatFeatureFlags required = VkFormatFeatureFlags.ColorAttachment | VkFormatFeatureFlags.TransferSrc;
        ReadOnlySpan<VkFormat> formats = [VkFormat.B8G8R8A8Unorm, VkFormat.R8G8B8A8Unorm];
        foreach (VkFormat format in formats)
        {
            var (features, maxExtent) = query(format);
            if ((features & required) == required &&
                extent.width <= maxExtent.width &&
                extent.height <= maxExtent.height) return format;
        }

        throw new NotSupportedException($"设备没有可供 {extent.width}x{extent.height} 回读的 BGRA8 或 RGBA8 颜色附件。");
    }

    /// <summary>
    ///     <para>按创建图像时的类型、平铺和组合用途查询能力，保留驱动错误。</para>
    ///     <para>Queries the exact image type, tiling and combined usage while preserving driver errors.</para>
    /// </summary>
    private static (VkFormatFeatureFlags, VkExtent3D) QueryFormat(VulkanContext context, VkFormat format)
    {
        VkInstanceApi api = context.InstanceApi;
        VkResult result = api.vkGetPhysicalDeviceImageFormatProperties(context.PhysicalDevice, format, VkImageType.Image2D,
                                                                      VkImageTiling.Optimal, ImageUsage, VkImageCreateFlags.None,
                                                                      out VkImageFormatProperties properties);
        if (result == VkResult.ErrorFormatNotSupported) return default;
        VulkanApi.CheckResult(result, "查询回读图像格式能力失败。");
        api.vkGetPhysicalDeviceFormatProperties(context.PhysicalDevice, format, out VkFormatProperties features);
        return (features.optimalTilingFeatures, properties.maxExtent);
    }

    /// <summary>
    ///     <para>在允许的主机可见类型中，依次优先选择缓存一致、缓存非一致和非缓存一致内存。</para>
    ///     <para>Prefers cached coherent, cached non-coherent, then uncached coherent memory among allowed host-visible types.</para>
    /// </summary>
    /// <param name="allowed"><para>缓冲允许的内存类型掩码。</para><para>Memory type mask allowed by the buffer.</para></param>
    /// <param name="memory"><para>设备内存属性。</para><para>Device memory properties.</para></param>
    /// <param name="coherentFallback">
    ///     <para>仅首选非一致型时返回原选择规则下的首个可用一致型。</para>
    ///     <para>Returns the first eligible coherent type under the original selection rule only when the preferred type is non-coherent.</para>
    /// </param>
    internal static uint SelectMemoryType(uint allowed, in VkPhysicalDeviceMemoryProperties memory, out uint? coherentFallback)
    {
        const VkMemoryPropertyFlags coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        const VkMemoryPropertyFlags cached = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCached;
        uint? cachedNonCoherent = null;
        uint? firstCoherent = null;
        coherentFallback = null;
        for (int i = 0; i < memory.memoryTypeCount; i++)
        {
            if ((allowed & (1u << i)) == 0) continue;
            VkMemoryPropertyFlags flags = memory.memoryTypes[i].propertyFlags;
            if ((flags & coherent) == coherent) firstCoherent ??= (uint)i;
            if ((flags & cached) != cached) continue;
            if ((flags & VkMemoryPropertyFlags.HostCoherent) != 0) return (uint)i;
            cachedNonCoherent ??= (uint)i;
        }

        if (cachedNonCoherent is uint preferred)
        {
            coherentFallback = firstCoherent;
            return preferred;
        }

        return firstCoherent ?? VulkanImageOperations.FindMemoryType(allowed, coherent, memory);
    }

    /// <summary>
    ///     <para>准备整帧覆写，前一帧的传输已由 Fence 确认完成。</para>
    ///     <para>Prepares a full overwrite after the previous transfer was confirmed complete by its fence.</para>
    /// </summary>
    internal void BeginRender(VkCommandBuffer cmd) =>
        VulkanImageOperations.TransitionToColorAttachment(_api, cmd, _image, VkImageLayout.Undefined);

    /// <summary>
    ///     <para>将最终附件复制到紧密排列的缓冲，并使传输写入对主机读取可见。</para>
    ///     <para>Copies the final attachment to the packed buffer and makes transfer writes visible to host reads.</para>
    /// </summary>
    internal void RecordReadback(VkCommandBuffer cmd, ref int imageCopies)
    {
        VulkanImageOperations.RecordImageBarrier(_api, cmd, _image,
                                                 VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                                                 VkPipelineStageFlags.Transfer, VkAccessFlags.TransferRead,
                                                 VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal);

        VkBufferImageCopy copy = new()
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(Extent.width, Extent.height, 1),
        };
        _api.vkCmdCopyImageToBuffer(cmd, _image, VkImageLayout.TransferSrcOptimal, _buffer, 1, &copy);
        imageCopies++;

        Span<VkMemoryBarrier> barriers = stackalloc VkMemoryBarrier[1];
        barriers[0] = new VkMemoryBarrier
        {
            srcAccessMask = VkAccessFlags.TransferWrite,
            dstAccessMask = VkAccessFlags.HostRead,
        };
        _api.vkCmdPipelineBarrier(cmd, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Host, VkDependencyFlags.None,
                                  barriers, Span<VkBufferMemoryBarrier>.Empty, Span<VkImageMemoryBarrier>.Empty);
    }

    /// <summary>
    ///     <para>在调用方确认 Fence 已信号后复制到锁定的位图，不持有外部地址。</para>
    ///     <para>Copies to the locked bitmap after the caller confirms the fence is signaled, without retaining its address.</para>
    /// </summary>
    internal void CopyTo(nint destination, int rowBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination == 0) throw new ArgumentNullException(nameof(destination));
        int stride = (int)Extent.width * 4;
        if (rowBytes < stride) throw new ArgumentOutOfRangeException(nameof(rowBytes));

        int length = checked(((int)Extent.height - 1) * rowBytes + stride);
        if (!_hostCoherent)
        {
            // 独立分配从零偏移映射到分配末尾，覆盖像素数据所占的全部非一致原子。
            VkMappedMemoryRange range = new()
            {
                sType = VkStructureType.MappedMemoryRange,
                memory = _bufferMemory,
                size = VulkanApi.VK_WHOLE_SIZE,
            };
            VulkanApi.CheckResult(_api.vkInvalidateMappedMemoryRanges(range), "使回读内存的主机缓存失效失败。");
        }

        CopyRows(new ReadOnlySpan<byte>((void*)_mapped, ByteCount), stride,
                 new Span<byte>((void*)destination, length), rowBytes, Format);
    }

    /// <summary>
    ///     <para>将紧密排列的 UNORM 行复制为 BGRA，保持目标行尾填充不变。</para>
    ///     <para>Copies packed UNORM rows as BGRA while preserving destination padding.</para>
    /// </summary>
    internal static void CopyRows(ReadOnlySpan<byte> pixels, int stride, Span<byte> destination, int rowBytes, VkFormat format)
    {
        if (stride <= 0 || (stride & 3) != 0 || pixels.Length % stride != 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (rowBytes < stride) throw new ArgumentOutOfRangeException(nameof(rowBytes));
        if (format is not (VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm)) throw new ArgumentOutOfRangeException(nameof(format));
        int height = pixels.Length / stride;
        if (height > 0 && (long)(height - 1) * rowBytes + stride > destination.Length)
            throw new ArgumentException("目标缓冲过小。", nameof(destination));

        if (format == VkFormat.B8G8R8A8Unorm && stride == rowBytes)
        {
            pixels.CopyTo(destination);
            return;
        }

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> source = pixels.Slice(y * stride, stride);
            Span<byte> target = destination.Slice(y * rowBytes, stride);
            if (format == VkFormat.B8G8R8A8Unorm)
            {
                source.CopyTo(target);
                continue;
            }

            for (int i = 0; i < stride; i += 4)
            {
                target[i] = source[i + 2];
                target[i + 1] = source[i + 1];
                target[i + 2] = source[i];
                target[i + 3] = source[i + 3];
            }
        }
    }

    /// <summary>
    ///     <para>释放映射、缓冲与图像及其内存，允许创建失败后的部分回滚。</para>
    ///     <para>Releases the mapping, buffer, image and memory, allowing partial rollback after creation failure.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_mapped != 0) _api.vkUnmapMemory(_bufferMemory);
        if (_buffer.IsNotNull) _api.vkDestroyBuffer(_buffer);
        if (_bufferMemory.IsNotNull) _api.vkFreeMemory(_bufferMemory);
        if (View.IsNotNull) _api.vkDestroyImageView(View);
        if (_image.IsNotNull) _api.vkDestroyImage(_image);
        if (_imageMemory.IsNotNull) _api.vkFreeMemory(_imageMemory);
    }
}
