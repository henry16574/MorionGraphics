using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

/// <summary>水平或垂直參考線（支援拖曳互動）。</summary>
public sealed class AxisLinePlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public AxisLinePlot(double position, bool isHorizontal)
    {
        Position = position;
        IsHorizontal = isHorizontal;
    }

    public double Position { get; set; }
    public bool IsHorizontal { get; }
    public Color Color { get; set; } = Color.FromHex("#D97706");
    public float LineWidth { get; set; } = 1.6f;
    public LinePattern LinePattern { get; set; } = LinePattern.Dashed;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public bool IsDraggable { get; set; }
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public event Action<double>? PositionChanged;

    public AxisLimits? GetDataLimits() => null;

    public bool HitTestPixel(CoordinateSystem coords, RectF dataRect, float pixelX, float pixelY, float tolerancePx = 6f)
    {
        if (!IsVisible || !dataRect.Contains(pixelX, pixelY)) return false;
        if (IsHorizontal)
        {
            float py = coords.GetPixelY(Position);
            return py >= dataRect.Y - tolerancePx && py <= dataRect.Bottom + tolerancePx && MathF.Abs(pixelY - py) <= tolerancePx;
        }
        float px = coords.GetPixelX(Position);
        return px >= dataRect.X - tolerancePx && px <= dataRect.Right + tolerancePx && MathF.Abs(pixelX - px) <= tolerancePx;
    }

    public void SetPositionFromInteraction(double newPosition)
    {
        if (!double.IsFinite(newPosition)) return;
        Position = newPosition;
        PositionChanged?.Invoke(newPosition);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, Color, MarkerShape.None, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        return false;
    }
}

/// <summary>水平或垂直半透明區間帶（支援拖曳整段平移與雙邊調整）。</summary>
public sealed class AxisSpanPlot : IPlottable
{
    private LegendItem[]? _legendCache;

    public AxisSpanPlot(double start, double end, bool isHorizontal)
    {
        Start = Math.Min(start, end);
        End = Math.Max(start, end);
        IsHorizontal = isHorizontal;
    }

    public double Start { get; set; }
    public double End { get; set; }
    public bool IsHorizontal { get; }
    public Color FillColor { get; set; } = new(245, 158, 11, 38);
    public Color? BorderColor { get; set; }
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public bool IsDraggable { get; set; }
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public event Action<double, double>? RangeChanged;

    public AxisLimits? GetDataLimits() => null;

    public bool HitTestPixel(CoordinateSystem coords, RectF dataRect, float pixelX, float pixelY, out int edgeMode, float edgeTolerancePx = 6f)
    {
        edgeMode = 0; // 0=body, -1=start edge, +1=end edge
        if (!IsVisible || !dataRect.Contains(pixelX, pixelY) || !double.IsFinite(Start) || !double.IsFinite(End)) return false;

        if (IsHorizontal)
        {
            float pStart = coords.GetPixelY(Start);
            float pEnd = coords.GetPixelY(End);
            float lo = MathF.Min(pStart, pEnd), hi = MathF.Max(pStart, pEnd);
            if (MathF.Abs(pixelY - pStart) <= edgeTolerancePx) { edgeMode = -1; return true; }
            if (MathF.Abs(pixelY - pEnd) <= edgeTolerancePx) { edgeMode = 1; return true; }
            return pixelY >= lo && pixelY <= hi;
        }
        else
        {
            float pStart = coords.GetPixelX(Start);
            float pEnd = coords.GetPixelX(End);
            float lo = MathF.Min(pStart, pEnd), hi = MathF.Max(pStart, pEnd);
            if (MathF.Abs(pixelX - pStart) <= edgeTolerancePx) { edgeMode = -1; return true; }
            if (MathF.Abs(pixelX - pEnd) <= edgeTolerancePx) { edgeMode = 1; return true; }
            return pixelX >= lo && pixelX <= hi;
        }
    }

