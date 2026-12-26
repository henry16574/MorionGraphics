namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>ITU-T H.265 §7.3.2.1 視訊參數集（VPS）。</summary>
internal sealed class HevcVps
{
    public int VpsId { get; init; }
    public bool BaseLayerInternal { get; init; }
    public bool BaseLayerAvailable { get; init; }
    public int MaxLayersMinus1 { get; init; }
    public int MaxSubLayersMinus1 { get; init; }
    public bool TemporalIdNesting { get; init; }
    public int GeneralProfileIdc { get; init; }
    public int GeneralLevelIdc { get; init; }
}

/// <summary>ITU-T H.265 §7.3.7 短期參考圖像集（<c>st_ref_pic_set</c>）。</summary>
internal sealed class HevcShortTermRps
{
    public int NumNegativePics { get; set; }
    public int NumPositivePics { get; set; }
    public int[] DeltaPocS0 { get; set; } = new int[16];
    public bool[] UsedByCurrPicS0 { get; set; } = new bool[16];
    public int[] DeltaPocS1 { get; set; } = new int[16];
    public bool[] UsedByCurrPicS1 { get; set; } = new bool[16];

    public int NumDeltaPocs => NumNegativePics + NumPositivePics;
}

/// <summary>ITU-T H.265 §7.3.4 縮放矩陣資料（<c>scaling_list_data</c>）。</summary>
internal sealed class HevcScalingList
{
    // [sizeId 0..3][matrixId 0..5] (for sizeId==3 only matrixId 0,3 used)
    public int[][][] Matrix { get; } = CreateDefault();
    public int[][] DcCoef { get; } = [new int[6], new int[6]]; // sizeId 2 and 3

    private static int[][][] CreateDefault()
    {
        var m = new int[4][][];
        for (int s = 0; s < 4; s++)
        {
            int count = s == 3 ? 6 : 6;
            int len = s == 0 ? 16 : 64;
            m[s] = new int[count][];
            for (int id = 0; id < count; id++)
            {
                m[s][id] = new int[len];
                Array.Fill(m[s][id], 16);
            }
        }
        return m;
    }

    public static HevcScalingList CreateSpecDefault()
    {
        var sl = new HevcScalingList();
        for (int id = 0; id < 6; id++)
            Array.Fill(sl.Matrix[0][id], 16);

        for (int s = 1; s < 4; s++)
        {
            for (int id = 0; id < 6; id++)
            {
                if (s == 3 && id is not (0 or 3)) continue;
                int[] src = (id < 3) ? DefaultIntra8x8 : DefaultInter8x8;
                src.CopyTo(sl.Matrix[s][id], 0);
                if (s >= 2)
                    sl.DcCoef[s - 2][id] = 16;
            }
        }
        return sl;
    }

    public int[] GetList(int sizeId, int matrixId) => Matrix[sizeId][matrixId];

    public int GetDcCoef(int sizeId, int matrixId) =>
        sizeId >= 2 ? DcCoef[sizeId - 2][matrixId] : Matrix[sizeId][matrixId][0];

    public void CopyFrom(int dstSizeId, int dstMatrixId, int srcSizeId, int srcMatrixId)
    {
        Matrix[srcSizeId][srcMatrixId].CopyTo(Matrix[dstSizeId][dstMatrixId], 0);
        if (dstSizeId >= 2)
            DcCoef[dstSizeId - 2][dstMatrixId] = DcCoef[srcSizeId - 2][srcMatrixId];
    }

    // ITU-T H.265 Table 7-5 / Table 7-6 default 8x8 scaling lists (diagonal scan order)
    public static readonly int[] DefaultIntra8x8 =
    [
        16, 16, 16, 16, 17, 18, 21, 24,
        16, 16, 16, 16, 17, 19, 22, 25,
        16, 16, 17, 18, 20, 22, 25, 29,
        16, 16, 18, 21, 24, 27, 31, 36,
        17, 17, 20, 24, 30, 35, 41, 47,
        18, 19, 22, 27, 35, 44, 54, 65,
        21, 22, 25, 31, 41, 54, 70, 88,
        24, 25, 29, 36, 47, 65, 88, 115
    ];

    public static readonly int[] DefaultInter8x8 =
    [
        16, 16, 16, 16, 17, 18, 20, 24,
        16, 16, 16, 17, 18, 20, 24, 25,
        16, 16, 17, 18, 20, 24, 25, 28,
        16, 17, 18, 20, 24, 25, 28, 33,
        17, 18, 20, 24, 25, 28, 33, 41,
        18, 20, 24, 25, 28, 33, 41, 54,
        20, 24, 25, 28, 33, 41, 54, 71,
        24, 25, 28, 33, 41, 54, 71, 91
    ];
}

