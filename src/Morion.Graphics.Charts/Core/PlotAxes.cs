using Morion.Graphics.Charts.Plottables;

namespace Morion.Graphics.Charts.Core;

/// <summary>四向多軸與同步管理器（支援獨立 Top/Right 軸、Log10 保護、反轉軸、BFS 多跳聯動與解除聯動）。</summary>
public sealed partial class AxisManager
{
    private readonly List<AxisManager> _linkedX = [];
    private readonly List<AxisManager> _linkedY = [];
    private readonly List<AxisManager> _bfsVisitedScratch = [];
    private readonly CoordinateSystem?[] _coordCacheA = new CoordinateSystem?[4];
    private readonly CoordinateSystem?[] _coordCacheB = new CoordinateSystem?[4];
    private bool _syncingLinks;

    public PlotAxis Bottom { get; } = new(AxisEdge.Bottom) { ShowGridLines = true };
    public PlotAxis Left { get; } = new(AxisEdge.Left) { ShowGridLines = true };
    public PlotAxis Top { get; } = new(AxisEdge.Top) { IsVisible = false, ShowGridLines = false };
    public PlotAxis Right { get; } = new(AxisEdge.Right) { IsVisible = false, ShowGridLines = false };

    public bool HasIndependentTopLimits { get; set; }
    public bool IsTopAxisIndependent => HasIndependentTopLimits || Top.HasExplicitLimits;

    public event Action? LimitsChanged;

    public PlotAxis GetAxis(AxisEdge edge) => edge switch
    {
        AxisEdge.Bottom => Bottom,
        AxisEdge.Top => Top,
        AxisEdge.Right => Right,
        _ => Left
    };

    public AxisLimits GetLimits(AxisEdge xEdge = AxisEdge.Bottom, AxisEdge yEdge = AxisEdge.Left)
    {
        PlotAxis xa = GetAxis(xEdge);
        PlotAxis ya = GetAxis(yEdge);
        return new AxisLimits(xa.Min, xa.Max, ya.Min, ya.Max);
    }

    public CoordinateSystem CreateCoordinateSystem(
        RectF dataRect,
        AxisEdge xEdge = AxisEdge.Bottom,
        AxisEdge yEdge = AxisEdge.Left)
    {
        PlotAxis xa = GetAxis(xEdge);
        PlotAxis ya = GetAxis(yEdge);
        int slot = ((xEdge == AxisEdge.Top) ? 2 : 0) | ((yEdge == AxisEdge.Right) ? 1 : 0);

        CoordinateSystem? hitA = _coordCacheA[slot];
        if (hitA is not null && hitA.Matches(in dataRect, xa.Min, xa.Max, ya.Min, ya.Max, xa.Scale, ya.Scale, xa.IsInverted, ya.IsInverted))
            return hitA;

        CoordinateSystem? hitB = _coordCacheB[slot];
        if (hitB is not null && hitB.Matches(in dataRect, xa.Min, xa.Max, ya.Min, ya.Max, xa.Scale, ya.Scale, xa.IsInverted, ya.IsInverted))
        {
            _coordCacheB[slot] = hitA;
            _coordCacheA[slot] = hitB;
            return hitB;
        }

        var created = new CoordinateSystem(
            dataRect,
            new AxisLimits(xa.Min, xa.Max, ya.Min, ya.Max),
            xa.Scale,
            ya.Scale,
            xa.IsInverted,
            ya.IsInverted);
        _coordCacheB[slot] = hitA;
        _coordCacheA[slot] = created;
        return created;
    }

    public void ResetIndependentTopAxis()
    {
        HasIndependentTopLimits = false;
        Top.ClearExplicitLimitsFlag();
        Top.SetMirroredLimits(Bottom.Min, Bottom.Max);
        Top.IsInverted = Bottom.IsInverted;
        LimitsChanged?.Invoke();
    }

