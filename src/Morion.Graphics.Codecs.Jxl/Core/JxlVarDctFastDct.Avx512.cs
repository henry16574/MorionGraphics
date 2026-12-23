using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlVarDctFastDct
{
    /// <summary>
    /// AVX-512F 16-wide 單次完成 16×16 縮放 IDCT 所有 16 欄（取代兩次 AVX2 8-wide）。
    /// 注意：不可於 partial 檔靜態欄位讀取另一檔之靜態欄位（避免型別初始化順序為 0）。
    /// </summary>
    internal static void Idct16ColumnsAvx512(ReadOnlySpan<float> work, int workStride, Span<float> dst, int dstStride)
    {
        ref float wRef = ref MemoryMarshal.GetReference(work);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ws = (nuint)workStride;
        nuint ds = (nuint)dstStride;

        Vector512<float> e0 = Vector512.LoadUnsafe(ref wRef, 0 * ws), o0 = Vector512.LoadUnsafe(ref wRef, 1 * ws);
        Vector512<float> e1 = Vector512.LoadUnsafe(ref wRef, 2 * ws), o1 = Vector512.LoadUnsafe(ref wRef, 3 * ws);
        Vector512<float> e2 = Vector512.LoadUnsafe(ref wRef, 4 * ws), o2 = Vector512.LoadUnsafe(ref wRef, 5 * ws);
        Vector512<float> e3 = Vector512.LoadUnsafe(ref wRef, 6 * ws), o3 = Vector512.LoadUnsafe(ref wRef, 7 * ws);
        Vector512<float> e4 = Vector512.LoadUnsafe(ref wRef, 8 * ws), o4 = Vector512.LoadUnsafe(ref wRef, 9 * ws);
        Vector512<float> e5 = Vector512.LoadUnsafe(ref wRef, 10 * ws), o5 = Vector512.LoadUnsafe(ref wRef, 11 * ws);
        Vector512<float> e6 = Vector512.LoadUnsafe(ref wRef, 12 * ws), o6 = Vector512.LoadUnsafe(ref wRef, 13 * ws);
        Vector512<float> e7 = Vector512.LoadUnsafe(ref wRef, 14 * ws), o7 = Vector512.LoadUnsafe(ref wRef, 15 * ws);

        Vector512<float> vSqrt2 = Vector512.Create(Sqrt2);
        Vector512<float> vWc4_0 = Vector512.Create(Wc4_0), vWc4_1 = Vector512.Create(Wc4_1);
        Vector512<float> vWc8_0 = Vector512.Create(Wc8_0), vWc8_1 = Vector512.Create(Wc8_1);
        Vector512<float> vWc8_2 = Vector512.Create(Wc8_2), vWc8_3 = Vector512.Create(Wc8_3);

        Idct8RegsAvx512(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7, vSqrt2, vWc4_0, vWc4_1, vWc8_0, vWc8_1, vWc8_2, vWc8_3);
        o7 += o6; o6 += o5; o5 += o4; o4 += o3; o3 += o2; o2 += o1; o1 += o0;
        o0 *= vSqrt2;
        Idct8RegsAvx512(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7, vSqrt2, vWc4_0, vWc4_1, vWc8_0, vWc8_1, vWc8_2, vWc8_3);

        float[] wc = WcMult16;
        Vector512<float> m;
        m = Vector512.Create(wc[0]); Avx512F.FusedMultiplyAdd(m, o0, e0).StoreUnsafe(ref dRef, 0 * ds); Avx512F.FusedMultiplyAddNegated(m, o0, e0).StoreUnsafe(ref dRef, 15 * ds);
        m = Vector512.Create(wc[1]); Avx512F.FusedMultiplyAdd(m, o1, e1).StoreUnsafe(ref dRef, 1 * ds); Avx512F.FusedMultiplyAddNegated(m, o1, e1).StoreUnsafe(ref dRef, 14 * ds);
        m = Vector512.Create(wc[2]); Avx512F.FusedMultiplyAdd(m, o2, e2).StoreUnsafe(ref dRef, 2 * ds); Avx512F.FusedMultiplyAddNegated(m, o2, e2).StoreUnsafe(ref dRef, 13 * ds);
        m = Vector512.Create(wc[3]); Avx512F.FusedMultiplyAdd(m, o3, e3).StoreUnsafe(ref dRef, 3 * ds); Avx512F.FusedMultiplyAddNegated(m, o3, e3).StoreUnsafe(ref dRef, 12 * ds);
        m = Vector512.Create(wc[4]); Avx512F.FusedMultiplyAdd(m, o4, e4).StoreUnsafe(ref dRef, 4 * ds); Avx512F.FusedMultiplyAddNegated(m, o4, e4).StoreUnsafe(ref dRef, 11 * ds);
        m = Vector512.Create(wc[5]); Avx512F.FusedMultiplyAdd(m, o5, e5).StoreUnsafe(ref dRef, 5 * ds); Avx512F.FusedMultiplyAddNegated(m, o5, e5).StoreUnsafe(ref dRef, 10 * ds);
        m = Vector512.Create(wc[6]); Avx512F.FusedMultiplyAdd(m, o6, e6).StoreUnsafe(ref dRef, 6 * ds); Avx512F.FusedMultiplyAddNegated(m, o6, e6).StoreUnsafe(ref dRef, 9 * ds);
        m = Vector512.Create(wc[7]); Avx512F.FusedMultiplyAdd(m, o7, e7).StoreUnsafe(ref dRef, 7 * ds); Avx512F.FusedMultiplyAddNegated(m, o7, e7).StoreUnsafe(ref dRef, 8 * ds);
    }

    /// <summary>AVX-512F / AVX2 8-column 8-row IDCT pass (8 rows × 8 cols → dst).</summary>
    private static void Idct8ColumnsAvx(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        ref float sRef = ref MemoryMarshal.GetReference(src);
        nuint ss = (nuint)srcStride;
        Vector256<float> r0 = Vector256.LoadUnsafe(ref sRef, 0 * ss);
        Vector256<float> r1 = Vector256.LoadUnsafe(ref sRef, 1 * ss);
        Vector256<float> r2 = Vector256.LoadUnsafe(ref sRef, 2 * ss);
        Vector256<float> r3 = Vector256.LoadUnsafe(ref sRef, 3 * ss);
        Vector256<float> r4 = Vector256.LoadUnsafe(ref sRef, 4 * ss);
        Vector256<float> r5 = Vector256.LoadUnsafe(ref sRef, 5 * ss);
        Vector256<float> r6 = Vector256.LoadUnsafe(ref sRef, 6 * ss);
        Vector256<float> r7 = Vector256.LoadUnsafe(ref sRef, 7 * ss);
        Idct8RegsAvx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ds = (nuint)dstStride;
        r0.StoreUnsafe(ref dRef, 0 * ds); r1.StoreUnsafe(ref dRef, 1 * ds);
        r2.StoreUnsafe(ref dRef, 2 * ds); r3.StoreUnsafe(ref dRef, 3 * ds);
        r4.StoreUnsafe(ref dRef, 4 * ds); r5.StoreUnsafe(ref dRef, 5 * ds);
        r6.StoreUnsafe(ref dRef, 6 * ds); r7.StoreUnsafe(ref dRef, 7 * ds);
    }

    private static void Idct8ColumnsAvx512(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        ref float sRef = ref MemoryMarshal.GetReference(src);
        nuint ss = (nuint)srcStride;
        Vector512<float> r0 = Vector512.LoadUnsafe(ref sRef, 0 * ss);
        Vector512<float> r1 = Vector512.LoadUnsafe(ref sRef, 1 * ss);
        Vector512<float> r2 = Vector512.LoadUnsafe(ref sRef, 2 * ss);
        Vector512<float> r3 = Vector512.LoadUnsafe(ref sRef, 3 * ss);
        Vector512<float> r4 = Vector512.LoadUnsafe(ref sRef, 4 * ss);
        Vector512<float> r5 = Vector512.LoadUnsafe(ref sRef, 5 * ss);
        Vector512<float> r6 = Vector512.LoadUnsafe(ref sRef, 6 * ss);
        Vector512<float> r7 = Vector512.LoadUnsafe(ref sRef, 7 * ss);
        Idct8RegsAvx512(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7,
            Vector512.Create(Sqrt2), Vector512.Create(Wc4_0), Vector512.Create(Wc4_1),
            Vector512.Create(Wc8_0), Vector512.Create(Wc8_1), Vector512.Create(Wc8_2), Vector512.Create(Wc8_3));
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ds = (nuint)dstStride;
        r0.StoreUnsafe(ref dRef, 0 * ds); r1.StoreUnsafe(ref dRef, 1 * ds);
        r2.StoreUnsafe(ref dRef, 2 * ds); r3.StoreUnsafe(ref dRef, 3 * ds);
        r4.StoreUnsafe(ref dRef, 4 * ds); r5.StoreUnsafe(ref dRef, 5 * ds);
        r6.StoreUnsafe(ref dRef, 6 * ds); r7.StoreUnsafe(ref dRef, 7 * ds);
    }

    /// <summary>SIMD 32-element column IDCT over 16 columns (AVX-512F).</summary>
    private static void Idct32ColumnsAvx512(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        Span<float> even = stackalloc float[16 * 16];
        Span<float> odd = stackalloc float[16 * 16];
        ref float sRef = ref MemoryMarshal.GetReference(src);
        ref float eRef = ref MemoryMarshal.GetReference(even);
        ref float oRef = ref MemoryMarshal.GetReference(odd);
        nuint ss = (nuint)srcStride;

        for (int i = 0; i < 16; i++)
        {
            Vector512.LoadUnsafe(ref sRef, (nuint)(2 * i) * ss).StoreUnsafe(ref eRef, (nuint)(i * 16));
            Vector512.LoadUnsafe(ref sRef, (nuint)((2 * i) + 1) * ss).StoreUnsafe(ref oRef, (nuint)(i * 16));
        }

        Idct16ColumnsAvx512(even, 16, even, 16);

        for (int i = 15; i > 0; i--)
        {
            Vector512<float> v = Vector512.LoadUnsafe(ref oRef, (nuint)(i * 16)) + Vector512.LoadUnsafe(ref oRef, (nuint)((i - 1) * 16));
            v.StoreUnsafe(ref oRef, (nuint)(i * 16));
        }
        (Vector512.LoadUnsafe(ref oRef, 0) * Vector512.Create(Sqrt2)).StoreUnsafe(ref oRef, 0);

        Idct16ColumnsAvx512(odd, 16, odd, 16);

        float[] wc = WcMult[32];
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ds = (nuint)dstStride;
        for (int i = 0; i < 16; i++)
        {
            Vector512<float> ev = Vector512.LoadUnsafe(ref eRef, (nuint)(i * 16));
            Vector512<float> od = Vector512.LoadUnsafe(ref oRef, (nuint)(i * 16));
            Vector512<float> m = Vector512.Create(wc[i]);
            Avx512F.FusedMultiplyAdd(m, od, ev).StoreUnsafe(ref dRef, (nuint)i * ds);
            Avx512F.FusedMultiplyAddNegated(m, od, ev).StoreUnsafe(ref dRef, (nuint)(31 - i) * ds);
        }
    }

    /// <summary>SIMD 32-element column IDCT over 8 columns (AVX2+FMA).</summary>
    private static void Idct32ColumnsAvx(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        Span<float> even = stackalloc float[16 * 8];
        Span<float> odd = stackalloc float[16 * 8];
        ref float sRef = ref MemoryMarshal.GetReference(src);
        ref float eRef = ref MemoryMarshal.GetReference(even);
        ref float oRef = ref MemoryMarshal.GetReference(odd);
        nuint ss = (nuint)srcStride;

        for (int i = 0; i < 16; i++)
        {
            Vector256.LoadUnsafe(ref sRef, (nuint)(2 * i) * ss).StoreUnsafe(ref eRef, (nuint)(i * 8));
            Vector256.LoadUnsafe(ref sRef, (nuint)((2 * i) + 1) * ss).StoreUnsafe(ref oRef, (nuint)(i * 8));
        }

        Idct16ColumnsAvx(even, 8, even, 8);

        for (int i = 15; i > 0; i--)
        {
            Vector256<float> v = Vector256.LoadUnsafe(ref oRef, (nuint)(i * 8)) + Vector256.LoadUnsafe(ref oRef, (nuint)((i - 1) * 8));
            v.StoreUnsafe(ref oRef, (nuint)(i * 8));
        }
        (Vector256.LoadUnsafe(ref oRef, 0) * Vector256.Create(Sqrt2)).StoreUnsafe(ref oRef, 0);

        Idct16ColumnsAvx(odd, 8, odd, 8);

        float[] wc = WcMult[32];
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ds = (nuint)dstStride;
        for (int i = 0; i < 16; i++)
        {
            Vector256<float> ev = Vector256.LoadUnsafe(ref eRef, (nuint)(i * 8));
            Vector256<float> od = Vector256.LoadUnsafe(ref oRef, (nuint)(i * 8));
            Vector256<float> m = Vector256.Create(wc[i]);
            Fma.MultiplyAdd(m, od, ev).StoreUnsafe(ref dRef, (nuint)i * ds);
            Fma.MultiplyAddNegated(m, od, ev).StoreUnsafe(ref dRef, (nuint)(31 - i) * ds);
        }
    }

    private static void TransposeRectAvx(ReadOnlySpan<float> src, int srcRows, int srcCols, Span<float> dst)
    {
        ref float sRef = ref MemoryMarshal.GetReference(src);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        for (int by = 0; by < srcRows; by += 8)
        {
            for (int bx = 0; bx < srcCols; bx += 8)
            {
                ref float s = ref Unsafe.Add(ref sRef, (by * srcCols) + bx);
                Vector256<float> r0 = Vector256.LoadUnsafe(ref s, (nuint)(0 * srcCols));
                Vector256<float> r1 = Vector256.LoadUnsafe(ref s, (nuint)(1 * srcCols));
                Vector256<float> r2 = Vector256.LoadUnsafe(ref s, (nuint)(2 * srcCols));
                Vector256<float> r3 = Vector256.LoadUnsafe(ref s, (nuint)(3 * srcCols));
                Vector256<float> r4 = Vector256.LoadUnsafe(ref s, (nuint)(4 * srcCols));
                Vector256<float> r5 = Vector256.LoadUnsafe(ref s, (nuint)(5 * srcCols));
                Vector256<float> r6 = Vector256.LoadUnsafe(ref s, (nuint)(6 * srcCols));
                Vector256<float> r7 = Vector256.LoadUnsafe(ref s, (nuint)(7 * srcCols));
                Transpose8x8Avx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
                ref float d = ref Unsafe.Add(ref dRef, (bx * srcRows) + by);
                r0.StoreUnsafe(ref d, (nuint)(0 * srcRows));
                r1.StoreUnsafe(ref d, (nuint)(1 * srcRows));
                r2.StoreUnsafe(ref d, (nuint)(2 * srcRows));
                r3.StoreUnsafe(ref d, (nuint)(3 * srcRows));
                r4.StoreUnsafe(ref d, (nuint)(4 * srcRows));
                r5.StoreUnsafe(ref d, (nuint)(5 * srcRows));
                r6.StoreUnsafe(ref d, (nuint)(6 * srcRows));
                r7.StoreUnsafe(ref d, (nuint)(7 * srcRows));
            }
        }
    }

    private static void ComputeScaledIdct8x16Simd(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        // rows=8 < cols=16: row-major 8x16 input. First 1D-IDCT length 16 along rows, then length 8 along cols.
        Span<float> workT = stackalloc float[128]; // 16x8
        Span<float> work = stackalloc float[128];  // 8x16
        TransposeRectAvx(src, 8, 16, workT);
        Idct16ColumnsAvx(workT, 8, workT, 8);
        TransposeRectAvx(workT, 16, 8, work);
        if (Avx512F.IsSupported)
        {
            Idct8ColumnsAvx512(work, 16, dst, dstStride);
        }
        else
        {
            Idct8ColumnsAvx(work, 16, dst, dstStride);
            Idct8ColumnsAvx(work[8..], 16, dst[8..], dstStride);
        }
    }

    private static void ComputeScaledIdct16x8Simd(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        // rows=16 >= cols=8: transposed 8x16 input. First 1D-IDCT length 8 along rows (columns of 8x16), then length 16 along cols.
        Span<float> work = stackalloc float[128]; // 16x8
        if (Avx512F.IsSupported)
        {
            Idct8ColumnsAvx512(src, 16, work, 16);
        }
        else
        {
            Idct8ColumnsAvx(src, 16, work, 16);
            Idct8ColumnsAvx(src[8..], 16, work[8..], 16);
        }
        Span<float> workT = stackalloc float[128]; // 16x8
        TransposeRectAvx(work, 8, 16, workT);
        Idct16ColumnsAvx(workT, 8, dst, dstStride);
    }

    private static void ComputeScaledIdct32x32Simd(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        // rows=32, cols=32: transposed 32x32 input.
        Span<float> work = stackalloc float[1024];
        Span<float> workT = stackalloc float[1024];
        if (Avx512F.IsSupported)
        {
            Idct32ColumnsAvx512(src, 32, work, 32);
            Idct32ColumnsAvx512(src[16..], 32, work[16..], 32);
            TransposeRectAvx(work, 32, 32, workT);
            Idct32ColumnsAvx512(workT, 32, dst, dstStride);
            Idct32ColumnsAvx512(workT[16..], 32, dst[16..], dstStride);
        }
        else
        {
            for (int c = 0; c < 32; c += 8) Idct32ColumnsAvx(src[c..], 32, work[c..], 32);
            TransposeRectAvx(work, 32, 32, workT);
            for (int c = 0; c < 32; c += 8) Idct32ColumnsAvx(workT[c..], 32, dst[c..], dstStride);
        }
    }

    private static void ComputeScaledIdct16x32Simd(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        // rows=16 < cols=32: row-major 16x32 input. First 1D-IDCT length 32 along rows, then length 16 along cols.
        Span<float> workT = stackalloc float[512]; // 32x16
        Span<float> work = stackalloc float[512];  // 16x32
        TransposeRectAvx(src, 16, 32, workT);
        if (Avx512F.IsSupported)
        {
            Idct32ColumnsAvx512(workT, 16, workT, 16);
            TransposeRectAvx(workT, 32, 16, work);
            Idct16ColumnsAvx512(work, 32, dst, dstStride);
            Idct16ColumnsAvx512(work[16..], 32, dst[16..], dstStride);
        }
        else
        {
            Idct32ColumnsAvx(workT, 16, workT, 16);
            Idct32ColumnsAvx(workT[8..], 16, workT[8..], 16);
            TransposeRectAvx(workT, 32, 16, work);
            for (int c = 0; c < 32; c += 8) Idct16ColumnsAvx(work[c..], 32, dst[c..], dstStride);
        }
    }

    private static void ComputeScaledIdct32x16Simd(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        // rows=32 >= cols=16: transposed 16x32 input. First 1D-IDCT length 16 along rows (columns of 16x32), then length 32 along cols.
        Span<float> work = stackalloc float[512];  // 16x32
        Span<float> workT = stackalloc float[512]; // 32x16
        if (Avx512F.IsSupported)
        {
            Idct16ColumnsAvx512(src, 32, work, 32);
            Idct16ColumnsAvx512(src[16..], 32, work[16..], 32);
            TransposeRectAvx(work, 16, 32, workT);
            Idct32ColumnsAvx512(workT, 16, dst, dstStride);
        }
        else
        {
            for (int c = 0; c < 32; c += 8) Idct16ColumnsAvx(src[c..], 32, work[c..], 32);
            TransposeRectAvx(work, 16, 32, workT);
            Idct32ColumnsAvx(workT, 16, dst, dstStride);
            Idct32ColumnsAvx(workT[8..], 16, dst[8..], dstStride);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct8RegsAvx512(
        ref Vector512<float> s0, ref Vector512<float> s1, ref Vector512<float> s2, ref Vector512<float> s3,
        ref Vector512<float> s4, ref Vector512<float> s5, ref Vector512<float> s6, ref Vector512<float> s7,
        Vector512<float> vSqrt2, Vector512<float> vWc4_0, Vector512<float> vWc4_1,
        Vector512<float> vWc8_0, Vector512<float> vWc8_1, Vector512<float> vWc8_2, Vector512<float> vWc8_3)
    {
        Vector512<float> e0 = s0 + s4;
        Vector512<float> e1 = s0 - s4;
        Vector512<float> e3 = s6 + s2;
        Vector512<float> e2 = s2 * vSqrt2;
        Vector512<float> es23 = e2 + e3;
        Vector512<float> ed23 = e2 - e3;
        Vector512<float> ev0 = Avx512F.FusedMultiplyAdd(vWc4_0, es23, e0);
        Vector512<float> ev1 = Avx512F.FusedMultiplyAdd(vWc4_1, ed23, e1);
        Vector512<float> ev2 = Avx512F.FusedMultiplyAddNegated(vWc4_1, ed23, e1);
        Vector512<float> ev3 = Avx512F.FusedMultiplyAddNegated(vWc4_0, es23, e0);

        Vector512<float> o3 = s7 + s5;
        Vector512<float> o2 = s5 + s3;
        Vector512<float> o1 = s3 + s1;
        Vector512<float> o0 = s1 * vSqrt2;
        Vector512<float> oe0 = o0 + o2;
        Vector512<float> oe1 = o0 - o2;
        Vector512<float> oo3 = o3 + o1;
        Vector512<float> oo2 = o1 * vSqrt2;
        Vector512<float> os23 = oo2 + oo3;
        Vector512<float> od23 = oo2 - oo3;
        Vector512<float> od0 = Avx512F.FusedMultiplyAdd(vWc4_0, os23, oe0);
        Vector512<float> od1 = Avx512F.FusedMultiplyAdd(vWc4_1, od23, oe1);
        Vector512<float> od2 = Avx512F.FusedMultiplyAddNegated(vWc4_1, od23, oe1);
        Vector512<float> od3 = Avx512F.FusedMultiplyAddNegated(vWc4_0, os23, oe0);

        s0 = Avx512F.FusedMultiplyAdd(vWc8_0, od0, ev0);
        s7 = Avx512F.FusedMultiplyAddNegated(vWc8_0, od0, ev0);
        s1 = Avx512F.FusedMultiplyAdd(vWc8_1, od1, ev1);
        s6 = Avx512F.FusedMultiplyAddNegated(vWc8_1, od1, ev1);
        s2 = Avx512F.FusedMultiplyAdd(vWc8_2, od2, ev2);
        s5 = Avx512F.FusedMultiplyAddNegated(vWc8_2, od2, ev2);
        s3 = Avx512F.FusedMultiplyAdd(vWc8_3, od3, ev3);
        s4 = Avx512F.FusedMultiplyAddNegated(vWc8_3, od3, ev3);
    }
}
