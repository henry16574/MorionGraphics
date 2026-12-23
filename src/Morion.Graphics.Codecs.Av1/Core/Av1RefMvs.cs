// Ported from dav1d 1.4.1 src/refmvs.c & src/refmvs.h (BSD-2-Clause, VideoLAN & Two Orioles, LLC; see THIRD-PARTY-NOTICES.txt).
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 4×4 區塊參考運動向量項目（對標 <c>dav1d refmvs_block</c>）。</summary>
internal struct Av1RefMvBlock
{
    public Av1Mv Mv0;
    public Av1Mv Mv1;
    public sbyte Ref0; // 0 = Intra, 1..7 = Last..AltRef
    public sbyte Ref1; // -1 = single ref, 0 = InterIntra, 1..7 = comp ref
    public byte BlockSize;
    public byte Flags; // bit0 = globalmv+affine, bit1 = newmv

    public readonly bool IsValid => Mv0.Y != Av1RefMvsFrame.InvalidMvComp || Mv0.X != Av1RefMvsFrame.InvalidMvComp;
    public readonly bool MatchesRefPair(sbyte r0, sbyte r1) => Ref0 == r0 && Ref1 == r1;
}

/// <summary>
/// AV1 參考運動向量（空間 + 時域 MFMV）追蹤與候選堆疊產生器（移植自 <c>dav1d 1.4.1 src/refmvs.c</c> 與 <c>src/env.h</c>）。
/// 採用全幀扁平陣列以避免多 Tile 環狀列緩衝區覆寫。
/// </summary>
internal sealed partial class Av1RefMvsFrame : IDisposable
{
    public const short InvalidMvComp = short.MinValue;
    public static readonly Av1Mv InvalidMv = new() { Y = InvalidMvComp, X = InvalidMvComp };

    private static ReadOnlySpan<ushort> DivMult =>
    [
        0, 16384, 8192, 5461, 4096, 3276, 2730, 2340,
        2048, 1820, 1638, 1489, 1365, 1260, 1170, 1092,
        1024, 963, 910, 862, 819, 780, 744, 712,
        682, 655, 630, 606, 585, 564, 546, 528
    ];

    private readonly Av1FrameHeader _fh;
    private readonly int _bw4;
    private readonly int _bh4;
    private readonly int _bw8;
    private readonly int _bh8;
    private Av1RefMvBlock[] _blocks;
    private Av1TemporalMv[] _rpProj = [];
    private bool _blocksRented;
    private bool _rpProjRented;
    [InlineArray(7)]
    private struct InlineByte7 { private byte _e0; }

    [InlineArray(7)]
    private struct InlineSByte7 { private sbyte _e0; }

    private InlineByte7 _signBias;
    private InlineByte7 _mfmvSign;
    private InlineSByte7 _pocDiff;
    private readonly bool _useRefFrameMvs;

    internal Av1RefMvBlock[] RawBlocks => _blocks;

    public Av1RefMvsFrame(
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        int bw4,
        int bh4,
        Av1ReferenceSlot?[]? refSlots,
        bool deferBlocksClear = false)
    {
        _fh = fh;
        _bw4 = bw4;
        _bh4 = bh4;
        _bw8 = (fh.FrameWidth + 7) >> 3;
        _bh8 = (fh.FrameHeight + 7) >> 3;
        int nBlocks = Math.Max(1, bw4 * bh4);
        _blocks = Av1PinnedPool<Av1RefMvBlock>.Rent(nBlocks);
        if (!deferBlocksClear)
            _blocks.AsSpan(0, nBlocks).Clear();
        _blocksRented = true;

        int orderHintBits = seq.OrderHintBits;
        int curPoc = fh.OrderHint;
        Span<int> refPoc = stackalloc int[7];
        if (refSlots is not null)
        {
            for (int i = 0; i < 7; i++)
            {
                Av1ReferenceSlot? r = refSlots[i];
                if (r is null) continue;
                refPoc[i] = r.OrderHint;
                int diff = Av1Constants.GetRelativeDist(refPoc[i], curPoc, orderHintBits);
                _signBias[i] = (byte)(diff > 0 ? 1 : 0);
                _mfmvSign[i] = (byte)(diff < 0 ? 1 : 0);
                _pocDiff[i] = (sbyte)Math.Clamp(Av1Constants.GetRelativeDist(curPoc, refPoc[i], orderHintBits), -31, 31);
            }
        }

        if (fh.UseRefFrameMvs && orderHintBits > 0 && refSlots is not null)
        {
            int nProj = Math.Max(1, _bw8 * _bh8);
            _rpProj = Av1PinnedPool<Av1TemporalMv>.Rent(nProj);
            var invalid = new Av1TemporalMv { Mv = InvalidMv };
            _rpProj.AsSpan(0, nProj).Fill(invalid);
            _rpProjRented = true;
            _useRefFrameMvs = LoadTemporalMvs(seq, fh, refSlots, refPoc);
        }
    }

