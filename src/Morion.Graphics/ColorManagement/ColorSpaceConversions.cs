using System.Runtime.CompilerServices;

namespace Morion.Graphics.ColorManagement;

/// <summary>
/// 純託管零配置色彩空間數值轉換器（支援 sRGB ↔ CIE Lab (D65) / CIE Luv (D65) / HSV / HSL，
/// 含單值 <see cref="ColorF"/> 與批次 <see cref="Span{T}"/> <c>*Into</c> 入口）。
/// </summary>
public static class ColorSpaceConversions
{
    private const float LuvUn = 0.19793943f;
    private const float LuvVn = 0.46831096f;
    private const float LabDelta = 6f / 29f;

    /// <summary>將 sRGB <see cref="ColorF"/> 轉換為 HSV（H ∈ [0, 360)、S ∈ [0, 1]、V ∈ [0, 1]）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float H, float S, float V) SrgbToHsv(ColorF srgb)
    {
        float r = srgb.R, g = srgb.G, b = srgb.B;
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;
        float s = max > 0f ? delta / max : 0f;
        float h = 0f;
        if (delta > 0f)
        {
            if (max == r) h = 60f * ((g - b) / delta);
            else if (max == g) h = 120f + (60f * ((b - r) / delta));
            else h = 240f + (60f * ((r - g) / delta));
            if (h < 0f) h += 360f;
        }
        return (h, s, max);
    }

    /// <summary>將 HSV（H ∈ [0, 360)、S ∈ [0, 1]、V ∈ [0, 1]）轉換為 sRGB <see cref="ColorF"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ColorF HsvToSrgb(float h, float s, float v, float a = 1f)
    {
        if (!float.IsFinite(h) || !float.IsFinite(s) || !float.IsFinite(v))
            return new ColorF(0f, 0f, 0f, Math.Clamp(a, 0f, 1f));
        float hue = ((h % 360f) + 360f) % 360f;
        float sat = Math.Clamp(s, 0f, 1f);
        float val = Math.Clamp(v, 0f, 1f);
        float hp = hue / 60f;
        float c = val * sat;
        float x = c * (1f - MathF.Abs((hp % 2f) - 1f));
        float m = val - c;
        (float r, float g, float b) = SectorToRgb(hp, c, x);
        return new ColorF(r + m, g + m, b + m, a);
    }

    /// <summary>將 sRGB <see cref="ColorF"/> 轉換為 HSL（H ∈ [0, 360)、S ∈ [0, 1]、L ∈ [0, 1]）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float H, float S, float L) SrgbToHsl(ColorF srgb)
    {
        float r = srgb.R, g = srgb.G, b = srgb.B;
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;
        float sum = max + min;
        float l = 0.5f * sum;
        float h = 0f, s = 0f;
        if (delta > 0f)
        {
            s = l < 0.5f ? delta / sum : delta / (2f - sum);
            if (max == r) h = 60f * ((g - b) / delta);
            else if (max == g) h = 120f + (60f * ((b - r) / delta));
            else h = 240f + (60f * ((r - g) / delta));
            if (h < 0f) h += 360f;
        }
        return (h, s, l);
    }

    /// <summary>將 HSL（H ∈ [0, 360)、S ∈ [0, 1]、L ∈ [0, 1]）轉換為 sRGB <see cref="ColorF"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ColorF HslToSrgb(float h, float s, float l, float a = 1f)
    {
        if (!float.IsFinite(h) || !float.IsFinite(s) || !float.IsFinite(l))
            return new ColorF(0f, 0f, 0f, Math.Clamp(a, 0f, 1f));
        float hue = ((h % 360f) + 360f) % 360f;
        float sat = Math.Clamp(s, 0f, 1f);
        float lum = Math.Clamp(l, 0f, 1f);
        float hp = hue / 60f;
        float c = (1f - MathF.Abs((2f * lum) - 1f)) * sat;
        float x = c * (1f - MathF.Abs((hp % 2f) - 1f));
        float m = lum - (c * 0.5f);
        (float r, float g, float b) = SectorToRgb(hp, c, x);
        return new ColorF(r + m, g + m, b + m, a);
    }

    /// <summary>將 sRGB <see cref="ColorF"/> 轉換為 CIE L*a*b*（D65 白點）。</summary>
    public static (float L, float A, float B) SrgbToCieLab(ColorF srgb)
    {
        float r = ColorSpace.SrgbToLinear(Math.Clamp(srgb.R, 0f, 1f));
        float g = ColorSpace.SrgbToLinear(Math.Clamp(srgb.G, 0f, 1f));
        float b = ColorSpace.SrgbToLinear(Math.Clamp(srgb.B, 0f, 1f));
        (float x, float y, float z) = ColorSpace.Srgb.ToXyzD65.Transform(r, g, b);
        float fx = LabForward(x / 0.950456f);
        float fy = LabForward(y);
        float fz = LabForward(z / 1.088754f);
        return ((116f * fy) - 16f, 500f * (fx - fy), 200f * (fy - fz));
    }

