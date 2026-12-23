using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管多執行緒條帶式 RFC 1950/1951 ZLib 壓縮器（<c>pigz</c> 式 <c>Z_SYNC_FLUSH</c> 條帶串接 + O(1) <c>Adler32Combine</c>）：
/// 100% 標準相容於所有 PNG / ZLib 解碼器（<c>libpng</c>、<c>zlib-ng</c>、<c>SkiaSharp</c>、<c>ZLibStream</c>）。
/// </summary>
internal static class PngParallelDeflate
{
    private const uint AdlerMod = 65521u;
    private const int MinParallelBytes = 131_072; // 128 KB
    private const int LargeInputBytes = 1_048_576; // 1 MB
    private const int SmallStripeBytes = 65_536;   // 64 KB
    private const int LargeStripeBytes = 262_144;  // 256 KB (keeps LZ77 ratio loss minimal)
    private const int MaxSmallStripes = 8;
    private const int MaxLargeStripes = 16;

    /// <summary>
    /// 依據 zlib <c>adler32_combine_</c> 公式於 O(1) 時間合併兩段連續資料之 Adler-32 校驗和。
    /// </summary>
    internal static uint Adler32Combine(uint adler1, uint adler2, int len2)
    {
        if (len2 <= 0) return adler1;
        uint rem = (uint)len2 % AdlerMod;
        uint sum1 = adler1 & 0xFFFFu;
        uint sum2 = (rem * sum1) % AdlerMod;
        sum1 += (adler2 & 0xFFFFu) + AdlerMod - 1u;
        sum2 += ((adler1 >> 16) & 0xFFFFu) + ((adler2 >> 16) & 0xFFFFu) + AdlerMod - rem;
        if (sum1 >= AdlerMod) sum1 -= AdlerMod;
        if (sum1 >= AdlerMod) sum1 -= AdlerMod;
        if (sum2 >= (AdlerMod << 1)) sum2 -= (AdlerMod << 1);
        if (sum2 >= AdlerMod) sum2 -= AdlerMod;
        return sum1 | (sum2 << 16);
    }

    /// <summary>
    /// 以單緒或多執行緒條帶式 ZLib 壓縮 <paramref name="scanlines"/> 並寫入 <paramref name="output"/>。
    /// </summary>
    internal static void CompressZlib(
        byte[] scanlines,
        int totalBytes,
        CompressionLevel level,
        PooledWriteStream output,
        int maxDegreeOfParallelism = 1)
    {
        if (maxDegreeOfParallelism == 1 || totalBytes < MinParallelBytes || Environment.ProcessorCount <= 1)
        {
            if (level != CompressionLevel.SmallestSize)
            {
                PngFastZlib.CompressZlib(scanlines.AsSpan(0, totalBytes), level, output.UnderlyingWriter);
                return;
            }
            using var zlib = new ZLibStream(output, level, leaveOpen: true);
            zlib.Write(scanlines, 0, totalBytes);
            return;
        }

        int minStripe = totalBytes >= LargeInputBytes ? LargeStripeBytes : SmallStripeBytes;
        int maxStripes = totalBytes >= LargeInputBytes
            ? Math.Min(Environment.ProcessorCount, MaxLargeStripes)
            : MaxSmallStripes;
        if (maxDegreeOfParallelism > 1)
            maxStripes = Math.Min(maxStripes, maxDegreeOfParallelism);

        int maxBySize = totalBytes / minStripe;
        int stripes = Math.Clamp(Math.Min(Environment.ProcessorCount, maxBySize), 1, Math.Max(1, maxStripes));
        if (stripes < 2)
        {
            if (level != CompressionLevel.SmallestSize)
            {
                PngFastZlib.CompressZlib(scanlines.AsSpan(0, totalBytes), level, output.UnderlyingWriter);
                return;
            }
            using var zlib = new ZLibStream(output, level, leaveOpen: true);
            zlib.Write(scanlines, 0, totalBytes);
            return;
        }

        int baseLen = totalBytes / stripes;
        var chunkStreams = new PooledWriteStream[stripes];
        int[] chunkByteLens = new int[stripes];
        int[] inputLens = new int[stripes];
        uint[] adlers = new uint[stripes];

        try
        {
            Parallel.For(0, stripes, s =>
            {
                int start = s * baseLen;
                int len = (s == stripes - 1) ? (totalBytes - start) : baseLen;
                inputLens[s] = len;
                adlers[s] = PngFastZlib.ComputeAdler32(scanlines.AsSpan(start, len));

                var ws = new PooledWriteStream(Math.Max(1024, len / 2));
                chunkStreams[s] = ws;
                if (level != CompressionLevel.SmallestSize)
                {
                    PngFastZlib.CompressDeflateRaw(
                        scanlines.AsSpan(start, len), level, ws.UnderlyingWriter, emitSyncFlush: s < stripes - 1);
                    chunkByteLens[s] = ws.WrittenLength;
                }
                else if (s < stripes - 1)
                {
                    // Non-final stripe: Flush() emits Z_SYNC_FLUSH (BFINAL=0, byte-aligned ending 00 00 FF FF).
                    // Capture length BEFORE Dispose() so we exclude the trailing BFINAL=1 empty block.
                    using var ds = new DeflateStream(ws, level, leaveOpen: true);
                    ds.Write(scanlines, start, len);
                    ds.Flush();
                    chunkByteLens[s] = (int)ws.Length;
                }
                else
                {
                    using (var ds = new DeflateStream(ws, level, leaveOpen: true))
                    {
                        ds.Write(scanlines, start, len);
                    }
                    chunkByteLens[s] = (int)ws.Length;
                }
            });

            // RFC 1950 ZLib header (CM=8 deflate, CINFO=7 32KB window, FDICT=0)
            byte cmf = 0x78;
            byte flg = level switch
            {
                CompressionLevel.NoCompression or CompressionLevel.Fastest => 0x01,
                CompressionLevel.SmallestSize => 0xDA,
                _ => 0x9C
            };
            output.WriteByte(cmf);
            output.WriteByte(flg);

            uint combinedAdler = adlers[0];
            output.Write(chunkStreams[0].WrittenSpan.Slice(0, chunkByteLens[0]));
            for (int s = 1; s < stripes; s++)
            {
                output.Write(chunkStreams[s].WrittenSpan.Slice(0, chunkByteLens[s]));
                combinedAdler = Adler32Combine(combinedAdler, adlers[s], inputLens[s]);
            }

            Span<byte> trailer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(trailer, combinedAdler);
            output.Write(trailer);
        }
        finally
        {
            for (int s = 0; s < stripes; s++)
                chunkStreams[s]?.Dispose();
        }
    }

