using System.Buffers;

namespace Morion.Graphics.Charts.Statistics;

/// <summary>箱形圖五數統計與離群值摘要。</summary>
public sealed record BoxSummary(
    double Min,
    double Q1,
    double Median,
    double Q3,
    double Max,
    double WhiskerLow,
    double WhiskerHigh,
    double Mean,
    double[] Outliers)
{
    public bool IsValid =>
        double.IsFinite(Min) && double.IsFinite(Q1) && double.IsFinite(Median) &&
        double.IsFinite(Q3) && double.IsFinite(Max);
}

/// <summary>矩陣樹圖單一項目的佈局結果矩形與原始索引。</summary>
public readonly record struct TreemapLayoutRect(int SourceIndex, RectF Bounds, double Value);

/// <summary>純託管統計演算法集合：直方分箱、五數箱形摘要、高斯核密度估計 (KDE) 與 Squarified Treemap 佈局。</summary>
public static class ChartStatistics
{
    public static (double[] BinCenters, double[] Counts, double BinWidth) ComputeHistogram(
        ReadOnlySpan<double> values,
        int binCount = 20,
        bool normalizeDensity = false)
    {
        int bins = Math.Clamp(binCount, 2, 512);
        double[] centers = new double[bins];
        double[] counts = new double[bins];
        if (values.Length == 0)
        {
            for (int b = 0; b < bins; b++) centers[b] = b + 0.5;
            return (centers, counts, 1.0);
        }

        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        int finiteCount = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v)) continue;
            if (v < min) min = v;
            if (v > max) max = v;
            finiteCount++;
        }

        if (finiteCount == 0 || !double.IsFinite(min) || !double.IsFinite(max))
        {
            for (int b = 0; b < bins; b++) centers[b] = b + 0.5;
            return (centers, counts, 1.0);
        }

        double span = max - min;
        if (!double.IsFinite(span) || Math.Abs(span) < 1e-12)
        {
            min -= 0.5;
            max += 0.5;
            span = max - min;
        }

        double binWidth = span / bins;
        if (!double.IsFinite(binWidth) || binWidth <= 0.0) binWidth = 1.0;
        for (int b = 0; b < bins; b++) centers[b] = min + ((b + 0.5) * binWidth);

        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v)) continue;
            double rawIdx = (v - min) / binWidth;
            if (!double.IsFinite(rawIdx)) continue;
            int idx = Math.Clamp((int)Math.Floor(rawIdx), 0, bins - 1);
            counts[idx] += 1.0;
        }

        if (normalizeDensity && finiteCount > 0)
        {
            double invArea = 1.0 / (finiteCount * binWidth);
            for (int b = 0; b < bins; b++) counts[b] *= invArea;
        }

        return (centers, counts, binWidth);
    }

    public static BoxSummary ComputeBoxSummary(ReadOnlySpan<double> values)
    {
        if (values.IsEmpty)
            return new BoxSummary(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, []);

        double[] rented = ArrayPool<double>.Shared.Rent(values.Length);
        try
        {
            int n = 0;
            double sum = 0.0;
            for (int i = 0; i < values.Length; i++)
            {
                double v = values[i];
                if (!double.IsFinite(v)) continue;
                rented[n++] = v;
                sum += v;
            }
            if (n == 0)
                return new BoxSummary(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, []);

            Span<double> sorted = rented.AsSpan(0, n);
            sorted.Sort();

            double min = sorted[0];
            double max = sorted[n - 1];
            double q1 = Percentile(sorted, 0.25);
            double med = Percentile(sorted, 0.50);
            double q3 = Percentile(sorted, 0.75);
            double iqr = Math.Max(0.0, q3 - q1);
            double lowFence = q1 - (1.5 * iqr);
            double highFence = q3 + (1.5 * iqr);
            double wLow = max;
            double wHigh = min;
            int outlierCount = 0;

            for (int i = 0; i < n; i++)
            {
                double v = sorted[i];
                if (v < lowFence || v > highFence)
                {
                    outlierCount++;
                }
                else
                {
                    if (v < wLow) wLow = v;
                    if (v > wHigh) wHigh = v;
                }
            }
            if (wLow > wHigh) { wLow = min; wHigh = max; }

            double[] outliers = outlierCount == 0 ? [] : new double[outlierCount];
            if (outlierCount > 0)
            {
                int o = 0;
                for (int i = 0; i < n; i++)
                {
                    double v = sorted[i];
                    if (v < lowFence || v > highFence) outliers[o++] = v;
                }
            }

            return new BoxSummary(min, q1, med, q3, max, wLow, wHigh, sum / n, outliers);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    public static (double[] Positions, double[] Densities) ComputeGaussianKde(
        ReadOnlySpan<double> values,
        int sampleCount = 64,
        double bandwidth = 0.0)
    {
        int m = Math.Clamp(sampleCount, 8, 512);
        if (values.IsEmpty) return ([], []);

        double[] rented = ArrayPool<double>.Shared.Rent(values.Length);
        try
        {
            int n = 0;
            double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0.0;
            for (int i = 0; i < values.Length; i++)
            {
                double v = values[i];
                if (!double.IsFinite(v)) continue;
                rented[n++] = v;
                sum += v;
                if (v < min) min = v;
                if (v > max) max = v;
            }
            if (n == 0) return ([], []);

            double mean = sum / n;
            double var = 0.0;
            for (int i = 0; i < n; i++)
            {
                double d = rented[i] - mean;
                var += d * d;
            }
            double stdDev = n > 1 ? Math.Sqrt(var / (n - 1)) : 0.0;
            double bw = double.IsFinite(bandwidth) && bandwidth > 1e-12
                ? bandwidth
                : (stdDev > 1e-12 ? 1.06 * stdDev * Math.Pow(n, -0.2) : Math.Max(0.25, Math.Abs(max - min) * 0.1 + 0.1));

            double lo = min - (bw * 1.5);
            double hi = max + (bw * 1.5);
            if (hi - lo < 1e-12) { lo -= 1.0; hi += 1.0; }

            double[] positions = GC.AllocateUninitializedArray<double>(m);
            double[] densities = GC.AllocateUninitializedArray<double>(m);
            double norm = 1.0 / (n * bw * Math.Sqrt(2.0 * Math.PI));
            double invBw = 1.0 / bw;
            double step = (hi - lo) / (m - 1);

            for (int k = 0; k < m; k++)
            {
                double x = lo + (k * step);
                positions[k] = x;
                double acc = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double u = (x - rented[i]) * invBw;
                    acc += Math.Exp(-0.5 * u * u);
                }
                densities[k] = acc * norm;
            }
            return (positions, densities);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    public static TreemapLayoutRect[] ComputeSquarifiedTreemap(ReadOnlySpan<double> values, RectF bounds)
    {
        if (values.IsEmpty || bounds.IsEmpty) return [];

        int[] order = new int[values.Length];
        int validCount = 0;
        double total = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v) || v <= 0.0) continue;
            order[validCount++] = i;
            total += v;
        }
        if (validCount == 0 || total <= 1e-12) return [];

        // Deterministic descending sort without closure capture on values ref span.
        for (int i = 1; i < validCount; i++)
        {
            int keyIdx = order[i];
            double keyVal = values[keyIdx];
            int j = i - 1;
            while (j >= 0 && values[order[j]] < keyVal)
            {
                order[j + 1] = order[j];
                j--;
            }
            order[j + 1] = keyIdx;
        }

        var result = new TreemapLayoutRect[validCount];
        float x = bounds.X, y = bounds.Y, w = bounds.Width, h = bounds.Height;
        double remainingTotal = total;
        int cursor = 0;

        while (cursor < validCount && w > 0.01f && h > 0.01f)
        {
            bool horizontalRow = w >= h;
            double side = horizontalRow ? h : w;
            double rowSum = 0.0;
            int rowEnd = cursor;
            double bestWorst = double.PositiveInfinity;

            while (rowEnd < validCount)
            {
                double val = values[order[rowEnd]];
                double candSum = rowSum + val;
                double worst = ComputeWorstAspect(values, order.AsSpan(cursor, (rowEnd - cursor) + 1), candSum, side, remainingTotal, w * h);
                if (rowEnd > cursor && worst > bestWorst) break;
                bestWorst = worst;
                rowSum = candSum;
                rowEnd++;
            }

            double rowFrac = Math.Clamp(rowSum / Math.Max(1e-12, remainingTotal), 0.0, 1.0);
            if (horizontalRow)
            {
                float stripW = (float)(w * rowFrac);
                float cy = y;
                for (int k = cursor; k < rowEnd; k++)
                {
                    int srcIdx = order[k];
                    double v = values[srcIdx];
                    float itemH = (k == rowEnd - 1) ? Math.Max(0f, (y + h) - cy) : (float)(h * (v / Math.Max(1e-12, rowSum)));
                    result[k] = new TreemapLayoutRect(srcIdx, new RectF(x, cy, Math.Max(0f, stripW), Math.Max(0f, itemH)), v);
                    cy += itemH;
                }
                x += stripW;
                w -= stripW;
            }
            else
            {
                float stripH = (float)(h * rowFrac);
                float cx = x;
                for (int k = cursor; k < rowEnd; k++)
                {
                    int srcIdx = order[k];
                    double v = values[srcIdx];
                    float itemW = (k == rowEnd - 1) ? Math.Max(0f, (x + w) - cx) : (float)(w * (v / Math.Max(1e-12, rowSum)));
                    result[k] = new TreemapLayoutRect(srcIdx, new RectF(cx, y, Math.Max(0f, itemW), Math.Max(0f, stripH)), v);
                    cx += itemW;
                }
                y += stripH;
                h -= stripH;
            }

            remainingTotal = Math.Max(0.0, remainingTotal - rowSum);
            cursor = rowEnd;
        }

        return result;
    }

    private static double ComputeWorstAspect(
        ReadOnlySpan<double> values,
        ReadOnlySpan<int> rowIndices,
        double rowSum,
        double sideLength,
        double remainingTotal,
        double remainingArea)
    {
        if (rowSum <= 1e-12 || sideLength <= 1e-12 || remainingTotal <= 1e-12 || remainingArea <= 1e-12)
            return double.PositiveInfinity;

        double scale = remainingArea / remainingTotal;
        double s2 = sideLength * sideLength;
        double rSumArea = rowSum * scale;
        double rSum2 = rSumArea * rSumArea;
        double maxArea = double.NegativeInfinity, minArea = double.PositiveInfinity;
        for (int i = 0; i < rowIndices.Length; i++)
        {
            double a = values[rowIndices[i]] * scale;
            if (a > maxArea) maxArea = a;
            if (a < minArea) minArea = a;
        }
        if (minArea <= 1e-12) return double.PositiveInfinity;
        return Math.Max((s2 * maxArea) / rSum2, rSum2 / (s2 * minArea));
    }

    private static double Percentile(ReadOnlySpan<double> sorted, double p)
    {
        if (sorted.IsEmpty) return double.NaN;
        if (sorted.Length == 1) return sorted[0];
        double idx = Math.Clamp(p, 0.0, 1.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = idx - lo;
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * frac);
    }
}
