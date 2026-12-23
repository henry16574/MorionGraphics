using System.Buffers;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Filters;

public enum BlurStyle : byte
{
    Normal = 0,
    Solid = 1,
    Outer = 2,
    Inner = 3
}

/// <summary>遮罩濾鏡（對標 Skia <c>SKMaskFilter</c>）：支援四種幾何邊緣模糊模式（含內/外發光與輪廓保留）及著色器遮罩。</summary>
public abstract class MaskFilter
{
    public static BlurMaskFilter CreateBlur(BlurStyle style, float sigma) => new(style, sigma);
    public static ShaderMaskFilter CreateShader(Shader shader) => new(shader);

    public abstract void ApplyToMask(float[] coverage, int width, int height);
}

public sealed class BlurMaskFilter(BlurStyle style, float sigma) : MaskFilter
{
    public BlurStyle Style { get; } = style;
    public float Sigma { get; } = MathF.Max(0f, sigma);

    public override void ApplyToMask(float[] coverage, int width, int height)
    {
        if (Sigma <= 0.05f || width <= 0 || height <= 0) return;

        if (Style == BlurStyle.Normal)
        {
            // Normal 模式無需保留原始遮罩副本，直接原地模糊達成零額外配置
            ImageFilter.GaussianBlurFloatChannel(coverage, width, height, Sigma, Sigma, TileMode.Decal);
            return;
        }

        int len = width * height;
        float[] original = ArrayPool<float>.Shared.Rent(len);
        try
        {
            Array.Copy(coverage, original, len);
            ImageFilter.GaussianBlurFloatChannel(coverage, width, height, Sigma, Sigma, TileMode.Decal);

            switch (Style)
            {
                case BlurStyle.Solid:
                    for (int i = 0; i < len; i++)
                        coverage[i] = MathF.Max(coverage[i], original[i]);
                    break;
                case BlurStyle.Outer:
                    for (int i = 0; i < len; i++)
                        coverage[i] *= 1f - original[i];
                    break;
                case BlurStyle.Inner:
                    for (int i = 0; i < len; i++)
                        coverage[i] *= original[i];
                    break;
                default:
                    throw new NotSupportedException($"Unsupported BlurStyle: {Style}.");
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(original);
        }
    }
}

public sealed class ShaderMaskFilter(Shader shader) : MaskFilter
{
    public Shader Shader { get; } = shader ?? throw new ArgumentNullException(nameof(shader));

    public override void ApplyToMask(float[] coverage, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width) + x;
                coverage[idx] *= Math.Clamp(Shader.Sample(x + 0.5f, y + 0.5f).A, 0f, 1f);
            }
        }
    }
}
