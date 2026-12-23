using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Vulkan 1.0 圖形管線常數（RenderPass / Framebuffer / Shader / Descriptor / Sampler / Dynamic State）。</summary>
internal static class VkPipeConst
{
    // VkStructureType
    public const uint StructImageViewCreateInfo = 15;
    public const uint StructShaderModuleCreateInfo = 16;
    public const uint StructPipelineShaderStageCreateInfo = 18;
    public const uint StructPipelineVertexInputStateCreateInfo = 19;
    public const uint StructPipelineInputAssemblyStateCreateInfo = 20;
    public const uint StructPipelineViewportStateCreateInfo = 22;
    public const uint StructPipelineRasterizationStateCreateInfo = 23;
    public const uint StructPipelineMultisampleStateCreateInfo = 24;
    public const uint StructPipelineColorBlendStateCreateInfo = 26;
    public const uint StructPipelineDynamicStateCreateInfo = 27;
    public const uint StructGraphicsPipelineCreateInfo = 28;
    public const uint StructPipelineLayoutCreateInfo = 30;
    public const uint StructSamplerCreateInfo = 31;
    public const uint StructDescriptorSetLayoutCreateInfo = 32;
    public const uint StructDescriptorPoolCreateInfo = 33;
    public const uint StructDescriptorSetAllocateInfo = 34;
    public const uint StructWriteDescriptorSet = 35;
    public const uint StructFramebufferCreateInfo = 37;
    public const uint StructRenderPassCreateInfo = 38;
    public const uint StructRenderPassBeginInfo = 43;

    // VkImageViewType / VkPrimitiveTopology / VkPipelineBindPoint
    public const uint ImageViewType2D = 1;
    public const uint TopologyTriangleStrip = 4;
    public const uint PipelineBindPointGraphics = 0;

    // VkShaderStageFlagBits
    public const uint ShaderStageVertexBit = 0x1;
    public const uint ShaderStageFragmentBit = 0x10;

    // VkDescriptorType
    public const uint DescriptorCombinedImageSampler = 1;
    public const uint DescriptorUniformBufferDynamic = 8;

    // VkAttachmentLoadOp / StoreOp / SubpassExternal
    public const uint AttachmentLoadOpLoad = 0;
    public const uint AttachmentStoreOpStore = 0;
    public const uint SubpassExternal = 0xFFFFFFFFu;

    // VkBlendFactor / VkBlendOp / VkColorComponentFlags
    public const uint BlendFactorOne = 1;
    public const uint BlendFactorOneMinusSrcAlpha = 7;
    public const uint BlendOpAdd = 0;
    public const uint ColorComponentRgba = 0xF;

    // VkDynamicState
    public const uint DynamicStateViewport = 0;
    public const uint DynamicStateScissor = 1;

