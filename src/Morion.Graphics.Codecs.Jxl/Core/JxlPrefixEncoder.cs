namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// Length-limited canonical Huffman prefix code builder &amp; Brotli/JXL bitstream writer
/// (ISO/IEC 18181-1 §C.2.6, matching <see cref="JxlPrefixTable"/> bit-for-bit, zero-allocation <c>stackalloc</c> two-queue engine).
/// </summary>
internal static class JxlPrefixEncoder
{
    public const int MaxBitLength = 15;

    private static readonly int[] CodeLengthCodeOrder =
    [
        1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15
    ];

    /// <summary>
    /// Computes Kraft-valid canonical Huffman code lengths (max <paramref name="maxBits"/> bits)
    /// into caller-supplied <paramref name="lengths"/> and <paramref name="lsbCodes"/> spans with zero heap allocations.
    /// </summary>
    public static void BuildCodeLengthsInto(
        ReadOnlySpan<int> freqs,
        Span<int> lengths,
        Span<uint> lsbCodes,
        out int alphabetSize,
        int maxBits = MaxBitLength)
    {
        int cap = freqs.Length;
        Span<int> activeSym = cap <= 512 ? stackalloc int[Math.Max(1, cap)] : new int[cap];
        Span<ulong> packed = cap <= 512 ? stackalloc ulong[Math.Max(1, cap)] : new ulong[cap];
        int n = 0;
        int maxSym = 0;
        for (int i = 0; i < cap; i++)
        {
            int f = freqs[i];
            if (f > 0)
            {
                activeSym[n] = i;
                packed[n] = ((ulong)(uint)f << 16) | (uint)n;
                n++;
                if (i > maxSym) maxSym = i;
            }
        }

        if (n == 0)
        {
            alphabetSize = 1;
            if (!lengths.IsEmpty) lengths[0] = 0;
            if (!lsbCodes.IsEmpty) lsbCodes[0] = 0u;
            return;
        }

        alphabetSize = maxSym + 1;
        lengths[..alphabetSize].Clear();
        lsbCodes[..alphabetSize].Clear();
        if (n == 1)
            return;

        packed[..n].Sort();

        int maxNodes = (2 * n) - 1;
        Span<long> nodeFreq = maxNodes <= 1024 ? stackalloc long[maxNodes] : new long[maxNodes];
        Span<int> left = maxNodes <= 1024 ? stackalloc int[maxNodes] : new int[maxNodes];
        Span<int> right = maxNodes <= 1024 ? stackalloc int[maxNodes] : new int[maxNodes];
        for (int i = 0; i < n; i++)
            nodeFreq[i] = (long)(packed[i] >> 16);

        int leafPos = 0;
        int intPos = n;
        int nextNode = n;
        while ((n - leafPos) + (nextNode - intPos) > 1)
        {
            int a = (leafPos < n && (intPos >= nextNode || nodeFreq[leafPos] <= nodeFreq[intPos])) ? leafPos++ : intPos++;
            int b = (leafPos < n && (intPos >= nextNode || nodeFreq[leafPos] <= nodeFreq[intPos])) ? leafPos++ : intPos++;
            left[nextNode] = a;
            right[nextNode] = b;
            nodeFreq[nextNode] = nodeFreq[a] + nodeFreq[b];
            nextNode++;
        }

        Span<int> depth = maxNodes <= 1024 ? stackalloc int[maxNodes] : new int[maxNodes];
        depth[nextNode - 1] = 0;
        for (int u = nextNode - 1; u >= n; u--)
        {
            int d = depth[u] + 1;
            depth[left[u]] = d;
            depth[right[u]] = d;
        }

        Span<int> rawLens = n <= 512 ? stackalloc int[n] : new int[n];
        int maxFound = 0;
        for (int i = 0; i < n; i++)
        {
            int dl = Math.Max(1, depth[i]);
            rawLens[i] = dl;
            if (dl > maxFound) maxFound = dl;
        }

        if (maxFound > maxBits)
        {
            Span<int> blCount = stackalloc int[maxBits + 1];
            blCount.Clear();
            for (int i = 0; i < n; i++)
            {
                if (rawLens[i] > maxBits) rawLens[i] = maxBits;
                blCount[rawLens[i]]++;
            }

            long kraftTarget = 1L << maxBits;
            long kraftSum = 0;
            for (int b = 1; b <= maxBits; b++)
                kraftSum += (long)blCount[b] << (maxBits - b);

            while (kraftSum > kraftTarget)
            {
                int k = maxBits - 1;
                while (k >= 1 && blCount[k] == 0) k--;
                if (k < 1) break;
                blCount[k]--;
                blCount[k + 1]++;
                kraftSum -= 1L << (maxBits - 1 - k);
            }
            while (kraftSum < kraftTarget)
            {
                long deficit = kraftTarget - kraftSum;
                int shorten = -1;
                for (int b = 2; b <= maxBits; b++)
                {
                    long gain = 1L << (maxBits - b);
                    if (blCount[b] > 0 && gain <= deficit) { shorten = b; break; }
                }
                if (shorten < 0) break;
                blCount[shorten]--;
                blCount[shorten - 1]++;
                kraftSum += 1L << (maxBits - shorten);
            }

            int pos = n - 1;
            for (int b = 1; b <= maxBits; b++)
            {
                for (int c = 0; c < blCount[b] && pos >= 0; c++)
                    rawLens[pos--] = b;
            }
        }

        for (int i = 0; i < n; i++)
        {
            int origIdx = (int)(packed[i] & 0xFFFFUL);
            lengths[activeSym[origIdx]] = rawLens[i];
        }

        BuildLsbCodesInto(lengths[..alphabetSize], lsbCodes[..alphabetSize], maxBits);
    }

