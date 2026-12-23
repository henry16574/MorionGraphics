namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 正向變換與量化器（與 <see cref="Av1InverseTransform"/> 及 <see cref="Av1Tables.DequantTable"/> 精確對偶）：
/// 支援無損可逆 4×4 WHT 與有損 4×4 / 8×8 / 16×16 DCT-II。
/// </summary>
internal static partial class Av1ForwardTransform
{
    private static readonly double[,] Cos4 = BuildCosTable(4);
    private static readonly double[,] Cos8 = BuildCosTable(8);
    private static readonly double[,] Cos16 = BuildCosTable(16);

    private static double[,] BuildCosTable(int n)
    {
        var t = new double[n, n];
        double norm0 = Math.Sqrt(1.0 / n);
        double normK = Math.Sqrt(2.0 / n);
        for (int u = 0; u < n; u++)
        {
            double alpha = u == 0 ? norm0 : normK;
            for (int x = 0; x < n; x++)
                t[u, x] = alpha * Math.Cos((Math.PI * ((2 * x) + 1) * u) / (2.0 * n));
        }
        return t;
    }

    /// <summary>
    /// 可逆 4×4 正向 Walsh-Hadamard 變換（與 <see cref="Av1InverseTransform.InvWht4_1d"/> 精確反函數），
    /// 輸出為欄優先（column-major：<c>qcoeff[x * 4 + y]</c>）以對齊 <see cref="Av1CoeffDecoder"/>。
    /// </summary>
    public static void ForwardWht4x4(ReadOnlySpan<int> residualRowMajor, Span<int> qcoeffColMajor) =>
        ForwardWht4x4Simd(residualRowMajor, qcoeffColMajor);

    internal static void ForwardWht4x4Scalar(ReadOnlySpan<int> residualRowMajor, Span<int> qcoeffColMajor)
    {
        Span<int> tmp = stackalloc int[16];
        residualRowMajor.Slice(0, 16).CopyTo(tmp);

        for (int x = 0; x < 4; x++) FwdWht4_1d(tmp, x, 4);
        for (int y = 0; y < 4; y++) FwdWht4_1d(tmp, y * 4, 1);

        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                qcoeffColMajor[(x * 4) + y] = tmp[(y * 4) + x];
    }

    private static void FwdWht4_1d(Span<int> c, int o, int s)
    {
        // Exact algebraic inverse of Av1InverseTransform.InvWht4_1d.
        int a = c[o];
        int b = c[o + s];
        int d = c[o + (2 * s)];
        int e = c[o + (3 * s)];

        a += b;
        e -= d;
        int f = (a - e) >> 1;
        d = f - d;
        b = f - b;
        a -= d;
        e += b;

        c[o] = a;
        c[o + s] = d;
        c[o + (2 * s)] = e;
        c[o + (3 * s)] = b;
    }

    /// <summary>
    /// 正向 2D DCT-II（支援矩形與方形 4/8/16），縮放係數精確匹配 <see cref="Av1InverseTransform.AddInverseTransform"/> 的 <c>DctDct</c> 路徑，
    /// 輸出為欄優先（column-major：<c>coeffColMajor[x * h + y]</c>）。
    /// </summary>
    public static void ForwardDct(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor) =>
        ForwardDctSimd(residualRowMajor, w, h, coeffColMajor);

    internal static void ForwardDctScalar(ReadOnlySpan<int> residualRowMajor, int w, int h, Span<int> coeffColMajor)
    {
        double[,] cosW = GetCosTable(w);
        double[,] cosH = GetCosTable(h);

        Span<double> tmp = stackalloc double[w * h];
        for (int y = 0; y < h; y++)
        {
            int rOff = y * w;
            for (int u = 0; u < w; u++)
            {
                double sum = 0.0;
                for (int x = 0; x < w; x++)
                    sum += residualRowMajor[rOff + x] * cosW[u, x];
                tmp[rOff + u] = sum;
            }
        }

        // Rectangular 1:2 / 2:1 transforms in InvDct include an extra 181/256 (1/sqrt(2)) normalization factor.
        bool isRect2 = (w * 2 == h) || (h * 2 == w);
        double scale = isRect2 ? 8.0 * (256.0 / 181.0) : 8.0;
        for (int u = 0; u < w; u++)
        {
            int cOff = u * h;
            for (int v = 0; v < h; v++)
            {
                double sum = 0.0;
                for (int y = 0; y < h; y++)
                    sum += tmp[(y * w) + u] * cosH[v, y];
                coeffColMajor[cOff + v] = (int)Math.Round(sum * scale);
            }
        }
    }

