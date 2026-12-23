using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Shaders;

public sealed class LinearGradientShader : Shader
{
    private readonly PointF _start;
    private readonly float _dx;
    private readonly float _dy;
    private readonly float _invLenSq;
    private readonly GradientStop[] _stops;
    private readonly ColorF[] _stopLut;
    private readonly TileMode _tileMode;

    public LinearGradientShader(PointF start, PointF end, GradientStop[] stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        _start = start;
        _dx = end.X - start.X;
        _dy = end.Y - start.Y;
        float lenSq = (_dx * _dx) + (_dy * _dy);
        _invLenSq = lenSq > 1e-8f ? 1f / lenSq : 0f;
        _stops = stops;
        _stopLut = BuildStopLut(stops);
        _tileMode = tileMode;
    }

    public PointF Start => _start;
    public PointF End => new(_start.X + _dx, _start.Y + _dy);
    public IReadOnlyList<GradientStop> Stops => _stops;
    public TileMode TileMode => _tileMode;

    protected override ColorF SampleLocal(float x, float y)
    {
        float t = (((x - _start.X) * _dx) + ((y - _start.Y) * _dy)) * _invLenSq;
        return TryApplyTile(t, _tileMode, out float tiled) ? SampleLut(_stopLut, tiled) : ColorF.Transparent;
    }
}

public sealed class RadialGradientShader : Shader
{
    private readonly PointF _center;
    private readonly float _invRadius;
    private readonly GradientStop[] _stops;
    private readonly ColorF[] _stopLut;
    private readonly TileMode _tileMode;

    public RadialGradientShader(PointF center, float radius, GradientStop[] stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        _center = center;
        _invRadius = 1f / MathF.Max(1e-4f, radius);
        _stops = stops;
        _stopLut = BuildStopLut(stops);
        _tileMode = tileMode;
    }

    public PointF Center => _center;
    public float Radius => 1f / _invRadius;
    public IReadOnlyList<GradientStop> Stops => _stops;
    public TileMode TileMode => _tileMode;

    protected override ColorF SampleLocal(float x, float y)
    {
        float dx = x - _center.X, dy = y - _center.Y;
        float t = MathF.Sqrt((dx * dx) + (dy * dy)) * _invRadius;
        return TryApplyTile(t, _tileMode, out float tiled) ? SampleLut(_stopLut, tiled) : ColorF.Transparent;
    }
}

public sealed class SweepGradientShader : Shader
{
    private readonly PointF _center;
    private readonly float _startRad;
    private readonly float _invSpanRad;
    private readonly GradientStop[] _stops;
    private readonly ColorF[] _stopLut;
    private readonly uint[] _packedLut;
    private readonly bool _allOpaqueLut;
    private readonly TileMode _tileMode;

    public SweepGradientShader(
        PointF center, GradientStop[] stops, float startAngleDegrees = 0f, float endAngleDegrees = 360f, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        _center = center;
        _startRad = startAngleDegrees * (MathF.PI / 180f);
        float span = MathF.Max(1e-3f, endAngleDegrees - startAngleDegrees) * (MathF.PI / 180f);
        _invSpanRad = 1f / span;
        _stops = stops;
        _stopLut = BuildStopLut(stops);
        _packedLut = new uint[_stopLut.Length];
        uint alphaAnd = 0xFF00_0000u;
        for (int i = 0; i < _stopLut.Length; i++)
        {
            Color c = _stopLut[i].ToColor();
            uint p = c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
            _packedLut[i] = p;
            alphaAnd &= p;
        }
        _allOpaqueLut = alphaAnd == 0xFF00_0000u;
        _tileMode = tileMode;
    }

    public PointF Center => _center;
    public float StartAngleDegrees => _startRad * (180f / MathF.PI);
    public float EndAngleDegrees => (_startRad + (1f / _invSpanRad)) * (180f / MathF.PI);
    public IReadOnlyList<GradientStop> Stops => _stops;
    public TileMode TileMode => _tileMode;
    internal float StartRad => _startRad;
    internal float InvSpanRad => _invSpanRad;
    internal ColorF[] StopLut => _stopLut;
    internal uint[] PackedLut => _packedLut;
    internal bool AllOpaqueLut => _allOpaqueLut;
    internal Transform2D InverseMatrix => InverseLocalMatrix;
    internal bool HasNonIdentityMatrix => HasLocalMatrix;

    protected override ColorF SampleLocal(float x, float y)
    {
        float ang = MathF.Atan2(y - _center.Y, x - _center.X) - _startRad;
        if (!float.IsFinite(ang)) return ColorF.Transparent;
        const float twoPi = 2f * MathF.PI;
        ang -= MathF.Floor(ang / twoPi) * twoPi;
        float t = ang * _invSpanRad;
        return TryApplyTile(t, _tileMode, out float tiled) ? SampleLut(_stopLut, tiled) : ColorF.Transparent;
    }
}

