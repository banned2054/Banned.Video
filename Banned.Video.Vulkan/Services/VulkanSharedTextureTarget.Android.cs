using Banned.Video.Core.Models;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

internal sealed unsafe partial class VulkanSharedTextureTarget
{
    private static long _androidSerial;
    private int _nextAndroidSlot;
    private bool _missingFence;
    private readonly AndroidInterop _android = AndroidInterop.Instance;

    /// <summary>
    ///     <para>绑定 Android 同步与缓冲区操作。</para>
    ///     <para>Binds Android synchronization and buffer operations.</para>
    /// </summary>
    internal VulkanSharedTextureTarget(VulkanContext context, AndroidInterop android) : this(context) => _android = android;

    /// <summary>
    ///     <para>集中一次性描述符的原生交接，便于独立验证所有权和失败回滚。</para>
    ///     <para>Isolates native descriptor transfers for independent ownership and rollback checks.</para>
    /// </summary>
    internal class AndroidInterop
    {
        internal static readonly AndroidInterop Instance = new();

        /// <summary>
        ///     <para>验证外部格式并分配独立的 Android 槽。</para>
        ///     <para>Checks the external format and allocates an independent Android slot.</para>
        /// </summary>
        internal virtual SlotResources Allocate(VulkanSharedTextureTarget target, int index, uint width, uint height)
        {
            if (index == 0) target.RequireExternalFormat(ToVkFormat(target._request.Format));
            return target.CreateAndroidSlot(width, height);
        }

        /// <summary>
        ///     <para>复制待导入的消费栅栏。</para>
        ///     <para>Duplicates the consumer fence for import.</para>
        /// </summary>
        internal virtual int Duplicate(int fd) => DuplicateFd(fd);

        /// <summary>
        ///     <para>关闭未移交的描述符。</para>
        ///     <para>Closes an untransferred descriptor.</para>
        /// </summary>
        internal virtual void Close(int fd) => CloseLibcFd(fd);

        /// <summary>
        ///     <para>释放 AHB 引用。</para>
        ///     <para>Releases the AHB reference.</para>
        /// </summary>
        internal virtual void Release(nint buffer) => ReleaseBuffer(buffer);

        /// <summary>
        ///     <para>按分离期限等待消费完成。</para>
        ///     <para>Waits for consumption until the detach deadline.</para>
        /// </summary>
        internal virtual void Wait(int fd, long deadline) => WaitForConsumerFence(fd, deadline);

        /// <summary>
        ///     <para>仅在驱动导入成功时转移副本所有权。</para>
        ///     <para>Transfers ownership of the duplicate only on successful driver import.</para>
        /// </summary>
        internal virtual VkResult Import(VulkanContext context, VkImportSemaphoreFdInfoKHR import) =>
            context.DeviceApi.vkImportSemaphoreFdKHR(&import);

        /// <summary>
        ///     <para>导出一次性生产栅栏。</para>
        ///     <para>Exports the one-shot producer fence.</para>
        /// </summary>
        internal virtual VkResult Export(VulkanContext context, VkSemaphoreGetFdInfoKHR info, out int fd)
        {
            int resultFd = -1;
            VkResult result = context.DeviceApi.vkGetSemaphoreFdKHR(&info, &resultFd);
            fd = resultFd;
            return result;
        }
    }

    /// <summary>
    ///     <para>对应 NDK 的单层 RGBA8 硬件缓冲区描述。</para>
    ///     <para>Matches the NDK descriptor for a single-layer RGBA8 hardware buffer.</para>
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDescriptor
    {
        internal uint Width, Height, Layers, Format;
        internal ulong Usage;
        internal uint Stride, Reserved;
        internal ulong ReservedLong;
    }

    /// <summary>
    ///     <para>分配原生缓冲区。</para>
    ///     <para>Allocates a native buffer.</para>
    /// </summary>
    [LibraryImport("libandroid.so", EntryPoint = "AHardwareBuffer_allocate")]
    private static partial int AllocateBuffer(in BufferDescriptor descriptor, out nint buffer);

    /// <summary>
    ///     <para>取得实际分配参数。</para>
    ///     <para>Retrieves actual allocation parameters.</para>
    /// </summary>
    [LibraryImport("libandroid.so", EntryPoint = "AHardwareBuffer_describe")]
    private static partial void DescribeBuffer(nint buffer, out BufferDescriptor descriptor);

