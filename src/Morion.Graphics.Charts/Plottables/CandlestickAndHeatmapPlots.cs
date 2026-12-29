using System.Globalization;
using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>金融 K 線 (Candlestick) 與美國線 (OHLC) 雙模式高頻繪圖物件。</summary>
public sealed class CandlestickPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public CandlestickPlot(IReadOnlyList<OhlcBar> bars, bool isOhlcMode = false)
    {
        ArgumentNullException.ThrowIfNull(bars);
        Bars = bars;
        IsOhlcMode = isOhlcMode;
    }

    public IReadOnlyList<OhlcBar> Bars { get; }
    public bool IsOhlcMode { get; set; }
    public Color BullishColor { get; set; } = Color.FromHex("#16A34A");
    public Color BearishColor { get; set; } = Color.FromHex("#DC2626");
    public string Label { get; set; } = "OHLC";
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits()
    {
        if (Bars.Count == 0) return null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < Bars.Count; i++)
        {
            OhlcBar b = Bars[i];
            if (!IsFiniteBar(in b)) continue;
            minX = Math.Min(minX, b.Position - b.Span);
            maxX = Math.Max(maxX, b.Position + b.Span);
            minY = Math.Min(minY, Math.Min(b.Low, Math.Min(b.Open, b.Close)));
            maxY = Math.Max(maxY, Math.Max(b.High, Math.Max(b.Open, b.Close)));
        }
        return double.IsFinite(minX) && double.IsFinite(minY) ? new AxisLimits(minX, maxX, minY, maxY) : null;
    }

    internal static bool IsFiniteBar(in OhlcBar b)
        => double.IsFinite(b.Position) && double.IsFinite(b.Open) && double.IsFinite(b.High) &&
           double.IsFinite(b.Low) && double.IsFinite(b.Close) && double.IsFinite(b.Span) && b.Span > 0.0;

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, BullishColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Bars.Count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double bestDistSq = double.PositiveInfinity;
        int best = -1;
        for (int i = 0; i < Bars.Count; i++)
        {
            OhlcBar bar = Bars[i];
            if (!IsFiniteBar(in bar)) continue;
            float cx = coords.GetPixelX(bar.Position);
            float yH = coords.GetPixelY(bar.High), yL = coords.GetPixelY(bar.Low);
            float clampedY = Math.Clamp(qy, MathF.Min(yH, yL), MathF.Max(yH, yL));
            double d2 = ((cx - qx) * (cx - qx)) + ((clampedY - qy) * (clampedY - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; best = i; }
        }
        if (best < 0) return false;
        OhlcBar b = Bars[best];
        string tip = string.Create(CultureInfo.InvariantCulture,
            $"{Label} O={TickGenerator.FormatNumber(b.Open)} H={TickGenerator.FormatNumber(b.High)} L={TickGenerator.FormatNumber(b.Low)} C={TickGenerator.FormatNumber(b.Close)}");
        nearest = new NearestDataPoint($"{Label} C", b.Position, b.Close, coords.GetPixelX(b.Position), coords.GetPixelY(b.Close),
            Math.Sqrt(bestDistSq), b.IsBullish ? BullishColor : BearishColor, best, tip, XAxisEdge, YAxisEdge);
        return true;
    }
}

/// <summary>科學二維熱圖（內部統一使用平坦一維 <c>double[]</c> Row-major 儲存，100% WASM-AOT 友善，支援 8 種色帶與 Colorbar）。</summary>
public sealed class HeatmapPlot : IPlottable
{
    private double? _xMax;
    private double? _yMax;

    /// <summary>以平坦一維 Row-major 陣列建立熱圖（建議路徑，零多維陣列開銷）。</summary>
    public HeatmapPlot(double[] flatIntensities, int rows, int cols, ColormapKind colormap = ColormapKind.Viridis)
    {
        ArgumentNullException.ThrowIfNull(flatIntensities);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(cols);
        if (flatIntensities.Length < checked(rows * cols))
            throw new ArgumentException("Flat intensity buffer is smaller than rows * cols.", nameof(flatIntensities));
        FlatValues = flatIntensities;
        Rows = rows;
        Cols = cols;
        Colormap = colormap;
        ComputeAutoRange(out double min, out double max);
        MinValue = min;
        MaxValue = max;
    }

