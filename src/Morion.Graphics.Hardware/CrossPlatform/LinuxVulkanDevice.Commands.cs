using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Vulkan 離屏裝置的命令錄製 / 提交 / 佈局轉換屏障部分（傳輸路徑與圖形管線共用）。</summary>
internal sealed unsafe partial class LinuxVulkanDevice
{
    internal void BeginCommandBuffer()
    {
        Check(LinuxVulkanInterop.vkResetCommandBuffer(_commandBuffer, 0), nameof(LinuxVulkanInterop.vkResetCommandBuffer));
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkConst.StructCommandBufferBeginInfo,
            flags = VkConst.CommandBufferUsageOneTimeSubmitBit
        };
        Check(LinuxVulkanInterop.vkBeginCommandBuffer(_commandBuffer, &begin), nameof(LinuxVulkanInterop.vkBeginCommandBuffer));
    }

    internal void EndSubmitAndWait()
    {
        Check(LinuxVulkanInterop.vkEndCommandBuffer(_commandBuffer), nameof(LinuxVulkanInterop.vkEndCommandBuffer));

        ulong fence = _fence;
        Check(LinuxVulkanInterop.vkResetFences(_device, 1, &fence), nameof(LinuxVulkanInterop.vkResetFences));

        nint cb = _commandBuffer;
        var submit = new VkSubmitInfo
        {
            sType = VkConst.StructSubmitInfo,
            commandBufferCount = 1,
            pCommandBuffers = (nint)(&cb)
        };
        Check(LinuxVulkanInterop.vkQueueSubmit(_queue, 1, &submit, fence), nameof(LinuxVulkanInterop.vkQueueSubmit));
        Check(LinuxVulkanInterop.vkWaitForFences(_device, 1, &fence, 1, FenceTimeoutNanoseconds), nameof(LinuxVulkanInterop.vkWaitForFences));
    }

    internal void RecordImageBarrier(ulong image, uint oldLayout, uint newLayout, uint srcStage, uint dstStage, uint srcAccess, uint dstAccess)
    {
        var barrier = new VkImageMemoryBarrier
        {
            sType = VkConst.StructImageMemoryBarrier,
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VkConst.QueueFamilyIgnored,
            dstQueueFamilyIndex = VkConst.QueueFamilyIgnored,
            image = image,
            subresourceRange = ColorRange()
        };
        LinuxVulkanInterop.vkCmdPipelineBarrier(
            _commandBuffer, srcStage, dstStage, 0,
            0, null, 0, 0, 1, &barrier);
    }

    /// <summary>確保主離屏影像處於指定 <c>VkImageLayout</c>（必要時錄製精確的管線屏障）。</summary>
    internal void EnsureMainImageLayout(uint targetLayout)
    {
        if (_imageLayout == targetLayout) return;
        (uint srcStage, uint srcAccess) = LayoutStageAccess(_imageLayout, isDst: false);
        (uint dstStage, uint dstAccess) = LayoutStageAccess(targetLayout, isDst: true);
        RecordImageBarrier(_image, _imageLayout, targetLayout, srcStage, dstStage, srcAccess, dstAccess);
        _imageLayout = targetLayout;
    }

    private static (uint Stage, uint Access) LayoutStageAccess(uint layout, bool isDst) => layout switch
    {
        VkConst.LayoutUndefined => (VkConst.StageTopOfPipeBit, 0u),
        VkConst.LayoutTransferDstOptimal => (VkConst.StageTransferBit, VkConst.AccessTransferWriteBit),
        VkConst.LayoutTransferSrcOptimal => (VkConst.StageTransferBit, isDst ? VkConst.AccessTransferReadBit : 0u),
        VkConst.LayoutColorAttachmentOptimal => (VkConst.StageColorAttachmentOutputBit,
            isDst ? VkConst.AccessColorAttachmentReadBit | VkConst.AccessColorAttachmentWriteBit : VkConst.AccessColorAttachmentWriteBit),
        VkConst.LayoutShaderReadOnlyOptimal => (VkConst.StageFragmentShaderBit, VkConst.AccessShaderReadBit),
        _ => (VkConst.StageAllCommandsBit, VkConst.AccessTransferReadBit | VkConst.AccessTransferWriteBit)
    };

    private void TransferBarrier()
    {
        var barrier = new VkMemoryBarrier
        {
            sType = VkConst.StructMemoryBarrier,
            srcAccessMask = VkConst.AccessTransferWriteBit,
            dstAccessMask = VkConst.AccessTransferReadBit | VkConst.AccessTransferWriteBit
        };
        LinuxVulkanInterop.vkCmdPipelineBarrier(
            _commandBuffer, VkConst.StageTransferBit, VkConst.StageTransferBit, 0,
            1, &barrier, 0, 0, 0, null);
    }

    internal static VkImageSubresourceRange ColorRange() => new()
    {
        aspectMask = VkConst.ImageAspectColorBit,
        baseMipLevel = 0,
        levelCount = 1,
        baseArrayLayer = 0,
        layerCount = 1
    };

    private static VkBufferImageCopy CopyRegion(ulong bufferOffset, int x, int y, int w, int h) => new()
    {
        bufferOffset = bufferOffset,
        bufferRowLength = (uint)w,
        bufferImageHeight = (uint)h,
        aspectMask = VkConst.ImageAspectColorBit,
        mipLevel = 0,
        baseArrayLayer = 0,
        layerCount = 1,
        imageOffsetX = x,
        imageOffsetY = y,
        imageOffsetZ = 0,
        imageExtentWidth = (uint)w,
        imageExtentHeight = (uint)h,
        imageExtentDepth = 1
    };

    private void RecordClear(Color color)
    {
        float a = color.A / 255f;
        var value = new VkClearColorValue
        {
            r = (color.R / 255f) * a,
            g = (color.G / 255f) * a,
            b = (color.B / 255f) * a,
            a = a
        };
        VkImageSubresourceRange range = ColorRange();
        LinuxVulkanInterop.vkCmdClearColorImage(_commandBuffer, _image, VkConst.LayoutTransferDstOptimal, &value, 1, &range);
    }

    /// <summary>新建影像：UNDEFINED → TRANSFER_DST 清為全透明，再轉為 COLOR_ATTACHMENT_OPTIMAL。</summary>
    private void InitializeImageToTransparent()
    {
        BeginCommandBuffer();
        EnsureMainImageLayout(VkConst.LayoutTransferDstOptimal);
        RecordClear(new Color(0, 0, 0, 0));
        EnsureMainImageLayout(VkConst.LayoutColorAttachmentOptimal);
        EndSubmitAndWait();
    }

    /// <summary>於 Vulkan 上執行像素精確的原生傳輸指令序列（Clear / 不透明 FillRect / 1:1 不透明 CopyImage）。</summary>
    public void ExecuteNative(List<VulkanNativeCommand> commands)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        BeginCommandBuffer();
        EnsureMainImageLayout(VkConst.LayoutTransferDstOptimal);
        foreach (VulkanNativeCommand c in commands)
        {
            switch (c.Kind)
            {
                case VulkanNativeCommandKind.Clear:
                    RecordClear(c.Color);
                    break;

                case VulkanNativeCommandKind.FillRect:
                {
                    uint packed = c.Color.R | ((uint)c.Color.G << 8) | ((uint)c.Color.B << 16) | ((uint)c.Color.A << 24);
                    ulong bytes = (ulong)c.Width * (ulong)c.Height * 4UL;
                    LinuxVulkanInterop.vkCmdFillBuffer(_commandBuffer, _scratch.Buffer, 0, bytes, packed);
                    TransferBarrier();
                    VkBufferImageCopy region = CopyRegion(0, c.X, c.Y, c.Width, c.Height);
                    LinuxVulkanInterop.vkCmdCopyBufferToImage(_commandBuffer, _scratch.Buffer, _image, VkConst.LayoutTransferDstOptimal, 1, &region);
                    break;
                }

                case VulkanNativeCommandKind.CopyImage:
                {
                    StageImagePixels(c);
                    VkBufferImageCopy region = CopyRegion((ulong)c.UploadOffset, c.X, c.Y, c.Width, c.Height);
                    LinuxVulkanInterop.vkCmdCopyBufferToImage(_commandBuffer, _upload.Buffer, _image, VkConst.LayoutTransferDstOptimal, 1, &region);
                    break;
                }
            }
            TransferBarrier();
        }
        EnsureMainImageLayout(VkConst.LayoutColorAttachmentOptimal);
        EndSubmitAndWait();
    }

    private void StageImagePixels(in VulkanNativeCommand c)
    {
        RgbaImage image = c.Image!;
        int rowBytes = c.Width * 4;
        byte* dst = _upload.Mapped + c.UploadOffset;
        ReadOnlySpan<byte> src = image.RgbaPixels;
        for (int row = 0; row < c.Height; row++)
        {
            src.Slice(((c.SourceY + row) * image.Width + c.SourceX) * 4, rowBytes)
                .CopyTo(new Span<byte>(dst + ((long)row * rowBytes), rowBytes));
        }
    }

    /// <summary>將已寫入 <see cref="UploadPointer"/> 的整幀直通 Alpha RGBA 預乘後上傳至主離屏影像。</summary>
    public void UploadFrameFromStaging()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int len = Width * Height * 4;
        byte* p = _upload.Mapped;
        for (int i = 0; i < len; i += 4)
        {
            uint a = p[i + 3];
            if (a == 255u) continue;
            if (a == 0u)
            {
                p[i] = 0;
                p[i + 1] = 0;
                p[i + 2] = 0;
                continue;
            }
            p[i] = (byte)(((p[i] * a) + 127u) / 255u);
            p[i + 1] = (byte)(((p[i + 1] * a) + 127u) / 255u);
            p[i + 2] = (byte)(((p[i + 2] * a) + 127u) / 255u);
        }

        BeginCommandBuffer();
        EnsureMainImageLayout(VkConst.LayoutTransferDstOptimal);
        VkBufferImageCopy region = CopyRegion(0, 0, 0, Width, Height);
        LinuxVulkanInterop.vkCmdCopyBufferToImage(_commandBuffer, _upload.Buffer, _image, VkConst.LayoutTransferDstOptimal, 1, &region);
        EnsureMainImageLayout(VkConst.LayoutColorAttachmentOptimal);
        EndSubmitAndWait();
    }

    /// <summary>以 <c>vkCmdCopyImageToBuffer</c> 將預乘離屏影像回讀並反預乘為直通 Alpha RGBA。</summary>
    public void ReadbackFrame(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = Width * Height * 4;
        if (destination.Length < needed) throw new ArgumentException("Destination too small.", nameof(destination));

        BeginCommandBuffer();
        EnsureMainImageLayout(VkConst.LayoutTransferSrcOptimal);
        VkBufferImageCopy region = CopyRegion(0, 0, 0, Width, Height);
        LinuxVulkanInterop.vkCmdCopyImageToBuffer(_commandBuffer, _image, VkConst.LayoutTransferSrcOptimal, _readback.Buffer, 1, &region);
        var hostBarrier = new VkMemoryBarrier
        {
            sType = VkConst.StructMemoryBarrier,
            srcAccessMask = VkConst.AccessTransferWriteBit,
            dstAccessMask = VkConst.AccessHostReadBit
        };
        LinuxVulkanInterop.vkCmdPipelineBarrier(
            _commandBuffer, VkConst.StageTransferBit, VkConst.StageHostBit, 0,
            1, &hostBarrier, 0, 0, 0, null);
        EnsureMainImageLayout(VkConst.LayoutColorAttachmentOptimal);
        EndSubmitAndWait();

        byte* src = _readback.Mapped;
        for (int i = 0; i < needed; i += 4)
        {
            uint a = src[i + 3];
            destination[i + 3] = (byte)a;
            if (a == 255u)
            {
                destination[i] = src[i];
                destination[i + 1] = src[i + 1];
                destination[i + 2] = src[i + 2];
                continue;
            }
            if (a == 0u)
            {
                destination[i] = 0;
                destination[i + 1] = 0;
                destination[i + 2] = 0;
                continue;
            }
            uint half = a >> 1;
            destination[i] = (byte)Math.Min(255u, ((src[i] * 255u) + half) / a);
            destination[i + 1] = (byte)Math.Min(255u, ((src[i + 1] * 255u) + half) / a);
            destination[i + 2] = (byte)Math.Min(255u, ((src[i + 2] * 255u) + half) / a);
        }
    }
}
