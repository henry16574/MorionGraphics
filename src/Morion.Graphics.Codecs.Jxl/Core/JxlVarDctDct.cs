using System.Buffers;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §G.3.2 VarDCT transform types (27 types, matching libjxl <c>AcStrategy::Type</c>).</summary>
internal enum JxlAcStrategyType : byte
{
    Dct8x8 = 0,
    Hornuss = 1,
    Dct2x2 = 2,
    Dct4x4 = 3,
    Dct16x16 = 4,
    Dct32x32 = 5,
    Dct16x8 = 6,
    Dct8x16 = 7,
    Dct32x8 = 8,
    Dct8x32 = 9,
    Dct32x16 = 10,
    Dct16x32 = 11,
    Dct4x8 = 12,
    Dct8x4 = 13,
    Afv0 = 14,
    Afv1 = 15,
    Afv2 = 16,
    Afv3 = 17,
    Dct64x64 = 18,
    Dct64x32 = 19,
    Dct32x64 = 20,
    Dct128x128 = 21,
    Dct128x64 = 22,
    Dct64x128 = 23,
    Dct256x256 = 24,
    Dct256x128 = 25,
    Dct128x256 = 26
}

internal static class JxlAcStrategyInfo
{
    public const int NumStrategies = 27;

    private static readonly byte[] CoveredBxLut =
    [
        1, 1, 1, 1, 2, 4, 1, 2, 1, 4, 2, 4, 1, 1, 1, 1, 1, 1, 8, 4, 8, 16, 8, 16, 32, 16, 32
    ];

    private static readonly byte[] CoveredByLut =
    [
        1, 1, 1, 1, 2, 4, 2, 1, 4, 1, 4, 2, 1, 1, 1, 1, 1, 1, 8, 8, 4, 16, 16, 8, 32, 32, 16
    ];

    private static readonly byte[] StrategyOrderLut =
    [
        0, 1, 1, 1, 2, 3, 4, 4, 5, 5, 6, 6, 1, 1, 1, 1, 1, 1, 7, 8, 8, 9, 10, 10, 11, 12, 12
    ];

    private static readonly JxlAcStrategyType[] OrderRepresentative =
    [
        JxlAcStrategyType.Dct8x8,
        JxlAcStrategyType.Hornuss,
        JxlAcStrategyType.Dct16x16,
        JxlAcStrategyType.Dct32x32,
        JxlAcStrategyType.Dct16x8,
        JxlAcStrategyType.Dct32x8,
        JxlAcStrategyType.Dct32x16,
        JxlAcStrategyType.Dct64x64,
        JxlAcStrategyType.Dct64x32,
        JxlAcStrategyType.Dct128x128,
        JxlAcStrategyType.Dct128x64,
        JxlAcStrategyType.Dct256x256,
        JxlAcStrategyType.Dct256x128
    ];

    /// <summary>Block coverage in 8×8 blocks: (bx = cols/8, by = rows/8).</summary>
    public static (int Bx, int By) CoveredBlocks(JxlAcStrategyType type)
    {
        int i = (int)type;
        if ((uint)i >= NumStrategies) return (1, 1);
        return (CoveredBxLut[i], CoveredByLut[i]);
    }

    /// <summary>Transform order index (0..12) for coeff_order / block context map.</summary>
    public static int StrategyOrder(JxlAcStrategyType type)
    {
        int i = (int)type;
        return (uint)i < NumStrategies ? StrategyOrderLut[i] : 0;
    }

    public static JxlAcStrategyType RepresentativeForOrder(int orderIdx) =>
        (uint)orderIdx < (uint)OrderRepresentative.Length ? OrderRepresentative[orderIdx] : JxlAcStrategyType.Dct8x8;

    public static int NumCoeffs(JxlAcStrategyType type)
    {
        var (bx, by) = CoveredBlocks(type);
        return bx * by * 64;
    }
}

/// <summary>
/// ISO/IEC 18181-1 §G.4 exact Perera-Liu scaled DCT/IDCT (matching libjxl v0.7.0 <c>dct-inl.h</c>),
/// <c>LowestFrequenciesFromDC</c> / <c>ReinterpretingIDCT</c>, natural coefficient order, and strategy dispatch.
/// </summary>
internal static class JxlVarDctDct
{
    private const float Sqrt2 = 1.41421356237f;

