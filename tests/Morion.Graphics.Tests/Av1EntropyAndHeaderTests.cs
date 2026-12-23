using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>AV1 位元串流、OBU、MSAC 算術編解碼、雙分量 nmv CDF 與 Sequence Header 單元測試。</summary>
[TestClass]
public sealed class Av1EntropyAndHeaderTests
{
    /// <summary>驗證 Av1BitReader 正確讀取 MSB-first 位元、有號 su(n)、非對稱 ns(n) 與小端序整數 le(n)。</summary>
    [TestMethod]
    public void Given_PackedSyntaxFields_When_ReadWithAv1BitReader_Then_ReturnsExactValues()
    {
        // Arrange
        var bw = new Av1BitWriter();
        bw.WriteBits(0b10110, 5);
        bw.WriteSu(-7, 5);
        bw.WriteNs(4, 6);
        bw.ByteAlign();
        bw.WriteRawBytes([0x34, 0x12]);
        var br = new Av1BitReader(bw.ToArray());

        // Act
        uint f5 = br.ReadBits(5);
        int su5 = br.ReadSu(5);
        uint ns6 = br.ReadNs(6);
        br.ByteAlign();
        uint le16 = br.ReadLe(2);

        // Assert
        Assert.AreEqual(0b10110u, f5);
        Assert.AreEqual(-7, su5);
        Assert.AreEqual(4u, ns6);
        Assert.AreEqual(0x1234u, le16);
    }

