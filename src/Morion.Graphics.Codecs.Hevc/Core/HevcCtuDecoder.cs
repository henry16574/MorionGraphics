namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §7.3.8 完整 CTU（SAO、Coding Quadtree、CU、PU、TU、I_PCM、MPM、Chroma Intra Mode、
/// <c>cu_qp_delta</c> 與 <c>cu_chroma_qp_offset</c>）解碼器。
/// </summary>
internal sealed partial class HevcCtuDecoder
{
    private HevcFrameBuffer _fb = null!;
    private HevcSps _sps = null!;
    private HevcPps _pps = null!;
    private HevcSliceHeader _sh = null!;
    private HevcCabacDecoder _cabac = null!;

    private int _currentQpY;
    private int _currentSliceStartRs;
    private int _currentCuCbQpOffset;
    private int _currentCuCrQpOffset;
    private bool _isCuQpDeltaCoded;
    private bool _isCuChromaQpOffsetCoded;
    private int _log2CtbSize;
    private int _log2MinCbSize;
    private int _log2MinTbSize;
    private int _log2MaxTbSize;

    // Temporary scratch buffers for residual/prediction (reused across pooled decode calls)
    private readonly ushort[] _predBuf = new ushort[64 * 64];
    private readonly ushort[] _chromaPredCb = new ushort[64 * 64];
    private readonly ushort[] _chromaPredCr = new ushort[64 * 64];

    public HevcCtuDecoder()
    {
    }

    public HevcCtuDecoder(
        HevcFrameBuffer fb, HevcSps sps, HevcPps pps, HevcSliceHeader sh, HevcCabacDecoder cabac, int sliceStartRs)
    {
        Bind(fb, sps, pps, sh, cabac, sliceStartRs);
    }

    public void Bind(
        HevcFrameBuffer fb, HevcSps sps, HevcPps pps, HevcSliceHeader sh, HevcCabacDecoder cabac, int sliceStartRs)
    {
        _fb = fb;
        _sps = sps;
        _pps = pps;
        _sh = sh;
        _cabac = cabac;
        _currentQpY = sh.SliceQpY;
        _currentSliceStartRs = sliceStartRs;
        _currentCuCbQpOffset = 0;
        _currentCuCrQpOffset = 0;
        _isCuQpDeltaCoded = false;
        _isCuChromaQpOffsetCoded = false;
        _log2CtbSize = sps.Log2CtbSize;
        _log2MinCbSize = sps.Log2MinCbSize;
        _log2MinTbSize = sps.Log2MinTbSize;
        _log2MaxTbSize = sps.Log2MaxTbSize;
    }

    public void Unbind()
    {
        _fb = null!;
        _sps = null!;
        _pps = null!;
        _sh = null!;
        _cabac = null!;
    }

    public void ResetQpForSliceOrTile()
    {
        _currentQpY = _sh.SliceQpY;
        _isCuQpDeltaCoded = false;
        _isCuChromaQpOffsetCoded = false;
        _currentCuCbQpOffset = 0;
        _currentCuCrQpOffset = 0;
    }

