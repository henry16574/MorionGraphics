namespace Morion.Graphics.Charts.Core;

public sealed partial class AxisManager
{
    private const double MinSafeLog10Exponent = -300.0;
    private const double MaxSafeLog10Exponent = 300.0;

    public static double GetAxisMidpoint(PlotAxis axis)
    {
        ArgumentNullException.ThrowIfNull(axis);
        if (axis.Scale == AxisScaleKind.Log10)
        {
            double lo = Math.Max(1e-12, Math.Min(axis.Min, axis.Max));
            double hi = Math.Max(lo * 1.0001, Math.Max(axis.Min, axis.Max));
            return Math.Sqrt(lo * hi);
        }
        return (axis.Min + axis.Max) * 0.5;
    }

    public static (double Min, double Max) ComputePannedRange(
        double startMin,
        double startMax,
        AxisScaleKind scale,
        double normalizedDelta,
        bool isInverted = false)
    {
        if (!double.IsFinite(startMin) || !double.IsFinite(startMax) || !double.IsFinite(normalizedDelta))
            return (startMin, startMax);

        bool limitsReversed = startMin > startMax;
        bool effectivelyInverted = isInverted || limitsReversed;
        if (scale == AxisScaleKind.Log10)
        {
            double lo = Math.Max(1e-12, limitsReversed ? startMax : startMin);
            double hi = Math.Max(lo * 1.0001, limitsReversed ? startMin : startMax);
            double logLo = Math.Log10(lo);
            double logHi = Math.Log10(hi);
            double logShift = (effectivelyInverted ? -normalizedDelta : normalizedDelta) * (logHi - logLo);
            double nextLo = Math.Max(1e-12, SafePow10(logLo + logShift, logLo));
            double nextHi = Math.Max(nextLo * 1.0001, SafePow10(logHi + logShift, logHi));
            return limitsReversed ? (nextHi, nextLo) : (nextLo, nextHi);
        }

        double span = Math.Abs(startMax - startMin);
        double shift = (effectivelyInverted ? -normalizedDelta : normalizedDelta) * span;
        double linStart = startMin + shift;
        double linEnd = startMax + shift;
        if (Math.Abs(linEnd - linStart) < 1e-12) linEnd = limitsReversed ? linStart - 1e-9 : linStart + 1e-9;
        return (linStart, linEnd);
    }

    public void LinkX(AxisManager other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return;
        if (!_linkedX.Contains(other)) _linkedX.Add(other);
        if (!other._linkedX.Contains(this)) other._linkedX.Add(this);
        PropagateLinks(propagateX: true, propagateY: false);
    }

    public void LinkY(AxisManager other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return;
        if (!_linkedY.Contains(other)) _linkedY.Add(other);
        if (!other._linkedY.Contains(this)) other._linkedY.Add(this);
        PropagateLinks(propagateX: false, propagateY: true);
    }

    public bool UnlinkX(AxisManager other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _linkedX.Remove(other) | other._linkedX.Remove(this);
    }

    public bool UnlinkY(AxisManager other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _linkedY.Remove(other) | other._linkedY.Remove(this);
    }

    public void UnlinkAll()
    {
        for (int i = _linkedX.Count - 1; i >= 0; i--) _linkedX[i]._linkedX.Remove(this);
        _linkedX.Clear();
        for (int i = _linkedY.Count - 1; i >= 0; i--) _linkedY[i]._linkedY.Remove(this);
        _linkedY.Clear();
    }

    internal static double SafePow10(double exponent, double fallbackExponent)
    {
        double exp = double.IsNaN(exponent) ? fallbackExponent : exponent;
        return double.IsNaN(exp) ? 1.0 : Math.Pow(10.0, Math.Clamp(exp, MinSafeLog10Exponent, MaxSafeLog10Exponent));
    }

    private static double ComputeAxisNormalizedPanDelta(PlotAxis axis, double delta)
    {
        if (axis.Scale == AxisScaleKind.Log10)
        {
            bool reversed = axis.Min > axis.Max;
            double lo = Math.Max(1e-12, reversed ? axis.Max : axis.Min);
            double hi = Math.Max(lo * 1.0001, reversed ? axis.Min : axis.Max);
            double norm = delta / Math.Max(1e-12, hi - lo);
            return axis.IsEffectivelyInverted ? -norm : norm;
        }
        double signed = axis.IsEffectivelyInverted ? -Math.Abs(axis.Max - axis.Min) : Math.Abs(axis.Max - axis.Min);
        return delta / (Math.Abs(signed) < 1e-9 ? (signed < 0 ? -1e-9 : 1e-9) : signed);
    }

    private static void PanAxis(PlotAxis axis, double delta)
    {
        bool reversed = axis.Min > axis.Max;
        if (axis.Scale == AxisScaleKind.Log10)
        {
            double lo = Math.Max(1e-12, reversed ? axis.Max : axis.Min);
            double hi = Math.Max(lo * 1.0001, reversed ? axis.Min : axis.Max);
            double logLo = Math.Log10(lo);
            double logHi = Math.Log10(hi);
            double logDelta = (delta / Math.Max(1e-12, hi - lo)) * (logHi - logLo);
            double nextLo = Math.Max(1e-12, SafePow10(logLo + logDelta, logLo));
            double nextHi = Math.Max(nextLo * 1.0001, SafePow10(logHi + logDelta, logHi));
            axis.Min = reversed ? nextHi : nextLo;
            axis.Max = reversed ? nextLo : nextHi;
            return;
        }
        axis.Min += delta;
        axis.Max += delta;
    }

