using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Models;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>基于 Vulkan 1.1 的 <see cref="IVideoRenderEngine" /> 实现：管理 Instance、逻辑设备、Win32 呈现表面、Swapchain、帧同步与呈现回收。</para>
///     <para>Vulkan 1.1 implementation of <see cref="IVideoRenderEngine" /> managing the instance, logical device, Win32 presentation surface, swapchain, frame synchronization and presentation retirement.</para>
/// </summary>
/// <remarks>
///     <para>
///         宿主拥有原生窗口句柄，本类型拥有全部 Vulkan 对象。初始化分两步：<see cref="Initialize" /> 建立 Instance 与诊断，
///         <see cref="AttachSurface" /> 依据实际表面的队列支持建立逻辑设备与呈现资源。提交、尺寸变更与卸载都在同一串行调用路径上推进，
///         因此本类型不额外加锁。
///     </para>
///     <para>
///         The host owns the native window handle while this type owns every Vulkan object. Initialization has two stages:
///         <see cref="Initialize" /> creates the instance and diagnostics, and <see cref="AttachSurface" /> creates the logical
///         device and presentation resources based on the actual surface's queue support. Submission, resize and teardown all
///         run on one serial call path, so this type adds no locking.
///     </para>
///     <para>
///         每帧渲染热路径不产生托管分配：命令缓冲、提交信息与呈现信息均使用预分配对象或栈上结构。
///     </para>
///     <para>
///         The per-frame hot path performs no managed allocation: command buffers, submit info and present info all use
///         preallocated objects or stack-only structures.
///     </para>
/// </remarks>
public sealed unsafe partial class VulkanRenderEngine : IVideoRenderEngine
{
    private const string Backend = "Vulkan 1.1 (Win32)";

    private readonly VulkanContext _context = new();

    private VkSurfaceKHR _surface = VkSurfaceKHR.Null;
    private VulkanSwapchain? _swapchain;
    private VulkanFrameSync? _frameSync;
    private VulkanRenderer? _renderer;
    private string? _lastError;
    private uint _pendingWidth;
    private uint _pendingHeight;
    private int _frameIndex;
    private bool _initialized;
    private bool _hasPendingResize;
    private bool _recreateRequested;
    private bool _newSwapchainAwaitingFirstPresent;
    private bool _frameFailed;
    private bool _disposed;

    /// <summary>
    ///     <para>获取后端标识名称。</para>
    ///     <para>Gets the backend identifier name.</para>
    /// </summary>
    public string BackendName => Backend;

    /// <summary>
    ///     <para>获取后端是否已完成初始化并可以接受呈现表面；逻辑设备在附着表面后建立。</para>
    ///     <para>Gets whether the backend is initialized and able to accept a presentation surface; the logical device is created when a surface is attached.</para>
    /// </summary>
    public bool IsInitialized => _initialized && !_disposed;

    /// <summary>
    ///     <para>获取当前 Vulkan 运行状态快照，用于宿主诊断展示；设备字段反映最终选用的物理设备。</para>
    ///     <para>Gets a snapshot of the current Vulkan runtime state for host diagnostics; the device fields reflect the physical device finally selected.</para>
    /// </summary>
    public VulkanDiagnostics Diagnostics => new(
        _context.InstanceApiVersion,
        _context.DeviceApiVersion,
        _context.DriverVersion,
        _context.DeviceName,
        _swapchain?.FormatName ?? "n/a",
        _context.ValidationEnabled,
        _context.ValidationErrorCount,
        _context.ValidationWarningCount,
        _lastError ?? _context.LastError ?? _context.FirstValidationError);