    public void DecodeCtu(int ctbX, int ctbY)
    {
        int ctbRs = (ctbY * _fb.CtbsW) + ctbX;
        int xCtb = ctbX << _log2CtbSize;
        int yCtb = ctbY << _log2CtbSize;

        _fb.CtbSliceStart[ctbRs] = (ushort)_currentSliceStartRs;
        _fb.CtbTileId[ctbRs] = (ushort)_pps.TileId[_pps.CtbAddrRsToTs[ctbRs]];
        _fb.CtbSaoLuma[ctbRs] = (byte)(_sh.SliceSaoLumaFlag ? 1 : 0);
        _fb.CtbSaoChroma[ctbRs] = (byte)(_sh.SliceSaoChromaFlag ? 1 : 0);
        _fb.CtbDeblockDisabled[ctbRs] = (byte)(_sh.SliceDeblockingFilterDisabled ? 1 : 0);
        _fb.CtbBetaOffDiv2[ctbRs] = (sbyte)_sh.SliceBetaOffsetDiv2;
        _fb.CtbTcOffDiv2[ctbRs] = (sbyte)_sh.SliceTcOffsetDiv2;
        _fb.CtbFilterAcrossSlices[ctbRs] = (byte)(_sh.SliceLoopFilterAcrossSlicesEnabled ? 1 : 0);

        // Stamp slice address on 4x4 grid covering this CTB
        int ctb4 = 1 << (_log2CtbSize - 2);
        int x4Base = xCtb >> 2;
        int y4Base = yCtb >> 2;
        for (int dy = 0; dy < ctb4 && y4Base + dy < _fb.GridH4; dy++)
        {
            int row = ((y4Base + dy) * _fb.GridW4) + x4Base;
            int lim = Math.Min(ctb4, _fb.GridW4 - x4Base);
            _fb.SliceAddrRs.AsSpan(row, lim).Fill((ushort)_currentSliceStartRs);
        }

        if (_sh.SliceSaoLumaFlag || _sh.SliceSaoChromaFlag)
            DecodeSao(ctbX, ctbY, ctbRs);

        DecodeCodingQuadtree(xCtb, yCtb, _log2CtbSize, 0);
    }

