// Ported from dav1d 1.4.1 src/decode.c, src/recon_tmpl.c & src/refmvs.c (BSD-2-Clause).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

internal sealed unsafe partial class Av1TileDecoder<TPixel> where TPixel : unmanaged
{
    private bool DecodeIntraBcBlock(
        ref Av1MsacDecoder msac, Av1BlockSize bs, Av1EdgeFlags intraEdgeFlags,
        int bw4, int bh4, int w4, int h4, int bx4, int by4, int cbx4, int cby4,
        int cbw4, int cbh4, int cw4, int ch4, int ssX, int ssY,
        int segId, bool skip, bool hasChroma)
    {
        Av1Mv predMv = FindIntraBcPredictor(bs, intraEdgeFlags, bw4, bh4, w4, h4);
        Av1Mv dv = predMv;
        ReadMvResidual(ref msac, ref dv);

        // Clip intrabc motion vector to decoded parts of current tile (decode.c lines 1330-1384)
        int borderLeft = _colStart * 4;
        int borderTop = _rowStart * 4;
        if (hasChroma)
        {
            if (bw4 < 2 && ssX != 0) borderLeft += 4;
            if (bh4 < 2 && ssY != 0) borderTop += 4;
        }
        int srcLeft = (_bx * 4) + (dv.X >> 3);
        int srcTop = (_by * 4) + (dv.Y >> 3);
        int srcRight = srcLeft + (bw4 * 4);
        int srcBottom = srcTop + (bh4 * 4);
        int borderRight = ((_colEnd + (bw4 - 1)) & ~(bw4 - 1)) * 4;

        if (srcLeft < borderLeft) { srcRight += borderLeft - srcLeft; srcLeft = borderLeft; }
        else if (srcRight > borderRight) { srcLeft -= srcRight - borderRight; srcRight = borderRight; }
        if (srcTop < borderTop) { srcBottom += borderTop - srcTop; srcTop = borderTop; }

        int sbShiftLog = _seq.Use128x128Superblock ? 7 : 6;
        int sbx = ((_bx * 4) >> sbShiftLog) << sbShiftLog;
        int sby = ((_by * 4) >> sbShiftLog) << sbShiftLog;
        int sbSize = 1 << sbShiftLog;

        if (srcBottom > sby && srcRight > sbx)
        {
            if (srcTop - borderTop >= srcBottom - sby) { srcTop -= srcBottom - sby; srcBottom = sby; }
            else if (srcLeft - borderLeft >= srcRight - sbx) { srcLeft -= srcRight - sbx; srcRight = sbx; }
        }
        if (srcBottom > sby + sbSize) { srcTop -= srcBottom - (sby + sbSize); srcBottom = sby + sbSize; }
        if (srcBottom > sby && srcRight > sbx) return false;

        dv.X = (short)((srcLeft - (_bx * 4)) * 8);
        dv.Y = (short)((srcTop - (_by * 4)) * 8);

        // Read var-tx split tree
        Span<ushort> txSplit = stackalloc ushort[2];
        int layout = _f.IsMono ? 0 : (_f.SubY == 1 ? 1 : (_f.SubX == 1 ? 2 : 3));
        var maxYTx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + 0];
        var uvTx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + layout];
        if (!skip && (_fh.SegLossless[segId] || maxYTx == Av1TxSize.Tx4x4))
        {
            maxYTx = uvTx = Av1TxSize.Tx4x4;
            if (_fh.TxMode == Av1TxMode.Select)
            {
                _left.Tx.AsSpan(by4, bh4).Clear();
                _a.Tx.AsSpan(bx4, bw4).Clear();
            }
        }
        else if (_fh.TxMode != Av1TxMode.Select || skip)
        {
            if (_fh.TxMode == Av1TxMode.Select)
            {
                ReadOnlySpan<byte> bDim = Av1Tables.BlockDimensions.Slice((int)bs * 4, 4);
                _left.Tx.AsSpan(by4, bh4).Fill((sbyte)bDim[3]);
                _a.Tx.AsSpan(bx4, bw4).Fill((sbyte)bDim[2]);
            }
        }
        else
        {
            Av1TxDim ytx = Av1Tables.TxfmDimensions[(int)maxYTx];
            int savedBx = _bx, savedBy = _by;
            for (int y = 0, yOff = 0; y < bh4; y += ytx.H, yOff++)
            {
                for (int x = 0, xOff = 0; x < bw4; x += ytx.W, xOff++)
                {
                    _bx = savedBx + x; _by = savedBy + y;
                    ReadTxTree(ref msac, maxYTx, 0, txSplit, xOff, yOff);
                }
            }
            _bx = savedBx; _by = savedBy;
        }

        // Copy IntraBC prediction pixels from current frame (integer pixel shift, clamped to frame)
        CopyIntraBcPlane(_f.PlaneY.Span, _f.PlaneY.OriginOffset, _f.PlaneY.Stride, _f.Bw4 * 4, _f.Bh4 * 4, _bx * 4, _by * 4, bw4 * 4, bh4 * 4, dv.X >> 3, dv.Y >> 3);
        if (hasChroma && _f.PlaneU is not null && _f.PlaneV is not null)
        {
            int cDstX = (_bx >> ssX) * 4;
            int cDstY = (_by >> ssY) * 4;
            int cDx = dv.X >> (3 + ssX);
            int cDy = dv.Y >> (3 + ssY);
            int cpw = (bw4 << (bw4 == ssX ? 1 : 0)) * (4 >> ssX);
            int cph = (bh4 << (bh4 == ssY ? 1 : 0)) * (4 >> ssY);
            int uvMaxW = (_f.Bw4 * 4) >> ssX;
            int uvMaxH = (_f.Bh4 * 4) >> ssY;
            CopyIntraBcPlane(_f.PlaneU.Span, _f.PlaneU.OriginOffset, _f.PlaneU.Stride, uvMaxW, uvMaxH, cDstX, cDstY, cpw, cph, cDx, cDy);
            CopyIntraBcPlane(_f.PlaneV.Span, _f.PlaneV.OriginOffset, _f.PlaneV.Stride, uvMaxW, uvMaxH, cDstX, cDstY, cpw, cph, cDx, cDy);
        }

        // Decode & add residuals
        if (!skip)
        {
            int dqBase = segId * 6;
            Av1TxDim tDim = Av1Tables.TxfmDimensions[(int)maxYTx];
            Av1TxDim uvDim = Av1Tables.TxfmDimensions[(int)uvTx];
            int savedBx = _bx, savedBy = _by;

            for (int initY = 0; initY < h4; initY += 16)
            {
                int subH4 = Math.Min(h4, initY + 16);
                for (int initX = 0; initX < w4; initX += 16)
                {
                    int subW4 = Math.Min(w4, initX + 16);
                    int yOff = initY != 0 ? 1 : 0;
                    for (int y = initY; y < subH4; y += tDim.H, yOff++)
                    {
                        int xOff = initX != 0 ? 1 : 0;
                        for (int x = initX; x < subW4; x += tDim.W, xOff++)
                        {
                            _bx = savedBx + x; _by = savedBy + y;
                            ReadCoefTree(ref msac, bs, segId, maxYTx, 0, txSplit, xOff, yOff, dqBase);
                        }
                    }

                    if (!hasChroma || _f.PlaneU is null || _f.PlaneV is null) continue;
                    int subCh4 = Math.Min(ch4, (initY + 16) >> ssY);
                    int subCw4 = Math.Min(cw4, (initX + 16) >> ssX);
                    for (int pl = 0; pl < 2; pl++)
                    {
                        Span<TPixel> cBuf = pl == 0 ? _f.PlaneU.Span : _f.PlaneV.Span;
                        int uvStride = _f.PlaneU.Stride;
                        byte[] aCc = pl == 0 ? _a.CCoefU : _a.CCoefV;
                        byte[] lCc = pl == 0 ? _left.CCoefU : _left.CCoefV;
                        int cdq = dqBase + ((1 + pl) * 2);
                        for (int y = initY >> ssY; y < subCh4; y += uvDim.H)
                        {
                            int curBy = savedBy + (y << ssY);
                            for (int x = initX >> ssX; x < subCw4; x += uvDim.W)
                            {
                                int curBx = savedBx + (x << ssX);
                                Av1TxType lumaTxtp = _txtpMap[((by4 + (y << ssY)) * 32) + bx4 + (x << ssX)];
                                int eob = Av1CoeffDecoder.DecodeCoefficients(
                                    ref msac, _cdfPtr, _fh, _seq, aCc, cbx4 + x, lCc, cby4 + y,
                                    uvTx, bs, segId, false, 0, 0, 0, 1 + pl, lumaTxtp,
                                    _coeff, _levels, _activeDq[cdq], _activeDq[cdq + 1],
                                    Av1QuantMatrices.GetTable(_fh, 1 + pl, uvTx), out Av1TxType txType, out byte resCtx);
                                lCc.AsSpan(cby4 + y, Math.Min((int)uvDim.H, (_f.Bh4 - curBy + ssY) >> ssY)).Fill(resCtx);
                                aCc.AsSpan(cbx4 + x, Math.Min((int)uvDim.W, (_f.Bw4 - curBx + ssX) >> ssX)).Fill(resCtx);
                                if (eob >= 0)
                                {
                                    int dstOff = _f.PlaneU.OriginOffset + (((curBy >> ssY) * 4) * uvStride) + ((curBx >> ssX) * 4);
                                    Av1InverseTransform.AddInverseTransform(cBuf, dstOff, uvStride, _coeff, eob, uvTx, txType, _seq.BitDepth, _scratch.ItxTmp);
                                }
                            }
                        }
                    }
                }
            }
            _bx = savedBx; _by = savedBy;
        }
        else
        {
            _left.LCoef.AsSpan(by4, bh4).Fill(0x40);
            _a.LCoef.AsSpan(bx4, bw4).Fill(0x40);
            if (hasChroma)
            {
                _left.CCoefU.AsSpan(cby4, cbh4).Fill(0x40); _left.CCoefV.AsSpan(cby4, cbh4).Fill(0x40);
                _a.CCoefU.AsSpan(cbx4, cbw4).Fill(0x40); _a.CCoefV.AsSpan(cbx4, cbw4).Fill(0x40);
            }
        }

        // Update contexts & IntraBC MV map
        ReadOnlySpan<byte> bDim2 = Av1Tables.BlockDimensions.Slice((int)bs * 4, 4);
        _left.TxIntra.AsSpan(by4, bh4).Fill((sbyte)bDim2[3]);
        _left.Mode.AsSpan(by4, bh4).Clear();
        _left.PalSz.AsSpan(by4, bh4).Clear();
        _palSzUvLeft.AsSpan(by4, bh4).Clear();
        _left.Intra.AsSpan(by4, bh4).Clear();
        _left.Skip.AsSpan(by4, bh4).Fill(skip ? (byte)1 : (byte)0);

        _a.TxIntra.AsSpan(bx4, bw4).Fill((sbyte)bDim2[2]);
        _a.Mode.AsSpan(bx4, bw4).Clear();
        _a.PalSz.AsSpan(bx4, bw4).Clear();
        _palSzUvAbove.AsSpan(bx4, bw4).Clear();
        _a.Intra.AsSpan(bx4, bw4).Clear();
        _a.Skip.AsSpan(bx4, bw4).Fill(skip ? (byte)1 : (byte)0);
        if (hasChroma) { _left.UvMode.AsSpan(cby4, cbh4).Clear(); _a.UvMode.AsSpan(cbx4, cbw4).Clear(); }

        RecordBlockMetadata(bw4, bh4, w4, h4, segId, skip, maxYTx, uvTx, hasChroma);
        SplatIntraBc(bs, bw4, bh4, dv);
        return true;
    }

    private void ReadTxTree(ref Av1MsacDecoder msac, Av1TxSize from, int depth, scoped Span<ushort> masks, int xOff, int yOff)
    {
        int bx4 = _bx & 31, by4 = _by & 31;
        Av1TxDim td = Av1Tables.TxfmDimensions[(int)from];
        int isSplit = 0;
        if (depth < 2 && from > Av1TxSize.Tx4x4)
        {
            int cat = 2 * ((int)Av1TxSize.Tx64x64 - td.MaxLog) - depth;
            int ctx = (_a.Tx[bx4] < td.LogW ? 1 : 0) + (_left.Tx[by4] < td.LogH ? 1 : 0);
            isSplit = msac.ReadBoolAdapt(_cdfPtr.TxPart(cat, ctx));
            if (isSplit != 0) masks[depth] |= (ushort)(1 << ((yOff * 4) + xOff));
        }

        if (isSplit != 0 && td.MaxLog > (int)Av1TxSize.Tx8x8)
        {
            var sub = (Av1TxSize)td.Sub;
            Av1TxDim sd = Av1Tables.TxfmDimensions[(int)sub];
            int savedBx = _bx, savedBy = _by;
            ReadTxTree(ref msac, sub, depth + 1, masks, xOff * 2, yOff * 2);
            if (td.LogW >= td.LogH && savedBx + sd.W < _f.Bw4) { _bx = savedBx + sd.W; _by = savedBy; ReadTxTree(ref msac, sub, depth + 1, masks, (xOff * 2) + 1, yOff * 2); }
            if (td.LogH >= td.LogW && savedBy + sd.H < _f.Bh4)
            {
                _bx = savedBx; _by = savedBy + sd.H;
                ReadTxTree(ref msac, sub, depth + 1, masks, xOff * 2, (yOff * 2) + 1);
                if (td.LogW >= td.LogH && savedBx + sd.W < _f.Bw4) { _bx = savedBx + sd.W; ReadTxTree(ref msac, sub, depth + 1, masks, (xOff * 2) + 1, (yOff * 2) + 1); }
            }
            _bx = savedBx; _by = savedBy;
        }
        else
        {
            _left.Tx.AsSpan(by4, td.H).Fill(isSplit != 0 ? (sbyte)0 : (sbyte)td.LogH);
            _a.Tx.AsSpan(bx4, td.W).Fill(isSplit != 0 ? (sbyte)0 : (sbyte)td.LogW);
        }
    }

    private void ReadCoefTree(ref Av1MsacDecoder msac, Av1BlockSize bs, int segId, Av1TxSize ytx, int depth, scoped ReadOnlySpan<ushort> masks, int xOff, int yOff, int dqBase)
    {
        Av1TxDim td = Av1Tables.TxfmDimensions[(int)ytx];
        if (depth < 2 && (masks[depth] & (1 << ((yOff * 4) + xOff))) != 0)
        {
            var sub = (Av1TxSize)td.Sub;
            Av1TxDim sd = Av1Tables.TxfmDimensions[(int)sub];
            int savedBx = _bx, savedBy = _by;
            ReadCoefTree(ref msac, bs, segId, sub, depth + 1, masks, xOff * 2, yOff * 2, dqBase);
            if (td.W >= td.H && savedBx + sd.W < _f.Bw4) { _bx = savedBx + sd.W; _by = savedBy; ReadCoefTree(ref msac, bs, segId, sub, depth + 1, masks, (xOff * 2) + 1, yOff * 2, dqBase); }
            if (td.H >= td.W && savedBy + sd.H < _f.Bh4)
            {
                _bx = savedBx; _by = savedBy + sd.H;
                ReadCoefTree(ref msac, bs, segId, sub, depth + 1, masks, xOff * 2, (yOff * 2) + 1, dqBase);
                if (td.W >= td.H && savedBx + sd.W < _f.Bw4) { _bx = savedBx + sd.W; ReadCoefTree(ref msac, bs, segId, sub, depth + 1, masks, (xOff * 2) + 1, (yOff * 2) + 1, dqBase); }
            }
            _bx = savedBx; _by = savedBy;
            return;
        }

        int bx4 = _bx & 31, by4 = _by & 31;
        int eob = Av1CoeffDecoder.DecodeCoefficients(
            ref msac, _cdfPtr, _fh, _seq, _a.LCoef, bx4, _left.LCoef, by4,
            ytx, bs, segId, false, 0, 0, 0, 0, Av1TxType.DctDct,
            _coeff, _levels, _activeDq[dqBase], _activeDq[dqBase + 1],
            Av1QuantMatrices.GetTable(_fh, 0, ytx), out Av1TxType txType, out byte resCtx);
        _left.LCoef.AsSpan(by4, Math.Min((int)td.H, _f.Bh4 - _by)).Fill(resCtx);
        _a.LCoef.AsSpan(bx4, Math.Min((int)td.W, _f.Bw4 - _bx)).Fill(resCtx);
        for (int yy = 0; yy < td.H; yy++)
            _txtpMap.AsSpan(((by4 + yy) * 32) + bx4, td.W).Fill(txType);

        if (eob >= 0)
        {
            int dstOff = _f.PlaneY.OriginOffset + ((_by * 4) * _f.PlaneY.Stride) + (_bx * 4);
            Av1InverseTransform.AddInverseTransform(_f.PlaneY.Span, dstOff, _f.PlaneY.Stride, _coeff, eob, ytx, txType, _seq.BitDepth, _scratch.ItxTmp);
        }
    }

    private Av1Mv FindIntraBcPredictor(Av1BlockSize bs, Av1EdgeFlags edgeFlags, int bw4, int bh4, int w4, int h4)
    {
        if (_intraBcMap is not null)
        {
            Span<Av1Mv> mvs = stackalloc Av1Mv[8];
            Span<int> weights = stackalloc int[8];
            int cnt = 0;
            int tw4 = _colEnd - _colStart;
            int lx = _bx - _colStart, ly = _by - _rowStart;
            int maxRows = Math.Min((ly + 1) >> 1, 2 + (bh4 > 1 ? 1 : 0));
            int maxCols = Math.Min((lx + 1) >> 1, 2 + (bw4 > 1 ? 1 : 0));

            if (ly > 0) ScanIntraBcRow(mvs, weights, ref cnt, lx, ly - 1, tw4, bw4, w4, maxRows, bw4 >= 16 ? 4 : 1);
            if (lx > 0) ScanIntraBcCol(mvs, weights, ref cnt, lx - 1, ly, tw4, bh4, h4, maxCols, bh4 >= 16 ? 4 : 1);
            if (ly > 0 && (edgeFlags & Av1EdgeFlags.I444TopHasRight) != 0 && Math.Max(bw4, bh4) <= 16 && _bx + bw4 < _colEnd)
                AddCandidate(mvs, weights, ref cnt, _intraBcMap[((ly - 1) * tw4) + lx + bw4], 4);
            int nearestCnt = cnt;
            for (int n = 0; n < nearestCnt; n++) weights[n] += 640;
            if (lx > 0 && ly > 0)
                AddCandidate(mvs, weights, ref cnt, _intraBcMap[((ly - 1) * tw4) + lx - 1], 4);
            SortCandidatesDescending(mvs, weights, 0, nearestCnt);
            SortCandidatesDescending(mvs, weights, nearestCnt, cnt);
            if (cnt >= 1 && !mvs[0].IsZero) return mvs[0];
            if (cnt >= 2 && !mvs[1].IsZero) return mvs[1];
        }

        int sb128 = _seq.Use128x128Superblock ? 1 : 0;
        return _by - (16 << sb128) < _rowStart
            ? new Av1Mv { Y = 0, X = (short)(-(512 << sb128) - 2048) }
            : new Av1Mv { Y = (short)(-(512 << sb128)), X = 0 };
    }

    private static void SortCandidatesDescending(Span<Av1Mv> mvs, Span<int> weights, int start, int end)
    {
        for (int i = start + 1; i < end; i++)
        {
            Av1Mv mv = mvs[i];
            int wt = weights[i];
            int j = i - 1;
            while (j >= start && weights[j] < wt)
            {
                mvs[j + 1] = mvs[j];
                weights[j + 1] = weights[j];
                j--;
            }
            mvs[j + 1] = mv;
            weights[j + 1] = wt;
        }
    }

    private void ScanIntraBcRow(Span<Av1Mv> mvs, Span<int> w, ref int cnt, int lx, int ry, int tw4, int bw4, int w4, int maxRows, int step)
    {
        var b = _intraBcMap![(ry * tw4) + lx];
        ReadOnlySpan<byte> bd = Av1Tables.BlockDimensions.Slice(b.BlockSize * 4, 4);
        int cbw = bd[0], len = Math.Max(step, Math.Min(bw4, cbw));
        if (bw4 <= cbw) { AddCandidate(mvs, w, ref cnt, b, len * (bw4 == 1 ? 2 : Math.Max(2, Math.Min(2 * maxRows, bd[1])))); return; }
        for (int x = 0; ;)
        {
            AddCandidate(mvs, w, ref cnt, b, len * 2);
            x += len; if (x >= w4) break;
            b = _intraBcMap[(ry * tw4) + lx + x];
            len = Math.Max(step, (int)Av1Tables.BlockDimensions[b.BlockSize * 4]);
        }
    }

    private void ScanIntraBcCol(Span<Av1Mv> mvs, Span<int> w, ref int cnt, int cx, int ly, int tw4, int bh4, int h4, int maxCols, int step)
    {
        var b = _intraBcMap![(ly * tw4) + cx];
        ReadOnlySpan<byte> bd = Av1Tables.BlockDimensions.Slice(b.BlockSize * 4, 4);
        int cbh = bd[1], len = Math.Max(step, Math.Min(bh4, cbh));
        if (bh4 <= cbh) { AddCandidate(mvs, w, ref cnt, b, len * (bh4 == 1 ? 2 : Math.Max(2, Math.Min(2 * maxCols, bd[0])))); return; }
        for (int y = 0; ;)
        {
            AddCandidate(mvs, w, ref cnt, b, len * 2);
            y += len; if (y >= h4) break;
            b = _intraBcMap[((ly + y) * tw4) + cx];
            len = Math.Max(step, (int)Av1Tables.BlockDimensions[(b.BlockSize * 4) + 1]);
        }
    }

    private static void AddCandidate(Span<Av1Mv> mvs, Span<int> weights, ref int cnt, Av1IntraBcBlockInfo b, int wt)
    {
        if (b.Ref != 0 || b.Mv.IsZero) return;
        for (int i = 0; i < cnt; i++)
            if (mvs[i].X == b.Mv.X && mvs[i].Y == b.Mv.Y) { weights[i] += wt; return; }
        if (cnt < 8) { mvs[cnt] = b.Mv; weights[cnt] = wt; cnt++; }
    }

    private void SplatIntraBc(Av1BlockSize bs, int bw4, int bh4, Av1Mv mv)
    {
        if (_intraBcMap is null) return;
        int tw4 = _colEnd - _colStart;
        int lx = _bx - _colStart, ly = _by - _rowStart;
        int cw = Math.Min(bw4, tw4 - lx), ch = Math.Min(bh4, (_rowEnd - _rowStart) - ly);
        var info = new Av1IntraBcBlockInfo { Mv = mv, BlockSize = (byte)bs, Ref = 0 };
        for (int y = 0; y < ch; y++) _intraBcMap.AsSpan(((ly + y) * tw4) + lx, cw).Fill(info);
    }

    private void ReadMvResidual(ref Av1MsacDecoder msac, ref Av1Mv mv)
    {
        int joint = msac.ReadSymbolAdapt4(_cdfPtr.MvJoint());
        if (joint is 2 or 3) mv.Y = (short)(mv.Y + ReadMvComponentDiff(ref msac, 0));
        if (joint is 1 or 3) mv.X = (short)(mv.X + ReadMvComponentDiff(ref msac, 1));
    }

    private int ReadMvComponentDiff(ref Av1MsacDecoder msac, int comp)
    {
        int sign = msac.ReadBoolAdapt(_cdfPtr.MvSign(comp));
        int cls = msac.ReadSymbolAdapt(_cdfPtr.MvClasses(comp), 10);
        int up;
        if (cls == 0) up = msac.ReadBoolAdapt(_cdfPtr.MvClass0(comp));
        else
        {
            up = 1 << cls;
            for (int n = 0; n < cls; n++) up |= msac.ReadBoolAdapt(_cdfPtr.MvClassN(comp, n)) << n;
        }
        int diff = ((up << 3) | (3 << 1) | 1) + 1;
        return sign != 0 ? -diff : diff;
    }

    private static void CopyIntraBcPlane(Span<TPixel> plane, int origin, int stride, int maxW, int maxH, int dstX, int dstY, int w, int h, int dx, int dy)
    {
        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp(dstY + y + dy, 0, maxH - 1);
            int dstRow = origin + ((dstY + y) * stride);
            int srcRow = origin + (sy * stride);
            for (int x = 0; x < w; x++)
            {
                int sx = Math.Clamp(dstX + x + dx, 0, maxW - 1);
                plane[dstRow + dstX + x] = plane[srcRow + sx];
            }
        }
    }
}
