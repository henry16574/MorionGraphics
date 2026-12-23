namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §G.3.1 17 canonical dequantization table families.</summary>
internal enum JxlQuantTableKind : byte
{
    Dct = 0,
    Identity = 1,
    Dct2x2 = 2,
    Dct4x4 = 3,
    Dct16x16 = 4,
    Dct32x32 = 5,
    Dct8x16 = 6,
    Dct8x32 = 7,
    Dct16x32 = 8,
    Dct4x8 = 9,
    Afv0 = 10,
    Dct64x64 = 11,
    Dct32x64 = 12,
    Dct128x128 = 13,
    Dct64x128 = 14,
    Dct256x256 = 15,
    Dct128x256 = 16
}

internal enum JxlQuantEncodingMode : byte
{
    Library = 0,
    Id = 1,
    Dct2 = 2,
    Dct4 = 3,
    Dct4x8 = 4,
    Afv = 5,
    Dct = 6,
    Raw = 7
}

internal sealed class JxlQuantEncoding
{
    public JxlQuantEncodingMode Mode = JxlQuantEncodingMode.Library;
    public int Predefined;
    public int[] NumDistanceBands = [0, 0, 0];
    public int NumBands;
    public float[][] DistanceBands = [new float[17], new float[17], new float[17]];
    public int NumBandsAfv4x4;
    public float[][] DistanceBandsAfv4x4 = [new float[17], new float[17], new float[17]];
    public float[][] IdWeights = [new float[3], new float[3], new float[3]];
    public float[][] Dct2Weights = [new float[6], new float[6], new float[6]];
    public float[][] Dct4Multipliers = [new float[2], new float[2], new float[2]];
    public float[] Dct4x8Multipliers = new float[3];
    public float[][] AfvWeights = [new float[9], new float[9], new float[9]];
    public int[]? RawQTable;
    public float RawQTableDen = 1f / (8f * 255f);

    public static JxlQuantEncoding Library(int predefined = 0) => new()
    {
        Mode = JxlQuantEncodingMode.Library,
        Predefined = predefined
    };

    public static JxlQuantEncoding Dct(float[] x, float[] y, float[] b) => new()
    {
        Mode = JxlQuantEncodingMode.Dct,
        NumBands = x.Length,
        DistanceBands = [x, y, b]
    };

    public static JxlQuantEncoding Identity(float[] x, float[] y, float[] b) => new()
    {
        Mode = JxlQuantEncodingMode.Id,
        IdWeights = [x, y, b]
    };

    public static JxlQuantEncoding Dct2(float[] x, float[] y, float[] b) => new()
    {
        Mode = JxlQuantEncodingMode.Dct2,
        Dct2Weights = [x, y, b]
    };

    public static JxlQuantEncoding Dct4(float[] x, float[] y, float[] b, float[][] mul) => new()
    {
        Mode = JxlQuantEncodingMode.Dct4,
        NumBands = x.Length,
        DistanceBands = [x, y, b],
        Dct4Multipliers = mul
    };

    public static JxlQuantEncoding Dct4x8(float[] x, float[] y, float[] b, float[] mul) => new()
    {
        Mode = JxlQuantEncodingMode.Dct4x8,
        NumBands = x.Length,
        DistanceBands = [x, y, b],
        Dct4x8Multipliers = mul
    };

    public static JxlQuantEncoding Afv(
        float[][] bands4x8, int numBands4x8,
        float[][] bands4x4, int numBands4x4,
        float[][] weights) => new()
    {
        Mode = JxlQuantEncodingMode.Afv,
        NumBands = numBands4x8,
        DistanceBands = bands4x8,
        NumBandsAfv4x4 = numBands4x4,
        DistanceBandsAfv4x4 = bands4x4,
        AfvWeights = weights
    };
}

/// <summary>
/// ISO/IEC 18181-1 §G.3.1 exact 17-table VarDCT dequantization matrices (matching libjxl v0.7.0 <c>quant_weights.cc</c>).
/// Produces both decoder matrices (<c>1 / weight</c>) and encoder inverse matrices (<c>weight</c> with LLF slots zeroed).
/// </summary>
internal sealed class JxlDequantMatrices
{
    public const int NumTables = 17;
    private const float AlmostZero = 1e-8f;
    private const float Sqrt2 = 1.41421356237f;

