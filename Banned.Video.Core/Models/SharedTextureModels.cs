using System.Buffers.Binary;

namespace Banned.Video.Core.Models;

/// <summary>
///     <para>视频呈现模式，决定渲染结果送往直出交换链还是外部共享纹理。</para>
///     <para>Video presentation mode deciding whether rendered output goes to the direct swapchain or an external shared texture.</para>
/// </summary>
public enum VideoPresentationMode
{
    /// <summary>
    ///     <para>直出交换链模式：渲染结果直接写入原生窗口交换链并呈现，零拷贝、最低延迟。</para>
    ///     <para>Direct swapchain mode: rendered output is written straight to the native window swapchain, zero-copy and lowest latency.</para>
    /// </summary>
    DirectSwapchain = 0,

    /// <summary>
    ///     <para>共享显存合成模式：渲染结果写入外部共享纹理，由 UI 合成器作为普通视觉层合成，消除 Airspace 遮挡。</para>
    ///     <para>Shared composition mode: rendered output is written to an external shared texture composited as an ordinary visual layer by the UI compositor, removing Airspace occlusion.</para>
    /// </summary>
    SharedComposition = 1,
}

/// <summary>
///     <para>跨 API 共享显存纹理的平台句柄类型。</para>
///     <para>Platform handle kind of a cross-API shared GPU texture.</para>
/// </summary>
public enum SharedTextureHandleKind
{
    /// <summary>
    ///     <para>未指定句柄类型；在请求中表示由引擎选择默认类型，导出的槽位不会使用该值。</para>
    ///     <para>No handle kind; in a request it asks the engine to choose the default kind, and exported slots never use this value.</para>
    /// </summary>
    None = 0,

    /// <summary>
    ///     <para>Win32 D3D11 NT 共享句柄（<c>IDXGIResource1::CreateSharedHandle</c> 导出的 <c>HANDLE</c>）。</para>
    ///     <para>Win32 D3D11 NT shared handle (a <c>HANDLE</c> exported by <c>IDXGIResource1::CreateSharedHandle</c>).</para>
    /// </summary>
    D3D11NtHandle = 1,

    /// <summary>
    ///     <para>Win32 D3D11 旧式全局共享句柄（<c>D3D11_RESOURCE_MISC_SHARED</c> 导出的 <c>HANDLE</c>）。</para>
    ///     <para>Win32 D3D11 legacy global shared handle (a <c>HANDLE</c> exported by <c>D3D11_RESOURCE_MISC_SHARED</c>).</para>
    /// </summary>
    D3D11GlobalHandle = 2,

    /// <summary>
    ///     <para>Win32 Vulkan 不透明 NT 句柄（<c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT</c>）。</para>
    ///     <para>Win32 Vulkan opaque NT handle (<c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT</c>).</para>
    /// </summary>
    VulkanOpaqueNtHandle = 3,

    /// <summary>
    ///     <para>Linux DMA-BUF 文件描述符。</para>
    ///     <para>Linux DMA-BUF file descriptor.</para>
    /// </summary>
    DmaBufFd = 4,

    /// <summary>
    ///     <para>Apple <c>IOSurfaceRef</c> 引用（macOS / iOS）。</para>
    ///     <para>Apple <c>IOSurfaceRef</c> reference (macOS / iOS).</para>
    /// </summary>
    IOSurfaceRef = 5,

    /// <summary>
    ///     <para>Android <c>AHardwareBuffer</c> 句柄。</para>
    ///     <para>Android <c>AHardwareBuffer</c> handle.</para>
    /// </summary>
    AHardwareBuffer = 6,

    /// <summary>
    ///     <para>Vulkan 不透明 POSIX 文件描述符（<c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT</c>）。</para>
    ///     <para>Vulkan opaque POSIX file descriptor (<c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT</c>).</para>
    /// </summary>
    VulkanOpaquePosixFd = 7,
}