    /// <summary>
    ///     <para>释放生产端引用。</para>
    ///     <para>Releases the producer reference.</para>
    /// </summary>
    [LibraryImport("libandroid.so", EntryPoint = "AHardwareBuffer_release")]
    private static partial void ReleaseBuffer(nint buffer);

    /// <summary>
    ///     <para>检查实际 RGBA8 颜色附件能否导入。</para>
    ///     <para>Checks importability of the RGBA8 color attachment.</para>
    /// </summary>
    internal static bool SupportsAndroidImage(VkInstanceApi api, VkPhysicalDevice device)
    {
        VkPhysicalDeviceExternalImageFormatInfo external = new() { handleType = VkExternalMemoryHandleTypeFlags.AndroidHardwareBufferAndroid };
        VkPhysicalDeviceImageFormatInfo2 info = new()
        {
            pNext = &external,
            format = ToVkFormat(SharedTexturePixelFormat.R8G8B8A8UNorm),
            type = VkImageType.Image2D,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
        };
        VkExternalImageFormatProperties memory = new();
        VkImageFormatProperties2 properties = new() { pNext = &memory };
        VkResult result = api.vkGetPhysicalDeviceImageFormatProperties2(device, &info, &properties);
        if (result == VkResult.ErrorFormatNotSupported) return false;
        VulkanApi.CheckResult(result, "查询 Android 外部图像能力失败。");
        return (memory.externalMemoryProperties.externalMemoryFeatures & VkExternalMemoryFeatureFlags.Importable) != 0;
    }

    /// <summary>
    ///     <para>建立独立于公开槽数限制的 Android 目标。</para>
    ///     <para>Creates an Android target independently of the public slot count limits.</para>
    /// </summary>
    internal void CreateAndroid(SharedTextureTargetRequest request, long generation)
    {
        _request = request;
        _ring = SharedTextureSlotRing.StartingAt(request.BufferCount, generation);
        _slots = CreateSlots((uint)request.PixelWidth, (uint)request.PixelHeight);
        _created = true;
    }

    /// <summary>
    ///     <para>导入专用 AHB 内存并创建常驻图像与信号量。</para>
    ///     <para>Imports dedicated AHB memory and creates persistent image and semaphores.</para>
    /// </summary>
    private SlotResources CreateAndroidSlot(uint width, uint height)
    {
        VkDeviceApi api = _context.DeviceApi;
        BufferDescriptor descriptor = new()
        {
            Width = width, Height = height, Layers = 1, Format = 1,
            Usage = (1UL << 8) | (1UL << 9), // GPU_SAMPLED_IMAGE 与 GPU_COLOR_OUTPUT
        };
        int result = AllocateBuffer(descriptor, out nint buffer);
        if (result != 0) throw new NotSupportedException($"AHardwareBuffer_allocate({width}×{height}, RGBA8, 0x300): {result}");

        VkImage image = default;
        VkImageView view = default;
        VkDeviceMemory memory = default;
        VkSemaphore ready = default;
        VkSemaphore done = default;
        try
        {
            DescribeBuffer(buffer, out BufferDescriptor actual);
            if (actual.Width != width ||
                actual.Height != height ||
                actual.Layers != 1 ||
                actual.Format != descriptor.Format ||
                (actual.Usage & descriptor.Usage) != descriptor.Usage)
            {
                throw new NotSupportedException($"AHB {actual.Width}×{actual.Height}×{actual.Layers}, format={actual.Format}, usage={actual.Usage:X}");
            }

            VkAndroidHardwareBufferFormatPropertiesANDROID format = new();
            VkAndroidHardwareBufferPropertiesANDROID properties = new() { pNext = &format };
            VulkanApi.CheckResult(api.vkGetAndroidHardwareBufferPropertiesANDROID(buffer, &properties), "查询 AHB 属性失败。");
            if (format.format != ToVkFormat(_request.Format)) throw new NotSupportedException($"AHB format={format.format}");

            // AHB 图像绑定前不能查询普通图像内存需求。
            image = CreateExternalImage(width, height);
            VkImportAndroidHardwareBufferInfoANDROID import = new() { buffer = buffer };
            VkMemoryDedicatedAllocateInfo dedicated = new() { image = image, pNext = &import };
            VkMemoryAllocateInfo allocation = new()
            {
                pNext = &dedicated,
                allocationSize = properties.allocationSize,
                memoryTypeIndex = FindMemoryTypeIndex(properties.memoryTypeBits),
            };
            VulkanApi.CheckResult(api.vkAllocateMemory(&allocation, out VkDeviceMemory allocated), "导入 AHB 内存失败。");
            memory = allocated;
            VulkanApi.CheckResult(api.vkBindImageMemory(image, memory, 0), "绑定 AHB 失败。");
            view = CreateImageView(image);

            VkExportSemaphoreCreateInfo export = new() { handleTypes = VkExternalSemaphoreHandleTypeFlags.SyncFD };
            VkSemaphoreCreateInfo info = new() { pNext = &export };
            VulkanApi.CheckResult(api.vkCreateSemaphore(in info, out VkSemaphore semaphore), "创建生产信号量失败。");
            ready = semaphore;
            info.pNext = null;
            VulkanApi.CheckResult(api.vkCreateSemaphore(in info, out semaphore), "创建消费信号量失败。");
            done = semaphore;
            return new SlotResources(image, view, memory, 0, 0, buffer)
            {
                RenderComplete = ready,
                ConsumerDone = done,
                AllocationSize = properties.allocationSize,
            };
        }
        catch
        {
            if (done.IsNotNull) api.vkDestroySemaphore(done);
            if (ready.IsNotNull) api.vkDestroySemaphore(ready);
            if (view.IsNotNull) api.vkDestroyImageView(view);
            if (image.IsNotNull) api.vkDestroyImage(image);
            if (memory.IsNotNull) api.vkFreeMemory(memory);
            ReleaseBuffer(buffer);
            throw;
        }
    }

