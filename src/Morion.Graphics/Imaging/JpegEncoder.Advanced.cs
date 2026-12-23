using System.Buffers;
using System.Numerics;

namespace Morion.Graphics.Imaging;

/// <summary>JPEG 進階編碼選項（支援 4:4:4 / 4:2:2 / 4:2:0 / 灰階、漸進式 SOF2、雙遍最佳化 Huffman、Restart Interval）。</summary>
public readonly record struct JpegEncodeOptions(
    int Quality = 90,
    JpegSubsampling Subsampling = JpegSubsampling.Yuv444,
    bool Progressive = false,
    bool OptimizeHuffman = false,
    int RestartInterval = 0);

public static partial class JpegEncoder
{
    private readonly struct HuffEncodeTable(byte[] lengths, byte[] values, (ushort Code, byte Len)[] codes)
    {
        public readonly byte[] Lengths = lengths;
        public readonly byte[] Values = values;
        public readonly (ushort Code, byte Len)[] Codes = codes;
    }

    private sealed class CompBuffer(byte id, int h, int v, byte qtId, int blocksW, int blocksH)
    {
        public readonly byte Id = id;
        public readonly int H = h;
        public readonly int V = v;
        public readonly byte QtId = qtId;
        public readonly int BlocksW = blocksW;
        public readonly int BlocksH = blocksH;
        public readonly short[] Coeffs = new short[blocksW * blocksH * 64];
        public byte DcTableId;
        public byte AcTableId;
        public int DcPred;
    }

    /// <summary>使用進階選項編碼 RGBA8 影像為 JPEG 位元組陣列。</summary>
    public static byte[] Encode(byte[] rgbaBytes, int width, int height, in JpegEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(rgbaBytes);
        return Encode(rgbaBytes.AsSpan(), width, height, in options);
    }

    /// <summary>使用進階選項編碼 RGBA8 影像為 JPEG 位元組陣列。</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgbaBytes, int width, int height, in JpegEncodeOptions options)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = checked(width * height * 4);
        if (rgbaBytes.Length < need) throw new ArgumentException("RGBA buffer too small.", nameof(rgbaBytes));

