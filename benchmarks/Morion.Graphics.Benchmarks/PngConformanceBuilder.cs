using System.Buffers.Binary;
using System.IO.Compression;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 依據 ISO/IEC 15948 (W3C PNG) 規格建構 1/2/4/8/16-bit、調色盤 PLTE+tRNS 與 Adam7 交錯測試向量的精簡輔助類別。
/// 所有產出的 PNG 皆同時交由 SkiaSharp (libpng) 與 Morion PngCodec 解碼比對。
/// </summary>
internal static class PngConformanceBuilder
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly int[] Adam7StartX = [0, 4, 0, 2, 0, 1, 0];
    private static readonly int[] Adam7StartY = [0, 0, 4, 0, 2, 0, 1];
    private static readonly int[] Adam7StepX = [8, 8, 4, 4, 2, 2, 1];
    private static readonly int[] Adam7StepY = [8, 8, 8, 4, 4, 2, 2];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] BuildSubByteGrayPng(int width, int height, byte bitDepth, bool adam7)
    {
        int maxVal = (1 << bitDepth) - 1;
        int[] samples = new int[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                samples[(y * width) + x] = ((x * 3) + (y * 5) + ((x ^ y) & 3)) % (maxVal + 1);

        byte[] raw = PackScanlines(width, height, bitDepth, channels: 1, adam7, (x, y, dst, bitOffset) =>
        {
            WriteBits(dst, bitOffset, bitDepth, samples[(y * width) + x]);
        });

        return AssemblePng(width, height, bitDepth, colorType: 0, adam7 ? (byte)1 : (byte)0, null, null, raw);
    }

    public static byte[] BuildSubByteIndexedTrnsPng(int width, int height, byte bitDepth, bool adam7)
    {
        int palSize = 1 << bitDepth;
        byte[] plte = new byte[palSize * 3];
        byte[] trns = new byte[palSize];
        for (int i = 0; i < palSize; i++)
        {
            plte[(i * 3) + 0] = (byte)((i * 255) / Math.Max(1, palSize - 1));
            plte[(i * 3) + 1] = (byte)(((palSize - 1 - i) * 255) / Math.Max(1, palSize - 1));
            plte[(i * 3) + 2] = (byte)(((i * 97) + 40) & 255);
            trns[i] = i == 0 ? (byte)0 : (i == 1 ? (byte)128 : (byte)255);
        }

        byte[] raw = PackScanlines(width, height, bitDepth, channels: 1, adam7, (x, y, dst, bitOffset) =>
        {
            int idx = ((x * 5) + (y * 3)) % palSize;
            WriteBits(dst, bitOffset, bitDepth, idx);
        });

        return AssemblePng(width, height, bitDepth, colorType: 3, adam7 ? (byte)1 : (byte)0, plte, trns, raw);
    }

    public static byte[] BuildAdam7Rgba8Png(ReadOnlySpan<byte> rgba, int width, int height)
    {
        byte[] rgbaCopy = rgba.ToArray();
        byte[] raw = PackScanlines(width, height, bitDepth: 8, channels: 4, adam7: true, (x, y, dst, bitOffset) =>
        {
            int bytePos = bitOffset >> 3;
            int src = ((y * width) + x) * 4;
            dst[bytePos + 0] = rgbaCopy[src + 0];
            dst[bytePos + 1] = rgbaCopy[src + 1];
            dst[bytePos + 2] = rgbaCopy[src + 2];
            dst[bytePos + 3] = rgbaCopy[src + 3];
        });

        return AssemblePng(width, height, bitDepth: 8, colorType: 6, interlace: 1, null, null, raw);
    }

    private static byte[] PackScanlines(
        int width, int height, byte bitDepth, int channels, bool adam7,
        Action<int, int, byte[], int> writePixel)
    {
        using var rawMs = new MemoryStream();
        int passes = adam7 ? 7 : 1;
        int bpp = channels * bitDepth;

        for (int pass = 0; pass < passes; pass++)
        {
            int sx = adam7 ? Adam7StartX[pass] : 0;
            int sy = adam7 ? Adam7StartY[pass] : 0;
            int stepX = adam7 ? Adam7StepX[pass] : 1;
            int stepY = adam7 ? Adam7StepY[pass] : 1;
            int pw = adam7 ? ((width - sx + stepX - 1) / stepX) : width;
            int ph = adam7 ? ((height - sy + stepY - 1) / stepY) : height;
            if (pw <= 0 || ph <= 0) continue;

            int stride = ((pw * bpp) + 7) / 8;
            byte[] row = new byte[stride];

            for (int py = 0; py < ph; py++)
            {
                Array.Clear(row);
                int imgY = sy + (py * stepY);
                for (int px = 0; px < pw; px++)
                {
                    int imgX = sx + (px * stepX);
                    writePixel(imgX, imgY, row, px * bpp);
                }
                rawMs.WriteByte(0); // Filter None
                rawMs.Write(row, 0, stride);
            }
        }
        return rawMs.ToArray();
    }

    private static void WriteBits(byte[] row, int bitOffset, int bitDepth, int value)
    {
        int byteIdx = bitOffset >> 3;
        int bitInByte = bitOffset & 7;
        int shift = 8 - bitInByte - bitDepth;
        int mask = (1 << bitDepth) - 1;
        row[byteIdx] |= (byte)((value & mask) << shift);
    }

    private static byte[] AssemblePng(
        int width, int height, byte bitDepth, byte colorType, byte interlace,
        byte[]? plte, byte[]? trns, byte[] rawScanlines)
    {
        using var ms = new MemoryStream();
        ms.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = interlace;
        WriteChunk(ms, "IHDR"u8, ihdr);

        if (plte is not null) WriteChunk(ms, "PLTE"u8, plte);
        if (trns is not null) WriteChunk(ms, "tRNS"u8, trns);

        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(rawScanlines, 0, rawScanlines.Length);
        WriteChunk(ms, "IDAT"u8, idatMs.ToArray());
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        if (!data.IsEmpty) stream.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        stream.Write(lenBuf);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
