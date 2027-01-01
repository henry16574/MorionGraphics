using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;

namespace Morion.Graphics.Codecs.Tiff.Core;

/// <summary>純託管 TIFF 壓縮（Uncompressed / PackBits / MSB-first LZW early-change-1 / Deflate）與預測器（1 / 2 / 3）。</summary>
internal static class TiffLzwAndPredictors
{
    public const int CompressionNone = 1;
    public const int CompressionLzw = 5;
    public const int CompressionDeflate = 8;
    public const int CompressionLegacyDeflate = 32946;
    public const int CompressionPackBits = 32773;

    public const int PredictorNone = 1;
    public const int PredictorHorizontal = 2;
    public const int PredictorFloatingPoint = 3;

    private const int LzwClearCode = 256;
    private const int LzwEoiCode = 257;
    private const int LzwFirstEntry = 258;
    private const int LzwTableSize = 4096;

    public static bool TryDecompress(
        int compression,
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        switch (compression)
        {
            case CompressionNone:
                if (source.Length < destination.Length)
                {
                    bytesWritten = 0;
                    error = $"TIFF_STRIP_TRUNCATED: Expected {destination.Length} uncompressed bytes, got {source.Length}.";
                    return false;
                }
                source[..destination.Length].CopyTo(destination);
                bytesWritten = destination.Length;
                error = null;
                return true;

            case CompressionPackBits:
                return TryDecompressPackBits(source, destination, out bytesWritten, out error);

            case CompressionLzw:
                return TryDecompressLzw(source, destination, out bytesWritten, out error);

            case CompressionDeflate:
            case CompressionLegacyDeflate:
                return TryDecompressDeflate(source, destination, out bytesWritten, out error);

            default:
                bytesWritten = 0;
                error = $"TIFF_UNSUPPORTED_COMPRESSION: Compression scheme {compression} is not supported.";
                return false;
        }
    }

    public static bool TryDecompressPackBits(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        int si = 0;
        int di = 0;
        int dstLen = destination.Length;

        while (si < source.Length && di < dstLen)
        {
            sbyte n = (sbyte)source[si++];
            if (n >= 0)
            {
                int count = n + 1;
                if (count > source.Length - si)
                {
                    bytesWritten = di;
                    error = "TIFF_PACKBITS_TRUNCATED: Literal run exceeds source length.";
                    return false;
                }
                int copy = Math.Min(count, dstLen - di);
                source.Slice(si, copy).CopyTo(destination.Slice(di, copy));
                si += count;
                di += copy;
            }
            else if (n != -128)
            {
                if (si >= source.Length)
                {
                    bytesWritten = di;
                    error = "TIFF_PACKBITS_TRUNCATED: Repeat run missing value byte.";
                    return false;
                }
                int count = 1 - n;
                byte val = source[si++];
                int fill = Math.Min(count, dstLen - di);
                destination.Slice(di, fill).Fill(val);
                di += fill;
            }
        }

        bytesWritten = di;
        if (di < dstLen)
        {
            error = $"TIFF_PACKBITS_UNDERFLOW: Expected {dstLen} bytes, decoded {di}.";
            return false;
        }

        error = null;
        return true;
    }

    public static void CompressPackBits(ReadOnlySpan<byte> source, IBufferWriter<byte> output)
    {
        int i = 0;
        int len = source.Length;

        while (i < len)
        {
            int runLen = 1;
            byte b = source[i];
            while (runLen < 128 && i + runLen < len && source[i + runLen] == b)
                runLen++;

            if (runLen >= 3)
            {
                Span<byte> pair = output.GetSpan(2);
                pair[0] = (byte)(257 - runLen);
                pair[1] = b;
                output.Advance(2);
                i += runLen;
                continue;
            }

            int litStart = i;
            i += runLen;
            while (i < len && (i - litStart) < 128)
            {
                if (i + 2 < len && source[i] == source[i + 1] && source[i] == source[i + 2])
                    break;
                i++;
            }

            int litLen = i - litStart;
            Span<byte> dst = output.GetSpan(1 + litLen);
            dst[0] = (byte)(litLen - 1);
            source.Slice(litStart, litLen).CopyTo(dst[1..]);
            output.Advance(1 + litLen);
        }
    }

