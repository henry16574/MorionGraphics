using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

internal sealed unsafe partial class Av1RefMvsFrame
{
    private struct ExportMvsDispatch
    {
        public Av1RefMvBlock* Blocks;
        public Av1TemporalMv* OutMvs;
        public byte* MfmvSign;
        public int Bw4;
        public int Bh4;
        public int Bw8;
        public int Bh8;
        public int Band;
    }

    private struct LoadMvsDispatch
    {
        public Av1TemporalMv* Src;
        public Av1TemporalMv* RpProj;
        public int* Ref2Ref;
        public int SrcW;
        public int MaxX;
        public int MaxY;
        public int Bw8;
        public int Bh8;
        public int Ref2Cur;
        public int RefSign;
    }

    /// <summary>將當前幀的 4×4 MV 網格降採樣匯出為池化 8×8 時域 MV 場供後續幀投影使用（原始指標 + 大幀平行化）。</summary>
    public Av1TemporalMv[] ExportTemporalMvs()
    {
        int len = Math.Max(1, _bw8 * _bh8);
        Av1TemporalMv[] outMvs = Av1PinnedPool<Av1TemporalMv>.Rent(len);
        const int band = 16;

        fixed (Av1RefMvBlock* pBlocks = _blocks)
        fixed (Av1TemporalMv* pOut = outMvs)
        fixed (byte* pSign = &Unsafe.As<InlineByte7, byte>(ref _mfmvSign))
        {
            var disp = new ExportMvsDispatch
            {
                Blocks = pBlocks,
                OutMvs = pOut,
                MfmvSign = pSign,
                Bw4 = _bw4,
                Bh4 = _bh4,
                Bw8 = _bw8,
                Bh8 = _bh8,
                Band = band
            };

            if (len >= 8192)
                Av1WorkerPool.Shared.ParallelFor((_bh8 + band - 1) / band, &ExportMvsBand, null, (nint)(&disp));
            else
                ExportMvsRows(&disp, 0, _bh8);
        }
        return outMvs;
    }

