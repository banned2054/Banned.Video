using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Banned.Video.Avalonia.Models;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using BitmapFormat = Avalonia.Platform.PixelFormat;

namespace Banned.Video.Avalonia.Presentation.Controls;

public sealed partial class VideoView
{
    private IReadbackRenderEngine? _readback;
    private Task? _readbackDrain;
    private WriteableBitmap? _bitmap;
    private CompositionFrame _compositionFrame;
    private CompositionFrame _compositionFrameBeforePending;
    private string? _fallbackReason;
    private long _generation;
    private long _bitmapFrames;
    private long _bitmapBytes;
    private long _bitmapAllocations;
    private TimeSpan _readbackLatency;
    private readonly BitmapPresenter _presenter = new() { IsHitTestVisible = false };
    private bool _forceCompatibility;
    private PixelSize _pendingSize;

    /// <summary>
    ///     <para>合成目标保留的画面或等待复制的回读帧。</para>
    ///     <para>Image retained by the composition target or awaiting readback.</para>
    /// </summary>
    private enum CompositionFrame
    {
        /// <summary>
        ///     <para>无保留画面。</para>
        ///     <para>No retained image.</para>
        /// </summary>
        None,

        /// <summary>
        ///     <para>已显示的画面可在同一会话重挂后复用。</para>
        ///     <para>The displayed frame can be reused after reattachment in the same session.</para>
        /// </summary>
        Displayed,

        /// <summary>
        ///     <para>等待新目标接受重绘。</para>
        ///     <para>Waiting for the new target to accept a redraw.</para>
        /// </summary>
        Redraw,

        /// <summary>
        ///     <para>普通回读在途。</para>
        ///     <para>Regular readback in flight.</para>
        /// </summary>
        Readback,

        /// <summary>
        ///     <para>重绘回读在途。</para>
        ///     <para>Redraw readback in flight.</para>
        /// </summary>
        RedrawReadback,

        /// <summary>
        ///     <para>只排空旧会话的回读。</para>
        ///     <para>Drain the previous session without publishing.</para>
        /// </summary>
        DiscardReadback
    }

    /// <summary>
    ///     <para>回读提交后必须先取回结果。</para>
    ///     <para>A submitted readback must be consumed first.</para>
    /// </summary>
    private bool ReadbackPending =>
        _compositionFrame is CompositionFrame.Readback or CompositionFrame.RedrawReadback or CompositionFrame.DiscardReadback;

    /// <summary>
    ///     <para>获取实际附着的目标与累计开销。共享和回读帧均只在消费者成功接收后计数。</para>
    ///     <para>Gets the attached target and cumulative costs. Shared and readback frames count only after successful consumption.</para>
    /// </summary>
    internal VideoPresentationDiagnostics PresentationDiagnostics
    {
        get
        {
            bool android = _android is { Presented: true };
            VideoPresentationPath path = _surfaceAttached ? VideoPresentationPath.DirectSwapchain :
                                         android || _shared.IsAttached ? VideoPresentationPath.GpuShared :
                                         _bitmap is not null ? VideoPresentationPath.CpuReadback : VideoPresentationPath.None;
            bool shared = path == VideoPresentationPath.GpuShared;
            return new VideoPresentationDiagnostics(_presentationMode, path, _engine?.BackendName ?? string.Empty,
                                                    (_engine as IReadbackRenderEngine)?.AdapterName, _shared.Adapter,
                                                    android ? SharedTextureHandleKind.AHardwareBuffer : shared ? _shared.HandleKind : SharedTextureHandleKind.None,
                                                    android ? SharedTextureSyncKind.PosixFdSemaphore : shared ? _shared.SyncKind : SharedTextureSyncKind.None,
                                                    IsCompositionAttached ? _sharedPixelWidth : _pixelWidth,
                                                    IsCompositionAttached ? _sharedPixelHeight : _pixelHeight,
                                                    _generation, SharedFramesDelivered + _bitmapFrames,
                                                    _shared.UpdateAllocations + _bitmapAllocations, _bitmapBytes,
                                                    _readbackLatency, _fallbackReason, LastPresentationError);
        }
    }

    /// <summary>
    ///     <para>在沙盒中停用共享协商，验证兼容路径和模式恢复。</para>
    ///     <para>Disables sharing in the sandbox to exercise compatibility presentation and restoration.</para>
    /// </summary>
    internal bool ForceCompatibility
    {
        get => _forceCompatibility;
        set
        {
            if (_forceCompatibility == value || _shuttingDown) return;
            _forceCompatibility = value;
            if (_presentationMode != VideoPresentationMode.SharedComposition) return;

            _ = DetachComposition();
            ResetNegotiation();
        }
    }

