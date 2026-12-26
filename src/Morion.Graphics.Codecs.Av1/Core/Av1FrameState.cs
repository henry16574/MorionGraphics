namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 單一 4×4 區塊的 IntraBC 位移向量與區塊資訊（對標 <c>dav1d refmvs_block</c>）。</summary>
internal struct Av1IntraBcBlockInfo
{
    public Av1Mv Mv;
    public byte BlockSize;
    public sbyte Ref; // 0 = Intra/IntraBC, -1 = unset
}

/// <summary>AV1 幀層級解碼狀態與 4×4 中繼資料網格（包裹帶 padding 的 <see cref="Av1FrameBuffer{TPixel}"/>）。</summary>
internal sealed class Av1FrameState<TPixel> : IDisposable where TPixel : unmanaged
{
    public readonly Av1SequenceHeader Seq;
    public readonly Av1FrameHeader Fh;
    public readonly int Width;
    public readonly int UpscaledWidth;
    public readonly int Height;
    public readonly int Bw4;
    public readonly int Bh4;
    public readonly int SbShift;
    public readonly int SbStep;
    public readonly int Sbw;
    public readonly int Sbh;
    public readonly int Sb128W;
    public readonly int Sb128H;
    public readonly int SrSb128W;
    public readonly int SubX;
    public readonly int SubY;
    public readonly bool IsMono;
    public readonly int MaxSample;

    private Av1FrameBuffer<TPixel>? _frameBuffer;
    private bool _ownsFrameBuffer = true;

    private static readonly byte[,] EmptyJntWeights = new byte[0, 0];

    // Inter reference state (allocated only on Inter/Switch frames)
    public readonly Av1ReferenceSlot?[] RefSlots;
    public readonly Av1RefScale[] RefScale;
    public readonly bool[] GmvWarpAllowed;
    public readonly byte[,] JntWeights;
    public readonly int[] SavedRefOrderHint;
    public readonly Av1RefMvsFrame? RefMvs;
    public readonly byte[]? PrevSegMap;
    public readonly Av1WarpParams[] GlobalMotion;
    public readonly Av1CdfContext? InCdf;
    public Av1CdfContext? OutCdf { get; private set; }
    public Av1CdfContext? DetachOutCdf()
    {
        Av1CdfContext? c = OutCdf;
        OutCdf = null;
        return c;
    }

    // 4x4 block metadata for LoopFilter, CDEF, and Segmentation
    public readonly byte[] SegMap;          // [Bh4 * Bw4]
    public readonly byte[] SkipMap;         // [Bh4 * Bw4] (1 if skipped)
    public readonly byte[] TxLpfY;          // [Bh4 * Bw4] (log2 min(tx, 16) for Y) -> 0=4, 1=8, 2=16
    public readonly byte[] TxLpfUv;         // [Bh4 * Bw4] (log2 min(uvtx, 8) for UV) -> 0=4, 1=8
    public readonly byte[] LfLevelY;        // [Bh4 * Bw4 * 2] (V, H)
    public readonly byte[] LfLevelU;        // [Cbh4 * Cbw4]
    public readonly byte[] LfLevelV;        // [Cbh4 * Cbw4]
    public readonly byte[] LfMaskYV;        // [Bh4 * Bw4] (0/4/8/16 tap width on vertical edge left of block)
    public readonly byte[] LfMaskYH;        // [Bh4 * Bw4] (0/4/8/16 tap width on horizontal edge above block)
    public readonly byte[] LfMaskUvV;       // [Cbh4 * Cbw4] (0/4/6 tap width on vertical edge)
    public readonly byte[] LfMaskUvH;       // [Cbh4 * Cbh4] (0/4/6 tap width on horizontal edge)
    public readonly sbyte[] CdefIdx;        // [Sb128H * Sb128W * 4] (per 64x64 unit)
    public readonly Av1RestorationUnit[] LrUnits; // [3 * SrSb128W * Sb128H * 4]
    public readonly byte RestorePlanes;

    // Frame-level dequant table [8 segments * 3 planes * 2 (dc, ac)]
    public readonly ushort[] FrameDq;

