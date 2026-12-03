using Banned.Video.Core.Models;

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>粗粒度视频渲染后端契约，由 <c>Banned.Video.Vulkan</c> 或其他原生图形后端实现。</para>
///     <para>Coarse-grained video rendering backend contract implemented by <c>Banned.Video.Vulkan</c> or other native graphics backends.</para>
/// </summary>
/// <remarks>
///     <para>
///         本接口只在整帧渲染与表面生命周期粒度上抽象，不暴露任何图形 API 或 UI 框架类型；
///         每帧渲染热路径实现必须满足零堆分配约束。
///     </para>
///     <para>
///         This interface abstracts only frame rendering and surface lifecycle without exposing any graphics API
///         or UI framework types; per-frame rendering hot paths must remain zero-allocation.
///     </para>
/// </remarks>
public interface IVideoRenderEngine : IDisposable
{
    /// <summary>
    ///     <para>获取后端标识名称，例如 <c>vulkan</c> 或 <c>metal</c>。</para>
    ///     <para>Gets the backend identifier name, such as <c>vulkan</c> or <c>metal</c>.</para>
    /// </summary>
    string BackendName { get; }

    /// <summary>
    ///     <para>获取后端是否已完成基础初始化；图形设备与呈现目标可能在此之后才建立。</para>
    ///     <para>Gets whether the backend has completed base initialization; the graphics device and presentation target may be created afterwards.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         当前 Vulkan 实现中为真表示 Instance 与诊断已就绪；Device 与呈现资源在
    ///         <see cref="AttachSurface" /> 成功后建立。
    ///     </para>
    ///     <para>
    ///         In the current Vulkan implementation it is <see langword="true" /> once the instance and diagnostics
    ///         are ready; the device and presentation resources are created after <see cref="AttachSurface" /> succeeds.
    ///     </para>
    /// </remarks>
    bool IsInitialized { get; }

    /// <summary>
    ///     <para>初始化底层图形设备与共享渲染资源。</para>
    ///     <para>Initializes the underlying graphics device and shared rendering resources.</para>
    /// </summary>
    void Initialize();

    /// <summary>
    ///     <para>附着跨平台原生呈现表面，并按指定物理像素尺寸建立呈现目标。</para>
    ///     <para>Attaches a cross-platform native presentation surface and creates a presentation target at the specified physical pixel size.</para>
    /// </summary>
    /// <param name="surface">
    ///     <para>有效的跨平台原生表面句柄。</para>
    ///     <para>A valid cross-platform native surface handle.</para>
    /// </param>
    /// <param name="pixelWidth">
    ///     <para>输出表面的物理宽度（像素）。</para>
    ///     <para>Physical width of the output surface in pixels.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>输出表面的物理高度（像素）。</para>
    ///     <para>Physical height of the output surface in pixels.</para>
    /// </param>
    void AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight);

    /// <summary>
    ///     <para>分离当前已附着的原生呈现表面，并释放与之绑定的呈现资源。</para>
    ///     <para>Detaches the currently attached native presentation surface and releases its bound presentation resources.</para>
    /// </summary>
    void DetachSurface();

    /// <summary>
    ///     <para>在当前呈现目标上渲染一帧。</para>
    ///     <para>Renders a single frame to the active presentation target.</para>
    /// </summary>
    void RenderFrame();

    /// <summary>
    ///     <para>当输出表面物理像素尺寸变化时重建与尺寸相关的渲染资源。</para>
    ///     <para>Rebuilds size-dependent rendering resources when the output surface physical pixel size changes.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的输出表面物理宽度（像素）。</para>
    ///     <para>New physical width of the output surface in pixels.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的输出表面物理高度（像素）。</para>
    ///     <para>New physical height of the output surface in pixels.</para>
    /// </param>
    void Resize(int pixelWidth, int pixelHeight);
}
