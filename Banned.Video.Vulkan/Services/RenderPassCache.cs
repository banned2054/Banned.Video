using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>按附件配置缓存 <see cref="VkRenderPass" />，避免每帧或每次尺寸变化重复创建渲染通道。</para>
///     <para>Caches <see cref="VkRenderPass" /> objects by attachment configuration, avoiding recreation per frame or per size change.</para>
/// </summary>
/// <remarks>
///     <para>
///         缓存键包含格式、加载操作以及初始与最终布局。所有键只在初始化路径构造，
///         渲染热路径只做字典查找或直接使用调用方缓存的句柄。附件布局转换由渲染方用显式
///         <c>vkCmdPipelineBarrier</c> 承担，因此渲染通道的初始与最终布局保持一致，不会产生隐式转换。
///     </para>
///     <para>
///         The cache key covers the format, load operation, and initial and final layouts.
///         Keys are built only on initialization paths; the rendering hot path either performs a
///         dictionary lookup or uses handles cached by the caller. Attachment layout transitions are owned by the
///         renderer through explicit <c>vkCmdPipelineBarrier</c> calls, so a render pass keeps identical initial and
///         final layouts and performs no implicit transition.
///     </para>
/// </remarks>
internal sealed unsafe class RenderPassCache : IDisposable
{
    private readonly VulkanContext _context;
    private readonly Dictionary<RenderPassKey, VkRenderPass> _renderPasses = new();
    private bool _disposed;

    /// <summary>
    ///     <para>绑定 Vulkan 上下文并准备空的渲染通道缓存。</para>
    ///     <para>Binds the Vulkan context and prepares an empty render-pass cache.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    internal RenderPassCache(VulkanContext context) => _context = context;

    /// <summary>
    ///     <para>获取或创建写入单个 <c>RGBA16F</c> 颜色附件、并会被后续 Pass 采样的中间渲染通道。</para>
    ///     <para>Gets or creates the intermediate render pass that writes one <c>RGBA16F</c> color attachment and is sampled by a later pass.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>颜色附件格式，当前固定为 <c>VK_FORMAT_R16G16B16A16_SFLOAT</c>。</para>
    ///     <para>The color attachment format, currently fixed to <c>VK_FORMAT_R16G16B16A16_SFLOAT</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该附件配置对应的渲染通道。</para>
    ///     <para>The render pass matching that attachment configuration.</para>
    /// </returns>
    internal VkRenderPass GetIntermediate(VkFormat format) => GetOrCreate(new RenderPassKey(
        format, VkAttachmentLoadOp.Clear, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.ColorAttachmentOptimal));

    /// <summary>
    ///     <para>获取或创建直接写入 Swapchain 图像、不会再被采样的最终呈现渲染通道。</para>
    ///     <para>Gets or creates the final presentation render pass that writes directly to the swapchain image and is never sampled afterwards.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>Swapchain 图像格式。</para>
    ///     <para>The swapchain image format.</para>
    /// </param>
    /// <returns>
    ///     <para>该附件配置对应的渲染通道。</para>
    ///     <para>The render pass matching that attachment configuration.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         呈现通道的初始与最终布局都是 <c>COLOR_ATTACHMENT_OPTIMAL</c>；从 <c>PRESENT_SRC_KHR</c> 进入与返回
    ///         <c>PRESENT_SRC_KHR</c> 的转换由渲染引擎在录制前后用显式屏障完成，避免重复转换触发验证层错误。
    ///     </para>
    ///     <para>
    ///         The presentation pass uses <c>COLOR_ATTACHMENT_OPTIMAL</c> for both the initial and final layout; the engine
    ///         performs the transitions from and back to <c>PRESENT_SRC_KHR</c> with explicit barriers around recording, so
    ///         no duplicate transition is requested here.
    ///     </para>
    /// </remarks>
    internal VkRenderPass GetPresent(VkFormat format) => GetOrCreate(new RenderPassKey(
        format, VkAttachmentLoadOp.Clear, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.ColorAttachmentOptimal));

