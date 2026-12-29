using System.Runtime.CompilerServices;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Core;

public sealed class PlotLegend
{
    public bool IsVisible { get; set; } = true;
    public LegendLocation Location { get; set; } = LegendLocation.UpperRight;
}

public sealed record PlotLayoutGeometry(
    RectF FigureRect,
    RectF DataRect,
    RectF? ColorbarRect,
    HeatmapPlot? ColorbarSource,
    IReadOnlyList<AxisTick> BottomTicks,
    IReadOnlyList<AxisTick> LeftTicks,
    IReadOnlyList<AxisTick> RightTicks,
    bool IsNonCartesianOnly,
    IReadOnlyList<AxisTick>? TopTicks = null,
    string? ColorbarMaxText = null,
    string? ColorbarMidText = null,
    string? ColorbarMinText = null);

/// <summary>
/// 核心圖表模型：提供 30 種 <c>Add.*</c> 可繪物件、多軸同步、1M+ 點降採樣渲染至 <c>FrameCanvas</c>、
/// 零配置快取指紋與 PNG / JPEG / SVG / CSV 匯出 API。
/// </summary>
public sealed partial class PlotModel
{
    private readonly record struct GeometryCacheKey(
        int Width, int Height, int PlottableCount, bool IsNonCartesianOnly,
        bool HasColorbar, bool HasColorbarLabel, int ColorbarSourceIndex, int ColorbarSourceIdentity,
        long ColorbarMinBits, long ColorbarMaxBits, ulong ColorbarLabelHash,
        long LeftBits, long RightBits, long BottomBits, long TopBits,
        long RightAxisMinBits, long RightAxisMaxBits, long TopAxisMinBits, long TopAxisMaxBits,
        uint BottomScale, uint LeftScale, uint RightScale, uint TopScale,
        uint LayoutFlags, ulong CustomTicksHash);

    private readonly List<IPlottable> _plottables = [];
    private readonly List<LegendItem> _legendItemsScratch = [];
    private readonly Action _streamerChangedHandler;
    private int _revision = 1;
    private GeometryCacheKey _cachedGeomKey;
    private PlotLayoutGeometry? _cachedGeom;

    public PlotModel()
    {
        Add = new PlottableAdder(this);
        _streamerChangedHandler = CreateWeakRevisionHandler(new WeakReference<PlotModel>(this));
        Axes.LimitsChanged += TouchRevision;
    }

    private static Action CreateWeakRevisionHandler(WeakReference<PlotModel> weakModel)
        => () => { if (weakModel.TryGetTarget(out PlotModel? target)) target.TouchRevision(); };

    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public AxisManager Axes { get; } = new();
    public PlotLegend Legend { get; } = new();
    public PlotThemeKind Theme { get; set; } = PlotThemeKind.Auto;
    public IReadOnlyList<Color> Palette { get; set; } = ChartPalettes.VistaAero;
    public IReadOnlyList<IPlottable> Plottables => _plottables;
    public PlottableAdder Add { get; }
    public int Revision => _revision;
    public ChartRenderMetrics LastRenderMetrics { get; internal set; } = ChartContractGoldenSamples.OneMillionSignalMetrics;

    public void TouchRevision() => _revision++;

    internal void AddPlottable(IPlottable plottable)
    {
        ArgumentNullException.ThrowIfNull(plottable);
        if (plottable is DataStreamerPlot ds)
        {
            ds.ChangedCallback -= _streamerChangedHandler;
            ds.ChangedCallback += _streamerChangedHandler;
        }
        _plottables.Add(plottable);
        _revision++;
    }

    public bool Remove(IPlottable plottable)
    {
        bool ok = _plottables.Remove(plottable);
        if (ok)
        {
            if (plottable is DataStreamerPlot ds && !_plottables.Contains(ds))
                ds.ChangedCallback -= _streamerChangedHandler;
            _revision++;
        }
        return ok;
    }

    public void Clear()
    {
        if (_plottables.Count == 0) return;
        for (int i = 0; i < _plottables.Count; i++)
            if (_plottables[i] is DataStreamerPlot ds) ds.ChangedCallback -= _streamerChangedHandler;
        _plottables.Clear();
        _revision++;
    }

    public void AutoScale(double marginX = 0.04, double marginY = 0.08)
    {
        Axes.AutoScale(_plottables, marginX, marginY);
        _revision++;
    }

    public void AutoScaleX(double marginX = 0.04)
    {
        Axes.AutoScaleX(_plottables, marginX);
        _revision++;
    }

    public void AutoScaleY(AxisEdge yEdge = AxisEdge.Left, double marginY = 0.08)
    {
        Axes.AutoScaleY(_plottables, yEdge, marginY);
        _revision++;
    }

    public IReadOnlyList<LegendItem> GetLegendItems()
    {
        _legendItemsScratch.Clear();
        for (int i = 0; i < _plottables.Count; i++)
        {
            IReadOnlyList<LegendItem> items = _plottables[i].GetLegendItems();
            for (int j = 0; j < items.Count; j++) _legendItemsScratch.Add(items[j]);
        }
        return _legendItemsScratch;
    }