/// <summary>
///     <para>跨 API 共享纹理消费的同步原语类型。</para>
///     <para>Synchronization primitive kind used when consuming a cross-API shared texture.</para>
/// </summary>
public enum SharedTextureSyncKind
{
    /// <summary>
    ///     <para>未指定同步类型；在请求中表示由引擎选择默认类型，导出的槽位不会使用该值。</para>
    ///     <para>No synchronization kind; in a request it asks the engine to choose the default kind, and exported slots never use this value.</para>
    /// </summary>
    None = 0,

    /// <summary>
    ///     <para>Win32 Keyed Mutex 同步（<c>VK_KHR_win32_keyed_mutex</c> 与 D3D11 keyed mutex）。</para>
    ///     <para>Win32 keyed mutex synchronization (<c>VK_KHR_win32_keyed_mutex</c> paired with a D3D11 keyed mutex).</para>
    /// </summary>
    Win32KeyedMutex = 1,

    /// <summary>
    ///     <para>Win32 可导出二元信号量同步（<c>VK_KHR_external_semaphore_win32</c>）。</para>
    ///     <para>Win32 exportable binary semaphore synchronization (<c>VK_KHR_external_semaphore_win32</c>).</para>
    /// </summary>
    VulkanOpaqueNtSemaphore = 2,

    /// <summary>
    ///     <para>Android / Linux POSIX 文件描述符信号量同步。</para>
    ///     <para>Android / Linux POSIX file descriptor semaphore synchronization.</para>
    /// </summary>
    PosixFdSemaphore = 3,

    /// <summary>
    ///     <para>Apple Metal 共享事件同步（macOS / iOS）。</para>
    ///     <para>Apple Metal shared event synchronization (macOS / iOS).</para>
    /// </summary>
    MetalSharedEvent = 4,
}

/// <summary>
///     <para>共享纹理的像素存储格式，两者均为 8-bit UNORM 四通道。</para>
///     <para>Pixel storage format of a shared texture; both are 8-bit UNORM with four channels.</para>
/// </summary>
public enum SharedTexturePixelFormat
{
    /// <summary>
    ///     <para>8-bit BGRA 顺序，每个分量按 UNORM 解释。</para>
    ///     <para>8-bit BGRA order with every component interpreted as UNORM.</para>
    /// </summary>
    B8G8R8A8UNorm = 0,

    /// <summary>
    ///     <para>8-bit RGBA 顺序，每个分量按 UNORM 解释。</para>
    ///     <para>8-bit RGBA order with every component interpreted as UNORM.</para>
    /// </summary>
    R8G8B8A8UNorm = 1,
}

