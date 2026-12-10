using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>按源分辨率与目标分辨率两个独立尺寸域复用 <c>RGBA16F</c> 中间渲染目标，每域按帧槽维护图像、视图、采样器与描述符集；源域每槽另持一张 Ping-Pong 图像。</para>
///     <para>Reuses <c>RGBA16F</c> intermediate render targets across two independent size domains (source and target), maintaining images, views, samplers, and descriptor sets per frame slot; each source-domain slot additionally holds one Ping-Pong image.</para>
/// </summary>
/// <remarks>
///     <para>
///         源分辨率域（依次存放 YUV 转 RGB、去色带与 HDR 色调映射输出）与目标分辨率域（存放缩放输出）各自持有独立的描述符池与图像资源，
///         因此视频分辨率变化只重建源域，Swapchain 尺寸变化只重建目标域，互不影响。每个域按帧槽持有图像以避免帧间写后写竞争；
///         源域每槽持有 <see cref="SourceImagesPerSlot" /> 张图像并独立跟踪各自的布局，热路径只读取已缓存的句柄，零托管堆分配。
///     </para>
///     <para>
///         The source-resolution domain (holding the YUV-to-RGB, Deband, and HDR tone mapping outputs in sequence) and the target-resolution
///         domain (scaled output) each own an independent descriptor pool and image set, so video resolution changes rebuild only
///         the source domain while swapchain resizes rebuild only the target domain. Each domain holds images per frame slot to
///         avoid write-after-write hazards across frames in flight; every source-domain slot holds
///         <see cref="SourceImagesPerSlot" /> images with independently tracked layouts, and the hot path only reads cached
///         handles with zero managed heap allocations.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanTexturePool : IDisposable
{
    /// <summary>
    ///     <para>帧槽数量，与帧同步层保持一致。</para>
    ///     <para>The number of frame slots, matching the frame synchronization layer.</para>
    /// </summary>
    internal const int FrameSlotCount = 2;

    /// <summary>
    ///     <para>源分辨率域每个帧槽持有的图像数量（Ping-Pong 双缓冲：0 存放 YUV 转 RGB 输出，1 存放去色带或 HDR 色调映射输出；两者同时启用时色调映射回写索引 0）。</para>
    ///     <para>The number of images held per frame slot in the source-resolution domain (Ping-Pong double buffering: 0 holds the YUV-to-RGB output and 1 holds the Deband or HDR tone mapping output; with both enabled, tone mapping writes back to index 0).</para>
    /// </summary>
    internal const int SourceImagesPerSlot = 2;

    private const int TargetImagesPerSlot = 1;
    private const VkFormat IntermediateFormat = VkFormat.R16G16B16A16Sfloat;

    private readonly VulkanContext _context;
    private readonly VkDescriptorSetLayout _descriptorSetLayout;
    private readonly uint _textureBinding;
    private readonly TextureDomain _source = new(SourceImagesPerSlot);
    private TextureDomain _target = new(TargetImagesPerSlot);
    private bool _disposed;

    /// <summary>
    ///     <para>绑定上下文、单纹理描述符集布局与绑定槽位，并准备空的双域纹理池。</para>
    ///     <para>Binds the context, single-texture descriptor set layout, and binding slot, and prepares an empty two-domain texture pool.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="descriptorSetLayout">
    ///     <para>与采样中间纹理的管线兼容的单纹理描述符集布局。</para>
    ///     <para>The single-texture descriptor set layout compatible with pipelines that sample intermediate textures.</para>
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
    ///     <para>获取当前源分辨率域纹理宽度（像素）；未创建时为 0。</para>
    ///     <para>Gets the current width in pixels of the source-resolution domain textures, or 0 when unallocated.</para>
    /// </summary>
    internal uint SourceWidth => _source.Width;

    /// <summary>
    ///     <para>获取当前源分辨率域纹理高度（像素）；未创建时为 0。</para>
    ///     <para>Gets the current height in pixels of the source-resolution domain textures, or 0 when unallocated.</para>
    /// </summary>
    internal uint SourceHeight => _source.Height;

    /// <summary>
    ///     <para>获取当前目标分辨率域纹理宽度（像素）；未创建时为 0。</para>
    ///     <para>Gets the current width in pixels of the target-resolution domain textures, or 0 when unallocated.</para>
    /// </summary>
    internal uint TargetWidth => _target.Width;

    /// <summary>
    ///     <para>获取当前目标分辨率域纹理高度（像素）；未创建时为 0。</para>
    ///     <para>Gets the current height in pixels of the target-resolution domain textures, or 0 when unallocated.</para>
    /// </summary>
    internal uint TargetHeight => _target.Height;

    /// <summary>
    ///     <para>确保源分辨率域各帧槽的 Ping-Pong 双缓冲 <c>RGBA16F</c> 纹理按指定像素尺寸存在；尺寸变化时重建源域图像。</para>
    ///     <para>Ensures the Ping-Pong double-buffered <c>RGBA16F</c> textures of every source-resolution frame slot exist at the specified pixel size, recreating source-domain images when dimensions change.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>源纹理像素宽度，必须大于 0。</para>
    ///     <para>Source texture width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>源纹理像素高度，必须大于 0。</para>
    ///     <para>Source texture height in pixels; must be positive.</para>
    /// </param>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不触碰目标分辨率域资源。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method does not touch target-resolution domain resources.</para>
    /// </remarks>
    internal void EnsureSourceSize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureDomainSize(_source, width, height);
    }

    /// <summary>
    ///     <para>释放源分辨率域的全部图像、视图、采样器、描述符集与描述符池；不影响目标域。</para>
    ///     <para>Releases all images, views, samplers, descriptor sets, and the descriptor pool of the source domain without affecting the target domain.</para>
    /// </summary>
    internal void ReleaseSource() => ReleaseDomain(_source);

    /// <summary>
    ///     <para>获取源分辨率域指定帧槽与 Ping-Pong 索引的中间图像。</para>
    ///     <para>Gets the source-domain intermediate image for the specified frame slot and Ping-Pong index.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="index">
    ///     <para>帧槽内的 Ping-Pong 索引（0 或 1），默认为 0。</para>
    ///     <para>Ping-Pong index within the frame slot (0 or 1); defaults to 0.</para>
    /// </param>
    internal VkImage GetSourceImage(int slot, int index = 0) => _source.Images[GetSourceArrayIndex(slot, index)];

    /// <summary>
    ///     <para>获取源分辨率域指定帧槽与 Ping-Pong 索引的中间图像视图。</para>
    ///     <para>Gets the source-domain intermediate image view for the specified frame slot and Ping-Pong index.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="index">
    ///     <para>帧槽内的 Ping-Pong 索引（0 或 1），默认为 0。</para>
    ///     <para>Ping-Pong index within the frame slot (0 or 1); defaults to 0.</para>
    /// </param>
    internal VkImageView GetSourceView(int slot, int index = 0) => _source.Views[GetSourceArrayIndex(slot, index)];

    /// <summary>
    ///     <para>获取源分辨率域指定帧槽与 Ping-Pong 索引的采样描述符集（布局固定为 <c>SHADER_READ_ONLY_OPTIMAL</c>）。</para>
    ///     <para>Gets the sampled descriptor set of the source domain for the specified frame slot and Ping-Pong index (layout fixed at <c>SHADER_READ_ONLY_OPTIMAL</c>).</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="index">
    ///     <para>帧槽内的 Ping-Pong 索引（0 或 1），默认为 0。</para>
    ///     <para>Ping-Pong index within the frame slot (0 or 1); defaults to 0.</para>
    /// </param>
    internal VkDescriptorSet GetSourceDescriptor(int slot, int index = 0) => _source.DescriptorSets[GetSourceArrayIndex(slot, index)];

    /// <summary>
    ///     <para>获取源分辨率域指定帧槽与 Ping-Pong 索引当前跟踪的图像布局。</para>
    ///     <para>Gets the currently tracked image layout of the source domain for the specified frame slot and Ping-Pong index.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="index">
    ///     <para>帧槽内的 Ping-Pong 索引（0 或 1），默认为 0。</para>
    ///     <para>Ping-Pong index within the frame slot (0 or 1); defaults to 0.</para>
    /// </param>
    internal VkImageLayout GetSourceLayout(int slot, int index = 0) => _source.Layouts[GetSourceArrayIndex(slot, index)];

    /// <summary>
    ///     <para>更新源分辨率域指定帧槽与 Ping-Pong 索引跟踪的图像布局。</para>
    ///     <para>Updates the tracked image layout of the source domain for the specified frame slot and Ping-Pong index.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="layout">
    ///     <para>屏障执行后的新图像布局。</para>
    ///     <para>New image layout after the barrier executes.</para>
    /// </param>
    /// <param name="index">
    ///     <para>帧槽内的 Ping-Pong 索引（0 或 1），默认为 0。</para>
    ///     <para>Ping-Pong index within the frame slot (0 or 1); defaults to 0.</para>
    /// </param>
    internal void SetSourceLayout(int slot, VkImageLayout layout, int index = 0) =>
        _source.Layouts[GetSourceArrayIndex(slot, index)] = layout;

    /// <summary>
    ///     <para>分配新尺寸的目标域纹理，保留当前目标域。</para>
    ///     <para>Allocates target-domain textures at the new size while keeping the current target domain.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>目标纹理像素宽度，必须大于 0。</para>
    ///     <para>Target texture width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>目标纹理像素高度，必须大于 0。</para>
    ///     <para>Target texture height in pixels; must be positive.</para>
    /// </param>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不触碰源分辨率域资源。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method does not touch source-resolution domain resources.</para>
    /// </remarks>
    internal TextureDomain CreateTargetDomain(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TextureDomain target = new(TargetImagesPerSlot);
        EnsureDomainSize(target, width, height);
        return target;
    }

    /// <summary>
    ///     <para>接管新目标域。调用方须先释放旧目标域。</para>
    ///     <para>Takes ownership of the new target domain after the caller releases the old one.</para>
    /// </summary>
    internal void AdoptTargetDomain(TextureDomain target) => _target = target;

    /// <summary>
    ///     <para>释放目标分辨率域的全部图像、视图、采样器、描述符集与描述符池；不影响源域。</para>
    ///     <para>Releases all images, views, samplers, descriptor sets, and the descriptor pool of the target domain without affecting the source domain.</para>
    /// </summary>
    internal void ReleaseTarget() => ReleaseDomain(_target);

    /// <summary>
    ///     <para>获取目标分辨率域指定帧槽的中间图像。</para>
    ///     <para>Gets the target-domain intermediate image for the specified frame slot.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    internal VkImage GetTargetImage(int slot) => _target.Images[ValidateSlot(slot)];

    /// <summary>
    ///     <para>获取目标分辨率域指定帧槽的采样描述符集（布局固定为 <c>SHADER_READ_ONLY_OPTIMAL</c>）。</para>
    ///     <para>Gets the sampled descriptor set of the target domain for the specified frame slot (layout fixed at <c>SHADER_READ_ONLY_OPTIMAL</c>).</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    internal VkDescriptorSet GetTargetDescriptor(int slot) => _target.DescriptorSets[ValidateSlot(slot)];

    /// <summary>
    ///     <para>获取目标分辨率域指定帧槽当前跟踪的图像布局。</para>
    ///     <para>Gets the currently tracked image layout of the target domain for the specified frame slot.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    internal VkImageLayout GetTargetLayout(int slot) => _target.Layouts[ValidateSlot(slot)];

    /// <summary>
    ///     <para>更新目标分辨率域指定帧槽跟踪的图像布局。</para>
    ///     <para>Updates the tracked image layout of the target domain for the specified frame slot.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="layout">
    ///     <para>屏障执行后的新图像布局。</para>
    ///     <para>New image layout after the barrier executes.</para>
    /// </param>
    internal void SetTargetLayout(int slot, VkImageLayout layout) => _target.Layouts[ValidateSlot(slot)] = layout;

    /// <summary>
    ///     <para>销毁源域与目标域的全部中间纹理资源；逻辑设备已释放时只清理托管状态。</para>
    ///     <para>Destroys all intermediate texture resources across both source and target domains; clears only managed state if the logical device is already gone.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ReleaseDomain(_target);
        ReleaseDomain(_source);
    }

    private static int ValidateSlot(int slot)
    {
        if ((uint)slot >= FrameSlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "帧槽索引超出范围。");

        return slot;
    }

    // 源域数组按 (帧槽 × 每槽图像数 + Ping-Pong 索引) 平铺。
    private static int GetSourceArrayIndex(int slot, int index)
    {
        if ((uint)index >= SourceImagesPerSlot)
            throw new ArgumentOutOfRangeException(nameof(index), index, "源域 Ping-Pong 索引超出范围。");

        return ValidateSlot(slot) * SourceImagesPerSlot + index;
    }

    private void EnsureDomainSize(TextureDomain domain, uint width, uint height)
    {
        if (width == 0) throw new ArgumentOutOfRangeException(nameof(width), "中间纹理宽度必须为正。");
        if (height == 0) throw new ArgumentOutOfRangeException(nameof(height), "中间纹理高度必须为正。");

        if (width == domain.Width && height == domain.Height && domain.Images[0].IsNotNull) return;

        ReleaseDomain(domain);
        ValidateFormat(width, height);

        try
        {
            CreateDomainResources(domain, width, height);
        }
        catch
        {
            ReleaseDomain(domain);
            throw;
        }

        domain.Width = width;
        domain.Height = height;
    }

    /// <summary>
    ///     <para>释放指定纹理域，含尚未接管的候选目标域。</para>
    ///     <para>Releases the specified texture domain, including an uncommitted target domain.</para>
    /// </summary>
    internal void ReleaseDomain(TextureDomain domain)
    {
        if (!_context.HasDevice)
        {
            domain.ResetState();
            return;
        }

        VkDeviceApi deviceApi = _context.DeviceApi;

        if (domain.DescriptorPool.IsNotNull)
        {
            deviceApi.vkDestroyDescriptorPool(domain.DescriptorPool);
            domain.DescriptorPool = VkDescriptorPool.Null;
        }

        for (int i = 0; i < domain.Images.Length; i++)
        {
            if (domain.Views[i].IsNotNull) deviceApi.vkDestroyImageView(domain.Views[i]);
            if (domain.Samplers[i].IsNotNull) deviceApi.vkDestroySampler(domain.Samplers[i]);
            if (domain.Images[i].IsNotNull) deviceApi.vkDestroyImage(domain.Images[i]);
            if (domain.Memories[i].IsNotNull) deviceApi.vkFreeMemory(domain.Memories[i]);
        }

        domain.ResetState();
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

    private void CreateDomainResources(TextureDomain domain, uint width, uint height)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        domain.DescriptorPool = CreateDescriptorPool(deviceApi, domain.Images.Length);

        for (int i = 0; i < domain.Images.Length; i++)
        {
            domain.Images[i] = CreateImage(deviceApi, width, height);
            domain.Memories[i] = AllocateAndBindMemory(deviceApi, domain.Images[i], memoryProperties);
            domain.Samplers[i] = CreateSampler(deviceApi);
            domain.Views[i] = CreateImageView(deviceApi, domain.Images[i]);
            domain.DescriptorSets[i] = AllocateDescriptorSet(deviceApi, domain.DescriptorPool);
            WriteDescriptor(deviceApi, domain, i);
        }
    }

    private static VkDescriptorPool CreateDescriptorPool(VkDeviceApi deviceApi, int setCount)
    {
        uint count = (uint)setCount;

        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, count);

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets = count,
            poolSizeCount = 1,
            pPoolSizes = poolSizes,
        };

        VkResult result = deviceApi.vkCreateDescriptorPool(in createInfo, out VkDescriptorPool pool);
        VulkanApi.CheckResult(result, "创建中间纹理描述符池失败。");
        return pool;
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

        VkResult result = deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory);
        VulkanApi.CheckResult(result, "为中间纹理分配设备内存失败。");

        VkResult bindResult = deviceApi.vkBindImageMemory(image, memory, 0);
        if (bindResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            VulkanApi.CheckResult(bindResult, "绑定中间纹理内存失败。");
        }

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

    private VkDescriptorSet AllocateDescriptorSet(VkDeviceApi deviceApi, VkDescriptorPool pool)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = _descriptorSetLayout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = pool,
            descriptorSetCount = 1,
            pSetLayouts = setLayouts,
        };

        VkResult result = deviceApi.vkAllocateDescriptorSets(in allocateInfo, out VkDescriptorSet descriptorSet);
        VulkanApi.CheckResult(result, "分配中间纹理描述符集失败。");
        return descriptorSet;
    }

    private void WriteDescriptor(VkDeviceApi deviceApi, TextureDomain domain, int imageIndex)
    {
        VkDescriptorImageInfo* imageInfo = stackalloc VkDescriptorImageInfo[1];
        imageInfo[0] = new VkDescriptorImageInfo
        {
            sampler = domain.Samplers[imageIndex],
            imageView = domain.Views[imageIndex],
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        VkWriteDescriptorSet write = new()
        {
            dstSet = domain.DescriptorSets[imageIndex],
            dstBinding = _textureBinding,
            dstArrayElement = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = imageInfo,
        };

        deviceApi.vkUpdateDescriptorSets(write);
    }

    /// <summary>
    ///     <para>同一分辨率域的双帧槽纹理资源。</para>
    ///     <para>Two frame slots of texture resources for one resolution domain.</para>
    /// </summary>
    internal sealed class TextureDomain
    {
        internal readonly VkImage[] Images;
        internal readonly VkDeviceMemory[] Memories;
        internal readonly VkImageView[] Views;
        internal readonly VkSampler[] Samplers;
        internal readonly VkDescriptorSet[] DescriptorSets;
        internal readonly VkImageLayout[] Layouts;
        internal VkDescriptorPool DescriptorPool = VkDescriptorPool.Null;
        internal uint Width;
        internal uint Height;

        internal TextureDomain(int imagesPerSlot)
        {
            Images         = new VkImage[FrameSlotCount * imagesPerSlot];
            Memories       = new VkDeviceMemory[Images.Length];
            Views          = new VkImageView[Images.Length];
            Samplers       = new VkSampler[Images.Length];
            DescriptorSets = new VkDescriptorSet[Images.Length];
            Layouts        = new VkImageLayout[Images.Length];
        }

        internal void ResetState()
        {
            Array.Clear(Images);
            Array.Clear(Memories);
            Array.Clear(Views);
            Array.Clear(Samplers);
            Array.Clear(DescriptorSets);
            ResetLayouts();

            DescriptorPool = VkDescriptorPool.Null;
            Width = 0;
            Height = 0;
        }

        private void ResetLayouts()
        {
            for (int i = 0; i < Layouts.Length; i++) Layouts[i] = VkImageLayout.Undefined;
        }
    }
}
