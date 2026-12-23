// Ported from dav1d 1.4.1 src/env.h & src/lf_mask.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
namespace Morion.Graphics.Codecs.Av1;

internal sealed partial class Av1TileDecoder<TPixel> where TPixel : unmanaged
{
    private int GetIntraCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        if (haveLeft)
        {
            if (haveTop)
            {
                int ctx = _left.Intra[by4] + _a.Intra[bx4];
                return ctx + (ctx == 2 ? 1 : 0);
            }
            return _left.Intra[by4] * 2;
        }
        return haveTop ? _a.Intra[bx4] * 2 : 0;
    }

    private int GetFilterCtx(bool comp, int dir, int ref0, int bx4, int by4)
    {
        byte[] af = dir == 0 ? _a.FilterH : _a.FilterV;
        byte[] lf = dir == 0 ? _left.FilterH : _left.FilterV;
        int aFlt = (_a.Ref0[bx4] == ref0 || _a.Ref1[bx4] == ref0) ? af[bx4] : 3;
        int lFlt = (_left.Ref0[by4] == ref0 || _left.Ref1[by4] == ref0) ? lf[by4] : 3;
        int baseC = comp ? 4 : 0;
        if (aFlt == lFlt) return baseC + aFlt;
        if (aFlt == 3) return baseC + lFlt;
        if (lFlt == 3) return baseC + aFlt;
        return baseC + 3;
    }

    private int GetCompCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        if (haveTop)
        {
            if (haveLeft)
            {
                if (_a.CompType[bx4] != 0)
                    return _left.CompType[by4] != 0 ? 4 : 2 + ((byte)_left.Ref0[by4] >= 4 ? 1 : 0);
                if (_left.CompType[by4] != 0)
                    return 2 + ((byte)_a.Ref0[bx4] >= 4 ? 1 : 0);
                return ((_left.Ref0[by4] >= 4 ? 1 : 0) ^ (_a.Ref0[bx4] >= 4 ? 1 : 0));
            }
            return _a.CompType[bx4] != 0 ? 3 : (_a.Ref0[bx4] >= 4 ? 1 : 0);
        }
        if (haveLeft)
            return _left.CompType[by4] != 0 ? 3 : (_left.Ref0[by4] >= 4 ? 1 : 0);
        return 1;
    }

    private static bool HasUniComp(Av1BlockContext edge, int off) =>
        (edge.Ref0[off] < 4) == (edge.Ref1[off] < 4);

    private int GetCompDirCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        if (haveTop && haveLeft)
        {
            bool aIntra = _a.Intra[bx4] != 0;
            bool lIntra = _left.Intra[by4] != 0;
            if (aIntra && lIntra) return 2;
            if (aIntra || lIntra)
            {
                Av1BlockContext edge = aIntra ? _left : _a;
                int off = aIntra ? by4 : bx4;
                if (edge.CompType[off] == 0) return 2;
                return 1 + (HasUniComp(edge, off) ? 2 : 0);
            }
            bool aComp = _a.CompType[bx4] != 0;
            bool lComp = _left.CompType[by4] != 0;
            int aRef0 = _a.Ref0[bx4], lRef0 = _left.Ref0[by4];
            if (!aComp && !lComp)
                return 1 + (((aRef0 >= 4) == (lRef0 >= 4)) ? 2 : 0);
            if (!aComp || !lComp)
            {
                Av1BlockContext edge = aComp ? _a : _left;
                int off = aComp ? bx4 : by4;
                if (!HasUniComp(edge, off)) return 1;
                return 3 + (((aRef0 >= 4) == (lRef0 >= 4)) ? 1 : 0);
            }
            bool aUni = HasUniComp(_a, bx4);
            bool lUni = HasUniComp(_left, by4);
            if (!aUni && !lUni) return 0;
            if (!aUni || !lUni) return 2;
            return 3 + (((aRef0 == 4) == (lRef0 == 4)) ? 1 : 0);
        }
        if (haveTop || haveLeft)
        {
            Av1BlockContext edge = haveLeft ? _left : _a;
            int off = haveLeft ? by4 : bx4;
            if (edge.Intra[off] != 0 || edge.CompType[off] == 0) return 2;
            return HasUniComp(edge, off) ? 4 : 0;
        }
        return 2;
    }

    private int GetJntCompCtx(int ref0, int ref1, int bx4, int by4)
    {
        int r0Poc = _f.SavedRefOrderHint[ref0];
        int r1Poc = _f.SavedRefOrderHint[ref1];
        int d0 = Math.Abs(Av1Constants.GetRelativeDist(r0Poc, _fh.OrderHint, _seq.OrderHintBits));
        int d1 = Math.Abs(Av1Constants.GetRelativeDist(_fh.OrderHint, r1Poc, _seq.OrderHintBits));
        int offset = d0 == d1 ? 1 : 0;
        int aCtx = (_a.CompType[bx4] >= (byte)Av1CompType.Avg || _a.Ref0[bx4] == 6) ? 1 : 0;
        int lCtx = (_left.CompType[by4] >= (byte)Av1CompType.Avg || _left.Ref0[by4] == 6) ? 1 : 0;
        return (3 * offset) + aCtx + lCtx;
    }

    private int GetMaskCompCtx(int bx4, int by4)
    {
        int aCtx = _a.CompType[bx4] >= (byte)Av1CompType.Seg ? 1 : (_a.Ref0[bx4] == 6 ? 3 : 0);
        int lCtx = _left.CompType[by4] >= (byte)Av1CompType.Seg ? 1 : (_left.Ref0[by4] == 6 ? 3 : 0);
        return Math.Min(aCtx + lCtx, 5);
    }

    private int GetRefCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c0 = 0, c1 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] >= 4) c1++; else c0++;
            if (_a.CompType[bx4] != 0) { if (_a.Ref1[bx4] >= 4) c1++; else c0++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] >= 4) c1++; else c0++;
            if (_left.CompType[by4] != 0) { if (_left.Ref1[by4] >= 4) c1++; else c0++; }
        }
        return c0 == c1 ? 1 : (c0 < c1 ? 0 : 2);
    }

    private int GetFwdRefCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c01 = 0, c23 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] >= 0 && _a.Ref0[bx4] < 4) { if (_a.Ref0[bx4] < 2) c01++; else c23++; }
            if (_a.CompType[bx4] != 0 && _a.Ref1[bx4] >= 0 && _a.Ref1[bx4] < 4) { if (_a.Ref1[bx4] < 2) c01++; else c23++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] >= 0 && _left.Ref0[by4] < 4) { if (_left.Ref0[by4] < 2) c01++; else c23++; }
            if (_left.CompType[by4] != 0 && _left.Ref1[by4] >= 0 && _left.Ref1[by4] < 4) { if (_left.Ref1[by4] < 2) c01++; else c23++; }
        }
        return c01 == c23 ? 1 : (c01 < c23 ? 0 : 2);
    }

    private int GetFwdRef1Ctx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c0 = 0, c1 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] >= 0 && _a.Ref0[bx4] < 2) { if (_a.Ref0[bx4] == 0) c0++; else c1++; }
            if (_a.CompType[bx4] != 0 && _a.Ref1[bx4] >= 0 && _a.Ref1[bx4] < 2) { if (_a.Ref1[bx4] == 0) c0++; else c1++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] >= 0 && _left.Ref0[by4] < 2) { if (_left.Ref0[by4] == 0) c0++; else c1++; }
            if (_left.CompType[by4] != 0 && _left.Ref1[by4] >= 0 && _left.Ref1[by4] < 2) { if (_left.Ref1[by4] == 0) c0++; else c1++; }
        }
        return c0 == c1 ? 1 : (c0 < c1 ? 0 : 2);
    }

    private int GetFwdRef2Ctx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c0 = 0, c1 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if ((_a.Ref0[bx4] ^ 2) >= 0 && (_a.Ref0[bx4] ^ 2) < 2) { if (_a.Ref0[bx4] == 2) c0++; else c1++; }
            if (_a.CompType[bx4] != 0 && (_a.Ref1[bx4] ^ 2) >= 0 && (_a.Ref1[bx4] ^ 2) < 2) { if (_a.Ref1[bx4] == 2) c0++; else c1++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if ((_left.Ref0[by4] ^ 2) >= 0 && (_left.Ref0[by4] ^ 2) < 2) { if (_left.Ref0[by4] == 2) c0++; else c1++; }
            if (_left.CompType[by4] != 0 && (_left.Ref1[by4] ^ 2) >= 0 && (_left.Ref1[by4] ^ 2) < 2) { if (_left.Ref1[by4] == 2) c0++; else c1++; }
        }
        return c0 == c1 ? 1 : (c0 < c1 ? 0 : 2);
    }

    private int GetBwdRefCtx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c01 = 0, c2 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] >= 4) { if (_a.Ref0[bx4] == 6) c2++; else c01++; }
            if (_a.CompType[bx4] != 0 && _a.Ref1[bx4] >= 4) { if (_a.Ref1[bx4] == 6) c2++; else c01++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] >= 4) { if (_left.Ref0[by4] == 6) c2++; else c01++; }
            if (_left.CompType[by4] != 0 && _left.Ref1[by4] >= 4) { if (_left.Ref1[by4] == 6) c2++; else c01++; }
        }
        return c2 == c01 ? 1 : (c01 < c2 ? 0 : 2);
    }

    private int GetBwdRef1Ctx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c0 = 0, c1 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] == 4) c0++; else if (_a.Ref0[bx4] == 5) c1++;
            if (_a.CompType[bx4] != 0) { if (_a.Ref1[bx4] == 4) c0++; else if (_a.Ref1[bx4] == 5) c1++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] == 4) c0++; else if (_left.Ref0[by4] == 5) c1++;
            if (_left.CompType[by4] != 0) { if (_left.Ref1[by4] == 4) c0++; else if (_left.Ref1[by4] == 5) c1++; }
        }
        return c0 == c1 ? 1 : (c0 < c1 ? 0 : 2);
    }

    private int GetUniP1Ctx(int bx4, int by4, bool haveTop, bool haveLeft)
    {
        int c0 = 0, c12 = 0;
        if (haveTop && _a.Intra[bx4] == 0)
        {
            if (_a.Ref0[bx4] is >= 1 and <= 3) { if (_a.Ref0[bx4] == 1) c0++; else c12++; }
            if (_a.CompType[bx4] != 0 && _a.Ref1[bx4] is >= 1 and <= 3) { if (_a.Ref1[bx4] == 1) c0++; else c12++; }
        }
        if (haveLeft && _left.Intra[by4] == 0)
        {
            if (_left.Ref0[by4] is >= 1 and <= 3) { if (_left.Ref0[by4] == 1) c0++; else c12++; }
            if (_left.CompType[by4] != 0 && _left.Ref1[by4] is >= 1 and <= 3) { if (_left.Ref1[by4] == 1) c0++; else c12++; }
        }
        return c0 == c12 ? 1 : (c0 < c12 ? 0 : 2);
    }

    private int GetPrevFrameSegId(int w4, int h4)
    {
        byte[]? prev = _f.PrevSegMap;
        if (prev is null) return 0;
        int stride = _f.Bw4;
        int segId = 8;
        for (int y = 0; y < h4 && segId > 0; y++)
        {
            int row = ((_by + y) * stride) + _bx;
            for (int x = 0; x < w4; x++)
                if (prev[row + x] < segId) segId = prev[row + x];
        }
        return segId < 8 ? segId : 0;
    }

    private static bool FindOddZero(ReadOnlySpan<byte> buf, int start, int len)
    {
        for (int n = 0; n < len; n++)
        {
            int idx = start + (n * 2);
            if ((uint)idx < (uint)buf.Length && buf[idx] == 0) return true;
        }
        return false;
    }

    /// <summary>記錄 Inter 區塊之 Loop Filter 強度與變換邊界遮罩（對標 <c>dav1d_create_lf_mask_inter</c>）。</summary>
    private void RecordInterBlockMetadata(
        int bw4, int bh4, int w4, int h4,
        int segId, bool skip, sbyte ref0, bool isGlobalMv,
        Av1TxSize maxYTx, ReadOnlySpan<ushort> txSplit, Av1TxSize uvTx, bool hasChroma)
    {
        int stride = _f.Bw4;
        bool lfDisabled = _f.Fh.AllLossless || (_f.Fh.LfLevel[0] == 0 && _f.Fh.LfLevel[1] == 0);
        byte skipVal = skip ? (byte)1 : (byte)0;

        if (lfDisabled)
        {
            for (int y = 0; y < h4; y++)
            {
                int row = ((_by + y) * stride) + _bx;
                _f.SegMap.AsSpan(row, w4).Fill((byte)segId);
                _f.SkipMap.AsSpan(row, w4).Fill(skipVal);
            }
            return;
        }

        Av1TxDim uvd = Av1Tables.TxfmDimensions[(int)uvTx];
        byte uvTwl4c = (byte)(uvd.LogW > 0 ? 1 : 0);
        byte uvThl4c = (byte)(uvd.LogH > 0 ? 1 : 0);
        byte uvLpfPacked = (byte)(uvTwl4c | (uvThl4c << 4));

        int rf = ref0 + 1;
        int md = isGlobalMv ? 0 : 1;
        byte lyV = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, rf, 0, md)];
        byte lyH = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, rf, 1, md)];
        byte lu = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, rf, 2, md)];
        byte lv = _activeLfLvl[Av1FrameState<TPixel>.GetLfIndex(segId, rf, 3, md)];

        int bx4 = _bx & 31, by4 = _by & 31;

        for (int y = 0; y < h4; y++)
        {
            int row = ((_by + y) * stride) + _bx;
            _f.SegMap.AsSpan(row, w4).Fill((byte)segId);
            _f.SkipMap.AsSpan(row, w4).Fill(skipVal);
            int lyBase = row * 2;
            for (int x = 0; x < w4; x++)
            {
                _f.LfLevelY[lyBase + (x * 2)] = lyV;
                _f.LfLevelY[lyBase + (x * 2) + 1] = lyH;
            }
        }

        static byte ClampTx2(byte v) => v > 2 ? (byte)2 : v;

        if (skip)
        {
            Av1TxDim mdDim = Av1Tables.TxfmDimensions[(int)maxYTx];
            byte vwC = ClampTx2(mdDim.LogW);
            byte vhC = ClampTx2(mdDim.LogH);
            byte packedY = (byte)(vwC | (vhC << 4));

            for (int y = 0; y < h4; y++)
            {
                int r = (_by + y) * stride;
                _f.TxLpfY.AsSpan(r + _bx, w4).Fill(packedY);
                byte lVal = _bx > _colStart ? _left.TxLpfY[by4 + y] : (byte)2;
                _f.LfMaskYV[r + _bx] = (byte)(4 << Math.Min(vwC, lVal));
            }
            int topRow = _by * stride;
            for (int x = 0; x < w4; x++)
            {
                byte aVal = _by > _rowStart ? _a.TxLpfY[bx4 + x] : (byte)2;
                _f.LfMaskYH[topRow + _bx + x] = (byte)(4 << Math.Min(vhC, aVal));
            }
            _left.TxLpfY.AsSpan(by4, h4).Fill(vwC);
            _a.TxLpfY.AsSpan(bx4, w4).Fill(vhC);
        }
        else
        {
            // Fill per-4x4 tx size grids from txSplit tree
            Span<byte> txaV = stackalloc byte[w4 * h4];
            Span<byte> txaH = stackalloc byte[w4 * h4];
            Av1TxDim yt = Av1Tables.TxfmDimensions[(int)maxYTx];
            for (int y = 0, yOff = 0; y < h4; y += yt.H, yOff++)
            {
                for (int x = 0, xOff = 0; x < w4; x += yt.W, xOff++)
                    FillTxGrid(txaV, txaH, w4, h4, x, y, maxYTx, 0, txSplit, xOff, yOff);
            }

            // Store packed TxLpfY for cross-tile edges
            for (int y = 0; y < h4; y++)
            {
                int row = ((_by + y) * stride) + _bx;
                for (int x = 0; x < w4; x++)
                    _f.TxLpfY[row + x] = (byte)(ClampTx2(txaV[(y * w4) + x]) | (ClampTx2(txaH[(y * w4) + x]) << 4));
            }

            // Vertical edges (left block edge and inner tx edges)
            for (int y = 0; y < h4; y++)
            {
                int r = (_by + y) * stride;
                byte lVal = _bx > _colStart ? _left.TxLpfY[by4 + y] : (byte)2;
                _f.LfMaskYV[r + _bx] = (byte)(4 << Math.Min(ClampTx2(txaV[y * w4]), lVal));
                for (int x = 0; x < w4; )
                {
                    int step = 1 << txaV[(y * w4) + x];
                    if (x > 0)
                        _f.LfMaskYV[r + _bx + x] = (byte)(4 << Math.Min(ClampTx2(txaV[(y * w4) + x]), ClampTx2(txaV[(y * w4) + x - 1])));
                    x += step;
                }
            }

            // Horizontal edges (top block edge and inner tx edges)
            for (int x = 0; x < w4; x++)
            {
                byte aVal = _by > _rowStart ? _a.TxLpfY[bx4 + x] : (byte)2;
                _f.LfMaskYH[(_by * stride) + _bx + x] = (byte)(4 << Math.Min(ClampTx2(txaH[x]), aVal));
                for (int y = 0; y < h4; )
                {
                    int step = 1 << txaH[(y * w4) + x];
                    if (y > 0)
                        _f.LfMaskYH[((_by + y) * stride) + _bx + x] = (byte)(4 << Math.Min(ClampTx2(txaH[(y * w4) + x]), ClampTx2(txaH[((y - 1) * w4) + x])));
                    y += step;
                }
            }

            for (int y = 0; y < h4; y++) _left.TxLpfY[by4 + y] = ClampTx2(txaV[(y * w4) + w4 - 1]);
            for (int x = 0; x < w4; x++) _a.TxLpfY[bx4 + x] = ClampTx2(txaH[((h4 - 1) * w4) + x]);
        }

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
                    if (!skip)
                    {
                        for (int x = uvd.W; x < cw4; x += uvd.W)
                            _f.LfMaskUvV[r + cbx + x] = (byte)(4 + (2 * uvTwl4c));
                    }
                }
                for (int x = 0; x < cw4; x++)
                {
                    byte aVal = cby > (_rowStart >> ssY) ? _a.TxLpfUv[cbx4 + x] : (byte)1;
                    _f.LfMaskUvH[(cby * cbw4) + cbx + x] = (byte)(4 + (2 * Math.Min(uvThl4c, aVal)));
                    if (!skip)
                    {
                        for (int y = uvd.H; y < ch4; y += uvd.H)
                            _f.LfMaskUvH[((cby + y) * cbw4) + cbx + x] = (byte)(4 + (2 * uvThl4c));
                    }
                }
                _left.TxLpfUv.AsSpan(cby4, ch4).Fill(uvTwl4c);
                _a.TxLpfUv.AsSpan(cbx4, cw4).Fill(uvThl4c);
            }
        }
    }

    private static void FillTxGrid(
        Span<byte> txaV, Span<byte> txaH, int w4, int h4, int x, int y,
        Av1TxSize tx, int depth, ReadOnlySpan<ushort> masks, int xOff, int yOff)
    {
        Av1TxDim td = Av1Tables.TxfmDimensions[(int)tx];
        if (tx != Av1TxSize.Tx4x4 && depth < 2 && (masks[depth] & (1 << ((yOff * 4) + xOff))) != 0)
        {
            var sub = (Av1TxSize)td.Sub;
            Av1TxDim sd = Av1Tables.TxfmDimensions[(int)sub];
            FillTxGrid(txaV, txaH, w4, h4, x, y, sub, depth + 1, masks, xOff * 2, yOff * 2);
            if (td.W >= td.H && x + sd.W < w4)
                FillTxGrid(txaV, txaH, w4, h4, x + sd.W, y, sub, depth + 1, masks, (xOff * 2) + 1, yOff * 2);
            if (td.H >= td.W && y + sd.H < h4)
            {
                FillTxGrid(txaV, txaH, w4, h4, x, y + sd.H, sub, depth + 1, masks, xOff * 2, (yOff * 2) + 1);
                if (td.W >= td.H && x + sd.W < w4)
                    FillTxGrid(txaV, txaH, w4, h4, x + sd.W, y + sd.H, sub, depth + 1, masks, (xOff * 2) + 1, (yOff * 2) + 1);
            }
            return;
        }
        byte vw = td.LogW;
        byte vh = td.LogH;
        int yEnd = Math.Min(y + td.H, h4);
        int xEnd = Math.Min(x + td.W, w4);
        for (int yy = y; yy < yEnd; yy++)
        {
            txaV.Slice((yy * w4) + x, xEnd - x).Fill(vw);
            txaH.Slice((yy * w4) + x, xEnd - x).Fill(vh);
        }
    }
}
