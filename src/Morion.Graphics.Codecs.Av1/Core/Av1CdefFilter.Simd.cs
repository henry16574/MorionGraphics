using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1CdefFilter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindDirectionByteFast(byte* img, int stride, out uint variance)
    {
        if (Avx2.IsSupported)
            return FindDirectionByteAvx2(img, stride, out variance);
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
            return FindDirectionByteVector128(img, stride, out variance);
        return FindDirectionByteScalar(img, stride, out variance);
    }

    private static int FindDirectionByteAvx2(byte* img, int stride, out uint variance)
    {
        short* p = stackalloc short[64];
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector128<short> colSum = Vector128<short>.Zero;
        int* hv = stackalloc int[16];
        int* diag = stackalloc int[30];
        int* alt = stackalloc int[44];
        Unsafe.InitBlockUnaligned(diag, 0, 30 * sizeof(int));
        Unsafe.InitBlockUnaligned(alt, 0, 44 * sizeof(int));

        for (int y = 0; y < 8; y++)
        {
            Vector128<short> row = Sse2.Subtract(Sse41.ConvertToVector128Int16(img + (y * stride)), v128);
            Sse2.Store(p + (y * 8), row);
            colSum = Sse2.Add(colSum, row);

            // Row sum via horizontal add cascade (exact int16 -> int32)
            Vector128<int> r32 = Sse2.Add(Sse2.UnpackLow(row, Sse2.ShiftRightArithmetic(row, 15)).AsInt32(),
                                          Sse2.UnpackHigh(row, Sse2.ShiftRightArithmetic(row, 15)).AsInt32());
            // Use exact int sum from unpacked lanes via pmaddwd with 1s
            Vector128<int> pair = Sse2.MultiplyAddAdjacent(row, Vector128.Create((short)1));
            pair = Sse2.Add(pair, Sse2.Shuffle(pair, 0x4E));
            pair = Sse2.Add(pair, Sse2.Shuffle(pair, 0xB1));
            hv[y] = pair.ToScalar();

            short* r = p + (y * 8);
            int p0 = r[0], p1 = r[1], p2 = r[2], p3 = r[3], p4 = r[4], p5 = r[5], p6 = r[6], p7 = r[7];
            diag[y] += p0; diag[y + 1] += p1; diag[y + 2] += p2; diag[y + 3] += p3;
            diag[y + 4] += p4; diag[y + 5] += p5; diag[y + 6] += p6; diag[y + 7] += p7;

            diag[22 + y] += p0; diag[21 + y] += p1; diag[20 + y] += p2; diag[19 + y] += p3;
            diag[18 + y] += p4; diag[17 + y] += p5; diag[16 + y] += p6; diag[15 + y] += p7;

            alt[y] += p0 + p1; alt[y + 1] += p2 + p3; alt[y + 2] += p4 + p5; alt[y + 3] += p6 + p7;
            alt[14 + y] += p0 + p1; alt[13 + y] += p2 + p3; alt[12 + y] += p4 + p5; alt[11 + y] += p6 + p7;

            int yh = y >> 1;
            int a2 = 25 - yh;
            alt[a2] += p0; alt[a2 + 1] += p1; alt[a2 + 2] += p2; alt[a2 + 3] += p3;
            alt[a2 + 4] += p4; alt[a2 + 5] += p5; alt[a2 + 6] += p6; alt[a2 + 7] += p7;

            int a3 = 33 + yh;
            alt[a3] += p0; alt[a3 + 1] += p1; alt[a3 + 2] += p2; alt[a3 + 3] += p3;
            alt[a3 + 4] += p4; alt[a3 + 5] += p5; alt[a3 + 6] += p6; alt[a3 + 7] += p7;
        }

        // Vectorized c2 & c6 squared sums using Avx2 pmaddwd
        Vector256<int> vHvRow = Avx.LoadVector256(hv);
        Vector256<int> vC2 = Avx2.MultiplyLow(vHvRow, vHvRow);
        Vector256<int> vCol = Avx2.ConvertToVector256Int32(colSum);
        Vector256<int> vC6 = Avx2.MultiplyLow(vCol, vCol);
        Vector128<int> s2 = Sse2.Add(vC2.GetLower(), vC2.GetUpper());
        s2 = Sse2.Add(s2, Sse2.Shuffle(s2, 0x4E));
        s2 = Sse2.Add(s2, Sse2.Shuffle(s2, 0xB1));
        uint c2 = (uint)s2.ToScalar() * 105u;
        Vector128<int> s6 = Sse2.Add(vC6.GetLower(), vC6.GetUpper());
        s6 = Sse2.Add(s6, Sse2.Shuffle(s6, 0x4E));
        s6 = Sse2.Add(s6, Sse2.Shuffle(s6, 0xB1));
        uint c6 = (uint)s6.ToScalar() * 105u;

        uint c0 = 0, c4 = 0;
        ReadOnlySpan<ushort> div = DivTable;
        for (int n = 0; n < 7; n++)
        {
            uint d = div[n];
            c0 += (uint)((diag[n] * diag[n]) + (diag[14 - n] * diag[14 - n])) * d;
            c4 += (uint)((diag[15 + n] * diag[15 + n]) + (diag[29 - n] * diag[29 - n])) * d;
        }
        c0 += (uint)(diag[7] * diag[7]) * 105u;
        c4 += (uint)(diag[22] * diag[22]) * 105u;

        uint* cost = stackalloc uint[8];
        cost[0] = c0; cost[2] = c2; cost[4] = c4; cost[6] = c6;

        for (int n = 0; n < 4; n++)
        {
            int ab = n * 11;
            uint c = 0;
            for (int m = 0; m < 5; m++) c += (uint)(alt[ab + 3 + m] * alt[ab + 3 + m]);
            c *= 105u;
            for (int m = 0; m < 3; m++)
                c += (uint)((alt[ab + m] * alt[ab + m]) + (alt[ab + 10 - m] * alt[ab + 10 - m])) * div[(2 * m) + 1];
            cost[(n * 2) + 1] = c;
        }

        int bestDir = 0;
        uint bestCost = cost[0];
        for (int n = 1; n < 8; n++)
        {
            if (cost[n] > bestCost) { bestCost = cost[n]; bestDir = n; }
        }
        variance = (bestCost - cost[bestDir ^ 4]) >> 10;
        return bestDir;
    }

    private static int FindDirectionByteScalar(byte* img, int stride, out uint variance)
    {
        Span<int> hv = stackalloc int[16];
        Span<int> diag = stackalloc int[30];
        Span<int> alt = stackalloc int[44];
        for (int y = 0; y < 8; y++)
        {
            byte* row = img + (y * stride);
            int p0 = row[0] - 128, p1 = row[1] - 128, p2 = row[2] - 128, p3 = row[3] - 128;
            int p4 = row[4] - 128, p5 = row[5] - 128, p6 = row[6] - 128, p7 = row[7] - 128;
            hv[y] = p0 + p1 + p2 + p3 + p4 + p5 + p6 + p7;
            hv[8] += p0; hv[9] += p1; hv[10] += p2; hv[11] += p3;
            hv[12] += p4; hv[13] += p5; hv[14] += p6; hv[15] += p7;

            diag[y] += p0; diag[y + 1] += p1; diag[y + 2] += p2; diag[y + 3] += p3;
            diag[y + 4] += p4; diag[y + 5] += p5; diag[y + 6] += p6; diag[y + 7] += p7;

            diag[22 + y] += p0; diag[21 + y] += p1; diag[20 + y] += p2; diag[19 + y] += p3;
            diag[18 + y] += p4; diag[17 + y] += p5; diag[16 + y] += p6; diag[15 + y] += p7;

            alt[y] += p0 + p1; alt[y + 1] += p2 + p3; alt[y + 2] += p4 + p5; alt[y + 3] += p6 + p7;
            alt[14 + y] += p0 + p1; alt[13 + y] += p2 + p3; alt[12 + y] += p4 + p5; alt[11 + y] += p6 + p7;

            int yh = y >> 1;
            int a2 = 25 - yh;
            alt[a2] += p0; alt[a2 + 1] += p1; alt[a2 + 2] += p2; alt[a2 + 3] += p3;
            alt[a2 + 4] += p4; alt[a2 + 5] += p5; alt[a2 + 6] += p6; alt[a2 + 7] += p7;

            int a3 = 33 + yh;
            alt[a3] += p0; alt[a3 + 1] += p1; alt[a3 + 2] += p2; alt[a3 + 3] += p3;
            alt[a3 + 4] += p4; alt[a3 + 5] += p5; alt[a3 + 6] += p6; alt[a3 + 7] += p7;
        }

        uint c2 = 0, c6 = 0;
        for (int n = 0; n < 8; n++)
        {
            c2 += (uint)(hv[n] * hv[n]);
            c6 += (uint)(hv[8 + n] * hv[8 + n]);
        }
        c2 *= 105;
        c6 *= 105;

        uint c0 = 0, c4 = 0;
        ReadOnlySpan<ushort> div = DivTable;
        for (int n = 0; n < 7; n++)
        {
            uint d = div[n];
            c0 += (uint)((diag[n] * diag[n]) + (diag[14 - n] * diag[14 - n])) * d;
            c4 += (uint)((diag[15 + n] * diag[15 + n]) + (diag[29 - n] * diag[29 - n])) * d;
        }
        c0 += (uint)(diag[7] * diag[7]) * 105;
        c4 += (uint)(diag[22] * diag[22]) * 105;

        Span<uint> cost = stackalloc uint[8];
        cost[0] = c0; cost[2] = c2; cost[4] = c4; cost[6] = c6;

        for (int n = 0; n < 4; n++)
        {
            int ab = n * 11;
            uint c = 0;
            for (int m = 0; m < 5; m++) c += (uint)(alt[ab + 3 + m] * alt[ab + 3 + m]);
            c *= 105;
            for (int m = 0; m < 3; m++)
                c += (uint)((alt[ab + m] * alt[ab + m]) + (alt[ab + 10 - m] * alt[ab + 10 - m])) * div[(2 * m) + 1];
            cost[(n * 2) + 1] = c;
        }

        int bestDir = 0;
        uint bestCost = cost[0];
        for (int n = 1; n < 8; n++)
        {
            if (cost[n] > bestCost) { bestCost = cost[n]; bestDir = n; }
        }
        variance = (bestCost - cost[bestDir ^ 4]) >> 10;
        return bestDir;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Constrain128(
        Vector128<short> p, Vector128<short> px, Vector128<short> vSentinel,
        Vector128<short> vThresh, Vector128<short> vZero, Vector128<ushort> vShiftMul,
        out Vector128<short> sentMask)
    {
        sentMask = Sse2.CompareEqual(p, vSentinel);
        Vector128<short> diff = Sse2.Subtract(p, px);
        Vector128<short> adiff = Sse2.AndNot(sentMask, Ssse3.Abs(diff).AsInt16());
        Vector128<short> shifted = vShiftMul == Vector128<ushort>.Zero
            ? adiff
            : Sse2.MultiplyHigh(adiff.AsUInt16(), vShiftMul).AsInt16();
        Vector128<short> mag = Sse2.Min(adiff, Sse2.Max(vZero, Sse2.Subtract(vThresh, shifted)));
        return Sse2.AndNot(sentMask, Ssse3.Sign(mag, diff));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Constrain256(
        Vector256<short> p, Vector256<short> px, Vector256<short> vSentinel,
        Vector256<short> vThresh, Vector256<short> vZero, Vector256<ushort> vShiftMul,
        out Vector256<short> sentMask)
    {
        sentMask = Avx2.CompareEqual(p, vSentinel);
        Vector256<short> diff = Avx2.Subtract(p, px);
        Vector256<short> adiff = Avx2.AndNot(sentMask, Avx2.Abs(diff).AsInt16());
        Vector256<short> shifted = vShiftMul == Vector256<ushort>.Zero
            ? adiff
            : Avx2.MultiplyHigh(adiff.AsUInt16(), vShiftMul).AsInt16();
        Vector256<short> mag = Avx2.Min(adiff, Avx2.Max(vZero, Avx2.Subtract(vThresh, shifted)));
        return Avx2.AndNot(sentMask, Avx2.Sign(mag, diff));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Constrain512(
        Vector512<short> p, Vector512<short> px, Vector512<short> vSentinel,
        Vector512<short> vThresh, Vector512<short> vZero, Vector512<ushort> vShiftMul,
        out Vector512<short> sentMask)
    {
        sentMask = Avx512BW.CompareEqual(p, vSentinel);
        Vector512<short> diff = Avx512BW.Subtract(p, px);
        Vector512<short> adiff = Avx512F.AndNot(sentMask.AsInt64(), Avx512BW.Abs(diff).AsInt64()).AsInt16();
        Vector512<short> shifted = vShiftMul == Vector512<ushort>.Zero
            ? adiff
            : Avx512BW.MultiplyHigh(adiff.AsUInt16(), vShiftMul).AsInt16();
        Vector512<short> mag = Avx512BW.Min(adiff, Avx512BW.Max(vZero, Avx512BW.Subtract(vThresh, shifted)));
        Vector512<short> negMag = Avx512BW.Subtract(vZero, mag);
        Vector512<short> isNeg = Avx512BW.ShiftRightArithmetic(diff, 15);
        Vector512<short> isZero = Avx512BW.CompareEqual(diff, vZero);
        Vector512<short> signed = Avx512BW.Or(Avx512F.AndNot(isNeg.AsInt64(), mag.AsInt64()).AsInt16(),
                                              Avx512F.And(isNeg.AsInt64(), negMag.AsInt64()).AsInt16());
        Vector512<short> noZero = Avx512F.AndNot(isZero.AsInt64(), signed.AsInt64()).AsInt16();
        return Avx512F.AndNot(sentMask.AsInt64(), noZero.AsInt64()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyPatchSimd(short* tmp, byte* src, int srcStride, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        const int tmpStride = 12;
        const int tmpOrigin = (2 * tmpStride) + 2;
        Vector128<short> vSentinel = Vector128.Create(short.MinValue);
        for (int i = 0; i < 144; i += 8)
            Sse2.Store(tmp + i, vSentinel);

        int y0 = haveTop ? -2 : 0;
        int y1 = h + (haveBottom ? 2 : 0);
        int x0 = haveLeft ? -2 : 0;
        int x1 = w + (haveRight ? 2 : 0);
        int copyW = x1 - x0;
        for (int y = y0; y < y1; y++)
        {
            byte* sRow = src + (y * srcStride) + x0;
            short* tRow = tmp + tmpOrigin + (y * tmpStride) + x0;
            int x = 0;
            if (copyW >= 8)
            {
                Sse2.Store(tRow, Sse41.ConvertToVector128Int16(sRow));
                x = 8;
            }
            for (; x < copyW; x++)
                tRow[x] = sRow[x];
        }
    }

    private static void FilterBlockByteSimd(
        byte* dst, byte* src, int dstStride, int srcStride,
        int priStrength, int secStrength, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        const int tmpStride = 12;
        const int tmpOrigin = (2 * tmpStride) + 2;
        short* tmp = stackalloc short[144];
        CopyPatchSimd(tmp, src, srcStride, w, h, haveLeft, haveRight, haveTop, haveBottom);

        if (w == 8 && (h & 3) == 0 && Avx512BW.IsSupported)
        {
            FilterBlockByteAvx512(dst, tmp + tmpOrigin, dstStride, priStrength, secStrength, dir, damping, h);
            return;
        }
        if (w == 8 && (h & 1) == 0 && Avx2.IsSupported)
        {
            FilterBlockByteAvx2(dst, tmp + tmpOrigin, dstStride, priStrength, secStrength, dir, damping, h);
            return;
        }

        int priTap0 = 4 - (priStrength & 1);
        int priShift = priStrength != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(priStrength)) : 0;
        int secShift = secStrength != 0 ? damping - Av1Constants.FloorLog2(secStrength) : 0;
        Vector128<short> vPriStr = Vector128.Create((short)priStrength);
        Vector128<short> vSecStr = Vector128.Create((short)secStrength);
        Vector128<ushort> vPriMul = priShift == 0 ? Vector128<ushort>.Zero : Vector128.Create((ushort)(1 << (16 - priShift)));
        Vector128<ushort> vSecMul = secShift == 0 ? Vector128<ushort>.Zero : Vector128.Create((ushort)(1 << (16 - secShift)));
        Vector128<short> vSentinel = Vector128.Create(short.MinValue);
        Vector128<short> vZero = Vector128<short>.Zero;
        Vector128<short> v8 = Vector128.Create((short)8);
        bool clampMinMax = priStrength != 0 && secStrength != 0;

        ReadOnlySpan<sbyte> dirs = Av1Tables.CdefDirections;
        int offP0 = dirs[((dir + 2) * 2) + 0];
        int offP1 = dirs[((dir + 2) * 2) + 1];
        int offS0a = dirs[((dir + 4) * 2) + 0];
        int offS0b = dirs[(dir * 2) + 0];
        int offS1a = dirs[((dir + 4) * 2) + 1];
        int offS1b = dirs[(dir * 2) + 1];

        Vector128<short> vPriTap0 = Vector128.Create((short)priTap0);
        Vector128<short> vPriTap1 = Vector128.Create((short)((priTap0 & 3) | 2));
        Vector128<short> vSecTap0 = Vector128.Create((short)2);

        for (int y = 0; y < h; y++)
        {
            short* tRow = tmp + tmpOrigin + (y * tmpStride);
            byte* dRow = dst + (y * dstStride);
            Vector128<short> px = Sse2.LoadVector128(tRow);
            Vector128<short> sum = vZero;
            Vector128<short> vMin = px;
            Vector128<short> vMax = px;

            if (priStrength != 0)
            {
                Vector128<short> p0 = Sse2.LoadVector128(tRow + offP0);
                Vector128<short> p1 = Sse2.LoadVector128(tRow - offP0);
                Vector128<short> c0 = Constrain128(p0, px, vSentinel, vPriStr, vZero, vPriMul, out Vector128<short> m0);
                Vector128<short> c1 = Constrain128(p1, px, vSentinel, vPriStr, vZero, vPriMul, out Vector128<short> m1);
                sum = Sse2.Add(sum, Sse2.MultiplyLow(vPriTap0, Sse2.Add(c0, c1)));
                if (clampMinMax)
                {
                    Vector128<short> s0 = Sse41.BlendVariable(p0, px, m0);
                    Vector128<short> s1 = Sse41.BlendVariable(p1, px, m1);
                    vMin = Sse2.Min(vMin, Sse2.Min(s0, s1));
                    vMax = Sse2.Max(vMax, Sse2.Max(s0, s1));
                }

                Vector128<short> p2 = Sse2.LoadVector128(tRow + offP1);
                Vector128<short> p3 = Sse2.LoadVector128(tRow - offP1);
                Vector128<short> c2 = Constrain128(p2, px, vSentinel, vPriStr, vZero, vPriMul, out Vector128<short> m2);
                Vector128<short> c3 = Constrain128(p3, px, vSentinel, vPriStr, vZero, vPriMul, out Vector128<short> m3);
                sum = Sse2.Add(sum, Sse2.MultiplyLow(vPriTap1, Sse2.Add(c2, c3)));
                if (clampMinMax)
                {
                    Vector128<short> s2 = Sse41.BlendVariable(p2, px, m2);
                    Vector128<short> s3 = Sse41.BlendVariable(p3, px, m3);
                    vMin = Sse2.Min(vMin, Sse2.Min(s2, s3));
                    vMax = Sse2.Max(vMax, Sse2.Max(s2, s3));
                }
            }

            if (secStrength != 0)
            {
                Vector128<short> s0 = Sse2.LoadVector128(tRow + offS0a);
                Vector128<short> s1 = Sse2.LoadVector128(tRow - offS0a);
                Vector128<short> s2 = Sse2.LoadVector128(tRow + offS0b);
                Vector128<short> s3 = Sse2.LoadVector128(tRow - offS0b);
                Vector128<short> cs0 = Constrain128(s0, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms0);
                Vector128<short> cs1 = Constrain128(s1, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms1);
                Vector128<short> cs2 = Constrain128(s2, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms2);
                Vector128<short> cs3 = Constrain128(s3, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms3);
                Vector128<short> secSum0 = Sse2.Add(Sse2.Add(cs0, cs1), Sse2.Add(cs2, cs3));
                sum = Sse2.Add(sum, Sse2.MultiplyLow(vSecTap0, secSum0));
                if (clampMinMax)
                {
                    vMin = Sse2.Min(vMin, Sse2.Min(Sse2.Min(Sse41.BlendVariable(s0, px, ms0), Sse41.BlendVariable(s1, px, ms1)),
                                                     Sse2.Min(Sse41.BlendVariable(s2, px, ms2), Sse41.BlendVariable(s3, px, ms3))));
                    vMax = Sse2.Max(vMax, Sse2.Max(Sse2.Max(Sse41.BlendVariable(s0, px, ms0), Sse41.BlendVariable(s1, px, ms1)),
                                                     Sse2.Max(Sse41.BlendVariable(s2, px, ms2), Sse41.BlendVariable(s3, px, ms3))));
                }

                Vector128<short> s4 = Sse2.LoadVector128(tRow + offS1a);
                Vector128<short> s5 = Sse2.LoadVector128(tRow - offS1a);
                Vector128<short> s6 = Sse2.LoadVector128(tRow + offS1b);
                Vector128<short> s7 = Sse2.LoadVector128(tRow - offS1b);
                Vector128<short> cs4 = Constrain128(s4, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms4);
                Vector128<short> cs5 = Constrain128(s5, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms5);
                Vector128<short> cs6 = Constrain128(s6, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms6);
                Vector128<short> cs7 = Constrain128(s7, px, vSentinel, vSecStr, vZero, vSecMul, out Vector128<short> ms7);
                sum = Sse2.Add(sum, Sse2.Add(Sse2.Add(cs4, cs5), Sse2.Add(cs6, cs7)));
                if (clampMinMax)
                {
                    vMin = Sse2.Min(vMin, Sse2.Min(Sse2.Min(Sse41.BlendVariable(s4, px, ms4), Sse41.BlendVariable(s5, px, ms5)),
                                                     Sse2.Min(Sse41.BlendVariable(s6, px, ms6), Sse41.BlendVariable(s7, px, ms7))));
                    vMax = Sse2.Max(vMax, Sse2.Max(Sse2.Max(Sse41.BlendVariable(s4, px, ms4), Sse41.BlendVariable(s5, px, ms5)),
                                                     Sse2.Max(Sse41.BlendVariable(s6, px, ms6), Sse41.BlendVariable(s7, px, ms7))));
                }
            }

            Vector128<short> delta = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(sum, Sse2.ShiftRightArithmetic(sum, 15)), v8), 4);
            Vector128<short> res = Sse2.Add(px, delta);
            if (clampMinMax)
                res = Sse2.Min(vMax, Sse2.Max(vMin, res));

            Vector128<byte> packed = Sse2.PackUnsignedSaturate(res, res);
            if (w == 8)
                Unsafe.WriteUnaligned(dRow, packed.AsUInt64().ToScalar());
            else
                Unsafe.WriteUnaligned(dRow, packed.AsUInt32().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load2Rows(short* r, int off) =>
        Vector256.Create(Sse2.LoadVector128(r + off), Sse2.LoadVector128(r + 12 + off));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Load4Rows(short* r, int off) =>
        Vector512.Create(Load2Rows(r, off), Load2Rows(r + 24, off));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> BlendSent512(Vector512<short> s, Vector512<short> px, Vector512<short> m) =>
        Avx512F.Or(Avx512F.AndNot(m.AsInt64(), s.AsInt64()), Avx512F.And(m.AsInt64(), px.AsInt64())).AsInt16();

    private static void FilterBlockByteAvx2(
        byte* dst, short* tmpOriginPtr, int dstStride,
        int priStrength, int secStrength, int dir, int damping, int h)
    {
        const int tmpStride = 12;
        int priTap0 = 4 - (priStrength & 1);
        int priShift = priStrength != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(priStrength)) : 0;
        int secShift = secStrength != 0 ? damping - Av1Constants.FloorLog2(secStrength) : 0;
        Vector256<short> vPriStr = Vector256.Create((short)priStrength);
        Vector256<short> vSecStr = Vector256.Create((short)secStrength);
        Vector256<ushort> vPriMul = priShift == 0 ? Vector256<ushort>.Zero : Vector256.Create((ushort)(1 << (16 - priShift)));
        Vector256<ushort> vSecMul = secShift == 0 ? Vector256<ushort>.Zero : Vector256.Create((ushort)(1 << (16 - secShift)));
        Vector256<short> vSentinel = Vector256.Create(short.MinValue);
        Vector256<short> vZero = Vector256<short>.Zero;
        Vector256<short> v8 = Vector256.Create((short)8);
        bool clampMinMax = priStrength != 0 && secStrength != 0;

        ReadOnlySpan<sbyte> dirs = Av1Tables.CdefDirections;
        int offP0 = dirs[((dir + 2) * 2) + 0];
        int offP1 = dirs[((dir + 2) * 2) + 1];
        int offS0a = dirs[((dir + 4) * 2) + 0];
        int offS0b = dirs[(dir * 2) + 0];
        int offS1a = dirs[((dir + 4) * 2) + 1];
        int offS1b = dirs[(dir * 2) + 1];

        Vector256<short> vPriTap0 = Vector256.Create((short)priTap0);
        Vector256<short> vPriTap1 = Vector256.Create((short)((priTap0 & 3) | 2));
        Vector256<short> vSecTap0 = Vector256.Create((short)2);

        for (int y = 0; y < h; y += 2)
        {
            short* tRow = tmpOriginPtr + (y * tmpStride);
            Vector256<short> px = Load2Rows(tRow, 0);
            Vector256<short> sum = vZero;
            Vector256<short> vMin = px;
            Vector256<short> vMax = px;

            if (priStrength != 0)
            {
                Vector256<short> p0 = Load2Rows(tRow, offP0);
                Vector256<short> p1 = Load2Rows(tRow, -offP0);
                Vector256<short> c0 = Constrain256(p0, px, vSentinel, vPriStr, vZero, vPriMul, out Vector256<short> m0);
                Vector256<short> c1 = Constrain256(p1, px, vSentinel, vPriStr, vZero, vPriMul, out Vector256<short> m1);
                sum = Avx2.Add(sum, Avx2.MultiplyLow(vPriTap0, Avx2.Add(c0, c1)));
                if (clampMinMax)
                {
                    Vector256<short> s0 = Avx2.BlendVariable(p0, px, m0);
                    Vector256<short> s1 = Avx2.BlendVariable(p1, px, m1);
                    vMin = Avx2.Min(vMin, Avx2.Min(s0, s1));
                    vMax = Avx2.Max(vMax, Avx2.Max(s0, s1));
                }

                Vector256<short> p2 = Load2Rows(tRow, offP1);
                Vector256<short> p3 = Load2Rows(tRow, -offP1);
                Vector256<short> c2 = Constrain256(p2, px, vSentinel, vPriStr, vZero, vPriMul, out Vector256<short> m2);
                Vector256<short> c3 = Constrain256(p3, px, vSentinel, vPriStr, vZero, vPriMul, out Vector256<short> m3);
                sum = Avx2.Add(sum, Avx2.MultiplyLow(vPriTap1, Avx2.Add(c2, c3)));
                if (clampMinMax)
                {
                    Vector256<short> s2 = Avx2.BlendVariable(p2, px, m2);
                    Vector256<short> s3 = Avx2.BlendVariable(p3, px, m3);
                    vMin = Avx2.Min(vMin, Avx2.Min(s2, s3));
                    vMax = Avx2.Max(vMax, Avx2.Max(s2, s3));
                }
            }

            if (secStrength != 0)
            {
                Vector256<short> s0 = Load2Rows(tRow, offS0a);
                Vector256<short> s1 = Load2Rows(tRow, -offS0a);
                Vector256<short> s2 = Load2Rows(tRow, offS0b);
                Vector256<short> s3 = Load2Rows(tRow, -offS0b);
                Vector256<short> cs0 = Constrain256(s0, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms0);
                Vector256<short> cs1 = Constrain256(s1, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms1);
                Vector256<short> cs2 = Constrain256(s2, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms2);
                Vector256<short> cs3 = Constrain256(s3, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms3);
                sum = Avx2.Add(sum, Avx2.MultiplyLow(vSecTap0, Avx2.Add(Avx2.Add(cs0, cs1), Avx2.Add(cs2, cs3))));
                if (clampMinMax)
                {
                    vMin = Avx2.Min(vMin, Avx2.Min(Avx2.Min(Avx2.BlendVariable(s0, px, ms0), Avx2.BlendVariable(s1, px, ms1)),
                                                     Avx2.Min(Avx2.BlendVariable(s2, px, ms2), Avx2.BlendVariable(s3, px, ms3))));
                    vMax = Avx2.Max(vMax, Avx2.Max(Avx2.Max(Avx2.BlendVariable(s0, px, ms0), Avx2.BlendVariable(s1, px, ms1)),
                                                     Avx2.Max(Avx2.BlendVariable(s2, px, ms2), Avx2.BlendVariable(s3, px, ms3))));
                }

                Vector256<short> s4 = Load2Rows(tRow, offS1a);
                Vector256<short> s5 = Load2Rows(tRow, -offS1a);
                Vector256<short> s6 = Load2Rows(tRow, offS1b);
                Vector256<short> s7 = Load2Rows(tRow, -offS1b);
                Vector256<short> cs4 = Constrain256(s4, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms4);
                Vector256<short> cs5 = Constrain256(s5, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms5);
                Vector256<short> cs6 = Constrain256(s6, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms6);
                Vector256<short> cs7 = Constrain256(s7, px, vSentinel, vSecStr, vZero, vSecMul, out Vector256<short> ms7);
                sum = Avx2.Add(sum, Avx2.Add(Avx2.Add(cs4, cs5), Avx2.Add(cs6, cs7)));
                if (clampMinMax)
                {
                    vMin = Avx2.Min(vMin, Avx2.Min(Avx2.Min(Avx2.BlendVariable(s4, px, ms4), Avx2.BlendVariable(s5, px, ms5)),
                                                     Avx2.Min(Avx2.BlendVariable(s6, px, ms6), Avx2.BlendVariable(s7, px, ms7))));
                    vMax = Avx2.Max(vMax, Avx2.Max(Avx2.Max(Avx2.BlendVariable(s4, px, ms4), Avx2.BlendVariable(s5, px, ms5)),
                                                     Avx2.Max(Avx2.BlendVariable(s6, px, ms6), Avx2.BlendVariable(s7, px, ms7))));
                }
            }

            Vector256<short> delta = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(sum, Avx2.ShiftRightArithmetic(sum, 15)), v8), 4);
            Vector256<short> res = Avx2.Add(px, delta);
            if (clampMinMax)
                res = Avx2.Min(vMax, Avx2.Max(vMin, res));

            Vector128<byte> packed = Sse2.PackUnsignedSaturate(res.GetLower(), res.GetUpper());
            Unsafe.WriteUnaligned(dst + (y * dstStride), packed.AsUInt64().GetElement(0));
            Unsafe.WriteUnaligned(dst + ((y + 1) * dstStride), packed.AsUInt64().GetElement(1));
        }
    }

    private static void FilterBlockByteAvx512(
        byte* dst, short* tmpOriginPtr, int dstStride,
        int priStrength, int secStrength, int dir, int damping, int h)
    {
        const int tmpStride = 12;
        int priTap0 = 4 - (priStrength & 1);
        int priShift = priStrength != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(priStrength)) : 0;
        int secShift = secStrength != 0 ? damping - Av1Constants.FloorLog2(secStrength) : 0;
        Vector512<short> vPriStr = Vector512.Create((short)priStrength);
        Vector512<short> vSecStr = Vector512.Create((short)secStrength);
        Vector512<ushort> vPriMul = priShift == 0 ? Vector512<ushort>.Zero : Vector512.Create((ushort)(1 << (16 - priShift)));
        Vector512<ushort> vSecMul = secShift == 0 ? Vector512<ushort>.Zero : Vector512.Create((ushort)(1 << (16 - secShift)));
        Vector512<short> vSentinel = Vector512.Create(short.MinValue);
        Vector512<short> vZero = Vector512<short>.Zero;
        Vector512<short> v8 = Vector512.Create((short)8);
        bool clampMinMax = priStrength != 0 && secStrength != 0;

        ReadOnlySpan<sbyte> dirs = Av1Tables.CdefDirections;
        int offP0 = dirs[((dir + 2) * 2) + 0];
        int offP1 = dirs[((dir + 2) * 2) + 1];
        int offS0a = dirs[((dir + 4) * 2) + 0];
        int offS0b = dirs[(dir * 2) + 0];
        int offS1a = dirs[((dir + 4) * 2) + 1];
        int offS1b = dirs[(dir * 2) + 1];

        Vector512<short> vPriTap0 = Vector512.Create((short)priTap0);
        Vector512<short> vPriTap1 = Vector512.Create((short)((priTap0 & 3) | 2));
        Vector512<short> vSecTap0 = Vector512.Create((short)2);

        for (int y = 0; y < h; y += 4)
        {
            short* tRow = tmpOriginPtr + (y * tmpStride);
            Vector512<short> px = Load4Rows(tRow, 0);
            Vector512<short> sum = vZero;
            Vector512<short> vMin = px;
            Vector512<short> vMax = px;

            if (priStrength != 0)
            {
                Vector512<short> p0 = Load4Rows(tRow, offP0);
                Vector512<short> p1 = Load4Rows(tRow, -offP0);
                Vector512<short> c0 = Constrain512(p0, px, vSentinel, vPriStr, vZero, vPriMul, out Vector512<short> m0);
                Vector512<short> c1 = Constrain512(p1, px, vSentinel, vPriStr, vZero, vPriMul, out Vector512<short> m1);
                sum = Avx512BW.Add(sum, Avx512BW.MultiplyLow(vPriTap0, Avx512BW.Add(c0, c1)));
                if (clampMinMax)
                {
                    Vector512<short> s0 = BlendSent512(p0, px, m0);
                    Vector512<short> s1 = BlendSent512(p1, px, m1);
                    vMin = Avx512BW.Min(vMin, Avx512BW.Min(s0, s1));
                    vMax = Avx512BW.Max(vMax, Avx512BW.Max(s0, s1));
                }

                Vector512<short> p2 = Load4Rows(tRow, offP1);
                Vector512<short> p3 = Load4Rows(tRow, -offP1);
                Vector512<short> c2 = Constrain512(p2, px, vSentinel, vPriStr, vZero, vPriMul, out Vector512<short> m2);
                Vector512<short> c3 = Constrain512(p3, px, vSentinel, vPriStr, vZero, vPriMul, out Vector512<short> m3);
                sum = Avx512BW.Add(sum, Avx512BW.MultiplyLow(vPriTap1, Avx512BW.Add(c2, c3)));
                if (clampMinMax)
                {
                    Vector512<short> s2 = BlendSent512(p2, px, m2);
                    Vector512<short> s3 = BlendSent512(p3, px, m3);
                    vMin = Avx512BW.Min(vMin, Avx512BW.Min(s2, s3));
                    vMax = Avx512BW.Max(vMax, Avx512BW.Max(s2, s3));
                }
            }

            if (secStrength != 0)
            {
                Vector512<short> s0 = Load4Rows(tRow, offS0a);
                Vector512<short> s1 = Load4Rows(tRow, -offS0a);
                Vector512<short> s2 = Load4Rows(tRow, offS0b);
                Vector512<short> s3 = Load4Rows(tRow, -offS0b);
                Vector512<short> cs0 = Constrain512(s0, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms0);
                Vector512<short> cs1 = Constrain512(s1, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms1);
                Vector512<short> cs2 = Constrain512(s2, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms2);
                Vector512<short> cs3 = Constrain512(s3, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms3);
                sum = Avx512BW.Add(sum, Avx512BW.MultiplyLow(vSecTap0, Avx512BW.Add(Avx512BW.Add(cs0, cs1), Avx512BW.Add(cs2, cs3))));
                if (clampMinMax)
                {
                    vMin = Avx512BW.Min(vMin, Avx512BW.Min(Avx512BW.Min(BlendSent512(s0, px, ms0), BlendSent512(s1, px, ms1)),
                                                             Avx512BW.Min(BlendSent512(s2, px, ms2), BlendSent512(s3, px, ms3))));
                    vMax = Avx512BW.Max(vMax, Avx512BW.Max(Avx512BW.Max(BlendSent512(s0, px, ms0), BlendSent512(s1, px, ms1)),
                                                             Avx512BW.Max(BlendSent512(s2, px, ms2), BlendSent512(s3, px, ms3))));
                }

                Vector512<short> s4 = Load4Rows(tRow, offS1a);
                Vector512<short> s5 = Load4Rows(tRow, -offS1a);
                Vector512<short> s6 = Load4Rows(tRow, offS1b);
                Vector512<short> s7 = Load4Rows(tRow, -offS1b);
                Vector512<short> cs4 = Constrain512(s4, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms4);
                Vector512<short> cs5 = Constrain512(s5, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms5);
                Vector512<short> cs6 = Constrain512(s6, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms6);
                Vector512<short> cs7 = Constrain512(s7, px, vSentinel, vSecStr, vZero, vSecMul, out Vector512<short> ms7);
                sum = Avx512BW.Add(sum, Avx512BW.Add(Avx512BW.Add(cs4, cs5), Avx512BW.Add(cs6, cs7)));
                if (clampMinMax)
                {
                    vMin = Avx512BW.Min(vMin, Avx512BW.Min(Avx512BW.Min(BlendSent512(s4, px, ms4), BlendSent512(s5, px, ms5)),
                                                             Avx512BW.Min(BlendSent512(s6, px, ms6), BlendSent512(s7, px, ms7))));
                    vMax = Avx512BW.Max(vMax, Avx512BW.Max(Avx512BW.Max(BlendSent512(s4, px, ms4), BlendSent512(s5, px, ms5)),
                                                             Avx512BW.Max(BlendSent512(s6, px, ms6), BlendSent512(s7, px, ms7))));
                }
            }

            Vector512<short> delta = Avx512BW.ShiftRightArithmetic(Avx512BW.Add(Avx512BW.Add(sum, Avx512BW.ShiftRightArithmetic(sum, 15)), v8), 4);
            Vector512<short> res = Avx512BW.Add(px, delta);
            if (clampMinMax)
                res = Avx512BW.Min(vMax, Avx512BW.Max(vMin, res));

            Vector256<short> lo = res.GetLower();
            Vector256<short> hi = res.GetUpper();
            Vector128<byte> pLo = Sse2.PackUnsignedSaturate(lo.GetLower(), lo.GetUpper());
            Vector128<byte> pHi = Sse2.PackUnsignedSaturate(hi.GetLower(), hi.GetUpper());
            Unsafe.WriteUnaligned(dst + (y * dstStride), pLo.AsUInt64().GetElement(0));
            Unsafe.WriteUnaligned(dst + ((y + 1) * dstStride), pLo.AsUInt64().GetElement(1));
            Unsafe.WriteUnaligned(dst + ((y + 2) * dstStride), pHi.AsUInt64().GetElement(0));
            Unsafe.WriteUnaligned(dst + ((y + 3) * dstStride), pHi.AsUInt64().GetElement(1));
        }
    }
}