    public void Dispose()
    {
        if (_blocksRented)
        {
            _blocksRented = false;
            Av1PinnedPool<Av1RefMvBlock>.Return(_blocks);
            _blocks = [];
        }
        if (_rpProjRented)
        {
            _rpProjRented = false;
            Av1PinnedPool<Av1TemporalMv>.Return(_rpProj);
            _rpProj = [];
        }
    }

    public bool UseRefFrameMvs => _useRefFrameMvs;
    public int Bw8 => _bw8;
    public int Bh8 => _bh8;

    /// <summary>將 1/8 像素運動向量修正為整數像素精度（對標 <c>dav1d fix_int_mv_precision</c>）。</summary>
    public static void FixIntMvPrecision(ref Av1Mv mv)
    {
        mv.X = (short)((mv.X - (mv.X >> 15) + 3) & ~7);
        mv.Y = (short)((mv.Y - (mv.Y >> 15) + 3) & ~7);
    }

    /// <summary>依幀標頭精度設定調整運動向量（對標 <c>dav1d fix_mv_precision</c>）。</summary>
    public static void FixMvPrecision(Av1FrameHeader fh, ref Av1Mv mv)
    {
        if (fh.ForceIntegerMv)
        {
            FixIntMvPrecision(ref mv);
        }
        else if (!fh.AllowHighPrecisionMv)
        {
            mv.X = (short)((mv.X - (mv.X >> 15)) & ~1);
            mv.Y = (short)((mv.Y - (mv.Y >> 15)) & ~1);
        }
    }

    /// <summary>計算指定區塊中心的全域運動向量（對標 <c>dav1d get_gmv_2d</c>，注意 Translation 軸序 M0=Y, M1=X）。</summary>
    public static Av1Mv GetGmv2d(in Av1WarpParams gmv, int bx4, int by4, int bw4, int bh4, Av1FrameHeader fh)
    {
        switch (gmv.Type)
        {
            case Av1WarpType.Identity:
                return default;
            case Av1WarpType.Translation:
            {
                // Canonical storage: M0=X, M1=Y for Translation, RotZoom, and Affine.
                var res = new Av1Mv { Y = (short)(gmv.M1 >> 13), X = (short)(gmv.M0 >> 13) };
                if (fh.ForceIntegerMv) FixIntMvPrecision(ref res);
                return res;
            }
            default:
            {
                int x = (bx4 * 4) + (bw4 * 2) - 1;
                int y = (by4 * 4) + (bh4 * 2) - 1;
                int xc = ((gmv.M2 - (1 << 16)) * x) + (gmv.M3 * y) + gmv.M0;
                int yc = ((gmv.M5 - (1 << 16)) * y) + (gmv.M4 * x) + gmv.M1;
                int shift = 16 - (fh.AllowHighPrecisionMv ? 3 : 2);
                int round = (1 << shift) >> 1;
                int hpShift = fh.AllowHighPrecisionMv ? 0 : 1;
                int rx = ((Math.Abs(xc) + round) >> shift) << hpShift;
                int ry = ((Math.Abs(yc) + round) >> shift) << hpShift;
                var res = new Av1Mv
                {
                    X = (short)(xc < 0 ? -rx : rx),
                    Y = (short)(yc < 0 ? -ry : ry)
                };
                if (fh.ForceIntegerMv) FixIntMvPrecision(ref res);
                return res;
            }
        }
    }

