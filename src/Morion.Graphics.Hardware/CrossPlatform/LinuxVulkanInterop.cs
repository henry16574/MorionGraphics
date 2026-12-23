using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Vulkan 1.0 核心常數（僅列出離屏傳輸 / 清除路徑所需之數值；數值依 Vulkan 規格逐一核對）。</summary>
internal static class VkConst
{
    // VkStructureType
    public const uint StructApplicationInfo = 0;
    public const uint StructInstanceCreateInfo = 1;
    public const uint StructDeviceQueueCreateInfo = 2;
    public const uint StructDeviceCreateInfo = 3;
    public const uint StructSubmitInfo = 4;
    public const uint StructMemoryAllocateInfo = 5;
    public const uint StructFenceCreateInfo = 8;
    public const uint StructBufferCreateInfo = 12;
    public const uint StructImageCreateInfo = 14;
    public const uint StructCommandPoolCreateInfo = 39;
    public const uint StructCommandBufferAllocateInfo = 40;
    public const uint StructCommandBufferBeginInfo = 42;
    public const uint StructBufferMemoryBarrier = 44;
    public const uint StructImageMemoryBarrier = 45;
    public const uint StructMemoryBarrier = 46;

    // VkResult
    public const int Success = 0;

    // VkPhysicalDeviceType
    public const uint DeviceTypeOther = 0;
    public const uint DeviceTypeIntegratedGpu = 1;
    public const uint DeviceTypeDiscreteGpu = 2;
    public const uint DeviceTypeVirtualGpu = 3;
    public const uint DeviceTypeCpu = 4;

    // VkQueueFlagBits
    public const uint QueueGraphicsBit = 0x1;
    public const uint QueueTransferBit = 0x4;

    // VkMemoryPropertyFlagBits
    public const uint MemoryDeviceLocalBit = 0x1;
    public const uint MemoryHostVisibleBit = 0x2;
    public const uint MemoryHostCoherentBit = 0x4;

    // VkBufferUsageFlagBits
    public const uint BufferUsageTransferSrcBit = 0x1;
    public const uint BufferUsageTransferDstBit = 0x2;
    public const uint BufferUsageUniformBufferBit = 0x10;

    // VkImageUsageFlagBits
    public const uint ImageUsageTransferSrcBit = 0x1;
    public const uint ImageUsageTransferDstBit = 0x2;
    public const uint ImageUsageSampledBit = 0x4;
    public const uint ImageUsageColorAttachmentBit = 0x10;

    // VkImageLayout
    public const uint LayoutUndefined = 0;
    public const uint LayoutGeneral = 1;
    public const uint LayoutColorAttachmentOptimal = 2;
    public const uint LayoutShaderReadOnlyOptimal = 5;
    public const uint LayoutTransferSrcOptimal = 6;
    public const uint LayoutTransferDstOptimal = 7;

    // VkFormat
    public const uint FormatR8G8B8A8Unorm = 37;

    // VkAccessFlagBits
    public const uint AccessShaderReadBit = 0x20;
    public const uint AccessColorAttachmentReadBit = 0x80;
    public const uint AccessColorAttachmentWriteBit = 0x100;
    public const uint AccessTransferReadBit = 0x800;
    public const uint AccessTransferWriteBit = 0x1000;
    public const uint AccessHostReadBit = 0x2000;
    public const uint AccessHostWriteBit = 0x4000;

    // VkPipelineStageFlagBits
    public const uint StageTopOfPipeBit = 0x1;
    public const uint StageFragmentShaderBit = 0x80;
    public const uint StageColorAttachmentOutputBit = 0x400;
    public const uint StageTransferBit = 0x1000;
    public const uint StageHostBit = 0x4000;
    public const uint StageAllCommandsBit = 0x10000;

