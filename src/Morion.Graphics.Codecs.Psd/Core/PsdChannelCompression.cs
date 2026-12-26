using Morion.Graphics.Imaging;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;

namespace Morion.Graphics.Codecs.Psd;

internal static class PsdChannelCompression
{
    public static int GetScanlineByteLength(int width, int bitsPerChannel) =>
        bitsPerChannel == 1 ? (width + 7) >> 3 : checked(width * (bitsPerChannel >> 3));

    public static bool TryDecodeSingleLayerChannel(
        ReadOnlySpan<byte> channelPayload,
        bool isPsb,
        int width,
        int height,
        int bitsPerChannel,
        Span<byte> destinationPlanar,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (width <= 0 || height <= 0) return true;
        int rowBytes = GetScanlineByteLength(width, bitsPerChannel);
        int expected = checked(rowBytes * height);
        if (destinationPlanar.Length < expected)
        {
            error = "PSD_CHANNEL_BUFFER_TOO_SMALL";
            return false;
        }
        if (channelPayload.Length < 2)
        {
            error = "PSD_CHANNEL_TRUNCATED: Missing 2-byte compression header.";
            return false;
        }

        var comp = (PsdCompression)BinaryPrimitives.ReadUInt16BigEndian(channelPayload[..2]);
        ReadOnlySpan<byte> body = channelPayload[2..];

        switch (comp)
        {
            case PsdCompression.Raw:
                if (body.Length < expected)
                {
                    error = "PSD_RAW_CHANNEL_TRUNCATED";
                    return false;
                }
                body[..expected].CopyTo(destinationPlanar);
                return true;

                case PsdCompression.RlePackBits:
            {
                int countEntrySize = isPsb ? 4 : 2;
                int tableBytes = checked(height * countEntrySize);
                if (body.Length < tableBytes)
                {
                    error = "PSD_RLE_TABLE_TRUNCATED";
                    return false;
                }
                ReadOnlySpan<byte> countTable = body[..tableBytes];
                int dataPos = tableBytes;
                for (int y = 0; y < height; y++)
                {
                    uint packedLenU = isPsb
                        ? BinaryPrimitives.ReadUInt32BigEndian(countTable.Slice(y * 4, 4))
                        : BinaryPrimitives.ReadUInt16BigEndian(countTable.Slice(y * 2, 2));
                    if (packedLenU > (uint)(body.Length - dataPos))
                    {
                        error = "PSD_RLE_SCANLINE_TRUNCATED";
                        return false;
                    }
                    int packedLen = (int)packedLenU;
                    if (!TryUnpackPackBits(body.Slice(dataPos, packedLen), destinationPlanar.Slice(y * rowBytes, rowBytes)))
                    {
                        error = "PSD_RLE_CORRUPTED";
                        return false;
                    }
                    dataPos += packedLen;
                }
                return true;
            }

            case PsdCompression.ZipNoPrediction:
            case PsdCompression.ZipPrediction:
                if (!TryInflateZlibOrDeflate(body, destinationPlanar[..expected]))
                {
                    error = "PSD_ZIP_DECOMPRESS_FAILED";
                    return false;
                }
                if (comp == PsdCompression.ZipPrediction)
                    UndoHorizontalPrediction(destinationPlanar[..expected], width, height, bitsPerChannel);
                return true;

            default:
                error = $"PSD_UNSUPPORTED_COMPRESSION: Unknown compression mode {(ushort)comp}.";
                return false;
        }
    }

