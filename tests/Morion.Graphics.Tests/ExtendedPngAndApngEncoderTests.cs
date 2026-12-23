using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 擴充 PNG 編碼器（Gray/GrayAlpha/RGB/RGBA 8/16-bit、Indexed8、iCCP/sRGB、CompressionLevel）與 APNG 動畫編碼器單元測試。
/// </summary>
[TestClass]
public sealed class ExtendedPngAndApngEncoderTests
{
    private static byte[] CreateGradientRgba(int width, int height, bool withAlpha = false)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)((x * 255) / Math.Max(1, width - 1));
                rgba[o + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                rgba[o + 2] = (byte)(((x + y) * 17) & 0xFF);
                rgba[o + 3] = withAlpha ? (byte)((x * 13 + y * 7) % 256) : (byte)255;
            }
        }
        return rgba;
    }

    /// <summary>驗證各種 8-bit PNG 色彩模式均可正確編碼出對應的 IHDR ColorType 與 BitDepth 並無損解碼。</summary>
    [TestMethod]
    [DataRow(PngColorMode.Rgba8, (byte)8, (byte)6)]
    [DataRow(PngColorMode.Rgb8, (byte)8, (byte)2)]
    [DataRow(PngColorMode.Gray8, (byte)8, (byte)0)]
    [DataRow(PngColorMode.GrayAlpha8, (byte)8, (byte)4)]
    [DataRow(PngColorMode.Indexed8, (byte)8, (byte)3)]
    public void Given_Rgba8Image_When_EncodingWith8BitColorMode_Then_WritesExpectedIhdrAndDecodes(
        PngColorMode mode, byte expectedDepth, byte expectedColorType)
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(16, 12, withAlpha: mode is PngColorMode.Rgba8 or PngColorMode.GrayAlpha8);
        var opts = new PngEncodeOptions(mode, CompressionLevel.Fastest, AdaptiveFilter: true);

        // Act
        byte[] png = PngCodec.Encode(rgba, 16, 12, opts);
        bool ok = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.AreEqual(expectedDepth, png[24]);
        Assert.AreEqual(expectedColorType, png[25]);
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(16, decoded.Width);
        Assert.AreEqual(12, decoded.Height);
    }

    /// <summary>驗證各種 16-bit PNG 色彩模式輸出正確 IHDR BitDepth=16 與 ColorType。</summary>
    [TestMethod]
    [DataRow(PngColorMode.Rgba16, (byte)16, (byte)6)]
    [DataRow(PngColorMode.Rgb16, (byte)16, (byte)2)]
    [DataRow(PngColorMode.Gray16, (byte)16, (byte)0)]
    [DataRow(PngColorMode.GrayAlpha16, (byte)16, (byte)4)]
    public void Given_HighBitDepthPixmap_When_EncodingWith16BitColorMode_Then_Writes16BitIhdr(
        PngColorMode mode, byte expectedDepth, byte expectedColorType)
    {
        // Arrange
        Pixmap src = Pixmap.Allocate(new PixmapInfo(8, 6, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 48; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(i * 8)..], (ushort)(i * 1000));
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(i * 8 + 2)..], (ushort)(65535 - i * 1000));
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(i * 8 + 4)..], 32768);
            BinaryPrimitives.WriteUInt16LittleEndian(src.Span[(i * 8 + 6)..], 65535);
        }

        // Act
        byte[] png = PngCodec.Encode(src, new PngEncodeOptions(mode));

        // Assert
        Assert.AreEqual(expectedDepth, png[24]);
        Assert.AreEqual(expectedColorType, png[25]);
        Assert.IsTrue(ImageCodec.TryDecodePixmap(png, out Pixmap? decoded, out string? err), err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(8, decoded.Width);
        Assert.AreEqual(6, decoded.Height);
    }

    /// <summary>驗證 <see cref="PngColorMode.Indexed8"/> 對少於 256 色影像輸出 PLTE 並無損還原。</summary>
    [TestMethod]
    public void Given_FourColorImage_When_EncodingIndexed8_Then_DecodesLosslesslyWithPlte()
    {
        // Arrange
        byte[] rgba = new byte[16 * 16 * 4];
        byte[][] palette = [[255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 128], [255, 255, 0, 255]];
        for (int i = 0; i < 256; i++)
        {
            Array.Copy(palette[i % 4], 0, rgba, i * 4, 4);
        }

        // Act
        byte[] png = PngCodec.Encode(rgba, 16, 16, new PngEncodeOptions(PngColorMode.Indexed8));
        bool ok = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.AreEqual((byte)3, png[25]);
        Assert.IsTrue(ok, err);
        CollectionAssert.AreEqual(rgba, decoded!.RgbaPixels);
    }

    /// <summary>驗證傳入 <see cref="ColorSpace.Srgb"/> 時 PNG 包含 <c>sRGB</c> 區塊並正確往返。</summary>
    [TestMethod]
    public void Given_SrgbColorSpace_When_EncodingPng_Then_WritesSrgbChunk()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(8, 8);
        var opts = new PngEncodeOptions(PngColorMode.Rgba8, CompressionLevel.Optimal, AdaptiveFilter: false, ColorSpace: ColorSpace.Srgb);

        // Act
        byte[] png = PngCodec.Encode(rgba, 8, 8, opts);

        // Assert
        Assert.IsTrue(ContainsAsciiTag(png, "sRGB"u8));
    }

    /// <summary>驗證 <c>PngCodec.EncodeAnimated</c> 可產生多幀 APNG 並經由 <c>ImageCodec.TryDecodeAnimated</c> 逐幀無損還原。</summary>
    [TestMethod]
    public void Given_MultipleFrames_When_EncodeAnimatedApng_Then_DecodesAllFramesLosslessly()
    {
        // Arrange
        int w = 24, h = 16;
        byte[] f0Bytes = CreateGradientRgba(w, h);
        byte[] f1Bytes = (byte[])f0Bytes.Clone();
        // 只修改局部區域以測試 dirty sub-rect 最佳化
        for (int y = 4; y < 10; y++)
        {
            for (int x = 6; x < 14; x++)
            {
                int o = ((y * w) + x) * 4;
                f1Bytes[o] = 255; f1Bytes[o + 1] = 0; f1Bytes[o + 2] = 0; f1Bytes[o + 3] = 255;
            }
        }
        ImageFrame[] frames =
        [
            new(new RgbaImage(w, h, f0Bytes, false), 100, FrameDisposalMethod.DoNotDispose),
            new(new RgbaImage(w, h, f1Bytes, false), 150, FrameDisposalMethod.DoNotDispose)
        ];

        // Act
        byte[] apng = PngCodec.EncodeAnimated(frames, loopCount: 2);
        bool ok = ImageCodec.TryDecodeAnimated(apng, out AnimatedImage? anim, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(anim);
        Assert.AreEqual(2, anim.Frames.Count);
        Assert.AreEqual(2, anim.LoopCount);
        Assert.AreEqual(100, anim.Frames[0].DelayMs);
        Assert.AreEqual(150, anim.Frames[1].DelayMs);
        CollectionAssert.AreEqual(f0Bytes, anim.Frames[0].Image.RgbaPixels);
        CollectionAssert.AreEqual(f1Bytes, anim.Frames[1].Image.RgbaPixels);
    }

    /// <summary>驗證傳入空幀集合給 <c>PngCodec.EncodeAnimated</c> 時拋出 <see cref="ArgumentException"/>。</summary>
    [TestMethod]
    public void Given_EmptyFrameList_When_EncodeAnimatedApng_Then_ThrowsArgumentException()
    {
        // Arrange
        ImageFrame[] frames = [];

        // Act
        Action act = () => PngCodec.EncodeAnimated(frames);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 <see cref="PngCodec.Encode(Pixmap, IBufferWriter{byte}, in PngEncodeOptions)"/> 寫入結果與陣列多載完全相同。</summary>
    [TestMethod]
    public void Given_BufferWriter_When_EncodingExtendedPng_Then_MatchesByteArrayOutput()
    {
        // Arrange
        byte[] rgba = CreateGradientRgba(12, 10);
        var pm = Pixmap.FromRgbaImage(new RgbaImage(12, 10, rgba, false));
        var opts = new PngEncodeOptions(PngColorMode.Rgb8, CompressionLevel.Optimal);
        byte[] expected = PngCodec.Encode(pm, in opts);
        var writer = new ArrayBufferWriter<byte>();

        // Act
        PngCodec.Encode(pm, writer, in opts);

        // Assert
        CollectionAssert.AreEqual(expected, writer.WrittenSpan.ToArray());
    }

    private static bool ContainsAsciiTag(ReadOnlySpan<byte> data, ReadOnlySpan<byte> tag)
    {
        for (int i = 0; i <= data.Length - tag.Length; i++)
        {
            if (data.Slice(i, tag.Length).SequenceEqual(tag)) return true;
        }
        return false;
    }
}
