// Scaled DCT/IDCT butterfly kernels adapted from libjxl v0.7.0 dct-inl.h (BSD-3-Clause, the JPEG XL Project Authors; see THIRD-PARTY-NOTICES.txt).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// Zero-allocation unrolled and SIMD-accelerated Perera-Liu scaled DCT/IDCT kernels
/// matching <c>libjxl v0.7.0</c> <c>dct-inl.h</c> (including exact <c>FMA</c> butterfly rounding).
/// Uses <c>stackalloc</c> for transforms up to 32×32 and <see cref="ArrayPool{T}"/> above.
/// </summary>
internal static partial class JxlVarDctFastDct
{
    private const float Sqrt2 = 1.41421356237f;

    // WcMultipliers<N>[i] = 1 / (2 * cos((i + 0.5) * pi / N)) for i in 0..N/2-1 (libjxl dct_scales.h).
    private static readonly float[][] WcMult = BuildWcMultipliers();

    internal static readonly float Wc4_0 = WcMult[4][0];
    internal static readonly float Wc4_1 = WcMult[4][1];

    internal static readonly float Wc8_0 = WcMult[8][0];
    internal static readonly float Wc8_1 = WcMult[8][1];
    internal static readonly float Wc8_2 = WcMult[8][2];
    internal static readonly float Wc8_3 = WcMult[8][3];
    internal static readonly float[] WcMult16 = WcMult[16];

