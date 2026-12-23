// Ported from dav1d 1.4.1 src/decode.c, src/recon_tmpl.c & src/refmvs.c (BSD-2-Clause).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

internal sealed unsafe partial class Av1TileDecoder<TPixel> where TPixel : unmanaged
{
    private bool DecodeBlock(ref Av1MsacDecoder msac, Av1BlockSize bs, Av1EdgeFlags intraEdgeFlags)
    {
        ReadOnlySpan<byte> bDim = Av1Tables.BlockDimensions.Slice((int)bs * 4, 4);
        int bw4 = bDim[0], bh4 = bDim[1], bwLog = bDim[2], bhLog = bDim[3];
        int bx4 = _bx & 31, by4 = _by & 31;
        int ssX = _f.IsMono ? 1 : _f.SubX;
        int ssY = _f.IsMono ? 1 : _f.SubY;
        int cbx4 = bx4 >> ssX, cby4 = by4 >> ssY;
        int w4 = Math.Min(bw4, _f.Bw4 - _bx), h4 = Math.Min(bh4, _f.Bh4 - _by);
        int cw4 = (w4 + ssX) >> ssX, ch4 = (h4 + ssY) >> ssY;
        int cbw4 = (bw4 + ssX) >> ssX, cbh4 = (bh4 + ssY) >> ssY;
        bool haveLeft = _bx > _colStart;
        bool haveTop = _by > _rowStart;
        bool hasChroma = !_f.IsMono && (bw4 > ssX || (_bx & 1) != 0) && (bh4 > ssY || (_by & 1) != 0);

        // Segment ID (preskip)
        int segId = 0;
        int segPred = 0;
        if (_fh.SegEnabled)
        {
            if (!_fh.SegUpdateMap)
            {
                segId = GetPrevFrameSegId(w4, h4);
            }
            else if (_fh.SegPreSkip)
            {
                if (_fh.SegTemporal && msac.ReadBoolAdapt(_cdfPtr.SegPred(_a.SegPred[bx4] + _left.SegPred[by4])) != 0)
                {
                    segPred = 1;
                    segId = GetPrevFrameSegId(w4, h4);
                }
                else
                {
                    segId = ReadSegId(ref msac, haveTop, haveLeft, skip: false);
                }
            }
        }

        Av1SegmentData seg = _fh.SegEnabled ? _fh.SegData[segId] : new Av1SegmentData { RefFrame = -1 };

        // Skip mode
        bool skipMode = false;
        if ((!_fh.SegEnabled || (!seg.GlobalMv && seg.RefFrame == -1 && !seg.Skip)) &&
            _fh.SkipModePresent && Math.Min(bw4, bh4) > 1)
        {
            skipMode = msac.ReadBoolAdapt(_cdfPtr.SkipMode(_a.SkipMode[bx4] + _left.SkipMode[by4])) != 0;
        }

        // Skip
        bool skip = skipMode || (_fh.SegEnabled && seg.Skip) ||
                    msac.ReadBoolAdapt(_cdfPtr.Skip(_a.Skip[bx4] + _left.Skip[by4])) != 0;

        // Segment ID (postskip)
        if (_fh.SegEnabled && _fh.SegUpdateMap && !_fh.SegPreSkip)
        {
            if (!skip && _fh.SegTemporal && msac.ReadBoolAdapt(_cdfPtr.SegPred(_a.SegPred[bx4] + _left.SegPred[by4])) != 0)
            {
                segPred = 1;
                segId = GetPrevFrameSegId(w4, h4);
            }
            else
            {
                segId = ReadSegId(ref msac, haveTop, haveLeft, skip);
            }
            seg = _fh.SegData[segId];
        }

        // CDEF index (per 64x64 unit, only when !skip and unset)
        if (!skip)
        {
            int sb128x = _bx >> 5, sb128y = _by >> 5;
            int cBase = ((sb128y * _f.Sb128W) + sb128x) * 4;
            int idx = ((_bx & 16) >> 4) + ((_by & 16) >> 3);
            if (_f.CdefIdx[cBase + idx] == -1)
            {
                sbyte v = (sbyte)msac.ReadBools(_fh.CdefBits);
                _f.CdefIdx[cBase + idx] = v;
                if (bw4 > 16) _f.CdefIdx[cBase + idx + 1] = v;
                if (bh4 > 16) _f.CdefIdx[cBase + idx + 2] = v;
                if (bw4 == 32 && bh4 == 32) _f.CdefIdx[cBase + idx + 3] = v;
            }
        }

        // Delta-q / delta-lf at SB origin
        int sbMask = _f.SbStep - 1;
        if ((_bx & sbMask) == 0 && (_by & sbMask) == 0)
            ReadDeltaQAndLf(ref msac, bs, skip);

        bool isIntra;
        if (skipMode)
            isIntra = false;
        else if (_fh.IsInterOrSwitch)
            isIntra = (_fh.SegEnabled && (seg.RefFrame >= 0 || seg.GlobalMv))
                ? seg.RefFrame == 0
                : msac.ReadBoolAdapt(_cdfPtr.Intra(GetIntraCtx(bx4, by4, haveTop, haveLeft))) == 0;
        else
            isIntra = !_fh.AllowIntraBc || msac.ReadBoolAdapt(_cdfPtr.IntraBc()) == 0;

        if (!isIntra)
        {
            return _fh.IsInterOrSwitch
                ? DecodeInterBlock(ref msac, bs, intraEdgeFlags, bw4, bh4, bwLog, bhLog, w4, h4, bx4, by4, cbx4, cby4, cbw4, cbh4, cw4, ch4, ssX, ssY, segId, skip, skipMode, segPred, hasChroma)
                : DecodeIntraBcBlock(ref msac, bs, intraEdgeFlags, bw4, bh4, w4, h4, bx4, by4, cbx4, cby4, cbw4, cbh4, cw4, ch4, ssX, ssY, segId, skip, hasChroma);
        }

        // ─────────────── Intra block ───────────────
        int yMode = _fh.IsInterOrSwitch
            ? msac.ReadSymbolAdapt(_cdfPtr.YMode(Av1Tables.YModeSizeContext[(int)bs]), 12)
            : msac.ReadSymbolAdapt(_cdfPtr.KfYMode(Av1Tables.IntraModeContext[_a.Mode[bx4]], Av1Tables.IntraModeContext[_left.Mode[by4]]), 12);
        int yAngle = 0;
        if (bwLog + bhLog >= 2 && yMode is >= (int)Av1IntraMode.Vert and <= (int)Av1IntraMode.D67)
            yAngle = msac.ReadSymbolAdapt(_cdfPtr.AngleDelta(yMode - (int)Av1IntraMode.Vert), 6) - 3;

        int uvMode = 0, uvAngle = 0, cflAlphaU = 0, cflAlphaV = 0;
        if (hasChroma)
        {
            bool cflAllowed = _fh.SegLossless[segId]
                ? (cbw4 == 1 && cbh4 == 1)
                : ((Av1Constants.CflAllowedMask & (1u << (int)bs)) != 0);
            uvMode = msac.ReadSymbolAdapt(_cdfPtr.UvMode(cflAllowed ? 1 : 0, yMode), cflAllowed ? 13 : 12);
            if (uvMode == (int)Av1IntraMode.Cfl)
            {
                int sign = msac.ReadSymbolAdapt(_cdfPtr.CflSign(), 7) + 1;
                int signU = (sign * 0x56) >> 8;
                int signV = sign - (signU * 3);
                if (signU != 0)
                {
                    int mag = msac.ReadSymbolAdapt(_cdfPtr.CflAlpha((signU == 2 ? 3 : 0) + signV), 15) + 1;
                    cflAlphaU = signU == 1 ? -mag : mag;
                }
                if (signV != 0)
                {
                    int mag = msac.ReadSymbolAdapt(_cdfPtr.CflAlpha((signV == 2 ? 3 : 0) + signU), 15) + 1;
                    cflAlphaV = signV == 1 ? -mag : mag;
                }
            }
            else if (bwLog + bhLog >= 2 && uvMode is >= (int)Av1IntraMode.Vert and <= (int)Av1IntraMode.D67)
            {
                uvAngle = msac.ReadSymbolAdapt(_cdfPtr.AngleDelta(uvMode - (int)Av1IntraMode.Vert), 6) - 3;
            }
        }

        // Palette
        int palSzY = 0, palSzUv = 0;
        if (_fh.AllowScreenContentTools && Math.Max(bw4, bh4) <= 16 && bw4 + bh4 >= 4)
        {
            int szCtx = bwLog + bhLog - 2;
            if (yMode == (int)Av1IntraMode.Dc)
            {
                int palCtx = (_a.PalSz[bx4] > 0 ? 1 : 0) + (_left.PalSz[by4] > 0 ? 1 : 0);
                if (msac.ReadBoolAdapt(_cdfPtr.PalY(szCtx, palCtx)) != 0)
                    palSzY = ReadPalPlane(ref msac, 0, szCtx, bx4, by4);
            }
            if (hasChroma && uvMode == (int)Av1IntraMode.Dc)
            {
                if (msac.ReadBoolAdapt(_cdfPtr.PalUv(palSzY > 0 ? 1 : 0)) != 0)
                {
                    palSzUv = ReadPalPlane(ref msac, 1, szCtx, bx4, by4);
                    ReadPalV(ref msac, palSzUv);
                }
            }
        }

        // Recursive Filter Intra
        if (yMode == (int)Av1IntraMode.Dc && palSzY == 0 && Math.Max(bwLog, bhLog) <= 3 && _seq.EnableFilterIntra)
        {
            if (msac.ReadBoolAdapt(_cdfPtr.UseFilterIntra((int)bs)) != 0)
            {
                yMode = (int)Av1IntraMode.Cfl; // FILTER_PRED == 13
                yAngle = msac.ReadSymbolAdapt(_cdfPtr.FilterIntra(), 4);
            }
        }

        if (palSzY > 0) ReadPalIndices(ref msac, _palIdxY, 0, palSzY, w4, h4, bw4, bh4);
        if (hasChroma && palSzUv > 0) ReadPalIndices(ref msac, _palIdxUv, 1, palSzUv, cw4, ch4, cbw4, cbh4);

        // Transform size
        Av1TxSize tx, uvTx;
        if (_fh.SegLossless[segId])
        {
            tx = uvTx = Av1TxSize.Tx4x4;
        }
        else
        {
            int layout = _f.IsMono ? 0 : (_f.SubY == 1 ? 1 : (_f.SubX == 1 ? 2 : 3));
            tx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + 0];
            uvTx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + layout];
            Av1TxDim td = Av1Tables.TxfmDimensions[(int)tx];
            if (_fh.TxMode == Av1TxMode.Select && td.MaxLog > (int)Av1TxSize.Tx4x4)
            {
                int tctx = (_left.TxIntra[by4] >= td.LogH ? 1 : 0) + (_a.TxIntra[bx4] >= td.LogW ? 1 : 0);
                int depth = msac.ReadSymbolAdapt(_cdfPtr.TxSz(td.MaxLog - 1, tctx), Math.Min((int)td.MaxLog, 2));
                while (depth-- > 0)
                {
                    tx = (Av1TxSize)td.Sub;
                    td = Av1Tables.TxfmDimensions[(int)tx];
                }
            }
        }

        // Reconstruct Intra block
        ReconIntraBlock(ref msac, bs, intraEdgeFlags, bx4, by4, cbx4, cby4, bw4, bh4, w4, h4, cbw4, cbh4, cw4, ch4,
            ssX, ssY, segId, skip, hasChroma, yMode, yAngle, uvMode, uvAngle, cflAlphaU, cflAlphaV, palSzY, palSzUv, tx, uvTx);

        // Record metadata for loop filter / CDEF / segmentation
        RecordBlockMetadata(bw4, bh4, w4, h4, segId, skip, tx, uvTx, hasChroma);

        // Update block contexts
        Av1TxDim tDim = Av1Tables.TxfmDimensions[(int)tx];
        byte yModeNoFilt = yMode == (int)Av1IntraMode.Cfl ? (byte)0 : (byte)yMode;
        UpdateIntraContexts(bx4, by4, bw4, bh4, cbx4, cby4, cbw4, cbh4, tDim, yModeNoFilt, (byte)uvMode, skip, palSzY, palSzUv, hasChroma);
        _left.SegPred.AsSpan(by4, bh4).Fill((byte)segPred);
        _a.SegPred.AsSpan(bx4, bw4).Fill((byte)segPred);
        _left.SkipMode.AsSpan(by4, bh4).Clear();
        _a.SkipMode.AsSpan(bx4, bw4).Clear();
        if (_fh.IsInterOrSwitch)
        {
            _left.CompType.AsSpan(by4, bh4).Clear(); _a.CompType.AsSpan(bx4, bw4).Clear();
            _left.Ref0.AsSpan(by4, bh4).Fill((sbyte)-1); _a.Ref0.AsSpan(bx4, bw4).Fill((sbyte)-1);
            _left.Ref1.AsSpan(by4, bh4).Fill((sbyte)-1); _a.Ref1.AsSpan(bx4, bw4).Fill((sbyte)-1);
            _left.FilterH.AsSpan(by4, bh4).Fill(3); _a.FilterH.AsSpan(bx4, bw4).Fill(3);
            _left.FilterV.AsSpan(by4, bh4).Fill(3); _a.FilterV.AsSpan(bx4, bw4).Fill(3);
            _f.RefMvs?.SplatIntra(bs, _bx, _by, bw4, bh4);
        }

        if (_intraBcMap is not null)
            SplatIntraBc(bs, bw4, bh4, default);

        return true;
    }

    private void ReconIntraBlock(
        ref Av1MsacDecoder msac, Av1BlockSize bs, Av1EdgeFlags intraEdgeFlags,
        int bx4, int by4, int cbx4, int cby4, int bw4, int bh4, int w4, int h4,
        int cbw4, int cbh4, int cw4, int ch4, int ssX, int ssY,
        int segId, bool skip, bool hasChroma,
        int yMode, int yAngle, int uvMode, int uvAngle, int cflAlphaU, int cflAlphaV,
        int palSzY, int palSzUv, Av1TxSize tx, Av1TxSize uvTx)
    {
        Av1TxDim tDim = Av1Tables.TxfmDimensions[(int)tx];
        Av1TxDim uvDim = Av1Tables.TxfmDimensions[(int)uvTx];
        int dqBase = segId * 6;
        Span<TPixel> yBuf = _f.PlaneY.Span;
        int yStride = _f.PlaneY.Stride;
        int yOrigin = _f.PlaneY.OriginOffset;
        bool isSmY = _a.Mode[bx4] is (byte)Av1IntraMode.Smooth or (byte)Av1IntraMode.SmoothV or (byte)Av1IntraMode.SmoothH
                  || _left.Mode[by4] is (byte)Av1IntraMode.Smooth or (byte)Av1IntraMode.SmoothV or (byte)Av1IntraMode.SmoothH;
        bool isSmUv = _a.UvMode[cbx4] is (byte)Av1IntraMode.Smooth or (byte)Av1IntraMode.SmoothV or (byte)Av1IntraMode.SmoothH
                   || _left.UvMode[cby4] is (byte)Av1IntraMode.Smooth or (byte)Av1IntraMode.SmoothV or (byte)Av1IntraMode.SmoothH;
        bool edgeFlt = _seq.EnableIntraEdgeFilter;
        int bpc = _seq.BitDepth;

        for (int initY = 0; initY < h4; initY += 16)
        {
            int subH4 = Math.Min(h4, initY + 16);
            int subCh4 = Math.Min(ch4, (initY + 16) >> ssY);
            for (int initX = 0; initX < w4; initX += 16)
            {
                int subW4 = Math.Min(w4, initX + 16);
                if (palSzY > 0)
                {
                    int dstOff = yOrigin + ((_by * 4) * yStride) + (_bx * 4);
                    Av1IntraPrediction.PredictPalette(yBuf, dstOff, yStride, _curPal.AsSpan(0, 8), _palIdxY, bw4 * 4, bh4 * 4);
                }

                bool sbTr = initX + 16 < w4 || (initY == 0 && (intraEdgeFlags & Av1EdgeFlags.I444TopHasRight) != 0);
                bool sbBl = initX == 0 && (initY + 16 < h4 || (intraEdgeFlags & Av1EdgeFlags.I444LeftHasBottom) != 0);

                for (int y = initY; y < subH4; y += tDim.H)
                {
                    int curBy = _by + y;
                    for (int x = initX; x < subW4; x += tDim.W)
                    {
                        int curBx = _bx + x;
                        int dstOff = yOrigin + ((curBy * 4) * yStride) + (curBx * 4);
                        if (palSzY == 0)
                        {
                            bool hasTr = !(x + tDim.W >= subW4 && (y > initY || !sbTr));
                            bool hasBl = !(x > initX || (!sbBl && y + tDim.H >= subH4));
                            int angle = yAngle;
                            int impl = Av1IntraPrediction.PrepareEdges(
                                curBx, curBx > _colStart, curBy, curBy > _rowStart,
                                _colEnd, _rowEnd, hasTr, hasBl, yBuf, dstOff, yStride,
                                yMode, ref angle, tDim.W, tDim.H, edgeFlt, _edgeBuf, 128, bpc);
                            Av1IntraPrediction.Predict(
                                yBuf, dstOff, yStride, _edgeBuf, 128,
                                tDim.W * 4, tDim.H * 4, impl, angle,
                                (_f.Bw4 - curBx) * 4, (_f.Bh4 - curBy) * 4, bpc, isSmY, edgeFlt);
                        }

                        if (!skip)
                        {
                            int eob = Av1CoeffDecoder.DecodeCoefficients(
                                ref msac, _cdfPtr, _fh, _seq, _a.LCoef, bx4 + x, _left.LCoef, by4 + y,
                                tx, bs, segId, true, yMode, yAngle, uvMode, 0, Av1TxType.DctDct,
                                _coeff, _levels, _activeDq[dqBase], _activeDq[dqBase + 1],
                                Av1QuantMatrices.GetTable(_fh, 0, tx), out Av1TxType txType, out byte resCtx);
                            _left.LCoef.AsSpan(by4 + y, Math.Min((int)tDim.H, _f.Bh4 - curBy)).Fill(resCtx);
                            _a.LCoef.AsSpan(bx4 + x, Math.Min((int)tDim.W, _f.Bw4 - curBx)).Fill(resCtx);
                            if (eob >= 0)
                                Av1InverseTransform.AddInverseTransform(yBuf, dstOff, yStride, _coeff, eob, tx, txType, bpc, _scratch.ItxTmp);
                        }
                        else
                        {
                            _left.LCoef.AsSpan(by4 + y, tDim.H).Fill(0x40);
                            _a.LCoef.AsSpan(bx4 + x, tDim.W).Fill(0x40);
                        }
                    }
                }

                if (!hasChroma || _f.PlaneU is null || _f.PlaneV is null) continue;

                Span<TPixel> uBuf = _f.PlaneU.Span;
                Span<TPixel> vBuf = _f.PlaneV.Span;
                int uvStride = _f.PlaneU.Stride;
                int uvOrigin = _f.PlaneU.OriginOffset;

                if (uvMode == (int)Av1IntraMode.Cfl)
                {
                    int yStartX = (_bx & ~ssX) * 4;
                    int yStartY = (_by & ~ssY) * 4;
                    int furR = ((cw4 << ssX) + tDim.W - 1) & ~(tDim.W - 1);
                    int furB = ((ch4 << ssY) + tDim.H - 1) & ~(tDim.H - 1);
                    Av1IntraPrediction.BuildCflAc(
                        _cflAc, yBuf, yOrigin + (yStartY * yStride) + yStartX, yStride,
                        cbw4 - (furR >> ssX), cbh4 - (furB >> ssY), cbw4 * 4, cbh4 * 4, ssX, ssY);

                    int xpos = _bx >> ssX, ypos = _by >> ssY;
                    for (int pl = 0; pl < 2; pl++)
                    {
                        int alpha = pl == 0 ? cflAlphaU : cflAlphaV;
                        if (alpha == 0) continue;
                        Span<TPixel> cBuf = pl == 0 ? uBuf : vBuf;
                        int dstOff = uvOrigin + ((ypos * 4) * uvStride) + (xpos * 4);
                        int dummy = 0;
                        int impl = Av1IntraPrediction.PrepareEdges(
                            xpos, xpos > (_colStart >> ssX), ypos, ypos > (_rowStart >> ssY),
                            _colEnd >> ssX, _rowEnd >> ssY, false, false, cBuf, dstOff, uvStride,
                            (int)Av1IntraMode.Dc, ref dummy, uvDim.W, uvDim.H, false, _edgeBuf, 128, bpc);
                        Av1IntraPrediction.PredictCfl(cBuf, dstOff, uvStride, _edgeBuf, 128, uvDim.W * 4, uvDim.H * 4, impl, _cflAc, alpha, bpc);
                    }
                }
                else if (palSzUv > 0)
                {
                    int uvOff = uvOrigin + (((_by >> ssY) * 4) * uvStride) + ((_bx >> ssX) * 4);
                    Av1IntraPrediction.PredictPalette(uBuf, uvOff, uvStride, _curPal.AsSpan(8, 8), _palIdxUv, cbw4 * 4, cbh4 * 4);
                    Av1IntraPrediction.PredictPalette(vBuf, uvOff, uvStride, _curPal.AsSpan(16, 8), _palIdxUv, cbw4 * 4, cbh4 * 4);
                }

                Av1EdgeFlags trFlag = (ssX, ssY) switch
                {
                    (1, 1) => Av1EdgeFlags.I420TopHasRight,
                    (1, 0) => Av1EdgeFlags.I422TopHasRight,
                    _ => Av1EdgeFlags.I444TopHasRight
                };
                Av1EdgeFlags blFlag = (ssX, ssY) switch
                {
                    (1, 1) => Av1EdgeFlags.I420LeftHasBottom,
                    (1, 0) => Av1EdgeFlags.I422LeftHasBottom,
                    _ => Av1EdgeFlags.I444LeftHasBottom
                };
                int subCw4 = Math.Min(cw4, (initX + 16) >> ssX);
                bool uvSbTr = ((initX + 16) >> ssX) < cw4 || (initY == 0 && (intraEdgeFlags & trFlag) != 0);
                bool uvSbBl = initX == 0 && (((initY + 16) >> ssY) < ch4 || (intraEdgeFlags & blFlag) != 0);

                for (int pl = 0; pl < 2; pl++)
                {
                    Span<TPixel> cBuf = pl == 0 ? uBuf : vBuf;
                    byte[] aCc = pl == 0 ? _a.CCoefU : _a.CCoefV;
                    byte[] lCc = pl == 0 ? _left.CCoefU : _left.CCoefV;
                    int cdq = dqBase + ((1 + pl) * 2);
                    for (int y = initY >> ssY; y < subCh4; y += uvDim.H)
                    {
                        int curBy = _by + (y << ssY);
                        int ypos = curBy >> ssY;
                        for (int x = initX >> ssX; x < subCw4; x += uvDim.W)
                        {
                            int curBx = _bx + (x << ssX);
                            int xpos = curBx >> ssX;
                            int dstOff = uvOrigin + ((ypos * 4) * uvStride) + (xpos * 4);
                            int alpha = pl == 0 ? cflAlphaU : cflAlphaV;
                            if (!((uvMode == (int)Av1IntraMode.Cfl && alpha != 0) || palSzUv > 0))
                            {
                                bool hasTr = !(x + uvDim.W >= subCw4 && (y > (initY >> ssY) || !uvSbTr));
                                bool hasBl = !(x > (initX >> ssX) || (!uvSbBl && y + uvDim.H >= subCh4));
                                int angle = uvAngle;
                                int modeUse = uvMode == (int)Av1IntraMode.Cfl ? (int)Av1IntraMode.Dc : uvMode;
                                int impl = Av1IntraPrediction.PrepareEdges(
                                    xpos, xpos > (_colStart >> ssX), ypos, ypos > (_rowStart >> ssY),
                                    _colEnd >> ssX, _rowEnd >> ssY, hasTr, hasBl, cBuf, dstOff, uvStride,
                                    modeUse, ref angle, uvDim.W, uvDim.H, edgeFlt, _edgeBuf, 128, bpc);
                                Av1IntraPrediction.Predict(
                                    cBuf, dstOff, uvStride, _edgeBuf, 128,
                                    uvDim.W * 4, uvDim.H * 4, impl, angle,
                                    ((_f.Bw4 * 4) + ssX - ((curBx & ~ssX) * 4)) >> ssX,
                                    ((_f.Bh4 * 4) + ssY - ((curBy & ~ssY) * 4)) >> ssY, bpc, isSmUv, edgeFlt);
                            }

                            if (!skip)
                            {
                                int eob = Av1CoeffDecoder.DecodeCoefficients(
                                    ref msac, _cdfPtr, _fh, _seq, aCc, cbx4 + x, lCc, cby4 + y,
                                    uvTx, bs, segId, true, yMode, yAngle, uvMode, 1 + pl, Av1TxType.DctDct,
                                    _coeff, _levels, _activeDq[cdq], _activeDq[cdq + 1],
                                    Av1QuantMatrices.GetTable(_fh, 1 + pl, uvTx), out Av1TxType txType, out byte resCtx);
                                lCc.AsSpan(cby4 + y, Math.Min((int)uvDim.H, (_f.Bh4 - curBy + ssY) >> ssY)).Fill(resCtx);
                                aCc.AsSpan(cbx4 + x, Math.Min((int)uvDim.W, (_f.Bw4 - curBx + ssX) >> ssX)).Fill(resCtx);
                                if (eob >= 0)
                                    Av1InverseTransform.AddInverseTransform(cBuf, dstOff, uvStride, _coeff, eob, uvTx, txType, bpc, _scratch.ItxTmp);
                            }
                            else
                            {
                                lCc.AsSpan(cby4 + y, uvDim.H).Fill(0x40);
                                aCc.AsSpan(cbx4 + x, uvDim.W).Fill(0x40);
                            }
                        }
                    }
                }
            }
        }
    }

    private int ReadSegId(ref Av1MsacDecoder msac, bool haveTop, bool haveLeft, bool skip)
    {
        int segCtx;
        int predSegId;
        int stride = _f.Bw4;
        int curIdx = (_by * stride) + _bx;
        if (haveLeft && haveTop)
        {
            int l = _f.SegMap[curIdx - 1];
            int a = _f.SegMap[curIdx - stride];
            int al = _f.SegMap[curIdx - stride - 1];
            segCtx = (l == a && al == l) ? 2 : (l == a || al == l || a == al) ? 1 : 0;
            predSegId = a == al ? a : l;
        }
        else
        {
            segCtx = 0;
            predSegId = haveLeft ? _f.SegMap[curIdx - 1] : (haveTop ? _f.SegMap[curIdx - stride] : 0);
        }
        if (skip) return predSegId;
        int diff = msac.ReadSymbolAdapt(_cdfPtr.SegId(segCtx), 7);
        int lastActive = _fh.SegLastActiveId;
        int segId = NegDeinterleave(diff, predSegId, lastActive + 1);
        return (uint)segId > (uint)lastActive ? 0 : segId;
    }

    private static int NegDeinterleave(int diff, int r, int max)
    {
        if (r == 0) return diff;
        if (r >= max - 1) return max - diff - 1;
        if (2 * r < max)
            return diff <= 2 * r ? ((diff & 1) != 0 ? r + ((diff + 1) >> 1) : r - (diff >> 1)) : diff;
        return diff <= 2 * (max - r - 1) ? ((diff & 1) != 0 ? r + ((diff + 1) >> 1) : r - (diff >> 1)) : max - (diff + 1);
    }

    private void ReadDeltaQAndLf(ref Av1MsacDecoder msac, Av1BlockSize bs, bool skip)
    {
        int prevQ = _lastQIdx;
        Av1BlockSize sbBs = _seq.Use128x128Superblock ? Av1BlockSize.Block128x128 : Av1BlockSize.Block64x64;
        bool haveDeltaQ = _fh.DeltaQPresent && (bs != sbBs || !skip);
        Span<sbyte> prevLf = stackalloc sbyte[4];
        _lastDeltaLf.CopyTo(prevLf);

        if (haveDeltaQ)
        {
            int dq = msac.ReadSymbolAdapt4(_cdfPtr.DeltaQ());
            if (dq == 3)
            {
                int bits = 1 + (int)msac.ReadBools(3);
                dq = (int)msac.ReadBools(bits) + 1 + (1 << bits);
            }
            if (dq != 0)
            {
                if (msac.ReadBoolEqui() != 0) dq = -dq;
                dq <<= _fh.DeltaQResLog2;
            }
            _lastQIdx = Math.Clamp(_lastQIdx + dq, 1, 255);

            if (_fh.DeltaLfPresent)
            {
                int nLfs = _fh.DeltaLfMulti ? (_f.IsMono ? 2 : 4) : 1;
                for (int i = 0; i < nLfs; i++)
                {
                    int dlf = msac.ReadSymbolAdapt4(_cdfPtr.DeltaLf(i + (_fh.DeltaLfMulti ? 1 : 0)));
                    if (dlf == 3)
                    {
                        int bits = 1 + (int)msac.ReadBools(3);
                        dlf = (int)msac.ReadBools(bits) + 1 + (1 << bits);
                    }
                    if (dlf != 0)
                    {
                        if (msac.ReadBoolEqui() != 0) dlf = -dlf;
                        dlf <<= _fh.DeltaLfResLog2;
                    }
                    _lastDeltaLf[i] = (sbyte)Math.Clamp(_lastDeltaLf[i] + dlf, -63, 63);
                }
            }
        }

        if (_lastQIdx == _fh.BaseQIdx)
            _activeDq = _f.FrameDq;
        else if (_lastQIdx != prevQ)
        {
            Av1FrameState<TPixel>.InitQuantTables(_seq, _fh, _lastQIdx, _dqMem);
            _activeDq = _dqMem;
        }

        if (_lastDeltaLf[0] == 0 && _lastDeltaLf[1] == 0 && _lastDeltaLf[2] == 0 && _lastDeltaLf[3] == 0)
            _activeLfLvl = _f.FrameLfLvl;
        else if (!prevLf.SequenceEqual(_lastDeltaLf))
        {
            Av1FrameState<TPixel>.CalcLfValues(_fh, _lastDeltaLf, _lfLvlMem);
            _activeLfLvl = _lfLvlMem;
        }
    }

    private void RecordBlockMetadata(int bw4, int bh4, int w4, int h4, int segId, bool skip, Av1TxSize tx, Av1TxSize uvTx, bool hasChroma)
    {
        Av1TxDim td = Av1Tables.TxfmDimensions[(int)tx];
        Av1TxDim uvd = Av1Tables.TxfmDimensions[(int)uvTx];
        byte twl4c = (byte)Math.Min((int)td.LogW, 2);
        byte thl4c = (byte)Math.Min((int)td.LogH, 2);
        byte yLpfPacked = (byte)(twl4c | (thl4c << 4));
        byte uvTwl4c = (byte)(uvd.LogW > 0 ? 1 : 0);
        byte uvThl4c = (byte)(uvd.LogH > 0 ? 1 : 0);
        byte uvLpfPacked = (byte)(uvTwl4c | (uvThl4c << 4));

        byte lyV = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, Av1Constants.IntraFrame, 0, 0)];
        byte lyH = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, Av1Constants.IntraFrame, 1, 0)];
        byte lu = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, Av1Constants.IntraFrame, 2, 0)];
        byte lv = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, Av1Constants.IntraFrame, 3, 0)];
        int stride = _f.Bw4;
        int bx4 = _bx & 31, by4 = _by & 31;

        for (int y = 0; y < h4; y++)
        {
            int row = ((_by + y) * stride) + _bx;
            _f.SegMap.AsSpan(row, w4).Fill((byte)segId);
            _f.SkipMap.AsSpan(row, w4).Fill(skip ? (byte)1 : (byte)0);
            _f.TxLpfY.AsSpan(row, w4).Fill(yLpfPacked);
            for (int x = 0; x < w4; x++)
            {
                _f.LfLevelY[(row + x) * 2] = lyV;
                _f.LfLevelY[((row + x) * 2) + 1] = lyH;
            }
        }

        // Record exact loop-filter vertical/horizontal edge widths (mask_edges_intra)
        for (int y = 0; y < h4; y++)
        {
            int r = (_by + y) * stride;
            byte lVal = _bx > _colStart ? _left.TxLpfY[by4 + y] : (byte)2;
            _f.LfMaskYV[r + _bx] = (byte)(4 << Math.Min(twl4c, lVal));
            for (int x = td.W; x < w4; x += td.W)
                _f.LfMaskYV[r + _bx + x] = (byte)(4 << twl4c);
        }
        for (int x = 0; x < w4; x++)
        {
            byte aVal = _by > _rowStart ? _a.TxLpfY[bx4 + x] : (byte)2;
            _f.LfMaskYH[(_by * stride) + _bx + x] = (byte)(4 << Math.Min(thl4c, aVal));
            for (int y = td.H; y < h4; y += td.H)
                _f.LfMaskYH[((_by + y) * stride) + _bx + x] = (byte)(4 << thl4c);
        }
        _left.TxLpfY.AsSpan(by4, h4).Fill(twl4c);
        _a.TxLpfY.AsSpan(bx4, w4).Fill(thl4c);

        if (hasChroma)
        {
            int ssX = _f.SubX, ssY = _f.SubY;
            int cbw4 = (stride + ssX) >> ssX;
            int cbh4 = (_f.Bh4 + ssY) >> ssY;
            int cbx = _bx >> ssX, cby = _by >> ssY;
            int cw4 = Math.Min(cbw4 - cbx, (bw4 + ssX) >> ssX);
            int ch4 = Math.Min(cbh4 - cby, (bh4 + ssY) >> ssY);
            if (cw4 > 0 && ch4 > 0)
            {
                int cbx4 = bx4 >> ssX, cby4 = by4 >> ssY;
                for (int y = 0; y < ch4; y++)
                {
                    int crow = ((cby + y) * cbw4) + cbx;
                    _f.TxLpfUv.AsSpan(crow, cw4).Fill(uvLpfPacked);
                    _f.LfLevelU.AsSpan(crow, cw4).Fill(lu);
                    _f.LfLevelV.AsSpan(crow, cw4).Fill(lv);
                }
                for (int y = 0; y < ch4; y++)
                {
                    int r = (cby + y) * cbw4;
                    byte lVal = cbx > (_colStart >> ssX) ? _left.TxLpfUv[cby4 + y] : (byte)1;
                    _f.LfMaskUvV[r + cbx] = (byte)(4 + (2 * Math.Min(uvTwl4c, lVal)));
                    for (int x = uvd.W; x < cw4; x += uvd.W)
                        _f.LfMaskUvV[r + cbx + x] = (byte)(4 + (2 * uvTwl4c));
                }
                for (int x = 0; x < cw4; x++)
                {
                    byte aVal = cby > (_rowStart >> ssY) ? _a.TxLpfUv[cbx4 + x] : (byte)1;
                    _f.LfMaskUvH[(cby * cbw4) + cbx + x] = (byte)(4 + (2 * Math.Min(uvThl4c, aVal)));
                    for (int y = uvd.H; y < ch4; y += uvd.H)
                        _f.LfMaskUvH[((cby + y) * cbw4) + cbx + x] = (byte)(4 + (2 * uvThl4c));
                }
                _left.TxLpfUv.AsSpan(cby4, ch4).Fill(uvTwl4c);
                _a.TxLpfUv.AsSpan(cbx4, cw4).Fill(uvThl4c);
            }
        }
    }

    private void UpdateIntraContexts(
        int bx4, int by4, int bw4, int bh4, int cbx4, int cby4, int cbw4, int cbh4,
        Av1TxDim tDim, byte yModeNoFilt, byte uvMode, bool skip, int palSzY, int palSzUv, bool hasChroma)
    {
        _left.TxIntra.AsSpan(by4, bh4).Fill((sbyte)tDim.LogH);
        _left.Tx.AsSpan(by4, bh4).Fill((sbyte)tDim.LogH);
        _left.Mode.AsSpan(by4, bh4).Fill(yModeNoFilt);
        _left.PalSz.AsSpan(by4, bh4).Fill((byte)palSzY);
        _left.Intra.AsSpan(by4, bh4).Fill(1);
        _left.Skip.AsSpan(by4, bh4).Fill(skip ? (byte)1 : (byte)0);
        _palSzUvLeft.AsSpan(by4, bh4).Fill(hasChroma ? (byte)palSzUv : (byte)0);

        _a.TxIntra.AsSpan(bx4, bw4).Fill((sbyte)tDim.LogW);
        _a.Tx.AsSpan(bx4, bw4).Fill((sbyte)tDim.LogW);
        _a.Mode.AsSpan(bx4, bw4).Fill(yModeNoFilt);
        _a.PalSz.AsSpan(bx4, bw4).Fill((byte)palSzY);
        _a.Intra.AsSpan(bx4, bw4).Fill(1);
        _a.Skip.AsSpan(bx4, bw4).Fill(skip ? (byte)1 : (byte)0);
        _palSzUvAbove.AsSpan(bx4, bw4).Fill(hasChroma ? (byte)palSzUv : (byte)0);

        if (palSzY > 0)
        {
            ReadOnlySpan<ushort> py = _curPal.AsSpan(0, 8);
            for (int x = 0; x < bw4; x++) py.CopyTo(_alPalAbove.AsSpan((bx4 + x) * 8, 8));
            for (int y = 0; y < bh4; y++) py.CopyTo(_alPalLeft.AsSpan((by4 + y) * 8, 8));
        }

        if (hasChroma)
        {
            _left.UvMode.AsSpan(cby4, cbh4).Fill(uvMode);
            _a.UvMode.AsSpan(cbx4, cbw4).Fill(uvMode);
            if (palSzUv > 0)
            {
                for (int pl = 1; pl <= 2; pl++)
                {
                    ReadOnlySpan<ushort> cp = _curPal.AsSpan(pl * 8, 8);
                    for (int x = 0; x < bw4; x++) cp.CopyTo(_alPalAbove.AsSpan((pl * 256) + ((bx4 + x) * 8), 8));
                    for (int y = 0; y < bh4; y++) cp.CopyTo(_alPalLeft.AsSpan((pl * 256) + ((by4 + y) * 8), 8));
                }
            }
        }
    }

    private int ReadPalPlane(ref Av1MsacDecoder msac, int pl, int szCtx, int bx4, int by4)
    {
        int palSz = msac.ReadSymbolAdapt(_cdfPtr.PalSz(pl, szCtx), 6) + 2;
        Span<ushort> cache = stackalloc ushort[16];
        Span<ushort> used = stackalloc ushort[8];
        int lCache = pl != 0 ? _palSzUvLeft[by4] : _left.PalSz[by4];
        int aCache = (by4 & 15) != 0 ? (pl != 0 ? _palSzUvAbove[bx4] : _a.PalSz[bx4]) : 0;
        int lOff = (pl * 256) + (by4 * 8), aOff = (pl * 256) + (bx4 * 8);
        int li = 0, ai = 0, nCache = 0;

        while (li < lCache && ai < aCache)
        {
            ushort lv = _alPalLeft[lOff + li], av = _alPalAbove[aOff + ai];
            if (lv < av) { if (nCache == 0 || cache[nCache - 1] != lv) cache[nCache++] = lv; li++; }
            else { if (av == lv) li++; if (nCache == 0 || cache[nCache - 1] != av) cache[nCache++] = av; ai++; }
        }
        while (li < lCache) { ushort lv = _alPalLeft[lOff + li++]; if (nCache == 0 || cache[nCache - 1] != lv) cache[nCache++] = lv; }
        while (ai < aCache) { ushort av = _alPalAbove[aOff + ai++]; if (nCache == 0 || cache[nCache - 1] != av) cache[nCache++] = av; }

        int i = 0;
        for (int n = 0; n < nCache && i < palSz; n++)
            if (msac.ReadBoolEqui() != 0) used[i++] = cache[n];
        int nUsed = i;

        Span<ushort> pal = _curPal.AsSpan(pl * 8, 8);
        if (i < palSz)
        {
            int bpc = _seq.BitDepth;
            int max = (1 << bpc) - 1;
            int prev = pal[i++] = (ushort)msac.ReadBools(bpc);
            if (i < palSz)
            {
                int bits = bpc - 3 + (int)msac.ReadBools(2);
                int minStep = pl == 0 ? 1 : 0;
                do
                {
                    int delta = (int)msac.ReadBools(bits);
                    prev = pal[i++] = (ushort)Math.Min(prev + delta + minStep, max);
                    if (prev + minStep >= max)
                    {
                        while (i < palSz) pal[i++] = (ushort)max;
                        break;
                    }
                    bits = Math.Min(bits, 1 + Av1Constants.FloorLog2(max - prev - minStep));
                } while (i < palSz);
            }
            // Merge sorted used + new entries
            Span<ushort> merged = stackalloc ushort[8];
            int n = 0, m = nUsed;
            for (int k = 0; k < palSz; k++)
                merged[k] = (n < nUsed && (m >= palSz || used[n] <= pal[m])) ? used[n++] : pal[m++];
            merged.Slice(0, palSz).CopyTo(pal);
        }
        else
        {
            used.Slice(0, nUsed).CopyTo(pal);
        }
        return palSz;
    }

    private void ReadPalV(ref Av1MsacDecoder msac, int palSz)
    {
        Span<ushort> pal = _curPal.AsSpan(16, 8);
        int bpc = _seq.BitDepth;
        if (msac.ReadBoolEqui() != 0)
        {
            int bits = bpc - 4 + (int)msac.ReadBools(2);
            int max = (1 << bpc) - 1;
            int prev = pal[0] = (ushort)msac.ReadBools(bpc);
            for (int i = 1; i < palSz; i++)
            {
                int delta = (int)msac.ReadBools(bits);
                if (delta != 0 && msac.ReadBoolEqui() != 0) delta = -delta;
                prev = pal[i] = (ushort)((prev + delta) & max);
            }
        }
        else
        {
            for (int i = 0; i < palSz; i++)
                pal[i] = (ushort)msac.ReadBools(bpc);
        }
    }

    private void ReadPalIndices(ref Av1MsacDecoder msac, byte[] palIdx, int pl, int palSz, int w4, int h4, int bw4, int bh4)
    {
        int stride = bw4 * 4;
        int w = w4 * 4, h = h4 * 4, bh = bh4 * 4;
        palIdx[0] = (byte)msac.ReadUniform((uint)palSz);
        for (int i = 1; i < w + h - 1; i++)
        {
            int first = Math.Min(i, w - 1);
            int last = Math.Max(0, i - h + 1);
            int nDiag = 0;
            for (int j = first; j >= last; j--, nDiag++)
            {
                int row = i - j;
                int idx = (row * stride) + j;
                int oBase = nDiag * 8;
                uint mask = 0;
                int oIdx = 0;
                if (j == 0)
                {
                    _palCtx[nDiag] = 0;
                    byte v = palIdx[idx - stride]; _palOrder[oBase + oIdx++] = v; mask |= 1u << v;
                }
                else if (row == 0)
                {
                    _palCtx[nDiag] = 0;
                    byte v = palIdx[idx - 1]; _palOrder[oBase + oIdx++] = v; mask |= 1u << v;
                }
                else
                {
                    byte l = palIdx[idx - 1], t = palIdx[idx - stride], tl = palIdx[idx - stride - 1];
                    bool stl = t == l, sttl = t == tl, sll = l == tl;
                    if (stl && sttl && sll) { _palCtx[nDiag] = 4; _palOrder[oBase + oIdx++] = t; mask |= 1u << t; }
                    else if (stl) { _palCtx[nDiag] = 3; _palOrder[oBase + oIdx++] = t; mask |= 1u << t; _palOrder[oBase + oIdx++] = tl; mask |= 1u << tl; }
                    else if (sttl || sll) { _palCtx[nDiag] = 2; _palOrder[oBase + oIdx++] = tl; mask |= 1u << tl; byte o = sttl ? l : t; _palOrder[oBase + oIdx++] = o; mask |= 1u << o; }
                    else
                    {
                        _palCtx[nDiag] = 1;
                        byte mn = Math.Min(t, l), mx = Math.Max(t, l);
                        _palOrder[oBase + oIdx++] = mn; mask |= 1u << mn;
                        _palOrder[oBase + oIdx++] = mx; mask |= 1u << mx;
                        _palOrder[oBase + oIdx++] = tl; mask |= 1u << tl;
                    }
                }
                for (byte bit = 0; bit < 8; bit++)
                    if ((mask & (1u << bit)) == 0) _palOrder[oBase + oIdx++] = bit;
            }
            for (int j = first, m = 0; j >= last; j--, m++)
            {
                int sym = msac.ReadSymbolAdapt(_cdfPtr.ColorMap(pl, palSz - 2, _palCtx[m]), palSz - 1);
                palIdx[((i - j) * stride) + j] = _palOrder[(m * 8) + sym];
            }
        }
        // Pad invisible edges when block overhangs frame boundary
        if (w < stride)
            for (int y = 0; y < h; y++) palIdx.AsSpan((y * stride) + w, stride - w).Fill(palIdx[(y * stride) + w - 1]);
        if (h < bh)
            for (int y = h; y < bh; y++) palIdx.AsSpan((h - 1) * stride, stride).CopyTo(palIdx.AsSpan(y * stride, stride));
    }

    // IntraBC methods moved to partial helper in Av1TileDecoder.IntraBc.cs to stay well under 600 lines.
}
