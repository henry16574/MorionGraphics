using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Filters;

public enum HighContrastInvertStyle : byte
{
    NoInvert = 0,
    InvertBrightness = 1,
    InvertLightness = 2
}

/// <summary>像素色彩濾鏡（對標 Skia <c>SKColorFilter</c>）：支援 4×5 ColorMatrix、HSLA 矩陣、LUT 查表、BlendMode 著色、光照、亮度遮罩與串聯組合。</summary>
public abstract class ColorFilter
{
    public abstract ColorF Apply(ColorF color);

    internal abstract void WritePayload(ref RecordedPicture.FastBinaryWriter w);

    internal virtual bool TryGetColorMatrix(out float[] matrix)
    {
        matrix = [];
        return false;
    }

    internal virtual bool TryGetTables(out byte[]? a, out byte[]? r, out byte[]? g, out byte[]? b)
    {
        a = r = g = b = null;
        return false;
    }

    internal static void WriteTo(ref RecordedPicture.FastBinaryWriter w, ColorFilter? filter)
    {
        if (filter is null)
        {
            w.WriteByte(0);
            return;
        }
        filter.WritePayload(ref w);
    }

    internal static ColorFilter? ReadFrom(ref RecordedPicture.FastBinaryReader br, int depth = 0)
    {
        if (depth > 32)
            throw new InvalidDataException("ColorFilter nesting depth exceeded.");

        byte tag = br.ReadByte();
        if (tag == 0) return null;

        switch (tag)
        {
            case 1:
            {
                Span<float> m = stackalloc float[20];
                for (int i = 0; i < 20; i++) m[i] = br.ReadSingle();
                return new ColorMatrixFilter(m);
            }
            case 2:
            {
                Span<byte> a = stackalloc byte[256];
                Span<byte> r = stackalloc byte[256];
                Span<byte> g = stackalloc byte[256];
                Span<byte> b = stackalloc byte[256];
                bool hasA = ReadOptionalLut256(ref br, a);
                bool hasR = ReadOptionalLut256(ref br, r);
                bool hasG = ReadOptionalLut256(ref br, g);
                bool hasB = ReadOptionalLut256(ref br, b);
                return new TableColorFilter(
                    hasA ? a : [],
                    hasR ? r : [],
                    hasG ? g : [],
                    hasB ? b : []);
            }
            case 3:
            {
                Span<float> m = stackalloc float[20];
                for (int i = 0; i < 20; i++) m[i] = br.ReadSingle();
                return new HslaColorMatrixFilter(m);
            }
            case 4:
            {
                var src = new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var mode = (BlendMode)br.ReadByte();
                return new BlendModeColorFilter(src, mode);
            }
            case 5:
            {
                var mul = new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var add = new ColorF(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                return new LightingColorFilter(mul, add);
            }
            case 6:
                return new LumaColorFilter();
            case 7:
                return new GammaColorFilter(br.ReadBool());
            case 8:
            {
                bool gray = br.ReadBool();
                var inv = (HighContrastInvertStyle)br.ReadByte();
                float contrast = br.ReadSingle();
                return new HighContrastColorFilter(gray, inv, contrast);
            }
            case 9:
            {
                ColorFilter? outer = ReadFrom(ref br, depth + 1);
                ColorFilter? inner = ReadFrom(ref br, depth + 1);
                return outer is not null && inner is not null
                    ? new ComposeColorFilter(outer, inner)
                    : outer ?? inner;
            }
            case 10:
            {
                float t = br.ReadSingle();
                ColorFilter? dst = ReadFrom(ref br, depth + 1);
                ColorFilter? src = ReadFrom(ref br, depth + 1);
                return dst is not null && src is not null
                    ? new LerpColorFilter(t, dst, src)
                    : dst ?? src;
            }
            default:
                throw new InvalidDataException($"Unknown serialized ColorFilter tag: {tag}.");
        }
    }

    private static void WriteOptionalLut256(ref RecordedPicture.FastBinaryWriter w, byte[]? lut)
    {
        if (lut is { Length: 256 })
        {
            w.WriteBool(true);
            w.WriteBytes(lut);
        }
        else
        {
            w.WriteBool(false);
        }
    }

    private static bool ReadOptionalLut256(ref RecordedPicture.FastBinaryReader br, scoped Span<byte> dst)
    {
        if (!br.ReadBool()) return false;
        br.ReadBytes(256).CopyTo(dst);
        return true;
    }

    public static ColorFilter CreateColorMatrix(ReadOnlySpan<float> matrix20) => new ColorMatrixFilter(matrix20);

    public static ColorFilter CreateHslaColorMatrix(ReadOnlySpan<float> matrix20) => new HslaColorMatrixFilter(matrix20);

    public static ColorFilter CreateTable(ReadOnlySpan<byte> table256) =>
        new TableColorFilter(table256, table256, table256, table256);

    public static ColorFilter CreateTableArgb(ReadOnlySpan<byte> a, ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b) =>
        new TableColorFilter(a, r, g, b);

    public static ColorFilter CreateBlendMode(Color color, BlendMode mode) =>
        new BlendModeColorFilter(ColorF.FromColor(color), mode);

    public static ColorFilter CreateLighting(Color multiply, Color add) =>
        new LightingColorFilter(ColorF.FromColor(multiply), ColorF.FromColor(add));

    public static ColorFilter CreateLumaColor() => new LumaColorFilter();

    public static ColorFilter CreateSrgbToLinearGamma() => new GammaColorFilter(toLinear: true);

    public static ColorFilter CreateLinearToSrgbGamma() => new GammaColorFilter(toLinear: false);

    public static ColorFilter CreateHighContrast(bool grayscale = false, HighContrastInvertStyle invertStyle = HighContrastInvertStyle.NoInvert, float contrast = 0f) =>
        new HighContrastColorFilter(grayscale, invertStyle, contrast);

    public static ColorFilter CreateCompose(ColorFilter outer, ColorFilter inner) =>
        new ComposeColorFilter(outer, inner);

    public static ColorFilter CreateLerp(float t, ColorFilter dst, ColorFilter src) =>
        new LerpColorFilter(t, dst, src);

    private sealed class ColorMatrixFilter : ColorFilter
    {
        private readonly float[] _m;
        public ColorMatrixFilter(ReadOnlySpan<float> m)
        {
            if (m.Length != 20) throw new ArgumentException("Color matrix must have exactly 20 floats (4x5).", nameof(m));
            _m = m.ToArray();
        }

        internal override bool TryGetColorMatrix(out float[] matrix)
        {
            matrix = _m;
            return true;
        }

        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(1);
            for (int i = 0; i < 20; i++) w.WriteSingle(_m[i]);
        }

        public override ColorF Apply(ColorF c)
        {
            float r = (_m[0] * c.R) + (_m[1] * c.G) + (_m[2] * c.B) + (_m[3] * c.A) + _m[4];
            float g = (_m[5] * c.R) + (_m[6] * c.G) + (_m[7] * c.B) + (_m[8] * c.A) + _m[9];
            float b = (_m[10] * c.R) + (_m[11] * c.G) + (_m[12] * c.B) + (_m[13] * c.A) + _m[14];
            float a = (_m[15] * c.R) + (_m[16] * c.G) + (_m[17] * c.B) + (_m[18] * c.A) + _m[19];
            return new ColorF(r, g, b, a).Clamp01();
        }
    }

