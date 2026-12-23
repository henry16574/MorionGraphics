using System.Runtime.CompilerServices;

namespace Morion.Graphics.Benchmarks;

/// <summary>公開感知影像品質指標結果（PSNR、SSIM、CIEDE2000 ΔE₀₀、MAE、Max、≤3% 與精確位元組差異）。</summary>
internal readonly record struct PerceptualDiffStats(
    double PsnrDb,
    double Ssim,
    double MeanDeltaE2000,
    double P99DeltaE2000,
    double MaxDeltaE2000,
    double Mae,
    int MaxDiff,
    double WithinTol3Pct,
    long ExactMismatchBytes);

/// <summary>
/// 依據公開標準實作之影像品質評估器：
/// - SSIM（Wang et al., 2004，8×8 視窗，C1=6.5025, C2=58.5225）
/// - CIEDE2000 ΔE₀₀（ISO/CIE 11664-6，D65 sRGB→XYZ→Lab）
/// </summary>
internal static class PerceptualQualityMetrics
{
    private const double SsimC1 = 6.5025;   // (0.01 * 255)^2
    private const double SsimC2 = 58.5225;  // (0.03 * 255)^2
    private const int DeltaEBins = 10000;   // [0..100] at 0.01 resolution
    private const double DeltaEScale = 100.0;

    private static readonly double[] SrgbToLinear = BuildSrgbToLinearLut();

