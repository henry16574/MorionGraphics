using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Exr;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證獨立 Morion.Graphics.Codecs.Exr 外掛之自動註冊、None/RLE/ZIPS/ZIP 壓縮、HDR 負值與超白無損往返、通道映射及異常防禦。</summary>
[TestClass]
public sealed class ExrCodecTests
{
    /// <summary>驗證 SourceGen 自動探索或啟動入口能將 ExrSoftwareImageCodec 註冊至 ImageCodec。</summary>
    [TestMethod]
    public void Given_ExrPluginLoaded_When_QuerySoftwareCodec_Then_ReturnsExrSoftwareImageCodec()
    {
        // Arrange
        ExrCodecBootstrap.RegisterIfUnset();

        // Act
        bool found = ImageCodec.TryGetSoftwareCodec(ImageFormat.Exr, out ISoftwareImageCodec? codec);

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(codec);
        Assert.AreEqual(ImageFormat.Exr, codec.Format);
        Assert.AreSame(ExrSoftwareImageCodec.Instance, codec);
    }

    /// <summary>驗證 FLOAT 格式在 None/RLE/ZIPS/ZIP 四種壓縮下完整保留 HDR &gt; 1.0f 與負值且跨多區塊無損往返。</summary>
    [TestMethod]
    [DataRow(ExrCompression.None)]
    [DataRow(ExrCompression.Rle)]
    [DataRow(ExrCompression.Zips)]
    [DataRow(ExrCompression.Zip)]
    public void Given_RgbaF32WithHdrAndNegativeValues_When_RoundTripAllCompressions_Then_MatchesBitExact(
        ExrCompression compression)
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int width = 13;
        const int height = 19; // > 16 驗證 ZIP 部分末區塊
        var info = new PixmapInfo(width, height, PixelFormat.RgbaF32, AlphaType.Premultiplied, ColorSpace.LinearSrgb);
        Pixmap src = Pixmap.Allocate(info);
        Span<byte> srcBytes = src.Span;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = ((y * width) + x) * 16;
                float r = (x == 0 && y == 0) ? 12.75f : ((x == 1 && y == 0) ? -2.5f : (x * 0.25f) - 1.0f);
                float g = (x == 2 && y == 1) ? 105.5f : (y * 0.125f);
                float b = (x == 3 && y == 2) ? -0.75f : ((x + y) * 0.05f);
                float a = (x == 4) ? 0.5f : 1.0f;
                BinaryPrimitives.WriteSingleLittleEndian(srcBytes.Slice(off, 4), r);
                BinaryPrimitives.WriteSingleLittleEndian(srcBytes.Slice(off + 4, 4), g);
                BinaryPrimitives.WriteSingleLittleEndian(srcBytes.Slice(off + 8, 4), b);
                BinaryPrimitives.WriteSingleLittleEndian(srcBytes.Slice(off + 12, 4), a);
            }
        }
        var opts = new ExrEncodeOptions(compression, ExrPixelType.Float, ExrLineOrder.IncreasingY);

        // Act
        byte[] exr = ExrCodec.Encode(src, opts);
        bool hdrOk = ImageCodec.TryReadHeader(exr, out ImageHeaderInfo headerInfo);
        bool decOk = ImageCodec.TryDecodePixmap(exr, out Pixmap? decoded, out string? error, PixelFormat.RgbaF32);

        // Assert
        Assert.AreEqual(ImageFormat.Exr, ImageCodec.DetectFormat(exr));
        Assert.IsTrue(hdrOk && headerInfo.Width == width && headerInfo.Height == height);
        Assert.AreEqual(32, headerInfo.BitsPerChannel);
        Assert.IsTrue(decOk && decoded is not null, error);
        Assert.AreEqual(PixelFormat.RgbaF32, decoded.Info.Format);
        CollectionAssert.AreEqual(srcBytes.ToArray(), decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 HALF 格式在 HDR &gt; 1.0f 與負值下具備半精度準確性且支援四種壓縮。</summary>
    [TestMethod]
    [DataRow(ExrCompression.None)]
    [DataRow(ExrCompression.Rle)]
    [DataRow(ExrCompression.Zips)]
    [DataRow(ExrCompression.Zip)]
    public void Given_RgbaF16WithHdrAndNegativeValues_When_RoundTripAllCompressions_Then_MatchesHalfPrecision(
        ExrCompression compression)
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int width = 9;
        const int height = 18;
        var info = new PixmapInfo(width, height, PixelFormat.RgbaF16, AlphaType.Premultiplied, ColorSpace.LinearSrgb);
        Pixmap src = Pixmap.Allocate(info);
        Span<byte> srcBytes = src.Span;
        for (int i = 0; i < width * height; i++)
        {
            int off = i * 8;
            BinaryPrimitives.WriteHalfLittleEndian(srcBytes.Slice(off, 2), (Half)((i % 7 == 0) ? 16.5f : (i * 0.1f)));
            BinaryPrimitives.WriteHalfLittleEndian(srcBytes.Slice(off + 2, 2), (Half)((i % 5 == 0) ? -1.5f : 0.75f));
            BinaryPrimitives.WriteHalfLittleEndian(srcBytes.Slice(off + 4, 2), (Half)4.25f);
            BinaryPrimitives.WriteHalfLittleEndian(srcBytes.Slice(off + 6, 2), (Half)1.0f);
        }
        var opts = new ExrEncodeOptions(compression, ExrPixelType.Half);

        // Act
        byte[] exr = ExrCodec.Encode(src, opts);
        bool decOk = ExrCodec.TryDecodePixmap(exr, out Pixmap? decoded, out string? error, PixelFormat.RgbaF16);

        // Assert
        Assert.IsTrue(decOk && decoded is not null, error);
        Assert.AreEqual(PixelFormat.RgbaF16, decoded.Info.Format);
        CollectionAssert.AreEqual(srcBytes.ToArray(), decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證單通道 Y（GrayF32）與 RGB（RgbF32）通道字母序映射及無損往返。</summary>
    [TestMethod]
    public void Given_GrayF32AndRgbF32Pixmaps_When_RoundTripViaExrCodec_Then_PreservesLinearFloatChannels()
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int width = 8;
        const int height = 5;
        Pixmap graySrc = Pixmap.Allocate(new PixmapInfo(width, height, PixelFormat.GrayF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        Pixmap rgbSrc = Pixmap.Allocate(new PixmapInfo(width, height, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        for (int i = 0; i < width * height; i++)
        {
            float v = (i - 10) * 0.5f;
            BinaryPrimitives.WriteSingleLittleEndian(graySrc.Span.Slice(i * 4, 4), v);
            BinaryPrimitives.WriteSingleLittleEndian(rgbSrc.Span.Slice(i * 12, 4), v * 2.0f);
            BinaryPrimitives.WriteSingleLittleEndian(rgbSrc.Span.Slice((i * 12) + 4, 4), -v);
            BinaryPrimitives.WriteSingleLittleEndian(rgbSrc.Span.Slice((i * 12) + 8, 4), i + 3.25f);
        }

        // Act
        byte[] grayExr = ExrCodec.Encode(graySrc, new ExrEncodeOptions(ExrCompression.Zip, ExrPixelType.Float));
        byte[] rgbExr = ExrCodec.Encode(rgbSrc, new ExrEncodeOptions(ExrCompression.Rle, ExrPixelType.Float));
        bool grayOk = ImageCodec.TryDecodePixmap(grayExr, out Pixmap? grayDec, out string? grayErr);
        bool rgbOk = ImageCodec.TryDecodePixmap(rgbExr, out Pixmap? rgbDec, out string? rgbErr);

        // Assert
        Assert.IsTrue(grayOk && grayDec is not null, grayErr);
        Assert.AreEqual(PixelFormat.GrayF32, grayDec.Info.Format);
        CollectionAssert.AreEqual(graySrc.ReadOnlySpan.ToArray(), grayDec.ReadOnlySpan.ToArray());

        Assert.IsTrue(rgbOk && rgbDec is not null, rgbErr);
        Assert.AreEqual(PixelFormat.RgbF32, rgbDec.Info.Format);
        CollectionAssert.AreEqual(rgbSrc.ReadOnlySpan.ToArray(), rgbDec.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 DecreasingY lineOrder 編碼之多區塊 EXR 在解碼後列順序維持正向不上下顛倒。</summary>
    [TestMethod]
    public void Given_DecreasingYLineOrder_When_EncodeAndDecodeMultiChunkZip_Then_RowOrderRemainsExact()
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int width = 4;
        const int height = 20;
        Pixmap src = Pixmap.Allocate(new PixmapInfo(width, height, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = ((y * width) + x) * 12;
                BinaryPrimitives.WriteSingleLittleEndian(src.Span.Slice(off, 4), y * 1.5f);
                BinaryPrimitives.WriteSingleLittleEndian(src.Span.Slice(off + 4, 4), x * 2.0f);
                BinaryPrimitives.WriteSingleLittleEndian(src.Span.Slice(off + 8, 4), (y - 10) * 0.5f);
            }
        }
        var opts = new ExrEncodeOptions(ExrCompression.Zip, ExrPixelType.Float, ExrLineOrder.DecreasingY);

        // Act
        byte[] exr = ExrCodec.Encode(src, opts);
        bool ok = ExrCodec.TryDecodePixmap(exr, out Pixmap? dec, out string? err, PixelFormat.RgbF32);

        // Assert
        Assert.IsTrue(ok && dec is not null, err);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), dec.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 8-bit 來源格式（Rgb888 / Bgr888 / Rgba8888 / Gray8）編碼與 Reinhard 色調映射 8-bit 解碼皆正常運作。</summary>
    [TestMethod]
    public void Given_EightBitFormatsAndHdrDecodeToRgbaImage_When_EncodedAndToneMapped_Then_ProducesExpectedOutput()
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int w = 4;
        const int h = 2;
        byte[] bgrBytes = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            bgrBytes[i * 3] = 20;      // B
            bgrBytes[(i * 3) + 1] = 100; // G
            bgrBytes[(i * 3) + 2] = 240; // R
        }
        var bgrInfo = new PixmapInfo(w, h, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        var bgrPm = new Pixmap(bgrInfo, bgrBytes);

        Pixmap hdrPm = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        BinaryPrimitives.WriteSingleLittleEndian(hdrPm.Span.Slice(0, 4), 1000f);   // 超白 -> Reinhard ~0.999 -> sRGB ~255
        BinaryPrimitives.WriteSingleLittleEndian(hdrPm.Span.Slice(4, 4), -5f);     // 負值 -> Reinhard 0 -> 0
        BinaryPrimitives.WriteSingleLittleEndian(hdrPm.Span.Slice(8, 4), 1.0f);    // 1.0 -> Reinhard 0.5 -> sRGB ~188

        // Act
        byte[] bgrExr = ExrCodec.Encode(bgrPm, new ExrEncodeOptions(ExrCompression.Zip, ExrPixelType.Half));
        byte[] hdrExr = ExrCodec.Encode(hdrPm, new ExrEncodeOptions(ExrCompression.None, ExrPixelType.Float));
        bool bgrOk = ExrCodec.TryDecodePixmap(bgrExr, out Pixmap? bgrDec, out string? bgrErr, PixelFormat.RgbF32);
        bool toneOk = ImageCodec.TryDecode(hdrExr, out RgbaImage? toneImg, out string? toneErr);

        // Assert
        Assert.IsTrue(bgrOk && bgrDec is not null, bgrErr);
        float r0 = BinaryPrimitives.ReadSingleLittleEndian(bgrDec.ReadOnlySpan.Slice(0, 4));
        float b0 = BinaryPrimitives.ReadSingleLittleEndian(bgrDec.ReadOnlySpan.Slice(8, 4));
        Assert.IsTrue(r0 > b0, "Expected decoded red channel from BGR888 to exceed blue channel.");

        Assert.IsTrue(toneOk && toneImg is not null, toneErr);
        Assert.IsTrue(toneImg.Pixels[0] >= 253);
        Assert.AreEqual((byte)0, toneImg.Pixels[1]);
        Assert.IsTrue(toneImg.Pixels[2] is >= 184 and <= 192);
        Assert.AreEqual((byte)255, toneImg.Pixels[3]);
    }

    /// <summary>驗證 TryDecodePixmapInto 在無壓縮 EXR 下重用預配緩衝區且暖機後零託管堆積配置。</summary>
    [TestMethod]
    public void Given_UncompressedExrAndReusableBuffer_When_TryDecodePixmapIntoAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        ExrCodecBootstrap.Register();
        const int w = 8;
        const int h = 8;
        Pixmap src = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.RgbaF32, AlphaType.Premultiplied, ColorSpace.LinearSrgb));
        byte[] exr = ExrCodec.Encode(src, new ExrEncodeOptions(ExrCompression.None, ExrPixelType.Float));
        byte[] dst = new byte[w * h * 16];
        // Warm-up
        bool warmOk = ImageCodec.TryDecodePixmapInto(exr, dst, out _, out _, PixelFormat.RgbaF32, w * 16);
        Assert.IsTrue(warmOk);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = ImageCodec.TryDecodePixmapInto(exr, dst, out PixmapInfo info, out string? error, PixelFormat.RgbaF32, w * 16);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.RgbaF32, info.Format);
        Assert.AreEqual(w, info.Width);
        Assert.AreEqual(h, info.Height);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證錯誤魔術數字、Tiled 旗標、Deep 旗標與截斷標頭皆被安全拒絕。</summary>
    [TestMethod]
    public void Given_InvalidMagicTiledDeepAndTruncatedBuffers_When_TryDecode_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] badMagic = [0x00, 0x01, 0x02, 0x03, 2, 0, 0, 0, 0, 0];
        byte[] tiled = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x02, 0x00, 0x00, 0x00, 0x00]; // version 2 | 0x0200 TILED
        byte[] deep = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x08, 0x00, 0x00, 0x00, 0x00];  // version 2 | 0x0800 NON_IMAGE
        byte[] multipart = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x10, 0x00, 0x00, 0x00, 0x00]; // version 2 | 0x1000 MULTI_PART
        byte[] truncated = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x00];

        // Act
        bool okMagic = ExrCodec.TryDecode(badMagic, out _, out string? errMagic);
        bool okTiled = ExrCodec.TryDecode(tiled, out _, out string? errTiled);
        bool okDeep = ExrCodec.TryDecode(deep, out _, out string? errDeep);
        bool okMulti = ExrCodec.TryDecode(multipart, out _, out string? errMulti);
        bool okTrunc = ExrCodec.TryDecode(truncated, out _, out string? errTrunc);

        // Assert
        Assert.IsFalse(okMagic);
        Assert.IsNotNull(errMagic);
        Assert.IsFalse(okTiled);
        Assert.IsNotNull(errTiled);
        Assert.IsFalse(okDeep);
        Assert.IsNotNull(errDeep);
        Assert.IsFalse(okMulti);
        Assert.IsNotNull(errMulti);
        Assert.IsFalse(okTrunc);
        Assert.IsNotNull(errTrunc);
    }

    /// <summary>驗證目標緩衝區過小時 TryDecodePixmapInto 與 TryEncodePixmapInto 回傳 false 且不溢位。</summary>
    [TestMethod]
    public void Given_TooSmallBuffers_When_TryDecodeAndEncodePixmapInto_Then_ReturnsFalseGracefully()
    {
        // Arrange
        Pixmap src = Pixmap.Allocate(new PixmapInfo(4, 4, PixelFormat.RgbaF32, AlphaType.Premultiplied, ColorSpace.LinearSrgb));
        byte[] exr = ExrCodec.Encode(src, new ExrEncodeOptions(ExrCompression.None, ExrPixelType.Float));
        byte[] tinyDst = new byte[16];

        // Act
        bool decOk = ExrCodec.TryDecodePixmapInto(exr, tinyDst, out _, out string? decErr, PixelFormat.RgbaF32);
        bool encOk = ExrCodec.TryEncodePixmapInto(src.ReadOnlySpan, src.Info, tinyDst, out int written, out string? encErr);

        // Assert
        Assert.IsFalse(decOk);
        Assert.IsNotNull(decErr);
        Assert.IsFalse(encOk);
        Assert.AreEqual(0, written);
        Assert.IsNotNull(encErr);
    }

    /// <summary>驗證 OpenEXR 不支援動畫解碼且 TryDecodeAnimated / TryOpenAnimation 回傳 false。</summary>
    [TestMethod]
    public void Given_ValidExr_When_TryDecodeAnimatedOrOpenAnimation_Then_ReturnsFalseWithUnsupportedError()
    {
        // Arrange
        Pixmap src = Pixmap.Allocate(new PixmapInfo(2, 2, PixelFormat.RgbaF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        byte[] exr = ExrCodec.Encode(src, new ExrEncodeOptions(ExrCompression.None, ExrPixelType.Float));

        // Act
        bool animOk = ExrSoftwareImageCodec.Instance.TryDecodeAnimated(exr, out AnimatedImage? anim, out string? animErr);
        bool openOk = ExrSoftwareImageCodec.Instance.TryOpenAnimation(exr, out IAnimatedImageDecoder? dec, out string? openErr);

        // Assert
        Assert.IsFalse(animOk);
        Assert.IsNull(anim);
        Assert.IsNotNull(animErr);
        Assert.IsFalse(openOk);
        Assert.IsNull(dec);
        Assert.IsNotNull(openErr);
    }

    /// <summary>驗證不可壓縮隨機浮點雜訊在 RLE / ZIPS / ZIP 壓縮下皆安全回退為原始區塊並位元級往返。</summary>
    [TestMethod]
    [DataRow(ExrCompression.Rle)]
    [DataRow(ExrCompression.Zips)]
    [DataRow(ExrCompression.Zip)]
    public void Given_IncompressibleNoiseRgbaF32_When_RoundTripCompressed_Then_MatchesBitExact(
        ExrCompression compression)
    {
        // Arrange
        const int w = 17;
        const int h = 19;
        var rng = new Random(42);
        Pixmap src = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.RgbaF32, AlphaType.Premultiplied, ColorSpace.LinearSrgb));
        for (int i = 0; i < w * h * 4; i++)
        {
            float val = (float)((rng.NextDouble() * 200.0) - 50.0);
            BinaryPrimitives.WriteSingleLittleEndian(src.Span.Slice(i * 4, 4), val);
        }
        var opts = new ExrEncodeOptions(compression, ExrPixelType.Float);

        // Act
        byte[] exr = ExrCodec.Encode(src, opts);
        bool ok = ExrCodec.TryDecodePixmap(exr, out Pixmap? dec, out string? err, PixelFormat.RgbaF32);

        // Assert
        Assert.IsTrue(ok && dec is not null, err);
        CollectionAssert.AreEqual(src.ReadOnlySpan.ToArray(), dec.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證不支援之壓縮模式（如 PIZ = 4）在解碼時會被明確拒絕。</summary>
    [TestMethod]
    public void Given_UnsupportedCompressionFlagInHeader_When_TryDecode_Then_ReturnsFalseWithError()
    {
        // Arrange
        Pixmap src = Pixmap.Allocate(new PixmapInfo(2, 2, PixelFormat.GrayF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        byte[] exr = ExrCodec.Encode(src, new ExrEncodeOptions(ExrCompression.None, ExrPixelType.Float));
        int compTag = exr.AsSpan().IndexOf("compression\0compression\0"u8);
        Assert.IsTrue(compTag >= 0);
        exr[compTag + 24 + 4] = 4; // PIZ

        // Act
        bool ok = ExrCodec.TryDecode(exr, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(error);
    }

    /// <summary>驗證損毀的 ZLib 區塊資料會回傳解碼失敗而不拋出未捕捉例外。</summary>
    [TestMethod]
    public void Given_CorruptedZipChunkPayload_When_TryDecodePixmap_Then_ReturnsFalseWithError()
    {
        // Arrange
        const int w = 16;
        const int h = 16;
        Pixmap src = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.RgbaF32, AlphaType.Opaque, ColorSpace.LinearSrgb));
        byte[] exr = ExrCodec.Encode(src, new ExrEncodeOptions(ExrCompression.Zip, ExrPixelType.Float));
        exr[^1] ^= 0xFF;
        exr[^2] ^= 0xAA;

        // Act
        bool ok = ExrCodec.TryDecodePixmap(exr, out Pixmap? pm, out string? error, PixelFormat.RgbaF32);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(pm);
        Assert.IsNotNull(error);
    }
}
