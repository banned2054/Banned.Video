using Banned.Video.Core.Models;

namespace Banned.Video.Avalonia.Models;

/// <summary>
///     <para>当前已经附着的实际呈现路径。</para>
///     <para>The actual presentation path currently attached.</para>
/// </summary>
internal enum VideoPresentationPath
{
    /// <summary>
    ///     <para>尚未就绪、已分离或排空中。</para>
    ///     <para>Not ready, detached, or draining.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>合成器直接导入 GPU 纹理。</para>
    ///     <para>The compositor imports GPU textures directly.</para>
    /// </summary>
    GpuShared,

    /// <summary>
    ///     <para>将离屏结果回读到控件位图。</para>
    ///     <para>Offscreen results are read back into a control bitmap.</para>
    /// </summary>
    CpuReadback,

    /// <summary>
    ///     <para>显式请求的原生子窗口交换链。</para>
    ///     <para>An explicitly requested native child window swapchain.</para>
    /// </summary>
    DirectSwapchain,
}

/// <summary>
///     <para>控件呈现诊断。世代按成功附着递增，帧数和开销在控件生命周期内累加。</para>
///     <para>Control presentation diagnostics. Generation advances on attachment, with frame and cost counters accumulated over the control lifetime.</para>
/// </summary>
internal readonly record struct VideoPresentationDiagnostics(
    VideoPresentationMode RequestedMode,
    VideoPresentationPath Path,
    string BackendName,
    string? AdapterName,
    GpuAdapterIdentity Adapter,
    SharedTextureHandleKind HandleKind,
    SharedTextureSyncKind SyncKind,
    int PixelWidth,
    int PixelHeight,
    long Generation,
    long FramesDelivered,
    long UpdateAllocations,
    long ReadbackBytes,
    TimeSpan LastReadbackLatency,
    string? FallbackReason,
    string? Error);
