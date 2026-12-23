namespace Morion.Graphics.Codecs.Hevc.Core;

internal enum HevcPredMode : byte
{
    Inter = 0,
    Intra = 1,
    Skip = 2
}

/// <summary>HEVC 單一運動向量（1/4 亮度像素單位）。</summary>
internal readonly record struct HevcMv(int X, int Y)
{
    public static readonly HevcMv Zero = new(0, 0);
}

/// <summary>單一 CTU 之 SAO 參數（ITU-T H.265 §7.3.8.3）。</summary>
internal struct HevcSaoParams
{
    // typeIdx: 0=none, 1=BO, 2=EO0(horiz), 3=EO1(vert), 4=EO2(135°), 5=EO3(45°)
    public byte TypeIdxY, TypeIdxCb, TypeIdxCr;
    public short OffsetY0, OffsetY1, OffsetY2, OffsetY3;
    public short OffsetCb0, OffsetCb1, OffsetCb2, OffsetCb3;
    public short OffsetCr0, OffsetCr1, OffsetCr2, OffsetCr3;
    public byte BandPosY, BandPosCb, BandPosCr;
    public bool MergeLeft, MergeUp;

    public readonly int GetOffsetY(int i) => i switch { 0 => OffsetY0, 1 => OffsetY1, 2 => OffsetY2, _ => OffsetY3 };
    public readonly int GetOffsetCb(int i) => i switch { 0 => OffsetCb0, 1 => OffsetCb1, 2 => OffsetCb2, _ => OffsetCb3 };
    public readonly int GetOffsetCr(int i) => i switch { 0 => OffsetCr0, 1 => OffsetCr1, 2 => OffsetCr2, _ => OffsetCr3 };
}

/// <summary>單一 4×4 區塊之運動資訊（供 Merge/AMVP、TMVP 與去區塊濾波邊界強度 BS 計算）。</summary>
internal struct HevcMvField
{
    public HevcMv Mv0, Mv1;
    public sbyte RefIdx0, RefIdx1; // -1 = unused
    public byte PredFlag; // bit 0 = L0, bit 1 = L1
    public int Poc0, Poc1;

    public static HevcMvField Intra => new() { RefIdx0 = -1, RefIdx1 = -1, PredFlag = 0 };
}

/// <summary>
/// ITU-T H.265 解碼幀緩衝區（含 16-bit Y/Cb/Cr 像素平面、CU/PU/TU/MV/QP/SAO/邊界中繼資料）。
/// </summary>
internal sealed class HevcFrameBuffer : IDisposable
{
    private bool _isPooledIntra;
    public HevcSps Sps { get; }
    public int Width { get; }
    public int Height { get; }
    public int ChromaWidth { get; }
    public int ChromaHeight { get; }
    public int SubWidthC { get; }
    public int SubHeightC { get; }
    public int BitDepthLuma { get; }
    public int BitDepthChroma { get; }
    public int ChromaArrayType { get; }

    public int Poc { get; set; }
    public bool IsReferenced { get; set; }
    public bool IsLongTerm { get; set; }
    public bool OutputFlag { get; set; } = true;
    public bool HasBeenOutput { get; set; }

    // Luma & Chroma reconstructed sample planes (16-bit unsigned values 0..(1<<bd)-1 stored as ushort)
    public ushort[] PlaneY { get; }
    public ushort[] PlaneCb { get; }
    public ushort[] PlaneCr { get; }

    // 4x4 grid metadata (index = by4 * GridW4 + bx4)
    public int GridW4 { get; }
    public int GridH4 { get; }
    public byte[] IntraPredModeY { get; }
    public byte[] PredMode { get; } // HevcPredMode
    public byte[] SplitDepth { get; }
    public byte[] CuSkip { get; }
    public sbyte[] QpY { get; }
    public byte[] PcmFlag { get; }
    public byte[] TransquantBypass { get; }
    public byte[] CbfY { get; }
    public byte[] CbfCb { get; }
    public byte[] CbfCr { get; }
    public byte[] TuBoundaryV { get; } // 1 if left edge of 4x4 block is a TU boundary
    public byte[] TuBoundaryH { get; } // 1 if top edge of 4x4 block is a TU boundary
    public byte[] PuBoundaryV { get; } // 1 if left edge of 4x4 block is a PU boundary
    public byte[] PuBoundaryH { get; } // 1 if top edge of 4x4 block is a PU boundary
    public ushort[] SliceAddrRs { get; } // CTB slice start address for loop filter across slice check
    public HevcMvField[] MvFields { get; }

    // Per-CTU SAO params
    public int CtbsW { get; }
    public int CtbsH { get; }
    public HevcSaoParams[] SaoParams { get; }
    public ushort[] CtbSliceStart { get; }
    public ushort[] CtbTileId { get; }
    public byte[] CtbSaoLuma { get; }
    public byte[] CtbSaoChroma { get; }
    public byte[] CtbDeblockDisabled { get; }
    public sbyte[] CtbBetaOffDiv2 { get; }
    public sbyte[] CtbTcOffDiv2 { get; }
    public byte[] CtbFilterAcrossSlices { get; }

