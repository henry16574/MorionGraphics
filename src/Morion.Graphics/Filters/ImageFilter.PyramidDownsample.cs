using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    // ──────────────────────── Fused AVX2 Box Downsample (Optional Premultiply) ────────────────────────

    private static void DownsampleBox2x2(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, bool premultiply)
    {
        int sStride = sw * 4;
        int dStride = dw * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && dw * dh >= 32768 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
        {
            int workers = MorionExecutionOptions.ResolveHalfCoreWorkerCount();
            DownsampleBox2x2Parallel(src, sw, sh, sStride, dst, dw, dh, dStride, premultiply, workers);
            return;
        }

        DownsampleBox2x2Rows(src, sw, sh, sStride, dst, dw, dStride, 0, dh, premultiply);
    }

    private static void DownsampleBox2x2Parallel(
        byte[] src, int sw, int sh, int sStride, byte[] dst, int dw, int dh, int dStride, bool premultiply, int workers)
    {
        int chunk = (dh + workers - 1) / workers;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(dh, y0 + chunk);
            if (y0 < y1) DownsampleBox2x2Rows(src, sw, sh, sStride, dst, dw, dStride, y0, y1, premultiply);
        });
    }

    private static void DownsampleBox2x2Rows(
        byte[] src, int sw, int sh, int sStride, byte[] dst, int dw, int dStride, int y0, int y1, bool premultiply)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int fullPairs = sw >> 1;
        bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported && fullPairs >= 16;
        bool useAvx2 = !useAvx512 && Avx2.IsSupported && fullPairs >= 8;
        bool useVec128 = !useAvx512 && !useAvx2 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fullPairs >= 4;

        Vector512<uint> idxEven512 = useAvx512 ? Vector512.Create(0u, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30) : default;
        Vector512<uint> idxOdd512 = useAvx512 ? Vector512.Create(1u, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31) : default;
        Vector512<byte> shufAlpha512 = premultiply && useAvx512 ? Vector512.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector512<byte> alphaMask512 = premultiply && useAvx512 ? Vector512.Create(0xFF000000u).AsByte() : default;
        Vector512<byte> rgbMask512 = premultiply && useAvx512 ? Vector512.Create(0x00FFFFFFu).AsByte() : default;
        Vector512<byte> zero512 = Vector512<byte>.Zero;
        Vector512<ushort> v128_512 = premultiply && useAvx512 ? Vector512.Create((ushort)128) : default;

        Vector256<int> deint = useAvx2 ? Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7) : default;
        Vector256<byte> shufAlpha = premultiply && useAvx2 ? Vector256.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector256<byte> alphaMask = premultiply && useAvx2 ? Vector256.Create(0xFF000000u).AsByte() : default;
        Vector256<byte> rgbMask = premultiply && useAvx2 ? Vector256.Create(0x00FFFFFFu).AsByte() : default;
        Vector256<byte> allFF = premultiply && useAvx2 ? Vector256.Create((byte)0xFF) : default;
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<ushort> v128 = premultiply && useAvx2 ? Vector256.Create((ushort)128) : default;

        for (int dy = y0; dy < y1; dy++)
        {
            int sy0 = dy << 1;
            int sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
            ref byte sRow0 = ref Unsafe.Add(ref sBase, sy0 * sStride);
            ref byte sRow1 = ref Unsafe.Add(ref sBase, sy1 * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, dy * dStride);

            int dx = 0;
            if (useAvx512)
            {
                int simdEnd = fullPairs - 15;
                for (; dx < simdEnd; dx += 16)
                {
                    int sxByte = dx << 3;
                    Vector512<byte> r0a = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte));
                    Vector512<byte> r0b = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte + 64));
                    Vector512<byte> r1a = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte));
                    Vector512<byte> r1b = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte + 64));
                    if (premultiply)
                    {
                        r0a = Premultiply16Avx512(r0a, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                        r0b = Premultiply16Avx512(r0b, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                        r1a = Premultiply16Avx512(r1a, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                        r1b = Premultiply16Avx512(r1b, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                    }
                    Vector512<uint> avgA = Avx512BW.Average(r0a, r1a).AsUInt32();
                    Vector512<uint> avgB = Avx512BW.Average(r0b, r1b).AsUInt32();
                    Vector512<byte> eVec = Avx512F.PermuteVar16x32x2(avgA, idxEven512, avgB).AsByte();
                    Vector512<byte> oVec = Avx512F.PermuteVar16x32x2(avgA, idxOdd512, avgB).AsByte();
                    Avx512BW.Average(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
                }
            }
            else if (useAvx2)
            {
                int simdEnd = fullPairs - 7;
                for (; dx < simdEnd; dx += 8)
                {
                    int sxByte = dx << 3;
                    Vector256<byte> r0a = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte));
                    Vector256<byte> r0b = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte + 32));
                    Vector256<byte> r1a = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte));
                    Vector256<byte> r1b = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte + 32));
                    if (premultiply)
                    {
                        r0a = Premultiply8Avx2(r0a, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                        r0b = Premultiply8Avx2(r0b, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                        r1a = Premultiply8Avx2(r1a, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                        r1b = Premultiply8Avx2(r1b, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                    }
                    Vector256<byte> avgA = Avx2.Average(r0a, r1a);
                    Vector256<byte> avgB = Avx2.Average(r0b, r1b);
                    Vector256<uint> evenA = Avx2.PermuteVar8x32(avgA.AsInt32(), deint).AsUInt32();
                    Vector256<uint> evenB = Avx2.PermuteVar8x32(avgB.AsInt32(), deint).AsUInt32();
                    Vector256<byte> eVec = Vector256.Create(evenA.GetLower().AsByte(), evenB.GetLower().AsByte());
                    Vector256<byte> oVec = Vector256.Create(evenA.GetUpper().AsByte(), evenB.GetUpper().AsByte());
                    Avx2.Average(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
                }
            }
            else if (useVec128)
            {
                DownsampleBox2x2RowVector128(ref sRow0, ref sRow1, ref dRow, fullPairs, ref dx, premultiply);
            }

            for (; dx < fullPairs; dx++)
            {
                int sx = dx << 1;
                Average4Pixels(
                    ref Unsafe.Add(ref sRow0, sx << 2),
                    ref Unsafe.Add(ref sRow0, (sx + 1) << 2),
                    ref Unsafe.Add(ref sRow1, sx << 2),
                    ref Unsafe.Add(ref sRow1, (sx + 1) << 2),
                    ref Unsafe.Add(ref dRow, dx << 2),
                    premultiply);
            }
            if (dx < dw)
            {
                int sx = sw - 1;
                Average2Pixels(
                    ref Unsafe.Add(ref sRow0, sx << 2),
                    ref Unsafe.Add(ref sRow1, sx << 2),
                    ref Unsafe.Add(ref dRow, dx << 2),
                    premultiply);
            }
        }
    }

    private static void DownsampleBox2x1(byte[] src, int sw, int h, byte[] dst, int dw, bool premultiply)
    {
        int sStride = sw * 4;
        int dStride = dw * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && dw * h >= 32768 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
        {
            int workers = MorionExecutionOptions.ResolveHalfCoreWorkerCount();
            DownsampleBox2x1Parallel(src, sw, h, sStride, dst, dw, dStride, premultiply, workers);
            return;
        }

        DownsampleBox2x1Rows(src, sw, sStride, dst, dw, dStride, 0, h, premultiply);
    }

    private static void DownsampleBox2x1Parallel(
        byte[] src, int sw, int h, int sStride, byte[] dst, int dw, int dStride, bool premultiply, int workers)
    {
        int chunk = (h + workers - 1) / workers;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(h, y0 + chunk);
            if (y0 < y1) DownsampleBox2x1Rows(src, sw, sStride, dst, dw, dStride, y0, y1, premultiply);
        });
    }

    private static void DownsampleBox2x1Rows(
        byte[] src, int sw, int sStride, byte[] dst, int dw, int dStride, int y0, int y1, bool premultiply)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int fullPairs = sw >> 1;
        bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported && fullPairs >= 16;
        bool useAvx2 = !useAvx512 && Avx2.IsSupported && fullPairs >= 8;
        bool useVec128 = !useAvx512 && !useAvx2 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fullPairs >= 4;

        Vector512<uint> idxEven512 = useAvx512 ? Vector512.Create(0u, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30) : default;
        Vector512<uint> idxOdd512 = useAvx512 ? Vector512.Create(1u, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31) : default;
        Vector512<byte> shufAlpha512 = premultiply && useAvx512 ? Vector512.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector512<byte> alphaMask512 = premultiply && useAvx512 ? Vector512.Create(0xFF000000u).AsByte() : default;
        Vector512<byte> rgbMask512 = premultiply && useAvx512 ? Vector512.Create(0x00FFFFFFu).AsByte() : default;
        Vector512<byte> zero512 = Vector512<byte>.Zero;
        Vector512<ushort> v128_512 = premultiply && useAvx512 ? Vector512.Create((ushort)128) : default;

        Vector256<int> deint = useAvx2 ? Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7) : default;
        Vector256<byte> shufAlpha = premultiply && useAvx2 ? Vector256.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector256<byte> alphaMask = premultiply && useAvx2 ? Vector256.Create(0xFF000000u).AsByte() : default;
        Vector256<byte> rgbMask = premultiply && useAvx2 ? Vector256.Create(0x00FFFFFFu).AsByte() : default;
        Vector256<byte> allFF = premultiply && useAvx2 ? Vector256.Create((byte)0xFF) : default;
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<ushort> v128 = premultiply && useAvx2 ? Vector256.Create((ushort)128) : default;

        for (int y = y0; y < y1; y++)
        {
            ref byte sRow = ref Unsafe.Add(ref sBase, y * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, y * dStride);
            int dx = 0;
            if (useAvx512)
            {
                int simdEnd = fullPairs - 15;
                for (; dx < simdEnd; dx += 16)
                {
                    int sxByte = dx << 3;
                    Vector512<byte> rawA = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte));
                    Vector512<byte> rawB = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte + 64));
                    if (premultiply)
                    {
                        rawA = Premultiply16Avx512(rawA, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                        rawB = Premultiply16Avx512(rawB, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                    }
                    Vector512<byte> eVec = Avx512F.PermuteVar16x32x2(rawA.AsUInt32(), idxEven512, rawB.AsUInt32()).AsByte();
                    Vector512<byte> oVec = Avx512F.PermuteVar16x32x2(rawA.AsUInt32(), idxOdd512, rawB.AsUInt32()).AsByte();
                    Avx512BW.Average(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
                }
            }
            else if (useAvx2)
            {
                int simdEnd = fullPairs - 7;
                for (; dx < simdEnd; dx += 8)
                {
                    int sxByte = dx << 3;
                    Vector256<byte> rawA = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte));
                    Vector256<byte> rawB = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte + 32));
                    if (premultiply)
                    {
                        rawA = Premultiply8Avx2(rawA, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                        rawB = Premultiply8Avx2(rawB, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                    }
                    Vector256<uint> pa = Avx2.PermuteVar8x32(rawA.AsInt32(), deint).AsUInt32();
                    Vector256<uint> pb = Avx2.PermuteVar8x32(rawB.AsInt32(), deint).AsUInt32();
                    Vector256<byte> eVec = Vector256.Create(pa.GetLower().AsByte(), pb.GetLower().AsByte());
                    Vector256<byte> oVec = Vector256.Create(pa.GetUpper().AsByte(), pb.GetUpper().AsByte());
                    Avx2.Average(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
                }
            }
            else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fullPairs >= 4)
            {
                DownsampleBox2x1RowVector128(ref sRow, ref dRow, fullPairs, ref dx, premultiply);
            }
            for (; dx < fullPairs; dx++)
            {
                int sx = dx << 1;
                Average2Pixels(
                    ref Unsafe.Add(ref sRow, sx << 2),
                    ref Unsafe.Add(ref sRow, (sx + 1) << 2),
                    ref Unsafe.Add(ref dRow, dx << 2),
                    premultiply);
            }
            if (dx < dw)
            {
                ref byte sLast = ref Unsafe.Add(ref sRow, (sw - 1) << 2);
                ref byte dLast = ref Unsafe.Add(ref dRow, dx << 2);
                if (premultiply)
                {
                    PremultiplyPixelScalar(ref sLast, out int r, out int g, out int b, out int a);
                    dLast = (byte)r;
                    Unsafe.Add(ref dLast, 1) = (byte)g;
                    Unsafe.Add(ref dLast, 2) = (byte)b;
                    Unsafe.Add(ref dLast, 3) = (byte)a;
                }
                else
                {
                    Unsafe.WriteUnaligned(ref dLast, Unsafe.ReadUnaligned<uint>(ref sLast));
                }
            }
        }
    }

    private static void DownsampleBox1x2(byte[] src, int w, int sh, byte[] dst, int dh, bool premultiply)
    {
        int stride = w * 4;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && w * dh >= 32768 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
        {
            int workers = MorionExecutionOptions.ResolveHalfCoreWorkerCount();
            DownsampleBox1x2Parallel(src, w, sh, stride, dst, dh, premultiply, workers);
            return;
        }

        DownsampleBox1x2Rows(src, w, sh, stride, dst, 0, dh, premultiply);
    }

    private static void DownsampleBox1x2Parallel(
        byte[] src, int w, int sh, int stride, byte[] dst, int dh, bool premultiply, int workers)
    {
        int chunk = (dh + workers - 1) / workers;
        Parallel.For(0, workers, worker =>
        {
            int y0 = worker * chunk;
            int y1 = Math.Min(dh, y0 + chunk);
            if (y0 < y1) DownsampleBox1x2Rows(src, w, sh, stride, dst, y0, y1, premultiply);
        });
    }

    private static void DownsampleBox1x2Rows(
        byte[] src, int w, int sh, int stride, byte[] dst, int y0, int y1, bool premultiply)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported && stride >= 64;
        bool useAvx2 = !useAvx512 && Avx2.IsSupported && stride >= 32;

        Vector512<byte> shufAlpha512 = premultiply && useAvx512 ? Vector512.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector512<byte> alphaMask512 = premultiply && useAvx512 ? Vector512.Create(0xFF000000u).AsByte() : default;
        Vector512<byte> rgbMask512 = premultiply && useAvx512 ? Vector512.Create(0x00FFFFFFu).AsByte() : default;
        Vector512<byte> zero512 = Vector512<byte>.Zero;
        Vector512<ushort> v128_512 = premultiply && useAvx512 ? Vector512.Create((ushort)128) : default;

        Vector256<byte> shufAlpha = premultiply && useAvx2 ? Vector256.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector256<byte> alphaMask = premultiply && useAvx2 ? Vector256.Create(0xFF000000u).AsByte() : default;
        Vector256<byte> rgbMask = premultiply && useAvx2 ? Vector256.Create(0x00FFFFFFu).AsByte() : default;
        Vector256<byte> allFF = premultiply && useAvx2 ? Vector256.Create((byte)0xFF) : default;
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<ushort> v128 = premultiply && useAvx2 ? Vector256.Create((ushort)128) : default;

        for (int dy = y0; dy < y1; dy++)
        {
            int sy0 = dy << 1;
            int sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
            ref byte sRow0 = ref Unsafe.Add(ref sBase, sy0 * stride);
            ref byte sRow1 = ref Unsafe.Add(ref sBase, sy1 * stride);
            ref byte dRow = ref Unsafe.Add(ref dBase, dy * stride);
            int i = 0;
            if (useAvx512)
            {
                for (; i + 64 <= stride; i += 64)
                {
                    Vector512<byte> r0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow0, i));
                    Vector512<byte> r1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRow1, i));
                    if (premultiply)
                    {
                        r0 = Premultiply16Avx512(r0, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                        r1 = Premultiply16Avx512(r1, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512);
                    }
                    Avx512BW.Average(r0, r1).StoreUnsafe(ref Unsafe.Add(ref dRow, i));
                }
            }
            if (useAvx2)
            {
                for (; i + 32 <= stride; i += 32)
                {
                    Vector256<byte> r0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow0, i));
                    Vector256<byte> r1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow1, i));
                    if (premultiply)
                    {
                        r0 = Premultiply8Avx2(r0, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                        r1 = Premultiply8Avx2(r1, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                    }
                    Avx2.Average(r0, r1).StoreUnsafe(ref Unsafe.Add(ref dRow, i));
                }
            }
            else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && stride >= 16)
            {
                DownsampleBox1x2RowVector128(ref sRow0, ref sRow1, ref dRow, stride, ref i, premultiply);
            }
            for (int x = i >> 2; x < w; x++)
            {
                int o = x << 2;
                Average2Pixels(ref Unsafe.Add(ref sRow0, o), ref Unsafe.Add(ref sRow1, o), ref Unsafe.Add(ref dRow, o), premultiply);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Average4Pixels(
        ref byte p00, ref byte p01, ref byte p10, ref byte p11, ref byte dst, bool premultiply)
    {
        if (premultiply)
        {
            PremultiplyPixelScalar(ref p00, out int r00, out int g00, out int b00, out int a00);
            PremultiplyPixelScalar(ref p01, out int r01, out int g01, out int b01, out int a01);
            PremultiplyPixelScalar(ref p10, out int r10, out int g10, out int b10, out int a10);
            PremultiplyPixelScalar(ref p11, out int r11, out int g11, out int b11, out int a11);
            dst = (byte)((r00 + r01 + r10 + r11 + 2) >> 2);
            Unsafe.Add(ref dst, 1) = (byte)((g00 + g01 + g10 + g11 + 2) >> 2);
            Unsafe.Add(ref dst, 2) = (byte)((b00 + b01 + b10 + b11 + 2) >> 2);
            Unsafe.Add(ref dst, 3) = (byte)((a00 + a01 + a10 + a11 + 2) >> 2);
            return;
        }
        dst = (byte)((p00 + p01 + p10 + p11 + 2) >> 2);
        Unsafe.Add(ref dst, 1) = (byte)((Unsafe.Add(ref p00, 1) + Unsafe.Add(ref p01, 1) + Unsafe.Add(ref p10, 1) + Unsafe.Add(ref p11, 1) + 2) >> 2);
        Unsafe.Add(ref dst, 2) = (byte)((Unsafe.Add(ref p00, 2) + Unsafe.Add(ref p01, 2) + Unsafe.Add(ref p10, 2) + Unsafe.Add(ref p11, 2) + 2) >> 2);
        Unsafe.Add(ref dst, 3) = (byte)((Unsafe.Add(ref p00, 3) + Unsafe.Add(ref p01, 3) + Unsafe.Add(ref p10, 3) + Unsafe.Add(ref p11, 3) + 2) >> 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Average2Pixels(ref byte p0, ref byte p1, ref byte dst, bool premultiply)
    {
        if (premultiply)
        {
            PremultiplyPixelScalar(ref p0, out int r0, out int g0, out int b0, out int a0);
            PremultiplyPixelScalar(ref p1, out int r1, out int g1, out int b1, out int a1);
            dst = (byte)((r0 + r1 + 1) >> 1);
            Unsafe.Add(ref dst, 1) = (byte)((g0 + g1 + 1) >> 1);
            Unsafe.Add(ref dst, 2) = (byte)((b0 + b1 + 1) >> 1);
            Unsafe.Add(ref dst, 3) = (byte)((a0 + a1 + 1) >> 1);
            return;
        }
        dst = (byte)((p0 + p1 + 1) >> 1);
        Unsafe.Add(ref dst, 1) = (byte)((Unsafe.Add(ref p0, 1) + Unsafe.Add(ref p1, 1) + 1) >> 1);
        Unsafe.Add(ref dst, 2) = (byte)((Unsafe.Add(ref p0, 2) + Unsafe.Add(ref p1, 2) + 1) >> 1);
        Unsafe.Add(ref dst, 3) = (byte)((Unsafe.Add(ref p0, 3) + Unsafe.Add(ref p1, 3) + 1) >> 1);
    }

    // ──────────────────────── Cross-Platform Vector128<T> Box Downsample ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DeintEvenOdd4(
        Vector128<uint> a, Vector128<uint> b, out Vector128<byte> even, out Vector128<byte> odd)
    {
        if (Sse.IsSupported)
        {
            even = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0x88).AsByte();
            odd = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0xDD).AsByte();
            return;
        }
        even = Vector128.Create(a.GetElement(0), a.GetElement(2), b.GetElement(0), b.GetElement(2)).AsByte();
        odd = Vector128.Create(a.GetElement(1), a.GetElement(3), b.GetElement(1), b.GetElement(3)).AsByte();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DownsampleBox2x2RowVector128(
        ref byte sRow0, ref byte sRow1, ref byte dRow, int fullPairs, ref int dx, bool premultiply)
    {
        Vector128<byte> shufAlpha = premultiply ? Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector128<byte> alphaMask = premultiply ? Vector128.Create(0xFF000000u).AsByte() : default;
        Vector128<byte> rgbMask = premultiply ? Vector128.Create(0x00FFFFFFu).AsByte() : default;
        Vector128<byte> allFF = premultiply ? Vector128.Create((byte)0xFF) : default;
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<ushort> v128 = premultiply ? Vector128.Create((ushort)128) : default;
        int simdEnd = fullPairs - 3;
        for (; dx < simdEnd; dx += 4)
        {
            int sxByte = dx << 3;
            Vector128<byte> r0a = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte));
            Vector128<byte> r0b = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow0, sxByte + 16));
            Vector128<byte> r1a = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte));
            Vector128<byte> r1b = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow1, sxByte + 16));
            if (premultiply)
            {
                r0a = Premultiply4Vector128(r0a, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                r0b = Premultiply4Vector128(r0b, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                r1a = Premultiply4Vector128(r1a, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                r1b = Premultiply4Vector128(r1b, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
            }
            DeintEvenOdd4(PyrAvgByte128(r0a, r1a).AsUInt32(), PyrAvgByte128(r0b, r1b).AsUInt32(), out Vector128<byte> eVec, out Vector128<byte> oVec);
            PyrAvgByte128(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DownsampleBox2x1RowVector128(
        ref byte sRow, ref byte dRow, int fullPairs, ref int dx, bool premultiply)
    {
        Vector128<byte> shufAlpha = premultiply ? Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector128<byte> alphaMask = premultiply ? Vector128.Create(0xFF000000u).AsByte() : default;
        Vector128<byte> rgbMask = premultiply ? Vector128.Create(0x00FFFFFFu).AsByte() : default;
        Vector128<byte> allFF = premultiply ? Vector128.Create((byte)0xFF) : default;
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<ushort> v128 = premultiply ? Vector128.Create((ushort)128) : default;
        int simdEnd = fullPairs - 3;
        for (; dx < simdEnd; dx += 4)
        {
            int sxByte = dx << 3;
            Vector128<byte> rawA = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte));
            Vector128<byte> rawB = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, sxByte + 16));
            if (premultiply)
            {
                rawA = Premultiply4Vector128(rawA, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                rawB = Premultiply4Vector128(rawB, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
            }
            DeintEvenOdd4(rawA.AsUInt32(), rawB.AsUInt32(), out Vector128<byte> eVec, out Vector128<byte> oVec);
            PyrAvgByte128(eVec, oVec).StoreUnsafe(ref Unsafe.Add(ref dRow, dx << 2));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DownsampleBox1x2RowVector128(
        ref byte sRow0, ref byte sRow1, ref byte dRow, int stride, ref int i, bool premultiply)
    {
        Vector128<byte> shufAlpha = premultiply ? Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15) : default;
        Vector128<byte> alphaMask = premultiply ? Vector128.Create(0xFF000000u).AsByte() : default;
        Vector128<byte> rgbMask = premultiply ? Vector128.Create(0x00FFFFFFu).AsByte() : default;
        Vector128<byte> allFF = premultiply ? Vector128.Create((byte)0xFF) : default;
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<ushort> v128 = premultiply ? Vector128.Create((ushort)128) : default;
        for (; i + 16 <= stride; i += 16)
        {
            Vector128<byte> r0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow0, i));
            Vector128<byte> r1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow1, i));
            if (premultiply)
            {
                r0 = Premultiply4Vector128(r0, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
                r1 = Premultiply4Vector128(r1, shufAlpha, alphaMask, rgbMask, allFF, zero, v128);
            }
            PyrAvgByte128(r0, r1).StoreUnsafe(ref Unsafe.Add(ref dRow, i));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void DownsampleBox2x2Vector128ForTest(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, bool premultiply)
    {
        if (sw <= 0 || sh <= 0 || dw <= 0 || dh <= 0 || src.Length < (long)sw * sh * 4 || dst.Length < (long)dw * dh * 4) return;
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int sStride = sw * 4, dStride = dw * 4, fullPairs = sw >> 1;
        for (int dy = 0; dy < dh; dy++)
        {
            int sy0 = dy << 1;
            int sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
            ref byte sRow0 = ref Unsafe.Add(ref sBase, sy0 * sStride);
            ref byte sRow1 = ref Unsafe.Add(ref sBase, sy1 * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, dy * dStride);
            int dx = 0;
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fullPairs >= 4)
                DownsampleBox2x2RowVector128(ref sRow0, ref sRow1, ref dRow, fullPairs, ref dx, premultiply);
            for (; dx < fullPairs; dx++)
            {
                int sx = dx << 1;
                Average4Pixels(ref Unsafe.Add(ref sRow0, sx << 2), ref Unsafe.Add(ref sRow0, (sx + 1) << 2), ref Unsafe.Add(ref sRow1, sx << 2), ref Unsafe.Add(ref sRow1, (sx + 1) << 2), ref Unsafe.Add(ref dRow, dx << 2), premultiply);
            }
            if (dx < dw)
                Average2Pixels(ref Unsafe.Add(ref sRow0, (sw - 1) << 2), ref Unsafe.Add(ref sRow1, (sw - 1) << 2), ref Unsafe.Add(ref dRow, dx << 2), premultiply);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void DownsampleBox2x1Vector128ForTest(byte[] src, int sw, int h, byte[] dst, int dw, bool premultiply)
    {
        if (sw <= 0 || h <= 0 || dw <= 0 || src.Length < (long)sw * h * 4 || dst.Length < (long)dw * h * 4) return;
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int sStride = sw * 4, dStride = dw * 4, fullPairs = sw >> 1;
        for (int y = 0; y < h; y++)
        {
            ref byte sRow = ref Unsafe.Add(ref sBase, y * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, y * dStride);
            int dx = 0;
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fullPairs >= 4)
                DownsampleBox2x1RowVector128(ref sRow, ref dRow, fullPairs, ref dx, premultiply);
            for (; dx < fullPairs; dx++)
            {
                int sx = dx << 1;
                Average2Pixels(ref Unsafe.Add(ref sRow, sx << 2), ref Unsafe.Add(ref sRow, (sx + 1) << 2), ref Unsafe.Add(ref dRow, dx << 2), premultiply);
            }
            if (dx < dw)
            {
                ref byte sLast = ref Unsafe.Add(ref sRow, (sw - 1) << 2);
                ref byte dLast = ref Unsafe.Add(ref dRow, dx << 2);
                if (premultiply)
                {
                    PremultiplyPixelScalar(ref sLast, out int r, out int g, out int b, out int a);
                    dLast = (byte)r; Unsafe.Add(ref dLast, 1) = (byte)g; Unsafe.Add(ref dLast, 2) = (byte)b; Unsafe.Add(ref dLast, 3) = (byte)a;
                }
                else Unsafe.WriteUnaligned(ref dLast, Unsafe.ReadUnaligned<uint>(ref sLast));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void DownsampleBox1x2Vector128ForTest(byte[] src, int w, int sh, byte[] dst, int dh, bool premultiply)
    {
        if (w <= 0 || sh <= 0 || dh <= 0 || src.Length < (long)w * sh * 4 || dst.Length < (long)w * dh * 4) return;
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int stride = w * 4;
        for (int dy = 0; dy < dh; dy++)
        {
            int sy0 = dy << 1;
            int sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
            ref byte sRow0 = ref Unsafe.Add(ref sBase, sy0 * stride);
            ref byte sRow1 = ref Unsafe.Add(ref sBase, sy1 * stride);
            ref byte dRow = ref Unsafe.Add(ref dBase, dy * stride);
            int i = 0;
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && stride >= 16)
                DownsampleBox1x2RowVector128(ref sRow0, ref sRow1, ref dRow, stride, ref i, premultiply);
            for (int x = i >> 2; x < w; x++)
                Average2Pixels(ref Unsafe.Add(ref sRow0, x << 2), ref Unsafe.Add(ref sRow1, x << 2), ref Unsafe.Add(ref dRow, x << 2), premultiply);
        }
    }
}