    /// <summary>Maps each of the 27 <see cref="JxlAcStrategyType"/> strategies to its shared table kind.</summary>
    public static readonly JxlQuantTableKind[] TableForStrategy =
    [
        JxlQuantTableKind.Dct,        JxlQuantTableKind.Identity,   JxlQuantTableKind.Dct2x2,
        JxlQuantTableKind.Dct4x4,     JxlQuantTableKind.Dct16x16,   JxlQuantTableKind.Dct32x32,
        JxlQuantTableKind.Dct8x16,    JxlQuantTableKind.Dct8x16,    JxlQuantTableKind.Dct8x32,
        JxlQuantTableKind.Dct8x32,    JxlQuantTableKind.Dct16x32,   JxlQuantTableKind.Dct16x32,
        JxlQuantTableKind.Dct4x8,     JxlQuantTableKind.Dct4x8,     JxlQuantTableKind.Afv0,
        JxlQuantTableKind.Afv0,       JxlQuantTableKind.Afv0,       JxlQuantTableKind.Afv0,
        JxlQuantTableKind.Dct64x64,   JxlQuantTableKind.Dct32x64,   JxlQuantTableKind.Dct32x64,
        JxlQuantTableKind.Dct128x128, JxlQuantTableKind.Dct64x128,  JxlQuantTableKind.Dct64x128,
        JxlQuantTableKind.Dct256x256, JxlQuantTableKind.Dct128x256, JxlQuantTableKind.Dct128x256
    ];

    /// <summary>Coefficient row block count (smaller dimension, matching libjxl CoefficientLayout).</summary>
    public static readonly int[] RequiredSizeX = [1, 1, 1, 1, 2, 4, 1, 1, 2, 1, 1, 8, 4, 16, 8, 32, 16];

    /// <summary>Coefficient column block count (larger dimension, matching libjxl CoefficientLayout).</summary>
    public static readonly int[] RequiredSizeY = [1, 1, 1, 1, 2, 4, 2, 4, 4, 1, 1, 8, 8, 16, 16, 32, 32];

    private static readonly float[] AfvFreqs =
    [
        0f, 0f, 0.8517778890324296f, 5.37778436506804f,
        0f, 0f, 4.734747904497923f, 5.449245381693219f,
        1.6598270267479331f, 4.0f, 7.275749096817861f, 10.423227632456525f,
        2.662932286148962f, 7.630657783650829f, 8.962388608184032f, 12.97166202570235f
    ];

    private static readonly JxlQuantEncoding[] DefaultLibrary = BuildDefaultLibrary();
    private static readonly float[][]?[] DefaultMatricesCache = new float[NumTables][][];
    private static readonly float[][]?[] DefaultInvMatricesCache = new float[NumTables][][];
    private static readonly object DefaultCacheLock = new();

    /// <summary>Shared read-only default dequantization matrices (all 17 canonical tables precomputed).</summary>
    public static JxlDequantMatrices Default { get; } = CreateDefault();

    private static JxlDequantMatrices CreateDefault()
    {
        var dq = new JxlDequantMatrices();
        for (int i = 0; i < NumTables; i++)
            dq.EnsureTableComputed(i);
        return dq;
    }

    private readonly JxlQuantEncoding[] _encodings = new JxlQuantEncoding[NumTables];
    private readonly float[][]?[] _matrices = new float[NumTables][][];
    private readonly float[][]?[] _invMatrices = new float[NumTables][][];

    public JxlDequantMatrices()
    {
        for (int i = 0; i < NumTables; i++)
            _encodings[i] = JxlQuantEncoding.Library(0);
    }

    /// <summary>Returns decoder dequantization matrix (<c>1 / weight</c>) for strategy &amp; XYB channel.</summary>
    public float[] Get(JxlAcStrategyType type, int channel)
    {
        int kind = (int)TableForStrategy[(int)type];
        EnsureTableComputed(kind);
        return _matrices[kind]![channel];
    }

