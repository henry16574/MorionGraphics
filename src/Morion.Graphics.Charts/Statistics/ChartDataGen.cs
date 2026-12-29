namespace Morion.Graphics.Charts.Statistics;

/// <summary>100% 決定性科學／金融／統計資料生成器與迴歸／移動平均工具（嚴禁 <c>System.Random</c>）。</summary>
public static class ChartDataGen
{
    public static void ConsecutiveInto(Span<double> destination, double spacing = 1.0, double offset = 0.0)
    {
        for (int i = 0; i < destination.Length; i++) destination[i] = offset + (i * spacing);
    }

    public static double[] Consecutive(int count, double spacing = 1.0, double offset = 0.0)
    {
        if (count <= 0) return [];
        double[] data = GC.AllocateUninitializedArray<double>(count);
        ConsecutiveInto(data, spacing, offset);
        return data;
    }

    public static void SinInto(Span<double> destination, double oscillations = 1.0, double amplitude = 1.0, double offset = 0.0, double phase = 0.0)
    {
        if (destination.IsEmpty) return;
        double scale = (Math.PI * 2.0 * oscillations) / Math.Max(1, destination.Length - 1);
        for (int i = 0; i < destination.Length; i++) destination[i] = offset + (Math.Sin((i * scale) + phase) * amplitude);
    }

    public static double[] Sin(int count, double oscillations = 1.0, double amplitude = 1.0, double offset = 0.0, double phase = 0.0)
    {
        if (count <= 0) return [];
        double[] data = GC.AllocateUninitializedArray<double>(count);
        SinInto(data, oscillations, amplitude, offset, phase);
        return data;
    }

    public static void CosInto(Span<double> destination, double oscillations = 1.0, double amplitude = 1.0, double offset = 0.0, double phase = 0.0)
        => SinInto(destination, oscillations, amplitude, offset, phase + (Math.PI * 0.5));

    public static double[] Cos(int count, double oscillations = 1.0, double amplitude = 1.0, double offset = 0.0, double phase = 0.0)
        => Sin(count, oscillations, amplitude, offset, phase + (Math.PI * 0.5));

    public static void DampedSineInto(Span<double> destination, double oscillations = 6.0, double decay = 3.0)
    {
        if (destination.IsEmpty) return;
        double denom = Math.Max(1, destination.Length - 1);
        for (int i = 0; i < destination.Length; i++)
        {
            double t = i / denom;
            destination[i] = Math.Exp(-decay * t) * Math.Sin(t * Math.PI * 2.0 * oscillations);
        }
    }

    public static double[] DampedSine(int count, double oscillations = 6.0, double decay = 3.0)
    {
        if (count <= 0) return [];
        double[] data = GC.AllocateUninitializedArray<double>(count);
        DampedSineInto(data, oscillations, decay);
        return data;
    }

    public static void NoisySineInto(Span<double> destination, double oscillations = 3.0, double noiseAmplitude = 0.18, ulong seed = 42)
    {
        SinInto(destination, oscillations);
        ulong state = seed ^ 0x9E3779B97F4A7C15UL;
        for (int i = 0; i < destination.Length; i++)
        {
            double n = (NextUnitDouble(ref state) * 2.0) - 1.0;
            destination[i] += n * noiseAmplitude;
        }
    }

    public static double[] NoisySine(int count, double oscillations = 3.0, double noiseAmplitude = 0.18, ulong seed = 42)
    {
        if (count <= 0) return [];
        double[] ys = GC.AllocateUninitializedArray<double>(count);
        NoisySineInto(ys, oscillations, noiseAmplitude, seed);
        return ys;
    }

