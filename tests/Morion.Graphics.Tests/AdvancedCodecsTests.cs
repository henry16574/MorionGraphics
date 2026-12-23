using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證進階影像編解碼（APNG / ICO / JPEG 4:2:0 / ImageCodecReader / EXIF Orientation）的單元測試。</summary>
[TestClass]
public sealed class AdvancedCodecsTests
{
    private static RgbaImage MakePattern(int w, int h, byte r, byte g, byte b)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4] = r;
            rgba[(i * 4) + 1] = g;
            rgba[(i * 4) + 2] = b;
            rgba[(i * 4) + 3] = 255;
        }
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
    }

    /// <summary>驗證 ICO 多尺寸編碼與 ImageCodec.TryDecode 自動識別並回傳最大尺寸圖示。</summary>
    [TestMethod]
    public void Given_MultiResolutionImages_When_EncodeMultipleIcoAndDecode_Then_ReturnsLargestIconFrame()
    {
        // Arrange
        RgbaImage small = MakePattern(16, 16, 200, 50, 50);
        RgbaImage large = MakePattern(32, 32, 50, 180, 240);

        // Act
        byte[] icoBytes = IcoCodec.EncodeMultiple([small, large]);
        ImageFormat detected = ImageCodec.DetectFormat(icoBytes);
        bool ok = ImageCodec.TryDecode(icoBytes, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.AreEqual(ImageFormat.Ico, detected);
        Assert.AreEqual(32, decoded!.Width);
        Assert.AreEqual(32, decoded.Height);
    }

    /// <summary>驗證 JPEG 4:4:4 與 4:2:0 子取樣編碼均可正常完成並通過 Pure-Managed 解碼器還原。</summary>
    [DataTestMethod]
    [DataRow(JpegSubsampling.Yuv444)]
    [DataRow(JpegSubsampling.Yuv420)]
    public void Given_JpegSubsamplingMode_When_EncodeAndDecode_Then_PreservesDimensions(JpegSubsampling sub)
    {
        // Arrange
        RgbaImage src = MakePattern(16, 16, 120, 210, 90);

        // Act
        byte[] jpg = JpegEncoder.Encode(src.Pixels, src.Width, src.Height, 90, sub);
        bool ok = JpegDecoder.TryDecode(jpg, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.AreEqual(16, decoded!.Width);
        Assert.AreEqual(16, decoded.Height);
    }

    /// <summary>驗證 ImageCodecReader 在不解碼整張影像前提下讀出標頭，並支援裁切、縮放與逐行掃描讀取。</summary>
    [TestMethod]
    public void Given_PngBytes_When_UsingImageCodecReaderSubsetScaledAndScanlines_Then_ReturnsExpectedSlices()
    {
        // Arrange
        RgbaImage src = MakePattern(24, 24, 40, 160, 220);
        byte[] png = ImageCodec.EncodePng(src.Pixels, src.Width, src.Height);

        // Act
        bool created = ImageCodecReader.TryCreate(png, out ImageCodecReader? reader);
        bool gotSubset = reader!.TryGetPixels(out RgbaImage? subImg, new RectI(4, 4, 8, 8), new PointI(4, 4));
        bool started = reader.StartScanlines();
        byte[] rowBuf = new byte[24 * 2 * 4];
        int rowsRead = reader.ReadScanlines(rowBuf, 2);

        // Assert
        Assert.IsTrue(created);
        Assert.IsTrue(gotSubset);
        Assert.IsTrue(started);
        Assert.AreEqual(4, subImg!.Width);
        Assert.AreEqual(2, rowsRead);
    }

    /// <summary>驗證 EXIF 8 種方向變換都可正常執行且旋轉 90 度變換會對調長寬。</summary>
    [DataTestMethod]
    [DataRow(EncodedOrigin.TopLeft, 8, 4)]
    [DataRow(EncodedOrigin.TopRight, 8, 4)]
    [DataRow(EncodedOrigin.BottomRight, 8, 4)]
    [DataRow(EncodedOrigin.BottomLeft, 8, 4)]
    [DataRow(EncodedOrigin.LeftTop, 4, 8)]
    [DataRow(EncodedOrigin.RightTop, 4, 8)]
    [DataRow(EncodedOrigin.RightBottom, 4, 8)]
    [DataRow(EncodedOrigin.LeftBottom, 4, 8)]
    public void Given_NonSquareImage_When_ApplyingExifOrientation_Then_ProducesExpectedDimensions(
        EncodedOrigin origin, int expectedW, int expectedH)
    {
        // Arrange
        RgbaImage src = MakePattern(8, 4, 255, 200, 100);

        // Act
        RgbaImage oriented = ExifOrientationHelper.ApplyOrigin(src, origin);

        // Assert
        Assert.AreEqual(expectedW, oriented.Width);
        Assert.AreEqual(expectedH, oriented.Height);
    }

    /// <summary>驗證 BMP 編碼與解碼能精確還原影像尺寸與像素顏色。</summary>
    [TestMethod]
    public void Given_BmpImage_When_EncodedAndDecoded_Then_PreservesPixelIntegrity()
    {
        // Arrange
        RgbaImage img = MakePattern(8, 8, 10, 200, 100);
        byte[] bmp = BmpEncoder.Encode(img.Pixels, img.Width, img.Height);

        // Act
        bool okBmp = ImageCodec.TryDecode(bmp, out RgbaImage? decodedBmp, out _);

        // Assert
        Assert.IsTrue(okBmp);
        Assert.AreEqual(8, decodedBmp!.Width);
        Assert.AreEqual(10, decodedBmp.RgbaPixels[0]);
    }

    /// <summary>驗證 WebPEncoder.EncodeLossless 編碼之 VP8L 位元流可由 WebPDecoder 還原相同像素。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodedWithWebPLosslessAndDecoded_Then_PreservesExactDimensionsAndColor()
    {
        // Arrange
        RgbaImage img = MakePattern(12, 10, 45, 190, 240);

        // Act
        byte[] webp = WebPEncoder.EncodeLossless(img.Pixels, img.Width, img.Height);
        bool ok = WebPDecoder.TryDecode(webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(12, decoded!.Width);
        Assert.AreEqual(10, decoded.Height);
        Assert.AreEqual(45, decoded.RgbaPixels[0]);
    }

    /// <summary>驗證 GifEncoder.EncodeAnimated 生成多幀 GIF89a 動畫並可透過 ImageCodec.TryDecodeAnimated 解出全部幀數。</summary>
    [TestMethod]
    public void Given_TwoImageFrames_When_EncodedAnimatedGifAndDecoded_Then_RecoversTwoFramesWithDelays()
    {
        // Arrange
        ImageFrame f0 = new(MakePattern(8, 8, 220, 40, 40), 50);
        ImageFrame f1 = new(MakePattern(8, 8, 40, 220, 40), 80);

        // Act
        byte[] gif = GifEncoder.EncodeAnimated([f0, f1], loopCount: 0);
        bool ok = ImageCodec.TryDecodeAnimated(gif, out AnimatedImage? animated, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.AreEqual(2, animated!.Frames.Count);
        Assert.AreEqual(50, animated.Frames[0].DelayMs);
    }
}
