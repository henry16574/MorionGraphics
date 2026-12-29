// Ported from dav1d 1.4.1 src/ipred_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1IntraPrediction
{
    private static int GetFilterStrength(int wh, int angle, bool isSm)
    {
        if (isSm)
        {
            if (wh <= 8) return angle >= 64 ? 2 : angle >= 40 ? 1 : 0;
            if (wh <= 16) return angle >= 48 ? 2 : angle >= 20 ? 1 : 0;
            if (wh <= 24) return angle >= 4 ? 3 : 0;
            return 3;
        }
        if (wh <= 8) return angle >= 56 ? 1 : 0;
        if (wh <= 16) return angle >= 40 ? 1 : 0;
        if (wh <= 24) return angle >= 32 ? 3 : angle >= 16 ? 2 : angle >= 8 ? 1 : 0;
        if (wh <= 32) return angle >= 32 ? 3 : angle >= 4 ? 2 : 1;
        return 3;
    }

    private static bool GetUpsample(int wh, int angle, bool isSm) =>
        angle < 40 && wh <= (16 >> (isSm ? 1 : 0));

    private static void FilterEdge(Span<int> outBuf, int outOff, int sz, int limFrom, int limTo, ReadOnlySpan<int> inBuf, int inOff, int from, int to, int strength)
    {
        ReadOnlySpan<byte> k = strength switch
        {
            1 => [0, 4, 8, 4, 0],
            2 => [0, 5, 6, 5, 0],
            _ => [2, 4, 4, 4, 2]
        };
        int i = 0;
        for (; i < Math.Min(sz, limFrom); i++)
            outBuf[outOff + i] = inBuf[inOff + Math.Clamp(i, from, to - 1)];
        for (; i < Math.Min(sz, limTo); i++)
        {
            int s = 0;
            for (int j = 0; j < 5; j++)
                s += inBuf[inOff + Math.Clamp(i - 2 + j, from, to - 1)] * k[j];
            outBuf[outOff + i] = (s + 8) >> 4;
        }
        for (; i < sz; i++)
            outBuf[outOff + i] = inBuf[inOff + Math.Clamp(i, from, to - 1)];
    }

    private static void UpsampleEdge(Span<int> outBuf, int outOff, int hsz, ReadOnlySpan<int> inBuf, int inOff, int from, int to, int maxSample)
    {
        int i = 0;
        for (; i < hsz - 1; i++)
        {
            outBuf[outOff + (i * 2)] = inBuf[inOff + Math.Clamp(i, from, to - 1)];
            int s = (-inBuf[inOff + Math.Clamp(i - 1, from, to - 1)])
                  + (9 * inBuf[inOff + Math.Clamp(i, from, to - 1)])
                  + (9 * inBuf[inOff + Math.Clamp(i + 1, from, to - 1)])
                  - inBuf[inOff + Math.Clamp(i + 2, from, to - 1)];
            outBuf[outOff + (i * 2) + 1] = Av1Constants.ClipBitDepth((s + 8) >> 4, maxSample);
        }
        outBuf[outOff + (i * 2)] = inBuf[inOff + Math.Clamp(i, from, to - 1)];
    }

    private static void PredictZ1<TPixel>(
        Span<TPixel> dst, int dstOff, int stride, scoped ReadOnlySpan<int> tlBuf, int tl,
        int w, int h, int angle, bool isSm, bool enableEdgeFilter, int maxSample)
        where TPixel : unmanaged
    {
        int dx = Av1Tables.DrIntraDerivative[angle >> 1];
        Span<int> topOut = stackalloc int[130];
        bool up = enableEdgeFilter && GetUpsample(w + h, 90 - angle, isSm);
        scoped ReadOnlySpan<int> top;
        int topOff, maxBaseX;
        if (up)
        {
            UpsampleEdge(topOut, 0, w + h, tlBuf, tl + 1, -1, w + Math.Min(w, h), maxSample);
            top = topOut; topOff = 0;
            maxBaseX = (2 * (w + h)) - 2;
            dx <<= 1;
        }
        else
        {
            int str = enableEdgeFilter ? GetFilterStrength(w + h, 90 - angle, isSm) : 0;
            if (str > 0)
            {
                FilterEdge(topOut, 0, w + h, 0, w + h, tlBuf, tl + 1, -1, w + Math.Min(w, h), str);
                top = topOut; topOff = 0;
                maxBaseX = w + h - 1;
            }
            else
            {
                top = tlBuf; topOff = tl + 1;
                maxBaseX = w + Math.Min(w, h) - 1;
            }
        }

        int inc = up ? 2 : 1;
        if (typeof(TPixel) == typeof(byte) && maxSample == 255 && (Avx2.IsSupported || (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)))
        {
            unsafe
            {
                fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
                fixed (int* pTop = top)
                {
                    int availTop = Math.Max(0, top.Length - topOff);
                    if (Avx2.IsSupported)
                        PredictZ1ByteAvx2(pDst + dstOff, stride, pTop + topOff, Math.Min(availTop, maxBaseX + 1), maxBaseX, w, h, dx, inc);
                    else
                        PredictZ1ByteVector128(pDst + dstOff, stride, pTop + topOff, Math.Min(availTop, maxBaseX + 1), maxBaseX, w, h, dx, inc);
                }
            }
            return;
        }
        for (int y = 0, xpos = dx; y < h; y++, xpos += dx)
        {
            int frac = xpos & 0x3E;
            int ro = dstOff + (y * stride);
            for (int x = 0, bx = xpos >> 6; x < w; x++, bx += inc)
            {
                if (bx < maxBaseX)
                {
                    int v = (top[topOff + bx] * (64 - frac)) + (top[topOff + bx + 1] * frac);
                    WritePx(dst, ro + x, (v + 32) >> 6);
                }
                else
                {
                    int edge = top[topOff + maxBaseX];
                    for (; x < w; x++) WritePx(dst, ro + x, edge);
                    break;
                }
            }
        }
    }

    private static void PredictZ2<TPixel>(
        Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> tlBuf, int tl,
        int w, int h, int angle, int maxW, int maxH, bool isSm, bool enableEdgeFilter, int maxSample)
        where TPixel : unmanaged
    {
        int dy = Av1Tables.DrIntraDerivative[(angle - 90) >> 1];
        int dx = Av1Tables.DrIntraDerivative[(180 - angle) >> 1];
        bool upLeft = enableEdgeFilter && GetUpsample(w + h, 180 - angle, isSm);
        bool upAbove = enableEdgeFilter && GetUpsample(w + h, angle - 90, isSm);

        Span<int> edge = stackalloc int[129];
        const int etl = 64;
        if (upAbove)
        {
            UpsampleEdge(edge, etl, w + 1, tlBuf, tl, 0, w + 1, maxSample);
            dx <<= 1;
        }
        else
        {
            int str = enableEdgeFilter ? GetFilterStrength(w + h, angle - 90, isSm) : 0;
            if (str > 0) FilterEdge(edge, etl + 1, w, 0, maxW, tlBuf, tl + 1, -1, w, str);
            else tlBuf.Slice(tl + 1, w).CopyTo(edge.Slice(etl + 1, w));
        }

        if (upLeft)
        {
            UpsampleEdge(edge, etl - (h * 2), h + 1, tlBuf, tl - h, 0, h + 1, maxSample);
            dy <<= 1;
        }
        else
        {
            int str = enableEdgeFilter ? GetFilterStrength(w + h, 180 - angle, isSm) : 0;
            if (str > 0) FilterEdge(edge, etl - h, h, h - maxH, h, tlBuf, tl - h, 0, h + 1, str);
            else tlBuf.Slice(tl - h, h).CopyTo(edge.Slice(etl - h, h));
        }
        edge[etl] = tlBuf[tl];

        if (typeof(TPixel) == typeof(byte) && maxSample == 255 && (Avx2.IsSupported || (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)))
        {
            unsafe
            {
                fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
                fixed (int* pEdge = edge)
                {
                    int leftStart = etl - (upLeft ? h * 2 : h);
                    int topEnd = etl + (upAbove ? w * 2 : w);
                    if (Avx2.IsSupported)
                        PredictZ2ByteAvx2(pDst + dstOff, stride, pEdge, etl, leftStart, topEnd, w, h, dx, dy, upAbove, upLeft);
                    else
                        PredictZ2ByteVector128(pDst + dstOff, stride, pEdge, etl, leftStart, topEnd, w, h, dx, dy, upAbove, upLeft);
                }
            }
            return;
        }
        int incX = upAbove ? 2 : 1;
        int leftIdx = etl - (upLeft ? 2 : 1);
        int initX = ((upAbove ? 2 : 1) << 6) - dx;
        for (int y = 0, xpos = initX; y < h; y++, xpos -= dx)
        {
            int bx = xpos >> 6;
            int fx = xpos & 0x3E;
            int ro = dstOff + (y * stride);
            int ypos = (y << (6 + (upLeft ? 1 : 0))) - dy;
            for (int x = 0; x < w; x++, bx += incX, ypos -= dy)
            {
                int v;
                if (bx >= 0)
                {
                    v = (edge[etl + bx] * (64 - fx)) + (edge[etl + bx + 1] * fx);
                }
                else
                {
                    int by = ypos >> 6;
                    int fy = ypos & 0x3E;
                    v = (edge[leftIdx - by] * (64 - fy)) + (edge[leftIdx - by - 1] * fy);
                }
                WritePx(dst, ro + x, (v + 32) >> 6);
            }
        }
    }

    private static void PredictZ3<TPixel>(
        Span<TPixel> dst, int dstOff, int stride, scoped ReadOnlySpan<int> tlBuf, int tl,
        int w, int h, int angle, bool isSm, bool enableEdgeFilter, int maxSample)
        where TPixel : unmanaged
    {
        int dy = Av1Tables.DrIntraDerivative[(270 - angle) >> 1];
        Span<int> leftOut = stackalloc int[128];
        bool up = enableEdgeFilter && GetUpsample(w + h, angle - 180, isSm);
        scoped ReadOnlySpan<int> left;
        int leftBase, maxBaseY;
        if (up)
        {
            UpsampleEdge(leftOut, 0, w + h, tlBuf, tl - (w + h), Math.Max(w - h, 0), w + h + 1, maxSample);
            left = leftOut; leftBase = (2 * (w + h)) - 2;
            maxBaseY = leftBase;
            dy <<= 1;
        }
        else
        {
            int str = enableEdgeFilter ? GetFilterStrength(w + h, angle - 180, isSm) : 0;
            if (str > 0)
            {
                FilterEdge(leftOut, 0, w + h, 0, w + h, tlBuf, tl - (w + h), Math.Max(w - h, 0), w + h + 1, str);
                left = leftOut; leftBase = w + h - 1;
                maxBaseY = leftBase;
            }
            else
            {
                left = tlBuf; leftBase = tl - 1;
                maxBaseY = h + Math.Min(w, h) - 1;
            }
        }

        int inc = up ? 2 : 1;
        if (typeof(TPixel) == typeof(byte) && maxSample == 255)
        {
            unsafe
            {
                fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
                fixed (int* pLeft = left)
                {
                    PredictZ3ByteFast(pDst + dstOff, stride, pLeft, leftBase, maxBaseY, w, h, dy, inc);
                }
            }
            return;
        }
        for (int x = 0, ypos = dy; x < w; x++, ypos += dy)
        {
            int frac = ypos & 0x3E;
            for (int y = 0, by = ypos >> 6; y < h; y++, by += inc)
            {
                if (by < maxBaseY)
                {
                    int v = (left[leftBase - by] * (64 - frac)) + (left[leftBase - by - 1] * frac);
                    WritePx(dst, dstOff + (y * stride) + x, (v + 32) >> 6);
                }
                else
                {
                    int edge = left[leftBase - maxBaseY];
                    for (; y < h; y++) WritePx(dst, dstOff + (y * stride) + x, edge);
                    break;
                }
            }
        }
    }

    private static void PredictFilterIntra<TPixel>(
        Span<TPixel> dst, int dstOff, int stride, ReadOnlySpan<int> tlBuf, int tlIdx,
        int w, int h, int filtIdx, int maxSample)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte) && maxSample == 255)
        {
            unsafe
            {
                fixed (byte* pDst = &Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(dst)))
                fixed (int* pTl = tlBuf)
                {
                    PredictFilterIntraByteFast(pDst + dstOff, stride, pTl, tlIdx, w, h, filtIdx);
                }
            }
            return;
        }
        ReadOnlySpan<sbyte> flt = Av1Tables.FilterIntraTaps.Slice(filtIdx * 64, 64);
        for (int y = 0; y < h; y += 2)
        {
            int rowBase = dstOff + (y * stride);
            for (int x = 0; x < w; x += 4)
            {
                int p0 = x == 0
                    ? (y == 0 ? tlBuf[tlIdx] : tlBuf[tlIdx - y])
                    : (y == 0 ? tlBuf[tlIdx + x] : ReadPx(dst, rowBase - stride + x - 1));
                int p1, p2, p3, p4;
                if (y == 0)
                {
                    p1 = tlBuf[tlIdx + 1 + x]; p2 = tlBuf[tlIdx + 2 + x];
                    p3 = tlBuf[tlIdx + 3 + x]; p4 = tlBuf[tlIdx + 4 + x];
                }
                else
                {
                    p1 = ReadPx(dst, rowBase - stride + x); p2 = ReadPx(dst, rowBase - stride + x + 1);
                    p3 = ReadPx(dst, rowBase - stride + x + 2); p4 = ReadPx(dst, rowBase - stride + x + 3);
                }
                int p5, p6;
                if (x == 0)
                {
                    p5 = tlBuf[tlIdx - y - 1];
                    p6 = tlBuf[tlIdx - y - 2];
                }
                else
                {
                    p5 = ReadPx(dst, rowBase + x - 1);
                    p6 = ReadPx(dst, rowBase + stride + x - 1);
                }

                int fi = 0;
                for (int yy = 0; yy < 2; yy++)
                {
                    int ro = rowBase + (yy * stride) + x;
                    for (int xx = 0; xx < 4; xx++, fi++)
                    {
                        int acc = (flt[fi] * p0) + (flt[fi + 8] * p1) + (flt[fi + 16] * p2) + (flt[fi + 24] * p3)
                                + (flt[fi + 32] * p4) + (flt[fi + 40] * p5) + (flt[fi + 48] * p6);
                        WritePx(dst, ro + xx, Av1Constants.ClipBitDepth((acc + 8) >> 4, maxSample));
                    }
                }
            }
        }
    }
}
