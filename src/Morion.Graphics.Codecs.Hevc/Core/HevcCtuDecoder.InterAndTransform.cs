namespace Morion.Graphics.Codecs.Hevc.Core;

internal sealed partial class HevcCtuDecoder
{
    private void DecodeInterCu(int x0, int y0, int log2CbSize, int partMode, bool transquantBypass)
    {
        int cbSize = 1 << log2CbSize;
        int numParts = partMode == 0 ? 1 : (partMode == 3 ? 4 : 2);
        bool anyMergeFalse = false;

        for (int pIdx = 0; pIdx < numParts; pIdx++)
        {
            GetPuGeometry(x0, y0, cbSize, partMode, pIdx, out int xPb, out int yPb, out int nPbW, out int nPbH);
            if (pIdx > 0)
            {
                if (xPb > x0) MarkPuBoundaryV(xPb, yPb, nPbH);
                if (yPb > y0) MarkPuBoundaryH(xPb, yPb, nPbW);
            }

            bool mergeFlag = _cabac.DecodeDecision(HevcCabacTables.CtxMergeFlag) != 0;
            HevcMvField mv;
            if (mergeFlag)
            {
                int mergeIdx = DecodeMergeIdx();
                mv = HevcInterPrediction.DeriveMergeCandidate(
                    _fb, _pps, _sh, x0, y0, cbSize, xPb, yPb, nPbW, nPbH, pIdx, partMode, mergeIdx);
            }
            else
            {
                anyMergeFalse = true;
                mv = DecodeInterAmvp(xPb, yPb, nPbW, nPbH, cbSize);
            }

            StampPredMode(xPb, yPb, nPbW, nPbH, HevcPredMode.Inter, mv);
            HevcInterPrediction.PredictPu(_fb, _sh, xPb, yPb, nPbW, nPbH, mv);
        }

        bool rqtRootCbf = true;
        if (!(partMode == 0 && !anyMergeFalse))
            rqtRootCbf = _cabac.DecodeDecision(HevcCabacTables.CtxRqtRootCbf) != 0;

        if (rqtRootCbf)
        {
            DecodeTransformTree(
                x0, y0, x0, y0, log2CbSize, 0, 0, false, transquantBypass,
                _sps.MaxTransformHierarchyDepthInter, false, 1, 1, default, 0, 0);
        }
        StampQp(x0, y0, cbSize);
    }

    private HevcMvField DecodeInterAmvp(int xPb, int yPb, int nPbW, int nPbH, int cbSize)
    {
        int interPredIdc = 0; // 0=L0, 1=L1, 2=BI
        if (_sh.SliceType == HevcSliceType.B)
        {
            if (nPbW + nPbH == 12)
            {
                interPredIdc = _cabac.DecodeDecision(HevcCabacTables.CtxInterPredIdc + 4);
            }
            else
            {
                int depth = Math.Min((int)_fb.SplitDepth[_fb.Idx4(xPb, yPb)], 3);
                if (_cabac.DecodeDecision(HevcCabacTables.CtxInterPredIdc + depth) != 0)
                    interPredIdc = 2;
                else
                    interPredIdc = _cabac.DecodeDecision(HevcCabacTables.CtxInterPredIdc + 4);
            }
        }
        _ = cbSize;

        var mv = HevcMvField.Intra;
        if (interPredIdc is 0 or 2)
        {
            int refIdx = DecodeRefIdx(Math.Max(1, _sh.NumRefIdxL0Active));
            int clampedRef = Math.Min(refIdx, Math.Max(0, _fb.NumRefL0 - 1));
            HevcMv mvd = DecodeMvd();
            int mvpFlag = _cabac.DecodeDecision(HevcCabacTables.CtxMvpL0Flag);
            HevcMv mvp = HevcInterPrediction.DeriveAmvpPredictor(_fb, _pps, _sh, xPb, yPb, nPbW, nPbH, 0, clampedRef, mvpFlag);
            mv.Mv0 = new HevcMv(mvp.X + mvd.X, mvp.Y + mvd.Y);
            mv.RefIdx0 = (sbyte)clampedRef;
            mv.Poc0 = _fb.RefPicList0[clampedRef]?.Poc ?? 0;
            mv.PredFlag |= 1;
        }
        if (interPredIdc is 1 or 2)
        {
            int refIdx = DecodeRefIdx(Math.Max(1, _sh.NumRefIdxL1Active));
            int clampedRef = Math.Min(refIdx, Math.Max(0, _fb.NumRefL1 - 1));
            HevcMv mvd = (_sh.MvdL1ZeroFlag && interPredIdc == 2) ? HevcMv.Zero : DecodeMvd();
            int mvpFlag = _cabac.DecodeDecision(HevcCabacTables.CtxMvpL0Flag);
            HevcMv mvp = HevcInterPrediction.DeriveAmvpPredictor(_fb, _pps, _sh, xPb, yPb, nPbW, nPbH, 1, clampedRef, mvpFlag);
            mv.Mv1 = new HevcMv(mvp.X + mvd.X, mvp.Y + mvd.Y);
            mv.RefIdx1 = (sbyte)clampedRef;
            mv.Poc1 = _fb.RefPicList1[clampedRef]?.Poc ?? 0;
            mv.PredFlag |= 2;
        }
        return mv;
    }

