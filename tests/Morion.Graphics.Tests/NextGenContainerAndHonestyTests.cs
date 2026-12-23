using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證純託管 AVIF / HEIF / JXL 的規格合規容器／標頭解析、外掛編解碼器真實檔案解碼與未註冊錯誤處理：
/// <list type="bullet">
/// <item>AV1 <c>uvlc()</c>、完整 <c>sequence_header_obu()</c>（含 <c>timing_info</c>）與 HEVC <c>profile_tier_level()</c> 子層解析；</item>
/// <item><c>Fixtures/RealCodecs</c> 中由 libavif / libheif+x265 / libjxl 產生的真實檔案，能正確解析標頭並由純託管外掛解碼；</item>
/// <item>未註冊 HEIF / JXL 外掛時回傳明確錯誤碼（<c>HEIF_CODEC_NOT_REGISTERED</c> / <c>JXL_CODEC_NOT_REGISTERED</c>），損毀資料安全拒絕。</item>
/// </list>
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class NextGenContainerAndHonestyTests
{
    private const int FixtureWidth = 64;
    private const int FixtureHeight = 48;

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", name);

    private static byte[] Load(string name) => File.ReadAllBytes(FixturePath(name));

    /// <summary>MSB-first 位元寫入器（AV1 / HEVC 語法皆為 MSB-first）。</summary>
    private sealed class MsbBits
    {
        private readonly List<byte> _bytes = [];
        private int _cur;
        private int _n;

        public MsbBits Put(long value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _cur = (_cur << 1) | (int)((value >> i) & 1);
                if (++_n == 8) { _bytes.Add((byte)_cur); _cur = 0; _n = 0; }
            }
            return this;
        }

        public byte[] ToArray()
        {
            var copy = new List<byte>(_bytes);
            if (_n > 0) copy.Add((byte)(_cur << (8 - _n)));
            return [.. copy];
        }
    }

    // ───────────────────────── AV1 uvlc() ─────────────────────────

    /// <summary>驗證 AV1 規格 uvlc() 對各種前導零長度回傳 (1 &lt;&lt; lz) - 1 + val。</summary>
    [TestMethod]
    [DataRow(new byte[] { 0b1000_0000 }, 0u)]
    [DataRow(new byte[] { 0b0100_0000 }, 1u)]
    [DataRow(new byte[] { 0b0110_0000 }, 2u)]
    [DataRow(new byte[] { 0b0010_0000 }, 3u)]
    [DataRow(new byte[] { 0b0011_1000 }, 6u)]
    [DataRow(new byte[] { 0b0000_0001, 0b1111_1110 }, 254u)]
    public void Given_UvlcBitPattern_When_ReadUvlc_Then_ReturnsSpecValue(byte[] data, uint expected)
    {
        // Arrange
        var br = new Av1BitReader(data);

        // Act
        uint actual = br.ReadUvlc();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證連續兩個 uvlc() 會正確推進位元位置（舊版固定讀 8 bits 的近似實作會失敗）。</summary>
    [TestMethod]
    public void Given_TwoConsecutiveUvlc_When_ReadUvlc_Then_BitPositionAdvancesByCodeLength()
    {
        // Arrange: "1" (0) + "010" (1) + "00110" (5) -> 1 010 00110 -> 1010 0011 0xxx xxxx
        var br = new Av1BitReader(new byte[] { 0b1010_0011, 0b0000_0000 });

        // Act
        uint a = br.ReadUvlc();
        uint b = br.ReadUvlc();
        uint c = br.ReadUvlc();

        // Assert
        Assert.AreEqual(0u, a);
        Assert.AreEqual(1u, b);
        Assert.AreEqual(5u, c);
    }

    /// <summary>驗證前導零 &gt;= 32 時回傳 2^32 - 1。</summary>
    [TestMethod]
    public void Given_MoreThan31LeadingZeros_When_ReadUvlc_Then_ReturnsUInt32Max()
    {
        // Arrange: 40 個 0 之後接 1
        byte[] data = [0, 0, 0, 0, 0, 0b1000_0000];
        var br = new Av1BitReader(data);

        // Act
        uint actual = br.ReadUvlc();

        // Assert
        Assert.AreEqual(uint.MaxValue, actual);
    }

    /// <summary>驗證位元串流耗盡且全為 0 時不會無窮迴圈。</summary>
    [TestMethod]
    public void Given_AllZeroTruncatedData_When_ReadUvlc_Then_ReturnsUInt32MaxWithoutHanging()
    {
        // Arrange
        var br = new Av1BitReader(new byte[] { 0, 0 });

        // Act
        uint actual = br.ReadUvlc();

        // Assert
        Assert.AreEqual(uint.MaxValue, actual);
    }

    // ───────────────────────── AV1 sequence_header_obu() ─────────────────────────

    /// <summary>驗證含 timing_info（equal_picture_interval + uvlc）、decoder_model_info 與 operating_parameters_info 的完整序列標頭解析。</summary>
    [TestMethod]
    public void Given_SequenceHeaderWithTimingAndDecoderModel_When_Parsed_Then_AllLaterFieldsAreAligned()
    {
        // Arrange
        var w = new MsbBits();
        w.Put(0, 3).Put(0, 1).Put(0, 1); // seq_profile=0, still_picture=0, reduced=0
        w.Put(1, 1); // timing_info_present_flag
        w.Put(1001, 32).Put(60000, 32); // num_units_in_display_tick, time_scale
        w.Put(1, 1).Put(0b00110, 5); // equal_picture_interval=1, uvlc(5) = 00110
        w.Put(1, 1); // decoder_model_info_present_flag
        w.Put(9, 5).Put(1, 32).Put(4, 5).Put(5, 5); // buffer_delay_length_minus_1=9 (10 bits), ...
        w.Put(1, 1); // initial_display_delay_present_flag
        w.Put(1, 5); // operating_points_cnt_minus_1 = 1 (兩個 operating point)
        // op[0]
        w.Put(0, 12).Put(9, 5).Put(1, 1); // idc, seq_level_idx=9 (>7 => seq_tier)
        w.Put(1, 1).Put(0x155, 10).Put(0x2AA, 10).Put(1, 1); // decoder_model_present_for_this_op + operating_parameters_info
        w.Put(1, 1).Put(7, 4); // initial_display_delay_present_for_this_op + minus_1
        // op[1]
        w.Put(1, 12).Put(4, 5);
        w.Put(0, 1); // decoder_model_present_for_this_op = 0
        w.Put(0, 1); // initial_display_delay_present_for_this_op = 0
        w.Put(6, 4).Put(6, 4); // frame_width_bits_minus_1 = 6, frame_height_bits_minus_1 = 6
        w.Put(FixtureWidth - 1, 7).Put(FixtureHeight - 1, 7);
        w.Put(1, 1).Put(3, 4).Put(5, 3); // frame_id_numbers_present_flag + delta_frame_id_length_minus_2 + additional_frame_id_length_minus_1
        w.Put(0, 1).Put(1, 1).Put(1, 1); // sb128=0, filter_intra=1, intra_edge=1
        w.Put(0b1010, 4); // interintra, masked, warped, dual_filter
        w.Put(1, 1).Put(1, 1).Put(0, 1); // enable_order_hint, enable_jnt_comp, enable_ref_frame_mvs
        w.Put(0, 1).Put(1, 1); // seq_choose_screen_content_tools=0, seq_force_screen_content_tools=1
        w.Put(0, 1).Put(1, 1); // seq_choose_integer_mv=0, seq_force_integer_mv=1
        w.Put(6, 3); // order_hint_bits_minus_1
        w.Put(0, 1).Put(1, 1).Put(1, 1); // superres=0, cdef=1, restoration=1
        // color_config: 10-bit 4:2:0, BT.2020 / PQ, limited range
        w.Put(1, 1); // high_bitdepth (profile 0 => 10-bit)
        w.Put(0, 1); // mono_chrome
        w.Put(1, 1).Put(9, 8).Put(16, 8).Put(9, 8); // color_description: BT.2020, PQ, BT.2020 NCL
        w.Put(0, 1); // color_range = limited
        w.Put(2, 2); // chroma_sample_position
        w.Put(1, 1); // separate_uv_delta_q
        w.Put(1, 1); // film_grain_params_present_flag
        w.Put(1, 1); // trailing bit

        // Act
        Assert.IsTrue(Av1HeadersParser.TryParseSequenceHeader(w.ToArray(), out Av1SequenceHeader? seq));

        // Assert
        Assert.IsNotNull(seq);
        Assert.AreEqual(FixtureWidth, seq.Width);
        Assert.AreEqual(FixtureHeight, seq.Height);
        Assert.AreEqual(2, seq.OperatingPointsCount);
        Assert.AreEqual(9, seq.SeqLevelIdx0);
        Assert.AreEqual(1001u, seq.NumUnitsInDisplayTick);
        Assert.AreEqual(60000u, seq.TimeScale);
        Assert.AreEqual(5u, seq.NumTicksPerPictureMinus1);
        Assert.IsTrue(seq.EnableInterIntraCompound);
        Assert.IsFalse(seq.EnableMaskedCompound);
        Assert.IsTrue(seq.EnableWarpedMotion);
        Assert.IsFalse(seq.EnableDualFilter);
        Assert.IsTrue(seq.EnableJntComp);
        Assert.IsFalse(seq.EnableRefFrameMvs);
        Assert.IsTrue(seq.EnableFilterIntra);
        Assert.IsTrue(seq.EnableIntraEdgeFilter);
        Assert.IsFalse(seq.EnableSuperres);
        Assert.IsTrue(seq.EnableCdef);
        Assert.IsTrue(seq.EnableRestoration);
        Assert.AreEqual(10, seq.BitDepth);
        Assert.IsFalse(seq.Monochrome);
        Assert.AreEqual(9, seq.ColorPrimaries);
        Assert.AreEqual(16, seq.TransferCharacteristics);
        Assert.AreEqual(9, seq.MatrixCoefficients);
        Assert.IsFalse(seq.FullRange);
        Assert.AreEqual(1, seq.SubsamplingX);
        Assert.AreEqual(1, seq.SubsamplingY);
        Assert.AreEqual(2, seq.ChromaSamplePosition);
        Assert.IsTrue(seq.SeparateUvDeltaQ);
        Assert.IsTrue(seq.FilmGrainParamsPresent);
    }

    /// <summary>驗證 BT.709 + sRGB + Identity 色彩描述時不讀 color_range（固定 4:4:4 全範圍）。</summary>
    [TestMethod]
    public void Given_ReducedHeaderWithSrgbIdentity_When_Parsed_Then_Is444FullRange()
    {
        // Arrange
        byte[] obu = Av1IntraEncoder.BuildSequenceHeaderObu(FixtureWidth, FixtureHeight, mono: false);
        int pos = 0;
        Assert.IsTrue(Av1ObuReader.TryRead(obu, ref pos, out int type, out int start, out int length));
        Assert.AreEqual(Av1ObuReader.SequenceHeader, type);

        // Act
        bool parsed = Av1HeadersParser.TryParseSequenceHeader(obu.AsSpan(start, length), out Av1SequenceHeader? seq);

        // Assert
        Assert.IsTrue(parsed);
        Assert.IsNotNull(seq);
        Assert.AreEqual(0, seq.Profile);
        Assert.IsTrue(seq.ReducedStillPictureHeader);
        Assert.AreEqual(FixtureWidth, seq.Width);
        Assert.AreEqual(FixtureHeight, seq.Height);
        Assert.AreEqual(1, seq.SubsamplingX);
        Assert.AreEqual(1, seq.SubsamplingY);
        Assert.AreEqual(6, seq.MatrixCoefficients);
        Assert.IsTrue(seq.FullRange);
    }

    /// <summary>驗證被截斷的序列標頭回傳 false，而不是以零位元補齊後回傳猜測欄位。</summary>
    [TestMethod]
    public void Given_TruncatedSequenceHeader_When_Parsed_Then_ReturnsNull()
    {
        // Arrange
        byte[] obu = Av1IntraEncoder.BuildSequenceHeaderObu(FixtureWidth, FixtureHeight, mono: false);
        int pos = 0;
        Assert.IsTrue(Av1ObuReader.TryRead(obu, ref pos, out _, out int start, out int length));

        // Act
        bool parsed = Av1HeadersParser.TryParseSequenceHeader(obu.AsSpan(start, 5), out Av1SequenceHeader? seq);

        // Assert
        Assert.IsTrue(length > 5);
        Assert.IsFalse(parsed);
        Assert.IsNull(seq);
    }

    // ───────────────────────── 真實 AVIF ─────────────────────────

    /// <summary>驗證真實 AVIF（libavif/aom）的 ISOBMFF 容器、av1C 與 AV1 序列標頭一致且為 64×48。</summary>
    [TestMethod]
    [DataRow("real_420.avif", 0, 0, false)] // 注意：此 fixture 實際為 profile 1 / 4:4:4（avifenc 預設），檔名中的 420 並不代表其色度取樣
    [DataRow("real_q60_420.avif", 1, 1, false)]
    [DataRow("real_lossless_444.avif", 0, 0, true)]
    public void Given_RealAvifFixture_When_InspectingContainerAndSequenceHeader_Then_MetadataMatches(
        string fixture, int expectedSubX, int expectedSubY, bool expectIdentityMatrix)
    {
        // Arrange
        byte[] data = Load(fixture);

        // Act
        bool isAvif = NextGenImageCodec.IsAvif(data);
        bool parsed = IsoBmffContainer.TryParse(data, out IsoBmffParsedItem? item);
        bool dimsOk = NextGenImageCodec.TryParseIsoBmffDimensions(data, out int w, out int h);

        // Assert
        Assert.IsTrue(isAvif, "ftyp 應被辨識為 AVIF");
        Assert.IsTrue(parsed, "IsoBmffContainer.TryParse 應成功解析真實 AVIF");
        Assert.IsNotNull(item);
        Assert.IsTrue(dimsOk);
        Assert.AreEqual(FixtureWidth, w);
        Assert.AreEqual(FixtureHeight, h);
        Assert.AreEqual(FixtureWidth, item.Width);
        Assert.AreEqual(FixtureHeight, item.Height);
        Assert.AreEqual("av01", item.PrimaryItemType);
        Assert.IsNotNull(item.CodecConfig, "應取得 av1C");

        byte[] av1C = item.CodecConfig;
        Assert.AreEqual(0x81, av1C[0], "av1C marker/version");
        Av1SequenceHeader? seq = FindSequenceHeader(av1C.AsSpan(4)) ?? FindSequenceHeader(item.PrimaryBitstream);
        Assert.IsNotNull(seq, "av1C configOBUs 或 primary item 內應含序列標頭");
        Assert.AreEqual(FixtureWidth, seq.Width);
        Assert.AreEqual(FixtureHeight, seq.Height);
        Assert.AreEqual(8, seq.BitDepth);
        Assert.IsFalse(seq.Monochrome);
        Assert.AreEqual(expectedSubX, seq.SubsamplingX);
        Assert.AreEqual(expectedSubY, seq.SubsamplingY);
        Assert.AreEqual(expectIdentityMatrix, seq.MatrixCoefficients == 0);

        // av1C（ISO 14496-12 AV1 Codec Config）與序列標頭必須彼此一致
        Assert.AreEqual(seq.Profile, av1C[1] >> 5);
        Assert.AreEqual(seq.BitDepth > 8, (av1C[2] & 0x40) != 0);
        Assert.AreEqual(seq.Monochrome, (av1C[2] & 0x10) != 0);
        Assert.AreEqual(seq.SubsamplingX, (av1C[2] >> 3) & 1);
        Assert.AreEqual(seq.SubsamplingY, (av1C[2] >> 2) & 1);

        Assert.IsTrue(ImageCodecReader.TryCreate(data, out ImageCodecReader? reader));
        using (reader)
        {
            Assert.AreEqual(ImageFormat.Avif, reader.Format);
            Assert.AreEqual(FixtureWidth, reader.Width);
            Assert.AreEqual(FixtureHeight, reader.Height);
        }
    }

    private static Av1SequenceHeader? FindSequenceHeader(ReadOnlySpan<byte> obus)
    {
        int pos = 0;
        while (Av1ObuReader.TryRead(obus, ref pos, out int type, out int start, out int length))
        {
            if (type == Av1ObuReader.SequenceHeader &&
                Av1HeadersParser.TryParseSequenceHeader(obus.Slice(start, length), out Av1SequenceHeader? seq))
                return seq;
        }
        return null;
    }

    // ───────────────────────── 真實 HEIC ─────────────────────────

    /// <summary>驗證 PTL 含子層（sps_max_sub_layers_minus1 &gt; 0）時 SPS 尺寸仍能正確解析。</summary>
    [TestMethod]
    public void Given_SpsWithSubLayerProfileTierLevel_When_Parsed_Then_WidthHeightChromaAreCorrect()
    {
        // Arrange
        var bw = new HevcBitWriter();
        bw.WriteBits(0, 4); bw.WriteBits(2, 3); bw.WriteBits(1, 1);
        bw.WriteBits(0, 2); bw.WriteBits(0, 1); bw.WriteBits(1, 5); bw.WriteBits(0x40000000, 32); bw.WriteBits(9, 4);
        bw.WriteBits(0, 32); bw.WriteBits(0, 12); bw.WriteBits(93, 8);
        bw.WriteBits(1, 1); bw.WriteBits(1, 1);
        bw.WriteBits(0, 1); bw.WriteBits(1, 1);
        for (int i = 2; i < 8; i++) bw.WriteBits(0, 2);
        for (int i = 0; i < 11; i++) bw.WriteBits(0, 8); // 88 bits
        bw.WriteBits(90, 8);
        bw.WriteBits(120, 8);
        bw.WriteUe(0); bw.WriteUe(1); bw.WriteUe(FixtureWidth); bw.WriteUe(FixtureHeight);
        bw.WriteBits(1, 1); bw.WriteUe(1); bw.WriteUe(2); bw.WriteUe(3); bw.WriteUe(4); // conformance window
        bw.WriteUe(0); bw.WriteUe(0); bw.WriteUe(4);
        bw.WriteBits(0, 1); bw.WriteUe(1); bw.WriteUe(0); bw.WriteUe(0); // sub-layer ordering (only highest sub-layer when flag = 0)
        bw.WriteUe(0); bw.WriteUe(2); bw.WriteUe(1); bw.WriteUe(2);
        bw.WriteUe(1); bw.WriteUe(2);
        bw.WriteBits(0, 1); bw.WriteBits(1, 1); bw.WriteBits(1, 1); bw.WriteBits(0, 1); bw.WriteUe(0);
        bw.WriteRbspTrailingBits();
        byte[] nalu = HevcParameterSetBuilder.WrapNalu(33, bw.ToRbspArray());

        // Act
        bool ok = HevcParameterSetParser.TryParseSps(nalu, out HevcSpsInfo? sps);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(sps);
        Assert.AreEqual(2, sps.MaxSubLayersMinus1);
        Assert.AreEqual(1, sps.GeneralProfileIdc);
        Assert.AreEqual(93, sps.GeneralLevelIdc);
        Assert.AreEqual(FixtureWidth, sps.Width);
        Assert.AreEqual(FixtureHeight, sps.Height);
        Assert.AreEqual(1, sps.ChromaFormatIdc);
        Assert.AreEqual(1, sps.CropLeft);
        Assert.AreEqual(2, sps.CropRight);
        Assert.AreEqual(3, sps.CropTop);
        Assert.AreEqual(4, sps.CropBottom);
        Assert.AreEqual(FixtureWidth - (2 * 3), sps.CroppedWidth);
        Assert.AreEqual(FixtureHeight - (2 * 7), sps.CroppedHeight);
        Assert.AreEqual(3, sps.Log2MinCbSize);
        Assert.AreEqual(5, sps.Log2CtbSize);
        Assert.AreEqual(3, sps.Log2MinTbSize);
        Assert.AreEqual(5, sps.Log2MaxTbSize);
        Assert.IsTrue(sps.AmpEnabled);
        Assert.IsTrue(sps.SaoEnabled);
        Assert.IsFalse(sps.PcmEnabled);
    }

    /// <summary>驗證真實 HEIC（libheif + x265）的 ISOBMFF、hvcC 與 VPS/SPS/PPS 皆能正確解析為 64×48。</summary>
    [TestMethod]
    [DataRow("real_q70.heic", 1)]
    [DataRow("real_lossless_444.heic", 3)]
    public void Given_RealHeicFixture_When_InspectingContainerAndParameterSets_Then_MetadataMatches(string fixture, int expectedChromaIdc)
    {
        // Arrange
        byte[] data = Load(fixture);

        // Act
        bool isHeif = NextGenImageCodec.IsHeif(data);
        bool parsed = IsoBmffContainer.TryParse(data, out IsoBmffParsedItem? item);
        bool dimsOk = NextGenImageCodec.TryParseIsoBmffDimensions(data, out int w, out int h);

        // Assert
        Assert.IsTrue(isHeif);
        Assert.IsTrue(parsed, "IsoBmffContainer.TryParse 應成功解析真實 HEIC");
        Assert.IsNotNull(item);
        Assert.IsTrue(dimsOk);
        Assert.AreEqual(FixtureWidth, w);
        Assert.AreEqual(FixtureHeight, h);
        Assert.AreEqual("hvc1", item.PrimaryItemType);
        Assert.IsNotNull(item.CodecConfig);

        Assert.IsTrue(HevcParameterSetParser.TryParseHvcC(item.CodecConfig, out HevcDecoderConfig? cfg));
        Assert.IsTrue(cfg.Vps.Count >= 1 && cfg.Sps.Count >= 1 && cfg.Pps.Count >= 1, "hvcC 應含 VPS/SPS/PPS");
        Assert.AreEqual(4, cfg.LengthSize);
        Assert.AreEqual(expectedChromaIdc, cfg.ChromaFormat);
        Assert.AreEqual(8, cfg.BitDepthLuma);

        Assert.IsTrue(HevcParameterSetParser.TryParseVps(cfg.Vps[0], out HevcVpsInfo? vps));
        Assert.IsTrue(HevcParameterSetParser.TryParseSps(cfg.Sps[0], out HevcSpsInfo? sps));
        Assert.IsTrue(HevcParameterSetParser.TryParsePps(cfg.Pps[0], out HevcPpsInfo? pps));
        Assert.AreEqual(vps.VpsId, sps.VpsId);
        Assert.AreEqual(sps.SpsId, pps.SpsId);
        // libheif 以 64x64 編碼並用 clap 裁成 64x48：SPS 本身不含 conformance window
        Assert.AreEqual(FixtureWidth, sps.Width);
        Assert.AreEqual(FixtureWidth, sps.CroppedWidth);
        Assert.AreEqual(sps.Height, sps.CroppedHeight);
        Assert.IsNotNull(item.CleanAperture, "真實 HEIC 應帶 clap 將 64x64 裁成 64x48");
        Assert.AreEqual(FixtureWidth, item.CleanAperture.Width);
        Assert.AreEqual(FixtureHeight, item.CleanAperture.Height);
        Assert.AreEqual(expectedChromaIdc, sps.ChromaFormatIdc);
        Assert.AreEqual(8, sps.BitDepthLuma);
        Assert.AreEqual(8, sps.BitDepthChroma);
        Assert.AreEqual(cfg.GeneralProfileIdc, sps.GeneralProfileIdc);
        Assert.AreEqual(cfg.GeneralLevelIdc, sps.GeneralLevelIdc);

        Assert.IsTrue(ImageCodecReader.TryCreate(data, out ImageCodecReader? reader));
        using (reader)
        {
            Assert.AreEqual(ImageFormat.Heif, reader.Format);
            Assert.AreEqual(FixtureWidth, reader.Width);
            Assert.AreEqual(FixtureHeight, reader.Height);
        }
    }

    // ───────────────────────── 真實 JXL ─────────────────────────

    /// <summary>驗證真實 JXL（libjxl cjxl）能由 SizeHeader 取得 64×48，無論是裸碼流或 ISOBMFF 容器。</summary>
    [TestMethod]
    [DataRow("real_lossless.jxl")]
    [DataRow("real_lossy.jxl")]
    public void Given_RealJxlFixture_When_ParsingSizeHeader_Then_Is64x48(string fixture)
    {
        // Arrange
        byte[] data = Load(fixture);

        // Act
        bool isJxl = NextGenImageCodec.IsJxl(data);
        bool dimsOk = NextGenImageCodec.TryParseJxlDimensions(data, out int w, out int h);
        bool readerOk = ImageCodecReader.TryCreate(data, out ImageCodecReader? reader);

        // Assert
        Assert.IsTrue(isJxl);
        Assert.IsTrue(dimsOk);
        Assert.AreEqual(FixtureWidth, w);
        Assert.AreEqual(FixtureHeight, h);
        Assert.IsTrue(readerOk);
        using (reader)
        {
            Assert.AreEqual(ImageFormat.Jxl, reader!.Format);
            Assert.AreEqual(FixtureWidth, reader.Width);
            Assert.AreEqual(FixtureHeight, reader.Height);
        }
        Assert.IsTrue(JxlContainerParser.TryExtractCodestream(data, out byte[]? codestream));
        Assert.AreEqual(0xFF, codestream[0]);
        Assert.AreEqual(0x0A, codestream[1]);
    }

    /// <summary>驗證 JXL 容器的 jxlp 分段、size=0（延伸至檔尾）與 64-bit XL 盒長度都能正確取得尺寸並完整無損往返。</summary>
    [TestMethod]
    public void Given_SpecJxlInPartialAndExtendedBoxes_When_ParsedAndDecoded_Then_SizeAndPixelsSurvive()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(FixtureWidth, FixtureHeight);
        byte[] bare = NextGenImageCodec.EncodeJxl(rgba, FixtureWidth, FixtureHeight, wrapContainer: false, quality: 100);
        byte[] sig = [0x00, 0x00, 0x00, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];
        byte[] ftyp = [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'j', (byte)'x', (byte)'l', (byte)' ', 0, 0, 0, 0, (byte)'j', (byte)'x', (byte)'l', (byte)' '];

        int half = bare.Length / 2;
        byte[] jxlp = [.. Box("jxlp", [0, 0, 0, 0], bare.AsSpan(0, half)), .. Box("jxlp", [0x80, 0, 0, 1], bare.AsSpan(half))];
        byte[] partial = [.. sig, .. ftyp, .. jxlp];

        byte[] xl = Box("jxlc", [], bare, extendedSize: true);
        byte[] extended = [.. sig, .. ftyp, .. xl];

        byte[] toEnd = [.. sig, .. ftyp, 0, 0, 0, 0, (byte)'j', (byte)'x', (byte)'l', (byte)'c', .. bare];

        // Act
        var results = new[] { partial, extended, toEnd }.Select(file =>
        {
            bool dims = NextGenImageCodec.TryParseJxlDimensions(file, out int w, out int h);
            bool decoded = NextGenImageCodec.TryDecodeJxl(file, out RgbaImage? image);
            return (dims, w, h, decoded, image);
        }).ToArray();

        // Assert
        foreach (var r in results)
        {
            Assert.IsTrue(r.dims);
            Assert.AreEqual(FixtureWidth, r.w);
            Assert.AreEqual(FixtureHeight, r.h);
            Assert.IsTrue(r.decoded);
            Assert.IsNotNull(r.image);
            CollectionAssert.AreEqual(rgba, r.image.RgbaPixels);
        }
    }

    private static byte[] Box(string type, byte[] prefix, ReadOnlySpan<byte> payload, bool extendedSize = false)
    {
        int header = extendedSize ? 16 : 8;
        byte[] box = new byte[header + prefix.Length + payload.Length];
        if (extendedSize)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(8, 8), (ulong)box.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        }
        for (int i = 0; i < 4; i++) box[4 + i] = (byte)type[i];
        prefix.CopyTo(box, header);
        payload.CopyTo(box.AsSpan(header + prefix.Length));
        return box;
    }

    // ───────────────────────── 外掛解碼真實外部檔案與未註冊錯誤處理 ─────────────────────────

    /// <summary>驗證純託管 HEVC 外掛可正確解碼 libheif/x265 真實 HEIC 檔案（real_q70.heic），PSNR 達標。</summary>
    [TestMethod]
    public void Given_RealLossyHeicFixture_When_DecodingPureManaged_Then_MatchesOfficialDecoder()
    {
        // Arrange
        byte[] data = Load("real_q70.heic");
        Assert.IsTrue(ImageCodec.TryDecode(Load("real_q70.heic.ref.png"), out RgbaImage? refImg, out _));

        // Act
        bool ok = NextGenImageCodec.TryDecodeHeif(data, out RgbaImage? image);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(image);
        Assert.AreEqual(FixtureWidth, image.Width);
        Assert.AreEqual(FixtureHeight, image.Height);
        double psnr = ComputePsnr(image, refImg);
        Assert.IsTrue(psnr >= 45.0, $"real_q70.heic pure-managed PSNR={psnr:F2} dB (expected >= 45 dB)");
    }

    /// <summary>驗證純託管 HEVC 外掛可位元無損解碼 libheif/x265 真實 4:4:4 無損 HEIC 檔案。</summary>
    [TestMethod]
    public void Given_RealLosslessHeicFixture_When_DecodingPureManaged_Then_MatchesOfficialDecoderLosslessly()
    {
        // Arrange
        byte[] data = Load("real_lossless_444.heic");
        Assert.IsTrue(ImageCodec.TryDecode(Load("real_lossless_444.heic.ref.png"), out RgbaImage? refImg, out _));

        // Act
        bool ok = NextGenImageCodec.TryDecodeHeif(data, out RgbaImage? image);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(image);
        Assert.AreEqual(FixtureWidth, image.Width);
        Assert.AreEqual(FixtureHeight, image.Height);
        double psnr = ComputePsnr(image, refImg);
        Assert.IsTrue(psnr >= 55.0, $"real_lossless_444.heic pure-managed PSNR={psnr:F2} dB (expected >= 55 dB)");
    }

    /// <summary>驗證純託管 JXL 外掛可正確解碼 libjxl 真實無損 JXL 檔案（real_lossless.jxl）。</summary>
    [TestMethod]
    public void Given_RealLosslessJxlFixture_When_DecodingPureManaged_Then_MatchesOfficialDecoder()
    {
        // Arrange
        byte[] data = Load("real_lossless.jxl");
        Assert.IsTrue(ImageCodec.TryDecode(Load("real_lossless.jxl.ref.png"), out RgbaImage? refImg, out _));

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(data, out RgbaImage? image);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(image);
        Assert.AreEqual(FixtureWidth, image.Width);
        Assert.AreEqual(FixtureHeight, image.Height);
        double psnr = ComputePsnr(image, refImg);
        Assert.IsTrue(psnr >= 55.0, $"real_lossless.jxl pure-managed PSNR={psnr:F2} dB (expected >= 55 dB)");
    }

    /// <summary>驗證純託管 JXL 外掛可正確解碼 libjxl 真實有損 VarDCT JXL 檔案（real_lossy.jxl）。</summary>
    [TestMethod]
    public void Given_RealLossyJxlFixture_When_DecodingPureManaged_Then_MatchesOfficialDecoder()
    {
        // Arrange
        byte[] data = Load("real_lossy.jxl");
        Assert.IsTrue(ImageCodec.TryDecode(Load("real_lossy.jxl.ref.png"), out RgbaImage? refImg, out _));

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(data, out RgbaImage? image);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(image);
        Assert.AreEqual(FixtureWidth, image.Width);
        Assert.AreEqual(FixtureHeight, image.Height);
        double psnr = ComputePsnr(image, refImg);
        Assert.IsTrue(psnr >= 40.0, $"real_lossy.jxl pure-managed PSNR={psnr:F2} dB (expected >= 40 dB)");
    }

    /// <summary>驗證外部 JXL 無損檔移除容器改以裸碼流與 WrapInContainer 重新封裝後皆可解碼一致。</summary>
    [TestMethod]
    public void Given_RealJxlCodestream_When_DecodedAsBareAndWrapped_Then_BothSucceedWithIdenticalPixels()
    {
        // Arrange
        Assert.IsTrue(JxlContainerParser.TryExtractCodestream(Load("real_lossless.jxl"), out byte[]? bare));
        byte[] wrapped = JxlContainerParser.WrapInContainer(bare);

        // Act
        bool bareOk = NextGenImageCodec.TryDecodeJxl(bare, out RgbaImage? bareImage);
        bool wrappedOk = NextGenImageCodec.TryDecodeJxl(wrapped, out RgbaImage? wrappedImage);

        // Assert
        Assert.IsTrue(bareOk);
        Assert.IsTrue(wrappedOk);
        Assert.IsNotNull(bareImage);
        Assert.IsNotNull(wrappedImage);
        CollectionAssert.AreEqual(bareImage.RgbaPixels, wrappedImage.RgbaPixels);
    }

    /// <summary>驗證未註冊 HEVC 外掛時，ImageCodec.TryDecode 回傳 HEIF_CODEC_NOT_REGISTERED。</summary>
    [TestMethod]
    public void Given_HevcPluginUnregistered_When_TryDecodeHeif_Then_ReturnsNotRegisteredError()
    {
        // Arrange
        byte[] data = Load("real_q70.heic");
        HevcCodecBootstrap.Unregister();

        // Act
        bool ok;
        RgbaImage? image;
        string? error;
        try
        {
            ok = ImageCodec.TryDecode(data, out image, out error);
        }
        finally
        {
            HevcCodecBootstrap.Register();
        }

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "HEIF_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 JXL 外掛時，ImageCodec.TryDecode 回傳 JXL_CODEC_NOT_REGISTERED。</summary>
    [TestMethod]
    public void Given_JxlPluginUnregistered_When_TryDecodeJxl_Then_ReturnsNotRegisteredError()
    {
        // Arrange
        byte[] data = Load("real_lossless.jxl");
        JxlCodecBootstrap.Unregister();

        // Act
        bool ok;
        RgbaImage? image;
        string? error;
        try
        {
            ok = ImageCodec.TryDecode(data, out image, out error);
        }
        finally
        {
            JxlCodecBootstrap.Register();
        }

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "JXL_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 HEVC 外掛時，ImageCodec.EncodeHeif 拋出含 HEIF_CODEC_NOT_REGISTERED 之例外。</summary>
    [TestMethod]
    public void Given_HevcPluginUnregistered_When_EncodeHeif_Then_ThrowsNotRegisteredException()
    {
        // Arrange
        var img = new RgbaImage(8, 8, CreateGradientRgba(8, 8), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        HevcCodecBootstrap.Unregister();

        // Act
        InvalidOperationException? ex = null;
        try
        {
            _ = ImageCodec.EncodeHeif(img, in opts, out _);
        }
        catch (InvalidOperationException caught)
        {
            ex = caught;
        }
        finally
        {
            HevcCodecBootstrap.Register();
        }

        // Assert
        Assert.IsNotNull(ex);
        StringAssert.Contains(ex.Message, "HEIF_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 JXL 外掛時，ImageCodec.EncodeJxl 拋出含 JXL_CODEC_NOT_REGISTERED 之例外。</summary>
    [TestMethod]
    public void Given_JxlPluginUnregistered_When_EncodeJxl_Then_ThrowsNotRegisteredException()
    {
        // Arrange
        var img = new RgbaImage(8, 8, CreateGradientRgba(8, 8), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        JxlCodecBootstrap.Unregister();

        // Act
        InvalidOperationException? ex = null;
        try
        {
            _ = ImageCodec.EncodeJxl(img, in opts, out _);
        }
        catch (InvalidOperationException caught)
        {
            ex = caught;
        }
        finally
        {
            JxlCodecBootstrap.Register();
        }

        // Assert
        Assert.IsNotNull(ex);
        StringAssert.Contains(ex.Message, "JXL_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證毀損的 HEIF 位元流在解碼時會安全回傳 false。</summary>
    [TestMethod]
    public void Given_CorruptedHeifBitstream_When_Decoding_Then_Rejected()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(16, 16);
        byte[] heif = NextGenImageCodec.EncodeHeif(rgba, 16, 16, quality: 100);
        int mdatIdx = heif.AsSpan().IndexOf("mdat"u8);
        Assert.IsTrue(mdatIdx >= 0);
        for (int i = mdatIdx + 4; i < heif.Length; i++) heif[i] ^= 0xAA;

        // Act
        bool ok = NextGenImageCodec.TryDecodeHeif(heif, out RgbaImage? img);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證毀損的 JXL 位元流在解碼時會安全回傳 false。</summary>
    [TestMethod]
    public void Given_CorruptedJxlBitstream_When_Decoding_Then_Rejected()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(16, 16);
        byte[] jxl = NextGenImageCodec.EncodeJxl(rgba, 16, 16, wrapContainer: true, quality: 100);
        int jxlcIdx = jxl.AsSpan().IndexOf("jxlc"u8);
        Assert.IsTrue(jxlcIdx >= 0);
        for (int i = jxlcIdx + 6; i < jxl.Length; i++) jxl[i] ^= 0xAA;

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(jxl, out RgbaImage? img);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證規格合規無損往返（AVIF / HEIF I_PCM 4:4:4 GBR / JXL Modular）皆能逐位元精準還原。</summary>
    [TestMethod]
    public void Given_SpecLosslessRoundTrip_When_Decoding_Then_PixelsAreBitExact()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(33, 17);

        // Act
        byte[] avif = NextGenImageCodec.EncodeAvif(rgba, 33, 17, quality: 100);
        byte[] heif = NextGenImageCodec.EncodeHeif(rgba, 33, 17, quality: 100);
        byte[] jxl = NextGenImageCodec.EncodeJxl(rgba, 33, 17, wrapContainer: false, quality: 100);

        // Assert
        Assert.IsTrue(NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? a));
        Assert.IsTrue(NextGenImageCodec.TryDecodeHeif(heif, out RgbaImage? h));
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxl(jxl, out RgbaImage? j));
        CollectionAssert.AreEqual(rgba, a.RgbaPixels);
        CollectionAssert.AreEqual(rgba, h.RgbaPixels);
        CollectionAssert.AreEqual(rgba, j.RgbaPixels);
    }

    /// <summary>驗證純託管外掛產生的 AVIF / HEIF 之 av1C、hvcC 與參數集可被規格解析器完整讀出。</summary>
    [TestMethod]
    public void Given_PluginEncodedAvifAndHeif_When_ParsedWithSpecParsers_Then_ConfigAndSizeAreConsistent()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(40, 24);
        byte[] avif = NextGenImageCodec.EncodeAvif(rgba, 40, 24, quality: 100);
        byte[] heif = NextGenImageCodec.EncodeHeif(rgba, 40, 24, quality: 100);

        // Act
        Assert.IsTrue(IsoBmffContainer.TryParse(avif, out IsoBmffParsedItem? avifItem));
        Assert.IsTrue(IsoBmffContainer.TryParse(heif, out IsoBmffParsedItem? heifItem));
        Av1SequenceHeader? seq = FindSequenceHeader(avifItem.CodecConfig.AsSpan(4));
        Assert.IsTrue(HevcParameterSetParser.TryParseHvcC(heifItem.CodecConfig, out HevcDecoderConfig? cfg));
        Assert.IsTrue(HevcParameterSetParser.TryParseVps(cfg.Vps[0], out _));
        Assert.IsTrue(HevcParameterSetParser.TryParseSps(cfg.Sps[0], out HevcSpsInfo? sps));
        Assert.IsTrue(HevcParameterSetParser.TryParsePps(cfg.Pps[0], out _));

        // Assert
        Assert.IsNotNull(seq);
        Assert.AreEqual(40, seq.Width);
        Assert.AreEqual(24, seq.Height);
        Assert.AreEqual(0, seq.SubsamplingX);
        Assert.AreEqual(0, seq.SubsamplingY);
        Assert.AreEqual(3, sps.ChromaFormatIdc);
        Assert.AreEqual(40, sps.CroppedWidth);
        Assert.AreEqual(24, sps.CroppedHeight);
        Assert.AreEqual(cfg.ChromaFormat, sps.ChromaFormatIdc);
    }

    private static double ComputePsnr(RgbaImage a, RgbaImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 0;
        double sum = 0;
        int n = a.Width * a.Height;
        ReadOnlySpan<byte> pa = a.Pixels, pb = b.Pixels;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = pa[(i * 4) + c] - pb[(i * 4) + c];
                sum += d * d;
            }
        }
        double mse = sum / (n * 3.0);
        return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static byte[] CreateGradientRgba(int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(((x + y) * 7) & 0xFF);
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }
}
