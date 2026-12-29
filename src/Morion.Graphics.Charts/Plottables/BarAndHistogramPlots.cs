using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

public sealed record BarItem(
    double Position,
    double Value,
    double ValueBase = 0.0,
    Color? FillColor = null,
    Color? BorderColor = null,
    string? Label = null);

public sealed record StackedBarSeries(string Label, double[] Values, Color? Color = null);

/// <summary>分組與堆疊長條圖（支援垂直／水平方向、圓角與數值標籤）。</summary>
public sealed class BarPlot : IPlottable
{
    private double _barWidth = 0.72;
    private float _cornerRadius;
    private LegendItem[]? _legendCache;

    public BarPlot(IReadOnlyList<BarItem> bars, double barWidth = 0.72)
    {
        ArgumentNullException.ThrowIfNull(bars);
        Bars = bars;
        BarWidth = barWidth;
    }

    public IReadOnlyList<BarItem> Bars { get; }
    public double BarWidth { get => _barWidth; set => _barWidth = double.IsFinite(value) && value > 1e-12 ? value : 0.72; }
    public BarOrientation Orientation { get; set; } = BarOrientation.Vertical;
    public bool Horizontal { get => Orientation == BarOrientation.Horizontal; set => Orientation = value ? BarOrientation.Horizontal : BarOrientation.Vertical; }
    public float CornerRadius { get => _cornerRadius; set => _cornerRadius = float.IsFinite(value) ? Math.Max(0f, value) : 0f; }
    public bool ShowValueLabels { get; set; }
    public Color FillColor { get; set; } = Color.FromHex("#1672C6");
    public Color BorderColor { get; set; } = Color.FromHex("#0F4F8C");
    public float BorderWidth { get; set; } = 1f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Bars.Count == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double half = BarWidth * 0.5;
        bool horiz = Orientation == BarOrientation.Horizontal;

        for (int i = 0; i < Bars.Count; i++)
        {
            BarItem? b = Bars[i];
            if (b is null || !double.IsFinite(b.Position) || !double.IsFinite(b.Value) || !double.IsFinite(b.ValueBase)) continue;
            if (horiz)
            {
                minY = Math.Min(minY, b.Position - half); maxY = Math.Max(maxY, b.Position + half);
                minX = Math.Min(minX, Math.Min(b.ValueBase, b.Value)); maxX = Math.Max(maxX, Math.Max(b.ValueBase, b.Value));
            }
            else
            {
                minX = Math.Min(minX, b.Position - half); maxX = Math.Max(maxX, b.Position + half);
                minY = Math.Min(minY, Math.Min(b.ValueBase, b.Value)); maxY = Math.Max(maxY, Math.Max(b.ValueBase, b.Value));
            }
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, FillColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Bars.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double half = BarWidth * 0.5;
        bool horiz = Orientation == BarOrientation.Horizontal;
        double bestDistPx = double.PositiveInfinity, bestCenterDist = double.PositiveInfinity;
        int best = -1;

        for (int i = 0; i < Bars.Count; i++)
        {
            BarItem? b = Bars[i];
            if (b is null || !double.IsFinite(b.Position) || !double.IsFinite(b.Value) || !double.IsFinite(b.ValueBase)) continue;
            float px0 = horiz ? coords.GetPixelX(Math.Min(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position - half);
            float px1 = horiz ? coords.GetPixelX(Math.Max(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position + half);
            float py0 = horiz ? coords.GetPixelY(b.Position + half) : coords.GetPixelY(Math.Max(b.ValueBase, b.Value));
            float py1 = horiz ? coords.GetPixelY(b.Position - half) : coords.GetPixelY(Math.Min(b.ValueBase, b.Value));

            float left = MathF.Min(px0, px1), right = MathF.Max(left + 1.5f, MathF.Max(px0, px1));
            float top = MathF.Min(py0, py1), bottom = MathF.Max(top + 1.5f, MathF.Max(py0, py1));
            double dx = qx < left ? left - qx : (qx > right ? qx - right : 0.0);
            double dy = qy < top ? top - qy : (qy > bottom ? qy - bottom : 0.0);
            double distPx = Math.Sqrt((dx * dx) + (dy * dy));
            float cx = (left + right) * 0.5f, cy = (top + bottom) * 0.5f;
            double centerDist = Math.Sqrt(((qx - cx) * (qx - cx)) + ((qy - cy) * (qy - cy)));

            if (distPx < bestDistPx - 1e-6 || (Math.Abs(distPx - bestDistPx) <= 1e-6 && centerDist < bestCenterDist))
            {
                bestDistPx = distPx; bestCenterDist = centerDist; best = i;
            }
        }

        if (best < 0) return false;
        BarItem hit = Bars[best];
        string lbl = hit.Label ?? (string.IsNullOrEmpty(Label) ? "Bar" : Label);
        string? tip = Math.Abs(hit.ValueBase) > 1e-12
            ? string.Create(CultureInfo.InvariantCulture, $"{lbl}: +{TickGenerator.FormatNumber(hit.Value - hit.ValueBase)} (Total={TickGenerator.FormatNumber(hit.Value)})")
            : null;
        nearest = new NearestDataPoint(lbl, hit.Position, hit.Value,
            coords.GetPixelX(horiz ? hit.Value : hit.Position), coords.GetPixelY(horiz ? hit.Position : hit.Value),
            bestDistPx, hit.FillColor ?? FillColor, best, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>直方圖分箱統計繪製器。</summary>
public sealed class HistogramPlot : IPlottable
{
    private readonly BarPlot _innerBars;
    private LegendItem[]? _legendCache;
    private string _label = "Histogram";

    public HistogramPlot(double[] binCenters, double[] counts, double binWidth, Color fillColor)
    {
        ArgumentNullException.ThrowIfNull(binCenters);
        ArgumentNullException.ThrowIfNull(counts);
        BinCenters = binCenters;
        Counts = counts;
        BinWidth = double.IsFinite(binWidth) && binWidth > 1e-12 ? binWidth : 1.0;
        var items = new BarItem[Math.Min(binCenters.Length, counts.Length)];
        for (int i = 0; i < items.Length; i++) items[i] = new BarItem(binCenters[i], counts[i]);
        _innerBars = new BarPlot(items, BinWidth * 0.92) { FillColor = fillColor, Label = _label };
    }

    internal BarPlot InnerBars => _innerBars;
    public double[] BinCenters { get; }
    public double[] Counts { get; }
    public double BinWidth { get; }
    public Color FillColor { get => _innerBars.FillColor; set => _innerBars.FillColor = value; }
    public float CornerRadius { get => _innerBars.CornerRadius; set => _innerBars.CornerRadius = value; }
    public bool ShowValueLabels { get => _innerBars.ShowValueLabels; set => _innerBars.ShowValueLabels = value; }
    public string Label { get => _label; set { _label = value ?? string.Empty; _innerBars.Label = _label; } }
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get => _innerBars.XAxisEdge; set => _innerBars.XAxisEdge = value; }
    public AxisEdge YAxisEdge { get => _innerBars.YAxisEdge; set => _innerBars.YAxisEdge = value; }

    public AxisLimits? GetDataLimits() => _innerBars.GetDataLimits();

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, _label, _innerBars.FillColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        if (!IsVisible) { nearest = default; return false; }
        _innerBars.Label = _label;
        return _innerBars.TryGetNearest(dataX, dataY, coords, out nearest);
    }
}