    private int DecodeMergeIdx()
    {
        int maxCand = _sh.MaxNumMergeCand;
        if (maxCand <= 1) return 0;
        if (_cabac.DecodeDecision(HevcCabacTables.CtxMergeIdx) == 0) return 0;
        int idx = 1;
        while (idx < maxCand - 1 && _cabac.DecodeBypass() == 1) idx++;
        return idx;
    }

    private int DecodeRefIdx(int numActive)
    {
        if (numActive <= 1) return 0;
        if (_cabac.DecodeDecision(HevcCabacTables.CtxRefIdxL0) == 0) return 0;
        if (numActive == 2) return 1;
        if (_cabac.DecodeDecision(HevcCabacTables.CtxRefIdxL0 + 1) == 0) return 1;
        int idx = 2;
        while (idx < numActive - 1 && _cabac.DecodeBypass() == 1) idx++;
        return idx;
    }

    private HevcMv DecodeMvd()
    {
        int g0x = _cabac.DecodeDecision(HevcCabacTables.CtxAbsMvdGreater0Flag);
        int g0y = _cabac.DecodeDecision(HevcCabacTables.CtxAbsMvdGreater0Flag);
        int g1x = g0x != 0 ? _cabac.DecodeDecision(HevcCabacTables.CtxAbsMvdGreater0Flag + 1) : 0;
        int g1y = g0y != 0 ? _cabac.DecodeDecision(HevcCabacTables.CtxAbsMvdGreater0Flag + 1) : 0;

        int mx = 0, my = 0;
        if (g0x != 0)
        {
            mx = g1x != 0 ? 2 + _cabac.DecodeExpGolombBypass(1) : 1;
            if (_cabac.DecodeBypass() != 0) mx = -mx;
        }
        if (g0y != 0)
        {
            my = g1y != 0 ? 2 + _cabac.DecodeExpGolombBypass(1) : 1;
            if (_cabac.DecodeBypass() != 0) my = -my;
        }
        return new HevcMv(mx, my);
    }