/// <summary>
///     <para>用于匹配物理 GPU 适配器的标识，携带 Windows LUID 与 16 字节设备 UUID。</para>
///     <para>Physical GPU adapter identifier carrying the Windows LUID and the 16-byte device UUID.</para>
/// </summary>
/// <param name="Luid">
///     <para>8 字节 Windows 适配器 LUID；<c>0</c> 表示未知。</para>
///     <para>8-byte Windows adapter LUID; <c>0</c> means unknown.</para>
/// </param>
/// <param name="Uuid">
///     <para>16 字节设备 UUID（对应 <c>VkPhysicalDeviceIDProperties::deviceUUID</c>）；全零表示未知。</para>
///     <para>16-byte device UUID (matching <c>VkPhysicalDeviceIDProperties::deviceUUID</c>); all zeros means unknown.</para>
/// </param>
/// <remarks>
///     <para>
///         两个标识相互独立：Windows 上 LUID 是权威标识，其他平台通常只有 UUID；
///         不携带任何标识的实例（<see cref="Any" />）不匹配任何适配器。
///     </para>
///     <para>
///         The two identifiers are independent: the LUID is authoritative on Windows while other platforms usually expose only the UUID;
///         an instance carrying no identifier (<see cref="Any" />) matches no adapter.
///     </para>
/// </remarks>
public readonly record struct GpuAdapterIdentity(
    ulong   Luid,
    UInt128 Uuid)
{
    /// <summary>
    ///     <para>获取不携带任何标识的默认实例；它不匹配任何适配器，包括自身。</para>
    ///     <para>Gets the default instance carrying no identifier; it matches no adapter, including itself.</para>
    /// </summary>
    public static GpuAdapterIdentity Any => default;

    /// <summary>
    ///     <para>获取是否携带非零 LUID。</para>
    ///     <para>Gets whether a non-zero LUID is present.</para>
    /// </summary>
    public bool HasLuid => Luid != 0;

    /// <summary>
    ///     <para>获取是否携带非全零 UUID。</para>
    ///     <para>Gets whether a non-zero UUID is present.</para>
    /// </summary>
    public bool HasUuid => Uuid != UInt128.Zero;

    /// <summary>
    ///     <para>获取是否两种标识都未提供（等价于 <see cref="Any" />）。</para>
    ///     <para>Gets whether neither identifier is present (equivalent to <see cref="Any" />).</para>
    /// </summary>
    public bool IsAny => !HasLuid && !HasUuid;

    /// <summary>
    ///     <para>按 LUID 优先、UUID 回退的规则判断两个标识是否指向同一适配器。</para>
    ///     <para>Determines whether two identities refer to the same adapter, preferring the LUID and falling back to the UUID.</para>
    /// </summary>
    /// <param name="other">
    ///     <para>参与比较的另一个适配器标识。</para>
    ///     <para>The other adapter identity to compare against.</para>
    /// </param>
    /// <returns>
    ///     <para>双方 LUID 都非零时返回 LUID 是否相等；否则双方 UUID 都非零时返回 UUID 是否相等；否则返回 <see langword="false" />。</para>
    ///     <para>Returns whether the LUIDs are equal when both are non-zero; otherwise whether the UUIDs are equal when both are non-zero; otherwise <see langword="false" />.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         LUID 是 Windows 上的权威标识，因此只要双方都提供 LUID 就不再参考 UUID；
    ///         任一侧缺少可用标识时返回 <see langword="false" />，<see cref="Any" /> 不匹配任何适配器。
    ///     </para>
    ///     <para>
    ///         The LUID is authoritative on Windows, so the UUID is ignored whenever both sides provide a LUID; a missing identifier on
    ///         either side yields <see langword="false" />, and <see cref="Any" /> matches no adapter.
    ///     </para>
    /// </remarks>
    public bool Matches(GpuAdapterIdentity other)
    {
        if (HasLuid && other.HasLuid)
            return Luid == other.Luid;

        if (HasUuid && other.HasUuid)
            return Uuid == other.Uuid;

        return false;
    }

    /// <summary>
    ///     <para>从 Windows LUID 创建标识；UUID 保持未知。</para>
    ///     <para>Creates an identity from a Windows LUID; the UUID stays unknown.</para>
    /// </summary>
    /// <param name="luid">
    ///     <para>8 字节适配器 LUID；<c>0</c> 表示未知。</para>
    ///     <para>8-byte adapter LUID; <c>0</c> means unknown.</para>
    /// </param>
    /// <returns>
    ///     <para>只携带 LUID 的标识。</para>
    ///     <para>An identity carrying only the LUID.</para>
    /// </returns>
    public static GpuAdapterIdentity FromLuid(ulong luid) => new(luid, UInt128.Zero);

    /// <summary>
    ///     <para>按小端顺序把 16 字节 UUID 读入标识；LUID 保持未知。</para>
    ///     <para>Reads a 16-byte UUID in little-endian order into an identity; the LUID stays unknown.</para>
    /// </summary>
    /// <param name="uuid">
    ///     <para>恰好 16 字节的 UUID 视图。</para>
    ///     <para>UUID view with exactly 16 bytes.</para>
    /// </param>
    /// <returns>
    ///     <para>只携带 UUID 的标识；全零 UUID 等价于 <see cref="Any" />。</para>
    ///     <para>An identity carrying only the UUID; an all-zero UUID is equivalent to <see cref="Any" />.</para>
    /// </returns>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="uuid" /> 的长度不是 16。</para>
    ///     <para><paramref name="uuid" /> is not exactly 16 bytes long.</para>
    /// </exception>
    public static GpuAdapterIdentity FromUuid(ReadOnlySpan<byte> uuid)
    {
        if (uuid.Length != 16)
            throw new ArgumentException("Adapter UUID must be exactly 16 bytes long.", nameof(uuid));

        return new GpuAdapterIdentity(0, BinaryPrimitives.ReadUInt128LittleEndian(uuid));
    }
}

