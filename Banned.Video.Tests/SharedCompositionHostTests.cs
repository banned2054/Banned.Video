using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证共享合成宿主的附着与排空行为。</para>
///     <para>Verifies shared composition host attachment and drain behavior.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SharedCompositionHostTests
{
    private static readonly SharedTextureTargetRequest InitialRequest =
        new(640, 360, PreferredHandleKind: SharedTextureHandleKind.D3D11NtHandle,
            PreferredSyncKind: SharedTextureSyncKind.Win32KeyedMutex, BufferCount: 2);

    /// <summary>
    ///     <para>公开分离入口等待消费者和引擎，且等待期间 UI 调度仍可运行。</para>
    ///     <para>The public detach waits for consumers and the engine while the UI dispatcher remains available.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void VideoViewDetachEngineAsync_WaitsForConsumersAndAsyncEngineDetach(bool failEngineDetach)
    {
        Dispatcher.UIThread.VerifyAccess();
        var view = new VideoView { PresentationMode = VideoPresentationMode.SharedComposition };
        SharedCompositionHost host = GetSharedHost(view);
        var first = new ControlledImage();
        var second = new ControlledImage();
        var allowEngineDetach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("Async device detach failed.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased)
        {
            DetachGate = allowEngineDetach.Task,
            DetachFailure = failEngineDetach ? failure : null,
        };
        var replacement = new FakeEngine(() => true);

        try
        {
            view.Engine = engine;
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            Task drain = view.DetachEngineAsync();
            Assert.That(view.Engine, Is.Null);
            Assert.That(view.IsCompositionAttached, Is.False);
            Assert.That(drain, Is.SameAs(host.DrainAsync()));
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(engine.DetachStarted.IsCompleted, Is.False);
            Assert.That(drain.IsCompleted, Is.False);

            first.CompleteRelease();
            Assert.That(engine.DetachStarted.IsCompleted, Is.False);
            second.CompleteRelease();
            PumpUntilCompleted(engine.DetachStarted);

            Assert.That(first.DisposedOnUiThread && second.DisposedOnUiThread, Is.True);
            Assert.That(engine.DetachStartedOnUiThread, Is.True);
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(drain.IsCompleted, Is.False);

            var uiWork = new TaskCompletionSource();
            Dispatcher.UIThread.Post(() => uiWork.SetResult());
            PumpUntilCompleted(uiWork.Task);
            view.Engine = replacement;
            Assert.That(host.TryAttachTarget(replacement, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(replacement.AttachRequests, Is.Empty);
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(drain.IsCompleted, Is.False);
            if (failEngineDetach) view.AbandonForProcessExit();

            allowEngineDetach.SetResult();
            PumpUntilCompleted(drain);
            Assert.That(drain.IsCompletedSuccessfully, Is.EqualTo(!failEngineDetach));
            if (failEngineDetach) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            Assert.That(engine.IsSharedTargetAttached, Is.EqualTo(failEngineDetach));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
            Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));

            view.Engine = replacement;
            Assert.That(view.Engine, Is.Null);
        }
        finally
        {
            allowEngineDetach.TrySetResult();
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>公开分离入口分离直出表面一次，并保留分离失败。</para>
    ///     <para>The public detach releases the direct surface once and preserves any detach failure.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void VideoViewDetachEngineAsync_DetachesDirectSurfaceAndPreservesResult(bool failDirectDetach)
    {
        Dispatcher.UIThread.VerifyAccess();
        var failure = new InvalidOperationException("Direct surface detach failed.");
        var engine = new FakeEngine(() => true) { DirectDetachFailure = failDirectDetach ? failure : null };
        var view = new VideoView { PresentationMode = VideoPresentationMode.DirectSwapchain, Engine = engine };
        DirectSurfaceAttached(view) = true;

        Task drain = view.DetachEngineAsync();

        Assert.That(drain.IsCompletedSuccessfully, Is.EqualTo(!failDirectDetach));
        if (failDirectDetach) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
        Assert.That(view.Engine, Is.Null);
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
        Assert.That(engine.DirectDetachCalls, Is.EqualTo(1));
        Assert.That(engine.DetachCalls, Is.Zero);
    }

    /// <summary>
    ///     <para>终止进程时保留共享目标及原排空任务，跳过尚未开始的清理。</para>
    ///     <para>Process exit retains the shared target and any original drain, skipping teardown that has not started.</para>
    /// </summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ProcessExit_PreservesSharedDrainAndSkipsNewTeardown(bool startDrain, bool failImageRelease)
    {
        Dispatcher.UIThread.VerifyAccess();
        var view = new VideoView { PresentationMode = VideoPresentationMode.SharedComposition };
        SharedCompositionHost host = GetSharedHost(view);
        var first = new ControlledImage();
        var second = new ControlledImage();
        var failure = new InvalidOperationException("Image release failed during exit.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            view.Engine = engine;
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            Task? original = startDrain ? view.DetachEngineAsync() : null;
            view.AbandonForProcessExit();
            Task drain = view.DetachEngineAsync();
            Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);

            if (startDrain)
            {
                Assert.That(drain, Is.SameAs(original));
                Assert.That(drain.IsCompleted, Is.False);
                if (failImageRelease) first.FailRelease(failure);
                else first.CompleteRelease();
                second.CompleteRelease();
                PumpUntilCompleted(drain);
            }
            else
            {
                Assert.That(first.DisposeCalls, Is.Zero);
                Assert.That(second.DisposeCalls, Is.Zero);
            }

            if (failImageRelease) Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            else Assert.That(drain.IsCanceled, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>终止进程时原生子窗口销毁回调跳过直出分离。</para>
    ///     <para>The native child window destruction callback skips direct detach on process exit.</para>
    /// </summary>
    [Test]
    public void ProcessExit_NativeHandleDestroyedDoesNotDetachDirectSurface()
    {
        Dispatcher.UIThread.VerifyAccess();
        var engine = new FakeEngine(() => true);
        var view = new VideoView { PresentationMode = VideoPresentationMode.DirectSwapchain, Engine = engine };
        DirectSurfaceAttached(view) = true;

        view.AbandonForProcessExit();
        if (OperatingSystem.IsWindows()) ((DirectSwapchainHost)view.Children[0]).HandleDestroyed?.Invoke();
        Task drain = view.DetachEngineAsync();

        Assert.That(drain.IsCanceled, Is.True);
        Assert.That(view.BeginShutdownDrain(), Is.SameAs(drain));
        Assert.That(engine.DirectDetachCalls, Is.Zero);
    }

    /// <summary>
    ///     <para>分离和释放共享同一个排空任务，并等待所有导入图像释放。</para>
    ///     <para>Detach and dispose share one drain task and wait for every imported image to be released.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DetachAndDispose_RetainTheSameDrainTask(bool disposeFirst)
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);
            Assert.That(host.IsAttached, Is.True);

            if (disposeFirst) host.Dispose();
            Task drain = disposeFirst ? host.DrainAsync() : host.Detach();

            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(host.IsAttached, Is.False);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));

            host.Dispose();
            host.Dispose();
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
            Assert.That(host.Detach(), Is.SameAs(drain));

            first.CompleteRelease();
            PumpUntilCompleted(second.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            second.CompleteRelease();
            CompleteDrain(drain);

            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
            Assert.That(first.DisposeCalls, Is.EqualTo(1));
            Assert.That(second.DisposeCalls, Is.EqualTo(1));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>旧图像仍在释放时拒绝缩放重建和更换引擎，排空后可以重试。</para>
    ///     <para>Resize and engine replacement are rejected during image release, and resize can be retried after the drain.</para>
    /// </summary>
    [Test]
    public void ReplaceWhileImageReleaseIsPending_BlocksResizeAndNewEngineUntilDrainCompletes()
    {
        SharedCompositionHost host = CreateHost();
        var oldImage = new ControlledImage();
        var otherOldImage = new ControlledImage();
        var newImage = new ControlledImage();
        var otherNewImage = new ControlledImage();
        var engine = new FakeEngine(() => oldImage.IsReleased && otherOldImage.IsReleased);
        var otherEngine = new FakeEngine(() => true);
        SharedTextureTargetRequest resized = InitialRequest with { PixelWidth = 1280, PixelHeight = 720 };
        try
        {
            otherOldImage.CompleteRelease();
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? oldImage : otherOldImage), Is.True, host.LastError);

            Assert.That(host.TryAttachTarget(engine, resized, UnexpectedImport), Is.False);
            Task drain = host.DrainAsync();
            PumpUntilCompleted(oldImage.DisposalStarted);

            Assert.That(host.Resize(resized.PixelWidth, resized.PixelHeight), Is.False);
            Assert.That(host.TryAttachTarget(engine, resized, UnexpectedImport), Is.False);
            Assert.That(host.TryAttachTarget(otherEngine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.IsAttached, Is.False);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.AttachRequests, Is.EqualTo(new[] { InitialRequest }));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));
            Assert.That(otherEngine.AttachRequests, Is.Empty);
            Assert.That(otherEngine.SlotQueries, Is.Zero);

            oldImage.CompleteRelease();
            CompleteDrain(drain);
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);

            Assert.That(host.TryAttachTarget(engine, resized, slot => slot.SlotIndex == 0 ? newImage : otherNewImage), Is.True, host.LastError);
            Assert.That(host.IsAttached, Is.True);
            Assert.That(engine.AttachRequests, Is.EqualTo(new[] { InitialRequest, resized }));
            Assert.That(engine.SlotQueries, Is.EqualTo(2));
        }
        finally
        {
            FinishHost(host, oldImage, otherOldImage, newImage, otherNewImage);
        }
    }

    /// <summary>
    ///     <para>第二个槽位导入失败时保留回滚任务，已导入图像释放后才分离引擎。</para>
    ///     <para>A second-slot import failure keeps the rollback task and detaches the engine after the imported image is released.</para>
    /// </summary>
    [Test]
    public void SecondImportFails_RollbackKeepsItsDrainTaskAndReleasesImageBeforeEngineDetach()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var engine = new FakeEngine(() => first.IsReleased);
        var importFailure = new InvalidOperationException("Second slot import failed.");
        List<int> requestedSlots = [];
        try
        {
            bool attached = host.TryAttachTarget(engine, InitialRequest, slot =>
            {
                requestedSlots.Add(slot.SlotIndex);
                return slot.SlotIndex == 0 ? first : throw importFailure;
            });

            Assert.That(attached, Is.False);
            Assert.That(requestedSlots, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(host.IsAttached, Is.False);
            Assert.That(host.LastError, Does.Contain(importFailure.Message));

            Task rollback = host.DrainAsync();
            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(rollback.IsCompleted, Is.False);
            Assert.That(host.Detach(), Is.SameAs(rollback));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.DrainAsync(), Is.SameAs(rollback));
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));

            first.CompleteRelease();
            CompleteDrain(rollback);

            Assert.That(host.Detach(), Is.SameAs(rollback));
            Assert.That(first.DisposeCalls, Is.EqualTo(1));
            Assert.That(engine.DetachCalls, Is.EqualTo(1));
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);
            Assert.That(engine.IsSharedTargetAttached, Is.False);
        }
        finally
        {
            FinishHost(host, first);
        }
    }

    /// <summary>
    ///     <para>引擎分离失败时，保留原始异常并持续拒绝附着。</para>
    ///     <para>An engine detach failure preserves the original exception and keeps attachments blocked.</para>
    /// </summary>
    [Test]
    public void EngineDetachThrows_DrainPreservesTheOriginalExceptionAndBlocksFutureAttach()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var detachFailure = new InvalidOperationException("Engine target detach failed.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased) { DetachFailure = detachFailure };
        var otherEngine = new FakeEngine(() => true);
        try
        {
            second.CompleteRelease();
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);
            Task drain = host.Detach();
            PumpUntilCompleted(first.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            first.CompleteRelease();
            PumpUntilCompleted(drain);
            Assert.That(drain.IsFaulted, Is.True);
            Assert.That(drain.Exception?.InnerException, Is.SameAs(detachFailure));
            Assert.That(host.LastError, Does.Contain(detachFailure.Message));
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(engine.ImagesReleasedAtLastDetach, Is.True);

            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.TryAttachTarget(otherEngine, InitialRequest, UnexpectedImport), Is.False);
            Assert.That(host.IsAttached, Is.False);
            Assert.That(engine.AttachRequests, Has.Count.EqualTo(1));
            Assert.That(engine.SlotQueries, Is.EqualTo(1));
            Assert.That(otherEngine.AttachRequests, Is.Empty);
            Assert.That(otherEngine.SlotQueries, Is.Zero);
            Assert.That(engine.DetachCalls, Is.EqualTo(1));

            host.Dispose();
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.DrainAsync(), Is.SameAs(drain));
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>导入对象释放失败时仍等待其余释放，并保留引擎目标。</para>
    ///     <para>An image release failure still awaits the remaining releases and retains the engine target.</para>
    /// </summary>
    [Test]
    public void ImageReleaseFails_DrainsOtherImagesAndRetainsEngineTarget()
    {
        SharedCompositionHost host = CreateHost();
        var first = new ControlledImage();
        var second = new ControlledImage();
        var failure = new InvalidOperationException("The first image could not be released.");
        var engine = new FakeEngine(() => first.IsReleased && second.IsReleased);
        try
        {
            Assert.That(host.TryAttachTarget(engine, InitialRequest, slot => slot.SlotIndex == 0 ? first : second), Is.True, host.LastError);

            first.FailRelease(failure);
            Task drain = host.Detach();
            PumpUntilCompleted(second.DisposalStarted);
            Assert.That(drain.IsCompleted, Is.False);
            Assert.That(engine.DetachCalls, Is.Zero);

            second.CompleteRelease();
            PumpUntilCompleted(drain);
            Assert.That(drain.Exception?.InnerException, Is.SameAs(failure));
            Assert.That(second.IsReleased, Is.True);
            Assert.That(engine.DetachCalls, Is.Zero);
            Assert.That(engine.IsSharedTargetAttached, Is.True);
            Assert.That(host.Detach(), Is.SameAs(drain));
            Assert.That(host.TryAttachTarget(engine, InitialRequest, UnexpectedImport), Is.False);
        }
        finally
        {
            FinishHost(host, first, second);
        }
    }

    /// <summary>
    ///     <para>默认模式不创建原生宿主，强制回读和模拟丢失也不会隐式直出。</para>
    ///     <para>No native host is created by default, on forced readback, or on simulated context loss.</para>
    /// </summary>
    [Test]
    public void DefaultMode_DoesNotCreateNativeHost()
    {
        var view = new VideoView { Engine = new FakeEngine(() => true) };
        Assert.That(view.PresentationMode, Is.EqualTo(VideoPresentationMode.SharedComposition));
        Assert.That(view.Children, Is.Empty);
        Assert.That(view.PresentationDiagnostics.Path, Is.EqualTo(VideoPresentationPath.None));
        Assert.That(view.DirectSurfaceHwnd, Is.EqualTo(nint.Zero));

        view.ForceCompatibility = true;
        view.SimulateContextLoss();
        Assert.That(view.LastPresentationError, Does.Contain("上下文"));
        Assert.That(view.Children, Is.Empty);
        view.PresentationMode = VideoPresentationMode.DirectSwapchain;
        if (OperatingSystem.IsWindows()) Assert.That(view.Children.Single(), Is.TypeOf<DirectSwapchainHost>());
        else Assert.That(view.Children, Is.Empty);
        view.PresentationMode = VideoPresentationMode.SharedComposition;
        Assert.That(view.Children, Is.Empty);
        CompleteDrain(view.DetachEngineAsync());
    }

    private static SharedCompositionHost CreateHost()
    {
        Dispatcher.UIThread.VerifyAccess();
        return new SharedCompositionHost(new Control());
    }

    private static void PumpUntilCompleted(Task task)
    {
        Dispatcher dispatcher = Dispatcher.UIThread;
        var timeout = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (!task.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            dispatcher.RunJobs();
            spin.SpinOnce();
        }

        Assert.That(task.IsCompleted, Is.True, "Timed out waiting for shared composition work.");
    }

    private static void CompleteDrain(Task drain)
    {
        PumpUntilCompleted(drain);
        drain.GetAwaiter().GetResult();
    }

    private static void FinishHost(SharedCompositionHost host, params ControlledImage[] images)
    {
        foreach (ControlledImage image in images) image.CompleteRelease();

        host.Dispose();
        Task drain = host.DrainAsync();
        PumpUntilCompleted(drain);
        _ = drain.Exception;
    }

    private static ICompositionImportedGpuImage UnexpectedImport(SharedTextureSlotExport slot) =>
        throw new InvalidOperationException($"Unexpected import of slot {slot.SlotIndex}.");

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_shared")]
    private static extern ref SharedCompositionHost GetSharedHost(VideoView view);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_surfaceAttached")]
    private static extern ref bool DirectSurfaceAttached(VideoView view);

    private sealed class ControlledImage : ICompositionImportedGpuImage
    {
        private readonly TaskCompletionSource _disposalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;

        public Task ImportCompleted => Task.CompletedTask;
        public bool IsLost => false;
        public Task DisposalStarted => _disposalStarted.Task;
        public bool IsReleased => _disposalStarted.Task.IsCompletedSuccessfully && _release.Task.IsCompletedSuccessfully;
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool DisposedOnUiThread { get; private set; }

        public void CompleteRelease() => _release.TrySetResult();

        public void FailRelease(Exception exception) => _release.TrySetException(exception);

        public ValueTask DisposeAsync()
        {
            DisposedOnUiThread = Dispatcher.UIThread.CheckAccess();
            Interlocked.Increment(ref _disposeCalls);
            _disposalStarted.TrySetResult();
            return new ValueTask(_release.Task);
        }
    }

    private sealed class FakeEngine(Func<bool> imagesReleased) : ISharedTextureRenderEngine
    {
        private readonly TaskCompletionSource _detachStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<SharedTextureTargetRequest> AttachRequests { get; } = [];
        public int SlotQueries { get; private set; }
        public int DetachCalls { get; private set; }
        public int DirectDetachCalls { get; private set; }
        public bool ImagesReleasedAtLastDetach { get; private set; }
        public bool DetachStartedOnUiThread { get; private set; }
        public Task DetachStarted => _detachStarted.Task;
        public Task? DetachGate { get; init; }
        public InvalidOperationException? DetachFailure { get; init; }
        public InvalidOperationException? DirectDetachFailure { get; init; }
        public bool IsSharedTargetAttached { get; private set; }

        public void AttachSharedTarget(SharedTextureTargetRequest request)
        {
            AttachRequests.Add(request);
            IsSharedTargetAttached = true;
        }

        public IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()
        {
            SlotQueries++;
            SharedTextureTargetRequest request = AttachRequests[^1];
            return [CreateExport(0, request), CreateExport(1, request)];
        }

        public void DetachSharedTarget()
        {
            if (DetachGate is not null) throw new InvalidOperationException("Use asynchronous detach for this engine.");
            DetachCalls++;
            ImagesReleasedAtLastDetach = imagesReleased();
            FinishDetach();
        }

        public async Task DetachSharedTargetAsync()
        {
            if (DetachGate is not { } gate)
            {
                DetachSharedTarget();
                return;
            }

            DetachCalls++;
            ImagesReleasedAtLastDetach = imagesReleased();
            DetachStartedOnUiThread = Dispatcher.UIThread.CheckAccess();
            _detachStarted.TrySetResult();
            await gate.ConfigureAwait(false);
            FinishDetach();
        }

        private void FinishDetach()
        {
            if (DetachFailure is not null) throw DetachFailure;

            IsSharedTargetAttached = false;
        }

        bool ISharedTextureRenderEngine.IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind) =>
            handleKind == SharedTextureHandleKind.D3D11NtHandle && syncKind == SharedTextureSyncKind.Win32KeyedMutex;

        void ISharedTextureRenderEngine.ResizeSharedTarget(int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        SharedTextureFrameToken ISharedTextureRenderEngine.RenderSharedFrame() => throw new NotSupportedException();
        void ISharedTextureRenderEngine.CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded) => throw new NotSupportedException();
        string IVideoRenderEngine.BackendName => nameof(FakeEngine);
        bool IVideoRenderEngine.IsInitialized => true;
        VideoRenderOptions IVideoRenderEngine.RenderOptions { get; set; }
        void IVideoRenderEngine.SetHookShaders(IReadOnlyList<MpvHookShader> shaders) => throw new NotSupportedException();
        void IVideoRenderEngine.Initialize() => throw new NotSupportedException();
        void IVideoRenderEngine.AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        void IVideoRenderEngine.DetachSurface()
        {
            DirectDetachCalls++;
            if (DirectDetachFailure is not null) throw DirectDetachFailure;
        }
        void IVideoRenderEngine.SubmitFrame(VideoFrameData frame) => throw new NotSupportedException();
        void IVideoRenderEngine.RenderFrame() => throw new NotSupportedException();
        void IVideoRenderEngine.Resize(int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        void IDisposable.Dispose() => throw new NotSupportedException();

        private static SharedTextureSlotExport CreateExport(int slot, SharedTextureTargetRequest request) =>
            new(slot, slot + 1, request.PreferredHandleKind, request.Format, request.PixelWidth, request.PixelHeight, 1, 0);
    }
}