    public static bool TryDecodeMergedChannels(
        ReadOnlySpan<byte> mergedSection,
        bool isPsb,
        int width,
        int height,
        int decodedChannels,
        int totalStoredChannels,
        int bitsPerChannel,
        Span<byte> destinationAllPlanar,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (mergedSection.Length < 2)
        {
            error = "PSD_MERGED_HEADER_TRUNCATED";
            return false;
        }

        int rowBytes = GetScanlineByteLength(width, bitsPerChannel);
        int channelPlaneBytes = checked(rowBytes * height);
        int requiredDst = checked(channelPlaneBytes * decodedChannels);
        if (destinationAllPlanar.Length < requiredDst)
        {
            error = "PSD_MERGED_BUFFER_TOO_SMALL";
            return false;
        }

        var comp = (PsdCompression)BinaryPrimitives.ReadUInt16BigEndian(mergedSection[..2]);
        ReadOnlySpan<byte> body = mergedSection[2..];

        switch (comp)
        {
            case PsdCompression.Raw:
                if (body.Length < requiredDst)
                {
                    error = "PSD_MERGED_RAW_TRUNCATED";
                    return false;
                }
                body[..requiredDst].CopyTo(destinationAllPlanar);
                return true;

            case PsdCompression.RlePackBits:
            {
                int entrySize = isPsb ? 4 : 2;
                int totalRows = checked(totalStoredChannels * height);
                int tableBytes = checked(totalRows * entrySize);
                if (body.Length < tableBytes)
                {
                    error = "PSD_MERGED_RLE_TABLE_TRUNCATED";
                    return false;
                }
                ReadOnlySpan<byte> countTable = body[..tableBytes];
                int dataPos = tableBytes;
                int rowsToDecode = checked(decodedChannels * height);
                for (int r = 0; r < rowsToDecode; r++)
                {
                    uint packedLenU = isPsb
                        ? BinaryPrimitives.ReadUInt32BigEndian(countTable.Slice(r * 4, 4))
                        : BinaryPrimitives.ReadUInt16BigEndian(countTable.Slice(r * 2, 2));
                    if (packedLenU > (uint)(body.Length - dataPos))
                    {
                        error = "PSD_MERGED_RLE_SCANLINE_TRUNCATED";
                        return false;
                    }
                    int packedLen = (int)packedLenU;
                    if (!TryUnpackPackBits(body.Slice(dataPos, packedLen), destinationAllPlanar.Slice(r * rowBytes, rowBytes)))
                    {
                        error = "PSD_MERGED_RLE_CORRUPTED";
                        return false;
                    }
                    dataPos += packedLen;
                }
                return true;
            }

            case PsdCompression.ZipNoPrediction:
            case PsdCompression.ZipPrediction:
                if (!TryInflateZlibOrDeflate(body, destinationAllPlanar[..requiredDst]))
                {
                    error = "PSD_MERGED_ZIP_DECOMPRESS_FAILED";
                    return false;
                }
                if (comp == PsdCompression.ZipPrediction)
                {
                    for (int ch = 0; ch < decodedChannels; ch++)
                        UndoHorizontalPrediction(destinationAllPlanar.Slice(ch * channelPlaneBytes, channelPlaneBytes), width, height, bitsPerChannel);
                }
                return true;

            default:
                error = $"PSD_UNSUPPORTED_COMPRESSION: Unknown merged compression {(ushort)comp}.";
                return false;
        }
    }

    public static bool TryUnpackPackBits(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int si = 0, di = 0;
        while (si < src.Length && di < dst.Length)
        {
            sbyte hdr = (sbyte)src[si++];
            if (hdr >= 0)
            {
                int count = hdr + 1;
                if (si + count > src.Length || di + count > dst.Length) return false;
                src.Slice(si, count).CopyTo(dst.Slice(di, count));
                si += count;
                di += count;
            }
            else if (hdr != -128)
            {
                int count = 1 - hdr;
                if (si >= src.Length || di + count > dst.Length) return false;
                byte val = src[si++];
                dst.Slice(di, count).Fill(val);
                di += count;
            }
        }
        return di == dst.Length;
    }

    public static int PackBitsMaxLength(int rowBytes) => rowBytes + ((rowBytes + 127) >> 7) + 2;

    public static int PackBitsScanline(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int si = 0, di = 0, len = src.Length;
        while (si < len)
        {
            int runStart = si;
            byte val = src[si];
            int runLen = 1;
            while (si + runLen < len && runLen < 128 && src[si + runLen] == val)
                runLen++;

            if (runLen >= 3)
            {
                dst[di++] = (byte)(sbyte)(1 - runLen);
                dst[di++] = val;
                si += runLen;
                continue;
            }

            int litStart = runStart;
            int litLen = 0;
            while (si < len && litLen < 128)
            {
                if (si + 2 < len && src[si] == src[si + 1] && src[si] == src[si + 2])
                    break;
                si++;
                litLen++;
            }
            dst[di++] = (byte)(litLen - 1);
            src.Slice(litStart, litLen).CopyTo(dst.Slice(di, litLen));
            di += litLen;
        }
        return di;
    }

