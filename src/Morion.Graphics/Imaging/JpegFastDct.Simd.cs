using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class JpegFastDct
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8(
        ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        Vector256<int> t0 = Avx2.UnpackLow(r0, r1);
        Vector256<int> t1 = Avx2.UnpackHigh(r0, r1);
        Vector256<int> t2 = Avx2.UnpackLow(r2, r3);
        Vector256<int> t3 = Avx2.UnpackHigh(r2, r3);
        Vector256<int> t4 = Avx2.UnpackLow(r4, r5);
        Vector256<int> t5 = Avx2.UnpackHigh(r4, r5);
        Vector256<int> t6 = Avx2.UnpackLow(r6, r7);
        Vector256<int> t7 = Avx2.UnpackHigh(r6, r7);

        Vector256<long> u0 = Avx2.UnpackLow(t0.AsInt64(), t2.AsInt64());
        Vector256<long> u1 = Avx2.UnpackHigh(t0.AsInt64(), t2.AsInt64());
        Vector256<long> u2 = Avx2.UnpackLow(t1.AsInt64(), t3.AsInt64());
        Vector256<long> u3 = Avx2.UnpackHigh(t1.AsInt64(), t3.AsInt64());
        Vector256<long> u4 = Avx2.UnpackLow(t4.AsInt64(), t6.AsInt64());
        Vector256<long> u5 = Avx2.UnpackHigh(t4.AsInt64(), t6.AsInt64());
        Vector256<long> u6 = Avx2.UnpackLow(t5.AsInt64(), t7.AsInt64());
        Vector256<long> u7 = Avx2.UnpackHigh(t5.AsInt64(), t7.AsInt64());

        r0 = Avx2.Permute2x128(u0, u4, 0x20).AsInt32();
        r1 = Avx2.Permute2x128(u1, u5, 0x20).AsInt32();
        r2 = Avx2.Permute2x128(u2, u6, 0x20).AsInt32();
        r3 = Avx2.Permute2x128(u3, u7, 0x20).AsInt32();
        r4 = Avx2.Permute2x128(u0, u4, 0x31).AsInt32();
        r5 = Avx2.Permute2x128(u1, u5, 0x31).AsInt32();
        r6 = Avx2.Permute2x128(u2, u6, 0x31).AsInt32();
        r7 = Avx2.Permute2x128(u3, u7, 0x31).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8Float(
        ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        Vector256<int> i0 = r0.AsInt32(), i1 = r1.AsInt32(), i2 = r2.AsInt32(), i3 = r3.AsInt32();
        Vector256<int> i4 = r4.AsInt32(), i5 = r5.AsInt32(), i6 = r6.AsInt32(), i7 = r7.AsInt32();
        Transpose8x8(ref i0, ref i1, ref i2, ref i3, ref i4, ref i5, ref i6, ref i7);
        r0 = i0.AsSingle(); r1 = i1.AsSingle(); r2 = i2.AsSingle(); r3 = i3.AsSingle();
        r4 = i4.AsSingle(); r5 = i5.AsSingle(); r6 = i6.AsSingle(); r7 = i7.AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdctButterfly8Avx2(
        Vector256<int> x0, Vector256<int> x1, Vector256<int> x2, Vector256<int> x3,
        Vector256<int> x4, Vector256<int> x5, Vector256<int> x6, Vector256<int> x7,
        out Vector256<int> y0, out Vector256<int> y1, out Vector256<int> y2, out Vector256<int> y3,
        out Vector256<int> y4, out Vector256<int> y5, out Vector256<int> y6, out Vector256<int> y7,
        Vector256<int> vC2, Vector256<int> vS2, Vector256<int> vD1, Vector256<int> vD3,
        Vector256<int> vD5, Vector256<int> vD7)
    {
        Vector256<int> x0s = Avx2.ShiftLeftLogical(x0, ScaleBits);
        Vector256<int> x4s = Avx2.ShiftLeftLogical(x4, ScaleBits);
        Vector256<int> z0 = Avx2.Add(x0s, x4s);
        Vector256<int> z1 = Avx2.Subtract(x0s, x4s);
        Vector256<int> z2 = Avx2.Add(Avx2.MultiplyLow(vC2, x2), Avx2.MultiplyLow(vS2, x6));
        Vector256<int> z3 = Avx2.Subtract(Avx2.MultiplyLow(vS2, x2), Avx2.MultiplyLow(vC2, x6));

        Vector256<int> e0 = Avx2.Add(z0, z2);
        Vector256<int> e3 = Avx2.Subtract(z0, z2);
        Vector256<int> e1 = Avx2.Add(z1, z3);
        Vector256<int> e2 = Avx2.Subtract(z1, z3);

        Vector256<int> o0 = Avx2.Add(
            Avx2.Add(Avx2.MultiplyLow(vD1, x1), Avx2.MultiplyLow(vD3, x3)),
            Avx2.Add(Avx2.MultiplyLow(vD5, x5), Avx2.MultiplyLow(vD7, x7)));
        Vector256<int> o1 = Avx2.Subtract(
            Avx2.Subtract(Avx2.MultiplyLow(vD3, x1), Avx2.MultiplyLow(vD7, x3)),
            Avx2.Add(Avx2.MultiplyLow(vD1, x5), Avx2.MultiplyLow(vD5, x7)));
        Vector256<int> o2 = Avx2.Add(
            Avx2.Subtract(Avx2.MultiplyLow(vD5, x1), Avx2.MultiplyLow(vD1, x3)),
            Avx2.Add(Avx2.MultiplyLow(vD7, x5), Avx2.MultiplyLow(vD3, x7)));
        Vector256<int> o3 = Avx2.Subtract(
            Avx2.Subtract(Avx2.MultiplyLow(vD7, x1), Avx2.MultiplyLow(vD5, x3)),
            Avx2.Subtract(Avx2.MultiplyLow(vD1, x7), Avx2.MultiplyLow(vD3, x5)));

        y0 = Avx2.Add(e0, o0);
        y1 = Avx2.Add(e1, o1);
        y2 = Avx2.Add(e2, o2);
        y3 = Avx2.Add(e3, o3);
        y4 = Avx2.Subtract(e3, o3);
        y5 = Avx2.Subtract(e2, o2);
        y6 = Avx2.Subtract(e1, o1);
        y7 = Avx2.Subtract(e0, o0);
    }

    internal static void InverseDct8x8Avx2(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        ref short srcRef = ref MemoryMarshal.GetReference(dequantNatural);
        Vector256<int> r0 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 0));
        Vector256<int> r1 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 8));
        Vector256<int> r2 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 16));
        Vector256<int> r3 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 24));
        Vector256<int> r4 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 32));
        Vector256<int> r5 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 40));
        Vector256<int> r6 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 48));
        Vector256<int> r7 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 56));

        Vector256<int> vC2 = Vector256.Create(IC2);
        Vector256<int> vS2 = Vector256.Create(IS2);
        Vector256<int> vD1 = Vector256.Create(ID1);
        Vector256<int> vD3 = Vector256.Create(ID3);
        Vector256<int> vD5 = Vector256.Create(ID5);
        Vector256<int> vD7 = Vector256.Create(ID7);
        Vector256<int> vRnd1 = Vector256.Create(1024);
        Vector256<int> vRnd2 = Vector256.Create(131072);
        Vector256<int> v128 = Vector256.Create(128);

        Transpose8x8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        IdctButterfly8Avx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        r0 = Avx2.ShiftRightArithmetic(Avx2.Add(r0, vRnd1), 11);
        r1 = Avx2.ShiftRightArithmetic(Avx2.Add(r1, vRnd1), 11);
        r2 = Avx2.ShiftRightArithmetic(Avx2.Add(r2, vRnd1), 11);
        r3 = Avx2.ShiftRightArithmetic(Avx2.Add(r3, vRnd1), 11);
        r4 = Avx2.ShiftRightArithmetic(Avx2.Add(r4, vRnd1), 11);
        r5 = Avx2.ShiftRightArithmetic(Avx2.Add(r5, vRnd1), 11);
        r6 = Avx2.ShiftRightArithmetic(Avx2.Add(r6, vRnd1), 11);
        r7 = Avx2.ShiftRightArithmetic(Avx2.Add(r7, vRnd1), 11);

        Transpose8x8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        IdctButterfly8Avx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        ref byte dstRef = ref MemoryMarshal.GetReference(dstPlane);
        StoreRow8Avx2(ref dstRef, 0 * dstStride, r0, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 1 * dstStride, r1, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 2 * dstStride, r2, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 3 * dstStride, r3, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 4 * dstStride, r4, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 5 * dstStride, r5, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 6 * dstStride, r6, vRnd2, v128);
        StoreRow8Avx2(ref dstRef, 7 * dstStride, r7, vRnd2, v128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow8Avx2(ref byte dstRef, int offset, Vector256<int> r, Vector256<int> vRnd2, Vector256<int> v128)
    {
        Vector256<int> shifted = Avx2.Add(Avx2.ShiftRightArithmetic(Avx2.Add(r, vRnd2), 18), v128);
        Vector128<short> s16 = Sse2.PackSignedSaturate(shifted.GetLower(), shifted.GetUpper());
        Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), u8.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdctButterfly8FloatAvx2(
        Vector256<float> x0, Vector256<float> x1, Vector256<float> x2, Vector256<float> x3,
        Vector256<float> x4, Vector256<float> x5, Vector256<float> x6, Vector256<float> x7,
        out Vector256<float> y0, out Vector256<float> y1, out Vector256<float> y2, out Vector256<float> y3,
        out Vector256<float> y4, out Vector256<float> y5, out Vector256<float> y6, out Vector256<float> y7,
        Vector256<float> vC2, Vector256<float> vS2, Vector256<float> vD1, Vector256<float> vD3,
        Vector256<float> vD5, Vector256<float> vD7)
    {
        Vector256<float> z0 = x0 + x4;
        Vector256<float> z1 = x0 - x4;
        Vector256<float> z2 = Fma.MultiplyAdd(vC2, x2, vS2 * x6);
        Vector256<float> z3 = Fma.MultiplySubtract(vS2, x2, vC2 * x6);

        Vector256<float> e0 = z0 + z2;
        Vector256<float> e3 = z0 - z2;
        Vector256<float> e1 = z1 + z3;
        Vector256<float> e2 = z1 - z3;

        Vector256<float> o0 = Fma.MultiplyAdd(vD7, x7, Fma.MultiplyAdd(vD5, x5, Fma.MultiplyAdd(vD3, x3, vD1 * x1)));
        Vector256<float> o1 = Fma.MultiplyAddNegated(vD5, x7, Fma.MultiplyAddNegated(vD1, x5, Fma.MultiplyAddNegated(vD7, x3, vD3 * x1)));
        Vector256<float> o2 = Fma.MultiplyAdd(vD3, x7, Fma.MultiplyAdd(vD7, x5, Fma.MultiplyAddNegated(vD1, x3, vD5 * x1)));
        Vector256<float> o3 = Fma.MultiplyAddNegated(vD1, x7, Fma.MultiplyAdd(vD3, x5, Fma.MultiplyAddNegated(vD5, x3, vD7 * x1)));

        y0 = e0 + o0;
        y1 = e1 + o1;
        y2 = e2 + o2;
        y3 = e3 + o3;
        y4 = e3 - o3;
        y5 = e2 - o2;
        y6 = e1 - o1;
        y7 = e0 - o0;
    }

    internal static void InverseDct8x8Avx2Fma(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        ref short srcRef = ref MemoryMarshal.GetReference(dequantNatural);
        Vector256<float> r0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 0)));
        Vector256<float> r1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 8)));
        Vector256<float> r2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 16)));
        Vector256<float> r3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 24)));
        Vector256<float> r4 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 32)));
        Vector256<float> r5 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 40)));
        Vector256<float> r6 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 48)));
        Vector256<float> r7 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, 56)));

        Vector256<float> vC2 = Vector256.Create(C2);
        Vector256<float> vS2 = Vector256.Create(S2);
        Vector256<float> vD1 = Vector256.Create(D1);
        Vector256<float> vD3 = Vector256.Create(D3);
        Vector256<float> vD5 = Vector256.Create(D5);
        Vector256<float> vD7 = Vector256.Create(D7);
        Vector256<float> vScale = Vector256.Create(0.125f);
        Vector256<float> v128f = Vector256.Create(128f);

        Transpose8x8Float(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        IdctButterfly8FloatAvx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        Transpose8x8Float(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        IdctButterfly8FloatAvx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        ref byte dstRef = ref MemoryMarshal.GetReference(dstPlane);
        StoreRow8FloatAvx2(ref dstRef, 0 * dstStride, r0, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 1 * dstStride, r1, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 2 * dstStride, r2, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 3 * dstStride, r3, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 4 * dstStride, r4, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 5 * dstStride, r5, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 6 * dstStride, r6, vScale, v128f);
        StoreRow8FloatAvx2(ref dstRef, 7 * dstStride, r7, vScale, v128f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow8FloatAvx2(ref byte dstRef, int offset, Vector256<float> r, Vector256<float> vScale, Vector256<float> v128f)
    {
        Vector256<int> i32 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(r, vScale, v128f));
        Vector128<short> s16 = Sse2.PackSignedSaturate(i32.GetLower(), i32.GetUpper());
        Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), u8.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8PairAvx512(
        ref Vector512<float> r0, ref Vector512<float> r1, ref Vector512<float> r2, ref Vector512<float> r3,
        ref Vector512<float> r4, ref Vector512<float> r5, ref Vector512<float> r6, ref Vector512<float> r7,
        Vector512<int> permLo, Vector512<int> permHi)
    {
        Vector512<float> t0 = Avx512F.UnpackLow(r0, r1);
        Vector512<float> t1 = Avx512F.UnpackHigh(r0, r1);
        Vector512<float> t2 = Avx512F.UnpackLow(r2, r3);
        Vector512<float> t3 = Avx512F.UnpackHigh(r2, r3);
        Vector512<float> t4 = Avx512F.UnpackLow(r4, r5);
        Vector512<float> t5 = Avx512F.UnpackHigh(r4, r5);
        Vector512<float> t6 = Avx512F.UnpackLow(r6, r7);
        Vector512<float> t7 = Avx512F.UnpackHigh(r6, r7);

        Vector512<float> u0 = Avx512F.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsSingle();
        Vector512<float> u1 = Avx512F.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsSingle();
        Vector512<float> u2 = Avx512F.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsSingle();
        Vector512<float> u3 = Avx512F.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsSingle();
        Vector512<float> u4 = Avx512F.UnpackLow(t4.AsInt64(), t6.AsInt64()).AsSingle();
        Vector512<float> u5 = Avx512F.UnpackHigh(t4.AsInt64(), t6.AsInt64()).AsSingle();
        Vector512<float> u6 = Avx512F.UnpackLow(t5.AsInt64(), t7.AsInt64()).AsSingle();
        Vector512<float> u7 = Avx512F.UnpackHigh(t5.AsInt64(), t7.AsInt64()).AsSingle();

        r0 = Avx512F.PermuteVar16x32x2(u0, permLo, u4);
        r1 = Avx512F.PermuteVar16x32x2(u1, permLo, u5);
        r2 = Avx512F.PermuteVar16x32x2(u2, permLo, u6);
        r3 = Avx512F.PermuteVar16x32x2(u3, permLo, u7);
        r4 = Avx512F.PermuteVar16x32x2(u0, permHi, u4);
        r5 = Avx512F.PermuteVar16x32x2(u1, permHi, u5);
        r6 = Avx512F.PermuteVar16x32x2(u2, permHi, u6);
        r7 = Avx512F.PermuteVar16x32x2(u3, permHi, u7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdctButterfly8Avx512(
        Vector512<float> x0, Vector512<float> x1, Vector512<float> x2, Vector512<float> x3,
        Vector512<float> x4, Vector512<float> x5, Vector512<float> x6, Vector512<float> x7,
        out Vector512<float> y0, out Vector512<float> y1, out Vector512<float> y2, out Vector512<float> y3,
        out Vector512<float> y4, out Vector512<float> y5, out Vector512<float> y6, out Vector512<float> y7,
        Vector512<float> vC2, Vector512<float> vS2, Vector512<float> vD1, Vector512<float> vD3,
        Vector512<float> vD5, Vector512<float> vD7)
    {
        Vector512<float> z0 = x0 + x4;
        Vector512<float> z1 = x0 - x4;
        Vector512<float> z2 = Avx512F.FusedMultiplyAdd(vC2, x2, vS2 * x6);
        Vector512<float> z3 = Avx512F.FusedMultiplySubtract(vS2, x2, vC2 * x6);

        Vector512<float> e0 = z0 + z2;
        Vector512<float> e3 = z0 - z2;
        Vector512<float> e1 = z1 + z3;
        Vector512<float> e2 = z1 - z3;

        Vector512<float> o0 = Avx512F.FusedMultiplyAdd(vD7, x7, Avx512F.FusedMultiplyAdd(vD5, x5, Avx512F.FusedMultiplyAdd(vD3, x3, vD1 * x1)));
        Vector512<float> o1 = Avx512F.FusedMultiplyAddNegated(vD5, x7, Avx512F.FusedMultiplyAddNegated(vD1, x5, Avx512F.FusedMultiplyAddNegated(vD7, x3, vD3 * x1)));
        Vector512<float> o2 = Avx512F.FusedMultiplyAdd(vD3, x7, Avx512F.FusedMultiplyAdd(vD7, x5, Avx512F.FusedMultiplyAddNegated(vD1, x3, vD5 * x1)));
        Vector512<float> o3 = Avx512F.FusedMultiplyAddNegated(vD1, x7, Avx512F.FusedMultiplyAdd(vD3, x5, Avx512F.FusedMultiplyAddNegated(vD5, x3, vD7 * x1)));

        y0 = e0 + o0;
        y1 = e1 + o1;
        y2 = e2 + o2;
        y3 = e3 + o3;
        y4 = e3 - o3;
        y5 = e2 - o2;
        y6 = e1 - o1;
        y7 = e0 - o0;
    }

    internal static void InverseDct8x8PairAvx512(ReadOnlySpan<short> dequantPair128, Span<byte> dstPlane, int dstStride)
    {
        ref short srcRef = ref MemoryMarshal.GetReference(dequantPair128);
        Vector512<float> r0 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 0), Vector128.LoadUnsafe(ref srcRef, 64))));
        Vector512<float> r1 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 8), Vector128.LoadUnsafe(ref srcRef, 72))));
        Vector512<float> r2 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 16), Vector128.LoadUnsafe(ref srcRef, 80))));
        Vector512<float> r3 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 24), Vector128.LoadUnsafe(ref srcRef, 88))));
        Vector512<float> r4 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 32), Vector128.LoadUnsafe(ref srcRef, 96))));
        Vector512<float> r5 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 40), Vector128.LoadUnsafe(ref srcRef, 104))));
        Vector512<float> r6 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 48), Vector128.LoadUnsafe(ref srcRef, 112))));
        Vector512<float> r7 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector256.Create(Vector128.LoadUnsafe(ref srcRef, 56), Vector128.LoadUnsafe(ref srcRef, 120))));

        Vector512<int> permLo = Vector512.Create(0, 1, 2, 3, 16, 17, 18, 19, 8, 9, 10, 11, 24, 25, 26, 27);
        Vector512<int> permHi = Vector512.Create(4, 5, 6, 7, 20, 21, 22, 23, 12, 13, 14, 15, 28, 29, 30, 31);
        Vector512<float> vC2 = Vector512.Create(C2);
        Vector512<float> vS2 = Vector512.Create(S2);
        Vector512<float> vD1 = Vector512.Create(D1);
        Vector512<float> vD3 = Vector512.Create(D3);
        Vector512<float> vD5 = Vector512.Create(D5);
        Vector512<float> vD7 = Vector512.Create(D7);
        Vector512<float> vScale = Vector512.Create(0.125f);
        Vector512<float> v128f = Vector512.Create(128f);
        Vector512<int> vZero = Vector512<int>.Zero;
        Vector512<int> v255 = Vector512.Create(255);

        Transpose8x8PairAvx512(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, permLo, permHi);
        IdctButterfly8Avx512(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        Transpose8x8PairAvx512(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, permLo, permHi);
        IdctButterfly8Avx512(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        ref byte dstRef = ref MemoryMarshal.GetReference(dstPlane);
        StoreRow16PairAvx512(ref dstRef, 0 * dstStride, r0, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 1 * dstStride, r1, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 2 * dstStride, r2, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 3 * dstStride, r3, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 4 * dstStride, r4, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 5 * dstStride, r5, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 6 * dstStride, r6, vScale, v128f, vZero, v255);
        StoreRow16PairAvx512(ref dstRef, 7 * dstStride, r7, vScale, v128f, vZero, v255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow16PairAvx512(
        ref byte dstRef, int offset, Vector512<float> r,
        Vector512<float> vScale, Vector512<float> v128f, Vector512<int> vZero, Vector512<int> v255)
    {
        Vector512<int> i32 = Avx512F.ConvertToVector512Int32(Avx512F.FusedMultiplyAdd(r, vScale, v128f));
        Vector512<int> clamped = Avx512F.Max(vZero, Avx512F.Min(v255, i32));
        Vector128<byte> packed = Avx512F.ConvertToVector128Byte(clamped);
        packed.StoreUnsafe(ref Unsafe.Add(ref dstRef, offset));
    }

    internal static void ForwardDct8x8Avx2(ReadOnlySpan<float> spatial, Span<float> dct)
    {
        ref float srcRef = ref MemoryMarshal.GetReference(spatial);
        Vector256<float> r0 = Vector256.LoadUnsafe(ref srcRef, 0);
        Vector256<float> r1 = Vector256.LoadUnsafe(ref srcRef, 8);
        Vector256<float> r2 = Vector256.LoadUnsafe(ref srcRef, 16);
        Vector256<float> r3 = Vector256.LoadUnsafe(ref srcRef, 24);
        Vector256<float> r4 = Vector256.LoadUnsafe(ref srcRef, 32);
        Vector256<float> r5 = Vector256.LoadUnsafe(ref srcRef, 40);
        Vector256<float> r6 = Vector256.LoadUnsafe(ref srcRef, 48);
        Vector256<float> r7 = Vector256.LoadUnsafe(ref srcRef, 56);

        Vector256<float> vC2 = Vector256.Create(C2);
        Vector256<float> vS2 = Vector256.Create(S2);
        Vector256<float> vD1 = Vector256.Create(D1);
        Vector256<float> vD3 = Vector256.Create(D3);
        Vector256<float> vD5 = Vector256.Create(D5);
        Vector256<float> vD7 = Vector256.Create(D7);
        Vector256<float> vScale = Vector256.Create(0.125f);

        Transpose8x8Float(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        FdctButterfly8Avx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        Transpose8x8Float(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        FdctButterfly8Avx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            vC2, vS2, vD1, vD3, vD5, vD7);

        ref float dstRef = ref MemoryMarshal.GetReference(dct);
        Avx.Multiply(r0, vScale).StoreUnsafe(ref dstRef, 0);
        Avx.Multiply(r1, vScale).StoreUnsafe(ref dstRef, 8);
        Avx.Multiply(r2, vScale).StoreUnsafe(ref dstRef, 16);
        Avx.Multiply(r3, vScale).StoreUnsafe(ref dstRef, 24);
        Avx.Multiply(r4, vScale).StoreUnsafe(ref dstRef, 32);
        Avx.Multiply(r5, vScale).StoreUnsafe(ref dstRef, 40);
        Avx.Multiply(r6, vScale).StoreUnsafe(ref dstRef, 48);
        Avx.Multiply(r7, vScale).StoreUnsafe(ref dstRef, 56);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FdctButterfly8Avx2(
        Vector256<float> x0, Vector256<float> x1, Vector256<float> x2, Vector256<float> x3,
        Vector256<float> x4, Vector256<float> x5, Vector256<float> x6, Vector256<float> x7,
        out Vector256<float> y0, out Vector256<float> y1, out Vector256<float> y2, out Vector256<float> y3,
        out Vector256<float> y4, out Vector256<float> y5, out Vector256<float> y6, out Vector256<float> y7,
        Vector256<float> vC2, Vector256<float> vS2, Vector256<float> vD1, Vector256<float> vD3,
        Vector256<float> vD5, Vector256<float> vD7)
    {
        Vector256<float> s0 = x0 + x7, a0 = x0 - x7;
        Vector256<float> s1 = x1 + x6, a1 = x1 - x6;
        Vector256<float> s2 = x2 + x5, a2 = x2 - x5;
        Vector256<float> s3 = x3 + x4, a3 = x3 - x4;

        Vector256<float> q0 = s0 + s3, p0 = s0 - s3;
        Vector256<float> q1 = s1 + s2, p1 = s1 - s2;

        y0 = q0 + q1;
        y4 = q0 - q1;
        y2 = Fma.MultiplyAdd(p1, vS2, p0 * vC2);
        y6 = Fma.MultiplyAddNegated(p1, vC2, p0 * vS2);

        y1 = Fma.MultiplyAdd(a3, vD7, Fma.MultiplyAdd(a2, vD5, Fma.MultiplyAdd(a1, vD3, a0 * vD1)));
        y3 = Fma.MultiplyAddNegated(a3, vD5, Fma.MultiplyAddNegated(a2, vD1, Fma.MultiplyAddNegated(a1, vD7, a0 * vD3)));
        y5 = Fma.MultiplyAdd(a3, vD3, Fma.MultiplyAdd(a2, vD7, Fma.MultiplyAddNegated(a1, vD1, a0 * vD5)));
        y7 = Fma.MultiplyAddNegated(a3, vD1, Fma.MultiplyAdd(a2, vD3, Fma.MultiplyAddNegated(a1, vD5, a0 * vD7)));
    }

    internal static void InverseDct8x8AdvSimd(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        Span<int> ws = stackalloc int[64];
        Vector128<int> vC2 = Vector128.Create(IC2);
        Vector128<int> vS2 = Vector128.Create(IS2);
        Vector128<int> vD1 = Vector128.Create(ID1);
        Vector128<int> vD3 = Vector128.Create(ID3);
        Vector128<int> vD5 = Vector128.Create(ID5);
        Vector128<int> vD7 = Vector128.Create(ID7);
        Vector128<int> vRnd2 = Vector128.Create(131072);
        Vector128<int> v128 = Vector128.Create(128);

        ref int wsRef = ref MemoryMarshal.GetReference(ws);

        for (int r = 0; r < 8; r++)
        {
            int off = r * 8;
            int x0 = dequantNatural[off], x1 = dequantNatural[off + 1], x2 = dequantNatural[off + 2], x3 = dequantNatural[off + 3];
            int x4 = dequantNatural[off + 4], x5 = dequantNatural[off + 5], x6 = dequantNatural[off + 6], x7 = dequantNatural[off + 7];
            if ((x1 | x2 | x3 | x4 | x5 | x6 | x7) == 0)
            {
                int dc = x0 << 2;
                Vector128<int> vdc = Vector128.Create(dc);
                vdc.StoreUnsafe(ref wsRef, (nuint)off);
                vdc.StoreUnsafe(ref wsRef, (nuint)(off + 4));
                continue;
            }
            int x0s = x0 << ScaleBits, x4s = x4 << ScaleBits;
            int z0 = x0s + x4s, z1 = x0s - x4s;
            int z2 = (IC2 * x2) + (IS2 * x6), z3 = (IS2 * x2) - (IC2 * x6);
            int e0 = z0 + z2, e3 = z0 - z2, e1 = z1 + z3, e2 = z1 - z3;
            int o0 = (ID1 * x1) + (ID3 * x3) + (ID5 * x5) + (ID7 * x7);
            int o1 = (ID3 * x1) - (ID7 * x3) - (ID1 * x5) - (ID5 * x7);
            int o2 = (ID5 * x1) - (ID1 * x3) + (ID7 * x5) + (ID3 * x7);
            int o3 = (ID7 * x1) - (ID5 * x3) + (ID3 * x5) - (ID1 * x7);
            ws[off] = (e0 + o0 + 1024) >> 11;
            ws[off + 1] = (e1 + o1 + 1024) >> 11;
            ws[off + 2] = (e2 + o2 + 1024) >> 11;
            ws[off + 3] = (e3 + o3 + 1024) >> 11;
            ws[off + 4] = (e3 - o3 + 1024) >> 11;
            ws[off + 5] = (e2 - o2 + 1024) >> 11;
            ws[off + 6] = (e1 - o1 + 1024) >> 11;
            ws[off + 7] = (e0 - o0 + 1024) >> 11;
        }

        ref byte dstRef = ref MemoryMarshal.GetReference(dstPlane);
        for (int pass = 0; pass < 2; pass++)
        {
            int o = pass * 4;
            Vector128<int> r0 = Vector128.LoadUnsafe(ref wsRef, (nuint)((0 * 8) + o));
            Vector128<int> r1 = Vector128.LoadUnsafe(ref wsRef, (nuint)((1 * 8) + o));
            Vector128<int> r2 = Vector128.LoadUnsafe(ref wsRef, (nuint)((2 * 8) + o));
            Vector128<int> r3 = Vector128.LoadUnsafe(ref wsRef, (nuint)((3 * 8) + o));
            Vector128<int> r4 = Vector128.LoadUnsafe(ref wsRef, (nuint)((4 * 8) + o));
            Vector128<int> r5 = Vector128.LoadUnsafe(ref wsRef, (nuint)((5 * 8) + o));
            Vector128<int> r6 = Vector128.LoadUnsafe(ref wsRef, (nuint)((6 * 8) + o));
            Vector128<int> r7 = Vector128.LoadUnsafe(ref wsRef, (nuint)((7 * 8) + o));

            IdctButterfly4AdvSimd(r0, r1, r2, r3, r4, r5, r6, r7,
                out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
                vC2, vS2, vD1, vD3, vD5, vD7);

            Store4BytesAdvSimd(ref dstRef, (0 * dstStride) + o, r0, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (1 * dstStride) + o, r1, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (2 * dstStride) + o, r2, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (3 * dstStride) + o, r3, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (4 * dstStride) + o, r4, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (5 * dstStride) + o, r5, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (6 * dstStride) + o, r6, vRnd2, v128);
            Store4BytesAdvSimd(ref dstRef, (7 * dstStride) + o, r7, vRnd2, v128);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4BytesAdvSimd(ref byte dstRef, int offset, Vector128<int> r, Vector128<int> vRnd2, Vector128<int> v128)
    {
        Vector128<int> shifted = AdvSimd.Add(AdvSimd.ShiftRightArithmetic(AdvSimd.Add(r, vRnd2), 18), v128);
        Vector64<short> s16 = AdvSimd.ExtractNarrowingSaturateLower(shifted);
        Vector64<byte> u8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(Vector128.Create(s16, s16));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), u8.AsUInt32().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdctButterfly4AdvSimd(
        Vector128<int> x0, Vector128<int> x1, Vector128<int> x2, Vector128<int> x3,
        Vector128<int> x4, Vector128<int> x5, Vector128<int> x6, Vector128<int> x7,
        out Vector128<int> y0, out Vector128<int> y1, out Vector128<int> y2, out Vector128<int> y3,
        out Vector128<int> y4, out Vector128<int> y5, out Vector128<int> y6, out Vector128<int> y7,
        Vector128<int> vC2, Vector128<int> vS2, Vector128<int> vD1, Vector128<int> vD3,
        Vector128<int> vD5, Vector128<int> vD7)
    {
        Vector128<int> x0s = x0 << ScaleBits;
        Vector128<int> x4s = x4 << ScaleBits;
        Vector128<int> z0 = AdvSimd.Add(x0s, x4s);
        Vector128<int> z1 = AdvSimd.Subtract(x0s, x4s);
        Vector128<int> z2 = AdvSimd.Add(AdvSimd.Multiply(vC2, x2), AdvSimd.Multiply(vS2, x6));
        Vector128<int> z3 = AdvSimd.Subtract(AdvSimd.Multiply(vS2, x2), AdvSimd.Multiply(vC2, x6));

        Vector128<int> e0 = AdvSimd.Add(z0, z2);
        Vector128<int> e3 = AdvSimd.Subtract(z0, z2);
        Vector128<int> e1 = AdvSimd.Add(z1, z3);
        Vector128<int> e2 = AdvSimd.Subtract(z1, z3);

        Vector128<int> o0 = AdvSimd.Add(
            AdvSimd.Add(AdvSimd.Multiply(vD1, x1), AdvSimd.Multiply(vD3, x3)),
            AdvSimd.Add(AdvSimd.Multiply(vD5, x5), AdvSimd.Multiply(vD7, x7)));
        Vector128<int> o1 = AdvSimd.Subtract(
            AdvSimd.Subtract(AdvSimd.Multiply(vD3, x1), AdvSimd.Multiply(vD7, x3)),
            AdvSimd.Add(AdvSimd.Multiply(vD1, x5), AdvSimd.Multiply(vD5, x7)));
        Vector128<int> o2 = AdvSimd.Add(
            AdvSimd.Subtract(AdvSimd.Multiply(vD5, x1), AdvSimd.Multiply(vD1, x3)),
            AdvSimd.Add(AdvSimd.Multiply(vD7, x5), AdvSimd.Multiply(vD3, x7)));
        Vector128<int> o3 = AdvSimd.Subtract(
            AdvSimd.Subtract(AdvSimd.Multiply(vD7, x1), AdvSimd.Multiply(vD5, x3)),
            AdvSimd.Subtract(AdvSimd.Multiply(vD1, x7), AdvSimd.Multiply(vD3, x5)));

        y0 = AdvSimd.Add(e0, o0);
        y1 = AdvSimd.Add(e1, o1);
        y2 = AdvSimd.Add(e2, o2);
        y3 = AdvSimd.Add(e3, o3);
        y4 = AdvSimd.Subtract(e3, o3);
        y5 = AdvSimd.Subtract(e2, o2);
        y6 = AdvSimd.Subtract(e1, o1);
        y7 = AdvSimd.Subtract(e0, o0);
    }

    internal static void ForwardDct8x8AdvSimd(ReadOnlySpan<float> spatial, Span<float> dct)
    {
        Span<float> tmp = stackalloc float[64];
        Vector128<float> vC2 = Vector128.Create(C2);
        Vector128<float> vS2 = Vector128.Create(S2);
        Vector128<float> vD1 = Vector128.Create(D1);
        Vector128<float> vD3 = Vector128.Create(D3);
        Vector128<float> vD5 = Vector128.Create(D5);
        Vector128<float> vD7 = Vector128.Create(D7);
        Vector128<float> vScale = Vector128.Create(0.125f);

        for (int y = 0; y < 8; y++)
        {
            int ro = y * 8;
            Fdct1D(
                spatial[ro], spatial[ro + 1], spatial[ro + 2], spatial[ro + 3],
                spatial[ro + 4], spatial[ro + 5], spatial[ro + 6], spatial[ro + 7],
                tmp.Slice(ro, 8));
        }

        ref float tmpRef = ref MemoryMarshal.GetReference(tmp);
        ref float dstRef = ref MemoryMarshal.GetReference(dct);
        for (int pass = 0; pass < 2; pass++)
        {
            int o = pass * 4;
            Vector128<float> x0 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((0 * 8) + o));
            Vector128<float> x1 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((1 * 8) + o));
            Vector128<float> x2 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((2 * 8) + o));
            Vector128<float> x3 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((3 * 8) + o));
            Vector128<float> x4 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((4 * 8) + o));
            Vector128<float> x5 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((5 * 8) + o));
            Vector128<float> x6 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((6 * 8) + o));
            Vector128<float> x7 = Vector128.LoadUnsafe(ref tmpRef, (nuint)((7 * 8) + o));

            Vector128<float> s0 = AdvSimd.Add(x0, x7), a0 = AdvSimd.Subtract(x0, x7);
            Vector128<float> s1 = AdvSimd.Add(x1, x6), a1 = AdvSimd.Subtract(x1, x6);
            Vector128<float> s2 = AdvSimd.Add(x2, x5), a2 = AdvSimd.Subtract(x2, x5);
            Vector128<float> s3 = AdvSimd.Add(x3, x4), a3 = AdvSimd.Subtract(x3, x4);

            Vector128<float> q0 = AdvSimd.Add(s0, s3), p0 = AdvSimd.Subtract(s0, s3);
            Vector128<float> q1 = AdvSimd.Add(s1, s2), p1 = AdvSimd.Subtract(s1, s2);

            AdvSimd.Multiply(AdvSimd.Add(q0, q1), vScale).StoreUnsafe(ref dstRef, (nuint)((0 * 8) + o));
            AdvSimd.Multiply(AdvSimd.Subtract(q0, q1), vScale).StoreUnsafe(ref dstRef, (nuint)((4 * 8) + o));
            AdvSimd.Multiply(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(p0, vC2), p1, vS2), vScale).StoreUnsafe(ref dstRef, (nuint)((2 * 8) + o));
            AdvSimd.Multiply(AdvSimd.FusedMultiplySubtract(AdvSimd.Multiply(p0, vS2), p1, vC2), vScale).StoreUnsafe(ref dstRef, (nuint)((6 * 8) + o));

            Vector128<float> y1 = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(a0, vD1), a1, vD3), a2, vD5), a3, vD7);
            Vector128<float> y3 = AdvSimd.FusedMultiplySubtract(AdvSimd.FusedMultiplySubtract(AdvSimd.FusedMultiplySubtract(AdvSimd.Multiply(a0, vD3), a1, vD7), a2, vD1), a3, vD5);
            Vector128<float> y5 = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplySubtract(AdvSimd.Multiply(a0, vD5), a1, vD1), a2, vD7), a3, vD3);
            Vector128<float> y7 = AdvSimd.FusedMultiplySubtract(AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplySubtract(AdvSimd.Multiply(a0, vD7), a1, vD5), a2, vD3), a3, vD1);

            AdvSimd.Multiply(y1, vScale).StoreUnsafe(ref dstRef, (nuint)((1 * 8) + o));
            AdvSimd.Multiply(y3, vScale).StoreUnsafe(ref dstRef, (nuint)((3 * 8) + o));
            AdvSimd.Multiply(y5, vScale).StoreUnsafe(ref dstRef, (nuint)((5 * 8) + o));
            AdvSimd.Multiply(y7, vScale).StoreUnsafe(ref dstRef, (nuint)((7 * 8) + o));
        }
    }

    /// <summary>跨平台 <c>Vector128&lt;int&gt;</c> 13-bit 定點 8×8 IDCT（與標量參考 100% 位元級一致，獨立 <c>NoInlining</c>）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void InverseDct8x8Vector128(ReadOnlySpan<short> dequantNatural, Span<byte> dstPlane, int dstStride)
    {
        if (!BitConverter.IsLittleEndian || dequantNatural.Length < 64 || dstStride < 0 || dstPlane.Length < 8 || (long)dstStride * 7 + 8 > dstPlane.Length)
        {
            InverseDct8x8Scalar(dequantNatural, dstPlane, dstStride);
            return;
        }

        Span<int> ws = stackalloc int[64];
        Vector128<int> vC2 = Vector128.Create(IC2);
        Vector128<int> vS2 = Vector128.Create(IS2);
        Vector128<int> vD1 = Vector128.Create(ID1);
        Vector128<int> vD3 = Vector128.Create(ID3);
        Vector128<int> vD5 = Vector128.Create(ID5);
        Vector128<int> vD7 = Vector128.Create(ID7);
        Vector128<int> vRnd1 = Vector128.Create(1024);
        Vector128<int> vRnd2 = Vector128.Create(131072);
        Vector128<int> v128 = Vector128.Create(128);

        ref short srcRef = ref MemoryMarshal.GetReference(dequantNatural);
        ref int wsRef = ref MemoryMarshal.GetReference(ws);

        for (int pass = 0; pass < 2; pass++)
        {
            int rBase = pass * 4;
            Vector128<short> s0 = Vector128.LoadUnsafe(ref srcRef, (nuint)((rBase + 0) * 8));
            Vector128<short> s1 = Vector128.LoadUnsafe(ref srcRef, (nuint)((rBase + 1) * 8));
            Vector128<short> s2 = Vector128.LoadUnsafe(ref srcRef, (nuint)((rBase + 2) * 8));
            Vector128<short> s3 = Vector128.LoadUnsafe(ref srcRef, (nuint)((rBase + 3) * 8));

            Vector128<int> a0 = WidenLowInt16(s0), a1 = WidenLowInt16(s1), a2 = WidenLowInt16(s2), a3 = WidenLowInt16(s3);
            Vector128<int> b0 = WidenHighInt16(s0), b1 = WidenHighInt16(s1), b2 = WidenHighInt16(s2), b3 = WidenHighInt16(s3);

            Transpose4x4Int32(ref a0, ref a1, ref a2, ref a3);
            Transpose4x4Int32(ref b0, ref b1, ref b2, ref b3);

            IdctButterfly4Vector128(a0, a1, a2, a3, b0, b1, b2, b3,
                out Vector128<int> y0, out Vector128<int> y1, out Vector128<int> y2, out Vector128<int> y3,
                out Vector128<int> y4, out Vector128<int> y5, out Vector128<int> y6, out Vector128<int> y7,
                vC2, vS2, vD1, vD3, vD5, vD7);

            ((y0 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((0 * 8) + rBase));
            ((y1 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((1 * 8) + rBase));
            ((y2 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((2 * 8) + rBase));
            ((y3 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((3 * 8) + rBase));
            ((y4 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((4 * 8) + rBase));
            ((y5 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((5 * 8) + rBase));
            ((y6 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((6 * 8) + rBase));
            ((y7 + vRnd1) >> 11).StoreUnsafe(ref wsRef, (nuint)((7 * 8) + rBase));
        }

        Span<int> outBuf = stackalloc int[64];
        ref int outRef = ref MemoryMarshal.GetReference(outBuf);

        for (int pass = 0; pass < 2; pass++)
        {
            int cBase = pass * 4;
            Vector128<int> a0 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 0) * 8) + 0));
            Vector128<int> a1 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 1) * 8) + 0));
            Vector128<int> a2 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 2) * 8) + 0));
            Vector128<int> a3 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 3) * 8) + 0));
            Vector128<int> b0 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 0) * 8) + 4));
            Vector128<int> b1 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 1) * 8) + 4));
            Vector128<int> b2 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 2) * 8) + 4));
            Vector128<int> b3 = Vector128.LoadUnsafe(ref wsRef, (nuint)(((cBase + 3) * 8) + 4));

            Transpose4x4Int32(ref a0, ref a1, ref a2, ref a3);
            Transpose4x4Int32(ref b0, ref b1, ref b2, ref b3);

            IdctButterfly4Vector128(a0, a1, a2, a3, b0, b1, b2, b3,
                out Vector128<int> y0, out Vector128<int> y1, out Vector128<int> y2, out Vector128<int> y3,
                out Vector128<int> y4, out Vector128<int> y5, out Vector128<int> y6, out Vector128<int> y7,
                vC2, vS2, vD1, vD3, vD5, vD7);

            (((y0 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((0 * 8) + cBase));
            (((y1 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((1 * 8) + cBase));
            (((y2 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((2 * 8) + cBase));
            (((y3 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((3 * 8) + cBase));
            (((y4 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((4 * 8) + cBase));
            (((y5 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((5 * 8) + cBase));
            (((y6 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((6 * 8) + cBase));
            (((y7 + vRnd2) >> 18) + v128).StoreUnsafe(ref outRef, (nuint)((7 * 8) + cBase));
        }

        ref byte dstRef = ref MemoryMarshal.GetReference(dstPlane);
        for (int r = 0; r < 8; r++)
        {
            nuint off = (nuint)(r * 8);
            Vector128<int> lo = Vector128.LoadUnsafe(ref outRef, off);
            Vector128<int> hi = Vector128.LoadUnsafe(ref outRef, off + 4);
            Store8BytesFromInt32(ref dstRef, r * dstStride, lo, hi);
        }
    }

    /// <summary>跨平台 <c>Vector128&lt;float&gt;</c> 8×8 正向 DCT（雙 pass 4×4 轉置，獨立 <c>NoInlining</c>）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ForwardDct8x8Vector128(ReadOnlySpan<float> spatial, Span<float> dct)
    {
        if (spatial.Length < 64 || dct.Length < 64)
        {
            ForwardDct8x8Scalar(spatial, dct);
            return;
        }

        Span<float> tmp = stackalloc float[64];
        Vector128<float> vC2 = Vector128.Create(C2);
        Vector128<float> vS2 = Vector128.Create(S2);
        Vector128<float> vD1 = Vector128.Create(D1);
        Vector128<float> vD3 = Vector128.Create(D3);
        Vector128<float> vD5 = Vector128.Create(D5);
        Vector128<float> vD7 = Vector128.Create(D7);
        Vector128<float> vScale = Vector128.Create(0.125f);

        ref float srcRef = ref MemoryMarshal.GetReference(spatial);
        ref float tmpRef = ref MemoryMarshal.GetReference(tmp);
        ref float dstRef = ref MemoryMarshal.GetReference(dct);

        for (int pass = 0; pass < 2; pass++)
        {
            int rBase = pass * 4;
            Vector128<float> a0 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 0) * 8) + 0));
            Vector128<float> a1 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 1) * 8) + 0));
            Vector128<float> a2 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 2) * 8) + 0));
            Vector128<float> a3 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 3) * 8) + 0));
            Vector128<float> b0 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 0) * 8) + 4));
            Vector128<float> b1 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 1) * 8) + 4));
            Vector128<float> b2 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 2) * 8) + 4));
            Vector128<float> b3 = Vector128.LoadUnsafe(ref srcRef, (nuint)(((rBase + 3) * 8) + 4));

            Transpose4x4Float(ref a0, ref a1, ref a2, ref a3);
            Transpose4x4Float(ref b0, ref b1, ref b2, ref b3);

            FdctButterfly4Vector128(a0, a1, a2, a3, b0, b1, b2, b3,
                out Vector128<float> y0, out Vector128<float> y1, out Vector128<float> y2, out Vector128<float> y3,
                out Vector128<float> y4, out Vector128<float> y5, out Vector128<float> y6, out Vector128<float> y7,
                vC2, vS2, vD1, vD3, vD5, vD7);

            y0.StoreUnsafe(ref tmpRef, (nuint)((0 * 8) + rBase));
            y1.StoreUnsafe(ref tmpRef, (nuint)((1 * 8) + rBase));
            y2.StoreUnsafe(ref tmpRef, (nuint)((2 * 8) + rBase));
            y3.StoreUnsafe(ref tmpRef, (nuint)((3 * 8) + rBase));
            y4.StoreUnsafe(ref tmpRef, (nuint)((4 * 8) + rBase));
            y5.StoreUnsafe(ref tmpRef, (nuint)((5 * 8) + rBase));
            y6.StoreUnsafe(ref tmpRef, (nuint)((6 * 8) + rBase));
            y7.StoreUnsafe(ref tmpRef, (nuint)((7 * 8) + rBase));
        }

        for (int pass = 0; pass < 2; pass++)
        {
            int uBase = pass * 4;
            Vector128<float> a0 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 0) * 8) + 0));
            Vector128<float> a1 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 1) * 8) + 0));
            Vector128<float> a2 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 2) * 8) + 0));
            Vector128<float> a3 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 3) * 8) + 0));
            Vector128<float> b0 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 0) * 8) + 4));
            Vector128<float> b1 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 1) * 8) + 4));
            Vector128<float> b2 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 2) * 8) + 4));
            Vector128<float> b3 = Vector128.LoadUnsafe(ref tmpRef, (nuint)(((uBase + 3) * 8) + 4));

            Transpose4x4Float(ref a0, ref a1, ref a2, ref a3);
            Transpose4x4Float(ref b0, ref b1, ref b2, ref b3);

            FdctButterfly4Vector128(a0, a1, a2, a3, b0, b1, b2, b3,
                out Vector128<float> y0, out Vector128<float> y1, out Vector128<float> y2, out Vector128<float> y3,
                out Vector128<float> y4, out Vector128<float> y5, out Vector128<float> y6, out Vector128<float> y7,
                vC2, vS2, vD1, vD3, vD5, vD7);

            (y0 * vScale).StoreUnsafe(ref dstRef, (nuint)((0 * 8) + uBase));
            (y1 * vScale).StoreUnsafe(ref dstRef, (nuint)((1 * 8) + uBase));
            (y2 * vScale).StoreUnsafe(ref dstRef, (nuint)((2 * 8) + uBase));
            (y3 * vScale).StoreUnsafe(ref dstRef, (nuint)((3 * 8) + uBase));
            (y4 * vScale).StoreUnsafe(ref dstRef, (nuint)((4 * 8) + uBase));
            (y5 * vScale).StoreUnsafe(ref dstRef, (nuint)((5 * 8) + uBase));
            (y6 * vScale).StoreUnsafe(ref dstRef, (nuint)((6 * 8) + uBase));
            (y7 * vScale).StoreUnsafe(ref dstRef, (nuint)((7 * 8) + uBase));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> WidenLowInt16(Vector128<short> v)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int32(v);
        return Vector128.WidenLower(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> WidenHighInt16(Vector128<short> v)
    {
        if (Sse41.IsSupported)
            return Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(v, 8));
        return Vector128.WidenUpper(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Int32(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
            Vector128<int> t1 = Sse2.UnpackHigh(r0, r1);
            Vector128<int> t2 = Sse2.UnpackLow(r2, r3);
            Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
            r0 = Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32();
            r1 = Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32();
            r2 = Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32();
            r3 = Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32();
            return;
        }
        Vector128<float> f0 = r0.AsSingle(), f1 = r1.AsSingle(), f2 = r2.AsSingle(), f3 = r3.AsSingle();
        Transpose4x4Float(ref f0, ref f1, ref f2, ref f3);
        r0 = f0.AsInt32(); r1 = f1.AsInt32(); r2 = f2.AsInt32(); r3 = f3.AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Float(
        ref Vector128<float> r0, ref Vector128<float> r1, ref Vector128<float> r2, ref Vector128<float> r3)
    {
        if (Sse.IsSupported)
        {
            Vector128<float> t0 = Sse.UnpackLow(r0, r1);
            Vector128<float> t1 = Sse.UnpackHigh(r0, r1);
            Vector128<float> t2 = Sse.UnpackLow(r2, r3);
            Vector128<float> t3 = Sse.UnpackHigh(r2, r3);
            r0 = Sse.MoveLowToHigh(t0, t2);
            r1 = Sse.MoveHighToLow(t2, t0);
            r2 = Sse.MoveLowToHigh(t1, t3);
            r3 = Sse.MoveHighToLow(t3, t1);
            return;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<float> t0 = AdvSimd.Arm64.ZipLow(r0, r1);
            Vector128<float> t1 = AdvSimd.Arm64.ZipHigh(r0, r1);
            Vector128<float> t2 = AdvSimd.Arm64.ZipLow(r2, r3);
            Vector128<float> t3 = AdvSimd.Arm64.ZipHigh(r2, r3);
            r0 = AdvSimd.Arm64.ZipLow(t0.AsInt64(), t2.AsInt64()).AsSingle();
            r1 = AdvSimd.Arm64.ZipHigh(t0.AsInt64(), t2.AsInt64()).AsSingle();
            r2 = AdvSimd.Arm64.ZipLow(t1.AsInt64(), t3.AsInt64()).AsSingle();
            r3 = AdvSimd.Arm64.ZipHigh(t1.AsInt64(), t3.AsInt64()).AsSingle();
            return;
        }
        Vector128<float> c0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        Vector128<float> c1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        Vector128<float> c2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        Vector128<float> c3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = c0; r1 = c1; r2 = c2; r3 = c3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdctButterfly4Vector128(
        Vector128<int> x0, Vector128<int> x1, Vector128<int> x2, Vector128<int> x3,
        Vector128<int> x4, Vector128<int> x5, Vector128<int> x6, Vector128<int> x7,
        out Vector128<int> y0, out Vector128<int> y1, out Vector128<int> y2, out Vector128<int> y3,
        out Vector128<int> y4, out Vector128<int> y5, out Vector128<int> y6, out Vector128<int> y7,
        Vector128<int> vC2, Vector128<int> vS2, Vector128<int> vD1, Vector128<int> vD3,
        Vector128<int> vD5, Vector128<int> vD7)
    {
        Vector128<int> x0s = x0 << ScaleBits;
        Vector128<int> x4s = x4 << ScaleBits;
        Vector128<int> z0 = x0s + x4s;
        Vector128<int> z1 = x0s - x4s;
        Vector128<int> z2 = (vC2 * x2) + (vS2 * x6);
        Vector128<int> z3 = (vS2 * x2) - (vC2 * x6);

        Vector128<int> e0 = z0 + z2;
        Vector128<int> e3 = z0 - z2;
        Vector128<int> e1 = z1 + z3;
        Vector128<int> e2 = z1 - z3;

        Vector128<int> o0 = (vD1 * x1) + (vD3 * x3) + (vD5 * x5) + (vD7 * x7);
        Vector128<int> o1 = (vD3 * x1) - (vD7 * x3) - (vD1 * x5) - (vD5 * x7);
        Vector128<int> o2 = (vD5 * x1) - (vD1 * x3) + (vD7 * x5) + (vD3 * x7);
        Vector128<int> o3 = (vD7 * x1) - (vD5 * x3) + (vD3 * x5) - (vD1 * x7);

        y0 = e0 + o0;
        y1 = e1 + o1;
        y2 = e2 + o2;
        y3 = e3 + o3;
        y4 = e3 - o3;
        y5 = e2 - o2;
        y6 = e1 - o1;
        y7 = e0 - o0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FdctButterfly4Vector128(
        Vector128<float> x0, Vector128<float> x1, Vector128<float> x2, Vector128<float> x3,
        Vector128<float> x4, Vector128<float> x5, Vector128<float> x6, Vector128<float> x7,
        out Vector128<float> y0, out Vector128<float> y1, out Vector128<float> y2, out Vector128<float> y3,
        out Vector128<float> y4, out Vector128<float> y5, out Vector128<float> y6, out Vector128<float> y7,
        Vector128<float> vC2, Vector128<float> vS2, Vector128<float> vD1, Vector128<float> vD3,
        Vector128<float> vD5, Vector128<float> vD7)
    {
        Vector128<float> s0 = x0 + x7, a0 = x0 - x7;
        Vector128<float> s1 = x1 + x6, a1 = x1 - x6;
        Vector128<float> s2 = x2 + x5, a2 = x2 - x5;
        Vector128<float> s3 = x3 + x4, a3 = x3 - x4;

        Vector128<float> q0 = s0 + s3, p0 = s0 - s3;
        Vector128<float> q1 = s1 + s2, p1 = s1 - s2;

        y0 = q0 + q1;
        y4 = q0 - q1;
        y2 = Vector128.MultiplyAddEstimate(p1, vS2, p0 * vC2);
        y6 = Vector128.MultiplyAddEstimate(-p1, vC2, p0 * vS2);

        y1 = Vector128.MultiplyAddEstimate(a3, vD7, Vector128.MultiplyAddEstimate(a2, vD5, Vector128.MultiplyAddEstimate(a1, vD3, a0 * vD1)));
        y3 = Vector128.MultiplyAddEstimate(-a3, vD5, Vector128.MultiplyAddEstimate(-a2, vD1, Vector128.MultiplyAddEstimate(-a1, vD7, a0 * vD3)));
        y5 = Vector128.MultiplyAddEstimate(a3, vD3, Vector128.MultiplyAddEstimate(a2, vD7, Vector128.MultiplyAddEstimate(-a1, vD1, a0 * vD5)));
        y7 = Vector128.MultiplyAddEstimate(-a3, vD1, Vector128.MultiplyAddEstimate(a2, vD3, Vector128.MultiplyAddEstimate(-a1, vD5, a0 * vD7)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8BytesFromInt32(ref byte dstRef, int offset, Vector128<int> lo, Vector128<int> hi)
    {
        if (Sse2.IsSupported)
        {
            Vector128<short> s16 = Sse2.PackSignedSaturate(lo, hi);
            Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), u8.AsUInt64().ToScalar());
            return;
        }
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        Vector128<int> cLo = Vector128.Min(Vector128.Max(lo, vZero), v255);
        Vector128<int> cHi = Vector128.Min(Vector128.Max(hi, vZero), v255);
        ulong packed =
            (uint)cLo.GetElement(0)
            | ((ulong)(uint)cLo.GetElement(1) << 8)
            | ((ulong)(uint)cLo.GetElement(2) << 16)
            | ((ulong)(uint)cLo.GetElement(3) << 24)
            | ((ulong)(uint)cHi.GetElement(0) << 32)
            | ((ulong)(uint)cHi.GetElement(1) << 40)
            | ((ulong)(uint)cHi.GetElement(2) << 48)
            | ((ulong)(uint)cHi.GetElement(3) << 56);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), packed);
    }
}
