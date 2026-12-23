using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging.NextGen;

/// <summary>ITU-T H.265 §7.3.2.2 序列參數集（SPS）解析結果（涵蓋至 <c>num_short_term_ref_pic_sets</c> 為止之欄位）。</summary>
internal sealed class HevcSpsInfo
{
    public int VpsId { get; init; }
    public int SpsId { get; init; }
    public int MaxSubLayersMinus1 { get; init; }
    public int GeneralProfileIdc { get; init; }
    public int GeneralLevelIdc { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int ChromaFormatIdc { get; init; } = 1;
    public bool SeparateColourPlane { get; init; }
    public int CropLeft { get; init; }
    public int CropRight { get; init; }
    public int CropTop { get; init; }
    public int CropBottom { get; init; }
    public int BitDepthLuma { get; init; } = 8;
    public int BitDepthChroma { get; init; } = 8;
    public int Log2MinCbSize { get; init; } = 3;
    public int Log2CtbSize { get; init; } = 6;
    public int Log2MinTbSize { get; init; } = 2;
    public int Log2MaxTbSize { get; init; } = 5;
    public bool ScalingListEnabled { get; init; }
    public bool AmpEnabled { get; init; }
    public bool SaoEnabled { get; init; }
    public bool PcmEnabled { get; init; }
    public int NumShortTermRefPicSets { get; init; }

    /// <summary>ChromaArrayType（<c>separate_colour_plane_flag</c> = 1 時視為 0）。</summary>
    public int ChromaArrayType => SeparateColourPlane ? 0 : ChromaFormatIdc;

    /// <summary>Conformance window 水平單位 SubWidthC（規格 Table 6-1）。</summary>
    public int SubWidthC => ChromaArrayType is 1 or 2 ? 2 : 1;

    /// <summary>Conformance window 垂直單位 SubHeightC（規格 Table 6-1）。</summary>
    public int SubHeightC => ChromaArrayType == 1 ? 2 : 1;

    /// <summary>套用 conformance window 裁切後的輸出寬度。</summary>
    public int CroppedWidth => Width - (SubWidthC * (CropLeft + CropRight));

    /// <summary>套用 conformance window 裁切後的輸出高度。</summary>
    public int CroppedHeight => Height - (SubHeightC * (CropTop + CropBottom));
}

/// <summary>ITU-T H.265 §7.3.2.1 視訊參數集（VPS）解析結果（至 <c>vps_max_layer_id</c> 前之欄位）。</summary>
internal sealed class HevcVpsInfo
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

/// <summary>ITU-T H.265 §7.3.2.3 圖像參數集（PPS）解析結果（至 <c>entropy_coding_sync_enabled_flag</c> 為止之欄位）。</summary>
internal sealed class HevcPpsInfo
{
    public int PpsId { get; init; }
    public int SpsId { get; init; }
    public bool DependentSliceSegmentsEnabled { get; init; }
    public bool SignDataHidingEnabled { get; init; }
    public bool CabacInitPresent { get; init; }
    public int InitQp { get; init; } = 26;
    public bool ConstrainedIntraPred { get; init; }
    public bool TransformSkipEnabled { get; init; }
    public bool CuQpDeltaEnabled { get; init; }
    public int CbQpOffset { get; init; }
    public int CrQpOffset { get; init; }
    public bool TransquantBypassEnabled { get; init; }
    public bool TilesEnabled { get; init; }
    public bool EntropyCodingSyncEnabled { get; init; }
}

/// <summary>ISO/IEC 14496-15 §8.3.3.1 <c>HEVCDecoderConfigurationRecord</c>（<c>hvcC</c>）解析結果。</summary>
internal sealed class HevcDecoderConfig
{
    public int GeneralProfileIdc { get; init; }
    public int GeneralLevelIdc { get; init; }
    public int ChromaFormat { get; init; }
    public int BitDepthLuma { get; init; }
    public int BitDepthChroma { get; init; }
    public int LengthSize { get; init; } = 4;
    public List<byte[]> Vps { get; } = [];
    public List<byte[]> Sps { get; } = [];
    public List<byte[]> Pps { get; } = [];
}

/// <summary>
/// 100% 依 ITU-T H.265 與 ISO/IEC 14496-15 實作的 <c>hvcC</c>、VPS、SPS（含 <c>profile_tier_level()</c> 與子層）、PPS 標頭解析器。
/// 僅解析參數集語法，不涉及切片像素解碼。
/// </summary>
internal static class HevcParameterSetParser
{
    private const int NalVps = 32;
    private const int NalSps = 33;
    private const int NalPps = 34;

