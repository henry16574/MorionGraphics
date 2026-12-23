using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §G.2.1 Quantizer parameters.</summary>
internal sealed class JxlQuantizer
{
    public uint GlobalScale = 1;
    public uint QuantDc = 16;

    public float InvGlobalScale => 65536f / Math.Max(1u, GlobalScale);
    public float ScaleDc => (1f / Math.Max(1u, QuantDc)) * InvGlobalScale;

    public static bool TryRead(ref JxlBitReader br, out JxlQuantizer q)
    {
        q = new JxlQuantizer
        {
            GlobalScale = br.ReadU32(1, 11, 2049, 11, 4097, 12, 8193, 16),
            QuantDc = br.ReadU32(16, 0, 1, 5, 1, 8, 1, 16)
        };
        return q.GlobalScale > 0 && q.QuantDc > 0 && !br.HasError;
    }

    public void Write(JxlBitWriter bw)
    {
        bw.WriteU32(GlobalScale, 1, 11, 2049, 11, 4097, 12, 8193, 16);
        bw.WriteU32(QuantDc, 16, 0, 1, 5, 1, 8, 1, 16);
    }
}

/// <summary>ISO/IEC 18181-1 §G.2.2 LfChannelDequantization.</summary>
internal sealed class JxlLfChannelDequant
{
    public float[] DcQuant = [1f / 4096f, 1f / 512f, 1f / 256f];

    public static bool TryRead(ref JxlBitReader br, out JxlLfChannelDequant d)
    {
        d = new JxlLfChannelDequant();
        bool allDefault = br.ReadBool();
        if (allDefault)
        {
            d.DcQuant = [1f / 4096f, 1f / 512f, 1f / 256f];
            return !br.HasError;
        }
        for (int c = 0; c < 3; c++)
        {
            d.DcQuant[c] = br.ReadF16() * (1f / 128f);
            if (d.DcQuant[c] < 1e-8f) return false;
        }
        return !br.HasError;
    }
}

/// <summary>ISO/IEC 18181-1 §G.2.3 HfBlockCtx (exact libjxl <c>ac_context.h</c> indexing).</summary>
internal sealed class JxlBlockCtxMap
{
    public int[] DcThresholdsX = [];
    public int[] DcThresholdsY = [];
    public int[] DcThresholdsB = [];
    public uint[] QfThresholds = [];
    public byte[] CtxMap = new byte[3 * 13];
    public int NumDcCtxs = 1;
    public int NumClusters = 15;

    public static bool TryRead(ref JxlBitReader br, out JxlBlockCtxMap map)
    {
        map = new JxlBlockCtxMap();
        bool isDefault = br.ReadBool();
        if (isDefault)
        {
            map.DcThresholdsX = [];
            map.DcThresholdsY = [];
            map.DcThresholdsB = [];
            map.QfThresholds = [];
            map.NumDcCtxs = 1;
            map.NumClusters = 15;
            map.CtxMap =
            [
                0, 1, 2, 2, 3, 3, 4, 5, 6, 6, 6, 6, 6,
                7, 8, 9, 9, 10, 11, 12, 13, 14, 14, 14, 14, 14,
                7, 8, 9, 9, 10, 11, 12, 13, 14, 14, 14, 14, 14
            ];
            return !br.HasError;
        }

        map.NumDcCtxs = 1;
        for (int i = 0; i < 3; i++)
        {
            int n = (int)br.ReadBits(4);
            int[] thr = new int[n];
            map.NumDcCtxs *= n + 1;
            for (int j = 0; j < n; j++)
                thr[j] = JxlMath.UnpackSigned(br.ReadU32(0, 0, 1, 4, 17, 8, 273, 16));
            if (i == 0) map.DcThresholdsX = thr;
            else if (i == 1) map.DcThresholdsY = thr;
            else map.DcThresholdsB = thr;
        }

        int qfN = (int)br.ReadBits(4);
        map.QfThresholds = new uint[qfN];
        for (int j = 0; j < qfN; j++)
            map.QfThresholds[j] = br.ReadU32(1, 0, 2, 2, 6, 3, 14, 8) + 1;

        if (map.NumDcCtxs * (qfN + 1) > 64) return false;
        int totalEntries = 3 * 13 * map.NumDcCtxs * (qfN + 1);
        if (!JxlEntropyCode.TryDecodeContextMap(totalEntries, ref br, out map.CtxMap, out map.NumClusters))
            return false;
        return map.NumClusters <= 16 && !br.HasError;
    }

