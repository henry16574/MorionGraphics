using System.Buffers;

namespace Morion.Graphics.Imaging;

/// <summary>純託管影像縮放器（支援 Nearest / Bilinear / Mitchell &amp; Catmull-Rom Bicubic / Mipmap 三線性取樣，採 Premultiplied Alpha 避免半透明邊緣光暈）。</summary>
public static partial class ImageResizer
{
    private const int MaxThreadStaticWidth = 4096;

    [ThreadStatic]
    private static BilinearScratch? t_bilinearScratch;

    [ThreadStatic]
    private static BicubicScratch? t_bicubicScratch;

    private sealed class BilinearScratch
    {
        public int[] X0 = [];
        public int[] X1 = [];
        public int[] Wx = [];

        public void EnsureCapacity(int width)
        {
            if (X0.Length < width)
            {
                X0 = new int[width];
                X1 = new int[width];
                Wx = new int[width];
            }
        }
    }

    private sealed class BicubicScratch
    {
        public int[] SxOff = [];
        public float[] Wx = [];
        public float[] Ring4 = [];

        public void EnsureCapacity(int width)
        {
            int w4 = width << 2;
            if (SxOff.Length < w4)
            {
                SxOff = new int[w4];
                Wx = new float[w4];
                Ring4 = new float[w4 * 4];
            }
        }
    }

    public static RgbaImage ResizeBilinear(RgbaImage src, int targetWidth, int targetHeight) =>
        Resize(src, targetWidth, targetHeight, SamplingOptions.Bilinear);

