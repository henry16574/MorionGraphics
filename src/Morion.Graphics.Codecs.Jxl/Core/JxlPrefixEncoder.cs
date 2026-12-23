namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// Length-limited canonical Huffman prefix code builder &amp; Brotli/JXL bitstream writer
/// (ISO/IEC 18181-1 §C.2.6, matching <see cref="JxlPrefixTable"/> bit-for-bit).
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
    /// from symbol frequencies. Returns <c>alphabetSize</c> = index of last nonzero symbol + 1 (at least 1).
    /// </summary>
    public static int[] BuildCodeLengths(int[] freqs, out int alphabetSize, out uint[] lsbCodes, int maxBits = MaxBitLength)
    {
        var active = new List<(int Sym, long Freq)>();
        int maxSym = 0;
        for (int i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > 0)
            {
                active.Add((i, freqs[i]));
                if (i > maxSym) maxSym = i;
            }
        }

        if (active.Count == 0)
        {
            alphabetSize = 1;
            lsbCodes = [0u];
            return [0];
        }

        alphabetSize = maxSym + 1;
        int[] lengths = new int[alphabetSize];
        if (active.Count == 1)
        {
            // Single symbol uses 0 bits (simple prefix code nsym=1).
            lsbCodes = new uint[alphabetSize];
            return lengths;
        }

        // Build standard Huffman tree lengths, then enforce maxBits cap via Kraft rebalancing.
        int[] activeLens = ComputeBoundedHuffmanLengths(active, maxBits);
        for (int i = 0; i < active.Count; i++)
            lengths[active[i].Sym] = activeLens[i];

        lsbCodes = BuildLsbCodes(lengths, maxBits);
        return lengths;
    }

    private static int[] ComputeBoundedHuffmanLengths(List<(int Sym, long Freq)> active, int maxBits)
    {
        int n = active.Count;
        // Sort ascending by frequency so rare symbols are merged first.
        var sorted = new List<(int OrigIdx, long Freq)>(n);
        for (int i = 0; i < n; i++)
            sorted.Add((i, active[i].Freq));
        sorted.Sort((a, b) => a.Freq != b.Freq ? a.Freq.CompareTo(b.Freq) : a.OrigIdx.CompareTo(b.OrigIdx));

        // Build binary Huffman tree using index array.
        int maxNodes = (2 * n) - 1;
        long[] nodeFreq = new long[maxNodes];
        int[] left = new int[maxNodes];
        int[] right = new int[maxNodes];
        Array.Fill(left, -1);
        Array.Fill(right, -1);

        var pq = new PriorityQueue<int, (long Freq, int Id)>();
        for (int i = 0; i < n; i++)
        {
            nodeFreq[i] = sorted[i].Freq;
            pq.Enqueue(i, (nodeFreq[i], i));
        }

        int nextNode = n;
        while (pq.Count > 1)
        {
            int a = pq.Dequeue();
            int b = pq.Dequeue();
            left[nextNode] = a;
            right[nextNode] = b;
            nodeFreq[nextNode] = nodeFreq[a] + nodeFreq[b];
            pq.Enqueue(nextNode, (nodeFreq[nextNode], nextNode));
            nextNode++;
        }

        int[] rawLens = new int[n];
        int root = nextNode - 1;
        var stack = new Stack<(int Node, int Depth)>();
        stack.Push((root, 0));
        int maxFound = 0;
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            if (node < n)
            {
                rawLens[node] = Math.Max(1, depth);
                if (rawLens[node] > maxFound) maxFound = rawLens[node];
            }
            else
            {
                stack.Push((left[node], depth + 1));
                stack.Push((right[node], depth + 1));
            }
        }

        // Enforce length limit <= maxBits using standard Kraft redistribution.
        if (maxFound > maxBits)
        {
            Span<int> blCount = stackalloc int[maxBits + 1];
            int overflow = 0;
            for (int i = 0; i < n; i++)
            {
                if (rawLens[i] > maxBits)
                {
                    rawLens[i] = maxBits;
                    overflow++;
                }
                blCount[rawLens[i]]++;
            }

            // Rebalance Kraft sum down to <= 2^maxBits while preserving symbol count.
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
                    if (blCount[b] > 0 && gain <= deficit)
                    {
                        shorten = b;
                        break;
                    }
                }
                if (shorten < 0) break;
                blCount[shorten]--;
                blCount[shorten - 1]++;
                kraftSum += 1L << (maxBits - shorten);
            }

            // Assign lengths from blCount: shorter codes go to higher-frequency symbols.
            int pos = n - 1;
            for (int b = 1; b <= maxBits; b++)
            {
                for (int c = 0; c < blCount[b] && pos >= 0; c++)
                    rawLens[pos--] = b;
            }
            _ = overflow;
        }

        int[] result = new int[n];
        for (int i = 0; i < n; i++)
            result[sorted[i].OrigIdx] = rawLens[i];
        return result;
    }

    public static uint[] BuildLsbCodes(int[] lengths, int maxBits = MaxBitLength)
    {
        int maxLen = 0;
        Span<int> blCount = stackalloc int[maxBits + 1];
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
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        uint[] lsb = new uint[lengths.Length];
        for (int s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len == 0) continue;
            int msb = nextCode[len]++;
            lsb[s] = (uint)JxlPrefixTable.ReverseBits(msb, len);
        }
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

    /// <summary>Writes a valid Brotli/JXL prefix code (simple when possible, complex otherwise).</summary>
    public static void WritePrefixCode(JxlBitWriter bw, int alphabetSize, int[] lengths)
    {
        if (alphabetSize <= 1) return;

        var used = new List<(int Sym, int Len)>();
        for (int s = 0; s < lengths.Length && s < alphabetSize; s++)
            if (lengths[s] > 0) used.Add((s, lengths[s]));

        if (used.Count == 0)
        {
            JxlPrefixTable.WriteSimple(bw, alphabetSize, [alphabetSize - 1], [0]);
            return;
        }
        if (used.Count == 1)
        {
            JxlPrefixTable.WriteSimple(bw, alphabetSize, [used[0].Sym], [0]);
            return;
        }
        if (used.Count <= 4)
        {
            used.Sort((a, b) => a.Len != b.Len ? a.Len.CompareTo(b.Len) : a.Sym.CompareTo(b.Sym));
            int[] syms = new int[used.Count];
            int[] lens = new int[used.Count];
            for (int i = 0; i < used.Count; i++) { syms[i] = used[i].Sym; lens[i] = used[i].Len; }
            JxlPrefixTable.WriteSimple(bw, alphabetSize, syms, lens);
            return;
        }

        WriteComplexPrefixCode(bw, alphabetSize, lengths);
    }

    private static void WriteComplexPrefixCode(JxlBitWriter bw, int alphabetSize, int[] lengths)
    {
        // Build frequency histogram over code lengths 0..15 (no RLE needed for clean reliability,
        // wait: RLE17 for zero runs & RLE16 for repeat runs dramatically shrinks sparse tables!).
        var clSyms = new List<int>(alphabetSize);
        var clExtra = new List<(uint Val, int Bits)>(alphabetSize);
        int[] clFreq = new int[18];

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
                        clSyms.Add(17);
                        clExtra.Add(((uint)(chunk - 3), 3));
                        clFreq[17]++;
                        remaining -= chunk;
                    }
                    // Break zero-repeat state by emitting remaining single zeros directly.
                    for (int k = 0; k < remaining; k++)
                    {
                        clSyms.Add(0);
                        clExtra.Add((0u, 0));
                        clFreq[0]++;
                    }
                    // Ensure next symbol won't falsely accumulate repeat if we emit another RLE17.
                    i += run;
                    continue;
                }
            }

            clSyms.Add(len);
            clExtra.Add((0u, 0));
            clFreq[len]++;
            i++;
        }

        // Handle consecutive RLE17 tokens cleanly: Brotli accumulates consecutive RLE17!
        // Replace any consecutive RLE17 runs with exact simple length-0 emissions if needed.
        var finalSyms = new List<int>(clSyms.Count);
        var finalExtra = new List<(uint Val, int Bits)>(clExtra.Count);
        Array.Clear(clFreq);
        bool prevWasRle17 = false;
        for (int k = 0; k < clSyms.Count; k++)
        {
            if (clSyms[k] == 17 && prevWasRle17)
            {
                int cnt = (int)clExtra[k].Val + 3;
                for (int r = 0; r < cnt; r++)
                {
                    finalSyms.Add(0);
                    finalExtra.Add((0u, 0));
                    clFreq[0]++;
                }
                prevWasRle17 = false;
                continue;
            }
            finalSyms.Add(clSyms[k]);
            finalExtra.Add(clExtra[k]);
            clFreq[clSyms[k]]++;
            prevWasRle17 = clSyms[k] == 17;
        }

        // Build code-length-code lengths (max 5 bits for Brotli static table!).
        int[] clCodeLengths = new int[18];
        int activeCl = 0;
        int singleCl = 0;
        for (int s = 0; s < 18; s++)
        {
            if (clFreq[s] > 0) { activeCl++; singleCl = s; }
        }

        uint[] clLsbCodes;
        if (activeCl == 1)
        {
            // All symbols in table have the exact same nonzero length (singleCl).
            bw.WriteBits(0, 2); // hskip = 0
            int space = 32;
            for (int p = 0; p < 18 && space > 0; p++)
            {
                int idx = CodeLengthCodeOrder[p];
                int v = idx == singleCl ? 1 : 0;
                WriteCodeLengthCodeLen(bw, v);
                if (v != 0) space -= 32 >> v;
                // Wait: decoder stops when numCodes == 1 and loop ends? No, decoder checks space > 0!
                // So emit a dummy 0-code symbol with length 1 ONLY when needed? Actually for 1 code,
                // space stops at 16, loop finishes all 18 entries with 0s -> numCodes == 1 -> TryDecodeSymbolsWithSingleCl!
            }
            return;
        }

        int[] rawClLens = BuildCodeLengths(clFreq, out _, out _, maxBits: 5);
        Array.Copy(rawClLens, clCodeLengths, Math.Min(rawClLens.Length, 18));
        clLsbCodes = BuildLsbCodes(clCodeLengths, 5);

        bw.WriteBits(0, 2); // hskip = 0
        int remSpace = 32;
        for (int p = 0; p < 18 && remSpace > 0; p++)
        {
            int idx = CodeLengthCodeOrder[p];
            int v = clCodeLengths[idx];
            WriteCodeLengthCodeLen(bw, v);
            if (v != 0) remSpace -= 32 >> v;
        }

        for (int k = 0; k < finalSyms.Count; k++)
        {
            int s = finalSyms[k];
            bw.WriteBits(clLsbCodes[s], clCodeLengths[s]);
            if (finalExtra[k].Bits > 0)
                bw.WriteBits(finalExtra[k].Val, finalExtra[k].Bits);
        }
    }

    // Exact inverse of JxlPrefixTable.TryDecodeComplex static Huffman for code-length-code lengths 0..5.
    private static void WriteCodeLengthCodeLen(JxlBitWriter bw, int clVal)
    {
        switch (clVal)
        {
            case 0: bw.WriteBits(0, 2); break;   // 00
            case 4: bw.WriteBits(1, 2); break;   // 01
            case 3: bw.WriteBits(2, 2); break;   // 10
            case 2: bw.WriteBits(3, 3); break;   // 011
            case 1: bw.WriteBits(7, 4); break;   // 0111
            case 5: bw.WriteBits(15, 4); break;  // 1111
            default: bw.WriteBits(0, 2); break;
        }
    }
}