    public static int GetDrlContext(ReadOnlySpan<Av1RefMvCandidate> stack, int refIdx)
    {
        if (stack[refIdx].Weight >= 640)
            return stack[refIdx + 1].Weight < 640 ? 1 : 0;
        return stack[refIdx + 1].Weight < 640 ? 2 : 0;
    }

    public ref readonly Av1RefMvBlock GetBlock(int bx4, int by4) => ref _blocks[(by4 * _bw4) + bx4];

    public void SplatIntra(Av1BlockSize bs, int bx4, int by4, int bw4, int bh4) =>
        Splat(bx4, by4, bw4, bh4, new Av1RefMvBlock { Ref0 = 0, Ref1 = -1, Mv0 = InvalidMv, BlockSize = (byte)bs });

    public void SplatIntraBc(Av1BlockSize bs, int bx4, int by4, int bw4, int bh4, Av1Mv mv) =>
        Splat(bx4, by4, bw4, bh4, new Av1RefMvBlock { Ref0 = 0, Ref1 = -1, Mv0 = mv, BlockSize = (byte)bs });

    public void SplatOneRef(Av1BlockSize bs, int bx4, int by4, int bw4, int bh4, sbyte ref0, bool hasInterIntra, Av1InterMode mode, Av1Mv mv0)
    {
        byte flags = (byte)((mode == Av1InterMode.GlobalMv && Math.Min(bw4, bh4) >= 2 ? 1 : 0) |
                            (mode == Av1InterMode.NewMv ? 2 : 0));
        Splat(bx4, by4, bw4, bh4, new Av1RefMvBlock
        {
            Ref0 = (sbyte)(ref0 + 1),
            Ref1 = hasInterIntra ? (sbyte)0 : (sbyte)-1,
            Mv0 = mv0,
            BlockSize = (byte)bs,
            Flags = flags
        });
    }

    public void SplatTwoRef(Av1BlockSize bs, int bx4, int by4, int bw4, int bh4, sbyte ref0, sbyte ref1, int compMode, Av1Mv mv0, Av1Mv mv1)
    {
        byte flags = (byte)((compMode == 6 ? 1 : 0) | ((((1 << compMode) & 0xBC) != 0) ? 2 : 0));
        Splat(bx4, by4, bw4, bh4, new Av1RefMvBlock
        {
            Ref0 = (sbyte)(ref0 + 1),
            Ref1 = (sbyte)(ref1 + 1),
            Mv0 = mv0,
            Mv1 = mv1,
            BlockSize = (byte)bs,
            Flags = flags
        });
    }

    private unsafe void Splat(int bx4, int by4, int bw4, int bh4, in Av1RefMvBlock tmpl)
    {
        int xEnd = Math.Min(bx4 + bw4, _bw4);
        int yEnd = Math.Min(by4 + bh4, _bh4);
        fixed (Av1RefMvBlock* pBase = _blocks)
        {
            for (int y = by4; y < yEnd; y++)
            {
                Av1RefMvBlock* row = pBase + (y * _bw4);
                for (int x = bx4; x < xEnd; x++)
                    row[x] = tmpl;
            }
        }
    }

