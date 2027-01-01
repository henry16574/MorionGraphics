namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>
/// ISO/IEC 15444-1 Annex F / G 小波轉換與色彩轉換模組：
/// 支援可逆 Le Gall 5/3 整數 Lifting DWT、不可逆 CDF 9/7 浮點 Lifting DWT、RCT 與 ICT。
/// </summary>
internal static class J2kWavelet
{
    private const double Alpha = -1.586134342059924;
    private const double Beta = -0.052980118572961;
    private const double Gamma = 0.882911075530934;
    private const double Delta = 0.443506852043971;
    private const double K = 1.230174104914001;
    private const double InvK = 1.0 / K;

    /// <summary>可逆色彩轉換（RCT，ISO/IEC 15444-1 G.2）：對已 DC 位移之 R/G/B 原地轉換為 Y/Cb/Cr。</summary>
    public static void ForwardRct(Span<int> r, Span<int> g, Span<int> b)
    {
        for (int i = 0; i < r.Length; i++)
        {
            int rv = r[i];
            int gv = g[i];
            int bv = b[i];
            r[i] = (rv + (gv << 1) + bv) >> 2;
            g[i] = bv - gv;
            b[i] = rv - gv;
        }
    }

    /// <summary>可逆色彩轉換逆變換（Inverse RCT）。</summary>
    public static void InverseRct(Span<int> y, Span<int> cb, Span<int> cr)
    {
        for (int i = 0; i < y.Length; i++)
        {
            int yv = y[i];
            int cbv = cb[i];
            int crv = cr[i];
            int gv = yv - ((cbv + crv) >> 2);
            y[i] = crv + gv;
            cb[i] = gv;
            cr[i] = cbv + gv;
        }
    }

    /// <summary>不可逆色彩轉換（ICT，ISO/IEC 15444-1 G.3）：對已 DC 位移之 R/G/B 轉換為 Y/Cb/Cr。</summary>
    public static void ForwardIct(Span<double> r, Span<double> g, Span<double> b)
    {
        for (int i = 0; i < r.Length; i++)
        {
            double rv = r[i];
            double gv = g[i];
            double bv = b[i];
            r[i] = (0.299 * rv) + (0.587 * gv) + (0.114 * bv);
            g[i] = (-0.16875 * rv) - (0.33126 * gv) + (0.5 * bv);
            b[i] = (0.5 * rv) - (0.41869 * gv) - (0.08131 * bv);
        }
    }

    /// <summary>不可逆色彩轉換逆變換（Inverse ICT）。</summary>
    public static void InverseIct(Span<double> y, Span<double> cb, Span<double> cr)
    {
        for (int i = 0; i < y.Length; i++)
        {
            double yv = y[i];
            double cbv = cb[i];
            double crv = cr[i];
            y[i] = yv + (1.402 * crv);
            cb[i] = yv - (0.34413 * cbv) - (0.71414 * crv);
            cr[i] = yv + (1.772 * cbv);
        }
    }

    /// <summary>對單一元件執行多層二維可逆 5/3 整數 Lifting DWT。</summary>
    public static void ForwardDwt53(int[] data, int width, int height, int levels)
    {
        int[] scratch = new int[Math.Max(width, height)];
        int w = width;
        int h = height;
        for (int lev = 0; lev < levels; lev++)
        {
            if (w <= 1 && h <= 1)
                break;

            if (w > 1)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * width;
                    Forward1D53(data.AsSpan(row, w), scratch.AsSpan(0, w));
                }
            }

