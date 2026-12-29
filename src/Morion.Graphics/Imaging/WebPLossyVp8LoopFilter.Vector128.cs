using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8LoopFilter
{
    // ──────────────────────── Compile-time-folded 128-bit Helpers ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128AddSaturate(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.AddSaturate(a, b);
        Vector128<byte> s = a + b;
        return s | Vector128.LessThan(s, a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128SubtractSaturate(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SubtractSaturate(a, b);
        return Vector128.Max(a, b) - b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsDiff128(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.Or(Sse2.SubtractSaturate(a, b), Sse2.SubtractSaturate(b, a));
        return Vector128.Max(a, b) - Vector128.Min(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ComputeEdgeMask128(
        Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1, int thresh)
    {
        if (Sse2.IsSupported)
        {
            Vector128<byte> d0s = AbsDiff128(p0, q0);
            Vector128<byte> d1s = AbsDiff128(p1, q1);
            Vector128<byte> d0x2s = Sse2.AddSaturate(d0s, d0s);
            Vector128<byte> d1Halfs = Sse2.And(Sse2.ShiftRightLogical(d1s.AsUInt16(), 1).AsByte(), Vector128.Create((byte)0x7F));
            Vector128<byte> edgeSums = Sse2.AddSaturate(d0x2s, d1Halfs);
            return Sse2.CompareEqual(Sse2.SubtractSaturate(edgeSums, Vector128.Create((byte)thresh)), Vector128<byte>.Zero);
        }
        Vector128<byte> d0 = AbsDiff128(p0, q0);
        Vector128<byte> d1 = AbsDiff128(p1, q1);
        Vector128<byte> d0x2 = V128AddSaturate(d0, d0);
        Vector128<byte> d1Half = Vector128.ShiftRightLogical(d1.AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F);
        Vector128<byte> edgeSum = V128AddSaturate(d0x2, d1Half);
        return Vector128.Equals(V128SubtractSaturate(edgeSum, Vector128.Create((byte)thresh)), Vector128<byte>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ComputeNormalMask128(
        Vector128<byte> p3, Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> p0,
        Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, out Vector128<byte> maxInnerHev)
    {
        if (Sse2.IsSupported)
        {
            Vector128<byte> edgeOkS = ComputeEdgeMask128(p1, p0, q0, q1, thresh);
            Vector128<byte> m1s = Sse2.Max(AbsDiff128(p3, p2), AbsDiff128(p2, p1));
            maxInnerHev = Sse2.Max(AbsDiff128(p1, p0), AbsDiff128(q1, q0));
            Vector128<byte> m3s = Sse2.Max(AbsDiff128(q3, q2), AbsDiff128(q2, q1));
            Vector128<byte> maxInnerS = Sse2.Max(m1s, Sse2.Max(maxInnerHev, m3s));
            Vector128<byte> innerOkS = Sse2.CompareEqual(Sse2.SubtractSaturate(maxInnerS, Vector128.Create((byte)ithresh)), Vector128<byte>.Zero);
            return Sse2.And(edgeOkS, innerOkS);
        }
        Vector128<byte> edgeOk = ComputeEdgeMask128(p1, p0, q0, q1, thresh);
        Vector128<byte> m1 = Vector128.Max(AbsDiff128(p3, p2), AbsDiff128(p2, p1));
        maxInnerHev = Vector128.Max(AbsDiff128(p1, p0), AbsDiff128(q1, q0));
        Vector128<byte> m3 = Vector128.Max(AbsDiff128(q3, q2), AbsDiff128(q2, q1));
        Vector128<byte> maxInner = Vector128.Max(m1, Vector128.Max(maxInnerHev, m3));
        Vector128<byte> innerOk = Vector128.Equals(V128SubtractSaturate(maxInner, Vector128.Create((byte)ithresh)), Vector128<byte>.Zero);
        return edgeOk & innerOk;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp7_128(Vector128<short> v) =>
        Sse2.IsSupported
            ? Sse2.Max(Sse2.Min(v, Vector128.Create((short)127)), Vector128.Create((short)-128))
            : Vector128.Max(Vector128.Min(v, Vector128.Create((short)127)), Vector128.Create((short)-128));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp5_128(Vector128<short> v) =>
        Sse2.IsSupported
            ? Sse2.Max(Sse2.Min(v, Vector128.Create((short)15)), Vector128.Create((short)-16))
            : Vector128.Max(Vector128.Min(v, Vector128.Create((short)15)), Vector128.Create((short)-16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128ConvertToInt16Low(Vector128<byte> v)
    {
        if (Sse41.IsSupported) return Sse41.ConvertToVector128Int16(v);
        if (Sse2.IsSupported) return Sse2.UnpackLow(v, Vector128<byte>.Zero).AsInt16();
        return Vector128.WidenLower(v).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128ConvertToInt16LowSigned(Vector128<sbyte> v)
    {
        if (Sse41.IsSupported) return Sse41.ConvertToVector128Int16(v);
        return Vector128.WidenLower(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackToBytes8(Vector128<short> v)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(v, v);
        Vector128<ushort> c = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)255)).AsUInt16();
        return Vector128.Narrow(c, c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool V128MaskAny8(Vector128<byte> mask)
    {
        if (Sse2.IsSupported) return (Sse2.MoveMask(mask) & 0xFF) != 0;
        return mask.AsUInt64().GetElement(0) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128Blend8(Vector128<byte> ifZero, Vector128<byte> ifMask, Vector128<byte> mask)
    {
        if (Sse41.IsSupported) return Sse41.BlendVariable(ifZero, ifMask, mask);
        return Vector128.ConditionalSelect(mask, ifMask, ifZero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V128MulLow(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyLow(a, b);
        return a * b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128UnpackLowByte(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(
            a.GetElement(0), b.GetElement(0), a.GetElement(1), b.GetElement(1),
            a.GetElement(2), b.GetElement(2), a.GetElement(3), b.GetElement(3),
            a.GetElement(4), b.GetElement(4), a.GetElement(5), b.GetElement(5),
            a.GetElement(6), b.GetElement(6), a.GetElement(7), b.GetElement(7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> V128UnpackLowUInt16(Vector128<ushort> a, Vector128<ushort> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(
            a.GetElement(0), b.GetElement(0), a.GetElement(1), b.GetElement(1),
            a.GetElement(2), b.GetElement(2), a.GetElement(3), b.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> V128UnpackHighUInt16(Vector128<ushort> a, Vector128<ushort> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackHigh(a, b);
        return Vector128.Create(
            a.GetElement(4), b.GetElement(4), a.GetElement(5), b.GetElement(5),
            a.GetElement(6), b.GetElement(6), a.GetElement(7), b.GetElement(7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> V128UnpackLowUInt32(Vector128<uint> a, Vector128<uint> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackLow(a, b);
        return Vector128.Create(a.GetElement(0), b.GetElement(0), a.GetElement(1), b.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> V128UnpackHighUInt32(Vector128<uint> a, Vector128<uint> b)
    {
        if (Sse2.IsSupported) return Sse2.UnpackHigh(a, b);
        return Vector128.Create(a.GetElement(2), b.GetElement(2), a.GetElement(3), b.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V128ShiftRight8Bytes(Vector128<byte> v)
    {
        if (Sse2.IsSupported) return Sse2.ShiftRightLogical128BitLane(v, 8);
        return Vector128.Create(v.AsUInt64().GetElement(1), 0UL).AsByte();
    }

    // ──────────────────────── 8-wide Core Kernels (SSE4.1 / Portable Vector128<T>) ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterMacroblock8Sse(
        Vector128<byte> p3, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> maskS = ComputeNormalMask128(p3, p2, p1, p0, q0, q1, q2, q3, thresh, ithresh, out Vector128<byte> maxInnerHevS);
        if ((Sse2.MoveMask(maskS) & 0xFF) == 0) return false;

        Vector128<byte> notHevS = Sse2.CompareEqual(Sse2.SubtractSaturate(maxInnerHevS, Vector128.Create((byte)hevThresh)), Vector128<byte>.Zero);
        Vector128<byte> hevMaskS = Sse2.AndNot(notHevS, maskS);
        Vector128<byte> smoothMaskS = Sse2.And(notHevS, maskS);

        Vector128<short> vp1S = Sse41.ConvertToVector128Int16(p1);
        Vector128<short> vp0S = Sse41.ConvertToVector128Int16(p0);
        Vector128<short> vq0S = Sse41.ConvertToVector128Int16(q0);
        Vector128<short> vq1S = Sse41.ConvertToVector128Int16(q1);

        Vector128<short> diffS = vq0S - vp0S;
        Vector128<short> rawAS = (diffS + diffS + diffS) + Clamp7_128(vp1S - vq1S);

        Vector128<byte> outP0S = p0;
        Vector128<byte> outQ0S = q0;

        if ((Sse2.MoveMask(smoothMaskS) & 0xFF) != 0)
        {
            Vector128<short> vp2S = Sse41.ConvertToVector128Int16(p2);
            Vector128<short> vq2S = Sse41.ConvertToVector128Int16(q2);
            Vector128<short> aS = Clamp7_128(rawAS);
            Vector128<short> v63S = Vector128.Create((short)63);
            Vector128<short> s1S = Sse2.ShiftRightArithmetic(Sse2.MultiplyLow(aS, Vector128.Create((short)27)) + v63S, 7);
            Vector128<short> s2S = Sse2.ShiftRightArithmetic(Sse2.MultiplyLow(aS, Vector128.Create((short)18)) + v63S, 7);
            Vector128<short> s3S = Sse2.ShiftRightArithmetic(Sse2.MultiplyLow(aS, Vector128.Create((short)9)) + v63S, 7);

            p2 = Sse41.BlendVariable(p2, PackToBytes8(vp2S + s3S), smoothMaskS);
            p1 = Sse41.BlendVariable(p1, PackToBytes8(vp1S + s2S), smoothMaskS);
            outP0S = Sse41.BlendVariable(outP0S, PackToBytes8(vp0S + s1S), smoothMaskS);
            outQ0S = Sse41.BlendVariable(outQ0S, PackToBytes8(vq0S - s1S), smoothMaskS);
            q1 = Sse41.BlendVariable(q1, PackToBytes8(vq1S - s2S), smoothMaskS);
            q2 = Sse41.BlendVariable(q2, PackToBytes8(vq2S - s3S), smoothMaskS);
        }

        if ((Sse2.MoveMask(hevMaskS) & 0xFF) != 0)
        {
            Vector128<short> a1S = Clamp5_128(Sse2.ShiftRightArithmetic(rawAS + Vector128.Create((short)4), 3));
            Vector128<short> a2S = Clamp5_128(Sse2.ShiftRightArithmetic(rawAS + Vector128.Create((short)3), 3));
            outP0S = Sse41.BlendVariable(outP0S, PackToBytes8(vp0S + a2S), hevMaskS);
            outQ0S = Sse41.BlendVariable(outQ0S, PackToBytes8(vq0S - a1S), hevMaskS);
        }

        p0 = outP0S;
        q0 = outQ0S;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool FilterMacroblock8Vector128(
        Vector128<byte> p3, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh) =>
        Sse2.IsSupported && Sse41.IsSupported
            ? FilterMacroblock8Sse(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)
            : FilterMacroblock8PortableVector128(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FilterMacroblock8PortableVector128(
        Vector128<byte> p3, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> mask = ComputeNormalMask128(p3, p2, p1, p0, q0, q1, q2, q3, thresh, ithresh, out Vector128<byte> maxInnerHev);
        if (!V128MaskAny8(mask)) return false;

        Vector128<byte> notHev = Vector128.Equals(V128SubtractSaturate(maxInnerHev, Vector128.Create((byte)hevThresh)), Vector128<byte>.Zero);
        Vector128<byte> hevMask = Vector128.AndNot(mask, notHev);
        Vector128<byte> smoothMask = notHev & mask;

        Vector128<short> vp1 = V128ConvertToInt16Low(p1);
        Vector128<short> vp0 = V128ConvertToInt16Low(p0);
        Vector128<short> vq0 = V128ConvertToInt16Low(q0);
        Vector128<short> vq1 = V128ConvertToInt16Low(q1);

        Vector128<short> diff = vq0 - vp0;
        Vector128<short> rawA = (diff + diff + diff) + Clamp7_128(vp1 - vq1);

        Vector128<byte> outP0 = p0;
        Vector128<byte> outQ0 = q0;

        if (V128MaskAny8(smoothMask))
        {
            Vector128<short> vp2 = V128ConvertToInt16Low(p2);
            Vector128<short> vq2 = V128ConvertToInt16Low(q2);
            Vector128<short> a = Clamp7_128(rawA);
            Vector128<short> v63 = Vector128.Create((short)63);
            Vector128<short> s1 = Vector128.ShiftRightArithmetic(V128MulLow(a, Vector128.Create((short)27)) + v63, 7);
            Vector128<short> s2 = Vector128.ShiftRightArithmetic(V128MulLow(a, Vector128.Create((short)18)) + v63, 7);
            Vector128<short> s3 = Vector128.ShiftRightArithmetic(V128MulLow(a, Vector128.Create((short)9)) + v63, 7);

            p2 = V128Blend8(p2, PackToBytes8(vp2 + s3), smoothMask);
            p1 = V128Blend8(p1, PackToBytes8(vp1 + s2), smoothMask);
            outP0 = V128Blend8(outP0, PackToBytes8(vp0 + s1), smoothMask);
            outQ0 = V128Blend8(outQ0, PackToBytes8(vq0 - s1), smoothMask);
            q1 = V128Blend8(q1, PackToBytes8(vq1 - s2), smoothMask);
            q2 = V128Blend8(q2, PackToBytes8(vq2 - s3), smoothMask);
        }

        if (V128MaskAny8(hevMask))
        {
            Vector128<short> a1 = Clamp5_128(Vector128.ShiftRightArithmetic(rawA + Vector128.Create((short)4), 3));
            Vector128<short> a2 = Clamp5_128(Vector128.ShiftRightArithmetic(rawA + Vector128.Create((short)3), 3));
            outP0 = V128Blend8(outP0, PackToBytes8(vp0 + a2), hevMask);
            outQ0 = V128Blend8(outQ0, PackToBytes8(vq0 - a1), hevMask);
        }

        p0 = outP0;
        q0 = outQ0;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool FilterSubblock8Vector128(
        Vector128<byte> p3, Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> mask = ComputeNormalMask128(p3, p2, p1, p0, q0, q1, q2, q3, thresh, ithresh, out Vector128<byte> maxInnerHev);
        if (!V128MaskAny8(mask)) return false;

        Vector128<byte> notHev = Vector128.Equals(V128SubtractSaturate(maxInnerHev, Vector128.Create((byte)hevThresh)), Vector128<byte>.Zero);
        Vector128<byte> hevMask = Vector128.AndNot(mask, notHev);
        Vector128<byte> smoothMask = notHev & mask;

        Vector128<short> vp1 = V128ConvertToInt16Low(p1);
        Vector128<short> vp0 = V128ConvertToInt16Low(p0);
        Vector128<short> vq0 = V128ConvertToInt16Low(q0);
        Vector128<short> vq1 = V128ConvertToInt16Low(q1);

        Vector128<short> hevMask16 = V128ConvertToInt16LowSigned(hevMask.AsSByte());
        Vector128<short> outer = Clamp7_128(vp1 - vq1) & hevMask16;
        Vector128<short> diff = vq0 - vp0;
        Vector128<short> a = (diff + diff + diff) + outer;
        Vector128<short> a1 = Clamp5_128(Vector128.ShiftRightArithmetic(a + Vector128.Create((short)4), 3));
        Vector128<short> a2 = Clamp5_128(Vector128.ShiftRightArithmetic(a + Vector128.Create((short)3), 3));
        Vector128<short> a3 = Vector128.ShiftRightArithmetic(a1 + Vector128.Create((short)1), 1);

        p1 = V128Blend8(p1, PackToBytes8(vp1 + a3), smoothMask);
        p0 = V128Blend8(p0, PackToBytes8(vp0 + a2), mask);
        q0 = V128Blend8(q0, PackToBytes8(vq0 - a1), mask);
        q1 = V128Blend8(q1, PackToBytes8(vq1 - a3), smoothMask);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool FilterSimple8Vector128(
        Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, int thresh)
    {
        Vector128<byte> mask = ComputeEdgeMask128(p1, p0, q0, q1, thresh);
        if (!V128MaskAny8(mask)) return false;

        Vector128<short> vp1 = V128ConvertToInt16Low(p1);
        Vector128<short> vp0 = V128ConvertToInt16Low(p0);
        Vector128<short> vq0 = V128ConvertToInt16Low(q0);
        Vector128<short> vq1 = V128ConvertToInt16Low(q1);

        Vector128<short> diff = vq0 - vp0;
        Vector128<short> a = (diff + diff + diff) + Clamp7_128(vp1 - vq1);
        Vector128<short> a1 = Clamp5_128(Vector128.ShiftRightArithmetic(a + Vector128.Create((short)4), 3));
        Vector128<short> a2 = Clamp5_128(Vector128.ShiftRightArithmetic(a + Vector128.Create((short)3), 3));

        p0 = V128Blend8(p0, PackToBytes8(vp0 + a2), mask);
        q0 = V128Blend8(q0, PackToBytes8(vq0 - a1), mask);
        return true;
    }

    // ──────────────────────── 8-wide Horizontal (Chroma / Luma Half) ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load8(ref byte r) =>
        Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref r)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8(ref byte r, Vector128<byte> v) =>
        Unsafe.WriteUnaligned(ref r, v.AsUInt64().ToScalar());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MacroblockEdgeHoriz8Vector128(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = Load8(ref Unsafe.Subtract(ref rowRef, 4 * stride));
        Vector128<byte> p2 = Load8(ref Unsafe.Subtract(ref rowRef, 3 * stride));
        Vector128<byte> p1 = Load8(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        Vector128<byte> p0 = Load8(ref Unsafe.Subtract(ref rowRef, stride));
        Vector128<byte> q0 = Load8(ref rowRef);
        Vector128<byte> q1 = Load8(ref Unsafe.Add(ref rowRef, stride));
        Vector128<byte> q2 = Load8(ref Unsafe.Add(ref rowRef, 2 * stride));
        Vector128<byte> q3 = Load8(ref Unsafe.Add(ref rowRef, 3 * stride));

        bool changed = Sse2.IsSupported && Sse41.IsSupported
            ? FilterMacroblock8Sse(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)
            : FilterMacroblock8PortableVector128(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh);
        if (!changed) return;

        Store8(ref Unsafe.Subtract(ref rowRef, 3 * stride), p2);
        Store8(ref Unsafe.Subtract(ref rowRef, 2 * stride), p1);
        Store8(ref Unsafe.Subtract(ref rowRef, stride), p0);
        Store8(ref rowRef, q0);
        Store8(ref Unsafe.Add(ref rowRef, stride), q1);
        Store8(ref Unsafe.Add(ref rowRef, 2 * stride), q2);
    }

    internal static void SubblockEdgeHoriz8Vector128(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = Load8(ref Unsafe.Subtract(ref rowRef, 4 * stride));
        Vector128<byte> p2 = Load8(ref Unsafe.Subtract(ref rowRef, 3 * stride));
        Vector128<byte> p1 = Load8(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        Vector128<byte> p0 = Load8(ref Unsafe.Subtract(ref rowRef, stride));
        Vector128<byte> q0 = Load8(ref rowRef);
        Vector128<byte> q1 = Load8(ref Unsafe.Add(ref rowRef, stride));
        Vector128<byte> q2 = Load8(ref Unsafe.Add(ref rowRef, 2 * stride));
        Vector128<byte> q3 = Load8(ref Unsafe.Add(ref rowRef, 3 * stride));

        if (!FilterSubblock8Vector128(p3, p2, ref p1, ref p0, ref q0, ref q1, q2, q3, thresh, ithresh, hevThresh)) return;

        Store8(ref Unsafe.Subtract(ref rowRef, 2 * stride), p1);
        Store8(ref Unsafe.Subtract(ref rowRef, stride), p0);
        Store8(ref rowRef, q0);
        Store8(ref Unsafe.Add(ref rowRef, stride), q1);
    }

    // ──────────────────────── 8×8 Transposed Vertical ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose8x8Vector128(
        ref Vector128<byte> r0, ref Vector128<byte> r1, ref Vector128<byte> r2, ref Vector128<byte> r3,
        ref Vector128<byte> r4, ref Vector128<byte> r5, ref Vector128<byte> r6, ref Vector128<byte> r7)
    {
        Vector128<byte> a0 = V128UnpackLowByte(r0, r1);
        Vector128<byte> a1 = V128UnpackLowByte(r2, r3);
        Vector128<byte> a2 = V128UnpackLowByte(r4, r5);
        Vector128<byte> a3 = V128UnpackLowByte(r6, r7);

        Vector128<ushort> b0 = V128UnpackLowUInt16(a0.AsUInt16(), a1.AsUInt16());
        Vector128<ushort> b1 = V128UnpackHighUInt16(a0.AsUInt16(), a1.AsUInt16());
        Vector128<ushort> b2 = V128UnpackLowUInt16(a2.AsUInt16(), a3.AsUInt16());
        Vector128<ushort> b3 = V128UnpackHighUInt16(a2.AsUInt16(), a3.AsUInt16());

        Vector128<byte> c01 = V128UnpackLowUInt32(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        Vector128<byte> c23 = V128UnpackHighUInt32(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        Vector128<byte> c45 = V128UnpackLowUInt32(b1.AsUInt32(), b3.AsUInt32()).AsByte();
        Vector128<byte> c67 = V128UnpackHighUInt32(b1.AsUInt32(), b3.AsUInt32()).AsByte();

        r0 = c01;
        r1 = V128ShiftRight8Bytes(c01);
        r2 = c23;
        r3 = V128ShiftRight8Bytes(c23);
        r4 = c45;
        r5 = V128ShiftRight8Bytes(c45);
        r6 = c67;
        r7 = V128ShiftRight8Bytes(c67);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MacroblockEdgeVert8Vector128(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte p = ref Unsafe.Subtract(ref colRef, 4);
        Vector128<byte> r0 = Load8(ref p);
        Vector128<byte> r1 = Load8(ref Unsafe.Add(ref p, stride));
        Vector128<byte> r2 = Load8(ref Unsafe.Add(ref p, 2 * stride));
        Vector128<byte> r3 = Load8(ref Unsafe.Add(ref p, 3 * stride));
        Vector128<byte> r4 = Load8(ref Unsafe.Add(ref p, 4 * stride));
        Vector128<byte> r5 = Load8(ref Unsafe.Add(ref p, 5 * stride));
        Vector128<byte> r6 = Load8(ref Unsafe.Add(ref p, 6 * stride));
        Vector128<byte> r7 = Load8(ref Unsafe.Add(ref p, 7 * stride));

        Transpose8x8Vector128(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        bool changed = Sse2.IsSupported && Sse41.IsSupported
            ? FilterMacroblock8Sse(r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, r7, thresh, ithresh, hevThresh)
            : FilterMacroblock8PortableVector128(r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, r7, thresh, ithresh, hevThresh);
        if (!changed) return;

        Transpose8x8Vector128(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        Store8(ref p, r0);
        Store8(ref Unsafe.Add(ref p, stride), r1);
        Store8(ref Unsafe.Add(ref p, 2 * stride), r2);
        Store8(ref Unsafe.Add(ref p, 3 * stride), r3);
        Store8(ref Unsafe.Add(ref p, 4 * stride), r4);
        Store8(ref Unsafe.Add(ref p, 5 * stride), r5);
        Store8(ref Unsafe.Add(ref p, 6 * stride), r6);
        Store8(ref Unsafe.Add(ref p, 7 * stride), r7);
    }

    internal static void SubblockEdgeVert8Vector128(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte p = ref Unsafe.Subtract(ref colRef, 4);
        Vector128<byte> r0 = Load8(ref p);
        Vector128<byte> r1 = Load8(ref Unsafe.Add(ref p, stride));
        Vector128<byte> r2 = Load8(ref Unsafe.Add(ref p, 2 * stride));
        Vector128<byte> r3 = Load8(ref Unsafe.Add(ref p, 3 * stride));
        Vector128<byte> r4 = Load8(ref Unsafe.Add(ref p, 4 * stride));
        Vector128<byte> r5 = Load8(ref Unsafe.Add(ref p, 5 * stride));
        Vector128<byte> r6 = Load8(ref Unsafe.Add(ref p, 6 * stride));
        Vector128<byte> r7 = Load8(ref Unsafe.Add(ref p, 7 * stride));

        Transpose8x8Vector128(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        if (!FilterSubblock8Vector128(r0, r1, ref r2, ref r3, ref r4, ref r5, r6, r7, thresh, ithresh, hevThresh)) return;

        // 子區塊邊界僅變更 p1, p0, q0, q1（4 bytes/列），省去全 8×8 反向轉置與多餘寫回
        Vector128<byte> lo01 = V128UnpackLowByte(r2, r3);
        Vector128<byte> lo23 = V128UnpackLowByte(r4, r5);
        Vector128<uint> w0_3 = V128UnpackLowUInt16(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        Vector128<uint> w4_7 = V128UnpackHighUInt16(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        ref byte dst = ref Unsafe.Subtract(ref colRef, 2);
        Unsafe.WriteUnaligned(ref dst, w0_3.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), w0_3.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), w0_3.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), w0_3.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4 * stride), w4_7.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 5 * stride), w4_7.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 6 * stride), w4_7.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 7 * stride), w4_7.GetElement(3));
    }

    internal static void SimpleEdgeVert8Vector128(ref byte colRef, int stride, int thresh)
    {
        ref byte p = ref Unsafe.Subtract(ref colRef, 2);
        Vector128<byte> r0 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref p)).AsByte();
        Vector128<byte> r1 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, stride))).AsByte();
        Vector128<byte> r2 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 2 * stride))).AsByte();
        Vector128<byte> r3 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 3 * stride))).AsByte();
        Vector128<byte> r4 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 4 * stride))).AsByte();
        Vector128<byte> r5 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 5 * stride))).AsByte();
        Vector128<byte> r6 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 6 * stride))).AsByte();
        Vector128<byte> r7 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, 7 * stride))).AsByte();

        Vector128<byte> a0 = V128UnpackLowByte(r0, r1);
        Vector128<byte> a1 = V128UnpackLowByte(r2, r3);
        Vector128<byte> a2 = V128UnpackLowByte(r4, r5);
        Vector128<byte> a3 = V128UnpackLowByte(r6, r7);
        Vector128<ushort> b0 = V128UnpackLowUInt16(a0.AsUInt16(), a1.AsUInt16());
        Vector128<ushort> b2 = V128UnpackLowUInt16(a2.AsUInt16(), a3.AsUInt16());
        Vector128<byte> c01 = V128UnpackLowUInt32(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        Vector128<byte> c23 = V128UnpackHighUInt32(b0.AsUInt32(), b2.AsUInt32()).AsByte();

        Vector128<byte> p1 = c01;
        Vector128<byte> p0 = V128ShiftRight8Bytes(c01);
        Vector128<byte> q0 = c23;
        Vector128<byte> q1 = V128ShiftRight8Bytes(c23);

        if (!FilterSimple8Vector128(p1, ref p0, ref q0, q1, thresh)) return;

        Vector128<ushort> pq = V128UnpackLowByte(p0, q0).AsUInt16();
        ref byte dst = ref Unsafe.Subtract(ref colRef, 1);
        Unsafe.WriteUnaligned(ref dst, pq.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, stride), pq.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 2 * stride), pq.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 3 * stride), pq.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4 * stride), pq.GetElement(4));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 5 * stride), pq.GetElement(5));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 6 * stride), pq.GetElement(6));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 7 * stride), pq.GetElement(7));
    }

    // ──────────────────────── Existing SSE4.1 Caller Forwarders ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MacroblockEdgeHoriz8Sse(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh) =>
        MacroblockEdgeHoriz8Vector128(ref rowRef, stride, thresh, ithresh, hevThresh);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SubblockEdgeHoriz8Sse(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh) =>
        SubblockEdgeHoriz8Vector128(ref rowRef, stride, thresh, ithresh, hevThresh);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MacroblockEdgeVert8Sse(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh) =>
        MacroblockEdgeVert8Vector128(ref colRef, stride, thresh, ithresh, hevThresh);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SubblockEdgeVert8Sse(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh) =>
        SubblockEdgeVert8Vector128(ref colRef, stride, thresh, ithresh, hevThresh);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SimpleEdgeVert8Sse(ref byte colRef, int stride, int thresh) =>
        SimpleEdgeVert8Vector128(ref colRef, stride, thresh);
}
