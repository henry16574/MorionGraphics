using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Dng.Core;

/// <summary>
/// 純託管 Adobe DNG / TIFF-EP 像素區塊解碼器：
/// 支援池化緩衝區、零複製未壓縮解包、多 Strip/Tile 平行解碼、AVX2 8/16-bit 向量解包、
/// 快速 10/12/14-bit 位元解包、ZLib/Deflate 與快速 SOF3 Lossless JPEG。
/// </summary>
internal static partial class DngPixelDecoder
{
    private static bool IsSupportedSampleLayout(DngIfdMetadata meta) =>
        meta.Predictor == 1 && meta.PlanarConfiguration == 1 && meta.SampleFormat == 1;

    public static bool TryDecodeDng(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (!DngContainerParser.TrySelectPrimaryIfd(data, out bool be, out DngIfdMetadata? meta)) return false;
        if (!IsSupportedSampleLayout(meta)) return false;
        if (meta.Width <= 0 || meta.Height <= 0 || (long)meta.Width * meta.Height > RgbaImage.MaxPixelCount) return false;

        int spp = meta.SamplesPerPixel == 0 ? 1 : meta.SamplesPerPixel;
        if (spp is < 1 or > 4 || (long)meta.Width * meta.Height * spp > int.MaxValue / 4) return false;
        int sampleCount = checked(meta.Width * meta.Height * spp);
        float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
        try
        {
            bool ok = meta.TileOffsets.Length > 0 && meta.TileWidth > 0 && meta.TileLength > 0
                ? DecodeTiled(data, be, meta, samples)
                : DecodeStriped(data, be, meta, samples);
            if (!ok) return false;
            image = DngDemosaicAndColor.ConvertRawToRgba(samples, meta);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(samples);
        }
    }

