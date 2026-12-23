using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 解碼會話：管理參數集（VPS/SPS/PPS）、DPB（POC 衍生、RPS 標記、RefPicList0/1 建立）、
/// 多切片／Tile／WPP 解碼、迴路濾波（去區塊與 SAO）與幀輸出排序。
/// </summary>
internal sealed class HevcDecoderSession : IDisposable
{
    private readonly Dictionary<int, HevcVps> _vpsMap = new();
    private readonly Dictionary<int, HevcSps> _spsMap = new();
    private readonly Dictionary<int, HevcPps> _ppsMap = new();
    private readonly List<HevcFrameBuffer> _dpb = [];
    private int _prevPicOrderCntLsb;
    private int _prevPicOrderCntMsb;
    private bool _hasPrevTid0Pic;
    private int _lengthSize = 4;

    public int ConfiguredLengthSize => _lengthSize;

    public void Reset()
    {
        _dpb.Clear();
        _prevPicOrderCntLsb = 0;
        _prevPicOrderCntMsb = 0;
        _hasPrevTid0Pic = false;
    }

    public void ConfigureFromHvcC(ReadOnlySpan<byte> hvcC)
    {
        if (hvcC.IsEmpty) return;
        if (!HevcCoreBitStream.TryParseHvcC(hvcC, out HevcConfigurationRecord? rec) || rec is null)
            return;

        _lengthSize = rec.LengthSize;
        foreach (byte[] nalu in rec.Vps)
        {
            if (HevcParameterParser.TryParseVps(nalu, out HevcVps? vps) && vps is not null)
                _vpsMap[vps.VpsId] = vps;
        }
        foreach (byte[] nalu in rec.Sps)
        {
            if (HevcParameterParser.TryParseSps(nalu, out HevcSps? sps) && sps is not null)
                _spsMap[sps.SpsId] = sps;
        }
        foreach (byte[] nalu in rec.Pps)
        {
            if (HevcParameterParser.TryParsePps(nalu, out HevcPps? pps) && pps is not null)
                _ppsMap[pps.PpsId] = pps;
        }
    }

    public HevcSps? GetFirstSps()
    {
        foreach (HevcSps s in _spsMap.Values) return s;
        return null;
    }

