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
public readonly record struct VulkanDiagnostics(
    uint InstanceApiVersion, uint DeviceApiVersion, uint DriverVersion,
    string DeviceName, string SwapchainFormat, bool ValidationEnabled,
    uint ValidationErrorCount, uint ValidationWarningCount, string? LastError);