    public void SetLimits(double left, double right, double bottom, double top)
    {
        if (!double.IsFinite(left) || !double.IsFinite(right) || !double.IsFinite(bottom) || !double.IsFinite(top)) return;
        if (Math.Abs(right - left) < 1e-12) right = left + 1.0;
        if (Math.Abs(top - bottom) < 1e-12) top = bottom + 1.0;

        Bottom.Min = left;
        Bottom.Max = right;
        MirrorTopIfCoupled();
        Left.Min = bottom;
        Left.Max = top;
        PropagateLinks(propagateX: true, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void SetLimitsX(double left, double right)
    {
        if (!double.IsFinite(left) || !double.IsFinite(right) || Math.Abs(right - left) < 1e-12) return;
        Bottom.Min = left;
        Bottom.Max = right;
        MirrorTopIfCoupled();
        PropagateLinks(propagateX: true, propagateY: false);
        LimitsChanged?.Invoke();
    }

    public void SetTopLimitsX(double left, double right)
    {
        if (!double.IsFinite(left) || !double.IsFinite(right) || Math.Abs(right - left) < 1e-12) return;
        Top.Min = left;
        Top.Max = right;
        Top.IsVisible = true;
        HasIndependentTopLimits = true;
        LimitsChanged?.Invoke();
    }

    public void SetLimitsY(double bottom, double top)
    {
        if (!double.IsFinite(bottom) || !double.IsFinite(top) || Math.Abs(top - bottom) < 1e-12) return;
        Left.Min = bottom;
        Left.Max = top;
        PropagateLinks(propagateX: false, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void SetRightLimitsY(double bottom, double top)
    {
        if (!double.IsFinite(bottom) || !double.IsFinite(top) || Math.Abs(top - bottom) < 1e-12) return;
        Right.Min = bottom;
        Right.Max = top;
        Right.IsVisible = true;
        LimitsChanged?.Invoke();
    }

    public void AutoScale(IReadOnlyList<IPlottable> plottables, double marginX = 0.04, double marginY = 0.08)
    {
        double bottomXMin = double.PositiveInfinity, bottomXMax = double.NegativeInfinity;
        double topXMin = double.PositiveInfinity, topXMax = double.NegativeInfinity;
        double leftYMin = double.PositiveInfinity, leftYMax = double.NegativeInfinity;
        double rightYMin = double.PositiveInfinity, rightYMax = double.NegativeInfinity;
        bool hasBottomX = false, hasTopX = false, hasLeftY = false, hasRightY = false;

        for (int i = 0; i < plottables.Count; i++)
        {
            IPlottable p = plottables[i];
            if (!p.IsVisible) continue;
            AxisLimits? lim = p.GetDataLimits();
            if (lim is not { } valid || !valid.IsFinite) continue;

            double xLo = Math.Min(valid.Left, valid.Right);
            double xHi = Math.Max(valid.Left, valid.Right);
            double yLo = Math.Min(valid.Bottom, valid.Top);
            double yHi = Math.Max(valid.Bottom, valid.Top);

            if (p.XAxisEdge == AxisEdge.Top)
            {
                hasTopX = true;
                if (xLo < topXMin) topXMin = xLo;
                if (xHi > topXMax) topXMax = xHi;
            }
            else
            {
                hasBottomX = true;
                if (xLo < bottomXMin) bottomXMin = xLo;
                if (xHi > bottomXMax) bottomXMax = xHi;
            }

            if (p.YAxisEdge == AxisEdge.Right)
            {
                hasRightY = true;
                if (yLo < rightYMin) rightYMin = yLo;
                if (yHi > rightYMax) rightYMax = yHi;
            }
            else
            {
                hasLeftY = true;
                if (yLo < leftYMin) leftYMin = yLo;
                if (yHi > leftYMax) leftYMax = yHi;
            }
        }

        if (!hasBottomX && !hasTopX && !hasLeftY && !hasRightY)
        {
            ApplyDefaultRange(Bottom);
            MirrorTopIfCoupled();
            ApplyDefaultRange(Left);
            PropagateLinks(propagateX: true, propagateY: true);
            LimitsChanged?.Invoke();
            return;
        }

        if (hasBottomX) ApplyAutoScaleRange(Bottom, bottomXMin, bottomXMax, marginX);
        else if (hasTopX) ApplyAutoScaleRange(Bottom, topXMin, topXMax, marginX);
        else ApplyDefaultRange(Bottom);

        if (hasTopX)
        {
            Top.IsVisible = true;
            HasIndependentTopLimits = true;
            ApplyAutoScaleRange(Top, topXMin, topXMax, marginX);
        }
        else MirrorTopIfCoupled();

        if (hasLeftY) ApplyAutoScaleRange(Left, leftYMin, leftYMax, marginY);
        else if (!hasRightY) ApplyDefaultRange(Left);
        else if (Left.Scale == AxisScaleKind.Log10 && (Left.Min <= 0.0 || Left.Max <= 0.0)) ApplyDefaultRange(Left);

        if (hasRightY)
        {
            Right.IsVisible = true;
            ApplyAutoScaleRange(Right, rightYMin, rightYMax, marginY);
        }

        PropagateLinks(propagateX: true, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void AutoScaleX(IReadOnlyList<IPlottable> plottables, double marginX = 0.04)
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double topMinX = double.PositiveInfinity, topMaxX = double.NegativeInfinity;
        bool hasTop = false;

        for (int i = 0; i < plottables.Count; i++)
        {
            IPlottable p = plottables[i];
            if (!p.IsVisible) continue;
            AxisLimits? lim = p.GetDataLimits();
            if (lim is not { } valid || !valid.IsFinite) continue;
            double xLo = Math.Min(valid.Left, valid.Right);
            double xHi = Math.Max(valid.Left, valid.Right);
            if (p.XAxisEdge == AxisEdge.Top)
            {
                hasTop = true;
                if (xLo < topMinX) topMinX = xLo;
                if (xHi > topMaxX) topMaxX = xHi;
            }
            else
            {
                if (xLo < minX) minX = xLo;
                if (xHi > maxX) maxX = xHi;
            }
        }

        if (double.IsFinite(minX) && double.IsFinite(maxX)) ApplyAutoScaleRange(Bottom, minX, maxX, marginX);
        else if (hasTop) ApplyAutoScaleRange(Bottom, topMinX, topMaxX, marginX);
        else ApplyDefaultRange(Bottom);

        if (hasTop)
        {
            Top.IsVisible = true;
            HasIndependentTopLimits = true;
            ApplyAutoScaleRange(Top, topMinX, topMaxX, marginX);
        }
        else MirrorTopIfCoupled();

        PropagateLinks(propagateX: true, propagateY: false);
        LimitsChanged?.Invoke();
    }

    public void AutoScaleY(IReadOnlyList<IPlottable> plottables, AxisEdge yEdge = AxisEdge.Left, double marginY = 0.08)
    {
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        bool targetRight = yEdge == AxisEdge.Right;

        for (int i = 0; i < plottables.Count; i++)
        {
            IPlottable p = plottables[i];
            if (!p.IsVisible || targetRight != (p.YAxisEdge == AxisEdge.Right)) continue;
            AxisLimits? lim = p.GetDataLimits();
            if (lim is not { } valid || !valid.IsFinite) continue;
            double yLo = Math.Min(valid.Bottom, valid.Top);
            double yHi = Math.Max(valid.Bottom, valid.Top);
            if (yLo < minY) minY = yLo;
            if (yHi > maxY) maxY = yHi;
        }

        if (!double.IsFinite(minY) || !double.IsFinite(maxY))
        {
            if (targetRight)
            {
                if (Right.IsVisible) { ApplyDefaultRange(Right); LimitsChanged?.Invoke(); }
            }
            else
            {
                ApplyDefaultRange(Left);
                PropagateLinks(propagateX: false, propagateY: true);
                LimitsChanged?.Invoke();
            }
            return;
        }

        if (targetRight)
        {
            Right.IsVisible = true;
            ApplyAutoScaleRange(Right, minY, maxY, marginY);
            LimitsChanged?.Invoke();
        }
        else
        {
            ApplyAutoScaleRange(Left, minY, maxY, marginY);
            PropagateLinks(propagateX: false, propagateY: true);
            LimitsChanged?.Invoke();
        }
    }

    public void Pan(double dx, double dy, bool includeRightAxis = true)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;
        double prevBottomNorm = ComputeAxisNormalizedPanDelta(Bottom, dx);
        PanAxis(Bottom, dx);
        MirrorTopIfCoupled();
        if (Top.IsVisible && IsTopAxisIndependent)
        {
            (double nextTopMin, double nextTopMax) = ComputePannedRange(Top.Min, Top.Max, Top.Scale, prevBottomNorm, Top.IsInverted);
            Top.Min = nextTopMin;
            Top.Max = nextTopMax;
        }

        double prevLeftSigned = Left.IsEffectivelyInverted ? -Math.Abs(Left.Max - Left.Min) : Math.Abs(Left.Max - Left.Min);
        PanAxis(Left, dy);
        if (includeRightAxis && Right.IsVisible)
        {
            double denom = Math.Abs(prevLeftSigned) < 1e-9 ? (prevLeftSigned < 0 ? -1e-9 : 1e-9) : prevLeftSigned;
            double rightSigned = Right.IsEffectivelyInverted ? -Math.Abs(Right.Max - Right.Min) : Math.Abs(Right.Max - Right.Min);
            PanAxis(Right, dy * (rightSigned / denom));
        }

        PropagateLinks(propagateX: true, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void PanX(double dx)
    {
        if (!double.IsFinite(dx)) return;
        PanAxis(Bottom, dx);
        MirrorTopIfCoupled();
        PropagateLinks(propagateX: true, propagateY: false);
        LimitsChanged?.Invoke();
    }

    public void PanY(double dy, bool includeRightAxis = false)
    {
        if (!double.IsFinite(dy)) return;
        double prevLeftSigned = Left.IsEffectivelyInverted ? -Math.Abs(Left.Max - Left.Min) : Math.Abs(Left.Max - Left.Min);
        PanAxis(Left, dy);
        if (includeRightAxis && Right.IsVisible)
        {
            double denom = Math.Abs(prevLeftSigned) < 1e-9 ? (prevLeftSigned < 0 ? -1e-9 : 1e-9) : prevLeftSigned;
            double rightSigned = Right.IsEffectivelyInverted ? -Math.Abs(Right.Max - Right.Min) : Math.Abs(Right.Max - Right.Min);
            PanAxis(Right, dy * (rightSigned / denom));
        }
        PropagateLinks(propagateX: false, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void Zoom(double factorX, double factorY, double anchorX, double anchorY, double? topAnchorX = null)
    {
        if (!double.IsFinite(factorX) || !double.IsFinite(factorY) || !double.IsFinite(anchorX) || !double.IsFinite(anchorY)) return;
        double fx = Math.Clamp(factorX, 0.05, 20.0);
        double fy = Math.Clamp(factorY, 0.05, 20.0);

        ZoomAxis(Bottom, fx, anchorX);
        MirrorTopIfCoupled();
        if (Top.IsVisible && IsTopAxisIndependent)
        {
            double resolvedTopAnchor = topAnchorX is { } ta && double.IsFinite(ta) ? ta : GetAxisMidpoint(Top);
            ZoomAxis(Top, fx, resolvedTopAnchor);
        }

        ZoomAxis(Left, fy, anchorY);
        if (Right.IsVisible) ZoomAxis(Right, fy, GetAxisMidpoint(Right));

        PropagateLinks(propagateX: true, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void ZoomX(double factorX, double anchorX, double? topAnchorX = null)
    {
        if (!double.IsFinite(factorX) || !double.IsFinite(anchorX)) return;
        double fx = Math.Clamp(factorX, 0.05, 20.0);
        ZoomAxis(Bottom, fx, anchorX);
        MirrorTopIfCoupled();
        if (Top.IsVisible && IsTopAxisIndependent)
        {
            double resolvedTopAnchor = topAnchorX is { } ta && double.IsFinite(ta) ? ta : GetAxisMidpoint(Top);
            ZoomAxis(Top, fx, resolvedTopAnchor);
        }
        PropagateLinks(propagateX: true, propagateY: false);
        LimitsChanged?.Invoke();
    }

    public void ZoomY(double factorY, double anchorY, bool includeRightAxis = false)
    {
        if (!double.IsFinite(factorY) || !double.IsFinite(anchorY)) return;
        double fy = Math.Clamp(factorY, 0.05, 20.0);
        ZoomAxis(Left, fy, anchorY);
        if (includeRightAxis && Right.IsVisible) ZoomAxis(Right, fy, GetAxisMidpoint(Right));
        PropagateLinks(propagateX: false, propagateY: true);
        LimitsChanged?.Invoke();
    }

    public void ZoomToPixelBox(RectF dataRect, RectF selectionPixels)
    {
        if (dataRect.Width < 4f || dataRect.Height < 4f || selectionPixels.Width < 4f || selectionPixels.Height < 4f) return;

        float selLeft = Math.Clamp(selectionPixels.X, dataRect.X, dataRect.Right);
        float selRight = Math.Clamp(selectionPixels.Right, dataRect.X, dataRect.Right);
        float selTop = Math.Clamp(selectionPixels.Y, dataRect.Y, dataRect.Bottom);
        float selBottom = Math.Clamp(selectionPixels.Bottom, dataRect.Y, dataRect.Bottom);

        CoordinateSystem coords = CreateCoordinateSystem(dataRect, AxisEdge.Bottom, AxisEdge.Left);
        double xStart = coords.GetDataX(selLeft);
        double xEnd = coords.GetDataX(selRight);
        double yStart = coords.GetDataY(selBottom);
        double yEnd = coords.GetDataY(selTop);

        if (Right.IsVisible)
        {
            CoordinateSystem rCoords = CreateCoordinateSystem(dataRect, AxisEdge.Bottom, AxisEdge.Right);
            AssignPreservingDirection(Right, rCoords.GetDataY(selBottom), rCoords.GetDataY(selTop));
        }

        if (Top.IsVisible && IsTopAxisIndependent)
        {
            CoordinateSystem tCoords = CreateCoordinateSystem(dataRect, AxisEdge.Top, AxisEdge.Left);
            AssignPreservingDirection(Top, tCoords.GetDataX(selLeft), tCoords.GetDataX(selRight));
        }

        AssignPreservingDirection(Bottom, xStart, xEnd);
        MirrorTopIfCoupled();
        AssignPreservingDirection(Left, yStart, yEnd);
        PropagateLinks(propagateX: true, propagateY: true);
        LimitsChanged?.Invoke();
    }
}