    /// <summary>解碼單一存取單元（可包含 VPS/SPS/PPS/SEI 與一個或多個 Slice Segment NAL 單元）。</summary>
    public bool TryDecodeAccessUnit(
        ReadOnlySpan<byte> bitstream,
        [NotNullWhen(true)] out HevcFrameBuffer? frame,
        ReadOnlySpan<byte> hvcC = default)
    {
        frame = null;
        if (!hvcC.IsEmpty && _spsMap.Count == 0)
            ConfigureFromHvcC(hvcC);

        if (bitstream.IsEmpty) return false;

        List<HevcNalUnit> nals = HevcCoreBitStream.SplitNalUnits(bitstream, _lengthSize, preferLengthPrefixed: !hvcC.IsEmpty);
        if (nals.Count == 0) return false;

        HevcFrameBuffer? currFrame = null;
        HevcSps? currSps = null;
        HevcPps? currPps = null;
        HevcSliceHeader? prevIndependent = null;
        HevcCabacDecoder? activeCabac = null;
        HevcCtuDecoder? activeCtu = null;
        bool anySliceDecoded = false;

        for (int i = 0; i < nals.Count; i++)
        {
            HevcNalUnit nal = nals[i];
            ReadOnlySpan<byte> raw = bitstream.Slice(nal.Offset, nal.Length);

            if (nal.NalType == HevcCoreBitStream.NalVps)
            {
                if (HevcParameterParser.TryParseVps(raw, out HevcVps? vps) && vps is not null)
                    _vpsMap[vps.VpsId] = vps;
                continue;
            }
            if (nal.NalType == HevcCoreBitStream.NalSps)
            {
                if (HevcParameterParser.TryParseSps(raw, out HevcSps? sps) && sps is not null)
                    _spsMap[sps.SpsId] = sps;
                continue;
            }
            if (nal.NalType == HevcCoreBitStream.NalPps)
            {
                if (HevcParameterParser.TryParsePps(raw, out HevcPps? pps) && pps is not null)
                    _ppsMap[pps.PpsId] = pps;
                continue;
            }
            if (!HevcCoreBitStream.IsVclNal(nal.NalType))
                continue;

            byte[] rbsp = HevcCoreBitStream.UnescapeRbsp(raw[2..]);
            if (!HevcSliceHeaderParser.TryParse(rbsp, nal.NalType, _spsMap, _ppsMap, prevIndependent,
                out HevcSliceHeader? sh, out HevcSps? spsUsed, out HevcPps? ppsUsed) ||
                sh is null || spsUsed is null || ppsUsed is null)
            {
                return false;
            }

            if (currFrame is null)
            {
                currSps = spsUsed;
                currPps = ppsUsed;
                currFrame = new HevcFrameBuffer(currSps);
                sh.PicOrderCntVal = ComputePoc(sh, currSps, nal.TemporalIdPlus1 - 1);
                currFrame.Poc = sh.PicOrderCntVal;
                currFrame.OutputFlag = sh.PicOutputFlag;
                currFrame.IsReferenced = !HevcCoreBitStream.IsSubLayerNonReference(nal.NalType);

                if (HevcCoreBitStream.IsIdrNal(nal.NalType) || HevcCoreBitStream.IsBlaNal(nal.NalType))
                    _dpb.Clear();

                MarkReferencePicturesAndBuildLists(currFrame, sh, currSps);
            }
            else
            {
                sh.PicOrderCntVal = currFrame.Poc;
                if (!sh.DependentSliceSegment)
                    MarkReferencePicturesAndBuildLists(currFrame, sh, spsUsed);
            }

            if (!sh.DependentSliceSegment)
                prevIndependent = sh;

            DecodeSliceSegment(currFrame, spsUsed, ppsUsed, sh, rbsp, ref activeCabac, ref activeCtu);
            anySliceDecoded = true;
        }

        if (!anySliceDecoded || currFrame is null || currSps is null || currPps is null)
            return false;

        // Loop filters (§8.7)
        HevcLoopFilters.ApplyDeblockingFilter(currFrame, currPps);
        if (currSps.SaoEnabled)
            HevcLoopFilters.ApplySaoFilter(currFrame, currPps);

        // Store in DPB (keep bounded by max_dec_pic_buffering + slack)
        if (currFrame.IsReferenced)
        {
            _dpb.Add(currFrame);
            int maxDpb = Math.Max(4, currSps.MaxDecPicBufferingMinus1[Math.Min(currSps.MaxSubLayersMinus1, 6)] + 2);
            while (_dpb.Count > maxDpb)
            {
                int removeIdx = 0;
                for (int j = 0; j < _dpb.Count; j++)
                {
                    if (!_dpb[j].IsReferenced) { removeIdx = j; break; }
                }
                _dpb.RemoveAt(removeIdx);
            }
        }

        frame = currFrame;
        return true;
    }

    private int ComputePoc(HevcSliceHeader sh, HevcSps sps, int temporalId)
    {
        if (HevcCoreBitStream.IsIdrNal(sh.NalType) || HevcCoreBitStream.IsBlaNal(sh.NalType))
        {
            _prevPicOrderCntLsb = 0;
            _prevPicOrderCntMsb = 0;
            _hasPrevTid0Pic = true;
            return 0;
        }

        int maxLsb = sps.MaxPicOrderCntLsb;
        int lsb = sh.PicOrderCntLsb;
        int msb;
        if (!_hasPrevTid0Pic)
        {
            msb = 0;
        }
        else if ((lsb < _prevPicOrderCntLsb) && ((_prevPicOrderCntLsb - lsb) >= (maxLsb >> 1)))
        {
            msb = _prevPicOrderCntMsb + maxLsb;
        }
        else if ((lsb > _prevPicOrderCntLsb) && ((lsb - _prevPicOrderCntLsb) > (maxLsb >> 1)))
        {
            msb = _prevPicOrderCntMsb - maxLsb;
        }
        else
        {
            msb = _prevPicOrderCntMsb;
        }

        if (temporalId == 0 && !HevcCoreBitStream.IsRaslNal(sh.NalType) &&
            !HevcCoreBitStream.IsRadlNal(sh.NalType) &&
            !HevcCoreBitStream.IsSubLayerNonReference(sh.NalType))
        {
            _prevPicOrderCntLsb = lsb;
            _prevPicOrderCntMsb = msb;
            _hasPrevTid0Pic = true;
        }

        return msb + lsb;
    }

