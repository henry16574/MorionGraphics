using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>公認影像品質指標彙總結果（PSNR、SSIM、MAE、MaxDiff 與差異位元組數）。</summary>
/// <param name="PsnrDb">峰值訊噪比（dB），完全一致時為 <see cref="double.PositiveInfinity"/>。</param>
/// <param name="Ssim">結構相似性指標（Wang et al. 2004, 11×11 高斯窗 σ=1.5，範圍 [-1, 1]）。</param>
/// <param name="Mae">平均絕對誤差（0..255）。</param>
/// <param name="MaxDiff">單一通道樣本最大絕對誤差（0..255）。</param>
/// <param name="MismatchBytes">與參考圖不相同的位元組數量。</param>
public readonly record struct ImageQualityReport(
    double PsnrDb,
    double Ssim,
    double Mae,
    int MaxDiff,
    int MismatchBytes);

/// <summary>
/// 純託管公認影像品質評估工具：實作標準 PSNR 與 Wang et al. (2004) 11×11 高斯加權 SSIM。
/// </summary>
public static class ImageQualityMetrics
{
    private const double C1 = (0.01 * 255.0) * (0.01 * 255.0); // 6.5025
    private const double C2 = (0.03 * 255.0) * (0.03 * 255.0); // 58.5225
    private const int WindowRadius = 5; // 11×11 Gaussian window
    private static readonly double[] GaussianKernel = BuildGaussianKernel(WindowRadius, sigma: 1.5);

    /// <summary>計算兩張 RGBA8 影像之間的 PSNR、SSIM、MAE、MaxDiff 與位元組差異數。</summary>
    public static ImageQualityReport Compute(RgbaImage actual, RgbaImage expected, bool includeAlpha = false)
    {
        if (actual.Width != expected.Width || actual.Height != expected.Height)
            return new ImageQualityReport(-1.0, -1.0, 255.0, 255, int.MaxValue);

        int w = actual.Width;
        int h = actual.Height;
        int channels = includeAlpha ? 4 : 3;
        ReadOnlySpan<byte> a = actual.Pixels;
        ReadOnlySpan<byte> b = expected.Pixels;

        double sumSq = 0.0;
        double sumAbs = 0.0;
        int maxDiff = 0;
        int mismatch = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > 0) mismatch++;
            if (d > maxDiff) maxDiff = d;
            if (includeAlpha || (i & 3) != 3)
            {
                sumSq += d * d;
                sumAbs += d;
            }
        }

        double sampleCount = (double)w * h * channels;
        double mse = sumSq / sampleCount;
        double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        double mae = sumAbs / sampleCount;

        double ssimSum = 0.0;
        for (int c = 0; c < channels; c++)
            ssimSum += ComputeChannelSsim(a, b, w, h, c);
        double ssim = ssimSum / channels;

        return new ImageQualityReport(psnr, ssim, mae, maxDiff, mismatch);
    }

    private static double ComputeChannelSsim(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int w, int h, int channel)
    {
        int n = w * h;
        double[] pa = new double[n];
        double[] pb = new double[n];
        for (int i = 0; i < n; i++)
        {
            int o = (i * 4) + channel;
            pa[i] = a[o];
            pb[i] = b[o];
        }

        // Handle tiny images smaller than the 11×11 window via global statistics.
        if (w < (2 * WindowRadius) + 1 || h < (2 * WindowRadius) + 1)
            return ComputeGlobalSsim(pa, pb);

        int kLen = (2 * WindowRadius) + 1;
        // Separable 1D Gaussian blur (valid region: [WindowRadius .. dim - 1 - WindowRadius]).
        double[] muA = Convolve2D(pa, w, h, GaussianKernel, kLen);
        double[] muB = Convolve2D(pb, w, h, GaussianKernel, kLen);

        double[] pa2 = new double[n];
        double[] pb2 = new double[n];
        double[] pab = new double[n];
        for (int i = 0; i < n; i++)
        {
            pa2[i] = pa[i] * pa[i];
            pb2[i] = pb[i] * pb[i];
            pab[i] = pa[i] * pb[i];
        }

        double[] varA = Convolve2D(pa2, w, h, GaussianKernel, kLen);
        double[] varB = Convolve2D(pb2, w, h, GaussianKernel, kLen);
        double[] covAB = Convolve2D(pab, w, h, GaussianKernel, kLen);

        double ssimSum = 0.0;
        int validCount = 0;
        for (int y = WindowRadius; y < h - WindowRadius; y++)
        {
            int row = y * w;
            for (int x = WindowRadius; x < w - WindowRadius; x++)
            {
                int i = row + x;
                double ma = muA[i];
                double mb = muB[i];
                double ma2 = ma * ma;
                double mb2 = mb * mb;
                double mab = ma * mb;
                double sA2 = Math.Max(0.0, varA[i] - ma2);
                double sB2 = Math.Max(0.0, varB[i] - mb2);
                double sAB = covAB[i] - mab;

                double num = ((2.0 * mab) + C1) * ((2.0 * sAB) + C2);
                double den = (ma2 + mb2 + C1) * (sA2 + sB2 + C2);
                ssimSum += num / den;
                validCount++;
            }
        }

        return validCount > 0 ? ssimSum / validCount : 1.0;
    }

    private static double ComputeGlobalSsim(double[] a, double[] b)
    {
        int n = a.Length;
        if (n == 0) return 1.0;
        double ma = 0.0, mb = 0.0;
        for (int i = 0; i < n; i++) { ma += a[i]; mb += b[i]; }
        ma /= n;
        mb /= n;
        double va = 0.0, vb = 0.0, cov = 0.0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - ma;
            double db = b[i] - mb;
            va += da * da;
            vb += db * db;
            cov += da * db;
        }
        va /= n;
        vb /= n;
        cov /= n;
        return (((2.0 * ma * mb) + C1) * ((2.0 * cov) + C2)) / (((ma * ma) + (mb * mb) + C1) * (va + vb + C2));
    }

    private static double[] BuildGaussianKernel(int radius, double sigma)
    {
        int size = (2 * radius) + 1;
        double[] k = new double[size];
        double sum = 0.0;
        double invTwoSigma2 = 1.0 / (2.0 * sigma * sigma);
        for (int i = -radius; i <= radius; i++)
        {
            double v = Math.Exp(-(i * i) * invTwoSigma2);
            k[i + radius] = v;
            sum += v;
        }
        for (int i = 0; i < size; i++) k[i] /= sum;
        return k;
    }

    private static double[] Convolve2D(double[] src, int w, int h, double[] kernel, int kLen)
    {
        int r = kLen >> 1;
        double[] tmp = new double[w * h];
        double[] dst = new double[w * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = r; x < w - r; x++)
            {
                double s = 0.0;
                for (int k = -r; k <= r; k++)
                    s += src[row + x + k] * kernel[k + r];
                tmp[row + x] = s;
            }
        }

        for (int y = r; y < h - r; y++)
        {
            int row = y * w;
            for (int x = r; x < w - r; x++)
            {
                double s = 0.0;
                for (int k = -r; k <= r; k++)
                    s += tmp[((y + k) * w) + x] * kernel[k + r];
                dst[row + x] = s;
            }
        }

        return dst;
    }
}
