using System;

namespace Morion.Graphics.Effects;

public static partial class ImageEffectProcessor
{
    private static void ApplyTint(byte[] rgba, int pixelCount, string tintHex, double strength)
    {
        (byte tr, byte tg, byte tb) = ParseHexRgb(tintHex);
        double s = Math.Clamp(strength, 0.0, 1.0);
        double inv = 1.0 - s;

        for (int i = 0; i < pixelCount; i++)
        {
            int pi = i * 4;
            if (rgba[pi + 3] == 0)
            {
                continue;
            }

            rgba[pi] = ClampByte(rgba[pi] * inv + tr * s);
            rgba[pi + 1] = ClampByte(rgba[pi + 1] * inv + tg * s);
            rgba[pi + 2] = ClampByte(rgba[pi + 2] * inv + tb * s);
        }
    }

    private static void ApplySoftFocus(byte[] rgba, int w, int h, double blurPx, bool edgeOnly)
    {
        int radius = Math.Clamp((int)Math.Round(blurPx), 1, 40);
        int count = w * h;
        var pr = new double[count];
        var pg = new double[count];
        var pb = new double[count];
        var pa = new double[count];

        for (int i = 0; i < count; i++)
        {
            int pi = i * 4;
            double a = rgba[pi + 3] / 255.0;
            pr[i] = rgba[pi] * a;
            pg[i] = rgba[pi + 1] * a;
            pb[i] = rgba[pi + 2] * a;
            pa[i] = a;
        }

        var tmp = new double[count];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurChannel(pr, tmp, w, h, radius, clampEdge: true);
            BoxBlurChannel(pg, tmp, w, h, radius, clampEdge: true);
            BoxBlurChannel(pb, tmp, w, h, radius, clampEdge: true);
            BoxBlurChannel(pa, tmp, w, h, radius, clampEdge: true);
        }

        double edgeBand = Math.Max(radius * 2.5, Math.Min(w, h) * 0.16);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * w + x;
                int pi = idx * 4;
                double a = pa[idx];
                if (a <= 1e-5)
                {
                    continue;
                }

                double br = pr[idx] / a;
                double bg = pg[idx] / a;
                double bb = pb[idx] / a;

                double mix = 1.0;
                if (edgeOnly)
                {
                    double dist = Math.Min(Math.Min(x + 0.5, w - 0.5 - x), Math.Min(y + 0.5, h - 0.5 - y));
                    mix = 1.0 - SmoothStep01(dist / edgeBand);
                }

