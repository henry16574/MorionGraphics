using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

public sealed record PieSlice(string Label, double Value, Color Color, float ExplodeFraction = 0f, bool IsVisible = true);

/// <summary>升級版圓餅圖與甜甜圈圖 (Pie / Donut)：支援背景軌道環、中心主副標題、百分比標籤、炸裂偏移與起始角度。</summary>
public sealed class PiePlot : IPlottable
{
    private readonly Dictionary<int, bool> _sliceVisibilityOverrides = [];
    private double[]? _liveValues;
    private float _innerFraction;
    private float _explodeFraction;
    private float _startAngleDegrees = -90f;
    private ulong _legendCacheHash;
    private LegendItem[]? _legendCache;
    private ulong _pctCacheHash;
    private string[]? _pctLabelCache;

    public PiePlot(IReadOnlyList<PieSlice> slices, float innerFraction = 0f)
    {
        ArgumentNullException.ThrowIfNull(slices);
        Slices = slices;
        InnerFraction = innerFraction;
    }

    public IReadOnlyList<PieSlice> Slices { get; private set; }
    public float InnerFraction { get => _innerFraction; set => _innerFraction = float.IsFinite(value) ? Math.Clamp(value, 0f, 0.92f) : 0f; }
    public float DonutFraction { get => _innerFraction; set => InnerFraction = value; }
    public Color? TrackColor { get; set; }
    public string? CenterTitle { get; set; }
    public string? CenterSubtitle { get; set; }
    public bool ShowPercentLabels { get; set; } = true;
    public bool ShowPercentages { get => ShowPercentLabels; set => ShowPercentLabels = value; }
    public float ExplodeFraction { get => _explodeFraction; set => _explodeFraction = SafeExplode(value); }
    public float StartAngleDegrees { get => _startAngleDegrees; set => _startAngleDegrees = float.IsFinite(value) ? value : -90f; }
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public void UpdateSlices(IReadOnlyList<PieSlice> slices)
    {
        ArgumentNullException.ThrowIfNull(slices);
        Slices = slices;
        _legendCache = null;
        _pctLabelCache = null;
        if (_liveValues is null || _liveValues.Length != slices.Count) _liveValues = new double[slices.Count];
        for (int i = 0; i < slices.Count; i++) _liveValues[i] = slices[i].Value;
    }

    public void UpdateSliceValues(ReadOnlySpan<double> values)
    {
        if (Slices.Count == 0) return;
        if (_liveValues is null || _liveValues.Length != Slices.Count)
        {
            _liveValues = new double[Slices.Count];
            for (int i = 0; i < Slices.Count; i++) _liveValues[i] = Slices[i].Value;
        }
        int n = Math.Min(Slices.Count, values.Length);
        for (int i = 0; i < n; i++) _liveValues[i] = values[i];
    }

    public double GetSliceValue(int index)
        => (uint)index < (uint)Slices.Count ? GetEffectiveValue(index) : 0.0;

    public bool IsSliceVisible(int index)
        => (uint)index < (uint)Slices.Count && (_sliceVisibilityOverrides.TryGetValue(index, out bool vis) ? vis : Slices[index].IsVisible);

    public void SetSliceVisible(int index, bool visible)
    {
        if ((uint)index < (uint)Slices.Count) _sliceVisibilityOverrides[index] = visible;
    }

    public bool ToggleSliceVisibility(int index)
    {
        if ((uint)index >= (uint)Slices.Count) return false;
        bool next = !IsSliceVisible(index);
        _sliceVisibilityOverrides[index] = next;
        return next;
    }

    public AxisLimits? GetDataLimits() => new(-1.2, 1.2, -1.2, 1.2);

    internal static float SafeExplode(float explodeFraction)
        => float.IsFinite(explodeFraction) ? Math.Clamp(explodeFraction, 0f, 0.5f) : 0f;

    internal float EffectiveExplode(int index)
        => MathF.Max(_explodeFraction, SafeExplode(Slices[index].ExplodeFraction));

    internal double ComputeVisibleTotal()
    {
        double total = 0.0;
        for (int i = 0; i < Slices.Count; i++)
        {
            double val = GetEffectiveValue(i);
            if (IsSliceVisible(i) && double.IsFinite(val) && val > 0.0) total += val;
        }
        return double.IsFinite(total) ? total : 0.0;
    }