    public static void RandomWalkInto(Span<double> destination, double start = 100.0, double stepScale = 1.0, ulong seed = 42)
    {
        double v = start;
        ulong state = seed ^ 0xBF58476D1CE4E5B9UL;
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = v;
            v += ((NextUnitDouble(ref state) * 2.0) - 1.0) * stepScale;
        }
    }

    public static double[] RandomWalk(int count, double start = 100.0, double stepScale = 1.0, ulong seed = 42)
    {
        if (count <= 0) return [];
        double[] ys = GC.AllocateUninitializedArray<double>(count);
        RandomWalkInto(ys, start, stepScale, seed);
        return ys;
    }

    public static IReadOnlyList<OhlcBar> GenerateOhlc(
        int count,
        double startPrice = 150.0,
        ulong seed = 1337,
        double startUnixSeconds = 1735689600.0,
        double barIntervalSeconds = 86400.0)
    {
        var bars = new List<OhlcBar>(Math.Max(0, count));
        double price = startPrice;
        ulong state = seed ^ 0x94D049BB133111EBUL;

        for (int i = 0; i < count; i++)
        {
            double open = price;
            double delta = ((NextUnitDouble(ref state) * 2.0) - 0.96) * 4.2;
            double close = Math.Max(5.0, open + delta);
            double wickUp = NextUnitDouble(ref state) * 3.1;
            double wickDown = NextUnitDouble(ref state) * 3.1;
            double high = Math.Max(open, close) + wickUp;
            double low = Math.Max(1.0, Math.Min(open, close) - wickDown);
            double pos = startUnixSeconds + (i * barIntervalSeconds);
            bars.Add(new OhlcBar(pos, open, high, low, close, barIntervalSeconds * 0.65));
            price = close;
        }

        return bars;
    }

    /// <summary>產生一維 Row-major 平坦化高斯雙峰熱圖陣列（WASM-AOT 友善）。</summary>
    public static double[] Gaussian2DFlat(int rows, int cols)
    {
        int r = Math.Max(2, rows);
        int c = Math.Max(2, cols);
        double[] grid = GC.AllocateUninitializedArray<double>(r * c);
        for (int y = 0; y < r; y++)
        {
            double ny = ((y / (double)(r - 1)) * 2.0) - 1.0;
            int rowOff = y * c;
            for (int x = 0; x < c; x++)
            {
                double nx = ((x / (double)(c - 1)) * 2.0) - 1.0;
                double p1 = Math.Exp(-(((nx + 0.35) * (nx + 0.35)) + ((ny - 0.25) * (ny - 0.25))) * 3.6);
                double p2 = 0.82 * Math.Exp(-(((nx - 0.42) * (nx - 0.42)) + ((ny + 0.32) * (ny + 0.32))) * 4.4);
                double wave = 0.14 * Math.Sin(nx * 5.0) * Math.Cos(ny * 4.0);
                grid[rowOff + x] = p1 + p2 + wave;
            }
        }
        return grid;
    }

    public static double[,] Gaussian2D(int rows, int cols)
    {
        int r = Math.Max(2, rows);
        int c = Math.Max(2, cols);
        double[] flat = Gaussian2DFlat(r, c);
        var grid = new double[r, c];
        for (int y = 0; y < r; y++)
        {
            int rowOff = y * c;
            for (int x = 0; x < c; x++) grid[y, x] = flat[rowOff + x];
        }
        return grid;
    }

    public static (double[] BinCenters, double[] Counts, double BinWidth) ComputeHistogram(
        ReadOnlySpan<double> values,
        int binCount = 20,
        bool normalizeDensity = false)
        => ChartStatistics.ComputeHistogram(values, binCount, normalizeDensity);

    public static BoxSummary ComputeBoxSummary(ReadOnlySpan<double> values)
        => ChartStatistics.ComputeBoxSummary(values);

    public static (double[] Positions, double[] Densities) ComputeGaussianKde(
        ReadOnlySpan<double> values,
        int sampleCount = 64,
        double bandwidth = 0.0)
        => ChartStatistics.ComputeGaussianKde(values, sampleCount, bandwidth);

    public static TreemapLayoutRect[] ComputeSquarifiedTreemap(
        ReadOnlySpan<double> values,
        RectF bounds)
        => ChartStatistics.ComputeSquarifiedTreemap(values, bounds);

    public static (double Slope, double Intercept, double RSquared) LinearRegression(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys)
    {
        int n = Math.Min(xs.Length, ys.Length);
        if (n == 0) return (0.0, 0.0, 0.0);

        double sumX = 0.0, sumY = 0.0, firstY = 0.0;
        int validCount = 0;
        for (int i = 0; i < n; i++)
        {
            double x = xs[i], y = ys[i];
            if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
            if (validCount == 0) firstY = y;
            sumX += x;
            sumY += y;
            validCount++;
        }

        if (validCount < 2) return (0.0, validCount == 1 ? firstY : 0.0, 0.0);
        double meanX = sumX / validCount, meanY = sumY / validCount;

        double ssxx = 0.0, ssxy = 0.0, ssyy = 0.0;
        for (int i = 0; i < n; i++)
        {
            double x = xs[i], y = ys[i];
            if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
            double dx = x - meanX;
            double dy = y - meanY;
            ssxx += dx * dx;
            ssxy += dx * dy;
            ssyy += dy * dy;
        }

        double slope = ssxx > 1e-15 ? ssxy / ssxx : 0.0;
        double intercept = meanY - (slope * meanX);
        double r2 = (ssxx > 1e-15 && ssyy > 1e-15) ? (ssxy * ssxy) / (ssxx * ssyy) : 1.0;
        return (slope, intercept, double.IsFinite(r2) ? Math.Clamp(r2, 0.0, 1.0) : 0.0);
    }

    public static int SimpleMovingAverageInto(ReadOnlySpan<double> values, int period, Span<double> destination)
    {
        int n = Math.Min(values.Length, destination.Length);
        if (n == 0) return 0;
        int p = Math.Clamp(period, 1, n);
        double windowSum = 0.0;
        int finiteInWindow = 0;

        for (int i = 0; i < n; i++)
        {
            double incoming = values[i];
            if (double.IsFinite(incoming)) { windowSum += incoming; finiteInWindow++; }
            if (i >= p)
            {
                double outgoing = values[i - p];
                if (double.IsFinite(outgoing)) { windowSum -= outgoing; finiteInWindow--; }
            }
            destination[i] = finiteInWindow > 0 ? windowSum / finiteInWindow : double.NaN;
        }
        return n;
    }

    public static double[] SimpleMovingAverage(ReadOnlySpan<double> values, int period)
    {
        if (values.Length == 0) return [];
        double[] sma = GC.AllocateUninitializedArray<double>(values.Length);
        SimpleMovingAverageInto(values, period, sma);
        return sma;
    }

    private static double NextUnitDouble(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        ulong z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }
}
