namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>ITU-T H.264 Sequence Parameter Set（Constrained Baseline 子集）。</summary>
internal sealed class AvcSps
{
    public int ProfileIdc { get; init; } = 66;
    public int ConstraintSetFlags { get; init; } = 0xC0;
    public int LevelIdc { get; init; } = 31;
    public int SpsId { get; init; }
    public int ChromaFormatIdc { get; init; } = 1;
    public int BitDepthLuma { get; init; } = 8;
    public int BitDepthChroma { get; init; } = 8;
    public int Log2MaxFrameNumMinus4 { get; init; }
    public int MaxFrameNum => 1 << (Log2MaxFrameNumMinus4 + 4);
    public int PicOrderCntType { get; init; } = 2;
    public int Log2MaxPicOrderCntLsbMinus4 { get; init; }
    public int MaxNumRefFrames { get; init; } = 1;
    public int PicWidthInMbs { get; init; }
    public int PicHeightInMapUnits { get; init; }
    public bool FrameMbsOnlyFlag { get; init; } = true;
    public bool Direct8x8InferenceFlag { get; init; } = true;
    public int CropLeft { get; init; }
    public int CropRight { get; init; }
    public int CropTop { get; init; }
    public int CropBottom { get; init; }
    public bool VuiPresent { get; init; }
    public bool VideoFullRangeFlag { get; init; }
    public bool ColourDescriptionPresent { get; init; }
    public int ColourPrimaries { get; init; } = 6;
    public int TransferCharacteristics { get; init; } = 6;
    public int MatrixCoefficients { get; init; } = 6;

    public int CodedWidth => PicWidthInMbs * 16;
    public int CodedHeight => PicHeightInMapUnits * 16;
    public int CroppedWidth => Math.Max(1, CodedWidth - (CropLeft + CropRight) * 2);
    public int CroppedHeight => Math.Max(1, CodedHeight - (CropTop + CropBottom) * 2);
}

/// <summary>ITU-T H.264 Picture Parameter Set（CAVLC Baseline 子集）。</summary>
internal sealed class AvcPps
{
    public int PpsId { get; init; }
    public int SpsId { get; init; }
    public bool EntropyCodingModeFlag { get; init; }
    public bool BottomFieldPicOrderInFramePresentFlag { get; init; }
    public int NumSliceGroupsMinus1 { get; init; }
    public int NumRefIdxL0DefaultActiveMinus1 { get; init; }
    public int NumRefIdxL1DefaultActiveMinus1 { get; init; }
    public bool WeightedPredFlag { get; init; }
    public int WeightedBipredIdc { get; init; }
    public int PicInitQpMinus26 { get; init; }
    public int PicInitQsMinus26 { get; init; }
    public int ChromaQpIndexOffset { get; init; }
    public bool DeblockingFilterControlPresentFlag { get; init; } = true;
    public bool ConstrainedIntraPredFlag { get; init; }
    public bool RedundantPicCntPresentFlag { get; init; }
}

/// <summary>ITU-T H.264 Slice Header（值型別以避免每影格堆積配置）。</summary>
internal readonly struct AvcSliceHeader
{
    public int FirstMbInSlice { get; init; }
    public int SliceType { get; init; } // 0=P, 2=I, 5=all-P, 7=all-I
    public int PpsId { get; init; }
    public int FrameNum { get; init; }
    public int IdrPicId { get; init; }
    public int NumRefIdxL0ActiveMinus1 { get; init; }
    public int SliceQp { get; init; }
    public int DisableDeblockingFilterIdc { get; init; }
    public int SliceAlphaC0OffsetDiv2 { get; init; }
    public int SliceBetaOffsetDiv2 { get; init; }
    public bool IsIdr { get; init; }
    public int NalRefIdc { get; init; }

    public int NormalizedSliceType => SliceType % 5;
    public bool IsISlice => NormalizedSliceType == 2;
    public bool IsPSlice => NormalizedSliceType == 0;
}

/// <summary>SPS / PPS / SliceHeader 解析器與產生器（Constrained Baseline, <c>profile_idc=66</c>, <c>constraint_set1_flag=1</c>）。</summary>
internal static class AvcParameters
{
    public const int SliceTypeP = 0;
    public const int SliceTypeI = 2;
    public const int SliceTypeAllP = 5;
    public const int SliceTypeAllI = 7;

