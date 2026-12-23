namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §7.3.8.11 完整 <c>residual_coding()</c> 係數解碼器（與對應編碼輔助）：
/// 支援對角／水平／垂直掃描、4×4 子區塊、last_sig_coeff、coded_sub_block_flag、sig_coeff_flag 完整脈絡推導、
/// greater1/greater2、Rice-Golomb <c>coeff_abs_level_remaining</c>、Sign Data Hiding（§8.6.1）、
/// transform_skip、explicit_rdpcm 與 persistent_rice_adaptation。
/// </summary>
internal static class HevcResidualDecoder
{
    // §9.3.4.2.5 ctxIdxMap for 4x4 TU (luma)
    private static readonly byte[] CtxIdxMap4x4 =
    [
        0, 1, 4, 5,
        2, 3, 4, 5,
        6, 6, 8, 8,
        7, 7, 8, 8
    ];

    // Scan order coordinates: ScanOrder[scanIdx][log2BlockSize][idx] -> (x, y)
    // scanIdx: 0 = diagonal upright, 1 = horizontal, 2 = vertical
    private static readonly byte[][][] ScanX = BuildScanCoords(true);
    private static readonly byte[][][] ScanY = BuildScanCoords(false);
    private static readonly byte[][][] InvScanPos = BuildInvScanPos();
    private static readonly byte[] SigCoeffCtxLut = BuildSigCoeffCtxLut(); // [log2Idx(0..2) * 384 + (cIdx>0?192:0) + (scanIdx*64) + (prevCsbf*16) + (yP*4) + xP]

    private static byte[][][] BuildInvScanPos()
    {
        var inv = new byte[3][][];
        for (int s = 0; s < 3; s++)
        {
            inv[s] = new byte[4][];
            for (int log2 = 0; log2 <= 3; log2++)
            {
                int size = 1 << log2;
                int count = size * size;
                var map = new byte[count];
                byte[] sx = ScanX[s][log2];
                byte[] sy = ScanY[s][log2];
                for (int i = 0; i < count; i++)
                    map[(sy[i] * size) + sx[i]] = (byte)i;
                inv[s][log2] = map;
            }
        }
        return inv;
    }

    private static byte[] BuildSigCoeffCtxLut()
    {
        // Compact LUT for non-zero sub-block offset (xS+yS > 0) or (xS+yS == 0) of log2TrafoSize >= 3:
        // Index = ((prevCsbf & 3) << 4) | (yP << 2) | xP  (64 entries total)
        var lut = new byte[64];
        for (int prevCsbf = 0; prevCsbf < 4; prevCsbf++)
        {
            for (int yP = 0; yP < 4; yP++)
            {
                for (int xP = 0; xP < 4; xP++)
                {
                    int idx = prevCsbf switch
                    {
                        0 => (xP + yP == 0) ? 2 : ((xP + yP < 3) ? 1 : 0),
                        1 => (yP == 0) ? 2 : ((yP == 1) ? 1 : 0),
                        2 => (xP == 0) ? 2 : ((xP == 1) ? 1 : 0),
                        _ => 2
                    };
                    lut[(prevCsbf << 4) | (yP << 2) | xP] = (byte)idx;
                }
            }
        }
        return lut;
    }

    // GroupIndexShift -> last_sig_coeff prefix to group base
    private static readonly int[] GroupIdx = [0, 1, 2, 3, 4, 4, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7, 8, 8, 8, 8, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9, 9, 9];
    private static readonly int[] MinInGroup = [0, 1, 2, 3, 4, 6, 8, 12, 16, 24];

    private static byte[][][] BuildScanCoords(bool isX)
    {
        var all = new byte[3][][];
        for (int scanIdx = 0; scanIdx < 3; scanIdx++)
        {
            all[scanIdx] = new byte[4][]; // log2Size = 0(1x1), 1(2x2), 2(4x4), 3(8x8)
            for (int log2 = 0; log2 <= 3; log2++)
            {
                int size = 1 << log2;
                int count = size * size;
                var coords = new byte[count];
                if (scanIdx == 0) // up-right diagonal
                {
                    int i = 0;
                    for (int d = 0; d < (size * 2) - 1; d++)
                    {
                        int yStart = Math.Min(d, size - 1);
                        int xStart = d - yStart;
                        for (int y = yStart, x = xStart; y >= 0 && x < size; y--, x++)
                            coords[i++] = (byte)(isX ? x : y);
                    }
                }
                else if (scanIdx == 1) // horizontal
                {
                    for (int y = 0; y < size; y++)
                        for (int x = 0; x < size; x++)
                            coords[(y * size) + x] = (byte)(isX ? x : y);
                }
                else // vertical
                {
                    for (int x = 0; x < size; x++)
                        for (int y = 0; y < size; y++)
                            coords[(x * size) + y] = (byte)(isX ? x : y);
                }
                all[scanIdx][log2] = coords;
            }
        }
        return all;
    }

