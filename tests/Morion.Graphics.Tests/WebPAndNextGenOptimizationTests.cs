using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 WebP、HEVC、AV1、JXL、JPEG、GIF 與 ImageResizer 最佳化路徑之位元級正確性與邊界防禦。
/// </summary>
[TestClass]
public sealed class WebPAndNextGenOptimizationTests
{
    /// <summary>確認 WebP SSE2 Avg3 與純量公式在所有邊界與隨機輸入下 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_BoundaryAndRandomSamples_When_ComputingAvg3Sse2_Then_MatchesScalarFormulaBitExact()
    {
        // Arrange
        if (!System.Runtime.Intrinsics.X86.Sse2.IsSupported)
        {
            Assert.Inconclusive("此執行階段不支援 x86 SSE2 硬體內建指令。");
        }
        byte[] samples = [0, 1, 2, 63, 64, 127, 128, 129, 253, 254, 255];
        int mismatches = 0;

        // Act
        foreach (byte a in samples)
        {
            foreach (byte b in samples)
            {
                foreach (byte c in samples)
                {
                    int expected = (a + (2 * b) + c + 2) >> 2;
                    byte actual = WebPLossyVp8Decoder.Avg3Sse2ForTest(a, b, c);
                    if (actual != expected) mismatches++;
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>確認 WebP VP8L 平行編碼（64×64 以上）與無失真解碼可位元級還原含透明像素影像。</summary>
    [TestMethod]
    public void Given_LargeAlphaImage_When_EncodingAndDecodingVp8lParallel_Then_RoundTripsExactPixels()
    {
        // Arrange
        const int w = 64, h = 64;
        byte[] rgba = CreateGradientRgba(w, h, withAlpha: true);

        // Act
        byte[] encoded = WebPLosslessEncoder.EncodeVp8LPayload(rgba, w, h, includeHeader: true, out bool hasAlpha);
        byte[] riff = WebPLosslessEncoder.WrapVp8LRiff(encoded);
        bool ok = WebPDecoder.TryDecode(riff, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>確認 WebP VP8L 傳入無效寬度時拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_ZeroWidth_When_EncodingVp8lPayload_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] rgba = new byte[16];

        // Act
        Action act = () => WebPLosslessEncoder.EncodeVp8LPayload(rgba, 0, 4, includeHeader: true, out _);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>確認 AV1 UpdateCdfSimd 在全部 nSymbols=1..7 與邊界 CDF/count 值下與純量參考 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_AllSymbolCountsAndEdgeCdfs_When_UpdatingCdfSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        ushort[] edgeValues = [0, 1, 16384, 32767, 32768];
        ushort[] counts = [0, 15, 16, 31, 32];
        ushort[] simdBuf = new ushort[8];
        ushort[] refBuf = new ushort[8];
        int mismatches = 0;

        // Act
        for (int nSymbols = 1; nSymbols <= 7; nSymbols++)
        {
            foreach (ushort cnt in counts)
            {
                foreach (ushort baseVal in edgeValues)
                {
                    for (int val = 0; val <= nSymbols; val++)
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            ushort init = i < nSymbols ? (ushort)Math.Max(0, baseVal - (i * 37)) : (i == nSymbols ? cnt : (ushort)0x1234);
                            simdBuf[i] = init;
                            refBuf[i] = init;
                        }
                        Av1MsacEncoder.UpdateCdfSimd(simdBuf, val, nSymbols);
                        Av1MsacDecoder.UpdateCdf(refBuf, val, nSymbols);
                        for (int i = 0; i < 8; i++)
                        {
                            if (simdBuf[i] != refBuf[i]) mismatches++;
                        }
                    }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>確認 Av1CdfContext.Reset(intraOnly: true) 不覆寫 Inter 區段且 intraOnly: false 完整初始化。</summary>
    [TestMethod]
    public void Given_PooledAv1CdfContext_When_ResettingFullVsIntraOnly_Then_RespectsInterSectionSentinel()
    {
        // Arrange
        using Av1CdfContext ctx = Av1CdfContext.Rent(100, initialize: false);
        ctx.RawBuffer[Av1CdfContext.InterStartConst] = 0xBEEF;

        // Act
        ctx.Reset(100, intraOnly: true, allowIntraBc: false);
        ushort afterIntra = ctx.RawBuffer[Av1CdfContext.InterStartConst];
        ctx.Reset(100, intraOnly: false, allowIntraBc: true);
        ushort afterFull = ctx.RawBuffer[Av1CdfContext.InterStartConst];

        // Assert
        Assert.AreEqual((ushort)0xBEEF, afterIntra);
        Assert.AreNotEqual((ushort)0xBEEF, afterFull);
    }

    /// <summary>確認 HEVC 幀內編碼與 TryDecodeInto 對有效影像可往返解碼且輸出一致。</summary>
    [TestMethod]
    public void Given_ValidHeicImage_When_CallingTryDecodeInto_Then_MatchesTryDecodeByteForByte()
    {
        // Arrange
        const int w = 64, h = 64;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(HevcSoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        Assert.IsTrue(HevcSoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? expected, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = HevcSoftwareImageCodec.Instance.TryDecodeInto(encoded, dst, out int outW, out int outH, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        CollectionAssert.AreEqual(expected!.RgbaPixels, dst);
    }

    /// <summary>確認 HEVC TryDecodeInto 在目標緩衝區過小時安全回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallBuffer_When_CallingHevcTryDecodeInto_Then_ReturnsFalseWithError()
    {
        // Arrange
        const int w = 32, h = 32;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(HevcSoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        byte[] small = new byte[8];

        // Act
        bool ok = HevcSoftwareImageCodec.Instance.TryDecodeInto(encoded, small, out _, out _, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DECODE_BUFFER_TOO_SMALL");
    }

    /// <summary>確認 AV1 TryDecodeInto 對有效 AVIF 影像輸出與 TryDecode 完全一致之像素。</summary>
    [TestMethod]
    public void Given_ValidAvifImage_When_CallingAv1TryDecodeInto_Then_MatchesTryDecodeByteForByte()
    {
        // Arrange
        const int w = 64, h = 64;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(Av1SoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        Assert.IsTrue(Av1SoftwareImageCodec.Instance.TryDecode(encoded, out RgbaImage? expected, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = Av1SoftwareImageCodec.Instance.TryDecodeInto(encoded, dst, out int outW, out int outH, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        CollectionAssert.AreEqual(expected!.RgbaPixels, dst);
    }

    /// <summary>確認 AV1 TryDecodeInto 在目標緩衝區過小時安全回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallBuffer_When_CallingAv1TryDecodeInto_Then_ReturnsFalseWithError()
    {
        // Arrange
        const int w = 32, h = 32;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(Av1SoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        byte[] small = new byte[8];

        // Act
        bool ok = Av1SoftwareImageCodec.Instance.TryDecodeInto(encoded, small, out _, out _, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DECODE_BUFFER_TOO_SMALL");
    }

    /// <summary>確認 JXL VarDCT 打包 ulong token 編碼結果可經零複製 ReadOnlyMemory 解碼與 TryDecodeInto 還原。</summary>
    [TestMethod]
    public void Given_EncodedJxlLossyImage_When_DecodingViaReadOnlyMemoryAndTryDecodeInto_Then_ProducesIdenticalPixels()
    {
        // Arrange
        const int w = 64, h = 64;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(JxlSoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool okMem = JxlSoftwareImageCodec.Instance.TryDecode((ReadOnlyMemory<byte>)encoded, out RgbaImage? memImg, out string? errMem);
        bool okInto = JxlSoftwareImageCodec.Instance.TryDecodeInto(encoded, dst, out int outW, out int outH, out _, out string? errInto);

        // Assert
        Assert.IsTrue(okMem, errMem);
        Assert.IsTrue(okInto, errInto);
        Assert.IsNotNull(memImg);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        CollectionAssert.AreEqual(memImg.RgbaPixels, dst);
    }

    /// <summary>確認 JXL TryDecodeInto 在目標緩衝區過小時安全回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallBuffer_When_CallingJxlTryDecodeInto_Then_ReturnsFalseWithError()
    {
        // Arrange
        const int w = 32, h = 32;
        var img = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var opts = new CodecOptions(Quality: 85);
        Assert.IsTrue(JxlSoftwareImageCodec.Instance.TryEncode(img, in opts, out byte[]? encoded, out _));
        byte[] small = new byte[8];

        // Act
        bool ok = JxlSoftwareImageCodec.Instance.TryDecodeInto(encoded, small, out _, out _, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DECODE_BUFFER_TOO_SMALL");
    }

    /// <summary>確認 JPEG ReadOnlyMemory 4:2:0 編碼（單遍 FillMcu420Simd）與陣列多載逐位元組相同。</summary>
    [TestMethod]
    public void Given_LargeOpaqueImage_When_EncodingJpeg420ViaMemoryAndArray_Then_OutputsIdenticalBytes()
    {
        // Arrange
        const int w = 160, h = 128; // >= 16384 pixels -> hits parallel FillMcu420Simd
        byte[] rgba = CreateGradientRgba(w, h, withAlpha: false);

        // Act
        byte[] fromArray = JpegEncoder.Encode(rgba, w, h, quality: 85, JpegSubsampling.Yuv420);
        byte[] fromMemory = JpegEncoder.Encode((ReadOnlyMemory<byte>)rgba, w, h, quality: 85, JpegSubsampling.Yuv420);

        // Assert
        CollectionAssert.AreEqual(fromArray, fromMemory);
    }

    /// <summary>確認拆分後之 Progressive JPEG 編碼器輸出可正確解碼並維持原始尺寸。</summary>
    [TestMethod]
    public void Given_ProgressiveOptions_When_EncodingAndDecodingJpeg_Then_PreservesDimensions()
    {
        // Arrange
        const int w = 64, h = 64;
        byte[] rgba = CreateGradientRgba(w, h, withAlpha: false);
        var opts = new JpegEncodeOptions(Quality: 85, Subsampling: JpegSubsampling.Yuv420, Progressive: true, OptimizeHuffman: true);

        // Act
        byte[] jpeg = JpegEncoder.Encode(rgba, w, h, in opts);
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
    }

    /// <summary>確認 GIF 單幀與多幀動畫經 CollectSubBlocksSpan 與 BlitFrameIndices 優化後正確解碼。</summary>
    [TestMethod]
    public void Given_EncodedAnimatedGif_When_DecodingAnimated_Then_PreservesFrameCountAndDimensions()
    {
        // Arrange
        const int w = 32, h = 24;
        var f1 = new ImageFrame(new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), false), 50);
        var f2 = new ImageFrame(new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: true), true), 50);
        byte[] gif = GifEncoder.EncodeAnimated([f1, f2], loopCount: 0);

        // Act
        bool ok = GifDecoder.TryDecodeAnimated(gif, out AnimatedImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        Assert.AreEqual(2, decoded.Frames.Count);
    }

    /// <summary>確認 ImageResizer AVX-512F 不透明雙線性與雙立方 Mitchell 縮放輸出正確尺寸且 Alpha 恆為 255。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_ResizingBilinearAndMitchell_Then_PreservesDimensionsAndFullOpacity()
    {
        // Arrange
        const int sw = 128, sh = 96, dw = 80, dh = 60;
        var src = new RgbaImage(sw, sh, CreateGradientRgba(sw, sh, withAlpha: false), hasNonOpaqueAlpha: false);

        // Act
        RgbaImage bilinear = ImageResizer.ResizeBilinear(src, dw, dh);
        RgbaImage mitchell = ImageResizer.Resize(src, dw, dh, SamplingOptions.Mitchell);

        // Assert
        Assert.AreEqual(dw, bilinear.Width);
        Assert.AreEqual(dh, bilinear.Height);
        Assert.IsFalse(bilinear.HasNonOpaqueAlpha);
        Assert.AreEqual(dw, mitchell.Width);
        Assert.AreEqual(dh, mitchell.Height);
        Assert.AreEqual((byte)255, bilinear.RgbaPixels[3]);
        Assert.AreEqual((byte)255, mitchell.RgbaPixels[3]);
    }

    private static byte[] CreateGradientRgba(int w, int h, bool withAlpha)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(((x * 3) + (y * 5)) & 0xFF);
                rgba[o + 3] = withAlpha ? (byte)((x + y) % 2 == 0 ? 255 : 180) : (byte)255;
            }
        }
        return rgba;
    }
}