/// <summary>ITU-T H.265 §7.3.2.2 序列參數集（SPS）。</summary>
internal sealed class HevcSps
{
    public int VpsId { get; set; }
    public int SpsId { get; set; }
    public int MaxSubLayersMinus1 { get; set; }
    public bool TemporalIdNesting { get; set; }
    public int GeneralProfileIdc { get; set; }
    public int GeneralLevelIdc { get; set; }
    public int ChromaFormatIdc { get; set; } = 1;
    public bool SeparateColourPlane { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool ConformanceWindowFlag { get; set; }
    public int CropLeft { get; set; }
    public int CropRight { get; set; }
    public int CropTop { get; set; }
    public int CropBottom { get; set; }
    public int BitDepthLuma { get; set; } = 8;
    public int BitDepthChroma { get; set; } = 8;
    public int Log2MaxPicOrderCntLsb { get; set; } = 8;
    public int[] MaxDecPicBufferingMinus1 { get; set; } = new int[7];
    public int[] MaxNumReorderPics { get; set; } = new int[7];
    public int Log2MinCbSize { get; set; } = 3;
    public int Log2CtbSize { get; set; } = 6;
    public int Log2MinTbSize { get; set; } = 2;
    public int Log2MaxTbSize { get; set; } = 5;
    public int MaxTransformHierarchyDepthInter { get; set; }
    public int MaxTransformHierarchyDepthIntra { get; set; }
    public bool ScalingListEnabled { get; set; }
    public HevcScalingList? ScalingList { get; set; }
    public bool AmpEnabled { get; set; }
    public bool SaoEnabled { get; set; }
    public bool PcmEnabled { get; set; }
    public int PcmBitDepthLuma { get; set; } = 8;
    public int PcmBitDepthChroma { get; set; } = 8;
    public int Log2MinPcmCbSize { get; set; } = 3;
    public int Log2MaxPcmCbSize { get; set; } = 5;
    public bool PcmLoopFilterDisabled { get; set; }
    public List<HevcShortTermRps> ShortTermRpsList { get; } = [];
    public bool LongTermRefPicsPresent { get; set; }
    public int NumLongTermRefPicsSps { get; set; }
    public int[] LtRefPicPocLsbSps { get; set; } = new int[32];
    public bool[] UsedByCurrPicLtSps { get; set; } = new bool[32];
    public bool TemporalMvpEnabled { get; set; }
    public bool StrongIntraSmoothingEnabled { get; set; }

    // VUI parameters
    public bool VuiPresent { get; set; }
    public bool VideoSignalTypePresent { get; set; }
    public bool VideoFullRangeFlag { get; set; }
    public bool ColourDescriptionPresent { get; set; }
    public int ColourPrimaries { get; set; } = 2;
    public int TransferCharacteristics { get; set; } = 2;
    public int MatrixCoefficients { get; set; } = 2;
    public bool ChromaLocInfoPresent { get; set; }
    public int ChromaSampleLocTypeTopField { get; set; }

    // sps_range_extension
    public bool TransformSkipRotationEnabled { get; set; }
    public bool TransformSkipContextEnabled { get; set; }
    public bool ImplicitRdpcmEnabled { get; set; }
    public bool ExplicitRdpcmEnabled { get; set; }
    public bool ExtendedPrecisionProcessing { get; set; }
    public bool IntraSmoothingDisabled { get; set; }
    public bool HighPrecisionOffsetsEnabled { get; set; }
    public bool PersistentRiceAdaptationEnabled { get; set; }
    public bool CabacBypassAlignmentEnabled { get; set; }

    // Derived quantities (ITU-T H.265 §7.4.3.2.1)
    public int ChromaArrayType => SeparateColourPlane ? 0 : ChromaFormatIdc;
    public int SubWidthC => ChromaArrayType is 1 or 2 ? 2 : 1;
    public int SubHeightC => ChromaArrayType == 1 ? 2 : 1;
    public int MinCbSizeY => 1 << Log2MinCbSize;
    public int CtbSizeY => 1 << Log2CtbSize;
    public int MinTbSizeY => 1 << Log2MinTbSize;
    public int MaxTbSizeY => 1 << Log2MaxTbSize;
    public int PicWidthInMinCbsY => Width / MinCbSizeY;
    public int PicHeightInMinCbsY => Height / MinCbSizeY;
    public int PicWidthInCtbsY => (Width + CtbSizeY - 1) >> Log2CtbSize;
    public int PicHeightInCtbsY => (Height + CtbSizeY - 1) >> Log2CtbSize;
    public int PicSizeInCtbsY => PicWidthInCtbsY * PicHeightInCtbsY;
    public int QpBdOffsetY => 6 * (BitDepthLuma - 8);
    public int QpBdOffsetC => 6 * (BitDepthChroma - 8);
    public int MaxPicOrderCntLsb => 1 << Log2MaxPicOrderCntLsb;
    public int CroppedWidth => Math.Max(1, Width - (SubWidthC * (CropLeft + CropRight)));
    public int CroppedHeight => Math.Max(1, Height - (SubHeightC * (CropTop + CropBottom)));
    public int CropOffsetX => SubWidthC * CropLeft;
    public int CropOffsetY => SubHeightC * CropTop;
}

/// <summary>ITU-T H.265 §7.3.2.3 圖像參數集（PPS）。</summary>
internal sealed class HevcPps
{
    public int PpsId { get; set; }
    public int SpsId { get; set; }
    public bool DependentSliceSegmentsEnabled { get; set; }
    public bool OutputFlagPresent { get; set; }
    public int NumExtraSliceHeaderBits { get; set; }
    public bool SignDataHidingEnabled { get; set; }
    public bool CabacInitPresent { get; set; }
    public int NumRefIdxL0DefaultActive { get; set; } = 1;
    public int NumRefIdxL1DefaultActive { get; set; } = 1;
    public int InitQp { get; set; } = 26;
    public bool ConstrainedIntraPred { get; set; }
    public bool TransformSkipEnabled { get; set; }
    public bool CuQpDeltaEnabled { get; set; }
    public int DiffCuQpDeltaDepth { get; set; }
    public int CbQpOffset { get; set; }
    public int CrQpOffset { get; set; }
    public bool SliceChromaQpOffsetsPresent { get; set; }
    public bool WeightedPredFlag { get; set; }
    public bool WeightedBipredFlag { get; set; }
    public bool TransquantBypassEnabled { get; set; }
    public bool TilesEnabled { get; set; }
    public bool EntropyCodingSyncEnabled { get; set; }
    public int NumTileColumns { get; set; } = 1;
    public int NumTileRows { get; set; } = 1;
    public bool UniformSpacing { get; set; } = true;
    public int[] ColWidth { get; set; } = [];
    public int[] RowHeight { get; set; } = [];
    public bool LoopFilterAcrossTilesEnabled { get; set; } = true;
    public bool LoopFilterAcrossSlicesEnabled { get; set; } = true;
    public bool DeblockingFilterControlPresent { get; set; }
    public bool DeblockingFilterOverrideEnabled { get; set; }
    public bool DeblockingFilterDisabled { get; set; }
    public int BetaOffsetDiv2 { get; set; }
    public int TcOffsetDiv2 { get; set; }
    public bool ScalingListDataPresent { get; set; }
    public HevcScalingList? ScalingList { get; set; }
    public bool ListsModificationPresent { get; set; }
    public int Log2ParallelMergeLevel { get; set; } = 2;
    public bool SliceSegmentHeaderExtensionPresent { get; set; }

