using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcTransformAndQuant
{
    /// <summary>跨平台 Vector128 4×4 整數 DST-VII 逆轉換（位元級一致於 ITU-T H.265 §8.6.4.2）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void InverseDst4x4Vector128(ReadOnlySpan<int> src, Span<int> dst, int bd)
    {
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);

        Vector128<int> s0 = Vector128.LoadUnsafe(ref sRef, 0);
        Vector128<int> s1 = Vector128.LoadUnsafe(ref sRef, 4);
        Vector128<int> s2 = Vector128.LoadUnsafe(ref sRef, 8);
        Vector128<int> s3 = Vector128.LoadUnsafe(ref sRef, 12);

        Dst4StepVector128(s0, s1, s2, s3, 7, 64, true, out Vector128<int> t0, out Vector128<int> t1, out Vector128<int> t2, out Vector128<int> t3);
        Transpose4x4Vector128(ref t0, ref t1, ref t2, ref t3);
        Dst4StepVector128(t0, t1, t2, t3, shift2, add2, false, out Vector128<int> r0, out Vector128<int> r1, out Vector128<int> r2, out Vector128<int> r3);
        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

        r0.StoreUnsafe(ref dRef, 0);
        r1.StoreUnsafe(ref dRef, 4);
        r2.StoreUnsafe(ref dRef, 8);
        r3.StoreUnsafe(ref dRef, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> MulInt4Vector128(Vector128<int> a, Vector128<int> b) =>
        Sse41.IsSupported ? Sse41.MultiplyLow(a, b) : (a * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4Vector128(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        if (Sse2.IsSupported)
        {
            Transpose4x4Sse(ref r0, ref r1, ref r2, ref r3);
            return;
        }
        Vector128<int> c0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        Vector128<int> c1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        Vector128<int> c2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        Vector128<int> c3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = c0; r1 = c1; r2 = c2; r3 = c3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dst4StepVector128(
        Vector128<int> s0, Vector128<int> s1, Vector128<int> s2, Vector128<int> s3,
        int shift, int add, bool clamp16,
        out Vector128<int> d0, out Vector128<int> d1, out Vector128<int> d2, out Vector128<int> d3)
    {
        Vector128<int> c0 = s0 + s2;
        Vector128<int> c1 = s2 + s3;
        Vector128<int> c2 = s0 - s3;
        Vector128<int> v29 = Vector128.Create(29);
        Vector128<int> v55 = Vector128.Create(55);
        Vector128<int> v74 = Vector128.Create(74);
        Vector128<int> c3 = MulInt4Vector128(s1, v74);
        Vector128<int> vAdd = Vector128.Create(add);

        d0 = Vector128.ShiftRightArithmetic(MulInt4Vector128(c0, v29) + MulInt4Vector128(c1, v55) + c3 + vAdd, shift);
        d1 = Vector128.ShiftRightArithmetic(MulInt4Vector128(c2, v55) - MulInt4Vector128(c1, v29) + c3 + vAdd, shift);
        d2 = Vector128.ShiftRightArithmetic(MulInt4Vector128(s0 - s2 + s3, v74) + vAdd, shift);
        d3 = Vector128.ShiftRightArithmetic(MulInt4Vector128(c0, v55) + MulInt4Vector128(c2, v29) - c3 + vAdd, shift);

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

    /// <summary>跨平台 Vector128 4×4 整數 DCT-II 逆轉換（位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void InverseDct4x4Vector128(ReadOnlySpan<int> src, Span<int> dst, int bd)
    {
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);

        Vector128<int> r0 = Vector128.LoadUnsafe(ref sRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref sRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref sRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref sRef, 12);

        Dct4StepVector128(ref r0, ref r1, ref r2, ref r3, 7, 64, true);
        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);
        Dct4StepVector128(ref r0, ref r1, ref r2, ref r3, shift2, add2, false);
        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);

        r0.StoreUnsafe(ref dRef, 0);
        r1.StoreUnsafe(ref dRef, 4);
        r2.StoreUnsafe(ref dRef, 8);
        r3.StoreUnsafe(ref dRef, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct4StepVector128(
        ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3,
        int shift, int add, bool clamp16)
    {
        Vector128<int> v64 = Vector128.Create(64);
        Vector128<int> v83 = Vector128.Create(83);
        Vector128<int> v36 = Vector128.Create(36);
        Vector128<int> vAdd = Vector128.Create(add);

        Vector128<int> e0 = MulInt4Vector128(r0 + r2, v64);
        Vector128<int> e1 = MulInt4Vector128(r0 - r2, v64);
        Vector128<int> o0 = MulInt4Vector128(r1, v83) + MulInt4Vector128(r3, v36);
        Vector128<int> o1 = MulInt4Vector128(r1, v36) - MulInt4Vector128(r3, v83);

        r0 = Vector128.ShiftRightArithmetic(e0 + o0 + vAdd, shift);
        r1 = Vector128.ShiftRightArithmetic(e1 + o1 + vAdd, shift);
        r2 = Vector128.ShiftRightArithmetic(e1 - o1 + vAdd, shift);
        r3 = Vector128.ShiftRightArithmetic(e0 - o0 + vAdd, shift);

        if (clamp16)
        {
            Vector128<int> vMin = Vector128.Create(-32768);
            Vector128<int> vMax = Vector128.Create(32767);
            r0 = Vector128.Min(vMax, Vector128.Max(vMin, r0));
            r1 = Vector128.Min(vMax, Vector128.Max(vMin, r1));
            r2 = Vector128.Min(vMax, Vector128.Max(vMin, r2));
            r3 = Vector128.Min(vMax, Vector128.Max(vMin, r3));
        }
    }

    /// <summary>跨平台 Vector128 8×8 / 16×16 / 32×32 整數 DCT-II 逆轉換（單一 &lt;= 4 KB 暫存 + 原地轉置，位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void InverseDctNVector128(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int bd)
    {
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);
        Span<int> tmp = stackalloc int[nTbS * nTbS]; // max 32*32*4 = 4096 B

        for (int x = 0; x < nTbS; x += 4)
            IdctNColumnsVector128(src, tmp, nTbS, x, 7, 64, true);
        TransposeSquareInPlace(tmp, nTbS);
        for (int x = 0; x < nTbS; x += 4)
            IdctNColumnsVector128(tmp, dst, nTbS, x, shift2, add2, false);
        TransposeSquareInPlace(dst, nTbS);
    }

    private static void IdctNColumnsVector128(
        ReadOnlySpan<int> src, Span<int> dst, int nTbS, int xOff, int shift, int add, bool clamp16)
    {
        int half = nTbS >> 1;
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector128<int> nz = Vector128<int>.Zero;
        for (int k = 0; k < nTbS; k++)
            nz |= Vector128.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff));
        if (nz == Vector128<int>.Zero)
        {
            for (int y = 0; y < nTbS; y++)
                Vector128<int>.Zero.StoreUnsafe(ref dRef, (nuint)((y * nTbS) + xOff));
            return;
        }

        Span<Vector128<int>> ev = stackalloc Vector128<int>[half]; // max 16 * 16 = 256 B
        Span<Vector128<int>> od = stackalloc Vector128<int>[half]; // max 256 B
        ev.Clear();
        od.Clear();

        for (int k = 0; k < nTbS; k += 2)
        {
            Vector128<int> sk = Vector128.LoadUnsafe(ref sRef, (nuint)((k * nTbS) + xOff));
            if (sk != Vector128<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    ev[i] += MulInt4Vector128(sk, Vector128.Create(GetDctCoeff(nTbS, k, i)));
            }
            Vector128<int> so = Vector128.LoadUnsafe(ref sRef, (nuint)(((k + 1) * nTbS) + xOff));
            if (so != Vector128<int>.Zero)
            {
                for (int i = 0; i < half; i++)
                    od[i] += MulInt4Vector128(so, Vector128.Create(GetDctCoeff(nTbS, k + 1, i)));
            }
        }

        Vector128<int> vAdd = Vector128.Create(add);
        Vector128<int> vMin = Vector128.Create(-32768);
        Vector128<int> vMax = Vector128.Create(32767);
        for (int i = 0; i < half; i++)
        {
            Vector128<int> lo = Vector128.ShiftRightArithmetic(ev[i] + od[i] + vAdd, shift);
            Vector128<int> hi = Vector128.ShiftRightArithmetic(ev[i] - od[i] + vAdd, shift);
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
    private static void TransposeSquareInPlace(Span<int> m, int n)
    {
        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = y + 1; x < n; x++)
            {
                int a = row + x;
                int b = (x * n) + y;
                (m[a], m[b]) = (m[b], m[a]);
            }
        }
    }

    /// <summary>跨平台 Vector128 4×4 整數正向 DCT-II（位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ForwardDct4x4Vector128(ReadOnlySpan<int> res, Span<int> dst, int bd)
    {
        int shift1 = bd + 2 - 9;
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        ref int sRef = ref MemoryMarshal.GetReference(res);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector128<int> r0 = Vector128.LoadUnsafe(ref sRef, 0);
        Vector128<int> r1 = Vector128.LoadUnsafe(ref sRef, 4);
        Vector128<int> r2 = Vector128.LoadUnsafe(ref sRef, 8);
        Vector128<int> r3 = Vector128.LoadUnsafe(ref sRef, 12);

        Transpose4x4Vector128(ref r0, ref r1, ref r2, ref r3);
        Vector128<int> v83 = Vector128.Create(83);
        Vector128<int> v36 = Vector128.Create(36);

        Vector128<int> e0 = r0 + r3, e1 = r1 + r2, o0 = r0 - r3, o1 = r1 - r2;
        Vector128<int> t0 = (e0 + e1) << 6;
        Vector128<int> t2 = (e0 - e1) << 6;
        Vector128<int> t1 = MulInt4Vector128(o0, v83) + MulInt4Vector128(o1, v36);
        Vector128<int> t3 = MulInt4Vector128(o0, v36) - MulInt4Vector128(o1, v83);

        if (shift1 >= 0)
        {
            Vector128<int> vAdd1 = Vector128.Create(add1);
            t0 = Vector128.ShiftRightArithmetic(t0 + vAdd1, shift1);
            t1 = Vector128.ShiftRightArithmetic(t1 + vAdd1, shift1);
            t2 = Vector128.ShiftRightArithmetic(t2 + vAdd1, shift1);
            t3 = Vector128.ShiftRightArithmetic(t3 + vAdd1, shift1);
        }
        else
        {
            int ls = -shift1;
            t0 <<= ls; t1 <<= ls; t2 <<= ls; t3 <<= ls;
        }

        Transpose4x4Vector128(ref t0, ref t1, ref t2, ref t3);
        e0 = t0 + t3; e1 = t1 + t2; o0 = t0 - t3; o1 = t1 - t2;
        Vector128<int> vAdd2 = Vector128.Create(128);
        Vector128.ShiftRightArithmetic(((e0 + e1) << 6) + vAdd2, 8).StoreUnsafe(ref dRef, 0);
        Vector128.ShiftRightArithmetic(MulInt4Vector128(o0, v83) + MulInt4Vector128(o1, v36) + vAdd2, 8).StoreUnsafe(ref dRef, 4);
        Vector128.ShiftRightArithmetic(((e0 - e1) << 6) + vAdd2, 8).StoreUnsafe(ref dRef, 8);
        Vector128.ShiftRightArithmetic(MulInt4Vector128(o0, v36) - MulInt4Vector128(o1, v83) + vAdd2, 8).StoreUnsafe(ref dRef, 12);
    }

    /// <summary>跨平台 Vector128 8×8 整數正向 DCT-II（位元級一致）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ForwardDct8x8Vector128(ReadOnlySpan<int> res, Span<int> dst, int bd)
    {
        int shift1 = bd + 3 - 9; // bd - 6
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        Span<int> tmp = stackalloc int[64];
        TransposeSquareInPlaceCopy(res, tmp, 8);
        ForwardDct8ColumnsVector128(tmp, dst, shift1, add1, shiftLeftIfNeg: true);
        TransposeSquareInPlace(dst, 8);
        ForwardDct8ColumnsVector128(dst, tmp, 9, 256, shiftLeftIfNeg: false);
        tmp.CopyTo(dst);
    }

    private static void TransposeSquareInPlaceCopy(ReadOnlySpan<int> src, Span<int> dst, int n)
    {
        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = 0; x < n; x++)
                dst[(x * n) + y] = src[row + x];
        }
    }

    private static void ForwardDct8ColumnsVector128(
        ReadOnlySpan<int> src, Span<int> dst, int shift, int add, bool shiftLeftIfNeg)
    {
        ref int sRef = ref MemoryMarshal.GetReference(src);
        ref int dRef = ref MemoryMarshal.GetReference(dst);
        Vector128<int> v89 = Vector128.Create(89), v83 = Vector128.Create(83), v75 = Vector128.Create(75);
        Vector128<int> v50 = Vector128.Create(50), v36 = Vector128.Create(36), v18 = Vector128.Create(18);
        Vector128<int> vAdd = Vector128.Create(add);

        for (int xOff = 0; xOff < 8; xOff += 4)
        {
            Vector128<int> x0 = Vector128.LoadUnsafe(ref sRef, (nuint)xOff);
            Vector128<int> x1 = Vector128.LoadUnsafe(ref sRef, (nuint)(8 + xOff));
            Vector128<int> x2 = Vector128.LoadUnsafe(ref sRef, (nuint)(16 + xOff));
            Vector128<int> x3 = Vector128.LoadUnsafe(ref sRef, (nuint)(24 + xOff));
            Vector128<int> x4 = Vector128.LoadUnsafe(ref sRef, (nuint)(32 + xOff));
            Vector128<int> x5 = Vector128.LoadUnsafe(ref sRef, (nuint)(40 + xOff));
            Vector128<int> x6 = Vector128.LoadUnsafe(ref sRef, (nuint)(48 + xOff));
            Vector128<int> x7 = Vector128.LoadUnsafe(ref sRef, (nuint)(56 + xOff));

            Vector128<int> e0 = x0 + x7, e1 = x1 + x6, e2 = x2 + x5, e3 = x3 + x4;
            Vector128<int> o0 = x0 - x7, o1 = x1 - x6, o2 = x2 - x5, o3 = x3 - x4;
            Vector128<int> ee0 = e0 + e3, ee1 = e1 + e2, eo0 = e0 - e3, eo1 = e1 - e2;

            Vector128<int> y0 = (ee0 + ee1) << 6;
            Vector128<int> y4 = (ee0 - ee1) << 6;
            Vector128<int> y2 = MulInt4Vector128(v83, eo0) + MulInt4Vector128(v36, eo1);
            Vector128<int> y6 = MulInt4Vector128(v36, eo0) - MulInt4Vector128(v83, eo1);
            Vector128<int> y1 = MulInt4Vector128(v89, o0) + MulInt4Vector128(v75, o1) + MulInt4Vector128(v50, o2) + MulInt4Vector128(v18, o3);
            Vector128<int> y3 = MulInt4Vector128(v75, o0) - MulInt4Vector128(v18, o1) - MulInt4Vector128(v89, o2) - MulInt4Vector128(v50, o3);
            Vector128<int> y5 = MulInt4Vector128(v50, o0) - MulInt4Vector128(v89, o1) + MulInt4Vector128(v18, o2) + MulInt4Vector128(v75, o3);
            Vector128<int> y7 = MulInt4Vector128(v18, o0) - MulInt4Vector128(v50, o1) + MulInt4Vector128(v75, o2) - MulInt4Vector128(v89, o3);

            if (shiftLeftIfNeg && shift < 0)
            {
                int ls = -shift;
                y0 <<= ls; y1 <<= ls; y2 <<= ls; y3 <<= ls;
                y4 <<= ls; y5 <<= ls; y6 <<= ls; y7 <<= ls;
            }
            else
            {
                y0 = Vector128.ShiftRightArithmetic(y0 + vAdd, shift);
                y1 = Vector128.ShiftRightArithmetic(y1 + vAdd, shift);
                y2 = Vector128.ShiftRightArithmetic(y2 + vAdd, shift);
                y3 = Vector128.ShiftRightArithmetic(y3 + vAdd, shift);
                y4 = Vector128.ShiftRightArithmetic(y4 + vAdd, shift);
                y5 = Vector128.ShiftRightArithmetic(y5 + vAdd, shift);
                y6 = Vector128.ShiftRightArithmetic(y6 + vAdd, shift);
                y7 = Vector128.ShiftRightArithmetic(y7 + vAdd, shift);
            }

            y0.StoreUnsafe(ref dRef, (nuint)xOff);
            y1.StoreUnsafe(ref dRef, (nuint)(8 + xOff));
            y2.StoreUnsafe(ref dRef, (nuint)(16 + xOff));
            y3.StoreUnsafe(ref dRef, (nuint)(24 + xOff));
            y4.StoreUnsafe(ref dRef, (nuint)(32 + xOff));
            y5.StoreUnsafe(ref dRef, (nuint)(40 + xOff));
            y6.StoreUnsafe(ref dRef, (nuint)(48 + xOff));
            y7.StoreUnsafe(ref dRef, (nuint)(56 + xOff));
        }
    }
}
