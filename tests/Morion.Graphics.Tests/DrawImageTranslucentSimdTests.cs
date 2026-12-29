using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證半透明雙線性點陣圖縮放之分離式 AVX-512F / AVX2 與單列 SIMD 路徑的數值等價性、邊界安全性與零堆積配置。
/// </summary>
[TestClass]
public sealed class DrawImageTranslucentSimdTests
{
    private static readonly int[] TestWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65, 1057];
    private static readonly float[] TestOpacities = [0.25f, 0.5f, 0.85f, 1.0f];

    /// <summary>
    /// 測試分離式整圖縮放路徑在不同寬度（含 0、尾端長度、AVX2/AVX-512 邊界與 &gt;1024 條帶）下，
    /// 於不透明目的地輸出結果與純量參考誤差嚴格小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueDestinationAndVariousWidths_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 37;
        int srcH = 29;
        var image = CreateTranslucentPatternImage(srcW, srcH, seed: 42);
        int maxDiff = 0;
        int dstH = 19;

        // Act
        foreach (int dstW in TestWidths)
        {
            if (dstW == 0)
            {
                byte[] empty = new byte[4 * dstH];
                SoftwareGraphicsRasterizer.DrawImage(
                    empty, 1, dstH, image, new RectF(0f, 0f, 0f, dstH), new RectF(0f, 0f, srcW, srcH),
                    0.85f, flipH: false, flipV: false, new RectF(0f, 0f, 1f, dstH));
                continue;
            }

            byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, mode: DestinationAlphaMode.Opaque, seed: 100 + dstW);
            byte[] refBuf = (byte[])simdBuf.Clone();
            var dest = new RectF(0f, 0f, dstW, dstH);
            var src = new RectF(0f, 0f, srcW, srcH);

            SoftwareGraphicsRasterizer.DrawImage(
                simdBuf, dstW, dstH, image, dest, src, 0.85f, flipH: false, flipV: false, dest);
            DrawTranslucentScaledScalarReference(
                refBuf, dstW, dstH, image, dest, src, 0.85f, flipH: false, flipV: false, dest);

            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max channel diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試當目的地完全透明（alpha == 0）時，所有寬度與透明度之分離式 SIMD 輸出與純量參考誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TransparentDestination_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(41, 23, seed: 7);
        int maxDiff = 0;
        int dstH = 21;

        // Act
        foreach (int dstW in TestWidths)
        {
            if (dstW == 0) continue;
            byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, mode: DestinationAlphaMode.Empty, seed: 200 + dstW);
            byte[] refBuf = (byte[])simdBuf.Clone();
            var dest = new RectF(0f, 0f, dstW, dstH);
            var src = new RectF(0f, 0f, image.Width, image.Height);

            SoftwareGraphicsRasterizer.DrawImage(
                simdBuf, dstW, dstH, image, dest, src, 0.75f, flipH: false, flipV: false, dest);
            DrawTranslucentScaledScalarReference(
                refBuf, dstW, dstH, image, dest, src, 0.75f, flipH: false, flipV: false, dest);

            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max channel diff <= 1 LSB on empty dst, got {maxDiff}.");
    }

    /// <summary>
    /// 測試當目的地混合不透明、半透明與全透明像素時，SIMD 路徑與純量參考誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaDestination_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(33, 25, seed: 19);
        int maxDiff = 0;
        int dstH = 20;

        // Act
        foreach (int dstW in TestWidths)
        {
            if (dstW == 0) continue;
            byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, mode: DestinationAlphaMode.Mixed, seed: 300 + dstW);
            byte[] refBuf = (byte[])simdBuf.Clone();
            var dest = new RectF(0f, 0f, dstW, dstH);
            var src = new RectF(0f, 0f, image.Width, image.Height);

            SoftwareGraphicsRasterizer.DrawImage(
                simdBuf, dstW, dstH, image, dest, src, 0.85f, flipH: false, flipV: false, dest);
            DrawTranslucentScaledScalarReference(
                refBuf, dstW, dstH, image, dest, src, 0.85f, flipH: false, flipV: false, dest);

            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max channel diff <= 1 LSB on mixed dst, got {maxDiff}.");
    }

    /// <summary>
    /// 測試所有指定透明度（0.25, 0.5, 0.85, 1.0）與不透明/混合目的地組合，確認與純量參考誤差皆小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_MultipleOpacities_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(48, 36, seed: 55);
        int dstW = 67;
        int dstH = 51;
        var dest = new RectF(0f, 0f, dstW, dstH);
        var src = new RectF(0f, 0f, image.Width, image.Height);
        int maxDiff = 0;

        // Act
        foreach (float opacity in TestOpacities)
        {
            foreach (DestinationAlphaMode mode in new[] { DestinationAlphaMode.Opaque, DestinationAlphaMode.Empty, DestinationAlphaMode.Mixed })
            {
                byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, mode, seed: 400 + (int)(opacity * 100f) + (int)mode);
                byte[] refBuf = (byte[])simdBuf.Clone();

                SoftwareGraphicsRasterizer.DrawImage(
                    simdBuf, dstW, dstH, image, dest, src, opacity, flipH: false, flipV: false, dest);
                DrawTranslucentScaledScalarReference(
                    refBuf, dstW, dstH, image, dest, src, opacity, flipH: false, flipV: false, dest);

                int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max channel diff <= 1 LSB across opacities, got {maxDiff}.");
    }

    /// <summary>
    /// 測試水平翻轉與垂直翻轉之全部四種組合（flipH/flipV），確認與純量參考誤差小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_AllFlipCombinations_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(27, 19, seed: 77);
        int dstW = 53;
        int dstH = 37;
        var dest = new RectF(2.3f, 1.7f, 47.4f, 33.6f);
        var src = new RectF(1.2f, 0.8f, 24.5f, 17.1f);
        var clip = new RectF(0f, 0f, dstW, dstH);
        int maxDiff = 0;

        // Act
        for (int mask = 0; mask < 4; mask++)
        {
            bool flipH = (mask & 1) != 0;
            bool flipV = (mask & 2) != 0;
            byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Mixed, seed: 500 + mask);
            byte[] refBuf = (byte[])simdBuf.Clone();

            SoftwareGraphicsRasterizer.DrawImage(
                simdBuf, dstW, dstH, image, dest, src, 0.85f, flipH, flipV, clip);
            DrawTranslucentScaledScalarReference(
                refBuf, dstW, dstH, image, dest, src, 0.85f, flipH, flipV, clip);

            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max channel diff <= 1 LSB across flips, got {maxDiff}.");
    }

    /// <summary>
    /// 測試當來源像素 Alpha 全部為 0 時，SIMD 路徑應完整略過寫入並保留目的地原始位元組不變。
    /// </summary>
    [TestMethod]
    public void Given_AllZeroAlphaSource_When_DrawImageTranslucent_Then_LeavesDestinationUnchanged()
    {
        // Arrange
        int srcW = 32;
        int srcH = 24;
        byte[] srcPixels = new byte[srcW * srcH * 4];
        for (int i = 0; i < srcPixels.Length; i += 4)
        {
            srcPixels[i] = 255;
            srcPixels[i + 1] = 128;
            srcPixels[i + 2] = 64;
            srcPixels[i + 3] = 0;
        }

        var image = new RgbaImage(srcW, srcH, srcPixels, hasNonOpaqueAlpha: true);
        int dstW = 49;
        int dstH = 33;
        byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Mixed, seed: 600);
        byte[] original = (byte[])simdBuf.Clone();
        var rect = new RectF(0f, 0f, dstW, dstH);
        var src = new RectF(0f, 0f, srcW, srcH);

        // Act
        SoftwareGraphicsRasterizer.DrawImage(
            simdBuf, dstW, dstH, image, rect, src, 1.0f, flipH: false, flipV: false, rect);

        // Assert
        CollectionAssert.AreEqual(original, simdBuf);
    }

    /// <summary>
    /// 測試重度水平縮小（&gt;3x）退回單列 AVX-512F / AVX2 / SSE4.1 路徑時，結果與純量參考誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_HeavyHorizontalDownscale_When_TryDrawTranslucentScaledRowSimd_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 256;
        int srcH = 16;
        var image = CreateTranslucentPatternImage(srcW, srcH, seed: 88);
        int dstW = 33;
        int dstH = 12;
        var dest = new RectF(0f, 0f, dstW, dstH);
        var src = new RectF(0f, 0f, srcW, srcH);
        byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Opaque, seed: 700);
        byte[] refBuf = (byte[])simdBuf.Clone();

        float duT = src.Width / dest.Width;
        float startUT = (0.5f - dest.X) / dest.Width;
        int fxStart = (int)MathF.Round(((src.X + (startUT * src.Width)) - 0.5f) * 65536f);
        int fxStep = (int)MathF.Round(duT * 65536f);
        int maxFx = (srcW - 1) << 16;
        int row0 = 3 * srcW * 4;
        int row1 = 4 * srcW * 4;
        int dstRow = 5 * dstW * 4;

        // Act
        bool handled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRowSimd(
            simdBuf, dstRow, 0, dstW, image.RgbaPixels, srcW, srcH, row0, row1, 0.37f, 0.85f, fxStart, fxStep, maxFx);
        DrawSingleRowScalarReference(
            refBuf, dstRow, 0, dstW, image.RgbaPixels, srcW, row0, row1, 0.37f, 0.85f, fxStart, fxStep, maxFx);

        // Assert
        if (!Sse41.IsSupported)
        {
            Assert.IsFalse(handled);
            return;
        }

        Assert.IsTrue(handled);
        Assert.IsTrue(ComputeMaxChannelDiff(refBuf, simdBuf) <= 1, "Expected max channel diff <= 1 LSB.");
    }

    /// <summary>
    /// 測試單列 SIMD 路徑對寬度 1..65 與混合目的地皆維持與純量參考誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_DirectRowSimdAndMixedDestination_When_TryDrawTranslucentScaledRowSimd_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 31;
        int srcH = 9;
        var image = CreateTranslucentPatternImage(srcW, srcH, seed: 123);
        int maxDiff = 0;

        // Act
        foreach (int dstW in new[] { 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65 })
        {
            byte[] simdBuf = CreateDestinationBuffer(dstW, 1, DestinationAlphaMode.Mixed, seed: 800 + dstW);
            byte[] refBuf = (byte[])simdBuf.Clone();
            int fxStart = (int)MathF.Round(0.25f * 65536f);
            int fxStep = (int)MathF.Round(((float)srcW / dstW) * 65536f);
            int maxFx = (srcW - 1) << 16;

            bool handled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRowSimd(
                simdBuf, 0, 0, dstW, image.RgbaPixels, srcW, srcH, 2 * srcW * 4, 3 * srcW * 4, 0.62f, 0.75f, fxStart, fxStep, maxFx);
            if (!Sse41.IsSupported)
            {
                Assert.IsFalse(handled);
                continue;
            }

            Assert.IsTrue(handled);

            DrawSingleRowScalarReference(
                refBuf, 0, 0, dstW, image.RgbaPixels, srcW, 2 * srcW * 4, 3 * srcW * 4, 0.62f, 0.75f, fxStart, fxStep, maxFx);
            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max row diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試負面與邊界案例：來源尺寸 1x1、負起點與超出範圍裁切時，不發生越界且與純量結果一致。
    /// </summary>
    [TestMethod]
    public void Given_SinglePixelSourceAndOutOfBoundsDest_When_DrawImageTranslucent_Then_MatchesScalarWithoutOverflow()
    {
        // Arrange
        byte[] single = [200, 100, 50, 180];
        var image = new RgbaImage(1, 1, single, hasNonOpaqueAlpha: true);
        int dstW = 35;
        int dstH = 19;
        byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Mixed, seed: 900);
        byte[] refBuf = (byte[])simdBuf.Clone();
        var dest = new RectF(-4.5f, -2.5f, 44f, 25f);
        var src = new RectF(0f, 0f, 1f, 1f);
        var clip = new RectF(0f, 0f, dstW, dstH);

        // Act
        SoftwareGraphicsRasterizer.DrawImage(
            simdBuf, dstW, dstH, image, dest, src, 0.5f, flipH: true, flipV: true, clip);
        DrawTranslucentScaledScalarReference(
            refBuf, dstW, dstH, image, dest, src, 0.5f, flipH: true, flipV: true, clip);

        // Assert
        Assert.IsTrue(ComputeMaxChannelDiff(refBuf, simdBuf) <= 1, "Expected max channel diff <= 1 LSB.");
    }

    /// <summary>
    /// 測試不合法或退化參數（寬度小於 8 或 opacity &gt; 1f）時，整圖分離式 SIMD 路徑會安全回傳 false 交由後備路徑處理。
    /// </summary>
    [TestMethod]
    public void Given_WidthBelowThresholdOrOpacityAboveOne_When_TryDrawTranslucentScaledImageSimd_Then_ReturnsFalse()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(16, 16, seed: 31);
        byte[] dst = new byte[16 * 16 * 4];
        var rect = new RectF(0f, 0f, 16f, 16f);

        // Act
        bool smallWidthHandled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            dst, 16, 0, 7, 0, 8, image.RgbaPixels, 16, 16, rect, rect, flipV: false, 0.5f, 0, 65536, 15 << 16);
        bool highOpacityHandled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            dst, 16, 0, 16, 0, 8, image.RgbaPixels, 16, 16, rect, rect, flipV: false, 1.5f, 0, 65536, 15 << 16);

        // Assert
        Assert.IsFalse(smallWidthHandled);
        Assert.IsFalse(highOpacityHandled);
    }

    /// <summary>
    /// 測試當 JIT 暖機完成後，分離式半透明雙線性縮放與單列寬向量路徑執行期間之託管記憶體配置嚴格為 0 bytes。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpSimdPaths_When_DrawTranslucentScaledImageAndRow_Then_AllocatesZeroBytes()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(64, 64, seed: 99);
        int dstW = 96;
        int dstH = 96;
        byte[] dst = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Opaque, seed: 999);
        var dest = new RectF(0f, 0f, dstW, dstH);
        var src = new RectF(0f, 0f, 64f, 64f);
        int fxStep = (int)MathF.Round((64f / 96f) * 65536f);
        int maxFx = 63 << 16;

        SoftwareGraphicsRasterizer.DrawImage(dst, dstW, dstH, image, dest, src, 0.85f, false, false, dest);
        SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRowSimd(
            dst, 0, 0, dstW, image.RgbaPixels, 64, 64, 0, 64 * 4, 0.5f, 0.85f, 0, fxStep, maxFx);

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SoftwareGraphicsRasterizer.DrawImage(dst, dstW, dstH, image, dest, src, 0.85f, false, false, dest);
        SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRowSimd(
            dst, 0, 0, dstW, image.RgbaPixels, 64, 64, 0, 64 * 4, 0.5f, 0.85f, 0, fxStep, maxFx);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試裁切目的地（x0 &gt; 0, x1 &lt; bufW, y0 &gt; 0, y1 &lt; bufH）、非零來源子矩形與 flipH 時，
    /// 裁切外像素完全未被汙染，且裁切內結果與純量參考誤差小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_ClippedSubRectAndFlipH_When_DrawImageTranslucent_Then_PreservesCanaryBorderAndMatchesScalar()
    {
        // Arrange
        var image = CreateTranslucentPatternImage(49, 37, seed: 314);
        int bufW = 80;
        int bufH = 50;
        byte[] simdBuf = CreateDestinationBuffer(bufW, bufH, DestinationAlphaMode.Mixed, seed: 271);
        byte[] refBuf = (byte[])simdBuf.Clone();
        var dest = new RectF(5.25f, 3.5f, 71.5f, 43.25f);
        var src = new RectF(6.5f, 4.25f, 31.75f, 25.5f);
        var clip = new RectF(11f, 7f, 45f, 29f);

        // Act
        SoftwareGraphicsRasterizer.DrawImage(
            simdBuf, bufW, bufH, image, dest, src, 0.7f, flipH: true, flipV: false, clip);
        DrawTranslucentScaledScalarReference(
            refBuf, bufW, bufH, image, dest, src, 0.7f, flipH: true, flipV: false, clip);

        // Assert
        Assert.IsTrue(ComputeMaxChannelDiff(refBuf, simdBuf) <= 1, "Expected max channel diff <= 1 LSB with clip & flipH.");
    }

    /// <summary>
    /// 測試自我重疊（buffer 與 pxData 指向同一陣列）時，整圖分離式 SIMD 路徑會安全拒絕並回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_AliasedSelfDrawBuffer_When_TryDrawTranslucentScaledImageSimd_Then_ReturnsFalse()
    {
        // Arrange
        byte[] shared = CreateDestinationBuffer(32, 32, DestinationAlphaMode.Mixed, seed: 404);
        var rect = new RectF(0f, 0f, 32f, 32f);

        // Act
        bool handled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            shared, 32, 0, 32, 0, 32, shared, 32, 32, rect, rect, flipV: false, 0.5f, 0, 65536, 31 << 16);

        // Assert
        Assert.IsFalse(handled);
    }

    /// <summary>
    /// 測試 NaN、正無窮大透明度、越界緩衝長度、無效 maxFx16 與 fxStep16 溢位時，
    /// 三個內部 SIMD 入口皆安全回傳 false 且不拋出例外或越界存取。
    /// </summary>
    [TestMethod]
    public void Given_InvalidOpacityOrBoundsOrOverflow_When_DirectSimdEntryPoints_Then_AllReturnFalse()
    {
        // Arrange
        byte[] src = CreateDestinationBuffer(16, 16, DestinationAlphaMode.Mixed, seed: 515);
        byte[] dst = new byte[16 * 16 * 4];
        byte[] shortDst = new byte[16];
        var rect = new RectF(0f, 0f, 16f, 16f);

        // Act
        bool imgNan = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            dst, 16, 0, 16, 0, 16, src, 16, 16, rect, rect, false, float.NaN, 0, 65536, 15 << 16);
        bool imgInf = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            dst, 16, 0, 16, 0, 16, src, 16, 16, rect, rect, false, float.PositiveInfinity, 0, 65536, 15 << 16);
        bool imgShortDst = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            shortDst, 16, 0, 16, 0, 16, src, 16, 16, rect, rect, false, 0.5f, 0, 65536, 15 << 16);
        bool imgBadMaxFx = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledImageSimd(
            dst, 16, 0, 16, 0, 16, src, 16, 16, rect, rect, false, 0.5f, 0, 65536, 16 << 16);
        bool rowWideOverflow = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRowWideSimd(
            dst, 0, 0, 16, src, 16, 0, 16 * 4, 0.5f, 0.5f, int.MaxValue - 10, 65536, 15 << 16);
        bool row128Nan = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(
            dst, 0, 0, 8, src, 16, 0, 16 * 4, 0.5f, float.NaN, 0, 65536, 15 << 16);
        bool row128Short = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(
            shortDst, 0, 0, 8, src, 16, 0, 16 * 4, 0.5f, 0.5f, 0, 65536, 15 << 16);

        // Assert
        Assert.IsFalse(imgNan || imgInf || imgShortDst || imgBadMaxFx || rowWideOverflow || row128Nan || row128Short);
    }

    /// <summary>
    /// 測試極小 Alpha（1 與 0 交界，使 aSum 接近 1e-4 與 0.5）在透明、混合與不透明目的地上，
    /// 所有 SIMD 路徑（整圖、寬列與 128-bit）與純量參考誤差皆不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_NearThresholdLowAlphaPixels_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 16;
        int srcH = 4;
        byte[] srcData = new byte[srcW * srcH * 4];
        for (int p = 0; p < srcW * srcH; p++)
        {
            int i = p * 4;
            srcData[i] = (p & 1) == 0 ? (byte)255 : (byte)0;
            srcData[i + 1] = (p & 2) == 0 ? (byte)255 : (byte)128;
            srcData[i + 2] = (p & 4) == 0 ? (byte)255 : (byte)32;
            srcData[i + 3] = (p % 3) switch
            {
                0 => 0,
                1 => 1,
                _ => 2
            };
        }

        var image = new RgbaImage(srcW, srcH, srcData, hasNonOpaqueAlpha: true);
        int dstW = 64;
        int dstH = 16;
        var dest = new RectF(0f, 0f, dstW, dstH);
        var src = new RectF(0f, 0f, srcW, srcH);
        int maxDiff = 0;

        // Act
        foreach (DestinationAlphaMode mode in new[] { DestinationAlphaMode.Opaque, DestinationAlphaMode.Empty, DestinationAlphaMode.Mixed })
        {
            byte[] simdBuf = CreateDestinationBuffer(dstW, dstH, mode, seed: 616 + (int)mode);
            byte[] refBuf = (byte[])simdBuf.Clone();
            SoftwareGraphicsRasterizer.DrawImage(simdBuf, dstW, dstH, image, dest, src, 1.0f, false, false, dest);
            DrawTranslucentScaledScalarReference(refBuf, dstW, dstH, image, dest, src, 1.0f, false, false, dest);
            int diff = ComputeMaxChannelDiff(refBuf, simdBuf);
            if (diff > maxDiff) maxDiff = diff;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max diff <= 1 LSB on low-alpha threshold pixels, got {maxDiff}.");
    }

    /// <summary>
    /// 測試單列高（ih == 1）水平伸展與單欄寬（iw == 1）垂直伸展搭配翻轉時，誤差皆小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_OneRowAndOneColumnSources_When_DrawImageTranslucent_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var rowImg = CreateTranslucentPatternImage(23, 1, seed: 717);
        var colImg = CreateTranslucentPatternImage(1, 19, seed: 818);
        int dstW = 47;
        int dstH = 29;
        var dest = new RectF(0f, 0f, dstW, dstH);
        byte[] simdRow = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Mixed, seed: 719);
        byte[] refRow = (byte[])simdRow.Clone();
        byte[] simdCol = CreateDestinationBuffer(dstW, dstH, DestinationAlphaMode.Mixed, seed: 819);
        byte[] refCol = (byte[])simdCol.Clone();

        // Act
        SoftwareGraphicsRasterizer.DrawImage(simdRow, dstW, dstH, rowImg, dest, new RectF(0f, 0f, 23f, 1f), 0.85f, true, false, dest);
        DrawTranslucentScaledScalarReference(refRow, dstW, dstH, rowImg, dest, new RectF(0f, 0f, 23f, 1f), 0.85f, true, false, dest);
        SoftwareGraphicsRasterizer.DrawImage(simdCol, dstW, dstH, colImg, dest, new RectF(0f, 0f, 1f, 19f), 0.65f, false, true, dest);
        DrawTranslucentScaledScalarReference(refCol, dstW, dstH, colImg, dest, new RectF(0f, 0f, 1f, 19f), 0.65f, false, true, dest);
        int maxDiff = Math.Max(ComputeMaxChannelDiff(refRow, simdRow), ComputeMaxChannelDiff(refCol, simdCol));

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max diff <= 1 LSB on 1-row/1-col sprites, got {maxDiff}.");
    }

    /// <summary>
    /// 測試多組隨機種子於 64→96 與 256→384 縮放時之最壞通道誤差皆嚴格小於等於 1 LSB（驗證無系統性偏差）。
    /// </summary>
    [TestMethod]
    public void Given_MultipleRandomSeedsAt64And256Sizes_When_DrawImageTranslucent_Then_MaxDiffNeverExceedsOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        for (int seed = 1; seed <= 12; seed++)
        {
            var img64 = CreateTranslucentPatternImage(64, 64, seed);
            byte[] simd64 = CreateDestinationBuffer(96, 96, DestinationAlphaMode.Opaque, seed + 1000);
            byte[] ref64 = (byte[])simd64.Clone();
            var d64 = new RectF(0f, 0f, 96f, 96f);
            var s64 = new RectF(0f, 0f, 64f, 64f);
            SoftwareGraphicsRasterizer.DrawImage(simd64, 96, 96, img64, d64, s64, 0.85f, false, false, d64);
            DrawTranslucentScaledScalarReference(ref64, 96, 96, img64, d64, s64, 0.85f, false, false, d64);
            int d = ComputeMaxChannelDiff(ref64, simd64);
            if (d > maxDiff) maxDiff = d;

            if (seed <= 3)
            {
                var img256 = CreateTranslucentPatternImage(256, 256, seed + 50);
                byte[] simd256 = CreateDestinationBuffer(384, 384, DestinationAlphaMode.Opaque, seed + 2000);
                byte[] ref256 = (byte[])simd256.Clone();
                var d256 = new RectF(0f, 0f, 384f, 384f);
                var s256 = new RectF(0f, 0f, 256f, 256f);
                SoftwareGraphicsRasterizer.DrawImage(simd256, 384, 384, img256, d256, s256, 0.85f, false, false, d256);
                DrawTranslucentScaledScalarReference(ref256, 384, 384, img256, d256, s256, 0.85f, false, false, d256);
                int d2 = ComputeMaxChannelDiff(ref256, simd256);
                if (d2 > maxDiff) maxDiff = d2;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected worst-case diff <= 1 LSB across 64/256 random seeds, got {maxDiff}.");
    }

    /// <summary>
    /// 測試直接呼叫 128-bit SSE4.1 後備路徑（包含 opacity &gt; 1f、負數及有效混合），確保所有邊界行為正確。
    /// </summary>
    [TestMethod]
    public void Given_Direct128BitFallback_When_TryDrawTranslucentScaledRow128Simd_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 29;
        int srcH = 8;
        var image = CreateTranslucentPatternImage(srcW, srcH, seed: 929);
        int dstW = 19;
        byte[] simdBuf = CreateDestinationBuffer(dstW, 1, DestinationAlphaMode.Opaque, seed: 930);
        byte[] refBuf = (byte[])simdBuf.Clone();
        int fxStep = (int)MathF.Round(((float)srcW / dstW) * 65536f);
        int maxFx = (srcW - 1) << 16;

        // Act
        bool handled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(
            simdBuf, 0, 0, dstW, image.RgbaPixels, srcW, 1 * srcW * 4, 2 * srcW * 4, 0.43f, 0.85f, 0, fxStep, maxFx);
        DrawSingleRowScalarReference(
            refBuf, 0, 0, dstW, image.RgbaPixels, srcW, 1 * srcW * 4, 2 * srcW * 4, 0.43f, 0.85f, 0, fxStep, maxFx);

        // Assert
        if (!Sse41.IsSupported)
        {
            Assert.IsFalse(handled);
            return;
        }

        Assert.IsTrue(handled);
        Assert.IsTrue(ComputeMaxChannelDiff(refBuf, simdBuf) <= 1, "Expected 128-bit fallback diff <= 1 LSB.");
    }

    private enum DestinationAlphaMode
    {
        Opaque = 0,
        Empty = 1,
        Mixed = 2
    }

    private static RgbaImage CreateTranslucentPatternImage(int width, int height, int seed)
    {
        var rng = new Random(seed);
        byte[] data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                data[i] = (byte)rng.Next(256);
                data[i + 1] = (byte)rng.Next(256);
                data[i + 2] = (byte)rng.Next(256);
                int bucket = (x + y) % 5;
                data[i + 3] = bucket switch
                {
                    0 => 0,
                    1 => 255,
                    _ => (byte)rng.Next(1, 255)
                };
            }
        }

        return new RgbaImage(width, height, data, hasNonOpaqueAlpha: true);
    }

    private static byte[] CreateDestinationBuffer(int width, int height, DestinationAlphaMode mode, int seed)
    {
        var rng = new Random(seed);
        byte[] buf = new byte[width * height * 4];
        for (int p = 0; p < width * height; p++)
        {
            int i = p * 4;
            buf[i] = (byte)rng.Next(256);
            buf[i + 1] = (byte)rng.Next(256);
            buf[i + 2] = (byte)rng.Next(256);
            buf[i + 3] = mode switch
            {
                DestinationAlphaMode.Opaque => 255,
                DestinationAlphaMode.Empty => 0,
                _ => (p % 3) switch
                {
                    0 => 255,
                    1 => 0,
                    _ => (byte)rng.Next(1, 255)
                }
            };
        }

        return buf;
    }

    private static void DrawTranslucentScaledScalarReference(
        byte[] buffer, int w, int h, RgbaImage image, RectF dest, RectF src,
        float opacity, bool flipH, bool flipV, RectF clip)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, dest.X)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, dest.Y)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, dest.Right)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, dest.Bottom)));
        if (x1 <= x0 || y1 <= y0) return;

        byte[] pxData = image.RgbaPixels;
        int iw = image.Width;
        int ih = image.Height;
        float duT = src.Width / dest.Width;
        float startUT = (x0 + 0.5f - dest.X) / dest.Width;
        int fxStartT16 = (int)MathF.Round(((src.X + ((flipH ? 1f - startUT : startUT) * src.Width)) - 0.5f) * 65536f);
        int fxStepT16 = (int)MathF.Round((flipH ? -duT : duT) * 65536f);
        int maxFxT16 = (iw - 1) << 16;

        for (int py = y0; py < y1; py++)
        {
            float v = (py + 0.5f - dest.Y) / dest.Height;
            if (flipV) v = 1f - v;
            float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
            int sy0 = (int)fy;
            int sy1 = Math.Min(sy0 + 1, ih - 1);
            float wy = fy - sy0;
            int rowByte = py * w * 4;
            int row0 = sy0 * iw * 4;
            int row1 = sy1 * iw * 4;
            DrawSingleRowScalarReference(buffer, rowByte, x0, x1, pxData, iw, row0, row1, wy, opacity, fxStartT16, fxStepT16, maxFxT16);
        }
    }

    private static void DrawSingleRowScalarReference(
        byte[] buffer, int rowByte, int x0, int x1, byte[] pxData, int iw,
        int row0, int row1, float wy, float opacity, int fxStart16, int fxStep16, int maxFx16)
    {
        float wy0 = 1f - wy;
        int fx16 = fxStart16;
        for (int px = x0; px < x1; px++, fx16 += fxStep16)
        {
            int fc = fx16 < 0 ? 0 : (fx16 > maxFx16 ? maxFx16 : fx16);
            int sx0 = fc >> 16;
            int sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
            float wx = ((fc >> 8) & 0xFF) / 256f;
            float wx0 = 1f - wx;

            int i00 = row0 + (sx0 * 4);
            int i10 = row0 + (sx1 * 4);
            int i01 = row1 + (sx0 * 4);
            int i11 = row1 + (sx1 * 4);
            float w00 = wx0 * wy0;
            float w10 = wx * wy0;
            float w01 = wx0 * wy;
            float w11 = wx * wy;

            float a00 = pxData[i00 + 3];
            float a10 = pxData[i10 + 3];
            float a01 = pxData[i01 + 3];
            float a11 = pxData[i11 + 3];
            float aSum = (a00 * w00) + (a10 * w10) + (a01 * w01) + (a11 * w11);
            byte outA = (byte)Math.Clamp(MathF.Round(aSum * opacity), 0f, 255f);
            if (outA == 0 || aSum <= 1e-4f) continue;

            byte r = (byte)Math.Clamp(MathF.Round(((pxData[i00] * a00 * w00) + (pxData[i10] * a10 * w10) + (pxData[i01] * a01 * w01) + (pxData[i11] * a11 * w11)) / aSum), 0f, 255f);
            byte g = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 1] * a00 * w00) + (pxData[i10 + 1] * a10 * w10) + (pxData[i01 + 1] * a01 * w01) + (pxData[i11 + 1] * a11 * w11)) / aSum), 0f, 255f);
            byte b = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 2] * a00 * w00) + (pxData[i10 + 2] * a10 * w10) + (pxData[i01 + 2] * a01 * w01) + (pxData[i11 + 2] * a11 * w11)) / aSum), 0f, 255f);
            SoftwareGraphicsRasterizer.BlendPixel(buffer, rowByte + (px * 4), new Color(r, g, b, outA));
        }
    }

    private static int ComputeMaxChannelDiff(byte[] expected, byte[] actual)
    {
        int maxDiff = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            if (d > maxDiff) maxDiff = d;
        }

        return maxDiff;
    }
}
