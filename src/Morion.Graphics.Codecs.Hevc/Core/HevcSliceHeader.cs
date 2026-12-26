namespace Morion.Graphics.Codecs.Hevc.Core;

internal enum HevcSliceType
{
    B = 0,
    P = 1,
    I = 2
}

/// <summary>ITU-T H.265 §7.3.6 <c>slice_segment_header()</c> 解析結果。</summary>
internal sealed class HevcSliceHeader
{
    public int NalType { get; set; }
    public bool FirstSliceSegmentInPic { get; set; }
    public bool NoOutputOfPriorPics { get; set; }
    public int PpsId { get; set; }
    public bool DependentSliceSegment { get; set; }
    public int SliceSegmentAddress { get; set; }
    public HevcSliceType SliceType { get; set; } = HevcSliceType.I;
    public bool PicOutputFlag { get; set; } = true;
    public int ColourPlaneId { get; set; }
    public int PicOrderCntLsb { get; set; }
    public int PicOrderCntVal { get; set; }
    public bool ShortTermRefPicSetSpsFlag { get; set; }
    public HevcShortTermRps? ShortTermRps { get; set; }
    public int NumLongTermSps { get; set; }
    public int NumLongTermPics { get; set; }
    public int[] PocLsbLt { get; set; } = new int[16];
    public bool[] UsedByCurrPicLt { get; set; } = new bool[16];
    public bool[] DeltaPocMsbPresent { get; set; } = new bool[16];
    public int[] DeltaPocMsbCycleLt { get; set; } = new int[16];
    public bool SliceTemporalMvpEnabled { get; set; }
    public bool SliceSaoLumaFlag { get; set; }
    public bool SliceSaoChromaFlag { get; set; }
    public int NumRefIdxL0Active { get; set; } = 1;
    public int NumRefIdxL1Active { get; set; } = 1;
    public bool RefPicListModificationFlagL0 { get; set; }
    public bool RefPicListModificationFlagL1 { get; set; }
    public int[] ListEntryL0 { get; set; } = new int[16];
    public int[] ListEntryL1 { get; set; } = new int[16];
    public bool MvdL1ZeroFlag { get; set; }
    public bool CabacInitFlag { get; set; }
    public bool CollocatedFromL0Flag { get; set; } = true;
    public int CollocatedRefIdx { get; set; }
    public int FiveMinusMaxNumMergeCand { get; set; }
    public int MaxNumMergeCand => 5 - FiveMinusMaxNumMergeCand;
    public int SliceQpDelta { get; set; }
    public int SliceQpY { get; set; } = 26;
    public int SliceCbQpOffset { get; set; }
    public int SliceCrQpOffset { get; set; }
    public bool CuChromaQpOffsetEnabled { get; set; }
    public bool DeblockingFilterOverride { get; set; }
    public bool SliceDeblockingFilterDisabled { get; set; }
    public int SliceBetaOffsetDiv2 { get; set; }
    public int SliceTcOffsetDiv2 { get; set; }
    public bool SliceLoopFilterAcrossSlicesEnabled { get; set; } = true;
    public int[] EntryPointOffsets { get; set; } = [];

    // Explicit weighted prediction (§7.3.6.3)
    public int LumaLog2WeightDenom { get; set; }
    public int ChromaLog2WeightDenom { get; set; }
    public bool[,] LumaWeightFlag { get; } = new bool[2, 16];
    public bool[,] ChromaWeightFlag { get; } = new bool[2, 16];
    public int[,] LumaWeight { get; } = new int[2, 16];
    public int[,] LumaOffset { get; } = new int[2, 16];
    public int[,,] ChromaWeight { get; } = new int[2, 16, 2];
    public int[,,] ChromaOffset { get; } = new int[2, 16, 2];

    public int RbspPayloadByteOffset { get; set; }

    public int InitType => SliceType switch
    {
        HevcSliceType.I => 0,
        HevcSliceType.P => CabacInitFlag ? 2 : 1,
        HevcSliceType.B => CabacInitFlag ? 1 : 2,
        _ => 0
    };

