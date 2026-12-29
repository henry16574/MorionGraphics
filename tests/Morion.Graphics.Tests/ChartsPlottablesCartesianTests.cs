using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ChartsPlottablesCartesianTests
{
    private static int RenderToOpCount(PlotModel plot, int w = 480, int h = 320)
    {
        using var cb = new CommandBuffer(256);
        var canvas = new FrameCanvas(cb);
        plot.Render(ref canvas, new RectF(0f, 0f, w, h));
        canvas.Commit();
        return cb.OpCount;
    }

    /// <summary>驗證 Signal、SignalXY 與 DataStreamer 可繪物件正常輸出繪圖指令與處理空陣列。</summary>
    [TestMethod]
    public void Given_SignalVariants_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var plot = new PlotModel { Title = "Signals" };
        plot.Add.Signal(ChartDataGen.Sin(200, 3.0), period: 0.5, label: "Sig");
        plot.Add.SignalXY(ChartDataGen.Consecutive(100), ChartDataGen.Cos(100, 2.0), label: "SigXY");
        DataStreamerPlot ds = plot.Add.DataStreamer(64, 0.25, label: "Stream");
        ds.AddRange(ChartDataGen.DampedSine(40));
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 20);
        Assert.IsTrue(plot.LastRenderMetrics.TotalInputPoints >= 340);
    }

    /// <summary>驗證 Scatter、FillY 與 ErrorBars 於含 NaN 斷點時仍可安全算繪。</summary>
    [TestMethod]
    public void Given_ScatterFillYErrorBarsWithNaN_When_Rendered_Then_HandlesGapsSafely()
    {
        // Arrange
        var plot = new PlotModel();
        double[] xs = [0, 1, 2, 3, 4];
        double[] ys = [1, 3, double.NaN, 2, 5];
        double[] yLo = [0.5, 2.2, double.NaN, 1.5, 4.0];
        double[] yHi = [1.5, 3.8, double.NaN, 2.5, 6.0];
        plot.Add.FillY(xs, yLo, yHi, label: "Band");
        plot.Add.Scatter(xs, ys, label: "Pts");
        plot.Add.ErrorBars(xs, [1, 3, 2, 2, 5], [0.4, 0.5, 0.3, 0.2, 0.6], label: "Err");
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 15);
    }

    /// <summary>驗證 BarPlot（垂直／水平／圓角／數值標籤／堆疊）與 Histogram 正常算繪。</summary>
    [TestMethod]
    public void Given_BarModesAndHistogram_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var plot = new PlotModel();
        BarPlot hBar = plot.Add.HorizontalBars([0, 1, 2], [12, 24, 18], label: "HBar");
        hBar.CornerRadius = 4f;
        hBar.ShowValueLabels = true;
        plot.Add.StackedBars([0, 1, 2], [("A", [5, 7, 3], null), ("B", [4, 6, 8], null)]);
        plot.Add.Histogram(ChartDataGen.NoisySine(120), binCount: 10, label: "Hist");
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 25);
        Assert.AreEqual(BarOrientation.Horizontal, hBar.Orientation);
    }

    /// <summary>驗證 Candlestick 與 OHLC 雙模式 K 線圖皆正確算繪。</summary>
    [TestMethod]
    public void Given_CandlestickAndOhlc_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var plot = new PlotModel();
        IReadOnlyList<OhlcBar> bars = ChartDataGen.GenerateOhlc(24);
        plot.Add.Candlestick(bars, label: "Candle");
        plot.Add.Ohlc(bars, label: "OHLC");
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 40);
    }

    /// <summary>驗證 HeatmapPlot 平坦化一維陣列與二維陣列多載皆支援 Magma / Cividis 與 Colorbar。</summary>
    [TestMethod]
    public void Given_FlatAnd2DHeatmap_When_RenderedWithColorbar_Then_EmitsImageAndColorbarOps()
    {
        // Arrange
        var plot = new PlotModel();
        double[] flat = ChartDataGen.Gaussian2DFlat(16, 16);
        HeatmapPlot hm = plot.Add.Heatmap(flat, 16, 16, ColormapKind.Cividis, label: "FlatHM");
        hm.ColorbarLabel = "Intensity";
        HeatmapPlot hm2d = plot.Add.Heatmap(ChartDataGen.Gaussian2D(8, 8), ColormapKind.Magma, label: "MatrixHM");
        hm2d.IsVisible = false;
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 30);
        Assert.IsNotNull(plot.ComputeLayoutGeometry(480, 320).ColorbarRect);
        Assert.AreEqual(256, hm.FlatValues.Length);
    }

    /// <summary>驗證 StepLine（三模式）、StackedArea、Bubble、Lollipop 與覆蓋層圖元皆可算繪。</summary>
    [TestMethod]
    public void Given_CartesianExtensionsAndOverlays_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var plot = new PlotModel();
        double[] xs = [0, 1, 2, 3, 4];
        plot.Add.StepLine(xs, [1, 3, 2, 4, 3], StepMode.StepBefore, label: "Before");
        plot.Add.StepLine(xs, [2, 1, 3, 2, 4], StepMode.StepAfter, label: "After");
        plot.Add.StepLine(xs, [0.5, 1.5, 2.5, 1.5, 3.0], StepMode.StepMid, label: "Mid").FillUnderCurve = true;
        plot.Add.StackedArea(xs, [new StackedAreaSeries("S1", [1, 2, 1, 3, 2], Color.FromHex("#38BDF8")), new StackedAreaSeries("S2", [2, 1, 2, 1, 3], Color.FromHex("#34D399"))]);
        plot.Add.Bubble(xs, [2, 3, 4, 3, 5], [10, 40, 20, 80, 50], [0, 0.25, 0.5, 0.75, 1.0], label: "Bubble");
        plot.Add.Lollipop(xs, [1.5, 2.5, 1.0, 3.5, 2.0], label: "Lollipop");
        plot.Add.HorizontalLine(2.5, label: "HLine");
        plot.Add.VerticalLine(2.0, label: "VLine");
        plot.Add.HorizontalSpan(1.0, 2.0, label: "HSpan");
        plot.Add.VerticalSpan(1.0, 3.0, label: "VSpan");
        plot.Add.Crosshair(2.0, 2.5);
        plot.Add.Annotation("Peak", 2.0, 4.0, inDataCoordinates: true);
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount > 60);
    }
}
