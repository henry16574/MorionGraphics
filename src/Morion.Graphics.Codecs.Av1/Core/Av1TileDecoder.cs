// Ported from dav1d 1.4.1 src/decode.c & src/recon_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>單一 Tile 的區塊語法上下文（每個 SB128 列持有獨立實例，對標 <c>dav1d BlockContext</c>）。</summary>
internal sealed class Av1BlockContext
{
    public readonly byte[] Mode = new byte[32];
    public readonly byte[] UvMode = new byte[32];
    public readonly byte[] LCoef = new byte[32];
    public readonly byte[] CCoefU = new byte[32];
    public readonly byte[] CCoefV = new byte[32];
    public readonly byte[] Skip = new byte[32];
    public readonly byte[] SkipMode = new byte[32];
    public readonly byte[] SegPred = new byte[32];
    public readonly byte[] Intra = new byte[32];
    public readonly byte[] CompType = new byte[32];
    public readonly sbyte[] Ref0 = new sbyte[32];
    public readonly sbyte[] Ref1 = new sbyte[32];
    public readonly byte[] FilterH = new byte[32];
    public readonly byte[] FilterV = new byte[32];
    public readonly sbyte[] TxIntra = new sbyte[32];
    public readonly sbyte[] Tx = new sbyte[32];
    public readonly byte[] TxLpfY = new byte[32];
    public readonly byte[] TxLpfUv = new byte[32];
    public readonly byte[] Partition = new byte[16];
    public readonly byte[] PalSz = new byte[32];

    public void Reset(bool isInterFrame = false)
    {
        Array.Fill(Intra, (byte)(isInterFrame ? 0 : 1));
        Array.Clear(UvMode);
        Array.Clear(Mode);
        Array.Clear(Partition);
        Array.Clear(Skip);
        Array.Clear(SkipMode);
        Array.Clear(SegPred);
        Array.Clear(CompType);
        Array.Fill(Ref0, (sbyte)-1);
        Array.Fill(Ref1, (sbyte)-1);
        Array.Fill(FilterH, (byte)3);
        Array.Fill(FilterV, (byte)3);
        Array.Fill(TxLpfY, (byte)2);
        Array.Fill(TxLpfUv, (byte)1);
        Array.Fill(TxIntra, (sbyte)-1);
        Array.Fill(Tx, (sbyte)Av1TxSize.Tx64x64);
        Array.Fill(LCoef, (byte)0x40);
        Array.Fill(CCoefU, (byte)0x40);
        Array.Fill(CCoefV, (byte)0x40);
        Array.Clear(PalSz);
    }
}

/// <summary>AV1 單一 Tile 獨立解碼器（支援多 Tile 平行執行，無共用可變狀態）。</summary>
internal sealed unsafe partial class Av1TileDecoder<TPixel> : IDisposable where TPixel : unmanaged
{
    private readonly Av1FrameState<TPixel> _f;
    private readonly Av1SequenceHeader _seq;
    private readonly Av1FrameHeader _fh;
    private readonly Av1TileScratch<TPixel> _scratch;
    private readonly bool _ownsScratch;
    private readonly Av1CdfContext _cdf;
    private unsafe Av1CdfPtr _cdfPtr;
    private readonly Av1BlockContext _left;
    private readonly Av1BlockContext[] _above;
    private readonly int _tileRow;
    private readonly int _tileCol;
    private readonly int _colStart;
    private readonly int _colEnd;
    private readonly int _rowStart;
    private readonly int _rowEnd;
    private readonly int _colSb128Start;

    // Tile-local quantizer & loop filter state
    private int _lastQIdx;
    private readonly sbyte[] _lastDeltaLf;
    private readonly ushort[] _dqMem;
    private ushort[] _activeDq;
    private readonly byte[] _lfLvlMem;
    private byte[] _activeLfLvl;
    private int _tl4x4Filter;
    private readonly short[] _compTmp0;
    private readonly short[] _compTmp1;
    private readonly byte[] _segMask;
    private Av1PlaneBuffer<TPixel>? _scratchPlane;

    // LR reference units (per plane)
    private readonly Av1RestorationUnit[] _lrRef;

