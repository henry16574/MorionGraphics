namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §8.6 完整反量化、逆轉換與正向轉換（含 4×4 DST-VII、4×4..32×32 DCT-II、
/// <c>transform_skip</c>、<c>cu_transquant_bypass</c>、<c>explicit_rdpcm</c>、
/// <c>cross_component_prediction</c>、Scaling Lists 與色度 QP 衍生表）。
/// </summary>
internal static partial class HevcTransformAndQuant
{
    // Table 8-10: specification of QpC as a function of qPi for ChromaArrayType == 1 (4:2:0)
    public static readonly int[] QpCTable420 =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29,
        29, 30, 31, 32, 33, 33, 34, 34, 35, 35, 36, 36, 37, 37
    ];

    // §8.6.2 Eq. (8-267) levelScale[k] for k = 0..5
    public static readonly int[] LevelScale = [40, 45, 51, 57, 64, 72];

    // Forward quant scale table (§8.6 mirror: (1 << 14) / levelScale)
    public static readonly int[] ForwardQuantScale = [26214, 23302, 20560, 18396, 16384, 14564];

    // 4x4 DCT-II matrix
    private static readonly int[] Dct4 =
    [
        64,  64,  64,  64,
        83,  36, -36, -83,
        64, -64, -64,  64,
        36, -83,  83, -36
    ];

    // 8x8 DCT-II matrix
    private static readonly int[] Dct8 =
    [
        64,  64,  64,  64,  64,  64,  64,  64,
        89,  75,  50,  18, -18, -50, -75, -89,
        83,  36, -36, -83, -83, -36,  36,  83,
        75, -18, -89, -50,  50,  89,  18, -75,
        64, -64, -64,  64,  64, -64, -64,  64,
        50, -89,  18,  75, -75, -18,  89, -50,
        36, -83,  83, -36, -36,  83, -83,  36,
        18, -50,  75, -89,  89, -75,  50, -18
    ];

    // 16x16 & 32x32 DCT-II matrices generated from exact ITU-T H.265 Table 8-8/8-9 constants
    private static readonly int[] Dct16 =
    [
        64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,  64,
        90,  87,  80,  70,  57,  43,  25,   9,  -9, -25, -43, -57, -70, -80, -87, -90,
        89,  75,  50,  18, -18, -50, -75, -89, -89, -75, -50, -18,  18,  50,  75,  89,
        87,  57,   9, -43, -80, -90, -70, -25,  25,  70,  90,  80,  43,  -9, -57, -87,
        83,  36, -36, -83, -83, -36,  36,  83,  83,  36, -36, -83, -83, -36,  36,  83,
        80,   9, -70, -87, -25,  57,  90,  43, -43, -90, -57,  25,  87,  70,  -9, -80,
        75, -18, -89, -50,  50,  89,  18, -75, -75,  18,  89,  50, -50, -89, -18,  75,
        70, -43, -87,   9,  90,  25, -80, -57,  57,  80, -25, -90,  -9,  87,  43, -70,
        64, -64, -64,  64,  64, -64, -64,  64,  64, -64, -64,  64,  64, -64, -64,  64,
        57, -80, -25,  90,  -9, -87,  43,  70, -70, -43,  87,   9, -90,  25,  80, -57,
        50, -89,  18,  75, -75, -18,  89, -50, -50,  89, -18, -75,  75,  18, -89,  50,
        43, -90,  57,  25, -87,  70,   9, -80,  80,  -9, -70,  87, -25, -57,  90, -43,
        36, -83,  83, -36, -36,  83, -83,  36,  36, -83,  83, -36, -36,  83, -83,  36,
        25, -70,  90, -80,  43,   9, -57,  87, -87,  57,  -9, -43,  80, -90,  70, -25,
        18, -50,  75, -89,  89, -75,  50, -18, -18,  50, -75,  89, -89,  75, -50,  18,
         9, -25,  43, -57,  70, -80,  87, -90,  90, -87,  80, -70,  57, -43,  25,  -9
    ];

    // Odd rows of 32x32 DCT-II (even rows reuse Dct16 by symmetry)
    private static readonly int[] Dct32Odd =
    [
        90,  90,  88,  85,  82,  78,  73,  67,  61,  54,  46,  38,  31,  22,  13,   4,
        90,  82,  67,  46,  22,  -4, -31, -54, -73, -85, -90, -88, -78, -61, -38, -13,
        88,  67,  31, -13, -54, -82, -90, -78, -46,  -4,  38,  73,  90,  85,  61,  22,
        85,  46, -13, -67, -90, -73, -22,  38,  82,  88,  54,  -4, -61, -90, -78, -31,
        82,  22, -54, -90, -61,  13,  78,  85,  31, -46, -90, -67,   4,  73,  88,  38,
        78,  -4, -82, -73,  13,  85,  67, -22, -88, -61,  31,  90,  54, -38, -90, -46,
        73, -31, -90, -22,  78,  67, -38, -90, -13,  82,  61, -46, -88,  -4,  85,  54,
        67, -54, -78,  38,  85, -22, -90,   4,  90,  13, -88, -31,  82,  46, -73, -61,
        61, -73, -46,  82,  31, -88, -13,  90,  -4, -90,  22,  85, -38, -78,  54,  67,
        54, -85,  -4,  88, -46, -61,  82,  13, -90,  38,  67, -78, -22,  90, -31, -73,
        46, -90,  38,  54, -90,  31,  61, -88,  22,  67, -85,  13,  73, -82,   4,  78,
        38, -88,  73,  -4, -67,  90, -46, -31,  85, -78,  13,  61, -90,  54,  22, -82,
        31, -78,  90, -61,   4,  54, -88,  82, -38, -22,  73, -90,  67, -13, -46,  85,
        22, -61,  85, -90,  73, -38,  -4,  46, -78,  90, -82,  54, -13, -31,  67, -88,
        13, -38,  61, -78,  88, -90,  85, -73,  54, -31,   4,  22, -46,  67, -82,  90,
         4, -13,  22, -31,  38, -46,  54, -61,  67, -73,  78, -82,  85, -88,  90, -90
    ];

    public static int DeriveChromaQp(int qpY, int ppsOffset, int sliceOffset, int cuOffset, int chromaArrayType, int qpBdOffsetC)
    {
        int qPi = Math.Clamp(qpY + ppsOffset + sliceOffset + cuOffset, -qpBdOffsetC, 57);
        int qPC = chromaArrayType == 1 && qPi >= 0
            ? (qPi < QpCTable420.Length ? QpCTable420[qPi] : qPi - 6)
            : Math.Min(qPi, 51);
        return qPC + qpBdOffsetC;
    }

    public static int DeriveScalingMatrixId(int sizeId, int cIdx, bool isIntra)
    {
        if (sizeId == 3) return (isIntra ? 0 : 3);
        return (isIntra ? 0 : 3) + cIdx;
    }

    /// <summary>
    /// ITU-T H.265 §8.6.2 反量化 + §8.6.3 逆轉換並將殘差加至預測區塊 <paramref name="dst"/>（含裁切）。
    /// </summary>
    public static void DequantAndInverseTransform(
        HevcSps sps,
        HevcPps pps,
        ReadOnlySpan<int> coeffs, // nTbS x nTbS in raster order
        int nTbS,
        int cIdx,
        bool isIntra,
        int intraMode,
        int qp,
        bool transquantBypass,
        bool transformSkip,
        bool explicitRdpcm,
        bool explicitRdpcmDir,
        ushort[] pred,
        int predStride,
        ushort[] dst,
        int dstStride)
    {
        int bd = cIdx == 0 ? sps.BitDepthLuma : sps.BitDepthChroma;
        int maxVal = (1 << bd) - 1;
        int n = nTbS * nTbS;
        Span<int> res = stackalloc int[n];

        if (transquantBypass)
        {
            if (explicitRdpcm)
                ApplyRdpcm(coeffs, nTbS, explicitRdpcmDir, res);
            else
                coeffs[..n].CopyTo(res);
        }
        else
        {
            Span<int> dq = stackalloc int[n];
            dq.Clear();
            bool isDcOnly = DequantizeAndCheckDcOnly(sps, pps, coeffs, dq, nTbS, cIdx, isIntra, qp, bd);

            if (transformSkip)
            {
                int tsShift = 5 + System.Numerics.BitOperations.Log2((uint)nTbS);
                // ITU-T H.265 §8.6.3: transform_skip_rotation for 4x4 intra
                bool rotate = sps.TransformSkipRotationEnabled && isIntra && nTbS == 4;
                int bdShift = 20 - bd;
                for (int y = 0; y < nTbS; y++)
                {
                    for (int x = 0; x < nTbS; x++)
                    {
                        int srcIdx = rotate ? ((nTbS - 1 - y) * nTbS) + (nTbS - 1 - x) : (y * nTbS) + x;
                        int v = dq[srcIdx] << tsShift;
                        res[(y * nTbS) + x] = (v + (1 << (bdShift - 1))) >> bdShift;
                    }
                }

                if (explicitRdpcm)
                {
                    Span<int> rdpcm = stackalloc int[n];
                    ApplyRdpcm(res, nTbS, explicitRdpcmDir, rdpcm);
                    rdpcm.CopyTo(res);
                }
                else if (sps.ImplicitRdpcmEnabled && isIntra && (intraMode == 10 || intraMode == 26))
                {
                    Span<int> rdpcm = stackalloc int[n];
                    ApplyRdpcm(res, nTbS, intraMode == 26, rdpcm);
                    rdpcm.CopyTo(res);
                }
            }
            else if (isDcOnly && !(nTbS == 4 && isIntra && cIdx == 0))
            {
                int dc = Math.Clamp(((dq[0] * 64) + 64) >> 7, -32768, 32767);
                int shift2 = 20 - bd;
                int add2 = 1 << (shift2 - 1);
                int resVal = ((dc * 64) + add2) >> shift2;
                for (int y = 0; y < nTbS; y++)
                {
                    int pRow = y * predStride;
                    int dRow = y * dstStride;
                    for (int x = 0; x < nTbS; x++)
                        dst[dRow + x] = (ushort)Math.Clamp(pred[pRow + x] + resVal, 0, maxVal);
                }
                return;
            }
            else
            {
                if (nTbS == 4 && isIntra && cIdx == 0)
                    InverseDst4x4(dq, res, bd);
                else
                    InverseDct2D(dq, res, nTbS, bd);
            }
        }

        for (int y = 0; y < nTbS; y++)
        {
            int pRow = y * predStride;
            int dRow = y * dstStride;
            int rRow = y * nTbS;
            for (int x = 0; x < nTbS; x++)
                dst[dRow + x] = (ushort)Math.Clamp(pred[pRow + x] + res[rRow + x], 0, maxVal);
        }
    }

    private static void ApplyRdpcm(ReadOnlySpan<int> src, int nTbS, bool verticalDir, Span<int> dst)
    {
        if (verticalDir)
        {
            for (int x = 0; x < nTbS; x++) dst[x] = src[x];
            for (int y = 1; y < nTbS; y++)
                for (int x = 0; x < nTbS; x++)
                    dst[(y * nTbS) + x] = dst[((y - 1) * nTbS) + x] + src[(y * nTbS) + x];
        }
        else
        {
            for (int y = 0; y < nTbS; y++)
            {
                int row = y * nTbS;
                dst[row] = src[row];
                for (int x = 1; x < nTbS; x++)
                    dst[row + x] = dst[row + x - 1] + src[row + x];
            }
        }
    }

    public static void Dequantize(
        HevcSps sps,
        HevcPps pps,
        ReadOnlySpan<int> coeffs,
        Span<int> dq,
        int nTbS,
        int cIdx,
        bool isIntra,
        int qp,
        int bd) =>
        _ = DequantizeAndCheckDcOnly(sps, pps, coeffs, dq, nTbS, cIdx, isIntra, qp, bd);

    private static bool DequantizeAndCheckDcOnly(
        HevcSps sps,
        HevcPps pps,
        ReadOnlySpan<int> coeffs,
        Span<int> dq,
        int nTbS,
        int cIdx,
        bool isIntra,
        int qp,
        int bd)
    {
        int log2TrSize = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        int bdShift = bd + log2TrSize - 5;
        int qP = qp;
        int qMod6 = ((qP % 6) + 6) % 6;
        int qDiv6 = (qP - qMod6) / 6;
        int scale = LevelScale[qMod6];

        int coeffMin = sps.ExtendedPrecisionProcessing ? Math.Min(-32768, -(1 << (bd + 7))) : -32768;
        int coeffMax = sps.ExtendedPrecisionProcessing ? Math.Max(32767, (1 << (bd + 7)) - 1) : 32767;
        bool hasAc = false;

        bool useScaling = sps.ScalingListEnabled;
        HevcScalingList? sl = pps.ScalingList ?? sps.ScalingList;
        if (!useScaling || sl is null)
        {
            int shift = qDiv6 - bdShift;
            if (shift >= 0)
            {
                int mult = scale * (16 << shift);
                for (int i = 0; i < coeffs.Length; i++)
                {
                    int c = coeffs[i];
                    if (c == 0) continue;
                    dq[i] = Math.Clamp(c * mult, coeffMin, coeffMax);
                    if (i != 0) hasAc = true;
                }
            }
            else
            {
                int rShift = -shift;
                int add = 1 << (rShift - 1);
                for (int i = 0; i < coeffs.Length; i++)
                {
                    int c = coeffs[i];
                    if (c == 0) continue;
                    long val = ((long)c * scale * 16) + add;
                    dq[i] = Math.Clamp((int)(val >> rShift), coeffMin, coeffMax);
                    if (i != 0) hasAc = true;
                }
            }
            return !hasAc;
        }

        // With scaling lists (ITU-T H.265 §8.6.2 Eq. (8-274))
        int sizeId = log2TrSize - 2;
        int matrixId = DeriveScalingMatrixId(sizeId, cIdx, isIntra);
        int[] list = sl.GetList(sizeId, matrixId);
        int dcCoef = sl.GetDcCoef(sizeId, matrixId);
        int shiftW = bdShift; // ITU-T H.265 Eq. (8-274): no extra >> 4 (flat list value is 16)

        if (qDiv6 >= shiftW)
        {
            int leftShift = qDiv6 - shiftW;
            for (int y = 0; y < nTbS; y++)
            {
                int ly = sizeId == 0 ? y : (y >> (sizeId - 1));
                for (int x = 0; x < nTbS; x++)
                {
                    int idx = (y * nTbS) + x;
                    int c = coeffs[idx];
                    if (c == 0) continue;
                    int m = (x == 0 && y == 0 && sizeId >= 2) ? dcCoef : list[(ly * (sizeId == 0 ? 4 : 8)) + (sizeId == 0 ? x : (x >> (sizeId - 1)))];
                    dq[idx] = Math.Clamp((int)(((long)c * m * scale) << leftShift), coeffMin, coeffMax);
                    if (idx != 0) hasAc = true;
                }
            }
        }
        else
        {
            int rightShift = shiftW - qDiv6;
            int add = 1 << (rightShift - 1);
            for (int y = 0; y < nTbS; y++)
            {
                int ly = sizeId == 0 ? y : (y >> (sizeId - 1));
                for (int x = 0; x < nTbS; x++)
                {
                    int idx = (y * nTbS) + x;
                    int c = coeffs[idx];
                    if (c == 0) continue;
                    int m = (x == 0 && y == 0 && sizeId >= 2) ? dcCoef : list[(ly * (sizeId == 0 ? 4 : 8)) + (sizeId == 0 ? x : (x >> (sizeId - 1)))];
                    long v = (((long)c * m * scale) + add) >> rightShift;
                    dq[idx] = Math.Clamp((int)v, coeffMin, coeffMax);
                    if (idx != 0) hasAc = true;
                }
            }
        }
        return !hasAc;
    }

    /// <summary>ITU-T H.265 §8.6.4.2 4×4 整數 DST-VII 逆轉換（完全合規，自動派發 SSE4.1 / ARM64 AdvSimd）。</summary>
    public static void InverseDst4x4(ReadOnlySpan<int> src, Span<int> dst, int bd) =>
        InverseDst4x4Fast(src, dst, bd);

    /// <summary>ITU-T H.265 §8.6.4.2 4×4 整數 DST-VII 逆轉換純量參考實作。</summary>
    internal static void InverseDst4x4Scalar(ReadOnlySpan<int> src, Span<int> dst, int bd)
    {
        Span<int> tmp = stackalloc int[16];
        int shift1 = 7;
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);
        int coeffMin = -32768, coeffMax = 32767;

        // Vertical pass (columns)
        for (int x = 0; x < 4; x++)
        {
            int s0 = src[x];
            int s1 = src[4 + x];
            int s2 = src[8 + x];
            int s3 = src[12 + x];
            int c0 = s0 + s2;
            int c1 = s2 + s3;
            int c2 = s0 - s3;
            int c3 = 74 * s1;
            tmp[x] = Math.Clamp(((29 * c0) + (55 * c1) + c3 + 64) >> shift1, coeffMin, coeffMax);
            tmp[4 + x] = Math.Clamp(((55 * c2) - (29 * c1) + c3 + 64) >> shift1, coeffMin, coeffMax);
            tmp[8 + x] = Math.Clamp((74 * (s0 - s2 + s3) + 64) >> shift1, coeffMin, coeffMax);
            tmp[12 + x] = Math.Clamp(((55 * c0) + (29 * c2) - c3 + 64) >> shift1, coeffMin, coeffMax);
        }

        // Horizontal pass (rows)
        for (int y = 0; y < 4; y++)
        {
            int r = y * 4;
            int s0 = tmp[r];
            int s1 = tmp[r + 1];
            int s2 = tmp[r + 2];
            int s3 = tmp[r + 3];
            int c0 = s0 + s2;
            int c1 = s2 + s3;
            int c2 = s0 - s3;
            int c3 = 74 * s1;
            dst[r] = ((29 * c0) + (55 * c1) + c3 + add2) >> shift2;
            dst[r + 1] = ((55 * c2) - (29 * c1) + c3 + add2) >> shift2;
            dst[r + 2] = (74 * (s0 - s2 + s3) + add2) >> shift2;
            dst[r + 3] = ((55 * c0) + (29 * c2) - c3 + add2) >> shift2;
        }
    }

    /// <summary>ITU-T H.265 §8.6.4.2 4×4 正向整數 DST-VII。</summary>
    public static void ForwardDst4x4(ReadOnlySpan<int> res, Span<int> dst, int bd)
    {
        Span<int> tmp = stackalloc int[16];
        int shift1 = bd + 2 - 9; // = bd - 7 (for 8-bit: 1)
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        int shift2 = 8;
        int add2 = 1 << (shift2 - 1);

        // Horizontal pass
        for (int y = 0; y < 4; y++)
        {
            int r = y * 4;
            int x0 = res[r], x1 = res[r + 1], x2 = res[r + 2], x3 = res[r + 3];
            int c0 = x0 + x3, c1 = x1 + x3, c2 = x0 - x1, c3 = 74 * x2;
            int v0 = (29 * c0) + (55 * c1) + c3;
            int v1 = (74 * (x0 + x1 - x3));
            int v2 = (29 * c2) + (55 * c0) - c3;
            int v3 = (55 * c2) - (29 * c1) + c3;
            if (shift1 >= 0)
            {
                tmp[r] = (v0 + add1) >> shift1;
                tmp[r + 1] = (v1 + add1) >> shift1;
                tmp[r + 2] = (v2 + add1) >> shift1;
                tmp[r + 3] = (v3 + add1) >> shift1;
            }
            else
            {
                tmp[r] = v0 << (-shift1);
                tmp[r + 1] = v1 << (-shift1);
                tmp[r + 2] = v2 << (-shift1);
                tmp[r + 3] = v3 << (-shift1);
            }
        }

        // Vertical pass
        for (int x = 0; x < 4; x++)
        {
            int x0 = tmp[x], x1 = tmp[4 + x], x2 = tmp[8 + x], x3 = tmp[12 + x];
            int c0 = x0 + x3, c1 = x1 + x3, c2 = x0 - x1, c3 = 74 * x2;
            dst[x] = ((29 * c0) + (55 * c1) + c3 + add2) >> shift2;
            dst[4 + x] = ((74 * (x0 + x1 - x3)) + add2) >> shift2;
            dst[8 + x] = ((29 * c2) + (55 * c0) - c3 + add2) >> shift2;
            dst[12 + x] = ((55 * c2) - (29 * c1) + c3 + add2) >> shift2;
        }
    }

    public static void InverseDct2D(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int bd) =>
        InverseDct2DFast(src, dst, nTbS, bd);

    internal static void InverseDct2DScalar(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int bd)
    {
        Span<int> tmp = stackalloc int[nTbS * nTbS];
        int shift1 = 7;
        int add1 = 64;
        int shift2 = 20 - bd;
        int add2 = 1 << (shift2 - 1);

        // Vertical pass: col x -> tmp[y * nTbS + x]
        InverseDct1DColumns(src, tmp, nTbS, shift1, add1, true);
        // Horizontal pass: row y -> dst[y * nTbS + x]
        InverseDct1DRows(tmp, dst, nTbS, shift2, add2, false);
    }

    public static void ForwardDct2D(ReadOnlySpan<int> res, Span<int> dst, int nTbS, int bd) =>
        ForwardDct2DFast(res, dst, nTbS, bd);

    internal static void ForwardDct2DScalar(ReadOnlySpan<int> res, Span<int> dst, int nTbS, int bd)
    {
        int log2S = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        int shift1 = bd + log2S - 9;
        int shift2 = log2S + 6;
        int add1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        int add2 = 1 << (shift2 - 1);
        Span<int> tmp = stackalloc int[nTbS * nTbS];

        // Horizontal pass
        for (int y = 0; y < nTbS; y++)
        {
            int r = y * nTbS;
            for (int k = 0; k < nTbS; k++)
            {
                int sum = 0;
                for (int n = 0; n < nTbS; n++)
                    sum += res[r + n] * GetDctCoeff(nTbS, k, n);
                tmp[r + k] = shift1 >= 0 ? ((sum + add1) >> shift1) : (sum << (-shift1));
            }
        }

        // Vertical pass
        for (int x = 0; x < nTbS; x++)
        {
            for (int k = 0; k < nTbS; k++)
            {
                int sum = 0;
                for (int n = 0; n < nTbS; n++)
                    sum += tmp[(n * nTbS) + x] * GetDctCoeff(nTbS, k, n);
                dst[(k * nTbS) + x] = (sum + add2) >> shift2;
            }
        }
    }

    private static void InverseDct1DColumns(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int shift, int add, bool clamp16)
    {
        for (int x = 0; x < nTbS; x++)
        {
            for (int y = 0; y < nTbS; y++)
            {
                int sum = 0;
                for (int k = 0; k < nTbS; k++)
                    sum += src[(k * nTbS) + x] * GetDctCoeff(nTbS, k, y);
                int v = (sum + add) >> shift;
                dst[(y * nTbS) + x] = clamp16 ? Math.Clamp(v, -32768, 32767) : v;
            }
        }
    }

    private static void InverseDct1DRows(ReadOnlySpan<int> src, Span<int> dst, int nTbS, int shift, int add, bool clamp16)
    {
        for (int y = 0; y < nTbS; y++)
        {
            int r = y * nTbS;
            for (int x = 0; x < nTbS; x++)
            {
                int sum = 0;
                for (int k = 0; k < nTbS; k++)
                    sum += src[r + k] * GetDctCoeff(nTbS, k, x);
                int v = (sum + add) >> shift;
                dst[r + x] = clamp16 ? Math.Clamp(v, -32768, 32767) : v;
            }
        }
    }

    private static int GetDctCoeff(int nTbS, int k, int n)
    {
        return nTbS switch
        {
            4 => Dct4[(k * 4) + n],
            8 => Dct8[(k * 8) + n],
            16 => Dct16[(k * 16) + n],
            32 => (k & 1) == 0
                ? Dct16[((k >> 1) * 16) + (n < 16 ? n : 31 - n)]
                : (n < 16 ? Dct32Odd[((k >> 1) * 16) + n] : -Dct32Odd[((k >> 1) * 16) + (31 - n)]),
            _ => 64
        };
    }
}
