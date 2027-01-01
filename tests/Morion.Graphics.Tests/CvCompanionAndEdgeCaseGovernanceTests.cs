using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Exr;
using Morion.Graphics.Codecs.Jp2;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Tiff;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Effects;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.Cuda;
using Morion.Graphics.Hardware.Video;
using Morion.Graphics.Imaging;
using Morion.Graphics.Photo;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 v1.2.0 配合 Morion.Graphics.CV 之擴充算子、邊緣防護、編解碼修正與零配置合約。
/// </summary>
[TestClass]
public sealed class CvCompanionAndEdgeCaseGovernanceTests
{
    /// <summary>測試 TiffSoftwareImageCodec 套用 CodecOptions 且 TiffMultiPageDecoder 單頁解碼維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_ValidTiffAndCodecOptions_When_DecodeViaMultiPageDecoder_Then_HonorsOptionsWithZeroAllocation()
    {
        // Arrange
        byte[] rawPixels = new byte[8 * 8 * 4];
        rawPixels.AsSpan().Fill(180);
        var img = new RgbaImage(8, 8, rawPixels, hasNonOpaqueAlpha: false);
        var rawOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngCompressionLevel: CompressionLevel.NoCompression);
        var defOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngCompressionLevel: CompressionLevel.Optimal);
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryEncode(img, in rawOpt, out byte[]? rawTiff, out _));
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryEncode(img, in defOpt, out byte[]? defTiff, out _));
        byte[] pageDst = new byte[8 * 8 * 4];
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryDecodePixmapInto(defTiff!, pageDst, PixelFormat.Rgba8888, 0, out _, out _));
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryOpenMultiPage(rawTiff!, out IMultiPageImageDecoder? dec, out _));
        using var multiDec = (TiffMultiPageDecoder)dec!;
        _ = multiDec.TryGetPageInfo(0, out _);
        _ = multiDec.TryDecodePagePixmapInto(0, pageDst, out _, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool okInfo = multiDec.TryGetPageInfo(0, out ImageHeaderInfo hdr);
        bool okDec = multiDec.TryDecodePagePixmapInto(0, pageDst, out PixmapInfo pmInfo, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(rawTiff!.Length > defTiff!.Length);
        Assert.AreEqual(1, multiDec.PageCount);
        Assert.IsTrue(okInfo && okDec);
        Assert.AreEqual(8, hdr.Width);
        Assert.AreEqual(8, pmInfo.Height);
        Assert.AreEqual((byte)180, pageDst[0]);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試越界頁碼或釋放後存取 TiffMultiPageDecoder 應安全回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_OutOfRangeOrDisposedTiffDecoder_When_DecodePage_Then_ReturnsFalseSafely()
    {
        // Arrange
        var img = new RgbaImage(4, 4, new byte[4 * 4 * 4], hasNonOpaqueAlpha: false);
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryEncode(img, in opt, out byte[]? tiff, out _));
        Assert.IsTrue(TiffSoftwareImageCodec.Instance.TryOpenMultiPage(tiff!, out IMultiPageImageDecoder? dec, out _));
        var multi = (TiffMultiPageDecoder)dec!;
        byte[] dst = new byte[64];

        // Act
        bool negIdx = multi.TryGetPageInfo(-1, out _);
        bool overIdx = multi.TryDecodePagePixmapInto(5, dst, out _, out _);
        multi.Dispose();
        bool afterDispose = multi.TryDecodePagePixmapInto(0, dst, out _, out _);

        // Assert
        Assert.IsFalse(negIdx || overIdx || afterDispose);
        Assert.AreEqual(0, multi.PageCount);
    }

    /// <summary>測試 ExrSoftwareImageCodec TryEncodeRgba 與 TryEncodeRgbaInto 保留 Straight Alpha 並套用 CodecOptions（正面測試）</summary>
    [TestMethod]
    public void Given_StraightRgbaSemiTransparent_When_ExrTryEncodeRgbaAndDecode_Then_PreservesStraightRgbAndHonorsOptions()
    {
        // Arrange
        const int w = 16, h = 16;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 200;
            rgba[i + 1] = 100;
            rgba[i + 2] = 50;
            rgba[i + 3] = 128;
        }
        var refImg = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: true);
        var rawOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngCompressionLevel: CompressionLevel.NoCompression);
        var zipOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngCompressionLevel: CompressionLevel.Optimal);
        byte[] exrDst = new byte[16384];
        byte[] f32Dst = new byte[w * h * 16];

        // Act
        bool okRaw = ExrSoftwareImageCodec.Instance.TryEncodeRgba(rgba, w, h, in rawOpt, out byte[]? rawExr, out _);
        bool okRef = ExrSoftwareImageCodec.Instance.TryEncode(refImg, in zipOpt, out byte[]? refExr, out _);
        bool okInto = ExrSoftwareImageCodec.Instance.TryEncodeRgbaInto(rgba, w, h, in zipOpt, exrDst, out int written, out _);
        bool okDec = ExrSoftwareImageCodec.Instance.TryDecodePixmapInto(exrDst.AsSpan(0, written), f32Dst, PixelFormat.RgbaF32, 0, out PixmapInfo f32Info, out _);

        // Assert
        Assert.IsTrue(okRaw && okRef && okInto && okDec);
        Assert.IsTrue(rawExr!.Length > written);
        Assert.IsTrue(refExr.AsSpan().SequenceEqual(exrDst.AsSpan(0, written)));
        Assert.AreEqual(PixelFormat.RgbaF32, f32Info.Format);
        ReadOnlySpan<float> px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(f32Dst);
        Assert.IsTrue(Math.Abs(px[3] - (128f / 255f)) < 0.01f);
    }

    /// <summary>測試 ExrSoftwareImageCodec 於非法尺寸或過小目標緩衝區時安全回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_ZeroWidthOrTinyBuffer_When_ExrTryEncodeRgbaInto_Then_ReturnsFalseWithZeroBytesWritten()
    {
        // Arrange
        byte[] rgba = new byte[4 * 4 * 4];
        var zipOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngCompressionLevel: CompressionLevel.Optimal);
        byte[] tinyDst = new byte[8];

        // Act
        bool badDim = ExrSoftwareImageCodec.Instance.TryEncodeRgbaInto(rgba, 0, 4, in zipOpt, tinyDst, out int badW, out _);
        bool badCap = ExrSoftwareImageCodec.Instance.TryEncodeRgbaInto(rgba, 4, 4, in zipOpt, tinyDst, out int badCapW, out _);

        // Assert
        Assert.IsFalse(badDim || badCap);
        Assert.AreEqual(0, badW);
        Assert.AreEqual(0, badCapW);
    }

    /// <summary>測試 AutoWhiteBalance 奇數尺寸 SIMD 與原地操作於暖機後維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_OddDimensionRgbaAndGrayscaleInPlace_When_AutoWhiteBalanceInto_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 19, h = 5;
        byte[] buf1 = new byte[w * h * 4];
        byte[] buf2 = new byte[w * h * 4];
        byte[] gray = new byte[w * h];
        for (int p = 0; p < w * h; p++)
        {
            byte v = (byte)(40 + (p % 140));
            int i = p * 4;
            buf1[i] = v;
            buf1[i + 1] = (byte)(v / 2);
            buf1[i + 2] = (byte)(v / 3);
            buf1[i + 3] = 221;
            buf2[i] = buf1[i];
            buf2[i + 1] = buf1[i + 1];
            buf2[i + 2] = buf1[i + 2];
            buf2[i + 3] = 221;
            gray[p] = v;
        }
        AutoWhiteBalance.SimpleInto(buf1, w, h, 4, 0, buf1, 0, 1f);
        AutoWhiteBalance.SimpleInto(gray, w, h, 1, 0, gray, 0, 1f);
        AutoWhiteBalance.GrayWorldInto(buf2, w, h, 4, 0, buf2, 0, 0.9f);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        AutoWhiteBalance.SimpleInto(buf1, w, h, 4, 0, buf1, 0, 1f);
        AutoWhiteBalance.SimpleInto(gray, w, h, 1, 0, gray, 0, 1f);
        AutoWhiteBalance.GrayWorldInto(buf2, w, h, 4, 0, buf2, 0, 0.9f);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual((byte)221, buf1[3]);
        Assert.AreEqual((byte)221, buf2[3]);
    }

    /// <summary>測試 AutoWhiteBalance 位移部分重疊緩衝區應拋出 ArgumentException（反面測試）</summary>
    [TestMethod]
    public void Given_ShiftedOverlappingSpan_When_AutoWhiteBalanceSimpleInto_Then_ThrowsArgumentException()
    {
        // Arrange
        byte[] shared = new byte[16 * 16 * 4 + 16];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() =>
            AutoWhiteBalance.SimpleInto(shared.AsSpan(0, 16 * 16 * 4), 16, 16, 4, 0, shared.AsSpan(4, 16 * 16 * 4), 0));
    }

    /// <summary>測試 AutoWhiteBalance 傳入 NaN 強度參數應拋出 ArgumentOutOfRangeException（反面測試）</summary>
    [TestMethod]
    public void Given_NaNStrength_When_AutoWhiteBalanceGrayWorldInto_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buf = new byte[64];

        // Act & Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            AutoWhiteBalance.GrayWorldInto(buf, 4, 4, 4, 0, buf, 0, float.NaN));
    }

    /// <summary>測試 PhotoFilters.GuidedFilterInto 來源與目標重疊時應拋出 ArgumentException（反面測試）</summary>
    [TestMethod]
    public void Given_OverlappingSourceAndDestination_When_GuidedFilterInto_Then_ThrowsArgumentException()
    {
        // Arrange
        byte[] shared = new byte[8 * 8 * 3];
        byte[] guide = new byte[8 * 8 * 3];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() =>
            PhotoFilters.GuidedFilterInto(guide, 3, 24, shared, 3, 24, shared, 24, 8, 8));
    }

    /// <summary>測試 PhotoFilters.GuidedFilterInto 傳入 NaN 正則化參數應拋出 ArgumentOutOfRangeException（反面測試）</summary>
    [TestMethod]
    public void Given_NaNEpsilon_When_GuidedFilterInto_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] src = new byte[48];
        byte[] dst = new byte[48];
        byte[] guide = new byte[48];

        // Act & Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            PhotoFilters.GuidedFilterInto(guide, 3, 12, src, 3, 12, dst, 12, 4, 4, 1, double.NaN));
    }

    /// <summary>測試 YuvPixelConverter NV12 與 I420 搭配 Bgr888 轉換於暖機後維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_Bgr888AndNv12I420Matrices_When_YuvPixelConverterConverts_Then_RoundTripsWithZeroAllocation()
    {
        // Arrange
        const int w = 18, h = 6;
        var bgrInfo = new PixmapInfo(w, h, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] bgr = new byte[w * h * 3];
        bgr.AsSpan().Fill(128);
        byte[] y = new byte[w * h];
        byte[] uv = new byte[w * (h / 2)];
        byte[] u = new byte[(w / 2) * (h / 2)];
        byte[] v = new byte[(w / 2) * (h / 2)];
        byte[] outBgr = new byte[w * h * 3];
        _ = YuvPixelConverter.TryConvertPackedToYuv420Into(bgr, in bgrInfo, 0, y, w, uv, w, [], 0, YuvPixelFormat.Nv12, YuvColorMatrix.Bt709Full);
        _ = YuvPixelConverter.TryConvertToPackedInto(y, w, uv, w, [], 0, YuvPixelFormat.Nv12, outBgr, in bgrInfo, 0, YuvColorMatrix.Bt709Full);
        _ = YuvPixelConverter.TryConvertPackedToYuv420Into(bgr, in bgrInfo, 0, y, w, u, w / 2, v, w / 2, YuvPixelFormat.I420, YuvColorMatrix.Bt601Limited);
        _ = YuvPixelConverter.TryConvertToPackedInto(y, w, u, w / 2, v, w / 2, YuvPixelFormat.I420, outBgr, in bgrInfo, 0, YuvColorMatrix.Bt601Limited);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool okNvEnc = YuvPixelConverter.TryConvertPackedToYuv420Into(bgr, in bgrInfo, 0, y, w, uv, w, [], 0, YuvPixelFormat.Nv12, YuvColorMatrix.Bt709Limited);
        bool okNvDec = YuvPixelConverter.TryConvertToPackedInto(y, w, uv, w, [], 0, YuvPixelFormat.Nv12, outBgr, in bgrInfo, 0, YuvColorMatrix.Bt709Limited);
        bool okI420Enc = YuvPixelConverter.TryConvertPackedToYuv420Into(bgr, in bgrInfo, 0, y, w, u, w / 2, v, w / 2, YuvPixelFormat.I420, YuvColorMatrix.Bt601Full);
        bool okI420Dec = YuvPixelConverter.TryConvertToPackedInto(y, w, u, w / 2, v, w / 2, YuvPixelFormat.I420, outBgr, in bgrInfo, 0, YuvColorMatrix.Bt601Full);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(okNvEnc && okNvDec && okI420Enc && okI420Dec);
        Assert.IsTrue(Math.Abs(outBgr[0] - 128) <= 4);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試 YuvPixelConverter 於來源平面與目標重疊時回傳 false 且維持 0 B 配置（反面測試）</summary>
    [TestMethod]
    public void Given_OverlappingYAndDestination_When_YuvPixelConverterConverts_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        const int w = 8, h = 4;
        var bgrInfo = new PixmapInfo(w, h, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] shared = new byte[w * h * 3];
        byte[] uv = new byte[w * (h / 2)];
        _ = YuvPixelConverter.TryConvertToPackedInto(shared.AsSpan(0, w * h), w, uv, w, [], 0, YuvPixelFormat.Nv12, shared, in bgrInfo, 0);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = YuvPixelConverter.TryConvertToPackedInto(shared.AsSpan(0, w * h), w, uv, w, [], 0, YuvPixelFormat.Nv12, shared, in bgrInfo, 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試 JXL VarDCT TryEncodePixmapInto 與 BayerDemosaic Bgr888 於暖機後維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_PreallocatedBuffers_When_JxlEncodeIntoAndBayerDemosaicInto_Then_AllocatesZeroBytes()
    {
        // Arrange
        JxlCodecBootstrap.RegisterIfUnset();
        var pmInfo = new PixmapInfo(16, 16, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] srcRgba = new byte[16 * 16 * 4];
        srcRgba.AsSpan().Fill(200);
        byte[] jxlDst = new byte[4096];
        var swLossy = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);
        _ = ImageCodec.TryEncodePixmapInto(srcRgba, in pmInfo, ImageFormat.Jxl, jxlDst, in swLossy, out _, out _);
        byte[] cfa = new byte[16 * 16];
        cfa.AsSpan().Fill(140);
        var demInfo = new PixmapInfo(16, 16, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] demDst = new byte[16 * 16 * 3];
        BayerDemosaic.DemosaicInto(cfa, 16, 16, 16, demDst, in demInfo, BayerCfaPattern.Rggb, BayerDemosaicAlgorithm.MalvarHeCutler5x5, 48);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool jxlOk = ImageCodec.TryEncodePixmapInto(srcRgba, in pmInfo, ImageFormat.Jxl, jxlDst, in swLossy, out int jxlBytes, out _);
        BayerDemosaic.DemosaicInto(cfa, 16, 16, 16, demDst, in demInfo, BayerCfaPattern.Rggb, BayerDemosaicAlgorithm.MalvarHeCutler5x5, 48);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(jxlOk && jxlBytes > 0);
        Assert.AreEqual(0L, allocated);
        Assert.IsTrue(Math.Abs(demDst[0] - 140) <= 2);
    }

    /// <summary>測試 BayerDemosaic.DemosaicInto 於來源與目標重疊時拋出 InvalidOperationException（反面測試）</summary>
    [TestMethod]
    public void Given_OverlappingCfaAndDestination_When_BayerDemosaicInto_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        byte[] shared = new byte[8 * 8 * 3];
        var demInfo = new PixmapInfo(8, 8, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);

        // Act & Assert
        Assert.ThrowsException<InvalidOperationException>(() =>
            BayerDemosaic.DemosaicInto(shared.AsSpan(0, 64), 8, 8, 8, shared, in demInfo, BayerCfaPattern.Rggb));
    }

    /// <summary>測試 Jp2SoftwareImageCodec 池化編碼支援 Bgr888 有損與無損往返（正面測試）</summary>
    [TestMethod]
    public void Given_Bgr888Pixmap_When_Jp2EncodeLossyAndLosslessInto_Then_RoundTripsCleanly()
    {
        // Arrange
        Jp2CodecBootstrap.RegisterIfUnset();
        var bgrInfo = new PixmapInfo(8, 8, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] bgr = new byte[8 * 8 * 3];
        bgr.AsSpan().Fill(160);
        var lossy = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);
        var lossless = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] dstLossy = new byte[4096];
        byte[] dstLossless = new byte[4096];
        byte[] decBgr = new byte[8 * 8 * 3];

        // Act
        bool okLossy = Jp2SoftwareImageCodec.Instance.TryEncodePixmapInto(bgr, in bgrInfo, 24, in lossy, dstLossy, out int lenLossy, out _);
        bool okLossless = Jp2SoftwareImageCodec.Instance.TryEncodePixmapInto(bgr, in bgrInfo, 24, in lossless, dstLossless, out int lenLossless, out _);
        bool okDec = Jp2SoftwareImageCodec.Instance.TryDecodePixmapInto(dstLossless.AsSpan(0, lenLossless), decBgr, PixelFormat.Bgr888, 24, out PixmapInfo decInfo, out _);

        // Assert
        Assert.IsTrue(okLossy && lenLossy > 0);
        Assert.IsTrue(okLossless && lenLossless > 0);
        Assert.IsTrue(okDec);
        Assert.AreEqual(PixelFormat.Bgr888, decInfo.Format);
        Assert.AreEqual((byte)160, decBgr[0]);
    }

    /// <summary>測試 Jp2SoftwareImageCodec 於目標緩衝區不足時安全回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_TinyDestination_When_Jp2TryEncodePixmapInto_Then_ReturnsFalseWithZeroBytesWritten()
    {
        // Arrange
        var bgrInfo = new PixmapInfo(8, 8, PixelFormat.Bgr888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] bgr = new byte[8 * 8 * 3];
        var lossless = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] tinyDst = new byte[4];

        // Act
        bool ok = Jp2SoftwareImageCodec.Instance.TryEncodePixmapInto(bgr, in bgrInfo, 24, in lossless, tinyDst, out int written, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, written);
    }

    /// <summary>測試 DataMatrixEncoder.TryEncodeInto C40 與 Base256 模式於暖機後維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_ValidPayloads_When_DataMatrixTryEncodeIntoC40AndBase256_Then_WritesModulesWithZeroAllocation()
    {
        // Arrange
        byte[] dmDst = new byte[48 * 48];
        _ = DataMatrixEncoder.TryEncodeInto("MORION120", dmDst, out _, out _, DataMatrixEncodingMode.C40);
        _ = DataMatrixEncoder.TryEncodeInto("cv-bin-01", dmDst, out _, out _, DataMatrixEncodingMode.Base256);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool okC40 = DataMatrixEncoder.TryEncodeInto("MORION120", dmDst, out int r1, out int c1, DataMatrixEncodingMode.C40);
        bool okB256 = DataMatrixEncoder.TryEncodeInto("cv-bin-01", dmDst, out int r2, out int c2, DataMatrixEncodingMode.Base256);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(okC40 && r1 >= 10 && c1 >= 10);
        Assert.IsTrue(okB256 && r2 >= 10 && c2 >= 10);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試 DataMatrixEncoder.TryEncodeInto 於緩衝區過小或非法模式時回傳 false 且 0 B 配置（反面測試）</summary>
    [TestMethod]
    public void Given_TinyBufferOrInvalidMode_When_DataMatrixTryEncodeInto_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        byte[] tiny = new byte[4];
        byte[] full = new byte[48 * 48];
        _ = DataMatrixEncoder.TryEncodeInto("MORION", tiny, out _, out _, DataMatrixEncodingMode.Ascii);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool okTiny = DataMatrixEncoder.TryEncodeInto("MORION", tiny, out int r1, out _, DataMatrixEncodingMode.Ascii);
        bool okMode = DataMatrixEncoder.TryEncodeInto("MORION", full, out int r2, out _, (DataMatrixEncodingMode)99);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(okTiny || okMode);
        Assert.AreEqual(0, r1);
        Assert.AreEqual(0, r2);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試 D3D11/D3D12 AV1、MediaFoundation 與 CUDA 硬體影音工廠合約屬性（正面測試）</summary>
    [TestMethod]
    public void Given_SupportedFourCc_When_CreatingHardwareVideoFactories_Then_ExposesExpectedMetadata()
    {
        // Arrange & Act
        var cudaEnc = new CudaHardwareVideoEncoderFactory("avc1");

        // Assert
        Assert.AreEqual("avc1", cudaEnc.CodecFourCc);
        Assert.IsTrue(cudaEnc.IsHardwareAccelerated);
        if (OperatingSystem.IsWindows())
        {
            var wmfDec = new WindowsMediaFoundationVideoDecoderFactory("avc1");
            var wmfEnc = new WindowsMediaFoundationVideoEncoderFactory("avc1", isHardwareAccelerated: true);
            Assert.IsNotNull(D3D11Av1VideoTrackDecoderFactory.Instance);
            Assert.IsNotNull(D3D12Av1VideoTrackDecoderFactory.Instance);
            Assert.AreEqual("avc1", wmfDec.CodecFourCc);
            Assert.AreEqual("avc1", wmfEnc.CodecFourCc);
            Assert.IsTrue(wmfEnc.IsHardwareAccelerated);
        }
    }

    /// <summary>測試 CudaHardwareVideoEncoderFactory 傳入不支援 FourCC 應拋出 NotSupportedException（反面測試）</summary>
    [TestMethod]
    public void Given_UnsupportedFourCc_When_ConstructingCudaHardwareVideoEncoderFactory_Then_ThrowsNotSupportedException()
    {
        // Act & Assert
        Assert.ThrowsException<NotSupportedException>(() => _ = new CudaHardwareVideoEncoderFactory("bad0"));
    }
}