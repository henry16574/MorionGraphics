using Morion.Graphics.Imaging;

namespace Morion.Graphics.Effects;

/// <summary>
/// 純託管零相依、100% 決定性 RGBA 影像混合與視覺特效處理器（幾何裁切遮罩、手撕／水彩邊緣、柔和聚焦、外發光、柔陰影、色調與雙色漸層）。
/// </summary>
public static partial class ImageEffectProcessor
{
    public static RgbaImage Apply(RgbaImage source, ImageEffectOptions? options)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (options is null) return source;
        if (!options.IsValid(out string? violation)) throw new ArgumentException(violation, nameof(options));

        ImageEffectOptions eff = options.ResolveEffective();
        if (!eff.HasAnyEffect) return source;

        return ApplyResolved(source, eff);
    }

    public static byte[] ApplyToEncodedBytes(ReadOnlySpan<byte> sourceImageBytes, ImageEffectOptions? options)
    {
        byte[] raw = sourceImageBytes.ToArray();
        if (options is null || sourceImageBytes.IsEmpty) return raw;
        if (!options.IsValid(out string? violation)) throw new ArgumentException(violation, nameof(options));

        ImageEffectOptions eff = options.ResolveEffective();
        if (!eff.HasAnyEffect || !ImageCodec.TryDecode(sourceImageBytes, out RgbaImage? decoded, out _))
        {
            return raw;
        }

        RgbaImage processed = ApplyResolved(decoded, eff);
        return ImageCodec.EncodePng(processed.Pixels, processed.Width, processed.Height);
    }

    private static RgbaImage ApplyResolved(RgbaImage decoded, ImageEffectOptions eff)
    {
        int w = decoded.Width, h = decoded.Height, count = w * h;
        byte[] workRgba = (byte[])decoded.RgbaPixels.Clone();

        ApplyColorToneAndAdjustments(workRgba, count, eff);
        if (!string.IsNullOrWhiteSpace(eff.TintColorHex) && eff.TintStrength > 0.0)
        {
            ApplyTint(workRgba, count, eff.TintColorHex!, eff.TintStrength);
        }

        ApplyColorGradientOverlay(workRgba, w, h, eff);
        if (eff.SoftFocusBlurPx > 0.0)
        {
            ApplySoftFocus(workRgba, w, h, eff.SoftFocusBlurPx, eff.SoftFocusEdgeOnly);
        }

        double[] alpha = BuildEffectiveAlphaMask(workRgba, w, h, eff);
        if (eff.SoftEdgePx > 0.0)
        {
            ApplySoftEdgeFeathering(alpha, w, h, eff);
        }

        int outW = w, outH = h;
        byte[] outRgba;
        if (eff.DropShadow && eff.ShadowOpacity > 0.0)
        {
            outRgba = CompositeWithDropShadow(workRgba, alpha, w, h, eff, out outW, out outH);
        }
        else
        {
            outRgba = new byte[count * 4];
            for (int i = 0; i < count; i++)
            {
                int pi = i * 4;
                outRgba[pi] = workRgba[pi];
                outRgba[pi + 1] = workRgba[pi + 1];
                outRgba[pi + 2] = workRgba[pi + 2];
                outRgba[pi + 3] = ClampByte(alpha[i] * 255.0);
            }
        }

        if (!string.IsNullOrWhiteSpace(eff.GlowColorHex) && eff.GlowRadiusPt > 0.0)
        {
            outRgba = CompositeWithOuterGlow(outRgba, outW, outH, eff, out outW, out outH);
        }

        if (!string.IsNullOrWhiteSpace(eff.BlendBackgroundHex))
        {
            ApplyBackgroundHaloBlend(outRgba, outW * outH, eff.BlendBackgroundHex!);
        }

        return new RgbaImage(outW, outH, outRgba, RgbaImage.HasAnyNonOpaqueAlpha(outRgba, outW, outH));
    }

    private static double[] BuildEffectiveAlphaMask(byte[] rgba, int w, int h, ImageEffectOptions eff)
    {
        int count = w * h;
        var alpha = new double[count];
        double minDim = Math.Min(w, h);
        double amp = eff.RoughEdgeStyle != ImageRoughEdgeStyle.None && eff.RoughEdgeAmplitudePx > 0.0
            ? Math.Min(eff.RoughEdgeAmplitudePx * Math.Clamp(minDim / 128.0, 0.35, 2.0), minDim * 0.22)
            : 0.0;

        bool hasShape = eff.ShapeMask != ImageShapeMask.None;
        bool hasRough = eff.RoughEdgeStyle != ImageRoughEdgeStyle.None && amp > 0.0;
        bool hasFade = eff.FadeDirection != ImageEdgeFadeDirection.None && eff.FadeDepth > 0.0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = (y * w) + x;
                double srcA = rgba[(idx * 4) + 3] / 255.0;
                if (srcA <= 0.0) { alpha[idx] = 0.0; continue; }

                double maskA = 1.0;
                if (hasShape || hasRough)
                {
                    double insideDist = hasShape
                        ? -EvaluateShapeSdf(x, y, w, h, eff.ShapeMask, eff.CornerRadiusRatio)
                        : Math.Min(Math.Min(x + 0.5, w - 0.5 - x), Math.Min(y + 0.5, h - 0.5 - y));
                    maskA = hasRough
                        ? EvaluateRoughEdgeCoverage(x, y, w, h, insideDist, amp, eff)
                        : Math.Clamp((insideDist / 1.5) + 0.5, 0.0, 1.0);
                }

                double fadeA = hasFade ? EvaluateFadeFactor(x, y, w, h, eff) : 1.0;
                alpha[idx] = Math.Clamp(srcA * maskA * fadeA * eff.Opacity, 0.0, 1.0);
            }
        }
        return alpha;
    }

    private static double EvaluateShapeSdf(int x, int y, int w, int h, ImageShapeMask mask, double cornerRadiusRatio)
    {
        double cx = (w - 1) * 0.5, cy = (h - 1) * 0.5;
        double dx = x - cx, dy = y - cy;
        switch (mask)
        {
            case ImageShapeMask.Circle:
                return Math.Sqrt((dx * dx) + (dy * dy)) - Math.Max(1.0, (Math.Min(w, h) * 0.5) - 0.5);
            case ImageShapeMask.Ellipse:
            {
                double rx = Math.Max(1.0, (w * 0.5) - 0.5), ry = Math.Max(1.0, (h * 0.5) - 0.5);
                double nx = dx / rx, ny = dy / ry, d = Math.Sqrt((nx * nx) + (ny * ny));
                double grad = Math.Sqrt(((dx / (rx * rx)) * (dx / (rx * rx))) + ((dy / (ry * ry)) * (dy / (ry * ry))));
                return grad > 1e-8 ? (d * (d - 1.0)) / grad : -Math.Min(rx, ry);
            }
            case ImageShapeMask.RoundedRectangle:
            {
                double halfW = Math.Max(1.0, (w * 0.5) - 0.5), halfH = Math.Max(1.0, (h * 0.5) - 0.5);
                double r = cornerRadiusRatio > 0.0
                    ? Math.Clamp(cornerRadiusRatio * Math.Min(w, h), 0.0, Math.Min(halfW, halfH))
                    : Math.Clamp(0.08 * Math.Min(w, h), 1.0, Math.Min(halfW, halfH));
                double qx = Math.Abs(dx) - (halfW - r), qy = Math.Abs(dy) - (halfH - r);
                double outD = Math.Sqrt((Math.Max(qx, 0.0) * Math.Max(qx, 0.0)) + (Math.Max(qy, 0.0) * Math.Max(qy, 0.0)));
                return outD + Math.Min(Math.Max(qx, qy), 0.0) - r;
            }
            case ImageShapeMask.Arch:
            {
                double rx = Math.Max(1.0, (w * 0.5) - 0.5), ry = Math.Min(rx, Math.Max(1.0, h * 0.55));
                if (y < ry)
                {
                    double ady = y - ry, nx = dx / rx, ny = ady / ry, d = Math.Sqrt((nx * nx) + (ny * ny));
                    double grad = Math.Sqrt(((dx / (rx * rx)) * (dx / (rx * rx))) + ((ady / (ry * ry)) * (ady / (ry * ry))));
                    return grad > 1e-8 ? (d * (d - 1.0)) / grad : -Math.Min(rx, ry);
                }
                return Math.Max(Math.Abs(dx) - rx, y - (h - 0.5));
            }
            default:
                return -1.0;
        }
    }

    private static double EvaluateFadeFactor(int x, int y, int w, int h, ImageEffectOptions eff)
    {
        double depth = Math.Max(1e-4, eff.FadeDepth);
        double t = eff.FadeDirection switch
        {
            ImageEdgeFadeDirection.Top => (y + 0.5) / (h * depth),
            ImageEdgeFadeDirection.Bottom => (h - 0.5 - y) / (h * depth),
            ImageEdgeFadeDirection.Left => (x + 0.5) / (w * depth),
            ImageEdgeFadeDirection.Right => (w - 0.5 - x) / (w * depth),
            ImageEdgeFadeDirection.Horizontal => Math.Min(x + 0.5, w - 0.5 - x) / (w * depth),
            ImageEdgeFadeDirection.Vertical => Math.Min(y + 0.5, h - 0.5 - y) / (h * depth),
            ImageEdgeFadeDirection.AllEdges => SmoothStep01(Math.Min(x + 0.5, w - 0.5 - x) / (w * depth)) * SmoothStep01(Math.Min(y + 0.5, h - 0.5 - y) / (h * depth)),
            ImageEdgeFadeDirection.RadialVignette => (1.0 - Math.Sqrt(Math.Pow((x - ((w - 1) * 0.5)) / Math.Max(1.0, w * 0.5), 2) + Math.Pow((y - ((h - 1) * 0.5)) / Math.Max(1.0, h * 0.5), 2))) / depth,
            ImageEdgeFadeDirection.DiagonalTopLeftToBottomRight => (1.0 - ((((x + 0.5) / w) + ((y + 0.5) / h)) * 0.5)) / depth,
            ImageEdgeFadeDirection.DiagonalBottomLeftToTopRight => (1.0 - ((((x + 0.5) / w) + (1.0 - ((y + 0.5) / h))) * 0.5)) / depth,
            _ => 1.0
        };
        return eff.FadeDirection == ImageEdgeFadeDirection.AllEdges
            ? Math.Pow(Math.Clamp(t, 0.0, 1.0), eff.FadeSoftness)
            : Math.Pow(SmoothStep01(t), eff.FadeSoftness);
    }

    private static double SmoothStep01(double x) { double c = Math.Clamp(x, 0.0, 1.0); return c * c * (3.0 - (2.0 * c)); }
    private static byte ClampByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}
