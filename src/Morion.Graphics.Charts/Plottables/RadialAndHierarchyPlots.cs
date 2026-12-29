using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

public sealed record RadarSeries(string Label, double[] Values, Color Color, byte FillAlpha = 56, float LineWidth = 2f);

/// <summary>雷達圖 (Radar / Spider Chart)：支援多組多邊形疊加、同心網格與軸標籤。</summary>
public sealed class RadarPlot : IPlottable
{
    public RadarPlot(IReadOnlyList<string> axes, IReadOnlyList<RadarSeries> series, double maxValue = 0.0)
    {
        ArgumentNullException.ThrowIfNull(axes);
        ArgumentNullException.ThrowIfNull(series);
        AxesLabels = axes;
        Series = series;
        MaxValue = double.IsFinite(maxValue) && maxValue > 0.0 ? maxValue : ComputeAutoMax();
    }

    public IReadOnlyList<string> AxesLabels { get; }
    public IReadOnlyList<RadarSeries> Series { get; }
    public double MaxValue { get; set; }
    public int RingCount { get; set; } = 4;
    public bool ShowMarkers { get; set; } = true;
    public bool ShowAxisLabels { get; set; } = true;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits() => new(-1.2, 1.2, -1.2, 1.2);

    public IReadOnlyList<LegendItem> GetLegendItems()
    {
        if (Series.Count == 0) return [];
        var items = new LegendItem[Series.Count];
        for (int i = 0; i < Series.Count; i++)
            items[i] = new LegendItem(Series[i].Label, Series[i].Color, MarkerShape.FilledCircle, IsVisible, this, i);
        return items;
    }

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Series.Count == 0 || AxesLabels.Count == 0) return false;
        RadarSeries s = Series[0];
        double v = s.Values.Length > 0 ? s.Values[0] : 0.0;
        nearest = new NearestDataPoint(s.Label, 0.0, v, coords.DataRect.MidX, coords.DataRect.MidY, 0.0, s.Color, 0, null, XAxisEdge, YAxisEdge);
        return true;
    }

    private double ComputeAutoMax()
    {
        double max = 0.0;
        for (int i = 0; i < Series.Count; i++)
        {
            double[] vals = Series[i].Values;
            for (int k = 0; k < vals.Length; k++)
                if (double.IsFinite(vals[k]) && vals[k] > max) max = vals[k];
        }
        return max > 1e-9 ? max * 1.1 : 1.0;
    }
}

