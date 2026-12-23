using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Clear(byte[] buffer, int width, int height, Color color)
    {
        uint packed = (uint)color.R | ((uint)color.G << 8) | ((uint)color.B << 16) | ((uint)color.A << 24);
        int pixelCount = Math.Min(width * height, buffer.Length >> 2);
        if (pixelCount <= 0) return;
        MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, pixelCount << 2)).Fill(packed);
    }

    public static void FillRoundRectShadow(
        byte[] buffer, int w, int h, RectF bounds, float radius,
        float offsetX, float offsetY, float blurRadius, float spread, Color shadowColor, float opacity, RectF clip, byte[]? clipMask)
    {
        if (opacity <= 0.001f || shadowColor.A == 0 || bounds.IsEmpty) return;
        RectF sh = new RectF(bounds.X + offsetX, bounds.Y + offsetY, bounds.Width, bounds.Height).Inflate(spread, spread);
        if (blurRadius <= 0.5f)
        {
            FillRoundRect(buffer, w, h, sh, MathF.Max(0f, radius + spread), shadowColor, shadowColor, opacity, clip, clipMask);
            return;
        }

        int pad = Math.Clamp((int)MathF.Ceiling(blurRadius * 2.5f), 2, 72);
        // 在套用 clip 之前先依陰影自身邊界加 pad 並模糊，避免裁切邊界被當成幾何外緣產生假陰影
        RectF fullClip = new RectF(0f, 0f, w, h).Intersect(clip);
        RectF visArea = sh.Inflate(pad, pad).Intersect(fullClip);
        int vx0 = Math.Max(0, (int)MathF.Floor(visArea.Left));
        int vy0 = Math.Max(0, (int)MathF.Floor(visArea.Top));
        int vx1 = Math.Min(w, (int)MathF.Ceiling(visArea.Right));
        int vy1 = Math.Min(h, (int)MathF.Ceiling(visArea.Bottom));
        if (vx1 <= vx0 || vy1 <= vy0) return;

        int x0 = Math.Max(vx0 - pad, (int)MathF.Floor(sh.Left - pad));
        int y0 = Math.Max(vy0 - pad, (int)MathF.Floor(sh.Top - pad));
        int x1 = Math.Min(vx1 + pad, (int)MathF.Ceiling(sh.Right + pad));
        int y1 = Math.Min(vy1 + pad, (int)MathF.Ceiling(sh.Bottom + pad));
        int rw = x1 - x0, rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        int areaLen = rw * rh;
        float[] alpha = ArrayPool<float>.Shared.Rent(areaLen);
        float r = Math.Clamp(MathF.Max(0f, radius + spread), 0f, MathF.Min(sh.Width, sh.Height) * 0.5f);
        float halfW = sh.Width * 0.5f, halfH = sh.Height * 0.5f;
        float cx = sh.MidX, cy = sh.MidY;

        try
        {
            for (int py = 0; py < rh; py++)
            {
                float dy = (y0 + py + 0.5f) - cy;
                int rowOff = py * rw;
                for (int px = 0; px < rw; px++)
                {
                    float d = SdfRoundRect((x0 + px + 0.5f) - cx, dy, halfW, halfH, r);
                    alpha[rowOff + px] = Math.Clamp(0.5f - d, 0f, 1f);
                }
            }

            float sigma = MathF.Max(0.5f, blurRadius * 0.5f);
            ImageFilter.GaussianBlurFloatChannel(alpha, rw, rh, sigma, sigma, Shaders.TileMode.Decal);

            int pyStart = Math.Max(0, vy0 - y0);
            int pyEnd = Math.Min(rh, vy1 - y0);
            int pxStart = Math.Max(0, vx0 - x0);
            int pxEnd = Math.Min(rw, vx1 - x0);
            for (int py = pyStart; py < pyEnd; py++)
            {
                int dstY = y0 + py;
                int rowOff = py * rw;
                int dstRow = dstY * w;
                for (int px = pxStart; px < pxEnd; px++)
                {
                    float a = alpha[rowOff + px];
                    if (a <= 0.002f) continue;
                    int dstX = x0 + px;
                    if (clipMask is not null) a *= clipMask[dstRow + dstX] / 255f;
                    Color c = shadowColor.ScaleAlpha(a * opacity);
                    if (c.A > 0) BlendPixel(buffer, (dstRow + dstX) * 4, c);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(alpha);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FillRoundRect(
        byte[] buffer, int w, int h, RectF bounds, float radius,
        Color fillTop, Color fillBottom, float opacity, RectF clip, byte[]? clipMask = null)
    {
        if (opacity <= 0.001f || bounds.IsEmpty) return;
        float maxR = MathF.Min(bounds.Width, bounds.Height) * 0.5f;
        float r = Math.Clamp(radius, 0f, maxR);
        float halfW = bounds.Width * 0.5f, halfH = bounds.Height * 0.5f;
        float cx = bounds.MidX, cy = bounds.MidY;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom + 1f)));
        if (x1 <= x0 || y1 <= y0) return;

        // 2D 軸對齊純色矩形解析覆蓋率快速路徑（完全免除逐像素 SdfRoundRect 與逐列常數廣播）
        if (r <= 0.001f && fillTop == fillBottom && clipMask is null)
        {
            FillAxisAlignedSolidRectFast(buffer, w, bounds, fillTop, opacity, x0, y0, x1, y1);
            return;
        }

        // 3-zone fast path: full-coverage horizontal interior uses Vector<uint> SIMD fill without SDF evaluation
        int solidX0 = x1;
        int solidX1 = x0;
        int flatY0 = y1;
        int flatY1 = y0;
        if (clipMask is null)
        {
            solidX0 = Math.Clamp((int)MathF.Ceiling(bounds.X + 0.5f), x0, x1);
            solidX1 = Math.Clamp((int)MathF.Floor(bounds.Right - 0.5f), solidX0, x1);
            flatY0 = Math.Clamp((int)MathF.Ceiling(bounds.Y + r + 0.5f), y0, y1);
            flatY1 = Math.Clamp((int)MathF.Floor(bounds.Bottom - r - 0.5f), flatY0, y1);
        }

        int cornerX0 = clipMask is null ? Math.Clamp((int)MathF.Ceiling(bounds.X + r + 0.5f), x0, x1) : x1;
        int cornerX1 = clipMask is null ? Math.Clamp((int)MathF.Floor(bounds.Right - r - 0.5f), cornerX0, x1) : x0;

        // 2D 扁平中段整塊快路（純色且無 clipMask）：常數外提至全矩形一次，邊緣改為 1D 解析覆蓋率免除 SdfRoundRect / Sqrt
        if (fillTop == fillBottom && clipMask is null && flatY1 > flatY0 && solidX1 > solidX0 && fillTop.A > 0)
        {
            Color solidClr = opacity >= 0.999f ? fillTop : fillTop.ScaleAlpha(opacity);
            if (solidClr.A > 0)
                BlendSolidRectRows(buffer, w, solidX0, solidX1, flatY0, flatY1, solidClr);

            int rowStrideBytes = w * 4;
            for (int px = x0; px < solidX0; px++)
            {
                float cov = Math.Clamp(0.5f - (MathF.Abs((px + 0.5f) - cx) - halfW), 0f, 1f);
                if (cov <= 0f) continue;
                Color blended = fillTop.ScaleAlpha(cov * opacity);
                if (blended.A == 0) continue;
                for (int py = flatY0; py < flatY1; py++)
                    BlendPixel(buffer, (py * rowStrideBytes) + (px * 4), blended);
            }
            for (int px = solidX1; px < x1; px++)
            {
                float cov = Math.Clamp(0.5f - (MathF.Abs((px + 0.5f) - cx) - halfW), 0f, 1f);
                if (cov <= 0f) continue;
                Color blended = fillTop.ScaleAlpha(cov * opacity);
                if (blended.A == 0) continue;
                for (int py = flatY0; py < flatY1; py++)
                    BlendPixel(buffer, (py * rowStrideBytes) + (px * 4), blended);
            }

            // 僅針對上下圓角帶執行逐列掃描
            for (int py = y0; py < flatY0; py++)
                FillRoundRectRow(buffer, w, py, x0, x1, cornerX0, cornerX1, bounds, cx, cy, halfW, halfH, r, fillTop, opacity, clipMask);
            for (int py = flatY1; py < y1; py++)
                FillRoundRectRow(buffer, w, py, x0, x1, cornerX0, cornerX1, bounds, cx, cy, halfW, halfH, r, fillTop, opacity, clipMask);
            return;
        }

        for (int py = y0; py < y1; py++)
        {
            float v = Math.Clamp((py + 0.5f - bounds.Y) / MathF.Max(1f, bounds.Height), 0f, 1f);
            Color rowClr = fillTop == fillBottom ? fillTop : Color.Lerp(fillTop, fillBottom, v);
            if (rowClr.A == 0) continue;

            int rowByteOffset = py * w * 4;
            if (clipMask is null && py >= flatY0 && py < flatY1 && solidX1 > solidX0)
            {
                Color solidRowClr = opacity >= 0.999f ? rowClr : rowClr.ScaleAlpha(opacity);
                for (int px = x0; px < solidX0; px++)
                {
                    float cov = Math.Clamp(0.5f - (MathF.Abs((px + 0.5f) - cx) - halfW), 0f, 1f);
                    if (cov > 0f)
                    {
                        Color blended = rowClr.ScaleAlpha(cov * opacity);
                        if (blended.A > 0) BlendPixel(buffer, rowByteOffset + (px * 4), blended);
                    }
                }
                if (solidRowClr.A > 0) BlendSolidSpan(buffer, rowByteOffset, solidX0, solidX1, solidRowClr);
                for (int px = solidX1; px < x1; px++)
                {
                    float cov = Math.Clamp(0.5f - (MathF.Abs((px + 0.5f) - cx) - halfW), 0f, 1f);
                    if (cov > 0f)
                    {
                        Color blended = rowClr.ScaleAlpha(cov * opacity);
                        if (blended.A > 0) BlendPixel(buffer, rowByteOffset + (px * 4), blended);
                    }
                }
                continue;
            }

            FillRoundRectRow(buffer, w, py, x0, x1, cornerX0, cornerX1, bounds, cx, cy, halfW, halfH, r, rowClr, opacity, clipMask);
        }
    }

    private static void FillRoundRectRow(
        byte[] buffer, int w, int py, int x0, int x1, int cornerX0, int cornerX1,
        RectF bounds, float cx, float cy, float halfW, float halfH, float r, Color rowClr, float opacity, byte[]? clipMask)
    {
        int rowByteOffset = py * w * 4;
        if (clipMask is null && cornerX1 > cornerX0 && py >= bounds.Y + 0.5f && py <= bounds.Bottom - 1f)
        {
            Color solidRowClr = opacity >= 0.999f ? rowClr : rowClr.ScaleAlpha(opacity);
            for (int px = x0; px < cornerX0; px++)
            {
                float d = SdfRoundRect((px + 0.5f) - cx, (py + 0.5f) - cy, halfW, halfH, r);
                float cov = Math.Clamp(0.5f - d, 0f, 1f);
                if (cov > 0f)
                {
                    Color blended = rowClr.ScaleAlpha(cov * opacity);
                    if (blended.A > 0) BlendPixel(buffer, rowByteOffset + (px * 4), blended);
                }
            }
            if (solidRowClr.A > 0) BlendSolidSpan(buffer, rowByteOffset, cornerX0, cornerX1, solidRowClr);
            for (int px = cornerX1; px < x1; px++)
            {
                float d = SdfRoundRect((px + 0.5f) - cx, (py + 0.5f) - cy, halfW, halfH, r);
                float cov = Math.Clamp(0.5f - d, 0f, 1f);
                if (cov > 0f)
                {
                    Color blended = rowClr.ScaleAlpha(cov * opacity);
                    if (blended.A > 0) BlendPixel(buffer, rowByteOffset + (px * 4), blended);
                }
            }
            return;
        }

        for (int px = x0; px < x1; px++)
        {
            float d = SdfRoundRect((px + 0.5f) - cx, (py + 0.5f) - cy, halfW, halfH, r);
            float cov = Math.Clamp(0.5f - d, 0f, 1f);
            if (cov <= 0f) continue;
            if (clipMask is not null) cov *= clipMask[(py * w) + px] / 255f;

            Color blended = rowClr.ScaleAlpha(cov * opacity);
            if (blended.A > 0) BlendPixel(buffer, rowByteOffset + (px * 4), blended);
        }
    }

    /// <summary>
    /// Analytic affine-transformed solid rounded-rect fill (handles rotation, scaling, skew, reflection).
    /// Clips each scanline against outer AABB and inner guaranteed-solid cross boxes, dispatching interior
    /// pixels directly to SIMD <see cref="BlendSolidSpan"/> and evaluating SDF only on the AA edge fringes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FillTransformedRoundRect(
        byte[] buffer, int w, int h, RectF bounds, float radius,
        in Transform2D xf, Color color, float opacity, RectF clip)
    {
        if (opacity <= 0.001f || color.A == 0 || bounds.IsEmpty) return;
        if (w <= 0 || h <= 0 || buffer.Length < checked(w * h * 4)) return;
        Color effective = opacity >= 0.999f ? color : color.ScaleAlpha(opacity);
        if (effective.A == 0) return;

        if (!xf.TryInvert(out Transform2D inv)) return;

        RectF mapped = xf.MapRect(bounds);
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, mapped.X - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, mapped.Y - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, mapped.Right + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, mapped.Bottom + 1f)));
        if (x1 <= x0 || y1 <= y0) return;

        float halfW = bounds.Width * 0.5f;
        float halfH = bounds.Height * 0.5f;
        float r = Math.Clamp(radius, 0f, MathF.Min(halfW, halfH));
        float innerW = halfW - r;
        float innerH = halfH - r;
        float cx = bounds.MidX;
        float cy = bounds.MidY;

        float dxLx = inv.M11;
        float dxLy = inv.M12;
        float dyLx = inv.M21;
        float dyLy = inv.M22;
        float sxLenSq = (dxLx * dxLx) + (dxLy * dxLy);
        float syLenSq = (dyLx * dyLx) + (dyLy * dyLy);
        float aaLocal = MathF.Sqrt(0.5f * (sxLenSq + syLenSq));
        if (aaLocal <= 1e-6f) return;

        bool hasDxLx = MathF.Abs(dxLx) > 1e-7f;
        bool hasDxLy = MathF.Abs(dxLy) > 1e-7f;
        float invDxLx = hasDxLx ? 1f / dxLx : 0f;
        float invDxLy = hasDxLy ? 1f / dxLy : 0f;
        bool bothDirs = hasDxLx && hasDxLy;
        float absInvDxLx = MathF.Abs(invDxLx);
        float absInvDxLy = MathF.Abs(invDxLy);

        float invAaLocal = 1f / aaLocal;
        float halfAa = 0.5f * aaLocal;
        float outerMargin = halfAa + 1e-3f;
        float solidMargin = halfAa + 1e-3f;

        float outerW = halfW + outerMargin;
        float outerH = halfH + outerMargin;
        float boxAW = MathF.Min(innerW, halfW - solidMargin);
        float boxAH = halfH - solidMargin;
        float boxBW = halfW - solidMargin;
        float boxBH = MathF.Min(innerH, halfH - solidMargin);
        bool canSolidA = boxAW >= 0f && boxAH >= 0f;
        bool canSolidB = r > 0.001f && boxBW >= 0f && boxBH >= 0f;

        float outerHalfTx = outerW * absInvDxLx;
        float outerHalfTy = outerH * absInvDxLy;
        float boxAHalfTx = boxAW * absInvDxLx;
        float boxAHalfTy = boxAH * absInvDxLy;
        float boxBHalfTx = boxBW * absInvDxLx;
        float boxBHalfTy = boxBH * absInvDxLy;

        float baseLx = (0.5f * dxLx) + inv.Tx - cx;
        float baseLy = (0.5f * dxLy) + inv.Ty - cy;
        float effAlphaF = color.A * opacity;
        byte srcR = color.R, srcG = color.G, srcB = color.B, effA = effective.A;
        ref byte bufRef = ref MemoryMarshal.GetArrayDataReference(buffer);
        float x0F = x0;
        float x1LastF = x1 - 1;

        for (int py = y0; py < y1; py++)
        {
            float pyCenter = py + 0.5f;
            float rowLx0 = baseLx + (pyCenter * dyLx);
            float rowLy0 = baseLy + (pyCenter * dyLy);

            int rowX0, rowX1;
            int solidX0, solidX1;
            if (bothDirs)
            {
                float cxRow = -rowLx0 * invDxLx;
                float cyRow = -rowLy0 * invDxLy;
                float tMin = MathF.Max(x0F, MathF.Max(cxRow - outerHalfTx, cyRow - outerHalfTy));
                float tMax = MathF.Min(x1LastF, MathF.Min(cxRow + outerHalfTx, cyRow + outerHalfTy));
                if (tMin > tMax) continue;

                rowX0 = Math.Max(x0, (int)MathF.Ceiling(tMin));
                rowX1 = Math.Min(x1, (int)MathF.Floor(tMax) + 1);
                if (rowX1 <= rowX0) continue;

                solidX0 = rowX1;
                solidX1 = rowX0;
                float rowX0F = rowX0;
                float rowX1LastF = rowX1 - 1;
                bool hasA = false;
                int a0 = 0, a1 = 0;
                if (canSolidA)
                {
                    float sMin = MathF.Max(rowX0F, MathF.Max(cxRow - boxAHalfTx, cyRow - boxAHalfTy));
                    float sMax = MathF.Min(rowX1LastF, MathF.Min(cxRow + boxAHalfTx, cyRow + boxAHalfTy));
                    if (sMin <= sMax)
                    {
                        a0 = Math.Max(rowX0, (int)MathF.Ceiling(sMin));
                        a1 = Math.Min(rowX1, (int)MathF.Floor(sMax) + 1);
                        hasA = a1 > a0;
                    }
                }

                bool hasB = false;
                int b0 = 0, b1 = 0;
                if (canSolidB)
                {
                    float sMin = MathF.Max(rowX0F, MathF.Max(cxRow - boxBHalfTx, cyRow - boxBHalfTy));
                    float sMax = MathF.Min(rowX1LastF, MathF.Min(cxRow + boxBHalfTx, cyRow + boxBHalfTy));
                    if (sMin <= sMax)
                    {
                        b0 = Math.Max(rowX0, (int)MathF.Ceiling(sMin));
                        b1 = Math.Min(rowX1, (int)MathF.Floor(sMax) + 1);
                        hasB = b1 > b0;
                    }
                }

                if (hasA && hasB) { solidX0 = Math.Min(a0, b0); solidX1 = Math.Max(a1, b1); }
                else if (hasA) { solidX0 = a0; solidX1 = a1; }
                else if (hasB) { solidX0 = b0; solidX1 = b1; }
            }
            else
            {
                float tMin = x0F;
                float tMax = x1LastF;
                if (!ClipSlab1DFast(rowLx0, hasDxLx, invDxLx, outerW, ref tMin, ref tMax) ||
                    !ClipSlab1DFast(rowLy0, hasDxLy, invDxLy, outerH, ref tMin, ref tMax))
                {
                    continue;
                }

                rowX0 = Math.Max(x0, (int)MathF.Ceiling(tMin));
                rowX1 = Math.Min(x1, (int)MathF.Floor(tMax) + 1);
                if (rowX1 <= rowX0) continue;

                solidX0 = rowX1;
                solidX1 = rowX0;
                bool hasA = false;
                int a0 = 0, a1 = 0;
                if (canSolidA)
                {
                    float sMin = rowX0, sMax = rowX1 - 1;
                    if (ClipSlab1DFast(rowLx0, hasDxLx, invDxLx, boxAW, ref sMin, ref sMax) &&
                        ClipSlab1DFast(rowLy0, hasDxLy, invDxLy, boxAH, ref sMin, ref sMax))
                    {
                        a0 = Math.Max(rowX0, (int)MathF.Ceiling(sMin));
                        a1 = Math.Min(rowX1, (int)MathF.Floor(sMax) + 1);
                        hasA = a1 > a0;
                    }
                }

                bool hasB = false;
                int b0 = 0, b1 = 0;
                if (canSolidB)
                {
                    float sMin = rowX0, sMax = rowX1 - 1;
                    if (ClipSlab1DFast(rowLx0, hasDxLx, invDxLx, boxBW, ref sMin, ref sMax) &&
                        ClipSlab1DFast(rowLy0, hasDxLy, invDxLy, boxBH, ref sMin, ref sMax))
                    {
                        b0 = Math.Max(rowX0, (int)MathF.Ceiling(sMin));
                        b1 = Math.Min(rowX1, (int)MathF.Floor(sMax) + 1);
                        hasB = b1 > b0;
                    }
                }

                if (hasA && hasB) { solidX0 = Math.Min(a0, b0); solidX1 = Math.Max(a1, b1); }
                else if (hasA) { solidX0 = a0; solidX1 = a1; }
                else if (hasB) { solidX0 = b0; solidX1 = b1; }
            }

            int rowByteOffset = py * w * 4;
            if (solidX1 > solidX0)
            {
                float lx = rowLx0 + (rowX0 * dxLx);
                float ly = rowLy0 + (rowX0 * dxLy);
                for (int px = rowX0; px < solidX0; px++, lx += dxLx, ly += dxLy)
                {
                    float qx = MathF.Abs(lx) - innerW;
                    float qy = MathF.Abs(ly) - innerH;
                    float d = (qx > 0f && qy > 0f)
                        ? MathF.Sqrt((qx * qx) + (qy * qy)) - r
                        : MathF.Max(qx, qy) - r;
                    float cov = 0.5f - (d * invAaLocal);
                    if (cov > 0f)
                    {
                        byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                        if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByteOffset + (px << 2), srcR, srcG, srcB, sa);
                    }
                }

                BlendSolidSpan(buffer, rowByteOffset, solidX0, solidX1, effective);

                lx = rowLx0 + (solidX1 * dxLx);
                ly = rowLy0 + (solidX1 * dxLy);
                for (int px = solidX1; px < rowX1; px++, lx += dxLx, ly += dxLy)
                {
                    float qx = MathF.Abs(lx) - innerW;
                    float qy = MathF.Abs(ly) - innerH;
                    float d = (qx > 0f && qy > 0f)
                        ? MathF.Sqrt((qx * qx) + (qy * qy)) - r
                        : MathF.Max(qx, qy) - r;
                    float cov = 0.5f - (d * invAaLocal);
                    if (cov > 0f)
                    {
                        byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                        if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByteOffset + (px << 2), srcR, srcG, srcB, sa);
                    }
                }
            }
            else
            {
                float lx = rowLx0 + (rowX0 * dxLx);
                float ly = rowLy0 + (rowX0 * dxLy);
                for (int px = rowX0; px < rowX1; px++, lx += dxLx, ly += dxLy)
                {
                    float qx = MathF.Abs(lx) - innerW;
                    float qy = MathF.Abs(ly) - innerH;
                    float d = (qx > 0f && qy > 0f)
                        ? MathF.Sqrt((qx * qx) + (qy * qy)) - r
                        : MathF.Max(qx, qy) - r;
                    float cov = 0.5f - (d * invAaLocal);
                    if (cov > 0f)
                    {
                        byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                        if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByteOffset + (px << 2), srcR, srcG, srcB, sa);
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipSlab1DFast(float origin, bool hasDir, float invDir, float limit, ref float tMin, ref float tMax)
    {
        if (limit < 0f) return false;
        if (!hasDir) return MathF.Abs(origin) <= limit;

        float t0 = (-limit - origin) * invDir;
        float t1 = (limit - origin) * invDir;
        if (t0 > t1) (t0, t1) = (t1, t0);
        if (t0 > tMin) tMin = t0;
        if (t1 < tMax) tMax = t1;
        return tMin <= tMax;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixelFast(ref byte bufRef, byte[] buffer, int di, byte sr, byte sg, byte sb, byte sa)
    {
        ref byte p = ref Unsafe.Add(ref bufRef, di);
        if (sa == 255)
        {
            p = sr;
            Unsafe.Add(ref p, 1) = sg;
            Unsafe.Add(ref p, 2) = sb;
            Unsafe.Add(ref p, 3) = 255;
            return;
        }

        byte da = Unsafe.Add(ref p, 3);
        if (da == 255)
        {
            int inv = 255 - sa;
            int r = (sr * sa) + (p * inv) + 128;
            int g = (sg * sa) + (Unsafe.Add(ref p, 1) * inv) + 128;
            int b = (sb * sa) + (Unsafe.Add(ref p, 2) * inv) + 128;
            p = (byte)((r + (r >> 8)) >> 8);
            Unsafe.Add(ref p, 1) = (byte)((g + (g >> 8)) >> 8);
            Unsafe.Add(ref p, 2) = (byte)((b + (b >> 8)) >> 8);
            return;
        }
        if (da == 0)
        {
            p = sr;
            Unsafe.Add(ref p, 1) = sg;
            Unsafe.Add(ref p, 2) = sb;
            Unsafe.Add(ref p, 3) = sa;
            return;
        }

        BlendPixelSlow(buffer, di, new Color(sr, sg, sb, sa));
    }

    public static void StrokeRoundRect(
        byte[] buffer, int w, int h, RectF bounds, float radius,
        Color color, float strokeWidth, float opacity, RectF clip, byte[]? clipMask = null)
    {
        if (opacity <= 0.001f || color.A == 0 || strokeWidth <= 0f || bounds.IsEmpty) return;
        float halfW = bounds.Width * 0.5f, halfH = bounds.Height * 0.5f;
        float r = Math.Clamp(radius, 0f, MathF.Min(halfW, halfH));
        float cx = bounds.MidX, cy = bounds.MidY;
        float halfStroke = strokeWidth * 0.5f;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X - strokeWidth - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y - strokeWidth - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right + strokeWidth + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom + strokeWidth + 1f)));
        if (x1 <= x0 || y1 <= y0) return;

        int innerX0 = (int)MathF.Ceiling(bounds.Left + r + halfStroke + 1f);
        int innerX1 = (int)MathF.Floor(bounds.Right - r - halfStroke - 1f);
        int innerY0 = (int)MathF.Ceiling(bounds.Top + halfStroke + 1f);
        int innerY1 = (int)MathF.Floor(bounds.Bottom - halfStroke - 1f);
        int straightInnerX0 = (int)MathF.Ceiling(bounds.Left + halfStroke + 1f);
        int straightInnerX1 = (int)MathF.Floor(bounds.Right - halfStroke - 1f);
        int straightInnerY0 = (int)MathF.Ceiling(bounds.Top + r + halfStroke + 1f);
        int straightInnerY1 = (int)MathF.Floor(bounds.Bottom - r - halfStroke - 1f);

        for (int py = y0; py < y1; py++)
        {
            int rowByte = py * w * 4;
            int maskRow = py * w;
            float dy = (py + 0.5f) - cy;

            int skipX0 = 0, skipX1 = 0;
            if (py >= straightInnerY0 && py < straightInnerY1 && straightInnerX1 > straightInnerX0)
            {
                skipX0 = Math.Clamp(straightInnerX0, x0, x1);
                skipX1 = Math.Clamp(straightInnerX1, skipX0, x1);
            }
            else if (py >= innerY0 && py < innerY1 && innerX1 > innerX0)
            {
                skipX0 = Math.Clamp(innerX0, x0, x1);
                skipX1 = Math.Clamp(innerX1, skipX0, x1);
            }

            if (skipX1 > skipX0)
            {
                for (int px = x0; px < skipX0; px++)
                {
                    float d = MathF.Abs(SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r)) - halfStroke;
                    float cov = Math.Clamp(0.5f - d, 0f, 1f);
                    if (cov > 0f && clipMask is not null) cov *= clipMask[maskRow + px] / 255f;
                    if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
                }
                for (int px = skipX1; px < x1; px++)
                {
                    float d = MathF.Abs(SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r)) - halfStroke;
                    float cov = Math.Clamp(0.5f - d, 0f, 1f);
                    if (cov > 0f && clipMask is not null) cov *= clipMask[maskRow + px] / 255f;
                    if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
                }
            }
            else
            {
                for (int px = x0; px < x1; px++)
                {
                    float d = MathF.Abs(SdfRoundRect((px + 0.5f) - cx, dy, halfW, halfH, r)) - halfStroke;
                    float cov = Math.Clamp(0.5f - d, 0f, 1f);
                    if (cov > 0f && clipMask is not null) cov *= clipMask[maskRow + px] / 255f;
                    if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
                }
            }
        }
    }

    /// <summary>
    /// 精確歐氏距離場實心圓光柵化（內部直接送 AVX-512/AVX2 <see cref="BlendSolidSpan"/>，僅邊緣 1–2 px 評估反鋸齒覆蓋率）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FillCircle(byte[] buffer, int w, int h, float cx, float cy, float radius, Color color, float opacity, RectF clip)
    {
        if (opacity <= 0.001f || color.A == 0 || radius <= 0f) return;
        if (w <= 0 || h <= 0 || buffer.Length < checked(w * h * 4)) return;
        Color solidClr = opacity >= 0.999f ? color : color.ScaleAlpha(opacity);
        if (solidClr.A == 0) return;

        float outerR = radius + 0.5f;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, cx - outerR)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, cy - outerR)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, cx + outerR)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, cy + outerR)));
        if (x1 <= x0 || y1 <= y0) return;

        float outerR2 = outerR * outerR;
        float innerR = radius - 0.5f;
        float innerR2 = innerR > 0f ? innerR * innerR : -1f;
        float effAlphaF = color.A * opacity;
        byte srcR = color.R, srcG = color.G, srcB = color.B, effA = solidClr.A;
        ref byte bufRef = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int py = y0; py < y1; py++)
        {
            float dy = (py + 0.5f) - cy;
            float dy2 = dy * dy;
            if (dy2 >= outerR2) continue;

            float outerHalf = MathF.Sqrt(outerR2 - dy2);
            int rowX0 = Math.Clamp((int)MathF.Floor(cx - outerHalf), x0, x1);
            int rowX1 = Math.Clamp((int)MathF.Ceiling(cx + outerHalf), rowX0, x1);
            if (rowX1 <= rowX0) continue;

            int rowByte = py * w * 4;
            if (dy2 < innerR2)
            {
                float innerHalf = MathF.Sqrt(innerR2 - dy2);
                int solidX0 = Math.Clamp((int)MathF.Ceiling(cx - innerHalf), rowX0, rowX1);
                int solidX1 = Math.Clamp((int)MathF.Floor(cx + innerHalf), solidX0, rowX1);

                if (solidX1 > solidX0)
                {
                    for (int px = rowX0; px < solidX0; px++)
                    {
                        float dx = (px + 0.5f) - cx;
                        float cov = 0.5f - (MathF.Sqrt((dx * dx) + dy2) - radius);
                        if (cov > 0f)
                        {
                            byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                            if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByte + (px << 2), srcR, srcG, srcB, sa);
                        }
                    }

                    BlendSolidSpan(buffer, rowByte, solidX0, solidX1, solidClr);

                    for (int px = solidX1; px < rowX1; px++)
                    {
                        float dx = (px + 0.5f) - cx;
                        float cov = 0.5f - (MathF.Sqrt((dx * dx) + dy2) - radius);
                        if (cov > 0f)
                        {
                            byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                            if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByte + (px << 2), srcR, srcG, srcB, sa);
                        }
                    }
                    continue;
                }
            }

            for (int px = rowX0; px < rowX1; px++)
            {
                float dx = (px + 0.5f) - cx;
                float cov = 0.5f - (MathF.Sqrt((dx * dx) + dy2) - radius);
                if (cov > 0f)
                {
                    byte sa = cov >= 1f ? effA : (byte)((cov * effAlphaF) + 0.5f);
                    if (sa > 0) BlendPixelFast(ref bufRef, buffer, rowByte + (px << 2), srcR, srcG, srcB, sa);
                }
            }
        }
    }

    public static void FillEllipse(byte[] buffer, int w, int h, RectF bounds, Color color, float opacity, RectF clip)
    {
        if (opacity <= 0.001f || color.A == 0 || bounds.IsEmpty) return;
        if (MathF.Abs(bounds.Width - bounds.Height) <= 1e-4f)
        {
            FillCircle(buffer, w, h, bounds.MidX, bounds.MidY, bounds.Width * 0.5f, color, opacity, clip);
            return;
        }
        float rx = bounds.Width * 0.5f, ry = bounds.Height * 0.5f, cx = bounds.MidX, cy = bounds.MidY;
        float safeRx = MathF.Max(0.5f, rx), safeRy = MathF.Max(0.5f, ry);
        float minR = MathF.Min(rx, ry);
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom + 1f)));
        Color solidClr = opacity >= 0.999f ? color : color.ScaleAlpha(opacity);
        if (solidClr.A == 0) return;

        for (int py = y0; py < y1; py++)
        {
            float dyAbs = MathF.Abs(py + 0.5f - cy);
            float dy = dyAbs / safeRy;
            float dy2 = dy * dy;
            float edgePad = MathF.Max(1.25f, safeRx / MathF.Max(1f, minR) * 1.25f);
            float dyOuter = MathF.Max(0f, dyAbs - 0.65f) / safeRy;
            if (dyOuter >= 1f) continue;

            float outerHalf = (safeRx * MathF.Sqrt(MathF.Max(0f, 1f - (dyOuter * dyOuter)))) + edgePad;
            int rowX0 = Math.Clamp((int)MathF.Floor(cx - outerHalf), x0, x1);
            int rowX1 = Math.Clamp((int)MathF.Ceiling(cx + outerHalf), rowX0, x1);
            if (rowX1 <= rowX0) continue;

            int rowByte = py * w * 4;

            if (dy2 < 1f && minR > 2f)
            {
                float halfSpan = safeRx * MathF.Sqrt(1f - dy2);
                int solidX0 = Math.Clamp((int)MathF.Ceiling(cx - halfSpan + edgePad), rowX0, rowX1);
                int solidX1 = Math.Clamp((int)MathF.Floor(cx + halfSpan - edgePad), solidX0, rowX1);

                if (solidX1 > solidX0)
                {
                    for (int px = rowX0; px < solidX0; px++)
                    {
                        float dx = (px + 0.5f - cx) / safeRx;
                        float d2 = (dx * dx) + dy2;
                        float gx = dx / safeRx, gy = dy / safeRy;
                        float grad = MathF.Sqrt((gx * gx) + (gy * gy));
                        float pxDist = grad > 1e-6f ? (d2 - 1f) / (2f * grad) : -minR;
                        float cov = Math.Clamp(0.5f - pxDist, 0f, 1f);
                        if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
                    }
                    BlendSolidSpan(buffer, rowByte, solidX0, solidX1, solidClr);
                    for (int px = solidX1; px < rowX1; px++)
                    {
                        float dx = (px + 0.5f - cx) / safeRx;
                        float d2 = (dx * dx) + dy2;
                        float gx = dx / safeRx, gy = dy / safeRy;
                        float grad = MathF.Sqrt((gx * gx) + (gy * gy));
                        float pxDist = grad > 1e-6f ? (d2 - 1f) / (2f * grad) : -minR;
                        float cov = Math.Clamp(0.5f - pxDist, 0f, 1f);
                        if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
                    }
                    continue;
                }
            }

            for (int px = rowX0; px < rowX1; px++)
            {
                float dx = (px + 0.5f - cx) / safeRx;
                float d2 = (dx * dx) + dy2;
                float gx = dx / safeRx, gy = dy / safeRy;
                float grad = MathF.Sqrt((gx * gx) + (gy * gy));
                float pxDist = grad > 1e-6f ? (d2 - 1f) / (2f * grad) : -minR;
                float cov = Math.Clamp(0.5f - pxDist, 0f, 1f);
                if (cov > 0f) BlendPixel(buffer, rowByte + (px * 4), color.ScaleAlpha(cov * opacity));
            }
        }
    }

    public static void StrokeEllipse(byte[] buffer, int w, int h, RectF bounds, Color color, float strokeWidth, float opacity, RectF clip)
    {
        if (opacity <= 0.001f || color.A == 0 || strokeWidth <= 0f || bounds.IsEmpty) return;
        float rx = bounds.Width * 0.5f, ry = bounds.Height * 0.5f, cx = bounds.MidX, cy = bounds.MidY;
        float safeRx = MathF.Max(0.5f, rx), safeRy = MathF.Max(0.5f, ry);
        float minR = MathF.Max(0.5f, MathF.Min(rx, ry));
        float halfStroke = strokeWidth * 0.5f;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X - strokeWidth - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y - strokeWidth - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right + strokeWidth + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom + strokeWidth + 1f)));

        for (int py = y0; py < y1; py++)
        {
            float dy = (py + 0.5f - cy) / safeRy;
            float gy = dy / safeRy;
            for (int px = x0; px < x1; px++)
            {
                float dx = (px + 0.5f - cx) / safeRx;
                float d2 = (dx * dx) + (dy * dy);
                float gx = dx / safeRx;
                float grad = MathF.Sqrt((gx * gx) + (gy * gy));
                float signedDist = grad > 1e-6f ? (d2 - 1f) / (2f * grad) : -minR;
                float pxDist = MathF.Abs(signedDist) - halfStroke;
                float cov = Math.Clamp(0.5f - pxDist, 0f, 1f);
                if (cov > 0f) BlendPixel(buffer, ((py * w) + px) * 4, color.ScaleAlpha(cov * opacity));
            }
        }
    }

    public static void DrawLine(
        byte[] buffer, int w, int h, PointF a, PointF b,
        Color color, float strokeWidth, bool dashed, float dashLen, float gapLen, float opacity, RectF clip)
    {
        if (opacity <= 0.001f || color.A == 0 || strokeWidth <= 0f) return;
        float vx = b.X - a.X, vy = b.Y - a.Y;
        float lenSq = (vx * vx) + (vy * vy);
        float halfW = strokeWidth * 0.5f;
        float cycle = MathF.Max(1f, dashLen + gapLen);

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, MathF.Min(a.X, b.X) - strokeWidth - 1f)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, MathF.Min(a.Y, b.Y) - strokeWidth - 1f)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, MathF.Max(a.X, b.X) + strokeWidth + 1f)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, MathF.Max(a.Y, b.Y) + strokeWidth + 1f)));

        for (int py = y0; py < y1; py++)
        {
            for (int px = x0; px < x1; px++)
            {
                float qx = (px + 0.5f) - a.X, qy = (py + 0.5f) - a.Y;
                float t = lenSq > 1e-6f ? Math.Clamp(((qx * vx) + (qy * vy)) / lenSq, 0f, 1f) : 0f;
                if (dashed && ((t * MathF.Sqrt(lenSq)) % cycle) > dashLen) continue;

                float dx = qx - (vx * t), dy = qy - (vy * t);
                float d = MathF.Sqrt((dx * dx) + (dy * dy)) - halfW;
                float cov = Math.Clamp(0.5f - d, 0f, 1f);
                if (cov > 0f) BlendPixel(buffer, ((py * w) + px) * 4, color.ScaleAlpha(cov * opacity));
            }
        }
    }

    public static void FillPolygon(byte[] buffer, int w, int h, ReadOnlySpan<PointF> poly, Color color, float opacity, RectF clip)
    {
        if (poly.Length < 3 || opacity <= 0.001f || color.A == 0) return;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int i = 0; i < poly.Length; i++)
        {
            minX = MathF.Min(minX, poly[i].X); maxX = MathF.Max(maxX, poly[i].X);
            minY = MathF.Min(minY, poly[i].Y); maxY = MathF.Max(maxY, poly[i].Y);
        }

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, minX)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, minY)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, maxX)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, maxY)));
        Color effective = color.ScaleAlpha(opacity);

        for (int py = y0; py < y1; py++)
        {
            float fy = py + 0.5f;
            for (int px = x0; px < x1; px++)
            {
                float fx = px + 0.5f;
                if (PointInPolygon(fx, fy, poly))
                {
                    BlendPixel(buffer, ((py * w) + px) * 4, effective);
                }
            }
        }
    }

    public static void BlendPixel(byte[] buffer, int di, Color src)
    {
        if (src.A == 0) return;
        if (src.A == 255)
        {
            buffer[di] = src.R; buffer[di + 1] = src.G; buffer[di + 2] = src.B; buffer[di + 3] = 255;
            return;
        }

        byte da = buffer[di + 3];
        if (da == 255)
        {
            int sa = src.A;
            int inv = 255 - sa;
            int r = (src.R * sa) + (buffer[di] * inv) + 128;
            int g = (src.G * sa) + (buffer[di + 1] * inv) + 128;
            int b = (src.B * sa) + (buffer[di + 2] * inv) + 128;
            buffer[di] = (byte)((r + (r >> 8)) >> 8);
            buffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
            buffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
            return;
        }
        if (da == 0)
        {
            buffer[di] = src.R; buffer[di + 1] = src.G; buffer[di + 2] = src.B; buffer[di + 3] = src.A;
            return;
        }

        BlendPixelSlow(buffer, di, src);
    }

    private static void BlendPixelSlow(byte[] buffer, int di, Color src)
    {
        float sa = src.A / 255f, inv = 1f - sa;
        float da = buffer[di + 3] / 255f, outA = sa + (da * inv);
        if (outA <= 1e-5f) return;
        float invOutA = 1f / outA;
        buffer[di] = (byte)Math.Clamp(((src.R * sa) + (buffer[di] * da * inv)) * invOutA, 0f, 255f);
        buffer[di + 1] = (byte)Math.Clamp(((src.G * sa) + (buffer[di + 1] * da * inv)) * invOutA, 0f, 255f);
        buffer[di + 2] = (byte)Math.Clamp(((src.B * sa) + (buffer[di + 2] * da * inv)) * invOutA, 0f, 255f);
        buffer[di + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
    }

    internal static float SdfRoundRect(float px, float py, float halfW, float halfH, float r)
    {
        float qx = MathF.Abs(px) - (halfW - r), qy = MathF.Abs(py) - (halfH - r);
        float outD = MathF.Sqrt((MathF.Max(qx, 0f) * MathF.Max(qx, 0f)) + (MathF.Max(qy, 0f) * MathF.Max(qy, 0f)));
        return outD + MathF.Min(MathF.Max(qx, qy), 0f) - r;
    }

    private static Color SampleStops(ReadOnlySpan<GradientStop> stops, float t)
    {
        if (t <= stops[0].Offset) return stops[0].Color;
        for (int i = 1; i < stops.Length; i++)
        {
            if (t <= stops[i].Offset)
            {
                float span = MathF.Max(1e-5f, stops[i].Offset - stops[i - 1].Offset);
                return Color.Lerp(stops[i - 1].Color, stops[i].Color, (t - stops[i - 1].Offset) / span);
            }
        }
        return stops[^1].Color;
    }

    private static bool PointInPolygon(float x, float y, ReadOnlySpan<PointF> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            if (((poly[i].Y > y) != (poly[j].Y > y)) &&
                (x < (((poly[j].X - poly[i].X) * (y - poly[i].Y)) / ((poly[j].Y - poly[i].Y) + 1e-6f)) + poly[i].X))
            {
                inside = !inside;
            }
        }
        return inside;
    }
}
