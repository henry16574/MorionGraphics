using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    private static readonly Vector512<byte> RgbaToRgb24Mask512 = Vector512.Create(
        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14,
        16, 17, 18, 20, 21, 22, 24, 25, 26, 28, 29, 30,
        32, 33, 34, 36, 37, 38, 40, 41, 42, 44, 45, 46,
        48, 49, 50, 52, 53, 54, 56, 57, 58, 60, 61, 62,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>
    /// 以指定選項將 <see cref="RgbaImage"/> 直接編碼為 PNG：
    /// 零額外來源像素複製、融合 RGBA→RGB24 與 5 濾波器 AVX-512BW 評估、單執行緒串流式低記憶體壓縮，
    /// 以及多執行緒條帶平行 CRC32 合併直寫最終陣列。
    /// </summary>
    public static byte[] Encode(RgbaImage image, in PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(image);
        byte[]? result = TryEncodeRgba8ToBytesFast(
            image.RgbaPixels, image.Width, image.Height, !image.HasNonOpaqueAlpha, in options);
        if (result is not null) return result;

        using var writer = new PooledBufferWriter((image.Width * image.Height) + 256);
        Encode(Pixmap.FromRgbaImage(image), writer, in options);
        return writer.ToArray();
    }

    private static byte[]? TryEncodeRgba8ToBytesFast(
        byte[] rgba,
        int width,
        int height,
        bool knownOpaque,
        in PngEncodeOptions options)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int expectedLen = checked(width * height * 4);
        if (rgba.Length < expectedLen) throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        PngColorMode mode = options.ColorMode;
        if (mode is not (PngColorMode.Auto or PngColorMode.Rgba8 or PngColorMode.Rgb8))
            return null;

        if (mode == PngColorMode.Auto)
        {
            InspectRgba8Properties(rgba.AsSpan(0, expectedLen), knownOpaque, out bool hasAlpha, out bool allGray);
            if (allGray) return null;
            mode = hasAlpha ? PngColorMode.Rgba8 : PngColorMode.Rgb8;
        }

        int bpp = mode == PngColorMode.Rgb8 ? 3 : 4;
        byte colorType = mode == PngColorMode.Rgb8 ? (byte)2 : (byte)6;
        using var prefixWriter = new PooledBufferWriter(64);
        WritePngPrefixChunks(prefixWriter, width, height, colorType, options.ColorSpace ?? ColorSpace.Srgb);

        int stride = checked(width * bpp);
        int rowBytes = stride + 1;
        int totalScanBytes = checked(height * rowBytes);

        // Single-threaded or small image streaming path: avoids 16 MB full-frame scanline buffer & ArrayPool LOH thrashing
        if (options.MaxDegreeOfParallelism == 1 || totalScanBytes < 131_072 || Environment.ProcessorCount <= 1)
        {
            return EncodeRgba8StreamingToPngBytes(
                rgba, width, height, bpp, stride, rowBytes, options.AdaptiveFilter, options.CompressionLevel, prefixWriter.WrittenSpan);
        }

        // Single-pass fused parallel path: eliminates 16 MB allScanlines buffer and two-barrier round-trip
        return EncodeRgba8FusedParallelToPngBytes(
            rgba, width, height, bpp, stride, rowBytes, options.AdaptiveFilter, options.CompressionLevel,
            prefixWriter.WrittenSpan, options.MaxDegreeOfParallelism);
    }

    private static byte[] EncodeRgba8StreamingToPngBytes(
        byte[] rgba,
        int width,
        int height,
        int bpp,
        int stride,
        int rowBytes,
        bool adaptiveFilter,
        CompressionLevel level,
        ReadOnlySpan<byte> prefixChunks)
    {
        int totalScanBytes = checked(height * rowBytes);
        using var compressed = new PooledWriteStream(Math.Max(4096, (width * height) / 3));

        // Fast pure-managed SIMD block-level ZLib path (Optimal / Fastest / NoCompression).
        // SmallestSize continues to use ZLibStream(SmallestSize) for maximum L9 compression.
        if (level != CompressionLevel.SmallestSize)
        {
            if (totalScanBytes <= 262_144)
            {
                byte[] scanBuf = ArrayPool<byte>.Shared.Rent(totalScanBytes);
                try
                {
                    FilterRgba8RangeToBuffer(rgba, width, height, bpp, stride, rowBytes, 0, height, adaptiveFilter, scanBuf);
                    PngFastZlib.CompressZlib(scanBuf.AsSpan(0, totalScanBytes), level, compressed.UnderlyingWriter);
                    return PngParallelDeflate.AssemblePngBytes(prefixChunks, compressed.WrittenSpan);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scanBuf);
                }
            }

            int fastBatchRows = Math.Clamp(65_536 / rowBytes, 1, height);
            byte[] fastBatchBuf = ArrayPool<byte>.Shared.Rent(fastBatchRows * rowBytes);
            try
            {
                using var deflater = new PngFastZlib.StreamingZlibDeflater(compressed.UnderlyingWriter, level);
                for (int y = 0; y < height; y += fastBatchRows)
                {
                    int endY = Math.Min(height, y + fastBatchRows);
                    FilterRgba8RangeToBuffer(rgba, width, height, bpp, stride, rowBytes, y, endY, adaptiveFilter, fastBatchBuf);
                    deflater.Write(fastBatchBuf.AsSpan(0, (endY - y) * rowBytes));
                }
                deflater.Finish();
                return PngParallelDeflate.AssemblePngBytes(prefixChunks, compressed.WrittenSpan);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(fastBatchBuf);
            }
        }

        int batchRows = Math.Clamp(65_536 / rowBytes, 1, height);
        int batchBufLen = batchRows * rowBytes;
        byte[] batchBuf = ArrayPool<byte>.Shared.Rent(batchBufLen);

        try
        {
            using (var zlib = new ZLibStream(compressed, level, leaveOpen: true))
            {
                if (adaptiveFilter)
                {
                    if (bpp == 3)
                        StreamRgbaAsRgb24Adaptive5(rgba, width, height, batchBuf, batchRows, rowBytes, zlib);
                    else
                        StreamRgbaAdaptive5(rgba, width, height, batchBuf, batchRows, rowBytes, zlib);
                }
                else if (bpp == 3)
                {
                    int srcStride = width * 4;
                    for (int y = 0; y < height; y += batchRows)
                    {
                        int endY = Math.Min(height, y + batchRows);
                        int rows = endY - y;
                        for (int r = 0; r < rows; r++)
                        {
                            int dstOff = r * rowBytes;
                            batchBuf[dstOff] = 0;
                            PackRgbaRowToRgb24(rgba.AsSpan((y + r) * srcStride, srcStride), batchBuf.AsSpan(dstOff + 1, stride), width);
                        }
                        zlib.Write(batchBuf, 0, rows * rowBytes);
                    }
                }
                else
                {
                    for (int y = 0; y < height; y += batchRows)
                    {
                        int endY = Math.Min(height, y + batchRows);
                        int rows = endY - y;
                        for (int r = 0; r < rows; r++)
                        {
                            int dstOff = r * rowBytes;
                            batchBuf[dstOff] = 0;
                            rgba.AsSpan((y + r) * stride, stride).CopyTo(batchBuf.AsSpan(dstOff + 1, stride));
                        }
                        zlib.Write(batchBuf, 0, rows * rowBytes);
                    }
                }
            }

            return PngParallelDeflate.AssemblePngBytes(prefixChunks, compressed.WrittenSpan);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(batchBuf);
        }
    }

    private static void FilterRgba8RangeToBuffer(
        byte[] rgba,
        int width,
        int height,
        int bpp,
        int stride,
        int rowBytes,
        int yStart,
        int yEnd,
        bool adaptiveFilter,
        byte[] dstBuf)
    {
        int srcStride = width * 4;
        if (adaptiveFilter)
        {
            if (bpp == 3)
                FilterRgbaAsRgb24Adaptive5Band(rgba.AsSpan(0, height * srcStride), width, yStart, yEnd, dstBuf, yStart);
            else
                FilterAdaptive5Band(rgba.AsSpan(0, height * stride), width, 4, yStart, yEnd, dstBuf, yStart);
            return;
        }

        int rows = yEnd - yStart;
        if (bpp == 3)
        {
            for (int r = 0; r < rows; r++)
            {
                int dstOff = r * rowBytes;
                dstBuf[dstOff] = 0;
                PackRgbaRowToRgb24(rgba.AsSpan((yStart + r) * srcStride, srcStride), dstBuf.AsSpan(dstOff + 1, stride), width);
            }
        }
        else
        {
            for (int r = 0; r < rows; r++)
            {
                int dstOff = r * rowBytes;
                dstBuf[dstOff] = 0;
                rgba.AsSpan((yStart + r) * stride, stride).CopyTo(dstBuf.AsSpan(dstOff + 1, stride));
            }
        }
    }

    internal static bool TryEncodeRgba8Fast(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        bool knownOpaque,
        IBufferWriter<byte> writer,
        in PngEncodeOptions options)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int expectedLen = checked(width * height * 4);
        if (rgba.Length < expectedLen) throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        PngColorMode mode = options.ColorMode;
        if (mode is not (PngColorMode.Auto or PngColorMode.Rgba8 or PngColorMode.Rgb8))
            return false;

        if (mode == PngColorMode.Auto)
        {
            InspectRgba8Properties(rgba[..expectedLen], knownOpaque, out bool hasAlpha, out bool allGray);
            if (allGray) return false;
            mode = hasAlpha ? PngColorMode.Rgba8 : PngColorMode.Rgb8;
        }

        int bpp = mode == PngColorMode.Rgb8 ? 3 : 4;
        byte colorType = mode == PngColorMode.Rgb8 ? (byte)2 : (byte)6;
        WritePngPrefixChunks(writer, width, height, colorType, options.ColorSpace ?? ColorSpace.Srgb);

        int stride = checked(width * bpp);
        int totalScanBytes = checked(height * (1 + stride));
        byte[] allScanlines = ArrayPool<byte>.Shared.Rent(totalScanBytes);
        using var compressed = new PooledWriteStream(Math.Max(128, (height * stride) / 2));

        try
        {
            if (bpp == 3)
            {
                if (options.AdaptiveFilter)
                    FilterRgbaAsRgb24Adaptive5Simd(rgba, width, height, allScanlines, options.MaxDegreeOfParallelism);
                else
                    FilterRgbaAsRgb24NoneSimd(rgba, width, height, allScanlines, options.MaxDegreeOfParallelism);
            }
            else
            {
                if (options.AdaptiveFilter)
                    FilterRowsAdaptive5Simd(rgba, width, height, 4, allScanlines, options.MaxDegreeOfParallelism);
                else
                    FilterRowsNone(rgba[..expectedLen], height, stride, allScanlines);
            }

            PngParallelDeflate.CompressZlib(
                allScanlines, totalScanBytes, options.CompressionLevel, compressed, options.MaxDegreeOfParallelism);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(allScanlines);
        }

        WriteChunk(writer, "IDAT"u8, compressed.WrittenSpan);
        WriteChunk(writer, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return true;
    }

    private static void WritePngPrefixChunks(IBufferWriter<byte> writer, int width, int height, byte colorType, ColorSpace cs)
    {
        writer.Write(Signature);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        WriteChunk(writer, "IHDR"u8, ihdr);

        if (!cs.IccProfileBytes.IsEmpty)
            WriteIccpChunk(writer, cs.IccProfileBytes);
        else if (cs.Kind == ColorSpaceKind.Srgb)
            WriteChunk(writer, "sRGB"u8, [0]);
    }

    private static void InspectRgba8Properties(
        ReadOnlySpan<byte> rgba, bool knownOpaque, out bool hasAlpha, out bool allGray)
    {
        hasAlpha = false;
        allGray = true;
        int len = rgba.Length;
        ref byte srcRef = ref MemoryMarshal.GetReference(rgba);

        for (int i = 0; i < len; i += 4)
        {
            if (!knownOpaque && !hasAlpha && Unsafe.Add(ref srcRef, i + 3) < 255)
                hasAlpha = true;

            if (allGray)
            {
                byte r = Unsafe.Add(ref srcRef, i);
                byte g = Unsafe.Add(ref srcRef, i + 1);
                byte b = Unsafe.Add(ref srcRef, i + 2);
                if (r != g || g != b) allGray = false;
            }

            if (!allGray && (knownOpaque || hasAlpha))
                return;
        }
    }

    internal static void FilterRowsNone(ReadOnlySpan<byte> raw, int height, int stride, byte[] outScanlines)
    {
        int rowBytes = stride + 1;
        for (int y = 0; y < height; y++)
        {
            int dstOff = y * rowBytes;
            outScanlines[dstOff] = 0;
            raw.Slice(y * stride, stride).CopyTo(outScanlines.AsSpan(dstOff + 1, stride));
        }
    }

    private static void FilterRgbaAsRgb24NoneSimd(
        ReadOnlySpan<byte> rgba, int width, int height, byte[] outScanlines, int maxDegreeOfParallelism)
    {
        int srcStride = width * 4;
        int dstStride = width * 3;
        int rowBytes = dstStride + 1;
        bool parallel = maxDegreeOfParallelism != 1 && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            int rgbaLen = height * srcStride;
            byte[] copied = ArrayPool<byte>.Shared.Rent(rgbaLen);
            try
            {
                rgba[..rgbaLen].CopyTo(copied);
                int maxWorkers = maxDegreeOfParallelism > 1
                    ? Math.Min(Environment.ProcessorCount, maxDegreeOfParallelism)
                    : Environment.ProcessorCount;
                int strips = Math.Clamp(Math.Min(maxWorkers, height / 16), 2, 16);
                int rowsPerStrip = (height + strips - 1) / strips;
                Parallel.For(0, strips, s =>
                {
                    int y0 = s * rowsPerStrip;
                    int y1 = Math.Min(height, y0 + rowsPerStrip);
                    for (int y = y0; y < y1; y++)
                    {
                        int dstOff = y * rowBytes;
                        outScanlines[dstOff] = 0;
                        PackRgbaRowToRgb24(copied.AsSpan(y * srcStride, srcStride), outScanlines.AsSpan(dstOff + 1, dstStride), width);
                    }
                });
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copied);
            }
        }

        for (int y = 0; y < height; y++)
        {
            int dstOff = y * rowBytes;
            outScanlines[dstOff] = 0;
            PackRgbaRowToRgb24(rgba.Slice(y * srcStride, srcStride), outScanlines.AsSpan(dstOff + 1, dstStride), width);
        }
    }

    private static void FilterRgbaAsRgb24Adaptive5Simd(
        byte[] rgba, int width, int height, byte[] outScanlines, int maxDegreeOfParallelism)
    {
        int srcStride = width * 4;
        bool parallel = maxDegreeOfParallelism != 1 && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            int maxWorkers = maxDegreeOfParallelism > 1
                ? Math.Min(Environment.ProcessorCount, maxDegreeOfParallelism)
                : Environment.ProcessorCount;
            int strips = Math.Clamp(Math.Min(maxWorkers, height / 16), 2, 16);
            int rowsPerStrip = (height + strips - 1) / strips;
            Parallel.For(0, strips, s =>
            {
                int y0 = s * rowsPerStrip;
                int y1 = Math.Min(height, y0 + rowsPerStrip);
                if (y0 < y1)
                    FilterRgbaAsRgb24Adaptive5Band(rgba.AsSpan(0, height * srcStride), width, y0, y1, outScanlines, 0);
            });
            return;
        }

        FilterRgbaAsRgb24Adaptive5Band(rgba.AsSpan(0, height * srcStride), width, 0, height, outScanlines, 0);
    }

    private static void FilterRgbaAsRgb24Adaptive5Simd(
        ReadOnlySpan<byte> rgba, int width, int height, byte[] outScanlines, int maxDegreeOfParallelism)
    {
        int srcStride = width * 4;
        bool parallel = maxDegreeOfParallelism != 1 && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            int totalLen = height * srcStride;
            byte[] copied = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                rgba[..totalLen].CopyTo(copied);
                FilterRgbaAsRgb24Adaptive5Simd(copied, width, height, outScanlines, maxDegreeOfParallelism);
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copied);
            }
        }

        FilterRgbaAsRgb24Adaptive5Band(rgba, width, 0, height, outScanlines, 0);
    }

    private static void StreamRgbaAsRgb24Adaptive5(
        byte[] rgba, int width, int height, byte[] batchBuf, int batchRows, int rowBytes, ZLibStream zlib)
    {
        for (int y = 0; y < height; y += batchRows)
        {
            int y1 = Math.Min(height, y + batchRows);
            FilterRgbaAsRgb24Adaptive5Band(rgba.AsSpan(0, height * width * 4), width, y, y1, batchBuf, y);
            zlib.Write(batchBuf, 0, (y1 - y) * rowBytes);
        }
    }

    private static void StreamRgbaAdaptive5(
        byte[] rgba, int width, int height, byte[] batchBuf, int batchRows, int rowBytes, ZLibStream zlib)
    {
        int stride = width * 4;
        for (int y = 0; y < height; y += batchRows)
        {
            int y1 = Math.Min(height, y + batchRows);
            FilterAdaptive5Band(rgba.AsSpan(0, height * stride), width, 4, y, y1, batchBuf, y);
            zlib.Write(batchBuf, 0, (y1 - y) * rowBytes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PackRgbaRowToRgb24(ReadOnlySpan<byte> src, Span<byte> dst, int width)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);
        int srcStride = width * 4;
        int dstStride = width * 3;
        int s = 0, d = 0;

        if (Avx512Vbmi.IsSupported && srcStride >= 64 && dstStride >= 64)
        {
            Vector512<byte> mask512 = RgbaToRgb24Mask512;
            int srcLimit512 = srcStride - 64;
            int dstLimit512 = dstStride - 64;
            while (s <= srcLimit512 && d <= dstLimit512)
            {
                Vector512<byte> v = Vector512.LoadUnsafe(ref Unsafe.Add(ref sRef, s));
                Avx512Vbmi.PermuteVar64x8(v, mask512).StoreUnsafe(ref Unsafe.Add(ref dRef, d));
                s += 64;
                d += 48;
            }
        }

        if (Ssse3.IsSupported)
        {
            if (srcStride - s >= 16 && dstStride - d >= 16)
            {
                Vector128<byte> shuf = Vector128.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
                int srcLimit = srcStride - 16;
                int dstLimit = dstStride - 16;
                while (s <= srcLimit && d <= dstLimit)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, s));
                    Ssse3.Shuffle(v, shuf).StoreUnsafe(ref Unsafe.Add(ref dRef, d));
                    s += 16;
                    d += 12;
                }
            }
        }
        else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && srcStride - s >= 16 && dstStride - d >= 16)
        {
            PackRgbaRowToRgb24PortableVector128AndTail(ref sRef, ref dRef, s, d, srcStride, dstStride);
            return;
        }

        while (s < srcStride)
        {
            Unsafe.Add(ref dRef, d) = Unsafe.Add(ref sRef, s);
            Unsafe.Add(ref dRef, d + 1) = Unsafe.Add(ref sRef, s + 1);
            Unsafe.Add(ref dRef, d + 2) = Unsafe.Add(ref sRef, s + 2);
            s += 4;
            d += 3;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void PackRgbaRowToRgb24PortableVector128AndTail(
        ref byte sRef, ref byte dRef, int s, int d, int srcStride, int dstStride)
    {
        (s, d) = PackRgbaRowToRgb24Vector128(ref sRef, ref dRef, s, d, srcStride, dstStride);
        while (s < srcStride)
        {
            Unsafe.Add(ref dRef, d) = Unsafe.Add(ref sRef, s);
            Unsafe.Add(ref dRef, d + 1) = Unsafe.Add(ref sRef, s + 1);
            Unsafe.Add(ref dRef, d + 2) = Unsafe.Add(ref sRef, s + 2);
            s += 4;
            d += 3;
        }
    }

    internal static void FilterRowsAdaptive5Simd(
        byte[] raw, int width, int height, int bpp, byte[] outScanlines, int maxDegreeOfParallelism = 1)
    {
        int stride = width * bpp;
        bool parallel = maxDegreeOfParallelism != 1 && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            int maxWorkers = maxDegreeOfParallelism > 1
                ? Math.Min(Environment.ProcessorCount, maxDegreeOfParallelism)
                : Environment.ProcessorCount;
            int strips = Math.Clamp(Math.Min(maxWorkers, height / 16), 2, 16);
            int rowsPerStrip = (height + strips - 1) / strips;
            Parallel.For(0, strips, s =>
            {
                int y0 = s * rowsPerStrip;
                int y1 = Math.Min(height, y0 + rowsPerStrip);
                if (y0 < y1)
                    FilterAdaptive5Band(raw.AsSpan(0, height * stride), width, bpp, y0, y1, outScanlines, 0);
            });
            return;
        }

        FilterAdaptive5Band(raw.AsSpan(0, height * stride), width, bpp, 0, height, outScanlines, 0);
    }

    internal static void FilterRowsAdaptive5Simd(
        ReadOnlySpan<byte> raw, int width, int height, int bpp, byte[] outScanlines, int maxDegreeOfParallelism = 1)
    {
        int stride = width * bpp;
        bool parallel = maxDegreeOfParallelism != 1 && height >= 64 && (long)width * height >= 65_536 && Environment.ProcessorCount > 1;
        if (parallel)
        {
            int totalLen = height * stride;
            byte[] copied = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                raw[..totalLen].CopyTo(copied);
                FilterRowsAdaptive5Simd(copied, width, height, bpp, outScanlines, maxDegreeOfParallelism);
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copied);
            }
        }

        FilterAdaptive5Band(raw, width, bpp, 0, height, outScanlines, 0);
    }

    private static void FilterRgbaAsRgb24Adaptive5Band(
        ReadOnlySpan<byte> rgba, int width, int yStart, int yEnd, byte[] outScanlines, int outRowBase)
    {
        int srcStride = width * 4;
        int stride = width * 3;
        int rowBytes = stride + 1;
        byte[] prevRgb = ArrayPool<byte>.Shared.Rent(stride);
        byte[] curRgb = ArrayPool<byte>.Shared.Rent(stride);
        byte[] subBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] upBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] avgBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] paethBuf = ArrayPool<byte>.Shared.Rent(stride);

        try
        {
            if (yStart > 0)
                PackRgbaRowToRgb24(rgba.Slice((yStart - 1) * srcStride, srcStride), prevRgb.AsSpan(0, stride), width);

            ref byte outBase = ref MemoryMarshal.GetArrayDataReference(outScanlines);
            ref byte subRef = ref MemoryMarshal.GetArrayDataReference(subBuf);
            ref byte upRef = ref MemoryMarshal.GetArrayDataReference(upBuf);
            ref byte avgRef = ref MemoryMarshal.GetArrayDataReference(avgBuf);
            ref byte paethRef = ref MemoryMarshal.GetArrayDataReference(paethBuf);

            for (int y = yStart; y < yEnd; y++)
            {
                PackRgbaRowToRgb24(rgba.Slice(y * srcStride, srcStride), curRgb.AsSpan(0, stride), width);
                ref byte cur = ref MemoryMarshal.GetArrayDataReference(curRgb);
                ref byte prev = ref MemoryMarshal.GetArrayDataReference(prevRgb);
                ref byte dst = ref Unsafe.Add(ref outBase, (y - outRowBase) * rowBytes);
                FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, 3, y > 0);
                (prevRgb, curRgb) = (curRgb, prevRgb);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(prevRgb);
            ArrayPool<byte>.Shared.Return(curRgb);
            ArrayPool<byte>.Shared.Return(subBuf);
            ArrayPool<byte>.Shared.Return(upBuf);
            ArrayPool<byte>.Shared.Return(avgBuf);
            ArrayPool<byte>.Shared.Return(paethBuf);
        }
    }

    private static void FilterAdaptive5Band(
        ReadOnlySpan<byte> raw, int width, int bpp, int yStart, int yEnd, byte[] outScanlines, int outRowBase)
    {
        int stride = width * bpp;
        int rowBytes = stride + 1;
        byte[] subBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] upBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] avgBuf = ArrayPool<byte>.Shared.Rent(stride);
        byte[] paethBuf = ArrayPool<byte>.Shared.Rent(stride);

        try
        {
            ref byte srcBase = ref MemoryMarshal.GetReference(raw);
            ref byte outBase = ref MemoryMarshal.GetArrayDataReference(outScanlines);
            ref byte subRef = ref MemoryMarshal.GetArrayDataReference(subBuf);
            ref byte upRef = ref MemoryMarshal.GetArrayDataReference(upBuf);
            ref byte avgRef = ref MemoryMarshal.GetArrayDataReference(avgBuf);
            ref byte paethRef = ref MemoryMarshal.GetArrayDataReference(paethBuf);

            for (int y = yStart; y < yEnd; y++)
            {
                ref byte cur = ref Unsafe.Add(ref srcBase, y * stride);
                bool hasPrev = y > 0;
                ref byte prev = ref (hasPrev ? ref Unsafe.Add(ref srcBase, (y - 1) * stride) : ref cur);
                ref byte dst = ref Unsafe.Add(ref outBase, (y - outRowBase) * rowBytes);
                FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, bpp, hasPrev);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(subBuf);
            ArrayPool<byte>.Shared.Return(upBuf);
            ArrayPool<byte>.Shared.Return(avgBuf);
            ArrayPool<byte>.Shared.Return(paethBuf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FilterAdaptive5Row(
        ref byte cur,
        ref byte prev,
        ref byte dst,
        ref byte subRef,
        ref byte upRef,
        ref byte avgRef,
        ref byte paethRef,
        int stride,
        int bpp,
        bool hasPrev)
    {
        bool useAvx512 = Avx512BW.IsSupported && stride >= bpp + 64;
        bool useAvx2 = Avx2.IsSupported && stride >= bpp + 32;
        Vector512<byte> zero512 = Vector512<byte>.Zero;
        Vector512<byte> mask7F512 = Vector512.Create((byte)0x7F);
        Vector256<byte> zero256 = Vector256<byte>.Zero;
        Vector256<byte> mask7F256 = Vector256.Create((byte)0x7F);

        ulong sadNone = 0, sadSub = 0, sadUp = 0, sadAvg = 0, sadPaeth = 0;
        int lead = Math.Min(bpp, stride);
        for (int i = 0; i < lead; i++)
        {
            byte cv = Unsafe.Add(ref cur, i);
            Unsafe.Add(ref subRef, i) = cv;
            sadNone += (uint)Math.Abs((int)(sbyte)cv);
            sadSub += (uint)Math.Abs((int)(sbyte)cv);
            if (hasPrev)
            {
                byte bv = Unsafe.Add(ref prev, i);
                byte du = unchecked((byte)(cv - bv));
                byte da = unchecked((byte)(cv - (bv >> 1)));
                Unsafe.Add(ref upRef, i) = du;
                Unsafe.Add(ref avgRef, i) = da;
                Unsafe.Add(ref paethRef, i) = du;
                sadUp += (uint)Math.Abs((int)(sbyte)du);
                sadAvg += (uint)Math.Abs((int)(sbyte)da);
                sadPaeth += (uint)Math.Abs((int)(sbyte)du);
            }
            else
            {
                Unsafe.Add(ref avgRef, i) = cv;
                sadAvg += (uint)Math.Abs((int)(sbyte)cv);
            }
        }

        int idx = lead;
        if (hasPrev)
        {
            if (useAvx512 && idx + 64 <= stride)
            {
                Vector512<ulong> vNone = Vector512<ulong>.Zero;
                Vector512<ulong> vSub = Vector512<ulong>.Zero;
                Vector512<ulong> vUp = Vector512<ulong>.Zero;
                Vector512<ulong> vAvg = Vector512<ulong>.Zero;
                Vector512<ulong> vPaeth = Vector512<ulong>.Zero;

                for (; idx + 64 <= stride; idx += 64)
                {
                    Vector512<byte> c = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, idx));
                    Vector512<byte> a = Vector512.LoadUnsafe(ref Unsafe.Add(ref cur, idx - bpp));
                    Vector512<byte> b = Vector512.LoadUnsafe(ref Unsafe.Add(ref prev, idx));
                    Vector512<byte> d = Vector512.LoadUnsafe(ref Unsafe.Add(ref prev, idx - bpp));

                    Vector512<byte> dSub = Avx512BW.Subtract(c, a);
                    Vector512<byte> dUp = Avx512BW.Subtract(c, b);
                    Vector512<byte> xorAb = Vector512.Xor(a, b);
                    Vector512<byte> avg = Avx512BW.Add(
                        Vector512.BitwiseAnd(a, b),
                        Vector512.BitwiseAnd(Avx512BW.ShiftRightLogical(xorAb.AsUInt16(), 1).AsByte(), mask7F512));
                    Vector512<byte> dAvg = Avx512BW.Subtract(c, avg);

                    Vector512<short> pLo = PaethPredictor512(
                        Avx512BW.UnpackLow(a, zero512).AsInt16(),
                        Avx512BW.UnpackLow(b, zero512).AsInt16(),
                        Avx512BW.UnpackLow(d, zero512).AsInt16());
                    Vector512<short> pHi = PaethPredictor512(
                        Avx512BW.UnpackHigh(a, zero512).AsInt16(),
                        Avx512BW.UnpackHigh(b, zero512).AsInt16(),
                        Avx512BW.UnpackHigh(d, zero512).AsInt16());
                    Vector512<byte> dPaeth = Avx512BW.Subtract(c, Avx512BW.PackUnsignedSaturate(pLo, pHi));

                    dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, idx));
                    dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, idx));
                    dAvg.StoreUnsafe(ref Unsafe.Add(ref avgRef, idx));
                    dPaeth.StoreUnsafe(ref Unsafe.Add(ref paethRef, idx));

                    vNone = Avx512F.Add(vNone, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(c.AsSByte()), zero512).AsUInt64());
                    vSub = Avx512F.Add(vSub, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dSub.AsSByte()), zero512).AsUInt64());
                    vUp = Avx512F.Add(vUp, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dUp.AsSByte()), zero512).AsUInt64());
                    vAvg = Avx512F.Add(vAvg, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dAvg.AsSByte()), zero512).AsUInt64());
                    vPaeth = Avx512F.Add(vPaeth, Avx512BW.SumAbsoluteDifferences(Avx512BW.Abs(dPaeth.AsSByte()), zero512).AsUInt64());
                }

                sadNone += HorizontalSum512(vNone);
                sadSub += HorizontalSum512(vSub);
                sadUp += HorizontalSum512(vUp);
                sadAvg += HorizontalSum512(vAvg);
                sadPaeth += HorizontalSum512(vPaeth);
            }

            if (useAvx2 && idx + 32 <= stride)
            {
                Vector256<ulong> vNone = Vector256<ulong>.Zero;
                Vector256<ulong> vSub = Vector256<ulong>.Zero;
                Vector256<ulong> vUp = Vector256<ulong>.Zero;
                Vector256<ulong> vAvg = Vector256<ulong>.Zero;
                Vector256<ulong> vPaeth = Vector256<ulong>.Zero;

                for (; idx + 32 <= stride; idx += 32)
                {
                    Vector256<byte> c = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, idx));
                    Vector256<byte> a = Vector256.LoadUnsafe(ref Unsafe.Add(ref cur, idx - bpp));
                    Vector256<byte> b = Vector256.LoadUnsafe(ref Unsafe.Add(ref prev, idx));
                    Vector256<byte> d = Vector256.LoadUnsafe(ref Unsafe.Add(ref prev, idx - bpp));

                    Vector256<byte> dSub = Avx2.Subtract(c, a);
                    Vector256<byte> dUp = Avx2.Subtract(c, b);
                    Vector256<byte> xorAb = Avx2.Xor(a, b);
                    Vector256<byte> avg = Avx2.Add(
                        Avx2.And(a, b),
                        Avx2.And(Avx2.ShiftRightLogical(xorAb.AsUInt16(), 1).AsByte(), mask7F256));
                    Vector256<byte> dAvg = Avx2.Subtract(c, avg);

                    Vector256<short> pLo = PaethPredictor256(
                        Avx2.UnpackLow(a, zero256).AsInt16(),
                        Avx2.UnpackLow(b, zero256).AsInt16(),
                        Avx2.UnpackLow(d, zero256).AsInt16());
                    Vector256<short> pHi = PaethPredictor256(
                        Avx2.UnpackHigh(a, zero256).AsInt16(),
                        Avx2.UnpackHigh(b, zero256).AsInt16(),
                        Avx2.UnpackHigh(d, zero256).AsInt16());
                    Vector256<byte> dPaeth = Avx2.Subtract(c, Avx2.PackUnsignedSaturate(pLo, pHi));

                    dSub.StoreUnsafe(ref Unsafe.Add(ref subRef, idx));
                    dUp.StoreUnsafe(ref Unsafe.Add(ref upRef, idx));
                    dAvg.StoreUnsafe(ref Unsafe.Add(ref avgRef, idx));
                    dPaeth.StoreUnsafe(ref Unsafe.Add(ref paethRef, idx));

                    vNone = Avx2.Add(vNone, Avx2.SumAbsoluteDifferences(Avx2.Abs(c.AsSByte()), zero256).AsUInt64());
                    vSub = Avx2.Add(vSub, Avx2.SumAbsoluteDifferences(Avx2.Abs(dSub.AsSByte()), zero256).AsUInt64());
                    vUp = Avx2.Add(vUp, Avx2.SumAbsoluteDifferences(Avx2.Abs(dUp.AsSByte()), zero256).AsUInt64());
                    vAvg = Avx2.Add(vAvg, Avx2.SumAbsoluteDifferences(Avx2.Abs(dAvg.AsSByte()), zero256).AsUInt64());
                    vPaeth = Avx2.Add(vPaeth, Avx2.SumAbsoluteDifferences(Avx2.Abs(dPaeth.AsSByte()), zero256).AsUInt64());
                }

                sadNone += HorizontalSum(vNone);
                sadSub += HorizontalSum(vSub);
                sadUp += HorizontalSum(vUp);
                sadAvg += HorizontalSum(vAvg);
                sadPaeth += HorizontalSum(vPaeth);
            }

            if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && idx + 16 <= stride)
            {
                idx = FilterAdaptive5RowVector128(
                    ref cur, ref prev, ref subRef, ref upRef, ref avgRef, ref paethRef,
                    idx, stride, bpp, ref sadNone, ref sadSub, ref sadUp, ref sadAvg, ref sadPaeth);
            }

            for (; idx < stride; idx++)
            {
                byte cv = Unsafe.Add(ref cur, idx);
                byte av = Unsafe.Add(ref cur, idx - bpp);
                byte bv = Unsafe.Add(ref prev, idx);
                byte dv = Unsafe.Add(ref prev, idx - bpp);
                byte dSub = unchecked((byte)(cv - av));
                byte dUp = unchecked((byte)(cv - bv));
                byte dAvg = unchecked((byte)(cv - ((av + bv) >> 1)));
                byte dPaeth = unchecked((byte)(cv - PaethPredictor(av, bv, dv)));
                Unsafe.Add(ref subRef, idx) = dSub;
                Unsafe.Add(ref upRef, idx) = dUp;
                Unsafe.Add(ref avgRef, idx) = dAvg;
                Unsafe.Add(ref paethRef, idx) = dPaeth;
                sadNone += (uint)Math.Abs((int)(sbyte)cv);
                sadSub += (uint)Math.Abs((int)(sbyte)dSub);
                sadUp += (uint)Math.Abs((int)(sbyte)dUp);
                sadAvg += (uint)Math.Abs((int)(sbyte)dAvg);
                sadPaeth += (uint)Math.Abs((int)(sbyte)dPaeth);
            }
        }
        else
        {
            for (; idx < stride; idx++)
            {
                byte cv = Unsafe.Add(ref cur, idx);
                byte av = Unsafe.Add(ref cur, idx - bpp);
                byte dSub = unchecked((byte)(cv - av));
                byte dAvg = unchecked((byte)(cv - (av >> 1)));
                Unsafe.Add(ref subRef, idx) = dSub;
                Unsafe.Add(ref avgRef, idx) = dAvg;
                sadNone += (uint)Math.Abs((int)(sbyte)cv);
                sadSub += (uint)Math.Abs((int)(sbyte)dSub);
                sadAvg += (uint)Math.Abs((int)(sbyte)dAvg);
            }
        }

        byte bestFilter = 0;
        ulong bestSad = sadNone;
        if (sadSub < bestSad) { bestFilter = 1; bestSad = sadSub; }
        if (hasPrev && sadUp < bestSad) { bestFilter = 2; bestSad = sadUp; }
        if (sadAvg < bestSad) { bestFilter = 3; bestSad = sadAvg; }
        if (hasPrev && sadPaeth < bestSad) { bestFilter = 4; }

        dst = bestFilter;
        ref byte chosen = ref cur;
        if (bestFilter == 1) chosen = ref subRef;
        else if (bestFilter == 2) chosen = ref upRef;
        else if (bestFilter == 3) chosen = ref avgRef;
        else if (bestFilter == 4) chosen = ref paethRef;
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, 1), ref chosen, (uint)stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> PaethPredictor512(
        Vector512<short> a, Vector512<short> b, Vector512<short> c)
    {
        Vector512<short> pBase = Avx512BW.Subtract(Avx512BW.Add(a, b), Avx512BW.Add(c, c));
        Vector512<ushort> pa = Avx512BW.Abs(Avx512BW.Subtract(b, c));
        Vector512<ushort> pb = Avx512BW.Abs(Avx512BW.Subtract(a, c));
        Vector512<ushort> pc = Avx512BW.Abs(pBase);
        Vector512<short> ab = Vector512.ConditionalSelect(Vector512.GreaterThan(pa, pb).AsInt16(), b, a);
        Vector512<ushort> pMin = Vector512.Min(pa, pb);
        return Vector512.ConditionalSelect(Vector512.GreaterThan(pMin, pc).AsInt16(), c, ab);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> PaethPredictor256(
        Vector256<short> a, Vector256<short> b, Vector256<short> c)
    {
        Vector256<short> pBase = Avx2.Subtract(Avx2.Add(a, b), Avx2.Add(c, c));
        Vector256<short> pa = Avx2.Abs(Avx2.Subtract(b, c)).AsInt16();
        Vector256<short> pb = Avx2.Abs(Avx2.Subtract(a, c)).AsInt16();
        Vector256<short> pc = Avx2.Abs(pBase).AsInt16();
        Vector256<short> ab = Avx2.BlendVariable(a, b, Avx2.CompareGreaterThan(pa, pb));
        Vector256<short> pMin = Avx2.Min(pa, pb);
        return Avx2.BlendVariable(ab, c, Avx2.CompareGreaterThan(pMin, pc));
    }
}
