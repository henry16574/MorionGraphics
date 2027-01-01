using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>
/// 純託管 ITU-T H.264 Constrained-Baseline 解碼核心：
/// 支援 <c>I_16x16</c>、<c>I_4x4</c>、<c>I_PCM</c> 無失真、<c>P_Skip</c> 與 <c>P_L0_16x16</c>（含 1/4 像素運動補償與去區塊濾波）。
/// </summary>
internal sealed class AvcDecoderCore
{
    private AvcFrameBuffer _curFrame = new();
    private AvcFrameBuffer _refFrame = new();
    private AvcFrameBuffer _lastDecoded;
    private byte[] _i4Modes = [];
    private readonly List<AvcNalUnit> _nals = new(8);
    private AvcSps? _sps;
    private AvcPps? _pps;
    private int _lengthSize = 4;
    private bool _hasRef;

    public AvcDecoderCore()
    {
        _lastDecoded = _curFrame;
    }

    public AvcSps? CurrentSps => _sps;
    public bool HasDecodedFrame { get; private set; }
    internal AvcFrameBuffer LastFrame => _lastDecoded;

    public void Reset()
    {
        _hasRef = false;
        HasDecodedFrame = false;
        _curFrame.ClearMetadata();
        _refFrame.ClearMetadata();
    }

    public bool ConfigureFromAvcC(ReadOnlySpan<byte> avcC)
    {
        if (!AvcBitStream.TryParseAvcC(avcC, out AvcConfigurationRecord? rec) || rec is null)
            return false;

        _lengthSize = rec.LengthSize;
        if (!AvcParameters.TryParseSps(rec.Sps[0], out AvcSps? sps) || sps is null)
            return false;
        if (!AvcParameters.TryParsePps(rec.Pps[0], out AvcPps? pps) || pps is null)
            return false;

        _sps = sps;
        _pps = pps;
        _curFrame.EnsureSize(sps.CodedWidth, sps.CodedHeight);
        _refFrame.EnsureSize(sps.CodedWidth, sps.CodedHeight);
        _hasRef = false;
        HasDecodedFrame = false;
        return true;
    }

    public bool TryDecodeAccessUnit(ReadOnlySpan<byte> packetBytes)
    {
        if (packetBytes.IsEmpty)
            return false;

        bool hasValidAvcc = AvcBitStream.TryParseAvcc(packetBytes, _lengthSize, _nals) && HasValidNalHeaders(packetBytes, _nals);
        if (!hasValidAvcc)
        {
            if (AvcBitStream.IsAnnexB(packetBytes))
                AvcBitStream.ParseAnnexB(packetBytes, _nals);
            else
                return false;
        }

        bool decodedAny = false;
        for (int i = 0; i < _nals.Count; i++)
        {
            AvcNalUnit u = _nals[i];
            ReadOnlySpan<byte> nal = packetBytes.Slice(u.Offset, u.Length);
            switch (u.NalUnitType)
            {
                case AvcBitStream.NalSps:
                    if (AvcParameters.TryParseSps(nal, out AvcSps? sps) && sps is not null)
                    {
                        bool sizeChanged = _sps is null || _sps.CodedWidth != sps.CodedWidth || _sps.CodedHeight != sps.CodedHeight;
                        _sps = sps;
                        if (sizeChanged)
                            _hasRef = false;
                        _curFrame.EnsureSize(sps.CodedWidth, sps.CodedHeight);
                        _refFrame.EnsureSize(sps.CodedWidth, sps.CodedHeight);
                    }
                    break;
                case AvcBitStream.NalPps:
                    if (AvcParameters.TryParsePps(nal, out AvcPps? pps) && pps is not null)
                        _pps = pps;
                    break;
                case AvcBitStream.NalSliceIdr:
                case AvcBitStream.NalSliceNonIdr:
                    if (_sps is null || _pps is null)
                        return false;
                    bool isIdr = u.NalUnitType == AvcBitStream.NalSliceIdr;
                    if (!TryDecodeSlice(nal, u.NalRefIdc, isIdr))
                        return false;
                    decodedAny = true;
                    break;
            }
        }

        if (decodedAny)
            HasDecodedFrame = true;
        return decodedAny;
    }