    // WcMultipliers<N> = 1 / (2 * cos((i + 0.5) * pi / N)) for i in 0..N/2-1 (libjxl dct_scales.h).
    private static readonly float[][] WcMult = BuildWcMultipliers();

    // Resample scales from block grid (1..32) to pixel DCT (8..256) and inverse.
    private static readonly float[][] UpsampleScales = BuildResampleScales(inverse: true);
    private static readonly float[][] DownsampleScales = BuildResampleScales(inverse: false);

    private static float[][] BuildWcMultipliers()
    {
        var table = new float[257][];
        for (int n = 4; n <= 256; n <<= 1)
        {
            int half = n >> 1;
            float[] m = new float[half];
            for (int i = 0; i < half; i++)
                m[i] = (float)(1.0 / (2.0 * Math.Cos((i + 0.5) * Math.PI / n)));
            table[n] = m;
        }
        return table;
    }

    private static float[][] BuildResampleScales(bool inverse)
    {
        var table = new float[33][];
        for (int lf = 1; lf <= 32; lf <<= 1)
        {
            int n = lf * 8;
            float[] s = new float[lf];
            for (int i = 0; i < lf; i++)
            {
                double v = Math.Cos(i * Math.PI / (2.0 * n))
                         * Math.Cos(i * Math.PI / n)
                         * Math.Cos(i * Math.PI / (n / 2.0));
                s[i] = (float)(inverse ? (1.0 / v) : v);
            }
            table[lf] = s;
        }
        return table;
    }

    /// <summary>1D Perera-Liu scaled forward DCT-II (without final 1/N scale).</summary>
    private static void Dct1DUnscaled(Span<float> mem, int n)
    {
        if (n <= 1) return;
        if (n == 2)
        {
            float a = mem[0];
            float b = mem[1];
            mem[0] = a + b;
            mem[1] = a - b;
            return;
        }

        int h = n >> 1;
        float[] tmp = new float[n];
        float[] wc = WcMult[n];
        for (int i = 0; i < h; i++)
        {
            float a = mem[i];
            float b = mem[n - 1 - i];
            tmp[i] = a + b;
            tmp[h + i] = (a - b) * wc[i];
        }

        Dct1DUnscaled(tmp.AsSpan(0, h), h);
        Dct1DUnscaled(tmp.AsSpan(h, h), h);

        tmp[h] = (tmp[h] * Sqrt2) + tmp[h + 1];
        for (int i = 1; i + 1 < h; i++)
            tmp[h + i] += tmp[h + i + 1];

        for (int i = 0; i < h; i++)
        {
            mem[2 * i] = tmp[i];
            mem[(2 * i) + 1] = tmp[h + i];
        }
    }

    /// <summary>1D Perera-Liu scaled inverse DCT-II matching libjxl <c>IDCT1DImpl</c>.</summary>
    private static void Idct1D(ReadOnlySpan<float> src, int srcStride, Span<float> dst, int dstStride, int n)
    {
        if (n <= 1)
        {
            dst[0] = src[0];
            return;
        }
        if (n == 2)
        {
            float a = src[0];
            float b = src[srcStride];
            dst[0] = a + b;
            dst[dstStride] = a - b;
            return;
        }

        int h = n >> 1;
        float[] tmp = new float[n];
        for (int i = 0; i < h; i++)
        {
            tmp[i] = src[2 * i * srcStride];
            tmp[h + i] = src[((2 * i) + 1) * srcStride];
        }

        Idct1D(tmp.AsSpan(0, h), 1, tmp.AsSpan(0, h), 1, h);

        for (int i = h - 1; i > 0; i--)
            tmp[h + i] += tmp[h + i - 1];
        tmp[h] *= Sqrt2;

        Idct1D(tmp.AsSpan(h, h), 1, tmp.AsSpan(h, h), 1, h);

        float[] wc = WcMult[n];
        for (int i = 0; i < h; i++)
        {
            float v1 = tmp[i];
            float v2 = wc[i] * tmp[h + i];
            dst[i * dstStride] = v1 + v2;
            dst[(n - 1 - i) * dstStride] = v1 - v2;
        }
    }

    /// <summary>
    /// Exact libjxl <c>ComputeScaledDCT&lt;ROWS, COLS&gt;</c>.
    /// Output coefficients use <c>CoefficientLayout</c>: stored as <c>(min(rows,cols) × max(rows,cols))</c>
    /// with stride <c>max(rows,cols)</c> (transposed when <c>rows &gt;= cols</c>).
    /// </summary>
    public static void ComputeScaledDct(int rows, int cols, ReadOnlySpan<float> src, int srcStride, Span<float> dst) =>
        JxlVarDctFastDct.ComputeScaledDct(rows, cols, src, srcStride, dst);

