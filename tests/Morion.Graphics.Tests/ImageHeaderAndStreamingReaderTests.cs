using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 零像素解碼標頭快讀（<see cref="ImageHeaderInspector"/>）、原生 DCT 縮放、局部裁切與串流逐掃描線解碼單元測試。
/// </summary>
[TestClass]
public sealed class ImageHeaderAndStreamingReaderTests
{
    private static RgbaImage CreateTestPattern(int width, int height)
    {
        byte[] px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                px[o] = (byte)((x * 255) / Math.Max(1, width - 1));
                px[o + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                px[o + 2] = (byte)(((x + y) * 13) & 0xFF);
                px[o + 3] = 255;
            }
        }
        return new RgbaImage(width, height, px, hasNonOpaqueAlpha: false);
    }

    /// <summary>驗證 <see cref="ImageCodec.TryReadHeader(ReadOnlySpan{byte}, out ImageHeaderInfo)"/> 可正確快讀多種格式標頭。</summary>
    [TestMethod]
    [DataRow(ImageFormat.Png)]
    [DataRow(ImageFormat.Jpeg)]
    [DataRow(ImageFormat.WebP)]
    [DataRow(ImageFormat.Bmp)]
    [DataRow(ImageFormat.Gif)]
    [DataRow(ImageFormat.Ico)]
    public void Given_ValidImageBytes_When_TryReadHeader_Then_ReturnsExactDimensionsAndFormat(ImageFormat format)
    {
        // Arrange
        RgbaImage src = CreateTestPattern(32, 24);
        var opts = new CodecOptions(Quality: 90);
        byte[] encoded = ImageCodec.Encode(src, format, in opts, out _);

        // Act
        bool ok = ImageCodec.TryReadHeader(encoded, out ImageHeaderInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(format, info.Format);
        Assert.AreEqual(32, info.Width);
        Assert.AreEqual(24, info.Height);
    }

    /// <summary>驗證 JPEG 僅有至 SOS 前之標頭（截斷熵編碼資料）仍可零解碼快讀尺寸。</summary>
    [TestMethod]
    public void Given_TruncatedJpegAfterSos_When_TryReadHeaderFromStream_Then_SucceedsWithoutDecodingPixels()
    {
        // Arrange
        byte[] full = JpegEncoder.Encode(CreateTestPattern(64, 48).RgbaPixels, 64, 48, 85);
        int sosIdx = -1;
        for (int i = 0; i < full.Length - 1; i++)
        {
            if (full[i] == 0xFF && full[i + 1] == 0xDA) { sosIdx = i; break; }
        }
        byte[] headerOnly = full[..(sosIdx + 2)];
        using var ms = new MemoryStream(headerOnly);

        // Act
        bool ok = ImageCodec.TryReadHeader(ms, out ImageHeaderInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(ImageFormat.Jpeg, info.Format);
        Assert.AreEqual(64, info.Width);
        Assert.AreEqual(48, info.Height);
    }

    /// <summary>驗證 PNG <see cref="ImageCodecReader"/> 支援真串流逐掃描線讀取與 SkipScanlines。</summary>
    [TestMethod]
    public void Given_PngStream_When_ReadingAndSkippingScanlines_Then_MatchesFullDecode()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(20, 16);
        byte[] png = PngCodec.Encode(src.RgbaPixels, src.Width, src.Height);
        using var ms = new MemoryStream(png);
        byte[] slice = new byte[20 * 4 * 4];

        // Act
        bool opened = ImageCodecReader.TryCreate(ms, out ImageCodecReader? reader);
        using (reader)
        {
            bool supportsTrue = reader?.SupportsTrueScanlines ?? false;
            bool started = reader?.StartScanlines() ?? false;
            int skipped = reader?.SkipScanlines(6) ?? -1;
            int read = reader?.ReadScanlines(slice, 4) ?? -1;

            // Assert
            Assert.IsTrue(opened);
            Assert.IsTrue(supportsTrue);
            Assert.IsTrue(started);
            Assert.AreEqual(6, skipped);
            Assert.AreEqual(4, read);
            byte[] expected = src.RgbaPixels[(6 * 20 * 4)..(10 * 20 * 4)];
            CollectionAssert.AreEqual(expected, slice);
        }
    }

    /// <summary>驗證 BMP <see cref="ImageCodecReader"/> 支援真串流逐掃描線讀取與局部裁切。</summary>
    [TestMethod]
    public void Given_BmpStream_When_ReadingSubsetAndScanlines_Then_MatchesSourcePixels()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(16, 12);
        byte[] bmp = BmpEncoder.Encode(src.RgbaPixels, src.Width, src.Height);
        using var ms = new MemoryStream(bmp);
        var subset = new RectI(4, 3, 6, 4);

        // Act
        bool opened = ImageCodecReader.TryCreate(ms, out ImageCodecReader? reader);
        using (reader)
        {
            bool supportsTrue = reader?.SupportsTrueScanlines ?? false;
            RgbaImage? cropped = null;
            bool ok = reader?.TryGetPixels(out cropped, subset) ?? false;

            // Assert
            Assert.IsTrue(opened);
            Assert.IsTrue(supportsTrue);
            Assert.IsTrue(ok);
            Assert.IsNotNull(cropped);
            Assert.AreEqual(6, cropped.Width);
            Assert.AreEqual(4, cropped.Height);
            Assert.AreEqual(src.RgbaPixels[(((3 * 16) + 4) * 4)], cropped.RgbaPixels[0]);
        }
    }

    /// <summary>驗證 JPEG 原生 DCT 縮放（1/2, 1/4, 1/8）回傳正確尺寸且與原圖一致。</summary>
    [TestMethod]
    [DataRow(0.5f, 32, 24)]
    [DataRow(0.25f, 16, 12)]
    [DataRow(0.125f, 8, 6)]
    public void Given_Jpeg_When_DecodingWithNativeDctScale_Then_ReturnsExpectedScaledDimensions(float scale, int expectedW, int expectedH)
    {
        // Arrange
        RgbaImage src = CreateTestPattern(64, 48);
        byte[] jpeg = JpegEncoder.Encode(src.RgbaPixels, src.Width, src.Height, 90);

        // Act
        bool opened = ImageCodecReader.TryCreate(jpeg, out ImageCodecReader? reader);
        using (reader)
        {
            bool supportsNative = reader?.SupportsNativeScaledDecode ?? false;
            PointI scaledDim = reader?.GetScaledDimensions(scale) ?? default;
            RgbaImage? scaled = null;
            bool ok = reader?.TryGetPixels(out scaled, subset: null, targetSize: scaledDim) ?? false;

            // Assert
            Assert.IsTrue(opened);
            Assert.IsTrue(supportsNative);
            Assert.AreEqual(expectedW, scaledDim.X);
            Assert.AreEqual(expectedH, scaledDim.Y);
            Assert.IsTrue(ok);
            Assert.IsNotNull(scaled);
            Assert.AreEqual(expectedW, scaled.Width);
            Assert.AreEqual(expectedH, scaled.Height);
        }
    }

    /// <summary>驗證 JPEG 串流逐掃描線讀取與局部裁切解碼正確執行。</summary>
    [TestMethod]
    public void Given_BaselineJpeg_When_DecodingScanlinesAndSubset_Then_Succeeds()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(32, 32);
        byte[] jpeg = JpegEncoder.Encode(src.RgbaPixels, src.Width, src.Height, 95);
        byte[] buf = new byte[32 * 8 * 4];

        // Act
        bool opened = ImageCodecReader.TryCreate(jpeg, out ImageCodecReader? reader);
        using (reader)
        {
            bool started = reader?.StartScanlines() ?? false;
            int skipped = reader?.SkipScanlines(8) ?? -1;
            int read = reader?.ReadScanlines(buf, 8) ?? -1;
            RgbaImage? subImg = null;
            bool subOk = reader?.TryGetPixels(out subImg, new RectI(8, 8, 16, 16)) ?? false;

            // Assert
            Assert.IsTrue(opened);
            Assert.IsTrue(started);
            Assert.AreEqual(8, skipped);
            Assert.AreEqual(8, read);
            Assert.IsTrue(subOk);
            Assert.IsNotNull(subImg);
            Assert.AreEqual(16, subImg.Width);
            Assert.AreEqual(16, subImg.Height);
        }
    }

    /// <summary>驗證無效串流資料傳入 <see cref="ImageCodec.TryReadHeader(Stream, out ImageHeaderInfo)"/> 回傳 false。</summary>
    [TestMethod]
    public void Given_CorruptedStream_When_TryReadHeader_Then_ReturnsFalse()
    {
        // Arrange
        using var ms = new MemoryStream([0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01]);

        // Act
        bool ok = ImageCodec.TryReadHeader(ms, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 <see cref="ImageCodec.Encode(RgbaImage, ImageFormat, Stream, in CodecOptions, out CodecExecutionInfo)"/> 串流編碼往返一致。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodingAndDecodingViaStream_Then_RoundTripsLosslesslyForPng()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(16, 12);
        var opts = new CodecOptions();
        using var ms = new MemoryStream();

        // Act
        ImageCodec.Encode(src, ImageFormat.Png, ms, in opts, out _);
        ms.Position = 0;
        bool ok = ImageCodec.TryDecode(ms, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }
}
