using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>純 .NET 10 BCL 零相依 PNG 解碼與編碼器（支援 1/2/4/8/16-bit 灰階／RGB／PLTE／RGBA、Adam7 交錯、APNG 動畫、色彩空間與自適應濾波編碼）。</summary>
public static partial class PngCodec
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static bool IsPng(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[..8].SequenceEqual(Signature);

    public static bool TryDecode(ReadOnlySpan<byte> pngBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error) =>
        TryDecodeCore(pngBytes, reusableRgba: null, out image, out _, out _, out _, out error, maxDegreeOfParallelism: 1);

    /// <summary>將 PNG 解碼為 RGBA8888 影像並可控制內部平行度（<c>1</c> 表示停用 Ping-Pong 背景執行緒以避免批次平行搶佔）。</summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> pngBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error, int maxDegreeOfParallelism) =>
        TryDecodeCore(pngBytes, reusableRgba: null, out image, out _, out _, out _, out error, maxDegreeOfParallelism);

    /// <summary>將 8-bit 非交錯 PNG 直接解碼至呼叫端緩衝區 <paramref name="dstRgba"/>，避免大型影像配置的 LOH 壓力。</summary>
    internal static bool TryDecodeInto(
        ReadOnlySpan<byte> pngBytes, byte[] dstRgba,
        out int width, out int height, out bool hasNonOpaqueAlpha, out string? error, int maxDegreeOfParallelism = 1)
    {
        if (TryDecodeCore(pngBytes, dstRgba, out RgbaImage? fallbackImg, out width, out height, out hasNonOpaqueAlpha, out error, maxDegreeOfParallelism))
        {
            if (fallbackImg is not null)
            {
                int needed = fallbackImg.Width * fallbackImg.Height * 4;
                if (dstRgba.Length < needed)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {dstRgba.Length}.";
                    return false;
                }
                fallbackImg.Pixels.Slice(0, needed).CopyTo(dstRgba);
            }
            return true;
        }
        return false;
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> pngBytes, byte[]? reusableRgba,
        out RgbaImage? image, out int width, out int height, out bool hasAlpha, out string? error, int maxDegreeOfParallelism)
    {
        image = null;
        width = 0;
        height = 0;
        hasAlpha = false;
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(Signature))
        {
            error = "PNG_DECODE_FAILED: Invalid PNG file signature.";
            return false;
        }

        int pos = 8;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool seenIhdr = false;
        byte[]? palette = null, transparency = null;
        int firstIdatStart = -1, firstIdatLen = 0, idatCount = 0;
        long totalIdatLen = 0;

        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if (len > int.MaxValue || dataStart + (int)len + 4 > pngBytes.Length)
            {
                error = "PNG_DECODE_FAILED: Truncated PNG chunk.";
                return false;
            }

            ReadOnlySpan<byte> chunk = pngBytes.Slice(dataStart, (int)len);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (chunk.Length < 13)
                {
                    error = "PNG_DECODE_FAILED: Malformed IHDR chunk.";
                    return false;
                }
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8];
                colorType = chunk[9];
                interlace = chunk[12];
                seenIhdr = true;
            }
            else if (type.SequenceEqual("PLTE"u8)) palette = chunk.ToArray();
            else if (type.SequenceEqual("tRNS"u8)) transparency = chunk.ToArray();
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (idatCount == 0)
                {
                    firstIdatStart = dataStart;
                    firstIdatLen = (int)len;
                }
                totalIdatLen += len;
                if (totalIdatLen > int.MaxValue)
                {
                    error = "PNG_DECODE_FAILED: IDAT total length exceeds limit.";
                    return false;
                }
                idatCount++;
            }
            else if (type.SequenceEqual("IEND"u8)) break;

            pos = dataStart + (int)len + 4;
        }

        if (!seenIhdr || width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount ||
            !IsValidColorTypeAndBitDepth(colorType, bitDepth) || (interlace is not (0 or 1)))
        {
            error = "PNG_DECODE_FAILED: Unsupported PNG color type, bit depth, dimensions, or interlace method.";
            return false;
        }

        if (bitDepth != 8 || interlace != 0)
        {
            if (!TryDecodeAdvanced(pngBytes, out image, out error))
                return false;
            width = image.Width;
            height = image.Height;
            hasAlpha = image.HasNonOpaqueAlpha;
            return true;
        }

        int bpp = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (bpp == 0 || idatCount == 0)
        {
            error = bpp == 0
                ? $"PNG_DECODE_FAILED: Unsupported PNG color type {colorType}."
                : "PNG_DECODE_FAILED: Missing IDAT chunk.";
            return false;
        }

        int idatLenInt = (int)totalIdatLen;
        byte[]? idatRented = null;
        ReadOnlySpan<byte> idatSpan;
        if (idatCount == 1)
        {
            idatSpan = pngBytes.Slice(firstIdatStart, firstIdatLen);
        }
        else
        {
            idatRented = ArrayPool<byte>.Shared.Rent(idatLenInt);
            int dstOff = 0;
            int scanPos = 8;
            while (scanPos + 12 <= pngBytes.Length && dstOff < idatLenInt)
            {
                int chunkLen = (int)BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(scanPos, 4));
                ReadOnlySpan<byte> type = pngBytes.Slice(scanPos + 4, 4);
                int dataStart = scanPos + 8;
                if (type.SequenceEqual("IDAT"u8))
                {
                    pngBytes.Slice(dataStart, chunkLen).CopyTo(idatRented.AsSpan(dstOff));
                    dstOff += chunkLen;
                }
                else if (type.SequenceEqual("IEND"u8)) break;
                scanPos = dataStart + chunkLen + 4;
            }
            idatSpan = idatRented.AsSpan(0, idatLenInt);
        }

        int stride = width * bpp;
        int rowBytes = stride + 1;
        int totalScanBytes = checked(rowBytes * height);
        bool directRgba = colorType == 6;
        bool directRgb24 = colorType == 2 && transparency is null;
        bool streamDirect = directRgba || directRgb24;
        // Hybrid L2-aware dispatch: small PNGs (<= 64 KB) use pure-C# PngFastZlib (with +48 slack bytes for AVX 32-byte copies);
        // larger PNGs stream through native zlib-ng-backed ZLibStream in a 256 KB L2-resident strip buffer (462 us faster on 1024x768).
        bool useFastManagedZlib = totalScanBytes <= 65536;
        int streamCap = streamDirect ? Math.Clamp(262144 / rowBytes, 1, height) * rowBytes : totalScanBytes;
        int scanBufLen = useFastManagedZlib ? totalScanBytes + 48 : streamCap;
        byte[] scanlines = ArrayPool<byte>.Shared.Rent(scanBufLen);
        byte[]? prevRow = streamDirect ? null : ArrayPool<byte>.Shared.Rent(stride);
        byte[]? curRow = streamDirect ? null : ArrayPool<byte>.Shared.Rent(stride);
        if (prevRow is not null) Array.Clear(prevRow, 0, stride);
        int rgbaLen = width * height * 4;
        if (reusableRgba is not null && reusableRgba.Length < rgbaLen)
        {
            ArrayPool<byte>.Shared.Return(scanlines);
            if (prevRow is not null) ArrayPool<byte>.Shared.Return(prevRow);
            if (curRow is not null) ArrayPool<byte>.Shared.Return(curRow);
            if (idatRented is not null) ArrayPool<byte>.Shared.Return(idatRented);
            error = $"DECODE_BUFFER_TOO_SMALL: Required {rgbaLen} bytes, got {reusableRgba.Length}.";
            return false;
        }
        byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(rgbaLen);
        hasAlpha = false;

        try
        {
            if (useFastManagedZlib &&
                PngFastZlib.TryDecompressZlib(idatSpan, scanlines.AsSpan(0, totalScanBytes + 48), totalScanBytes, out int fastWritten) &&
                fastWritten == totalScanBytes)
            {
                if (directRgba)
                {
                    bool rowAlpha = false;
                    for (int y = 0; y < height; y++)
                    {
                        int srcOffset = y * rowBytes;
                        byte filter = scanlines[srcOffset];
                        if (filter >= 5)
                        {
                            error = $"PNG_DECODE_FAILED: Invalid PNG filter type {filter}.";
                            return false;
                        }
                        ReadOnlySpan<byte> srcRow = scanlines.AsSpan(srcOffset + 1, stride);
                        Span<byte> dstRow = rgba.AsSpan(y * stride, stride);
                        ReadOnlySpan<byte> prevSpan = y > 0 ? rgba.AsSpan((y - 1) * stride, stride) : ReadOnlySpan<byte>.Empty;
                        if (UnfilterRowBpp4(filter, srcRow, dstRow, prevSpan, y > 0))
                            rowAlpha = true;
                    }
                    hasAlpha = rowAlpha;
                }
                else if (directRgb24)
                {
                    int rgbaStride = width * 4;
                    for (int y = 0; y < height; y++)
                    {
                        int srcOffset = y * rowBytes;
                        byte filter = scanlines[srcOffset];
                        if (filter >= 5)
                        {
                            error = $"PNG_DECODE_FAILED: Invalid PNG filter type {filter}.";
                            return false;
                        }
                        ReadOnlySpan<byte> srcRow = scanlines.AsSpan(srcOffset + 1, stride);
                        Span<byte> dstRow = rgba.AsSpan(y * rgbaStride, rgbaStride);
                        ReadOnlySpan<byte> prevSpan = y > 0 ? rgba.AsSpan((y - 1) * rgbaStride, rgbaStride) : ReadOnlySpan<byte>.Empty;
                        UnfilterRowRgb24ToRgba(filter, srcRow, dstRow, prevSpan, y > 0, width);
                    }
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        int srcOffset = y * rowBytes;
                        byte filter = scanlines[srcOffset];
                        if (filter >= 5)
                        {
                            error = $"PNG_DECODE_FAILED: Invalid PNG filter type {filter}.";
                            return false;
                        }
                        ReadOnlySpan<byte> srcRow = scanlines.AsSpan(srcOffset + 1, stride);
                        Span<byte> dstRow = curRow.AsSpan(0, stride);
                        ReadOnlySpan<byte> prevSpan = y > 0 ? prevRow.AsSpan(0, stride) : ReadOnlySpan<byte>.Empty;
                        UnfilterRowGeneral(filter, bpp, srcRow, dstRow, prevSpan, y > 0);
                        ExpandRowToRgba(curRow!, rgba, y * width * 4, width, colorType, palette, transparency);
                        (prevRow, curRow) = (curRow, prevRow);
                    }
                    hasAlpha = (colorType == 4 || transparency is not null) && RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
                }
            }
            else
            {
                if (idatRented is null)
                {
                    idatRented = ArrayPool<byte>.Shared.Rent(idatLenInt);
                    idatSpan.CopyTo(idatRented);
                }
                using var compressedStream = new MemoryStream(idatRented, 0, idatLenInt, writable: false);
                if (streamDirect)
                {
                    if (maxDegreeOfParallelism != 1 && !Thread.CurrentThread.IsThreadPoolThread && totalScanBytes >= 262_144 && Environment.ProcessorCount > 1)
                    {
                        if (TryStreamDirectPingPong(
                                compressedStream, scanlines, streamCap, rowBytes, stride, width, height,
                                directRgba, rgba, out bool ppAlpha, out error))
                        {
                            hasAlpha = ppAlpha;
                        }
                        else
                        {
                            return false;
                        }
                    }
                    else
                    {
                        int rowsDecoded = 0;
                        int buffered = 0;
                        int rgbaStride = width * 4;
                        bool rowAlpha = false;
                        try
                        {
                            using var z = new ZLibStream(compressedStream, CompressionMode.Decompress, leaveOpen: true);
                            while (rowsDecoded < height)
                            {
                                int read = z.Read(scanlines, buffered, streamCap - buffered);
                                if (read <= 0) break;
                                buffered += read;

                                int availRows = Math.Min(buffered / rowBytes, height - rowsDecoded);
                                if (availRows > 0)
                                {
                                    UnfilterStrip(scanlines, rowBytes, stride, rgbaStride, width, rowsDecoded, availRows, directRgba, rgba, ref rowAlpha);
                                    int consumed = availRows * rowBytes;
                                    int remain = buffered - consumed;
                                    if (remain > 0)
                                        Buffer.BlockCopy(scanlines, consumed, scanlines, 0, remain);
                                    buffered = remain;
                                    rowsDecoded += availRows;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            error = $"PNG_DECODE_FAILED: ZLib decompression error: {ex.Message}";
                            return false;
                        }

                        if (rowsDecoded < height)
                        {
                            error = "PNG_DECODE_FAILED: Incomplete decompressed scanline buffer.";
                            return false;
                        }
                        hasAlpha = rowAlpha;
                    }
                }
                else
                {
                    int totalRead = 0;
                    try
                    {
                        using var z = new ZLibStream(compressedStream, CompressionMode.Decompress, leaveOpen: true);
                        while (totalRead < totalScanBytes)
                        {
                            int read = z.Read(scanlines, totalRead, totalScanBytes - totalRead);
                            if (read <= 0) break;
                            totalRead += read;
                        }
                        if (totalRead == totalScanBytes)
                        {
                            // Drain trailing bytes to trigger ZLibStream Adler-32 trailer validation.
                            Span<byte> drain = stackalloc byte[64];
                            int drained = 0;
                            while (drained < 4096 && z.Read(drain) > 0) drained += drain.Length;
                        }
                    }
                    catch (Exception ex)
                    {
                        error = $"PNG_DECODE_FAILED: ZLib decompression error: {ex.Message}";
                        return false;
                    }

                    if (totalRead < totalScanBytes)
                    {
                        error = "PNG_DECODE_FAILED: Incomplete decompressed scanline buffer.";
                        return false;
                    }

                    for (int y = 0; y < height; y++)
                    {
                        int srcOffset = y * rowBytes;
                        byte filter = scanlines[srcOffset];
                        if (filter >= 5)
                        {
                            error = $"PNG_DECODE_FAILED: Invalid PNG filter type {filter}.";
                            return false;
                        }
                        ReadOnlySpan<byte> srcRow = scanlines.AsSpan(srcOffset + 1, stride);
                        Span<byte> dstRow = curRow.AsSpan(0, stride);
                        ReadOnlySpan<byte> prevSpan = y > 0 ? prevRow.AsSpan(0, stride) : ReadOnlySpan<byte>.Empty;
                        UnfilterRowGeneral(filter, bpp, srcRow, dstRow, prevSpan, y > 0);
                        ExpandRowToRgba(curRow!, rgba, y * width * 4, width, colorType, palette, transparency);
                        (prevRow, curRow) = (curRow, prevRow);
                    }
                    hasAlpha = (colorType == 4 || transparency is not null) && RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
                }
            }
        }
        finally
        {
            if (idatRented is not null) ArrayPool<byte>.Shared.Return(idatRented);
            ArrayPool<byte>.Shared.Return(scanlines);
            if (prevRow is not null) ArrayPool<byte>.Shared.Return(prevRow);
            if (curRow is not null) ArrayPool<byte>.Shared.Return(curRow);
        }

        image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasAlpha) : null;
        error = null;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterStrip(
        byte[] srcBuf, int rowBytes, int stride, int rgbaStride, int width,
        int startRow, int availRows, bool directRgba, byte[] rgba, ref bool rowAlpha)
    {
        if (directRgba)
        {
            for (int r = 0; r < availRows; r++)
            {
                int y = startRow + r;
                int srcOffset = r * rowBytes;
                byte filter = srcBuf[srcOffset];
                ReadOnlySpan<byte> srcRow = srcBuf.AsSpan(srcOffset + 1, stride);
                Span<byte> dstRow = rgba.AsSpan(y * stride, stride);
                ReadOnlySpan<byte> prevSpan = y > 0 ? rgba.AsSpan((y - 1) * stride, stride) : ReadOnlySpan<byte>.Empty;
                if (UnfilterRowBpp4(filter, srcRow, dstRow, prevSpan, y > 0))
                    rowAlpha = true;
            }
        }
        else
        {
            for (int r = 0; r < availRows; r++)
            {
                int y = startRow + r;
                int srcOffset = r * rowBytes;
                byte filter = srcBuf[srcOffset];
                ReadOnlySpan<byte> srcRow = srcBuf.AsSpan(srcOffset + 1, stride);
                Span<byte> dstRow = rgba.AsSpan(y * rgbaStride, rgbaStride);
                ReadOnlySpan<byte> prevSpan = y > 0 ? rgba.AsSpan((y - 1) * rgbaStride, rgbaStride) : ReadOnlySpan<byte>.Empty;
                UnfilterRowRgb24ToRgba(filter, srcRow, dstRow, prevSpan, y > 0, width);
            }
        }
    }

    private static bool TryStreamDirectPingPong(
        Stream compressedStream, byte[] bufA, int streamCap, int rowBytes, int stride,
        int width, int height, bool directRgba, byte[] rgba, out bool hasAlpha, out string? error)
    {
        hasAlpha = false;
        error = null;
        int rgbaStride = width * 4;
        byte[] bufB = ArrayPool<byte>.Shared.Rent(streamCap);
        byte[] carry = ArrayPool<byte>.Shared.Rent(streamCap);
        try
        {
            byte[] fillBuf = bufA;
            byte[] workBuf = bufB;
            int workStart = 0, workRows = 0;
            bool workHasData = false;
            bool workerAlpha = false;
            bool workerStop = false;
            using var workReady = new ManualResetEventSlim(false);
            using var workDone = new ManualResetEventSlim(true);

            Task worker = Task.Run(() =>
            {
                while (true)
                {
                    workReady.Wait();
                    workReady.Reset();
                    if (Volatile.Read(ref workerStop)) break;
                    if (workHasData)
                    {
                        try
                        {
                            UnfilterStrip(workBuf, rowBytes, stride, rgbaStride, width, workStart, workRows, directRgba, rgba, ref workerAlpha);
                        }
                        finally
                        {
                            workHasData = false;
                            workDone.Set();
                        }
                    }
                    else
                    {
                        workDone.Set();
                    }
                }
            });

            int rowsDecoded = 0;
            int buffered = 0;
            try
            {
                using var z = new ZLibStream(compressedStream, CompressionMode.Decompress, leaveOpen: true);
                while (rowsDecoded < height)
                {
                    int read = z.Read(fillBuf, buffered, streamCap - buffered);
                    if (read <= 0) break;
                    buffered += read;

                    int availRows = Math.Min(buffered / rowBytes, height - rowsDecoded);
                    if (availRows <= 0) continue;

                    int consumed = availRows * rowBytes;
                    int remain = buffered - consumed;
                    if (remain > 0)
                        Buffer.BlockCopy(fillBuf, consumed, carry, 0, remain);

                    // Wait for previous unfilter batch to finish, then swap buffers.
                    workDone.Wait();
                    workDone.Reset();
                    workBuf = fillBuf;
                    workStart = rowsDecoded;
                    workRows = availRows;
                    workHasData = true;
                    workReady.Set();

                    fillBuf = ReferenceEquals(fillBuf, bufA) ? bufB : bufA;
                    if (remain > 0)
                        Buffer.BlockCopy(carry, 0, fillBuf, 0, remain);
                    buffered = remain;
                    rowsDecoded += availRows;
                }
            }
            catch (Exception ex)
            {
                error = $"PNG_DECODE_FAILED: ZLib decompression error: {ex.Message}";
                workDone.Wait();
                Volatile.Write(ref workerStop, true);
                workReady.Set();
                worker.Wait();
                return false;
            }

            workDone.Wait();
            Volatile.Write(ref workerStop, true);
            workReady.Set();
            worker.Wait();

            if (rowsDecoded < height)
            {
                error = "PNG_DECODE_FAILED: Incomplete decompressed scanline buffer.";
                return false;
            }
            hasAlpha = workerAlpha;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(carry);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }

    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height) =>
        Encode(rgba, width, height, CompressionLevel.Optimal);

    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, CompressionLevel compressionLevel)
    {
        using var writer = new PooledBufferWriter((width * height) + 256);
        Encode(rgba, width, height, writer, compressionLevel);
        return writer.ToArray();
    }

    public static void Encode(ReadOnlySpan<byte> rgba, int width, int height, IBufferWriter<byte> writer) =>
        Encode(rgba, width, height, writer, CompressionLevel.Optimal);

    public static void Encode(ReadOnlySpan<byte> rgba, int width, int height, IBufferWriter<byte> writer, CompressionLevel compressionLevel)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width and height must be positive.");
        int expectedLen = width * height * 4;
        if (rgba.Length < expectedLen) throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        writer.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(writer, "IHDR"u8, ihdr);

        int rowStride = width * 4;
        int totalScanBytes = checked(height * (1 + rowStride));
        byte[] allScanlines = ArrayPool<byte>.Shared.Rent(totalScanBytes);
        using var compressed = new PooledWriteStream((expectedLen / 2) + 128);
        try
        {
            if (compressionLevel is CompressionLevel.Optimal or CompressionLevel.SmallestSize)
                FilterRowsAdaptive5Simd(rgba, width, height, 4, allScanlines);
            else
                FilterRowsRgbaFastSimd(rgba, width, height, allScanlines);
            PngParallelDeflate.CompressZlib(allScanlines, totalScanBytes, compressionLevel, compressed);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(allScanlines);
        }

        WriteChunk(writer, "IDAT"u8, compressed.WrittenSpan);
        WriteChunk(writer, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(IBufferWriter<byte> writer, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        int total = 12 + data.Length;
        Span<byte> dst = writer.GetSpan(total);
        BinaryPrimitives.WriteInt32BigEndian(dst[..4], data.Length);
        type.CopyTo(dst.Slice(4, 4));
        data.CopyTo(dst.Slice(8, data.Length));

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(8 + data.Length, 4), crc);
        writer.Advance(total);
    }

    private static bool IsValidColorTypeAndBitDepth(byte colorType, byte bitDepth) => colorType switch
    {
        0 => bitDepth is 1 or 2 or 4 or 8 or 16,
        2 or 4 or 6 => bitDepth is 8 or 16,
        3 => bitDepth is 1 or 2 or 4 or 8,
        _ => false
    };

    private static void ExpandRowToRgba(byte[] row, byte[] rgba, int dstOffset, int width, byte colorType, byte[]? palette, byte[]? transparency)
    {
        switch (colorType)
        {
            case 6:
                row.AsSpan(0, width * 4).CopyTo(rgba.AsSpan(dstOffset, width * 4));
                return;
            case 2:
            {
                bool hasRgbTrns = transparency is { Length: >= 6 };
                ushort rKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(0, 2)) : (ushort)0;
                ushort gKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2, 2)) : (ushort)0;
                ushort bKey = hasRgbTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4, 2)) : (ushort)0;
                Span<byte> dstSpan = rgba.AsSpan(dstOffset);
                for (int x = 0; x < width; x++)
                {
                    int s2 = x * 3;
                    byte r = row[s2], g = row[s2 + 1], b = row[s2 + 2];
                    uint alpha = (hasRgbTrns && r == rKey && g == gKey && b == bKey) ? 0u : 0xFF000000u;
                    uint packed = alpha | r | ((uint)g << 8) | ((uint)b << 16);
                    BinaryPrimitives.WriteUInt32LittleEndian(dstSpan.Slice(x * 4, 4), packed);
                }
                return;
            }
            case 0:
            {
                bool hasGrayTrns = transparency is { Length: >= 2 };
                ushort grayKey = hasGrayTrns ? BinaryPrimitives.ReadUInt16BigEndian(transparency!) : (ushort)0;
                for (int x = 0; x < width; x++)
                {
                    byte g0 = row[x];
                    byte a0 = (hasGrayTrns && g0 == grayKey) ? (byte)0 : (byte)255;
                    RgbaImage.SetRgba(rgba, dstOffset + (x * 4), g0, g0, g0, a0);
                }
                return;
            }
            case 4:
                for (int x = 0; x < width; x++)
                {
                    int s4 = x * 2;
                    byte g4 = row[s4];
                    RgbaImage.SetRgba(rgba, dstOffset + (x * 4), g4, g4, g4, row[s4 + 1]);
                }
                return;
            case 3:
                for (int x = 0; x < width; x++)
                {
                    int idx = row[x];
                    int p = idx * 3, d = dstOffset + (x * 4);
                    if (palette is not null && p + 2 < palette.Length)
                    {
                        rgba[d] = palette[p];
                        rgba[d + 1] = palette[p + 1];
                        rgba[d + 2] = palette[p + 2];
                    }
                    else
                    {
                        rgba[d] = 0;
                        rgba[d + 1] = 0;
                        rgba[d + 2] = 0;
                    }
                    rgba[d + 3] = transparency is not null && idx < transparency.Length ? transparency[idx] : (byte)255;
                }
                return;
        }
    }

    private static bool UnfilterRowBpp4(byte filter, ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<byte> prev, bool hasPrev)
    {
        int len = src.Length;
        if (len <= 0) return false;
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);
        uint alphaAnd = 0xFF000000u;

        if (!hasPrev)
        {
            if (filter is 1 or 4)
            {
                UnfilterSubBpp4(ref sRef, ref dRef, len, ref alphaAnd);
                return alphaAnd != 0xFF000000u;
            }
            if (filter == 3)
            {
                byte r = sRef, g = Unsafe.Add(ref sRef, 1), b = Unsafe.Add(ref sRef, 2), a = Unsafe.Add(ref sRef, 3);
                dRef = r; Unsafe.Add(ref dRef, 1) = g; Unsafe.Add(ref dRef, 2) = b; Unsafe.Add(ref dRef, 3) = a;
                alphaAnd &= (uint)a << 24;
                for (int i = 4; i < len; i += 4)
                {
                    r = unchecked((byte)(Unsafe.Add(ref sRef, i) + (r >> 1)));
                    g = unchecked((byte)(Unsafe.Add(ref sRef, i + 1) + (g >> 1)));
                    b = unchecked((byte)(Unsafe.Add(ref sRef, i + 2) + (b >> 1)));
                    a = unchecked((byte)(Unsafe.Add(ref sRef, i + 3) + (a >> 1)));
                    Unsafe.Add(ref dRef, i) = r;
                    Unsafe.Add(ref dRef, i + 1) = g;
                    Unsafe.Add(ref dRef, i + 2) = b;
                    Unsafe.Add(ref dRef, i + 3) = a;
                    alphaAnd &= (uint)a << 24;
                }
                return alphaAnd != 0xFF000000u;
            }
            src.CopyTo(dst);
            return CheckAlphaNonOpaqueBpp4(ref dRef, len);
        }

        ref byte pRef = ref MemoryMarshal.GetReference(prev);
        switch (filter)
        {
            case 0:
                src.CopyTo(dst);
                return CheckAlphaNonOpaqueBpp4(ref dRef, len);
            case 1:
                UnfilterSubBpp4(ref sRef, ref dRef, len, ref alphaAnd);
                return alphaAnd != 0xFF000000u;
            case 2:
                return UnfilterUpBpp4Simd(ref sRef, ref pRef, ref dRef, len);
            case 3:
                return UnfilterAverageBpp4Simd(ref sRef, ref pRef, ref dRef, len);
            case 4:
            {
                if (Ssse3.IsSupported && Sse41.IsSupported)
                {
                    return UnfilterPaethBpp4Sse41(ref sRef, ref pRef, ref dRef, len);
                }
                if (System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported)
                {
                    return UnfilterPaethBpp4AdvSimd(ref sRef, ref pRef, ref dRef, len);
                }

                byte a0 = unchecked((byte)(sRef + pRef));
                byte a1 = unchecked((byte)(Unsafe.Add(ref sRef, 1) + Unsafe.Add(ref pRef, 1)));
                byte a2 = unchecked((byte)(Unsafe.Add(ref sRef, 2) + Unsafe.Add(ref pRef, 2)));
                byte a3 = unchecked((byte)(Unsafe.Add(ref sRef, 3) + Unsafe.Add(ref pRef, 3)));
                byte c0 = pRef, c1 = Unsafe.Add(ref pRef, 1), c2 = Unsafe.Add(ref pRef, 2), c3 = Unsafe.Add(ref pRef, 3);
                dRef = a0; Unsafe.Add(ref dRef, 1) = a1; Unsafe.Add(ref dRef, 2) = a2; Unsafe.Add(ref dRef, 3) = a3;
                alphaAnd &= (uint)a3 << 24;
                for (int i = 4; i < len; i += 4)
                {
                    byte b0 = Unsafe.Add(ref pRef, i), b1 = Unsafe.Add(ref pRef, i + 1), b2 = Unsafe.Add(ref pRef, i + 2), b3 = Unsafe.Add(ref pRef, i + 3);
                    a0 = unchecked((byte)(Unsafe.Add(ref sRef, i) + PaethPredictor(a0, b0, c0)));
                    a1 = unchecked((byte)(Unsafe.Add(ref sRef, i + 1) + PaethPredictor(a1, b1, c1)));
                    a2 = unchecked((byte)(Unsafe.Add(ref sRef, i + 2) + PaethPredictor(a2, b2, c2)));
                    a3 = unchecked((byte)(Unsafe.Add(ref sRef, i + 3) + PaethPredictor(a3, b3, c3)));
                    Unsafe.Add(ref dRef, i) = a0; Unsafe.Add(ref dRef, i + 1) = a1; Unsafe.Add(ref dRef, i + 2) = a2; Unsafe.Add(ref dRef, i + 3) = a3;
                    alphaAnd &= (uint)a3 << 24;
                    c0 = b0; c1 = b1; c2 = b2; c3 = b3;
                }
                return alphaAnd != 0xFF000000u;
            }
            default:
                src.CopyTo(dst);
                return CheckAlphaNonOpaqueBpp4(ref dRef, len);
        }
    }

    private static void UnfilterRowRgb24ToRgba(
        byte filter, ReadOnlySpan<byte> src, Span<byte> dstRgba, ReadOnlySpan<byte> prevRgba, bool hasPrev, int width)
    {
        if (!hasPrev)
        {
            if (filter is 1 or 4)
            {
                UnfilterRgb24SubToRgbaSimd(src, dstRgba, width);
                return;
            }
            if (filter == 3)
            {
                UnfilterRgb24AvgToRgbaSimd(src, prevRgba, dstRgba, hasPrev: false, width);
                return;
            }
            ExpandRgb24NoneToRgbaSimd(src, dstRgba, width);
            return;
        }

        switch (filter)
        {
            case 0:
                ExpandRgb24NoneToRgbaSimd(src, dstRgba, width);
                return;
            case 1:
                UnfilterRgb24SubToRgbaSimd(src, dstRgba, width);
                return;
            case 2:
                UnfilterRgb24UpToRgbaSimd(src, prevRgba, dstRgba, width);
                return;
            case 3:
                UnfilterRgb24AvgToRgbaSimd(src, prevRgba, dstRgba, hasPrev: true, width);
                return;
            case 4:
                UnfilterRgb24PaethToRgbaSimd(src, prevRgba, dstRgba, width);
                return;
            default:
                ExpandRgb24NoneToRgbaSimd(src, dstRgba, width);
                return;
        }
    }

    private static void UnfilterRowGeneral(byte filter, int bpp, ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<byte> prev, bool hasPrev)
    {
        int len = src.Length;
        if (!hasPrev)
        {
            if (filter is 1 or 4)
            {
                for (int i = 0; i < bpp; i++) dst[i] = src[i];
                for (int i = bpp; i < len; i++) dst[i] = unchecked((byte)(src[i] + dst[i - bpp]));
                return;
            }
            if (filter == 3)
            {
                for (int i = 0; i < bpp; i++) dst[i] = src[i];
                for (int i = bpp; i < len; i++) dst[i] = unchecked((byte)(src[i] + (dst[i - bpp] >> 1)));
                return;
            }
            src.CopyTo(dst);
            return;
        }

        switch (filter)
        {
            case 0:
                src.CopyTo(dst);
                return;
            case 1:
                for (int i = 0; i < bpp; i++) dst[i] = src[i];
                for (int i = bpp; i < len; i++) dst[i] = unchecked((byte)(src[i] + dst[i - bpp]));
                return;
            case 2:
            {
                int i = 0;
                int simdB = Vector<byte>.Count;
                while (i + simdB <= len)
                {
                    (new Vector<byte>(src.Slice(i, simdB)) + new Vector<byte>(prev.Slice(i, simdB))).CopyTo(dst.Slice(i, simdB));
                    i += simdB;
                }
                for (; i < len; i++) dst[i] = unchecked((byte)(src[i] + prev[i]));
                return;
            }
            case 3:
                for (int i = 0; i < bpp; i++) dst[i] = unchecked((byte)(src[i] + (prev[i] >> 1)));
                for (int i = bpp; i < len; i++) dst[i] = unchecked((byte)(src[i] + ((dst[i - bpp] + prev[i]) >> 1)));
                return;
            case 4:
                for (int i = 0; i < bpp; i++) dst[i] = unchecked((byte)(src[i] + prev[i]));
                for (int i = bpp; i < len; i++) dst[i] = unchecked((byte)(src[i] + PaethPredictor(dst[i - bpp], prev[i], prev[i - bpp])));
                return;
            default:
                src.CopyTo(dst);
                return;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