    // VkFilter / VkSamplerAddressMode / VkSubpassContents
    public const uint FilterNearest = 0;
    public const uint FilterLinear = 1;
    public const uint AddressModeClampToEdge = 2;
    public const uint SubpassContentsInline = 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkOffset2D
{
    public int x;
    public int y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkExtent2D
{
    public uint width;
    public uint height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkRect2D
{
    public VkOffset2D offset;
    public VkExtent2D extent;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkViewport
{
    public float x;
    public float y;
    public float width;
    public float height;
    public float minDepth;
    public float maxDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkClearAttachment
{
    public uint aspectMask;
    public uint colorAttachment;
    public VkClearColorValue clearValue;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkClearRect
{
    public VkRect2D rect;
    public uint baseArrayLayer;
    public uint layerCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkComponentMapping
{
    public uint r;
    public uint g;
    public uint b;
    public uint a;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkImageViewCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public ulong image;
    public uint viewType;
    public uint format;
    public VkComponentMapping components;
    public VkImageSubresourceRange subresourceRange;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkAttachmentDescription
{
    public uint flags;
    public uint format;
    public uint samples;
    public uint loadOp;
    public uint storeOp;
    public uint stencilLoadOp;
    public uint stencilStoreOp;
    public uint initialLayout;
    public uint finalLayout;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkAttachmentReference
{
    public uint attachment;
    public uint layout;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkSubpassDescription
{
    public uint flags;
    public uint pipelineBindPoint;
    public uint inputAttachmentCount;
    public nint pInputAttachments;
    public uint colorAttachmentCount;
    public nint pColorAttachments;
    public nint pResolveAttachments;
    public nint pDepthStencilAttachment;
    public uint preserveAttachmentCount;
    public nint pPreserveAttachments;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkSubpassDependency
{
    public uint srcSubpass;
    public uint dstSubpass;
    public uint srcStageMask;
    public uint dstStageMask;
    public uint srcAccessMask;
    public uint dstAccessMask;
    public uint dependencyFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkRenderPassCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint attachmentCount;
    public nint pAttachments;
    public uint subpassCount;
    public nint pSubpasses;
    public uint dependencyCount;
    public nint pDependencies;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkRenderPassBeginInfo
{
    public uint sType;
    public nint pNext;
    public ulong renderPass;
    public ulong framebuffer;
    public VkRect2D renderArea;
    public uint clearValueCount;
    public nint pClearValues;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkFramebufferCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public ulong renderPass;
    public uint attachmentCount;
    public nint pAttachments;
    public uint width;
    public uint height;
    public uint layers;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkShaderModuleCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public nuint codeSize;
    public nint pCode;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorSetLayoutBinding
{
    public uint binding;
    public uint descriptorType;
    public uint descriptorCount;
    public uint stageFlags;
    public nint pImmutableSamplers;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorSetLayoutCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint bindingCount;
    public nint pBindings;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineLayoutCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint setLayoutCount;
    public nint pSetLayouts;
    public uint pushConstantRangeCount;
    public nint pPushConstantRanges;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineShaderStageCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint stage;
    public ulong module;
    public nint pName;
    public nint pSpecializationInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineVertexInputStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint vertexBindingDescriptionCount;
    public nint pVertexBindingDescriptions;
    public uint vertexAttributeDescriptionCount;
    public nint pVertexAttributeDescriptions;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineInputAssemblyStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint topology;
    public uint primitiveRestartEnable;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineViewportStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint viewportCount;
    public nint pViewports;
    public uint scissorCount;
    public nint pScissors;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineRasterizationStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint depthClampEnable;
    public uint rasterizerDiscardEnable;
    public uint polygonMode;
    public uint cullMode;
    public uint frontFace;
    public uint depthBiasEnable;
    public float depthBiasConstantFactor;
    public float depthBiasClamp;
    public float depthBiasSlopeFactor;
    public float lineWidth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineMultisampleStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint rasterizationSamples;
    public uint sampleShadingEnable;
    public float minSampleShading;
    public nint pSampleMask;
    public uint alphaToCoverageEnable;
    public uint alphaToOneEnable;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineColorBlendAttachmentState
{
    public uint blendEnable;
    public uint srcColorBlendFactor;
    public uint dstColorBlendFactor;
    public uint colorBlendOp;
    public uint srcAlphaBlendFactor;
    public uint dstAlphaBlendFactor;
    public uint alphaBlendOp;
    public uint colorWriteMask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineColorBlendStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint logicOpEnable;
    public uint logicOp;
    public uint attachmentCount;
    public nint pAttachments;
    public float blendConstant0;
    public float blendConstant1;
    public float blendConstant2;
    public float blendConstant3;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkPipelineDynamicStateCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint dynamicStateCount;
    public nint pDynamicStates;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkGraphicsPipelineCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint stageCount;
    public nint pStages;
    public nint pVertexInputState;
    public nint pInputAssemblyState;
    public nint pTessellationState;
    public nint pViewportState;
    public nint pRasterizationState;
    public nint pMultisampleState;
    public nint pDepthStencilState;
    public nint pColorBlendState;
    public nint pDynamicState;
    public ulong layout;
    public ulong renderPass;
    public uint subpass;
    public ulong basePipelineHandle;
    public int basePipelineIndex;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorPoolSize
{
    public uint type;
    public uint descriptorCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorPoolCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint maxSets;
    public uint poolSizeCount;
    public nint pPoolSizes;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorSetAllocateInfo
{
    public uint sType;
    public nint pNext;
    public ulong descriptorPool;
    public uint descriptorSetCount;
    public nint pSetLayouts;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorBufferInfo
{
    public ulong buffer;
    public ulong offset;
    public ulong range;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDescriptorImageInfo
{
    public ulong sampler;
    public ulong imageView;
    public uint imageLayout;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkWriteDescriptorSet
{
    public uint sType;
    public nint pNext;
    public ulong dstSet;
    public uint dstBinding;
    public uint dstArrayElement;
    public uint descriptorCount;
    public uint descriptorType;
    public nint pImageInfo;
    public nint pBufferInfo;
    public nint pTexelBufferView;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkSamplerCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint magFilter;
    public uint minFilter;
    public uint mipmapMode;
    public uint addressModeU;
    public uint addressModeV;
    public uint addressModeW;
    public float mipLodBias;
    public uint anisotropyEnable;
    public float maxAnisotropy;
    public uint compareEnable;
    public uint compareOp;
    public float minLod;
    public float maxLod;
    public uint borderColor;
    public uint unnormalizedCoordinates;
}

/// <summary>Vulkan 1.0 圖形管線相關之 <c>libvulkan.so.1</c> P/Invoke 繫結。</summary>
internal static unsafe partial class LinuxVulkanInterop
{
    [LibraryImport(Lib)] internal static partial int vkCreateImageView(nint device, VkImageViewCreateInfo* pCreateInfo, nint pAllocator, ulong* pView);
    [LibraryImport(Lib)] internal static partial void vkDestroyImageView(nint device, ulong imageView, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateRenderPass(nint device, VkRenderPassCreateInfo* pCreateInfo, nint pAllocator, ulong* pRenderPass);
    [LibraryImport(Lib)] internal static partial void vkDestroyRenderPass(nint device, ulong renderPass, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateFramebuffer(nint device, VkFramebufferCreateInfo* pCreateInfo, nint pAllocator, ulong* pFramebuffer);
    [LibraryImport(Lib)] internal static partial void vkDestroyFramebuffer(nint device, ulong framebuffer, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateShaderModule(nint device, VkShaderModuleCreateInfo* pCreateInfo, nint pAllocator, ulong* pShaderModule);
    [LibraryImport(Lib)] internal static partial void vkDestroyShaderModule(nint device, ulong shaderModule, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateDescriptorSetLayout(nint device, VkDescriptorSetLayoutCreateInfo* pCreateInfo, nint pAllocator, ulong* pSetLayout);
    [LibraryImport(Lib)] internal static partial void vkDestroyDescriptorSetLayout(nint device, ulong descriptorSetLayout, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreatePipelineLayout(nint device, VkPipelineLayoutCreateInfo* pCreateInfo, nint pAllocator, ulong* pPipelineLayout);
    [LibraryImport(Lib)] internal static partial void vkDestroyPipelineLayout(nint device, ulong pipelineLayout, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateGraphicsPipelines(nint device, ulong pipelineCache, uint createInfoCount, VkGraphicsPipelineCreateInfo* pCreateInfos, nint pAllocator, ulong* pPipelines);
    [LibraryImport(Lib)] internal static partial void vkDestroyPipeline(nint device, ulong pipeline, nint pAllocator);

    [LibraryImport(Lib)] internal static partial int vkCreateDescriptorPool(nint device, VkDescriptorPoolCreateInfo* pCreateInfo, nint pAllocator, ulong* pDescriptorPool);
    [LibraryImport(Lib)] internal static partial void vkDestroyDescriptorPool(nint device, ulong descriptorPool, nint pAllocator);
    [LibraryImport(Lib)] internal static partial int vkResetDescriptorPool(nint device, ulong descriptorPool, uint flags);
    [LibraryImport(Lib)] internal static partial int vkAllocateDescriptorSets(nint device, VkDescriptorSetAllocateInfo* pAllocateInfo, ulong* pDescriptorSets);
    [LibraryImport(Lib)] internal static partial void vkUpdateDescriptorSets(nint device, uint descriptorWriteCount, VkWriteDescriptorSet* pDescriptorWrites, uint descriptorCopyCount, nint pDescriptorCopies);

    [LibraryImport(Lib)] internal static partial int vkCreateSampler(nint device, VkSamplerCreateInfo* pCreateInfo, nint pAllocator, ulong* pSampler);
    [LibraryImport(Lib)] internal static partial void vkDestroySampler(nint device, ulong sampler, nint pAllocator);

    [LibraryImport(Lib)] internal static partial void vkCmdBeginRenderPass(nint commandBuffer, VkRenderPassBeginInfo* pRenderPassBegin, uint contents);
    [LibraryImport(Lib)] internal static partial void vkCmdEndRenderPass(nint commandBuffer);
    [LibraryImport(Lib)] internal static partial void vkCmdBindPipeline(nint commandBuffer, uint pipelineBindPoint, ulong pipeline);
    [LibraryImport(Lib)] internal static partial void vkCmdSetViewport(nint commandBuffer, uint firstViewport, uint viewportCount, VkViewport* pViewports);
    [LibraryImport(Lib)] internal static partial void vkCmdSetScissor(nint commandBuffer, uint firstScissor, uint scissorCount, VkRect2D* pScissors);
    [LibraryImport(Lib)] internal static partial void vkCmdBindDescriptorSets(nint commandBuffer, uint pipelineBindPoint, ulong layout, uint firstSet, uint descriptorSetCount, ulong* pDescriptorSets, uint dynamicOffsetCount, uint* pDynamicOffsets);
    [LibraryImport(Lib)] internal static partial void vkCmdClearAttachments(nint commandBuffer, uint attachmentCount, VkClearAttachment* pAttachments, uint rectCount, VkClearRect* pRects);
    [LibraryImport(Lib)] internal static partial void vkCmdDraw(nint commandBuffer, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance);
}