                rgba[pi] = ClampByte(rgba[pi] * (1.0 - mix) + br * mix);
                rgba[pi + 1] = ClampByte(rgba[pi + 1] * (1.0 - mix) + bg * mix);
                rgba[pi + 2] = ClampByte(rgba[pi + 2] * (1.0 - mix) + bb * mix);
            }
        }
    }

    private static double EvaluateRoughEdgeCoverage(
        int x, int y, int w, int h, double insideDist, double amp, ImageEffectOptions eff)
    {
        double nx = x / Math.Max(1.0, w - 1.0);
        double ny = y / Math.Max(1.0, h - 1.0);
        double freq = eff.RoughEdgeFrequency * 4.0;

        double noiseVal = eff.RoughEdgeStyle switch
        {
            ImageRoughEdgeStyle.TornPaper => EvaluateRidgedFbm(nx * freq, ny * freq, eff.NoiseSeed, octaves: 4),
            ImageRoughEdgeStyle.BrushStroke => EvaluateFbm(nx * freq * 1.8, ny * freq * 0.45, eff.NoiseSeed, octaves: 3),
            ImageRoughEdgeStyle.Watercolor => EvaluateFbm(nx * freq * 0.8, ny * freq * 0.8, eff.NoiseSeed, octaves: 4),
            _ => EvaluateFbm(nx * freq, ny * freq, eff.NoiseSeed, octaves: 4)
        };

        double edgeSoftness = eff.RoughEdgeStyle switch
        {
            ImageRoughEdgeStyle.TornPaper => 1.2,
            ImageRoughEdgeStyle.BrushStroke => 2.4,
            ImageRoughEdgeStyle.Watercolor => 4.2,
            _ => 2.0
        };

        double offset = amp * (0.30 + 0.70 * noiseVal);
        double perturbed = insideDist - offset;
        double cov = Math.Clamp(perturbed / edgeSoftness + 0.5, 0.0, 1.0);

        if (eff.RoughEdgeStyle == ImageRoughEdgeStyle.Watercolor && cov > 0.0 && perturbed < amp * 0.85)
        {
            double wash = 0.82 + 0.18 * EvaluateFbm(nx * freq * 1.4 + 17.3, ny * freq * 1.4 + 9.1, eff.NoiseSeed ^ 0x5A5A, 2);
            cov *= wash;
        }

        return cov;
    }

    private static void ApplySoftEdgeFeathering(double[] alpha, int w, int h, ImageEffectOptions eff)
    {
        double minDim = Math.Min(w, h);
        double clampedPx = Math.Min(eff.SoftEdgePx, Math.Max(1.0, minDim * 0.30));

        bool noBorderMaskYet = eff.ShapeMask == ImageShapeMask.None &&
                               eff.RoughEdgeStyle == ImageRoughEdgeStyle.None &&
                               eff.FadeDirection == ImageEdgeFadeDirection.None;
        if (noBorderMaskYet && clampedPx >= 2.0)
        {
            double erodeWidth = Math.Max(1.0, clampedPx * 0.55);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    double borderDist = Math.Min(Math.Min(x, w - 1 - x), Math.Min(y, h - 1 - y));
                    double factor = SmoothStep01(borderDist / erodeWidth);
                    alpha[y * w + x] *= factor;
                }
            }
        }

        int radius = Math.Clamp((int)Math.Round(clampedPx * 0.5), 1, 60);
        var blurred = (double[])alpha.Clone();
        var tmp = new double[w * h];
        BoxBlurChannel(blurred, tmp, w, h, radius, clampEdge: false);
        BoxBlurChannel(blurred, tmp, w, h, radius, clampEdge: false);

        for (int i = 0; i < alpha.Length; i++)
        {
            alpha[i] = Math.Min(alpha[i], blurred[i]);
        }
    }

    private static byte[] CompositeWithDropShadow(
        byte[] fgRgba, double[] fgAlpha, int w, int h, ImageEffectOptions eff, out int outW, out int outH)
    {
        int blurR = Math.Clamp((int)Math.Round(eff.ShadowBlurPx), 0, 48);
        int blurPad = blurR * 2;
        int padL = Math.Clamp(Math.Max(0, blurPad - eff.ShadowOffsetX), 0, 144);
        int padR = Math.Clamp(Math.Max(0, blurPad + eff.ShadowOffsetX), 0, 144);
        int padT = Math.Clamp(Math.Max(0, blurPad - eff.ShadowOffsetY), 0, 144);
        int padB = Math.Clamp(Math.Max(0, blurPad + eff.ShadowOffsetY), 0, 144);

        outW = w + padL + padR;
        outH = h + padT + padB;
        int outCount = outW * outH;

        var shadowAlpha = new double[outCount];
        for (int y = 0; y < h; y++)
        {
            int sy = y + padT + eff.ShadowOffsetY;
            if ((uint)sy >= (uint)outH)
            {
                continue;
            }

            for (int x = 0; x < w; x++)
            {
                int sx = x + padL + eff.ShadowOffsetX;
                if ((uint)sx >= (uint)outW)
                {
                    continue;
                }

                shadowAlpha[sy * outW + sx] = fgAlpha[y * w + x];
            }
        }

        if (blurR > 0)
        {
            var tmp = new double[outCount];
            BoxBlurChannel(shadowAlpha, tmp, outW, outH, blurR, clampEdge: false);
            BoxBlurChannel(shadowAlpha, tmp, outW, outH, blurR, clampEdge: false);
        }

        byte[] outRgba = new byte[outCount * 4];
        for (int i = 0; i < outCount; i++)
        {
            double shA = Math.Clamp(shadowAlpha[i] * eff.ShadowOpacity, 0.0, 1.0);
            if (shA > 0.0)
            {
                outRgba[i * 4 + 3] = ClampByte(shA * 255.0);
            }
        }

        for (int y = 0; y < h; y++)
        {
            int dy = y + padT;
            for (int x = 0; x < w; x++)
            {
                int dx = x + padL;
                double srcA = fgAlpha[y * w + x];
                if (srcA <= 0.0)
                {
                    continue;
                }

                int si = (y * w + x) * 4;
                int di = (dy * outW + dx) * 4;
                double dstA = outRgba[di + 3] / 255.0;
                double compA = srcA + dstA * (1.0 - srcA);
                if (compA <= 1e-6)
                {
                    continue;
                }

                outRgba[di] = ClampByte((fgRgba[si] * srcA + outRgba[di] * dstA * (1.0 - srcA)) / compA);
                outRgba[di + 1] = ClampByte((fgRgba[si + 1] * srcA + outRgba[di + 1] * dstA * (1.0 - srcA)) / compA);
                outRgba[di + 2] = ClampByte((fgRgba[si + 2] * srcA + outRgba[di + 2] * dstA * (1.0 - srcA)) / compA);
                outRgba[di + 3] = ClampByte(compA * 255.0);
            }
        }

        return outRgba;
    }

    private static void ApplyBackgroundHaloBlend(byte[] rgba, int pixelCount, string backgroundHex)
    {
        (byte bgR, byte bgG, byte bgB) = ParseHexRgb(backgroundHex);
        for (int i = 0; i < pixelCount; i++)
        {
            int pi = i * 4;
            byte a = rgba[pi + 3];
            if (a == 255)
            {
                continue;
            }

            if (a == 0)
            {
                rgba[pi] = bgR;
                rgba[pi + 1] = bgG;
                rgba[pi + 2] = bgB;
                continue;
            }

            double af = a / 255.0;
            double inv = 1.0 - af;
            rgba[pi] = ClampByte(rgba[pi] * af + bgR * inv);
            rgba[pi + 1] = ClampByte(rgba[pi + 1] * af + bgG * inv);
            rgba[pi + 2] = ClampByte(rgba[pi + 2] * af + bgB * inv);
        }
    }

    private static void BoxBlurChannel(double[] data, double[] temp, int w, int h, int radius, bool clampEdge)
    {
        if (radius <= 0)
        {
            return;
        }

        double denom = radius * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            double sum = 0.0;
            for (int k = -radius; k <= radius; k++)
            {
                int sx = clampEdge ? Math.Clamp(k, 0, w - 1) : k;
                if ((uint)sx < (uint)w)
                {
                    sum += data[row + sx];
                }
            }

            temp[row] = sum / denom;
            for (int x = 1; x < w; x++)
            {
                int addX = x + radius;
                int remX = x - radius - 1;
                double addVal = clampEdge ? data[row + Math.Min(addX, w - 1)] : (addX < w ? data[row + addX] : 0.0);
                double remVal = clampEdge ? data[row + Math.Max(remX, 0)] : (remX >= 0 ? data[row + remX] : 0.0);
                sum += addVal - remVal;
                temp[row + x] = sum / denom;
            }
        }

        for (int x = 0; x < w; x++)
        {
            double sum = 0.0;
            for (int k = -radius; k <= radius; k++)
            {
                int sy = clampEdge ? Math.Clamp(k, 0, h - 1) : k;
                if ((uint)sy < (uint)h)
                {
                    sum += temp[sy * w + x];
                }
            }

            data[x] = sum / denom;
            for (int y = 1; y < h; y++)
            {
                int addY = y + radius;
                int remY = y - radius - 1;
                double addVal = clampEdge ? temp[Math.Min(addY, h - 1) * w + x] : (addY < h ? temp[addY * w + x] : 0.0);
                double remVal = clampEdge ? temp[Math.Max(remY, 0) * w + x] : (remY >= 0 ? temp[remY * w + x] : 0.0);
                sum += addVal - remVal;
                data[y * w + x] = sum / denom;
            }
        }
    }

    private static double EvaluateFbm(double x, double y, int seed, int octaves)
    {
        double sum = 0.0;
        double amp = 0.5;
        double norm = 0.0;
        double freq = 1.0;

        for (int o = 0; o < octaves; o++)
        {
            sum += amp * EvaluateValueNoise2D(x * freq, y * freq, seed + o * 7919);
            norm += amp;
            amp *= 0.5;
            freq *= 2.03;
        }

        return norm > 0.0 ? sum / norm : 0.5;
    }

    private static double EvaluateRidgedFbm(double x, double y, int seed, int octaves)
    {
        double sum = 0.0;
        double amp = 0.5;
        double norm = 0.0;
        double freq = 1.0;

        for (int o = 0; o < octaves; o++)
        {
            double n = EvaluateValueNoise2D(x * freq, y * freq, seed + o * 6133);
            double ridge = 1.0 - Math.Abs(2.0 * n - 1.0);
            sum += amp * ridge * ridge;
            norm += amp;
            amp *= 0.5;
            freq *= 2.11;
        }

        return norm > 0.0 ? sum / norm : 0.5;
    }

    private static double EvaluateValueNoise2D(double x, double y, int seed)
    {
        int x0 = (int)Math.Floor(x);
        int y0 = (int)Math.Floor(y);
        double tx = x - x0;
        double ty = y - y0;
        double sx = tx * tx * (3.0 - 2.0 * tx);
        double sy = ty * ty * (3.0 - 2.0 * ty);

        double n00 = HashToUnit(x0, y0, seed);
        double n10 = HashToUnit(x0 + 1, y0, seed);
        double n01 = HashToUnit(x0, y0 + 1, seed);
        double n11 = HashToUnit(x0 + 1, y0 + 1, seed);

        double nx0 = n00 + (n10 - n00) * sx;
        double nx1 = n01 + (n11 - n01) * sx;
        return nx0 + (nx1 - nx0) * sy;
    }

    private static double HashToUnit(int x, int y, int seed)
    {
        unchecked
        {
            uint h = (uint)seed * 0x9E3779B9u;
            h ^= (uint)x * 0x85EBCA6Bu;
            h = (h ^ (h >> 13)) * 0xC2B2AE35u;
            h ^= (uint)y * 0x27D4EB2Fu;
            h = (h ^ (h >> 15)) * 0x165667B1u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777215.0;
        }
    }

    private static (byte R, byte G, byte B) ParseHexRgb(string hex)
    {
        Morion.Graphics.Color c = Morion.Graphics.Color.FromHex(hex);
        return (c.R, c.G, c.B);
    }
}
