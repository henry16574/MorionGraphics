using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1CdefFilter
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int FindDirectionByteVector128(byte* img, int stride, out uint variance)
    {
        short* p = stackalloc short[64];
        Vector128<short> v128 = Vector128.Create((short)128);
        Vector128<short> colSum = Vector128<short>.Zero;
        Vector128<short> zero = Vector128<short>.Zero;
        int* hv = stackalloc int[16];
        int* diag = stackalloc int[30];
        int* alt = stackalloc int[44];
        Unsafe.InitBlockUnaligned(diag, 0, 30 * sizeof(int));
        Unsafe.InitBlockUnaligned(alt, 0, 44 * sizeof(int));

        for (int y = 0; y < 8; y++)
        {
            Vector128<byte> raw = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(img + (y * stride))).AsByte();
            Vector128<short> rowU = Sse2.IsSupported
                ? Sse2.UnpackLow(raw, zero.AsByte()).AsInt16()
                : Vector128.WidenLower(raw).AsInt16();
            Vector128<short> row = rowU - v128;
            row.StoreUnsafe(ref *(p + (y * 8)));
            colSum += row;

            short* r = p + (y * 8);
            int p0 = r[0], p1 = r[1], p2 = r[2], p3 = r[3], p4 = r[4], p5 = r[5], p6 = r[6], p7 = r[7];
            hv[y] = p0 + p1 + p2 + p3 + p4 + p5 + p6 + p7;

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

        Vector128<int> rLo = Vector128.Load(hv);
        Vector128<int> rHi = Vector128.Load(hv + 4);
        Vector128<int> cLo = Vector128.WidenLower(colSum);
        Vector128<int> cHi = Vector128.WidenUpper(colSum);
        Vector128<int> sqR = (rLo * rLo) + (rHi * rHi);
        Vector128<int> sqC = (cLo * cLo) + (cHi * cHi);
        uint c2 = (uint)(sqR.GetElement(0) + sqR.GetElement(1) + sqR.GetElement(2) + sqR.GetElement(3)) * 105u;
        uint c6 = (uint)(sqC.GetElement(0) + sqC.GetElement(1) + sqC.GetElement(2) + sqC.GetElement(3)) * 105u;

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

        Span<uint> cost = stackalloc uint[8];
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> CdefConstrainVector128(
        Vector128<short> p, Vector128<short> px, Vector128<short> vSentinel,
        Vector128<short> vThresh, Vector128<short> vZero, int shift,
        out Vector128<short> sentMask)
    {
        sentMask = Vector128.Equals(p, vSentinel);
        Vector128<short> diff = p - px;
        Vector128<short> adiff = Vector128.AndNot(Vector128.Abs(diff), sentMask);
        Vector128<short> shifted = shift == 0 ? adiff : Vector128.ShiftRightLogical(adiff.AsUInt16(), shift).AsInt16();
        Vector128<short> mag = Vector128.Min(adiff, Vector128.Max(vZero, vThresh - shifted));
        Vector128<short> isNeg = Vector128.ShiftRightArithmetic(diff, 15);
        Vector128<short> signed = (mag ^ isNeg) - isNeg;
        return Vector128.AndNot(signed, sentMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyPatchVector128(short* tmp, byte* src, int srcStride, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        const int tmpStride = 12;
        const int tmpOrigin = (2 * tmpStride) + 2;
        Vector128<short> vSentinel = Vector128.Create(short.MinValue);
        Vector128<byte> zero = Vector128<byte>.Zero;
        for (int i = 0; i < 144; i += 8)
            vSentinel.Store(tmp + i);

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
                Vector128<byte> b8 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(sRow)).AsByte();
                Vector128<short> s8 = Sse2.IsSupported
                    ? Sse2.UnpackLow(b8, zero).AsInt16()
                    : Vector128.WidenLower(b8).AsInt16();
                s8.Store(tRow);
                x = 8;
            }
            for (; x < copyW; x++)
                tRow[x] = sRow[x];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void FilterBlockByteVector128(
        byte* dst, byte* src, int dstStride, int srcStride,
        int priStrength, int secStrength, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        const int tmpStride = 12;
        const int tmpOrigin = (2 * tmpStride) + 2;
        short* tmp = stackalloc short[144];
        CopyPatchVector128(tmp, src, srcStride, w, h, haveLeft, haveRight, haveTop, haveBottom);

        int priTap0 = 4 - (priStrength & 1);
        int priShift = priStrength != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(priStrength)) : 0;
        int secShift = secStrength != 0 ? damping - Av1Constants.FloorLog2(secStrength) : 0;
        Vector128<short> vPriStr = Vector128.Create((short)priStrength);
        Vector128<short> vSecStr = Vector128.Create((short)secStrength);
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
            Vector128<short> px = Vector128.Load(tRow);
            Vector128<short> sum = vZero;
            Vector128<short> vMin = px;
            Vector128<short> vMax = px;

            if (priStrength != 0)
            {
                Vector128<short> p0 = Vector128.Load(tRow + offP0);
                Vector128<short> p1 = Vector128.Load(tRow - offP0);
                Vector128<short> c0 = CdefConstrainVector128(p0, px, vSentinel, vPriStr, vZero, priShift, out Vector128<short> m0);
                Vector128<short> c1 = CdefConstrainVector128(p1, px, vSentinel, vPriStr, vZero, priShift, out Vector128<short> m1);
                sum += vPriTap0 * (c0 + c1);
                if (clampMinMax)
                {
                    Vector128<short> s0 = Vector128.ConditionalSelect(m0, px, p0);
                    Vector128<short> s1 = Vector128.ConditionalSelect(m1, px, p1);
                    vMin = Vector128.Min(vMin, Vector128.Min(s0, s1));
                    vMax = Vector128.Max(vMax, Vector128.Max(s0, s1));
                }

                Vector128<short> p2 = Vector128.Load(tRow + offP1);
                Vector128<short> p3 = Vector128.Load(tRow - offP1);
                Vector128<short> c2 = CdefConstrainVector128(p2, px, vSentinel, vPriStr, vZero, priShift, out Vector128<short> m2);
                Vector128<short> c3 = CdefConstrainVector128(p3, px, vSentinel, vPriStr, vZero, priShift, out Vector128<short> m3);
                sum += vPriTap1 * (c2 + c3);
                if (clampMinMax)
                {
                    Vector128<short> s2 = Vector128.ConditionalSelect(m2, px, p2);
                    Vector128<short> s3 = Vector128.ConditionalSelect(m3, px, p3);
                    vMin = Vector128.Min(vMin, Vector128.Min(s2, s3));
                    vMax = Vector128.Max(vMax, Vector128.Max(s2, s3));
                }
            }

            if (secStrength != 0)
            {
                Vector128<short> s0 = Vector128.Load(tRow + offS0a);
                Vector128<short> s1 = Vector128.Load(tRow - offS0a);
                Vector128<short> s2 = Vector128.Load(tRow + offS0b);
                Vector128<short> s3 = Vector128.Load(tRow - offS0b);
                Vector128<short> cs0 = CdefConstrainVector128(s0, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms0);
                Vector128<short> cs1 = CdefConstrainVector128(s1, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms1);
                Vector128<short> cs2 = CdefConstrainVector128(s2, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms2);
                Vector128<short> cs3 = CdefConstrainVector128(s3, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms3);
                sum += vSecTap0 * ((cs0 + cs1) + (cs2 + cs3));
                if (clampMinMax)
                {
                    vMin = Vector128.Min(vMin, Vector128.Min(
                        Vector128.Min(Vector128.ConditionalSelect(ms0, px, s0), Vector128.ConditionalSelect(ms1, px, s1)),
                        Vector128.Min(Vector128.ConditionalSelect(ms2, px, s2), Vector128.ConditionalSelect(ms3, px, s3))));
                    vMax = Vector128.Max(vMax, Vector128.Max(
                        Vector128.Max(Vector128.ConditionalSelect(ms0, px, s0), Vector128.ConditionalSelect(ms1, px, s1)),
                        Vector128.Max(Vector128.ConditionalSelect(ms2, px, s2), Vector128.ConditionalSelect(ms3, px, s3))));
                }

                Vector128<short> s4 = Vector128.Load(tRow + offS1a);
                Vector128<short> s5 = Vector128.Load(tRow - offS1a);
                Vector128<short> s6 = Vector128.Load(tRow + offS1b);
                Vector128<short> s7 = Vector128.Load(tRow - offS1b);
                Vector128<short> cs4 = CdefConstrainVector128(s4, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms4);
                Vector128<short> cs5 = CdefConstrainVector128(s5, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms5);
                Vector128<short> cs6 = CdefConstrainVector128(s6, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms6);
                Vector128<short> cs7 = CdefConstrainVector128(s7, px, vSentinel, vSecStr, vZero, secShift, out Vector128<short> ms7);
                sum += (cs4 + cs5) + (cs6 + cs7);
                if (clampMinMax)
                {
                    vMin = Vector128.Min(vMin, Vector128.Min(
                        Vector128.Min(Vector128.ConditionalSelect(ms4, px, s4), Vector128.ConditionalSelect(ms5, px, s5)),
                        Vector128.Min(Vector128.ConditionalSelect(ms6, px, s6), Vector128.ConditionalSelect(ms7, px, s7))));
                    vMax = Vector128.Max(vMax, Vector128.Max(
                        Vector128.Max(Vector128.ConditionalSelect(ms4, px, s4), Vector128.ConditionalSelect(ms5, px, s5)),
                        Vector128.Max(Vector128.ConditionalSelect(ms6, px, s6), Vector128.ConditionalSelect(ms7, px, s7))));
                }
            }

            Vector128<short> delta = Vector128.ShiftRightArithmetic((sum + Vector128.ShiftRightArithmetic(sum, 15)) + v8, 4);
            Vector128<short> res = px + delta;
            if (clampMinMax)
                res = Vector128.Min(vMax, Vector128.Max(vMin, res));

            Vector128<byte> packed = Sse2.IsSupported
                ? Sse2.PackUnsignedSaturate(res, res)
                : Vector128.Narrow(Vector128.Min(Vector128.Max(res, vZero), Vector128.Create((short)255)).AsUInt16(), Vector128<ushort>.Zero);
            if (w == 8)
                Unsafe.WriteUnaligned(dRow, packed.AsUInt64().ToScalar());
            else
                Unsafe.WriteUnaligned(dRow, packed.AsUInt32().ToScalar());
        }
    }

    // Internal test / benchmark entry points.
    internal static int FindDirectionByteVector128ForTest(byte[] img, int stride, out uint variance)
    {
        fixed (byte* p = img)
            return FindDirectionByteVector128(p, stride, out variance);
    }

    internal static int FindDirectionByteScalarForTest(byte[] img, int stride, out uint variance)
    {
        fixed (byte* p = img)
            return FindDirectionByteScalar(p, stride, out variance);
    }

    internal static void FilterBlockByteVector128ForTest(
        byte[] dst, byte[] src, int srcOrigin, int dstStride, int srcStride,
        int priStrength, int secStrength, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        fixed (byte* pD = dst)
        fixed (byte* pS = src)
            FilterBlockByteVector128(pD, pS + srcOrigin, dstStride, srcStride, priStrength, secStrength, dir, damping, w, h,
                haveLeft, haveRight, haveTop, haveBottom);
    }

    internal static void FilterBlockByteFastForTest(
        byte[] dst, byte[] src, int dstStride, int srcStride,
        int priStrength, int secStrength, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        fixed (byte* pD = dst)
        fixed (byte* pS = src)
        {
            if (Sse41.IsSupported && Ssse3.IsSupported)
                FilterBlockByteSimd(pD, pS, dstStride, srcStride, priStrength, secStrength, dir, damping, w, h,
                    haveLeft, haveRight, haveTop, haveBottom);
            else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
                FilterBlockByteVector128(pD, pS, dstStride, srcStride, priStrength, secStrength, dir, damping, w, h,
                    haveLeft, haveRight, haveTop, haveBottom);
        }
    }
}
