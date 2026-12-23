using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcTransformAndQuant
{
    /// <summary>
    /// 4×4 整數 DST-VII 逆轉換 SIMD（SSE4.1 / ARM64 AdvSimd；100% 位元級一致於 ITU-T H.265 §8.6.4.2）。
    /// </summary>
    internal static void InverseDst4x4Fast(ReadOnlySpan<int> src, Span<int> dst, int bd)
    {
        if (Sse41.IsSupported)
        {
            int shift2 = 20 - bd;
            int add2 = 1 << (shift2 - 1);
            ref int sRef = ref MemoryMarshal.GetReference(src);
            ref int dRef = ref MemoryMarshal.GetReference(dst);

            Vector128<int> s0 = Vector128.LoadUnsafe(ref sRef, 0);
            Vector128<int> s1 = Vector128.LoadUnsafe(ref sRef, 4);
            Vector128<int> s2 = Vector128.LoadUnsafe(ref sRef, 8);
            Vector128<int> s3 = Vector128.LoadUnsafe(ref sRef, 12);

            Dst4StepSse(s0, s1, s2, s3, 7, 64, true, out Vector128<int> t0, out Vector128<int> t1, out Vector128<int> t2, out Vector128<int> t3);
            Transpose4x4Sse(ref t0, ref t1, ref t2, ref t3);
            Dst4StepSse(t0, t1, t2, t3, shift2, add2, false, out Vector128<int> r0, out Vector128<int> r1, out Vector128<int> r2, out Vector128<int> r3);
            Transpose4x4Sse(ref r0, ref r1, ref r2, ref r3);

            r0.StoreUnsafe(ref dRef, 0);
            r1.StoreUnsafe(ref dRef, 4);
            r2.StoreUnsafe(ref dRef, 8);
            r3.StoreUnsafe(ref dRef, 12);
            return;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            int shift2 = 20 - bd;
            int add2 = 1 << (shift2 - 1);
            ref int sRef = ref MemoryMarshal.GetReference(src);
            ref int dRef = ref MemoryMarshal.GetReference(dst);

            Vector128<int> s0 = Vector128.LoadUnsafe(ref sRef, 0);
            Vector128<int> s1 = Vector128.LoadUnsafe(ref sRef, 4);
            Vector128<int> s2 = Vector128.LoadUnsafe(ref sRef, 8);
            Vector128<int> s3 = Vector128.LoadUnsafe(ref sRef, 12);

            Dst4StepArm(s0, s1, s2, s3, 7, 64, true, out Vector128<int> t0, out Vector128<int> t1, out Vector128<int> t2, out Vector128<int> t3);
            Transpose4x4Arm(ref t0, ref t1, ref t2, ref t3);
            Dst4StepArm(t0, t1, t2, t3, shift2, add2, false, out Vector128<int> r0, out Vector128<int> r1, out Vector128<int> r2, out Vector128<int> r3);
            Transpose4x4Arm(ref r0, ref r1, ref r2, ref r3);

            r0.StoreUnsafe(ref dRef, 0);
            r1.StoreUnsafe(ref dRef, 4);
            r2.StoreUnsafe(ref dRef, 8);
            r3.StoreUnsafe(ref dRef, 12);
            return;
        }

        InverseDst4x4Scalar(src, dst, bd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dst4StepSse(
        Vector128<int> s0, Vector128<int> s1, Vector128<int> s2, Vector128<int> s3,
        int shift, int add, bool clamp16,
        out Vector128<int> d0, out Vector128<int> d1, out Vector128<int> d2, out Vector128<int> d3)
    {
        Vector128<int> c0 = s0 + s2;
        Vector128<int> c1 = s2 + s3;
        Vector128<int> c2 = s0 - s3;
        Vector128<int> c3 = Sse41.MultiplyLow(s1, Vector128.Create(74));
        Vector128<int> v29 = Vector128.Create(29);
        Vector128<int> v55 = Vector128.Create(55);
        Vector128<int> v74 = Vector128.Create(74);
        Vector128<int> vAdd = Vector128.Create(add);

        d0 = (Sse41.MultiplyLow(c0, v29) + Sse41.MultiplyLow(c1, v55) + c3 + vAdd) >> shift;
        d1 = (Sse41.MultiplyLow(c2, v55) - Sse41.MultiplyLow(c1, v29) + c3 + vAdd) >> shift;
        d2 = (Sse41.MultiplyLow(s0 - s2 + s3, v74) + vAdd) >> shift;
        d3 = (Sse41.MultiplyLow(c0, v55) + Sse41.MultiplyLow(c2, v29) - c3 + vAdd) >> shift;

        if (clamp16)
        {
            Vector128<int> vMin = Vector128.Create(-32768);
            Vector128<int> vMax = Vector128.Create(32767);
            d0 = Sse41.Min(vMax, Sse41.Max(vMin, d0));
            d1 = Sse41.Min(vMax, Sse41.Max(vMin, d1));
            d2 = Sse41.Min(vMax, Sse41.Max(vMin, d2));
            d3 = Sse41.Min(vMax, Sse41.Max(vMin, d3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dst4StepArm(
        Vector128<int> s0, Vector128<int> s1, Vector128<int> s2, Vector128<int> s3,
        int shift, int add, bool clamp16,
        out Vector128<int> d0, out Vector128<int> d1, out Vector128<int> d2, out Vector128<int> d3)
    {
        Vector128<int> c0 = s0 + s2;
        Vector128<int> c1 = s2 + s3;
        Vector128<int> c2 = s0 - s3;
        Vector128<int> c3 = AdvSimd.Multiply(s1, Vector128.Create(74));
        Vector128<int> v29 = Vector128.Create(29);
        Vector128<int> v55 = Vector128.Create(55);
        Vector128<int> v74 = Vector128.Create(74);
        Vector128<int> vAdd = Vector128.Create(add);

        d0 = (AdvSimd.Multiply(c0, v29) + AdvSimd.Multiply(c1, v55) + c3 + vAdd) >> shift;
        d1 = (AdvSimd.Multiply(c2, v55) - AdvSimd.Multiply(c1, v29) + c3 + vAdd) >> shift;
        d2 = (AdvSimd.Multiply(s0 - s2 + s3, v74) + vAdd) >> shift;
        d3 = (AdvSimd.Multiply(c0, v55) + AdvSimd.Multiply(c2, v29) - c3 + vAdd) >> shift;

        if (clamp16)
        {
            Vector128<int> vMin = Vector128.Create(-32768);
            Vector128<int> vMax = Vector128.Create(32767);
            d0 = Vector128.Min(vMax, Vector128.Max(vMin, d0));
            d1 = Vector128.Min(vMax, Vector128.Max(vMin, d1));
            d2 = Vector128.Min(vMax, Vector128.Max(vMin, d2));
            d3 = Vector128.Min(vMax, Vector128.Max(vMin, d3));
        }
    }

    /// <summary>
    /// 4×4 / 8×8 / 16×16 / 32×32 整數 DCT-II 逆轉換蝶形 + SIMD（AVX2 / SSE4.1 / ARM64 AdvSimd；100% 位元級一致）。
    /// </summary>
    internal static void InverseDct2DFast(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int bd)
    {
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);

        if (nTbS == 4 && (Sse41.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            ref int sRef = ref MemoryMarshal.GetReference(src);
            ref int dRef = ref MemoryMarshal.GetReference(dst);
            Vector128<int> r0 = Vector128.LoadUnsafe(ref sRef, 0);
            Vector128<int> r1 = Vector128.LoadUnsafe(ref sRef, 4);
            Vector128<int> r2 = Vector128.LoadUnsafe(ref sRef, 8);
            Vector128<int> r3 = Vector128.LoadUnsafe(ref sRef, 12);

            if (Sse41.IsSupported)
            {
                Dct4StepSse(ref r0, ref r1, ref r2, ref r3, 7, 64, true);
                Transpose4x4Sse(ref r0, ref r1, ref r2, ref r3);
                Dct4StepSse(ref r0, ref r1, ref r2, ref r3, shift2, add2, false);
                Transpose4x4Sse(ref r0, ref r1, ref r2, ref r3);
            }
            else
            {
                Dct4StepArm(ref r0, ref r1, ref r2, ref r3, 7, 64, true);
                Transpose4x4Arm(ref r0, ref r1, ref r2, ref r3);
                Dct4StepArm(ref r0, ref r1, ref r2, ref r3, shift2, add2, false);
                Transpose4x4Arm(ref r0, ref r1, ref r2, ref r3);
            }

            r0.StoreUnsafe(ref dRef, 0);
            r1.StoreUnsafe(ref dRef, 4);
            r2.StoreUnsafe(ref dRef, 8);
            r3.StoreUnsafe(ref dRef, 12);
            return;
        }

        if (nTbS == 8 && Avx2.IsSupported)
        {
            Span<int> tmp = stackalloc int[64];
            Idct8ColumnsAvx2(src, tmp, 7, 64, true);
            Transpose8x8InPlace(tmp);
            Idct8ColumnsAvx2(tmp, dst, shift2, add2, false);
            Transpose8x8InPlace(dst);
            return;
        }

        if (nTbS is 16 or 32 && Avx2.IsSupported)
        {
            Span<int> tmp = stackalloc int[nTbS * nTbS];
            Span<int> tmpT = stackalloc int[nTbS * nTbS];
            for (int x = 0; x < nTbS; x += 8)
                IdctNColumnsAvx2(src, tmp, nTbS, x, 7, 64, true);
            TransposeSquare(tmp, tmpT, nTbS);
            for (int x = 0; x < nTbS; x += 8)
                IdctNColumnsAvx2(tmpT, tmp, nTbS, x, shift2, add2, false);
            TransposeSquare(tmp, dst, nTbS);
            return;
        }

        if (nTbS is 8 or 16 or 32 && AdvSimd.Arm64.IsSupported)
        {
            Span<int> tmp = stackalloc int[nTbS * nTbS];
            Span<int> tmpT = stackalloc int[nTbS * nTbS];
            for (int x = 0; x < nTbS; x += 4)
                IdctNColumnsArm(src, tmp, nTbS, x, 7, 64, true);
            TransposeSquare(tmp, tmpT, nTbS);
            for (int x = 0; x < nTbS; x += 4)
                IdctNColumnsArm(tmpT, tmp, nTbS, x, shift2, add2, false);
            TransposeSquare(tmp, dst, nTbS);
            return;
        }

        InverseDct2DScalar(src, dst, nTbS, bd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct4StepSse(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3,
        int shift, int add, bool clamp16)
    {
        Vector128<int> v64 = Vector128.Create(64);
        Vector128<int> v83 = Vector128.Create(83);
        Vector128<int> v36 = Vector128.Create(36);
        Vector128<int> vAdd = Vector128.Create(add);

        Vector128<int> e0 = Sse41.MultiplyLow(r0 + r2, v64);
        Vector128<int> e1 = Sse41.MultiplyLow(r0 - r2, v64);
        Vector128<int> o0 = Sse41.MultiplyLow(r1, v83) + Sse41.MultiplyLow(r3, v36);
        Vector128<int> o1 = Sse41.MultiplyLow(r1, v36) - Sse41.MultiplyLow(r3, v83);

        r0 = (e0 + o0 + vAdd) >> shift;
        r1 = (e1 + o1 + vAdd) >> shift;
        r2 = (e1 - o1 + vAdd) >> shift;
        r3 = (e0 - o0 + vAdd) >> shift;

        if (clamp16)
        {
            Vector128<int> vMin = Vector128.Create(-32768), vMax = Vector128.Create(32767);
            r0 = Sse41.Min(vMax, Sse41.Max(vMin, r0));
            r1 = Sse41.Min(vMax, Sse41.Max(vMin, r1));
            r2 = Sse41.Min(vMax, Sse41.Max(vMin, r2));
            r3 = Sse41.Min(vMax, Sse41.Max(vMin, r3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct4StepArm(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3,
        int shift, int add, bool clamp16)
    {
        Vector128<int> v64 = Vector128.Create(64);
        Vector128<int> v83 = Vector128.Create(83);
        Vector128<int> v36 = Vector128.Create(36);
        Vector128<int> vAdd = Vector128.Create(add);

        Vector128<int> e0 = AdvSimd.Multiply(r0 + r2, v64);
        Vector128<int> e1 = AdvSimd.Multiply(r0 - r2, v64);
        Vector128<int> o0 = AdvSimd.Multiply(r1, v83) + AdvSimd.Multiply(r3, v36);
        Vector128<int> o1 = AdvSimd.Multiply(r1, v36) - AdvSimd.Multiply(r3, v83);

        r0 = (e0 + o0 + vAdd) >> shift;
        r1 = (e1 + o1 + vAdd) >> shift;
        r2 = (e1 - o1 + vAdd) >> shift;
        r3 = (e0 - o0 + vAdd) >> shift;

        if (clamp16)
        {
            Vector128<int> vMin = Vector128.Create(-32768), vMax = Vector128.Create(32767);
            r0 = Vector128.Min(vMax, Vector128.Max(vMin, r0));
            r1 = Vector128.Min(vMax, Vector128.Max(vMin, r1));
            r2 = Vector128.Min(vMax, Vector128.Max(vMin, r2));
            r3 = Vector128.Min(vMax, Vector128.Max(vMin, r3));
        }
    }

    private static void Idct8ColumnsAvx2(ReadOnlySpan<int> src, Span<int> dst, int shift, int add, bool clamp16)
    {
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);

        Vector256<int> s0 = Vector256.LoadUnsafe(ref sRef, 0);
        Vector256<int> s1 = Vector256.LoadUnsafe(ref sRef, 8);
        Vector256<int> s2 = Vector256.LoadUnsafe(ref sRef, 16);
        Vector256<int> s3 = Vector256.LoadUnsafe(ref sRef, 24);
        Vector256<int> s4 = Vector256.LoadUnsafe(ref sRef, 32);
        Vector256<int> s5 = Vector256.LoadUnsafe(ref sRef, 40);
        Vector256<int> s6 = Vector256.LoadUnsafe(ref sRef, 48);
        Vector256<int> s7 = Vector256.LoadUnsafe(ref sRef, 56);

        Vector256<int> v64 = Vector256.Create(64), v83 = Vector256.Create(83), v36 = Vector256.Create(36);
        Vector256<int> ee0 = Avx2.MultiplyLow(s0 + s4, v64);
        Vector256<int> ee1 = Avx2.MultiplyLow(s0 - s4, v64);
        Vector256<int> eo0 = Avx2.MultiplyLow(s2, v83) + Avx2.MultiplyLow(s6, v36);
        Vector256<int> eo1 = Avx2.MultiplyLow(s2, v36) - Avx2.MultiplyLow(s6, v83);
        Vector256<int> e0 = ee0 + eo0;
        Vector256<int> e1 = ee1 + eo1;
        Vector256<int> e2 = ee1 - eo1;
        Vector256<int> e3 = ee0 - eo0;

        Vector256<int> v89 = Vector256.Create(89), v75 = Vector256.Create(75), v50 = Vector256.Create(50), v18 = Vector256.Create(18);
        Vector256<int> o0 = Avx2.MultiplyLow(s1, v89) + Avx2.MultiplyLow(s3, v75) + Avx2.MultiplyLow(s5, v50) + Avx2.MultiplyLow(s7, v18);
        Vector256<int> o1 = Avx2.MultiplyLow(s1, v75) - Avx2.MultiplyLow(s3, v18) - Avx2.MultiplyLow(s5, v89) - Avx2.MultiplyLow(s7, v50);
        Vector256<int> o2 = Avx2.MultiplyLow(s1, v50) - Avx2.MultiplyLow(s3, v89) + Avx2.MultiplyLow(s5, v18) + Avx2.MultiplyLow(s7, v75);
        Vector256<int> o3 = Avx2.MultiplyLow(s1, v18) - Avx2.MultiplyLow(s3, v50) + Avx2.MultiplyLow(s5, v75) - Avx2.MultiplyLow(s7, v89);

        Vector256<int> vAdd = Vector256.Create(add);
        Vector256<int> r0 = (e0 + o0 + vAdd) >> shift;
        Vector256<int> r1 = (e1 + o1 + vAdd) >> shift;
        Vector256<int> r2 = (e2 + o2 + vAdd) >> shift;
        Vector256<int> r3 = (e3 + o3 + vAdd) >> shift;
        Vector256<int> r4 = (e3 - o3 + vAdd) >> shift;
        Vector256<int> r5 = (e2 - o2 + vAdd) >> shift;
        Vector256<int> r6 = (e1 - o1 + vAdd) >> shift;
        Vector256<int> r7 = (e0 - o0 + vAdd) >> shift;

        if (clamp16)
        {
            Vector256<int> vMin = Vector256.Create(-32768), vMax = Vector256.Create(32767);
            r0 = Avx2.Min(vMax, Avx2.Max(vMin, r0));
            r1 = Avx2.Min(vMax, Avx2.Max(vMin, r1));
            r2 = Avx2.Min(vMax, Avx2.Max(vMin, r2));
            r3 = Avx2.Min(vMax, Avx2.Max(vMin, r3));
            r4 = Avx2.Min(vMax, Avx2.Max(vMin, r4));
            r5 = Avx2.Min(vMax, Avx2.Max(vMin, r5));
            r6 = Avx2.Min(vMax, Avx2.Max(vMin, r6));
            r7 = Avx2.Min(vMax, Avx2.Max(vMin, r7));
        }

        r0.StoreUnsafe(ref dRef, 0);
        r1.StoreUnsafe(ref dRef, 8);
        r2.StoreUnsafe(ref dRef, 16);
        r3.StoreUnsafe(ref dRef, 24);
        r4.StoreUnsafe(ref dRef, 32);
        r5.StoreUnsafe(ref dRef, 40);
        r6.StoreUnsafe(ref dRef, 48);
        r7.StoreUnsafe(ref dRef, 56);
    }

    private static void IdctNColumnsAvx2(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int xOff, int shift, int add, bool clamp16)
    {
        int half = nTbS >> 1;
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector256<int> nz = Vector256<int>.Zero;
        for (int k = 0; k < nTbS; k++)
            nz = Avx2.Or(nz, Vector256.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff)));
        if (nz == Vector256<int>.Zero)
        {
            for (int y = 0; y < nTbS; y++)
                Vector256<int>.Zero.StoreUnsafe(ref dRef, (nuint)((y * nTbS) + xOff));
            return;
        }

        Span<Vector256<int>> ev = stackalloc Vector256<int>[half];
        Span<Vector256<int>> od = stackalloc Vector256<int>[half];
        ev.Clear();
        od.Clear();

        for (int k = 0; k < nTbS; k += 2)
        {
            Vector256<int> sk = Vector256.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff));
            if (sk != Vector256<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    ev[i] += Avx2.MultiplyLow(sk, Vector256.Create(GetDctCoeff(nTbS, k, i)));
            }
            Vector256<int> so = Vector256.LoadUnsafe(ref sRef, (nuint)(((k + 1) * nTbS) + xOff));
            if (so != Vector256<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    od[i] += Avx2.MultiplyLow(so, Vector256.Create(GetDctCoeff(nTbS, k + 1, i)));
            }
        }

        Vector256<int> vAdd = Vector256.Create(add);
        Vector256<int> vMin = Vector256.Create(-32768), vMax = Vector256.Create(32767);
        for (int i = 0; i < half; i++)
        {
            Vector256<int> lo = (ev[i] + od[i] + vAdd) >> shift;
            Vector256<int> hi = (ev[i] - od[i] + vAdd) >> shift;
            if (clamp16)
            {
                lo = Avx2.Min(vMax, Avx2.Max(vMin, lo));
                hi = Avx2.Min(vMax, Avx2.Max(vMin, hi));
            }
            lo.StoreUnsafe(ref dRef, (nuint)((i * nTbS) + xOff));
            hi.StoreUnsafe(ref dRef, (nuint)(((nTbS - 1 - i) * nTbS) + xOff));
        }
    }

    private static void IdctNColumnsArm(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int xOff, int shift, int add, bool clamp16)
    {
        int half = nTbS >> 1;
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector128<int> nz = Vector128<int>.Zero;
        for (int k = 0; k < nTbS; k++)
            nz = AdvSimd.Or(nz, Vector128.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff)));
        if (nz == Vector128<int>.Zero)
        {
            for (int y = 0; y < nTbS; y++)
                Vector128<int>.Zero.StoreUnsafe(ref dRef, (nuint)((y * nTbS) + xOff));
            return;
        }

        Span<Vector128<int>> ev = stackalloc Vector128<int>[half];
        Span<Vector128<int>> od = stackalloc Vector128<int>[half];
        ev.Clear();
        od.Clear();

        for (int k = 0; k < nTbS; k += 2)
        {
            Vector128<int> sk = Vector128.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff));
            if (sk != Vector128<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    ev[i] += AdvSimd.Multiply(sk, Vector128.Create(GetDctCoeff(nTbS, k, i)));
            }
            Vector128<int> so = Vector128.LoadUnsafe(ref sRef, (nuint)(((k + 1) * nTbS) + xOff));
            if (so != Vector128<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    od[i] += AdvSimd.Multiply(so, Vector128.Create(GetDctCoeff(nTbS, k + 1, i)));
            }
        }

        Vector128<int> vAdd = Vector128.Create(add);
        Vector128<int> vMin = Vector128.Create(-32768), vMax = Vector128.Create(32767);
        for (int i = 0; i < half; i++)
        {
            Vector128<int> lo = (ev[i] + od[i] + vAdd) >> shift;
            Vector128<int> hi = (ev[i] - od[i] + vAdd) >> shift;
            if (clamp16)
            {
                lo = Vector128.Min(vMax, Vector128.Max(vMin, lo));
                hi = Vector128.Min(vMax, Vector128.Max(vMin, hi));
            }
            lo.StoreUnsafe(ref dRef, (nuint)((i * nTbS) + xOff));
            hi.StoreUnsafe(ref dRef, (nuint)(((nTbS - 1 - i) * nTbS) + xOff));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Sse(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1);
        Vector128<int> t1 = Sse2.UnpackLow(r2, r3);
        Vector128<int> t2 = Sse2.UnpackHigh(r0, r1);
        Vector128<int> t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t2.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t2.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Arm(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<int> t0 = AdvSimd.Arm64.ZipLow(r0, r1);
        Vector128<int> t1 = AdvSimd.Arm64.ZipLow(r2, r3);
        Vector128<int> t2 = AdvSimd.Arm64.ZipHigh(r0, r1);
        Vector128<int> t3 = AdvSimd.Arm64.ZipHigh(r2, r3);
        r0 = AdvSimd.Arm64.ZipLow(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r1 = AdvSimd.Arm64.ZipHigh(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r2 = AdvSimd.Arm64.ZipLow(t2.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = AdvSimd.Arm64.ZipHigh(t2.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8InPlace(Span<int> m)
    {
        for (int y = 0; y < 8; y++)
        {
            for (int x = y + 1; x < 8; x++)
            {
                int a = (y * 8) + x;
                int b = (x * 8) + y;
                (m[a], m[b]) = (m[b], m[a]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeSquare(ReadOnlySpan<int> src, Span<int> dst, int n)
    {
        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = 0; x < n; x++)
                dst[(x * n) + y] = src[row + x];
        }
    }

    /// <summary>ITU-T H.265 §8.6.4 正向 2D DCT-II 快速派發（4×4 SSE2 / 8×8 AVX2，100% 位元級一致）。</summary>
    internal static void ForwardDct2DFast(ReadOnlySpan<int> res, Span<int> dst, int nTbS, int bd)
    {
        if (nTbS == 4 && Sse2.IsSupported)
        {
            ForwardDct4x4Sse2(res, dst, bd);
            return;
        }
        if (nTbS == 8 && Avx2.IsSupported)
        {
            ForwardDct8x8Avx2(res, dst, bd);
            return;
        }
        ForwardDct2DScalar(res, dst, nTbS, bd);
    }

    private static void ForwardDct4x4Sse2(ReadOnlySpan<int> res, Span<int> dst, int bd)
    {
        int shift1 = bd + 2 - 9; // bd - 7
        int shift2 = 8;
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        int add2 = 1 << (shift2 - 1);

        ref int sRef = ref MemoryMarshal.GetReference(res);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref sRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref sRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref sRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref sRef, 12);

        // Transpose so lanes y=0..3 run the horizontal butterfly across columns x0..x3 in parallel.
        Transpose4x4Sse(ref r0, ref r1, ref r2, ref r3);

        Vector128<int> e0 = r0 + r3;
        Vector128<int> e1 = r1 + r2;
        Vector128<int> o0 = r0 - r3;
        Vector128<int> o1 = r1 - r2;

        Vector128<int> t0 = (e0 + e1) << 6;
        Vector128<int> t2 = (e0 - e1) << 6;
        Vector128<int> t1 = MultiplyScalarInt4(o0, 83) + MultiplyScalarInt4(o1, 36);
        Vector128<int> t3 = MultiplyScalarInt4(o0, 36) - MultiplyScalarInt4(o1, 83);

        if (shift1 >= 0)
        {
            Vector128<int> vAdd1 = Vector128.Create(add1);
            t0 = (t0 + vAdd1) >> shift1;
            t1 = (t1 + vAdd1) >> shift1;
            t2 = (t2 + vAdd1) >> shift1;
            t3 = (t3 + vAdd1) >> shift1;
        }
        else
        {
            int ls = -shift1;
            t0 <<= ls;
            t1 <<= ls;
            t2 <<= ls;
            t3 <<= ls;
        }

        // Transpose back so row n holds tmp[n * 4 + x] for vertical butterfly across x=0..3.
        Transpose4x4Sse(ref t0, ref t1, ref t2, ref t3);

        e0 = t0 + t3;
        e1 = t1 + t2;
        o0 = t0 - t3;
        o1 = t1 - t2;

        Vector128<int> vAdd2 = Vector128.Create(add2);
        Vector128<int> d0 = Sse2.ShiftRightArithmetic(((e0 + e1) << 6) + vAdd2, 8);
        Vector128<int> d2 = Sse2.ShiftRightArithmetic(((e0 - e1) << 6) + vAdd2, 8);
        Vector128<int> d1 = Sse2.ShiftRightArithmetic(MultiplyScalarInt4(o0, 83) + MultiplyScalarInt4(o1, 36) + vAdd2, 8);
        Vector128<int> d3 = Sse2.ShiftRightArithmetic(MultiplyScalarInt4(o0, 36) - MultiplyScalarInt4(o1, 83) + vAdd2, 8);

        d0.StoreUnsafe(ref dRef, 0);
        d1.StoreUnsafe(ref dRef, 4);
        d2.StoreUnsafe(ref dRef, 8);
        d3.StoreUnsafe(ref dRef, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> MultiplyScalarInt4(Vector128<int> v, int c) =>
        Sse41.IsSupported ? Sse41.MultiplyLow(v, Vector128.Create(c)) : (v * c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8Avx2(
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
    private static void ForwardDct8ButterflyAvx2(
        Vector256<int> x0, Vector256<int> x1, Vector256<int> x2, Vector256<int> x3,
        Vector256<int> x4, Vector256<int> x5, Vector256<int> x6, Vector256<int> x7,
        out Vector256<int> y0, out Vector256<int> y1, out Vector256<int> y2, out Vector256<int> y3,
        out Vector256<int> y4, out Vector256<int> y5, out Vector256<int> y6, out Vector256<int> y7,
        Vector256<int> v89, Vector256<int> v83, Vector256<int> v75, Vector256<int> v50, Vector256<int> v36, Vector256<int> v18)
    {
        Vector256<int> e0 = x0 + x7;
        Vector256<int> e1 = x1 + x6;
        Vector256<int> e2 = x2 + x5;
        Vector256<int> e3 = x3 + x4;

        Vector256<int> o0 = x0 - x7;
        Vector256<int> o1 = x1 - x6;
        Vector256<int> o2 = x2 - x5;
        Vector256<int> o3 = x3 - x4;

        Vector256<int> ee0 = e0 + e3;
        Vector256<int> ee1 = e1 + e2;
        Vector256<int> eo0 = e0 - e3;
        Vector256<int> eo1 = e1 - e2;

        y0 = (ee0 + ee1) << 6;
        y4 = (ee0 - ee1) << 6;
        y2 = Avx2.MultiplyLow(v83, eo0) + Avx2.MultiplyLow(v36, eo1);
        y6 = Avx2.MultiplyLow(v36, eo0) - Avx2.MultiplyLow(v83, eo1);

        y1 = Avx2.MultiplyLow(v89, o0) + Avx2.MultiplyLow(v75, o1) + Avx2.MultiplyLow(v50, o2) + Avx2.MultiplyLow(v18, o3);
        y3 = Avx2.MultiplyLow(v75, o0) - Avx2.MultiplyLow(v18, o1) - Avx2.MultiplyLow(v89, o2) - Avx2.MultiplyLow(v50, o3);
        y5 = Avx2.MultiplyLow(v50, o0) - Avx2.MultiplyLow(v89, o1) + Avx2.MultiplyLow(v18, o2) + Avx2.MultiplyLow(v75, o3);
        y7 = Avx2.MultiplyLow(v18, o0) - Avx2.MultiplyLow(v50, o1) + Avx2.MultiplyLow(v75, o2) - Avx2.MultiplyLow(v89, o3);
    }

    private static void ForwardDct8x8Avx2(ReadOnlySpan<int> res, Span<int> dst, int bd)
    {
        int shift1 = bd + 3 - 9; // bd - 6
        int shift2 = 9;
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        int add2 = 1 << (shift2 - 1);

        ref int sRef = ref MemoryMarshal.GetReference(res);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector256<int> r0 = Vector256.LoadUnsafe(ref sRef, 0);
        Vector256<int> r1 = Vector256.LoadUnsafe(ref sRef, 8);
        Vector256<int> r2 = Vector256.LoadUnsafe(ref sRef, 16);
        Vector256<int> r3 = Vector256.LoadUnsafe(ref sRef, 24);
        Vector256<int> r4 = Vector256.LoadUnsafe(ref sRef, 32);
        Vector256<int> r5 = Vector256.LoadUnsafe(ref sRef, 40);
        Vector256<int> r6 = Vector256.LoadUnsafe(ref sRef, 48);
        Vector256<int> r7 = Vector256.LoadUnsafe(ref sRef, 56);

        Vector256<int> v89 = Vector256.Create(89);
        Vector256<int> v83 = Vector256.Create(83);
        Vector256<int> v75 = Vector256.Create(75);
        Vector256<int> v50 = Vector256.Create(50);
        Vector256<int> v36 = Vector256.Create(36);
        Vector256<int> v18 = Vector256.Create(18);

        Transpose8x8Avx2(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ForwardDct8ButterflyAvx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            v89, v83, v75, v50, v36, v18);

        if (shift1 >= 0)
        {
            Vector256<int> vAdd1 = Vector256.Create(add1);
            r0 = (r0 + vAdd1) >> shift1;
            r1 = (r1 + vAdd1) >> shift1;
            r2 = (r2 + vAdd1) >> shift1;
            r3 = (r3 + vAdd1) >> shift1;
            r4 = (r4 + vAdd1) >> shift1;
            r5 = (r5 + vAdd1) >> shift1;
            r6 = (r6 + vAdd1) >> shift1;
            r7 = (r7 + vAdd1) >> shift1;
        }
        else
        {
            int ls = -shift1;
            r0 <<= ls;
            r1 <<= ls;
            r2 <<= ls;
            r3 <<= ls;
            r4 <<= ls;
            r5 <<= ls;
            r6 <<= ls;
            r7 <<= ls;
        }

        Transpose8x8Avx2(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ForwardDct8ButterflyAvx2(r0, r1, r2, r3, r4, r5, r6, r7,
            out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7,
            v89, v83, v75, v50, v36, v18);

        Vector256<int> vAdd2 = Vector256.Create(add2);
        Avx2.ShiftRightArithmetic(r0 + vAdd2, 9).StoreUnsafe(ref dRef, 0);
        Avx2.ShiftRightArithmetic(r1 + vAdd2, 9).StoreUnsafe(ref dRef, 8);
        Avx2.ShiftRightArithmetic(r2 + vAdd2, 9).StoreUnsafe(ref dRef, 16);
        Avx2.ShiftRightArithmetic(r3 + vAdd2, 9).StoreUnsafe(ref dRef, 24);
        Avx2.ShiftRightArithmetic(r4 + vAdd2, 9).StoreUnsafe(ref dRef, 32);
        Avx2.ShiftRightArithmetic(r5 + vAdd2, 9).StoreUnsafe(ref dRef, 40);
        Avx2.ShiftRightArithmetic(r6 + vAdd2, 9).StoreUnsafe(ref dRef, 48);
        Avx2.ShiftRightArithmetic(r7 + vAdd2, 9).StoreUnsafe(ref dRef, 56);
    }
}
