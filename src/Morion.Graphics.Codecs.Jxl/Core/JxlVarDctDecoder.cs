using System.Buffers;
using System.Runtime.CompilerServices;

using Morion.Graphics;
namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §G VarDCT LF/HF group decoder producing reconstructed XYB float planes.</summary>
internal sealed partial class JxlVarDctFrameDecoder
{
    private const float EpfInvSigmaNum = -1.1715728752538099024f;
    private const float DcSmoothW1 = 0.20345139757231578f;
    private const float DcSmoothW2 = 0.0334829185968739f;
    private const float DcSmoothW0 = 1.0f - (4.0f * (DcSmoothW1 + DcSmoothW2));

    public static bool TryDecodeVarDctFrame(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        ReadOnlyMemory<byte> frameSectionData,
        JxlToc toc,
        out float[][] xybPlanes,
        out float[]? alphaPlane,
        out float[] sigmaMap,
        out string? error)
    {
        xybPlanes = [];
        alphaPlane = null;
        sigmaMap = [];
        error = null;

        int encW = fh.EncodedWidth;
        int encH = fh.EncodedHeight;
        int xBlocks = JxlMath.DivCeil(encW, 8);
        int yBlocks = JxlMath.DivCeil(encH, 8);
        int padW = xBlocks * 8;
        int padH = yBlocks * 8;

        int blockCount = xBlocks * yBlocks;
        int padLen = padW * padH;
        float[] p0 = ArrayPool<float>.Shared.Rent(padLen);
        float[] p1 = ArrayPool<float>.Shared.Rent(padLen);
        float[] p2 = ArrayPool<float>.Shared.Rent(padLen);
        xybPlanes = [p0, p1, p2];
        sigmaMap = ArrayPool<float>.Shared.Rent(blockCount);
        Array.Fill(sigmaMap, -4.0f, 0, blockCount);
        bool keepOutputs = false;

        float[] dc0 = ArrayPool<float>.Shared.Rent(blockCount);
        float[] dc1 = ArrayPool<float>.Shared.Rent(blockCount);
        float[] dc2 = ArrayPool<float>.Shared.Rent(blockCount);
        float[][] dc = [dc0, dc1, dc2];
        byte[] quantDcBucket = ArrayPool<byte>.Shared.Rent(blockCount);
        JxlAcStrategyType[] acStrategies = ArrayPool<JxlAcStrategyType>.Shared.Rent(blockCount);
        int[] rawQuant = ArrayPool<int>.Shared.Rent(blockCount);
        int[] epfSharpness = ArrayPool<int>.Shared.Rent(blockCount);
        int cflW = JxlMath.DivCeil(xBlocks, JxlColorCorrelationMap.ColorTileDimInBlocks);
        int cflH = JxlMath.DivCeil(yBlocks, JxlColorCorrelationMap.ColorTileDimInBlocks);
        int cflLen = cflW * cflH;
        int[] yToXMap = ArrayPool<int>.Shared.Rent(cflLen);
        int[] yToBMap = ArrayPool<int>.Shared.Rent(cflLen);
        JxlLfGlobal? lfGlobalObj = null;
        JxlHfGlobal? hfGlobalObj = null;

        try
        {
            Array.Clear(dc0, 0, blockCount);
            Array.Clear(dc1, 0, blockCount);
            Array.Clear(dc2, 0, blockCount);
            Array.Clear(quantDcBucket, 0, blockCount);
            Array.Clear(acStrategies, 0, blockCount);
            Array.Fill(rawQuant, 1, 0, blockCount);
            Array.Clear(epfSharpness, 0, blockCount);
            Array.Clear(yToXMap, 0, cflLen);
            Array.Clear(yToBMap, 0, cflLen);

            bool singleSection = fh.NumPasses == 1 && fh.NumGroups == 1;
            var lfGlobalBr = new JxlBitReader(frameSectionData.Span.Slice(toc.Offsets[0], toc.Sizes[0]));

            if (!JxlLfGlobal.TryRead(fh, meta, ref lfGlobalBr, out JxlLfGlobal lfGlobal))
            {
                error = "JXL_VARDCT_LFGLOBAL_FAILED: Failed to parse VarDCT LfGlobal header/stream.";
                return false;
            }
            lfGlobalObj = lfGlobal;

            for (int lgIdx = 0; lgIdx < fh.NumLfGroups; lgIdx++)
            {
                int lgx = lgIdx % fh.NumLfGroupsX;
                int lgy = lgIdx / fh.NumLfGroupsX;
                int bx0 = lgx * (fh.LfGroupDim >> 3);
                int by0 = lgy * (fh.LfGroupDim >> 3);
                int bw = Math.Min(fh.LfGroupDim >> 3, xBlocks - bx0);
                int bh = Math.Min(fh.LfGroupDim >> 3, yBlocks - by0);

                JxlBitReader lgBr = singleSection
                    ? lfGlobalBr
                    : new JxlBitReader(frameSectionData.Span.Slice(toc.Offsets[fh.LfGroupSection(lgIdx)], toc.Sizes[fh.LfGroupSection(lgIdx)]));

                if (!TryDecodeLfGroup(
                    ref lgBr, fh, lfGlobal, lgIdx, bx0, by0, bw, bh, xBlocks,
                    dc, quantDcBucket, acStrategies, rawQuant, epfSharpness, yToXMap, yToBMap, cflW, cflLen))
                {
                    error = $"JXL_VARDCT_LFGROUP_FAILED: Failed to decode LF group {lgIdx}.";
                    return false;
                }
                if (singleSection) lfGlobalBr = lgBr;
            }

            // ISO/IEC 18181-1 §G.4.1 / libjxl AdaptiveDCSmoothing (between LF and HF groups).
            if (!fh.SkipAdaptiveLfSmoothing && !fh.UseDcFrame)
            {
                float sDc = lfGlobal.Quantizer.ScaleDc;
                float[] dq = lfGlobal.LfDequant.DcQuant;
                AdaptiveDcSmoothing(dc, xBlocks, yBlocks, sDc * dq[0], sDc * dq[1], sDc * dq[2]);
            }

            // Exact libjxl epf.cc ComputeSigma: sigmaMap holds negative inv_sigma (1 / sigma).
            if (fh.RestorationFilter.EpfIters > 0)
            {
                float quantScale = lfGlobal.Quantizer.GlobalScale / 65536f;
                float[] sharpLut = fh.RestorationFilter.EpfSharpLut;
                float quantMul = fh.RestorationFilter.EpfQuantMul;
                for (int i = 0; i < blockCount; i++)
                {
                    float sigmaQuant = quantMul / (quantScale * Math.Max(1, rawQuant[i]) * EpfInvSigmaNum);
                    float sharp = sharpLut[JxlMath.Clamp(epfSharpness[i], 0, 7)];
                    float sigma = MathF.Min(-1e-4f, sigmaQuant * sharp);
                    sigmaMap[i] = 1.0f / sigma;
                }
            }

            JxlBitReader hgBr = singleSection
                ? lfGlobalBr
                : new JxlBitReader(frameSectionData.Span.Slice(toc.Offsets[fh.HfGlobalSection], toc.Sizes[fh.HfGlobalSection]));

            if (!JxlHfGlobal.TryRead(fh, meta, lfGlobal, ref hgBr, out JxlHfGlobal hfGlobal))
            {
                error = "JXL_VARDCT_HFGLOBAL_FAILED: Failed to parse VarDCT HfGlobal section.";
                return false;
            }
            hfGlobalObj = hfGlobal;
            if (singleSection) lfGlobalBr = hgBr;

            // Precompute all used dequant matrices BEFORE entering parallel HF group decoding.
            hfGlobal.DequantMatrices.PrecomputeAllUsed(acStrategies.AsSpan(0, blockCount));

            float xDmMul = MathF.Pow(0.8f, fh.XqmScale - 2);
            float bDmMul = MathF.Pow(0.8f, fh.BqmScale - 2);
            float[] quantBiases = meta.OpsinInverseMatrix.QuantBias;
            bool hasMultiGroupExtra = !singleSection && lfGlobal.GlobalModular.Channels.Count > 0 && HasLargeExtraChannel(lfGlobal.GlobalModular, fh.GroupDim);
            bool useFusedOnePass = fh.NumPasses == 1 && !hfGlobal.PassCodes[0].Lz77Enabled;

            // Decode HF groups (parallel when opted in and multiple independent sections exist).
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && !singleSection && fh.NumGroups > 1 && Environment.ProcessorCount > 1)
            {
                string? parallelErr = DecodeHfGroupsParallel(
                    fh, meta, lfGlobal, hfGlobal, frameSectionData, toc,
                    xBlocks, yBlocks, padW, xDmMul, bDmMul, quantBiases,
                    dc, quantDcBucket, acStrategies, rawQuant, yToXMap, yToBMap, cflW, cflLen,
                    xybPlanes, hasMultiGroupExtra, useFusedOnePass);
                if (parallelErr is not null)
                {
                    error = parallelErr;
                    return false;
                }
            }
            else
            {
                for (int gIdx = 0; gIdx < fh.NumGroups; gIdx++)
                {
                    int gx = gIdx % fh.NumGroupsX;
                    int gy = gIdx / fh.NumGroupsX;
                    int bx0 = (gx * fh.GroupDim) >> 3;
                    int by0 = (gy * fh.GroupDim) >> 3;
                    int bw = Math.Min(fh.GroupDim >> 3, xBlocks - bx0);
                    int bh = Math.Min(fh.GroupDim >> 3, yBlocks - by0);

                    bool ok = useFusedOnePass
                        ? TryDecodeGroupOnePassFused(
                            fh, meta, lfGlobal, hfGlobal, frameSectionData.Span, toc, singleSection, ref lfGlobalBr,
                            gIdx, gx, gy, bx0, by0, bw, bh, xBlocks, padW,
                            xDmMul, bDmMul, quantBiases,
                            dc, quantDcBucket, acStrategies, rawQuant, yToXMap, yToBMap, cflW, cflLen,
                            xybPlanes, hasMultiGroupExtra, extraLock: null, out error)
                        : TryDecodeGroupAllPasses(
                            fh, meta, lfGlobal, hfGlobal, frameSectionData.Span, toc, singleSection, ref lfGlobalBr,
                            gIdx, gx, gy, bx0, by0, bw, bh, xBlocks, padW,
                            xDmMul, bDmMul, quantBiases,
                            dc, quantDcBucket, acStrategies, rawQuant, yToXMap, yToBMap, cflW, cflLen,
                            xybPlanes, hasMultiGroupExtra, extraLock: null, out error);
                    if (!ok) return false;
                }
            }

            // Apply inverse transforms on GlobalModular extra channels if any were decoded.
            if (lfGlobal.GlobalModular.Channels.Count > 0)
            {
                JxlModularDecoder.ApplyInverseTransforms(lfGlobal.GlobalModular);
            }

            int alphaIdx = meta.AlphaChannelIndex;
            if (alphaIdx >= 0 && alphaIdx < lfGlobal.GlobalModular.Channels.Count)
            {
                JxlModularChannel aCh = lfGlobal.GlobalModular.Channels[alphaIdx];
                float maxVal = meta.ExtraChannels[alphaIdx].BitsPerSample >= 32 ? (float)uint.MaxValue : Math.Max(1u, (1u << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1u);
                float invMax = 1f / maxVal;
                alphaPlane = ArrayPool<float>.Shared.Rent(encW * encH);
                if (aCh.W < encW || aCh.H < encH)
                    alphaPlane.AsSpan(0, encW * encH).Clear();
                for (int y = 0; y < encH && y < aCh.H; y++)
                    for (int x = 0; x < encW && x < aCh.W; x++)
                        alphaPlane[(y * encW) + x] = aCh.Get(x, y) * invMax;
            }

            // In-place crop when padded width exceeds encoded width (zero extra plane allocations!).
            if (padW != encW)
            {
                for (int c = 0; c < 3; c++)
                {
                    float[] plane = xybPlanes[c];
                    for (int y = 1; y < encH; y++)
                        Array.Copy(plane, y * padW, plane, y * encW, encW);
                }
            }

            keepOutputs = true;
            return true;
        }
        finally
        {
            hfGlobalObj?.ReleasePooled();
            lfGlobalObj?.ReleasePooled();
            ArrayPool<int>.Shared.Return(yToBMap);
            ArrayPool<int>.Shared.Return(yToXMap);
            ArrayPool<int>.Shared.Return(epfSharpness);
            ArrayPool<int>.Shared.Return(rawQuant);
            ArrayPool<JxlAcStrategyType>.Shared.Return(acStrategies);
            ArrayPool<byte>.Shared.Return(quantDcBucket);
            ArrayPool<float>.Shared.Return(dc2);
            ArrayPool<float>.Shared.Return(dc1);
            ArrayPool<float>.Shared.Return(dc0);
            if (!keepOutputs)
            {
                ArrayPool<float>.Shared.Return(p0);
                ArrayPool<float>.Shared.Return(p1);
                ArrayPool<float>.Shared.Return(p2);
                ArrayPool<float>.Shared.Return(sigmaMap);
                if (alphaPlane is not null)
                    ArrayPool<float>.Shared.Return(alphaPlane);
                xybPlanes = [];
                alphaPlane = null;
                sigmaMap = [];
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string? DecodeHfGroupsParallel(
        JxlFrameHeader fh, JxlImageMetadata meta, JxlLfGlobal lfGlobal, JxlHfGlobal hfGlobal,
        ReadOnlyMemory<byte> frameSectionData, JxlToc toc,
        int xBlocks, int yBlocks, int padW, float xDmMul, float bDmMul, float[] quantBiases,
        float[][] dc, byte[] quantDcBucket, JxlAcStrategyType[] acStrategies, int[] rawQuant,
        int[] yToXMap, int[] yToBMap, int cflW, int cflLen,
        float[][] planes, bool hasMultiGroupExtra, bool useFusedOnePass)
    {
        string? firstError = null;
        Lock? extraLock = hasMultiGroupExtra ? new Lock() : null;
        Parallel.For(0, fh.NumGroups, gIdx =>
        {
            if (Volatile.Read(ref firstError) is not null) return;
            int gx = gIdx % fh.NumGroupsX;
            int gy = gIdx / fh.NumGroupsX;
            int bx0 = (gx * fh.GroupDim) >> 3;
            int by0 = (gy * fh.GroupDim) >> 3;
            int bw = Math.Min(fh.GroupDim >> 3, xBlocks - bx0);
            int bh = Math.Min(fh.GroupDim >> 3, yBlocks - by0);
            JxlBitReader unused = default;
            bool ok = useFusedOnePass
                ? TryDecodeGroupOnePassFused(
                    fh, meta, lfGlobal, hfGlobal, frameSectionData.Span, toc, false, ref unused,
                    gIdx, gx, gy, bx0, by0, bw, bh, xBlocks, padW,
                    xDmMul, bDmMul, quantBiases,
                    dc, quantDcBucket, acStrategies, rawQuant, yToXMap, yToBMap, cflW, cflLen,
                    planes, hasMultiGroupExtra, extraLock, out string? gErr)
                : TryDecodeGroupAllPasses(
                    fh, meta, lfGlobal, hfGlobal, frameSectionData.Span, toc, false, ref unused,
                    gIdx, gx, gy, bx0, by0, bw, bh, xBlocks, padW,
                    xDmMul, bDmMul, quantBiases,
                    dc, quantDcBucket, acStrategies, rawQuant, yToXMap, yToBMap, cflW, cflLen,
                    planes, hasMultiGroupExtra, extraLock, out gErr);
            if (!ok)
                Interlocked.CompareExchange(ref firstError, gErr ?? $"Group {gIdx} failed.", null);
        });
        return firstError;
    }

    private static bool HasLargeExtraChannel(JxlModularImage img, int groupDim)
    {
        for (int i = 0; i < img.Channels.Count; i++)
            if (img.Channels[i].W > groupDim || img.Channels[i].H > groupDim)
                return true;
        return false;
    }

    private static bool TryDecodeLfGroup(
        ref JxlBitReader br,
        JxlFrameHeader fh,
        JxlLfGlobal lfGlobal,
        int lgIdx,
        int bx0, int by0, int bw, int bh, int xBlocks,
        float[][] dc,
        byte[] quantDcBucket,
        JxlAcStrategyType[] acStrategies,
        int[] rawQuant,
        int[] epfSharpness,
        int[] yToXMap,
        int[] yToBMap,
        int cflW,
        int cflLen)
    {
        if (!fh.UseDcFrame)
        {
            int extraPrecision = (int)br.ReadBits(2);
            var dcImg = JxlModularImage.Create(bw, bh, 16, 3, pooled: true);
            try
            {
                if (!JxlModularDecoder.TryDecodeStream(
                    ref br, dcImg, 1 + lgIdx, lfGlobal.GlobalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
                    return false;
                JxlModularDecoder.ApplyInverseTransforms(dcImg);

                float[] dcQuant = lfGlobal.LfDequant.DcQuant;
                float invDc = lfGlobal.Quantizer.ScaleDc / (1 << extraPrecision);
                float yToXDc = lfGlobal.ColorCorrelation.YToX(lfGlobal.ColorCorrelation.YToXDc);
                float yToBDc = lfGlobal.ColorCorrelation.YToB(lfGlobal.ColorCorrelation.YToBDc);
                for (int by = 0; by < bh; by++)
                {
                    for (int bx = 0; bx < bw; bx++)
                    {
                        int di = ((by0 + by) * xBlocks) + bx0 + bx;
                        int qy = dcImg.Channels[0].Get(bx, by);
                        int qx = dcImg.Channels[1].Get(bx, by);
                        int qb = dcImg.Channels[2].Get(bx, by);
                        float y = qy * dcQuant[1] * invDc;
                        float x = qx * dcQuant[0] * invDc;
                        float b = qb * dcQuant[2] * invDc;
                        dc[1][di] = y;
                        dc[0][di] = MathF.FusedMultiplyAdd(y, yToXDc, x);
                        dc[2][di] = MathF.FusedMultiplyAdd(y, yToBDc, b);
                        quantDcBucket[di] = lfGlobal.BlockCtxMap.ComputeDcBucket(qx, qy, qb);
                    }
                }
            }
            finally
            {
                dcImg.ReleasePooledBuffers();
            }
        }

        int nbBlocks = 1 + (int)br.ReadBits(JxlMath.CeilLog2NonZero(bw * bh));
        int tileW = JxlMath.DivCeil(bw, JxlColorCorrelationMap.ColorTileDimInBlocks);
        int tileH = JxlMath.DivCeil(bh, JxlColorCorrelationMap.ColorTileDimInBlocks);
        var metaImg = JxlModularImage.Create(0, 0, 16, 0, pooled: true);
        metaImg.Channels.Add(JxlModularChannel.RentOrCreate(tileW, tileH, 3, 3, pooled: true));
        metaImg.Channels.Add(JxlModularChannel.RentOrCreate(tileW, tileH, 3, 3, pooled: true));
        metaImg.Channels.Add(JxlModularChannel.RentOrCreate(Math.Max(1, nbBlocks), 2, pooled: true));
        metaImg.Channels.Add(JxlModularChannel.RentOrCreate(bw, bh, pooled: true));

        bool[] visited = ArrayPool<bool>.Shared.Rent(bw * bh);
        Array.Clear(visited, 0, bw * bh);
        try
        {
            if (!JxlModularDecoder.TryDecodeStream(
                ref br, metaImg, 1 + (2 * fh.NumLfGroups) + lgIdx, lfGlobal.GlobalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
                return false;
            JxlModularDecoder.ApplyInverseTransforms(metaImg);

            int tx0 = bx0 / JxlColorCorrelationMap.ColorTileDimInBlocks;
            int ty0 = by0 / JxlColorCorrelationMap.ColorTileDimInBlocks;
            for (int ty = 0; ty < tileH; ty++)
            {
                for (int tx = 0; tx < tileW; tx++)
                {
                    int ti = ((ty0 + ty) * cflW) + tx0 + tx;
                    if ((uint)ti < (uint)cflLen)
                    {
                        yToXMap[ti] = metaImg.Channels[0].Get(tx, ty);
                        yToBMap[ti] = metaImg.Channels[1].Get(tx, ty);
                    }
                }
            }

            int bIdx = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    epfSharpness[((by0 + by) * xBlocks) + bx0 + bx] = metaImg.Channels[3].Get(bx, by);
                    if (visited[(by * bw) + bx]) continue;

                    int rawStrat = bIdx < metaImg.Channels[2].W ? metaImg.Channels[2].Get(bIdx, 0) : 0;
                    int qf = bIdx < metaImg.Channels[2].W ? Math.Max(1, metaImg.Channels[2].Get(bIdx, 1) + 1) : 1;
                    bIdx++;
                    if ((uint)rawStrat >= JxlAcStrategyInfo.NumStrategies) return false;
                    var strat = (JxlAcStrategyType)rawStrat;
                    var (cbx, cby) = JxlAcStrategyInfo.CoveredBlocks(strat);
                    if (bx + cbx > bw || by + cby > bh) return false;
                    for (int sy = 0; sy < cby; sy++)
                    {
                        for (int sx = 0; sx < cbx; sx++)
                        {
                            int vi = ((by + sy) * bw) + bx + sx;
                            if (visited[vi]) return false;
                            visited[vi] = true;
                            int di = ((by0 + by + sy) * xBlocks) + bx0 + bx + sx;
                            acStrategies[di] = strat;
                            rawQuant[di] = qf;
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(visited);
            metaImg.ReleasePooledBuffers();
        }

        return !br.HasError;
    }

    private static bool TryDecodeGroupOnePassFused(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        JxlLfGlobal lfGlobal,
        JxlHfGlobal hfGlobal,
        ReadOnlySpan<byte> frameSectionData,
        JxlToc toc,
        bool singleSection,
        ref JxlBitReader singleBr,
        int gIdx, int gx, int gy, int bx0, int by0, int bw, int bh, int xBlocks, int padW,
        float xDmMul, float bDmMul, float[] quantBiases,
        float[][] dc, byte[] quantDcBucket, JxlAcStrategyType[] acStrategies, int[] rawQuant,
        int[] yToXMap, int[] yToBMap, int cflW, int cflLen,
        float[][] xybPlanes, bool hasMultiGroupExtra, Lock? extraLock, out string? error)
    {
        error = null;
        int histoBits = JxlMath.CeilLog2NonZero(hfGlobal.NumHfPresets);
        int nc = lfGlobal.BlockCtxMap.NumClusters;
        int shift = fh.Shift.Length > 0 ? fh.Shift[0] : 0;
        float invGlobal = lfGlobal.Quantizer.InvGlobalScale;
        JxlEntropyCode code = hfGlobal.PassCodes[0];
        bool usePrefix = code.UsePrefixCode;
        int[][][] orders = hfGlobal.CoeffOrders[0];
        float[] dc0 = dc[0], dc1 = dc[1], dc2 = dc[2];
        float[] plane0 = xybPlanes[0], plane1 = xybPlanes[1], plane2 = xybPlanes[2];

        JxlBitReader gBr = singleSection
            ? singleBr
            : new JxlBitReader(frameSectionData.Slice(toc.Offsets[fh.PassGroupSection(0, gIdx)], toc.Sizes[fh.PassGroupSection(0, gIdx)]));

        int curHisto = histoBits > 0 ? (int)gBr.ReadBits(histoBits) : 0;
        if (curHisto >= hfGlobal.NumHfPresets)
        {
            error = $"JXL_VARDCT_HFGROUP_FAILED: Invalid histogram selector {curHisto} in group {gIdx}.";
            return false;
        }
        int ctxOffset = curHisto * nc * 495;
        int zBase = ctxOffset + (nc * 37);

        bool[] visited = ArrayPool<bool>.Shared.Rent(bw * bh);
        int[] nonZeros = ArrayPool<int>.Shared.Rent(3 * bw * bh);
        int[] qBlk0 = ArrayPool<int>.Shared.Rent(64);
        int[] qBlk1 = ArrayPool<int>.Shared.Rent(64);
        int[] qBlk2 = ArrayPool<int>.Shared.Rent(64);
        float[] fBlk0 = ArrayPool<float>.Shared.Rent(64);
        float[] fBlk1 = ArrayPool<float>.Shared.Rent(64);
        float[] fBlk2 = ArrayPool<float>.Shared.Rent(64);

        try
        {
            Array.Clear(visited, 0, bw * bh);
            Array.Clear(nonZeros, 0, 3 * bw * bh);
            using var reader = JxlSymbolReader.Rent(code, ref gBr);
            uint ransState = reader.State;

            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    if (visited[(by * bw) + bx]) continue;
                    int blockIdx = ((by0 + by) * xBlocks) + bx0 + bx;
                    var strat = acStrategies[blockIdx];
                    var (cbx, cby) = JxlAcStrategyInfo.CoveredBlocks(strat);
                    int covered = cbx * cby;
                    int numCoeffs = covered * 64;
                    if (covered > 1)
                    {
                        for (int sy = 0; sy < cby && by + sy < bh; sy++)
                            for (int sx = 0; sx < cbx && bx + sx < bw; sx++)
                                visited[((by + sy) * bw) + bx + sx] = true;
                        if (numCoeffs > qBlk0.Length)
                        {
                            ArrayPool<int>.Shared.Return(qBlk0); ArrayPool<int>.Shared.Return(qBlk1); ArrayPool<int>.Shared.Return(qBlk2);
                            ArrayPool<float>.Shared.Return(fBlk0); ArrayPool<float>.Shared.Return(fBlk1); ArrayPool<float>.Shared.Return(fBlk2);
                            qBlk0 = ArrayPool<int>.Shared.Rent(numCoeffs);
                            qBlk1 = ArrayPool<int>.Shared.Rent(numCoeffs);
                            qBlk2 = ArrayPool<int>.Shared.Rent(numCoeffs);
                            fBlk0 = ArrayPool<float>.Shared.Rent(numCoeffs);
                            fBlk1 = ArrayPool<float>.Shared.Rent(numCoeffs);
                            fBlk2 = ArrayPool<float>.Shared.Rent(numCoeffs);
                        }
                    }

                    int log2Cov = JxlMath.CeilLog2NonZero(covered);
                    int orderIdx = JxlAcStrategyInfo.StrategyOrder(strat);
                    int qf = rawQuant[blockIdx];
                    int dcBucket = quantDcBucket[blockIdx];
                    int[][] ordCh = orders[orderIdx];

                    // Decode stream channel 0=Y (xyb 1), 1=X (xyb 0), 2=B (xyb 2).
                    int blkCtxY = lfGlobal.BlockCtxMap.Context(dcBucket, qf, orderIdx, 0);
                    int nzY = (int)ReadHybridUintNoLz(code, ctxOffset + JxlBlockCtxMap.NonZeroContext(PredictNonZeros(nonZeros, 0, bx, by, bw, bh), blkCtxY, nc), ref ransState, ref gBr);
                    if (nzY + covered > numCoeffs) { error = $"JXL_VARDCT_HFGROUP_FAILED: nNz overflow ({nzY}) at ({bx},{by})."; return false; }
                    StoreNonZeros(nonZeros, 0, bx, by, bw, bh, cbx, cby, (nzY + covered - 1) >> log2Cov);
                    if (nzY > 0)
                    {
                        Array.Clear(qBlk1, 0, numCoeffs);
                        bool okY = usePrefix
                            ? JxlVarDctFastDequant.DecodeBlockAcPrefix(code, ref gBr, zBase + (blkCtxY * 458), covered, numCoeffs, log2Cov, nzY, shift, ordCh[1], qBlk1.AsSpan(0, numCoeffs))
                            : JxlVarDctFastDequant.DecodeBlockAcRans(code, ref ransState, ref gBr, zBase + (blkCtxY * 458), covered, numCoeffs, log2Cov, nzY, shift, ordCh[1], qBlk1.AsSpan(0, numCoeffs));
                        if (!okY) { error = $"JXL_VARDCT_HFGROUP_FAILED: Unconsumed non-zeros at ({bx},{by})."; return false; }
                    }

                    int blkCtxX = lfGlobal.BlockCtxMap.Context(dcBucket, qf, orderIdx, 1);
                    int nzX = (int)ReadHybridUintNoLz(code, ctxOffset + JxlBlockCtxMap.NonZeroContext(PredictNonZeros(nonZeros, 1, bx, by, bw, bh), blkCtxX, nc), ref ransState, ref gBr);
                    if (nzX + covered > numCoeffs) { error = $"JXL_VARDCT_HFGROUP_FAILED: nNz overflow ({nzX}) at ({bx},{by})."; return false; }
                    StoreNonZeros(nonZeros, 1, bx, by, bw, bh, cbx, cby, (nzX + covered - 1) >> log2Cov);
                    if (nzX > 0)
                    {
                        Array.Clear(qBlk0, 0, numCoeffs);
                        bool okX = usePrefix
                            ? JxlVarDctFastDequant.DecodeBlockAcPrefix(code, ref gBr, zBase + (blkCtxX * 458), covered, numCoeffs, log2Cov, nzX, shift, ordCh[0], qBlk0.AsSpan(0, numCoeffs))
                            : JxlVarDctFastDequant.DecodeBlockAcRans(code, ref ransState, ref gBr, zBase + (blkCtxX * 458), covered, numCoeffs, log2Cov, nzX, shift, ordCh[0], qBlk0.AsSpan(0, numCoeffs));
                        if (!okX) { error = $"JXL_VARDCT_HFGROUP_FAILED: Unconsumed non-zeros at ({bx},{by})."; return false; }
                    }

                    int blkCtxB = lfGlobal.BlockCtxMap.Context(dcBucket, qf, orderIdx, 2);
                    int nzB = (int)ReadHybridUintNoLz(code, ctxOffset + JxlBlockCtxMap.NonZeroContext(PredictNonZeros(nonZeros, 2, bx, by, bw, bh), blkCtxB, nc), ref ransState, ref gBr);
                    if (nzB + covered > numCoeffs) { error = $"JXL_VARDCT_HFGROUP_FAILED: nNz overflow ({nzB}) at ({bx},{by})."; return false; }
                    StoreNonZeros(nonZeros, 2, bx, by, bw, bh, cbx, cby, (nzB + covered - 1) >> log2Cov);
                    if (nzB > 0)
                    {
                        Array.Clear(qBlk2, 0, numCoeffs);
                        bool okB = usePrefix
                            ? JxlVarDctFastDequant.DecodeBlockAcPrefix(code, ref gBr, zBase + (blkCtxB * 458), covered, numCoeffs, log2Cov, nzB, shift, ordCh[2], qBlk2.AsSpan(0, numCoeffs))
                            : JxlVarDctFastDequant.DecodeBlockAcRans(code, ref ransState, ref gBr, zBase + (blkCtxB * 458), covered, numCoeffs, log2Cov, nzB, shift, ordCh[2], qBlk2.AsSpan(0, numCoeffs));
                        if (!okB) { error = $"JXL_VARDCT_HFGROUP_FAILED: Unconsumed non-zeros at ({bx},{by})."; return false; }
                    }

                    int pOff = ((by0 + by) * 8 * padW) + ((bx0 + bx) * 8);
                    if (strat == JxlAcStrategyType.Dct8x8 && (nzY | nzX | nzB) == 0)
                    {
                        JxlVarDctFastDequant.FillConstant8x8(dc0[blockIdx], plane0.AsSpan(pOff), padW);
                        JxlVarDctFastDequant.FillConstant8x8(dc1[blockIdx], plane1.AsSpan(pOff), padW);
                        JxlVarDctFastDequant.FillConstant8x8(dc2[blockIdx], plane2.AsSpan(pOff), padW);
                        continue;
                    }

                    if (nzX == 0) Array.Clear(qBlk0, 0, numCoeffs);
                    if (nzY == 0) Array.Clear(qBlk1, 0, numCoeffs);
                    if (nzB == 0) Array.Clear(qBlk2, 0, numCoeffs);

                    float scaledDeq = invGlobal / Math.Max(1, qf);
                    int ti = (((by0 + by) / JxlColorCorrelationMap.ColorTileDimInBlocks) * cflW) + ((bx0 + bx) / JxlColorCorrelationMap.ColorTileDimInBlocks);
                    float yToX = lfGlobal.ColorCorrelation.YToX(ti < cflLen ? yToXMap[ti] : 0);
                    float yToB = lfGlobal.ColorCorrelation.YToB(ti < cflLen ? yToBMap[ti] : 0);

                    JxlVarDctFastDequant.DequantizeAndCflBlock(
                        numCoeffs,
                        qBlk0.AsSpan(0, numCoeffs), qBlk1.AsSpan(0, numCoeffs), qBlk2.AsSpan(0, numCoeffs),
                        hfGlobal.DequantMatrices.Get(strat, 0),
                        hfGlobal.DequantMatrices.Get(strat, 1),
                        hfGlobal.DequantMatrices.Get(strat, 2),
                        scaledDeq * xDmMul, scaledDeq, scaledDeq * bDmMul,
                        yToX, yToB, quantBiases,
                        fBlk0.AsSpan(0, numCoeffs), fBlk1.AsSpan(0, numCoeffs), fBlk2.AsSpan(0, numCoeffs));

                    if (strat == JxlAcStrategyType.Dct8x8 && nzX == 0 && (nzY == 0 || yToX == 0f))
                    {
                        JxlVarDctFastDequant.FillConstant8x8(dc0[blockIdx], plane0.AsSpan(pOff), padW);
                    }
                    else
                    {
                        JxlVarDctDct.LowestFrequenciesFromDC(strat, dc0.AsSpan(blockIdx), xBlocks, fBlk0);
                        JxlVarDctDct.InverseTransform(strat, fBlk0.AsSpan(0, numCoeffs), plane0.AsSpan(pOff), padW);
                    }

                    if (strat == JxlAcStrategyType.Dct8x8 && nzY == 0)
                    {
                        JxlVarDctFastDequant.FillConstant8x8(dc1[blockIdx], plane1.AsSpan(pOff), padW);
                    }
                    else
                    {
                        JxlVarDctDct.LowestFrequenciesFromDC(strat, dc1.AsSpan(blockIdx), xBlocks, fBlk1);
                        JxlVarDctDct.InverseTransform(strat, fBlk1.AsSpan(0, numCoeffs), plane1.AsSpan(pOff), padW);
                    }

                    if (strat == JxlAcStrategyType.Dct8x8 && nzB == 0 && (nzY == 0 || yToB == 0f))
                    {
                        JxlVarDctFastDequant.FillConstant8x8(dc2[blockIdx], plane2.AsSpan(pOff), padW);
                    }
                    else
                    {
                        JxlVarDctDct.LowestFrequenciesFromDC(strat, dc2.AsSpan(blockIdx), xBlocks, fBlk2);
                        JxlVarDctDct.InverseTransform(strat, fBlk2.AsSpan(0, numCoeffs), plane2.AsSpan(pOff), padW);
                    }
                }
            }

            reader.State = ransState;
            if (!reader.CheckFinalState() || gBr.HasError)
            {
                error = $"JXL_VARDCT_HFGROUP_FAILED: Final entropy state invalid at pass 0 group {gIdx}.";
                return false;
            }

            if (hasMultiGroupExtra)
            {
                if (extraLock is not null)
                    lock (extraLock) DecodeVarDctExtraChannelSubGroup(ref gBr, fh, meta, lfGlobal, gIdx, gx, gy);
                else
                    DecodeVarDctExtraChannelSubGroup(ref gBr, fh, meta, lfGlobal, gIdx, gx, gy);
            }

            if (singleSection) singleBr = gBr;
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(fBlk2); ArrayPool<float>.Shared.Return(fBlk1); ArrayPool<float>.Shared.Return(fBlk0);
            ArrayPool<int>.Shared.Return(qBlk2); ArrayPool<int>.Shared.Return(qBlk1); ArrayPool<int>.Shared.Return(qBlk0);
            ArrayPool<int>.Shared.Return(nonZeros);
            ArrayPool<bool>.Shared.Return(visited);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadHybridUintNoLz(JxlEntropyCode code, int ctx, ref uint ransState, ref JxlBitReader br)
    {
        int cluster = code.ContextMap[ctx];
        uint sym = (uint)(code.UsePrefixCode
            ? code.PrefixTables[cluster].ReadSymbol(ref br)
            : code.RansTables[cluster].ReadSymbol(ref ransState, ref br));
        return code.UintConfigs[cluster].ReadUint(sym, ref br);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreNonZeros(int[] nonZeros, int streamCh, int bx, int by, int bw, int bh, int cbx, int cby, int nzNorm)
    {
        int baseOff = streamCh * bw * bh;
        if (cbx == 1 && cby == 1)
        {
            nonZeros[baseOff + (by * bw) + bx] = nzNorm;
            return;
        }
        for (int sy = 0; sy < cby && by + sy < bh; sy++)
            for (int sx = 0; sx < cbx && bx + sx < bw; sx++)
                nonZeros[baseOff + ((by + sy) * bw) + bx + sx] = nzNorm;
    }

    private static bool TryDecodeGroupAllPasses(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        JxlLfGlobal lfGlobal,
        JxlHfGlobal hfGlobal,
        ReadOnlySpan<byte> frameSectionData,
        JxlToc toc,
        bool singleSection,
        ref JxlBitReader singleBr,
        int gIdx, int gx, int gy, int bx0, int by0, int bw, int bh, int xBlocks, int padW,
        float xDmMul, float bDmMul, float[] quantBiases,
        float[][] dc, byte[] quantDcBucket, JxlAcStrategyType[] acStrategies, int[] rawQuant,
        int[] yToXMap, int[] yToBMap, int cflW, int cflLen,
        float[][] xybPlanes, bool hasMultiGroupExtra, Lock? extraLock, out string? error)
    {
        error = null;
        int numPasses = fh.NumPasses;
        int histoBits = JxlMath.CeilLog2NonZero(hfGlobal.NumHfPresets);
        int nc = lfGlobal.BlockCtxMap.NumClusters;

        // Enumerate unique transform blocks in raster order using pooled flat arrays (zero List<T> alloc per group).
        int maxBlocks = bw * bh;
        bool[] visited = ArrayPool<bool>.Shared.Rent(maxBlocks);
        int[] blkPacked = ArrayPool<int>.Shared.Rent(maxBlocks); // bx | (by << 10) | (strat << 20)
        int[] blkOffsets = ArrayPool<int>.Shared.Rent(maxBlocks);
        byte[] blkHasAc = ArrayPool<byte>.Shared.Rent(maxBlocks);
        int blockCount = 0;
        int totalCoeffs = 0;
        int maxBlockCoeffs = 64;
        try
        {
            Array.Clear(visited, 0, maxBlocks);
            Array.Clear(blkHasAc, 0, maxBlocks);
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    if (visited[(by * bw) + bx]) continue;
                    var strat = acStrategies[((by0 + by) * xBlocks) + bx0 + bx];
                    var (cbx, cby) = JxlAcStrategyInfo.CoveredBlocks(strat);
                    for (int sy = 0; sy < cby && by + sy < bh; sy++)
                        for (int sx = 0; sx < cbx && bx + sx < bw; sx++)
                            visited[((by + sy) * bw) + bx + sx] = true;
                    blkPacked[blockCount] = bx | (by << 10) | ((int)strat << 20);
                    blkOffsets[blockCount] = totalCoeffs;
                    blockCount++;
                    int bc = cbx * cby * 64;
                    totalCoeffs += bc;
                    if (bc > maxBlockCoeffs) maxBlockCoeffs = bc;
                }
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(visited);
        }

        int[] qbuf0 = ArrayPool<int>.Shared.Rent(totalCoeffs);
        int[] qbuf1 = ArrayPool<int>.Shared.Rent(totalCoeffs);
        int[] qbuf2 = ArrayPool<int>.Shared.Rent(totalCoeffs);
        int[] nonZeros = ArrayPool<int>.Shared.Rent(3 * maxBlocks);
        float[] blockBuf0 = ArrayPool<float>.Shared.Rent(maxBlockCoeffs);
        float[] blockBuf1 = ArrayPool<float>.Shared.Rent(maxBlockCoeffs);
        float[] blockBuf2 = ArrayPool<float>.Shared.Rent(maxBlockCoeffs);
        try
        {
            Array.Clear(qbuf0, 0, totalCoeffs);
            Array.Clear(qbuf1, 0, totalCoeffs);
            Array.Clear(qbuf2, 0, totalCoeffs);
            int[][] qbuf = [qbuf0, qbuf1, qbuf2];
            int[] streamToXyb = [1, 0, 2];

            for (int pass = 0; pass < numPasses; pass++)
            {
                JxlBitReader gBr = singleSection
                    ? singleBr
                    : new JxlBitReader(frameSectionData.Slice(toc.Offsets[fh.PassGroupSection(pass, gIdx)], toc.Sizes[fh.PassGroupSection(pass, gIdx)]));

                int curHisto = histoBits > 0 ? (int)gBr.ReadBits(histoBits) : 0;
                if (curHisto >= hfGlobal.NumHfPresets)
                {
                    error = $"JXL_VARDCT_HFGROUP_FAILED: Invalid histogram selector {curHisto} in group {gIdx}.";
                    return false;
                }
                int ctxOffset = curHisto * nc * 495;
                int shift = pass < fh.Shift.Length ? fh.Shift[pass] : 0;

                JxlEntropyCode code = hfGlobal.PassCodes[pass];
                bool fastNoLz = !code.Lz77Enabled;
                bool usePrefix = code.UsePrefixCode;
                using var reader = JxlSymbolReader.Rent(code, ref gBr);
                uint ransState = reader.State;
                Array.Clear(nonZeros, 0, 3 * maxBlocks);

                for (int bi = 0; bi < blockCount; bi++)
                {
                    int pk = blkPacked[bi];
                    int bx = pk & 0x3FF;
                    int by = (pk >> 10) & 0x3FF;
                    var strat = (JxlAcStrategyType)(pk >> 20);
                    int coeffOff = blkOffsets[bi];
                    int blockIdx = ((by0 + by) * xBlocks) + bx0 + bx;
                    var (cbx, cby) = JxlAcStrategyInfo.CoveredBlocks(strat);
                    int covered = cbx * cby;
                    int log2Cov = JxlMath.CeilLog2NonZero(covered);
                    int numCoeffs = covered * 64;
                    int orderIdx = JxlAcStrategyInfo.StrategyOrder(strat);
                    int qf = rawQuant[blockIdx];
                    int dcBucket = quantDcBucket[blockIdx];

                    for (int streamCh = 0; streamCh < 3; streamCh++)
                    {
                        int xybCh = streamToXyb[streamCh];
                        int[] order = hfGlobal.CoeffOrders[pass][orderIdx][xybCh];
                        int blkCtx = lfGlobal.BlockCtxMap.Context(dcBucket, qf, orderIdx, streamCh);
                        int predicted = PredictNonZeros(nonZeros, streamCh, bx, by, bw, bh);
                        int nzCtx = ctxOffset + JxlBlockCtxMap.NonZeroContext(predicted, blkCtx, nc);
                        int nNz;
                        if (fastNoLz)
                            nNz = (int)ReadHybridUintNoLz(code, nzCtx, ref ransState, ref gBr);
                        else
                            nNz = (int)reader.ReadHybridUint(nzCtx, ref gBr);
                        if (nNz + covered > numCoeffs)
                        {
                            error = $"JXL_VARDCT_HFGROUP_FAILED: nNz overflow ({nNz}) at block ({bx},{by}) pass {pass} group {gIdx}.";
                            return false;
                        }
                        if (nNz > 0) blkHasAc[bi] = 1;
                        int nzNorm = (nNz + covered - 1) >> log2Cov;
                        for (int sy = 0; sy < cby && by + sy < bh; sy++)
                            for (int sx = 0; sx < cbx && bx + sx < bw; sx++)
                                nonZeros[(streamCh * bw * bh) + ((by + sy) * bw) + bx + sx] = nzNorm;

                        if (nNz == 0) continue;

                        int zOff = ctxOffset + (nc * 37) + (blkCtx * 458);
                        if (fastNoLz)
                        {
                            bool okAc = usePrefix
                                ? JxlVarDctFastDequant.DecodeBlockAcPrefixAdd(code, ref gBr, zOff, covered, numCoeffs, log2Cov, nNz, shift, order, qbuf[xybCh].AsSpan(coeffOff, numCoeffs))
                                : JxlVarDctFastDequant.DecodeBlockAcRansAdd(code, ref ransState, ref gBr, zOff, covered, numCoeffs, log2Cov, nNz, shift, order, qbuf[xybCh].AsSpan(coeffOff, numCoeffs));
                            if (!okAc)
                            {
                                error = $"JXL_VARDCT_HFGROUP_FAILED: Unconsumed non-zeros at block ({bx},{by}) pass {pass}.";
                                return false;
                            }
                            continue;
                        }

                        int rem = nNz;
                        int prev = nNz > numCoeffs / 16 ? 0 : 1;
                        int[] dstQ = qbuf[xybCh];
                        int ctxLen = code.ContextCount;
                        for (int k = covered; k < numCoeffs && rem > 0; k++)
                        {
                            int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
                            if ((uint)ctx >= (uint)ctxLen) ctx = ctxLen - 1;
                            uint tok = reader.ReadHybridUint(ctx, ref gBr);
                            int qCoeff = JxlMath.UnpackSigned(tok);
                            if (tok != 0)
                            {
                                dstQ[coeffOff + order[k]] += qCoeff << shift;
                                rem--;
                                prev = 1;
                            }
                            else
                            {
                                prev = 0;
                            }
                        }
                        if (rem != 0)
                        {
                            error = $"JXL_VARDCT_HFGROUP_FAILED: Unconsumed non-zeros ({rem}) at block ({bx},{by}) pass {pass}.";
                            return false;
                        }
                    }
                }

                if (fastNoLz) reader.State = ransState;
                if (!reader.CheckFinalState() || gBr.HasError)
                {
                    error = $"JXL_VARDCT_HFGROUP_FAILED: Final entropy state invalid at pass {pass} group {gIdx}.";
                    return false;
                }

                if (hasMultiGroupExtra && pass == 0)
                {
                    bool extraOk;
                    if (extraLock is not null)
                    {
                        lock (extraLock)
                            extraOk = DecodeVarDctExtraChannelSubGroup(ref gBr, fh, meta, lfGlobal, gIdx, gx, gy);
                    }
                    else
                    {
                        extraOk = DecodeVarDctExtraChannelSubGroup(ref gBr, fh, meta, lfGlobal, gIdx, gx, gy);
                    }
                    if (!extraOk)
                    {
                        error = $"JXL_VARDCT_EXTRA_CHANNEL_FAILED: Failed to decode extra channel sub-group {gIdx}.";
                        return false;
                    }
                }

                if (singleSection) singleBr = gBr;
            }

            // Dequantize (with exact AdjustQuantBias + x/b_dm_multiplier + CfL + LLF) and inverse transform.
            float invGlobal = lfGlobal.Quantizer.InvGlobalScale;
            for (int bi = 0; bi < blockCount; bi++)
            {
                int pk = blkPacked[bi];
                int bx = pk & 0x3FF;
                int by = (pk >> 10) & 0x3FF;
                var strat = (JxlAcStrategyType)(pk >> 20);
                int coeffOff = blkOffsets[bi];
                int blockIdx = ((by0 + by) * xBlocks) + bx0 + bx;
                int px0 = (bx0 + bx) * 8;
                int py0 = (by0 + by) * 8;
                int pOff = (py0 * padW) + px0;

                if (strat == JxlAcStrategyType.Dct8x8 && blkHasAc[bi] == 0)
                {
                    JxlVarDctFastDequant.FillConstant8x8(dc[0][blockIdx], xybPlanes[0].AsSpan(pOff), padW);
                    JxlVarDctFastDequant.FillConstant8x8(dc[1][blockIdx], xybPlanes[1].AsSpan(pOff), padW);
                    JxlVarDctFastDequant.FillConstant8x8(dc[2][blockIdx], xybPlanes[2].AsSpan(pOff), padW);
                    continue;
                }

                var (cbx, cby) = JxlAcStrategyInfo.CoveredBlocks(strat);
                int numCoeffs = cbx * cby * 64;

                float scaledDeq = invGlobal / Math.Max(1, rawQuant[blockIdx]);
                float scaleX = scaledDeq * xDmMul;
                float scaleY = scaledDeq;
                float scaleB = scaledDeq * bDmMul;

                int tx = (bx0 + bx) / JxlColorCorrelationMap.ColorTileDimInBlocks;
                int ty = (by0 + by) / JxlColorCorrelationMap.ColorTileDimInBlocks;
                int ti = (ty * cflW) + tx;
                float yToX = lfGlobal.ColorCorrelation.YToX(ti < cflLen ? yToXMap[ti] : 0);
                float yToB = lfGlobal.ColorCorrelation.YToB(ti < cflLen ? yToBMap[ti] : 0);

                float[] dqX = hfGlobal.DequantMatrices.Get(strat, 0);
                float[] dqY = hfGlobal.DequantMatrices.Get(strat, 1);
                float[] dqB = hfGlobal.DequantMatrices.Get(strat, 2);

                JxlVarDctFastDequant.DequantizeAndCflBlock(
                    numCoeffs,
                    qbuf0.AsSpan(coeffOff, numCoeffs),
                    qbuf1.AsSpan(coeffOff, numCoeffs),
                    qbuf2.AsSpan(coeffOff, numCoeffs),
                    dqX, dqY, dqB,
                    scaleX, scaleY, scaleB, yToX, yToB, quantBiases,
                    blockBuf0.AsSpan(0, numCoeffs),
                    blockBuf1.AsSpan(0, numCoeffs),
                    blockBuf2.AsSpan(0, numCoeffs));

                JxlVarDctDct.LowestFrequenciesFromDC(strat, dc[0].AsSpan(blockIdx), xBlocks, blockBuf0);
                JxlVarDctDct.LowestFrequenciesFromDC(strat, dc[1].AsSpan(blockIdx), xBlocks, blockBuf1);
                JxlVarDctDct.LowestFrequenciesFromDC(strat, dc[2].AsSpan(blockIdx), xBlocks, blockBuf2);

                JxlVarDctDct.InverseTransform(strat, blockBuf0.AsSpan(0, numCoeffs), xybPlanes[0].AsSpan(pOff), padW);
                JxlVarDctDct.InverseTransform(strat, blockBuf1.AsSpan(0, numCoeffs), xybPlanes[1].AsSpan(pOff), padW);
                JxlVarDctDct.InverseTransform(strat, blockBuf2.AsSpan(0, numCoeffs), xybPlanes[2].AsSpan(pOff), padW);
            }

            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(blockBuf2);
            ArrayPool<float>.Shared.Return(blockBuf1);
            ArrayPool<float>.Shared.Return(blockBuf0);
            ArrayPool<int>.Shared.Return(nonZeros);
            ArrayPool<int>.Shared.Return(qbuf2);
            ArrayPool<int>.Shared.Return(qbuf1);
            ArrayPool<int>.Shared.Return(qbuf0);
            ArrayPool<byte>.Shared.Return(blkHasAc);
            ArrayPool<int>.Shared.Return(blkOffsets);
            ArrayPool<int>.Shared.Return(blkPacked);
        }
    }

}