    /// <summary>解析 <c>hvcC</c> 記錄（22 位元組固定標頭 + NAL 單元陣列）。</summary>
    public static bool TryParseHvcC(ReadOnlySpan<byte> hvcC, [NotNullWhen(true)] out HevcDecoderConfig? config)
    {
        config = null;
        if (hvcC.Length < 23 || hvcC[0] != 1) return false;

        var cfg = new HevcDecoderConfigBuilder(hvcC);
        int arrays = hvcC[22];
        int pos = 23;
        for (int a = 0; a < arrays; a++)
        {
            if (pos + 3 > hvcC.Length) return false;
            int nalType = hvcC[pos] & 0x3F;
            int count = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos + 1, 2));
            pos += 3;
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > hvcC.Length) return false;
                int len = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos, 2));
                pos += 2;
                if (len < 2 || pos + len > hvcC.Length) return false;
                cfg.Add(nalType, hvcC.Slice(pos, len).ToArray());
                pos += len;
            }
        }
        config = cfg.Build();
        return true;
    }

    /// <summary>便利方法：自 <c>hvcC</c> 取第一個 SPS 並解析。</summary>
    public static HevcSpsInfo? ParseFirstSps(byte[]? hvcC) =>
        hvcC is null ? null : ParseFirstSps(hvcC.AsSpan());

    /// <summary>直接自 <c>hvcC</c> 切片定位第一個 SPS 並解析，不額外複製 VPS/PPS 或建立 <see cref="HevcDecoderConfig"/>。</summary>
    public static HevcSpsInfo? ParseFirstSps(ReadOnlySpan<byte> hvcC)
    {
        if (hvcC.Length < 23 || hvcC[0] != 1) return null;
        int arrays = hvcC[22];
        int pos = 23;
        for (int a = 0; a < arrays; a++)
        {
            if (pos + 3 > hvcC.Length) return null;
            int nalType = hvcC[pos] & 0x3F;
            int count = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos + 1, 2));
            pos += 3;
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > hvcC.Length) return null;
                int len = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos, 2));
                pos += 2;
                if (len < 2 || pos + len > hvcC.Length) return null;
                if (nalType == NalSps)
                {
                    return TryParseSps(hvcC.Slice(pos, len), out HevcSpsInfo? sps) ? sps : null;
                }
                pos += len;
            }
        }
        return null;
    }

    /// <summary>解析 SPS NAL 單元（含 2 位元組 NAL header）。</summary>
    public static bool TryParseSps(ReadOnlySpan<byte> nalu, [NotNullWhen(true)] out HevcSpsInfo? sps)
    {
        sps = null;
        if (!TryOpenRbsp(nalu, NalSps, out byte[]? rbsp)) return false;
        var br = new HevcBitReader(rbsp);

        int vpsId = (int)br.ReadBits(4);
        int maxSub = (int)br.ReadBits(3);
        _ = br.ReadBits(1); // sps_temporal_id_nesting_flag
        ReadProfileTierLevel(ref br, maxSub, out int profileIdc, out int levelIdc);
        int spsId = br.ReadUe();
        int chroma = br.ReadUe();
        if (chroma > 3) return false;
        bool sepPlane = chroma == 3 && br.ReadBits(1) == 1;
        int w = br.ReadUe();
        int h = br.ReadUe();
        int cL = 0, cR = 0, cT = 0, cB = 0;
        if (br.ReadBits(1) == 1)
        {
            cL = br.ReadUe(); cR = br.ReadUe(); cT = br.ReadUe(); cB = br.ReadUe();
        }
        int bdLuma = 8 + br.ReadUe();
        int bdChroma = 8 + br.ReadUe();
        _ = br.ReadUe(); // log2_max_pic_order_cnt_lsb_minus4
        bool subLayerOrderingPresent = br.ReadBits(1) == 1;
        for (int i = subLayerOrderingPresent ? 0 : maxSub; i <= maxSub; i++)
        {
            _ = br.ReadUe(); // sps_max_dec_pic_buffering_minus1
            _ = br.ReadUe(); // sps_max_num_reorder_pics
            _ = br.ReadUe(); // sps_max_latency_increase_plus1
        }
        int log2MinCb = br.ReadUe() + 3;
        int log2Ctb = log2MinCb + br.ReadUe();
        int log2MinTb = br.ReadUe() + 2;
        int log2MaxTb = log2MinTb + br.ReadUe();
        _ = br.ReadUe(); // max_transform_hierarchy_depth_inter
        _ = br.ReadUe(); // max_transform_hierarchy_depth_intra
        bool scaling = br.ReadBits(1) == 1;
        bool amp = false, sao = false, pcm = false;
        int numStRps = 0;
        if (scaling && br.ReadBits(1) == 1) // sps_scaling_list_data_present_flag = 1
        {
            if (!SkipScalingListData(ref br)) return false;
        }
        amp = br.ReadBits(1) == 1;
        sao = br.ReadBits(1) == 1;
        pcm = br.ReadBits(1) == 1;
        if (pcm)
        {
            _ = br.ReadBits(4); // pcm_sample_bit_depth_luma_minus1
            _ = br.ReadBits(4); // pcm_sample_bit_depth_chroma_minus1
            _ = br.ReadUe(); // log2_min_pcm_luma_coding_block_size_minus3
            _ = br.ReadUe(); // log2_diff_max_min_pcm_luma_coding_block_size
            _ = br.ReadBits(1); // pcm_loop_filter_disabled_flag
        }
        numStRps = br.ReadUe();

        if (br.BitsRemaining < 0 || w <= 0 || h <= 0) return false;
        sps = Build();
        return true;

        HevcSpsInfo Build() => new()
        {
            VpsId = vpsId, SpsId = spsId, MaxSubLayersMinus1 = maxSub,
            GeneralProfileIdc = profileIdc, GeneralLevelIdc = levelIdc,
            Width = w, Height = h, ChromaFormatIdc = chroma, SeparateColourPlane = sepPlane,
            CropLeft = cL, CropRight = cR, CropTop = cT, CropBottom = cB,
            BitDepthLuma = bdLuma, BitDepthChroma = bdChroma,
            Log2MinCbSize = log2MinCb, Log2CtbSize = log2Ctb, Log2MinTbSize = log2MinTb, Log2MaxTbSize = log2MaxTb,
            ScalingListEnabled = scaling, AmpEnabled = amp, SaoEnabled = sao, PcmEnabled = pcm,
            NumShortTermRefPicSets = numStRps
        };
    }

    /// <summary>解析 VPS NAL 單元（含 2 位元組 NAL header）。</summary>
    public static bool TryParseVps(ReadOnlySpan<byte> nalu, [NotNullWhen(true)] out HevcVpsInfo? vps)
    {
        vps = null;
        if (!TryOpenRbsp(nalu, NalVps, out byte[]? rbsp)) return false;
        var br = new HevcBitReader(rbsp);
        int id = (int)br.ReadBits(4);
        bool internalLayer = br.ReadBits(1) == 1;
        bool available = br.ReadBits(1) == 1;
        int maxLayers = (int)br.ReadBits(6);
        int maxSub = (int)br.ReadBits(3);
        bool nesting = br.ReadBits(1) == 1;
        if (br.ReadBits(16) != 0xFFFF) return false; // vps_reserved_0xffff_16bits
        ReadProfileTierLevel(ref br, maxSub, out int profileIdc, out int levelIdc);
        if (br.BitsRemaining < 0) return false;
        vps = new HevcVpsInfo
        {
            VpsId = id, BaseLayerInternal = internalLayer, BaseLayerAvailable = available,
            MaxLayersMinus1 = maxLayers, MaxSubLayersMinus1 = maxSub, TemporalIdNesting = nesting,
            GeneralProfileIdc = profileIdc, GeneralLevelIdc = levelIdc
        };
        return true;
    }

    /// <summary>解析 PPS NAL 單元（含 2 位元組 NAL header）。</summary>
    public static bool TryParsePps(ReadOnlySpan<byte> nalu, [NotNullWhen(true)] out HevcPpsInfo? pps)
    {
        pps = null;
        if (!TryOpenRbsp(nalu, NalPps, out byte[]? rbsp)) return false;
        var br = new HevcBitReader(rbsp);
        int ppsId = br.ReadUe();
        int spsId = br.ReadUe();
        bool dependent = br.ReadBits(1) == 1;
        _ = br.ReadBits(1); // output_flag_present_flag
        _ = br.ReadBits(3); // num_extra_slice_header_bits
        bool signHiding = br.ReadBits(1) == 1;
        bool cabacInit = br.ReadBits(1) == 1;
        _ = br.ReadUe(); // num_ref_idx_l0_default_active_minus1
        _ = br.ReadUe(); // num_ref_idx_l1_default_active_minus1
        int initQp = 26 + br.ReadSe();
        bool constrainedIntra = br.ReadBits(1) == 1;
        bool transformSkip = br.ReadBits(1) == 1;
        bool cuQpDelta = br.ReadBits(1) == 1;
        if (cuQpDelta) _ = br.ReadUe(); // diff_cu_qp_delta_depth
        int cb = br.ReadSe();
        int cr = br.ReadSe();
        _ = br.ReadBits(1); // pps_slice_chroma_qp_offsets_present_flag
        _ = br.ReadBits(1); // weighted_pred_flag
        _ = br.ReadBits(1); // weighted_bipred_flag
        bool transquantBypass = br.ReadBits(1) == 1;
        bool tiles = br.ReadBits(1) == 1;
        bool sync = br.ReadBits(1) == 1;
        if (br.BitsRemaining < 0) return false;
        pps = new HevcPpsInfo
        {
            PpsId = ppsId, SpsId = spsId, DependentSliceSegmentsEnabled = dependent, SignDataHidingEnabled = signHiding,
            CabacInitPresent = cabacInit, InitQp = initQp, ConstrainedIntraPred = constrainedIntra,
            TransformSkipEnabled = transformSkip, CuQpDeltaEnabled = cuQpDelta, CbQpOffset = cb, CrQpOffset = cr,
            TransquantBypassEnabled = transquantBypass, TilesEnabled = tiles, EntropyCodingSyncEnabled = sync
        };
        return true;
    }

    private static bool TryOpenRbsp(ReadOnlySpan<byte> nalu, int expectedType, [NotNullWhen(true)] out byte[]? rbsp)
    {
        rbsp = null;
        if (nalu.Length < 3 || ((nalu[0] >> 1) & 0x3F) != expectedType) return false;
        rbsp = HevcBitstreamPrimitives.UnescapeRbsp(nalu[2..]);
        return true;
    }

    /// <summary>ITU-T H.265 §7.3.3 <c>profile_tier_level(1, maxNumSubLayersMinus1)</c>。</summary>
    private static void ReadProfileTierLevel(ref HevcBitReader br, int maxSubLayersMinus1, out int profileIdc, out int levelIdc)
    {
        _ = br.ReadBits(2); // general_profile_space
        _ = br.ReadBits(1); // general_tier_flag
        profileIdc = (int)br.ReadBits(5);
        _ = br.ReadBits(32); // general_profile_compatibility_flag[32]
        br.SkipBits(48); // progressive/interlaced/non_packed/frame_only + 43 reserved/constraint bits + 1 bit
        levelIdc = (int)br.ReadBits(8);

        Span<bool> profilePresent = stackalloc bool[8];
        Span<bool> levelPresent = stackalloc bool[8];
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            profilePresent[i] = br.ReadBits(1) == 1;
            levelPresent[i] = br.ReadBits(1) == 1;
        }
        if (maxSubLayersMinus1 > 0)
        {
            for (int i = maxSubLayersMinus1; i < 8; i++) _ = br.ReadBits(2); // reserved_zero_2bits
        }
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            if (profilePresent[i]) br.SkipBits(88); // sub_layer profile (2+1+5+32+4+43+1)
            if (levelPresent[i]) br.SkipBits(8); // sub_layer_level_idc
        }
    }

    /// <summary>ITU-T H.265 §7.3.4 <c>scaling_list_data()</c> 精確位元跳過（保留後續 SPS 旗標解析正確性）。</summary>
    private static bool SkipScalingListData(ref HevcBitReader br)
    {
        for (int sizeId = 0; sizeId < 4; sizeId++)
        {
            int step = sizeId == 3 ? 3 : 1;
            for (int matrixId = 0; matrixId < 6; matrixId += step)
            {
                if (br.BitsRemaining < 1) return false;
                if (br.ReadBits(1) == 0) // scaling_list_pred_mode_flag == 0
                {
                    _ = br.ReadUe(); // scaling_list_pred_matrix_id_delta
                }
                else
                {
                    int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1)
                    {
                        _ = br.ReadSe(); // scaling_list_dc_coef_minus8
                    }
                    for (int i = 0; i < coefNum; i++)
                    {
                        if (br.BitsRemaining < 1) return false;
                        _ = br.ReadSe(); // scaling_list_delta_coef
                    }
                }
            }
        }
        return br.BitsRemaining >= 0;
    }

    private sealed class HevcDecoderConfigBuilder
    {
        private readonly HevcDecoderConfig _cfg;

        public HevcDecoderConfigBuilder(ReadOnlySpan<byte> hvcC)
        {
            _cfg = new HevcDecoderConfig
            {
                GeneralProfileIdc = hvcC[1] & 0x1F,
                GeneralLevelIdc = hvcC[12],
                ChromaFormat = hvcC[16] & 0x03,
                BitDepthLuma = (hvcC[17] & 0x07) + 8,
                BitDepthChroma = (hvcC[18] & 0x07) + 8,
                LengthSize = (hvcC[21] & 0x03) + 1
            };
        }

        public void Add(int nalType, byte[] nalu)
        {
            if (nalType == NalVps) _cfg.Vps.Add(nalu);
            else if (nalType == NalSps) _cfg.Sps.Add(nalu);
            else if (nalType == NalPps) _cfg.Pps.Add(nalu);
        }

        public HevcDecoderConfig Build() => _cfg;
    }
}