    // Frame-level loop filter level table [8 segs * 8 refFrames * 4 planeDirs * 2 modeDeltas]
    public const int LfLvlLength = 8 * 8 * 4 * 2;
    public readonly byte[] FrameLfLvl;
    public readonly int[] TileCols4;
    public readonly int[] TileRows4;

    public Av1FrameState(
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? dpbSlots = null,
        Av1CdfContext? inCdf = null)
    {
        Seq = seq;
        Fh = fh;
        Width = fh.FrameWidth;
        UpscaledWidth = fh.UpscaledWidth;
        Height = fh.FrameHeight;
        Bw4 = (Width + 7) >> 3 << 1;
        Bh4 = (Height + 7) >> 3 << 1;
        SbShift = seq.Use128x128Superblock ? 5 : 4;
        SbStep = 1 << SbShift;
        Sbw = (Bw4 + SbStep - 1) >> SbShift;
        Sbh = (Bh4 + SbStep - 1) >> SbShift;
        Sb128W = (Bw4 + 31) >> 5;
        Sb128H = (Bh4 + 31) >> 5;
        SrSb128W = (UpscaledWidth + 127) >> 7;
        IsMono = seq.Monochrome;
        SubX = IsMono ? 1 : seq.SubsamplingX;
        SubY = IsMono ? 1 : seq.SubsamplingY;
        MaxSample = (1 << seq.BitDepth) - 1;

        int alignedW = Math.Max(Bw4 * 4, (Width + 127) & ~127);
        int alignedH = Math.Max(Bh4 * 4, (Height + 127) & ~127);
        _frameBuffer = new Av1FrameBuffer<TPixel>(Width, UpscaledWidth, Height, SubX, SubY, seq.BitDepth, IsMono, alignedW, alignedH);

        InCdf = inCdf;
        OutCdf = fh.RefreshContext ? Av1CdfContext.Rent(fh.BaseQIdx, initialize: false) : null;

        if (fh.IsInterOrSwitch)
        {
            RefSlots = new Av1ReferenceSlot?[7];
            RefScale = new Av1RefScale[7];
            GmvWarpAllowed = new bool[7];
            JntWeights = fh.ReferenceSelect ? new byte[7, 7] : EmptyJntWeights;
            SavedRefOrderHint = new int[7];
            GlobalMotion = new Av1WarpParams[7];
        }
        else
        {
            RefSlots = [];
            RefScale = [];
            GmvWarpAllowed = [];
            JntWeights = EmptyJntWeights;
            SavedRefOrderHint = [];
            GlobalMotion = [];
        }

        if (fh.IsInterOrSwitch && dpbSlots is not null)
        {
            for (int i = 0; i < 7; i++)
            {
                int slotIdx = fh.RefFrameIdx[i];
                Av1ReferenceSlot? r = (uint)slotIdx < 8 ? dpbSlots[slotIdx] : null;
                RefSlots[i] = r;
                if (r is null) continue;
                SavedRefOrderHint[i] = r.OrderHint;

                if (r.Width != Width || r.Height != Height)
                {
                    // AV1 §6.8.6 reference scale bounds: 1/2 <= frame/ref <= 16 (and non-zero)
                    if (r.Width <= 0 || r.Height <= 0 ||
                        2L * Width < r.Width || Width > 16L * r.Width ||
                        2L * Height < r.Height || Height > 16L * r.Height)
                    {
                        RefSlots[i] = null;
                        continue;
                    }
                    int sx = (int)((((long)r.Width << Av1Constants.RefScaleShift) + (Width >> 1)) / Width);
                    int sy = (int)((((long)r.Height << Av1Constants.RefScaleShift) + (Height >> 1)) / Height);
                    RefScale[i] = new Av1RefScale
                    {
                        ScaleX = sx,
                        ScaleY = sy,
                        StepX = (sx + 8) >> 4,
                        StepY = (sy + 8) >> 4
                    };
                }

                GlobalMotion[i] = fh.GlobalMotion[i];
                GmvWarpAllowed[i] = GlobalMotion[i].Type > Av1WarpType.Translation &&
                                    !fh.ForceIntegerMv &&
                                    !RefScale[i].IsScaled &&
                                    Av1WarpMotion.TryGetShearParams(ref GlobalMotion[i]);
            }

            if (fh.ReferenceSelect)
                ComputeJntWeights(seq, fh);

            if (fh.PrimaryRefFrame != Av1Constants.PrimaryRefNone)
            {
                Av1ReferenceSlot? pri = RefSlots[fh.PrimaryRefFrame];
                if (pri?.SavedSegMap is not null && pri.FrameHeader.MiCols == Bw4 && pri.FrameHeader.MiRows == Bh4)
                    PrevSegMap = pri.SavedSegMap;
            }
        }

        if (fh.IsInterOrSwitch || fh.AllowIntraBc)
            RefMvs = new Av1RefMvsFrame(seq, fh, Bw4, Bh4, fh.IsInterOrSwitch ? RefSlots : null, deferBlocksClear: true);

        int nBlocks = Bw4 * Bh4;
        int cbw4 = (Bw4 + SubX) >> SubX;
        int cbh4 = (Bh4 + SubY) >> SubY;
        int nCBlocks = Math.Max(1, cbw4 * cbh4);
        int cdefLen = Sb128H * Sb128W * 4;
        int lrLen = 3 * SrSb128W * Sb128H * 4;

        SegMap = Av1PinnedPool<byte>.Rent(nBlocks);
        SkipMap = Av1PinnedPool<byte>.Rent(nBlocks);
        TxLpfY = Av1PinnedPool<byte>.Rent(nBlocks);
        TxLpfUv = Av1PinnedPool<byte>.Rent(nBlocks);
        LfLevelY = Av1PinnedPool<byte>.Rent(nBlocks * 2);
        LfLevelU = Av1PinnedPool<byte>.Rent(nCBlocks);
        LfLevelV = Av1PinnedPool<byte>.Rent(nCBlocks);
        LfMaskYV = Av1PinnedPool<byte>.Rent(nBlocks);
        LfMaskYH = Av1PinnedPool<byte>.Rent(nBlocks);
        LfMaskUvV = Av1PinnedPool<byte>.Rent(nCBlocks);
        LfMaskUvH = Av1PinnedPool<byte>.Rent(nCBlocks);
        Av1FrameStatePool.InitFrameMetadataParallel(
            LfMaskYV, LfMaskYH, LfMaskUvV, LfMaskUvH, nBlocks, nCBlocks,
            RefMvs?.RawBlocks, RefMvs is not null ? nBlocks : 0);
        CdefIdx = Av1PinnedPool<sbyte>.Rent(cdefLen);
        CdefIdx.AsSpan(0, cdefLen).Fill(-1);
        LrUnits = Av1PinnedPool<Av1RestorationUnit>.Rent(lrLen);
        LrUnits.AsSpan(0, lrLen).Clear();
        RestorePlanes = (byte)(
            (fh.RestorationType[0] != Av1RestorationType.None ? 1 : 0) |
            (fh.RestorationType[1] != Av1RestorationType.None ? 2 : 0) |
            (fh.RestorationType[2] != Av1RestorationType.None ? 4 : 0));

        TileCols4 = Av1PinnedPool<int>.Rent(fh.TileCols + 1);
        for (int i = 0; i <= fh.TileCols; i++) TileCols4[i] = Math.Min(fh.TileColStartSb[i] << SbShift, Bw4);
        TileRows4 = Av1PinnedPool<int>.Rent(fh.TileRows + 1);
        for (int i = 0; i <= fh.TileRows; i++) TileRows4[i] = Math.Min(fh.TileRowStartSb[i] << SbShift, Bh4);

        FrameDq = Av1PinnedPool<ushort>.Rent(8 * 3 * 2);
        FrameLfLvl = Av1PinnedPool<byte>.Rent(LfLvlLength);
        InitQuantTables(seq, fh, fh.BaseQIdx, FrameDq);
        CalcLfValues(fh, [0, 0, 0, 0], FrameLfLvl);
    }

