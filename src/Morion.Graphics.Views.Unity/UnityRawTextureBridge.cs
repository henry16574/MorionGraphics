using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Unity;

/// <summary>
/// 提供 Morion Top-Down <see cref="Pixmap"/> 與 Unity Bottom-Up 原始紋理緩衝區（<c>LoadRawTextureData</c> / <c>NativeArray&lt;byte&gt;</c> / <see cref="UnityColor32"/>）之間零配置、純安全 SIMD 雙向轉換。
/// </summary>
public static partial class UnityRawTextureBridge
{
    /// <summary>計算指定寬高與 <see cref="UnityTextureFormat"/> 所需的位元組總數（溢位保護）。</summary>
    /// <exception cref="ArgumentOutOfRangeException">當寬高小於等於零或格式無效時擲出。</exception>
    /// <exception cref="OverflowException">當總位元組數超過 <see cref="int.MaxValue"/> 時擲出。</exception>
    public static int GetRequiredByteCount(int width, int height, UnityTextureFormat format)
    {
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        if (width <= 0)
            ThrowOutOfRange(nameof(width), width, "Width must be greater than zero.");
        if (height <= 0)
            ThrowOutOfRange(nameof(height), height, "Height must be greater than zero.");

        return checked(width * height * bpp);
    }

    /// <summary>將 Morion 像素資料（Top-Down）以零堆積配置轉換寫入 Unity 原始紋理緩衝區。</summary>
    /// <param name="srcPixels">來源像素緩衝區。</param>
    /// <param name="srcInfo">來源像素資訊。</param>
    /// <param name="dstUnityBytes">目標 Unity 原始位元組緩衝區（緊密排列）。</param>
    /// <param name="dstFormat">目標 Unity 紋理格式。</param>
    /// <param name="flipVertically">是否垂直翻轉（Unity 紋理預設 Bottom-Up 為 <c>true</c>）。</param>
    /// <param name="srcRowBytes">來源每列跨距位元組數；傳入 <c>0</c> 表示緊密排列。</param>
    public static void ToUnityRawTextureInto(
        ReadOnlySpan<byte> srcPixels,
        in PixmapInfo srcInfo,
        Span<byte> dstUnityBytes,
        UnityTextureFormat dstFormat,
        bool flipVertically = true,
        int srcRowBytes = 0)
    {
        int width = srcInfo.Width;
        int height = srcInfo.Height;
        int srcBpp = srcInfo.BytesPerPixel;
        int dstBpp = UnityTextureFormatInfo.GetBytesPerPixel(dstFormat);
        int dstRequired = GetRequiredByteCount(width, height, dstFormat);
        int srcStride = ValidateDimensionsAndStride(width, height, srcBpp, srcRowBytes, nameof(srcRowBytes));

        ValidateStridedBufferLength(srcPixels.Length, width, height, srcBpp, srcStride, nameof(srcPixels));
        if (dstUnityBytes.Length < dstRequired)
            ThrowBufferTooSmall(nameof(dstUnityBytes), dstUnityBytes.Length, dstRequired);
        if (srcPixels.Overlaps(dstUnityBytes))
            ThrowBuffersOverlap();

        int dstStride = width * dstBpp;
        PixelFormat dstPixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(dstFormat);
        ConvertCore(
            srcPixels,
            srcInfo.Format,
            srcInfo.AlphaType,
            srcInfo.EffectiveColorSpace,
            srcStride,
            dstUnityBytes.Slice(0, dstRequired),
            dstPixelFormat,
            srcInfo.AlphaType,
            srcInfo.EffectiveColorSpace,
            dstStride,
            width,
            height,
            flipVertically);
    }