    /// <summary>建構參考運動向量候選堆疊並回傳上下文索引（對標 <c>dav1d_refmvs_find</c>）。</summary>
    public void FindMvStack(
        Span<Av1RefMvCandidate> mvStack,
        out int cnt,
        out int ctx,
        sbyte ref0,
        sbyte ref1,
        Av1BlockSize bs,
        bool hasTopRight,
        int bx4,
        int by4,
        int tileColStart4,
        int tileColEnd4,
        int tileRowStart4,
        int tileRowEnd4)
    {
        int bIdx = (int)bs * 4;
        int bw4 = Av1Tables.BlockDimensions[bIdx + 0];
        int bh4 = Av1Tables.BlockDimensions[bIdx + 1];
        int w4 = Math.Min(Math.Min(bw4, 16), Math.Min(tileColEnd4, _bw4) - bx4);
        int h4 = Math.Min(Math.Min(bh4, 16), Math.Min(tileRowEnd4, _bh4) - by4);

        cnt = 0;
        Av1Mv tgmv0 = ref0 > 0 ? GetGmv2d(_fh.GlobalMotion[ref0 - 1], bx4, by4, bw4, bh4, _fh) : default;
        Av1Mv gmv0 = ref0 > 0 && _fh.GlobalMotion[ref0 - 1].Type > Av1WarpType.Translation ? tgmv0 : InvalidMv;
        Av1Mv tgmv1 = ref1 > 0 ? GetGmv2d(_fh.GlobalMotion[ref1 - 1], bx4, by4, bw4, bh4, _fh) : default;
        Av1Mv gmv1 = ref1 > 0 && _fh.GlobalMotion[ref1 - 1].Type > Av1WarpType.Translation ? tgmv1 : InvalidMv;

        bool haveNewMv = false, haveRowMvs = false, haveColMvs = false;
        int maxRows = 0, nRows = -1;
        if (by4 > tileRowStart4)
        {
            maxRows = Math.Min((by4 - tileRowStart4 + 1) >> 1, 2 + (bh4 > 1 ? 1 : 0));
            nRows = ScanRow(mvStack, ref cnt, ref0, ref1, gmv0, gmv1, bx4, by4 - 1, bw4, w4, maxRows, bw4 >= 16 ? 4 : 1, ref haveNewMv, ref haveRowMvs);
        }

        int maxCols = 0, nCols = -1;
        if (bx4 > tileColStart4)
        {
            maxCols = Math.Min((bx4 - tileColStart4 + 1) >> 1, 2 + (bw4 > 1 ? 1 : 0));
            nCols = ScanCol(mvStack, ref cnt, ref0, ref1, gmv0, gmv1, bx4 - 1, by4, bh4, h4, maxCols, bh4 >= 16 ? 4 : 1, ref haveNewMv, ref haveColMvs);
        }

        if (nRows != -1 && hasTopRight && Math.Max(bw4, bh4) <= 16 && bx4 + bw4 < Math.Min(tileColEnd4, _bw4))
            AddSpatialCandidate(mvStack, ref cnt, 4, _blocks[((by4 - 1) * _bw4) + bx4 + bw4], ref0, ref1, gmv0, gmv1, ref haveNewMv, ref haveRowMvs);

        int nearestMatch = (haveColMvs ? 1 : 0) + (haveRowMvs ? 1 : 0);
        int nearestCnt = cnt;
        for (int n = 0; n < nearestCnt; n++)
            mvStack[n].Weight += 640;

        int globalMvCtx = _fh.UseRefFrameMvs ? 1 : 0;
        if (_useRefFrameMvs)
        {
            int by8 = by4 >> 1, bx8 = bx4 >> 1;
            int stepH = bw4 >= 16 ? 2 : 1, stepV = bh4 >= 16 ? 2 : 1;
            int w8 = Math.Min((w4 + 1) >> 1, 8), h8 = Math.Min((h4 + 1) >> 1, 8);
            int te8 = Math.Min(tileRowEnd4, _bh4) >> 1;
            int tc8End = Math.Min(tileColEnd4, _bw4) >> 1;
            int tc8Start = tileColStart4 >> 1;
            for (int y = 0; y < h8; y += stepV)
            {
                for (int x = 0; x < w8; x += stepH)
                {
                    if (by8 + y < _bh8 && bx8 + x < _bw8)
                    {
                        bool first = x == 0 && y == 0;
                        AddTemporalCandidate(mvStack, ref cnt, _rpProj[((by8 + y) * _bw8) + bx8 + x], ref0, ref1, first, ref globalMvCtx, tgmv0);
                    }
                }
            }
            if (Math.Min(bw4, bh4) >= 2 && Math.Max(bw4, bh4) < 16)
            {
                int bh8 = bh4 >> 1, bw8 = bw4 >> 1;
                bool hasBottom = by8 + bh8 < Math.Min(te8, (by8 & ~7) + 8) && by8 + bh8 < _bh8;
                if (hasBottom && bx8 - 1 >= Math.Max(tc8Start, bx8 & ~7))
                    AddTemporalCandidate(mvStack, ref cnt, _rpProj[((by8 + bh8) * _bw8) + bx8 - 1], ref0, ref1, false, ref globalMvCtx, tgmv0);
                if (bx8 + bw8 < Math.Min(tc8End, (bx8 & ~7) + 8) && bx8 + bw8 < _bw8)
                {
                    if (hasBottom)
                        AddTemporalCandidate(mvStack, ref cnt, _rpProj[((by8 + bh8) * _bw8) + bx8 + bw8], ref0, ref1, false, ref globalMvCtx, tgmv0);
                    if (by8 + bh8 - 1 < Math.Min(te8, (by8 & ~7) + 8) && by8 + bh8 - 1 < _bh8)
                        AddTemporalCandidate(mvStack, ref cnt, _rpProj[((by8 + bh8 - 1) * _bw8) + bx8 + bw8], ref0, ref1, false, ref globalMvCtx, tgmv0);
                }
            }
        }

        bool dummy = false;
        if (nRows != -1 && nCols != -1)
        {
            if (by4 > 0 && bx4 > 0)
                AddSpatialCandidate(mvStack, ref cnt, 4, _blocks[((by4 - 1) * _bw4) + bx4 - 1], ref0, ref1, gmv0, gmv1, ref dummy, ref haveRowMvs);
        }

        for (int n = 2; n <= 3; n++)
        {
            if (nRows != -1 && n > nRows && n <= maxRows)
            {
                int sy = by4 - (2 * n) + 1;
                if (sy >= 0)
                    nRows += ScanRow(mvStack, ref cnt, ref0, ref1, gmv0, gmv1, bx4 | 1, sy | 1, bw4, w4, 1 + maxRows - n, bw4 >= 16 ? 4 : 2, ref dummy, ref haveRowMvs);
            }
            if (nCols != -1 && n > nCols && n <= maxCols)
            {
                int sx = bx4 - (2 * n) + 1;
                if (sx >= 0)
                    nCols += ScanCol(mvStack, ref cnt, ref0, ref1, gmv0, gmv1, sx | 1, by4 | 1, bh4, h4, 1 + maxCols - n, bh4 >= 16 ? 4 : 2, ref dummy, ref haveColMvs);
            }
        }

        int refMatchCount = (haveColMvs ? 1 : 0) + (haveRowMvs ? 1 : 0);
        int refMvCtx, newMvCtx;
        switch (nearestMatch)
        {
            case 0:
                refMvCtx = Math.Min(2, refMatchCount);
                newMvCtx = refMatchCount > 0 ? 1 : 0;
                break;
            case 1:
                refMvCtx = Math.Min(refMatchCount * 3, 4);
                newMvCtx = 3 - (haveNewMv ? 1 : 0);
                break;
            default:
                refMvCtx = 5;
                newMvCtx = 5 - (haveNewMv ? 1 : 0);
                break;
        }

        StableSortDesc(mvStack, 0, nearestCnt);
        StableSortDesc(mvStack, nearestCnt, cnt);

        int leftLim = -(bx4 + bw4 + 4) * 32;
        int rightLim = (_bw4 - bx4 + 4) * 32;
        int topLim = -(by4 + bh4 + 4) * 32;
        int bottomLim = (_bh4 - by4 + 4) * 32;

        if (ref1 > 0)
        {
            if (cnt < 2)
                FillCompoundExtended(mvStack, ref cnt, ref0, ref1, nRows != -1, nCols != -1, bx4, by4, Math.Min(w4, h4), tgmv0, tgmv1);
            for (int n = 0; n < cnt; n++)
            {
                mvStack[n].Mv0.X = (short)Math.Clamp(mvStack[n].Mv0.X, leftLim, rightLim);
                mvStack[n].Mv0.Y = (short)Math.Clamp(mvStack[n].Mv0.Y, topLim, bottomLim);
                mvStack[n].Mv1.X = (short)Math.Clamp(mvStack[n].Mv1.X, leftLim, rightLim);
                mvStack[n].Mv1.Y = (short)Math.Clamp(mvStack[n].Mv1.Y, topLim, bottomLim);
            }
            ctx = (refMvCtx >> 1) switch
            {
                0 => Math.Min(newMvCtx, 1),
                1 => 1 + Math.Min(newMvCtx, 3),
                _ => Math.Clamp(3 + newMvCtx, 4, 7)
            };
            return;
        }

        if (cnt < 2 && ref0 > 0)
        {
            int sign = _signBias[ref0 - 1];
            int sz4 = Math.Min(w4, h4);
            if (nRows != -1)
            {
                for (int x = 0; x < sz4 && cnt < 2;)
                {
                    ref readonly Av1RefMvBlock cb = ref _blocks[((by4 - 1) * _bw4) + bx4 + x];
                    AddSingleExtended(mvStack, ref cnt, cb, sign);
                    x += Av1Tables.BlockDimensions[(cb.BlockSize * 4) + 0];
                }
            }
            if (nCols != -1)
            {
                for (int y = 0; y < sz4 && cnt < 2;)
                {
                    ref readonly Av1RefMvBlock cb = ref _blocks[((by4 + y) * _bw4) + bx4 - 1];
                    AddSingleExtended(mvStack, ref cnt, cb, sign);
                    y += Av1Tables.BlockDimensions[(cb.BlockSize * 4) + 1];
                }
            }
        }

        for (int n = 0; n < cnt; n++)
        {
            mvStack[n].Mv0.X = (short)Math.Clamp(mvStack[n].Mv0.X, leftLim, rightLim);
            mvStack[n].Mv0.Y = (short)Math.Clamp(mvStack[n].Mv0.Y, topLim, bottomLim);
        }
        for (int n = cnt; n < 2; n++)
            mvStack[n].Mv0 = tgmv0;

        ctx = (refMvCtx << 4) | (globalMvCtx << 3) | newMvCtx;
    }