public sealed class TwoPointConicalGradientShader : Shader
{
    private readonly PointF _c0;
    private readonly float _r0;
    private readonly PointF _dc;
    private readonly float _dr;
    private readonly GradientStop[] _stops;
    private readonly ColorF[] _stopLut;
    private readonly TileMode _tileMode;

    public TwoPointConicalGradientShader(
        PointF start, float startRadius, PointF end, float endRadius, GradientStop[] stops, TileMode tileMode = TileMode.Clamp, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        _c0 = start;
        _r0 = MathF.Max(0f, startRadius);
        _dc = new PointF(end.X - start.X, end.Y - start.Y);
        _dr = MathF.Max(0f, endRadius) - _r0;
        _stops = stops;
        _stopLut = BuildStopLut(stops);
        _tileMode = tileMode;
    }

    public PointF Start => _c0;
    public float StartRadius => _r0;
    public PointF End => new(_c0.X + _dc.X, _c0.Y + _dc.Y);
    public float EndRadius => _r0 + _dr;
    public IReadOnlyList<GradientStop> Stops => _stops;
    public TileMode TileMode => _tileMode;

    protected override ColorF SampleLocal(float x, float y)
    {
        float px = x - _c0.X, py = y - _c0.Y;
        float a = (_dc.X * _dc.X) + (_dc.Y * _dc.Y) - (_dr * _dr);
        float b = -2f * ((px * _dc.X) + (py * _dc.Y) + (_r0 * _dr));
        float c = (px * px) + (py * py) - (_r0 * _r0);

        float t;
        if (MathF.Abs(a) < 1e-6f)
        {
            if (MathF.Abs(b) < 1e-6f) return ColorF.Transparent;
            t = -c / b;
            if (_r0 + (t * _dr) < 0f) return ColorF.Transparent;
        }
        else
        {
            float disc = (b * b) - (4f * a * c);
            if (disc < 0f) return ColorF.Transparent;
            float sqrtD = MathF.Sqrt(disc);
            float t0 = (-b + sqrtD) / (2f * a);
            float t1 = (-b - sqrtD) / (2f * a);
            float tMax = MathF.Max(t0, t1);
            float tMin = MathF.Min(t0, t1);
            if (_r0 + (tMax * _dr) >= 0f) t = tMax;
            else if (_r0 + (tMin * _dr) >= 0f) t = tMin;
            else return ColorF.Transparent;
        }

        return TryApplyTile(t, _tileMode, out float tiled) ? SampleLut(_stopLut, tiled) : ColorF.Transparent;
    }
}

public sealed class ImagePatternShader : Shader
{
    private readonly RgbaImage _image;
    private readonly float _invWidth;
    private readonly float _invHeight;
    private readonly TileMode _tileX;
    private readonly TileMode _tileY;
    private readonly SamplingOptions _sampling;

    public ImagePatternShader(RgbaImage image, TileMode tileX, TileMode tileY, SamplingOptions sampling, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        _image = image ?? throw new ArgumentNullException(nameof(image));
        _invWidth = image.Width > 0 ? 1f / image.Width : 0f;
        _invHeight = image.Height > 0 ? 1f / image.Height : 0f;
        _tileX = tileX;
        _tileY = tileY;
        _sampling = sampling;
    }

    public RgbaImage Image => _image;
    public TileMode TileX => _tileX;
    public TileMode TileY => _tileY;
    public SamplingOptions Sampling => _sampling;

    protected override ColorF SampleLocal(float x, float y)
    {
        if (!TryApplyTile(x * _invWidth, _tileX, out float u)) return ColorF.Transparent;
        if (!TryApplyTile(y * _invHeight, _tileY, out float v)) return ColorF.Transparent;
        Color c = ImageResizer.SampleRgba(_image, u * _image.Width, v * _image.Height, in _sampling);
        return ColorF.FromColor(c);
    }
}

public sealed class PerlinNoiseShader : Shader
{
    private readonly float _freqX;
    private readonly float _freqY;
    private readonly int _octaves;
    private readonly int _seed;
    private readonly bool _turbulence;
    private readonly PointI? _tileSize;

    public PerlinNoiseShader(float baseFreqX, float baseFreqY, int octaves, float seed, bool isTurbulence, PointI? tileSize)
    {
        _freqX = MathF.Max(1e-4f, baseFreqX);
        _freqY = MathF.Max(1e-4f, baseFreqY);
        _octaves = Math.Clamp(octaves, 1, 8);
        _seed = unchecked((int)(seed * 997f));
        _turbulence = isTurbulence;
        _tileSize = tileSize;
    }