    public static int DeriveScanIdx(bool isIntra, int intraMode, int log2TrafoSize, int cIdx, int chromaArrayType)
    {
        if (!isIntra) return 0;
        bool useDirScan = (cIdx == 0 && log2TrafoSize <= 3) ||
                          (cIdx > 0 && ((chromaArrayType == 3 && log2TrafoSize <= 3) || (chromaArrayType != 3 && log2TrafoSize == 2)));
        if (!useDirScan) return 0;
        if (intraMode is >= 6 and <= 14) return 2; // vertical scan for near-horizontal mode
        if (intraMode is >= 22 and <= 30) return 1; // horizontal scan for near-vertical mode
        return 0;
    }

    public static void DecodeResidualCoding(
        HevcCabacDecoder cabac,
        HevcSps sps,
        HevcPps pps,
        Span<int> coeffs, // length nTbS * nTbS, cleared by caller
        int nTbS,
        int cIdx,
        bool isIntra,
        int intraMode,
        bool cuTransquantBypass,
        out bool transformSkip,
        out bool explicitRdpcm,
        out bool explicitRdpcmDir)
    {
        int log2TrafoSize = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        int bd = cIdx == 0 ? sps.BitDepthLuma : sps.BitDepthChroma;
        transformSkip = false;
        explicitRdpcm = false;
        explicitRdpcmDir = false;

        if (pps.TransformSkipEnabled && !cuTransquantBypass && log2TrafoSize <= pps.Log2MaxTransformSkipBlockSize)
        {
            int ctxTs = cIdx == 0 ? HevcCabacTables.CtxTransformSkipFlag : HevcCabacTables.CtxTransformSkipFlag + 1;
            transformSkip = cabac.DecodeDecision(ctxTs) != 0;
        }

        if (!isIntra && sps.ExplicitRdpcmEnabled && (transformSkip || cuTransquantBypass))
        {
            int ctxBase = cIdx == 0 ? 0 : 1;
            explicitRdpcm = cabac.DecodeDecision(HevcCabacTables.CtxExplicitRdpcmFlag + ctxBase) != 0;
            if (explicitRdpcm)
                explicitRdpcmDir = cabac.DecodeDecision(HevcCabacTables.CtxExplicitRdpcmDirFlag + ctxBase) != 0;
        }

        int scanIdx = DeriveScanIdx(isIntra, intraMode, log2TrafoSize, cIdx, sps.ChromaArrayType);

        // Decode last significant coefficient position
        int lastSigXPrefix = DecodeLastSigPrefix(cabac, log2TrafoSize, cIdx, true);
        int lastSigYPrefix = DecodeLastSigPrefix(cabac, log2TrafoSize, cIdx, false);
        int lastSigX = lastSigXPrefix;
        int lastSigY = lastSigYPrefix;
        if (lastSigXPrefix > 3)
        {
            int count = (lastSigXPrefix - 2) >> 1;
            lastSigX = MinInGroup[lastSigXPrefix] + cabac.DecodeBypassBits(count);
        }
        if (lastSigYPrefix > 3)
        {
            int count = (lastSigYPrefix - 2) >> 1;
            lastSigY = MinInGroup[lastSigYPrefix] + cabac.DecodeBypassBits(count);
        }
        if (scanIdx == 2) (lastSigX, lastSigY) = (lastSigY, lastSigX);

        int lastSubBlockX = lastSigX >> 2;
        int lastSubBlockY = lastSigY >> 2;
        int log2Sbs = log2TrafoSize - 2; // 0(4x4), 1(8x8), 2(16x16), 3(32x32)
        int sbsCount = 1 << (log2Sbs * 2);
        int sbWidth = 1 << log2Sbs;

        byte[] sbScanX = ScanX[scanIdx][log2Sbs];
        byte[] sbScanY = ScanY[scanIdx][log2Sbs];
        byte[] coefScanX = ScanX[scanIdx][2];
        byte[] coefScanY = ScanY[scanIdx][2];

        // O(1) inverse scan lookup for lastSubBlockIdx and lastScanPos
        int lastSubBlockIdx = InvScanPos[scanIdx][log2Sbs][(lastSubBlockY << log2Sbs) | lastSubBlockX];
        int lastInSbX = lastSigX & 3;
        int lastInSbY = lastSigY & 3;
        int lastScanPos = InvScanPos[scanIdx][2][(lastInSbY << 2) | lastInSbX];

        // Coded sub-block flag grid
        Span<byte> csbf = stackalloc byte[sbWidth * sbWidth];
        csbf.Clear();

        int prevCtxSet = -1;
        int lastGreater1Ctx = 1;
        int prevCsbf = 0;
        int riceStatIdx = ((transformSkip || cuTransquantBypass) ? 2 : 0) + (cIdx == 0 ? 0 : 1);
        int lastSbNum = lastSubBlockIdx;
        bool useTsCtx = sps.TransformSkipContextEnabled && (transformSkip || cuTransquantBypass);

        Span<byte> sigPos = stackalloc byte[16];
        Span<int> absLevel = stackalloc int[16];
        bool implicitRdpcm = isIntra && sps.ImplicitRdpcmEnabled && (transformSkip || cuTransquantBypass) && (intraMode == 10 || intraMode == 26);
        bool signDataHiding = pps.SignDataHidingEnabled && !cuTransquantBypass && !explicitRdpcm && !implicitRdpcm;
        _ = sbsCount;

        for (int i = lastSubBlockIdx; i >= 0; i--)
        {
            int xS = sbScanX[i];
            int yS = sbScanY[i];
            int inferSbDcSigCoeffFlag = 0;
            bool codedSb = false;

            if (i < lastSbNum && i > 0)
            {
                int rightCsbf = (xS + 1 < sbWidth) ? csbf[(yS * sbWidth) + xS + 1] : 0;
                int belowCsbf = (yS + 1 < sbWidth) ? csbf[((yS + 1) * sbWidth) + xS] : 0;
                int ctxInc = Math.Min(rightCsbf + belowCsbf, 1);
                if (cIdx > 0) ctxInc += 2;
                codedSb = cabac.DecodeDecision(HevcCabacTables.CtxCodedSubBlockFlag + ctxInc) != 0;
                inferSbDcSigCoeffFlag = 1;
            }
            else
            {
                codedSb = true;
            }

            if (!codedSb) continue;
            csbf[(yS * sbWidth) + xS] = 1;

            int right = (xS + 1 < sbWidth) ? csbf[(yS * sbWidth) + xS + 1] : 0;
            int below = (yS + 1 < sbWidth) ? csbf[((yS + 1) * sbWidth) + xS] : 0;
            prevCsbf = right + (below << 1);

            int startScanPos = (i == lastSubBlockIdx) ? lastScanPos : 15;
            int numNonZero = 0;
            int firstNzPos = 16;
            int lastNzPos = -1;

            for (int n = startScanPos; n >= 0; n--)
            {
                int xC = (xS << 2) + coefScanX[n];
                int yC = (yS << 2) + coefScanY[n];
                int sig = 0;
                if (n == startScanPos && i == lastSubBlockIdx)
                {
                    sig = 1;
                }
                else if (n == 0 && inferSbDcSigCoeffFlag == 1 && numNonZero == 0)
                {
                    sig = 1;
                }
                else
                {
                    int ctxSig = DeriveSigCoeffCtx(log2TrafoSize, cIdx, scanIdx, xC, yC, prevCsbf, useTsCtx);
                    sig = cabac.DecodeDecision(ctxSig) != 0 ? 1 : 0;
                }

                if (sig != 0)
                {
                    sigPos[numNonZero++] = (byte)n;
                    if (n < firstNzPos) firstNzPos = n;
                    if (n > lastNzPos) lastNzPos = n;
                    if (n > 0) inferSbDcSigCoeffFlag = 0;
                }
            }

            if (numNonZero == 0) continue;

            // Greater1 / Greater2 context set (§9.3.4.2.6)
            int ctxSet = (i > 0 && cIdx == 0) ? 2 : 0;
            if (prevCtxSet != -1 && lastGreater1Ctx == 0)
                ctxSet++;
            if (cIdx > 0) ctxSet += 4;
            prevCtxSet = ctxSet;

            int greater1Ctx = 1;
            int numGreater1 = 0;
            int firstGreater1Idx = -1;
            int lastGreater1ScanIdx = -1;

            for (int k = 0; k < numNonZero; k++)
            {
                if (numGreater1 >= 8) break;
                int ctxInc = Math.Min(greater1Ctx, 3);
                int ctxG1 = HevcCabacTables.CtxCoeffAbsLevelGreater1Flag + (ctxSet * 4) + ctxInc;
                int g1 = cabac.DecodeDecision(ctxG1);
                absLevel[k] = 1 + g1;
                numGreater1++;
                if (g1 != 0)
                {
                    if (firstGreater1Idx < 0)
                    {
                        firstGreater1Idx = k;
                        lastGreater1ScanIdx = sigPos[k];
                    }
                    greater1Ctx = 0;
                }
                else if (greater1Ctx > 0 && greater1Ctx < 3)
                {
                    greater1Ctx++;
                }
            }
            for (int k = numGreater1; k < numNonZero; k++)
                absLevel[k] = 1;

            lastGreater1Ctx = greater1Ctx;

            int greater2Flag = 0;
            if (firstGreater1Idx >= 0)
            {
                int ctxG2 = HevcCabacTables.CtxCoeffAbsLevelGreater2Flag + ctxSet;
                greater2Flag = cabac.DecodeDecision(ctxG2);
                absLevel[firstGreater1Idx] += greater2Flag;
            }

            // Sign hidden check (§8.6.1)
            bool signHidden = signDataHiding && (lastNzPos - firstNzPos > 3);
            int numSigns = signHidden ? numNonZero - 1 : numNonZero;
            int coeffSigns = numSigns > 0 ? cabac.DecodeBypassBits(numSigns) : 0;

            // coeff_abs_level_remaining
            int cRiceParam = sps.PersistentRiceAdaptationEnabled ? (cabac.StatCoeff[riceStatIdx] >> 2) : 0;
            int firstCoeff2 = 1;
            for (int k = 0; k < numNonZero; k++)
            {
                int baseLevel = absLevel[k];
                int expectedBase = (k < 8) ? (k == firstGreater1Idx ? 3 : 2) : 1;
                if (baseLevel == expectedBase)
                {
                    // ITU-T H.265 §9.3.3.11: TR(cRiceParam) with prefix < 3, then EGk for prefix >= 3
                    int prefix = 0;
                    while (cabac.DecodeBypass() == 1 && prefix < 24)
                        prefix++;
                    int rem;
                    if (prefix < 3)
                    {
                        rem = (prefix << cRiceParam) + (cRiceParam > 0 ? cabac.DecodeBypassBits(cRiceParam) : 0);
                    }
                    else
                    {
                        int j = prefix - 3;
                        rem = ((((1 << j) + 2) << cRiceParam) + cabac.DecodeBypassBits(j + cRiceParam));
                    }
                    absLevel[k] = baseLevel + rem;

                    if (sps.PersistentRiceAdaptationEnabled && firstCoeff2 == 1)
                    {
                        int initRice = cabac.StatCoeff[riceStatIdx] >> 2;
                        if (rem >= (3 << initRice))
                            cabac.StatCoeff[riceStatIdx]++;
                        else if (2 * rem < (1 << initRice) && cabac.StatCoeff[riceStatIdx] > 0)
                            cabac.StatCoeff[riceStatIdx]--;
                        firstCoeff2 = 0;
                    }
                    int maxRice = sps.PersistentRiceAdaptationEnabled ? 7 : 4;
                    if (baseLevel + rem > (3 << cRiceParam))
                        cRiceParam = Math.Min(cRiceParam + 1, maxRice);
                }
            }

            if (sps.CabacBypassAlignmentEnabled)
                cabac.AlignBypassAfterCoeff();

            int sumAbs = 0;
            int coeffMin = sps.ExtendedPrecisionProcessing ? -(1 << Math.Max(15, bd + 7)) : -32768;
            int coeffMax = sps.ExtendedPrecisionProcessing ? (1 << Math.Max(15, bd + 7)) - 1 : 32767;

            for (int k = 0; k < numNonZero; k++)
            {
                int n = sigPos[k];
                int xC = (xS << 2) + coefScanX[n];
                int yC = (yS << 2) + coefScanY[n];
                int level = absLevel[k];
                sumAbs += level;

                int sign;
                if (signHidden && k == numNonZero - 1)
                    sign = (sumAbs & 1); // parity of sum determines hidden sign (§8.6.1)
                else
                    sign = (coeffSigns >> (numSigns - 1 - k)) & 1;

                int signedLevel = sign != 0 ? -level : level;
                coeffs[(yC * nTbS) + xC] = Math.Clamp(signedLevel, coeffMin, coeffMax);
            }
            _ = lastGreater1ScanIdx;
        }
    }