    /// <summary>
    /// 平行壓縮 scanlines 並於各條帶 L1/L2 快取熱區同步計算 CRC32，再以 O(log n) <c>Crc32Combine</c> 合併並直接配置確切長度的最終 PNG 位元組陣列。
    /// </summary>
    internal static byte[] CompressZlibToPngBytes(
        byte[] scanlines,
        int totalBytes,
        CompressionLevel level,
        ReadOnlySpan<byte> prefixChunks,
        int maxDegreeOfParallelism = 1)
    {
        int stripes = ResolveStripeCount(totalBytes, maxDegreeOfParallelism);
        if (stripes < 2)
        {
            using var ws = new PooledWriteStream(Math.Max(1024, totalBytes / 3));
            if (level != CompressionLevel.SmallestSize)
            {
                PngFastZlib.CompressZlib(scanlines.AsSpan(0, totalBytes), level, ws.UnderlyingWriter);
            }
            else
            {
                using var zlib = new ZLibStream(ws, level, leaveOpen: true);
                zlib.Write(scanlines, 0, totalBytes);
            }
            return AssemblePngBytes(prefixChunks, ws.WrittenSpan);
        }

        int baseLen = totalBytes / stripes;
        var chunkStreams = new PooledWriteStream[stripes];
        int[] chunkByteLens = new int[stripes];
        int[] inputLens = new int[stripes];
        uint[] adlers = new uint[stripes];
        uint[] stripeCrcs = new uint[stripes];

        try
        {
            Parallel.For(0, stripes, s =>
            {
                int start = s * baseLen;
                int len = (s == stripes - 1) ? (totalBytes - start) : baseLen;
                inputLens[s] = len;
                adlers[s] = PngFastZlib.ComputeAdler32(scanlines.AsSpan(start, len));

                var ws = new PooledWriteStream(Math.Max(1024, len / 2));
                chunkStreams[s] = ws;
                if (level != CompressionLevel.SmallestSize)
                {
                    PngFastZlib.CompressDeflateRaw(
                        scanlines.AsSpan(start, len), level, ws.UnderlyingWriter, emitSyncFlush: s < stripes - 1);
                    chunkByteLens[s] = ws.WrittenLength;
                }
                else if (s < stripes - 1)
                {
                    using var ds = new DeflateStream(ws, level, leaveOpen: true);
                    ds.Write(scanlines, start, len);
                    ds.Flush();
                    chunkByteLens[s] = (int)ws.Length;
                }
                else
                {
                    using (var ds = new DeflateStream(ws, level, leaveOpen: true))
                    {
                        ds.Write(scanlines, start, len);
                    }
                    chunkByteLens[s] = (int)ws.Length;
                }

                stripeCrcs[s] = PngCodec.UpdateCrc(0xFFFFFFFFu, ws.WrittenSpan.Slice(0, chunkByteLens[s])) ^ 0xFFFFFFFFu;
            });

            return AssembleParallelZlibPngBytes(prefixChunks, chunkStreams, chunkByteLens, inputLens, adlers, stripeCrcs, stripes, level);
        }
        finally
        {
            for (int s = 0; s < stripes; s++)
                chunkStreams[s]?.Dispose();
        }
    }