    public void SetRangeFromInteraction(double start, double end)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end)) return;
        Start = Math.Min(start, end);
        End = Math.Max(start, end);
        RangeChanged?.Invoke(Start, End);
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
        => LegendItemCacheHelper.GetOrUpdateSingle(ref _legendCache, Label, FillColor, MarkerShape.FilledSquare, IsVisible, this);

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        return false;
    }
}

/// <summary>互動式十字準線。</summary>
public sealed class CrosshairPlot : IPlottable
{
    public double X { get; set; }
    public double Y { get; set; }
    public Color Color { get; set; } = Color.FromHex("#0284C7");
    public float LineWidth { get; set; } = 1.2f;
    public LinePattern LinePattern { get; set; } = LinePattern.Dashed;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public AxisLimits? GetDataLimits() => null;
    public IReadOnlyList<LegendItem> GetLegendItems() => [];

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        return false;
    }
}

/// <summary>文字註解圖元（支援資料座標與像素偏移雙模式及拖曳）。</summary>
public sealed class AnnotationPlot : IPlottable
{
    public AnnotationPlot(string text, double x = 0.0, double y = 0.0, bool inDataCoordinates = false)
    {
        Text = text;
        X = x;
        Y = y;
        InDataCoordinates = inDataCoordinates;
    }

    public string Text { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public bool InDataCoordinates { get; set; }
    public Color TextColor { get; set; } = Color.FromHex("#0F172A");
    public Color BackgroundColor { get; set; } = new(248, 250, 252, 232);
    public Color BorderColor { get; set; } = new(148, 163, 184, 220);
    public float FontSize { get; set; } = 11.5f;
    public string Label { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
    public bool IsDraggable { get; set; }
    public AxisEdge XAxisEdge { get; set; } = AxisEdge.Bottom;
    public AxisEdge YAxisEdge { get; set; } = AxisEdge.Left;

    public event Action<double, double>? PositionChanged;

    public AxisLimits? GetDataLimits() => null;

    public RectF ComputePixelRect(CoordinateSystem coords, RectF dataRect)
    {
        if (string.IsNullOrEmpty(Text) || !double.IsFinite(X) || !double.IsFinite(Y) ||
            !float.IsFinite(dataRect.X) || !float.IsFinite(dataRect.Y) ||
            !float.IsFinite(dataRect.Width) || !float.IsFinite(dataRect.Height))
            return RectF.Empty;

        float px = InDataCoordinates ? coords.GetPixelX(X) : dataRect.X + (float)X;
        float py = InDataCoordinates ? coords.GetPixelY(Y) : dataRect.Y + (float)Y;
        if (!float.IsFinite(px) || !float.IsFinite(py)) return RectF.Empty;

        float w = MathF.Max(28f, (Text.Length * (FontSize * 0.58f)) + 14f);
        float h = MathF.Max(20f, FontSize + 10f);
        px = Math.Clamp(px, dataRect.X + 4f, MathF.Max(dataRect.X + 4f, dataRect.Right - w - 4f));
        py = Math.Clamp(py, dataRect.Y + 4f, MathF.Max(dataRect.Y + 4f, dataRect.Bottom - h - 4f));
        return new RectF(px, py, w, h);
    }

    public bool HitTestPixel(CoordinateSystem coords, RectF dataRect, float pixelX, float pixelY)
    {
        if (!IsVisible || string.IsNullOrEmpty(Text) || !float.IsFinite(pixelX) || !float.IsFinite(pixelY)) return false;
        RectF r = ComputePixelRect(coords, dataRect);
        return !r.IsEmpty && r.Contains(pixelX, pixelY);
    }

    public void SetPositionFromInteraction(double newX, double newY)
    {
        if (!double.IsFinite(newX) || !double.IsFinite(newY)) return;
        X = newX;
        Y = newY;
        PositionChanged?.Invoke(newX, newY);
    }

    public IReadOnlyList<LegendItem> GetLegendItems() => [];

    public bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest)
    {
        nearest = default;
        return false;
    }
}