    // pps_range_extension
    public int Log2MaxTransformSkipBlockSize { get; set; } = 2;
    public bool CrossComponentPredictionEnabled { get; set; }
    public bool ChromaQpOffsetListEnabled { get; set; }
    public int DiffCuChromaQpOffsetDepth { get; set; }
    public int ChromaQpOffsetListLen { get; set; }
    public int[] CbQpOffsetList { get; set; } = new int[6];
    public int[] CrQpOffsetList { get; set; } = new int[6];
    public int Log2SaoOffsetScaleLuma { get; set; }
    public int Log2SaoOffsetScaleChroma { get; set; }

    // Precomputed tile mapping helpers (set once bound to SPS)
    private int _cachedPicW;
    private int _cachedPicH;
    public int[] ColBd { get; private set; } = [];
    public int[] RowBd { get; private set; } = [];
    public int[] CtbAddrRsToTs { get; private set; } = [];
    public int[] CtbAddrTsToRs { get; private set; } = [];
    public int[] TileId { get; private set; } = [];

    public void EnsureTileTables(HevcSps sps)
    {
        if (CtbAddrRsToTs.Length == sps.PicSizeInCtbsY &&
            _cachedPicW == sps.PicWidthInCtbsY &&
            _cachedPicH == sps.PicHeightInCtbsY)
            return;

        int picW = sps.PicWidthInCtbsY;
        int picH = sps.PicHeightInCtbsY;
        int nCols = TilesEnabled ? Math.Max(1, NumTileColumns) : 1;
        int nRows = TilesEnabled ? Math.Max(1, NumTileRows) : 1;

        int[] cw = new int[nCols];
        int[] rh = new int[nRows];
        if (!TilesEnabled)
        {
            cw[0] = picW;
            rh[0] = picH;
        }
        else if (UniformSpacing)
        {
            for (int i = 0; i < nCols; i++)
                cw[i] = ((i + 1) * picW / nCols) - (i * picW / nCols);
            for (int i = 0; i < nRows; i++)
                rh[i] = ((i + 1) * picH / nRows) - (i * picH / nRows);
        }
        else
        {
            int sum = 0;
            for (int i = 0; i < nCols - 1 && i < ColWidth.Length; i++) { cw[i] = ColWidth[i]; sum += cw[i]; }
            cw[nCols - 1] = Math.Max(1, picW - sum);
            sum = 0;
            for (int i = 0; i < nRows - 1 && i < RowHeight.Length; i++) { rh[i] = RowHeight[i]; sum += rh[i]; }
            rh[nRows - 1] = Math.Max(1, picH - sum);
        }

        var colBd = new int[nCols + 1];
        for (int i = 0; i < nCols; i++) colBd[i + 1] = colBd[i] + cw[i];
        var rowBd = new int[nRows + 1];
        for (int i = 0; i < nRows; i++) rowBd[i + 1] = rowBd[i] + rh[i];

        int total = picW * picH;
        var rsToTs = new int[total];
        var tsToRs = new int[total];
        var tileId = new int[total];

        for (int rs = 0; rs < total; rs++)
        {
            int tbX = rs % picW;
            int tbY = rs / picW;
            int tileX = 0;
            while (tileX + 1 < nCols && tbX >= colBd[tileX + 1]) tileX++;
            int tileY = 0;
            while (tileY + 1 < nRows && tbY >= rowBd[tileY + 1]) tileY++;

            int ts = 0;
            for (int i = 0; i < tileX; i++) ts += rh[tileY] * cw[i];
            for (int i = 0; i < tileY; i++) ts += picW * rh[i];
            ts += ((tbY - rowBd[tileY]) * cw[tileX]) + (tbX - colBd[tileX]);
            ts = Math.Clamp(ts, 0, total - 1);
            rsToTs[rs] = ts;
            tsToRs[ts] = rs;
        }

        int tid = 0;
        for (int j = 0; j < nRows; j++)
            for (int i = 0; i < nCols; i++, tid++)
                for (int y = rowBd[j]; y < rowBd[j + 1] && y < picH; y++)
                    for (int x = colBd[i]; x < colBd[i + 1] && x < picW; x++)
                        tileId[rsToTs[(y * picW) + x]] = tid;

        ColBd = colBd;
        RowBd = rowBd;
        CtbAddrRsToTs = rsToTs;
        CtbAddrTsToRs = tsToRs;
        TileId = tileId;
        _cachedPicW = picW;
        _cachedPicH = picH;
    }
}

/// <summary>ITU-T H.265 §7.3.2 完整 VPS / SPS / PPS 語法解析器。</summary>
internal static class HevcParameterParser
{
    private static readonly int[] DiagScan4x4 =
    [
        0, 4, 1, 8, 5, 2, 12, 9, 6, 3, 13, 10, 7, 14, 11, 15
    ];

