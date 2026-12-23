using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證 Morion.Graphics 最佳化演算法（定點混合、SIMD 三區圓角、滑動視窗模糊、主動邊掃描、LUT 著色器、Slicing-by-4 CRC32 與結構化 SkSL VM）之正確性與低 GC 特性。</summary>
[TestClass]
public sealed class PerformanceAndZeroGcOptimizationTests
{
    /// <summary>確認全不透明與半透明像素透過公有畫布疊加維持正確色值與透明混合結果。</summary>
    [TestMethod]
    public void Given_OpaqueAndTranslucentRects_When_Submitted_Then_BlendsAccurately()
    {
        // Arrange
        using var backend = new SoftwareGraphicsBackend(64, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Rgb(40, 80, 120));
            canvas.FillRect(new RectF(8f, 8f, 48f, 48f), Color.Rgba(220, 90, 30, 140));
        }

        // Act
        backend.Submit(buffer);
        byte[] rgba = new byte[64 * 64 * 4];
        Assert.IsTrue(backend.TryCopyRgba(rgba));

        // Assert
        int p = ((32 * 64) + 32) * 4;
        Assert.AreEqual(255, rgba[p + 3]);
        Assert.IsTrue(rgba[p] > 120 && rgba[p] < 160);
        Assert.IsTrue(rgba[p + 1] > 75 && rgba[p + 1] < 95);
    }

    /// <summary>確認三區加速 FillRoundRect 與 Vector&lt;float&gt; 高斯模糊濾鏡維持對稱性與邊界能量。</summary>
    [TestMethod]
    public void Given_RoundRectAndGaussianBlurFilter_When_Rendered_Then_PreservesSymmetryAndEnergy()
    {
        // Arrange
        using var backend = new SoftwareGraphicsBackend(160, 120);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.FillRoundRect(new RectF(20f, 20f, 120f, 80f), 14f, Color.Rgb(36, 130, 220));
            canvas.FillGlass(new RectF(32f, 32f, 96f, 56f), 8f, GlassStyle.VistaDefault);
        }

        // Act
        backend.Submit(buffer);
        byte[] rgba = new byte[160 * 120 * 4];
        Assert.IsTrue(backend.TryCopyRgba(rgba));

        byte[] pulse = new byte[64 * 64 * 4];
        for (int i = 0; i < 64 * 64; i++) pulse[(i * 4) + 3] = 255;
        pulse[(((32 * 64) + 32) * 4)] = 255;
        pulse[(((32 * 64) + 32) * 4) + 1] = 255;
        pulse[(((32 * 64) + 32) * 4) + 2] = 255;
        ImageFilter blur = ImageFilter.CreateBlur(3.0f, 3.0f, TileMode.Clamp);
        RgbaImage blurred = blur.Process(new RgbaImage(64, 64, pulse, true));

        // Assert
        int roundRectPure = ((60 * 160) + 25) * 4;
        int glassInterior = ((60 * 160) + 60) * 4;
        Assert.AreEqual(220, rgba[roundRectPure + 2]);
        Assert.IsTrue(
            rgba[glassInterior] != 36 || rgba[glassInterior + 1] != 130 || rgba[glassInterior + 2] != 220,
            "FillGlass 內部像素應受到毛玻璃合成影響。");
        byte centerBlur = blurred.RgbaPixels[((32 * 64) + 32) * 4];
        byte leftBlur = blurred.RgbaPixels[((31 * 64) + 32) * 4];
        byte rightBlur = blurred.RgbaPixels[((33 * 64) + 32) * 4];
        byte topBlur = blurred.RgbaPixels[((32 * 64) + 31) * 4];
        byte bottomBlur = blurred.RgbaPixels[((32 * 64) + 33) * 4];
        long energy = 0;
        for (int i = 0; i < blurred.RgbaPixels.Length; i += 4) energy += blurred.RgbaPixels[i];
        Assert.IsTrue(centerBlur > 0 && leftBlur > 0 && topBlur > 0, "脈衝高斯模糊結果不可為全零。");
        Assert.IsTrue(energy is >= 200 and <= 450, $"脈衝模糊總能量應維持合理範圍，實際為 {energy}。");
        Assert.AreEqual(leftBlur, rightBlur);
        Assert.AreEqual(topBlur, bottomBlur);
    }

    /// <summary>確認預先排序主動邊 VectorPathRasterizer 可正確處理奇偶挖洞且重複提交保持極低 GC 配置。</summary>
    [TestMethod]
    public void Given_ComplexVectorPath_When_SubmittedRepeatedly_Then_RendersHoleCleanlyWithMinimalAlloc()
    {
        // Arrange
        var donutPath = new VectorPath { FillType = PathFillType.EvenOdd };
        donutPath.AddCircle(64f, 64f, 44f);
        donutPath.AddCircle(64f, 64f, 20f);

        using var backend = new SoftwareGraphicsBackend(128, 128);
        using var cmdBuf = new CommandBuffer();
        using (var canvas = new FrameCanvas(cmdBuf))
        {
            canvas.Clear(Color.Rgb(10, 14, 20));
            canvas.DrawPath(donutPath, new Paint { Color = Color.Rgb(60, 190, 140), IsStroke = false, Antialias = true });
        }

        // Warmup once
        backend.Submit(cmdBuf);

        // Act
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            backend.Submit(cmdBuf);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        using var rectBuf = new CommandBuffer();
        using (var rc = new FrameCanvas(rectBuf))
        {
            rc.Clear(Color.Black);
            rc.FillRoundRect(new RectF(8f, 8f, 112f, 112f), 12f, Color.Rgb(30, 140, 220));
        }
        backend.Submit(rectBuf);
        long rrBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++) backend.Submit(rectBuf);
        long rrAfter = GC.GetAllocatedBytesForCurrentThread();

        backend.Submit(cmdBuf);
        byte[] rgba = new byte[128 * 128 * 4];
        Assert.IsTrue(backend.TryCopyRgba(rgba));

        // Assert: center hole untouched, ring green, zero-alloc on roundrect & low alloc on path
        int holeIdx = ((64 * 128) + 64) * 4;
        int ringIdx = ((64 * 128) + 96) * 4;
        Assert.AreEqual(10, rgba[holeIdx]);
        Assert.IsTrue(rgba[ringIdx + 1] > 160);
        Assert.IsTrue((rrAfter - rrBefore) < 2048);
        Assert.IsTrue((allocAfter - allocBefore) < 256 * 1024);
    }

    /// <summary>驗證結構化 SkSL VM 與物件池化上下文於重複 RenderToImage 維持高精確度且零多餘 Heap 配置。</summary>
    [TestMethod]
    public void Given_RuntimeShaderStructVm_When_RenderedRepeatedly_Then_ComputesAccurateColorsWithMinimalOverhead()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                return half4(clamp(uv.x, 0.0, 1.0), 0.25, clamp(uv.y, 0.0, 1.0), 1.0);
            }
            """).SetUniform("u_res", 32f, 32f);
        _ = shader.RenderToImage(32, 32);

        // Act
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        RgbaImage? last = null;
        for (int i = 0; i < 8; i++)
        {
            last = shader.RenderToImage(32, 32);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        // Assert: 8 images * 4KB = 32KB; VM/ctx pooling keeps per-call overhead tiny (< 128KB total)
        Assert.IsNotNull(last);
        int br = ((31 * 32) + 31) * 4;
        Assert.IsTrue(last.RgbaPixels[br] > 235);
        Assert.IsTrue(last.RgbaPixels[br + 2] > 235);
        Assert.IsTrue((allocAfter - allocBefore) < 128 * 1024, $"Unexpected alloc: {allocAfter - allocBefore}");
    }

    /// <summary>驗證 256 階 LUT 漸層、解析幾何 SIMD 橢圓與 1:1 不透明影像快速 Blit 光柵結果正確。</summary>
    [TestMethod]
    public void Given_LutGradientEllipseAndOpaqueSprite_When_Rendered_Then_ProducesExactPixelRegions()
    {
        // Arrange
        byte[] spritePx = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            int o = i * 4;
            spritePx[o] = 240; spritePx[o + 1] = 200; spritePx[o + 2] = 40; spritePx[o + 3] = 255;
        }
        var sprite = new RgbaImage(16, 16, spritePx, hasNonOpaqueAlpha: false);
        using var backend = new SoftwareGraphicsBackend(128, 96);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(Color.Black);
            c.FillLinearGradient(new RectF(0f, 0f, 64f, 48f), 0f, 0f, [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))]);
            c.FillEllipse(new RectF(68f, 4f, 52f, 40f), Brush.Solid(Color.Rgb(40, 210, 90)));
            c.DrawImage(sprite, new RectF(16f, 56f, 16f, 16f));
        }

        // Act
        backend.Submit(buffer);
        byte[] rgba = new byte[128 * 96 * 4];
        Assert.IsTrue(backend.TryCopyRgba(rgba));

        // Assert
        int gradLeft = ((24 * 128) + 4) * 4;
        int gradRight = ((24 * 128) + 60) * 4;
        int ellipseMid = ((24 * 128) + 94) * 4;
        int spriteMid = ((64 * 128) + 24) * 4;
        Assert.IsTrue(rgba[gradLeft] > 200 && rgba[gradLeft + 2] < 50);
        Assert.IsTrue(rgba[gradRight + 2] > 200 && rgba[gradRight] < 50);
        Assert.AreEqual(210, rgba[ellipseMid + 1]);
        Assert.AreEqual(240, rgba[spriteMid]);
        Assert.AreEqual(200, rgba[spriteMid + 1]);
    }

    /// <summary>驗證 SIMD Alpha 掃描對全不透明大圖回傳 false。</summary>
    [TestMethod]
    public void Given_AllOpaqueLargeRgbaImage_When_ScanningAlphaWithSimd_Then_ReturnsFalse()
    {
        // Arrange
        byte[] px = new byte[64 * 64 * 4];
        for (int i = 0; i < 64 * 64; i++) px[(i * 4) + 3] = 255;

        // Act
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(px, 64, 64);

        // Assert
        Assert.IsFalse(hasAlpha);
    }

    /// <summary>驗證 SIMD Alpha 掃描可精準偵測尾端單一非全不透明像素並回傳 true。</summary>
    [TestMethod]
    public void Given_RgbaImageWithSingleTailTranslucentPixel_When_ScanningAlphaWithSimd_Then_ReturnsTrue()
    {
        // Arrange
        byte[] px = new byte[64 * 64 * 4];
        for (int i = 0; i < 64 * 64; i++) px[(i * 4) + 3] = 255;
        px[((64 * 64) - 1) * 4 + 3] = 128;

        // Act
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(px, 64, 64);

        // Assert
        Assert.IsTrue(hasAlpha);
    }

    /// <summary>驗證 Bilinear 水平預查表縮放、可分離 Bicubic Mitchell 縮放與 Slicing-by-4 CRC32 PNG 往返品質。</summary>
    [TestMethod]
    public void Given_GradientImage_When_ResizedWithBilinearAndMitchellThenEncodedPng_Then_PreservesSmoothness()
    {
        // Arrange
        byte[] srcPx = new byte[32 * 32 * 4];
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                int o = ((y * 32) + x) * 4;
                srcPx[o] = (byte)(x * 8);
                srcPx[o + 1] = (byte)(y * 8);
                srcPx[o + 2] = 160;
                srcPx[o + 3] = 255;
            }
        }
        var src = new RgbaImage(32, 32, srcPx, hasNonOpaqueAlpha: false);

        // Act
        RgbaImage bilinear = ImageResizer.ResizeBilinear(src, 64, 48);
        RgbaImage mitchell = ImageResizer.Resize(bilinear, 48, 36, SamplingOptions.Mitchell);
        byte[] png = ImageCodec.EncodePng(mitchell.Pixels, mitchell.Width, mitchell.Height);
        bool decOk = ImageCodec.TryDecode(png, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? roundTripped, out _, out _);

        // Assert
        Assert.IsTrue(decOk);
        Assert.IsNotNull(roundTripped);
        Assert.AreEqual(48, roundTripped.Width);
        Assert.AreEqual(36, roundTripped.Height);
        int left = ((18 * 48) + 4) * 4;
        int right = ((18 * 48) + 44) * 4;
        Assert.IsTrue(roundTripped.RgbaPixels[right] > roundTripped.RgbaPixels[left] + 150);
    }

    /// <summary>驗證 ISO/IEC 18181-1 JPEG XL Modular 無失真編解碼往返可精確還原像素。</summary>
    [TestMethod]
    public void Given_Image_When_RoundTrippedViaJxlModularLossless_Then_RestoresExactPixels()
    {
        // Arrange
        byte[] px = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            int o = i * 4;
            px[o] = (byte)((i * 13) & 0xFF);
            px[o + 1] = (byte)((i * 29) & 0xFF);
            px[o + 2] = (byte)((i * 47) & 0xFF);
            px[o + 3] = 255;
        }
        byte[] encoded = NextGenImageCodec.EncodeJxl(px, 16, 16, wrapContainer: false, quality: 100);

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(encoded, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(px, decoded.RgbaPixels);
    }

    /// <summary>驗證區塊轉置融合三階段 Box Blur（含非 16 倍數尺寸與多種 sigma）與標量參考實作 100% 位元級一致。</summary>
    [DataTestMethod]
    [DataRow(512, 512, 4.0f)]
    [DataRow(100, 73, 2.5f)]
    [DataRow(100, 73, 4.0f)]
    [DataRow(100, 73, 8.0f)]
    [DataRow(16, 16, 1.0f)]
    public void Given_OpaqueImage_When_BlurredWithFusedTranspose3Pass_Then_MatchesUnfusedReferenceBitExact(int w, int h, float sigma)
    {
        // Arrange
        if (!System.Runtime.Intrinsics.X86.Avx2.IsSupported && !(System.Runtime.Intrinsics.X86.Avx512BW.IsSupported && System.Runtime.Intrinsics.X86.Avx512F.IsSupported))
        {
            Assert.Inconclusive("FusedTranspose 3-pass Box Blur 僅於支援 AVX2/AVX-512 之執行環境啟用。");
        }
        byte[] srcPx = new byte[w * h * 4];
        var rng = new Random((w * 31) + h);
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            srcPx[o] = (byte)rng.Next(256);
            srcPx[o + 1] = (byte)rng.Next(256);
            srcPx[o + 2] = (byte)rng.Next(256);
            srcPx[o + 3] = 255;
        }
        var src = new RgbaImage(w, h, srcPx, hasNonOpaqueAlpha: false);
        ImageFilter.ComputeBoxRadii3Pass(sigma, out int r0, out int r1, out int r2);
        int rx0 = Math.Min(r0, w - 1), rx1 = Math.Min(r1, w - 1), rx2 = Math.Min(r2, w - 1);
        int ry0 = Math.Min(r0, h - 1), ry1 = Math.Min(r1, h - 1), ry2 = Math.Min(r2, h - 1);

        // Act
        bool usedFused = ImageFilter.TryProcessOpaqueFusedTranspose3PassBoxBlur(src, w, h, rx0, rx1, rx2, ry0, ry1, ry2, out RgbaImage fused);
        byte[] expected = Reference3PassBoxBlur(srcPx, w, h, rx0, rx1, rx2, ry0, ry1, ry2);

        // Assert
        Assert.IsTrue(usedFused);
        CollectionAssert.AreEqual(expected, fused.RgbaPixels);
    }

    private static byte[] Reference3PassBoxBlur(byte[] src, int w, int h, int rx0, int rx1, int rx2, int ry0, int ry1, int ry2)
    {
        byte[] a = (byte[])src.Clone();
        byte[] b = new byte[src.Length];
        BoxPassV(a, b, w, h, ry0);
        BoxPassV(b, a, w, h, ry1);
        BoxPassV(a, b, w, h, ry2);
        BoxPassH(b, a, w, h, rx0);
        BoxPassH(a, b, w, h, rx1);
        BoxPassH(b, a, w, h, rx2);
        for (int i = 3; i < a.Length; i += 4) a[i] = 255;
        return a;

        static void BoxPassH(byte[] s, byte[] d, int width, int height, int r)
        {
            int k = (2 * r) + 1;
            ushort recip = (ushort)((65536 + k - 1) / k);
            for (int y = 0; y < height; y++)
            {
                int row = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        int sum = 0;
                        for (int dx = -r; dx <= r; dx++)
                            sum += s[row + (Math.Clamp(x + dx, 0, width - 1) * 4) + c];
                        d[row + (x * 4) + c] = (byte)(((sum + r) * recip) >> 16);
                    }
                }
            }
        }

        static void BoxPassV(byte[] s, byte[] d, int width, int height, int r)
        {
            int k = (2 * r) + 1;
            ushort recip = (ushort)((65536 + k - 1) / k);
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        int sum = 0;
                        for (int dy = -r; dy <= r; dy++)
                            sum += s[((Math.Clamp(y + dy, 0, height - 1) * width) + x) * 4 + c];
                        d[((y * width) + x) * 4 + c] = (byte)(((sum + r) * recip) >> 16);
                    }
                }
            }
        }
    }

    /// <summary>驗證精確 GSUB bitset 與非 ASCII BMP 快取在含破折號（U+2014）字串上與完整排版量測結果一致。</summary>
    [TestMethod]
    public void Given_TextWithEmDash_When_MeasuringFastPath_Then_MatchesFullShapedAdvanceWidth()
    {
        // Arrange
        var registry = new FontRegistry();
        string text = "01. Morion Graphics v1.0.0 — Pure .NET 10 NativeAOT 2D Engine";
        var style = new TextStyle("Segoe UI", 16f, Color.Black);
        var shapedStyle = style with { Features = OpenTypeFeatures.Ligatures };

        // Act
        float fastWidth = TextLayoutEngine.MeasureText(text, in style, 0f, registry).Width;
        float shapedWidth = TextLayoutEngine.MeasureText(text, in shapedStyle, 0f, registry).Width;

        // Assert
        Assert.IsTrue(fastWidth > 100f);
        Assert.AreEqual(shapedWidth, fastWidth, 0.5f);
    }

    /// <summary>驗證含標準拉丁連字（ffi/ffl/fi/fl）與破折號的字串在零配置快速路徑下與完整整形量測寬度一致。</summary>
    [TestMethod]
    public void Given_LatinLigaturesAndEmDash_When_MeasuringFastPath_Then_MatchesFullShapedWidth()
    {
        // Arrange
        string text = "03. Efficient offline profile — workflow affinity & final baffle";
        var fastStyle = new TextStyle("Segoe UI", 18f, Color.Black, Weight: 400);
        var fullStyle = fastStyle with { Features = OpenTypeFeatures.Ligatures };

        // Act
        float fastWidth = TextLayoutEngine.MeasureText(text, in fastStyle).Width;
        float fullWidth = TextLayoutEngine.MeasureText(text, in fullStyle).Width;

        // Assert
        Assert.IsTrue(fastWidth > 300f);
        Assert.AreEqual(fullWidth, fastWidth, 0.05f);
    }

    /// <summary>驗證拉丁連字快速路徑搭配正字距（LetterSpacing）時，輸出字形數扣減與完整整形路徑一致。</summary>
    [TestMethod]
    public void Given_LatinLigaturesWithLetterSpacing_When_MeasuringFastPath_Then_MatchesFullShapedWidth()
    {
        // Arrange
        string text = "Efficient offline workflow baffle";
        var fastStyle = new TextStyle("Segoe UI", 18f, Color.Black, Weight: 400, LetterSpacing: 2.0f);
        var fullStyle = fastStyle with { Features = OpenTypeFeatures.Ligatures };

        // Act
        float fastWidth = TextLayoutEngine.MeasureText(text, in fastStyle).Width;
        float fullWidth = TextLayoutEngine.MeasureText(text, in fullStyle).Width;

        // Assert
        Assert.IsTrue(fastWidth > 200f);
        Assert.AreEqual(fullWidth, fastWidth, 0.05f);
    }

    /// <summary>驗證拉丁連字後接阿拉伯文 RTL 字元時會安全退回完整 BiDi 整形路徑且寬度與完整路徑一致。</summary>
    [TestMethod]
    public void Given_LatinLigaturesFollowedByArabicRtl_When_MeasuringText_Then_MatchesFullShapedWidth()
    {
        // Arrange
        string text = "Efficient مرحبا offline";
        var defaultStyle = new TextStyle("Segoe UI", 18f, Color.Black, Weight: 400);
        var fullStyle = defaultStyle with { Features = OpenTypeFeatures.Ligatures };

        // Act
        float defaultWidth = TextLayoutEngine.MeasureText(text, in defaultStyle).Width;
        float fullWidth = TextLayoutEngine.MeasureText(text, in fullStyle).Width;

        // Assert
        Assert.IsTrue(defaultWidth > 80f);
        Assert.AreEqual(fullWidth, defaultWidth, 0.05f);
    }

    /// <summary>驗證暖機後在單行量測含拉丁連字與破折號字串時達成嚴格零 GC 配置（0 B）。</summary>
    [TestMethod]
    public void Given_WarmedUpLatinLigatureText_When_MeasuringSingleLine_Then_AllocatesZeroBytes()
    {
        // Arrange
        string text = "03. Efficient offline profile — workflow affinity & final baffle";
        var style = new TextStyle("Segoe UI", 18f, Color.Black, Weight: 400);
        for (int i = 0; i < 8; i++)
        {
            _ = TextLayoutEngine.MeasureText(text, in style);
        }

        // Act
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        float totalWidth = 0f;
        for (int i = 0; i < 64; i++)
        {
            totalWidth += TextLayoutEngine.MeasureText(text, in style).Width;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        // Assert
        Assert.IsTrue(totalWidth > 0f);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證未啟用系統探索且未註冊任何字型的空 FontRegistry 查詢 HasAnySystemOrRegisteredFont 應回傳 false。</summary>
    [TestMethod]
    public void Given_EmptyFontRegistryWithoutSystemDiscovery_When_CheckingHasAnySystemOrRegisteredFont_Then_ReturnsFalse()
    {
        // Arrange
        var registry = new FontRegistry(discoverSystemFonts: false);

        // Act
        bool hasAny = registry.HasAnySystemOrRegisteredFont;

        // Assert
        Assert.IsFalse(hasAny);
    }

    /// <summary>驗證系統字型 FontRegistry 查詢 HasAnySystemOrRegisteredFont 在無鎖快取路徑下應穩定回傳 true。</summary>
    [TestMethod]
    public void Given_DefaultSystemFontRegistry_When_CheckingHasAnySystemOrRegisteredFontRepeatedly_Then_ReturnsTrue()
    {
        // Arrange
        FontRegistry registry = FontRegistry.Default;
        _ = registry.HasAnySystemOrRegisteredFont;

        // Act
        bool hasAny = registry.HasAnySystemOrRegisteredFont;

        // Assert
        Assert.IsTrue(hasAny);
    }

    /// <summary>驗證 ApplyLatinLigaturesWithMask 在遮罩為 0 時直接回傳原字串參考且不配置新字串。</summary>
    [TestMethod]
    public void Given_ZeroLigatureMask_When_ApplyLatinLigaturesWithMask_Then_ReturnsSameStringInstance()
    {
        // Arrange
        string text = "Efficient offline profile";

        // Act
        string result = BiDiShapingEngine.ApplyLatinLigaturesWithMask(text, 0);

        // Assert
        Assert.AreSame(text, result);
    }

    /// <summary>驗證 ApplyLatinLigaturesWithMask 在 5 種連字位元皆啟用時依 ffi/ffl/fi/fl/ff 優先序替換為對應連字碼點。</summary>
    [TestMethod]
    public void Given_AllFiveLigatureBits_When_ApplyLatinLigaturesWithMask_Then_ReplacesAllStandardLigatures()
    {
        // Arrange
        string text = "ffi ffl fi fl ff";
        const byte allMask = 0b11111;

        // Act
        string result = BiDiShapingEngine.ApplyLatinLigaturesWithMask(text, allMask);

        // Assert
        Assert.AreEqual("\uFB03 \uFB04 \uFB01 \uFB02 \uFB00", result);
    }

    /// <summary>驗證 ApplyLatinLigaturesWithMask 缺少三字元連字但具備雙字元連字時，應與 ApplyLatinLigatures 維持相同回退順序。</summary>
    [TestMethod]
    public void Given_DoubleLigatureMaskOnly_When_ApplyLatinLigaturesWithMask_Then_MatchesDelegateReferenceBehavior()
    {
        // Arrange
        string text = "offline affinity";
        const byte doubleOnlyMask = (1 << 0) | (1 << 1) | (1 << 2);
        string expected = BiDiShapingEngine.ApplyLatinLigatures(text, cp => cp is 0xFB00 or 0xFB01 or 0xFB02);

        // Act
        string actual = BiDiShapingEngine.ApplyLatinLigaturesWithMask(text, doubleOnlyMask);

        // Assert
        Assert.AreEqual(expected, actual);
    }
}
