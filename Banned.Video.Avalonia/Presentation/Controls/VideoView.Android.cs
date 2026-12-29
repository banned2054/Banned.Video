using Avalonia;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;

namespace Banned.Video.Avalonia.Presentation.Controls;

public sealed partial class VideoView
{
    /// <summary>
    ///     <para>是否在 Android EGL 宿主上优先启用共享纹理直采；默认启用，非 EGL、探测失败或运行故障时自动回退至回读。</para>
    ///     <para>Whether to prefer shared-texture direct sampling on Android EGL hosts; enabled by default with automatic fallback to readback on non-EGL hosts, probe failures or runtime faults.</para>
    /// </summary>
    internal bool EnableAndroidSharedTexture { get; set; } = true;

    /// <summary>
    ///     <para>累计 Vulkan 共享提交次数。</para>
    ///     <para>Cumulative Vulkan shared submissions.</para>
    /// </summary>
    internal long AndroidVulkanSubmissions { get; private set; }

    /// <summary>
    ///     <para>累计 GLES 绘制提交次数。</para>
    ///     <para>Cumulative GLES draw submissions.</para>
    /// </summary>
    internal long AndroidGlSubmissions => _androidDraws;

    /// <summary>
    ///     <para>累计共享回退次数。</para>
    ///     <para>Cumulative shared presentation fallbacks.</para>
    /// </summary>
    internal long AndroidFallbacks { get; private set; }

    /// <summary>
    ///     <para>在指定次数的成功绘制后模拟可恢复故障。</para>
    ///     <para>Injects a recoverable failure after the specified number of successful draws.</para>
    /// </summary>
    internal long AndroidFailAfterFrames { get; set; } = -1;

    /// <summary>
    ///     <para>启用后改用独立的 GLES 合成对照宿主，默认使用 Skia 直采路径。</para>
    ///     <para>When enabled, uses the legacy standalone GLES composition host instead of the default Skia direct-sampling path.</para>
    /// </summary>
    internal bool UseAndroidLegacyComposition { get; set; }

    /// <summary>
    ///     <para>可选接收 Android Skia 直采上下文就绪与排空释放的轻量诊断回调。</para>
    ///     <para>Optional lightweight callback receiving Android Skia context initialization and drain diagnostics.</para>
    /// </summary>
    internal Action<string>? AndroidDiagnosticCallback { get; set; }

    /// <summary>
    ///     <para>获取最近一次或当前活动 Android Skia 直采视觉对象的诊断快照。</para>
    ///     <para>Gets the diagnostic snapshot from the active or most recent Android Skia direct-sampling visual.</para>
    /// </summary>
    internal AndroidSkiaDiagnostics? AndroidSkiaDiagnostics =>
        (_android as AndroidDirectHost)?.SkiaDiagnostics ?? _lastAndroidSkiaDiagnostics;

    private AndroidPresentationHost? _android;
    private AndroidSkiaDiagnostics? _lastAndroidSkiaDiagnostics;
    private Task? _androidDrain;
    private Action? _androidAckCallback;
    private int _androidAckPosted;
    private long _androidDraws;
    private long _androidDelivered;
    private long _androidSkipped;

    /// <summary>
    ///     <para>启动异步协商，在同一 UI 节拍消费已准备好的共享帧。</para>
    ///     <para>Starts asynchronous negotiation and consumes ready shared frames on the UI tick.</para>
    /// </summary>
    private void TickAndroid(IAndroidSharedTextureEngine engine, PixelSize size)
    {
        bool redraw = false;
        try
        {
            if (_android is null)
            {
                if (ElementComposition.GetElementVisual(this)?.Compositor is not { } compositor) return;
                _readbackDrain = null;
                _androidDrain = null;
                _android = UseAndroidLegacyComposition
                    ? new AndroidCompositionHost(this, engine, compositor)
                    : new AndroidDirectHost(this, engine, compositor, new AndroidSkiaVisual(AndroidDiagnosticCallback));
                // 合成确认与下一次取帧共用节拍，缩短异步提交完成后的等待。
                _renderTimer.Interval = TimeSpan.FromMilliseconds(8);
            }
            if (_android.Size is null)
            {
                if (!_android.TryAttach(size)) return;
                _sharedPixelWidth = size.Width;
                _sharedPixelHeight = size.Height;
                _generation++;
                _lastError = null;
                ResetAllocationStatistics();
            }
            if (!PollAndroid(_android)) return;
            if (_android.Size != size && _pendingSize == size && !_pendingFrame.HasValue)
            {
                _ = DetachComposition(resizing: true);
                _pendingSize = default;
                return;
            }
            _pendingSize = _android.Size != size ? size : default;
            int output = _android.FindOutput();
            if (output < 0)
            {
                _androidSkipped++;
                return;
            }
            if (AndroidFailAfterFrames >= 0 && _androidDraws >= AndroidFailAfterFrames)
            {
                AndroidFailAfterFrames = -1;
                throw new InvalidOperationException("Injected Android composition failure");
            }
            if (!PrepareCompositionFrame(out redraw)) return;

            long before = GC.GetAllocatedBytesForCurrentThread();
            var token = engine.RenderSharedFrame(out var reason);
            AllocatedBytesLastFrame = GC.GetAllocatedBytesForCurrentThread() - before;
            if (!token.IsValid)
            {
                _androidSkipped++;
                if (reason == SharedFrameSkipReason.GpuBusy) return;
                if (reason != SharedFrameSkipReason.FrameRejected) throw new InvalidOperationException("Invalid Android frame");
                if (redraw) FinishSharedRedraw(false);
                else RejectSourceFrame("共享引擎拒绝了源帧。");
                return;
            }
            AndroidVulkanSubmissions++;
            _android.Present(token, output, redraw, ref _androidDraws);
            RecordSteadyStateSample(AllocatedBytesLastFrame);
            PollAndroid(_android);
        }
        catch (Exception ex)
        {
            // 合成提交成功前不通知调度器，回读路径可继续使用本次待交付的源帧。
            _fallbackReason = ex.GetType().Name + ": " + ex.Message;
            AndroidFallbacks++;
            if (_compositionFrame == CompositionFrame.Displayed) _compositionFrame = CompositionFrame.Redraw;
            _ = DrainAndroid(fallback: true);
        }
    }