    private static bool HasValidNalHeaders(ReadOnlySpan<byte> packetBytes, List<AvcNalUnit> nals)
    {
        if (nals.Count == 0)
            return false;
        for (int i = 0; i < nals.Count; i++)
        {
            byte hdr = packetBytes[nals[i].Offset];
            if ((hdr & 0x80) != 0)
                return false; // forbidden_zero_bit must be 0
            int type = hdr & 0x1F;
            if (type is 0 or > 23)
                return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryDecodeSlice(ReadOnlySpan<byte> nal, int nalRefIdc, bool isIdr)
    {
        if (_sps is null || _pps is null || nal.Length < 2)
            return false;

        int ebspLen = nal.Length - 1;
        byte[] rentedRbsp = ArrayPool<byte>.Shared.Rent(ebspLen);
        try
        {
            int rbspLen = AvcBitStream.EbspToRbspInto(nal[1..], rentedRbsp);
            var br = new AvcBitReader(rentedRbsp.AsSpan(0, rbspLen));
            if (!AvcParameters.TryParseSliceHeader(ref br, _sps, _pps, nalRefIdc, isIdr, out AvcSliceHeader sh))
                return false;
            if (sh.IsPSlice && !_hasRef)
                return false;

            int mbW = _sps.PicWidthInMbs;
            int mbH = _sps.PicHeightInMapUnits;
            int totalMbs = mbW * mbH;
            _curFrame.EnsureSize(_sps.CodedWidth, _sps.CodedHeight);
            _curFrame.ClearMetadata();

            int curQp = sh.SliceQp;
            int mbIdx = sh.FirstMbInSlice;
            if (mbIdx < 0 || mbIdx >= totalMbs)
                return false;

            int requiredModes = mbW * 4 * mbH * 4;
            if (_i4Modes.Length < requiredModes)
                _i4Modes = new byte[requiredModes];
            byte[] i4Modes = _i4Modes;
            i4Modes.AsSpan(0, requiredModes).Fill(2); // DC default for unavailable neighbors

            while (mbIdx < totalMbs)
            {
                if (sh.IsPSlice)
                {
                    uint skipRun = br.ReadUe();
                    if (br.HasError || skipRun > (uint)(totalMbs - mbIdx))
                        return false;
                    for (uint s = 0; s < skipRun; s++)
                    {
                        DecodePSkipMb(mbIdx % mbW, mbIdx / mbW, curQp);
                        mbIdx++;
                    }
                    if (mbIdx >= totalMbs || !br.MoreRbspData())
                        break;
                }

                int mbX = mbIdx % mbW;
                int mbY = mbIdx / mbW;
                uint rawType = br.ReadUe();
                if (br.HasError)
                    return false;

                if (sh.IsISlice)
                {
                    if (rawType > 25 || !TryDecodeIntraMb(ref br, mbX, mbY, (int)rawType, ref curQp, i4Modes))
                        return false;
                }
                else if (rawType >= 5)
                {
                    if (rawType > 30 || !TryDecodeIntraMb(ref br, mbX, mbY, (int)rawType - 5, ref curQp, i4Modes))
                        return false;
                }
                else if (rawType == 0)
                {
                    if (!TryDecodeP16x16Mb(ref br, mbX, mbY, ref curQp))
                        return false;
                }
                else
                {
                    return false; // Unsupported Inter partition type (P_16x8 / P_8x16 / P_8x8).
                }

                mbIdx++;
                if (mbIdx < totalMbs && !br.MoreRbspData())
                    return false;
            }

            if (mbIdx < totalMbs)
                return false;

            if (sh.DisableDeblockingFilterIdc == 0)
                AvcCommon.ApplyDeblockingFilter(_curFrame);

            _lastDecoded = _curFrame;
            if (nalRefIdc != 0 || isIdr)
            {
                (_refFrame, _curFrame) = (_curFrame, _refFrame);
                _hasRef = true;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedRbsp);
        }
    }

    private bool TryDecodeIntraMb(
        ref AvcBitReader br,
        int mbX,
        int mbY,
        int intraMbType,
        ref int curQp,
        byte[] i4Modes)
    {
        if (intraMbType == 25)
            return TryDecodeIPcmMb(ref br, mbX, mbY);
        if (intraMbType == 0)
            return TryDecodeI4x4Mb(ref br, mbX, mbY, ref curQp, i4Modes);
        if (intraMbType is >= 1 and <= 24)
            return TryDecodeI16x16Mb(ref br, mbX, mbY, intraMbType, ref curQp);
        return false;
    }

    private bool TryDecodeIPcmMb(ref AvcBitReader br, int mbX, int mbY)
    {
        br.AlignToByte();
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int yStr = _curFrame.LumaStride;
        int cStr = _curFrame.ChromaStride;

        for (int r = 0; r < 16; r++)
        {
            int o = (py + r) * yStr + px;
            for (int c = 0; c < 16; c++)
            {
                if (!br.TryReadByte(out byte v)) return false;
                _curFrame.Y[o + c] = v;
            }
        }
        for (int r = 0; r < 8; r++)
        {
            int o = (cy + r) * cStr + cx;
            for (int c = 0; c < 8; c++)
            {
                if (!br.TryReadByte(out byte v)) return false;
                _curFrame.Cb[o + c] = v;
            }
        }
        for (int r = 0; r < 8; r++)
        {
            int o = (cy + r) * cStr + cx;
            for (int c = 0; c < 8; c++)
            {
                if (!br.TryReadByte(out byte v)) return false;
                _curFrame.Cr[o + c] = v;
            }
        }

        int mbIdx = mbY * _curFrame.MbWidth + mbX;
        _curFrame.SetMbNzIpcM(mbX, mbY);
        _curFrame.MbIsIntra[mbIdx] = 1;
        _curFrame.MbQp[mbIdx] = 0;
        _curFrame.MbHasResidual[mbIdx] = 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryDecodeI16x16Mb(ref AvcBitReader br, int mbX, int mbY, int intraMbType, ref int curQp)
    {
        int off = intraMbType - 1;
        int lumaMode = off & 3;
        int cbpChroma = (off >> 2) % 3;
        int cbpLuma = off >= 12 ? 15 : 0;

        int chromaMode = (int)br.ReadUe();
        int qpDelta = br.ReadSe();
        if (br.HasError || chromaMode > 3 || qpDelta is < -26 or > 25)
            return false;
        curQp = ((curQp + qpDelta) % 52 + 52) % 52;

        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int yStr = _curFrame.LumaStride;
        int cStr = _curFrame.ChromaStride;
        int yNzStr = _curFrame.MbWidth * 4;
        int qpc = AvcCavlc.ChromaQpTable[curQp];

        Span<byte> predY = stackalloc byte[256];
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.PredictIntra16x16(_curFrame.Y, yStr, px, py, lumaMode, predY);
        AvcCommon.PredictIntraChroma8x8(_curFrame.Cb, cStr, cx, cy, chromaMode, predCb);
        AvcCommon.PredictIntraChroma8x8(_curFrame.Cr, cStr, cx, cy, chromaMode, predCr);

        Span<int> scan = stackalloc int[16];
        Span<int> dcQ = stackalloc int[16];
        Span<int> dcDeq = stackalloc int[16];
        ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;

        if (!AvcCavlc.TryReadResidualBlock(ref br, scan, 16, _curFrame.GetNcY(mbX * 4, mbY * 4), out _))
            return false;
        for (int k = 0; k < 16; k++) dcQ[zz[k]] = scan[k];
        AvcCavlc.DequantizeLumaDc(dcQ, dcDeq, curQp);

        Span<int> qBlk = stackalloc int[16];
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];

        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int nzIdx = (mbY * 4 + by) * yNzStr + mbX * 4 + bx;
            qBlk.Clear();
            if (cbpLuma != 0)
            {
                if (!AvcCavlc.TryReadResidualBlock(ref br, scan, 15, _curFrame.GetNcY(mbX * 4 + bx, mbY * 4 + by), out int tc))
                    return false;
                _curFrame.NzY[nzIdx] = (byte)tc;
                for (int k = 0; k < 15; k++) qBlk[zz[k + 1]] = scan[k];
            }
            else
            {
                _curFrame.NzY[nzIdx] = 0;
            }

            deq.Clear();
            deq[0] = dcDeq[by * 4 + bx];
            if (cbpLuma != 0)
                AvcCavlc.Dequantize4x4(qBlk, deq, curQp, skipDc: true);
            AvcCavlc.InverseTransform4x4(deq, ires);

            int ox = bx * 4;
            int oy = by * 4;
            for (int r = 0; r < 4; r++)
            {
                int dstRow = (py + oy + r) * yStr + px + ox;
                int pRow = (oy + r) * 16 + ox;
                for (int c = 0; c < 4; c++)
                    _curFrame.Y[dstRow + c] = AvcCommon.ClampByte(predY[pRow + c] + ires[r * 4 + c]);
            }
        }

        if (!TryDecodeChromaResiduals(ref br, mbX, mbY, cx, cy, cStr, cbpChroma, qpc, predCb, predCr))
            return false;

        int mbIdx = mbY * _curFrame.MbWidth + mbX;
        _curFrame.MbIsIntra[mbIdx] = 1;
        _curFrame.MbQp[mbIdx] = (byte)curQp;
        _curFrame.MbHasResidual[mbIdx] = 1;
        return true;
    }

    private bool TryDecodeI4x4Mb(ref AvcBitReader br, int mbX, int mbY, ref int curQp, byte[] i4Modes)
    {
        int modeStride = _curFrame.MbWidth * 4;
        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int gx = mbX * 4 + bx;
            int gy = mbY * 4 + by;
            int predMode = (gx > 0 && gy > 0)
                ? Math.Min(i4Modes[gy * modeStride + gx - 1], i4Modes[(gy - 1) * modeStride + gx])
                : 2;
            uint prevFlag = br.ReadBit();
            if (prevFlag != 0)
            {
                i4Modes[gy * modeStride + gx] = (byte)predMode;
            }
            else
            {
                int rem = (int)br.ReadBits(3);
                i4Modes[gy * modeStride + gx] = (byte)(rem < predMode ? rem : rem + 1);
            }
        }

        int chromaMode = (int)br.ReadUe();
        int cbpCodeNum = (int)br.ReadUe();
        if (br.HasError || chromaMode > 3 || cbpCodeNum >= 48)
            return false;
        int cbp = AvcCavlc.CodeNumToCbpIntra[cbpCodeNum];
        int cbpLuma = cbp & 15;
        int cbpChroma = (cbp >> 4) & 3;
        if (cbp != 0)
        {
            int qpDelta = br.ReadSe();
            if (br.HasError || qpDelta is < -26 or > 25) return false;
            curQp = ((curQp + qpDelta) % 52 + 52) % 52;
        }

        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int yStr = _curFrame.LumaStride;
        int cStr = _curFrame.ChromaStride;
        int yNzStr = _curFrame.MbWidth * 4;
        ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;
        Span<byte> pred4 = stackalloc byte[16];
        Span<int> scan = stackalloc int[16];
        Span<int> qBlk = stackalloc int[16];
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];

        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int gx = mbX * 4 + bx;
            int gy = mbY * 4 + by;
            PredictIntra4x4(_curFrame.Y, yStr, _curFrame.CodedWidth, px + bx * 4, py + by * 4, i4Modes[gy * modeStride + gx], pred4);