    /// <summary>Computes quantized DC bucket matching libjxl <c>compressed_dc.cc</c> (X → B → Y order).</summary>
    public byte ComputeDcBucket(int qx, int qy, int qb)
    {
        if (NumDcCtxs <= 1) return 0;
        int bucket = Bucket(qx, DcThresholdsX);
        bucket = (bucket * (DcThresholdsB.Length + 1)) + Bucket(qb, DcThresholdsB);
        bucket = (bucket * (DcThresholdsY.Length + 1)) + Bucket(qy, DcThresholdsY);
        return (byte)bucket;
    }

    /// <summary>
    /// Computes block context matching libjxl <c>BlockCtxMap::Context</c> (<c>ac_context.h</c>).
    /// <paramref name="streamCh"/> is <c>0=Y, 1=X, 2=B</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Context(int dcBucket, int qf, int order, int streamCh)
    {
        int qfIdx = 0;
        for (int i = 0; i < QfThresholds.Length; i++)
            if ((uint)qf > QfThresholds[i]) qfIdx++;
        int idx = (((streamCh * 13) + order) * (QfThresholds.Length + 1) + qfIdx) * NumDcCtxs + dcBucket;
        if ((uint)idx >= (uint)CtxMap.Length) return 0;
        return CtxMap[idx];
    }

    // ISO/IEC 18181-1 §G.3.2 AC coefficient entropy context tables (458 = 2 × 229 zero-density contexts).
    private static readonly byte[] CoeffFreqContext =
    [
        0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
        15, 15, 16, 16, 17, 17, 18, 18, 19, 19, 20, 20, 21, 21, 22, 22,
        23, 23, 23, 23, 24, 24, 24, 24, 25, 25, 25, 25, 26, 26, 26, 26,
        27, 27, 27, 27, 28, 28, 28, 28, 29, 29, 29, 29, 30, 30, 30, 30
    ];

