using System.Runtime.CompilerServices;

namespace Morion.Graphics.Charts.Core;

public readonly record struct DataPoint(double X, double Y);

public readonly record struct PixelPoint(float X, float Y);

public readonly record struct AxisRange(double Min, double Max)
{
    public double Span => Max - Min;
}

/// <summary>最近點搜尋結果（供懸停十字準線與數值提示卡使用）。</summary>
public readonly record struct NearestDataPoint(
    string SeriesLabel,
    double X,
    double Y,
    float PixelX,
    float PixelY,
    double DistancePixels,
    Color Color,
    int PointIndex = -1,
    string? TooltipText = null,
    AxisEdge XAxisEdge = AxisEdge.Bottom,
    AxisEdge YAxisEdge = AxisEdge.Left);

/// <summary>資料空間與視口像素空間的雙向轉換器，支援線性、Log10 與反轉座標軸。</summary>
public sealed class CoordinateSystem
{
    private readonly double _xStart;
    private readonly double _xEnd;
    private readonly double _yStart;
    private readonly double _yEnd;
    private readonly double _linXScale;
    private readonly double _linYScale;
    private readonly double _logXStart;
    private readonly double _logXSpan;
    private readonly double _logXScale;
    private readonly double _logYStart;
    private readonly double _logYSpan;
    private readonly double _logYScale;
    private readonly bool _explicitInvertX;
    private readonly bool _explicitInvertY;

    public CoordinateSystem(
        RectF dataRect,
        AxisLimits limits,
        AxisScaleKind xScale = AxisScaleKind.Linear,
        AxisScaleKind yScale = AxisScaleKind.Linear,
        bool invertX = false,
        bool invertY = false)
    {
        DataRect = dataRect;
        Limits = limits;
        XScale = xScale;
        YScale = yScale;
        _explicitInvertX = invertX;
        _explicitInvertY = invertY;

        bool revX = invertX || limits.Left > limits.Right;
        bool revY = invertY || limits.Bottom > limits.Top;
        IsXInverted = revX;
        IsYInverted = revY;

        double xLo = Math.Min(limits.Left, limits.Right);
        double xHi = Math.Max(limits.Left, limits.Right);
        double yLo = Math.Min(limits.Bottom, limits.Top);
        double yHi = Math.Max(limits.Bottom, limits.Top);
        DataXMin = xLo;
        DataXMax = xHi;
        DataYMin = yLo;
        DataYMax = yHi;

        _xStart = revX ? xHi : xLo;
        _xEnd = revX ? xLo : xHi;
        _yStart = revY ? yHi : yLo;
        _yEnd = revY ? yLo : yHi;

        double xSpan = _xEnd - _xStart;
        if (!double.IsFinite(xSpan) || Math.Abs(xSpan) < 1e-12) xSpan = xSpan < 0.0 ? -1e-12 : 1e-12;
        double ySpan = _yEnd - _yStart;
        if (!double.IsFinite(ySpan) || Math.Abs(ySpan) < 1e-12) ySpan = ySpan < 0.0 ? -1e-12 : 1e-12;

        double safeW = float.IsFinite(dataRect.Width) ? dataRect.Width : 0.0;
        double safeH = float.IsFinite(dataRect.Height) ? dataRect.Height : 0.0;
        _linXScale = safeW / xSpan;
        _linYScale = safeH / ySpan;

        _logXStart = SafeLog10(_xStart);
        double lxSpan = SafeLog10(_xEnd) - _logXStart;
        if (Math.Abs(lxSpan) < 1e-9) lxSpan = lxSpan < 0.0 ? -1e-9 : 1e-9;
        _logXSpan = lxSpan;
        _logXScale = safeW / lxSpan;

        _logYStart = SafeLog10(_yStart);
        double lySpan = SafeLog10(_yEnd) - _logYStart;
        if (Math.Abs(lySpan) < 1e-9) lySpan = lySpan < 0.0 ? -1e-9 : 1e-9;
        _logYSpan = lySpan;
        _logYScale = safeH / lySpan;
    }

    public RectF DataRect { get; }
    public AxisLimits Limits { get; }
    public AxisScaleKind XScale { get; }
    public AxisScaleKind YScale { get; }
    public bool IsXInverted { get; }
    public bool IsYInverted { get; }
    public double DataXMin { get; }
    public double DataXMax { get; }
    public double DataYMin { get; }
    public double DataYMax { get; }

    internal bool Matches(
        in RectF dataRect,
        double xMin,
        double xMax,
        double yMin,
        double yMax,
        AxisScaleKind xScale,
        AxisScaleKind yScale,
        bool invertX,
        bool invertY)
        => XScale == xScale &&
           YScale == yScale &&
           _explicitInvertX == invertX &&
           _explicitInvertY == invertY &&
           BitConverter.SingleToInt32Bits(DataRect.X) == BitConverter.SingleToInt32Bits(dataRect.X) &&
           BitConverter.SingleToInt32Bits(DataRect.Y) == BitConverter.SingleToInt32Bits(dataRect.Y) &&
           BitConverter.SingleToInt32Bits(DataRect.Width) == BitConverter.SingleToInt32Bits(dataRect.Width) &&
           BitConverter.SingleToInt32Bits(DataRect.Height) == BitConverter.SingleToInt32Bits(dataRect.Height) &&
           BitConverter.DoubleToInt64Bits(Limits.Left) == BitConverter.DoubleToInt64Bits(xMin) &&
           BitConverter.DoubleToInt64Bits(Limits.Right) == BitConverter.DoubleToInt64Bits(xMax) &&
           BitConverter.DoubleToInt64Bits(Limits.Bottom) == BitConverter.DoubleToInt64Bits(yMin) &&
           BitConverter.DoubleToInt64Bits(Limits.Top) == BitConverter.DoubleToInt64Bits(yMax);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetPixelX(double x)
        => XScale == AxisScaleKind.Log10
            ? (float)(DataRect.X + ((SafeLog10(x) - _logXStart) * _logXScale))
            : (float)(DataRect.X + ((x - _xStart) * _linXScale));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetPixelY(double y)
        => YScale == AxisScaleKind.Log10
            ? (float)(DataRect.Bottom - ((SafeLog10(y) - _logYStart) * _logYScale))
            : (float)(DataRect.Bottom - ((y - _yStart) * _linYScale));

    public PixelPoint GetPixel(double x, double y) => new(GetPixelX(x), GetPixelY(y));

    public double GetDataX(float px)
    {
        double tx = float.IsFinite(px) && float.IsFinite(DataRect.X) && float.IsFinite(DataRect.Width) && DataRect.Width > 0.5f
            ? (px - DataRect.X) / DataRect.Width
            : 0.0;
        return XScale == AxisScaleKind.Log10
            ? AxisManager.SafePow10(_logXStart + (tx * _logXSpan), _logXStart)
            : _xStart + (tx * (_xEnd - _xStart));
    }

    public double GetDataY(float py)
    {
        double ty = float.IsFinite(py) && float.IsFinite(DataRect.Bottom) && float.IsFinite(DataRect.Height) && DataRect.Height > 0.5f
            ? (DataRect.Bottom - py) / DataRect.Height
            : 0.0;
        return YScale == AxisScaleKind.Log10
            ? AxisManager.SafePow10(_logYStart + (ty * _logYSpan), _logYStart)
            : _yStart + (ty * (_yEnd - _yStart));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SafeLog10(double value)
        => Math.Log10(double.IsFinite(value) && value > 1e-12 ? value : 1e-12);
}
