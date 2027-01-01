using System.Buffers;

namespace Morion.Graphics.Photo;

/// <summary>純託管零配置雙邊保邊濾波算子（支援 1 / 3 / 4 通道，4 通道保留 Alpha）。</summary>
public static partial class PhotoFilters
{
    /// <summary>執行雙邊保邊平滑濾波並寫入 <paramref name="dst"/>（輸入輸出不可重疊，穩態 0 B 配置）。</summary>
    public static void BilateralFilterInto(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int channels,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int diameter,
        double sigmaColor,
        double sigmaSpace,
        PhotoBorderMode border = PhotoBorderMode.Reflect101)
    {
        if (channels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Bilateral filter requires 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");

        if (!(sigmaColor > 0.0) || !double.IsFinite(sigmaColor)) sigmaColor = 1.0;
        if (!(sigmaSpace > 0.0) || !double.IsFinite(sigmaSpace)) sigmaSpace = 1.0;

        int radius = diameter <= 0
            ? Math.Max(1, (int)Math.Round(sigmaSpace * 1.5))
            : Math.Max(1, diameter >> 1);

        int maxD = (radius * 2) + 1;
        int colorLutLen = 256 * Math.Min(channels, 3);
        int maxTaps = checked(maxD * maxD);
        double colorCoeff = -0.5 / (sigmaColor * sigmaColor);
        double spaceCoeff = -0.5 / (sigmaSpace * sigmaSpace);

        float[] lutBuf = ArrayPool<float>.Shared.Rent(colorLutLen);
        int[] offBuf = ArrayPool<int>.Shared.Rent(maxTaps * 2);
        float[] swBuf = ArrayPool<float>.Shared.Rent(maxTaps);
        try
        {
            Span<float> colorLut = lutBuf.AsSpan(0, colorLutLen);
            for (int i = 0; i < colorLut.Length; i++)
                colorLut[i] = (float)Math.Exp(i * i * colorCoeff);

            Span<int> offsets = offBuf.AsSpan(0, maxTaps * 2);
            Span<float> spaceWeights = swBuf.AsSpan(0, maxTaps);
            int tapCount = 0;
            int r2 = radius * radius;
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int dist2 = (dx * dx) + (dy * dy);
                    if (dist2 > r2) continue;
                    offsets[tapCount * 2] = dx;
                    offsets[(tapCount * 2) + 1] = dy;
                    spaceWeights[tapCount] = (float)Math.Exp(dist2 * spaceCoeff);
                    tapCount++;
                }
            }

            if (tapCount > 0 && tapCount <= 256)
            {
                BilateralFilterDirectSimd(
                    src, dst, width, height, channels, srcStride, dstStride,
                    radius, tapCount, offsets, spaceWeights, colorLut, colorCoeff, border);
                return;
            }

            BilateralFilterFallbackScalar(
                src, dst, width, height, channels, srcStride, dstStride,
                tapCount, offsets, spaceWeights, colorLut, border);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(swBuf);
            ArrayPool<int>.Shared.Return(offBuf);
            ArrayPool<float>.Shared.Return(lutBuf);
        }
    }

    private static void BilateralFilterFallbackScalar(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int w,
        int h,
        int ch,
        int srcStride,
        int dstStride,
        int tapCount,
        ReadOnlySpan<int> offsets,
        ReadOnlySpan<float> spaceWeights,
        ReadOnlySpan<float> colorLut,
        PhotoBorderMode border)
    {
        for (int y = 0; y < h; y++)
        {
            int srBase = y * srcStride;
            int drBase = y * dstStride;
            if (ch == 1)
            {
                for (int x = 0; x < w; x++)
                {
                    int val0 = src[srBase + x];
                    float sum = 0f, wSum = 0f;
                    for (int k = 0; k < tapCount; k++)
                    {
                        int sy = PhotoBorder.Interpolate(y + offsets[(k * 2) + 1], h, border);
                        int sx = PhotoBorder.Interpolate(x + offsets[k * 2], w, border);
                        int v = (sy < 0 || sx < 0) ? 0 : src[(sy * srcStride) + sx];
                        float wt = spaceWeights[k] * colorLut[Math.Abs(v - val0)];
                        sum += v * wt;
                        wSum += wt;
                    }
                    dst[drBase + x] = (byte)Math.Clamp(MathF.Round(sum / wSum), 0f, 255f);
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    int ci = x * ch;
                    int c0 = src[srBase + ci], c1 = src[srBase + ci + 1], c2 = src[srBase + ci + 2];
                    float s0 = 0f, s1 = 0f, s2 = 0f, wSum = 0f;
                    for (int k = 0; k < tapCount; k++)
                    {
                        int sy = PhotoBorder.Interpolate(y + offsets[(k * 2) + 1], h, border);
                        int sx = PhotoBorder.Interpolate(x + offsets[k * 2], w, border);
                        int v0 = 0, v1 = 0, v2 = 0;
                        if (sy >= 0 && sx >= 0)
                        {
                            int si = (sy * srcStride) + (sx * ch);
                            v0 = src[si]; v1 = src[si + 1]; v2 = src[si + 2];
                        }
                        int diff = Math.Abs(v0 - c0) + Math.Abs(v1 - c1) + Math.Abs(v2 - c2);
                        float wt = spaceWeights[k] * colorLut[diff];
                        s0 += v0 * wt; s1 += v1 * wt; s2 += v2 * wt;
                        wSum += wt;
                    }
                    float inv = 1f / wSum;
                    dst[drBase + ci] = (byte)Math.Clamp(MathF.Round(s0 * inv), 0f, 255f);
                    dst[drBase + ci + 1] = (byte)Math.Clamp(MathF.Round(s1 * inv), 0f, 255f);
                    dst[drBase + ci + 2] = (byte)Math.Clamp(MathF.Round(s2 * inv), 0f, 255f);
                    if (ch == 4) dst[drBase + ci + 3] = src[srBase + ci + 3];
                }
            }
        }
    }
}
