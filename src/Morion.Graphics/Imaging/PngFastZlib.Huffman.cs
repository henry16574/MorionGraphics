using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

internal static partial class PngFastZlib
{
    private const int NumLitLenSyms = 286;
    private const int NumDistSyms = 30;
    private const int NumCodeLenSyms = 19;
    private const int MaxHuffmanBits = 15;
    private const int MaxCodeLenBits = 7;

    private static ReadOnlySpan<byte> BitRev8 =>
    [
        0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0, 0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0,
        0x08, 0x88, 0x48, 0xC8, 0x28, 0xA8, 0x68, 0xE8, 0x18, 0x98, 0x58, 0xD8, 0x38, 0xB8, 0x78, 0xF8,
        0x04, 0x84, 0x44, 0xC4, 0x24, 0xA4, 0x64, 0xE4, 0x14, 0x94, 0x54, 0xD4, 0x34, 0xB4, 0x74, 0xF4,
        0x0C, 0x8C, 0x4C, 0xCC, 0x2C, 0xAC, 0x6C, 0xEC, 0x1C, 0x9C, 0x5C, 0xDC, 0x3C, 0xBC, 0x7C, 0xFC,
        0x02, 0x82, 0x42, 0xC2, 0x22, 0xA2, 0x62, 0xE2, 0x12, 0x92, 0x52, 0xD2, 0x32, 0xB2, 0x72, 0xF2,
        0x0A, 0x8A, 0x4A, 0xCA, 0x2A, 0xAA, 0x6A, 0xEA, 0x1A, 0x9A, 0x5A, 0xDA, 0x3A, 0xBA, 0x7A, 0xFA,
        0x06, 0x86, 0x46, 0xC6, 0x26, 0xA6, 0x66, 0xE6, 0x16, 0x96, 0x56, 0xD6, 0x36, 0xB6, 0x76, 0xF6,
        0x0E, 0x8E, 0x4E, 0xCE, 0x2E, 0xAE, 0x6E, 0xEE, 0x1E, 0x9E, 0x5E, 0xDE, 0x3E, 0xBE, 0x7E, 0xFE,
        0x01, 0x81, 0x41, 0xC1, 0x21, 0xA1, 0x61, 0xE1, 0x11, 0x91, 0x51, 0xD1, 0x31, 0xB1, 0x71, 0xF1,
        0x09, 0x89, 0x49, 0xC9, 0x29, 0xA9, 0x69, 0xE9, 0x19, 0x99, 0x59, 0xD9, 0x39, 0xB9, 0x79, 0xF9,
        0x05, 0x85, 0x45, 0xC5, 0x25, 0xA5, 0x65, 0xE5, 0x15, 0x95, 0x55, 0xD5, 0x35, 0xB5, 0x75, 0xF5,
        0x0D, 0x8D, 0x4D, 0xCD, 0x2D, 0xAD, 0x6D, 0xED, 0x1D, 0x9D, 0x5D, 0xDD, 0x3D, 0xBD, 0x7D, 0xFD,
        0x03, 0x83, 0x43, 0xC3, 0x23, 0xA3, 0x63, 0xE3, 0x13, 0x93, 0x53, 0xD3, 0x33, 0xB3, 0x73, 0xF3,
        0x0B, 0x8B, 0x4B, 0xCB, 0x2B, 0xAB, 0x6B, 0xEB, 0x1B, 0x9B, 0x5B, 0xDB, 0x3B, 0xBB, 0x7B, 0xFB,
        0x07, 0x87, 0x47, 0xC7, 0x27, 0xA7, 0x67, 0xE7, 0x17, 0x97, 0x57, 0xD7, 0x37, 0xB7, 0x77, 0xF7,
        0x0F, 0x8F, 0x4F, 0xCF, 0x2F, 0xAF, 0x6F, 0xEF, 0x1F, 0x9F, 0x5F, 0xDF, 0x3F, 0xBF, 0x7F, 0xFF
    ];

    // Precomputed LZ77 match length (len - 3 => [0..255]) and distance lookup tables.
    private static readonly ushort[] LenToSym = BuildLenToSym();
    private static readonly byte[] LenToExtraBits = BuildLenToExtraBits();
    private static readonly byte[] LenToExtraVal = BuildLenToExtraVal();
    private static readonly byte[] DistCodeLow = BuildDistCodeLow();
    private static readonly byte[] DistCodeHigh = BuildDistCodeHigh();

