namespace Morion.Graphics.Photo;

public static partial class PhotoFilters
{
    /// <summary>中值濾波（3×3 使用無分支排序網路 SIMD，5×5 使用插入排序，大核使用滑動直方圖，穩態 0 B 配置）。</summary>
    public static void MedianBlurInto(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int channels,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int kSize)
    {
        if (channels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Median filter requires 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (kSize <= 0 || (kSize & 1) == 0)
            throw new ArgumentOutOfRangeException(nameof(kSize), kSize, "Kernel size must be a positive odd integer.");
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");

        if (kSize == 1)
        {
            PhotoBorder.CopyImage(src, srcStride, dst, dstStride, width, height, channels);
            return;
        }

        if (kSize == 3)
        {
            MedianBlur3x3Simd(src, dst, width, height, channels, srcStride, dstStride);
            return;
        }

        int r = kSize >> 1;
        int targetRank = (kSize * kSize) >> 1;
        if (kSize <= 5)
        {
            Span<byte> window = stackalloc byte[kSize * kSize];
            for (int y = 0; y < height; y++)
            {
                int dr = y * dstStride;
                for (int x = 0; x < width; x++)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        int idx = 0;
                        for (int ky = -r; ky <= r; ky++)
                        {
                            int sy = Math.Clamp(y + ky, 0, height - 1);
                            int sr = sy * srcStride;
                            for (int kx = -r; kx <= r; kx++)
                            {
                                int sx = Math.Clamp(x + kx, 0, width - 1);
                                window[idx++] = src[sr + (sx * channels) + c];
                            }
                        }
                        dst[dr + (x * channels) + c] = SelectMedian(window);
                    }
                }
            }
            return;
        }

        Span<int> hist = stackalloc int[256];
        for (int y = 0; y < height; y++)
        {
            int dr = y * dstStride;
            int y0 = Math.Max(0, y - r);
            int y1 = Math.Min(height - 1, y + r);
            int topPad = Math.Max(0, r - y);
            int botPad = Math.Max(0, (y + r) - (height - 1));

            for (int c = 0; c < channels; c++)
            {
                hist.Clear();
                for (int xk = -r; xk <= r; xk++)
                {
                    int sx = Math.Clamp(xk, 0, width - 1);
                    AddColumnHist(src, srcStride, channels, sx, c, y0, y1, topPad, botPad, hist);
                }
                dst[dr + c] = FindHistMedian(hist, targetRank);

                for (int x = 1; x < width; x++)
                {
                    int remX = Math.Clamp(x - r - 1, 0, width - 1);
                    int addX = Math.Clamp(x + r, 0, width - 1);
                    SubColumnHist(src, srcStride, channels, remX, c, y0, y1, topPad, botPad, hist);
                    AddColumnHist(src, srcStride, channels, addX, c, y0, y1, topPad, botPad, hist);
                    dst[dr + (x * channels) + c] = FindHistMedian(hist, targetRank);
                }
            }
        }
    }

    private static void AddColumnHist(ReadOnlySpan<byte> src, int srcStride, int ch, int x, int c, int y0, int y1, int topPad, int botPad, Span<int> hist)
    {
        int xOff = (x * ch) + c;
        if (topPad > 0) hist[src[(y0 * srcStride) + xOff]] += topPad;
        for (int y = y0; y <= y1; y++) hist[src[(y * srcStride) + xOff]]++;
        if (botPad > 0) hist[src[(y1 * srcStride) + xOff]] += botPad;
    }

    private static void SubColumnHist(ReadOnlySpan<byte> src, int srcStride, int ch, int x, int c, int y0, int y1, int topPad, int botPad, Span<int> hist)
    {
        int xOff = (x * ch) + c;
        if (topPad > 0) hist[src[(y0 * srcStride) + xOff]] -= topPad;
        for (int y = y0; y <= y1; y++) hist[src[(y * srcStride) + xOff]]--;
        if (botPad > 0) hist[src[(y1 * srcStride) + xOff]] -= botPad;
    }

    private static byte FindHistMedian(ReadOnlySpan<int> hist, int targetRank)
    {
        int acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc > targetRank) return (byte)i;
        }
        return 255;
    }

    private static byte SelectMedian(Span<byte> buf)
    {
        for (int i = 1; i < buf.Length; i++)
        {
            byte key = buf[i];
            int j = i - 1;
            while (j >= 0 && buf[j] > key)
            {
                buf[j + 1] = buf[j];
                j--;
            }
            buf[j + 1] = key;
        }
        return buf[buf.Length >> 1];
    }
}
