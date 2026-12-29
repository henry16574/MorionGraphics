namespace Morion.Graphics.Charts.Core;

public static partial class PlotDecimation
{
    public static int DecimateLttbIndices(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys,
        int startIndex,
        int count,
        int threshold,
        Span<int> destinationIndices)
    {
        int maxN = Math.Min(xs.Length, ys.Length);
        if (count <= 0 || startIndex < 0 || startIndex >= maxN || destinationIndices.Length == 0) return 0;

        int end = Math.Min(maxN, startIndex + count);
        int effectiveCount = end - startIndex;
        int target = Math.Clamp(threshold, 3, Math.Min(destinationIndices.Length, Math.Max(3, effectiveCount)));

        CountFiniteRunsXY(xs, ys, startIndex, end, out int totalFinite, out int runCount, out int sumMin2, out int sumMin3);
        if (totalFinite == 0) return 0;
        if (runCount == 1 && totalFinite == effectiveCount && totalFinite > target)
            return DecimateContiguousFiniteLttb(xs, ys, startIndex, effectiveCount, target, destinationIndices);

        int written = 0;
        if (totalFinite <= target && totalFinite + Math.Max(0, runCount - 1) <= destinationIndices.Length)
        {
            bool prevFinite = false;
            for (int i = startIndex; i < end && written < destinationIndices.Length; i++)
            {
                if (double.IsFinite(xs[i]) && double.IsFinite(ys[i])) { destinationIndices[written++] = i; prevFinite = true; }
                else if (prevFinite && written < destinationIndices.Length) { destinationIndices[written++] = GapSentinel; prevFinite = false; }
            }
            return TrimTrailingGap(destinationIndices, written);
        }

        var allocator = new LttbRunBudgetAllocator(totalFinite, runCount, sumMin2, sumMin3, target, destinationIndices.Length);
        int cursor = startIndex;
        while (cursor < end && written < destinationIndices.Length)
        {
            while (cursor < end && (!double.IsFinite(xs[cursor]) || !double.IsFinite(ys[cursor]))) cursor++;
            if (cursor >= end) break;
            int runStart = cursor;
            while (cursor < end && double.IsFinite(xs[cursor]) && double.IsFinite(ys[cursor])) cursor++;
            if (written > 0 && destinationIndices[written - 1] != GapSentinel)
            {
                if (written + 2 > destinationIndices.Length) break;
                destinationIndices[written++] = GapSentinel;
            }
            int remaining = destinationIndices.Length - written;
            if (remaining <= 0) break;
            int runTarget = allocator.NextRunTarget(cursor - runStart, remaining);
            int emitted = DecimateContiguousFiniteLttb(xs, ys, runStart, cursor - runStart, runTarget, destinationIndices[written..]);
            written += emitted;
            allocator.CommitEmitted(emitted);
        }
        return TrimTrailingGap(destinationIndices, written);
    }