    private static void ZoomAxis(PlotAxis axis, double factor, double anchor)
    {
        bool reversed = axis.Min > axis.Max;
        if (axis.Scale == AxisScaleKind.Log10)
        {
            double lo = Math.Max(1e-12, reversed ? axis.Max : axis.Min);
            double hi = Math.Max(lo * 1.0001, reversed ? axis.Min : axis.Max);
            double logLo = Math.Log10(lo);
            double logHi = Math.Log10(hi);
            double logA = Math.Log10(Math.Max(1e-12, anchor));
            double nextLogLo = logA - ((logA - logLo) / factor);
            double nextLogHi = Math.Max(nextLogLo + 1e-6, logA + ((logHi - logA) / factor));
            double nextLo = Math.Max(1e-12, SafePow10(nextLogLo, logLo));
            double nextHi = Math.Max(nextLo * 1.0001, SafePow10(nextLogHi, logHi));
            axis.Min = reversed ? nextHi : nextLo;
            axis.Max = reversed ? nextLo : nextHi;
            return;
        }
        double nextMin = anchor - ((anchor - axis.Min) / factor);
        double nextMax = anchor + ((axis.Max - anchor) / factor);
        if (Math.Abs(nextMax - nextMin) < 1e-9) nextMax = reversed ? nextMin - 1e-9 : nextMin + 1e-9;
        axis.Min = nextMin;
        axis.Max = nextMax;
    }

    private void MirrorTopIfCoupled()
    {
        if (!IsTopAxisIndependent)
        {
            Top.SetMirroredLimits(Bottom.Min, Bottom.Max);
            Top.IsInverted = Bottom.IsInverted;
        }
    }

    private static void ApplyDefaultRange(PlotAxis axis)
    {
        double lo = axis.Scale == AxisScaleKind.Log10 ? 0.1 : 0.0;
        bool keepReversed = !axis.IsInverted && axis.Min > axis.Max;
        axis.Min = keepReversed ? 10.0 : lo;
        axis.Max = keepReversed ? lo : 10.0;
    }

    private static void ApplyAutoScaleRange(PlotAxis axis, double dataMin, double dataMax, double margin)
    {
        bool keepReversed = !axis.IsInverted && axis.Min > axis.Max;
        double lo = Math.Min(dataMin, dataMax);
        double hi = Math.Max(dataMin, dataMax);

        if (axis.Scale == AxisScaleKind.Log10)
        {
            if (hi <= 0.0) { lo = 1e-6; hi = 1.0; }
            else
            {
                double positiveLo = Math.Max(1e-12, lo > 0.0 ? lo : Math.Min(1e-6, hi * 0.1));
                double safeHi = Math.Max(positiveLo, hi);
                double logLo = Math.Log10(positiveLo);
                double logHi = Math.Log10(safeHi);
                if (logHi - logLo < 1e-6) { lo = Math.Max(1e-12, positiveLo * 0.5); hi = Math.Max(lo * 1.0001, safeHi * 2.0); }
                else
                {
                    double logPad = (logHi - logLo) * Math.Max(0.0, margin);
                    lo = Math.Max(1e-12, SafePow10(logLo - logPad, logLo));
                    hi = Math.Max(lo * 1.0001, SafePow10(logHi + logPad, logHi));
                }
            }
        }
        else
        {
            if (Math.Abs(hi - lo) < 1e-12) { lo -= 1.0; hi += 1.0; }
            AxisLimits padded = new AxisLimits(0.0, 1.0, lo, hi).Pad(0.0, margin);
            lo = padded.Bottom;
            hi = Math.Max(lo + 1e-9, padded.Top);
        }

        axis.Min = keepReversed ? hi : lo;
        axis.Max = keepReversed ? lo : hi;
    }

    private static void AssignPreservingDirection(PlotAxis axis, double startEdge, double endEdge)
    {
        if (!double.IsFinite(startEdge) || !double.IsFinite(endEdge) || Math.Abs(endEdge - startEdge) < 1e-12) return;
        axis.Min = axis.IsInverted ? Math.Min(startEdge, endEdge) : startEdge;
        axis.Max = axis.IsInverted ? Math.Max(startEdge, endEdge) : endEdge;
    }

    private void PropagateLinks(bool propagateX, bool propagateY)
    {
        if (_syncingLinks) return;
        _syncingLinks = true;
        try
        {
            if (propagateX && _linkedX.Count > 0) PropagateGraphBfs(isX: true);
            if (propagateY && _linkedY.Count > 0) PropagateGraphBfs(isX: false);
        }
        finally { _syncingLinks = false; }
    }

    private static bool ContainsReference(List<AxisManager> list, AxisManager item)
    {
        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], item)) return true;
        return false;
    }

    private void PropagateGraphBfs(bool isX)
    {
        List<AxisManager> visited = _bfsVisitedScratch;
        visited.Clear();
        visited.Add(this);
        try
        {
            for (int head = 0; head < visited.Count; head++)
            {
                AxisManager cur = visited[head];
                List<AxisManager> neighbors = isX ? cur._linkedX : cur._linkedY;
                for (int i = 0; i < neighbors.Count; i++)
                {
                    AxisManager target = neighbors[i];
                    if (ContainsReference(visited, target)) continue;
                    visited.Add(target);
                    if (target._syncingLinks) continue;
                    target._syncingLinks = true;
                    try
                    {
                        if (isX)
                        {
                            target.Bottom.Min = Bottom.Min;
                            target.Bottom.Max = Bottom.Max;
                            target.Bottom.IsInverted = Bottom.IsInverted;
                            target.MirrorTopIfCoupled();
                        }
                        else
                        {
                            target.Left.Min = Left.Min;
                            target.Left.Max = Left.Max;
                            target.Left.IsInverted = Left.IsInverted;
                        }
                        target.LimitsChanged?.Invoke();
                    }
                    finally { target._syncingLinks = false; }
                }
            }
        }
        finally { visited.Clear(); }
    }
}
