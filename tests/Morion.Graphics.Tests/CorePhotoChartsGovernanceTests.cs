using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Native;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Photo;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證核心 2D（MaskFilter、PathStroker 奇數虛線零配置、MorionRenderLoop Extract-and-Override）、
/// Photo（5 種邊界模式與 Span 零複製零配置）與 Charts（Plot 重新綁定、PlotViewHistory、TickGenerator）之正反面行為。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Platform-specific WinUI presenter mocks are injected.")]
public sealed class CorePhotoChartsGovernanceTests
{
    private sealed class TestableRenderLoop(MorionSurfaceController controller, double fps)
        : MorionRenderLoop(controller, fps)
    {
        public TimeSpan FixedElapsed { get; set; } = TimeSpan.FromMilliseconds(33.3);
        protected override TimeSpan GetElapsedTime() => FixedElapsed;
    }

    /// <summary>測試 BlurMaskFilter.Normal 於暖機後維持 0 B 託管配置並正確模糊遮罩（正面測試）</summary>
    [TestMethod]
    public void Given_ValidSquareMask_When_ApplyNormalBlurMaskFilter_Then_BlursEdgesWithZeroAllocation()
    {
        // Arrange
        const int w = 16, h = 16;
        float[] mask = new float[w * h];
        FillCenterSquare(mask, w, h);
        BlurMaskFilter normal = MaskFilter.CreateBlur(BlurStyle.Normal, 1.5f);
        normal.ApplyToMask(mask, w, h);
        FillCenterSquare(mask, w, h);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        normal.ApplyToMask(mask, w, h);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "BlurStyle.Normal 熱路徑於暖機後必須為 0 B 配置。");
        Assert.IsTrue(mask[(3 * w) + 8] > 0f, "邊緣外像素應受高斯模糊擴散。");
    }

    /// <summary>測試當 BlurMaskFilter 輸入非正數 Sigma 時應保持原遮罩不變（反面測試）</summary>
    [TestMethod]
    [DataRow(0f)]
    [DataRow(-1.5f)]
    public void Given_NonPositiveSigma_When_ApplyBlurMaskFilter_Then_LeavesMaskUnchanged(float invalidSigma)
    {
        // Arrange
        float[] mask = new float[16 * 16];
        FillCenterSquare(mask, 16, 16);
        float[] expected = (float[])mask.Clone();
        BlurMaskFilter filter = MaskFilter.CreateBlur(BlurStyle.Normal, invalidSigma);

        // Act
        filter.ApplyToMask(mask, 16, 16);

        // Assert
        CollectionAssert.AreEqual(expected, mask);
    }
    /// <summary>測試 ShaderMaskFilter 依漸層著色器 Alpha 正確調變遮罩（正面測試）</summary>
    [TestMethod]
    public void Given_LinearGradientShader_When_ApplyShaderMaskFilter_Then_ModulatesMaskAlpha()
    {
        // Arrange
        Shader grad = Shader.CreateLinearGradient(
            new PointF(0f, 0f),
            new PointF(10f, 0f),
            [new GradientStop(0f, new Color(255, 255, 255, 0)), new GradientStop(1f, new Color(255, 255, 255, 255))],
            TileMode.Clamp);
        ShaderMaskFilter filter = MaskFilter.CreateShader(grad);
        float[] mask = [1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f];

        // Act
        filter.ApplyToMask(mask, 10, 1);

        // Assert
        Assert.IsTrue(mask[0] < mask[9]);
    }

    /// <summary>測試 MaskFilter.CreateShader 傳入 null 時應拋出 ArgumentNullException（反面測試）</summary>
    [TestMethod]
    public void Given_NullShader_When_CreateShaderMaskFilter_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Shader? nullShader = null;

        // Act & Assert
        Assert.ThrowsException<ArgumentNullException>(() => _ = MaskFilter.CreateShader(nullShader!));
    }

    /// <summary>測試 PathStroker 對奇數長度虛線陣列與偶數展開之幾何完全一致且暖機後維持 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_OddDashPattern_When_StrokeToFillPathInto_Then_MatchesEvenExpansionWithZeroAllocation()
    {
        // Arrange
        var src = new VectorPath();
        src.MoveTo(0f, 0f);
        src.LineTo(120f, 0f);
        var oddStroke = new Stroke(Color.White, Width: 4f, DashPattern: [6f, 3f, 2f]);
        var evenStroke = new Stroke(Color.White, Width: 4f, DashPattern: [6f, 3f, 2f, 6f, 3f, 2f]);
        var outOdd = new VectorPath();
        var outEven = new VectorPath();
        PathStroker.StrokeToFillPathInto(src, oddStroke, outOdd);
        PathStroker.StrokeToFillPathInto(src, evenStroke, outEven);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        PathStroker.StrokeToFillPathInto(src, oddStroke, outOdd);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "奇數虛線展開熱路徑於暖機後必須為 0 B 配置。");
        Assert.AreEqual(outEven.VerbCount, outOdd.VerbCount);
        Assert.IsTrue(outOdd.VerbCount > 0);
    }

    /// <summary>測試 MorionRenderLoop 透過 Extract and Override 注入固定時間可正常驅動畫面回呼與重入 DisposeAsync（正面測試）</summary>
    [TestMethod]
    public async Task Given_TestableRenderLoop_When_StartedAndDisposedTwice_Then_DeliversInjectedElapsedAndStopsCleanly()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);
        var tcs = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new TestableRenderLoop(ctrl, 120.0) { FixedElapsed = TimeSpan.FromMilliseconds(42.0) };

        // Act
        loop.Start((_, elapsed) => tcs.TrySetResult(elapsed));
        TimeSpan observed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await loop.DisposeAsync();
        await loop.DisposeAsync();

        // Assert
        Assert.AreEqual(TimeSpan.FromMilliseconds(42.0), observed);
        Assert.IsFalse(loop.IsRunning);
    }

    /// <summary>測試 MorionRenderLoop 輸入非正數 FPS 時應拋出 ArgumentOutOfRangeException（反面測試）</summary>
    [TestMethod]
    public void Given_NegativeTargetFps_When_ConstructingMorionRenderLoop_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        using var ctrl = new MorionSurfaceController(host, useHardware: false);

        // Act & Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => _ = new TestableRenderLoop(ctrl, -5.0));
    }
    /// <summary>測試 PhotoImageFilters 之 Span TryProcessInto 在全部五種邊界模式下與 Process 輸出完全一致（正面測試）</summary>
    [TestMethod]
    [DataRow(PhotoBorderMode.Constant)]
    [DataRow(PhotoBorderMode.Replicate)]
    [DataRow(PhotoBorderMode.Reflect)]
    [DataRow(PhotoBorderMode.Reflect101)]
    [DataRow(PhotoBorderMode.Wrap)]
    public void Given_ValidRgbaSpanAndAllBorderModes_When_TryProcessInto_Then_MatchesProcessOutput(PhotoBorderMode border)
    {
        // Arrange
        const int w = 12, h = 10;
        byte[] pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)((i * 41 + 17) & 0xFF);
        var img = new RgbaImage(w, h, (byte[])pixels.Clone(), hasNonOpaqueAlpha: true);
        ImageFilter filter = PhotoImageFilters.CreateBilateral(diameter: 5, sigmaColor: 35.0, sigmaSpace: 35.0, border: border);
        RgbaImage expected = filter.Process(img);
        byte[] actual = new byte[pixels.Length];

        // Act
        bool ok = filter.TryProcessInto(pixels, w, h, true, actual, out bool outAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(outAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, actual);
    }

    /// <summary>測試 PhotoImageFilters.TryProcessInto 面對容量不足、重疊別名或零尺寸時以 0 B 配置回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_ShortOrOverlappingOrZeroSpan_When_TryProcessInto_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        const int w = 8, h = 8;
        byte[] buf = new byte[w * h * 4];
        Span<byte> shortDst = stackalloc byte[16];
        ImageFilter filter = PhotoImageFilters.CreateBilateral(diameter: 5, sigmaColor: 25.0, sigmaSpace: 25.0);
        _ = filter.TryProcessInto(buf, w, h, true, shortDst, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool failShort = filter.TryProcessInto(buf, w, h, true, shortDst, out _);
        bool failOverlap = filter.TryProcessInto(buf, w, h, true, buf, out _);
        bool failZero = filter.TryProcessInto(buf, 0, h, true, buf, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(failShort);
        Assert.IsFalse(failOverlap);
        Assert.IsFalse(failZero);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>測試更換 MorionWinUiChartView.Plot 後滾輪縮放僅作用於新模型而不污染舊模型（正面測試）</summary>
    [TestMethod]
    public async Task Given_ReboundWinUiChartPlot_When_WheelZoomed_Then_UpdatesNewPlotWithoutMutatingOldPlot()
    {
        // Arrange
        var oldPlot = new PlotModel();
        oldPlot.Axes.SetLimits(0, 10, 0, 10);
        var newPlot = new PlotModel();
        newPlot.Axes.SetLimits(100, 200, 100, 200);
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        var presenter = new WinUiSwapChainPanelPresenter(0x1001, 200, 120, 1f, bridge, () => true);
        using var winUiView = new MorionWinUiView(presenter, useHardware: false);
        await using var chartView = new MorionWinUiChartView(winUiView, oldPlot);
        chartView.Interaction.UpdateViewport(new RectF(0f, 0f, 200f, 120f));
        winUiView.InvalidateSurface(renderNow: true);

        // Act
        chartView.Plot = newPlot;
        winUiView.InvalidateSurface(renderNow: true);
        chartView.Interaction.OnWheel(new PointF(100f, 50f), wheelDelta: 120f);

        // Assert
        Assert.AreEqual(new AxisLimits(0, 10, 0, 10), oldPlot.Axes.GetLimits(), "舊 PlotModel 界限絕不可被縮放污染。");
        Assert.AreNotEqual(new AxisLimits(100, 200, 100, 200), newPlot.Axes.GetLimits(), "新 PlotModel 界限應隨滾輪縮放更新。");
    }

    /// <summary>測試指派 null 給 MorionWinUiChartView.Plot 與空歷史／退化座標刻度之防護行為（反面測試）</summary>
    [TestMethod]
    public async Task Given_NullPlotAndDegenerateHistoryOrTicks_When_Evaluated_Then_RejectsSafely()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        var presenter = new WinUiSwapChainPanelPresenter(0x1002, 200, 120, 1f, bridge, () => true);
        using var winUiView = new MorionWinUiView(presenter, useHardware: false);
        await using var chartView = new MorionWinUiChartView(winUiView, new PlotModel());
        var history = new PlotViewHistory(capacity: 4);

        // Act
        bool emptyUndo = history.TryUndo(default, out _);
        bool emptyRedo = history.TryRedo(default, out _);
        IReadOnlyList<AxisTick> degenTicks = TickGenerator.GenerateLinearTicks(50, 50, 400f);
        IReadOnlyList<AxisTick> nanTicks = TickGenerator.GenerateLinearTicks(double.NaN, 10, 400f);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(() => chartView.Plot = null!);
        Assert.IsFalse(emptyUndo);
        Assert.IsFalse(emptyRedo);
        Assert.AreEqual(0, degenTicks.Count);
        Assert.AreEqual(0, nanTicks.Count);
    }

    /// <summary>
    /// 測試雙線性縮放寫入既有緩衝區時，於暖機後不得產生閉包或任何託管堆積配置（正面測試）
    /// </summary>
    [TestMethod]
    public void Given_ValidSourceAndDestination_When_ResizeIntoBilinear_Then_WritesExpectedPixelsWithZeroAllocation()
    {
        // Arrange
        byte[] srcBytes = new byte[32 * 32 * 4];
        for (int i = 0; i < srcBytes.Length; i += 4)
        {
            srcBytes[i] = 120;
            srcBytes[i + 1] = 180;
            srcBytes[i + 2] = 240;
            srcBytes[i + 3] = 255;
        }
        var src = new RgbaImage(32, 32, srcBytes, hasNonOpaqueAlpha: false);
        byte[] dst = new byte[16 * 16 * 4];
        ImageResizer.ResizeInto(src, dst, 16, 16, SamplingOptions.Bilinear, out _);

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        ImageResizer.ResizeInto(src, dst, 16, 16, SamplingOptions.Bilinear, out bool hasNonOpaque);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "單執行緒 ResizeInto 雙線性熱路徑於暖機後不得配置 DisplayClass 閉包或堆積物件。");
        Assert.IsFalse(hasNonOpaque);
        Assert.AreEqual((byte)120, dst[0]);
        Assert.AreEqual((byte)180, dst[1]);
        Assert.AreEqual((byte)240, dst[2]);
        Assert.AreEqual((byte)255, dst[3]);
    }

    /// <summary>
    /// 測試當目標緩衝區容量小於目標尺寸所需位元組時，ResizeInto 應拋出 ArgumentException（反面測試）
    /// </summary>
    [TestMethod]
    public void Given_InsufficientDestinationBuffer_When_ResizeIntoBilinear_Then_ThrowsArgumentException()
    {
        // Arrange
        var src = new RgbaImage(8, 8, new byte[8 * 8 * 4], hasNonOpaqueAlpha: false);
        byte[] tooSmall = new byte[(4 * 4 * 4) - 1];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() =>
            ImageResizer.ResizeInto(src, tooSmall, 4, 4, SamplingOptions.Bilinear, out _));
    }

    private static void FillCenterSquare(float[] mask, int w, int h)
    {
        Array.Clear(mask);
        for (int y = 4; y < h - 4; y++)
            for (int x = 4; x < w - 4; x++)
                mask[(y * w) + x] = 1f;
    }
}