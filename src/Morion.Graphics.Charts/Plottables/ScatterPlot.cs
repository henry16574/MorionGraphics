using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>一般離散散佈與折線圖（支援 10 種標記形狀、線型、階梯模式、平滑曲線與 LTTB 降採樣）。</summary>
public sealed class ScatterPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public ScatterPlot(double[] xs, double[] ys)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        Xs = xs;
        Ys = ys;
    }

    public double[] Xs { get; }
    public double[] Ys { get; }
    public Color Color { get; set; } = Color.FromHex("#1672C6");
    public float LineWidth { get; set; } = 2f;
    public LinePattern LinePattern { get; set; } = LinePattern.Solid;
    public MarkerShape MarkerShape { get; set; } = MarkerShape.FilledCircle;
    public float MarkerSize { get; set; } = 6f;
    public bool ConnectPoints { get; set; } = true;
    public bool StepDisplay { get; set; }
    public bool SmoothCurve { get; set; }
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
        return double.IsFinite(minX) && double.IsFinite(minY)
            ? new AxisLimits(minX, maxX, minY, maxY)
            : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Ys.Length);
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            float px = coords.GetPixelX(Xs[i]), py = coords.GetPixelY(Ys[i]);
            if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; }
        }

        if (bestIdx < 0) return false;
        nearest = new NearestDataPoint(
            string.IsNullOrEmpty(Label) ? "Scatter" : Label,
            Xs[bestIdx], Ys[bestIdx],
            coords.GetPixelX(Xs[bestIdx]), coords.GetPixelY(Ys[bestIdx]),
            Math.Sqrt(bestDistSq), Color, PointIndex: bestIdx, XAxisEdge: XAxisEdge, YAxisEdge: YAxisEdge);
        return true;
    }
}
