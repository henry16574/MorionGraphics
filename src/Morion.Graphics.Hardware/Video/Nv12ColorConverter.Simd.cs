using System.Runtime.CompilerServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// 零配置 RGBA/BGRA/RGB/BGR/RGBx ↔ NV12 轉換器（內部委派至公開統一的 <see cref="YuvPixelConverter"/>）。
/// </summary>
internal static class Nv12ColorConverter
{
    public static bool IsSupportedFormat(PixelFormat format) => YuvPixelConverter.IsSupportedPackedFormat(format);

    public static int GetBytesPerPixel(PixelFormat format) => YuvPixelConverter.GetBpp(format);

    public static bool ConvertToNv12(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertPackedToNv12Exact(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, bt709, fullRange);

    public static bool ConvertNv12ToPacked(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertNv12ToPackedExact(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, bt709, fullRange);

    internal static bool ConvertToNv12Scalar(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertPackedToNv12Exact(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, bt709, fullRange, forceScalar: true);

    internal static bool ConvertNv12ToPackedScalar(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertNv12ToPackedExact(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, bt709, fullRange, forceScalar: true);

    internal static bool ConvertToNv12Vector128(
        ReadOnlySpan<byte> src, int srcRowBytes, PixelFormat format, int width, int height,
        Span<byte> dstY, int dstYStride, Span<byte> dstUv, int dstUvStride,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertPackedToNv12Exact(src, srcRowBytes, format, width, height, dstY, dstYStride, dstUv, dstUvStride, bt709, fullRange, forceVector128: true);

    internal static bool ConvertNv12ToPackedVector128(
        ReadOnlySpan<byte> srcY, int srcYStride, ReadOnlySpan<byte> srcUv, int srcUvStride,
        int width, int height, Span<byte> dst, int dstRowBytes, PixelFormat format,
        bool bt709 = false, bool fullRange = false) =>
        YuvPixelConverter.ConvertNv12ToPackedExact(srcY, srcYStride, srcUv, srcUvStride, width, height, dst, dstRowBytes, format, bt709, fullRange, forceVector128: true);
}
