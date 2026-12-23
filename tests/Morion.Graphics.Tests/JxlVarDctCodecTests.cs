using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// JPEG XL VarDCT 真實 <c>cjxl v0.7.0</c> 檔案合規解碼與純託管 <see cref="JxlVarDctEncoder"/> 編解碼往返測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class JxlVarDctCodecTests
{
    private static string JxlFixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Jxl", name);

    [TestInitialize]
    public void EnsureRegistered() => JxlCodecBootstrap.Register();

    [TestCleanup]
    public void RestoreRegistration() => JxlCodecBootstrap.Register();

    private static RgbaImage LoadRefPng(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (!ImageCodec.TryDecode(bytes, out RgbaImage? img, out string? err) || img is null)
            throw new InvalidOperationException($"Failed to decode reference PNG '{path}': {err}");
        return img;
    }

    private static RgbaImage CreateComplexPattern(int w, int h, bool hasAlpha)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                px[o] = (byte)Math.Clamp((int)(20 + (210 * ((Math.Sin((x * 0.08) + (y * 0.05)) * 0.5) + 0.5))), 0, 255);
                px[o + 1] = (byte)Math.Clamp((int)(30 + (190 * (y / (float)h))), 0, 255);
                px[o + 2] = (byte)Math.Clamp((int)(220 - (170 * (x / (float)w))), 0, 255);
                if (((x / 16) + (y / 16)) % 2 == 0 && x > w / 2)
                {
                    px[o] = 240;
                    px[o + 1] = 210;
                    px[o + 2] = 60;
                }
                px[o + 3] = hasAlpha ? (byte)Math.Clamp((int)(255 * ((x + y) / (float)(w + h))), 0, 255) : (byte)255;
            }
        }
        return new RgbaImage(w, h, px, hasAlpha);
    }

    private static JxlFrameHeader ParseFirstFrameHeader(byte[] codestream, out JxlImageMetadata meta)
    {
        Assert.IsTrue(JxlContainerHelper.TryExtractCodestreamArray(codestream, out byte[]? cs) && cs is not null);
        var br = new JxlBitReader(cs);
        Assert.AreEqual(0xFFu, br.ReadBits(8));
        Assert.AreEqual(0x0Au, br.ReadBits(8));
        Assert.IsTrue(JxlSizeHeader.TryRead(ref br, out JxlSizeHeader size));
        Assert.IsTrue(JxlImageMetadata.TryRead(ref br, out meta));
        br.JumpToByteBoundary();
        Assert.IsTrue(JxlFrameHeader.TryRead(size, meta, ref br, out JxlFrameHeader fh));
        return fh;
    }

    #region 真實 cjxl v0.7.0 多策略 / EPF3 / RGBA / 多群組 VarDCT 解碼

    /// <summary>驗證多策略 VarDCT 檔案 vardct_e7_allstrat.jxl 解碼後與官方 djxl 參考圖 PSNR ≥ 90 dB、誤差 ≤ 1（跨 OS 一致）。</summary>
    [TestMethod]
    public void Given_VarDctE7AllStrategiesJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_e7_allstrat.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_e7_allstrat.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.IsTrue(report.PsnrDb >= 90.0, $"Expected PSNR >= 90 dB, got {report.PsnrDb:F2} dB (maxDiff={report.MaxDiff}).");
        Assert.IsTrue(report.Ssim >= 0.99999, $"Expected SSIM >= 0.99999, got {report.Ssim:F6}.");
        Assert.IsTrue(report.MaxDiff <= 1, $"Expected MaxDiff <= 1, got {report.MaxDiff}.");
        Assert.IsTrue(report.MismatchBytes <= 1, $"Expected MismatchBytes <= 1, got {report.MismatchBytes}.");
    }

    /// <summary>驗證含三階段 EPF0+EPF1+EPF2 迴路濾波之 vardct_epf3.jxl 解碼後與參考圖 PSNR ≥ 90 dB、SSIM ≥ 0.99999。</summary>
    [TestMethod]
    public void Given_VarDctEpf3Jxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_epf3.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_epf3.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.IsTrue(report.PsnrDb >= 90.0, $"Expected PSNR >= 90 dB, got {report.PsnrDb:F2} dB (maxDiff={report.MaxDiff}).");
        Assert.IsTrue(report.Ssim >= 0.99999, $"Expected SSIM >= 0.99999, got {report.Ssim:F6}.");
        Assert.IsTrue(report.MaxDiff <= 1, $"Expected MaxDiff <= 1, got {report.MaxDiff}.");
        Assert.IsTrue(report.MismatchBytes <= 4, $"Expected MismatchBytes <= 4, got {report.MismatchBytes}.");
    }

    /// <summary>驗證含 Squeeze Alpha 額外通道之 vardct_rgba.jxl 解碼後與官方 djxl 參考圖零位元組誤差（∞ dB）。</summary>
    [TestMethod]
    public void Given_VarDctRgbaJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceIncludingAlpha()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_rgba.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_rgba.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference, includeAlpha: true);
        Assert.AreEqual(0, report.MaxDiff, $"Expected MaxDiff == 0, got {report.MaxDiff} (mismatch={report.MismatchBytes}, PSNR={report.PsnrDb:F2} dB).");
        Assert.AreEqual(0, report.MismatchBytes, $"Expected 0 mismatch bytes, got {report.MismatchBytes}.");
    }

    /// <summary>驗證多群組（300x280）且含 LZ77 ContextMap 與係數排列之 vardct_multigroup.jxl 高保真解碼（PSNR ≥ 90 dB）。</summary>
    [TestMethod]
    public void Given_VarDctMultiGroupJxl_When_DecodingSoftwareOnly_Then_MatchesReferenceWithHighFidelity()
    {
        // Arrange
        byte[] encoded = File.ReadAllBytes(JxlFixturePath("vardct_multigroup.jxl"));
        RgbaImage reference = LoadRefPng(JxlFixturePath("vardct_multigroup.ref.png"));
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(encoded, in options, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(300, decoded.Width);
        Assert.AreEqual(280, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, reference);
        Assert.IsTrue(report.PsnrDb >= 90.0, $"Expected PSNR >= 90 dB, got {report.PsnrDb:F2} dB (maxDiff={report.MaxDiff}).");
        Assert.IsTrue(report.Ssim >= 0.99999, $"Expected SSIM >= 0.99999, got {report.Ssim:F6}.");
        Assert.IsTrue(report.MaxDiff <= 1, $"Expected MaxDiff <= 1, got {report.MaxDiff}.");
        Assert.IsTrue(report.MismatchBytes <= 16, $"Expected MismatchBytes <= 16, got {report.MismatchBytes}.");
    }

    #endregion

    #region JxlVarDctEncoder / JxlSpecEncoder.Encode 編碼與往返驗證

    /// <summary>驗證 JxlSpecEncoder.Encode 於 quality=100 輸出無損 Modular 影格並可零誤差還原。</summary>
    [TestMethod]
    public void Given_Quality100_When_SpecEncode_Then_EmitsLosslessModularFrame()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(64, 48, hasAlpha: false);

        // Act
        byte[] encoded = JxlSpecEncoder.Encode(src.Pixels, src.Width, src.Height, quality: 100, wrapContainer: false);

        // Assert
        JxlFrameHeader fh = ParseFirstFrameHeader(encoded, out _);
        Assert.AreEqual(JxlFrameEncoding.Modular, fh.Encoding);
        Assert.IsTrue(JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? dec, out string? err), err);
        Assert.IsNotNull(dec);
        Assert.AreEqual(0, ImageQualityMetrics.Compute(dec, src).MismatchBytes);
    }

    /// <summary>驗證 JxlSpecEncoder.Encode 於 quality=85 輸出真正 XYB VarDCT 影格且檔案小於無損 Modular。</summary>
    [TestMethod]
    public void Given_Quality85_When_SpecEncode_Then_EmitsXybVarDctFrameSmallerThanLossless()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(128, 96, hasAlpha: false);
        byte[] lossless = JxlSpecEncoder.Encode(src.Pixels, src.Width, src.Height, quality: 100, wrapContainer: false);

        // Act
        byte[] varDct = JxlSpecEncoder.Encode(src.Pixels, src.Width, src.Height, quality: 85, wrapContainer: false);

        // Assert
        JxlFrameHeader fh = ParseFirstFrameHeader(varDct, out JxlImageMetadata meta);
        Assert.AreEqual(JxlFrameEncoding.VarDct, fh.Encoding);
        Assert.IsTrue(meta.XybEncoded);
        Assert.IsTrue(varDct.Length < lossless.Length, $"Expected VarDCT ({varDct.Length}B) < lossless ({lossless.Length}B).");
    }

    /// <summary>驗證 VarDCT 編碼器於品質 95、85、70 下呈現單調遞減之位元率與 PSNR。</summary>
    [TestMethod]
    public void Given_RgbImage_When_EncodingVarDctAtQ95Q85Q70_Then_SizeAndPsnrAreMonotonic()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(128, 96, hasAlpha: false);
        byte[] j95 = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 95);
        byte[] j85 = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85);
        byte[] j70 = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 70);

        // Act
        bool ok95 = JxlSoftwareImageCodec.Instance.TryDecode(j95, out RgbaImage? d95, out string? e95);
        bool ok85 = JxlSoftwareImageCodec.Instance.TryDecode(j85, out RgbaImage? d85, out string? e85);
        bool ok70 = JxlSoftwareImageCodec.Instance.TryDecode(j70, out RgbaImage? d70, out string? e70);
        ImageQualityReport r95 = ok95 && d95 is not null ? ImageQualityMetrics.Compute(d95, src) : default;
        ImageQualityReport r85 = ok85 && d85 is not null ? ImageQualityMetrics.Compute(d85, src) : default;
        ImageQualityReport r70 = ok70 && d70 is not null ? ImageQualityMetrics.Compute(d70, src) : default;

        // Assert
        Assert.IsTrue(ok95, e95);
        Assert.IsTrue(ok85, e85);
        Assert.IsTrue(ok70, e70);
        Assert.IsTrue(j95.Length >= j85.Length && j85.Length >= j70.Length);
        Assert.IsTrue(r95.PsnrDb >= r85.PsnrDb && r85.PsnrDb >= r70.PsnrDb);
        Assert.IsTrue(r85.PsnrDb >= 35.0, $"Expected Q85 PSNR >= 35 dB, got {r85.PsnrDb:F2} dB.");
        Assert.IsTrue(r85.Ssim >= 0.96, $"Expected Q85 SSIM >= 0.96, got {r85.Ssim:F6}.");
    }

    /// <summary>驗證 VarDCT 編碼器支援含透明通道之 RGBA 影像（quality=85）並正確保留 Alpha。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodingAndDecodingVarDctQ85_Then_PreservesColorAndAlpha()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(64, 48, hasAlpha: true);
        byte[] encoded = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, src, includeAlpha: true);
        Assert.IsTrue(report.PsnrDb >= 35.0, $"Expected PSNR >= 35 dB, got {report.PsnrDb:F2} dB.");
        Assert.IsTrue(report.Ssim >= 0.96, $"Expected SSIM >= 0.96, got {report.Ssim:F6}.");
    }

    /// <summary>驗證 VarDCT 編碼器支援非 8 倍數奇數尺寸（53x37）往返編解碼。</summary>
    [TestMethod]
    public void Given_OddDimensionImage_When_EncodingAndDecodingVarDctQ85_Then_MatchesDimensionsAndFidelity()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(53, 37, hasAlpha: false);
        byte[] encoded = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(53, decoded.Width);
        Assert.AreEqual(37, decoded.Height);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, src);
        Assert.IsTrue(report.PsnrDb >= 35.0, $"Expected PSNR >= 35 dB, got {report.PsnrDb:F2} dB.");
    }

    /// <summary>驗證 VarDCT 編碼器支援多群組（300x280）RGB 影像並維持高保真與壓縮效益。</summary>
    [TestMethod]
    public void Given_MultiGroupRgbImage_When_EncodingAndDecodingVarDctQ85_Then_RoundTripsWithHighFidelity()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(300, 280, hasAlpha: false);
        byte[] encoded = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, src);
        Assert.IsTrue(report.PsnrDb >= 38.0, $"Expected PSNR >= 38 dB, got {report.PsnrDb:F2} dB.");
        Assert.IsTrue(report.Ssim >= 0.97, $"Expected SSIM >= 0.97, got {report.Ssim:F6}.");
    }

    /// <summary>驗證 VarDCT 編碼器支援多群組（300x280）RGBA 影像（含額外 Alpha 通道）。</summary>
    [TestMethod]
    public void Given_MultiGroupRgbaImage_When_EncodingAndDecodingVarDctQ85_Then_RoundTripsWithAlpha()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(300, 280, hasAlpha: true);
        byte[] encoded = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, src, includeAlpha: true);
        Assert.IsTrue(report.PsnrDb >= 38.0, $"Expected PSNR >= 38 dB, got {report.PsnrDb:F2} dB.");
        Assert.IsTrue(report.Ssim >= 0.97, $"Expected SSIM >= 0.97, got {report.Ssim:F6}.");
    }

    /// <summary>驗證 VarDCT 編碼器在 wrapContainer=true 時輸出 ISOBMFF 容器封裝並可解碼。</summary>
    [TestMethod]
    public void Given_WrapContainerTrue_When_EncodingVarDct_Then_OutputsContainerAndDecodesCleanly()
    {
        // Arrange
        RgbaImage src = CreateComplexPattern(64, 48, hasAlpha: false);
        byte[] wrapped = JxlVarDctEncoder.EncodeVarDct(src.Pixels, src.Width, src.Height, quality: 85, wrapContainer: true);

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecode(wrapped, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.AreEqual(0x00, wrapped[0]);
        Assert.AreEqual((byte)'J', wrapped[4]);
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(ImageQualityMetrics.Compute(decoded, src).PsnrDb >= 35.0);
    }

    /// <summary>驗證 JxlVarDctEncoder.EncodeVarDct 傳入寬度為 0 時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_ZeroWidth_When_EncodeVarDct_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] pixels = new byte[16];

        // Act
        Action act = () => _ = JxlVarDctEncoder.EncodeVarDct(pixels, width: 0, height: 4);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 JxlVarDctEncoder.EncodeVarDct 傳入不足長度的 RGBA 緩衝區時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_ShortRgbaBuffer_When_EncodeVarDct_Then_ThrowsArgumentException()
    {
        // Arrange
        byte[] shortBuf = new byte[12];

        // Act
        Action act = () => _ = JxlVarDctEncoder.EncodeVarDct(shortBuf, width: 8, height: 8);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    #endregion
}