    /// <summary>以二維矩陣建立熱圖（建構時自動平坦化為一維陣列）。</summary>
    public HeatmapPlot(double[,] intensities, ColormapKind colormap = ColormapKind.Viridis)
    {
        ArgumentNullException.ThrowIfNull(intensities);
        Rows = intensities.GetLength(0);
        Cols = intensities.GetLength(1);
        double[] flat = Rows * Cols == 0 ? [] : GC.AllocateUninitializedArray<double>(Rows * Cols);
        for (int r = 0; r < Rows; r++)
        {
            int off = r * Cols;
            for (int c = 0; c < Cols; c++) flat[off + c] = intensities[r, c];
        }
        FlatValues = flat;
        Colormap = colormap;
        ComputeAutoRange(out double min, out double max);
        MinValue = min;
        MaxValue = max;
    }

    public double[] FlatValues { get; }
    public int Rows { get; }
    public int Cols { get; }
    public ColormapKind Colormap { get; set; }
    public bool Smooth { get; set; } = true;
    public bool ShowColorbar { get; set; } = true;
    public string? ColorbarLabel { get; set; }
    public double MinValue { get; set; }
    public double MaxValue { get; set; }
    public double XMin { get; set; }
    public double XMax { get => _xMax ?? Cols; set => _xMax = value; }
    public double YMin { get; set; }
    public double YMax { get => _yMax ?? Rows; set => _yMax = value; }
    public string Label { get; set; } = "Heatmap";
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public double GetValue(int row, int col) => FlatValues[(row * Cols) + col];

    public AxisLimits? GetDataLimits()
    {
        if (Rows <= 0 || Cols <= 0 || !double.IsFinite(XMin) || !double.IsFinite(XMax) || !double.IsFinite(YMin) || !double.IsFinite(YMax))
            return null;
        double xLo = Math.Min(XMin, XMax), xHi = Math.Max(XMin, XMax);
        double yLo = Math.Min(YMin, YMax), yHi = Math.Max(YMin, YMax);
        return new AxisLimits(xLo, xHi - xLo < 1e-12 ? xLo + 1.0 : xHi, yLo, yHi - yLo < 1e-12 ? yLo + 1.0 : yHi);
    }

    public IReadOnlyList<LegendItem> GetLegendItems() => [];

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || Rows == 0 || Cols == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        double xLo = Math.Min(XMin, XMax), xHi = Math.Max(XMin, XMax);
        double yLo = Math.Min(YMin, YMax), yHi = Math.Max(YMin, YMax);
        if (dataX < xLo || dataX > xHi || dataY < yLo || dataY > yHi) return false;

        int c = Math.Clamp((int)Math.Floor(((dataX - xLo) / Math.Max(1e-9, xHi - xLo)) * Cols), 0, Cols - 1);
        int r = Math.Clamp((int)Math.Floor(((dataY - yLo) / Math.Max(1e-9, yHi - yLo)) * Rows), 0, Rows - 1);
        double v = FlatValues[(r * Cols) + c];
        if (!double.IsFinite(v)) return false;

        Color col = Styling.ChartPalettes.SampleColormap(Colormap, (v - MinValue) / Math.Max(1e-9, MaxValue - MinValue));
        string tip = string.Create(CultureInfo.InvariantCulture, $"{Label} [{c},{r}]: {TickGenerator.FormatNumber(v)}");
        nearest = new NearestDataPoint(Label, dataX, v, coords.GetPixelX(dataX), coords.GetPixelY(dataY), 0.0, col, (r * Cols) + c, tip, XAxisEdge, YAxisEdge);
        return true;
    }

    private void ComputeAutoRange(out double min, out double max)
    {
        min = double.PositiveInfinity; max = double.NegativeInfinity;
        int total = Rows * Cols;
        for (int i = 0; i < total; i++)
        {
            double v = FlatValues[i];
            if (!double.IsFinite(v)) continue;
            if (v < min) min = v;
            if (v > max) max = v;
        }
        if (!double.IsFinite(min)) { min = 0.0; max = 1.0; }
        else if (Math.Abs(max - min) < 1e-12) { max = min + 1.0; }
    }
}
