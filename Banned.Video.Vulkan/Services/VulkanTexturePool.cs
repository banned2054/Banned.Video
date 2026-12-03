using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>按尺寸与帧槽复用三个 Pass 的 <c>RGBA16F</c> 中间渲染目标，并为每个目标维护图像视图、采样器与描述符集。</para>
///     <para>Reuses the three-pass <c>RGBA16F</c> intermediate render targets by size and frame slot, maintaining an image view, sampler and descriptor set for each target.</para>
/// </summary>
/// <remarks>
///     <para>
///         共 <see cref="PassCount" /> × <see cref="FrameSlotCount" /> 张图像，每个帧槽独享写入目标，避免帧间写后写竞争。
///         尺寸变化时销毁全部旧图像再重建；调用方必须保证设备已空闲。每个目标的当前图像布局由本类型跟踪，
///         渲染方据此省略多余屏障。本类型不参与每帧命令录制，热路径只读取已缓存的句柄。
///     </para>
///     <para>
///         There are <see cref="PassCount" /> × <see cref="FrameSlotCount" /> images, and each frame slot owns its write
///         targets so frames never write the same image concurrently. A size change destroys every image before
///         recreating them; the caller must ensure the device is idle. This type tracks each target's current image
///         layout so the renderer can skip redundant barriers. It takes no part in per-frame command recording, and the
///         hot path only reads cached handles.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanTexturePool : IDisposable
{
    /// <summary>
    ///     <para>中间渲染目标的 Pass 数量。</para>
    ///     <para>The number of intermediate render-target passes.</para>
    /// </summary>
    internal const int PassCount = 3;

    /// <summary>
    ///     <para>帧槽数量，与帧同步层保持一致。</para>
    ///     <para>The number of frame slots, matching the frame synchronization layer.</para>
    /// </summary>
    internal const int FrameSlotCount = 2;

    private const int TextureCount = PassCount * FrameSlotCount;
    private const VkFormat IntermediateFormat = VkFormat.R16G16B16A16Sfloat;

    private readonly VulkanContext _context;
    private readonly VkDescriptorSetLayout _descriptorSetLayout;
    private readonly uint _textureBinding;
    private readonly VkImage[] _images = new VkImage[TextureCount];
    private readonly VkDeviceMemory[] _memories = new VkDeviceMemory[TextureCount];
    private readonly VkImageView[] _views = new VkImageView[TextureCount];
    private readonly VkSampler[] _samplers = new VkSampler[TextureCount];
    private readonly VkDescriptorSet[] _descriptorSets = new VkDescriptorSet[TextureCount];
    private readonly VkImageLayout[] _layouts = new VkImageLayout[TextureCount];

    private VkDescriptorPool _descriptorPool = VkDescriptorPool.Null;
    private uint _width;
    private uint _height;
    private bool _disposed;

    /// <summary>
    ///     <para>绑定上下文、描述符集布局与采样纹理的绑定槽位，并准备空的图像池。</para>
    ///     <para>Binds the context, the descriptor set layout and the sampled-texture binding, and prepares an empty image pool.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="descriptorSetLayout">
    ///     <para>与所有中间 Pass 管线兼容的描述符集布局。</para>
    ///     <para>The descriptor set layout compatible with every intermediate-pass pipeline.</para>
    /// </param>
    /// <param name="textureBinding">
    ///     <para>片元着色器采样器所在的 <c>binding</c> 槽位。</para>
    ///     <para>The <c>binding</c> slot of the fragment-shader sampler.</para>
    /// </param>
    internal VulkanTexturePool(VulkanContext context, VkDescriptorSetLayout descriptorSetLayout, uint textureBinding)
    {
        _context = context;
        _descriptorSetLayout = descriptorSetLayout;
        _textureBinding = textureBinding;
    }

    /// <summary>
    ///     <para>确保三个 Pass × 两个帧槽的中间纹理按指定像素尺寸存在，尺寸变化时重建全部图像。</para>
    ///     <para>Ensures the three-pass × two-frame-slot intermediate textures exist at the specified pixel size, recreating every image when the size changes.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>目标像素宽度，必须大于 0。</para>
    ///     <para>The target pixel width; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>目标像素高度，必须大于 0。</para>
    ///     <para>The target pixel height; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高为 0。</para>
    ///     <para>The width or height is zero.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>物理设备不支持所需的 <c>RGBA16F</c> 图像用法或尺寸。</para>
    ///     <para>The physical device does not support the required <c>RGBA16F</c> image usage or size.</para>
    /// </exception>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不等待队列，也不插入同步。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method neither waits on queues nor inserts synchronization.</para>
    /// </remarks>
    internal void EnsureSize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width == 0) throw new ArgumentOutOfRangeException(nameof(width), "中间纹理宽度必须为正。");
        if (height == 0) throw new ArgumentOutOfRangeException(nameof(height), "中间纹理高度必须为正。");

        if (width == _width && height == _height && _images[0].IsNotNull) return;

        Release();

        ValidateFormat(width, height);

        try
        {
            CreateResources(width, height);
        }
        catch
        {
            // 部分创建失败时立即回收到干净状态，调用方无需判断已完成到第几张。
            Release();
            throw;
        }

        _width = width;
        _height = height;
    }

    /// <summary>
    ///     <para>获取指定 Pass 与帧槽的中间图像。</para>
    ///     <para>Gets the intermediate image of the specified pass and frame slot.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>Pass 索引，取值 0 到 <see cref="PassCount" /> - 1。</para>
    ///     <para>The pass index, from 0 to <see cref="PassCount" /> - 1.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 到 <see cref="FrameSlotCount" /> - 1。</para>
    ///     <para>The frame slot index, from 0 to <see cref="FrameSlotCount" /> - 1.</para>
    /// </param>
    /// <returns>
    ///     <para>该目标的图像句柄。</para>
    ///     <para>The image handle of that target.</para>
    /// </returns>
    internal VkImage GetImage(int pass, int slot) => _images[Index(pass, slot)];

    /// <summary>
    ///     <para>获取指定 Pass 与帧槽的中间图像视图。</para>
    ///     <para>Gets the intermediate image view of the specified pass and frame slot.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>Pass 索引，取值 0 到 <see cref="PassCount" /> - 1。</para>
    ///     <para>The pass index, from 0 to <see cref="PassCount" /> - 1.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 到 <see cref="FrameSlotCount" /> - 1。</para>
    ///     <para>The frame slot index, from 0 to <see cref="FrameSlotCount" /> - 1.</para>
    /// </param>
    /// <returns>
    ///     <para>该目标的图像视图句柄。</para>
    ///     <para>The image view handle of that target.</para>
    /// </returns>
    internal VkImageView GetView(int pass, int slot) => _views[Index(pass, slot)];

    /// <summary>
    ///     <para>获取指定 Pass 与帧槽的采样描述符集，其图像布局固定为 <c>SHADER_READ_ONLY_OPTIMAL</c>。</para>
    ///     <para>Gets the sampled descriptor set of the specified pass and frame slot, whose image layout is <c>SHADER_READ_ONLY_OPTIMAL</c>.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>Pass 索引，取值 0 到 <see cref="PassCount" /> - 1。</para>
    ///     <para>The pass index, from 0 to <see cref="PassCount" /> - 1.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 到 <see cref="FrameSlotCount" /> - 1。</para>
    ///     <para>The frame slot index, from 0 to <see cref="FrameSlotCount" /> - 1.</para>
    /// </param>
    /// <returns>
    ///     <para>该目标的描述符集句柄。</para>
    ///     <para>The descriptor set handle of that target.</para>
    /// </returns>
    internal VkDescriptorSet GetDescriptor(int pass, int slot) => _descriptorSets[Index(pass, slot)];

    /// <summary>
    ///     <para>获取指定目标的当前图像布局，供渲染方判断是否需要布局转换屏障。</para>
    ///     <para>Gets the current image layout of the specified target so the renderer can decide whether a transition barrier is needed.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>Pass 索引，取值 0 到 <see cref="PassCount" /> - 1。</para>
    ///     <para>The pass index, from 0 to <see cref="PassCount" /> - 1.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 到 <see cref="FrameSlotCount" /> - 1。</para>
    ///     <para>The frame slot index, from 0 to <see cref="FrameSlotCount" /> - 1.</para>
    /// </param>
    /// <returns>
    ///     <para>该目标的当前布局；从未使用过时为 <c>UNDEFINED</c>。</para>
    ///     <para>The current layout of that target, or <c>UNDEFINED</c> when it has never been used.</para>
    /// </returns>
    internal VkImageLayout GetLayout(int pass, int slot) => _layouts[Index(pass, slot)];

    /// <summary>
    ///     <para>记录指定目标的新图像布局；必须与命令缓冲中实际插入的屏障一致。</para>
    ///     <para>Records the new image layout of the specified target; it must match the barrier actually recorded in the command buffer.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>Pass 索引，取值 0 到 <see cref="PassCount" /> - 1。</para>
    ///     <para>The pass index, from 0 to <see cref="PassCount" /> - 1.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 到 <see cref="FrameSlotCount" /> - 1。</para>
    ///     <para>The frame slot index, from 0 to <see cref="FrameSlotCount" /> - 1.</para>
    /// </param>
    /// <param name="layout">
    ///     <para>屏障执行后的图像布局。</para>
    ///     <para>The image layout after the barrier executes.</para>
    /// </param>
    internal void SetLayout(int pass, int slot, VkImageLayout layout) => _layouts[Index(pass, slot)] = layout;

    /// <summary>
    ///     <para>销毁全部中间图像、视图、采样器、描述符集与描述符池，并把布局跟踪重置为 <c>UNDEFINED</c>。</para>
    ///     <para>Destroys every intermediate image, view, sampler, descriptor set and the descriptor pool, and resets layout tracking to <c>UNDEFINED</c>.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；重复调用是幂等的。</para>
    ///     <para>The caller must ensure the GPU is idle first; repeated calls are idempotent.</para>
    /// </remarks>
    internal void Release()
    {
        if (!_context.HasDevice)
        {
            ResetState();
            return;
        }

        VkDeviceApi deviceApi = _context.DeviceApi;

        if (_descriptorPool.IsNotNull)
        {
            deviceApi.vkDestroyDescriptorPool(_descriptorPool);
            _descriptorPool = VkDescriptorPool.Null;
        }

        // 共享分配的内存只释放一次；当前每张图独占分配，扫描仍保留以覆盖未来合并分配的情况。
        for (int i = 0; i < TextureCount; i++)
        {
            if (_memories[i].IsNull) continue;

            for (int j = 0; j < i; j++)
            {
                if (_memories[j] != _memories[i]) continue;
                _memories[i] = VkDeviceMemory.Null;
                break;
            }
        }

        for (int i = 0; i < TextureCount; i++)
        {
            if (_views[i].IsNotNull) deviceApi.vkDestroyImageView(_views[i]);
            if (_samplers[i].IsNotNull) deviceApi.vkDestroySampler(_samplers[i]);
            if (_images[i].IsNotNull) deviceApi.vkDestroyImage(_images[i]);
            if (_memories[i].IsNotNull) deviceApi.vkFreeMemory(_memories[i]);
        }

        ResetState();
    }

    /// <summary>
    ///     <para>销毁纹理池；逻辑设备已释放时只清理托管状态。</para>
    ///     <para>Destroys the texture pool; when the logical device is already gone, only managed state is cleared.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
    }

    private void ResetState()
    {
        Array.Clear(_images);
        Array.Clear(_memories);
        Array.Clear(_views);
        Array.Clear(_samplers);
        Array.Clear(_descriptorSets);

        for (int i = 0; i < _layouts.Length; i++) _layouts[i] = VkImageLayout.Undefined;

        _width = 0;
        _height = 0;
    }

    private static int Index(int pass, int slot)
    {
        if ((uint)pass >= PassCount) throw new ArgumentOutOfRangeException(nameof(pass), pass, "Pass 索引超出中间目标范围。");
        if ((uint)slot >= FrameSlotCount) throw new ArgumentOutOfRangeException(nameof(slot), slot, "帧槽索引超出范围。");

        return pass * FrameSlotCount + slot;
    }

    private void ValidateFormat(uint width, uint height)
    {
        VkResult result = _context.InstanceApi.vkGetPhysicalDeviceImageFormatProperties(
            _context.PhysicalDevice, IntermediateFormat, VkImageType.Image2D, VkImageTiling.Optimal,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled, VkImageCreateFlags.None,
            out VkImageFormatProperties properties);

        if (result != VkResult.Success)
        {
            throw new NotSupportedException(
                $"物理设备不支持 RGBA16F 作为 ColorAttachment|Sampled 的 optimal tiling 图像：{result}。");
        }

        if (width > properties.maxExtent.width || height > properties.maxExtent.height)
        {
            throw new NotSupportedException(
                $"中间纹理尺寸 {width}x{height} 超过设备上限 {properties.maxExtent.width}x{properties.maxExtent.height}。");
        }
    }

    private void CreateResources(uint width, uint height)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        CreateDescriptorPool(deviceApi);

        for (int i = 0; i < TextureCount; i++)
        {
            _images[i] = CreateImage(deviceApi, width, height);
            _memories[i] = AllocateAndBindMemory(deviceApi, _images[i], memoryProperties);
            _samplers[i] = CreateSampler(deviceApi);
            _views[i] = CreateImageView(deviceApi, _images[i]);
            _descriptorSets[i] = AllocateDescriptorSet(deviceApi);
            WriteDescriptor(deviceApi, i);
        }
    }

    private void CreateDescriptorPool(VkDeviceApi deviceApi)
    {
        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, TextureCount);

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets = TextureCount,
            poolSizeCount = 1,
            pPoolSizes = poolSizes,
        };

        VkResult result = deviceApi.vkCreateDescriptorPool(in createInfo, out _descriptorPool);
        VulkanApi.CheckResult(result, "创建中间纹理描述符池失败。");
    }

    private static VkImage CreateImage(VkDeviceApi deviceApi, uint width, uint height)
    {
        VkImageCreateInfo createInfo = new()
        {
            imageType = VkImageType.Image2D,
            format = IntermediateFormat,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VkResult result = deviceApi.vkCreateImage(in createInfo, out VkImage image);
        VulkanApi.CheckResult(result, "创建中间纹理图像失败。");
        return image;
    }

    private static VkDeviceMemory AllocateAndBindMemory(
        VkDeviceApi deviceApi, VkImage image, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
        uint memoryTypeIndex = FindMemoryType(requirements.memoryTypeBits, memoryProperties);

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize = requirements.size,
            memoryTypeIndex = memoryTypeIndex,
        };

        // 该重载只有指针入参形式，本地结构体在栈上固定，无需 fixed 块。
        VkResult result = deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory);
        VulkanApi.CheckResult(result, "为中间纹理分配设备内存失败。");

        VulkanApi.CheckResult(deviceApi.vkBindImageMemory(image, memory, 0), "绑定中间纹理内存失败。");
        return memory;
    }

    private static uint FindMemoryType(uint memoryTypeBits, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0) return (uint)i;
        }

        throw new NotSupportedException("未找到满足 RGBA16F 中间纹理要求的 DeviceLocal 内存类型。");
    }

    private static VkSampler CreateSampler(VkDeviceApi deviceApi)
    {
        VkSamplerCreateInfo createInfo = new()
        {
            magFilter = VkFilter.Linear,
            minFilter = VkFilter.Linear,
            mipmapMode = VkSamplerMipmapMode.Linear,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipLodBias = 0f,
            anisotropyEnable = false,
            maxAnisotropy = 1f,
            compareEnable = false,
            compareOp = VkCompareOp.Always,
            minLod = 0f,
            maxLod = 0f,
            borderColor = VkBorderColor.FloatOpaqueBlack,
            unnormalizedCoordinates = false,
        };

        VkResult result = deviceApi.vkCreateSampler(in createInfo, out VkSampler sampler);
        VulkanApi.CheckResult(result, "创建中间纹理采样器失败。");
        return sampler;
    }

    private static VkImageView CreateImageView(VkDeviceApi deviceApi, VkImage image)
    {
        VkImageSubresourceRange range = new(VkImageAspectFlags.Color, 0, 1, 0, 1);

        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = IntermediateFormat,
            components = VkComponentMapping.Identity,
            subresourceRange = range,
        };

        VkResult result = deviceApi.vkCreateImageView(in createInfo, out VkImageView view);
        VulkanApi.CheckResult(result, "创建中间纹理图像视图失败。");
        return view;
    }

    private VkDescriptorSet AllocateDescriptorSet(VkDeviceApi deviceApi)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = _descriptorSetLayout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = _descriptorPool,
            descriptorSetCount = 1,
            pSetLayouts = setLayouts,
        };

        VkResult result = deviceApi.vkAllocateDescriptorSets(in allocateInfo, out VkDescriptorSet descriptorSet);
        VulkanApi.CheckResult(result, "分配中间纹理描述符集失败。");
        return descriptorSet;
    }

    private void WriteDescriptor(VkDeviceApi deviceApi, int index)
    {
        VkDescriptorImageInfo* imageInfo = stackalloc VkDescriptorImageInfo[1];
        imageInfo[0] = new VkDescriptorImageInfo
        {
            sampler = _samplers[index],
            imageView = _views[index],
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        VkWriteDescriptorSet write = new()
        {
            dstSet = _descriptorSets[index],
            dstBinding = _textureBinding,
            dstArrayElement = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = imageInfo,
        };

        deviceApi.vkUpdateDescriptorSets(write);
    }
}