    private static readonly int[] DiagScan8x8 = BuildDiagScan8x8();

    private static int[] BuildDiagScan8x8()
    {
        var scan = new int[64];
        int i = 0;
        for (int d = 0; d < 15; d++)
        {
            int yStart = Math.Min(d, 7);
            int xStart = d - yStart;
            for (int y = yStart, x = xStart; y >= 0 && x < 8; y--, x++)
                scan[i++] = (y * 8) + x;
        }
        return scan;
    }

    public static bool TryParseVps(ReadOnlySpan<byte> nal, out HevcVps? vps)
    {
        vps = null;
        if (!HevcCoreBitStream.TryReadNalHeader(nal, out int nalType, out _, out _) ||
            nalType != HevcCoreBitStream.NalVps)
            return false;

        byte[] rbsp = HevcCoreBitStream.UnescapeRbsp(nal[2..]);
        var br = new HevcBitReader(rbsp);
        int id = (int)br.ReadBits(4);
        bool internalLayer = br.ReadFlag();
        bool available = br.ReadFlag();
        int maxLayers = (int)br.ReadBits(6);
        int maxSub = (int)br.ReadBits(3);
        if (maxSub > 6) return false;
        bool nesting = br.ReadFlag();
        if (br.ReadBits(16) != 0xFFFF) return false;
        ReadProfileTierLevel(ref br, maxSub, out int profileIdc, out int levelIdc);
        if (br.BitsRemaining < 0) return false;

        vps = new HevcVps
        {
            VpsId = id,
            BaseLayerInternal = internalLayer,
            BaseLayerAvailable = available,
            MaxLayersMinus1 = maxLayers,
            MaxSubLayersMinus1 = maxSub,
            TemporalIdNesting = nesting,
            GeneralProfileIdc = profileIdc,
            GeneralLevelIdc = levelIdc
        };
        return true;
    }

