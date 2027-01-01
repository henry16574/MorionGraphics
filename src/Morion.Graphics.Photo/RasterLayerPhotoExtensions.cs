using System.Buffers;
using Morion.Graphics.Layers;

namespace Morion.Graphics.Photo;

/// <summary><see cref="RasterLayer"/> 計算攝影學擴充方法（遵循 <see cref="LayerNode.Locked"/>、<see cref="RasterLayer.AlphaLocked"/> 與可選 <see cref="SelectionMask"/>）。</summary>
public static class RasterLayerPhotoExtensions
{
    /// <summary>對點陣圖層套用雙邊保邊濾波。</summary>
    public static void ApplyBilateralFilter(
        this RasterLayer layer,
        int diameter = 5,
        double sigmaColor = 50.0,
        double sigmaSpace = 50.0,
        PhotoBorderMode border = PhotoBorderMode.Reflect101,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoFilters.BilateralFilterInto(layer.Pixels.AsSpan(0, len), w, h, 4, stride, dst.AsSpan(0, len), stride, diameter, sigmaColor, sigmaSpace, border);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用中值濾波。</summary>
    public static void ApplyMedianBlur(this RasterLayer layer, int kSize = 3, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoFilters.MedianBlurInto(layer.Pixels.AsSpan(0, len), w, h, 4, stride, dst.AsSpan(0, len), stride, kSize);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用自導引濾波。</summary>
    public static void ApplyGuidedFilter(this RasterLayer layer, int radius = 4, double eps = 0.01, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] guide = ArrayPool<byte>.Shared.Rent(checked(w * h * 3));
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            int gStride = w * 3;
            for (int i = 0; i < w * h; i++)
            {
                guide[i * 3] = layer.Pixels[i * 4];
                guide[(i * 3) + 1] = layer.Pixels[(i * 4) + 1];
                guide[(i * 3) + 2] = layer.Pixels[(i * 4) + 2];
            }
            PhotoFilters.GuidedFilterInto(guide.AsSpan(0, w * h * 3), 3, gStride, layer.Pixels.AsSpan(0, len), 4, stride, dst.AsSpan(0, len), stride, w, h, radius, eps);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(dst);
            ArrayPool<byte>.Shared.Return(guide);
        }
    }

    /// <summary>對點陣圖層執行遮罩區域影像修復。</summary>
    public static void Inpaint(
        this RasterLayer layer,
        ReadOnlySpan<byte> mask,
        double inpaintRadius = 3.0,
        PhotoInpaintMethod method = PhotoInpaintMethod.Telea,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoEditing.InpaintInto(layer.Pixels.AsSpan(0, len), stride, mask, w, dst.AsSpan(0, len), stride, w, h, 4, inpaintRadius, method);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用域變換保邊濾波。</summary>
    public static void ApplyEdgePreservingFilter(
        this RasterLayer layer,
        PhotoEdgePreservingMode mode = PhotoEdgePreservingMode.Recursive,
        float sigmaS = 60f,
        float sigmaR = 0.4f,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoEffects.EdgePreservingFilterInto(layer.Pixels.AsSpan(0, len), stride, dst.AsSpan(0, len), stride, w, h, 4, mode, sigmaS, sigmaR);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用細節增強濾波。</summary>
    public static void ApplyDetailEnhance(this RasterLayer layer, float sigmaS = 10f, float sigmaR = 0.15f, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoEffects.DetailEnhanceInto(layer.Pixels.AsSpan(0, len), stride, dst.AsSpan(0, len), stride, w, h, 4, sigmaS, sigmaR);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用風格化濾波。</summary>
    public static void ApplyStylization(this RasterLayer layer, float sigmaS = 60f, float sigmaR = 0.45f, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoEffects.StylizationInto(layer.Pixels.AsSpan(0, len), stride, dst.AsSpan(0, len), stride, w, h, 4, sigmaS, sigmaR);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    /// <summary>對點陣圖層套用油畫風格化濾波。</summary>
    public static void ApplyOilPainting(this RasterLayer layer, int radius = 3, int dynamicRatio = 1, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ThrowIfLocked(layer);
        int w = layer.Width, h = layer.Height, stride = checked(w * 4), len = checked(stride * h);
        byte[] dst = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            PhotoEffects.OilPaintingInto(layer.Pixels.AsSpan(0, len), stride, dst.AsSpan(0, len), stride, w, h, 4, radius, dynamicRatio);
            CommitFilteredPixels(layer, dst.AsSpan(0, len), selection);
        }
        finally { ArrayPool<byte>.Shared.Return(dst); }
    }

    private static void ThrowIfLocked(RasterLayer layer)
    {
        if (layer.Locked)
            throw new InvalidOperationException($"Layer '{layer.Name}' is locked.");
    }

    private static void CommitFilteredPixels(RasterLayer layer, ReadOnlySpan<byte> filtered, SelectionMask? selection)
    {
        byte[] target = layer.Pixels;
        int w = layer.Width, h = layer.Height, pxCount = checked(w * h);
        bool keepAlpha = layer.AlphaLocked;
        if (selection is null)
        {
            if (!keepAlpha)
            {
                filtered.Slice(0, pxCount * 4).CopyTo(target);
                return;
            }
            for (int i = 0; i < pxCount; i++)
            {
                int bi = i * 4;
                target[bi] = filtered[bi];
                target[bi + 1] = filtered[bi + 1];
                target[bi + 2] = filtered[bi + 2];
            }
            return;
        }

        if (selection.Width != w || selection.Height != h)
            throw new ArgumentException($"Selection mask dimensions ({selection.Width}x{selection.Height}) do not match layer ({w}x{h}).", nameof(selection));

        byte[] cov = selection.Coverage;
        for (int i = 0; i < pxCount; i++)
        {
            int mask = cov[i];
            if (mask == 0) continue;
            int bi = i * 4;
            if (mask == 255)
            {
                target[bi] = filtered[bi];
                target[bi + 1] = filtered[bi + 1];
                target[bi + 2] = filtered[bi + 2];
                if (!keepAlpha) target[bi + 3] = filtered[bi + 3];
            }
            else
            {
                int inv = 255 - mask;
                target[bi] = (byte)(((target[bi] * inv) + (filtered[bi] * mask) + 127) / 255);
                target[bi + 1] = (byte)(((target[bi + 1] * inv) + (filtered[bi + 1] * mask) + 127) / 255);
                target[bi + 2] = (byte)(((target[bi + 2] * inv) + (filtered[bi + 2] * mask) + 127) / 255);
                if (!keepAlpha)
                    target[bi + 3] = (byte)(((target[bi + 3] * inv) + (filtered[bi + 3] * mask) + 127) / 255);
            }
        }
    }
}