/// <summary>極座標圖 (Polar Plot)：以角度（弳度或度數）與半徑繪製週期性與方向性分佈。</summary>
public sealed class PolarPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public PolarPlot(double[] angles, double[] radii, bool anglesInDegrees = false)
    {
        ArgumentNullException.ThrowIfNull(angles);
        ArgumentNullException.ThrowIfNull(radii);
        Angles = angles;
        Radii = radii;
        AnglesInDegrees = anglesInDegrees;
    }

    public double[] Angles { get; }
    public double[] Radii { get; }
    public bool AnglesInDegrees { get; set; }
    public double MaxRadius { get; set; }
    public bool CloseLoop { get; set; }
    public bool FillArea { get; set; }
    public byte FillAlpha { get; set; } = 44;
    public Color Color { get; set; } = Color.FromHex("#38BDF8");
    public float LineWidth { get; set; } = 2f;
    public MarkerShape MarkerShape { get; set; } = MarkerShape.None;
    public float MarkerSize { get; set; } = 5f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public double EffectiveMaxRadius()
    {
        if (double.IsFinite(MaxRadius) && MaxRadius > 0.0) return MaxRadius;
        double max = 0.0;
        int n = Math.Min(Angles.Length, Radii.Length);
        for (int i = 0; i < n; i++)
            if (double.IsFinite(Radii[i]) && Math.Abs(Radii[i]) > max) max = Math.Abs(Radii[i]);
        return max > 1e-9 ? max : 1.0;
    }

    public AxisLimits? GetDataLimits() => new(-1.2, 1.2, -1.2, 1.2);

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        int n = Math.Min(Angles.Length, Radii.Length);
        if (!IsVisible || n == 0) return false;
        double maxR = EffectiveMaxRadius();
        double rad = AnglesInDegrees ? Angles[0] * (Math.PI / 180.0) : Angles[0];
        double r = Radii[0];
        if (!double.IsFinite(rad) || !double.IsFinite(r)) return false;
        float radius = MathF.Max(16f, MathF.Min(coords.DataRect.Width, coords.DataRect.Height) * 0.42f);
        float px = coords.DataRect.MidX + (float)((r / maxR) * Math.Cos(rad) * radius);
        float py = coords.DataRect.MidY - (float)((r / maxR) * Math.Sin(rad) * radius);
        nearest = new NearestDataPoint(string.IsNullOrEmpty(Label) ? "Polar" : Label, Angles[0], r, px, py, 0.0, Color, 0, null, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record FunnelStage(string Label, double Value, Color? Color = null);

/// <summary>漏斗圖 (Funnel Chart)：呈現轉換階段遞減比例與標籤。</summary>
public sealed class FunnelPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public FunnelPlot(IReadOnlyList<FunnelStage> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        Stages = stages;
    }

    public IReadOnlyList<FunnelStage> Stages { get; }
    public float StageGap { get; set; } = 4f;
    public bool ShowPercentages { get; set; } = true;
    public Color DefaultColor { get; set; } = Color.FromHex("#38BDF8");
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits() => new(-1.2, 1.2, -1.2, 1.2);

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, DefaultColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Stages.Count == 0) return false;
        double topVal = Math.Max(1e-12, Stages[0].Value);
        FunnelStage s = Stages[0];
        string tip = string.Create(CultureInfo.InvariantCulture, $"{s.Label}: {TickGenerator.FormatNumber(s.Value)} ({(s.Value / topVal) * 100.0:0.#}%)");
        nearest = new NearestDataPoint(s.Label, 0.0, s.Value, coords.DataRect.MidX, coords.DataRect.MidY, 0.0, s.Color ?? DefaultColor, 0, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

public sealed record TreemapItem(string Label, double Value, Color? Color = null);

/// <summary>矩陣樹圖 (Treemap Chart)：採用 Squarified 演算法將階層權重切分為低長寬比矩形。</summary>
public sealed class TreemapPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public TreemapPlot(IReadOnlyList<TreemapItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
    }

    public IReadOnlyList<TreemapItem> Items { get; }
    public float Padding { get; set; } = 2f;
    public float CornerRadius { get; set; } = 3f;
    public bool ShowLabels { get; set; } = true;
    public Color DefaultColor { get; set; } = Color.FromHex("#1672C6");
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits() => new(0.0, 1.0, 0.0, 1.0);

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, DefaultColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Items.Count == 0) return false;
        double[] vals = new double[Items.Count];
        for (int i = 0; i < Items.Count; i++) vals[i] = Items[i].Value;
        Statistics.TreemapLayoutRect[] rects = Statistics.ChartStatistics.ComputeSquarifiedTreemap(vals, coords.DataRect);
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        for (int i = 0; i < rects.Length; i++)
        {
            if (rects[i].Bounds.Contains(qx, qy))
            {
                TreemapItem item = Items[rects[i].SourceIndex];
                string tip = string.Create(CultureInfo.InvariantCulture, $"{item.Label}: {TickGenerator.FormatNumber(item.Value)}");
                nearest = new NearestDataPoint(item.Label, rects[i].SourceIndex, item.Value, rects[i].Bounds.MidX, rects[i].Bounds.MidY,
                    0.0, item.Color ?? DefaultColor, rects[i].SourceIndex, tip, XAxisEdge, YAxisEdge);
                return true;
            }
        }
        return false;
    }
}