    private static Vector256<float> VSqrt2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Sqrt2); }
    private static Vector256<float> VWc4_0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc4_0); }
    private static Vector256<float> VWc4_1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc4_1); }
    private static Vector256<float> VWc8_0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc8_0); }
    private static Vector256<float> VWc8_1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc8_1); }
    private static Vector256<float> VWc8_2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc8_2); }
    private static Vector256<float> VWc8_3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(Wc8_3); }

    private static float[][] BuildWcMultipliers()
    {
        var table = new float[257][];
        for (int n = 4; n <= 256; n <<= 1)
        {
            int half = n >> 1;
            float[] m = new float[half];
            for (int i = 0; i < half; i++)
                m[i] = (float)(1.0 / (2.0 * Math.Cos((i + 0.5) * Math.PI / n)));
            table[n] = m;
        }
        return table;
    }

    /// <summary>Zero-alloc general scaled forward DCT matching <c>libjxl ComputeScaledDCT&lt;ROWS,COLS&gt;</c>.</summary>
    public static void ComputeScaledDct(int rows, int cols, ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        if (rows == 8 && cols == 8)
        {
            ComputeScaledDct8x8(src, srcStride, dst);
            return;
        }
        if (rows == 16 && cols == 16)
        {
            ComputeScaledDct16x16(src, srcStride, dst);
            return;
        }

        int total = rows * cols;
        int maxDim = Math.Max(rows, cols);
        if (total <= 1024)
        {
            Span<float> work = stackalloc float[total];
            Span<float> colBuf = stackalloc float[maxDim];
            Span<float> scratch = stackalloc float[maxDim * 2];
            ComputeScaledDctCore(rows, cols, src, srcStride, dst, work, colBuf, scratch);
            return;
        }

        float[] rentedWork = ArrayPool<float>.Shared.Rent(total);
        float[] rentedCol = ArrayPool<float>.Shared.Rent(maxDim);
        float[] rentedScratch = ArrayPool<float>.Shared.Rent(maxDim * 2);
        try
        {
            ComputeScaledDctCore(
                rows, cols, src, srcStride, dst,
                rentedWork.AsSpan(0, total),
                rentedCol.AsSpan(0, maxDim),
                rentedScratch.AsSpan(0, maxDim * 2));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rentedScratch);
            ArrayPool<float>.Shared.Return(rentedCol);
            ArrayPool<float>.Shared.Return(rentedWork);
        }
    }

    /// <summary>Zero-alloc general scaled inverse DCT matching <c>libjxl ComputeScaledIDCT&lt;ROWS,COLS&gt;</c>.</summary>
    public static void ComputeScaledIdct(int rows, int cols, ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        if (rows == 8 && cols == 8)
        {
            ComputeScaledIdct8x8(src, dst, dstStride);
            return;
        }
        if (rows == 16 && cols == 16)
        {
            ComputeScaledIdct16x16(src, dst, dstStride);
            return;
        }
        if ((Avx512F.IsSupported || (Avx.IsSupported && Fma.IsSupported)) && ((rows - 1) * dstStride) + cols <= dst.Length)
        {
            if (rows == 8 && cols == 16) { ComputeScaledIdct8x16Simd(src, dst, dstStride); return; }
            if (rows == 16 && cols == 8) { ComputeScaledIdct16x8Simd(src, dst, dstStride); return; }
            if (rows == 32 && cols == 32) { ComputeScaledIdct32x32Simd(src, dst, dstStride); return; }
            if (rows == 16 && cols == 32) { ComputeScaledIdct16x32Simd(src, dst, dstStride); return; }
            if (rows == 32 && cols == 16) { ComputeScaledIdct32x16Simd(src, dst, dstStride); return; }
        }

        int total = rows * cols;
        int maxDim = Math.Max(rows, cols);
        if (total <= 1024)
        {
            Span<float> work = stackalloc float[total];
            Span<float> colBuf = stackalloc float[maxDim];
            Span<float> scratch = stackalloc float[maxDim * 2];
            ComputeScaledIdctCore(rows, cols, src, dst, dstStride, work, colBuf, scratch);
            return;
        }

        float[] rentedWork = ArrayPool<float>.Shared.Rent(total);
        float[] rentedCol = ArrayPool<float>.Shared.Rent(maxDim);
        float[] rentedScratch = ArrayPool<float>.Shared.Rent(maxDim * 2);
        try
        {
            ComputeScaledIdctCore(
                rows, cols, src, dst, dstStride,
                rentedWork.AsSpan(0, total),
                rentedCol.AsSpan(0, maxDim),
                rentedScratch.AsSpan(0, maxDim * 2));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rentedScratch);
            ArrayPool<float>.Shared.Return(rentedCol);
            ArrayPool<float>.Shared.Return(rentedWork);
        }
    }

    /// <summary>Zero-alloc specialized 8×8 scaled IDCT (transposed CoefficientLayout input).</summary>
    public static void ComputeScaledIdct8x8(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        if (src.Length < 64 || dstStride < 8 || dst.Length < (7 * dstStride) + 8)
            throw new ArgumentException("Destination or source span too small for 8x8 IDCT.", nameof(dst));

        if (Avx.IsSupported && Fma.IsSupported)
        {
            ref float srcRef = ref MemoryMarshal.GetReference(src);
            Vector256<float> r0 = Vector256.LoadUnsafe(ref srcRef, 0);
            Vector256<float> r1 = Vector256.LoadUnsafe(ref srcRef, 8);
            Vector256<float> r2 = Vector256.LoadUnsafe(ref srcRef, 16);
            Vector256<float> r3 = Vector256.LoadUnsafe(ref srcRef, 24);
            Vector256<float> r4 = Vector256.LoadUnsafe(ref srcRef, 32);
            Vector256<float> r5 = Vector256.LoadUnsafe(ref srcRef, 40);
            Vector256<float> r6 = Vector256.LoadUnsafe(ref srcRef, 48);
            Vector256<float> r7 = Vector256.LoadUnsafe(ref srcRef, 56);

            Idct8RegsAvx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Transpose8x8Avx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Idct8RegsAvx(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint d = (nuint)dstStride;
            r0.StoreUnsafe(ref dstRef, 0 * d);
            r1.StoreUnsafe(ref dstRef, 1 * d);
            r2.StoreUnsafe(ref dstRef, 2 * d);
            r3.StoreUnsafe(ref dstRef, 3 * d);
            r4.StoreUnsafe(ref dstRef, 4 * d);
            r5.StoreUnsafe(ref dstRef, 5 * d);
            r6.StoreUnsafe(ref dstRef, 6 * d);
            r7.StoreUnsafe(ref dstRef, 7 * d);
            return;
        }
        if (Vector128.IsHardwareAccelerated)
        {
            ComputeScaledIdct8x8Vector128(src, dst, dstStride);
            return;
        }

        Span<float> work = stackalloc float[64];
        for (int y = 0; y < 8; y++)
            Idct1D_8(src[y..], 8, work.Slice(y * 8, 8), 1);

        Span<float> colBuf = stackalloc float[8];
        for (int x = 0; x < 8; x++)
        {
            Idct1D_8(work[x..], 8, colBuf, 1);
            for (int y = 0; y < 8; y++)
                dst[(y * dstStride) + x] = colBuf[y];
        }
    }

    /// <summary>Zero-alloc specialized 16×16 scaled IDCT (transposed CoefficientLayout input).</summary>
    public static void ComputeScaledIdct16x16(ReadOnlySpan<float> src, Span<float> dst, int dstStride)
    {
        if (src.Length < 256 || dstStride < 16 || dst.Length < (15 * dstStride) + 16)
            throw new ArgumentException("Destination or source span too small for 16x16 IDCT.", nameof(dst));

        Span<float> work = stackalloc float[256];
        if (Avx512F.IsSupported)
        {
            Idct16ColumnsAvx512(src, 16, work, 16);
            Transpose16x16InPlaceAvx(work);
            Idct16ColumnsAvx512(work, 16, dst, dstStride);
            return;
        }
        if (Avx.IsSupported && Fma.IsSupported)
        {
            Idct16ColumnsAvx(src, 16, work, 16);
            Idct16ColumnsAvx(src[8..], 16, work[8..], 16);
            Transpose16x16InPlaceAvx(work);
            Idct16ColumnsAvx(work, 16, dst, dstStride);
            Idct16ColumnsAvx(work[8..], 16, dst[8..], dstStride);
            return;
        }
        if (Vector128.IsHardwareAccelerated)
        {
            ComputeScaledIdct16x16Vector128(src, dst, dstStride);
            return;
        }

        for (int y = 0; y < 16; y++)
            Idct1D_16(src[y..], 16, work.Slice(y * 16, 16), 1);

        Span<float> colBuf = stackalloc float[16];
        for (int x = 0; x < 16; x++)
        {
            Idct1D_16(work[x..], 16, colBuf, 1);
            for (int y = 0; y < 16; y++)
                dst[(y * dstStride) + x] = colBuf[y];
        }
    }

    /// <summary>Zero-alloc specialized 8×8 scaled forward DCT (transposed CoefficientLayout output).</summary>
    public static void ComputeScaledDct8x8(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        if (Avx.IsSupported && Fma.IsSupported)
        {
            JxlVarDctFastDctForward.ComputeScaledDct8x8Avx(src, srcStride, dst);
            return;
        }
        if (Vector128.IsHardwareAccelerated)
        {
            JxlVarDctFastDctForward.ComputeScaledDct8x8Vector128(src, srcStride, dst);
            return;
        }

        const float inv8 = 1f / 8f;
        Span<float> work = stackalloc float[64];
        Span<float> buf = stackalloc float[8];

        for (int x = 0; x < 8; x++)
        {
            for (int y = 0; y < 8; y++)
                buf[y] = src[(y * srcStride) + x];
            Dct1DUnscaled_8(buf);
            for (int y = 0; y < 8; y++)
                work[(y * 8) + x] = buf[y] * inv8;
        }

        for (int y = 0; y < 8; y++)
        {
            int rowOff = y * 8;
            work.Slice(rowOff, 8).CopyTo(buf);
            Dct1DUnscaled_8(buf);
            for (int x = 0; x < 8; x++)
                dst[(x * 8) + y] = buf[x] * inv8;
        }
    }

    /// <summary>Zero-alloc specialized 16×16 scaled forward DCT (transposed CoefficientLayout output).</summary>
    public static void ComputeScaledDct16x16(ReadOnlySpan<float> src, int srcStride, Span<float> dst)
    {
        if (Avx.IsSupported && Fma.IsSupported)
        {
            JxlVarDctFastDctForward.ComputeScaledDct16x16Avx(src, srcStride, dst);
            return;
        }
        if (Vector128.IsHardwareAccelerated)
        {
            JxlVarDctFastDctForward.ComputeScaledDct16x16Vector128(src, srcStride, dst);
            return;
        }

        const float inv16 = 1f / 16f;
        Span<float> work = stackalloc float[256];
        Span<float> buf = stackalloc float[16];

        for (int x = 0; x < 16; x++)
        {
            for (int y = 0; y < 16; y++)
                buf[y] = src[(y * srcStride) + x];
            Dct1DUnscaled_16(buf);
            for (int y = 0; y < 16; y++)
                work[(y * 16) + x] = buf[y] * inv16;
        }

        for (int y = 0; y < 16; y++)
        {
            int rowOff = y * 16;
            work.Slice(rowOff, 16).CopyTo(buf);
            Dct1DUnscaled_16(buf);
            for (int x = 0; x < 16; x++)
                dst[(x * 16) + y] = buf[x] * inv16;
        }
    }

    private static void ComputeScaledDctCore(
        int rows, int cols, ReadOnlySpan<float> src, int srcStride, Span<float> dst,
        Span<float> work, Span<float> colBuf, Span<float> scratch)
    {
        float invRows = 1f / rows;
        float invCols = 1f / cols;

        for (int x = 0; x < cols; x++)
        {
            for (int y = 0; y < rows; y++)
                colBuf[y] = src[(y * srcStride) + x];
            Dct1DUnscaled(colBuf[..rows], rows, scratch);
            for (int y = 0; y < rows; y++)
                work[(y * cols) + x] = colBuf[y] * invRows;
        }

        if (rows < cols)
        {
            for (int y = 0; y < rows; y++)
            {
                int rowOff = y * cols;
                work.Slice(rowOff, cols).CopyTo(colBuf);
                Dct1DUnscaled(colBuf[..cols], cols, scratch);
                for (int x = 0; x < cols; x++)
                    dst[rowOff + x] = colBuf[x] * invCols;
            }
        }
        else
        {
            for (int y = 0; y < rows; y++)
            {
                int rowOff = y * cols;
                work.Slice(rowOff, cols).CopyTo(colBuf);
                Dct1DUnscaled(colBuf[..cols], cols, scratch);
                for (int x = 0; x < cols; x++)
                    dst[(x * rows) + y] = colBuf[x] * invCols;
            }
        }
    }

    internal static void ComputeScaledIdctCore(
        int rows, int cols, ReadOnlySpan<float> src, Span<float> dst, int dstStride,
        Span<float> work, Span<float> colBuf, Span<float> scratch)
    {
        if (rows < cols)
        {
            for (int y = 0; y < rows; y++)
                Idct1D(src.Slice(y * cols, cols), 1, work.Slice(y * cols, cols), 1, cols, scratch);
        }
        else
        {
            for (int y = 0; y < rows; y++)
            {
                Idct1D(src[y..], rows, colBuf[..cols], 1, cols, scratch);
                colBuf[..cols].CopyTo(work.Slice(y * cols, cols));
            }
        }

        for (int x = 0; x < cols; x++)
        {
            Idct1D(work[x..], cols, colBuf[..rows], 1, rows, scratch);
            for (int y = 0; y < rows; y++)
            {
                int off = (y * dstStride) + x;
                if ((uint)off < (uint)dst.Length)
                    dst[off] = colBuf[y];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose8x8Avx(
        ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        Vector256<float> t0 = Avx.UnpackLow(r0, r1);
        Vector256<float> t1 = Avx.UnpackHigh(r0, r1);
        Vector256<float> t2 = Avx.UnpackLow(r2, r3);
        Vector256<float> t3 = Avx.UnpackHigh(r2, r3);
        Vector256<float> t4 = Avx.UnpackLow(r4, r5);
        Vector256<float> t5 = Avx.UnpackHigh(r4, r5);
        Vector256<float> t6 = Avx.UnpackLow(r6, r7);
        Vector256<float> t7 = Avx.UnpackHigh(r6, r7);

        Vector256<float> u0 = Avx.Shuffle(t0, t2, 0x44);
        Vector256<float> u1 = Avx.Shuffle(t0, t2, 0xEE);
        Vector256<float> u2 = Avx.Shuffle(t1, t3, 0x44);
        Vector256<float> u3 = Avx.Shuffle(t1, t3, 0xEE);
        Vector256<float> u4 = Avx.Shuffle(t4, t6, 0x44);
        Vector256<float> u5 = Avx.Shuffle(t4, t6, 0xEE);
        Vector256<float> u6 = Avx.Shuffle(t5, t7, 0x44);
        Vector256<float> u7 = Avx.Shuffle(t5, t7, 0xEE);

        r0 = Avx.Permute2x128(u0, u4, 0x20);
        r1 = Avx.Permute2x128(u1, u5, 0x20);
        r2 = Avx.Permute2x128(u2, u6, 0x20);
        r3 = Avx.Permute2x128(u3, u7, 0x20);
        r4 = Avx.Permute2x128(u0, u4, 0x31);
        r5 = Avx.Permute2x128(u1, u5, 0x31);
        r6 = Avx.Permute2x128(u2, u6, 0x31);
        r7 = Avx.Permute2x128(u3, u7, 0x31);
    }

    internal static void Transpose16x16InPlaceAvx(Span<float> m)
    {
        ref float r = ref MemoryMarshal.GetReference(m);
        // Top-left 8x8 in-place
        {
            Vector256<float> a0 = Vector256.LoadUnsafe(ref r, 0 * 16), a1 = Vector256.LoadUnsafe(ref r, 1 * 16);
            Vector256<float> a2 = Vector256.LoadUnsafe(ref r, 2 * 16), a3 = Vector256.LoadUnsafe(ref r, 3 * 16);
            Vector256<float> a4 = Vector256.LoadUnsafe(ref r, 4 * 16), a5 = Vector256.LoadUnsafe(ref r, 5 * 16);
            Vector256<float> a6 = Vector256.LoadUnsafe(ref r, 6 * 16), a7 = Vector256.LoadUnsafe(ref r, 7 * 16);
            Transpose8x8Avx(ref a0, ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7);
            a0.StoreUnsafe(ref r, 0 * 16); a1.StoreUnsafe(ref r, 1 * 16);
            a2.StoreUnsafe(ref r, 2 * 16); a3.StoreUnsafe(ref r, 3 * 16);
            a4.StoreUnsafe(ref r, 4 * 16); a5.StoreUnsafe(ref r, 5 * 16);
            a6.StoreUnsafe(ref r, 6 * 16); a7.StoreUnsafe(ref r, 7 * 16);
        }
        // Bottom-right 8x8 in-place
        {
            ref float br = ref Unsafe.Add(ref r, (8 * 16) + 8);
            Vector256<float> a0 = Vector256.LoadUnsafe(ref br, 0 * 16), a1 = Vector256.LoadUnsafe(ref br, 1 * 16);
            Vector256<float> a2 = Vector256.LoadUnsafe(ref br, 2 * 16), a3 = Vector256.LoadUnsafe(ref br, 3 * 16);
            Vector256<float> a4 = Vector256.LoadUnsafe(ref br, 4 * 16), a5 = Vector256.LoadUnsafe(ref br, 5 * 16);
            Vector256<float> a6 = Vector256.LoadUnsafe(ref br, 6 * 16), a7 = Vector256.LoadUnsafe(ref br, 7 * 16);
            Transpose8x8Avx(ref a0, ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7);
            a0.StoreUnsafe(ref br, 0 * 16); a1.StoreUnsafe(ref br, 1 * 16);
            a2.StoreUnsafe(ref br, 2 * 16); a3.StoreUnsafe(ref br, 3 * 16);
            a4.StoreUnsafe(ref br, 4 * 16); a5.StoreUnsafe(ref br, 5 * 16);
            a6.StoreUnsafe(ref br, 6 * 16); a7.StoreUnsafe(ref br, 7 * 16);
        }
        // Swap & transpose top-right and bottom-left 8x8 blocks
        {
            ref float tr = ref Unsafe.Add(ref r, 8);
            ref float bl = ref Unsafe.Add(ref r, 8 * 16);
            Vector256<float> t0 = Vector256.LoadUnsafe(ref tr, 0 * 16), t1 = Vector256.LoadUnsafe(ref tr, 1 * 16);
            Vector256<float> t2 = Vector256.LoadUnsafe(ref tr, 2 * 16), t3 = Vector256.LoadUnsafe(ref tr, 3 * 16);
            Vector256<float> t4 = Vector256.LoadUnsafe(ref tr, 4 * 16), t5 = Vector256.LoadUnsafe(ref tr, 5 * 16);
            Vector256<float> t6 = Vector256.LoadUnsafe(ref tr, 6 * 16), t7 = Vector256.LoadUnsafe(ref tr, 7 * 16);
            Vector256<float> b0 = Vector256.LoadUnsafe(ref bl, 0 * 16), b1 = Vector256.LoadUnsafe(ref bl, 1 * 16);
            Vector256<float> b2 = Vector256.LoadUnsafe(ref bl, 2 * 16), b3 = Vector256.LoadUnsafe(ref bl, 3 * 16);
            Vector256<float> b4 = Vector256.LoadUnsafe(ref bl, 4 * 16), b5 = Vector256.LoadUnsafe(ref bl, 5 * 16);
            Vector256<float> b6 = Vector256.LoadUnsafe(ref bl, 6 * 16), b7 = Vector256.LoadUnsafe(ref bl, 7 * 16);
            Transpose8x8Avx(ref t0, ref t1, ref t2, ref t3, ref t4, ref t5, ref t6, ref t7);
            Transpose8x8Avx(ref b0, ref b1, ref b2, ref b3, ref b4, ref b5, ref b6, ref b7);
            t0.StoreUnsafe(ref bl, 0 * 16); t1.StoreUnsafe(ref bl, 1 * 16);
            t2.StoreUnsafe(ref bl, 2 * 16); t3.StoreUnsafe(ref bl, 3 * 16);
            t4.StoreUnsafe(ref bl, 4 * 16); t5.StoreUnsafe(ref bl, 5 * 16);
            t6.StoreUnsafe(ref bl, 6 * 16); t7.StoreUnsafe(ref bl, 7 * 16);
            b0.StoreUnsafe(ref tr, 0 * 16); b1.StoreUnsafe(ref tr, 1 * 16);
            b2.StoreUnsafe(ref tr, 2 * 16); b3.StoreUnsafe(ref tr, 3 * 16);
            b4.StoreUnsafe(ref tr, 4 * 16); b5.StoreUnsafe(ref tr, 5 * 16);
            b6.StoreUnsafe(ref tr, 6 * 16); b7.StoreUnsafe(ref tr, 7 * 16);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct8RegsAvx(
        ref Vector256<float> s0, ref Vector256<float> s1, ref Vector256<float> s2, ref Vector256<float> s3,
        ref Vector256<float> s4, ref Vector256<float> s5, ref Vector256<float> s6, ref Vector256<float> s7)
    {
        // Even IDCT4: [s0, s2, s4, s6]
        Vector256<float> e0 = s0 + s4;
        Vector256<float> e1 = s0 - s4;
        Vector256<float> e3 = s6 + s2;
        Vector256<float> e2 = s2 * VSqrt2;
        Vector256<float> es23 = e2 + e3;
        Vector256<float> ed23 = e2 - e3;
        Vector256<float> ev0 = Fma.MultiplyAdd(VWc4_0, es23, e0);
        Vector256<float> ev1 = Fma.MultiplyAdd(VWc4_1, ed23, e1);
        Vector256<float> ev2 = Fma.MultiplyAddNegated(VWc4_1, ed23, e1);
        Vector256<float> ev3 = Fma.MultiplyAddNegated(VWc4_0, es23, e0);

        // Odd cumsum + IDCT4: [s1, s3, s5, s7]
        Vector256<float> o3 = s7 + s5;
        Vector256<float> o2 = s5 + s3;
        Vector256<float> o1 = s3 + s1;
        Vector256<float> o0 = s1 * VSqrt2;
        Vector256<float> oe0 = o0 + o2;
        Vector256<float> oe1 = o0 - o2;
        Vector256<float> oo3 = o3 + o1;
        Vector256<float> oo2 = o1 * VSqrt2;
        Vector256<float> os23 = oo2 + oo3;
        Vector256<float> od23 = oo2 - oo3;
        Vector256<float> od0 = Fma.MultiplyAdd(VWc4_0, os23, oe0);
        Vector256<float> od1 = Fma.MultiplyAdd(VWc4_1, od23, oe1);
        Vector256<float> od2 = Fma.MultiplyAddNegated(VWc4_1, od23, oe1);
        Vector256<float> od3 = Fma.MultiplyAddNegated(VWc4_0, os23, oe0);

        s0 = Fma.MultiplyAdd(VWc8_0, od0, ev0);
        s7 = Fma.MultiplyAddNegated(VWc8_0, od0, ev0);
        s1 = Fma.MultiplyAdd(VWc8_1, od1, ev1);
        s6 = Fma.MultiplyAddNegated(VWc8_1, od1, ev1);
        s2 = Fma.MultiplyAdd(VWc8_2, od2, ev2);
        s5 = Fma.MultiplyAddNegated(VWc8_2, od2, ev2);
        s3 = Fma.MultiplyAdd(VWc8_3, od3, ev3);
        s4 = Fma.MultiplyAddNegated(VWc8_3, od3, ev3);
    }

    private static void Idct16ColumnsAvx(ReadOnlySpan<float> work, int workStride, Span<float> dst, int dstStride)
    {
        ref float wRef = ref MemoryMarshal.GetReference(work);
        ref float dRef = ref MemoryMarshal.GetReference(dst);
        nuint ws = (nuint)workStride;
        nuint ds = (nuint)dstStride;

        Vector256<float> e0 = Vector256.LoadUnsafe(ref wRef, 0 * ws), o0 = Vector256.LoadUnsafe(ref wRef, 1 * ws);
        Vector256<float> e1 = Vector256.LoadUnsafe(ref wRef, 2 * ws), o1 = Vector256.LoadUnsafe(ref wRef, 3 * ws);
        Vector256<float> e2 = Vector256.LoadUnsafe(ref wRef, 4 * ws), o2 = Vector256.LoadUnsafe(ref wRef, 5 * ws);
        Vector256<float> e3 = Vector256.LoadUnsafe(ref wRef, 6 * ws), o3 = Vector256.LoadUnsafe(ref wRef, 7 * ws);
        Vector256<float> e4 = Vector256.LoadUnsafe(ref wRef, 8 * ws), o4 = Vector256.LoadUnsafe(ref wRef, 9 * ws);
        Vector256<float> e5 = Vector256.LoadUnsafe(ref wRef, 10 * ws), o5 = Vector256.LoadUnsafe(ref wRef, 11 * ws);
        Vector256<float> e6 = Vector256.LoadUnsafe(ref wRef, 12 * ws), o6 = Vector256.LoadUnsafe(ref wRef, 13 * ws);
        Vector256<float> e7 = Vector256.LoadUnsafe(ref wRef, 14 * ws), o7 = Vector256.LoadUnsafe(ref wRef, 15 * ws);

        Idct8RegsAvx(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7);
        o7 += o6; o6 += o5; o5 += o4; o4 += o3; o3 += o2; o2 += o1; o1 += o0;
        o0 *= VSqrt2;
        Idct8RegsAvx(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7);

        float[] wc = WcMult[16];
        Vector256<float> m;
        m = Vector256.Create(wc[0]); Fma.MultiplyAdd(m, o0, e0).StoreUnsafe(ref dRef, 0 * ds); Fma.MultiplyAddNegated(m, o0, e0).StoreUnsafe(ref dRef, 15 * ds);
        m = Vector256.Create(wc[1]); Fma.MultiplyAdd(m, o1, e1).StoreUnsafe(ref dRef, 1 * ds); Fma.MultiplyAddNegated(m, o1, e1).StoreUnsafe(ref dRef, 14 * ds);
        m = Vector256.Create(wc[2]); Fma.MultiplyAdd(m, o2, e2).StoreUnsafe(ref dRef, 2 * ds); Fma.MultiplyAddNegated(m, o2, e2).StoreUnsafe(ref dRef, 13 * ds);
        m = Vector256.Create(wc[3]); Fma.MultiplyAdd(m, o3, e3).StoreUnsafe(ref dRef, 3 * ds); Fma.MultiplyAddNegated(m, o3, e3).StoreUnsafe(ref dRef, 12 * ds);
        m = Vector256.Create(wc[4]); Fma.MultiplyAdd(m, o4, e4).StoreUnsafe(ref dRef, 4 * ds); Fma.MultiplyAddNegated(m, o4, e4).StoreUnsafe(ref dRef, 11 * ds);
        m = Vector256.Create(wc[5]); Fma.MultiplyAdd(m, o5, e5).StoreUnsafe(ref dRef, 5 * ds); Fma.MultiplyAddNegated(m, o5, e5).StoreUnsafe(ref dRef, 10 * ds);
        m = Vector256.Create(wc[6]); Fma.MultiplyAdd(m, o6, e6).StoreUnsafe(ref dRef, 6 * ds); Fma.MultiplyAddNegated(m, o6, e6).StoreUnsafe(ref dRef, 9 * ds);
        m = Vector256.Create(wc[7]); Fma.MultiplyAdd(m, o7, e7).StoreUnsafe(ref dRef, 7 * ds); Fma.MultiplyAddNegated(m, o7, e7).StoreUnsafe(ref dRef, 8 * ds);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct1D_4(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        float s0 = src[0];
        float s1 = src[srcStride];
        float s2 = src[2 * srcStride];
        float s3 = src[3 * srcStride];
        float e0 = s0 + s2;
        float e1 = s0 - s2;
        float o1 = s3 + s1;
        float o0 = s1 * Sqrt2;
        float s23 = o0 + o1;
        float d23 = o0 - o1;
        dst[0] = MathF.FusedMultiplyAdd(Wc4_0, s23, e0);
        dst[3 * dstStride] = MathF.FusedMultiplyAdd(-Wc4_0, s23, e0);
        dst[dstStride] = MathF.FusedMultiplyAdd(Wc4_1, d23, e1);
        dst[2 * dstStride] = MathF.FusedMultiplyAdd(-Wc4_1, d23, e1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct1D_8(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        float s0 = src[0];
        float s1 = src[1 * srcStride];
        float s2 = src[2 * srcStride];
        float s3 = src[3 * srcStride];
        float s4 = src[4 * srcStride];
        float s5 = src[5 * srcStride];
        float s6 = src[6 * srcStride];
        float s7 = src[7 * srcStride];

        float e0 = s0 + s4;
        float e1 = s0 - s4;
        float e3 = s6 + s2;
        float e2 = s2 * Sqrt2;
        float es23 = e2 + e3;
        float ed23 = e2 - e3;
        float ev0 = MathF.FusedMultiplyAdd(Wc4_0, es23, e0);
        float ev1 = MathF.FusedMultiplyAdd(Wc4_1, ed23, e1);
        float ev2 = MathF.FusedMultiplyAdd(-Wc4_1, ed23, e1);
        float ev3 = MathF.FusedMultiplyAdd(-Wc4_0, es23, e0);

        float o3 = s7 + s5;
        float o2 = s5 + s3;
        float o1 = s3 + s1;
        float o0 = s1 * Sqrt2;
        float oe0 = o0 + o2;
        float oe1 = o0 - o2;
        float oo3 = o3 + o1;
        float oo2 = o1 * Sqrt2;
        float os23 = oo2 + oo3;
        float od23 = oo2 - oo3;
        float od0 = MathF.FusedMultiplyAdd(Wc4_0, os23, oe0);
        float od1 = MathF.FusedMultiplyAdd(Wc4_1, od23, oe1);
        float od2 = MathF.FusedMultiplyAdd(-Wc4_1, od23, oe1);
        float od3 = MathF.FusedMultiplyAdd(-Wc4_0, os23, oe0);

        dst[0] = MathF.FusedMultiplyAdd(Wc8_0, od0, ev0);
        dst[7 * dstStride] = MathF.FusedMultiplyAdd(-Wc8_0, od0, ev0);
        dst[1 * dstStride] = MathF.FusedMultiplyAdd(Wc8_1, od1, ev1);
        dst[6 * dstStride] = MathF.FusedMultiplyAdd(-Wc8_1, od1, ev1);
        dst[2 * dstStride] = MathF.FusedMultiplyAdd(Wc8_2, od2, ev2);
        dst[5 * dstStride] = MathF.FusedMultiplyAdd(-Wc8_2, od2, ev2);
        dst[3 * dstStride] = MathF.FusedMultiplyAdd(Wc8_3, od3, ev3);
        dst[4 * dstStride] = MathF.FusedMultiplyAdd(-Wc8_3, od3, ev3);
    }

    private static void Idct1D_16(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride)
    {
        Span<float> tmp = stackalloc float[16];
        for (int i = 0; i < 8; i++)
        {
            tmp[i] = src[2 * i * srcStride];
            tmp[8 + i] = src[((2 * i) + 1) * srcStride];
        }
        Idct1D_8(tmp[..8], 1, tmp[..8], 1);
        for (int i = 7; i > 0; i--)
            tmp[8 + i] += tmp[8 + i - 1];
        tmp[8] *= Sqrt2;
        Idct1D_8(tmp[8..], 1, tmp[8..], 1);

        float[] wc = WcMult[16];
        for (int i = 0; i < 8; i++)
        {
            float m = wc[i];
            float v1 = tmp[i];
            float v2 = tmp[8 + i];
            dst[i * dstStride] = MathF.FusedMultiplyAdd(m, v2, v1);
            dst[(15 - i) * dstStride] = MathF.FusedMultiplyAdd(-m, v2, v1);
        }
    }

    private static void Idct1D(
        ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride, int n, Span<float> scratch)
    {
        if (n <= 1) { dst[0] = src[0]; return; }
        if (n == 2)
        {
            float a = src[0];
            float b = src[srcStride];
            dst[0] = a + b;
            dst[dstStride] = a - b;
            return;
        }
        if (n == 4) { Idct1D_4(src, srcStride, dst, dstStride); return; }
        if (n == 8) { Idct1D_8(src, srcStride, dst, dstStride); return; }
        if (n == 16) { Idct1D_16(src, srcStride, dst, dstStride); return; }

        int h = n >> 1;
        Span<float> tmp = scratch[..n];
        Span<float> nextScratch = scratch[n..];
        for (int i = 0; i < h; i++)
        {
            tmp[i] = src[2 * i * srcStride];
            tmp[h + i] = src[((2 * i) + 1) * srcStride];
        }
        Idct1D(tmp[..h], 1, tmp[..h], 1, h, nextScratch);
        for (int i = h - 1; i > 0; i--)
            tmp[h + i] += tmp[h + i - 1];
        tmp[h] *= Sqrt2;
        Idct1D(tmp[h..], 1, tmp[h..], 1, h, nextScratch);

        float[] wc = WcMult[n];
        for (int i = 0; i < h; i++)
        {
            float m = wc[i];
            float v1 = tmp[i];
            float v2 = tmp[h + i];
            dst[i * dstStride] = MathF.FusedMultiplyAdd(m, v2, v1);
            dst[(n - 1 - i) * dstStride] = MathF.FusedMultiplyAdd(-m, v2, v1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct1DUnscaled_4(Span<float> m)
    {
        float a0 = m[0] + m[3];
        float a1 = m[1] + m[2];
        float b0 = (m[0] - m[3]) * Wc4_0;
        float b1 = (m[1] - m[2]) * Wc4_1;
        float e0 = a0 + a1;
        float e1 = a0 - a1;
        float o0 = b0 + b1;
        float o1 = b0 - b1;
        m[0] = e0;
        m[1] = MathF.FusedMultiplyAdd(o0, Sqrt2, o1);
        m[2] = e1;
        m[3] = o1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct1DUnscaled_8(Span<float> m)
    {
        Span<float> e = stackalloc float[4];
        Span<float> o = stackalloc float[4];
        e[0] = m[0] + m[7];
        e[1] = m[1] + m[6];
        e[2] = m[2] + m[5];
        e[3] = m[3] + m[4];
        o[0] = (m[0] - m[7]) * Wc8_0;
        o[1] = (m[1] - m[6]) * Wc8_1;
        o[2] = (m[2] - m[5]) * Wc8_2;
        o[3] = (m[3] - m[4]) * Wc8_3;
        Dct1DUnscaled_4(e);
        Dct1DUnscaled_4(o);
        o[0] = MathF.FusedMultiplyAdd(o[0], Sqrt2, o[1]);
        o[1] += o[2];
        o[2] += o[3];
        m[0] = e[0]; m[1] = o[0];
        m[2] = e[1]; m[3] = o[1];
        m[4] = e[2]; m[5] = o[2];
        m[6] = e[3]; m[7] = o[3];
    }

    private static void Dct1DUnscaled_16(Span<float> m)
    {
        Span<float> e = stackalloc float[8];
        Span<float> o = stackalloc float[8];
        float[] wc = WcMult[16];
        for (int i = 0; i < 8; i++)
        {
            float a = m[i];
            float b = m[15 - i];
            e[i] = a + b;
            o[i] = (a - b) * wc[i];
        }
        Dct1DUnscaled_8(e);
        Dct1DUnscaled_8(o);
        o[0] = MathF.FusedMultiplyAdd(o[0], Sqrt2, o[1]);
        for (int i = 1; i < 7; i++)
            o[i] += o[i + 1];
        for (int i = 0; i < 8; i++)
        {
            m[2 * i] = e[i];
            m[(2 * i) + 1] = o[i];
        }
    }

    private static void Dct1DUnscaled(Span<float> mem, int n, Span<float> scratch)
    {
        if (n <= 1) return;
        if (n == 2)
        {
            float a = mem[0];
            float b = mem[1];
            mem[0] = a + b;
            mem[1] = a - b;
            return;
        }
        if (n == 4) { Dct1DUnscaled_4(mem); return; }
        if (n == 8) { Dct1DUnscaled_8(mem); return; }
        if (n == 16) { Dct1DUnscaled_16(mem); return; }

        int h = n >> 1;
        Span<float> tmp = scratch[..n];
        Span<float> nextScratch = scratch[n..];
        float[] wc = WcMult[n];
        for (int i = 0; i < h; i++)
        {
            float a = mem[i];
            float b = mem[n - 1 - i];
            tmp[i] = a + b;
            tmp[h + i] = (a - b) * wc[i];
        }
        Dct1DUnscaled(tmp[..h], h, nextScratch);
        Dct1DUnscaled(tmp[h..], h, nextScratch);
        tmp[h] = MathF.FusedMultiplyAdd(tmp[h], Sqrt2, tmp[h + 1]);
        for (int i = 1; i + 1 < h; i++)
            tmp[h + i] += tmp[h + i + 1];
        for (int i = 0; i < h; i++)
        {
            mem[2 * i] = tmp[i];
            mem[(2 * i) + 1] = tmp[h + i];
        }
    }
}