    // Palette caches (above & left, indexed by luma bx4/by4 per aomedia bug 2183)
    private readonly byte[] _palSzUvAbove;
    private readonly byte[] _palSzUvLeft;
    private readonly ushort[] _alPalAbove; // [plane * 256 + bx4 * 8 + i]
    private readonly ushort[] _alPalLeft;
    private readonly ushort[] _curPal;

    // Per-tile scratch buffers
    private readonly int[] _coeff;
    private readonly byte[] _levels;
    private readonly int[] _edgeBuf;
    private readonly short[] _cflAc;
    private readonly byte[] _palIdxY;
    private readonly byte[] _palIdxUv;
    private readonly byte[] _palOrder;
    private readonly byte[] _palCtx;
    private readonly Av1TxType[] _txtpMap;

    // IntraBC MV ring (only allocated if AllowIntraBc)
    private readonly Av1IntraBcBlockInfo[]? _intraBcMap;

    // Current block position (in 4x4 units)
    private int _bx;
    private int _by;
    private Av1BlockContext _a;

    public Av1TileDecoder(Av1FrameState<TPixel> frame, int tileRow, int tileCol, Av1TileScratch<TPixel>? scratch = null)
    {
        _f = frame;
        _seq = frame.Seq;
        _fh = frame.Fh;
        _tileRow = tileRow;
        _tileCol = tileCol;
        _colStart = frame.TileCols4[tileCol];
        _colEnd = frame.TileCols4[tileCol + 1];
        _rowStart = frame.TileRows4[tileRow];
        _rowEnd = frame.TileRows4[tileRow + 1];
        _colSb128Start = _fh.TileColStartSb[tileCol] >> (_seq.Use128x128Superblock ? 0 : 1);

        _ownsScratch = scratch is null;
        _scratch = scratch ?? new Av1TileScratch<TPixel>();
        _cdf = _scratch.Cdf;
        _left = _scratch.Left;
        _lastDeltaLf = _scratch.LastDeltaLf;
        _dqMem = _scratch.DqMem;
        _lfLvlMem = _scratch.LfLvlMem;
        _compTmp0 = _scratch.CompTmp0;
        _compTmp1 = _scratch.CompTmp1;
        _segMask = _scratch.SegMask;
        _lrRef = _scratch.LrRef;
        _palSzUvAbove = _scratch.PalSzUvAbove;
        _palSzUvLeft = _scratch.PalSzUvLeft;
        _alPalAbove = _scratch.AlPalAbove;
        _alPalLeft = _scratch.AlPalLeft;
        _curPal = _scratch.CurPal;
        _coeff = _scratch.Coeff;
        _levels = _scratch.Levels;
        _edgeBuf = _scratch.EdgeBuf;
        _cflAc = _scratch.CflAc;
        _palIdxY = _scratch.PalIdxY;
        _palIdxUv = _scratch.PalIdxUv;
        _palOrder = _scratch.PalOrder;
        _palCtx = _scratch.PalCtx;
        _txtpMap = _scratch.TxtpMap;
        _scratchPlane = _scratch.ScratchPlane;

        Array.Clear(_lastDeltaLf);
        Array.Clear(_palSzUvAbove);
        _tl4x4Filter = 0;

        int colSb128End = ((_fh.TileColStartSb[tileCol + 1] - 1) >> (_seq.Use128x128Superblock ? 0 : 1)) + 1;
        int nSb128 = Math.Max(1, colSb128End - _colSb128Start);
        _above = _scratch.EnsureAbove(nSb128, _fh.IsInterOrSwitch);
        _a = _above[0];

        if (frame.InCdf is not null)
            _cdf.CopyFrom(frame.InCdf);
        else
            _cdf.Reset(
                _fh.BaseQIdx,
                intraOnly: !_fh.IsInterOrSwitch && !(_fh.RefreshContext && frame.OutCdf is not null),
                allowIntraBc: _fh.AllowIntraBc);
        Array.Clear(_coeff, 0, 1024);
        _lastQIdx = _fh.BaseQIdx;
        _activeDq = frame.FrameDq;
        _activeLfLvl = frame.FrameLfLvl;

        for (int p = 0; p < 3; p++)
        {
            _lrRef[p] = new Av1RestorationUnit
            {
                FilterV0 = 3, FilterV1 = -7, FilterV2 = 15,
                FilterH0 = 3, FilterH1 = -7, FilterH2 = 15,
                SgrX0 = -32, SgrX1 = 31
            };
        }

        if (_fh.AllowIntraBc)
        {
            int tw4 = Math.Max(1, _colEnd - _colStart);
            int th4 = Math.Max(1, _rowEnd - _rowStart);
            _intraBcMap = Av1PinnedPool<Av1IntraBcBlockInfo>.Rent(tw4 * th4);
            Array.Fill(_intraBcMap, new Av1IntraBcBlockInfo { Ref = -1 }, 0, tw4 * th4);
        }
    }

