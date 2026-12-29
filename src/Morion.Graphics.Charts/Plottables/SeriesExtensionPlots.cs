using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>氣泡圖 (Bubble Plot)：以第三維度 <see cref="Sizes"/> 控制圓點半徑，支援選配色彩映射。</summary>
public sealed class BubblePlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public BubblePlot(double[] xs, double[] ys, double[] sizes, double[]? colorValues = null)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        ArgumentNullException.ThrowIfNull(sizes);
        Xs = xs;
        Ys = ys;
        Sizes = sizes;
        ColorValues = colorValues;
    }

    public double[] Xs { get; }
    public double[] Ys { get; }
    public double[] Sizes { get; }
    public double[]? ColorValues { get; }
    public ColormapKind Colormap { get; set; } = ColormapKind.Viridis;
    public Color FillColor { get; set; } = new(56, 189, 248, 148);
    public Color BorderColor { get; set; } = Color.FromHex("#38BDF8");
    public float MinRadius { get; set; } = 4f;
    public float MaxRadius { get; set; } = 26f;
    public float BorderWidth { get; set; } = 1.2f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        int n = Math.Min(Xs.Length, Math.Min(Ys.Length, Sizes.Length));
        if (n == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            if (Xs[i] < minX) minX = Xs[i]; if (Xs[i] > maxX) maxX = Xs[i];
            if (Ys[i] < minY) minY = Ys[i]; if (Ys[i] > maxY) maxY = Ys[i];
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, BorderColor, MarkerShape.FilledCircle, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Math.Min(Ys.Length, Sizes.Length));
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            float px = coords.GetPixelX(Xs[i]), py = coords.GetPixelY(Ys[i]);
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        string lbl = string.IsNullOrEmpty(Label) ? "Bubble" : Label;
        string tip = string.Create(CultureInfo.InvariantCulture, $"{lbl}: X={TickGenerator.FormatNumber(Xs[bestIdx])} Y={TickGenerator.FormatNumber(Ys[bestIdx])} Size={TickGenerator.FormatNumber(Sizes[bestIdx])}");
        nearest = new NearestDataPoint(lbl, Xs[bestIdx], Ys[bestIdx], coords.GetPixelX(Xs[bestIdx]), coords.GetPixelY(Ys[bestIdx]),
            Math.Sqrt(bestDistSq), BorderColor, bestIdx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record StackedAreaSeries(string Label, double[] Values, Color Color, byte FillAlpha = 140);

/// <summary>堆疊面積圖 (Stacked Area Chart)：多序列累計堆疊區域與邊線繪製。</summary>
public sealed class StackedAreaPlot : IPlottable
{
    public StackedAreaPlot(double[] xs, IReadOnlyList<StackedAreaSeries> series)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(series);
        Xs = xs;
        Series = series;
    }

    public double[] Xs { get; }
    public IReadOnlyList<StackedAreaSeries> Series { get; }
    public float BorderLineWidth { get; set; } = 1.4f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Xs.Length == 0 || Series.Count == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = 0.0;
        for (int i = 0; i < Xs.Length; i++)
        {
            double x = Xs[i];
            if (!double.IsFinite(x)) continue;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            double stack = 0.0;
            for (int s = 0; s < Series.Count; s++)
            {
                double[] vals = Series[s].Values;
                if (i < vals.Length && double.IsFinite(vals[i]) && vals[i] > 0.0) stack += vals[i];
            }
            if (stack > maxY) maxY = stack;
        }
        if (!double.IsFinite(minX)) return null;
        if (Xs.Length == 1 || maxX - minX < 1e-12) { minX -= 0.5; maxX += 0.5; }
        return new AxisLimits(minX, maxX, 0.0, maxY > 0.0 ? maxY : 1.0);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
    {
        if (Series.Count == 0) return [];
        var items = new LegendItem[Series.Count];
        for (int i = 0; i < Series.Count; i++)
            items[i] = new LegendItem(Series[i].Label, Series[i].Color, MarkerShape.FilledSquare, IsVisible, this, i);
        return items;
    }

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Xs.Length == 0 || Series.Count == 0) return false;
        double bestDx = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < Xs.Length; i++)
        {
            if (!double.IsFinite(Xs[i])) continue;
            double dx = Math.Abs(Xs[i] - dataX);
            if (dx < bestDx) { bestDx = dx; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        double total = 0.0;
        for (int s = 0; s < Series.Count; s++)
            if (bestIdx < Series[s].Values.Length && double.IsFinite(Series[s].Values[bestIdx])) total += Series[s].Values[bestIdx];
        nearest = new NearestDataPoint(string.IsNullOrEmpty(Label) ? "StackedArea" : Label, Xs[bestIdx], total,
            coords.GetPixelX(Xs[bestIdx]), coords.GetPixelY(total), 0.0, Series[0].Color, bestIdx, null, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>獨立階梯折線圖 (StepLine Plot)：支援 <see cref="StepMode.StepBefore"/>、<see cref="StepMode.StepAfter"/> 與 <see cref="StepMode.StepMid"/>。</summary>
public sealed class StepLinePlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public StepLinePlot(double[] xs, double[] ys, StepMode mode = StepMode.StepAfter)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        Xs = xs;
        Ys = ys;
        Mode = mode;
    }

    public double[] Xs { get; }
    public double[] Ys { get; }
    public StepMode Mode { get; set; }
    public Color Color { get; set; } = Color.FromHex("#1672C6");
    public float LineWidth { get; set; } = 2f;
    public LinePattern LinePattern { get; set; } = LinePattern.Solid;
    public bool FillUnderCurve { get; set; }
    public byte FillAlpha { get; set; } = 42;
    public MarkerShape MarkerShape { get; set; } = MarkerShape.None;
    public float MarkerSize { get; set; } = 5f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        int n = Math.Min(Xs.Length, Ys.Length);
        if (n == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            if (Xs[i] < minX) minX = Xs[i]; if (Xs[i] > maxX) maxX = Xs[i];
            if (Ys[i] < minY) minY = Ys[i]; if (Ys[i] > maxY) maxY = Ys[i];
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Ys.Length);
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            float px = coords.GetPixelX(Xs[i]), py = coords.GetPixelY(Ys[i]);
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        nearest = new NearestDataPoint(string.IsNullOrEmpty(Label) ? "StepLine" : Label, Xs[bestIdx], Ys[bestIdx],
            coords.GetPixelX(Xs[bestIdx]), coords.GetPixelY(Ys[bestIdx]), Math.Sqrt(bestDistSq), Color, bestIdx, null, XAxisEdge, YAxisEdge);
        return true;
    }
}