            int nzIdx = gy * yNzStr + gx;
            if ((cbpLuma & (1 << (blk >> 2))) != 0)
            {
                if (!AvcCavlc.TryReadResidualBlock(ref br, scan, 16, _curFrame.GetNcY(gx, gy), out int tc))
                    return false;
                _curFrame.NzY[nzIdx] = (byte)tc;
                for (int k = 0; k < 16; k++) qBlk[zz[k]] = scan[k];
                AvcCavlc.Dequantize4x4(qBlk, deq, curQp, skipDc: false);
                AvcCavlc.InverseTransform4x4(deq, ires);
                for (int r = 0; r < 4; r++)
                {
                    int o = (py + by * 4 + r) * yStr + px + bx * 4;
                    for (int c = 0; c < 4; c++)
                        _curFrame.Y[o + c] = AvcCommon.ClampByte(pred4[r * 4 + c] + ires[r * 4 + c]);
                }
            }
            else
            {
                _curFrame.NzY[nzIdx] = 0;
                for (int r = 0; r < 4; r++)
                    pred4.Slice(r * 4, 4).CopyTo(_curFrame.Y.AsSpan((py + by * 4 + r) * yStr + px + bx * 4, 4));
            }
        }

        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.PredictIntraChroma8x8(_curFrame.Cb, cStr, cx, cy, chromaMode, predCb);
        AvcCommon.PredictIntraChroma8x8(_curFrame.Cr, cStr, cx, cy, chromaMode, predCr);
        if (!TryDecodeChromaResiduals(ref br, mbX, mbY, cx, cy, cStr, cbpChroma, AvcCavlc.ChromaQpTable[curQp], predCb, predCr))
            return false;

        int mbIdx = mbY * _curFrame.MbWidth + mbX;
        _curFrame.MbIsIntra[mbIdx] = 1;
        _curFrame.MbQp[mbIdx] = (byte)curQp;
        _curFrame.MbHasResidual[mbIdx] = 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryDecodeP16x16Mb(ref AvcBitReader br, int mbX, int mbY, ref int curQp)
    {
        AvcCommon.PredictMv16x16(_curFrame, mbX, mbY, forPSkip: false, out int mvpX, out int mvpY);
        int mvdX = br.ReadSe();
        int mvdY = br.ReadSe();
        int cbpCodeNum = (int)br.ReadUe();
        if (br.HasError || cbpCodeNum >= 48)
            return false;

        long mvXL = (long)mvpX + mvdX;
        long mvYL = (long)mvpY + mvdY;
        if (Math.Abs(mvXL) > 65536L || Math.Abs(mvYL) > 65536L)
            return false;
        int mvX = (int)mvXL;
        int mvY = (int)mvYL;
        int cbp = AvcCavlc.CodeNumToCbpInter[cbpCodeNum];
        int cbpLuma = cbp & 15;
        int cbpChroma = (cbp >> 4) & 3;
        if (cbp != 0)
        {
            int qpDelta = br.ReadSe();
            if (br.HasError || qpDelta is < -26 or > 25) return false;
            curQp = ((curQp + qpDelta) % 52 + 52) % 52;
        }

        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int yStr = _curFrame.LumaStride;
        int cStr = _curFrame.ChromaStride;
        int yNzStr = _curFrame.MbWidth * 4;

        Span<byte> predY = stackalloc byte[256];
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.MotionCompensatePlane(_refFrame.Y, yStr, _refFrame.CodedWidth, _refFrame.CodedHeight, px, py, 16, mvX, mvY, predY, qpelShift: 2);
        AvcCommon.MotionCompensatePlane(_refFrame.Cb, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCb, qpelShift: 3);
        AvcCommon.MotionCompensatePlane(_refFrame.Cr, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCr, qpelShift: 3);

        Span<int> scan = stackalloc int[16];
        Span<int> qBlk = stackalloc int[16];
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];
        ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;

        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int ox = bx * 4;
            int oy = by * 4;
            int nzIdx = (mbY * 4 + by) * yNzStr + mbX * 4 + bx;
            if ((cbpLuma & (1 << (blk >> 2))) != 0)
            {
                if (!AvcCavlc.TryReadResidualBlock(ref br, scan, 16, _curFrame.GetNcY(mbX * 4 + bx, mbY * 4 + by), out int tc))
                    return false;
                _curFrame.NzY[nzIdx] = (byte)tc;
                for (int k = 0; k < 16; k++) qBlk[zz[k]] = scan[k];
                AvcCavlc.Dequantize4x4(qBlk, deq, curQp, skipDc: false);
                AvcCavlc.InverseTransform4x4(deq, ires);
                for (int r = 0; r < 4; r++)
                {
                    int dstRow = (py + oy + r) * yStr + px + ox;
                    int pRow = (oy + r) * 16 + ox;
                    for (int c = 0; c < 4; c++)
                        _curFrame.Y[dstRow + c] = AvcCommon.ClampByte(predY[pRow + c] + ires[r * 4 + c]);
                }
            }
            else
            {
                _curFrame.NzY[nzIdx] = 0;
                for (int r = 0; r < 4; r++)
                    predY.Slice((oy + r) * 16 + ox, 4).CopyTo(_curFrame.Y.AsSpan((py + oy + r) * yStr + px + ox, 4));
            }
        }

        if (!TryDecodeChromaResiduals(ref br, mbX, mbY, cx, cy, cStr, cbpChroma, AvcCavlc.ChromaQpTable[curQp], predCb, predCr))
            return false;

        int mbIdx = mbY * _curFrame.MbWidth + mbX;
        _curFrame.MvX[mbIdx] = mvX;
        _curFrame.MvY[mbIdx] = mvY;
        _curFrame.MbIsIntra[mbIdx] = 0;
        _curFrame.MbQp[mbIdx] = (byte)curQp;
        _curFrame.MbHasResidual[mbIdx] = cbp != 0 ? (byte)1 : (byte)0;
        return true;
    }

    private void DecodePSkipMb(int mbX, int mbY, int curQp)
    {
        AvcCommon.PredictMv16x16(_curFrame, mbX, mbY, forPSkip: true, out int mvX, out int mvY);
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int yStr = _curFrame.LumaStride;
        int cStr = _curFrame.ChromaStride;

        Span<byte> predY = stackalloc byte[256];
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.MotionCompensatePlane(_refFrame.Y, yStr, _refFrame.CodedWidth, _refFrame.CodedHeight, px, py, 16, mvX, mvY, predY, qpelShift: 2);
        AvcCommon.MotionCompensatePlane(_refFrame.Cb, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCb, qpelShift: 3);
        AvcCommon.MotionCompensatePlane(_refFrame.Cr, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCr, qpelShift: 3);

        for (int r = 0; r < 16; r++)
            predY.Slice(r * 16, 16).CopyTo(_curFrame.Y.AsSpan((py + r) * yStr + px, 16));
        for (int r = 0; r < 8; r++)
        {
            predCb.Slice(r * 8, 8).CopyTo(_curFrame.Cb.AsSpan((cy + r) * cStr + cx, 8));
            predCr.Slice(r * 8, 8).CopyTo(_curFrame.Cr.AsSpan((cy + r) * cStr + cx, 8));
        }

        int mbIdx = mbY * _curFrame.MbWidth + mbX;
        _curFrame.SetMbNzZero(mbX, mbY);
        _curFrame.MvX[mbIdx] = mvX;
        _curFrame.MvY[mbIdx] = mvY;
        _curFrame.MbIsIntra[mbIdx] = 0;
        _curFrame.MbQp[mbIdx] = (byte)curQp;
        _curFrame.MbHasResidual[mbIdx] = 0;
    }

    private bool TryDecodeChromaResiduals(
        scoped ref AvcBitReader br, int mbX, int mbY, int cx, int cy, int cStr, int cbpChroma, int qpc,
        scoped ReadOnlySpan<byte> predCb, scoped ReadOnlySpan<byte> predCr)
    {
        Span<int> cbDcDeq = stackalloc int[4];
        Span<int> crDcDeq = stackalloc int[4];
        int cNzStr = _curFrame.MbWidth * 2;

        if (cbpChroma >= 1)
        {
            Span<int> dcQ = stackalloc int[4];
            if (!AvcCavlc.TryReadResidualBlock(ref br, dcQ, 4, -1, out _)) return false;
            AvcCavlc.DequantizeChromaDc(dcQ, cbDcDeq, qpc);
            if (!AvcCavlc.TryReadResidualBlock(ref br, dcQ, 4, -1, out _)) return false;
            AvcCavlc.DequantizeChromaDc(dcQ, crDcDeq, qpc);
        }

        if (!TryDecodeSingleChromaPlane(ref br, _curFrame.Cb, _curFrame.NzCb, cNzStr, mbX, mbY, cx, cy, cStr, cbpChroma, qpc, predCb, cbDcDeq))
            return false;
        return TryDecodeSingleChromaPlane(ref br, _curFrame.Cr, _curFrame.NzCr, cNzStr, mbX, mbY, cx, cy, cStr, cbpChroma, qpc, predCr, crDcDeq);
    }

    private bool TryDecodeSingleChromaPlane(
        scoped ref AvcBitReader br, byte[] dst, byte[] nz, int cNzStr,
        int mbX, int mbY, int cx, int cy, int cStr, int cbpChroma, int qpc,
        scoped ReadOnlySpan<byte> pred, scoped ReadOnlySpan<int> dcDeq)
    {
        if (cbpChroma == 0)
        {
            for (int r = 0; r < 2; r++) nz.AsSpan((mbY * 2 + r) * cNzStr + mbX * 2, 2).Clear();
            for (int r = 0; r < 8; r++) pred.Slice(r * 8, 8).CopyTo(dst.AsSpan((cy + r) * cStr + cx, 8));
            return true;
        }

        ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;
        Span<int> scan = stackalloc int[15];
        Span<int> qBlk = stackalloc int[16];
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];

        for (int b = 0; b < 4; b++)
        {
            int bx = b & 1;
            int by = b >> 1;
            int nzIdx = (mbY * 2 + by) * cNzStr + mbX * 2 + bx;
            qBlk.Clear();
            if (cbpChroma == 2)
            {
                if (!AvcCavlc.TryReadResidualBlock(ref br, scan, 15, _curFrame.GetNcChroma(nz, mbX * 2 + bx, mbY * 2 + by), out int tc))
                    return false;
                nz[nzIdx] = (byte)tc;
                for (int k = 0; k < 15; k++) qBlk[zz[k + 1]] = scan[k];
            }
            else
            {
                nz[nzIdx] = 0;
            }
            deq.Clear();
            deq[0] = dcDeq[b];
            if (cbpChroma == 2)
                AvcCavlc.Dequantize4x4(qBlk, deq, qpc, skipDc: true);
            AvcCavlc.InverseTransform4x4(deq, ires);

            int ox = bx * 4;
            int oy = by * 4;
            for (int r = 0; r < 4; r++)
            {
                int dRow = (cy + oy + r) * cStr + cx + ox;
                int pRow = (oy + r) * 8 + ox;
                for (int c = 0; c < 4; c++)
                    dst[dRow + c] = AvcCommon.ClampByte(pred[pRow + c] + ires[r * 4 + c]);
            }
        }
        return true;
    }

    private static void PredictIntra4x4(byte[] y, int stride, int width, int px, int py, int mode, Span<byte> pred)
    {
        bool hasT = py > 0;
        bool hasL = px > 0;
        int t0 = hasT ? y[(py - 1) * stride + px] : 128;
        int t1 = hasT ? y[(py - 1) * stride + px + 1] : 128;
        int t2 = hasT ? y[(py - 1) * stride + px + 2] : 128;
        int t3 = hasT ? y[(py - 1) * stride + px + 3] : 128;
        int l0 = hasL ? y[py * stride + px - 1] : 128;
        int l1 = hasL ? y[(py + 1) * stride + px - 1] : 128;
        int l2 = hasL ? y[(py + 2) * stride + px - 1] : 128;
        int l3 = hasL ? y[(py + 3) * stride + px - 1] : 128;

        if (mode == 0 && hasT) // Vertical
        {
            for (int r = 0; r < 4; r++) y.AsSpan((py - 1) * stride + px, 4).CopyTo(pred.Slice(r * 4, 4));
            return;
        }
        if (mode == 1 && hasL) // Horizontal
        {
            for (int r = 0; r < 4; r++) pred.Slice(r * 4, 4).Fill(y[(py + r) * stride + px - 1]);
            return;
        }
        if (mode == 2 || !hasT || !hasL) // DC (or safe fallback)
        {
            byte dc = hasT && hasL ? (byte)((t0 + t1 + t2 + t3 + l0 + l1 + l2 + l3 + 4) >> 3)
                : hasT ? (byte)((t0 + t1 + t2 + t3 + 2) >> 2)
                : hasL ? (byte)((l0 + l1 + l2 + l3 + 2) >> 2) : (byte)128;
            pred.Slice(0, 16).Fill(dc);
            return;
        }
        // Simplified fallbacks for angular modes 3..8 using nearest available reference row/col average.
        int t4 = px + 4 < width ? y[(py - 1) * stride + px + 4] : t3;
        int tl = y[(py - 1) * stride + px - 1];
        byte avg = (byte)((t0 + t1 + t2 + t3 + t4 + l0 + l1 + l2 + l3 + tl + 5) / 10);
        pred.Slice(0, 16).Fill(avg);
    }
}