    /// <summary>依解析度選擇合適之 H.264 Level IDC。</summary>
    public static byte ChooseLevelIdc(int width, int height)
    {
        long mbs = (((long)width + 15L) >> 4) * (((long)height + 15L) >> 4);
        if (mbs <= 99) return 10;
        if (mbs <= 396) return 20;
        if (mbs <= 1620) return 30;
        if (mbs <= 3600) return 31;
        if (mbs <= 8192) return 40;
        return 51;
    }

    /// <summary>產生 Constrained Baseline SPS NAL 單元（不含起始碼或長度前綴）。</summary>
    public static byte[] WriteSps(int width, int height, bool fullRange, int matrixCoefficients = 6)
    {
        int mbW = (width + 15) >> 4;
        int mbH = (height + 15) >> 4;
        int cropRight = (mbW * 16 - width) >> 1;
        int cropBottom = (mbH * 16 - height) >> 1;
        bool hasCrop = cropRight > 0 || cropBottom > 0;
        byte level = ChooseLevelIdc(width, height);

        using var bw = new AvcBitWriter(64);
        bw.WriteBits(66, 8);          // profile_idc = Baseline
        bw.WriteBits(0xC0, 8);        // constraint_set0_flag=1, constraint_set1_flag=1 (Constrained Baseline)
        bw.WriteBits(level, 8);       // level_idc
        bw.WriteUe(0);                // seq_parameter_set_id
        bw.WriteUe(0);                // log2_max_frame_num_minus4 (MaxFrameNum = 16)
        bw.WriteUe(2);                // pic_order_cnt_type = 2 (no B-frames, no POC bits)
        bw.WriteUe(1);                // max_num_ref_frames = 1
        bw.WriteBit(0);               // gaps_in_frame_num_value_allowed_flag
        bw.WriteUe((uint)(mbW - 1));  // pic_width_in_mbs_minus1
        bw.WriteUe((uint)(mbH - 1));  // pic_height_in_map_units_minus1
        bw.WriteBit(1);               // frame_mbs_only_flag
        bw.WriteBit(1);               // direct_8x8_inference_flag
        bw.WriteBit(hasCrop ? 1 : 0); // frame_cropping_flag
        if (hasCrop)
        {
            bw.WriteUe(0);
            bw.WriteUe((uint)cropRight);
            bw.WriteUe(0);
            bw.WriteUe((uint)cropBottom);
        }

        // VUI parameters signalling BT.601 full/limited range explicitly.
        bw.WriteBit(1); // vui_parameters_present_flag
        bw.WriteBit(0); // aspect_ratio_info_present_flag
        bw.WriteBit(0); // overscan_info_present_flag
        bw.WriteBit(1); // video_signal_type_present_flag
        bw.WriteBits(5, 3); // video_format = unspecified
        bw.WriteBit(fullRange ? 1 : 0); // video_full_range_flag
        bw.WriteBit(1); // colour_description_present_flag
        bw.WriteBits((uint)Math.Clamp(matrixCoefficients, 1, 9), 8); // colour_primaries
        bw.WriteBits((uint)Math.Clamp(matrixCoefficients, 1, 9), 8); // transfer_characteristics
        bw.WriteBits((uint)Math.Clamp(matrixCoefficients, 1, 9), 8); // matrix_coefficients
        bw.WriteBit(0); // chroma_loc_info_present_flag
        bw.WriteBit(0); // timing_info_present_flag
        bw.WriteBit(0); // nal_hrd_parameters_present_flag
        bw.WriteBit(0); // vcl_hrd_parameters_present_flag
        bw.WriteBit(0); // pic_struct_present_flag
        bw.WriteBit(0); // bitstream_restriction_flag

        bw.WriteRbspTrailingBits();
        return bw.ToNalUnit(nalRefIdc: 3, nalUnitType: AvcBitStream.NalSps);
    }

