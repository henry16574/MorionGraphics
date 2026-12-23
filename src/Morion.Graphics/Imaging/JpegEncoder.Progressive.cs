using System.Numerics;

namespace Morion.Graphics.Imaging;

public static partial class JpegEncoder
{
    private static void EncodeProgressiveScans(
        Stream ms, CompBuffer[] comps, int width, int height, int maxH, int maxV, int mcuCols, int mcuRows, bool isGray, int restartInterval)
    {
        if (isGray)
        {
            EmitDcFirstScan(ms, [comps[0]], mcuCols, mcuRows, 1, restartInterval);
            EmitAcFirstScan(ms, comps[0], width, height, maxH, maxV, 1, 5, 2, restartInterval);
            EmitAcFirstScan(ms, comps[0], width, height, maxH, maxV, 6, 63, 2, restartInterval);
            EmitAcRefineScan(ms, comps[0], width, height, maxH, maxV, 1, 63, 2, 1, restartInterval);
            EmitDcRefineScan(ms, [comps[0]], mcuCols, mcuRows, 0, restartInterval);
            EmitAcRefineScan(ms, comps[0], width, height, maxH, maxV, 1, 63, 1, 0, restartInterval);
        }
        else
        {
            EmitDcFirstScan(ms, comps, mcuCols, mcuRows, 1, restartInterval);
            EmitAcFirstScan(ms, comps[0], width, height, maxH, maxV, 1, 5, 2, restartInterval);
            EmitAcFirstScan(ms, comps[2], width, height, maxH, maxV, 1, 63, 1, restartInterval);
            EmitAcFirstScan(ms, comps[1], width, height, maxH, maxV, 1, 63, 1, restartInterval);
            EmitAcFirstScan(ms, comps[0], width, height, maxH, maxV, 6, 63, 2, restartInterval);
            EmitAcRefineScan(ms, comps[0], width, height, maxH, maxV, 1, 63, 2, 1, restartInterval);
            EmitDcRefineScan(ms, comps, mcuCols, mcuRows, 0, restartInterval);
            EmitAcRefineScan(ms, comps[2], width, height, maxH, maxV, 1, 63, 1, 0, restartInterval);
            EmitAcRefineScan(ms, comps[1], width, height, maxH, maxV, 1, 63, 1, 0, restartInterval);
            EmitAcRefineScan(ms, comps[0], width, height, maxH, maxV, 1, 63, 1, 0, restartInterval);
        }
    }

