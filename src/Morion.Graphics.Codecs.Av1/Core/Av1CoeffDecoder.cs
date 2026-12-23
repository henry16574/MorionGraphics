// Ported from dav1d 1.4.1 src/recon_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 §5.11.39 變換係數熵解碼與反量化器（原始指標 + 2D 快速路徑，對標 <c>dav1d/src/recon_tmpl.c</c>）。</summary>
internal static unsafe class Av1CoeffDecoder
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetSkipCtx(
        Av1TxDim tDim,
        Av1BlockSize bs,
        ReadOnlySpan<byte> above,
        int aOff,
        ReadOnlySpan<byte> left,
        int lOff,
        bool isChroma,
        int ssX,
        int ssY)
    {
        ReadOnlySpan<byte> bDim = Av1Tables.BlockDimensions.Slice((int)bs * 4, 4);
        int bwLog = bDim[2];
        int bhLog = bDim[3];

        if (isChroma)
        {
            int cbwLog = bwLog - (bwLog > 0 && ssX != 0 ? 1 : 0);
            int cbhLog = bhLog - (bhLog > 0 && ssY != 0 ? 1 : 0);
            bool notOneBlk = cbwLog > tDim.LogW || cbhLog > tDim.LogH;
            int ca = 0, cl = 0;
            for (int i = 0; i < tDim.W; i++) if (above[aOff + i] != 0x40) { ca = 1; break; }
            for (int i = 0; i < tDim.H; i++) if (left[lOff + i] != 0x40) { cl = 1; break; }
            return 7 + (notOneBlk ? 3 : 0) + ca + cl;
        }

        if (bwLog == tDim.LogW && bhLog == tDim.LogH) return 0;

        int la = 0, ll = 0;
        for (int i = 0; i < tDim.W; i++) la |= above[aOff + i];
        for (int i = 0; i < tDim.H; i++) ll |= left[lOff + i];
        int aCtx = Math.Min(la & 0x3F, 4);
        int lCtx = Math.Min(ll & 0x3F, 4);
        return Av1Tables.SkipCtx[(aCtx * 5) + lCtx];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetDcSignCtx(
        Av1TxDim tDim,
        ReadOnlySpan<byte> above,
        int aOff,
        ReadOnlySpan<byte> left,
        int lOff)
    {
        int s = 0;
        for (int i = 0; i < tDim.W; i++) s += (above[aOff + i] >> 6) - 1;
        for (int i = 0; i < tDim.H; i++) s += (left[lOff + i] >> 6) - 1;
        return (s != 0 ? 1 : 0) + (s > 0 ? 1 : 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetLoCtxTwoD(byte* pLv, int lvStride, byte* pLoCtxOff, out int hiMag, int x, int y)
    {
        int mag = pLv[1] + pLv[lvStride] + pLv[lvStride + 1];
        hiMag = mag;
        mag += pLv[2] + pLv[2 * lvStride];
        int ox = x < 4 ? x : 4;
        int oy = y < 4 ? y : 4;
        return pLoCtxOff[(oy * 5) + ox] + (mag > 512 ? 4 : (mag + 64) >> 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetLoCtx1D(byte* pLv, int lvStride, out int hiMag, int y)
    {
        int mag = pLv[1] + pLv[lvStride] + pLv[2];
        hiMag = mag;
        mag += pLv[3] + pLv[4];
        int offset = 26 + (y > 1 ? 10 : y * 5);
        return offset + (mag > 512 ? 4 : (mag + 64) >> 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ReadEobBin(
        ref Av1MsacDecoder msac,
        Av1CdfPtr cdf,
        int tx2dSzCtx,
        int chroma,
        int is1d) => tx2dSzCtx switch
        {
            0 => msac.ReadSymbolAdapt(cdf.EobBin16(chroma, is1d), 4),
            1 => msac.ReadSymbolAdapt(cdf.EobBin32(chroma, is1d), 5),
            2 => msac.ReadSymbolAdapt(cdf.EobBin64(chroma, is1d), 6),
            3 => msac.ReadSymbolAdapt(cdf.EobBin128(chroma, is1d), 7),
            4 => msac.ReadSymbolAdapt(cdf.EobBin256(chroma, is1d), 8),
            5 => msac.ReadSymbolAdapt(cdf.EobBin512(chroma), 9),
            _ => msac.ReadSymbolAdapt(cdf.EobBin1024(chroma), 10)
        };

    private static Av1TxType GetUvInterTxtp(Av1TxDim uvDim, Av1TxType yTxtp)
    {
        if (uvDim.MaxLog == (int)Av1TxSize.Tx32x32)
            return yTxtp == Av1TxType.Idtx ? Av1TxType.Idtx : Av1TxType.DctDct;
        if (uvDim.MinLog == (int)Av1TxSize.Tx16x16 &&
            yTxtp is Av1TxType.HFlipAdst or Av1TxType.VFlipAdst or Av1TxType.HAdst or Av1TxType.VAdst)
            return Av1TxType.DctDct;
        return yTxtp;
    }

    public static int DecodeCoefficients(
        ref Av1MsacDecoder msac,
        Av1CdfContext cdf,
        Av1FrameHeader fh,
        Av1SequenceHeader seq,
        ReadOnlySpan<byte> aboveCtx,
        int aOff,
        ReadOnlySpan<byte> leftCtx,
        int lOff,
        Av1TxSize tx,
        Av1BlockSize bs,
        int segId,
        bool isIntra,
        int yMode,
        int yAngle,
        int uvMode,
        int plane,
        Av1TxType lumaTxType,
        Span<int> coeff,
        Span<byte> levelsScratch,
        int dcDq,
        int acDq,
        ReadOnlySpan<byte> qmTable,
        out Av1TxType txType,
        out byte resCtx)
    {
        fixed (ushort* pCdfBase = cdf.RawBuffer)
        {
            var cdfPtr = new Av1CdfPtr(pCdfBase);
            return DecodeCoefficients(
                ref msac, cdfPtr, fh, seq, aboveCtx, aOff, leftCtx, lOff,
                tx, bs, segId, isIntra, yMode, yAngle, uvMode, plane, lumaTxType,
                coeff, levelsScratch, dcDq, acDq, qmTable, out txType, out resCtx);
        }
    }

    public static int DecodeCoefficients(
        ref Av1MsacDecoder msac,
        Av1CdfPtr cdf,
        Av1FrameHeader fh,
        Av1SequenceHeader seq,
        ReadOnlySpan<byte> aboveCtx,
        int aOff,
        ReadOnlySpan<byte> leftCtx,
        int lOff,
        Av1TxSize tx,
        Av1BlockSize bs,
        int segId,
        bool isIntra,
        int yMode,
        int yAngle,
        int uvMode,
        int plane,
        Av1TxType lumaTxType,
        Span<int> coeff,
        Span<byte> levelsScratch,
        int dcDq,
        int acDq,
        ReadOnlySpan<byte> qmTable,
        out Av1TxType txType,
        out byte resCtx)
    {
        bool isChroma = plane != 0;
        int chroma = isChroma ? 1 : 0;
        bool lossless = fh.SegLossless[segId];
        Av1TxDim tDim = Av1Tables.TxfmDimensions[(int)tx];

        int sctx = GetSkipCtx(tDim, bs, aboveCtx, aOff, leftCtx, lOff, isChroma, seq.SubsamplingX, seq.SubsamplingY);
        if (msac.ReadBoolAdapt(cdf.CoefSkip(tDim.Ctx, sctx)) != 0)
        {
            resCtx = 0x40;
            txType = lossless ? Av1TxType.WhtWht : Av1TxType.DctDct;
            return -1;
        }

        txType = ResolveTransformType(ref msac, cdf, fh, tDim, segId, isIntra, isChroma, yMode, yAngle, uvMode, lumaTxType);

        int tx2dSzCtx = Math.Min((int)tDim.LogW, 3) + Math.Min((int)tDim.LogH, 3);
        Av1TxClass txClass = (Av1TxClass)Av1Tables.TxTypeClass[(int)txType];
        int is1d = txClass != Av1TxClass.TwoD ? 1 : 0;
        int eobBin = ReadEobBin(ref msac, cdf, tx2dSzCtx, chroma, is1d);
        int eob;
        if (eobBin > 1)
        {
            int hiBit = msac.ReadBoolAdapt(cdf.EobHiBit(tDim.Ctx, chroma, eobBin));
            eob = ((hiBit | 2) << (eobBin - 2)) | (int)msac.ReadBools(eobBin - 2);
        }
        else
        {
            eob = eobBin;
        }

        int sw = Math.Min((int)tDim.W, 8);
        int sh = Math.Min((int)tDim.H, 8);
        int txCtx = tDim.Ctx;
        int brTxCtx = Math.Min(txCtx, 3);
        int rc = 0;
        int dcTok;

        fixed (int* pCoeff = coeff)
        fixed (byte* pLv = levelsScratch)
        fixed (byte* pLoCtxAll = Av1Tables.LoCtxOffsets)
        {
            if (eob > 0)
            {
                int eobCtx = 1 + (eob > sw * sh * 2 ? 1 : 0) + (eob > sw * sh * 4 ? 1 : 0);
                int eobTok = msac.ReadSymbolAdapt(cdf.EobBaseTok(txCtx, chroma, eobCtx), 2);
                int tok = eobTok + 1;
                int levelTok = tok * 0x41;

                int nonSquare = tx >= Av1TxSize.Tx4x8 ? 1 : 0;
                byte* pLoCtxOff = pLoCtxAll + ((nonSquare + ((int)tx & nonSquare)) * 25);
                ushort* pBaseTok = cdf.BaseTok(txCtx, chroma, 0);
                ushort* pBrTok = cdf.BrTok(brTxCtx, chroma, 0);

                if (txClass == Av1TxClass.TwoD)
                {
                    int lvStride = 4 * sh;
                    int shift = tDim.LogH < 4 ? tDim.LogH + 2 : 5;
                    int mask = lvStride - 1;
                    Unsafe.InitBlockUnaligned(pLv, 0, (uint)(lvStride * ((4 * sw) + 2)));

                    ReadOnlySpan<ushort> scan = Av1ScanTables.GetDefaultScan(tx);
                    fixed (ushort* pScan = scan)
                    {
                        rc = pScan[eob];
                        int x = rc >> shift;
                        int y = rc & mask;
                        if (eobTok == 2)
                        {
                            int brCtx = (x | y) > 1 ? 14 : 7;
                            tok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                            levelTok = tok + (3 << 6);
                        }
                        pCoeff[rc] = tok << 11;
                        pLv[(x * lvStride) + y] = (byte)levelTok;

                        for (int i = eob - 1; i > 0; i--)
                        {
                            int rcI = pScan[i];
                            x = rcI >> shift;
                            y = rcI & mask;
                            byte* pCur = pLv + (x * lvStride) + y;
                            int loCtx = GetLoCtxTwoD(pCur, lvStride, pLoCtxOff, out int mag, x, y);
                            tok = msac.ReadSymbolAdapt4(pBaseTok + (loCtx * 4));
                            if (tok == 3)
                            {
                                mag &= 63;
                                int brCtx = ((x | y) > 1 ? 14 : 7) + (mag > 12 ? 6 : (mag + 1) >> 1);
                                tok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                                *pCur = (byte)(tok + (3 << 6));
                                pCoeff[rcI] = (tok << 11) | rc;
                                rc = rcI;
                            }
                            else if (tok > 0)
                            {
                                *pCur = (byte)(tok * 0x41);
                                pCoeff[rcI] = (tok << 11) | rc;
                                rc = rcI;
                            }
                            else
                            {
                                *pCur = 0;
                                pCoeff[rcI] = 0;
                            }
                        }

                        dcTok = msac.ReadSymbolAdapt4(pBaseTok);
                        if (dcTok == 3)
                        {
                            int dcMag = (pLv[1] + pLv[lvStride] + pLv[lvStride + 1]) & 63;
                            int brCtx = dcMag > 12 ? 6 : (dcMag + 1) >> 1;
                            dcTok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                        }
                    }
                }
                else
                {
                    bool isHorz = txClass == Av1TxClass.Horz;
                    int lvStride = 16;
                    int shift = isHorz ? (tDim.LogH + 2) : (tDim.LogW + 2);
                    int shift2 = tDim.LogH + 2;
                    int mask = isHorz ? ((4 * sh) - 1) : ((4 * sw) - 1);
                    Unsafe.InitBlockUnaligned(pLv, 0, (uint)(lvStride * ((isHorz ? 4 * sh : 4 * sw) + 2)));

                    int x = eob & mask;
                    int y = eob >> shift;
                    rc = isHorz ? eob : ((x << shift2) | y);
                    if (eobTok == 2)
                    {
                        int brCtx = y != 0 ? 14 : 7;
                        tok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                        levelTok = tok + (3 << 6);
                    }
                    pCoeff[rc] = tok << 11;
                    pLv[(x * lvStride) + y] = (byte)levelTok;

                    for (int i = eob - 1; i > 0; i--)
                    {
                        x = i & mask;
                        y = i >> shift;
                        int rcI = isHorz ? i : ((x << shift2) | y);
                        byte* pCur = pLv + (x * lvStride) + y;
                        int loCtx = GetLoCtx1D(pCur, lvStride, out int mag, y);
                        tok = msac.ReadSymbolAdapt4(pBaseTok + (loCtx * 4));
                        if (tok == 3)
                        {
                            mag &= 63;
                            int brCtx = (y > 0 ? 14 : 7) + (mag > 12 ? 6 : (mag + 1) >> 1);
                            tok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                            *pCur = (byte)(tok + (3 << 6));
                            pCoeff[rcI] = (tok << 11) | rc;
                            rc = rcI;
                        }
                        else if (tok > 0)
                        {
                            *pCur = (byte)(tok * 0x41);
                            pCoeff[rcI] = (tok << 11) | rc;
                            rc = rcI;
                        }
                        else
                        {
                            *pCur = 0;
                            pCoeff[rcI] = 0;
                        }
                    }

                    int dcLoCtx = GetLoCtx1D(pLv, lvStride, out int dcMag, 0);
                    dcTok = msac.ReadSymbolAdapt4(pBaseTok + (dcLoCtx * 4));
                    if (dcTok == 3)
                    {
                        dcMag &= 63;
                        int brCtx = dcMag > 12 ? 6 : (dcMag + 1) >> 1;
                        dcTok = msac.ReadHiTok(pBrTok + (brCtx * 4));
                    }
                }
            }
            else
            {
                int tokBr = msac.ReadSymbolAdapt(cdf.EobBaseTok(txCtx, chroma, 0), 2);
                dcTok = 1 + tokBr;
                if (tokBr == 2)
                    dcTok = msac.ReadHiTok(cdf.BrTok(brTxCtx, chroma, 0));
                rc = 0;
            }

            // Signs, Golomb residuals, dequantization
            int dqShift = Math.Max(0, txCtx - 2);
            int cfMax = (1 << (seq.BitDepth + 7)) - 1;
            int culLevel;
            int dcSignLevel;
            bool useQm = !qmTable.IsEmpty && txType < Av1TxType.Idtx;

            fixed (byte* pQm = qmTable)
            {
                if (dcTok == 0)
                {
                    culLevel = 0;
                    dcSignLevel = 1 << 6;
                    pCoeff[0] = 0;
                }
                else
                {
                    int dcSignCtx = GetDcSignCtx(tDim, aboveCtx, aOff, leftCtx, lOff);
                    int dcSign = msac.ReadBoolAdapt(cdf.DcSign(chroma, dcSignCtx));
                    dcSignLevel = dcSign != 0 ? 0 : (2 << 6);

                    if (dcTok == 15) dcTok = msac.ReadExpGolomb() + 15;
                    culLevel = dcTok;
                    int effDcDq = useQm ? ((dcDq * pQm[0]) + 16) >> 5 : dcDq;
                    int dq = (int)((((long)effDcDq * (dcTok & 0xFFFFF)) & 0xFFFFFFL) >> dqShift);
                    dq = Math.Min(dq, cfMax + dcSign);
                    pCoeff[0] = dcSign != 0 ? -dq : dq;
                }

                while (rc != 0)
                {
                    int sign = msac.ReadBoolEqui();
                    int packed = pCoeff[rc];
                    int tok = packed >> 11;
                    if (tok >= 15) tok = msac.ReadExpGolomb() + 15;
                    culLevel += tok;
                    int effAcDq = useQm ? ((acDq * pQm[rc]) + 16) >> 5 : acDq;
                    int dq = (int)((((long)effAcDq * (tok & 0xFFFFF)) & 0xFFFFFFL) >> dqShift);
                    dq = Math.Min(dq, cfMax + sign);
                    pCoeff[rc] = sign != 0 ? -dq : dq;
                    rc = packed & 0x3FF;
                }
            }

            resCtx = (byte)(Math.Min(culLevel, 63) | dcSignLevel);
            return eob;
        }
    }

    /// <summary>推導變換類型（安全包裝多載：固定 <see cref="Av1CdfContext.RawBuffer"/> 後委派指標版本）。</summary>
    internal static Av1TxType ResolveTransformType(
        ref Av1MsacDecoder msac,
        Av1CdfContext cdf,
        Av1FrameHeader fh,
        Av1TxDim tDim,
        int segId,
        bool isIntra,
        bool isChroma,
        int yMode,
        int yAngle,
        int uvMode,
        Av1TxType lumaTxType)
    {
        fixed (ushort* pCdfBase = cdf.RawBuffer)
        {
            return ResolveTransformType(
                ref msac, new Av1CdfPtr(pCdfBase), fh, tDim,
                segId, isIntra, isChroma, yMode, yAngle, uvMode, lumaTxType);
        }
    }

    /// <summary>推導變換類型（同時支援 Intra 與 Inter / IntraBC）。</summary>
    internal static Av1TxType ResolveTransformType(
        ref Av1MsacDecoder msac,
        Av1CdfPtr cdf,
        Av1FrameHeader fh,
        Av1TxDim tDim,
        int segId,
        bool isIntra,
        bool isChroma,
        int yMode,
        int yAngle,
        int uvMode,
        Av1TxType lumaTxType)
    {
        if (fh.SegLossless[segId])
            return Av1TxType.WhtWht;
        if (tDim.MaxLog + (isIntra ? 1 : 0) >= (int)Av1TxSize.Tx64x64)
            return Av1TxType.DctDct;
        if (isChroma)
            return isIntra ? (Av1TxType)Av1Tables.TxtpFromUvMode[uvMode] : GetUvInterTxtp(tDim, lumaTxType);
        if (fh.SegQIdx[segId] == 0)
            return Av1TxType.DctDct;

        if (isIntra)
        {
            int yModeNoFilt = yMode == (int)Av1IntraMode.Cfl ? Av1Tables.FilterModeToYMode[yAngle] : yMode;
            if (fh.ReducedTxSet || tDim.MinLog == (int)Av1TxSize.Tx16x16)
                return (Av1TxType)Av1Tables.TxTypesPerSet[msac.ReadSymbolAdapt(cdf.TxtpIntra2(tDim.MinLog, yModeNoFilt), 4)];
            return (Av1TxType)Av1Tables.TxTypesPerSet[msac.ReadSymbolAdapt(cdf.TxtpIntra1(tDim.MinLog, yModeNoFilt), 6) + 5];
        }

        if (fh.ReducedTxSet || tDim.MaxLog == (int)Av1TxSize.Tx32x32)
            return msac.ReadBoolAdapt(cdf.TxtpInter3(tDim.MinLog)) != 0 ? Av1TxType.DctDct : Av1TxType.Idtx;
        if (tDim.MinLog == (int)Av1TxSize.Tx16x16)
            return (Av1TxType)Av1Tables.TxTypesPerSet[msac.ReadSymbolAdapt(cdf.TxtpInter2(), 11) + 12];
        return (Av1TxType)Av1Tables.TxTypesPerSet[msac.ReadSymbolAdapt(cdf.TxtpInter1(tDim.MinLog), 15) + 24];
    }
}