    public bool HasExplicitWeights => LumaLog2WeightDenom != 0 || ChromaLog2WeightDenom != 0 || AnyWeightFlagSet;
    public bool AnyWeightFlagSet { get; set; }

    public void Reset(int nalType)
    {
        NalType = nalType;
        FirstSliceSegmentInPic = false;
        NoOutputOfPriorPics = false;
        PpsId = 0;
        DependentSliceSegment = false;
        SliceSegmentAddress = 0;
        SliceType = HevcSliceType.I;
        PicOutputFlag = true;
        ColourPlaneId = 0;
        PicOrderCntLsb = 0;
        PicOrderCntVal = 0;
        ShortTermRefPicSetSpsFlag = false;
        ShortTermRps = null;
        NumLongTermSps = 0;
        NumLongTermPics = 0;
        SliceTemporalMvpEnabled = false;
        SliceSaoLumaFlag = false;
        SliceSaoChromaFlag = false;
        NumRefIdxL0Active = 1;
        NumRefIdxL1Active = 1;
        RefPicListModificationFlagL0 = false;
        RefPicListModificationFlagL1 = false;
        MvdL1ZeroFlag = false;
        CabacInitFlag = false;
        CollocatedFromL0Flag = true;
        CollocatedRefIdx = 0;
        FiveMinusMaxNumMergeCand = 0;
        SliceQpDelta = 0;
        SliceQpY = 26;
        SliceCbQpOffset = 0;
        SliceCrQpOffset = 0;
        CuChromaQpOffsetEnabled = false;
        DeblockingFilterOverride = false;
        SliceDeblockingFilterDisabled = false;
        SliceBetaOffsetDiv2 = 0;
        SliceTcOffsetDiv2 = 0;
        SliceLoopFilterAcrossSlicesEnabled = true;
        EntryPointOffsets = [];
        if (HasExplicitWeights)
        {
            Array.Clear(LumaWeightFlag);
            Array.Clear(ChromaWeightFlag);
            Array.Clear(LumaWeight);
            Array.Clear(LumaOffset);
            Array.Clear(ChromaWeight);
            Array.Clear(ChromaOffset);
        }
        LumaLog2WeightDenom = 0;
        ChromaLog2WeightDenom = 0;
        AnyWeightFlagSet = false;
        RbspPayloadByteOffset = 0;
    }
}