    /// <summary>TIFF 6.0 MSB-first 變長（9..12 bit）LZW 解壓（early-change = 1）。</summary>
    public static bool TryDecompressLzw(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (destination.IsEmpty)
        {
            error = null;
            return true;
        }

        ushort[] prefixes = ArrayPool<ushort>.Shared.Rent(LzwTableSize);
        byte[] suffixes = ArrayPool<byte>.Shared.Rent(LzwTableSize);
        byte[] firstBytes = ArrayPool<byte>.Shared.Rent(LzwTableSize);
        byte[] stack = ArrayPool<byte>.Shared.Rent(LzwTableSize);

        try
        {
            for (int c = 0; c < 256; c++)
            {
                prefixes[c] = 0xFFFF;
                suffixes[c] = (byte)c;
                firstBytes[c] = (byte)c;
            }

            int bitPos = 0;
            int totalBits = source.Length * 8;
            int codeWidth = 9;
            int nextCode = LzwFirstEntry;
            int oldCode = -1;
            int di = 0;
            int dstLen = destination.Length;

            while (di < dstLen)
            {
                if (!TryReadMsbBits(source, ref bitPos, totalBits, codeWidth, out int code))
                {
                    bytesWritten = di;
                    error = "TIFF_LZW_TRUNCATED: Unexpected end of LZW bitstream.";
                    return false;
                }

                if (code == LzwEoiCode)
                    break;

                if (code == LzwClearCode)
                {
                    nextCode = LzwFirstEntry;
                    codeWidth = 9;
                    oldCode = -1;
                    do
                    {
                        if (!TryReadMsbBits(source, ref bitPos, totalBits, codeWidth, out code))
                        {
                            bytesWritten = di;
                            error = "TIFF_LZW_TRUNCATED: Unexpected end of stream after clear code.";
                            return false;
                        }
                    } while (code == LzwClearCode);
                    if (code == LzwEoiCode)
                        break;
                    if (code >= 256)
                    {
                        bytesWritten = di;
                        error = $"TIFF_LZW_INVALID_CODE: Invalid code {code} immediately after clear code.";
                        return false;
                    }

                    destination[di++] = (byte)code;
                    oldCode = code;
                    continue;
                }

                int stackLen = 0;
                int cur;
                if (code < nextCode)
                {
                    if (code < 0)
                    {
                        bytesWritten = di;
                        error = "TIFF_LZW_INVALID_CODE: Negative LZW code.";
                        return false;
                    }
                    cur = code;
                }
                else if (code == nextCode && oldCode >= 0)
                {
                    stack[stackLen++] = firstBytes[oldCode];
                    cur = oldCode;
                }
                else
                {
                    bytesWritten = di;
                    error = $"TIFF_LZW_INVALID_CODE: Code {code} exceeds dictionary size {nextCode}.";
                    return false;
                }

                while (cur >= 256)
                {
                    if (stackLen >= LzwTableSize)
                    {
                        bytesWritten = di;
                        error = "TIFF_LZW_CORRUPT_TABLE: Dictionary chain exceeded maximum length.";
                        return false;
                    }
                    stack[stackLen++] = suffixes[cur];
                    int prev = prefixes[cur];
                    if (prev >= cur)
                    {
                        bytesWritten = di;
                        error = "TIFF_LZW_CORRUPT_TABLE: Circular dictionary reference.";
                        return false;
                    }
                    cur = prev;
                }

                byte first = (byte)cur;
                stack[stackLen++] = first;

                int toCopy = Math.Min(stackLen, dstLen - di);
                for (int k = 0; k < toCopy; k++)
                    destination[di++] = stack[stackLen - 1 - k];

                if (oldCode >= 0 && nextCode < LzwTableSize)
                {
                    prefixes[nextCode] = (ushort)oldCode;
                    suffixes[nextCode] = first;
                    firstBytes[nextCode] = firstBytes[oldCode];
                    nextCode++;

                    // TIFF 6.0 early-change = 1: decoder lags encoder by 1 entry, so bump at 510, 1022, 2046
                    if (nextCode == 510)
                        codeWidth = 10;
                    else if (nextCode == 1022)
                        codeWidth = 11;
                    else if (nextCode == 2046)
                        codeWidth = 12;
                }

                oldCode = code;
            }

            bytesWritten = di;
            if (di < dstLen)
            {
                error = $"TIFF_LZW_UNDERFLOW: Expected {dstLen} bytes, decoded {di}.";
                return false;
            }

            error = null;
            return true;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(prefixes);
            ArrayPool<byte>.Shared.Return(suffixes);
            ArrayPool<byte>.Shared.Return(firstBytes);
            ArrayPool<byte>.Shared.Return(stack);
        }
    }

