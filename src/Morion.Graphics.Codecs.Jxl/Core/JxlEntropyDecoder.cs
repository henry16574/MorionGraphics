using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §C.2 complete entropy code bundle (LZ77 + ContextMap + Prefix/rANS histograms + UintConfigs).</summary>
internal sealed class JxlEntropyCode
{
    public bool UsePrefixCode;
    public bool Lz77Enabled;
    public uint Lz77MinSymbol;
    public uint Lz77MinLength;
    public JxlHybridUintConfig Lz77LengthConfig;
    public byte[] ContextMap = [];
    public JxlHybridUintConfig[] UintConfigs = [];
    public JxlPrefixTable[] PrefixTables = [];
    public JxlRansTable[] RansTables = [];
    public int NumHistograms;

    public static bool TryDecode(int numContexts, ref JxlBitReader br, out JxlEntropyCode code)
    {
        code = new JxlEntropyCode();
        if (numContexts <= 0 || numContexts > 65536) return false;

        code.Lz77Enabled = br.ReadBool();
        if (code.Lz77Enabled)
        {
            code.Lz77MinSymbol = br.ReadU32(224, 0, 512, 0, 4096, 0, 8, 15);
            code.Lz77MinLength = br.ReadU32(3, 0, 4, 0, 5, 2, 9, 8);
            if (!JxlHybridUintConfig.TryDecode(8, ref br, out code.Lz77LengthConfig))
                return false;
            numContexts++;
        }

        if (numContexts > 1)
        {
            if (!TryDecodeContextMap(numContexts, ref br, out byte[] ctxMap, out int numHist))
                return false;
            code.ContextMap = ctxMap;
            code.NumHistograms = numHist;
        }
        else
        {
            code.ContextMap = [0];
            code.NumHistograms = 1;
        }

        code.UsePrefixCode = br.ReadBool();
        int logAlphaSize = code.UsePrefixCode ? 15 : ((int)br.ReadBits(2) + 5);

        code.UintConfigs = new JxlHybridUintConfig[code.NumHistograms];
        for (int i = 0; i < code.NumHistograms; i++)
        {
            if (!JxlHybridUintConfig.TryDecode(logAlphaSize, ref br, out code.UintConfigs[i]))
                return false;
        }

        if (code.UsePrefixCode)
        {
            int[] alphabetSizes = new int[code.NumHistograms];
            for (int i = 0; i < code.NumHistograms; i++)
            {
                if (br.ReadBool())
                {
                    int n = (int)br.ReadBits(4);
                    alphabetSizes[i] = 1 + (1 << n) + (int)br.ReadBits(n);
                }
                else
                {
                    alphabetSizes[i] = 1;
                }
                if (alphabetSizes[i] > (1 << 15)) return false;
            }
            code.PrefixTables = new JxlPrefixTable[code.NumHistograms];
            for (int i = 0; i < code.NumHistograms; i++)
            {
                if (!JxlPrefixTable.TryDecode(alphabetSizes[i], ref br, out code.PrefixTables[i]))
                    return false;
            }
        }
        else
        {
            int maxAlpha = 1 << logAlphaSize;
            code.RansTables = new JxlRansTable[code.NumHistograms];
            for (int i = 0; i < code.NumHistograms; i++)
            {
                if (!JxlRansTable.TryDecode(maxAlpha, ref br, out code.RansTables[i]))
                    return false;
            }
        }

        return !br.HasError;
    }

