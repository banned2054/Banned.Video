using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Services;
using System.Runtime.CompilerServices;
using Vortice.Vulkan;

namespace Banned.Video.Tests;

/// <summary>
///     <para>用真实槽位环和受控帧提交结果验证公开诊断，无需逻辑设备。</para>
///     <para>Verifies public diagnostics with a real slot ring and controlled submission results without a logical device.</para>
/// </summary>
[TestFixture]
public sealed class VulkanFrameDiagnosticsTests
{
    /// <summary>
    ///     <para>共享接口拒绝非正尺寸，具体引擎和通用尺寸入口仍忽略最小化通知。</para>
    ///     <para>The shared interface rejects non-positive sizes while the concrete and general resize methods still ignore minimization.</para>
    /// </summary>
    [TestCase(0, 360, "pixelWidth")]
    [TestCase(-1, 360, "pixelWidth")]
    [TestCase(640, 0, "pixelHeight")]
    [TestCase(640, -1, "pixelHeight")]
    [TestCase(0, 0, "pixelWidth")]
    public void SharedResize_NonPositiveExtentHonorsEachContract(int width, int height, string parameter)
    {
        using var engine = new VulkanRenderEngine();
        using var context = new VulkanContext();
        using var target = new VulkanSharedTextureTarget(context);
        SharedTarget(engine) = target;
        TargetCreated(target) = true;
        try
        {
            ISharedTextureRenderEngine shared = engine;
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => shared.ResizeSharedTarget(width, height));
            Assert.That(error!.ParamName, Is.EqualTo(parameter));
            Assert.DoesNotThrow(() => engine.ResizeSharedTarget(width, height));
            Assert.DoesNotThrow(() => shared.Resize(width, height));
            Assert.That(SharedTarget(engine), Is.SameAs(target));
            Assert.That(shared.IsSharedTargetAttached, Is.True);
        }
        finally
        {
            TargetCreated(target) = false;
            SharedTarget(engine) = null;
        }
    }

    /// <summary>
    ///     <para>消费者归还后恢复提交，随后缺库回退和清空 Hook 必须逐步更新公开诊断。</para>
    ///     <para>After a consumer returns its frame, submission recovery, compiler fallback and clearing hooks must each update public diagnostics.</para>
    /// </summary>
    [Test]
    public void BlockedResize_RecoveryExposesCurrentCompilerFailureUntilHooksClear()
    {
        using var engine = new VulkanRenderEngine();
        using var context = new VulkanContext();
        using var target = new VulkanSharedTextureTarget(context);
        SharedTarget(engine) = target;
        try
        {
            Assert.That(Ring(target).TryAcquireFreeSlot(out var token), Is.True);
            target.MarkSubmitted(token);
            try
            {
                var blocked = Assert.Throws<InvalidOperationException>(() => RequireSharedConsumersReturned(engine));
                Assert.That(engine.Diagnostics.LastError, Is.EqualTo(blocked!.Message).And.Contain("消费者"));
            }
            finally
            {
                engine.CompleteSharedFrame(token, true);
            }

            RequireSharedConsumersReturned(engine);
            RecordSuccessfulFrame(engine, null);
            Assert.That(engine.Diagnostics.LastError, Is.Null);

            engine.SetHookShaders([MpvHookParser.Parse("test.hook", """
                //!HOOK MAIN
                //!BIND HOOKED
                vec4 hook() { return vec4(1.0, 0.0, 1.0, 1.0); }
                """)]);
            var failure = VulkanRenderer.HookBuildDiagnostics.CompilerUnavailable(new DllNotFoundException("shaderc_shared"));
            RecordSuccessfulFrame(engine, failure.CompilerError);
            Assert.That(engine.Diagnostics.LastError, Is.EqualTo(failure.Entries![0].Message));
            Assert.That(engine.Diagnostics.LastError, Does.Contain("shaderc_shared").And.Contain("回退基础管线"));

            engine.SetHookShaders([]);
            RecordSuccessfulFrame(engine, null);
            Assert.That(engine.Diagnostics.LastError, Is.Null);
        }
        finally
        {
            SharedTarget(engine) = null;
        }
    }

    /// <summary>
    ///     <para>已隔离槽位的诊断随目标结束，未恢复的设备错误始终优先。</para>
    ///     <para>Quarantined slot diagnostics end with the target. Unresolved device errors always take precedence.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ConsumerFailure_IsScopedToItsTargetAndCannotMaskDeviceLoss(bool deviceLost)
    {
        using var engine = new VulkanRenderEngine();
        using var context = new VulkanContext();
        using var target = new VulkanSharedTextureTarget(context);
        SharedTarget(engine) = target;
        var error = new VkException(VkResult.ErrorDeviceLost, "Device lost");
        try
        {
            Assert.That(Ring(target).TryAcquireFreeSlot(out var token), Is.True);
            target.MarkSubmitted(token);
            if (deviceLost) engine.RecordFrameRebuildFailure(error, offscreen: true);
            engine.CompleteSharedFrame(token, false);
            RecordSuccessfulFrame(engine, "shaderc_shared");
            if (deviceLost) Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));
            else Assert.That(engine.Diagnostics.LastError, Does.Contain("槽位已停止复用"));
        }
        finally
        {
            SharedTarget(engine) = null;
        }

        RecordSuccessfulFrame(engine, null);
        Assert.That(engine.Diagnostics.LastError, Is.EqualTo(deviceLost ? error.Message : null));
    }

    /// <summary>
    ///     <para>旧帧被拒绝后，重复共享提交不占用槽位，只有新的有效输入解除拒绝。</para>
    ///     <para>Repeated shared submissions after rejection leave slots free until a new valid input clears the rejection.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SharedFrameRejected_PreservesRingUntilValidInputArrives(bool resize)
    {
        using var engine = new VulkanRenderEngine();
        using var context = new VulkanContext();
        using var target = new VulkanSharedTextureTarget(context);
        using var replacement = new VulkanSharedTextureTarget(context);
        SharedTarget(engine) = target;
        TargetCreated(target) = true;
        try
        {
            ISharedFrameSubmission submission = engine;
            var token = target.TryAcquireFreeSlot();
            target.MarkSubmitted(token);
            var oversized = new VideoFrameDescriptor(131072, 2, PixelFormat.Nv12, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                     TransferFunction.Srgb, ColorRange.Limited);
            var y = new VideoFramePlane(new byte[oversized.GetCompactPlaneSize(0)], oversized.GetPlaneRowBytes(0));
            var uv = new VideoFramePlane(new byte[oversized.GetCompactPlaneSize(1)], oversized.GetPlaneRowBytes(1));
            engine.SubmitFrame(new VideoFrameData(oversized, y, uv));
            var error = new NotSupportedException("平面纹理尺寸 131072x2 超过设备上限。");
            Assert.That(engine.RecordFrameRebuildFailure(error, offscreen: true), Is.True);
            engine.CompleteSharedFrame(token, true);
            if (resize)
            {
                RequireSharedConsumersReturned(engine);
                Ring(replacement) = SharedTextureSlotRing.StartingAt(Ring(target).SlotCount, token.Generation + 1);
                TargetCreated(replacement) = true;
                PublishResizedSharedTarget(engine, target, replacement, null);
            }

            var ring = Ring(resize ? replacement : target);
            long generation = resize ? token.Generation + 1 : token.Generation;
            Assert.Throws<ArgumentOutOfRangeException>(() => engine.SubmitFrame(default));
            for (int tick = 0; tick < 32; tick++)
            {
                Assert.That(submission.RenderSharedFrame(out var reason).IsValid, Is.False);
                Assert.That(reason, Is.EqualTo(SharedFrameSkipReason.FrameRejected));
                Assert.That(engine.Diagnostics.LastError, Is.SameAs(error.Message));
            }

            Assert.That(engine.SharedFrameCount, Is.Zero);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(ring.Generation, Is.EqualTo(generation));
            for (int slot = 0; slot < ring.SlotCount; slot++)
                Assert.That(ring.GetState(slot), Is.EqualTo(SharedTextureSlotState.Free));

            var frame = oversized with { Width = 2, PixelFormat = PixelFormat.P010 };
            engine.SubmitFrame(new VideoFrameData(frame, new VideoFramePlane(new byte[8], 4), new VideoFramePlane(new byte[4], 4)));
            // 无原生渲染器时返回普通无效令牌，不再报告旧帧拒绝。
            Assert.That(submission.RenderSharedFrame(out var resumed).IsValid, Is.False);
            Assert.That(resumed, Is.EqualTo(SharedFrameSkipReason.None));
            Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));
            RecordSuccessfulFrame(engine, null);
            Assert.That(engine.Diagnostics.LastError, Is.Null);
        }
        finally
        {
            TargetCreated(target) = false;
            TargetCreated(replacement) = false;
            SharedTarget(engine) = null;
        }
    }

    /// <summary>
    ///     <para>重挂前后分别拒绝被覆盖后的输入，验证只有最后成功帧可供重绘，重绘后仍保留拒帧原因。</para>
    ///     <para>Rejects superseding input before or after reattachment. Only the last committed frame may be redrawn and rejection remains visible.</para>
    /// </summary>
    [Test]
    public void Reattach_RestoresCommittedFrameUntilNewInputSucceeds([Values] bool offscreen, [Values] bool rejectBeforeAttach)
    {
        using var engine = new VulkanRenderEngine();
        var uploader = Uploader(engine);
        var committed = new VideoFrameDescriptor(4, 2, PixelFormat.P010, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                 TransferFunction.Srgb, ColorRange.Limited);
        var discarded = committed with { PixelFormat = PixelFormat.Nv12 };
        var rejected = discarded with { Width = 131072 };
        var error = new NotSupportedException("源帧尺寸超限");

        Submit(engine, committed);
        RecordSuccessfulFrame(engine, null);
        Submit(engine, discarded);
        Submit(engine, rejected);
        if (!rejectBeforeAttach)
        {
            uploader.DetachDevice();
            ResetFrameStateForAttachment(engine);
        }

        Assert.That(uploader.SubmittedDescriptor, Is.EqualTo(rejected));
        if (offscreen) Assert.That(engine.RecordFrameRebuildFailure(error, true), Is.True);
        else Assert.Throws<FrameRejectedException>(() => engine.RecordFrameRebuildFailure(error, false));

        if (rejectBeforeAttach)
        {
            Assert.That(WaitingForNewFrame(engine), Is.True);
            uploader.DetachDevice();
            ResetFrameStateForAttachment(engine);
        }

        Assert.That(WaitingForNewFrame(engine), Is.False);
        Assert.That(uploader.HasSubmittedFrame, Is.True);
        Assert.That(uploader.SubmittedDescriptor, Is.EqualTo(committed));
        for (int i = 0; i < 32; i++)
        {
            RecordSuccessfulFrame(engine, null);
            Assert.That(WaitingForNewFrame(engine), Is.False);
            Assert.That(engine.Diagnostics.LastError, Is.SameAs(error.Message));
        }

        Submit(engine, discarded);
        Assert.That(engine.Diagnostics.LastError, Is.EqualTo(error.Message));
        RecordSuccessfulFrame(engine, null);
        Assert.That(engine.Diagnostics.LastError, Is.Null);
        Assert.That(uploader.SubmittedDescriptor, Is.EqualTo(discarded));
    }

    /// <summary>
    ///     <para>调整共享尺寸只替换目标。新环首次拒帧或在拒帧后发布时，都要允许重绘旧帧。</para>
    ///     <para>Shared resize replaces only the target. A rejection on either side of ring publication must permit redrawing the committed frame.</para>
    /// </summary>
    [Test]
    public void SharedResize_RedrawsCommittedFrameWithoutRetryingRejectedInput([Values] bool rejectBeforeResize)
    {
        using var engine = new VulkanRenderEngine();
        using var context = new VulkanContext();
        using var target = new VulkanSharedTextureTarget(context);
        using var replacement = new VulkanSharedTextureTarget(context);
        var committed = new VideoFrameDescriptor(4, 2, PixelFormat.P010, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                 TransferFunction.Srgb, ColorRange.Limited);
        var error = new NotSupportedException("源帧尺寸超限");
        Submit(engine, committed);
        RecordSuccessfulFrame(engine, null);
        Submit(engine, committed with { Width = 131072, PixelFormat = PixelFormat.Nv12 });
        if (rejectBeforeResize)
        {
            Assert.That(engine.RecordFrameRebuildFailure(error, true), Is.True);
            Assert.That(WaitingForNewFrame(engine), Is.True);
        }

        try
        {
            Ring(replacement) = SharedTextureSlotRing.StartingAt(Ring(target).SlotCount, Ring(target).Generation + 1);
            TargetCreated(replacement) = true;
            PublishResizedSharedTarget(engine, target, replacement, null);
            if (!rejectBeforeResize) Assert.That(engine.RecordFrameRebuildFailure(error, true), Is.True);
            Assert.That(Uploader(engine).SubmittedDescriptor, Is.EqualTo(committed));
            Assert.That(WaitingForNewFrame(engine), Is.False);
            ISharedFrameSubmission submission = engine;
            // 没有原生渲染器，不应在检查渲染器之前即因拒帧返回。
            Assert.That(submission.RenderSharedFrame(out var reason).IsValid, Is.False);
            Assert.That(reason, Is.EqualTo(SharedFrameSkipReason.None));
            RecordSuccessfulFrame(engine, "shaderc_shared");
            Assert.That(engine.Diagnostics.LastError, Is.SameAs(error.Message));
            Submit(engine, committed);
            Assert.That(engine.Diagnostics.LastError, Is.SameAs(error.Message));
            RecordSuccessfulFrame(engine, null);
            Assert.That(engine.Diagnostics.LastError, Is.Null);
        }
        finally
        {
            TargetCreated(replacement) = false;
            SharedTarget(engine) = null;
        }
    }

    /// <summary>
    ///     <para>新设备连旧帧也不支持时，仅尝试一次重绘，等待新输入期间不得递增直出计数。</para>
    ///     <para>If a new device rejects even the committed frame, redraw only once and keep the direct presentation count unchanged while waiting.</para>
    /// </summary>
    [Test]
    public void RejectedRedraw_WaitsForNewInputWithoutCountingDirectFrames()
    {
        using var engine = new VulkanRenderEngine();
        IDirectFrameSubmission direct = engine;
        var committed = new VideoFrameDescriptor(4, 2, PixelFormat.P010, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                 TransferFunction.Srgb, ColorRange.Limited);
        Submit(engine, committed);
        RecordSuccessfulFrame(engine, null);
        Submit(engine, committed with { Width = 131072 });
        ResetFrameStateForAttachment(engine);
        Assert.That(engine.RecordFrameRebuildFailure(new NotSupportedException("输入超限"), true), Is.True);
        Assert.That(WaitingForNewFrame(engine), Is.False);
        var failure = new NotSupportedException("无法在新设备重绘");
        Assert.Throws<FrameRejectedException>(() => engine.RecordFrameRebuildFailure(failure, false));
        for (int i = 0; i < 32; i++)
        {
            engine.RenderFrame();
            Assert.That(WaitingForNewFrame(engine), Is.True);
            Assert.That(direct.PresentedFrameCount, Is.Zero);
            Assert.That(engine.Diagnostics.LastError, Is.SameAs(failure.Message));
        }
        Submit(engine, committed with { PixelFormat = PixelFormat.Nv12 });
        Assert.That(WaitingForNewFrame(engine), Is.False);
        RecordSuccessfulFrame(engine, null);
        Assert.That(engine.Diagnostics.LastError, Is.Null);
    }

    /// <summary>
    ///     <para>两个 CPU 槽位预热后，覆盖候选帧、拒帧和成功交换均无需堆分配。</para>
    ///     <para>After both CPU slots warm up, replacing pending frames, rejecting input and committing frames allocate nothing.</para>
    /// </summary>
    [Test]
    public void Staging_SteadyStateRetainsSuccessfulFrameWithoutAllocating()
    {
        using var context = new VulkanContext();
        using var uploader = new StagingFrameUploader(context);
        var descriptor = new VideoFrameDescriptor(4, 2, PixelFormat.Nv12, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                  TransferFunction.Srgb, ColorRange.Limited);
        var frame = new VideoFrameData(descriptor, new VideoFramePlane(new byte[8], 4), new VideoFramePlane(new byte[4], 4));
        for (int i = 0; i < 4; i++)
        {
            uploader.SubmitFrame(frame);
            uploader.CommitPendingFrame();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            uploader.SubmitFrame(frame);
            uploader.RejectPendingFrame();
            uploader.SubmitFrame(frame);
            uploader.SubmitFrame(frame);
            uploader.CommitPendingFrame();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
        Assert.That(uploader.SubmittedDescriptor, Is.EqualTo(descriptor));
        Assert.That(uploader.CommitPendingFrame(), Is.False);
    }

    /// <summary>
    ///     <para>提交紧凑双平面帧。</para>
    ///     <para>Submits a compact two-plane frame.</para>
    /// </summary>
    private static void Submit(VulkanRenderEngine engine, VideoFrameDescriptor descriptor)
    {
        var y = new VideoFramePlane(new byte[descriptor.GetCompactPlaneSize(0)], descriptor.GetPlaneRowBytes(0));
        var uv = new VideoFramePlane(new byte[descriptor.GetCompactPlaneSize(1)], descriptor.GetPlaneRowBytes(1));
        engine.SubmitFrame(new VideoFrameData(descriptor, y, uv));
    }

    /// <summary>
    ///     <para>读取当前引擎的实际上传器。</para>
    ///     <para>Gets the engine's active uploader.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uploader")]
    private static extern ref StagingFrameUploader Uploader(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>检查拒帧后是否必须等待新输入。</para>
    ///     <para>Checks whether scheduling must wait for new input after rejection.</para>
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
    ///     <para>用无原生图像的目标执行调整尺寸后的发布步骤。</para>
    ///     <para>Publishes a replacement target after resize without native images.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PublishResizedSharedTarget")]
    private static extern void PublishResizedSharedTarget(
        VulkanRenderEngine engine, VulkanSharedTextureTarget target, VulkanSharedTextureTarget replacement, string? compilerError);

    /// <summary>
    ///     <para>在无设备测试中控制共享目标的就绪状态。</para>
    ///     <para>Controls shared target readiness for device-independent tests.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_created")]
    private static extern ref bool TargetCreated(VulkanSharedTextureTarget target);

    /// <summary>
    ///     <para>连接不含原生图像的目标。</para>
    ///     <para>Connects a target without native images.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sharedTarget")]
    private static extern ref VulkanSharedTextureTarget? SharedTarget(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>获取目标的令牌环。</para>
    ///     <para>Gets the target's token ring.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_ring")]
    private static extern ref SharedTextureSlotRing Ring(VulkanSharedTextureTarget target);

    /// <summary>
    ///     <para>执行调整尺寸前的消费者归还检查。</para>
    ///     <para>Runs the consumer return guard used before resize.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequireSharedConsumersReturned")]
    private static extern void RequireSharedConsumersReturned(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>注入一帧成功提交时的编译器诊断。</para>
    ///     <para>Injects the compiler diagnostic of a successful submission.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RecordSuccessfulFrame")]
    private static extern void RecordSuccessfulFrame(VulkanRenderEngine engine, string? compilerError);
}