    /// <summary>
    /// Exact libjxl <c>ComputeScaledIDCT&lt;ROWS, COLS&gt;</c>.
    /// Input coefficients use <c>CoefficientLayout</c>: <c>(min(rows,cols) × max(rows,cols))</c>
    /// with stride <c>max(rows,cols)</c>.
    /// </summary>
    public static void ComputeScaledIdct(int rows, int cols, ReadOnlySpan<float> src, Span<float> dst, int dstStride) =>
        JxlVarDctFastDct.ComputeScaledIdct(rows, cols, src, dst, dstStride);

    /// <summary>
    /// Exact libjxl <c>LowestFrequenciesFromDC</c> (ISO/IEC 18181-1 §G.4.2).
    /// Injects spatial 8×8-block DC grid into the lowest-frequency slots of <paramref name="coeffs"/>.
    /// </summary>
    public static void LowestFrequenciesFromDC(
        JxlAcStrategyType strategy, ReadOnlySpan<float> dc, int dcStride, Span<float> coeffs)
    {
        var (bx, by) = JxlAcStrategyInfo.CoveredBlocks(strategy);
        if (bx == 1 && by == 1)
        {
            coeffs[0] = dc[0];
            return;
        }

        int rows = by;
        int cols = bx;
        int llfCount = rows * cols;
        float[]? rented = null;
        Span<float> llf = llfCount <= 256
            ? stackalloc float[llfCount]
            : (rented = ArrayPool<float>.Shared.Rent(llfCount)).AsSpan(0, llfCount);
        try
        {
            ComputeScaledDct(rows, cols, dc, dcStride, llf);

            float[] rowScales = UpsampleScales[rows];
            float[] colScales = UpsampleScales[cols];
            int outStride = Math.Max(rows, cols) * 8;

            if (rows < cols)
            {
                for (int y = 0; y < rows; y++)
                {
                    float sy = rowScales[y];
                    for (int x = 0; x < cols; x++)
                        coeffs[(y * outStride) + x] = llf[(y * cols) + x] * sy * colScales[x];
                }
            }
            else
            {
                for (int y = 0; y < cols; y++)
                {
                    float sy = colScales[y];
                    for (int x = 0; x < rows; x++)
                        coeffs[(y * outStride) + x] = llf[(y * rows) + x] * sy * rowScales[x];
                }
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<float>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Exact libjxl <c>ReinterpretingIDCT</c> (encoder inverse of <see cref="LowestFrequenciesFromDC"/>).
    /// Extracts the spatial 8×8-block DC grid from the LLF slots of a multi-block coefficient array.
    /// </summary>
    public static void ReinterpretingIdct(
        JxlAcStrategyType strategy, ReadOnlySpan<float> coeffs, Span<float> dcOut, int dcStride)
    {
        var (bx, by) = JxlAcStrategyInfo.CoveredBlocks(strategy);
        if (bx == 1 && by == 1)
        {
            dcOut[0] = coeffs[0];
            return;
        }

        int rows = by;
        int cols = bx;
        int inStride = Math.Max(rows, cols) * 8;
        float[] rowScales = DownsampleScales[rows];
        float[] colScales = DownsampleScales[cols];
        int llfCount = rows * cols;
        float[]? rented = null;
        Span<float> llf = llfCount <= 256
            ? stackalloc float[llfCount]
            : (rented = ArrayPool<float>.Shared.Rent(llfCount)).AsSpan(0, llfCount);
        try
        {
            if (rows < cols)
            {
                for (int y = 0; y < rows; y++)
                {
                    float sy = rowScales[y];
                    for (int x = 0; x < cols; x++)
                        llf[(y * cols) + x] = coeffs[(y * inStride) + x] * sy * colScales[x];
                }
            }
            else
            {
                for (int y = 0; y < cols; y++)
                {
                    float sy = colScales[y];
                    for (int x = 0; x < rows; x++)
                        llf[(y * rows) + x] = coeffs[(y * inStride) + x] * sy * rowScales[x];
                }
            }

            ComputeScaledIdct(rows, cols, llf, dcOut, dcStride);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static readonly int[]?[] NaturalOrderCache = new int[13][];

    /// <summary>
    /// Returns a shared read-only cached natural coefficient order for order index 0..12
    /// (computed lazily once per process). Do NOT mutate the returned array.
    /// </summary>
    public static int[] GetNaturalCoeffOrder(int orderIdx)
    {
        if ((uint)orderIdx >= 13u)
            return ComputeNaturalCoeffOrder(orderIdx);
        int[]? cached = Volatile.Read(ref NaturalOrderCache[orderIdx]);
        if (cached is not null)
            return cached;
        int[] built = ComputeNaturalCoeffOrder(orderIdx);
        int[]? existing = Interlocked.CompareExchange(ref NaturalOrderCache[orderIdx], built, null);
        return existing ?? built;
    }

    /// <summary>
    /// Computes the exact ISO/IEC 18181-1 natural zigzag coefficient order for order index 0..12
    /// (matching libjxl <c>CoeffOrderAndLut</c> in <c>ac_strategy.cc</c>).
    /// </summary>
    public static int[] ComputeNaturalCoeffOrder(int orderIdx)
    {
        JxlAcStrategyType rep = JxlAcStrategyInfo.RepresentativeForOrder(orderIdx);
        var (bx, by) = JxlAcStrategyInfo.CoveredBlocks(rep);
        int cx = Math.Max(bx, by);
        int cy = Math.Min(bx, by);
        int size = cx * cy * 64;
        int[] order = new int[size];

        int xs = cx / cy;
        int xsm = xs - 1;
        int xss = JxlMath.CeilLog2NonZero(xs);
        int side = cx * 8;
        int cur = cx * cy;

        for (int i = 0; i < side; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                int x = j;
                int y = i - j;
                if ((i & 1) != 0) (x, y) = (y, x);
                if ((y & xsm) != 0) continue;
                y >>= xss;
                int val = (x < cx && y < cy) ? ((y * cx) + x) : cur++;
                order[val] = (y * side) + x;
            }
        }

        for (int ip = side - 1; ip > 0; ip--)
        {
            int i = ip - 1;
            for (int j = 0; j <= i; j++)
            {
                int x = side - 1 - (i - j);
                int y = side - 1 - j;
                if ((i & 1) != 0) (x, y) = (y, x);
                if ((y & xsm) != 0) continue;
                y >>= xss;
                order[cur++] = (y * side) + x;
            }
        }

        return order;
    }

    /// <summary>Executes the inverse transform for any of the 27 AC strategies directly into <paramref name="pixels"/>.</summary>
    public static void InverseTransform(
        JxlAcStrategyType type,
        ReadOnlySpan<float> coeffs,
        Span<float> pixels,
        int pixelStride)
    {
        switch (type)
        {
            case JxlAcStrategyType.Hornuss:
                JxlVarDctSubTransforms.InverseIdentity(coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Dct8x4:
                JxlVarDctSubTransforms.InverseDct8x4(coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Dct4x8:
                JxlVarDctSubTransforms.InverseDct4x8(coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Dct4x4:
                JxlVarDctSubTransforms.InverseDct4x4(coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Dct2x2:
                JxlVarDctSubTransforms.InverseDct2x2(coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Afv0:
                JxlVarDctSubTransforms.InverseAfv(0, coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Afv1:
                JxlVarDctSubTransforms.InverseAfv(1, coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Afv2:
                JxlVarDctSubTransforms.InverseAfv(2, coeffs, pixels, pixelStride);
                break;

            case JxlAcStrategyType.Afv3:
                JxlVarDctSubTransforms.InverseAfv(3, coeffs, pixels, pixelStride);
                break;

            default:
            {
                var (bx, by) = JxlAcStrategyInfo.CoveredBlocks(type);
                ComputeScaledIdct(by * 8, bx * 8, coeffs, pixels, pixelStride);
                break;
            }
        }
    }

    /// <summary>Executes the forward scaled DCT for multi-block or 8×8 DCT strategies (used by encoder).</summary>
    public static void ForwardTransform(
        JxlAcStrategyType type,
        ReadOnlySpan<float> pixels,
        int pixelStride,
        Span<float> coeffs)
    {
        var (bx, by) = JxlAcStrategyInfo.CoveredBlocks(type);
        ComputeScaledDct(by * 8, bx * 8, pixels, pixelStride, coeffs);
    }
}
