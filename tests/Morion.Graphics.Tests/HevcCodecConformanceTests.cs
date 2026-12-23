using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// 純託管 ITU-T H.265 / HEIF 編解碼外掛（<c>Morion.Graphics.Codecs.Hevc</c>）規格合規性與真實檔案驗證測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class HevcCodecConformanceTests
{
    private static string RealFixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", name);

    private static string HevcFixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Hevc", name);

    [TestInitialize]
    public void EnsureRegistered()
    {
        HevcCodecBootstrap.Register();
    }

    [TestCleanup]
    public void RestoreRegistration()
    {
        HevcCodecBootstrap.Register();
    }

    private static RgbaImage LoadRefPng(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (!ImageCodec.TryDecode(bytes, out RgbaImage? img, out string? err) || img is null)
            throw new InvalidOperationException($"Failed to decode reference PNG '{path}': {err}");
        return img;
    }

    private static (double Psnr, int MaxDiff, int MismatchBytes) CompareRgba(RgbaImage actual, RgbaImage expected)
    {
        if (actual.Width != expected.Width || actual.Height != expected.Height)
            return (-1, 255, int.MaxValue);

        ReadOnlySpan<byte> a = actual.Pixels;
        ReadOnlySpan<byte> b = expected.Pixels;
        bool hasAlpha = actual.HasNonOpaqueAlpha || expected.HasNonOpaqueAlpha;
        double sumSq = 0;
        int maxDiff = 0;
        int mismatch = 0;
        int totalPx = actual.Width * actual.Height;
        for (int p = 0; p < totalPx; p++)
        {
            int o = p * 4;
            for (int c = 0; c < 4; c++)
            {
                int d = Math.Abs(a[o + c] - b[o + c]);
                if (d > 0) mismatch++;
                if (d > maxDiff) maxDiff = d;
                if (c < 3 || hasAlpha) sumSq += d * d;
            }
        }
        double mse = sumSq / (totalPx * (hasAlpha ? 4.0 : 3.0));
        double psnr = mse <= 0 ? 999.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        return (psnr, maxDiff, mismatch);
    }

    private static RgbaImage[] DecodeAllMp4Frames(string mp4Path, out IsoBmffTrackInfo track)
    {
        byte[] data = File.ReadAllBytes(mp4Path);
        Assert.IsTrue(IsoBmffTrackParser.TryParse(data, out IsoBmffMovieInfo? movie) && movie.PrimaryVisualTrack is not null);
        track = movie.PrimaryVisualTrack;
        var cfg = new VideoTrackConfig(
            track.CodecFourCc, track.Width, track.Height, track.CodecConfig ?? [],
            track.MatrixCoefficients, track.FullRange, track.HasColr);
        Assert.IsTrue(VideoCodecRegistry.TryCreateDecoder(track.CodecFourCc, out IVideoTrackDecoder? decoder) && decoder is not null);
        using (decoder)
        {
            Assert.IsTrue(decoder.TryConfigure(cfg));
            var decoded = new RgbaImage[track.Samples.Count];
            for (int i = 0; i < track.Samples.Count; i++)
            {
                IsoBmffTrackSample s = track.Samples[i];
                ReadOnlySpan<byte> pkt = data.AsSpan((int)s.FileOffset, s.Length);
                Assert.IsTrue(decoder.TryDecodeFrame(pkt, out RgbaImage? fr) && fr is not null);
                decoded[i] = fr;
            }
            return decoded;
        }
    }

    /// <summary>驗證純託管解碼 real_q70.heic 時，SPS Conformance Window 與 clap 不重複裁切且 PSNR 達 45 dB 以上。</summary>
    [TestMethod]
    public void Given_RealQ70Heic_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_q70.heic"));
        RgbaImage reference = LoadRefPng(RealFixturePath("real_q70.heic.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out CodecExecutionInfo info, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.IsFalse(info.UsedHardware);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        (double psnr, int maxDiff, _) = CompareRgba(decoded, reference);
        Assert.IsTrue(psnr >= 45.0, $"Expected PSNR >= 45 dB, got {psnr:F2} dB (maxDiff={maxDiff}).");
    }

    /// <summary>驗證純託管解碼 real_lossless_444.heic（Identity GBR 4:4:4 無損）時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_RealLossless444Heic_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_lossless_444.heic"));
        RgbaImage reference = LoadRefPng(RealFixturePath("real_lossless_444.heic.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected bit-exact match, got mismatch={mismatch} (PSNR={psnr:F2} dB, maxDiff={maxDiff}).");
    }

    /// <summary>驗證純託管解碼真實 10-bit Main10 HEIC 時，正確套用 QpBdOffsetY 並達 50 dB 以上 PSNR。</summary>
    [TestMethod]
    public void Given_Real10BitMain10Heic_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(HevcFixturePath("hevc_10bit_main10.heic"));
        RgbaImage reference = LoadRefPng(HevcFixturePath("hevc_10bit_main10.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        (double psnr, int maxDiff, _) = CompareRgba(decoded, reference);
        Assert.IsTrue(psnr >= 50.0, $"Expected PSNR >= 50 dB, got {psnr:F2} dB (maxDiff={maxDiff}).");
    }

    /// <summary>驗證純託管解碼 2x2 分塊拼貼 HEIC（grid/dimg）時，四個 tile 正確裁切與拼接且零誤差。</summary>
    [TestMethod]
    public void Given_RealGridHeic_When_DecodingSoftwareOnly_Then_StitchesAllTilesBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(HevcFixturePath("hevc_grid.heic"));
        RgbaImage reference = LoadRefPng(HevcFixturePath("hevc_grid.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(64, decoded.Height);
        (_, _, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch);
    }

    /// <summary>驗證純託管解碼含 auxl Alpha 平面之真實 HEIC 時，RGB 與 Alpha 通道皆與參考圖零誤差。</summary>
    [TestMethod]
    public void Given_RealAlphaHeic_When_DecodingSoftwareOnly_Then_PreservesExactRgbAndAlpha()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(HevcFixturePath("hevc_alpha.heic"));
        RgbaImage reference = LoadRefPng(HevcFixturePath("hevc_alpha.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        (_, _, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch);
    }

    /// <summary>驗證透過 VideoCodecRegistry 解碼多幀 HEVC MP4（hvc1 I/P/B 序列）時，首幀（I-frame）與 ffmpeg 參考圖一致。</summary>
    [TestMethod]
    public void Given_HevcMp4Sequence_When_DecodingFirstIntraFrame_Then_MatchesFfmpegReference()
    {
        // Arrange
        string mp4Path = HevcFixturePath("hevc_seq.mp4");
        RgbaImage reference = LoadRefPng(HevcFixturePath("hevc_seq_f1.ref.png"));

        // Act
        RgbaImage[] decoded = DecodeAllMp4Frames(mp4Path, out IsoBmffTrackInfo track);

        // Assert
        RgbaImage frame0 = decoded[track.DisplayOrderIndices[0]];
        (double psnr, int maxDiff, _) = CompareRgba(frame0, reference);
        Assert.IsTrue(psnr >= 42.0, $"I-frame PSNR={psnr:F2} dB (maxDiff={maxDiff}).");
    }

    /// <summary>驗證多幀 HEVC MP4 序列之所有 6 幀（含 P/B 雙向預測與顯示重排）皆與 ffmpeg 參考圖達 42 dB 以上。</summary>
    [TestMethod]
    public void Given_HevcMp4Sequence_When_DecodingAllReorderedFrames_Then_MinimumPsnrExceeds42Db()
    {
        // Arrange
        string mp4Path = HevcFixturePath("hevc_seq.mp4");

        // Act
        RgbaImage[] decoded = DecodeAllMp4Frames(mp4Path, out IsoBmffTrackInfo track);

        // Assert
        Assert.AreEqual(6, track.DisplayOrderIndices.Count);
        double minPsnr = double.MaxValue;
        for (int d = 0; d < track.DisplayOrderIndices.Count; d++)
        {
            RgbaImage reference = LoadRefPng(HevcFixturePath($"hevc_seq_f{d + 1}.ref.png"));
            (double psnr, _, _) = CompareRgba(decoded[track.DisplayOrderIndices[d]], reference);
            if (psnr < minPsnr) minPsnr = psnr;
        }
        Assert.IsTrue(minPsnr >= 42.0, $"Expected all frames >= 42 dB, min={minPsnr:F2} dB.");
    }

    /// <summary>驗證 HevcSpecIntraEncoder 無損模式（quality=100, I_PCM 4:4:4 Identity GBR）往返編解碼零位元組誤差。</summary>
    [TestMethod]
    public void Given_SourcePng_When_EncodingAndDecodingLosslessHeic_Then_RoundTripsBitExact()
    {
        // Arrange
        RgbaImage source = LoadRefPng(RealFixturePath("source.png"));
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);

        // Act
        byte[] encoded = ImageCodec.Encode(source, ImageFormat.Heif, in opts, out _);
        bool ok = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (_, _, int mismatch) = CompareRgba(decoded, source);
        Assert.AreEqual(0, mismatch);
    }

    /// <summary>驗證 HevcSpecIntraEncoder 有損模式（quality=85, CABAC Intra 4:2:0）往返編解碼維持高視覺品質。</summary>
    [TestMethod]
    public void Given_SourcePng_When_EncodingAndDecodingLossyHeic_Then_PreservesReasonablePsnr()
    {
        // Arrange
        RgbaImage source = LoadRefPng(RealFixturePath("source.png"));
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);

        // Act
        byte[] encoded = ImageCodec.Encode(source, ImageFormat.Heif, in opts, out _);
        bool ok = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(source.Width, decoded.Width);
        Assert.AreEqual(source.Height, decoded.Height);
        (double psnr, _, _) = CompareRgba(decoded, source);
        Assert.IsTrue(psnr >= 24.0, $"Expected lossy round-trip PSNR >= 24 dB, got {psnr:F2} dB.");
    }

    /// <summary>驗證未註冊 HevcCodecBootstrap 時，SoftwareOnly 解碼 HEIC 回傳 HEIF_CODEC_NOT_REGISTERED 錯誤碼。</summary>
    [TestMethod]
    public void Given_HevcCodecUnregistered_When_DecodingHeic_Then_ReturnsNotRegisteredError()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_q70.heic"));
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        HevcCodecBootstrap.Unregister();

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "HEIF_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證 VideoCodecRegistry 針對 hvc1 與 hev1 皆可建立 HevcVideoTrackDecoder，且 hev1 分支獨立可用。</summary>
    [TestMethod]
    public void Given_HevcCodecRegistered_When_CreatingHev1Decoder_Then_ReturnsConfiguredHev1Instance()
    {
        // Arrange
        var cfg = new VideoTrackConfig("hev1", 64, 48, ReadOnlyMemory<byte>.Empty, 6, true, false);

        // Act
        bool created = VideoCodecRegistry.TryCreateDecoder("hev1", out IVideoTrackDecoder? decoder);
        bool configured = false;
        string? fourCc = null;
        if (decoder is not null)
        {
            using (decoder)
            {
                configured = decoder.TryConfigure(in cfg);
                fourCc = decoder.CodecFourCc;
            }
        }

        // Assert
        Assert.IsTrue(created);
        Assert.IsNotNull(decoder);
        Assert.IsTrue(configured);
        Assert.AreEqual("hev1", fourCc);
    }

    /// <summary>驗證 HevcVideoTrackDecoder 收到不支援之 FourCC 時，TryConfigure 安全回傳 false。</summary>
    [TestMethod]
    public void Given_UnsupportedFourCc_When_ConfiguringHevcVideoTrackDecoder_Then_ReturnsFalse()
    {
        // Arrange
        using var decoder = new HevcVideoTrackDecoder("hvc1");
        var badCfg = new VideoTrackConfig("av01", 64, 48, ReadOnlyMemory<byte>.Empty, 6, true, false);

        // Act
        bool configured = decoder.TryConfigure(in badCfg);

        // Assert
        Assert.IsFalse(configured);
    }

    /// <summary>驗證 HevcVideoTrackDecoder 收到空封包時，TryDecodeFrame 安全回傳 false。</summary>
    [TestMethod]
    public void Given_EmptyPacket_When_DecodingHevcVideoFrame_Then_ReturnsFalse()
    {
        // Arrange
        using var decoder = new HevcVideoTrackDecoder("hvc1");
        var cfg = new VideoTrackConfig("hvc1", 64, 48, ReadOnlyMemory<byte>.Empty, 6, true, false);
        decoder.TryConfigure(in cfg);

        // Act
        bool ok = decoder.TryDecodeFrame(ReadOnlySpan<byte>.Empty, out RgbaImage? frame);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(frame);
    }

    /// <summary>驗證 HevcVideoTrackDecoder 在 Dispose 後呼叫 TryDecodeFrame 應拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedVideoTrackDecoder_When_TryDecodeFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var decoder = new HevcVideoTrackDecoder("hvc1");
        decoder.Dispose();

        // Act
        Action act = () => decoder.TryDecodeFrame([0, 0, 0, 2, 0x26, 0x01], out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 HevcSequenceDecoder 開啟無效容器位元組時，回傳 false 與明確錯誤碼。</summary>
    [TestMethod]
    public void Given_InvalidSequenceBytes_When_OpeningHevcSequenceDecoder_Then_ReturnsParseError()
    {
        // Arrange
        byte[] invalid = [1, 2, 3, 4, 5, 6, 7, 8];

        // Act
        bool ok = HevcSequenceDecoder.TryOpen(invalid, out HevcSequenceDecoder? seq, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(seq);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "HEIF_SEQUENCE_PARSE_FAILED");
    }

    /// <summary>驗證 HevcSoftwareImageCodec 收到損毀之 HEIF 容器時，回傳 false 而非輸出損毀像素。</summary>
    [TestMethod]
    public void Given_CorruptedHeicBytes_When_TryDecodeHeif_Then_ReturnsFalse()
    {
        // Arrange
        byte[] corrupted = [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF];
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(corrupted, in opts, out RgbaImage? image, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsNotNull(err);
    }
}
