using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 純託管 ISO/IEC 18181-1 JPEG XL 編解碼外掛（<c>Morion.Graphics.Codecs.Jxl</c>）規格合規性與真實檔案驗證測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class JxlCodecConformanceTests
{
    private static string RealFixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", name);

    private static string JxlFixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Jxl", name);

    private static string AnimRefPath(int frameIndexOneBased) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Jxl", "anim_3frames_ref", $"frame_{frameIndexOneBased:D2}.png");

    [TestInitialize]
    public void EnsureRegistered()
    {
        JxlCodecBootstrap.Register();
    }

    [TestCleanup]
    public void RestoreRegistration()
    {
        JxlCodecBootstrap.Register();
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
        double psnr = mse <= 0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        return (psnr, maxDiff, mismatch);
    }

    private static RgbaImage CreatePatternImage(int width, int height, bool includeAlpha)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                pixels[o] = (byte)((x * 15 + y * 3) & 255);
                pixels[o + 1] = (byte)((y * 19 + x * 7) & 255);
                pixels[o + 2] = (byte)(((x ^ y) * 17 + 40) & 255);
                pixels[o + 3] = includeAlpha ? (byte)((x * 11 + y * 13 + 20) & 255) : (byte)255;
            }
        }
        return new RgbaImage(width, height, pixels, includeAlpha);
    }

    private static RgbaImage[] ReadAllFrames(IAnimatedImageDecoder decoder)
    {
        var list = new List<RgbaImage>();
        while (decoder.TryReadNextFrame(out ImageFrame frame))
            list.Add(frame.Image);
        return [.. list];
    }

    #region 無損 Modular 真實檔案（零位元組誤差）

    /// <summary>驗證純託管解碼 real_lossless.jxl 時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_RealLosslessJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_lossless.jxl"));
        RgbaImage reference = LoadRefPng(RealFixturePath("real_lossless.jxl.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out CodecExecutionInfo info, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.IsFalse(info.UsedHardware);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    /// <summary>驗證純託管解碼灰階無損 grayscale_lossless.jxl 時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_GrayscaleLosslessJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("grayscale_lossless.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("grayscale_lossless.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    /// <summary>驗證純託管解碼含透明通道無損 lossless_rgba.jxl 時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_LosslessRgbaJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("lossless_rgba.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("lossless_rgba.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    /// <summary>驗證純託管解碼 effort=1 之 modular_rgba_lossless_e1.jxl（Weighted 預測子與 YCoCg RCT）時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_ModularRgbaLosslessE1Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("modular_rgba_lossless_e1.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("modular_rgba_lossless_e1.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    /// <summary>驗證純託管解碼奇數尺寸 odd_dims.jxl（53x37）時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_OddDimensionsLosslessJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("odd_dims.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("odd_dims.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(53, decoded.Width);
        Assert.AreEqual(37, decoded.Height);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    /// <summary>驗證純託管解碼 ISOBMFF 容器封裝 container_lossless.jxl 時，與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_ContainerLosslessJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("container_lossless.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("container_lossless.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (double psnr, int maxDiff, int mismatch) = CompareRgba(decoded, reference);
        Assert.AreEqual(0, mismatch, $"Expected 0 mismatch bytes, got {mismatch} (maxDiff={maxDiff}, PSNR={psnr:F2} dB).");
    }

    #endregion

    #region 動畫解碼與串流重置

    /// <summary>驗證 TryDecodeAnimated 解碼 anim_3frames.jxl 時，回傳 3 影格、每格 100ms、LoopCount=0 且皆零位元組誤差。</summary>
    [TestMethod]
    public void Given_Animated3FramesJxl_When_TryDecodeAnimated_Then_DecodesAllFramesBitExactWithDurations()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("anim_3frames.jxl"));
        RgbaImage ref0 = LoadRefPng(AnimRefPath(1));
        RgbaImage ref1 = LoadRefPng(AnimRefPath(2));
        RgbaImage ref2 = LoadRefPng(AnimRefPath(3));

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecodeAnimated(encoded, out AnimatedImage? animated, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(animated);
        Assert.AreEqual(0, animated.LoopCount);
        Assert.AreEqual(3, animated.Frames.Count);
        Assert.AreEqual(100, animated.Frames[0].DelayMs);
        Assert.AreEqual(100, animated.Frames[1].DelayMs);
        Assert.AreEqual(100, animated.Frames[2].DelayMs);
        Assert.AreEqual(0, CompareRgba(animated.Frames[0].Image, ref0).MismatchBytes);
        Assert.AreEqual(0, CompareRgba(animated.Frames[1].Image, ref1).MismatchBytes);
        Assert.AreEqual(0, CompareRgba(animated.Frames[2].Image, ref2).MismatchBytes);
    }

    /// <summary>驗證 TryOpenAnimation 串流解碼並呼叫 Reset() 後，再次讀取 3 影格仍與參考圖零位元組誤差。</summary>
    [TestMethod]
    public void Given_OpenAnimationDecoderAfterReset_When_ReadingAllFrames_Then_ReplaysAllFramesBitExact()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("anim_3frames.jxl"));
        RgbaImage ref0 = LoadRefPng(AnimRefPath(1));
        RgbaImage ref1 = LoadRefPng(AnimRefPath(2));
        RgbaImage ref2 = LoadRefPng(AnimRefPath(3));
        Assert.IsTrue(JxlSoftwareImageCodec.Instance.TryOpenAnimation(encoded, out IAnimatedImageDecoder? decoder, out string? err), err);
        Assert.IsNotNull(decoder);
        using IAnimatedImageDecoder sut = decoder;
        RgbaImage[] firstPass = ReadAllFrames(sut);
        Assert.AreEqual(3, firstPass.Length);
        sut.Reset();

        // Act
        RgbaImage[] secondPass = ReadAllFrames(sut);

        // Assert
        Assert.AreEqual(3, secondPass.Length);
        Assert.AreEqual(0, CompareRgba(secondPass[0], ref0).MismatchBytes);
        Assert.AreEqual(0, CompareRgba(secondPass[1], ref1).MismatchBytes);
        Assert.AreEqual(0, CompareRgba(secondPass[2], ref2).MismatchBytes);
    }

    #endregion

    #region Modular Lossy 與 VarDCT 真實檔案

    /// <summary>驗證純託管解碼 modular_lossy.jxl（XYB 預設 4:2:0 Squeeze 與 LfChannelDequant）時，PSNR 達 45 dB 以上。</summary>
    [TestMethod]
    public void Given_ModularLossyJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("modular_lossy.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("modular_lossy.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        (double psnr, int maxDiff, _) = CompareRgba(decoded, reference);
        Assert.IsTrue(psnr >= 45.0, $"Expected PSNR >= 45 dB, got {psnr:F2} dB (maxDiff={maxDiff}).");
    }

    /// <summary>驗證純託管解碼 real_lossy.jxl（Dct8x8 VarDCT）時，與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_RealLossyDct8x8Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_lossy.jxl"));
        RgbaImage reference = LoadRefPng(RealFixturePath("real_lossy.jxl.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    /// <summary>驗證多策略 VarDCT 檔案 vardct_d05.jxl 解碼後與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_VarDctD05Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_d05.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_d05.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    /// <summary>驗證多策略 VarDCT 檔案 vardct_d10.jxl 解碼後與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_VarDctD10Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_d10.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_d10.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    /// <summary>驗證多策略 VarDCT 檔案 vardct_d30.jxl（含預設 FrameHeader x_qm_scale=3）解碼後與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_VarDctD30Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_d30.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_d30.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(48, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    /// <summary>驗證多策略 VarDCT 檔案 vardct_large.jxl（128x96）解碼後與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_VarDctLargeJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_large.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_large.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(128, decoded.Width);
        Assert.AreEqual(96, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    #endregion

    #region JxlSpecEncoder 無損編解碼往返

    /// <summary>驗證 JxlSpecEncoder 輸出裸碼流 RGB 無損 JXL 後，純託管解碼可零位元組誤差還原。</summary>
    [TestMethod]
    public void Given_RgbImage_When_EncodeBareCodestreamAndDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        RgbaImage source = CreatePatternImage(17, 13, includeAlpha: false);
        byte[] encoded = JxlSpecEncoder.EncodeModular(source.Pixels, source.Width, source.Height, quality: 100, wrapContainer: false);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(0, CompareRgba(decoded, source).MismatchBytes);
    }

    /// <summary>驗證 JxlSpecEncoder 輸出 ISOBMFF 容器封裝 RGB 無損 JXL 後，純託管解碼可零位元組誤差還原。</summary>
    [TestMethod]
    public void Given_RgbImage_When_EncodeContainerAndDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        RgbaImage source = CreatePatternImage(17, 13, includeAlpha: false);
        byte[] encoded = JxlSpecEncoder.EncodeModular(source.Pixels, source.Width, source.Height, quality: 100, wrapContainer: true);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(0, CompareRgba(decoded, source).MismatchBytes);
    }

    /// <summary>驗證 JxlSpecEncoder 輸出裸碼流 RGBA 無損 JXL 後，純託管解碼可零位元組誤差還原（含 Alpha）。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodeBareCodestreamAndDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        RgbaImage source = CreatePatternImage(17, 13, includeAlpha: true);
        byte[] encoded = JxlSpecEncoder.EncodeModular(source.Pixels, source.Width, source.Height, quality: 100, wrapContainer: false);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(0, CompareRgba(decoded, source).MismatchBytes);
    }

    /// <summary>驗證 JxlSpecEncoder 輸出 ISOBMFF 容器封裝 RGBA 無損 JXL 後，純託管解碼可零位元組誤差還原（含 Alpha）。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodeContainerAndDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        RgbaImage source = CreatePatternImage(17, 13, includeAlpha: true);
        byte[] encoded = JxlSpecEncoder.EncodeModular(source.Pixels, source.Width, source.Height, quality: 100, wrapContainer: true);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(0, CompareRgba(decoded, source).MismatchBytes);
    }

    #endregion

    #region 反面測試與邊界條件

    /// <summary>驗證解除註冊 JXL 外掛後呼叫解碼，應回傳 JXL_CODEC_NOT_REGISTERED 錯誤碼。</summary>
    [TestMethod]
    public void Given_UnregisteredJxlCodec_When_TryDecode_Then_ReturnsCodecNotRegisteredError()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(RealFixturePath("real_lossless.jxl"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        JxlCodecBootstrap.Unregister();

        try
        {
            // Act
            bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

            // Assert
            Assert.IsFalse(ok);
            Assert.IsNull(decoded);
            Assert.IsNotNull(err);
            StringAssert.Contains(err, "JXL_CODEC_NOT_REGISTERED");
        }
        finally
        {
            JxlCodecBootstrap.Register();
        }
    }

    /// <summary>驗證解除註冊 JXL 外掛後呼叫 EncodeJxl，應拋出含 JXL_CODEC_NOT_REGISTERED 的 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_UnregisteredJxlCodec_When_EncodeJxl_Then_ThrowsCodecNotRegisteredException()
    {
        // Arrange
        RgbaImage source = CreatePatternImage(8, 8, includeAlpha: false);
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        JxlCodecBootstrap.Unregister();

        try
        {
            // Act
            Action act = () => _ = ImageCodec.EncodeJxl(source, in options, out _);

            // Assert
            InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
            StringAssert.Contains(ex.Message, "JXL_CODEC_NOT_REGISTERED");
        }
        finally
        {
            JxlCodecBootstrap.Register();
        }
    }

    /// <summary>驗證輸入損毀的位元組資料時，解碼器應安全拒絕並回傳錯誤訊息。</summary>
    [TestMethod]
    public void Given_CorruptedJxlBytes_When_TryDecode_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] corrupted = [0xFF, 0x0A, 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01, 0x02, 0x03];

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(corrupted, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(err);
    }

    /// <summary>驗證輸入截斷的 real_lossless.jxl 碼流時，解碼器應安全拒絕並回傳錯誤。</summary>
    [TestMethod]
    public void Given_TruncatedJxlStream_When_TryDecode_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] full = File.ReadAllBytes(RealFixturePath("real_lossless.jxl"));
        byte[] truncated = full[..(full.Length / 2)];

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(truncated, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(err);
    }

    /// <summary>驗證對已 Dispose 的 JxlAnimationDecoder 呼叫 TryReadNextFrame 時，應拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedAnimationDecoder_When_TryReadNextFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("anim_3frames.jxl"));
        Assert.IsTrue(JxlSoftwareImageCodec.Instance.TryOpenAnimation(encoded, out IAnimatedImageDecoder? decoder, out string? err), err);
        Assert.IsNotNull(decoder);
        decoder.Dispose();

        // Act
        Action act = () => _ = decoder.TryReadNextFrame(out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 JxlSpecEncoder.EncodeModular 傳入無效寬度（0 或負數）時，應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidZeroWidth_When_EncodeModular_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] pixels = new byte[16];

        // Act
        Action act = () => _ = JxlSpecEncoder.EncodeModular(pixels, width: 0, height: 4);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion
}