    /// <summary>將 CIE L*a*b*（D65 白點）轉換為 sRGB <see cref="ColorF"/>。</summary>
    public static ColorF CieLabToSrgb(float l, float a, float b, float alpha = 1f)
    {
        if (!float.IsFinite(l) || !float.IsFinite(a) || !float.IsFinite(b))
            return new ColorF(0f, 0f, 0f, Math.Clamp(alpha, 0f, 1f));
        float fy = (l + 16f) / 116f;
        float fx = fy + (a / 500f);
        float fz = fy - (b / 200f);
        float x = LabInverse(fx) * 0.950456f;
        float y = LabInverse(fy);
        float z = LabInverse(fz) * 1.088754f;
        (float lr, float lg, float lb) = ColorSpace.Srgb.FromXyzD65.Transform(x, y, z);
        return new ColorF(
            ColorSpace.LinearToSrgb(Math.Clamp(lr, 0f, 1f)),
            ColorSpace.LinearToSrgb(Math.Clamp(lg, 0f, 1f)),
            ColorSpace.LinearToSrgb(Math.Clamp(lb, 0f, 1f)),
            alpha);
    }

    /// <summary>將 sRGB <see cref="ColorF"/> 轉換為 CIE L*u*v*（D65 白點）。</summary>
    public static (float L, float U, float V) SrgbToCieLuv(ColorF srgb)
    {
        float r = ColorSpace.SrgbToLinear(Math.Clamp(srgb.R, 0f, 1f));
        float g = ColorSpace.SrgbToLinear(Math.Clamp(srgb.G, 0f, 1f));
        float b = ColorSpace.SrgbToLinear(Math.Clamp(srgb.B, 0f, 1f));
        float vx = (0.412453f * r) + (0.357580f * g) + (0.180423f * b);
        float vy = (0.212671f * r) + (0.715160f * g) + (0.072169f * b);
        float vz = (0.019334f * r) + (0.119193f * g) + (0.950227f * b);
        float l = vy > 0.008856f ? (116f * MathF.Cbrt(vy)) - 16f : 903.3f * vy;
        float denom = vx + (15f * vy) + (3f * vz);
        if (denom <= 1e-12f || l <= 0f) return (l, 0f, 0f);
        float invD = 1f / denom;
        float u = 13f * l * ((4f * vx * invD) - LuvUn);
        float v = 13f * l * ((9f * vy * invD) - LuvVn);
        return (l, u, v);
    }

    /// <summary>將 CIE L*u*v*（D65 白點）轉換為 sRGB <see cref="ColorF"/>。</summary>
    public static ColorF CieLuvToSrgb(float l, float u, float v, float alpha = 1f)
    {
        if (!float.IsFinite(l) || !float.IsFinite(u) || !float.IsFinite(v) || l < 1e-5f)
            return new ColorF(0f, 0f, 0f, Math.Clamp(alpha, 0f, 1f));
        float inv13L = 1f / (13f * l);
        float up = (u * inv13L) + LuvUn;
        float vp = (v * inv13L) + LuvVn;
        float vy = l > 8f ? MathF.Pow((l + 16f) / 116f, 3f) : l / 903.3f;
        float vx = 0f, vz = 0f;
        if (MathF.Abs(vp) > 1e-8f)
        {
            float scale = vy / (4f * vp);
            vx = 9f * up * scale;
            vz = (12f - (3f * up) - (20f * vp)) * scale;
        }
        float lr = (3.240479f * vx) - (1.537150f * vy) - (0.498535f * vz);
        float lg = (-0.969256f * vx) + (1.875991f * vy) + (0.041556f * vz);
        float lb = (0.055648f * vx) - (0.204043f * vy) + (1.057311f * vz);
        return new ColorF(
            ColorSpace.LinearToSrgb(Math.Clamp(lr, 0f, 1f)),
            ColorSpace.LinearToSrgb(Math.Clamp(lg, 0f, 1f)),
            ColorSpace.LinearToSrgb(Math.Clamp(lb, 0f, 1f)),
            alpha);
    }

    /// <summary>將 3 通道 8-bit RGB/BGR 緩衝區批次零配置轉換為 CIE Lab 8-bit（L∈[0,255], a/b 偏移 +128）。</summary>
    public static void ConvertRgbToCieLab8Into(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, int srcChannels = 3, bool isBgr = false)
    {
        ValidateBatch(src, dst, pixelCount, srcChannels, 3);
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;
        for (int i = 0; i < pixelCount; i++)
        {
            int si = i * srcChannels;
            int di = i * 3;
            (float l, float a, float b) = SrgbToCieLab(new ColorF(src[si + rOff] / 255f, src[si + 1] / 255f, src[si + bOff] / 255f));
            dst[di] = ToByte(l * (255f / 100f));
            dst[di + 1] = ToByte(a + 128f);
            dst[di + 2] = ToByte(b + 128f);
        }
    }

