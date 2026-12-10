using Banned.Video.Core.Models;

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>可选的共享纹理合成呈现能力契约，在基础渲染后端之上导出外部共享显存目标供 UI 合成器使用。</para>
///     <para>Optional shared texture composition capability contract exporting an external shared GPU target for UI compositors on top of a base rendering backend.</para>
/// </summary>
/// <remarks>
///     <para>
///         呈现目标互斥：共享目标附着期间调用 <see cref="IVideoRenderEngine.AttachSurface" /> 或 <see cref="IVideoRenderEngine.RenderFrame" />
///         属于非法用法，实现应抛出 <see cref="InvalidOperationException" />；反之在直出表面附着期间调用
///         <see cref="AttachSharedTarget" /> 同样应抛出 <see cref="InvalidOperationException" />，宿主必须先调用
///         <see cref="IVideoRenderEngine.DetachSurface" /> 或 <see cref="DetachSharedTarget" /> 完成切换。
///     </para>
///     <para>
///         Presentation targets are mutually exclusive: calling <see cref="IVideoRenderEngine.AttachSurface" /> or
///         <see cref="IVideoRenderEngine.RenderFrame" /> while a shared target is attached is illegal and implementations should throw
///         <see cref="InvalidOperationException" />; conversely, calling <see cref="AttachSharedTarget" /> while a direct surface is attached
///         must also throw <see cref="InvalidOperationException" />, and the host has to call <see cref="IVideoRenderEngine.DetachSurface" /> or
///         <see cref="DetachSharedTarget" /> to switch.
///     </para>
///     <para>
///         <see cref="RenderSharedFrame" /> 是每帧热路径，稳态必须满足 <c>0 B/frame</c> 堆分配；所有槽位仍在渲染或仍被消费者持有时必须
///         返回 <see cref="SharedTextureFrameToken.Invalid" /> 直接跳帧，绝不阻塞调用线程。
///     </para>
///     <para>
///         <see cref="RenderSharedFrame" /> is a per-frame hot path that must stay at <c>0 B/frame</c> of heap allocation in steady state;
///         when every slot is still rendering or still held by the consumer it must return <see cref="SharedTextureFrameToken.Invalid" />
///         and skip the frame instead of blocking the calling thread.
///     </para>
///     <para>
///         <see cref="CompleteSharedFrame" /> 可以从任意线程调用，线程安全由实现负责；世代已过期的令牌必须被忽略，且不得据此复用槽位。
///     </para>
///     <para>
///         <see cref="CompleteSharedFrame" /> may be called from any thread and implementations own the thread safety; tokens from an expired
///         generation must be ignored and must never be used to recycle a slot.
///     </para>
///     <para>
///         <see cref="GetSharedTextureSlots" /> 只在成功的 <see cref="AttachSharedTarget" /> 或 <see cref="ResizeSharedTarget" /> 之后调用一次，
///         允许分配；返回的槽位描述在下次重建前保持有效，宿主应缓存而不是逐帧调用。
///     </para>
///     <para>
///         <see cref="GetSharedTextureSlots" /> is called once after a successful <see cref="AttachSharedTarget" /> or
///         <see cref="ResizeSharedTarget" /> and may allocate; the returned slot descriptions stay valid until the next rebuild, so hosts
///         should cache them instead of calling per frame.
///     </para>
///     <para>
///         <see cref="IsSharedTextureSupported" /> 是运行时能力查询：枚举值存在不等于当前平台或驱动可用，例如尚未实现双向信号量闭环的
///         <see cref="SharedTextureSyncKind.VulkanOpaqueNtSemaphore" /> 必须返回 <see langword="false" />。
///     </para>
///     <para>
///         <see cref="IsSharedTextureSupported" /> is a runtime capability query: a defined enum value does not imply support on the current
///         platform or driver; for example <see cref="SharedTextureSyncKind.VulkanOpaqueNtSemaphore" /> must return <see langword="false" />
///         until the bidirectional semaphore round trip is implemented.
///     </para>
/// </remarks>
public interface ISharedTextureRenderEngine : IVideoRenderEngine
{
    /// <summary>
    ///     <para>获取当前是否已附着共享纹理呈现目标。</para>
    ///     <para>Gets whether a shared texture presentation target is currently attached.</para>
    /// </summary>
    bool IsSharedTargetAttached { get; }