    public static RgbaImage Resize(RgbaImage src, int targetWidth, int targetHeight, in SamplingOptions sampling)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetHeight, 0);

        if (src.Width == targetWidth && src.Height == targetHeight)
        {
            return new RgbaImage(src.Width, src.Height, (byte[])src.RgbaPixels.Clone(), src.HasNonOpaqueAlpha);
        }

        if (sampling.UseCubic)
        {
            return ResizeBicubic(src, targetWidth, targetHeight, sampling.Cubic);
        }

        if (sampling.Mipmap != MipmapMode.None && (targetWidth < src.Width || targetHeight < src.Height))
        {
            return ResizeWithMipmap(src, targetWidth, targetHeight, sampling);
        }

        return sampling.Filter switch
        {
            FilterMode.Nearest => ResizeNearest(src, targetWidth, targetHeight),
            FilterMode.Area => ResizeArea(src, targetWidth, targetHeight),
            FilterMode.Lanczos4 => ResizeLanczos4(src, targetWidth, targetHeight),
            _ => ResizeBilinearCore(src, targetWidth, targetHeight)
        };
    }

    /// <summary>將縮放結果直接寫入呼叫端提供的 RGBA8 緩衝區（零 LOH 配置）。</summary>
    public static void ResizeInto(
        RgbaImage src,
        byte[] destinationRgba,
        int targetWidth,
        int targetHeight,
        in SamplingOptions sampling,
        out bool hasNonOpaqueAlpha)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(destinationRgba);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetHeight, 0);
        int need = checked(targetWidth * targetHeight * 4);
        if (destinationRgba.Length < need)
            throw new ArgumentException($"Destination buffer ({destinationRgba.Length}) is smaller than required ({need}).", nameof(destinationRgba));

        if (src.Width == targetWidth && src.Height == targetHeight)
        {
            src.Pixels.Slice(0, need).CopyTo(destinationRgba);
            hasNonOpaqueAlpha = src.HasNonOpaqueAlpha;
            return;
        }
        if (sampling.UseCubic)
        {
            hasNonOpaqueAlpha = ResizeBicubicCore(src, destinationRgba, targetWidth, targetHeight, sampling.Cubic);
            return;
        }
        if (sampling.Mipmap != MipmapMode.None && (targetWidth < src.Width || targetHeight < src.Height))
        {
            RgbaImage tmp = ResizeWithMipmap(src, targetWidth, targetHeight, sampling);
            tmp.Pixels.Slice(0, need).CopyTo(destinationRgba);
            hasNonOpaqueAlpha = tmp.HasNonOpaqueAlpha;
            return;
        }
        if (sampling.Filter == FilterMode.Nearest)
        {
            hasNonOpaqueAlpha = ResizeNearestInto(src, destinationRgba, targetWidth, targetHeight);
            return;
        }
        if (sampling.Filter == FilterMode.Area)
        {
            hasNonOpaqueAlpha = (targetWidth < src.Width && targetHeight < src.Height)
                ? ResizeAreaInto(src, destinationRgba, targetWidth, targetHeight)
                : ResizeBilinearInto(src, destinationRgba, targetWidth, targetHeight);
            return;
        }
        if (sampling.Filter == FilterMode.Lanczos4)
        {
            hasNonOpaqueAlpha = ResizeLanczos4Into(src, destinationRgba, targetWidth, targetHeight);
            return;
        }
        hasNonOpaqueAlpha = ResizeBilinearInto(src, destinationRgba, targetWidth, targetHeight);
    }

    internal static Color SampleRgba(RgbaImage img, float uPx, float vPx, in SamplingOptions sampling)
    {
        int w = img.Width, h = img.Height;
        byte[] px = img.RgbaPixels;
        if (sampling.Filter == FilterMode.Nearest && !sampling.UseCubic)
        {
            int ix = Math.Clamp((int)MathF.Floor(uPx), 0, w - 1);
            int iy = Math.Clamp((int)MathF.Floor(vPx), 0, h - 1);
            int si = ((iy * w) + ix) * 4;
            return new Color(px[si], px[si + 1], px[si + 2], px[si + 3]);
        }

        if (sampling.UseCubic)
        {
            return SampleBicubic(px, w, h, uPx - 0.5f, vPx - 0.5f, sampling.Cubic);
        }

        float fx = Math.Clamp(uPx - 0.5f, 0f, w - 1f);
        float fy = Math.Clamp(vPx - 0.5f, 0f, h - 1f);
        int x0 = (int)MathF.Floor(fx), x1 = Math.Min(x0 + 1, w - 1);
        int y0 = (int)MathF.Floor(fy), y1 = Math.Min(y0 + 1, h - 1);
        float wx = fx - x0, wx0 = 1f - wx;
        float wy = fy - y0, wy0 = 1f - wy;

        int i00 = ((y0 * w) + x0) * 4, i10 = ((y0 * w) + x1) * 4;
        int i01 = ((y1 * w) + x0) * 4, i11 = ((y1 * w) + x1) * 4;
        float w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;

        if (!img.HasNonOpaqueAlpha)
        {
            byte ro = (byte)Math.Clamp((int)(((px[i00] * w00) + (px[i10] * w10) + (px[i01] * w01) + (px[i11] * w11)) + 0.5f), 0, 255);
            byte go = (byte)Math.Clamp((int)(((px[i00 + 1] * w00) + (px[i10 + 1] * w10) + (px[i01 + 1] * w01) + (px[i11 + 1] * w11)) + 0.5f), 0, 255);
            byte bo = (byte)Math.Clamp((int)(((px[i00 + 2] * w00) + (px[i10 + 2] * w10) + (px[i01 + 2] * w01) + (px[i11 + 2] * w11)) + 0.5f), 0, 255);
            return new Color(ro, go, bo, 255);
        }

        float a00 = px[i00 + 3], a10 = px[i10 + 3], a01 = px[i01 + 3], a11 = px[i11 + 3];
        float aSum = (a00 * w00) + (a10 * w10) + (a01 * w01) + (a11 * w11);
        byte outA = (byte)Math.Clamp(MathF.Round(aSum), 0f, 255f);
        if (outA == 0 || aSum <= 1e-4f) return Color.Transparent;

        float invASum = 1f / aSum;
        byte r = (byte)Math.Clamp(MathF.Round(((px[i00] * a00 * w00) + (px[i10] * a10 * w10) + (px[i01] * a01 * w01) + (px[i11] * a11 * w11)) * invASum), 0f, 255f);
        byte g = (byte)Math.Clamp(MathF.Round(((px[i00 + 1] * a00 * w00) + (px[i10 + 1] * a10 * w10) + (px[i01 + 1] * a01 * w01) + (px[i11 + 1] * a11 * w11)) * invASum), 0f, 255f);
        byte b = (byte)Math.Clamp(MathF.Round(((px[i00 + 2] * a00 * w00) + (px[i10 + 2] * a10 * w10) + (px[i01 + 2] * a01 * w01) + (px[i11 + 2] * a11 * w11)) * invASum), 0f, 255f);
        return new Color(r, g, b, outA);
    }

    private static RgbaImage ResizeNearest(RgbaImage src, int targetWidth, int targetHeight)
    {
        if ((long)targetWidth * targetHeight > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Target dimensions {targetWidth}x{targetHeight} exceed max pixel count.");
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = ResizeNearestInto(src, dst, targetWidth, targetHeight);
        return new RgbaImage(targetWidth, targetHeight, dst, hasAlpha);
    }

    private static bool ResizeNearestInto(RgbaImage src, byte[] dst, int targetWidth, int targetHeight)
    {
        byte[] s = src.RgbaPixels;
        int sw = src.Width, sh = src.Height;
        bool hasAlpha = false;

        for (int y = 0; y < targetHeight; y++)
        {
            int sy = Math.Clamp((int)(((y + 0.5) * sh) / targetHeight), 0, sh - 1);
            int sRow = sy * sw * 4;
            int dRow = y * targetWidth * 4;
            for (int x = 0; x < targetWidth; x++)
            {
                int sx = Math.Clamp((int)(((x + 0.5) * sw) / targetWidth), 0, sw - 1);
                int si = sRow + (sx * 4);
                int di = dRow + (x * 4);
                dst[di] = s[si];
                dst[di + 1] = s[si + 1];
                dst[di + 2] = s[si + 2];
                dst[di + 3] = s[si + 3];
                if (dst[di + 3] < 255) hasAlpha = true;
            }
        }
        return hasAlpha;
    }

    private static RgbaImage ResizeBilinearCore(RgbaImage src, int targetWidth, int targetHeight)
    {
        if ((long)targetWidth * targetHeight > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Target dimensions {targetWidth}x{targetHeight} exceed max pixel count.");
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = ResizeBilinearInto(src, dst, targetWidth, targetHeight);
        return new RgbaImage(targetWidth, targetHeight, dst, hasAlpha);
    }

    private static bool ResizeBilinearInto(RgbaImage src, byte[] dst, int targetWidth, int targetHeight)
    {
        byte[] s = src.RgbaPixels;
        int sw = src.Width, sh = src.Height;
        bool useParallel = MorionExecutionOptions.EnableIntraImageMultiThreading
            && !Thread.CurrentThread.IsThreadPoolThread
            && (long)targetWidth * targetHeight >= 4096
            && Environment.ProcessorCount > 1;
        bool useThreadStatic = !useParallel && targetWidth <= MaxThreadStaticWidth;

        int[] x0Arr;
        int[] x1Arr;
        int[] wxArr;
        if (useThreadStatic)
        {
            BilinearScratch scratch = t_bilinearScratch ??= new BilinearScratch();
            scratch.EnsureCapacity(targetWidth);
            x0Arr = scratch.X0;
            x1Arr = scratch.X1;
            wxArr = scratch.Wx;
        }
        else
        {
            x0Arr = ArrayPool<int>.Shared.Rent(targetWidth);
            x1Arr = ArrayPool<int>.Shared.Rent(targetWidth);
            wxArr = ArrayPool<int>.Shared.Rent(targetWidth);
        }

        try
        {
            for (int x = 0; x < targetWidth; x++)
            {
                double fx = sw == 1 ? 0.0 : Math.Clamp(((x + 0.5) * sw / targetWidth) - 0.5, 0.0, sw - 1.0);
                int x0 = (int)Math.Floor(fx);
                x0Arr[x] = x0;
                x1Arr[x] = Math.Min(x0 + 1, sw - 1);
                wxArr[x] = (int)Math.Round((fx - x0) * 256.0);
            }

            bool isOpaque = !src.HasNonOpaqueAlpha;
            if (useParallel)
                return RenderBilinearParallel(s, sw, sh, dst, targetWidth, targetHeight, x0Arr, x1Arr, wxArr, isOpaque);
            bool hasAlpha = false;
            for (int y = 0; y < targetHeight; y++)
                hasAlpha |= RenderBilinearRow(y, s, sw, sh, dst, targetWidth, targetHeight, x0Arr, x1Arr, wxArr, isOpaque);
            return hasAlpha;
        }
        finally
        {
            if (!useThreadStatic)
            {
                ArrayPool<int>.Shared.Return(x0Arr);
                ArrayPool<int>.Shared.Return(x1Arr);
                ArrayPool<int>.Shared.Return(wxArr);
            }
        }
    }

    private static RgbaImage ResizeBicubic(RgbaImage src, int targetWidth, int targetHeight, CubicResampler cubic)
    {
        if ((long)targetWidth * targetHeight > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Target dimensions {targetWidth}x{targetHeight} exceed max pixel count.");
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = ResizeBicubicCore(src, dst, targetWidth, targetHeight, cubic);
        return new RgbaImage(targetWidth, targetHeight, dst, hasAlpha);
    }

    private static bool ResizeBicubicCore(RgbaImage src, byte[] dst, int targetWidth, int targetHeight, CubicResampler cubic)
    {
        byte[] s = src.RgbaPixels;
        int sw = src.Width, sh = src.Height;
        bool isOpaque = !src.HasNonOpaqueAlpha;
        bool useParallel = MorionExecutionOptions.EnableIntraImageMultiThreading
            && !Thread.CurrentThread.IsThreadPoolThread
            && sh >= 32
            && (long)targetWidth * sh >= 16384
            && Environment.ProcessorCount > 1;

        int rowFloats = targetWidth << 2;
        int srcRowBytes = sw << 2;
        bool useThreadStatic = !useParallel && targetWidth <= MaxThreadStaticWidth;

        int[] sxOff;
        float[] wxArr;
        float[] workBuf;
        if (useThreadStatic)
        {
            BicubicScratch scratch = t_bicubicScratch ??= new BicubicScratch();
            scratch.EnsureCapacity(targetWidth);
            sxOff = scratch.SxOff;
            wxArr = scratch.Wx;
            workBuf = scratch.Ring4;
        }
        else
        {
            sxOff = ArrayPool<int>.Shared.Rent(rowFloats);
            wxArr = ArrayPool<float>.Shared.Rent(rowFloats);
            workBuf = ArrayPool<float>.Shared.Rent(useParallel ? checked(targetWidth * sh * 4) : checked(rowFloats * 4));
        }

        try
        {
            for (int x = 0; x < targetWidth; x++)
            {
                float fx = sw == 1 ? 0f : Math.Clamp(((x + 0.5f) * sw / targetWidth) - 0.5f, 0f, sw - 1f);
                int ix = (int)MathF.Floor(fx);
                float dx = fx - ix;
                float w0 = cubic.Evaluate(dx + 1f), w1 = cubic.Evaluate(dx), w2 = cubic.Evaluate(dx - 1f), w3 = cubic.Evaluate(dx - 2f);
                float invW = 1f / MathF.Max(1e-5f, w0 + w1 + w2 + w3);
                int xo = x << 2;
                sxOff[xo] = Math.Clamp(ix - 1, 0, sw - 1) << 2;
                sxOff[xo + 1] = Math.Clamp(ix, 0, sw - 1) << 2;
                sxOff[xo + 2] = Math.Clamp(ix + 1, 0, sw - 1) << 2;
                sxOff[xo + 3] = Math.Clamp(ix + 2, 0, sw - 1) << 2;
                wxArr[xo] = w0 * invW;
                wxArr[xo + 1] = w1 * invW;
                wxArr[xo + 2] = w2 * invW;
                wxArr[xo + 3] = w3 * invW;
            }

            if (!useParallel)
            {
                // 串流 4 列 Ring Buffer（224px 寬僅佔 14 KB，常駐 L1 快取，並自動重複利用邊界與相鄰列）
                Span<int> slotRow = stackalloc int[4];
                slotRow.Fill(-1);
                bool hasAlpha = false;

                for (int y = 0; y < targetHeight; y++)
                {
                    float fy = sh == 1 ? 0f : Math.Clamp(((y + 0.5f) * sh / targetHeight) - 0.5f, 0f, sh - 1f);
                    int iy = (int)MathF.Floor(fy);
                    float dy = fy - iy;
                    float w0 = cubic.Evaluate(dy + 1f), w1 = cubic.Evaluate(dy), w2 = cubic.Evaluate(dy - 1f), w3 = cubic.Evaluate(dy - 2f);
                    float invW = 1f / MathF.Max(1e-5f, w0 + w1 + w2 + w3);

                    int sy0 = Math.Clamp(iy - 1, 0, sh - 1);
                    int sy1 = Math.Clamp(iy, 0, sh - 1);
                    int sy2 = Math.Clamp(iy + 1, 0, sh - 1);
                    int sy3 = Math.Clamp(iy + 2, 0, sh - 1);

                    int slot0 = sy0 & 3;
                    if (slotRow[slot0] != sy0)
                    {
                        if (isOpaque) RenderBicubicHorizontalOpaqueRow(s, sy0 * srcRowBytes, workBuf, slot0 * rowFloats, targetWidth, sxOff, wxArr);
                        else RenderBicubicHorizontalAlphaRow(s, sy0 * srcRowBytes, workBuf, slot0 * rowFloats, targetWidth, sxOff, wxArr);
                        slotRow[slot0] = sy0;
                    }
                    int slot1 = sy1 & 3;
                    if (slotRow[slot1] != sy1)
                    {
                        if (isOpaque) RenderBicubicHorizontalOpaqueRow(s, sy1 * srcRowBytes, workBuf, slot1 * rowFloats, targetWidth, sxOff, wxArr);
                        else RenderBicubicHorizontalAlphaRow(s, sy1 * srcRowBytes, workBuf, slot1 * rowFloats, targetWidth, sxOff, wxArr);
                        slotRow[slot1] = sy1;
                    }
                    int slot2 = sy2 & 3;
                    if (slotRow[slot2] != sy2)
                    {
                        if (isOpaque) RenderBicubicHorizontalOpaqueRow(s, sy2 * srcRowBytes, workBuf, slot2 * rowFloats, targetWidth, sxOff, wxArr);
                        else RenderBicubicHorizontalAlphaRow(s, sy2 * srcRowBytes, workBuf, slot2 * rowFloats, targetWidth, sxOff, wxArr);
                        slotRow[slot2] = sy2;
                    }
                    int slot3 = sy3 & 3;
                    if (slotRow[slot3] != sy3)
                    {
                        if (isOpaque) RenderBicubicHorizontalOpaqueRow(s, sy3 * srcRowBytes, workBuf, slot3 * rowFloats, targetWidth, sxOff, wxArr);
                        else RenderBicubicHorizontalAlphaRow(s, sy3 * srcRowBytes, workBuf, slot3 * rowFloats, targetWidth, sxOff, wxArr);
                        slotRow[slot3] = sy3;
                    }

                    if (isOpaque)
                    {
                        RenderBicubicVerticalOpaqueRow(workBuf, rowFloats, dst, y * rowFloats, targetWidth, slot0, slot1, slot2, slot3, w0 * invW, w1 * invW, w2 * invW, w3 * invW);
                    }
                    else if (RenderBicubicVerticalRow(workBuf, dst, targetWidth, y * rowFloats, slot0, slot1, slot2, slot3, w0 * invW, w1 * invW, w2 * invW, w3 * invW))
                    {
                        hasAlpha = true;
                    }
                }

                return hasAlpha;
            }

            void HorizontalRow(int sy)
            {
                if (isOpaque)
                    RenderBicubicHorizontalOpaqueRow(s, sy * srcRowBytes, workBuf, sy * rowFloats, targetWidth, sxOff, wxArr);
                else
                    RenderBicubicHorizontalAlphaRow(s, sy * srcRowBytes, workBuf, sy * rowFloats, targetWidth, sxOff, wxArr);
            }

            Parallel.For(0, sh, HorizontalRow);

            int alphaSeen = 0;
            void VerticalRow(int y)
            {
                float fy = sh == 1 ? 0f : Math.Clamp(((y + 0.5f) * sh / targetHeight) - 0.5f, 0f, sh - 1f);
                int iy = (int)MathF.Floor(fy);
                float dy = fy - iy;
                float w0 = cubic.Evaluate(dy + 1f), w1 = cubic.Evaluate(dy), w2 = cubic.Evaluate(dy - 1f), w3 = cubic.Evaluate(dy - 2f);
                float invW = 1f / MathF.Max(1e-5f, w0 + w1 + w2 + w3);
                int sy0 = Math.Clamp(iy - 1, 0, sh - 1);
                int sy1 = Math.Clamp(iy, 0, sh - 1);
                int sy2 = Math.Clamp(iy + 1, 0, sh - 1);
                int sy3 = Math.Clamp(iy + 2, 0, sh - 1);
                if (isOpaque)
                {
                    RenderBicubicVerticalOpaqueRow(workBuf, rowFloats, dst, y * rowFloats, targetWidth, sy0, sy1, sy2, sy3, w0 * invW, w1 * invW, w2 * invW, w3 * invW);
                }
                else if (RenderBicubicVerticalRow(workBuf, dst, targetWidth, y * rowFloats, sy0, sy1, sy2, sy3, w0 * invW, w1 * invW, w2 * invW, w3 * invW))
                {
                    Interlocked.Exchange(ref alphaSeen, 1);
                }
            }

            Parallel.For(0, targetHeight, VerticalRow);
            return alphaSeen != 0;
        }
        finally
        {
            if (!useThreadStatic)
            {
                ArrayPool<float>.Shared.Return(workBuf);
                ArrayPool<int>.Shared.Return(sxOff);
                ArrayPool<float>.Shared.Return(wxArr);
            }
        }
    }

    private static Color SampleBicubic(byte[] s, int sw, int sh, float fx, float fy, CubicResampler cubic)
    {
        int ix = (int)MathF.Floor(fx);
        int iy = (int)MathF.Floor(fy);
        float dx = fx - ix;
        float dy = fy - iy;

        Span<float> wx = stackalloc float[4];
        Span<float> wy = stackalloc float[4];
        for (int k = 0; k < 4; k++)
        {
            wx[k] = cubic.Evaluate(dx - (k - 1));
            wy[k] = cubic.Evaluate(dy - (k - 1));
        }

        float sumR = 0f, sumG = 0f, sumB = 0f, sumA = 0f, wTotal = 0f;
        for (int m = 0; m < 4; m++)
        {
            int sy = Math.Clamp(iy + m - 1, 0, sh - 1);
            float wRow = wy[m];
            for (int n = 0; n < 4; n++)
            {
                int sx = Math.Clamp(ix + n - 1, 0, sw - 1);
                float w = wRow * wx[n];
                int si = ((sy * sw) + sx) * 4;
                float a = s[si + 3];
                sumR += s[si] * a * w;
                sumG += s[si + 1] * a * w;
                sumB += s[si + 2] * a * w;
                sumA += a * w;
                wTotal += w;
            }
        }

        if (wTotal > 1e-5f && MathF.Abs(wTotal - 1f) > 1e-4f)
        {
            sumR /= wTotal;
            sumG /= wTotal;
            sumB /= wTotal;
            sumA /= wTotal;
        }

        byte outA = (byte)Math.Clamp(MathF.Round(sumA), 0f, 255f);
        if (outA == 0 || sumA <= 1e-4f) return Color.Transparent;

        return new Color(
            (byte)Math.Clamp(MathF.Round(sumR / sumA), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(sumG / sumA), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(sumB / sumA), 0f, 255f),
            outA);
    }

    private static RgbaImage ResizeWithMipmap(RgbaImage src, int targetWidth, int targetHeight, in SamplingOptions sampling)
    {
        var chain = new MipmapChain(src);
        float scaleX = (float)src.Width / targetWidth;
        float scaleY = (float)src.Height / targetHeight;
        float maxScale = MathF.Max(scaleX, scaleY);
        float lod = Math.Clamp(MathF.Log2(MathF.Max(1f, maxScale)), 0f, chain.LevelCount - 1f);

        int l0 = (int)MathF.Floor(lod);
        int l1 = Math.Min(l0 + 1, chain.LevelCount - 1);
        if (sampling.Mipmap == MipmapMode.Nearest || l0 == l1)
        {
            return ResizeBilinearCore(chain.GetLevel(l0), targetWidth, targetHeight);
        }

        float frac = lod - l0;
        RgbaImage img0 = ResizeBilinearCore(chain.GetLevel(l0), targetWidth, targetHeight);
        RgbaImage img1 = ResizeBilinearCore(chain.GetLevel(l1), targetWidth, targetHeight);

        byte[] p0 = img0.RgbaPixels, p1 = img1.RgbaPixels;
        byte[] merged = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = false;
        float inv = 1f - frac;
        for (int i = 0; i < merged.Length; i += 4)
        {
            merged[i] = ClampByte((p0[i] * inv) + (p1[i] * frac));
            merged[i + 1] = ClampByte((p0[i + 1] * inv) + (p1[i + 1] * frac));
            merged[i + 2] = ClampByte((p0[i + 2] * inv) + (p1[i + 2] * frac));
            merged[i + 3] = ClampByte((p0[i + 3] * inv) + (p1[i + 3] * frac));
            if (merged[i + 3] < 255) hasAlpha = true;
        }
        return new RgbaImage(targetWidth, targetHeight, merged, hasAlpha);
    }

    private static byte ClampByte(double v) => (byte)Math.Clamp((int)Math.Round(v), 0, 255);
    private static byte ClampByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
    private static bool RenderBilinearRow(int y, byte[] s, int sw, int sh, byte[] dst, int targetWidth, int targetHeight, int[] x0Arr, int[] x1Arr, int[] wxArr, bool isOpaque)
            {
                double fy = sh == 1 ? 0.0 : Math.Clamp(((y + 0.5) * sh / targetHeight) - 0.5, 0.0, sh - 1.0);
                int y0 = (int)Math.Floor(fy), y1 = Math.Min(y0 + 1, sh - 1);
                int wy = (int)Math.Round((fy - y0) * 256.0), wy0 = 256 - wy;
                int row0 = y0 * sw * 4, row1 = y1 * sw * 4, dstRow = y * targetWidth * 4;
                bool rowHasAlpha = false;

                if (isOpaque)
                {
                    RenderBilinearOpaqueRow(s, row0, row1, dst, dstRow, targetWidth, x0Arr, x1Arr, wxArr, wy, wy0);
                }
                else
                {
                    for (int x = 0; x < targetWidth; x++)
                    {
                        int x0 = x0Arr[x], x1 = x1Arr[x], wx = wxArr[x], wx0 = 256 - wx;
                        int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
                        int i00 = row0 + (x0 * 4), i10 = row0 + (x1 * 4), i01 = row1 + (x0 * 4), i11 = row1 + (x1 * 4);
                        int a00 = s[i00 + 3], a10 = s[i10 + 3], a01 = s[i01 + 3], a11 = s[i11 + 3];
                        long aSum = ((long)a00 * w00) + ((long)a10 * w10) + ((long)a01 * w01) + ((long)a11 * w11);
                        byte outA = (byte)Math.Clamp((int)((aSum + 32768) >> 16), 0, 255);
                        if (outA < 255) rowHasAlpha = true;
                        int di = dstRow + (x * 4);
                        if (outA == 0 || aSum <= 0)
                        {
                            dst[di] = 0; dst[di + 1] = 0; dst[di + 2] = 0; dst[di + 3] = 0;
                            continue;
                        }

                        dst[di] = (byte)Math.Clamp((int)((((long)s[i00] * a00 * w00) + ((long)s[i10] * a10 * w10) + ((long)s[i01] * a01 * w01) + ((long)s[i11] * a11 * w11) + (aSum >> 1)) / aSum), 0, 255);
                        dst[di + 1] = (byte)Math.Clamp((int)((((long)s[i00 + 1] * a00 * w00) + ((long)s[i10 + 1] * a10 * w10) + ((long)s[i01 + 1] * a01 * w01) + ((long)s[i11 + 1] * a11 * w11) + (aSum >> 1)) / aSum), 0, 255);
                        dst[di + 2] = (byte)Math.Clamp((int)((((long)s[i00 + 2] * a00 * w00) + ((long)s[i10 + 2] * a10 * w10) + ((long)s[i01 + 2] * a01 * w01) + ((long)s[i11 + 2] * a11 * w11) + (aSum >> 1)) / aSum), 0, 255);
                        dst[di + 3] = outA;
                    }
                }
                return rowHasAlpha;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool RenderBilinearParallel(byte[] s, int sw, int sh, byte[] dst, int tw, int th, int[] x0, int[] x1, int[] wx, bool opq)
    {
        int a = 0;
        Parallel.For(0, th, y =>
        {
            if (RenderBilinearRow(y, s, sw, sh, dst, tw, th, x0, x1, wx, opq))
                Interlocked.Exchange(ref a, 1);
        });
        return a != 0;
    }
}
