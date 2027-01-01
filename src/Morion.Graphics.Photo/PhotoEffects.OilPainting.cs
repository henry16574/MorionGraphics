using System.Buffers;

namespace Morion.Graphics.Photo;

public static partial class PhotoEffects
{
    /// <summary>
    /// 油畫風格化濾波算子（量化強度直方圖眾數平均，支援 1 / 3 / 4 通道與 <paramref name="isBgr"/>，4 通道保留 Alpha，穩態 0 B 配置）。
    /// </summary>
    public static void OilPaintingInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int channels = 4,
        int radius = 3,
        int dynamicRatio = 1,
        bool isBgr = false)
    {
        if (channels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "OilPainting requires 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (radius < 1 || radius > 16)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "radius must be in [1, 16].");
        if (dynamicRatio < 1 || dynamicRatio > 256)
            throw new ArgumentOutOfRangeException(nameof(dynamicRatio), dynamicRatio, "dynamicRatio must be in [1, 256].");
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");

        int n = checked(width * height);
        int binCount = Math.Clamp((255 / dynamicRatio) + 1, 1, 256);
        int rWeight = isBgr ? 29 : 77;
        int bWeight = isBgr ? 77 : 29;

        byte[] binBuf = ArrayPool<byte>.Shared.Rent(n);
        int[] histBuf = ArrayPool<int>.Shared.Rent(binCount * 4);
        try
        {
            Span<byte> bins = binBuf.AsSpan(0, n);
            Span<int> counts = histBuf.AsSpan(0, binCount);
            Span<int> sum0 = histBuf.AsSpan(binCount, binCount);
            Span<int> sum1 = histBuf.AsSpan(binCount * 2, binCount);
            Span<int> sum2 = histBuf.AsSpan(binCount * 3, binCount);

            for (int y = 0; y < height; y++)
            {
                int sr = y * srcStride;
                int off = y * width;
                for (int x = 0; x < width; x++)
                {
                    int px = sr + (x * channels);
                    int gray = channels == 1
                        ? src[px]
                        : ((src[px] * rWeight) + (src[px + 1] * 150) + (src[px + 2] * bWeight)) >> 8;
                    bins[off + x] = (byte)Math.Min(gray / dynamicRatio, binCount - 1);
                }
            }

            for (int y = 0; y < height; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(height - 1, y + radius);
                int dr = y * dstStride;
                int centerRow = y * srcStride;

                for (int x = 0; x < width; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(width - 1, x + radius);

                    counts.Clear();
                    sum0.Clear();
                    if (channels >= 3) { sum1.Clear(); sum2.Clear(); }

                    int bestBin = 0, bestCount = 0;
                    for (int sy = y0; sy <= y1; sy++)
                    {
                        int sr = sy * srcStride;
                        int rowOff = sy * width;
                        for (int sx = x0; sx <= x1; sx++)
                        {
                            int b = bins[rowOff + sx];
                            int c = ++counts[b];
                            int spx = sr + (sx * channels);
                            sum0[b] += src[spx];
                            if (channels >= 3)
                            {
                                sum1[b] += src[spx + 1];
                                sum2[b] += src[spx + 2];
                            }
                            if (c > bestCount) { bestCount = c; bestBin = b; }
                        }
                    }

                    int dpx = dr + (x * channels);
                    dst[dpx] = (byte)(sum0[bestBin] / bestCount);
                    if (channels >= 3)
                    {
                        dst[dpx + 1] = (byte)(sum1[bestBin] / bestCount);
                        dst[dpx + 2] = (byte)(sum2[bestBin] / bestCount);
                    }
                    if (channels == 4) dst[dpx + 3] = src[centerRow + (x * 4) + 3];
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(histBuf);
            ArrayPool<byte>.Shared.Return(binBuf);
        }
    }
}