internal static class HevcSliceHeaderParser
{
    public static bool TryParse(
        ReadOnlySpan<byte> rbsp,
        int nalType,
        IReadOnlyDictionary<int, HevcSps> spsMap,
        IReadOnlyDictionary<int, HevcPps> ppsMap,
        HevcSliceHeader? prevIndependent,
        out HevcSliceHeader? header,
        out HevcSps? sps,
        out HevcPps? pps,
        HevcSliceHeader? reusable = null)
    {
        header = null;
        sps = null;
        pps = null;
        if (rbsp.Length == 0) return false;

        var br = new HevcBitReader(rbsp);
        HevcSliceHeader h;
        if (reusable is not null && !ReferenceEquals(reusable, prevIndependent))
        {
            h = reusable;
            h.Reset(nalType);
        }
        else
        {
            h = new HevcSliceHeader { NalType = nalType };
        }
        h.FirstSliceSegmentInPic = br.ReadFlag();
        if (HevcCoreBitStream.IsIrapNal(nalType))
            h.NoOutputOfPriorPics = br.ReadFlag();

        h.PpsId = br.ReadUe();
        if (!ppsMap.TryGetValue(h.PpsId, out pps)) return false;
        if (!spsMap.TryGetValue(pps.SpsId, out sps)) return false;
        pps.EnsureTileTables(sps);

        if (!h.FirstSliceSegmentInPic)
        {
            if (pps.DependentSliceSegmentsEnabled)
                h.DependentSliceSegment = br.ReadFlag();
            int addrBits = CeilLog2(sps.PicSizeInCtbsY);
            h.SliceSegmentAddress = addrBits > 0 ? (int)br.ReadBits(addrBits) : 0;
        }

        if (h.DependentSliceSegment && prevIndependent is not null)
        {
            CopyIndependentFields(prevIndependent, h);
        }
        else
        {
            if (pps.NumExtraSliceHeaderBits > 0)
                br.SkipBits(pps.NumExtraSliceHeaderBits);

            int sliceTypeVal = br.ReadUe();
            if (sliceTypeVal > 2) return false;
            h.SliceType = (HevcSliceType)sliceTypeVal;

            if (pps.OutputFlagPresent)
                h.PicOutputFlag = br.ReadFlag();
            if (sps.SeparateColourPlane)
                h.ColourPlaneId = (int)br.ReadBits(2);

            if (!HevcCoreBitStream.IsIdrNal(nalType))
            {
                h.PicOrderCntLsb = (int)br.ReadBits(sps.Log2MaxPicOrderCntLsb);
                h.ShortTermRefPicSetSpsFlag = br.ReadFlag();
                if (!h.ShortTermRefPicSetSpsFlag)
                {
                    h.ShortTermRps = HevcParameterParser.ParseShortTermRps(
                        ref br, sps.ShortTermRpsList.Count, sps.ShortTermRpsList.Count, sps.ShortTermRpsList);
                }
                else if (sps.ShortTermRpsList.Count > 0)
                {
                    int idxBits = CeilLog2(sps.ShortTermRpsList.Count);
                    int idx = idxBits > 0 ? (int)br.ReadBits(idxBits) : 0;
                    h.ShortTermRps = sps.ShortTermRpsList[Math.Clamp(idx, 0, sps.ShortTermRpsList.Count - 1)];
                }

                if (sps.LongTermRefPicsPresent)
                {
                    if (sps.NumLongTermRefPicsSps > 0)
                        h.NumLongTermSps = br.ReadUe();
                    h.NumLongTermPics = br.ReadUe();
                    int totalLt = Math.Min(16, h.NumLongTermSps + h.NumLongTermPics);
                    int spsLtBits = CeilLog2(Math.Max(1, sps.NumLongTermRefPicsSps));
                    for (int i = 0; i < totalLt; i++)
                    {
                        if (i < h.NumLongTermSps)
                        {
                            int ltIdx = sps.NumLongTermRefPicsSps > 1 ? (int)br.ReadBits(spsLtBits) : 0;
                            ltIdx = Math.Clamp(ltIdx, 0, 31);
                            h.PocLsbLt[i] = sps.LtRefPicPocLsbSps[ltIdx];
                            h.UsedByCurrPicLt[i] = sps.UsedByCurrPicLtSps[ltIdx];
                        }
                        else
                        {
                            h.PocLsbLt[i] = (int)br.ReadBits(sps.Log2MaxPicOrderCntLsb);
                            h.UsedByCurrPicLt[i] = br.ReadFlag();
                        }
                        h.DeltaPocMsbPresent[i] = br.ReadFlag();
                        if (h.DeltaPocMsbPresent[i])
                            h.DeltaPocMsbCycleLt[i] = br.ReadUe();
                    }
                }

                if (sps.TemporalMvpEnabled)
                    h.SliceTemporalMvpEnabled = br.ReadFlag();
            }

            if (sps.SaoEnabled)
            {
                h.SliceSaoLumaFlag = br.ReadFlag();
                if (sps.ChromaArrayType != 0)
                    h.SliceSaoChromaFlag = br.ReadFlag();
            }

            if (h.SliceType is HevcSliceType.P or HevcSliceType.B)
            {
                bool overrideActive = br.ReadFlag();
                if (overrideActive)
                {
                    h.NumRefIdxL0Active = br.ReadUe() + 1;
                    if (h.SliceType == HevcSliceType.B)
                        h.NumRefIdxL1Active = br.ReadUe() + 1;
                }
                else
                {
                    h.NumRefIdxL0Active = pps.NumRefIdxL0DefaultActive;
                    h.NumRefIdxL1Active = h.SliceType == HevcSliceType.B ? pps.NumRefIdxL1DefaultActive : 0;
                }
                h.NumRefIdxL0Active = Math.Clamp(h.NumRefIdxL0Active, 1, 15);
                h.NumRefIdxL1Active = Math.Clamp(h.NumRefIdxL1Active, 0, 15);

                int numPocTotalCurr = ComputeNumPocTotalCurr(h);
                if (pps.ListsModificationPresent && numPocTotalCurr > 1)
                {
                    int entryBits = CeilLog2(numPocTotalCurr);
                    h.RefPicListModificationFlagL0 = br.ReadFlag();
                    if (h.RefPicListModificationFlagL0)
                    {
                        for (int i = 0; i < h.NumRefIdxL0Active; i++)
                            h.ListEntryL0[i] = entryBits > 0 ? (int)br.ReadBits(entryBits) : 0;
                    }
                    if (h.SliceType == HevcSliceType.B)
                    {
                        h.RefPicListModificationFlagL1 = br.ReadFlag();
                        if (h.RefPicListModificationFlagL1)
                        {
                            for (int i = 0; i < h.NumRefIdxL1Active; i++)
                                h.ListEntryL1[i] = entryBits > 0 ? (int)br.ReadBits(entryBits) : 0;
                        }
                    }
                }

                if (h.SliceType == HevcSliceType.B)
                    h.MvdL1ZeroFlag = br.ReadFlag();
                if (pps.CabacInitPresent)
                    h.CabacInitFlag = br.ReadFlag();
                if (h.SliceTemporalMvpEnabled)
                {
                    if (h.SliceType == HevcSliceType.B)
                        h.CollocatedFromL0Flag = br.ReadFlag();
                    int maxCol = h.CollocatedFromL0Flag ? h.NumRefIdxL0Active : h.NumRefIdxL1Active;
                    if (maxCol > 1)
                        h.CollocatedRefIdx = br.ReadUe();
                }

                if ((pps.WeightedPredFlag && h.SliceType == HevcSliceType.P) ||
                    (pps.WeightedBipredFlag && h.SliceType == HevcSliceType.B))
                {
                    ParsePredWeightTable(ref br, sps, h);
                }

                h.FiveMinusMaxNumMergeCand = Math.Clamp(br.ReadUe(), 0, 4);
            }

            h.SliceQpDelta = br.ReadSe();
            h.SliceQpY = Math.Clamp(pps.InitQp + h.SliceQpDelta, -sps.QpBdOffsetY, 51);
            if (pps.SliceChromaQpOffsetsPresent)
            {
                h.SliceCbQpOffset = br.ReadSe();
                h.SliceCrQpOffset = br.ReadSe();
            }
            if (pps.ChromaQpOffsetListEnabled)
                h.CuChromaQpOffsetEnabled = br.ReadFlag();

            if (pps.DeblockingFilterOverrideEnabled)
                h.DeblockingFilterOverride = br.ReadFlag();
            if (h.DeblockingFilterOverride)
            {
                h.SliceDeblockingFilterDisabled = br.ReadFlag();
                if (!h.SliceDeblockingFilterDisabled)
                {
                    h.SliceBetaOffsetDiv2 = br.ReadSe();
                    h.SliceTcOffsetDiv2 = br.ReadSe();
                }
            }
            else
            {
                h.SliceDeblockingFilterDisabled = pps.DeblockingFilterDisabled;
                h.SliceBetaOffsetDiv2 = pps.BetaOffsetDiv2;
                h.SliceTcOffsetDiv2 = pps.TcOffsetDiv2;
            }

            if (pps.LoopFilterAcrossSlicesEnabled &&
                (h.SliceSaoLumaFlag || h.SliceSaoChromaFlag || !h.SliceDeblockingFilterDisabled))
            {
                h.SliceLoopFilterAcrossSlicesEnabled = br.ReadFlag();
            }
            else
            {
                h.SliceLoopFilterAcrossSlicesEnabled = pps.LoopFilterAcrossSlicesEnabled;
            }
        }

        if (pps.TilesEnabled || pps.EntropyCodingSyncEnabled)
        {
            int numEntryPoints = br.ReadUe();
            if (numEntryPoints > 0 && numEntryPoints < 16384)
            {
                int offsetLen = br.ReadUe() + 1;
                h.EntryPointOffsets = new int[numEntryPoints];
                for (int i = 0; i < numEntryPoints; i++)
                    h.EntryPointOffsets[i] = (int)br.ReadBits(offsetLen) + 1;
            }
        }

        if (pps.SliceSegmentHeaderExtensionPresent)
        {
            int extLen = br.ReadUe();
            if (extLen < 0 || extLen > 1024) return false;
            for (int i = 0; i < extLen; i++)
                br.SkipBits(8);
        }

        br.ReadByteAlignment();
        if (br.BitsRemaining < 0) return false;
        h.RbspPayloadByteOffset = br.BitPosition >> 3;

        header = h;
        return true;
    }