    private static double[] BuildSrgbToLinearLut()
    {
        var lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            lut[i] = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    public static PerceptualDiffStats Compute(
        ReadOnlySpan<byte> refPixels,
        bool refIsPremul,
        ReadOnlySpan<byte> moStraightRgba,
        int width,
        int height,
        bool hasAlpha)
    {
        int totalPx = width * height;
        int len = totalPx * 4;
        if (totalPx <= 0 || refPixels.Length < len || moStraightRgba.Length < len)
        {
            return new PerceptualDiffStats(0, 0, 100, 100, 100, 255, 255, 0, len);
        }

        // Convert both buffers to a unified comparison representation + luminance/alpha planes for SSIM
        byte[] refBuf = new byte[len];
        byte[] moBuf = new byte[len];
        double[] refLuma = new double[totalPx];
        double[] moLuma = new double[totalPx];
        double[]? refAlpha = hasAlpha ? new double[totalPx] : null;
        double[]? moAlpha = hasAlpha ? new double[totalPx] : null;

        double sumSq = 0;
        long sumAbs = 0;
        int maxDiff = 0;
        int withinTol3 = 0;
        long exactMismatchBytes = 0;

        for (int p = 0; p < totalPx; p++)
        {
            int i = p << 2;
            byte sa = refPixels[i + 3];
            byte sr, sg, sb;
            byte ma = moStraightRgba[i + 3];
            byte mr, mg, mb;

            if (hasAlpha)
            {
                sr = refIsPremul ? refPixels[i] : Premul(refPixels[i], sa);
                sg = refIsPremul ? refPixels[i + 1] : Premul(refPixels[i + 1], sa);
                sb = refIsPremul ? refPixels[i + 2] : Premul(refPixels[i + 2], sa);
                mr = Premul(moStraightRgba[i], ma);
                mg = Premul(moStraightRgba[i + 1], ma);
                mb = Premul(moStraightRgba[i + 2], ma);
                refAlpha![p] = sa;
                moAlpha![p] = ma;
            }
            else
            {
                sr = refPixels[i];
                sg = refPixels[i + 1];
                sb = refPixels[i + 2];
                mr = moStraightRgba[i];
                mg = moStraightRgba[i + 1];
                mb = moStraightRgba[i + 2];
                sa = 255;
                ma = 255;
            }

            refBuf[i] = sr; refBuf[i + 1] = sg; refBuf[i + 2] = sb; refBuf[i + 3] = sa;
            moBuf[i] = mr; moBuf[i + 1] = mg; moBuf[i + 2] = mb; moBuf[i + 3] = ma;

            refLuma[p] = (0.299 * sr) + (0.587 * sg) + (0.114 * sb);
            moLuma[p] = (0.299 * mr) + (0.587 * mg) + (0.114 * mb);

            int dr = Math.Abs(sr - mr);
            int dg = Math.Abs(sg - mg);
            int db = Math.Abs(sb - mb);
            int da = Math.Abs(sa - ma);

            // 精確位元組差異對未預乘參考圖以原始直通 RGBA 通道計數，避免預乘遮蔽全透明或低 Alpha 像素之 RGB 偏差
            if (!refIsPremul)
            {
                if (refPixels[i] != moStraightRgba[i]) exactMismatchBytes++;
                if (refPixels[i + 1] != moStraightRgba[i + 1]) exactMismatchBytes++;
                if (refPixels[i + 2] != moStraightRgba[i + 2]) exactMismatchBytes++;
                if (hasAlpha && refPixels[i + 3] != moStraightRgba[i + 3]) exactMismatchBytes++;
            }
            else
            {
                if (dr != 0) exactMismatchBytes++;
                if (dg != 0) exactMismatchBytes++;
                if (db != 0) exactMismatchBytes++;
                if (hasAlpha && da != 0) exactMismatchBytes++;
            }

            sumAbs += dr + dg + db + (hasAlpha ? da : 0);
            sumSq += (dr * dr) + (dg * dg) + (db * db) + (hasAlpha ? (da * da) : 0);
            int localMax = hasAlpha
                ? Math.Max(Math.Max(dr, dg), Math.Max(db, da))
                : Math.Max(dr, Math.Max(dg, db));
            if (localMax > maxDiff) maxDiff = localMax;
            if (localMax <= 3) withinTol3++;
        }

        double channelDivisor = hasAlpha ? 4.0 : 3.0;
        double mse = sumSq / (totalPx * channelDivisor);
        double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        double mae = sumAbs / (totalPx * channelDivisor);
        double withinPct = (withinTol3 * 100.0) / totalPx;

        if (exactMismatchBytes == 0)
        {
            return new PerceptualDiffStats(double.PositiveInfinity, 1.0, 0.0, 0.0, 0.0, 0.0, 0, 100.0, 0);
        }

        double ssimY = ComputeSsimPlane(refLuma, moLuma, width, height);
        double ssim = hasAlpha
            ? (0.75 * ssimY) + (0.25 * ComputeSsimPlane(refAlpha!, moAlpha!, width, height))
            : ssimY;

        ComputeDeltaE2000Stats(refBuf, moBuf, totalPx, hasAlpha, out double meanDe, out double p99De, out double maxDe);
        return new PerceptualDiffStats(psnr, ssim, meanDe, p99De, maxDe, mae, maxDiff, withinPct, exactMismatchBytes);
    }

    private static double ComputeSsimPlane(double[] a, double[] b, int width, int height)
    {
        int winW = Math.Min(8, width);
        int winH = Math.Min(8, height);
        int stride = (width >= 16 && height >= 16) ? 4 : 1;
        int n = winW * winH;

        if (n <= 1)
        {
            double x = a[0];
            double y = b[0];
            return ((2.0 * x * y) + SsimC1) / ((x * x) + (y * y) + SsimC1);
        }

        int maxY = height - winH;
        int maxX = width - winW;
        double invN = 1.0 / n;
        double invNm1 = 1.0 / (n - 1);
        double ssimSum = 0.0;
        long windows = 0;

        for (int wy = 0; wy <= maxY; wy += stride)
        {
            for (int wx = 0; wx <= maxX; wx += stride)
            {
                double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
                for (int dy = 0; dy < winH; dy++)
                {
                    int row = (wy + dy) * width + wx;
                    for (int dx = 0; dx < winW; dx++)
                    {
                        double va = a[row + dx];
                        double vb = b[row + dx];
                        sumA += va;
                        sumB += vb;
                        sumAA += va * va;
                        sumBB += vb * vb;
                        sumAB += va * vb;
                    }
                }

                double muA = sumA * invN;
                double muB = sumB * invN;
                double muASq = muA * muA;
                double muBSq = muB * muB;
                double muAB = muA * muB;

                double varA = Math.Max(0.0, (sumAA - (n * muASq)) * invNm1);
                double varB = Math.Max(0.0, (sumBB - (n * muBSq)) * invNm1);
                double covAB = (sumAB - (n * muAB)) * invNm1;

                double num = ((2.0 * muAB) + SsimC1) * ((2.0 * covAB) + SsimC2);
                double den = (muASq + muBSq + SsimC1) * (varA + varB + SsimC2);
                ssimSum += num / den;
                windows++;
            }
        }

        return windows > 0 ? ssimSum / windows : 1.0;
    }

    private static void ComputeDeltaE2000Stats(
        byte[] refPremul,
        byte[] moPremul,
        int totalPx,
        bool hasAlpha,
        out double mean,
        out double p99,
        out double max)
    {
        var hist = new int[DeltaEBins + 1];
        double sum = 0.0;
        double localMax = 0.0;

        if (totalPx >= 65536)
        {
            object lockObj = new();
            const int chunk = 32768;
            int chunks = (totalPx + chunk - 1) / chunk;
            Parallel.For(
                0,
                chunks,
                () => (Sum: 0.0, Max: 0.0, Hist: new int[DeltaEBins + 1]),
                (c, _, acc) =>
                {
                    int start = c * chunk;
                    int end = Math.Min(totalPx, start + chunk);
                    for (int p = start; p < end; p++)
                    {
                        double de = PixelDeltaE(refPremul, moPremul, p << 2, hasAlpha);
                        acc.Sum += de;
                        if (de > acc.Max) acc.Max = de;
                        int bin = Math.Clamp((int)(de * DeltaEScale), 0, DeltaEBins);
                        acc.Hist[bin]++;
                    }
                    return acc;
                },
                acc =>
                {
                    lock (lockObj)
                    {
                        sum += acc.Sum;
                        if (acc.Max > localMax) localMax = acc.Max;
                        for (int b = 0; b <= DeltaEBins; b++) hist[b] += acc.Hist[b];
                    }
                });
        }
        else
        {
            for (int p = 0; p < totalPx; p++)
            {
                double de = PixelDeltaE(refPremul, moPremul, p << 2, hasAlpha);
                sum += de;
                if (de > localMax) localMax = de;
                int bin = Math.Clamp((int)(de * DeltaEScale), 0, DeltaEBins);
                hist[bin]++;
            }
        }

        mean = sum / totalPx;
        max = localMax;
        long target = (long)Math.Ceiling(totalPx * 0.99);
        long seen = 0;
        p99 = localMax;
        for (int b = 0; b <= DeltaEBins; b++)
        {
            seen += hist[b];
            if (seen >= target)
            {
                p99 = b / DeltaEScale;
                break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PixelDeltaE(byte[] refBuf, byte[] moBuf, int i, bool hasAlpha)
    {
        byte r1 = refBuf[i], g1 = refBuf[i + 1], b1 = refBuf[i + 2], a1 = refBuf[i + 3];
        byte r2 = moBuf[i], g2 = moBuf[i + 1], b2 = moBuf[i + 2], a2 = moBuf[i + 3];
        if (r1 == r2 && g1 == g2 && b1 == b2 && a1 == a2) return 0.0;

        if (hasAlpha)
        {
            // Composite premultiplied pixel over neutral mid-gray (128,128,128)
            int inv1 = 255 - a1;
            int inv2 = 255 - a2;
            r1 = (byte)Math.Min(255, r1 + ((128 * inv1 + 127) / 255));
            g1 = (byte)Math.Min(255, g1 + ((128 * inv1 + 127) / 255));
            b1 = (byte)Math.Min(255, b1 + ((128 * inv1 + 127) / 255));
            r2 = (byte)Math.Min(255, r2 + ((128 * inv2 + 127) / 255));
            g2 = (byte)Math.Min(255, g2 + ((128 * inv2 + 127) / 255));
            b2 = (byte)Math.Min(255, b2 + ((128 * inv2 + 127) / 255));
            if (r1 == r2 && g1 == g2 && b1 == b2) return 0.0;
        }

        RgbToLab(r1, g1, b1, out double l1, out double ca1, out double cb1);
        RgbToLab(r2, g2, b2, out double l2, out double ca2, out double cb2);
        return DeltaE2000(l1, ca1, cb1, l2, ca2, cb2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RgbToLab(byte r, byte g, byte b, out double l, out double a, out double labB)
    {
        double rl = SrgbToLinear[r];
        double gl = SrgbToLinear[g];
        double bl = SrgbToLinear[b];

        // D65 sRGB -> XYZ normalized by reference white (0.95047, 1.00000, 1.08883)
        double x = ((0.4124564 * rl) + (0.3575761 * gl) + (0.1804375 * bl)) / 0.95047;
        double y = (0.2126729 * rl) + (0.7151522 * gl) + (0.0721750 * bl);
        double z = ((0.0193339 * rl) + (0.1191920 * gl) + (0.9503041 * bl)) / 1.08883;

        double fx = LabF(x);
        double fy = LabF(y);
        double fz = LabF(z);
        l = (116.0 * fy) - 16.0;
        a = 500.0 * (fx - fy);
        labB = 200.0 * (fy - fz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double LabF(double t) => t > 0.008856451679 ? Math.Cbrt(t) : (7.787037037 * t) + (16.0 / 116.0);

    private static double DeltaE2000(double l1, double a1, double b1, double l2, double a2, double b2)
    {
        const double pow25_7 = 6103515625.0; // 25^7
        const double radToDeg = 180.0 / Math.PI;
        const double degToRad = Math.PI / 180.0;

        double c1 = Math.Sqrt((a1 * a1) + (b1 * b1));
        double c2 = Math.Sqrt((a2 * a2) + (b2 * b2));
        double cBar = 0.5 * (c1 + c2);
        double cBar7 = Math.Pow(cBar, 7.0);
        double g = 0.5 * (1.0 - Math.Sqrt(cBar7 / (cBar7 + pow25_7)));

        double a1p = (1.0 + g) * a1;
        double a2p = (1.0 + g) * a2;
        double c1p = Math.Sqrt((a1p * a1p) + (b1 * b1));
        double c2p = Math.Sqrt((a2p * a2p) + (b2 * b2));

        double h1p = HueDeg(a1p, b1, radToDeg);
        double h2p = HueDeg(a2p, b2, radToDeg);

        double dLp = l2 - l1;
        double dCp = c2p - c1p;

        double dhp;
        if (c1p * c2p == 0.0) dhp = 0.0;
        else if (Math.Abs(h2p - h1p) <= 180.0) dhp = h2p - h1p;
        else if (h2p - h1p > 180.0) dhp = h2p - h1p - 360.0;
        else dhp = h2p - h1p + 360.0;

        double dHp = 2.0 * Math.Sqrt(c1p * c2p) * Math.Sin(0.5 * dhp * degToRad);

        double lBarp = 0.5 * (l1 + l2);
        double cBarp = 0.5 * (c1p + c2p);

        double hBarp;
        if (c1p * c2p == 0.0) hBarp = h1p + h2p;
        else if (Math.Abs(h1p - h2p) <= 180.0) hBarp = 0.5 * (h1p + h2p);
        else if (h1p + h2p < 360.0) hBarp = 0.5 * (h1p + h2p + 360.0);
        else hBarp = 0.5 * (h1p + h2p - 360.0);

        double t = 1.0
            - (0.17 * Math.Cos((hBarp - 30.0) * degToRad))
            + (0.24 * Math.Cos((2.0 * hBarp) * degToRad))
            + (0.32 * Math.Cos(((3.0 * hBarp) + 6.0) * degToRad))
            - (0.20 * Math.Cos(((4.0 * hBarp) - 63.0) * degToRad));

        double dTheta = 30.0 * Math.Exp(-Math.Pow((hBarp - 275.0) / 25.0, 2.0));
        double cBarp7 = Math.Pow(cBarp, 7.0);
        double rC = 2.0 * Math.Sqrt(cBarp7 / (cBarp7 + pow25_7));
        double lShiftSq = (lBarp - 50.0) * (lBarp - 50.0);
        double sL = 1.0 + ((0.015 * lShiftSq) / Math.Sqrt(20.0 + lShiftSq));
        double sC = 1.0 + (0.045 * cBarp);
        double sH = 1.0 + (0.015 * cBarp * t);
        double rT = -Math.Sin(2.0 * dTheta * degToRad) * rC;

        double tL = dLp / sL;
        double tC = dCp / sC;
        double tH = dHp / sH;
        return Math.Sqrt((tL * tL) + (tC * tC) + (tH * tH) + (rT * tC * tH));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double HueDeg(double ap, double b, double radToDeg)
    {
        if (ap == 0.0 && b == 0.0) return 0.0;
        double deg = Math.Atan2(b, ap) * radToDeg;
        return deg < 0.0 ? deg + 360.0 : deg;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Premul(byte c, byte a) => (byte)(((c * a) + 127) / 255);
}
