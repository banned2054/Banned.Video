using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Models;
using System.Diagnostics;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

public sealed unsafe partial class VulkanRenderEngine
{
    private VulkanReadbackTarget? _readbackTarget;
    private long _readbackSubmittedAt;
    private bool _lastReadbackFrameRejected;
    private long _readbackFrameCount;
    private long _readbackBytes;
    private TimeSpan _lastReadbackLatency;
    private long _submittedFrames;
    private long _planeCopies;
    private long _imageCopies;

    /// <summary>
    ///     <para>在渲染线程读取本引擎累计提交的帧、视频平面上传、附件回读命令和实际 CPU 交付数。</para>
    ///     <para>Reads cumulative submitted frames, video plane uploads, attachment readback commands and CPU deliveries on the render thread.</para>
    /// </summary>
    internal (long Submitted, long Uploads, long Readbacks, long Delivered) TransferCounts =>
        (_submittedFrames, _planeCopies, _imageCopies, _readbackFrameCount);

    /// <summary>
    ///     <para>仅在队列接受帧命令后累加，排空时未经 CPU 消费的复制仍计入。</para>
    ///     <para>Counts frame commands only after queue acceptance, including copies drained without CPU consumption.</para>
    /// </summary>
    private void RecordSubmittedCopies(int uploadCopies, int imageCopies)
    {
        _submittedFrames++;
        _planeCopies += uploadCopies;
        _imageCopies += imageCopies;
    }

    /// <summary>
    ///     <para>沙盒可推迟指定次数的在途帧轮询，模拟慢回读。归零后仍须通过真实 Fence 检查。</para>
    ///     <para>Lets the sandbox defer in-flight polls to simulate slow readback. The real fence check still applies afterwards.</para>
    /// </summary>
    internal int DeferredReadbackPolls { get; set; }

    /// <summary>
    ///     <para>引擎是否仍持有回读目标，包含排空期间尚未释放的目标。</para>
    ///     <para>Indicates whether the engine still owns a readback target, including one being drained.</para>
    /// </summary>
    internal bool IsReadbackTargetAttached => _readbackTarget is not null;

    /// <inheritdoc />
    bool IReadbackRenderEngine.IsReadbackTargetAttached => IsReadbackTargetAttached;

    /// <inheritdoc />
    bool IReadbackRenderEngine.IsDeviceUnusable => _context.IsDeviceUnusable;

    /// <inheritdoc />
    string IReadbackRenderEngine.AdapterName => _context.DeviceName;

    /// <inheritdoc />
    long IReadbackRenderEngine.ReadbackFrameCount => _readbackFrameCount;

    /// <inheritdoc />
    long IReadbackRenderEngine.ReadbackBytes => _readbackBytes;

    /// <inheritdoc />
    TimeSpan IReadbackRenderEngine.LastReadbackLatency => _lastReadbackLatency;