    /// <summary>
    ///     <para>复制消费栅栏以便提交失败后仍能排空。</para>
    ///     <para>Duplicates the consumer fence to preserve drain capability on submit failure.</para>
    /// </summary>
    [LibraryImport("libc.so", EntryPoint = "dup")]
    private static partial int DuplicateFd(int fd);

    /// <summary>
    ///     <para>关闭已移交的描述符。</para>
    ///     <para>Closes a transferred descriptor.</para>
    /// </summary>
    internal static void CloseAndroidFd(int fd) => CloseLibcFd(fd);

    /// <summary>
    ///     <para>仅将消费栅栏的副本临时导入二值信号量。</para>
    ///     <para>Temporarily imports a copy of the consumer fence into a binary semaphore.</para>
    /// </summary>
    internal VkResult ImportDoneFence(int index, out bool skipWait)
    {
        SlotResources slot = _slots[index];
        skipWait = slot.DoneFd < 0;
        if (skipWait) return VkResult.Success;

        int fd = _android.Duplicate(slot.DoneFd);
        if (fd < 0) return VkResult.ErrorTooManyObjects;
        VkImportSemaphoreFdInfoKHR import = new()
        {
            semaphore = slot.ConsumerDone,
            flags = VkSemaphoreImportFlags.Temporary,
            handleType = VkExternalSemaphoreHandleTypeFlags.SyncFD,
            fd = fd,
        };
        try
        {
            VkResult result = _android.Import(_context, import);
            if (result == VkResult.Success) fd = -1;
            return result;
        }
        finally
        {
            if (fd >= 0) _android.Close(fd);
        }
    }

    /// <summary>
    ///     <para>队列已接管消费等待，允许领取本次生产栅栏。</para>
    ///     <para>Allows taking the ready fence once the queue owns the consumer wait.</para>
    /// </summary>
    internal void PublishAndroid(int index)
    {
        SlotResources slot = _slots[index];
        // 复用前已确认同槽上次提交完成。本次等待保留原件，设备丢失时仍能独立验证 GLES。
        if (slot.SubmittedDoneFd >= 0) _android.Close(slot.SubmittedDoneFd);
        slot.SubmittedDoneFd = slot.DoneFd;
        slot.DoneFd = -1;
        slot.Published = true;
    }

    /// <summary>
    ///     <para>导出一次性生产栅栏并登记跨引擎唯一序号。</para>
    ///     <para>Exports a one-shot ready fence and assigns a serial unique across engines.</para>
    /// </summary>
    internal VkResult TakeAndroidFence(SharedTextureFrameToken token, out long serial, out int readyFd)
    {
        serial = 0;
        readyFd = -1;
        if (token.Generation != _ring.Generation || (uint)token.SlotIndex >= _slots.Length) return VkResult.ErrorUnknown;
        SlotResources slot = _slots[token.SlotIndex];
        if (!slot.Published) return VkResult.ErrorUnknown;

        VkSemaphoreGetFdInfoKHR info = new() { semaphore = slot.RenderComplete, handleType = VkExternalSemaphoreHandleTypeFlags.SyncFD };
        VkResult result = _android.Export(_context, info, out int fd);
        // 原生调用抛异常时仍允许分离流程撤销未领取的帧。
        slot.Published = false;
        if (result != VkResult.Success)
        {
            CompleteFrame(token, false);
            return result;
        }
        serial = slot.Serial = Interlocked.Increment(ref _androidSerial);
        readyFd = fd;
        return VkResult.Success;
    }

