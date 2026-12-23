using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Layers;

/// <summary>非破壞圖層樣式渲染管線（外陰影、外發光、內發光、色彩覆蓋與 Outside/Inside/Center 描邊）。</summary>
public static class LayerEffectsRenderer
{
    public static byte[] Apply(byte[] sourceRgba, int width, int height, LayerEffects? effects, float fillOpacity = 1f)
    {
        ArgumentNullException.ThrowIfNull(sourceRgba);
        int len = checked(width * height * 4);
        float clampedFill = Math.Clamp(fillOpacity, 0f, 1f);

        if (effects is null || !effects.HasAnyActiveEffect)
        {
            byte[] plain = sourceRgba.AsSpan(0, len).ToArray();
            if (clampedFill < 0.9999f) ScaleAlpha(plain, clampedFill);
            return plain;
        }

        byte[] output = new byte[len];
        byte[] srcAlpha = ExtractAlpha(sourceRgba, width, height);

        // 1. 外陰影（置於圖層本體下方）
        if (effects.DropShadow is { Enabled: true } shadow)
        {
            byte[] shAlpha = shadow.Spread > 0f
                ? MorphAlpha(srcAlpha, width, height, (int)MathF.Ceiling(shadow.Spread), dilate: true)
                : srcAlpha;
            if (shadow.BlurRadius > 0f) shAlpha = BlurAlpha(shAlpha, width, height, shadow.BlurRadius);
            int ox = (int)MathF.Round(shadow.OffsetX);
            int oy = (int)MathF.Round(shadow.OffsetY);
            CompositeTintedAlpha(output, width, height, shAlpha, shadow.EffectiveColor, ox, oy, BlendMode.SrcOver);
        }

        // 2. 外發光（置於圖層本體下方）
        if (effects.OuterGlow is { Enabled: true, Radius: > 0f, Intensity: > 0f } outerGlow)
        {
            byte[] glowAlpha = BlurAlpha(srcAlpha, width, height, outerGlow.Radius);
            Color gc = outerGlow.EffectiveColor.ScaleAlpha(Math.Clamp(outerGlow.Intensity, 0f, 1f));
            CompositeTintedAlpha(output, width, height, glowAlpha, gc, 0, 0, BlendMode.SrcOver);
        }

        // 3. 圖層本體（套用 FillOpacity）
        byte[] body = sourceRgba.AsSpan(0, len).ToArray();
        if (clampedFill < 0.9999f) ScaleAlpha(body, clampedFill);

        // 4. 色彩覆蓋（獨立於 FillOpacity，裁切至圖層本體 Alpha）
        if (effects.ColorOverlay is { Enabled: true, Opacity: > 0f } overlay)
        {
            ApplyColorOverlay(body, sourceRgba, srcAlpha, overlay);
        }

        // 5. 內發光（僅繪製於圖層本體內部邊緣）
        if (effects.InnerGlow is { Enabled: true, Radius: > 0f, Intensity: > 0f } innerGlow)
        {
            byte[] invAlpha = new byte[srcAlpha.Length];
            for (int i = 0; i < srcAlpha.Length; i++) invAlpha[i] = (byte)(255 - srcAlpha[i]);
            byte[] blurredInv = BlurAlpha(invAlpha, width, height, innerGlow.Radius);
            Color ic = innerGlow.EffectiveColor;
            float intensity = Math.Clamp(innerGlow.Intensity, 0f, 1f);
            for (int i = 0; i < srcAlpha.Length; i++)
            {
                if (srcAlpha[i] == 0 || blurredInv[i] == 0) continue;
                int effA = (int)MathF.Round((blurredInv[i] * srcAlpha[i] / 255f) * (ic.A / 255f) * intensity);
                if (effA <= 0) continue;
                SoftwareGraphicsRasterizer.BlendPixel(body, i * 4, ic.WithAlpha((byte)Math.Clamp(effA, 0, 255)));
            }
        }

        // 合成圖層本體至 output
        for (int i = 0; i < srcAlpha.Length; i++)
        {
            int bi = i * 4;
            if (body[bi + 3] == 0) continue;
            SoftwareGraphicsRasterizer.BlendPixel(output, bi, new Color(body[bi], body[bi + 1], body[bi + 2], body[bi + 3]));
        }

        // 6. 描邊（Outside / Inside / Center）
        if (effects.Stroke is { Enabled: true, Width: > 0f } stroke)
        {
            byte[] strokeMask = BuildStrokeMask(srcAlpha, width, height, stroke.Width, stroke.Position);
            CompositeTintedAlpha(output, width, height, strokeMask, stroke.EffectiveColor, 0, 0, BlendMode.SrcOver);
        }

        return output;
    }

    private static byte[] BuildStrokeMask(byte[] srcAlpha, int width, int height, float strokeWidth, LayerStrokePosition position)
    {
        int w = Math.Max(1, (int)MathF.Ceiling(strokeWidth));
        byte[] result = new byte[srcAlpha.Length];

        switch (position)
        {
            case LayerStrokePosition.Outside:
            {
                byte[] dilated = MorphAlpha(srcAlpha, width, height, w, dilate: true);
                for (int i = 0; i < result.Length; i++)
                    result[i] = (byte)Math.Max(0, dilated[i] - srcAlpha[i]);
                break;
            }
            case LayerStrokePosition.Inside:
            {
                byte[] eroded = MorphAlpha(srcAlpha, width, height, w, dilate: false);
                for (int i = 0; i < result.Length; i++)
                    result[i] = (byte)Math.Max(0, srcAlpha[i] - eroded[i]);
                break;
            }
            case LayerStrokePosition.Center:
            {
                int halfOut = Math.Max(1, (int)MathF.Ceiling(strokeWidth * 0.5f));
                int halfIn = Math.Max(1, (int)MathF.Floor(strokeWidth * 0.5f));
                byte[] dilated = MorphAlpha(srcAlpha, width, height, halfOut, dilate: true);
                byte[] eroded = MorphAlpha(srcAlpha, width, height, halfIn, dilate: false);
                for (int i = 0; i < result.Length; i++)
                    result[i] = (byte)Math.Max(0, dilated[i] - eroded[i]);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(position), position, $"Unsupported LayerStrokePosition: {position}");
        }

        return result;
    }