    private static void EmitDcFirstScan(Stream ms, CompBuffer[] scanComps, int mcuCols, int mcuRows, int al, int restartInterval)
    {
        for (int i = 0; i < scanComps.Length; i++) scanComps[i].DcTableId = i == 0 ? (byte)0 : (byte)1;

        long[] lumaFreq = new long[257];
        long[] chromaFreq = new long[257];
        foreach (CompBuffer c in scanComps) c.DcPred = 0;
        int totalMcu = mcuCols * mcuRows;
        int mcuIdx = 0;
        for (int my = 0; my < mcuRows; my++)
        {
            for (int mx = 0; mx < mcuCols; mx++)
            {
                foreach (CompBuffer c in scanComps)
                {
                    long[] freq = c.DcTableId == 0 ? lumaFreq : chromaFreq;
                    for (int bv = 0; bv < c.V; bv++)
                    {
                        for (int bh = 0; bh < c.H; bh++)
                        {
                            int bo = ((((my * c.V) + bv) * c.BlocksW) + (mx * c.H) + bh) * 64;
                            int val = c.Coeffs[bo] >> al;
                            int diff = val - c.DcPred;
                            c.DcPred = val;
                            freq[diff == 0 ? 0 : BitOperations.Log2((uint)(diff < 0 ? -diff : diff)) + 1]++;
                        }
                    }
                }
                mcuIdx++;
                if (restartInterval > 0 && (mcuIdx % restartInterval == 0) && mcuIdx < totalMcu)
                {
                    foreach (CompBuffer c in scanComps) c.DcPred = 0;
                }
            }
        }

        HuffEncodeTable lt = BuildOptimalHuffman(lumaFreq);
        WriteDht(ms, 0x00, lt.Lengths, lt.Values);
        HuffEncodeTable ct = scanComps.Length > 1 ? BuildOptimalHuffman(chromaFreq) : lt;
        if (scanComps.Length > 1) WriteDht(ms, 0x01, ct.Lengths, ct.Values);

        WriteSos(ms, scanComps, 0, 0, 0, al);
        foreach (CompBuffer c in scanComps) c.DcPred = 0;
        var bw = new BitWriter(ms);
        try
        {
            mcuIdx = 0;
            int rstNum = 0;
            for (int my = 0; my < mcuRows; my++)
            {
                for (int mx = 0; mx < mcuCols; mx++)
                {
                    foreach (CompBuffer c in scanComps)
                    {
                        var tbl = c.DcTableId == 0 ? lt.Codes : ct.Codes;
                        for (int bv = 0; bv < c.V; bv++)
                        {
                            for (int bh = 0; bh < c.H; bh++)
                            {
                                int bo = ((((my * c.V) + bv) * c.BlocksW) + (mx * c.H) + bh) * 64;
                                int val = c.Coeffs[bo] >> al;
                                WriteSignedValue(ref bw, val - c.DcPred, tbl, 0);
                                c.DcPred = val;
                            }
                        }
                    }
                    mcuIdx++;
                    if (restartInterval > 0 && (mcuIdx % restartInterval == 0) && mcuIdx < totalMcu)
                    {
                        bw.Flush();
                        ms.Write([0xFF, (byte)(0xD0 + (rstNum & 7))]);
                        rstNum++;
                        foreach (CompBuffer c in scanComps) c.DcPred = 0;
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

    private static void EmitDcRefineScan(Stream ms, CompBuffer[] scanComps, int mcuCols, int mcuRows, int al, int restartInterval)
    {
        WriteSos(ms, scanComps, 0, 0, al + 1, al);
        var bw = new BitWriter(ms);
        try
        {
            int totalMcu = mcuCols * mcuRows;
            int mcuIdx = 0;
            int rstNum = 0;
            for (int my = 0; my < mcuRows; my++)
            {
                for (int mx = 0; mx < mcuCols; mx++)
                {
                    foreach (CompBuffer c in scanComps)
                    {
                        for (int bv = 0; bv < c.V; bv++)
                        {
                            for (int bh = 0; bh < c.H; bh++)
                            {
                                int bo = ((((my * c.V) + bv) * c.BlocksW) + (mx * c.H) + bh) * 64;
                                bw.WriteBits((uint)((c.Coeffs[bo] >> al) & 1), 1);
                            }
                        }
                    }
                    mcuIdx++;
                    if (restartInterval > 0 && (mcuIdx % restartInterval == 0) && mcuIdx < totalMcu)
                    {
                        bw.Flush();
                        ms.Write([0xFF, (byte)(0xD0 + (rstNum & 7))]);
                        rstNum++;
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

    private static void EmitAcFirstScan(
        Stream ms, CompBuffer c, int width, int height, int maxH, int maxV, int ss, int se, int al, int restartInterval)
    {
        c.AcTableId = 0;
        int blocksX = Math.Clamp((int)Math.Ceiling((double)width * c.H / (maxH * 8)), 1, c.BlocksW);
        int blocksY = Math.Clamp((int)Math.Ceiling((double)height * c.V / (maxV * 8)), 1, c.BlocksH);
        int totalBlocks = blocksX * blocksY;

        long[] freq = new long[257];
        RunAcFirstPass(c, blocksX, blocksY, ss, se, al, restartInterval, totalBlocks, freq, null, ms, false);
        HuffEncodeTable ht = BuildOptimalHuffman(freq);
        WriteDht(ms, 0x10, ht.Lengths, ht.Values);
        WriteSos(ms, [c], ss, se, 0, al);
        RunAcFirstPass(c, blocksX, blocksY, ss, se, al, restartInterval, totalBlocks, freq, ht.Codes, ms, true);
    }

    private static void RunAcFirstPass(
        CompBuffer c, int blocksX, int blocksY, int ss, int se, int al, int restartInterval, int totalBlocks,
        long[] freq, (ushort Code, byte Len)[]? table, Stream ms, bool emit)
    {
        int eobRun = 0;
        int blockIdx = 0;
        int rstNum = 0;
        var bw = emit ? new BitWriter(ms) : default;
        try
        {
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int bo = ((by * c.BlocksW) + bx) * 64;
                    ReadOnlySpan<short> zz = c.Coeffs.AsSpan(bo, 64);

                    int zeroRun = 0;
                    bool anyNonZero = false;
                    for (int k = ss; k <= se; k++)
                    {
                        int v = zz[k];
                        int temp = v < 0 ? (-v) >> al : v >> al;
                        if (temp == 0)
                        {
                            zeroRun++;
                        }
                        else
                        {
                            if (eobRun > 0)
                            {
                                EmitEobRun(ref eobRun, freq, table, ref bw, emit);
                            }
                            while (zeroRun >= 16)
                            {
                                if (emit) bw.WriteBits(table![0xF0].Code, table[0xF0].Len);
                                else freq[0xF0]++;
                                zeroRun -= 16;
                            }
                            int signed = v < 0 ? -temp : temp;
                            int cat = BitOperations.Log2((uint)temp) + 1;
                            int sym = (zeroRun << 4) | cat;
                            if (emit)
                            {
                                var h = table![sym];
                                bw.WriteBits(h.Code, h.Len);
                                int bitsVal = signed > 0 ? signed : signed + ((1 << cat) - 1);
                                bw.WriteBits((uint)bitsVal, cat);
                            }
                            else
                            {
                                freq[sym]++;
                            }
                            zeroRun = 0;
                            anyNonZero = true;
                        }
                    }

                    if (!anyNonZero || zeroRun > 0)
                    {
                        eobRun++;
                        if (eobRun == 0x7FFF)
                        {
                            EmitEobRun(ref eobRun, freq, table, ref bw, emit);
                        }
                    }

                    blockIdx++;
                    if (restartInterval > 0 && (blockIdx % restartInterval == 0) && blockIdx < totalBlocks)
                    {
                        if (eobRun > 0) EmitEobRun(ref eobRun, freq, table, ref bw, emit);
                        if (emit)
                        {
                            bw.Flush();
                            ms.Write([0xFF, (byte)(0xD0 + (rstNum & 7))]);
                            rstNum++;
                        }
                    }
                }
            }
            if (eobRun > 0) EmitEobRun(ref eobRun, freq, table, ref bw, emit);
            if (emit) bw.Flush();
        }
        finally
        {
            if (emit) bw.Dispose();
        }
    }

    private static void EmitEobRun(ref int eobRun, long[] freq, (ushort Code, byte Len)[]? table, ref BitWriter bw, bool emit)
    {
        int r = BitOperations.Log2((uint)eobRun);
        int sym = r << 4;
        if (emit)
        {
            var h = table![sym];
            bw.WriteBits(h.Code, h.Len);
            if (r > 0) bw.WriteBits((uint)(eobRun - (1 << r)), r);
        }
        else
        {
            freq[sym]++;
        }
        eobRun = 0;
    }

    private static void EmitAcRefineScan(
        Stream ms, CompBuffer c, int width, int height, int maxH, int maxV, int ss, int se, int ah, int al, int restartInterval)
    {
        c.AcTableId = 0;
        int blocksX = Math.Clamp((int)Math.Ceiling((double)width * c.H / (maxH * 8)), 1, c.BlocksW);
        int blocksY = Math.Clamp((int)Math.Ceiling((double)height * c.V / (maxV * 8)), 1, c.BlocksH);
        int totalBlocks = blocksX * blocksY;

        long[] freq = new long[257];
        RunAcRefinePass(c, blocksX, blocksY, ss, se, ah, al, restartInterval, totalBlocks, freq, null, ms, false);
        HuffEncodeTable ht = BuildOptimalHuffman(freq);
        WriteDht(ms, 0x10, ht.Lengths, ht.Values);
        WriteSos(ms, [c], ss, se, ah, al);
        RunAcRefinePass(c, blocksX, blocksY, ss, se, ah, al, restartInterval, totalBlocks, freq, ht.Codes, ms, true);
    }

    private static void RunAcRefinePass(
        CompBuffer c, int blocksX, int blocksY, int ss, int se, int ah, int al, int restartInterval, int totalBlocks,
        long[] freq, (ushort Code, byte Len)[]? table, Stream ms, bool emit)
    {
        var corrBuf = new List<byte>(1024);
        int eobRun = 0;
        int blockIdx = 0;
        int rstNum = 0;
        var bw = emit ? new BitWriter(ms) : default;
        var blockCorr = new List<byte>(64);

        try
        {
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int bo = ((by * c.BlocksW) + bx) * 64;
                    ReadOnlySpan<short> zz = c.Coeffs.AsSpan(bo, 64);

                    int zeroRun = 0;
                    blockCorr.Clear();

                    for (int k = ss; k <= se; k++)
                    {
                        int v = zz[k];
                        int abs = v < 0 ? -v : v;
                        int prev = abs >> ah;
                        int bit = (abs >> al) & 1;

                        if (prev != 0)
                        {
                            blockCorr.Add((byte)bit);
                        }
                        else if (bit != 0)
                        {
                            if (eobRun > 0)
                            {
                                FlushAcRefineEob(ref eobRun, corrBuf, freq, table, ref bw, emit);
                            }
                            int sym = (zeroRun << 4) | 1;
                            if (emit)
                            {
                                var h = table![sym];
                                bw.WriteBits(h.Code, h.Len);
                                bw.WriteBits(v > 0 ? 1u : 0u, 1);
                                for (int i = 0; i < blockCorr.Count; i++) bw.WriteBits(blockCorr[i], 1);
                            }
                            else
                            {
                                freq[sym]++;
                            }
                            blockCorr.Clear();
                            zeroRun = 0;
                        }
                        else
                        {
                            zeroRun++;
                            if (zeroRun == 16)
                            {
                                bool moreNew = false;
                                for (int k2 = k + 1; k2 <= se; k2++)
                                {
                                    int v2 = zz[k2];
                                    int abs2 = v2 < 0 ? -v2 : v2;
                                    if ((abs2 >> ah) == 0 && ((abs2 >> al) & 1) != 0) { moreNew = true; break; }
                                }
                                if (moreNew)
                                {
                                    if (eobRun > 0) FlushAcRefineEob(ref eobRun, corrBuf, freq, table, ref bw, emit);
                                    if (emit)
                                    {
                                        bw.WriteBits(table![0xF0].Code, table[0xF0].Len);
                                        for (int i = 0; i < blockCorr.Count; i++) bw.WriteBits(blockCorr[i], 1);
                                    }
                                    else
                                    {
                                        freq[0xF0]++;
                                    }
                                    blockCorr.Clear();
                                    zeroRun = 0;
                                }
                            }
                        }
                    }

                    if (blockCorr.Count > 0 || zeroRun > 0)
                    {
                        for (int i = 0; i < blockCorr.Count; i++) corrBuf.Add(blockCorr[i]);
                        blockCorr.Clear();
                        eobRun++;
                        if (eobRun == 0x7FFF)
                        {
                            FlushAcRefineEob(ref eobRun, corrBuf, freq, table, ref bw, emit);
                        }
                    }

                    blockIdx++;
                    if (restartInterval > 0 && (blockIdx % restartInterval == 0) && blockIdx < totalBlocks)
                    {
                        if (eobRun > 0) FlushAcRefineEob(ref eobRun, corrBuf, freq, table, ref bw, emit);
                        if (emit)
                        {
                            bw.Flush();
                            ms.Write([0xFF, (byte)(0xD0 + (rstNum & 7))]);
                            rstNum++;
                        }
                    }
                }
            }

            if (eobRun > 0) FlushAcRefineEob(ref eobRun, corrBuf, freq, table, ref bw, emit);
            if (emit) bw.Flush();
        }
        finally
        {
            if (emit) bw.Dispose();
        }
    }

    private static void FlushAcRefineEob(
        ref int eobRun, List<byte> corrBuf, long[] freq, (ushort Code, byte Len)[]? table, ref BitWriter bw, bool emit)
    {
        int r = BitOperations.Log2((uint)eobRun);
        int sym = r << 4;
        if (emit)
        {
            var h = table![sym];
            bw.WriteBits(h.Code, h.Len);
            if (r > 0) bw.WriteBits((uint)(eobRun - (1 << r)), r);
            for (int i = 0; i < corrBuf.Count; i++) bw.WriteBits(corrBuf[i], 1);
        }
        else
        {
            freq[sym]++;
        }
        corrBuf.Clear();
        eobRun = 0;
    }
}