    /// <summary>產生 CAVLC Baseline PPS NAL 單元（不含起始碼或長度前綴）。</summary>
    public static byte[] WritePps()
    {
        using var bw = new AvcBitWriter(32);
        bw.WriteUe(0);   // pic_parameter_set_id
        bw.WriteUe(0);   // seq_parameter_set_id
        bw.WriteBit(0);  // entropy_coding_mode_flag = 0 (CAVLC)
        bw.WriteBit(0);  // bottom_field_pic_order_in_frame_present_flag
        bw.WriteUe(0);   // num_slice_groups_minus1
        bw.WriteUe(0);   // num_ref_idx_l0_default_active_minus1
        bw.WriteUe(0);   // num_ref_idx_l1_default_active_minus1
        bw.WriteBit(0);  // weighted_pred_flag
        bw.WriteBits(0, 2); // weighted_bipred_idc
        bw.WriteSe(0);   // pic_init_qp_minus26
        bw.WriteSe(0);   // pic_init_qs_minus26
        bw.WriteSe(0);   // chroma_qp_index_offset
        bw.WriteBit(1);  // deblocking_filter_control_present_flag
        bw.WriteBit(0);  // constrained_intra_pred_flag
        bw.WriteBit(0);  // redundant_pic_cnt_present_flag
        bw.WriteRbspTrailingBits();
        return bw.ToNalUnit(nalRefIdc: 3, nalUnitType: AvcBitStream.NalPps);
    }

    /// <summary>將 Slice Header 寫入 <paramref name="bw"/>。</summary>
    public static void WriteSliceHeader(
        AvcBitWriter bw,
        bool isIdr,
        int frameNum,
        int idrPicId,
        int sliceQp,
        int disableDeblockingFilterIdc)
    {
        bw.WriteUe(0); // first_mb_in_slice
        bw.WriteUe(isIdr ? (uint)SliceTypeAllI : (uint)SliceTypeAllP);
        bw.WriteUe(0); // pic_parameter_set_id
        bw.WriteBits((uint)(frameNum & 0x0F), 4); // log2_max_frame_num_minus4=0 => 4 bits

        if (isIdr)
            bw.WriteUe((uint)(idrPicId & 1));
        else
        {
            bw.WriteBit(0); // num_ref_idx_active_override_flag
            bw.WriteBit(0); // ref_pic_list_modification_flag_l0
        }

        // dec_ref_pic_marking (nal_ref_idc != 0)
        if (isIdr)
        {
            bw.WriteBit(0); // no_output_of_prior_pics_flag
            bw.WriteBit(0); // long_term_reference_flag
        }
        else
        {
            bw.WriteBit(0); // adaptive_ref_pic_marking_mode_flag
        }

        bw.WriteSe(sliceQp - 26); // slice_qp_delta (pic_init_qp_minus26 == 0)
        bw.WriteUe((uint)disableDeblockingFilterIdc);
        if (disableDeblockingFilterIdc != 1)
        {
            bw.WriteSe(0); // slice_alpha_c0_offset_div2
            bw.WriteSe(0); // slice_beta_offset_div2
        }
    }

    /// <summary>解析 SPS NAL 單元（不含起始碼或長度前綴）。</summary>
    public static bool TryParseSps(ReadOnlySpan<byte> nal, out AvcSps? sps)
    {
        sps = null;
        if (nal.Length < 4 || (nal[0] & 0x1F) != AvcBitStream.NalSps)
            return false;

        byte[] rbsp = AvcBitStream.EbspToRbsp(nal[1..]);
        var br = new AvcBitReader(rbsp);
        int profileIdc = (int)br.ReadBits(8);
        int constraints = (int)br.ReadBits(8);
        int levelIdc = (int)br.ReadBits(8);
        uint spsIdU = br.ReadUe();
        if (br.HasError || spsIdU > 31)
            return false;
        int spsId = (int)spsIdU;

        int chromaFormat = 1;
        int bitDepthLuma = 8;
        int bitDepthChroma = 8;
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            uint chromaFormatU = br.ReadUe();
            if (chromaFormatU == 3)
                _ = br.ReadBit(); // separate_colour_plane_flag
            uint bdLumaMinus8 = br.ReadUe();
            uint bdChromaMinus8 = br.ReadUe();
            _ = br.ReadBit(); // qpprime_y_zero_transform_bypass_flag
            bool seqScaling = br.ReadBit() != 0;
            if (br.HasError || seqScaling || chromaFormatU != 1 || bdLumaMinus8 != 0 || bdChromaMinus8 != 0)
                return false; // Scaling matrices / non-4:2:0-8bit unsupported in Baseline decoder.
            chromaFormat = 1;
            bitDepthLuma = 8;
            bitDepthChroma = 8;
        }

