namespace Morion.Graphics.Imaging.NextGen;

/// <summary>
/// 建構符合 ITU-T H.265 §7.3.2 與 ISO/IEC 14496-15 §8.3.3.1 語法的 HEVC 參數集（VPS / SPS / PPS）NAL 單元與 <c>hvcC</c> 記錄
/// （可被 <see cref="HevcParameterSetParser"/> 與外部解析器讀取）。
/// </summary>
internal static class HevcParameterSetBuilder
{
    private const int GeneralLevelIdc = 120; // Level 4.0

    public static byte[] BuildVps(int chromaFormatIdc)
    {
        var bw = new HevcBitWriter();
        bw.WriteBits(0, 4); // vps_video_parameter_set_id
        bw.WriteBits(1, 1); // vps_base_layer_internal_flag
        bw.WriteBits(1, 1); // vps_base_layer_available_flag
        bw.WriteBits(0, 6); // vps_max_layers_minus1
        bw.WriteBits(0, 3); // vps_max_sub_layers_minus1
        bw.WriteBits(1, 1); // vps_temporal_id_nesting_flag
        bw.WriteBits(0xFFFF, 16); // vps_reserved_0xffff_16bits
        WriteProfileTierLevel(bw, ProfileIdcFor(chromaFormatIdc));
        bw.WriteBits(1, 1); // vps_sub_layer_ordering_info_present_flag
        bw.WriteUe(0); bw.WriteUe(0); bw.WriteUe(0); // max_dec_pic_buffering_minus1, max_num_reorder_pics, max_latency_increase_plus1
        bw.WriteBits(0, 6); // vps_max_layer_id
        bw.WriteUe(0); // vps_num_layer_sets_minus1
        bw.WriteBits(0, 1); // vps_timing_info_present_flag
        bw.WriteBits(0, 1); // vps_extension_flag
        bw.WriteRbspTrailingBits();
        return WrapNalu(32, bw.ToRbspArray());
    }

    public static byte[] BuildSps(int width, int height, int chromaFormatIdc)
    {
        var bw = new HevcBitWriter();
        bw.WriteBits(0, 4); // sps_video_parameter_set_id
        bw.WriteBits(0, 3); // sps_max_sub_layers_minus1
        bw.WriteBits(1, 1); // sps_temporal_id_nesting_flag
        WriteProfileTierLevel(bw, ProfileIdcFor(chromaFormatIdc));
        bw.WriteUe(0); // sps_seq_parameter_set_id
        bw.WriteUe(chromaFormatIdc);
        if (chromaFormatIdc == 3) bw.WriteBits(0, 1); // separate_colour_plane_flag
        bw.WriteUe(width);
        bw.WriteUe(height);
        bw.WriteBits(0, 1); // conformance_window_flag
        bw.WriteUe(0); // bit_depth_luma_minus8
        bw.WriteUe(0); // bit_depth_chroma_minus8
        bw.WriteUe(4); // log2_max_pic_order_cnt_lsb_minus4
        bw.WriteBits(1, 1); // sps_sub_layer_ordering_info_present_flag
        bw.WriteUe(0); bw.WriteUe(0); bw.WriteUe(0);
        bw.WriteUe(0); // log2_min_luma_coding_block_size_minus3 (8)
        bw.WriteUe(3); // log2_diff_max_min_luma_coding_block_size (CTB 64)
        bw.WriteUe(0); // log2_min_luma_transform_block_size_minus2 (4)
        bw.WriteUe(3); // log2_diff_max_min_luma_transform_block_size (32)
        bw.WriteUe(0); // max_transform_hierarchy_depth_inter
        bw.WriteUe(0); // max_transform_hierarchy_depth_intra
        bw.WriteBits(0, 1); // scaling_list_enabled_flag
        bw.WriteBits(0, 1); // amp_enabled_flag
        bw.WriteBits(0, 1); // sample_adaptive_offset_enabled_flag
        bw.WriteBits(0, 1); // pcm_enabled_flag
        bw.WriteUe(0); // num_short_term_ref_pic_sets
        bw.WriteBits(0, 1); // long_term_ref_pics_present_flag
        bw.WriteBits(0, 1); // sps_temporal_mvp_enabled_flag
        bw.WriteBits(0, 1); // strong_intra_smoothing_enabled_flag
        bw.WriteBits(0, 1); // vui_parameters_present_flag
        bw.WriteBits(0, 1); // sps_extension_present_flag
        bw.WriteRbspTrailingBits();
        return WrapNalu(33, bw.ToRbspArray());
    }

