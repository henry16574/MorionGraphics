using System.Runtime.CompilerServices;

namespace Morion.Graphics.Photo;

/// <summary>影像邊界外推模式（與常見電腦視覺／影像處理慣例一致）。</summary>
public enum PhotoBorderMode : byte
{
    Constant = 0,
    Replicate = 1,
    Reflect = 2,
    Reflect101 = 3,
    Wrap = 4
}

/// <summary>影像修復演算法。</summary>
public enum PhotoInpaintMethod : byte
{
    /// <summary>基於 Navier-Stokes 渦度傳輸 PDE 之影像修復。</summary>
    NavierStokes = 0,

    /// <summary>基於 Telea 快速行進法（Fast Marching Method）之影像修復。</summary>
    Telea = 1
}

/// <summary>泊松無縫融合模式。</summary>
public enum PhotoSeamlessCloneMode : byte
{
    /// <summary>標準無縫融合：完全採用來源區域梯度場。</summary>
    NormalClone = 1,

    /// <summary>混合梯度融合：逐像素取來源與目標中絕對值較大之梯度。</summary>
    MixedClone = 2,

    /// <summary>單色紋理轉移：保留來源亮度紋理並融入目標色調。</summary>
    MonochromeTransfer = 3
}

/// <summary>域變換保邊平滑濾波演算法。</summary>
public enum PhotoEdgePreservingMode : byte
{
    /// <summary>遞迴式域變換濾波（Gastal-Oliveira Recursive Filter）。</summary>
    Recursive = 1,

    /// <summary>歸一化捲積域變換濾波（Normalized Convolution）。</summary>
    NormConv = 2
}

/// <summary>純託管影像邊界索引計算與通用驗證輔助器。</summary>
internal static class PhotoBorder
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Interpolate(int p, int len, PhotoBorderMode mode)
    {
        if ((uint)p < (uint)len) return p;
        if (len <= 0) return -1;

        return mode switch
        {
            PhotoBorderMode.Constant => -1,
            PhotoBorderMode.Replicate => p < 0 ? 0 : len - 1,
            PhotoBorderMode.Reflect => Reflect(p, len),
            PhotoBorderMode.Reflect101 => Reflect101(p, len),
            PhotoBorderMode.Wrap => Wrap(p, len),
            _ => -1
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reflect(int p, int len)
    {
        if (len == 1) return 0;
        int period = len * 2;
        int mod = p % period;
        if (mod < 0) mod += period;
        return mod >= len ? period - 1 - mod : mod;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reflect101(int p, int len)
    {
        if (len == 1) return 0;
        int period = (len - 1) * 2;
        int mod = p % period;
        if (mod < 0) mod += period;
        return mod >= len ? period - mod : mod;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Wrap(int p, int len)
    {
        int mod = p % len;
        return mod < 0 ? mod + len : mod;
    }

    public static void ValidateImageBuffer(ReadOnlySpan<byte> buf, int width, int height, int channels, int stride, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        long rowBytes = (long)width * channels;
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"Stride must be at least {rowBytes}.");
        long required = ((long)(height - 1) * stride) + rowBytes;
        if (buf.Length < required)
            throw new ArgumentException($"Buffer length ({buf.Length}) is smaller than required ({required}).", paramName);
    }

    public static void ValidateImageBuffer(Span<byte> buf, int width, int height, int channels, int stride, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        long rowBytes = (long)width * channels;
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"Stride must be at least {rowBytes}.");
        long required = ((long)(height - 1) * stride) + rowBytes;
        if (buf.Length < required)
            throw new ArgumentException($"Buffer length ({buf.Length}) is smaller than required ({required}).", paramName);
    }

    public static void CopyImage(ReadOnlySpan<byte> src, int srcStride, Span<byte> dst, int dstStride, int width, int height, int channels)
    {
        int rowBytes = checked(width * channels);
        for (int y = 0; y < height; y++)
        {
            src.Slice(y * srcStride, rowBytes).CopyTo(dst.Slice(y * dstStride, rowBytes));
        }
    }
}