    /// <summary>
    ///     <para>加载 Vulkan Loader、创建 Instance（Debug 构建启用验证层与调试回调）并枚举候选物理设备；不创建逻辑设备。</para>
    ///     <para>Loads the Vulkan loader, creates the instance (with validation layer and debug messenger in Debug builds) and enumerates candidate physical devices without creating a logical device.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         重复调用是幂等的。Debug 构建缺少验证层或必需扩展时抛出异常并写入 <see cref="VulkanDiagnostics.LastError" />，
    ///         以便宿主明确暂停验收。
    ///     </para>
    ///     <para>
    ///         Repeated calls are idempotent. In Debug builds a missing validation layer or required extension throws and
    ///         records <see cref="VulkanDiagnostics.LastError" /> so the host can explicitly pause validation.
    ///     </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    ///     <para>引擎已释放。</para>
    ///     <para>The engine has been disposed.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>Loader、扩展或物理设备不满足 Vulkan 1.1 要求。</para>
    ///     <para>The loader, extensions or physical devices do not satisfy the Vulkan 1.1 requirements.</para>
    /// </exception>
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;

        try
        {
            _context.Initialize();
            _initialized = true;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            throw;
        }
    }

    /// <summary>
    ///     <para>创建 Win32 呈现表面，按该表面的呈现能力建立或复用逻辑设备，然后建立 Swapchain、帧同步与渲染资源。</para>
    ///     <para>Creates the Win32 presentation surface, creates or reuses the logical device according to the surface's presentation capabilities, then creates the swapchain, frame synchronization and rendering resources.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>原生 Win32 表面句柄，<c>PrimaryHandle</c> 为 <c>HWND</c>，<c>SecondaryHandle</c> 为 <c>HINSTANCE</c>。</para>
    ///     <para>The native Win32 surface handle whose <c>PrimaryHandle</c> is the <c>HWND</c> and <c>SecondaryHandle</c> is the <c>HINSTANCE</c>.</para>
    /// </param>
    /// <param name="pixelWidth">
    ///     <para>输出表面的物理宽度（像素），必须为正。</para>
    ///     <para>Physical width of the output surface in pixels; must be positive.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>输出表面的物理高度（像素），必须为正。</para>
    ///     <para>Physical height of the output surface in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <para>句柄类型不是 Win32 或不满足非空约束。</para>
    ///     <para>The handle is not Win32 or does not satisfy the non-zero constraints.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>像素尺寸不是正数。</para>
    ///     <para>The pixel size is not positive.</para>
    /// </exception>
    public void AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (surface.Kind != NativeSurfaceKind.Win32)
        {
            throw new ArgumentException($"当前平台后端只支持 Win32 表面，实际为 {surface.Kind}。", nameof(surface));
        }

        if (!surface.IsValid) throw new ArgumentException("原生 Win32 表面句柄无效。", nameof(surface));
        if (pixelWidth <= 0) throw new ArgumentOutOfRangeException(nameof(pixelWidth), "物理像素宽度必须为正。");
        if (pixelHeight <= 0) throw new ArgumentOutOfRangeException(nameof(pixelHeight), "物理像素高度必须为正。");

        Initialize();

        // 重新附着时先释放旧表面资源；设备在呈现能力兼容时保留复用。
        if (_surface.IsNotNull) DetachSurface();

        try
        {
            nint hinstance = surface.SecondaryHandle != nint.Zero ? surface.SecondaryHandle : GetModuleHandleW(0);
            CreateSurface(hinstance, surface.PrimaryHandle);
            EnsureDevice();
            CreatePresentationResources((uint)pixelWidth, (uint)pixelHeight);

            _frameFailed = false;
            _recreateRequested = false;
            _hasPendingResize = false;
            _newSwapchainAwaitingFirstPresent = true;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            ReleasePresentationResources();
            DestroySurface();
            throw;
        }
    }

    /// <summary>
    ///     <para>停止帧推进并释放与当前表面绑定的呈现资源，随后销毁 <c>VkSurfaceKHR</c>；逻辑设备保留以便重新附着复用。</para>
    ///     <para>Stops frame progression and releases the presentation resources bound to the current surface, then destroys the <c>VkSurfaceKHR</c>; the logical device is retained for reuse on reattachment.</para>
    /// </summary>
    public void DetachSurface()
    {
        if (_disposed) return;

        _frameFailed = false;
        _recreateRequested = false;
        _hasPendingResize = false;
        _newSwapchainAwaitingFirstPresent = false;

        if (_context.HasDevice) _context.DeviceApi.vkDeviceWaitIdle();

        ReleasePresentationResources();
        DestroySurface();
    }

    /// <summary>
    ///     <para>在设备与呈现目标均就绪时推进一帧；尚未就绪时静默返回；致命错误记录诊断后抛出，由宿主停止帧调度。</para>
    ///     <para>Advances one frame when both the device and presentation target are ready; returns silently when they are not, and throws after recording diagnostics on fatal errors so the host stops frame scheduling.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         尺寸变更与 Swapchain 失效在这里合并处理：先等待设备空闲并回收旧呈现资源，再按最新尺寸重建。
    ///         旧 Swapchain 及其呈现 Semaphore 保留在 Swapchain 的退役列表中，直到新 Swapchain 首次呈现成功后回收；
    ///         若在成功获取图像后、提交前发生致命错误，该帧槽的图像获取 Semaphore 无法再复用，因此引擎停止后续帧调度。
    ///     </para>
    ///     <para>
    ///         Size changes and swapchain invalidation are merged here: wait for device idle, release old presentation
    ///         resources, then rebuild at the latest size. The old swapchain and its present semaphores stay in the
    ///         swapchain's retired list until the new swapchain presents successfully for the first time. If a fatal error
    ///         happens after a successful image acquire but before submission, that slot's acquire semaphore can no longer
    ///         be reused, so the engine stops scheduling further frames.
    ///     </para>
    /// </remarks>
    public void RenderFrame()
    {
        if (_disposed || _frameFailed) return;

        VulkanSwapchain? swapchain = _swapchain;
        VulkanFrameSync? frameSync = _frameSync;
        VulkanRenderer? renderer = _renderer;
        if (swapchain is null || frameSync is null || renderer is null) return;
        if (_surface.IsNull || !_context.HasDevice) return;

        if (_recreateRequested || _hasPendingResize)
        {
            if (!RecreateSwapchain(swapchain, renderer)) return;

            swapchain = _swapchain;
            if (swapchain is null) return;
        }

        int slot = _frameIndex & 1;
        _frameIndex = _frameIndex == int.MaxValue ? 0 : _frameIndex + 1;

        VkDeviceApi deviceApi = _context.DeviceApi;
        VkSwapchainKHR swapchainHandle = swapchain.Handle;

        // 先等待该槽上次提交完成，保证图像获取 Semaphore 没有被未完成的等待操作引用。
        try
        {
            frameSync.WaitForFrame(slot);
        }
        catch (InvalidOperationException exception)
        {
            // 等待 Fence 失败通常意味着设备丢失，记录后停止后续帧调度。
            _frameFailed = true;
            _lastError = exception.Message;
            throw;
        }

        VkResult acquireResult = deviceApi.vkAcquireNextImageKHR(
            swapchainHandle, ulong.MaxValue, frameSync.ImageAvailableSemaphore(slot), VkFence.Null, out uint imageIndex);

        if (acquireResult == VkResult.ErrorOutOfDateKHR)
        {
            // Fence 尚未重置，保持可用；下一次 RenderFrame 先重建 Swapchain。
            _recreateRequested = true;
            return;
        }

        if (acquireResult != VkResult.Success && acquireResult != VkResult.SuboptimalKHR)
        {
            FailFrameAndThrow(acquireResult, "获取 Swapchain 图像");
            return;
        }

        if (acquireResult == VkResult.SuboptimalKHR) _recreateRequested = true;

        VkCommandBuffer commandBuffer = frameSync.CommandBuffer(slot);

        VkResult recordResult = deviceApi.vkResetCommandBuffer(commandBuffer, VkCommandBufferResetFlags.None);
        if (recordResult == VkResult.Success)
        {
            recordResult = deviceApi.vkBeginCommandBuffer(commandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);
        }

        if (recordResult != VkResult.Success)
        {
            FailFrameAndThrow(recordResult, "录制渲染命令");
            return;
        }

        // 呈现边界布局由引擎负责：渲染器的 Swapchain Pass 首尾都停留在 COLOR_ATTACHMENT_OPTIMAL。
        swapchain.RecordAcquireTransition(commandBuffer, imageIndex);
        renderer.Render(commandBuffer, slot, swapchain.Extent, imageIndex);
        swapchain.RecordPresentTransition(commandBuffer, imageIndex);

        VkResult endResult = deviceApi.vkEndCommandBuffer(commandBuffer);
        if (endResult != VkResult.Success)
        {
            FailFrameAndThrow(endResult, "结束命令缓冲录制");
            return;
        }

        // Fence 紧邻提交前重置：获取或录制失败时该槽 Fence 保持可用。
        VkResult fenceResult = frameSync.ResetFence(slot);
        if (fenceResult != VkResult.Success)
        {
            FailFrameAndThrow(fenceResult, "重置帧槽 Fence");
            return;
        }

        VkSemaphore imageAvailable = frameSync.ImageAvailableSemaphore(slot);
        VkSemaphore presentSemaphore = swapchain.PresentSemaphores[imageIndex];
        VkPipelineStageFlags waitStage = VkPipelineStageFlags.ColorAttachmentOutput;
        VkSubmitInfo submitInfo = new()
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &imageAvailable,
            pWaitDstStageMask = &waitStage,
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &presentSemaphore,
        };

        VkResult submitResult = deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, frameSync.InFlightFence(slot));
        if (submitResult != VkResult.Success)
        {
            // 提交失败时 Fence 不会再被发信号，记录错误并抛出，由宿主停止帧调度以免后续无限等待。
            FailFrameAndThrow(submitResult, "提交渲染命令");
            return;
        }

        VkResult presentResult = deviceApi.vkQueuePresentKHR(
            _context.PresentQueue, presentSemaphore, swapchainHandle, imageIndex);

        if (presentResult == VkResult.Success || presentResult == VkResult.SuboptimalKHR)
        {
            // 两种结果都表示图像已提交给呈现引擎，下一次获取该图像时源布局为 PRESENT_SRC_KHR。
            swapchain.MarkImagePresented(imageIndex);
            if (presentResult == VkResult.SuboptimalKHR) _recreateRequested = true;

            if (!_newSwapchainAwaitingFirstPresent) return;

            // 新 Swapchain 首次呈现成功，退役的旧 Swapchain 及其呈现 Semaphore 已经安全。
            _newSwapchainAwaitingFirstPresent = false;
            swapchain.CollectRetired();
            return;
        }

        if (presentResult == VkResult.ErrorOutOfDateKHR)
        {
            _recreateRequested = true;
            return;
        }

        FailFrameAndThrow(presentResult, "呈现 Swapchain 图像");
    }

    /// <summary>
    ///     <para>记录新的物理像素尺寸并合并重建请求；实际重建在下一帧 <see cref="RenderFrame" /> 中执行。</para>
    ///     <para>Records the new physical pixel size and coalesces a rebuild request; the actual rebuild happens on the next <see cref="RenderFrame" />.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的物理宽度（像素），非正值会被忽略。</para>
    ///     <para>New physical width in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的物理高度（像素），非正值会被忽略。</para>
    ///     <para>New physical height in pixels; non-positive values are ignored.</para>
    /// </param>
    public void Resize(int pixelWidth, int pixelHeight)
    {
        if (_disposed) return;
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

        // 多次尺寸变化只保留最新一次，避免逐帧重建 Swapchain。
        _pendingWidth = (uint)pixelWidth;
        _pendingHeight = (uint)pixelHeight;
        _hasPendingResize = true;
    }

    /// <summary>
    ///     <para>停止帧推进并等待设备空闲，随后按渲染器、Swapchain、帧同步、逻辑设备、调试回调、Instance、Loader 的顺序释放全部资源。</para>
    ///     <para>Stops frame progression, waits for device idle, then releases every resource in renderer, swapchain, frame synchronization, logical device, debug messenger, instance and loader order.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _frameFailed = true;

        if (_context.HasDevice) _context.DeviceApi.vkDeviceWaitIdle();

        ReleasePresentationResources();
        DestroySurface();
        _context.Dispose();

        _initialized = false;
    }

    private void CreateSurface(nint hinstance, nint hwnd)
    {
        VkWin32SurfaceCreateInfoKHR createInfo = new() { hinstance = hinstance, hwnd = hwnd };
        VkSurfaceKHR surface = VkSurfaceKHR.Null;
        VulkanApi.CheckResult(_context.InstanceApi.vkCreateWin32SurfaceKHR(in createInfo, out surface), "创建 Win32 呈现表面失败。");
        _surface = surface;
    }

    private void EnsureDevice()
    {
        if (_context.HasDevice && _context.IsDeviceCompatibleWith(_surface)) return;

        if (_context.HasDevice)
        {
            // 已有设备不支持新表面的呈现队列：先回收全部设备侧资源，再整体重建。
            ReleasePresentationResources();
            _context.DestroyDevice();
        }

        try
        {
            _context.InitializeDevice(_surface);
        }
        catch
        {
            // 设备创建失败后不能保留半初始化的队列状态，交给上层统一清理。
            _context.DestroyDevice();
            throw;
        }
    }

    private void CreatePresentationResources(uint pixelWidth, uint pixelHeight)
    {
        VulkanSwapchain swapchain = new(_context);
        swapchain.Create(_surface, pixelWidth, pixelHeight);
        _swapchain = swapchain;

        _frameSync = new VulkanFrameSync(_context);
        _renderer = new VulkanRenderer(_context, swapchain);
        _renderer.CreateSwapchainResources();
    }

    private bool RecreateSwapchain(VulkanSwapchain swapchain, VulkanRenderer renderer)
    {
        uint width = _hasPendingResize ? _pendingWidth : swapchain.Extent.width;
        uint height = _hasPendingResize ? _pendingHeight : swapchain.Extent.height;
        if (width == 0 || height == 0)
        {
            _hasPendingResize = false;
            _recreateRequested = false;
            return false;
        }

        // 窗口刚最小化时表面 currentExtent 可能已变为 0×0；延后到恢复非零尺寸再重建，避免把 Swapchain 置入永久失败态。
        if (!swapchain.HasPresentableExtent(_surface, width, height))
        {
            _recreateRequested = true;
            return false;
        }

        VkResult idleResult = _context.DeviceApi.vkDeviceWaitIdle();
        if (idleResult != VkResult.Success)
        {
            FailFrameAndThrow(idleResult, "等待设备空闲以重建 Swapchain");
            return false;
        }

        // 帧缓冲与纹理池按旧尺寸分配，必须先于 Swapchain 重建释放。
        renderer.DestroySwapchainResources();

        try
        {
            swapchain.Rebuild(_surface, width, height);
            renderer.CreateSwapchainResources();
        }
        catch (Exception exception)
        {
            // 重建失败通常是设备丢失或表面失效，继续重试只会形成每帧失败循环，交由宿主停止调度。
            _frameFailed = true;
            _lastError = exception.Message;
            throw;
        }

        _hasPendingResize = false;
        _recreateRequested = false;
        _newSwapchainAwaitingFirstPresent = true;
        return true;
    }

    private void ReleasePresentationResources()
    {
        // 渲染器持有尺寸相关的 Framebuffer 与纹理池，必须最先释放。
        _renderer?.Dispose();
        _renderer = null;

        _swapchain?.Dispose();
        _swapchain = null;

        _frameSync?.Dispose();
        _frameSync = null;
    }

    private void DestroySurface()
    {
        if (_surface.IsNull) return;

        _context.InstanceApi.vkDestroySurfaceKHR(_surface);
        _surface = VkSurfaceKHR.Null;
    }

    // 错误路径允许分配；热路径正常执行时不会进入。
    private void FailFrame(VkResult result, string operation)
    {
        _frameFailed = true;
        _lastError = $"{operation}失败：{result}。";
    }

    // 需要宿主感知的致命错误：记录诊断后交由 CheckResult 抛出，使帧调度停止。
    private void FailFrameAndThrow(VkResult result, string operation)
    {
        FailFrame(result, operation);
        VulkanApi.CheckResult(result, _lastError!);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandleW(nint moduleName);
}
