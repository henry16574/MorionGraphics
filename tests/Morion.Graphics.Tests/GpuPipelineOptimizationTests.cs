using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// Direct3D 11 批次 2D 管線、Direct2D 1.2 幾何快取、HLSL 濾鏡與零 GC 熱路徑之整合單元測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class GpuPipelineOptimizationTests
{
    [TestInitialize]
    public void Setup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
    }

    private static double ComputeMae(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return sum / (double)a.Length;
    }

    private static RgbaImage CreateTestSprite(int w, int h, bool translucent)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                rgba[i] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[i + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[i + 2] = (byte)(60 + ((x + y) % 160));
                rgba[i + 3] = translucent ? (byte)(((x + y) % 2 == 0) ? 160 : 220) : (byte)255;
            }
        }
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: translucent);
    }

    /// <summary>
    /// 測試在 Windows GPU 環境執行圓角剪裁搭配半透明 SaveLayer 圖層時，應全程於 GPU 批次執行且像素誤差極低。
    /// </summary>
    [TestMethod]
    public void Given_RoundRectClipAndSaveLayer_When_SubmittedToGpu_Then_UsesGpuAndMatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 192;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var cardRect = new RectF(20f, 16f, 216f, 160f);
        var cardRR = new RoundRect(cardRect, 22f);
        var layerPaint = new LayerPaint { Opacity = 0.75f };

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(14, 18, 30));
            using FrameCanvas.ClipScope _ = c.ClipRoundRect(in cardRR);
            using FrameCanvas.LayerScope __ = c.SaveLayer(cardRect, layerPaint);
            c.FillRect(cardRect, Color.Rgb(40, 120, 220));
            c.FillEllipse(new RectF(64f, 36f, 128f, 120f), Color.Rgba(255, 160, 48, 220));
            c.StrokeRoundRect(new RectF(32f, 28f, 192f, 136f), 14f, new Stroke(Color.White, 2f));
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        bool swOk = sw.TryCopyRgba(swPx);
        bool hwOk = hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(swOk);
        Assert.IsTrue(hwOk);
        Assert.IsTrue(hw.LastStats.UsedGpu, "PushClipRoundRect + SaveLayer 應全程執行於 GPU 批次管線");
        Assert.IsTrue(mae < 2.0, $"GPU 與 Software 的 SaveLayer + ClipRoundRect MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試同一個 VectorPath 實例在兩幀之間原地修改幾何形狀時，GPU 幾何快取應正確失效並渲染新形狀。
    /// </summary>
    [TestMethod]
    public void Given_MutatedVectorPathAcrossFrames_When_SubmittedToGpu_Then_CacheInvalidatesAndRendersUpdatedGeometry()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 128, h = 128;
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath();
        path.AddRect(new RectF(8f, 8f, 40f, 40f));
        var redPaint = new Paint { Color = Color.Rgb(255, 0, 0), IsStroke = false, Antialias = true };
        var greenPaint = new Paint { Color = Color.Rgb(0, 255, 0), IsStroke = false, Antialias = true };

        using (FrameCanvas frame1 = hw.BeginFrame())
        {
            frame1.Clear(Color.Black);
            frame1.DrawPath(path, redPaint);
        }

        // Act
        path.Reset();
        path.AddRect(new RectF(72f, 72f, 40f, 40f));
        using (FrameCanvas frame2 = hw.BeginFrame())
        {
            frame2.Clear(Color.Black);
            frame2.DrawPath(path, greenPaint);
        }

        byte[] px = new byte[w * h * 4];
        bool ok = hw.TryCopyRgba(px);
        int oldRegionIdx = ((24 * w) + 24) * 4;
        int newRegionIdx = ((92 * w) + 92) * 4;

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.AreEqual(0, px[oldRegionIdx], "舊區域應已被清除為黑色，代表快取已失效");
        Assert.AreEqual(255, px[newRegionIdx + 1], "新區域應呈現修改後的綠色矩形");
    }

    /// <summary>
    /// 測試同一個 VectorPath 實例透過 Transform 原地變換後，GPU 幾何快取應正確失效並渲染變換後位置。
    /// </summary>
    [TestMethod]
    public void Given_VectorPathTransformedInPlace_When_SubmittedToGpu_Then_CacheInvalidatesAndMovesShape()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 128, h = 128;
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath();
        path.AddRect(new RectF(8f, 8f, 32f, 32f));
        var orangePaint = new Paint { Color = Color.Rgb(200, 100, 50), IsStroke = false, Antialias = true };
        var bluePaint = new Paint { Color = Color.Rgb(50, 120, 240), IsStroke = false, Antialias = true };

        using (FrameCanvas frame1 = hw.BeginFrame())
        {
            frame1.Clear(Color.Black);
            frame1.DrawPath(path, orangePaint);
        }

        // Act
        path.Transform(Transform2D.CreateTranslation(64f, 64f));
        using (FrameCanvas frame2 = hw.BeginFrame())
        {
            frame2.Clear(Color.Black);
            frame2.DrawPath(path, bluePaint);
        }

        byte[] px = new byte[w * h * 4];
        bool ok = hw.TryCopyRgba(px);
        int oldIdx = ((20 * w) + 20) * 4;
        int movedIdx = ((84 * w) + 84) * 4;

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.AreEqual(0, px[oldIdx]);
        Assert.AreEqual(240, px[movedIdx + 2]);
    }

    /// <summary>
    /// 測試 VectorPath.CopyFrom 複製未變更來源時應保留相同內容識別與版本，且目標修改後版本必須與來源區隔。
    /// </summary>
    [TestMethod]
    public void Given_VectorPathCopyFromAndMutate_When_InspectingContentIdentity_Then_TracksReuseAndDivergence()
    {
        // Arrange
        var source = new VectorPath();
        source.AddCircle(20f, 20f, 10f);
        var copy = new VectorPath();

        // Act
        copy.CopyFrom(source);
        long copiedId = copy.ContentId;
        int copiedVer = copy.ContentVersion;
        copy.LineTo(50f, 50f);

        // Assert
        Assert.AreEqual(source.ContentId, copiedId);
        Assert.AreEqual(source.ContentVersion, copiedVer);
        Assert.AreNotEqual(source.ContentId, copy.ContentId);
    }

    /// <summary>
    /// 測試 GPU 批次管線的線性與放射漸層渲染結果應與軟體光柵化高度一致。
    /// </summary>
    [TestMethod]
    public void Given_LinearAndRadialGradients_When_SubmittedToGpu_Then_UsesGpuAndMatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 192;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        GradientStop[] linearStops = [new(0f, Color.Rgb(20, 40, 120)), new(0.5f, Color.Rgb(40, 180, 200)), new(1f, Color.Rgb(240, 200, 80))];
        GradientStop[] radialStops = [new(0f, Color.Rgba(255, 255, 255, 240)), new(0.6f, Color.Rgba(255, 80, 120, 180)), new(1f, Color.Rgba(20, 10, 40, 0))];

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(10, 12, 20));
            c.FillLinearGradient(new RectF(8f, 8f, 240f, 176f), 45f, 12f, linearStops);
            c.FillRadialGradient(new RectF(48f, 24f, 144f, 144f), new PointF(0.5f, 0.5f), 0.5f, 72f, radialStops);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 2.0, $"GPU 與 Software 漸層 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 GPU 批次管線繪製水平/垂直翻轉與半透明貼圖時，應全程於 GPU 執行且像素與軟體一致。
    /// </summary>
    [TestMethod]
    public void Given_FlippedTranslucentSprite_When_DrawImageOnGpu_Then_UsesGpuAndMatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 160, h = 160;
        RgbaImage sprite = CreateTestSprite(48, 48, translucent: true);
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(24, 30, 46));
            c.DrawImage(sprite, new RectF(10f, 10f, 64f, 64f), opacity: 0.9f, flipHorizontal: true, flipVertical: false);
            c.DrawImage(sprite, new RectF(82f, 82f, 64f, 64f), opacity: 0.7f, flipHorizontal: false, flipVertical: true);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 2.5, $"GPU 與 Software 貼圖繪製 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 GPU 批次管線處理巢狀旋轉與縮放矩陣堆疊時，渲染結果應與軟體光柵化高度一致。
    /// </summary>
    [TestMethod]
    public void Given_RotatedTransformStack_When_SubmittedToGpu_Then_UsesGpuAndMatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 256;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);

        static void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(12, 16, 26));
            for (int i = 0; i < 6; i++)
            {
                using FrameCanvas.TransformScope _ = c.RotateDegrees(i * 30f, 128f, 128f);
                using FrameCanvas.TransformScope __ = c.Scale(0.95f, 0.95f, 128f, 128f);
                c.FillRoundRect(new RectF(80f, 108f, 96f, 40f), 8f, Color.Rgba((byte)(80 + (i * 25)), (byte)(140 + (i * 15)), 230, 210));
                c.StrokeRoundRect(new RectF(80f, 108f, 96f, 40f), 8f, new Stroke(Color.White, 1.5f));
            }
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 2.5, $"GPU 與 Software 旋轉堆疊 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 D3D11 HLSL 色彩矩陣濾鏡輸出像素應與 CPU ColorFilter 高度一致。
    /// </summary>
    [TestMethod]
    public void Given_SepiaColorMatrix_When_TryApplyGpuColorMatrixInto_Then_MatchesCpuColorFilter()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(128, 128, translucent: true);
        float[] sepia =
        [
            0.393f, 0.769f, 0.189f, 0f, 0f,
            0.349f, 0.686f, 0.168f, 0f, 0f,
            0.272f, 0.534f, 0.131f, 0f, 0f,
            0f,     0f,     0f,     1f, 0f
        ];
        ImageFilter cpuFilter = ImageFilter.CreateColorFilter(ColorFilter.CreateColorMatrix(sepia));
        byte[] cpuOut = new byte[src.RgbaPixels.Length];
        byte[] gpuOut = new byte[src.RgbaPixels.Length];
        using var backend = new D2D1HardwareGraphicsBackend(128, 128);

        // Act
        cpuFilter.TryProcessInto(src, cpuOut, out _);
        bool gpuOk = backend.TryApplyGpuColorMatrixInto(src, sepia, gpuOut);
        double mae = ComputeMae(cpuOut, gpuOut);

        // Assert
        Assert.IsTrue(gpuOk);
        Assert.IsTrue(mae < 1.0, $"GPU HLSL ColorMatrix 與 CPU MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試傳入長度不為 20 的無效色彩矩陣時，TryApplyGpuColorMatrixInto 應回傳 false（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidColorMatrixLength_When_TryApplyGpuColorMatrixInto_Then_ReturnsFalse()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(32, 32, translucent: false);
        float[] invalidMatrix = new float[16];
        byte[] dst = new byte[src.RgbaPixels.Length];
        using var backend = new D2D1HardwareGraphicsBackend(32, 32);

        // Act
        bool ok = backend.TryApplyGpuColorMatrixInto(src, invalidMatrix, dst);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試 D3D11 HLSL 分離式高斯模糊在不透明影像上應與 CPU 高斯模糊高度一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueImageAndSigma4_When_TryApplyGpuGaussianBlurInto_Then_MatchesCpuBlur()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(128, 128, translucent: false);
        ImageFilter cpuBlur = ImageFilter.CreateBlur(4f, 4f, TileMode.Clamp);
        byte[] cpuOut = new byte[src.RgbaPixels.Length];
        byte[] gpuOut = new byte[src.RgbaPixels.Length];
        using var backend = new D2D1HardwareGraphicsBackend(128, 128);

        // Act
        cpuBlur.TryProcessInto(src, cpuOut, out _);
        bool gpuOk = backend.TryApplyGpuGaussianBlurInto(src, 4f, gpuOut);
        double mae = ComputeMae(cpuOut, gpuOut);

        // Assert
        Assert.IsTrue(gpuOk);
        Assert.IsTrue(mae < 2.0, $"GPU HLSL GaussianBlur（不透明）與 CPU MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 D3D11 HLSL 分離式高斯模糊在半透明影像上應正確執行預乘 Alpha 卷積並與 CPU 高度一致。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentImageAndSigma3_When_TryApplyGpuGaussianBlurInto_Then_MatchesCpuPremulBlur()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(96, 96, translucent: true);
        ImageFilter cpuBlur = ImageFilter.CreateBlur(3f, 3f, TileMode.Clamp);
        byte[] cpuOut = new byte[src.RgbaPixels.Length];
        byte[] gpuOut = new byte[src.RgbaPixels.Length];
        using var backend = new D2D1HardwareGraphicsBackend(96, 96);

        // Act
        cpuBlur.TryProcessInto(src, cpuOut, out _);
        bool gpuOk = backend.TryApplyGpuGaussianBlurInto(src, 3f, gpuOut);
        double mae = ComputeMae(cpuOut, gpuOut);

        // Assert
        Assert.IsTrue(gpuOk);
        Assert.IsTrue(mae < 2.0, $"GPU HLSL GaussianBlur（半透明）與 CPU MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 Sigma 為 0 時，TryApplyGpuGaussianBlurInto 應原樣複製來源像素。
    /// </summary>
    [TestMethod]
    public void Given_ZeroSigma_When_TryApplyGpuGaussianBlurInto_Then_CopiesSourcePixelsUnchanged()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(32, 32, translucent: false);
        byte[] gpuOut = new byte[src.RgbaPixels.Length];
        using var backend = new D2D1HardwareGraphicsBackend(32, 32);

        // Act
        bool ok = backend.TryApplyGpuGaussianBlurInto(src, 0f, gpuOut);

        // Assert
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(src.RgbaPixels, gpuOut);
    }

    /// <summary>
    /// 測試目標緩衝區容量不足時，TryApplyGpuGaussianBlurInto 應回傳 false（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_DestinationBufferTooSmall_When_TryApplyGpuGaussianBlurInto_Then_ReturnsFalse()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        RgbaImage src = CreateTestSprite(64, 64, translucent: false);
        byte[] tinyDst = new byte[64];
        using var backend = new D2D1HardwareGraphicsBackend(64, 64);

        // Act
        bool ok = backend.TryApplyGpuGaussianBlurInto(src, 4f, tinyDst);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 測試暖機完成後的 D3D11 批次 2D 管線於穩態提交幀時應維持 0 B GC 託管記憶體配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedGpuBatch2DPipeline_When_SubmittingSteadyStateFrames_Then_AllocatesZeroManagedBytes()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(256, 256);
        GradientStop[] stops = [new(0f, Color.Rgb(20, 30, 80)), new(1f, Color.Rgb(10, 14, 28))];
        RgbaImage sprite = CreateTestSprite(32, 32, translucent: false);
        var clipRect = new RectF(16f, 16f, 224f, 224f);
        var clipRR = new RoundRect(clipRect, 16f);
        var layerPaint = new LayerPaint { Opacity = 0.85f };

        void RenderFrame()
        {
            using FrameCanvas c = hw.BeginFrame();
            c.Clear(Color.Rgb(10, 14, 24));
            c.FillLinearGradient(new RectF(0f, 0f, 256f, 256f), 90f, 0f, stops);
            using FrameCanvas.ClipScope _ = c.ClipRoundRect(in clipRR);
            using FrameCanvas.LayerScope __ = c.SaveLayer(clipRect, layerPaint);
            c.FillRoundRect(new RectF(24f, 24f, 96f, 64f), 8f, Color.Rgb(56, 140, 240));
            c.StrokeRoundRect(new RectF(24f, 24f, 96f, 64f), 8f, new Stroke(Color.White, 2f));
            c.FillEllipse(new RectF(140f, 24f, 64f, 64f), Color.Rgb(240, 120, 60));
            c.DrawImage(sprite, new RectF(40f, 120f, 48f, 48f), opacity: 1f);
        }

        // 暖機使所有快取與內部堆疊進入穩態
        for (int i = 0; i < 4; i++) RenderFrame();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++) RenderFrame();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.AreEqual(0L, allocated, $"穩態 2D GPU 批次提交不應產生任何託管配置，實際配置: {allocated} B");
    }

    /// <summary>
    /// 測試暖機完成後的 D2D1.2 VectorPath 幾何快取管線於穩態提交幀時應維持 0 B GC 託管記憶體配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedGpuVectorPathCache_When_SubmittingSteadyStateFrames_Then_AllocatesZeroManagedBytes()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(256, 256);
        var path = new VectorPath();
        path.MoveTo(32f, 200f);
        path.CubicTo(80f, 20f, 176f, 20f, 224f, 200f);
        path.Close();
        var fillPaint = new Paint { Color = Color.Rgb(72, 180, 255), IsStroke = false, Antialias = true };
        var strokePaint = new Paint { Color = Color.White, IsStroke = true, StrokeWidth = 2f, Antialias = true };

        void RenderFrame()
        {
            using FrameCanvas c = hw.BeginFrame();
            c.Clear(Color.Rgb(12, 16, 26));
            c.DrawPath(path, fillPaint);
            c.DrawPath(path, strokePaint);
        }

        for (int i = 0; i < 4; i++) RenderFrame();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++) RenderFrame();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.AreEqual(0L, allocated, $"穩態 VectorPath GPU 提交不應產生任何託管配置，實際配置: {allocated} B");
    }

    /// <summary>
    /// 測試 D3D11 Alpha-Mask 圖集渲染含挖洞（EvenOdd）與三次貝茲曲線之向量路徑（含填滿與描邊）時，應與軟體光柵化高度一致。
    /// </summary>
    [TestMethod]
    public void Given_EvenOddHoleCubicPath_When_RenderedViaGpuPathMaskAtlas_Then_MatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 256;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath { FillType = PathFillType.EvenOdd };
        path.MoveTo(32f, 128f);
        path.CubicTo(32f, 24f, 224f, 24f, 224f, 128f);
        path.CubicTo(224f, 232f, 32f, 232f, 32f, 128f);
        path.Close();
        path.AddCircle(128f, 128f, 42f);
        var fillPaint = new Paint { Color = Color.Rgba(70, 195, 255, 225), IsStroke = false, Antialias = true };
        var strokePaint = new Paint { Color = Color.Rgb(250, 210, 80), IsStroke = true, StrokeWidth = 3f, Antialias = true };

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(12, 16, 26));
            c.DrawPath(path, fillPaint);
            c.DrawPath(path, strokePaint);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 1.5, $"GPU Alpha-Mask 圖集 EvenOdd 貝茲路徑 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試已快取於 GPU 圖集之向量路徑於下一幀平移並改色時，應正確套用平移與新色並與軟體光柵化高度一致。
    /// </summary>
    [TestMethod]
    public void Given_CachedVectorPath_When_TranslatedAndRecoloredAcrossFrames_Then_MatchesSoftwarePixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 256;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath();
        path.MoveTo(20f, 90f);
        path.CubicTo(40f, 10f, 100f, 10f, 120f, 90f);
        path.Close();
        var paintFrame1 = new Paint { Color = Color.Rgb(64, 180, 255), IsStroke = false, Antialias = true };
        var paintFrame2 = new Paint { Color = Color.Rgba(240, 110, 75, 200), IsStroke = false, Antialias = true };

        void RenderFrame1(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(10, 14, 24));
            c.DrawPath(path, paintFrame1);
        }

        void RenderFrame2(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(10, 14, 24));
            using FrameCanvas.TransformScope _ = c.Translate(73f, 84f);
            c.DrawPath(path, paintFrame2);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        RenderFrame1(sw);
        RenderFrame1(hw);
        RenderFrame2(sw);
        RenderFrame2(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 1.5, $"GPU 圖集平移改色路徑 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試 GPU 圖集向量路徑在軸對齊矩形裁切區內繪製時，應嚴格遵守裁切範圍並與軟體一致。
    /// </summary>
    [TestMethod]
    public void Given_CachedVectorPath_When_ClippedByAxisAlignedRect_Then_RespectsClipBoundsOnGpu()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 256, h = 256;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath();
        path.AddCircle(128f, 128f, 80f);
        var paint = new Paint { Color = Color.Rgb(90, 220, 150), IsStroke = false, Antialias = true };
        var clipRect = new RectF(80f, 60f, 96f, 120f);

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(10, 14, 24));
            using FrameCanvas.ClipScope _ = c.Clip(clipRect);
            c.DrawPath(path, paint);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 1.5, $"GPU 圖集路徑裁切 MAE 過高: {mae:F3}");
    }

    /// <summary>
    /// 測試同一個 VectorPath 實例在跨幀原地變更幾何內容時，GPU 圖集快取應自動失效並繪製最新形狀。
    /// </summary>
    [TestMethod]
    public void Given_VectorPathMutatedBetweenFrames_When_RenderedViaGpuPathMaskAtlas_Then_DrawsUpdatedShape()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows GPU test."); return; }
        const int w = 200, h = 200;
        using GraphicsSurface sw = GraphicsSurface.CreateSoftware(w, h);
        using GraphicsSurface hw = GraphicsSurface.CreateHardware(w, h);
        var path = new VectorPath();
        path.AddCircle(60f, 100f, 35f);
        var paint = new Paint { Color = Color.Rgb(255, 180, 60), IsStroke = false, Antialias = true };

        void Render(GraphicsSurface s)
        {
            using FrameCanvas c = s.BeginFrame();
            c.Clear(Color.Rgb(10, 14, 24));
            c.DrawPath(path, paint);
        }

        byte[] swPx = new byte[w * h * 4];
        byte[] hwPx = new byte[w * h * 4];

        // Act
        Render(hw);
        path.Reset();
        path.AddRect(new RectF(100f, 40f, 70f, 120f));
        Render(sw);
        Render(hw);
        sw.TryCopyRgba(swPx);
        hw.TryCopyRgba(hwPx);
        double mae = ComputeMae(swPx, hwPx);

        // Assert
        Assert.IsTrue(hw.LastStats.UsedGpu);
        Assert.IsTrue(mae < 1.5, $"GPU 圖集路徑異動失效後 MAE 過高: {mae:F3}");
    }
}