    private void ComputeJntWeights(Av1SequenceHeader seq, Av1FrameHeader fh)
    {
        int ohBits = seq.OrderHintBits;
        int curPoc = fh.OrderHint;
        ReadOnlySpan<byte> qd0 = [2, 2, 2];
        ReadOnlySpan<byte> qd1 = [3, 5, 7];
        ReadOnlySpan<byte> lut = [9, 7, 11, 5, 12, 4, 13, 3];

        for (int i = 0; i < 7; i++)
        {
            if (RefSlots[i] is null) continue;
            int r0Poc = RefSlots[i]!.OrderHint;
            for (int j = i + 1; j < 7; j++)
            {
                if (RefSlots[j] is null) continue;
                int r1Poc = RefSlots[j]!.OrderHint;
                int d1 = Math.Min(Math.Abs(Av1Constants.GetRelativeDist(r0Poc, curPoc, ohBits)), 31);
                int d0 = Math.Min(Math.Abs(Av1Constants.GetRelativeDist(r1Poc, curPoc, ohBits)), 31);
                int order = d0 <= d1 ? 1 : 0;
                int k = 0;
                for (; k < 3; k++)
                {
                    int c0 = order == 0 ? qd0[k] : qd1[k];
                    int c1 = order == 0 ? qd1[k] : qd0[k];
                    int d0c0 = d0 * c0;
                    int d1c1 = d1 * c1;
                    if ((d0 > d1 && d0c0 < d1c1) || (d0 <= d1 && d0c0 > d1c1)) break;
                }
                JntWeights[i, j] = lut[(k * 2) + order];
            }
        }
    }

