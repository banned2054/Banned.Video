using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Services;
using System.Runtime.CompilerServices;
using Vortice.Vulkan;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离屏合成的无设备契约测试，覆盖格式、适配器选择、行距、分配及未附着时的行为。</para>
///     <para>Device-independent offscreen contract tests covering formats, adapter selection, stride, allocations and detached behavior.</para>
/// </summary>
[TestFixture]
public sealed class VulkanReadbackTests
{
    private const VkFormatFeatureFlags Readable = VkFormatFeatureFlags.ColorAttachment | VkFormatFeatureFlags.TransferSrc;
    private static readonly VkPhysicalDeviceLimits Limits = new()
    {
        maxImageDimension2D = 16384,
        maxFramebufferWidth = 16384,
        maxFramebufferHeight = 16384,
    };

    /// <summary>
    ///     <para>离屏跳过超限帧，直出首次报告可恢复异常。没有成功帧可重绘时，重挂仍等待新输入。</para>
    ///     <para>Offscreen targets skip oversized input and direct rendering signals a recoverable error. Reattachment without a valid frame still waits for new input.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void RebuildFailure_RejectsIncompatibleFirstFrameUntilNewInput(bool offscreen)
    {
        using VulkanRenderEngine engine = new();
        SubmitTwoPlaneFrame(engine, 131072, PixelFormat.Nv12);
        var error = new NotSupportedException("平面纹理尺寸 131072x2 超过设备上限。");
        if (offscreen) Assert.That(engine.RecordFrameRebuildFailure(error, offscreen), Is.True);
        else
        {
            var rejection = Assert.Throws<FrameRejectedException>(() => engine.RecordFrameRebuildFailure(error, offscreen));
            Assert.That(rejection, Is.InstanceOf<NotSupportedException>());
            Assert.That(rejection!.InnerException, Is.SameAs(error));
            Assert.That(rejection.Message, Is.EqualTo(error.Message));
        }
        Assert.That(WaitingForNewFrame(engine), Is.True);
        ResetFrameStateForAttachment(engine);
        Assert.That(WaitingForNewFrame(engine), Is.True);
        Assert.That(FrameFailed(engine), Is.False);
        Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));

        SubmitTwoPlaneFrame(engine, 320, PixelFormat.P010);
        Assert.That(WaitingForNewFrame(engine), Is.False);
        Assert.That(FrameFailed(engine), Is.False);
        Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));
        Assert.That(engine.IsInitialized, Is.False);
    }

    /// <summary>
    ///     <para>拒帧恢复已提交的比例，普通帧不继承先前设置。</para>
    ///     <para>Rejection restores the committed ratio and ordinary frames inherit no prior setting.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void RebuildFailure_RestoresCommittedSampleAspectRatio(bool offscreen)
    {
        using VulkanRenderEngine engine = new();
        engine.SetSampleAspectRatio(32, 30);
        SubmitTwoPlaneFrame(engine, 320, PixelFormat.Nv12);
        RecordSuccessfulFrame(engine, null);

        engine.SetSampleAspectRatio(4, 3);
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((16, 15)));
        SubmitTwoPlaneFrame(engine, 131072, PixelFormat.Nv12);
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((4, 3)));

        var error = new NotSupportedException("平面纹理超出设备上限。");
        if (offscreen) Assert.That(engine.RecordFrameRebuildFailure(error, true), Is.True);
        else Assert.Throws<FrameRejectedException>(() => engine.RecordFrameRebuildFailure(error, false));

        ResetFrameStateForAttachment(engine);
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((16, 15)));
        SubmitTwoPlaneFrame(engine, 320, PixelFormat.Nv12);
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((0, 0)));
    }

    /// <summary>
    ///     <para>同步校验失败保留待提交帧的比例，并消耗失败输入的设置。</para>
    ///     <para>Validation failure preserves the pending ratio and consumes the failed input's setting.</para>
    /// </summary>
    [Test]
    public void SubmitFrame_InvalidInputConsumesOnlyItsOwnRatio()
    {
        using VulkanRenderEngine engine = new();
        engine.SetSampleAspectRatio(16, 15);
        SubmitTwoPlaneFrame(engine, 320, PixelFormat.Nv12);
        engine.SetSampleAspectRatio(4, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.SubmitFrame(default));
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((16, 15)));
        SubmitTwoPlaneFrame(engine, 320, PixelFormat.Nv12);
        Assert.That(engine.SampleAspectRatio, Is.EqualTo((0, 0)));
    }

    /// <summary>
    ///     <para>模拟帧提交成功，无需创建设备。</para>
    ///     <para>Simulates successful frame submission without creating a device.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RecordSuccessfulFrame")]
    private static extern void RecordSuccessfulFrame(VulkanRenderEngine engine, string? compilerError);

    /// <summary>
    ///     <para>源资源重建中的设备和内存错误不能由下一次提交解除。</para>
    ///     <para>A new submission cannot recover device or allocation failures during source resource rebuilding.</para>
    /// </summary>
    [Test]
    public void RebuildFailure_PreservesFatalErrors(
        [Values(VkResult.ErrorDeviceLost, VkResult.ErrorOutOfHostMemory, VkResult.ErrorOutOfDeviceMemory, VkResult.ErrorUnknown)] VkResult result,
        [Values] bool offscreen)
    {
        using VulkanRenderEngine engine = new();
        var error = new VkException(result, "Rebuild failed");
        Assert.That(engine.RecordFrameRebuildFailure(error, offscreen), Is.False);
        SubmitTwoPlaneFrame(engine, 320, PixelFormat.P010);
        Assert.That(FrameFailed(engine), Is.True);
        Assert.That(WaitingForNewFrame(engine), Is.False);
        Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));
    }

    /// <summary>
    ///     <para>提交两行紧凑双平面数据，仅使用 CPU 暂存。</para>
    ///     <para>Submits two compact rows of two-plane data to CPU staging only.</para>
    /// </summary>
    private static void SubmitTwoPlaneFrame(VulkanRenderEngine engine, int width, PixelFormat format)
    {
        var descriptor = new VideoFrameDescriptor(width, 2, format, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                  TransferFunction.Srgb, ColorRange.Limited);
        var y = new VideoFramePlane(new byte[descriptor.GetCompactPlaneSize(0)], descriptor.GetPlaneRowBytes(0));
        var uv = new VideoFramePlane(new byte[descriptor.GetCompactPlaneSize(1)], descriptor.GetPlaneRowBytes(1));
        engine.SubmitFrame(new VideoFrameData(descriptor, y, uv));
    }

    /// <summary>
    ///     <para>读取拒帧后是否仍在等待新输入。</para>
    ///     <para>Checks whether the engine still waits for input after rejection.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_waitingForNewFrame")]
    private static extern ref bool WaitingForNewFrame(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>在无设备环境下模拟新目标附着成功。</para>
    ///     <para>Simulates successful target attachment without a device.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ResetFrameStateForAttachment")]
    private static extern void ResetFrameStateForAttachment(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>蓝噪声格式不支持允许降级，其他查询失败必须保留原始 Vulkan 错误。</para>
    ///     <para>Unsupported blue noise formats allow fallback while all other query failures retain the original Vulkan error.</para>
    /// </summary>
    [TestCase(VkResult.Success)]
    [TestCase(VkResult.ErrorFormatNotSupported)]
    [TestCase(VkResult.ErrorOutOfHostMemory)]
    [TestCase(VkResult.ErrorOutOfDeviceMemory)]
    [TestCase(VkResult.ErrorDeviceLost)]
    [TestCase(VkResult.ErrorUnknown)]
    public void BlueNoiseQuery_OnlyUnsupportedFormatAllowsFallback(VkResult result)
    {
        void Check() => VulkanBlueNoiseTexture.CheckFormatResult(result);

        if (result == VkResult.Success) Assert.DoesNotThrow(Check);
        else if (result == VkResult.ErrorFormatNotSupported) Assert.Throws<NotSupportedException>(Check);
        else
        {
            var failure = Assert.Throws<VkException>(Check);
            Assert.That(failure!.Result, Is.EqualTo(result));
            Assert.That(VulkanContext.IsUnsupportedCapability(failure.Result), Is.False);
        }
    }

    /// <summary>
    ///     <para>独立限制共享外部图像、帧缓冲及二维图像的宽高，边界可用，任一轴超限即拒绝。</para>
    ///     <para>Checks inclusive external image, framebuffer and 2D image limits independently on each axis.</para>
    /// </summary>
    [TestCase(4096, 2048, 8192, 8192, 4096, 2048)]
    [TestCase(8192, 8192, 4096, 2048, 4096, 2048)]
    [TestCase(4096, 8192, 8192, 2048, 4096, 2048)]
    [TestCase(8192, 2048, 4096, 8192, 4096, 2048)]
    [TestCase(32768, 32768, 32768, 32768, 16384, 16384)]
    public void SharedExtent_ChecksExternalImageAndFramebuffer(
        int width, int height, int framebufferWidth, int framebufferHeight, int maxWidth, int maxHeight)
    {
        var limits = Limits;
        limits.maxFramebufferWidth = (uint)framebufferWidth;
        limits.maxFramebufferHeight = (uint)framebufferHeight;
        var external = new VkExtent3D((uint)width, (uint)height, 1);
        var maximum = new VkExtent2D((uint)maxWidth, (uint)maxHeight);
        var tooWide = new VkExtent2D(maximum.width + 1, 1);
        var tooTall = new VkExtent2D(1, maximum.height + 1);
        Assert.DoesNotThrow(() => VulkanSharedTextureTarget.ValidateExtent(maximum, external, limits));
        Assert.Throws<SharedTextureSizeUnsupportedException>(() => VulkanSharedTextureTarget.ValidateExtent(tooWide, external, limits));
        Assert.Throws<SharedTextureSizeUnsupportedException>(() => VulkanSharedTextureTarget.ValidateExtent(tooTall, external, limits));
    }

    /// <summary>
    ///     <para>源域中间纹理在创建前分别校验格式、帧缓冲和二维图像上限，保留单帧拒绝语义。</para>
    ///     <para>Checks format, framebuffer and 2D image limits before creating source intermediates, preserving per-frame rejection.</para>
    /// </summary>
    [TestCase(16384, 16384, 8192, 16384, 8192, 16384)]
    [TestCase(16384, 16384, 16384, 8192, 16384, 8192)]
    [TestCase(4096, 16384, 8192, 2048, 4096, 2048)]
    [TestCase(16384, 2048, 4096, 8192, 4096, 2048)]
    [TestCase(32768, 32768, 32768, 32768, 16384, 16384)]
    public void IntermediateExtent_RejectsOversizeOnEitherAxis(
        int width, int height, int framebufferWidth, int framebufferHeight, int maxWidth, int maxHeight)
    {
        var limits = Limits;
        limits.maxFramebufferWidth = (uint)framebufferWidth;
        limits.maxFramebufferHeight = (uint)framebufferHeight;
        var format = new VkExtent3D((uint)width, (uint)height, 1);
        void Check(int w, int h) => VulkanTexturePool.ValidateExtent((uint)w, (uint)h, format, limits);

        Assert.DoesNotThrow(() => Check(maxWidth, maxHeight));
        Assert.DoesNotThrow(() => Check(maxWidth, 2));
        Assert.DoesNotThrow(() => Check(2, maxHeight));
        Assert.Throws<NotSupportedException>(() => Check(maxWidth + 2, 2));
        Assert.Throws<NotSupportedException>(() => Check(2, maxHeight + 2));
    }

    /// <summary>
    ///     <para>读取不可重试的帧失败状态。</para>
    ///     <para>Reads the terminal frame failure state.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frameFailed")]
    private static extern ref bool FrameFailed(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>只有明确不支持的共享能力可以直接降级，设备丢失、内存不足与未知完成态必须独立处理。</para>
    ///     <para>Only unsupported sharing capabilities permit fallback. Device loss, memory exhaustion and uncertain completion need separate handling.</para>
    /// </summary>
    [TestCase(VkResult.ErrorInvalidExternalHandle, true)]
    [TestCase(VkResult.ErrorExtensionNotPresent, true)]
    [TestCase(VkResult.ErrorFeatureNotPresent, true)]
    [TestCase(VkResult.ErrorFormatNotSupported, true)]
    [TestCase(VkResult.ErrorDeviceLost, false)]
    [TestCase(VkResult.ErrorOutOfDeviceMemory, false)]
    [TestCase(VkResult.ErrorOutOfHostMemory, false)]
    [TestCase(VkResult.Timeout, false)]
    [TestCase(VkResult.ErrorUnknown, false)]
    public void Fallback_RequiresDefiniteCapabilityFailure(VkResult result, bool expected) =>
        Assert.That(VulkanContext.IsUnsupportedCapability(result), Is.EqualTo(expected));

    /// <summary>
    ///     <para>回读必须同时支持颜色写入和传输源，优先使用原生 BGRA。</para>
    ///     <para>Readback requires color writes and transfer source support, preferring native BGRA.</para>
    /// </summary>
    [Test]
    public void FormatSelection_RequiresBothFeatures()
    {
        const VkFormatFeatureFlags write = VkFormatFeatureFlags.ColorAttachment;
        const VkFormatFeatureFlags read = VkFormatFeatureFlags.TransferSrc;
        static VkFormat Select(VkFormatFeatureFlags bgra, VkFormatFeatureFlags rgba) =>
            VulkanReadbackTarget.SelectFormat(new VkExtent2D(640, 360), Limits,
                                              format => (format == VkFormat.B8G8R8A8Unorm ? bgra : rgba, new VkExtent3D(640, 360, 1)));

        Assert.That(Select(Readable, Readable), Is.EqualTo(VkFormat.B8G8R8A8Unorm));
        Assert.That(Select(write, Readable), Is.EqualTo(VkFormat.R8G8B8A8Unorm));
        Assert.That(Select(read, Readable), Is.EqualTo(VkFormat.R8G8B8A8Unorm));
        Assert.That(() => Select(write, read), Throws.TypeOf<NotSupportedException>());
    }

    /// <summary>
    ///     <para>分别限制图像和帧缓冲的两轴，窄高目标也必须在创建前被拒绝。</para>
    ///     <para>Checks both image and framebuffer axes, including rejection of tall, narrow targets before creation.</para>
    /// </summary>
    [TestCase(16384, 64, 16384, 16384, true)]
    [TestCase(16385, 64, 32768, 32768, false)]
    [TestCase(1, 16384, 16384, 16384, true)]
    [TestCase(1, 16385, 32768, 32768, false)]
    [TestCase(8192, 4096, 8192, 4096, true)]
    [TestCase(8193, 64, 8192, 4096, false)]
    [TestCase(1, 4097, 8192, 4096, false)]
    public void ReadbackExtent_RespectsDeviceAndFramebufferLimits(int width, int height, int maxWidth, int maxHeight, bool supported)
    {
        var limits = Limits;
        limits.maxFramebufferWidth = (uint)maxWidth;
        limits.maxFramebufferHeight = (uint)maxHeight;
        var extent = new VkExtent2D((uint)width, (uint)height);
        int queries = 0;
        VkFormat Select() => VulkanReadbackTarget.SelectFormat(extent, limits, _ =>
        {
            queries++;
            return (Readable, new VkExtent3D(32768, 32768, 1));
        });

        if (supported) Assert.That(Select(), Is.EqualTo(VkFormat.B8G8R8A8Unorm));
        else Assert.That(() => Select(), Throws.TypeOf<NotSupportedException>());
        Assert.That(queries, Is.EqualTo(supported ? 1 : 0));
    }

    /// <summary>
    ///     <para>首选格式过小时另查备选格式，两者均超限则拒绝。</para>
    ///     <para>Checks the alternate format when the preferred extent is too small and rejects exceeding both.</para>
    /// </summary>
    [TestCase(4096, 2048, VkFormat.B8G8R8A8Unorm)]
    [TestCase(4097, 2048, VkFormat.R8G8B8A8Unorm)]
    [TestCase(1, 2049, VkFormat.R8G8B8A8Unorm)]
    [TestCase(8193, 64, VkFormat.Undefined)]
    [TestCase(1, 4097, VkFormat.Undefined)]
    public void ReadbackExtent_UsesLimitsForSelectedFormat(int width, int height, VkFormat expected)
    {
        var extent = new VkExtent2D((uint)width, (uint)height);
        VkFormat Select() => VulkanReadbackTarget.SelectFormat(extent, Limits, format =>
            (Readable, format == VkFormat.B8G8R8A8Unorm ? new VkExtent3D(4096, 2048, 1) : new VkExtent3D(8192, 4096, 1)));

        if (expected == VkFormat.Undefined) Assert.That(() => Select(), Throws.TypeOf<NotSupportedException>());
        else Assert.That(Select(), Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>验证掩码、缓存优先顺序以及无适用类型时的失败行为。</para>
    ///     <para>Verifies the mask, cache preference order and failure when no type qualifies.</para>
    /// </summary>
    [TestCase(0b11111u, 3u, null)]
    [TestCase(0b10111u, 2u, 1u)]
    [TestCase(0b10101u, 2u, 4u)]
    [TestCase(0b00101u, 2u, null)]
    [TestCase(0b10011u, 1u, null)]
    [TestCase(0b00001u, null, null)]
    [TestCase(0u, null, null)]
    public void MemorySelection_PrefersAllowedCachedMemory(uint allowed, uint? expected, uint? expectedFallback)
    {
        const VkMemoryPropertyFlags coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        VkPhysicalDeviceMemoryProperties memory = new() { memoryTypeCount = 5 };
        memory.memoryTypes[0].propertyFlags = VkMemoryPropertyFlags.DeviceLocal;
        memory.memoryTypes[1].propertyFlags = coherent;
        memory.memoryTypes[2].propertyFlags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCached;
        memory.memoryTypes[3].propertyFlags = coherent | VkMemoryPropertyFlags.HostCached;
        memory.memoryTypes[4].propertyFlags = VkMemoryPropertyFlags.DeviceLocal | coherent;

        if (expected is null)
        {
            Assert.That(() => VulkanReadbackTarget.SelectMemoryType(allowed, memory, out _),
                        Throws.TypeOf<NotSupportedException>());
            return;
        }

        uint selected = VulkanReadbackTarget.SelectMemoryType(allowed, memory, out uint? fallback);
        Assert.That(selected, Is.EqualTo(expected.Value));
        Assert.That(fallback, Is.EqualTo(expectedFallback));
    }

    /// <summary>
    ///     <para>D3D11 导入必须有设备 LUID，且不能因 UUID 相同而忽略 LUID 冲突。</para>
    ///     <para>D3D11 import needs a device LUID and cannot ignore a LUID conflict because UUIDs agree.</para>
    /// </summary>
    [Test]
    public void SharedAdapter_RequiresLuidAndHonorsRequestedIdentity()
    {
        GpuAdapterIdentity device = new(7, 42);
        Assert.That(VulkanContext.MatchesSharedAdapter(device, GpuAdapterIdentity.Any), Is.True);
        Assert.That(VulkanContext.MatchesSharedAdapter(device, new GpuAdapterIdentity(7, 0)), Is.True);
        Assert.That(VulkanContext.MatchesSharedAdapter(device, new GpuAdapterIdentity(8, 42)), Is.False);
        Assert.That(VulkanContext.MatchesSharedAdapter(device, new GpuAdapterIdentity(0, 42)), Is.True);
        Assert.That(VulkanContext.MatchesSharedAdapter(device, new GpuAdapterIdentity(0, 41)), Is.False);
        Assert.That(VulkanContext.MatchesSharedAdapter(new GpuAdapterIdentity(0, 42), device), Is.False);
        Assert.That(VulkanContext.MatchesSharedAdapter(default, default), Is.False);
    }

    /// <summary>
    ///     <para>复制时保持上下方向与行尾填充，只对 RGBA 来源交换红蓝。</para>
    ///     <para>Copy preserves row order and padding, swapping red and blue only for RGBA sources.</para>
    /// </summary>
    [TestCase(VkFormat.B8G8R8A8Unorm, 8)]
    [TestCase(VkFormat.B8G8R8A8Unorm, 13)]
    [TestCase(VkFormat.R8G8B8A8Unorm, 8)]
    [TestCase(VkFormat.R8G8B8A8Unorm, 13)]
    public void CopyRows_RespectsChannelOrderAndStride(VkFormat format, int rowBytes)
    {
        byte[] source = [1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255];
        byte[] expected = format == VkFormat.B8G8R8A8Unorm ? source : [3, 2, 1, 255, 6, 5, 4, 255, 9, 8, 7, 255, 12, 11, 10, 255];
        byte[] destination = new byte[rowBytes * 2];
        Array.Fill(destination, (byte)0xab);

        VulkanReadbackTarget.CopyRows(source, 8, destination, rowBytes, format);

        for (int row = 0; row < 2; row++)
        {
            Assert.That(destination.AsSpan(row * rowBytes, 8).SequenceEqual(expected.AsSpan(row * 8, 8)), Is.True);
            Assert.That(destination.AsSpan(row * rowBytes + 8, rowBytes - 8).ContainsAnyExcept((byte)0xab), Is.False);
        }
    }

    /// <summary>
    ///     <para>写入前拒绝无效行距、非整行和容量不足的位图。</para>
    ///     <para>Rejects invalid strides, partial rows and undersized bitmaps before writing.</para>
    /// </summary>
    [Test]
    public void CopyRows_RejectsInvalidLayoutBeforeWriting()
    {
        const VkFormat format = VkFormat.B8G8R8A8Unorm;
        byte[] source = [1, 2, 3, 255, 4, 5, 6, 255];
        byte[] output = new byte[8];

        Assert.That(() => VulkanReadbackTarget.CopyRows(source, 4, output, -4, format), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => VulkanReadbackTarget.CopyRows(source, 4, output, 3, format), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => VulkanReadbackTarget.CopyRows(source, 4, output, 5, format), Throws.TypeOf<ArgumentException>());
        Assert.That(() => VulkanReadbackTarget.CopyRows(source, 12, output, 12, format), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(output, Is.All.Zero);
    }

    /// <summary>
    ///     <para>预热后紧密复制和通道转换均不产生托管堆分配。</para>
    ///     <para>After warmup, packed copies and channel conversion both avoid managed allocations.</para>
    /// </summary>
    [Test]
    public void CopyRows_SteadyStateAllocatesNothing()
    {
        byte[] source = new byte[128];
        byte[] destination = new byte[144];
        VulkanReadbackTarget.CopyRows(source, 32, destination, 32, VkFormat.B8G8R8A8Unorm);
        VulkanReadbackTarget.CopyRows(source, 32, destination, 36, VkFormat.R8G8B8A8Unorm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            VulkanReadbackTarget.CopyRows(source, 32, destination, 32, VkFormat.B8G8R8A8Unorm);
            VulkanReadbackTarget.CopyRows(source, 32, destination, 36, VkFormat.R8G8B8A8Unorm);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero);
    }

    /// <summary>
    ///     <para>公开共享提交要求已附着目标，内部调度在未附着时仍可无异常跳帧。</para>
    ///     <para>Public shared submission requires an attached target while internal scheduling can still skip detached frames.</para>
    /// </summary>
    [Test]
    public void DetachedSharedTarget_PublicSubmissionThrowsWhileInternalSubmissionSkips()
    {
        using var engine = new VulkanRenderEngine();
        ISharedTextureRenderEngine shared = engine;
        Assert.Throws<InvalidOperationException>(() => shared.ResizeSharedTarget(640, 360));
        Assert.Throws<InvalidOperationException>(() => shared.RenderSharedFrame());
        Assert.That(((ISharedFrameSubmission)engine).RenderSharedFrame(out var reason).IsValid, Is.False);
        Assert.That(reason, Is.EqualTo(SharedFrameSkipReason.None));
        Assert.That(engine.IsInitialized, Is.False);
    }

    /// <summary>
    ///     <para>未附着时跳帧、重复分离及尺寸错误都不触发设备初始化。</para>
    ///     <para>Skips, duplicate detaches and invalid extents while detached never initialize a device.</para>
    /// </summary>
    [Test]
    public async Task DetachedEngine_RejectsInvalidExtentsAndNeverTouchesDestination()
    {
        using VulkanRenderEngine engine = new();
        IReadbackRenderEngine readback = engine;

        Assert.That(() => readback.AttachReadbackTarget(0, 12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => readback.AttachReadbackTarget(1, -3), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => readback.AttachReadbackTarget(int.MaxValue, 2), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(readback.RenderReadbackFrame(), Is.False);
        Assert.That(((ISharedFrameSubmission)engine).RenderSharedFrame(out var skipReason).IsValid, Is.False);
        Assert.That(skipReason, Is.EqualTo(SharedFrameSkipReason.None));
        Assert.That(readback.TryCopyReadbackFrame(0, 0), Is.False);
        await readback.DetachReadbackTargetAsync();
        await readback.DetachReadbackTargetAsync();
        Assert.That(readback.IsReadbackTargetAttached, Is.False);
        Assert.That(engine.IsReadbackTargetAttached, Is.False);
        Assert.That(readback.IsDeviceUnusable, Is.False);
        Assert.That(readback.ReadbackBytes, Is.Zero);
        Assert.That(readback.ReadbackFrameCount, Is.Zero);
        Assert.That(readback.LastReadbackLatency, Is.EqualTo(TimeSpan.Zero));
        Assert.That(engine.IsInitialized, Is.False);
    }
}