    /// <summary>
    /// 合併多條帶 Z_SYNC_FLUSH 輸出與各條帶 Adler-32 / CRC-32，直接配置確切長度的最終 PNG 位元組陣列。
    /// </summary>
    internal static byte[] AssembleParallelZlibPngBytes(
        ReadOnlySpan<byte> prefixChunks,
        PooledWriteStream[] chunkStreams,
        int[] chunkByteLens,
        int[] inputLens,
        uint[] adlers,
        uint[] stripeCrcs,
        int stripes,
        CompressionLevel level)
    {
        byte cmf = 0x78;
        byte flg = level switch
        {
            CompressionLevel.NoCompression or CompressionLevel.Fastest => 0x01,
            CompressionLevel.SmallestSize => 0xDA,
            _ => 0x9C
        };

        long totalCompressed = 2 + 4;
        uint combinedAdler = adlers[0];
        for (int s = 0; s < stripes; s++)
        {
            totalCompressed += chunkByteLens[s];
            if (s > 0) combinedAdler = Adler32Combine(combinedAdler, adlers[s], inputLens[s]);
        }

        Span<byte> hdr2 = [cmf, flg];
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, combinedAdler);

        uint idatCrc = PngCodec.UpdateCrc(0xFFFFFFFFu, "IDAT"u8);
        idatCrc = PngCodec.UpdateCrc(idatCrc, hdr2) ^ 0xFFFFFFFFu;
        for (int s = 0; s < stripes; s++)
            idatCrc = PngCodec.Crc32Combine(idatCrc, stripeCrcs[s], chunkByteLens[s]);
        idatCrc = PngCodec.UpdateCrc(idatCrc ^ 0xFFFFFFFFu, trailer) ^ 0xFFFFFFFFu;

        int idatLen = checked((int)totalCompressed);
        byte[] png = GC.AllocateUninitializedArray<byte>(checked(prefixChunks.Length + 12 + idatLen + 12));
        Span<byte> dst = png;
        prefixChunks.CopyTo(dst);
        int pos = prefixChunks.Length;

        BinaryPrimitives.WriteInt32BigEndian(dst.Slice(pos, 4), idatLen);
        "IDAT"u8.CopyTo(dst.Slice(pos + 4, 4));
        pos += 8;
        dst[pos++] = cmf;
        dst[pos++] = flg;
        for (int s = 0; s < stripes; s++)
        {
            int clen = chunkByteLens[s];
            chunkStreams[s].WrittenSpan.Slice(0, clen).CopyTo(dst.Slice(pos, clen));
            pos += clen;
        }
        trailer.CopyTo(dst.Slice(pos, 4));
        pos += 4;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(pos, 4), idatCrc);
        pos += 4;

        WriteIendChunk(dst.Slice(pos, 12));
        return png;
    }

    internal static byte[] AssemblePngBytes(ReadOnlySpan<byte> prefixChunks, ReadOnlySpan<byte> idatPayload)
    {
        int idatLen = idatPayload.Length;
        byte[] png = GC.AllocateUninitializedArray<byte>(checked(prefixChunks.Length + 12 + idatLen + 12));
        Span<byte> dst = png;
        prefixChunks.CopyTo(dst);
        int pos = prefixChunks.Length;

        BinaryPrimitives.WriteInt32BigEndian(dst.Slice(pos, 4), idatLen);
        "IDAT"u8.CopyTo(dst.Slice(pos + 4, 4));
        idatPayload.CopyTo(dst.Slice(pos + 8, idatLen));

        uint crc = 0xFFFFFFFFu;
        crc = PngCodec.UpdateCrc(crc, "IDAT"u8);
        crc = PngCodec.UpdateCrc(crc, idatPayload);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(pos + 8 + idatLen, 4), crc);
        WriteIendChunk(dst.Slice(pos + 12 + idatLen, 12));
        return png;
    }

    internal static void WriteIendChunk(Span<byte> dst)
    {
        BinaryPrimitives.WriteInt32BigEndian(dst[..4], 0);
        "IEND"u8.CopyTo(dst.Slice(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(8, 4), 0xAE426082u);
    }

    internal static int ResolveStripeCount(int totalBytes, int maxDegreeOfParallelism)
    {
        if (maxDegreeOfParallelism == 1 || totalBytes < MinParallelBytes || Environment.ProcessorCount <= 1)
            return 1;

        int minStripe = totalBytes >= LargeInputBytes ? LargeStripeBytes : SmallStripeBytes;
        int maxStripes = totalBytes >= LargeInputBytes
            ? Math.Min(Environment.ProcessorCount, MaxLargeStripes)
            : MaxSmallStripes;
        if (maxDegreeOfParallelism > 1)
            maxStripes = Math.Min(maxStripes, maxDegreeOfParallelism);

        int maxBySize = totalBytes / minStripe;
        return Math.Clamp(Math.Min(Environment.ProcessorCount, maxBySize), 1, Math.Max(1, maxStripes));
    }
}