    /// <summary>驗證 LEB128 寫入與讀取往返精確一致。</summary>
    [TestMethod]
    public void Given_MultiByteUint_When_RoundTrippedThroughLeb128_Then_MatchesOriginal()
    {
        // Arrange
        const uint expected = 1_234_567u;
        using var ms = new MemoryStream();
        Av1BitReader.WriteLeb128(ms, expected);
        byte[] bytes = ms.ToArray();
        int pos = 0;

        // Act
        bool ok = Av1BitReader.TryReadLeb128(bytes, ref pos, out uint actual);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected, actual);
        Assert.AreEqual(bytes.Length, pos);
    }

    /// <summary>驗證截斷且最高位皆為 1 之 LEB128 位元組安全回傳 false。</summary>
    [TestMethod]
    public void Given_TruncatedLeb128_When_TryReadLeb128_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0x81, 0x82, 0x83];
        int pos = 0;

        // Act
        bool ok = Av1BitReader.TryReadLeb128(bad, ref pos, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Av1ObuReader 可正確封裝與解讀合法 OBU。</summary>
    [TestMethod]
    public void Given_WrappedObuPayload_When_ReadWithAv1ObuReader_Then_MatchesTypeAndPayload()
    {
        // Arrange
        byte[] payload = [0x11, 0x22, 0x33, 0x44];
        byte[] obu = Av1ObuReader.WrapObu(Av1ObuReader.SequenceHeader, payload);
        int pos = 0;

        // Act
        bool ok = Av1ObuReader.TryRead(obu, ref pos, out int type, out int start, out int len);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(Av1ObuReader.SequenceHeader, type);
        CollectionAssert.AreEqual(payload, obu.AsSpan(start, len).ToArray());
    }

    /// <summary>驗證 obu_forbidden_bit 為 1 時 Av1ObuReader 拒絕讀取。</summary>
    [TestMethod]
    public void Given_ObuWithForbiddenBitSet_When_TryRead_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0x8A, 0x01, 0x00];
        int pos = 0;

        // Act
        bool ok = Av1ObuReader.TryRead(bad, ref pos, out _, out _, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 OBU 宣告長度超過緩衝區邊界時 Av1ObuReader 拒絕讀取。</summary>
    [TestMethod]
    public void Given_ObuWithOutOfBoundsSize_When_TryRead_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0x0A, 0x20, 0x01, 0x02];
        int pos = 0;

        // Act
        bool ok = Av1ObuReader.TryRead(bad, ref pos, out _, out _, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Av1MsacEncoder 與 Av1MsacDecoder 跨 10,000 個混合自適應符號與特殊語法完全精確往返。</summary>
    [TestMethod]
    public void Given_TenThousandMixedSymbols_When_MsacEncodedAndDecoded_Then_AllSymbolsMatchBitExact()
    {
        // Arrange
        const int count = 10_000;
        var rng = new Random(42);
        var syms = new int[count];
        using var encCdf = new Av1CdfContext(64);
        var enc = new Av1MsacEncoder(allowUpdateCdf: true);
        for (int i = 0; i < count; i++)
        {
            int kind = i % 5;
            if (kind == 0)
            {
                syms[i] = rng.Next(0, 5);
                enc.WriteSymbolAdapt(encCdf.KfYMode(0, 0), syms[i], 4);
            }
            else if (kind == 1)
            {
                syms[i] = rng.Next(0, 2);
                enc.WriteBoolAdapt(encCdf.Skip(0), syms[i]);
            }
            else if (kind == 2)
            {
                syms[i] = rng.Next(0, 2);
                enc.WriteBoolEqui(syms[i]);
            }
            else if (kind == 3)
            {
                syms[i] = rng.Next(3, 16);
                enc.WriteHiTok(encCdf.BrTok(0, 0, 0), syms[i]);
            }
            else
            {
                syms[i] = rng.Next(0, 64);
                enc.WriteExpGolomb(syms[i]);
            }
        }
        byte[] coded = enc.Flush();

        // Act
        using var decCdf = new Av1CdfContext(64);
        var dec = new Av1MsacDecoder(coded, allowUpdateCdf: true);
        var actual = new int[count];
        for (int i = 0; i < count; i++)
        {
            int kind = i % 5;
            actual[i] = kind switch
            {
                0 => dec.ReadSymbolAdapt(decCdf.KfYMode(0, 0), 4),
                1 => dec.ReadBoolAdapt(decCdf.Skip(0)),
                2 => dec.ReadBoolEqui(),
                3 => dec.ReadHiTok(decCdf.BrTok(0, 0, 0)),
                _ => dec.ReadExpGolomb()
            };
        }

        // Assert
        CollectionAssert.AreEqual(syms, actual);
    }

    /// <summary>驗證 Av1CdfContext 中 nmv 垂直分量 (comp=0) 與水平分量 (comp=1) 擁有獨立自適應狀態。</summary>
    [TestMethod]
    public void Given_DualMvComponentCdfs_When_UpdatingComp0_Then_Comp1RemainsUnchanged()
    {
        // Arrange
        using var cdf = new Av1CdfContext(80);
        ushort[] comp1Before = cdf.MvClasses(1).ToArray();
        ushort[] comp1SignBefore = cdf.MvSign(1).ToArray();

        // Act
        Av1MsacDecoder.UpdateCdf(cdf.MvClasses(0), 3, 10);
        Av1MsacDecoder.UpdateCdf(cdf.MvSign(0), 1, 1);

        // Assert
        CollectionAssert.AreEqual(comp1Before, cdf.MvClasses(1).ToArray());
        CollectionAssert.AreEqual(comp1SignBefore, cdf.MvSign(1).ToArray());
        Assert.AreNotEqual(comp1Before[3], cdf.MvClasses(0)[3]);
    }

    /// <summary>驗證 Sequence Header 保留 timing_info 與 6 個未來 Inter 幀旗標（避免後續動畫擴充遺失資訊）。</summary>
    [TestMethod]
    public void Given_SequenceHeaderWithTimingAndInterFlags_When_Parsed_Then_PreservesAllReservedFields()
    {
        // Arrange
        var bw = new Av1BitWriter();
        bw.WriteBits(0, 3); // profile 0
        bw.WriteBit(0); bw.WriteBit(0); // still=0, reduced=0
        bw.WriteBit(1); // timing_info_present=1
        bw.WriteBits(1001u, 32); // num_units_in_display_tick
        bw.WriteBits(60000u, 32); // time_scale
        bw.WriteBit(1); // equal_picture_interval=1
        bw.WriteBits(0b00110, 5); // uvlc(5)
        bw.WriteBit(0); // decoder_model_info_present=0
        bw.WriteBit(0); // initial_display_delay_present=0
        bw.WriteBits(0, 5); // 1 operating point
        bw.WriteBits(0, 12); bw.WriteBits(8, 5); bw.WriteBit(0); // idc, level=8, tier=0
        bw.WriteBits(5, 4); bw.WriteBits(5, 4); bw.WriteBits(63, 6); bw.WriteBits(47, 6); // 64x48
        bw.WriteBit(0); // frame_id_numbers_present=0
        bw.WriteBit(0); bw.WriteBit(1); bw.WriteBit(1); // sb128=0, filter_intra=1, intra_edge=1
        bw.WriteBit(1); bw.WriteBit(0); bw.WriteBit(1); bw.WriteBit(1); // interintra, masked, warped, dual_filter
        bw.WriteBit(1); bw.WriteBit(1); bw.WriteBit(1); // order_hint, jnt_comp, ref_frame_mvs
        bw.WriteBit(1); bw.WriteBit(1); // choose_sct=1, choose_int_mv=1
        bw.WriteBits(6, 3); // order_hint_bits=7
        bw.WriteBit(0); bw.WriteBit(1); bw.WriteBit(1); // superres=0, cdef=1, restoration=1
        bw.WriteBit(0); bw.WriteBit(0); bw.WriteBit(0); // 8-bit, mono=0, color_desc=0
        bw.WriteBit(1); bw.WriteBits(0, 2); bw.WriteBit(0); bw.WriteBit(0); // full_range, csp, sep_uv, fg
        bw.WriteTrailingOneBit();

        // Act
        bool ok = Av1HeadersParser.TryParseSequenceHeader(bw.ToArray(), out Av1SequenceHeader? seq);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(seq);
        Assert.AreEqual(1001u, seq.NumUnitsInDisplayTick);
        Assert.AreEqual(60000u, seq.TimeScale);
        Assert.AreEqual(5u, seq.NumTicksPerPictureMinus1);
        Assert.IsTrue(seq.EnableInterIntraCompound);
        Assert.IsFalse(seq.EnableMaskedCompound);
        Assert.IsTrue(seq.EnableWarpedMotion);
        Assert.IsTrue(seq.EnableDualFilter);
        Assert.IsTrue(seq.EnableJntComp);
        Assert.IsTrue(seq.EnableRefFrameMvs);
    }

    /// <summary>驗證非法 seq_profile（值大於 2）時 Sequence Header 解析安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidSequenceProfile_When_TryParseSequenceHeader_Then_ReturnsFalse()
    {
        // Arrange
        var bw = new Av1BitWriter();
        bw.WriteBits(3, 3);
        bw.WriteBits(0, 16);

        // Act
        bool ok = Av1HeadersParser.TryParseSequenceHeader(bw.ToArray(), out Av1SequenceHeader? seq);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(seq);
    }
}
