using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlVarDctFastDct
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4F32V128(
        ref Vector128<float> r0, ref Vector128<float> r1, ref Vector128<float> r2, ref Vector128<float> r3)
    {
        if (Sse.IsSupported)
        {
            Vector128<float> t0 = Sse.UnpackLow(r0, r1);
            Vector128<float> t1 = Sse.UnpackHigh(r0, r1);
            Vector128<float> t2 = Sse.UnpackLow(r2, r3);
            Vector128<float> t3 = Sse.UnpackHigh(r2, r3);
            r0 = Sse.Shuffle(t0, t2, 0x44);
            r1 = Sse.Shuffle(t0, t2, 0xEE);
            r2 = Sse.Shuffle(t1, t3, 0x44);
            r3 = Sse.Shuffle(t1, t3, 0xEE);
            return;
        }
        Vector128<float> c0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        Vector128<float> c1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        Vector128<float> c2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        Vector128<float> c3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = c0; r1 = c1; r2 = c2; r3 = c3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose8x8Vector128(
        ref Vector128<float> l0, ref Vector128<float> l1, ref Vector128<float> l2, ref Vector128<float> l3,
        ref Vector128<float> l4, ref Vector128<float> l5, ref Vector128<float> l6, ref Vector128<float> l7,
        ref Vector128<float> h0, ref Vector128<float> h1, ref Vector128<float> h2, ref Vector128<float> h3,
        ref Vector128<float> h4, ref Vector128<float> h5, ref Vector128<float> h6, ref Vector128<float> h7)
    {
        Transpose4x4F32V128(ref l0, ref l1, ref l2, ref l3);
        Transpose4x4F32V128(ref h4, ref h5, ref h6, ref h7);
        Transpose4x4F32V128(ref h0, ref h1, ref h2, ref h3);
        Transpose4x4F32V128(ref l4, ref l5, ref l6, ref l7);
        (h0, l4) = (l4, h0);
        (h1, l5) = (l5, h1);
        (h2, l6) = (l6, h2);
        (h3, l7) = (l7, h3);
    }

    internal static void Transpose16x16InPlaceVector128(Span<float> m)
    {
        ref float r = ref MemoryMarshal.GetReference(m);
        for (int bi = 0; bi < 16; bi += 4)
        {
            ref float d = ref Unsafe.Add(ref r, (bi * 16) + bi);
            Vector128<float> a0 = Vector128.LoadUnsafe(ref d, 0), a1 = Vector128.LoadUnsafe(ref d, 16);
            Vector128<float> a2 = Vector128.LoadUnsafe(ref d, 32), a3 = Vector128.LoadUnsafe(ref d, 48);
            Transpose4x4F32V128(ref a0, ref a1, ref a2, ref a3);
            a0.StoreUnsafe(ref d, 0); a1.StoreUnsafe(ref d, 16);
            a2.StoreUnsafe(ref d, 32); a3.StoreUnsafe(ref d, 48);

            for (int bj = bi + 4; bj < 16; bj += 4)
            {
                ref float tr = ref Unsafe.Add(ref r, (bi * 16) + bj);
                ref float bl = ref Unsafe.Add(ref r, (bj * 16) + bi);
                Vector128<float> t0 = Vector128.LoadUnsafe(ref tr, 0), t1 = Vector128.LoadUnsafe(ref tr, 16);
                Vector128<float> t2 = Vector128.LoadUnsafe(ref tr, 32), t3 = Vector128.LoadUnsafe(ref tr, 48);
                Vector128<float> b0 = Vector128.LoadUnsafe(ref bl, 0), b1 = Vector128.LoadUnsafe(ref bl, 16);
                Vector128<float> b2 = Vector128.LoadUnsafe(ref bl, 32), b3 = Vector128.LoadUnsafe(ref bl, 48);
                Transpose4x4F32V128(ref t0, ref t1, ref t2, ref t3);
                Transpose4x4F32V128(ref b0, ref b1, ref b2, ref b3);
                t0.StoreUnsafe(ref bl, 0); t1.StoreUnsafe(ref bl, 16);
                t2.StoreUnsafe(ref bl, 32); t3.StoreUnsafe(ref bl, 48);
                b0.StoreUnsafe(ref tr, 0); b1.StoreUnsafe(ref tr, 16);
                b2.StoreUnsafe(ref tr, 32); b3.StoreUnsafe(ref tr, 48);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct8RegsVector128(
        ref Vector128<float> s0, ref Vector128<float> s1, ref Vector128<float> s2, ref Vector128<float> s3,
        ref Vector128<float> s4, ref Vector128<float> s5, ref Vector128<float> s6, ref Vector128<float> s7)
    {
        Vector128<float> vSqrt2 = Vector128.Create(Sqrt2);
        Vector128<float> vWc4_0 = Vector128.Create(Wc4_0);
        Vector128<float> vWc4_1 = Vector128.Create(Wc4_1);
        Vector128<float> vWc8_0 = Vector128.Create(Wc8_0);
        Vector128<float> vWc8_1 = Vector128.Create(Wc8_1);
        Vector128<float> vWc8_2 = Vector128.Create(Wc8_2);
        Vector128<float> vWc8_3 = Vector128.Create(Wc8_3);

        Vector128<float> e0 = s0 + s4, e1 = s0 - s4, e3 = s6 + s2, e2 = s2 * vSqrt2;
        Vector128<float> es23 = e2 + e3, ed23 = e2 - e3;
        Vector128<float> ev0 = e0 + (vWc4_0 * es23), ev3 = e0 - (vWc4_0 * es23);
        Vector128<float> ev1 = e1 + (vWc4_1 * ed23), ev2 = e1 - (vWc4_1 * ed23);

        Vector128<float> o3 = s7 + s5, o2 = s5 + s3, o1 = s3 + s1, o0 = s1 * vSqrt2;
        Vector128<float> oe0 = o0 + o2, oe1 = o0 - o2, oo3 = o3 + o1, oo2 = o1 * vSqrt2;
        Vector128<float> os23 = oo2 + oo3, od23 = oo2 - oo3;
        Vector128<float> od0 = oe0 + (vWc4_0 * os23), od3 = oe0 - (vWc4_0 * os23);
        Vector128<float> od1 = oe1 + (vWc4_1 * od23), od2 = oe1 - (vWc4_1 * od23);

        s0 = ev0 + (vWc8_0 * od0); s7 = ev0 - (vWc8_0 * od0);
        s1 = ev1 + (vWc8_1 * od1); s6 = ev1 - (vWc8_1 * od1);
        s2 = ev2 + (vWc8_2 * od2); s5 = ev2 - (vWc8_2 * od2);
        s3 = ev3 + (vWc8_3 * od3); s4 = ev3 - (vWc8_3 * od3);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void ComputeScaledIdct8x8Vector128(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        if (src.Length < 64 || dstStride < 8 || (long)dst.Length < (7L * dstStride) + 8)
            throw new ArgumentException("Destination or source span too small for 8x8 IDCT.", nameof(dst));

        ref float s = ref MemoryMarshal.GetReference(src);
        Vector128<float> l0 = Vector128.LoadUnsafe(ref s, 0), h0 = Vector128.LoadUnsafe(ref s, 4);
        Vector128<float> l1 = Vector128.LoadUnsafe(ref s, 8), h1 = Vector128.LoadUnsafe(ref s, 12);
        Vector128<float> l2 = Vector128.LoadUnsafe(ref s, 16), h2 = Vector128.LoadUnsafe(ref s, 20);
        Vector128<float> l3 = Vector128.LoadUnsafe(ref s, 24), h3 = Vector128.LoadUnsafe(ref s, 28);
        Vector128<float> l4 = Vector128.LoadUnsafe(ref s, 32), h4 = Vector128.LoadUnsafe(ref s, 36);
        Vector128<float> l5 = Vector128.LoadUnsafe(ref s, 40), h5 = Vector128.LoadUnsafe(ref s, 44);
        Vector128<float> l6 = Vector128.LoadUnsafe(ref s, 48), h6 = Vector128.LoadUnsafe(ref s, 52);
        Vector128<float> l7 = Vector128.LoadUnsafe(ref s, 56), h7 = Vector128.LoadUnsafe(ref s, 60);

        Idct8RegsVector128(ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7);
        Idct8RegsVector128(ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
        Transpose8x8Vector128(
            ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7,
            ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
        Idct8RegsVector128(ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7);
        Idct8RegsVector128(ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);

        ref float d = ref MemoryMarshal.GetReference(dst);
        nuint ds = (nuint)dstStride;
        l0.StoreUnsafe(ref d, 0 * ds); h0.StoreUnsafe(ref d, (0 * ds) + 4);
        l1.StoreUnsafe(ref d, 1 * ds); h1.StoreUnsafe(ref d, (1 * ds) + 4);
        l2.StoreUnsafe(ref d, 2 * ds); h2.StoreUnsafe(ref d, (2 * ds) + 4);
        l3.StoreUnsafe(ref d, 3 * ds); h3.StoreUnsafe(ref d, (3 * ds) + 4);
        l4.StoreUnsafe(ref d, 4 * ds); h4.StoreUnsafe(ref d, (4 * ds) + 4);
        l5.StoreUnsafe(ref d, 5 * ds); h5.StoreUnsafe(ref d, (5 * ds) + 4);
        l6.StoreUnsafe(ref d, 6 * ds); h6.StoreUnsafe(ref d, (6 * ds) + 4);
        l7.StoreUnsafe(ref d, 7 * ds); h7.StoreUnsafe(ref d, (7 * ds) + 4);
    }

    private static void Idct16ColumnsVector128(ReadOnlySpan<float> work, int workStride, Span<float> dst, int dstStride)
    {
        ref float w = ref MemoryMarshal.GetReference(work);
        ref float d = ref MemoryMarshal.GetReference(dst);
        nuint ws = (nuint)workStride, ds = (nuint)dstStride;

        Vector128<float> e0 = Vector128.LoadUnsafe(ref w, 0 * ws), o0 = Vector128.LoadUnsafe(ref w, 1 * ws);
        Vector128<float> e1 = Vector128.LoadUnsafe(ref w, 2 * ws), o1 = Vector128.LoadUnsafe(ref w, 3 * ws);
        Vector128<float> e2 = Vector128.LoadUnsafe(ref w, 4 * ws), o2 = Vector128.LoadUnsafe(ref w, 5 * ws);
        Vector128<float> e3 = Vector128.LoadUnsafe(ref w, 6 * ws), o3 = Vector128.LoadUnsafe(ref w, 7 * ws);
        Vector128<float> e4 = Vector128.LoadUnsafe(ref w, 8 * ws), o4 = Vector128.LoadUnsafe(ref w, 9 * ws);
        Vector128<float> e5 = Vector128.LoadUnsafe(ref w, 10 * ws), o5 = Vector128.LoadUnsafe(ref w, 11 * ws);
        Vector128<float> e6 = Vector128.LoadUnsafe(ref w, 12 * ws), o6 = Vector128.LoadUnsafe(ref w, 13 * ws);
        Vector128<float> e7 = Vector128.LoadUnsafe(ref w, 14 * ws), o7 = Vector128.LoadUnsafe(ref w, 15 * ws);

        Idct8RegsVector128(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7);
        o7 += o6; o6 += o5; o5 += o4; o4 += o3; o3 += o2; o2 += o1; o1 += o0;
        o0 *= Vector128.Create(Sqrt2);
        Idct8RegsVector128(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7);

        float[] wc = WcMult16;
        Vector128<float> m;
        m = Vector128.Create(wc[0]); (e0 + (m * o0)).StoreUnsafe(ref d, 0 * ds); (e0 - (m * o0)).StoreUnsafe(ref d, 15 * ds);
        m = Vector128.Create(wc[1]); (e1 + (m * o1)).StoreUnsafe(ref d, 1 * ds); (e1 - (m * o1)).StoreUnsafe(ref d, 14 * ds);
        m = Vector128.Create(wc[2]); (e2 + (m * o2)).StoreUnsafe(ref d, 2 * ds); (e2 - (m * o2)).StoreUnsafe(ref d, 13 * ds);
        m = Vector128.Create(wc[3]); (e3 + (m * o3)).StoreUnsafe(ref d, 3 * ds); (e3 - (m * o3)).StoreUnsafe(ref d, 12 * ds);
        m = Vector128.Create(wc[4]); (e4 + (m * o4)).StoreUnsafe(ref d, 4 * ds); (e4 - (m * o4)).StoreUnsafe(ref d, 11 * ds);
        m = Vector128.Create(wc[5]); (e5 + (m * o5)).StoreUnsafe(ref d, 5 * ds); (e5 - (m * o5)).StoreUnsafe(ref d, 10 * ds);
        m = Vector128.Create(wc[6]); (e6 + (m * o6)).StoreUnsafe(ref d, 6 * ds); (e6 - (m * o6)).StoreUnsafe(ref d, 9 * ds);
        m = Vector128.Create(wc[7]); (e7 + (m * o7)).StoreUnsafe(ref d, 7 * ds); (e7 - (m * o7)).StoreUnsafe(ref d, 8 * ds);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void ComputeScaledIdct16x16Vector128(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        if (src.Length < 256 || dstStride < 16 || (long)dst.Length < (15L * dstStride) + 16)
            throw new ArgumentException("Destination or source span too small for 16x16 IDCT.", nameof(dst));

        Span<float> work = stackalloc float[256];
        Idct16ColumnsVector128(src, 16, work, 16);
        Idct16ColumnsVector128(src[4..], 16, work[4..], 16);
        Idct16ColumnsVector128(src[8..], 16, work[8..], 16);
        Idct16ColumnsVector128(src[12..], 16, work[12..], 16);
        Transpose16x16InPlaceVector128(work);
        Idct16ColumnsVector128(work, 16, dst, dstStride);
        Idct16ColumnsVector128(work[4..], 16, dst[4..], dstStride);
        Idct16ColumnsVector128(work[8..], 16, dst[8..], dstStride);
        Idct16ColumnsVector128(work[12..], 16, dst[12..], dstStride);
    }
}