    private sealed class HslaColorMatrixFilter : ColorFilter
    {
        private readonly float[] _m;
        public HslaColorMatrixFilter(ReadOnlySpan<float> m)
        {
            if (m.Length != 20) throw new ArgumentException("HSLA matrix must have exactly 20 floats.", nameof(m));
            _m = m.ToArray();
        }

        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(3);
            for (int i = 0; i < 20; i++) w.WriteSingle(_m[i]);
        }

        public override ColorF Apply(ColorF c)
        {
            (float h, float s, float l) = RgbToHsl(c.R, c.G, c.B);
            float nh = ((_m[0] * h) + (_m[1] * s) + (_m[2] * l) + (_m[3] * c.A) + _m[4]) % 1f;
            if (nh < 0f) nh += 1f;
            float ns = Math.Clamp((_m[5] * h) + (_m[6] * s) + (_m[7] * l) + (_m[8] * c.A) + _m[9], 0f, 1f);
            float nl = Math.Clamp((_m[10] * h) + (_m[11] * s) + (_m[12] * l) + (_m[13] * c.A) + _m[14], 0f, 1f);
            float na = Math.Clamp((_m[15] * h) + (_m[16] * s) + (_m[17] * l) + (_m[18] * c.A) + _m[19], 0f, 1f);
            (float r, float g, float b) = HslToRgb(nh, ns, nl);
            return new ColorF(r, g, b, na);
        }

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

