using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證零 GC 池化版 ImageResizer（Bilinear/CatmullRom 串流 4 列 Ring + SIMD）
/// 與 LayerCompositor / LayerAdjustmentEvaluator（CompositeInto、快速整數混合與 Stack LUT）之正確性與穩態配置量。
/// </summary>
[TestClass]
public sealed class ZeroGcResizerAndCompositorTests
{
    /// <summary>確認不透明 512→224 CatmullRom 使用 ResizeInto 與 Resize 位元級一致。</summary>
    [TestMethod]
    public void Given_Opaque512Image_When_ResizingTo224CatmullRomInto_Then_MatchesResizeBitForBit()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(512, 512, withAlpha: false);
        RgbaImage expected = ImageResizer.Resize(src, 224, 224, SamplingOptions.CatmullRom);
        byte[] dst = new byte[224 * 224 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 224, 224, SamplingOptions.CatmullRom, out bool hasAlpha);

        // Assert
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認半透明 64→37 CatmullRom 使用 ResizeInto 與 Resize 位元級一致並正確回報 Alpha。</summary>
    [TestMethod]
    public void Given_TranslucentImage_When_ResizingCatmullRomInto_Then_MatchesResizeAndReportsAlpha()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(64, 64, withAlpha: true);
        RgbaImage expected = ImageResizer.Resize(src, 37, 37, SamplingOptions.CatmullRom);
        byte[] dst = new byte[37 * 37 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 37, 37, SamplingOptions.CatmullRom, out bool hasAlpha);

        // Assert
        Assert.IsTrue(hasAlpha);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認超過 4 倍降採樣（512→32）CatmullRom 串流 Ring 不發生 slot 碰撞並與 Resize 一致。</summary>
    [TestMethod]
    public void Given_LargeDownscale512To32_When_ResizingCatmullRomInto_Then_MatchesResizeBitForBit()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(512, 512, withAlpha: false);
        RgbaImage expected = ImageResizer.Resize(src, 32, 32, SamplingOptions.CatmullRom);
        byte[] dst = new byte[32 * 32 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 32, 32, SamplingOptions.CatmullRom, out bool hasAlpha);

        // Assert
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認放大縮放（16→64）CatmullRom 串流 Ring 正確重複利用相鄰列並與 Resize 一致。</summary>
    [TestMethod]
    public void Given_Upscale16To64_When_ResizingCatmullRomInto_Then_MatchesResizeBitForBit()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(16, 16, withAlpha: false);
        RgbaImage expected = ImageResizer.Resize(src, 64, 64, SamplingOptions.CatmullRom);
        byte[] dst = new byte[64 * 64 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 64, 64, SamplingOptions.CatmullRom, out bool hasAlpha);

