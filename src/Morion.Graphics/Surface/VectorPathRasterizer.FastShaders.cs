using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    internal static bool TryRasterizeAxisAlignedImagePattern(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath transformed,
        Paint paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (paint.Shader is not ImagePatternShader imgShader ||
            paint.MaskFilter is not null || paint.ImageFilter is not null ||
            paint.ColorFilter is not null || paint.Blender is not null ||
            paint.ColorF is not null ||
            (paint.ColorSpace is not null && paint.ColorSpace.Kind != ColorSpaceKind.Srgb) || clipMask is not null ||
            paint.Antialias ||
            paint.BlendMode is not (BlendMode.SrcOver or BlendMode.Src) ||
            transformed.FillType is not (PathFillType.Winding or PathFillType.EvenOdd) ||
            imgShader.Sampling.UseCubic ||
            !TryGetAxisAlignedRect(transformed, out RectF aaRect))
        {
            return false;
        }

        if (!imgShader.LocalMatrix.IsIdentity)
        {
            return TryRasterizeAffineImagePattern(buffer, bufW, bufH, transformed, paint, opacity, clipRect, clipMask);
        }

        RectF clipped = aaRect.Intersect(clipRect);
        if (clipped.IsEmpty) return true;

        int xStart = Math.Max(0, (int)MathF.Ceiling(clipped.Left - 0.5f));
        int xEnd = Math.Min(bufW, (int)MathF.Ceiling(clipped.Right - 0.5f));
        int yStart = Math.Max(0, (int)MathF.Ceiling(clipped.Top - 0.5f));
        int yEnd = Math.Min(bufH, (int)MathF.Ceiling(clipped.Bottom - 0.5f));
        int spanW = xEnd - xStart;
        if (spanW <= 0 || yStart >= yEnd) return true;

        RgbaImage img = imgShader.Image;
        int imgW = img.Width;
        int imgH = img.Height;
        if (imgW <= 0 || imgH <= 0) return true;

        byte[] srcPx = img.RgbaPixels;
        TileMode tileX = imgShader.TileX;
        TileMode tileY = imgShader.TileY;
        bool isSrcMode = paint.BlendMode == BlendMode.Src;
        bool opaqueCopy = opacity >= 0.999f && (!img.HasNonOpaqueAlpha || isSrcMode);

        // 快速路徑 1：不透明像素對齊 Repeat 平鋪（整段 Tile 列區塊複製，免去逐像素取樣與覆蓋率緩衝）
        if (opaqueCopy && tileX == TileMode.Repeat)
        {
            RasterizeOpaqueTiledRepeat(buffer, bufW, xStart, xEnd, yStart, yEnd, srcPx, imgW, imgH, tileY, isSrcMode);
            return true;
        }

        // 快速路徑 2：一般 1:1 像素對齊平鋪（支援所有 TileMode 與半透明混合）
        int opacityByte = Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);
        if (opacityByte == 0 && !isSrcMode) return true;

        int dstStride = bufW * 4;
        int srcStride = imgW * 4;
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(srcPx);

        for (int py = yStart; py < yEnd; py++)
        {
            if (!TryMapTileCoord(py, imgH, tileY, out int sy))
            {
                if (isSrcMode) buffer.AsSpan((py * dstStride) + (xStart << 2), spanW << 2).Clear();
                continue;
            }

            int dstRow = py * dstStride;
            int srcRow = sy * srcStride;
            for (int px = xStart; px < xEnd; px++)
            {
                int di = dstRow + (px << 2);
                if (!TryMapTileCoord(px, imgW, tileX, out int sx))
                {
                    if (isSrcMode)
                    {
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), 0u);
                    }
                    continue;
                }

                int si = srcRow + (sx << 2);
                if (opaqueCopy)
                {
                    uint pixel = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcBase, si));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), pixel);
                }
                else
                {
                    byte r = Unsafe.Add(ref srcBase, si);
                    byte g = Unsafe.Add(ref srcBase, si + 1);
                    byte b = Unsafe.Add(ref srcBase, si + 2);
                    byte a = Unsafe.Add(ref srcBase, si + 3);
                    if (opacityByte < 255)
                    {
                        int scaled = (a * opacityByte) + 128;
                        a = (byte)((scaled + (scaled >> 8)) >> 8);
                    }
                    if (isSrcMode)
                    {
                        Unsafe.Add(ref dstBase, di) = r;
                        Unsafe.Add(ref dstBase, di + 1) = g;
                        Unsafe.Add(ref dstBase, di + 2) = b;
                        Unsafe.Add(ref dstBase, di + 3) = a;
                    }
                    else if (a == 255)
                    {
                        Unsafe.Add(ref dstBase, di) = r;
                        Unsafe.Add(ref dstBase, di + 1) = g;
                        Unsafe.Add(ref dstBase, di + 2) = b;
                        Unsafe.Add(ref dstBase, di + 3) = 255;
                    }
                    else if (a > 0)
                    {
                        SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(r, g, b, a));
                    }
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeOpaqueTiledRepeat(
        byte[] buffer,
        int bufW,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        byte[] srcPx,
        int imgW,
        int imgH,
        TileMode tileY,
        bool isSrcMode)
    {
        int spanW = xEnd - xStart;
        int dstStride = bufW * 4;
        int srcStride = imgW * 4;
        int firstSx = ((xStart % imgW) + imgW) % imgW;
        int leadPx = Math.Min(spanW, imgW - firstSx);
        int leadBytes = leadPx << 2;
        int firstSrcByteOff = firstSx << 2;

        for (int py = yStart; py < yEnd; py++)
        {
            int dstRowOff = (py * dstStride) + (xStart << 2);
            if (!TryMapTileCoord(py, imgH, tileY, out int sy))
            {
                if (isSrcMode) buffer.AsSpan(dstRowOff, spanW << 2).Clear();
                continue;
            }

            ReadOnlySpan<byte> srcRow = srcPx.AsSpan(sy * srcStride, srcStride);
            Span<byte> dstRow = buffer.AsSpan(dstRowOff, spanW << 2);

            srcRow.Slice(firstSrcByteOff, leadBytes).CopyTo(dstRow);
            int copiedBytes = leadBytes;
            int totalBytes = spanW << 2;

            while (copiedBytes + srcStride <= totalBytes)
            {
                srcRow.CopyTo(dstRow.Slice(copiedBytes, srcStride));
                copiedBytes += srcStride;
            }

            int remBytes = totalBytes - copiedBytes;
            if (remBytes > 0)
            {
                srcRow.Slice(0, remBytes).CopyTo(dstRow.Slice(copiedBytes, remBytes));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMapTileCoord(int coord, int size, TileMode mode, out int mapped)
    {
        switch (mode)
        {
            case TileMode.Repeat:
            {
                int m = coord % size;
                mapped = m < 0 ? m + size : m;
                return true;
            }
            case TileMode.Clamp:
                mapped = coord < 0 ? 0 : (coord >= size ? size - 1 : coord);
                return true;
            case TileMode.Mirror:
            {
                int period = size * 2;
                int m = coord % period;
                if (m < 0) m += period;
                mapped = m < size ? m : (period - 1 - m);
                return true;
            }
            case TileMode.Decal:
                if ((uint)coord >= (uint)size)
                {
                    mapped = 0;
                    return false;
                }
                mapped = coord;
                return true;
            default:
                mapped = 0;
                return false;
        }
    }

    private static bool TryGetAxisAlignedRect(VectorPath path, out RectF rect)
    {
        rect = default;
        if (path.VerbCount != 5 || path.PointCount != 4) return false;
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        if (verbs[0] != PathVerb.MoveTo || verbs[1] != PathVerb.LineTo ||
            verbs[2] != PathVerb.LineTo || verbs[3] != PathVerb.LineTo ||
            verbs[4] != PathVerb.Close)
        {
            return false;
        }

        ReadOnlySpan<PointF> pts = path.PointsSpan;
        PointF p0 = pts[0], p1 = pts[1], p2 = pts[2], p3 = pts[3];
        const float eps = 1e-4f;
        bool horizFirst = MathF.Abs(p0.Y - p1.Y) <= eps && MathF.Abs(p1.X - p2.X) <= eps &&
                          MathF.Abs(p2.Y - p3.Y) <= eps && MathF.Abs(p3.X - p0.X) <= eps;
        bool vertFirst = MathF.Abs(p0.X - p1.X) <= eps && MathF.Abs(p1.Y - p2.Y) <= eps &&
                         MathF.Abs(p2.X - p3.X) <= eps && MathF.Abs(p3.Y - p0.Y) <= eps;
        if (!horizFirst && !vertFirst) return false;

        float minX = MathF.Min(p0.X, p2.X);
        float maxX = MathF.Max(p0.X, p2.X);
        float minY = MathF.Min(p0.Y, p2.Y);
        float maxY = MathF.Max(p0.Y, p2.Y);
        if (maxX <= minX || maxY <= minY) return false;

        rect = new RectF(minX, minY, maxX - minX, maxY - minY);
        return true;
    }

    private static void RasterizeAxisAlignedRectFast(
        byte[] buffer,
        int bufW,
        int bufH,
        RectF rect,
        Paint paint,
        float opacity,
        RectF clipRect)
    {
        RectF clipped = rect.Intersect(clipRect);
        if (clipped.IsEmpty) return;

        int yStart = Math.Max(0, (int)MathF.Ceiling(clipped.Top - 0.5f));
        int yEnd = Math.Min(bufH, (int)MathF.Ceiling(clipped.Bottom - 0.5f));
        if (yStart >= yEnd) return;

        float xLeftF = MathF.Max(0f, clipped.Left);
        float xRightF = MathF.Min(bufW, clipped.Right);
        if (xRightF <= xLeftF) return;

        int px0 = Math.Clamp((int)MathF.Floor(xLeftF), 0, bufW - 1);
        int px1 = Math.Clamp((int)MathF.Floor(xRightF - 1e-5f), 0, bufW - 1);
        float leftCov = px0 == px1 ? (xRightF - xLeftF) : ((px0 + 1f) - xLeftF);
        float rightCov = px0 == px1 ? 0f : (xRightF - px1);

        int fullStart = leftCov >= 0.998f ? px0 : px0 + 1;
        int fullEnd = px0 == px1 ? fullStart : (rightCov >= 0.998f ? px1 + 1 : px1);
        bool hasLeftEdge = leftCov > 0.002f && leftCov < 0.998f;
        bool hasRightEdge = px1 > px0 && rightCov > 0.002f && rightCov < 0.998f;

        Color solidColor = opacity >= 0.999f ? paint.Color : paint.Color.ScaleAlpha(opacity);
        Color leftColor = hasLeftEdge ? paint.Color.ScaleAlpha(leftCov * opacity) : default;
        Color rightColor = hasRightEdge ? paint.Color.ScaleAlpha(rightCov * opacity) : default;
        BlendMode mode = paint.BlendMode;
        int rowStride = bufW * 4;

        if (fullEnd > fullStart)
        {
            PixelBlender.BlendSolidRectRows(buffer, bufW, fullStart, fullEnd, yStart, yEnd, solidColor, mode);
        }
        if (hasLeftEdge || hasRightEdge)
        {
            for (int py = yStart; py < yEnd; py++)
            {
                int rowOff = py * rowStride;
                if (hasLeftEdge)
                {
                    PixelBlender.BlendRgba8888(buffer, rowOff + (px0 << 2), leftColor, mode);
                }
                if (hasRightEdge)
                {
                    PixelBlender.BlendRgba8888(buffer, rowOff + (px1 << 2), rightColor, mode);
                }
            }
        }
    }
}