    private void AddSpatialCandidate(
        Span<Av1RefMvCandidate> mvStack,
        ref int cnt,
        int weight,
        in Av1RefMvBlock b,
        sbyte ref0,
        sbyte ref1,
        Av1Mv gmv0,
        Av1Mv gmv1,
        ref bool haveNewMvMatch,
        ref bool haveRefMvMatch)
    {
        if (!b.IsValid) return;

        if (ref1 == -1)
        {
            for (int n = 0; n < 2; n++)
            {
                sbyte br = n == 0 ? b.Ref0 : b.Ref1;
                if (br != ref0) continue;
                Av1Mv raw = n == 0 ? b.Mv0 : b.Mv1;
                bool useGmv = (b.Flags & 1) != 0 && (gmv0.Y != InvalidMvComp || gmv0.X != InvalidMvComp);
                Av1Mv cand = useGmv ? gmv0 : raw;
                haveRefMvMatch = true;
                haveNewMvMatch |= (b.Flags & 2) != 0;
                for (int m = 0; m < cnt; m++)
                {
                    if (mvStack[m].Mv0.Equals(cand))
                    {
                        mvStack[m].Weight += weight;
                        return;
                    }
                }
                if (cnt < 8)
                {
                    mvStack[cnt].Mv0 = cand;
                    mvStack[cnt].Weight = weight;
                    cnt++;
                }
                return;
            }
        }
        else if (b.MatchesRefPair(ref0, ref1))
        {
            bool useGmv0 = (b.Flags & 1) != 0 && (gmv0.Y != InvalidMvComp || gmv0.X != InvalidMvComp);
            bool useGmv1 = (b.Flags & 1) != 0 && (gmv1.Y != InvalidMvComp || gmv1.X != InvalidMvComp);
            Av1Mv c0 = useGmv0 ? gmv0 : b.Mv0;
            Av1Mv c1 = useGmv1 ? gmv1 : b.Mv1;
            haveRefMvMatch = true;
            haveNewMvMatch |= (b.Flags & 2) != 0;
            for (int m = 0; m < cnt; m++)
            {
                if (mvStack[m].Mv0.Equals(c0) && mvStack[m].Mv1.Equals(c1))
                {
                    mvStack[m].Weight += weight;
                    return;
                }
            }
            if (cnt < 8)
            {
                mvStack[cnt].Mv0 = c0;
                mvStack[cnt].Mv1 = c1;
                mvStack[cnt].Weight = weight;
                cnt++;
            }
        }
    }