    public static bool TryParseSps(ReadOnlySpan<byte> nal, out HevcSps? sps)
    {
        sps = null;
        if (!HevcCoreBitStream.TryReadNalHeader(nal, out int nalType, out _, out _) ||
            nalType != HevcCoreBitStream.NalSps)
            return false;

        Span<byte> rbspBuf = nal.Length <= 258 ? stackalloc byte[256] : new byte[nal.Length];
        int rbspLen = HevcCoreBitStream.UnescapeRbspInto(nal[2..], rbspBuf);
        var br = new HevcBitReader(rbspBuf[..rbspLen]);

        var s = new HevcSps
        {
            VpsId = (int)br.ReadBits(4),
            MaxSubLayersMinus1 = (int)br.ReadBits(3),
            TemporalIdNesting = br.ReadFlag()
        };
        if (s.MaxSubLayersMinus1 > 6) return false;
        ReadProfileTierLevel(ref br, s.MaxSubLayersMinus1, out int profileIdc, out int levelIdc);
        s.GeneralProfileIdc = profileIdc;
        s.GeneralLevelIdc = levelIdc;
        s.SpsId = br.ReadUe();
        s.ChromaFormatIdc = br.ReadUe();
        if (s.ChromaFormatIdc > 3) return false;
        if (s.ChromaFormatIdc == 3)
            s.SeparateColourPlane = br.ReadFlag();
        s.Width = br.ReadUe();
        s.Height = br.ReadUe();
        if (s.Width <= 0 || s.Height <= 0 || (long)s.Width * s.Height > Morion.Graphics.Imaging.RgbaImage.MaxPixelCount) return false;

        s.ConformanceWindowFlag = br.ReadFlag();
        if (s.ConformanceWindowFlag)
        {
            s.CropLeft = br.ReadUe();
            s.CropRight = br.ReadUe();
            s.CropTop = br.ReadUe();
            s.CropBottom = br.ReadUe();
        }

        s.BitDepthLuma = 8 + br.ReadUe();
        s.BitDepthChroma = 8 + br.ReadUe();
        if (s.BitDepthLuma is < 8 or > 16 || s.BitDepthChroma is < 8 or > 16) return false;
        s.Log2MaxPicOrderCntLsb = 4 + br.ReadUe();
        if (s.Log2MaxPicOrderCntLsb is < 4 or > 16) return false;

        bool subLayerOrdering = br.ReadFlag();
        for (int i = subLayerOrdering ? 0 : s.MaxSubLayersMinus1; i <= s.MaxSubLayersMinus1; i++)
        {
            int dpb = br.ReadUe();
            int reorder = br.ReadUe();
            _ = br.ReadUe(); // sps_max_latency_increase_plus1
            if (i < 7)
            {
                s.MaxDecPicBufferingMinus1[i] = dpb;
                s.MaxNumReorderPics[i] = reorder;
            }
        }
        if (!subLayerOrdering)
        {
            for (int i = 0; i < s.MaxSubLayersMinus1 && i < 7; i++)
            {
                s.MaxDecPicBufferingMinus1[i] = s.MaxDecPicBufferingMinus1[s.MaxSubLayersMinus1];
                s.MaxNumReorderPics[i] = s.MaxNumReorderPics[s.MaxSubLayersMinus1];
            }
        }

        s.Log2MinCbSize = br.ReadUe() + 3;
        s.Log2CtbSize = s.Log2MinCbSize + br.ReadUe();
        s.Log2MinTbSize = br.ReadUe() + 2;
        s.Log2MaxTbSize = s.Log2MinTbSize + br.ReadUe();
        if (s.Log2MinCbSize is < 3 or > 6 || s.Log2CtbSize is < 4 or > 6 || s.Log2MinCbSize > s.Log2CtbSize ||
            s.Log2MinTbSize is < 2 or > 5 || s.Log2MaxTbSize is < 2 or > 5 || s.Log2MinTbSize > s.Log2MaxTbSize)
            return false;
        int minCbSizeY = 1 << s.Log2MinCbSize;
        if (s.Width % minCbSizeY != 0 || s.Height % minCbSizeY != 0)
            return false;
        s.MaxTransformHierarchyDepthInter = br.ReadUe();
        s.MaxTransformHierarchyDepthIntra = br.ReadUe();

        s.ScalingListEnabled = br.ReadFlag();
        if (s.ScalingListEnabled)
        {
            if (br.ReadFlag()) // sps_scaling_list_data_present_flag
                s.ScalingList = ParseScalingListData(ref br);
            else
                s.ScalingList = HevcScalingList.CreateSpecDefault();
        }

        s.AmpEnabled = br.ReadFlag();
        s.SaoEnabled = br.ReadFlag();
        s.PcmEnabled = br.ReadFlag();
        if (s.PcmEnabled)
        {
            s.PcmBitDepthLuma = (int)br.ReadBits(4) + 1;
            s.PcmBitDepthChroma = (int)br.ReadBits(4) + 1;
            s.Log2MinPcmCbSize = br.ReadUe() + 3;
            s.Log2MaxPcmCbSize = s.Log2MinPcmCbSize + br.ReadUe();
            s.PcmLoopFilterDisabled = br.ReadFlag();
        }

        int numStRps = br.ReadUe();
        if (numStRps > 64) return false;
        for (int i = 0; i < numStRps; i++)
            s.ShortTermRpsList.Add(ParseShortTermRps(ref br, i, numStRps, s.ShortTermRpsList));

        s.LongTermRefPicsPresent = br.ReadFlag();
        if (s.LongTermRefPicsPresent)
        {
            s.NumLongTermRefPicsSps = br.ReadUe();
            for (int i = 0; i < s.NumLongTermRefPicsSps && i < 32; i++)
            {
                s.LtRefPicPocLsbSps[i] = (int)br.ReadBits(s.Log2MaxPicOrderCntLsb);
                s.UsedByCurrPicLtSps[i] = br.ReadFlag();
            }
        }

        s.TemporalMvpEnabled = br.ReadFlag();
        s.StrongIntraSmoothingEnabled = br.ReadFlag();

        if (br.BitsRemaining > 0 && br.ReadFlag()) // vui_parameters_present_flag
            ParseVuiParameters(ref br, s);

        if (br.BitsRemaining > 0 && br.ReadFlag()) // sps_extension_present_flag
        {
            bool rangeExt = br.ReadFlag();
            _ = br.ReadBits(7); // multi/3d/scc/extension_4bits
            if (rangeExt && br.BitsRemaining > 0)
            {
                s.TransformSkipRotationEnabled = br.ReadFlag();
                s.TransformSkipContextEnabled = br.ReadFlag();
                s.ImplicitRdpcmEnabled = br.ReadFlag();
                s.ExplicitRdpcmEnabled = br.ReadFlag();
                s.ExtendedPrecisionProcessing = br.ReadFlag();
                s.IntraSmoothingDisabled = br.ReadFlag();
                s.HighPrecisionOffsetsEnabled = br.ReadFlag();
                s.PersistentRiceAdaptationEnabled = br.ReadFlag();
                s.CabacBypassAlignmentEnabled = br.ReadFlag();
            }
        }

        if (br.BitsRemaining < -8) return false;
        sps = s;
        return true;
    }