    public static bool TryDecodeDngInto(
        ReadOnlySpan<byte> data,
        Span<byte> dstRgba,
        out int width,
        out int height,
        [NotNullWhen(false)] out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        if (!DngContainerParser.TrySelectPrimaryIfd(data, out bool be, out DngIfdMetadata? meta))
        {
            error = "DNG_DECODE_FAILED: Invalid or unsupported Adobe DNG bitstream.";
            return false;
        }
        if (!IsSupportedSampleLayout(meta))
        {
            error = "DNG_DECODE_FAILED: Unsupported DNG Predictor, PlanarConfiguration, or SampleFormat.";
            return false;
        }
        if (meta.Width <= 0 || meta.Height <= 0 || (long)meta.Width * meta.Height > RgbaImage.MaxPixelCount)
        {
            error = "DNG_DECODE_FAILED: Invalid DNG dimensions.";
            return false;
        }

        DngContainerParser.ResolveCropRect(meta.Width, meta.Height, meta, out _, out _, out int cw, out int ch);
        bool swap = meta.Orientation is >= 5 and <= 8;
        int finalW = swap ? ch : cw;
        int finalH = swap ? cw : ch;
        int needBytes = checked(finalW * finalH * 4);
        if (dstRgba.Length < needBytes)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needBytes} bytes, got {dstRgba.Length}.";
            return false;
        }

        int spp = meta.SamplesPerPixel == 0 ? 1 : meta.SamplesPerPixel;
        if (spp is < 1 or > 4 || (long)meta.Width * meta.Height * spp > int.MaxValue / 4)
        {
            error = "DNG_DECODE_FAILED: Invalid SamplesPerPixel or buffer size.";
            return false;
        }
        int sampleCount = checked(meta.Width * meta.Height * spp);
        float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
        try
        {
            bool ok = meta.TileOffsets.Length > 0 && meta.TileWidth > 0 && meta.TileLength > 0
                ? DecodeTiled(data, be, meta, samples)
                : DecodeStriped(data, be, meta, samples);
            if (!ok)
            {
                error = "DNG_DECODE_FAILED: Failed to decode DNG pixel blocks.";
                return false;
            }
            DngDemosaicAndColor.ConvertRawToRgbaSpan(samples, meta, dstRgba, out width, out height);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(samples);
        }
    }

    public static bool TryDecodeDngPixmap(
        ReadOnlySpan<byte> data, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? pixmap)
    {
        pixmap = null;
        if (!DngContainerParser.TrySelectPrimaryIfd(data, out bool be, out DngIfdMetadata? meta)) return false;
        if (!IsSupportedSampleLayout(meta)) return false;
        if (meta.Width <= 0 || meta.Height <= 0 || (long)meta.Width * meta.Height > RgbaImage.MaxPixelCount) return false;

        int spp = meta.SamplesPerPixel == 0 ? 1 : meta.SamplesPerPixel;
        if (spp is < 1 or > 4 || (long)meta.Width * meta.Height * spp > int.MaxValue / 4) return false;
        int sampleCount = checked(meta.Width * meta.Height * spp);
        float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
        try
        {
            bool ok = meta.TileOffsets.Length > 0 && meta.TileWidth > 0 && meta.TileLength > 0
                ? DecodeTiled(data, be, meta, samples)
                : DecodeStriped(data, be, meta, samples);
            if (!ok) return false;
            pixmap = DngDemosaicAndColor.ConvertRawToPixmap(samples, meta, targetFormat);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(samples);
        }
    }

    private static bool DecodeStriped(ReadOnlySpan<byte> data, bool be, DngIfdMetadata meta, float[] samples)
    {
        int countStrips = meta.StripOffsets.Length;
        if (countStrips == 0) return false;
        int rowsPerStrip = meta.RowsPerStrip > 0 ? meta.RowsPerStrip : meta.Height;
        int spp = Math.Max(1, meta.SamplesPerPixel);

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && countStrips >= 4 && Environment.ProcessorCount > 1 && data.Length <= 64 * 1024 * 1024)
            return DecodeStripedParallel(data, be, meta, samples, countStrips, rowsPerStrip, spp);

        if ((long)countStrips * rowsPerStrip < meta.Height)
            samples.AsSpan(0, checked(meta.Width * meta.Height * spp)).Clear();

        for (int s = 0; s < countStrips; s++)
        {
            int off = (int)meta.StripOffsets[s];
            int count = s < meta.StripByteCounts.Length ? (int)meta.StripByteCounts[s] : data.Length - off;
            if (off < 0 || count <= 0 || (long)off + count > data.Length) return false;

            long yStartLong = (long)s * rowsPerStrip;
            if (yStartLong >= meta.Height) break;
            int yStart = (int)yStartLong;
            int rowCount = Math.Min(rowsPerStrip, meta.Height - yStart);
            if (rowCount <= 0) break;

            Span<float> dst = samples.AsSpan(checked(yStart * meta.Width * spp), checked(rowCount * meta.Width * spp));
            if (!DecodeBlockInto(data.Slice(off, count), meta.Compression, be, meta.Width, rowCount, meta.BitsPerSample, spp, dst))
                return false;
        }
        return true;
    }

    private static bool DecodeTiled(ReadOnlySpan<byte> data, bool be, DngIfdMetadata meta, float[] samples)
    {
        int tw = meta.TileWidth, th = meta.TileLength, spp = Math.Max(1, meta.SamplesPerPixel);
        if (tw <= 0 || th <= 0 || (long)tw * th > RgbaImage.MaxPixelCount || (long)tw * th * spp > int.MaxValue / 4) return false;
        int tilesX = (meta.Width + tw - 1) / tw;
        int tilesY = (meta.Height + th - 1) / th;
        long totalTilesLong = (long)tilesX * tilesY;
        if (totalTilesLong <= 0 || totalTilesLong > meta.TileOffsets.Length || totalTilesLong > int.MaxValue) return false;
        int totalTiles = (int)totalTilesLong;
        int tileSampleCount = checked(tw * th * spp);

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && totalTiles >= 4 && Environment.ProcessorCount > 1 && data.Length <= 64 * 1024 * 1024)
            return DecodeTiledParallel(data, be, meta, samples, tw, th, spp, tilesX, totalTiles, tileSampleCount);

        float[] tileSamples = ArrayPool<float>.Shared.Rent(tileSampleCount);
        try
        {
            for (int ty = 0; ty < tilesY; ty++)
            {
                for (int tx = 0; tx < tilesX; tx++)
                {
                    int idx = (ty * tilesX) + tx;
                    int off = (int)meta.TileOffsets[idx];
                    int count = idx < meta.TileByteCounts.Length ? (int)meta.TileByteCounts[idx] : data.Length - off;
                    if (off < 0 || count <= 0 || (long)off + count > data.Length) return false;

                    if (!DecodeBlockInto(data.Slice(off, count), meta.Compression, be, tw, th, meta.BitsPerSample, spp, tileSamples.AsSpan(0, tileSampleCount)))
                        return false;

                    CopyTileToFrame(tileSamples, tw, th, spp, tx, ty, meta.Width, meta.Height, samples);
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tileSamples);
        }
    }

    private static bool DecodeStripedParallel(
        ReadOnlySpan<byte> data, bool be, DngIfdMetadata meta, float[] samples, int countStrips, int rowsPerStrip, int spp)
    {
        if ((long)countStrips * rowsPerStrip < meta.Height)
            samples.AsSpan(0, checked(meta.Width * meta.Height * spp)).Clear();
        int dataLen = data.Length;
        byte[] copied = ArrayPool<byte>.Shared.Rent(dataLen);
        try
        {
            data.CopyTo(copied);
            int failed = 0;
            Parallel.For(0, countStrips, s =>
            {
                if (Volatile.Read(ref failed) != 0) return;
                int off = (int)meta.StripOffsets[s];
                int count = s < meta.StripByteCounts.Length ? (int)meta.StripByteCounts[s] : dataLen - off;
                if (off < 0 || count <= 0 || (long)off + count > dataLen) { Volatile.Write(ref failed, 1); return; }
                long yStartLong = (long)s * rowsPerStrip;
                if (yStartLong >= meta.Height) return;
                int yStart = (int)yStartLong;
                int rowCount = Math.Min(rowsPerStrip, meta.Height - yStart);
                if (rowCount <= 0) return;
                Span<float> dst = samples.AsSpan(checked(yStart * meta.Width * spp), checked(rowCount * meta.Width * spp));
                if (!DecodeBlockInto(copied.AsSpan(off, count), meta.Compression, be, meta.Width, rowCount, meta.BitsPerSample, spp, dst))
                    Volatile.Write(ref failed, 1);
            });
            return failed == 0;
        }
        finally { ArrayPool<byte>.Shared.Return(copied); }
    }

    private static bool DecodeTiledParallel(
        ReadOnlySpan<byte> data, bool be, DngIfdMetadata meta, float[] samples, int tw, int th, int spp, int tilesX, int totalTiles, int tileSampleCount)
    {
        int dataLen = data.Length;
        byte[] copied = ArrayPool<byte>.Shared.Rent(dataLen);
        try
        {
            data.CopyTo(copied);
            int failed = 0;
            Parallel.For(0, totalTiles, idx =>
            {
                if (Volatile.Read(ref failed) != 0) return;
                int ty = idx / tilesX, tx = idx % tilesX;
                int off = (int)meta.TileOffsets[idx];
                int count = idx < meta.TileByteCounts.Length ? (int)meta.TileByteCounts[idx] : dataLen - off;
                if (off < 0 || count <= 0 || (long)off + count > dataLen) { Volatile.Write(ref failed, 1); return; }
                float[] tileBuf = ArrayPool<float>.Shared.Rent(tileSampleCount);
                try
                {
                    if (!DecodeBlockInto(copied.AsSpan(off, count), meta.Compression, be, tw, th, meta.BitsPerSample, spp, tileBuf.AsSpan(0, tileSampleCount)))
                    { Volatile.Write(ref failed, 1); return; }
                    CopyTileToFrame(tileBuf, tw, th, spp, tx, ty, meta.Width, meta.Height, samples);
                }
                finally { ArrayPool<float>.Shared.Return(tileBuf); }
            });
            return failed == 0;
        }
        finally { ArrayPool<byte>.Shared.Return(copied); }
    }

    private static void CopyTileToFrame(
        float[] tileSamples, int tw, int th, int spp, int tx, int ty, int frameW, int frameH, float[] frameSamples)
    {
        int px0 = tx * tw, py0 = ty * th;
        int copyW = Math.Min(tw, frameW - px0);
        int copyH = Math.Min(th, frameH - py0);
        int rowCopy = copyW * spp;
        for (int y = 0; y < copyH; y++)
        {
            int srcRow = y * tw * spp;
            int dstRow = (((py0 + y) * frameW) + px0) * spp;
            tileSamples.AsSpan(srcRow, rowCopy).CopyTo(frameSamples.AsSpan(dstRow, rowCopy));
        }
    }

    private static bool DecodeBlockInto(
        ReadOnlySpan<byte> payload, int compression, bool be, int w, int h, int bps, int spp, Span<float> dstSamples)
    {
        if (compression == 7)
            return DngLosslessJpegDecoder.TryDecodeInto(payload, w, h, spp, dstSamples);

        if (w <= 0 || h <= 0 || spp <= 0 || (long)w * h * spp > dstSamples.Length) return false;
        int totalSamples = checked(w * h * spp);
        long requiredBytes = (((long)totalSamples * bps) + 7) / 8;
        if (bps is <= 0 or > 16 || requiredBytes <= 0 || requiredBytes > 256_000_000L) return false;

        if (compression == 1)
        {
            if (payload.Length < requiredBytes) return false;
            UnpackRawSamplesInto(payload, totalSamples, bps, be, dstSamples);
            return true;
        }

        if (compression is 8 or 32946)
        {
            int reqInt = (int)requiredBytes;
            byte[] srcRented = ArrayPool<byte>.Shared.Rent(payload.Length);
            byte[] rawRented = ArrayPool<byte>.Shared.Rent(reqInt + 64);
            try
            {
                payload.CopyTo(srcRented);
                using var ms = new MemoryStream(srcRented, 0, payload.Length, writable: false);
                using var zs = new ZLibStream(ms, CompressionMode.Decompress, leaveOpen: true);
                int totalRead = 0;
                while (totalRead < reqInt)
                {
                    int read = zs.Read(rawRented, totalRead, reqInt - totalRead);
                    if (read <= 0) break;
                    totalRead += read;
                }
                if (totalRead < reqInt) return false;
                UnpackRawSamplesInto(rawRented.AsSpan(0, totalRead), totalSamples, bps, be, dstSamples);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rawRented);
                ArrayPool<byte>.Shared.Return(srcRented);
            }
        }

        return false;
    }

    internal static void UnpackRawSamplesInto(
        ReadOnlySpan<byte> raw, int totalSamples, int bps, bool be, Span<float> dst)
    {
        ref byte sRef = ref MemoryMarshal.GetReference(raw);
        ref float dRef = ref MemoryMarshal.GetReference(dst);

        if (bps == 8)
        {
            int n = Math.Min(totalSamples, raw.Length);
            int i = 0;
            if (Avx2.IsSupported && n >= 8)
            {
                for (; i + 8 <= n; i += 8)
                {
                    Vector128<byte> b8 = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRef, i))).AsByte();
                    Vector256<int> vi = Avx2.ConvertToVector256Int32(b8);
                    Avx.ConvertToVector256Single(vi).StoreUnsafe(ref dRef, (nuint)i);
                }
            }
            else if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && n >= 4)
            {
                i = UnpackRaw8Vector128(ref sRef, ref dRef, n);
            }
            for (; i < n; i++)
                Unsafe.Add(ref dRef, i) = Unsafe.Add(ref sRef, i);
            return;
        }

        if (bps == 16)
        {
            int n = Math.Min(totalSamples, raw.Length / 2);
            int i = 0;
            if (!be && Avx2.IsSupported && n >= 8)
            {
                for (; i + 8 <= n; i += 8)
                {
                    Vector128<ushort> u16 = Vector128.LoadUnsafe(ref Unsafe.As<byte, ushort>(ref Unsafe.Add(ref sRef, i * 2)));
                    Vector256<int> vi = Avx2.ConvertToVector256Int32(u16);
                    Avx.ConvertToVector256Single(vi).StoreUnsafe(ref dRef, (nuint)i);
                }
            }
            else if (be && Ssse3.IsSupported && Avx2.IsSupported && n >= 8)
            {
                Vector128<byte> bswap = Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14);
                for (; i + 8 <= n; i += 8)
                {
                    Vector128<byte> raw16 = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRef, i * 2));
                    Vector128<ushort> u16 = Ssse3.Shuffle(raw16, bswap).AsUInt16();
                    Vector256<int> vi = Avx2.ConvertToVector256Int32(u16);
                    Avx.ConvertToVector256Single(vi).StoreUnsafe(ref dRef, (nuint)i);
                }
            }
            else if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && n >= 4)
            {
                i = UnpackRaw16Vector128(ref sRef, ref dRef, n, be);
            }
            for (; i < n; i++)
            {
                ushort v = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref sRef, i * 2));
                if (be == BitConverter.IsLittleEndian) v = BinaryPrimitives.ReverseEndianness(v);
                Unsafe.Add(ref dRef, i) = v;
            }
            return;
        }

        if (bps == 12)
        {
            int i = 0, b = 0;
            while (i + 2 <= totalSamples && b + 3 <= raw.Length)
            {
                uint b0 = Unsafe.Add(ref sRef, b);
                uint b1 = Unsafe.Add(ref sRef, b + 1);
                uint b2 = Unsafe.Add(ref sRef, b + 2);
                Unsafe.Add(ref dRef, i) = (b0 << 4) | (b1 >> 4);
                Unsafe.Add(ref dRef, i + 1) = ((b1 & 0x0Fu) << 8) | b2;
                i += 2;
                b += 3;
            }
            if (i < totalSamples && b + 2 <= raw.Length)
                Unsafe.Add(ref dRef, i) = ((uint)Unsafe.Add(ref sRef, b) << 4) | ((uint)Unsafe.Add(ref sRef, b + 1) >> 4);
            return;
        }

        if (bps == 10)
        {
            int i = 0, b = 0;
            while (i + 4 <= totalSamples && b + 5 <= raw.Length)
            {
                uint b0 = Unsafe.Add(ref sRef, b);
                uint b1 = Unsafe.Add(ref sRef, b + 1);
                uint b2 = Unsafe.Add(ref sRef, b + 2);
                uint b3 = Unsafe.Add(ref sRef, b + 3);
                uint b4 = Unsafe.Add(ref sRef, b + 4);
                Unsafe.Add(ref dRef, i) = (b0 << 2) | (b1 >> 6);
                Unsafe.Add(ref dRef, i + 1) = ((b1 & 0x3Fu) << 4) | (b2 >> 4);
                Unsafe.Add(ref dRef, i + 2) = ((b2 & 0x0Fu) << 6) | (b3 >> 2);
                Unsafe.Add(ref dRef, i + 3) = ((b3 & 0x03u) << 8) | b4;
                i += 4;
                b += 5;
            }
            UnpackBitStreamTail(raw, totalSamples, 10, ref i, (long)b * 8L, dst);
            return;
        }

        if (bps == 14)
        {
            int i = 0, b = 0;
            while (i + 4 <= totalSamples && b + 7 <= raw.Length)
            {
                ulong b0 = Unsafe.Add(ref sRef, b);
                ulong b1 = Unsafe.Add(ref sRef, b + 1);
                ulong b2 = Unsafe.Add(ref sRef, b + 2);
                ulong b3 = Unsafe.Add(ref sRef, b + 3);
                ulong b4 = Unsafe.Add(ref sRef, b + 4);
                ulong b5 = Unsafe.Add(ref sRef, b + 5);
                ulong b6 = Unsafe.Add(ref sRef, b + 6);
                Unsafe.Add(ref dRef, i) = (b0 << 6) | (b1 >> 2);
                Unsafe.Add(ref dRef, i + 1) = ((b1 & 0x03UL) << 12) | (b2 << 4) | (b3 >> 4);
                Unsafe.Add(ref dRef, i + 2) = ((b3 & 0x0FUL) << 10) | (b4 << 2) | (b5 >> 6);
                Unsafe.Add(ref dRef, i + 3) = ((b5 & 0x3FUL) << 8) | b6;
                i += 4;
                b += 7;
            }
            UnpackBitStreamTail(raw, totalSamples, 14, ref i, (long)b * 8L, dst);
            return;
        }

        int startIdx = 0;
        UnpackBitStreamTail(raw, totalSamples, bps, ref startIdx, 0, dst);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int UnpackRaw8Vector128(ref byte sRef, ref float dRef, int n)
    {
        int i = 0;
        Vector128<byte> zero = Vector128<byte>.Zero;
        if (Sse2.IsSupported)
        {
            for (; i + 4 <= n; i += 4)
            {
                Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte();
                Vector128<ushort> u16 = Sse2.UnpackLow(b4, zero).AsUInt16();
                Vector128<int> i32 = Sse2.UnpackLow(u16, zero.AsUInt16()).AsInt32();
                Sse2.ConvertToVector128Single(i32).StoreUnsafe(ref dRef, (nuint)i);
            }
            return i;
        }

        for (; i + 4 <= n; i += 4)
        {
            Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, i))).AsByte();
            Vector128<uint> u32 = Vector128.WidenLower(Vector128.WidenLower(b4));
            Vector128.ConvertToSingle(u32).StoreUnsafe(ref dRef, (nuint)i);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int UnpackRaw16Vector128(ref byte sRef, ref float dRef, int n, bool be)
    {
        int i = 0;
        Vector128<ushort> zero = Vector128<ushort>.Zero;
        Vector128<byte> bswap = Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 0, 0, 0, 0, 0, 0, 0, 0);
        if (Sse2.IsSupported)
        {
            for (; i + 4 <= n; i += 4)
            {
                Vector128<byte> raw8 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRef, i * 2))).AsByte();
                if (be)
                    raw8 = Ssse3.IsSupported ? Ssse3.Shuffle(raw8, bswap) : Vector128.ShuffleNative(raw8, bswap);
                Vector128<int> i32 = Sse2.UnpackLow(raw8.AsUInt16(), zero).AsInt32();
                Sse2.ConvertToVector128Single(i32).StoreUnsafe(ref dRef, (nuint)i);
            }
            return i;
        }

        for (; i + 4 <= n; i += 4)
        {
            Vector128<byte> raw8 = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRef, i * 2))).AsByte();
            if (be)
                raw8 = Vector128.ShuffleNative(raw8, bswap);
            Vector128<uint> u32 = Vector128.WidenLower(raw8.AsUInt16());
            Vector128.ConvertToSingle(u32).StoreUnsafe(ref dRef, (nuint)i);
        }
        return i;
    }

    private static void UnpackBitStreamTail(
        ReadOnlySpan<byte> raw, int totalSamples, int bps, ref int idx, long bitPos, Span<float> dst)
    {
        long totalBits = (long)raw.Length * 8L;
        for (; idx < totalSamples && bitPos + bps <= totalBits; idx++)
        {
            int v = 0;
            for (int bitIdx = 0; bitIdx < bps; bitIdx++)
            {
                int byteIdx = (int)(bitPos >> 3);
                int bit = (raw[byteIdx] >> (7 - (int)(bitPos & 7L))) & 1;
                v = (v << 1) | bit;
                bitPos++;
            }
            dst[idx] = v;
        }
    }

    /// <summary>純託管 ITU-T T.81 Lossless JPEG (SOF3) 解碼器包裝（委派至高速實作）。</summary>
    internal static bool TryDecodeLosslessJpegSof3(
        ReadOnlySpan<byte> jpeg, int expectedW, int expectedH, int expectedSpp, [NotNullWhen(true)] out float[]? samples)
    {
        int n = Math.Max(1, expectedW * expectedH * Math.Max(1, expectedSpp));
        float[] buf = new float[n];
        if (DngLosslessJpegDecoder.TryDecodeInto(jpeg, expectedW, expectedH, expectedSpp, buf))
        {
            samples = buf;
            return true;
        }
        samples = null;
        return false;
    }
}
