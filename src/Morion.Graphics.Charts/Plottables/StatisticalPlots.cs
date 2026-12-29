using System.Globalization;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Statistics;

namespace Morion.Graphics.Charts.Plottables;

public sealed record BoxGroupItem(double Position, string Label, BoxSummary Summary, Color? Color = null);

/// <summary>箱形圖 (Box &amp; Whisker Plot)：呈現四分位箱體、中位數、平均值、鬚線與離群值點。</summary>
public sealed class BoxPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public BoxPlot(IReadOnlyList<BoxGroupItem> boxes, double boxWidth = 0.56)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        Boxes = boxes;
        BoxWidth = double.IsFinite(boxWidth) && boxWidth > 1e-6 ? boxWidth : 0.56;
    }

    public IReadOnlyList<BoxGroupItem> Boxes { get; }
    public double BoxWidth { get; set; }
    public Color FillColor { get; set; } = new(56, 189, 248, 128);
    public Color StrokeColor { get; set; } = Color.FromHex("#0284C7");
    public Color MedianColor { get; set; } = Color.FromHex("#FFFFFF");
    public bool ShowOutliers { get; set; } = true;
    public bool ShowMean { get; set; }
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Boxes.Count == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double half = BoxWidth * 0.5;
        for (int i = 0; i < Boxes.Count; i++)
        {
            BoxGroupItem b = Boxes[i];
            if (!double.IsFinite(b.Position) || !b.Summary.IsValid) continue;
            minX = Math.Min(minX, b.Position - half); maxX = Math.Max(maxX, b.Position + half);
            minY = Math.Min(minY, b.Summary.Min); maxY = Math.Max(maxY, b.Summary.Max);
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, StrokeColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Boxes.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        double bestDx = double.PositiveInfinity;
        int best = -1;
        for (int i = 0; i < Boxes.Count; i++)
        {
            if (!Boxes[i].Summary.IsValid) continue;
            double dx = Math.Abs(Boxes[i].Position - dataX);
            if (dx < bestDx) { bestDx = dx; best = i; }
        }
        if (best < 0) return false;
        BoxGroupItem b = Boxes[best];
        string tip = string.Create(CultureInfo.InvariantCulture,
            $"{b.Label}: Q1={TickGenerator.FormatNumber(b.Summary.Q1)} Med={TickGenerator.FormatNumber(b.Summary.Median)} Q3={TickGenerator.FormatNumber(b.Summary.Q3)}");
        nearest = new NearestDataPoint(b.Label, b.Position, b.Summary.Median, coords.GetPixelX(b.Position), coords.GetPixelY(b.Summary.Median),
            Math.Abs(coords.GetPixelX(b.Position) - coords.GetPixelX(dataX)), b.Color ?? StrokeColor, best, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record ViolinGroupItem(
    double Position,
    string Label,
    double[] Positions,
    double[] Densities,
    BoxSummary Summary,
    Color? Color = null);

/// <summary>小提琴圖 (Violin Plot)：結合高斯核密度估計 (KDE) 雙側對稱包絡與內嵌四分位箱線。</summary>
public sealed class ViolinPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public ViolinPlot(IReadOnlyList<ViolinGroupItem> violins, double maxWidth = 0.72)
    {
        ArgumentNullException.ThrowIfNull(violins);
        Violins = violins;
        MaxWidth = double.IsFinite(maxWidth) && maxWidth > 1e-6 ? maxWidth : 0.72;
    }

    public IReadOnlyList<ViolinGroupItem> Violins { get; }
    public double MaxWidth { get; set; }
    public Color FillColor { get; set; } = new(167, 139, 250, 120);
    public Color StrokeColor { get; set; } = Color.FromHex("#7C3AED");
    public bool ShowInnerBox { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Violins.Count == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double half = MaxWidth * 0.5;
        for (int i = 0; i < Violins.Count; i++)
        {
            ViolinGroupItem v = Violins[i];
            if (!double.IsFinite(v.Position) || v.Positions.Length == 0) continue;
            minX = Math.Min(minX, v.Position - half); maxX = Math.Max(maxX, v.Position + half);
            for (int k = 0; k < v.Positions.Length; k++)
            {
                double py = v.Positions[k];
                if (!double.IsFinite(py)) continue;
                if (py < minY) minY = py; if (py > maxY) maxY = py;
            }
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, StrokeColor, MarkerShape.FilledCircle, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Violins.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        double bestDx = double.PositiveInfinity;
        int best = -1;
        for (int i = 0; i < Violins.Count; i++)
        {
            double dx = Math.Abs(Violins[i].Position - dataX);
            if (dx < bestDx) { bestDx = dx; best = i; }
        }
        if (best < 0) return false;
        ViolinGroupItem v = Violins[best];
        nearest = new NearestDataPoint(v.Label, v.Position, v.Summary.Median, coords.GetPixelX(v.Position), coords.GetPixelY(v.Summary.Median),
            Math.Abs(coords.GetPixelX(v.Position) - coords.GetPixelX(dataX)), v.Color ?? StrokeColor, best, null, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record WaterfallStep(string Label, double Delta, bool IsTotal = false, Color? Color = null);

/// <summary>瀑布圖 (Waterfall Chart)：呈現增減變動量、累計合計柱與連接虛線。</summary>
public sealed class WaterfallPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public WaterfallPlot(IReadOnlyList<WaterfallStep> steps, double barWidth = 0.66)
    {
        ArgumentNullException.ThrowIfNull(steps);
        Steps = steps;
        BarWidth = double.IsFinite(barWidth) && barWidth > 1e-6 ? barWidth : 0.66;
    }

    public IReadOnlyList<WaterfallStep> Steps { get; }
    public double BarWidth { get; set; }
    public Color PositiveColor { get; set; } = Color.FromHex("#22C55E");
    public Color NegativeColor { get; set; } = Color.FromHex("#EF4444");
    public Color TotalColor { get; set; } = Color.FromHex("#38BDF8");
    public Color ConnectorColor { get; set; } = new(148, 163, 184, 165);
    public bool ShowConnectors { get; set; } = true;
    public bool ShowValueLabels { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Steps.Count == 0) return null;
        double running = 0.0, minY = 0.0, maxY = 0.0;
        for (int i = 0; i < Steps.Count; i++)
        {
            WaterfallStep s = Steps[i];
            if (!double.IsFinite(s.Delta)) continue;
            if (s.IsTotal)
            {
                running = s.Delta;
                minY = Math.Min(minY, Math.Min(0.0, running));
                maxY = Math.Max(maxY, Math.Max(0.0, running));
            }
            else
            {
                double next = running + s.Delta;
                minY = Math.Min(minY, Math.Min(running, next));
                maxY = Math.Max(maxY, Math.Max(running, next));
                running = next;
            }
        }
        return new AxisLimits(-0.5, Steps.Count - 0.5, minY, maxY == minY ? minY + 1.0 : maxY);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, TotalColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Steps.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        int idx = Math.Clamp((int)Math.Round(dataX), 0, Steps.Count - 1);
        WaterfallStep s = Steps[idx];
        Color col = s.Color ?? (s.IsTotal ? TotalColor : (s.Delta >= 0.0 ? PositiveColor : NegativeColor));
        string tip = string.Create(CultureInfo.InvariantCulture, $"{s.Label}: {(s.IsTotal ? "" : (s.Delta >= 0 ? "+" : ""))}{TickGenerator.FormatNumber(s.Delta)}");
        nearest = new NearestDataPoint(s.Label, idx, s.Delta, coords.GetPixelX(idx), coords.GetPixelY(s.Delta),
            Math.Abs(coords.GetPixelX(idx) - coords.GetPixelX(dataX)), col, idx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>棒棒糖圖 (Lollipop Chart)：以細莖線與端點圓球呈現離散數值比較，比傳統長條圖更清爽。</summary>
public sealed class LollipopPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public LollipopPlot(double[] positions, double[] values)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(values);
        Positions = positions;
        Values = values;
    }

    public double[] Positions { get; }
    public double[] Values { get; }
    public double Baseline { get; set; }
    public BarOrientation Orientation { get; set; } = BarOrientation.Vertical;
    public Color Color { get; set; } = Color.FromHex("#38BDF8");
    public float StemWidth { get; set; } = 2f;
    public float HeadSize { get; set; } = 9f;
    public MarkerShape HeadShape { get; set; } = MarkerShape.FilledCircle;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        int n = Math.Min(Positions.Length, Values.Length);
        if (n == 0) return null;
        double minP = double.PositiveInfinity, maxP = double.NegativeInfinity;
        double minV = Baseline, maxV = Baseline;
        for (int i = 0; i < n; i++)
        {
            double p = Positions[i], v = Values[i];
            if (!double.IsFinite(p) || !double.IsFinite(v)) continue;
            if (p < minP) minP = p; if (p > maxP) maxP = p;
            if (v < minV) minV = v; if (v > maxV) maxV = v;
        }
        if (!double.IsFinite(minP)) return null;
        return Orientation == BarOrientation.Horizontal
            ? new AxisLimits(minV, maxV, minP, maxP)
            : new AxisLimits(minP, maxP, minV, maxV);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, HeadShape, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Positions.Length, Values.Length);
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        bool horiz = Orientation == BarOrientation.Horizontal;
        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Positions[i]) || !double.IsFinite(Values[i])) continue;
            float px = coords.GetPixelX(horiz ? Values[i] : Positions[i]);
            float py = coords.GetPixelY(horiz ? Positions[i] : Values[i]);
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        float bx = coords.GetPixelX(horiz ? Values[bestIdx] : Positions[bestIdx]);
        float by = coords.GetPixelY(horiz ? Positions[bestIdx] : Values[bestIdx]);
        nearest = new NearestDataPoint(string.IsNullOrEmpty(Label) ? "Lollipop" : Label, Positions[bestIdx], Values[bestIdx],
            bx, by, Math.Sqrt(bestDistSq), Color, bestIdx, null, XAxisEdge, YAxisEdge);
        return true;
    }
}