    public Av1FrameBuffer<TPixel> FrameBuffer => _frameBuffer ?? throw new ObjectDisposedException(nameof(Av1FrameState<TPixel>));
    public Av1PlaneBuffer<TPixel> PlaneY => FrameBuffer.PlaneY;
    public Av1PlaneBuffer<TPixel>? PlaneU => FrameBuffer.PlaneU;
    public Av1PlaneBuffer<TPixel>? PlaneV => FrameBuffer.PlaneV;

    public void ReplaceFrameBuffer(Av1FrameBuffer<TPixel> next)
    {
        if (_ownsFrameBuffer) _frameBuffer?.Dispose();
        _frameBuffer = next;
        _ownsFrameBuffer = true;
    }

    public Av1FrameBuffer<TPixel> DetachFrameBuffer()
    {
        Av1FrameBuffer<TPixel> buf = FrameBuffer;
        _ownsFrameBuffer = false;
        return buf;
    }

    public static int GetLfIndex(int segId, int refFrame, int planeDir, int modeDeltaIdx) =>
        ((((segId * 8) + refFrame) * 4) + planeDir) * 2 + modeDeltaIdx;

    public static void InitQuantTables(Av1SequenceHeader seq, Av1FrameHeader fh, int qIdx, Span<ushort> dq)
    {
        int bpcIdx = seq.BitDepth switch { 8 => 0, 10 => 1, _ => 2 };
        int tblBase = bpcIdx * 512;
        ReadOnlySpan<ushort> tbl = Av1Tables.DequantTable;
        int nSeg = fh.SegEnabled ? 8 : 1;
        for (int i = 0; i < nSeg; i++)
        {
            int yac = Math.Clamp(qIdx + (fh.SegEnabled ? fh.SegData[i].DeltaQ : 0), 0, 255);
            int ydc = Math.Clamp(yac + fh.DeltaQYDc, 0, 255);
            int uac = Math.Clamp(yac + fh.DeltaQUAc, 0, 255);
            int udc = Math.Clamp(yac + fh.DeltaQUDc, 0, 255);
            int vac = Math.Clamp(yac + fh.DeltaQVAc, 0, 255);
            int vdc = Math.Clamp(yac + fh.DeltaQVDc, 0, 255);
            int o = i * 6;
            dq[o + 0] = tbl[tblBase + (ydc * 2)];
            dq[o + 1] = tbl[tblBase + (yac * 2) + 1];
            dq[o + 2] = tbl[tblBase + (udc * 2)];
            dq[o + 3] = tbl[tblBase + (uac * 2) + 1];
            dq[o + 4] = tbl[tblBase + (vdc * 2)];
            dq[o + 5] = tbl[tblBase + (vac * 2) + 1];
        }
    }