    private static void CopyIndependentFields(HevcSliceHeader src, HevcSliceHeader dst)
    {
        dst.SliceType = src.SliceType;
        dst.PicOutputFlag = src.PicOutputFlag;
        dst.ColourPlaneId = src.ColourPlaneId;
        dst.PicOrderCntLsb = src.PicOrderCntLsb;
        dst.PicOrderCntVal = src.PicOrderCntVal;
        dst.ShortTermRefPicSetSpsFlag = src.ShortTermRefPicSetSpsFlag;
        dst.ShortTermRps = src.ShortTermRps;
        dst.NumLongTermSps = src.NumLongTermSps;
        dst.NumLongTermPics = src.NumLongTermPics;
        dst.SliceTemporalMvpEnabled = src.SliceTemporalMvpEnabled;
        dst.SliceSaoLumaFlag = src.SliceSaoLumaFlag;
        dst.SliceSaoChromaFlag = src.SliceSaoChromaFlag;
        dst.NumRefIdxL0Active = src.NumRefIdxL0Active;
        dst.NumRefIdxL1Active = src.NumRefIdxL1Active;
        dst.MvdL1ZeroFlag = src.MvdL1ZeroFlag;
        dst.CabacInitFlag = src.CabacInitFlag;
        dst.CollocatedFromL0Flag = src.CollocatedFromL0Flag;
        dst.CollocatedRefIdx = src.CollocatedRefIdx;
        dst.FiveMinusMaxNumMergeCand = src.FiveMinusMaxNumMergeCand;
        dst.SliceQpDelta = src.SliceQpDelta;
        dst.SliceQpY = src.SliceQpY;
        dst.SliceCbQpOffset = src.SliceCbQpOffset;
        dst.SliceCrQpOffset = src.SliceCrQpOffset;
        dst.CuChromaQpOffsetEnabled = src.CuChromaQpOffsetEnabled;
        dst.SliceDeblockingFilterDisabled = src.SliceDeblockingFilterDisabled;
        dst.SliceBetaOffsetDiv2 = src.SliceBetaOffsetDiv2;
        dst.SliceTcOffsetDiv2 = src.SliceTcOffsetDiv2;
        dst.SliceLoopFilterAcrossSlicesEnabled = src.SliceLoopFilterAcrossSlicesEnabled;
        dst.LumaLog2WeightDenom = src.LumaLog2WeightDenom;
        dst.ChromaLog2WeightDenom = src.ChromaLog2WeightDenom;
        dst.AnyWeightFlagSet = src.AnyWeightFlagSet;
        Array.Copy(src.LumaWeightFlag, dst.LumaWeightFlag, dst.LumaWeightFlag.Length);
        Array.Copy(src.ChromaWeightFlag, dst.ChromaWeightFlag, dst.ChromaWeightFlag.Length);
        Array.Copy(src.LumaWeight, dst.LumaWeight, dst.LumaWeight.Length);
        Array.Copy(src.LumaOffset, dst.LumaOffset, dst.LumaOffset.Length);
        Array.Copy(src.ChromaWeight, dst.ChromaWeight, dst.ChromaWeight.Length);
        Array.Copy(src.ChromaOffset, dst.ChromaOffset, dst.ChromaOffset.Length);
        dst.RefPicListModificationFlagL0 = src.RefPicListModificationFlagL0;
        dst.RefPicListModificationFlagL1 = src.RefPicListModificationFlagL1;
        Array.Copy(src.ListEntryL0, dst.ListEntryL0, dst.ListEntryL0.Length);
        Array.Copy(src.ListEntryL1, dst.ListEntryL1, dst.ListEntryL1.Length);
    }

