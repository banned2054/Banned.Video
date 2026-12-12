using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>创建全屏三角形管线及其单附件帧缓冲，录制公共绘制状态。</para>
///     <para>Creates fullscreen triangle pipelines and single-attachment framebuffers and records common draw state.</para>
/// </summary>
internal static unsafe class VulkanPipelineOperations
{
    /// <summary>
    ///     <para>为指定渲染通道和布局创建全屏管线，着色器模块仍归调用方所有。</para>
    ///     <para>Creates a fullscreen pipeline for a render pass and layout. The caller retains both shader modules.</para>
    /// </summary>
    internal static VkPipeline CreateFullscreenPipeline(
        VkDeviceApi deviceApi, VkRenderPass renderPass, VkPipelineLayout pipelineLayout,
        VkShaderModule vertexShader, VkShaderModule fragmentShader, string failureMessage)
    {
        VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[2];

        fixed (byte* entryPoint = "main\0"u8)
        {
            stages[0] = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Vertex,
                module = vertexShader,
                pName = entryPoint,
            };

            stages[1] = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Fragment,
                module = fragmentShader,
                pName = entryPoint,
            };

            VkPipelineVertexInputStateCreateInfo vertexInput = new();
            VkPipelineInputAssemblyStateCreateInfo inputAssembly = new()
            {
                topology = VkPrimitiveTopology.TriangleList,
                primitiveRestartEnable = false,
            };
            VkPipelineViewportStateCreateInfo viewportState = new()
            {
                viewportCount = 1,
                scissorCount = 1,
            };
            VkPipelineRasterizationStateCreateInfo rasterization = new()
            {
                depthClampEnable = false,
                rasterizerDiscardEnable = false,
                polygonMode = VkPolygonMode.Fill,
                cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.CounterClockwise,
                depthBiasEnable = false,
                lineWidth = 1f,
            };
            VkPipelineMultisampleStateCreateInfo multisample = new()
            {
                rasterizationSamples = VkSampleCountFlags.Count1,
                sampleShadingEnable = false,
            };
            VkPipelineColorBlendAttachmentState blendAttachment = new()
            {
                blendEnable = false,
                srcColorBlendFactor = VkBlendFactor.One,
                dstColorBlendFactor = VkBlendFactor.Zero,
                colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.Zero,
                alphaBlendOp = VkBlendOp.Add,
                colorWriteMask = VkColorComponentFlags.All,
            };
            VkPipelineColorBlendStateCreateInfo colorBlend = new()
            {
                logicOpEnable = false,
                logicOp = VkLogicOp.Copy,
                attachmentCount = 1,
                pAttachments = &blendAttachment,
            };

            VkDynamicState* dynamicStates = stackalloc VkDynamicState[2];
            dynamicStates[0] = VkDynamicState.Viewport;
            dynamicStates[1] = VkDynamicState.Scissor;

            VkPipelineDynamicStateCreateInfo dynamicState = new()
            {
                dynamicStateCount = 2,
                pDynamicStates = dynamicStates,
            };

            VkGraphicsPipelineCreateInfo createInfo = new()
            {
                stageCount = 2,
                pStages = stages,
                pVertexInputState = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState = &viewportState,
                pRasterizationState = &rasterization,
                pMultisampleState = &multisample,
                pColorBlendState = &colorBlend,
                pDynamicState = &dynamicState,
                layout = pipelineLayout,
                renderPass = renderPass,
                subpass = 0,
                basePipelineHandle = VkPipeline.Null,
                basePipelineIndex = -1,
            };

            VkPipeline pipeline = VkPipeline.Null;
            VkResult result = deviceApi.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &createInfo, &pipeline);
            VulkanApi.CheckResult(result, failureMessage);
            return pipeline;
        }
    }

    /// <summary>
    ///     <para>为单个颜色视图创建帧缓冲，由调用方在视图之前销毁。</para>
    ///     <para>Creates a framebuffer for one color view. The caller destroys it before the view.</para>
    /// </summary>
    internal static VkFramebuffer CreateFramebuffer(
        VkDeviceApi deviceApi, VkRenderPass renderPass, VkImageView view, VkExtent2D extent, string failureMessage)
    {
        VkFramebufferCreateInfo createInfo = new()
        {
            renderPass = renderPass,
            attachmentCount = 1,
            pAttachments = &view,
            width = extent.width,
            height = extent.height,
            layers = 1,
        };

        VkResult result = deviceApi.vkCreateFramebuffer(in createInfo, out VkFramebuffer framebuffer);
        VulkanApi.CheckResult(result, failureMessage);
        return framebuffer;
    }

    /// <summary>
    ///     <para>从指定池分配单个描述符集，随池释放。</para>
    ///     <para>Allocates one descriptor set whose lifetime is tied to the pool.</para>
    /// </summary>
    internal static VkDescriptorSet AllocateDescriptorSet(
        VkDeviceApi deviceApi, VkDescriptorPool pool, VkDescriptorSetLayout layout, string failureMessage)
    {
        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = pool,
            descriptorSetCount = 1,
            pSetLayouts = &layout,
        };

        VkResult result = deviceApi.vkAllocateDescriptorSets(in allocateInfo, out VkDescriptorSet descriptorSet);
        VulkanApi.CheckResult(result, failureMessage);
        return descriptorSet;
    }

    /// <summary>
    ///     <para>开始绘制并将动态视口和裁剪矩形设为完整附件大小。</para>
    ///     <para>Begins a pass and sets the dynamic viewport and scissor to the full attachment extent.</para>
    /// </summary>
    internal static void BeginPass(
        VkDeviceApi deviceApi, VkCommandBuffer cmd, VkFramebuffer framebuffer, VkRenderPass renderPass, VkExtent2D extent)
    {
        VkClearValue clearValue = new(0f, 0f, 0f, 1f);

        VkRenderPassBeginInfo beginInfo = new()
        {
            renderPass = renderPass,
            framebuffer = framebuffer,
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            clearValueCount = 1,
            pClearValues = &clearValue,
        };

        deviceApi.vkCmdBeginRenderPass(cmd, &beginInfo, VkSubpassContents.Inline);
        deviceApi.vkCmdSetViewport(cmd, 0, new VkViewport(0f, 0f, extent.width, extent.height, 0f, 1f));
        deviceApi.vkCmdSetScissor(cmd, 0, new VkRect2D(0, 0, extent.width, extent.height));
    }

    /// <summary>
    ///     <para>绑定图形管线及其唯一的描述符集。</para>
    ///     <para>Binds a graphics pipeline and its single descriptor set.</para>
    /// </summary>
    internal static void BindPipelineAndDescriptor(
        VkDeviceApi deviceApi, VkCommandBuffer cmd, VkPipeline pipeline, VkPipelineLayout pipelineLayout, VkDescriptorSet descriptorSet)
    {
        deviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);

        Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[1];
        descriptorSets[0] = descriptorSet;

        deviceApi.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, pipelineLayout, 0, descriptorSets);
    }
}
