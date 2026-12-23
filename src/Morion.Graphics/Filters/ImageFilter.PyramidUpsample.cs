using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    // ──────────────────────── AVX2 vpavgb (3/4, 1/4) 2× Upsample (Fused Unpremultiply) ────────────────────────

    private static bool UpsampleBilinear2x2(
        byte[] src, int sw, int sh, byte[] dst, int dw, int dh, bool unpremultiply)
    {
        int sStride = sw * 4;
        int dStride = dw * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && dw * dh >= 65536 && Environment.ProcessorCount > 1)
        {
            int workers = Math.Clamp(Environment.ProcessorCount >> 1, 2, 8);
            return UpsampleBilinear2x2Parallel(src, sw, sh, sStride, dst, dw, dh, dStride, unpremultiply, workers);
        }

        return UpsampleBilinear2x2Rows(src, sw, sh, sStride, dst, dw, dh, dStride, 0, dh, unpremultiply);
    }

    private static bool UpsampleBilinear2x2Parallel(
        byte[] src, int sw, int sh, int sStride, byte[] dst, int dw, int dh, int dStride, bool unpremultiply, int workers)
    {
        int chunk = (dh + workers - 1) / workers;
        int anyNonOpaque = 0;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(dh, y0 + chunk);
            if (y0 < y1 && UpsampleBilinear2x2Rows(src, sw, sh, sStride, dst, dw, dh, dStride, y0, y1, unpremultiply))
            {
                Interlocked.Exchange(ref anyNonOpaque, 1);
            }
        });
        return anyNonOpaque != 0;
    }

    private static bool UpsampleBilinear2x2Rows(
        byte[] src, int sw, int sh, int sStride,
        byte[] dst, int dw, int dh, int dStride,
        int y0, int y1, bool unpremultiply)
    {
        byte[]? vRented = sw > 1024 ? ArrayPool<byte>.Shared.Rent(sStride) : null;
        Span<byte> vRowSpan = vRented is null ? stackalloc byte[sStride] : vRented.AsSpan(0, sStride);
        try
        {
            ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
            ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
            ref byte vRowRef = ref MemoryMarshal.GetReference(vRowSpan);
            ref float lutRef = ref MemoryMarshal.GetArrayDataReference(UnpremulScale255);
            bool anyNonOpaque = false;
            bool oddH = (dh & 1) != 0;

            for (int y = y0; y < y1; y++)
            {
                int sy = y >> 1;
                int nbr;
                if (y == 0 || (oddH && y == dh - 1))
                {
                    nbr = sy;
                }
                else if ((y & 1) == 0)
                {
                    nbr = sy - 1;
                }
                else
                {
                    nbr = sy + 1 < sh ? sy + 1 : sh - 1;
                }

                ref byte sRowCur = ref Unsafe.Add(ref sBase, sy * sStride);
                ref byte dRow = ref Unsafe.Add(ref dBase, y * dStride);

                if (sy == nbr)
                {
                    UpsampleRowX2(ref sRowCur, sw, ref dRow, dw, unpremultiply, ref lutRef, ref anyNonOpaque);
                }
                else
                {
                    ref byte sRowNbr = ref Unsafe.Add(ref sBase, nbr * sStride);
                    BlendRowAvg31(ref sRowCur, ref sRowNbr, ref vRowRef, sStride);
                    UpsampleRowX2(ref vRowRef, sw, ref dRow, dw, unpremultiply, ref lutRef, ref anyNonOpaque);
                }
            }
            return anyNonOpaque;
        }
        finally
        {
            if (vRented is not null) ArrayPool<byte>.Shared.Return(vRented);
        }
    }

    private static bool UpsampleLinearX2(byte[] src, int sw, int h, byte[] dst, int dw, bool unpremultiply)
    {
        int sStride = sw * 4;
        int dStride = dw * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && dw * h >= 65536 && Environment.ProcessorCount > 1)
        {
            int workers = Math.Clamp(Environment.ProcessorCount >> 1, 2, 8);
            return UpsampleLinearX2Parallel(src, sw, h, sStride, dst, dw, dStride, unpremultiply, workers);
        }

        return UpsampleLinearX2Rows(src, sw, sStride, dst, dw, dStride, 0, h, unpremultiply);
    }

    private static bool UpsampleLinearX2Parallel(
        byte[] src, int sw, int h, int sStride, byte[] dst, int dw, int dStride, bool unpremultiply, int workers)
    {
        int chunk = (h + workers - 1) / workers;
        int anyNonOpaque = 0;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(h, y0 + chunk);
            if (y0 < y1 && UpsampleLinearX2Rows(src, sw, sStride, dst, dw, dStride, y0, y1, unpremultiply))
            {
                Interlocked.Exchange(ref anyNonOpaque, 1);
            }
        });
        return anyNonOpaque != 0;
    }

    private static bool UpsampleLinearX2Rows(
        byte[] src, int sw, int sStride, byte[] dst, int dw, int dStride, int y0, int y1, bool unpremultiply)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(UnpremulScale255);
        bool anyNonOpaque = false;

        for (int y = y0; y < y1; y++)
        {
            ref byte sRow = ref Unsafe.Add(ref sBase, y * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, y * dStride);
            UpsampleRowX2(ref sRow, sw, ref dRow, dw, unpremultiply, ref lutRef, ref anyNonOpaque);
        }
        return anyNonOpaque;
    }

    private static bool UpsampleLinearY2(byte[] src, int w, int sh, byte[] dst, int dh, bool unpremultiply)
    {
        int stride = w * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && w * dh >= 65536 && Environment.ProcessorCount > 1)
        {
            int workers = Math.Clamp(Environment.ProcessorCount >> 1, 2, 8);
            return UpsampleLinearY2Parallel(src, w, sh, stride, dst, dh, unpremultiply, workers);
        }

        return UpsampleLinearY2Rows(src, w, sh, stride, dst, dh, 0, dh, unpremultiply);
    }

    private static bool UpsampleLinearY2Parallel(
        byte[] src, int w, int sh, int stride, byte[] dst, int dh, bool unpremultiply, int workers)
    {
        int chunk = (dh + workers - 1) / workers;
        int anyNonOpaque = 0;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(dh, y0 + chunk);
            if (y0 < y1 && UpsampleLinearY2Rows(src, w, sh, stride, dst, dh, y0, y1, unpremultiply))
            {
                Interlocked.Exchange(ref anyNonOpaque, 1);
            }
        });
        return anyNonOpaque != 0;
    }

    private static bool UpsampleLinearY2Rows(
        byte[] src, int w, int sh, int stride, byte[] dst, int dh, int y0, int y1, bool unpremultiply)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(UnpremulScale255);
        bool anyNonOpaque = false;
        bool oddH = (dh & 1) != 0;
        bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported && stride >= 64;
        bool useAvx2 = !useAvx512 && Avx2.IsSupported && stride >= 32;

        Vector512<int> maskFF512 = unpremultiply && useAvx512 ? Vector512.Create(0xFF) : default;
        Vector512<float> v255_512 = unpremultiply && useAvx512 ? Vector512.Create(255f) : default;
        Vector512<float> vHalf512 = unpremultiply && useAvx512 ? Vector512.Create(0.5f) : default;
        Vector512<float> vZero512 = Vector512<float>.Zero;
        Vector512<float> vOne512 = unpremultiply && useAvx512 ? Vector512.Create(1f) : default;
        Vector512<uint> opaqueMask512 = unpremultiply && useAvx512 ? Vector512.Create(0xFF000000u) : default;
        Vector512<uint> opaqueAcc512 = opaqueMask512;

        Vector256<byte> rgbMask = unpremultiply && useAvx2 ? Vector256.Create(0x00FFFFFFu).AsByte() : default;
        Vector256<byte> alphaMask = unpremultiply && useAvx2 ? Vector256.Create(0xFF000000u).AsByte() : default;
        Vector256<byte> allFF = unpremultiply && useAvx2 ? Vector256.Create((byte)0xFF) : default;
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<int> maskFF = unpremultiply && useAvx2 ? Vector256.Create(0xFF) : default;
        Vector256<float> v255 = unpremultiply && useAvx2 ? Vector256.Create(255f) : default;
        Vector256<float> vTwo = unpremultiply && useAvx2 ? Vector256.Create(2f) : default;
        Vector256<float> vHalf = unpremultiply && useAvx2 ? Vector256.Create(0.5f) : default;
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vOne = unpremultiply && useAvx2 ? Vector256.Create(1f) : default;

        for (int y = y0; y < y1; y++)
        {
            int sy = y >> 1;
            int nbr;
            if (y == 0 || (oddH && y == dh - 1))
            {
                nbr = sy;
            }
            else if ((y & 1) == 0)
            {
                nbr = sy - 1;
            }
            else
            {
                nbr = sy + 1 < sh ? sy + 1 : sh - 1;
            }

            ref byte rCur = ref Unsafe.Add(ref sBase, sy * stride);
            ref byte rNbr = ref Unsafe.Add(ref sBase, nbr * stride);
            ref byte dRow = ref Unsafe.Add(ref dBase, y * stride);
            int i = 0;

            if (useAvx512)
            {
                for (; i + 64 <= stride; i += 64)
                {
                    Vector512<byte> cur = Vector512.LoadUnsafe(ref Unsafe.Add(ref rCur, i));
                    Vector512<byte> res = sy == nbr
                        ? cur
                        : Avx512BW.Average(cur, Avx512BW.Average(cur, Vector512.LoadUnsafe(ref Unsafe.Add(ref rNbr, i))));
                    if (unpremultiply)
                    {
                        res = Unpremul16Avx512(res, maskFF512, v255_512, vHalf512, vZero512, vOne512, ref opaqueAcc512);
                    }
                    res.StoreUnsafe(ref Unsafe.Add(ref dRow, i));
                }
            }
            else if (useAvx2)
            {
                for (; i + 32 <= stride; i += 32)
                {
                    Vector256<byte> cur = Vector256.LoadUnsafe(ref Unsafe.Add(ref rCur, i));
                    Vector256<byte> res = sy == nbr
                        ? cur
                        : Avx2.Average(cur, Avx2.Average(cur, Vector256.LoadUnsafe(ref Unsafe.Add(ref rNbr, i))));
                    if (unpremultiply)
                    {
                        res = Unpremul8Avx2(
                            res, rgbMask, alphaMask, allFF, zero, maskFF, v255, vTwo, vHalf, vZero, vOne, ref anyNonOpaque);
                    }
                    res.StoreUnsafe(ref Unsafe.Add(ref dRow, i));
                }
            }

            for (int x = i >> 2; x < w; x++)
            {
                int o = x << 2;
                ref byte d = ref Unsafe.Add(ref dRow, o);
                if (sy == nbr)
                {
                    Unsafe.WriteUnaligned(ref d, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rCur, o)));
                }
                else
                {
                    WriteAvg31Pixel(ref Unsafe.Add(ref rCur, o), ref Unsafe.Add(ref rNbr, o), ref d);
                }
                if (unpremultiply && Unsafe.Add(ref d, 3) < 255)
                {
                    anyNonOpaque = true;
                    UnpremulPixel(ref d, ref lutRef);
                }
            }
        }
        if (unpremultiply && useAvx512 && (opaqueAcc512 & opaqueMask512) != opaqueMask512)
        {
            anyNonOpaque = true;
        }
        return anyNonOpaque;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendRowAvg31(ref byte rCur, ref byte rNbr, ref byte dst, int byteCount)
    {
        int i = 0;
        if (Avx512BW.IsSupported && byteCount >= 64)
        {
            for (; i + 64 <= byteCount; i += 64)
            {
                Vector512<byte> cur = Vector512.LoadUnsafe(ref rCur, (nuint)i);
                Vector512<byte> nbr = Vector512.LoadUnsafe(ref rNbr, (nuint)i);
                Avx512BW.Average(cur, Avx512BW.Average(cur, nbr)).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= byteCount; i += 32)
            {
                Vector256<byte> cur = Vector256.LoadUnsafe(ref rCur, (nuint)i);
                Vector256<byte> nbr = Vector256.LoadUnsafe(ref rNbr, (nuint)i);
                Avx2.Average(cur, Avx2.Average(cur, nbr)).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        for (; i < byteCount; i++)
        {
            int c = Unsafe.Add(ref rCur, i);
            int n = Unsafe.Add(ref rNbr, i);
            Unsafe.Add(ref dst, i) = (byte)((c + ((c + n + 1) >> 1) + 1) >> 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpsampleRowX2(
        ref byte sRow, int sw, ref byte dRow, int dw,
        bool unpremultiply, ref float lutRef, ref bool anyNonOpaque)
    {
        // dx = 0: pixel 0 is exact s[0], pixel 1 is avg31(s[0], s[1])
        Unsafe.WriteUnaligned(ref dRow, Unsafe.ReadUnaligned<uint>(ref sRow));
        if (unpremultiply && Unsafe.Add(ref dRow, 3) < 255)
        {
            anyNonOpaque = true;
            UnpremulPixel(ref dRow, ref lutRef);
        }
        if (dw > 1)
        {
            ref byte d1 = ref Unsafe.Add(ref dRow, 4);
            WriteAvg31Pixel(ref sRow, ref Unsafe.Add(ref sRow, sw > 1 ? 4 : 0), ref d1);
            if (unpremultiply && Unsafe.Add(ref d1, 3) < 255)
            {
                anyNonOpaque = true;
                UnpremulPixel(ref d1, ref lutRef);
            }
        }

        int dx = 1;
        if (Avx512BW.IsSupported && Avx512F.IsSupported && sw >= 18)
        {
            Vector512<uint> idxLo = Vector512.Create(0u, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23);
            Vector512<uint> idxHi = Vector512.Create(8u, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31);
            int simdLimit = sw - 17;

            if (!unpremultiply)
            {
                for (; dx <= simdLimit; dx += 16)
                {
                    Vector512<byte> prev = Vector512.LoadUnsafe(ref sRow, (nuint)((dx - 1) << 2));
                    Vector512<byte> cur = Vector512.LoadUnsafe(ref sRow, (nuint)(dx << 2));
                    Vector512<byte> next = Vector512.LoadUnsafe(ref sRow, (nuint)((dx + 1) << 2));
                    Vector512<uint> even = Avx512BW.Average(cur, Avx512BW.Average(cur, prev)).AsUInt32();
                    Vector512<uint> odd = Avx512BW.Average(cur, Avx512BW.Average(cur, next)).AsUInt32();
                    nuint dOff = (nuint)(dx << 3);
                    Avx512F.PermuteVar16x32x2(even, idxLo, odd).AsByte().StoreUnsafe(ref dRow, dOff);
                    Avx512F.PermuteVar16x32x2(even, idxHi, odd).AsByte().StoreUnsafe(ref dRow, dOff + 64);
                }
            }
            else
            {
                Vector512<int> maskFF512 = Vector512.Create(0xFF);
                Vector512<float> v255_512 = Vector512.Create(255f);
                Vector512<float> vHalf512 = Vector512.Create(0.5f);
                Vector512<float> vZero512 = Vector512<float>.Zero;
                Vector512<float> vOne512 = Vector512.Create(1f);
                Vector512<uint> opaqueMask512 = Vector512.Create(0xFF000000u);
                Vector512<uint> opaqueAcc = opaqueMask512;

                for (; dx <= simdLimit; dx += 16)
                {
                    Vector512<byte> prev = Vector512.LoadUnsafe(ref sRow, (nuint)((dx - 1) << 2));
                    Vector512<byte> cur = Vector512.LoadUnsafe(ref sRow, (nuint)(dx << 2));
                    Vector512<byte> next = Vector512.LoadUnsafe(ref sRow, (nuint)((dx + 1) << 2));
                    Vector512<uint> even = Avx512BW.Average(cur, Avx512BW.Average(cur, prev)).AsUInt32();
                    Vector512<uint> odd = Avx512BW.Average(cur, Avx512BW.Average(cur, next)).AsUInt32();
                    Vector512<byte> out0 = Unpremul16Avx512(
                        Avx512F.PermuteVar16x32x2(even, idxLo, odd).AsByte(),
                        maskFF512, v255_512, vHalf512, vZero512, vOne512, ref opaqueAcc);
                    Vector512<byte> out1 = Unpremul16Avx512(
                        Avx512F.PermuteVar16x32x2(even, idxHi, odd).AsByte(),
                        maskFF512, v255_512, vHalf512, vZero512, vOne512, ref opaqueAcc);
                    nuint dOff = (nuint)(dx << 3);
                    out0.StoreUnsafe(ref dRow, dOff);
                    out1.StoreUnsafe(ref dRow, dOff + 64);
                }

                if ((opaqueAcc & opaqueMask512) != opaqueMask512)
                {
                    anyNonOpaque = true;
                }
            }
        }
        else if (Avx2.IsSupported && sw >= 10)
        {
            int simdLimit = sw - 9;
            if (!unpremultiply)
            {
                for (; dx <= simdLimit; dx += 8)
                {
                    Vector256<byte> prev = Vector256.LoadUnsafe(ref sRow, (nuint)((dx - 1) << 2));
                    Vector256<byte> cur = Vector256.LoadUnsafe(ref sRow, (nuint)(dx << 2));
                    Vector256<byte> next = Vector256.LoadUnsafe(ref sRow, (nuint)((dx + 1) << 2));
                    Vector256<uint> even = Avx2.Average(cur, Avx2.Average(cur, prev)).AsUInt32();
                    Vector256<uint> odd = Avx2.Average(cur, Avx2.Average(cur, next)).AsUInt32();
                    Vector256<uint> lo = Avx2.UnpackLow(even, odd);
                    Vector256<uint> hi = Avx2.UnpackHigh(even, odd);
                    nuint dOff = (nuint)(dx << 3);
                    Avx2.Permute2x128(lo, hi, 0x20).AsByte().StoreUnsafe(ref dRow, dOff);
                    Avx2.Permute2x128(lo, hi, 0x31).AsByte().StoreUnsafe(ref dRow, dOff + 32);
                }
            }
            else
            {
                Vector256<byte> rgbMask = Vector256.Create(0x00FFFFFFu).AsByte();
                Vector256<byte> alphaMask = Vector256.Create(0xFF000000u).AsByte();
                Vector256<byte> allFF = Vector256.Create((byte)0xFF);
                Vector256<byte> zero = Vector256<byte>.Zero;
                Vector256<int> maskFF = Vector256.Create(0xFF);
                Vector256<float> v255 = Vector256.Create(255f);
                Vector256<float> vTwo = Vector256.Create(2f);
                Vector256<float> vHalf = Vector256.Create(0.5f);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> vOne = Vector256.Create(1f);

                for (; dx <= simdLimit; dx += 8)
                {
                    Vector256<byte> prev = Vector256.LoadUnsafe(ref sRow, (nuint)((dx - 1) << 2));
                    Vector256<byte> cur = Vector256.LoadUnsafe(ref sRow, (nuint)(dx << 2));
                    Vector256<byte> next = Vector256.LoadUnsafe(ref sRow, (nuint)((dx + 1) << 2));
                    Vector256<uint> even = Avx2.Average(cur, Avx2.Average(cur, prev)).AsUInt32();
                    Vector256<uint> odd = Avx2.Average(cur, Avx2.Average(cur, next)).AsUInt32();
                    Vector256<uint> lo = Avx2.UnpackLow(even, odd);
                    Vector256<uint> hi = Avx2.UnpackHigh(even, odd);
                    Vector256<byte> out0 = Unpremul8Avx2(
                        Avx2.Permute2x128(lo, hi, 0x20).AsByte(),
                        rgbMask, alphaMask, allFF, zero, maskFF, v255, vTwo, vHalf, vZero, vOne, ref anyNonOpaque);
                    Vector256<byte> out1 = Unpremul8Avx2(
                        Avx2.Permute2x128(lo, hi, 0x31).AsByte(),
                        rgbMask, alphaMask, allFF, zero, maskFF, v255, vTwo, vHalf, vZero, vOne, ref anyNonOpaque);
                    nuint dOff = (nuint)(dx << 3);
                    out0.StoreUnsafe(ref dRow, dOff);
                    out1.StoreUnsafe(ref dRow, dOff + 32);
                }
            }
        }

        for (; dx < sw; dx++)
        {
            int outX = dx << 1;
            ref byte sCur = ref Unsafe.Add(ref sRow, dx << 2);
            ref byte dEven = ref Unsafe.Add(ref dRow, outX << 2);
            if (outX == dw - 1)
            {
                Unsafe.WriteUnaligned(ref dEven, Unsafe.ReadUnaligned<uint>(ref sCur));
            }
            else
            {
                WriteAvg31Pixel(ref sCur, ref Unsafe.Add(ref sRow, (dx - 1) << 2), ref dEven);
            }
            if (unpremultiply && Unsafe.Add(ref dEven, 3) < 255)
            {
                anyNonOpaque = true;
                UnpremulPixel(ref dEven, ref lutRef);
            }

            if (outX + 1 < dw)
            {
                ref byte dOdd = ref Unsafe.Add(ref dRow, (outX + 1) << 2);
                int nextIdx = dx + 1 < sw ? dx + 1 : sw - 1;
                WriteAvg31Pixel(ref sCur, ref Unsafe.Add(ref sRow, nextIdx << 2), ref dOdd);
                if (unpremultiply && Unsafe.Add(ref dOdd, 3) < 255)
                {
                    anyNonOpaque = true;
                    UnpremulPixel(ref dOdd, ref lutRef);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteAvg31Pixel(ref byte cur, ref byte nbr, ref byte dst)
    {
        int c0 = cur, n0 = nbr;
        int c1 = Unsafe.Add(ref cur, 1), n1 = Unsafe.Add(ref nbr, 1);
        int c2 = Unsafe.Add(ref cur, 2), n2 = Unsafe.Add(ref nbr, 2);
        int c3 = Unsafe.Add(ref cur, 3), n3 = Unsafe.Add(ref nbr, 3);
        dst = (byte)((c0 + ((c0 + n0 + 1) >> 1) + 1) >> 1);
        Unsafe.Add(ref dst, 1) = (byte)((c1 + ((c1 + n1 + 1) >> 1) + 1) >> 1);
        Unsafe.Add(ref dst, 2) = (byte)((c2 + ((c2 + n2 + 1) >> 1) + 1) >> 1);
        Unsafe.Add(ref dst, 3) = (byte)((c3 + ((c3 + n3 + 1) >> 1) + 1) >> 1);
    }
}