/// <summary>
///     <para>标识共享纹理环中某一世代的具体槽位，作为渲染帧与消费完成交还的唯一凭据。</para>
///     <para>Identifies a specific slot of a shared texture ring generation, serving as the unique handle between a rendered frame and its consumption completion.</para>
/// </summary>
/// <param name="Generation">
///     <para>槽位所属世代；每次附着或重建共享目标时递增，从 <c>1</c> 开始。</para>
///     <para>Generation owning the slot; incremented on every shared target attach or resize, starting at <c>1</c>.</para>
/// </param>
/// <param name="SlotIndex">
///     <para>槽位索引；<c>-1</c> 表示无有效槽位。</para>
///     <para>Slot index; <c>-1</c> means no valid slot.</para>
/// </param>
public readonly record struct SharedTextureFrameToken(
    long Generation,
    int  SlotIndex)
{
    /// <summary>
    ///     <para>获取表示未产出帧的无效令牌（世代 <c>0</c>、槽位 <c>-1</c>）。</para>
    ///     <para>Gets the invalid token meaning no frame was produced (generation <c>0</c>, slot <c>-1</c>).</para>
    /// </summary>
    public static SharedTextureFrameToken Invalid => new(0, -1);

    /// <summary>
    ///     <para>获取令牌是否指向有效槽位（世代大于 <c>0</c> 且槽位索引不小于 <c>0</c>）。</para>
    ///     <para>Gets whether the token refers to a valid slot (generation above <c>0</c> and a non-negative slot index).</para>
    /// </summary>
    public bool IsValid => Generation > 0 && SlotIndex >= 0;
}

