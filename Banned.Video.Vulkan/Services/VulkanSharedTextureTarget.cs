using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>共享呈现目标：为一组 D3D11 共享纹理创建可导入的 Vulkan 外部图像环，并导出消费者侧的 NT 句柄。</para>
///     <para>Shared presentation target creating a ring of importable Vulkan external images over a set of D3D11 shared textures and exporting consumer-side NT handles.</para>
/// </summary>
/// <remarks>
///     <para>
///         必须在 <see cref="VulkanContext" /> 已创建逻辑设备、且该设备启用了 <c>VK_KHR_external_memory_win32</c> 与
///         <c>VK_KHR_win32_keyed_mutex</c> 之后使用。释放前由调用方确认 Vulkan 提交已完成或设备已丢失，并释放所有导入图像。
///         消费者使用 <see cref="CompleteFrame" /> 归还令牌。Keyed Mutex 键方向固定：引擎侧获取 <c>0</c>、释放 <c>1</c>，消费者侧获取
///         <c>1</c>、释放 <c>0</c>（与引擎相反），由 <see cref="GetSlotExports" /> 原样提供给宿主。
///     </para>
///     <para>
///         Must be used after <see cref="VulkanContext" /> created a logical device enabling <c>VK_KHR_external_memory_win32</c>
///         and <c>VK_KHR_win32_keyed_mutex</c>. Before release, the caller confirms Vulkan submissions completed or the device was
///         lost and releases every imported image. Consumers return tokens through <see cref="CompleteFrame" />.
///         Keyed mutex keys always run engine-acquire <c>0</c>,
///         engine-release <c>1</c>, consumer-acquire <c>1</c>, consumer-release <c>0</c> (the reverse of the engine) and are handed
///         to the host unchanged by <see cref="GetSlotExports" />.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanSharedTextureTarget : IDisposable
{
    /// <summary>
    ///     <para>默认槽位数量。</para>
    ///     <para>The default slot count.</para>
    /// </summary>
    internal const int DefaultSlotCount = 3;

    /// <summary>
    ///     <para>引擎侧 Keyed Mutex 获取键：等待消费者归还上一个使用权。</para>
    ///     <para>Engine-side keyed mutex acquire key waiting for the consumer to return the previous ownership.</para>
    /// </summary>
    internal const int EngineAcquireKey = 0;

    /// <summary>
    ///     <para>引擎侧 Keyed Mutex 释放键：把写入完成的纹理移交消费者。</para>
    ///     <para>Engine-side keyed mutex release key handing the written texture to the consumer.</para>
    /// </summary>
    internal const int EngineReleaseKey = 1;

    /// <summary>
    ///     <para>消费者侧 Keyed Mutex 获取键，与引擎侧释放键相同。</para>
    ///     <para>Consumer-side keyed mutex acquire key, equal to the engine release key.</para>
    /// </summary>
    internal const int ConsumerAcquireKey = 1;

    /// <summary>
    ///     <para>消费者侧 Keyed Mutex 释放键，与引擎侧获取键相同。</para>
    ///     <para>Consumer-side keyed mutex release key, equal to the engine acquire key.</para>
    /// </summary>
    internal const int ConsumerReleaseKey = 0;

    private readonly VulkanContext _context;

    private SharedTextureSlotRing _ring = new(DefaultSlotCount);
    private SlotResources[] _slots = Array.Empty<SlotResources>();
    private SharedTextureTargetRequest _request;
    private ulong _targetLuid;
    private bool _consumerFailed;
    private bool _created;
    private bool _disposed;

    /// <summary>
    ///     <para>绑定 Vulkan 上下文并准备空的共享纹理目标。</para>
    ///     <para>Binds the Vulkan context and prepares an empty shared texture target.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建共享兼容逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a shared-compatible logical device created.</para>
    /// </param>
    internal VulkanSharedTextureTarget(VulkanContext context) => _context = context;

    /// <summary>
    ///     <para>获取当前是否已创建共享纹理环。</para>
    ///     <para>Gets whether the shared texture ring is currently created.</para>
    /// </summary>
    internal bool IsCreated => _created;

    /// <summary>
    ///     <para>获取当前槽位数量；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current slot count, or <c>0</c> before creation.</para>
    /// </summary>
    internal int SlotCount => _created ? _slots.Length : 0;

    /// <summary>
    ///     <para>获取目标纹理的 Vulkan 格式；尚未创建时为 <see cref="VkFormat.Undefined" />。</para>
    ///     <para>Gets the Vulkan format of the target textures, or <see cref="VkFormat.Undefined" /> before creation.</para>
    /// </summary>
    internal VkFormat VkTargetFormat => _created ? ToVkFormat(_request.Format) : VkFormat.Undefined;

    /// <summary>
    ///     <para>获取当前目标纹理宽度（像素）；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current target texture width in pixels, or <c>0</c> before creation.</para>
    /// </summary>
    internal uint Width => _created ? (uint)_request.PixelWidth : 0;

    /// <summary>
    ///     <para>获取当前目标纹理高度（像素）；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current target texture height in pixels, or <c>0</c> before creation.</para>
    /// </summary>
    internal uint Height => _created ? (uint)_request.PixelHeight : 0;

    /// <summary>
    ///     <para>获取槽位导出的句柄类型，固定为 D3D11 NT 句柄。</para>
    ///     <para>Gets the handle kind exported by slots, always a D3D11 NT handle.</para>
    /// </summary>
    internal SharedTextureHandleKind HandleKind => SharedTextureHandleKind.D3D11NtHandle;

    /// <summary>
    ///     <para>按请求创建共享纹理环并导出各槽位的 NT 句柄。</para>
    ///     <para>Creates the shared texture ring from the request and exports every slot's NT handle.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>目标尺寸、格式、句柄与同步类型、首选适配器及槽位数量。</para>
    ///     <para>Target size, format, handle and sync kinds, preferred adapter, and slot count.</para>
    /// </param>
    /// <param name="compositorAdapter">
    ///     <para>UI 合成器所在物理适配器的标识，其 LUID 决定 D3D11 设备与共享纹理的归属。</para>
    ///     <para>The identity of the physical adapter hosting the UI compositor; its LUID decides which adapter owns the D3D11 device and shared textures.</para>
    /// </param>
    /// <param name="initialGeneration">
    ///     <para>新环的起始世代号，必须为正；调用方传入比上一个目标更大的值，使跨重挂的旧令牌无法凭证归还新槽位。</para>
    ///     <para>Initial generation of the new ring, which must be positive; callers pass a value above the previous target so stale tokens from an earlier attachment cannot release slots of the new one.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="request" /> 未通过 <see cref="SharedTextureTargetRequest.Validate" />，或宽高超出 <see cref="int" /> 范围。</para>
    ///     <para><paramref name="request" /> fails <see cref="SharedTextureTargetRequest.Validate" />, or its dimensions exceed the <see cref="int" /> range.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>已存在共享纹理环、逻辑设备未创建，或首选适配器与合成器适配器冲突。</para>
    ///     <para>A ring already exists, the logical device is missing, or the preferred adapter conflicts with the compositor adapter.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>平台、驱动或当前逻辑设备不支持 D3D11 NT 句柄与 Keyed Mutex 组合。</para>
    ///     <para>The platform, driver, or current logical device does not support the D3D11 NT handle and keyed mutex combination.</para>
    /// </exception>
    internal void Create(in SharedTextureTargetRequest request, GpuAdapterIdentity compositorAdapter, long initialGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsCreated) throw new InvalidOperationException("共享纹理目标已创建。");

        request.Validate();
        RequireSupportedKinds(request.PreferredHandleKind, request.PreferredSyncKind);
        RequireSharedDevice(compositorAdapter, request.PreferredAdapter);

        _request = request;
        _targetLuid = ResolveTargetLuid(compositorAdapter);
        _ring = SharedTextureSlotRing.StartingAt(request.BufferCount, initialGeneration);

        RequireImportableFormat(ToVkFormat(request.Format));

        _slots = CreateSlots((uint)request.PixelWidth, (uint)request.PixelHeight);
        _created = true;
    }

    /// <summary>
    ///     <para>以相同配置创建指定尺寸的新世代。旧环保持完整，直到引擎完成呈现资源切换。</para>
    ///     <para>Creates a generation at the requested size using the same configuration. The old ring stays intact until the engine switches presentation resources.</para>
    /// </summary>
    internal VulkanSharedTextureTarget CreateResized(int width, int height, GpuAdapterIdentity adapter, long nextGeneration)
    {
        VulkanSharedTextureTarget replacement = new(_context);
        replacement.Create(_request with { PixelWidth = width, PixelHeight = height }, adapter, nextGeneration);
        return replacement;
    }

    /// <summary>
    ///     <para>获取各槽位的导出描述，包含 NT 句柄与消费者侧 Keyed Mutex 键；每次调用返回新数组。</para>
    ///     <para>Gets the export description of every slot, including the NT handle and consumer-side keyed mutex keys; each call returns a new array.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出描述数组。</para>
    ///     <para>An array of export descriptions ordered by slot index.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>共享纹理环尚未创建。</para>
    ///     <para>The shared texture ring has not been created.</para>
    /// </exception>
    internal IReadOnlyList<SharedTextureSlotExport> GetSlotExports()
    {
        if (!IsCreated) throw new InvalidOperationException("尚未创建共享纹理目标，无法导出槽位。");

        SharedTextureSlotExport[] exports = new SharedTextureSlotExport[_slots.Length];
        for (int i = 0; i < _slots.Length; i++)
        {
            exports[i] = new SharedTextureSlotExport(i,
                                                     _slots[i].SharedHandle,
                                                     HandleKind,
                                                     _request.Format,
                                                     _request.PixelWidth,
                                                     _request.PixelHeight,
                                                     ConsumerAcquireKey,
                                                     ConsumerReleaseKey);
        }

        return exports;
    }

    /// <summary>
    ///     <para>获取指定槽位的图像视图，供 Stage 6 渲染通道的 Framebuffer 使用。</para>
    ///     <para>Gets the image view of the specified slot for the Stage 6 render pass framebuffer.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位的颜色图像视图。</para>
    ///     <para>The color image view of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkImageView GetSlotView(int slot) => GetSlotResources(slot).View;

    /// <summary>
    ///     <para>获取指定槽位的图像句柄，供调用方在渲染通道之外录制外部共享图像的所有权与布局屏障。</para>
    ///     <para>Gets the image handle of the specified slot so the caller can record ownership and layout barriers for the external shared image outside the render pass.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位导入的外部图像。</para>
    ///     <para>The imported external image of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkImage GetSlotImage(int slot) => GetSlotResources(slot).Image;

    /// <summary>
    ///     <para>获取指定槽位的设备内存，供挂载 <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> 使用。</para>
    ///     <para>Gets the device memory of the specified slot for mounting <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c>.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位导入的设备内存。</para>
    ///     <para>The imported device memory of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkDeviceMemory GetSlotMemory(int slot) => GetSlotResources(slot).Memory;

    /// <summary>
    ///     <para>尝试获取一个空闲槽位；没有空闲槽位时返回 <see cref="SharedTextureFrameToken.Invalid" /> 而不阻塞。</para>
    ///     <para>Tries to acquire a free slot and returns <see cref="SharedTextureFrameToken.Invalid" /> without blocking when none is free.</para>
    /// </summary>
    /// <returns>
    ///     <para>有效令牌或 <see cref="SharedTextureFrameToken.Invalid" />。</para>
    ///     <para>A valid token or <see cref="SharedTextureFrameToken.Invalid" />.</para>
    /// </returns>
    internal SharedTextureFrameToken TryAcquireFreeSlot()
    {
        // 未创建时没有可写入的槽位，直接返回无效令牌，保持热路径无异常。
        if (!_created) return SharedTextureFrameToken.Invalid;

        return _ring.TryAcquireFreeSlot(out SharedTextureFrameToken token) ? token : SharedTextureFrameToken.Invalid;
    }

    /// <summary>
    ///     <para>把已获取并提交给消费者的槽位标记为等待归还。</para>
    ///     <para>Marks an acquired, submitted slot as awaiting consumer return.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="TryAcquireFreeSlot" /> 返回且属于当前世代的令牌。</para>
    ///     <para>A token returned by <see cref="TryAcquireFreeSlot" /> belonging to the current generation.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>令牌不属于当前世代、槽位越界或该槽位不处于渲染中状态。</para>
    ///     <para>The token is not from the current generation, the slot is out of range, or the slot is not rendering.</para>
    /// </exception>
    internal void MarkSubmitted(SharedTextureFrameToken token) => _ring.MarkSubmitted(token);

    /// <summary>
    ///     <para>通知消费者已结束对令牌所指槽位的使用，可安全地从任意线程调用。</para>
    ///     <para>Notifies that the consumer finished the slot of the token; safe to call from any thread.</para>
    /// </summary>
    /// <param name="token">
    ///     <para>消费者持有的帧令牌。</para>
    ///     <para>The frame token held by the consumer.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否成功归还互斥键。</para>
    ///     <para>Whether the consumer successfully returned the mutex key.</para>
    /// </param>
    /// <returns>
    ///     <para>当前世代槽位被成功归还时为 <see langword="true" />；过期世代或未知令牌为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when a current-generation slot was returned; <see langword="false" /> for expired or unknown tokens.</para>
    /// </returns>
    internal bool CompleteFrame(SharedTextureFrameToken token, bool succeeded)
    {
        if (!_ring.Complete(token, succeeded)) return false;
        if (!succeeded) Volatile.Write(ref _consumerFailed, true);
        return true;
    }

    /// <summary>
    ///     <para>当前纹理环是否仍有因消费失败而隔离的槽位。</para>
    ///     <para>Indicates whether this ring still has a slot quarantined after a consumer failure.</para>
    /// </summary>
    internal bool HasConsumerFailure => Volatile.Read(ref _consumerFailed);

    /// <summary>
    ///     <para>把已获取但尚未提交给消费者的槽位退回空闲；录制或提交在交付前失败时使用。</para>
    ///     <para>Returns a slot that was acquired but never submitted to the consumer back to free; used when recording or submission fails before hand-off.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="TryAcquireFreeSlot" /> 返回且尚未 <see cref="MarkSubmitted" /> 的令牌。</para>
    ///     <para>A token returned by <see cref="TryAcquireFreeSlot" /> that has not been passed to <see cref="MarkSubmitted" />.</para>
    /// </param>
    /// <returns>
    ///     <para>当前世代槽位被退回空闲时为 <see langword="true" />；过期世代、未知令牌或槽位已交付时为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when a current-generation slot became free; <see langword="false" /> for expired or unknown tokens and for slots already handed off.</para>
    /// </returns>
    internal bool AbandonAcquire(SharedTextureFrameToken token) => _ring.Abandon(token);

    /// <summary>
    ///     <para>判断是否还有消费者持有帧令牌。</para>
    ///     <para>Checks whether any consumer still holds a frame token.</para>
    /// </summary>
    internal bool HasOutstandingConsumers => _ring.HasOutstandingConsumers;

    /// <summary>
    ///     <para>释放共享纹理环。调用方须先确认 Vulkan 工作完成或设备已丢失，并释放宿主导入图像。</para>
    ///     <para>Releases the ring after the caller confirms Vulkan completion or device loss and releases host imports.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (HasOutstandingConsumers) throw new InvalidOperationException("仍有消费者持有共享纹理帧令牌。");

        DestroySlots(_slots);
        _slots = Array.Empty<SlotResources>();
        _created = false;
        _disposed = true;
    }

    private SlotResources[] CreateSlots(uint width, uint height)
    {
        SlotResources[] slots = new SlotResources[_request.BufferCount];
        int created = 0;

        try
        {
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = CreateSlot(width, height);
                created++;
            }
        }
        catch
        {
            for (int i = 0; i < created; i++) DestroySlot(slots[i]);
            throw;
        }

        return slots;
    }

    private SlotResources CreateSlot(uint width, uint height)
    {
        // 先取函数表：DeviceApi 在设备缺失时抛异常，必须在创建 D3D11 资源之前失败，避免句柄泄漏。
        VkDeviceApi deviceApi = _context.DeviceApi;

        nint handle = D3D11TextureSharing.CreateSharedTexture(_targetLuid,
                                                             (int)width,
                                                             (int)height,
                                                             _request.Format,
                                                             out nint d3d11Device,
                                                             out nint d3d11Texture);

        VkImage image = VkImage.Null;
        VkDeviceMemory memory = VkDeviceMemory.Null;
        VkImageView view = VkImageView.Null;

        try
        {
            image = CreateExternalImage(width, height);
            memory = ImportImageMemory(image, handle);

            VulkanApi.CheckResult(deviceApi.vkBindImageMemory(image, memory, 0), "绑定导入的共享纹理内存失败。");
            view = CreateImageView(image);

            return new SlotResources(image, view, memory, d3d11Device, d3d11Texture, handle);
        }
        catch
        {
            if (view.IsNotNull) deviceApi.vkDestroyImageView(view);
            if (image.IsNotNull) deviceApi.vkDestroyImage(image);
            if (memory.IsNotNull) deviceApi.vkFreeMemory(memory);
            D3D11TextureSharing.DestroySharedTexture(d3d11Device, d3d11Texture, handle);
            throw;
        }
    }

    private VkImage CreateExternalImage(uint width, uint height)
    {
        VkFormat format = ToVkFormat(_request.Format);

        VkExternalMemoryImageCreateInfo externalMemoryInfo = new()
        {
            handleTypes = VkExternalMemoryHandleTypeFlags.D3D11Texture,
        };

        VkImageCreateInfo createInfo = new()
        {
            pNext = &externalMemoryInfo,
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VulkanApi.CheckResult(_context.DeviceApi.vkCreateImage(in createInfo, out VkImage image), "创建共享纹理外部图像失败。");
        return image;
    }

    private VkDeviceMemory ImportImageMemory(VkImage image, nint handle)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);

        // 导入内存的类型必须同时满足两方：图像自身允许的 memoryTypeBits，以及该 NT 句柄的实际可映射类型。
        // 只用前者在部分驱动上会在分配成功后才失败，因此这里先把两者求交集。
        uint compatibleBits = IntersectHandleMemoryTypes(requirements.memoryTypeBits, handle);

        VkImportMemoryWin32HandleInfoKHR importInfo = new()
        {
            handleType = VkExternalMemoryHandleTypeFlags.D3D11Texture,
            handle = handle,
        };

        // 外部导入必须使用专用分配：先挂 DedicatedAllocateInfo，再把导入描述接到专用分配之后。
        VkMemoryDedicatedAllocateInfo dedicatedInfo = new()
        {
            pNext = &importInfo,
            image = image,
        };

        VkMemoryAllocateInfo allocateInfo = new()
        {
            pNext = &dedicatedInfo,
            allocationSize = requirements.size,
            memoryTypeIndex = FindMemoryTypeIndex(compatibleBits),
        };

        VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory), "导入共享纹理内存失败。");
        return memory;
    }

    // 查询 NT 句柄允许的内存类型掩码并与图像需求求交集；交集为空说明该句柄无法被本设备映射，直接报错而不尝试分配。
    private uint IntersectHandleMemoryTypes(uint imageMemoryTypeBits, nint handle)
    {
        VkMemoryWin32HandlePropertiesKHR handleProperties = new();
        VkResult result = _context.DeviceApi.vkGetMemoryWin32HandlePropertiesKHR(
            VkExternalMemoryHandleTypeFlags.D3D11Texture, handle, &handleProperties);

        VulkanApi.CheckResult(result, "查询共享纹理句柄的内存类型失败。");

        uint compatible = imageMemoryTypeBits & handleProperties.memoryTypeBits;
        if (compatible == 0)
        {
            throw new NotSupportedException(
                $"共享纹理句柄允许的内存类型（0x{handleProperties.memoryTypeBits:X8}）与图像需求（0x{imageMemoryTypeBits:X8}）没有交集，无法导入。");
        }

        return compatible;
    }

    private VkImageView CreateImageView(VkImage image)
    {
        VkImageSubresourceRange range = new(VkImageAspectFlags.Color, 0, 1, 0, 1);
        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = ToVkFormat(_request.Format),
            components = VkComponentMapping.Identity,
            subresourceRange = range,
        };

        VulkanApi.CheckResult(_context.DeviceApi.vkCreateImageView(in createInfo, out VkImageView view), "创建共享纹理图像视图失败。");
        return view;
    }


    private uint FindMemoryTypeIndex(uint memoryTypeBits)
    {
        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(_context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0) return (uint)i;
        }

        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) != 0) return (uint)i;
        }

        throw new NotSupportedException("未找到可导入共享纹理的设备内存类型。");
    }

    /// <summary>
    ///     <para>创建任何共享槽位前，按外部图像、二维纹理及帧缓冲的共同上限校验两轴。</para>
    ///     <para>Checks both axes against the external image, 2D texture and framebuffer limits before creating any shared slot.</para>
    /// </summary>
    internal static void ValidateExtent(VkExtent2D extent, VkExtent3D externalLimit, in VkPhysicalDeviceLimits limits)
    {
        VkExtent2D limit = VulkanImageOperations.ColorAttachmentLimit(externalLimit, limits);
        if (extent.width > limit.width || extent.height > limit.height)
            throw new SharedTextureSizeUnsupportedException($"共享目标 {extent.width}x{extent.height} 超过外部图像或帧缓冲上限 {limit.width}x{limit.height}。");
    }

    /// <summary>
    ///     <para>确认所请求的 D3D11 共享图像可按指定格式和尺寸导入。</para>
    ///     <para>Requires import support for the requested D3D11 shared image format and dimensions.</para>
    /// </summary>
    private void RequireImportableFormat(VkFormat format)
    {
        VkInstanceApi api = _context.InstanceApi;
        VkPhysicalDevice physicalDevice = _context.PhysicalDevice;

        VkPhysicalDeviceExternalImageFormatInfo externalInfo = new()
        {
            handleType = VkExternalMemoryHandleTypeFlags.D3D11Texture,
        };

        VkPhysicalDeviceImageFormatInfo2 formatInfo = new()
        {
            pNext = &externalInfo,
            format = format,
            type = VkImageType.Image2D,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
        };

        VkExternalImageFormatProperties externalProperties = new();
        VkImageFormatProperties2 properties = new() { pNext = &externalProperties };

        VkResult result = api.vkGetPhysicalDeviceImageFormatProperties2(physicalDevice, &formatInfo, &properties);
        if (result == VkResult.ErrorFormatNotSupported)
        {
            throw new NotSupportedException($"当前物理设备不支持把 {format} 作为外部共享颜色附件导入。");
        }

        VulkanApi.CheckResult(result, $"查询外部共享图像格式能力失败（{format}）。");

        VkExternalMemoryFeatureFlags features = externalProperties.externalMemoryProperties.externalMemoryFeatures;
        if ((features & VkExternalMemoryFeatureFlags.Importable) == 0)
        {
            throw new NotSupportedException(
                $"当前物理设备的 {format} 外部内存特性缺少 Importable（实际为 {features}），不能导入 D3D11 共享纹理。");
        }

        VkPhysicalDeviceProperties device = api.vkGetPhysicalDeviceProperties(physicalDevice);
        ValidateExtent(new VkExtent2D((uint)_request.PixelWidth, (uint)_request.PixelHeight),
                       properties.imageFormatProperties.maxExtent, device.limits);
    }

    private void RequireSharedDevice(GpuAdapterIdentity compositorAdapter, GpuAdapterIdentity preferredAdapter)
    {
        if (!_context.HasDevice) throw new InvalidOperationException("Vulkan 逻辑设备尚未创建，不能创建共享纹理目标。");

        if (!D3D11TextureSharing.IsAvailable)
        {
            throw new NotSupportedException("当前系统无法加载 d3d11.dll 或 dxgi.dll，不能创建 D3D11 共享纹理。");
        }

        if (!compositorAdapter.IsAny)
        {
            GpuAdapterIdentity deviceIdentity = _context.GetDeviceAdapterIdentity();
            bool matches = compositorAdapter.HasLuid
                ? deviceIdentity.HasLuid && deviceIdentity.Luid == compositorAdapter.Luid
                : deviceIdentity.HasUuid && deviceIdentity.Uuid == compositorAdapter.Uuid;
            if (!matches)
            {
                throw new NotSupportedException(
                    $"合成器适配器（LUID 0x{compositorAdapter.Luid:X16}）与当前 Vulkan 物理设备不匹配，无法共享纹理。");
            }
        }

        if (preferredAdapter.HasLuid && compositorAdapter.HasLuid && preferredAdapter.Luid != compositorAdapter.Luid)
        {
            throw new InvalidOperationException(
                $"请求的首选适配器 LUID 0x{preferredAdapter.Luid:X16} 与合成器适配器 LUID 0x{compositorAdapter.Luid:X16} 冲突。");
        }

        if (!_context.IsDeviceCompatibleForShared(compositorAdapter))
        {
            throw new NotSupportedException(
                "当前 Vulkan 逻辑设备不满足共享纹理要求：LUID 不匹配，或未启用 VK_KHR_external_memory_win32 / VK_KHR_win32_keyed_mutex 扩展。");
        }
    }

    private ulong ResolveTargetLuid(GpuAdapterIdentity compositorAdapter)
    {
        ulong luid = compositorAdapter.HasLuid ? compositorAdapter.Luid : _context.GetDeviceAdapterIdentity().Luid;
        if (luid == 0) throw new NotSupportedException("无法确定 UI 合成器适配器 LUID，不能创建 D3D11 共享纹理。");
        return luid;
    }

    private static void RequireSupportedKinds(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind)
    {
        if (handleKind is not (SharedTextureHandleKind.None or SharedTextureHandleKind.D3D11NtHandle))
        {
            throw new NotSupportedException($"共享句柄类型 {handleKind} 当前不受支持；仅支持 D3D11NtHandle。");
        }

        if (syncKind is not (SharedTextureSyncKind.None or SharedTextureSyncKind.Win32KeyedMutex))
        {
            throw new NotSupportedException($"共享同步类型 {syncKind} 当前不受支持；仅支持 Win32KeyedMutex。");
        }
    }

    private static VkFormat ToVkFormat(SharedTexturePixelFormat format) => format switch
    {
        SharedTexturePixelFormat.B8G8R8A8UNorm => VkFormat.B8G8R8A8Unorm,
        SharedTexturePixelFormat.R8G8B8A8UNorm => VkFormat.R8G8B8A8Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined shared texture pixel format."),
    };

    private SlotResources GetSlotResources(int slot)
    {
        if (!IsCreated) throw new InvalidOperationException("尚未创建共享纹理目标。");
        if ((uint)slot >= (uint)_slots.Length) throw new ArgumentOutOfRangeException(nameof(slot), slot, "槽位索引越界。");

        return _slots[slot];
    }

    private void DestroySlots(SlotResources[] slots)
    {
        for (int i = 0; i < slots.Length; i++) DestroySlot(slots[i]);
    }

    private void DestroySlot(SlotResources slot)
    {
        // 逻辑设备可能已先被销毁（登记资源由上下文在确认终态后才执行），此时 Vulkan 句柄已随之失效；
        // 但 D3D11 句柄与 NT 句柄独立于 Vulkan 设备，必须无条件释放，否则内核句柄泄漏。
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (slot.View.IsNotNull) deviceApi.vkDestroyImageView(slot.View);
            if (slot.Image.IsNotNull) deviceApi.vkDestroyImage(slot.Image);
            if (slot.Memory.IsNotNull) deviceApi.vkFreeMemory(slot.Memory);
        }

        D3D11TextureSharing.DestroySharedTexture(slot.D3D11Device, slot.D3D11Texture, slot.SharedHandle);
    }

    private sealed class SlotResources
    {
        internal SlotResources(
            VkImage image, VkImageView view, VkDeviceMemory memory,
            nint d3d11Device, nint d3d11Texture, nint sharedHandle)
        {
            Image        = image;
            View         = view;
            Memory       = memory;
            D3D11Device  = d3d11Device;
            D3D11Texture = d3d11Texture;
            SharedHandle = sharedHandle;
        }

        internal VkImage        Image        { get; }
        internal VkImageView    View         { get; }
        internal VkDeviceMemory Memory       { get; }
        internal nint           D3D11Device  { get; }
        internal nint           D3D11Texture { get; }
        internal nint           SharedHandle { get; }
    }
}
