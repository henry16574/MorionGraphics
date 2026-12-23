using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Surface;

public enum BlendMode : byte
{
    Clear = 0,
    Src = 1,
    Dst = 2,
    SrcOver = 3,
    DstOver = 4,
    SrcIn = 5,
    DstIn = 6,
    SrcOut = 7,
    DstOut = 8,
    SrcATop = 9,
    DstATop = 10,
    Xor = 11,
    Plus = 12,
    Modulate = 13,
    Screen = 14,
    Overlay = 15,
    Darken = 16,
    Lighten = 17,
    ColorDodge = 18,
    ColorBurn = 19,
    HardLight = 20,
    SoftLight = 21,
    Difference = 22,
    Exclusion = 23,
    Multiply = 24,
    Hue = 25,
    Saturation = 26,
    Color = 27,
    Luminosity = 28
}

/// <summary>自訂像素混合器介面（對標 Skia <c>SKBlender</c>）。</summary>
public interface IBlender
{
    ColorF Blend(ColorF dstStraight, ColorF srcStraight);
}

/// <summary>實作完整 29 種 Porter-Duff 與 W3C Compositing &amp; Blending 模式。</summary>
public static partial class PixelBlender
{
    public static ColorF Blend(ColorF dstStraight, ColorF srcStraight, BlendMode mode, bool linearSpace = false)
    {
        if (linearSpace)
        {
            dstStraight = new ColorF(
                ColorSpace.SrgbToLinear(dstStraight.R),
                ColorSpace.SrgbToLinear(dstStraight.G),
                ColorSpace.SrgbToLinear(dstStraight.B),
                dstStraight.A);
            srcStraight = new ColorF(
                ColorSpace.SrgbToLinear(srcStraight.R),
                ColorSpace.SrgbToLinear(srcStraight.G),
                ColorSpace.SrgbToLinear(srcStraight.B),
                srcStraight.A);
        }

        ColorF outStraight = BlendCore(dstStraight.Clamp01(), srcStraight.Clamp01(), mode);

        if (linearSpace)
        {
            outStraight = new ColorF(
                ColorSpace.LinearToSrgb(outStraight.R),
                ColorSpace.LinearToSrgb(outStraight.G),
                ColorSpace.LinearToSrgb(outStraight.B),
                outStraight.A);
        }
        return outStraight.Clamp01();
    }

    public static void BlendRgba8888(byte[] buffer, int di, Color src, BlendMode mode = BlendMode.SrcOver, IBlender? customBlender = null)
    {
        if (customBlender is not null)
        {
            var dstF = new ColorF(buffer[di] / 255f, buffer[di + 1] / 255f, buffer[di + 2] / 255f, buffer[di + 3] / 255f);
            var srcF = ColorF.FromColor(src);
            Color res = customBlender.Blend(dstF, srcF).Clamp01().ToColor();
            buffer[di] = res.R;
            buffer[di + 1] = res.G;
            buffer[di + 2] = res.B;
            buffer[di + 3] = res.A;
            return;
        }

        if (mode == BlendMode.SrcOver)
        {
            SoftwareGraphicsRasterizer.BlendPixel(buffer, di, src);
            return;
        }

        if (mode == BlendMode.Src)
        {
            buffer[di] = src.R;
            buffer[di + 1] = src.G;
            buffer[di + 2] = src.B;
            buffer[di + 3] = src.A;
            return;
        }

        if (mode == BlendMode.Dst) return;

        if (mode == BlendMode.Clear)
        {
            buffer[di] = buffer[di + 1] = buffer[di + 2] = buffer[di + 3] = 0;
            return;
        }

        var d = new ColorF(buffer[di] / 255f, buffer[di + 1] / 255f, buffer[di + 2] / 255f, buffer[di + 3] / 255f);
        var s = new ColorF(src.R / 255f, src.G / 255f, src.B / 255f, src.A / 255f);
        Color outC = BlendCore(d, s, mode).Clamp01().ToColor();
        buffer[di] = outC.R;
        buffer[di + 1] = outC.G;
        buffer[di + 2] = outC.B;
        buffer[di + 3] = outC.A;
    }