    private void DecodeSao(int ctbX, int ctbY, int ctbRs)
    {
        var sao = new HevcSaoParams();
        int tileId = _fb.CtbTileId[ctbRs];

        bool leftAvail = ctbX > 0 &&
                         (!_pps.TilesEnabled || _fb.CtbTileId[ctbRs - 1] == tileId) &&
                         _fb.CtbSliceStart[ctbRs - 1] == _fb.CtbSliceStart[ctbRs];
        bool upAvail = ctbY > 0 &&
                       (!_pps.TilesEnabled || _fb.CtbTileId[ctbRs - _fb.CtbsW] == tileId) &&
                       _fb.CtbSliceStart[ctbRs - _fb.CtbsW] == _fb.CtbSliceStart[ctbRs];

        if (leftAvail)
            sao.MergeLeft = _cabac.DecodeDecision(HevcCabacTables.CtxSaoMergeFlag) != 0;
        if (!sao.MergeLeft && upAvail)
            sao.MergeUp = _cabac.DecodeDecision(HevcCabacTables.CtxSaoMergeFlag) != 0;

        if (sao.MergeLeft)
        {
            sao = _fb.SaoParams[ctbRs - 1];
            sao.MergeLeft = true;
            _fb.SaoParams[ctbRs] = sao;
            return;
        }
        if (sao.MergeUp)
        {
            sao = _fb.SaoParams[ctbRs - _fb.CtbsW];
            sao.MergeUp = true;
            _fb.SaoParams[ctbRs] = sao;
            return;
        }

        int numComps = _sps.ChromaArrayType != 0 ? 3 : 1;
        Span<int> offsets = stackalloc int[4];
        for (int cIdx = 0; cIdx < numComps; cIdx++)
        {
            if (cIdx == 0 && !_sh.SliceSaoLumaFlag) continue;
            if (cIdx > 0 && !_sh.SliceSaoChromaFlag) continue;

            if (cIdx == 2)
            {
                sao.TypeIdxCr = sao.TypeIdxCb;
                sao.BandPosCr = sao.BandPosCb;
            }
            else
            {
                int typeIdx = 0;
                if (_cabac.DecodeDecision(HevcCabacTables.CtxSaoTypeIdx) != 0)
                    typeIdx = _cabac.DecodeBypass() + 1; // 1=BO, 2=EO
                if (cIdx == 0) sao.TypeIdxY = (byte)typeIdx;
                else sao.TypeIdxCb = (byte)typeIdx;
            }

            int baseType = cIdx == 0 ? sao.TypeIdxY : (cIdx == 1 ? sao.TypeIdxCb : sao.TypeIdxCr);
            if (baseType == 0) continue;

            int bd = cIdx == 0 ? _sps.BitDepthLuma : _sps.BitDepthChroma;
            int offsetShift = cIdx == 0
                ? (bd - Math.Min(bd, 10)) + _pps.Log2SaoOffsetScaleLuma
                : (bd - Math.Min(bd, 10)) + _pps.Log2SaoOffsetScaleChroma;
            int cMax = (1 << (Math.Min(bd, 10) - 5)) - 1;

            offsets.Clear();
            for (int i = 0; i < 4; i++)
            {
                int abs = 0;
                while (abs < cMax && _cabac.DecodeBypass() == 1)
                    abs++;
                offsets[i] = abs;
            }

            if (baseType == 1) // Band Offset
            {
                for (int i = 0; i < 4; i++)
                {
                    if (offsets[i] != 0 && _cabac.DecodeBypass() == 1)
                        offsets[i] = -offsets[i];
                }
                int bandPos = _cabac.DecodeBypassBits(5);
                if (cIdx == 0) sao.BandPosY = (byte)bandPos;
                else if (cIdx == 1) sao.BandPosCb = (byte)bandPos;
                else sao.BandPosCr = (byte)bandPos;
            }
            else // Edge Offset
            {
                offsets[2] = -offsets[2];
                offsets[3] = -offsets[3];
                if (cIdx != 2)
                {
                    int eoClass = _cabac.DecodeBypassBits(2); // 0..3 -> typeIdx 2..5
                    if (cIdx == 0) sao.TypeIdxY = (byte)(2 + eoClass);
                    else sao.TypeIdxCb = (byte)(2 + eoClass);
                }
                else
                {
                    sao.TypeIdxCr = sao.TypeIdxCb;
                }
            }

            for (int i = 0; i < 4; i++)
                offsets[i] = Math.Clamp(offsets[i] << offsetShift, short.MinValue, short.MaxValue);

            if (cIdx == 0)
            {
                sao.OffsetY0 = (short)offsets[0]; sao.OffsetY1 = (short)offsets[1];
                sao.OffsetY2 = (short)offsets[2]; sao.OffsetY3 = (short)offsets[3];
            }
            else if (cIdx == 1)
            {
                sao.OffsetCb0 = (short)offsets[0]; sao.OffsetCb1 = (short)offsets[1];
                sao.OffsetCb2 = (short)offsets[2]; sao.OffsetCb3 = (short)offsets[3];
            }
            else
            {
                sao.OffsetCr0 = (short)offsets[0]; sao.OffsetCr1 = (short)offsets[1];
                sao.OffsetCr2 = (short)offsets[2]; sao.OffsetCr3 = (short)offsets[3];
            }
        }

        _fb.SaoParams[ctbRs] = sao;
    }

