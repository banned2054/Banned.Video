using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Services;
using System.Runtime.CompilerServices;
using Vortice.Vulkan;
using Target = Banned.Video.Vulkan.Services.VulkanSharedTextureTarget;

namespace Banned.Video.Tests;

/// <summary>
///     <para>用可观察的原生调用替身验证实际槽位、序号和分离流程。</para>
///     <para>Exercises real slots, serials and detach using observable native call substitutes.</para>
/// </summary>
[TestFixture]
public sealed class AndroidFenceTests
{
    /// <summary>
    ///     <para>验证未采样取消、同槽旧回调以及描述符零的所有权。</para>
    ///     <para>Checks cancellation, stale same-slot callbacks and ownership of descriptor zero.</para>
    /// </summary>
    [Test]
    public void StaleReturnDoesNotConsumeFdOrReleaseNewFrame()
    {
        using var context = new VulkanContext();
        var native = new Native();
        using var target = new Target(context, native);
        target.CreateAndroid(Request(1), 7);
        var token = Take(target, out long first);
        Assert.That(target.ReturnAndroid(token, first, false, -1), Is.True);
        Assert.That(target.ImportDoneFence(0, out bool skip), Is.EqualTo(VkResult.Success));
        Assert.That(skip, Is.True);
        Assert.That(Take(target, out long next), Is.EqualTo(token));
        Assert.That(next, Is.GreaterThan(first));

        target.ReturnAndroid(token, first, true, 3);
        target.ReturnAndroid(new SharedTextureFrameToken(6, 0), next, true, 4);
        Assert.That(target.HasOutstandingConsumers, Is.True);
        Assert.That(target.ReturnAndroid(token, next, true, 0), Is.True);
        target.ReturnAndroid(token, next, true, 5);
        Assert.That(target.HasOutstandingConsumers, Is.False);
        Assert.That(native.Closed, Is.EqualTo(new[] { 3, 4, 5 }));
        target.DrainAndroid();
        Assert.That(native.Waited, Is.EqualTo(new[] { 0 }));
        target.Dispose();
        Assert.That(native.Closed, Is.EqualTo(new[] { 3, 4, 5, 0 }));
        Assert.That(native.Released, Is.EqualTo(new[] { 1 }));
    }

    /// <summary>
    ///     <para>快速归还仍轮转三槽，满环拒写，在途分离先撤销未领取帧。</para>
    ///     <para>Rotates despite fast returns, rejects full-ring writes and revokes untaken frames on detach.</para>
    /// </summary>
    [Test]
    public async Task DetachRetainsAllSlotsUntilConsumerAndFenceComplete()
    {
        using var context = new VulkanContext();
        var native = new Native();
        using var target = new Target(context, native);
        target.CreateAndroid(Request(3), 9);
        using var engine = new VulkanRenderEngine();
        Attached(engine) = target;
        DeviceLost(engine) = true;
        IAndroidSharedTextureEngine android = engine;

        for (int i = 0; i < 6; i++)
        {
            var token = Take(target, out long serial);
            Assert.That(token.SlotIndex, Is.EqualTo(i % 3));
            android.ReturnAndroidFrame(token, serial, false, -1);
        }

        var held = Take(target, out long heldSerial);
        Publish(target);
        var sampled = Take(target, out long sampledSerial);
        Assert.That(target.TryAcquireFreeSlot().IsValid, Is.False);
        android.ReturnAndroidFrame(sampled, sampledSerial, true, 8);
        Assert.That(() => { _ = engine.DetachSharedTargetAsync(); }, Throws.InvalidOperationException);
        Assert.That(target.HasOutstandingConsumers, Is.True);
        android.ReturnAndroidFrame(held, heldSerial, false, -1);

        native.Timeout = true;
        await Assert.ThrowsAsync<InvalidOperationException>(engine.DetachSharedTargetAsync);
        Assert.That(native.Released, Is.Empty);
        Assert.That(native.Closed, Is.Empty);
        Assert.That(engine.IsSharedTargetAttached, Is.True);
        native.Timeout = false;
        await engine.DetachSharedTargetAsync();
        Assert.That(engine.IsSharedTargetAttached, Is.False);
        Assert.That(native.Waited, Is.EqualTo(new[] { 8, 8 }));
        Assert.That(native.Closed, Is.EqualTo(new[] { 8 }));
        Assert.That(native.Released, Is.EqualTo(new[] { 1, 2, 3 }));
    }

