using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class PixelConverter
{
    private static Vector512<byte> RgbaBgraShuffleMask512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(
        Vector256.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
            2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15),
        Vector256.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
            2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15)); }

    private static Vector256<byte> RgbaBgraShuffleMask256 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(
        (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
        2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15); }

    private static Vector128<byte> RgbaBgraShuffleMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15); }

    private const int ParallelPixelThreshold = 262_144;

    private static bool TryConvertFast(
        ReadOnlyMemory<byte> srcMem,
        Memory<byte> dstMem,
        int w,
        int h,
        int srcRowBytes,
        int dstRowBytes,
        PixelFormat srcFmt,
        PixelFormat dstFmt,
        AlphaType srcAlpha,
        AlphaType dstAlpha)
    {
        // 若需要預乘或反預乘色彩縮放，保留給通用浮點路徑以確保精確度
        bool requiresAlphaScale =
            (srcAlpha == AlphaType.Premultiplied && dstAlpha != AlphaType.Premultiplied) ||
            (srcAlpha == AlphaType.Unpremultiplied && dstAlpha == AlphaType.Premultiplied);
        if (requiresAlphaScale) return false;

        bool forceOpaqueAlpha = srcAlpha == AlphaType.Opaque || dstAlpha == AlphaType.Opaque ||
                                srcFmt == PixelFormat.Rgb888x || dstFmt == PixelFormat.Rgb888x;

        // 1. Rgba8888 <-> Bgra8888 / Rgb888x (SIMD vpshufb 通道交換)
        bool isSwapRb =
            (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Bgra8888) ||
            (srcFmt == PixelFormat.Bgra8888 && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x);

        if (isSwapRb)
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread &&
                (long)w * h >= ParallelPixelThreshold && h >= 64 && Environment.ProcessorCount >= 2 && !srcMem.Span.Overlaps(dstMem.Span))
            {
                ConvertSwapRbParallel(srcMem, dstMem, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
                return true;
            }
            ConvertSwapRbRows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }

        // 2. Rgba8888 <-> Rgb888x / Alpha 強制不透明拷貝
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x && dstFmt is PixelFormat.Rgba8888 or PixelFormat.Rgb888x)
        {
            CopyOrForceOpaqueContiguousOrRows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }

        // 3. Rgba8888 / Bgra8888 / Rgb888x -> Rgb565 (SIMD 精確四捨五入封裝)
        if (srcFmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x && dstFmt == PixelFormat.Rgb565)
        {
            bool srcIsBgra = srcFmt == PixelFormat.Bgra8888;
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread &&
                (long)w * h >= ParallelPixelThreshold && h >= 64 && Environment.ProcessorCount >= 2 && !srcMem.Span.Overlaps(dstMem.Span))
            {
                Convert8888ToRgb565Parallel(srcMem, dstMem, w, h, srcRowBytes, dstRowBytes, srcIsBgra);
                return true;
            }
            Convert8888ToRgb565Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, srcIsBgra);
            return true;
        }

        // 4. High-bit-depth fast paths (Rgba16161616 <-> Rgba8888 / RgbaF16 / Rgba1010102 / Gray16)
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Rgba8888)
        {
            ConvertRgba16To8888ContiguousOrRows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, false, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.Rgba8888 && dstFmt == PixelFormat.Rgba16161616)
        {
            Convert8888ToRgba16ContiguousOrRows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, false, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.RgbaF16)
        {
            ConvertRgba16ToRgbaF16Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.RgbaF16 && dstFmt == PixelFormat.Rgba16161616)
        {
            ConvertRgbaF16ToRgba16Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Rgba1010102)
        {
            ConvertRgba16ToRgba1010102Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.Rgba1010102 && dstFmt == PixelFormat.Rgba16161616)
        {
            ConvertRgba1010102ToRgba16Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
            return true;
        }
        if (srcFmt == PixelFormat.Gray16 && dstFmt == PixelFormat.Rgba16161616)
        {
            ConvertGray16ToRgba16Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes);
            return true;
        }
        if (srcFmt == PixelFormat.Rgba16161616 && dstFmt == PixelFormat.Gray16)
        {
            ConvertRgba16ToGray16Rows(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes);
            return true;
        }

        return TryConvertFastSpan(srcMem.Span, dstMem.Span, w, h, srcRowBytes, dstRowBytes, srcFmt, dstFmt, srcAlpha, dstAlpha);
    }

    private static void ConvertSwapRbParallel(
        ReadOnlyMemory<byte> srcMem, Memory<byte> dstMem, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaqueAlpha)
    {
        int stripes = Math.Min(Environment.ProcessorCount, Math.Max(2, (w * h) / 131_072));
        int rowsPerStripe = (h + stripes - 1) / stripes;
        int actualStripes = (h + rowsPerStripe - 1) / rowsPerStripe;
        Parallel.For(0, actualStripes, stripe =>
        {
            int y0 = stripe * rowsPerStripe;
            int rows = Math.Min(rowsPerStripe, h - y0);
            ReadOnlySpan<byte> sSlice = srcMem.Span.Slice(y0 * srcRowBytes, ((rows - 1) * srcRowBytes) + (w * 4));
            Span<byte> dSlice = dstMem.Span.Slice(y0 * dstRowBytes, ((rows - 1) * dstRowBytes) + (w * 4));
            ConvertSwapRbRows(sSlice, dSlice, w, rows, srcRowBytes, dstRowBytes, forceOpaqueAlpha);
        });
    }

    private static void Convert8888ToRgb565Parallel(
        ReadOnlyMemory<byte> srcMem, Memory<byte> dstMem, int w, int h, int srcRowBytes, int dstRowBytes, bool srcIsBgra)
    {
        int stripes = Math.Min(Environment.ProcessorCount, Math.Max(2, (w * h) / 131_072));
        int rowsPerStripe = (h + stripes - 1) / stripes;
        int actualStripes = (h + rowsPerStripe - 1) / rowsPerStripe;
        Parallel.For(0, actualStripes, stripe =>
        {
            int y0 = stripe * rowsPerStripe;
            int rows = Math.Min(rowsPerStripe, h - y0);
            ReadOnlySpan<byte> sSlice = srcMem.Span.Slice(y0 * srcRowBytes, ((rows - 1) * srcRowBytes) + (w * 4));
            Span<byte> dSlice = dstMem.Span.Slice(y0 * dstRowBytes, ((rows - 1) * dstRowBytes) + (w * 2));
            Convert8888ToRgb565Rows(sSlice, dSlice, w, rows, srcRowBytes, dstRowBytes, srcIsBgra);
        });
    }

    private static void ConvertSwapRbRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        if (w <= 0 || h <= 0)
            return;

        if (srcRowBytes == w * 4 && dstRowBytes == w * 4 && (long)w * h <= int.MaxValue)
        {
            SwapRbPixels(ref MemoryMarshal.GetReference(src), ref MemoryMarshal.GetReference(dst), w * h, forceOpaque);
            return;
        }

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        for (int y = 0; y < h; y++)
        {
            SwapRbPixels(ref Unsafe.Add(ref sBase, (nint)y * srcRowBytes), ref Unsafe.Add(ref dBase, (nint)y * dstRowBytes), w, forceOpaque);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void SwapRbPixels(ref byte src, ref byte dst, int pixelCount, bool forceOpaque)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && pixelCount >= 16)
        {
            Vector512<byte> mask512 = RgbaBgraShuffleMask512;
            Vector512<byte> alphaOr512 = Vector512.Create(0xFF000000u).AsByte();
            int limit64 = pixelCount - 64;
            if (forceOpaque)
            {
                for (; i <= limit64; i += 64)
                {
                    nint off = (nint)i << 2;
                    Vector512<byte> v0 = Vector512.BitwiseOr(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)off), mask512), alphaOr512);
                    Vector512<byte> v1 = Vector512.BitwiseOr(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 64)), mask512), alphaOr512);
                    Vector512<byte> v2 = Vector512.BitwiseOr(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 128)), mask512), alphaOr512);
                    Vector512<byte> v3 = Vector512.BitwiseOr(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 192)), mask512), alphaOr512);
                    v0.StoreUnsafe(ref dst, (nuint)off);
                    v1.StoreUnsafe(ref dst, (nuint)(off + 64));
                    v2.StoreUnsafe(ref dst, (nuint)(off + 128));
                    v3.StoreUnsafe(ref dst, (nuint)(off + 192));
                }
                for (; i <= pixelCount - 16; i += 16)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector512<byte> v = Vector512.BitwiseOr(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, off), mask512), alphaOr512);
                    v.StoreUnsafe(ref dst, off);
                }
            }
            else
            {
                for (; i <= limit64; i += 64)
                {
                    nint off = (nint)i << 2;
                    Vector512<byte> v0 = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)off), mask512);
                    Vector512<byte> v1 = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 64)), mask512);
                    Vector512<byte> v2 = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 128)), mask512);
                    Vector512<byte> v3 = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, (nuint)(off + 192)), mask512);
                    v0.StoreUnsafe(ref dst, (nuint)off);
                    v1.StoreUnsafe(ref dst, (nuint)(off + 64));
                    v2.StoreUnsafe(ref dst, (nuint)(off + 128));
                    v3.StoreUnsafe(ref dst, (nuint)(off + 192));
                }
                for (; i <= pixelCount - 16; i += 16)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector512<byte> v = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref src, off), mask512);
                    v.StoreUnsafe(ref dst, off);
                }
            }
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported)
        {
            Vector256<byte> mask = RgbaBgraShuffleMask256;
            Vector256<byte> alphaOr = Vector256.Create(0xFF000000u).AsByte();
            int limit32 = pixelCount - 32;
            if (forceOpaque)
            {
                for (; i <= limit32; i += 32)
                {
                    nint off = (nint)i << 2;
                    Vector256<byte> v0 = Avx2.Or(Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)off), mask), alphaOr);
                    Vector256<byte> v1 = Avx2.Or(Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 32)), mask), alphaOr);
                    Vector256<byte> v2 = Avx2.Or(Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 64)), mask), alphaOr);
                    Vector256<byte> v3 = Avx2.Or(Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 96)), mask), alphaOr);
                    v0.StoreUnsafe(ref dst, (nuint)off);
                    v1.StoreUnsafe(ref dst, (nuint)(off + 32));
                    v2.StoreUnsafe(ref dst, (nuint)(off + 64));
                    v3.StoreUnsafe(ref dst, (nuint)(off + 96));
                }
                for (; i <= pixelCount - 8; i += 8)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector256<byte> v = Avx2.Or(Avx2.Shuffle(Vector256.LoadUnsafe(ref src, off), mask), alphaOr);
                    v.StoreUnsafe(ref dst, off);
                }
            }
            else
            {
                for (; i <= limit32; i += 32)
                {
                    nint off = (nint)i << 2;
                    Vector256<byte> v0 = Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)off), mask);
                    Vector256<byte> v1 = Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 32)), mask);
                    Vector256<byte> v2 = Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 64)), mask);
                    Vector256<byte> v3 = Avx2.Shuffle(Vector256.LoadUnsafe(ref src, (nuint)(off + 96)), mask);
                    v0.StoreUnsafe(ref dst, (nuint)off);
                    v1.StoreUnsafe(ref dst, (nuint)(off + 32));
                    v2.StoreUnsafe(ref dst, (nuint)(off + 64));
                    v3.StoreUnsafe(ref dst, (nuint)(off + 96));
                }
                for (; i <= pixelCount - 8; i += 8)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector256<byte> v = Avx2.Shuffle(Vector256.LoadUnsafe(ref src, off), mask);
                    v.StoreUnsafe(ref dst, off);
                }
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            Vector128<byte> mask = RgbaBgraShuffleMask128;
            Vector128<byte> alphaOr = Vector128.Create(0xFF000000u).AsByte();
            int limit16 = pixelCount - 16;
            if (forceOpaque)
            {
                for (; i <= limit16; i += 16)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector128<byte> v0 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off), mask) | alphaOr;
                    Vector128<byte> v1 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 16), mask) | alphaOr;
                    Vector128<byte> v2 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 32), mask) | alphaOr;
                    Vector128<byte> v3 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 48), mask) | alphaOr;
                    v0.StoreUnsafe(ref dst, off);
                    v1.StoreUnsafe(ref dst, off + 16);
                    v2.StoreUnsafe(ref dst, off + 32);
                    v3.StoreUnsafe(ref dst, off + 48);
                }
                for (; i <= pixelCount - 4; i += 4)
                {
                    nuint off = (nuint)((nint)i << 2);
                    (Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off), mask) | alphaOr).StoreUnsafe(ref dst, off);
                }
            }
            else
            {
                for (; i <= limit16; i += 16)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector128<byte> v0 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off), mask);
                    Vector128<byte> v1 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 16), mask);
                    Vector128<byte> v2 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 32), mask);
                    Vector128<byte> v3 = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off + 48), mask);
                    v0.StoreUnsafe(ref dst, off);
                    v1.StoreUnsafe(ref dst, off + 16);
                    v2.StoreUnsafe(ref dst, off + 32);
                    v3.StoreUnsafe(ref dst, off + 48);
                }
                for (; i <= pixelCount - 4; i += 4)
                {
                    nuint off = (nuint)((nint)i << 2);
                    Vector128.ShuffleNative(Vector128.LoadUnsafe(ref src, off), mask).StoreUnsafe(ref dst, off);
                }
            }
        }

        uint opaqueMask = forceOpaque ? 0xFF000000u : 0u;
        for (; i < pixelCount; i++)
        {
            int off = i * 4;
            uint p = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, off));
            uint swapped = (p & 0xFF00FF00u) | ((p & 0x000000FFu) << 16) | ((p & 0x00FF0000u) >> 16) | opaqueMask;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, off), swapped);
        }
    }

    private static void ConvertCopyForceOpaqueRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        int rowBytes = w * 4;
        for (int y = 0; y < h; y++)
        {
            ref byte sRow = ref Unsafe.Add(ref sBase, y * srcRowBytes);
            ref byte dRow = ref Unsafe.Add(ref dBase, y * dstRowBytes);
            if (!forceOpaque)
            {
                Unsafe.CopyBlockUnaligned(ref dRow, ref sRow, (uint)rowBytes);
                continue;
            }
            int i = 0;
            if (BitConverter.IsLittleEndian && Avx2.IsSupported)
            {
                Vector256<byte> alphaOr = Vector256.Create(0xFF000000u).AsByte();
                for (; i <= w - 8; i += 8)
                {
                    int off = i * 4;
                    Vector256<byte> v = Avx2.Or(Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off)), alphaOr);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, off), v);
                }
            }
            else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
            {
                Vector128<byte> alphaOr = Vector128.Create(0xFF000000u).AsByte();
                for (; i <= w - 4; i += 4)
                {
                    nuint off = (nuint)((nint)i << 2);
                    (Vector128.LoadUnsafe(ref sRow, off) | alphaOr).StoreUnsafe(ref dRow, off);
                }
            }
            for (; i < w; i++)
            {
                int off = i * 4;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, off), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRow, off)) | 0xFF000000u);
            }
        }
    }

    private static void Convert8888ToRgb565Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool srcIsBgra)
    {
        if (w <= 0 || h <= 0)
            return;

        if (srcRowBytes == w * 4 && dstRowBytes == w * 2 && (long)w * h <= int.MaxValue)
        {
            Pack8888ToRgb565Pixels(ref MemoryMarshal.GetReference(src), ref MemoryMarshal.GetReference(dst), w * h, srcIsBgra);
            return;
        }

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        for (int y = 0; y < h; y++)
        {
            Pack8888ToRgb565Pixels(ref Unsafe.Add(ref sBase, (nint)y * srcRowBytes), ref Unsafe.Add(ref dBase, (nint)y * dstRowBytes), w, srcIsBgra);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Pack8888ToRgb565Pixels(ref byte src, ref byte dst, int pixelCount, bool srcIsBgra)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (BitConverter.IsLittleEndian && Avx2.IsSupported)
        {
            // 與 MathF.Round((c / 255f) * 31f) 及 63f 對全體 0..255 位元精確相等：
            // r5 = ((r * 31 + 128) * 257) >> 16; g6 = ((g * 63 + 128) * 257) >> 16
            Vector256<uint> vMask8 = Vector256.Create(0xFFu);
            Vector256<uint> v31 = Vector256.Create(31u);
            Vector256<uint> v63 = Vector256.Create(63u);
            Vector256<uint> v128 = Vector256.Create(128u);
            Vector256<uint> v257 = Vector256.Create(257u);

            for (; i <= pixelCount - 16; i += 16)
            {
                Vector256<uint> p0 = Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref src, i * 4));
                Vector256<uint> p1 = Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref src, (i + 8) * 4));

                Vector256<uint> packed0 = Pack8PixelsToRgb565Dwords(p0, srcIsBgra, vMask8, v31, v63, v128, v257);
                Vector256<uint> packed1 = Pack8PixelsToRgb565Dwords(p1, srcIsBgra, vMask8, v31, v63, v128, v257);

                // 將兩組 8x uint32 (低 16 bit 有效) 緊密壓縮成 16x ushort (32 bytes)
                // PackUnsignedSaturate 以 128-bit lane 為單位交錯排列，故以 Permute4x64 還原線性順序
                Vector256<ushort> interleaved = Avx2.PackUnsignedSaturate(packed0.AsInt32(), packed1.AsInt32());
                Vector256<ushort> linear = Avx2.Permute4x64(interleaved.AsUInt64(), 0b11_01_10_00).AsUInt16();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i * 2), linear);
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            Vector128<uint> vMask8 = Vector128.Create(0xFFu);
            Vector128<uint> v31 = Vector128.Create(31u);
            Vector128<uint> v63 = Vector128.Create(63u);
            Vector128<uint> v128 = Vector128.Create(128u);
            Vector128<uint> v257 = Vector128.Create(257u);
            for (; i <= pixelCount - 4; i += 4)
            {
                Vector128<uint> p = Vector128.LoadUnsafe(ref src, (nuint)((nint)i << 2)).AsUInt32();
                Vector128<uint> c0 = p & vMask8;
                Vector128<uint> g = Vector128.ShiftRightLogical(p, 8) & vMask8;
                Vector128<uint> c2 = Vector128.ShiftRightLogical(p, 16) & vMask8;
                Vector128<uint> r = srcIsBgra ? c2 : c0;
                Vector128<uint> b = srcIsBgra ? c0 : c2;
                Vector128<uint> r5 = Vector128.ShiftRightLogical(((r * v31) + v128) * v257, 16);
                Vector128<uint> g6 = Vector128.ShiftRightLogical(((g * v63) + v128) * v257, 16);
                Vector128<uint> b5 = Vector128.ShiftRightLogical(((b * v31) + v128) * v257, 16);
                Vector128<uint> packed = Vector128.ShiftLeft(r5, 11) | Vector128.ShiftLeft(g6, 5) | b5;
                Vector128<ushort> u16 = Vector128.Narrow(packed, packed);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, (nint)i << 1), u16.AsUInt64().ToScalar());
            }
        }

        for (; i < pixelCount; i++)
        {
            uint p = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, i * 4));
            uint r = srcIsBgra ? ((p >> 16) & 0xFFu) : (p & 0xFFu);
            uint g = (p >> 8) & 0xFFu;
            uint b = srcIsBgra ? (p & 0xFFu) : ((p >> 16) & 0xFFu);
            uint r5 = ((r * 31u + 128u) * 257u) >> 16;
            uint g6 = ((g * 63u + 128u) * 257u) >> 16;
            uint b5 = ((b * 31u + 128u) * 257u) >> 16;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i * 2), (ushort)((r5 << 11) | (g6 << 5) | b5));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Pack8PixelsToRgb565Dwords(
        Vector256<uint> p,
        bool srcIsBgra,
        Vector256<uint> vMask8,
        Vector256<uint> v31,
        Vector256<uint> v63,
        Vector256<uint> v127,
        Vector256<uint> v257)
    {
        Vector256<uint> c0 = Avx2.And(p, vMask8);
        Vector256<uint> g = Avx2.And(Avx2.ShiftRightLogical(p, 8), vMask8);
        Vector256<uint> c2 = Avx2.And(Avx2.ShiftRightLogical(p, 16), vMask8);
        Vector256<uint> r = srcIsBgra ? c2 : c0;
        Vector256<uint> b = srcIsBgra ? c0 : c2;

        Vector256<uint> r5 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.MultiplyLow(r, v31), v127), v257), 16);
        Vector256<uint> g6 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.MultiplyLow(g, v63), v127), v257), 16);
        Vector256<uint> b5 = Avx2.ShiftRightLogical(Avx2.MultiplyLow(Avx2.Add(Avx2.MultiplyLow(b, v31), v127), v257), 16);

        return Avx2.Or(Avx2.Or(Avx2.ShiftLeftLogical(r5, 11), Avx2.ShiftLeftLogical(g6, 5)), b5);
    }

    private static void ConvertRgba16ToRgba8Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> sRow = MemoryMarshal.Cast<byte, ushort>(src.Slice(y * srcRowBytes, w * 8));
            Span<byte> dRow = dst.Slice(y * dstRowBytes, w * 4);
            for (int x = 0; x < w; x++)
            {
                int si = x * 4;
                int di = x * 4;
                dRow[di] = (byte)((sRow[si] + 128) / 257);
                dRow[di + 1] = (byte)((sRow[si + 1] + 128) / 257);
                dRow[di + 2] = (byte)((sRow[si + 2] + 128) / 257);
                dRow[di + 3] = forceOpaque ? (byte)255 : (byte)((sRow[si + 3] + 128) / 257);
            }
        }
    }

    private static void ConvertRgba8ToRgba16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> sRow = src.Slice(y * srcRowBytes, w * 4);
            Span<ushort> dRow = MemoryMarshal.Cast<byte, ushort>(dst.Slice(y * dstRowBytes, w * 8));
            for (int x = 0; x < w; x++)
            {
                int si = x * 4;
                int di = x * 4;
                dRow[di] = (ushort)(sRow[si] * 257);
                dRow[di + 1] = (ushort)(sRow[si + 1] * 257);
                dRow[di + 2] = (ushort)(sRow[si + 2] * 257);
                dRow[di + 3] = forceOpaque ? (ushort)65535 : (ushort)(sRow[si + 3] * 257);
            }
        }
    }

    private static void ConvertRgba16ToRgbaF16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        const float Inv65535 = 1f / 65535f;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> sRow = MemoryMarshal.Cast<byte, ushort>(src.Slice(y * srcRowBytes, w * 8));
            Span<Half> dRow = MemoryMarshal.Cast<byte, Half>(dst.Slice(y * dstRowBytes, w * 8));
            for (int x = 0; x < w; x++)
            {
                int i = x * 4;
                dRow[i] = (Half)(sRow[i] * Inv65535);
                dRow[i + 1] = (Half)(sRow[i + 1] * Inv65535);
                dRow[i + 2] = (Half)(sRow[i + 2] * Inv65535);
                dRow[i + 3] = forceOpaque ? (Half)1f : (Half)(sRow[i + 3] * Inv65535);
            }
        }
    }

    private static void ConvertRgbaF16ToRgba16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        for (int y = 0; y < h; y++)
        {
            if (y == 0 && srcRowBytes == checked(w * 8) && dstRowBytes == checked(w * 8) && h > 1 && (long)w * h * 8 <= int.MaxValue) { w *= h; h = 1; }
            ReadOnlySpan<Half> sRow = MemoryMarshal.Cast<byte, Half>(src.Slice(y * srcRowBytes, w * 8));
            Span<ushort> dRow = MemoryMarshal.Cast<byte, ushort>(dst.Slice(y * dstRowBytes, w * 8));
            for (int x = 0; x < w; x++)
            {
                int i = x * 4;
                dRow[i] = ToUInt16((float)sRow[i]);
                dRow[i + 1] = ToUInt16((float)sRow[i + 1]);
                dRow[i + 2] = ToUInt16((float)sRow[i + 2]);
                dRow[i + 3] = forceOpaque ? (ushort)65535 : ToUInt16((float)sRow[i + 3]);
            }
        }
    }

    private static void ConvertRgba16ToRgba1010102Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> sRow = MemoryMarshal.Cast<byte, ushort>(src.Slice(y * srcRowBytes, w * 8));
            Span<uint> dRow = MemoryMarshal.Cast<byte, uint>(dst.Slice(y * dstRowBytes, w * 4));
            for (int x = 0; x < w; x++)
            {
                int si = x * 4;
                uint r10 = (uint)Math.Clamp((int)MathF.Round(sRow[si] * (1023f / 65535f)), 0, 1023);
                uint g10 = (uint)Math.Clamp((int)MathF.Round(sRow[si + 1] * (1023f / 65535f)), 0, 1023);
                uint b10 = (uint)Math.Clamp((int)MathF.Round(sRow[si + 2] * (1023f / 65535f)), 0, 1023);
                uint a2 = forceOpaque ? 3u : (uint)Math.Clamp((int)MathF.Round(sRow[si + 3] * (3f / 65535f)), 0, 3);
                dRow[x] = r10 | (g10 << 10) | (b10 << 20) | (a2 << 30);
            }
        }
    }

    private static void ConvertRgba1010102ToRgba16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes, bool forceOpaque)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<uint> sRow = MemoryMarshal.Cast<byte, uint>(src.Slice(y * srcRowBytes, w * 4));
            Span<ushort> dRow = MemoryMarshal.Cast<byte, ushort>(dst.Slice(y * dstRowBytes, w * 8));
            for (int x = 0; x < w; x++)
            {
                uint p = sRow[x];
                int di = x * 4;
                dRow[di] = (ushort)MathF.Round((p & 0x3FFu) * (65535f / 1023f));
                dRow[di + 1] = (ushort)MathF.Round(((p >> 10) & 0x3FFu) * (65535f / 1023f));
                dRow[di + 2] = (ushort)MathF.Round(((p >> 20) & 0x3FFu) * (65535f / 1023f));
                dRow[di + 3] = forceOpaque ? (ushort)65535 : (ushort)MathF.Round(((p >> 30) & 0x3u) * (65535f / 3f));
            }
        }
    }

    private static void ConvertGray16ToRgba16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes)
    {
        for (int y = 0; y < h; y++)
        {
            if (y == 0 && srcRowBytes == checked(w * 2) && dstRowBytes == checked(w * 8) && h > 1 && (long)w * h * 8 <= int.MaxValue) { w *= h; h = 1; }
            ReadOnlySpan<ushort> sRow = MemoryMarshal.Cast<byte, ushort>(src.Slice(y * srcRowBytes, w * 2));
            Span<ushort> dRow = MemoryMarshal.Cast<byte, ushort>(dst.Slice(y * dstRowBytes, w * 8));
            for (int x = 0; x < w; x++)
            {
                ushort g = sRow[x];
                int di = x * 4;
                dRow[di] = g;
                dRow[di + 1] = g;
                dRow[di + 2] = g;
                dRow[di + 3] = 65535;
            }
        }
    }

    private static void ConvertRgba16ToGray16Rows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int srcRowBytes, int dstRowBytes)
    {
        if (srcRowBytes == checked(w * 8) && dstRowBytes == checked(w * 2) && (long)w * h * 8 <= int.MaxValue) { w *= h; h = 1; }
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> sRow = MemoryMarshal.Cast<byte, ushort>(src.Slice(y * srcRowBytes, w * 8));
            Span<ushort> dRow = MemoryMarshal.Cast<byte, ushort>(dst.Slice(y * dstRowBytes, w * 2));
            for (int x = 0; x < w; x++)
            {
                int si = x * 4;
                dRow[x] = (ushort)Math.Clamp((int)MathF.Round((0.2126f * sRow[si]) + (0.7152f * sRow[si + 1]) + (0.0722f * sRow[si + 2])), 0, 65535);
            }
        }
    }

    private static Vector128<byte> Rgb24SwapM0C0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)2, 1, 0, 5, 4, 3, 8, 7, 6, 11, 10, 9, 14, 13, 12, 0x80); }
    private static Vector128<byte> Rgb24SwapM0C1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1); }
    private static Vector128<byte> Rgb24SwapM1C0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0x80, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80); }
    private static Vector128<byte> Rgb24SwapM1C1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0, 0x80, 4, 3, 2, 7, 6, 5, 10, 9, 8, 13, 12, 11, 0x80, 15); }
    private static Vector128<byte> Rgb24SwapM1C2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 0x80); }
    private static Vector128<byte> Rgb24SwapM2C1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80); }
    private static Vector128<byte> Rgb24SwapM2C2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)0x80, 3, 2, 1, 6, 5, 4, 9, 8, 7, 12, 11, 10, 15, 14, 13); }

    internal static void ConvertSwapRgb24RbContiguousOrRows(
        ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int sStride, int dStride)
    {
        if (w <= 0 || h <= 0)
            return;

        ref byte sBase = ref MemoryMarshal.GetReference(src);
        ref byte dBase = ref MemoryMarshal.GetReference(dst);
        int minRow = checked(w * 3);
        if (sStride == minRow && dStride == minRow && (long)w * h * 3 <= int.MaxValue)
        {
            SwapRgb24RbPixels(ref sBase, ref dBase, w * h);
            return;
        }
        for (int y = 0; y < h; y++)
            SwapRgb24RbPixels(ref Unsafe.Add(ref sBase, (nint)y * sStride), ref Unsafe.Add(ref dBase, (nint)y * dStride), w);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void SwapRgb24RbPixels(ref byte src, ref byte dst, int pixelCount)
    {
        if (pixelCount <= 0)
            return;

        int i = 0;
        if (Ssse3.IsSupported && pixelCount >= 16)
        {
            Vector128<byte> m0c0 = Rgb24SwapM0C0, m0c1 = Rgb24SwapM0C1;
            Vector128<byte> m1c0 = Rgb24SwapM1C0, m1c1 = Rgb24SwapM1C1, m1c2 = Rgb24SwapM1C2;
            Vector128<byte> m2c1 = Rgb24SwapM2C1, m2c2 = Rgb24SwapM2C2;
            nuint off = 0;
            for (; i <= pixelCount - 16; i += 16, off += 48)
            {
                Vector128<byte> c0 = Vector128.LoadUnsafe(ref src, off);
                Vector128<byte> c1 = Vector128.LoadUnsafe(ref src, off + 16);
                Vector128<byte> c2 = Vector128.LoadUnsafe(ref src, off + 32);

                Vector128<byte> out0 = Sse2.Or(Ssse3.Shuffle(c0, m0c0), Ssse3.Shuffle(c1, m0c1));
                Vector128<byte> out1 = Sse2.Or(Sse2.Or(Ssse3.Shuffle(c0, m1c0), Ssse3.Shuffle(c1, m1c1)), Ssse3.Shuffle(c2, m1c2));
                Vector128<byte> out2 = Sse2.Or(Ssse3.Shuffle(c1, m2c1), Ssse3.Shuffle(c2, m2c2));

                out0.StoreUnsafe(ref dst, off);
                out1.StoreUnsafe(ref dst, off + 16);
                out2.StoreUnsafe(ref dst, off + 32);
            }
        }

        for (; i < pixelCount; i++)
        {
            nuint off = (nuint)(i * 3);
            byte c0 = Unsafe.AddByteOffset(ref src, off);
            byte c1 = Unsafe.AddByteOffset(ref src, off + 1);
            byte c2 = Unsafe.AddByteOffset(ref src, off + 2);
            Unsafe.AddByteOffset(ref dst, off) = c2;
            Unsafe.AddByteOffset(ref dst, off + 1) = c1;
            Unsafe.AddByteOffset(ref dst, off + 2) = c0;
        }
    }
}
