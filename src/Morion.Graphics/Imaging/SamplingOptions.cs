namespace Morion.Graphics.Imaging;

public enum FilterMode : byte
{
    Nearest = 0,
    Linear = 1,
    Area = 2,
    Lanczos4 = 3
}

public enum MipmapMode : byte
{
    None = 0,
    Nearest = 1,
    Linear = 2
}

/// <summary>雙三次重取樣係數（B, C），對標 Skia <c>SKCubicResampler</c>。</summary>
public readonly record struct CubicResampler(float B, float C)
{
    public static CubicResampler Mitchell => new(1f / 3f, 1f / 3f);
    public static CubicResampler CatmullRom => new(0f, 0.5f);

    public float Evaluate(float x)
    {
        float ax = MathF.Abs(x);
        float ax2 = ax * ax;
        float ax3 = ax2 * ax;
        if (ax < 1f)
        {
            return (((12f - (9f * B) - (6f * C)) * ax3) +
                    ((-18f + (12f * B) + (6f * C)) * ax2) +
                    (6f - (2f * B))) / 6f;
        }
        if (ax < 2f)
        {
            return (((-B - (6f * C)) * ax3) +
                    (((6f * B) + (30f * C)) * ax2) +
                    (((-12f * B) - (48f * C)) * ax) +
                    ((8f * B) + (24f * C))) / 6f;
        }
        return 0f;
    }
}

/// <summary>影像取樣品質選項（支援 Nearest / Bilinear / Mipmap / Mitchell / Catmull-Rom Bicubic）。</summary>
public readonly record struct SamplingOptions(
    FilterMode Filter = FilterMode.Linear,
    MipmapMode Mipmap = MipmapMode.None,
    bool UseCubic = false,
    CubicResampler Cubic = default)
{
    public static SamplingOptions Nearest => new(FilterMode.Nearest, MipmapMode.None);
    public static SamplingOptions Bilinear => new(FilterMode.Linear, MipmapMode.None);
    public static SamplingOptions Area => new(FilterMode.Area, MipmapMode.None);
    public static SamplingOptions Lanczos4 => new(FilterMode.Lanczos4, MipmapMode.None);
    public static SamplingOptions LinearMipmap => new(FilterMode.Linear, MipmapMode.Linear);
    public static SamplingOptions Mitchell => new(FilterMode.Linear, MipmapMode.None, UseCubic: true, CubicResampler.Mitchell);
    public static SamplingOptions CatmullRom => new(FilterMode.Linear, MipmapMode.None, UseCubic: true, CubicResampler.CatmullRom);
}

/// <summary>Premultiplied 2× 降採樣 Mipmap 金字塔，防止大幅縮小影像產生摩爾紋。</summary>
public sealed class MipmapChain
{
    private readonly List<RgbaImage> _levels;

    public MipmapChain(RgbaImage baseImage)
    {
        ArgumentNullException.ThrowIfNull(baseImage);
        _levels = [baseImage];
        RgbaImage cur = baseImage;
        while (cur.Width > 1 || cur.Height > 1)
        {
            int nw = Math.Max(1, cur.Width / 2);
            int nh = Math.Max(1, cur.Height / 2);
            cur = DownsampleBox2x(cur, nw, nh);
            _levels.Add(cur);
        }
    }

    public int LevelCount => _levels.Count;
    public RgbaImage GetLevel(int level) => _levels[Math.Clamp(level, 0, _levels.Count - 1)];

    private static RgbaImage DownsampleBox2x(RgbaImage src, int dstW, int dstH)
    {
        byte[] s = src.RgbaPixels;
        byte[] d = new byte[dstW * dstH * 4];
        int sw = src.Width, sh = src.Height;
        bool hasAlpha = false;

        for (int y = 0; y < dstH; y++)
        {
            int sy0 = Math.Min(y * 2, sh - 1);
            int sy1 = Math.Min(sy0 + 1, sh - 1);
            for (int x = 0; x < dstW; x++)
            {
                int sx0 = Math.Min(x * 2, sw - 1);
                int sx1 = Math.Min(sx0 + 1, sw - 1);

                int i00 = ((sy0 * sw) + sx0) * 4;
                int i10 = ((sy0 * sw) + sx1) * 4;
                int i01 = ((sy1 * sw) + sx0) * 4;
                int i11 = ((sy1 * sw) + sx1) * 4;

                float a00 = s[i00 + 3], a10 = s[i10 + 3], a01 = s[i01 + 3], a11 = s[i11 + 3];
                float aSum = a00 + a10 + a01 + a11;
                byte outA = (byte)Math.Clamp(MathF.Round(aSum * 0.25f), 0f, 255f);
                if (outA < 255) hasAlpha = true;

                int di = ((y * dstW) + x) * 4;
                if (outA == 0 || aSum <= 1e-4f) continue;

                d[di] = (byte)Math.Clamp(MathF.Round(((s[i00] * a00) + (s[i10] * a10) + (s[i01] * a01) + (s[i11] * a11)) / aSum), 0f, 255f);
                d[di + 1] = (byte)Math.Clamp(MathF.Round(((s[i00 + 1] * a00) + (s[i10 + 1] * a10) + (s[i01 + 1] * a01) + (s[i11 + 1] * a11)) / aSum), 0f, 255f);
                d[di + 2] = (byte)Math.Clamp(MathF.Round(((s[i00 + 2] * a00) + (s[i10 + 2] * a10) + (s[i01 + 2] * a01) + (s[i11 + 2] * a11)) / aSum), 0f, 255f);
                d[di + 3] = outA;
            }
        }

        return new RgbaImage(dstW, dstH, d, hasAlpha);
    }
}