    /// <summary>
    ///     <para>核对代次和序号，拒绝旧回调覆盖新帧。</para>
    ///     <para>Checks generation and serial to prevent stale callbacks from replacing newer frames.</para>
    /// </summary>
    internal bool ReturnAndroid(SharedTextureFrameToken token, long serial, bool sampled, int fd)
    {
        try
        {
            return CompleteAndroid(token, serial, sampled, ref fd);
        }
        finally
        {
            if (fd >= 0) _android.Close(fd);
        }
    }

    /// <summary>
    ///     <para>仅在当前帧已采样时保留消费栅栏。</para>
    ///     <para>Retains the consumer fence only for a sampled current frame.</para>
    /// </summary>
    private bool CompleteAndroid(SharedTextureFrameToken token, long serial, bool sampled, ref int fd)
    {
        if (token.Generation != _ring.Generation || (uint)token.SlotIndex >= _slots.Length || serial <= 0) return true;
        SlotResources slot = _slots[token.SlotIndex];
        if (slot.Serial != serial) return true;
        slot.Serial = 0;
        if (sampled && fd < 0)
        {
            _missingFence = true;
            CompleteFrame(token, false);
            return false;
        }

        if (sampled)
        {
            slot.DoneFd = fd;
            fd = -1;
        }
        CompleteFrame(token, true);
        return true;
    }

    /// <summary>
    ///     <para>分离时撤销尚未领取的帧。</para>
    ///     <para>Revokes unclaimed frames on detach.</para>
    /// </summary>
    internal void RevokeAndroid()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Published) continue;
            _slots[i].Published = false;
            CompleteFrame(new SharedTextureFrameToken(_ring.Generation, i), false);
        }
    }

    /// <summary>
    ///     <para>对应原生 pollfd。</para>
    ///     <para>Matches native pollfd.</para>
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int Fd;
        internal short Events, Returned;
    }

    /// <summary>
    ///     <para>有界等待同步文件。</para>
    ///     <para>Waits for a sync file with a timeout.</para>
    /// </summary>
    [LibraryImport("libc.so", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollDescriptor descriptor, nuint count, int timeout);

    /// <summary>
    ///     <para>分离前独立确认已提交和待提交的消费栅栏，共用一个截止时间。</para>
    ///     <para>Checks queued and pending consumer fences independently against one detach deadline.</para>
    /// </summary>
    internal void DrainAndroid()
    {
        if (_missingFence) throw new InvalidOperationException("缺少 Android 消费栅栏，保留共享目标。");
        long deadline = Environment.TickCount64 + 2000;
        foreach (SlotResources slot in _slots)
        {
            if (slot.SubmittedDoneFd >= 0) _android.Wait(slot.SubmittedDoneFd, deadline);
            if (slot.DoneFd >= 0) _android.Wait(slot.DoneFd, deadline);
        }
    }

    /// <summary>
    ///     <para>仅接受可读事件，中断后按剩余时间重试。</para>
    ///     <para>Accepts only readability and retries interrupted waits within the remaining time.</para>
    /// </summary>
    private static void WaitForConsumerFence(int fd, long deadline)
    {
        if (fd < 0) return;
        const int eintr = 4;
        const short pollIn = 1, pollInvalid = 32;
        PollDescriptor descriptor = new() { Fd = fd, Events = pollIn };
        while (true)
        {
            int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            int result = Poll(ref descriptor, 1, remaining);
            if (result > 0)
            {
                if (descriptor.Returned == pollIn) return;
                if ((descriptor.Returned & pollInvalid) != 0)
                    throw new InvalidOperationException($"Android 消费栅栏 FD {fd} 无效。");
                throw new InvalidOperationException($"Android 消费栅栏 FD {fd} 异常，revents=0x{descriptor.Returned:X}。");
            }
            if (result < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != eintr) throw new InvalidOperationException($"Android 消费栅栏 FD {fd} poll 失败，errno={error}。");
                if (Environment.TickCount64 < deadline) continue;
            }
            throw new InvalidOperationException($"等待 Android 消费栅栏 FD {fd} 超时。");
        }
    }
}