    public unsafe bool Decode(ReadOnlySpan<byte> tileBytes, Av1WavefrontScheduler<TPixel>? wavefront = null)
    {
        fixed (byte* pTile = tileBytes)
        fixed (ushort* pCdf = _cdf.RawBuffer)
        {
            _cdfPtr = new Av1CdfPtr(pCdf);
            var msac = new Av1MsacDecoder(pTile, tileBytes.Length, allowUpdateCdf: !_fh.DisableCdfUpdate);
            Av1BlockLevel rootBl = _seq.Use128x128Superblock ? Av1BlockLevel.Level128 : Av1BlockLevel.Level64;
            Av1EdgeNode rootNode = _seq.Use128x128Superblock ? Av1IntraEdgeTree.Sb128Root : Av1IntraEdgeTree.Sb64Root;
            int sbStep = _f.SbStep;

            for (_by = _rowStart; _by < _rowEnd; _by += sbStep)
            {
                _left.Reset(_fh.IsInterOrSwitch);
                Array.Clear(_palSzUvLeft);
                int aIdx = 0;

                for (_bx = _colStart; _bx < _colEnd; _bx += sbStep)
                {
                    _a = _above[aIdx];
                    if (_f.RestorePlanes != 0)
                        ReadSbRestorationInfo(ref msac, sbStep);

                    if (!DecodeSb(ref msac, rootBl, rootNode))
                        return false;

                    if (msac.HasOverrun)
                        return false;

                    if ((_bx & 16) != 0 || _seq.Use128x128Superblock)
                        aIdx++;
                }

                wavefront?.OnSbRowDecoded(_by >> _f.SbShift);
            }

            int tileIdx = (_tileRow * _fh.TileCols) + _tileCol;
            if (_fh.RefreshContext && _f.OutCdf is not null && tileIdx == _fh.ContextUpdateTileId)
                _f.OutCdf.CopyAndResetCountsFrom(_cdf, _fh.IsKeyOrIntra);

            return true;
        }
    }

    private void ReadSbRestorationInfo(ref Av1MsacDecoder msac, int sbStep)
    {
        for (int p = 0; p < 3; p++)
        {
            if (((_f.RestorePlanes >> p) & 1) == 0) continue;
            int ssVer = p != 0 ? _f.SubY : 0;
            int ssHor = p != 0 ? _f.SubX : 0;
            int unitLog2 = _fh.RestorationUnitSizeLog2[p != 0 ? 1 : 0];
            int unitSize = 1 << unitLog2;
            int mask = unitSize - 1;
            int y = (_by * 4) >> ssVer;
            if ((y & mask) != 0) continue;

            int h = (_f.Height + ssVer) >> ssVer;
            int halfUnit = unitSize >> 1;
            if (y != 0 && y + halfUnit > h) continue;

            Av1RestorationType frameType = _fh.RestorationType[p];
            if (_f.Width != _f.UpscaledWidth)
            {
                int w = (_f.UpscaledWidth + ssHor) >> ssHor;
                int nUnits = Math.Max(1, (w + halfUnit) >> unitLog2);
                int d = _fh.SuperresDenom;
                int rnd = (unitSize * 8) - 1;
                int shift = unitLog2 + 3;
                int x0 = (((4 * _bx * d) >> ssHor) + rnd) >> shift;
                int x1 = (((4 * (_bx + sbStep) * d) >> ssHor) + rnd) >> shift;
                for (int x = x0; x < Math.Min(x1, nUnits); x++)
                {
                    int pxX = x << (unitLog2 + ssHor);
                    int idx = _f.GetLrUnitIndex(p, pxX >> 7, _by >> 5, ((_by & 16) >> 3) + ((pxX & 64) >> 6));
                    ReadRestorationUnit(ref msac, ref _f.LrUnits[idx], p, frameType);
                }
            }
            else
            {
                int x = (4 * _bx) >> ssHor;
                if ((x & mask) != 0) continue;
                int w = (_f.Width + ssHor) >> ssHor;
                if (x != 0 && x + halfUnit > w) continue;
                int idx = _f.GetLrUnitIndex(p, _bx >> 5, _by >> 5, ((_by & 16) >> 3) + ((_bx & 16) >> 4));
                ReadRestorationUnit(ref msac, ref _f.LrUnits[idx], p, frameType);
            }
        }
    }

