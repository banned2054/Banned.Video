using Banned.Video.Avalonia.Models;

namespace Banned.Video.Consumer.Presentation.Controls;

/// <summary>
///     <para>在同一合成路径和附着世代内验证按钮前后的交付帧和回读增量。</para>
///     <para>Checks frame delivery around a click and readback deltas within one presentation path and generation.</para>
/// </summary>
internal sealed class CompositionEvidence(VideoPresentationDiagnostics initial)
{
    private VideoPresentationDiagnostics _baseline = initial;
    private long _clickedAt = -1;

    /// <summary>
    ///     <para>本次采样期间交付的帧数。</para>
    ///     <para>Frames delivered during the current sampling interval.</para>
    /// </summary>
    internal long Delivered { get; private set; }

    /// <summary>
    ///     <para>本次采样期间回读的字节数。</para>
    ///     <para>Bytes read back during the current sampling interval.</para>
    /// </summary>
    internal long ReadbackBytes { get; private set; }

    /// <summary>
    ///     <para>分别报告控件累计交付量与当前世代新帧的验收结果。</para>
    ///     <para>Reports lifetime deliveries separately from acceptance of a new frame in the current generation.</para>
    /// </summary>
    internal (long FramesDelivered, bool Passed) Sample(VideoPresentationDiagnostics state, bool attached, Func<bool> click)
    {
        // 尺寸排空可能与最后一次回读交付同拍，此时仍有进度，但不能验收已分离的目标。
        if (!attached) return (state.FramesDelivered, false);
        long previous = Delivered;
        return (state.FramesDelivered, Observe(state, click) && Delivered > previous);
    }

    /// <summary>
    ///     <para>只接受点击前后各交付至少八帧且回读量与路径一致的采样。</para>
    ///     <para>Requires at least eight frames on each side of the click and readback consistent with the path.</para>
    /// </summary>
    internal bool Observe(VideoPresentationDiagnostics state, Func<bool> click)
    {
        if (state.Path is not (VideoPresentationPath.GpuShared or VideoPresentationPath.CpuReadback))
            throw new InvalidOperationException($"Unexpected presentation path: {state.Path}.");

        if (_baseline.Generation != state.Generation || _baseline.Path != state.Path)
        {
            // 首次附着从绑定前开始计数。中途换代时，两次轮询间的交付无法归到单一世代。
            _baseline = _baseline.Path == VideoPresentationPath.None && state.Generation == _baseline.Generation + 1
                ? _baseline with { Generation = state.Generation, Path = state.Path }
                : state;
            _clickedAt = -1;
        }

        Delivered = state.FramesDelivered - _baseline.FramesDelivered;
        ReadbackBytes = state.ReadbackBytes - _baseline.ReadbackBytes;
        if (Delivered < 8) return false;
        if (_clickedAt < 0)
        {
            if (!click()) throw new InvalidOperationException("Button hit test failed.");
            _clickedAt = Delivered;
            return false;
        }

        if (Delivered < _clickedAt + 8) return false;
        if (state.Path == VideoPresentationPath.GpuShared ? ReadbackBytes != 0 : ReadbackBytes <= 0)
            throw new InvalidOperationException($"Unexpected readback for {state.Path}: {ReadbackBytes} bytes.");
        return true;
    }
}
