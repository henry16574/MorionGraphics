using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 高位深 <see cref="PixelFormat"/> 與 <see cref="Pixmap"/> 編解碼契約單元測試。
/// </summary>
[TestClass]
public sealed class HighBitDepthPixmapCodecTests
{
    /// <summary>驗證新增之高位深與 24-bit 像素格式回傳正確的每像素位元組數。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Rgba16161616, 8)]
    [DataRow(PixelFormat.Gray16, 2)]
    [DataRow(PixelFormat.Rgb888, 3)]
    [DataRow(PixelFormat.Rgb161616, 6)]
    public void Given_HighBitDepthFormat_When_QueryingBytesPerPixel_Then_ReturnsExpectedSize(PixelFormat format, int expectedBpp)
    {
        // Arrange
        var info = new PixmapInfo(4, 4, format, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        int actual = info.BytesPerPixel;

        // Assert
        Assert.AreEqual(expectedBpp, actual);
    }

    /// <summary>驗證 16-bit RGBA PNG 經由 <c>ImageCodec.TryDecodePixmap</c> 解碼後完整保留 16-bit 精度。</summary>
    [TestMethod]
    public void Given_Rgba16Png_When_DecodingToPixmap_Then_PreservesFull16BitValues()
    {
        // Arrange
        int w = 4, h = 2;
        var srcInfo = new PixmapInfo(w, h, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        Pixmap src = Pixmap.Allocate(srcInfo);
        ushort[] expected = [0, 1234, 32768, 65535, 50000, 10000, 4000, 45000];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (y * src.RowBytes) + (x * 8);
                BinaryPrimitives.WriteUInt16LittleEndian(src.Span[off..], expected[x % 4]);
                BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(off + 2)..], expected[(x + 1) % 4]);
                BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(off + 4)..], expected[(x + 2) % 4]);
                BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(off + 6)..], expected[(x + 3) % 4]);
            }
        }
        byte[] encoded = PngCodec.Encode(src, new PngEncodeOptions(PngColorMode.Rgba16));

        // Act
        bool ok = ImageCodec.TryDecodePixmap(encoded, out Pixmap? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(PixelFormat.Rgba16161616, decoded.Info.Format);
        CollectionAssert.AreEqual(src.Span.ToArray(), decoded.Span.ToArray());
    }

    /// <summary>驗證 16-bit Grayscale PNG 經由 <c>ImageCodec.TryDecodePixmap</c> 解碼後保留 Gray16 格式與數值。</summary>
    [TestMethod]
    public void Given_Gray16Png_When_DecodingToPixmap_Then_PreservesGray16Values()
    {
        // Arrange
        int w = 5, h = 1;
        var srcInfo = new PixmapInfo(w, h, PixelFormat.Gray16, AlphaType.Opaque, ColorSpace.Srgb);
        Pixmap src = Pixmap.Allocate(srcInfo);
        ushort[] vals = [0, 1, 16384, 49152, 65535];
        for (int x = 0; x < w; x++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(x * 2)..], vals[x]);
        }
        byte[] encoded = PngCodec.Encode(src, new PngEncodeOptions(PngColorMode.Gray16));

        // Act
        bool ok = ImageCodec.TryDecodePixmap(encoded, out Pixmap? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(PixelFormat.Gray16, decoded.Info.Format);
        CollectionAssert.AreEqual(src.Span.ToArray(), decoded.Span.ToArray());
    }

    /// <summary>驗證指定 <c>targetFormat</c> 時 <c>ImageCodec.TryDecodePixmap</c> 可正確轉換輸出格式。</summary>
    [TestMethod]
    public void Given_Rgba16Png_When_DecodingWithTargetFormatRgbaF16_Then_ConvertsFormatCorrectly()
    {
        // Arrange
        var src = Pixmap.Allocate(new PixmapInfo(2, 2, PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.Srgb));
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[..], 65535);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[2..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[4..], 32768);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[6..], 65535);
        byte[] encoded = PngCodec.Encode(src, new PngEncodeOptions(PngColorMode.Rgba16));

        // Act
        bool ok = ImageCodec.TryDecodePixmap(encoded, out Pixmap? decoded, out string? error, PixelFormat.RgbaF16);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(PixelFormat.RgbaF16, decoded.Info.Format);
        Assert.AreEqual(1f, decoded.GetPixelColorF(0, 0).R, 0.01f);
        Assert.AreEqual(0f, decoded.GetPixelColorF(0, 0).G, 0.01f);
        Assert.AreEqual(0.5f, decoded.GetPixelColorF(0, 0).B, 0.01f);
    }

    /// <summary>驗證 <see cref="PixelFormat.Rgba16161616"/> 與 <see cref="PixelFormat.Rgba8888"/> 往返轉換精準一致。</summary>
    [TestMethod]
    public void Given_Rgba16Pixmap_When_ConvertingToRgba8AndBack_Then_MatchesExpectedValues()
    {
        // Arrange
        var src = Pixmap.Allocate(new PixmapInfo(2, 1, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[0..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[2..], 257 * 128);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[4..], 65535);
        BinaryPrimitives.WriteUInt16LittleEndian(src.Span[6..], 257 * 64);

        // Act
        Pixmap r8 = src.ConvertTo(src.Info with { Format = PixelFormat.Rgba8888 });
        Pixmap back = r8.ConvertTo(src.Info with { Format = PixelFormat.Rgba16161616 });

        // Assert
        Assert.AreEqual(0, r8.Span[0]);
        Assert.AreEqual(128, r8.Span[1]);
        Assert.AreEqual(255, r8.Span[2]);
        Assert.AreEqual(64, r8.Span[3]);
        Assert.AreEqual((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(back.Span[0..]));
        Assert.AreEqual((ushort)(257 * 128), BinaryPrimitives.ReadUInt16LittleEndian(back.Span[2..]));
        Assert.AreEqual((ushort)65535, BinaryPrimitives.ReadUInt16LittleEndian(back.Span[4..]));
    }

    /// <summary>驗證傳入毀損位元組給 <c>ImageCodec.TryDecodePixmap</c> 時安全回傳失敗。</summary>
    [TestMethod]
    public void Given_InvalidBytes_When_TryDecodePixmap_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] garbage = [0x01, 0x02, 0x03, 0x04];

        // Act
        bool ok = ImageCodec.TryDecodePixmap(garbage, out Pixmap? decoded, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(error);
    }

    /// <summary>驗證 <c>ImageCodec.Encode(Pixmap, ImageFormat, in CodecOptions, out CodecExecutionInfo)</c> 支援直接從高位深 Pixmap 編碼為 PNG 與 JPEG。</summary>
    [TestMethod]
    [DataRow(ImageFormat.Png)]
    [DataRow(ImageFormat.Jpeg)]
    public void Given_Rgba16Pixmap_When_EncodingViaImageCodec_Then_ProducesDecodableImage(ImageFormat format)
    {
        // Arrange
        var src = Pixmap.Allocate(new PixmapInfo(8, 8, PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.Srgb));
        for (int i = 0; i < 64; i++)
        {
            int o = i * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[o..], (ushort)(i * 1024));
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(o + 2)..], 32768);
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(o + 4)..], 65535);
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(o + 6)..], 65535);
        }

        // Act
        var opts = new CodecOptions(Quality: 90);
        byte[] encoded = ImageCodec.Encode(src, format, in opts, out _);

        // Assert
        Assert.AreEqual(format, ImageCodec.DetectFormat(encoded));
        Assert.IsTrue(ImageCodec.TryReadHeader(encoded, out ImageHeaderInfo header));
        Assert.AreEqual(8, header.Width);
        Assert.AreEqual(8, header.Height);
    }
}
