using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux Vulkan 1.0 離屏 2D SDF 圖形管線：持有 RenderPass（LOAD/STORE + 預乘 Alpha 混合）、Framebuffer、
/// SPIR-V 著色器管線、256-byte 對齊動態 UBO 環形緩衝區、Linear/Nearest 取樣器、1x1 白色預設紋理、
/// 單幀影像貼圖快取與軟體疊加紋理。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal sealed unsafe class LinuxVulkanPipeline : IDisposable
{
    private const int UboStride = 512; // >= 496 bytes 且為 256 的倍數（符合 Vulkan 1.0 所有裝置 minUniformBufferOffsetAlignment <= 256 上限）
    private const int InitialUboSlots = 256;
    private const int FrameTexPoolCapacity = 64;

    private struct TextureEntry
    {
        public ulong Image;
        public ulong Memory;
        public ulong View;
        public ulong Set;
        public uint Layout;
        public int Width;
        public int Height;
    }

    private readonly LinuxVulkanDevice _dev;
    private readonly Dictionary<RgbaImage, TextureEntry> _frameTextures = new(ReferenceEqualityComparer.Instance);
    private readonly List<ulong> _frameStagingBuffers = [];
    private readonly List<ulong> _frameStagingMemories = [];
    private readonly List<ulong> _frameTexPools = [];
    private readonly List<ulong> _freeFrameTexSets = [];
    private readonly float[] _uboScratch = new float[LinuxVulkanSpirvShaders.UniformStructSize / 4];

    private ulong _imageView;
    private ulong _renderPass;
    private ulong _framebuffer;
    private ulong _vertModule;
    private ulong _fragModule;
    private ulong _uboSetLayout;
    private ulong _texSetLayout;
    private ulong _pipelineLayout;
    private ulong _pipeline;
    private ulong _linearSampler;
    private ulong _nearestSampler;
    private ulong _uboPool;
    private ulong _uboSet;
    private ulong _persistentTexPool;
    private TextureEntry _dummyWhite;
    private TextureEntry _overlay;
    private ulong _uboBuffer;
    private ulong _uboMemory;
    private byte* _uboMapped;
    private int _uboCapacity;
    private int _uboCursor;
    private ulong _overlayStagingBuffer;
    private ulong _overlayStagingMemory;
    private byte* _overlayStagingMapped;
    private long _overlayStagingSize;
    private int _framePoolIndex;
    private bool _inRenderPass;
    private bool _overlayDirtyInBatch;
    private ulong _boundTexSet;
    private RectF? _activeClip;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    internal LinuxVulkanPipeline(LinuxVulkanDevice device)
    {
        _dev = device;
        try
        {
            CreateRenderPass();
            CreateSamplers();
            CreateDescriptorLayoutsAndPipeline();
            CreateUboRing(InitialUboSlots);
            CreatePersistentDescriptorsAndDummy();
            CreateFramebufferAttachments();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void OnDeviceResized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DestroyFramebufferAttachments();
        DestroyOverlayTexture();
        CreateFramebufferAttachments();
    }

    internal void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _uboCursor = 0;
        _overlayDirtyInBatch = false;
        _inRenderPass = false;
        _boundTexSet = 0;
        _activeClip = null;
        _dev.BeginCommandBuffer();
        BeginRenderPass();
    }

    internal void EndFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_inRenderPass) EndRenderPass();
        _dev.EndSubmitAndWait();
        CleanupFrameResources();
    }

    internal void AbortFrame()
    {
        _inRenderPass = false;
        _overlayDirtyInBatch = false;
        _boundTexSet = 0;
        _activeClip = null;
        CleanupFrameResources();
    }

    internal void SetScissor(RectF? clip)
    {
        _activeClip = clip;
        if (_inRenderPass) ApplyScissor(clip);
    }

    internal void Clear(Color color)
    {
        EnsureInRenderPass();
        float a = color.A / 255f;
        var attachment = new VkClearAttachment
        {
            aspectMask = VkConst.ImageAspectColorBit,
            colorAttachment = 0,
            clearValue = new VkClearColorValue
            {
                r = (color.R / 255f) * a,
                g = (color.G / 255f) * a,
                b = (color.B / 255f) * a,
                a = a
            }
        };
        var rect = new VkClearRect
        {
            rect = new VkRect2D { extent = new VkExtent2D { width = (uint)_dev.Width, height = (uint)_dev.Height } },
            baseArrayLayer = 0,
            layerCount = 1
        };
        LinuxVulkanInterop.vkCmdClearAttachments(_dev.CommandBuffer, 1, &attachment, 1, &rect);
    }

    internal void FillRoundRect(in Transform2D xf, RectF bounds, float radius, Color color, float alpha) =>
        DrawShape(LinuxVulkanSpirvShaders.KindRoundRectFill, in xf, bounds, radius, 0f, color, alpha, 0f, _dummyWhite.Set, 0);

    internal void StrokeRoundRect(in Transform2D xf, RectF bounds, float radius, float strokeWidth, Color color, float alpha) =>
        DrawShape(LinuxVulkanSpirvShaders.KindRoundRectStroke, in xf, bounds, radius, strokeWidth * 0.5f, color, alpha, 0f, _dummyWhite.Set, 0);

    internal void FillEllipse(in Transform2D xf, RectF bounds, Color color, float alpha) =>
        DrawShape(LinuxVulkanSpirvShaders.KindEllipseFill, in xf, bounds, 0f, 0f, color, alpha, 0f, _dummyWhite.Set, 0);

    internal void StrokeEllipse(in Transform2D xf, RectF bounds, float strokeWidth, Color color, float alpha) =>
        DrawShape(LinuxVulkanSpirvShaders.KindEllipseStroke, in xf, bounds, 0f, strokeWidth * 0.5f, color, alpha, 0f, _dummyWhite.Set, 0);

    internal void DrawLine(in Transform2D xf, PointF a, PointF b, float strokeWidth, StrokeCap cap, Color color, float alpha)
    {
        float hs = strokeWidth * 0.5f;
        float pad = cap == StrokeCap.Square ? hs * 1.5f : hs;
        float minX = MathF.Min(a.X, b.X) - pad, minY = MathF.Min(a.Y, b.Y) - pad;
        float maxX = MathF.Max(a.X, b.X) + pad, maxY = MathF.Max(a.Y, b.Y) + pad;
        var box = new RectF(minX, minY, maxX - minX, maxY - minY);
        WriteVec4(7, a.X, a.Y, b.X, b.Y);
        DrawShape(LinuxVulkanSpirvShaders.KindLine, in xf, box, 0f, hs, color, alpha, (float)(int)cap, _dummyWhite.Set, 0);
    }

    internal void FillLinearGradient(in Transform2D xf, RectF bounds, float radius, float angleDegrees, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        int n = WriteGradientStops(stops);
        if (n == 0) return;
        float rad = angleDegrees * (MathF.PI / 180f);
        WriteVec4(8, bounds.X, bounds.Y, 1f / MathF.Max(1f, bounds.Width), 1f / MathF.Max(1f, bounds.Height));
        WriteVec4(9, MathF.Cos(rad), MathF.Sin(rad), 0f, 0f);
        DrawShape(LinuxVulkanSpirvShaders.KindLinearGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0f, _dummyWhite.Set, n);
    }

    internal void FillRadialGradient(in Transform2D xf, RectF bounds, float radius, PointF centerNorm, float radiusNorm, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        int n = WriteGradientStops(stops);
        if (n == 0) return;
        float gcx = bounds.X + (bounds.Width * centerNorm.X);
        float gcy = bounds.Y + (bounds.Height * centerNorm.Y);
        float invR = 1f / MathF.Max(1f, MathF.Max(bounds.Width, bounds.Height) * radiusNorm);
        WriteVec4(8, gcx, gcy, invR, 0f);
        DrawShape(LinuxVulkanSpirvShaders.KindRadialGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0f, _dummyWhite.Set, n);
    }

    internal void DrawImage(in Transform2D xf, RgbaImage image, RectF dest, RectF src, bool flipH, bool flipV, float alpha)
    {
        if (dest.IsEmpty || src.IsEmpty) return;
        TextureEntry tex = GetOrCreateFrameTexture(image);
        float iw = image.Width, ih = image.Height;
        float du = src.Width / iw, dv = src.Height / ih;
        float u0 = src.X / iw, v0 = src.Y / ih;
        if (flipH) { u0 += du; du = -du; }
        if (flipV) { v0 += dv; dv = -dv; }
        WriteVec4(10, u0, v0, du, dv);
        DrawShape(LinuxVulkanSpirvShaders.KindImage, in xf, dest, 0f, 0f, Color.White, alpha, 0f, tex.Set, 0);
    }

    internal void DrawOverlay(byte[] rgba)
    {
        int w = _dev.Width, h = _dev.Height;
        long needed = (long)w * h * 4;
        if (_overlayDirtyInBatch) FlushBatch();
        else if (_inRenderPass) EndRenderPass();

        EnsureOverlayTextureAndStaging(w, h, needed);
        rgba.AsSpan(0, (int)needed).CopyTo(new Span<byte>(_overlayStagingMapped, (int)needed));
        RecordTextureUpload(ref _overlay, _overlayStagingBuffer, w, h);
        _overlayDirtyInBatch = true;

        WriteVec4(10, 0f, 0f, 1f, 1f);
        var full = new RectF(0f, 0f, w, h);
        Transform2D identity = Transform2D.Identity;
        DrawShape(LinuxVulkanSpirvShaders.KindImage, in identity, full, 0f, 0f, Color.White, 1f, 0f, _overlay.Set, 0);
    }

    private int WriteGradientStops(ReadOnlySpan<GradientStop> stops)
    {
        int n = Math.Min(stops.Length, LinuxVulkanSpirvShaders.MaxGradientStops);
        if (n == 0) return 0;
        Array.Clear(_uboScratch, 11 * 4, 4 * 4);
        for (int i = 0; i < n; i++)
        {
            _uboScratch[(11 * 4) + i] = stops[i].Offset;
            Color sc = stops[i].Color;
            int ci = (15 * 4) + (i * 4);
            _uboScratch[ci + 0] = sc.R / 255f;
            _uboScratch[ci + 1] = sc.G / 255f;
            _uboScratch[ci + 2] = sc.B / 255f;
            _uboScratch[ci + 3] = sc.A / 255f;
        }
        return n;
    }

    private void DrawShape(int kind, in Transform2D xf, RectF localBounds, float radius, float strokeHalf, Color color, float alpha, float cap, ulong texSet, int stopCount)
    {
        if (localBounds.IsEmpty || !xf.TryInvert(out Transform2D inv)) return;
        float scale = MathF.Sqrt(MathF.Abs(xf.Determinant));
        float margin = strokeHalf + (1.5f / MathF.Max(1e-3f, scale));
        float x0 = localBounds.Left - margin, y0 = localBounds.Top - margin, x1 = localBounds.Right + margin, y1 = localBounds.Bottom + margin;
        PointF c0 = xf.TransformPoint(new PointF(x0, y0)), c1 = xf.TransformPoint(new PointF(x1, y0));
        PointF c2 = xf.TransformPoint(new PointF(x1, y1)), c3 = xf.TransformPoint(new PointF(x0, y1));
        float bx0 = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        float by0 = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        float bx1 = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        float by1 = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
        if (bx1 <= 0f || by1 <= 0f || bx0 >= _dev.Width || by0 >= _dev.Height) return;

        if (_uboCursor >= _uboCapacity) FlushBatch();
        EnsureInRenderPass();

        float hx = localBounds.Width * 0.5f, hy = localBounds.Height * 0.5f;
        float r = Math.Clamp(radius, 0f, MathF.Min(hx, hy));
        WriteVec4(0, bx0, by0, bx1, by1);
        WriteVec4(1, _dev.Width, _dev.Height, kind, stopCount);
        WriteVec4(2, inv.M11, inv.M12, inv.M21, inv.M22);
        WriteVec4(3, inv.Tx, inv.Ty, 0f, 0f);
        WriteVec4(4, localBounds.MidX, localBounds.MidY, hx, hy);
        WriteVec4(5, r, strokeHalf, scale, cap);
        WriteVec4(6, color.R / 255f, color.G / 255f, color.B / 255f, (color.A / 255f) * alpha);

        uint dynamicOffset = (uint)(_uboCursor * UboStride);
        fixed (float* pSrc = _uboScratch)
            Buffer.MemoryCopy(pSrc, _uboMapped + dynamicOffset, UboStride, LinuxVulkanSpirvShaders.UniformStructSize);
        _uboCursor++;

        nint cb = _dev.CommandBuffer;
        ulong uboSet = _uboSet;
        LinuxVulkanInterop.vkCmdBindDescriptorSets(cb, VkPipeConst.PipelineBindPointGraphics, _pipelineLayout, 0, 1, &uboSet, 1, &dynamicOffset);
        if (_boundTexSet != texSet)
        {
            ulong tSet = texSet;
            LinuxVulkanInterop.vkCmdBindDescriptorSets(cb, VkPipeConst.PipelineBindPointGraphics, _pipelineLayout, 1, 1, &tSet, 0, null);
            _boundTexSet = texSet;
        }
        LinuxVulkanInterop.vkCmdDraw(cb, 4, 1, 0, 0);
    }

    private void WriteVec4(int slot, float x, float y, float z, float w)
    {
        int i = slot * 4;
        _uboScratch[i + 0] = x;
        _uboScratch[i + 1] = y;
        _uboScratch[i + 2] = z;
        _uboScratch[i + 3] = w;
    }

    private void EnsureInRenderPass()
    {
        if (!_inRenderPass) BeginRenderPass();
    }

    private void BeginRenderPass()
    {
        _dev.EnsureMainImageLayout(VkConst.LayoutColorAttachmentOptimal);
        var begin = new VkRenderPassBeginInfo
        {
            sType = VkPipeConst.StructRenderPassBeginInfo,
            renderPass = _renderPass,
            framebuffer = _framebuffer,
            renderArea = new VkRect2D { extent = new VkExtent2D { width = (uint)_dev.Width, height = (uint)_dev.Height } }
        };
        nint cb = _dev.CommandBuffer;
        LinuxVulkanInterop.vkCmdBeginRenderPass(cb, &begin, VkPipeConst.SubpassContentsInline);
        LinuxVulkanInterop.vkCmdBindPipeline(cb, VkPipeConst.PipelineBindPointGraphics, _pipeline);
        var vp = new VkViewport { width = _dev.Width, height = _dev.Height, maxDepth = 1f };
        LinuxVulkanInterop.vkCmdSetViewport(cb, 0, 1, &vp);
        ApplyScissor(_activeClip);
        _boundTexSet = 0;
        _inRenderPass = true;
    }

    private void EndRenderPass()
    {
        LinuxVulkanInterop.vkCmdEndRenderPass(_dev.CommandBuffer);
        _inRenderPass = false;
    }

    private void FlushBatch()
    {
        if (_inRenderPass) EndRenderPass();
        _dev.EndSubmitAndWait();
        _uboCursor = 0;
        _overlayDirtyInBatch = false;
        _dev.BeginCommandBuffer();
    }

    private void ApplyScissor(RectF? clip)
    {
        int w = _dev.Width, h = _dev.Height;
        int x0 = 0, y0 = 0, x1 = w, y1 = h;
        if (clip is { } c)
        {
            x0 = Math.Clamp((int)MathF.Floor(c.Left), 0, w);
            y0 = Math.Clamp((int)MathF.Floor(c.Top), 0, h);
            x1 = Math.Clamp((int)MathF.Ceiling(c.Right), x0, w);
            y1 = Math.Clamp((int)MathF.Ceiling(c.Bottom), y0, h);
        }
        var scissor = new VkRect2D
        {
            offset = new VkOffset2D { x = x0, y = y0 },
            extent = new VkExtent2D { width = (uint)(x1 - x0), height = (uint)(y1 - y0) }
        };
        LinuxVulkanInterop.vkCmdSetScissor(_dev.CommandBuffer, 0, 1, &scissor);
    }

    private TextureEntry GetOrCreateFrameTexture(RgbaImage image)
    {
        if (_frameTextures.TryGetValue(image, out TextureEntry existing)) return existing;
        if (_inRenderPass) EndRenderPass();

        long bytes = (long)image.Width * image.Height * 4;
        var (stagingBuf, stagingMem) = _dev.CreateHostBufferRaw(bytes, VkConst.BufferUsageTransferSrcBit, out byte* stagingPtr);
        _frameStagingBuffers.Add(stagingBuf);
        _frameStagingMemories.Add(stagingMem);
        image.RgbaPixels.AsSpan(0, (int)bytes).CopyTo(new Span<byte>(stagingPtr, (int)bytes));
        LinuxVulkanInterop.vkUnmapMemory(_dev.DeviceHandle, stagingMem);

        ulong set = AllocateFrameTextureSet();
        TextureEntry entry = CreateSampledTexture(image.Width, image.Height, _linearSampler, set);
        RecordTextureUpload(ref entry, stagingBuf, image.Width, image.Height);
        _frameTextures[image] = entry;
        return entry;
    }

    private void EnsureOverlayTextureAndStaging(int w, int h, long bytes)
    {
        if (_overlay.Image == 0 || _overlay.Width != w || _overlay.Height != h)
        {
            DestroyOverlayTexture();
            if (_overlay.Set == 0) _overlay.Set = AllocateDescriptorSet(_persistentTexPool, _texSetLayout);
            ulong keepSet = _overlay.Set;
            _overlay = CreateSampledTexture(w, h, _nearestSampler, keepSet);
        }
        if (_overlayStagingBuffer == 0 || _overlayStagingSize < bytes)
        {
            DestroyOverlayStaging();
            (_overlayStagingBuffer, _overlayStagingMemory) = _dev.CreateHostBufferRaw(bytes, VkConst.BufferUsageTransferSrcBit, out _overlayStagingMapped);
            _overlayStagingSize = bytes;
        }
    }

    private TextureEntry CreateSampledTexture(int w, int h, ulong sampler, ulong set)
    {
        var (img, mem) = _dev.CreateDeviceImage(w, h, VkConst.ImageUsageTransferDstBit | VkConst.ImageUsageSampledBit);
        ulong view = 0;
        try
        {
            view = CreateImageView(img);
            UpdateSamplerDescriptor(set, sampler, view);
            return new TextureEntry { Image = img, Memory = mem, View = view, Set = set, Layout = VkConst.LayoutUndefined, Width = w, Height = h };
        }
        catch
        {
            DestroyTextureHandles(img, mem, view);
            throw;
        }
    }

    private void RecordTextureUpload(ref TextureEntry tex, ulong stagingBuffer, int w, int h)
    {
        uint srcStage = tex.Layout == VkConst.LayoutUndefined ? VkConst.StageTopOfPipeBit : VkConst.StageFragmentShaderBit;
        uint srcAccess = tex.Layout == VkConst.LayoutUndefined ? 0u : VkConst.AccessShaderReadBit;
        _dev.RecordImageBarrier(tex.Image, tex.Layout, VkConst.LayoutTransferDstOptimal, srcStage, VkConst.StageTransferBit, srcAccess, VkConst.AccessTransferWriteBit);
        var region = new VkBufferImageCopy
        {
            bufferRowLength = (uint)w, bufferImageHeight = (uint)h,
            aspectMask = VkConst.ImageAspectColorBit, layerCount = 1,
            imageExtentWidth = (uint)w, imageExtentHeight = (uint)h, imageExtentDepth = 1
        };
        LinuxVulkanInterop.vkCmdCopyBufferToImage(_dev.CommandBuffer, stagingBuffer, tex.Image, VkConst.LayoutTransferDstOptimal, 1, &region);
        _dev.RecordImageBarrier(tex.Image, VkConst.LayoutTransferDstOptimal, VkConst.LayoutShaderReadOnlyOptimal, VkConst.StageTransferBit, VkConst.StageFragmentShaderBit, VkConst.AccessTransferWriteBit, VkConst.AccessShaderReadBit);
        tex.Layout = VkConst.LayoutShaderReadOnlyOptimal;
    }

    private void CleanupFrameResources()
    {
        nint dev = _dev.DeviceHandle;
        foreach (TextureEntry tex in _frameTextures.Values) DestroyTextureHandles(tex.Image, tex.Memory, tex.View);
        _frameTextures.Clear();
        for (int i = 0; i < _frameStagingBuffers.Count; i++)
        {
            LinuxVulkanInterop.vkDestroyBuffer(dev, _frameStagingBuffers[i], 0);
            LinuxVulkanInterop.vkFreeMemory(dev, _frameStagingMemories[i], 0);
        }
        _frameStagingBuffers.Clear();
        _frameStagingMemories.Clear();
        _freeFrameTexSets.Clear();
        foreach (ulong pool in _frameTexPools)
            LinuxVulkanDevice.Check(LinuxVulkanInterop.vkResetDescriptorPool(dev, pool, 0), nameof(LinuxVulkanInterop.vkResetDescriptorPool));
        _framePoolIndex = 0;
    }

    private ulong AllocateFrameTextureSet()
    {
        if (_freeFrameTexSets.Count > 0)
        {
            int last = _freeFrameTexSets.Count - 1;
            ulong reused = _freeFrameTexSets[last];
            _freeFrameTexSets.RemoveAt(last);
            return reused;
        }
        if (_framePoolIndex >= _frameTexPools.Count)
            _frameTexPools.Add(CreateDescriptorPool(VkPipeConst.DescriptorCombinedImageSampler, FrameTexPoolCapacity));
        ulong pool = _frameTexPools[_framePoolIndex++];
        ulong[] layouts = new ulong[FrameTexPoolCapacity];
        Array.Fill(layouts, _texSetLayout);
        ulong[] sets = new ulong[FrameTexPoolCapacity];
        fixed (ulong* pLayouts = layouts)
        fixed (ulong* pSets = sets)
        {
            var alloc = new VkDescriptorSetAllocateInfo
            {
                sType = VkPipeConst.StructDescriptorSetAllocateInfo,
                descriptorPool = pool,
                descriptorSetCount = FrameTexPoolCapacity,
                pSetLayouts = (nint)pLayouts
            };
            LinuxVulkanDevice.Check(LinuxVulkanInterop.vkAllocateDescriptorSets(_dev.DeviceHandle, &alloc, pSets), nameof(LinuxVulkanInterop.vkAllocateDescriptorSets));
        }
        for (int i = 1; i < FrameTexPoolCapacity; i++) _freeFrameTexSets.Add(sets[i]);
        return sets[0];
    }

    private void CreateRenderPass()
    {
        var att = new VkAttachmentDescription
        {
            format = VkConst.FormatR8G8B8A8Unorm, samples = 1,
            loadOp = VkPipeConst.AttachmentLoadOpLoad, storeOp = VkPipeConst.AttachmentStoreOpStore,
            stencilLoadOp = 2, stencilStoreOp = 1, // DONT_CARE
            initialLayout = VkConst.LayoutColorAttachmentOptimal, finalLayout = VkConst.LayoutColorAttachmentOptimal
        };
        var colorRef = new VkAttachmentReference { attachment = 0, layout = VkConst.LayoutColorAttachmentOptimal };
        var subpass = new VkSubpassDescription
        {
            pipelineBindPoint = VkPipeConst.PipelineBindPointGraphics,
            colorAttachmentCount = 1, pColorAttachments = (nint)(&colorRef)
        };
        var deps = stackalloc VkSubpassDependency[2];
        deps[0] = new VkSubpassDependency
        {
            srcSubpass = VkPipeConst.SubpassExternal, dstSubpass = 0,
            srcStageMask = VkConst.StageColorAttachmentOutputBit | VkConst.StageTransferBit,
            dstStageMask = VkConst.StageColorAttachmentOutputBit,
            srcAccessMask = VkConst.AccessColorAttachmentWriteBit | VkConst.AccessTransferWriteBit,
            dstAccessMask = VkConst.AccessColorAttachmentReadBit | VkConst.AccessColorAttachmentWriteBit
        };
        deps[1] = new VkSubpassDependency
        {
            srcSubpass = 0, dstSubpass = VkPipeConst.SubpassExternal,
            srcStageMask = VkConst.StageColorAttachmentOutputBit,
            dstStageMask = VkConst.StageColorAttachmentOutputBit | VkConst.StageTransferBit,
            srcAccessMask = VkConst.AccessColorAttachmentWriteBit,
            dstAccessMask = VkConst.AccessColorAttachmentReadBit | VkConst.AccessColorAttachmentWriteBit | VkConst.AccessTransferReadBit
        };
        var info = new VkRenderPassCreateInfo
        {
            sType = VkPipeConst.StructRenderPassCreateInfo,
            attachmentCount = 1, pAttachments = (nint)(&att),
            subpassCount = 1, pSubpasses = (nint)(&subpass),
            dependencyCount = 2, pDependencies = (nint)deps
        };
        ulong rp = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateRenderPass(_dev.DeviceHandle, &info, 0, &rp), nameof(LinuxVulkanInterop.vkCreateRenderPass));
        _renderPass = rp;
    }

    private void CreateSamplers()
    {
        _linearSampler = CreateSampler(VkPipeConst.FilterLinear);
        _nearestSampler = CreateSampler(VkPipeConst.FilterNearest);
    }

    private ulong CreateSampler(uint filter)
    {
        var info = new VkSamplerCreateInfo
        {
            sType = VkPipeConst.StructSamplerCreateInfo,
            magFilter = filter, minFilter = filter,
            addressModeU = VkPipeConst.AddressModeClampToEdge,
            addressModeV = VkPipeConst.AddressModeClampToEdge,
            addressModeW = VkPipeConst.AddressModeClampToEdge,
            maxAnisotropy = 1f
        };
        ulong s = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateSampler(_dev.DeviceHandle, &info, 0, &s), nameof(LinuxVulkanInterop.vkCreateSampler));
        return s;
    }

    private void CreateDescriptorLayoutsAndPipeline()
    {
        nint dev = _dev.DeviceHandle;
        var uboBind = new VkDescriptorSetLayoutBinding
        {
            binding = 0, descriptorType = VkPipeConst.DescriptorUniformBufferDynamic, descriptorCount = 1,
            stageFlags = VkPipeConst.ShaderStageVertexBit | VkPipeConst.ShaderStageFragmentBit
        };
        var uboInfo = new VkDescriptorSetLayoutCreateInfo { sType = VkPipeConst.StructDescriptorSetLayoutCreateInfo, bindingCount = 1, pBindings = (nint)(&uboBind) };
        ulong uboL = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateDescriptorSetLayout(dev, &uboInfo, 0, &uboL), nameof(LinuxVulkanInterop.vkCreateDescriptorSetLayout));
        _uboSetLayout = uboL;

        var texBind = new VkDescriptorSetLayoutBinding
        {
            binding = 0, descriptorType = VkPipeConst.DescriptorCombinedImageSampler, descriptorCount = 1,
            stageFlags = VkPipeConst.ShaderStageFragmentBit
        };
        var texInfo = new VkDescriptorSetLayoutCreateInfo { sType = VkPipeConst.StructDescriptorSetLayoutCreateInfo, bindingCount = 1, pBindings = (nint)(&texBind) };
        ulong texL = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateDescriptorSetLayout(dev, &texInfo, 0, &texL), nameof(LinuxVulkanInterop.vkCreateDescriptorSetLayout));
        _texSetLayout = texL;

        ulong* layouts = stackalloc ulong[2] { _uboSetLayout, _texSetLayout };
        var plInfo = new VkPipelineLayoutCreateInfo { sType = VkPipeConst.StructPipelineLayoutCreateInfo, setLayoutCount = 2, pSetLayouts = (nint)layouts };
        ulong pl = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreatePipelineLayout(dev, &plInfo, 0, &pl), nameof(LinuxVulkanInterop.vkCreatePipelineLayout));
        _pipelineLayout = pl;

        _vertModule = CreateShaderModule(LinuxVulkanSpirvShaders.VertexSpirv);
        _fragModule = CreateShaderModule(LinuxVulkanSpirvShaders.FragmentSpirv);
        fixed (byte* pMain = "main\0"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            stages[0] = new VkPipelineShaderStageCreateInfo { sType = VkPipeConst.StructPipelineShaderStageCreateInfo, stage = VkPipeConst.ShaderStageVertexBit, module = _vertModule, pName = (nint)pMain };
            stages[1] = new VkPipelineShaderStageCreateInfo { sType = VkPipeConst.StructPipelineShaderStageCreateInfo, stage = VkPipeConst.ShaderStageFragmentBit, module = _fragModule, pName = (nint)pMain };
            var vtx = new VkPipelineVertexInputStateCreateInfo { sType = VkPipeConst.StructPipelineVertexInputStateCreateInfo };
            var ia = new VkPipelineInputAssemblyStateCreateInfo { sType = VkPipeConst.StructPipelineInputAssemblyStateCreateInfo, topology = VkPipeConst.TopologyTriangleStrip };
            var vp = new VkPipelineViewportStateCreateInfo { sType = VkPipeConst.StructPipelineViewportStateCreateInfo, viewportCount = 1, scissorCount = 1 };
            var rs = new VkPipelineRasterizationStateCreateInfo { sType = VkPipeConst.StructPipelineRasterizationStateCreateInfo, lineWidth = 1f };
            var ms = new VkPipelineMultisampleStateCreateInfo { sType = VkPipeConst.StructPipelineMultisampleStateCreateInfo, rasterizationSamples = 1 };
            var blendAtt = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = 1,
                srcColorBlendFactor = VkPipeConst.BlendFactorOne, dstColorBlendFactor = VkPipeConst.BlendFactorOneMinusSrcAlpha, colorBlendOp = VkPipeConst.BlendOpAdd,
                srcAlphaBlendFactor = VkPipeConst.BlendFactorOne, dstAlphaBlendFactor = VkPipeConst.BlendFactorOneMinusSrcAlpha, alphaBlendOp = VkPipeConst.BlendOpAdd,
                colorWriteMask = VkPipeConst.ColorComponentRgba
            };
            var cb = new VkPipelineColorBlendStateCreateInfo { sType = VkPipeConst.StructPipelineColorBlendStateCreateInfo, attachmentCount = 1, pAttachments = (nint)(&blendAtt) };
            uint* dynStates = stackalloc uint[2] { VkPipeConst.DynamicStateViewport, VkPipeConst.DynamicStateScissor };
            var dyn = new VkPipelineDynamicStateCreateInfo { sType = VkPipeConst.StructPipelineDynamicStateCreateInfo, dynamicStateCount = 2, pDynamicStates = (nint)dynStates };
            var gp = new VkGraphicsPipelineCreateInfo
            {
                sType = VkPipeConst.StructGraphicsPipelineCreateInfo,
                stageCount = 2, pStages = (nint)stages,
                pVertexInputState = (nint)(&vtx), pInputAssemblyState = (nint)(&ia),
                pViewportState = (nint)(&vp), pRasterizationState = (nint)(&rs),
                pMultisampleState = (nint)(&ms), pColorBlendState = (nint)(&cb),
                pDynamicState = (nint)(&dyn), layout = _pipelineLayout, renderPass = _renderPass
            };
            ulong pipe = 0;
            LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateGraphicsPipelines(dev, 0, 1, &gp, 0, &pipe), nameof(LinuxVulkanInterop.vkCreateGraphicsPipelines));
            _pipeline = pipe;
        }
    }

    private ulong CreateShaderModule(uint[] code)
    {
        fixed (uint* p = code)
        {
            var info = new VkShaderModuleCreateInfo { sType = VkPipeConst.StructShaderModuleCreateInfo, codeSize = (nuint)(code.Length * 4), pCode = (nint)p };
            ulong mod = 0;
            LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateShaderModule(_dev.DeviceHandle, &info, 0, &mod), nameof(LinuxVulkanInterop.vkCreateShaderModule));
            return mod;
        }
    }

    private void CreateUboRing(int slots)
    {
        (_uboBuffer, _uboMemory) = _dev.CreateHostBufferRaw((long)slots * UboStride, VkConst.BufferUsageUniformBufferBit, out _uboMapped);
        _uboCapacity = slots;
    }

    private void CreatePersistentDescriptorsAndDummy()
    {
        _uboPool = CreateDescriptorPool(VkPipeConst.DescriptorUniformBufferDynamic, 1);
        _uboSet = AllocateDescriptorSet(_uboPool, _uboSetLayout);
        var bufInfo = new VkDescriptorBufferInfo { buffer = _uboBuffer, offset = 0, range = LinuxVulkanSpirvShaders.UniformStructSize };
        var write = new VkWriteDescriptorSet
        {
            sType = VkPipeConst.StructWriteDescriptorSet, dstSet = _uboSet, dstBinding = 0, descriptorCount = 1,
            descriptorType = VkPipeConst.DescriptorUniformBufferDynamic, pBufferInfo = (nint)(&bufInfo)
        };
        LinuxVulkanInterop.vkUpdateDescriptorSets(_dev.DeviceHandle, 1, &write, 0, 0);

        _persistentTexPool = CreateDescriptorPool(VkPipeConst.DescriptorCombinedImageSampler, 2);
        ulong whiteSet = AllocateDescriptorSet(_persistentTexPool, _texSetLayout);
        var (stBuf, stMem) = _dev.CreateHostBufferRaw(4, VkConst.BufferUsageTransferSrcBit, out byte* stPtr);
        try
        {
            *(uint*)stPtr = 0xFFFFFFFFu;
            LinuxVulkanInterop.vkUnmapMemory(_dev.DeviceHandle, stMem);
            _dummyWhite = CreateSampledTexture(1, 1, _nearestSampler, whiteSet);
            _dev.BeginCommandBuffer();
            RecordTextureUpload(ref _dummyWhite, stBuf, 1, 1);
            _dev.EndSubmitAndWait();
        }
        finally
        {
            LinuxVulkanInterop.vkDestroyBuffer(_dev.DeviceHandle, stBuf, 0);
            LinuxVulkanInterop.vkFreeMemory(_dev.DeviceHandle, stMem, 0);
        }
    }

    private ulong CreateDescriptorPool(uint type, uint count)
    {
        var size = new VkDescriptorPoolSize { type = type, descriptorCount = count };
        var info = new VkDescriptorPoolCreateInfo { sType = VkPipeConst.StructDescriptorPoolCreateInfo, maxSets = count, poolSizeCount = 1, pPoolSizes = (nint)(&size) };
        ulong pool = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateDescriptorPool(_dev.DeviceHandle, &info, 0, &pool), nameof(LinuxVulkanInterop.vkCreateDescriptorPool));
        return pool;
    }

    private ulong AllocateDescriptorSet(ulong pool, ulong layout)
    {
        var alloc = new VkDescriptorSetAllocateInfo { sType = VkPipeConst.StructDescriptorSetAllocateInfo, descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = (nint)(&layout) };
        ulong set = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkAllocateDescriptorSets(_dev.DeviceHandle, &alloc, &set), nameof(LinuxVulkanInterop.vkAllocateDescriptorSets));
        return set;
    }

    private void UpdateSamplerDescriptor(ulong set, ulong sampler, ulong view)
    {
        var imgInfo = new VkDescriptorImageInfo { sampler = sampler, imageView = view, imageLayout = VkConst.LayoutShaderReadOnlyOptimal };
        var write = new VkWriteDescriptorSet
        {
            sType = VkPipeConst.StructWriteDescriptorSet, dstSet = set, dstBinding = 0, descriptorCount = 1,
            descriptorType = VkPipeConst.DescriptorCombinedImageSampler, pImageInfo = (nint)(&imgInfo)
        };
        LinuxVulkanInterop.vkUpdateDescriptorSets(_dev.DeviceHandle, 1, &write, 0, 0);
    }

    private ulong CreateImageView(ulong image)
    {
        var info = new VkImageViewCreateInfo
        {
            sType = VkPipeConst.StructImageViewCreateInfo, image = image, viewType = VkPipeConst.ImageViewType2D,
            format = VkConst.FormatR8G8B8A8Unorm, subresourceRange = LinuxVulkanDevice.ColorRange()
        };
        ulong view = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateImageView(_dev.DeviceHandle, &info, 0, &view), nameof(LinuxVulkanInterop.vkCreateImageView));
        return view;
    }

    private void CreateFramebufferAttachments()
    {
        _imageView = CreateImageView(_dev.ColorImageHandle);
        ulong view = _imageView;
        var info = new VkFramebufferCreateInfo
        {
            sType = VkPipeConst.StructFramebufferCreateInfo, renderPass = _renderPass, attachmentCount = 1,
            pAttachments = (nint)(&view), width = (uint)_dev.Width, height = (uint)_dev.Height, layers = 1
        };
        ulong fb = 0;
        LinuxVulkanDevice.Check(LinuxVulkanInterop.vkCreateFramebuffer(_dev.DeviceHandle, &info, 0, &fb), nameof(LinuxVulkanInterop.vkCreateFramebuffer));
        _framebuffer = fb;
    }

    private void DestroyFramebufferAttachments()
    {
        nint dev = _dev.DeviceHandle;
        if (_framebuffer != 0) { LinuxVulkanInterop.vkDestroyFramebuffer(dev, _framebuffer, 0); _framebuffer = 0; }
        if (_imageView != 0) { LinuxVulkanInterop.vkDestroyImageView(dev, _imageView, 0); _imageView = 0; }
    }

    private void DestroyTextureHandles(ulong image, ulong memory, ulong view)
    {
        nint dev = _dev.DeviceHandle;
        if (view != 0) LinuxVulkanInterop.vkDestroyImageView(dev, view, 0);
        if (image != 0) LinuxVulkanInterop.vkDestroyImage(dev, image, 0);
        if (memory != 0) LinuxVulkanInterop.vkFreeMemory(dev, memory, 0);
    }

    private void DestroyOverlayTexture()
    {
        DestroyTextureHandles(_overlay.Image, _overlay.Memory, _overlay.View);
        _overlay.Image = 0; _overlay.Memory = 0; _overlay.View = 0; _overlay.Layout = VkConst.LayoutUndefined; _overlay.Width = 0; _overlay.Height = 0;
    }

    private void DestroyOverlayStaging()
    {
        nint dev = _dev.DeviceHandle;
        if (_overlayStagingMapped != null) LinuxVulkanInterop.vkUnmapMemory(dev, _overlayStagingMemory);
        if (_overlayStagingBuffer != 0) LinuxVulkanInterop.vkDestroyBuffer(dev, _overlayStagingBuffer, 0);
        if (_overlayStagingMemory != 0) LinuxVulkanInterop.vkFreeMemory(dev, _overlayStagingMemory, 0);
        _overlayStagingBuffer = 0; _overlayStagingMemory = 0; _overlayStagingMapped = null; _overlayStagingSize = 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        nint dev = _dev.DeviceHandle;
        if (dev == 0) return;
        _ = LinuxVulkanInterop.vkDeviceWaitIdle(dev);
        CleanupFrameResources();
        DestroyFramebufferAttachments();
        DestroyOverlayTexture();
        DestroyOverlayStaging();
        DestroyTextureHandles(_dummyWhite.Image, _dummyWhite.Memory, _dummyWhite.View);
        if (_uboMapped != null) LinuxVulkanInterop.vkUnmapMemory(dev, _uboMemory);
        if (_uboBuffer != 0) LinuxVulkanInterop.vkDestroyBuffer(dev, _uboBuffer, 0);
        if (_uboMemory != 0) LinuxVulkanInterop.vkFreeMemory(dev, _uboMemory, 0);
        foreach (ulong pool in _frameTexPools) LinuxVulkanInterop.vkDestroyDescriptorPool(dev, pool, 0);
        _frameTexPools.Clear();
        if (_persistentTexPool != 0) LinuxVulkanInterop.vkDestroyDescriptorPool(dev, _persistentTexPool, 0);
        if (_uboPool != 0) LinuxVulkanInterop.vkDestroyDescriptorPool(dev, _uboPool, 0);
        if (_pipeline != 0) LinuxVulkanInterop.vkDestroyPipeline(dev, _pipeline, 0);
        if (_pipelineLayout != 0) LinuxVulkanInterop.vkDestroyPipelineLayout(dev, _pipelineLayout, 0);
        if (_fragModule != 0) LinuxVulkanInterop.vkDestroyShaderModule(dev, _fragModule, 0);
        if (_vertModule != 0) LinuxVulkanInterop.vkDestroyShaderModule(dev, _vertModule, 0);
        if (_texSetLayout != 0) LinuxVulkanInterop.vkDestroyDescriptorSetLayout(dev, _texSetLayout, 0);
        if (_uboSetLayout != 0) LinuxVulkanInterop.vkDestroyDescriptorSetLayout(dev, _uboSetLayout, 0);
        if (_nearestSampler != 0) LinuxVulkanInterop.vkDestroySampler(dev, _nearestSampler, 0);
        if (_linearSampler != 0) LinuxVulkanInterop.vkDestroySampler(dev, _linearSampler, 0);
        if (_renderPass != 0) LinuxVulkanInterop.vkDestroyRenderPass(dev, _renderPass, 0);
    }
}