    private unsafe int ScanRow(
        Span<Av1RefMvCandidate> mvStack,
        ref int cnt,
        sbyte ref0,
        sbyte ref1,
        Av1Mv gmv0,
        Av1Mv gmv1,
        int startX,
        int y,
        int bw4,
        int w4,
        int maxRows,
        int step,
        ref bool haveNewMv,
        ref bool haveRefMv)
    {
        if (startX >= _bw4 || y < 0 || y >= _bh4) return 1;
        fixed (Av1RefMvBlock* pBase = _blocks)
        {
            Av1RefMvBlock* rowPtr = pBase + (y * _bw4);
            ref readonly Av1RefMvBlock first = ref rowPtr[startX];
            int candBw4 = Av1Tables.BlockDimensions[(first.BlockSize * 4) + 0];
            int candBh4 = Av1Tables.BlockDimensions[(first.BlockSize * 4) + 1];
            int len = Math.Max(step, Math.Min(bw4, candBw4));

            if (bw4 <= candBw4)
            {
                int weight = bw4 == 1 ? 2 : Math.Max(2, Math.Min(2 * maxRows, candBh4));
                AddSpatialCandidate(mvStack, ref cnt, len * weight, first, ref0, ref1, gmv0, gmv1, ref haveNewMv, ref haveRefMv);
                return weight >> 1;
            }

            int x = 0;
            while (true)
            {
                int cx = startX + x;
                if (cx >= _bw4) cx = _bw4 - 1;
                AddSpatialCandidate(mvStack, ref cnt, len * 2, rowPtr[cx], ref0, ref1, gmv0, gmv1, ref haveNewMv, ref haveRefMv);
                x += len;
                if (x >= w4 || startX + x >= _bw4) return 1;
                int nbw = Av1Tables.BlockDimensions[(rowPtr[startX + x].BlockSize * 4) + 0];
                len = Math.Max(step, nbw);
            }
        }
    }

