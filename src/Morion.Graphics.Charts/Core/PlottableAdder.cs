using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Core;

/// <summary>流暢的圖表物件新增門面（完整涵蓋全部 30 種可繪物件與便捷多載）。</summary>
public sealed class PlottableAdder
{
    private readonly PlotModel _plot;
    private int _colorCursor;

    internal PlottableAdder(PlotModel plot) => _plot = plot;

    private Color NextColor() => ChartPalettes.GetSeriesColor(_plot.Palette, _colorCursor++);

    // 1. SignalPlot
    public SignalPlot Signal(double[] ys, double period = 1.0, double xOffset = 0.0, Color? color = null, string? label = null)
    {
        var sp = new SignalPlot(ys, period, xOffset) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(sp);
        return sp;
    }

    // 2. SignalXYPlot
    public SignalXYPlot SignalXY(double[] xs, double[] ys, Color? color = null, string? label = null)
    {
        var sp = new SignalXYPlot(xs, ys) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(sp);
        return sp;
    }

    // 3. ScatterPlot
    public ScatterPlot Scatter(double[] xs, double[] ys, Color? color = null, string? label = null)
    {
        var sc = new ScatterPlot(xs, ys) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(sc);
        return sc;
    }

    public ScatterPlot ScatterLine(double[] xs, double[] ys, Color? color = null, string? label = null)
    {
        var sc = Scatter(xs, ys, color, label);
        sc.MarkerShape = MarkerShape.None;
        sc.ConnectPoints = true;
        return sc;
    }

    // 4. BarPlot (+ HorizontalBars + StackedBars)
    public BarPlot Bars(IReadOnlyList<BarItem> items, double barWidth = 0.72, Color? fillColor = null, string? label = null)
    {
        var bp = new BarPlot(items, barWidth) { FillColor = fillColor ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(bp);
        return bp;
    }

    public BarPlot Bars(double[] positions, double[] values, double barWidth = 0.72, Color? fillColor = null, string? label = null)
    {
        int n = Math.Min(positions.Length, values.Length);
        var items = new BarItem[n];
        for (int i = 0; i < n; i++) items[i] = new BarItem(positions[i], values[i]);
        return Bars(items, barWidth, fillColor, label);
    }

    public BarPlot HorizontalBars(IReadOnlyList<BarItem> items, double barWidth = 0.72, Color? fillColor = null, string? label = null)
    {
        var bp = Bars(items, barWidth, fillColor, label);
        bp.Orientation = BarOrientation.Horizontal;
        return bp;
    }

    public BarPlot HorizontalBars(double[] positions, double[] values, double barWidth = 0.72, Color? fillColor = null, string? label = null)
    {
        var bp = Bars(positions, values, barWidth, fillColor, label);
        bp.Orientation = BarOrientation.Horizontal;
        return bp;
    }

    public IReadOnlyList<BarPlot> StackedBars(double[] positions, IReadOnlyList<(string Label, double[] Values, Color? Color)> series, double barWidth = 0.68)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(series);
        var result = new List<BarPlot>(series.Count);
        double[] running = new double[positions.Length];

        for (int s = 0; s < series.Count; s++)
        {
            (string lbl, double[] vals, Color? col) = series[s];
            Color c = col ?? NextColor();
            int n = Math.Min(positions.Length, vals.Length);
            var items = new BarItem[n];
            for (int i = 0; i < n; i++)
            {
                double baseVal = running[i];
                double delta = double.IsFinite(vals[i]) ? vals[i] : 0.0;
                double topVal = baseVal + delta;
                items[i] = new BarItem(positions[i], topVal, baseVal, c, null, lbl);
                running[i] = topVal;
            }
            var bp = new BarPlot(items, barWidth) { FillColor = c, BorderColor = c.ScaleAlpha(0.8f), Label = lbl };
            _plot.AddPlottable(bp);
            result.Add(bp);
        }
        return result;
    }

