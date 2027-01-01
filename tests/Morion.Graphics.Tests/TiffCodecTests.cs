using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Tiff;
using Morion.Graphics.Codecs.Tiff.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證純託管 TIFF 6.0 / BigTIFF 編解碼器、壓縮、預測器、多頁串流與零配置快路的單元測試。</summary>
[TestClass]
public sealed class TiffCodecTests
{
    /// <summary>驗證編譯期 SourceGen 自動探索已註冊 TIFF 編解碼外掛（無需手動呼叫 Register）。</summary>
    [TestMethod]
    public void Given_DefaultProcessStartup_When_QueryTiffSoftwareCodec_Then_IsAutoRegistered()
    {
        // Arrange
        ImageFormat format = ImageFormat.Tiff;

        // Act
        bool found = ImageCodec.TryGetSoftwareCodec(format, out ISoftwareImageCodec? codec);

        // Assert
        Assert.IsTrue(found);
        Assert.IsInstanceOfType<TiffSoftwareImageCodec>(codec);
        Assert.AreEqual(ImageFormat.Tiff, codec.Format);
    }

    /// <summary>驗證 DNG 檔案（含 0xC612 標籤）不會被誤判為 TIFF。</summary>
    [TestMethod]
    public void Given_DngAndTiffHeaders_When_DetectFormat_Then_DistinguishesWithoutCollision()
    {
        // Arrange
        var info = new PixmapInfo(2, 2, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] tiffBytes = TiffEncoder.Encode(new byte[12], in info, compression: TiffCompression.None);
        byte[] dngBytes = BuildMinimalDngStub();

        // Act
        ImageFormat tiffFmt = ImageCodec.DetectFormat(tiffBytes);
        ImageFormat dngFmt = ImageCodec.DetectFormat(dngBytes);

        // Assert
        Assert.AreEqual(ImageFormat.Tiff, tiffFmt);
        Assert.AreEqual(ImageFormat.Dng, dngFmt);
    }

    /// <summary>驗證 Unregister 與 Register 可正確移除並重新註冊 TIFF 外掛。</summary>
    [TestMethod]
    public void Given_TiffCodecBootstrap_When_UnregisterAndRegister_Then_UpdatesRegistry()
    {
        // Arrange
        bool removed = false;
        bool restored = false;

        // Act
        try
        {
            TiffCodecBootstrap.Unregister();
            removed = !ImageCodec.TryGetSoftwareCodec(ImageFormat.Tiff, out _);
            TiffCodecBootstrap.Register();
            restored = ImageCodec.TryGetSoftwareCodec(ImageFormat.Tiff, out _);
        }
        finally
        {
            TiffCodecBootstrap.RegisterIfUnset();
        }

        // Assert
        Assert.IsTrue(removed);
        Assert.IsTrue(restored);
    }