    private unsafe void ReadRestorationUnit(ref Av1MsacDecoder msac, ref Av1RestorationUnit lr, int p, Av1RestorationType frameType)
    {
        if (frameType == Av1RestorationType.Switchable)
        {
            int flt = msac.ReadSymbolAdapt(_cdfPtr.RestoreSwitchable(), 2);
            lr.Type = flt == 0 ? Av1RestorationType.None : (flt == 1 ? Av1RestorationType.Wiener : Av1RestorationType.Sgrproj);
        }
        else
        {
            ushort* cdf = frameType == Av1RestorationType.Wiener ? _cdfPtr.RestoreWiener() : _cdfPtr.RestoreSgrproj();
            lr.Type = msac.ReadBoolAdapt(cdf) != 0 ? frameType : Av1RestorationType.None;
        }

        ref Av1RestorationUnit r = ref _lrRef[p];
        if (lr.Type == Av1RestorationType.Wiener)
        {
            lr.FilterV0 = p != 0 ? (short)0 : (short)(msac.ReadSubexp(r.FilterV0 + 5, 16, 1) - 5);
            lr.FilterV1 = (short)(msac.ReadSubexp(r.FilterV1 + 23, 32, 2) - 23);
            lr.FilterV2 = (short)(msac.ReadSubexp(r.FilterV2 + 17, 64, 3) - 17);
            lr.FilterH0 = p != 0 ? (short)0 : (short)(msac.ReadSubexp(r.FilterH0 + 5, 16, 1) - 5);
            lr.FilterH1 = (short)(msac.ReadSubexp(r.FilterH1 + 23, 32, 2) - 23);
            lr.FilterH2 = (short)(msac.ReadSubexp(r.FilterH2 + 17, 64, 3) - 17);
            lr.SgrX0 = r.SgrX0;
            lr.SgrX1 = r.SgrX1;
            _lrRef[p] = lr;
        }
        else if (lr.Type == Av1RestorationType.Sgrproj)
        {
            int sgrIdx = (int)msac.ReadBools(4);
            lr.SgrIdx = (byte)sgrIdx;
            int s0 = Av1Tables.SgrParams[sgrIdx * 2];
            int s1 = Av1Tables.SgrParams[(sgrIdx * 2) + 1];
            lr.SgrX0 = s0 != 0 ? (short)(msac.ReadSubexp(r.SgrX0 + 96, 128, 4) - 96) : (short)0;
            lr.SgrX1 = s1 != 0 ? (short)(msac.ReadSubexp(r.SgrX1 + 32, 128, 4) - 32) : (short)95;
            lr.FilterV0 = r.FilterV0; lr.FilterV1 = r.FilterV1; lr.FilterV2 = r.FilterV2;
            lr.FilterH0 = r.FilterH0; lr.FilterH1 = r.FilterH1; lr.FilterH2 = r.FilterH2;
            _lrRef[p] = lr;
        }
    }