    private void DecodeCodingQuadtree(int x0, int y0, int log2CbSize, int cqtDepth)
    {
        bool splitCuFlag;
        int cbSize = 1 << log2CbSize;
        if (x0 + cbSize <= _sps.Width && y0 + cbSize <= _sps.Height && log2CbSize > _log2MinCbSize)
        {
            int ctxInc = 0;
            if (x0 > 0)
            {
                int lIdx = _fb.Idx4(x0 - 1, y0);
                if (_fb.SliceAddrRs[lIdx] == _currentSliceStartRs && _fb.SplitDepth[lIdx] > cqtDepth)
                    ctxInc++;
            }
            if (y0 > 0)
            {
                int tIdx = _fb.Idx4(x0, y0 - 1);
                if (_fb.SliceAddrRs[tIdx] == _currentSliceStartRs && _fb.SplitDepth[tIdx] > cqtDepth)
                    ctxInc++;
            }
            splitCuFlag = _cabac.DecodeDecision(HevcCabacTables.CtxSplitCodingQuadtreeFlag + ctxInc) != 0;
        }
        else
        {
            splitCuFlag = log2CbSize > _log2MinCbSize;
        }

        if (_pps.CuQpDeltaEnabled && cqtDepth <= _pps.DiffCuQpDeltaDepth)
        {
            _isCuQpDeltaCoded = false;
            _currentQpY = PredictQpY(x0, y0);
        }
        if (_sh.CuChromaQpOffsetEnabled && cqtDepth <= _pps.DiffCuChromaQpOffsetDepth)
        {
            _isCuChromaQpOffsetCoded = false;
            _currentCuCbQpOffset = 0;
            _currentCuCrQpOffset = 0;
        }

        if (splitCuFlag)
        {
            int half = cbSize >> 1;
            int childLog2 = log2CbSize - 1;
            int childDepth = cqtDepth + 1;
            DecodeCodingQuadtree(x0, y0, childLog2, childDepth);
            if (x0 + half < _sps.Width)
                DecodeCodingQuadtree(x0 + half, y0, childLog2, childDepth);
            if (y0 + half < _sps.Height)
                DecodeCodingQuadtree(x0, y0 + half, childLog2, childDepth);
            if (x0 + half < _sps.Width && y0 + half < _sps.Height)
                DecodeCodingQuadtree(x0 + half, y0 + half, childLog2, childDepth);
        }
        else
        {
            DecodeCodingUnit(x0, y0, log2CbSize, cqtDepth);
        }
    }

    private int PredictQpY(int xQg, int yQg)
    {
        int xCtb = (xQg >> _log2CtbSize) << _log2CtbSize;
        int yCtb = (yQg >> _log2CtbSize) << _log2CtbSize;
        int qpA = _currentQpY;
        int qpB = _currentQpY;

        if (xQg > xCtb)
        {
            int idxA = _fb.Idx4(xQg - 1, yQg);
            if (_fb.SliceAddrRs[idxA] == _currentSliceStartRs)
                qpA = _fb.QpY[idxA];
        }
        if (yQg > yCtb)
        {
            int idxB = _fb.Idx4(xQg, yQg - 1);
            if (_fb.SliceAddrRs[idxB] == _currentSliceStartRs)
                qpB = _fb.QpY[idxB];
        }
        return (qpA + qpB + 1) >> 1;
    }

    private void DecodeCodingUnit(int x0, int y0, int log2CbSize, int cqtDepth)
    {
        int cbSize = 1 << log2CbSize;
        bool transquantBypass = _pps.TransquantBypassEnabled &&
                                _cabac.DecodeDecision(HevcCabacTables.CtxCuTransquantBypassFlag) != 0;

        bool cuSkip = false;
        if (_sh.SliceType != HevcSliceType.I)
        {
            int ctxSkip = 0;
            if (x0 > 0)
            {
                int lIdx = _fb.Idx4(x0 - 1, y0);
                if (_fb.SliceAddrRs[lIdx] == _currentSliceStartRs && _fb.CuSkip[lIdx] != 0)
                    ctxSkip++;
            }
            if (y0 > 0)
            {
                int tIdx = _fb.Idx4(x0, y0 - 1);
                if (_fb.SliceAddrRs[tIdx] == _currentSliceStartRs && _fb.CuSkip[tIdx] != 0)
                    ctxSkip++;
            }
            cuSkip = _cabac.DecodeDecision(HevcCabacTables.CtxCuSkipFlag + ctxSkip) != 0;
        }

        // Stamp split depth, skip, transquantBypass, PU top/left boundary on 4x4 grid
        StampCuGrid(x0, y0, cbSize, cqtDepth, cuSkip, transquantBypass);

        if (cuSkip)
        {
            int mergeIdx = DecodeMergeIdx();
            HevcMvField mv = HevcInterPrediction.DeriveMergeCandidate(
                _fb, _pps, _sh, x0, y0, cbSize, x0, y0, cbSize, cbSize, 0, 0, mergeIdx);
            StampPredMode(x0, y0, cbSize, cbSize, HevcPredMode.Skip, mv);
            HevcInterPrediction.PredictPu(_fb, _sh, x0, y0, cbSize, cbSize, mv);
            StampQp(x0, y0, cbSize);
            return;
        }

        bool isIntra = _sh.SliceType == HevcSliceType.I ||
                       _cabac.DecodeDecision(HevcCabacTables.CtxPredModeFlag) == 1;

        int partMode = 0; // 0=2Nx2N, 1=2NxN, 2=Nx2N, 3=NxN, 4=2NxnU, 5=2NxnD, 6=nLx2N, 7=nRx2N
        if (!isIntra || log2CbSize == _log2MinCbSize)
            partMode = DecodePartMode(isIntra, log2CbSize);

        if (isIntra)
        {
            bool pcmFlag = false;
            if (partMode == 0 && _sps.PcmEnabled &&
                log2CbSize >= _sps.Log2MinPcmCbSize && log2CbSize <= _sps.Log2MaxPcmCbSize)
            {
                pcmFlag = _cabac.DecodeTerminate() != 0;
            }

            if (pcmFlag)
            {
                DecodePcmCu(x0, y0, cbSize);
                return;
            }

            DecodeIntraCu(x0, y0, log2CbSize, partMode, transquantBypass);
        }
        else
        {
            DecodeInterCu(x0, y0, log2CbSize, partMode, transquantBypass);
        }
    }