    // Reference picture lists for current slice (cached for TMVP)
    public HevcFrameBuffer?[] RefPicList0 { get; } = new HevcFrameBuffer?[16];
    public HevcFrameBuffer?[] RefPicList1 { get; } = new HevcFrameBuffer?[16];
    public int NumRefL0 { get; set; }
    public int NumRefL1 { get; set; }

    public HevcFrameBuffer(HevcSps sps)
    {
        Sps = sps;
        Width = sps.Width;
        Height = sps.Height;
        SubWidthC = sps.SubWidthC;
        SubHeightC = sps.SubHeightC;
        ChromaArrayType = sps.ChromaArrayType;
        ChromaWidth = ChromaArrayType == 0 ? 0 : (Width + SubWidthC - 1) / SubWidthC;
        ChromaHeight = ChromaArrayType == 0 ? 0 : (Height + SubHeightC - 1) / SubHeightC;
        BitDepthLuma = sps.BitDepthLuma;
        BitDepthChroma = sps.BitDepthChroma;

        PlaneY = new ushort[Width * Height];
        PlaneCb = ChromaArrayType == 0 ? [] : new ushort[ChromaWidth * ChromaHeight];
        PlaneCr = ChromaArrayType == 0 ? [] : new ushort[ChromaWidth * ChromaHeight];

        GridW4 = (Width + 3) >> 2;
        GridH4 = (Height + 3) >> 2;
        int gridSz = GridW4 * GridH4;

        IntraPredModeY = new byte[gridSz];
        Array.Fill(IntraPredModeY, (byte)1); // DC default for unavailable/inter
        PredMode = new byte[gridSz];
        SplitDepth = new byte[gridSz];
        CuSkip = new byte[gridSz];
        QpY = new sbyte[gridSz];
        PcmFlag = new byte[gridSz];
        TransquantBypass = new byte[gridSz];
        CbfY = new byte[gridSz];
        CbfCb = new byte[gridSz];
        CbfCr = new byte[gridSz];
        TuBoundaryV = new byte[gridSz];
        TuBoundaryH = new byte[gridSz];
        PuBoundaryV = new byte[gridSz];
        PuBoundaryH = new byte[gridSz];
        SliceAddrRs = new ushort[gridSz];
        MvFields = new HevcMvField[gridSz];
        for (int i = 0; i < gridSz; i++) MvFields[i] = HevcMvField.Intra;

        CtbsW = sps.PicWidthInCtbsY;
        CtbsH = sps.PicHeightInCtbsY;
        int ctbSz = CtbsW * CtbsH;
        SaoParams = new HevcSaoParams[ctbSz];
        CtbSliceStart = new ushort[ctbSz];
        CtbTileId = new ushort[ctbSz];
        CtbSaoLuma = new byte[ctbSz];
        CtbSaoChroma = new byte[ctbSz];
        CtbDeblockDisabled = new byte[ctbSz];
        CtbBetaOffDiv2 = new sbyte[ctbSz];
        CtbTcOffDiv2 = new sbyte[ctbSz];
        CtbFilterAcrossSlices = new byte[ctbSz];
    }

    private HevcFrameBuffer(HevcSps sps, bool pooledIntraOnly)
    {
        _ = pooledIntraOnly;
        _isPooledIntra = true;
        Sps = sps;
        Width = sps.Width;
        Height = sps.Height;
        SubWidthC = sps.SubWidthC;
        SubHeightC = sps.SubHeightC;
        ChromaArrayType = sps.ChromaArrayType;
        ChromaWidth = ChromaArrayType == 0 ? 0 : (Width + SubWidthC - 1) / SubWidthC;
        ChromaHeight = ChromaArrayType == 0 ? 0 : (Height + SubHeightC - 1) / SubHeightC;
        BitDepthLuma = sps.BitDepthLuma;
        BitDepthChroma = sps.BitDepthChroma;

        int yLen = Width * Height;
        int cLen = ChromaArrayType == 0 ? 0 : ChromaWidth * ChromaHeight;
        PlaneY = System.Buffers.ArrayPool<ushort>.Shared.Rent(yLen);
        PlaneCb = cLen == 0 ? [] : System.Buffers.ArrayPool<ushort>.Shared.Rent(cLen);
        PlaneCr = cLen == 0 ? [] : System.Buffers.ArrayPool<ushort>.Shared.Rent(cLen);

        GridW4 = (Width + 3) >> 2;
        GridH4 = (Height + 3) >> 2;
        int gridSz = GridW4 * GridH4;

        IntraPredModeY = System.Buffers.ArrayPool<byte>.Shared.Rent(gridSz);
        IntraPredModeY.AsSpan(0, gridSz).Fill(1);
        PredMode = System.Buffers.ArrayPool<byte>.Shared.Rent(gridSz);
        PredMode.AsSpan(0, gridSz).Clear();
        SliceAddrRs = System.Buffers.ArrayPool<ushort>.Shared.Rent(gridSz);
        SliceAddrRs.AsSpan(0, gridSz).Clear();

        CtbsW = sps.PicWidthInCtbsY;
        CtbsH = sps.PicHeightInCtbsY;
        int ctbSz = CtbsW * CtbsH;
        CtbTileId = System.Buffers.ArrayPool<ushort>.Shared.Rent(ctbSz);
        CtbTileId.AsSpan(0, ctbSz).Clear();

        // Decoder-only arrays left empty for lightweight intra encoding
        SplitDepth = [];
        CuSkip = [];
        QpY = [];
        PcmFlag = [];
        TransquantBypass = [];
        CbfY = [];
        CbfCb = [];
        CbfCr = [];
        TuBoundaryV = [];
        TuBoundaryH = [];
        PuBoundaryV = [];
        PuBoundaryH = [];
        MvFields = [];
        SaoParams = [];
        CtbSliceStart = [];
        CtbSaoLuma = [];
        CtbSaoChroma = [];
        CtbDeblockDisabled = [];
        CtbBetaOffDiv2 = [];
        CtbTcOffDiv2 = [];
        CtbFilterAcrossSlices = [];
    }

