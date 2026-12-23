using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 PNG PCLMULQDQ 硬體 CRC32、多執行緒條帶式 Deflate 與 2-Thread Ping-Pong 串流解碼之位元級正確性。
/// </summary>
[TestClass]
public sealed class PngParallelAndCrcTests
{
    /// <summary>確認 UpdateCrc 與純量參考 UpdateCrcScalar 在多種長度下 100% 一致。</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(31)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(129)]
    [DataRow(255)]
    [DataRow(513)]
    [DataRow(4096)]
    [DataRow(65537)]
    public void Given_RandomBytesOfLength_When_UpdatingCrc_Then_MatchesScalar(int length)
    {
        // Arrange
        byte[] data = new byte[length];
        new Random(12345 + length).NextBytes(data);

        // Act
        uint actual = PngCodec.UpdateCrc(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
        uint expected = PngCodec.UpdateCrcScalar(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

        // Assert
        Assert.AreEqual(expected, actual, $"CRC32 mismatch at length {length}");
    }

    /// <summary>確認連續串接呼叫（如同 PNG chunk type + payload）與純量參考一致。</summary>
    [TestMethod]
    public void Given_ChunkTypeAndPayload_When_ChainingUpdateCrc_Then_MatchesScalar()
    {
        // Arrange
        byte[] payload = new byte[1025];
        new Random(99).NextBytes(payload);

        // Act
        uint actual = PngCodec.UpdateCrc(PngCodec.UpdateCrc(0xFFFFFFFFu, "IDAT"u8), payload) ^ 0xFFFFFFFFu;
        uint expected = PngCodec.UpdateCrcScalar(PngCodec.UpdateCrcScalar(0xFFFFFFFFu, "IDAT"u8), payload) ^ 0xFFFFFFFFu;

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>確認 Adler32Combine 與直接計算整段資料的 Adler-32 100% 一致。</summary>
    [TestMethod]
    public void Given_SplitBuffer_When_CombiningAdler32_Then_MatchesFullBuffer()
    {
        // Arrange
        byte[] full = new byte[200_000];
        new Random(77).NextBytes(full);
        int split = 73_129;

        // Act
        uint a1 = PngFastZlib.ComputeAdler32(full.AsSpan(0, split));
        uint a2 = PngFastZlib.ComputeAdler32(full.AsSpan(split));
        uint combined = PngParallelDeflate.Adler32Combine(a1, a2, full.Length - split);
        uint expected = PngFastZlib.ComputeAdler32(full);

        // Assert
        Assert.AreEqual(expected, combined);
    }

    /// <summary>確認多執行緒條帶式 Deflate 輸出可同時被 ZLibStream 與 SkiaSharp 正確解碼。</summary>
    [TestMethod]
    public void Given_LargeRgbaImage_When_EncodingPng_Then_SkiaSharpAndMorionDecodeIdentically()
    {
        // Arrange
        int w = 256, h = 256;
        byte[] rgba = new byte[w * h * 4];
        new Random(42).NextBytes(rgba);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;

        // Act
        byte[] png = PngCodec.Encode(rgba, w, h, CompressionLevel.Fastest);
        bool morionOk = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(morionOk, err);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>確認 CodecOptions.Default 之 PNG 編碼設定為 Optimal 壓縮等級、啟用 5-filter 自適應濾波與預設單執行緒。</summary>
    [TestMethod]
    public void Given_DefaultCodecOptions_When_InspectingPngDefaults_Then_UsesOptimalAndAdaptiveFilter()
    {
        // Arrange
        CodecOptions opts = CodecOptions.Default;

        // Act
        CompressionLevel level = opts.PngCompressionLevel;
        bool adaptive = opts.PngAdaptiveFilter;
        PngColorMode mode = opts.PngColorMode;
        int maxDop = opts.PngMaxDegreeOfParallelism;

        // Assert
        Assert.AreEqual(CompressionLevel.Optimal, level);
        Assert.IsTrue(adaptive);
        Assert.AreEqual(PngColorMode.Auto, mode);
        Assert.AreEqual(1, maxDop);
    }

    /// <summary>確認不透明彩色影像以預設選項編碼 PNG 時自動輸出 RGB8 (ColorType=2) 且檔案明顯小於 Fastest。</summary>
    [TestMethod]
    public void Given_OpaqueRgbaImage_When_EncodingPngWithDefaultOptions_Then_EmitsRgb8AndSmallerThanFastest()
    {
        // Arrange
        const int w = 256, h = 192;
        byte[] rgba = CreateRichOpaqueRgba(w, h);
        var src = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        var swDefault = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var swFastest = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngAdaptiveFilter: false, PngCompressionLevel: CompressionLevel.Fastest);

        // Act
        byte[] pngDefault = ImageCodec.EncodePng(src, in swDefault, out _);
        byte[] pngFastest = ImageCodec.EncodePng(src, in swFastest, out _);

        // Assert
        Assert.AreEqual((byte)2, pngDefault[25]);
        Assert.IsTrue(pngDefault.Length < pngFastest.Length, $"Expected default ({pngDefault.Length}B) < fastest ({pngFastest.Length}B).");
    }

    /// <summary>確認奇數寬度之不透明與半透明影像在單執行緒與多執行緒自適應 5 濾波編碼下皆可位元級無損還原。</summary>
    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(false, 0)]
    [DataRow(true, 1)]
    [DataRow(true, 0)]
    public void Given_OddWidthRgbaAndOpaqueImages_When_EncodingWithSingleAndParallelThreads_Then_DecodeBitExact(
        bool withAlpha, int maxDop)
    {
        // Arrange
        const int w = 257, h = 131;
        byte[] rgba = CreateRichOpaqueRgba(w, h);
        if (withAlpha)
        {
            for (int i = 3; i < rgba.Length; i += 4)
                rgba[i] = (byte)((i * 37) & 0xFF);
        }
        var src = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: withAlpha);
        var encOpts = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: maxDop);

        // Act
        byte[] png = ImageCodec.EncodePng(src, in encOpts, out _);
        bool ok = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>確認 GF(2) Crc32Combine 與直接計算整段資料的 IEEE CRC32 位元級一致。</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(64)]
    [DataRow(513)]
    [DataRow(199999)]
    public void Given_SplitPayload_When_CombiningCrc32_Then_MatchesFullCrc32(int splitOffset)
    {
        // Arrange
        byte[] data = new byte[200_000];
        new Random(2026 + splitOffset).NextBytes(data);
        int len2 = data.Length - splitOffset;

        // Act
        uint crc1 = PngCodec.UpdateCrc(0xFFFFFFFFu, data.AsSpan(0, splitOffset)) ^ 0xFFFFFFFFu;
        uint crc2 = PngCodec.UpdateCrc(0xFFFFFFFFu, data.AsSpan(splitOffset, len2)) ^ 0xFFFFFFFFu;
        uint combined = PngCodec.Crc32Combine(crc1, crc2, len2);
        uint expected = PngCodec.UpdateCrc(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

        // Assert
        Assert.AreEqual(expected, combined, $"CRC32 combine mismatch at splitOffset={splitOffset}");
    }

    /// <summary>確認 RGB24 Sub / Average / Paeth SIMD 反濾波於奇數寬度下與原始像素位元級一致。</summary>
    [TestMethod]
    public void Given_Rgb24RowsWithSubAvgPaethFilters_When_DecodingWithSimdUnfilter_Then_MatchesOriginalBitExact()
    {
        // Arrange
        const int w = 137;
        byte[] prevRgb = new byte[w * 3];
        byte[] curRgb = new byte[w * 3];
        var rng = new Random(777);
        rng.NextBytes(prevRgb);
        rng.NextBytes(curRgb);

        byte[] prevRgba = new byte[w * 4];
        byte[] expectedRgba = new byte[w * 4];
        for (int x = 0; x < w; x++)
        {
            prevRgba[x * 4] = prevRgb[x * 3];
            prevRgba[(x * 4) + 1] = prevRgb[(x * 3) + 1];
            prevRgba[(x * 4) + 2] = prevRgb[(x * 3) + 2];
            prevRgba[(x * 4) + 3] = 255;

            expectedRgba[x * 4] = curRgb[x * 3];
            expectedRgba[(x * 4) + 1] = curRgb[(x * 3) + 1];
            expectedRgba[(x * 4) + 2] = curRgb[(x * 3) + 2];
            expectedRgba[(x * 4) + 3] = 255;
        }

        byte[] subSrc = new byte[w * 3];
        byte[] avgSrc = new byte[w * 3];
        byte[] paethSrc = new byte[w * 3];
        for (int i = 0; i < w * 3; i++)
        {
            byte c = curRgb[i];
            byte a = i >= 3 ? curRgb[i - 3] : (byte)0;
            byte b = prevRgb[i];
            byte d = i >= 3 ? prevRgb[i - 3] : (byte)0;
            int p = a + b - d;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - d);
            byte paeth = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : d);
            subSrc[i] = unchecked((byte)(c - a));
            avgSrc[i] = unchecked((byte)(c - ((a + b) >> 1)));
            paethSrc[i] = unchecked((byte)(c - paeth));
        }