    /// <summary>
    ///     <para>导入失败仅关闭副本，成功提交后仍保留原件以应对设备丢失。</para>
    ///     <para>Closes only failed imports and retains originals after submission for device loss.</para>
    /// </summary>
    [Test]
    public void ImportTransfersDuplicateOnlyOnSuccess()
    {
        using var context = new VulkanContext();
        var native = new Native();
        using var target = new Target(context, native);
        target.CreateAndroid(Request(1), 1);
        var token = Take(target, out long serial);
        target.ReturnAndroid(token, serial, true, 0);
        native.Result = VkResult.ErrorInvalidExternalHandle;
        Assert.That(target.ImportDoneFence(0, out bool skip), Is.EqualTo(native.Result));
        Assert.That(skip, Is.False);
        Assert.That(native.Closed, Is.EqualTo(new[] { 10 }));
        target.DrainAndroid();
        Assert.That(native.Waited, Is.EqualTo(new[] { 0 }));

        native.Result = VkResult.Success;
        Assert.That(target.ImportDoneFence(0, out skip), Is.EqualTo(VkResult.Success));
        Assert.That(skip, Is.False);
        token = Take(target, out serial);
        target.ReturnAndroid(token, serial, true, 1);
        target.DrainAndroid();
        Assert.That(native.Waited, Is.EqualTo(new[] { 0, 0, 1 }));
        target.Dispose();
        Assert.That(native.Closed, Is.EquivalentTo(new[] { 10, 0, 1 }));
    }

    /// <summary>
    ///     <para>区分生产导出失败与采样后丢失消费栅栏。</para>
    ///     <para>Distinguishes producer export failure from missing post-sampling completion.</para>
    /// </summary>
    [Test]
    public void FailedExportQuarantinesSlot()
    {
        using var context = new VulkanContext();
        var native = new Native();
        using var target = new Target(context, native);
        target.CreateAndroid(Request(3), 1);
        native.Result = VkResult.ErrorTooManyObjects;
        Assert.That(target.TakeAndroidFence(Publish(target), out long serial, out int fd), Is.EqualTo(native.Result));
        Assert.That(serial, Is.Zero);
        Assert.That(fd, Is.EqualTo(-1));
        Assert.That(target.HasConsumerFailure, Is.True);
        Assert.That(target.HasOutstandingConsumers, Is.False);
        target.DrainAndroid();
        native.Result = VkResult.Success;
        var token = Take(target, out serial);
        Assert.That(target.ReturnAndroid(token, serial, true, -1), Is.False);
        Assert.That(target.DrainAndroid, Throws.InvalidOperationException);
        Assert.That(native.Released, Is.Empty);
    }

    /// <summary>
    ///     <para>原生导出抛异常后，分离仍能撤销未领取帧。</para>
    ///     <para>Detach can still revoke an untaken frame after a native export exception.</para>
    /// </summary>
    [Test]
    public void ExportExceptionLeavesPublicationRevocable()
    {
        using var context = new VulkanContext();
        var native = new Native { ThrowOnExport = true };
        using var target = new Target(context, native);
        target.CreateAndroid(Request(3), 1);
        var token = Publish(target);
        Assert.That(() => target.TakeAndroidFence(token, out _, out _), Throws.InvalidOperationException);
        target.RevokeAndroid();
        Assert.That(target.HasOutstandingConsumers, Is.False);
        target.DrainAndroid();
        target.Dispose();
        Assert.That(native.Released, Is.EqualTo(new[] { 1, 2, 3 }));
    }

    /// <summary>
    ///     <para>第三槽分配失败时回收前两槽。</para>
    ///     <para>Releases both prior slots when the third allocation fails.</para>
    /// </summary>
    [Test]
    public void PartialAllocationRollsBack()
    {
        using var context = new VulkanContext();
        var native = new Native { FailAt = 2 };
        using var target = new Target(context, native);
        Assert.That(() => target.CreateAndroid(Request(3), 1), Throws.InvalidOperationException);
        Assert.That(target.IsCreated, Is.False);
        target.Dispose();
        Assert.That(native.Released, Is.EqualTo(new[] { 1, 2 }));
    }

