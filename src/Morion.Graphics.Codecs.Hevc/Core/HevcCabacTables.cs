namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §9.3 CABAC 完整狀態轉移表與脈絡初始值表（Table 9-4 至 Table 9-37）。
/// initType: 0 = I slice, 1 = P/B(cabac_init=0), 2 = B/P(cabac_init=1)。
/// </summary>
internal static class HevcCabacTables
{
    // Table 9-45: rangeTabLPS
    public static readonly byte[] RangeTabLps =
    [
        128, 176, 208, 240, 128, 167, 197, 227, 128, 158, 187, 216, 123, 150, 178, 205,
        116, 142, 169, 195, 111, 135, 160, 185, 105, 128, 152, 175, 100, 122, 144, 166,
        95,  116, 137, 158, 90,  110, 130, 150, 85,  104, 123, 142, 81,  99,  117, 135,
        77,  94,  111, 128, 73,  89,  105, 122, 69,  85,  100, 116, 66,  80,  95,  110,
        62,  76,  90,  104, 59,  72,  86,  99,  56,  69,  81,  94,  53,  65,  77,  89,
        51,  62,  73,  85,  48,  59,  69,  80,  46,  56,  66,  76,  43,  53,  63,  72,
        41,  50,  59,  69,  39,  48,  56,  65,  37,  45,  54,  62,  35,  43,  51,  59,
        33,  41,  48,  56,  32,  39,  46,  53,  30,  37,  43,  50,  29,  35,  41,  48,
        27,  33,  39,  45,  26,  31,  37,  43,  24,  30,  35,  41,  23,  28,  33,  39,
        22,  27,  32,  37,  21,  26,  30,  35,  20,  24,  29,  33,  19,  23,  27,  31,
        18,  22,  26,  30,  17,  21,  25,  28,  16,  20,  23,  27,  15,  19,  22,  25,
        14,  18,  21,  24,  14,  17,  20,  23,  13,  16,  19,  22,  12,  15,  18,  21,
        12,  14,  17,  20,  11,  14,  16,  19,  11,  13,  15,  18,  10,  12,  15,  17,
        10,  12,  14,  16,  9,   11,  13,  15,  9,   11,  12,  14,  8,   10,  12,  14,
        8,   9,   11,  13,  7,   9,   11,  12,  7,   9,   10,  12,  7,   8,   10,  11,
        6,   8,   9,   11,  6,   7,   9,   10,  6,   7,   8,   9,   2,   2,   2,   2
    ];

    // Table 9-46: transIdxLPS & transIdxMPS
    public static readonly byte[] TransIdxLps =
    [
        0,  0,  1,  2,  2,  4,  4,  5,  6,  7,  8,  9,  9,  11, 11, 12,
        13, 13, 15, 15, 16, 16, 18, 18, 19, 19, 21, 21, 22, 22, 23, 24,
        24, 25, 26, 26, 27, 27, 28, 29, 29, 30, 30, 30, 31, 32, 32, 33,
        33, 33, 34, 34, 35, 35, 35, 36, 36, 36, 37, 37, 37, 38, 38, 63
    ];

    public static readonly byte[] TransIdxMps =
    [
        1,  2,  3,  4,  5,  6,  7,  8,  9,  10, 11, 12, 13, 14, 15, 16,
        17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
        33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48,
        49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 62, 63
    ];