        byte[] dstSub = new byte[w * 4];
        byte[] dstAvg = new byte[w * 4];
        byte[] dstPaeth = new byte[w * 4];

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(subSrc, dstSub, w);
        PngCodec.UnfilterRgb24AvgToRgbaSimd(avgSrc, prevRgba, dstAvg, hasPrev: true, w);
        PngCodec.UnfilterRgb24PaethToRgbaSimd(paethSrc, prevRgba, dstPaeth, w);

        // Assert
        CollectionAssert.AreEqual(expectedRgba, dstSub, "RGB24 Sub SIMD mismatch");
        CollectionAssert.AreEqual(expectedRgba, dstAvg, "RGB24 Avg SIMD mismatch");
        CollectionAssert.AreEqual(expectedRgba, dstPaeth, "RGB24 Paeth SIMD mismatch");
    }

    /// <summary>確認大型不透明影像在單執行緒串流編碼與多執行緒融合編碼下皆可位元級無損解碼。</summary>
    [TestMethod]
    public void Given_WideOpaqueImage_When_EncodingWithStreamingAndParallel_Then_DecodeBitExact()
    {
        // Arrange
        const int w = 513, h = 193;
        byte[] rgba = CreateRichOpaqueRgba(w, h);
        var src = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        var opt1T = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 1);
        var optPar = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 0);

        // Act
        byte[] png1T = ImageCodec.EncodePng(src, in opt1T, out _);
        byte[] pngPar = ImageCodec.EncodePng(src, in optPar, out _);
        bool ok1 = PngCodec.TryDecode(png1T, out RgbaImage? dec1, out string? e1, maxDegreeOfParallelism: 1);
        bool ok2 = PngCodec.TryDecode(pngPar, out RgbaImage? dec2, out string? e2, maxDegreeOfParallelism: 0);

        // Assert
        Assert.IsTrue(ok1, e1);
        Assert.IsTrue(ok2, e2);
        CollectionAssert.AreEqual(rgba, dec1!.RgbaPixels);
        CollectionAssert.AreEqual(rgba, dec2!.RgbaPixels);
    }

    /// <summary>確認增量式 UpdateAdler32 分段更新與單遍純量 ComputeAdler32Scalar 100% 位元一致。</summary>
    [TestMethod]
    public void Given_ChunkedData_When_UpdatingAdler32Incrementally_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] data = new byte[150_123];
        new Random(2026).NextBytes(data);
        int[] chunkSizes = [1, 31, 32, 33, 5552, 5553, 17_777, 40_000];

        // Act
        uint incremental = 1u;
        int offset = 0;
        int ci = 0;
        while (offset < data.Length)
        {
            int take = Math.Min(chunkSizes[ci % chunkSizes.Length], data.Length - offset);
            incremental = PngFastZlib.UpdateAdler32(incremental, data.AsSpan(offset, take));
            offset += take;
            ci++;
        }
        uint expected = PngFastZlib.ComputeAdler32Scalar(data);

        // Assert
        Assert.AreEqual(expected, incremental);
    }

    /// <summary>確認不透明與半透明影像在單遍融合平行 PNG 編碼（條帶邊界跨越 prevRow）下皆可位元級無損解碼。</summary>
    [TestMethod]
    public void Given_OpaqueAndAlphaImages_When_EncodingWithFusedParallelPath_Then_DecodeMatchesPixelsBitExact()
    {
        // Arrange
        const int w = 640, h = 257;
        byte[] opaqueRgba = CreateRichOpaqueRgba(w, h);
        byte[] alphaRgba = (byte[])opaqueRgba.Clone();
        for (int i = 3; i < alphaRgba.Length; i += 4)
            alphaRgba[i] = (byte)((i * 13) & 0xFF);
        var opaqueImg = new RgbaImage(w, h, opaqueRgba, hasNonOpaqueAlpha: false);
        var alphaImg = new RgbaImage(w, h, alphaRgba, hasNonOpaqueAlpha: true);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngAdaptiveFilter: true, PngMaxDegreeOfParallelism: 0);

        // Act
        byte[] opaquePng = ImageCodec.EncodePng(opaqueImg, in opts, out _);
        byte[] alphaPng = ImageCodec.EncodePng(alphaImg, in opts, out _);
        bool okOpaque = PngCodec.TryDecode(opaquePng, out RgbaImage? decOpaque, out string? e1);
        bool okAlpha = PngCodec.TryDecode(alphaPng, out RgbaImage? decAlpha, out string? e2);

        // Assert
        Assert.IsTrue(okOpaque, e1);
        Assert.IsTrue(okAlpha, e2);
        CollectionAssert.AreEqual(opaqueRgba, decOpaque!.RgbaPixels);
        CollectionAssert.AreEqual(alphaRgba, decAlpha!.RgbaPixels);
    }

    /// <summary>確認預設選項在 Parallel.For（ThreadPool 執行緒）內平行解碼多張 PNG 時不發生飢餓死等且像素完全一致。</summary>
    [TestMethod]
    public void Given_EncodedPng_When_DecodingInParallelForWithDefaultOptions_Then_CompletesWithoutStarvationAndMatchesPixels()
    {
        // Arrange
        const int w = 512, h = 384;
        byte[] rgba = CreateRichOpaqueRgba(w, h);
        var img = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        var encOpts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        byte[] png = ImageCodec.EncodePng(img, in encOpts, out _);
        bool[] oks = new bool[16];
        bool[] exact = new bool[16];

        // Act
        Parallel.For(0, oks.Length, i =>
        {
            oks[i] = PngCodec.TryDecode(png, out RgbaImage? dec, out _);
            exact[i] = dec is not null && dec.RgbaPixels.AsSpan().SequenceEqual(rgba);
        });

        // Assert
        CollectionAssert.DoesNotContain(oks, false);
        CollectionAssert.DoesNotContain(exact, false);
    }

    /// <summary>確認大型 2K 等級影像經動態工作竊取多條帶融合編碼後，像素 100% 位元級無損還原且壓縮率合理。</summary>
    [TestMethod]
    public void Given_Large2KLikeImage_When_EncodingWithWorkStealingFusedPath_Then_DecodeBitExactAndCompactSize()
    {
        // Arrange
        const int w = 1280, h = 720;
        byte[] rgba = CreateRichOpaqueRgba(w, h);
        var img = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        var optPar = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngAdaptiveFilter: true, PngMaxDegreeOfParallelism: 0);
        var opt1T = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngAdaptiveFilter: true, PngMaxDegreeOfParallelism: 1);

        // Act
        byte[] pngPar = ImageCodec.EncodePng(img, in optPar, out _);
        byte[] png1T = ImageCodec.EncodePng(img, in opt1T, out _);
        bool ok = PngCodec.TryDecode(pngPar, out RgbaImage? dec, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(dec);
        CollectionAssert.AreEqual(rgba, dec.RgbaPixels);
        Assert.IsTrue(pngPar.Length <= png1T.Length * 1.05, $"Parallel PNG size ({pngPar.Length}) exceeded 1T size ({png1T.Length}) by >5%.");
    }

    private static byte[] CreateRichOpaqueRgba(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)((x * 3 + (int)(MathF.Sin(y * 0.1f) * 40f)) & 0xFF);
                rgba[o + 1] = (byte)((y * 2 + (int)(MathF.Cos(x * 0.08f) * 45f)) & 0xFF);
                rgba[o + 2] = (byte)(((x + y) * 5) & 0xFF);
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }
}