    public static bool TryParsePps(ReadOnlySpan<byte> nal, out HevcPps? pps)
    {
        pps = null;
        if (!HevcCoreBitStream.TryReadNalHeader(nal, out int nalType, out _, out _) ||
            nalType != HevcCoreBitStream.NalPps)
            return false;

        Span<byte> rbspBuf = nal.Length <= 258 ? stackalloc byte[256] : new byte[nal.Length];
        int rbspLen = HevcCoreBitStream.UnescapeRbspInto(nal[2..], rbspBuf);
        var br = new HevcBitReader(rbspBuf[..rbspLen]);

        var p = new HevcPps
        {
            PpsId = br.ReadUe(),
            SpsId = br.ReadUe(),
            DependentSliceSegmentsEnabled = br.ReadFlag(),
            OutputFlagPresent = br.ReadFlag(),
            NumExtraSliceHeaderBits = (int)br.ReadBits(3),
            SignDataHidingEnabled = br.ReadFlag(),
            CabacInitPresent = br.ReadFlag(),
            NumRefIdxL0DefaultActive = br.ReadUe() + 1,
            NumRefIdxL1DefaultActive = br.ReadUe() + 1,
            InitQp = br.ReadSe() + 26,
            ConstrainedIntraPred = br.ReadFlag(),
            TransformSkipEnabled = br.ReadFlag(),
            CuQpDeltaEnabled = br.ReadFlag()
        };
        if (p.CuQpDeltaEnabled)
            p.DiffCuQpDeltaDepth = br.ReadUe();

        p.CbQpOffset = br.ReadSe();
        p.CrQpOffset = br.ReadSe();
        p.SliceChromaQpOffsetsPresent = br.ReadFlag();
        p.WeightedPredFlag = br.ReadFlag();
        p.WeightedBipredFlag = br.ReadFlag();
        p.TransquantBypassEnabled = br.ReadFlag();
        p.TilesEnabled = br.ReadFlag();
        p.EntropyCodingSyncEnabled = br.ReadFlag();

        if (p.TilesEnabled)
        {
            p.NumTileColumns = br.ReadUe() + 1;
            p.NumTileRows = br.ReadUe() + 1;
            p.UniformSpacing = br.ReadFlag();
            if (!p.UniformSpacing)
            {
                p.ColWidth = new int[Math.Max(0, p.NumTileColumns - 1)];
                for (int i = 0; i < p.ColWidth.Length; i++)
                    p.ColWidth[i] = br.ReadUe() + 1;
                p.RowHeight = new int[Math.Max(0, p.NumTileRows - 1)];
                for (int i = 0; i < p.RowHeight.Length; i++)
                    p.RowHeight[i] = br.ReadUe() + 1;
            }
            p.LoopFilterAcrossTilesEnabled = br.ReadFlag();
        }

        p.LoopFilterAcrossSlicesEnabled = br.ReadFlag();
        p.DeblockingFilterControlPresent = br.ReadFlag();
        if (p.DeblockingFilterControlPresent)
        {
            p.DeblockingFilterOverrideEnabled = br.ReadFlag();
            p.DeblockingFilterDisabled = br.ReadFlag();
            if (!p.DeblockingFilterDisabled)
            {
                p.BetaOffsetDiv2 = br.ReadSe();
                p.TcOffsetDiv2 = br.ReadSe();
            }
        }

        p.ScalingListDataPresent = br.ReadFlag();
        if (p.ScalingListDataPresent)
            p.ScalingList = ParseScalingListData(ref br);

        p.ListsModificationPresent = br.ReadFlag();
        p.Log2ParallelMergeLevel = br.ReadUe() + 2;
        p.SliceSegmentHeaderExtensionPresent = br.ReadFlag();

        if (br.BitsRemaining > 0 && br.ReadFlag()) // pps_extension_present_flag
        {
            bool rangeExt = br.ReadFlag();
            _ = br.ReadBits(7);
            if (rangeExt && br.BitsRemaining > 0)
            {
                if (p.TransformSkipEnabled)
                    p.Log2MaxTransformSkipBlockSize = br.ReadUe() + 2;
                p.CrossComponentPredictionEnabled = br.ReadFlag();
                p.ChromaQpOffsetListEnabled = br.ReadFlag();
                if (p.ChromaQpOffsetListEnabled)
                {
                    p.DiffCuChromaQpOffsetDepth = br.ReadUe();
                    p.ChromaQpOffsetListLen = br.ReadUe() + 1;
                    for (int i = 0; i < p.ChromaQpOffsetListLen && i < 6; i++)
                    {
                        p.CbQpOffsetList[i] = br.ReadSe();
                        p.CrQpOffsetList[i] = br.ReadSe();
                    }
                }
                p.Log2SaoOffsetScaleLuma = br.ReadUe();
                p.Log2SaoOffsetScaleChroma = br.ReadUe();
            }
        }

        if (br.BitsRemaining < -8) return false;
        pps = p;
        return true;
    }