    /// <summary>將 3 通道 8-bit CIE Lab（L∈[0,255], a/b 偏移 +128）批次零配置轉換回 RGB/BGR。</summary>
    public static void ConvertCieLab8ToRgbInto(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, int dstChannels = 3, bool isBgr = false)
    {
        ValidateBatch(src, dst, pixelCount, 3, dstChannels);
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;
        for (int i = 0; i < pixelCount; i++)
        {
            int si = i * 3;
            int di = i * dstChannels;
            ColorF c = CieLabToSrgb(src[si] * (100f / 255f), src[si + 1] - 128f, src[si + 2] - 128f);
            dst[di + rOff] = ToByte(c.R * 255f);
            dst[di + 1] = ToByte(c.G * 255f);
            dst[di + bOff] = ToByte(c.B * 255f);
            if (dstChannels == 4) dst[di + 3] = 255;
        }
    }

    /// <summary>將 3 通道 8-bit RGB/BGR 批次零配置轉換為全範圍 HSV（H∈[0,255]）。</summary>
    public static void ConvertRgbToHsvFull8Into(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, int srcChannels = 3, bool isBgr = false)
    {
        ValidateBatch(src, dst, pixelCount, srcChannels, 3);
        const float sector = 256f / 6f;
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;
        for (int i = 0; i < pixelCount; i++)
        {
            int si = i * srcChannels;
            int di = i * 3;
            int r = src[si + rOff], g = src[si + 1], b = src[si + bOff];
            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            int delta = max - min;
            int s = max == 0 ? 0 : ((delta * 255) + (max >> 1)) / max;
            float h;
            if (delta == 0) h = 0f;
            else if (max == r) h = sector * (g - b) / delta;
            else if (max == g) h = (2f * sector) + (sector * (b - r) / delta);
            else h = (4f * sector) + (sector * (r - g) / delta);
            if (h < 0f) h += 256f;
            dst[di] = (byte)((int)MathF.Round(h) & 255);
            dst[di + 1] = (byte)s;
            dst[di + 2] = (byte)max;
        }
    }

    /// <summary>將 3 通道全範圍 HSV（H∈[0,255]）批次零配置轉換回 8-bit RGB/BGR。</summary>
    public static void ConvertHsvFull8ToRgbInto(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, int dstChannels = 3, bool isBgr = false)
    {
        ValidateBatch(src, dst, pixelCount, 3, dstChannels);
        int rOff = isBgr ? 2 : 0;
        int bOff = isBgr ? 0 : 2;
        for (int i = 0; i < pixelCount; i++)
        {
            int si = i * 3;
            int di = i * dstChannels;
            ColorF c = HsvToSrgb(src[si] * (360f / 256f), src[si + 1] / 255f, src[si + 2] / 255f);
            dst[di + rOff] = ToByte(c.R * 255f);
            dst[di + 1] = ToByte(c.G * 255f);
            dst[di + bOff] = ToByte(c.B * 255f);
            if (dstChannels == 4) dst[di + 3] = 255;
        }
    }

    private static void ValidateBatch(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, int srcCh, int dstCh)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pixelCount);
        if (srcCh is not (3 or 4)) throw new ArgumentOutOfRangeException(nameof(srcCh));
        if (dstCh is not (3 or 4)) throw new ArgumentOutOfRangeException(nameof(dstCh));
        long srcNeed = (long)pixelCount * srcCh;
        long dstNeed = (long)pixelCount * dstCh;
        if (src.Length < srcNeed) throw new ArgumentException("Source buffer too small.", nameof(src));
        if (dst.Length < dstNeed) throw new ArgumentException("Destination buffer too small.", nameof(dst));
        if (src.Overlaps(dst)) throw new InvalidOperationException("Source and destination buffers must not overlap.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (float R, float G, float B) SectorToRgb(float hPrime, float c, float x)
    {
        if (hPrime < 1f) return (c, x, 0f);
        if (hPrime < 2f) return (x, c, 0f);
        if (hPrime < 3f) return (0f, c, x);
        if (hPrime < 4f) return (0f, x, c);
        if (hPrime < 5f) return (x, 0f, c);
        return (c, 0f, x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LabForward(float x) => x > 0.008856f ? MathF.Cbrt(x) : (7.787f * x) + (16f / 116f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LabInverse(float t) => t > LabDelta ? t * t * t : 3f * LabDelta * LabDelta * (t - (16f / 116f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v), 0f, 255f);
}
