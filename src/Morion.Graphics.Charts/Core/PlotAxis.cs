namespace Morion.Graphics.Charts.Core;

/// <summary>單一座標軸組態（支援線性、Log10、DateTime、Categorical 與反轉軸方向）。</summary>
public sealed class PlotAxis
{
    private double _min = -1.0;
    private double _max = 10.0;

    public PlotAxis(AxisEdge edge)
    {
        Edge = edge;
        IsVisible = edge is AxisEdge.Bottom or AxisEdge.Left;
    }

    public AxisEdge Edge { get; }
    public string? Label { get; set; }
    public AxisScaleKind Scale { get; set; } = AxisScaleKind.Linear;

    public double Min
    {
        get => _min;
        set { _min = value; HasExplicitLimits = true; }
    }

    public double Max
    {
        get => _max;
        set { _max = value; HasExplicitLimits = true; }
    }

    public bool IsVisible { get; set; }
    public bool IsInverted { get; set; }
    public bool ShowGridLines { get; set; } = true;
    public bool ShowMinorGridLines { get; set; }
    public IReadOnlyList<(double Position, string Label)>? CustomTicks { get; set; }
    public Func<double, string>? TickFormatter { get; set; }

    internal bool HasExplicitLimits { get; private set; }
    internal bool IsEffectivelyInverted => IsInverted || _min > _max;

    internal void SetMirroredLimits(double min, double max)
    {
        _min = min;
        _max = max;
    }

    internal void ClearExplicitLimitsFlag() => HasExplicitLimits = false;

    internal (double Start, double End) GetEffectiveRange()
        => IsInverted ? (Math.Max(_min, _max), Math.Min(_min, _max)) : (_min, _max);

    public IReadOnlyList<AxisTick> GenerateTicks(float pixelSpan, float minSpacingPx = 72f)
    {
        (double start, double end) = GetEffectiveRange();
        if (CustomTicks is { Count: > 0 })
        {
            return TickGenerator.GenerateCategoricalTicks(CustomTicks, start, end);
        }

        return Scale switch
        {
            AxisScaleKind.Log10 => TickGenerator.GenerateLog10Ticks(start, end, TickFormatter),
            AxisScaleKind.DateTime => TickGenerator.GenerateDateTimeTicks(start, end, pixelSpan, Math.Max(88f, minSpacingPx), TickFormatter),
            _ => TickGenerator.GenerateLinearTicks(start, end, pixelSpan, minSpacingPx, TickFormatter)
        };
    }
}
