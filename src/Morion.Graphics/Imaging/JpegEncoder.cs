using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public enum JpegSubsampling : byte
{
    Yuv444 = 0,
    Yuv420 = 1,
    Yuv422 = 2,
    Grayscale = 3
}

/// <summary>
/// 純 .NET 10 零第三方相依 JPEG (Baseline SOF0 / Progressive SOF2, 4:4:4 / 4:2:2 / 4:2:0 / Grayscale) 編碼器。
/// </summary>
public static partial class JpegEncoder
{
    private static readonly int[] ZigZagToNatural =
    [
         0,  1,  8, 16,  9,  2,  3, 10,
        17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63
    ];

    private static readonly byte[] StdLumaQt =
    [
        16,11,10,16,24,40,51,61, 12,12,14,19,26,58,60,55,
        14,13,16,24,40,57,69,56, 14,17,22,29,51,87,80,62,
        18,22,37,56,68,109,103,77, 24,35,55,64,81,104,113,92,
        49,64,78,87,103,121,120,101, 72,92,95,98,112,100,103,99
    ];

    private static readonly byte[] StdChromaQt =
    [
        17,18,24,47,99,99,99,99, 18,21,26,66,99,99,99,99,
        24,26,56,99,99,99,99,99, 47,66,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99
    ];

    private static readonly byte[] DcLumaLen = [0,1,5,1,1,1,1,1,1,0,0,0,0,0,0,0];
    private static readonly byte[] DcLumaVal = [0,1,2,3,4,5,6,7,8,9,10,11];
    private static readonly byte[] DcChromaLen = [0,3,1,1,1,1,1,1,1,1,1,0,0,0,0,0];
    private static readonly byte[] DcChromaVal = [0,1,2,3,4,5,6,7,8,9,10,11];

    private static readonly byte[] AcLumaLen = [0,2,1,3,3,2,4,3,5,5,4,4,0,0,1,0x7d];
    private static readonly byte[] AcLumaVal =
    [
        0x01,0x02,0x03,0x00,0x04,0x11,0x05,0x12,0x21,0x31,0x41,0x06,0x13,0x51,0x61,0x07,
        0x22,0x71,0x14,0x32,0x81,0x91,0xa1,0x08,0x23,0x42,0xb1,0xc1,0x15,0x52,0xd1,0xf0,
        0x24,0x33,0x62,0x72,0x82,0x09,0x0a,0x16,0x17,0x18,0x19,0x1a,0x25,0x26,0x27,0x28,
        0x29,0x2a,0x34,0x35,0x36,0x37,0x38,0x39,0x3a,0x43,0x44,0x45,0x46,0x47,0x48,0x49,
        0x4a,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5a,0x63,0x64,0x65,0x66,0x67,0x68,0x69,
        0x6a,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7a,0x83,0x84,0x85,0x86,0x87,0x88,0x89,
        0x8a,0x92,0x93,0x94,0x95,0x96,0x97,0x98,0x99,0x9a,0xa2,0xa3,0xa4,0xa5,0xa6,0xa7,
        0xa8,0xa9,0xaa,0xb2,0xb3,0xb4,0xb5,0xb6,0xb7,0xb8,0xb9,0xba,0xc2,0xc3,0xc4,0xc5,
        0xc6,0xc7,0xc8,0xc9,0xca,0xd2,0xd3,0xd4,0xd5,0xd6,0xd7,0xd8,0xd9,0xda,0xe1,0xe2,
        0xe3,0xe4,0xe5,0xe6,0xe7,0xe8,0xe9,0xea,0xf1,0xf2,0xf3,0xf4,0xf5,0xf6,0xf7,0xf8,
        0xf9,0xfa
    ];