    private void DecodeTransformTree(
        int x0, int y0, int xBase, int yBase, int log2TrafoSize, int trafoDepth, int blkIdx,
        bool isIntra, bool transquantBypass, int maxTrafoDepth, bool intraSplitFlag,
        int intraModeY, int intraModeC, ReadOnlySpan<int> intraModesC4, int cbfCbParent, int cbfCrParent)
    {
        bool splitTransform = false;
        int intraSplitOffset = (isIntra && intraSplitFlag && trafoDepth == 0) ? 1 : 0;
        int size = 1 << log2TrafoSize;

        if (log2TrafoSize <= _log2MaxTbSize &&
            log2TrafoSize > _log2MinTbSize &&
            trafoDepth < maxTrafoDepth &&
            !(intraSplitFlag && trafoDepth == 0))
        {
            int ctxInc = 5 - log2TrafoSize;
            splitTransform = _cabac.DecodeDecision(HevcCabacTables.CtxSplitTransformFlag + Math.Clamp(ctxInc, 0, 2)) != 0;
        }
        else if (log2TrafoSize > _log2MaxTbSize || (intraSplitFlag && trafoDepth == 0))
        {
            splitTransform = true;
        }
        _ = intraSplitOffset;

        int cbfCb = cbfCbParent;
        int cbfCr = cbfCrParent;

        if (_sps.ChromaArrayType != 0 && (log2TrafoSize > 2 || _sps.ChromaArrayType == 3))
        {
            int ctxCbfC = HevcCabacTables.CtxCbfCbCr + Math.Clamp(trafoDepth, 0, 3);
            if (trafoDepth == 0 || cbfCbParent != 0)
                cbfCb = _cabac.DecodeDecision(ctxCbfC);
            if (trafoDepth == 0 || cbfCrParent != 0)
                cbfCr = _cabac.DecodeDecision(ctxCbfC);
        }

        if (splitTransform)
        {
            int half = size >> 1;
            int childLog2 = log2TrafoSize - 1;
            int childDepth = trafoDepth + 1;
            DecodeTransformTree(x0, y0, x0, y0, childLog2, childDepth, 0, isIntra, transquantBypass, maxTrafoDepth, intraSplitFlag, intraModeY, intraModeC, intraModesC4, cbfCb, cbfCr);
            DecodeTransformTree(x0 + half, y0, x0, y0, childLog2, childDepth, 1, isIntra, transquantBypass, maxTrafoDepth, intraSplitFlag, intraModeY, intraModeC, intraModesC4, cbfCb, cbfCr);
            DecodeTransformTree(x0, y0 + half, x0, y0, childLog2, childDepth, 2, isIntra, transquantBypass, maxTrafoDepth, intraSplitFlag, intraModeY, intraModeC, intraModesC4, cbfCb, cbfCr);
            DecodeTransformTree(x0 + half, y0 + half, x0, y0, childLog2, childDepth, 3, isIntra, transquantBypass, maxTrafoDepth, intraSplitFlag, intraModeY, intraModeC, intraModesC4, cbfCb, cbfCr);
            return;
        }

        int cbfLuma = 1;
        if (isIntra || trafoDepth != 0 || cbfCb != 0 || cbfCr != 0)
        {
            int ctxLuma = HevcCabacTables.CtxCbfLuma + (trafoDepth == 0 ? 1 : 0);
            cbfLuma = _cabac.DecodeDecision(ctxLuma);
        }

        if (isIntra)
            intraModeY = _fb.IntraPredModeY[_fb.Idx4(x0, y0)];

        int cuModeC = (intraModesC4.Length >= 4 && intraSplitFlag && _sps.ChromaArrayType == 3)
            ? intraModesC4[Math.Clamp(blkIdx, 0, 3)]
            : intraModeC;

        DecodeTransformUnit(x0, y0, xBase, yBase, log2TrafoSize, trafoDepth, blkIdx, isIntra, transquantBypass, intraModeY, cuModeC, cbfLuma, cbfCb, cbfCr);
    }