    private static ColorF BlendCore(ColorF dst, ColorF src, BlendMode mode)
    {
        float sa = src.A, da = dst.A;
        float sr = src.R * sa, sg = src.G * sa, sb = src.B * sa;
        float dr = dst.R * da, dg = dst.G * da, db = dst.B * da;

        switch (mode)
        {
            case BlendMode.Clear: return ColorF.Transparent;
            case BlendMode.Src: return src;
            case BlendMode.Dst: return dst;

            case BlendMode.SrcOver:
                return Unpremul(sr + (dr * (1f - sa)), sg + (dg * (1f - sa)), sb + (db * (1f - sa)), sa + (da * (1f - sa)));

            case BlendMode.DstOver:
                return Unpremul(dr + (sr * (1f - da)), dg + (sg * (1f - da)), db + (sb * (1f - da)), da + (sa * (1f - da)));

            case BlendMode.SrcIn:
                return Unpremul(sr * da, sg * da, sb * da, sa * da);

            case BlendMode.DstIn:
                return Unpremul(dr * sa, dg * sa, db * sa, da * sa);

            case BlendMode.SrcOut:
                return Unpremul(sr * (1f - da), sg * (1f - da), sb * (1f - da), sa * (1f - da));

            case BlendMode.DstOut:
                return Unpremul(dr * (1f - sa), dg * (1f - sa), db * (1f - sa), da * (1f - sa));

            case BlendMode.SrcATop:
                return Unpremul((sr * da) + (dr * (1f - sa)), (sg * da) + (dg * (1f - sa)), (sb * da) + (db * (1f - sa)), da);

            case BlendMode.DstATop:
                return Unpremul((dr * sa) + (sr * (1f - da)), (dg * sa) + (sg * (1f - da)), (db * sa) + (sb * (1f - da)), sa);

            case BlendMode.Xor:
                return Unpremul((sr * (1f - da)) + (dr * (1f - sa)), (sg * (1f - da)) + (dg * (1f - sa)), (sb * (1f - da)) + (db * (1f - sa)), (sa * (1f - da)) + (da * (1f - sa)));

            case BlendMode.Plus:
                return Unpremul(MathF.Min(1f, sr + dr), MathF.Min(1f, sg + dg), MathF.Min(1f, sb + db), MathF.Min(1f, sa + da));

            case BlendMode.Modulate:
                return Unpremul(sr * dr, sg * dg, sb * db, sa * da);
        }

        // 不可分離 HSL 模式
        if (mode is BlendMode.Hue or BlendMode.Saturation or BlendMode.Color or BlendMode.Luminosity)
        {
            (float br, float bg, float bb) = BlendNonSeparable(dst.R, dst.G, dst.B, src.R, src.G, src.B, mode);
            return CompositeW3C(dr, dg, db, da, sr, sg, sb, sa, br, bg, bb);
        }

        // 可分離混合模式
        float cr = BlendChannel(dst.R, src.R, mode);
        float cg = BlendChannel(dst.G, src.G, mode);
        float cb = BlendChannel(dst.B, src.B, mode);
        return CompositeW3C(dr, dg, db, da, sr, sg, sb, sa, cr, cg, cb);
    }

    private static ColorF CompositeW3C(float dr, float dg, float db, float da, float sr, float sg, float sb, float sa, float br, float bg, float bb)
    {
        float outA = sa + (da * (1f - sa));
        float outR = (sr * (1f - da)) + (dr * (1f - sa)) + (sa * da * br);
        float outG = (sg * (1f - da)) + (dg * (1f - sa)) + (sa * da * bg);
        float outB = (sb * (1f - da)) + (db * (1f - sa)) + (sa * da * bb);
        return Unpremul(outR, outG, outB, outA);
    }

