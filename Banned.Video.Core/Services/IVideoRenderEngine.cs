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
    ///     <para>获取或设置当前生效的视频渲染管线选项。</para>
    ///     <para>Gets or sets the active video rendering pipeline options.</para>
    /// </summary>
    VideoRenderOptions RenderOptions { get; set; }

    /// <summary>
    ///     <para>设置当前激活的 mpv <c>.hook</c> 着色器列表；传空集合表示清除所有外部着色器。</para>
    ///     <para>Sets the active mpv <c>.hook</c> shaders; passing an empty list clears all external hook shaders.</para>
    /// </summary>
    /// <param name="shaders">
    ///     <para>按加载顺序排列的着色器模型；实现必须自行复制引用，不保留调用方的可变集合。</para>
    ///     <para>Shader models in load order; implementations must copy the references and never retain the caller's mutable collection.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         未调用或传入空集合时管线与未挂载外部着色器时完全一致，不产生额外渲染 Pass；
    ///         实现可以在后续帧生效，但不得因此改变 <see cref="RenderOptions" /> 的值语义。
    ///     </para>
    ///     <para>
    ///         Without a call, or with an empty collection, the pipeline is identical to one without external shaders and adds no
    ///         rendering passes. Implementations may apply the change on a later frame but must not change the value semantics of
    ///         <see cref="RenderOptions" />.
    ///     </para>
    /// </remarks>
    void SetHookShaders(IReadOnlyList<MpvHookShader> shaders);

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
    ///     <para>提交一帧 CPU 侧视频数据供后续渲染使用；方法返回后不保留任何指向调用方内存的引用。</para>
    ///     <para>Submits a CPU-side video frame for subsequent rendering; no reference to caller memory is retained after this method returns.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待提交的视频帧元数据与多平面像素视图。</para>
    ///     <para>Video frame metadata and multi-plane pixel views to submit.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         实现必须校验帧描述符及各平面步长与长度，并将有效像素拷贝到内部暂存缓冲；调用方在返回后可立即复用或释放源缓冲。
    ///         同一帧提交后允许重复调用 <see cref="RenderFrame" /> 而不必重新提交。
    ///     </para>
    ///     <para>
    ///         Implementations must validate the frame descriptor and plane strides/lengths and copy active pixels into internal staging storage;
    ///         callers may immediately reuse or release source buffers upon return. Once submitted, <see cref="RenderFrame" /> may be invoked
    ///         repeatedly without resubmitting the same frame.
    ///     </para>
    /// </remarks>
    void SubmitFrame(VideoFrameData frame);

    /// <summary>
    ///     <para>在当前呈现目标上渲染一帧。</para>
    ///     <para>Renders a single frame to the active presentation target.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         尚未通过 <see cref="SubmitFrame" /> 提交任何视频帧时，实现应安全静默返回或清屏为黑底，不得抛出异常或触发图形验证错误。
    ///     </para>
    ///     <para>
    ///         When no video frame has been submitted via <see cref="SubmitFrame" />, implementations should safely return without error
    ///         or clear the target to black without triggering graphics validation errors.
    ///     </para>
    ///     <para>
    ///         仅因当前帧的格式、尺寸等与后端能力不兼容（例如超出纹理尺寸上限）导致的失败，后端应抛出
    ///         <see cref="NotSupportedException" /> 或 <see cref="ArgumentException" />（含其子类）；
    ///         此时后端保持可恢复状态，调用方后续通过 <see cref="SubmitFrame" /> 提交合法帧即可继续渲染。
    ///     </para>
    ///     <para>
    ///         Failures caused solely by the current frame's format or dimensions being incompatible with backend capabilities
    ///         (such as exceeding texture size limits) throw <see cref="NotSupportedException" /> or <see cref="ArgumentException" />
    ///         (including derived types); the backend remains recoverable and rendering resumes once the caller submits a valid frame
    ///         via <see cref="SubmitFrame" />.
    ///     </para>
    ///     <para>
    ///         设备丢失等不可恢复的致命错误同样以异常抛出，但后端会停止后续帧推进；
    ///         之后的 <see cref="RenderFrame" /> 调用不再渲染，具体恢复方式见具体后端。
    ///     </para>
    ///     <para>
    ///         Unrecoverable fatal errors such as device loss also throw an exception, after which the backend stops advancing frames;
    ///         subsequent <see cref="RenderFrame" /> calls no longer render, and the recovery procedure depends on the specific backend.
    ///     </para>
    /// </remarks>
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
