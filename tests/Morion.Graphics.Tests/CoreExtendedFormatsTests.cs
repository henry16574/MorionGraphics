using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>驗證新增像素格式、格式偵測、零解碼標頭探測、PNM/PAM、Radiance HDR 與多頁契約的單元測試。</summary>
[TestClass]
public sealed class CoreExtendedFormatsTests
{
    /// <summary>驗證新增像素格式之 BytesPerPixel 正確性。</summary>
    [DataTestMethod]
    [DataRow(PixelFormat.Bgr888, 3)]
    [DataRow(PixelFormat.Bgr161616, 6)]
    [DataRow(PixelFormat.GrayF32, 4)]
    [DataRow(PixelFormat.RgbF32, 12)]
    public void Given_ExtendedPixelFormat_When_QueryBytesPerPixel_Then_ReturnsExpectedSize(PixelFormat fmt, int expected)
    {
        // Arrange
        var info = new PixmapInfo(4, 4, fmt);

        // Act
        int bpp = info.BytesPerPixel;

        // Assert
        Assert.AreEqual(expected, bpp);
    }

    /// <summary>驗證 Rgba8888/Bgra8888/Rgb888 與 Bgr888 跨 SIMD 區間與尾端長度轉換位元精確。</summary>
    [DataTestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(35)]
    public void Given_MixedPixels_When_ConvertRgbaBgraRgbAndBgr888_Then_MatchesExactChannels(int count)
    {
        // Arrange
        byte[] rgba = new byte[count * 4];
        byte[] bgr = new byte[count * 3];
        byte[] bgra = new byte[count * 4];
        byte[] rgb = new byte[count * 3];
        byte[] roundTripRgba = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            rgba[i * 4] = (byte)((i * 37) + 11);
            rgba[(i * 4) + 1] = (byte)((i * 73) + 29);
            rgba[(i * 4) + 2] = (byte)((i * 19) + 101);
            rgba[(i * 4) + 3] = 255;
        }
        var rgbaInfo = new PixmapInfo(count, 1, PixelFormat.Rgba8888, AlphaType.Opaque);
        var bgrInfo = new PixmapInfo(count, 1, PixelFormat.Bgr888, AlphaType.Opaque);
        var bgraInfo = new PixmapInfo(count, 1, PixelFormat.Bgra8888, AlphaType.Opaque);
        var rgbInfo = new PixmapInfo(count, 1, PixelFormat.Rgb888, AlphaType.Opaque);

        // Act
        PixelConverter.Convert(rgba, in rgbaInfo, bgr, in bgrInfo);
        PixelConverter.Convert(bgr, in bgrInfo, bgra, in bgraInfo);
        PixelConverter.Convert(bgra, in bgraInfo, rgb, in rgbInfo);
        PixelConverter.Convert(rgb, in rgbInfo, bgr, in bgrInfo);
        PixelConverter.Convert(bgr, in bgrInfo, roundTripRgba, in rgbaInfo);