    /// <summary>
    ///     <para>查询当前平台与驱动是否支持指定的共享句柄与同步类型组合。</para>
    ///     <para>Queries whether the current platform and driver support the specified shared handle and sync kind combination.</para>
    /// </summary>
    /// <param name="handleKind">
    ///     <para>待查询的共享句柄类型。</para>
    ///     <para>Shared handle kind to query.</para>
    /// </param>
    /// <param name="syncKind">
    ///     <para>待查询的同步类型。</para>
    ///     <para>Synchronization kind to query.</para>
    /// </param>
    /// <returns>
    ///     <para>句柄与同步组合在当前环境可用时为 <see langword="true" />；<see cref="SharedTextureHandleKind.None" /> 或
    ///     <see cref="SharedTextureSyncKind.None" /> 表示"由引擎选择默认"，返回默认组合是否可用。</para>
    ///     <para><see langword="true" /> when the handle and sync combination is usable in the current environment;
    ///     <see cref="SharedTextureHandleKind.None" /> or <see cref="SharedTextureSyncKind.None" /> means "engine chooses the default"
    ///     and reports whether the default combination is usable.</para>
    /// </returns>
    bool IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind);

    /// <summary>
    ///     <para>按请求附着一个共享纹理呈现目标，创建纹理环并导出槽位句柄。</para>
    ///     <para>Attaches a shared texture presentation target from the request, creating the texture ring and exporting slot handles.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>目标尺寸、格式、首选句柄与同步类型、首选适配器及缓冲环大小。</para>
    ///     <para>Target size, format, preferred handle and sync kinds, preferred adapter, and ring size.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="request" /> 未通过 <see cref="SharedTextureTargetRequest.Validate" />。</para>
    ///     <para><paramref name="request" /> fails <see cref="SharedTextureTargetRequest.Validate" />.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>直出表面仍处于附着状态。</para>
    ///     <para>A direct surface is still attached.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>当前平台、驱动或适配器无法满足请求的句柄与同步组合。</para>
    ///     <para>The current platform, driver, or adapter cannot satisfy the requested handle and sync combination.</para>
    /// </exception>
    void AttachSharedTarget(SharedTextureTargetRequest request);

    /// <summary>
    ///     <para>重建与尺寸相关的共享纹理资源，并递增帧令牌世代。</para>
    ///     <para>Rebuilds size-dependent shared texture resources and increments the frame token generation.</para>
    /// </summary>
    /// <remarks>
    ///     <para>重建前，宿主须停止渲染、归还全部帧令牌并完成所有导入图像的释放。</para>
    ///     <para>Before rebuilding, the host must stop rendering, return all frame tokens, and finish releasing every imported image.</para>
    /// </remarks>
    /// <param name="pixelWidth">
    ///     <para>新的目标物理宽度（像素）。</para>
    ///     <para>New physical target width in pixels.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的目标物理高度（像素）。</para>
    ///     <para>New physical target height in pixels.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正。</para>
    ///     <para>Width or height is non-positive.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未附着共享目标，或仍有未归还的帧令牌。</para>
    ///     <para>No shared target is attached or frame tokens are still outstanding.</para>
    /// </exception>
    void ResizeSharedTarget(int pixelWidth, int pixelHeight);

    /// <summary>
    ///     <para>分离共享纹理呈现目标并释放纹理环、导出句柄与同步资源。</para>
    ///     <para>Detaches the shared texture presentation target and releases the texture ring, exported handles, and synchronization resources.</para>
    /// </summary>
    /// <remarks>
    ///     <para>分离或释放引擎前，宿主须停止渲染、归还全部帧令牌并完成所有导入图像的释放。</para>
    ///     <para>Before detaching or disposing the engine, the host must stop rendering, return all frame tokens, and finish releasing every imported image.</para>
    /// </remarks>
    void DetachSharedTarget();

    /// <summary>
    ///     <para>分离共享纹理目标，可异步等待引擎的 GPU 工作完成。</para>
    ///     <para>Detaches the shared texture target, allowing the engine to wait asynchronously for its GPU work to finish.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用前须满足 <see cref="DetachSharedTarget" /> 的消费者排空要求。请从渲染和目标管理所在的串行调用路径发起，等待任务成功后再操作呈现目标或释放引擎。默认实现执行同步分离。</para>
    ///     <para>Meet the consumer drain requirements of <see cref="DetachSharedTarget" /> before calling. Start on the serial rendering and target-management path, and await success before operating on a presentation target or disposing the engine. The default implementation detaches synchronously.</para>
    /// </remarks>
    Task DetachSharedTargetAsync()
    {
        DetachSharedTarget();
        return Task.CompletedTask;
    }

    /// <summary>
    ///     <para>获取本次附着导出的全部槽位描述，供宿主在合成器中各导入一次。</para>
    ///     <para>Gets the slot descriptions exported by the current attach so the host can import each one once into its compositor.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出槽位只读列表；实现允许在此分配。</para>
    ///     <para>A read-only list of exported slots ordered by slot index; implementations may allocate here.</para>
    /// </returns>
    IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots();

    /// <summary>
    ///     <para>录制并提交一帧到空闲共享槽位，返回标识该帧的令牌。</para>
    ///     <para>Records and submits one frame into a free shared slot and returns the token identifying it.</para>
    /// </summary>
    /// <returns>
    ///     <para>指向被写入槽位的有效令牌；无空闲槽位时返回 <see cref="SharedTextureFrameToken.Invalid" /> 并跳过本帧。</para>
    ///     <para>A valid token pointing at the written slot, or <see cref="SharedTextureFrameToken.Invalid" /> with the frame skipped when no slot is free.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未附着共享目标。</para>
    ///     <para>No shared target is attached.</para>
    /// </exception>
    SharedTextureFrameToken RenderSharedFrame();

    /// <summary>
    ///     <para>通知引擎消费者已结束对令牌所指槽位的使用。每次成功交付只调用一次，且应在重新使用该槽位前完成通知。</para>
    ///     <para>Notifies the engine that the consumer finished using the token's slot. Call exactly once per delivered frame and complete the notification before the slot is reused.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="RenderSharedFrame" /> 返回的帧令牌。</para>
    ///     <para>Frame token returned by <see cref="RenderSharedFrame" />.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否成功完成该帧；<see langword="false" /> 表示失败，供实现记录诊断或触发重建判断。</para>
    ///     <para>Whether the consumer completed the frame successfully; <see langword="false" /> reports a failure that implementations may record as diagnostics or use for rebuild decisions.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         可从任意线程调用；实现必须忽略世代已过期的令牌，不得释放或复用不属于该世代的槽位。
    ///     </para>
    ///     <para>
    ///         May be called from any thread; implementations must ignore tokens from an expired generation and must not release or recycle
    ///         slots that do not belong to the current generation.
    ///     </para>
    /// </remarks>
    void CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded);
}