        uint log2MaxFrameNumMinus4U = br.ReadUe();
        if (br.HasError || log2MaxFrameNumMinus4U > 12)
            return false;
        int log2MaxFrameNumMinus4 = (int)log2MaxFrameNumMinus4U;

        uint pocTypeU = br.ReadUe();
        int log2MaxPocLsbMinus4 = 0;
        if (pocTypeU == 0)
        {
            uint log2MaxPocU = br.ReadUe();
            if (br.HasError || log2MaxPocU > 12)
                return false;
            log2MaxPocLsbMinus4 = (int)log2MaxPocU;
        }
        else if (pocTypeU == 1)
        {
            _ = br.ReadBit();
            _ = br.ReadSe();
            _ = br.ReadSe();
            uint n = br.ReadUe();
            if (br.HasError || n > 255)
                return false;
            for (uint i = 0; i < n; i++)
                _ = br.ReadSe();
        }
        else if (pocTypeU != 2)
        {
            return false;
        }
        int pocType = (int)pocTypeU;

        uint maxRefU = br.ReadUe();
        if (br.HasError || maxRefU > 16)
            return false;
        int maxRef = (int)maxRefU;
        _ = br.ReadBit(); // gaps_in_frame_num_value_allowed_flag
        uint picWidthInMbsMinus1U = br.ReadUe();
        uint picHeightInMapUnitsMinus1U = br.ReadUe();
        bool frameMbsOnly = br.ReadBit() != 0;
        if (!frameMbsOnly)
            _ = br.ReadBit(); // mb_adaptive_frame_field_flag
        bool direct8x8 = br.ReadBit() != 0;

        uint cropLU = 0, cropRU = 0, cropTU = 0, cropBU = 0;
        if (br.ReadBit() != 0)
        {
            cropLU = br.ReadUe();
            cropRU = br.ReadUe();
            cropTU = br.ReadUe();
            cropBU = br.ReadUe();
        }

        if (br.HasError || !frameMbsOnly || picWidthInMbsMinus1U >= 512 || picHeightInMapUnitsMinus1U >= 512)
            return false;
        int mbW = (int)picWidthInMbsMinus1U + 1;
        int mbH = (int)picHeightInMapUnitsMinus1U + 1;
        if ((long)mbW * mbH > 65536)
            return false;
        if (((ulong)cropLU + cropRU) * 2UL >= (ulong)mbW * 16UL || ((ulong)cropTU + cropBU) * 2UL >= (ulong)mbH * 16UL)
            return false;
        int cropL = (int)cropLU;
        int cropR = (int)cropRU;
        int cropT = (int)cropTU;
        int cropB = (int)cropBU;

        bool vuiPresent = false, fullRange = false, colourDesc = false;
        int primaries = 6, transfer = 6, matrix = 6;
        if (br.BitsRemaining > 0 && br.ReadBit() != 0)
        {
            vuiPresent = true;
            if (br.ReadBit() != 0) // aspect_ratio_info_present
            {
                uint ar = br.ReadBits(8);
                if (ar == 255)
                {
                    _ = br.ReadBits(16);
                    _ = br.ReadBits(16);
                }
            }
            if (br.ReadBit() != 0) // overscan_info_present
                _ = br.ReadBit();
            if (br.ReadBit() != 0) // video_signal_type_present
            {
                _ = br.ReadBits(3); // video_format
                fullRange = br.ReadBit() != 0;
                if (br.ReadBit() != 0) // colour_description_present
                {
                    colourDesc = true;
                    primaries = (int)br.ReadBits(8);
                    transfer = (int)br.ReadBits(8);
                    matrix = (int)br.ReadBits(8);
                }
            }
        }

        if (br.HasError)
            return false;

