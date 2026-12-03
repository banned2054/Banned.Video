using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>管理两个帧槽的 CommandPool、CommandBuffer、提交 Fence 与图像获取 Semaphore，实现帧间 CPU/GPU 重叠。</para>
///     <para>Manages per-frame-slot command pools, command buffers, submit fences and image-acquire semaphores, overlapping CPU and GPU work across two frames in flight.</para>
/// </summary>
/// <remarks>
///     <para>
///         每个帧槽独占 CommandPool 与 CommandBuffer，因此重置录制不会影响另一槽仍在执行的工作。
///         呈现 Semaphore 按 Swapchain 图像索引分配并归 <see cref="VulkanSwapchain" /> 持有，本类型只负责图像可用信号。
///     </para>
///     <para>
///         Each frame slot owns its command pool and command buffer, so resetting a recording never disturbs work still
///         executing in the other slot. Present semaphores are allocated per swapchain image and owned by
///         <see cref="VulkanSwapchain" />; this type only signals image availability.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanFrameSync : IDisposable
{
    /// <summary>
    ///     <para>帧槽数量（2 Frames in Flight）。</para>
    ///     <para>The number of frame slots (2 frames in flight).</para>
    /// </summary>
    internal const int FrameSlotCount = 2;

    private readonly VulkanContext _context;
    private readonly VkCommandPool[] _commandPools = new VkCommandPool[FrameSlotCount];
    private readonly VkCommandBuffer[] _commandBuffers = new VkCommandBuffer[FrameSlotCount];
    private readonly VkFence[] _inFlightFences = new VkFence[FrameSlotCount];
    private readonly VkSemaphore[] _imageAvailableSemaphores = new VkSemaphore[FrameSlotCount];
    private bool _disposed;

    /// <summary>
    ///     <para>在已创建逻辑设备的上下文中分配两套帧槽同步对象。</para>
    ///     <para>Allocates two frame-slot synchronization sets in a context that already owns a logical device.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <exception cref="Vortice.Vulkan.VkException">
    ///     <para>命令池、命令缓冲、Fence 或 Semaphore 创建失败。</para>
    ///     <para>Creation of a command pool, command buffer, fence or semaphore failed.</para>
    /// </exception>
    internal VulkanFrameSync(VulkanContext context)
    {
        _context = context;
        VkDeviceApi deviceApi = context.DeviceApi;

        VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
            queueFamilyIndex = context.GraphicsQueueFamily,
        };

        try
        {
            VkSemaphoreCreateInfo semaphoreInfo = new();
            VkFenceCreateInfo fenceInfo = new() { flags = VkFenceCreateFlags.Signaled };

            for (int slot = 0; slot < FrameSlotCount; slot++)
            {
                VkCommandPool pool = VkCommandPool.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateCommandPool(in poolInfo, out pool), "创建帧槽 CommandPool 失败。");
                _commandPools[slot] = pool;

                VkCommandBufferAllocateInfo allocateInfo = new()
                {
                    commandPool = pool,
                    level = VkCommandBufferLevel.Primary,
                    commandBufferCount = 1,
                };

                VkCommandBuffer commandBuffer = VkCommandBuffer.Null;
                VkCommandBuffer* commandBufferSlot = &commandBuffer;
                VulkanApi.CheckResult(
                    deviceApi.vkAllocateCommandBuffers(&allocateInfo, commandBufferSlot), "分配帧槽 CommandBuffer 失败。");
                _commandBuffers[slot] = commandBuffer;

                VkFence fence = VkFence.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateFence(in fenceInfo, out fence), "创建帧槽 Fence 失败。");
                _inFlightFences[slot] = fence;

                VkSemaphore semaphore = VkSemaphore.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateSemaphore(in semaphoreInfo, out semaphore), "创建图像获取 Semaphore 失败。");
                _imageAvailableSemaphores[slot] = semaphore;
            }
        }
        catch
        {
            // 部分创建失败同样走统一销毁路径，调用方无需区分已完成到第几个槽。
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>获取指定帧槽等待图像获取 Semaphore 后的提交 Fence。</para>
    ///     <para>Gets the submit fence of the specified frame slot that follows its image-acquire semaphore wait.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 或 1。</para>
    ///     <para>The frame slot index, either 0 or 1.</para>
    /// </param>
    internal VkFence InFlightFence(int slot) => _inFlightFences[slot];

    /// <summary>
    ///     <para>获取指定帧槽用于录制本帧命令的 CommandBuffer。</para>
    ///     <para>Gets the command buffer used to record the current frame in the specified slot.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 或 1。</para>
    ///     <para>The frame slot index, either 0 or 1.</para>
    /// </param>
    internal VkCommandBuffer CommandBuffer(int slot) => _commandBuffers[slot];

    /// <summary>
    ///     <para>获取指定帧槽的图像获取 Semaphore，由 <c>vkAcquireNextImageKHR</c> 发信号。</para>
    ///     <para>Gets the image-acquire semaphore of the specified slot, signalled by <c>vkAcquireNextImageKHR</c>.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 或 1。</para>
    ///     <para>The frame slot index, either 0 or 1.</para>
    /// </param>
    internal VkSemaphore ImageAvailableSemaphore(int slot) => _imageAvailableSemaphores[slot];

    /// <summary>
    ///     <para>等待指定帧槽上一次提交完成（无超时），复用该槽 CommandBuffer 与图像获取 Semaphore 前必须调用；本方法不重置 Fence。</para>
    ///     <para>Waits without timeout for the previous submission of the slot; it must be called before reusing the slot's command buffer and image-acquire semaphore, and it does not reset the fence.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 或 1。</para>
    ///     <para>The frame slot index, either 0 or 1.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>等待 Fence 失败，通常意味着设备丢失。</para>
    ///     <para>Waiting on the fence failed, typically because the device was lost.</para>
    /// </exception>
    internal void WaitForFrame(int slot)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        VkResult waitResult = deviceApi.vkWaitForFences(_inFlightFences[slot], true, ulong.MaxValue);
        if (waitResult != VkResult.Success)
        {
            throw new InvalidOperationException($"等待帧槽 {slot} 的 Fence 失败：{waitResult}。");
        }
    }

    /// <summary>
    ///     <para>重置指定帧槽的提交 Fence；必须在录制成功且紧邻 <c>vkQueueSubmit</c> 之前调用，使获取或录制失败不会留下已重置的 Fence。</para>
    ///     <para>Resets the slot's submit fence; call it after recording succeeds and immediately before <c>vkQueueSubmit</c> so an acquire or recording failure never leaves a reset fence behind.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧槽索引，取值 0 或 1。</para>
    ///     <para>The frame slot index, either 0 or 1.</para>
    /// </param>
    /// <returns>
    ///     <para>底层 <c>vkResetFences</c> 的结果。</para>
    ///     <para>The result of the underlying <c>vkResetFences</c>.</para>
    /// </returns>
    internal VkResult ResetFence(int slot) => _context.DeviceApi.vkResetFences(_inFlightFences[slot]);

    /// <summary>
    ///     <para>按 Fence、图像获取 Semaphore、CommandBuffer、CommandPool 的顺序销毁两个帧槽的全部同步对象。</para>
    ///     <para>Destroys all synchronization objects of both frame slots in fence, acquire semaphore, command buffer and command pool order.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_context.HasDevice) return;

        VkDeviceApi deviceApi = _context.DeviceApi;

        for (int slot = 0; slot < FrameSlotCount; slot++)
        {
            if (_inFlightFences[slot].IsNotNull)
            {
                deviceApi.vkDestroyFence(_inFlightFences[slot]);
                _inFlightFences[slot] = VkFence.Null;
            }

            if (_imageAvailableSemaphores[slot].IsNotNull)
            {
                deviceApi.vkDestroySemaphore(_imageAvailableSemaphores[slot]);
                _imageAvailableSemaphores[slot] = VkSemaphore.Null;
            }

            if (_commandBuffers[slot].IsNotNull)
            {
                deviceApi.vkFreeCommandBuffers(_commandPools[slot], _commandBuffers[slot]);
                _commandBuffers[slot] = VkCommandBuffer.Null;
            }

            if (_commandPools[slot].IsNotNull)
            {
                deviceApi.vkDestroyCommandPool(_commandPools[slot]);
                _commandPools[slot] = VkCommandPool.Null;
            }
        }
    }
}
