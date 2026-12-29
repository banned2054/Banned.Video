using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>统一 Android 两条合成路径的提交、确认和分离。</para>
///     <para>Unifies submission, acknowledgement and detach across Android composition paths.</para>
/// </summary>
internal abstract class AndroidPresentationHost
{
    /// <summary>
    ///     <para>已附着目标的物理尺寸。</para>
    ///     <para>Physical size of the attached target.</para>
    /// </summary>
    internal PixelSize? Size { get; private protected set; }

    /// <summary>
    ///     <para>合成器是否已接收首帧。</para>
    ///     <para>Whether the compositor has accepted the first frame.</para>
    /// </summary>
    internal bool Presented { get; private protected set; }

    /// <summary>
    ///     <para>尝试建立本代目标。</para>
    ///     <para>Tries to establish the target for this generation.</para>
    /// </summary>
    internal abstract bool TryAttach(PixelSize size);

    /// <summary>
    ///     <para>确认合成器可用并选择输出，负数表示暂忙。</para>
    ///     <para>Checks compositor availability and selects an output, returning a negative value when busy.</para>
    /// </summary>
    internal abstract int FindOutput();

    /// <summary>
    ///     <para>向合成器交接唯一在途帧。</para>
    ///     <para>Hands the single pending frame to the compositor.</para>
    /// </summary>
    internal abstract void Present(SharedTextureFrameToken token, int output, bool redraw, ref long draws);

    /// <summary>
    ///     <para>核对提交完成和来源帧，独立报告重绘。</para>
    ///     <para>Checks completion and frame identity, reporting redraws separately.</para>
    /// </summary>
    internal abstract bool Poll(out bool delivered, out bool redraw);

    /// <summary>
    ///     <para>停止接收新帧，在归还所有槽后分离。</para>
    ///     <para>Stops accepting frames and detaches after returning every slot.</para>
    /// </summary>
    internal abstract Task DrainAsync(bool fallback);
}

/// <summary>
///     <para>UI 发布后仅合成线程可修改栅栏，替换或排空确认后再由 UI 接管。</para>
///     <para>The compositor owns fences from publication until replacement or drain acknowledgement.</para>
/// </summary>
internal sealed class AndroidDirectFrame(nint buffer, PixelSize size)
{
    internal readonly nint Buffer = buffer;
    internal readonly PixelSize Size = size;
    internal SharedTextureFrameToken Token = SharedTextureFrameToken.Invalid;
    internal long Serial;
    internal int Ready = -1;
    internal int Done = -1;
    internal bool Sampled;
}

/// <summary>
///     <para>将交付确认与显示槽归还分开，保证重复绘制时仍持有纹理。</para>
///     <para>Separates delivery from slot return so redraws keep ownership of their texture.</para>
/// </summary>
internal abstract class AndroidDirectVisual : CompositionCustomVisualHandler
{
    private AndroidDirectFrame? _current;
    private long _acknowledged;
    private bool _stopped;
    internal volatile Exception? Failure;
    internal Action? NotifyAcknowledged;
    internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     <para>成功绘制时发布，重复绘制不改变序号。</para>
    ///     <para>Published after a successful draw and unchanged by redraws.</para>
    /// </summary>
    internal long Acknowledged => Volatile.Read(ref _acknowledged);

    /// <inheritdoc />
    public sealed override void OnMessage(object message)
    {
        if (_stopped) return;
        if (ReferenceEquals(message, Drained))
        {
            _stopped = true;
            _current = null;
            try
            {
                Release();
                Drained.TrySetResult();
            }
            catch (Exception error) { Drained.TrySetException(error); }
            return;
        }

        if (Failure != null || message is not AndroidDirectFrame frame) return;
        if (frame.Serial <= Acknowledged || (_current != null && _current.Serial != Acknowledged))
        {
            Failure = new InvalidOperationException("Unexpected Android frame order");
            return;
        }
        _current = frame;
        Invalidate();
    }

    /// <inheritdoc />
    public sealed override void OnRender(ImmediateDrawingContext drawingContext)
    {
        if (_stopped || Failure != null || _current is not { } frame) return;
        try
        {
            Draw(drawingContext, frame);
            if (frame.Done < 0) throw new InvalidOperationException("Missing Android consumer fence");
            long previous = Volatile.Read(ref _acknowledged);
            Volatile.Write(ref _acknowledged, frame.Serial);
            if (previous != frame.Serial) Volatile.Read(ref NotifyAcknowledged)?.Invoke();
        }
        catch (Exception error) { Failure = error; }
    }

    /// <summary>
    ///     <para>绘制并保存覆盖本次读取的消费栅栏。</para>
    ///     <para>Draws and stores a consumer fence covering this read.</para>
    /// </summary>
    protected abstract void Draw(ImmediateDrawingContext context, AndroidDirectFrame frame);

    /// <summary>
    ///     <para>仅在合成线程释放本代导入。</para>
    ///     <para>Releases this generation's imports on the compositor thread.</para>
    /// </summary>
    protected abstract void Release();
}

