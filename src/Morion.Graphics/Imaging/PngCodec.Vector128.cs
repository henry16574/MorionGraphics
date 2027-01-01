using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static Vector128<byte> Rgb24ToRgbaMask128Native { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 2, 0, 3, 4, 5, 0, 6, 7, 8, 0, 9, 10, 11, 0); }

    private static Vector128<byte> RgbaToRgb24Mask128Native { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0, 0, 0, 0); }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int UnfilterUpBpp4Vector128(ref byte sRef, ref byte pRef, ref byte dRef, int i, int len, ref uint alphaAnd)
    {
        Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);
        for (; i + 16 <= len; i += 16)
        {
            Vector128<byte> res = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i)) +
                                  Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, i));
            vAlphaAnd &= res.AsUInt32();
            res.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
        }

        if (!Vector128.EqualsAll(vAlphaAnd, Vector128.Create(0xFF000000u)))
            alphaAnd = 0u;
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int UnfilterSubBpp4Vector128(ref byte sRef, ref byte dRef, int i, int len, ref uint alphaAnd)
    {
        Vector128<byte> leftVec = i > 0
            ? Vector128.Create(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dRef, i - 4))).AsByte()
            : Vector128<byte>.Zero;
        Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);

        if (Sse2.IsSupported)
        {
            for (; i + 16 <= len; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 4));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 8));
                v = Sse2.Add(v, leftVec);
                v.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
                vAlphaAnd = Sse2.And(vAlphaAnd, v.AsUInt32());
                leftVec = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
            }
        }
        else
        {
            for (; i + 16 <= len; i += 16)
            {
                Vector128<uint> u = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i)).AsUInt32();
                Vector128<byte> v = u.AsByte();
                v += Vector128.Create(0u, u.GetElement(0), u.GetElement(1), u.GetElement(2)).AsByte();
                Vector128<uint> u2 = v.AsUInt32();
                v += Vector128.Create(0u, 0u, u2.GetElement(0), u2.GetElement(1)).AsByte();
                v += leftVec;
                v.StoreUnsafe(ref Unsafe.Add(ref dRef, i));
                vAlphaAnd &= v.AsUInt32();
                leftVec = Vector128.Create(v.AsUInt32().GetElement(3)).AsByte();
            }
        }

        if (!Vector128.EqualsAll(vAlphaAnd, Vector128.Create(0xFF000000u)))
            alphaAnd = 0u;
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool UnfilterAverageBpp4Vector128(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        uint alphaAnd = 0xFF000000u;
        Vector128<ushort> vMask = Vector128.Create((ushort)0x00FF);
        Vector128<ushort> aVec = Vector128<ushort>.Zero;
        for (int i = 0; i < len; i += 4)
        {
            Vector128<ushort> sVec = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte());
            Vector128<ushort> bVec = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte());
            Vector128<ushort> avg = Vector128.ShiftRightLogical(aVec + bVec, 1);
            aVec = (sVec + avg) & vMask;
            uint outPx = Vector128.Narrow(aVec, aVec).AsUInt32().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
            alphaAnd &= outPx;
        }
        return (alphaAnd & 0xFF000000u) != 0xFF000000u;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool UnfilterPaethBpp4Vector128(ref byte sRef, ref byte pRef, ref byte dRef, int len)
    {
        if (len < 4)
            return false;

        uint alphaAnd = 0xFF000000u;
        Vector128<short> vMask = Vector128.Create((short)0x00FF);
        Vector128<short> s0 = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref sRef)).AsByte()).AsInt16();
        Vector128<short> cVec = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref pRef)).AsByte()).AsInt16();
        Vector128<short> aVec = (s0 + cVec) & vMask;
        uint out0 = Vector128.Narrow(aVec.AsUInt16(), aVec.AsUInt16()).AsUInt32().ToScalar();
        Unsafe.WriteUnaligned(ref dRef, out0);
        alphaAnd &= out0;

        for (int i = 4; i < len; i += 4)
        {
            Vector128<short> sVec = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte()).AsInt16();
            Vector128<short> bVec = Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pRef, i))).AsByte()).AsInt16();
            aVec = (sVec + PaethStep4Vector128(aVec, bVec, cVec)) & vMask;
            uint outPx = Vector128.Narrow(aVec.AsUInt16(), aVec.AsUInt16()).AsUInt32().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), outPx);
            alphaAnd &= outPx;
            cVec = bVec;
        }
        return (alphaAnd & 0xFF000000u) != 0xFF000000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethStep4Vector128(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        Vector128<short> dA = b - c;
        Vector128<short> dB = a - c;
        Vector128<short> dC = dA + dB;
        Vector128<short> pa = Vector128.Abs(dA);
        Vector128<short> pb = Vector128.Abs(dB);
        Vector128<short> pc = Vector128.Abs(dC);
        Vector128<short> minAll = Vector128.Min(Vector128.Min(pa, pb), pc);
        Vector128<short> pickB = Vector128.Equals(pb, minAll);
        Vector128<short> bc = Vector128.ConditionalSelect(pickB, b, c);
        Vector128<short> pickA = Vector128.Equals(pa, minAll);
        return Vector128.ConditionalSelect(pickA, a, bc);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool CheckAlphaNonOpaqueBpp4Vector128(ref byte dRef, int i, int len)
    {
        Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);
        for (; i + 16 <= len; i += 16)
            vAlpha &= Vector128.LoadUnsafe(ref Unsafe.Add(ref dRef, i)).AsUInt32();
        if (!Vector128.EqualsAll(vAlpha, Vector128.Create(0xFF000000u)))
            return true;
        for (; i < len; i += 4)
        {
            if (Unsafe.Add(ref dRef, i + 3) != 255) return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static (int X, int Si) ExpandRgb24NoneToRgbaVector128(ref byte sRef, ref byte dRef, int x, int si, int width)
    {
        Vector128<byte> alphaOr = AlphaOpaque128;
        int safeLimit = width - 2;

        if (Ssse3.IsSupported)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                Sse2.Or(Ssse3.Shuffle(raw, mask), alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
        }
        else
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128Native;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si));
                (Vector128.ShuffleNative(raw, mask) | alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
        }
        return (x, si);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static (int X, int Si) UnfilterRgb24UpToRgbaVector128(ref byte sRef, ref byte pRef, ref byte dRef, int x, int si, int width)
    {
        Vector128<byte> alphaOr = AlphaOpaque128;
        int safeLimit = width - 2;

        if (Ssse3.IsSupported)
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                int di = x << 2;
                Vector128<byte> raw = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                Vector128<byte> prev = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));
                Sse2.Or(Sse2.Add(raw, prev), alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }
        else
        {
            Vector128<byte> mask = Rgb24ToRgbaMask128Native;
            for (; x + 4 <= safeLimit; x += 4, si += 12)
            {
                int di = x << 2;
                Vector128<byte> raw = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, si)), mask);
                Vector128<byte> prev = Vector128.LoadUnsafe(ref Unsafe.Add(ref pRef, di));
                ((raw + prev) | alphaOr).StoreUnsafe(ref Unsafe.Add(ref dRef, di));
            }
        }
        return (x, si);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static (int S, int D) PackRgbaRowToRgb24Vector128(ref byte sRef, ref byte dRef, int s, int d, int srcStride, int dstStride)
    {
        int srcLimit = srcStride - 16;
        int dstLimit = dstStride - 16;
        Vector128<byte> shuf = RgbaToRgb24Mask128Native;
        while (s <= srcLimit && d <= dstLimit)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, s));
            Vector128.ShuffleNative(v, shuf).StoreUnsafe(ref Unsafe.Add(ref dRef, d));
            s += 16;
            d += 12;
        }
        return (s, d);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int FilterAdaptive5RowVector128(
        ref byte cur, ref byte prev, ref byte subRef, ref byte upRef, ref byte avgRef, ref byte paethRef,
        int idx, int stride, int bpp,
        ref ulong sadNone, ref ulong sadSub, ref ulong sadUp, ref ulong sadAvg, ref ulong sadPaeth)
    {
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<byte> mask7F = Vector128.Create((byte)0x7F);
        Vector128<ulong> vNone = Vector128<ulong>.Zero;
        Vector128<ulong> vSub = Vector128<ulong>.Zero;
        Vector128<ulong> vUp = Vector128<ulong>.Zero;
        Vector128<ulong> vAvg = Vector128<ulong>.Zero;
        Vector128<ulong> vPaeth = Vector128<ulong>.Zero;

        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            for (; idx + 16 <= stride; idx += 16)
            {
                Vector128<byte> c = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, idx));
                Vector128<byte> a = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, idx - bpp));
                Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref prev, idx));
                Vector128<byte> d = Vector128.LoadUnsafe(ref Unsafe.Add(ref prev, idx - bpp));

                Vector128<byte> dSub = Sse2.Subtract(c, a);
                Vector128<byte> dUp = Sse2.Subtract(c, b);
                Vector128<byte> avg = Sse2.Add(Sse2.And(a, b), Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(a, b).AsUInt16(), 1).AsByte(), mask7F));
                Vector128<byte> dAvg = Sse2.Subtract(c, avg);

                Vector128<short> pLo = PaethPredictor128(Sse2.UnpackLow(a, zero).AsInt16(), Sse2.UnpackLow(b, zero).AsInt16(), Sse2.UnpackLow(d, zero).AsInt16());
                Vector128<short> pHi = PaethPredictor128(Sse2.UnpackHigh(a, zero).AsInt16(), Sse2.UnpackHigh(b, zero).AsInt16(), Sse2.UnpackHigh(d, zero).AsInt16());
                Vector128<byte> dPaeth = Sse2.Subtract(c, Sse2.PackUnsignedSaturate(pLo, pHi));

                dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, idx));
                dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, idx));
                dAvg.StoreUnsafe(ref Unsafe.Add(ref avgRef, idx));
                dPaeth.StoreUnsafe(ref Unsafe.Add(ref paethRef, idx));

                vNone = Sse2.Add(vNone, Sse2.SumAbsoluteDifferences(Ssse3.Abs(c.AsSByte()), zero).AsUInt64());
                vSub = Sse2.Add(vSub, Sse2.SumAbsoluteDifferences(Ssse3.Abs(dSub.AsSByte()), zero).AsUInt64());
                vUp = Sse2.Add(vUp, Sse2.SumAbsoluteDifferences(Ssse3.Abs(dUp.AsSByte()), zero).AsUInt64());
                vAvg = Sse2.Add(vAvg, Sse2.SumAbsoluteDifferences(Ssse3.Abs(dAvg.AsSByte()), zero).AsUInt64());
                vPaeth = Sse2.Add(vPaeth, Sse2.SumAbsoluteDifferences(Ssse3.Abs(dPaeth.AsSByte()), zero).AsUInt64());
            }

            sadNone += vNone.GetElement(0) + vNone.GetElement(1);
            sadSub += vSub.GetElement(0) + vSub.GetElement(1);
            sadUp += vUp.GetElement(0) + vUp.GetElement(1);
            sadAvg += vAvg.GetElement(0) + vAvg.GetElement(1);
            sadPaeth += vPaeth.GetElement(0) + vPaeth.GetElement(1);
            return idx;
        }

        for (; idx + 16 <= stride; idx += 16)
        {
            Vector128<byte> c = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, idx));
            Vector128<byte> a = Vector128.LoadUnsafe(ref Unsafe.Add(ref cur, idx - bpp));
            Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref prev, idx));
            Vector128<byte> d = Vector128.LoadUnsafe(ref Unsafe.Add(ref prev, idx - bpp));

            Vector128<byte> dSub = c - a;
            Vector128<byte> dUp = c - b;
            Vector128<byte> avg = (a & b) + (Vector128.ShiftRightLogical((a ^ b).AsUInt16(), 1).AsByte() & mask7F);
            Vector128<byte> dAvg = c - avg;

            Vector128<short> pLo = PaethPredictor128(Vector128.WidenLower(a).AsInt16(), Vector128.WidenLower(b).AsInt16(), Vector128.WidenLower(d).AsInt16());
            Vector128<short> pHi = PaethPredictor128(Vector128.WidenUpper(a).AsInt16(), Vector128.WidenUpper(b).AsInt16(), Vector128.WidenUpper(d).AsInt16());
            Vector128<byte> dPaeth = c - Vector128.Narrow(pLo.AsUInt16(), pHi.AsUInt16());

            dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, idx));
            dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, idx));
            dAvg.StoreUnsafe(ref Unsafe.Add(ref avgRef, idx));
            dPaeth.StoreUnsafe(ref Unsafe.Add(ref paethRef, idx));

            sadNone += SumAbsSigned128Portable(c);
            sadSub += SumAbsSigned128Portable(dSub);
            sadUp += SumAbsSigned128Portable(dUp);
            sadAvg += SumAbsSigned128Portable(dAvg);
            sadPaeth += SumAbsSigned128Portable(dPaeth);
        }
        return idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethPredictor128(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        Vector128<short> pBase = (a + b) - (c + c);
        Vector128<short> pa = Vector128.Abs(b - c);
        Vector128<short> pb = Vector128.Abs(a - c);
        Vector128<short> pc = Vector128.Abs(pBase);
        Vector128<short> ab = Vector128.ConditionalSelect(Vector128.GreaterThan(pa, pb), b, a);
        Vector128<short> pMin = Vector128.Min(pa, pb);
        return Vector128.ConditionalSelect(Vector128.GreaterThan(pMin, pc), c, ab);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumAbsSigned128Portable(Vector128<byte> v)
    {
        Vector128<byte> abs = Vector128.Abs(v.AsSByte()).AsByte();
        Vector128<ushort> w = Vector128.WidenLower(abs) + Vector128.WidenUpper(abs);
        return (ulong)(w.GetElement(0) + w.GetElement(1) + w.GetElement(2) + w.GetElement(3) +
                       w.GetElement(4) + w.GetElement(5) + w.GetElement(6) + w.GetElement(7));
    }

    // Internal test / benchmark entry points (zero-overhead forwarding).
    internal static bool UnfilterUpBpp4ForTest(ref byte sRef, ref byte pRef, ref byte dRef, int len) =>
        UnfilterUpBpp4Simd(ref sRef, ref pRef, ref dRef, len);

    internal static void UnfilterSubBpp4ForTest(ref byte sRef, ref byte dRef, int len, ref uint alphaAnd) =>
        UnfilterSubBpp4(ref sRef, ref dRef, len, ref alphaAnd);

    internal static bool UnfilterAverageBpp4ForTest(ref byte sRef, ref byte pRef, ref byte dRef, int len) =>
        UnfilterAverageBpp4Simd(ref sRef, ref pRef, ref dRef, len);

    internal static bool UnfilterPaethBpp4Vector128ForTest(ref byte sRef, ref byte pRef, ref byte dRef, int len) =>
        UnfilterPaethBpp4Vector128(ref sRef, ref pRef, ref dRef, len);

    internal static void ExpandRgb24NoneToRgbaForTest(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width) =>
        ExpandRgb24NoneToRgbaSimd(src, dstRgba, width);

    internal static void UnfilterRgb24UpToRgbaForTest(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prevRgba, Span<byte> dstRgba, int width) =>
        UnfilterRgb24UpToRgbaSimd(src, prevRgba, dstRgba, width);

    internal static void PackRgbaRowToRgb24ForTest(ReadOnlySpan<byte> src, Span<byte> dst, int width) =>
        PackRgbaRowToRgb24(src, dst, width);

    internal static void FilterAdaptive5RowForTest(
        ref byte cur, ref byte prev, ref byte dst, ref byte subRef, ref byte upRef, ref byte avgRef, ref byte paethRef,
        int stride, int bpp, bool hasPrev) =>
        FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, bpp, hasPrev);

    internal static void FilterRowBandSimdForTest(ReadOnlySpan<byte> rgba, int width, int height, byte[] outScanlines) =>
        FilterRowBandSimd(rgba, width, 0, height, outScanlines);
}