    private static readonly byte[] AcChromaLen = [0,2,1,2,4,4,3,4,7,5,4,4,0,1,2,0x77];
    private static readonly byte[] AcChromaVal =
    [
        0x00,0x01,0x02,0x03,0x11,0x04,0x05,0x21,0x31,0x06,0x12,0x41,0x51,0x07,0x61,0x71,
        0x13,0x22,0x32,0x81,0x08,0x14,0x42,0x91,0xa1,0xb1,0xc1,0x09,0x23,0x33,0x52,0xf0,
        0x15,0x62,0x72,0xd1,0x0a,0x16,0x24,0x34,0xe1,0x25,0xf1,0x17,0x18,0x19,0x1a,0x26,
        0x27,0x28,0x29,0x2a,0x35,0x36,0x37,0x38,0x39,0x3a,0x43,0x44,0x45,0x46,0x47,0x48,
        0x49,0x4a,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5a,0x63,0x64,0x65,0x66,0x67,0x68,
        0x69,0x6a,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7a,0x82,0x83,0x84,0x85,0x86,0x87,
        0x88,0x89,0x8a,0x92,0x93,0x94,0x95,0x96,0x97,0x98,0x99,0x9a,0xa2,0xa3,0xa4,0xa5,
        0xa6,0xa7,0xa8,0xa9,0xaa,0xb2,0xb3,0xb4,0xb5,0xb6,0xb7,0xb8,0xb9,0xba,0xc2,0xc3,
        0xc4,0xc5,0xc6,0xc7,0xc8,0xc9,0xca,0xd2,0xd3,0xd4,0xd5,0xd6,0xd7,0xd8,0xd9,0xda,
        0xe2,0xe3,0xe4,0xe5,0xe6,0xe7,0xe8,0xe9,0xea,0xf2,0xf3,0xf4,0xf5,0xf6,0xf7,0xf8,
        0xf9,0xfa
    ];

    private static readonly (ushort Code, byte Len)[] DcLumaEnc = BuildEncodeTable(DcLumaLen, DcLumaVal);
    private static readonly (ushort Code, byte Len)[] DcChromaEnc = BuildEncodeTable(DcChromaLen, DcChromaVal);
    private static readonly (ushort Code, byte Len)[] AcLumaEnc = BuildEncodeTable(AcLumaLen, AcLumaVal);
    private static readonly (ushort Code, byte Len)[] AcChromaEnc = BuildEncodeTable(AcChromaLen, AcChromaVal);
    private static readonly uint[] DcLumaPacked = BuildPackedEncodeTable(DcLumaEnc);
    private static readonly uint[] DcChromaPacked = BuildPackedEncodeTable(DcChromaEnc);
    private static readonly uint[] AcLumaPacked = BuildPackedEncodeTable(AcLumaEnc);
    private static readonly uint[] AcChromaPacked = BuildPackedEncodeTable(AcChromaEnc);

    private static uint[] BuildPackedEncodeTable((ushort Code, byte Len)[] src)
    {
        var packed = new uint[src.Length];
        for (int i = 0; i < src.Length; i++)
            packed[i] = ((uint)src[i].Code << 8) | src[i].Len;
        return packed;
    }

    private static (ushort Code, byte Len)[] BuildEncodeTable(byte[] lengths, byte[] values)
    {
        var table = new (ushort Code, byte Len)[256];
        int code = 0;
        int k = 0;
        for (int bits = 1; bits <= 16; bits++)
        {
            for (int j = 0; j < lengths[bits - 1]; j++)
            {
                table[values[k++]] = ((ushort)code, (byte)bits);
                code++;
            }
            code <<= 1;
        }
        return table;
    }

    public static byte[] EncodeBaseline444(byte[] rgbaBytes, int width, int height, int quality = 90)
    {
        ArgumentNullException.ThrowIfNull(rgbaBytes);
        return Encode(rgbaBytes, width, height, quality, JpegSubsampling.Yuv444);
    }

    public static byte[] EncodeBaseline444(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 90) =>
        Encode(rgbaBytes, width, height, quality, JpegSubsampling.Yuv444);

    public static byte[] Encode(byte[] rgbaBytes, int width, int height, int quality = 90, JpegSubsampling subsampling = JpegSubsampling.Yuv444)
    {
        ArgumentNullException.ThrowIfNull(rgbaBytes);
        if (subsampling is JpegSubsampling.Yuv422 or JpegSubsampling.Grayscale)
        {
            return Encode(rgbaBytes.AsSpan(), width, height, new JpegEncodeOptions(quality, subsampling));
        }
        return EncodeCore(rgbaBytes, rgbaBytes.Length, width, height, quality, subsampling);
    }

    /// <summary>使用 <see cref="ReadOnlyMemory{T}"/> 編碼 RGBA8 影像為 JPEG 位元組陣列（若底層為陣列則零複製）。</summary>
    public static byte[] Encode(ReadOnlyMemory<byte> rgbaBytes, int width, int height, int quality = 90, JpegSubsampling subsampling = JpegSubsampling.Yuv444)
    {
        if (subsampling is not (JpegSubsampling.Yuv422 or JpegSubsampling.Grayscale) &&
            MemoryMarshal.TryGetArray(rgbaBytes, out ArraySegment<byte> seg) &&
            seg.Array is not null && seg.Offset == 0)
        {
            return EncodeCore(seg.Array, seg.Count, width, height, quality, subsampling);
        }
        return Encode(rgbaBytes.Span, width, height, quality, subsampling);
    }

