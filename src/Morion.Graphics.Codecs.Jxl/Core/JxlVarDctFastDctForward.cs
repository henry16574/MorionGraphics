// Forward scaled DCT kernels adapted from libjxl v0.7.0 enc_transforms-inl.h / dct-inl.h (BSD-3-Clause, the JPEG XL Project Authors; see THIRD-PARTY-NOTICES.txt).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// Full 2D in-register AVX2+FMA forward scaled DCT kernels (8×8 and 16×16)
/// matching <c>libjxl v0.7.0</c> <c>enc_transforms-inl.h</c> / <c>dct-inl.h</c>.
/// </summary>
internal static class JxlVarDctFastDctForward
{
    private static Vector256<float> VSqrt2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(1.41421356237f); }
    private static Vector256<float> VInv8 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(1f / 8f); }
    private static Vector256<float> VInv16 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(1f / 16f); }
    private static Vector256<float> VWc4_0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc4_0); }
    private static Vector256<float> VWc4_1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc4_1); }
    private static Vector256<float> VWc8_0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc8_0); }
    private static Vector256<float> VWc8_1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc8_1); }
    private static Vector256<float> VWc8_2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc8_2); }
    private static Vector256<float> VWc8_3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(JxlVarDctFastDct.Wc8_3); }

    /// <summary>Full 2D in-register AVX2+FMA 8×8 scaled forward DCT (transposed CoefficientLayout output).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ComputeScaledDct8x8Avx(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        ref float srcRef = ref MemoryMarshal.GetReference(src);
        nuint s = (nuint)srcStride;
        Vector256<float> r0 = Vector256.LoadUnsafe(ref srcRef, 0 * s);
        Vector256<float> r1 = Vector256.LoadUnsafe(ref srcRef, 1 * s);
        Vector256<float> r2 = Vector256.LoadUnsafe(ref srcRef, 2 * s);
        Vector256<float> r3 = Vector256.LoadUnsafe(ref srcRef, 3 * s);
        Vector256<float> r4 = Vector256.LoadUnsafe(ref srcRef, 4 * s);
        Vector256<float> r5 = Vector256.LoadUnsafe(ref srcRef, 5 * s);
        Vector256<float> r6 = Vector256.LoadUnsafe(ref srcRef, 6 * s);
        Vector256<float> r7 = Vector256.LoadUnsafe(ref srcRef, 7 * s);

        Dct8RegsAvx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        r0 *= VInv8; r1 *= VInv8; r2 *= VInv8; r3 *= VInv8;
        r4 *= VInv8; r5 *= VInv8; r6 *= VInv8; r7 *= VInv8;

        JxlVarDctFastDct.Transpose8x8Avx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        Dct8RegsAvx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ref float dstRef = ref MemoryMarshal.GetReference(dst);
        (r0 * VInv8).StoreUnsafe(ref dstRef, 0);
        (r1 * VInv8).StoreUnsafe(ref dstRef, 8);
        (r2 * VInv8).StoreUnsafe(ref dstRef, 16);
        (r3 * VInv8).StoreUnsafe(ref dstRef, 24);
        (r4 * VInv8).StoreUnsafe(ref dstRef, 32);
        (r5 * VInv8).StoreUnsafe(ref dstRef, 40);
        (r6 * VInv8).StoreUnsafe(ref dstRef, 48);
        (r7 * VInv8).StoreUnsafe(ref dstRef, 56);
    }

    /// <summary>Full 2D AVX2+FMA 16×16 scaled forward DCT (transposed CoefficientLayout output).</summary>
    public static void ComputeScaledDct16x16Avx(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        Span<float> work = stackalloc float[256];
        Dct16ColumnsAvx(src, srcStride, work, 16);
        Dct16ColumnsAvx(src[8..], srcStride, work[8..], 16);

        JxlVarDctFastDct.Transpose16x16InPlaceAvx(work);

        Dct16ColumnsAvx(work, 16, dst, 16);
        Dct16ColumnsAvx(work[8..], 16, dst[8..], 16);
    }

    private static void Dct16ColumnsAvx(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        ref float srcRef = ref MemoryMarshal.GetReference(src);
        ref float dstRef = ref MemoryMarshal.GetReference(dst);
        float[] wc = JxlVarDctFastDct.WcMult16;

        Vector256<float> e0, e1, e2, e3, e4, e5, e6, e7;
        Vector256<float> o0, o1, o2, o3, o4, o5, o6, o7;

        nuint s = (nuint)srcStride;
        Vector256<float> a, b;
        a = Vector256.LoadUnsafe(ref srcRef, 0 * s); b = Vector256.LoadUnsafe(ref srcRef, 15 * s);
        e0 = a + b; o0 = (a - b) * Vector256.Create(wc[0]);
        a = Vector256.LoadUnsafe(ref srcRef, 1 * s); b = Vector256.LoadUnsafe(ref srcRef, 14 * s);
        e1 = a + b; o1 = (a - b) * Vector256.Create(wc[1]);
        a = Vector256.LoadUnsafe(ref srcRef, 2 * s); b = Vector256.LoadUnsafe(ref srcRef, 13 * s);
        e2 = a + b; o2 = (a - b) * Vector256.Create(wc[2]);
        a = Vector256.LoadUnsafe(ref srcRef, 3 * s); b = Vector256.LoadUnsafe(ref srcRef, 12 * s);
        e3 = a + b; o3 = (a - b) * Vector256.Create(wc[3]);
        a = Vector256.LoadUnsafe(ref srcRef, 4 * s); b = Vector256.LoadUnsafe(ref srcRef, 11 * s);
        e4 = a + b; o4 = (a - b) * Vector256.Create(wc[4]);
        a = Vector256.LoadUnsafe(ref srcRef, 5 * s); b = Vector256.LoadUnsafe(ref srcRef, 10 * s);
        e5 = a + b; o5 = (a - b) * Vector256.Create(wc[5]);
        a = Vector256.LoadUnsafe(ref srcRef, 6 * s); b = Vector256.LoadUnsafe(ref srcRef, 9 * s);
        e6 = a + b; o6 = (a - b) * Vector256.Create(wc[6]);
        a = Vector256.LoadUnsafe(ref srcRef, 7 * s); b = Vector256.LoadUnsafe(ref srcRef, 8 * s);
        e7 = a + b; o7 = (a - b) * Vector256.Create(wc[7]);

        Dct8RegsAvx(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7);
        Dct8RegsAvx(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7);

        o0 = Fma.MultiplyAdd(o0, VSqrt2, o1);
        o1 += o2;
        o2 += o3;
        o3 += o4;
        o4 += o5;
        o5 += o6;
        o6 += o7;

        nuint d = (nuint)dstStride;
        (e0 * VInv16).StoreUnsafe(ref dstRef, 0 * d);
        (o0 * VInv16).StoreUnsafe(ref dstRef, 1 * d);
        (e1 * VInv16).StoreUnsafe(ref dstRef, 2 * d);
        (o1 * VInv16).StoreUnsafe(ref dstRef, 3 * d);
        (e2 * VInv16).StoreUnsafe(ref dstRef, 4 * d);
        (o2 * VInv16).StoreUnsafe(ref dstRef, 5 * d);
        (e3 * VInv16).StoreUnsafe(ref dstRef, 6 * d);
        (o3 * VInv16).StoreUnsafe(ref dstRef, 7 * d);
        (e4 * VInv16).StoreUnsafe(ref dstRef, 8 * d);
        (o4 * VInv16).StoreUnsafe(ref dstRef, 9 * d);
        (e5 * VInv16).StoreUnsafe(ref dstRef, 10 * d);
        (o5 * VInv16).StoreUnsafe(ref dstRef, 11 * d);
        (e6 * VInv16).StoreUnsafe(ref dstRef, 12 * d);
        (o6 * VInv16).StoreUnsafe(ref dstRef, 13 * d);
        (e7 * VInv16).StoreUnsafe(ref dstRef, 14 * d);
        (o7 * VInv16).StoreUnsafe(ref dstRef, 15 * d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct4RegsAvx(
        ref Vector256<float> m0, ref Vector256<float> m1, ref Vector256<float> m2, ref Vector256<float> m3)
    {
        Vector256<float> a0 = m0 + m3;
        Vector256<float> a1 = m1 + m2;
        Vector256<float> b0 = (m0 - m3) * VWc4_0;
        Vector256<float> b1 = (m1 - m2) * VWc4_1;
        Vector256<float> e0 = a0 + a1;
        Vector256<float> e1 = a0 - a1;
        Vector256<float> o0 = b0 + b1;
        Vector256<float> o1 = b0 - b1;
        m0 = e0;
        m1 = Fma.MultiplyAdd(o0, VSqrt2, o1);
        m2 = e1;
        m3 = o1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct8RegsAvx(
        ref Vector256<float> m0, ref Vector256<float> m1, ref Vector256<float> m2, ref Vector256<float> m3,
        ref Vector256<float> m4, ref Vector256<float> m5, ref Vector256<float> m6, ref Vector256<float> m7)
    {
        Vector256<float> e0 = m0 + m7;
        Vector256<float> e1 = m1 + m6;
        Vector256<float> e2 = m2 + m5;
        Vector256<float> e3 = m3 + m4;
        Vector256<float> o0 = (m0 - m7) * VWc8_0;
        Vector256<float> o1 = (m1 - m6) * VWc8_1;
        Vector256<float> o2 = (m2 - m5) * VWc8_2;
        Vector256<float> o3 = (m3 - m4) * VWc8_3;
        Dct4RegsAvx(ref e0, ref e1, ref e2, ref e3);
        Dct4RegsAvx(ref o0, ref o1, ref o2, ref o3);
        o0 = Fma.MultiplyAdd(o0, VSqrt2, o1);
        o1 += o2;
        o2 += o3;
        m0 = e0; m1 = o0;
        m2 = e1; m3 = o1;
        m4 = e2; m5 = o2;
        m6 = e3; m7 = o3;
    }

    // ──────────────────────── Cross-Platform Vector128<T> Forward DCT ────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static void ComputeScaledDct8x8Vector128(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        if (srcStride < 8 || (long)src.Length < (7L * srcStride) + 8 || dst.Length < 64)
            throw new ArgumentException("Source or destination span too small for 8x8 DCT.", nameof(dst));

        Vector128<float> vInv8 = Vector128.Create(1f / 8f);
        ref float sRef = ref MemoryMarshal.GetReference(src);
        nuint s = (nuint)srcStride;
        Vector128<float> l0 = Vector128.LoadUnsafe(ref sRef, 0 * s), h0 = Vector128.LoadUnsafe(ref sRef, (0 * s) + 4);
        Vector128<float> l1 = Vector128.LoadUnsafe(ref sRef, 1 * s), h1 = Vector128.LoadUnsafe(ref sRef, (1 * s) + 4);
        Vector128<float> l2 = Vector128.LoadUnsafe(ref sRef, 2 * s), h2 = Vector128.LoadUnsafe(ref sRef, (2 * s) + 4);
        Vector128<float> l3 = Vector128.LoadUnsafe(ref sRef, 3 * s), h3 = Vector128.LoadUnsafe(ref sRef, (3 * s) + 4);
        Vector128<float> l4 = Vector128.LoadUnsafe(ref sRef, 4 * s), h4 = Vector128.LoadUnsafe(ref sRef, (4 * s) + 4);
        Vector128<float> l5 = Vector128.LoadUnsafe(ref sRef, 5 * s), h5 = Vector128.LoadUnsafe(ref sRef, (5 * s) + 4);
        Vector128<float> l6 = Vector128.LoadUnsafe(ref sRef, 6 * s), h6 = Vector128.LoadUnsafe(ref sRef, (6 * s) + 4);
        Vector128<float> l7 = Vector128.LoadUnsafe(ref sRef, 7 * s), h7 = Vector128.LoadUnsafe(ref sRef, (7 * s) + 4);

        Dct8RegsVector128(ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7);
        Dct8RegsVector128(ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
        l0 *= vInv8; l1 *= vInv8; l2 *= vInv8; l3 *= vInv8; l4 *= vInv8; l5 *= vInv8; l6 *= vInv8; l7 *= vInv8;
        h0 *= vInv8; h1 *= vInv8; h2 *= vInv8; h3 *= vInv8; h4 *= vInv8; h5 *= vInv8; h6 *= vInv8; h7 *= vInv8;

        JxlVarDctFastDct.Transpose8x8Vector128(
            ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7,
            ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);

        Dct8RegsVector128(ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7);
        Dct8RegsVector128(ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        (l0 * vInv8).StoreUnsafe(ref dRef, 0); (h0 * vInv8).StoreUnsafe(ref dRef, 4);
        (l1 * vInv8).StoreUnsafe(ref dRef, 8); (h1 * vInv8).StoreUnsafe(ref dRef, 12);
        (l2 * vInv8).StoreUnsafe(ref dRef, 16); (h2 * vInv8).StoreUnsafe(ref dRef, 20);
        (l3 * vInv8).StoreUnsafe(ref dRef, 24); (h3 * vInv8).StoreUnsafe(ref dRef, 28);
        (l4 * vInv8).StoreUnsafe(ref dRef, 32); (h4 * vInv8).StoreUnsafe(ref dRef, 36);
        (l5 * vInv8).StoreUnsafe(ref dRef, 40); (h5 * vInv8).StoreUnsafe(ref dRef, 44);
        (l6 * vInv8).StoreUnsafe(ref dRef, 48); (h6 * vInv8).StoreUnsafe(ref dRef, 52);
        (l7 * vInv8).StoreUnsafe(ref dRef, 56); (h7 * vInv8).StoreUnsafe(ref dRef, 60);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static void ComputeScaledDct16x16Vector128(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        if (srcStride < 16 || (long)src.Length < (15L * srcStride) + 16 || dst.Length < 256)
            throw new ArgumentException("Source or destination span too small for 16x16 DCT.", nameof(dst));

        Span<float> work = stackalloc float[256];
        Dct16ColumnsVector128(src, srcStride, work, 16);
        Dct16ColumnsVector128(src[4..], srcStride, work[4..], 16);
        Dct16ColumnsVector128(src[8..], srcStride, work[8..], 16);
        Dct16ColumnsVector128(src[12..], srcStride, work[12..], 16);

        JxlVarDctFastDct.Transpose16x16InPlaceVector128(work);

        Dct16ColumnsVector128(work, 16, dst, 16);
        Dct16ColumnsVector128(work[4..], 16, dst[4..], 16);
        Dct16ColumnsVector128(work[8..], 16, dst[8..], 16);
        Dct16ColumnsVector128(work[12..], 16, dst[12..], 16);
    }

    private static void Dct16ColumnsVector128(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        ref float sRef = ref MemoryMarshal.GetReference(src);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        float[] wc = JxlVarDctFastDct.WcMult16;
        Vector128<float> vSqrt2 = Vector128.Create(1.41421356237f);
        Vector128<float> vInv16 = Vector128.Create(1f / 16f);
        nuint s = (nuint)srcStride, d = (nuint)dstStride;

        Vector128<float> a, b;
        a = Vector128.LoadUnsafe(ref sRef, 0 * s); b = Vector128.LoadUnsafe(ref sRef, 15 * s);
        Vector128<float> e0 = a + b, o0 = (a - b) * Vector128.Create(wc[0]);
        a = Vector128.LoadUnsafe(ref sRef, 1 * s); b = Vector128.LoadUnsafe(ref sRef, 14 * s);
        Vector128<float> e1 = a + b, o1 = (a - b) * Vector128.Create(wc[1]);
        a = Vector128.LoadUnsafe(ref sRef, 2 * s); b = Vector128.LoadUnsafe(ref sRef, 13 * s);
        Vector128<float> e2 = a + b, o2 = (a - b) * Vector128.Create(wc[2]);
        a = Vector128.LoadUnsafe(ref sRef, 3 * s); b = Vector128.LoadUnsafe(ref sRef, 12 * s);
        Vector128<float> e3 = a + b, o3 = (a - b) * Vector128.Create(wc[3]);
        a = Vector128.LoadUnsafe(ref sRef, 4 * s); b = Vector128.LoadUnsafe(ref sRef, 11 * s);
        Vector128<float> e4 = a + b, o4 = (a - b) * Vector128.Create(wc[4]);
        a = Vector128.LoadUnsafe(ref sRef, 5 * s); b = Vector128.LoadUnsafe(ref sRef, 10 * s);
        Vector128<float> e5 = a + b, o5 = (a - b) * Vector128.Create(wc[5]);
        a = Vector128.LoadUnsafe(ref sRef, 6 * s); b = Vector128.LoadUnsafe(ref sRef, 9 * s);
        Vector128<float> e6 = a + b, o6 = (a - b) * Vector128.Create(wc[6]);
        a = Vector128.LoadUnsafe(ref sRef, 7 * s); b = Vector128.LoadUnsafe(ref sRef, 8 * s);
        Vector128<float> e7 = a + b, o7 = (a - b) * Vector128.Create(wc[7]);

        Dct8RegsVector128(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7);
        Dct8RegsVector128(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7);

        o0 = (o0 * vSqrt2) + o1;
        o1 += o2; o2 += o3; o3 += o4; o4 += o5; o5 += o6; o6 += o7;

        (e0 * vInv16).StoreUnsafe(ref dRef, 0 * d); (o0 * vInv16).StoreUnsafe(ref dRef, 1 * d);
        (e1 * vInv16).StoreUnsafe(ref dRef, 2 * d); (o1 * vInv16).StoreUnsafe(ref dRef, 3 * d);
        (e2 * vInv16).StoreUnsafe(ref dRef, 4 * d); (o2 * vInv16).StoreUnsafe(ref dRef, 5 * d);
        (e3 * vInv16).StoreUnsafe(ref dRef, 6 * d); (o3 * vInv16).StoreUnsafe(ref dRef, 7 * d);
        (e4 * vInv16).StoreUnsafe(ref dRef, 8 * d); (o4 * vInv16).StoreUnsafe(ref dRef, 9 * d);
        (e5 * vInv16).StoreUnsafe(ref dRef, 10 * d); (o5 * vInv16).StoreUnsafe(ref dRef, 11 * d);
        (e6 * vInv16).StoreUnsafe(ref dRef, 12 * d); (o6 * vInv16).StoreUnsafe(ref dRef, 13 * d);
        (e7 * vInv16).StoreUnsafe(ref dRef, 14 * d); (o7 * vInv16).StoreUnsafe(ref dRef, 15 * d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct4RegsVector128(
        ref Vector128<float> m0, ref Vector128<float> m1, ref Vector128<float> m2, ref Vector128<float> m3)
    {
        Vector128<float> vSqrt2 = Vector128.Create(1.41421356237f);
        Vector128<float> a0 = m0 + m3, a1 = m1 + m2;
        Vector128<float> b0 = (m0 - m3) * Vector128.Create(JxlVarDctFastDct.Wc4_0);
        Vector128<float> b1 = (m1 - m2) * Vector128.Create(JxlVarDctFastDct.Wc4_1);
        Vector128<float> o0 = b0 + b1, o1 = b0 - b1;
        m0 = a0 + a1;
        m1 = (o0 * vSqrt2) + o1;
        m2 = a0 - a1;
        m3 = o1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct8RegsVector128(
        ref Vector128<float> m0, ref Vector128<float> m1, ref Vector128<float> m2, ref Vector128<float> m3,
        ref Vector128<float> m4, ref Vector128<float> m5, ref Vector128<float> m6, ref Vector128<float> m7)
    {
        Vector128<float> e0 = m0 + m7, e1 = m1 + m6, e2 = m2 + m5, e3 = m3 + m4;
        Vector128<float> o0 = (m0 - m7) * Vector128.Create(JxlVarDctFastDct.Wc8_0);
        Vector128<float> o1 = (m1 - m6) * Vector128.Create(JxlVarDctFastDct.Wc8_1);
        Vector128<float> o2 = (m2 - m5) * Vector128.Create(JxlVarDctFastDct.Wc8_2);
        Vector128<float> o3 = (m3 - m4) * Vector128.Create(JxlVarDctFastDct.Wc8_3);
        Dct4RegsVector128(ref e0, ref e1, ref e2, ref e3);
        Dct4RegsVector128(ref o0, ref o1, ref o2, ref o3);
        o0 = (o0 * Vector128.Create(1.41421356237f)) + o1;
        o1 += o2; o2 += o3;
        m0 = e0; m1 = o0; m2 = e1; m3 = o1; m4 = e2; m5 = o2; m6 = e3; m7 = o3;
    }
}
