using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>迷你走勢線圖 (Sparkline)：適合嵌入 KPI 卡片與 Aero Glass 儀表板，可自動填色與標註高低／終點。</summary>
public sealed class SparklinePlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public SparklinePlot(double[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = values;
    }

    public double[] Values { get; }
    public Color LineColor { get; set; } = Color.FromHex("#38BDF8");
    public Color FillColor { get; set; } = new(56, 189, 248, 42);
    public Color MinMarkerColor { get; set; } = Color.FromHex("#F43F5E");
    public Color MaxMarkerColor { get; set; } = Color.FromHex("#22C55E");
    public Color LastMarkerColor { get; set; } = Color.FromHex("#FFFFFF");
    public float LineWidth { get; set; } = 1.8f;
    public bool SmoothCurve { get; set; } = true;
    public bool ShowAreaFill { get; set; } = true;
    public bool ShowExtremaMarkers { get; set; } = true;
    public bool ShowLastMarker { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Values.Length == 0) return null;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < Values.Length; i++)
        {
            double v = Values[i];
            if (!double.IsFinite(v)) continue;
            if (v < minY) minY = v;
            if (v > maxY) maxY = v;
        }
        return double.IsFinite(minY) ? new AxisLimits(0.0, Math.Max(1.0, Values.Length - 1), minY, maxY) : null;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, LineColor, MarkerShape.None, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Values.Length == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        int idx = Math.Clamp((int)Math.Round(dataX), 0, Values.Length - 1);
        double vy = Values[idx];
        if (!double.IsFinite(vy)) return false;
        float px = coords.GetPixelX(idx), py = coords.GetPixelY(vy);
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        double dist = Math.Sqrt(((px - qx) * (px - qx)) + ((py - qy) * (py - qy)));
        nearest = new NearestDataPoint(string.IsNullOrEmpty(Label) ? "Sparkline" : Label, idx, vy, px, py, dist, LineColor, idx, null, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>單筆或多筆水平／垂直進度條圖（支援圓角、軌道背景與百分比標籤）。</summary>
public sealed class ProgressBarPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public ProgressBarPlot(double value, double max = 100.0, double min = 0.0)
        : this([new ProgressItem(string.Empty, value, null)], max, min)
    {
    }

    public ProgressBarPlot(IReadOnlyList<ProgressItem> items, double max = 100.0, double min = 0.0)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
        Min = double.IsFinite(min) ? min : 0.0;
        Max = double.IsFinite(max) && max > Min ? max : Min + 100.0;
    }

    public IReadOnlyList<ProgressItem> Items { get; }
    public double Min { get; set; }
    public double Max { get; set; }
    public BarOrientation Orientation { get; set; } = BarOrientation.Horizontal;
    public Color FillColor { get; set; } = Color.FromHex("#38BDF8");
    public Color TrackColor { get; set; } = new(148, 163, 184, 52);
    public Color TextColor { get; set; } = Color.FromHex("#E2E8F0");
    public float CornerRadius { get; set; } = 6f;
    public float BarThicknessFraction { get; set; } = 0.56f;
    public bool ShowLabels { get; set; } = true;
    public bool ShowPercentages { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
        => new(0.0, 1.0, 0.0, Math.Max(1.0, Items.Count));

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, FillColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Items.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        int idx = Orientation == BarOrientation.Horizontal
            ? Math.Clamp((int)Math.Floor(dataY), 0, Items.Count - 1)
            : Math.Clamp((int)Math.Floor(dataX), 0, Items.Count - 1);
        ProgressItem item = Items[idx];
        double span = Math.Max(1e-9, Max - Min);
        double frac = double.IsFinite(item.Value) ? Math.Clamp((item.Value - Min) / span, 0.0, 1.0) : 0.0;
        string lbl = string.IsNullOrEmpty(item.Label) ? (string.IsNullOrEmpty(Label) ? "Progress" : Label) : item.Label;
        string tip = string.Create(CultureInfo.InvariantCulture, $"{lbl}: {frac * 100.0:0.0}% ({TickGenerator.FormatNumber(item.Value)}/{TickGenerator.FormatNumber(Max)})");
        nearest = new NearestDataPoint(lbl, idx, item.Value, coords.DataRect.MidX, coords.DataRect.MidY, 0.0, item.Color ?? FillColor, idx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record ProgressItem(string Label, double Value, Color? Color = null);

/// <summary>儀表板徑向圓弧量表圖 (Radial Gauge)：支援自訂起止角度、區間色帶、目標刻度與中心數值文字。</summary>
public sealed class RadialGaugePlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public RadialGaugePlot(double value, double min = 0.0, double max = 100.0)
    {
        Value = value;
        Min = double.IsFinite(min) ? min : 0.0;
        Max = double.IsFinite(max) && max > Min ? max : Min + 100.0;
    }

    public double Value { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public float StartAngleDegrees { get; set; } = 135f;
    public float SweepAngleDegrees { get; set; } = 270f;
    public float ThicknessFraction { get; set; } = 0.16f;
    public Color FillColor { get; set; } = Color.FromHex("#38BDF8");
    public Color TrackColor { get; set; } = new(148, 163, 184, 56);
    public Color? TextColor { get; set; }
    public string? ValueFormat { get; set; } = "0.#";
    public string? UnitText { get; set; }
    public string? CenterSubtitle { get; set; }
    public double? TargetValue { get; set; }
    public Color TargetColor { get; set; } = Color.FromHex("#FBBF24");
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits() => new(-1.2, 1.2, -1.2, 1.2);

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, FillColor, MarkerShape.FilledCircle, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || !double.IsFinite(Value)) return false;
        string lbl = string.IsNullOrEmpty(Label) ? "Gauge" : Label;
        string tip = string.Create(CultureInfo.InvariantCulture, $"{lbl}: {Value.ToString(ValueFormat ?? "0.#", CultureInfo.InvariantCulture)}{UnitText}");
        nearest = new NearestDataPoint(lbl, 0.0, Value, coords.DataRect.MidX, coords.DataRect.MidY, 0.0, FillColor, 0, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>Stephen Few 子彈圖 (Bullet Chart)：緊湊呈現績效區間背景、實際長條與目標刻度線。</summary>
public sealed class BulletPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public BulletPlot(IReadOnlyList<BulletItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
    }

    public IReadOnlyList<BulletItem> Items { get; }
    public BarOrientation Orientation { get; set; } = BarOrientation.Horizontal;
    public Color ActualColor { get; set; } = Color.FromHex("#38BDF8");
    public Color TargetColor { get; set; } = Color.FromHex("#F8FAFC");
    public Color PoorRangeColor { get; set; } = new(148, 163, 184, 52);
    public Color SatisfactoryRangeColor { get; set; } = new(148, 163, 184, 86);
    public Color GoodRangeColor { get; set; } = new(148, 163, 184, 122);
    public bool ShowLabels { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Items.Count == 0) return null;
        double maxV = 0.0;
        for (int i = 0; i < Items.Count; i++)
        {
            BulletItem b = Items[i];
            if (double.IsFinite(b.MaxValue)) maxV = Math.Max(maxV, b.MaxValue);
            if (double.IsFinite(b.Actual)) maxV = Math.Max(maxV, b.Actual);
            if (double.IsFinite(b.Target)) maxV = Math.Max(maxV, b.Target);
        }
        maxV = Math.Max(1.0, maxV);
        return Orientation == BarOrientation.Horizontal
            ? new AxisLimits(0.0, maxV, -0.5, Items.Count - 0.5)
            : new AxisLimits(-0.5, Items.Count - 0.5, 0.0, maxV);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, ActualColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Items.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        int idx = Math.Clamp((int)Math.Round(Orientation == BarOrientation.Horizontal ? dataY : dataX), 0, Items.Count - 1);
        BulletItem b = Items[idx];
        string tip = string.Create(CultureInfo.InvariantCulture, $"{b.Label}: Actual={TickGenerator.FormatNumber(b.Actual)} Target={TickGenerator.FormatNumber(b.Target)}");
        nearest = new NearestDataPoint(b.Label, idx, b.Actual,
            coords.GetPixelX(Orientation == BarOrientation.Horizontal ? b.Actual : idx),
            coords.GetPixelY(Orientation == BarOrientation.Horizontal ? idx : b.Actual),
            0.0, b.ActualColor ?? ActualColor, idx, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record BulletItem(
    string Label,
    double Actual,
    double Target,
    double PoorEnd,
    double SatisfactoryEnd,
    double MaxValue,
    Color? ActualColor = null);
