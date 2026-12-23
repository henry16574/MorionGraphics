using System.Globalization;

using System.Runtime.CompilerServices;

namespace Morion.Graphics;

/// <summary>4 位元組 RGBA 不可變色彩結構（支援 HEX 解析與隱式轉型為純色 <see cref="Brush"/>）。</summary>
public readonly record struct Color(byte R, byte G, byte B, byte A = 255)
{
    public static Color Transparent => new(0, 0, 0, 0);
    public static Color Black => new(0, 0, 0, 255);
    public static Color White => new(255, 255, 255, 255);

    public static Color Rgb(byte r, byte g, byte b) => new(r, g, b, 255);
    public static Color Rgba(byte r, byte g, byte b, byte a) => new(r, g, b, a);

    public Color WithAlpha(byte alpha) => new(R, G, B, alpha);

    public Color ScaleAlpha(float factor)
    {
        float clamped = Math.Clamp(factor, 0f, 1f);
        return new Color(R, G, B, (byte)Math.Clamp(MathF.Round(A * clamped), 0f, 255f));
    }

    public static Color Lerp(Color a, Color b, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return new Color(
            (byte)Math.Clamp(MathF.Round(a.R + ((b.R - a.R) * k)), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(a.G + ((b.G - a.G) * k)), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(a.B + ((b.B - a.B) * k)), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(a.A + ((b.A - a.A) * k)), 0f, 255f));
    }

    public string ToHexRgb() => string.Create(CultureInfo.InvariantCulture, $"#{R:X2}{G:X2}{B:X2}");
    /// <summary>輸出 CSS <c>#RRGGBBAA</c> 格式字串。</summary>
    public string ToHexRgba() => string.Create(CultureInfo.InvariantCulture, $"#{R:X2}{G:X2}{B:X2}{A:X2}");

    /// <summary>輸出 WPF / ARGB <c>#AARRGGBB</c> 格式字串（對應 <see cref="FromHex"/> / <see cref="TryParseHex"/> 預設順序）。</summary>
    public string ToHexArgb() => string.Create(CultureInfo.InvariantCulture, $"#{A:X2}{R:X2}{G:X2}{B:X2}");

    /// <summary>解析 CSS <c>#RGBA</c> 或 <c>#RRGGBBAA</c>（以及 <c>#RGB</c>/<c>#RRGGBB</c>）十六進位色彩字串。</summary>
    public static Color FromHexRgba(string hex)
    {
        if (!TryParseHexRgba(hex, out Color c))
        {
            throw new FormatException($"Invalid RGBA hex color '{hex}'.");
        }
        return c;
    }

    /// <summary>嘗試解析 CSS <c>#RGBA</c> 或 <c>#RRGGBBAA</c>（以及 <c>#RGB</c>/<c>#RRGGBB</c>）十六進位色彩字串。</summary>
    public static bool TryParseHexRgba(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#') span = span[1..];

        if (span.Length == 3)
        {
            if (!TryHexDigit(span[0], out byte r) || !TryHexDigit(span[1], out byte g) || !TryHexDigit(span[2], out byte b))
                return false;
            color = new Color((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
            return true;
        }

        if (span.Length == 4)
        {
            if (!TryHexDigit(span[0], out byte r) || !TryHexDigit(span[1], out byte g) || !TryHexDigit(span[2], out byte b) || !TryHexDigit(span[3], out byte a))
                return false;
            color = new Color((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
            return true;
        }

        if (span.Length == 6)
        {
            if (!byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
                !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
                !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                return false;
            color = new Color(r, g, b, 255);
            return true;
        }

        if (span.Length == 8)
        {
            if (!byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
                !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
                !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b) ||
                !byte.TryParse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a))
                return false;
            color = new Color(r, g, b, a);
            return true;
        }

        return false;
    }

    public static Color FromHex(string hex)
    {
        if (!TryParseHex(hex, out Color c))
        {
            throw new FormatException($"Invalid hex color '{hex}'.");
        }
        return c;
    }

    public static bool TryParseHex(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#') span = span[1..];

        if (span.Length == 3)
        {
            if (!TryHexDigit(span[0], out byte r) || !TryHexDigit(span[1], out byte g) || !TryHexDigit(span[2], out byte b))
                return false;
            color = new Color((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
            return true;
        }

        if (span.Length == 4)
        {
            if (!TryHexDigit(span[0], out byte a) || !TryHexDigit(span[1], out byte r) || !TryHexDigit(span[2], out byte g) || !TryHexDigit(span[3], out byte b))
                return false;
            color = new Color((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
            return true;
        }

        if (span.Length == 6)
        {
            if (!byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
                !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
                !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                return false;
            color = new Color(r, g, b, 255);
            return true;
        }

        if (span.Length == 8)
        {
            if (!byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a) ||
                !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
                !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
                !byte.TryParse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                return false;
            color = new Color(r, g, b, a);
            return true;
        }

        return false;
    }

    private static bool TryHexDigit(char ch, out byte value)
    {
        if (ch is >= '0' and <= '9') { value = (byte)(ch - '0'); return true; }
        if (ch is >= 'a' and <= 'f') { value = (byte)(ch - 'a' + 10); return true; }
        if (ch is >= 'A' and <= 'F') { value = (byte)(ch - 'A' + 10); return true; }
        value = 0;
        return false;
    }

    public static implicit operator Brush(Color color) => Brush.Solid(color);
}

public readonly record struct PointF(float X, float Y)
{
    public static PointF Zero => new(0f, 0f);
}

public readonly record struct PointI(int X, int Y)
{
    public static PointI Zero => new(0, 0);
}

public readonly record struct SizeF(float Width, float Height)
{
    public static SizeF Empty => new(0f, 0f);
}

public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public static RectI Empty => new(0, 0, 0, 0);
    public int Left => X;
    public int Top => Y;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int px, int py) => px >= X && py >= Y && px < Right && py < Bottom;

    public RectI Intersect(RectI other)
    {
        int x1 = Math.Max(X, other.X);
        int y1 = Math.Max(Y, other.Y);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        return x2 <= x1 || y2 <= y1 ? Empty : new RectI(x1, y1, x2 - x1, y2 - y1);
    }

    public RectI Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);

    public RectI Union(RectI other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        int x1 = Math.Min(X, other.X);
        int y1 = Math.Min(Y, other.Y);
        int x2 = Math.Max(Right, other.Right);
        int y2 = Math.Max(Bottom, other.Bottom);
        return new RectI(x1, y1, x2 - x1, y2 - y1);
    }

    public static RectI FromLtrb(int left, int top, int right, int bottom) =>
        new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    public RectF ToRectF() => new(X, Y, Width, Height);
}

public readonly record struct RectF(float X, float Y, float Width, float Height)
{
    public static RectF Empty => new(0f, 0f, 0f, 0f);
    public float Left => X;
    public float Top => Y;
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float MidX => X + (Width * 0.5f);
    public float MidY => Y + (Height * 0.5f);
    public PointF Center => new(MidX, MidY);
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public static RectF FromLtrb(float left, float top, float right, float bottom) =>
        new(left, top, MathF.Max(0f, right - left), MathF.Max(0f, bottom - top));

    public RectF Offset(float dx, float dy) => new(X + dx, Y + dy, Width, Height);

    public bool Contains(float px, float py) =>
        px >= X && py >= Y && px <= Right && py <= Bottom;

    public bool Contains(PointF pt) => Contains(pt.X, pt.Y);

    public RectF Inflate(float dx, float dy) =>
        new(X - dx, Y - dy, Math.Max(0f, Width + (dx * 2f)), Math.Max(0f, Height + (dy * 2f)));

    public RectF Intersect(RectF other)
    {
        float x1 = MathF.Max(X, other.X);
        float y1 = MathF.Max(Y, other.Y);
        float x2 = MathF.Min(Right, other.Right);
        float y2 = MathF.Min(Bottom, other.Bottom);
        return x2 <= x1 || y2 <= y1 ? Empty : new RectF(x1, y1, x2 - x1, y2 - y1);
    }

    public RectF Union(RectF other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        float x1 = MathF.Min(X, other.X);
        float y1 = MathF.Min(Y, other.Y);
        float x2 = MathF.Max(Right, other.Right);
        float y2 = MathF.Max(Bottom, other.Bottom);
        return new RectF(x1, y1, x2 - x1, y2 - y1);
    }
}

/// <summary>2D 仿射變換矩陣（值型別 24 bytes，無 Heap 配置）。</summary>
public readonly record struct Transform2D(
    float M11, float M12,
    float M21, float M22,
    float Tx, float Ty)
{
    public static Transform2D Identity => new(1f, 0f, 0f, 1f, 0f, 0f);

    public bool IsIdentity =>
        MathF.Abs(M11 - 1f) < 1e-5f && MathF.Abs(M22 - 1f) < 1e-5f &&
        MathF.Abs(M12) < 1e-5f && MathF.Abs(M21) < 1e-5f &&
        MathF.Abs(Tx) < 1e-5f && MathF.Abs(Ty) < 1e-5f;

    public bool IsScaleTranslationOnly =>
        MathF.Abs(M12) < 1e-5f && MathF.Abs(M21) < 1e-5f;

    public float Determinant => (M11 * M22) - (M12 * M21);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Transform2D CreateTranslation(float dx, float dy) =>
        new(1f, 0f, 0f, 1f, dx, dy);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Transform2D CreateScale(float sx, float sy, float cx = 0f, float cy = 0f) =>
        new(sx, 0f, 0f, sy, cx * (1f - sx), cy * (1f - sy));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Transform2D CreateSkew(float kx, float ky, float cx = 0f, float cy = 0f) =>
        new(1f, ky, kx, 1f, -cy * kx, -cx * ky);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Transform2D CreateRotationDegrees(float degrees, float cx = 0f, float cy = 0f)
    {
        float rad = degrees * (MathF.PI / 180f);
        (float s, float c) = MathF.SinCos(rad);
        float tx = (cx == 0f && cy == 0f) ? 0f : cx - (cx * c) + (cy * s);
        float ty = (cx == 0f && cy == 0f) ? 0f : cy - (cx * s) - (cy * c);
        return new(c, s, -s, c, tx, ty);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Transform2D Multiply(in Transform2D a, in Transform2D b) =>
        new(
            (a.M11 * b.M11) + (a.M12 * b.M21),
            (a.M11 * b.M12) + (a.M12 * b.M22),
            (a.M21 * b.M11) + (a.M22 * b.M21),
            (a.M21 * b.M12) + (a.M22 * b.M22),
            (a.Tx * b.M11) + (a.Ty * b.M21) + b.Tx,
            (a.Tx * b.M12) + (a.Ty * b.M22) + b.Ty);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryInvert(out Transform2D inverse)
    {
        float det = Determinant;
        if (MathF.Abs(det) < 1e-10f)
        {
            inverse = default;
            return false;
        }
        float inv = 1f / det;
        float m11 = M22 * inv;
        float m12 = -M12 * inv;
        float m21 = -M21 * inv;
        float m22 = M11 * inv;
        float tx = -((Tx * m11) + (Ty * m21));
        float ty = -((Tx * m12) + (Ty * m22));
        inverse = new Transform2D(m11, m12, m21, m22, tx, ty);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PointF TransformPoint(PointF p) =>
        new((p.X * M11) + (p.Y * M21) + Tx, (p.X * M12) + (p.Y * M22) + Ty);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PointF MapVector(PointF v) =>
        new((v.X * M11) + (v.Y * M21), (v.X * M12) + (v.Y * M22));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RectF MapRect(RectF r)
    {
        if (IsIdentity) return r;
        PointF p0 = TransformPoint(new PointF(r.Left, r.Top));
        PointF p1 = TransformPoint(new PointF(r.Right, r.Top));
        PointF p2 = TransformPoint(new PointF(r.Right, r.Bottom));
        PointF p3 = TransformPoint(new PointF(r.Left, r.Bottom));
        float minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        float minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        float maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        float maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        return new RectF(minX, minY, maxX - minX, maxY - minY);
    }
}
