using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Layers;

/// <summary>非破壞調整圖層運算引擎（支援亮度/對比、曝光、HSL、色階、負片、色調分離、閾值、色彩平衡與自訂濾鏡；LUT 全數配置於 Stack）。</summary>
public static class LayerAdjustmentEvaluator
{
    public static void Apply(
        byte[] rgba,
        int width,
        int height,
        LayerAdjustment adjustment,
        float opacity = 1f,
        byte[]? maskCoverage = null,
        RectI? clipRect = null) =>
        ApplyCore(rgba, width, height, adjustment, opacity, maskCoverage, maskStride: 1, maskChannelOffset: 0, clipRect);

    internal static void ApplyCore(
        byte[] rgba,
        int width,
        int height,
        LayerAdjustment adjustment,
        float opacity,
        byte[]? maskCoverage,
        int maskStride,
        int maskChannelOffset,
        RectI? clipRect)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(adjustment);
        int count = checked(width * height);
        if (rgba.Length < count * 4) throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        float op = Math.Clamp(opacity, 0f, 1f);
        if (op <= 0f) return;

        RectI roi = (clipRect ?? new RectI(0, 0, width, height)).Intersect(new RectI(0, 0, width, height));
        if (roi.IsEmpty) return;

        switch (adjustment.Kind)
        {
            case LayerAdjustmentKind.BrightnessContrast:
                ApplyBrightnessContrast(rgba, width, roi, adjustment.ParamA, adjustment.ParamB, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.Exposure:
                ApplyExposure(rgba, width, roi, adjustment.ParamA, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.HueSaturationLightness:
                ApplyHsl(rgba, width, roi, adjustment.ParamA, adjustment.ParamB, adjustment.ParamC, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.Levels:
                ApplyLevels(rgba, width, roi, adjustment, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.Invert:
                ApplyInvert(rgba, width, roi, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.Posterize:
                ApplyPosterize(rgba, width, roi, (int)MathF.Round(adjustment.ParamA), op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.Threshold:
                ApplyThreshold(rgba, width, roi, Math.Clamp(adjustment.ParamA, 0f, 1f), op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.ColorBalance:
                ApplyColorBalance(rgba, width, roi, adjustment, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.CustomColorFilter:
                ApplyCustomColorFilter(rgba, width, roi, adjustment.ColorFilter, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.CustomImageFilter:
                ApplyCustomImageFilter(rgba, width, height, roi, adjustment.ImageFilter, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            case LayerAdjustmentKind.AutoWhiteBalance:
                ApplyAutoWhiteBalance(rgba, width, roi, adjustment, op, maskCoverage, maskStride, maskChannelOffset);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(adjustment), adjustment.Kind, $"Unsupported LayerAdjustmentKind: {adjustment.Kind}");
        }
    }

    private static void ApplyBrightnessContrast(byte[] rgba, int width, RectI roi, float brightness, float contrast, float op, byte[]? mask, int maskStride, int maskOff)
    {
        float b = Math.Clamp(brightness, -1f, 1f);
        float c = Math.Clamp(contrast, -1f, 1f);
        float factor = c >= 0f ? 1f + (c * 3f) : 1f + c;
        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            float v = (i / 255f) + b;
            v = ((v - 0.5f) * factor) + 0.5f;
            lut[i] = ToByte(v);
        }
        ApplyRgbLut(rgba, width, roi, lut, op, mask, maskStride, maskOff);
    }

    private static void ApplyExposure(byte[] rgba, int width, RectI roi, float ev, float op, byte[]? mask, int maskStride, int maskOff)
    {
        float gain = MathF.Pow(2f, Math.Clamp(ev, -10f, 10f));
        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = ToByte((i / 255f) * gain);
        }
        ApplyRgbLut(rgba, width, roi, lut, op, mask, maskStride, maskOff);
    }

    private static void ApplyLevels(byte[] rgba, int width, RectI roi, LayerAdjustment adj, float op, byte[]? mask, int maskStride, int maskOff)
    {
        float inBlack = Math.Clamp(adj.ParamA, 0f, 0.99f);
        float gamma = Math.Clamp(adj.ParamB, 0.05f, 10f);
        float inWhite = Math.Clamp(adj.ParamC, inBlack + 0.01f, 1f);
        float outBlack = Math.Clamp(adj.ParamD, 0f, 1f);
        float outWhite = Math.Clamp(adj.ParamE, 0f, 1f);
        float invSpan = 1f / (inWhite - inBlack);
        float invGamma = 1f / gamma;

        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            float norm = Math.Clamp(((i / 255f) - inBlack) * invSpan, 0f, 1f);
            float mid = MathF.Pow(norm, invGamma);
            lut[i] = ToByte(outBlack + ((outWhite - outBlack) * mid));
        }
        ApplyRgbLut(rgba, width, roi, lut, op, mask, maskStride, maskOff);
    }

    private static void ApplyInvert(byte[] rgba, int width, RectI roi, float op, byte[]? mask, int maskStride, int maskOff)
    {
        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)(255 - i);
        ApplyRgbLut(rgba, width, roi, lut, op, mask, maskStride, maskOff);
    }

    private static void ApplyPosterize(byte[] rgba, int width, RectI roi, int levels, float op, byte[]? mask, int maskStride, int maskOff)
    {
        int n = Math.Clamp(levels, 2, 255);
        float step = n - 1;
        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            float q = MathF.Round((i / 255f) * step) / step;
            lut[i] = ToByte(q);
        }
        ApplyRgbLut(rgba, width, roi, lut, op, mask, maskStride, maskOff);
    }

    private static void ApplyThreshold(byte[] rgba, int width, RectI roi, float threshold, float op, byte[]? mask, int maskStride, int maskOff)
    {
        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                float w = mask is not null ? op * (mask[(pxIdx * maskStride) + maskOff] / 255f) : op;
                if (w <= 0f) continue;
                int bi = pxIdx * 4;
                float luma = ((0.2126f * rgba[bi]) + (0.7152f * rgba[bi + 1]) + (0.0722f * rgba[bi + 2])) / 255f;
                float tv = luma >= threshold ? 255f : 0f;
                rgba[bi] = LerpByte(rgba[bi], tv, w);
                rgba[bi + 1] = LerpByte(rgba[bi + 1], tv, w);
                rgba[bi + 2] = LerpByte(rgba[bi + 2], tv, w);
            }
        }
    }

    private static void ApplyHsl(byte[] rgba, int width, RectI roi, float hueDeg, float satDelta, float lightDelta, float op, byte[]? mask, int maskStride, int maskOff)
    {
        float hShift = (hueDeg / 360f) % 1f;
        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                float w = mask is not null ? op * (mask[(pxIdx * maskStride) + maskOff] / 255f) : op;
                if (w <= 0f) continue;
                int bi = pxIdx * 4;
                (float h, float s, float l) = RgbToHsl(rgba[bi] / 255f, rgba[bi + 1] / 255f, rgba[bi + 2] / 255f);
                h = (h + hShift) % 1f;
                if (h < 0f) h += 1f;
                s = Math.Clamp(s + satDelta, 0f, 1f);
                l = Math.Clamp(l + lightDelta, 0f, 1f);
                (float nr, float ng, float nb) = HslToRgb(h, s, l);
                rgba[bi] = LerpByte(rgba[bi], nr * 255f, w);
                rgba[bi + 1] = LerpByte(rgba[bi + 1], ng * 255f, w);
                rgba[bi + 2] = LerpByte(rgba[bi + 2], nb * 255f, w);
            }
        }
    }

    private static void ApplyColorBalance(byte[] rgba, int width, RectI roi, LayerAdjustment adj, float op, byte[]? mask, int maskStride, int maskOff)
    {
        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                float w = mask is not null ? op * (mask[(pxIdx * maskStride) + maskOff] / 255f) : op;
                if (w <= 0f) continue;
                int bi = pxIdx * 4;
                float r = rgba[bi] / 255f;
                float g = rgba[bi + 1] / 255f;
                float b = rgba[bi + 2] / 255f;
                float luma = (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
                float ws = Math.Clamp(1f - (luma * 2f), 0f, 1f);
                float wh = Math.Clamp((luma - 0.5f) * 2f, 0f, 1f);
                float wm = Math.Clamp(1f - ws - wh, 0f, 1f);

                float nr = Math.Clamp(r + (adj.ParamA * ws) + (adj.ParamD * wm) + (adj.ParamG * wh), 0f, 1f);
                float ng = Math.Clamp(g + (adj.ParamB * ws) + (adj.ParamE * wm) + (adj.ParamH * wh), 0f, 1f);
                float nb = Math.Clamp(b + (adj.ParamC * ws) + (adj.ParamF * wm) + (adj.ParamI * wh), 0f, 1f);

                rgba[bi] = LerpByte(rgba[bi], nr * 255f, w);
                rgba[bi + 1] = LerpByte(rgba[bi + 1], ng * 255f, w);
                rgba[bi + 2] = LerpByte(rgba[bi + 2], nb * 255f, w);
            }
        }
    }

    private static void ApplyCustomColorFilter(byte[] rgba, int width, RectI roi, Filters.ColorFilter? filter, float op, byte[]? mask, int maskStride, int maskOff)
    {
        if (filter is null) return;
        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                float w = mask is not null ? op * (mask[(pxIdx * maskStride) + maskOff] / 255f) : op;
                if (w <= 0f) continue;
                int bi = pxIdx * 4;
                var cf = new ColorF(rgba[bi] / 255f, rgba[bi + 1] / 255f, rgba[bi + 2] / 255f, rgba[bi + 3] / 255f);
                ColorF res = filter.Apply(cf).Clamp01();
                rgba[bi] = LerpByte(rgba[bi], res.R * 255f, w);
                rgba[bi + 1] = LerpByte(rgba[bi + 1], res.G * 255f, w);
                rgba[bi + 2] = LerpByte(rgba[bi + 2], res.B * 255f, w);
                rgba[bi + 3] = LerpByte(rgba[bi + 3], res.A * 255f, w);
            }
        }
    }

    private static void ApplyCustomImageFilter(byte[] rgba, int width, int height, RectI roi, Filters.ImageFilter? filter, float op, byte[]? mask, int maskStride, int maskOff)
    {
        if (filter is null) return;
        int len = checked(width * height * 4);
        byte[] srcCopy = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Buffer.BlockCopy(rgba, 0, srcCopy, 0, len);
            RgbaImage processed = filter.Process(new RgbaImage(width, height, srcCopy, true));
            byte[] pbuf = processed.RgbaPixels;
            int op255 = (int)Math.Clamp(MathF.Round(op * 255f), 0f, 255f);
            for (int y = roi.Top; y < roi.Bottom; y++)
            {
                int row = y * width;
                for (int x = roi.Left; x < roi.Right; x++)
                {
                    int pxIdx = row + x;
                    int w = mask is not null ? Div255(op255 * mask[(pxIdx * maskStride) + maskOff]) : op255;
                    if (w <= 0) continue;
                    int bi = pxIdx * 4;
                    int inv = 255 - w;
                    rgba[bi] = (byte)Div255((rgba[bi] * inv) + (pbuf[bi] * w));
                    rgba[bi + 1] = (byte)Div255((rgba[bi + 1] * inv) + (pbuf[bi + 1] * w));
                    rgba[bi + 2] = (byte)Div255((rgba[bi + 2] * inv) + (pbuf[bi + 2] * w));
                    rgba[bi + 3] = (byte)Div255((rgba[bi + 3] * inv) + (pbuf[bi + 3] * w));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcCopy);
        }
    }

    private static void ApplyRgbLut(byte[] rgba, int width, RectI roi, ReadOnlySpan<byte> lut, float op, byte[]? mask, int maskStride, int maskOff)
    {
        ref byte pRef = ref MemoryMarshal.GetArrayDataReference(rgba);
        ref byte lRef = ref MemoryMarshal.GetReference(lut);

        if (mask is null && op >= 0.9999f)
        {
            for (int y = roi.Top; y < roi.Bottom; y++)
            {
                int bi = ((y * width) + roi.Left) * 4;
                int end = ((y * width) + roi.Right) * 4;
                for (; bi < end; bi += 4)
                {
                    Unsafe.Add(ref pRef, bi) = Unsafe.Add(ref lRef, Unsafe.Add(ref pRef, bi));
                    Unsafe.Add(ref pRef, bi + 1) = Unsafe.Add(ref lRef, Unsafe.Add(ref pRef, bi + 1));
                    Unsafe.Add(ref pRef, bi + 2) = Unsafe.Add(ref lRef, Unsafe.Add(ref pRef, bi + 2));
                }
            }
            return;
        }

        int op255 = (int)Math.Clamp(MathF.Round(op * 255f), 0f, 255f);
        if (op255 <= 0) return;

        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                int w = mask is not null ? Div255(op255 * mask[(pxIdx * maskStride) + maskOff]) : op255;
                if (w <= 0) continue;
                int bi = pxIdx * 4;
                int r = Unsafe.Add(ref pRef, bi);
                int g = Unsafe.Add(ref pRef, bi + 1);
                int b = Unsafe.Add(ref pRef, bi + 2);
                int inv = 255 - w;
                Unsafe.Add(ref pRef, bi) = (byte)Div255((r * inv) + (Unsafe.Add(ref lRef, r) * w));
                Unsafe.Add(ref pRef, bi + 1) = (byte)Div255((g * inv) + (Unsafe.Add(ref lRef, g) * w));
                Unsafe.Add(ref pRef, bi + 2) = (byte)Div255((b * inv) + (Unsafe.Add(ref lRef, b) * w));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Div255(int v)
    {
        int t = v + 128;
        return (t + (t >> 8)) >> 8;
    }

    private static byte ToByte(float value01) =>
        (byte)Math.Clamp(MathF.Round(value01 * 255f), 0f, 255f);

    private static void ApplyAutoWhiteBalance(
        byte[] rgba, int width, RectI roi, LayerAdjustment adj, float op, byte[]? mask, int maskStride, int maskOff)
    {
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(checked(roi.Width * roi.Height * 4));
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(checked(roi.Width * roi.Height * 4));
        try
        {
            int rw = roi.Width, rh = roi.Height;
            int rowBytes = rw * 4;
            for (int y = 0; y < rh; y++)
            {
                rgba.AsSpan(((roi.Top + y) * width + roi.Left) * 4, rowBytes).CopyTo(srcBuf.AsSpan(y * rowBytes, rowBytes));
            }
            var mode = (int)MathF.Round(adj.ParamA) == (int)Effects.AutoWhiteBalanceMode.GrayWorld
                ? Effects.AutoWhiteBalanceMode.GrayWorld
                : Effects.AutoWhiteBalanceMode.Simple;
            if (mode == Effects.AutoWhiteBalanceMode.GrayWorld)
            {
                float sat = float.IsFinite(adj.ParamB) && adj.ParamB > 0f && adj.ParamB <= 1f ? adj.ParamB : 0.9f;
                Effects.AutoWhiteBalance.GrayWorldInto(srcBuf.AsSpan(0, rw * rh * 4), rw, rh, 4, rowBytes, dstBuf.AsSpan(0, rw * rh * 4), rowBytes, sat);
            }
            else
            {
                float clip = float.IsFinite(adj.ParamB) && adj.ParamB >= 0f && adj.ParamB < 50f ? adj.ParamB : 1f;
                Effects.AutoWhiteBalance.SimpleInto(srcBuf.AsSpan(0, rw * rh * 4), rw, rh, 4, rowBytes, dstBuf.AsSpan(0, rw * rh * 4), rowBytes, clip);
            }

            for (int y = 0; y < rh; y++)
            {
                int dy = roi.Top + y;
                int dstRowBase = y * rowBytes;
                int imgRow = dy * width;
                for (int x = 0; x < rw; x++)
                {
                    int dx = roi.Left + x;
                    int idx = imgRow + dx;
                    float w = op * (mask is null ? 1f : mask[(idx * maskStride) + maskOff] / 255f);
                    if (w <= 0f) continue;
                    int bi = idx * 4;
                    int di = dstRowBase + (x * 4);
                    rgba[bi] = LerpByte(rgba[bi], dstBuf[di], w);
                    rgba[bi + 1] = LerpByte(rgba[bi + 1], dstBuf[di + 1], w);
                    rgba[bi + 2] = LerpByte(rgba[bi + 2], dstBuf[di + 2], w);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(dstBuf, clearArray: false);
            ArrayPool<byte>.Shared.Return(srcBuf, clearArray: false);
        }
    }

    private static byte LerpByte(byte orig, float target, float weight) =>
        (byte)Math.Clamp(MathF.Round(orig + ((target - orig) * weight)), 0f, 255f);

    private static (float H, float S, float L) RgbToHsl(float r, float g, float b)
    {
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float l = (max + min) * 0.5f;
        float d = max - min;
        if (d <= 1e-6f) return (0f, 0f, l);
        float s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        float h;
        if (max == r) h = ((g - b) / d) + (g < b ? 6f : 0f);
        else if (max == g) h = ((b - r) / d) + 2f;
        else h = ((r - g) / d) + 4f;
        return (h / 6f, s, l);
    }

    private static (float R, float G, float B) HslToRgb(float h, float s, float l)
    {
        if (s <= 1e-6f) return (l, l, l);
        float q = l < 0.5f ? l * (1f + s) : l + s - (l * s);
        float p = (2f * l) - q;
        return (Hue2Rgb(p, q, h + (1f / 3f)), Hue2Rgb(p, q, h), Hue2Rgb(p, q, h - (1f / 3f)));
    }

    private static float Hue2Rgb(float p, float q, float t)
    {
        if (t < 0f) t += 1f;
        if (t > 1f) t -= 1f;
        if (t < 1f / 6f) return p + ((q - p) * 6f * t);
        if (t < 0.5f) return q;
        if (t < 2f / 3f) return p + ((q - p) * ((2f / 3f) - t) * 6f);
        return p;
    }
}