    private static int DecodeLastSigPrefix(HevcCabacDecoder cabac, int log2TrafoSize, int cIdx, bool isX)
    {
        int ctxOffset, ctxShift;
        if (cIdx == 0)
        {
            ctxOffset = (3 * (log2TrafoSize - 2)) + ((log2TrafoSize - 1) >> 2);
            ctxShift = (log2TrafoSize + 1) >> 2;
        }
        else
        {
            ctxOffset = 15;
            ctxShift = log2TrafoSize - 2;
        }
        int baseIdx = isX ? HevcCabacTables.CtxLastSignificantCoeffXPrefix : HevcCabacTables.CtxLastSignificantCoeffYPrefix;
        int cMax = (log2TrafoSize << 1) - 1;
        int prefix = 0;
        while (prefix < cMax)
        {
            int ctxIdx = baseIdx + ctxOffset + (prefix >> ctxShift);
            if (cabac.DecodeDecision(ctxIdx) == 0)
                break;
            prefix++;
        }
        return prefix;
    }

    private static int DeriveSigCoeffCtx(
        int log2TrafoSize, int cIdx, int scanIdx, int xC, int yC, int prevCsbf, bool useTsCtx)
    {
        if (useTsCtx)
            return HevcCabacTables.CtxSignificantCoeffFlagRange + (cIdx == 0 ? 0 : 1);

        int sigCtx;
        if (log2TrafoSize == 2)
        {
            sigCtx = CtxIdxMap4x4[(yC << 2) + xC];
        }
        else if (xC == 0 && yC == 0)
        {
            sigCtx = 0;
        }
        else
        {
            int xS = xC >> 2;
            int yS = yC >> 2;
            int xP = xC & 3;
            int yP = yC & 3;
            int idx = SigCoeffCtxLut[((prevCsbf & 3) << 4) | (yP << 2) | xP];
            if (cIdx == 0)
            {
                sigCtx = ((xS + yS) > 0 ? 3 : 0) + idx;
                if (log2TrafoSize == 3)
                    sigCtx += (scanIdx == 0) ? 9 : 15;
                else
                    sigCtx += 21;
            }
            else
            {
                sigCtx = ((log2TrafoSize == 3) ? 9 : 12) + idx;
            }
        }

        if (cIdx == 0)
            return HevcCabacTables.CtxSignificantCoeffFlag + sigCtx;
        return HevcCabacTables.CtxSignificantCoeffFlag + 27 + sigCtx;
    }