    private static float BlendChannel(float cb, float cs, BlendMode mode) => mode switch
    {
        BlendMode.Screen => cb + cs - (cb * cs),
        BlendMode.Overlay => cb <= 0.5f ? (2f * cb * cs) : (1f - (2f * (1f - cb) * (1f - cs))),
        BlendMode.Darken => MathF.Min(cb, cs),
        BlendMode.Lighten => MathF.Max(cb, cs),
        BlendMode.ColorDodge => cb <= 0f ? 0f : (cs >= 1f ? 1f : MathF.Min(1f, cb / MathF.Max(1e-5f, 1f - cs))),
        BlendMode.ColorBurn => cb >= 1f ? 1f : (cs <= 0f ? 0f : 1f - MathF.Min(1f, (1f - cb) / MathF.Max(1e-5f, cs))),
        BlendMode.HardLight => cs <= 0.5f ? (2f * cb * cs) : (1f - (2f * (1f - cb) * (1f - cs))),
        BlendMode.SoftLight => SoftLightChannel(cb, cs),
        BlendMode.Difference => MathF.Abs(cb - cs),
        BlendMode.Exclusion => cb + cs - (2f * cb * cs),
        BlendMode.Multiply => cb * cs,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported BlendMode.")
    };

    private static float SoftLightChannel(float cb, float cs)
    {
        if (cs <= 0.5f) return cb - ((1f - (2f * cs)) * cb * (1f - cb));
        float d = cb <= 0.25f ? ((((16f * cb) - 12f) * cb) + 4f) * cb : MathF.Sqrt(cb);
        return cb + (((2f * cs) - 1f) * (d - cb));
    }

    private static (float R, float G, float B) BlendNonSeparable(float dr, float dg, float db, float sr, float sg, float sb, BlendMode mode) => mode switch
    {
        BlendMode.Hue => SetLum(SetSat(sr, sg, sb, GetSat(dr, dg, db)), GetLum(dr, dg, db)),
        BlendMode.Saturation => SetLum(SetSat(dr, dg, db, GetSat(sr, sg, sb)), GetLum(dr, dg, db)),
        BlendMode.Color => SetLum((sr, sg, sb), GetLum(dr, dg, db)),
        BlendMode.Luminosity => SetLum((dr, dg, db), GetLum(sr, sg, sb)),
        _ => (sr, sg, sb)
    };

    private static float GetLum(float r, float g, float b) => (0.3f * r) + (0.59f * g) + (0.11f * b);

    private static float GetSat(float r, float g, float b) =>
        MathF.Max(r, MathF.Max(g, b)) - MathF.Min(r, MathF.Min(g, b));

    private static (float R, float G, float B) SetLum((float R, float G, float B) c, float lum)
    {
        float d = lum - GetLum(c.R, c.G, c.B);
        return ClipColor(c.R + d, c.G + d, c.B + d);
    }

    private static (float R, float G, float B) ClipColor(float r, float g, float b)
    {
        float l = GetLum(r, g, b);
        float n = MathF.Min(r, MathF.Min(g, b));
        float x = MathF.Max(r, MathF.Max(g, b));
        if (n < 0f)
        {
            float den = MathF.Max(1e-5f, l - n);
            r = l + (((r - l) * l) / den);
            g = l + (((g - l) * l) / den);
            b = l + (((b - l) * l) / den);
        }
        if (x > 1f)
        {
            float den = MathF.Max(1e-5f, x - l);
            r = l + (((r - l) * (1f - l)) / den);
            g = l + (((g - l) * (1f - l)) / den);
            b = l + (((b - l) * (1f - l)) / den);
        }
        return (r, g, b);
    }

    private static (float R, float G, float B) SetSat(float r, float g, float b, float s)
    {
        float min = MathF.Min(r, MathF.Min(g, b));
        float max = MathF.Max(r, MathF.Max(g, b));
        if (max - min <= 1e-5f) return (0f, 0f, 0f);
        float scale = s / (max - min);
        return ((r - min) * scale, (g - min) * scale, (b - min) * scale);
    }

    private static ColorF Unpremul(float pr, float pg, float pb, float a)
    {
        if (a <= 1e-6f) return ColorF.Transparent;
        float inv = 1f / a;
        return new ColorF(pr * inv, pg * inv, pb * inv, a);
    }
}