    private unsafe int ScanCol(
        Span<Av1RefMvCandidate> mvStack,
        ref int cnt,
        sbyte ref0,
        sbyte ref1,
        Av1Mv gmv0,
        Av1Mv gmv1,
        int x,
        int startY,
        int bh4,
        int h4,
        int maxCols,
        int step,
        ref bool haveNewMv,
        ref bool haveRefMv)
    {
        if (startY >= _bh4 || x < 0 || x >= _bw4) return 1;
        fixed (Av1RefMvBlock* pBase = _blocks)
        {
            int bw4 = _bw4;
            Av1RefMvBlock* colPtr = pBase + x;
            ref readonly Av1RefMvBlock first = ref colPtr[startY * bw4];
            int candBw4 = Av1Tables.BlockDimensions[(first.BlockSize * 4) + 0];
            int candBh4 = Av1Tables.BlockDimensions[(first.BlockSize * 4) + 1];
            int len = Math.Max(step, Math.Min(bh4, candBh4));

            if (bh4 <= candBh4)
            {
                int weight = bh4 == 1 ? 2 : Math.Max(2, Math.Min(2 * maxCols, candBw4));
                AddSpatialCandidate(mvStack, ref cnt, len * weight, first, ref0, ref1, gmv0, gmv1, ref haveNewMv, ref haveRefMv);
                return weight >> 1;
            }

            int y = 0;
            while (true)
            {
                int cy = startY + y;
                if (cy >= _bh4) cy = _bh4 - 1;
                AddSpatialCandidate(mvStack, ref cnt, len * 2, colPtr[cy * bw4], ref0, ref1, gmv0, gmv1, ref haveNewMv, ref haveRefMv);
                y += len;
                if (y >= h4 || startY + y >= _bh4) return 1;
                int nbh = Av1Tables.BlockDimensions[(colPtr[(startY + y) * bw4].BlockSize * 4) + 1];
                len = Math.Max(step, nbh);
            }
        }
    }