    // Context element offsets (matching ITU-T H.265 Table 9-4 & FFmpeg/HM order)
    public const int CtxSaoMergeFlag = 0;               // 1
    public const int CtxSaoTypeIdx = 1;                 // 1
    public const int CtxSplitCodingQuadtreeFlag = 2;    // 3
    public const int CtxCuTransquantBypassFlag = 5;     // 1
    public const int CtxCuSkipFlag = 6;                 // 3
    public const int CtxPredModeFlag = 9;               // 1
    public const int CtxPartMode = 10;                  // 4
    public const int CtxPrevIntraLumaPredFlag = 14;     // 1
    public const int CtxIntraChromaPredMode = 15;       // 1
    public const int CtxRqtRootCbf = 16;                // 1
    public const int CtxMergeFlag = 17;                 // 1
    public const int CtxMergeIdx = 18;                  // 1
    public const int CtxInterPredIdc = 19;              // 5
    public const int CtxRefIdxL0 = 24;                  // 2
    public const int CtxMvpL0Flag = 26;                 // 1
    public const int CtxSplitTransformFlag = 27;        // 3
    public const int CtxCbfLuma = 30;                   // 2
    public const int CtxCbfCbCr = 32;                   // 5 (4 + 1 for range ext?) -> standard is 4
    public const int CtxAbsMvdGreater0Flag = 36;        // 2
    public const int CtxCuQpDeltaAbs = 38;              // 2
    public const int CtxTransformSkipFlag = 40;         // 2 (luma=0, chroma=1)
    public const int CtxLastSignificantCoeffXPrefix = 42; // 18 (luma 0..14, chroma 15..17)
    public const int CtxLastSignificantCoeffYPrefix = 60; // 18
    public const int CtxCodedSubBlockFlag = 78;         // 4 (luma 0..1, chroma 2..3)
    public const int CtxSignificantCoeffFlag = 82;      // 42 (luma 0..26, chroma 27..41) + 2 for range ext
    public const int CtxSignificantCoeffFlagRange = 124; // 2 (luma, chroma for transSkip/RDPCM)
    public const int CtxCoeffAbsLevelGreater1Flag = 126; // 24 (luma 0..15, chroma 16..23)
    public const int CtxCoeffAbsLevelGreater2Flag = 150; // 6 (luma 0..3, chroma 4..5)
    public const int CtxLog2ResScaleAbsPlus1 = 156;     // 8 (range ext cross-component prediction)
    public const int CtxResScaleSignFlag = 164;         // 2
    public const int CtxCuChromaQpOffsetFlag = 166;     // 1
    public const int CtxCuChromaQpOffsetIdx = 167;      // 1
    public const int CtxExplicitRdpcmFlag = 168;        // 2
    public const int CtxExplicitRdpcmDirFlag = 170;     // 2
    public const int CtxTotal = 172;

    // Exact ITU-T H.265 Table 9-5..9-37 initValue tables for initType 0 (I), 1 (P/B), 2 (B/P).
    // Note: CNU (not used) = 154.
    public static readonly byte[] InitType0 = BuildInitTable(0);
    public static readonly byte[] InitType1 = BuildInitTable(1);
    public static readonly byte[] InitType2 = BuildInitTable(2);

    /// <summary>ITU-T H.265 §9.3.2.2 Eq. (9-5) .. (9-9): 初始化 CABAC 脈絡狀態。</summary>
    public static byte InitCtxState(int initValue, int sliceQp)
    {
        int qp = Math.Clamp(sliceQp, 0, 51);
        int slopeIdx = initValue >> 4;
        int offsetIdx = initValue & 15;
        int m = (slopeIdx * 5) - 45;
        int n = (offsetIdx << 3) - 16;
        int preCtxState = Math.Clamp(((m * qp) >> 4) + n, 1, 126);
        int valMps = preCtxState <= 63 ? 0 : 1;
        int pStateIdx = valMps != 0 ? preCtxState - 64 : 63 - preCtxState;
        return (byte)((valMps << 6) | pStateIdx);
    }

    public static void InitAllContexts(Span<byte> ctx, int initType, int sliceQp)
    {
        byte[] table = initType switch
        {
            0 => InitType0,
            1 => InitType1,
            _ => InitType2
        };
        for (int i = 0; i < CtxTotal; i++)
            ctx[i] = InitCtxState(table[i], sliceQp);
    }

