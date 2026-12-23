using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1IntraPrediction
{
    /// <summary>8-bit AVX2/SSE2 方向性預測 Z1（角度 &lt; 90°，16 px / 8 px 向量化 + 4×4 零 stackalloc 快路徑）。</summary>
    [SkipLocalsInit]
    private static void PredictZ1ByteAvx2(
        byte* dst, int stride, int* pTop, int topCount, int maxBaseX, int w, int h, int dx, int inc)
    {
        if (w < 8)
        {
            byte edgeSmall = (byte)pTop[maxBaseX];
            for (int y = 0, xpos = dx; y < h; y++, xpos += dx)
            {
                byte* row = dst + (y * stride);
                int frac = xpos & 0x3E;
                int invFrac = 64 - frac;
                for (int x = 0, bx = xpos >> 6; x < w; x++, bx += inc)
                {
                    if (bx < maxBaseX)
                    {
                        row[x] = (byte)(((pTop[bx] * invFrac) + (pTop[bx + 1] * frac) + 32) >> 6);
                    }
                    else
                    {
                        Unsafe.InitBlockUnaligned(row + x, edgeSmall, (uint)(w - x));
                        break;
                    }
                }
            }
            return;
        }

        byte* topB = stackalloc byte[256];
        int copyN = Math.Clamp(topCount, 0, 255);
        for (int i = 0; i < copyN; i++)
            topB[i] = (byte)pTop[i];
        int safeEdgeIdx = Math.Clamp(maxBaseX, 0, Math.Max(0, copyN - 1));
        byte edge = copyN > 0 ? topB[safeEdgeIdx] : (byte)128;
        Vector256<short> v32 = Vector256.Create((short)32);
        Vector128<short> v32_128 = v32.GetLower();

        for (int y = 0, xpos = dx; y < h; y++, xpos += dx)
        {
            byte* row = dst + (y * stride);
            int frac = xpos & 0x3E;
            int invFrac = 64 - frac;
            int bx = xpos >> 6;
            int x = 0;

            if (inc == 1)
            {
                Vector256<short> vFrac = Vector256.Create((short)frac);
                Vector256<short> vInv = Vector256.Create((short)invFrac);
                for (; x + 16 <= w && bx + 16 <= maxBaseX; x += 16, bx += 16)
                {
                    Vector256<short> a = Avx2.ConvertToVector256Int16(topB + bx);
                    Vector256<short> b = Avx2.ConvertToVector256Int16(topB + bx + 1);
                    Vector256<short> s = Avx2.ShiftRightArithmetic(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, vInv), Avx2.MultiplyLow(b, vFrac)), v32), 6);
                    Sse2.Store(row + x, PackLow16ToByte(s));
                }
                if (x + 8 <= w && bx + 8 <= maxBaseX)
                {
                    Vector128<short> a = Sse41.ConvertToVector128Int16(topB + bx);
                    Vector128<short> b = Sse41.ConvertToVector128Int16(topB + bx + 1);
                    Vector128<short> s = Sse2.ShiftRightArithmetic(
                        Sse2.Add(Sse2.Add(Sse2.MultiplyLow(a, vInv.GetLower()), Sse2.MultiplyLow(b, vFrac.GetLower())), v32_128), 6);
                    Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
                    x += 8;
                    bx += 8;
                }
            }

            for (; x < w; x++, bx += inc)
            {
                if (bx < maxBaseX)
                {
                    row[x] = (byte)(((topB[bx] * invFrac) + (topB[bx + 1] * frac) + 32) >> 6);
                }
                else
                {
                    Unsafe.InitBlockUnaligned(row + x, edge, (uint)(w - x));
                    break;
                }
            }
        }
    }

    /// <summary>8-bit AVX2/SSE2 方向性預測 Z2（角度 90°..180°，連續上方區段 16 px / 8 px 向量化 + 4×4 零 stackalloc 快路徑）。</summary>
    [SkipLocalsInit]
    private static void PredictZ2ByteAvx2(
        byte* dst, int stride, int* edgeInt, int etl, int leftStart, int topEnd,
        int w, int h, int dx, int dy, bool upAbove, bool upLeft)
    {
        int incX = upAbove ? 2 : 1;
        int leftIdx = etl - (upLeft ? 2 : 1);
        int initX = ((upAbove ? 2 : 1) << 6) - dx;
        int shiftY = 6 + (upLeft ? 1 : 0);

        if (w < 8)
        {
            for (int y = 0, xpos = initX; y < h; y++, xpos -= dx)
            {
                byte* row = dst + (y * stride);
                int bx = xpos >> 6;
                int fx = xpos & 0x3E;
                int invFx = 64 - fx;
                int ypos = (y << shiftY) - dy;
                int x = 0;

                for (; x < w && bx < 0; x++, bx += incX, ypos -= dy)
                {
                    int by = ypos >> 6;
                    int fy = ypos & 0x3E;
                    row[x] = (byte)(((edgeInt[leftIdx - by] * (64 - fy)) + (edgeInt[leftIdx - by - 1] * fy) + 32) >> 6);
                }
                for (; x < w; x++, bx += incX)
                    row[x] = (byte)(((edgeInt[etl + bx] * invFx) + (edgeInt[etl + bx + 1] * fx) + 32) >> 6);
            }
            return;
        }

        byte* edgeB = stackalloc byte[256];
        int copyFrom = Math.Max(0, leftStart - 2);
        int copyTo = Math.Min(128, topEnd);
        for (int i = copyFrom; i <= copyTo; i++)
            edgeB[i] = (byte)edgeInt[i];

        Vector256<short> v32 = Vector256.Create((short)32);
        Vector128<short> v32_128 = v32.GetLower();

        for (int y = 0, xpos = initX; y < h; y++, xpos -= dx)
        {
            byte* row = dst + (y * stride);
            int bx = xpos >> 6;
            int fx = xpos & 0x3E;
            int invFx = 64 - fx;
            int ypos = (y << shiftY) - dy;
            int x = 0;

            for (; x < w && bx < 0; x++, bx += incX, ypos -= dy)
            {
                int by = ypos >> 6;
                int fy = ypos & 0x3E;
                row[x] = (byte)(((edgeB[leftIdx - by] * (64 - fy)) + (edgeB[leftIdx - by - 1] * fy) + 32) >> 6);
            }

            if (incX == 1 && x + 8 <= w)
            {
                Vector256<short> vFx = Vector256.Create((short)fx);
                Vector256<short> vInvFx = Vector256.Create((short)invFx);
                for (; x + 16 <= w; x += 16, bx += 16)
                {
                    Vector256<short> a = Avx2.ConvertToVector256Int16(edgeB + etl + bx);
                    Vector256<short> b = Avx2.ConvertToVector256Int16(edgeB + etl + bx + 1);
                    Vector256<short> s = Avx2.ShiftRightArithmetic(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(a, vInvFx), Avx2.MultiplyLow(b, vFx)), v32), 6);
                    Sse2.Store(row + x, PackLow16ToByte(s));
                }
                if (x + 8 <= w)
                {
                    Vector128<short> a = Sse41.ConvertToVector128Int16(edgeB + etl + bx);
                    Vector128<short> b = Sse41.ConvertToVector128Int16(edgeB + etl + bx + 1);
                    Vector128<short> s = Sse2.ShiftRightArithmetic(
                        Sse2.Add(Sse2.Add(Sse2.MultiplyLow(a, vInvFx.GetLower()), Sse2.MultiplyLow(b, vFx.GetLower())), v32_128), 6);
                    Unsafe.WriteUnaligned(row + x, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
                    x += 8;
                    bx += 8;
                }
            }

            for (; x < w; x++, bx += incX)
                row[x] = (byte)(((edgeB[etl + bx] * invFx) + (edgeB[etl + bx + 1] * fx) + 32) >> 6);
        }
    }

    /// <summary>8-bit 原始指標方向性預測 Z3（角度 &gt; 180°，零 stackalloc、零複製）。</summary>
    [SkipLocalsInit]
    private static void PredictZ3ByteFast(
        byte* dst, int stride, int* pLeft, int leftBase, int maxBaseY, int w, int h, int dy, int inc)
    {
        byte edge = (byte)pLeft[leftBase - maxBaseY];

        for (int x = 0, ypos = dy; x < w; x++, ypos += dy)
        {
            int frac = ypos & 0x3E;
            int invFrac = 64 - frac;
            byte* col = dst + x;
            for (int y = 0, by = ypos >> 6; y < h; y++, by += inc, col += stride)
            {
                if (by < maxBaseY)
                {
                    *col = (byte)(((pLeft[leftBase - by] * invFrac) + (pLeft[leftBase - by - 1] * frac) + 32) >> 6);
                }
                else
                {
                    for (; y < h; y++, col += stride) *col = edge;
                    break;
                }
            }
        }
    }

    /// <summary>8-bit raw-pointer FilterIntra（5 種 4×2 核濾波，零邊界檢查）。</summary>
    [SkipLocalsInit]
    private static void PredictFilterIntraByteFast(
        byte* dst, int stride, int* tlBuf, int tlIdx, int w, int h, int filtIdx)
    {
        fixed (sbyte* flt = Av1Tables.FilterIntraTaps)
        {
            sbyte* f = flt + (filtIdx * 64);
            for (int y = 0; y < h; y += 2)
            {
                byte* rowBase = dst + (y * stride);
                for (int x = 0; x < w; x += 4)
                {
                    int p0 = x == 0
                        ? (y == 0 ? tlBuf[tlIdx] : tlBuf[tlIdx - y])
                        : (y == 0 ? tlBuf[tlIdx + x] : rowBase[-stride + x - 1]);
                    int p1, p2, p3, p4;
                    if (y == 0)
                    {
                        p1 = tlBuf[tlIdx + 1 + x]; p2 = tlBuf[tlIdx + 2 + x];
                        p3 = tlBuf[tlIdx + 3 + x]; p4 = tlBuf[tlIdx + 4 + x];
                    }
                    else
                    {
                        byte* top = rowBase - stride + x;
                        p1 = top[0]; p2 = top[1]; p3 = top[2]; p4 = top[3];
                    }
                    int p5, p6;
                    if (x == 0)
                    {
                        p5 = tlBuf[tlIdx - y - 1];
                        p6 = tlBuf[tlIdx - y - 2];
                    }
                    else
                    {
                        p5 = rowBase[x - 1];
                        p6 = rowBase[stride + x - 1];
                    }

                    byte* r0 = rowBase + x;
                    byte* r1 = r0 + stride;
                    for (int xx = 0; xx < 4; xx++)
                    {
                        int a0 = (f[xx] * p0) + (f[xx + 8] * p1) + (f[xx + 16] * p2) + (f[xx + 24] * p3)
                               + (f[xx + 32] * p4) + (f[xx + 40] * p5) + (f[xx + 48] * p6);
                        int v0 = (a0 + 8) >> 4;
                        r0[xx] = (byte)(v0 < 0 ? 0 : (v0 > 255 ? 255 : v0));

                        int fi = xx + 4;
                        int a1 = (f[fi] * p0) + (f[fi + 8] * p1) + (f[fi + 16] * p2) + (f[fi + 24] * p3)
                               + (f[fi + 32] * p4) + (f[fi + 40] * p5) + (f[fi + 48] * p6);
                        int v1 = (a1 + 8) >> 4;
                        r1[xx] = (byte)(v1 < 0 ? 0 : (v1 > 255 ? 255 : v1));
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackLow16ToByte(Vector256<short> v) =>
        Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper());
}