    // Precomputed RFC 1951 Fixed Huffman tables (LSB-first bit-reversed codes).
    private static readonly byte[] FixedLitEncLengths = BuildFixedLitEncLengths();
    private static readonly uint[] FixedLitEncCodes = BuildFixedLitEncCodes();
    private static readonly uint[] FixedDistEncCodes = BuildFixedDistEncCodes();

    private static ushort[] BuildLenToSym()
    {
        var tbl = new ushort[256];
        ReadOnlySpan<ushort> bases = LengthBase;
        ReadOnlySpan<byte> extras = LengthExtra;
        for (int i = 0; i < 28; i++)
        {
            int start = bases[i];
            int count = 1 << extras[i];
            for (int k = 0; k < count; k++)
            {
                int len = start + k;
                if (len <= 257) tbl[len - 3] = (ushort)(257 + i);
            }
        }
        tbl[258 - 3] = 285;
        return tbl;
    }

    private static byte[] BuildLenToExtraBits()
    {
        var tbl = new byte[256];
        for (int i = 0; i < 256; i++)
            tbl[i] = LengthExtra[LenToSym[i] - 257];
        return tbl;
    }

    private static byte[] BuildLenToExtraVal()
    {
        var tbl = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int sym = LenToSym[i];
            tbl[i] = (byte)((i + 3) - LengthBase[sym - 257]);
        }
        return tbl;
    }

    private static byte[] BuildDistCodeLow()
    {
        var tbl = new byte[256];
        ReadOnlySpan<ushort> bases = DistBase;
        ReadOnlySpan<byte> extras = DistExtra;
        for (int d = 0; d < 16; d++)
        {
            int start = bases[d] - 1;
            int count = 1 << extras[d];
            for (int k = 0; k < count; k++)
                tbl[start + k] = (byte)d;
        }
        return tbl;
    }

    private static byte[] BuildDistCodeHigh()
    {
        var tbl = new byte[256];
        ReadOnlySpan<ushort> bases = DistBase;
        ReadOnlySpan<byte> extras = DistExtra;
        for (int d = 16; d < 30; d++)
        {
            int startSlot = (bases[d] - 1) >> 7;
            int slotCount = 1 << (extras[d] - 7);
            for (int k = 0; k < slotCount; k++)
                tbl[startSlot + k] = (byte)d;
        }
        return tbl;
    }

    private static byte[] BuildFixedLitEncLengths()
    {
        var lens = new byte[288];
        lens.AsSpan(0, 144).Fill(8);
        lens.AsSpan(144, 112).Fill(9);
        lens.AsSpan(256, 24).Fill(7);
        lens.AsSpan(280, 8).Fill(8);
        return lens;
    }

    private static uint[] BuildFixedLitEncCodes()
    {
        var codes = new uint[288];
        AssignCanonicalCodes(FixedLitEncLengths, 9, codes);
        return codes;
    }

    private static uint[] BuildFixedDistEncCodes()
    {
        var codes = new uint[32];
        for (int d = 0; d < 32; d++)
            codes[d] = ReverseCodeBits(d, 5);
        return codes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReverseCodeBits(int code, int len)
    {
        ReadOnlySpan<byte> rev = BitRev8;
        uint r = ((uint)rev[code & 0xFF] << 8) | rev[(code >> 8) & 0xFF];
        return r >> (16 - len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetDistSymbol(int distMinus1)
    {
        return distMinus1 < 256
            ? Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(DistCodeLow), distMinus1)
            : Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(DistCodeHigh), distMinus1 >> 7);
    }

    /// <summary>
    /// 依據 RFC 1951 規範建立長度受限（<paramref name="maxBits"/>）之完整正規霍夫曼編碼（保證 Kraft 等式精確為 1.0）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int BuildCanonicalHuffman(
        ReadOnlySpan<uint> freqs,
        int maxBits,
        Span<byte> outLengths,
        Span<uint> outCodes)
    {
        int numSyms = freqs.Length;
        outLengths.Clear();
        outCodes.Clear();

        Span<ulong> sortedKeys = stackalloc ulong[numSyms];
        int activeCount = 0;
        for (int s = 0; s < numSyms; s++)
        {
            uint f = freqs[s];
            if (f != 0)
                sortedKeys[activeCount++] = ((ulong)f << 16) | (uint)s;
        }

        // Pad degenerate 0-symbol or 1-symbol alphabets into a complete 2-symbol tree
        // (1 bit each, Kraft sum = 1.0) for universal compatibility across all RFC 1951 decoders.
        if (activeCount == 0)
        {
            outLengths[0] = 1;
            outLengths[1] = 1;
            outCodes[0] = 0;
            outCodes[1] = 1;
            return 1;
        }

        if (activeCount == 1)
        {
            int s0 = (int)(sortedKeys[0] & 0xFFFFu);
            int s1 = s0 == 0 ? 1 : 0;
            outLengths[s0] = 1;
            outLengths[s1] = 1;
            AssignCanonicalCodes(outLengths, 1, outCodes);
            return Math.Max(s0, s1);
        }

        Span<ulong> activeKeys = sortedKeys[..activeCount];
        activeKeys.Sort();

        // Build exact binary Huffman tree via two-queue linear merge (activeKeys is already sorted ascending!).
        int totalNodes = (activeCount * 2) - 1;
        Span<ulong> internalWeights = stackalloc ulong[activeCount];
        Span<int> parent = stackalloc int[totalNodes];
        Span<int> depth = stackalloc int[totalNodes];

        int leafIdx = 0;
        int intHead = 0;
        int intTail = 0;

        for (int k = 0; k < activeCount - 1; k++)
        {
            int leftNode;
            ulong leftWeight;
            if (intHead < intTail && (leafIdx >= activeCount || internalWeights[intHead] < (activeKeys[leafIdx] >> 16)))
            {
                leftNode = activeCount + intHead;
                leftWeight = internalWeights[intHead++];
            }
            else
            {
                leftNode = leafIdx;
                leftWeight = activeKeys[leafIdx++] >> 16;
            }

            int rightNode;
            ulong rightWeight;
            if (intHead < intTail && (leafIdx >= activeCount || internalWeights[intHead] < (activeKeys[leafIdx] >> 16)))
            {
                rightNode = activeCount + intHead;
                rightWeight = internalWeights[intHead++];
            }
            else
            {
                rightNode = leafIdx;
                rightWeight = activeKeys[leafIdx++] >> 16;
            }

            int parentNode = activeCount + intTail;
            parent[leftNode] = parentNode;
            parent[rightNode] = parentNode;
            internalWeights[intTail++] = leftWeight + rightWeight;
        }

        // Single reverse pass computes exact depth of every node (parent[i] > i).
        int root = totalNodes - 1;
        depth[root] = 0;
        for (int i = root - 1; i >= 0; i--)
            depth[i] = depth[parent[i]] + 1;

        Span<int> blCount = stackalloc int[maxBits + 1];
        blCount.Clear();
        int kraft = 0;
        int target = 1 << maxBits;
        for (int i = 0; i < activeCount; i++)
        {
            int d = depth[i];
            if (d > maxBits) d = maxBits;
            blCount[d]++;
            kraft += 1 << (maxBits - d);
        }

        // Exact zlib trees.c Kraft length-limit fixup: each iteration preserves leaf count and decrements kraft by 1.
        while (kraft > target)
        {
            int b = maxBits - 1;
            while (b > 0 && blCount[b] == 0) b--;
            blCount[b]--;
            blCount[b + 1] += 2;
            blCount[maxBits]--;
            kraft--;
        }

        // Assign lengths in ascending frequency order (longest codes to lowest frequencies).
        int pos = 0;
        int maxSym = 0;
        for (int b = maxBits; b >= 1; b--)
        {
            int cnt = blCount[b];
            for (int k = 0; k < cnt; k++)
            {
                int sym = (int)(activeKeys[pos++] & 0xFFFFu);
                outLengths[sym] = (byte)b;
                if (sym > maxSym) maxSym = sym;
            }
        }

        AssignCanonicalCodes(outLengths, maxBits, outCodes);
        return maxSym;
    }

    private static void AssignCanonicalCodes(ReadOnlySpan<byte> lengths, int maxBits, Span<uint> outCodes)
    {
        Span<int> blCount = stackalloc int[maxBits + 1];
        blCount.Clear();
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l != 0) blCount[l]++;
        }

        Span<int> nextCode = stackalloc int[maxBits + 1];
        int code = 0;
        for (int b = 1; b <= maxBits; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l != 0)
                outCodes[s] = ReverseCodeBits(nextCode[l]++, l);
        }
    }

    /// <summary>
    /// 跨區塊共享之 64 位元 LSB-first 位元緩衝狀態，供連續多個 DEFLATE 區塊無縫銜接。
    /// </summary>
    private struct DeflateBitState
    {
        public ulong BitBuf;
        public int BitCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBits(ref byte dstRef, ref int dstPos, uint bits, int count)
        {
            BitBuf |= (ulong)bits << BitCount;
            BitCount += count;
            if (BitCount >= 32)
            {
                if (BitConverter.IsLittleEndian)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstPos), (uint)BitBuf);
                else
                    BinaryPrimitives.WriteUInt32LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), 4), (uint)BitBuf);
                dstPos += 4;
                BitBuf >>= 32;
                BitCount -= 32;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DrainWholeBytes(ref byte dstRef, ref int dstPos)
        {
            while (BitCount >= 8)
            {
                Unsafe.Add(ref dstRef, dstPos++) = (byte)BitBuf;
                BitBuf >>= 8;
                BitCount -= 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FlushToByteBoundary(ref byte dstRef, ref int dstPos)
        {
            DrainWholeBytes(ref dstRef, ref dstPos);
            if (BitCount > 0)
            {
                Unsafe.Add(ref dstRef, dstPos++) = (byte)BitBuf;
                BitBuf = 0;
                BitCount = 0;
            }
        }
    }

    /// <summary>
    /// 計算 Dynamic / Fixed / Stored 三種 RFC 1951 區塊的精確位元成本並以最小體積格式寫出該區塊。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EmitOptimalBlock(
        ReadOnlySpan<uint> tokens,
        ReadOnlySpan<byte> rawBlock,
        ReadOnlySpan<uint> litFreqs,
        ReadOnlySpan<uint> distFreqs,
        bool isFinal,
        ref DeflateBitState bits,
        PooledBufferWriter writer)
    {
        int rawLen = rawBlock.Length;

        // 1. Exact Stored block bit cost (splits into <= 65535-byte stored chunks if needed).
        int storedChunks = Math.Max(1, (rawLen + 65534) / 65535);
        int firstPad = (8 - ((bits.BitCount + 3) & 7)) & 7;
        long storedBits = 3L + firstPad + 32L + ((long)(storedChunks - 1) * 40L) + ((long)rawLen * 8L);

        // 2. Exact Fixed Huffman block bit cost.
        long fixedBits = 3L;
        for (int s = 0; s < 144; s++) fixedBits += (long)litFreqs[s] * 8L;
        for (int s = 144; s < 256; s++) fixedBits += (long)litFreqs[s] * 9L;
        for (int s = 256; s < 280; s++) fixedBits += (long)litFreqs[s] * 7L;
        for (int s = 280; s < 286; s++) fixedBits += (long)litFreqs[s] * 8L;
        ReadOnlySpan<byte> lenExtra = LengthExtra;
        for (int i = 0; i < 29; i++) fixedBits += (long)litFreqs[257 + i] * lenExtra[i];
        ReadOnlySpan<byte> distExtra = DistExtra;
        for (int d = 0; d < 30; d++) fixedBits += (long)distFreqs[d] * (5L + distExtra[d]);

        // 3. Build Dynamic Huffman trees and compute exact Dynamic block bit cost (skip for tiny blocks).
        Span<byte> litLengths = stackalloc byte[NumLitLenSyms];
        Span<uint> litCodes = stackalloc uint[NumLitLenSyms];
        Span<byte> distLengths = stackalloc byte[NumDistSyms];
        Span<uint> distCodes = stackalloc uint[NumDistSyms];
        Span<byte> clLengths = stackalloc byte[NumCodeLenSyms];
        Span<uint> clCodes = stackalloc uint[NumCodeLenSyms];
        Span<byte> rleSyms = stackalloc byte[NumLitLenSyms + NumDistSyms];
        Span<byte> rleExtra = stackalloc byte[NumLitLenSyms + NumDistSyms];

        long dynamicBits = long.MaxValue;
        int hlit = 257;
        int hdist = 1;
        int hclen = 4;
        int rleCount = 0;

        if (tokens.Length >= 32)
        {
            int maxLit = BuildCanonicalHuffman(litFreqs, MaxHuffmanBits, litLengths, litCodes);
            int maxDist = BuildCanonicalHuffman(distFreqs, MaxHuffmanBits, distLengths, distCodes);
            hlit = Math.Max(257, maxLit + 1);
            hdist = Math.Max(1, maxDist + 1);

            Span<byte> combined = stackalloc byte[NumLitLenSyms + NumDistSyms];
            litLengths[..hlit].CopyTo(combined);
            distLengths[..hdist].CopyTo(combined.Slice(hlit, hdist));
            int totalCodeLens = hlit + hdist;

            Span<uint> clFreqs = stackalloc uint[NumCodeLenSyms];
            clFreqs.Clear();
            rleCount = EncodeCodeLengthRle(combined[..totalCodeLens], rleSyms, rleExtra, clFreqs);
            BuildCanonicalHuffman(clFreqs, MaxCodeLenBits, clLengths, clCodes);

            ReadOnlySpan<byte> clOrder = CodeLenOrder;
            int lastCl = 3;
            for (int k = 18; k >= 4; k--)
            {
                if (clLengths[clOrder[k]] != 0)
                {
                    lastCl = k;
                    break;
                }
            }
            hclen = lastCl + 1;

            dynamicBits = 3L + 5L + 5L + 4L + (3L * hclen);
            for (int c = 0; c < NumCodeLenSyms; c++)
                dynamicBits += (long)clFreqs[c] * clLengths[c];
            dynamicBits += ((long)clFreqs[16] * 2L) + ((long)clFreqs[17] * 3L) + ((long)clFreqs[18] * 7L);

            for (int s = 0; s < NumLitLenSyms; s++)
                dynamicBits += (long)litFreqs[s] * litLengths[s];
            for (int i = 0; i < 29; i++)
                dynamicBits += (long)litFreqs[257 + i] * lenExtra[i];
            for (int d = 0; d < NumDistSyms; d++)
                dynamicBits += (long)distFreqs[d] * (distLengths[d] + distExtra[d]);
        }

        // Reserve guaranteed worst-case output bytes so emission runs with zero bounds checks.
        int maxOutBytes = rawLen + (storedChunks * 5) + 64;
        Span<byte> outSpan = writer.GetSpan(maxOutBytes);
        ref byte dstRef = ref MemoryMarshal.GetReference(outSpan);
        int dstPos = 0;

        if (storedBits <= fixedBits && storedBits <= dynamicBits)
        {
            EmitStoredChunks(rawBlock, isFinal, ref bits, ref dstRef, ref dstPos);
        }
        else if (fixedBits <= dynamicBits)
        {
            bits.WriteBits(ref dstRef, ref dstPos, (isFinal ? 1u : 0u) | (1u << 1), 3);
            EmitTokenStream(tokens, FixedLitEncCodes, FixedLitEncLengths, FixedDistEncCodes, default, isFixedDist: true, ref bits, ref dstRef, ref dstPos);
            bits.WriteBits(ref dstRef, ref dstPos, FixedLitEncCodes[256], FixedLitEncLengths[256]);
        }
        else
        {
            bits.WriteBits(ref dstRef, ref dstPos, (isFinal ? 1u : 0u) | (2u << 1), 3);
            bits.WriteBits(ref dstRef, ref dstPos, (uint)(hlit - 257), 5);
            bits.WriteBits(ref dstRef, ref dstPos, (uint)(hdist - 1), 5);
            bits.WriteBits(ref dstRef, ref dstPos, (uint)(hclen - 4), 4);

            ReadOnlySpan<byte> clOrder = CodeLenOrder;
            for (int k = 0; k < hclen; k++)
                bits.WriteBits(ref dstRef, ref dstPos, clLengths[clOrder[k]], 3);

            for (int i = 0; i < rleCount; i++)
            {
                byte sym = rleSyms[i];
                bits.WriteBits(ref dstRef, ref dstPos, clCodes[sym], clLengths[sym]);
                if (sym == 16) bits.WriteBits(ref dstRef, ref dstPos, rleExtra[i], 2);
                else if (sym == 17) bits.WriteBits(ref dstRef, ref dstPos, rleExtra[i], 3);
                else if (sym == 18) bits.WriteBits(ref dstRef, ref dstPos, rleExtra[i], 7);
            }

            EmitTokenStream(tokens, litCodes, litLengths, distCodes, distLengths, isFixedDist: false, ref bits, ref dstRef, ref dstPos);
            bits.WriteBits(ref dstRef, ref dstPos, litCodes[256], litLengths[256]);
        }

        if (isFinal)
            bits.FlushToByteBoundary(ref dstRef, ref dstPos);
        else
            bits.DrainWholeBytes(ref dstRef, ref dstPos);

        writer.Advance(dstPos);
    }

    private static int EncodeCodeLengthRle(
        ReadOnlySpan<byte> lengths, Span<byte> rleSyms, Span<byte> rleExtra, Span<uint> clFreqs)
    {
        int count = 0;
        int n = lengths.Length;
        int i = 0;
        while (i < n)
        {
            byte val = lengths[i];
            int run = 1;
            while (i + run < n && lengths[i + run] == val) run++;
            i += run;

            if (val == 0)
            {
                while (run >= 11)
                {
                    int take = Math.Min(138, run);
                    rleSyms[count] = 18;
                    rleExtra[count++] = (byte)(take - 11);
                    clFreqs[18]++;
                    run -= take;
                }
                if (run >= 3)
                {
                    rleSyms[count] = 17;
                    rleExtra[count++] = (byte)(run - 3);
                    clFreqs[17]++;
                    run = 0;
                }
                while (run-- > 0)
                {
                    rleSyms[count++] = 0;
                    clFreqs[0]++;
                }
            }
            else
            {
                rleSyms[count++] = val;
                clFreqs[val]++;
                run--;
                while (run >= 3)
                {
                    int take = Math.Min(6, run);
                    rleSyms[count] = 16;
                    rleExtra[count++] = (byte)(take - 3);
                    clFreqs[16]++;
                    run -= take;
                }
                while (run-- > 0)
                {
                    rleSyms[count++] = val;
                    clFreqs[val]++;
                }
            }
        }
        return count;
    }

    private static void EmitStoredChunks(
        ReadOnlySpan<byte> rawBlock, bool isFinal, ref DeflateBitState bits, ref byte dstRef, ref int dstPos)
    {
        int offset = 0;
        int remaining = rawBlock.Length;
        do
        {
            int chunk = Math.Min(65535, remaining);
            bool chunkFinal = isFinal && (chunk == remaining);
            bits.WriteBits(ref dstRef, ref dstPos, chunkFinal ? 1u : 0u, 3);
            bits.FlushToByteBoundary(ref dstRef, ref dstPos);

            ushort len = (ushort)chunk;
            ushort nlen = (ushort)~len;
            BinaryPrimitives.WriteUInt16LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), 2), len);
            BinaryPrimitives.WriteUInt16LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos + 2), 2), nlen);
            dstPos += 4;

            if (chunk > 0)
            {
                rawBlock.Slice(offset, chunk).CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), chunk));
                dstPos += chunk;
                offset += chunk;
                remaining -= chunk;
            }
        }
        while (remaining > 0);
    }

    private static void EmitSyncFlushMarker(ref DeflateBitState bits, PooledBufferWriter writer)
    {
        Span<byte> outSpan = writer.GetSpan(16);
        ref byte dstRef = ref MemoryMarshal.GetReference(outSpan);
        int dstPos = 0;
        bits.WriteBits(ref dstRef, ref dstPos, 0u, 3); // BFINAL=0, BTYPE=00
        bits.FlushToByteBoundary(ref dstRef, ref dstPos);
        Unsafe.Add(ref dstRef, dstPos++) = 0x00;
        Unsafe.Add(ref dstRef, dstPos++) = 0x00;
        Unsafe.Add(ref dstRef, dstPos++) = 0xFF;
        Unsafe.Add(ref dstRef, dstPos++) = 0xFF;
        writer.Advance(dstPos);
    }

    private static void EmitEmptyFinalFixedBlock(ref DeflateBitState bits, PooledBufferWriter writer)
    {
        Span<byte> outSpan = writer.GetSpan(16);
        ref byte dstRef = ref MemoryMarshal.GetReference(outSpan);
        int dstPos = 0;
        bits.WriteBits(ref dstRef, ref dstPos, 0b011u, 3); // BFINAL=1, BTYPE=01
        bits.WriteBits(ref dstRef, ref dstPos, FixedLitEncCodes[256], FixedLitEncLengths[256]);
        bits.FlushToByteBoundary(ref dstRef, ref dstPos);
        writer.Advance(dstPos);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EmitTokenStream(
        ReadOnlySpan<uint> tokens,
        ReadOnlySpan<uint> litCodes,
        ReadOnlySpan<byte> litLengths,
        ReadOnlySpan<uint> distCodes,
        ReadOnlySpan<byte> distLengths,
        bool isFixedDist,
        ref DeflateBitState bits,
        ref byte dstRef,
        ref int dstPos)
    {
        ref uint tokRef = ref MemoryMarshal.GetReference(tokens);
        ref uint lCodeRef = ref MemoryMarshal.GetReference(litCodes);
        ref byte lLenRef = ref MemoryMarshal.GetReference(litLengths);
        ref uint dCodeRef = ref MemoryMarshal.GetReference(distCodes);
        ref byte dLenRef = ref (isFixedDist ? ref lLenRef : ref MemoryMarshal.GetReference(distLengths));
        ref ushort lenToSymRef = ref MemoryMarshal.GetArrayDataReference(LenToSym);
        ref byte lenExtraBitsRef = ref MemoryMarshal.GetArrayDataReference(LenToExtraBits);
        ref byte lenExtraValRef = ref MemoryMarshal.GetArrayDataReference(LenToExtraVal);
        ref ushort distBaseRef = ref MemoryMarshal.GetReference(DistBase);
        ref byte distExtraRef = ref MemoryMarshal.GetReference(DistExtra);

        ulong bitBuf = bits.BitBuf;
        int bitCount = bits.BitCount;
        int count = tokens.Length;

        for (int i = 0; i < count; i++)
        {
            uint tok = Unsafe.Add(ref tokRef, i);
            if ((int)tok >= 0)
            {
                int lit = (int)tok;
                uint c = Unsafe.Add(ref lCodeRef, lit);
                int l = Unsafe.Add(ref lLenRef, lit);
                bitBuf |= (ulong)c << bitCount;
                bitCount += l;
                if (bitCount >= 32)
                {
                    if (BitConverter.IsLittleEndian)
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstPos), (uint)bitBuf);
                    else
                        BinaryPrimitives.WriteUInt32LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), 4), (uint)bitBuf);
                    dstPos += 4;
                    bitBuf >>= 32;
                    bitCount -= 32;
                }
            }
            else
            {
                int lenIdx = (int)((tok >> 15) & 0xFFu);
                int litSym = Unsafe.Add(ref lenToSymRef, lenIdx);
                uint lc = Unsafe.Add(ref lCodeRef, litSym);
                int ll = Unsafe.Add(ref lLenRef, litSym);
                int leBits = Unsafe.Add(ref lenExtraBitsRef, lenIdx);
                uint leVal = Unsafe.Add(ref lenExtraValRef, lenIdx);

                bitBuf |= ((ulong)lc | ((ulong)leVal << ll)) << bitCount;
                bitCount += ll + leBits;
                if (bitCount >= 32)
                {
                    if (BitConverter.IsLittleEndian)
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstPos), (uint)bitBuf);
                    else
                        BinaryPrimitives.WriteUInt32LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), 4), (uint)bitBuf);
                    dstPos += 4;
                    bitBuf >>= 32;
                    bitCount -= 32;
                }

                int distM1 = (int)(tok & 0x7FFFu);
                int distSym = GetDistSymbol(distM1);
                uint dc = Unsafe.Add(ref dCodeRef, distSym);
                int dl = isFixedDist ? 5 : Unsafe.Add(ref dLenRef, distSym);
                int deBits = Unsafe.Add(ref distExtraRef, distSym);
                uint deVal = (uint)((distM1 + 1) - Unsafe.Add(ref distBaseRef, distSym));

                bitBuf |= ((ulong)dc | ((ulong)deVal << dl)) << bitCount;
                bitCount += dl + deBits;
                if (bitCount >= 32)
                {
                    if (BitConverter.IsLittleEndian)
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dstPos), (uint)bitBuf);
                    else
                        BinaryPrimitives.WriteUInt32LittleEndian(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, dstPos), 4), (uint)bitBuf);
                    dstPos += 4;
                    bitBuf >>= 32;
                    bitCount -= 32;
                }
            }
        }

        bits.BitBuf = bitBuf;
        bits.BitCount = bitCount;
    }
}