    public static HevcShortTermRps ParseShortTermRps(
        ref HevcBitReader br, int stRpsIdx, int numStRps, IReadOnlyList<HevcShortTermRps> previous)
    {
        var rps = new HevcShortTermRps();
        bool interRefPicSetPrediction = stRpsIdx != 0 && br.ReadFlag();
        if (interRefPicSetPrediction)
        {
            int deltaIdxMinus1 = stRpsIdx == numStRps ? br.ReadUe() : 0;
            int refIdx = Math.Clamp(stRpsIdx - (deltaIdxMinus1 + 1), 0, previous.Count - 1);
            HevcShortTermRps refRps = previous[refIdx];
            int deltaRpsSign = (int)br.ReadBit();
            int absDeltaRpsMinus1 = br.ReadUe();
            int deltaRps = (1 - (2 * deltaRpsSign)) * (absDeltaRpsMinus1 + 1);

            int refNumDelta = refRps.NumDeltaPocs;
            Span<bool> used = stackalloc bool[Math.Max(1, refNumDelta + 1)];
            Span<bool> useDelta = stackalloc bool[Math.Max(1, refNumDelta + 1)];
            for (int j = 0; j <= refNumDelta; j++)
            {
                used[j] = br.ReadFlag();
                useDelta[j] = used[j] || br.ReadFlag();
            }

            int i = 0;
            for (int j = refRps.NumPositivePics - 1; j >= 0; j--)
            {
                int dPoc = refRps.DeltaPocS1[j] + deltaRps;
                if (dPoc < 0 && useDelta[refRps.NumNegativePics + j] && i < 16)
                {
                    rps.DeltaPocS0[i] = dPoc;
                    rps.UsedByCurrPicS0[i] = used[refRps.NumNegativePics + j];
                    i++;
                }
            }
            if (deltaRps < 0 && useDelta[refNumDelta] && i < 16)
            {
                rps.DeltaPocS0[i] = deltaRps;
                rps.UsedByCurrPicS0[i] = used[refNumDelta];
                i++;
            }
            for (int j = 0; j < refRps.NumNegativePics; j++)
            {
                int dPoc = refRps.DeltaPocS0[j] + deltaRps;
                if (dPoc < 0 && useDelta[j] && i < 16)
                {
                    rps.DeltaPocS0[i] = dPoc;
                    rps.UsedByCurrPicS0[i] = used[j];
                    i++;
                }
            }
            rps.NumNegativePics = i;

            i = 0;
            for (int j = refRps.NumNegativePics - 1; j >= 0; j--)
            {
                int dPoc = refRps.DeltaPocS0[j] + deltaRps;
                if (dPoc > 0 && useDelta[j] && i < 16)
                {
                    rps.DeltaPocS1[i] = dPoc;
                    rps.UsedByCurrPicS1[i] = used[j];
                    i++;
                }
            }
            if (deltaRps > 0 && useDelta[refNumDelta] && i < 16)
            {
                rps.DeltaPocS1[i] = deltaRps;
                rps.UsedByCurrPicS1[i] = used[refNumDelta];
                i++;
            }
            for (int j = 0; j < refRps.NumPositivePics; j++)
            {
                int dPoc = refRps.DeltaPocS1[j] + deltaRps;
                if (dPoc > 0 && useDelta[refRps.NumNegativePics + j] && i < 16)
                {
                    rps.DeltaPocS1[i] = dPoc;
                    rps.UsedByCurrPicS1[i] = used[refRps.NumNegativePics + j];
                    i++;
                }
            }
            rps.NumPositivePics = i;
        }
        else
        {
            int numNeg = Math.Min(16, br.ReadUe());
            int numPos = Math.Min(16, br.ReadUe());
            rps.NumNegativePics = numNeg;
            rps.NumPositivePics = numPos;
            int prev = 0;
            for (int i = 0; i < numNeg; i++)
            {
                prev -= br.ReadUe() + 1;
                rps.DeltaPocS0[i] = prev;
                rps.UsedByCurrPicS0[i] = br.ReadFlag();
            }
            prev = 0;
            for (int i = 0; i < numPos; i++)
            {
                prev += br.ReadUe() + 1;
                rps.DeltaPocS1[i] = prev;
                rps.UsedByCurrPicS1[i] = br.ReadFlag();
            }
        }
        return rps;
    }

    private static HevcScalingList ParseScalingListData(ref HevcBitReader br)
    {
        var sl = HevcScalingList.CreateSpecDefault();
        for (int sizeId = 0; sizeId < 4; sizeId++)
        {
            int step = sizeId == 3 ? 3 : 1;
            for (int matrixId = 0; matrixId < 6; matrixId += step)
            {
                bool predModeFlag = br.ReadFlag();
                if (!predModeFlag)
                {
                    int delta = br.ReadUe();
                    if (delta == 0)
                    {
                        // Use default scaling matrix
                        int[] def = sizeId == 0
                            ? Enumerable.Repeat(16, 16).ToArray()
                            : (matrixId < 3 ? HevcScalingList.DefaultIntra8x8 : HevcScalingList.DefaultInter8x8);
                        def.CopyTo(sl.Matrix[sizeId][matrixId], 0);
                        if (sizeId >= 2) sl.DcCoef[sizeId - 2][matrixId] = 16;
                    }
                    else
                    {
                        int refMatrixId = matrixId - (delta * step);
                        if (refMatrixId >= 0)
                            sl.CopyFrom(sizeId, matrixId, sizeId, refMatrixId);
                    }
                }
                else
                {
                    int nextCoef = 8;
                    int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1)
                    {
                        int dc = br.ReadSe() + 8;
                        sl.DcCoef[sizeId - 2][matrixId] = dc;
                        nextCoef = dc;
                    }
                    int[] dst = sl.Matrix[sizeId][matrixId];
                    int[] scan = sizeId == 0 ? DiagScan4x4 : DiagScan8x8;
                    for (int i = 0; i < coefNum; i++)
                    {
                        int delta = br.ReadSe();
                        nextCoef = (nextCoef + delta + 256) & 0xFF;
                        dst[scan[i]] = nextCoef;
                    }
                }
            }
        }
        return sl;
    }