    public static byte[] Encode(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 90, JpegSubsampling subsampling = JpegSubsampling.Yuv444)
    {
        if (subsampling is JpegSubsampling.Yuv422 or JpegSubsampling.Grayscale)
        {
            return Encode(rgbaBytes, width, height, new JpegEncodeOptions(quality, subsampling));
        }
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = width * height * 4;
        if (rgbaBytes.Length < need) throw new ArgumentException("RGBA buffer too small.", nameof(rgbaBytes));

        if ((long)width * height >= 16384)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(need);
            try
            {
                rgbaBytes[..need].CopyTo(rented);
                return EncodeCore(rented, need, width, height, quality, subsampling);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return EncodeSequential(rgbaBytes, width, height, quality, subsampling);
    }

    private static byte[] EncodeCore(byte[] rgbaBytes, int length, int width, int height, int quality, JpegSubsampling subsampling)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = width * height * 4;
        if (length < need) throw new ArgumentException("RGBA buffer too small.", nameof(rgbaBytes));

        if ((long)width * height < 16384)
        {
            return EncodeSequential(rgbaBytes.AsSpan(0, need), width, height, quality, subsampling);
        }

        int q = Math.Clamp(quality, 1, 100);
        int scale = q < 50 ? 5000 / q : 200 - (q * 2);

        float[] invQts = ArrayPool<float>.Shared.Rent(128);
        float[] invQtsNatural = ArrayPool<float>.Shared.Rent(128);
        Span<byte> lumaQt = stackalloc byte[64];
        Span<byte> chromaQt = stackalloc byte[64];
        for (int i = 0; i < 64; i++)
        {
            int idx = ZigZagToNatural[i];
            byte lq = (byte)Math.Clamp(((StdLumaQt[idx] * scale) + 50) / 100, 1, 255);
            byte cq = (byte)Math.Clamp(((StdChromaQt[idx] * scale) + 50) / 100, 1, 255);
            lumaQt[i] = lq;
            chromaQt[i] = cq;
            float invL = 1f / lq;
            float invC = 1f / cq;
            invQts[i] = invL;
            invQts[64 + i] = invC;
            invQtsNatural[idx] = invL;
            invQtsNatural[64 + idx] = invC;
        }

        bool is420 = subsampling == JpegSubsampling.Yuv420;
        int mcuW = is420 ? 16 : 8;
        int mcuH = is420 ? 16 : 8;
        int mcuCols = (width + mcuW - 1) / mcuW;
        int mcuRows = (height + mcuH - 1) / mcuH;
        int blocksPerMcu = is420 ? 6 : 3;
        int totalBlocks = mcuRows * mcuCols * blocksPerMcu;
        short[] quantBlocks = ArrayPool<short>.Shared.Rent(totalBlocks * 64);

        try
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && mcuRows > 1 && Environment.ProcessorCount > 1)
            {
                EncodeMcuRowsParallel(
                    mcuRows, mcuCols, mcuW, mcuH, blocksPerMcu, is420,
                    rgbaBytes, width, height, invQts, invQtsNatural, quantBlocks);
            }
            else
            {
                for (int mcuRow = 0; mcuRow < mcuRows; mcuRow++)
                {
                    EncodeMcuRow(
                        mcuRow, mcuCols, mcuW, mcuH, blocksPerMcu, is420,
                        rgbaBytes, width, height, invQts, invQtsNatural, quantBlocks);
                }
            }