    private sealed class TableColorFilter : ColorFilter
    {
        private readonly byte[]? _a, _r, _g, _b;
        public TableColorFilter(ReadOnlySpan<byte> a, ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b)
        {
            if (a.Length is not (0 or 256)) throw new ArgumentException("Alpha LUT must be empty or 256 bytes.", nameof(a));
            if (r.Length is not (0 or 256)) throw new ArgumentException("Red LUT must be empty or 256 bytes.", nameof(r));
            if (g.Length is not (0 or 256)) throw new ArgumentException("Green LUT must be empty or 256 bytes.", nameof(g));
            if (b.Length is not (0 or 256)) throw new ArgumentException("Blue LUT must be empty or 256 bytes.", nameof(b));
            _a = a.Length == 256 ? a.ToArray() : null;
            _r = r.Length == 256 ? r.ToArray() : null;
            _g = g.Length == 256 ? g.ToArray() : null;
            _b = b.Length == 256 ? b.ToArray() : null;
        }

        internal override bool TryGetTables(out byte[]? a, out byte[]? r, out byte[]? g, out byte[]? b)
        {
            a = _a; r = _r; g = _g; b = _b;
            return true;
        }

        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(2);
            WriteOptionalLut256(ref w, _a);
            WriteOptionalLut256(ref w, _r);
            WriteOptionalLut256(ref w, _g);
            WriteOptionalLut256(ref w, _b);
        }

