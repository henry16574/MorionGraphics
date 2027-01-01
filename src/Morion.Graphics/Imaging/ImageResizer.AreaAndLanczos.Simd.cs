using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Imaging;

public static partial class ImageResizer
{
    private static RgbaImage ResizeArea(RgbaImage src, int targetWidth, int targetHeight)
    {
        if (targetWidth >= src.Width || targetHeight >= src.Height)
            return ResizeBilinearCore(src, targetWidth, targetHeight);
        if ((long)targetWidth * targetHeight > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Target dimensions {targetWidth}x{targetHeight} exceed max pixel count.");
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = ResizeAreaInto(src, dst, targetWidth, targetHeight);
        return new RgbaImage(targetWidth, targetHeight, dst, hasAlpha);
    }

    private static RgbaImage ResizeLanczos4(RgbaImage src, int targetWidth, int targetHeight)
    {
        if ((long)targetWidth * targetHeight > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Target dimensions {targetWidth}x{targetHeight} exceed max pixel count.");
        byte[] dst = GC.AllocateUninitializedArray<byte>(checked(targetWidth * targetHeight * 4));
        bool hasAlpha = ResizeLanczos4Into(src, dst, targetWidth, targetHeight);
        return new RgbaImage(targetWidth, targetHeight, dst, hasAlpha);
    }

    /// <summary>精確 Box 覆蓋面積加權降採樣（Premultiplied-Alpha 安全，嚴格穩態零 LOH 配置）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ResizeAreaInto(RgbaImage src, byte[] dst, int dstW, int dstH)
    {
        int sw = src.Width, sh = src.Height;
        byte[] s = src.RgbaPixels;
        bool hasAlpha = false;
        double scaleX = (double)sw / dstW;
        double scaleY = (double)sh / dstH;

        for (int dy = 0; dy < dstH; dy++)
        {
            double sy0 = dy * scaleY;
            double sy1 = Math.Min(sh, sy0 + scaleY);
            int yStart = (int)Math.Floor(sy0);
            int yEnd = Math.Min(sh - 1, (int)Math.Ceiling(sy1) - 1);
            int dRow = dy * dstW * 4;

            for (int dx = 0; dx < dstW; dx++)
            {
                double sx0 = dx * scaleX;
                double sx1 = Math.Min(sw, sx0 + scaleX);
                int xStart = (int)Math.Floor(sx0);
                int xEnd = Math.Min(sw - 1, (int)Math.Ceiling(sx1) - 1);

                double sumR = 0.0, sumG = 0.0, sumB = 0.0, sumA = 0.0, sumW = 0.0;
                for (int sy = yStart; sy <= yEnd; sy++)
                {
                    double wy = Math.Min(sy + 1.0, sy1) - Math.Max(sy, sy0);
                    if (wy <= 0.0) continue;
                    int sRow = sy * sw * 4;
                    for (int sx = xStart; sx <= xEnd; sx++)
                    {
                        double wx = Math.Min(sx + 1.0, sx1) - Math.Max(sx, sx0);
                        if (wx <= 0.0) continue;
                        double w = wx * wy;
                        int si = sRow + (sx * 4);
                        double a = s[si + 3];
                        sumR += s[si] * a * w;
                        sumG += s[si + 1] * a * w;
                        sumB += s[si + 2] * a * w;
                        sumA += a * w;
                        sumW += w;
                    }
                }

                int di = dRow + (dx * 4);
                if (sumW <= 1e-12)
                {
                    dst[di] = 0; dst[di + 1] = 0; dst[di + 2] = 0; dst[di + 3] = 0;
                    hasAlpha = true;
                    continue;
                }

                double avgA = sumA / sumW;
                byte outA = ClampByte(avgA);
                if (outA < 255) hasAlpha = true;
                if (outA == 0 || sumA <= 1e-6)
                {
                    dst[di] = 0; dst[di + 1] = 0; dst[di + 2] = 0; dst[di + 3] = 0;
                    continue;
                }

                double invSumA = 1.0 / sumA;
                dst[di] = ClampByte(sumR * invSumA);
                dst[di + 1] = ClampByte(sumG * invSumA);
                dst[di + 2] = ClampByte(sumB * invSumA);
                dst[di + 3] = outA;
            }
        }
        return hasAlpha;
    }

    /// <summary>8-tap 可分離 Lanczos-4 縮放（Premultiplied-Alpha 安全，採 <see cref="ArrayPool{T}"/> 暫存零 LOH）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ResizeLanczos4Into(RgbaImage src, byte[] dst, int dstW, int dstH)
    {
        int sw = src.Width, sh = src.Height;
        byte[] s = src.RgbaPixels;
        int horizLen = checked(dstW * 8);
        int tmpLen = checked(dstW * sh * 4);
        int[] xIdxArr = ArrayPool<int>.Shared.Rent(horizLen);
        float[] xWtArr = ArrayPool<float>.Shared.Rent(horizLen);
        float[] tmpArr = ArrayPool<float>.Shared.Rent(tmpLen);

        try
        {
            Span<int> xIdx = xIdxArr.AsSpan(0, horizLen);
            Span<float> xWt = xWtArr.AsSpan(0, horizLen);
            Span<float> tmp = tmpArr.AsSpan(0, tmpLen);

            float scaleX = (float)sw / dstW;
            float scaleY = (float)sh / dstH;
            PrecomputeLanczos4Table(dstW, sw, scaleX, xIdx, xWt);

            // Horizontal pass (store premultiplied RGB + A)
            for (int sy = 0; sy < sh; sy++)
            {
                int sRow = sy * sw * 4;
                int tRow = sy * dstW * 4;
                for (int dx = 0; dx < dstW; dx++)
                {
                    int tBase = dx * 8;
                    float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
                    for (int k = 0; k < 8; k++)
                    {
                        float w = xWt[tBase + k];
                        int si = sRow + (xIdx[tBase + k] * 4);
                        float a = s[si + 3] * (1f / 255f);
                        float wa = w * a;
                        sr += s[si] * wa;
                        sg += s[si + 1] * wa;
                        sb += s[si + 2] * wa;
                        sa += wa;
                    }
                    int ti = tRow + (dx * 4);
                    tmp[ti] = sr;
                    tmp[ti + 1] = sg;
                    tmp[ti + 2] = sb;
                    tmp[ti + 3] = sa * 255f;
                }
            }

            // Vertical pass
            Span<int> yIdx = stackalloc int[8];
            Span<float> yWt = stackalloc float[8];
            bool hasAlpha = false;

            for (int dy = 0; dy < dstH; dy++)
            {
                ComputeLanczos4Taps(dy, sh, scaleY, yIdx, yWt);
                int dRow = dy * dstW * 4;
                for (int dx = 0; dx < dstW; dx++)
                {
                    float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
                    int x4 = dx * 4;
                    for (int k = 0; k < 8; k++)
                    {
                        float w = yWt[k];
                        int ti = (yIdx[k] * dstW * 4) + x4;
                        sr += tmp[ti] * w;
                        sg += tmp[ti + 1] * w;
                        sb += tmp[ti + 2] * w;
                        sa += tmp[ti + 3] * w;
                    }

                    int di = dRow + x4;
                    byte outA = ClampByte(sa);
                    if (outA < 255) hasAlpha = true;
                    if (outA == 0 || sa <= 1e-4f)
                    {
                        dst[di] = 0; dst[di + 1] = 0; dst[di + 2] = 0; dst[di + 3] = 0;
                        continue;
                    }
                    float invA = 255f / sa;
                    dst[di] = ClampByte(sr * invA);
                    dst[di + 1] = ClampByte(sg * invA);
                    dst[di + 2] = ClampByte(sb * invA);
                    dst[di + 3] = outA;
                }
            }
            return hasAlpha;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmpArr, clearArray: false);
            ArrayPool<float>.Shared.Return(xWtArr, clearArray: false);
            ArrayPool<int>.Shared.Return(xIdxArr, clearArray: false);
        }
    }

    private static void PrecomputeLanczos4Table(int dstLen, int srcLen, float scale, Span<int> idxOut, Span<float> wtOut)
    {
        Span<int> idx = stackalloc int[8];
        Span<float> wt = stackalloc float[8];
        for (int i = 0; i < dstLen; i++)
        {
            ComputeLanczos4Taps(i, srcLen, scale, idx, wt);
            int off = i * 8;
            idx.CopyTo(idxOut.Slice(off, 8));
            wt.CopyTo(wtOut.Slice(off, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeLanczos4Taps(int dstPos, int srcLen, float scale, Span<int> idx, Span<float> wt)
    {
        float center = ((dstPos + 0.5f) * scale) - 0.5f;
        int start = (int)MathF.Floor(center) - 3;
        float sum = 0f;
        for (int k = 0; k < 8; k++)
        {
            int pos = start + k;
            idx[k] = Math.Clamp(pos, 0, srcLen - 1);
            float w = EvaluateLanczos4(center - pos);
            wt[k] = w;
            sum += w;
        }
        if (MathF.Abs(sum) > 1e-6f)
        {
            float inv = 1f / sum;
            for (int k = 0; k < 8; k++) wt[k] *= inv;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvaluateLanczos4(float x)
    {
        float ax = MathF.Abs(x);
        if (ax < 1e-6f) return 1f;
        if (ax >= 4f) return 0f;
        float pix = MathF.PI * x;
        float pix4 = pix * 0.25f;
        return (MathF.Sin(pix) * MathF.Sin(pix4)) / (pix * pix4);
    }
}
