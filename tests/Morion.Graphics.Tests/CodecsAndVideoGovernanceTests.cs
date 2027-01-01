using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Avc;
using Morion.Graphics.Codecs.Exr;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jp2;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Codecs.Tiff;
using Morion.Graphics.Codecs.Tiff.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 AVC（獨立 _alphaCore DPB 隔離、0 B 配置與全 PixelFormat 支援）、OpenEXR 非預乘 Straight Alpha、
/// TIFF 多頁與 CodecOptions 壓縮對應、JP2、PSD 及高解析度 AV1 同步路徑零封包複製。
/// </summary>
[TestClass]
public sealed class CodecsAndVideoGovernanceTests
{
    /// <summary>測試 AVC 交錯解碼色彩 I/P 影格與獨立 Alpha 軌道時不互相污染 DPB，且穩態維持 0 B 配置並支援全部 PixelFormat（正面測試）</summary>
    [TestMethod]
    public void Given_AvcColorAndAlphaPackets_When_InterleavedAndDecodedAcrossAllFormats_Then_IsolatesDpbWithZeroSteadyStateAllocation()
    {
        // Arrange
        const int w = 16, h = 16;
        using IVideoFrameEncoder colorEnc = AvcVideoFrameEncoderFactory.Instance.CreateEncoder();
        _ = colorEnc.TryConfigure(new VideoEncodeConfig("avc1", w, h, 30, 1, Quality: 95, KeyFrameInterval: 10));
        using IVideoFrameEncoder alphaEnc = AvcVideoFrameEncoderFactory.Instance.CreateEncoder();
        _ = alphaEnc.TryConfigure(new VideoEncodeConfig("avc1", w, h, 30, 1, Quality: 95, KeyFrameInterval: 10));

        byte[] f0 = CreateGrayRgba(w, h, 60);
        byte[] f1 = CreateGrayRgba(w, h, 140);
        byte[] a0 = CreateGrayRgba(w, h, 210);
        _ = colorEnc.TryEncodeFrame(f0, w * 4, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame evf0);
        _ = colorEnc.TryEncodeFrame(f1, w * 4, PixelFormat.Rgba8888, 1, false, out EncodedVideoFrame evf1);
        _ = alphaEnc.TryEncodeFrame(a0, w * 4, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame evfA);
        byte[] au0 = evf0.Payload.ToArray();
        byte[] au1 = evf1.Payload.ToArray();
        byte[] auA = evfA.Payload.ToArray();

        using IVideoTrackDecoder dec = AvcVideoTrackDecoderFactory.Instance.CreateDecoder();
        _ = dec.TryConfigure(new VideoTrackConfig("avc1", w, h, colorEnc.CodecConfiguration));
        var targetImg = new RgbaImage(w, h, new byte[w * h * 4], hasNonOpaqueAlpha: true);
        byte[] nativeBuf = new byte[w * h * 4];
        _ = dec.TryDecodeFramePixmapInto(au0, nativeBuf, PixelFormat.Rgba8888, w * 4, out _);
        _ = dec.TryDecodeAlphaPlane(auA, targetImg, fullRange: true);

        // Act
        long beforeAlpha = GC.GetAllocatedBytesForCurrentThread();
        bool alphaOk = dec.TryDecodeAlphaPlane(auA, targetImg, fullRange: true);
        long alphaAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlpha;

        long beforePFrame = GC.GetAllocatedBytesForCurrentThread();
        bool pFrameOk = dec.TryDecodeFramePixmapInto(au1, nativeBuf, PixelFormat.Rgba8888, w * 4, out _);
        long pFrameAlloc = GC.GetAllocatedBytesForCurrentThread() - beforePFrame;

        int formatsOk = 0;
        foreach (PixelFormat fmt in Enum.GetValues<PixelFormat>())
        {
            var dstInfo = new PixmapInfo(w, h, fmt, AlphaType.Opaque, ColorSpace.Srgb);
            int customStride = dstInfo.MinimumRowBytes + 16;
            byte[] dst = new byte[customStride * h];
            if (dec.TryDecodeFramePixmapInto(au0, dst, fmt, customStride, out PixmapInfo outInfo) && outInfo.Format == fmt)
            {
                formatsOk++;
            }
        }

        // Assert
        Assert.IsTrue(dec.SupportsAlphaPlane);
        Assert.IsTrue(alphaOk);
        Assert.AreEqual(0L, alphaAlloc, "TryDecodeAlphaPlane 穩態熱路徑必須為 0 B 配置。");
        Assert.IsTrue(targetImg.RgbaPixels[3] > 180);
        Assert.IsTrue(pFrameOk);
        Assert.AreEqual(0L, pFrameAlloc, "交錯 Alpha 後解碼色彩 P-frame 穩態必須為 0 B 配置。");
        Assert.IsTrue(Math.Abs(nativeBuf[0] - 140) <= 25, $"色彩 P-frame 應保持正確亮度而非受 Alpha DPB 污染: {nativeBuf[0]}");
        Assert.AreEqual(Enum.GetValues<PixelFormat>().Length, formatsOk);
    }
    /// <summary>測試 AVC 解碼器面對非法 FourCC、空封包、尺寸不符與過短輸出緩衝區時以 0 B 配置回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_InvalidAvcConfigOrShortBuffers_When_Decoding_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        using IVideoTrackDecoder dec = AvcVideoTrackDecoderFactory.Instance.CreateDecoder();
        bool badConfig = dec.TryConfigure(new VideoTrackConfig("bad!", 16, 16, ReadOnlyMemory<byte>.Empty));
        _ = dec.TryConfigure(new VideoTrackConfig("avc1", 16, 16, ReadOnlyMemory<byte>.Empty));
        var wrongImg = new RgbaImage(8, 8, new byte[8 * 8 * 4]);
        byte[] dummyAu = [0, 0, 0, 1, 0x09, 0x10];
        Span<byte> shortDst = stackalloc byte[12];
        _ = dec.TryDecodeAlphaPlane(ReadOnlySpan<byte>.Empty, wrongImg);
        _ = dec.TryDecodeFramePixmapInto(dummyAu, shortDst, PixelFormat.Rgba8888, 0, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool emptyAlpha = dec.TryDecodeAlphaPlane(ReadOnlySpan<byte>.Empty, wrongImg);
        bool shortPixmap = dec.TryDecodeFramePixmapInto(dummyAu, shortDst, PixelFormat.Rgba8888, 0, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(badConfig);
        Assert.IsFalse(emptyAlpha);
        Assert.IsFalse(shortPixmap);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試 ExrCodec.Encode(RgbaImage) 在全部四種壓縮模式下正確保留非預乘 Straight Alpha 色值（正面測試）</summary>
    [TestMethod]
    [DataRow(ExrCompression.None)]
    [DataRow(ExrCompression.Rle)]
    [DataRow(ExrCompression.Zips)]
    [DataRow(ExrCompression.Zip)]
    public void Given_SemiTransparentRgbaImage_When_ExrRoundTripped_Then_PreservesStraightAlpha(ExrCompression comp)
    {
        // Arrange
        const int w = 8, h = 6;
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            px[i * 4] = 200;
            px[(i * 4) + 1] = 100;
            px[(i * 4) + 2] = 50;
            px[(i * 4) + 3] = (byte)(i == 0 ? 255 : 128);
        }
        var img = new RgbaImage(w, h, px, hasNonOpaqueAlpha: true);

        // Act
        byte[] exr = ExrCodec.Encode(img, new ExrEncodeOptions(Compression: comp));
        bool ok = ExrCodec.TryDecode(exr, out RgbaImage? dec, out string? err);

        // Assert
        Assert.IsTrue(ok && dec is not null, err);
        Assert.IsTrue(Math.Abs(dec.RgbaPixels[4] - dec.RgbaPixels[0]) <= 1 && dec.RgbaPixels[4] > 150, $"Straight R 遭預乘衰減: {dec.RgbaPixels[4]} vs {dec.RgbaPixels[0]}");
        Assert.IsTrue(Math.Abs(dec.RgbaPixels[7] - 128) <= 4);
    }

    /// <summary>測試 ExrCodec.TryDecode 面對損毀標頭資料時安全回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_CorruptedExrHeader_When_TryDecode_Then_ReturnsFalse()
    {
        // Arrange
        ReadOnlySpan<byte> corrupt = [0x00, 0x01, 0x02, 0x03, 0xFF, 0xFE];

        // Act
        bool ok = ExrCodec.TryDecode(corrupt, out RgbaImage? dec, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(dec);
    }
    /// <summary>測試 TIFF 壓縮選項與多頁解碼（正面測試）</summary>
    [TestMethod]
    public void Given_MultiPageTiffAndCodecOptions_When_EncodedAndDecoded_Then_HonorsCompressionAndPages()
    {
        // Arrange
        TiffCodecBootstrap.Register();
        var p0 = new Pixmap(new PixmapInfo(16, 12, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb), new byte[16 * 12 * 4]);
        var p1 = new Pixmap(new PixmapInfo(10, 8, PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.Srgb), new byte[10 * 8 * 8]);
        p0.Span.Fill(180);
        p1.Span.Fill(90);
        byte[] multi = TiffEncoder.EncodeMultiPage([p0, p1]);
        var rawOpt = new CodecOptions(PngCompressionLevel: CompressionLevel.NoCompression);
        var zipOpt = new CodecOptions(PngCompressionLevel: CompressionLevel.SmallestSize);
        byte[] page1Buf = new byte[10 * 8 * 8];

        // Act
        bool okRaw = TiffSoftwareImageCodec.Instance.TryEncodePixmap(p0, in rawOpt, out byte[]? rawTiff, out _);
        bool okZip = TiffSoftwareImageCodec.Instance.TryEncodePixmap(p0, in zipOpt, out byte[]? zipTiff, out _);
        bool okOpen = TiffSoftwareImageCodec.Instance.TryOpenMultiPage(multi, out IMultiPageImageDecoder? dec, out _);
        using IMultiPageImageDecoder? guard = dec;
        bool okDec1 = dec is not null && dec.TryDecodePagePixmapInto(1, page1Buf, out PixmapInfo pi1, out _) && pi1.Format == PixelFormat.Rgba16161616;

        // Assert
        Assert.IsTrue(okRaw && okZip && rawTiff!.Length > zipTiff!.Length);
        Assert.IsTrue(okOpen && dec!.PageCount == 2 && okDec1);
    }
    /// <summary>測試 TIFF 多頁解碼越界與釋放後防護（反面測試）</summary>
    [TestMethod]
    public void Given_MultiPageTiffDecoder_When_OutOfBoundsOrDisposed_Then_RejectsSafely()
    {
        // Arrange
        var p0 = new Pixmap(new PixmapInfo(8, 8, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb), new byte[8 * 8 * 4]);
        _ = TiffSoftwareImageCodec.Instance.TryOpenMultiPage(TiffEncoder.EncodeMultiPage([p0]), out IMultiPageImageDecoder? dec, out _);
        Span<byte> tiny = stackalloc byte[8];

        // Act
        bool infoOob = dec!.TryGetPageInfo(5, out _);
        bool decSmall = dec.TryDecodePagePixmapInto(0, tiny, out _, out _);
        dec.Dispose();
        bool afterDispose = dec.TryDecodePagePixmapInto(0, new byte[8 * 8 * 4], out _, out string? dispErr);

        // Assert
        Assert.IsFalse(infoOob);
        Assert.IsFalse(decSmall);
        Assert.AreEqual(0, dec.PageCount);
        Assert.IsFalse(afterDispose);
        StringAssert.Contains(dispErr, "TIFF_DECODER_DISPOSED");
    }
    /// <summary>測試 JP2、PSD 無損往返與高解析度 AV1 同步路徑零封包複製（正反面測試）</summary>
    [TestMethod]
    public void Given_Jp2PsdAndHighResAv1Sync_When_Decoded_Then_MatchesPixelsAndZeroAlloc()
    {
        // Arrange
        Jp2CodecBootstrap.Register(); PsdCodecBootstrap.Register(); Av1CodecBootstrap.Register(); HevcCodecBootstrap.Register();
        var pm = new Pixmap(new PixmapInfo(8, 8, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb), CreateGrayRgba(8, 8, 123));
        var opt = new CodecOptions(Quality: 100);
        _ = Jp2SoftwareImageCodec.Instance.TryEncodePixmap(pm, in opt, out byte[]? jp2, out _);
        byte[] psd = PsdCodec.Encode(pm);
        byte[] jOut = new byte[256], pOut = new byte[256], pkt = new byte[4096];
        using IVideoTrackDecoder av1 = Av1VideoTrackDecoderFactory.Instance.CreateDecoder();
        _ = av1.TryConfigure(new VideoTrackConfig("av01", 800, 512, ReadOnlyMemory<byte>.Empty));
        Span<byte> shortDst = stackalloc byte[32];
        _ = av1.TryDecodeFramePixmapInto(pkt, shortDst, PixelFormat.Rgba8888, 0, out _);

        // Act
        bool jOk = Jp2SoftwareImageCodec.Instance.TryDecodePixmapInto(jp2, jOut, null, 0, out _, out _);
        bool jBad = Jp2SoftwareImageCodec.Instance.TryDecodePixmapInto(jp2.AsSpan(0, 8), jOut, null, 0, out _, out _);
        bool pOk = PsdSoftwareImageCodec.Instance.TryDecodePixmapInto(psd, pOut, null, 0, out _, out _);
        bool pBad = PsdSoftwareImageCodec.Instance.TryDecodePixmapInto(psd.AsSpan(0, 8), pOut, null, 0, out _, out _);
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        bool aBad = av1.TryDecodeFramePixmapInto(pkt, shortDst, PixelFormat.Rgba8888, 0, out _);
        long aAlloc = GC.GetAllocatedBytesForCurrentThread() - b0;

        // Assert
        Assert.IsTrue(jOk && pOk && !jBad && !pBad && !aBad);
        CollectionAssert.AreEqual(pm.Span.ToArray(), jOut);
        CollectionAssert.AreEqual(pm.Span.ToArray(), pOut);
        Assert.AreEqual(0L, aAlloc);
        Assert.AreEqual("hvc1", HevcVideoTrackDecoderFactory.Hvc1Instance.CodecFourCc);
    }

    private static byte[] CreateGrayRgba(int w, int h, byte v)
    {
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { px[i * 4] = v; px[(i * 4) + 1] = v; px[(i * 4) + 2] = v; px[(i * 4) + 3] = 255; }
        return px;
    }
}