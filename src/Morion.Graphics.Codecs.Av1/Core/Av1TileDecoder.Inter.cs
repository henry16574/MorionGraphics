// Ported from dav1d 1.4.1 src/decode.c & src/recon_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
namespace Morion.Graphics.Codecs.Av1;

internal sealed unsafe partial class Av1TileDecoder<TPixel> where TPixel : unmanaged
{
    private bool DecodeInterBlock(
        ref Av1MsacDecoder msac, Av1BlockSize bs, Av1EdgeFlags intraEdgeFlags,
        int bw4, int bh4, int bwLog, int bhLog, int w4, int h4,
        int bx4, int by4, int cbx4, int cby4, int cbw4, int cbh4, int cw4, int ch4,
        int ssX, int ssY, int segId, bool skip, bool skipMode, int segPred, bool hasChroma)
    {
        Av1RefMvsFrame refMvs = _f.RefMvs!;
        bool haveLeft = _bx > _colStart;
        bool haveTop = _by > _rowStart;
        bool hasTopRight = (intraEdgeFlags & Av1EdgeFlags.I444TopHasRight) != 0;
        bool segActive = _fh.SegEnabled;
        Av1SegmentData seg = segActive ? _fh.SegData[segId] : new Av1SegmentData { RefFrame = -1 };
        bool segSpecial = segActive && (seg.RefFrame != -1 || seg.GlobalMv || seg.Skip);

        bool isComp = skipMode || (!segSpecial && _fh.ReferenceSelect && Math.Min(bw4, bh4) > 1 &&
                                   msac.ReadBoolAdapt(_cdfPtr.Comp(GetCompCtx(bx4, by4, haveTop, haveLeft))) != 0);

        sbyte ref0, ref1 = -1;
        Av1Mv mv0 = default, mv1 = default;
        int interMode = 0;
        int compMode = 0;
        Av1CompType compType = Av1CompType.None;
        Av1MotionMode motionMode = Av1MotionMode.Translation;
        Av1InterIntraType iiType = Av1InterIntraType.None;
        int iiMode = 0;
        int wedgeIdx = 0;
        int maskSign = 0;
        bool hasSubpelFilter = true;
        Av1WarpParams localWarp = Av1WarpMotion.CreateIdentity();
        Span<Av1RefMvCandidate> mvStack = stackalloc Av1RefMvCandidate[8];

        if (skipMode)
        {
            ref0 = _fh.SkipModeRefs[0];
            ref1 = _fh.SkipModeRefs[1];
            compType = Av1CompType.Avg;
            compMode = 0; // NEARESTMV_NEARESTMV
            hasSubpelFilter = false;
            refMvs.FindMvStack(mvStack, out _, out _, (sbyte)(ref0 + 1), (sbyte)(ref1 + 1), bs, hasTopRight, _bx, _by, _colStart, _colEnd, _rowStart, _rowEnd);
            mv0 = mvStack[0].Mv0;
            mv1 = mvStack[0].Mv1;
            Av1RefMvsFrame.FixMvPrecision(_fh, ref mv0);
            Av1RefMvsFrame.FixMvPrecision(_fh, ref mv1);
        }
        else if (isComp)
        {
            ReadCompoundRefs(ref msac, bx4, by4, haveTop, haveLeft, out ref0, out ref1);
            refMvs.FindMvStack(mvStack, out int nMvs, out int ctx, (sbyte)(ref0 + 1), (sbyte)(ref1 + 1), bs, hasTopRight, _bx, _by, _colStart, _colEnd, _rowStart, _rowEnd);
            compMode = msac.ReadSymbolAdapt(_cdfPtr.CompInterMode(ctx), 7);
            int im0 = Av1Tables.CompInterPredModes[(compMode * 2) + 0];
            int im1 = Av1Tables.CompInterPredModes[(compMode * 2) + 1];

            int drlIdx = 0;
            if (compMode == 7) // NEWMV_NEWMV
            {
                if (nMvs > 1)
                {
                    drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 0)));
                    if (drlIdx == 1 && nMvs > 2)
                        drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 1)));
                }
            }
            else if (im0 == (int)Av1InterMode.NearMv || im1 == (int)Av1InterMode.NearMv)
            {
                drlIdx = 1;
                if (nMvs > 2)
                {
                    drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 1)));
                    if (drlIdx == 2 && nMvs > 3)
                        drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 2)));
                }
            }

            hasSubpelFilter = Math.Min(bw4, bh4) == 1 || compMode != 6; // GLOBALMV_GLOBALMV == 6
            mv0 = ResolveCompMv(ref msac, im0, ref0, mvStack[drlIdx].Mv0, bw4, bh4, ref hasSubpelFilter);
            mv1 = ResolveCompMv(ref msac, im1, ref1, mvStack[drlIdx].Mv1, bw4, bh4, ref hasSubpelFilter);

            bool isSegWedge = _seq.EnableMaskedCompound &&
                              msac.ReadBoolAdapt(_cdfPtr.MaskComp(GetMaskCompCtx(bx4, by4))) != 0;
            if (!isSegWedge)
            {
                if (_seq.EnableJntComp)
                {
                    int jntCtx = GetJntCompCtx(ref0, ref1, bx4, by4);
                    compType = (Av1CompType)((int)Av1CompType.WeightedAvg + msac.ReadBoolAdapt(_cdfPtr.JntComp(jntCtx)));
                }
                else
                {
                    compType = Av1CompType.Avg;
                }
            }
            else
            {
                if ((Av1Constants.WedgeAllowedMask & (1u << (int)bs)) != 0)
                {
                    int wCtx = Av1Tables.WedgeCtxLut[(int)bs];
                    compType = (Av1CompType)((int)Av1CompType.Wedge - msac.ReadBoolAdapt(_cdfPtr.WedgeComp(wCtx)));
                    if (compType == Av1CompType.Wedge)
                        wedgeIdx = msac.ReadSymbolAdapt(_cdfPtr.WedgeIdx(wCtx), 15);
                }
                else
                {
                    compType = Av1CompType.Seg;
                }
                maskSign = msac.ReadBoolEqui();
            }
        }
        else
        {
            ref0 = ReadSingleRef(ref msac, segActive, seg, bx4, by4, haveTop, haveLeft);
            refMvs.FindMvStack(mvStack, out int nMvs, out int ctx, (sbyte)(ref0 + 1), -1, bs, hasTopRight, _bx, _by, _colStart, _colEnd, _rowStart, _rowEnd);

            bool forceGlobal = segActive && (seg.Skip || seg.GlobalMv);
            if (forceGlobal || msac.ReadBoolAdapt(_cdfPtr.NewMvMode(ctx & 7)) != 0)
            {
                if (forceGlobal || msac.ReadBoolAdapt(_cdfPtr.GlobalMvMode((ctx >> 3) & 1)) == 0)
                {
                    interMode = (int)Av1InterMode.GlobalMv;
                    mv0 = Av1RefMvsFrame.GetGmv2d(_fh.GlobalMotion[ref0], _bx, _by, bw4, bh4, _fh);
                    hasSubpelFilter = Math.Min(bw4, bh4) == 1 || _fh.GlobalMotion[ref0].Type == Av1WarpType.Translation;
                }
                else
                {
                    hasSubpelFilter = true;
                    int drlIdx;
                    if (msac.ReadBoolAdapt(_cdfPtr.RefMvMode((ctx >> 4) & 15)) != 0)
                    {
                        interMode = (int)Av1InterMode.NearMv;
                        drlIdx = 1;
                        if (nMvs > 2)
                        {
                            drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 1)));
                            if (drlIdx == 2 && nMvs > 3)
                                drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 2)));
                        }
                    }
                    else
                    {
                        interMode = (int)Av1InterMode.NearestMv;
                        drlIdx = 0;
                    }
                    mv0 = mvStack[drlIdx].Mv0;
                    Av1RefMvsFrame.FixMvPrecision(_fh, ref mv0);
                }
            }
            else
            {
                hasSubpelFilter = true;
                interMode = (int)Av1InterMode.NewMv;
                int drlIdx = 0;
                if (nMvs > 1)
                {
                    drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 0)));
                    if (drlIdx == 1 && nMvs > 2)
                        drlIdx += msac.ReadBoolAdapt(_cdfPtr.DrlBit(Av1RefMvsFrame.GetDrlContext(mvStack, 1)));
                    mv0 = mvStack[drlIdx].Mv0;
                }
                else
                {
                    mv0 = mvStack[0].Mv0;
                }
                Av1RefMvsFrame.FixMvPrecision(_fh, ref mv0);
                ReadInterMvResidual(ref msac, ref mv0);
            }

            // InterIntra
            int iiSzGrp = Av1Tables.YModeSizeContext[(int)bs];
            if (_seq.EnableInterIntraCompound &&
                (Av1Constants.InterIntraAllowedMask & (1u << (int)bs)) != 0 &&
                msac.ReadBoolAdapt(_cdfPtr.InterIntra(iiSzGrp)) != 0)
            {
                iiMode = msac.ReadSymbolAdapt4(_cdfPtr.InterIntraMode(iiSzGrp));
                int wCtx = Av1Tables.WedgeCtxLut[(int)bs];
                iiType = (Av1InterIntraType)((int)Av1InterIntraType.Blend + msac.ReadBoolAdapt(_cdfPtr.InterIntraWedge(wCtx)));
                if (iiType == Av1InterIntraType.Wedge)
                    wedgeIdx = msac.ReadSymbolAdapt(_cdfPtr.WedgeIdx(wCtx), 15);
            }

            // Motion mode (Translation / OBMC / Local Warp)
            if (_fh.IsMotionModeSwitchable &&
                iiType == Av1InterIntraType.None &&
                Math.Min(bw4, bh4) >= 2 &&
                !(!_fh.ForceIntegerMv && interMode == (int)Av1InterMode.GlobalMv && _fh.GlobalMotion[ref0].Type > Av1WarpType.Translation) &&
                ((haveLeft && FindOddZero(_left.Intra, by4 + 1, h4 >> 1)) ||
                 (haveTop && FindOddZero(_a.Intra, bx4 + 1, w4 >> 1))))
            {
                bool hasMatch = refMvs.TryDeriveWarpMv(_bx, _by, bs, ref0, haveLeft, haveTop, hasTopRight, _colEnd, mv0, out localWarp);
                bool allowWarp = !_f.RefScale[ref0].IsScaled && !_fh.ForceIntegerMv && _fh.AllowWarpedMotion && hasMatch;
                motionMode = allowWarp
                    ? (Av1MotionMode)msac.ReadSymbolAdapt(_cdfPtr.MotionMode((int)bs), 2)
                    : (Av1MotionMode)msac.ReadBoolAdapt(_cdfPtr.Obmc((int)bs));
                if (motionMode == Av1MotionMode.Warp)
                    hasSubpelFilter = false;
            }
        }

        // Subpel filter (switchable / dual)
        int filterH, filterV;
        if (_fh.SubpelFilterMode == Av1FilterMode.Switchable)
        {
            if (hasSubpelFilter)
            {
                int c0 = GetFilterCtx(isComp, 0, ref0, bx4, by4);
                filterH = msac.ReadSymbolAdapt(_cdfPtr.Filter(0, c0), 2);
                if (_seq.EnableDualFilter)
                {
                    int c1 = GetFilterCtx(isComp, 1, ref0, bx4, by4);
                    filterV = msac.ReadSymbolAdapt(_cdfPtr.Filter(1, c1), 2);
                }
                else
                {
                    filterV = filterH;
                }
            }
            else
            {
                filterH = filterV = 0;
            }
        }
        else
        {
            filterH = filterV = (int)_fh.SubpelFilterMode;
        }
        int filter2d = Av1Tables.Filter2d[(filterV * 4) + filterH];

        // Var-tx tree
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
                _left.Tx.AsSpan(by4, bh4).Fill((sbyte)bhLog);
                _a.Tx.AsSpan(bx4, bw4).Fill((sbyte)bwLog);
            }
        }
        else
        {
            Av1TxDim yt = Av1Tables.TxfmDimensions[(int)maxYTx];
            int savedBx = _bx, savedBy = _by;
            for (int y = 0, yOff = 0; y < bh4; y += yt.H, yOff++)
            {
                for (int x = 0, xOff = 0; x < bw4; x += yt.W, xOff++)
                {
                    _bx = savedBx + x; _by = savedBy + y;
                    ReadTxTree(ref msac, maxYTx, 0, txSplit, xOff, yOff);
                }
            }
            _bx = savedBx; _by = savedBy;
        }

        // Motion compensation prediction
        if (!ReconInterPrediction(bs, bw4, bh4, w4, h4, cbw4, cbh4, ssX, ssY, hasChroma,
                compType, ref0, ref1, mv0, mv1, interMode, compMode, motionMode, localWarp,
                iiType, iiMode, wedgeIdx, maskSign, filter2d))
            return false;

        // Residuals & inverse transform
        if (skip)
        {
            _left.LCoef.AsSpan(by4, bh4).Fill(0x40);
            _a.LCoef.AsSpan(bx4, bw4).Fill(0x40);
            if (hasChroma)
            {
                _left.CCoefU.AsSpan(cby4, cbh4).Fill(0x40); _left.CCoefV.AsSpan(cby4, cbh4).Fill(0x40);
                _a.CCoefU.AsSpan(cbx4, cbw4).Fill(0x40); _a.CCoefV.AsSpan(cbx4, cbw4).Fill(0x40);
            }
        }
        else
        {
            DecodeInterResiduals(ref msac, bs, segId, bx4, by4, cbx4, cby4, w4, h4, cw4, ch4, ssX, ssY, hasChroma, maxYTx, uvTx, txSplit);
        }

        bool isGlobal = isComp ? compMode == 6 : interMode == (int)Av1InterMode.GlobalMv;
        if (_fh.SegLossless[segId]) { maxYTx = uvTx = Av1TxSize.Tx4x4; }
        RecordInterBlockMetadata(bw4, bh4, w4, h4, segId, skip, ref0, isGlobal, maxYTx, txSplit, uvTx, hasChroma);

        if (isComp)
            refMvs.SplatTwoRef(bs, _bx, _by, bw4, bh4, ref0, ref1, compMode, mv0, mv1);
        else
            refMvs.SplatOneRef(bs, _bx, _by, bw4, bh4, ref0, iiType != Av1InterIntraType.None, (Av1InterMode)interMode, mv0);

        byte modeStore = isComp ? (byte)compMode : (byte)interMode;
        UpdateInterContexts(bx4, by4, bw4, bh4, cbx4, cby4, cbw4, cbh4, bwLog, bhLog,
            segPred, skipMode, skip, (byte)compType, (byte)filterH, (byte)filterV, modeStore, ref0, ref1, hasChroma);

        return true;
    }

    private void ReadCompoundRefs(ref Av1MsacDecoder msac, int bx4, int by4, bool haveTop, bool haveLeft, out sbyte ref0, out sbyte ref1)
    {
        if (msac.ReadBoolAdapt(_cdfPtr.CompDir(GetCompDirCtx(bx4, by4, haveTop, haveLeft))) != 0)
        {
            if (msac.ReadBoolAdapt(_cdfPtr.CompFwdRef(0, GetFwdRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
                ref0 = (sbyte)(2 + msac.ReadBoolAdapt(_cdfPtr.CompFwdRef(2, GetFwdRef2Ctx(bx4, by4, haveTop, haveLeft))));
            else
                ref0 = (sbyte)msac.ReadBoolAdapt(_cdfPtr.CompFwdRef(1, GetFwdRef1Ctx(bx4, by4, haveTop, haveLeft)));

            if (msac.ReadBoolAdapt(_cdfPtr.CompBwdRef(0, GetBwdRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
                ref1 = 6;
            else
                ref1 = (sbyte)(4 + msac.ReadBoolAdapt(_cdfPtr.CompBwdRef(1, GetBwdRef1Ctx(bx4, by4, haveTop, haveLeft))));
        }
        else
        {
            if (msac.ReadBoolAdapt(_cdfPtr.CompUniRef(0, GetRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
            {
                ref0 = 4; ref1 = 6;
            }
            else
            {
                ref0 = 0;
                ref1 = (sbyte)(1 + msac.ReadBoolAdapt(_cdfPtr.CompUniRef(1, GetUniP1Ctx(bx4, by4, haveTop, haveLeft))));
                if (ref1 == 2)
                    ref1 += (sbyte)msac.ReadBoolAdapt(_cdfPtr.CompUniRef(2, GetFwdRef2Ctx(bx4, by4, haveTop, haveLeft)));
            }
        }
    }

    private sbyte ReadSingleRef(ref Av1MsacDecoder msac, bool segActive, in Av1SegmentData seg, int bx4, int by4, bool haveTop, bool haveLeft)
    {
        if (segActive && seg.RefFrame > 0) return (sbyte)(seg.RefFrame - 1);
        if (segActive && (seg.GlobalMv || seg.Skip)) return 0;

        if (msac.ReadBoolAdapt(_cdfPtr.SingleRef(0, GetRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
        {
            if (msac.ReadBoolAdapt(_cdfPtr.SingleRef(1, GetBwdRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
                return 6;
            return (sbyte)(4 + msac.ReadBoolAdapt(_cdfPtr.SingleRef(5, GetBwdRef1Ctx(bx4, by4, haveTop, haveLeft))));
        }
        if (msac.ReadBoolAdapt(_cdfPtr.SingleRef(2, GetFwdRefCtx(bx4, by4, haveTop, haveLeft))) != 0)
            return (sbyte)(2 + msac.ReadBoolAdapt(_cdfPtr.SingleRef(4, GetFwdRef2Ctx(bx4, by4, haveTop, haveLeft))));
        return (sbyte)msac.ReadBoolAdapt(_cdfPtr.SingleRef(3, GetFwdRef1Ctx(bx4, by4, haveTop, haveLeft)));
    }

    private Av1Mv ResolveCompMv(ref Av1MsacDecoder msac, int mode, sbyte refIdx, Av1Mv baseMv, int bw4, int bh4, ref bool hasSubpelFilter)
    {
        switch ((Av1InterMode)mode)
        {
            case Av1InterMode.GlobalMv:
                if (_fh.GlobalMotion[refIdx].Type == Av1WarpType.Translation) hasSubpelFilter = true;
                return Av1RefMvsFrame.GetGmv2d(_fh.GlobalMotion[refIdx], _bx, _by, bw4, bh4, _fh);
            case Av1InterMode.NewMv:
                Av1RefMvsFrame.FixMvPrecision(_fh, ref baseMv);
                ReadInterMvResidual(ref msac, ref baseMv);
                return baseMv;
            default:
                Av1RefMvsFrame.FixMvPrecision(_fh, ref baseMv);
                return baseMv;
        }
    }

    private void ReadInterMvResidual(ref Av1MsacDecoder msac, ref Av1Mv mv)
    {
        int joint = msac.ReadSymbolAdapt4(_cdfPtr.NmvJoint());
        bool haveFp = !_fh.ForceIntegerMv;
        bool haveHp = _fh.AllowHighPrecisionMv;
        // dav1d MV_JOINT: 1 = H (X, comp 1), 2 = V (Y, comp 0), 3 = HV (Y then X)
        if (joint is 2 or 3) mv.Y = (short)(mv.Y + ReadInterMvComponent(ref msac, 0, haveFp, haveHp));
        if (joint is 1 or 3) mv.X = (short)(mv.X + ReadInterMvComponent(ref msac, 1, haveFp, haveHp));
    }

    private int ReadInterMvComponent(ref Av1MsacDecoder msac, int comp, bool haveFp, bool haveHp)
    {
        int sign = msac.ReadBoolAdapt(_cdfPtr.NmvSign(comp));
        int cl = msac.ReadSymbolAdapt(_cdfPtr.NmvClasses(comp), 10);
        int up, fp = 3, hp = 1;
        if (cl == 0)
        {
            up = msac.ReadBoolAdapt(_cdfPtr.NmvClass0(comp));
            if (haveFp)
            {
                fp = msac.ReadSymbolAdapt4(_cdfPtr.NmvClass0Fp(comp, up));
                if (haveHp) hp = msac.ReadBoolAdapt(_cdfPtr.NmvClass0Hp(comp));
            }
        }
        else
        {
            up = 1 << cl;
            for (int n = 0; n < cl; n++)
                up |= msac.ReadBoolAdapt(_cdfPtr.NmvClassN(comp, n)) << n;
            if (haveFp)
            {
                fp = msac.ReadSymbolAdapt4(_cdfPtr.NmvClassNFp(comp));
                if (haveHp) hp = msac.ReadBoolAdapt(_cdfPtr.NmvClassNHp(comp));
            }
        }
        int diff = ((up << 3) | (fp << 1) | hp) + 1;
        return sign != 0 ? -diff : diff;
    }

    private bool ReconInterPrediction(
        Av1BlockSize bs, int bw4, int bh4, int w4, int h4, int cbw4, int cbh4,
        int ssX, int ssY, bool hasChroma,
        Av1CompType compType, sbyte ref0, sbyte ref1, Av1Mv mv0, Av1Mv mv1,
        int interMode, int compMode, Av1MotionMode motionMode, in Av1WarpParams localWarp,
        Av1InterIntraType iiType, int iiMode, int wedgeIdx, int maskSign, int filter2d)
    {
        int bpc = _seq.BitDepth;
        int layoutIdx = _f.IsMono ? 0 : (ssX == 0 ? 0 : (ssY == 0 ? 1 : 2));
        int dstX = _bx * 4, dstY = _by * 4;

        if (compType == Av1CompType.None)
        {
            if (_f.RefSlots[ref0] is not Av1ReferenceSlot slot || slot.FrameBuffer is not Av1FrameBuffer<TPixel> refFb) return false;
            bool useWarp = Math.Min(bw4, bh4) > 1 &&
                           ((interMode == (int)Av1InterMode.GlobalMv && _f.GmvWarpAllowed[ref0]) ||
                            (motionMode == Av1MotionMode.Warp && localWarp.Type > Av1WarpType.Translation));
            ref readonly Av1WarpParams wm = ref (motionMode == Av1MotionMode.Warp ? ref localWarp : ref _f.GlobalMotion[ref0]);

            if (useWarp)
                Av1MotionComp.ApplyWarpBlock(_f.PlaneY, null, dstX, dstY, 0, refFb.PlaneY, refFb.Width, refFb.Height, _bx, _by, bw4, bh4, 0, 0, wm, bpc);
            else
            {
                Av1MotionComp.Predict(_f.PlaneY, null, dstX, dstY, refFb.PlaneY, refFb.Width, refFb.Height, _bx, _by, bw4, bh4, 0, 0, mv0, _f.RefScale[ref0], filter2d, bpc, mcMid: _scratch.McMid);
                if (motionMode == Av1MotionMode.Obmc)
                    ApplyObmc(_f.PlaneY, dstX, dstY, 0, bw4, bh4, w4, h4, 0, 0);
            }

            if (iiType != Av1InterIntraType.None)
                ApplyInterIntra(_f.PlaneY, dstX, dstY, _bx, _by, bw4, bh4, 0, 0, 0, bs, iiMode, iiType == Av1InterIntraType.Wedge, wedgeIdx);

            if (hasChroma && _f.PlaneU is not null && _f.PlaneV is not null && refFb.PlaneU is not null && refFb.PlaneV is not null)
            {
                int uvDstX = (_bx >> ssX) * 4, uvDstY = (_by >> ssY) * 4;
                bool isSub8x8 = (bw4 == ssX || bh4 == ssY);
                if (isSub8x8)
                {
                    Av1RefMvsFrame rm = _f.RefMvs!;
                    if (bw4 == 1) isSub8x8 &= _bx > 0 && rm.GetBlock(_bx - 1, _by).Ref0 > 0;
                    if (bh4 == ssY) isSub8x8 &= _by > 0 && rm.GetBlock(_bx, _by - 1).Ref0 > 0;
                    if (bw4 == 1 && bh4 == ssY) isSub8x8 &= _bx > 0 && _by > 0 && rm.GetBlock(_bx - 1, _by - 1).Ref0 > 0;
                }

                if (isSub8x8)
                    ReconSub8x8Chroma(refFb, uvDstX, uvDstY, bw4, bh4, ssX, ssY, ref0, mv0, filter2d, bpc);
                else
                {
                    bool useUvWarp = Math.Min(cbw4, cbh4) > 1 && useWarp;
                    for (int pl = 0; pl < 2; pl++)
                    {
                        Av1PlaneBuffer<TPixel> dp = pl == 0 ? _f.PlaneU : _f.PlaneV;
                        Av1PlaneBuffer<TPixel> rp = pl == 0 ? refFb.PlaneU : refFb.PlaneV;
                        if (useUvWarp)
                            Av1MotionComp.ApplyWarpBlock(dp, null, uvDstX, uvDstY, 0, rp, refFb.Width, refFb.Height, _bx, _by, bw4, bh4, ssX, ssY, wm, bpc);
                        else
                        {
                            int cw4Use = bw4 << (bw4 == ssX ? 1 : 0);
                            int ch4Use = bh4 << (bh4 == ssY ? 1 : 0);
                            Av1MotionComp.Predict(dp, null, uvDstX, uvDstY, rp, refFb.Width, refFb.Height, _bx & ~ssX, _by & ~ssY, cw4Use, ch4Use, ssX, ssY, mv0, _f.RefScale[ref0], filter2d, bpc, mcMid: _scratch.McMid);
                            if (motionMode == Av1MotionMode.Obmc)
                                ApplyObmc(dp, uvDstX, uvDstY, pl + 1, bw4, bh4, w4, h4, ssX, ssY);
                        }
                        if (iiType != Av1InterIntraType.None)
                            ApplyInterIntra(dp, uvDstX, uvDstY, _bx >> ssX, _by >> ssY, cbw4, cbh4, ssX, ssY, layoutIdx, bs, iiMode, iiType == Av1InterIntraType.Wedge, wedgeIdx);
                    }
                }
            }
            if ((_bx & 1) == 0 && (_by & 1) == 0)
                _tl4x4Filter = filter2d;
            return true;
        }

        // Compound prediction
        if (_f.RefSlots[ref0]?.FrameBuffer is not Av1FrameBuffer<TPixel> fb0 ||
            _f.RefSlots[ref1]?.FrameBuffer is not Av1FrameBuffer<TPixel> fb1)
            return false;

        int yW = bw4 * 4, yH = bh4 * 4;
        for (int i = 0; i < 2; i++)
        {
            sbyte r = i == 0 ? ref0 : ref1;
            Av1FrameBuffer<TPixel> rfb = i == 0 ? fb0 : fb1;
            short[] dstT = i == 0 ? _compTmp0 : _compTmp1;
            Av1Mv mv = i == 0 ? mv0 : mv1;
            if (compMode == 6 && _f.GmvWarpAllowed[r])
                Av1MotionComp.ApplyWarpBlock(null, dstT, 0, 0, yW, rfb.PlaneY, rfb.Width, rfb.Height, _bx, _by, bw4, bh4, 0, 0, _f.GlobalMotion[r], bpc);
            else
                Av1MotionComp.Predict(null, dstT, 0, 0, rfb.PlaneY, rfb.Width, rfb.Height, _bx, _by, bw4, bh4, 0, 0, mv, _f.RefScale[r], filter2d, bpc, mcMid: _scratch.McMid);
        }

        int jntWeight = _f.JntWeights[ref0, ref1];
        short[] m0 = maskSign != 0 ? _compTmp1 : _compTmp0;
        short[] m1 = maskSign != 0 ? _compTmp0 : _compTmp1;
        switch (compType)
        {
            case Av1CompType.Avg: Av1MotionComp.Avg(_f.PlaneY, dstX, dstY, _compTmp0, _compTmp1, yW, yH, bpc); break;
            case Av1CompType.WeightedAvg: Av1MotionComp.WAvg(_f.PlaneY, dstX, dstY, _compTmp0, _compTmp1, yW, yH, jntWeight, bpc); break;
            case Av1CompType.Seg: Av1MotionComp.DiffWtdMask(_f.PlaneY, dstX, dstY, m0, m1, yW, yH, _segMask, maskSign, ssX, ssY, bpc); break;
            case Av1CompType.Wedge: Av1MotionComp.MaskBlend(_f.PlaneY, dstX, dstY, m0, m1, yW, yH, Av1WedgeMasks.GetWedgeMask(0, bs, 0, wedgeIdx), bpc); break;
        }

        if (hasChroma && _f.PlaneU is not null && _f.PlaneV is not null && fb0.PlaneU is not null && fb1.PlaneU is not null && fb0.PlaneV is not null && fb1.PlaneV is not null)
        {
            int uvW = yW >> ssX, uvH = yH >> ssY;
            int uvDstX = (_bx >> ssX) * 4, uvDstY = (_by >> ssY) * 4;
            ReadOnlySpan<byte> uvMask = compType == Av1CompType.Wedge
                ? Av1WedgeMasks.GetWedgeMask(layoutIdx, bs, maskSign, wedgeIdx)
                : _segMask;
            for (int pl = 0; pl < 2; pl++)
            {
                Av1PlaneBuffer<TPixel> dp = pl == 0 ? _f.PlaneU : _f.PlaneV;
                for (int i = 0; i < 2; i++)
                {
                    sbyte r = i == 0 ? ref0 : ref1;
                    Av1FrameBuffer<TPixel> rfb = i == 0 ? fb0 : fb1;
                    Av1PlaneBuffer<TPixel> rp = pl == 0 ? rfb.PlaneU! : rfb.PlaneV!;
                    short[] dstT = i == 0 ? _compTmp0 : _compTmp1;
                    Av1Mv mv = i == 0 ? mv0 : mv1;
                    if (compMode == 6 && Math.Min(cbw4, cbh4) > 1 && _f.GmvWarpAllowed[r])
                        Av1MotionComp.ApplyWarpBlock(null, dstT, 0, 0, uvW, rp, rfb.Width, rfb.Height, _bx, _by, bw4, bh4, ssX, ssY, _f.GlobalMotion[r], bpc);
                    else
                        Av1MotionComp.Predict(null, dstT, 0, 0, rp, rfb.Width, rfb.Height, _bx, _by, bw4, bh4, ssX, ssY, mv, _f.RefScale[r], filter2d, bpc, mcMid: _scratch.McMid);
                }
                switch (compType)
                {
                    case Av1CompType.Avg: Av1MotionComp.Avg(dp, uvDstX, uvDstY, _compTmp0, _compTmp1, uvW, uvH, bpc); break;
                    case Av1CompType.WeightedAvg: Av1MotionComp.WAvg(dp, uvDstX, uvDstY, _compTmp0, _compTmp1, uvW, uvH, jntWeight, bpc); break;
                    default: Av1MotionComp.MaskBlend(dp, uvDstX, uvDstY, m0, m1, uvW, uvH, uvMask, bpc); break;
                }
            }
        }
        return true;
    }

    private void ReconSub8x8Chroma(
        Av1FrameBuffer<TPixel> curFb, int uvDstX, int uvDstY,
        int bw4, int bh4, int ssX, int ssY, sbyte curRef, Av1Mv curMv, int curFilter2d, int bpc)
    {
        Av1RefMvsFrame rm = _f.RefMvs!;
        int hOff = 0, vOff = 0;
        void PredPair(int ox, int oy, int bx4, int by4, sbyte rf, Av1Mv mv, int f2d)
        {
            if (_f.RefSlots[rf]?.FrameBuffer is not Av1FrameBuffer<TPixel> fb || fb.PlaneU is null || fb.PlaneV is null) return;
            Av1MotionComp.Predict(_f.PlaneU, null, uvDstX + ox, uvDstY + oy, fb.PlaneU, fb.Width, fb.Height, bx4, by4, bw4, bh4, ssX, ssY, mv, _f.RefScale[rf], f2d, bpc);
            Av1MotionComp.Predict(_f.PlaneV, null, uvDstX + ox, uvDstY + oy, fb.PlaneV, fb.Width, fb.Height, bx4, by4, bw4, bh4, ssX, ssY, mv, _f.RefScale[rf], f2d, bpc);
        }

        if (bw4 == 1 && bh4 == ssY)
        {
            ref readonly var tl = ref rm.GetBlock(_bx - 1, _by - 1);
            PredPair(0, 0, _bx - 1, _by - 1, (sbyte)(tl.Ref0 - 1), tl.Mv0, _tl4x4Filter);
            vOff = 2; hOff = 2;
        }
        if (bw4 == 1)
        {
            ref readonly var l = ref rm.GetBlock(_bx - 1, _by);
            int by4 = _by & 31;
            int lf2d = Av1Tables.Filter2d[(_left.FilterV[by4] * 4) + _left.FilterH[by4]];
            PredPair(0, vOff, _bx - 1, _by, (sbyte)(l.Ref0 - 1), l.Mv0, lf2d);
            hOff = 2;
        }
        if (bh4 == ssY)
        {
            ref readonly var a = ref rm.GetBlock(_bx, _by - 1);
            int bx4 = _bx & 31;
            int af2d = Av1Tables.Filter2d[(_a.FilterV[bx4] * 4) + _a.FilterH[bx4]];
            PredPair(hOff, 0, _bx, _by - 1, (sbyte)(a.Ref0 - 1), a.Mv0, af2d);
            vOff = 2;
        }
        Av1MotionComp.Predict(_f.PlaneU, null, uvDstX + hOff, uvDstY + vOff, curFb.PlaneU!, curFb.Width, curFb.Height, _bx, _by, bw4, bh4, ssX, ssY, curMv, _f.RefScale[curRef], curFilter2d, bpc);
        Av1MotionComp.Predict(_f.PlaneV, null, uvDstX + hOff, uvDstY + vOff, curFb.PlaneV!, curFb.Width, curFb.Height, _bx, _by, bw4, bh4, ssX, ssY, curMv, _f.RefScale[curRef], curFilter2d, bpc);
    }

    private void ApplyObmc(Av1PlaneBuffer<TPixel> dst, int dstX, int dstY, int pl, int bw4, int bh4, int w4, int h4, int ssX, int ssY)
    {
        int hMul = 4 >> ssX, vMul = 4 >> ssY;
        int bx4 = _bx & 31, by4 = _by & 31;
        int maxN = pl == 0 ? 4 : 4;
        Av1RefMvsFrame rm = _f.RefMvs!;
        int bLogW = Av1Tables.BlockDimensions[(int)Av1BlockSize.Block4x4]; _ = bLogW;

        if (_by > _rowStart && (pl == 0 || (bw4 * hMul >= 4 && bh4 * vMul >= 4)))
        {
            int maxTop = Math.Min(4, bw4 >> 1);
            for (int i = 0, x = 0; x < w4 && i < maxTop; )
            {
                ref readonly var ar = ref rm.GetBlock(_bx + x + 1, _by - 1);
                int step4 = Math.Clamp((int)Av1Tables.BlockDimensions[ar.BlockSize * 4], 2, 16);
                if (ar.Ref0 > 0 && _f.RefSlots[ar.Ref0 - 1]?.FrameBuffer is Av1FrameBuffer<TPixel> rfb)
                {
                    int ow4 = Math.Min(step4, bw4);
                    int oh4 = Math.Min(bh4, 16) >> 1;
                    int predH4 = ((oh4 * 3) + 3) >> 2;
                    int af2d = Av1Tables.Filter2d[(_a.FilterV[bx4 + x + 1] * 4) + _a.FilterH[bx4 + x + 1]];
                    Av1PlaneBuffer<TPixel> rp = pl == 0 ? rfb.PlaneY : (pl == 1 ? rfb.PlaneU! : rfb.PlaneV!);
                    Av1PlaneBuffer<TPixel> lapBuf = _scratchPlane ??= new Av1PlaneBuffer<TPixel>(128, 128, 128, 128, borderPad: 0, clear: false);
                    Av1MotionComp.Predict(lapBuf, null, 0, 0, rp, rfb.Width, rfb.Height, _bx + x, _by, ow4, predH4, ssX, ssY, ar.Mv0, _f.RefScale[ar.Ref0 - 1], af2d, _seq.BitDepth);
                    Av1MotionComp.ObmcBlendH(dst, dstX + (x * hMul), dstY, lapBuf.RawArray, ow4 * hMul, oh4 * vMul, lapBuf.Stride);
                    i++;
                }
                x += step4;
            }
        }

        if (_bx > _colStart && (pl == 0 || (bw4 * hMul >= 4 && bh4 * vMul >= 4)))
        {
            int maxLeft = Math.Min(maxN, bh4 >> 1);
            for (int i = 0, y = 0; y < h4 && i < maxLeft; )
            {
                ref readonly var lr = ref rm.GetBlock(_bx - 1, _by + y + 1);
                int step4 = Math.Clamp((int)Av1Tables.BlockDimensions[(lr.BlockSize * 4) + 1], 2, 16);
                if (lr.Ref0 > 0 && _f.RefSlots[lr.Ref0 - 1]?.FrameBuffer is Av1FrameBuffer<TPixel> rfb)
                {
                    int ow4 = Math.Min(bw4, 16) >> 1;
                    int oh4 = Math.Min(step4, bh4);
                    int lf2d = Av1Tables.Filter2d[(_left.FilterV[by4 + y + 1] * 4) + _left.FilterH[by4 + y + 1]];
                    Av1PlaneBuffer<TPixel> rp = pl == 0 ? rfb.PlaneY : (pl == 1 ? rfb.PlaneU! : rfb.PlaneV!);
                    Av1PlaneBuffer<TPixel> lapBuf = _scratchPlane ??= new Av1PlaneBuffer<TPixel>(128, 128, 128, 128, borderPad: 0, clear: false);
                    Av1MotionComp.Predict(lapBuf, null, 0, 0, rp, rfb.Width, rfb.Height, _bx, _by + y, ow4, oh4, ssX, ssY, lr.Mv0, _f.RefScale[lr.Ref0 - 1], lf2d, _seq.BitDepth);
                    Av1MotionComp.ObmcBlendV(dst, dstX, dstY + (y * vMul), lapBuf.RawArray, ow4 * hMul, oh4 * vMul, lapBuf.Stride);
                    i++;
                }
                y += step4;
            }
        }
    }

    private void ApplyInterIntra(
        Av1PlaneBuffer<TPixel> dst, int dstX, int dstY, int bxUnit, int byUnit,
        int w4, int h4, int ssX, int ssY, int layoutIdx,
        Av1BlockSize bs, int iiMode, bool isWedge, int wedgeIdx)
    {
        int intraMode = iiMode == 3 ? (int)Av1IntraMode.Smooth : iiMode; // II_SMOOTH_PRED -> SMOOTH_PRED
        int angle = 0;
        int dstOff = dst.OriginOffset + (dstY * dst.Stride) + dstX;
        int impl = Av1IntraPrediction.PrepareEdges(
            bxUnit, bxUnit > (_colStart >> ssX), byUnit, byUnit > (_rowStart >> ssY),
            _colEnd >> ssX, _rowEnd >> ssY, false, false,
            dst.Span, dstOff, dst.Stride, intraMode, ref angle, w4, h4, false, _edgeBuf, 128, _seq.BitDepth);
        Av1PlaneBuffer<TPixel> tmp = _scratchPlane ??= new Av1PlaneBuffer<TPixel>(128, 128, 128, 128, borderPad: 0, clear: false);
        Av1IntraPrediction.Predict(tmp.Span, 0, tmp.Stride, _edgeBuf, 128, w4 * 4, h4 * 4, impl, 0, 0, 0, _seq.BitDepth, false, false);
        ReadOnlySpan<byte> mask = Av1WedgeMasks.GetInterIntraMask(layoutIdx, bs, iiMode, isWedge, wedgeIdx);
        Av1MotionComp.InterIntraBlend(dst, dstX, dstY, tmp.RawArray, w4 * 4, h4 * 4, mask, tmp.Stride);
    }

    private void DecodeInterResiduals(
        ref Av1MsacDecoder msac, Av1BlockSize bs, int segId,
        int bx4, int by4, int cbx4, int cby4, int w4, int h4, int cw4, int ch4,
        int ssX, int ssY, bool hasChroma, Av1TxSize maxYTx, Av1TxSize uvTx, scoped ReadOnlySpan<ushort> txSplit)
    {
        int dqBase = segId * 6;
        Av1TxDim yt = Av1Tables.TxfmDimensions[(int)maxYTx];
        Av1TxDim uvt = Av1Tables.TxfmDimensions[(int)uvTx];
        int savedBx = _bx, savedBy = _by;

        for (int initY = 0; initY < h4; initY += 16)
        {
            int subH4 = Math.Min(h4, initY + 16);
            for (int initX = 0; initX < w4; initX += 16)
            {
                int subW4 = Math.Min(w4, initX + 16);
                int yOff = initY != 0 ? 1 : 0;
                for (int y = initY; y < subH4; y += yt.H, yOff++)
                {
                    int xOff = initX != 0 ? 1 : 0;
                    for (int x = initX; x < subW4; x += yt.W, xOff++)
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
                    for (int y = initY >> ssY; y < subCh4; y += uvt.H)
                    {
                        int curBy = savedBy + (y << ssY);
                        for (int x = initX >> ssX; x < subCw4; x += uvt.W)
                        {
                            int curBx = savedBx + (x << ssX);
                            Av1TxType lumaTxtp = _txtpMap[((by4 + (y << ssY)) * 32) + bx4 + (x << ssX)];
                            int eob = Av1CoeffDecoder.DecodeCoefficients(
                                ref msac, _cdfPtr, _fh, _seq, aCc, cbx4 + x, lCc, cby4 + y,
                                uvTx, bs, segId, false, 0, 0, 0, 1 + pl, lumaTxtp,
                                _coeff, _levels, _activeDq[cdq], _activeDq[cdq + 1],
                                Av1QuantMatrices.GetTable(_fh, 1 + pl, uvTx), out Av1TxType txType, out byte resCtx);
                            lCc.AsSpan(cby4 + y, Math.Min((int)uvt.H, (_f.Bh4 - curBy + ssY) >> ssY)).Fill(resCtx);
                            aCc.AsSpan(cbx4 + x, Math.Min((int)uvt.W, (_f.Bw4 - curBx + ssX) >> ssX)).Fill(resCtx);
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

    private void UpdateInterContexts(
        int bx4, int by4, int bw4, int bh4, int cbx4, int cby4, int cbw4, int cbh4,
        int bwLog, int bhLog, int segPred, bool skipMode, bool skip,
        byte compType, byte fH, byte fV, byte mode, sbyte ref0, sbyte ref1, bool hasChroma)
    {
        byte sp = (byte)segPred;
        byte sm = skipMode ? (byte)1 : (byte)0;
        byte sk = skip ? (byte)1 : (byte)0;

        _left.SegPred.AsSpan(by4, bh4).Fill(sp); _a.SegPred.AsSpan(bx4, bw4).Fill(sp);
        _left.SkipMode.AsSpan(by4, bh4).Fill(sm); _a.SkipMode.AsSpan(bx4, bw4).Fill(sm);
        _left.Intra.AsSpan(by4, bh4).Clear(); _a.Intra.AsSpan(bx4, bw4).Clear();
        _left.Skip.AsSpan(by4, bh4).Fill(sk); _a.Skip.AsSpan(bx4, bw4).Fill(sk);
        _left.PalSz.AsSpan(by4, bh4).Clear(); _a.PalSz.AsSpan(bx4, bw4).Clear();
        _palSzUvLeft.AsSpan(by4, bh4).Clear(); _palSzUvAbove.AsSpan(bx4, bw4).Clear();
        _left.TxIntra.AsSpan(by4, bh4).Fill((sbyte)bhLog); _a.TxIntra.AsSpan(bx4, bw4).Fill((sbyte)bwLog);
        _left.CompType.AsSpan(by4, bh4).Fill(compType); _a.CompType.AsSpan(bx4, bw4).Fill(compType);
        _left.FilterH.AsSpan(by4, bh4).Fill(fH); _a.FilterH.AsSpan(bx4, bw4).Fill(fH);
        _left.FilterV.AsSpan(by4, bh4).Fill(fV); _a.FilterV.AsSpan(bx4, bw4).Fill(fV);
        _left.Mode.AsSpan(by4, bh4).Fill(mode); _a.Mode.AsSpan(bx4, bw4).Fill(mode);
        _left.Ref0.AsSpan(by4, bh4).Fill(ref0); _a.Ref0.AsSpan(bx4, bw4).Fill(ref0);
        _left.Ref1.AsSpan(by4, bh4).Fill(ref1); _a.Ref1.AsSpan(bx4, bw4).Fill(ref1);
        if (hasChroma)
        {
            _left.UvMode.AsSpan(cby4, cbh4).Clear();
            _a.UvMode.AsSpan(cbx4, cbw4).Clear();
        }
    }
}