    private static void ParseVuiParameters(ref HevcBitReader br, HevcSps s)
    {
        s.VuiPresent = true;
        if (br.ReadFlag()) // aspect_ratio_info_present_flag
        {
            uint idc = br.ReadBits(8);
            if (idc == 255) { _ = br.ReadBits(16); _ = br.ReadBits(16); }
        }
        if (br.ReadFlag()) _ = br.ReadBit(); // overscan_info_present_flag
        s.VideoSignalTypePresent = br.ReadFlag();
        if (s.VideoSignalTypePresent)
        {
            _ = br.ReadBits(3); // video_format
            s.VideoFullRangeFlag = br.ReadFlag();
            s.ColourDescriptionPresent = br.ReadFlag();
            if (s.ColourDescriptionPresent)
            {
                s.ColourPrimaries = (int)br.ReadBits(8);
                s.TransferCharacteristics = (int)br.ReadBits(8);
                s.MatrixCoefficients = (int)br.ReadBits(8);
            }
        }
        s.ChromaLocInfoPresent = br.ReadFlag();
        if (s.ChromaLocInfoPresent)
        {
            s.ChromaSampleLocTypeTopField = br.ReadUe();
            _ = br.ReadUe(); // bottom field
        }
        _ = br.ReadBits(3); // neutral_chroma_indication, field_seq, frame_field_info_present
        if (br.ReadFlag()) // default_display_window_flag
        {
            _ = br.ReadUe(); _ = br.ReadUe(); _ = br.ReadUe(); _ = br.ReadUe();
        }
        if (br.ReadFlag()) // vui_timing_info_present_flag
        {
            _ = br.ReadBits(32); _ = br.ReadBits(32);
            if (br.ReadFlag()) _ = br.ReadUe();
            if (br.ReadFlag()) SkipHrdParameters(ref br, true, s.MaxSubLayersMinus1);
        }
        if (br.ReadFlag()) // bitstream_restriction_flag
        {
            _ = br.ReadBits(3);
            _ = br.ReadUe(); _ = br.ReadUe(); _ = br.ReadUe(); _ = br.ReadUe(); _ = br.ReadUe();
        }
    }

    private static void SkipHrdParameters(ref HevcBitReader br, bool commonInfPresent, int maxSubLayersMinus1)
    {
        bool nalHrd = false, vclHrd = false, subPicHrd = false;
        if (commonInfPresent)
        {
            nalHrd = br.ReadFlag();
            vclHrd = br.ReadFlag();
            if (nalHrd || vclHrd)
            {
                subPicHrd = br.ReadFlag();
                if (subPicHrd) { _ = br.ReadBits(8); _ = br.ReadBits(5); _ = br.ReadBit(); _ = br.ReadBits(5); }
                _ = br.ReadBits(4); _ = br.ReadBits(4);
                if (subPicHrd) _ = br.ReadBits(4);
                _ = br.ReadBits(5); _ = br.ReadBits(5); _ = br.ReadBits(5);
            }
        }
        for (int i = 0; i <= maxSubLayersMinus1; i++)
        {
            bool fixedRate = br.ReadFlag();
            bool fixedCvs = fixedRate || br.ReadFlag();
            bool lowDelay = false;
            int cpbCnt = 1;
            if (fixedCvs) _ = br.ReadUe();
            else lowDelay = br.ReadFlag();
            if (!lowDelay) cpbCnt = Math.Clamp(br.ReadUe() + 1, 1, 32);
            if (nalHrd) SkipSubLayerHrd(ref br, cpbCnt, subPicHrd);
            if (vclHrd) SkipSubLayerHrd(ref br, cpbCnt, subPicHrd);
        }
    }

    private static void SkipSubLayerHrd(ref HevcBitReader br, int cpbCnt, bool subPicHrd)
    {
        for (int i = 0; i < cpbCnt; i++)
        {
            _ = br.ReadUe(); _ = br.ReadUe();
            if (subPicHrd) { _ = br.ReadUe(); _ = br.ReadUe(); }
            _ = br.ReadBit();
        }
    }

    private static void ReadProfileTierLevel(ref HevcBitReader br, int maxSubLayersMinus1, out int profileIdc, out int levelIdc)
    {
        br.SkipBits(3); // general_profile_space(2), general_tier_flag(1)
        profileIdc = (int)br.ReadBits(5);
        br.SkipBits(32); // general_profile_compatibility_flags
        br.SkipBits(48); // general_constraint_indicator_flags
        levelIdc = (int)br.ReadBits(8);

        Span<bool> subProfile = stackalloc bool[8];
        Span<bool> subLevel = stackalloc bool[8];
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            subProfile[i] = br.ReadFlag();
            subLevel[i] = br.ReadFlag();
        }
        if (maxSubLayersMinus1 > 0)
            br.SkipBits((8 - maxSubLayersMinus1) * 2);

        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            if (subProfile[i]) br.SkipBits(88);
            if (subLevel[i]) br.SkipBits(8);
        }
    }
}