        // Assert
        CollectionAssert.AreEqual(rgba, roundTripRgba);
    }

    /// <summary>驗證 Rgb888 與 Bgr888 原地轉換在 SSSE3 48-byte 區段與尾端不毀損資料。</summary>
    [TestMethod]
    public void Given_Rgb888Buffer_When_SwapToBgr888InPlace_Then_RedAndBlueChannelsAreSwapped()
    {
        // Arrange
        const int count = 37;
        byte[] buf = new byte[count * 3];
        byte[] expected = new byte[count * 3];
        for (int i = 0; i < count; i++)
        {
            byte r = (byte)(i * 5 + 3), g = (byte)(i * 7 + 11), b = (byte)(i * 11 + 17);
            buf[i * 3] = r; buf[(i * 3) + 1] = g; buf[(i * 3) + 2] = b;
            expected[i * 3] = b; expected[(i * 3) + 1] = g; expected[(i * 3) + 2] = r;
        }
        var rgbInfo = new PixmapInfo(count, 1, PixelFormat.Rgb888, AlphaType.Opaque);
        var bgrInfo = new PixmapInfo(count, 1, PixelFormat.Bgr888, AlphaType.Opaque);

        // Act
        PixelConverter.Convert(buf, in rgbInfo, buf, in bgrInfo);

        // Assert
        CollectionAssert.AreEqual(expected, buf);
    }

    /// <summary>驗證 Bgr161616、GrayF32 與 RgbF32 轉換保留 16-bit 與 HDR 浮點精度。</summary>
    [TestMethod]
    public void Given_ExtendedHighDepthFormats_When_Convert_Then_PreservesPrecisionAndHdrRange()
    {
        // Arrange
        byte[] bgr16 = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(bgr16.AsSpan(0, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(bgr16.AsSpan(2, 2), 32000);
        BinaryPrimitives.WriteUInt16LittleEndian(bgr16.AsSpan(4, 2), 65000);
        byte[] rgba16 = new byte[8];
        byte[] rgbF32 = new byte[12];
        BinaryPrimitives.WriteSingleLittleEndian(rgbF32.AsSpan(0, 4), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbF32.AsSpan(4, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbF32.AsSpan(8, 4), 12.25f);
        byte[] grayF32 = new byte[4];

        // Act
        PixelConverter.Convert(bgr16, new PixmapInfo(1, 1, PixelFormat.Bgr161616, AlphaType.Opaque), rgba16, new PixmapInfo(1, 1, PixelFormat.Rgba16161616, AlphaType.Opaque));
        PixelConverter.Convert(rgbF32, new PixmapInfo(1, 1, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb), grayF32, new PixmapInfo(1, 1, PixelFormat.GrayF32, AlphaType.Opaque, ColorSpace.LinearSrgb));

        // Assert
        Assert.AreEqual((ushort)65000, BinaryPrimitives.ReadUInt16LittleEndian(rgba16.AsSpan(0, 2)));
        Assert.AreEqual((ushort)32000, BinaryPrimitives.ReadUInt16LittleEndian(rgba16.AsSpan(2, 2)));
        Assert.AreEqual((ushort)1000, BinaryPrimitives.ReadUInt16LittleEndian(rgba16.AsSpan(4, 2)));
        float expectedLuma = (0.2126f * 3.5f) + (0.7152f * 0.5f) + (0.0722f * 12.25f);
        Assert.AreEqual(expectedLuma, BinaryPrimitives.ReadSingleLittleEndian(grayF32), 1e-4f);
    }

    /// <summary>驗證 Rgba8888 與 Bgr888、Rgb888 與 Bgr888 暖機後穩態轉換為零配置。</summary>
    [TestMethod]
    public void Given_WarmedUpPixelConverter_When_ConvertBgr888Paths_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 64, h = 16;
        byte[] rgba = new byte[w * h * 4];
        byte[] bgr = new byte[w * h * 3];
        byte[] rgb = new byte[w * h * 3];
        var rgbaInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Opaque);
        var bgrInfo = new PixmapInfo(w, h, PixelFormat.Bgr888, AlphaType.Opaque);
        var rgbInfo = new PixmapInfo(w, h, PixelFormat.Rgb888, AlphaType.Opaque);
        PixelConverter.Convert(rgba, in rgbaInfo, bgr, in bgrInfo);
        PixelConverter.Convert(bgr, in bgrInfo, rgb, in rgbInfo);
        PixelConverter.Convert(bgr, in bgrInfo, rgba, in rgbaInfo);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PixelConverter.Convert(rgba, in rgbaInfo, bgr, in bgrInfo);
        PixelConverter.Convert(bgr, in bgrInfo, rgb, in rgbInfo);
        PixelConverter.Convert(bgr, in bgrInfo, rgba, in rgbaInfo);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 ImageCodec.DetectFormat 正確區分 TIFF、DNG（優先於 TIFF）、BigTIFF、EXR、HDR 與 PNM。</summary>
    [TestMethod]
    public void Given_FormatHeaders_When_DetectFormat_Then_DistinguishesDngFromTiffAndDetectsNewFormats()
    {
        // Arrange
        byte[] classicTiff = BuildMinimalTiff(isDng: false, bigEndian: false, pages: 1);
        byte[] beTiff = BuildMinimalTiff(isDng: false, bigEndian: true, pages: 1);
        byte[] dng = BuildMinimalTiff(isDng: true, bigEndian: false, pages: 1);
        byte[] bigTiff = [0x49, 0x49, 0x2B, 0x00, 0x08, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] exr = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x00, 0x00, 0x00];
        byte[] hdr = Encoding.ASCII.GetBytes("#?RADIANCE\n");
        byte[] rgbe = Encoding.ASCII.GetBytes("#?RGBE\n");
        byte[] pnm = Encoding.ASCII.GetBytes("P6\n2 2\n255\n");
        byte[] notPnm = Encoding.ASCII.GetBytes("P6X");

        // Act
        ImageFormat fClassic = ImageCodec.DetectFormat(classicTiff);
        ImageFormat fBe = ImageCodec.DetectFormat(beTiff);
        ImageFormat fDng = ImageCodec.DetectFormat(dng);
        ImageFormat fBig = ImageCodec.DetectFormat(bigTiff);
        ImageFormat fExr = ImageCodec.DetectFormat(exr);
        ImageFormat fHdr = ImageCodec.DetectFormat(hdr);
        ImageFormat fRgbe = ImageCodec.DetectFormat(rgbe);
        ImageFormat fPnm = ImageCodec.DetectFormat(pnm);
        ImageFormat fNotPnm = ImageCodec.DetectFormat(notPnm);

        // Assert
        Assert.AreEqual(ImageFormat.Tiff, fClassic);
        Assert.AreEqual(ImageFormat.Tiff, fBe);
        Assert.AreEqual(ImageFormat.Dng, fDng);
        Assert.AreEqual(ImageFormat.Tiff, fBig);
        Assert.AreEqual(ImageFormat.Exr, fExr);
        Assert.AreEqual(ImageFormat.Hdr, fHdr);
        Assert.AreEqual(ImageFormat.Hdr, fRgbe);
        Assert.AreEqual(ImageFormat.Pnm, fPnm);
        Assert.AreEqual(ImageFormat.Unknown, fNotPnm);
    }

    /// <summary>驗證零像素解碼標頭探測支援多頁 TIFF、IFD 迴圈防護、EXR、HDR 與 PNM。</summary>
    [TestMethod]
    public void Given_TiffExrHdrPnmHeaders_When_TryReadHeader_Then_ReturnsAccurateMetadata()
    {
        // Arrange
        byte[] tiff2 = BuildMinimalTiff(isDng: false, bigEndian: false, pages: 2, width: 32, height: 16);
        byte[] exr = BuildMinimalExrHeader(xMin: 2, yMin: 4, xMax: 17, yMax: 11);
        byte[] hdr = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 12 +X 24\n");
        byte[] pnm = Encoding.ASCII.GetBytes("P5\n10 20\n65535\n");

        // Act
        bool okTiff = ImageHeaderInspector.TryReadHeader(tiff2, out ImageHeaderInfo tiffInfo);
        bool okExr = ImageHeaderInspector.TryReadHeader(exr, out ImageHeaderInfo exrInfo);
        bool okHdr = ImageHeaderInspector.TryReadHeader(hdr, out ImageHeaderInfo hdrInfo);
        bool okPnm = ImageHeaderInspector.TryReadHeader(pnm, out ImageHeaderInfo pnmInfo);

        // Assert
        Assert.IsTrue(okTiff);
        Assert.AreEqual(32, tiffInfo.Width);
        Assert.AreEqual(16, tiffInfo.Height);
        Assert.AreEqual(2, tiffInfo.FrameCount);
        Assert.IsTrue(okExr);
        Assert.AreEqual(16, exrInfo.Width);
        Assert.AreEqual(8, exrInfo.Height);
        Assert.AreEqual(32, exrInfo.BitsPerChannel);
        Assert.AreEqual(PixelFormat.RgbaF32, exrInfo.RecommendedFormat);
        Assert.IsTrue(okHdr);
        Assert.AreEqual(24, hdrInfo.Width);
        Assert.AreEqual(12, hdrInfo.Height);
        Assert.AreEqual(PixelFormat.RgbF32, hdrInfo.RecommendedFormat);
        Assert.IsTrue(okPnm);
        Assert.AreEqual(10, pnmInfo.Width);
        Assert.AreEqual(20, pnmInfo.Height);
        Assert.AreEqual(PixelFormat.Gray16, pnmInfo.RecommendedFormat);
    }

    /// <summary>驗證 TIFF IFD 循環指標不會導致無窮迴圈並安全回報有效頁數。</summary>
    [TestMethod]
    public void Given_CyclicTiffIfd_When_TryReadHeader_Then_TerminatesSafely()
    {
        // Arrange
        byte[] cyclic = BuildMinimalTiff(isDng: false, bigEndian: false, pages: 1, cyclic: true);

        // Act
        bool ok = ImageHeaderInspector.TryReadHeader(cyclic, out ImageHeaderInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(1, info.FrameCount);
    }

    /// <summary>驗證 OpenEXR 版本錯誤或含不支援旗標（tiled / deep / multipart / unknown）時零解碼標頭探測回傳 false。</summary>
    [DataTestMethod]
    [DataRow(0u)]
    [DataRow(99u)]
    [DataRow(2u | 0x0200u)]
    [DataRow(2u | 0x0800u)]
    [DataRow(2u | 0x1000u)]
    [DataRow(2u | 0x8000u)]
    public void Given_ExrWithInvalidVersionOrUnsupportedFlags_When_TryReadHeader_Then_ReturnsFalse(uint versionField)
    {
        // Arrange
        byte[] exr = BuildMinimalExrHeader(xMin: 0, yMin: 0, xMax: 7, yMax: 7);
        BinaryPrimitives.WriteUInt32LittleEndian(exr.AsSpan(4, 4), versionField);

        // Act
        bool ok = ImageHeaderInspector.TryReadHeader(exr, out ImageHeaderInfo _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 PNM P1–P4 解碼與 P5/P6/P7 8/16-bit 往返及穩態零配置。</summary>
    [TestMethod]
    public void Given_PnmFormatsP1ToP7_When_DecodeAndRoundTrip_Then_MatchesExpectedPixels()
    {
        // Arrange
        byte[] p1 = Encoding.ASCII.GetBytes("P1\n2 2\n0 1\n1 0\n");
        byte[] p2 = Encoding.ASCII.GetBytes("P2\n# comment\n2 1\n15\n0 15\n");
        byte[] p3 = Encoding.ASCII.GetBytes("P3\n1 1\n255\n10 20 30\n");
        byte[] p4 = [.. Encoding.ASCII.GetBytes("P4\n3 1\n"), 0b1010_0000];
        byte[] rgb = [11, 22, 33, 44, 55, 66, 77, 88, 99, 12, 34, 56];
        var rgbInfo = new PixmapInfo(2, 2, PixelFormat.Rgb888, AlphaType.Opaque);
        byte[] encodedP6 = PnmCodec.Encode(rgb, in rgbInfo);
        byte[] rgba = [200, 100, 50, 128, 10, 20, 30, 255];
        var rgbaInfo = new PixmapInfo(2, 1, PixelFormat.Rgba8888, AlphaType.Unpremultiplied);
        byte[] encodedP7 = PnmCodec.Encode(rgba, in rgbaInfo);
        byte[] decP6Bgr = new byte[12];
        byte[] decP7 = new byte[8];
        byte[] encScratch = new byte[128];

        // Warm-up
        PnmCodec.TryDecodePixmapInto(encodedP6, decP6Bgr, out _, out _, PixelFormat.Bgr888);
        PnmCodec.TryEncodePixmapInto(rgb, in rgbInfo, encScratch, out _, out _);

        // Act
        bool ok1 = PnmCodec.TryDecodePixmap(p1, out Pixmap? pm1, out _, PixelFormat.Gray8);
        bool ok2 = PnmCodec.TryDecodePixmap(p2, out Pixmap? pm2, out _, PixelFormat.Gray8);
        bool ok3 = PnmCodec.TryDecodePixmap(p3, out Pixmap? pm3, out _, PixelFormat.Rgb888);
        bool ok4 = PnmCodec.TryDecodePixmap(p4, out Pixmap? pm4, out _, PixelFormat.Gray8);
        bool ok7 = PnmCodec.TryDecodePixmapInto(encodedP7, decP7, out _, out _, PixelFormat.Rgba8888);
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool okBgr = PnmCodec.TryDecodePixmapInto(encodedP6, decP6Bgr, out _, out _, PixelFormat.Bgr888);
        bool okEnc = PnmCodec.TryEncodePixmapInto(rgb, in rgbInfo, encScratch, out int encLen, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok1);
        Assert.IsTrue(ok2);
        Assert.IsTrue(ok3);
        Assert.IsTrue(ok4);
        Assert.IsTrue(ok7);
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0, 255 }, pm1!.ReadOnlySpan.ToArray());
        CollectionAssert.AreEqual(new byte[] { 0, 255 }, pm2!.ReadOnlySpan.ToArray());
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30 }, pm3!.ReadOnlySpan.ToArray());
        CollectionAssert.AreEqual(new byte[] { 0, 255, 0 }, pm4!.ReadOnlySpan.ToArray());
        CollectionAssert.AreEqual(rgba, decP7);
        Assert.IsTrue(okBgr);
        Assert.IsTrue(okEnc && encLen == encodedP6.Length);
        Assert.AreEqual((byte)33, decP6Bgr[0]);
        Assert.AreEqual((byte)22, decP6Bgr[1]);
        Assert.AreEqual((byte)11, decP6Bgr[2]);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證損壞或截斷之 PNM 輸入安全失敗而不拋例外。</summary>
    [TestMethod]
    public void Given_CorruptOrTruncatedPnm_When_TryDecode_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] truncated = Encoding.ASCII.GetBytes("P6\n4 4\n255\nABC");
        byte[] badMax = Encoding.ASCII.GetBytes("P5\n2 2\n70000\nAAAA");

        // Act
        bool okTrunc = PnmCodec.TryDecode(truncated, out RgbaImage? img1, out string? err1);
        bool okMax = PnmCodec.TryDecode(badMax, out RgbaImage? img2, out string? err2);

        // Assert
        Assert.IsFalse(okTrunc);
        Assert.IsNull(img1);
        Assert.IsNotNull(err1);
        Assert.IsFalse(okMax);
        Assert.IsNull(img2);
        Assert.IsNotNull(err2);
    }

    /// <summary>驗證 Radiance HDR 未壓縮與新版 RLE 編解碼保留 > 1.0f 線性動態範圍且穩態零配置。</summary>
    [DataTestMethod]
    [DataRow(4, 2, false)]
    [DataRow(16, 4, true)]
    public void Given_LinearHdrImage_When_RoundTripRadianceHdr_Then_PreservesValuesAboveOneWithZeroAlloc(int w, int h, bool useRle)
    {
        // Arrange
        byte[] src = new byte[w * h * 12];
        for (int i = 0; i < w * h; i++)
        {
            float r = i < w ? 4.0f : 12.0f;
            float g = 1.0f;
            float b = 0.25f;
            BinaryPrimitives.WriteSingleLittleEndian(src.AsSpan(i * 12, 4), r);
            BinaryPrimitives.WriteSingleLittleEndian(src.AsSpan((i * 12) + 4, 4), g);
            BinaryPrimitives.WriteSingleLittleEndian(src.AsSpan((i * 12) + 8, 4), b);
        }
        var info = new PixmapInfo(w, h, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb);
        byte[] enc = RadianceHdrCodec.Encode(src, in info, useRle: useRle);
        byte[] dec = new byte[src.Length];
        byte[] encScratch = new byte[enc.Length + 64];
        RadianceHdrCodec.TryDecodePixmapInto(enc, dec, out _, out _, PixelFormat.RgbF32);
        RadianceHdrCodec.TryEncodePixmapInto(src, in info, encScratch, out _, out _, useRle: useRle);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool okDec = RadianceHdrCodec.TryDecodePixmapInto(enc, dec, out PixmapInfo outInfo, out string? decErr, PixelFormat.RgbF32);
        bool okEnc = RadianceHdrCodec.TryEncodePixmapInto(src, in info, encScratch, out int written, out string? encErr, useRle: useRle);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(okDec, decErr);
        Assert.IsTrue(okEnc, encErr);
        Assert.AreEqual(enc.Length, written);
        Assert.AreEqual(PixelFormat.RgbF32, outInfo.Format);
        Assert.AreEqual(4.0f, BinaryPrimitives.ReadSingleLittleEndian(dec.AsSpan(0, 4)), 0.05f);
        Assert.AreEqual(12.0f, BinaryPrimitives.ReadSingleLittleEndian(dec.AsSpan(w * 12, 4)), 0.1f);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 Radiance HDR 損壞 RLE、非有限浮點與 8-bit Reinhard 色調映射退化路徑。</summary>
    [TestMethod]
    public void Given_InvalidHdrOrBrightPixel_When_EncodeOrDecode_Then_RejectsInvalidAndToneMapsRgba()
    {
        // Arrange
        byte[] nanPx = new byte[12];
        BinaryPrimitives.WriteSingleLittleEndian(nanPx.AsSpan(0, 4), float.NaN);
        var info = new PixmapInfo(1, 1, PixelFormat.RgbF32, AlphaType.Opaque, ColorSpace.LinearSrgb);
        byte[] outBuf = new byte[256];
        byte[] badRle = [.. Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 8\n"), 2, 2, 0, 8, 0];
        byte[] bright = new byte[12];
        BinaryPrimitives.WriteSingleLittleEndian(bright.AsSpan(0, 4), 16.0f);
        byte[] brightHdr = RadianceHdrCodec.Encode(bright, in info, useRle: false);

        // Act
        bool okNan = RadianceHdrCodec.TryEncodePixmapInto(nanPx, in info, outBuf, out _, out string? nanErr);
        bool okBadRle = RadianceHdrCodec.TryDecodePixmap(badRle, out Pixmap? _, out string? rleErr);
        bool okTone = RadianceHdrCodec.TryDecode(brightHdr, out RgbaImage? img, out string? toneErr);

        // Assert
        Assert.IsFalse(okNan);
        Assert.IsNotNull(nanErr);
        Assert.IsFalse(okBadRle);
        Assert.IsNotNull(rleErr);
        Assert.IsTrue(okTone, toneErr);
        Assert.IsTrue(img!.RgbaPixels[0] > 220 && img.RgbaPixels[3] == 255);
    }

    /// <summary>驗證 IMultiPageImageDecoder 契約與預設 TryOpenMultiPage 行為。</summary>
    [TestMethod]
    public void Given_TiffBytesWithoutCodec_When_TryOpenMultiPage_Then_ReturnsNotRegisteredAndDelegationWorks()
    {
        // Arrange
        byte[] tiff = BuildMinimalTiff(isDng: false, bigEndian: false, pages: 2);
        IMultiPageImageDecoder fakeDecoder = Substitute.For<IMultiPageImageDecoder>();
        fakeDecoder.PageCount.Returns(2);
        ISoftwareImageCodec fakeCodec = Substitute.For<ISoftwareImageCodec>();
        fakeCodec.Format.Returns(ImageFormat.Tiff);
        IMultiPageImageDecoder? dummyDec = null;
        string? dummyErr = null;
        fakeCodec.TryOpenMultiPage(Arg.Any<ReadOnlyMemory<byte>>(), out dummyDec, out dummyErr)
            .Returns(callInfo =>
            {
                callInfo[1] = fakeDecoder;
                callInfo[2] = null;
                return true;
            });

        // Act
        bool hadPrevious = ImageCodec.TryGetSoftwareCodec(ImageFormat.Tiff, out ISoftwareImageCodec? previousCodec);
        bool unregisteredOk;
        IMultiPageImageDecoder? missing;
        string? missingErr;
        bool registeredOk;
        IMultiPageImageDecoder? opened;
        try
        {
            ImageCodec.UnregisterSoftwareCodec(ImageFormat.Tiff);
            unregisteredOk = ImageCodec.TryOpenMultiPage(tiff, out missing, out missingErr);
            ImageCodec.RegisterSoftwareCodec(fakeCodec);
            registeredOk = ImageCodec.TryOpenMultiPage(tiff, out opened, out _);
        }
        finally
        {
            if (hadPrevious && previousCodec is not null)
                ImageCodec.RegisterSoftwareCodec(previousCodec);
            else
                ImageCodec.UnregisterSoftwareCodec(ImageFormat.Tiff);
        }

        // Assert
        Assert.IsFalse(unregisteredOk);
        Assert.IsNull(missing);
        Assert.IsNotNull(missingErr);
        Assert.IsTrue(registeredOk);
        Assert.AreEqual(2, opened!.PageCount);
    }

    private static byte[] BuildMinimalTiff(bool isDng, bool bigEndian, int pages, int width = 8, int height = 4, bool cyclic = false)
    {
        int entryCount = isDng ? 6 : 5;
        int ifdSize = 2 + (entryCount * 12) + 4;
        byte[] data = new byte[8 + (pages * ifdSize)];
        data[0] = data[1] = bigEndian ? (byte)'M' : (byte)'I';
        WriteU16(data, 2, 42, bigEndian);
        WriteU32(data, 4, 8, bigEndian);

        for (int p = 0; p < pages; p++)
        {
            int off = 8 + (p * ifdSize);
            WriteU16(data, off, (ushort)entryCount, bigEndian);
            int e = off + 2;
            WriteEntry(data, e, 0x0100, 4, 1, (uint)width, bigEndian); e += 12;
            WriteEntry(data, e, 0x0101, 4, 1, (uint)height, bigEndian); e += 12;
            WriteEntry(data, e, 0x0102, 3, 1, 8, bigEndian); e += 12;
            WriteEntry(data, e, 0x0106, 3, 1, 1, bigEndian); e += 12;
            WriteEntry(data, e, 0x0115, 3, 1, 1, bigEndian); e += 12;
            if (isDng) WriteEntry(data, e, 0xC612, 1, 4, 0x00000401u, bigEndian);
            uint next = cyclic ? (uint)off : (p + 1 < pages ? (uint)(off + ifdSize) : 0u);
            WriteU32(data, off + 2 + (entryCount * 12), next, bigEndian);
        }
        return data;
    }

    private static byte[] BuildMinimalExrHeader(int xMin, int yMin, int xMax, int yMax)
    {
        using var ms = new MemoryStream();
        ReadOnlySpan<byte> header = [0x76, 0x2F, 0x31, 0x01, 0x02, 0x00, 0x00, 0x00];
        ms.Write(header);
        ms.Write("dataWindow\0box2i\0"u8);
        Span<byte> box = stackalloc byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(box[..4], 16);
        BinaryPrimitives.WriteInt32LittleEndian(box.Slice(4, 4), xMin);
        BinaryPrimitives.WriteInt32LittleEndian(box.Slice(8, 4), yMin);
        BinaryPrimitives.WriteInt32LittleEndian(box.Slice(12, 4), xMax);
        BinaryPrimitives.WriteInt32LittleEndian(box.Slice(16, 4), yMax);
        ms.Write(box);
        ms.Write("channels\0chlist\0"u8);
        byte[] ch = new byte[18 + 18 + 1];
        ch[0] = (byte)'A'; BinaryPrimitives.WriteInt32LittleEndian(ch.AsSpan(2, 4), 2);
        ch[18] = (byte)'R'; BinaryPrimitives.WriteInt32LittleEndian(ch.AsSpan(20, 4), 2);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, ch.Length);
        ms.Write(len);
        ms.Write(ch);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static void WriteEntry(byte[] d, int o, ushort tag, ushort type, uint count, uint val, bool be)
    {
        WriteU16(d, o, tag, be);
        WriteU16(d, o + 2, type, be);
        WriteU32(d, o + 4, count, be);
        if (type == 3 && count == 1) WriteU16(d, o + 8, (ushort)val, be);
        else WriteU32(d, o + 8, val, be);
    }

    private static void WriteU16(byte[] d, int o, ushort v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(o, 2), v);
        else BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(o, 2), v);
    }

    private static void WriteU32(byte[] d, int o, uint v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(o, 4), v);
        else BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o, 4), v);
    }
}
