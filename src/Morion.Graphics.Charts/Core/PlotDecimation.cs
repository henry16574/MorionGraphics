using System.Buffers;

namespace Morion.Graphics.Charts.Core;

/// <summary>
/// 高效能圖表降採樣與視口裁切引擎：提供 LTTB（Largest-Triangle-Three-Buckets）降採樣、
/// 單調 X 軸二分視口切片、非單調視口裁切與帶狀區間（FillY）包絡降採樣。
/// 所有核心索引 API 皆為零堆積配置（寫入呼叫端提供之 <see cref="Span{T}"/>）。
/// </summary>
public static partial class PlotDecimation
{
    public const int DefaultMaxSegments = 2048;
    public const int GapSentinel = -1;

    public static bool IsMonotonicNonDecreasing(ReadOnlySpan<double> xs)
    {
        double prev = double.NegativeInfinity;
        for (int i = 0; i < xs.Length; i++)
        {
            double x = xs[i];
            if (!double.IsFinite(x)) continue;
            if (x < prev) return false;
            prev = x;
        }
        return true;
    }

    internal static bool IsAllFiniteAndMonotonicNonDecreasing(ReadOnlySpan<double> xs)
    {
        int n = xs.Length;
        if (n == 0 || !double.IsFinite(xs[0]) || !double.IsFinite(xs[n - 1])) return false;

        int i = 1;
        for (; i + 3 < n; i += 4)
        {
            double x0 = xs[i - 1], x1 = xs[i], x2 = xs[i + 1], x3 = xs[i + 2], x4 = xs[i + 3];
            if (!(x1 >= x0 && x2 >= x1 && x3 >= x2 && x4 >= x3)) return false;
        }
        for (; i < n; i++) if (!(xs[i] >= xs[i - 1])) return false;
        return true;
    }

    public static bool TryComputeMonotonicViewportSlice(
        ReadOnlySpan<double> xs,
        double xMin,
        double xMax,
        out int startIndex,
        out int count)
    {
        startIndex = 0;
        count = 0;
        int n = xs.Length;
        if (n == 0 || !double.IsFinite(xMin) || !double.IsFinite(xMax)) return false;
        if (!IsAllFiniteAndMonotonicNonDecreasing(xs)) return false;

        double lo = Math.Min(xMin, xMax);
        double hi = Math.Max(xMin, xMax);
        if (xs[n - 1] < lo || xs[0] > hi) return true;

        int i0 = Math.Max(0, LowerBound(xs, lo) - 1);
        int i1 = Math.Min(n - 1, UpperBound(xs, hi));
        if (i1 < i0) return true;

        startIndex = i0;
        count = (i1 - i0) + 1;
        return true;
    }

    public static int ViewportCullNonMonotonicIndices(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys,
        double xMin,
        double xMax,
        double yMin,
        double yMax,
        Span<int> destinationIndices)
    {
        int n = Math.Min(xs.Length, ys.Length);
        if (n == 0 || destinationIndices.Length == 0 ||
            !double.IsFinite(xMin) || !double.IsFinite(xMax) ||
            !double.IsFinite(yMin) || !double.IsFinite(yMax))
            return 0;

        double loX = Math.Min(xMin, xMax), hiX = Math.Max(xMin, xMax);
        double loY = Math.Min(yMin, yMax), hiY = Math.Max(yMin, yMax);
        double padX = Math.Max(1e-9, (hiX - loX) * 0.05);
        double padY = Math.Max(1e-9, (hiY - loY) * 0.05);
        loX -= padX; hiX += padX; loY -= padY; hiY += padY;

        int written = 0, lastAppended = -2;
        bool needGap = false;

        for (int i = 0; i < n && written < destinationIndices.Length; i++)
        {
            double x = xs[i], y = ys[i];
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                if (written > 0 && destinationIndices[written - 1] != GapSentinel) needGap = true;
                lastAppended = -2;
                continue;
            }

            bool curInside = x >= loX && x <= hiX && y >= loY && y <= hiY;
            bool segPrev = !curInside && i > 0 && double.IsFinite(xs[i - 1]) && double.IsFinite(ys[i - 1]) &&
                           SegmentBoxIntersects(xs[i - 1], ys[i - 1], x, y, loX, hiX, loY, hiY);
            bool segNext = !curInside && !segPrev && i + 1 < n && double.IsFinite(xs[i + 1]) && double.IsFinite(ys[i + 1]) &&
                           SegmentBoxIntersects(x, y, xs[i + 1], ys[i + 1], loX, hiX, loY, hiY);

            if (curInside || segPrev || segNext)
            {
                if (needGap)
                {
                    destinationIndices[written++] = GapSentinel;
                    needGap = false;
                    if (written >= destinationIndices.Length) break;
                }
                if (i > 0 && lastAppended != i - 1 && double.IsFinite(xs[i - 1]) && double.IsFinite(ys[i - 1]) &&
                    SegmentBoxIntersects(xs[i - 1], ys[i - 1], x, y, loX, hiX, loY, hiY))
                {
                    if (written > 0 && destinationIndices[written - 1] != GapSentinel && lastAppended >= 0)
                    {
                        destinationIndices[written++] = GapSentinel;
                        if (written >= destinationIndices.Length) break;
                    }
                    destinationIndices[written++] = i - 1;
                    if (written >= destinationIndices.Length) break;
                }
                destinationIndices[written++] = i;
                lastAppended = i;
            }
            else if (written > 0 && destinationIndices[written - 1] != GapSentinel) needGap = true;
        }