/// <summary>
///     <para>附着共享纹理呈现目标的请求参数，声明尺寸、格式、首选句柄与同步类型及缓冲环大小。</para>
///     <para>Request parameters for attaching a shared texture presentation target, declaring size, format, preferred handle and sync kinds, and ring size.</para>
/// </summary>
/// <param name="PixelWidth">
///     <para>目标纹理物理宽度（像素），必须为正；上限由具体后端按设备能力判定。</para>
///     <para>Physical target texture width in pixels, which must be positive; the upper bound is decided by the backend from device capabilities.</para>
/// </param>
/// <param name="PixelHeight">
///     <para>目标纹理物理高度（像素），必须为正；上限由具体后端按设备能力判定。</para>
///     <para>Physical target texture height in pixels, which must be positive; the upper bound is decided by the backend from device capabilities.</para>
/// </param>
/// <param name="Format">
///     <para>目标纹理像素格式，仅支持 <see cref="SharedTexturePixelFormat.B8G8R8A8UNorm" /> 与 <see cref="SharedTexturePixelFormat.R8G8B8A8UNorm" />。</para>
///     <para>Target texture pixel format; only <see cref="SharedTexturePixelFormat.B8G8R8A8UNorm" /> and <see cref="SharedTexturePixelFormat.R8G8B8A8UNorm" /> are supported.</para>
/// </param>
/// <param name="PreferredHandleKind">
///     <para>首选共享句柄类型；<see cref="SharedTextureHandleKind.None" /> 表示由引擎选择默认类型。</para>
///     <para>Preferred shared handle kind; <see cref="SharedTextureHandleKind.None" /> asks the engine to choose the default kind.</para>
/// </param>
/// <param name="PreferredSyncKind">
///     <para>首选同步类型；<see cref="SharedTextureSyncKind.None" /> 表示由引擎选择默认类型。</para>
///     <para>Preferred synchronization kind; <see cref="SharedTextureSyncKind.None" /> asks the engine to choose the default kind.</para>
/// </param>
/// <param name="PreferredAdapter">
///     <para>首选物理适配器标识；<see cref="GpuAdapterIdentity.Any" /> 表示由引擎选择默认适配器。</para>
///     <para>Preferred physical adapter identity; <see cref="GpuAdapterIdentity.Any" /> asks the engine to choose the default adapter.</para>
/// </param>
/// <param name="BufferCount">
///     <para>共享纹理环的槽位数量，允许范围为 <c>[2, 4]</c>，默认 <c>3</c>。</para>
///     <para>Number of slots in the shared texture ring, allowed within <c>[2, 4]</c>, defaulting to <c>3</c>.</para>
/// </param>
/// <remarks>
///     <para>
///         本类型没有未设置豁免：<c>default</c> 实例的宽高为零，<see cref="Validate" /> 一律抛出且异常指向
///         <see cref="PixelWidth" />。已定义但本平台或本驱动不可用的句柄与同步组合不属于本方法判断范围。
///     </para>
///     <para>
///         This type has no unset exemption: the <c>default</c> instance has zero dimensions, so <see cref="Validate" /> always throws
///         naming <see cref="PixelWidth" />. Defined handle and sync combinations that the current platform or driver does not support are
///         outside the scope of this method.
///     </para>
/// </remarks>
public readonly record struct SharedTextureTargetRequest(
    int                      PixelWidth,
    int                      PixelHeight,
    SharedTexturePixelFormat Format              = SharedTexturePixelFormat.B8G8R8A8UNorm,
    SharedTextureHandleKind  PreferredHandleKind = SharedTextureHandleKind.None,
    SharedTextureSyncKind    PreferredSyncKind   = SharedTextureSyncKind.None,
    GpuAdapterIdentity       PreferredAdapter    = default,
    int                      BufferCount         = 3)
{
    /// <summary>
    ///     <para>按声明顺序依次校验尺寸、缓冲数量、像素格式、首选句柄类型与首选同步类型。</para>
    ///     <para>Validates dimensions, buffer count, pixel format, preferred handle kind, and preferred sync kind in that order.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         校验顺序固定为 <see cref="PixelWidth" /> → <see cref="PixelHeight" /> → <see cref="BufferCount" /> →
    ///         <see cref="Format" /> → <see cref="PreferredHandleKind" /> → <see cref="PreferredSyncKind" />，多字段同时非法时报告最先声明者。
    ///         本方法只拒绝未定义枚举值与越界数值，不做平台可用性判断；已定义但当前平台不可用的组合由
    ///         <c>ISharedTextureRenderEngine.IsSharedTextureSupported</c> 在运行时回答。尺寸不设上限，由具体后端在附着时按设备能力判定。
    ///     </para>
    ///     <para>
    ///         The validation order is fixed as <see cref="PixelWidth" />, <see cref="PixelHeight" />, <see cref="BufferCount" />,
    ///         <see cref="Format" />, <see cref="PreferredHandleKind" />, then <see cref="PreferredSyncKind" />, reporting the earliest declared
    ///         field when several are invalid at once. This method rejects only undefined enum values and out-of-range numbers and makes no
    ///         platform availability judgement; defined combinations unavailable on the current platform are answered at runtime by
    ///         <c>ISharedTextureRenderEngine.IsSharedTextureSupported</c>. Dimensions have no upper bound here and are judged by the backend
    ///         against device capabilities at attach time.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正、缓冲数量不在 <c>[2, 4]</c>、像素格式未定义、首选句柄类型或首选同步类型未定义。</para>
    ///     <para>Width or height is non-positive, the buffer count is outside <c>[2, 4]</c>, the pixel format is undefined, or the preferred handle or sync kind is undefined.</para>
    /// </exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PixelHeight);

        if (BufferCount is < 2 or > 4)
            throw new ArgumentOutOfRangeException(nameof(BufferCount), BufferCount, "Buffer count must be within [2, 4].");

        if (Format is not (SharedTexturePixelFormat.B8G8R8A8UNorm or SharedTexturePixelFormat.R8G8B8A8UNorm))
            throw new ArgumentOutOfRangeException(nameof(Format), Format, "Undefined shared texture pixel format.");

        if (PreferredHandleKind is < SharedTextureHandleKind.None or > SharedTextureHandleKind.VulkanOpaquePosixFd)
            throw new ArgumentOutOfRangeException(nameof(PreferredHandleKind), PreferredHandleKind, "Undefined shared texture handle kind.");

        if (PreferredSyncKind is < SharedTextureSyncKind.None or > SharedTextureSyncKind.MetalSharedEvent)
            throw new ArgumentOutOfRangeException(nameof(PreferredSyncKind), PreferredSyncKind, "Undefined shared texture sync kind.");
    }
}