            using var outStream = CreateJpegHeaderStream(width, height, is420, lumaQt, chromaQt);
            var bw = new BitWriter(outStream);
            try
            {
                int dcY = 0, dcCb = 0, dcCr = 0;
                int blockIdx = 0;
                int totalMcu = mcuRows * mcuCols;
                if (!is420)
                {
                    for (int m = 0; m < totalMcu; m++, blockIdx += 3)
                    {
                        dcY = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan(blockIdx * 64, 64), dcY, DcLumaPacked, AcLumaPacked);
                        dcCb = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan((blockIdx + 1) * 64, 64), dcCb, DcChromaPacked, AcChromaPacked);
                        dcCr = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan((blockIdx + 2) * 64, 64), dcCr, DcChromaPacked, AcChromaPacked);
                    }
                }
                else
                {
                    for (int m = 0; m < totalMcu; m++, blockIdx += 6)
                    {
                        for (int k = 0; k < 4; k++)
                            dcY = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan((blockIdx + k) * 64, 64), dcY, DcLumaPacked, AcLumaPacked);
                        dcCb = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan((blockIdx + 4) * 64, 64), dcCb, DcChromaPacked, AcChromaPacked);
                        dcCr = WriteQuantizedBlockPacked(ref bw, quantBlocks.AsSpan((blockIdx + 5) * 64, 64), dcCr, DcChromaPacked, AcChromaPacked);
                    }
                }
                bw.Flush();
            }
            finally
            {
                bw.Dispose();
            }
            outStream.Write([0xFF, 0xD9]);
            return outStream.ToArray();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(invQtsNatural);
            ArrayPool<float>.Shared.Return(invQts);
            ArrayPool<short>.Shared.Return(quantBlocks);
        }
    }

    private static void EncodeMcuRowsParallel(
        int mcuRows, int mcuCols, int mcuW, int mcuH, int blocksPerMcu, bool is420,
        byte[] rgbaBytes, int width, int height, float[] invQts, float[] invQtsNatural, short[] quantBlocks)
    {
        Parallel.For(0, mcuRows, mcuRow =>
            EncodeMcuRow(
                mcuRow, mcuCols, mcuW, mcuH, blocksPerMcu, is420,
                rgbaBytes, width, height, invQts, invQtsNatural, quantBlocks));
    }

    private static void EncodeMcuRow(
        int mcuRow, int mcuCols, int mcuW, int mcuH, int blocksPerMcu, bool is420,
        byte[] rgbaBytes, int width, int height, float[] invQts, float[] invQtsNatural, short[] quantBlocks)
    {
        Span<float> blockY = stackalloc float[64];
        Span<float> blockY01 = stackalloc float[64];
        Span<float> blockY10 = stackalloc float[64];
        Span<float> blockY11 = stackalloc float[64];
        Span<float> blockCb = stackalloc float[64];
        Span<float> blockCr = stackalloc float[64];
        Span<float> dct = stackalloc float[64];
        ReadOnlySpan<float> invLuma = invQts.AsSpan(0, 64);
        ReadOnlySpan<float> invChroma = invQts.AsSpan(64, 64);
        ReadOnlySpan<float> invLumaNat = invQtsNatural.AsSpan(0, 64);
        ReadOnlySpan<float> invChromaNat = invQtsNatural.AsSpan(64, 64);
        int by = mcuRow * mcuH;
        bool fullY = by + mcuH <= height;

        for (int mcuCol = 0; mcuCol < mcuCols; mcuCol++)
        {
            int bx = mcuCol * mcuW;
            int dstBlockBase = ((mcuRow * mcuCols) + mcuCol) * blocksPerMcu;
            bool fullTile = fullY && (bx + mcuW <= width);

            if (!is420)
            {
                if (fullTile)
                {
                    FillBlock444Simd(rgbaBytes, width, bx, by, blockY, blockCb, blockCr);
                }
                else
                {
                    for (int r = 0; r < 8; r++)
                    {
                        int py = Math.Min(by + r, height - 1);
                        int rowOff = py * width * 4;
                        int bi = r * 8;
                        for (int c = 0; c < 8; c++)
                        {
                            int px = Math.Min(bx + c, width - 1);
                            int o = rowOff + (px * 4);
                            float r8 = rgbaBytes[o], g8 = rgbaBytes[o + 1], b8 = rgbaBytes[o + 2];
                            blockY[bi + c] = (0.299f * r8) + (0.587f * g8) + (0.114f * b8) - 128f;
                            blockCb[bi + c] = (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                            blockCr[bi + c] = (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
                        }
                    }
                }

                ForwardAndQuantize(blockY, dct, invLumaNat, invLuma, quantBlocks.AsSpan(dstBlockBase * 64, 64));
                ForwardAndQuantize(blockCb, dct, invChromaNat, invChroma, quantBlocks.AsSpan((dstBlockBase + 1) * 64, 64));
                ForwardAndQuantize(blockCr, dct, invChromaNat, invChroma, quantBlocks.AsSpan((dstBlockBase + 2) * 64, 64));
            }
            else
            {
                int bOut = dstBlockBase;
                if (fullTile)
                {
                    FillMcu420Simd(rgbaBytes, width, bx, by, blockY, blockY01, blockY10, blockY11, blockCb, blockCr);
                    ForwardAndQuantize(blockY, dct, invLumaNat, invLuma, quantBlocks.AsSpan((bOut++) * 64, 64));
                    ForwardAndQuantize(blockY01, dct, invLumaNat, invLuma, quantBlocks.AsSpan((bOut++) * 64, 64));
                    ForwardAndQuantize(blockY10, dct, invLumaNat, invLuma, quantBlocks.AsSpan((bOut++) * 64, 64));
                    ForwardAndQuantize(blockY11, dct, invLumaNat, invLuma, quantBlocks.AsSpan((bOut++) * 64, 64));
                }
                else
                {
                    for (int subY = 0; subY < 2; subY++)
                    {
                        for (int subX = 0; subX < 2; subX++)
                        {
                            for (int r = 0; r < 8; r++)
                            {
                                int py = Math.Min(by + (subY * 8) + r, height - 1);
                                int rowOff = py * width * 4;
                                int bi = r * 8;
                                for (int c = 0; c < 8; c++)
                                {
                                    int px = Math.Min(bx + (subX * 8) + c, width - 1);
                                    int o = rowOff + (px * 4);
                                    blockY[bi + c] = (0.299f * rgbaBytes[o]) + (0.587f * rgbaBytes[o + 1]) + (0.114f * rgbaBytes[o + 2]) - 128f;
                                }
                            }
                            ForwardAndQuantize(blockY, dct, invLumaNat, invLuma, quantBlocks.AsSpan((bOut++) * 64, 64));
                        }
                    }

                    for (int r = 0; r < 8; r++)
                    {
                        int y0 = Math.Min(by + (r * 2), height - 1);
                        int y1 = Math.Min(by + (r * 2) + 1, height - 1);
                        int row0 = y0 * width * 4;
                        int row1 = y1 * width * 4;
                        for (int c = 0; c < 8; c++)
                        {
                            int x0 = Math.Min(bx + (c * 2), width - 1);
                            int x1 = Math.Min(bx + (c * 2) + 1, width - 1);
                            int o00 = row0 + (x0 * 4), o01 = row0 + (x1 * 4);
                            int o10 = row1 + (x0 * 4), o11 = row1 + (x1 * 4);
                            float rSum = rgbaBytes[o00] + rgbaBytes[o01] + rgbaBytes[o10] + rgbaBytes[o11];
                            float gSum = rgbaBytes[o00 + 1] + rgbaBytes[o01 + 1] + rgbaBytes[o10 + 1] + rgbaBytes[o11 + 1];
                            float bSum = rgbaBytes[o00 + 2] + rgbaBytes[o01 + 2] + rgbaBytes[o10 + 2] + rgbaBytes[o11 + 2];
                            blockCb[(r * 8) + c] = ((-0.168736f * rSum) - (0.331264f * gSum) + (0.5f * bSum)) * 0.25f;
                            blockCr[(r * 8) + c] = ((0.5f * rSum) - (0.418688f * gSum) - (0.081312f * bSum)) * 0.25f;
                        }
                    }
                }

                ForwardAndQuantize(blockCb, dct, invChromaNat, invChroma, quantBlocks.AsSpan(bOut * 64, 64));
                ForwardAndQuantize(blockCr, dct, invChromaNat, invChroma, quantBlocks.AsSpan((bOut + 1) * 64, 64));
            }
        }
    }

    private static PooledWriteStream CreateJpegHeaderStream(int width, int height, bool is420, ReadOnlySpan<byte> lumaQt, ReadOnlySpan<byte> chromaQt)
    {
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "JPEG dimensions must be in 1..65535.");
        var ms = new PooledWriteStream(Math.Max(1024, (width * height) / 2));
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]); // APP0

        WriteDqt(ms, 0, lumaQt);
        WriteDqt(ms, 1, chromaQt);

        ms.Write([0xFF, 0xC0, 0x00, 17, 8]);
        WriteU16BE(ms, (ushort)height);
        WriteU16BE(ms, (ushort)width);
        byte yHv = is420 ? (byte)0x22 : (byte)0x11;
        ms.Write([3, 1, yHv, 0, 2, 0x11, 1, 3, 0x11, 1]);

        WriteDht(ms, 0x00, DcLumaLen, DcLumaVal);
        WriteDht(ms, 0x10, AcLumaLen, AcLumaVal);
        WriteDht(ms, 0x01, DcChromaLen, DcChromaVal);
        WriteDht(ms, 0x11, AcChromaLen, AcChromaVal);

        ms.Write([0xFF, 0xDA, 0x00, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0x00, 0x3F, 0x00]);
        return ms;
    }

    private static byte[] EncodeSequential(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality, JpegSubsampling subsampling)
    {
        int q = Math.Clamp(quality, 1, 100);
        int scale = q < 50 ? 5000 / q : 200 - (q * 2);

        Span<byte> lumaQt = stackalloc byte[64];
        Span<byte> chromaQt = stackalloc byte[64];
        Span<float> invLumaQt = stackalloc float[64];
        Span<float> invChromaQt = stackalloc float[64];
        for (int i = 0; i < 64; i++)
        {
            int idx = ZigZagToNatural[i];
            byte lq = (byte)Math.Clamp(((StdLumaQt[idx] * scale) + 50) / 100, 1, 255);
            byte cq = (byte)Math.Clamp(((StdChromaQt[idx] * scale) + 50) / 100, 1, 255);
            lumaQt[i] = lq;
            chromaQt[i] = cq;
            invLumaQt[i] = 1f / lq;
            invChromaQt[i] = 1f / cq;
        }

        bool is420 = subsampling == JpegSubsampling.Yuv420;
        using var ms = CreateJpegHeaderStream(width, height, is420, lumaQt, chromaQt);

        var bw = new BitWriter(ms);
        try
        {
            Span<float> blockY = stackalloc float[64];
            Span<float> blockCb = stackalloc float[64];
            Span<float> blockCr = stackalloc float[64];
            Span<int> zz = stackalloc int[64];
            int dcY = 0, dcCb = 0, dcCr = 0;

            if (!is420)
            {
                for (int by = 0; by < height; by += 8)
                {
                    for (int bx = 0; bx < width; bx += 8)
                    {
                        for (int r = 0; r < 8; r++)
                        {
                            int py = Math.Min(by + r, height - 1);
                            int rowOff = py * width * 4;
                            int bi = r * 8;
                            for (int c = 0; c < 8; c++)
                            {
                                int px = Math.Min(bx + c, width - 1);
                                int o = rowOff + (px * 4);
                                float r8 = rgbaBytes[o], g8 = rgbaBytes[o + 1], b8 = rgbaBytes[o + 2];
                                blockY[bi + c] = (0.299f * r8) + (0.587f * g8) + (0.114f * b8) - 128f;
                                blockCb[bi + c] = (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                                blockCr[bi + c] = (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
                            }
                        }
                        dcY = EncodeBlock(ref bw, blockY, invLumaQt, dcY, DcLumaEnc, AcLumaEnc, zz);
                        dcCb = EncodeBlock(ref bw, blockCb, invChromaQt, dcCb, DcChromaEnc, AcChromaEnc, zz);
                        dcCr = EncodeBlock(ref bw, blockCr, invChromaQt, dcCr, DcChromaEnc, AcChromaEnc, zz);
                    }
                }
            }
            else
            {
                for (int by = 0; by < height; by += 16)
                {
                    for (int bx = 0; bx < width; bx += 16)
                    {
                        for (int subY = 0; subY < 2; subY++)
                        {
                            for (int subX = 0; subX < 2; subX++)
                            {
                                for (int r = 0; r < 8; r++)
                                {
                                    int py = Math.Min(by + (subY * 8) + r, height - 1);
                                    int rowOff = py * width * 4;
                                    int bi = r * 8;
                                    for (int c = 0; c < 8; c++)
                                    {
                                        int px = Math.Min(bx + (subX * 8) + c, width - 1);
                                        int o = rowOff + (px * 4);
                                        blockY[bi + c] = (0.299f * rgbaBytes[o]) + (0.587f * rgbaBytes[o + 1]) + (0.114f * rgbaBytes[o + 2]) - 128f;
                                    }
                                }
                                dcY = EncodeBlock(ref bw, blockY, invLumaQt, dcY, DcLumaEnc, AcLumaEnc, zz);
                            }
                        }

                        for (int r = 0; r < 8; r++)
                        {
                            for (int c = 0; c < 8; c++)
                            {
                                float cbSum = 0f, crSum = 0f;
                                for (int dy = 0; dy < 2; dy++)
                                {
                                    int py = Math.Min(by + (r * 2) + dy, height - 1);
                                    int rowOff = py * width * 4;
                                    for (int dx = 0; dx < 2; dx++)
                                    {
                                        int px = Math.Min(bx + (c * 2) + dx, width - 1);
                                        int o = rowOff + (px * 4);
                                        float r8 = rgbaBytes[o], g8 = rgbaBytes[o + 1], b8 = rgbaBytes[o + 2];
                                        cbSum += (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                                        crSum += (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
                                    }
                                }
                                blockCb[(r * 8) + c] = cbSum * 0.25f;
                                blockCr[(r * 8) + c] = crSum * 0.25f;
                            }
                        }
                        dcCb = EncodeBlock(ref bw, blockCb, invChromaQt, dcCb, DcChromaEnc, AcChromaEnc, zz);
                        dcCr = EncodeBlock(ref bw, blockCr, invChromaQt, dcCr, DcChromaEnc, AcChromaEnc, zz);
                    }
                }
            }

            bw.Flush();
        }
        finally
        {
            bw.Dispose();
        }
        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForwardAndQuantize(
        Span<float> spatial, scoped Span<float> dct, ReadOnlySpan<float> invQtZigZag, Span<short> zzOut) =>
        ForwardAndQuantize(spatial, dct, ReadOnlySpan<float>.Empty, invQtZigZag, zzOut);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForwardAndQuantize(
        Span<float> spatial, scoped Span<float> dct, ReadOnlySpan<float> invQtNatural, ReadOnlySpan<float> invQtZigZag, Span<short> zzOut)
    {
        JpegFastDct.ForwardDct8x8(spatial, dct);
        QuantizeDctToZigZagSimd(dct, invQtNatural, invQtZigZag, zzOut);
    }

    private static int WriteQuantizedBlockPacked(
        ref BitWriter bw, scoped ReadOnlySpan<short> zz, int prevDc, uint[] dcPacked, uint[] acPacked)
    {
        ref short zzRef = ref MemoryMarshal.GetReference(zz);
        ref uint dcRef = ref MemoryMarshal.GetArrayDataReference(dcPacked);
        ref uint acRef = ref MemoryMarshal.GetArrayDataReference(acPacked);

        int dc = zzRef;
        WriteSignedValuePacked(ref bw, dc - prevDc, ref dcRef, 0);

        ulong mask = BuildNonZeroMask64Simd(zz) & ~1UL;
        if (mask == 0)
        {
            uint eob = acRef;
            bw.WriteBits(eob >> 8, (int)(eob & 0xFFu));
            return dc;
        }

        uint zrlPacked = Unsafe.Add(ref acRef, 0xF0);
        uint zrlCode = zrlPacked >> 8;
        int zrlLen = (int)(zrlPacked & 0xFFu);
        int prevK = 0;
        while (mask != 0)
        {
            int k = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1UL;
            int run = k - prevK - 1;
            prevK = k;
            while (run >= 16)
            {
                bw.WriteBits(zrlCode, zrlLen);
                run -= 16;
            }
            WriteSignedValuePacked(ref bw, Unsafe.Add(ref zzRef, k), ref acRef, run << 4);
        }

        if (prevK < 63)
        {
            uint eob = acRef;
            bw.WriteBits(eob >> 8, (int)(eob & 0xFFu));
        }
        return dc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSignedValuePacked(ref BitWriter bw, int val, ref uint tableRef, int symbolPrefix)
    {
        if (val == 0)
        {
            uint h = Unsafe.Add(ref tableRef, symbolPrefix);
            bw.WriteBits(h >> 8, (int)(h & 0xFFu));
            return;
        }

        uint abs = (uint)(val < 0 ? -val : val);
        int cat = BitOperations.Log2(abs) + 1;
        uint ht = Unsafe.Add(ref tableRef, symbolPrefix | cat);
        int bitsVal = val > 0 ? val : val + ((1 << cat) - 1);
        bw.WriteBits(((ht >> 8) << cat) | (uint)bitsVal, (int)(ht & 0xFFu) + cat);
    }

    private static int WriteQuantizedBlock(
        ref BitWriter bw, scoped ReadOnlySpan<short> zz, int prevDc, (ushort Code, byte Len)[] dcTable, (ushort Code, byte Len)[] acTable)
    {
        int dc = zz[0];
        WriteSignedValue(ref bw, dc - prevDc, dcTable, 0);

        int lastNonZero = FindLastNonZeroSimd(zz);

        int zeroRun = 0;
        for (int k = 1; k <= lastNonZero; k++)
        {
            int val = zz[k];
            if (val == 0)
            {
                zeroRun++;
                if (zeroRun == 16)
                {
                    var zrl = acTable[0xF0];
                    bw.WriteBits(zrl.Code, zrl.Len);
                    zeroRun = 0;
                }
            }
            else
            {
                WriteSignedValue(ref bw, val, acTable, zeroRun << 4);
                zeroRun = 0;
            }
        }

        if (lastNonZero < 63)
        {
            var eob = acTable[0x00];
            bw.WriteBits(eob.Code, eob.Len);
        }
        return dc;
    }

    private static int EncodeBlock(
        ref BitWriter bw,
        scoped Span<float> spatial,
        scoped ReadOnlySpan<float> invQtZigZag,
        int prevDc,
        (ushort Code, byte Len)[] dcTable,
        (ushort Code, byte Len)[] acTable,
        scoped Span<int> zz)
    {
        Span<float> dct = stackalloc float[64];
        Span<short> zz16 = stackalloc short[64];
        ForwardAndQuantize(spatial, dct, ReadOnlySpan<float>.Empty, invQtZigZag, zz16);
        _ = zz;
        return WriteQuantizedBlock(ref bw, zz16, prevDc, dcTable, acTable);
    }

    private static void WriteSignedValue(ref BitWriter bw, int val, (ushort Code, byte Len)[] table, int symbolPrefix)
    {
        if (val == 0)
        {
            var h = table[symbolPrefix];
            bw.WriteBits(h.Code, h.Len);
            return;
        }

        uint abs = (uint)(val < 0 ? -val : val);
        int cat = BitOperations.Log2(abs) + 1;
        var ht = table[symbolPrefix | cat];
        int bitsVal = val > 0 ? val : val + ((1 << cat) - 1);
        bw.WriteBits(((uint)ht.Code << cat) | (uint)bitsVal, ht.Len + cat);
    }

    private static void WriteU16BE(Stream s, ushort val)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, val);
        s.Write(b);
    }

    private static void WriteDqt(Stream s, byte id, ReadOnlySpan<byte> qt)
    {
        s.Write([0xFF, 0xDB, 0x00, 67, id]);
        s.Write(qt);
    }

    private static void WriteDht(Stream s, byte tcTh, byte[] lengths, byte[] values)
    {
        ushort segLen = (ushort)(2 + 1 + 16 + values.Length);
        s.Write([0xFF, 0xC4]);
        WriteU16BE(s, segLen);
        s.WriteByte(tcTh);
        s.Write(lengths);
        s.Write(values);
    }

    private ref struct BitWriter(Stream stream)
    {
        private readonly Stream _stream = stream;
        private readonly byte[] _chunk = ArrayPool<byte>.Shared.Rent(4096);
        private int _chunkPos = 0;
        private ulong _buf = 0;
        private int _bits = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBits(uint value, int count)
        {
            _buf = (_buf << count) | (value & ((1UL << count) - 1UL));
            _bits += count;
            if (_bits >= 32)
            {
                _bits -= 32;
                uint w = (uint)(_buf >> _bits);
                if (((~w - 0x01010101u) & w & 0x80808080u) == 0 && _chunkPos + 4 <= _chunk.Length)
                {
                    Unsafe.WriteUnaligned(
                        ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_chunk), _chunkPos),
                        BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(w) : w);
                    _chunkPos += 4;
                    return;
                }
                FlushWordSlow(w);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FlushWordSlow(uint w)
        {
            byte b0 = (byte)(w >> 24);
            EmitByte(b0);
            if (b0 == 0xFF) EmitByte(0x00);
            byte b1 = (byte)(w >> 16);
            EmitByte(b1);
            if (b1 == 0xFF) EmitByte(0x00);
            byte b2 = (byte)(w >> 8);
            EmitByte(b2);
            if (b2 == 0xFF) EmitByte(0x00);
            byte b3 = (byte)w;
            EmitByte(b3);
            if (b3 == 0xFF) EmitByte(0x00);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EmitByte(byte b)
        {
            if (_chunkPos >= _chunk.Length)
            {
                _stream.Write(_chunk, 0, _chunkPos);
                _chunkPos = 0;
            }
            _chunk[_chunkPos++] = b;
        }

        public void Flush()
        {
            while (_bits >= 8)
            {
                _bits -= 8;
                byte b = (byte)(_buf >> _bits);
                EmitByte(b);
                if (b == 0xFF) EmitByte(0x00);
            }
            if (_bits > 0)
            {
                int pad = 8 - _bits;
                byte b = (byte)((_buf << pad) | ((1UL << pad) - 1UL));
                EmitByte(b);
                if (b == 0xFF) EmitByte(0x00);
                _bits = 0;
            }
            if (_chunkPos > 0)
            {
                _stream.Write(_chunk, 0, _chunkPos);
                _chunkPos = 0;
            }
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_chunk);
        }
    }
}
