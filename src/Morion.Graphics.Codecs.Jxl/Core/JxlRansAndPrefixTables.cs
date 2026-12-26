using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §C.2.2 HybridUint configuration.</summary>
internal readonly struct JxlHybridUintConfig
{
    public readonly int SplitExponent;
    public readonly int Split;
    public readonly int MsbInToken;
    public readonly int LsbInToken;

    public JxlHybridUintConfig(int splitExponent, int msbInToken, int lsbInToken)
    {
        SplitExponent = splitExponent;
        Split = 1 << splitExponent;
        MsbInToken = msbInToken;
        LsbInToken = lsbInToken;
    }

    public static JxlHybridUintConfig Default => new(4, 2, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUint(uint token, ref JxlBitReader br)
    {
        if (token < (uint)Split) return token;
        uint n = (uint)SplitExponent + ((token - (uint)Split) >> (MsbInToken + LsbInToken));
        uint low = Bmi2.IsSupported
            ? Bmi2.ZeroHighBits(token, (uint)LsbInToken)
            : token & ((1u << LsbInToken) - 1u);
        uint tokMsb = Bmi2.IsSupported
            ? Bmi2.ZeroHighBits(token >> LsbInToken, (uint)MsbInToken)
            : (token >> LsbInToken) & ((1u << MsbInToken) - 1u);
        int extraBits = (int)n - MsbInToken - LsbInToken;
        if (extraBits < 0 || extraBits > 32)
            return token;
        uint bits = extraBits > 0 ? br.ReadBits(extraBits) : 0u;
        return (1u << (int)n) | (tokMsb << (extraBits + LsbInToken)) | (bits << LsbInToken) | low;
    }

    public int ExtraBitCount(uint token)
    {
        if (token < (uint)Split) return 0;
        int n = SplitExponent + (int)((token - (uint)Split) >> (MsbInToken + LsbInToken));
        return Math.Max(0, n - MsbInToken - LsbInToken);
    }

    public static bool TryDecode(int logAlphaSize, ref JxlBitReader br, out JxlHybridUintConfig config)
    {
        config = default;
        int splitExpBits = JxlMath.CeilLog2NonZero(logAlphaSize + 1);
        int splitExp = (int)br.ReadBits(splitExpBits);
        if (splitExp > logAlphaSize) return false;
        int msbInToken = 0;
        int lsbInToken = 0;
        if (splitExp != logAlphaSize)
        {
            int msbBits = JxlMath.CeilLog2NonZero(splitExp + 1);
            msbInToken = (int)br.ReadBits(msbBits);
            if (msbInToken > splitExp) return false;
            int lsbBits = JxlMath.CeilLog2NonZero(splitExp - msbInToken + 1);
            lsbInToken = (int)br.ReadBits(lsbBits);
            if (msbInToken + lsbInToken > splitExp) return false;
        }
        config = new JxlHybridUintConfig(splitExp, msbInToken, lsbInToken);
        return !br.HasError;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Encode(uint value, out uint token, out uint extraBits, out int numExtraBits)
    {
        if (value < (uint)Split)
        {
            token = value;
            extraBits = 0;
            numExtraBits = 0;
            return;
        }
        int n = value > int.MaxValue ? 31 : JxlMath.FloorLog2NonZero((int)value);
        uint m = value - (1u << n);
        int shift = n - MsbInToken - LsbInToken;
        uint msb = shift >= 0 ? (m >> (shift + LsbInToken)) : 0u;
        uint lsb = m & ((1u << LsbInToken) - 1u);
        token = (uint)Split + (uint)(((n - SplitExponent) << (MsbInToken + LsbInToken)) | ((int)msb << LsbInToken) | (int)lsb);
        numExtraBits = Math.Max(0, shift);
        extraBits = numExtraBits > 0 ? (m >> LsbInToken) & ((1u << numExtraBits) - 1u) : 0u;
    }
}

/// <summary>ISO/IEC 18181-1 §C.2.6 Canonical Prefix (Huffman) decoder table (LSB-first).</summary>
internal sealed class JxlPrefixTable
{
    public const int MaxBitLength = 15;
    private const int LutBits = 10;
    private const int LutSize = 1 << LutBits;

    private static readonly JxlPrefixTable[] CachedSingles = BuildCachedSingles();
    [ThreadStatic]
    private static JxlPrefixTable?[]? t_pool;
    [ThreadStatic]
    private static int t_poolCount;

    private bool _isSingleSymbol;
    private int _singleSymbol;
    private int[] _lutPacked = []; // (sym << 5) | len
    private int _lutMask;
    private int[] _symbols = [];
    private int[] _lengths = [];
    private int[] _lsbCodes = [];
    private int _count;
    private int _maxLen;
    private bool _pooled;

    private static JxlPrefixTable[] BuildCachedSingles()
    {
        var arr = new JxlPrefixTable[64];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = new JxlPrefixTable(true, i, [], 0, [], [], [], 0, 0, pooled: false);
        return arr;
    }

    private JxlPrefixTable() { }

    private JxlPrefixTable(
        bool isSingle, int singleSymbol,
        int[] lutPacked, int lutMask,
        int[] symbols, int[] lengths, int[] lsbCodes, int count, int maxLen, bool pooled)
    {
        Init(isSingle, singleSymbol, lutPacked, lutMask, symbols, lengths, lsbCodes, count, maxLen, pooled);
    }

    private void Init(
        bool isSingle, int singleSymbol,
        int[] lutPacked, int lutMask,
        int[] symbols, int[] lengths, int[] lsbCodes, int count, int maxLen, bool pooled)
    {
        _isSingleSymbol = isSingle;
        _singleSymbol = singleSymbol;
        _lutPacked = lutPacked;
        _lutMask = lutMask;
        _symbols = symbols;
        _lengths = lengths;
        _lsbCodes = lsbCodes;
        _count = count;
        _maxLen = maxLen;
        _pooled = pooled;
    }

    private static JxlPrefixTable RentPooled(
        int[] lutPacked, int lutMask, int[] symbols, int[] lengths, int[] lsbCodes, int count, int maxLen)
    {
        JxlPrefixTable t;
        if (t_poolCount > 0 && t_pool is { } pool)
        {
            t = pool[--t_poolCount]!;
            pool[t_poolCount] = null;
        }
        else
        {
            t = new JxlPrefixTable();
        }
        t.Init(false, 0, lutPacked, lutMask, symbols, lengths, lsbCodes, count, maxLen, pooled: true);
        return t;
    }

    public void ReleasePooled()
    {
        if (!_pooled) return;
        _pooled = false;
        if (_lutPacked.Length > 0) { ArrayPool<int>.Shared.Return(_lutPacked); _lutPacked = []; }
        if (_symbols.Length > 0) { ArrayPool<int>.Shared.Return(_symbols); _symbols = []; }
        if (_lengths.Length > 0) { ArrayPool<int>.Shared.Return(_lengths); _lengths = []; }
        if (_lsbCodes.Length > 0) { ArrayPool<int>.Shared.Return(_lsbCodes); _lsbCodes = []; }
        t_pool ??= new JxlPrefixTable?[64];
        if (t_poolCount < t_pool.Length)
            t_pool[t_poolCount++] = this;
    }

    public static JxlPrefixTable Single(int symbol) =>
        (uint)symbol < (uint)CachedSingles.Length
            ? CachedSingles[symbol]
            : new(true, symbol, [], 0, [], [], [], 0, 0, pooled: false);

    public static bool TryBuild(ReadOnlySpan<int> codeLengths, out JxlPrefixTable table)
    {
        table = null!;
        int maxLen = 0;
        int nonZero = 0;
        int lastSym = 0;
        Span<int> blCount = stackalloc int[MaxBitLength + 1];
        blCount.Clear();

        for (int s = 0; s < codeLengths.Length; s++)
        {
            int len = codeLengths[s];
            if (len < 0 || len > MaxBitLength) return false;
            if (len > 0)
            {
                blCount[len]++;
                if (len > maxLen) maxLen = len;
                nonZero++;
                lastSym = s;
            }
        }

        if (nonZero == 0) { table = Single(0); return true; }
        if (nonZero == 1)
        {
            if (maxLen != 1) return false;
            table = Single(lastSym);
            return true;
        }

        int left = 1;
        for (int len = 1; len <= MaxBitLength; len++)
        {
            left <<= 1;
            left -= blCount[len];
            if (left < 0) return false;
        }
        if (left != 0) return false;

        Span<int> nextCode = stackalloc int[MaxBitLength + 1];
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        int lutBits = Math.Min(LutBits, maxLen);
        int lutSize = 1 << lutBits;
        int lutMask = lutSize - 1;
        int[] syms = ArrayPool<int>.Shared.Rent(nonZero);
        int[] lens = ArrayPool<int>.Shared.Rent(nonZero);
        int[] lsbs = ArrayPool<int>.Shared.Rent(nonZero);
        int[] lutPacked = ArrayPool<int>.Shared.Rent(lutSize);
        lutPacked.AsSpan(0, lutSize).Clear();

        int idx = 0;
        for (int s = 0; s < codeLengths.Length; s++)
        {
            int len = codeLengths[s];
            if (len == 0) continue;
            int msb = nextCode[len]++;
            int lsb = ReverseBits(msb, len);
            syms[idx] = s;
            lens[idx] = len;
            lsbs[idx] = lsb;
            idx++;
            if (len <= lutBits)
            {
                int packed = (s << 5) | len;
                int step = 1 << len;
                for (int k = lsb; k < lutSize; k += step)
                    lutPacked[k] = packed;
            }
        }

        table = RentPooled(lutPacked, lutMask, syms, lens, lsbs, nonZero, maxLen);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbol(ref JxlBitReader br)
    {
        if (_isSingleSymbol) return _singleSymbol;
        int peek = br.PeekBits10() & _lutMask;
        int packed = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_lutPacked), peek);
        int len = packed & 31;
        if (len > 0)
        {
            br.SkipBits(len);
            return packed >> 5;
        }

        return ReadSymbolSlow(ref br);
    }

    private int ReadSymbolSlow(ref JxlBitReader br)
    {
        int cur = (int)br.PeekBits(_maxLen);
        for (int i = 0; i < _count; i++)
        {
            int l = _lengths[i];
            if (l <= LutBits) continue;
            if ((cur & ((1 << l) - 1)) == _lsbCodes[i])
            {
                br.SkipBits(l);
                return _symbols[i];
            }
        }
        return _symbols[0];
    }

    public static bool TryDecode(int alphabetSize, ref JxlBitReader br, out JxlPrefixTable table)
    {
        table = null!;
        if (alphabetSize <= 0) return false;
        if (alphabetSize == 1) { table = Single(0); return true; }

        int hskip = (int)br.ReadBits(2);
        return hskip == 1
            ? TryDecodeSimple(alphabetSize, ref br, out table)
            : TryDecodeComplex(alphabetSize, hskip, ref br, out table);
    }

    private static bool TryDecodeSimple(int alphabetSize, ref JxlBitReader br, out JxlPrefixTable table)
    {
        table = null!;
        int nsym = (int)br.ReadBits(2) + 1;
        int logAlpha = JxlMath.CeilLog2NonZero(alphabetSize);
        Span<int> syms = stackalloc int[4];
        for (int i = 0; i < nsym; i++)
        {
            int s = (int)br.ReadBits(logAlpha);
            if (s >= alphabetSize) return false;
            for (int j = 0; j < i; j++)
                if (syms[j] == s) return false;
            syms[i] = s;
        }

        int treeSelect = nsym == 4 ? br.ReadBit() : 0;
        if (br.HasError) return false;
        if (nsym == 1) { table = Single(syms[0]); return true; }

        if (alphabetSize <= 1024)
        {
            Span<int> codeLengths = stackalloc int[alphabetSize];
            codeLengths.Clear();
            FillSimpleCodeLengths(codeLengths, nsym, syms, treeSelect);
            return TryBuild(codeLengths, out table);
        }

        int[] rented = ArrayPool<int>.Shared.Rent(alphabetSize);
        try
        {
            Span<int> codeLengths = rented.AsSpan(0, alphabetSize);
            codeLengths.Clear();
            FillSimpleCodeLengths(codeLengths, nsym, syms, treeSelect);
            return TryBuild(codeLengths, out table);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static void FillSimpleCodeLengths(Span<int> codeLengths, int nsym, ReadOnlySpan<int> syms, int treeSelect)
    {
        switch (nsym)
        {
            case 2:
                codeLengths[syms[0]] = 1;
                codeLengths[syms[1]] = 1;
                break;
            case 3:
                codeLengths[syms[0]] = 1;
                codeLengths[syms[1]] = 2;
                codeLengths[syms[2]] = 2;
                break;
            case 4:
                if (treeSelect == 0)
                {
                    codeLengths[syms[0]] = 2;
                    codeLengths[syms[1]] = 2;
                    codeLengths[syms[2]] = 2;
                    codeLengths[syms[3]] = 2;
                }
                else
                {
                    codeLengths[syms[0]] = 1;
                    codeLengths[syms[1]] = 2;
                    codeLengths[syms[2]] = 3;
                    codeLengths[syms[3]] = 3;
                }
                break;
        }
    }

    private static readonly int[] CodeLengthCodeOrder =
    [
        1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15
    ];

    private static bool TryDecodeComplex(int alphabetSize, int hskip, ref JxlBitReader br, out JxlPrefixTable table)
    {
        table = null!;
        Span<int> clCodeLengths = stackalloc int[18];
        clCodeLengths.Clear();
        int space = 32;
        int numCodes = 0;

        for (int i = hskip; i < 18 && space > 0; i++)
        {
            int idx = CodeLengthCodeOrder[i];
            int peek = (int)br.PeekBits(4);
            int clLen, clVal;
            if ((peek & 3) == 0) { clLen = 2; clVal = 0; }
            else if ((peek & 3) == 1) { clLen = 2; clVal = 4; }
            else if ((peek & 3) == 2) { clLen = 2; clVal = 3; }
            else if ((peek & 7) == 3) { clLen = 3; clVal = 2; }
            else if ((peek & 15) == 7) { clLen = 4; clVal = 1; }
            else { clLen = 4; clVal = 5; }
            br.SkipBits(clLen);

            clCodeLengths[idx] = clVal;
            if (clVal != 0)
            {
                space -= 32 >> clVal;
                numCodes++;
            }
        }

        if (br.HasError) return false;
        if (numCodes == 1)
        {
            int singleVal = 0;
            for (int i = 0; i < 18; i++)
                if (clCodeLengths[i] != 0) { singleVal = i; break; }
            return TryDecodeSymbolsWithSingleCl(alphabetSize, singleVal, ref br, out table);
        }
        Span<int> clLut = stackalloc int[32];
        if (space != 0 || !TryBuildSmallClLut(clCodeLengths, clLut, out int clMask)) return false;

        int[]? rentedLengths = alphabetSize > 1024 ? ArrayPool<int>.Shared.Rent(alphabetSize) : null;
        try
        {
            Span<int> lengths = rentedLengths is not null
                ? rentedLengths.AsSpan(0, alphabetSize)
                : stackalloc int[alphabetSize];
            lengths.Clear();
            int sym = 0;
            int prevLen = 8;
            int repeat = 0;
            int repeatCodeLen = 0;
            space = 32768;

            while (sym < alphabetSize && space > 0)
            {
                int packed = clLut[br.PeekBits10() & clMask];
                int pLen = packed & 31;
                if (pLen == 0) return false;
                br.SkipBits(pLen);
                int codeLen = packed >> 5;
                if (br.HasError) return false;

                if (codeLen < 16)
                {
                    repeat = 0;
                    lengths[sym++] = codeLen;
                    if (codeLen != 0)
                    {
                        prevLen = codeLen;
                        space -= 32768 >> codeLen;
                    }
                }
                else
                {
                    int extraBits = codeLen == 16 ? 2 : 3;
                    int newLen = codeLen == 16 ? prevLen : 0;
                    if (repeatCodeLen != newLen)
                    {
                        repeat = 0;
                        repeatCodeLen = newLen;
                    }
                    int oldRepeat = repeat;
                    if (repeat > 0)
                        repeat = (repeat - 2) << extraBits;
                    repeat += (int)br.ReadBits(extraBits) + 3;
                    int delta = repeat - oldRepeat;
                    if (delta <= 0 || sym + delta > alphabetSize) return false;

                    for (int k = 0; k < delta; k++)
                        lengths[sym++] = newLen;
                    if (newLen != 0)
                        space -= delta * (32768 >> newLen);
                }
            }

            if (space != 0 || br.HasError) return false;
            return TryBuild(lengths, out table);
        }
        finally
        {
            if (rentedLengths is not null)
                ArrayPool<int>.Shared.Return(rentedLengths);
        }
    }

    private static bool TryBuildSmallClLut(ReadOnlySpan<int> codeLengths, Span<int> lut, out int mask)
    {
        mask = 0;
        Span<int> blCount = stackalloc int[6];
        int maxLen = 0;
        for (int s = 0; s < codeLengths.Length; s++)
        {
            int l = codeLengths[s];
            if (l < 0 || l > 5) return false;
            if (l > 0)
            {
                blCount[l]++;
                if (l > maxLen) maxLen = l;
            }
        }
        int left = 1;
        for (int l = 1; l <= 5; l++)
        {
            left = (left << 1) - blCount[l];
            if (left < 0) return false;
        }
        if (left != 0 || maxLen == 0) return false;

        Span<int> nextCode = stackalloc int[6];
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        int size = 1 << maxLen;
        mask = size - 1;
        lut[..size].Clear();
        for (int s = 0; s < codeLengths.Length; s++)
        {
            int len = codeLengths[s];
            if (len == 0) continue;
            int lsb = ReverseBits(nextCode[len]++, len);
            int packed = (s << 5) | len;
            int step = 1 << len;
            for (int k = lsb; k < size; k += step)
                lut[k] = packed;
        }
        return true;
    }

    private static bool TryDecodeSymbolsWithSingleCl(int alphabetSize, int singleVal, ref JxlBitReader br, out JxlPrefixTable table)
    {
        table = null!;
        if (singleVal == 0 || singleVal > 15) return false;
        int[]? rentedLengths = alphabetSize > 1024 ? ArrayPool<int>.Shared.Rent(alphabetSize) : null;
        try
        {
            Span<int> lengths = rentedLengths is not null
                ? rentedLengths.AsSpan(0, alphabetSize)
                : stackalloc int[alphabetSize];
            lengths.Clear();
            int space = 32768;
            int sym = 0;
            while (sym < alphabetSize && space > 0)
            {
                lengths[sym++] = singleVal;
                space -= 32768 >> singleVal;
            }
            if (space != 0 || br.HasError) return false;
            return TryBuild(lengths, out table);
        }
        finally
        {
            if (rentedLengths is not null)
                ArrayPool<int>.Shared.Return(rentedLengths);
        }
    }

    public static int ReverseBits(int v, int bits)
    {
        int r = 0;
        for (int i = 0; i < bits; i++)
        {
            r = (r << 1) | (v & 1);
            v >>= 1;
        }
        return r;
    }

    public static void WriteSimple(JxlBitWriter bw, int alphabetSize, ReadOnlySpan<int> symbols, ReadOnlySpan<int> lengths)
    {
        if (alphabetSize <= 1) return;
        int nsym = symbols.Length;
        int logAlpha = JxlMath.CeilLog2NonZero(alphabetSize);
        bw.WriteBits(1, 2); // hskip = 1 (simple prefix code)
        bw.WriteBits((uint)(nsym - 1), 2);
        for (int i = 0; i < nsym; i++)
            bw.WriteBits((uint)symbols[i], logAlpha);
        if (nsym == 4)
            bw.WriteBit(lengths[0] == 1 ? 1 : 0);
    }
}

/// <summary>ISO/IEC 18181-1 §C.2.3 &amp; §C.2.5 compact 1-ulong-per-bucket rANS alias table (12-bit precision).</summary>
internal sealed class JxlRansTable
{
    public const int LogTabSize = 12;
    public const int TabSize = 1 << LogTabSize;
    public const int MaxAlphabetSize = 256;

    private static readonly JxlRansTable[] CachedSingles = BuildCachedSingles();
    [ThreadStatic]
    private static JxlRansTable?[]? t_pool;
    [ThreadStatic]
    private static int t_poolCount;

    private ulong[] _alias = [];
    private int _shift;
    private uint _posMask;
    private int _singleSymbol;
    private bool _pooled;

    private static JxlRansTable[] BuildCachedSingles()
    {
        var arr = new JxlRansTable[MaxAlphabetSize];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = new JxlRansTable([], i, pooled: false);
        return arr;
    }

    private JxlRansTable() { }

    private JxlRansTable(ReadOnlySpan<int> counts, int singleSymbol = -1, bool pooled = false)
    {
        Init(counts, singleSymbol, pooled);
    }

    private void Init(ReadOnlySpan<int> counts, int singleSymbol, bool pooled)
    {
        if (singleSymbol >= 0 || counts.Length <= 1)
        {
            _singleSymbol = singleSymbol >= 0 ? singleSymbol : 0;
            _alias = [];
            _shift = 0;
            _posMask = 0;
            _pooled = pooled;
            return;
        }

        int logAlphaSize = JxlMath.CeilLog2NonZero(counts.Length);
        int numBuckets = 1 << logAlphaSize;
        int bucketSize = TabSize >> logAlphaSize;
        _singleSymbol = -1;
        _shift = LogTabSize - logAlphaSize;
        _posMask = (uint)(bucketSize - 1);
        _pooled = pooled;
        _alias = pooled ? ArrayPool<ulong>.Shared.Rent(numBuckets) : new ulong[numBuckets];
        BuildAliasTable(counts, numBuckets, bucketSize);
    }

    private static JxlRansTable RentOrSingle(ReadOnlySpan<int> counts, int singleSymbol)
    {
        if (singleSymbol >= 0 || counts.Length <= 1)
        {
            int sym = singleSymbol >= 0 ? singleSymbol : 0;
            if ((uint)sym < (uint)CachedSingles.Length)
                return CachedSingles[sym];
        }
        JxlRansTable t;
        if (t_poolCount > 0 && t_pool is { } pool)
        {
            t = pool[--t_poolCount]!;
            pool[t_poolCount] = null;
        }
        else
        {
            t = new JxlRansTable();
        }
        t.Init(counts, singleSymbol, pooled: true);
        return t;
    }

    public void ReleasePooled()
    {
        if (!_pooled) return;
        _pooled = false;
        if (_alias.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_alias);
            _alias = [];
        }
        t_pool ??= new JxlRansTable?[64];
        if (t_poolCount < t_pool.Length)
            t_pool[t_poolCount++] = this;
    }

    internal static JxlRansTable CreateForTest(ReadOnlySpan<int> counts, int singleSymbol = -1) =>
        new(counts, singleSymbol);

    private void BuildAliasTable(ReadOnlySpan<int> counts, int numBuckets, int bucketSize)
    {
        Span<int> underfull = stackalloc int[MaxAlphabetSize];
        Span<int> overfull = stackalloc int[MaxAlphabetSize];
        Span<int> bucketSym = stackalloc int[MaxAlphabetSize];
        Span<int> bucketCutoff = stackalloc int[MaxAlphabetSize];
        Span<int> bucketOffset = stackalloc int[MaxAlphabetSize];
        Span<int> bucketFreq = stackalloc int[MaxAlphabetSize];
        Span<int> rem = stackalloc int[MaxAlphabetSize];
        int uTop = 0;
        int oTop = 0;

        int alphabetSize = counts.Length;
        for (int i = 0; i < numBuckets; i++)
        {
            int c = i < alphabetSize ? counts[i] : 0;
            bucketFreq[i] = c;
            bucketCutoff[i] = c;
            bucketSym[i] = i;
            bucketOffset[i] = 0;
            rem[i] = c;
            if (c > bucketSize) overfull[oTop++] = i;
            else if (c < bucketSize) underfull[uTop++] = i;
        }

        while (oTop > 0 && uTop > 0)
        {
            int o = overfull[--oTop];
            int u = underfull[--uTop];
            int by = bucketSize - rem[u];
            bucketCutoff[u] = rem[u];
            bucketSym[u] = o;
            bucketOffset[u] = rem[o] - by;
            rem[o] -= by;
            if (rem[o] < bucketSize) underfull[uTop++] = o;
            else if (rem[o] > bucketSize) overfull[oTop++] = o;
        }

        for (int b = 0; b < numBuckets; b++)
        {
            int sym = bucketSym[b];
            _alias[b] =
                (ulong)(uint)bucketCutoff[b] |
                ((ulong)(uint)bucketFreq[b] << 12) |
                ((ulong)(uint)bucketOffset[b] << 24) |
                ((ulong)(uint)bucketFreq[sym] << 36) |
                ((ulong)(uint)sym << 48);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbol(ref uint state, ref JxlBitReader br)
    {
        if (_singleSymbol >= 0)
            return _singleSymbol;
        uint slot = state & (TabSize - 1);
        int b = (int)(slot >> _shift);
        uint pos = slot & _posMask;
        ulong entry = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_alias), b);
        uint cutoff = (uint)(entry & 0xFFFu);
        bool isAlias = pos >= cutoff;
        uint off = isAlias ? ((uint)((entry >> 24) & 0xFFFu) + pos - cutoff) : pos;
        uint freq = isAlias ? (uint)((entry >> 36) & 0xFFFu) : (uint)((entry >> 12) & 0xFFFu);
        int sym = isAlias ? (int)(entry >> 48) : b;
        state = (freq * (state >> LogTabSize)) + off;
        if (state < (1u << 16))
            state = (state << 16) | br.ReadBits16();
        return sym;
    }

    private static int DecodeVarLenUint8(ref JxlBitReader br)
    {
        if (br.ReadBit() == 0) return 0;
        int n = (int)br.ReadBits(3);
        return (1 << n) + (int)br.ReadBits(n);
    }

    // ISO/IEC 18181-1 §C.2.3 / Table C.2 static prefix code for logcount (0..12, plus 13 = RLE repeat).
    // Verified bit-exact against 11 controlled libjxl v0.7.0 rANS histograms (Kraft sum = 128/128).
    private static int DecodeLogCount(ref JxlBitReader br)
    {
        int p7 = (int)br.PeekBits(7);
        switch (p7 & 7)
        {
            case 0: br.SkipBits(3); return 10; // 000 -> lc 10
            case 4: br.SkipBits(3); return 6;  // 001 (LSB-first) -> lc 6
            case 2: br.SkipBits(3); return 7;  // 010 -> lc 7
            case 6: br.SkipBits(3); return 9;  // 011 (LSB-first) -> lc 9
            case 5: br.SkipBits(3); return 8;  // 101 -> lc 8
        }
        switch (p7 & 15)
        {
            case 9:  br.SkipBits(4); return 4; // 1001 (LSB-first) -> lc 4
            case 3:  br.SkipBits(4); return 3; // 1100 (LSB-first) -> lc 3
            case 11: br.SkipBits(4); return 1; // 1101 (LSB-first) -> lc 1 (verified on 64x64, 80x80, 96x96, 128x64)
            case 7:  br.SkipBits(4); return 5; // 1110 (LSB-first) -> lc 5
            case 15: br.SkipBits(4); return 2; // 1111 (LSB-first) -> lc 2 (verified on 48x48, 64x48, 64x64, 80x80)
        }
        if ((p7 & 0x1F) == 0x11) { br.SkipBits(5); return 0; }  // 10001 (LSB-first) -> lc 0
        if ((p7 & 0x3F) == 0x21) { br.SkipBits(6); return 11; } // 100001 (LSB-first) -> lc 11
        br.SkipBits(7);
        return (p7 & 0x40) == 0 ? 12 : 13; // 1000000 -> lc 12 (2048), 1000001 -> RLE repeat
    }

    public static bool TryDecode(int alphabetSize, ref JxlBitReader br, out JxlRansTable table)
    {
        table = null!;
        if (alphabetSize <= 0 || alphabetSize > MaxAlphabetSize) return false;

        Span<int> counts = stackalloc int[alphabetSize];
        counts.Clear();
        if (br.ReadBit() == 1)
        {
            // Simple distribution: 1 or 2 symbols
            if (br.ReadBit() == 1)
            {
                int v0 = DecodeVarLenUint8(ref br);
                int v1 = DecodeVarLenUint8(ref br);
                if (v0 >= alphabetSize || v1 >= alphabetSize || v0 == v1) return false;
                int c0 = (int)br.ReadBits(LogTabSize);
                counts[v0] = c0;
                counts[v1] = TabSize - c0;
                if (br.HasError) return false;
                int singleSimple = c0 == TabSize ? v0 : (c0 == 0 ? v1 : -1);
                table = RentOrSingle(counts, singleSimple);
                return true;
            }
            else
            {
                int v0 = DecodeVarLenUint8(ref br);
                if (v0 >= alphabetSize) return false;
                counts[v0] = TabSize;
                if (br.HasError) return false;
                table = RentOrSingle(counts, v0);
                return true;
            }
        }

        if (br.ReadBit() == 1)
        {
            // Flat distribution
            int flatSize = DecodeVarLenUint8(ref br) + 1;
            if (flatSize > alphabetSize) return false;
            int q = TabSize / flatSize;
            int r = TabSize % flatSize;
            for (int i = 0; i < flatSize; i++)
                counts[i] = q + (i < r ? 1 : 0);
            if (br.HasError) return false;
            table = RentOrSingle(counts, flatSize == 1 ? 0 : -1);
            return true;
        }

        // Full distribution (ISO/IEC 18181-1 §C.2.3)
        int len = 0;
        for (; len < 3; len++)
            if (br.ReadBit() == 0) break;
        int shift = len == 0 ? 0 : (int)br.ReadBits(len) + (1 << len) - 1;
        if (shift > 13) return false;

        int actualAlpha = DecodeVarLenUint8(ref br) + 3;
        if (actualAlpha > alphabetSize) return false;

        Span<int> logCounts = stackalloc int[actualAlpha];
        int omitLog = -1;
        int omitPos = -1;
        int same = 0;
        for (int i = 0; i < actualAlpha; i++)
        {
            if (same > 0)
            {
                logCounts[i] = logCounts[i - 1];
                same--;
            }
            else
            {
                int lc = DecodeLogCount(ref br);
                if (lc == 13)
                {
                    if (i == 0) return false;
                    // ISO/IEC 18181-1 §C.2.3: RLE symbol repeats previous logcount (cnt + 4) times.
                    // Verified against libjxl v0.7.0 gap_6 (RLE(1)->5), gap_10 (RLE(6)->10), real_lossless (RLE(0)->4).
                    same = DecodeVarLenUint8(ref br) + 4;
                    logCounts[i] = logCounts[i - 1];
                    same--;
                    continue;
                }
                logCounts[i] = lc;
            }
            if (logCounts[i] > omitLog)
            {
                omitLog = logCounts[i];
                omitPos = i;
            }
        }

        if (omitPos < 0 || br.HasError) return false;

        int totalCount = 0;
        for (int i = 0; i < actualAlpha; i++)
        {
            if (i == omitPos) continue;
            int lc = logCounts[i];
            if (lc == 0) counts[i] = 0;
            else if (lc == 1) counts[i] = 1;
            else
            {
                // ISO/IEC 18181-1 §C.2.3: GetPopulationCountPrecision(bits, shift)
                // Verified bit-exact on e1 (shift=6, end=264, omit[0]=1254, bc(2..9)=[1,2,2,3,3,4,4,5]).
                int bits = lc - 1;
                int bitCount = JxlMath.Clamp(shift - ((LogTabSize - bits) >> 1), 0, bits);
                counts[i] = (1 << bits) + ((int)br.ReadBits(bitCount) << (bits - bitCount));
            }
            totalCount += counts[i];
        }

        if (totalCount > TabSize || br.HasError)
            return false;
        counts[omitPos] = TabSize - totalCount;
        int singleSym = -1;
        for (int i = 0; i < actualAlpha; i++)
        {
            if (counts[i] == TabSize) { singleSym = i; break; }
        }
        table = RentOrSingle(counts, singleSym);
        return true;
    }
}