            if (h > 1)
            {
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                        scratch[y] = data[(y * width) + x];
                    Forward1D53InPlace(scratch.AsSpan(0, h));
                    for (int y = 0; y < h; y++)
                        data[(y * width) + x] = scratch[y];
                }
            }

            w = (w + 1) >> 1;
            h = (h + 1) >> 1;
        }
    }

    /// <summary>對單一元件執行多層二維可逆 5/3 整數逆 Lifting DWT。</summary>
    public static void InverseDwt53(int[] data, int width, int height, int levels)
    {
        int[] scratch = new int[Math.Max(width, height)];
        int[] ws = new int[levels + 1];
        int[] hs = new int[levels + 1];
        ws[0] = width;
        hs[0] = height;
        for (int i = 0; i < levels; i++)
        {
            ws[i + 1] = (ws[i] + 1) >> 1;
            hs[i + 1] = (hs[i] + 1) >> 1;
        }

        for (int lev = levels - 1; lev >= 0; lev--)
        {
            int w = ws[lev];
            int h = hs[lev];
            if (w <= 1 && h <= 1)
                continue;

            if (h > 1)
            {
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                        scratch[y] = data[(y * width) + x];
                    Inverse1D53InPlace(scratch.AsSpan(0, h));
                    for (int y = 0; y < h; y++)
                        data[(y * width) + x] = scratch[y];
                }
            }

            if (w > 1)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * width;
                    Inverse1D53(data.AsSpan(row, w), scratch.AsSpan(0, w));
                }
            }
        }
    }

    /// <summary>對單一元件執行多層二維不可逆 CDF 9/7 浮點 Lifting DWT。</summary>
    public static void ForwardDwt97(double[] data, int width, int height, int levels)
    {
        double[] scratch = new double[Math.Max(width, height)];
        int w = width;
        int h = height;
        for (int lev = 0; lev < levels; lev++)
        {
            if (w <= 1 && h <= 1)
                break;

            if (w > 1)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * width;
                    Forward1D97(data.AsSpan(row, w), scratch.AsSpan(0, w));
                }
            }

            if (h > 1)
            {
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                        scratch[y] = data[(y * width) + x];
                    Forward1D97InPlace(scratch.AsSpan(0, h));
                    for (int y = 0; y < h; y++)
                        data[(y * width) + x] = scratch[y];
                }
            }

            w = (w + 1) >> 1;
            h = (h + 1) >> 1;
        }
    }

    /// <summary>對單一元件執行多層二維不可逆 CDF 9/7 浮點逆 Lifting DWT。</summary>
    public static void InverseDwt97(double[] data, int width, int height, int levels)
    {
        double[] scratch = new double[Math.Max(width, height)];
        int[] ws = new int[levels + 1];
        int[] hs = new int[levels + 1];
        ws[0] = width;
        hs[0] = height;
        for (int i = 0; i < levels; i++)
        {
            ws[i + 1] = (ws[i] + 1) >> 1;
            hs[i + 1] = (hs[i] + 1) >> 1;
        }

        for (int lev = levels - 1; lev >= 0; lev--)
        {
            int w = ws[lev];
            int h = hs[lev];
            if (w <= 1 && h <= 1)
                continue;

            if (h > 1)
            {
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                        scratch[y] = data[(y * width) + x];
                    Inverse1D97InPlace(scratch.AsSpan(0, h));
                    for (int y = 0; y < h; y++)
                        data[(y * width) + x] = scratch[y];
                }
            }

            if (w > 1)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * width;
                    Inverse1D97(data.AsSpan(row, w), scratch.AsSpan(0, w));
                }
            }
        }
    }

    private static void Forward1D53(Span<int> row, Span<int> tmp)
    {
        row.CopyTo(tmp);
        Forward1D53InPlace(tmp);
        tmp.CopyTo(row);
    }

    private static void Inverse1D53(Span<int> row, Span<int> tmp)
    {
        row.CopyTo(tmp);
        Inverse1D53InPlace(tmp);
        tmp.CopyTo(row);
    }

    private static void Forward1D53InPlace(Span<int> x)
    {
        int n = x.Length;
        if (n <= 1) return;
        int nL = (n + 1) >> 1;
        int nH = n >> 1;

        Span<int> buf = n <= 512 ? stackalloc int[n] : new int[n];
        Span<int> s = buf[..nL];
        Span<int> d = buf.Slice(nL, nH);

        for (int i = 0; i < nL; i++) s[i] = x[i << 1];
        for (int i = 0; i < nH; i++) d[i] = x[(i << 1) + 1];

        for (int i = 0; i < nH; i++)
        {
            int right = i + 1 < nL ? s[i + 1] : s[nL - 1];
            d[i] -= (s[i] + right) >> 1;
        }

        for (int i = 0; i < nL; i++)
        {
            int left = i > 0 ? d[i - 1] : d[0];
            int right = i < nH ? d[i] : d[nH - 1];
            s[i] += (left + right + 2) >> 2;
        }

        s.CopyTo(x[..nL]);
        d.CopyTo(x.Slice(nL, nH));
    }

    private static void Inverse1D53InPlace(Span<int> x)
    {
        int n = x.Length;
        if (n <= 1) return;
        int nL = (n + 1) >> 1;
        int nH = n >> 1;

        Span<int> buf = n <= 512 ? stackalloc int[n] : new int[n];
        Span<int> s = buf[..nL];
        Span<int> d = buf.Slice(nL, nH);

        x[..nL].CopyTo(s);
        x.Slice(nL, nH).CopyTo(d);

        for (int i = 0; i < nL; i++)
        {
            int left = i > 0 ? d[i - 1] : d[0];
            int right = i < nH ? d[i] : d[nH - 1];
            s[i] -= (left + right + 2) >> 2;
        }

        for (int i = 0; i < nH; i++)
        {
            int right = i + 1 < nL ? s[i + 1] : s[nL - 1];
            d[i] += (s[i] + right) >> 1;
        }

        for (int i = 0; i < nL; i++) x[i << 1] = s[i];
        for (int i = 0; i < nH; i++) x[(i << 1) + 1] = d[i];
    }

    private static void Forward1D97(Span<double> row, Span<double> tmp)
    {
        row.CopyTo(tmp);
        Forward1D97InPlace(tmp);
        tmp.CopyTo(row);
    }

    private static void Inverse1D97(Span<double> row, Span<double> tmp)
    {
        row.CopyTo(tmp);
        Inverse1D97InPlace(tmp);
        tmp.CopyTo(row);
    }

    private static void Forward1D97InPlace(Span<double> x)
    {
        int n = x.Length;
        if (n <= 1) return;
        int nL = (n + 1) >> 1;
        int nH = n >> 1;

        Span<double> buf = n <= 256 ? stackalloc double[n] : new double[n];
        Span<double> s = buf[..nL];
        Span<double> d = buf.Slice(nL, nH);

        for (int i = 0; i < nL; i++) s[i] = x[i << 1];
        for (int i = 0; i < nH; i++) d[i] = x[(i << 1) + 1];

        for (int i = 0; i < nH; i++) d[i] += Alpha * (s[i] + (i + 1 < nL ? s[i + 1] : s[nL - 1]));
        for (int i = 0; i < nL; i++) s[i] += Beta * ((i > 0 ? d[i - 1] : d[0]) + (i < nH ? d[i] : d[nH - 1]));
        for (int i = 0; i < nH; i++) d[i] += Gamma * (s[i] + (i + 1 < nL ? s[i + 1] : s[nL - 1]));
        for (int i = 0; i < nL; i++) s[i] += Delta * ((i > 0 ? d[i - 1] : d[0]) + (i < nH ? d[i] : d[nH - 1]));

        for (int i = 0; i < nL; i++) x[i] = s[i] * InvK;
        for (int i = 0; i < nH; i++) x[nL + i] = d[i] * K;
    }

    private static void Inverse1D97InPlace(Span<double> x)
    {
        int n = x.Length;
        if (n <= 1) return;
        int nL = (n + 1) >> 1;
        int nH = n >> 1;

        Span<double> buf = n <= 256 ? stackalloc double[n] : new double[n];
        Span<double> s = buf[..nL];
        Span<double> d = buf.Slice(nL, nH);

        for (int i = 0; i < nL; i++) s[i] = x[i] * K;
        for (int i = 0; i < nH; i++) d[i] = x[nL + i] * InvK;

        for (int i = 0; i < nL; i++) s[i] -= Delta * ((i > 0 ? d[i - 1] : d[0]) + (i < nH ? d[i] : d[nH - 1]));
        for (int i = 0; i < nH; i++) d[i] -= Gamma * (s[i] + (i + 1 < nL ? s[i + 1] : s[nL - 1]));
        for (int i = 0; i < nL; i++) s[i] -= Beta * ((i > 0 ? d[i - 1] : d[0]) + (i < nH ? d[i] : d[nH - 1]));
        for (int i = 0; i < nH; i++) d[i] -= Alpha * (s[i] + (i + 1 < nL ? s[i + 1] : s[nL - 1]));

        for (int i = 0; i < nL; i++) x[i << 1] = s[i];
        for (int i = 0; i < nH; i++) x[(i << 1) + 1] = d[i];
    }

    /// <summary>計算子帶於完整 DWT 陣列中的座標矩形。</summary>
    public static void GetSubbandRect(
        int width,
        int height,
        int numLevels,
        int resolution,
        int band,
        out int x0,
        out int y0,
        out int subW,
        out int subH)
    {
        int w = width;
        int h = height;
        int levelFromFull = resolution == 0 ? numLevels : numLevels - resolution + 1;
        for (int i = 0; i < levelFromFull - 1; i++)
        {
            w = (w + 1) >> 1;
            h = (h + 1) >> 1;
        }

        int lowW = (w + 1) >> 1;
        int lowH = (h + 1) >> 1;

        if (resolution == 0)
        {
            x0 = 0;
            y0 = 0;
            subW = numLevels == 0 ? width : lowW;
            subH = numLevels == 0 ? height : lowH;
            return;
        }

        switch (band)
        {
            case 1: // HL
                x0 = lowW;
                y0 = 0;
                subW = w - lowW;
                subH = lowH;
                break;
            case 2: // LH
                x0 = 0;
                y0 = lowH;
                subW = lowW;
                subH = h - lowH;
                break;
            default: // HH (3)
                x0 = lowW;
                y0 = lowH;
                subW = w - lowW;
                subH = h - lowH;
                break;
        }
    }
}
