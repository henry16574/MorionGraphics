using System.Runtime.CompilerServices;

namespace Morion.Graphics.Charts.Core;

public static partial class PlotDecimation
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecimateContiguousFiniteLttb(
        ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, int start, int len, int target, Span<int> dst)
    {
        int cap = Math.Min(target, dst.Length);
        if (len <= 0 || cap <= 0) return 0;
        if (len <= cap || cap < 3)
        {
            int take = Math.Min(len, cap);
            if (take == len) { for (int i = 0; i < len; i++) dst[i] = start + i; return len; }
            dst[0] = start;
            if (take >= 2) dst[take - 1] = start + len - 1;
            return take;
        }

        int endLimit = start + len, lastValid = endLimit - 1, outPos = 1, a = start;
        dst[0] = start;
        double every = (double)(len - 2) / (cap - 2);
        int curBoundary = start + 1, nextBoundary = start + (int)Math.Floor(every) + 1;

        for (int i = 0; i < cap - 2; i++)
        {
            int afterNextBoundary = start + (int)Math.Floor((i + 2) * every) + 1;
            int avgStart = Math.Min(lastValid, nextBoundary);
            int avgEnd = Math.Max(Math.Min(endLimit, avgStart + 1), Math.Min(endLimit, afterNextBoundary));

            double avgX = 0.0, avgY = 0.0;
            for (int k = avgStart; k < avgEnd; k++) { avgX += xs[k]; avgY += ys[k]; }
            double inv = 1.0 / (avgEnd - avgStart);
            avgX *= inv; avgY *= inv;

            int rangeOffs = Math.Min(endLimit - 2, curBoundary);
            int rangeTo = Math.Max(rangeOffs + 1, Math.Min(lastValid, nextBoundary));
            double ax = xs[a], ay = ys[a], dxA = ax - avgX, dyA = avgY - ay, maxArea = -1.0;
            int bestIdx = rangeOffs;
            for (int j = rangeOffs; j < rangeTo; j++)
            {
                double area = Math.Abs((dxA * (ys[j] - ay)) - ((ax - xs[j]) * dyA));
                if (area > maxArea) { maxArea = area; bestIdx = j; }
            }
            dst[outPos++] = bestIdx;
            a = bestIdx;
            curBoundary = nextBoundary;
            nextBoundary = afterNextBoundary;
        }

        dst[outPos++] = lastValid;
        return outPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecimateContiguousUniformLttb(
        ReadOnlySpan<double> ys, double xOffset, double xStep, int start, int len, int target, Span<int> dst)
    {
        int cap = Math.Min(target, dst.Length);
        if (len <= 0 || cap <= 0) return 0;
        if (len <= cap || cap < 3)
        {
            int take = Math.Min(len, cap);
            if (take == len) { for (int i = 0; i < len; i++) dst[i] = start + i; return len; }
            dst[0] = start;
            if (take >= 2) dst[take - 1] = start + len - 1;
            return take;
        }

        int endLimit = start + len, lastValid = endLimit - 1, outPos = 1, a = start;
        dst[0] = start;
        double every = (double)(len - 2) / (cap - 2);
        int curBoundary = start + 1, nextBoundary = start + (int)Math.Floor(every) + 1;

        for (int i = 0; i < cap - 2; i++)
        {
            int afterNextBoundary = start + (int)Math.Floor((i + 2) * every) + 1;
            int avgStart = Math.Min(lastValid, nextBoundary);
            int avgEnd = Math.Max(Math.Min(endLimit, avgStart + 1), Math.Min(endLimit, afterNextBoundary));

            double avgX = xOffset + (((avgStart + avgEnd - 1) * 0.5) * xStep), avgY = 0.0;
            for (int k = avgStart; k < avgEnd; k++) avgY += ys[k];
            avgY /= (avgEnd - avgStart);

            int rangeOffs = Math.Min(endLimit - 2, curBoundary);
            int rangeTo = Math.Max(rangeOffs + 1, Math.Min(lastValid, nextBoundary));
            double ax = xOffset + (a * xStep), ay = ys[a], dxA = ax - avgX, dyA = avgY - ay, maxArea = -1.0;
            int bestIdx = rangeOffs;
            for (int j = rangeOffs; j < rangeTo; j++)
            {
                double area = Math.Abs((dxA * (ys[j] - ay)) - ((ax - (xOffset + (j * xStep))) * dyA));
                if (area > maxArea) { maxArea = area; bestIdx = j; }
            }
            dst[outPos++] = bestIdx;
            a = bestIdx;
            curBoundary = nextBoundary;
            nextBoundary = afterNextBoundary;
        }

        dst[outPos++] = lastValid;
        return outPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecimateContiguousBandLttb(
        ReadOnlySpan<double> xs, ReadOnlySpan<double> y1, ReadOnlySpan<double> y2, int start, int len, int target, Span<int> dst)
    {
        int cap = Math.Min(target, dst.Length);
        if (len <= 0 || cap <= 0) return 0;
        if (len <= cap || cap < 3)
        {
            int take = Math.Min(len, cap);
            if (take == len) { for (int i = 0; i < len; i++) dst[i] = start + i; return len; }
            dst[0] = start;
            if (take >= 2) dst[take - 1] = start + len - 1;
            return take;
        }

        int endLimit = start + len, lastValid = endLimit - 1, outPos = 1, a = start;
        dst[0] = start;
        double every = (double)(len - 2) / (cap - 2);
        int curBoundary = start + 1, nextBoundary = start + (int)Math.Floor(every) + 1;

        for (int i = 0; i < cap - 2; i++)
        {
            int afterNextBoundary = start + (int)Math.Floor((i + 2) * every) + 1;
            int avgStart = Math.Min(lastValid, nextBoundary);
            int avgEnd = Math.Max(Math.Min(endLimit, avgStart + 1), Math.Min(endLimit, afterNextBoundary));

            double avgX = 0.0, avgY1 = 0.0, avgY2 = 0.0;
            for (int k = avgStart; k < avgEnd; k++) { avgX += xs[k]; avgY1 += y1[k]; avgY2 += y2[k]; }
            double inv = 1.0 / (avgEnd - avgStart);
            avgX *= inv; avgY1 *= inv; avgY2 *= inv;

            int rangeOffs = Math.Min(endLimit - 2, curBoundary);
            int rangeTo = Math.Max(rangeOffs + 1, Math.Min(lastValid, nextBoundary));
            double ax = xs[a], ay1 = y1[a], ay2 = y2[a];
            double dxA = ax - avgX, dyA1 = avgY1 - ay1, dyA2 = avgY2 - ay2, maxScore = -1.0;
            int bestIdx = rangeOffs;
            for (int j = rangeOffs; j < rangeTo; j++)
            {
                double dxJ = ax - xs[j];
                double score = Math.Abs((dxA * (y1[j] - ay1)) - (dxJ * dyA1)) + Math.Abs((dxA * (y2[j] - ay2)) - (dxJ * dyA2));
                if (score > maxScore) { maxScore = score; bestIdx = j; }
            }
            dst[outPos++] = bestIdx;
            a = bestIdx;
            curBoundary = nextBoundary;
            nextBoundary = afterNextBoundary;
        }

        dst[outPos++] = lastValid;
        return outPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecimateIndexedRunCore(
        ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, ReadOnlySpan<int> run, int target, Span<int> dst)
    {
        int len = run.Length, cap = Math.Min(target, dst.Length);
        if (len <= 0 || cap <= 0) return 0;
        if (len <= cap || cap < 3)
        {
            int take = Math.Min(len, cap);
            if (take == len) { run.CopyTo(dst); return len; }
            dst[0] = run[0];
            if (take >= 2) dst[take - 1] = run[len - 1];
            return take;
        }

        dst[0] = run[0];
        int outPos = 1, a = run[0];
        double every = (double)(len - 2) / (cap - 2);
        int curBoundary = 1, nextBoundary = (int)Math.Floor(every) + 1;

        for (int i = 0; i < cap - 2; i++)
        {
            int afterNextBoundary = (int)Math.Floor((i + 2) * every) + 1;
            int avgStart = Math.Min(len - 1, nextBoundary);
            int avgEnd = Math.Max(Math.Min(len, avgStart + 1), Math.Min(len, afterNextBoundary));

            double avgX = 0.0, avgY = 0.0;
            for (int k = avgStart; k < avgEnd; k++) { int rk = run[k]; avgX += xs[rk]; avgY += ys[rk]; }
            double inv = 1.0 / (avgEnd - avgStart);
            avgX *= inv; avgY *= inv;

            int rangeOffs = Math.Min(len - 2, curBoundary);
            int rangeTo = Math.Max(rangeOffs + 1, Math.Min(len - 1, nextBoundary));
            double ax = xs[a], ay = ys[a], dxA = ax - avgX, dyA = avgY - ay, maxArea = -1.0;
            int bestIdx = run[rangeOffs];
            for (int j = rangeOffs; j < rangeTo; j++)
            {
                int rj = run[j];
                double area = Math.Abs((dxA * (ys[rj] - ay)) - ((ax - xs[rj]) * dyA));
                if (area > maxArea) { maxArea = area; bestIdx = rj; }
            }
            dst[outPos++] = bestIdx;
            a = bestIdx;
            curBoundary = nextBoundary;
            nextBoundary = afterNextBoundary;
        }

        dst[outPos++] = run[len - 1];
        return outPos;
    }
}
