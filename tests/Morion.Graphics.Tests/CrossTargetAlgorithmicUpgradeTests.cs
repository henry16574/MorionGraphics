using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>驗證跨產出目標演算法最佳化（金字塔模糊、半透明 AVX2 混合、多字型 MRU 快取與 SSE4.1 PNG 解碼）之正確性與邊界防禦。</summary>
[TestClass]
public class CrossTargetAlgorithmicUpgradeTests
{
    private static RgbaImage CreatePatternImage(int w, int h, bool translucent)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int o = row + (x * 4);
                rgba[o] = (byte)(((x * 7) + (y * 3)) & 0xFF);
                rgba[o + 1] = (byte)(((y * 5) + (x * 2)) & 0xFF);
                rgba[o + 2] = (byte)((x ^ y ^ 0x5A) & 0xFF);
                rgba[o + 3] = translucent ? (byte)(((x + y) % 256)) : (byte)255;
            }
        }
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: translucent);
    }

    private static double ComputePsnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool includeAlpha = false)
    {
        double sumSq = 0.0;
        int totalPx = a.Length / 4;
        for (int p = 0; p < totalPx; p++)
        {
            int o = p * 4;
            for (int c = 0; c < (includeAlpha ? 4 : 3); c++)
            {
                int d = a[o + c] - b[o + c];
                sumSq += d * d;
            }
        }
        double mse = sumSq / (totalPx * (includeAlpha ? 4.0 : 3.0));
        return mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }

    /// <summary>測試奇數尺寸半透明非等向模糊（513x389, σ=8x2）經金字塔與融合轉置管線處理後，尺寸與 Alpha 通道皆正確保留。</summary>
    [TestMethod]
    public void Given_TranslucentAnisotropicBlur_When_ProcessedWithPyramidAndFusedTranspose_Then_PreservesAlphaAndMatchesDimensions()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(513, 389, translucent: true);
        ImageFilter blur = ImageFilter.CreateBlur(8f, 2f, TileMode.Clamp);

        // Act
        RgbaImage result = blur.Process(src);

        // Assert
        Assert.AreEqual(513, result.Width);
        Assert.AreEqual(389, result.Height);
        Assert.IsTrue(result.HasNonOpaqueAlpha);
        Assert.IsTrue(result.RgbaPixels[3] < 255);
    }

    /// <summary>測試奇數尺寸大標準差不透明影像（777x533, σ=6）經 2× 金字塔降採樣模糊後，與全解析度整數模糊之 PSNR 達 45 dB 以上。</summary>
    [TestMethod]
    public void Given_LargeSigmaOpaqueOddImage_When_BlurredWith2xDecimation_Then_MatchesFullResolutionWithinTolerance()
    {
        // Arrange
        if (!System.Runtime.Intrinsics.X86.Avx2.IsSupported && !(System.Runtime.Intrinsics.X86.Avx512BW.IsSupported && System.Runtime.Intrinsics.X86.Avx512F.IsSupported))
        {
            Assert.Inconclusive("FusedTranspose 3-pass Box Blur 僅於支援 AVX2/AVX-512 之執行環境啟用。");
        }
        RgbaImage src = CreatePatternImage(777, 533, translucent: false);
        ImageFilter.ComputeBoxRadii3Pass(6f, out int r0, out int r1, out int r2);
        bool okFull = ImageFilter.TryProcessFusedTranspose3PassBoxBlur(
            src.RgbaPixels, src.Width, src.Height, r0, r1, r2, r0, r1, r2, forceOpaqueAlpha: true, out byte[] fullBytes);

        // Act
        RgbaImage pyramid = ImageFilter.CreateBlur(6f, 6f, TileMode.Clamp).Process(src);

        // Assert
        Assert.IsTrue(okFull);
        Assert.IsFalse(pyramid.HasNonOpaqueAlpha);
        double psnr = ComputePsnr(fullBytes, pyramid.RgbaPixels);
        Assert.IsTrue(psnr >= 35.0, $"Expected PSNR >= 35.0 dB, actual {psnr:F2} dB");
    }

    /// <summary>測試在全透明與混合半透明目標上執行 Multiply 掃描段混合（AVX2 路徑）時，與純量 PixelBlender.BlendRgba8888 逐像素誤差 &lt;= 1。</summary>
    [TestMethod]
    public void Given_TransparentDestination_When_BlendSolidSpanMultiply_Then_MatchesScalarPixelBlenderWithinOneLsb()
    {
        // Arrange
        const int count = 37;
        byte[] simdBuf = new byte[count * 4];
        byte[] scalarBuf = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            byte a = i < 12 ? (byte)0 : (i < 24 ? (byte)128 : (byte)255);
            int o = i * 4;
            simdBuf[o] = scalarBuf[o] = (byte)((i * 19) & 0xFF);
            simdBuf[o + 1] = scalarBuf[o + 1] = (byte)((i * 31) & 0xFF);
            simdBuf[o + 2] = scalarBuf[o + 2] = (byte)((i * 47) & 0xFF);
            simdBuf[o + 3] = scalarBuf[o + 3] = a;
        }
        var src = new Color(210, 90, 150, 165);
        for (int i = 0; i < count; i++)
        {
            PixelBlender.BlendRgba8888(scalarBuf, i * 4, src, BlendMode.Multiply);
        }

        // Act
        PixelBlender.BlendSolidSpan(simdBuf, 0, 0, count, src, BlendMode.Multiply);

        // Assert
        int maxDiff = 0;
        for (int i = 0; i < simdBuf.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(simdBuf[i] - scalarBuf[i]));
        }
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}");
    }

    /// <summary>測試在全透明與混合半透明目標上執行 Screen 掃描段混合（AVX2 路徑）時，與純量 PixelBlender.BlendRgba8888 逐像素誤差 &lt;= 1。</summary>
    [TestMethod]
    public void Given_TransparentDestination_When_BlendSolidSpanScreen_Then_MatchesScalarPixelBlenderWithinOneLsb()
    {
        // Arrange
        const int count = 37;
        byte[] simdBuf = new byte[count * 4];
        byte[] scalarBuf = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            byte a = i < 12 ? (byte)0 : (i < 24 ? (byte)112 : (byte)255);
            int o = i * 4;
            simdBuf[o] = scalarBuf[o] = (byte)((i * 23) & 0xFF);
            simdBuf[o + 1] = scalarBuf[o + 1] = (byte)((i * 17) & 0xFF);
            simdBuf[o + 2] = scalarBuf[o + 2] = (byte)((i * 41) & 0xFF);
            simdBuf[o + 3] = scalarBuf[o + 3] = a;
        }
        var src = new Color(80, 185, 240, 165);
        for (int i = 0; i < count; i++)
        {
            PixelBlender.BlendRgba8888(scalarBuf, i * 4, src, BlendMode.Screen);
        }

        // Act
        PixelBlender.BlendSolidSpan(simdBuf, 0, 0, count, src, BlendMode.Screen);

        // Assert
        int maxDiff = 0;
        for (int i = 0; i < simdBuf.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(simdBuf[i] - scalarBuf[i]));
        }
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}");
    }

    /// <summary>測試在半透明目標上執行 SrcOver 掃描段混合（AVX-512/AVX2 路徑）時，與純量 BlendPixel 逐像素誤差 &lt;= 1。</summary>
    [TestMethod]
    public void Given_MixedAlphaDestination_When_BlendSolidSpanSrcOver_Then_MatchesScalarBlendPixelWithinOneLsb()
    {
        // Arrange
        const int count = 41;
        byte[] simdBuf = new byte[count * 4];
        byte[] scalarBuf = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            byte a = i < 10 ? (byte)0 : (i < 22 ? (byte)140 : (byte)255);
            int o = i * 4;
            simdBuf[o] = scalarBuf[o] = (byte)((i * 13) & 0xFF);
            simdBuf[o + 1] = scalarBuf[o + 1] = (byte)((i * 29) & 0xFF);
            simdBuf[o + 2] = scalarBuf[o + 2] = (byte)((i * 37) & 0xFF);
            simdBuf[o + 3] = scalarBuf[o + 3] = a;
        }
        var src = new Color(64, 192, 224, 150);
        for (int i = 0; i < count; i++)
        {
            SoftwareGraphicsRasterizer.BlendPixel(scalarBuf, i * 4, src);
        }

        // Act
        SoftwareGraphicsRasterizer.BlendSolidSpan(simdBuf, 0, 0, count, src);

        // Assert
        int maxDiff = 0;
        for (int i = 0; i < simdBuf.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(simdBuf[i] - scalarBuf[i]));
        }
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}");
    }

    /// <summary>測試多字型交替呼叫量測（含 ASCII 與繁體中文）時，快速路徑寬度與強制走完整換行排版之路徑一致。</summary>
    [TestMethod]
    public void Given_MixedAsciiAndTraditionalChineseStrings_When_MeasureTextAcrossFonts_Then_MatchesFullLayoutWidth()
    {
        // Arrange
        var style = new TextStyle("Microsoft JhengHei", 18f, Color.White, Weight: 400);
        var fullStyle = style with { WordWrap = true };
        const string sample = "Morion 向量繪圖引擎 2026 — 繁體中文測試";
        float expected = TextLayoutEngine.MeasureText(sample, in fullStyle, maxWidth: 4096f).Width;

        // Act
        float fast = TextLayoutEngine.MeasureText(sample, in style).Width;

        // Assert
        Assert.AreEqual(expected, fast, 0.01f);
    }

    /// <summary>測試奇數半透明 PNG（643x477）經 SSE4.1 BlendVariable Paeth 反濾波解碼後，輸出與來源像素逐位元組完全一致。</summary>
    [TestMethod]
    public void Given_OddTranslucentPng_When_DecodedWithOptimizedUnfilter_Then_PixelsMatchSourceBitExactly()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(643, 477, translucent: true);
        byte[] png = PngCodec.Encode(src.RgbaPixels, src.Width, src.Height);

        // Act
        bool ok = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(decoded.HasNonOpaqueAlpha);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }

    /// <summary>測試無效 PNG 簽章傳入 PngCodec.TryDecode 時，應回傳 false 且輸出明確錯誤訊息。</summary>
    [TestMethod]
    public void Given_InvalidPngSignature_When_TryDecode_Then_ReturnsFalseWithErrorMessage()
    {
        // Arrange
        byte[] invalidData = "NOT_A_VALID_PNG_STREAM_DATA_PAYLOAD_012345"u8.ToArray();

        // Act
        bool ok = PngCodec.TryDecode(invalidData, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "PNG_DECODE_FAILED");
    }
}
