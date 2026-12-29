using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>固定容量即時環形串流資料圖（零配置寫入、支援捲動與覆寫模式）。</summary>
public sealed class DataStreamerPlot : IPlottable
{
    private readonly double[] _buffer;
    private int _nextIndex;
    private int _count;
    private long _dataVersion;
    private double _samplePeriod = 1.0;
    private LegendItem[]? _legendCache;

    public DataStreamerPlot(int capacity = 512, double samplePeriod = 1.0)
    {
        Capacity = Math.Max(8, capacity);
        _buffer = new double[Capacity];
        SamplePeriod = samplePeriod;
    }

    public int Capacity { get; }
    public int Count => _count;
    public double SamplePeriod { get => _samplePeriod; set => _samplePeriod = double.IsFinite(value) && value > 0.0 ? value : 1.0; }
    public bool ScrollLeft { get; set; } = true;
    public Color Color { get; set; } = Color.FromHex("#0FA568");
    public float LineWidth { get; set; } = 1.8f;
    public bool SmoothCurve { get; set; } = true;
    public string Label { get; set; } = "Stream";
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    internal Action? ChangedCallback { get; set; }
    internal int WriteCursor => _nextIndex;
    internal long DataVersion => _dataVersion;

    public void Add(double value)
    {
        _buffer[_nextIndex] = value;
        _nextIndex = (_nextIndex + 1) % Capacity;
        if (_count < Capacity) _count++;
        unchecked { _dataVersion++; }
        ChangedCallback?.Invoke();
    }

    public void AddRange(ReadOnlySpan<double> values)
    {
        if (values.IsEmpty) return;
        for (int i = 0; i < values.Length; i++)
        {
            _buffer[_nextIndex] = values[i];
            _nextIndex = (_nextIndex + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
        unchecked { _dataVersion++; }
        ChangedCallback?.Invoke();
    }

    public void Clear()
    {
        _nextIndex = 0;
        _count = 0;
        unchecked { _dataVersion++; }
        ChangedCallback?.Invoke();
    }

    public AxisLimits? GetDataLimits()
    {
        if (_count == 0) return null;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < _count; i++)
        {
            double v = _buffer[i];
            if (!double.IsFinite(v)) continue;
            if (v < minY) minY = v;
            if (v > maxY) maxY = v;
        }
        return double.IsFinite(minY)
            ? new AxisLimits(0.0, Math.Max(SamplePeriod, (Capacity - 1) * SamplePeriod), minY, maxY)
            : null;
    }

    internal int CopyOrderedSamples(Span<double> destination)
    {
        int n = Math.Min(_count, destination.Length);
        if (n <= 0) return 0;
        int startRing = _count < Capacity ? 0 : _nextIndex;
        for (int i = 0; i < n; i++)
            destination[i] = _buffer[ScrollLeft ? (startRing + i) % Capacity : i];
        return n;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape.None, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        if (!IsVisible || _count == 0 || !double.IsFinite(dataX) || !double.IsFinite(dataY)) return false;
        int lastIdx = _count - 1;
        int centerIdx = SignalPlot.SafeRoundIndex(dataX / SamplePeriod, 0, lastIdx);
        if (centerIdx < 0) return false;
        float qx = coords.GetPixelX(dataX), qy = coords.GetPixelY(dataY);
        if (!float.IsFinite(qx) || !float.IsFinite(qy)) return false;

        double dLeft = coords.GetDataX(qx - 2f), dRight = coords.GetDataX(qx + 2f);
        int w0 = Math.Min(Math.Max(0, centerIdx - 1), SignalPlot.SafeFloorIndex(Math.Min(dLeft, dRight) / SamplePeriod, 0, lastIdx));
        int w1 = Math.Max(Math.Min(lastIdx, centerIdx + 1), SignalPlot.SafeCeilingIndex(Math.Max(dLeft, dRight) / SamplePeriod, 0, lastIdx));
        if (w1 - w0 > 4096) { w0 = Math.Max(0, centerIdx - 2048); w1 = Math.Min(lastIdx, centerIdx + 2048); }

        int startRing = _count < Capacity ? 0 : _nextIndex;
        double bestDistSq = double.PositiveInfinity, bestVy = 0.0;
        int bestIdx = -1;
        float bestPx = 0f, bestPy = 0f;
        for (int k = w0; k <= w1; k++)
        {
            double vy = _buffer[ScrollLeft ? (startRing + k) % Capacity : k];
            if (!double.IsFinite(vy)) continue;
            float px = coords.GetPixelX(k * SamplePeriod), py = coords.GetPixelY(vy);
            if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
            double d2 = ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
            if (d2 < bestDistSq) { bestDistSq = d2; bestIdx = k; bestVy = vy; bestPx = px; bestPy = py; }
        }

        if (bestIdx < 0) return false;
        nearest = new NearestDataPoint(
            string.IsNullOrEmpty(Label) ? "Stream" : Label,
            bestIdx * SamplePeriod, bestVy, bestPx, bestPy,
            Math.Sqrt(bestDistSq), Color, PointIndex: bestIdx, XAxisEdge: XAxisEdge, YAxisEdge: YAxisEdge);
        return true;
    }
}
