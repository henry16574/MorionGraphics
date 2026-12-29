using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8LoopFilter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clamp7_256(Vector256<short> v) =>
        Avx2.Max(Avx2.Min(v, Vector256.Create((short)127)), Vector256.Create((short)-128));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clamp5_256(Vector256<short> v) =>
        Avx2.Max(Avx2.Min(v, Vector256.Create((short)15)), Vector256.Create((short)-16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackToBytes16(Vector256<short> v) =>
        Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper());

    // ──────────────────────── Pure 8-Bit Signed-Byte Core Kernels (SSE2 + AVX2) ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterSimple16Avx2(
        Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, int thresh)
    {
        Vector128<byte> mask = ComputeEdgeMask128(p1, p0, q0, q1, thresh);
        if (Sse2.MoveMask(mask) == 0) return false;

        Vector128<byte> vSign = Vector128.Create((byte)0x80);
        Vector128<byte> vMask1F = Vector128.Create((byte)0x1F);
        Vector128<sbyte> v16 = Vector128.Create((sbyte)16);
        Vector128<sbyte> sp1 = Sse2.Xor(p1, vSign).AsSByte();
        Vector128<sbyte> sp0 = Sse2.Xor(p0, vSign).AsSByte();
        Vector128<sbyte> sq0 = Sse2.Xor(q0, vSign).AsSByte();
        Vector128<sbyte> sq1 = Sse2.Xor(q1, vSign).AsSByte();

        Vector128<sbyte> outer = Sse2.SubtractSaturate(sp1, sq1);
        Vector128<sbyte> diff = Sse2.SubtractSaturate(sq0, sp0);
        Vector128<sbyte> a = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(outer, diff), diff), diff);

        Vector128<byte> a1u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a, Vector128.Create((sbyte)4)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
        Vector128<byte> a2u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a, Vector128.Create((sbyte)3)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
        Vector128<sbyte> a1 = Sse2.And(Sse2.Subtract(a1u.AsSByte(), v16), mask.AsSByte());
        Vector128<sbyte> a2 = Sse2.And(Sse2.Subtract(a2u.AsSByte(), v16), mask.AsSByte());

        p0 = Sse2.Xor(Sse2.AddSaturate(sp0, a2).AsByte(), vSign);
        q0 = Sse2.Xor(Sse2.SubtractSaturate(sq0, a1).AsByte(), vSign);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterMacroblock16Avx2(
        Vector128<byte> p3, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> mask = ComputeNormalMask128(p3, p2, p1, p0, q0, q1, q2, q3, thresh, ithresh, out Vector128<byte> maxInnerHev);
        if (Sse2.MoveMask(mask) == 0) return false;

        Vector128<byte> notHev = Sse2.CompareEqual(Sse2.SubtractSaturate(maxInnerHev, Vector128.Create((byte)hevThresh)), Vector128<byte>.Zero);
        Vector128<sbyte> hevMask = Sse2.AndNot(notHev, mask).AsSByte();
        Vector128<sbyte> smoothMask = Sse2.And(notHev, mask).AsSByte();

        Vector128<byte> vSign = Vector128.Create((byte)0x80);
        Vector128<sbyte> sp1 = Sse2.Xor(p1, vSign).AsSByte();
        Vector128<sbyte> sp0 = Sse2.Xor(p0, vSign).AsSByte();
        Vector128<sbyte> sq0 = Sse2.Xor(q0, vSign).AsSByte();
        Vector128<sbyte> sq1 = Sse2.Xor(q1, vSign).AsSByte();

        Vector128<sbyte> outer = Sse2.SubtractSaturate(sp1, sq1);
        Vector128<sbyte> diff = Sse2.SubtractSaturate(sq0, sp0);
        Vector128<sbyte> a8 = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(outer, diff), diff), diff);

        if (Sse2.MoveMask(smoothMask.AsByte()) != 0)
        {
            Vector128<sbyte> sp2 = Sse2.Xor(p2, vSign).AsSByte();
            Vector128<sbyte> sq2 = Sse2.Xor(q2, vSign).AsSByte();
            Vector256<short> a16 = Avx2.ConvertToVector256Int16(a8);
            Vector256<short> v63 = Vector256.Create((short)63);
            Vector256<short> s1_16 = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(a16, Vector256.Create((short)27)) + v63, 7);
            Vector256<short> s2_16 = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(a16, Vector256.Create((short)18)) + v63, 7);
            Vector256<short> s3_16 = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(a16, Vector256.Create((short)9)) + v63, 7);

            Vector128<sbyte> s1 = Sse2.And(Sse2.PackSignedSaturate(s1_16.GetLower(), s1_16.GetUpper()), smoothMask);
            Vector128<sbyte> s2 = Sse2.And(Sse2.PackSignedSaturate(s2_16.GetLower(), s2_16.GetUpper()), smoothMask);
            Vector128<sbyte> s3 = Sse2.And(Sse2.PackSignedSaturate(s3_16.GetLower(), s3_16.GetUpper()), smoothMask);

            p2 = Sse2.Xor(Sse2.AddSaturate(sp2, s3).AsByte(), vSign);
            sp1 = Sse2.AddSaturate(sp1, s2);
            sp0 = Sse2.AddSaturate(sp0, s1);
            sq0 = Sse2.SubtractSaturate(sq0, s1);
            sq1 = Sse2.SubtractSaturate(sq1, s2);
            q2 = Sse2.Xor(Sse2.SubtractSaturate(sq2, s3).AsByte(), vSign);
            p1 = Sse2.Xor(sp1.AsByte(), vSign);
            q1 = Sse2.Xor(sq1.AsByte(), vSign);
        }

        if (Sse2.MoveMask(hevMask.AsByte()) != 0)
        {
            Vector128<byte> vMask1F = Vector128.Create((byte)0x1F);
            Vector128<sbyte> v16 = Vector128.Create((sbyte)16);
            Vector128<byte> a1u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a8, Vector128.Create((sbyte)4)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
            Vector128<byte> a2u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a8, Vector128.Create((sbyte)3)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
            Vector128<sbyte> a1 = Sse2.And(Sse2.Subtract(a1u.AsSByte(), v16), hevMask);
            Vector128<sbyte> a2 = Sse2.And(Sse2.Subtract(a2u.AsSByte(), v16), hevMask);
            sp0 = Sse2.AddSaturate(sp0, a2);
            sq0 = Sse2.SubtractSaturate(sq0, a1);
        }

        p0 = Sse2.Xor(sp0.AsByte(), vSign);
        q0 = Sse2.Xor(sq0.AsByte(), vSign);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterSubblock16Avx2(
        Vector128<byte> p3, Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3,
        int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> mask = ComputeNormalMask128(p3, p2, p1, p0, q0, q1, q2, q3, thresh, ithresh, out Vector128<byte> maxInnerHev);
        if (Sse2.MoveMask(mask) == 0) return false;

        Vector128<byte> notHev = Sse2.CompareEqual(Sse2.SubtractSaturate(maxInnerHev, Vector128.Create((byte)hevThresh)), Vector128<byte>.Zero);
        Vector128<sbyte> hevMask = Sse2.AndNot(notHev, mask).AsSByte();
        Vector128<sbyte> smoothMask = Sse2.And(notHev, mask).AsSByte();

        Vector128<byte> vSign = Vector128.Create((byte)0x80);
        Vector128<byte> vMask1F = Vector128.Create((byte)0x1F);
        Vector128<sbyte> sp1 = Sse2.Xor(p1, vSign).AsSByte();
        Vector128<sbyte> sp0 = Sse2.Xor(p0, vSign).AsSByte();
        Vector128<sbyte> sq0 = Sse2.Xor(q0, vSign).AsSByte();
        Vector128<sbyte> sq1 = Sse2.Xor(q1, vSign).AsSByte();

        Vector128<sbyte> outer = Sse2.And(Sse2.SubtractSaturate(sp1, sq1), hevMask);
        Vector128<sbyte> diff = Sse2.SubtractSaturate(sq0, sp0);
        Vector128<sbyte> a = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(outer, diff), diff), diff);

        Vector128<byte> a1u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a, Vector128.Create((sbyte)4)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
        Vector128<byte> a2u = Sse2.And(Sse2.ShiftRightLogical(Sse2.Xor(Sse2.AddSaturate(a, Vector128.Create((sbyte)3)).AsByte(), vSign).AsUInt16(), 3).AsByte(), vMask1F);
        Vector128<sbyte> a1 = Sse2.And(Sse2.Subtract(a1u.AsSByte(), Vector128.Create((sbyte)16)), mask.AsSByte());
        Vector128<sbyte> a2 = Sse2.And(Sse2.Subtract(a2u.AsSByte(), Vector128.Create((sbyte)16)), mask.AsSByte());
        Vector128<sbyte> a3 = Sse2.And(Sse2.Subtract(Sse2.Average(a1u, Vector128<byte>.Zero).AsSByte(), Vector128.Create((sbyte)8)), smoothMask);

        p1 = Sse2.Xor(Sse2.AddSaturate(sp1, a3).AsByte(), vSign);
        p0 = Sse2.Xor(Sse2.AddSaturate(sp0, a2).AsByte(), vSign);
        q0 = Sse2.Xor(Sse2.SubtractSaturate(sq0, a1).AsByte(), vSign);
        q1 = Sse2.Xor(Sse2.SubtractSaturate(sq1, a3).AsByte(), vSign);
        return true;
    }

    // ──────────────────────── 16-wide Horizontal (AVX2) ────────────────────────

    private static void SimpleEdgeHoriz16Avx2(ref byte rowRef, int stride, int thresh)
    {
        Vector128<byte> p1 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        Vector128<byte> p0 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        Vector128<byte> q0 = Vector128.LoadUnsafe(ref rowRef);
        Vector128<byte> q1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, stride));

        if (!FilterSimple16Avx2(p1, ref p0, ref q0, q1, thresh)) return;

        p0.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        q0.StoreUnsafe(ref rowRef);
    }

    private static void MacroblockEdgeHoriz16Avx2(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 4 * stride));
        Vector128<byte> p2 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 3 * stride));
        Vector128<byte> p1 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        Vector128<byte> p0 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        Vector128<byte> q0 = Vector128.LoadUnsafe(ref rowRef);
        Vector128<byte> q1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, stride));
        Vector128<byte> q2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, 2 * stride));
        Vector128<byte> q3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, 3 * stride));

        if (!FilterMacroblock16Avx2(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)) return;

        p2.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, 3 * stride));
        p1.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        p0.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        q0.StoreUnsafe(ref rowRef);
        q1.StoreUnsafe(ref Unsafe.Add(ref rowRef, stride));
        q2.StoreUnsafe(ref Unsafe.Add(ref rowRef, 2 * stride));
    }

    private static void SubblockEdgeHoriz16Avx2(ref byte rowRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 4 * stride));
        Vector128<byte> p2 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 3 * stride));
        Vector128<byte> p1 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        Vector128<byte> p0 = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        Vector128<byte> q0 = Vector128.LoadUnsafe(ref rowRef);
        Vector128<byte> q1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, stride));
        Vector128<byte> q2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, 2 * stride));
        Vector128<byte> q3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref rowRef, 3 * stride));

        if (!FilterSubblock16Avx2(p3, p2, ref p1, ref p0, ref q0, ref q1, q2, q3, thresh, ithresh, hevThresh)) return;

        p1.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, 2 * stride));
        p0.StoreUnsafe(ref Unsafe.Subtract(ref rowRef, stride));
        q0.StoreUnsafe(ref rowRef);
        q1.StoreUnsafe(ref Unsafe.Add(ref rowRef, stride));
    }

    // ──────────────────────── 16-Row Transposed Vertical (AVX2) ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load8x2(ref byte top, ref byte bot) =>
        Vector256.Create(Load8(ref top), Load8(ref bot));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load4x2(ref byte top, ref byte bot) =>
        Vector256.Create(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref top)).AsByte(),
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref bot)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpackPair16(Vector256<byte> c, out Vector128<byte> even, out Vector128<byte> odd)
    {
        Vector128<ulong> lo = c.GetLower().AsUInt64();
        Vector128<ulong> hi = c.GetUpper().AsUInt64();
        even = Sse2.UnpackLow(lo, hi).AsByte();
        odd = Sse2.UnpackHigh(lo, hi).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Split16To256(Vector128<byte> v) =>
        Vector256.Create(v, Sse2.ShiftRightLogical128BitLane(v, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8x2Avx2(
        Vector256<byte> r0, Vector256<byte> r1, Vector256<byte> r2, Vector256<byte> r3,
        Vector256<byte> r4, Vector256<byte> r5, Vector256<byte> r6, Vector256<byte> r7,
        out Vector256<byte> c01, out Vector256<byte> c23, out Vector256<byte> c45, out Vector256<byte> c67)
    {
        Vector256<byte> a0 = Avx2.UnpackLow(r0, r1);
        Vector256<byte> a1 = Avx2.UnpackLow(r2, r3);
        Vector256<byte> a2 = Avx2.UnpackLow(r4, r5);
        Vector256<byte> a3 = Avx2.UnpackLow(r6, r7);

        Vector256<ushort> b0 = Avx2.UnpackLow(a0.AsUInt16(), a1.AsUInt16());
        Vector256<ushort> b1 = Avx2.UnpackHigh(a0.AsUInt16(), a1.AsUInt16());
        Vector256<ushort> b2 = Avx2.UnpackLow(a2.AsUInt16(), a3.AsUInt16());
        Vector256<ushort> b3 = Avx2.UnpackHigh(a2.AsUInt16(), a3.AsUInt16());

        c01 = Avx2.UnpackLow(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        c23 = Avx2.UnpackHigh(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        c45 = Avx2.UnpackLow(b1.AsUInt32(), b3.AsUInt32()).AsByte();
        c67 = Avx2.UnpackHigh(b1.AsUInt32(), b3.AsUInt32()).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair8x2(ref byte top, ref byte bot, int stride, Vector256<byte> c)
    {
        Vector128<ulong> lo = c.GetLower().AsUInt64();
        Vector128<ulong> hi = c.GetUpper().AsUInt64();
        Unsafe.WriteUnaligned(ref top, lo.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref top, stride), lo.GetElement(1));
        Unsafe.WriteUnaligned(ref bot, hi.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref bot, stride), hi.GetElement(1));
    }

    private static void MacroblockEdgeVert16Avx2(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte pt = ref Unsafe.Subtract(ref colRef, 4);
        ref byte pb = ref Unsafe.Add(ref pt, 8 * stride);
        Transpose8x8x2Avx2(
            Load8x2(ref pt, ref pb),
            Load8x2(ref Unsafe.Add(ref pt, stride), ref Unsafe.Add(ref pb, stride)),
            Load8x2(ref Unsafe.Add(ref pt, 2 * stride), ref Unsafe.Add(ref pb, 2 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 3 * stride), ref Unsafe.Add(ref pb, 3 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 4 * stride), ref Unsafe.Add(ref pb, 4 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 5 * stride), ref Unsafe.Add(ref pb, 5 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 6 * stride), ref Unsafe.Add(ref pb, 6 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 7 * stride), ref Unsafe.Add(ref pb, 7 * stride)),
            out Vector256<byte> c01, out Vector256<byte> c23, out Vector256<byte> c45, out Vector256<byte> c67);

        UnpackPair16(c01, out Vector128<byte> p3, out Vector128<byte> p2);
        UnpackPair16(c23, out Vector128<byte> p1, out Vector128<byte> p0);
        UnpackPair16(c45, out Vector128<byte> q0, out Vector128<byte> q1);
        UnpackPair16(c67, out Vector128<byte> q2, out Vector128<byte> q3);

        if (!FilterMacroblock16Avx2(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)) return;

        Transpose8x8x2Avx2(
            Split16To256(p3), Split16To256(p2), Split16To256(p1), Split16To256(p0),
            Split16To256(q0), Split16To256(q1), Split16To256(q2), Split16To256(q3),
            out c01, out c23, out c45, out c67);

        StorePair8x2(ref pt, ref pb, stride, c01);
        StorePair8x2(ref Unsafe.Add(ref pt, 2 * stride), ref Unsafe.Add(ref pb, 2 * stride), stride, c23);
        StorePair8x2(ref Unsafe.Add(ref pt, 4 * stride), ref Unsafe.Add(ref pb, 4 * stride), stride, c45);
        StorePair8x2(ref Unsafe.Add(ref pt, 6 * stride), ref Unsafe.Add(ref pb, 6 * stride), stride, c67);
    }

    private static void SubblockEdgeVert16Avx2(ref byte colRef, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte pt = ref Unsafe.Subtract(ref colRef, 4);
        ref byte pb = ref Unsafe.Add(ref pt, 8 * stride);
        Transpose8x8x2Avx2(
            Load8x2(ref pt, ref pb),
            Load8x2(ref Unsafe.Add(ref pt, stride), ref Unsafe.Add(ref pb, stride)),
            Load8x2(ref Unsafe.Add(ref pt, 2 * stride), ref Unsafe.Add(ref pb, 2 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 3 * stride), ref Unsafe.Add(ref pb, 3 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 4 * stride), ref Unsafe.Add(ref pb, 4 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 5 * stride), ref Unsafe.Add(ref pb, 5 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 6 * stride), ref Unsafe.Add(ref pb, 6 * stride)),
            Load8x2(ref Unsafe.Add(ref pt, 7 * stride), ref Unsafe.Add(ref pb, 7 * stride)),
            out Vector256<byte> c01, out Vector256<byte> c23, out Vector256<byte> c45, out Vector256<byte> c67);

        UnpackPair16(c01, out Vector128<byte> p3, out Vector128<byte> p2);
        UnpackPair16(c23, out Vector128<byte> p1, out Vector128<byte> p0);
        UnpackPair16(c45, out Vector128<byte> q0, out Vector128<byte> q1);
        UnpackPair16(c67, out Vector128<byte> q2, out Vector128<byte> q3);

        if (!FilterSubblock16Avx2(p3, p2, ref p1, ref p0, ref q0, ref q1, q2, q3, thresh, ithresh, hevThresh)) return;

        // 僅轉置並寫回變更的 4 bytes（p1, p0, q0, q1），減少 65% 反向轉置指令與 50% 寫入頻寬
        Vector128<byte> lo01 = Sse2.UnpackLow(p1, p0);
        Vector128<byte> hi01 = Sse2.UnpackHigh(p1, p0);
        Vector128<byte> lo23 = Sse2.UnpackLow(q0, q1);
        Vector128<byte> hi23 = Sse2.UnpackHigh(q0, q1);
        Vector128<uint> w0_3 = Sse2.UnpackLow(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        Vector128<uint> w4_7 = Sse2.UnpackHigh(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        Vector128<uint> w8_11 = Sse2.UnpackLow(hi01.AsUInt16(), hi23.AsUInt16()).AsUInt32();
        Vector128<uint> w12_15 = Sse2.UnpackHigh(hi01.AsUInt16(), hi23.AsUInt16()).AsUInt32();

        ref byte dt = ref Unsafe.Subtract(ref colRef, 2);
        ref byte db = ref Unsafe.Add(ref dt, 8 * stride);
        Unsafe.WriteUnaligned(ref dt, w0_3.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, stride), w0_3.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 2 * stride), w0_3.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 3 * stride), w0_3.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 4 * stride), w4_7.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 5 * stride), w4_7.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 6 * stride), w4_7.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 7 * stride), w4_7.GetElement(3));
        Unsafe.WriteUnaligned(ref db, w8_11.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, stride), w8_11.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 2 * stride), w8_11.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 3 * stride), w8_11.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 4 * stride), w12_15.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 5 * stride), w12_15.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 6 * stride), w12_15.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 7 * stride), w12_15.GetElement(3));
    }

    private static void SimpleEdgeVert16Avx2(ref byte colRef, int stride, int thresh)
    {
        ref byte pt = ref Unsafe.Subtract(ref colRef, 2);
        ref byte pb = ref Unsafe.Add(ref pt, 8 * stride);
        Vector256<byte> a0 = Avx2.UnpackLow(Load4x2(ref pt, ref pb), Load4x2(ref Unsafe.Add(ref pt, stride), ref Unsafe.Add(ref pb, stride)));
        Vector256<byte> a1 = Avx2.UnpackLow(Load4x2(ref Unsafe.Add(ref pt, 2 * stride), ref Unsafe.Add(ref pb, 2 * stride)), Load4x2(ref Unsafe.Add(ref pt, 3 * stride), ref Unsafe.Add(ref pb, 3 * stride)));
        Vector256<byte> a2 = Avx2.UnpackLow(Load4x2(ref Unsafe.Add(ref pt, 4 * stride), ref Unsafe.Add(ref pb, 4 * stride)), Load4x2(ref Unsafe.Add(ref pt, 5 * stride), ref Unsafe.Add(ref pb, 5 * stride)));
        Vector256<byte> a3 = Avx2.UnpackLow(Load4x2(ref Unsafe.Add(ref pt, 6 * stride), ref Unsafe.Add(ref pb, 6 * stride)), Load4x2(ref Unsafe.Add(ref pt, 7 * stride), ref Unsafe.Add(ref pb, 7 * stride)));
        Vector256<ushort> b0 = Avx2.UnpackLow(a0.AsUInt16(), a1.AsUInt16());
        Vector256<ushort> b2 = Avx2.UnpackLow(a2.AsUInt16(), a3.AsUInt16());
        Vector256<byte> c01 = Avx2.UnpackLow(b0.AsUInt32(), b2.AsUInt32()).AsByte();
        Vector256<byte> c23 = Avx2.UnpackHigh(b0.AsUInt32(), b2.AsUInt32()).AsByte();

        UnpackPair16(c01, out Vector128<byte> p1, out Vector128<byte> p0);
        UnpackPair16(c23, out Vector128<byte> q0, out Vector128<byte> q1);

        if (!FilterSimple16Avx2(p1, ref p0, ref q0, q1, thresh)) return;

        Vector128<ushort> pqTop = Sse2.UnpackLow(p0, q0).AsUInt16();
        Vector128<ushort> pqBot = Sse2.UnpackHigh(p0, q0).AsUInt16();
        ref byte dt = ref Unsafe.Subtract(ref colRef, 1);
        ref byte db = ref Unsafe.Add(ref dt, 8 * stride);
        Unsafe.WriteUnaligned(ref dt, pqTop.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, stride), pqTop.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 2 * stride), pqTop.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 3 * stride), pqTop.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 4 * stride), pqTop.GetElement(4));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 5 * stride), pqTop.GetElement(5));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 6 * stride), pqTop.GetElement(6));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dt, 7 * stride), pqTop.GetElement(7));
        Unsafe.WriteUnaligned(ref db, pqBot.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, stride), pqBot.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 2 * stride), pqBot.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 3 * stride), pqBot.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 4 * stride), pqBot.GetElement(4));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 5 * stride), pqBot.GetElement(5));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 6 * stride), pqBot.GetElement(6));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref db, 7 * stride), pqBot.GetElement(7));
    }

    // ──────────────────────── Fused 16-Wide Chroma (U + V) Filters (AVX2) ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadUv16(ref byte u, ref byte v) =>
        Sse2.UnpackLow(Load8(ref u).AsUInt64(), Load8(ref v).AsUInt64()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreUv16(ref byte u, ref byte v, Vector128<byte> uv)
    {
        Unsafe.WriteUnaligned(ref u, uv.AsUInt64().GetElement(0));
        Unsafe.WriteUnaligned(ref v, uv.AsUInt64().GetElement(1));
    }

    private static void MacroblockEdgeHorizUv16(ref byte uRow, ref byte vRow, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = LoadUv16(ref Unsafe.Subtract(ref uRow, 4 * stride), ref Unsafe.Subtract(ref vRow, 4 * stride));
        Vector128<byte> p2 = LoadUv16(ref Unsafe.Subtract(ref uRow, 3 * stride), ref Unsafe.Subtract(ref vRow, 3 * stride));
        Vector128<byte> p1 = LoadUv16(ref Unsafe.Subtract(ref uRow, 2 * stride), ref Unsafe.Subtract(ref vRow, 2 * stride));
        Vector128<byte> p0 = LoadUv16(ref Unsafe.Subtract(ref uRow, stride), ref Unsafe.Subtract(ref vRow, stride));
        Vector128<byte> q0 = LoadUv16(ref uRow, ref vRow);
        Vector128<byte> q1 = LoadUv16(ref Unsafe.Add(ref uRow, stride), ref Unsafe.Add(ref vRow, stride));
        Vector128<byte> q2 = LoadUv16(ref Unsafe.Add(ref uRow, 2 * stride), ref Unsafe.Add(ref vRow, 2 * stride));
        Vector128<byte> q3 = LoadUv16(ref Unsafe.Add(ref uRow, 3 * stride), ref Unsafe.Add(ref vRow, 3 * stride));

        if (!FilterMacroblock16Avx2(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)) return;

        StoreUv16(ref Unsafe.Subtract(ref uRow, 3 * stride), ref Unsafe.Subtract(ref vRow, 3 * stride), p2);
        StoreUv16(ref Unsafe.Subtract(ref uRow, 2 * stride), ref Unsafe.Subtract(ref vRow, 2 * stride), p1);
        StoreUv16(ref Unsafe.Subtract(ref uRow, stride), ref Unsafe.Subtract(ref vRow, stride), p0);
        StoreUv16(ref uRow, ref vRow, q0);
        StoreUv16(ref Unsafe.Add(ref uRow, stride), ref Unsafe.Add(ref vRow, stride), q1);
        StoreUv16(ref Unsafe.Add(ref uRow, 2 * stride), ref Unsafe.Add(ref vRow, 2 * stride), q2);
    }

    private static void SubblockEdgeHorizUv16(ref byte uRow, ref byte vRow, int stride, int thresh, int ithresh, int hevThresh)
    {
        Vector128<byte> p3 = LoadUv16(ref Unsafe.Subtract(ref uRow, 4 * stride), ref Unsafe.Subtract(ref vRow, 4 * stride));
        Vector128<byte> p2 = LoadUv16(ref Unsafe.Subtract(ref uRow, 3 * stride), ref Unsafe.Subtract(ref vRow, 3 * stride));
        Vector128<byte> p1 = LoadUv16(ref Unsafe.Subtract(ref uRow, 2 * stride), ref Unsafe.Subtract(ref vRow, 2 * stride));
        Vector128<byte> p0 = LoadUv16(ref Unsafe.Subtract(ref uRow, stride), ref Unsafe.Subtract(ref vRow, stride));
        Vector128<byte> q0 = LoadUv16(ref uRow, ref vRow);
        Vector128<byte> q1 = LoadUv16(ref Unsafe.Add(ref uRow, stride), ref Unsafe.Add(ref vRow, stride));
        Vector128<byte> q2 = LoadUv16(ref Unsafe.Add(ref uRow, 2 * stride), ref Unsafe.Add(ref vRow, 2 * stride));
        Vector128<byte> q3 = LoadUv16(ref Unsafe.Add(ref uRow, 3 * stride), ref Unsafe.Add(ref vRow, 3 * stride));

        if (!FilterSubblock16Avx2(p3, p2, ref p1, ref p0, ref q0, ref q1, q2, q3, thresh, ithresh, hevThresh)) return;

        StoreUv16(ref Unsafe.Subtract(ref uRow, 2 * stride), ref Unsafe.Subtract(ref vRow, 2 * stride), p1);
        StoreUv16(ref Unsafe.Subtract(ref uRow, stride), ref Unsafe.Subtract(ref vRow, stride), p0);
        StoreUv16(ref uRow, ref vRow, q0);
        StoreUv16(ref Unsafe.Add(ref uRow, stride), ref Unsafe.Add(ref vRow, stride), q1);
    }

    private static void MacroblockEdgeVertUv16(ref byte uCol, ref byte vCol, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte pu = ref Unsafe.Subtract(ref uCol, 4);
        ref byte pv = ref Unsafe.Subtract(ref vCol, 4);
        Transpose8x8x2Avx2(
            Load8x2(ref pu, ref pv),
            Load8x2(ref Unsafe.Add(ref pu, stride), ref Unsafe.Add(ref pv, stride)),
            Load8x2(ref Unsafe.Add(ref pu, 2 * stride), ref Unsafe.Add(ref pv, 2 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 3 * stride), ref Unsafe.Add(ref pv, 3 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 4 * stride), ref Unsafe.Add(ref pv, 4 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 5 * stride), ref Unsafe.Add(ref pv, 5 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 6 * stride), ref Unsafe.Add(ref pv, 6 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 7 * stride), ref Unsafe.Add(ref pv, 7 * stride)),
            out Vector256<byte> c01, out Vector256<byte> c23, out Vector256<byte> c45, out Vector256<byte> c67);

        UnpackPair16(c01, out Vector128<byte> p3, out Vector128<byte> p2);
        UnpackPair16(c23, out Vector128<byte> p1, out Vector128<byte> p0);
        UnpackPair16(c45, out Vector128<byte> q0, out Vector128<byte> q1);
        UnpackPair16(c67, out Vector128<byte> q2, out Vector128<byte> q3);

        if (!FilterMacroblock16Avx2(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, thresh, ithresh, hevThresh)) return;

        Transpose8x8x2Avx2(
            Split16To256(p3), Split16To256(p2), Split16To256(p1), Split16To256(p0),
            Split16To256(q0), Split16To256(q1), Split16To256(q2), Split16To256(q3),
            out c01, out c23, out c45, out c67);

        StorePair8x2(ref pu, ref pv, stride, c01);
        StorePair8x2(ref Unsafe.Add(ref pu, 2 * stride), ref Unsafe.Add(ref pv, 2 * stride), stride, c23);
        StorePair8x2(ref Unsafe.Add(ref pu, 4 * stride), ref Unsafe.Add(ref pv, 4 * stride), stride, c45);
        StorePair8x2(ref Unsafe.Add(ref pu, 6 * stride), ref Unsafe.Add(ref pv, 6 * stride), stride, c67);
    }

    private static void SubblockEdgeVertUv16(ref byte uCol, ref byte vCol, int stride, int thresh, int ithresh, int hevThresh)
    {
        ref byte pu = ref Unsafe.Subtract(ref uCol, 4);
        ref byte pv = ref Unsafe.Subtract(ref vCol, 4);
        Transpose8x8x2Avx2(
            Load8x2(ref pu, ref pv),
            Load8x2(ref Unsafe.Add(ref pu, stride), ref Unsafe.Add(ref pv, stride)),
            Load8x2(ref Unsafe.Add(ref pu, 2 * stride), ref Unsafe.Add(ref pv, 2 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 3 * stride), ref Unsafe.Add(ref pv, 3 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 4 * stride), ref Unsafe.Add(ref pv, 4 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 5 * stride), ref Unsafe.Add(ref pv, 5 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 6 * stride), ref Unsafe.Add(ref pv, 6 * stride)),
            Load8x2(ref Unsafe.Add(ref pu, 7 * stride), ref Unsafe.Add(ref pv, 7 * stride)),
            out Vector256<byte> c01, out Vector256<byte> c23, out Vector256<byte> c45, out Vector256<byte> c67);

        UnpackPair16(c01, out Vector128<byte> p3, out Vector128<byte> p2);
        UnpackPair16(c23, out Vector128<byte> p1, out Vector128<byte> p0);
        UnpackPair16(c45, out Vector128<byte> q0, out Vector128<byte> q1);
        UnpackPair16(c67, out Vector128<byte> q2, out Vector128<byte> q3);

        if (!FilterSubblock16Avx2(p3, p2, ref p1, ref p0, ref q0, ref q1, q2, q3, thresh, ithresh, hevThresh)) return;

        Vector128<byte> lo01 = Sse2.UnpackLow(p1, p0);
        Vector128<byte> hi01 = Sse2.UnpackHigh(p1, p0);
        Vector128<byte> lo23 = Sse2.UnpackLow(q0, q1);
        Vector128<byte> hi23 = Sse2.UnpackHigh(q0, q1);
        Vector128<uint> wU0_3 = Sse2.UnpackLow(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        Vector128<uint> wU4_7 = Sse2.UnpackHigh(lo01.AsUInt16(), lo23.AsUInt16()).AsUInt32();
        Vector128<uint> wV0_3 = Sse2.UnpackLow(hi01.AsUInt16(), hi23.AsUInt16()).AsUInt32();
        Vector128<uint> wV4_7 = Sse2.UnpackHigh(hi01.AsUInt16(), hi23.AsUInt16()).AsUInt32();

        ref byte du = ref Unsafe.Subtract(ref uCol, 2);
        ref byte dv = ref Unsafe.Subtract(ref vCol, 2);
        Unsafe.WriteUnaligned(ref du, wU0_3.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, stride), wU0_3.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 2 * stride), wU0_3.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 3 * stride), wU0_3.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 4 * stride), wU4_7.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 5 * stride), wU4_7.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 6 * stride), wU4_7.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref du, 7 * stride), wU4_7.GetElement(3));
        Unsafe.WriteUnaligned(ref dv, wV0_3.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, stride), wV0_3.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 2 * stride), wV0_3.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 3 * stride), wV0_3.GetElement(3));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 4 * stride), wV4_7.GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 5 * stride), wV4_7.GetElement(1));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 6 * stride), wV4_7.GetElement(2));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dv, 7 * stride), wV4_7.GetElement(3));
    }
}