    /// <summary>
    /// 對應 <see cref="DecodeResidualCoding"/> 之標準 CABAC 殘差編碼（供 <see cref="HevcSpecIntraEncoder"/> 使用）。
    /// </summary>
    public static void EncodeResidualCoding(
        HevcCabacEncoder cabac,
        int[] coeffs,
        int nTbS,
        int cIdx,
        bool isIntra,
        int intraMode,
        int chromaArrayType)
    {
        int log2TrafoSize = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        int scanIdx = DeriveScanIdx(isIntra, intraMode, log2TrafoSize, cIdx, chromaArrayType);

        int log2Sbs = log2TrafoSize - 2;
        int sbsCount = 1 << (log2Sbs * 2);
        int sbWidth = 1 << log2Sbs;
        byte[] sbScanX = ScanX[scanIdx][log2Sbs];
        byte[] sbScanY = ScanY[scanIdx][log2Sbs];
        byte[] coefScanX = ScanX[scanIdx][2];
        byte[] coefScanY = ScanY[scanIdx][2];

        // Locate last significant coefficient in scan order
        int lastSbIdx = -1;
        int lastScanPos = -1;
        int lastSigX = 0, lastSigY = 0;
        for (int i = sbsCount - 1; i >= 0 && lastSbIdx < 0; i--)
        {
            int xS = sbScanX[i];
            int yS = sbScanY[i];
            for (int n = 15; n >= 0; n--)
            {
                int xC = (xS << 2) + coefScanX[n];
                int yC = (yS << 2) + coefScanY[n];
                if (coeffs[(yC * nTbS) + xC] != 0)
                {
                    lastSbIdx = i;
                    lastScanPos = n;
                    lastSigX = xC;
                    lastSigY = yC;
                    break;
                }
            }
        }
        if (lastSbIdx < 0) return;

        int encLastX = scanIdx == 2 ? lastSigY : lastSigX;
        int encLastY = scanIdx == 2 ? lastSigX : lastSigY;
        EncodeLastSigPrefix(cabac, log2TrafoSize, cIdx, true, GroupIdx[encLastX]);
        EncodeLastSigPrefix(cabac, log2TrafoSize, cIdx, false, GroupIdx[encLastY]);
        int px = GroupIdx[encLastX];
        int py = GroupIdx[encLastY];
        if (px > 3) cabac.EncodeBypassBits(encLastX - MinInGroup[px], (px - 2) >> 1);
        if (py > 3) cabac.EncodeBypassBits(encLastY - MinInGroup[py], (py - 2) >> 1);

        Span<byte> csbf = stackalloc byte[sbWidth * sbWidth];
        csbf.Clear();
        int prevCtxSet = -1;
        int lastGreater1Ctx = 1;
        Span<int> sigPos = stackalloc int[16];
        Span<int> absLevel = stackalloc int[16];
        Span<int> signs = stackalloc int[16];

        for (int i = lastSbIdx; i >= 0; i--)
        {
            int xS = sbScanX[i];
            int yS = sbScanY[i];
            int startScanPos = (i == lastSbIdx) ? lastScanPos : 15;

            bool hasNz = false;
            for (int n = startScanPos; n >= 0; n--)
            {
                int xC = (xS << 2) + coefScanX[n];
                int yC = (yS << 2) + coefScanY[n];
                if (coeffs[(yC * nTbS) + xC] != 0) { hasNz = true; break; }
            }

            if (i < lastSbIdx && i > 0)
            {
                int rightCsbf = (xS + 1 < sbWidth) ? csbf[(yS * sbWidth) + xS + 1] : 0;
                int belowCsbf = (yS + 1 < sbWidth) ? csbf[((yS + 1) * sbWidth) + xS] : 0;
                int ctxInc = Math.Min(rightCsbf + belowCsbf, 1) + (cIdx > 0 ? 2 : 0);
                cabac.EncodeDecision(HevcCabacTables.CtxCodedSubBlockFlag + ctxInc, hasNz ? 1 : 0);
            }

            if (!hasNz) continue;
            csbf[(yS * sbWidth) + xS] = 1;

            int right = (xS + 1 < sbWidth) ? csbf[(yS * sbWidth) + xS + 1] : 0;
            int below = (yS + 1 < sbWidth) ? csbf[((yS + 1) * sbWidth) + xS] : 0;
            int prevCsbf = right + (below << 1);
            int inferDc = (i < lastSbIdx && i > 0) ? 1 : 0;

            int numNz = 0;
            for (int n = startScanPos; n >= 0; n--)
            {
                int xC = (xS << 2) + coefScanX[n];
                int yC = (yS << 2) + coefScanY[n];
                int val = coeffs[(yC * nTbS) + xC];
                int sig = val != 0 ? 1 : 0;

                if (!(n == startScanPos && i == lastSbIdx) && !(n == 0 && inferDc == 1 && numNz == 0))
                {
                    int ctxSig = DeriveSigCoeffCtx(log2TrafoSize, cIdx, scanIdx, xC, yC, prevCsbf, false);
                    cabac.EncodeDecision(ctxSig, sig);
                }

                if (sig != 0)
                {
                    sigPos[numNz] = n;
                    absLevel[numNz] = Math.Abs(val);
                    signs[numNz] = val < 0 ? 1 : 0;
                    numNz++;
                    if (n > 0) inferDc = 0;
                }
            }

            int ctxSet = (i > 0 && cIdx == 0) ? 2 : 0;
            if (prevCtxSet != -1 && lastGreater1Ctx == 0) ctxSet++;
            if (cIdx > 0) ctxSet += 4;
            prevCtxSet = ctxSet;

            int greater1Ctx = 1;
            int firstG1Idx = -1;
            int numG1 = Math.Min(8, numNz);
            for (int k = 0; k < numG1; k++)
            {
                int ctxG1 = HevcCabacTables.CtxCoeffAbsLevelGreater1Flag + (ctxSet * 4) + Math.Min(greater1Ctx, 3);
                int g1 = absLevel[k] > 1 ? 1 : 0;
                cabac.EncodeDecision(ctxG1, g1);
                if (g1 != 0)
                {
                    if (firstG1Idx < 0) firstG1Idx = k;
                    greater1Ctx = 0;
                }
                else if (greater1Ctx > 0 && greater1Ctx < 3)
                {
                    greater1Ctx++;
                }
            }
            lastGreater1Ctx = greater1Ctx;

            if (firstG1Idx >= 0)
            {
                int ctxG2 = HevcCabacTables.CtxCoeffAbsLevelGreater2Flag + ctxSet;
                cabac.EncodeDecision(ctxG2, absLevel[firstG1Idx] > 2 ? 1 : 0);
            }

            int packedSigns = 0;
            for (int k = 0; k < numNz; k++)
                packedSigns = (packedSigns << 1) | signs[k];
            if (numNz > 0)
                cabac.EncodeBypassBits(packedSigns, numNz);

            int cRiceParam = 0;
            for (int k = 0; k < numNz; k++)
            {
                int baseLevel = (k < 8) ? (k == firstG1Idx ? 3 : 2) : 1;
                if (absLevel[k] >= baseLevel)
                {
                    int rem = absLevel[k] - baseLevel;
                    int q = rem >> cRiceParam;
                    if (q < 3)
                    {
                        for (int b = 0; b < q; b++) cabac.EncodeBypass(1);
                        cabac.EncodeBypass(0);
                        if (cRiceParam > 0) cabac.EncodeBypassBits(rem & ((1 << cRiceParam) - 1), cRiceParam);
                    }
                    else
                    {
                        int prefix = 3;
                        int val = q - 3;
                        int j = 0;
                        while (val >= (1 << j))
                        {
                            val -= 1 << j;
                            j++;
                            prefix++;
                        }
                        for (int b = 0; b < prefix; b++) cabac.EncodeBypass(1);
                        cabac.EncodeBypass(0);
                        int remTail = rem - (((1 << j) + 2) << cRiceParam);
                        cabac.EncodeBypassBits(remTail, j + cRiceParam);
                    }
                    if (absLevel[k] > (3 << cRiceParam))
                        cRiceParam = Math.Min(cRiceParam + 1, 4);
                }
            }
        }
    }

    private static void EncodeLastSigPrefix(HevcCabacEncoder cabac, int log2TrafoSize, int cIdx, bool isX, int prefix)
    {
        int ctxOffset = cIdx == 0
            ? (3 * (log2TrafoSize - 2)) + ((log2TrafoSize - 1) >> 2)
            : 15;
        int ctxShift = cIdx == 0 ? ((log2TrafoSize + 1) >> 2) : (log2TrafoSize - 2);
        int baseIdx = isX ? HevcCabacTables.CtxLastSignificantCoeffXPrefix : HevcCabacTables.CtxLastSignificantCoeffYPrefix;
        int cMax = (log2TrafoSize << 1) - 1;
        for (int i = 0; i < prefix; i++)
            cabac.EncodeDecision(baseIdx + ctxOffset + (i >> ctxShift), 1);
        if (prefix < cMax)
            cabac.EncodeDecision(baseIdx + ctxOffset + (prefix >> ctxShift), 0);
    }
}