    private void DecodeTransformUnit(
        int x0, int y0, int xBase, int yBase, int log2TrafoSize, int trafoDepth, int blkIdx,
        bool isIntra, bool transquantBypass, int intraModeY, int intraModeC, int cbfLuma, int cbfCb, int cbfCr)
    {
        int nTbS = 1 << log2TrafoSize;
        bool hasAnyCbf = cbfLuma != 0 || cbfCb != 0 || cbfCr != 0;

        // Decode cu_qp_delta on first TU with non-zero CBF inside quantization group
        if (hasAnyCbf && _pps.CuQpDeltaEnabled && !_isCuQpDeltaCoded)
        {
            _isCuQpDeltaCoded = true;
            int absVal = 0;
            while (absVal < 5)
            {
                int ctx = HevcCabacTables.CtxCuQpDeltaAbs + (absVal == 0 ? 0 : 1);
                if (_cabac.DecodeDecision(ctx) == 0) break;
                absVal++;
            }
            if (absVal == 5)
                absVal += _cabac.DecodeExpGolombBypass(0);
            if (absVal != 0)
            {
                int delta = _cabac.DecodeBypass() != 0 ? -absVal : absVal;
                int qpRange = 52 + _sps.QpBdOffsetY;
                int rawQp = _currentQpY + delta + _sps.QpBdOffsetY;
                _currentQpY = (((rawQp % qpRange) + qpRange) % qpRange) - _sps.QpBdOffsetY;
            }
        }

        if (hasAnyCbf && _sh.CuChromaQpOffsetEnabled && !_isCuChromaQpOffsetCoded && (cbfCb != 0 || cbfCr != 0))
        {
            _isCuChromaQpOffsetCoded = true;
            if (_cabac.DecodeDecision(HevcCabacTables.CtxCuChromaQpOffsetFlag) != 0)
            {
                int idx = 0;
                if (_pps.ChromaQpOffsetListLen > 1)
                {
                    while (idx < _pps.ChromaQpOffsetListLen - 1 &&
                           _cabac.DecodeDecision(HevcCabacTables.CtxCuChromaQpOffsetIdx) == 1)
                        idx++;
                }
                _currentCuCbQpOffset = _pps.CbQpOffsetList[idx];
                _currentCuCrQpOffset = _pps.CrQpOffsetList[idx];
            }
        }

        // Mark TU boundaries
        MarkTuBoundary(x0, y0, nTbS, cbfLuma != 0);

        // Luma prediction & residual
        if (isIntra)
        {
            HevcIntraPrediction.Predict(_fb, _pps, 0, x0, y0, nTbS, intraModeY, _predBuf, nTbS);
            CopyToPlane(_predBuf, nTbS, _fb.PlaneY, _fb.Width, _fb.Height, x0, y0, nTbS);
        }

        if (cbfLuma != 0)
        {
            Span<int> coeffs = stackalloc int[nTbS * nTbS];
            coeffs.Clear();
            HevcResidualDecoder.DecodeResidualCoding(
                _cabac, _sps, _pps, coeffs, nTbS, 0, isIntra, intraModeY, transquantBypass,
                out bool ts, out bool rdpcm, out bool rdpcmDir);

            ExtractFromPlane(_fb.PlaneY, _fb.Width, _fb.Height, x0, y0, nTbS, _predBuf, nTbS);
            HevcTransformAndQuant.DequantAndInverseTransform(
                _sps, _pps, coeffs, nTbS, 0, isIntra, intraModeY, _currentQpY + _sps.QpBdOffsetY,
                transquantBypass, ts, rdpcm, rdpcmDir, _predBuf, nTbS, _predBuf, nTbS);
            CopyToPlane(_predBuf, nTbS, _fb.PlaneY, _fb.Width, _fb.Height, x0, y0, nTbS);
        }

        // Chroma prediction & residual
        if (_sps.ChromaArrayType != 0)
        {
            bool splitChroma = log2TrafoSize == 2 && _sps.ChromaArrayType != 3;
            if (!splitChroma || blkIdx == 3)
            {
                int log2ChromaS = splitChroma ? 2 : log2TrafoSize - (fbSubWShift());
                int nTbSC = 1 << log2ChromaS;
                int cx0 = (splitChroma ? xBase : x0) / _fb.SubWidthC;
                int cy0 = (splitChroma ? yBase : y0) / _fb.SubHeightC;

                if (isIntra)
                {
                    HevcIntraPrediction.Predict(_fb, _pps, 1, cx0, cy0, nTbSC, intraModeC, _chromaPredCb, nTbSC);
                    CopyToPlane(_chromaPredCb, nTbSC, _fb.PlaneCb, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC);
                    HevcIntraPrediction.Predict(_fb, _pps, 2, cx0, cy0, nTbSC, intraModeC, _chromaPredCr, nTbSC);
                    CopyToPlane(_chromaPredCr, nTbSC, _fb.PlaneCr, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC);
                }

                if (cbfCb != 0)
                {
                    int qpCb = HevcTransformAndQuant.DeriveChromaQp(
                        _currentQpY, _pps.CbQpOffset, _sh.SliceCbQpOffset, _currentCuCbQpOffset,
                        _sps.ChromaArrayType, _sps.QpBdOffsetC);
                    Span<int> coeffs = stackalloc int[nTbSC * nTbSC];
                    coeffs.Clear();
                    HevcResidualDecoder.DecodeResidualCoding(
                        _cabac, _sps, _pps, coeffs, nTbSC, 1, isIntra, intraModeC, transquantBypass,
                        out bool ts, out bool rdpcm, out bool rdpcmDir);

                    ExtractFromPlane(_fb.PlaneCb, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC, _chromaPredCb, nTbSC);
                    HevcTransformAndQuant.DequantAndInverseTransform(
                        _sps, _pps, coeffs, nTbSC, 1, isIntra, intraModeC, qpCb,
                        transquantBypass, ts, rdpcm, rdpcmDir, _chromaPredCb, nTbSC, _chromaPredCb, nTbSC);
                    CopyToPlane(_chromaPredCb, nTbSC, _fb.PlaneCb, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC);
                }

                if (cbfCr != 0)
                {
                    int qpCr = HevcTransformAndQuant.DeriveChromaQp(
                        _currentQpY, _pps.CrQpOffset, _sh.SliceCrQpOffset, _currentCuCrQpOffset,
                        _sps.ChromaArrayType, _sps.QpBdOffsetC);
                    Span<int> coeffs = stackalloc int[nTbSC * nTbSC];
                    coeffs.Clear();
                    HevcResidualDecoder.DecodeResidualCoding(
                        _cabac, _sps, _pps, coeffs, nTbSC, 2, isIntra, intraModeC, transquantBypass,
                        out bool ts, out bool rdpcm, out bool rdpcmDir);

                    ExtractFromPlane(_fb.PlaneCr, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC, _chromaPredCr, nTbSC);
                    HevcTransformAndQuant.DequantAndInverseTransform(
                        _sps, _pps, coeffs, nTbSC, 2, isIntra, intraModeC, qpCr,
                        transquantBypass, ts, rdpcm, rdpcmDir, _chromaPredCr, nTbSC, _chromaPredCr, nTbSC);
                    CopyToPlane(_chromaPredCr, nTbSC, _fb.PlaneCr, _fb.ChromaWidth, _fb.ChromaHeight, cx0, cy0, nTbSC);
                }
            }
        }
        _ = trafoDepth;
    }