    /// <summary>
    ///     <para>创建 Android 目标参数。</para>
    ///     <para>Creates Android target parameters.</para>
    /// </summary>
    private static SharedTextureTargetRequest Request(int count) =>
        new(640, 360, SharedTexturePixelFormat.R8G8B8A8UNorm, SharedTextureHandleKind.AHardwareBuffer, BufferCount: count);

    /// <summary>
    ///     <para>模拟队列提交成功后发布。</para>
    ///     <para>Publishes after a simulated successful queue submission.</para>
    /// </summary>
    private static SharedTextureFrameToken Publish(Target target)
    {
        var token = target.TryAcquireFreeSlot();
        Assert.That(token.IsValid, Is.True);
        target.MarkSubmitted(token);
        target.PublishAndroid(token.SlotIndex);
        return token;
    }

    /// <summary>
    ///     <para>领取已满足的生产栅栏并拒绝重复领取。</para>
    ///     <para>Takes an already signaled producer fence and rejects a second take.</para>
    /// </summary>
    private static SharedTextureFrameToken Take(Target target, out long serial)
    {
        var token = Publish(target);
        Assert.That(target.TakeAndroidFence(token, out serial, out int fd), Is.EqualTo(VkResult.Success));
        Assert.That(fd, Is.EqualTo(-1));
        Assert.That(serial, Is.Positive);
        Assert.That(target.TakeAndroidFence(token, out _, out _), Is.EqualTo(VkResult.ErrorUnknown));
        return token;
    }

    /// <summary>
    ///     <para>将测试目标接入引擎分离流程。</para>
    ///     <para>Connects the test target to the engine detach path.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sharedTarget")]
    private static extern ref Target? Attached(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>模拟 Vulkan 已报告设备丢失。</para>
    ///     <para>Simulates a confirmed Vulkan device loss.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_offscreenDeviceLost")]
    private static extern ref bool DeviceLost(VulkanRenderEngine engine);

    /// <summary>
    ///     <para>记录原生操作并注入指定错误。</para>
    ///     <para>Records native operations and injects selected failures.</para>
    /// </summary>
    private sealed class Native : Target.AndroidInterop
    {
        internal readonly List<int> Closed = [];
        internal readonly List<int> Released = [];
        internal readonly List<int> Waited = [];
        internal VkResult Result;
        internal bool Timeout;
        internal bool ThrowOnExport;
        internal int FailAt = -1;

        /// <inheritdoc />
        internal override Target.SlotResources Allocate(Target target, int index, uint width, uint height) =>
            index == FailAt ? throw new InvalidOperationException() : new(default, default, default, 0, 0, index + 1);

        /// <inheritdoc />
        internal override int Duplicate(int fd) => fd + 10;

        /// <inheritdoc />
        internal override void Close(int fd) => Closed.Add(fd);

        /// <inheritdoc />
        internal override void Release(nint buffer) => Released.Add((int)buffer);

        /// <inheritdoc />
        internal override void Wait(int fd, long deadline)
        {
            Waited.Add(fd);
            if (Timeout) throw new InvalidOperationException("timeout");
        }

        /// <inheritdoc />
        internal override VkResult Import(VulkanContext context, VkImportSemaphoreFdInfoKHR import)
        {
            Assert.That(import.fd, Is.EqualTo(10));
            Assert.That(import.flags, Is.EqualTo(VkSemaphoreImportFlags.Temporary));
            Assert.That(import.handleType, Is.EqualTo(VkExternalSemaphoreHandleTypeFlags.SyncFD));
            return Result;
        }

        /// <inheritdoc />
        internal override VkResult Export(VulkanContext context, VkSemaphoreGetFdInfoKHR info, out int fd)
        {
            Assert.That(info.handleType, Is.EqualTo(VkExternalSemaphoreHandleTypeFlags.SyncFD));
            if (ThrowOnExport) throw new InvalidOperationException();
            fd = -1;
            return Result;
        }
    }
}