        using var ms = new PooledWriteStream(Math.Max(1024, (width * height) / 2));
        EncodeToStreamCore(rgbaBytes[..need], width, height, ms, in options);
        return ms.ToArray();
    }

    /// <summary>使用進階選項將 RGBA8 影像編碼寫入 <see cref="IBufferWriter{T}"/>。</summary>
    public static void Encode(ReadOnlySpan<byte> rgbaBytes, int width, int height, IBufferWriter<byte> destination, in JpegEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] encoded = Encode(rgbaBytes, width, height, in options);
        Span<byte> dst = destination.GetSpan(encoded.Length);
        encoded.CopyTo(dst);
        destination.Advance(encoded.Length);
    }

    /// <summary>使用進階選項將 RGBA8 影像編碼寫入 <see cref="Stream"/>。</summary>
    public static void Encode(ReadOnlySpan<byte> rgbaBytes, int width, int height, Stream destination, in JpegEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = checked(width * height * 4);
        if (rgbaBytes.Length < need) throw new ArgumentException("RGBA buffer too small.", nameof(rgbaBytes));

        EncodeToStreamCore(rgbaBytes[..need], width, height, destination, in options);
    }

    private static void EncodeToStreamCore(ReadOnlySpan<byte> rgbaBytes, int width, int height, Stream ms, in JpegEncodeOptions options)
    {
        int q = Math.Clamp(options.Quality, 1, 100);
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

        bool isGray = options.Subsampling == JpegSubsampling.Grayscale;
        int maxH = options.Subsampling is JpegSubsampling.Yuv420 or JpegSubsampling.Yuv422 ? 2 : 1;
        int maxV = options.Subsampling == JpegSubsampling.Yuv420 ? 2 : 1;
        int mcuW = maxH * 8;
        int mcuH = maxV * 8;
        int mcuCols = (width + mcuW - 1) / mcuW;
        int mcuRows = (height + mcuH - 1) / mcuH;

        CompBuffer[] comps = BuildComponentBuffers(options.Subsampling, mcuCols, mcuRows);
        TransformAllComponents(rgbaBytes, width, height, options.Subsampling, mcuCols, mcuRows, comps, invLumaQt, invChromaQt);

        // SOI + APP0 (JFIF)
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);

        WriteDqt(ms, 0, lumaQt);
        if (!isGray) WriteDqt(ms, 1, chromaQt);

        // SOF0 (Baseline) or SOF2 (Progressive)
        byte sofMarker = options.Progressive ? (byte)0xC2 : (byte)0xC0;
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "JPEG dimensions must be in 1..65535.");
        ushort sofLen = (ushort)(8 + (comps.Length * 3));
        ms.Write([0xFF, sofMarker]);
        WriteU16BE(ms, sofLen);
        ms.WriteByte(8);
        WriteU16BE(ms, (ushort)height);
        WriteU16BE(ms, (ushort)width);
        ms.WriteByte((byte)comps.Length);
        foreach (CompBuffer c in comps)
        {
            ms.Write([c.Id, (byte)((c.H << 4) | c.V), c.QtId]);
        }

        int restartInterval = Math.Max(0, Math.Min(options.RestartInterval, ushort.MaxValue));
        if (restartInterval > 0)
        {
            ms.Write([0xFF, 0xDD, 0x00, 0x04]);
            WriteU16BE(ms, (ushort)restartInterval);
        }

        if (!options.Progressive)
        {
            EncodeBaselineScans(ms, comps, mcuCols, mcuRows, isGray, options.OptimizeHuffman, restartInterval);
        }
        else
        {
            EncodeProgressiveScans(ms, comps, width, height, maxH, maxV, mcuCols, mcuRows, isGray, restartInterval);
        }

        ms.Write([0xFF, 0xD9]); // EOI
    }

    private static CompBuffer[] BuildComponentBuffers(JpegSubsampling sub, int mcuCols, int mcuRows) => sub switch
    {
        JpegSubsampling.Grayscale => [new CompBuffer(1, 1, 1, 0, mcuCols, mcuRows)],
        JpegSubsampling.Yuv420 =>
        [
            new CompBuffer(1, 2, 2, 0, mcuCols * 2, mcuRows * 2),
            new CompBuffer(2, 1, 1, 1, mcuCols, mcuRows),
            new CompBuffer(3, 1, 1, 1, mcuCols, mcuRows)
        ],
        JpegSubsampling.Yuv422 =>
        [
            new CompBuffer(1, 2, 1, 0, mcuCols * 2, mcuRows),
            new CompBuffer(2, 1, 1, 1, mcuCols, mcuRows),
            new CompBuffer(3, 1, 1, 1, mcuCols, mcuRows)
        ],
        _ =>
        [
            new CompBuffer(1, 1, 1, 0, mcuCols, mcuRows),
            new CompBuffer(2, 1, 1, 1, mcuCols, mcuRows),
            new CompBuffer(3, 1, 1, 1, mcuCols, mcuRows)
        ]
    };

    private static void TransformAllComponents(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        JpegSubsampling sub,
        int mcuCols,
        int mcuRows,
        CompBuffer[] comps,
        ReadOnlySpan<float> invLumaQt,
        ReadOnlySpan<float> invChromaQt)
    {
        Span<float> blockY = stackalloc float[64];
        Span<float> blockCb = stackalloc float[64];
        Span<float> blockCr = stackalloc float[64];
        Span<float> dct = stackalloc float[64];

        int maxH = sub is JpegSubsampling.Yuv420 or JpegSubsampling.Yuv422 ? 2 : 1;
        int maxV = sub == JpegSubsampling.Yuv420 ? 2 : 1;
        int mcuW = maxH * 8;
        int mcuH = maxV * 8;

        for (int my = 0; my < mcuRows; my++)
        {
            int by = my * mcuH;
            for (int mx = 0; mx < mcuCols; mx++)
            {
                int bx = mx * mcuW;

                if (sub == JpegSubsampling.Grayscale)
                {
                    FillLumaBlock(rgba, width, height, bx, by, blockY);
                    int bo = ((my * comps[0].BlocksW) + mx) * 64;
                    ForwardAndQuantize(blockY, dct, invLumaQt, comps[0].Coeffs.AsSpan(bo, 64));
                }
                else if (sub == JpegSubsampling.Yuv444)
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
                            float r8 = rgba[o], g8 = rgba[o + 1], b8 = rgba[o + 2];
                            blockY[bi + c] = (0.299f * r8) + (0.587f * g8) + (0.114f * b8) - 128f;
                            blockCb[bi + c] = (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                            blockCr[bi + c] = (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
                        }
                    }
                    int bo = ((my * comps[0].BlocksW) + mx) * 64;
                    ForwardAndQuantize(blockY, dct, invLumaQt, comps[0].Coeffs.AsSpan(bo, 64));
                    ForwardAndQuantize(blockCb, dct, invChromaQt, comps[1].Coeffs.AsSpan(bo, 64));
                    ForwardAndQuantize(blockCr, dct, invChromaQt, comps[2].Coeffs.AsSpan(bo, 64));
                }
                else
                {
                    for (int sv = 0; sv < maxV; sv++)
                    {
                        for (int sh = 0; sh < maxH; sh++)
                        {
                            FillLumaBlock(rgba, width, height, bx + (sh * 8), by + (sv * 8), blockY);
                            int ybx = (mx * maxH) + sh;
                            int yby = (my * maxV) + sv;
                            int bo = ((yby * comps[0].BlocksW) + ybx) * 64;
                            ForwardAndQuantize(blockY, dct, invLumaQt, comps[0].Coeffs.AsSpan(bo, 64));
                        }
                    }

                    float norm = 1f / (maxH * maxV);
                    for (int r = 0; r < 8; r++)
                    {
                        for (int c = 0; c < 8; c++)
                        {
                            float cbSum = 0f, crSum = 0f;
                            for (int dy = 0; dy < maxV; dy++)
                            {
                                int py = Math.Min(by + (r * maxV) + dy, height - 1);
                                int rowOff = py * width * 4;
                                for (int dx = 0; dx < maxH; dx++)
                                {
                                    int px = Math.Min(bx + (c * maxH) + dx, width - 1);
                                    int o = rowOff + (px * 4);
                                    float r8 = rgba[o], g8 = rgba[o + 1], b8 = rgba[o + 2];
                                    cbSum += (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                                    crSum += (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
                                }
                            }
                            blockCb[(r * 8) + c] = cbSum * norm;
                            blockCr[(r * 8) + c] = crSum * norm;
                        }
                    }
                    int cbo = ((my * comps[1].BlocksW) + mx) * 64;
                    ForwardAndQuantize(blockCb, dct, invChromaQt, comps[1].Coeffs.AsSpan(cbo, 64));
                    ForwardAndQuantize(blockCr, dct, invChromaQt, comps[2].Coeffs.AsSpan(cbo, 64));
                }
            }
        }
    }

    private static void FillLumaBlock(ReadOnlySpan<byte> rgba, int width, int height, int bx, int by, Span<float> blockY)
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
                blockY[bi + c] = (0.299f * rgba[o]) + (0.587f * rgba[o + 1]) + (0.114f * rgba[o + 2]) - 128f;
            }
        }
    }

    private static void EncodeBaselineScans(
        Stream ms, CompBuffer[] comps, int mcuCols, int mcuRows, bool isGray, bool optimizeHuffman, int restartInterval)
    {
        for (int i = 0; i < comps.Length; i++)
        {
            comps[i].DcTableId = i == 0 ? (byte)0 : (byte)1;
            comps[i].AcTableId = i == 0 ? (byte)0 : (byte)1;
        }

        (ushort Code, byte Len)[] dcLuma, acLuma, dcChroma, acChroma;
        if (optimizeHuffman)
        {
            long[] dcLumaFreq = new long[257];
            long[] acLumaFreq = new long[257];
            long[] dcChromaFreq = new long[257];
            long[] acChromaFreq = new long[257];

            CountBaselineFrequencies(comps, mcuCols, mcuRows, restartInterval, dcLumaFreq, acLumaFreq, dcChromaFreq, acChromaFreq);
            HuffEncodeTable dcLT = BuildOptimalHuffman(dcLumaFreq);
            HuffEncodeTable acLT = BuildOptimalHuffman(acLumaFreq);
            WriteDht(ms, 0x00, dcLT.Lengths, dcLT.Values);
            WriteDht(ms, 0x10, acLT.Lengths, acLT.Values);
            dcLuma = dcLT.Codes;
            acLuma = acLT.Codes;

            if (!isGray)
            {
                HuffEncodeTable dcCT = BuildOptimalHuffman(dcChromaFreq);
                HuffEncodeTable acCT = BuildOptimalHuffman(acChromaFreq);
                WriteDht(ms, 0x01, dcCT.Lengths, dcCT.Values);
                WriteDht(ms, 0x11, acCT.Lengths, acCT.Values);
                dcChroma = dcCT.Codes;
                acChroma = acCT.Codes;
            }
            else
            {
                dcChroma = dcLuma;
                acChroma = acLuma;
            }
        }
        else
        {
            WriteDht(ms, 0x00, DcLumaLen, DcLumaVal);
            WriteDht(ms, 0x10, AcLumaLen, AcLumaVal);
            dcLuma = DcLumaEnc;
            acLuma = AcLumaEnc;
            if (!isGray)
            {
                WriteDht(ms, 0x01, DcChromaLen, DcChromaVal);
                WriteDht(ms, 0x11, AcChromaLen, AcChromaVal);
                dcChroma = DcChromaEnc;
                acChroma = AcChromaEnc;
            }
            else
            {
                dcChroma = dcLuma;
                acChroma = acLuma;
            }
        }

        WriteSos(ms, comps, 0, 63, 0, 0);

        foreach (CompBuffer c in comps) c.DcPred = 0;
        var bw = new BitWriter(ms);
        try
        {
            int totalMcu = mcuCols * mcuRows;
            int mcuIndex = 0;
            int rstNum = 0;
            for (int my = 0; my < mcuRows; my++)
            {
                for (int mx = 0; mx < mcuCols; mx++)
                {
                    foreach (CompBuffer c in comps)
                    {
                        var dcTbl = c.DcTableId == 0 ? dcLuma : dcChroma;
                        var acTbl = c.AcTableId == 0 ? acLuma : acChroma;
                        for (int bv = 0; bv < c.V; bv++)
                        {
                            for (int bh = 0; bh < c.H; bh++)
                            {
                                int bx = (mx * c.H) + bh;
                                int by = (my * c.V) + bv;
                                int bo = ((by * c.BlocksW) + bx) * 64;
                                c.DcPred = WriteQuantizedBlock(ref bw, c.Coeffs.AsSpan(bo, 64), c.DcPred, dcTbl, acTbl);
                            }
                        }
                    }

                    mcuIndex++;
                    if (restartInterval > 0 && (mcuIndex % restartInterval == 0) && mcuIndex < totalMcu)
                    {
                        bw.Flush();
                        ms.Write([0xFF, (byte)(0xD0 + (rstNum & 7))]);
                        rstNum++;
                        foreach (CompBuffer c in comps) c.DcPred = 0;
                    }
                }
            }
            bw.Flush();
        }
        finally
        {
            bw.Dispose();
        }
    }

    private static void CountBaselineFrequencies(
        CompBuffer[] comps, int mcuCols, int mcuRows, int restartInterval,
        long[] dcLumaFreq, long[] acLumaFreq, long[] dcChromaFreq, long[] acChromaFreq)
    {
        foreach (CompBuffer c in comps) c.DcPred = 0;
        int totalMcu = mcuCols * mcuRows;
        int mcuIndex = 0;
        for (int my = 0; my < mcuRows; my++)
        {
            for (int mx = 0; mx < mcuCols; mx++)
            {
                foreach (CompBuffer c in comps)
                {
                    long[] dcFreq = c.DcTableId == 0 ? dcLumaFreq : dcChromaFreq;
                    long[] acFreq = c.AcTableId == 0 ? acLumaFreq : acChromaFreq;
                    for (int bv = 0; bv < c.V; bv++)
                    {
                        for (int bh = 0; bh < c.H; bh++)
                        {
                            int bo = ((((my * c.V) + bv) * c.BlocksW) + (mx * c.H) + bh) * 64;
                            ReadOnlySpan<short> zz = c.Coeffs.AsSpan(bo, 64);
                            int diff = zz[0] - c.DcPred;
                            c.DcPred = zz[0];
                            dcFreq[diff == 0 ? 0 : BitOperations.Log2((uint)(diff < 0 ? -diff : diff)) + 1]++;

                            int lastNz = 0;
                            for (int k = 63; k >= 1; k--)
                            {
                                if (zz[k] != 0) { lastNz = k; break; }
                            }
                            int zr = 0;
                            for (int k = 1; k <= lastNz; k++)
                            {
                                int v = zz[k];
                                if (v == 0)
                                {
                                    zr++;
                                    if (zr == 16) { acFreq[0xF0]++; zr = 0; }
                                }
                                else
                                {
                                    int cat = BitOperations.Log2((uint)(v < 0 ? -v : v)) + 1;
                                    acFreq[(zr << 4) | cat]++;
                                    zr = 0;
                                }
                            }
                            if (lastNz < 63) acFreq[0x00]++;
                        }
                    }
                }
                mcuIndex++;
                if (restartInterval > 0 && (mcuIndex % restartInterval == 0) && mcuIndex < totalMcu)
                {
                    foreach (CompBuffer c in comps) c.DcPred = 0;
                }
            }
        }
    }

    private static HuffEncodeTable BuildOptimalHuffman(long[] freq)
    {
        // Reserve all-1s codeword via pseudo-symbol 256 (ITU-T T.81 Annex K.2)
        long[] f = new long[257];
        Array.Copy(freq, f, 256);
        f[256] = 1;

        int realCount = 0;
        for (int i = 0; i < 256; i++)
        {
            if (f[i] > 0) realCount++;
        }

        if (realCount == 0)
        {
            byte[] emptyLen = new byte[16];
            emptyLen[0] = 1;
            byte[] emptyVal = [0];
            return new HuffEncodeTable(emptyLen, emptyVal, BuildEncodeTable(emptyLen, emptyVal));
        }

        int[] codeSize = new int[257];
        int[] others = new int[257];
        Array.Fill(others, -1);

        while (true)
        {
            int c1 = -1, c2 = -1;
            long v1 = long.MaxValue, v2 = long.MaxValue;
            for (int i = 0; i <= 256; i++)
            {
                if (f[i] != 0 && f[i] <= v1)
                {
                    v2 = v1; c2 = c1;
                    v1 = f[i]; c1 = i;
                }
                else if (f[i] != 0 && f[i] <= v2)
                {
                    v2 = f[i]; c2 = i;
                }
            }
            if (c2 < 0) break;

            f[c1] += f[c2];
            f[c2] = 0;

            codeSize[c1]++;
            while (others[c1] >= 0) { c1 = others[c1]; codeSize[c1]++; }
            others[c1] = c2;
            codeSize[c2]++;
            while (others[c2] >= 0) { c2 = others[c2]; codeSize[c2]++; }
        }

        int maxCodeLen = 0;
        for (int i = 0; i <= 256; i++)
            if (codeSize[i] > maxCodeLen) maxCodeLen = codeSize[i];

        int[] bits = new int[Math.Max(33, maxCodeLen + 1)];
        for (int i = 0; i <= 256; i++)
        {
            if (codeSize[i] != 0)
            {
                bits[codeSize[i]]++;
            }
        }

        for (int i = bits.Length - 1; i > 16; i--)
        {
            while (bits[i] > 0)
            {
                int j = i - 2;
                while (j >= 0 && bits[j] == 0) j--;
                if (j < 0) break;
                bits[i] -= 2;
                bits[i - 1] += 1;
                bits[j + 1] += 2;
                bits[j] -= 1;
            }
        }

        int maxBit = 16;
        while (maxBit > 0 && bits[maxBit] == 0) maxBit--;
        if (maxBit > 0) bits[maxBit]--; // discard pseudo-symbol 256

        byte[] lengths = new byte[16];
        for (int i = 1; i <= 16; i++) lengths[i - 1] = (byte)bits[i];

        // Sort real symbols strictly by codeSize (tie-break by symbol value) so values.Length always matches sum(lengths).
        int totalSymbols = 0;
        for (int i = 0; i < 16; i++) totalSymbols += lengths[i];
        byte[] values = new byte[Math.Min(realCount, totalSymbols)];
        int p = 0;
        for (int len = 1; len <= maxCodeLen && p < values.Length; len++)
        {
            for (int sym = 0; sym < 256 && p < values.Length; sym++)
            {
                if (codeSize[sym] == len) values[p++] = (byte)sym;
            }
        }

        return new HuffEncodeTable(lengths, values, BuildEncodeTable(lengths, values));
    }

    private static void WriteSos(Stream ms, CompBuffer[] scanComps, int ss, int se, int ah, int al)
    {
        ushort segLen = (ushort)(6 + (scanComps.Length * 2));
        ms.Write([0xFF, 0xDA]);
        WriteU16BE(ms, segLen);
        ms.WriteByte((byte)scanComps.Length);
        foreach (CompBuffer c in scanComps)
        {
            ms.Write([c.Id, (byte)((c.DcTableId << 4) | c.AcTableId)]);
        }
        ms.Write([(byte)ss, (byte)se, (byte)((ah << 4) | al)]);
    }
}
