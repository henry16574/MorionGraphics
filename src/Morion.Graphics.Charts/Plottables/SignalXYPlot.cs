using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>單調遞增 X 軸之 SignalXY 圖（非單調或含 NaN 時自動退回安全 LTTB 降採樣）。</summary>
public sealed class SignalXYPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public SignalXYPlot(double[] xs, double[] ys)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        Xs = xs;
        Ys = ys;
    }

    public double[] Xs { get; }
    public double[] Ys { get; }
    public Color Color { get; set; } = Color.FromHex("#0FA568");
    public float LineWidth { get; set; } = 1.6f;
    public LinePattern LinePattern { get; set; } = LinePattern.Solid;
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
            double x = Xs[i], y = Ys[i];
            if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
        }
        return double.IsFinite(minX) && double.IsFinite(minY)
            ? new AxisLimits(minX, Math.Max(minX + 1e-6, maxX), minY, maxY)
            : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape.None, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Ys.Length);
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;

        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        ReadOnlySpan<double> xsSpan = Xs.AsSpan(0, n);
        int w0 = 0, w1 = n - 1;
        if (PlotDecimation.IsAllFiniteAndMonotonicNonDecreasing(xsSpan))
        {
            int center = Math.Clamp(PlotDecimation.LowerBound(xsSpan, dataX), 0, n - 1);
            double dLeft = coords.GetDataX(qx - 2f), dRight = coords.GetDataX(qx + 2f);
            w0 = Math.Max(0, Math.Min(center - 1, PlotDecimation.LowerBound(xsSpan, Math.Min(dLeft, dRight)) - 1));
            w1 = Math.Min(n - 1, Math.Max(center + 1, PlotDecimation.UpperBound(xsSpan, Math.Max(dLeft, dRight))));
            if (w1 - w0 > 4096) { w0 = Math.Max(0, center - 2048); w1 = Math.Min(n - 1, center + 2048); }
        }

        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        float bestPx = 0f, bestPy = 0f;
        for (int i = w0; i <= w1; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i])) continue;
            float px = coords.GetPixelX(Xs[i]), py = coords.GetPixelY(Ys[i]);
            if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; bestPx = px; bestPy = py; }
        }

        if (bestIdx < 0) return false;
        nearest = new NearestDataPoint(
            string.IsNullOrEmpty(Label) ? "SignalXY" : Label,
            Xs[bestIdx], Ys[bestIdx], bestPx, bestPy,
            Math.Sqrt(bestDistSq), Color, PointIndex: bestIdx, XAxisEdge: XAxisEdge, YAxisEdge: YAxisEdge);
        return true;
    }
}
