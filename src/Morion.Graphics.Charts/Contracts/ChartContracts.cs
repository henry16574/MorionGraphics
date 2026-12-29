using System.Text.Json.Serialization;

namespace Morion.Graphics.Charts;

/// <summary>座標軸邊界位置（支援雙 Y 軸與雙 X 軸）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AxisEdge>))]
public enum AxisEdge : byte
{
    Bottom = 0,
    Left = 1,
    Top = 2,
    Right = 3
}

/// <summary>座標軸刻度尺規類型。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AxisScaleKind>))]
public enum AxisScaleKind : byte
{
    Linear = 0,
    Log10 = 1,
    DateTime = 2,
    Categorical = 3
}

/// <summary>散佈／折線圖資料點標記形狀。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MarkerShape>))]
public enum MarkerShape : byte
{
    None = 0,
    FilledCircle = 1,
    OpenCircle = 2,
    FilledSquare = 3,
    OpenSquare = 4,
    Diamond = 5,
    TriangleUp = 6,
    TriangleDown = 7,
    Cross = 8,
    Plus = 9
}

/// <summary>線段樣式（實線／虛線／點線／點劃線）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LinePattern>))]
public enum LinePattern : byte
{
    Solid = 0,
    Dashed = 1,
    Dotted = 2,
    DashDot = 3
}

/// <summary>科學熱圖與等值面連續感知色帶（8 種標準色帶）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColormapKind>))]
public enum ColormapKind : byte
{
    Viridis = 0,
    Plasma = 1,
    Inferno = 2,
    Turbo = 3,
    Coolwarm = 4,
    Grayscale = 5,
    Magma = 6,
    Cividis = 7
}

/// <summary>圖例停駐位置。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LegendLocation>))]
public enum LegendLocation : byte
{
    UpperRight = 0,
    UpperLeft = 1,
    LowerRight = 2,
    LowerLeft = 3,
    None = 4
}

/// <summary>圖表主題視覺預設。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlotThemeKind>))]
public enum PlotThemeKind : byte
{
    Auto = 0,
    VistaGlass = 1,
    WinUI3Fluent = 2,
    PublicationLight = 3,
    ScientificDark = 4,
    ObsidianDark = 5
}

/// <summary>離線圖表匯出格式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChartExportFormat>))]
public enum ChartExportFormat : byte
{
    Png = 0,
    Jpeg = 1,
    Svg = 2,
    Csv = 3
}

/// <summary>階梯折線圖之轉折位置模式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StepMode>))]
public enum StepMode : byte
{
    StepBefore = 0,
    StepAfter = 1,
    StepMid = 2
}

/// <summary>長條圖／子彈圖方向。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BarOrientation>))]
public enum BarOrientation : byte
{
    Vertical = 0,
    Horizontal = 1
}

/// <summary>UI 無關之指標按鍵旗標。</summary>
[Flags]
public enum ChartPointerButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4
}

/// <summary>UI 無關之鍵盤修飾鍵旗標。</summary>
[Flags]
public enum ChartKeyModifiers : byte
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4
}

/// <summary>圖表命中測試結果。</summary>
public readonly record struct PlotHitResult(
    bool HasHit,
    string SeriesLabel,
    double DataX,
    double DataY,
    float PixelX,
    float PixelY,
    double DistancePixels,
    Color Color,
    int PointIndex = -1,
    string? TooltipText = null,
    AxisEdge XAxisEdge = AxisEdge.Bottom,
    AxisEdge YAxisEdge = AxisEdge.Left)
{
    public static PlotHitResult None => default;
}

/// <summary>不可變二維資料座標視界契約。</summary>
public readonly record struct AxisLimits(double Left, double Right, double Bottom, double Top)
{
    public static AxisLimits Default => new(-1.0, 10.0, -1.0, 10.0);

    public double Width => Right - Left;
    public double Height => Top - Bottom;

    public bool IsFinite =>
        double.IsFinite(Left) && double.IsFinite(Right) &&
        double.IsFinite(Bottom) && double.IsFinite(Top);

    public bool IsValidSemanticContract(out string? violation)
    {
        if (!IsFinite)
        {
            violation = "Axis limits must contain finite coordinates.";
            return false;
        }

        if (Right <= Left)
        {
            violation = "Axis Right must be strictly greater than Left.";
            return false;
        }

        if (Top <= Bottom)
        {
            violation = "Axis Top must be strictly greater than Bottom.";
            return false;
        }

        violation = null;
        return true;
    }

    public AxisLimits Pad(double xFraction, double yFraction)
    {
        double w = Math.Max(1e-9, Right - Left);
        double h = Math.Max(1e-9, Top - Bottom);
        double dx = w * Math.Max(0.0, xFraction);
        double dy = h * Math.Max(0.0, yFraction);
        return new AxisLimits(Left - dx, Right + dx, Bottom - dy, Top + dy);
    }

    public AxisLimits Expand(AxisLimits other)
        => new(
            Math.Min(Left, other.Left),
            Math.Max(Right, other.Right),
            Math.Min(Bottom, other.Bottom),
            Math.Max(Top, other.Top));
}

/// <summary>金融 K 線／OHLC 單根價位契約。</summary>
public readonly record struct OhlcBar(
    double Position,
    double Open,
    double High,
    double Low,
    double Close,
    double Span = 0.8)
{
    public bool IsBullish => Close >= Open;

    public bool IsValidSemanticContract(out string? violation)
    {
        if (!double.IsFinite(Position) || !double.IsFinite(Open) || !double.IsFinite(High) ||
            !double.IsFinite(Low) || !double.IsFinite(Close) || !double.IsFinite(Span))
        {
            violation = "OHLC bar values must be finite.";
            return false;
        }

        if (Span <= 0.0)
        {
            violation = "OHLC Span must be positive.";
            return false;
        }

        if (High < Low || High < Open || High < Close || Low > Open || Low > Close)
        {
            violation = "OHLC High must be >= Open/Close/Low and Low must be <= Open/Close/High.";
            return false;
        }

        violation = null;
        return true;
    }
}

/// <summary>單幀圖表繪製統計與降採樣遙測契約。</summary>
public sealed record ChartRenderMetrics(
    int PlottableCount,
    int TotalInputPoints,
    int DecimatedSegments,
    int RenderMicroseconds,
    bool UsedPixelColumnDecimation,
    AxisLimits RenderedLimits)
{
    public bool IsValidSemanticContract(out string? violation)
    {
        if (PlottableCount < 0 || TotalInputPoints < 0 || DecimatedSegments < 0 || RenderMicroseconds < 0)
        {
            violation = "Chart render counters cannot be negative.";
            return false;
        }

        if (!RenderedLimits.IsValidSemanticContract(out string? axisViolation))
        {
            violation = axisViolation;
            return false;
        }

        violation = null;
        return true;
    }
}

/// <summary>決定性 L0 圖表契約黃金樣本。</summary>
public static class ChartContractGoldenSamples
{
    public static AxisLimits StandardLimits { get; } = new(0.0, 1000.0, -2.5, 2.5);
    public static OhlcBar BullishOhlcBar { get; } = new(1735689600.0, 150.25, 154.80, 149.10, 153.90, 0.75);
    public static ChartRenderMetrics OneMillionSignalMetrics { get; } = new(
        PlottableCount: 1,
        TotalInputPoints: 1_000_000,
        DecimatedSegments: 1600,
        RenderMicroseconds: 4200,
        UsedPixelColumnDecimation: true,
        RenderedLimits: new AxisLimits(0.0, 1_000_000.0, -1.5, 1.5));
}