    /// <summary>Returns encoder inverse quantization weights (<c>weight</c>, LLF zeroed) for strategy &amp; XYB channel.</summary>
    public float[] GetInv(JxlAcStrategyType type, int channel)
    {
        int kind = (int)TableForStrategy[(int)type];
        EnsureTableComputed(kind);
        return _invMatrices[kind]![channel];
    }

    /// <summary>Precomputes all tables referenced by the given 27-bit AC strategy mask.</summary>
    public bool EnsureComputed(uint acsMask)
    {
        for (int s = 0; s < JxlAcStrategyInfo.NumStrategies; s++)
        {
            if ((acsMask & (1u << s)) == 0) continue;
            int kind = (int)TableForStrategy[s];
            if (!TryComputeTable(kind))
                return false;
        }
        return true;
    }

    /// <summary>Precomputes all tables used by <paramref name="strategies"/> before parallel group decode.</summary>
    public void PrecomputeAllUsed(ReadOnlySpan<JxlAcStrategyType> strategies)
    {
        uint mask = 0;
        for (int i = 0; i < strategies.Length; i++)
            mask |= 1u << (int)strategies[i];
        _ = EnsureComputed(mask);
    }

    /// <summary>Decodes ISO/IEC 18181-1 §G.3.1 custom or default dequantization matrices.</summary>
    public static bool TryRead(ref JxlBitReader br, JxlMaTree? globalTree, int bitDepth, out JxlDequantMatrices dq)
    {
        bool allDefault = br.ReadBool();
        if (allDefault)
        {
            dq = Default;
            return !br.HasError;
        }

        dq = new JxlDequantMatrices();
        _ = bitDepth;
        for (int i = 0; i < NumTables; i++)
        {
            if (!TryDecodeEncoding(ref br, RequiredSizeX[i], RequiredSizeY[i], globalTree, out JxlQuantEncoding enc))
                return false;
            dq._encodings[i] = enc;
        }
        return !br.HasError;
    }