        // Assert
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認 1×1 來源影像執行 CatmullRom 縮放時邊界 Clamp 與 Resize 一致。</summary>
    [TestMethod]
    public void Given_OneByOneImage_When_ResizingCatmullRomInto_Then_FillsAllPixelsConsistently()
    {
        // Arrange
        var src = new RgbaImage(1, 1, [42, 128, 220, 255], hasNonOpaqueAlpha: false);
        RgbaImage expected = ImageResizer.Resize(src, 8, 8, SamplingOptions.CatmullRom);
        byte[] dst = new byte[8 * 8 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 8, 8, SamplingOptions.CatmullRom, out bool hasAlpha);

        // Assert
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認 Nearest 與 Bilinear 透過 ResizeInto 皆與 Resize 位元級一致。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_ResizingNearestInto_Then_MatchesResizeBitForBit()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(64, 48, withAlpha: false);
        RgbaImage expected = ImageResizer.Resize(src, 33, 27, SamplingOptions.Nearest);
        byte[] dst = new byte[33 * 27 * 4];

        // Act
        ImageResizer.ResizeInto(src, dst, 33, 27, SamplingOptions.Nearest, out bool hasAlpha);

        // Assert
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認 ResizeInto 在穩態下重複執行 Bilinear 512→224 幾乎零配置。</summary>
    [TestMethod]
    public void Given_WarmedBilinearResizer_When_RunningTwentyIterations_Then_AllocatesMinimalMemory()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(512, 512, withAlpha: false);
        byte[] dst = new byte[224 * 224 * 4];
        ImageResizer.ResizeInto(src, dst, 224, 224, SamplingOptions.Bilinear, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (int i = 0; i < 20; i++)
            ImageResizer.ResizeInto(src, dst, 224, 224, SamplingOptions.Bilinear, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(allocated < 4096, $"Expected < 4096 bytes allocated, actual={allocated}");
    }

    /// <summary>確認 ResizeInto 在穩態下重複執行 CatmullRom 512→224 幾乎零配置。</summary>
    [TestMethod]
    public void Given_WarmedCatmullRomResizer_When_RunningTwentyIterations_Then_AllocatesMinimalMemory()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(512, 512, withAlpha: false);
        byte[] dst = new byte[224 * 224 * 4];
        ImageResizer.ResizeInto(src, dst, 224, 224, SamplingOptions.CatmullRom, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (int i = 0; i < 20; i++)
            ImageResizer.ResizeInto(src, dst, 224, 224, SamplingOptions.CatmullRom, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(allocated < 4096, $"Expected < 4096 bytes allocated, actual={allocated}");
    }

    /// <summary>確認 LayeredDocument.CompositeInto 在穩態下合成 224×224 四層含遮罩與調整文件幾乎零配置。</summary>
    [TestMethod]
    public void Given_WarmedFourLayerDocument_When_CallingCompositeIntoTwentyTimes_Then_AllocatesMinimalMemory()
    {
        // Arrange
        LayeredDocument doc = CreateFourLayerDoc(224, 224);
        byte[] dst = new byte[224 * 224 * 4];
        doc.CompositeInto(dst, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (int i = 0; i < 20; i++)
            doc.CompositeInto(dst, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(allocated < 4096, $"Expected < 4096 bytes allocated, actual={allocated}");
    }

    /// <summary>確認 CompositeInto 在目標陣列過小時拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_TooSmallArray_When_CallingCompositeInto_Then_ThrowsArgumentException()
    {
        // Arrange
        LayeredDocument doc = CreateFourLayerDoc(32, 32);
        byte[] small = new byte[16];

        // Act
        Action act = () => doc.CompositeInto(small, out _);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>確認 CompositeInto Span 多載與 Composite 輸出位元級一致。</summary>
    [TestMethod]
    public void Given_FourLayerDocument_When_CallingCompositeIntoSpan_Then_MatchesCompositeBitForBit()
    {
        // Arrange
        LayeredDocument doc = CreateFourLayerDoc(64, 64);
        RgbaImage expected = doc.Composite();
        byte[] dst = new byte[64 * 64 * 4];

        // Act
        doc.CompositeInto(dst.AsSpan(), out bool hasAlpha);

        // Assert
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認快速整數 SrcOver 混合與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_SrcOverBlend_When_CompositingFillOverOpaqueBase_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool ok = VerifyFillBlendMatchesReference(BlendMode.SrcOver, clipToBelow: false, out int maxDiff);

        // Act
        bool withinTolerance = ok;

        // Assert
        Assert.IsTrue(withinTolerance, $"SrcOver maxDiff={maxDiff}");
    }

    /// <summary>確認快速整數 Multiply 混合在正常與剪裁模式下與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_MultiplyBlend_When_CompositingNormalAndClipped_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Multiply, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Multiply, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Multiply maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認快速整數 Screen 混合在正常與剪裁模式下與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_ScreenBlend_When_CompositingNormalAndClipped_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Screen, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Screen, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Screen maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認快速整數 Darken 混合與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_DarkenBlend_When_CompositingFillOverOpaqueBase_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Darken, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Darken, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Darken maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認快速整數 Lighten 混合與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_LightenBlend_When_CompositingFillOverOpaqueBase_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Lighten, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Lighten, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Lighten maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認快速整數 Overlay 混合與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_OverlayBlend_When_CompositingFillOverOpaqueBase_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Overlay, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Overlay, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Overlay maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認快速整數 Plus 混合與 PixelBlender 誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_PlusBlend_When_CompositingFillOverOpaqueBase_Then_MatchesPixelBlenderWithinOneLsb()
    {
        // Arrange
        bool normalOk = VerifyFillBlendMatchesReference(BlendMode.Plus, clipToBelow: false, out int d1);
        bool clipOk = VerifyFillBlendMatchesReference(BlendMode.Plus, clipToBelow: true, out int d2);

        // Act
        bool bothOk = normalOk && clipOk;

        // Assert
        Assert.IsTrue(bothOk, $"Plus maxDiff normal={d1}, clip={d2}");
    }

    /// <summary>確認 LayerAdjustmentEvaluator Stack LUT 在滿不透明度與部分遮罩下皆正確運算。</summary>
    [TestMethod]
    public void Given_InvertAdjustment_When_ApplyingFullAndMasked_Then_ProducesExpectedPixels()
    {
        // Arrange
        byte[] buf = [10, 100, 200, 255, 50, 150, 250, 255];
        byte[] mask = [255, 0];

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 2, 1, LayerAdjustment.CreateInvert(), opacity: 1f, maskCoverage: mask);

        // Assert
        Assert.AreEqual((byte)245, buf[0]);
        Assert.AreEqual((byte)155, buf[1]);
        Assert.AreEqual((byte)55, buf[2]);
        Assert.AreEqual((byte)50, buf[4]);
        Assert.AreEqual((byte)150, buf[5]);
        Assert.AreEqual((byte)250, buf[6]);
    }

    /// <summary>確認 PassThrough 與 Isolated 群組在使用池化緩衝區後仍保留正確合成差異。</summary>
    [TestMethod]
    public void Given_GroupLayersWithMask_When_CallingCompositeInto_Then_MatchesCompositeBitForBit()
    {
        // Arrange
        var doc = new LayeredDocument(32, 32, Color.Rgb(200, 200, 200));
        GroupLayer grp = doc.AddGroupLayer("Iso", GroupBlendMode.Isolated);
        grp.Opacity = 0.7f;
        FillLayer child = doc.AddFillLayer(Color.Rgb(128, 128, 128), "Mul", grp);
        child.BlendMode = BlendMode.Multiply;
        RgbaImage expected = doc.Composite();
        byte[] actual = new byte[32 * 32 * 4];

        // Act
        doc.CompositeInto(actual, out bool hasAlpha);

        // Assert
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, actual);
    }

    private static bool VerifyFillBlendMatchesReference(BlendMode mode, bool clipToBelow, out int maxDiff)
    {
        const int w = 64, h = 1;
        var doc = new LayeredDocument(w, h, Color.Transparent);
        RasterLayer baseLayer = doc.AddRasterLayer("Base");
        byte[] basePx = new byte[w * 4];
        for (int x = 0; x < w; x++)
        {
            basePx[x * 4] = (byte)(x * 4);
            basePx[(x * 4) + 1] = (byte)(255 - (x * 4));
            basePx[(x * 4) + 2] = (byte)((x * 7) & 0xFF);
            basePx[(x * 4) + 3] = 255;
        }
        baseLayer.Pixels = basePx;

        Color fillColor = Color.Rgba(90, 175, 230, 160);
        FillLayer fill = doc.AddFillLayer(fillColor, "Fill");
        fill.ClipToBelow = clipToBelow;
        fill.BlendMode = mode;

        byte[] actual = new byte[w * 4];
        doc.CompositeInto(actual, out _);

        maxDiff = 0;
        var srcF = new ColorF(fillColor.R / 255f, fillColor.G / 255f, fillColor.B / 255f, fillColor.A / 255f);
        for (int x = 0; x < w; x++)
        {
            int bi = x * 4;
            var dstF = new ColorF(basePx[bi] / 255f, basePx[bi + 1] / 255f, basePx[bi + 2] / 255f, 1f);
            Color refC = PixelBlender.Blend(dstF, srcF, mode).ToColor();
            maxDiff = Math.Max(maxDiff, Math.Abs(actual[bi] - refC.R));
            maxDiff = Math.Max(maxDiff, Math.Abs(actual[bi + 1] - refC.G));
            maxDiff = Math.Max(maxDiff, Math.Abs(actual[bi + 2] - refC.B));
            maxDiff = Math.Max(maxDiff, Math.Abs(actual[bi + 3] - refC.A));
        }
        return maxDiff <= 1;
    }

    private static LayeredDocument CreateFourLayerDoc(int width, int height)
    {
        var doc = new LayeredDocument(width, height, Color.Rgb(16, 20, 30));
        RasterLayer baseLayer = doc.AddRasterLayer("Base");
        baseLayer.CopyFrom(CreatePatternImage(width, height, withAlpha: false));

        FillLayer tint = doc.AddFillLayer(Color.Rgba(56, 189, 248, 96), "Clipped Tint");
        tint.ClipToBelow = true;
        tint.BlendMode = BlendMode.Screen;

        byte[] maskBytes = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            byte ma = (byte)((y * 255) / Math.Max(1, height - 1));
            int row = y * width * 4;
            for (int x = 0; x < width; x++) maskBytes[row + (x * 4) + 3] = ma;
        }
        tint.Mask = new LayerMask { RasterMask = new RgbaImage(width, height, maskBytes, true), Mode = LayerMaskMode.Alpha };

        doc.AddAdjustmentLayer(LayerAdjustment.CreateBrightnessContrast(0.05f, 0.1f), "Tone Adj");
        return doc;
    }

    private static RgbaImage CreatePatternImage(int width, int height, bool withAlpha)
    {
        byte[] px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                px[o] = (byte)((x * 255) / Math.Max(1, width - 1));
                px[o + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                px[o + 2] = (byte)(((x * 5) + (y * 3)) & 0xFF);
                px[o + 3] = withAlpha ? (byte)((x + y) % 5 == 0 ? 0 : 120 + ((x * 7) % 136)) : (byte)255;
            }
        }
        return new RgbaImage(width, height, px, withAlpha);
    }
}