    private unsafe bool DecodeSb(ref Av1MsacDecoder msac, Av1BlockLevel bl, Av1EdgeNode node)
    {
        int hsz = 16 >> (int)bl;
        bool haveH = _f.Bw4 > _bx + hsz;
        bool haveV = _f.Bh4 > _by + hsz;

        if (!haveH && !haveV)
            return DecodeSb(ref msac, bl + 1, node.Children![0]);

        int bx8 = (_bx & 31) >> 1;
        int by8 = (_by & 31) >> 1;
        int shift = 4 - (int)bl;
        int ctx = ((_a.Partition[bx8] >> shift) & 1) + (((_left.Partition[by8] >> shift) & 1) << 1);
        ushort* pc = _cdfPtr.Partition((int)bl, ctx);
        Av1Partition bp;

        if (haveH && haveV)
        {
            bp = (Av1Partition)msac.ReadSymbolAdapt(pc, Av1Tables.PartitionTypeCount[(int)bl]);
            if (_f.SubX == 1 && _f.SubY == 0 &&
                bp is Av1Partition.Vert or Av1Partition.Vert4 or Av1Partition.VertA or Av1Partition.VertB)
                return false;

            int bsOff = (((int)bl * 10) + (int)bp) * 2;
            var b0 = (Av1BlockSize)Av1Tables.BlockSizes[bsOff];
            var b1 = (Av1BlockSize)Av1Tables.BlockSizes[bsOff + 1];

            switch (bp)
            {
                case Av1Partition.None:
                    if (!DecodeBlock(ref msac, b0, node.O)) return false;
                    break;
                case Av1Partition.Horz:
                    if (!DecodeBlock(ref msac, b0, node.H0)) return false;
                    _by += hsz;
                    if (!DecodeBlock(ref msac, b0, node.H1)) return false;
                    _by -= hsz;
                    break;
                case Av1Partition.Vert:
                    if (!DecodeBlock(ref msac, b0, node.V0)) return false;
                    _bx += hsz;
                    if (!DecodeBlock(ref msac, b0, node.V1)) return false;
                    _bx -= hsz;
                    break;
                case Av1Partition.Split:
                    if (bl == Av1BlockLevel.Level8)
                    {
                        if (!DecodeBlock(ref msac, Av1BlockSize.Block4x4, Av1EdgeFlags.AllTrAndBl)) return false;
                        _bx++;
                        if (!DecodeBlock(ref msac, Av1BlockSize.Block4x4, node.Split0)) return false;
                        _bx--; _by++;
                        if (!DecodeBlock(ref msac, Av1BlockSize.Block4x4, node.Split1)) return false;
                        _bx++;
                        if (!DecodeBlock(ref msac, Av1BlockSize.Block4x4, node.Split2)) return false;
                        _bx--; _by--;
                    }
                    else
                    {
                        if (!DecodeSb(ref msac, bl + 1, node.Children![0])) return false;
                        _bx += hsz;
                        if (!DecodeSb(ref msac, bl + 1, node.Children![1])) return false;
                        _bx -= hsz; _by += hsz;
                        if (!DecodeSb(ref msac, bl + 1, node.Children![2])) return false;
                        _bx += hsz;
                        if (!DecodeSb(ref msac, bl + 1, node.Children![3])) return false;
                        _bx -= hsz; _by -= hsz;
                    }
                    break;
                case Av1Partition.HorzA:
                    if (!DecodeBlock(ref msac, b0, Av1EdgeFlags.AllTrAndBl)) return false;
                    _bx += hsz;
                    if (!DecodeBlock(ref msac, b0, node.V1)) return false;
                    _bx -= hsz; _by += hsz;
                    if (!DecodeBlock(ref msac, b1, node.H1)) return false;
                    _by -= hsz;
                    break;
                case Av1Partition.HorzB:
                    if (!DecodeBlock(ref msac, b0, node.H0)) return false;
                    _by += hsz;
                    if (!DecodeBlock(ref msac, b1, node.V0)) return false;
                    _bx += hsz;
                    if (!DecodeBlock(ref msac, b1, Av1EdgeFlags.None)) return false;
                    _bx -= hsz; _by -= hsz;
                    break;
                case Av1Partition.VertA:
                    if (!DecodeBlock(ref msac, b0, Av1EdgeFlags.AllTrAndBl)) return false;
                    _by += hsz;
                    if (!DecodeBlock(ref msac, b0, node.H1)) return false;
                    _by -= hsz; _bx += hsz;
                    if (!DecodeBlock(ref msac, b1, node.V1)) return false;
                    _bx -= hsz;
                    break;
                case Av1Partition.VertB:
                    if (!DecodeBlock(ref msac, b0, node.V0)) return false;
                    _bx += hsz;
                    if (!DecodeBlock(ref msac, b1, node.H0)) return false;
                    _by += hsz;
                    if (!DecodeBlock(ref msac, b1, Av1EdgeFlags.None)) return false;
                    _by -= hsz; _bx -= hsz;
                    break;
                case Av1Partition.Horz4:
                    if (!DecodeBlock(ref msac, b0, node.H0)) return false;
                    _by += hsz >> 1;
                    if (!DecodeBlock(ref msac, b0, node.H4)) return false;
                    _by += hsz >> 1;
                    if (!DecodeBlock(ref msac, b0, Av1EdgeFlags.AllLeftHasBottom)) return false;
                    _by += hsz >> 1;
                    if (_by < _f.Bh4 && !DecodeBlock(ref msac, b0, node.H1)) return false;
                    _by -= (hsz * 3) >> 1;
                    break;
                case Av1Partition.Vert4:
                    if (!DecodeBlock(ref msac, b0, node.V0)) return false;
                    _bx += hsz >> 1;
                    if (!DecodeBlock(ref msac, b0, node.V4)) return false;
                    _bx += hsz >> 1;
                    if (!DecodeBlock(ref msac, b0, Av1EdgeFlags.AllTopHasRight)) return false;
                    _bx += hsz >> 1;
                    if (_bx < _f.Bw4 && !DecodeBlock(ref msac, b0, node.V1)) return false;
                    _bx -= (hsz * 3) >> 1;
                    break;
                default:
                    return false;
            }
        }
        else if (haveH)
        {
            uint prob = GatherTopPartitionProb(pc, bl);
            bool isSplit = msac.ReadBool(prob) != 0;
            if (isSplit)
            {
                bp = Av1Partition.Split;
                if (!DecodeSb(ref msac, bl + 1, node.Children![0])) return false;
                _bx += hsz;
                if (!DecodeSb(ref msac, bl + 1, node.Children![1])) return false;
                _bx -= hsz;
            }
            else
            {
                bp = Av1Partition.Horz;
                var bsH = (Av1BlockSize)Av1Tables.BlockSizes[(((int)bl * 10) + (int)bp) * 2];
                if (!DecodeBlock(ref msac, bsH, node.H0)) return false;
            }
        }
        else
        {
            uint prob = GatherLeftPartitionProb(pc, bl);
            bool isSplit = msac.ReadBool(prob) != 0;
            if (_f.SubX == 1 && _f.SubY == 0 && !isSplit) return false;
            if (isSplit)
            {
                bp = Av1Partition.Split;
                if (!DecodeSb(ref msac, bl + 1, node.Children![0])) return false;
                _by += hsz;
                if (!DecodeSb(ref msac, bl + 1, node.Children![2])) return false;
                _by -= hsz;
            }
            else
            {
                bp = Av1Partition.Vert;
                var bsV = (Av1BlockSize)Av1Tables.BlockSizes[(((int)bl * 10) + (int)bp) * 2];
                if (!DecodeBlock(ref msac, bsV, node.V0)) return false;
            }
        }

        if (bp != Av1Partition.Split || bl == Av1BlockLevel.Level8)
        {
            byte pa = Av1Tables.AlPartCtx[((int)bl * 10) + (int)bp];
            byte pl = Av1Tables.AlPartCtx[50 + ((int)bl * 10) + (int)bp];
            _a.Partition.AsSpan(bx8, hsz).Fill(pa);
            _left.Partition.AsSpan(by8, hsz).Fill(pl);
        }
        return true;
    }