    public static void ForwardDct(ReadOnlySpan<int> residualRowMajor, int n, Span<int> coeffColMajor) =>
        ForwardDct(residualRowMajor, n, n, coeffColMajor);

    private static double[,] GetCosTable(int n) => n switch
    {
        4 => Cos4,
        8 => Cos8,
        16 => Cos16,
        _ => throw new ArgumentOutOfRangeException(nameof(n), $"Unsupported DCT size: {n}")
    };

    /// <summary>
    /// 依 AV1 DC/AC 反量化因子執行量化（dead-zone 捨入）並同時回傳掃描順序下的 <c>eob</c>（全零回傳 <c>-1</c>）。
    /// </summary>
    public static int QuantizeBlock(
        ReadOnlySpan<int> fwdCoeffColMajor,
        Span<int> qcoeffColMajor,
        Av1TxSize txSize,
        int dcDq,
        int acDq,
        int maxCoeffAbs = 32767)
    {
        ReadOnlySpan<ushort> scan = Av1ScanTables.GetDefaultScan(txSize);
        int count = scan.Length;
        qcoeffColMajor.Slice(0, count).Clear();

        int eob = -1;
        int dcRound = dcDq >> 1;
        int acRound = (acDq * 3) >> 3;
        ulong dcMul = dcDq > 1 ? (((1UL << 36) + (ulong)dcDq - 1UL) / (ulong)dcDq) : 0UL;
        ulong acMul = acDq > 1 ? (((1UL << 36) + (ulong)acDq - 1UL) / (ulong)acDq) : 0UL;

        int dcC = fwdCoeffColMajor[0];
        int dcAbs = Math.Abs(dcC);
        if (dcAbs > dcRound)
        {
            int dcNum = dcAbs + dcRound;
            int dcQ = dcDq <= 1 ? dcNum : (int)(((ulong)dcNum * dcMul) >> 36);
            if (dcQ > maxCoeffAbs) dcQ = maxCoeffAbs;
            if (dcQ != 0)
            {
                qcoeffColMajor[0] = dcC < 0 ? -dcQ : dcQ;
                eob = 0;
            }
        }

        for (int i = 1; i < count; i++)
        {
            int rc = scan[i];
            int c = fwdCoeffColMajor[rc];
            int absC = Math.Abs(c);
            if (absC <= acRound) continue;
            int num = absC + acRound;
            int q = acDq <= 1 ? num : (int)(((ulong)num * acMul) >> 36);
            if (q > maxCoeffAbs) q = maxCoeffAbs;
            if (q != 0)
            {
                qcoeffColMajor[rc] = c < 0 ? -q : q;
                eob = i;
            }
        }
        return eob;
    }

    /// <summary>執行無損 4×4 量化結果之掃描，回傳 <c>eob</c>（全零回傳 <c>-1</c>）。</summary>
    public static int FindEobLossless4x4(ReadOnlySpan<int> qcoeffColMajor)
    {
        ReadOnlySpan<ushort> scan = Av1ScanTables.Scan4x4;
        for (int i = 15; i >= 0; i--)
        {
            if (qcoeffColMajor[scan[i]] != 0)
                return i;
        }
        return -1;
    }

    /// <summary>計算 8-bit 品質參數（1..99）對應之 AV1 <c>base_q_idx</c>（1..255）。</summary>
    public static int QualityToBaseQIdx(int quality)
    {
        int q = Math.Clamp(quality, 1, 99);
        return Math.Clamp((int)Math.Round(((100 - q) * 255.0) / 100.0), 1, 255);
    }
}