    /// <inheritdoc />
    void IReadbackRenderEngine.AttachReadbackTarget(int pixelWidth, int pixelHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfOffscreenDetachPending();
        if (HasOffscreenTarget || _surface.IsNotNull) throw new InvalidOperationException("请先分离已有的呈现目标。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        if ((long)pixelWidth * pixelHeight > int.MaxValue / 4)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth), "回读目标的像素字节数超过缓冲区上限。");

        Initialize();
        try
        {
            if (_context.IsDeviceUnusable) _context.DestroyDevice();
            if (!_context.HasDevice) _context.InitializeDeviceWithoutSurface(GpuAdapterIdentity.Any, shared: false);

            _readbackTarget = new VulkanReadbackTarget(_context, pixelWidth, pixelHeight);
            _renderer = new VulkanRenderer(_context, swapchain: null);
            _renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));
            _renderer.CreateTargetResources(_readbackTarget.Format, _readbackTarget.Extent, [_readbackTarget.View], external: false);
            _renderer.UploadStaticResources();
            _uploader.AttachDevice(_context, _renderer.YuvDescriptorSetLayout);
            CreateOffscreenSyncObjects(1);

            ResetFrameStateForAttachment();
            _hasPendingResize = false;
            _recreateRequested = false;
            _newSwapchainAwaitingFirstPresent = false;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) _context.MarkDeviceUnusable();
            ReleaseOffscreenTargetResources();
            throw;
        }
    }

    /// <inheritdoc />
    bool IReadbackRenderEngine.LastReadbackFrameRejected => _lastReadbackFrameRejected;

    /// <inheritdoc />
    bool IReadbackRenderEngine.RenderReadbackFrame()
    {
        _lastReadbackFrameRejected = false;
        // 单槽保留到宿主复制完成。已发信号但尚未交付的结果也不能覆写。
        if (_offscreenDetachTask is { IsCompleted: false } ||
            _frameFailed ||
            _waitingForNewFrame ||
            _readbackTarget is not { } target ||
            _renderer is not { } renderer ||
            _offscreenLastSubmittedFence.IsNotNull ||
            _context.IsDeviceUnusable) return false;

        renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));
        try
        {
            if (!TryEnsureFrameGpuResources(renderer))
            {
                _lastReadbackFrameRejected = !_frameFailed;
                return false;
            }
        }
        catch (VkException exception) when (exception.Result == VkResult.ErrorDeviceLost)
        {
            MarkOffscreenDeviceLost();
            throw;
        }

        VkDeviceApi api = _context.DeviceApi;
        VkCommandBuffer cmd = _offscreenCommandBuffers[0];
        VkFence fence = _offscreenSlotFences[0];
        try
        {
            VulkanApi.CheckResult(api.vkResetCommandBuffer(cmd, VkCommandBufferResetFlags.None), "重置回读命令缓冲失败。");
            VulkanApi.CheckResult(api.vkBeginCommandBuffer(cmd, VkCommandBufferUsageFlags.OneTimeSubmit), "开始回读命令录制失败。");

            target.BeginRender(cmd);
            int uploadCopies = 0;
            int imageCopies = 0;
            if (_uploader.HasSubmittedFrame)
            {
                UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(cmd, 0, out uploadCopies);
                renderer.Render(cmd, 0, target.Extent, 0, in binding, _renderOptions);
            }
            else
            {
                renderer.RenderEmpty(cmd, target.Extent, 0);
            }

            target.RecordReadback(cmd, ref imageCopies);
            VulkanApi.CheckResult(api.vkEndCommandBuffer(cmd), "结束回读命令录制失败。");
            VulkanApi.CheckResult(api.vkResetFences(fence), "重置回读 Fence 失败。");

            VkSubmitInfo submit = new() { commandBufferCount = 1, pCommandBuffers = &cmd };
            _readbackSubmittedAt = Stopwatch.GetTimestamp();
            VkResult result = api.vkQueueSubmit(_context.GraphicsQueue, submit, fence);
            // 完成态未知时仍保留 Fence，分离必须先确认最后一次提交已终结。
            if (result is not (VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorDeviceLost))
                _offscreenLastSubmittedFence = fence;

            if (result != VkResult.Success) FailFrameAndThrow(result, "提交回读命令");
            RecordSubmittedCopies(uploadCopies, imageCopies);
            RecordSuccessfulFrame(renderer.HookCompilerError);
            return true;
        }
        catch (Exception exception)
        {
            // 录制可能已推进上传世代或图像布局，禁止继续复用到重新附着为止。
            _frameFailed = true;
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkOffscreenDeviceLost();
            throw;
        }
    }

    /// <inheritdoc />
    bool IReadbackRenderEngine.TryCopyReadbackFrame(nint destination, int rowBytes)
    {
        if (_offscreenDetachTask is { IsCompleted: false } ||
            _frameFailed ||
            _readbackTarget is not { } target ||
            _offscreenLastSubmittedFence.IsNull ||
            _context.IsDeviceUnusable) return false;

        if (DeferredReadbackPolls > 0)
        {
            DeferredReadbackPolls--;
            return false;
        }

        VkResult result = _context.DeviceApi.vkGetFenceStatus(_offscreenLastSubmittedFence);
        if (result == VkResult.NotReady) return false;
        if (result != VkResult.Success) FailFrameAndThrow(result, "查询回读 Fence");

        try
        {
            target.CopyTo(destination, rowBytes);
        }
        catch (VkException exception)
        {
            FailFrame(exception.Result, "复制回读帧");
            throw;
        }

        _offscreenLastSubmittedFence = VkFence.Null;
        _readbackFrameCount++;
        _readbackBytes += target.ByteCount;
        _lastReadbackLatency = Stopwatch.GetElapsedTime(_readbackSubmittedAt);
        return true;
    }

    /// <inheritdoc />
    Task IReadbackRenderEngine.DetachReadbackTargetAsync() => DetachOffscreenTargetAsync(readback: true);
}