    public float BaseFrequencyX => _freqX;
    public float BaseFrequencyY => _freqY;
    public int Octaves => _octaves;
    public float Seed => _seed / 997f;
    public bool IsTurbulence => _turbulence;
    public PointI? TileSize => _tileSize;

    protected override ColorF SampleLocal(float x, float y)
    {
        float r = EvalChannel(x, y, 0);
        float g = EvalChannel(x, y, 1013);
        float b = EvalChannel(x, y, 2027);
        float a = EvalChannel(x, y, 3049);
        return new ColorF(r, g, b, a).Clamp01();
    }

    private float EvalChannel(float x, float y, int chSeed)
    {
        float sum = 0f;
        float ratio = 1f;
        float fx = _freqX, fy = _freqY;
        int tileX = _tileSize.HasValue ? Math.Max(1, (int)MathF.Round(_tileSize.Value.X * fx)) : 0;
        int tileY = _tileSize.HasValue ? Math.Max(1, (int)MathF.Round(_tileSize.Value.Y * fy)) : 0;

        for (int o = 0; o < _octaves; o++)
        {
            float n = GradientNoise(x * fx, y * fy, _seed + chSeed + (o * 7919), tileX, tileY);
            sum += _turbulence ? MathF.Abs(n) * ratio : n * ratio;
            fx *= 2f;
            fy *= 2f;
            tileX *= 2;
            tileY *= 2;
            ratio *= 0.5f;
        }
        return _turbulence ? Math.Clamp(sum, 0f, 1f) : Math.Clamp((sum * 0.5f) + 0.5f, 0f, 1f);
    }

    private static float GradientNoise(float x, float y, int seed, int tileX, int tileY)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        int x1 = x0 + 1, y1 = y0 + 1;
        float tx = x - x0, ty = y - y0;
        float sx = tx * tx * tx * ((tx * ((tx * 6f) - 15f)) + 10f);
        float sy = ty * ty * ty * ((ty * ((ty * 6f) - 15f)) + 10f);

        int ix0 = tileX > 0 ? ((x0 % tileX) + tileX) % tileX : x0;
        int ix1 = tileX > 0 ? ((x1 % tileX) + tileX) % tileX : x1;
        int iy0 = tileY > 0 ? ((y0 % tileY) + tileY) % tileY : y0;
        int iy1 = tileY > 0 ? ((y1 % tileY) + tileY) % tileY : y1;

        float n00 = DotGrid(ix0, iy0, tx, ty, seed);
        float n10 = DotGrid(ix1, iy0, tx - 1f, ty, seed);
        float n01 = DotGrid(ix0, iy1, tx, ty - 1f, seed);
        float n11 = DotGrid(ix1, iy1, tx - 1f, ty - 1f, seed);

        float nx0 = n00 + ((n10 - n00) * sx);
        float nx1 = n01 + ((n11 - n01) * sx);
        return nx0 + ((nx1 - nx0) * sy);
    }

    private static readonly float[] GradCosLut = BuildGradCosLut();
    private static readonly float[] GradSinLut = BuildGradSinLut();

    private static float[] BuildGradCosLut()
    {
        var arr = new float[256];
        for (int i = 0; i < 256; i++) arr[i] = MathF.Cos(i * (MathF.PI * 2f / 256f));
        return arr;
    }

    private static float[] BuildGradSinLut()
    {
        var arr = new float[256];
        for (int i = 0; i < 256; i++) arr[i] = MathF.Sin(i * (MathF.PI * 2f / 256f));
        return arr;
    }

    private static float DotGrid(int gx, int gy, float dx, float dy, int seed)
    {
        uint h = unchecked((uint)((gx * 374761393) + (gy * 668265263) + (seed * 1442695041)));
        h = (h ^ (h >> 13)) * 1274126177u;
        uint idx = (h ^ (h >> 16)) & 0xFFu;
        return (dx * GradCosLut[idx]) + (dy * GradSinLut[idx]);
    }
}

public sealed class ComposeBlendShader : Shader
{
    public Shader Dst { get; }
    public Shader Src { get; }
    public BlendMode Mode { get; }

    public ComposeBlendShader(Shader dst, Shader src, BlendMode mode, Transform2D? localMatrix = null)
        : base(localMatrix)
    {
        Dst = dst ?? throw new ArgumentNullException(nameof(dst));
        Src = src ?? throw new ArgumentNullException(nameof(src));
        Mode = mode;
    }

    protected override ColorF SampleLocal(float x, float y) =>
        PixelBlender.Blend(Dst.Sample(x, y), Src.Sample(x, y), Mode);
}