    public IReadOnlyList<BarPlot> StackedBars(double[] positions, IReadOnlyList<StackedBarSeries> series, double barWidth = 0.68)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(series);
        var result = new List<BarPlot>(series.Count);
        double[] running = new double[positions.Length];

        for (int s = 0; s < series.Count; s++)
        {
            StackedBarSeries ser = series[s];
            Color c = ser.Color ?? NextColor();
            int n = Math.Min(positions.Length, ser.Values.Length);
            var items = new BarItem[n];
            for (int i = 0; i < n; i++)
            {
                double baseVal = running[i];
                double delta = double.IsFinite(ser.Values[i]) ? ser.Values[i] : 0.0;
                double topVal = baseVal + delta;
                items[i] = new BarItem(positions[i], topVal, baseVal, c, null, ser.Label);
                running[i] = topVal;
            }
            var bp = new BarPlot(items, barWidth) { FillColor = c, BorderColor = c.ScaleAlpha(0.8f), Label = ser.Label };
            _plot.AddPlottable(bp);
            result.Add(bp);
        }
        return result;
    }

    // 5. HistogramPlot
    public HistogramPlot Histogram(ReadOnlySpan<double> values, int binCount = 20, bool normalizeDensity = false, Color? fillColor = null, string? label = null)
    {
        (double[] centers, double[] counts, double width) = ChartStatistics.ComputeHistogram(values, binCount, normalizeDensity);
        var hp = new HistogramPlot(centers, counts, width, fillColor ?? NextColor()) { Label = label ?? "Histogram" };
        _plot.AddPlottable(hp);
        return hp;
    }

    // 6. CandlestickPlot (+ Ohlc)
    public CandlestickPlot Candlestick(IReadOnlyList<OhlcBar> bars, string? label = null)
    {
        var cp = new CandlestickPlot(bars, isOhlcMode: false) { Label = label ?? "Candlestick" };
        _plot.AddPlottable(cp);
        return cp;
    }

    public CandlestickPlot Ohlc(IReadOnlyList<OhlcBar> bars, string? label = null)
    {
        var cp = new CandlestickPlot(bars, isOhlcMode: true) { Label = label ?? "OHLC" };
        _plot.AddPlottable(cp);
        return cp;
    }

    // 7. HeatmapPlot (flat double[] WASM-friendly + double[,] convenience)
    public HeatmapPlot Heatmap(double[] flatValues, int rows, int cols, ColormapKind colormap = ColormapKind.Viridis, string? label = null)
    {
        var hm = new HeatmapPlot(flatValues, rows, cols, colormap) { Label = label ?? "Heatmap" };
        _plot.AddPlottable(hm);
        return hm;
    }

    public HeatmapPlot Heatmap(double[,] values, ColormapKind colormap = ColormapKind.Viridis, string? label = null)
    {
        var hm = new HeatmapPlot(values, colormap) { Label = label ?? "Heatmap" };
        _plot.AddPlottable(hm);
        return hm;
    }

    // 8. PiePlot (+ Donut)
    public PiePlot Pie(IReadOnlyList<PieSlice> slices, float innerFraction = 0f, string? label = null)
    {
        var pie = new PiePlot(slices, innerFraction) { Label = label ?? string.Empty };
        _plot.AddPlottable(pie);
        return pie;
    }

    public PiePlot Donut(IReadOnlyList<PieSlice> slices, float innerFraction = 0.58f, string? centerTitle = null, string? centerSubtitle = null)
    {
        var pie = new PiePlot(slices, innerFraction) { CenterTitle = centerTitle, CenterSubtitle = centerSubtitle };
        _plot.AddPlottable(pie);
        return pie;
    }

    // 9. FillYPlot
    public FillYPlot FillY(double[] xs, double[] y1, double[] y2, Color? fillColor = null, Color? lineColor = null, string? label = null)
    {
        Color c = lineColor ?? NextColor();
        var fy = new FillYPlot(xs, y1, y2) { FillColor = fillColor ?? c.WithAlpha(58), LineColor = c, Label = label ?? string.Empty };
        _plot.AddPlottable(fy);
        return fy;
    }

    // 10. ErrorBarsPlot
    public ErrorBarsPlot ErrorBars(double[] xs, double[] ys, double[] yErrorsPositive, double[]? yErrorsNegative = null, Color? color = null, string? label = null)
    {
        var eb = new ErrorBarsPlot(xs, ys, yErrorsPositive, yErrorsNegative) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(eb);
        return eb;
    }

    // 11. AxisLinePlot
    public AxisLinePlot HorizontalLine(double y, Color? color = null, string? label = null)
    {
        var line = new AxisLinePlot(y, isHorizontal: true) { Color = color ?? Color.FromHex("#D97706"), Label = label ?? string.Empty };
        _plot.AddPlottable(line);
        return line;
    }

    public AxisLinePlot VerticalLine(double x, Color? color = null, string? label = null)
    {
        var line = new AxisLinePlot(x, isHorizontal: false) { Color = color ?? Color.FromHex("#D97706"), Label = label ?? string.Empty };
        _plot.AddPlottable(line);
        return line;
    }

    // 12. AxisSpanPlot
    public AxisSpanPlot HorizontalSpan(double y1, double y2, Color? fillColor = null, string? label = null)
    {
        var span = new AxisSpanPlot(y1, y2, isHorizontal: true) { FillColor = fillColor ?? new(245, 158, 11, 42), Label = label ?? string.Empty };
        _plot.AddPlottable(span);
        return span;
    }

    public AxisSpanPlot VerticalSpan(double x1, double x2, Color? fillColor = null, string? label = null)
    {
        var span = new AxisSpanPlot(x1, x2, isHorizontal: false) { FillColor = fillColor ?? new(56, 189, 248, 38), Label = label ?? string.Empty };
        _plot.AddPlottable(span);
        return span;
    }

    // 13. CrosshairPlot
    public CrosshairPlot Crosshair(double x = double.NaN, double y = double.NaN, Color? color = null)
    {
        var ch = new CrosshairPlot { X = x, Y = y, Color = color ?? Color.FromHex("#0284C7") };
        _plot.AddPlottable(ch);
        return ch;
    }

    // 14. AnnotationPlot
    public AnnotationPlot Annotation(string text, double x = 8.0, double y = 8.0, bool inDataCoordinates = false)
    {
        var ann = new AnnotationPlot(text, x, y, inDataCoordinates);
        _plot.AddPlottable(ann);
        return ann;
    }

    // 15. DataStreamerPlot
    public DataStreamerPlot DataStreamer(int capacity = 512, double samplePeriod = 1.0, Color? color = null, string? label = null)
    {
        var ds = new DataStreamerPlot(capacity, samplePeriod) { Color = color ?? NextColor(), Label = label ?? "Stream" };
        _plot.AddPlottable(ds);
        return ds;
    }

    // 16. SparklinePlot
    public SparklinePlot Sparkline(double[] values, Color? lineColor = null, string? label = null)
    {
        Color c = lineColor ?? NextColor();
        var sp = new SparklinePlot(values) { LineColor = c, FillColor = c.WithAlpha(42), Label = label ?? string.Empty };
        _plot.AddPlottable(sp);
        return sp;
    }

    // 17. ProgressBarPlot
    public ProgressBarPlot ProgressBar(double value, double max = 100.0, double min = 0.0, Color? fillColor = null, string? label = null)
    {
        var pb = new ProgressBarPlot(value, max, min) { FillColor = fillColor ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(pb);
        return pb;
    }

    public ProgressBarPlot ProgressBars(IReadOnlyList<ProgressItem> items, double max = 100.0, double min = 0.0, string? label = null)
    {
        var pb = new ProgressBarPlot(items, max, min) { FillColor = NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(pb);
        return pb;
    }

    // 18. RadialGaugePlot
    public RadialGaugePlot RadialGauge(double value, double min = 0.0, double max = 100.0, Color? fillColor = null, string? label = null)
    {
        var rg = new RadialGaugePlot(value, min, max) { FillColor = fillColor ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(rg);
        return rg;
    }

    // 19. BoxPlot
    public BoxPlot BoxPlot(IReadOnlyList<BoxGroupItem> boxes, double boxWidth = 0.56, string? label = null)
    {
        Color c = NextColor();
        var bp = new BoxPlot(boxes, boxWidth) { FillColor = c.WithAlpha(110), StrokeColor = c, Label = label ?? string.Empty };
        _plot.AddPlottable(bp);
        return bp;
    }

    // 20. ViolinPlot
    public ViolinPlot ViolinPlot(IReadOnlyList<ViolinGroupItem> violins, double maxWidth = 0.72, string? label = null)
    {
        Color c = NextColor();
        var vp = new ViolinPlot(violins, maxWidth) { FillColor = c.WithAlpha(115), StrokeColor = c, Label = label ?? string.Empty };
        _plot.AddPlottable(vp);
        return vp;
    }

    // 21. RadarPlot
    public RadarPlot Radar(IReadOnlyList<string> axes, IReadOnlyList<RadarSeries> series, double maxValue = 0.0, string? label = null)
    {
        var rp = new RadarPlot(axes, series, maxValue) { Label = label ?? string.Empty };
        _plot.AddPlottable(rp);
        return rp;
    }

    // 22. WaterfallPlot
    public WaterfallPlot Waterfall(IReadOnlyList<WaterfallStep> steps, double barWidth = 0.66, string? label = null)
    {
        var wf = new WaterfallPlot(steps, barWidth) { Label = label ?? string.Empty };
        _plot.AddPlottable(wf);
        return wf;
    }

    // 23. FunnelPlot
    public FunnelPlot Funnel(IReadOnlyList<FunnelStage> stages, string? label = null)
    {
        var fn = new FunnelPlot(stages) { DefaultColor = NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(fn);
        return fn;
    }

    // 24. TreemapPlot
    public TreemapPlot Treemap(IReadOnlyList<TreemapItem> items, string? label = null)
    {
        var tm = new TreemapPlot(items) { DefaultColor = NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(tm);
        return tm;
    }

    // 25. BubblePlot
    public BubblePlot Bubble(double[] xs, double[] ys, double[] sizes, double[]? colorValues = null, Color? color = null, string? label = null)
    {
        Color c = color ?? NextColor();
        var bb = new BubblePlot(xs, ys, sizes, colorValues) { FillColor = c.WithAlpha(148), BorderColor = c, Label = label ?? string.Empty };
        _plot.AddPlottable(bb);
        return bb;
    }

    // 26. StackedAreaPlot
    public StackedAreaPlot StackedArea(double[] xs, IReadOnlyList<StackedAreaSeries> series, string? label = null)
    {
        var sa = new StackedAreaPlot(xs, series) { Label = label ?? string.Empty };
        _plot.AddPlottable(sa);
        return sa;
    }

    // 27. StepLinePlot
    public StepLinePlot StepLine(double[] xs, double[] ys, StepMode mode = StepMode.StepAfter, Color? color = null, string? label = null)
    {
        var sl = new StepLinePlot(xs, ys, mode) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(sl);
        return sl;
    }

    // 28. LollipopPlot
    public LollipopPlot Lollipop(double[] positions, double[] values, Color? color = null, string? label = null)
    {
        var lp = new LollipopPlot(positions, values) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(lp);
        return lp;
    }

    // 29. BulletPlot
    public BulletPlot Bullet(IReadOnlyList<BulletItem> items, string? label = null)
    {
        var bp = new BulletPlot(items) { ActualColor = NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(bp);
        return bp;
    }

    // 30. PolarPlot
    public PolarPlot Polar(double[] angles, double[] radii, bool anglesInDegrees = false, Color? color = null, string? label = null)
    {
        var pp = new PolarPlot(angles, radii, anglesInDegrees) { Color = color ?? NextColor(), Label = label ?? string.Empty };
        _plot.AddPlottable(pp);
        return pp;
    }
}