    private int fbSubWShift() => _fb.SubWidthC == 2 ? 1 : 0;

    private void StampCuGrid(int x0, int y0, int size, int depth, bool skip, bool tqBypass)
    {
        int x4 = x0 >> 2, y4 = y0 >> 2, n4 = size >> 2;
        for (int dy = 0; dy < n4 && y4 + dy < _fb.GridH4; dy++)
        {
            for (int dx = 0; dx < n4 && x4 + dx < _fb.GridW4; dx++)
            {
                int idx = ((y4 + dy) * _fb.GridW4) + x4 + dx;
                _fb.SplitDepth[idx] = (byte)depth;
                _fb.CuSkip[idx] = (byte)(skip ? 1 : 0);
                _fb.TransquantBypass[idx] = (byte)(tqBypass ? 1 : 0);
                if (dx == 0) _fb.PuBoundaryV[idx] = 1;
                if (dy == 0) _fb.PuBoundaryH[idx] = 1;
            }
        }
    }

    private void StampIntraMode(int x0, int y0, int size, byte mode)
    {
        int x4 = x0 >> 2, y4 = y0 >> 2, n4 = size >> 2;
        for (int dy = 0; dy < n4 && y4 + dy < _fb.GridH4; dy++)
        {
            for (int dx = 0; dx < n4 && x4 + dx < _fb.GridW4; dx++)
            {
                int idx = ((y4 + dy) * _fb.GridW4) + x4 + dx;
                _fb.PredMode[idx] = (byte)HevcPredMode.Intra;
                _fb.IntraPredModeY[idx] = mode;
                _fb.MvFields[idx] = HevcMvField.Intra;
            }
        }
    }

    private void StampPredMode(int x0, int y0, int w, int h, HevcPredMode mode, HevcMvField mv)
    {
        int x4 = x0 >> 2, y4 = y0 >> 2;
        int w4 = Math.Max(1, w >> 2), h4 = Math.Max(1, h >> 2);
        for (int dy = 0; dy < h4 && y4 + dy < _fb.GridH4; dy++)
        {
            for (int dx = 0; dx < w4 && x4 + dx < _fb.GridW4; dx++)
            {
                int idx = ((y4 + dy) * _fb.GridW4) + x4 + dx;
                _fb.PredMode[idx] = (byte)mode;
                _fb.MvFields[idx] = mv;
            }
        }
    }

    private void StampQp(int x0, int y0, int size)
    {
        int x4 = x0 >> 2, y4 = y0 >> 2, n4 = size >> 2;
        sbyte q = (sbyte)Math.Clamp(_currentQpY, -48, 51);
        for (int dy = 0; dy < n4 && y4 + dy < _fb.GridH4; dy++)
        {
            int row = ((y4 + dy) * _fb.GridW4) + x4;
            int lim = Math.Min(n4, _fb.GridW4 - x4);
            _fb.QpY.AsSpan(row, lim).Fill(q);
        }
    }