    private static void ParsePredWeightTable(ref HevcBitReader br, HevcSps sps, HevcSliceHeader h)
    {
        h.LumaLog2WeightDenom = br.ReadUe();
        int deltaChromaDenom = 0;
        if (sps.ChromaArrayType != 0)
            deltaChromaDenom = br.ReadSe();
        h.ChromaLog2WeightDenom = Math.Clamp(h.LumaLog2WeightDenom + deltaChromaDenom, 0, 7);

        int lumaDef = 1 << h.LumaLog2WeightDenom;
        int chromaDef = 1 << h.ChromaLog2WeightDenom;
        int maxShift = 1 << (sps.BitDepthChroma - 1);

        ParseList(ref br, sps, h, 0, h.NumRefIdxL0Active, lumaDef, chromaDef, maxShift);
        if (h.SliceType == HevcSliceType.B)
            ParseList(ref br, sps, h, 1, h.NumRefIdxL1Active, lumaDef, chromaDef, maxShift);

        static void ParseList(ref HevcBitReader b, HevcSps s, HevcSliceHeader sh, int list, int numRef, int lDef, int cDef, int cShift)
        {
            for (int i = 0; i < numRef && i < 16; i++)
            {
                sh.LumaWeightFlag[list, i] = b.ReadFlag();
                if (sh.LumaWeightFlag[list, i]) sh.AnyWeightFlagSet = true;
            }
            if (s.ChromaArrayType != 0)
            {
                for (int i = 0; i < numRef && i < 16; i++)
                {
                    sh.ChromaWeightFlag[list, i] = b.ReadFlag();
                    if (sh.ChromaWeightFlag[list, i]) sh.AnyWeightFlagSet = true;
                }
            }
            for (int i = 0; i < numRef && i < 16; i++)
            {
                if (sh.LumaWeightFlag[list, i])
                {
                    sh.LumaWeight[list, i] = lDef + b.ReadSe();
                    sh.LumaOffset[list, i] = b.ReadSe();
                }
                else
                {
                    sh.LumaWeight[list, i] = lDef;
                    sh.LumaOffset[list, i] = 0;
                }
                if (sh.ChromaWeightFlag[list, i])
                {
                    for (int j = 0; j < 2; j++)
                    {
                        sh.ChromaWeight[list, i, j] = cDef + b.ReadSe();
                        int deltaOff = b.ReadSe();
                        sh.ChromaOffset[list, i, j] = Math.Clamp(
                            cShift + deltaOff - ((cShift * sh.ChromaWeight[list, i, j]) >> sh.ChromaLog2WeightDenom),
                            -cShift, cShift - 1);
                    }
                }
                else
                {
                    for (int j = 0; j < 2; j++)
                    {
                        sh.ChromaWeight[list, i, j] = cDef;
                        sh.ChromaOffset[list, i, j] = 0;
                    }
                }
            }
        }
    }

    public static int ComputeNumPocTotalCurr(HevcSliceHeader h)
    {
        int cnt = 0;
        if (h.ShortTermRps is not null)
        {
            for (int i = 0; i < h.ShortTermRps.NumNegativePics; i++)
                if (h.ShortTermRps.UsedByCurrPicS0[i]) cnt++;
            for (int i = 0; i < h.ShortTermRps.NumPositivePics; i++)
                if (h.ShortTermRps.UsedByCurrPicS1[i]) cnt++;
        }
        int totalLt = Math.Min(16, h.NumLongTermSps + h.NumLongTermPics);
        for (int i = 0; i < totalLt; i++)
            if (h.UsedByCurrPicLt[i]) cnt++;
        return cnt;
    }

    public static int CeilLog2(int v)
    {
        if (v <= 1) return 0;
        return 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(v - 1));
    }
}