    public static int DecimateLttbUniformIndices(
        ReadOnlySpan<double> ys,
        double xOffset,
        double xStep,
        int startIndex,
        int count,
        int threshold,
        Span<int> destinationIndices)
    {
        if (count <= 0 || startIndex < 0 || startIndex >= ys.Length || destinationIndices.Length == 0) return 0;

        int end = Math.Min(ys.Length, startIndex + count);
        int effectiveCount = end - startIndex;
        int target = Math.Clamp(threshold, 3, Math.Min(destinationIndices.Length, Math.Max(3, effectiveCount)));

        int totalFinite = 0, runCount = 0, sumMin2 = 0, sumMin3 = 0, curRunLen = 0;
        for (int i = startIndex; i < end; i++)
        {
            if (double.IsFinite(ys[i])) { totalFinite++; if (++curRunLen == 1) runCount++; }
            else if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); curRunLen = 0; }
        }
        if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); }
        if (totalFinite == 0) return 0;

        if (runCount == 1 && totalFinite == effectiveCount && totalFinite > target)
            return DecimateContiguousUniformLttb(ys, xOffset, xStep, startIndex, effectiveCount, target, destinationIndices);

        int written = 0;
        if (totalFinite <= target && totalFinite + Math.Max(0, runCount - 1) <= destinationIndices.Length)
        {
            bool prevFinite = false;
            for (int i = startIndex; i < end && written < destinationIndices.Length; i++)
            {
                if (double.IsFinite(ys[i])) { destinationIndices[written++] = i; prevFinite = true; }
                else if (prevFinite && written < destinationIndices.Length) { destinationIndices[written++] = GapSentinel; prevFinite = false; }
            }
            return TrimTrailingGap(destinationIndices, written);
        }

        var allocator = new LttbRunBudgetAllocator(totalFinite, runCount, sumMin2, sumMin3, target, destinationIndices.Length);
        int cursor = startIndex;
        while (cursor < end && written < destinationIndices.Length)
        {
            while (cursor < end && !double.IsFinite(ys[cursor])) cursor++;
            if (cursor >= end) break;
            int runStart = cursor;
            while (cursor < end && double.IsFinite(ys[cursor])) cursor++;
            if (written > 0 && destinationIndices[written - 1] != GapSentinel)
            {
                if (written + 2 > destinationIndices.Length) break;
                destinationIndices[written++] = GapSentinel;
            }
            int remaining = destinationIndices.Length - written;
            if (remaining <= 0) break;
            int runTarget = allocator.NextRunTarget(cursor - runStart, remaining);
            int emitted = DecimateContiguousUniformLttb(ys, xOffset, xStep, runStart, cursor - runStart, runTarget, destinationIndices[written..]);
            written += emitted;
            allocator.CommitEmitted(emitted);
        }
        return TrimTrailingGap(destinationIndices, written);
    }

    public static int DecimateBandIndices(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> y1,
        ReadOnlySpan<double> y2,
        int startIndex,
        int count,
        int threshold,
        Span<int> destinationIndices)
    {
        int maxN = Math.Min(xs.Length, Math.Min(y1.Length, y2.Length));
        if (count <= 0 || startIndex < 0 || startIndex >= maxN || destinationIndices.Length == 0) return 0;

        int end = Math.Min(maxN, startIndex + count);
        int effectiveCount = end - startIndex;
        int target = Math.Clamp(threshold, 3, Math.Min(destinationIndices.Length, Math.Max(3, effectiveCount)));

        int totalFinite = 0, runCount = 0, sumMin2 = 0, sumMin3 = 0, curRunLen = 0;
        for (int i = startIndex; i < end; i++)
        {
            if (double.IsFinite(xs[i]) && double.IsFinite(y1[i]) && double.IsFinite(y2[i])) { totalFinite++; if (++curRunLen == 1) runCount++; }
            else if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); curRunLen = 0; }
        }
        if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); }
        if (totalFinite == 0) return 0;

        if (runCount == 1 && totalFinite == effectiveCount && totalFinite > target)
            return DecimateContiguousBandLttb(xs, y1, y2, startIndex, effectiveCount, target, destinationIndices);

        int written = 0;
        if (totalFinite <= target && totalFinite + Math.Max(0, runCount - 1) <= destinationIndices.Length)
        {
            bool prevFinite = false;
            for (int i = startIndex; i < end && written < destinationIndices.Length; i++)
            {
                if (double.IsFinite(xs[i]) && double.IsFinite(y1[i]) && double.IsFinite(y2[i])) { destinationIndices[written++] = i; prevFinite = true; }
                else if (prevFinite && written < destinationIndices.Length) { destinationIndices[written++] = GapSentinel; prevFinite = false; }
            }
            return TrimTrailingGap(destinationIndices, written);
        }

        var allocator = new LttbRunBudgetAllocator(totalFinite, runCount, sumMin2, sumMin3, target, destinationIndices.Length);
        int cursor = startIndex;
        while (cursor < end && written < destinationIndices.Length)
        {
            while (cursor < end && (!double.IsFinite(xs[cursor]) || !double.IsFinite(y1[cursor]) || !double.IsFinite(y2[cursor]))) cursor++;
            if (cursor >= end) break;
            int runStart = cursor;
            while (cursor < end && double.IsFinite(xs[cursor]) && double.IsFinite(y1[cursor]) && double.IsFinite(y2[cursor])) cursor++;
            if (written > 0 && destinationIndices[written - 1] != GapSentinel)
            {
                if (written + 2 > destinationIndices.Length) break;
                destinationIndices[written++] = GapSentinel;
            }
            int remaining = destinationIndices.Length - written;
            if (remaining <= 0) break;
            int runTarget = allocator.NextRunTarget(cursor - runStart, remaining);
            int emitted = DecimateContiguousBandLttb(xs, y1, y2, runStart, cursor - runStart, runTarget, destinationIndices[written..]);
            written += emitted;
            allocator.CommitEmitted(emitted);
        }
        return TrimTrailingGap(destinationIndices, written);
    }

    internal static int DecimateIndexedRunsLttb(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys,
        ReadOnlySpan<int> sourceIndices,
        int threshold,
        Span<int> destinationIndices)
    {
        if (sourceIndices.Length == 0 || destinationIndices.Length == 0) return 0;

        int totalPoints = 0, runCount = 0, sumMin2 = 0, sumMin3 = 0, curRunLen = 0;
        for (int i = 0; i < sourceIndices.Length; i++)
        {
            if (sourceIndices[i] >= 0) { totalPoints++; if (++curRunLen == 1) runCount++; }
            else if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); curRunLen = 0; }
        }
        if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); }
        if (totalPoints == 0) return 0;

        int target = Math.Clamp(threshold, 3, Math.Min(destinationIndices.Length, Math.Max(3, totalPoints)));
        if (sourceIndices.Length <= target && sourceIndices.Length <= destinationIndices.Length)
        {
            sourceIndices.CopyTo(destinationIndices);
            return TrimTrailingGap(destinationIndices, sourceIndices.Length);
        }

        var allocator = new LttbRunBudgetAllocator(totalPoints, runCount, sumMin2, sumMin3, target, destinationIndices.Length);
        int written = 0, cursor = 0;
        while (cursor < sourceIndices.Length && written < destinationIndices.Length)
        {
            while (cursor < sourceIndices.Length && sourceIndices[cursor] < 0) cursor++;
            if (cursor >= sourceIndices.Length) break;
            int runStart = cursor;
            while (cursor < sourceIndices.Length && sourceIndices[cursor] >= 0) cursor++;
            if (written > 0 && destinationIndices[written - 1] != GapSentinel)
            {
                if (written + 2 > destinationIndices.Length) break;
                destinationIndices[written++] = GapSentinel;
            }
            int remaining = destinationIndices.Length - written;
            if (remaining <= 0) break;
            int runTarget = allocator.NextRunTarget(cursor - runStart, remaining);
            int emitted = DecimateIndexedRunCore(xs, ys, sourceIndices.Slice(runStart, cursor - runStart), runTarget, destinationIndices[written..]);
            written += emitted;
            allocator.CommitEmitted(emitted);
        }
        return TrimTrailingGap(destinationIndices, written);
    }

    private static void CountFiniteRunsXY(
        ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, int startIndex, int end,
        out int totalFinite, out int runCount, out int sumMin2, out int sumMin3)
    {
        totalFinite = 0; runCount = 0; sumMin2 = 0; sumMin3 = 0;
        int curRunLen = 0;
        for (int i = startIndex; i < end; i++)
        {
            if (double.IsFinite(xs[i]) && double.IsFinite(ys[i])) { totalFinite++; if (++curRunLen == 1) runCount++; }
            else if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); curRunLen = 0; }
        }
        if (curRunLen > 0) { sumMin2 += Math.Min(curRunLen, 2); sumMin3 += Math.Min(curRunLen, 3); }
    }
}