    private void MarkReferencePicturesAndBuildLists(HevcFrameBuffer curr, HevcSliceHeader sh, HevcSps sps)
    {
        if (sh.SliceType == HevcSliceType.I)
        {
            curr.NumRefL0 = 0;
            curr.NumRefL1 = 0;
            return;
        }

        List<HevcFrameBuffer> stCurrBefore = [];
        List<HevcFrameBuffer> stCurrAfter = [];
        List<HevcFrameBuffer> ltCurr = [];

        foreach (HevcFrameBuffer d in _dpb)
        {
            d.IsReferenced = false;
            d.IsLongTerm = false;
        }

        HevcShortTermRps? rps = sh.ShortTermRps;
        if (rps is not null)
        {
            for (int i = 0; i < rps.NumNegativePics; i++)
            {
                int targetPoc = curr.Poc + rps.DeltaPocS0[i];
                HevcFrameBuffer? refPic = FindPicByPoc(targetPoc);
                if (refPic is not null)
                {
                    refPic.IsReferenced = true;
                    if (rps.UsedByCurrPicS0[i])
                        stCurrBefore.Add(refPic);
                }
            }
            for (int i = 0; i < rps.NumPositivePics; i++)
            {
                int targetPoc = curr.Poc + rps.DeltaPocS1[i];
                HevcFrameBuffer? refPic = FindPicByPoc(targetPoc);
                if (refPic is not null)
                {
                    refPic.IsReferenced = true;
                    if (rps.UsedByCurrPicS1[i])
                        stCurrAfter.Add(refPic);
                }
            }
        }

        int totalLt = Math.Min(16, sh.NumLongTermSps + sh.NumLongTermPics);
        int maxLsb = sps.MaxPicOrderCntLsb;
        for (int i = 0; i < totalLt; i++)
        {
            int pocLt = sh.PocLsbLt[i];
            if (sh.DeltaPocMsbPresent[i])
            {
                int prevMsb = (curr.Poc / maxLsb) * maxLsb;
                pocLt = prevMsb - (sh.DeltaPocMsbCycleLt[i] * maxLsb) + sh.PocLsbLt[i];
            }
            HevcFrameBuffer? refPic = FindPicByPoc(pocLt, !sh.DeltaPocMsbPresent[i], maxLsb);
            if (refPic is not null)
            {
                refPic.IsReferenced = true;
                refPic.IsLongTerm = true;
                if (sh.UsedByCurrPicLt[i])
                    ltCurr.Add(refPic);
            }
        }

        // Build temporary RefPicListTemp0 (§8.3.4)
        List<HevcFrameBuffer> temp0 = [];
        int numTotalCurr = Math.Max(1, stCurrBefore.Count + stCurrAfter.Count + ltCurr.Count);
        while (temp0.Count < sh.NumRefIdxL0Active && (stCurrBefore.Count + stCurrAfter.Count + ltCurr.Count) > 0)
        {
            temp0.AddRange(stCurrBefore);
            temp0.AddRange(stCurrAfter);
            temp0.AddRange(ltCurr);
        }

        // Fallback if a reference frame is missing (prevents crashes on truncated streams)
        if (temp0.Count == 0 && _dpb.Count > 0)
            temp0.Add(_dpb[^1]);

        curr.NumRefL0 = Math.Min(sh.NumRefIdxL0Active, temp0.Count);
        for (int i = 0; i < curr.NumRefL0; i++)
        {
            int idx = sh.RefPicListModificationFlagL0 ? Math.Clamp(sh.ListEntryL0[i], 0, temp0.Count - 1) : i;
            curr.RefPicList0[i] = temp0[idx];
        }

        if (sh.SliceType == HevcSliceType.B)
        {
            List<HevcFrameBuffer> temp1 = [];
            while (temp1.Count < sh.NumRefIdxL1Active && (stCurrBefore.Count + stCurrAfter.Count + ltCurr.Count) > 0)
            {
                temp1.AddRange(stCurrAfter);
                temp1.AddRange(stCurrBefore);
                temp1.AddRange(ltCurr);
            }
            if (temp1.Count == 0 && _dpb.Count > 0)
                temp1.Add(_dpb[^1]);

            curr.NumRefL1 = Math.Min(sh.NumRefIdxL1Active, temp1.Count);
            for (int i = 0; i < curr.NumRefL1; i++)
            {
                int idx = sh.RefPicListModificationFlagL1 ? Math.Clamp(sh.ListEntryL1[i], 0, temp1.Count - 1) : i;
                curr.RefPicList1[i] = temp1[idx];
            }
        }
        else
        {
            curr.NumRefL1 = 0;
        }
        _ = numTotalCurr;
    }