    private static void ExportMvsBand(int bi, object? _, nint statePtr)
    {
        ExportMvsDispatch* d = (ExportMvsDispatch*)statePtr;
        int y0 = bi * d->Band;
        ExportMvsRows(d, y0, Math.Min(d->Bh8, y0 + d->Band));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExportMvsRows(ExportMvsDispatch* d, int y0, int y1)
    {
        int bw4 = d->Bw4, bh4 = d->Bh4, bw8 = d->Bw8;
        for (int y = y0; y < y1; y++)
        {
            int sy = (y * 2) + 1;
            if (sy >= bh4) sy = bh4 - 1;
            Av1RefMvBlock* srcRow = d->Blocks + (sy * bw4);
            Av1TemporalMv* dstRow = d->OutMvs + (y * bw8);
            for (int x = 0; x < bw8; )
            {
                int sx = (x * 2) + 1;
                if (sx >= bw4) sx = bw4 - 1;
                ref readonly Av1RefMvBlock b = ref srcRow[sx];
                int bDimW = Av1Tables.BlockDimensions[(b.BlockSize * 4) + 0];
                int step8 = (bDimW + 1) >> 1;
                if (step8 < 1) step8 = 1;
                int xLim = x + step8;
                if (xLim > bw8) xLim = bw8;

                Av1TemporalMv entry = default;
                if (b.Ref1 > 0 && d->MfmvSign[b.Ref1 - 1] != 0 && (Math.Abs(b.Mv1.Y) | Math.Abs(b.Mv1.X)) < 4096)
                    entry = new Av1TemporalMv { Mv = b.Mv1, Ref = b.Ref1 };
                else if (b.Ref0 > 0 && d->MfmvSign[b.Ref0 - 1] != 0 && (Math.Abs(b.Mv0.Y) | Math.Abs(b.Mv0.X)) < 4096)
                    entry = new Av1TemporalMv { Mv = b.Mv0, Ref = b.Ref0 };

                for (; x < xLim; x++)
                    dstRow[x] = entry;
            }
        }
    }

    private bool LoadTemporalMvs(
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[] refSlots,
        ReadOnlySpan<int> refPoc)
    {
        Span<int> mfmvRef = stackalloc int[3];
        int nMfmvs = 0;
        int total = 2;
        int ohBits = seq.OrderHintBits;
        int curPoc = fh.OrderHint;

        if (refSlots[0]?.SavedMvs is not null && refSlots[0]!.SavedRefOrderHint[6] != refPoc[3])
        {
            mfmvRef[nMfmvs++] = 0;
            total = 3;
        }
        if (refSlots[4]?.SavedMvs is not null && Av1Constants.GetRelativeDist(refPoc[4], curPoc, ohBits) > 0)
            mfmvRef[nMfmvs++] = 4;
        if (refSlots[5]?.SavedMvs is not null && Av1Constants.GetRelativeDist(refPoc[5], curPoc, ohBits) > 0)
            mfmvRef[nMfmvs++] = 5;
        if (nMfmvs < total && refSlots[6]?.SavedMvs is not null && Av1Constants.GetRelativeDist(refPoc[6], curPoc, ohBits) > 0)
            mfmvRef[nMfmvs++] = 6;
        if (nMfmvs < total && refSlots[1]?.SavedMvs is not null)
            mfmvRef[nMfmvs++] = 1;

        if (nMfmvs == 0) return false;

        int* ref2Ref = stackalloc int[7];
        fixed (Av1TemporalMv* pRpProj = _rpProj)
        {
            for (int n = 0; n < nMfmvs; n++)
            {
                int rIdx = mfmvRef[n];
                Av1ReferenceSlot slot = refSlots[rIdx]!;
                Av1TemporalMv[]? src = slot.SavedMvs;
                if (src is null || slot.Width != _fh.FrameWidth || slot.Height != _fh.FrameHeight) continue;
                int rPoc = refPoc[rIdx];
                int diff1 = Av1Constants.GetRelativeDist(rPoc, curPoc, ohBits);
                if (Math.Abs(diff1) > 31) continue;
                int ref2Cur = rIdx < 4 ? -diff1 : diff1;
                int refSign = rIdx - 4;

                for (int m = 0; m < 7; m++)
                {
                    int diff2 = Av1Constants.GetRelativeDist(rPoc, slot.SavedRefOrderHint[m], ohBits);
                    ref2Ref[m] = (uint)diff2 > 31u ? 0 : diff2;
                }

                int srcW = slot.MvCols8;
                int srcH = slot.MvRows8;
                int maxY = Math.Min(_bh8, srcH);
                int maxX = Math.Min(_bw8, srcW);

                fixed (Av1TemporalMv* pSrc = src)
                {
                    var disp = new LoadMvsDispatch
                    {
                        Src = pSrc,
                        RpProj = pRpProj,
                        Ref2Ref = ref2Ref,
                        SrcW = srcW,
                        MaxX = maxX,
                        MaxY = maxY,
                        Bw8 = _bw8,
                        Bh8 = _bh8,
                        Ref2Cur = ref2Cur,
                        RefSign = refSign
                    };

                    if (maxX * maxY >= 4096)
                    {
                        // Each 8-row SB band writes exclusively to _rpProj[ySb..ySb+7] (100% disjoint).
                        int nSbBands = (maxY + 7) >> 3;
                        Av1WorkerPool.Shared.ParallelFor(nSbBands, &LoadMvsBand, null, (nint)(&disp));
                    }
                    else
                    {
                        int nSbBands = (maxY + 7) >> 3;
                        for (int sb = 0; sb < nSbBands; sb++)
                            LoadMvsBand(sb, null, (nint)(&disp));
                    }
                }
            }
        }
        return true;
    }

    private static void LoadMvsBand(int sbBand, object? _, nint statePtr)
    {
        LoadMvsDispatch* d = (LoadMvsDispatch*)statePtr;
        int ySbStart = sbBand << 3;
        int ySbEnd = Math.Min(ySbStart + 8, d->Bh8);
        int yLimit = Math.Min(ySbStart + 8, d->MaxY);
        int maxX = d->MaxX, srcW = d->SrcW, bw8 = d->Bw8;
        int ref2Cur = d->Ref2Cur, refSign = d->RefSign;
        Av1TemporalMv* pSrc = d->Src;
        Av1TemporalMv* pRp = d->RpProj;
        int* ref2Ref = d->Ref2Ref;

        for (int y = ySbStart; y < yLimit; y++)
        {
            Av1TemporalMv* srcRow = pSrc + (y * srcW);
            for (int x = 0; x < maxX; x++)
            {
                Av1TemporalMv rb = srcRow[x];
                int bRef = rb.Ref;
                if ((uint)(bRef - 1) >= 7u) continue;
                int r2r = ref2Ref[bRef - 1];
                if (r2r == 0) continue;
                int frac = ref2Cur * DivMult[r2r];
                int py = rb.Mv.Y * frac;
                int px = rb.Mv.X * frac;
                int offY = Math.Clamp((py + 8192 + (py >> 31)) >> 14, -0x3FFF, 0x3FFF);
                int offX = Math.Clamp((px + 8192 + (px >> 31)) >> 14, -0x3FFF, 0x3FFF);
                int dx = Math.Abs(offX) >> 6;
                int dy = Math.Abs(offY) >> 6;
                int posX = x + ((offX ^ refSign) < 0 ? -dx : dx);
                int posY = y + ((offY ^ refSign) < 0 ? -dy : dy);
                if (posY < ySbStart || posY >= ySbEnd) continue;
                int xSbStart = x & ~7;
                int xSbEnd = Math.Min(xSbStart + 16, bw8);
                if (posX >= xSbStart - 8 && posX < xSbEnd && (uint)posX < (uint)bw8)
                    pRp[(posY * bw8) + posX] = new Av1TemporalMv { Mv = rb.Mv, Ref = (sbyte)r2r };
            }
        }
    }

    private static Av1Mv ProjectMv(Av1Mv mv, int num, int den)
    {
        int frac = num * DivMult[den];
        int y = mv.Y * frac;
        int x = mv.X * frac;
        return new Av1Mv
        {
            Y = (short)Math.Clamp((y + 8192 + (y >> 31)) >> 14, -0x3FFF, 0x3FFF),
            X = (short)Math.Clamp((x + 8192 + (x >> 31)) >> 14, -0x3FFF, 0x3FFF)
        };
    }

    private void FillCompoundExtended(
        Span<Av1RefMvCandidate> mvStack,
        ref int cnt,
        sbyte ref0,
        sbyte ref1,
        bool hasTop,
        bool hasLeft,
        int bx4,
        int by4,
        int sz4,
        Av1Mv tgmv0,
        Av1Mv tgmv1)
    {
        int sign0 = _signBias[ref0 - 1];
        int sign1 = _signBias[ref1 - 1];
        Span<Av1Mv> same0 = stackalloc Av1Mv[2], same1 = stackalloc Av1Mv[2];
        Span<Av1Mv> diff0 = stackalloc Av1Mv[2], diff1 = stackalloc Av1Mv[2];
        int sc0 = 0, sc1 = 0, dc0 = 0, dc1 = 0;

        if (hasTop)
        {
            for (int x = 0; x < sz4;)
            {
                ref readonly Av1RefMvBlock cb = ref _blocks[((by4 - 1) * _bw4) + bx4 + x];
                AccumCompoundExt(cb, ref0, ref1, sign0, sign1, same0, same1, diff0, diff1, ref sc0, ref sc1, ref dc0, ref dc1);
                x += Av1Tables.BlockDimensions[(cb.BlockSize * 4) + 0];
            }
        }
        if (hasLeft)
        {
            for (int y = 0; y < sz4;)
            {
                ref readonly Av1RefMvBlock cb = ref _blocks[((by4 + y) * _bw4) + bx4 - 1];
                AccumCompoundExt(cb, ref0, ref1, sign0, sign1, same0, same1, diff0, diff1, ref sc0, ref sc1, ref dc0, ref dc1);
                y += Av1Tables.BlockDimensions[(cb.BlockSize * 4) + 1];
            }
        }

        // Exact merge matching dav1d refmvs.c:554-582
        Span<Av1Mv> out0 = stackalloc Av1Mv[2];
        Span<Av1Mv> out1 = stackalloc Av1Mv[2];
        MergePair(same0, sc0, diff0, dc0, tgmv0, out0);
        MergePair(same1, sc1, diff1, dc1, tgmv1, out1);

        int n = cnt;
        if (n == 1 && mvStack[0].Mv0.Equals(out0[0]) && mvStack[0].Mv1.Equals(out1[0]))
        {
            mvStack[1].Mv0 = out0[1];
            mvStack[1].Mv1 = out1[1];
        }
        else
        {
            int idx = 0;
            for (int k = n; k < 2; k++, idx++)
            {
                mvStack[k].Mv0 = out0[idx];
                mvStack[k].Mv1 = out1[idx];
            }
        }
        for (int k = n; k < 2; k++) mvStack[k].Weight = 2;
        cnt = 2;
    }

    private static void MergePair(Span<Av1Mv> same, int sc, ReadOnlySpan<Av1Mv> diff, int dc, Av1Mv gmv, Span<Av1Mv> dst)
    {
        for (int i = 0; i < sc && i < 2; i++) dst[i] = same[i];
        int m = sc;
        if (m < 2 && dc > 0)
        {
            dst[m++] = diff[0];
            if (m < 2 && dc == 2) dst[m++] = diff[1];
        }
        while (m < 2) dst[m++] = gmv;
    }

    private void AccumCompoundExt(
        in Av1RefMvBlock cb,
        sbyte ref0,
        sbyte ref1,
        int sign0,
        int sign1,
        Span<Av1Mv> same0,
        Span<Av1Mv> same1,
        Span<Av1Mv> diff0,
        Span<Av1Mv> diff1,
        ref int sc0,
        ref int sc1,
        ref int dc0,
        ref int dc1)
    {
        for (int n = 0; n < 2; n++)
        {
            int cr = n == 0 ? cb.Ref0 : cb.Ref1;
            if (cr <= 0) break;
            Av1Mv cm = n == 0 ? cb.Mv0 : cb.Mv1;
            Av1Mv neg = new() { Y = (short)-cm.Y, X = (short)-cm.X };
            if (cr == ref0)
            {
                if (sc0 < 2) same0[sc0++] = cm;
                if (dc1 < 2) diff1[dc1++] = (sign1 ^ _signBias[cr - 1]) != 0 ? neg : cm;
            }
            else if (cr == ref1)
            {
                if (sc1 < 2) same1[sc1++] = cm;
                if (dc0 < 2) diff0[dc0++] = (sign0 ^ _signBias[cr - 1]) != 0 ? neg : cm;
            }
            else
            {
                if (dc0 < 2) diff0[dc0++] = (sign0 ^ _signBias[cr - 1]) != 0 ? neg : cm;
                if (dc1 < 2) diff1[dc1++] = (sign1 ^ _signBias[cr - 1]) != 0 ? neg : cm;
            }
        }
    }

    /// <summary>收集鄰近與當前參考幀一致之單參考區塊遮罩與扭曲樣本點（對標 <c>find_matching_ref</c> + <c>derive_warpmv</c>）。</summary>
    public bool TryDeriveWarpMv(
        int bx4,
        int by4,
        Av1BlockSize bs,
        sbyte ref0,
        bool haveLeft,
        bool haveTop,
        bool hasTopRight,
        int tileColEnd4,
        Av1Mv mv,
        out Av1WarpParams wm)
    {
        wm = Av1WarpMotion.CreateIdentity();
        int bIdx = (int)bs * 4;
        int bw4 = Av1Tables.BlockDimensions[bIdx + 0];
        int bh4 = Av1Tables.BlockDimensions[bIdx + 1];
        int w4 = Math.Min(bw4, _bw4 - bx4);
        int h4 = Math.Min(bh4, _bh4 - by4);
        bool haveTl = haveTop && haveLeft;
        bool haveTr = Math.Max(bw4, bh4) < 32 && haveTop && bx4 + bw4 < Math.Min(tileColEnd4, _bw4) && hasTopRight;
        sbyte target = (sbyte)(ref0 + 1);
        ulong mask0 = 0, mask1 = 0;
        int count = 0;

        if (haveTop)
        {
            ref readonly Av1RefMvBlock r2 = ref _blocks[((by4 - 1) * _bw4) + bx4];
            if (r2.Ref0 == target && r2.Ref1 == -1) { mask0 |= 1; count = 1; }
            int aw4 = Av1Tables.BlockDimensions[(r2.BlockSize * 4) + 0];
            if (aw4 >= bw4)
            {
                int off = bx4 & (aw4 - 1);
                if (off != 0) haveTl = false;
                if (aw4 - off > bw4) haveTr = false;
            }
            else
            {
                for (int x = aw4; x < w4 && count < 8; )
                {
                    ref readonly Av1RefMvBlock rn = ref _blocks[((by4 - 1) * _bw4) + bx4 + x];
                    if (rn.Ref0 == target && rn.Ref1 == -1) { mask0 |= 1UL << x; count++; }
                    int step = Av1Tables.BlockDimensions[(rn.BlockSize * 4) + 0];
                    x += step;
                }
            }
        }
        if (haveLeft && count < 8)
        {
            ref readonly Av1RefMvBlock r2 = ref _blocks[(by4 * _bw4) + bx4 - 1];
            if (r2.Ref0 == target && r2.Ref1 == -1) { mask1 |= 1; count++; }
            int lh4 = Av1Tables.BlockDimensions[(r2.BlockSize * 4) + 1];
            if (lh4 >= bh4)
            {
                if ((by4 & (lh4 - 1)) != 0) haveTl = false;
            }
            else
            {
                for (int y = lh4; y < h4 && count < 8; )
                {
                    ref readonly Av1RefMvBlock rn = ref _blocks[((by4 + y) * _bw4) + bx4 - 1];
                    if (rn.Ref0 == target && rn.Ref1 == -1) { mask1 |= 1UL << y; count++; }
                    int step = Av1Tables.BlockDimensions[(rn.BlockSize * 4) + 1];
                    y += step;
                }
            }
        }
        if (haveTl && count < 8)
        {
            ref readonly Av1RefMvBlock tl = ref _blocks[((by4 - 1) * _bw4) + bx4 - 1];
            if (tl.Ref0 == target && tl.Ref1 == -1) { mask1 |= 1UL << 32; count++; }
        }
        if (haveTr && count < 8)
        {
            ref readonly Av1RefMvBlock tr = ref _blocks[((by4 - 1) * _bw4) + bx4 + bw4];
            if (tr.Ref0 == target && tr.Ref1 == -1) mask0 |= 1UL << 32;
        }

        if ((mask0 | mask1) == 0) return false;

        Span<int> pts = stackalloc int[8 * 4];
        int np = 0;

        static void AddSample(Span<int> p, ref int n, int dx, int dy, int sx, int sy, in Av1RefMvBlock rp)
        {
            int bW = Av1Tables.BlockDimensions[(rp.BlockSize * 4) + 0];
            int bH = Av1Tables.BlockDimensions[(rp.BlockSize * 4) + 1];
            int b = n * 4;
            int px = (16 * ((2 * dx) + (sx * bW))) - 8;
            int py = (16 * ((2 * dy) + (sy * bH))) - 8;
            p[b + 0] = px;
            p[b + 1] = py;
            p[b + 2] = px + rp.Mv0.X;
            p[b + 3] = py + rp.Mv0.Y;
            n++;
        }

        if ((uint)mask0 == 1 && (mask1 >> 32) == 0)
        {
            ref readonly Av1RefMvBlock rp = ref _blocks[((by4 - 1) * _bw4) + bx4];
            int off = bx4 & (Av1Tables.BlockDimensions[(rp.BlockSize * 4) + 0] - 1);
            AddSample(pts, ref np, -off, 0, 1, -1, rp);
        }
        else
        {
            for (int off = 0; off < 32 && np < 8; off++)
                if (((mask0 >> off) & 1) != 0)
                    AddSample(pts, ref np, off, 0, 1, -1, _blocks[((by4 - 1) * _bw4) + bx4 + off]);
        }

        if (np < 8 && mask1 == 1)
        {
            ref readonly Av1RefMvBlock rp = ref _blocks[(by4 * _bw4) + bx4 - 1];
            int off = by4 & (Av1Tables.BlockDimensions[(rp.BlockSize * 4) + 1] - 1);
            AddSample(pts, ref np, 0, -off, -1, 1, rp);
        }
        else
        {
            for (int off = 0; off < 32 && np < 8; off++)
                if (((mask1 >> off) & 1) != 0)
                    AddSample(pts, ref np, 0, off, -1, 1, _blocks[((by4 + off) * _bw4) + bx4 - 1]);
        }

        if (np < 8 && (mask1 >> 32) != 0)
            AddSample(pts, ref np, 0, 0, -1, -1, _blocks[((by4 - 1) * _bw4) + bx4 - 1]);
        if (np < 8 && (mask0 >> 32) != 0)
            AddSample(pts, ref np, bw4, 0, 1, -1, _blocks[((by4 - 1) * _bw4) + bx4 + bw4]);

        wm = Av1WarpMotion.DeriveWarpFromSamples(pts, np, bw4, bh4, mv, bx4, by4);
        return true;
    }
}