    public const uint ImageAspectColorBit = 0x1;
    public const uint CommandBufferLevelPrimary = 0;
    public const uint CommandPoolResetCommandBufferBit = 0x2;
    public const uint CommandBufferUsageOneTimeSubmitBit = 0x1;
    public const uint QueueFamilyIgnored = 0xFFFFFFFFu;
    public const ulong WholeSize = ulong.MaxValue;
    public const uint ApiVersion1_0 = 1u << 22;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkApplicationInfo
{
    public uint sType;
    public nint pNext;
    public nint pApplicationName;
    public uint applicationVersion;
    public nint pEngineName;
    public uint engineVersion;
    public uint apiVersion;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkInstanceCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public nint pApplicationInfo;
    public uint enabledLayerCount;
    public nint ppEnabledLayerNames;
    public uint enabledExtensionCount;
    public nint ppEnabledExtensionNames;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkQueueFamilyProperties
{
    public uint queueFlags;
    public uint queueCount;
    public uint timestampValidBits;
    public uint minGranularityWidth;
    public uint minGranularityHeight;
    public uint minGranularityDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDeviceQueueCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint queueFamilyIndex;
    public uint queueCount;
    public nint pQueuePriorities;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkDeviceCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint queueCreateInfoCount;
    public nint pQueueCreateInfos;
    public uint enabledLayerCount;
    public nint ppEnabledLayerNames;
    public uint enabledExtensionCount;
    public nint ppEnabledExtensionNames;
    public nint pEnabledFeatures;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkCommandPoolCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint queueFamilyIndex;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkCommandBufferAllocateInfo
{
    public uint sType;
    public nint pNext;
    public ulong commandPool;
    public uint level;
    public uint commandBufferCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkCommandBufferBeginInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public nint pInheritanceInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkFenceCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkSubmitInfo
{
    public uint sType;
    public nint pNext;
    public uint waitSemaphoreCount;
    public nint pWaitSemaphores;
    public nint pWaitDstStageMask;
    public uint commandBufferCount;
    public nint pCommandBuffers;
    public uint signalSemaphoreCount;
    public nint pSignalSemaphores;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkBufferCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public ulong size;
    public uint usage;
    public uint sharingMode;
    public uint queueFamilyIndexCount;
    public nint pQueueFamilyIndices;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkImageCreateInfo
{
    public uint sType;
    public nint pNext;
    public uint flags;
    public uint imageType;
    public uint format;
    public uint extentWidth;
    public uint extentHeight;
    public uint extentDepth;
    public uint mipLevels;
    public uint arrayLayers;
    public uint samples;
    public uint tiling;
    public uint usage;
    public uint sharingMode;
    public uint queueFamilyIndexCount;
    public nint pQueueFamilyIndices;
    public uint initialLayout;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkMemoryRequirements
{
    public ulong size;
    public ulong alignment;
    public uint memoryTypeBits;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkMemoryAllocateInfo
{
    public uint sType;
    public nint pNext;
    public ulong allocationSize;
    public uint memoryTypeIndex;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkImageSubresourceRange
{
    public uint aspectMask;
    public uint baseMipLevel;
    public uint levelCount;
    public uint baseArrayLayer;
    public uint layerCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkMemoryBarrier
{
    public uint sType;
    public nint pNext;
    public uint srcAccessMask;
    public uint dstAccessMask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkImageMemoryBarrier
{
    public uint sType;
    public nint pNext;
    public uint srcAccessMask;
    public uint dstAccessMask;
    public uint oldLayout;
    public uint newLayout;
    public uint srcQueueFamilyIndex;
    public uint dstQueueFamilyIndex;
    public ulong image;
    public VkImageSubresourceRange subresourceRange;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkBufferImageCopy
{
    public ulong bufferOffset;
    public uint bufferRowLength;
    public uint bufferImageHeight;
    public uint aspectMask;
    public uint mipLevel;
    public uint baseArrayLayer;
    public uint layerCount;
    public int imageOffsetX;
    public int imageOffsetY;
    public int imageOffsetZ;
    public uint imageExtentWidth;
    public uint imageExtentHeight;
    public uint imageExtentDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkClearColorValue
{
    public float r;
    public float g;
    public float b;
    public float a;
}

/// <summary><c>libvulkan.so.1</c>（Android 透過 Resolver 映射為 <c>libvulkan.so</c>）P/Invoke 繫結（Vulkan 1.0 核心；僅 blittable 型別，NativeAOT 友善）。</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal static unsafe partial class LinuxVulkanInterop
{
    private const string Lib = LinuxVulkanGraphicsBackend.VulkanLib;

    [LibraryImport(Lib)] internal static partial int vkCreateInstance(VkInstanceCreateInfo* pCreateInfo, nint pAllocator, nint* pInstance);
    [LibraryImport(Lib)] internal static partial void vkDestroyInstance(nint instance, nint pAllocator);
    [LibraryImport(Lib)] internal static partial int vkEnumeratePhysicalDevices(nint instance, uint* pPhysicalDeviceCount, nint* pPhysicalDevices);
    [LibraryImport(Lib)] internal static partial void vkGetPhysicalDeviceProperties(nint physicalDevice, byte* pProperties);
    [LibraryImport(Lib)] internal static partial void vkGetPhysicalDeviceQueueFamilyProperties(nint physicalDevice, uint* pCount, VkQueueFamilyProperties* pProperties);
    [LibraryImport(Lib)] internal static partial void vkGetPhysicalDeviceMemoryProperties(nint physicalDevice, byte* pMemoryProperties);

    [LibraryImport(Lib)] internal static partial int vkCreateDevice(nint physicalDevice, VkDeviceCreateInfo* pCreateInfo, nint pAllocator, nint* pDevice);
    [LibraryImport(Lib)] internal static partial void vkDestroyDevice(nint device, nint pAllocator);
    [LibraryImport(Lib)] internal static partial void vkGetDeviceQueue(nint device, uint queueFamilyIndex, uint queueIndex, nint* pQueue);
    [LibraryImport(Lib)] internal static partial int vkDeviceWaitIdle(nint device);

    [LibraryImport(Lib)] internal static partial int vkCreateCommandPool(nint device, VkCommandPoolCreateInfo* pCreateInfo, nint pAllocator, ulong* pCommandPool);
    [LibraryImport(Lib)] internal static partial void vkDestroyCommandPool(nint device, ulong commandPool, nint pAllocator);
    [LibraryImport(Lib)] internal static partial int vkAllocateCommandBuffers(nint device, VkCommandBufferAllocateInfo* pAllocateInfo, nint* pCommandBuffers);
    [LibraryImport(Lib)] internal static partial int vkBeginCommandBuffer(nint commandBuffer, VkCommandBufferBeginInfo* pBeginInfo);
    [LibraryImport(Lib)] internal static partial int vkEndCommandBuffer(nint commandBuffer);
    [LibraryImport(Lib)] internal static partial int vkResetCommandBuffer(nint commandBuffer, uint flags);

    [LibraryImport(Lib)] internal static partial int vkCreateFence(nint device, VkFenceCreateInfo* pCreateInfo, nint pAllocator, ulong* pFence);
    [LibraryImport(Lib)] internal static partial void vkDestroyFence(nint device, ulong fence, nint pAllocator);
    [LibraryImport(Lib)] internal static partial int vkResetFences(nint device, uint fenceCount, ulong* pFences);
    [LibraryImport(Lib)] internal static partial int vkWaitForFences(nint device, uint fenceCount, ulong* pFences, uint waitAll, ulong timeout);
    [LibraryImport(Lib)] internal static partial int vkQueueSubmit(nint queue, uint submitCount, VkSubmitInfo* pSubmits, ulong fence);

    [LibraryImport(Lib)] internal static partial int vkCreateBuffer(nint device, VkBufferCreateInfo* pCreateInfo, nint pAllocator, ulong* pBuffer);
    [LibraryImport(Lib)] internal static partial void vkDestroyBuffer(nint device, ulong buffer, nint pAllocator);
    [LibraryImport(Lib)] internal static partial void vkGetBufferMemoryRequirements(nint device, ulong buffer, VkMemoryRequirements* pMemoryRequirements);
    [LibraryImport(Lib)] internal static partial int vkBindBufferMemory(nint device, ulong buffer, ulong memory, ulong memoryOffset);

    [LibraryImport(Lib)] internal static partial int vkCreateImage(nint device, VkImageCreateInfo* pCreateInfo, nint pAllocator, ulong* pImage);
    [LibraryImport(Lib)] internal static partial void vkDestroyImage(nint device, ulong image, nint pAllocator);
    [LibraryImport(Lib)] internal static partial void vkGetImageMemoryRequirements(nint device, ulong image, VkMemoryRequirements* pMemoryRequirements);
    [LibraryImport(Lib)] internal static partial int vkBindImageMemory(nint device, ulong image, ulong memory, ulong memoryOffset);

    [LibraryImport(Lib)] internal static partial int vkAllocateMemory(nint device, VkMemoryAllocateInfo* pAllocateInfo, nint pAllocator, ulong* pMemory);
    [LibraryImport(Lib)] internal static partial void vkFreeMemory(nint device, ulong memory, nint pAllocator);
    [LibraryImport(Lib)] internal static partial int vkMapMemory(nint device, ulong memory, ulong offset, ulong size, uint flags, void** ppData);
    [LibraryImport(Lib)] internal static partial void vkUnmapMemory(nint device, ulong memory);

    [LibraryImport(Lib)]
    internal static partial void vkCmdPipelineBarrier(
        nint commandBuffer, uint srcStageMask, uint dstStageMask, uint dependencyFlags,
        uint memoryBarrierCount, VkMemoryBarrier* pMemoryBarriers,
        uint bufferMemoryBarrierCount, nint pBufferMemoryBarriers,
        uint imageMemoryBarrierCount, VkImageMemoryBarrier* pImageMemoryBarriers);

    [LibraryImport(Lib)] internal static partial void vkCmdFillBuffer(nint commandBuffer, ulong dstBuffer, ulong dstOffset, ulong size, uint data);
    [LibraryImport(Lib)] internal static partial void vkCmdCopyBufferToImage(nint commandBuffer, ulong srcBuffer, ulong dstImage, uint dstImageLayout, uint regionCount, VkBufferImageCopy* pRegions);
    [LibraryImport(Lib)] internal static partial void vkCmdCopyImageToBuffer(nint commandBuffer, ulong srcImage, uint srcImageLayout, ulong dstBuffer, uint regionCount, VkBufferImageCopy* pRegions);
    [LibraryImport(Lib)] internal static partial void vkCmdClearColorImage(nint commandBuffer, ulong image, uint imageLayout, VkClearColorValue* pColor, uint rangeCount, VkImageSubresourceRange* pRanges);
}