/// <summary>
///     <para>在 UI 线程维护三槽生产端，合成线程只接收已领取的帧。</para>
///     <para>Keeps the three-slot producer on the UI thread and sends acquired frames to the compositor.</para>
/// </summary>
internal sealed class AndroidDirectHost(VideoView owner, IAndroidSharedTextureEngine engine, Compositor compositor,
                                        AndroidDirectVisual handler) : AndroidPresentationHost
{
    private const int Count = AndroidCompositionHost.Count;
    private CompositionCustomVisual? _visual;
    private readonly AndroidDirectFrame?[] _slots = new AndroidDirectFrame[Count];
    private AndroidDirectFrame? _front;
    private AndroidDirectFrame? _pending;
    private VideoFrameStamp? _stamp;
    private long _started;
    private bool _redraw;
    private bool _ownsTarget;

    /// <summary>
    ///     <para>获取当前直采视觉对象的诊断快照（若使用 Skia 直采路径）。</para>
    ///     <para>Gets the diagnostic snapshot of the direct-sampling visual when using the Skia path.</para>
    /// </summary>
    internal AndroidSkiaDiagnostics? SkiaDiagnostics => (handler as AndroidSkiaVisual)?.Diagnostics;

    /// <inheritdoc />
    internal override bool TryAttach(PixelSize size)
    {
        if (engine.IsSharedTargetAttached || engine is IReadbackRenderEngine { IsReadbackTargetAttached: true })
            throw new InvalidOperationException("Existing presentation target");
        if (!engine.ProbeAndroidSharedTexture(out string? error)) throw new NotSupportedException(error ?? "Missing AHB/SyncFD");
        _ownsTarget = true;
        engine.AttachAndroidSharedTarget(size.Width, size.Height, Count);
        var slots = engine.GetSharedTextureSlots();
        if (slots.Count != Count) throw new InvalidOperationException("Expected three shared buffers");
        for (int i = 0; i < Count; i++)
        {
            var slot = slots[i];
            if (!slot.IsValid ||
                slot.SlotIndex != i ||
                slot.HandleKind != SharedTextureHandleKind.AHardwareBuffer ||
                slot.Format != SharedTexturePixelFormat.R8G8B8A8UNorm ||
                slot.PixelWidth != size.Width ||
                slot.PixelHeight != size.Height)
                throw new InvalidOperationException($"Invalid AHB slot {i}");
            _slots[i] = new AndroidDirectFrame(slot.TextureHandle, size);
        }
        Volatile.Write(ref handler.NotifyAcknowledged, owner.ScheduleAndroidAckPoll);
        _visual = compositor.CreateCustomVisual(handler);
        _visual.Size = new Vector(owner.Bounds.Width, owner.Bounds.Height);
        ElementComposition.SetElementChildVisual(owner, _visual);
        Size = size;
        return true;
    }

    /// <inheritdoc />
    internal override int FindOutput()
    {
        if (!ReferenceEquals(compositor, ElementComposition.GetElementVisual(owner)?.Compositor))
            throw new InvalidOperationException("Lost EGL compositor");
        _visual!.Size = new Vector(owner.Bounds.Width, owner.Bounds.Height);
        return 0;
    }

    /// <inheritdoc />
    internal override void Present(SharedTextureFrameToken token, int output, bool redraw, ref long draws)
    {
        var slot = _slots[token.SlotIndex]!;
        if (_pending != null || slot.Token.IsValid) throw new InvalidOperationException("Android slot still in use");
        if (!engine.TryTakeAndroidFence(token, out long serial, out int ready))
            throw new InvalidOperationException("TryTakeAndroidFence");
        slot.Token = token;
        slot.Serial = serial;
        slot.Ready = ready;
        slot.Sampled = false;
        _pending = slot;
        _stamp = owner.PendingFrame;
        _redraw = redraw;
        _started = Environment.TickCount64;
        _visual!.SendHandlerMessage(slot);
        draws++;
    }

    /// <inheritdoc />
    internal override bool Poll(out bool delivered, out bool redraw)
    {
        delivered = redraw = false;
        if (handler.Failure is { } failure) throw new InvalidOperationException(failure.Message, failure);
        if (_pending is not { } frame) return true;
        if (handler.Acknowledged != frame.Serial)
        {
            if (Environment.TickCount64 - _started >= 2000) throw new TimeoutException("Skia draw timed out");
            return false;
        }

        // 只归还已被替换的纹理，当前帧仍可能被动画或局部重绘采样。
        if (_front != null) Return(_front);
        _front = frame;
        _pending = null;
        Presented = true;
        if (owner.PendingFrame == _stamp)
        {
            redraw = _redraw;
            delivered = !redraw;
        }
        return true;
    }

    /// <summary>
    ///     <para>关闭未消费的生产栅栏，转移最新消费栅栏。</para>
    ///     <para>Closes any unused ready fence and transfers the latest consumer fence.</para>
    /// </summary>
    private void Return(AndroidDirectFrame frame)
    {
        if (!frame.Token.IsValid) return;
        if (frame.Ready >= 0) AndroidEglImage.close(frame.Ready);
        frame.Ready = -1;
        var token = frame.Token;
        frame.Token = SharedTextureFrameToken.Invalid;
        int done = frame.Done;
        frame.Done = -1;
        engine.ReturnAndroidFrame(token, frame.Serial, frame.Sampled, done);
    }

    /// <inheritdoc />
    internal override async Task DrainAsync(bool fallback)
    {
        Volatile.Write(ref handler.NotifyAcknowledged, null);
        if (_visual != null)
        {
            _visual.SendHandlerMessage(handler.Drained);
            if (ReferenceEquals(ElementComposition.GetElementChildVisual(owner), _visual))
                ElementComposition.SetElementChildVisual(owner, null);
            _ = compositor.RequestCommitAsync();
            await handler.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        foreach (var slot in _slots)
            if (slot != null) Return(slot);
        if (_ownsTarget && engine.IsSharedTargetAttached) await engine.DetachSharedTargetAsync();
    }
}