    private void AddTemporalCandidate(
        Span<Av1RefMvCandidate> mvStack,
        ref int cnt,
        in Av1TemporalMv rb,
        sbyte ref0,
        sbyte ref1,
        bool updateGlobalMvCtx,
        ref int globalMvCtx,
        Av1Mv tgmv0)
    {
        if (rb.Mv.Y == InvalidMvComp && rb.Mv.X == InvalidMvComp) return;
        if (rb.Ref <= 0) return;

        Av1Mv mv0 = ProjectMv(rb.Mv, _pocDiff[ref0 - 1], rb.Ref);
        FixMvPrecision(_fh, ref mv0);

        if (ref1 == -1)
        {
            if (updateGlobalMvCtx)
                globalMvCtx = (Math.Abs(mv0.X - tgmv0.X) | Math.Abs(mv0.Y - tgmv0.Y)) >= 16 ? 1 : 0;
            for (int m = 0; m < cnt; m++)
            {
                if (mvStack[m].Mv0.Equals(mv0))
                {
                    mvStack[m].Weight += 2;
                    return;
                }
            }
            if (cnt < 8)
            {
                mvStack[cnt].Mv0 = mv0;
                mvStack[cnt].Weight = 2;
                cnt++;
            }
        }
        else
        {
            Av1Mv mv1 = ProjectMv(rb.Mv, _pocDiff[ref1 - 1], rb.Ref);
            FixMvPrecision(_fh, ref mv1);
            for (int m = 0; m < cnt; m++)
            {
                if (mvStack[m].Mv0.Equals(mv0) && mvStack[m].Mv1.Equals(mv1))
                {
                    mvStack[m].Weight += 2;
                    return;
                }
            }
            if (cnt < 8)
            {
                mvStack[cnt].Mv0 = mv0;
                mvStack[cnt].Mv1 = mv1;
                mvStack[cnt].Weight = 2;
                cnt++;
            }
        }
    }

    private void AddSingleExtended(Span<Av1RefMvCandidate> mvStack, ref int cnt, in Av1RefMvBlock cb, int sign)
    {
        for (int n = 0; n < 2; n++)
        {
            int candRef = n == 0 ? cb.Ref0 : cb.Ref1;
            if (candRef <= 0) break;
            Av1Mv cand = n == 0 ? cb.Mv0 : cb.Mv1;
            if ((sign ^ _signBias[candRef - 1]) != 0)
            {
                cand.Y = (short)-cand.Y;
                cand.X = (short)-cand.X;
            }
            bool dup = false;
            for (int m = 0; m < cnt; m++)
                if (mvStack[m].Mv0.Equals(cand)) { dup = true; break; }
            if (!dup)
            {
                mvStack[cnt].Mv0 = cand;
                mvStack[cnt].Weight = 2;
                cnt++;
            }
        }
    }

    private static void StableSortDesc(Span<Av1RefMvCandidate> arr, int start, int end)
    {
        int len = end;
        while (len > start)
        {
            int last = start;
            for (int n = start + 1; n < len; n++)
            {
                if (arr[n - 1].Weight < arr[n].Weight)
                {
                    (arr[n - 1], arr[n]) = (arr[n], arr[n - 1]);
                    last = n;
                }
            }
            len = last;
        }
    }
}