    public static void UndoHorizontalPrediction(Span<byte> plane, int width, int height, int bitsPerChannel)
    {
        int rowBytes = GetScanlineByteLength(width, bitsPerChannel);
        if (bitsPerChannel == 8)
        {
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                for (int x = 1; x < width; x++)
                    row[x] = (byte)(row[x] + row[x - 1]);
            }
        }
        else if (bitsPerChannel == 16)
        {
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                ushort prev = BinaryPrimitives.ReadUInt16BigEndian(row[..2]);
                for (int x = 1; x < width; x++)
                {
                    int off = x * 2;
                    prev = unchecked((ushort)(prev + BinaryPrimitives.ReadUInt16BigEndian(row.Slice(off, 2))));
                    BinaryPrimitives.WriteUInt16BigEndian(row.Slice(off, 2), prev);
                }
            }
        }
        else if (bitsPerChannel == 32)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                Span<byte> tmp = scratch.AsSpan(0, rowBytes);
                for (int y = 0; y < height; y++)
                {
                    Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                    for (int i = 1; i < rowBytes; i++)
                        row[i] = (byte)(row[i] + row[i - 1]);

                    row.CopyTo(tmp);
                    int p1 = width, p2 = width * 2, p3 = width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int off = x * 4;
                        row[off] = tmp[x];
                        row[off + 1] = tmp[p1 + x];
                        row[off + 2] = tmp[p2 + x];
                        row[off + 3] = tmp[p3 + x];
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    public static void ApplyHorizontalPrediction(Span<byte> plane, int width, int height, int bitsPerChannel)
    {
        int rowBytes = GetScanlineByteLength(width, bitsPerChannel);
        if (bitsPerChannel == 8)
        {
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                for (int x = width - 1; x >= 1; x--)
                    row[x] = (byte)(row[x] - row[x - 1]);
            }
        }
        else if (bitsPerChannel == 16)
        {
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                for (int x = width - 1; x >= 1; x--)
                {
                    int off = x * 2;
                    ushort cur = BinaryPrimitives.ReadUInt16BigEndian(row.Slice(off, 2));
                    ushort prev = BinaryPrimitives.ReadUInt16BigEndian(row.Slice(off - 2, 2));
                    BinaryPrimitives.WriteUInt16BigEndian(row.Slice(off, 2), unchecked((ushort)(cur - prev)));
                }
            }
        }
        else if (bitsPerChannel == 32)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                Span<byte> tmp = scratch.AsSpan(0, rowBytes);
                for (int y = 0; y < height; y++)
                {
                    Span<byte> row = plane.Slice(y * rowBytes, rowBytes);
                    int p1 = width, p2 = width * 2, p3 = width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int off = x * 4;
                        tmp[x] = row[off];
                        tmp[p1 + x] = row[off + 1];
                        tmp[p2 + x] = row[off + 2];
                        tmp[p3 + x] = row[off + 3];
                    }
                    for (int i = rowBytes - 1; i >= 1; i--)
                        tmp[i] = (byte)(tmp[i] - tmp[i - 1]);
                    tmp.CopyTo(row);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    public static byte[] CompressZlib(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream(Math.Max(64, raw.Length / 2));
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zs.Write(raw);
        }
        return ms.ToArray();
    }

    private static bool TryInflateZlibOrDeflate(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (compressed.Length < 2) return false;
        byte[] srcArr = ArrayPool<byte>.Shared.Rent(compressed.Length);
        try
        {
            compressed.CopyTo(srcArr);
            bool looksLikeZlib = (compressed[0] & 0x0F) == 8 && (((compressed[0] << 8) | compressed[1]) % 31) == 0;
            using var ms = new MemoryStream(srcArr, 0, compressed.Length, writable: false);
            using Stream decompressor = looksLikeZlib
                ? new ZLibStream(ms, CompressionMode.Decompress, leaveOpen: true)
                : new DeflateStream(ms, CompressionMode.Decompress, leaveOpen: true);

            int total = 0;
            while (total < destination.Length)
            {
                int n = decompressor.Read(destination[total..]);
                if (n <= 0) break;
                total += n;
            }
            return total == destination.Length;
        }
        catch
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcArr);
        }
    }
}