/// <summary>
///     <para>引擎导出给 UI 合成器的共享纹理槽位描述，包含图像导入与消费同步所需的信息。</para>
///     <para>Shared texture slot exported to the UI compositor with the information needed for image import and consumer synchronization.</para>
/// </summary>
/// <param name="SlotIndex">
///     <para>槽位索引，从 <c>0</c> 开始。</para>
///     <para>Zero-based slot index.</para>
/// </param>
/// <param name="TextureHandle">
///     <para>可被消费者导入的原生纹理句柄；Vulkan POSIX FD 为非负值，其他句柄为非零值。</para>
///     <para>Native texture handle importable by the consumer. Vulkan POSIX FDs are non-negative and other handles are nonzero.</para>
/// </param>
/// <param name="HandleKind">
///     <para>纹理句柄类型；导出的槽位不会为 <see cref="SharedTextureHandleKind.None" />。</para>
///     <para>Texture handle kind; exported slots never report <see cref="SharedTextureHandleKind.None" />.</para>
/// </param>
/// <param name="Format">
///     <para>该槽位纹理的像素格式。</para>
///     <para>Pixel format of the slot texture.</para>
/// </param>
/// <param name="PixelWidth">
///     <para>该槽位纹理的物理宽度（像素）。</para>
///     <para>Physical width of the slot texture in pixels.</para>
/// </param>
/// <param name="PixelHeight">
///     <para>该槽位纹理的物理高度（像素）。</para>
///     <para>Physical height of the slot texture in pixels.</para>
/// </param>
/// <param name="ConsumerAcquireKey">
///     <para>消费者侧获取键，直接传给 UI 合成器的 Keyed Mutex 提交调用；非 Keyed Mutex 同步时为 <c>0</c>。</para>
///     <para>Consumer-side acquire key passed to the UI compositor keyed mutex submission call; <c>0</c> for non-keyed-mutex synchronization.</para>
/// </param>
/// <param name="ConsumerReleaseKey">
///     <para>消费者侧释放键，直接传给 UI 合成器的 Keyed Mutex 提交调用；非 Keyed Mutex 同步时为 <c>0</c>。</para>
///     <para>Consumer-side release key passed to the UI compositor keyed mutex submission call; <c>0</c> for non-keyed-mutex synchronization.</para>
/// </param>
/// <param name="MemoryAllocationSize">
///     <para>导出的 Vulkan 图像内存分配大小（字节）。</para>
///     <para>Size in bytes of the exported Vulkan image memory allocation.</para>
/// </param>
/// <param name="MemoryAllocationOffset">
///     <para>图像在导出内存分配内的绑定偏移（字节）。</para>
///     <para>Image binding offset in bytes within the exported memory allocation.</para>
/// </param>
/// <param name="IsDedicatedAllocation">
///     <para>导出的内存是否为图像专用分配。</para>
///     <para>Whether the exported memory is dedicated to the image.</para>
/// </param>
/// <param name="VulkanImageLayout">
///     <para>Vulkan 图像移交消费者时的原生布局枚举值。</para>
///     <para>Native Vulkan image layout value at consumer handoff.</para>
/// </param>
/// <param name="ConsumerWaitSemaphoreHandle">
///     <para>引擎渲染完成后发出信号、消费者读取前等待的信号量 FD。</para>
///     <para>Semaphore FD signaled when rendering completes and waited on before consumer reads.</para>
/// </param>
/// <param name="ConsumerSignalSemaphoreHandle">
///     <para>消费者完成读取后发出信号、引擎复用槽位前等待的信号量 FD。</para>
///     <para>Semaphore FD signaled after consumer reads and waited on before the engine reuses the slot.</para>
/// </param>
/// <remarks>
///     <para>
///         <see cref="ConsumerAcquireKey" /> 与 <see cref="ConsumerReleaseKey" /> 是消费者（UI 合成器）侧的键，宿主把它们原样传给
///         Avalonia 的 <c>UpdateWithKeyedMutexAsync(importedImage, acquireKey, releaseKey)</c>；引擎侧
///         <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> 使用与这两个键反向的 Acquire / Release 键。非 KeyedMutex 同步时两键均为 <c>0</c>。
///     </para>
///     <para>
///         <see cref="ConsumerAcquireKey" /> and <see cref="ConsumerReleaseKey" /> are consumer-side (UI compositor) keys that hosts pass
///         unchanged to Avalonia's <c>UpdateWithKeyedMutexAsync(importedImage, acquireKey, releaseKey)</c>; the engine-side
///         <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> uses the opposite Acquire and Release keys. Both keys are <c>0</c> for
///         non-keyed-mutex synchronization.
///     </para>
///     <para>Vulkan POSIX FD 由获取导出的调用方持有，成功导入后移交，未移交的 FD 由调用方关闭。</para>
///     <para>The export caller owns Vulkan POSIX FDs until successful import and closes any FDs whose ownership was not transferred.</para>
/// </remarks>
public readonly record struct SharedTextureSlotExport(
    int                      SlotIndex,
    nint                     TextureHandle,
    SharedTextureHandleKind  HandleKind,
    SharedTexturePixelFormat Format,
    int                      PixelWidth,
    int                      PixelHeight,
    int                      ConsumerAcquireKey,
    int                      ConsumerReleaseKey,
    ulong                    MemoryAllocationSize = 0,
    ulong                    MemoryAllocationOffset = 0,
    bool                     IsDedicatedAllocation = false,
    int                      VulkanImageLayout = 0,
    nint                     ConsumerWaitSemaphoreHandle = 0,
    nint                     ConsumerSignalSemaphoreHandle = 0)
{
    /// <summary>
    ///     <para>检查槽位索引与纹理句柄。Vulkan POSIX FD 另需两个有效的信号量 FD 和正数内存分配大小。</para>
    ///     <para>Checks the slot index and texture handle. Vulkan POSIX FDs also require two valid semaphore FDs and a positive allocation size.</para>
    /// </summary>
    public bool IsValid => SlotIndex >= 0 && (HandleKind == SharedTextureHandleKind.VulkanOpaquePosixFd
        ? TextureHandle >= 0 &&
          ConsumerWaitSemaphoreHandle >= 0 &&
          ConsumerSignalSemaphoreHandle >= 0 &&
          MemoryAllocationSize > 0
        : TextureHandle != 0);
}
