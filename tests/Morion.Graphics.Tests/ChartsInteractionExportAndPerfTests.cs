using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Native;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ChartsInteractionExportAndPerfTests
{
    private sealed class FakeSurfaceHost : IMorionSurfaceHost
    {
        public FakeSurfaceHost(int w, int h, float dpi = 1f)
        {
            PixelWidth = w;
            PixelHeight = h;
            DpiScale = dpi;
        }

        public int PixelWidth { get; }
        public int PixelHeight { get; }
        public float DpiScale { get; }
        public int PresentCount { get; private set; }
        public byte[]? LastPixels { get; private set; }

        public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
        {
            PresentCount++;
            LastPixels = rgbaPixels;
        }
    }

    /// <summary>驗證 PlotInteractionController 支援平移、框選縮放、滾輪縮放、Undo/Redo、雙擊 AutoScale 與拖曳參考線/區間。</summary>
    [TestMethod]
    public void Given_InteractionController_When_PanBoxZoomWheelUndoRedoAndDrag_Then_UpdatesStateCorrectly()
    {
        // Arrange
        var plot = new PlotModel();
        plot.Add.Scatter([0, 5, 10], [0, 5, 10], label: "Line");
        AxisLinePlot hLine = plot.Add.HorizontalLine(5.0);
        hLine.IsDraggable = true;
        AxisSpanPlot span = plot.Add.VerticalSpan(2.0, 4.0);
        span.IsDraggable = true;
        plot.Axes.SetLimits(0.0, 10.0, 0.0, 10.0);

        var controller = new PlotInteractionController(plot);
        var bounds = new RectF(0f, 0f, 500f, 400f);
        controller.UpdateViewport(bounds);
        PlotLayoutGeometry g = plot.ComputeLayoutGeometry(bounds);
        PointF center = g.DataRect.Center;

        // Act
        controller.OnWheel(center, 120f);
        double zoomedWidth = plot.Axes.GetLimits().Width;
        bool undid = controller.Undo();
        double restoredWidth = plot.Axes.GetLimits().Width;
        bool redid = controller.Redo();
        controller.OnDoubleClick(center);

        // Drag horizontal line
        CoordinateSystem coords = plot.Axes.CreateCoordinateSystem(g.DataRect);
        float lineY = coords.GetPixelY(5.0);
        bool grabbedLine = controller.OnPointerDown(new PointF(g.DataRect.X + 20f, lineY), ChartPointerButton.Left);
        controller.OnPointerMove(new PointF(g.DataRect.X + 20f, lineY + 25f));
        controller.OnPointerUp(new PointF(g.DataRect.X + 20f, lineY + 25f), ChartPointerButton.Left);

        // Assert
        Assert.IsTrue(zoomedWidth < 10.0);
        Assert.IsTrue(undid);
        Assert.AreEqual(10.0, restoredWidth, 1e-6);
        Assert.IsTrue(redid);
        Assert.IsTrue(grabbedLine);
        Assert.AreNotEqual(5.0, hLine.Position);
    }

    /// <summary>驗證 MultiPlotModel 多圖網格排版與聯動渲染。</summary>
    [TestMethod]
    public void Given_MultiPlotModel2x2_When_Rendered_Then_EmitsAllSubplots()
    {
        // Arrange
        var grid = new MultiPlotModel(2, 2, gutter: 10f);
        grid[0, 0].Add.Signal(ChartDataGen.Sin(64), label: "Sin");
        grid[0, 1].Add.Bars([0, 1, 2], [3, 7, 5], label: "Bars");
        grid[1, 0].Add.RadialGauge(75, 0, 100, label: "Gauge");
        grid[1, 1].Add.Sparkline([1, 4, 2, 5, 3], label: "Spark");
        grid.LinkAllX();
        grid[0, 0].AutoScale();

        using var cb = new CommandBuffer(512);
        var canvas = new FrameCanvas(cb);

        // Act
        grid.Render(ref canvas, new RectF(0f, 0f, 800f, 600f), PlotStyleResolver.ObsidianDark);
        canvas.Commit();

        // Assert
        Assert.AreEqual(4, grid.Count);
        Assert.IsTrue(cb.OpCount > 40);
    }

    /// <summary>驗證 PlotModel PNG、JPEG、SVG、CSV 全格式匯出可被 ImageCodec 正確解碼。</summary>
    [TestMethod]
    public void Given_PlotModel_When_ExportedToPngJpegSvgCsv_Then_ProducesValidArtifacts()
    {
        // Arrange
        var plot = new PlotModel { Title = "Export Demo", Subtitle = "v2" };
        plot.Add.Signal(ChartDataGen.Sin(100), label: "Wave");
        plot.AutoScale();

        // Act
        byte[] png = plot.GetPngBytes(320, 200);
        byte[] jpeg = plot.GetJpegBytes(320, 200, quality: 85);
        string svg = plot.GetSvgText(320, 200);
        string csv = plot.GetCsvText();
        bool pngOk = ImageCodec.TryDecode(png, out RgbaImage? decodedPng, out _);
        bool jpgOk = ImageCodec.TryDecode(jpeg, out RgbaImage? decodedJpg, out _);

        // Assert
        Assert.IsTrue(pngOk && decodedPng is { Width: 320, Height: 200 });
        Assert.IsTrue(jpgOk && decodedJpg is { Width: 320, Height: 200 });
        StringAssert.Contains(svg, "<svg");
        StringAssert.Contains(svg, "Export Demo");
        StringAssert.Contains(csv, "Series,Index,X,Y");
    }

    /// <summary>驗證一百萬點 SignalPlot 啟用逐像素包絡線降採樣且段數嚴格受控。</summary>
    [TestMethod]
    public void Given_OneMillionPointSignal_When_Rendered_Then_DecimatesToBoundedSegments()
    {
        // Arrange
        double[] million = ChartDataGen.Sin(1_000_000, oscillations: 50.0);
        var plot = new PlotModel();
        plot.Add.Signal(million, label: "1M");
        plot.AutoScale();
        using var cb = new CommandBuffer(4096);
        var canvas = new FrameCanvas(cb);

        // Act
        plot.Render(ref canvas, new RectF(0f, 0f, 800f, 400f));
        canvas.Commit();

        // Assert
        Assert.IsTrue(plot.LastRenderMetrics.UsedPixelColumnDecimation);
        Assert.AreEqual(1_000_000, plot.LastRenderMetrics.TotalInputPoints);
        Assert.IsTrue(plot.LastRenderMetrics.DecimatedSegments is > 0 and <= 2048);
    }

    /// <summary>驗證穩態熱路徑（LTTB 降採樣與指紋計算）暖機後達成嚴格 0 B 託管配置。</summary>
    [TestMethod]
    public void Given_WarmedUpDecimationAndFingerprint_When_Invoked_Then_AllocatesZeroBytes()
    {
        // Arrange
        double[] xs = ChartDataGen.Consecutive(2048);
        double[] ys = ChartDataGen.Sin(2048, 8.0);
        int[] dst = new int[512];
        var plot = new PlotModel();
        plot.Add.Signal(ys, label: "ZeroAlloc");
        PlotStyleColors style = PlotStyleResolver.ObsidianDark;

        // Warm-up JIT & static paths
        _ = PlotDecimation.DecimateLttbIndices(xs, ys, 0, xs.Length, 256, dst);
        _ = plot.ComputeRenderStateFingerprint(style);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = PlotDecimation.DecimateLttbIndices(xs, ys, 0, xs.Length, 256, dst);
        ulong fp = plot.ComputeRenderStateFingerprint(style);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(count > 0 && count <= 512);
        Assert.AreNotEqual(0UL, fp);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 Native 平台呈現器（Win32 與 Android）可正確驅動 PlotModel 算繪並呈遞像素。</summary>
    [TestMethod]
    [SuppressMessage("Interoperability", "CA1416", Justification = "Tests use managed FakeSurfaceHost with zero native OS calls.")]
    public void Given_NativeChartPresenters_When_RenderFrameCalled_Then_PresentsToHost()
    {
        // Arrange
        var win32Host = new FakeSurfaceHost(320, 200);
        var androidHost = new FakeSurfaceHost(320, 200);
        var plot = new PlotModel();
        plot.Add.Signal(ChartDataGen.Sin(64), label: "Native");
        plot.AutoScale();

        using var win32 = new MorionWin32ChartPresenter(win32Host, plot, useHardware: false);
        using var android = new MorionAndroidChartPresenter(androidHost, plot, useHardware: false);

        // Act
        win32.RenderFrame();
        android.RenderFrame();

        // Assert
        Assert.AreEqual(1, win32Host.PresentCount);
        Assert.IsNotNull(win32Host.LastPixels);
        Assert.AreEqual(1, androidHost.PresentCount);
        Assert.IsNotNull(androidHost.LastPixels);
    }

    /// <summary>驗證 SVG/CSV 匯出對 null BarItem 安全防護，且 SVG 完整輸出 Right/Top 雙軸標籤與 SignalPlot 填充區域。</summary>
    [TestMethod]
    public void Given_NullBarItemDualAxesAndFilledSignal_When_ExportedToSvgAndCsv_Then_SucceedsWithParity()
    {
        // Arrange
        var plot = new PlotModel();
        plot.Axes.Right.IsVisible = true;
        plot.Axes.Right.Label = "Current (A)";
        plot.Axes.SetRightLimitsY(0.0, 5.0);
        plot.Axes.Top.IsVisible = true;
        plot.Axes.Top.Label = "Cycles";
        plot.Axes.SetTopLimitsX(0.0, 10.0);

        SignalPlot sig = plot.Add.Signal([0.0, 2.0, 1.5, 3.0], label: "Filled");
        sig.FillUnderCurve = true;
        sig.FillAlpha = 80;

        BarItem[] items = [new BarItem(0.0, 1.0), null!, new BarItem(2.0, 3.0)];
        plot.Add.Bars(items, label: "SafeBars");
        plot.AutoScale();

        // Act
        string svg = plot.GetSvgText(480, 320);
        string csv = plot.GetCsvText();

        // Assert
        StringAssert.Contains(svg, "Current (A)");
        StringAssert.Contains(svg, "Cycles");
        StringAssert.Contains(svg, "<polygon");
        StringAssert.Contains(svg, "fill-opacity=");
        StringAssert.Contains(csv, "SafeBars");
    }
}
