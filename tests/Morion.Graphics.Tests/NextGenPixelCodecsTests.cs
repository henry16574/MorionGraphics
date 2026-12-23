using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public class NextGenPixelCodecsTests
{
    /// <summary>驗證純託管 AVIF (AV1 Intra WHT4x4 無失真) 編碼與 SoftwareOnly 完整像素解碼往返可零誤差還原 RGBA。</summary>
    [TestMethod]
    public void Given_RgbaImageWithAlpha_When_EncodedAndDecodedAvifLosslessSoftware_Then_PreservesExactRgbaPixels()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(24, 16, withAlpha: true);
        var encodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        var decodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        byte[] avif = ImageCodec.Encode(src, ImageFormat.Avif, in encodeOpt, out CodecExecutionInfo encInfo);
        ImageFormat fmt = ImageCodec.DetectFormat(avif);
        bool ok = ImageCodec.TryDecode(avif, in decodeOpt, out RgbaImage? decoded, out CodecExecutionInfo decInfo, out string? err);

        // Assert
        Assert.IsFalse(encInfo.UsedHardware);
        Assert.IsFalse(decInfo.UsedHardware);
        Assert.AreEqual(ImageFormat.Avif, fmt);
        Assert.IsTrue(ok, err);
        Assert.AreEqual(24, decoded!.Width);
        Assert.AreEqual(16, decoded.Height);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }

    /// <summary>驗證純託管 AVIF 有損 4:2:0 DCT 模式 (Quality=85) 可編解碼且保持低誤差與準確維度（含高頻棋盤色度子取樣）。</summary>
    [TestMethod]
    public void Given_RgbImage_When_EncodedAndDecodedAvifLossy_Then_RestoresLowErrorPixels()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(16, 16, withAlpha: false);
        var encodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);

        // Act
        byte[] avif = ImageCodec.EncodeAvif(src, in encodeOpt, out _);
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(16, decoded!.Width);
        double mae = ComputeMeanAbsRgbError(src.RgbaPixels, decoded.RgbaPixels);
        Assert.IsTrue(mae < 16.0, $"Expected 4:2:0 lossy MAE < 16.0 on 16x16 XOR pattern, got {mae:F2}.");
    }

    /// <summary>驗證純託管 AVIF 解碼器遇到損壞位元流時應安全回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_CorruptedAvifBytes_When_TryDecodeAvif_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0, 0, 0, 16, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f', 0, 0, 0, 0];

        // Act
        bool ok = ImageCodec.TryDecode(bad, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? img, out _, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證純託管 HEIF (HEVC/H.265 I_PCM 4:4:4 Identity GBR 無失真 + Alpha 輔助層) 編碼與完整像素解碼可零誤差還原 RGBA。</summary>
    [TestMethod]
    public void Given_RgbaImageWithAlpha_When_EncodedAndDecodedHeifLosslessSoftware_Then_PreservesDimensionsAndAlpha()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(20, 12, withAlpha: true);
        var encodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        var decodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        byte[] heic = ImageCodec.EncodeHeif(src, in encodeOpt, out CodecExecutionInfo encInfo);
        ImageFormat fmt = ImageCodec.DetectFormat(heic);
        bool ok = ImageCodec.TryDecode(heic, in decodeOpt, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsFalse(encInfo.UsedHardware);
        Assert.AreEqual(ImageFormat.Heif, fmt);
        Assert.IsTrue(ok, err);
        Assert.AreEqual(20, decoded!.Width);
        Assert.AreEqual(12, decoded.Height);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }

    /// <summary>驗證純託管 HEIF 有損標準 CABAC Intra 4:2:0 模式 (Quality=85) 可於 SoftwareOnly 解碼並維持合理失真。</summary>
    [TestMethod]
    public void Given_RgbImage_When_EncodedAndDecodedHeifLossy_Then_RestoresLowErrorPixels()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(16, 16, withAlpha: false);

        // Act
        byte[] heic = NextGenImageCodec.EncodeHeif(src.Pixels, src.Width, src.Height, quality: 85);
        bool ok = NextGenImageCodec.TryDecodeHeif(heic, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(16, decoded!.Width);
        double mae = ComputeMeanAbsRgbError(src.RgbaPixels, decoded.RgbaPixels);
        Assert.IsTrue(mae < 25.0, $"Expected H.265 4:2:0 lossy MAE < 25.0 on high-freq pattern, got {mae:F2}.");
    }

    /// <summary>驗證純託管 HEIF 解碼器遇到損壞資料時應安全回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_CorruptedHeifBytes_When_TryDecodeHeif_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0, 0, 0, 12, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c'];

        // Act
        bool ok = NextGenImageCodec.TryDecodeHeif(bad, out RgbaImage? decoded);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
    }

    /// <summary>驗證純託管 JPEG XL (0xFF 0x0A Modular Lossless + SubtractGreen RCT) 編解碼往返可位元級精準還原含 Alpha 影像。</summary>
    [TestMethod]
    public void Given_RgbaImageWithAlpha_When_EncodedAndDecodedJxlRawCodestream_Then_PreservesExactRgbaPixels()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(24, 24, withAlpha: true);
        var encodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        var decodeOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        byte[] jxl = ImageCodec.EncodeJxl(src, in encodeOpt, out CodecExecutionInfo encInfo);
        ImageFormat fmt = ImageCodec.DetectFormat(jxl);
        bool ok = ImageCodec.TryDecode(jxl, in decodeOpt, out RgbaImage? decoded, out CodecExecutionInfo decInfo, out string? err);

        // Assert
        Assert.IsFalse(encInfo.UsedHardware);
        Assert.IsFalse(decInfo.UsedHardware);
        Assert.AreEqual(ImageFormat.Jxl, fmt);
        Assert.IsTrue(ok, err);
        Assert.AreEqual(24, decoded!.Width);
        Assert.AreEqual(24, decoded.Height);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }

    /// <summary>驗證純託管 JPEG XL ISOBMFF JXL 容器封裝 (wrapContainer=true) 可正確偵測維度並完整解碼。</summary>
    [TestMethod]
    public void Given_RgbImageWrappedInJxlIsoBmffContainer_When_InspectedAndDecoded_Then_PreservesExactPixels()
    {
        // Arrange
        RgbaImage src = CreateTestPatternImage(18, 12, withAlpha: false);

        // Act
        byte[] containerJxl = NextGenImageCodec.EncodeJxl(src.Pixels, src.Width, src.Height, wrapContainer: true);
        bool readerOk = ImageCodecReader.TryCreate(containerJxl, out ImageCodecReader? reader);
        bool ok = ImageCodec.TryDecode(containerJxl, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(readerOk);
        Assert.AreEqual(18, reader!.Width);
        Assert.AreEqual(12, reader.Height);
        Assert.IsTrue(ok, err);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded!.RgbaPixels);
    }

    /// <summary>驗證 JPEG XL 對純色單一殘差符號影像 (Gradient Predictor + SubtractGreen RCT) 亦能正確建樹並無失真還原。</summary>
    [TestMethod]
    public void Given_SolidNonBlackImage_When_EncodedAndDecodedJxl_Then_PreservesExactSolidPixels()
    {
        // Arrange
        byte[] px = new byte[16 * 16 * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = 42; px[i + 1] = 175; px[i + 2] = 230; px[i + 3] = 255;
        }
        var src = new RgbaImage(16, 16, px, hasNonOpaqueAlpha: false);

        // Act
        byte[] jxl = NextGenImageCodec.EncodeJxl(src.Pixels, src.Width, src.Height);
        bool ok = NextGenImageCodec.TryDecodeJxl(jxl, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded!.RgbaPixels);
    }

    /// <summary>驗證純託管 JXL 解碼器遇到無效位元流時應安全回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_InvalidJxlBytes_When_TryDecodeJxl_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bad = [0xFF, 0x0A, 0x00];

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(bad, out RgbaImage? decoded);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
    }

    private static RgbaImage CreateTestPatternImage(int w, int h, bool withAlpha)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(80 + (((x ^ y) & 7) * 20));
                rgba[o + 3] = withAlpha ? (byte)(x < w / 2 ? 128 : 255) : (byte)255;
            }
        }
        return new RgbaImage(w, h, rgba, withAlpha);
    }

    private static double ComputeMeanAbsRgbError(byte[] a, byte[] b)
    {
        long sum = 0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i += 4)
        {
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
        }
        return sum / Math.Max(1.0, (n / 4.0) * 3.0);
    }
}