    private static readonly byte[] CoeffNumNonzeroContext =
    [
        0, 0, 31, 62, 62, 93, 93, 93, 93, 123, 123, 123, 123, 152, 152, 152,
        152, 152, 152, 152, 152, 180, 180, 180, 180, 180, 180, 180, 180, 180, 180, 180,
        180, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206,
        206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int NonZeroContext(int predicted, int blockCtx, int numClusters)
    {
        int p = JxlMath.Clamp(predicted, 0, 64);
        int bucket = p < 8 ? p : 4 + (p >> 1);
        return blockCtx + (numClusters * bucket);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ZeroDensityContext(int nonzerosLeft, int k, int coveredBlocks, int log2Covered, int prev)
    {
        int n = JxlMath.Clamp((nonzerosLeft + coveredBlocks - 1) >> log2Covered, 1, 63);
        int kk = JxlMath.Clamp(k >> log2Covered, 1, 63);
        return ((CoeffNumNonzeroContext[n] + CoeffFreqContext[kk]) * 2) + prev;
    }

    private static int Bucket(int v, int[] thresholds)
    {
        int b = 0;
        for (int i = 0; i < thresholds.Length; i++)
            if (v > thresholds[i]) b++;
        return b;
    }
}

/// <summary>ISO/IEC 18181-1 §G.2.4 ColorCorrelationMap (CfL).</summary>
internal sealed class JxlColorCorrelationMap
{
    public const int ColorTileDimInBlocks = 8;
    public int ColorFactor = 84;
    public float BaseCorrelationX;
    public float BaseCorrelationB = 1.0f;
    public int YToXDc;
    public int YToBDc;

    public static bool TryRead(ref JxlBitReader br, out JxlColorCorrelationMap cfl)
    {
        cfl = new JxlColorCorrelationMap();
        if (br.ReadBool()) return !br.HasError; // all_default
        cfl.ColorFactor = (int)br.ReadU32(84, 0, 256, 0, 2, 8, 258, 16);
        cfl.BaseCorrelationX = br.ReadF16();
        cfl.BaseCorrelationB = br.ReadF16();
        cfl.YToXDc = (int)br.ReadBits(8) - 128;
        cfl.YToBDc = (int)br.ReadBits(8) - 128;
        return !br.HasError;
    }

    public float YToX(int mapVal) => BaseCorrelationX + (mapVal / (float)Math.Max(1, ColorFactor));
    public float YToB(int mapVal) => BaseCorrelationB + (mapVal / (float)Math.Max(1, ColorFactor));
}

/// <summary>Decoded LF global state shared across LF and HF groups of a VarDCT frame.</summary>
internal sealed class JxlLfGlobal
{
    public JxlQuantizer Quantizer = new();
    public JxlLfChannelDequant LfDequant = new();
    public JxlBlockCtxMap BlockCtxMap = new();
    public JxlColorCorrelationMap ColorCorrelation = new();
    public bool GlobalModularHasTree;
    public JxlMaTree? GlobalTree;
    public JxlModularImage GlobalModular = new();

    public static bool TryRead(JxlFrameHeader fh, JxlImageMetadata meta, ref JxlBitReader br, out JxlLfGlobal lfGlobal)
    {
        lfGlobal = new JxlLfGlobal();
        if (!JxlRestorationAndColor.SkipOptionalLfGlobal(ref br, fh))
            return false;

        if (!JxlLfChannelDequant.TryRead(ref br, out lfGlobal.LfDequant))
            return false;

        if (fh.Encoding == JxlFrameEncoding.VarDct)
        {
            if (!JxlQuantizer.TryRead(ref br, out lfGlobal.Quantizer)) return false;
            if (!JxlBlockCtxMap.TryRead(ref br, out lfGlobal.BlockCtxMap)) return false;
            if (!JxlColorCorrelationMap.TryRead(ref br, out lfGlobal.ColorCorrelation)) return false;
        }

        lfGlobal.GlobalModularHasTree = br.ReadBool();
        if (lfGlobal.GlobalModularHasTree)
        {
            if (!JxlMaTree.TryDecode(ref br, out lfGlobal.GlobalTree))
                return false;
        }

        int w = fh.EncodedWidth;
        int h = fh.EncodedHeight;
        int numCh = fh.Encoding == JxlFrameEncoding.VarDct ? 0 : meta.ColorChannelCount;
        lfGlobal.GlobalModular = JxlModularImage.Create(w, h, meta.BitsPerSample, numCh);
        for (int i = 0; i < meta.ExtraChannels.Count; i++)
        {
            int ew = JxlMath.DivCeil(fh.FrameWidth, fh.EcUpsampling[i]);
            int eh = JxlMath.DivCeil(fh.FrameHeight, fh.EcUpsampling[i]);
            int shift = meta.ExtraChannels[i].DimShift;
            ew = JxlMath.DivCeil(ew, 1 << shift);
            eh = JxlMath.DivCeil(eh, 1 << shift);
            lfGlobal.GlobalModular.Channels.Add(new JxlModularChannel(ew, eh, shift, shift));
        }

        if (lfGlobal.GlobalModular.Channels.Count > 0)
        {
            if (!JxlModularDecoder.TryDecodeStream(
                ref br, lfGlobal.GlobalModular, 0, lfGlobal.GlobalTree,
                decodeGroupHeader: true, decodeGlobalOnly: true, maxPixelsPerGroup: fh.GroupDim))
            {
                return false;
            }
        }

        return !br.HasError;
    }
}

/// <summary>ISO/IEC 18181-1 §G.2.5 HfGlobal (dequant matrices, coeff orders, pass histograms).</summary>
internal sealed class JxlHfGlobal
{
    public JxlDequantMatrices DequantMatrices = new();
    public int NumHfPresets = 1;
    public int[][][][] CoeffOrders = []; // [pass][orderIdx][channel][coeffIdx]
    public JxlEntropyCode[] PassCodes = [];

    public static bool TryRead(
        JxlFrameHeader fh, JxlImageMetadata meta, JxlLfGlobal lfGlobal, ref JxlBitReader br, out JxlHfGlobal hfGlobal)
    {
        hfGlobal = new JxlHfGlobal();
        if (!JxlDequantMatrices.TryRead(ref br, lfGlobal.GlobalTree, meta.BitsPerSample, out hfGlobal.DequantMatrices))
            return false;

        int histoBits = JxlMath.CeilLog2NonZero(fh.NumGroups);
        hfGlobal.NumHfPresets = (histoBits > 0 ? (int)br.ReadBits(histoBits) : 0) + 1;

        int numPasses = fh.NumPasses;
        hfGlobal.CoeffOrders = new int[numPasses][][][];
        hfGlobal.PassCodes = new JxlEntropyCode[numPasses];

        for (int p = 0; p < numPasses; p++)
        {
            uint usedOrders = br.ReadU32(0x5F, 0, 0x13, 0, 0, 0, 0, 13);
            hfGlobal.CoeffOrders[p] = new int[13][][];
            JxlSymbolReader? orderReader = null;
            try
            {
                if (usedOrders != 0)
                {
                    if (!JxlEntropyCode.TryDecode(8, ref br, out JxlEntropyCode orderCode))
                        return false;
                    orderReader = new JxlSymbolReader(orderCode, ref br);
                }

                for (int o = 0; o < 13; o++)
                {
                    int[] natural = JxlVarDctDct.GetNaturalCoeffOrder(o);
                    bool isPermuted = ((usedOrders >> o) & 1u) != 0 && orderReader is not null;
                    hfGlobal.CoeffOrders[p][o] = new int[3][];
                    if (!isPermuted)
                    {
                        hfGlobal.CoeffOrders[p][o][0] = natural;
                        hfGlobal.CoeffOrders[p][o][1] = natural;
                        hfGlobal.CoeffOrders[p][o][2] = natural;
                        continue;
                    }

                    int skip = OrderSkip(o);
                    for (int c = 0; c < 3; c++)
                    {
                        if (!TryApplyPermutation(ref br, orderReader!, natural, skip, out int[] order))
                            return false;
                        hfGlobal.CoeffOrders[p][o][c] = order;
                    }
                }

                if (orderReader is not null && !orderReader.CheckFinalState())
                    return false;
            }
            finally
            {
                orderReader?.Dispose();
            }

            int numAcCtxs = hfGlobal.NumHfPresets * lfGlobal.BlockCtxMap.NumClusters * 495;
            if (!JxlEntropyCode.TryDecode(Math.Max(1, numAcCtxs), ref br, out hfGlobal.PassCodes[p]))
                return false;
        }

        return !br.HasError;
    }

    private static bool TryApplyPermutation(ref JxlBitReader br, JxlSymbolReader reader, int[] natural, int skip, out int[] order)
    {
        order = natural;
        int size = natural.Length;
        int end = (int)reader.ReadHybridUint(Math.Min(7, JxlMath.CeilLog2NonZero(size + 1)), ref br);
        if (end > size - skip) return false;
        if (end == 0) return true;

        order = (int[])natural.Clone();
        int[] lehmer = ArrayPool<int>.Shared.Rent(size);
        int[] src = ArrayPool<int>.Shared.Rent(size);
        int[] bit = ArrayPool<int>.Shared.Rent(size + 1);
        try
        {
            Array.Clear(lehmer, 0, skip);
            Array.Clear(lehmer, skip + end, size - (skip + end));
            for (int i = skip; i < skip + end; i++)
            {
                int ctx = Math.Min(7, JxlMath.CeilLog2NonZero((i > skip ? lehmer[i - 1] : 0) + 1));
                uint v = reader.ReadHybridUint(ctx, ref br);
                if (v >= (uint)(size - i)) return false;
                lehmer[i] = (int)v;
            }

            Array.Copy(order, src, size);

            // Build Fenwick tree (1-based) in O(N) representing available indices.
            bit[0] = 0;
            for (int i = 1; i <= size; i++)
                bit[i] = i & -i;

            int maxPow2 = 1;
            while ((maxPow2 << 1) <= size) maxPow2 <<= 1;

            for (int i = 0; i < size; i++)
            {
                int target = lehmer[i] + 1;
                int pos = 0;
                for (int step = maxPow2; step > 0; step >>= 1)
                {
                    int next = pos + step;
                    if (next <= size && bit[next] < target)
                    {
                        target -= bit[next];
                        pos = next;
                    }
                }
                int idx = pos + 1;
                order[i] = src[idx - 1];
                for (int j = idx; j <= size; j += j & -j)
                    bit[j]--;
            }
            return !br.HasError;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(bit);
            ArrayPool<int>.Shared.Return(src);
            ArrayPool<int>.Shared.Return(lehmer);
        }
    }

    private static int OrderSkip(int orderIdx) => orderIdx switch
    {
        0 or 1 => 1,
        2 => 4,
        3 => 16,
        4 => 2,
        5 => 4,
        6 => 8,
        7 => 64,
        8 => 32,
        9 => 256,
        10 => 128,
        11 => 1024,
        _ => 512
    };
}