        sps = new AvcSps
        {
            ProfileIdc = profileIdc,
            ConstraintSetFlags = constraints,
            LevelIdc = levelIdc,
            SpsId = spsId,
            ChromaFormatIdc = chromaFormat,
            BitDepthLuma = bitDepthLuma,
            BitDepthChroma = bitDepthChroma,
            Log2MaxFrameNumMinus4 = log2MaxFrameNumMinus4,
            PicOrderCntType = pocType,
            Log2MaxPicOrderCntLsbMinus4 = log2MaxPocLsbMinus4,
            MaxNumRefFrames = maxRef,
            PicWidthInMbs = mbW,
            PicHeightInMapUnits = mbH,
            FrameMbsOnlyFlag = frameMbsOnly,
            Direct8x8InferenceFlag = direct8x8,
            CropLeft = cropL,
            CropRight = cropR,
            CropTop = cropT,
            CropBottom = cropB,
            VuiPresent = vuiPresent,
            VideoFullRangeFlag = fullRange,
            ColourDescriptionPresent = colourDesc,
            ColourPrimaries = primaries,
            TransferCharacteristics = transfer,
            MatrixCoefficients = matrix
        };
        return true;
    }

    /// <summary>解析 PPS NAL 單元（不含起始碼或長度前綴）。</summary>
    public static bool TryParsePps(ReadOnlySpan<byte> nal, out AvcPps? pps)
    {
        pps = null;
        if (nal.Length < 2 || (nal[0] & 0x1F) != AvcBitStream.NalPps)
            return false;

        byte[] rbsp = AvcBitStream.EbspToRbsp(nal[1..]);
        var br = new AvcBitReader(rbsp);
        uint ppsIdU = br.ReadUe();
        uint spsIdU = br.ReadUe();
        bool entropy = br.ReadBit() != 0;
        bool bottomPoc = br.ReadBit() != 0;
        uint numSliceGroupsU = br.ReadUe();
        if (br.HasError || entropy || numSliceGroupsU != 0 || ppsIdU > 255 || spsIdU > 31)
            return false; // Require CAVLC single slice group (Baseline).
        int ppsId = (int)ppsIdU;
        int spsId = (int)spsIdU;
        int numSliceGroups = 0;

        uint numRefL0U = br.ReadUe();
        uint numRefL1U = br.ReadUe();
        if (br.HasError || numRefL0U > 31 || numRefL1U > 31)
            return false;
        int numRefL0 = (int)numRefL0U;
        int numRefL1 = (int)numRefL1U;
        bool weightedPred = br.ReadBit() != 0;
        int weightedBipred = (int)br.ReadBits(2);
        int initQp = br.ReadSe();
        int initQs = br.ReadSe();
        int chromaQp = br.ReadSe();
        bool deblockCtrl = br.ReadBit() != 0;
        bool constrainedIntra = br.ReadBit() != 0;
        bool redundantPic = br.ReadBit() != 0;

        if (br.HasError || initQp < -26 || initQp > 25 || chromaQp < -12 || chromaQp > 12)
            return false;

        pps = new AvcPps
        {
            PpsId = ppsId,
            SpsId = spsId,
            EntropyCodingModeFlag = entropy,
            BottomFieldPicOrderInFramePresentFlag = bottomPoc,
            NumSliceGroupsMinus1 = numSliceGroups,
            NumRefIdxL0DefaultActiveMinus1 = numRefL0,
            NumRefIdxL1DefaultActiveMinus1 = numRefL1,
            WeightedPredFlag = weightedPred,
            WeightedBipredIdc = weightedBipred,
            PicInitQpMinus26 = initQp,
            PicInitQsMinus26 = initQs,
            ChromaQpIndexOffset = chromaQp,
            DeblockingFilterControlPresentFlag = deblockCtrl,
            ConstrainedIntraPredFlag = constrainedIntra,
            RedundantPicCntPresentFlag = redundantPic
        };
        return true;
    }

    /// <summary>從 Slice RBSP 位元讀取器解析 Slice Header。</summary>
    public static bool TryParseSliceHeader(
        ref AvcBitReader br,
        AvcSps sps,
        AvcPps pps,
        int nalRefIdc,
        bool isIdr,
        out AvcSliceHeader header)
    {
        header = default;
        uint firstMbU = br.ReadUe();
        uint sliceTypeU = br.ReadUe();
        uint ppsIdU = br.ReadUe();
        int frameNum = (int)br.ReadBits(sps.Log2MaxFrameNumMinus4 + 4);
        if (br.HasError || firstMbU > 65536 || sliceTypeU > 9 || ppsIdU != (uint)pps.PpsId)
            return false;
        int firstMb = (int)firstMbU;
        int sliceType = (int)sliceTypeU;
        int ppsId = (int)ppsIdU;

        int normType = sliceType % 5;
        if (normType is not (SliceTypeP or SliceTypeI))
            return false;

        int idrPicId = 0;
        if (isIdr)
        {
            uint idrPicIdU = br.ReadUe();
            if (br.HasError || idrPicIdU > 65535)
                return false;
            idrPicId = (int)idrPicIdU;
        }
        if (sps.PicOrderCntType == 0)
        {
            _ = br.ReadBits(sps.Log2MaxPicOrderCntLsbMinus4 + 4);
            if (pps.BottomFieldPicOrderInFramePresentFlag)
                _ = br.ReadSe();
        }
        if (pps.RedundantPicCntPresentFlag)
            _ = br.ReadUe();

        int numRefL0Minus1 = pps.NumRefIdxL0DefaultActiveMinus1;
        if (normType == SliceTypeP)
        {
            if (br.ReadBit() != 0) // num_ref_idx_active_override_flag
            {
                uint overrideRefU = br.ReadUe();
                if (br.HasError || overrideRefU > 31)
                    return false;
                numRefL0Minus1 = (int)overrideRefU;
            }
            if (br.ReadBit() != 0) // ref_pic_list_modification_flag_l0
            {
                int modCount = 0;
                while (!br.HasError)
                {
                    if (++modCount > 32)
                        return false;
                    uint op = br.ReadUe();
                    if (op == 3) break;
                    if (op is 0 or 1 or 2) _ = br.ReadUe();
                    else return false;
                }
            }
        }

        if (nalRefIdc != 0)
        {
            if (isIdr)
            {
                _ = br.ReadBit(); // no_output_of_prior_pics_flag
                _ = br.ReadBit(); // long_term_reference_flag
            }
            else if (br.ReadBit() != 0) // adaptive_ref_pic_marking_mode_flag
            {
                int mmcoCount = 0;
                while (!br.HasError)
                {
                    if (++mmcoCount > 64)
                        return false;
                    uint op = br.ReadUe();
                    if (op == 0) break;
                    if (op is 1 or 3) _ = br.ReadUe();
                    if (op == 2) _ = br.ReadUe();
                    if (op is 3 or 6) _ = br.ReadUe();
                    if (op == 4) _ = br.ReadUe();
                    if (op > 6) return false;
                }
            }
        }

        int sliceQpDelta = br.ReadSe();
        long sliceQpLong = 26L + pps.PicInitQpMinus26 + sliceQpDelta;
        if (sliceQpDelta is < -51 or > 51 || sliceQpLong is < 0 or > 51)
            return false;
        int sliceQp = (int)sliceQpLong;

        int disableDeblock = 0;
        int alphaOffset = 0;
        int betaOffset = 0;
        if (pps.DeblockingFilterControlPresentFlag)
        {
            uint disableDeblockU = br.ReadUe();
            if (br.HasError || disableDeblockU > 2)
                return false;
            disableDeblock = (int)disableDeblockU;
            if (disableDeblock != 1)
            {
                alphaOffset = br.ReadSe();
                betaOffset = br.ReadSe();
            }
        }

        if (br.HasError)
            return false;

        header = new AvcSliceHeader
        {
            FirstMbInSlice = firstMb,
            SliceType = sliceType,
            PpsId = ppsId,
            FrameNum = frameNum,
            IdrPicId = idrPicId,
            NumRefIdxL0ActiveMinus1 = numRefL0Minus1,
            SliceQp = sliceQp,
            DisableDeblockingFilterIdc = disableDeblock,
            SliceAlphaC0OffsetDiv2 = alphaOffset,
            SliceBetaOffsetDiv2 = betaOffset,
            IsIdr = isIdr,
            NalRefIdc = nalRefIdc
        };
        return true;
    }
}