    /// <summary>將 Unity 原始紋理緩衝區以零堆積配置轉換寫入 Morion 像素緩衝區（Top-Down）。</summary>
    /// <param name="srcUnityBytes">來源 Unity 原始位元組緩衝區（緊密排列）。</param>
    /// <param name="width">影像寬度（像素）。</param>
    /// <param name="height">影像高度（像素）。</param>
    /// <param name="srcFormat">來源 Unity 紋理格式。</param>
    /// <param name="dstPixels">目標 Morion 像素緩衝區。</param>
    /// <param name="dstInfo">目標像素資訊（寬高須與 <paramref name="width"/>/<paramref name="height"/> 相符）。</param>
    /// <param name="flipVertically">是否垂直翻轉（Unity 紋理預設 Bottom-Up 為 <c>true</c>）。</param>
    /// <param name="dstRowBytes">目標每列跨距位元組數；傳入 <c>0</c> 表示緊密排列。</param>
    public static void FromUnityRawTextureInto(
        ReadOnlySpan<byte> srcUnityBytes,
        int width,
        int height,
        UnityTextureFormat srcFormat,
        Span<byte> dstPixels,
        in PixmapInfo dstInfo,
        bool flipVertically = true,
        int dstRowBytes = 0)
    {
        int srcBpp = UnityTextureFormatInfo.GetBytesPerPixel(srcFormat);
        int srcRequired = GetRequiredByteCount(width, height, srcFormat);
        if (dstInfo.Width != width || dstInfo.Height != height)
            ThrowDimensionMismatch();

        int dstBpp = dstInfo.BytesPerPixel;
        int dstStride = ValidateDimensionsAndStride(width, height, dstBpp, dstRowBytes, nameof(dstRowBytes));

        if (srcUnityBytes.Length < srcRequired)
            ThrowBufferTooSmall(nameof(srcUnityBytes), srcUnityBytes.Length, srcRequired);
        ValidateStridedBufferLength(dstPixels.Length, width, height, dstBpp, dstStride, nameof(dstPixels));
        if (srcUnityBytes.Overlaps(dstPixels))
            ThrowBuffersOverlap();

        int srcStride = width * srcBpp;
        PixelFormat srcPixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(srcFormat);
        ConvertCore(
            srcUnityBytes.Slice(0, srcRequired),
            srcPixelFormat,
            dstInfo.AlphaType,
            dstInfo.EffectiveColorSpace,
            srcStride,
            dstPixels,
            dstInfo.Format,
            dstInfo.AlphaType,
            dstInfo.EffectiveColorSpace,
            dstStride,
            width,
            height,
            flipVertically);
    }

    /// <summary>將 Morion 像素資料（Top-Down）以零堆積配置轉換寫入 <see cref="UnityColor32"/>（RGBA32）緩衝區。</summary>
    public static void ToUnityColor32Into(
        ReadOnlySpan<byte> srcPixels,
        in PixmapInfo srcInfo,
        Span<UnityColor32> dstColors,
        bool flipVertically = true,
        int srcRowBytes = 0)
    {
        int requiredPixels = GetRequiredPixelCount(srcInfo.Width, srcInfo.Height);
        if (dstColors.Length < requiredPixels)
            ThrowBufferTooSmall(nameof(dstColors), dstColors.Length, requiredPixels);

        ToUnityRawTextureInto(
            srcPixels,
            in srcInfo,
            MemoryMarshal.AsBytes(dstColors.Slice(0, requiredPixels)),
            UnityTextureFormat.Rgba32,
            flipVertically,
            srcRowBytes);
    }

    /// <summary>將 <see cref="UnityColor32"/>（RGBA32）緩衝區以零堆積配置轉換寫入 Morion 像素緩衝區（Top-Down）。</summary>
    public static void FromUnityColor32Into(
        ReadOnlySpan<UnityColor32> srcColors,
        int width,
        int height,
        Span<byte> dstPixels,
        in PixmapInfo dstInfo,
        bool flipVertically = true,
        int dstRowBytes = 0)
    {
        int requiredPixels = GetRequiredPixelCount(width, height);
        if (srcColors.Length < requiredPixels)
            ThrowBufferTooSmall(nameof(srcColors), srcColors.Length, requiredPixels);

        FromUnityRawTextureInto(
            MemoryMarshal.AsBytes(srcColors.Slice(0, requiredPixels)),
            width,
            height,
            UnityTextureFormat.Rgba32,
            dstPixels,
            in dstInfo,
            flipVertically,
            dstRowBytes);
    }

