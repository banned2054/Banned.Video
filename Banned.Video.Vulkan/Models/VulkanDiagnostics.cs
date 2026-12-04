namespace Banned.Video.Vulkan.Models;

/// <summary>
///     <para>Vulkan 后端运行状态快照，供宿主诊断面板展示，不包含任何可变的原生句柄。</para>
///     <para>Immutable snapshot of Vulkan backend runtime state for host diagnostics panels; it exposes no mutable native handles.</para>
/// </summary>
/// <param name="InstanceApiVersion">
///     <para>创建 Vulkan 实例时请求的 API 版本号（Vulkan 编码格式）。</para>
///     <para>The API version requested when the Vulkan instance was created, in Vulkan encoding.</para>
/// </param>
/// <param name="DeviceApiVersion">
///     <para>所选物理设备支持的 API 版本号（Vulkan 编码格式）。</para>
///     <para>The API version supported by the selected physical device, in Vulkan encoding.</para>
/// </param>
/// <param name="DriverVersion">
///     <para>设备驱动版本号，编码方式由厂商定义。</para>
///     <para>The device driver version; its encoding is vendor defined.</para>
/// </param>
/// <param name="DeviceName">
///     <para>所选物理设备的名称。</para>
///     <para>The name of the selected physical device.</para>
/// </param>
/// <param name="SwapchainFormat">
///     <para>当前 Swapchain 实际选用的图像格式与色彩空间描述，未创建时为 <c>n/a</c>。</para>
///     <para>The image format and color space actually selected for the current swapchain, or <c>n/a</c> before creation.</para>
/// </param>
/// <param name="ValidationEnabled">
///     <para>是否启用了 Khronos 验证层。</para>
///     <para>Whether the Khronos validation layer is enabled.</para>
/// </param>
/// <param name="ValidationErrorCount">
///     <para>验证层累计报告的 Error 级消息数量。</para>
///     <para>The number of Error-severity messages reported by the validation layer.</para>
/// </param>
/// <param name="ValidationWarningCount">
///     <para>验证层累计报告的 Warning 级消息数量。</para>
///     <para>The number of Warning-severity messages reported by the validation layer.</para>
/// </param>
/// <param name="LastError">
///     <para>最近一次后端错误描述；没有错误时为 <see langword="null" />。</para>
///     <para>The most recent backend error description, or <see langword="null" /> when no error was recorded.</para>
/// </param>
/// <param name="Native16BitTextureSupported">
///     <para>所选物理设备是否支持 <c>R16_UNORM</c> 与 <c>R16G16_UNORM</c> 作为采样与传输目标纹理。</para>
///     <para>Whether the selected physical device supports <c>R16_UNORM</c> and <c>R16G16_UNORM</c> for sampled and transfer-destination textures.</para>
/// </param>
/// <param name="ActiveUploadPath">
///     <para>当前生效的视频帧平面上传路径描述，尚无已提交帧时为 <c>n/a</c>。</para>
///     <para>Description of the active video-frame plane upload path, or <c>n/a</c> when no frame has been submitted.</para>
/// </param>
public readonly record struct VulkanDiagnostics(
    uint InstanceApiVersion, uint DeviceApiVersion, uint DriverVersion,
    string DeviceName, string SwapchainFormat, bool ValidationEnabled,
    uint ValidationErrorCount, uint ValidationWarningCount, string? LastError,
    bool Native16BitTextureSupported, string ActiveUploadPath)
{
    /// <summary>
    ///     <para>获取或初始化所选物理设备是否支持 <c>R16_UNORM</c> 作为采样与传输目标纹理。</para>
    ///     <para>Gets or initializes whether the selected physical device supports <c>R16_UNORM</c> as a sampled and transfer-destination texture.</para>
    /// </summary>
    public bool NativeR16UnormTextureSupported { get; init; }

    /// <summary>
    ///     <para>获取或初始化所选物理设备的 <c>R16_UNORM</c> 格式特性是否包含硬件线性过滤（<c>SampledImageFilterLinear</c>）。</para>
    ///     <para>Gets or initializes whether the <c>R16_UNORM</c> format features of the selected physical device include hardware linear filtering (<c>SampledImageFilterLinear</c>).</para>
    /// </summary>
    public bool NativeR16UnormLinearFilterSupported { get; init; }

    /// <summary>
    ///     <para>获取或初始化所选物理设备是否支持 <c>R16G16_UNORM</c> 作为采样与传输目标纹理。</para>
    ///     <para>Gets or initializes whether the selected physical device supports <c>R16G16_UNORM</c> as a sampled and transfer-destination texture.</para>
    /// </summary>
    public bool NativeR16G16UnormTextureSupported { get; init; }

    /// <summary>
    ///     <para>获取或初始化所选物理设备的 <c>R16G16_UNORM</c> 格式特性是否包含硬件线性过滤（<c>SampledImageFilterLinear</c>）。</para>
    ///     <para>Gets or initializes whether the <c>R16G16_UNORM</c> format features of the selected physical device include hardware linear filtering (<c>SampledImageFilterLinear</c>).</para>
    /// </summary>
    public bool NativeR16G16UnormLinearFilterSupported { get; init; }

    /// <summary>
    ///     <para>获取或初始化引擎已呈交给呈现引擎的累计帧数：仅在 <c>vkQueuePresentKHR</c> 返回 <c>Success</c> 或 <c>SuboptimalKHR</c> 时递增，未呈现即返回的帧与失败不计数，且永不清零。</para>
    ///     <para>Gets or initializes the cumulative number of frames the engine has queued to the presentation engine: it increments only when <c>vkQueuePresentKHR</c> returns <c>Success</c> or <c>SuboptimalKHR</c>, skips frames that return without presenting and failures, and is never reset.</para>
    /// </summary>
    public long PresentedFrameCount { get; init; }
}