    /// <summary>
    ///     <para>暂缓归还实际共享令牌，供沙盒测试槽位耗尽。</para>
    ///     <para>Defers real shared token returns for sandbox slot exhaustion tests.</para>
    /// </summary>
    internal bool HoldSharedFrames
    {
        get => _shared.HoldFrames;
        set => _shared.HoldFrames = value;
    }

    /// <summary>
    ///     <para>获取暂缓归还的令牌数量。</para>
    ///     <para>Gets the number of deferred token returns.</para>
    /// </summary>
    internal int SharedFramesHeld => _shared.FramesHeld;

    /// <summary>
    ///     <para>获取未能取得有效共享令牌的累计次数。</para>
    ///     <para>Gets the total number of attempts without a valid shared token.</para>
    /// </summary>
    internal long SharedFramesSkipped => _shared.FramesSkipped + _androidSkipped;

    /// <summary>
    ///     <para>模拟合成器上下文丢失，保留引擎中的帧、画质选项和脚本。</para>
    ///     <para>Simulates compositor context loss while retaining the engine's frame, quality options and shaders.</para>
    /// </summary>
    internal void SimulateContextLoss()
    {
        if (_shuttingDown || _presentationMode != VideoPresentationMode.SharedComposition) return;
        if (_readback is not null && !_forceCompatibility && _engine is ISharedTextureRenderEngine)
        {
            // 仅作废缓存，让普通合成节拍检测自动降级结论失效并发起排空。
            _shared.ResetInterop();
            return;
        }
        RecoverComposition("合成器上下文已丢失（模拟）。");
    }

    /// <summary>
    ///     <para>绘制最近完成的回读位图。GPU 共享使用独立的合成视觉对象。</para>
    ///     <para>Draws the latest completed readback bitmap. GPU sharing uses a separate composition visual.</para>
    /// </summary>
    private sealed class BitmapPresenter : Control
    {
        internal WriteableBitmap? Frame;

        /// <summary>
        ///     <para>按当前布局绘制，避免位图的物理尺寸影响父控件测量。</para>
        ///     <para>Draws to the arranged bounds without imposing the bitmap's pixel dimensions on layout.</para>
        /// </summary>
        public override void Render(DrawingContext context)
        {
            if (Frame is { } bitmap) context.DrawImage(bitmap, new Rect(Bounds.Size));
        }
    }

    /// <summary>
    ///     <para>获取最近一次合成排空的确认任务。</para>
    ///     <para>Gets the confirmation task of the latest composition drain.</para>
    /// </summary>
    private Task CompositionDrain => _androidDrain ?? _readbackDrain ?? _shared.DrainAsync();

