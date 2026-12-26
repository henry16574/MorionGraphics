using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證次世代編解碼器（AV1、HEVC、JXL、DNG）與 PSD/PSB 審查修復項目之回歸測試。
/// </summary>
[TestClass]
public sealed class AuditCodecsAndPsdRegressionTests
{
    /// <summary>驗證兩個執行緒同時解碼 AVIF 影像時不會因共享池雙重歸還而毀損像素或拋出例外。</summary>
    [TestMethod]
    public void Given_ValidAvifPayload_When_DecodedConcurrently_Then_ProducesIdenticalPixels()
    {
        // Arrange
        Av1CodecBootstrap.Register();
        byte[] rgba = new byte[64 * 64 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (byte)(i & 255);
            rgba[i + 1] = (byte)((i * 3) & 255);
            rgba[i + 2] = (byte)((i * 7) & 255);
            rgba[i + 3] = 255;
        }
        byte[] avif = AvifCodec.EncodeAvif(rgba, 64, 64, quality: 80);
        byte[][] results = new byte[4][];

        // Act
        Parallel.For(0, results.Length, idx =>
        {
            Assert.IsTrue(ImageCodec.TryDecode(avif, out RgbaImage? img, out string? err) && img is not null, err);
            results[idx] = img.RgbaPixels;
        });

        // Assert
        for (int i = 1; i < results.Length; i++)
            CollectionAssert.AreEqual(results[0], results[i]);
    }

    /// <summary>驗證 HEVC FrameBuffer 初始化時建立長度為 16 之 RefPicList0 與 RefPicList1 參考清單。</summary>
    [TestMethod]
    public void Given_HevcFrameBuffer_When_Created_Then_InitializesSixteenEntryRefPicLists()
    {
        // Arrange
        var sps = new HevcSps
        {
            Width = 16,
            Height = 16,
            ChromaFormatIdc = 1,
            BitDepthLuma = 8,
            BitDepthChroma = 8,
            Log2MinCbSize = 3,
            Log2CtbSize = 4,
            Log2MinTbSize = 2,
            Log2MaxTbSize = 4
        };
        using var fb = new HevcFrameBuffer(sps);

        // Act
        int len0 = fb.RefPicList0.Length;
        int len1 = fb.RefPicList1.Length;

        // Assert
        Assert.AreEqual(16, len0);
        Assert.AreEqual(16, len1);
    }

    /// <summary>驗證 JXL 解碼損毀之熵資料時安全失敗且不汙染執行緒池導致後續合法 JXL 解碼失敗。</summary>
    [TestMethod]
    public void Given_CorruptJxlFollowedByValidJxl_When_DecodedSequentially_Then_ValidJxlSucceeds()
    {
        // Arrange
        JxlCodecBootstrap.Register();
        byte[] rgba = new byte[16 * 16 * 4];
        Array.Fill(rgba, (byte)150);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        byte[] validJxl = NextGenImageCodec.EncodeJxl(rgba, 16, 16, wrapContainer: false, quality: 100);
        byte[] corruptJxl = (byte[])validJxl.Clone();
        corruptJxl[^1] ^= 0xFF;
        if (corruptJxl.Length > 20) corruptJxl[corruptJxl.Length / 2] ^= 0xFF;

        // Act
        _ = ImageCodec.TryDecode(corruptJxl, out _, out _);
        bool validOk = ImageCodec.TryDecode(validJxl, out RgbaImage? validImg, out string? err);

        // Assert
        Assert.IsTrue(validOk && validImg is { Width: 16, Height: 16 }, err);
    }