    private int DecodePartMode(bool isIntra, int log2CbSize)
    {
        if (isIntra)
        {
            // For intra at minCbSize: bin 1 => 2Nx2N(0), bin 0 => NxN(3)
            return _cabac.DecodeDecision(HevcCabacTables.CtxPartMode) != 0 ? 0 : 3;
        }

        if (_cabac.DecodeDecision(HevcCabacTables.CtxPartMode) != 0)
            return 0; // 2Nx2N

        if (_cabac.DecodeDecision(HevcCabacTables.CtxPartMode + 1) != 0)
        {
            // Horizontal splits (2NxN / AMP)
            if (log2CbSize > _log2MinCbSize && _sps.AmpEnabled)
            {
                if (_cabac.DecodeDecision(HevcCabacTables.CtxPartMode + 3) != 0)
                    return 1; // 2NxN
                return _cabac.DecodeBypass() == 0 ? 4 : 5; // 2NxnU : 2NxnD
            }
            return 1; // 2NxN
        }
        else
        {
            if (log2CbSize == _log2MinCbSize && log2CbSize > 3)
            {
                if (_cabac.DecodeDecision(HevcCabacTables.CtxPartMode + 2) != 0)
                    return 2; // Nx2N
                return 3; // NxN
            }
            if (log2CbSize > _log2MinCbSize && _sps.AmpEnabled)
            {
                if (_cabac.DecodeDecision(HevcCabacTables.CtxPartMode + 3) != 0)
                    return 2; // Nx2N
                return _cabac.DecodeBypass() == 0 ? 6 : 7; // nLx2N : nRx2N
            }
            return 2; // Nx2N
        }
    }