    /// <summary>
    ///     <para>停止提交并排空当前合成目标。仅尺寸重建时保留已显示的位图。</para>
    ///     <para>Stops submission and drains the composition target. Only a resize retains the displayed bitmap.</para>
    /// </summary>
    private Task DetachComposition(bool resizing = false, bool recovering = false)
    {
        PollSharedDelivery();
        FailFrame("呈现目标已分离。");
        _compositionFrame = (resizing || recovering) &&
                            _compositionFrame is CompositionFrame.Displayed or CompositionFrame.Redraw or CompositionFrame.RedrawReadback
            ? CompositionFrame.Redraw : CompositionFrame.None;
        if (_android is not null || _androidDrain is not null) return DrainAndroid();
        if (_readbackDrain is not null || _readback is not { } target)
        {
            // 尺寸排空期间或重挂失败后，仍可能切页、切换模式或更换引擎。
            if (!resizing) ClearDisplayedBitmap();
            return _readbackDrain ?? _shared.Detach();
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _readbackDrain = completion.Task;
        _ = DrainReadbackAsync(target, completion, resizing);
        return completion.Task;
    }

    /// <summary>
    ///     <para>释放当前显示的位图并移除其视觉对象。</para>
    ///     <para>Releases the displayed bitmap and removes its visual.</para>
    /// </summary>
    private void ClearDisplayedBitmap()
    {
        if (_presenter.Frame is not { } displayed) return;
        _presenter.Frame = null;
        Children.Remove(_presenter);
        displayed.Dispose();
    }

    /// <summary>
    ///     <para>停止写入位图，只有确认排空时才放弃引擎引用。</para>
    ///     <para>Stops writing to the bitmap and relinquishes the engine reference only after a confirmed drain.</para>
    /// </summary>
    private async Task DrainReadbackAsync(IReadbackRenderEngine target, TaskCompletionSource completion, bool resizing)
    {
        try
        {
            if (!ReferenceEquals(_bitmap, _presenter.Frame)) _bitmap?.Dispose();
            _bitmap = null;
            if (!resizing) ClearDisplayedBitmap();
            await target.DetachReadbackTargetAsync().ConfigureAwait(false);
            _readback = null;
            completion.SetResult();
        }
        catch (OperationCanceledException exception)
        {
            completion.SetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
            _ = completion.Task.Exception;
        }
    }

    /// <summary>
    ///     <para>作废上一宿主的异步探测结果和降级决策。</para>
    ///     <para>Invalidates asynchronous probes and fallback decisions from the previous host.</para>
    /// </summary>
    private void ResetNegotiation()
    {
        _shared.ResetInterop();
        _pendingSize = default;
        _fallbackReason = null;
        _lastError = null;
        _sharedAttachSkips = 0;
    }

    /// <summary>
    ///     <para>停止使用失效上下文，排空后重新探测。失败的排空始终阻止重挂。</para>
    ///     <para>Stops using a lost context and reprobes after draining. Failed drains always prevent reattachment.</para>
    /// </summary>
    private void RecoverComposition(string? error)
    {
        FailFrame(error ?? "合成呈现失败。");
        _ = DetachComposition(recovering: true);
        ResetNegotiation();
        _lastError = error;
        _sharedAttachSkips = SharedAttachRetryInterval;
    }

    /// <summary>
    ///     <para>保存本帧独立的消费任务，槽位再次使用不影响结果。</para>
    ///     <para>Keeps this frame’s consumption task independent of subsequent slot reuse.</para>
    /// </summary>
    internal void TrackSharedDelivery(VideoFrameStamp stamp, Task<bool> consumption)
    {
        if (_pendingFrame != stamp) return;
        _sharedDelivery = consumption;
        SubmitFrame(VideoPresentationPath.GpuShared);
        PollSharedDelivery();
    }

    /// <summary>
    ///     <para>在 UI 线程检查消费及槽位归还结果，不等待渲染线程。</para>
    ///     <para>Checks consumption and slot return on the UI thread without waiting for the render thread.</para>
    /// </summary>
    private void PollSharedDelivery()
    {
        if (_sharedDelivery is not { IsCompleted: true } delivery) return;
        if (delivery.IsCompletedSuccessfully && delivery.Result)
        {
            _compositionFrame = CompositionFrame.Displayed;
            DeliverFrame(VideoPresentationPath.GpuShared);
        }
        else
            FailFrame(delivery.Exception?.GetBaseException().Message ?? "共享帧消费失败。");
    }

    /// <summary>
    ///     <para>重挂后优先使用新帧，暂忙时保留重绘请求。</para>
    ///     <para>Prefers fresh input after resize and retains redraw requests while busy.</para>
    /// </summary>
    internal bool PrepareCompositionFrame(out bool redraw)
    {
        bool ready = PrepareFrame();
        redraw = !ready && _compositionFrame == CompositionFrame.Redraw;
        return ready || redraw;
    }

    /// <summary>
    ///     <para>共享重绘已提交或被明确拒绝。</para>
    ///     <para>Completes a submitted or explicitly rejected shared redraw.</para>
    /// </summary>
    internal void FinishSharedRedraw(bool accepted)
    {
        if (_compositionFrame == CompositionFrame.Redraw)
            _compositionFrame = accepted ? CompositionFrame.Displayed : CompositionFrame.None;
    }

    /// <summary>
    ///     <para>合成节拍只采纳最新尺寸，连续拖动时继续使用旧目标绘制，直到尺寸稳定。</para>
    ///     <para>Uses only the latest size, drawing with the previous target while a resize is in motion.</para>
    /// </summary>
    private void OnSharedTick(IVideoRenderEngine engine, int width, int height)
    {
        PollSharedDelivery();
        var size = new PixelSize(width, height);
        // 旧目标排空后按最新尺寸重试共享。仅支持共享的引擎也不必等完原尺寸的退避。
        if (_fallbackReason is not null &&
            !IsCompositionAttached &&
            _shared.RejectedTargetSize is { } rejected &&
            rejected != size)
        {
            _fallbackReason = null;
            _lastError = null;
            _sharedAttachSkips = 0;
        }

        if (_sharedAttachSkips > 0)
        {
            _sharedAttachSkips--;
            return;
        }

        try
        {
            if (OperatingSystem.IsAndroid() &&
                EnableAndroidSharedTexture &&
                !_forceCompatibility &&
                _fallbackReason is null &&
                engine is IAndroidSharedTextureEngine android)
            {
                TickAndroid(android, size);
                return;
            }

            if (_fallbackReason is not null &&
                !OperatingSystem.IsAndroid() &&
                !_forceCompatibility &&
                engine is ISharedTextureRenderEngine &&
                !_shared.IsFallbackCurrent)
            {
                RecoverComposition("原合成器上下文已失效，正在重新协商共享纹理。");
                return;
            }

            PixelSize? target = _shared.TargetSize ?? _bitmap?.PixelSize;
            bool sizeChanged = target.HasValue && target != size;
            bool resizing = sizeChanged && size == _pendingSize && IsCompositionAttached;
            _pendingSize = sizeChanged ? size : default;
            if (resizing && _shared.IsAttached && !_pendingFrame.HasValue)
            {
                _ = DetachComposition(resizing: true);
                _pendingSize = default;
                return;
            }

            if (!IsCompositionAttached)
            {
                if (!TryAttachComposition(engine, width, height)) return;
                PixelSize attached = _shared.TargetSize ?? size;
                _sharedPixelWidth  = attached.Width;
                _sharedPixelHeight = attached.Height;
                _generation++;
                _lastError = null;
                ResetAllocationStatistics();
            }

            if (engine is IReadbackRenderEngine { IsDeviceUnusable: true })
            {
                RecoverComposition("渲染设备不可用，正在排空呈现目标。");
                return;
            }

            if (_readback is { } readback)
            {
                RenderReadback(readback, resizing);
                return;
            }

            if (_shared.RenderFrame(_frameTick is null ? null : this))
            {
                if (_presenter.Frame is not null) ClearDisplayedBitmap();
                AllocatedBytesLastFrame = _shared.LastRenderAllocationBytes;
                RecordSteadyStateSample(AllocatedBytesLastFrame);
            }
            else if (_shared.Failure != SharedCompositionFailureKind.None)
            {
                RecoverComposition(_shared.LastError);
            }
        }
        catch (Exception exception)
        {
            RecoverComposition(exception.GetType().Name + ": " + exception.Message);
        }
    }

    /// <summary>
    ///     <para>优先共享。只有明确的能力或导入失败才改用离屏合成，且须等待回滚成功。</para>
    ///     <para>Prefers sharing. Only definite capability or import failures permit offscreen composition after successful rollback.</para>
    /// </summary>
    private bool TryAttachComposition(IVideoRenderEngine engine, int width, int height)
    {
        _androidDrain = null;
        _readbackDrain = null;
        if (OperatingSystem.IsAndroid() && !_forceCompatibility) _fallbackReason ??= "Android 共享纹理未启用或不可用。";
        if (_forceCompatibility) _fallbackReason = "已显式禁用共享纹理。";
        if (engine is not ISharedTextureRenderEngine shared) _fallbackReason ??= "引擎未实现共享纹理。";
        else if (_fallbackReason is null)
        {
            if (_shared.Failure == SharedCompositionFailureKind.ContextLost)
            {
                RecoverComposition(_shared.LastError);
                return false;
            }

            PixelSize importing = _shared.TargetSize ?? new PixelSize(width, height);
            if (_shared.TryAttach(shared, importing.Width, importing.Height)) return true;
            if (!_shared.CanFallBack)
            {
                if (_shared.Failure != SharedCompositionFailureKind.NotReady) RecoverComposition(_shared.LastError);
                return false;
            }

            _fallbackReason = _shared.LastError;
            if (!IsPresentationDrainConfirmed) return false;
        }

        if (engine is not IReadbackRenderEngine target)
        {
            _lastError = $"共享不可用（{_fallbackReason}），引擎未实现离屏回读。";
            _sharedAttachSkips = SharedAttachRetryInterval;
            return false;
        }

        if (target.IsReadbackTargetAttached || engine is ISharedTextureRenderEngine { IsSharedTargetAttached: true })
            throw new InvalidOperationException("引擎仍持有其他呈现目标。");

        try
        {
            target.AttachReadbackTarget(width, height);
        }
        catch
        {
            if (target.IsReadbackTargetAttached) _readback = target;
            throw;
        }

        _readback = target;
        _bitmap = CreateReadbackBitmap(new PixelSize(width, height));
        return true;
    }

    /// <summary>
    ///     <para>创建回读目标所需的 BGRA 位图。</para>
    ///     <para>Creates the BGRA bitmap required by the readback target.</para>
    /// </summary>
    private static WriteableBitmap CreateReadbackBitmap(PixelSize size) =>
        new(size, new Vector(96, 96), BitmapFormat.Bgra8888, AlphaFormat.Opaque);

    /// <summary>
    ///     <para>只复制已完成的帧，按位图实际行距写入。单独记录位图更新与引擎提交分配。</para>
    ///     <para>Copies only completed frames using the bitmap's actual stride. Tracks bitmap updates separately from engine submission.</para>
    /// </summary>
    private void RenderReadback(IReadbackRenderEngine engine, bool resizing)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long copyAllocations = 0;
        if (ReadbackPending)
        {
            // 切换节拍后仍需排空旧帧，但不能写入呈现器正在显示的位图。
            if (_compositionFrame == CompositionFrame.DiscardReadback && ReferenceEquals(_bitmap, _presenter.Frame))
                _bitmap = CreateReadbackBitmap(_bitmap!.PixelSize);

            bool copied;
            using (ILockedFramebuffer pixels = _bitmap!.Lock())
            {
                if (pixels.Format != BitmapFormat.Bgra8888 || pixels.RowBytes < checked(_sharedPixelWidth * 4))
                    throw new NotSupportedException("离屏合成需要正行距的 BGRA8888 位图。");

                long copyStart = GC.GetAllocatedBytesForCurrentThread();
                copied = engine.TryCopyReadbackFrame(pixels.Address, pixels.RowBytes);
                copyAllocations = GC.GetAllocatedBytesForCurrentThread() - copyStart;
            }

            // 尺寸连续变化时也必须等在途帧交付，避免反复在首帧前撤销目标。
            if (!copied)
            {
                _bitmapAllocations += GC.GetAllocatedBytesForCurrentThread() - before - copyAllocations;
                return;
            }

            CompositionFrame copiedFrame = _compositionFrame;
            _compositionFrame = CompositionFrame.None;
            if (copiedFrame == CompositionFrame.DiscardReadback) return;
            WriteableBitmap? previous = _presenter.Frame;
            _presenter.Frame = _bitmap;
            if (previous is null) Children.Insert(0, _presenter);
            else if (!ReferenceEquals(previous, _bitmap)) previous.Dispose();
            if (copiedFrame == CompositionFrame.Readback) _bitmapFrames++;
            _bitmapBytes += (long)_sharedPixelWidth * _sharedPixelHeight * 4;
            _readbackLatency = engine.LastReadbackLatency;
            _presenter.InvalidateVisual();
            if (_frameTick is not null) _compositionFrame = CompositionFrame.Displayed;
            if (copiedFrame == CompositionFrame.Readback) DeliverFrame(VideoPresentationPath.CpuReadback);
        }

        long renderStart = GC.GetAllocatedBytesForCurrentThread();
        _bitmapAllocations += renderStart - before - copyAllocations;
        if (resizing && !_pendingFrame.HasValue)
        {
            _ = DetachComposition(resizing: true);
            _pendingSize = default;
            return;
        }

        if (!PrepareCompositionFrame(out bool redraw)) return;
        renderStart = GC.GetAllocatedBytesForCurrentThread();
        if (!engine.RenderReadbackFrame())
        {
            if (_frameTick is not null && engine.LastReadbackFrameRejected)
            {
                if (redraw) _compositionFrame = CompositionFrame.None;
                else RejectSourceFrame("回读引擎拒绝了源帧。");
            }
            return;
        }
        _compositionFrame = redraw ? CompositionFrame.RedrawReadback : CompositionFrame.Readback;
        AllocatedBytesLastFrame = GC.GetAllocatedBytesForCurrentThread() - renderStart + copyAllocations;
        RecordSteadyStateSample(AllocatedBytesLastFrame);
        if (!redraw) SubmitFrame(VideoPresentationPath.CpuReadback);
    }
}