    private static bool TryReadMsbBits(ReadOnlySpan<byte> data, ref int bitPos, int totalBits, int count, out int value)
    {
        if (count > totalBits - bitPos)
        {
            value = 0;
            return false;
        }

        int byteIdx = bitPos >> 3;
        int bitOffset = bitPos & 7;
        uint acc = (uint)data[byteIdx] << 16;
        if (byteIdx + 1 < data.Length)
            acc |= (uint)data[byteIdx + 1] << 8;
        if (byteIdx + 2 < data.Length)
            acc |= data[byteIdx + 2];

        acc <<= bitOffset;
        value = (int)((acc >> (24 - count)) & ((1u << count) - 1u));
        bitPos += count;
        return true;
    }

    public static bool TryDecompressDeflate(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (destination.IsEmpty)
        {
            error = null;
            return true;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, source.Length));
        try
        {
            source.CopyTo(rented.AsSpan(0, source.Length));
            using var ms = new MemoryStream(rented, 0, source.Length, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress, leaveOpen: false);

            int total = 0;
            while (total < destination.Length)
            {
                int n = zlib.Read(destination[total..]);
                if (n <= 0)
                    break;
                total += n;
            }

            bytesWritten = total;
            if (total < destination.Length)
            {
                error = $"TIFF_DEFLATE_UNDERFLOW: Expected {destination.Length} bytes, decoded {total}.";
                return false;
            }

            error = null;
            return true;
        }
        catch (InvalidDataException)
        {
            error = "TIFF_DEFLATE_INVALID: Corrupted ZLib/Deflate stream.";
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static byte[] CompressDeflate(ReadOnlySpan<byte> source, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var outMs = new MemoryStream(Math.Max(64, source.Length / 2));
        using (var zlib = new ZLibStream(outMs, level, leaveOpen: true))
        {
            zlib.Write(source);
        }
        return outMs.ToArray();
    }

    /// <summary>將解壓後的影像列執行 TIFF Predictor（1=無、2=水平差分 8/16/32-bit、3=浮點位元平面反交錯）。</summary>
    public static void UndoPredictorRows(
        Span<byte> buffer,
        int rowCount,
        int rowBytes,
        int rowSamples,
        int samplesPerPixel,
        int bitsPerSample,
        int predictor,
        bool bigEndian)
    {
        if (predictor == PredictorNone || rowCount <= 0 || rowBytes <= 0 || samplesPerPixel <= 0)
            return;

        if (predictor == PredictorHorizontal)
        {
            for (int r = 0; r < rowCount; r++)
            {
                Span<byte> row = buffer.Slice(r * rowBytes, rowBytes);
                UndoHorizontalDiffRow(row, samplesPerPixel, bitsPerSample, bigEndian);
            }
            return;
        }

        if (predictor == PredictorFloatingPoint)
        {
            int bytesPerSample = Math.Max(1, bitsPerSample / 8);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                Span<byte> tmp = scratch.AsSpan(0, rowBytes);
                for (int r = 0; r < rowCount; r++)
                {
                    Span<byte> row = buffer.Slice(r * rowBytes, rowBytes);
                    UndoFloatingPointRow(row, tmp, rowSamples, samplesPerPixel, bytesPerSample, bigEndian);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <summary>編碼前對影像列套用 TIFF Predictor（1=無、2=水平差分、3=浮點位元平面交錯）。</summary>
    public static void ApplyPredictorRows(
        Span<byte> buffer,
        int rowCount,
        int rowBytes,
        int rowSamples,
        int samplesPerPixel,
        int bitsPerSample,
        int predictor,
        bool bigEndian)
    {
        if (predictor == PredictorNone || rowCount <= 0 || rowBytes <= 0 || samplesPerPixel <= 0)
            return;

        if (predictor == PredictorHorizontal)
        {
            for (int r = 0; r < rowCount; r++)
            {
                Span<byte> row = buffer.Slice(r * rowBytes, rowBytes);
                ApplyHorizontalDiffRow(row, samplesPerPixel, bitsPerSample, bigEndian);
            }
            return;
        }

        if (predictor == PredictorFloatingPoint)
        {
            int bytesPerSample = Math.Max(1, bitsPerSample / 8);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                Span<byte> tmp = scratch.AsSpan(0, rowBytes);
                for (int r = 0; r < rowCount; r++)
                {
                    Span<byte> row = buffer.Slice(r * rowBytes, rowBytes);
                    ApplyFloatingPointRow(row, tmp, rowSamples, samplesPerPixel, bytesPerSample, bigEndian);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    private static void UndoHorizontalDiffRow(Span<byte> row, int strideSamples, int bitsPerSample, bool bigEndian)
    {
        if (bitsPerSample == 8)
        {
            for (int i = strideSamples; i < row.Length; i++)
                row[i] = (byte)(row[i] + row[i - strideSamples]);
            return;
        }

        if (bitsPerSample == 16)
        {
            int strideBytes = strideSamples * 2;
            for (int i = strideBytes; i + 1 < row.Length; i += 2)
            {
                ushort prev = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i - strideBytes, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i - strideBytes, 2));
                ushort cur = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i, 2));
                ushort sum = (ushort)(cur + prev);
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(row.Slice(i, 2), sum);
                else BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i, 2), sum);
            }
            return;
        }

        if (bitsPerSample == 32)
        {
            int strideBytes = strideSamples * 4;
            for (int i = strideBytes; i + 3 < row.Length; i += 4)
            {
                uint prev = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(row.Slice(i - strideBytes, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(i - strideBytes, 4));
                uint cur = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(row.Slice(i, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(i, 4));
                uint sum = cur + prev;
                if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(row.Slice(i, 4), sum);
                else BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(i, 4), sum);
            }
        }
    }

    private static void ApplyHorizontalDiffRow(Span<byte> row, int strideSamples, int bitsPerSample, bool bigEndian)
    {
        if (bitsPerSample == 8)
        {
            for (int i = row.Length - 1; i >= strideSamples; i--)
                row[i] = (byte)(row[i] - row[i - strideSamples]);
            return;
        }

        if (bitsPerSample == 16)
        {
            int strideBytes = strideSamples * 2;
            int lastStart = ((row.Length / 2) - 1) * 2;
            for (int i = lastStart; i >= strideBytes; i -= 2)
            {
                ushort prev = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i - strideBytes, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i - strideBytes, 2));
                ushort cur = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i, 2));
                ushort diff = (ushort)(cur - prev);
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(row.Slice(i, 2), diff);
                else BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i, 2), diff);
            }
            return;
        }

        if (bitsPerSample == 32)
        {
            int strideBytes = strideSamples * 4;
            int lastStart = ((row.Length / 4) - 1) * 4;
            for (int i = lastStart; i >= strideBytes; i -= 4)
            {
                uint prev = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(row.Slice(i - strideBytes, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(i - strideBytes, 4));
                uint cur = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(row.Slice(i, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(i, 4));
                uint diff = cur - prev;
                if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(row.Slice(i, 4), diff);
                else BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(i, 4), diff);
            }
        }
    }

    private static void UndoFloatingPointRow(
        Span<byte> row,
        Span<byte> tmp,
        int rowSamples,
        int strideSamples,
        int bytesPerSample,
        bool bigEndian)
    {
        for (int i = strideSamples; i < row.Length; i++)
            row[i] = (byte)(row[i] + row[i - strideSamples]);

        row.CopyTo(tmp);
        for (int i = 0; i < rowSamples; i++)
        {
            int dstBase = i * bytesPerSample;
            for (int b = 0; b < bytesPerSample; b++)
            {
                int plane = bigEndian ? b : (bytesPerSample - 1 - b);
                row[dstBase + b] = tmp[(plane * rowSamples) + i];
            }
        }
    }

    private static void ApplyFloatingPointRow(
        Span<byte> row,
        Span<byte> tmp,
        int rowSamples,
        int strideSamples,
        int bytesPerSample,
        bool bigEndian)
    {
        for (int i = 0; i < rowSamples; i++)
        {
            int srcBase = i * bytesPerSample;
            for (int b = 0; b < bytesPerSample; b++)
            {
                int plane = bigEndian ? b : (bytesPerSample - 1 - b);
                tmp[(plane * rowSamples) + i] = row[srcBase + b];
            }
        }

        for (int i = tmp.Length - 1; i >= strideSamples; i--)
            tmp[i] = (byte)(tmp[i] - tmp[i - strideSamples]);

        tmp.CopyTo(row);
    }
}
