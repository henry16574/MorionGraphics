using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Layers;
using Morion.Graphics.Lottie;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// P0 記憶體安全、緩衝區溢位防護、無窮迴圈／堆疊溢位防護與回歸測試。
/// </summary>
[TestClass]
public class SecurityAndSafetyRegressionTests
{
    /// <summary>
    /// 測試 JXL 受限 Huffman 碼長於費氏直方圖（深度 6 > maxBits 5）時應立即終止且滿足 Kraft 和上限。
    /// </summary>
    [TestMethod]
    public void Given_FibonacciHistogramExceedingMaxBits_When_BuildCodeLengths_Then_TerminatesWithValidKraftSum()
    {
        // Arrange
        int[] freqs = [1, 1, 2, 3, 5, 8, 13];
        const int maxBits = 5;

        // Act
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alphabetSize, out uint[] lsbCodes, maxBits);
        long kraftSum = 0;
        foreach (int len in lengths)
        {
            if (len > 0) kraftSum += 1L << (maxBits - len);
        }

        // Assert
        Assert.AreEqual(freqs.Length, alphabetSize);
        Assert.AreEqual(freqs.Length, lengths.Length);
        Assert.AreEqual(freqs.Length, lsbCodes.Length);
        Assert.IsTrue(lengths.All(l => l is >= 1 and <= maxBits), "All code lengths must be within [1, maxBits].");
        Assert.IsTrue(kraftSum <= (1L << maxBits), $"Kraft sum {kraftSum} exceeded limit {1L << maxBits}.");
    }

    /// <summary>
    /// 測試惡意 40-byte ISOBMFF 64-bit largesize 負迴繞封包應立即回傳 false 而非陷入無窮迴圈。
    /// </summary>
    [TestMethod]
    public void Given_MalformedIsoBmffLargesizeWrap_When_TryParsePrimary_Then_ReturnsFalseImmediately()
    {
        // Arrange
        byte[] crafted = new byte[40];
        BinaryPrimitives.WriteUInt32BigEndian(crafted.AsSpan(0, 4), 16);
        "ftyp"u8.CopyTo(crafted.AsSpan(4, 4));
        "avif"u8.CopyTo(crafted.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(crafted.AsSpan(16, 4), 8);
        "free"u8.CopyTo(crafted.AsSpan(20, 4));
        BinaryPrimitives.WriteUInt32BigEndian(crafted.AsSpan(24, 4), 1);
        "free"u8.CopyTo(crafted.AsSpan(28, 4));
        BinaryPrimitives.WriteUInt64BigEndian(crafted.AsSpan(32, 8), 0xFFFFFFFFFFFFFFF8UL);

        // Act
        bool ok = IsoBmffFastView.TryParsePrimary(crafted, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試惡意 40-byte JXL 容器 64-bit largesize 迴繞封包應立即回傳 false 而非拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_MalformedJxlLargesizeWrap_When_TryGetCodestreamSpan_Then_ReturnsFalseSafely()
    {
        // Arrange
        byte[] crafted =
        [
            0x00, 0x00, 0x00, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ',
            0x0D, 0x0A, 0x87, 0x0A,
            0x00, 0x00, 0x00, 0x01, (byte)'f', (byte)'r', (byte)'e', (byte)'e',
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF8
        ];

        // Act
        bool ok = JxlContainerParser.TryGetCodestreamSpan(crafted, out _, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試循環 nextIfdOffset 的惡意 20-byte DNG/TIFF 檔案應立即回傳 false 而非 OOM 無窮迴圈。
    /// </summary>
    [TestMethod]
    public void Given_CyclicDngIfdOffset_When_TryParseDimensions_Then_ReturnsFalseImmediately()
    {
        // Arrange
        byte[] tiff = new byte[26];
        tiff[0] = (byte)'I'; tiff[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4, 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10, 2), 0xC612);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22, 4), 8);

        // Act
        bool ok = DngContainerParser.TryParseDimensions(tiff, out _, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試 AV1 TileGroup 4-byte 溢位長度（0xFFFFFFFB）應回傳 false 而非原地無窮迴圈。
    /// </summary>
    [TestMethod]
    public void Given_MalformedAv1TileSizeOverflow_When_ParseTileGroupOffsets_Then_ReturnsFalseImmediately()
    {
        // Arrange
        byte[] tg = [0x00, 0xFB, 0xFF, 0xFF, 0xFF, 0x01, 0x02, 0x03];
        var slices = new List<(int Idx, int Start, int Length)>();

        // Act
        bool ok = Codecs.Av1.Av1DecoderSession.ParseTileGroupOffsets(tg, 0, numTiles: 2, tileSizeBytes: 4, slices);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試 Lottie 表達式遇尾端截斷（"a."）時應回傳 false 而非耗盡記憶體無窮迴圈。
    /// </summary>
    [TestMethod]
    public void Given_TruncatedLottieExpression_When_TryParse_Then_ReturnsFalseImmediately()
    {
        // Arrange
        const string badExpr = "a.";

        // Act
        bool ok = LottieExpressionParser.TryParse(badExpr, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試 Lottie 表達式遇單一關鍵字（"var"）時應回傳 false 而非無窮迴圈。
    /// </summary>
    [TestMethod]
    public void Given_DanglingVarKeyword_When_TryParse_Then_ReturnsFalseImmediately()
    {
        // Arrange
        const string badExpr = "var";

        // Act
        bool ok = LottieExpressionParser.TryParse(badExpr, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試極深層巢狀括號 Lottie 表達式應回傳 false 而非觸發 StackOverflowException。
    /// </summary>
    [TestMethod]
    public void Given_DeeplyNestedLottieExpression_When_TryParse_Then_ReturnsFalseWithoutStackOverflow()
    {
        // Arrange
        string deep = new string('(', 500) + "1" + new string(')', 500);

        // Act
        bool ok = LottieExpressionParser.TryParse(deep, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試自我參考 SVG &lt;use&gt; 循環應安全終止且不發生 StackOverflowException。
    /// </summary>
    [TestMethod]
    public void Given_SelfReferencingSvgUse_When_Render_Then_CompletesWithoutStackOverflow()
    {
        // Arrange
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><use id="a" href="#a"/></svg>""";
        SvgDocument doc = SvgDocument.Parse(svg);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 32, 32);

        // Assert
        Assert.AreEqual(32, img.Width);
        Assert.AreEqual(32, img.Height);
    }

    /// <summary>
    /// 測試以 CSS class 套用 mask 的合法 SVG 應正常渲染而不觸發無窮遞迴。
    /// </summary>
    [TestMethod]
    public void Given_SvgWithCssClassMask_When_Render_Then_RendersMaskedPixelsWithoutStackOverflow()
    {
        // Arrange
        const string svg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="32" height="32">
              <style>.m { mask: url(#mk); }</style>
              <defs><mask id="mk"><rect width="32" height="32" fill="#ffffff"/></mask></defs>
              <rect class="m" width="32" height="32" fill="#ff0000"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(svg);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 32, 32);

        // Assert
        Assert.AreEqual(255, img.RgbaPixels[0]);
        Assert.AreEqual(0, img.RgbaPixels[1]);
        Assert.AreEqual(255, img.RgbaPixels[3]);
    }

    /// <summary>
    /// 測試 WebP 無損編碼器處理超過 100 萬像素影像（1280×960）時應受限於最大 LZ77 距離並成功往返。
    /// </summary>
    [TestMethod]
    public void Given_OverOneMegapixelImage_When_EncodeWebPLossless_Then_EncodesWithoutIndexOutOfRange()
    {
        // Arrange
        const int w = 1280, h = 960;
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = (byte)((i / 4) & 0xFF);
            px[i + 1] = (byte)(((i / 4) / w) & 0xFF);
            px[i + 2] = 128;
            px[i + 3] = 255;
        }

        // Act
        byte[] webp = WebPLosslessEncoder.EncodeRiff(px, w, h);

        // Assert
        Assert.IsTrue(webp.Length > 32);
        Assert.AreEqual(ImageFormat.WebP, ImageCodec.DetectFormat(webp));
    }

    /// <summary>
    /// 測試 DNG 編碼器處理寬扁影像（height &lt; 8 且總像素 &gt;= 32768）時不得觸發 DivideByZeroException。
    /// </summary>
    [TestMethod]
    public void Given_WideThinImage_When_DngEncode_Then_SucceedsWithoutDivideByZero()
    {
        // Arrange
        const int w = 8192, h = 4;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;

        // Act
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: true, useDeflate: false);

        // Assert
        Assert.IsTrue(dng.Length > 100);
        Assert.IsTrue(DngContainerParser.TryParseDimensions(dng, out int dw, out int dh));
        Assert.AreEqual(w, dw);
        Assert.AreEqual(h, dh);
    }

    /// <summary>
    /// 測試 LayerCompositor 在 ImageFilter 原樣回傳緩衝且帶有羽化遮罩時，不得提前歸還 ArrayPool 導致像素覆寫。
    /// </summary>
    [TestMethod]
    public void Given_LayerWithNoOpBlurAndFeatheredMask_When_Composite_Then_PreservesOriginalColor()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] pixels = new byte[w * h * 4];
        byte[] maskPx = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 220; pixels[i + 1] = 40; pixels[i + 2] = 60; pixels[i + 3] = 255;
            maskPx[i] = 255; maskPx[i + 1] = 255; maskPx[i + 2] = 255; maskPx[i + 3] = 255;
        }
        var doc = new LayeredDocument(w, h, Color.Transparent);
        doc.Root.Add(new RasterLayer(w, h, "Red", pixels)
        {
            ImageFilter = ImageFilter.CreateBlur(0f, 0f),
            Mask = new LayerMask { RasterMask = new RgbaImage(w, h, maskPx), FeatherRadius = 2f }
        });
        byte[] dst = new byte[w * h * 4];

        // Act
        doc.CompositeInto(dst, out _);

        // Assert
        int mid = ((16 * w) + 16) * 4;
        Assert.AreEqual(220, dst[mid]);
        Assert.AreEqual(40, dst[mid + 1]);
        Assert.AreEqual(60, dst[mid + 2]);
        Assert.AreEqual(255, dst[mid + 3]);
    }

    /// <summary>
    /// 測試傳入 ArraySegment 切片給 ImageCodec.TryDecodeInto 時，切片外之哨兵位元組不得被覆寫。
    /// </summary>
    [TestMethod]
    public void Given_SlicedMemoryBuffer_When_TryDecodeInto_Then_DoesNotOverwriteBeyondSlice()
    {
        // Arrange
        byte[] src = new byte[8 * 8 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i] = 255; src[i + 3] = 255; }
        byte[] png = ImageCodec.EncodePng(src, 8, 8);
        byte[] backing = new byte[512];
        Array.Fill(backing, (byte)0xAB);
        Memory<byte> slice = backing.AsMemory(0, 64);

        // Act
        bool ok = ImageCodec.TryDecodeInto(png, slice, out _, out _, out _, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0xAB, backing[100]);
    }

    /// <summary>
    /// 測試 BmpDecoder.TryDecodeInto 解碼全零 Alpha 之 32bpp XRGB BMP 時，不得覆寫超過影像大小之哨兵區域。
    /// </summary>
    [TestMethod]
    public void Given_Xrgb32BmpIntoLargerBuffer_When_BmpTryDecodeInto_Then_PreservesSentinelBytes()
    {
        // Arrange
        byte[] rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = 10; rgba[i + 1] = 20; rgba[i + 2] = 30; rgba[i + 3] = 255; }
        byte[] bmp = BmpEncoder.Encode(rgba, 4, 4);
        int pixOff = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10, 4));
        for (int i = pixOff + 3; i < bmp.Length; i += 4) bmp[i] = 0;
        byte[] dst = new byte[256];
        Array.Fill(dst, (byte)0x77);

        // Act
        bool ok = BmpDecoder.TryDecodeInto(bmp, dst, out int w, out int h, out _, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(4, w);
        Assert.AreEqual(4, h);
        Assert.AreEqual(255, dst[3]);
        Assert.AreEqual(0x77, dst[67]);
    }

    /// <summary>
    /// 測試以可尋址 MemoryStream 建立 ImageCodecReader 並執行 PNG 子區域解碼後，呼叫端串流不得被處置。
    /// </summary>
    [TestMethod]
    public void Given_SeekableStreamReader_When_TryGetPixelsSubset_Then_StreamRemainsOpen()
    {
        // Arrange
        byte[] src = new byte[16 * 16 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i] = 50; src[i + 1] = 150; src[i + 2] = 250; src[i + 3] = 255; }
        byte[] png = ImageCodec.EncodePng(src, 16, 16);
        using var ms = new MemoryStream(png);
        Assert.IsTrue(ImageCodecReader.TryCreate(ms, out ImageCodecReader? reader, leaveOpen: true));
        using var _ = reader;

        // Act
        bool ok = reader.TryGetPixels(out RgbaImage? sub, subset: new RectI(2, 2, 4, 4));

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(sub);
        Assert.IsTrue(ms.CanRead);
    }
}
