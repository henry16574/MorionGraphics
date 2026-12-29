using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ChartsPlottablesExtendedTests
{
    private static int RenderToOpCount(PlotModel plot, int w = 480, int h = 320)
    {
        using var cb = new CommandBuffer(256);
        var canvas = new FrameCanvas(cb);
        plot.Render(ref canvas, new RectF(0f, 0f, w, h));
        canvas.Commit();
        return cb.OpCount;
    }

    /// <summary>驗證升級版 Pie/Donut 支援中心主副標題、軌道環、百分比與炸裂偏移。</summary>
    [TestMethod]
    public void Given_UpgradedDonutPie_When_RenderedAndExported_Then_EmitsOpsAndSvg()
    {
        // Arrange
        var plot = new PlotModel { Title = "Allocation" };
        PiePlot donut = plot.Add.Donut(
            [
                new PieSlice("GPU", 45, Color.FromHex("#38BDF8"), ExplodeFraction: 0.05f),
                new PieSlice("RAM", 35, Color.FromHex("#34D399")),
                new PieSlice("IO", 20, Color.FromHex("#FBBF24"))
            ],
            innerFraction: 0.6f,
            centerTitle: "78%",
            centerSubtitle: "Active");
        donut.TrackColor = new Color(148, 163, 184, 48);
        donut.ShowPercentLabels = true;
        donut.StartAngleDegrees = -90f;

        // Act
        int opCount = RenderToOpCount(plot);
        string svg = plot.GetSvgText(480, 320);

        // Assert
        Assert.IsTrue(opCount > 10);
        StringAssert.Contains(svg, "78%");
        StringAssert.Contains(svg, "<polygon");
    }

    /// <summary>驗證 Sparkline、ProgressBar、RadialGauge 與 Bullet 儀表板圖表皆正常算繪。</summary>
    [TestMethod]
    public void Given_DashboardPlottables_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var spark = new PlotModel();
        spark.Add.Sparkline([10, 14, 12, 18, 15, 22, 19], label: "TPS");
        spark.AutoScale();

        var prog = new PlotModel();
        prog.Add.ProgressBars([new ProgressItem("VRAM", 72), new ProgressItem("CPU", 48)], max: 100, label: "Util");

        var gauge = new PlotModel();
        RadialGaugePlot rg = gauge.Add.RadialGauge(68.5, 0, 100, label: "Load");
        rg.UnitText = "%";
        rg.CenterSubtitle = "Healthy";
        rg.TargetValue = 80.0;

        var bullet = new PlotModel();
        bullet.Add.Bullet([new BulletItem("Latency", 18, 25, 15, 30, 50)], label: "KPI");
        bullet.AutoScale();

        // Act & Assert
        Assert.IsTrue(RenderToOpCount(spark, 200, 80) > 5);
        Assert.IsTrue(RenderToOpCount(prog, 280, 120) > 5);
        Assert.IsTrue(RenderToOpCount(gauge, 220, 220) > 5);
        Assert.IsTrue(RenderToOpCount(bullet, 320, 120) > 5);
    }

    /// <summary>驗證 BoxPlot、ViolinPlot 與 WaterfallPlot 統計圖表正常算繪與匯出。</summary>
    [TestMethod]
    public void Given_StatisticalPlottables_When_Rendered_Then_EmitsDrawOpsAndCsv()
    {
        // Arrange
        double[] d1 = [1, 2, 3, 4, 5, 6, 7, 15];
        double[] d2 = [3, 4, 5, 5, 6, 7, 8, 9];
        BoxSummary b1 = ChartDataGen.ComputeBoxSummary(d1);
        BoxSummary b2 = ChartDataGen.ComputeBoxSummary(d2);
        (double[] p1, double[] k1) = ChartDataGen.ComputeGaussianKde(d1, 32);

        var plot = new PlotModel();
        plot.Add.BoxPlot([new BoxGroupItem(0, "G1", b1), new BoxGroupItem(1, "G2", b2)], label: "Boxes").ShowMean = true;
        plot.Add.ViolinPlot([new ViolinGroupItem(2, "V1", p1, k1, b1)], label: "Violins");
        plot.Add.Waterfall([new WaterfallStep("Start", 100, IsTotal: true), new WaterfallStep("Gain", 30), new WaterfallStep("Loss", -15), new WaterfallStep("End", 115, IsTotal: true)], label: "WF");
        plot.AutoScale();

        // Act
        int opCount = RenderToOpCount(plot);
        string csv = plot.GetCsvText();

        // Assert
        Assert.IsTrue(opCount > 25);
        StringAssert.Contains(csv, "Boxes");
        StringAssert.Contains(csv, "WF");
    }

    /// <summary>驗證 Radar、Polar、Funnel 與 Treemap 非笛卡兒／階層圖表皆正常算繪。</summary>
    [TestMethod]
    public void Given_RadialAndHierarchyPlottables_When_Rendered_Then_EmitsDrawOps()
    {
        // Arrange
        var radar = new PlotModel();
        radar.Add.Radar(["Speed", "Mem", "Acc", "Cost", "AOT"], [new RadarSeries("V2", [90, 85, 92, 70, 100], Color.FromHex("#38BDF8"))], maxValue: 100);

        var polar = new PlotModel();
        double[] angles = [0, 45, 90, 135, 180, 225, 270, 315];
        double[] radii = [0.8, 0.5, 0.9, 0.4, 0.7, 0.6, 0.85, 0.55];
        PolarPlot pp = polar.Add.Polar(angles, radii, anglesInDegrees: true, label: "Pattern");
        pp.CloseLoop = true;
        pp.FillArea = true;

        var funnel = new PlotModel();
        funnel.Add.Funnel([new FunnelStage("Visit", 1000), new FunnelStage("Trial", 420), new FunnelStage("Paid", 120)], label: "Conv");

        var treemap = new PlotModel();
        treemap.Add.Treemap([new TreemapItem("Core", 45), new TreemapItem("Codecs", 30), new TreemapItem("Charts", 25)], label: "Pkg");

        // Act & Assert
        Assert.IsTrue(RenderToOpCount(radar) > 15);
        Assert.IsTrue(RenderToOpCount(polar) > 10);
        Assert.IsTrue(RenderToOpCount(funnel) > 5);
        Assert.IsTrue(RenderToOpCount(treemap) > 5);
    }

    /// <summary>驗證空白資料集合不會拋出例外且能安全略過算繪。</summary>
    [TestMethod]
    public void Given_EmptyPlottables_When_Rendered_Then_DoesNotThrow()
    {
        // Arrange
        var plot = new PlotModel();
        plot.Add.Signal([]);
        plot.Add.Scatter([], []);
        plot.Add.Bars([]);
        plot.Add.Candlestick([]);
        plot.Add.Heatmap([], 0, 0);
        plot.Add.Pie([]);
        plot.Add.Sparkline([]);
        plot.Add.BoxPlot([]);
        plot.Add.ViolinPlot([]);
        plot.Add.Radar([], []);
        plot.Add.Waterfall([]);
        plot.Add.Funnel([]);
        plot.Add.Treemap([]);
        plot.Add.Bubble([], [], []);
        plot.Add.StackedArea([], []);
        plot.Add.StepLine([], []);
        plot.Add.Lollipop([], []);
        plot.Add.Bullet([]);
        plot.Add.Polar([], []);

        // Act
        int opCount = RenderToOpCount(plot);

        // Assert
        Assert.IsTrue(opCount >= 0);
    }

    /// <summary>驗證單點 StackedAreaPlot 置中 X 軸範圍並輸出堆疊填色矩形、上緣線與端點圓標記。</summary>
    [TestMethod]
    public void Given_SinglePointStackedArea_When_Rendered_Then_EmitsBandFillBorderAndDot()
    {
        // Arrange
        var plot = new PlotModel();
        plot.Add.StackedArea(
            [2.0],
            [
                new StackedAreaSeries("Output", [120.0], Color.FromHex("#34D399")),
                new StackedAreaSeries("Prompt", [80.0], Color.FromHex("#F97316"))
            ]);
        plot.AutoScale();
        AxisLimits limits = plot.Axes.GetLimits();
        using var cb = new CommandBuffer(256);
        var canvas = new FrameCanvas(cb);

        // Act
        plot.Render(ref canvas, new RectF(0f, 0f, 400f, 240f));
        canvas.Commit();
        int fillRects = 0, lines = 0, ellipses = 0;
        ReadOnlySpan<DrawOp> ops = cb.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            if (ops[i].Kind == DrawOpKind.FillRect) fillRects++;
            else if (ops[i].Kind == DrawOpKind.DrawLine) lines++;
            else if (ops[i].Kind == DrawOpKind.FillEllipse) ellipses++;
        }

        // Assert
        Assert.IsTrue(limits.Left < 2.0 && limits.Right > 2.0);
        Assert.IsTrue(limits.Top >= 200.0);
        Assert.IsTrue(fillRects >= 4); // figure/data bg + 2 stacked bands
        Assert.IsTrue(lines >= 2);
        Assert.AreEqual(2, ellipses);
    }

    /// <summary>驗證 36px 高之緊湊 BulletPlot 將標籤繪製於裁切區內且不與長條重疊。</summary>
    [TestMethod]
    public void Given_CompactBulletPlotWithLabel_When_Rendered_Then_LabelStaysInsideClipWithoutOverlap()
    {
        // Arrange
        var plot = new PlotModel();
        plot.Axes.Bottom.IsVisible = false;
        plot.Axes.Left.IsVisible = false;
        plot.Add.Bullet([new BulletItem("DFlash2", 78.0, 80.0, 40.0, 75.0, 100.0)]);
        plot.AutoScale();
        var bounds = new RectF(0f, 0f, 240f, 36f);
        RectF dr = plot.ComputeLayoutGeometry(bounds).DataRect;
        using var cb = new CommandBuffer(128);
        var canvas = new FrameCanvas(cb);

        // Act
        plot.Render(ref canvas, bounds);
        canvas.Commit();
        bool foundLabel = false;
        RectF labelRect = default;
        float minBarTop = float.PositiveInfinity;
        ReadOnlySpan<DrawOp> ops = cb.Ops;
        for (int i = 0; i < ops.Length; i++)
        {
            if (ops[i].Kind == DrawOpKind.DrawText)
            {
                string txt = new(cb.GetChars(ops[i].TextOffset, ops[i].TextLength));
                if (txt == "DFlash2") { foundLabel = true; labelRect = ops[i].Bounds; }
            }
            else if (ops[i].Kind == DrawOpKind.FillRect && ops[i].Bounds.Y >= dr.Y && ops[i].Bounds.Height < dr.Height)
            {
                if (ops[i].Bounds.Y < minBarTop) minBarTop = ops[i].Bounds.Y;
            }
        }

        // Assert
        Assert.IsTrue(foundLabel);
        Assert.IsTrue(labelRect.Y >= dr.Y);
        Assert.IsTrue(labelRect.Bottom <= dr.Bottom);
        Assert.IsTrue(labelRect.Bottom <= minBarTop + 0.5f);
    }

    /// <summary>驗證 StackedBarSeries 具名多載正確堆疊基準值並自動縮放 Y 軸。</summary>
    [TestMethod]
    public void Given_StackedBarSeriesOverload_When_AddedAndAutoScaled_Then_StacksValuesCorrectly()
    {
        // Arrange
        var plot = new PlotModel();
        StackedBarSeries[] series =
        [
            new("Output", [10.0, 20.0], Color.FromHex("#34D399")),
            new("Prompt", [5.0, 15.0], Color.FromHex("#F97316"))
        ];

        // Act
        IReadOnlyList<BarPlot> bars = plot.Add.StackedBars([0.0, 1.0], series);
        plot.AutoScale();

        // Assert
        Assert.AreEqual(2, bars.Count);
        Assert.AreEqual(2, bars[0].Bars.Count);
        Assert.AreEqual(2, bars[1].Bars.Count);
        Assert.AreEqual(10.0, bars[1].Bars[0].ValueBase, 1e-9);
        Assert.AreEqual(15.0, bars[1].Bars[0].Value, 1e-9);
        Assert.AreEqual(35.0, bars[1].Bars[1].Value, 1e-9);
        Assert.IsTrue(plot.Axes.GetLimits().Top >= 35.0);
    }

    /// <summary>驗證實心 Pie 與中空 Donut 皆改用平滑解析式 DrawArc 指令且不產生多邊形鋸齒填色。</summary>
    [TestMethod]
    public void Given_PieAndDonut_When_Rendered_Then_EmitsSmoothDrawArcOpsInsteadOfPolygons()
    {
        // Arrange
        var piePlot = new PlotModel();
        piePlot.Add.Pie([new PieSlice("A", 60.0, Color.FromHex("#38BDF8")), new PieSlice("B", 40.0, Color.FromHex("#34D399"))]);
        var donutPlot = new PlotModel();
        donutPlot.Add.Donut([new PieSlice("Active", 70.0, Color.FromHex("#38BDF8")), new PieSlice("Rest", 30.0, Color.FromHex("#334155"))], innerFraction: 0.65f);

        using var pieCb = new CommandBuffer(64);
        var pieCanvas = new FrameCanvas(pieCb);
        using var donutCb = new CommandBuffer(64);
        var donutCanvas = new FrameCanvas(donutCb);

        // Act
        piePlot.Render(ref pieCanvas, new RectF(0f, 0f, 240f, 240f));
        pieCanvas.Commit();
        donutPlot.Render(ref donutCanvas, new RectF(0f, 0f, 240f, 240f));
        donutCanvas.Commit();

        int pieArcs = 0, piePolys = 0, donutArcs = 0, donutPolys = 0;
        ReadOnlySpan<DrawOp> pieOps = pieCb.Ops;
        for (int i = 0; i < pieOps.Length; i++)
        {
            if (pieOps[i].Kind == DrawOpKind.DrawArc) pieArcs++;
            else if (pieOps[i].Kind == DrawOpKind.FillPolygon) piePolys++;
        }
        ReadOnlySpan<DrawOp> donutOps = donutCb.Ops;
        for (int i = 0; i < donutOps.Length; i++)
        {
            if (donutOps[i].Kind == DrawOpKind.DrawArc) donutArcs++;
            else if (donutOps[i].Kind == DrawOpKind.FillPolygon) donutPolys++;
        }

        // Assert
        Assert.AreEqual(2, pieArcs);
        Assert.AreEqual(0, piePolys);
        Assert.AreEqual(2, donutArcs);
        Assert.AreEqual(0, donutPolys);
    }
}