    /// <summary>驗證 8U/16U/32F Gray、RGB、RGBA 在 None/PackBits/Deflate 壓縮與預測器下的往返精度。</summary>
    [DataTestMethod]
    [DataRow(PixelFormat.Gray8, TiffCompression.None, TiffPredictor.None)]
    [DataRow(PixelFormat.Gray8, TiffCompression.PackBits, TiffPredictor.None)]
    [DataRow(PixelFormat.Gray8, TiffCompression.Deflate, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.Rgb888, TiffCompression.None, TiffPredictor.None)]
    [DataRow(PixelFormat.Rgb888, TiffCompression.PackBits, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.Rgb888, TiffCompression.Deflate, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.Rgba8888, TiffCompression.Deflate, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.Gray16, TiffCompression.Deflate, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.Rgb161616, TiffCompression.PackBits, TiffPredictor.None)]
    [DataRow(PixelFormat.Rgba16161616, TiffCompression.Deflate, TiffPredictor.Horizontal)]
    [DataRow(PixelFormat.GrayF32, TiffCompression.Deflate, TiffPredictor.FloatingPoint)]
    [DataRow(PixelFormat.RgbF32, TiffCompression.Deflate, TiffPredictor.FloatingPoint)]
    [DataRow(PixelFormat.RgbaF32, TiffCompression.None, TiffPredictor.None)]
    [DataRow(PixelFormat.RgbaF32, TiffCompression.Deflate, TiffPredictor.FloatingPoint)]
    public void Given_PixelBuffer_When_EncodeAndDecodeTiff_Then_MatchesBitExact(
        PixelFormat format,
        TiffCompression compression,
        TiffPredictor predictor)
    {
        // Arrange
        const int w = 7;
        const int h = 5;
        bool isFloat = format is PixelFormat.GrayF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF32;
        bool hasAlpha = format is PixelFormat.Rgba8888 or PixelFormat.Rgba16161616 or PixelFormat.RgbaF32;
        var info = new PixmapInfo(
            w,
            h,
            format,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb);
        byte[] src = CreatePatternPixels(w, h, format);

        // Act
        byte[] encoded = TiffEncoder.Encode(src, in info, 0, compression, predictor);
        bool ok = ImageCodec.TryDecodePixmap(encoded, out Pixmap? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(format, decoded.Info.Format);
        CollectionAssert.AreEqual(src, decoded.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 Bgr888 與 Bgr161616 編碼時會正確交換為 RGB 儲存並保留色彩。</summary>
    [DataTestMethod]
    [DataRow(PixelFormat.Bgr888, PixelFormat.Rgb888)]
    [DataRow(PixelFormat.Bgr161616, PixelFormat.Rgb161616)]
    public void Given_BgrPixels_When_EncodeTiff_Then_DecodesAsMatchingRgb(PixelFormat srcFmt, PixelFormat expectedFmt)
    {
        // Arrange
        const int w = 4;
        const int h = 2;
        var srcInfo = new PixmapInfo(w, h, srcFmt, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] src = srcFmt == PixelFormat.Bgr888
            ? [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]
            : CreateBgr16TestPixels(w * h);
        byte[] expectedRgb = new byte[src.Length];
        int bpcBytes = srcFmt == PixelFormat.Bgr888 ? 1 : 2;
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 3 * bpcBytes;
            Array.Copy(src, o + (2 * bpcBytes), expectedRgb, o, bpcBytes);
            Array.Copy(src, o + bpcBytes, expectedRgb, o + bpcBytes, bpcBytes);
            Array.Copy(src, o, expectedRgb, o + (2 * bpcBytes), bpcBytes);
        }

        // Act
        byte[] encoded = TiffEncoder.Encode(src, in srcInfo, 0, TiffCompression.Deflate, TiffPredictor.Horizontal);
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmap(encoded, null, out Pixmap? pm, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(pm);
        Assert.AreEqual(expectedFmt, pm.Info.Format);
        CollectionAssert.AreEqual(expectedRgb, pm.ReadOnlySpan.ToArray());
    }

    /// <summary>驗證 TIFF 6.0 MSB-first LZW（含 early-change-1 之 9/10/11-bit 寬度切換）正確解碼。</summary>
    [TestMethod]
    public void Given_LzwCompressedTiffWithBitWidthTransitions_When_Decode_Then_MatchesOriginalBytes()
    {
        // Arrange
        const int w = 48;
        const int h = 24;
        byte[] rgb = new byte[w * h * 3];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)((i * 13 + (i / 17)) & 0xFF);
        byte[] lzwPayload = ReferenceEncodeTiffLzw(rgb);
        byte[] tiff = BuildSingleStripTiff(
            w, h, spp: 3, bps: 8, photometric: 2, compression: 5, predictor: 1,
            sampleFormat: 1, bigEndian: false, bigTiff: false, payload: lzwPayload);
        byte[] dst = new byte[rgb.Length];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.Rgb888, info.Format);
        CollectionAssert.AreEqual(rgb, dst);
    }

    /// <summary>驗證 Big-Endian（MM）與 BigTIFF（LE/BE, v43）及 Predictor 2/3 位元精確解碼。</summary>
    [DataTestMethod]
    [DataRow(true, false, 16, 1, 2)]
    [DataRow(false, true, 16, 1, 2)]
    [DataRow(true, true, 32, 3, 3)]
    public void Given_BigEndianOrBigTiff_When_Decode_Then_SwapsEndiannessAndUndoesPredictor(
        bool bigEndian,
        bool bigTiff,
        int bps,
        int sampleFormat,
        int predictor)
    {
        // Arrange
        const int w = 6;
        const int h = 4;
        const int spp = 3;
        int bytesPerSample = bps / 8;
        byte[] expectedLe = new byte[w * h * spp * bytesPerSample];
        byte[] fileOrder = new byte[expectedLe.Length];
        for (int i = 0; i < w * h * spp; i++)
        {
            int o = i * bytesPerSample;
            if (sampleFormat == 3)
            {
                float v = (i * 0.25f) + 0.5f;
                BinaryPrimitives.WriteSingleLittleEndian(expectedLe.AsSpan(o, 4), v);
                if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(fileOrder.AsSpan(o, 4), v);
                else BinaryPrimitives.WriteSingleLittleEndian(fileOrder.AsSpan(o, 4), v);
            }
            else
            {
                ushort v = (ushort)((i * 1373 + 511) & 0xFFFF);
                BinaryPrimitives.WriteUInt16LittleEndian(expectedLe.AsSpan(o, 2), v);
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(fileOrder.AsSpan(o, 2), v);
                else BinaryPrimitives.WriteUInt16LittleEndian(fileOrder.AsSpan(o, 2), v);
            }
        }
        TiffLzwAndPredictors.ApplyPredictorRows(fileOrder, h, w * spp * bytesPerSample, w * spp, spp, bps, predictor, bigEndian);
        byte[] compressed = TiffLzwAndPredictors.CompressDeflate(fileOrder);
        byte[] tiff = BuildSingleStripTiff(
            w, h, spp, bps, photometric: 2, compression: 8, predictor, sampleFormat, bigEndian, bigTiff, compressed);
        byte[] dst = new byte[expectedLe.Length];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, null, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(sampleFormat == 3 ? PixelFormat.RgbF32 : PixelFormat.Rgb161616, info.Format);
        CollectionAssert.AreEqual(expectedLe, dst);
    }

    /// <summary>驗證分塊（Tile）與邊界補齊裁切之 TIFF 解碼正確性。</summary>
    [TestMethod]
    public void Given_TiledTiffWithEdgePadding_When_Decode_Then_MatchesUnpaddedPixels()
    {
        // Arrange
        const int w = 5;
        const int h = 3;
        const int tw = 4;
        const int tl = 2;
        byte[] expected = CreatePatternPixels(w, h, PixelFormat.Rgb888);
        byte[] tiff = BuildTiledRgb8Tiff(w, h, tw, tl, expected, planarConfig: 1);
        byte[] dst = new byte[expected.Length];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>驗證 PlanarConfiguration=2（分離色彩平面）之 Strip TIFF 解碼正確性。</summary>
    [TestMethod]
    public void Given_PlanarRgb8Tiff_When_Decode_Then_InterleavesChannelsProperly()
    {
        // Arrange
        const int w = 4;
        const int h = 3;
        byte[] expected = CreatePatternPixels(w, h, PixelFormat.Rgb888);
        byte[] tiff = BuildPlanarRgb8StripTiff(w, h, expected);
        byte[] dst = new byte[expected.Length];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.Rgb888, info.Format);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>驗證 MinIsWhite（含 1-bit）、Palette 調色盤、CMYK 與 ExtraSamples Alpha 正確解碼。</summary>
    [TestMethod]
    public void Given_SpecialPhotometricTiffs_When_Decode_Then_ProducesExpectedRgbAndAlpha()
    {
        // Arrange
        byte[] palettePayload = [0, 1, 2, 1];
        // Map indices: 0->R, 1->G, 2->B, 3->Black
        ushort[] colorMap =
        [
            65535, 0, 0, 0,
            0, 65535, 0, 0,
            0, 0, 65535, 0
        ];
        byte[] paletteTiff = BuildPaletteTiff(2, 2, bps: 8, palettePayload, ExpandColorMap8To256(colorMap));
        byte[] expectedPalette = [255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 255, 0];
        byte[] dst = new byte[expectedPalette.Length];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(paletteTiff, dst, PixelFormat.Rgb888, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.Rgb888, info.Format);
        CollectionAssert.AreEqual(expectedPalette, dst);
    }

    /// <summary>驗證 1-bit MinIsWhite 與 8-bit CMYK 解碼結果。</summary>
    [TestMethod]
    public void Given_MinIsWhite1BitAndCmyk8Tiffs_When_Decode_Then_ConvertsProperly()
    {
        // Arrange
        byte[] bwTiff = BuildSingleStripTiff(4, 1, 1, 1, photometric: 0, compression: 1, predictor: 1, sampleFormat: 1, false, false, [0b1010_0000]);
        byte[] bwDst = new byte[4];
        byte[] cmykPayload = [0, 255, 255, 0]; // Pure Cyan-0, M=1, Y=1, K=0 => Red
        byte[] cmykTiff = BuildSingleStripTiff(1, 1, 4, 8, photometric: 5, compression: 1, predictor: 1, sampleFormat: 1, false, false, cmykPayload);
        byte[] cmykDst = new byte[3];

        // Act
        bool bwOk = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(bwTiff, bwDst, PixelFormat.Gray8, 0, out _, out string? bwErr);
        bool cmykOk = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(cmykTiff, cmykDst, PixelFormat.Rgb888, 0, out _, out string? cmykErr);

        // Assert
        Assert.IsTrue(bwOk && cmykOk, $"{bwErr} {cmykErr}");
        CollectionAssert.AreEqual(new byte[] { 0, 255, 0, 255 }, bwDst);
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0 }, cmykDst);
    }