    /// <summary>
    ///     <para>获取或创建用于写入外部共享纹理的颜色附件渲染通道，初始与最终布局均为 <c>GENERAL</c>。</para>
    ///     <para>Gets or creates the color attachment render pass writing into an external shared texture, with <c>GENERAL</c> at both ends.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>共享纹理的图像格式。</para>
    ///     <para>The image format of the shared texture.</para>
    /// </param>
    /// <returns>
    ///     <para>该附件配置对应的渲染通道。</para>
    ///     <para>The render pass matching that attachment configuration.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         外部共享图像必须停在 <c>VK_IMAGE_LAYOUT_GENERAL</c> 才能交给外部消费者，因此通道首尾布局都用 <c>GENERAL</c>；
    ///         子通道颜色引用仍为 <c>COLOR_ATTACHMENT_OPTIMAL</c>，布局转换由渲染方在通道之外用显式屏障承担。
    ///     </para>
    ///     <para>
    ///         An external shared image must settle in <c>VK_IMAGE_LAYOUT_GENERAL</c> before it is handed to an external consumer, so the
    ///         pass uses <c>GENERAL</c> at both ends; the subpass color reference stays <c>COLOR_ATTACHMENT_OPTIMAL</c> and layout
    ///         transitions are owned by the renderer through explicit barriers outside the pass.
    ///     </para>
    /// </remarks>
    internal VkRenderPass GetPresentExternal(VkFormat format) =>
        GetOrCreate(new RenderPassKey(format, VkAttachmentLoadOp.Clear, VkImageLayout.General, VkImageLayout.General));

    /// <summary>
    ///     <para>销毁全部缓存的渲染通道。</para>
    ///     <para>Destroys every cached render pass.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_context.HasDevice)
        {
            _renderPasses.Clear();
            return;
        }

        VkDeviceApi deviceApi = _context.DeviceApi;

        foreach (VkRenderPass renderPass in _renderPasses.Values)
        {
            if (renderPass.IsNotNull) deviceApi.vkDestroyRenderPass(renderPass);
        }

        _renderPasses.Clear();
    }

    private VkRenderPass GetOrCreate(RenderPassKey key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_renderPasses.TryGetValue(key, out VkRenderPass cached)) return cached;

        VkRenderPass renderPass = Create(key);
        _renderPasses.Add(key, renderPass);
        return renderPass;
    }

    private VkRenderPass Create(RenderPassKey key)
    {
        VkAttachmentDescription attachment = new(
            key.Format,
            VkSampleCountFlags.Count1,
            key.LoadOp,
            VkAttachmentStoreOp.Store,
            VkAttachmentLoadOp.DontCare,
            VkAttachmentStoreOp.DontCare,
            key.InitialLayout,
            key.FinalLayout,
            VkAttachmentDescriptionFlags.None);

        VkAttachmentReference colorReference = new(0, VkImageLayout.ColorAttachmentOptimal);

        VkSubpassDescription subpass = new()
        {
            pipelineBindPoint = VkPipelineBindPoint.Graphics,
            colorAttachmentCount = 1,
            pColorAttachments = &colorReference,
        };

        // 子通道只写颜色附件，因此依赖的源与目标都落在 ColorAttachmentOutput / ColorAttachmentWrite 上；
        // 若把 dstStageMask 写成 FragmentShader，会与"单子通道只做颜色写入"的实际使用不符。
        // 跨 Pass 的采样同步由渲染方在 RenderPass 之外用显式屏障承担，不依赖本依赖项。
        VkSubpassDependency dependency = new()
        {
            srcSubpass = VulkanApi.VK_SUBPASS_EXTERNAL,
            dstSubpass = 0,
            srcStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            srcAccessMask = VkAccessFlags.ColorAttachmentWrite,
            dstStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            dstAccessMask = VkAccessFlags.ColorAttachmentWrite,
            dependencyFlags = VkDependencyFlags.None,
        };

        VkRenderPassCreateInfo createInfo = new()
        {
            attachmentCount = 1,
            pAttachments = &attachment,
            subpassCount = 1,
            pSubpasses = &subpass,
            dependencyCount = 1,
            pDependencies = &dependency,
        };

        VkResult result = _context.DeviceApi.vkCreateRenderPass(in createInfo, out VkRenderPass renderPass);
        VulkanApi.CheckResult(result, $"创建 RenderPass 失败（格式 {key.Format}）。");
        return renderPass;
    }

    private readonly record struct RenderPassKey(
        VkFormat Format, VkAttachmentLoadOp LoadOp, VkImageLayout InitialLayout, VkImageLayout FinalLayout);
}