        return TrimTrailingGap(destinationIndices, written);
    }

    public static (double[] Xs, double[] Ys) DecimateLttb(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, int threshold)
    {
        int n = Math.Min(xs.Length, ys.Length);
        if (n == 0) return ([], []);
        int cap = Math.Min(n * 2, Math.Max(4, threshold + 64));
        int[] rented = ArrayPool<int>.Shared.Rent(cap);
        try
        {
            int count = DecimateLttbIndices(xs, ys, 0, n, threshold, rented.AsSpan(0, cap));
            if (count <= 0) return ([], []);
            double[] outX = GC.AllocateUninitializedArray<double>(count);
            double[] outY = GC.AllocateUninitializedArray<double>(count);
            for (int i = 0; i < count; i++)
            {
                int idx = rented[i];
                outX[i] = idx == GapSentinel ? double.NaN : xs[idx];
                outY[i] = idx == GapSentinel ? double.NaN : ys[idx];
            }
            return (outX, outY);
        }
        finally { ArrayPool<int>.Shared.Return(rented); }
    }

    internal static int LowerBound(ReadOnlySpan<double> xs, double value)
    {
        int lo = 0, hi = xs.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (xs[mid] < value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    internal static int UpperBound(ReadOnlySpan<double> xs, double value)
    {
        int lo = 0, hi = xs.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (xs[mid] <= value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static bool SegmentBoxIntersects(double x0, double y0, double x1, double y1, double loX, double hiX, double loY, double hiY)
        => Math.Max(x0, x1) >= loX && Math.Min(x0, x1) <= hiX && Math.Max(y0, y1) >= loY && Math.Min(y0, y1) <= hiY;

    private static int TrimTrailingGap(Span<int> indices, int count)
    {
        while (count > 0 && indices[count - 1] == GapSentinel) count--;
        return count;
    }

    private struct LttbRunBudgetAllocator
    {
        private readonly int _minPerRun;
        private int _remainingRuns;
        private int _remainingReserved;
        private int _remainingBudget;
        private int _remainingExcessFinite;

        public LttbRunBudgetAllocator(int totalFinite, int runCount, int sumMin2, int sumMin3, int target, int dstLength)
        {
            int gapBudget = Math.Max(0, runCount - 1);
            int availForPoints = Math.Max(0, dstLength - gapBudget);
            if (availForPoints <= 0) _remainingBudget = Math.Max(1, (dstLength + 1) / 2);
            else
            {
                int desiredWithinTarget = target - gapBudget;
                _remainingBudget = desiredWithinTarget >= runCount
                    ? Math.Min(desiredWithinTarget, availForPoints)
                    : Math.Min(Math.Max(runCount, desiredWithinTarget), availForPoints);
            }

            if (_remainingBudget >= sumMin3) { _minPerRun = 3; _remainingReserved = sumMin3; }
            else if (_remainingBudget >= sumMin2) { _minPerRun = 2; _remainingReserved = sumMin2; }
            else { _minPerRun = 1; _remainingReserved = runCount; }

            _remainingRuns = runCount;
            _remainingExcessFinite = Math.Max(0, totalFinite - _remainingReserved);
        }

        public int NextRunTarget(int runLen, int remainingDstSpace)
        {
            int thisMin = Math.Min(runLen, _minPerRun);
            _remainingReserved = Math.Max(0, _remainingReserved - thisMin);
            _remainingRuns = Math.Max(0, _remainingRuns - 1);
            int thisExcessFinite = Math.Max(0, runLen - thisMin);

            int extraBudget = Math.Max(0, _remainingBudget - thisMin - _remainingReserved);
            int thisExtra;
            if (_remainingRuns == 0) thisExtra = Math.Min(thisExcessFinite, extraBudget);
            else if (_remainingExcessFinite > 0 && thisExcessFinite > 0 && extraBudget > 0)
                thisExtra = Math.Clamp((int)Math.Round(extraBudget * (thisExcessFinite / (double)_remainingExcessFinite)), 0, Math.Min(thisExcessFinite, extraBudget));
            else thisExtra = 0;

            int desired = Math.Min(runLen, thisMin + thisExtra);
            int maxPhysical = Math.Max(1, remainingDstSpace - (_remainingRuns + _remainingReserved));
            _remainingExcessFinite = Math.Max(0, _remainingExcessFinite - thisExcessFinite);
            return Math.Clamp(desired, 1, Math.Min(remainingDstSpace, maxPhysical));
        }

        public void CommitEmitted(int emitted) => _remainingBudget = Math.Max(0, _remainingBudget - emitted);
    }
}