    /// <summary>驗證多頁 TIFF 編解碼往返與 ImageCodec.TryOpenMultiPage 邊界條件。</summary>
    [TestMethod]
    public void Given_MultiPageTiff_When_OpenViaImageCodec_Then_DecodesAllPagesAndRejectsOutOfRange()
    {
        // Arrange
        byte[] p0Bytes = CreatePatternPixels(4, 3, PixelFormat.Rgb888);
        byte[] p1Bytes = CreatePatternPixels(2, 5, PixelFormat.Gray16);
        var p0 = new Pixmap(new PixmapInfo(4, 3, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb), p0Bytes);
        var p1 = new Pixmap(new PixmapInfo(2, 5, PixelFormat.Gray16, AlphaType.Opaque, ColorSpace.Srgb), p1Bytes);
        byte[] encoded = TiffEncoder.EncodeMultiPage([p0, p1], TiffCompression.Deflate, TiffPredictor.Horizontal);
        byte[] dst0 = new byte[p0Bytes.Length];
        byte[] dst1 = new byte[p1Bytes.Length];

        // Act
        bool opened = ImageCodec.TryOpenMultiPage(encoded, out IMultiPageImageDecoder? decoder, out string? openErr);
        int count = 0;
        bool info0Ok = false, info1Ok = false, dec0Ok = false, dec1Ok = false, oobOk = true;
        ImageHeaderInfo hdr0 = default, hdr1 = default;
        if (opened && decoder is not null)
        {
            using (decoder)
            {
                count = decoder.PageCount;
                info0Ok = decoder.TryGetPageInfo(0, out hdr0);
                info1Ok = decoder.TryGetPageInfo(1, out hdr1);
                dec0Ok = decoder.TryDecodePagePixmapInto(0, dst0, out _, out _, PixelFormat.Rgb888);
                dec1Ok = decoder.TryDecodePagePixmapInto(1, dst1, out _, out _, PixelFormat.Gray16);
                oobOk = decoder.TryDecodePagePixmapInto(2, dst0, out _, out _);
            }
        }

        // Assert
        Assert.IsTrue(opened, openErr);
        Assert.AreEqual(2, count);
        Assert.IsTrue(info0Ok && info1Ok && dec0Ok && dec1Ok);
        Assert.IsFalse(oobOk);
        Assert.AreEqual(4, hdr0.Width);
        Assert.AreEqual(2, hdr1.Width);
        Assert.AreEqual(PixelFormat.Gray16, hdr1.RecommendedFormat);
        CollectionAssert.AreEqual(p0Bytes, dst0);
        CollectionAssert.AreEqual(p1Bytes, dst1);
    }