    /// <summary>為 Intra 編碼器租用輕量池化重建緩衝區（免配置 15+ 個解碼專用陣列）。</summary>
    public static HevcFrameBuffer RentForIntraEncode(HevcSps sps) => new(sps, pooledIntraOnly: true);

    public void Dispose()
    {
        if (!_isPooledIntra) return;
        _isPooledIntra = false;
        System.Buffers.ArrayPool<ushort>.Shared.Return(PlaneY);
        if (PlaneCb.Length > 0) System.Buffers.ArrayPool<ushort>.Shared.Return(PlaneCb);
        if (PlaneCr.Length > 0) System.Buffers.ArrayPool<ushort>.Shared.Return(PlaneCr);
        System.Buffers.ArrayPool<byte>.Shared.Return(IntraPredModeY);
        System.Buffers.ArrayPool<byte>.Shared.Return(PredMode);
        System.Buffers.ArrayPool<ushort>.Shared.Return(SliceAddrRs);
        System.Buffers.ArrayPool<ushort>.Shared.Return(CtbTileId);
    }

    public int Idx4(int x, int y) => ((y >> 2) * GridW4) + (x >> 2);

    public bool InBounds4(int x4, int y4) => (uint)x4 < (uint)GridW4 && (uint)y4 < (uint)GridH4;

    public bool AreSameSliceOrTile(int x4A, int y4A, int x4B, int y4B, HevcPps pps)
    {
        int ctbX_A = (x4A << 2) >> Sps.Log2CtbSize;
        int ctbY_A = (y4A << 2) >> Sps.Log2CtbSize;
        int ctbX_B = (x4B << 2) >> Sps.Log2CtbSize;
        int ctbY_B = (y4B << 2) >> Sps.Log2CtbSize;
        if (ctbX_A == ctbX_B && ctbY_A == ctbY_B) return true;
        int rsA = (ctbY_A * CtbsW) + ctbX_A;
        int rsB = (ctbY_B * CtbsW) + ctbX_B;
        if (pps.TilesEnabled && !pps.LoopFilterAcrossTilesEnabled && CtbTileId[rsA] != CtbTileId[rsB])
            return false;
        if (CtbSliceStart[rsA] != CtbSliceStart[rsB] &&
            (CtbFilterAcrossSlices[rsA] == 0 || CtbFilterAcrossSlices[rsB] == 0))
            return false;
        return true;
    }

    public ushort[] GetPlane(int cIdx) => cIdx switch
    {
        0 => PlaneY,
        1 => PlaneCb,
        _ => PlaneCr
    };

    public int GetPlaneWidth(int cIdx) => cIdx == 0 ? Width : ChromaWidth;
    public int GetPlaneHeight(int cIdx) => cIdx == 0 ? Height : ChromaHeight;
    public int GetBitDepth(int cIdx) => cIdx == 0 ? BitDepthLuma : BitDepthChroma;

    public HevcFrameBuffer ClonePixels()
    {
        var copy = new HevcFrameBuffer(Sps)
        {
            Poc = Poc,
            IsReferenced = IsReferenced,
            IsLongTerm = IsLongTerm,
            OutputFlag = OutputFlag
        };
        PlaneY.CopyTo(copy.PlaneY, 0);
        if (PlaneCb.Length > 0) PlaneCb.CopyTo(copy.PlaneCb, 0);
        if (PlaneCr.Length > 0) PlaneCr.CopyTo(copy.PlaneCr, 0);
        return copy;
    }
}
