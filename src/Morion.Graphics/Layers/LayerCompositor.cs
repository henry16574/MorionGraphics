using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Layers;

/// <summary>非破壞多圖層文件合成引擎（支援剪裁遮罩鏈、PassThrough/Isolated 群組、點陣/向量遮罩、調整圖層、圖層樣式、髒矩形局部合成與零 GC 池化輸出）。</summary>
public static partial class LayerCompositor
{
    public static RgbaImage Composite(LayeredDocument document, RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        RectI full = new(0, 0, document.Width, document.Height);
        RectI roi = dirtyRect.HasValue ? dirtyRect.Value.Intersect(full) : full;
        byte[] result = CompositeNodes(document.Root.Children, document.Width, document.Height, document.BackgroundColor, roi);
        return new RgbaImage(document.Width, document.Height, result, RgbaImage.HasAnyNonOpaqueAlpha(result, document.Width, document.Height));
    }

    /// <summary>將多圖層文件直接合成至呼叫端提供的 RGBA8 緩衝區（穩態零 GC 配置）。</summary>
    public static void CompositeInto(
        LayeredDocument document,
        byte[] destinationRgba,
        out bool hasNonOpaqueAlpha,
        RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(destinationRgba);
        int len = checked(document.Width * document.Height * 4);
        if (destinationRgba.Length < len)
            throw new ArgumentException($"Destination buffer ({destinationRgba.Length}) is smaller than required ({len}).", nameof(destinationRgba));

        RectI full = new(0, 0, document.Width, document.Height);
        RectI roi = dirtyRect.HasValue ? dirtyRect.Value.Intersect(full) : full;
        CompositeNodesInto(destinationRgba, document.Root.Children, document.Width, document.Height, document.BackgroundColor, roi);
        hasNonOpaqueAlpha = RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba.AsSpan(0, len), document.Width, document.Height);
    }

    /// <summary>將多圖層文件直接合成至呼叫端提供的 RGBA8 Span（透過池化中介緩衝區維持穩態零 GC 配置）。</summary>
    public static void CompositeInto(
        LayeredDocument document,
        Span<byte> destinationRgba,
        out bool hasNonOpaqueAlpha,
        RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        int len = checked(document.Width * document.Height * 4);
        if (destinationRgba.Length < len)
            throw new ArgumentException($"Destination span ({destinationRgba.Length}) is smaller than required ({len}).", nameof(destinationRgba));

        RectI full = new(0, 0, document.Width, document.Height);
        RectI roi = dirtyRect.HasValue ? dirtyRect.Value.Intersect(full) : full;
        using RentedBuffer dst = RentedBuffer.Rent(len);
        CompositeNodesInto(dst.Array, document.Root.Children, document.Width, document.Height, document.BackgroundColor, roi);
        dst.Array.AsSpan(0, len).CopyTo(destinationRgba);
        hasNonOpaqueAlpha = RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba.Slice(0, len), document.Width, document.Height);
    }

    public static void RenderTo(LayeredDocument document, GraphicsSurface surface, RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(surface);
        surface.Draw(canvas => RenderTo(document, ref canvas, dirtyRect));
    }

    public static void RenderTo(LayeredDocument document, ref FrameCanvas canvas, RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        RgbaImage image = Composite(document, dirtyRect);
        if (dirtyRect.HasValue)
        {
            RectI roi = dirtyRect.Value.Intersect(new RectI(0, 0, document.Width, document.Height));
            if (roi.IsEmpty) return;
            RectF rf = roi.ToRectF();
            canvas.DrawImage(image, rf, rf);
        }
        else
        {
            canvas.DrawImage(image, new RectF(0f, 0f, document.Width, document.Height));
        }
    }

    internal static byte[] CompositeNodes(
        IReadOnlyList<LayerNode> nodes,
        int width,
        int height,
        Color backgroundColor,
        RectI roi)
    {
        int len = checked(width * height * 4);
        byte[] dst = new byte[len];
        CompositeNodesInto(dst, nodes, width, height, backgroundColor, roi, assumeZeroed: true);
        return dst;
    }

    internal static void CompositeNodesInto(
        byte[] dst,
        IReadOnlyList<LayerNode> nodes,
        int width,
        int height,
        Color backgroundColor,
        RectI roi,
        bool assumeZeroed = false)
    {
        int len = checked(width * height * 4);
        bool fullRoi = roi.Left == 0 && roi.Top == 0 && roi.Right == width && roi.Bottom == height;
        if (backgroundColor.A == 255 && fullRoi)
        {
            FillSolidFast(dst, width, roi, backgroundColor);
        }
        else if (fullRoi)
        {
            if (!assumeZeroed) Array.Clear(dst, 0, len);
            if (backgroundColor.A > 0 && !roi.IsEmpty)
            {
                FillSolidFast(dst, width, roi, backgroundColor);
            }
        }
        else if (!roi.IsEmpty)
        {
            // 僅重繪髒矩形 roi 內部，嚴禁清除 roi 以外既有像素
            for (int y = roi.Top; y < roi.Bottom; y++)
            {
                Array.Clear(dst, ((y * width) + roi.Left) * 4, roi.Width * 4);
            }
            if (backgroundColor.A > 0)
            {
                FillSolidFast(dst, width, roi, backgroundColor);
            }
        }

        if (roi.IsEmpty || nodes.Count == 0) return;

        CompositeNodesIntoExisting(dst, nodes, width, height, roi);
    }

    private static void CompositeGroup(byte[] dst, int width, int height, GroupLayer group, RectI roi)
    {
        if (group.Children.Count == 0) return;
        int len = checked(width * height * 4);
        AcquireMask(group.Mask, width, height, out byte[]? groupMask, out int maskStride, out int maskOff, out RentedBuffer ownedMask);
        using RentedBuffer _maskGuard = ownedMask;

        bool hasGroupModifiers =
            groupMask is not null ||
            group.Opacity < 0.9999f ||
            group.BlendMode != BlendMode.SrcOver ||
            group.CustomBlender is not null ||
            (group.Effects?.HasAnyActiveEffect ?? false) ||
            group.ColorFilter is not null ||
            group.ImageFilter is not null ||
            group.FillOpacity < 0.9999f;

        if (group.GroupBlendMode == GroupBlendMode.PassThrough &&
            group.BlendMode == BlendMode.SrcOver &&
            group.CustomBlender is null &&
            group.Transform.IsIdentity)
        {
            if (!hasGroupModifiers)
            {
                CompositeNodesIntoExisting(dst, group.Children, width, height, roi);
                return;
            }

            using RentedBuffer working = RentedBuffer.Rent(len);
            Buffer.BlockCopy(dst, 0, working.Array, 0, len);
            CompositeNodesIntoExisting(working.Array, group.Children, width, height, roi);
            if (group.Effects is { HasAnyActiveEffect: true } || group.FillOpacity < 0.9999f)
            {
                working.ReplaceWithOwned(LayerEffectsRenderer.Apply(working.Array, width, height, group.Effects, group.FillOpacity), len);
            }
            if (group.ColorFilter is not null) ApplyColorFilter(working.Array, width, roi, group.ColorFilter);
            if (group.ImageFilter is not null) working.ReplaceWithOwned(ApplyImageFilter(working.Array, width, height, group.ImageFilter), len);
            LerpGroupResult(dst, working.Array, width, roi, group.Opacity, groupMask, maskStride, maskOff);
            return;
        }

        bool needsFullSource =
            !group.Transform.IsIdentity ||
            (group.Effects?.HasAnyActiveEffect ?? false) ||
            group.ImageFilter is not null;
        RectI childRoi = needsFullSource ? new RectI(0, 0, width, height) : roi;
        using RentedBuffer isolated = RentedBuffer.Rent(len);
        CompositeNodesInto(isolated.Array, group.Children, width, height, Color.Transparent, childRoi);
        if (!group.Transform.IsIdentity)
        {
            using var surf = GraphicsSurface.CreateSoftware(width, height);
            var grpImg = new RgbaImage(width, height, isolated.Array.AsSpan(0, len).ToArray(), true);
            surf.Draw(canvas =>
            {
                canvas.Clear(Color.Transparent);
                using FrameCanvas.TransformScope _ = canvas.Transform(group.Transform);
                canvas.DrawImage(grpImg, new RectF(0f, 0f, width, height));
            });
            isolated.ReplaceWithOwned(surf.Snapshot().RgbaPixels, len);
        }
        if (group.Effects is { HasAnyActiveEffect: true } || group.FillOpacity < 0.9999f)
        {
            isolated.ReplaceWithOwned(LayerEffectsRenderer.Apply(isolated.Array, width, height, group.Effects, group.FillOpacity), len);
        }
        if (group.ColorFilter is not null) ApplyColorFilter(isolated.Array, width, group.ImageFilter is not null ? childRoi : roi, group.ColorFilter);
        if (group.ImageFilter is not null) isolated.ReplaceWithOwned(ApplyImageFilter(isolated.Array, width, height, group.ImageFilter), len);
        BlendBuffersFast(dst, isolated.Array, width, roi, group.Opacity, group.BlendMode, group.CustomBlender, groupMask, maskStride, maskOff, clipToDstAlpha: false);
    }

    private static void CompositeNodesIntoExisting(byte[] existingDst, IReadOnlyList<LayerNode> nodes, int width, int height, RectI roi)
    {
        int len = checked(width * height * 4);
        int i = 0;
        while (i < nodes.Count)
        {
            LayerNode node = nodes[i];
            if (node.ClipToBelow)
            {
                // 孤立或前層已隱藏的剪裁層不單獨繪製
                i++;
                continue;
            }

            int chainEnd = i + 1;
            while (chainEnd < nodes.Count && nodes[chainEnd].ClipToBelow) chainEnd++;
            bool hasClipChain = chainEnd > i + 1;

            if (!node.Visible || node.Opacity <= 0f)
            {
                i = chainEnd;
                continue;
            }

            if (node is AdjustmentLayer adjLayer)
            {
                ApplyAdjustmentToBuffer(existingDst, width, height, adjLayer, roi);
                i = chainEnd;
                continue;
            }

            if (node is GroupLayer subGroup && !hasClipChain)
            {
                CompositeGroup(existingDst, width, height, subGroup, roi);
                i = chainEnd;
                continue;
            }

            bool hasNodePostEffects = (node.Effects is { HasAnyActiveEffect: true }) || node.FillOpacity < 0.9999f;
            bool hasNodeFilters = node.ColorFilter is not null || node.ImageFilter is not null;

            // 零中介緩衝直混快速路徑：純色 FillLayer 無剪裁鏈、無樣式/濾鏡/變換
            if (node is FillLayer solidFill && solidFill.Shader is null && solidFill.Gradient is null &&
                solidFill.Transform.IsIdentity && !hasClipChain && !hasNodePostEffects && !hasNodeFilters)
            {
                AcquireMask(node.Mask, width, height, out byte[]? mBuf, out int mStride, out int mOff, out RentedBuffer mOwned);
                using RentedBuffer _mGuard = mOwned;
                BlendSolidColor(existingDst, width, roi, solidFill.SolidColor, node.Opacity, node.BlendMode, node.CustomBlender, mBuf, mStride, mOff, clipToDstAlpha: false);
                i = chainEnd;
                continue;
            }

            // 零複製借用快速路徑：尺寸/偏移完全吻合之 RasterLayer，且無後續覆寫該層緩衝之操作
            bool canBorrowRaster = !hasClipChain && !hasNodePostEffects && !hasNodeFilters
                && node is RasterLayer rNode
                && rNode.Transform.IsIdentity && rNode.Offset.X == 0 && rNode.Offset.Y == 0
                && rNode.Width == width && rNode.Height == height;

            using RentedBuffer layerBuf = canBorrowRaster
                ? RentedBuffer.Borrow(((RasterLayer)node).Pixels, len)
                : RenderSingleNodeBufferPooled(node, width, height, roi);

            if (hasNodePostEffects)
            {
                layerBuf.ReplaceWithOwned(LayerEffectsRenderer.Apply(layerBuf.Array, width, height, node.Effects, node.FillOpacity), len);
            }

            if (hasClipChain)
            {
                for (int j = i + 1; j < chainEnd; j++)
                {
                    LayerNode clipped = nodes[j];
                    if (clipped.Visible && clipped.Opacity > 0f)
                        ApplyClippedChild(layerBuf.Array, width, height, clipped, roi);
                }
            }

            if (node.ColorFilter is not null) ApplyColorFilter(layerBuf.Array, width, roi, node.ColorFilter);
            if (node.ImageFilter is not null) layerBuf.ReplaceWithOwned(ApplyImageFilter(layerBuf.Array, width, height, node.ImageFilter), len);

            AcquireMask(node.Mask, width, height, out byte[]? baseMask, out int maskStride, out int maskOff, out RentedBuffer ownedMask);
            using RentedBuffer _maskGuard = ownedMask;
            BlendBuffersFast(existingDst, layerBuf.Array, width, roi, node.Opacity, node.BlendMode, node.CustomBlender, baseMask, maskStride, maskOff, clipToDstAlpha: false);
            i = chainEnd;
        }
    }

    private static void ApplyClippedChild(byte[] baseBuf, int width, int height, LayerNode clipped, RectI roi)
    {
        if (clipped is AdjustmentLayer adj)
        {
            ApplyAdjustmentToBuffer(baseBuf, width, height, adj, roi);
            return;
        }

        bool hasPostEffects = (clipped.Effects is { HasAnyActiveEffect: true }) || clipped.FillOpacity < 0.9999f;
        bool hasFilters = clipped.ColorFilter is not null || clipped.ImageFilter is not null;

        AcquireMask(clipped.Mask, width, height, out byte[]? mask, out int maskStride, out int maskOff, out RentedBuffer ownedMask);
        using RentedBuffer _maskGuard = ownedMask;

        // 零中介緩衝直混快速路徑：純色剪裁層無樣式/濾鏡/變換
        if (clipped is FillLayer solidFill && solidFill.Shader is null && solidFill.Gradient is null &&
            solidFill.Transform.IsIdentity && !hasPostEffects && !hasFilters)
        {
            BlendSolidColor(baseBuf, width, roi, solidFill.SolidColor, clipped.Opacity, clipped.BlendMode, clipped.CustomBlender, mask, maskStride, maskOff, clipToDstAlpha: true);
            return;
        }

        int len = checked(width * height * 4);
        bool canBorrowRaster = !hasPostEffects && !hasFilters
            && clipped is RasterLayer rNode
            && rNode.Transform.IsIdentity && rNode.Offset.X == 0 && rNode.Offset.Y == 0
            && rNode.Width == width && rNode.Height == height;

        using RentedBuffer clipSrc = canBorrowRaster
            ? RentedBuffer.Borrow(((RasterLayer)clipped).Pixels, len)
            : RenderSingleNodeBufferPooled(clipped, width, height, roi);

        if (hasPostEffects)
        {
            clipSrc.ReplaceWithOwned(LayerEffectsRenderer.Apply(clipSrc.Array, width, height, clipped.Effects, clipped.FillOpacity), len);
        }
        if (clipped.ColorFilter is not null) ApplyColorFilter(clipSrc.Array, width, roi, clipped.ColorFilter);
        if (clipped.ImageFilter is not null) clipSrc.ReplaceWithOwned(ApplyImageFilter(clipSrc.Array, width, height, clipped.ImageFilter), len);
        BlendBuffersFast(baseBuf, clipSrc.Array, width, roi, clipped.Opacity, clipped.BlendMode, clipped.CustomBlender, mask, maskStride, maskOff, clipToDstAlpha: true);
    }

    private static RentedBuffer RenderSingleNodeBufferPooled(LayerNode node, int width, int height, RectI roi)
    {
        int len = checked(width * height * 4);
        switch (node)
        {
            case RasterLayer raster:
                return RenderRasterNodePooled(raster, width, height, len);
            case VectorLayer vector:
                return RentedBuffer.Adopt(RenderVectorNode(vector, width, height), len);
            case TextLayer text:
                return RentedBuffer.Adopt(RenderTextNode(text, width, height), len);
            case FillLayer fill:
                return RenderFillNodePooled(fill, width, height, roi, len);
            case GroupLayer group:
            {
                RentedBuffer buf = RentedBuffer.Rent(len);
                CompositeNodesInto(buf.Array, group.Children, width, height, Color.Transparent, roi);
                return buf;
            }
            default:
                return RentedBuffer.RentCleared(len);
        }
    }

    private static RentedBuffer RenderRasterNodePooled(RasterLayer raster, int width, int height, int len)
    {
        if (raster.Transform.IsIdentity && raster.Offset.X == 0 && raster.Offset.Y == 0 &&
            raster.Width == width && raster.Height == height)
        {
            RentedBuffer copy = RentedBuffer.Rent(len);
            Buffer.BlockCopy(raster.Pixels, 0, copy.Array, 0, len);
            return copy;
        }

        if (raster.Transform.IsIdentity)
        {
            RentedBuffer dst = RentedBuffer.RentCleared(len);
            int ox = raster.Offset.X, oy = raster.Offset.Y;
            int srcX0 = Math.Max(0, -ox);
            int srcY0 = Math.Max(0, -oy);
            int dstX0 = Math.Max(0, ox);
            int dstY0 = Math.Max(0, oy);
            int copyW = Math.Min(raster.Width - srcX0, width - dstX0);
            int copyH = Math.Min(raster.Height - srcY0, height - dstY0);
            for (int row = 0; row < copyH; row++)
            {
                Buffer.BlockCopy(
                    raster.Pixels, (((srcY0 + row) * raster.Width) + srcX0) * 4,
                    dst.Array, (((dstY0 + row) * width) + dstX0) * 4,
                    copyW * 4);
            }
            return dst;
        }

        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            using FrameCanvas.TransformScope _ = canvas.Transform(raster.Transform);
            canvas.DrawImage(raster.ToRgbaImage(), new RectF(raster.Offset.X, raster.Offset.Y, raster.Width, raster.Height));
        });
        return RentedBuffer.Adopt(surface.Snapshot().RgbaPixels, len);
    }

    private static byte[] RenderVectorNode(VectorLayer vector, int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            if (vector.Picture is null) return;
            if (!vector.Transform.IsIdentity)
            {
                using FrameCanvas.TransformScope _ = canvas.Transform(vector.Transform);
                canvas.DrawPicture(vector.Picture);
            }
            else
            {
                canvas.DrawPicture(vector.Picture);
            }
        });
        return surface.Snapshot().RgbaPixels;
    }

    private static byte[] RenderTextNode(TextLayer text, int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            if (string.IsNullOrEmpty(text.Text)) return;
            if (!text.Transform.IsIdentity)
            {
                using FrameCanvas.TransformScope _ = canvas.Transform(text.Transform);
                canvas.DrawText(text.Text, text.Bounds, text.Style);
            }
            else
            {
                canvas.DrawText(text.Text, text.Bounds, text.Style);
            }
        });
        return surface.Snapshot().RgbaPixels;
    }

    private static RentedBuffer RenderFillNodePooled(FillLayer fill, int width, int height, RectI roi, int len)
    {
        if (fill.Shader is null && fill.Gradient is null && fill.Transform.IsIdentity)
        {
            RentedBuffer buf = RentedBuffer.RentCleared(len);
            FillSolidFast(buf.Array, width, roi, fill.SolidColor);
            return buf;
        }

        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            if (!fill.Transform.IsIdentity)
            {
                using FrameCanvas.TransformScope _ = canvas.Transform(fill.Transform);
                DrawFillContent(ref canvas, fill, width, height);
            }
            else
            {
                DrawFillContent(ref canvas, fill, width, height);
            }
        });
        return RentedBuffer.Adopt(surface.Snapshot().RgbaPixels, len);
    }

    private static void DrawFillContent(ref FrameCanvas canvas, FillLayer fill, int width, int height)
    {
        var full = new RectF(0f, 0f, width, height);
        if (fill.Shader is not null)
        {
            var vp = new VectorPath();
            vp.AddRect(full);
            canvas.DrawPath(vp, new Paint { Shader = fill.Shader, Antialias = false });
        }
        else if (fill.Gradient is { Stops.Length: > 0 } grad)
        {
            canvas.FillLinearGradient(full, grad.AngleDegrees, 0f, grad.Stops);
        }
        else
        {
            canvas.FillRect(full, fill.SolidColor);
        }
    }

    private static void ApplyAdjustmentToBuffer(byte[] target, int width, int height, AdjustmentLayer adj, RectI roi)
    {
        AcquireMask(adj.Mask, width, height, out byte[]? mask, out int maskStride, out int maskOff, out RentedBuffer ownedMask);
        using RentedBuffer _maskGuard = ownedMask;
        if (adj.BlendMode == BlendMode.SrcOver && adj.CustomBlender is null && adj.FillOpacity >= 0.9999f)
        {
            LayerAdjustmentEvaluator.ApplyCore(target, width, height, adj.Adjustment, adj.Opacity, mask, maskStride, maskOff, roi);
            return;
        }

        int len = checked(width * height * 4);
        using RentedBuffer adjusted = RentedBuffer.Rent(len);
        Buffer.BlockCopy(target, 0, adjusted.Array, 0, len);
        LayerAdjustmentEvaluator.ApplyCore(adjusted.Array, width, height, adj.Adjustment, opacity: 1f, maskCoverage: null, maskStride: 1, maskChannelOffset: 0, roi);
        float effOpacity = Math.Clamp(adj.Opacity, 0f, 1f) * Math.Clamp(adj.FillOpacity, 0f, 1f);
        BlendBuffersFast(target, adjusted.Array, width, roi, effOpacity, adj.BlendMode, adj.CustomBlender, mask, maskStride, maskOff, clipToDstAlpha: false);
    }

    private static void AcquireMask(
        LayerMask? mask,
        int width,
        int height,
        out byte[]? maskBuf,
        out int maskStride,
        out int maskChannelOffset,
        out RentedBuffer ownedMask)
    {
        if (mask is null || !mask.Enabled || (mask.RasterMask is null && mask.VectorMask is null))
        {
            maskBuf = null;
            maskStride = 1;
            maskChannelOffset = 0;
            ownedMask = default;
            return;
        }

        // 零複製快速路徑：與文件同尺寸、無偏移/羽化/反轉、Density=1 之 Alpha 点陣遮罩直接讀原始 Alpha 通道
        if (mask.RasterMask is { } rm &&
            mask.VectorMask is null &&
            mask.Mode == LayerMaskMode.Alpha &&
            mask.Offset.X == 0 && mask.Offset.Y == 0 &&
            rm.Width == width && rm.Height == height &&
            mask.FeatherRadius <= 0f &&
            !mask.Inverted &&
            Math.Clamp(mask.Density, 0f, 1f) >= 0.9999f)
        {
            maskBuf = rm.RgbaPixels;
            maskStride = 4;
            maskChannelOffset = 3;
            ownedMask = default;
            return;
        }

        int count = checked(width * height);
        ownedMask = RentedBuffer.Rent(count);
        EvaluateMaskInto(mask, width, height, ownedMask.Array);
        maskBuf = ownedMask.Array;
        maskStride = 1;
        maskChannelOffset = 0;
    }

    internal static byte[]? EvaluateMask(LayerMask? mask, int width, int height)
    {
        if (mask is null || !mask.Enabled || (mask.RasterMask is null && mask.VectorMask is null))
            return null;

        int count = checked(width * height);
        byte[] cov = new byte[count];
        EvaluateMaskInto(mask, width, height, cov);
        return cov;
    }

    private static void EvaluateMaskInto(LayerMask mask, int width, int height, byte[] cov)
    {
        int count = checked(width * height);
        bool hasRaster = mask.RasterMask is not null;
        bool hasVector = mask.VectorMask is not null;

        if (hasRaster)
        {
            Array.Clear(cov, 0, count);
            RgbaImage rm = mask.RasterMask!;
            byte[] rbuf = rm.RgbaPixels;
            int ox = mask.Offset.X, oy = mask.Offset.Y;
            for (int y = 0; y < height; y++)
            {
                int sy = y - oy;
                if ((uint)sy >= (uint)rm.Height) continue;
                int sRow = sy * rm.Width;
                int dRow = y * width;
                for (int x = 0; x < width; x++)
                {
                    int sx = x - ox;
                    if ((uint)sx >= (uint)rm.Width) continue;
                    int bi = (sRow + sx) * 4;
                    if (mask.Mode == LayerMaskMode.Alpha)
                    {
                        cov[dRow + x] = rbuf[bi + 3];
                    }
                    else
                    {
                        float luma = ((0.2126f * rbuf[bi]) + (0.7152f * rbuf[bi + 1]) + (0.0722f * rbuf[bi + 2])) * (rbuf[bi + 3] / 255f);
                        cov[dRow + x] = (byte)Math.Clamp(MathF.Round(luma), 0f, 255f);
                    }
                }
            }
        }
        else
        {
            cov.AsSpan(0, count).Fill(255);
        }

        if (hasVector)
        {
            using var surface = GraphicsSurface.CreateSoftware(width, height);
            surface.Draw(canvas =>
            {
                canvas.Clear(Color.Transparent);
                using FrameCanvas.TransformScope _ = canvas.Translate(mask.Offset.X, mask.Offset.Y);
                canvas.DrawPath(mask.VectorMask!, new Paint { Color = Color.White, Antialias = true });
            });
            byte[] vbuf = surface.Snapshot().RgbaPixels;
            for (int i = 0; i < count; i++)
            {
                cov[i] = (byte)Div255(cov[i] * vbuf[(i * 4) + 3]);
            }
        }

        if (mask.FeatherRadius > 0f)
        {
            using RentedBuffer tmpRgba = RentedBuffer.RentCleared(count * 4);
            for (int i = 0; i < count; i++) tmpRgba.Array[(i * 4) + 3] = cov[i];
            RgbaImage blurred = ImageFilter.CreateBlur(mask.FeatherRadius, mask.FeatherRadius).Process(new RgbaImage(width, height, tmpRgba.Array, true));
            for (int i = 0; i < count; i++) cov[i] = blurred.RgbaPixels[(i * 4) + 3];
        }

        float density = Math.Clamp(mask.Density, 0f, 1f);
        if (mask.Inverted || density < 0.9999f)
        {
            for (int i = 0; i < count; i++)
            {
                float v = cov[i] / 255f;
                if (mask.Inverted) v = 1f - v;
                // Photoshop 密度語意：density=0 代表遮罩完全失效 (1.0)，density=1 代表完全生效
                float eff = 1f - ((1f - v) * density);
                cov[i] = (byte)Math.Clamp(MathF.Round(eff * 255f), 0f, 255f);
            }
        }
    }

    private static void LerpGroupResult(byte[] original, byte[] working, int width, RectI roi, float opacity, byte[]? mask, int maskStride, int maskOff)
    {
        int op255 = (int)Math.Clamp(MathF.Round(Math.Clamp(opacity, 0f, 1f) * 255f), 0f, 255f);
        if (op255 <= 0) return;
        ref byte origRef = ref MemoryMarshal.GetArrayDataReference(original);
        ref byte workRef = ref MemoryMarshal.GetArrayDataReference(working);

        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                int w = mask is not null ? Div255(op255 * mask[(pxIdx * maskStride) + maskOff]) : op255;
                if (w <= 0) continue;
                int bi = pxIdx * 4;
                int inv = 255 - w;
                int oa = Unsafe.Add(ref origRef, bi + 3);
                int wa = Unsafe.Add(ref workRef, bi + 3);
                int outA = Div255((oa * inv) + (wa * w));
                if (outA <= 0)
                {
                    Unsafe.Add(ref origRef, bi) = 0;
                    Unsafe.Add(ref origRef, bi + 1) = 0;
                    Unsafe.Add(ref origRef, bi + 2) = 0;
                    Unsafe.Add(ref origRef, bi + 3) = 0;
                    continue;
                }
                int denom = outA * 255;
                int half = denom >> 1;
                int ow = oa * inv;
                int ww = wa * w;
                Unsafe.Add(ref origRef, bi) = (byte)Math.Clamp(((Unsafe.Add(ref origRef, bi) * ow) + (Unsafe.Add(ref workRef, bi) * ww) + half) / denom, 0, 255);
                Unsafe.Add(ref origRef, bi + 1) = (byte)Math.Clamp(((Unsafe.Add(ref origRef, bi + 1) * ow) + (Unsafe.Add(ref workRef, bi + 1) * ww) + half) / denom, 0, 255);
                Unsafe.Add(ref origRef, bi + 2) = (byte)Math.Clamp(((Unsafe.Add(ref origRef, bi + 2) * ow) + (Unsafe.Add(ref workRef, bi + 2) * ww) + half) / denom, 0, 255);
                Unsafe.Add(ref origRef, bi + 3) = (byte)outA;
            }
        }
    }

    private static void ApplyColorFilter(byte[] buf, int width, RectI roi, ColorFilter filter)
    {
        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int bi = (row + x) * 4;
                if (buf[bi + 3] == 0) continue;
                ColorF res = filter.Apply(new ColorF(buf[bi] / 255f, buf[bi + 1] / 255f, buf[bi + 2] / 255f, buf[bi + 3] / 255f)).Clamp01();
                buf[bi] = (byte)Math.Clamp(MathF.Round(res.R * 255f), 0f, 255f);
                buf[bi + 1] = (byte)Math.Clamp(MathF.Round(res.G * 255f), 0f, 255f);
                buf[bi + 2] = (byte)Math.Clamp(MathF.Round(res.B * 255f), 0f, 255f);
                buf[bi + 3] = (byte)Math.Clamp(MathF.Round(res.A * 255f), 0f, 255f);
            }
        }
    }

    private static byte[] ApplyImageFilter(byte[] buf, int width, int height, ImageFilter filter)
    {
        RgbaImage res = filter.Process(new RgbaImage(width, height, buf, true));
        return res.RgbaPixels;
    }
}