    /// <summary>驗證 TryDecodePixmapInto 在穩態下（Uncompressed / PackBits / LZW）為零堆積配置。</summary>
    [DataTestMethod]
    [DataRow(TiffCompression.None)]
    [DataRow(TiffCompression.PackBits)]
    public void Given_ValidTiff_When_TryDecodePixmapIntoSteadyState_Then_AllocatesZeroBytes(TiffCompression compression)
    {
        // Arrange
        var info = new PixmapInfo(8, 8, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] src = CreatePatternPixels(8, 8, PixelFormat.Rgb888);
        byte[] tiff = TiffEncoder.Encode(src, in info, 0, compression, TiffPredictor.None);
        byte[] dst = new byte[src.Length];
        _ = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out _, out _);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out _, out string? error);
        long after = GC.GetAllocatedBytesForCurrentThread();

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(0L, after - before);
    }

    /// <summary>驗證 TryEncodePixmapInto 在緩衝區足夠時成功，於緩衝區不足時回傳 false。</summary>
    [TestMethod]
    public void Given_DestinationBuffers_When_TryEncodePixmapInto_Then_ValidatesCapacity()
    {
        // Arrange
        var info = new PixmapInfo(4, 4, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        byte[] src = CreatePatternPixels(4, 4, PixelFormat.Rgba8888);
        byte[] small = new byte[16];
        byte[] large = new byte[4096];

        // Act
        bool failOk = TiffEncoder.TryEncodePixmapInto(src, in info, small, out int failBytes, out string? failErr);
        bool passOk = TiffEncoder.TryEncodePixmapInto(src, in info, large, out int passBytes, out string? passErr);

        // Assert
        Assert.IsFalse(failOk);
        Assert.AreEqual(0, failBytes);
        Assert.IsNotNull(failErr);
        Assert.IsTrue(passOk, passErr);
        Assert.IsTrue(passBytes > 0);
    }

    /// <summary>驗證 TIFF 外掛不支援動畫 API 時 cleanly 回傳 false。</summary>
    [TestMethod]
    public void Given_TiffBytes_When_CallAnimatedApis_Then_ReturnsFalse()
    {
        // Arrange
        var info = new PixmapInfo(2, 2, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] tiff = TiffEncoder.Encode(new byte[12], in info, compression: TiffCompression.None);

        // Act
        bool animOk = TiffSoftwareImageCodec.Instance.TryDecodeAnimated(tiff, out AnimatedImage? anim, out string? animErr);
        bool openOk = TiffSoftwareImageCodec.Instance.TryOpenAnimation(tiff, out IAnimatedImageDecoder? dec, out string? openErr);

        // Assert
        Assert.IsFalse(animOk);
        Assert.IsNull(anim);
        Assert.IsNotNull(animErr);
        Assert.IsFalse(openOk);
        Assert.IsNull(dec);
        Assert.IsNotNull(openErr);
    }

    /// <summary>驗證截斷標頭、循環 IFD 鏈與損毀 LZW 串流皆安全失敗。</summary>
    [TestMethod]
    public void Given_CorruptTruncatedAndCyclicTiffs_When_Decode_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        byte[] truncated = [(byte)'I', (byte)'I', 42, 0, 8, 0];
        byte[] cyclic = BuildSingleStripTiff(1, 1, 1, 8, 1, 1, 1, 1, false, false, [42]);
        // Point next-IFD pointer back to IFD0 offset (8)
        int nextIfdPtrPos = 8 + 2 + (10 * 12);
        BinaryPrimitives.WriteUInt32LittleEndian(cyclic.AsSpan(nextIfdPtrPos, 4), 8);
        byte[] badLzw = BuildSingleStripTiff(4, 4, 1, 8, 1, 5, 1, 1, false, false, [0xFF, 0xFF, 0xFF]);

        // Act
        bool truncOk = TiffSoftwareImageCodec.Instance.TryDecodePixmap(truncated, null, out _, out string? truncErr);
        bool cycleOk = TiffSoftwareImageCodec.Instance.TryOpenMultiPage(cyclic, out _, out string? cycleErr);
        bool lzwOk = TiffSoftwareImageCodec.Instance.TryDecodePixmap(badLzw, null, out _, out string? lzwErr);

        // Assert
        Assert.IsFalse(truncOk);
        Assert.IsNotNull(truncErr);
        Assert.IsFalse(cycleOk);
        Assert.IsNotNull(cycleErr);
        Assert.IsFalse(lzwOk);
        Assert.IsNotNull(lzwErr);
    }

    private static byte[] CreatePatternPixels(int w, int h, PixelFormat format)
    {
        var info = new PixmapInfo(w, h, format);
        byte[] buf = new byte[w * h * info.BytesPerPixel];
        bool isFloat = format is PixelFormat.GrayF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF32;
        bool is16 = format is PixelFormat.Gray16 or PixelFormat.Rgb161616 or PixelFormat.Rgba16161616;
        int channels = format switch
        {
            PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.GrayF32 => 1,
            PixelFormat.Rgb888 or PixelFormat.Rgb161616 or PixelFormat.RgbF32 => 3,
            _ => 4
        };

        for (int i = 0; i < w * h; i++)
        {
            for (int c = 0; c < channels; c++)
            {
                int idx = (i * channels) + c;
                if (isFloat)
                {
                    float v = c == 3 ? 0.75f : ((i * 0.35f) + (c * 1.25f) + 0.1f);
                    BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(idx * 4, 4), v);
                }
                else if (is16)
                {
                    ushort v = (ushort)((idx * 2573 + 17) & 0xFFFF);
                    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(idx * 2, 2), v);
                }
                else
                {
                    buf[idx] = (byte)((idx * 37 + 19) & 0xFF);
                }
            }
        }
        return buf;
    }

    private static byte[] CreateBgr16TestPixels(int pixelCount)
    {
        byte[] buf = new byte[pixelCount * 6];
        for (int i = 0; i < pixelCount; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i * 6, 2), (ushort)(1000 + i * 100));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i * 6 + 2, 2), (ushort)(20000 + i * 100));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i * 6 + 4, 2), (ushort)(50000 + i * 100));
        }
        return buf;
    }

    private static byte[] BuildMinimalDngStub()
    {
        // Minimal valid classic LE TIFF with DNGVersion tag (0xC612)
        byte[] buf = new byte[8 + 2 + 12 + 4];
        buf[0] = (byte)'I';
        buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), 0xC612);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), 1); // BYTE
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(14, 4), 4);
        buf[18] = 1; buf[19] = 4; buf[20] = 0; buf[21] = 0;
        return buf;
    }

    private static byte[] BuildSingleStripTiff(
        int width, int height, int spp, int bps, int photometric, int compression, int predictor,
        int sampleFormat, bool bigEndian, bool bigTiff, byte[] payload)
    {
        int headerSize = bigTiff ? 16 : 8;
        int entrySize = bigTiff ? 20 : 12;
        int countSize = bigTiff ? 8 : 2;
        int nextPtrSize = bigTiff ? 8 : 4;
        const int entryCount = 10;
        int ifdSize = countSize + (entryCount * entrySize) + nextPtrSize;
        int extraOff = headerSize + ifdSize;
        int extraSize = (spp > 2 && !bigTiff) ? (spp * 2) : 0;
        int stripOff = extraOff + extraSize;
        byte[] buf = new byte[stripOff + payload.Length];

        buf[0] = (byte)(bigEndian ? 'M' : 'I');
        buf[1] = buf[0];
        WriteU16(buf, 2, (ushort)(bigTiff ? 43 : 42), bigEndian);
        if (bigTiff)
        {
            WriteU16(buf, 4, 8, bigEndian);
            WriteU16(buf, 6, 0, bigEndian);
            WriteU64(buf, 8, (ulong)headerSize, bigEndian);
        }
        else
        {
            WriteU32(buf, 4, (uint)headerSize, bigEndian);
        }

        int pos = headerSize;
        if (bigTiff) WriteU64(buf, pos, entryCount, bigEndian);
        else WriteU16(buf, pos, entryCount, bigEndian);
        pos += countSize;

        WriteEntry(buf, ref pos, 256, 4, 1, (ulong)width, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 257, 4, 1, (ulong)height, bigEndian, bigTiff);
        if (spp > 2 && !bigTiff)
        {
            WriteEntry(buf, ref pos, 258, 3, (ulong)spp, (ulong)extraOff, bigEndian, bigTiff);
            for (int s = 0; s < spp; s++)
                WriteU16(buf, extraOff + (s * 2), (ushort)bps, bigEndian);
        }
        else
        {
            WriteInlineShorts(buf, ref pos, 258, spp, (ushort)bps, bigEndian, bigTiff);
        }
        WriteInlineShorts(buf, ref pos, 259, 1, (ushort)compression, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 262, 1, (ushort)photometric, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 273, (ushort)(bigTiff ? 16 : 4), 1, (ulong)stripOff, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 277, 1, (ushort)spp, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 278, 4, 1, (ulong)height, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 279, (ushort)(bigTiff ? 16 : 4), 1, (ulong)payload.Length, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 317, 1, (ushort)predictor, bigEndian, bigTiff);

        // Patch sampleFormat as tag 339 by replacing? No, wait: keep tag 339 right after!
        // Oops: let's patch cleanly with helper below if sampleFormat != 1.
        if (sampleFormat != 1)
        {
            return BuildSingleStripTiffWithSampleFormat(width, height, spp, bps, photometric, compression, predictor, sampleFormat, bigEndian, bigTiff, payload);
        }

        payload.CopyTo(buf, stripOff);
        return buf;
    }

    private static byte[] BuildSingleStripTiffWithSampleFormat(
        int width, int height, int spp, int bps, int photometric, int compression, int predictor,
        int sampleFormat, bool bigEndian, bool bigTiff, byte[] payload)
    {
        int headerSize = bigTiff ? 16 : 8;
        int entrySize = bigTiff ? 20 : 12;
        int countSize = bigTiff ? 8 : 2;
        int nextPtrSize = bigTiff ? 8 : 4;
        const int entryCount = 11;
        int ifdSize = countSize + (entryCount * entrySize) + nextPtrSize;
        int extraOff = headerSize + ifdSize;
        int bpsSize = (spp > 2 && !bigTiff) ? (spp * 2) : 0;
        int sfOff = extraOff + bpsSize;
        int sfSize = (spp > 2 && !bigTiff) ? (spp * 2) : 0;
        int stripOff = sfOff + sfSize;
        byte[] buf = new byte[stripOff + payload.Length];

        buf[0] = (byte)(bigEndian ? 'M' : 'I');
        buf[1] = buf[0];
        WriteU16(buf, 2, (ushort)(bigTiff ? 43 : 42), bigEndian);
        if (bigTiff)
        {
            WriteU16(buf, 4, 8, bigEndian);
            WriteU16(buf, 6, 0, bigEndian);
            WriteU64(buf, 8, (ulong)headerSize, bigEndian);
        }
        else
        {
            WriteU32(buf, 4, (uint)headerSize, bigEndian);
        }

        int pos = headerSize;
        if (bigTiff) WriteU64(buf, pos, entryCount, bigEndian);
        else WriteU16(buf, pos, entryCount, bigEndian);
        pos += countSize;

        WriteEntry(buf, ref pos, 256, 4, 1, (ulong)width, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 257, 4, 1, (ulong)height, bigEndian, bigTiff);
        if (spp > 2 && !bigTiff)
        {
            WriteEntry(buf, ref pos, 258, 3, (ulong)spp, (ulong)extraOff, bigEndian, bigTiff);
            for (int s = 0; s < spp; s++) WriteU16(buf, extraOff + (s * 2), (ushort)bps, bigEndian);
        }
        else WriteInlineShorts(buf, ref pos, 258, spp, (ushort)bps, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 259, 1, (ushort)compression, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 262, 1, (ushort)photometric, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 273, (ushort)(bigTiff ? 16 : 4), 1, (ulong)stripOff, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 277, 1, (ushort)spp, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 278, 4, 1, (ulong)height, bigEndian, bigTiff);
        WriteEntry(buf, ref pos, 279, (ushort)(bigTiff ? 16 : 4), 1, (ulong)payload.Length, bigEndian, bigTiff);
        WriteInlineShorts(buf, ref pos, 317, 1, (ushort)predictor, bigEndian, bigTiff);
        if (spp > 2 && !bigTiff)
        {
            WriteEntry(buf, ref pos, 339, 3, (ulong)spp, (ulong)sfOff, bigEndian, bigTiff);
            for (int s = 0; s < spp; s++) WriteU16(buf, sfOff + (s * 2), (ushort)sampleFormat, bigEndian);
        }
        else WriteInlineShorts(buf, ref pos, 339, spp, (ushort)sampleFormat, bigEndian, bigTiff);

        payload.CopyTo(buf, stripOff);
        return buf;
    }

    private static byte[] BuildTiledRgb8Tiff(int w, int h, int tw, int tl, byte[] rgb, int planarConfig)
    {
        int tilesX = (w + tw - 1) / tw;
        int tilesY = (h + tl - 1) / tl;
        int tileCount = tilesX * tilesY;
        int tileBytes = tw * tl * 3;
        const int entries = 11;
        int ifdSize = 2 + (entries * 12) + 4;
        int bpsOff = 8 + ifdSize;
        int tileOffsetsOff = bpsOff + 6;
        int tileCountsOff = tileOffsetsOff + (tileCount * 4);
        int dataStart = tileCountsOff + (tileCount * 4);

        byte[] all = new byte[dataStart + (tileCount * tileBytes)];
        all[0] = (byte)'I'; all[1] = (byte)'I';
        WriteU16(all, 2, 42, false); WriteU32(all, 4, 8, false);
        int pos = 10;
        WriteU16(all, 8, entries, false);
        WriteEntry(all, ref pos, 256, 4, 1, (ulong)w, false, false);
        WriteEntry(all, ref pos, 257, 4, 1, (ulong)h, false, false);
        WriteEntry(all, ref pos, 258, 3, 3, (ulong)bpsOff, false, false);
        WriteInlineShorts(all, ref pos, 259, 1, 1, false, false);
        WriteInlineShorts(all, ref pos, 262, 1, 2, false, false);
        WriteInlineShorts(all, ref pos, 277, 1, 3, false, false);
        WriteInlineShorts(all, ref pos, 284, 1, (ushort)planarConfig, false, false);
        WriteEntry(all, ref pos, 322, 4, 1, (ulong)tw, false, false);
        WriteEntry(all, ref pos, 323, 4, 1, (ulong)tl, false, false);
        WriteEntry(all, ref pos, 324, 4, (ulong)tileCount, (ulong)tileOffsetsOff, false, false);
        WriteEntry(all, ref pos, 325, 4, (ulong)tileCount, (ulong)tileCountsOff, false, false);

        for (int s = 0; s < 3; s++) WriteU16(all, bpsOff + (s * 2), 8, false);
        int idx = 0;
        for (int ty = 0; ty < tilesY; ty++)
        {
            for (int tx = 0; tx < tilesX; tx++, idx++)
            {
                int off = dataStart + (idx * tileBytes);
                WriteU32(all, tileOffsetsOff + (idx * 4), (uint)off, false);
                WriteU32(all, tileCountsOff + (idx * 4), (uint)tileBytes, false);
                for (int r = 0; r < tl; r++)
                {
                    int sy = (ty * tl) + r;
                    if (sy >= h) break;
                    for (int c = 0; c < tw; c++)
                    {
                        int sx = (tx * tw) + c;
                        if (sx >= w) break;
                        int so = ((sy * w) + sx) * 3;
                        int doff = off + (((r * tw) + c) * 3);
                        all[doff] = rgb[so]; all[doff + 1] = rgb[so + 1]; all[doff + 2] = rgb[so + 2];
                    }
                }
            }
        }
        return all;
    }

    private static byte[] BuildPlanarRgb8StripTiff(int w, int h, byte[] rgb)
    {
        int planeLen = w * h;
        const int entries = 10;
        int bpsOff = 8 + 2 + (entries * 12) + 4;
        int stripOffs = bpsOff + 6;
        int stripCnts = stripOffs + 12;
        int dataStart = stripCnts + 12;
        byte[] all = new byte[dataStart + (planeLen * 3)];
        all[0] = (byte)'I'; all[1] = (byte)'I';
        WriteU16(all, 2, 42, false); WriteU32(all, 4, 8, false);
        WriteU16(all, 8, entries, false);
        int pos = 10;
        WriteEntry(all, ref pos, 256, 4, 1, (ulong)w, false, false);
        WriteEntry(all, ref pos, 257, 4, 1, (ulong)h, false, false);
        WriteEntry(all, ref pos, 258, 3, 3, (ulong)bpsOff, false, false);
        WriteInlineShorts(all, ref pos, 259, 1, 1, false, false);
        WriteInlineShorts(all, ref pos, 262, 1, 2, false, false);
        WriteEntry(all, ref pos, 273, 4, 3, (ulong)stripOffs, false, false);
        WriteInlineShorts(all, ref pos, 277, 1, 3, false, false);
        WriteEntry(all, ref pos, 278, 4, 1, (ulong)h, false, false);
        WriteEntry(all, ref pos, 279, 4, 3, (ulong)stripCnts, false, false);
        WriteInlineShorts(all, ref pos, 284, 1, 2, false, false);

        for (int c = 0; c < 3; c++)
        {
            WriteU16(all, bpsOff + (c * 2), 8, false);
            int pOff = dataStart + (c * planeLen);
            WriteU32(all, stripOffs + (c * 4), (uint)pOff, false);
            WriteU32(all, stripCnts + (c * 4), (uint)planeLen, false);
            for (int i = 0; i < planeLen; i++)
                all[pOff + i] = rgb[(i * 3) + c];
        }
        return all;
    }

    private static ushort[] ExpandColorMap8To256(ushort[] first4)
    {
        ushort[] full = new ushort[256 * 3];
        for (int c = 0; c < 3; c++)
            for (int i = 0; i < 4; i++)
                full[(c * 256) + i] = first4[(c * 4) + i];
        return full;
    }

    private static byte[] BuildPaletteTiff(int w, int h, int bps, byte[] indices, ushort[] colorMap)
    {
        const int entries = 10;
        int cmOff = 8 + 2 + (entries * 12) + 4;
        int dataOff = cmOff + (colorMap.Length * 2);
        byte[] all = new byte[dataOff + indices.Length];
        all[0] = (byte)'I'; all[1] = (byte)'I';
        WriteU16(all, 2, 42, false); WriteU32(all, 4, 8, false);
        WriteU16(all, 8, entries, false);
        int pos = 10;
        WriteEntry(all, ref pos, 256, 4, 1, (ulong)w, false, false);
        WriteEntry(all, ref pos, 257, 4, 1, (ulong)h, false, false);
        WriteInlineShorts(all, ref pos, 258, 1, (ushort)bps, false, false);
        WriteInlineShorts(all, ref pos, 259, 1, 1, false, false);
        WriteInlineShorts(all, ref pos, 262, 1, 3, false, false);
        WriteEntry(all, ref pos, 273, 4, 1, (ulong)dataOff, false, false);
        WriteInlineShorts(all, ref pos, 277, 1, 1, false, false);
        WriteEntry(all, ref pos, 278, 4, 1, (ulong)h, false, false);
        WriteEntry(all, ref pos, 279, 4, 1, (ulong)indices.Length, false, false);
        WriteEntry(all, ref pos, 320, 3, (ulong)colorMap.Length, (ulong)cmOff, false, false);
        for (int i = 0; i < colorMap.Length; i++) WriteU16(all, cmOff + (i * 2), colorMap[i], false);
        indices.CopyTo(all, dataOff);
        return all;
    }

    /// <summary>驗證 ExtraSamples=2（Unassociated Alpha）的 8-bit 灰階+透明通道解碼正確性。</summary>
    [TestMethod]
    public void Given_Gray8WithExtraSampleAlpha_When_Decode_Then_ReturnsUnpremultipliedRgba8888()
    {
        // Arrange
        byte[] payload = [100, 128, 200, 255];
        byte[] tiff = BuildSingleStripTiff(2, 1, 2, 8, photometric: 1, compression: 1, predictor: 1, sampleFormat: 1, false, false, payload);
        byte[] dst = new byte[8];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, null, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        Assert.AreEqual(AlphaType.Unpremultiplied, info.AlphaType);
        CollectionAssert.AreEqual(new byte[] { 100, 100, 100, 128, 200, 200, 200, 255 }, dst);
    }

    /// <summary>驗證 PlanarConfiguration=2 之 1-bit Gray+Alpha 影像會正確展開為 Rgba8888 並保留 alpha 平面。</summary>
    [TestMethod]
    public void Given_Planar1BitGrayAlphaTiff_When_Decode_Then_WritesRgba8888WithAlphaPlane()
    {
        // Arrange
        const int entries = 10;
        int stripOffs = 8 + 2 + (entries * 12) + 4;
        int stripCnts = stripOffs + 8;
        int dataStart = stripCnts + 8;
        byte[] tiff = new byte[dataStart + 2];
        tiff[0] = (byte)'I'; tiff[1] = (byte)'I';
        WriteU16(tiff, 2, 42, false); WriteU32(tiff, 4, 8, false);
        WriteU16(tiff, 8, entries, false);
        int pos = 10;
        WriteEntry(tiff, ref pos, 256, 4, 1, 4, false, false);
        WriteEntry(tiff, ref pos, 257, 4, 1, 1, false, false);
        WriteInlineShorts(tiff, ref pos, 258, 2, 1, false, false);
        WriteInlineShorts(tiff, ref pos, 259, 1, 1, false, false);
        WriteInlineShorts(tiff, ref pos, 262, 1, 1, false, false); // MinIsBlack
        WriteEntry(tiff, ref pos, 273, 4, 2, (ulong)stripOffs, false, false);
        WriteInlineShorts(tiff, ref pos, 277, 1, 2, false, false); // SPP=2
        WriteEntry(tiff, ref pos, 278, 4, 1, 1, false, false);
        WriteEntry(tiff, ref pos, 279, 4, 2, (ulong)stripCnts, false, false);
        WriteInlineShorts(tiff, ref pos, 284, 1, 2, false, false); // Planar
        WriteU32(tiff, stripOffs, (uint)dataStart, false);
        WriteU32(tiff, stripOffs + 4, (uint)(dataStart + 1), false);
        WriteU32(tiff, stripCnts, 1, false);
        WriteU32(tiff, stripCnts + 4, 1, false);
        tiff[dataStart] = 0b1010_0000;     // gray: 255, 0, 255, 0
        tiff[dataStart + 1] = 0b1100_0000; // alpha: 255, 255, 0, 0
        byte[] dst = new byte[16];
        byte[] expected = [255, 255, 255, 255, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0, 0];

        // Act
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, null, 0, out PixmapInfo info, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        Assert.AreEqual(AlphaType.Unpremultiplied, info.AlphaType);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>驗證獨立參考實作之 TIFF 6.0 MSB-first LZW 串流在 TryDecodePixmapInto 穩態下為零配置。</summary>
    [TestMethod]
    public void Given_LzwTiff_When_TryDecodePixmapIntoSteadyState_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] rgb = CreatePatternPixels(16, 8, PixelFormat.Rgb888);
        byte[] lzw = ReferenceEncodeTiffLzw(rgb);
        byte[] tiff = BuildSingleStripTiff(16, 8, 3, 8, photometric: 2, compression: 5, predictor: 1, sampleFormat: 1, false, false, lzw);
        byte[] dst = new byte[rgb.Length];
        _ = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out _, out _);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(tiff, dst, PixelFormat.Rgb888, 0, out _, out string? error);
        long after = GC.GetAllocatedBytesForCurrentThread();

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(0L, after - before);
    }

    /// <summary>獨立參考實作之 TIFF 6.0 MSB-first LZW（early-change = 1）編碼器供解碼驗證。</summary>
    private static byte[] ReferenceEncodeTiffLzw(ReadOnlySpan<byte> input)
    {
        var outBytes = new List<byte>();
        int bitBuf = 0, bitCount = 0;
        void Emit(int code, int width)
        {
            bitBuf = (bitBuf << width) | code;
            bitCount += width;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                outBytes.Add((byte)((bitBuf >> bitCount) & 0xFF));
            }
        }

        var dict = new Dictionary<int, int>(4096);
        int codeWidth = 9;
        int nextCode = 258;
        Emit(256, codeWidth);
        if (!input.IsEmpty)
        {
            int prefix = input[0];
            for (int i = 1; i < input.Length; i++)
            {
                int b = input[i];
                int key = (prefix << 8) | b;
                if (dict.TryGetValue(key, out int existing))
                {
                    prefix = existing;
                    continue;
                }
                Emit(prefix, codeWidth);
                if (nextCode < 4094)
                {
                    dict[key] = nextCode++;
                    if (nextCode == 511) codeWidth = 10;
                    else if (nextCode == 1023) codeWidth = 11;
                    else if (nextCode == 2047) codeWidth = 12;
                }
                else
                {
                    Emit(256, codeWidth);
                    dict.Clear();
                    codeWidth = 9;
                    nextCode = 258;
                }
                prefix = b;
            }
            Emit(prefix, codeWidth);
        }
        Emit(257, codeWidth);
        if (bitCount > 0) outBytes.Add((byte)((bitBuf << (8 - bitCount)) & 0xFF));
        return [.. outBytes];
    }

    private static void WriteEntry(Span<byte> buf, ref int pos, ushort tag, ushort type, ulong count, ulong val, bool be, bool big)
    {
        WriteU16(buf, pos, tag, be);
        WriteU16(buf, pos + 2, type, be);
        if (big)
        {
            WriteU64(buf, pos + 4, count, be);
            if (type == 4) WriteU32(buf, pos + 12, (uint)val, be);
            else WriteU64(buf, pos + 12, val, be);
            pos += 20;
        }
        else
        {
            WriteU32(buf, pos + 4, (uint)count, be);
            WriteU32(buf, pos + 8, (uint)val, be);
            pos += 12;
        }
    }

    private static void WriteInlineShorts(Span<byte> buf, ref int pos, ushort tag, int count, ushort val, bool be, bool big)
    {
        WriteU16(buf, pos, tag, be);
        WriteU16(buf, pos + 2, 3, be);
        if (big)
        {
            WriteU64(buf, pos + 4, (ulong)count, be);
            for (int i = 0; i < count; i++) WriteU16(buf, pos + 12 + (i * 2), val, be);
            pos += 20;
        }
        else
        {
            WriteU32(buf, pos + 4, (uint)count, be);
            for (int i = 0; i < count; i++) WriteU16(buf, pos + 8 + (i * 2), val, be);
            pos += 12;
        }
    }

    private static void WriteU16(Span<byte> b, int o, ushort v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt16BigEndian(b.Slice(o, 2), v);
        else BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(o, 2), v);
    }

    private static void WriteU32(Span<byte> b, int o, uint v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt32BigEndian(b.Slice(o, 4), v);
        else BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(o, 4), v);
    }

    private static void WriteU64(Span<byte> b, int o, ulong v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt64BigEndian(b.Slice(o, 8), v);
        else BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(o, 8), v);
    }
}
