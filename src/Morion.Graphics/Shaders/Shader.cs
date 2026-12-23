using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Shaders;

public enum TileMode : byte
{
    Clamp = 0,
    Repeat = 1,
    Mirror = 2,
    Decal = 3
}

/// <summary>抽象著色器基底（對標 Skia <c>SKShader</c>），支援局部變換矩陣與各種漸層／影像／雜訊／SkSL 實作。</summary>
public abstract class Shader
{
    private Transform2D _localMatrix;
    private Transform2D _inverseLocalMatrix;
    private bool _hasLocalMatrix;

    protected Shader(Transform2D? localMatrix = null)
    {
        if (localMatrix.HasValue && !localMatrix.Value.IsIdentity)
        {
            _localMatrix = localMatrix.Value;
            _hasLocalMatrix = _localMatrix.TryInvert(out _inverseLocalMatrix);
        }
        else
        {
            _localMatrix = Transform2D.Identity;
            _inverseLocalMatrix = Transform2D.Identity;
            _hasLocalMatrix = false;
        }
    }

    internal void SetLocalMatrix(in Transform2D localMatrix)
    {
        if (!localMatrix.IsIdentity && localMatrix.TryInvert(out Transform2D inv))
        {
            _localMatrix = localMatrix;
            _inverseLocalMatrix = inv;
            _hasLocalMatrix = true;
        }
        else
        {
            _localMatrix = Transform2D.Identity;
            _inverseLocalMatrix = Transform2D.Identity;
            _hasLocalMatrix = false;
        }
    }

    public Transform2D LocalMatrix => _localMatrix;
    internal Transform2D InverseLocalMatrix => _inverseLocalMatrix;
    internal bool HasLocalMatrix => _hasLocalMatrix;

    public ColorF Sample(float x, float y)
    {
        if (_hasLocalMatrix)
        {
            PointF p = _inverseLocalMatrix.TransformPoint(new PointF(x, y));
            return SampleLocal(p.X, p.Y);
        }
        return SampleLocal(x, y);
    }

    protected abstract ColorF SampleLocal(float x, float y);

    public static SolidColorShader CreateColor(Color color) => new(ColorF.FromColor(color));
    public static SolidColorShader CreateColor(ColorF color) => new(color);

    public static LinearGradientShader CreateLinearGradient(
        PointF start, PointF end, ReadOnlySpan<GradientStop> stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null) =>
        new(start, end, stops.ToArray(), tileMode, localMatrix);

    public static RadialGradientShader CreateRadialGradient(
        PointF center, float radius, ReadOnlySpan<GradientStop> stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null) =>
        new(center, radius, stops.ToArray(), tileMode, localMatrix);

    public static SweepGradientShader CreateSweepGradient(
        PointF center, ReadOnlySpan<GradientStop> stops, float startAngleDegrees = 0f, float endAngleDegrees = 360f, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null) =>
        new(center, stops.ToArray(), startAngleDegrees, endAngleDegrees, tileMode, localMatrix);

    public static TwoPointConicalGradientShader CreateTwoPointConicalGradient(
        PointF start, float startRadius, PointF end, float endRadius, ReadOnlySpan<GradientStop> stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null) =>
        new(start, startRadius, end, endRadius, stops.ToArray(), tileMode, localMatrix);

    public static ImagePatternShader CreateImage(
        RgbaImage image, TileMode tileX = TileMode.Repeat, TileMode tileY = TileMode.Repeat, SamplingOptions? sampling = null, Transform2D? localMatrix = null) =>
        new(image, tileX, tileY, sampling ?? SamplingOptions.Bilinear, localMatrix);

    public static PerlinNoiseShader CreatePerlinNoiseFractal(float baseFrequencyX, float baseFrequencyY, int numOctaves, float seed, PointI? tileSize = null) =>
        new(baseFrequencyX, baseFrequencyY, numOctaves, seed, isTurbulence: false, tileSize);

    public static PerlinNoiseShader CreatePerlinNoiseTurbulence(float baseFrequencyX, float baseFrequencyY, int numOctaves, float seed, PointI? tileSize = null) =>
        new(baseFrequencyX, baseFrequencyY, numOctaves, seed, isTurbulence: true, tileSize);

    public static ComposeBlendShader CreateCompose(Shader dst, Shader src, BlendMode mode) =>
        new(dst, src, mode);

    protected static bool TryApplyTile(float t, TileMode mode, out float tiledT)
    {
        switch (mode)
        {
            case TileMode.Clamp:
                tiledT = Math.Clamp(t, 0f, 1f);
                return true;
            case TileMode.Repeat:
                tiledT = t - MathF.Floor(t);
                return true;
            case TileMode.Mirror:
            {
                float period = t - (2f * MathF.Floor(t * 0.5f));
                tiledT = period <= 1f ? period : 2f - period;
                return true;
            }
            case TileMode.Decal:
                if (t < 0f || t > 1f)
                {
                    tiledT = 0f;
                    return false;
                }
                tiledT = t;
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported TileMode.");
        }
    }

    protected static ColorF SampleStops(GradientStop[] stops, float t)
    {
        if (stops.Length == 0) return ColorF.Transparent;
        if (t <= stops[0].Offset) return ColorF.FromColor(stops[0].Color);
        for (int i = 1; i < stops.Length; i++)
        {
            if (t <= stops[i].Offset)
            {
                float span = MathF.Max(1e-5f, stops[i].Offset - stops[i - 1].Offset);
                float k = (t - stops[i - 1].Offset) / span;
                return ColorF.Lerp(ColorF.FromColor(stops[i - 1].Color), ColorF.FromColor(stops[i].Color), k);
            }
        }
        return ColorF.FromColor(stops[^1].Color);
    }

    /// <summary>
    /// 預烘焙 256 階梯漸層查表，將每像素色標插值轉為 O(1) 索引讀取。
    /// </summary>
    protected static ColorF[] BuildStopLut(GradientStop[] stops)
    {
        var lut = new ColorF[256];
        if (stops is null || stops.Length == 0) return lut;
        bool sorted = true;
        for (int i = 1; i < stops.Length; i++)
        {
            if (stops[i].Offset < stops[i - 1].Offset) { sorted = false; break; }
        }
        GradientStop[] ordered = sorted ? stops : SortStopsCopy(stops);
        for (int i = 0; i < 256; i++)
            lut[i] = SampleStops(ordered, i / 255f);
        return lut;
    }

    private static GradientStop[] SortStopsCopy(GradientStop[] stops)
    {
        var copy = (GradientStop[])stops.Clone();
        Array.Sort(copy, static (a, b) => a.Offset.CompareTo(b.Offset));
        return copy;
    }

    protected static ColorF SampleLut(ColorF[] lut, float t)
        => lut[Math.Clamp((int)((t * 255f) + 0.5f), 0, 255)];
}

public sealed class SolidColorShader : Shader
{
    public ColorF Color { get; }
    public SolidColorShader(ColorF color, Transform2D? localMatrix = null) : base(localMatrix) => Color = color;
    protected override ColorF SampleLocal(float x, float y) => Color;
}