        public override ColorF Apply(ColorF c)
        {
            Color b8 = c.ToColor();
            return new ColorF(
                (_r is not null ? _r[b8.R] : b8.R) / 255f,
                (_g is not null ? _g[b8.G] : b8.G) / 255f,
                (_b is not null ? _b[b8.B] : b8.B) / 255f,
                (_a is not null ? _a[b8.A] : b8.A) / 255f);
        }
    }

    private sealed class BlendModeColorFilter(ColorF src, BlendMode mode) : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(4);
            w.WriteSingle(src.R); w.WriteSingle(src.G); w.WriteSingle(src.B); w.WriteSingle(src.A);
            w.WriteByte((byte)mode);
        }

        public override ColorF Apply(ColorF color) => PixelBlender.Blend(color, src, mode);
    }

    private sealed class LightingColorFilter(ColorF mul, ColorF add) : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(5);
            w.WriteSingle(mul.R); w.WriteSingle(mul.G); w.WriteSingle(mul.B); w.WriteSingle(mul.A);
            w.WriteSingle(add.R); w.WriteSingle(add.G); w.WriteSingle(add.B); w.WriteSingle(add.A);
        }

        public override ColorF Apply(ColorF c) => new ColorF(
            (c.R * mul.R) + add.R,
            (c.G * mul.G) + add.G,
            (c.B * mul.B) + add.B,
            c.A).Clamp01();
    }

    private sealed class LumaColorFilter : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w) => w.WriteByte(6);

        public override ColorF Apply(ColorF c)
        {
            float luma = Math.Clamp((0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B), 0f, 1f);
            return new ColorF(0f, 0f, 0f, luma);
        }
    }

    private sealed class GammaColorFilter(bool toLinear) : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(7);
            w.WriteBool(toLinear);
        }

        public override ColorF Apply(ColorF c) => toLinear
            ? new ColorF(ColorSpace.SrgbToLinear(c.R), ColorSpace.SrgbToLinear(c.G), ColorSpace.SrgbToLinear(c.B), c.A)
            : new ColorF(ColorSpace.LinearToSrgb(c.R), ColorSpace.LinearToSrgb(c.G), ColorSpace.LinearToSrgb(c.B), c.A);
    }

    private sealed class HighContrastColorFilter(bool grayscale, HighContrastInvertStyle invert, float contrast) : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(8);
            w.WriteBool(grayscale);
            w.WriteByte((byte)invert);
            w.WriteSingle(contrast);
        }

        public override ColorF Apply(ColorF c)
        {
            float r = c.R, g = c.G, b = c.B;
            if (grayscale)
            {
                float l = (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
                r = g = b = l;
            }
            if (invert == HighContrastInvertStyle.InvertBrightness)
            {
                r = 1f - r; g = 1f - g; b = 1f - b;
            }
            else if (invert == HighContrastInvertStyle.InvertLightness)
            {
                float maxC = MathF.Max(r, MathF.Max(g, b));
                float minC = MathF.Min(r, MathF.Min(g, b));
                float l = (maxC + minC) * 0.5f;
                float d = maxC - minC;
                float denom = 1f - MathF.Abs((2f * l) - 1f);
                float s = d < 1e-6f || denom <= 1e-6f ? 0f : d / denom;
                float newL = 1f - l;
                if (s < 1e-6f)
                {
                    r = g = b = newL;
                }
                else
                {
                    float h;
                    if (MathF.Abs(maxC - r) < 1e-6f) h = ((g - b) / d) % 6f;
                    else if (MathF.Abs(maxC - g) < 1e-6f) h = ((b - r) / d) + 2f;
                    else h = ((r - g) / d) + 4f;
                    if (h < 0f) h += 6f;
                    float cVal = (1f - MathF.Abs((2f * newL) - 1f)) * s;
                    float xVal = cVal * (1f - MathF.Abs((h % 2f) - 1f));
                    float m = newL - (cVal * 0.5f);
                    (r, g, b) = ((int)h) switch
                    {
                        0 => (cVal + m, xVal + m, m),
                        1 => (xVal + m, cVal + m, m),
                        2 => (m, cVal + m, xVal + m),
                        3 => (m, xVal + m, cVal + m),
                        4 => (xVal + m, m, cVal + m),
                        _ => (cVal + m, m, xVal + m)
                    };
                }
            }
            float cf = Math.Clamp(contrast, -1f, 1f);
            float scale = cf >= 0f ? 1f + (cf * 4f) : 1f + cf;
            return new ColorF(
                ((r - 0.5f) * scale) + 0.5f,
                ((g - 0.5f) * scale) + 0.5f,
                ((b - 0.5f) * scale) + 0.5f,
                c.A).Clamp01();
        }
    }

    private sealed class ComposeColorFilter(ColorFilter outer, ColorFilter inner) : ColorFilter
    {
        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(9);
            WriteTo(ref w, outer);
            WriteTo(ref w, inner);
        }

        public override ColorF Apply(ColorF color) => outer.Apply(inner.Apply(color));
    }

    private sealed class LerpColorFilter(float t, ColorFilter dst, ColorFilter src) : ColorFilter
    {
        private readonly float _t = Math.Clamp(t, 0f, 1f);

        internal override void WritePayload(ref RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(10);
            w.WriteSingle(_t);
            WriteTo(ref w, dst);
            WriteTo(ref w, src);
        }

        public override ColorF Apply(ColorF color) => ColorF.Lerp(dst.Apply(color), src.Apply(color), _t);
    }
}
