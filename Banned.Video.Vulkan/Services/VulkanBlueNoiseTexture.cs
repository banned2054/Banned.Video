using Banned.Video.Core.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>持有 64×64 蓝噪声抖动查找表的 GPU 纹理、采样器与常驻描述符集，并负责其一次性上传。</para>
///     <para>Owns the GPU texture, sampler and persistent descriptor set of the 64x64 blue-noise dither lookup table, and performs its one-shot upload.</para>
/// </summary>
/// <remarks>
///     <para>
///         初始化分为两个阶段：构造函数只创建对象并录制上传命令，不向任何队列提交；<see cref="Upload" /> 提交后阻塞等待完成，
///         再按提交结果与 GPU 完成态分流清理。因此无论上传在哪个环节抛出，本对象都已处于所有者的所有权链上，不会出现句柄无人持有的情况。
///     </para>
///     <para>
///         Initialization has two phases: the constructor only creates objects and records the upload commands without submitting
///         to any queue, while <see cref="Upload" /> submits, blocks until completion, and then cleans up according to the submit
///         result and GPU completion state. Whichever step throws, this object already sits in its owner's ownership chain, so no
///         handle is ever left without an owner.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanBlueNoiseTexture : IDisposable
{
    /// <summary>
    ///     <para>蓝噪声纹理的边长（纹素数）。</para>
    ///     <para>Side length of the blue-noise texture in texels.</para>
    /// </summary>
    internal const int Size = BlueNoiseLut.Size;

    /// <summary>
    ///     <para>蓝噪声纹素数据的总字节数（<see cref="BlueNoiseLut.TexelCount" /> 个 <c>float</c>）。</para>
    ///     <para>Total size of the blue-noise texel data in bytes (<see cref="BlueNoiseLut.TexelCount" /> <c>float</c> values).</para>
    /// </summary>
    internal const uint SizeInBytes = BlueNoiseLut.TexelCount * sizeof(float);

    private const VkFormat TextureFormat = VkFormat.R32Sfloat;

    private readonly VulkanContext _context;
    private readonly VkDeviceApi _deviceApi;
    // 预分配清理委托，确保提交后进入"完成态无法确认"回滚分支时零托管分配，避免 OOM 导致在途句柄被提前销毁。
    private readonly Action _destroyAllHandlesAction;

    // 永久对象：上传完成后常驻，由 Dispose 按依赖逆序销毁。
    private VkImage _image = VkImage.Null;
    private VkDeviceMemory _memory = VkDeviceMemory.Null;
    private VkImageView _view = VkImageView.Null;
    private VkSampler _sampler = VkSampler.Null;
    private VkDescriptorPool _descriptorPool = VkDescriptorPool.Null;
    private VkDescriptorSet _descriptorSet = VkDescriptorSet.Null;

    // 临时上传对象：提交后可能进入在途状态，因此全部登记为字段，不以局部变量持有。
    private VkBuffer _uploadStagingBuffer = VkBuffer.Null;
    private VkDeviceMemory _uploadStagingMemory = VkDeviceMemory.Null;
    private void* _uploadMappedPtr;
    private VkCommandPool _uploadCommandPool = VkCommandPool.Null;
    private VkCommandBuffer _uploadCommandBuffer = VkCommandBuffer.Null;
    private VkFence _uploadFence = VkFence.Null;

    private bool _uploaded;
    private bool _transferred;
    private bool _disposed;

    /// <summary>
    ///     <para>获取常驻描述符集：<c>binding = 0</c> 绑定蓝噪声纹理的组合图像采样器，渲染热路径直接使用，无需更新。</para>
    ///     <para>Gets the persistent descriptor set: <c>binding = 0</c> holds the combined image sampler of the blue-noise texture and is used directly on the render hot path without updates.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         描述符声明的图像布局为 <c>ShaderReadOnlyOptimal</c>，该布局在 <see cref="Upload" /> 成功后才成立，在此之前不得绑定；
    ///         释放后为 <see cref="VkDescriptorSet.Null" />。
    ///     </para>
    ///     <para>
    ///         The descriptor declares the <c>ShaderReadOnlyOptimal</c> image layout, which only holds once <see cref="Upload" /> has
    ///         succeeded, so the set must not be bound earlier; it is <see cref="VkDescriptorSet.Null" /> after disposal.
    ///     </para>
    /// </remarks>
    internal VkDescriptorSet DescriptorSet => _descriptorSet;

    /// <summary>
    ///     <para>创建蓝噪声纹理的全部永久对象与临时上传对象，并录制上传命令；本阶段不向任何队列提交。</para>
    ///     <para>Creates every permanent object and temporary upload object of the blue-noise texture and records the upload commands; nothing is submitted to any queue in this phase.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="singleTextureDescriptorSetLayout">
    ///     <para>单纹理描述符集布局（<c>binding = 0</c> 为组合图像采样器），本对象的描述符集按它分配。</para>
    ///     <para>The single-texture descriptor set layout (<c>binding = 0</c> holds a combined image sampler) used to allocate this object's descriptor set.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="context" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="context" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="singleTextureDescriptorSetLayout" /> 为空句柄。</para>
    ///     <para><paramref name="singleTextureDescriptorSetLayout" /> is a null handle.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para><paramref name="context" /> 尚未创建逻辑设备。</para>
    ///     <para><paramref name="context" /> does not have a created logical device.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>物理设备不支持 <c>R32_SFLOAT</c> 作为 <c>Sampled | TransferDst</c> 的 optimal 图像，或不存在所需的内存类型。</para>
    ///     <para>The physical device does not support <c>R32_SFLOAT</c> as a <c>Sampled | TransferDst</c> optimal image, or a required memory type is missing.</para>
    /// </exception>
    /// <exception cref="Vortice.Vulkan.VkException">
    ///     <para>任一 Vulkan 对象的创建、分配、绑定、映射或命令录制失败；此时已创建的全部句柄都已销毁。</para>
    ///     <para>Creation, allocation, binding, mapping or command recording of any Vulkan object failed; every handle created so far has already been destroyed.</para>
    /// </exception>
    internal VulkanBlueNoiseTexture(VulkanContext context, VkDescriptorSetLayout singleTextureDescriptorSetLayout)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (singleTextureDescriptorSetLayout.IsNull)
            throw new ArgumentException("单纹理描述符集布局句柄不能为空。", nameof(singleTextureDescriptorSetLayout));

        _context = context;
        _deviceApi = context.DeviceApi;
        _destroyAllHandlesAction = DestroyAllHandles;

        try
        {
            CreateTextureObjects();
            CreateDescriptorSet(singleTextureDescriptorSetLayout);
            CreateUploadObjects();
        }
        catch
        {
            // 本阶段没有任何队列提交，不存在在途资源，任何失败都可以立即销毁全部句柄。
            DestroyAllHandles();
            throw;
        }
    }

    /// <summary>
    ///     <para>提交已录制的上传命令并阻塞等待其完成，随后按提交结果与 GPU 完成态销毁临时上传句柄，或把它们转移登记给上下文。</para>
    ///     <para>Submits the recorded upload commands and blocks until they complete, then destroys the temporary upload handles or transfers them to the context, according to the submit result and GPU completion state.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         已上传、已释放或句柄已转移时直接返回。提交返回 <c>VK_ERROR_DEVICE_LOST</c> 或等待 Fence 失败时，逻辑设备立即被标记为不可用，
    ///         并用 <c>vkDeviceWaitIdle</c> 确认队列是否终结：已终结则就地销毁临时句柄，无法确认则把本对象全部句柄转移登记给上下文，
    ///         此后本对象的 <see cref="Dispose" /> 为空操作。
    ///     </para>
    ///     <para>
    ///         Returns immediately when already uploaded, disposed, or transferred. If the submit returns <c>VK_ERROR_DEVICE_LOST</c>
    ///         or the fence wait fails, the logical device is marked unusable at once and <c>vkDeviceWaitIdle</c> confirms whether
    ///         the queue has terminated: if so, the temporary handles are destroyed here; if completion cannot be confirmed, every
    ///         handle of this object is transferred to the context and this object's <see cref="Dispose" /> becomes a no-op.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <para>逻辑设备已不存在；此前的上传失败已释放临时上传句柄；或设备丢失、等待 Fence 失败且完成态已确认。</para>
    ///     <para>The logical device is gone; an earlier upload failure already released the temporary upload handles; or the device was lost or the fence wait failed and completion has been confirmed.</para>
    /// </exception>
    /// <exception cref="Vortice.Vulkan.VkException">
    ///     <para><c>vkQueueSubmit</c> 返回既非 <c>VK_SUCCESS</c> 也非 <c>VK_ERROR_DEVICE_LOST</c> 的结果（确定未提交）。</para>
    ///     <para><c>vkQueueSubmit</c> returned neither <c>VK_SUCCESS</c> nor <c>VK_ERROR_DEVICE_LOST</c> (definitely not submitted).</para>
    /// </exception>
    internal void Upload()
    {
        if (_uploaded || _transferred || _disposed) return;

        if (_uploadCommandBuffer.IsNull)
            throw new InvalidOperationException("蓝噪声纹理的临时上传资源已释放，无法再次上传。");

        if (!_context.HasDevice)
            throw new InvalidOperationException("逻辑设备已不存在，无法上传蓝噪声纹理。");

        // 提交前预留托管队列槽位：若托管内存不足此时尚未向 GPU 提交任何命令，可安全失败；
        // 一旦提交后进入无法确认完成态的分支，接管登记严格零分配，不会因 OOM 跌入 Dispose 提前销毁在途资源。
        _context.ReservePendingResourceSlot();

        // 提交信息及其中的命令缓冲句柄只在本次调用期间被读取，栈上生命周期足够。
        VkCommandBuffer commandBuffer = _uploadCommandBuffer;
        Span<VkSubmitInfo> submitInfo = stackalloc VkSubmitInfo[1];
        submitInfo[0] = new VkSubmitInfo
        {
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
        };

        // 保留原始结果自行分流，不经 CheckResult：它会在错误码上立即抛出，跳过下面的清理。
        VkResult submitResult = _deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, _uploadFence);
        if (submitResult != VkResult.Success && submitResult != VkResult.ErrorDeviceLost)
        {
            // 确定未提交、没有在途资源：先释放临时上传句柄再上抛，永久对象由引擎的统一回滚销毁。
            DestroyUploadHandles();
            throw new VkException(submitResult, $"提交蓝噪声纹理上传命令失败：{submitResult}。");
        }

        VkResult waitResult = submitResult == VkResult.Success
            ? _deviceApi.vkWaitForFences(_uploadFence, true, ulong.MaxValue)
            : VkResult.ErrorDeviceLost;
        if (waitResult == VkResult.Success)
        {
            // GPU 已执行完毕，临时上传句柄立即可以销毁。
            DestroyUploadHandles();
            _uploaded = true;
            return;
        }

        // 设备丢失或等待失败：完成态未知，先禁止复用该逻辑设备，再用 vkDeviceWaitIdle 确认队列是否已终结。
        _context.MarkDeviceUnusable();
        VkResult idleResult = _deviceApi.vkDeviceWaitIdle();
        if (idleResult == VkResult.Success || idleResult == VkResult.ErrorDeviceLost)
        {
            // 全部已提交操作均已终结，临时上传句柄可以安全销毁。
            DestroyUploadHandles();
            throw new InvalidOperationException($"蓝噪声纹理上传未完成（提交 {submitResult}，等待 Fence {waitResult}），设备已标记为不可用。");
        }

        // 完成态无法确认：在途句柄既不能销毁也不能放任丢失，先置 _transferred 再用预分配委托与预留槽位零分配转移给上下文，
        // 即使后续构造异常消息发生 OOM，本对象的 Dispose 也绝不会提前销毁可能仍在途的命令池与缓冲。
        _transferred = true;
        _context.RetainPendingResources(_destroyAllHandlesAction);

        string message =
            $"蓝噪声纹理上传的 GPU 完成态无法确认（提交 {submitResult}，等待 Fence {waitResult}，vkDeviceWaitIdle {idleResult}），" +
            "在途句柄已转移登记，设备已标记为不可用。";
        throw new InvalidOperationException(message);
    }

    /// <summary>
    ///     <para>销毁本对象仍持有的全部 Vulkan 句柄：先清理可能残留的临时上传句柄，再按依赖逆序销毁永久对象；重复调用与句柄已转移时均为空操作。</para>
    ///     <para>Destroys every Vulkan handle this object still owns: leftover temporary upload handles first, then the permanent objects in reverse dependency order; repeated calls and transferred handles are no-ops.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         调用方必须先保证本对象的上传已结束或设备已空闲。逻辑设备已销毁时句柄随之失效，只清空字段。
    ///     </para>
    ///     <para>
    ///         The caller must first guarantee that this object's upload has finished or the device is idle. When the logical device
    ///         is already destroyed, the handles are gone and only the fields are cleared.
    ///     </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 句柄已转移登记给上下文时由其负责销毁；这里必须空操作，否则会重复销毁。
        if (_transferred) return;

        if (_context.HasDevice)
        {
            DestroyAllHandles();
        }
        else
        {
            // 逻辑设备已销毁，句柄随之失效，不能再通过旧的设备函数表销毁。
            ClearHandles();
        }
    }

    // 创建图像、设备内存、视图与采样器；每个句柄创建后直接写入实例字段。
    private void CreateTextureObjects()
    {
        // 与其他图像创建路径一致：先确认物理设备支持该格式与用途组合的 optimal 图像，不支持时直接失败，不做回退。
        VkResult formatResult = _context.InstanceApi.vkGetPhysicalDeviceImageFormatProperties(
            _context.PhysicalDevice, TextureFormat, VkImageType.Image2D, VkImageTiling.Optimal,
            VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageCreateFlags.None, out _);
        if (formatResult != VkResult.Success)
            throw new NotSupportedException($"物理设备不支持蓝噪声纹理格式 {TextureFormat}（Sampled|TransferDst）：{formatResult}。");

        VkImageCreateInfo imageInfo = new()
        {
            imageType = VkImageType.Image2D,
            format = TextureFormat,
            extent = new VkExtent3D((uint)Size, (uint)Size, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VulkanApi.CheckResult(_deviceApi.vkCreateImage(in imageInfo, out _image), "创建蓝噪声纹理图像失败。");

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(_context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        _deviceApi.vkGetImageMemoryRequirements(_image, out VkMemoryRequirements imageRequirements);
        VkMemoryAllocateInfo imageMemoryInfo = new()
        {
            allocationSize = imageRequirements.size,
            memoryTypeIndex = FindMemoryType(imageRequirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal, memoryProperties),
        };
        VulkanApi.CheckResult(_deviceApi.vkAllocateMemory(&imageMemoryInfo, out _memory), "分配蓝噪声纹理内存失败。");
        VulkanApi.CheckResult(_deviceApi.vkBindImageMemory(_image, _memory, 0), "绑定蓝噪声纹理内存失败。");

        VkImageViewCreateInfo viewInfo = new()
        {
            image = _image,
            viewType = VkImageViewType.Image2D,
            format = TextureFormat,
            components = VkComponentMapping.Identity,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VulkanApi.CheckResult(_deviceApi.vkCreateImageView(in viewInfo, out _view), "创建蓝噪声纹理视图失败。");

        // 采样器只配合整数坐标取纹素使用：最近邻过滤、全维度重复寻址，关闭 LOD、各向异性与比较。
        VkSamplerCreateInfo samplerInfo = new()
        {
            magFilter = VkFilter.Nearest,
            minFilter = VkFilter.Nearest,
            mipmapMode = VkSamplerMipmapMode.Nearest,
            addressModeU = VkSamplerAddressMode.Repeat,
            addressModeV = VkSamplerAddressMode.Repeat,
            addressModeW = VkSamplerAddressMode.Repeat,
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
        VulkanApi.CheckResult(_deviceApi.vkCreateSampler(in samplerInfo, out _sampler), "创建蓝噪声采样器失败。");
    }

    // 创建容量 1 的独立描述符池，分配一个描述符集并写入采样器、视图与布局。
    private void CreateDescriptorSet(VkDescriptorSetLayout descriptorSetLayout)
    {
        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, 1);

        VkDescriptorPoolCreateInfo poolInfo = new()
        {
            maxSets = 1,
            poolSizeCount = 1,
            pPoolSizes = poolSizes,
        };
        VulkanApi.CheckResult(_deviceApi.vkCreateDescriptorPool(in poolInfo, out _descriptorPool), "创建蓝噪声描述符池失败。");

        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = descriptorSetLayout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = _descriptorPool,
            descriptorSetCount = 1,
            pSetLayouts = setLayouts,
        };
        VulkanApi.CheckResult(_deviceApi.vkAllocateDescriptorSets(in allocateInfo, out _descriptorSet), "分配蓝噪声描述符集失败。");

        // 描述符常驻声明 ShaderReadOnlyOptimal：图像在 Upload 成功后才进入该布局，在此之前调用方不得绑定该描述符集。
        VkDescriptorImageInfo* imageInfo = stackalloc VkDescriptorImageInfo[1];
        imageInfo[0] = new VkDescriptorImageInfo
        {
            sampler = _sampler,
            imageView = _view,
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        VkWriteDescriptorSet write = new()
        {
            dstSet = _descriptorSet,
            dstBinding = 0,
            dstArrayElement = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = imageInfo,
        };

        _deviceApi.vkUpdateDescriptorSets(write);
    }

    // 创建 Staging 缓冲、临时 CommandPool 与 Fence，并把上传命令录制完毕；本方法不提交任何队列。
    private void CreateUploadObjects()
    {
        VkBufferCreateInfo bufferInfo = new()
        {
            size = SizeInBytes,
            usage = VkBufferUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
        };
        VulkanApi.CheckResult(_deviceApi.vkCreateBuffer(in bufferInfo, out _uploadStagingBuffer), "创建蓝噪声 Staging 缓冲失败。");

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(_context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        _deviceApi.vkGetBufferMemoryRequirements(_uploadStagingBuffer, out VkMemoryRequirements bufferRequirements);
        VkMemoryAllocateInfo bufferMemoryInfo = new()
        {
            allocationSize = bufferRequirements.size,
            memoryTypeIndex = FindMemoryType(
                bufferRequirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                memoryProperties),
        };
        VulkanApi.CheckResult(_deviceApi.vkAllocateMemory(&bufferMemoryInfo, out _uploadStagingMemory), "分配蓝噪声 Staging 缓冲内存失败。");
        VulkanApi.CheckResult(_deviceApi.vkBindBufferMemory(_uploadStagingBuffer, _uploadStagingMemory, 0), "绑定蓝噪声 Staging 缓冲内存失败。");

        // 映射结果先落在局部变量：映射失败时不能把未定义的指针登记为有效映射。
        void* mapped = null;
        VkResult mapResult = _deviceApi.vkMapMemory(_uploadStagingMemory, 0, SizeInBytes, VkMemoryMapFlags.None, &mapped);
        VulkanApi.CheckResult(mapResult, "映射蓝噪声 Staging 缓冲内存失败。");
        _uploadMappedPtr = mapped;

        // 行主序 float 偏移逐位原样拷入。进程内首次访问会触发查找表生成，因此只在这里（挂载表面时）执行，不进入每帧路径。
        fixed (float* source = BlueNoiseLut.CenteredOffsets64x64)
        {
            Buffer.MemoryCopy(source, mapped, SizeInBytes, SizeInBytes);
        }

        VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = VkCommandPoolCreateFlags.Transient,
            queueFamilyIndex = _context.GraphicsQueueFamily,
        };
        VulkanApi.CheckResult(_deviceApi.vkCreateCommandPool(in poolInfo, out _uploadCommandPool), "创建蓝噪声上传 CommandPool 失败。");

        // 一次性命令缓冲随 CommandPool 销毁而被隐式释放，本对象不单独释放它。
        VkCommandBufferAllocateInfo allocateInfo = new()
        {
            commandPool = _uploadCommandPool,
            level = VkCommandBufferLevel.Primary,
            commandBufferCount = 1,
        };

        // 类实例字段是可移动变量，取地址必须放在 fixed 内；命令缓冲句柄因此直接写入字段，不经过局部变量。
        fixed (VkCommandBuffer* commandBufferSlot = &_uploadCommandBuffer)
        {
            VkResult allocateResult = _deviceApi.vkAllocateCommandBuffers(&allocateInfo, commandBufferSlot);
            VulkanApi.CheckResult(allocateResult, "分配蓝噪声上传 CommandBuffer 失败。");
        }

        RecordUploadCommands();

        // Fence 必须以未发信号状态创建：它只在 Upload 提交后才发信号，等到它即代表上传命令已执行完毕。
        VkFenceCreateInfo fenceInfo = new() { flags = VkFenceCreateFlags.None };
        VulkanApi.CheckResult(_deviceApi.vkCreateFence(in fenceInfo, out _uploadFence), "创建蓝噪声上传 Fence 失败。");
    }

    private void RecordUploadCommands()
    {
        VkResult beginResult = _deviceApi.vkBeginCommandBuffer(_uploadCommandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);
        VulkanApi.CheckResult(beginResult, "开始录制蓝噪声上传命令失败。");

        // 新建图像的内容未定义，可以直接丢弃：Undefined -> TransferDstOptimal 不需要任何源访问。
        RecordImageBarrier(VkPipelineStageFlags.TopOfPipe, VkAccessFlags.None,
                           VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite,
                           VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);

        VkBufferImageCopy region = new()
        {
            bufferOffset = 0,
            bufferRowLength = 0,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = default,
            imageExtent = new VkExtent3D((uint)Size, (uint)Size, 1),
        };
        _deviceApi.vkCmdCopyBufferToImage(_uploadCommandBuffer, _uploadStagingBuffer, _image, VkImageLayout.TransferDstOptimal, 1, &region);

        RecordImageBarrier(VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite,
                           VkPipelineStageFlags.FragmentShader, VkAccessFlags.ShaderRead,
                           VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);

        VulkanApi.CheckResult(_deviceApi.vkEndCommandBuffer(_uploadCommandBuffer), "结束录制蓝噪声上传命令失败。");
    }

    private void RecordImageBarrier(
        VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess,
        VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image = _image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        _deviceApi.vkCmdPipelineBarrier(_uploadCommandBuffer, srcStage, dstStage, VkDependencyFlags.None,
                                        Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }

    // 销毁临时上传句柄：先解除映射，再依次销毁 Fence、CommandPool、Staging 缓冲并释放其内存。
    private void DestroyUploadHandles()
    {
        // 映射只在 vkMapMemory 成功后登记，因此解除映射前同时检查映射指针与内存句柄。
        if (_uploadMappedPtr is not null && _uploadStagingMemory.IsNotNull)
        {
            _deviceApi.vkUnmapMemory(_uploadStagingMemory);
        }

        _uploadMappedPtr = null;

        if (_uploadFence.IsNotNull)
        {
            _deviceApi.vkDestroyFence(_uploadFence);
            _uploadFence = VkFence.Null;
        }

        // 销毁 CommandPool 会隐式释放其中的命令缓冲，命令缓冲句柄随之失效，只需清零。
        _uploadCommandBuffer = VkCommandBuffer.Null;
        if (_uploadCommandPool.IsNotNull)
        {
            _deviceApi.vkDestroyCommandPool(_uploadCommandPool);
            _uploadCommandPool = VkCommandPool.Null;
        }

        if (_uploadStagingBuffer.IsNotNull)
        {
            _deviceApi.vkDestroyBuffer(_uploadStagingBuffer);
            _uploadStagingBuffer = VkBuffer.Null;
        }

        if (_uploadStagingMemory.IsNotNull)
        {
            _deviceApi.vkFreeMemory(_uploadStagingMemory);
            _uploadStagingMemory = VkDeviceMemory.Null;
        }
    }

    // 统一销毁路径，服务于构造失败、Dispose 与转移登记三处；调用方必须已确认没有未终结的在途工作。
    private void DestroyAllHandles()
    {
        DestroyUploadHandles();

        if (_descriptorPool.IsNotNull)
        {
            _deviceApi.vkDestroyDescriptorPool(_descriptorPool);
            _descriptorPool = VkDescriptorPool.Null;
        }

        // 描述符集随描述符池销毁而失效，只需清零。
        _descriptorSet = VkDescriptorSet.Null;

        if (_sampler.IsNotNull)
        {
            _deviceApi.vkDestroySampler(_sampler);
            _sampler = VkSampler.Null;
        }

        if (_view.IsNotNull)
        {
            _deviceApi.vkDestroyImageView(_view);
            _view = VkImageView.Null;
        }

        if (_image.IsNotNull)
        {
            _deviceApi.vkDestroyImage(_image);
            _image = VkImage.Null;
        }

        if (_memory.IsNotNull)
        {
            _deviceApi.vkFreeMemory(_memory);
            _memory = VkDeviceMemory.Null;
        }
    }

    // 逻辑设备已销毁时的收尾：句柄随设备失效，只清空全部字段。
    private void ClearHandles()
    {
        _uploadMappedPtr = null;
        _uploadCommandBuffer = VkCommandBuffer.Null;
        _uploadFence = VkFence.Null;
        _uploadCommandPool = VkCommandPool.Null;
        _uploadStagingBuffer = VkBuffer.Null;
        _uploadStagingMemory = VkDeviceMemory.Null;
        _descriptorSet = VkDescriptorSet.Null;
        _descriptorPool = VkDescriptorPool.Null;
        _sampler = VkSampler.Null;
        _view = VkImageView.Null;
        _image = VkImage.Null;
        _memory = VkDeviceMemory.Null;
    }

    private static uint FindMemoryType(
        uint memoryTypeBits, VkMemoryPropertyFlags requiredFlags, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & requiredFlags) == requiredFlags) return (uint)i;
        }

        throw new NotSupportedException($"未找到满足内存属性 {requiredFlags} 的 Vulkan 内存类型。");
    }
}
