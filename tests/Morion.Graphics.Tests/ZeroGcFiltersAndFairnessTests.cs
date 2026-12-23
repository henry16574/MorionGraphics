using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證中半徑 Q8 金字塔高斯模糊、全濾鏡與著色器零配置 Into API、Region 池化釋放、
/// ICO 零配置解碼、向量重用 API 及 PDF/SVG 池化寫入器之位元一致性。
/// </summary>
[TestClass]
public sealed class ZeroGcFiltersAndFairnessTests
{
    private static RgbaImage CreateTestPattern(int w, int h, bool translucent)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                px[o] = (byte)((x * 7 + y * 3) & 255);
                px[o + 1] = (byte)((x * 5 + y * 11) & 255);
                px[o + 2] = (byte)((x * 13 + y * 2) & 255);
                px[o + 3] = translucent ? (byte)(((x + y) % 2 == 0) ? 255 : 140) : (byte)255;
            }
        }
        return new RgbaImage(w, h, px, translucent);
    }

    /// <summary>驗證不透明 512×512 σ=4.0 高斯模糊之 TryProcessInto 與 Process 輸出位元完全一致。</summary>
    [TestMethod]
    public void Given_Opaque512ImageSigma4_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(512, 512, translucent: false);
        ImageFilter filter = ImageFilter.CreateBlur(4f, 4f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[512 * 512 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證小半徑 σ=2.0 與大半徑 σ=6.0 奇數尺寸之 TryProcessInto 與 Process 完全一致。</summary>
    [TestMethod]
    public void Given_OpaqueOddImageSigma2_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(113, 97, translucent: false);
        ImageFilter filter = ImageFilter.CreateBlur(2f, 2f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[113 * 97 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證半透明影像 σ=4.0 高斯模糊之 TryProcessInto 與 Process 完全一致。</summary>
    [TestMethod]
    public void Given_TranslucentImageSigma4_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(129, 101, translucent: true);
        ImageFilter filter = ImageFilter.CreateBlur(4f, 4f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[129 * 101 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 σ=6.0 大半徑高斯模糊之 TryProcessInto 與 Process 完全一致。</summary>
    [TestMethod]
    public void Given_OpaqueOddImageSigma6_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(135, 111, translucent: false);
        ImageFilter filter = ImageFilter.CreateBlur(6f, 6f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[135 * 111 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 Dilate 形態學濾鏡之 TryProcessInto 與 Process 位元完全一致。</summary>
    [TestMethod]
    public void Given_Image_When_DilateTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(80, 64, translucent: false);
        ImageFilter filter = ImageFilter.CreateDilate(3, 3);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[80 * 64 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 DistantLitDiffuse 光照濾鏡之 TryProcessInto 與 Process 位元完全一致。</summary>
    [TestMethod]
    public void Given_AlphaHeightmap_When_DistantLitTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(80, 64, translucent: true);
        ImageFilter filter = ImageFilter.CreateDistantLitDiffuse(new Point3F(0.6f, 0.5f, 0.8f), Color.Rgb(255, 240, 220), 4f, 1.0f);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[80 * 64 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 Compose(ColorMatrix, Blur) 組合濾鏡之 TryProcessInto 與 Process 完全一致。</summary>
    [TestMethod]
    public void Given_ComposedBlurAndColorMatrix_When_TryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(96, 80, translucent: false);
        float[] sepia =
        [
            0.393f, 0.769f, 0.189f, 0f, 0f,
            0.349f, 0.686f, 0.168f, 0f, 0f,
            0.272f, 0.534f, 0.131f, 0f, 0f,
            0f,     0f,     0f,     1f, 0f
        ];
        ImageFilter filter = ImageFilter.CreateCompose(
            ImageFilter.CreateColorFilter(ColorFilter.CreateColorMatrix(sepia)),
            ImageFilter.CreateBlur(3f, 3f, TileMode.Clamp));
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[96 * 80 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 TableLut 色彩濾鏡緩衝區不足時 TryProcessInto 安全回傳 false。</summary>
    [TestMethod]
    public void Given_SmallDestinationBuffer_When_TableLutTryProcessInto_Then_ReturnsFalse()
    {
        // Arrange
        RgbaImage src = CreateTestPattern(64, 64, translucent: false);
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)(255 - i);
        ImageFilter filter = ImageFilter.CreateColorFilter(ColorFilter.CreateTable(lut));
        byte[] tooSmall = new byte[128];

        // Act
        bool ok = filter.TryProcessInto(src, tooSmall, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 RuntimeShader.RenderInto 與 RenderToImage 一致，且更新 uniform 後會重建快取並反映新結果。</summary>
    [TestMethod]
    public void Given_RuntimeShaderUpdatedUniform_When_RenderInto_Then_CacheInvalidatesAndMatchesRenderToImage()
    {
        // Arrange
        const string sksl = """
            uniform float u_gain;
            half4 main(float2 coord) {
                return half4(clamp(u_gain, 0.0, 1.0), 0.25, 0.75, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl).SetUniform("u_gain", 0.2f);
        byte[] first = new byte[32 * 32 * 4];
        shader.RenderInto(first, 32, 32, out _);

        // Act
        shader.SetUniform("u_gain", 0.9f);
        byte[] second = new byte[32 * 32 * 4];
        bool ok = shader.RenderInto(second, 32, 32, out bool hasAlpha);
        RgbaImage expected = shader.RenderToImage(32, 32);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        Assert.AreNotEqual(first[0], second[0]);
        Assert.IsTrue(second.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 Region 透過 using 多次租用與歸還 ArrayPool 後結果仍完全正確無資料殘留。</summary>
    [TestMethod]
    public void Given_DisposedPooledRegion_When_ReusedInBooleanOps_Then_ProducesConsistentResults()
    {
        // Arrange
        RectI r0 = new(10, 10, 60, 40);
        RectI r1 = new(30, 20, 60, 40);
        RectI r2 = new(20, 15, 20, 20);
        bool firstHit;
        bool secondHit;

        // Act
        using (var reg1 = new Region(r0))
        {
            reg1.Op(r1, RegionOp.Union);
            reg1.Op(r2, RegionOp.Difference);
            firstHit = reg1.Contains(25, 25);
        }
        using (var reg2 = new Region(r0))
        {
            reg2.Op(r1, RegionOp.Union);
            reg2.Op(r2, RegionOp.Difference);
            secondHit = reg2.Contains(25, 25);
        }

        // Assert
        Assert.IsFalse(firstHit);
        Assert.AreEqual(firstHit, secondHit);
    }

    /// <summary>驗證 PNG-in-ICO 透過 ImageCodec.TryDecodeInto 解碼與 TryDecode 位元完全一致。</summary>
    [TestMethod]
    public void Given_MultiSizePngIco_When_TryDecodeInto_Then_MatchesTryDecodeBitExactly()
    {
        // Arrange
        RgbaImage small = CreateTestPattern(16, 16, translucent: true);
        RgbaImage large = CreateTestPattern(32, 32, translucent: true);
        byte[] ico = IcoCodec.EncodeMultiple([large, small]);
        Assert.IsTrue(IcoCodec.TryDecode(ico, out RgbaImage? expected, out _));
        byte[] dst = new byte[32 * 32 * 4];

        // Act
        bool ok = ImageCodec.TryDecodeInto(ico, dst, out int w, out int h, out bool hasAlpha, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(32, w);
        Assert.AreEqual(32, h);
        Assert.AreEqual(expected!.HasNonOpaqueAlpha, hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>驗證 PathMeasure.Reset 重用實例量測新路徑後長度與建構子版本完全一致。</summary>
    [TestMethod]
    public void Given_ReusedPathMeasure_When_ResetWithNewPath_Then_LengthMatchesFreshInstance()
    {
        // Arrange
        var p1 = new VectorPath();
        p1.AddRect(new RectF(0f, 0f, 10f, 10f));
        var p2 = new VectorPath();
        p2.AddCircle(50f, 50f, 25f);
        var measure = new PathMeasure(p1);
        float expectedLen = new PathMeasure(p2).Length;

        // Act
        measure.Reset(p2);

        // Assert
        Assert.AreEqual(expectedLen, measure.Length, 1e-4f);
    }

    /// <summary>驗證 SvgPathParser.ParsePathInto 與 ParsePath 產生相同頂點數。</summary>
    [TestMethod]
    public void Given_SvgPathData_When_ParsePathInto_Then_MatchesParsePathPointCount()
    {
        // Arrange
        const string d = "M 10 10 L 50 10 C 70 10 70 50 50 50 Q 30 70 10 50 Z";
        VectorPath expected = SvgPathParser.ParsePath(d);
        var reused = new VectorPath();
        reused.AddRect(new RectF(0f, 0f, 5f, 5f));

        // Act
        SvgPathParser.ParsePathInto(d, reused);

        // Assert
        Assert.AreEqual(expected.PointCount, reused.PointCount);
        Assert.AreEqual(expected.VerbCount, reused.VerbCount);
    }

    /// <summary>驗證連續兩次以 SvgDocumentWriter 匯出相同內容時輸出位元完全一致（無池化殘留）。</summary>
    [TestMethod]
    public void Given_PooledSvgDocumentWriter_When_ExportedTwice_Then_OutputsMatchBitExactly()
    {
        // Arrange
        static byte[] Export()
        {
            using var ms = new MemoryStream();
            using (var doc = new SvgDocumentWriter(ms))
            {
                using FrameCanvas c = doc.BeginPage(200f, 100f);
                c.FillRoundRect(new RectF(10f, 10f, 80f, 40f), 6f, Color.Rgb(20, 120, 220));
                doc.Close();
            }
            return ms.ToArray();
        }

        // Act
        byte[] first = Export();
        byte[] second = Export();

        // Assert
        Assert.IsTrue(first.Length > 0);
        Assert.IsTrue(first.AsSpan().SequenceEqual(second));
    }

    /// <summary>驗證連續兩次以 PdfDocumentWriter 匯出相同內容時輸出位元完全一致（無池化殘留且圓角矩形直寫正確）。</summary>
    [TestMethod]
    public void Given_PooledPdfDocumentWriter_When_ExportedTwice_Then_OutputsMatchBitExactly()
    {
        // Arrange
        static byte[] Export()
        {
            using var ms = new MemoryStream();
            using (var doc = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false))
            {
                using FrameCanvas c = doc.BeginPage(200f, 100f);
                c.FillRoundRect(new RectF(10f, 10f, 80f, 40f), 6f, Color.Rgb(20, 120, 220));
                c.FillEllipse(new RectF(110f, 10f, 50f, 40f), Color.Rgb(220, 80, 40));
                doc.Close();
            }
            return ms.ToArray();
        }

        // Act
        byte[] first = Export();
        byte[] second = Export();

        // Assert
        Assert.IsTrue(first.Length > 0);
        Assert.IsTrue(first.AsSpan().SequenceEqual(second));
    }

    /// <summary>驗證 DIB-in-ICO 透過 ImageCodec.TryDecodeInto 解碼成功且尺寸正確。</summary>
    [TestMethod]
    public void Given_Dib32Ico_When_TryDecodeInto_Then_DecodesBottomUpPixelsCorrectly()
    {
        // Arrange (1x1 32-bit DIB ICO: bottom-up BGRA = 10,20,30,255)
        byte[] ico = new byte[6 + 16 + 40 + 4];
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4, 2), 1);
        ico[6] = 1;
        ico[7] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(14, 4), 44);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18, 4), 22);
        BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(22, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(26, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(30, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(36, 2), 32);
        ico[62] = 10; ico[63] = 20; ico[64] = 30; ico[65] = 255;
        byte[] dst = new byte[4];

        // Act
        bool ok = ImageCodec.TryDecodeInto(ico, dst, out int w, out int h, out bool hasAlpha, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(1, w);
        Assert.AreEqual(1, h);
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(new byte[] { 30, 20, 10, 255 }, dst);
    }
}
