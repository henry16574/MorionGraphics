using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Photo;

public static partial class PhotoFilters
{
    /// <summary>
    /// 純託管 3×3 中值濾波無分支排序網路（AVX-512BW 64B / AVX2 32B / SSE2 16B / Scalar，零暫存配置）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MedianBlur3x3Simd(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int w,
        int h,
        int ch,
        int srcStride,
        int dstStride)
    {
        int rowElems = w * ch;
        int intStart = ch;
        int intEnd = rowElems - ch;
        int intLen = intEnd - intStart;

        ref byte srcRef = ref MemoryMarshal.GetReference(src);
        ref byte dstRef = ref MemoryMarshal.GetReference(dst);

        for (int y = 0; y < h; y++)
        {
            ref byte p0 = ref Unsafe.Add(ref srcRef, Math.Max(0, y - 1) * srcStride);
            ref byte p1 = ref Unsafe.Add(ref srcRef, y * srcStride);
            ref byte p2 = ref Unsafe.Add(ref srcRef, Math.Min(h - 1, y + 1) * srcStride);
            ref byte pd = ref Unsafe.Add(ref dstRef, y * dstStride);

            int rightOfZero = w > 1 ? ch : 0;
            for (int c = 0; c < ch; c++)
            {
                Unsafe.Add(ref pd, c) = Median9Vals(
                    Unsafe.Add(ref p0, c), Unsafe.Add(ref p0, c), Unsafe.Add(ref p0, rightOfZero + c),
                    Unsafe.Add(ref p1, c), Unsafe.Add(ref p1, c), Unsafe.Add(ref p1, rightOfZero + c),
                    Unsafe.Add(ref p2, c), Unsafe.Add(ref p2, c), Unsafe.Add(ref p2, rightOfZero + c));
            }

            int i = intStart;
            if (intLen >= 64 && Avx512BW.IsSupported)
            {
                for (; i + 64 <= intEnd; i += 64)
                {
                    Median9Vec512(ref p0, ref p1, ref p2, i, ch).StoreUnsafe(ref Unsafe.Add(ref pd, i));
                }
                if (i < intEnd)
                {
                    int tail = intEnd - 64;
                    Median9Vec512(ref p0, ref p1, ref p2, tail, ch).StoreUnsafe(ref Unsafe.Add(ref pd, tail));
                    i = intEnd;
                }
            }
            else if (intLen >= 32 && Avx2.IsSupported)
            {
                for (; i + 32 <= intEnd; i += 32)
                {
                    Median9Vec256(ref p0, ref p1, ref p2, i, ch).StoreUnsafe(ref Unsafe.Add(ref pd, i));
                }
                if (i < intEnd)
                {
                    int tail = intEnd - 32;
                    Median9Vec256(ref p0, ref p1, ref p2, tail, ch).StoreUnsafe(ref Unsafe.Add(ref pd, tail));
                    i = intEnd;
                }
            }
            else if (intLen >= 16 && Vector128.IsHardwareAccelerated)
            {
                for (; i + 16 <= intEnd; i += 16)
                {
                    Median9Vec128(ref p0, ref p1, ref p2, i, ch).StoreUnsafe(ref Unsafe.Add(ref pd, i));
                }
                if (i < intEnd)
                {
                    int tail = intEnd - 16;
                    Median9Vec128(ref p0, ref p1, ref p2, tail, ch).StoreUnsafe(ref Unsafe.Add(ref pd, tail));
                    i = intEnd;
                }
            }

            for (; i < intEnd; i++)
            {
                Unsafe.Add(ref pd, i) = Median9Vals(
                    Unsafe.Add(ref p0, i - ch), Unsafe.Add(ref p0, i), Unsafe.Add(ref p0, i + ch),
                    Unsafe.Add(ref p1, i - ch), Unsafe.Add(ref p1, i), Unsafe.Add(ref p1, i + ch),
                    Unsafe.Add(ref p2, i - ch), Unsafe.Add(ref p2, i), Unsafe.Add(ref p2, i + ch));
            }

            if (w > 1)
            {
                int re = (w - 1) * ch;
                int rm = re - ch;
                for (int c = 0; c < ch; c++)
                {
                    Unsafe.Add(ref pd, re + c) = Median9Vals(
                        Unsafe.Add(ref p0, rm + c), Unsafe.Add(ref p0, re + c), Unsafe.Add(ref p0, re + c),
                        Unsafe.Add(ref p1, rm + c), Unsafe.Add(ref p1, re + c), Unsafe.Add(ref p1, re + c),
                        Unsafe.Add(ref p2, rm + c), Unsafe.Add(ref p2, re + c), Unsafe.Add(ref p2, re + c));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Median9Vec512(ref byte p0, ref byte p1, ref byte p2, int i, int ch)
    {
        Vector512<byte> a0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p0, i - ch));
        Vector512<byte> a1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p0, i));
        Vector512<byte> a2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p0, i + ch));
        Vector512<byte> b0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p1, i - ch));
        Vector512<byte> b1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p1, i));
        Vector512<byte> b2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p1, i + ch));
        Vector512<byte> c0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p2, i - ch));
        Vector512<byte> c1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p2, i));
        Vector512<byte> c2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref p2, i + ch));

        Vector512<byte> t;
        t = Avx512BW.Min(a1, a2); a2 = Avx512BW.Max(a1, a2); a1 = t;
        t = Avx512BW.Min(b1, b2); b2 = Avx512BW.Max(b1, b2); b1 = t;
        t = Avx512BW.Min(c1, c2); c2 = Avx512BW.Max(c1, c2); c1 = t;

        t = Avx512BW.Min(a0, a1); a1 = Avx512BW.Max(a0, a1); a0 = t;
        t = Avx512BW.Min(b0, b1); b1 = Avx512BW.Max(b0, b1); b0 = t;
        t = Avx512BW.Min(c0, c1); c1 = Avx512BW.Max(c0, c1); c0 = t;

        t = Avx512BW.Min(a1, a2); a2 = Avx512BW.Max(a1, a2); a1 = t;
        t = Avx512BW.Min(b1, b2); b2 = Avx512BW.Max(b1, b2); b1 = t;
        t = Avx512BW.Min(c1, c2); c2 = Avx512BW.Max(c1, c2); c1 = t;

        a0 = Avx512BW.Max(Avx512BW.Max(a0, b0), c0);
        c2 = Avx512BW.Min(Avx512BW.Min(c2, b2), a2);

        t = Avx512BW.Min(b1, c1); c1 = Avx512BW.Max(b1, c1);
        b1 = Avx512BW.Min(Avx512BW.Max(a1, t), c1);

        t = Avx512BW.Min(a0, b1); b1 = Avx512BW.Max(a0, b1);
        return Avx512BW.Max(t, Avx512BW.Min(b1, c2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Median9Vec256(ref byte p0, ref byte p1, ref byte p2, int i, int ch)
    {
        Vector256<byte> a0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p0, i - ch));
        Vector256<byte> a1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p0, i));
        Vector256<byte> a2 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p0, i + ch));
        Vector256<byte> b0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p1, i - ch));
        Vector256<byte> b1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p1, i));
        Vector256<byte> b2 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p1, i + ch));
        Vector256<byte> c0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p2, i - ch));
        Vector256<byte> c1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p2, i));
        Vector256<byte> c2 = Vector256.LoadUnsafe(ref Unsafe.Add(ref p2, i + ch));

        Vector256<byte> t;
        t = Avx2.Min(a1, a2); a2 = Avx2.Max(a1, a2); a1 = t;
        t = Avx2.Min(b1, b2); b2 = Avx2.Max(b1, b2); b1 = t;
        t = Avx2.Min(c1, c2); c2 = Avx2.Max(c1, c2); c1 = t;

        t = Avx2.Min(a0, a1); a1 = Avx2.Max(a0, a1); a0 = t;
        t = Avx2.Min(b0, b1); b1 = Avx2.Max(b0, b1); b0 = t;
        t = Avx2.Min(c0, c1); c1 = Avx2.Max(c0, c1); c0 = t;

        t = Avx2.Min(a1, a2); a2 = Avx2.Max(a1, a2); a1 = t;
        t = Avx2.Min(b1, b2); b2 = Avx2.Max(b1, b2); b1 = t;
        t = Avx2.Min(c1, c2); c2 = Avx2.Max(c1, c2); c1 = t;

        a0 = Avx2.Max(Avx2.Max(a0, b0), c0);
        c2 = Avx2.Min(Avx2.Min(c2, b2), a2);

        t = Avx2.Min(b1, c1); c1 = Avx2.Max(b1, c1);
        b1 = Avx2.Min(Avx2.Max(a1, t), c1);

        t = Avx2.Min(a0, b1); b1 = Avx2.Max(a0, b1);
        return Avx2.Max(t, Avx2.Min(b1, c2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Median9Vec128(ref byte p0, ref byte p1, ref byte p2, int i, int ch)
    {
        Vector128<byte> a0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p0, i - ch));
        Vector128<byte> a1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p0, i));
        Vector128<byte> a2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p0, i + ch));
        Vector128<byte> b0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p1, i - ch));
        Vector128<byte> b1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p1, i));
        Vector128<byte> b2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p1, i + ch));
        Vector128<byte> c0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p2, i - ch));
        Vector128<byte> c1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p2, i));
        Vector128<byte> c2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref p2, i + ch));

        Vector128<byte> t;
        t = Vector128.Min(a1, a2); a2 = Vector128.Max(a1, a2); a1 = t;
        t = Vector128.Min(b1, b2); b2 = Vector128.Max(b1, b2); b1 = t;
        t = Vector128.Min(c1, c2); c2 = Vector128.Max(c1, c2); c1 = t;

        t = Vector128.Min(a0, a1); a1 = Vector128.Max(a0, a1); a0 = t;
        t = Vector128.Min(b0, b1); b1 = Vector128.Max(b0, b1); b0 = t;
        t = Vector128.Min(c0, c1); c1 = Vector128.Max(c0, c1); c0 = t;

        t = Vector128.Min(a1, a2); a2 = Vector128.Max(a1, a2); a1 = t;
        t = Vector128.Min(b1, b2); b2 = Vector128.Max(b1, b2); b1 = t;
        t = Vector128.Min(c1, c2); c2 = Vector128.Max(c1, c2); c1 = t;

        a0 = Vector128.Max(Vector128.Max(a0, b0), c0);
        c2 = Vector128.Min(Vector128.Min(c2, b2), a2);

        t = Vector128.Min(b1, c1); c1 = Vector128.Max(b1, c1);
        b1 = Vector128.Min(Vector128.Max(a1, t), c1);

        t = Vector128.Min(a0, b1); b1 = Vector128.Max(a0, b1);
        return Vector128.Max(t, Vector128.Min(b1, c2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte Median9Vals(byte a0, byte a1, byte a2, byte b0, byte b1, byte b2, byte c0, byte c1, byte c2)
    {
        byte t;
        if (a1 > a2) { t = a1; a1 = a2; a2 = t; }
        if (b1 > b2) { t = b1; b1 = b2; b2 = t; }
        if (c1 > c2) { t = c1; c1 = c2; c2 = t; }

        if (a0 > a1) { t = a0; a0 = a1; a1 = t; }
        if (b0 > b1) { t = b0; b0 = b1; b1 = t; }
        if (c0 > c1) { t = c0; c0 = c1; c1 = t; }

        if (a1 > a2) { t = a1; a1 = a2; a2 = t; }
        if (b1 > b2) { t = b1; b1 = b2; b2 = t; }
        if (c1 > c2) { t = c1; c1 = c2; c2 = t; }

        if (b0 > a0) a0 = b0;
        if (c0 > a0) a0 = c0;

        if (b2 < c2) c2 = b2;
        if (a2 < c2) c2 = a2;

        if (b1 > c1) { t = b1; b1 = c1; c1 = t; }
        if (a1 > b1) b1 = a1;
        if (c1 < b1) b1 = c1;

        if (a0 > b1) { t = a0; a0 = b1; b1 = t; }
        if (c2 < b1) b1 = c2;
        return a0 > b1 ? a0 : b1;
    }
}