    public static void BuildLsbCodesInto(ReadOnlySpan<int> lengths, Span<uint> lsb, int maxBits = MaxBitLength)
    {
        int maxLen = 0;
        Span<int> blCount = stackalloc int[maxBits + 1];
        blCount.Clear();
        for (int s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len > 0)
            {
                blCount[len]++;
                if (len > maxLen) maxLen = len;
            }
        }

        Span<int> nextCode = stackalloc int[maxBits + 1];
        nextCode.Clear();
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        lsb[..lengths.Length].Clear();
        for (int s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len == 0) continue;
            int msb = nextCode[len]++;
            lsb[s] = (uint)JxlPrefixTable.ReverseBits(msb, len);
        }
    }

    public static int[] BuildCodeLengths(int[] freqs, out int alphabetSize, out uint[] lsbCodes, int maxBits = MaxBitLength)
    {
        int maxSym = -1;
        for (int i = 0; i < freqs.Length; i++)
            if (freqs[i] > 0) maxSym = i;
        int len = Math.Max(1, maxSym + 1);
        int[] lengths = new int[len];
        lsbCodes = new uint[len];
        BuildCodeLengthsInto(freqs, lengths, lsbCodes, out alphabetSize, maxBits);
        return lengths;
    }

    public static uint[] BuildLsbCodes(int[] lengths, int maxBits = MaxBitLength)
    {
        uint[] lsb = new uint[lengths.Length];
        BuildLsbCodesInto(lengths, lsb, maxBits);
        return lsb;
    }

    /// <summary>Writes variable-length alphabet size matching <see cref="JxlEntropyCode.TryDecode"/>.</summary>
    public static void WriteAlphabetSize(JxlBitWriter bw, int alphabetSize)
    {
        if (alphabetSize <= 1)
        {
            bw.WriteBool(false);
            return;
        }
        int v = alphabetSize - 1;
        int n = JxlMath.FloorLog2NonZero(v);
        bw.WriteBool(true);
        bw.WriteBits((uint)n, 4);
        if (n > 0) bw.WriteBits((uint)(v - (1 << n)), n);
    }

    /// <summary>Writes a valid Brotli/JXL prefix code (simple when possible, complex otherwise) with zero heap allocations.</summary>
    public static void WritePrefixCode(JxlBitWriter bw, int alphabetSize, ReadOnlySpan<int> lengths)
    {
        if (alphabetSize <= 1) return;

        Span<int> usedSyms = stackalloc int[4];
        Span<int> usedLens = stackalloc int[4];
        int usedCount = 0;
        int limit = Math.Min(lengths.Length, alphabetSize);
        for (int s = 0; s < limit; s++)
        {
            int len = lengths[s];
            if (len > 0)
            {
                if (usedCount < 4)
                {
                    usedSyms[usedCount] = s;
                    usedLens[usedCount] = len;
                }
                usedCount++;
            }
        }

        if (usedCount == 0)
        {
            usedSyms[0] = alphabetSize - 1;
            usedLens[0] = 0;
            JxlPrefixTable.WriteSimple(bw, alphabetSize, usedSyms[..1], usedLens[..1]);
            return;
        }
        if (usedCount == 1)
        {
            usedLens[0] = 0;
            JxlPrefixTable.WriteSimple(bw, alphabetSize, usedSyms[..1], usedLens[..1]);
            return;
        }
        if (usedCount <= 4)
        {
            for (int i = 1; i < usedCount; i++)
            {
                int ks = usedSyms[i], kl = usedLens[i];
                int j = i - 1;
                while (j >= 0 && (usedLens[j] > kl || (usedLens[j] == kl && usedSyms[j] > ks)))
                {
                    usedSyms[j + 1] = usedSyms[j];
                    usedLens[j + 1] = usedLens[j];
                    j--;
                }
                usedSyms[j + 1] = ks;
                usedLens[j + 1] = kl;
            }
            JxlPrefixTable.WriteSimple(bw, alphabetSize, usedSyms[..usedCount], usedLens[..usedCount]);
            return;
        }

        WriteComplexPrefixCode(bw, alphabetSize, lengths);
    }

    private static void WriteComplexPrefixCode(JxlBitWriter bw, int alphabetSize, ReadOnlySpan<int> lengths)
    {
        Span<int> clSyms = alphabetSize <= 512 ? stackalloc int[alphabetSize] : new int[alphabetSize];
        Span<byte> clExtraVal = alphabetSize <= 512 ? stackalloc byte[alphabetSize] : new byte[alphabetSize];
        Span<byte> clExtraBits = alphabetSize <= 512 ? stackalloc byte[alphabetSize] : new byte[alphabetSize];
        int clCount = 0;

        int i = 0;
        while (i < alphabetSize)
        {
            int len = i < lengths.Length ? lengths[i] : 0;
            if (len == 0)
            {
                int run = 1;
                while (i + run < alphabetSize && (i + run < lengths.Length ? lengths[i + run] : 0) == 0)
                    run++;
                if (run >= 3)
                {
                    int remaining = run;
                    while (remaining >= 3)
                    {
                        int chunk = Math.Min(remaining, 10);
                        clSyms[clCount] = 17;
                        clExtraVal[clCount] = (byte)(chunk - 3);
                        clExtraBits[clCount] = 3;
                        clCount++;
                        remaining -= chunk;
                    }
                    for (int k = 0; k < remaining; k++)
                    {
                        clSyms[clCount] = 0;
                        clExtraVal[clCount] = 0;
                        clExtraBits[clCount] = 0;
                        clCount++;
                    }
                    i += run;
                    continue;
                }
            }

            clSyms[clCount] = len;
            clExtraVal[clCount] = 0;
            clExtraBits[clCount] = 0;
            clCount++;
            i++;
        }

        Span<int> finalSyms = alphabetSize <= 512 ? stackalloc int[alphabetSize] : new int[alphabetSize];
        Span<byte> finalExtraVal = alphabetSize <= 512 ? stackalloc byte[alphabetSize] : new byte[alphabetSize];
        Span<byte> finalExtraBits = alphabetSize <= 512 ? stackalloc byte[alphabetSize] : new byte[alphabetSize];
        Span<int> clFreq = stackalloc int[18];
        clFreq.Clear();
        int finalCount = 0;
        bool prevWasRle17 = false;
        for (int k = 0; k < clCount; k++)
        {
            if (clSyms[k] == 17 && prevWasRle17)
            {
                int cnt = clExtraVal[k] + 3;
                for (int r = 0; r < cnt; r++)
                {
                    finalSyms[finalCount] = 0;
                    finalExtraVal[finalCount] = 0;
                    finalExtraBits[finalCount] = 0;
                    finalCount++;
                    clFreq[0]++;
                }
                prevWasRle17 = false;
                continue;
            }
            int sym = clSyms[k];
            finalSyms[finalCount] = sym;
            finalExtraVal[finalCount] = clExtraVal[k];
            finalExtraBits[finalCount] = clExtraBits[k];
            finalCount++;
            clFreq[sym]++;
            prevWasRle17 = sym == 17;
        }

        int activeCl = 0;
        int singleCl = 0;
        for (int s = 0; s < 18; s++)
        {
            if (clFreq[s] > 0) { activeCl++; singleCl = s; }
        }

        if (activeCl == 1)
        {
            bw.WriteBits(0, 2);
            int space = 32;
            for (int p = 0; p < 18 && space > 0; p++)
            {
                int idx = CodeLengthCodeOrder[p];
                int v = idx == singleCl ? 1 : 0;
                WriteCodeLengthCodeLen(bw, v);
                if (v != 0) space -= 32 >> v;
            }
            return;
        }

        Span<int> clCodeLengths = stackalloc int[18];
        Span<uint> clLsbCodes = stackalloc uint[18];
        BuildCodeLengthsInto(clFreq, clCodeLengths, clLsbCodes, out _, maxBits: 5);
        BuildLsbCodesInto(clCodeLengths, clLsbCodes, maxBits: 5);

        bw.WriteBits(0, 2);
        int remSpace = 32;
        for (int p = 0; p < 18 && remSpace > 0; p++)
        {
            int idx = CodeLengthCodeOrder[p];
            int v = clCodeLengths[idx];
            WriteCodeLengthCodeLen(bw, v);
            if (v != 0) remSpace -= 32 >> v;
        }

        for (int k = 0; k < finalCount; k++)
        {
            int s = finalSyms[k];
            bw.WriteBits(clLsbCodes[s], clCodeLengths[s]);
            if (finalExtraBits[k] > 0)
                bw.WriteBits(finalExtraVal[k], finalExtraBits[k]);
        }
    }

    private static void WriteCodeLengthCodeLen(JxlBitWriter bw, int clVal)
    {
        switch (clVal)
        {
            case 0: bw.WriteBits(0, 2); break;
            case 4: bw.WriteBits(1, 2); break;
            case 3: bw.WriteBits(2, 2); break;
            case 2: bw.WriteBits(3, 3); break;
            case 1: bw.WriteBits(7, 4); break;
            case 5: bw.WriteBits(15, 4); break;
            default: bw.WriteBits(0, 2); break;
        }
    }
}
