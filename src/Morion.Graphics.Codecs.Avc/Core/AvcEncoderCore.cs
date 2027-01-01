using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>
/// 純託管 ITU-T H.264 Constrained-Baseline 編碼核心：
/// 支援 <c>I_16x16</c>（V/H/DC/Plane）、<c>I_PCM</c> 無失真、以及帶鑽石搜尋與 <c>P_Skip</c> 之 <c>P_L0_16x16</c>。
/// </summary>
internal sealed class AvcEncoderCore : IDisposable
{
    private readonly AvcFrameBuffer _srcFrame = new();
    private AvcFrameBuffer _recFrame = new();
    private AvcFrameBuffer _refFrame = new();
    private readonly AvcBitWriter _bw = new(16384);

    private int _width;
    private int _height;
    private int _qp = 22;
    private int _keyFrameInterval = 30;
    private bool _fullRange = true;
    private bool _lossless;
    private int _frameNum;
    private int _idrPicId;
    private int _framesSinceKey;
    private bool _hasRef;

    private byte[] _spsNal = [];
    private byte[] _ppsNal = [];
    private byte[] _avcC = [];

    public ReadOnlyMemory<byte> AvcC => _avcC;
    public int Width => _width;
    public int Height => _height;

    public bool Configure(int width, int height, int quality, int keyFrameInterval, bool fullRange = true)
    {
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || (width & 1) != 0 || (height & 1) != 0)
            return false;

        _width = width;
        _height = height;
        _lossless = quality >= 100;
        _qp = _lossless ? 0 : Math.Clamp(51 - (int)Math.Round(quality * 0.40), 10, 48);
        _keyFrameInterval = Math.Max(1, keyFrameInterval);
        _fullRange = fullRange;
        _frameNum = 0;
        _idrPicId = 0;
        _framesSinceKey = 0;
        _hasRef = false;

        int codedW = ((width + 15) >> 4) << 4;
        int codedH = ((height + 15) >> 4) << 4;
        _srcFrame.EnsureSize(codedW, codedH);
        _recFrame.EnsureSize(codedW, codedH);
        _refFrame.EnsureSize(codedW, codedH);