    internal static bool IsNonCartesianPlottable(IPlottable p)
        => p is PiePlot or RadialGaugePlot or RadarPlot or PolarPlot or FunnelPlot or TreemapPlot or ProgressBarPlot;

    public PlotLayoutGeometry ComputeLayoutGeometry(int width, int height)
        => ComputeLayoutGeometry(new RectF(0f, 0f, Math.Max(64f, width), Math.Max(64f, height)));

    public PlotLayoutGeometry ComputeLayoutGeometry(RectF figureRect)
    {
        float w = MathF.Max(48f, figureRect.Width);
        float h = MathF.Max(48f, figureRect.Height);

        HeatmapPlot? cbHeatmap = null;
        int cbHeatmapIndex = -1;
        bool anyVisible = false;
        bool allNonCartesian = true;
        for (int i = 0; i < _plottables.Count; i++)
        {
            IPlottable p = _plottables[i];
            if (!p.IsVisible) continue;
            anyVisible = true;
            if (!IsNonCartesianPlottable(p)) allNonCartesian = false;
            if (p is HeatmapPlot { ShowColorbar: true } hm) { cbHeatmap = hm; cbHeatmapIndex = i; }
        }

        bool isNonCartesianOnly = anyVisible && allNonCartesian;
        bool hasColorbarLabel = cbHeatmap is not null && !string.IsNullOrEmpty(cbHeatmap.ColorbarLabel);
        AxisLimits lim = Axes.GetLimits();

        uint layoutFlags = 0u;
        if (Axes.Right.IsVisible) layoutFlags |= 1u << 0;
        if (Axes.Top.IsVisible) layoutFlags |= 1u << 1;
        if (!string.IsNullOrEmpty(Title)) layoutFlags |= 1u << 2;
        if (!string.IsNullOrEmpty(Subtitle)) layoutFlags |= 1u << 3;
        if (!string.IsNullOrEmpty(Axes.Left.Label)) layoutFlags |= 1u << 4;
        if (!string.IsNullOrEmpty(Axes.Bottom.Label)) layoutFlags |= 1u << 5;
        if (!string.IsNullOrEmpty(Axes.Right.Label)) layoutFlags |= 1u << 6;
        if (!string.IsNullOrEmpty(Axes.Top.Label)) layoutFlags |= 1u << 7;
        if (Axes.Bottom.IsInverted) layoutFlags |= 1u << 8;
        if (Axes.Left.IsInverted) layoutFlags |= 1u << 9;
        if (Axes.Right.IsInverted) layoutFlags |= 1u << 10;
        if (Axes.Top.IsInverted) layoutFlags |= 1u << 11;
        if (!Axes.Bottom.IsVisible) layoutFlags |= 1u << 12;
        if (!Axes.Left.IsVisible) layoutFlags |= 1u << 13;

        ulong cbLabelHash = FnvOffset;
        if (cbHeatmap is not null) { MixString(ref cbLabelHash, cbHeatmap.ColorbarLabel); Mix(ref cbLabelHash, (ulong)cbHeatmap.Colormap); }

        bool canCache = figureRect.X == 0f && figureRect.Y == 0f;
        var key = new GeometryCacheKey(
            (int)w, (int)h, _plottables.Count, isNonCartesianOnly,
            cbHeatmap is not null, hasColorbarLabel, cbHeatmapIndex,
            cbHeatmap is not null ? RuntimeHelpers.GetHashCode(cbHeatmap) : 0,
            cbHeatmap is not null ? BitConverter.DoubleToInt64Bits(cbHeatmap.MinValue) : 0L,
            cbHeatmap is not null ? BitConverter.DoubleToInt64Bits(cbHeatmap.MaxValue) : 0L,
            cbLabelHash,
            BitConverter.DoubleToInt64Bits(lim.Left), BitConverter.DoubleToInt64Bits(lim.Right),
            BitConverter.DoubleToInt64Bits(lim.Bottom), BitConverter.DoubleToInt64Bits(lim.Top),
            BitConverter.DoubleToInt64Bits(Axes.Right.Min), BitConverter.DoubleToInt64Bits(Axes.Right.Max),
            BitConverter.DoubleToInt64Bits(Axes.Top.Min), BitConverter.DoubleToInt64Bits(Axes.Top.Max),
            (uint)Axes.Bottom.Scale, (uint)Axes.Left.Scale, (uint)Axes.Right.Scale, (uint)Axes.Top.Scale,
            layoutFlags, ComputeCustomTicksAndFormattersHash());

        if (canCache && _cachedGeom is not null && _cachedGeomKey == key && ReferenceEquals(_cachedGeom.ColorbarSource, cbHeatmap))
            return _cachedGeom;

        bool compactCard = w < 180f || h < 110f;
        float topPad = string.IsNullOrEmpty(Title) ? (compactCard ? 6f : 14f) : 34f;
        if (!string.IsNullOrEmpty(Subtitle)) topPad += 16f;
        if (!isNonCartesianOnly && Axes.Top.IsVisible) topPad += string.IsNullOrEmpty(Axes.Top.Label) ? 22f : 36f;

        float leftPad = isNonCartesianOnly || !Axes.Left.IsVisible ? (compactCard ? 6f : 16f) : (string.IsNullOrEmpty(Axes.Left.Label) ? 58f : 74f);
        float bottomPad = isNonCartesianOnly || !Axes.Bottom.IsVisible ? (compactCard ? 6f : 16f) : (string.IsNullOrEmpty(Axes.Bottom.Label) ? 32f : 48f);
        float rightPad = cbHeatmap is not null
            ? (hasColorbarLabel ? 90f : 72f)
            : (!isNonCartesianOnly && Axes.Right.IsVisible ? 64f : (compactCard ? 6f : 18f));
        if (!isNonCartesianOnly && cbHeatmap is null && Axes.Right.IsVisible && !string.IsNullOrEmpty(Axes.Right.Label)) rightPad += 18f;

        float dw = MathF.Max(16f, w - leftPad - rightPad);
        float dh = MathF.Max(16f, h - topPad - bottomPad);
        var dataRect = new RectF(figureRect.X + leftPad, figureRect.Y + topPad, dw, dh);
        RectF? cbRect = cbHeatmap is not null ? new RectF(dataRect.Right + 10f, dataRect.Y, 14f, dataRect.Height) : null;

        IReadOnlyList<AxisTick> bottomTicks = (isNonCartesianOnly || !Axes.Bottom.IsVisible) ? [] : Axes.Bottom.GenerateTicks(dataRect.Width, 72f);
        IReadOnlyList<AxisTick> leftTicks = (isNonCartesianOnly || !Axes.Left.IsVisible) ? [] : Axes.Left.GenerateTicks(dataRect.Height, 44f);
        IReadOnlyList<AxisTick> rightTicks = (!isNonCartesianOnly && Axes.Right.IsVisible) ? Axes.Right.GenerateTicks(dataRect.Height, 44f) : [];
        IReadOnlyList<AxisTick> topTicks = (!isNonCartesianOnly && Axes.Top.IsVisible) ? Axes.Top.GenerateTicks(dataRect.Width, 72f) : [];

        var result = new PlotLayoutGeometry(
            new RectF(figureRect.X, figureRect.Y, w, h), dataRect, cbRect, cbHeatmap,
            bottomTicks, leftTicks, rightTicks, isNonCartesianOnly, topTicks,
            cbHeatmap is not null ? TickGenerator.FormatNumber(cbHeatmap.MaxValue) : null,
            cbHeatmap is not null ? TickGenerator.FormatNumber((cbHeatmap.MinValue + cbHeatmap.MaxValue) * 0.5) : null,
            cbHeatmap is not null ? TickGenerator.FormatNumber(cbHeatmap.MinValue) : null);

        if (canCache) { _cachedGeomKey = key; _cachedGeom = result; }
        return result;
    }

