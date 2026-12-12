using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>创建普通纹理、选择内存并管理单层颜色图像布局转换。</para>
///     <para>Creates ordinary textures, selects memory and transitions single-layer color images.</para>
/// </summary>
internal static class VulkanImageOperations
{
    /// <summary>
    ///     <para>取指定格式、二维纹理与帧缓冲共同允许的颜色附件宽高上限。</para>
    ///     <para>Intersects format, 2D image and framebuffer size limits for a color attachment.</para>
    /// </summary>
    internal static VkExtent2D ColorAttachmentLimit(VkExtent3D formatLimit, in VkPhysicalDeviceLimits limits) =>
        new(Math.Min(formatLimit.width, Math.Min(limits.maxImageDimension2D, limits.maxFramebufferWidth)),
            Math.Min(formatLimit.height, Math.Min(limits.maxImageDimension2D, limits.maxFramebufferHeight)));

    /// <summary>
    ///     <para>选取允许的类型中首个满足全部内存属性的索引。</para>
    ///     <para>Selects the first allowed memory type matching all required flags.</para>
    /// </summary>
    internal static uint FindMemoryType(
        uint memoryTypeBits, VkMemoryPropertyFlags requiredFlags, VkPhysicalDeviceMemoryProperties memoryProperties,
        string? failureMessage = null)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & requiredFlags) == requiredFlags) return (uint)i;
        }

        throw new NotSupportedException(failureMessage ?? $"未找到满足内存属性 {requiredFlags} 的 Vulkan 内存类型。");
    }

    /// <summary>
    ///     <para>创建单层、单级的设备本地颜色图像和视图。失败时回滚，成功后由调用方依次释放视图、图像和内存。</para>
    ///     <para>Creates a single-layer, single-mip device-local color image and view. On failure it rolls back.
    ///         On success the caller releases the view, image and memory in that order.</para>
    /// </summary>
    internal static unsafe (VkImage Image, VkDeviceMemory Memory, VkImageView View) CreateColorImage(
        VkDeviceApi deviceApi, in VkPhysicalDeviceMemoryProperties memoryProperties,
        VkExtent2D extent, VkFormat format, VkImageUsageFlags usage,
        string imageError, string allocationError, string bindError, string viewError, string? memoryTypeError = null)
    {
        VkImageCreateInfo createInfo = new()
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(extent.width, extent.height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateImage(in createInfo, out VkImage image), imageError);
        VkDeviceMemory memory = VkDeviceMemory.Null;
        try
        {
            deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            VkMemoryAllocateInfo allocateInfo = new()
            {
                allocationSize = requirements.size,
                memoryTypeIndex = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal,
                                                 memoryProperties, memoryTypeError),
            };

            // 分配失败时输出参数未定义，只登记成功取得的句柄。
            VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory allocated), allocationError);
            memory = allocated;
            VulkanApi.CheckResult(deviceApi.vkBindImageMemory(image, memory, 0), bindError);

            VkImageViewCreateInfo viewInfo = new()
            {
                image = image,
                viewType = VkImageViewType.Image2D,
                format = format,
                components = VkComponentMapping.Identity,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            VulkanApi.CheckResult(deviceApi.vkCreateImageView(in viewInfo, out VkImageView view), viewError);
            return (image, memory, view);
        }
        catch
        {
            deviceApi.vkDestroyImage(image);
            if (memory.IsNotNull) deviceApi.vkFreeMemory(memory);
            throw;
        }
    }

    /// <summary>
    ///     <para>创建单级纹理的边缘钳制采样器，由调用方销毁。</para>
    ///     <para>Creates a clamp-to-edge sampler for a single mip level. The caller owns the sampler.</para>
    /// </summary>
    internal static VkSampler CreateSampler(VkDeviceApi deviceApi, VkFilter filter, string failureMessage)
    {
        VkSamplerMipmapMode mipmapMode = filter == VkFilter.Linear
            ? VkSamplerMipmapMode.Linear
            : VkSamplerMipmapMode.Nearest;

        VkSamplerCreateInfo createInfo = new()
        {
            magFilter = filter,
            minFilter = filter,
            mipmapMode = mipmapMode,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipLodBias = 0f,
            anisotropyEnable = false,
            maxAnisotropy = 1f,
            compareEnable = false,
            compareOp = VkCompareOp.Always,
            minLod = 0f,
            maxLod = 0f,
            borderColor = VkBorderColor.FloatOpaqueBlack,
            unnormalizedCoordinates = false,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateSampler(in createInfo, out VkSampler sampler), failureMessage);
        return sampler;
    }

    /// <summary>
    ///     <para>将未初始化或已采样的颜色图像转换为可写附件。</para>
    ///     <para>Transitions an undefined or sampled color image for attachment writes.</para>
    /// </summary>
    internal static void TransitionToColorAttachment(VkDeviceApi deviceApi, VkCommandBuffer cmd, VkImage image, VkImageLayout current)
    {
        bool fromShaderRead = current == VkImageLayout.ShaderReadOnlyOptimal;

        RecordImageBarrier(deviceApi, cmd, image,
                           fromShaderRead ? VkPipelineStageFlags.FragmentShader : VkPipelineStageFlags.TopOfPipe,
                           fromShaderRead ? VkAccessFlags.ShaderRead : VkAccessFlags.None,
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           current, VkImageLayout.ColorAttachmentOptimal);
    }

    /// <summary>
    ///     <para>使颜色附件写入结果对片元着色器采样可见。</para>
    ///     <para>Makes color attachment writes visible to fragment shader sampling.</para>
    /// </summary>
    internal static void TransitionToShaderRead(VkDeviceApi deviceApi, VkCommandBuffer cmd, VkImage image, VkImageLayout current)
    {
        RecordImageBarrier(deviceApi, cmd, image,
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           VkPipelineStageFlags.FragmentShader, VkAccessFlags.ShaderRead,
                           current, VkImageLayout.ShaderReadOnlyOptimal);
    }

    /// <summary>
    ///     <para>记录单层、单级颜色图像屏障，不转移队列族所有权。</para>
    ///     <para>Records a single-layer, single-mip color image barrier without queue family ownership transfer.</para>
    /// </summary>
    internal static void RecordImageBarrier(
        VkDeviceApi deviceApi, VkCommandBuffer cmd, VkImage image,
        VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess,
        VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        deviceApi.vkCmdPipelineBarrier(cmd, srcStage, dstStage, VkDependencyFlags.None,
                                       Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }
}
