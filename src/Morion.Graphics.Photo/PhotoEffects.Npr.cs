using System.Buffers;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Photo;

/// <summary>純託管零配置非真實感渲染（NPR）與藝術風格化濾波算子。</summary>
public static partial class PhotoEffects
{
    private const int DomainTransformIterations = 3;

    /// <summary>Gastal-Oliveira 域變換保邊平滑濾波（支援 1 / 3 / 4 通道，4 通道保留 Alpha，穩態 0 B 配置）。</summary>
    public static void EdgePreservingFilterInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int channels,
        PhotoEdgePreservingMode mode = PhotoEdgePreservingMode.Recursive,
        float sigmaS = 60f,
        float sigmaR = 0.4f)
    {
        if (channels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "EdgePreservingFilter requires 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");
        if (mode is not (PhotoEdgePreservingMode.Recursive or PhotoEdgePreservingMode.NormConv))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported edge-preserving mode.");
        ValidateNprSigmas(sigmaS, sigmaR);

        int colorCh = Math.Min(channels, 3);
        int pixels = checked(width * height);
        float[] imgArr = ArrayPool<float>.Shared.Rent(checked(pixels * colorCh));
        float[] dHArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] dVArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] lineArr = ArrayPool<float>.Shared.Rent(checked((Math.Max(width, height) + 2) * (colorCh + 2)));
        try
        {
            Span<float> img = imgArr.AsSpan(0, pixels * colorCh);
            Span<float> dH = dHArr.AsSpan(0, pixels);
            Span<float> dV = dVArr.AsSpan(0, pixels);
            Span<float> lineBuf = lineArr.AsSpan(0, (Math.Max(width, height) + 2) * (colorCh + 2));

            LoadByteImageToFloat01(src, srcStride, width, height, channels, colorCh, img);
            ComputeDomainDerivatives(img, width, height, colorCh, sigmaS, sigmaR, dH, dV);

            if (mode == PhotoEdgePreservingMode.Recursive)
                RunDomainTransformRecursive(img, width, height, colorCh, sigmaS, dH, dV);
            else
                RunDomainTransformNormConv(img, width, height, colorCh, sigmaS, dH, dV, lineBuf);

            StoreFloat01ToByteImage(img, src, srcStride, dst, dstStride, width, height, channels, colorCh);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(lineArr);
            ArrayPool<float>.Shared.Return(dVArr);
            ArrayPool<float>.Shared.Return(dHArr);
            ArrayPool<float>.Shared.Return(imgArr);
        }
    }

    /// <summary>細節增強濾波（於 CIE Lab 亮度域執行保邊細節放大，支援 3 / 4 通道與 <paramref name="isBgr"/>，穩態 0 B 配置）。</summary>
    public static void DetailEnhanceInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int channels = 4,
        float sigmaS = 10f,
        float sigmaR = 0.15f,
        bool isBgr = false)
    {
        if (channels is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "DetailEnhance requires 3 or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");
        ValidateNprSigmas(sigmaS, sigmaR);

        int pixels = checked(width * height);
        byte[] packedArr = ArrayPool<byte>.Shared.Rent(checked(pixels * 3));
        byte[] labArr = ArrayPool<byte>.Shared.Rent(checked(pixels * 3));
        float[] smoothArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] dHArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] dVArr = ArrayPool<float>.Shared.Rent(pixels);
        try
        {
            Span<byte> packed = packedArr.AsSpan(0, pixels * 3);
            Span<byte> lab = labArr.AsSpan(0, pixels * 3);
            Span<float> lSmooth = smoothArr.AsSpan(0, pixels);

            PackColorRows(src, srcStride, width, height, channels, packed);
            ColorSpaceConversions.ConvertRgbToCieLab8Into(packed, lab, pixels, srcChannels: 3, isBgr: isBgr);

            const float inv255 = 1f / 255f;
            for (int i = 0; i < pixels; i++) lSmooth[i] = lab[i * 3] * inv255;

            ComputeDomainDerivatives(lSmooth, width, height, channels: 1, sigmaS, sigmaR, dHArr.AsSpan(0, pixels), dVArr.AsSpan(0, pixels));
            RunDomainTransformRecursive(lSmooth, width, height, channels: 1, sigmaS, dHArr.AsSpan(0, pixels), dVArr.AsSpan(0, pixels));

            const float detailBoost = 3.0f;
            for (int i = 0; i < pixels; i++)
            {
                float orig = lab[i * 3] * inv255;
                float baseL = lSmooth[i];
                lab[i * 3] = (byte)Math.Clamp((int)MathF.Round((baseL + (detailBoost * (orig - baseL))) * 255f), 0, 255);
            }

            ColorSpaceConversions.ConvertCieLab8ToRgbInto(lab, packed, pixels, dstChannels: 3, isBgr: isBgr);
            UnpackColorRows(packed, src, srcStride, dst, dstStride, width, height, channels);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(dVArr);
            ArrayPool<float>.Shared.Return(dHArr);
            ArrayPool<float>.Shared.Return(smoothArr);
            ArrayPool<byte>.Shared.Return(labArr);
            ArrayPool<byte>.Shared.Return(packedArr);
        }
    }

    /// <summary>鉛筆素描效果濾波（同步輸出灰階素描及／或彩色鉛筆畫，支援 3 / 4 通道與 <paramref name="isBgr"/>，穩態 0 B 配置）。</summary>
    public static void PencilSketchInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dstGray,
        int grayStride,
        Span<byte> dstColor,
        int colorStride,
        int width,
        int height,
        int channels = 4,
        float sigmaS = 60f,
        float sigmaR = 0.07f,
        float shadeFactor = 0.02f,
        bool isBgr = false)
    {
        if (channels is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "PencilSketch requires 3 or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        if (dstGray.IsEmpty && dstColor.IsEmpty)
            throw new ArgumentException("At least one of dstGray or dstColor must be non-empty.", nameof(dstGray));
        if (!dstGray.IsEmpty)
        {
            PhotoBorder.ValidateImageBuffer(dstGray, width, height, 1, grayStride, nameof(dstGray));
            if (src.Overlaps(dstGray)) throw new InvalidOperationException("Source and dstGray must not overlap.");
        }
        if (!dstColor.IsEmpty)
        {
            PhotoBorder.ValidateImageBuffer(dstColor, width, height, channels, colorStride, nameof(dstColor));
            if (src.Overlaps(dstColor)) throw new InvalidOperationException("Source and dstColor must not overlap.");
        }
        if (!dstGray.IsEmpty && !dstColor.IsEmpty && dstGray.Overlaps(dstColor))
            throw new InvalidOperationException("dstGray and dstColor must not overlap.");
        ValidateNprSigmas(sigmaS, sigmaR);
        if (!float.IsFinite(shadeFactor) || !(shadeFactor > 0f))
            throw new ArgumentOutOfRangeException(nameof(shadeFactor), shadeFactor, "Shade factor must be a positive finite number.");

        int pixels = checked(width * height);
        float[] imgArr = ArrayPool<float>.Shared.Rent(checked(pixels * 3));
        float[] dHArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] dVArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] sketchArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] lineArr = ArrayPool<float>.Shared.Rent(checked((Math.Max(width, height) + 2) * 5));
        try
        {
            Span<float> img = imgArr.AsSpan(0, pixels * 3);
            Span<float> dH = dHArr.AsSpan(0, pixels);
            Span<float> dV = dVArr.AsSpan(0, pixels);
            Span<float> sketch = sketchArr.AsSpan(0, pixels);
            Span<float> lineBuf = lineArr.AsSpan(0, (Math.Max(width, height) + 2) * 5);

            LoadByteImageToFloat01(src, srcStride, width, height, channels, 3, img);
            ComputeDomainDerivatives(img, width, height, channels: 3, sigmaS, sigmaR, dH, dV);

            float strokeGain = 1f / MathF.Max(shadeFactor * 25f, 0.05f);
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int idx = row + x;
                    float gx = 0f, gy = 0f;
                    if (x > 0)
                    {
                        int p = idx * 3, pL = (idx - 1) * 3;
                        float d0 = img[p] - img[pL], d1 = img[p + 1] - img[pL + 1], d2 = img[p + 2] - img[pL + 2];
                        gx = MathF.Sqrt((d0 * d0) + (d1 * d1) + (d2 * d2));
                    }
                    if (y > 0)
                    {
                        int p = idx * 3, pU = (idx - width) * 3;
                        float d0 = img[p] - img[pU], d1 = img[p + 1] - img[pU + 1], d2 = img[p + 2] - img[pU + 2];
                        gy = MathF.Sqrt((d0 * d0) + (d1 * d1) + (d2 * d2));
                    }
                    sketch[idx] = MathF.Exp(-MathF.Sqrt((gx * gx) + (gy * gy)) * strokeGain);
                }
            }

            RunDomainTransformNormConv(sketch, width, height, channels: 1, sigmaS, dH, dV, lineBuf);

            int rOff = isBgr ? 2 : 0;
            int bOff = isBgr ? 0 : 2;
            float toneLift = Math.Clamp(shadeFactor * 10f, 0.02f, 0.5f);
            for (int i = 0; i < pixels; i++)
            {
                int p = i * 3;
                float lum = (0.299f * img[p + rOff]) + (0.587f * img[p + 1]) + (0.114f * img[p + bOff]);
                sketch[i] = Math.Clamp(sketch[i] * ((1f - toneLift) + (toneLift * lum)), 0f, 1f);
            }

            if (!dstGray.IsEmpty)
            {
                for (int y = 0; y < height; y++)
                {
                    int gOff = y * grayStride, row = y * width;
                    for (int x = 0; x < width; x++)
                        dstGray[gOff + x] = (byte)Math.Clamp((int)MathF.Round(sketch[row + x] * 255f), 0, 255);
                }
            }

            if (!dstColor.IsEmpty)
            {
                for (int y = 0; y < height; y++)
                {
                    int sOff = y * srcStride, dOff = y * colorStride, row = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        int si = sOff + (x * channels), di = dOff + (x * channels);
                        float r = src[si + rOff], g = src[si + 1], b = src[si + bOff];
                        float yOrig = (0.299f * r) + (0.587f * g) + (0.114f * b);
                        float cr = (r - yOrig) * 0.713f;
                        float cb = (b - yOrig) * 0.564f;
                        float yNew = sketch[row + x] * 255f;
                        dstColor[di + rOff] = (byte)Math.Clamp((int)MathF.Round(yNew + (1.403f * cr)), 0, 255);
                        dstColor[di + 1] = (byte)Math.Clamp((int)MathF.Round(yNew - (0.714f * cr) - (0.344f * cb)), 0, 255);
                        dstColor[di + bOff] = (byte)Math.Clamp((int)MathF.Round(yNew + (1.773f * cb)), 0, 255);
                        if (channels == 4) dstColor[di + 3] = src[si + 3];
                    }
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(lineArr);
            ArrayPool<float>.Shared.Return(sketchArr);
            ArrayPool<float>.Shared.Return(dVArr);
            ArrayPool<float>.Shared.Return(dHArr);
            ArrayPool<float>.Shared.Return(imgArr);
        }
    }

    /// <summary>水彩／油畫風格化非真實感渲染（支援 3 / 4 通道，4 通道保留 Alpha，穩態 0 B 配置）。</summary>
    public static void StylizationInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int channels = 4,
        float sigmaS = 60f,
        float sigmaR = 0.45f)
    {
        if (channels is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Stylization requires 3 or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");
        ValidateNprSigmas(sigmaS, sigmaR);

        int pixels = checked(width * height);
        float[] imgArr = ArrayPool<float>.Shared.Rent(checked(pixels * 3));
        float[] dHArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] dVArr = ArrayPool<float>.Shared.Rent(pixels);
        float[] lineArr = ArrayPool<float>.Shared.Rent(checked((Math.Max(width, height) + 2) * 5));
        float[] edgeArr = ArrayPool<float>.Shared.Rent(pixels);
        try
        {
            Span<float> img = imgArr.AsSpan(0, pixels * 3);
            Span<float> dH = dHArr.AsSpan(0, pixels);
            Span<float> dV = dVArr.AsSpan(0, pixels);
            Span<float> edge = edgeArr.AsSpan(0, pixels);

            LoadByteImageToFloat01(src, srcStride, width, height, channels, 3, img);
            ComputeDomainDerivatives(img, width, height, channels: 3, sigmaS, sigmaR, dH, dV);
            RunDomainTransformNormConv(img, width, height, channels: 3, sigmaS, dH, dV, lineArr.AsSpan(0, (Math.Max(width, height) + 2) * 5));

            float maxMag = 1e-5f;
            for (int y = 0; y < height; y++)
            {
                int yU = Math.Max(0, y - 1) * width, yC = y * width, yD = Math.Min(height - 1, y + 1) * width;
                for (int x = 0; x < width; x++)
                {
                    int xL = Math.Max(0, x - 1), xR = Math.Min(width - 1, x + 1);
                    float gx2 = 0f, gy2 = 0f;
                    for (int c = 0; c < 3; c++)
                    {
                        float gx = img[((yC + xR) * 3) + c] - img[((yC + xL) * 3) + c];
                        float gy = img[((yD + x) * 3) + c] - img[((yU + x) * 3) + c];
                        gx2 += gx * gx; gy2 += gy * gy;
                    }
                    float mag = MathF.Sqrt(gx2 + gy2);
                    edge[yC + x] = mag;
                    if (mag > maxMag) maxMag = mag;
                }
            }

            float invMax = 1f / maxMag;
            for (int y = 0; y < height; y++)
            {
                int sOff = y * srcStride, dOff = y * dstStride, row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int idx = row + x;
                    float normMag = edge[idx] * invMax;
                    float edgeFactor = normMag > 0.1f ? Math.Clamp(1f - ((normMag - 0.1f) * 1.1f), 0f, 1f) : 1f;
                    int p3 = idx * 3, dIdx = dOff + (x * channels);
                    dst[dIdx] = (byte)Math.Clamp((int)MathF.Round(img[p3] * edgeFactor * 255f), 0, 255);
                    dst[dIdx + 1] = (byte)Math.Clamp((int)MathF.Round(img[p3 + 1] * edgeFactor * 255f), 0, 255);
                    dst[dIdx + 2] = (byte)Math.Clamp((int)MathF.Round(img[p3 + 2] * edgeFactor * 255f), 0, 255);
                    if (channels == 4) dst[dIdx + 3] = src[sOff + (x * 4) + 3];
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(edgeArr);
            ArrayPool<float>.Shared.Return(lineArr);
            ArrayPool<float>.Shared.Return(dVArr);
            ArrayPool<float>.Shared.Return(dHArr);
            ArrayPool<float>.Shared.Return(imgArr);
        }
    }

    private static void ValidateNprSigmas(float sigmaS, float sigmaR)
    {
        if (!float.IsFinite(sigmaS) || !(sigmaS > 0f))
            throw new ArgumentOutOfRangeException(nameof(sigmaS), sigmaS, "sigmaS must be a positive finite number.");
        if (!float.IsFinite(sigmaR) || !(sigmaR > 0f))
            throw new ArgumentOutOfRangeException(nameof(sigmaR), sigmaR, "sigmaR must be a positive finite number.");
    }

    private static void PackColorRows(ReadOnlySpan<byte> src, int srcStride, int w, int h, int srcCh, Span<byte> dst)
    {
        for (int y = 0; y < h; y++)
        {
            int sOff = y * srcStride, dOff = y * w * 3;
            for (int x = 0; x < w; x++)
            {
                int si = sOff + (x * srcCh), di = dOff + (x * 3);
                dst[di] = src[si]; dst[di + 1] = src[si + 1]; dst[di + 2] = src[si + 2];
            }
        }
    }

    private static void UnpackColorRows(ReadOnlySpan<byte> packed, ReadOnlySpan<byte> src, int srcStride, Span<byte> dst, int dstStride, int w, int h, int dstCh)
    {
        for (int y = 0; y < h; y++)
        {
            int pOff = y * w * 3, sOff = y * srcStride, dOff = y * dstStride;
            for (int x = 0; x < w; x++)
            {
                int pi = pOff + (x * 3), di = dOff + (x * dstCh);
                dst[di] = packed[pi]; dst[di + 1] = packed[pi + 1]; dst[di + 2] = packed[pi + 2];
                if (dstCh == 4) dst[di + 3] = src[sOff + (x * 4) + 3];
            }
        }
    }

    private static void LoadByteImageToFloat01(ReadOnlySpan<byte> src, int srcStride, int w, int h, int srcCh, int colorCh, Span<float> dst)
    {
        const float inv255 = 1f / 255f;
        for (int y = 0; y < h; y++)
        {
            int sOff = y * srcStride, rowOff = y * w * colorCh;
            for (int x = 0; x < w; x++)
            {
                int si = sOff + (x * srcCh), di = rowOff + (x * colorCh);
                for (int c = 0; c < colorCh; c++) dst[di + c] = src[si + c] * inv255;
            }
        }
    }

    private static void StoreFloat01ToByteImage(ReadOnlySpan<float> src, ReadOnlySpan<byte> origSrc, int srcStride, Span<byte> dst, int dstStride, int w, int h, int dstCh, int colorCh)
    {
        for (int y = 0; y < h; y++)
        {
            int oOff = y * srcStride, dOff = y * dstStride, rowOff = y * w * colorCh;
            for (int x = 0; x < w; x++)
            {
                int si = rowOff + (x * colorCh), di = dOff + (x * dstCh);
                for (int c = 0; c < colorCh; c++) dst[di + c] = (byte)Math.Clamp((int)MathF.Round(src[si + c] * 255f), 0, 255);
                if (dstCh == 4) dst[di + 3] = origSrc[oOff + (x * 4) + 3];
            }
        }
    }

    private static void ComputeDomainDerivatives(ReadOnlySpan<float> img, int w, int h, int channels, float sigmaS, float sigmaR, Span<float> dH, Span<float> dV)
    {
        float ratio = sigmaS / sigmaR;
        if (!float.IsFinite(ratio) || ratio > 1e6f) ratio = 1e6f;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            dH[row] = 1f;
            for (int x = 1; x < w; x++)
            {
                int idx = row + x, p = idx * channels, pL = (idx - 1) * channels;
                float diff = 0f;
                for (int c = 0; c < channels; c++) diff += MathF.Abs(img[p + c] - img[pL + c]);
                float deriv = 1f + (ratio * diff);
                dH[idx] = float.IsFinite(deriv) && deriv <= 1e6f ? deriv : 1e6f;
            }
        }
        for (int x = 0; x < w; x++) dV[x] = 1f;
        for (int y = 1; y < h; y++)
        {
            int row = y * w, prev = (y - 1) * w;
            for (int x = 0; x < w; x++)
            {
                int p = (row + x) * channels, pU = (prev + x) * channels;
                float diff = 0f;
                for (int c = 0; c < channels; c++) diff += MathF.Abs(img[p + c] - img[pU + c]);
                float deriv = 1f + (ratio * diff);
                dV[row + x] = float.IsFinite(deriv) && deriv <= 1e6f ? deriv : 1e6f;
            }
        }
    }

    private static void RunDomainTransformRecursive(Span<float> img, int w, int h, int channels, float sigmaS, ReadOnlySpan<float> dH, ReadOnlySpan<float> dV)
    {
        float denom = MathF.Sqrt((1 << (2 * DomainTransformIterations)) - 1f);
        for (int iter = 0; iter < DomainTransformIterations; iter++)
        {
            float sigmaH = sigmaS * MathF.Sqrt(3f) * (1 << (DomainTransformIterations - (iter + 1))) / denom;
            float a = MathF.Exp(-MathF.Sqrt(2f) / MathF.Max(sigmaH, 1e-5f));

            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 1; x < w; x++)
                {
                    float v = MathF.Pow(a, dH[row + x]);
                    int p = (row + x) * channels, pPrev = (row + x - 1) * channels;
                    for (int c = 0; c < channels; c++) img[p + c] += v * (img[pPrev + c] - img[p + c]);
                }
                for (int x = w - 2; x >= 0; x--)
                {
                    float v = MathF.Pow(a, dH[row + x + 1]);
                    int p = (row + x) * channels, pNext = (row + x + 1) * channels;
                    for (int c = 0; c < channels; c++) img[p + c] += v * (img[pNext + c] - img[p + c]);
                }
            }
            for (int y = 1; y < h; y++)
            {
                int row = y * w, prev = (y - 1) * w;
                for (int x = 0; x < w; x++)
                {
                    float v = MathF.Pow(a, dV[row + x]);
                    int p = (row + x) * channels, pPrev = (prev + x) * channels;
                    for (int c = 0; c < channels; c++) img[p + c] += v * (img[pPrev + c] - img[p + c]);
                }
            }
            for (int y = h - 2; y >= 0; y--)
            {
                int row = y * w, next = (y + 1) * w;
                for (int x = 0; x < w; x++)
                {
                    float v = MathF.Pow(a, dV[next + x]);
                    int p = (row + x) * channels, pNext = (next + x) * channels;
                    for (int c = 0; c < channels; c++) img[p + c] += v * (img[pNext + c] - img[p + c]);
                }
            }
        }
    }

    private static void RunDomainTransformNormConv(Span<float> img, int w, int h, int channels, float sigmaS, ReadOnlySpan<float> dH, ReadOnlySpan<float> dV, Span<float> lineBuf)
    {
        float denom = MathF.Sqrt((1 << (2 * DomainTransformIterations)) - 1f);
        int maxDim = Math.Max(w, h);
        Span<float> ct = lineBuf.Slice(0, maxDim);
        Span<float> prefix = lineBuf.Slice(maxDim, (maxDim + 1) * channels);

        for (int iter = 0; iter < DomainTransformIterations; iter++)
        {
            float sigmaH = sigmaS * MathF.Sqrt(3f) * (1 << (DomainTransformIterations - (iter + 1))) / denom;
            float radius = MathF.Sqrt(3f) * sigmaH;

            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                ct[0] = 0f;
                for (int c = 0; c < channels; c++) prefix[c] = 0f;
                for (int x = 0; x < w; x++)
                {
                    if (x > 0) ct[x] = ct[x - 1] + dH[row + x];
                    int p = (row + x) * channels, prefPrev = x * channels, prefNext = (x + 1) * channels;
                    for (int c = 0; c < channels; c++) prefix[prefNext + c] = prefix[prefPrev + c] + img[p + c];
                }
                int lo = 0, hi = 0;
                for (int x = 0; x < w; x++)
                {
                    float minC = ct[x] - radius, maxC = ct[x] + radius;
                    while (lo < x && ct[lo] < minC) lo++;
                    while (hi + 1 < w && ct[hi + 1] <= maxC) hi++;
                    float invCnt = 1f / (hi - lo + 1);
                    int p = (row + x) * channels, pHi = (hi + 1) * channels, pLo = lo * channels;
                    for (int c = 0; c < channels; c++) img[p + c] = (prefix[pHi + c] - prefix[pLo + c]) * invCnt;
                }
            }
            for (int x = 0; x < w; x++)
            {
                ct[0] = 0f;
                for (int c = 0; c < channels; c++) prefix[c] = 0f;
                for (int y = 0; y < h; y++)
                {
                    if (y > 0) ct[y] = ct[y - 1] + dV[(y * w) + x];
                    int p = ((y * w) + x) * channels, prefPrev = y * channels, prefNext = (y + 1) * channels;
                    for (int c = 0; c < channels; c++) prefix[prefNext + c] = prefix[prefPrev + c] + img[p + c];
                }
                int lo = 0, hi = 0;
                for (int y = 0; y < h; y++)
                {
                    float minC = ct[y] - radius, maxC = ct[y] + radius;
                    while (lo < y && ct[lo] < minC) lo++;
                    while (hi + 1 < h && ct[hi + 1] <= maxC) hi++;
                    float invCnt = 1f / (hi - lo + 1);
                    int p = ((y * w) + x) * channels, pHi = (hi + 1) * channels, pLo = lo * channels;
                    for (int c = 0; c < channels; c++) img[p + c] = (prefix[pHi + c] - prefix[pLo + c]) * invCnt;
                }
            }
        }
    }
}