    private static bool TryDecodeEncoding(
        ref JxlBitReader br, int reqX, int reqY, JxlMaTree? globalTree, out JxlQuantEncoding enc)
    {
        enc = JxlQuantEncoding.Library(0);
        int reqSize = reqX * reqY;
        var mode = (JxlQuantEncodingMode)br.ReadBits(3);
        switch (mode)
        {
            case JxlQuantEncodingMode.Library:
                enc.Mode = JxlQuantEncodingMode.Library;
                enc.Predefined = 0; // kCeilLog2NumPredefinedTables == 0
                return !br.HasError;

            case JxlQuantEncodingMode.Id:
                if (reqSize != 1) return false;
                enc.Mode = JxlQuantEncodingMode.Id;
                for (int c = 0; c < 3; c++)
                {
                    for (int j = 0; j < 3; j++)
                    {
                        float v = br.ReadF16();
                        if (MathF.Abs(v) < AlmostZero) return false;
                        enc.IdWeights[c][j] = v * 64f;
                    }
                }
                return !br.HasError;

            case JxlQuantEncodingMode.Dct2:
                if (reqSize != 1) return false;
                enc.Mode = JxlQuantEncodingMode.Dct2;
                for (int c = 0; c < 3; c++)
                {
                    for (int j = 0; j < 6; j++)
                    {
                        float v = br.ReadF16();
                        if (MathF.Abs(v) < AlmostZero) return false;
                        enc.Dct2Weights[c][j] = v * 64f;
                    }
                }
                return !br.HasError;

            case JxlQuantEncodingMode.Dct4x8:
                if (reqSize != 1) return false;
                enc.Mode = JxlQuantEncodingMode.Dct4x8;
                for (int c = 0; c < 3; c++)
                {
                    float v = br.ReadF16();
                    if (MathF.Abs(v) < AlmostZero) return false;
                    enc.Dct4x8Multipliers[c] = v;
                }
                return TryDecodeDctParams(ref br, enc.DistanceBands, out enc.NumBands);

            case JxlQuantEncodingMode.Dct4:
                if (reqSize != 1) return false;
                enc.Mode = JxlQuantEncodingMode.Dct4;
                for (int c = 0; c < 3; c++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        float v = br.ReadF16();
                        if (MathF.Abs(v) < AlmostZero) return false;
                        enc.Dct4Multipliers[c][j] = v;
                    }
                }
                return TryDecodeDctParams(ref br, enc.DistanceBands, out enc.NumBands);

            case JxlQuantEncodingMode.Afv:
                if (reqSize != 1) return false;
                enc.Mode = JxlQuantEncodingMode.Afv;
                for (int c = 0; c < 3; c++)
                {
                    for (int j = 0; j < 9; j++)
                        enc.AfvWeights[c][j] = br.ReadF16();
                    for (int j = 0; j < 6; j++)
                        enc.AfvWeights[c][j] *= 64f;
                }
                return TryDecodeDctParams(ref br, enc.DistanceBands, out enc.NumBands)
                    && TryDecodeDctParams(ref br, enc.DistanceBandsAfv4x4, out enc.NumBandsAfv4x4);

            case JxlQuantEncodingMode.Dct:
                enc.Mode = JxlQuantEncodingMode.Dct;
                return TryDecodeDctParams(ref br, enc.DistanceBands, out enc.NumBands);

            case JxlQuantEncodingMode.Raw:
            {
                enc.Mode = JxlQuantEncodingMode.Raw;
                float den = br.ReadF16();
                if (den < AlmostZero) return false;
                enc.RawQTableDen = den;
                int pw = reqX * 8;
                int ph = reqY * 8;
                var qImg = JxlModularImage.Create(pw, ph, 8, 3);
                if (!JxlModularDecoder.TryDecodeStream(
                    ref br, qImg, 0, globalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
                    return false;
                JxlModularDecoder.ApplyInverseTransforms(qImg);
                int[] raw = new int[3 * pw * ph];
                for (int c = 0; c < 3; c++)
                {
                    for (int y = 0; y < ph; y++)
                    {
                        for (int x = 0; x < pw; x++)
                        {
                            int val = qImg.Channels[c].Get(x, y);
                            if (val <= 0) return false;
                            raw[(c * pw * ph) + (y * pw) + x] = val;
                        }
                    }
                }
                enc.RawQTable = raw;
                return !br.HasError;
            }

            default:
                return false;
        }
    }

    private static bool TryDecodeDctParams(ref JxlBitReader br, float[][] bands, out int numBands)
    {
        numBands = (int)br.ReadBits(4) + 1;
        for (int c = 0; c < 3; c++)
        {
            for (int i = 0; i < numBands; i++)
                bands[c][i] = br.ReadF16();
            if (bands[c][0] < AlmostZero) return false;
            bands[c][0] *= 64f;
        }
        return !br.HasError;
    }

    private void EnsureTableComputed(int kind)
    {
        if (_matrices[kind] is not null) return;
        if (!TryComputeTable(kind))
            throw new InvalidOperationException($"Invalid JPEG XL dequantization table for kind {kind}.");
    }

    private bool TryComputeTable(int kind)
    {
        if (_matrices[kind] is not null) return true;
        bool isDefault = _encodings[kind].Mode == JxlQuantEncodingMode.Library;
        if (isDefault)
        {
            float[][]? cached = Volatile.Read(ref DefaultMatricesCache[kind]);
            if (cached is not null)
            {
                _matrices[kind] = cached;
                _invMatrices[kind] = Volatile.Read(ref DefaultInvMatricesCache[kind]);
                return true;
            }
            lock (DefaultCacheLock)
            {
                cached = DefaultMatricesCache[kind];
                if (cached is not null)
                {
                    _matrices[kind] = cached;
                    _invMatrices[kind] = DefaultInvMatricesCache[kind];
                    return true;
                }
                if (!TryBuildTable(kind, DefaultLibrary[kind], out float[][] dqDef, out float[][] invDef))
                    return false;
                Volatile.Write(ref DefaultInvMatricesCache[kind], invDef);
                Volatile.Write(ref DefaultMatricesCache[kind], dqDef);
                _matrices[kind] = dqDef;
                _invMatrices[kind] = invDef;
                return true;
            }
        }

        if (!TryBuildTable(kind, _encodings[kind], out float[][] dq, out float[][] inv))
            return false;
        _matrices[kind] = dq;
        _invMatrices[kind] = inv;
        return true;
    }

    private static bool TryBuildTable(int kind, JxlQuantEncoding enc, out float[][] dq, out float[][] weights)
    {
        dq = [];
        int xs = RequiredSizeX[kind];
        int ys = RequiredSizeY[kind];
        int wrows = 8 * xs;
        int wcols = 8 * ys;
        int num = wrows * wcols;
        weights = [new float[num], new float[num], new float[num]];

        switch (enc.Mode)
        {
            case JxlQuantEncodingMode.Id:
                if (num != 64) return false;
                FillIdentityWeights(enc.IdWeights, weights);
                break;

            case JxlQuantEncodingMode.Dct2:
                if (num != 64) return false;
                FillDct2Weights(enc.Dct2Weights, weights);
                break;

            case JxlQuantEncodingMode.Dct4:
            {
                if (num != 64) return false;
                float[][] w4 = [new float[16], new float[16], new float[16]];
                if (!TryFillDctWeights(4, 4, enc.DistanceBands, enc.NumBands, w4)) return false;
                for (int c = 0; c < 3; c++)
                {
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                            weights[c][(y * 8) + x] = w4[c][((y >> 1) * 4) + (x >> 1)];
                    weights[c][1] /= enc.Dct4Multipliers[c][0];
                    weights[c][8] /= enc.Dct4Multipliers[c][0];
                    weights[c][9] /= enc.Dct4Multipliers[c][1];
                }
                break;
            }

            case JxlQuantEncodingMode.Dct4x8:
            {
                if (num != 64) return false;
                float[][] w48 = [new float[32], new float[32], new float[32]];
                if (!TryFillDctWeights(4, 8, enc.DistanceBands, enc.NumBands, w48)) return false;
                for (int c = 0; c < 3; c++)
                {
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                            weights[c][(y * 8) + x] = w48[c][((y >> 1) * 8) + x];
                    weights[c][8] /= enc.Dct4x8Multipliers[c];
                }
                break;
            }

            case JxlQuantEncodingMode.Dct:
                if (!TryFillDctWeights(wrows, wcols, enc.DistanceBands, enc.NumBands, weights)) return false;
                break;

            case JxlQuantEncodingMode.Raw:
                if (enc.RawQTable is null || enc.RawQTable.Length != 3 * num) return false;
                for (int c = 0; c < 3; c++)
                {
                    int off = c * num;
                    for (int i = 0; i < num; i++)
                        weights[c][i] = 1f / (enc.RawQTableDen * enc.RawQTable[off + i]);
                }
                break;

            case JxlQuantEncodingMode.Afv:
                if (num != 64) return false;
                if (!TryFillAfvWeights(enc, weights)) return false;
                break;

            default:
                return false;
        }

        dq = [new float[num], new float[num], new float[num]];
        for (int c = 0; c < 3; c++)
        {
            for (int i = 0; i < num; i++)
            {
                float w = weights[c][i];
                if (!float.IsFinite(w) || w < AlmostZero || w >= 1f / AlmostZero)
                    return false;
                dq[c][i] = 1f / w;
            }
            // Ensure lowest-frequency (DC/LLF) entries in encoder inverse table are zeroed.
            for (int y = 0; y < xs; y++)
                for (int x = 0; x < ys; x++)
                    weights[c][(y * 8 * ys) + x] = 0f;
        }

        return true;
    }

    private static void FillIdentityWeights(float[][] idWeights, float[][] weights)
    {
        for (int c = 0; c < 3; c++)
        {
            float[] dst = weights[c];
            Array.Fill(dst, idWeights[c][0]);
            dst[1] = idWeights[c][1];
            dst[8] = idWeights[c][1];
            dst[9] = idWeights[c][2];
        }
    }

    private static void FillDct2Weights(float[][] d2, float[][] weights)
    {
        for (int c = 0; c < 3; c++)
        {
            float[] dst = weights[c];
            dst[0] = 1f; // Unused LLF slot; keep finite so 1/w is valid
            dst[1] = d2[c][0];
            dst[8] = d2[c][0];
            dst[9] = d2[c][1];
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    dst[(y * 8) + x + 2] = d2[c][2];
                    dst[((y + 2) * 8) + x] = d2[c][2];
                    dst[((y + 2) * 8) + x + 2] = d2[c][3];
                }
            }
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    dst[(y * 8) + x + 4] = d2[c][4];
                    dst[((y + 4) * 8) + x] = d2[c][4];
                    dst[((y + 4) * 8) + x + 4] = d2[c][5];
                }
            }
        }
    }

    private static bool TryFillAfvWeights(JxlQuantEncoding enc, float[][] weights)
    {
        float[][] w48 = [new float[32], new float[32], new float[32]];
        float[][] w44 = [new float[16], new float[16], new float[16]];
        if (!TryFillDctWeights(4, 8, enc.DistanceBands, enc.NumBands, w48)) return false;
        if (!TryFillDctWeights(4, 4, enc.DistanceBandsAfv4x4, enc.NumBandsAfv4x4, w44)) return false;

        const float lo = 0.8517778890324296f;
        const float hi = 12.97166202570235f - lo + 1e-6f;
        Span<float> bands = stackalloc float[4];

        for (int c = 0; c < 3; c++)
        {
            bands[0] = enc.AfvWeights[c][5];
            if (bands[0] < AlmostZero) return false;
            for (int i = 1; i < 4; i++)
            {
                bands[i] = bands[i - 1] * Mult(enc.AfvWeights[c][i + 5]);
                if (bands[i] < AlmostZero) return false;
            }

            float[] dst = weights[c];
            dst[0] = 1f;
            dst[8] = enc.AfvWeights[c][0];   // (x=0, y=1)
            dst[1] = enc.AfvWeights[c][1];   // (x=1, y=0)
            dst[16] = enc.AfvWeights[c][2];  // (x=0, y=2)
            dst[2] = enc.AfvWeights[c][3];   // (x=2, y=0)
            dst[18] = enc.AfvWeights[c][4];  // (x=2, y=2)

            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    if (x < 2 && y < 2) continue;
                    dst[(2 * y * 8) + (2 * x)] = Interpolate(AfvFreqs[(y * 4) + x] - lo, hi, bands);
                }
            }
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    if (x == 0 && y == 0) continue;
                    dst[((2 * y + 1) * 8) + x] = w48[c][(y * 8) + x];
                }
            }
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    if (x == 0 && y == 0) continue;
                    dst[((2 * y) * 8) + (2 * x) + 1] = w44[c][(y * 4) + x];
                }
            }
        }
        return true;
    }

    private static bool TryFillDctWeights(int rows, int cols, float[][] distanceBands, int numBands, float[][] dst)
    {
        Span<float> bands = stackalloc float[17];
        float scale = (numBands - 1) / (Sqrt2 + 1e-6f);
        float rcpCol = scale / (cols - 1);
        float rcpRow = scale / (rows - 1);

        for (int c = 0; c < 3; c++)
        {
            bands[0] = distanceBands[c][0];
            if (bands[0] < AlmostZero) return false;
            for (int i = 1; i < numBands; i++)
            {
                bands[i] = bands[i - 1] * Mult(distanceBands[c][i]);
                if (bands[i] < AlmostZero) return false;
            }

            float[] plane = dst[c];
            for (int y = 0; y < rows; y++)
            {
                float dy = y * rcpRow;
                float dy2 = dy * dy;
                int rowOff = y * cols;
                for (int x = 0; x < cols; x++)
                {
                    float dx = x * rcpCol;
                    float scaledDist = MathF.Sqrt(MathF.FusedMultiplyAdd(dx, dx, dy2));
                    plane[rowOff + x] = numBands == 1
                        ? bands[0]
                        : InterpolateScaled(scaledDist, bands[..numBands]);
                }
            }
        }
        return true;
    }

    private static float Mult(float v) => v > 0f ? 1f + v : 1f / (1f - v);

    private static float Interpolate(float pos, float max, ReadOnlySpan<float> array)
    {
        float scaledPos = pos * (array.Length - 1) / max;
        return InterpolateScaled(scaledPos, array);
    }

    private static float InterpolateScaled(float scaledPos, ReadOnlySpan<float> array)
    {
        int idx = Math.Clamp((int)scaledPos, 0, array.Length - 2);
        float a = array[idx];
        float b = array[idx + 1];
        return a * JxlFastMath.FastPowf(b / a, scaledPos - idx);
    }

    private static JxlQuantEncoding[] BuildDefaultLibrary()
    {
        var dct4x8 = JxlQuantEncoding.Dct4x8(
            [2198.050556016380522f, -0.96269623020744692f, -0.76194253026666783f, -0.6551140670773547f],
            [764.3655248643528689f, -0.92630200888366945f, -0.9675229603596517f, -0.27845290869168118f],
            [527.107573587542228f, -1.4594385811273854f, -1.450082094097871593f, -1.5843722511996204f],
            [1.0f, 1.0f, 1.0f]);

        var dct4x4 = JxlQuantEncoding.Dct4(
            [2200.0f, 0.0f, 0.0f, 0.0f],
            [392.0f, 0.0f, 0.0f, 0.0f],
            [112.0f, -0.25f, -0.25f, -0.5f],
            [[1.0f, 1.0f], [1.0f, 1.0f], [1.0f, 1.0f]]);

        static JxlQuantEncoding LargeSquare(float mul) => JxlQuantEncoding.Dct(
            [mul * 26629.073922049845f, -1.025f, -0.78f, -0.65012f, -0.19041574084286472f, -0.20819395464f, -0.421064f, -0.32733845535848671f],
            [mul * 9311.3238710010046f, -0.3041958212306401f, -0.3633036457487539f, -0.35660379990111464f, -0.3443074455424403f, -0.33699592683512467f, -0.30180866526242109f, -0.27321683125358037f],
            [mul * 4992.2486445538634f, -1.2f, -1.2f, -0.8f, -0.7f, -0.7f, -0.4f, -0.5f]);

        static JxlQuantEncoding LargeRect(float mul) => JxlQuantEncoding.Dct(
            [mul * 23629.073922049845f, -1.025f, -0.78f, -0.65012f, -0.19041574084286472f, -0.20819395464f, -0.421064f, -0.32733845535848671f],
            [mul * 8611.3238710010046f, -0.3041958212306401f, -0.3633036457487539f, -0.35660379990111464f, -0.3443074455424403f, -0.33699592683512467f, -0.30180866526242109f, -0.27321683125358037f],
            [mul * 4492.2486445538634f, -1.2f, -1.2f, -0.8f, -0.7f, -0.7f, -0.4f, -0.5f]);

        return
        [
            // 0: DCT8
            JxlQuantEncoding.Dct(
                [3150.0f, 0.0f, -0.4f, -0.4f, -0.4f, -2.0f],
                [560.0f, 0.0f, -0.3f, -0.3f, -0.3f, -0.3f],
                [512.0f, -2.0f, -1.0f, 0.0f, -1.0f, -2.0f]),
            // 1: IDENTITY (Hornuss)
            JxlQuantEncoding.Identity(
                [280.0f, 3160.0f, 3160.0f],
                [60.0f, 864.0f, 864.0f],
                [18.0f, 200.0f, 200.0f]),
            // 2: DCT2X2
            JxlQuantEncoding.Dct2(
                [3840.0f, 2560.0f, 1280.0f, 640.0f, 480.0f, 300.0f],
                [960.0f, 640.0f, 320.0f, 180.0f, 140.0f, 120.0f],
                [640.0f, 320.0f, 128.0f, 64.0f, 32.0f, 16.0f]),
            // 3: DCT4X4
            dct4x4,
            // 4: DCT16X16
            JxlQuantEncoding.Dct(
                [8996.8725711814115328f, -1.3000777393353804f, -0.49424529824571225f, -0.439093774457103443f, -0.6350101832695744f, -0.90177264050827612f, -1.6162099239887414f],
                [3191.48366296844234752f, -0.67424582104194355f, -0.80745813428471001f, -0.44925837484843441f, -0.35865440981033403f, -0.31322389111877305f, -0.37615025315725483f],
                [1157.50408145487200256f, -2.0531423165804414f, -1.4f, -0.50687130033378396f, -0.42708730624733904f, -1.4856834539296244f, -4.9209142884401604f]),
            // 5: DCT32X32
            JxlQuantEncoding.Dct(
                [15718.40830982518931456f, -1.025f, -0.98f, -0.9012f, -0.4f, -0.48819395464f, -0.421064f, -0.27f],
                [7305.7636810695983104f, -0.8041958212306401f, -0.7633036457487539f, -0.55660379990111464f, -0.49785304658857626f, -0.43699592683512467f, -0.40180866526242109f, -0.27321683125358037f],
                [3803.53173721215041536f, -3.060733579805728f, -2.0413270132490346f, -2.0235650159727417f, -0.5495389509954993f, -0.4f, -0.4f, -0.3f]),
            // 6: DCT8X16 (and DCT16X8)
            JxlQuantEncoding.Dct(
                [7240.7734393502f, -0.7f, -0.7f, -0.2f, -0.2f, -0.2f, -0.5f],
                [1448.15468787004f, -0.5f, -0.5f, -0.5f, -0.2f, -0.2f, -0.2f],
                [506.854140754517f, -1.4f, -0.2f, -0.5f, -0.5f, -1.5f, -3.6f]),
            // 7: DCT8X32 (and DCT32X8)
            JxlQuantEncoding.Dct(
                [16283.2494710648897f, -1.7812845336559429f, -1.6309059012653515f, -1.0382179034313539f, -0.85f, -0.7f, -0.9f, -1.2360638576849587f],
                [5089.15750884921511936f, -0.320049391452786891f, -0.35362849922161446f, -0.30340000000000003f, -0.61f, -0.5f, -0.5f, -0.6f],
                [3397.77603275308720128f, -0.321327362693153371f, -0.34507619223117997f, -0.70340000000000003f, -0.9f, -1.0f, -1.0f, -1.1754605576265209f]),
            // 8: DCT16X32 (and DCT32X16)
            JxlQuantEncoding.Dct(
                [13844.97076442300573f, -0.97113799999999995f, -0.658f, -0.42026f, -0.22712f, -0.2206f, -0.226f, -0.6f],
                [4798.964084220744293f, -0.61125308982767057f, -0.83770786552491361f, -0.79014862079498627f, -0.2692727459704829f, -0.38272769465388551f, -0.22924222653091453f, -0.20719098826199578f],
                [1807.236946760964614f, -1.2f, -1.2f, -0.7f, -0.7f, -0.7f, -0.4f, -0.5f]),
            // 9: DCT4X8 (and DCT8X4)
            dct4x8,
            // 10: AFV0..3
            JxlQuantEncoding.Afv(
                dct4x8.DistanceBands, 4,
                dct4x4.DistanceBands, 4,
                [
                    [3072.0f, 3072.0f, 256.0f, 256.0f, 256.0f, 414.0f, 0.0f, 0.0f, 0.0f],
                    [1024.0f, 1024.0f, 50.0f, 50.0f, 50.0f, 58.0f, 0.0f, 0.0f, 0.0f],
                    [384.0f, 384.0f, 12.0f, 12.0f, 12.0f, 22.0f, -0.25f, -0.25f, -0.25f]
                ]),
            // 11..16: Large DCTs
            LargeSquare(0.9f),
            LargeRect(0.65f),
            LargeSquare(1.8f),
            LargeRect(1.3f),
            LargeSquare(3.6f),
            LargeRect(2.6f)
        ];
    }
}
