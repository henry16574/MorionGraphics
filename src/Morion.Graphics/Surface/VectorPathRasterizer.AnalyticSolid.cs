using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    private const int AnalyticMaxSingleBandFloats = 65536;

    [ThreadStatic]
    private static float[]? t_analyticDelta;
    [ThreadStatic]
    private static int[]? t_analyticMinX;
    [ThreadStatic]
    private static int[]? t_analyticMaxX;

    /// <summary>
    /// 純色 SrcOver 解析式有向面積抗鋸齒光柵化器（單遍邊緣潑灑 + 零值跳躍 SIMD 掃描線著色）：
    /// 免除邊緣陣列排序與 8× 子掃描線交點計算，於 L2 駐留條帶內精確計算解析覆蓋率，並在著色同時原地清零差分緩衝。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeSolidSrcOverAnalytic(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath transformed,
        Color baseColor,
        float opacity,
        bool isEvenOdd,
        RectF clipRect)
    {
        Color solidOpacityColor = opacity >= 0.999f ? baseColor : baseColor.ScaleAlpha(opacity);
        if (solidOpacityColor.A == 0) return;

        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> contours = t_flatContours ??= new List<(int, int, bool)>(16);
        transformed.FlattenInto(0.0625f, flatPts, contours);

        ReadOnlySpan<PointF> pts = CollectionsMarshal.AsSpan(flatPts);
        int contourCount = contours.Count;
        if (contourCount == 0 || pts.IsEmpty) return;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        bool anyPt = false;
        for (int c = 0; c < contourCount; c++)
        {
            (int start, int count, _) = contours[c];
            if (count < 2) continue;
            int end = start + count;
            for (int i = start; i < end; i++)
            {
                PointF p = pts[i];
                anyPt = true;
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        if (!anyPt) return;

        float clipL = MathF.Max(0f, clipRect.Left);
        float clipT = MathF.Max(0f, clipRect.Top);
        float clipR = MathF.Min(bufW, clipRect.Right);
        float clipB = MathF.Min(bufH, clipRect.Bottom);

        float bL = minX > clipL ? minX : clipL;
        float bT = minY > clipT ? minY : clipT;
        float bR = maxX < clipR ? maxX : clipR;
        float bB = maxY < clipB ? maxY : clipB;

        int x0 = Math.Max(0, (int)MathF.Floor(bL));
        int y0 = Math.Max(0, (int)MathF.Floor(bT));
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(bR));
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(bB));
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        int stride = rw + 1;
        int stripH = (long)stride * rh <= AnalyticMaxSingleBandFloats
            ? rh
            : Math.Clamp(AnalyticMaxSingleBandFloats / stride, 8, 64);

        int neededDelta = stride * stripH;
        float[] deltaBuf = t_analyticDelta is { Length: >= 0 } existing && existing.Length >= neededDelta
            ? existing
            : (t_analyticDelta = new float[neededDelta]);
        int[] minXBuf = t_analyticMinX is { Length: >= 0 } existingMin && existingMin.Length >= stripH
            ? existingMin
            : (t_analyticMinX = new int[stripH]);
        int[] maxXBuf = t_analyticMaxX is { Length: >= 0 } existingMax && existingMax.Length >= stripH
            ? existingMax
            : (t_analyticMaxX = new int[stripH]);

        ref float deltaBase = ref MemoryMarshal.GetArrayDataReference(deltaBuf);
        ref int minXRef = ref MemoryMarshal.GetArrayDataReference(minXBuf);
        ref int maxXRef = ref MemoryMarshal.GetArrayDataReference(maxXBuf);
        float baseAlphaScale = baseColor.A * opacity;

        for (int sy0 = 0; sy0 < rh; sy0 += stripH)
        {
            int stripRows = Math.Min(stripH, rh - sy0);
            int stripTopY = y0 + sy0;

            minXBuf.AsSpan(0, stripRows).Fill(rw);
            maxXBuf.AsSpan(0, stripRows).Fill(-1);

            for (int c = 0; c < contourCount; c++)
            {
                (int start, int count, _) = contours[c];
                if (count < 2) continue;
                int last = start + count - 1;
                for (int i = start; i < last; i++)
                {
                    PointF p0 = pts[i];
                    PointF p1 = pts[i + 1];
                    SplatEdgeIntoStrip(
                        ref deltaBase, ref minXRef, ref maxXRef,
                        stride, x0, rw, stripTopY, stripRows,
                        p0.X, p0.Y, p1.X, p1.Y);
                }
                PointF pLast = pts[last];
                PointF pFirst = pts[start];
                SplatEdgeIntoStrip(
                    ref deltaBase, ref minXRef, ref maxXRef,
                    stride, x0, rw, stripTopY, stripRows,
                    pLast.X, pLast.Y, pFirst.X, pFirst.Y);
            }

            ShadeAnalyticStripRows(
                buffer, bufW, x0, stripTopY, rw, stripRows, stride,
                ref deltaBase, ref minXRef, ref maxXRef,
                baseColor, solidOpacityColor, baseAlphaScale, isEvenOdd);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SplatEdgeIntoStrip(
        ref float deltaBase,
        ref int minXRef,
        ref int maxXRef,
        int stride,
        int x0,
        int rw,
        int stripTopY,
        int stripRows,
        float ax,
        float ay,
        float bx,
        float by)
    {
        float rawDy = by - ay;
        if (MathF.Abs(rawDy) <= 1e-5f) return;

        float topX, topY, botX, botY, dir;
        if (rawDy > 0f)
        {
            topX = ax; topY = ay;
            botX = bx; botY = by;
            dir = 1f;
        }
        else
        {
            topX = bx; topY = by;
            botX = ax; botY = ay;
            dir = -1f;
        }

        float stripBotY = stripTopY + stripRows;
        if (botY <= stripTopY || topY >= stripBotY) return;

        float invSlope = (botX - topX) / (botY - topY);
        float curY = topY;
        float curX = topX;
        if (curY < stripTopY)
        {
            curX += (stripTopY - curY) * invSlope;
            curY = stripTopY;
        }

        float endY = botY;
        float endX = botX;
        if (endY > stripBotY)
        {
            endX = topX + ((stripBotY - topY) * invSlope);
            endY = stripBotY;
        }

        int ry = (int)(curY - stripTopY);
        while (curY < endY && ry < stripRows)
        {
            float rowBottom = stripTopY + ry + 1f;
            float nextY = endY < rowBottom ? endY : rowBottom;
            float dy = nextY - curY;
            float nextX = nextY == endY ? endX : curX + (dy * invSlope);
            if (dy > 1e-6f)
            {
                SplatRowSegment(
                    ref Unsafe.Add(ref deltaBase, ry * stride),
                    ref Unsafe.Add(ref minXRef, ry),
                    ref Unsafe.Add(ref maxXRef, ry),
                    x0, rw, curX, nextX, dy * dir);
            }
            curY = nextY;
            curX = nextX;
            ry++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SplatRowSegment(
        ref float rowDelta,
        ref int minD,
        ref int maxD,
        int x0,
        int rw,
        float ax,
        float bx,
        float signedDy)
    {
        float lx0 = ax - x0;
        float lx1 = bx - x0;
        float xL = lx0 <= lx1 ? lx0 : lx1;
        float xR = lx0 <= lx1 ? lx1 : lx0;

        if (xL >= rw) return;

        if (xR <= 0f)
        {
            rowDelta += signedDy;
            if (minD > 0) minD = 0;
            if (maxD < 0) maxD = 0;
            return;
        }

        if (xL < 0f)
        {
            float leftDy = signedDy * (-xL / (xR - xL));
            rowDelta += leftDy;
            if (minD > 0) minD = 0;
            if (maxD < 0) maxD = 0;
            signedDy -= leftDy;
            xL = 0f;
        }

        if (xR > rw)
        {
            signedDy *= (rw - xL) / (xR - xL);
            xR = rw;
        }

        int px0 = (int)xL;
        if (px0 >= rw) return;

        if (px0 < minD) minD = px0;

        if (xR <= px0 + 1f)
        {
            float area = signedDy * ((px0 + 1f) - (0.5f * (xL + xR)));
            Unsafe.Add(ref rowDelta, px0) += area;
            Unsafe.Add(ref rowDelta, px0 + 1) += signedDy - area;
            if (px0 > maxD) maxD = px0;
            return;
        }

        float dx = xR - xL;
        float dyPerX = signedDy / dx;

        float firstDx = (px0 + 1f) - xL;
        float firstDy = firstDx * dyPerX;
        float firstArea = firstDy * (0.5f * firstDx);
        Unsafe.Add(ref rowDelta, px0) += firstArea;
        Unsafe.Add(ref rowDelta, px0 + 1) += firstDy - firstArea;

        int lastPx = (int)xR;
        if (lastPx == xR) lastPx--;
        if (lastPx >= rw) lastPx = rw - 1;

        float halfFull = 0.5f * dyPerX;
        for (int px = px0 + 1; px < lastPx; px++)
        {
            Unsafe.Add(ref rowDelta, px) += halfFull;
            Unsafe.Add(ref rowDelta, px + 1) += halfFull;
        }

        if (lastPx > px0)
        {
            float remDx = xR - lastPx;
            float remDy = signedDy - firstDy - ((lastPx - px0 - 1) * dyPerX);
            float remArea = remDy * (1f - (0.5f * remDx));
            Unsafe.Add(ref rowDelta, lastPx) += remArea;
            Unsafe.Add(ref rowDelta, lastPx + 1) += remDy - remArea;
        }

        if (lastPx > maxD) maxD = lastPx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeAnalyticCoverage(float w, bool isEvenOdd) =>
        isEvenOdd
            ? MathF.Abs(w - (2f * MathF.Round(w * 0.5f)))
            : MathF.Min(MathF.Abs(w), 1f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int SkipZeroDelta(ref float rowDelta, int rx, int maxD)
    {
        if (Avx512F.IsSupported)
        {
            Vector512<float> zero512 = Vector512<float>.Zero;
            while (rx + 15 <= maxD &&
                   Vector512.EqualsAll(Vector512.LoadUnsafe(ref Unsafe.Add(ref rowDelta, rx)), zero512))
            {
                rx += 16;
            }
        }
        if (Avx.IsSupported)
        {
            Vector256<float> zero256 = Vector256<float>.Zero;
            while (rx + 7 <= maxD &&
                   Avx.MoveMask(Avx.CompareEqual(Vector256.LoadUnsafe(ref Unsafe.Add(ref rowDelta, rx)), zero256)) == 0xFF)
            {
                rx += 8;
            }
        }
        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> zero128 = Vector128<float>.Zero;
            while (rx + 3 <= maxD &&
                   Vector128.EqualsAll(Vector128.LoadUnsafe(ref Unsafe.Add(ref rowDelta, rx)), zero128))
            {
                rx += 4;
            }
        }
        while (rx <= maxD && Unsafe.Add(ref rowDelta, rx) == 0f)
        {
            rx++;
        }
        return rx;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ShadeAnalyticStripRows(
        byte[] buffer,
        int bufW,
        int x0,
        int stripTopY,
        int rw,
        int stripRows,
        int stride,
        ref float deltaBase,
        ref int minXRef,
        ref int maxXRef,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale,
        bool isEvenOdd)
    {
        int rowStrideBytes = bufW << 2;
        byte sr = baseColor.R, sg = baseColor.G, sb = baseColor.B;
        int sa = solidOpacityColor.A;
        int inv = 255 - sa;
        int srPremul = (solidOpacityColor.R * sa) + 128;
        int sgPremul = (solidOpacityColor.G * sa) + 128;
        int sbPremul = (solidOpacityColor.B * sa) + 128;
        uint srcPacked = solidOpacityColor.R | ((uint)solidOpacityColor.G << 8) | ((uint)solidOpacityColor.B << 16) | ((uint)sa << 24);
        ulong qPremul = (uint)srPremul | ((uint)sgPremul << 16) | ((ulong)(uint)sbPremul << 32);

        bool isOpaque = sa == 255;
        Vector512<uint> vFill512 = Vector512.Create(srcPacked);
        Vector256<uint> vFill256 = Vector256.Create(srcPacked);
        Vector128<uint> vFill128 = Vector128.Create(srcPacked);

        Vector512<uint> vAlphaMask512 = Vector512.Create(0xFF000000u);
        Vector512<byte> vZero512 = Vector512<byte>.Zero;
        Vector512<ushort> vSrcPremul512 = Vector512.Create(qPremul).AsUInt16();
        Vector512<ushort> vInv512 = Vector512.Create((ushort)inv);

        Vector256<byte> vAlphaMask256 = Vector256.Create(0xFF000000u).AsByte();
        Vector256<byte> vRgbMask256 = Vector256.Create(0x00FFFFFFu).AsByte();
        Vector256<byte> vAllFF256 = Vector256.Create((byte)0xFF);
        Vector256<byte> vZero256 = Vector256<byte>.Zero;
        Vector256<ushort> vSrcPremul256 = Vector256.Create(qPremul).AsUInt16();
        Vector256<ushort> vInv256 = Vector256.Create((ushort)inv);

        Vector128<byte> vAlphaMask128 = Vector128.Create(0xFF000000u).AsByte();
        Vector128<ushort> vSrcPremul128 = Vector128.Create(qPremul).AsUInt16();
        Vector128<ushort> vInv128 = Vector128.Create((ushort)inv);

        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);

        for (int r = 0; r < stripRows; r++)
        {
            int maxD = Unsafe.Add(ref maxXRef, r);
            int minD = Unsafe.Add(ref minXRef, r);
            if (maxD < minD) continue;

            ref float rowDelta = ref Unsafe.Add(ref deltaBase, r * stride);
            int rowByteOff = (stripTopY + r) * rowStrideBytes;
            float w = 0f;
            int rx = minD;
            bool consumedTail = false;

            while (rx <= maxD)
            {
                float d = Unsafe.Add(ref rowDelta, rx);
                if (d != 0f)
                {
                    w += d;
                    Unsafe.Add(ref rowDelta, rx) = 0f;
                }

                float cov = ComputeAnalyticCoverage(w, isEvenOdd);
                if (cov <= 0.002f)
                {
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    continue;
                }

                if (cov >= 0.998f)
                {
                    int spanStart = rx;
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    if (rx > maxD)
                    {
                        float tailD = Unsafe.Add(ref rowDelta, maxD + 1);
                        if (tailD != 0f)
                        {
                            w += tailD;
                            Unsafe.Add(ref rowDelta, maxD + 1) = 0f;
                        }
                        consumedTail = true;
                        float tailCov = ComputeAnalyticCoverage(w, isEvenOdd);
                        if (tailCov >= 0.998f)
                        {
                            BlendSolidSpanHoisted(
                                buffer, ref bufBase, rowByteOff, x0 + spanStart, x0 + rw,
                                solidOpacityColor, isOpaque, srcPacked, srPremul, sgPremul, sbPremul, inv,
                                vFill512, vFill256, vFill128,
                                vAlphaMask512, vZero512, vSrcPremul512, vInv512,
                                vAlphaMask256, vRgbMask256, vAllFF256, vZero256, vSrcPremul256, vInv256,
                                vAlphaMask128, vSrcPremul128, vInv128);
                            break;
                        }

                        BlendSolidSpanHoisted(
                            buffer, ref bufBase, rowByteOff, x0 + spanStart, x0 + maxD + 1,
                            solidOpacityColor, isOpaque, srcPacked, srPremul, sgPremul, sbPremul, inv,
                            vFill512, vFill256, vFill128,
                            vAlphaMask512, vZero512, vSrcPremul512, vInv512,
                            vAlphaMask256, vRgbMask256, vAllFF256, vZero256, vSrcPremul256, vInv256,
                            vAlphaMask128, vSrcPremul128, vInv128);
                        if (maxD + 1 < rw && tailCov > 0.002f)
                        {
                            int tailSa = (int)((tailCov * baseAlphaScale) + 0.5f);
                            if (tailSa > 0)
                            {
                                if (tailSa > 255) tailSa = 255;
                                SoftwareGraphicsRasterizer.BlendSolidSpan(
                                    buffer, rowByteOff, x0 + maxD + 1, x0 + rw, new Color(sr, sg, sb, (byte)tailSa));
                            }
                        }
                        break;
                    }

                    BlendSolidSpanHoisted(
                        buffer, ref bufBase, rowByteOff, x0 + spanStart, x0 + rx,
                        solidOpacityColor, isOpaque, srcPacked, srPremul, sgPremul, sbPremul, inv,
                        vFill512, vFill256, vFill128,
                        vAlphaMask512, vZero512, vSrcPremul512, vInv512,
                        vAlphaMask256, vRgbMask256, vAllFF256, vZero256, vSrcPremul256, vInv256,
                        vAlphaMask128, vSrcPremul128, vInv128);
                    continue;
                }

                if (rx < maxD && Unsafe.Add(ref rowDelta, rx + 1) == 0f)
                {
                    int spanStart = rx;
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    int saPart = (int)((cov * baseAlphaScale) + 0.5f);
                    if (saPart > 0)
                    {
                        if (saPart > 255) saPart = 255;
                        SoftwareGraphicsRasterizer.BlendSolidSpan(
                            buffer, rowByteOff, x0 + spanStart, x0 + rx, new Color(sr, sg, sb, (byte)saPart));
                    }
                    continue;
                }

                BlendCoveragePixelScalar(buffer, rowByteOff, x0 + rx, cov, sr, sg, sb, baseAlphaScale);
                rx++;
            }

            if (!consumedTail)
            {
                float tailD = Unsafe.Add(ref rowDelta, maxD + 1);
                if (tailD != 0f)
                {
                    w += tailD;
                    Unsafe.Add(ref rowDelta, maxD + 1) = 0f;
                }
                if (maxD + 1 < rw)
                {
                    float tailCov = ComputeAnalyticCoverage(w, isEvenOdd);
                    if (tailCov >= 0.998f)
                    {
                        BlendSolidSpanHoisted(
                            buffer, ref bufBase, rowByteOff, x0 + maxD + 1, x0 + rw,
                            solidOpacityColor, isOpaque, srcPacked, srPremul, sgPremul, sbPremul, inv,
                            vFill512, vFill256, vFill128,
                            vAlphaMask512, vZero512, vSrcPremul512, vInv512,
                            vAlphaMask256, vRgbMask256, vAllFF256, vZero256, vSrcPremul256, vInv256,
                            vAlphaMask128, vSrcPremul128, vInv128);
                    }
                    else if (tailCov > 0.002f)
                    {
                        int tailSa = (int)((tailCov * baseAlphaScale) + 0.5f);
                        if (tailSa > 0)
                        {
                            if (tailSa > 255) tailSa = 255;
                            SoftwareGraphicsRasterizer.BlendSolidSpan(
                                buffer, rowByteOff, x0 + maxD + 1, x0 + rw, new Color(sr, sg, sb, (byte)tailSa));
                        }
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void BlendSolidSpanHoisted(
        byte[] buffer,
        ref byte bufBase,
        int rowByteOff,
        int xStart,
        int xEnd,
        Color solidOpacityColor,
        bool isOpaque,
        uint srcPacked,
        int srPremul,
        int sgPremul,
        int sbPremul,
        int inv,
        Vector512<uint> vFill512,
        Vector256<uint> vFill256,
        Vector128<uint> vFill128,
        Vector512<uint> vAlphaMask512,
        Vector512<byte> vZero512,
        Vector512<ushort> vSrcPremul512,
        Vector512<ushort> vInv512,
        Vector256<byte> vAlphaMask256,
        Vector256<byte> vRgbMask256,
        Vector256<byte> vAllFF256,
        Vector256<byte> vZero256,
        Vector256<ushort> vSrcPremul256,
        Vector256<ushort> vInv256,
        Vector128<byte> vAlphaMask128,
        Vector128<ushort> vSrcPremul128,
        Vector128<ushort> vInv128)
    {
        int count = xEnd - xStart;
        if (count <= 0) return;

        ref byte dstRef = ref Unsafe.Add(ref bufBase, rowByteOff + (xStart << 2));
        int idx = 0;

        if (isOpaque)
        {
            if (BitConverter.IsLittleEndian)
            {
                if (Avx512F.IsSupported && count >= 16)
                {
                    int end16 = count - 15;
                    for (; idx < end16; idx += 16)
                    {
                        vFill512.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, idx << 2)));
                    }
                }
                if (Avx2.IsSupported && idx + 8 <= count)
                {
                    int end8 = count - 7;
                    for (; idx < end8; idx += 8)
                    {
                        vFill256.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, idx << 2)));
                    }
                }
                if (Vector128.IsHardwareAccelerated && idx + 4 <= count)
                {
                    int end4 = count - 3;
                    for (; idx < end4; idx += 4)
                    {
                        vFill128.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstRef, idx << 2)));
                    }
                }
            }
            for (; idx < count; idx++)
            {
                int di = rowByteOff + ((xStart + idx) << 2);
                Unsafe.Add(ref bufBase, di) = solidOpacityColor.R;
                Unsafe.Add(ref bufBase, di + 1) = solidOpacityColor.G;
                Unsafe.Add(ref bufBase, di + 2) = solidOpacityColor.B;
                Unsafe.Add(ref bufBase, di + 3) = 255;
            }
            return;
        }

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && count >= 16)
        {
            int end16 = count - 15;
            for (; idx < end16; idx += 16)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                Vector512<byte> dst = Vector512.LoadUnsafe(ref p);
                if (!Vector512.EqualsAll(Avx512F.And(dst.AsUInt32(), vAlphaMask512), vAlphaMask512))
                {
                    SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOff, xStart + idx, xEnd, solidOpacityColor);
                    return;
                }
                Vector512<ushort> lo = Avx512BW.Add(vSrcPremul512, Avx512BW.MultiplyLow(Avx512BW.UnpackLow(dst, vZero512).AsUInt16(), vInv512));
                lo = Avx512BW.ShiftRightLogical(Avx512BW.Add(lo, Avx512BW.ShiftRightLogical(lo, 8)), 8);
                Vector512<ushort> hi = Avx512BW.Add(vSrcPremul512, Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(dst, vZero512).AsUInt16(), vInv512));
                hi = Avx512BW.ShiftRightLogical(Avx512BW.Add(hi, Avx512BW.ShiftRightLogical(hi, 8)), 8);
                Avx512F.Or(Avx512BW.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()).AsUInt32(), vAlphaMask512).AsByte().StoreUnsafe(ref p);
            }
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && count - idx >= 8)
        {
            int end8 = count - 7;
            for (; idx < end8; idx += 8)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                Vector256<byte> dst = Vector256.LoadUnsafe(ref p);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(dst, vRgbMask256), vAllFF256)) != -1)
                {
                    SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOff, xStart + idx, xEnd, solidOpacityColor);
                    return;
                }
                Vector256<ushort> lo = Avx2.Add(vSrcPremul256, Avx2.MultiplyLow(Avx2.UnpackLow(dst, vZero256).AsUInt16(), vInv256));
                lo = Avx2.ShiftRightLogical(Avx2.Add(lo, Avx2.ShiftRightLogical(lo, 8)), 8);
                Vector256<ushort> hi = Avx2.Add(vSrcPremul256, Avx2.MultiplyLow(Avx2.UnpackHigh(dst, vZero256).AsUInt16(), vInv256));
                hi = Avx2.ShiftRightLogical(Avx2.Add(hi, Avx2.ShiftRightLogical(hi, 8)), 8);
                Avx2.Or(Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()), vAlphaMask256).StoreUnsafe(ref p);
            }
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count - idx >= 4)
        {
            Vector128<uint> vAlphaMaskU = vAlphaMask128.AsUInt32();
            int end4 = count - 3;
            for (; idx < end4; idx += 4)
            {
                ref byte p = ref Unsafe.Add(ref dstRef, idx << 2);
                Vector128<byte> dst = Vector128.LoadUnsafe(ref p);
                if (!Vector128.EqualsAll(dst.AsUInt32() & vAlphaMaskU, vAlphaMaskU))
                {
                    SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOff, xStart + idx, xEnd, solidOpacityColor);
                    return;
                }
                // Guaranteed [0..255]: max = 255*sa + 128 + 255*(255-sa) = 65153 -> (65153 + 254) >> 8 = 255.
                Vector128<ushort> lo = vSrcPremul128 + (Vector128.WidenLower(dst) * vInv128);
                lo = (lo + (lo >> 8)) >> 8;
                Vector128<ushort> hi = vSrcPremul128 + (Vector128.WidenUpper(dst) * vInv128);
                hi = (hi + (hi >> 8)) >> 8;
                (Vector128.Narrow(lo, hi) | vAlphaMask128).StoreUnsafe(ref p);
            }
        }

        for (; idx < count; idx++)
        {
            int di = rowByteOff + ((xStart + idx) << 2);
            if (Unsafe.Add(ref bufBase, di + 3) != 255)
            {
                SoftwareGraphicsRasterizer.BlendSolidSpan(buffer, rowByteOff, xStart + idx, xEnd, solidOpacityColor);
                return;
            }
            int rr = srPremul + (Unsafe.Add(ref bufBase, di) * inv);
            int gg = sgPremul + (Unsafe.Add(ref bufBase, di + 1) * inv);
            int bb = sbPremul + (Unsafe.Add(ref bufBase, di + 2) * inv);
            Unsafe.Add(ref bufBase, di) = (byte)((rr + (rr >> 8)) >> 8);
            Unsafe.Add(ref bufBase, di + 1) = (byte)((gg + (gg >> 8)) >> 8);
            Unsafe.Add(ref bufBase, di + 2) = (byte)((bb + (bb >> 8)) >> 8);
        }
    }
}