    private HevcFrameBuffer? FindPicByPoc(int poc, bool matchLsbOnly = false, int maxLsb = 0)
    {
        for (int i = _dpb.Count - 1; i >= 0; i--)
        {
            if (matchLsbOnly)
            {
                if (((_dpb[i].Poc % maxLsb) + maxLsb) % maxLsb == ((poc % maxLsb) + maxLsb) % maxLsb)
                    return _dpb[i];
            }
            else if (_dpb[i].Poc == poc)
            {
                return _dpb[i];
            }
        }
        return null;
    }

    private static void DecodeSliceSegment(
        HevcFrameBuffer fb,
        HevcSps sps,
        HevcPps pps,
        HevcSliceHeader sh,
        byte[] rbsp,
        ref HevcCabacDecoder? cabac,
        ref HevcCtuDecoder? ctuDecoder)
    {
        int startRs = sh.SliceSegmentAddress;
        int startTs = pps.CtbAddrRsToTs[Math.Clamp(startRs, 0, sps.PicSizeInCtbsY - 1)];
        int dataStart = Math.Clamp(sh.RbspPayloadByteOffset, 0, rbsp.Length);

        // Compute substream byte boundaries from entry_point_offsets (for tiles / WPP)
        int numSubs = sh.EntryPointOffsets.Length + 1;
        int[] subStarts = new int[numSubs];
        int[] subEnds = new int[numSubs];
        subStarts[0] = dataStart;
        for (int i = 0; i < sh.EntryPointOffsets.Length; i++)
        {
            int next = Math.Min(rbsp.Length, subStarts[i] + sh.EntryPointOffsets[i]);
            subEnds[i] = next;
            subStarts[i + 1] = next;
        }
        subEnds[^1] = rbsp.Length;

        if (!sh.DependentSliceSegment || cabac is null || ctuDecoder is null)
        {
            cabac = new HevcCabacDecoder(rbsp, subStarts[0], subEnds[0]);
            cabac.InitContexts(sh.InitType, sh.SliceQpY);
            ctuDecoder = new HevcCtuDecoder(fb, sps, pps, sh, cabac, startRs);
        }
        else
        {
            cabac.Reset(rbsp, subStarts[0], subEnds[0]);
        }

        int totalCtbs = sps.PicSizeInCtbsY;
        int picW = sps.PicWidthInCtbsY;
        int subIdx = 0;
        int prevTileId = pps.TileId[startTs];

        for (int ts = startTs; ts < totalCtbs; ts++)
        {
            int rs = pps.CtbAddrTsToRs[ts];
            int ctbX = rs % picW;
            int ctbY = rs / picW;
            int tileId = pps.TileId[ts];

            if (ts > startTs)
            {
                bool newTile = pps.TilesEnabled && tileId != prevTileId;
                bool newWppRow = pps.EntropyCodingSyncEnabled && ctbX == 0;

                if (newTile)
                {
                    if (subIdx + 1 < numSubs)
                    {
                        subIdx++;
                        cabac.Reset(subStarts[subIdx], subEnds[subIdx]);
                    }
                    cabac.InitContexts(sh.InitType, sh.SliceQpY);
                    ctuDecoder.ResetQpForSliceOrTile();
                }
                else if (newWppRow)
                {
                    if (subIdx + 1 < numSubs)
                    {
                        subIdx++;
                        cabac.Reset(subStarts[subIdx], subEnds[subIdx]);
                    }
                    if (picW > 1)
                        cabac.LoadWppState();
                    else
                        cabac.InitContexts(sh.InitType, sh.SliceQpY);
                    ctuDecoder.ResetQpForSliceOrTile();
                }
                prevTileId = tileId;
            }

            ctuDecoder.DecodeCtu(ctbX, ctbY);

            // Save WPP context after decoding the second CTB in a row
            if (pps.EntropyCodingSyncEnabled && ctbX == 1)
                cabac.SaveWppState();

            int endOfSlice = cabac.DecodeTerminate();
            if (endOfSlice != 0)
            {
                break;
            }
        }
    }

    public void Dispose() => _dpb.Clear();
}