    private static unsafe uint GatherLeftPartitionProb(ushort* c, Av1BlockLevel bl)
    {
        uint outP = (uint)(c[(int)Av1Partition.Horz - 1] - c[(int)Av1Partition.Horz]);
        outP += (uint)(c[(int)Av1Partition.Split - 1] - c[(int)Av1Partition.VertA]);
        if (bl != Av1BlockLevel.Level128)
            outP += (uint)(c[(int)Av1Partition.Horz4 - 1] - c[(int)Av1Partition.Horz4]);
        return outP;
    }

    private static unsafe uint GatherTopPartitionProb(ushort* c, Av1BlockLevel bl)
    {
        uint outP = (uint)(c[(int)Av1Partition.Vert - 1] - c[(int)Av1Partition.HorzA]);
        outP += c[(int)Av1Partition.VertA - 1];
        if (bl != Av1BlockLevel.Level128)
            outP += (uint)(c[(int)Av1Partition.Vert4 - 1] - c[(int)Av1Partition.VertB]);
        return outP;
    }

    public void Dispose()
    {
        if (_intraBcMap is not null)
            Av1PinnedPool<Av1IntraBcBlockInfo>.Return(_intraBcMap);
        _scratch.ScratchPlane = _scratchPlane;
        if (_ownsScratch)
            _scratch.Dispose();
    }
}