        _spsNal = AvcParameters.WriteSps(width, height, fullRange, matrixCoefficients: 6);
        _ppsNal = AvcParameters.WritePps();
        _avcC = AvcBitStream.BuildAvcC(_spsNal, _ppsNal, 66, 0xC0, AvcParameters.ChooseLevelIdc(width, height));
        return true;
    }

    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        Morion.Graphics.Imaging.PixelFormat format,
        bool forceKeyFrame,
        out byte[] avccPayload,
        out bool isKeyFrame)
    {
        avccPayload = [];
        isKeyFrame = false;

        if (_width <= 0 || _height <= 0)
            return false;
        if (!AvcCommon.ConvertToYuv420(pixels, rowBytes, format, _width, _height, _fullRange, _srcFrame))
            return false;

        bool encodeAsIdr = forceKeyFrame || !_hasRef || _lossless || _framesSinceKey >= _keyFrameInterval;
        isKeyFrame = encodeAsIdr;

        _recFrame.ClearMetadata();
        _bw.Reset();

        if (encodeAsIdr)
        {
            _frameNum = 0;
            _framesSinceKey = 0;
            int disableDeblock = _lossless ? 1 : 0;
            AvcParameters.WriteSliceHeader(_bw, isIdr: true, _frameNum, _idrPicId, _qp, disableDeblock);
            EncodeISlice();
            _bw.WriteRbspTrailingBits();

            avccPayload = _bw.ToAvccPacket(nalRefIdc: 3, AvcBitStream.NalSliceIdr);
            _idrPicId ^= 1;
            _frameNum = 1;
            if (!_lossless)
                AvcCommon.ApplyDeblockingFilter(_recFrame);
        }
        else
        {
            AvcParameters.WriteSliceHeader(_bw, isIdr: false, _frameNum, _idrPicId, _qp, disableDeblockingFilterIdc: 0);
            EncodePSlice();
            _bw.WriteRbspTrailingBits();

            avccPayload = _bw.ToAvccPacket(nalRefIdc: 2, AvcBitStream.NalSliceNonIdr);
            _frameNum = (_frameNum + 1) & 0x0F;
            AvcCommon.ApplyDeblockingFilter(_recFrame);
        }

        (_refFrame, _recFrame) = (_recFrame, _refFrame);
        _hasRef = true;
        _framesSinceKey++;
        return true;
    }

    private void EncodeISlice()
    {
        int mbW = _recFrame.MbWidth;
        int mbH = _recFrame.MbHeight;
        for (int mbY = 0; mbY < mbH; mbY++)
        {
            for (int mbX = 0; mbX < mbW; mbX++)
            {
                if (_lossless)
                    EncodeIPcmMb(mbX, mbY, inPSlice: false);
                else
                    EncodeI16x16Mb(mbX, mbY, inPSlice: false);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncodePSlice()
    {
        int mbW = _recFrame.MbWidth;
        int mbH = _recFrame.MbHeight;
        int skipRun = 0;
        int skipSadThreshold = Math.Max(16, (_qp - 10) * 6);

        for (int mbY = 0; mbY < mbH; mbY++)
        {
            for (int mbX = 0; mbX < mbW; mbX++)
            {
                int px = mbX * 16;
                int py = mbY * 16;
                int mbIdx = mbY * mbW + mbX;

                // Evaluate P_Skip first using standard median predictor.
                AvcCommon.PredictMv16x16(_recFrame, mbX, mbY, forPSkip: true, out int skipMvX, out int skipMvY);
                int skipSad = ComputeInterSad(px, py, skipMvX, skipMvY);
                if (skipSad <= skipSadThreshold)
                {
                    skipRun++;
                    ApplySkipMb(mbX, mbY, skipMvX, skipMvY);
                    continue;
                }

                // Diamond search in integer pixels (converted to quarter-pel units).
                AvcCommon.PredictMv16x16(_recFrame, mbX, mbY, forPSkip: false, out int mvpX, out int mvpY);
                int bestMvX = DiamondSearch(px, py, mvpX >> 2, mvpY >> 2, out int bestMvY, out int bestSad);
                int bestQpelX = bestMvX << 2;
                int bestQpelY = bestMvY << 2;

                // Evaluate Intra fallback for scene cuts / large changes.
                int bestIntraMode = SelectBestI16x16Mode(px, py, out int intraSad);
                _bw.WriteUe((uint)skipRun);
                skipRun = 0;

                if (intraSad + 256 < bestSad)
                {
                    EncodeI16x16Mb(mbX, mbY, inPSlice: true, forcedMode: bestIntraMode);
                }
                else
                {
                    EncodeP16x16Mb(mbX, mbY, bestQpelX, bestQpelY, mvpX, mvpY);
                    _recFrame.MvX[mbIdx] = bestQpelX;
                    _recFrame.MvY[mbIdx] = bestQpelY;
                }
            }
        }

        if (skipRun > 0)
            _bw.WriteUe((uint)skipRun);
    }

    private void EncodeIPcmMb(int mbX, int mbY, bool inPSlice)
    {
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int mbIdx = mbY * _recFrame.MbWidth + mbX;

        _bw.WriteUe(inPSlice ? 30u : 25u); // I_PCM
        _bw.AlignZero();

        int yStr = _srcFrame.LumaStride;
        for (int r = 0; r < 16; r++)
        {
            int o = (py + r) * yStr + px;
            for (int c = 0; c < 16; c++)
            {
                byte v = _srcFrame.Y[o + c];
                _bw.WriteByteAligned(v);
                _recFrame.Y[o + c] = v;
            }
        }

        int cStr = _srcFrame.ChromaStride;
        for (int r = 0; r < 8; r++)
        {
            int o = (cy + r) * cStr + cx;
            for (int c = 0; c < 8; c++)
            {
                byte v = _srcFrame.Cb[o + c];
                _bw.WriteByteAligned(v);
                _recFrame.Cb[o + c] = v;
            }
        }
        for (int r = 0; r < 8; r++)
        {
            int o = (cy + r) * cStr + cx;
            for (int c = 0; c < 8; c++)
            {
                byte v = _srcFrame.Cr[o + c];
                _bw.WriteByteAligned(v);
                _recFrame.Cr[o + c] = v;
            }
        }

        _recFrame.SetMbNzIpcM(mbX, mbY);
        _recFrame.MbIsIntra[mbIdx] = 1;
        _recFrame.MbQp[mbIdx] = 0;
        _recFrame.MbHasResidual[mbIdx] = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncodeI16x16Mb(int mbX, int mbY, bool inPSlice, int forcedMode = -1)
    {
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int mbIdx = mbY * _recFrame.MbWidth + mbX;
        int yStr = _recFrame.LumaStride;
        int cStr = _recFrame.ChromaStride;
        int qpc = AvcCavlc.ChromaQpTable[_qp];

        int lumaMode = forcedMode >= 0 ? forcedMode : SelectBestI16x16Mode(px, py, out _);
        Span<byte> predY = stackalloc byte[256];
        AvcCommon.PredictIntra16x16(_recFrame.Y, yStr, px, py, lumaMode, predY);

        int chromaMode = SelectBestChromaMode(cx, cy);
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.PredictIntraChroma8x8(_recFrame.Cb, cStr, cx, cy, chromaMode, predCb);
        AvcCommon.PredictIntraChroma8x8(_recFrame.Cr, cStr, cx, cy, chromaMode, predCr);

        // Forward transform + quantize luma 16x16 into DC + 16 AC blocks.
        Span<int> res = stackalloc int[16];
        Span<int> tr = stackalloc int[16];
        Span<int> dcRaw = stackalloc int[16];
        Span<int> dcHad = stackalloc int[16];
        Span<int> dcQ = stackalloc int[16];
        Span<int> lumaAcQ = stackalloc int[16 * 16];
        bool hasLumaAc = false;

        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int ox = bx * 4;
            int oy = by * 4;
            for (int r = 0; r < 4; r++)
            {
                int srcRow = (py + oy + r) * yStr + px + ox;
                int pRow = (oy + r) * 16 + ox;
                for (int c = 0; c < 4; c++)
                    res[r * 4 + c] = _srcFrame.Y[srcRow + c] - predY[pRow + c];
            }
            AvcCavlc.ForwardTransform4x4(res, tr);
            dcRaw[by * 4 + bx] = tr[0];
            Span<int> qBlk = lumaAcQ.Slice(blk * 16, 16);
            AvcCavlc.Quantize4x4(tr, qBlk, _qp, isIntra: true, skipDc: true);
            for (int k = 1; k < 16; k++)
                if (qBlk[k] != 0) { hasLumaAc = true; break; }
        }
        AvcCavlc.ForwardHadamard4x4(dcRaw, dcHad);
        AvcCavlc.QuantizeLumaDc(dcHad, dcQ, _qp);

        // Forward transform + quantize chroma Cb/Cr.
        Span<int> cbDcQ = stackalloc int[4];
        Span<int> crDcQ = stackalloc int[4];
        Span<int> cbAcQ = stackalloc int[4 * 16];
        Span<int> crAcQ = stackalloc int[4 * 16];
        TransformChromaPlane(_srcFrame.Cb, cStr, cx, cy, predCb, qpc, isIntra: true, cbDcQ, cbAcQ, out bool hasCbDc, out bool hasCbAc);
        TransformChromaPlane(_srcFrame.Cr, cStr, cx, cy, predCr, qpc, isIntra: true, crDcQ, crAcQ, out bool hasCrDc, out bool hasCrAc);

        int cbpChroma = (hasCbAc || hasCrAc) ? 2 : ((hasCbDc || hasCrDc) ? 1 : 0);
        int cbpLuma = hasLumaAc ? 15 : 0;
        int intraMbType = 1 + lumaMode + 4 * cbpChroma + (cbpLuma != 0 ? 12 : 0);
        _bw.WriteUe((uint)(inPSlice ? intraMbType + 5 : intraMbType));
        _bw.WriteUe((uint)chromaMode);
        _bw.WriteSe(0); // mb_qp_delta

        // Write Luma DC (4x4 Hadamard in zigzag order).
        Span<int> scan = stackalloc int[16];
        ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;
        for (int k = 0; k < 16; k++) scan[k] = dcQ[zz[k]];
        int nCDc = _recFrame.GetNcY(mbX * 4, mbY * 4);
        _ = AvcCavlc.WriteResidualBlock(_bw, scan, 16, nCDc);

        int yNzStr = _recFrame.MbWidth * 4;
        if (hasLumaAc)
        {
            for (int blk = 0; blk < 16; blk++)
            {
                int bx = AvcCommon.Block4x4X[blk];
                int by = AvcCommon.Block4x4Y[blk];
                Span<int> qBlk = lumaAcQ.Slice(blk * 16, 16);
                for (int k = 0; k < 15; k++) scan[k] = qBlk[zz[k + 1]];
                int nc = _recFrame.GetNcY(mbX * 4 + bx, mbY * 4 + by);
                int tc = AvcCavlc.WriteResidualBlock(_bw, scan, 15, nc);
                _recFrame.NzY[(mbY * 4 + by) * yNzStr + mbX * 4 + bx] = (byte)tc;
            }
        }
        else
        {
            for (int r = 0; r < 4; r++)
                _recFrame.NzY.AsSpan((mbY * 4 + r) * yNzStr + mbX * 4, 4).Clear();
        }

        WriteChromaResiduals(mbX, mbY, cbpChroma, cbDcQ, crDcQ, cbAcQ, crAcQ);

        // Reconstruct identically to decoder.
        Span<int> dcDeq = stackalloc int[16];
        AvcCavlc.DequantizeLumaDc(dcQ, dcDeq, _qp);
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];
        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            deq.Clear();
            deq[0] = dcDeq[by * 4 + bx];
            if (hasLumaAc)
                AvcCavlc.Dequantize4x4(lumaAcQ.Slice(blk * 16, 16), deq, _qp, skipDc: true);
            AvcCavlc.InverseTransform4x4(deq, ires);
            int ox = bx * 4;
            int oy = by * 4;
            for (int r = 0; r < 4; r++)
            {
                int dstRow = (py + oy + r) * yStr + px + ox;
                int pRow = (oy + r) * 16 + ox;
                for (int c = 0; c < 4; c++)
                    _recFrame.Y[dstRow + c] = AvcCommon.ClampByte(predY[pRow + c] + ires[r * 4 + c]);
            }
        }

        ReconstructChromaPlane(_recFrame.Cb, cStr, cx, cy, predCb, qpc, cbDcQ, cbAcQ, cbpChroma >= 1, cbpChroma == 2);
        ReconstructChromaPlane(_recFrame.Cr, cStr, cx, cy, predCr, qpc, crDcQ, crAcQ, cbpChroma >= 1, cbpChroma == 2);

        _recFrame.MbIsIntra[mbIdx] = 1;
        _recFrame.MbQp[mbIdx] = (byte)_qp;
        _recFrame.MbHasResidual[mbIdx] = 1;
        _recFrame.MvX[mbIdx] = 0;
        _recFrame.MvY[mbIdx] = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncodeP16x16Mb(int mbX, int mbY, int mvX, int mvY, int mvpX, int mvpY)
    {
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int mbIdx = mbY * _recFrame.MbWidth + mbX;
        int yStr = _recFrame.LumaStride;
        int cStr = _recFrame.ChromaStride;
        int qpc = AvcCavlc.ChromaQpTable[_qp];

        Span<byte> predY = stackalloc byte[256];
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.MotionCompensatePlane(_refFrame.Y, yStr, _refFrame.CodedWidth, _refFrame.CodedHeight, px, py, 16, mvX, mvY, predY, qpelShift: 2);
        AvcCommon.MotionCompensatePlane(_refFrame.Cb, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCb, qpelShift: 3);
        AvcCommon.MotionCompensatePlane(_refFrame.Cr, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCr, qpelShift: 3);

        Span<int> res = stackalloc int[16];
        Span<int> tr = stackalloc int[16];
        Span<int> lumaQ = stackalloc int[16 * 16];
        int cbpLuma = 0;

        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int ox = bx * 4;
            int oy = by * 4;
            for (int r = 0; r < 4; r++)
            {
                int srcRow = (py + oy + r) * yStr + px + ox;
                int pRow = (oy + r) * 16 + ox;
                for (int c = 0; c < 4; c++)
                    res[r * 4 + c] = _srcFrame.Y[srcRow + c] - predY[pRow + c];
            }
            AvcCavlc.ForwardTransform4x4(res, tr);
            Span<int> qBlk = lumaQ.Slice(blk * 16, 16);
            AvcCavlc.Quantize4x4(tr, qBlk, _qp, isIntra: false, skipDc: false);
            for (int k = 0; k < 16; k++)
            {
                if (qBlk[k] != 0)
                {
                    cbpLuma |= 1 << (blk >> 2);
                    break;
                }
            }
        }

        Span<int> cbDcQ = stackalloc int[4];
        Span<int> crDcQ = stackalloc int[4];
        Span<int> cbAcQ = stackalloc int[4 * 16];
        Span<int> crAcQ = stackalloc int[4 * 16];
        TransformChromaPlane(_srcFrame.Cb, cStr, cx, cy, predCb, qpc, isIntra: false, cbDcQ, cbAcQ, out bool hasCbDc, out bool hasCbAc);
        TransformChromaPlane(_srcFrame.Cr, cStr, cx, cy, predCr, qpc, isIntra: false, crDcQ, crAcQ, out bool hasCrDc, out bool hasCrAc);
        int cbpChroma = (hasCbAc || hasCrAc) ? 2 : ((hasCbDc || hasCrDc) ? 1 : 0);
        int cbp = cbpLuma | (cbpChroma << 4);

        _bw.WriteUe(0); // P_L0_16x16
        _bw.WriteSe(mvX - mvpX);
        _bw.WriteSe(mvY - mvpY);
        _bw.WriteUe((uint)AvcCavlc.GetCbpInterCodeNum(cbp));

        int yNzStr = _recFrame.MbWidth * 4;
        if (cbp != 0)
        {
            _bw.WriteSe(0); // mb_qp_delta
            Span<int> scan = stackalloc int[16];
            ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;
            for (int i8 = 0; i8 < 4; i8++)
            {
                bool coded = (cbpLuma & (1 << i8)) != 0;
                for (int i4 = 0; i4 < 4; i4++)
                {
                    int blk = i8 * 4 + i4;
                    int bx = AvcCommon.Block4x4X[blk];
                    int by = AvcCommon.Block4x4Y[blk];
                    int nzIdx = (mbY * 4 + by) * yNzStr + mbX * 4 + bx;
                    if (!coded)
                    {
                        _recFrame.NzY[nzIdx] = 0;
                        continue;
                    }
                    Span<int> qBlk = lumaQ.Slice(blk * 16, 16);
                    for (int k = 0; k < 16; k++) scan[k] = qBlk[zz[k]];
                    int tc = AvcCavlc.WriteResidualBlock(_bw, scan, 16, _recFrame.GetNcY(mbX * 4 + bx, mbY * 4 + by));
                    _recFrame.NzY[nzIdx] = (byte)tc;
                }
            }
            WriteChromaResiduals(mbX, mbY, cbpChroma, cbDcQ, crDcQ, cbAcQ, crAcQ);
        }
        else
        {
            _recFrame.SetMbNzZero(mbX, mbY);
        }

        // Reconstruct luma & chroma identically to decoder.
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];
        for (int blk = 0; blk < 16; blk++)
        {
            int bx = AvcCommon.Block4x4X[blk];
            int by = AvcCommon.Block4x4Y[blk];
            int ox = bx * 4;
            int oy = by * 4;
            if ((cbpLuma & (1 << (blk >> 2))) != 0)
            {
                AvcCavlc.Dequantize4x4(lumaQ.Slice(blk * 16, 16), deq, _qp, skipDc: false);
                AvcCavlc.InverseTransform4x4(deq, ires);
                for (int r = 0; r < 4; r++)
                {
                    int dstRow = (py + oy + r) * yStr + px + ox;
                    int pRow = (oy + r) * 16 + ox;
                    for (int c = 0; c < 4; c++)
                        _recFrame.Y[dstRow + c] = AvcCommon.ClampByte(predY[pRow + c] + ires[r * 4 + c]);
                }
            }
            else
            {
                for (int r = 0; r < 4; r++)
                    predY.Slice((oy + r) * 16 + ox, 4).CopyTo(_recFrame.Y.AsSpan((py + oy + r) * yStr + px + ox, 4));
            }
        }

        ReconstructChromaPlane(_recFrame.Cb, cStr, cx, cy, predCb, qpc, cbDcQ, cbAcQ, cbpChroma >= 1, cbpChroma == 2);
        ReconstructChromaPlane(_recFrame.Cr, cStr, cx, cy, predCr, qpc, crDcQ, crAcQ, cbpChroma >= 1, cbpChroma == 2);

        _recFrame.MbIsIntra[mbIdx] = 0;
        _recFrame.MbQp[mbIdx] = (byte)_qp;
        _recFrame.MbHasResidual[mbIdx] = cbp != 0 ? (byte)1 : (byte)0;
    }

    private void ApplySkipMb(int mbX, int mbY, int mvX, int mvY)
    {
        int px = mbX * 16;
        int py = mbY * 16;
        int cx = mbX * 8;
        int cy = mbY * 8;
        int mbIdx = mbY * _recFrame.MbWidth + mbX;
        int yStr = _recFrame.LumaStride;
        int cStr = _recFrame.ChromaStride;

        Span<byte> predY = stackalloc byte[256];
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        AvcCommon.MotionCompensatePlane(_refFrame.Y, yStr, _refFrame.CodedWidth, _refFrame.CodedHeight, px, py, 16, mvX, mvY, predY, qpelShift: 2);
        AvcCommon.MotionCompensatePlane(_refFrame.Cb, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCb, qpelShift: 3);
        AvcCommon.MotionCompensatePlane(_refFrame.Cr, cStr, _refFrame.CodedWidth >> 1, _refFrame.CodedHeight >> 1, cx, cy, 8, mvX, mvY, predCr, qpelShift: 3);

        for (int r = 0; r < 16; r++)
            predY.Slice(r * 16, 16).CopyTo(_recFrame.Y.AsSpan((py + r) * yStr + px, 16));
        for (int r = 0; r < 8; r++)
        {
            predCb.Slice(r * 8, 8).CopyTo(_recFrame.Cb.AsSpan((cy + r) * cStr + cx, 8));
            predCr.Slice(r * 8, 8).CopyTo(_recFrame.Cr.AsSpan((cy + r) * cStr + cx, 8));
        }

        _recFrame.SetMbNzZero(mbX, mbY);
        _recFrame.MvX[mbIdx] = mvX;
        _recFrame.MvY[mbIdx] = mvY;
        _recFrame.MbIsIntra[mbIdx] = 0;
        _recFrame.MbQp[mbIdx] = (byte)_qp;
        _recFrame.MbHasResidual[mbIdx] = 0;
    }

    private void WriteChromaResiduals(
        int mbX, int mbY, int cbpChroma,
        ReadOnlySpan<int> cbDcQ, ReadOnlySpan<int> crDcQ,
        ReadOnlySpan<int> cbAcQ, ReadOnlySpan<int> crAcQ)
    {
        int cNzStr = _recFrame.MbWidth * 2;
        if (cbpChroma >= 1)
        {
            _ = AvcCavlc.WriteResidualBlock(_bw, cbDcQ, 4, -1);
            _ = AvcCavlc.WriteResidualBlock(_bw, crDcQ, 4, -1);
        }

        if (cbpChroma == 2)
        {
            Span<int> scan = stackalloc int[15];
            ReadOnlySpan<byte> zz = AvcCavlc.ZigZag4x4;
            for (int c = 0; c < 4; c++)
            {
                int bx = c & 1;
                int by = c >> 1;
                ReadOnlySpan<int> qBlk = cbAcQ.Slice(c * 16, 16);
                for (int k = 0; k < 15; k++) scan[k] = qBlk[zz[k + 1]];
                int tc = AvcCavlc.WriteResidualBlock(_bw, scan, 15, _recFrame.GetNcChroma(_recFrame.NzCb, mbX * 2 + bx, mbY * 2 + by));
                _recFrame.NzCb[(mbY * 2 + by) * cNzStr + mbX * 2 + bx] = (byte)tc;
            }
            for (int c = 0; c < 4; c++)
            {
                int bx = c & 1;
                int by = c >> 1;
                ReadOnlySpan<int> qBlk = crAcQ.Slice(c * 16, 16);
                for (int k = 0; k < 15; k++) scan[k] = qBlk[zz[k + 1]];
                int tc = AvcCavlc.WriteResidualBlock(_bw, scan, 15, _recFrame.GetNcChroma(_recFrame.NzCr, mbX * 2 + bx, mbY * 2 + by));
                _recFrame.NzCr[(mbY * 2 + by) * cNzStr + mbX * 2 + bx] = (byte)tc;
            }
        }
        else
        {
            for (int r = 0; r < 2; r++)
            {
                _recFrame.NzCb.AsSpan((mbY * 2 + r) * cNzStr + mbX * 2, 2).Clear();
                _recFrame.NzCr.AsSpan((mbY * 2 + r) * cNzStr + mbX * 2, 2).Clear();
            }
        }
    }

    private static void TransformChromaPlane(
        byte[] srcPlane, int stride, int cx, int cy, ReadOnlySpan<byte> pred,
        int qpc, bool isIntra, Span<int> dcQ, Span<int> acQ, out bool hasDc, out bool hasAc)
    {
        Span<int> res = stackalloc int[16];
        Span<int> tr = stackalloc int[16];
        Span<int> dcRaw = stackalloc int[4];
        Span<int> dcHad = stackalloc int[4];
        hasAc = false;
        for (int b = 0; b < 4; b++)
        {
            int bx = (b & 1) * 4;
            int by = (b >> 1) * 4;
            for (int r = 0; r < 4; r++)
            {
                int sRow = (cy + by + r) * stride + cx + bx;
                int pRow = (by + r) * 8 + bx;
                for (int c = 0; c < 4; c++)
                    res[r * 4 + c] = srcPlane[sRow + c] - pred[pRow + c];
            }
            AvcCavlc.ForwardTransform4x4(res, tr);
            dcRaw[b] = tr[0];
            Span<int> qBlk = acQ.Slice(b * 16, 16);
            AvcCavlc.Quantize4x4(tr, qBlk, qpc, isIntra, skipDc: true);
            for (int k = 1; k < 16; k++)
                if (qBlk[k] != 0) { hasAc = true; break; }
        }
        AvcCavlc.Hadamard2x2(dcRaw, dcHad);
        AvcCavlc.QuantizeChromaDc(dcHad, dcQ, qpc);
        hasDc = dcQ[0] != 0 || dcQ[1] != 0 || dcQ[2] != 0 || dcQ[3] != 0;
    }

    private static void ReconstructChromaPlane(
        byte[] dstPlane, int stride, int cx, int cy, ReadOnlySpan<byte> pred,
        int qpc, ReadOnlySpan<int> dcQ, ReadOnlySpan<int> acQ, bool hasDc, bool hasAc)
    {
        if (!hasDc && !hasAc)
        {
            for (int r = 0; r < 8; r++)
                pred.Slice(r * 8, 8).CopyTo(dstPlane.AsSpan((cy + r) * stride + cx, 8));
            return;
        }
        Span<int> dcDeq = stackalloc int[4];
        AvcCavlc.DequantizeChromaDc(dcQ, dcDeq, qpc);
        Span<int> deq = stackalloc int[16];
        Span<int> ires = stackalloc int[16];
        for (int b = 0; b < 4; b++)
        {
            int bx = (b & 1) * 4;
            int by = (b >> 1) * 4;
            deq.Clear();
            deq[0] = dcDeq[b];
            if (hasAc)
                AvcCavlc.Dequantize4x4(acQ.Slice(b * 16, 16), deq, qpc, skipDc: true);
            AvcCavlc.InverseTransform4x4(deq, ires);
            for (int r = 0; r < 4; r++)
            {
                int dRow = (cy + by + r) * stride + cx + bx;
                int pRow = (by + r) * 8 + bx;
                for (int c = 0; c < 4; c++)
                    dstPlane[dRow + c] = AvcCommon.ClampByte(pred[pRow + c] + ires[r * 4 + c]);
            }
        }
    }

    private int SelectBestI16x16Mode(int px, int py, out int bestSad)
    {
        Span<byte> pred = stackalloc byte[256];
        int bestMode = 2; // DC
        bestSad = int.MaxValue;
        for (int mode = 0; mode < 4; mode++)
        {
            if (mode == 0 && py == 0) continue;
            if (mode == 1 && px == 0) continue;
            if (mode == 3 && (px == 0 || py == 0)) continue;
            AvcCommon.PredictIntra16x16(_recFrame.Y, _recFrame.LumaStride, px, py, mode, pred);
            int sad = ComputeSad16x16(_srcFrame.Y, _srcFrame.LumaStride, px, py, pred);
            if (sad < bestSad)
            {
                bestSad = sad;
                bestMode = mode;
            }
        }
        return bestMode;
    }

    private int SelectBestChromaMode(int cx, int cy)
    {
        Span<byte> predCb = stackalloc byte[64];
        Span<byte> predCr = stackalloc byte[64];
        int bestMode = 0;
        int bestSad = int.MaxValue;
        for (int mode = 0; mode < 4; mode++)
        {
            if (mode == 1 && cx == 0) continue;
            if (mode == 2 && cy == 0) continue;
            if (mode == 3 && (cx == 0 || cy == 0)) continue;
            AvcCommon.PredictIntraChroma8x8(_recFrame.Cb, _recFrame.ChromaStride, cx, cy, mode, predCb);
            AvcCommon.PredictIntraChroma8x8(_recFrame.Cr, _recFrame.ChromaStride, cx, cy, mode, predCr);
            int sad = ComputeSad8x8(_srcFrame.Cb, _srcFrame.ChromaStride, cx, cy, predCb)
                    + ComputeSad8x8(_srcFrame.Cr, _srcFrame.ChromaStride, cx, cy, predCr);
            if (sad < bestSad)
            {
                bestSad = sad;
                bestMode = mode;
            }
        }
        return bestMode;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int DiamondSearch(int px, int py, int startX, int startY, out int bestY, out int bestSad)
    {
        const int maxRange = 24;
        int bestX = 0;
        bestY = 0;
        bestSad = ComputeInterSad(px, py, 0, 0);

        int cx = Math.Clamp(startX, -maxRange, maxRange);
        int cy = Math.Clamp(startY, -maxRange, maxRange);
        if (cx != 0 || cy != 0)
        {
            int s = ComputeInterSad(px, py, cx << 2, cy << 2);
            if (s < bestSad) { bestSad = s; bestX = cx; bestY = cy; }
        }

        // Large diamond (radius 2) then small diamond (radius 1).
        ReadOnlySpan<(int Dx, int Dy)> large = [(2, 0), (-2, 0), (0, 2), (0, -2), (1, 1), (1, -1), (-1, 1), (-1, -1)];
        ReadOnlySpan<(int Dx, int Dy)> small = [(1, 0), (-1, 0), (0, 1), (0, -1)];

        for (int iter = 0; iter < 6; iter++)
        {
            bool improved = false;
            int bx = bestX, by = bestY;
            for (int i = 0; i < large.Length; i++)
            {
                int tx = Math.Clamp(bx + large[i].Dx, -maxRange, maxRange);
                int ty = Math.Clamp(by + large[i].Dy, -maxRange, maxRange);
                int s = ComputeInterSad(px, py, tx << 2, ty << 2);
                if (s < bestSad) { bestSad = s; bestX = tx; bestY = ty; improved = true; }
            }
            if (!improved) break;
        }

        for (int i = 0; i < small.Length; i++)
        {
            int tx = Math.Clamp(bestX + small[i].Dx, -maxRange, maxRange);
            int ty = Math.Clamp(bestY + small[i].Dy, -maxRange, maxRange);
            int s = ComputeInterSad(px, py, tx << 2, ty << 2);
            if (s < bestSad) { bestSad = s; bestX = tx; bestY = ty; }
        }

        return bestX;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputeInterSad(int px, int py, int qpelX, int qpelY)
    {
        if (((qpelX | qpelY) & 3) == 0)
        {
            int rx = px + (qpelX >> 2);
            int ry = py + (qpelY >> 2);
            int cw = _refFrame.CodedWidth;
            int ch = _refFrame.CodedHeight;
            if (rx >= 0 && ry >= 0 && rx <= cw - 16 && ry <= ch - 16)
            {
                int yStr = _srcFrame.LumaStride;
                return AvcSimdKernels.ComputeSad16x16Strided(
                    _srcFrame.Y, yStr, py * yStr + px,
                    _refFrame.Y, _refFrame.LumaStride, ry * _refFrame.LumaStride + rx);
            }
        }

        Span<byte> pred = stackalloc byte[256];
        AvcCommon.MotionCompensatePlane(_refFrame.Y, _refFrame.LumaStride, _refFrame.CodedWidth, _refFrame.CodedHeight, px, py, 16, qpelX, qpelY, pred, qpelShift: 2);
        return ComputeSad16x16(_srcFrame.Y, _srcFrame.LumaStride, px, py, pred);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeSad16x16(byte[] src, int stride, int px, int py, ReadOnlySpan<byte> pred)
        => AvcSimdKernels.ComputeSad16x16(src, stride, py * stride + px, pred);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeSad8x8(byte[] src, int stride, int px, int py, ReadOnlySpan<byte> pred)
        => AvcSimdKernels.ComputeSad8x8(src, stride, py * stride + px, pred);

    public void Dispose() => _bw.Dispose();
}