    internal static bool TryDecodeContextMap(int numContexts, ref JxlBitReader br, out byte[] ctxMap, out int numHistograms)
    {
        ctxMap = new byte[numContexts];
        numHistograms = 0;

        bool isSimple = br.ReadBool();
        if (isSimple)
        {
            int bitsPerEntry = (int)br.ReadBits(2);
            if (bitsPerEntry != 0)
            {
                for (int i = 0; i < numContexts; i++)
                    ctxMap[i] = (byte)br.ReadBits(bitsPerEntry);
            }
        }
        else
        {
            bool useMtf = br.ReadBool();
            if (!TryDecode(1, ref br, out JxlEntropyCode subCode))
                return false;
            using var reader = new JxlSymbolReader(subCode, ref br);
            for (int i = 0; i < numContexts; i++)
            {
                uint v = reader.ReadHybridUint(0, ref br);
                if (v > 255) return false;
                ctxMap[i] = (byte)v;
            }
            if (!reader.CheckFinalState()) return false;
            if (useMtf) InverseMoveToFront(ctxMap);
        }

        int maxCluster = 0;
        for (int i = 0; i < numContexts; i++)
            if (ctxMap[i] > maxCluster) maxCluster = ctxMap[i];
        numHistograms = maxCluster + 1;

        Span<bool> seen = numHistograms <= 256 ? stackalloc bool[numHistograms] : new bool[numHistograms];
        for (int i = 0; i < numContexts; i++) seen[ctxMap[i]] = true;
        for (int i = 0; i < numHistograms; i++) if (!seen[i]) return false;

        return !br.HasError;
    }

    private static void InverseMoveToFront(byte[] data)
    {
        Span<byte> mtf = stackalloc byte[256];
        for (int i = 0; i < 256; i++) mtf[i] = (byte)i;
        for (int i = 0; i < data.Length; i++)
        {
            byte idx = data[i];
            byte val = mtf[idx];
            data[i] = val;
            for (int j = idx; j > 0; j--)
                mtf[j] = mtf[j - 1];
            mtf[0] = val;
        }
    }
}

/// <summary>ISO/IEC 18181-1 §C.2 symbol reader with rANS state, Prefix decoding, and LZ77 2D spatial distances.</summary>
internal sealed class JxlSymbolReader : IDisposable
{
    private const int WindowSize = 1 << 20;
    private const int WindowMask = WindowSize - 1;
    private const uint AnsSignature = 0x13u << 16;

    private readonly JxlEntropyCode _code;
    private uint _state;
    private uint[]? _window;
    private int _numToCopy;
    private int _copyPos;
    private int _numDecoded;
    private readonly int _lz77Ctx;

    // ISO/IEC 18181-1 Table C.1 (120 special 2D spatial distances: (dx, dy))
    private static readonly (sbyte Dx, sbyte Dy)[] SpecialDistances =
    [
        (0,1),(1,0),(1,1),(-1,1),(0,2),(2,0),(1,2),(-1,2),(2,1),(-2,1),(2,2),(-2,2),
        (0,3),(3,0),(1,3),(-1,3),(3,1),(-3,1),(2,3),(-2,3),(3,2),(-3,2),(0,4),(4,0),
        (1,4),(-1,4),(4,1),(-4,1),(3,3),(-3,3),(2,4),(-2,4),(4,2),(-4,2),(0,5),(3,4),
        (-3,4),(4,3),(-4,3),(5,0),(1,5),(-1,5),(5,1),(-5,1),(2,5),(-2,5),(5,2),(-5,2),
        (4,4),(-4,4),(3,5),(-3,5),(5,3),(-5,3),(0,6),(6,0),(1,6),(-1,6),(6,1),(-6,1),
        (2,6),(-2,6),(6,2),(-6,2),(4,5),(-4,5),(5,4),(-5,4),(3,6),(-3,6),(6,3),(-6,3),
        (0,7),(7,0),(1,7),(-1,7),(5,5),(-5,5),(7,1),(-7,1),(4,6),(-4,6),(6,4),(-6,4),
        (2,7),(-2,7),(7,2),(-7,2),(3,7),(-3,7),(7,3),(-7,3),(5,6),(-5,6),(6,5),(-6,5),
        (8,0),(4,7),(-4,7),(7,4),(-7,4),(8,1),(8,2),(6,6),(-6,6),(8,3),(5,7),(-5,7),
        (7,5),(-7,5),(8,4),(6,7),(-6,7),(7,6),(-7,6),(8,5),(7,7),(-7,7),(8,6),(8,7)
    ];