    internal string GetSlicePercentageLabel(int sliceIndex, double total)
    {
        int count = Slices.Count;
        if ((uint)sliceIndex >= (uint)count || total <= 1e-12) return string.Empty;

        ulong h = 14695981039346656037ul;
        for (int i = 0; i < count; i++)
        {
            double val = GetEffectiveValue(i);
            long tenths = IsSliceVisible(i) && double.IsFinite(val) && val > 0.0 ? (long)Math.Round((val / total) * 1000.0) : -1L;
            h = (h ^ unchecked((ulong)tenths)) * 1099511628211ul;
        }

        if (_pctLabelCache is null || _pctLabelCache.Length != count || _pctCacheHash != h)
        {
            _pctLabelCache ??= new string[count];
            if (_pctLabelCache.Length != count) _pctLabelCache = new string[count];
            for (int i = 0; i < count; i++)
            {
                double val = GetEffectiveValue(i);
                _pctLabelCache[i] = IsSliceVisible(i) && double.IsFinite(val) && val > 0.0
                    ? string.Create(CultureInfo.InvariantCulture, $"{(val / total) * 100.0:0.#}%")
                    : string.Empty;
            }
            _pctCacheHash = h;
        }
        return _pctLabelCache[sliceIndex];
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
    {
        double total = ComputeVisibleTotal();
        ulong hash = 14695981039346656037ul;
        hash = (hash ^ (IsVisible ? 1ul : 0ul)) * 1099511628211ul;
        hash = (hash ^ (ShowPercentLabels ? 2ul : 0ul)) * 1099511628211ul;
        for (int i = 0; i < Slices.Count; i++)
        {
            PieSlice s = Slices[i];
            double val = GetEffectiveValue(i);
            bool vis = IsVisible && IsSliceVisible(i);
            long tenths = double.IsFinite(val) && val > 0.0 && total > 0.0 ? (long)Math.Round((val / total) * 1000.0) : -1L;
            hash = (hash ^ (unchecked((ulong)tenths) ^ (vis ? 0x9E3779B97F4A7C15ul : 0ul))) * 1099511628211ul;
            hash = (hash ^ (uint)(s.Color.R | (s.Color.G << 8) | (s.Color.B << 16) | (s.Color.A << 24))) * 1099511628211ul;
            string lbl = s.Label ?? string.Empty;
            hash = (hash ^ (ulong)lbl.Length) * 1099511628211ul;
            for (int c = 0; c < lbl.Length; c++) hash = (hash ^ lbl[c]) * 1099511628211ul;
        }

        if (_legendCache is not null && _legendCache.Length == Slices.Count && _legendCacheHash == hash)
            return _legendCache;

        var items = new LegendItem[Slices.Count];
        for (int i = 0; i < Slices.Count; i++)
        {
            PieSlice s = Slices[i];
            double val = GetEffectiveValue(i);
            bool sliceVisible = IsVisible && IsSliceVisible(i);
            string pct = sliceVisible && total > 0.0 && double.IsFinite(val) && val > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" ({(val / total) * 100.0:0.0}%)")
                : string.Empty;
            items[i] = new LegendItem(ShowPercentLabels ? s.Label + pct : s.Label, s.Color, MarkerShape.FilledCircle, sliceVisible, this, i);
        }
        _legendCache = items;
        _legendCacheHash = hash;
        return items;
    }

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Slices.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        double total = ComputeVisibleTotal();
        if (total <= 1e-12) return false;

        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;
        RectF dr = coords.DataRect;
        float cx = dr.MidX, cy = dr.MidY;
        float outerR = MathF.Max(16f, MathF.Min(dr.Width, dr.Height) * 0.39f);
        float innerR = outerR * _innerFraction;
        float midR = (outerR + innerR) * 0.5f;
        const float TwoPi = MathF.PI * 2f;

        float angle = _startAngleDegrees * (MathF.PI / 180f);
        for (int i = 0; i < Slices.Count; i++)
        {
            PieSlice s = Slices[i];
            double val = GetEffectiveValue(i);
            if (!IsSliceVisible(i) || !double.IsFinite(val) || val <= 0.0) continue;
            float sweep = (float)((val / total) * Math.PI * 2.0);
            float mid = angle + (sweep * 0.5f);
            float explode = EffectiveExplode(i);
            float ex = cx + (MathF.Cos(mid) * outerR * explode);
            float ey = cy + (MathF.Sin(mid) * outerR * explode);
            float dx = qx - ex, dy = qy - ey;
            float r = MathF.Sqrt((dx * dx) + (dy * dy));
            if (r >= innerR && r <= outerR)
            {
                float rel = (MathF.Atan2(dy, dx) - angle) % TwoPi;
                if (rel < 0f) rel += TwoPi;
                if (rel <= sweep)
                {
                    string tip = string.Create(CultureInfo.InvariantCulture, $"{s.Label}: {TickGenerator.FormatNumber(val)} ({(val / total) * 100.0:0.0}%)");
                    nearest = new NearestDataPoint(s.Label, i, val, ex + (MathF.Cos(mid) * midR), ey + (MathF.Sin(mid) * midR), 0.0, s.Color, i, tip);
                    return true;
                }
            }
            angle += sweep;
        }
        return false;
    }

    private double GetEffectiveValue(int index)
        => _liveValues is not null && (uint)index < (uint)_liveValues.Length ? _liveValues[index] : Slices[index].Value;
}
