using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>信賴區間／誤差帶填充圖（支援 NaN 斷點與 LTTB 聯合面積降採樣）。</summary>
public sealed class FillYPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public FillYPlot(double[] xs, double[] y1, double[] y2)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(y1);
        ArgumentNullException.ThrowIfNull(y2);
        Xs = xs;
        Y1 = y1;
        Y2 = y2;
    }

    public double[] Xs { get; }
    public double[] Y1 { get; }
    public double[] Y2 { get; }
    public Color FillColor { get; set; } = new(22, 114, 198, 56);
    public Color LineColor { get; set; } = new(22, 114, 198, 175);
    public float LineWidth { get; set; } = 1.2f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        int n = Math.Min(Xs.Length, Math.Min(Y1.Length, Y2.Length));
        if (n == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            double x = Xs[i], a = Y1[i], b = Y2[i];
            if (!double.IsFinite(x) || !double.IsFinite(a) || !double.IsFinite(b)) continue;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            double lo = Math.Min(a, b), hi = Math.Max(a, b);
            if (lo < minY) minY = lo; if (hi > maxY) maxY = hi;
        }
        return double.IsFinite(minX) && double.IsFinite(minY)
            ? new AxisLimits(minX, maxX, minY, maxY)
            : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, LineColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Math.Min(Y1.Length, Y2.Length));
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double bestDxPx = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Y1[i]) || !double.IsFinite(Y2[i])) continue;
            float px = coords.GetPixelX(Xs[i]);
            if (!float.IsFinite(px)) continue;
            double dxPx = Math.Abs(px - qx);
            if (dxPx < bestDxPx) { bestDxPx = dxPx; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        float bx = coords.GetPixelX(Xs[bestIdx]);
        float py1 = coords.GetPixelY(Y1[bestIdx]), py2 = coords.GetPixelY(Y2[bestIdx]);
        double d1 = Math.Sqrt(((bx - qx) * (bx - qx)) + ((py1 - qy) * (py1 - qy)));
        double d2 = Math.Sqrt(((bx - qx) * (bx - qx)) + ((py2 - qy) * (py2 - qy)));
        bool useY1 = d1 <= d2;
        string lbl = string.IsNullOrEmpty(Label) ? "FillY" : Label;
        string tip = string.Create(CultureInfo.InvariantCulture,
            $"{lbl}: X={TickGenerator.FormatNumber(Xs[bestIdx])} Y=[{TickGenerator.FormatNumber(Math.Min(Y1[bestIdx], Y2[bestIdx]))}, {TickGenerator.FormatNumber(Math.Max(Y1[bestIdx], Y2[bestIdx]))}]");
        nearest = new NearestDataPoint(lbl, Xs[bestIdx], useY1 ? Y1[bestIdx] : Y2[bestIdx], bx, useY1 ? py1 : py2,
            Math.Min(d1, d2), LineColor.A > 0 ? LineColor : FillColor, bestIdx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>對稱／不對稱誤差線圖 (ErrorBars)。</summary>
public sealed class ErrorBarsPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public ErrorBarsPlot(double[] xs, double[] ys, double[] yErrorsPositive, double[]? yErrorsNegative = null)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        ArgumentNullException.ThrowIfNull(yErrorsPositive);
        Xs = xs;
        Ys = ys;
        YErrorsPositive = yErrorsPositive;
        YErrorsNegative = yErrorsNegative ?? yErrorsPositive;
    }

    public double[] Xs { get; }
    public double[] Ys { get; }
    public double[] YErrorsPositive { get; }
    public double[] YErrorsNegative { get; }
    public Color Color { get; set; } = Color.FromHex("#1F2937");
    public float LineWidth { get; set; } = 1.5f;
    public float CapWidth { get; set; } = 8f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        int n = Math.Min(Xs.Length, Math.Min(Ys.Length, Math.Min(YErrorsPositive.Length, YErrorsNegative.Length)));
        if (n == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            double x = Xs[i], y = Ys[i], pos = YErrorsPositive[i], neg = YErrorsNegative[i];
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(pos) || !double.IsFinite(neg)) continue;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            double lo = Math.Min(y, Math.Min(y - neg, y + pos));
            double hi = Math.Max(y, Math.Max(y - neg, y + pos));
            if (lo < minY) minY = lo; if (hi > maxY) maxY = hi;
        }
        return double.IsFinite(minX) && double.IsFinite(minY)
            ? new AxisLimits(minX, maxX, minY, maxY)
            : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape.Plus, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Xs.Length, Math.Min(Ys.Length, Math.Min(YErrorsPositive.Length, YErrorsNegative.Length)));
        if (!IsVisible || n == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;
        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(Xs[i]) || !double.IsFinite(Ys[i]) ||
                !double.IsFinite(YErrorsPositive[i]) || !double.IsFinite(YErrorsNegative[i])) continue;
            float px = coords.GetPixelX(Xs[i]), py = coords.GetPixelY(Ys[i]);
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = i; }
        }
        if (bestIdx < 0) return false;
        double pos = YErrorsPositive[bestIdx], neg = YErrorsNegative[bestIdx];
        string lbl = string.IsNullOrEmpty(Label) ? "ErrorBars" : Label;
        string tip = string.Create(CultureInfo.InvariantCulture,
            $"{lbl}: X={TickGenerator.FormatNumber(Xs[bestIdx])} Y={TickGenerator.FormatNumber(Ys[bestIdx])} (+{TickGenerator.FormatNumber(pos)}/-{TickGenerator.FormatNumber(neg)})");
        nearest = new NearestDataPoint(lbl, Xs[bestIdx], Ys[bestIdx], coords.GetPixelX(Xs[bestIdx]), coords.GetPixelY(Ys[bestIdx]),
            Math.Sqrt(bestDistSq), Color, bestIdx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}