    /// <summary>配置並回傳轉換後的 Unity 原始紋理位元組陣列（委派至 <see cref="ToUnityRawTextureInto"/>）。</summary>
    public static byte[] ToUnityRawTexture(
        ReadOnlySpan<byte> srcPixels,
        in PixmapInfo srcInfo,
        UnityTextureFormat dstFormat,
        bool flipVertically = true,
        int srcRowBytes = 0)
    {
        int byteCount = GetRequiredByteCount(srcInfo.Width, srcInfo.Height, dstFormat);
        byte[] result = GC.AllocateUninitializedArray<byte>(byteCount);
        ToUnityRawTextureInto(srcPixels, in srcInfo, result, dstFormat, flipVertically, srcRowBytes);
        return result;
    }

    /// <summary>配置並回傳自 Unity 原始紋理緩衝區轉換後的 Morion 像素陣列（委派至 <see cref="FromUnityRawTextureInto"/>）。</summary>
    public static byte[] FromUnityRawTexture(
        ReadOnlySpan<byte> srcUnityBytes,
        int width,
        int height,
        UnityTextureFormat srcFormat,
        in PixmapInfo dstInfo,
        bool flipVertically = true,
        int dstRowBytes = 0)
    {
        if (dstInfo.Width != width || dstInfo.Height != height)
            ThrowDimensionMismatch();

        int dstBpp = dstInfo.BytesPerPixel;
        int stride = ValidateDimensionsAndStride(width, height, dstBpp, dstRowBytes, nameof(dstRowBytes));
        int minRow = checked(width * dstBpp);
        long totalLong = ((long)(height - 1) * stride) + minRow;
        if (totalLong > int.MaxValue)
            ThrowOverflow("Destination buffer byte count exceeds Int32.MaxValue.");

        int totalBytes = (int)totalLong;
        byte[] result = stride == minRow
            ? GC.AllocateUninitializedArray<byte>(totalBytes)
            : new byte[totalBytes];

        FromUnityRawTextureInto(srcUnityBytes, width, height, srcFormat, result, in dstInfo, flipVertically, dstRowBytes);
        return result;
    }

    private static int GetRequiredPixelCount(int width, int height)
    {
        if (width <= 0)
            ThrowOutOfRange(nameof(width), width, "Width must be greater than zero.");
        if (height <= 0)
            ThrowOutOfRange(nameof(height), height, "Height must be greater than zero.");

        return checked(width * height);
    }

    private static int ValidateDimensionsAndStride(int width, int height, int bytesPerPixel, int rowBytes, string rowBytesParamName)
    {
        if (width <= 0)
            ThrowOutOfRange(nameof(width), width, "Width must be greater than zero.");
        if (height <= 0)
            ThrowOutOfRange(nameof(height), height, "Height must be greater than zero.");

        long minRowLong = (long)width * bytesPerPixel;
        if (minRowLong > int.MaxValue)
            ThrowOverflow("Row byte count exceeds Int32.MaxValue.");

        int minRow = (int)minRowLong;
        if (rowBytes < 0)
            ThrowOutOfRange(rowBytesParamName, rowBytes, "RowBytes cannot be negative. Pass 0 for tightly packed rows.");

        int stride = rowBytes == 0 ? minRow : rowBytes;
        if (stride < minRow)
            ThrowOutOfRange(rowBytesParamName, rowBytes, "RowBytes cannot be smaller than Width * BytesPerPixel.");

        return stride;
    }

    private static void ValidateStridedBufferLength(int bufferLength, int width, int height, int bytesPerPixel, int stride, string paramName)
    {
        long minRow = (long)width * bytesPerPixel;
        long required = ((long)(height - 1) * stride) + minRow;
        if (bufferLength < required)
            ThrowBufferTooSmall(paramName, bufferLength, required);
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOutOfRange(string paramName, int actualValue, string message) =>
        throw new ArgumentOutOfRangeException(paramName, actualValue, message);

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowBufferTooSmall(string paramName, int actual, long required) =>
        throw new ArgumentException($"Buffer length {actual} is smaller than required {required}.", paramName);

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowBuffersOverlap() =>
        throw new ArgumentException("Source and destination buffers must not overlap.");

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDimensionMismatch() =>
        throw new ArgumentException("Source and destination dimensions must match.");

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOverflow(string message) =>
        throw new OverflowException(message);
}