    private void MarkTuBoundary(int x0, int y0, int size, bool cbfY)
    {
        int x4 = x0 >> 2, y4 = y0 >> 2, n4 = Math.Max(1, size >> 2);
        for (int dy = 0; dy < n4 && y4 + dy < _fb.GridH4; dy++)
        {
            for (int dx = 0; dx < n4 && x4 + dx < _fb.GridW4; dx++)
            {
                int idx = ((y4 + dy) * _fb.GridW4) + x4 + dx;
                if (dx == 0) _fb.TuBoundaryV[idx] = 1;
                if (dy == 0) _fb.TuBoundaryH[idx] = 1;
                _fb.CbfY[idx] = (byte)(cbfY ? 1 : 0);
            }
        }
    }

    private void MarkPuBoundaryV(int xPb, int yPb, int nPbH)
    {
        int x4 = xPb >> 2, y4 = yPb >> 2, h4 = Math.Max(1, nPbH >> 2);
        for (int dy = 0; dy < h4 && y4 + dy < _fb.GridH4; dy++)
            _fb.PuBoundaryV[((y4 + dy) * _fb.GridW4) + x4] = 1;
    }

    private void MarkPuBoundaryH(int xPb, int yPb, int nPbW)
    {
        int x4 = xPb >> 2, y4 = yPb >> 2, w4 = Math.Max(1, nPbW >> 2);
        for (int dx = 0; dx < w4 && x4 + dx < _fb.GridW4; dx++)
            _fb.PuBoundaryH[(y4 * _fb.GridW4) + x4 + dx] = 1;
    }

    private static void GetPuGeometry(
        int x0, int y0, int cbSize, int partMode, int pIdx, out int xPb, out int yPb, out int w, out int h)
    {
        int half = cbSize >> 1;
        int qtr = cbSize >> 2;
        switch (partMode)
        {
            case 1: // 2NxN
                xPb = x0; yPb = y0 + (pIdx * half); w = cbSize; h = half; break;
            case 2: // Nx2N
                xPb = x0 + (pIdx * half); yPb = y0; w = half; h = cbSize; break;
            case 3: // NxN
                xPb = x0 + ((pIdx & 1) * half); yPb = y0 + ((pIdx >> 1) * half); w = half; h = half; break;
            case 4: // 2NxnU
                xPb = x0; yPb = y0 + (pIdx * qtr); w = cbSize; h = pIdx == 0 ? qtr : cbSize - qtr; break;
            case 5: // 2NxnD
                xPb = x0; yPb = y0 + (pIdx * (cbSize - qtr)); w = cbSize; h = pIdx == 0 ? cbSize - qtr : qtr; break;
            case 6: // nLx2N
                xPb = x0 + (pIdx * qtr); yPb = y0; w = pIdx == 0 ? qtr : cbSize - qtr; h = cbSize; break;
            case 7: // nRx2N
                xPb = x0 + (pIdx * (cbSize - qtr)); yPb = y0; w = pIdx == 0 ? cbSize - qtr : qtr; h = cbSize; break;
            default: // 2Nx2N
                xPb = x0; yPb = y0; w = cbSize; h = cbSize; break;
        }
    }

    private static void CopyToPlane(ushort[] src, int srcStride, ushort[] dst, int dstStride, int dstH, int x0, int y0, int size)
    {
        for (int y = 0; y < size && y0 + y < dstH; y++)
        {
            int copyW = Math.Min(size, dstStride - x0);
            if (copyW > 0)
                src.AsSpan(y * srcStride, copyW).CopyTo(dst.AsSpan(((y0 + y) * dstStride) + x0, copyW));
        }
    }

    private static void ExtractFromPlane(ushort[] src, int srcStride, int srcH, int x0, int y0, int size, ushort[] dst, int dstStride)
    {
        for (int y = 0; y < size && y0 + y < srcH; y++)
        {
            int copyW = Math.Min(size, srcStride - x0);
            if (copyW > 0)
                src.AsSpan(((y0 + y) * srcStride) + x0, copyW).CopyTo(dst.AsSpan(y * dstStride, copyW));
        }
    }
}