    public bool TryFindNearestPoint(RectF dataRect, float pixelX, float pixelY, out NearestDataPoint best)
        => TryFindNearestPoint(dataRect, pixelX, pixelY, out best, out _);

    public bool TryFindNearestPoint(RectF dataRect, float pixelX, float pixelY, out NearestDataPoint best, out IPlottable? source)
    {
        best = default;
        source = null;
        if (!dataRect.Contains(pixelX, pixelY)) return false;
        double bestDist = double.PositiveInfinity;
        bool found = false;

        for (int i = 0; i < _plottables.Count; i++)
        {
            IPlottable p = _plottables[i];
            if (!p.IsVisible) continue;
            CoordinateSystem coords = Axes.CreateCoordinateSystem(dataRect, p.XAxisEdge, p.YAxisEdge);
            if (p.TryGetNearest(coords.GetDataX(pixelX), coords.GetDataY(pixelY), coords, out NearestDataPoint cand) && cand.DistancePixels < bestDist)
            {
                bestDist = cand.DistancePixels;
                best = cand with { XAxisEdge = p.XAxisEdge, YAxisEdge = p.YAxisEdge };
                source = p;
                found = true;
            }
        }

        if (found && bestDist <= 48.0) return true;
        source = null;
        return false;
    }

    internal static AxisLimits NormalizeMetricsLimits(AxisLimits lim)
    {
        double l = Math.Min(lim.Left, lim.Right), r = Math.Max(lim.Left, lim.Right);
        double b = Math.Min(lim.Bottom, lim.Top), t = Math.Max(lim.Bottom, lim.Top);
        if (!double.IsFinite(l) || !double.IsFinite(r) || r <= l) { l = 0.0; r = 1.0; }
        if (!double.IsFinite(b) || !double.IsFinite(t) || t <= b) { b = 0.0; t = 1.0; }
        return new AxisLimits(l, r, b, t);
    }
}