    private static byte[] BuildInitTable(int initType)
    {
        var t = new byte[CtxTotal];
        Array.Fill(t, (byte)154);

        // sao_merge_flag (Table 9-5)
        t[CtxSaoMergeFlag] = initType switch { 0 => 153, 1 => 153, _ => 153 };
        // sao_type_idx (Table 9-5)
        t[CtxSaoTypeIdx] = initType switch { 0 => 200, 1 => 185, _ => 160 };

        // split_cu_flag (Table 9-6)
        Copy(t, CtxSplitCodingQuadtreeFlag, initType switch
        {
            0 => [139, 141, 157],
            1 => [107, 139, 126],
            _ => [107, 139, 126]
        });

        // cu_transquant_bypass_flag (Table 9-7)
        t[CtxCuTransquantBypassFlag] = 154;

        // cu_skip_flag (Table 9-8)
        Copy(t, CtxCuSkipFlag, initType switch
        {
            0 => [154, 154, 154],
            1 => [197, 185, 201],
            _ => [197, 185, 201]
        });

        // pred_mode_flag (Table 9-9)
        t[CtxPredModeFlag] = initType switch { 0 => 154, 1 => 149, _ => 134 };

        // part_mode (Table 9-10)
        Copy(t, CtxPartMode, initType switch
        {
            0 => [184, 154, 154, 154],
            1 => [154, 139, 154, 154],
            _ => [154, 139, 154, 154]
        });

        // prev_intra_luma_pred_flag (Table 9-11)
        t[CtxPrevIntraLumaPredFlag] = initType switch { 0 => 184, 1 => 154, _ => 183 };

        // intra_chroma_pred_mode (Table 9-12)
        t[CtxIntraChromaPredMode] = initType switch { 0 => 63, 1 => 152, _ => 152 };

        // rqt_root_cbf (Table 9-13)
        t[CtxRqtRootCbf] = initType switch { 0 => 154, 1 => 79, _ => 79 };

        // merge_flag (Table 9-14)
        t[CtxMergeFlag] = initType switch { 0 => 154, 1 => 110, _ => 154 };

        // merge_idx (Table 9-15)
        t[CtxMergeIdx] = initType switch { 0 => 154, 1 => 122, _ => 137 };

        // inter_pred_idc (Table 9-16)
        Copy(t, CtxInterPredIdc, initType switch
        {
            0 => [154, 154, 154, 154, 154],
            1 => [95, 79, 63, 31, 31],
            _ => [95, 79, 63, 31, 31]
        });

        // ref_idx_l0/l1 (Table 9-17)
        Copy(t, CtxRefIdxL0, initType switch
        {
            0 => [154, 154],
            1 => [153, 153],
            _ => [153, 153]
        });

        // mvp_l0/l1_flag (Table 9-18)
        t[CtxMvpL0Flag] = 168;

        // split_transform_flag (Table 9-19)
        Copy(t, CtxSplitTransformFlag, initType switch
        {
            0 => [153, 138, 138],
            1 => [124, 138, 94],
            _ => [224, 167, 122]
        });

        // cbf_luma (Table 9-20)
        Copy(t, CtxCbfLuma, initType switch
        {
            0 => [111, 141],
            1 => [153, 111],
            _ => [153, 111]
        });

        // cbf_cb / cbf_cr (Table 9-21)
        Copy(t, CtxCbfCbCr, initType switch
        {
            0 => [94, 138, 182, 154],
            1 => [149, 107, 167, 154],
            _ => [149, 92, 167, 154]
        });

        // abs_mvd_greater0/1_flag (Table 9-22)
        Copy(t, CtxAbsMvdGreater0Flag, initType switch
        {
            0 => [154, 154],
            1 => [140, 198],
            _ => [169, 198]
        });

        // cu_qp_delta_abs (Table 9-23)
        Copy(t, CtxCuQpDeltaAbs, [154, 154]);

        // transform_skip_flag (Table 9-24)
        Copy(t, CtxTransformSkipFlag, [139, 139]);

        // last_sig_coeff_x_prefix (Table 9-25)
        Copy(t, CtxLastSignificantCoeffXPrefix, initType switch
        {
            0 => [110, 110, 124, 125, 140, 153, 125, 127, 140, 109, 111, 143, 127, 111, 79, 108, 123, 63],
            1 => [125, 110, 94, 110, 95, 79, 125, 111, 110, 78, 110, 111, 111, 95, 94, 108, 123, 108],
            _ => [125, 110, 124, 110, 95, 94, 125, 111, 111, 79, 125, 126, 111, 111, 79, 108, 123, 93]
        });

        // last_sig_coeff_y_prefix (Table 9-26)
        Copy(t, CtxLastSignificantCoeffYPrefix, initType switch
        {
            0 => [110, 110, 124, 125, 140, 153, 125, 127, 140, 109, 111, 143, 127, 111, 79, 108, 123, 63],
            1 => [125, 110, 94, 110, 95, 79, 125, 111, 110, 78, 110, 111, 111, 95, 94, 108, 123, 108],
            _ => [125, 110, 124, 110, 95, 94, 125, 111, 111, 79, 125, 126, 111, 111, 79, 108, 123, 93]
        });

        // coded_sub_block_flag (Table 9-27)
        Copy(t, CtxCodedSubBlockFlag, initType switch
        {
            0 => [91, 171, 134, 141],
            1 => [121, 140, 61, 154],
            _ => [121, 140, 61, 154]
        });

        // sig_coeff_flag (Table 9-28): 27 luma + 15 chroma = 42
        Copy(t, CtxSignificantCoeffFlag, initType switch
        {
            0 =>
            [
                111, 111, 125, 110, 110, 94, 124, 108, 124, 107, 125, 141, 179, 153, 125, 107, 125, 141,
                179, 153, 125, 107, 125, 141, 179, 153, 125, 140, 139, 182, 182, 152, 136, 152, 136, 153,
                136, 139, 111, 136, 139, 111
            ],
            1 =>
            [
                155, 154, 139, 153, 139, 123, 123, 63, 153, 166, 183, 140, 136, 153, 154, 166, 183, 140,
                136, 153, 154, 166, 183, 140, 136, 153, 154, 170, 153, 123, 123, 107, 121, 107, 121, 167,
                151, 183, 140, 151, 183, 140
            ],
            _ =>
            [
                170, 154, 139, 153, 139, 123, 123, 63, 124, 166, 183, 140, 136, 153, 154, 166, 183, 140,
                136, 153, 154, 166, 183, 140, 136, 153, 154, 170, 153, 138, 138, 122, 121, 122, 121, 167,
                151, 183, 140, 151, 183, 140
            ]
        });

        // sig_coeff_flag range ext (ctxIdx 42, 43)
        Copy(t, CtxSignificantCoeffFlagRange, initType switch
        {
            0 => [141, 111],
            1 => [140, 140],
            _ => [140, 140]
        });

        // coeff_abs_level_greater1_flag (Table 9-29): 16 luma + 8 chroma = 24
        Copy(t, CtxCoeffAbsLevelGreater1Flag, initType switch
        {
            0 =>
            [
                140, 92, 137, 138, 140, 152, 138, 139, 153, 74, 149, 92, 139, 107, 122, 152,
                140, 179, 166, 182, 140, 227, 122, 197
            ],
            1 =>
            [
                154, 196, 196, 167, 154, 152, 167, 182, 182, 134, 149, 136, 153, 121, 136, 137,
                169, 194, 166, 167, 154, 167, 137, 182
            ],
            _ =>
            [
                154, 196, 167, 167, 154, 152, 167, 182, 182, 134, 149, 136, 153, 121, 136, 122,
                169, 208, 166, 167, 154, 152, 167, 182
            ]
        });

        // coeff_abs_level_greater2_flag (Table 9-30): 4 luma + 2 chroma = 6
        Copy(t, CtxCoeffAbsLevelGreater2Flag, initType switch
        {
            0 => [138, 153, 136, 167, 152, 152],
            1 => [107, 167, 91, 122, 107, 167],
            _ => [107, 167, 91, 107, 107, 167]
        });

        // log2_res_scale_abs_plus1 & res_scale_sign_flag (Range Ext)
        Copy(t, CtxLog2ResScaleAbsPlus1, [154, 154, 154, 154, 154, 154, 154, 154]);
        Copy(t, CtxResScaleSignFlag, [154, 154]);

        // cu_chroma_qp_offset_flag / idx
        t[CtxCuChromaQpOffsetFlag] = 154;
        t[CtxCuChromaQpOffsetIdx] = 154;

        // explicit_rdpcm_flag / dir_flag
        Copy(t, CtxExplicitRdpcmFlag, initType switch { 0 => [154, 154], _ => [139, 139] });
        Copy(t, CtxExplicitRdpcmDirFlag, initType switch { 0 => [154, 154], _ => [139, 139] });

        return t;

        static void Copy(byte[] dst, int offset, ReadOnlySpan<byte> src) =>
            src.CopyTo(dst.AsSpan(offset, src.Length));
    }
}