    public static byte ComputeFilterLevel(
        Av1FrameHeader fh,
        int segId,
        ReadOnlySpan<sbyte> deltaLf,
        int planeDir,
        int refFrame = Av1Constants.IntraFrame,
        int modeDeltaIdx = 0)
    {
        if (fh.LfLevel[0] == 0 && fh.LfLevel[1] == 0)
            return 0;

        int baseLvl = fh.LfLevel[planeDir];
        // AV1 §7.14.3 / dav1d calc_lf_value_chroma: chroma planes with base level 0 stay 0;
        // luma planes still apply delta_lf / seg_delta / mode_ref_deltas when either Y level is non-zero.
        if (planeDir >= 2 && baseLvl == 0)
            return 0;

        int dlf = deltaLf[fh.DeltaLfMulti ? planeDir : 0];
        int lvl = Math.Clamp(baseLvl + dlf, 0, Av1Constants.MaxLoopFilter);

        if (fh.SegEnabled)
        {
            int segDelta = planeDir switch
            {
                0 => fh.SegData[segId].DeltaLfYV,
                1 => fh.SegData[segId].DeltaLfYH,
                2 => fh.SegData[segId].DeltaLfU,
                _ => fh.SegData[segId].DeltaLfV
            };
            lvl = Math.Clamp(lvl + segDelta, 0, Av1Constants.MaxLoopFilter);
        }

        if (fh.LfDeltaEnabled)
        {
            int shift = lvl >= 32 ? 1 : 0;
            int refIdx = Math.Clamp(refFrame, 0, 7);
            int delta = fh.LfRefDeltas[refIdx];
            if (refFrame != Av1Constants.IntraFrame)
            {
                int mIdx = Math.Clamp(modeDeltaIdx, 0, 1);
                delta += fh.LfModeDeltas[mIdx];
            }
            lvl = Math.Clamp(lvl + (delta << shift), 0, Av1Constants.MaxLoopFilter);
        }

        return (byte)lvl;
    }

    public static void CalcLfValues(
        Av1FrameHeader fh,
        ReadOnlySpan<sbyte> deltaLf,
        Span<byte> outLvl)
    {
        int nSeg = fh.SegEnabled ? 8 : 1;
        if (fh.LfLevel[0] == 0 && fh.LfLevel[1] == 0)
        {
            outLvl.Slice(0, nSeg * 8 * 4 * 2).Clear();
            return;
        }
        for (int s = 0; s < nSeg; s++)
        {
            for (int r = 0; r < 8; r++)
            {
                for (int p = 0; p < 4; p++)
                {
                    outLvl[GetLfIndex(s, r, p, 0)] = ComputeFilterLevel(fh, s, deltaLf, p, r, modeDeltaIdx: 0);
                    outLvl[GetLfIndex(s, r, p, 1)] = ComputeFilterLevel(fh, s, deltaLf, p, r, modeDeltaIdx: 1);
                }
            }
        }
    }

    public int GetLrUnitIndex(int plane, int sb128x, int sb128y, int unitIdx) =>
        (((plane * SrSb128W * Sb128H) + (sb128y * SrSb128W) + sb128x) * 4) + unitIdx;

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsFrameBuffer) _frameBuffer?.Dispose();
        _frameBuffer = null;
        OutCdf?.Dispose();
        OutCdf = null;
        RefMvs?.Dispose();
        Av1PinnedPool<byte>.Return(SegMap);
        Av1PinnedPool<byte>.Return(SkipMap);
        Av1PinnedPool<byte>.Return(TxLpfY);
        Av1PinnedPool<byte>.Return(TxLpfUv);
        Av1PinnedPool<byte>.Return(LfLevelY);
        Av1PinnedPool<byte>.Return(LfLevelU);
        Av1PinnedPool<byte>.Return(LfLevelV);
        Av1PinnedPool<byte>.Return(LfMaskYV);
        Av1PinnedPool<byte>.Return(LfMaskYH);
        Av1PinnedPool<byte>.Return(LfMaskUvV);
        Av1PinnedPool<byte>.Return(LfMaskUvH);
        Av1PinnedPool<sbyte>.Return(CdefIdx);
        Av1PinnedPool<Av1RestorationUnit>.Return(LrUnits);
        Av1PinnedPool<int>.Return(TileCols4);
        Av1PinnedPool<int>.Return(TileRows4);
        Av1PinnedPool<ushort>.Return(FrameDq);
        Av1PinnedPool<byte>.Return(FrameLfLvl);
    }
}
