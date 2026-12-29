using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Decoder
{
    // ──────────────────────── Compile-time-folded Vector128<T> Micro-Helpers ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128ConvertToInt16Low(Vector128<byte> v)
    {
        if (Sse41.IsSupported) return Sse41.ConvertToVector128Int16(v);
        if (Sse2.IsSupported) return Sse2.UnpackLow(v, Vector128<byte>.Zero).AsInt16();
        return Vector128.WidenLower(v).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> V128ConvertToInt32Low(Vector128<short> v)
    {
        if (Sse41.IsSupported) return Sse41.ConvertToVector128Int32(v);
        return Vector128.WidenLower(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128ShiftRight8Bytes(Vector128<short> v)
    {
        if (Sse2.IsSupported) return Sse2.ShiftRightLogical128BitLane(v, 8);
        return Vector128.Create(v.AsUInt64().GetElement(1), 0UL).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128ShiftRight8Bytes(Vector128<byte> v)
    {
        if (Sse2.IsSupported) return Sse2.ShiftRightLogical128BitLane(v, 8);
        return Vector128.Create(v.AsUInt64().GetElement(1), 0UL).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128MultiplyHigh(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, b);
        Vector128<int> lo = Vector128.ShiftRightArithmetic(Vector128.WidenLower(a) * Vector128.WidenLower(b), 16);
        Vector128<int> hi = Vector128.ShiftRightArithmetic(Vector128.WidenUpper(a) * Vector128.WidenUpper(b), 16);
        return Vector128.Narrow(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128AddSaturate(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.AddSaturate(a, b);
        Vector128<short> sum = a + b;
        Vector128<short> ovf = (a ^ sum) & (b ^ sum);
        Vector128<short> mask = Vector128.ShiftRightArithmetic(ovf, 15);
        Vector128<short> sat = Vector128.ShiftRightArithmetic(a, 15) ^ Vector128.Create((short)0x7FFF);
        return Vector128.ConditionalSelect(mask, sat, sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128PackSignedSaturate(Vector128<int> lo, Vector128<int> hi)
    {
        if (Sse2.IsSupported) return Sse2.PackSignedSaturate(lo, hi);
        Vector128<int> minV = Vector128.Create((int)short.MinValue);
        Vector128<int> maxV = Vector128.Create((int)short.MaxValue);
        return Vector128.Narrow(
            Vector128.Min(Vector128.Max(lo, minV), maxV),
            Vector128.Min(Vector128.Max(hi, minV), maxV));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128PackUnsignedSaturate(Vector128<short> lo, Vector128<short> hi)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(lo, hi);
        Vector128<short> zero = Vector128<short>.Zero;
        Vector128<short> maxV = Vector128.Create((short)255);
        return Vector128.Narrow(
            Vector128.Min(Vector128.Max(lo, zero), maxV).AsUInt16(),
            Vector128.Min(Vector128.Max(hi, zero), maxV).AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128AddSaturateByte(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.AddSaturate(a, b);
        Vector128<byte> sum = a + b;
        return sum | Vector128.LessThan(sum, a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128SubtractSaturateByte(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SubtractSaturate(a, b);
        return Vector128.Max(a, b) - b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128UnpackLowInt16(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(
            a.GetElement(0), b.GetElement(0), a.GetElement(1), b.GetElement(1),
            a.GetElement(2), b.GetElement(2), a.GetElement(3), b.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> V128UnpackLowInt32(Vector128<int> a, Vector128<int> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(a.GetElement(0), b.GetElement(0), a.GetElement(1), b.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> V128UnpackHighInt32(Vector128<int> a, Vector128<int> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackHigh(a, b);
        return Vector128.Create(a.GetElement(2), b.GetElement(2), a.GetElement(3), b.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> V128UnpackLowInt64(Vector128<long> a, Vector128<long> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(a.GetElement(0), b.GetElement(0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> V128UnpackHighInt64(Vector128<long> a, Vector128<long> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackHigh(a, b);
        return Vector128.Create(a.GetElement(1), b.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128AvgBytePortable(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<byte> halfXor = Vector128.ShiftRightLogical((a ^ b).AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F);
        return (a | b) - halfXor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int V128SumBytes16(Vector128<byte> v)
    {
        if (Sse2.IsSupported)
        {
            Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(v, Vector128<byte>.Zero);
            return sad.GetElement(0) + sad.GetElement(4);
        }
        return Vector128.Sum(Vector128.WidenLower(v) + Vector128.WidenUpper(v));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int V128SumBytes8(Vector128<byte> v)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.SumAbsoluteDifferences(v, Vector128<byte>.Zero).ToScalar();
        }
        return Vector128.Sum(Vector128.WidenLower(v));
    }

    // ──────────────────────── Portable Vector128<T> Decoder Kernels ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose4x4Vector128(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = V128UnpackLowInt32(r0, r1);
        Vector128<int> t1 = V128UnpackHighInt32(r0, r1);
        Vector128<int> t2 = V128UnpackLowInt32(r2, r3);
        Vector128<int> t3 = V128UnpackHighInt32(r2, r3);
        r0 = V128UnpackLowInt64(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r1 = V128UnpackHighInt64(t0.AsInt64(), t2.AsInt64()).AsInt32();
        r2 = V128UnpackLowInt64(t1.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = V128UnpackHighInt64(t1.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void InverseWht4x4Vector128(Span<short> input)
    {
        if (input.Length < 16) return;
        ref short p = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(input);
        if (Sse41.IsSupported)
        {
            Vector128<short> s01 = Vector128.LoadUnsafe(ref p, 0);
            Vector128<short> s23 = Vector128.LoadUnsafe(ref p, 8);
            Vector128<int> r0 = Sse41.ConvertToVector128Int32(s01);
            Vector128<int> r1 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(s01, 8));
            Vector128<int> r2 = Sse41.ConvertToVector128Int32(s23);
            Vector128<int> r3 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(s23, 8));

            Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

            Vector128<int> a = r0 + r3;
            Vector128<int> b = r1 + r2;
            Vector128<int> c = r1 - r2;
            Vector128<int> d = r0 - r3;
            r0 = a + b;
            r1 = c + d;
            r2 = a - b;
            r3 = d - c;

            Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

            Vector128<int> v3 = Vector128.Create(3);
            a = r0 + r3;
            b = r1 + r2;
            c = r1 - r2;
            d = r0 - r3;
            Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(a + b + v3, 3),
                Sse2.ShiftRightArithmetic(c + d + v3, 3)).StoreUnsafe(ref p, 0);
            Sse2.PackSignedSaturate(
                Sse2.ShiftRightArithmetic(a - b + v3, 3),
                Sse2.ShiftRightArithmetic(d - c + v3, 3)).StoreUnsafe(ref p, 8);
            return;
        }
        InverseWht4x4PortableVector128(ref p);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InverseWht4x4PortableVector128(ref short p)
    {
        Vector128<short> s01 = Vector128.LoadUnsafe(ref p, 0);
        Vector128<short> s23 = Vector128.LoadUnsafe(ref p, 8);
        Vector128<int> r0 = V128ConvertToInt32Low(s01);
        Vector128<int> r1 = V128ConvertToInt32Low(V128ShiftRight8Bytes(s01));
        Vector128<int> r2 = V128ConvertToInt32Low(s23);
        Vector128<int> r3 = V128ConvertToInt32Low(V128ShiftRight8Bytes(s23));

        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

        Vector128<int> a = r0 + r3;
        Vector128<int> b = r1 + r2;
        Vector128<int> c = r1 - r2;
        Vector128<int> d = r0 - r3;
        r0 = a + b;
        r1 = c + d;
        r2 = a - b;
        r3 = d - c;

        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

        Vector128<int> v3 = Vector128.Create(3);
        a = r0 + r3;
        b = r1 + r2;
        c = r1 - r2;
        d = r0 - r3;
        V128PackSignedSaturate(
            Vector128.ShiftRightArithmetic(a + b + v3, 3),
            Vector128.ShiftRightArithmetic(c + d + v3, 3)).StoreUnsafe(ref p, 0);
        V128PackSignedSaturate(
            Vector128.ShiftRightArithmetic(a - b + v3, 3),
            Vector128.ShiftRightArithmetic(d - c + v3, 3)).StoreUnsafe(ref p, 8);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddDcOnly4x4Vector128(int dc, ref byte planeBase, int stride, int px, int py)
    {
        int delta = (dc + 4) >> 3;
        if (delta == 0) return;

        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        uint r0 = Unsafe.ReadUnaligned<uint>(ref dst);
        uint r1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, stride));
        uint r2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 2 * stride));
        uint r3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 3 * stride));
        Vector128<byte> v = Vector128.Create(r0, r1, r2, r3).AsByte();
        Vector128<uint> res = delta > 0
            ? V128AddSaturateByte(v, Vector128.Create((byte)Math.Min(delta, 255))).AsUInt32()
            : V128SubtractSaturateByte(v, Vector128.Create((byte)Math.Min(-delta, 255))).AsUInt32();
        Unsafe.WriteUnaligned(ref dst, res.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), res.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), res.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), res.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPackedDeltas4x4Vector128(Vector128<short> d01, Vector128<short> d23, ref byte dst, int stride)
    {
        uint p0 = Unsafe.ReadUnaligned<uint>(ref dst);
        uint p1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, stride));
        uint p2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 2 * stride));
        uint p3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, 3 * stride));
        Vector128<byte> pred = Vector128.Create(p0, p1, p2, p3).AsByte();
        Vector128<short> sum01 = V128AddSaturate(V128ConvertToInt16Low(pred), d01);
        Vector128<short> sum23 = V128AddSaturate(V128ConvertToInt16Low(V128ShiftRight8Bytes(pred)), d23);
        Vector128<uint> res = V128PackUnsignedSaturate(sum01, sum23).AsUInt32();
        Unsafe.WriteUnaligned(ref dst, res.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), res.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), res.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), res.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddIdct4x4DcAc1Vector128(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        int i0 = inRef;
        int i1 = Unsafe.Add(ref inRef, 1);
        inRef = 0;
        Unsafe.Add(ref inRef, 1) = 0;

        int c1 = (i1 * sinpi8) >> 16;
        int d1 = i1 + ((i1 * cospi8) >> 16);
        short s0 = (short)Math.Clamp((i0 + d1 + 4) >> 3, short.MinValue, short.MaxValue);
        short s1 = (short)Math.Clamp((i0 + c1 + 4) >> 3, short.MinValue, short.MaxValue);
        short s2 = (short)Math.Clamp((i0 - c1 + 4) >> 3, short.MinValue, short.MaxValue);
        short s3 = (short)Math.Clamp((i0 - d1 + 4) >> 3, short.MinValue, short.MaxValue);
        Vector128<short> dRow = Vector128.Create(s0, s1, s2, s3, s0, s1, s2, s3);
        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        AddPackedDeltas4x4Vector128(dRow, dRow, ref dst, stride);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddIdct4x4DcAc2Vector128(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        int dc = inRef;
        int h1 = Unsafe.Add(ref inRef, 1);
        int v1 = Unsafe.Add(ref inRef, 4);
        inRef = 0;
        Unsafe.Add(ref inRef, 1) = 0;
        Unsafe.Add(ref inRef, 4) = 0;

        int vc1 = (v1 * sinpi8) >> 16;
        int vd1 = v1 + ((v1 * cospi8) >> 16);
        int t0 = dc + vd1;
        int t1 = dc + vc1;
        int t2 = dc - vc1;
        int t3 = dc - vd1;

        int hc1 = (h1 * sinpi8) >> 16;
        int hd1 = h1 + ((h1 * cospi8) >> 16);

        Vector128<int> hVec = Vector128.Create(hd1 + 4, hc1 + 4, -hc1 + 4, -hd1 + 4);
        Vector128<short> d01 = V128PackSignedSaturate(
            Vector128.ShiftRightArithmetic(Vector128.Create(t0) + hVec, 3),
            Vector128.ShiftRightArithmetic(Vector128.Create(t1) + hVec, 3));
        Vector128<short> d23 = V128PackSignedSaturate(
            Vector128.ShiftRightArithmetic(Vector128.Create(t2) + hVec, 3),
            Vector128.ShiftRightArithmetic(Vector128.Create(t3) + hVec, 3));
        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        AddPackedDeltas4x4Vector128(d01, d23, ref dst, stride);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddIdct4x4AndClearVector128(ref short inRef, ref byte planeBase, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;

        Vector128<short> vCos = Vector128.Create((short)cospi8);
        Vector128<short> vSinM = Vector128.Create((short)(sinpi8 - 65536)); // -30068
        Vector128<short> vFour = Vector128.Create((short)4);

        Vector128<short> s01 = Vector128.LoadUnsafe(ref inRef, 0);
        Vector128<short> s23 = Vector128.LoadUnsafe(ref inRef, 8);
        Vector128<short>.Zero.StoreUnsafe(ref inRef, 0);
        Vector128<short>.Zero.StoreUnsafe(ref inRef, 8);

        Vector128<short> x0 = s01;
        Vector128<short> x1 = V128ShiftRight8Bytes(s01);
        Vector128<short> x2 = s23;
        Vector128<short> x3 = V128ShiftRight8Bytes(s23);

        // Pass 1 across columns
        Vector128<short> a1 = x0 + x2;
        Vector128<short> b1 = x0 - x2;
        Vector128<short> t1 = x1 + V128MultiplyHigh(x1, vSinM);
        Vector128<short> t2 = x3 + V128MultiplyHigh(x3, vCos);
        Vector128<short> c1 = t1 - t2;
        t1 = x1 + V128MultiplyHigh(x1, vCos);
        t2 = x3 + V128MultiplyHigh(x3, vSinM);
        Vector128<short> d1 = t1 + t2;

        Vector128<short> r0 = a1 + d1;
        Vector128<short> r1 = b1 + c1;
        Vector128<short> r2 = b1 - c1;
        Vector128<short> r3 = a1 - d1;

        // 4×4 short transpose
        Vector128<short> u0 = V128UnpackLowInt16(r0, r1);
        Vector128<short> u1 = V128UnpackLowInt16(r2, r3);
        Vector128<short> p01 = V128UnpackLowInt32(u0.AsInt32(), u1.AsInt32()).AsInt16();
        Vector128<short> p23 = V128UnpackHighInt32(u0.AsInt32(), u1.AsInt32()).AsInt16();
        r0 = p01;
        r1 = V128ShiftRight8Bytes(p01);
        r2 = p23;
        r3 = V128ShiftRight8Bytes(p23);

        // Pass 2 across rows
        a1 = r0 + r2;
        b1 = r0 - r2;
        t1 = r1 + V128MultiplyHigh(r1, vSinM);
        t2 = r3 + V128MultiplyHigh(r3, vCos);
        c1 = t1 - t2;
        t1 = r1 + V128MultiplyHigh(r1, vCos);
        t2 = r3 + V128MultiplyHigh(r3, vSinM);
        d1 = t1 + t2;

        r0 = a1 + d1;
        r1 = b1 + c1;
        r2 = b1 - c1;
        r3 = a1 - d1;

        u0 = V128UnpackLowInt16(r0, r1);
        u1 = V128UnpackLowInt16(r2, r3);
        Vector128<short> d01 = Vector128.ShiftRightArithmetic(V128UnpackLowInt32(u0.AsInt32(), u1.AsInt32()).AsInt16() + vFour, 3);
        Vector128<short> d23 = Vector128.ShiftRightArithmetic(V128UnpackHighInt32(u0.AsInt32(), u1.AsInt32()).AsInt16() + vFour, 3);
        ref byte dst = ref Unsafe.Add(ref planeBase, (py * stride) + px);
        AddPackedDeltas4x4Vector128(d01, d23, ref dst, stride);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PredictTm16x16Vector128(ref byte dst, int stride, int x, int y, byte tl)
    {
        Vector128<short> vTl = Vector128.Create((short)tl);
        Vector128<short> topLo, topHi;
        if (y > 0)
        {
            Vector128<byte> top = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref dst, stride));
            topLo = V128ConvertToInt16Low(top) - vTl;
            topHi = V128ConvertToInt16Low(V128ShiftRight8Bytes(top)) - vTl;
        }
        else
        {
            topLo = topHi = Vector128.Create((short)(127 - tl));
        }

        for (int r = 0; r < 16; r++)
        {
            ref byte row = ref Unsafe.Add(ref dst, r * stride);
            Vector128<short> lv = Vector128.Create(x > 0 ? (short)Unsafe.Subtract(ref row, 1) : (short)129);
            V128PackUnsignedSaturate(lv + topLo, lv + topHi).StoreUnsafe(ref row);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PredictTm8x8Vector128(ref byte dst, int stride, int x, int y, byte tl)
    {
        Vector128<short> topVec = y > 0
            ? V128ConvertToInt16Low(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Subtract(ref dst, stride))).AsByte())
            : Vector128.Create((short)127);
        Vector128<short> topDelta = topVec - Vector128.Create((short)tl);
        for (int r = 0; r < 8; r++)
        {
            ref byte row = ref Unsafe.Add(ref dst, r * stride);
            Vector128<short> lv = Vector128.Create(x > 0 ? (short)Unsafe.Subtract(ref row, 1) : (short)129);
            Vector128<short> v = lv + topDelta;
            Unsafe.WriteUnaligned(ref row, V128PackUnsignedSaturate(v, v).AsUInt64().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Predict4x4TmVector128(ref byte dst, int stride, int x, int y, byte tl)
    {
        uint topRaw = y > 0 ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Subtract(ref dst, stride)) : 0x7F7F7F7Fu;
        Vector128<short> top4 = V128ConvertToInt16Low(Vector128.CreateScalarUnsafe(topRaw).AsByte()) - Vector128.Create((short)tl);
        Vector128<short> topDelta2 = V128UnpackLowInt64(top4.AsInt64(), top4.AsInt64()).AsInt16();
        short l0, l1, l2, l3;
        if (x > 0)
        {
            ref byte left = ref Unsafe.Subtract(ref dst, 1);
            l0 = left;
            l1 = Unsafe.Add(ref left, stride);
            l2 = Unsafe.Add(ref left, 2 * stride);
            l3 = Unsafe.Add(ref left, 3 * stride);
        }
        else
        {
            l0 = l1 = l2 = l3 = 129;
        }
        Vector128<short> r01 = Vector128.Create(l0, l0, l0, l0, l1, l1, l1, l1) + topDelta2;
        Vector128<short> r23 = Vector128.Create(l2, l2, l2, l2, l3, l3, l3, l3) + topDelta2;
        Vector128<uint> packed = V128PackUnsignedSaturate(r01, r23).AsUInt32();
        Unsafe.WriteUnaligned(ref dst, packed.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), packed.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), packed.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), packed.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Avg3U32Vector128(uint a, uint b, uint c)
    {
        Vector128<byte> va = Vector128.CreateScalarUnsafe(a).AsByte();
        Vector128<byte> vb = Vector128.CreateScalarUnsafe(b).AsByte();
        Vector128<byte> vc = Vector128.CreateScalarUnsafe(c).AsByte();
        if (Sse2.IsSupported)
        {
            Vector128<byte> avgAcSse = Sse2.Average(va, vc);
            Vector128<byte> corrSse = Sse2.And(Sse2.And(Sse2.Xor(va, vc), Sse2.Xor(avgAcSse, vb)), Vector128.Create((byte)1));
            return Sse2.Subtract(Sse2.Average(avgAcSse, vb), corrSse).AsUInt32().ToScalar();
        }
        Vector128<byte> avgAc = V128AvgBytePortable(va, vc);
        Vector128<byte> corr = (va ^ vc) & (avgAc ^ vb) & Vector128.Create((byte)1);
        return (V128AvgBytePortable(avgAc, vb) - corr).AsUInt32().ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte Avg3Vector128ForTest(byte a, byte b, byte c) =>
        (byte)(Avg3U32Vector128(a, b, c) & 0xFFu);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PredictNxNForTest(ref byte pBase, int stride, int x, int y, int n, int mode) =>
        PredictNxN(ref pBase, stride, x, y, n, mode);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Predict4x4ForTest(ref byte pBase, int stride, int x, int y, int mode) =>
        Predict4x4(ref pBase, stride, x, y, mode);
}