    private void DecodePcmCu(int x0, int y0, int cbSize)
    {
        _cabac.ByteAlignForPcm();
        int bitAccum = 0;
        int bitCount = 0;
        int bdY = _sps.PcmBitDepthLuma;
        int bdC = _sps.PcmBitDepthChroma;
        int shiftY = _sps.BitDepthLuma - bdY;
        int shiftC = _sps.BitDepthChroma - bdC;

        for (int y = 0; y < cbSize; y++)
        {
            int row = ((y0 + y) * _fb.Width) + x0;
            for (int x = 0; x < cbSize; x++)
            {
                int val = _cabac.ReadRawBitsAligned(bdY, ref bitAccum, ref bitCount);
                _fb.PlaneY[row + x] = (ushort)(val << shiftY);
            }
        }

        if (_sps.ChromaArrayType != 0)
        {
            int cw = cbSize / _fb.SubWidthC;
            int ch = cbSize / _fb.SubHeightC;
            int cx0 = x0 / _fb.SubWidthC;
            int cy0 = y0 / _fb.SubHeightC;
            for (int y = 0; y < ch; y++)
            {
                int row = ((cy0 + y) * _fb.ChromaWidth) + cx0;
                for (int x = 0; x < cw; x++)
                    _fb.PlaneCb[row + x] = (ushort)(_cabac.ReadRawBitsAligned(bdC, ref bitAccum, ref bitCount) << shiftC);
            }
            for (int y = 0; y < ch; y++)
            {
                int row = ((cy0 + y) * _fb.ChromaWidth) + cx0;
                for (int x = 0; x < cw; x++)
                    _fb.PlaneCr[row + x] = (ushort)(_cabac.ReadRawBitsAligned(bdC, ref bitAccum, ref bitCount) << shiftC);
            }
        }

        _cabac.InitArithmeticEngine();

        int n4 = cbSize >> 2;
        for (int dy = 0; dy < n4; dy++)
        {
            for (int dx = 0; dx < n4; dx++)
            {
                int idx = (((y0 >> 2) + dy) * _fb.GridW4) + ((x0 >> 2) + dx);
                _fb.PredMode[idx] = (byte)HevcPredMode.Intra;
                _fb.PcmFlag[idx] = 1;
                _fb.IntraPredModeY[idx] = 1; // DC
                _fb.MvFields[idx] = HevcMvField.Intra;
                _fb.QpY[idx] = (sbyte)Math.Clamp(_currentQpY, -128, 127);
            }
        }
    }

    private void DecodeIntraCu(int x0, int y0, int log2CbSize, int partMode, bool transquantBypass)
    {
        int cbSize = 1 << log2CbSize;
        int pbOffset = partMode == 3 ? (cbSize >> 1) : cbSize;
        int numParts = partMode == 3 ? 2 : 1;

        Span<int> prevIntraFlag = stackalloc int[4];
        Span<int> mpmIdx = stackalloc int[4];
        Span<int> remIntraMode = stackalloc int[4];
        Span<int> intraModeY = stackalloc int[4];

        int pIdx = 0;
        for (int j = 0; j < numParts; j++)
            for (int i = 0; i < numParts; i++)
                prevIntraFlag[pIdx++] = _cabac.DecodeDecision(HevcCabacTables.CtxPrevIntraLumaPredFlag);

        pIdx = 0;
        for (int j = 0; j < numParts; j++)
        {
            for (int i = 0; i < numParts; i++)
            {
                if (prevIntraFlag[pIdx] != 0)
                {
                    int idx = 0;
                    if (_cabac.DecodeBypass() != 0)
                        idx = 1 + _cabac.DecodeBypass();
                    mpmIdx[pIdx] = idx;
                }
                else
                {
                    remIntraMode[pIdx] = _cabac.DecodeBypassBits(5);
                }
                pIdx++;
            }
        }

        // Derive actual luma intra modes using 3-MPM (§8.4.2)
        pIdx = 0;
        for (int j = 0; j < numParts; j++)
        {
            for (int i = 0; i < numParts; i++)
            {
                int xp = x0 + (i * pbOffset);
                int yp = y0 + (j * pbOffset);
                int mode = DeriveLumaIntraMode(xp, yp, prevIntraFlag[pIdx] != 0, mpmIdx[pIdx], remIntraMode[pIdx]);
                intraModeY[pIdx] = mode;
                StampIntraMode(xp, yp, pbOffset, (byte)mode);
                pIdx++;
            }
        }

        // Chroma intra prediction modes (§7.3.8.5 & Table 8-2)
        int intraModeC = 0;
        Span<int> intraModesC4 = stackalloc int[4];
        intraModesC4.Clear();
        if (_sps.ChromaArrayType != 0)
        {
            if (_sps.ChromaArrayType == 3 && partMode == 3)
            {
                for (int k = 0; k < 4; k++)
                    intraModesC4[k] = DecodeChromaIntraMode(intraModeY[k]);
                intraModeC = intraModesC4[0];
            }
            else
            {
                intraModeC = DecodeChromaIntraMode(intraModeY[0]);
                intraModesC4.Fill(intraModeC);
            }
        }

        int maxTrafoDepth = partMode == 3
            ? _sps.MaxTransformHierarchyDepthIntra + 1
            : _sps.MaxTransformHierarchyDepthIntra;

        DecodeTransformTree(
            x0, y0, x0, y0, log2CbSize, 0, 0, true, transquantBypass, maxTrafoDepth,
            partMode == 3, intraModeY[0], intraModesC4[0], intraModesC4, 0, 0);

        StampQp(x0, y0, cbSize);
    }

