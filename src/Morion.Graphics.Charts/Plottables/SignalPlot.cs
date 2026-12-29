using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>百萬級等距訊號圖（搭配逐像素欄位 Min/Max 包絡線降採樣實現零失真極值繪製）。</summary>
public sealed class SignalPlot : IPlottable
{
    private double _period = 1.0;
    private LegendItem[]? _legendCache;

    public SignalPlot(double[] values, double period = 1.0, double xOffset = 0.0)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = values;
        Period = period;
        XOffset = xOffset;
    }

    public double[] Values { get; }
    public double Period { get => _period; set => _period = double.IsFinite(value) && value > 0.0 ? value : 1.0; }
    public double XOffset { get; set; }
    public Color Color { get; set; } = Color.FromHex("#1672C6");
    public float LineWidth { get; set; } = 1.6f;
    public LinePattern LinePattern { get; set; } = LinePattern.Solid;
    public bool SmoothCurve { get; set; }
    public bool FillUnderCurve { get; set; }
    public byte FillAlpha { get; set; } = 42;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        double[] vals = Values;
        if (vals.Length == 0) return null;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < vals.Length; i++)
        {
            double y = vals[i];
            if (!double.IsFinite(y)) continue;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        if (!double.IsFinite(minY)) return null;
        double xMin = XOffset;
        double xMax = XOffset + (Math.Max(1, vals.Length - 1) * Period);
        return new AxisLimits(xMin, Math.Max(xMin + Period, xMax), minY, maxY);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape.None, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        double[] vals = Values;
        int lastIdx = vals.Length - 1;
        if (!IsVisible || lastIdx < 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;

        int centerIdx = SafeRoundIndex((dataX - XOffset) / Period, 0, lastIdx);
        if (centerIdx < 0) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double dLeft = coords.GetDataX(qx - 2f), dRight = coords.GetDataX(qx + 2f);
        int w0 = Math.Min(Math.Max(0, centerIdx - 1), SafeFloorIndex((Math.Min(dLeft, dRight) - XOffset) / Period, 0, lastIdx));
        int w1 = Math.Max(Math.Min(lastIdx, centerIdx + 1), SafeCeilingIndex((Math.Max(dLeft, dRight) - XOffset) / Period, 0, lastIdx));
        if (w1 - w0 > 4096) { w0 = Math.Max(0, centerIdx - 2048); w1 = Math.Min(lastIdx, centerIdx + 2048); }

        double bestDistSq = double.PositiveInfinity;
        int bestIdx = -1;
        float bestPx = 0f, bestPy = 0f;
        for (int k = w0; k <= w1; k++)
        {
            double vy = vals[k];
            if (!double.IsFinite(vy)) continue;
            float px = coords.GetPixelX(XOffset + (k * Period)), py = coords.GetPixelY(vy);
            if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = k; bestPx = px; bestPy = py; }
        }

        if (bestIdx < 0) return false;
        nearest = new NearestDataPoint(
            string.IsNullOrEmpty(Label) ? "Signal" : Label,
            XOffset + (bestIdx * Period), vals[bestIdx], bestPx, bestPy,
            Math.Sqrt(bestDistSq), Color, PointIndex: bestIdx, XAxisEdge: XAxisEdge, YAxisEdge: YAxisEdge);
        return true;
    }

    internal static void ScanColumnEnvelope(
        double[] values, int k0, int k1, bool isXInverted,
        out bool anyFinite, out bool startedWithGap, out bool endedWithGap,
        out double firstY, out double minY, out double maxY, out double lastY)
    {
        anyFinite = false; startedWithGap = false; endedWithGap = false;
        firstY = double.NaN; minY = double.PositiveInfinity; maxY = double.NegativeInfinity; lastY = double.NaN;
        int step = isXInverted ? -1 : 1;
        int start = isXInverted ? k1 : k0;
        int end = isXInverted ? k0 : k1;
        for (int k = start; isXInverted ? k >= end : k <= end; k += step)
        {
            double v = values[k];
            if (double.IsFinite(v))
            {
                if (!anyFinite) { firstY = v; anyFinite = true; }
                if (v < minY) minY = v;
                if (v > maxY) maxY = v;
                lastY = v;
                endedWithGap = false;
            }
            else
            {
                if (!anyFinite) startedWithGap = true;
                else endedWithGap = true;
            }
        }
    }

    internal static int SafeFloorIndex(double raw, int min, int max)
        => double.IsNaN(raw) ? min : (Math.Floor(raw) <= min ? min : (Math.Floor(raw) >= max ? max : (int)Math.Floor(raw)));

    internal static int SafeCeilingIndex(double raw, int min, int max)
        => double.IsNaN(raw) ? max : (Math.Ceiling(raw) <= min ? min : (Math.Ceiling(raw) >= max ? max : (int)Math.Ceiling(raw)));

    internal static int SafeRoundIndex(double raw, int min, int max)
        => double.IsNaN(raw) ? -1 : (Math.Round(raw) <= min ? min : (Math.Round(raw) >= max ? max : (int)Math.Round(raw)));
}