    /// <summary>
    ///     <para>确认上一帧后才能复用调度器的待交付位置。</para>
    ///     <para>Reuses the scheduler's pending slot only after confirming the preceding frame.</para>
    /// </summary>
    private bool PollAndroid(AndroidPresentationHost host)
    {
        if (!host.Poll(out bool delivered, out bool redraw)) return false;
        if (redraw)
            FinishSharedRedraw(true);
        if (delivered)
        {
            _androidDelivered++;
            _compositionFrame = CompositionFrame.Displayed;
            SubmitFrame(VideoPresentationPath.GpuShared);
            DeliverFrame(VideoPresentationPath.GpuShared);
        }
        return ReferenceEquals(host, _android) && !_shuttingDown;
    }

    /// <summary>
    ///     <para>在合成线程确认新帧后立即唤醒 UI 线程回收槽位并检查下一帧，消除定时器轮询延迟。</para>
    ///     <para>Wakes the UI thread immediately after compositor acknowledgement to return slots and check the next frame.</para>
    /// </summary>
    internal void ScheduleAndroidAckPoll()
    {
        if (Interlocked.Exchange(ref _androidAckPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(_androidAckCallback ??= OnAndroidAcknowledged, DispatcherPriority.Render);
    }

    /// <summary>
    ///     <para>在 UI 线程处理合成确认唤醒，与常规渲染节拍共用同步路径。</para>
    ///     <para>Handles compositor acknowledgement wakeups on the UI thread using the regular render tick path.</para>
    /// </summary>
    private void OnAndroidAcknowledged()
    {
        Volatile.Write(ref _androidAckPosted, 0);
        if (_shuttingDown || _renderPaused || _android is null) return;
        OnRenderTick(this, EventArgs.Empty);
    }

    /// <summary>
    ///     <para>先撤销活动代次，排空任务独占旧目标。</para>
    ///     <para>Retires the active generation before handing its target to the drain task.</para>
    /// </summary>
    private Task DrainAndroid(bool fallback = false)
    {
        if (_android is not { } host) return _androidDrain ?? Task.CompletedTask;
        if (host is AndroidDirectHost { SkiaDiagnostics: { } diagnostics })
            _lastAndroidSkiaDiagnostics = diagnostics;
        _android = null;
        _renderTimer.Interval = RenderInterval;
        return _androidDrain = host.DrainAsync(fallback);
    }

    private Task _androidCleanup = Task.CompletedTask;
    private Task? _joinedDrain;
    private Task? _joinedTarget;

    /// <summary>
    ///     <para>保留回退后仍由合成器持有的资源清理任务。</para>
    ///     <para>Tracks compositor cleanup that outlives fallback.</para>
    /// </summary>
    internal void TrackAndroidCleanup(Task cleanup)
    {
        _joinedDrain = null;
        _androidCleanup = _androidCleanup.IsCompletedSuccessfully ? cleanup : Task.WhenAll(_androidCleanup, cleanup);
    }

    /// <summary>
    ///     <para>最终解绑须等待每一代清理，重复调用复用同一任务。</para>
    ///     <para>Final detach waits for all generations and reuses the same task across calls.</para>
    /// </summary>
    internal Task JoinAndroidCleanup(Task target)
    {
        if (_joinedDrain is not null && ReferenceEquals(target, _joinedTarget)) return _joinedDrain;
        if (_androidCleanup.IsCompletedSuccessfully) return target;
        _joinedTarget = target;
        return _joinedDrain = Task.WhenAll(target, _androidCleanup);
    }
}
