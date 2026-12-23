using System;

namespace Morion.Graphics.Effects;

public static partial class ImageEffectProcessor
{
    private static void ApplyColorToneAndAdjustments(byte[] rgba, int pixelCount, ImageEffectOptions eff)
    {
        bool hasPreset = eff.ColorTonePreset != ImageColorTonePreset.None;
        bool hasBright = Math.Abs(eff.Brightness) > 0.01;
        bool hasContrast = Math.Abs(eff.Contrast) > 0.01;
        bool hasSat = Math.Abs(eff.Saturation) > 0.01;
        if (!hasPreset && !hasBright && !hasContrast && !hasSat)
        {
            return;
        }

        double bShift = (eff.Brightness / 100.0) * 128.0;
        double cNorm = eff.Contrast / 100.0;
        double cFactor = cNorm >= 0.0 ? 1.0 + cNorm * 2.0 : Math.Max(0.05, 1.0 + cNorm * 0.9);
        double satFactor = 1.0 + (eff.Saturation / 100.0);

        for (int i = 0; i < pixelCount; i++)
        {
            int pi = i * 4;
            if (rgba[pi + 3] == 0)
            {
                continue;
            }

            double r = rgba[pi];
            double g = rgba[pi + 1];
            double b = rgba[pi + 2];

            switch (eff.ColorTonePreset)
            {
                case ImageColorTonePreset.Grayscale:
                {
                    double lum = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                    r = g = b = lum;
                    break;
                }
                case ImageColorTonePreset.Sepia:
                {
                    double nr = (0.393 * r) + (0.769 * g) + (0.189 * b);
                    double ng = (0.349 * r) + (0.686 * g) + (0.168 * b);
                    double nb = (0.272 * r) + (0.534 * g) + (0.131 * b);
                    r = nr; g = ng; b = nb;
                    break;
                }
                case ImageColorTonePreset.Invert:
                    r = 255.0 - r;
                    g = 255.0 - g;
                    b = 255.0 - b;
                    break;
                case ImageColorTonePreset.Warm:
                    r = r * 1.08 + 10.0;
                    g = g * 1.02 + 2.0;
                    b = b * 0.88 - 8.0;
                    break;
                case ImageColorTonePreset.Cool:
                    r = r * 0.88 - 6.0;
                    g = g * 0.98 + 2.0;
                    b = b * 1.10 + 12.0;
                    break;
                case ImageColorTonePreset.Washout:
                    r = r * 0.45 + 140.0;
                    g = g * 0.45 + 140.0;
                    b = b * 0.45 + 140.0;
                    break;
            }

            if (hasSat)
            {
                double lum = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                r = lum + (r - lum) * satFactor;
                g = lum + (g - lum) * satFactor;
                b = lum + (b - lum) * satFactor;
            }

            if (hasBright)
            {
                r += bShift;
                g += bShift;
                b += bShift;
            }

            if (hasContrast)
            {
                r = ((r - 127.5) * cFactor) + 127.5;
                g = ((g - 127.5) * cFactor) + 127.5;
                b = ((b - 127.5) * cFactor) + 127.5;
            }

            rgba[pi] = ClampByte(r);
            rgba[pi + 1] = ClampByte(g);
            rgba[pi + 2] = ClampByte(b);
        }
    }

    private static void ApplyColorGradientOverlay(byte[] rgba, int w, int h, ImageEffectOptions eff)
    {
        if (eff.GradientOverlayStyle == ImageGradientOverlayStyle.None || eff.GradientOpacity <= 0.001)
        {
            return;
        }

        string startHex = string.IsNullOrWhiteSpace(eff.GradientStartColorHex) ? "#000000" : eff.GradientStartColorHex!;
        string endHex = string.IsNullOrWhiteSpace(eff.GradientEndColorHex) ? "#FFFFFF" : eff.GradientEndColorHex!;
        (byte sr, byte sg, byte sb) = ParseHexRgb(startHex);
        (byte er, byte eg, byte eb) = ParseHexRgb(endHex);

        double go = Math.Clamp(eff.GradientOpacity, 0.0, 1.0);
        double invGo = 1.0 - go;
        double rad = eff.GradientAngleDegrees * (Math.PI / 180.0);
        double dirX = Math.Cos(rad);
        double dirY = Math.Sin(rad);

        for (int y = 0; y < h; y++)
        {
            double ny = h <= 1 ? 0.0 : (y / (double)(h - 1)) - 0.5;
            for (int x = 0; x < w; x++)
            {
                int pi = (y * w + x) * 4;
                if (rgba[pi + 3] == 0)
                {
                    continue;
                }

                double nx = w <= 1 ? 0.0 : (x / (double)(w - 1)) - 0.5;
                double t;
                if (eff.GradientOverlayStyle == ImageGradientOverlayStyle.Radial)
                {
                    t = Math.Clamp(Math.Sqrt(nx * nx + ny * ny) * 2.0, 0.0, 1.0);
                }
                else
                {
                    double proj = (nx * dirX) + (ny * dirY);
                    t = Math.Clamp(proj + 0.5, 0.0, 1.0);
                }

                double gr = sr + ((er - sr) * t);
                double gg = sg + ((eg - sg) * t);
                double gb = sb + ((eb - sb) * t);

                rgba[pi] = ClampByte((rgba[pi] * invGo) + (gr * go));
                rgba[pi + 1] = ClampByte((rgba[pi + 1] * invGo) + (gg * go));
                rgba[pi + 2] = ClampByte((rgba[pi + 2] * invGo) + (gb * go));
            }
        }
    }

    private static byte[] CompositeWithOuterGlow(
        byte[] fgRgba, int w, int h, ImageEffectOptions eff, out int outW, out int outH)
    {
        int blurR = Math.Clamp((int)Math.Round(eff.GlowRadiusPt), 1, 36);
        int pad = Math.Clamp(blurR * 3, 1, 108);
        outW = w + (pad * 2);
        outH = h + (pad * 2);
        int outCount = outW * outH;

        var glowAlpha = new double[outCount];
        for (int y = 0; y < h; y++)
        {
            int dy = y + pad;
            for (int x = 0; x < w; x++)
            {
                int dx = x + pad;
                glowAlpha[dy * outW + dx] = fgRgba[(y * w + x) * 4 + 3] / 255.0;
            }
        }

        var tmp = new double[outCount];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurChannel(glowAlpha, tmp, outW, outH, blurR, clampEdge: false);
        }

        string glowHex = string.IsNullOrWhiteSpace(eff.GlowColorHex) ? "#3B82F6" : eff.GlowColorHex!;
        (byte gr, byte gg, byte gb) = ParseHexRgb(glowHex);

        byte[] outRgba = new byte[outCount * 4];
        for (int i = 0; i < outCount; i++)
        {
            double ga = Math.Clamp(glowAlpha[i] * 0.85, 0.0, 1.0);
            if (ga > 0.002)
            {
                int di = i * 4;
                outRgba[di] = gr;
                outRgba[di + 1] = gg;
                outRgba[di + 2] = gb;
                outRgba[di + 3] = ClampByte(ga * 255.0);
            }
        }

        for (int y = 0; y < h; y++)
        {
            int dy = y + pad;
            for (int x = 0; x < w; x++)
            {
                int dx = x + pad;
                int si = (y * w + x) * 4;
                double srcA = fgRgba[si + 3] / 255.0;
                if (srcA <= 0.0)
                {
                    continue;
                }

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
}