    /// <summary>驗證 default(PsdEncodeOptions) 預設仍寫入 ICC 色彩描述檔且與 PsdEncodeOptions.Default 一致。</summary>
    [TestMethod]
    public void Given_DefaultPsdEncodeOptions_When_Inspected_Then_MatchesExplicitDefault()
    {
        // Arrange
        PsdEncodeOptions zeroDefault = default;

        // Act
        PsdEncodeOptions explicitDefault = PsdEncodeOptions.Default;

        // Assert
        Assert.AreEqual(explicitDefault.WriteIccProfile, zeroDefault.WriteIccProfile);
        Assert.AreEqual(explicitDefault.Dpi, zeroDefault.Dpi);
        Assert.IsTrue(zeroDefault.WriteIccProfile);
    }

    /// <summary>驗證 Alpha8 影像經 PSD 編碼與解碼往返後完整保留透明度資訊。</summary>
    [TestMethod]
    public void Given_Alpha8Pixmap_When_RoundTrippedThroughPsd_Then_PreservesAlphaChannel()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        var src = Pixmap.Allocate(new PixmapInfo(4, 2, PixelFormat.Alpha8, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < src.Span.Length; i++) src.Span[i] = (byte)(i * 32);
        byte[] dst = new byte[4 * 2 * 4];

        // Act
        byte[] psd = PsdCodec.Encode(src);
        bool ok = PsdCodec.TryDecodePixmapInto(psd, dst, out PixmapInfo info, out _, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(4, info.Width);
        Assert.AreEqual(2, info.Height);
        Assert.AreEqual((byte)0, dst[3]);
        Assert.AreEqual((byte)96, dst[(3 * 4) + 3]);
    }

    /// <summary>驗證 16-bit Lab 中性灰（L=50%, a=0, b=0）解碼為近似中性灰而非偏色。</summary>
    [TestMethod]
    public void Given_SixteenBitNeutralGrayLabPsd_When_Decoded_Then_ProducesNeutralGrayRgb()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        using var ms = new MemoryStream();
        ms.Write("8BPS"u8);
        ms.Write([0, 1, 0, 0, 0, 0, 0, 0]);       // v1 + reserved
        ms.Write([0, 3]);                          // 3 channels
        ms.Write([0, 0, 0, 1, 0, 0, 0, 1]);       // 1x1
        ms.Write([0, 16, 0, 9]);                   // 16-bit, Lab
        ms.Write([0, 0, 0, 0]);                    // color mode data len
        ms.Write([0, 0, 0, 0]);                    // image resources len
        ms.Write([0, 0, 0, 0]);                    // layer & mask len
        ms.Write([0, 0]);                          // Raw compression
        Span<byte> px = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(px[..2], 32640); // L* = 50% (32640 / 65280)
        BinaryPrimitives.WriteUInt16BigEndian(px.Slice(2, 2), 32768); // a* = 0
        BinaryPrimitives.WriteUInt16BigEndian(px.Slice(4, 2), 32768); // b* = 0
        ms.Write(px);
        byte[] labPsd = ms.ToArray();

        // Act
        bool ok = PsdCodec.TryDecode(labPsd, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsTrue(ok && img is not null, err);
        Assert.IsTrue(Math.Abs(img.RgbaPixels[0] - img.RgbaPixels[1]) <= 3);
        Assert.IsTrue(Math.Abs(img.RgbaPixels[1] - img.RgbaPixels[2]) <= 3);
    }

    /// <summary>驗證 4 通道 Lab PSD 正確識別具備合併 Alpha 通道。</summary>
    [TestMethod]
    public void Given_FourChannelLabPsd_When_ProbedByHeaderInspector_Then_ReportsNonOpaqueAlpha()
    {
        // Arrange
        using var ms = new MemoryStream();
        ms.Write("8BPS"u8);
        ms.Write([0, 1, 0, 0, 0, 0, 0, 0]);
        ms.Write([0, 4]);                          // 4 channels (L, a, b, Alpha)
        ms.Write([0, 0, 0, 1, 0, 0, 0, 1]);
        ms.Write([0, 8, 0, 9]);                    // 8-bit, Lab
        ms.Write([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        byte[] lab4 = ms.ToArray();

        // Act
        bool ok = PsdHeaderProbe.TryReadImageHeader(lab4, out ImageHeaderInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(AlphaType.Unpremultiplied, info.AlphaType);
    }

    /// <summary>驗證惡意超長 RLE 列長度之 PSD 資料遭安全拒絕而非拋出溢位例外。</summary>
    [TestMethod]
    public void Given_OverflowedRleScanlineCount_When_PsdDecoded_Then_ReturnsFalseGracefully()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        using var ms = new MemoryStream();
        ms.Write("8BPS"u8);
        ms.Write([0, 1, 0, 0, 0, 0, 0, 0]);
        ms.Write([0, 3]);
        ms.Write([0, 0, 0, 1, 0, 0, 0, 1]);
        ms.Write([0, 8, 0, 3]); // 8-bit RGB
        ms.Write([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        ms.Write([0, 1]); // PackBits RLE
        ms.Write([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]); // 3 channels * 65535 bytes declared
        byte[] badPsd = ms.ToArray();

        // Act
        bool ok = PsdCodec.TryDecode(badPsd, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(err);
    }

    /// <summary>驗證多圖層 PSD 混合模式（Multiply / Screen / ColorDodge / ColorBurn）編碼與無預覽合成正常運作。</summary>
    [TestMethod]
    public void Given_MultiLayerBlendModePsdWithoutMergedImage_When_Decoded_Then_CompositesAllLayersCleanly()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        var bg = Pixmap.Allocate(new PixmapInfo(8, 8, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        var fg = Pixmap.Allocate(new PixmapInfo(8, 8, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 64; i++)
        {
            bg.Span[i * 4] = 200; bg.Span[(i * 4) + 1] = 200; bg.Span[(i * 4) + 2] = 200; bg.Span[(i * 4) + 3] = 255;
            fg.Span[i * 4] = 128; fg.Span[(i * 4) + 1] = 255; fg.Span[(i * 4) + 2] = 0; fg.Span[(i * 4) + 3] = 255;
        }
        byte[] full = PsdCodec.EncodeLayered(8, 8, [
            new PsdLayerInput("Base", bg),
            new PsdLayerInput("Dodge", fg, BlendMode: PsdBlendMode.ColorDodge),
            new PsdLayerInput("Burn", fg, BlendMode: PsdBlendMode.ColorBurn)
        ]);
        uint cmLen = BinaryPrimitives.ReadUInt32BigEndian(full.AsSpan(26, 4));
        int resPos = 30 + (int)cmLen;
        uint resLen = BinaryPrimitives.ReadUInt32BigEndian(full.AsSpan(resPos, 4));
        int lmPos = resPos + 4 + (int)resLen;
        uint lmLen = BinaryPrimitives.ReadUInt32BigEndian(full.AsSpan(lmPos, 4));
        byte[] noMerged = full[..(lmPos + 4 + (int)lmLen)];

        // Act
        bool ok = PsdCodec.TryDecode(noMerged, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsTrue(ok && img is { Width: 8, Height: 8 }, err);
    }

    /// <summary>驗證 DNG 4 通道 LinearRaw 影像解碼時不崩潰並輸出合法 RGB 像素。</summary>
    [TestMethod]
    public void Given_FourChannelLinearRawDng_When_DecodedViaTryDecodePixmapInto_Then_ReturnsValidRgba()
    {
        // Arrange
        DngCodecBootstrap.Register();
        byte[] rgba = new byte[8 * 8 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 180;
            rgba[i + 1] = 120;
            rgba[i + 2] = 60;
            rgba[i + 3] = 255;
        }
        byte[] dng = NextGenImageCodec.EncodeDng(rgba, 8, 8, bayerCfa: false, useDeflate: false);
        byte[] dst = new byte[8 * 8 * 4];

        // Act
        bool ok = NextGenImageCodec.TryDecodeDngPixmapInto(dng, dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(8, info.Width);
        Assert.AreEqual(8, info.Height);
    }
}