    private int DecodeChromaIntraMode(int lumaMode)
    {
        if (_cabac.DecodeDecision(HevcCabacTables.CtxIntraChromaPredMode) == 0)
            return lumaMode; // DM mode (intra_chroma_pred_mode == 4)

        int code = _cabac.DecodeBypassBits(2); // 0..3 -> {0, 26, 10, 1}
        int baseMode = code switch
        {
            0 => 0,
            1 => 26,
            2 => 10,
            _ => 1
        };
        return baseMode == lumaMode ? 34 : baseMode;
    }

    private int DeriveLumaIntraMode(int xp, int yp, bool prevFlag, int mpmIdx, int remMode)
    {
        int candA = 1;
        int candB = 1;
        if (xp > 0)
        {
            int idxA = _fb.Idx4(xp - 1, yp);
            if (_fb.SliceAddrRs[idxA] == _currentSliceStartRs &&
                _fb.PredMode[idxA] == (byte)HevcPredMode.Intra &&
                _fb.PcmFlag[idxA] == 0)
            {
                candA = _fb.IntraPredModeY[idxA];
            }
        }
        int yCtb = (yp >> _log2CtbSize) << _log2CtbSize;
        if (yp > yCtb && yp > 0)
        {
            int idxB = _fb.Idx4(xp, yp - 1);
            if (_fb.SliceAddrRs[idxB] == _currentSliceStartRs &&
                _fb.PredMode[idxB] == (byte)HevcPredMode.Intra &&
                _fb.PcmFlag[idxB] == 0)
            {
                candB = _fb.IntraPredModeY[idxB];
            }
        }

        Span<int> mpm = stackalloc int[3];
        if (candA == candB)
        {
            if (candA < 2)
            {
                mpm[0] = 0; mpm[1] = 1; mpm[2] = 26;
            }
            else
            {
                mpm[0] = candA;
                mpm[1] = 2 + ((candA + 29) % 32);
                mpm[2] = 2 + ((candA - 1) % 32);
            }
        }
        else
        {
            mpm[0] = candA;
            mpm[1] = candB;
            if (candA != 0 && candB != 0) mpm[2] = 0;
            else if (candA != 1 && candB != 1) mpm[2] = 1;
            else mpm[2] = 26;
        }

        if (prevFlag)
            return mpm[Math.Clamp(mpmIdx, 0, 2)];

        // Sort mpm ascending
        if (mpm[0] > mpm[1]) (mpm[0], mpm[1]) = (mpm[1], mpm[0]);
        if (mpm[0] > mpm[2]) (mpm[0], mpm[2]) = (mpm[2], mpm[0]);
        if (mpm[1] > mpm[2]) (mpm[1], mpm[2]) = (mpm[2], mpm[1]);

        int mode = remMode;
        if (mode >= mpm[0]) mode++;
        if (mode >= mpm[1]) mode++;
        if (mode >= mpm[2]) mode++;
        return Math.Clamp(mode, 0, 34);
    }

}