    public JxlSymbolReader(JxlEntropyCode code, ref JxlBitReader br)
    {
        _code = code;
        _state = code.UsePrefixCode ? 0u : br.ReadBits(32);
        if (code.Lz77Enabled)
        {
            _window = ArrayPool<uint>.Shared.Rent(WindowSize);
            Array.Clear(_window, 0, WindowSize);
            _lz77Ctx = code.ContextMap.Length - 1;
        }
    }

    public void Dispose()
    {
        uint[]? w = _window;
        if (w is not null)
        {
            _window = null;
            ArrayPool<uint>.Shared.Return(w);
        }
    }

    public uint FinalState => _state;
    internal uint State { get => _state; set => _state = value; }
    internal JxlEntropyCode Code => _code;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadSymbolNoLz(int cluster, ref JxlBitReader br)
    {
        return _code.UsePrefixCode
            ? _code.PrefixTables[cluster].ReadSymbol(ref br)
            : _code.RansTables[cluster].ReadSymbol(ref _state, ref br);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadHybridUint(int ctx, ref JxlBitReader br, int lz77DistanceMultiplier = 0)
    {
        if (_numToCopy > 0)
        {
            uint ret = _window![_copyPos & WindowMask];
            _copyPos++;
            _numToCopy--;
            _window[_numDecoded & WindowMask] = ret;
            _numDecoded++;
            return ret;
        }

        int cluster = _code.ContextMap[ctx];
        uint token = (uint)ReadSymbolNoLz(cluster, ref br);

        if (_code.Lz77Enabled && token >= _code.Lz77MinSymbol)
        {
            uint numToCopy = _code.Lz77LengthConfig.ReadUint(token - _code.Lz77MinSymbol, ref br) + _code.Lz77MinLength;
            int distCluster = _code.ContextMap[_lz77Ctx];
            uint distTok = (uint)ReadSymbolNoLz(distCluster, ref br);
            uint dist = _code.UintConfigs[distCluster].ReadUint(distTok, ref br);

            if (lz77DistanceMultiplier != 0)
            {
                if (dist < (uint)SpecialDistances.Length)
                {
                    var (dx, dy) = SpecialDistances[dist];
                    dist = (uint)Math.Max(1, dx + (dy * lz77DistanceMultiplier));
                }
                else
                {
                    dist = dist - (uint)SpecialDistances.Length + 1u;
                }
            }
            else
            {
                dist += 1u;
            }

            int maxBack = Math.Min(_numDecoded, WindowSize);
            if (maxBack <= 0)
            {
                if (_window is not null)
                {
                    _window[_numDecoded & WindowMask] = 0;
                    _numDecoded++;
                }
                return 0;
            }
            int actualDist = (int)Math.Min(Math.Max(1u, dist), (uint)maxBack);
            _copyPos = _numDecoded - actualDist;
            _numToCopy = (int)Math.Min(numToCopy, 1_048_576u);
            if (_numToCopy <= 0) return 0;
            uint copied = _window![_copyPos & WindowMask];
            _window[_numDecoded & WindowMask] = copied;
            _copyPos++;
            _numDecoded++;
            _numToCopy--;
            return copied;
        }

        uint val = _code.UintConfigs[cluster].ReadUint(token, ref br);
        if (_window is not null)
        {
            _window[_numDecoded & WindowMask] = val;
            _numDecoded++;
        }
        return val;
    }

    public uint ReadHybridUintCluster(int cluster, ref JxlBitReader br)
    {
        uint token = (uint)ReadSymbolNoLz(cluster, ref br);
        return _code.UintConfigs[cluster].ReadUint(token, ref br);
    }

    public bool CheckFinalState() => _code.UsePrefixCode || _state == AnsSignature;
}
