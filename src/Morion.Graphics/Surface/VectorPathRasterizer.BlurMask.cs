using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    private const float QuarterCircleWeight = 0.70710678f;

    /// <summary>
    /// 軸對齊圓角矩形單象限 9-Patch 模糊快速路徑（對標 Skia <c>filterRRectToNine</c>）。
    /// 僅對單一左上角象限進行解析 SDF 光柵化與 3-Pass 可分離盒狀模糊（左/上 Decal、右/下 Clamp），
    /// 再以四向對稱展開並對中心區域直接以 SIMD <see cref="SoftwareGraphicsRasterizer.BlendSolidSpan"/> 繪製。
    /// </summary>
    internal static bool TryRasterizeBlurredRoundRectNinePatch(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath transformed,
        Paint paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (paint.MaskFilter is not BlurMaskFilter blurMf ||
            blurMf.Sigma < 1.25f ||
            paint.Shader is not null ||
            paint.ColorFilter is not null ||
            paint.ImageFilter is not null ||
            paint.Blender is not null ||
            paint.ColorF is not null ||
            (paint.ColorSpace is not null && paint.ColorSpace.Kind != ColorSpaceKind.Srgb) ||
            clipMask is not null ||
            paint.BlendMode != BlendMode.SrcOver ||
            transformed.FillType is not (PathFillType.Winding or PathFillType.EvenOdd) ||
            !TryGetAxisAlignedUniformRoundRect(transformed, out RectF rect, out float radius))
        {
            return false;
        }

        float rLeft = MathF.Round(rect.Left);
        float rTop = MathF.Round(rect.Top);
        float rWidth = MathF.Round(rect.Width);
        float rHeight = MathF.Round(rect.Height);
        if (MathF.Abs(rect.Left - rLeft) > 1e-3f ||
            MathF.Abs(rect.Top - rTop) > 1e-3f ||
            MathF.Abs(rect.Width - rWidth) > 1e-3f ||
            MathF.Abs(rect.Height - rHeight) > 1e-3f)
        {
            return false;
        }

        int rx0 = (int)rLeft;
        int ry0 = (int)rTop;
        int rw = (int)rWidth;
        int rh = (int)rHeight;
        if (rw <= 0 || rh <= 0) return true;

        float r = Math.Clamp(radius, 0f, MathF.Min(rw, rh) * 0.5f);
        ImageFilter.ComputeBoxRadii3Pass(blurMf.Sigma, out int br0, out int br1, out int br2);
        int support = br0 + br1 + br2;
        int pad = Math.Max((int)MathF.Ceiling(blurMf.Sigma * 3f), support + 1);
        int cornerSpan = (int)MathF.Ceiling(r) + pad + 1;
        int q = pad + cornerSpan;
        if (rw < 2 * cornerSpan || rh < 2 * cornerSpan || q <= 0 || q > 96)
        {
            return false;
        }

        Color baseCol = paint.Color;
        Color solidColor = opacity >= 0.999f ? baseCol : baseCol.ScaleAlpha(opacity);
        if (solidColor.A == 0) return true;

        int outX0 = rx0 - pad;
        int outX1 = rx0 + rw + pad;
        int outY0 = ry0 - pad;
        int outY1 = ry0 + rh + pad;

        int drawX0 = Math.Max(0, Math.Max((int)MathF.Floor(clipRect.Left), outX0));
        int drawX1 = Math.Min(bufW, Math.Min((int)MathF.Ceiling(clipRect.Right), outX1));
        int drawY0 = Math.Max(0, Math.Max((int)MathF.Floor(clipRect.Top), outY0));
        int drawY1 = Math.Min(bufH, Math.Min((int)MathF.Ceiling(clipRect.Bottom), outY1));
        if (drawX0 >= drawX1 || drawY0 >= drawY1) return true;

        int qLen = q * q;
        float[]? rentedQuad = null;
        float[]? rentedTmp = null;
        float[]? rentedOrig = null;
        Span<float> quad = q <= 48
            ? stackalloc float[qLen]
            : (rentedQuad = ArrayPool<float>.Shared.Rent(qLen)).AsSpan(0, qLen);
        Span<float> tmp = q <= 48
            ? stackalloc float[qLen]
            : (rentedTmp = ArrayPool<float>.Shared.Rent(qLen)).AsSpan(0, qLen);
        Span<float> orig = blurMf.Style == BlurStyle.Normal
            ? default
            : (q <= 48
                ? stackalloc float[qLen]
                : (rentedOrig = ArrayPool<float>.Shared.Rent(qLen)).AsSpan(0, qLen));

        try
        {
            // 1. 解析 SDF 填充左上角象限 (q x q)
            ref float quadRef = ref MemoryMarshal.GetReference(quad);
            for (int qy = 0; qy < q; qy++)
            {
                float py = (qy - pad) + 0.5f;
                int rowOff = qy * q;
                if (py <= -0.5f)
                {
                    quad.Slice(rowOff, q).Clear();
                    continue;
                }

                float dy = r - py;
                float oy = MathF.Max(dy, 0f);
                float oy2 = oy * oy;
                bool belowCorner = py >= r + 0.5f;
                bool insideTopEdge = py >= 0.5f;

                for (int qx = 0; qx < q; qx++)
                {
                    float px = (qx - pad) + 0.5f;
                    if (px <= -0.5f)
                    {
                        Unsafe.Add(ref quadRef, rowOff + qx) = 0f;
                        continue;
                    }
                    if ((px >= r + 0.5f && insideTopEdge) || (belowCorner && px >= 0.5f))
                    {
                        Unsafe.Add(ref quadRef, rowOff + qx) = 1f;
                        continue;
                    }
                    float dx = r - px;
                    float ox = MathF.Max(dx, 0f);
                    float d = MathF.Sqrt((ox * ox) + oy2) + MathF.Min(MathF.Max(dx, dy), 0f) - r;
                    Unsafe.Add(ref quadRef, rowOff + qx) = Math.Clamp(0.5f - d, 0f, 1f);
                }
            }

            if (blurMf.Style != BlurStyle.Normal)
            {
                quad.CopyTo(orig);
            }

            // 2. 3-Pass 水平模糊 (左 Decal / 右 Clamp)：quad -> tmp -> quad -> tmp
            for (int qy = 0; qy < q; qy++)
            {
                int rowOff = qy * q;
                BoxBlur1DLeftDecalRightClamp(quad.Slice(rowOff, q), tmp.Slice(rowOff, q), br0);
                BoxBlur1DLeftDecalRightClamp(tmp.Slice(rowOff, q), quad.Slice(rowOff, q), br1);
                BoxBlur1DLeftDecalRightClamp(quad.Slice(rowOff, q), tmp.Slice(rowOff, q), br2);
            }

            // 3. 3-Pass 垂直模糊 (上 Decal / 下 Clamp)：tmp -> quad -> tmp -> quad
            Span<float> sumBuf = stackalloc float[q];
            BoxBlurVerticalTopDecalBottomClamp(tmp, quad, q, br0, sumBuf);
            BoxBlurVerticalTopDecalBottomClamp(quad, tmp, q, br1, sumBuf);
            BoxBlurVerticalTopDecalBottomClamp(tmp, quad, q, br2, sumBuf);

            // 4. 若為 Solid / Outer / Inner 風格則與原始遮罩合成
            if (blurMf.Style != BlurStyle.Normal)
            {
                ref float origRef = ref MemoryMarshal.GetReference(orig);
                switch (blurMf.Style)
                {
                    case BlurStyle.Solid:
                        for (int i = 0; i < qLen; i++)
                            Unsafe.Add(ref quadRef, i) = MathF.Max(Unsafe.Add(ref quadRef, i), Unsafe.Add(ref origRef, i));
                        break;
                    case BlurStyle.Outer:
                        for (int i = 0; i < qLen; i++)
                        {
                            float o = Unsafe.Add(ref origRef, i);
                            Unsafe.Add(ref quadRef, i) = o > 0.5f ? 0f : Unsafe.Add(ref quadRef, i) * (1f - o);
                        }
                        break;
                    case BlurStyle.Inner:
                        for (int i = 0; i < qLen; i++)
                            Unsafe.Add(ref quadRef, i) *= Unsafe.Add(ref origRef, i);
                        break;
                }
            }

            // 5. 9-Patch 對稱展開與 AVX2 合成至目標緩衝區
            int leftBandEnd = outX0 + q;
            int rightBandStart = outX1 - q;
            int lX0 = Math.Max(drawX0, outX0);
            int lX1 = Math.Min(drawX1, leftBandEnd);
            int mX0 = Math.Max(drawX0, leftBandEnd);
            int mX1 = Math.Min(drawX1, rightBandStart);
            int rX0 = Math.Max(drawX0, rightBandStart);
            int rX1 = Math.Min(drawX1, outX1);

            int lLen = lX1 - lX0;
            int lOff = lX0 - outX0;
            int rLen = rX1 - rX0;
            int rOff = rX0 - rightBandStart;
            float baseAlphaScale = baseCol.A * opacity;

            Span<float> midRevRow = stackalloc float[q];
            Span<float> workRevRow = stackalloc float[q];
            int midQuadRowOff = (q - 1) * q;
            if (rLen > 0)
            {
                for (int i = 0; i < q; i++)
                    midRevRow[i] = Unsafe.Add(ref quadRef, midQuadRowOff + (q - 1 - i));
            }
            float centerCov = Unsafe.Add(ref quadRef, midQuadRowOff + (q - 1));
            Color centerColor = centerCov <= 0.002f
                ? default
                : (centerCov >= 0.998f ? solidColor : baseCol.ScaleAlpha(centerCov * opacity));

            int topBandEnd = outY0 + q;
            int botBandStart = outY1 - q;
            ref float midRevRef = ref MemoryMarshal.GetReference(midRevRow);
            ref float workRevRef = ref MemoryMarshal.GetReference(workRevRow);

            for (int py = drawY0; py < drawY1; py++)
            {
                int rowByteOffset = py * bufW * 4;
                if (py >= topBandEnd && py < botBandStart)
                {
                    if (lLen > 0)
                    {
                        ShadeSolidSrcOverSpan(buffer, rowByteOffset, lX0, lLen,
                            ref Unsafe.Add(ref quadRef, midQuadRowOff + lOff), baseCol, solidColor, baseAlphaScale);
                    }
                    if (mX1 > mX0 && centerColor.A > 0)
                    {
                        SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOffset, mX0, mX1, centerColor);
                    }
                    if (rLen > 0)
                    {
                        ShadeSolidSrcOverSpan(buffer, rowByteOffset, rX0, rLen,
                            ref Unsafe.Add(ref midRevRef, rOff), baseCol, solidColor, baseAlphaScale);
                    }
                    continue;
                }

                int qy = py < topBandEnd ? (py - outY0) : ((outY1 - 1) - py);
                int qRowOff = qy * q;

                if (lLen > 0)
                {
                    ShadeSolidSrcOverSpan(buffer, rowByteOffset, lX0, lLen,
                        ref Unsafe.Add(ref quadRef, qRowOff + lOff), baseCol, solidColor, baseAlphaScale);
                }

                if (mX1 > mX0)
                {
                    float midCov = Unsafe.Add(ref quadRef, qRowOff + (q - 1));
                    if (midCov > 0.002f)
                    {
                        Color mc = midCov >= 0.998f ? solidColor : baseCol.ScaleAlpha(midCov * opacity);
                        if (mc.A > 0) SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOffset, mX0, mX1, mc);
                    }
                }

                if (rLen > 0)
                {
                    int srcEnd = q - 1 - rOff;
                    for (int i = 0; i < rLen; i++)
                    {
                        Unsafe.Add(ref workRevRef, i) = Unsafe.Add(ref quadRef, qRowOff + (srcEnd - i));
                    }
                    ShadeSolidSrcOverSpan(buffer, rowByteOffset, rX0, rLen,
                        ref workRevRef, baseCol, solidColor, baseAlphaScale);
                }
            }

            return true;
        }
        finally
        {
            if (rentedQuad is not null) ArrayPool<float>.Shared.Return(rentedQuad);
            if (rentedTmp is not null) ArrayPool<float>.Shared.Return(rentedTmp);
            if (rentedOrig is not null) ArrayPool<float>.Shared.Return(rentedOrig);
        }
    }

    private static bool TryGetAxisAlignedUniformRoundRect(VectorPath path, out RectF rect, out float radius)
    {
        if (TryGetAxisAlignedRect(path, out rect))
        {
            radius = 0f;
            return true;
        }

        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        ReadOnlySpan<PointF> pts = path.PointsSpan;
        ReadOnlySpan<float> conics = path.ConicWeightsSpan;
        if (verbs.Length != 10 || pts.Length != 13 || conics.Length != 4)
        {
            rect = default;
            radius = 0f;
            return false;
        }

        if (verbs[0] != PathVerb.MoveTo ||
            verbs[1] != PathVerb.LineTo ||
            verbs[2] != PathVerb.ConicTo ||
            verbs[3] != PathVerb.LineTo ||
            verbs[4] != PathVerb.ConicTo ||
            verbs[5] != PathVerb.LineTo ||
            verbs[6] != PathVerb.ConicTo ||
            verbs[7] != PathVerb.LineTo ||
            verbs[8] != PathVerb.ConicTo ||
            verbs[9] != PathVerb.Close)
        {
            rect = default;
            radius = 0f;
            return false;
        }

        const float eps = 1e-3f;
        for (int i = 0; i < 4; i++)
        {
            if (MathF.Abs(conics[i] - QuarterCircleWeight) > eps)
            {
                rect = default;
                radius = 0f;
                return false;
            }
        }

        // Control points of the 4 quarter-circle conics are the exact 4 rectangle corners: TR(p2), BR(p5), BL(p8), TL(p11)
        float left = pts[11].X;
        float top = pts[11].Y;
        float right = pts[2].X;
        float bottom = pts[5].Y;
        if (right <= left || bottom <= top ||
            MathF.Abs(pts[8].X - left) > eps ||
            MathF.Abs(pts[5].X - right) > eps ||
            MathF.Abs(pts[2].Y - top) > eps ||
            MathF.Abs(pts[8].Y - bottom) > eps)
        {
            rect = default;
            radius = 0f;
            return false;
        }

        float r = pts[0].X - left;
        if (r < 0f ||
            MathF.Abs(pts[0].Y - top) > eps ||
            MathF.Abs(pts[1].X - (right - r)) > eps || MathF.Abs(pts[1].Y - top) > eps ||
            MathF.Abs(pts[3].X - right) > eps || MathF.Abs(pts[3].Y - (top + r)) > eps ||
            MathF.Abs(pts[4].X - right) > eps || MathF.Abs(pts[4].Y - (bottom - r)) > eps ||
            MathF.Abs(pts[6].X - (right - r)) > eps || MathF.Abs(pts[6].Y - bottom) > eps ||
            MathF.Abs(pts[7].X - (left + r)) > eps || MathF.Abs(pts[7].Y - bottom) > eps ||
            MathF.Abs(pts[9].X - left) > eps || MathF.Abs(pts[9].Y - (bottom - r)) > eps ||
            MathF.Abs(pts[10].X - left) > eps || MathF.Abs(pts[10].Y - (top + r)) > eps ||
            MathF.Abs(pts[12].X - (left + r)) > eps || MathF.Abs(pts[12].Y - top) > eps)
        {
            rect = default;
            radius = 0f;
            return false;
        }

        rect = new RectF(left, top, right - left, bottom - top);
        radius = r;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxBlur1DLeftDecalRightClamp(ReadOnlySpan<float> src, Span<float> dst, int r)
    {
        int len = src.Length;
        if (r <= 0)
        {
            src.CopyTo(dst);
            return;
        }

        ref float s = ref MemoryMarshal.GetReference(src);
        ref float d = ref MemoryMarshal.GetReference(dst);
        float inv = 1f / ((2 * r) + 1);
        float rightEdge = Unsafe.Add(ref s, len - 1);

        float sum = 0f;
        int initClamp = Math.Min(len - 1, r);
        for (int i = 0; i <= initClamp; i++) sum += Unsafe.Add(ref s, i);
        if (r > initClamp) sum += (r - initClamp) * rightEdge;

        for (int x = 0; x < len; x++)
        {
            Unsafe.Add(ref d, x) = sum * inv;
            int outIdx = x - r;
            if (outIdx >= 0) sum -= Unsafe.Add(ref s, outIdx);
            int inIdx = x + r + 1;
            sum += inIdx < len ? Unsafe.Add(ref s, inIdx) : rightEdge;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxBlurVerticalTopDecalBottomClamp(ReadOnlySpan<float> src, Span<float> dst, int q, int r, Span<float> sumSpan)
    {
        if (r <= 0)
        {
            src.CopyTo(dst);
            return;
        }

        sumSpan.Clear();
        ref float sBase = ref MemoryMarshal.GetReference(src);
        ref float dBase = ref MemoryMarshal.GetReference(dst);
        ref float sumRef = ref MemoryMarshal.GetReference(sumSpan);
        ref float botRow = ref Unsafe.Add(ref sBase, (q - 1) * q);

        float inv = 1f / ((2 * r) + 1);
        int simdW = Vector<float>.Count;
        var vInv = new Vector<float>(inv);

        int initClamp = Math.Min(q - 1, r);
        for (int sy = 0; sy <= initClamp; sy++)
        {
            ref float sRow = ref Unsafe.Add(ref sBase, sy * q);
            int x = 0;
            for (; x <= q - simdW; x += simdW)
            {
                Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x)) +
                                    Vector.LoadUnsafe(ref Unsafe.Add(ref sRow, x));
                Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
            }
            for (; x < q; x++) Unsafe.Add(ref sumRef, x) += Unsafe.Add(ref sRow, x);
        }
        if (r > initClamp)
        {
            float extra = r - initClamp;
            var vExtra = new Vector<float>(extra);
            int x = 0;
            for (; x <= q - simdW; x += simdW)
            {
                Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x)) +
                                    (Vector.LoadUnsafe(ref Unsafe.Add(ref botRow, x)) * vExtra);
                Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
            }
            for (; x < q; x++) Unsafe.Add(ref sumRef, x) += Unsafe.Add(ref botRow, x) * extra;
        }

        for (int y = 0; y < q; y++)
        {
            ref float dRow = ref Unsafe.Add(ref dBase, y * q);
            int outY = y - r;
            int inY = y + r + 1;
            ref float inRow = ref (inY < q ? ref Unsafe.Add(ref sBase, inY * q) : ref botRow);

            int x = 0;
            if (outY >= 0)
            {
                ref float outRow = ref Unsafe.Add(ref sBase, outY * q);
                for (; x <= q - simdW; x += simdW)
                {
                    Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                    Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                    acc += Vector.LoadUnsafe(ref Unsafe.Add(ref inRow, x)) -
                           Vector.LoadUnsafe(ref Unsafe.Add(ref outRow, x));
                    Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                }
                for (; x < q; x++)
                {
                    float acc = Unsafe.Add(ref sumRef, x);
                    Unsafe.Add(ref dRow, x) = acc * inv;
                    Unsafe.Add(ref sumRef, x) = acc + Unsafe.Add(ref inRow, x) - Unsafe.Add(ref outRow, x);
                }
            }
            else
            {
                for (; x <= q - simdW; x += simdW)
                {
                    Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                    Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                    acc += Vector.LoadUnsafe(ref Unsafe.Add(ref inRow, x));
                    Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                }
                for (; x < q; x++)
                {
                    float acc = Unsafe.Add(ref sumRef, x);
                    Unsafe.Add(ref dRow, x) = acc * inv;
                    Unsafe.Add(ref sumRef, x) = acc + Unsafe.Add(ref inRow, x);
                }
            }
        }
    }
}