    private static void ApplyColorOverlay(byte[] body, byte[] sourceRgba, byte[] srcAlpha, LayerColorOverlayEffect overlay)
    {
        float ovA = (overlay.Color.A / 255f) * Math.Clamp(overlay.Opacity, 0f, 1f);
        var ovColor = new ColorF(overlay.Color.R / 255f, overlay.Color.G / 255f, overlay.Color.B / 255f, ovA);
        for (int i = 0; i < srcAlpha.Length; i++)
        {
            byte sa = srcAlpha[i];
            if (sa == 0) continue;
            int bi = i * 4;
            var dst = new ColorF(sourceRgba[bi] / 255f, sourceRgba[bi + 1] / 255f, sourceRgba[bi + 2] / 255f, 1f);
            ColorF res = PixelBlender.Blend(dst, ovColor, overlay.BlendMode);
            byte ovEffA = (byte)Math.Clamp(MathF.Round(sa * ovA), 0f, 255f);
            if (body[bi + 3] == 0)
            {
                body[bi] = (byte)Math.Clamp(MathF.Round(res.R * 255f), 0f, 255f);
                body[bi + 1] = (byte)Math.Clamp(MathF.Round(res.G * 255f), 0f, 255f);
                body[bi + 2] = (byte)Math.Clamp(MathF.Round(res.B * 255f), 0f, 255f);
                body[bi + 3] = ovEffA;
            }
            else
            {
                Color blended = new Color(
                    (byte)Math.Clamp(MathF.Round(res.R * 255f), 0f, 255f),
                    (byte)Math.Clamp(MathF.Round(res.G * 255f), 0f, 255f),
                    (byte)Math.Clamp(MathF.Round(res.B * 255f), 0f, 255f),
                    ovEffA);
                SoftwareGraphicsRasterizer.BlendPixel(body, bi, blended);
            }
        }
    }

    private static void CompositeTintedAlpha(
        byte[] dst, int width, int height, byte[] mask, Color color, int offsetX, int offsetY, BlendMode mode)
    {
        float cA = color.A / 255f;
        for (int y = 0; y < height; y++)
        {
            int sy = y - offsetY;
            if ((uint)sy >= (uint)height) continue;
            int srcRow = sy * width;
            int dstRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int sx = x - offsetX;
                if ((uint)sx >= (uint)width) continue;
                byte ma = mask[srcRow + sx];
                if (ma == 0) continue;
                byte effA = (byte)Math.Clamp(MathF.Round(ma * cA), 0f, 255f);
                if (effA == 0) continue;
                PixelBlender.BlendRgba8888(dst, (dstRow + x) * 4, color.WithAlpha(effA), mode);
            }
        }
    }

    private static byte[] ExtractAlpha(byte[] rgba, int width, int height)
    {
        byte[] alpha = new byte[width * height];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = rgba[(i * 4) + 3];
        return alpha;
    }

    private static void ScaleAlpha(byte[] rgba, float factor)
    {
        int pxCount = rgba.Length / 4;
        for (int i = 0; i < pxCount; i++)
        {
            int ai = (i * 4) + 3;
            rgba[ai] = (byte)Math.Clamp(MathF.Round(rgba[ai] * factor), 0f, 255f);
        }
    }

    private static byte[] BlurAlpha(byte[] alpha, int width, int height, float radius)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < alpha.Length; i++) rgba[(i * 4) + 3] = alpha[i];
        float sigma = Math.Max(0.5f, radius * 0.6f);
        RgbaImage blurred = ImageFilter.CreateBlur(sigma, sigma, Shaders.TileMode.Decal).Process(new RgbaImage(width, height, rgba, true));
        return ExtractAlpha(blurred.RgbaPixels, width, height);
    }

    private static byte[] MorphAlpha(byte[] alpha, int width, int height, int radius, bool dilate)
    {
        if (radius <= 0) return (byte[])alpha.Clone();
        radius = Math.Min(radius, 128);
        byte[] outA = new byte[alpha.Length];
        long r2 = (long)radius * radius;
        for (int y = 0; y < height; y++)
        {
            int y0 = Math.Max(0, y - radius);
            int y1 = Math.Min(height - 1, y + radius);
            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Max(0, x - radius);
                int x1 = Math.Min(width - 1, x + radius);
                byte best = dilate ? (byte)0 : (byte)255;
                for (int ky = y0; ky <= y1; ky++)
                {
                    int dy = ky - y;
                    int row = ky * width;
                    for (int kx = x0; kx <= x1; kx++)
                    {
                        int dx = kx - x;
                        if ((dx * dx) + (dy * dy) > r2) continue;
                        byte v = alpha[row + kx];
                        if (dilate) { if (v > best) best = v; }
                        else { if (v < best) best = v; }
                    }
                }
                outA[(y * width) + x] = best;
            }
        }
        return outA;
    }
}