    public static byte[] BuildPps(int qp)
    {
        var bw = new HevcBitWriter();
        bw.WriteUe(0); // pps_pic_parameter_set_id
        bw.WriteUe(0); // pps_seq_parameter_set_id
        bw.WriteBits(0, 1); // dependent_slice_segments_enabled_flag
        bw.WriteBits(0, 1); // output_flag_present_flag
        bw.WriteBits(0, 3); // num_extra_slice_header_bits
        bw.WriteBits(0, 1); // sign_data_hiding_enabled_flag
        bw.WriteBits(0, 1); // cabac_init_present_flag
        bw.WriteUe(0); bw.WriteUe(0); // num_ref_idx_l0/l1_default_active_minus1
        bw.WriteSe(qp - 26); // init_qp_minus26
        bw.WriteBits(0, 1); // constrained_intra_pred_flag
        bw.WriteBits(0, 1); // transform_skip_enabled_flag
        bw.WriteBits(0, 1); // cu_qp_delta_enabled_flag
        bw.WriteSe(0); bw.WriteSe(0); // pps_cb_qp_offset, pps_cr_qp_offset
        bw.WriteBits(0, 1); // pps_slice_chroma_qp_offsets_present_flag
        bw.WriteBits(0, 1); // weighted_pred_flag
        bw.WriteBits(0, 1); // weighted_bipred_flag
        bw.WriteBits(0, 1); // transquant_bypass_enabled_flag
        bw.WriteBits(0, 1); // tiles_enabled_flag
        bw.WriteBits(0, 1); // entropy_coding_sync_enabled_flag
        bw.WriteBits(0, 1); // pps_loop_filter_across_slices_enabled_flag
        bw.WriteBits(0, 1); // deblocking_filter_control_present_flag
        bw.WriteBits(0, 1); // pps_scaling_list_data_present_flag
        bw.WriteBits(0, 1); // lists_modification_present_flag
        bw.WriteUe(0); // log2_parallel_merge_level_minus2
        bw.WriteBits(0, 1); // slice_segment_header_extension_present_flag
        bw.WriteBits(0, 1); // pps_extension_present_flag
        bw.WriteRbspTrailingBits();
        return WrapNalu(34, bw.ToRbspArray());
    }

    /// <summary>建構 <c>hvcC</c>（22 位元組固定標頭 + VPS/SPS/PPS 三個 NAL 單元陣列）。</summary>
    public static byte[] BuildHvcC(byte[] vps, byte[] sps, byte[] pps, int chromaFormatIdc)
    {
        int profileIdc = ProfileIdcFor(chromaFormatIdc);
        using var ms = new MemoryStream(64 + vps.Length + sps.Length + pps.Length);
        ms.WriteByte(1); // configurationVersion
        ms.WriteByte((byte)profileIdc); // general_profile_space(2)=0, tier(1)=0, profile_idc(5)
        uint compat = 1u << (31 - profileIdc);
        ms.WriteByte((byte)(compat >> 24)); ms.WriteByte((byte)(compat >> 16)); ms.WriteByte((byte)(compat >> 8)); ms.WriteByte((byte)compat);
        ms.WriteByte(0x90); // progressive_source=1, interlaced=0, non_packed=0, frame_only=1
        ms.Write([0, 0, 0, 0, 0]); // remaining general_constraint_indicator_flags (48 bits total)
        ms.WriteByte(GeneralLevelIdc);
        ms.WriteByte(0xF0); ms.WriteByte(0x00); // reserved(4)=1111, min_spatial_segmentation_idc(12)=0
        ms.WriteByte(0xFC); // reserved(6) + parallelismType(2)=0
        ms.WriteByte((byte)(0xFC | (chromaFormatIdc & 3))); // reserved(6) + chromaFormat(2)
        ms.WriteByte(0xF8); // reserved(5) + bitDepthLumaMinus8(3)=0
        ms.WriteByte(0xF8); // reserved(5) + bitDepthChromaMinus8(3)=0
        ms.WriteByte(0); ms.WriteByte(0); // avgFrameRate
        ms.WriteByte(0x0F); // constantFrameRate(2)=0, numTemporalLayers(3)=1, temporalIdNested(1)=1, lengthSizeMinusOne(2)=3
        ms.WriteByte(3); // numOfArrays
        WriteArray(ms, 32, vps);
        WriteArray(ms, 33, sps);
        WriteArray(ms, 34, pps);
        return ms.ToArray();

        static void WriteArray(MemoryStream m, byte naluType, byte[] nalu)
        {
            m.WriteByte((byte)(0x80 | naluType)); // array_completeness=1, reserved=0, NAL_unit_type
            m.WriteByte(0); m.WriteByte(1); // numNalus
            m.WriteByte((byte)(nalu.Length >> 8)); m.WriteByte((byte)(nalu.Length & 0xFF));
            m.Write(nalu);
        }
    }

    public static byte[] WrapNalu(int nalType, byte[] rbsp)
    {
        byte[] escaped = HevcBitstreamPrimitives.EscapeRbsp(rbsp);
        byte[] nalu = new byte[2 + escaped.Length];
        nalu[0] = (byte)((nalType & 0x3F) << 1);
        nalu[1] = 0x01; // nuh_layer_id = 0, nuh_temporal_id_plus1 = 1
        escaped.CopyTo(nalu, 2);
        return nalu;
    }

    private static int ProfileIdcFor(int chromaFormatIdc) => chromaFormatIdc == 1 ? 1 : 4; // Main : RExt (4:0:0 / 4:4:4)

    private static void WriteProfileTierLevel(HevcBitWriter bw, int profileIdc)
    {
        bw.WriteBits(0, 2); // general_profile_space
        bw.WriteBits(0, 1); // general_tier_flag
        bw.WriteBits(profileIdc, 5);
        bw.WriteBits(unchecked((int)(1u << (31 - profileIdc))), 32); // general_profile_compatibility_flag[0..31]
        bw.WriteBits(1, 1); // general_progressive_source_flag
        bw.WriteBits(0, 1); // general_interlaced_source_flag
        bw.WriteBits(0, 1); // general_non_packed_constraint_flag
        bw.WriteBits(1, 1); // general_frame_only_constraint_flag
        bw.WriteBits(0, 32); bw.WriteBits(0, 12); // 43 reserved/constraint bits + 1 reserved/inbld bit = 44 bits
        bw.WriteBits(GeneralLevelIdc, 8);
    }
}
