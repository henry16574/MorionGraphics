using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Unity;

public static partial class UnityRawTextureBridge
{
    private static void ConvertCore(
        ReadOnlySpan<byte> src,
        PixelFormat srcFormat,
        AlphaType srcAlpha,
        ColorSpace srcColorSpace,
        int srcStride,
        Span<byte> dst,
        PixelFormat dstFormat,
        AlphaType dstAlpha,
        ColorSpace dstColorSpace,
        int dstStride,
        int width,
        int height,
        bool flipVertically)
    {
        bool sameCs = ReferenceEquals(srcColorSpace, dstColorSpace);
        bool sameAlpha = srcAlpha == dstAlpha;

        if (sameCs && sameAlpha)
        {
            if (srcFormat == dstFormat)
            {
                CopyRows(src, srcStride, dst, dstStride, width, height, GetPixelFormatBpp(srcFormat), flipVertically);
                return;
            }

            if ((srcFormat == PixelFormat.Rgba8888 && dstFormat == PixelFormat.Bgra8888) ||
                (srcFormat == PixelFormat.Bgra8888 && dstFormat == PixelFormat.Rgba8888))
            {
                SwapRbRows(src, srcStride, dst, dstStride, width, height, flipVertically, forceOpaqueAlpha: false);
                return;
            }

            if (srcFormat == PixelFormat.Rgb888x && dstFormat == PixelFormat.Rgba8888)
            {
                ForceOpaque32Rows(src, srcStride, dst, dstStride, width, height, flipVertically);
                return;
            }

            if (srcFormat == PixelFormat.Rgb888x && dstFormat == PixelFormat.Bgra8888)
            {
                SwapRbRows(src, srcStride, dst, dstStride, width, height, flipVertically, forceOpaqueAlpha: true);
                return;
            }

            if (srcFormat == PixelFormat.Rgba8888 && dstFormat == PixelFormat.Rgb888x)
            {
                ForceOpaque32Rows(src, srcStride, dst, dstStride, width, height, flipVertically);
                return;
            }

            if (srcFormat == PixelFormat.Bgra8888 && dstFormat == PixelFormat.Rgb888x)
            {
                SwapRbRows(src, srcStride, dst, dstStride, width, height, flipVertically, forceOpaqueAlpha: true);
                return;
            }

            if ((srcFormat == PixelFormat.Rgb888 && dstFormat == PixelFormat.Bgr888) ||
                (srcFormat == PixelFormat.Bgr888 && dstFormat == PixelFormat.Rgb888))
            {
                SwapRgb24Rows(src, srcStride, dst, dstStride, width, height, flipVertically);
                return;
            }

            if (srcFormat == PixelFormat.Rgb888 && dstFormat == PixelFormat.Rgba8888)
            {
                ExpandRgb24To32Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: false);
                return;
            }

            if (srcFormat == PixelFormat.Rgb888 && dstFormat == PixelFormat.Bgra8888)
            {
                ExpandRgb24To32Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: true);
                return;
            }

            if (srcFormat == PixelFormat.Bgr888 && dstFormat == PixelFormat.Rgba8888)
            {
                ExpandRgb24To32Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: true);
                return;
            }

            if (srcFormat == PixelFormat.Bgr888 && dstFormat == PixelFormat.Bgra8888)
            {
                ExpandRgb24To32Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: false);
                return;
            }

            if (srcFormat == PixelFormat.Rgba8888 && dstFormat == PixelFormat.Rgb888)
            {
                Pack32ToRgb24Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: false);
                return;
            }

            if (srcFormat == PixelFormat.Bgra8888 && dstFormat == PixelFormat.Rgb888)
            {
                Pack32ToRgb24Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: true);
                return;
            }

            if (srcFormat == PixelFormat.Rgba8888 && dstFormat == PixelFormat.Bgr888)
            {
                Pack32ToRgb24Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: true);
                return;
            }

            if (srcFormat == PixelFormat.Bgra8888 && dstFormat == PixelFormat.Bgr888)
            {
                Pack32ToRgb24Rows(src, srcStride, dst, dstStride, width, height, flipVertically, swapRb: false);
                return;
            }
        }

        ConvertViaPixelConverter(
            src,
            srcFormat,
            srcAlpha,
            srcColorSpace,
            srcStride,
            dst,
            dstFormat,
            dstAlpha,
            dstColorSpace,
            dstStride,
            width,
            height,
            flipVertically);
    }

    private static void CopyRows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int bytesPerPixel,
        bool flipVertically)
    {
        int rowBytes = width * bytesPerPixel;
        if (!flipVertically && srcStride == rowBytes && dstStride == rowBytes)
        {
            long totalLong = (long)rowBytes * height;
            if (totalLong <= int.MaxValue)
            {
                src.Slice(0, (int)totalLong).CopyTo(dst.Slice(0, (int)totalLong));
                return;
            }
        }

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            src.Slice(y * srcStride, rowBytes).CopyTo(dst.Slice(dstY * dstStride, rowBytes));
        }
    }

    private static void SwapRbRows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        bool flipVertically,
        bool forceOpaqueAlpha)
    {
        int rowBytes = width * 4;
        if (!flipVertically && srcStride == rowBytes && dstStride == rowBytes)
        {
            long totalPixels = (long)width * height;
            if (totalPixels <= int.MaxValue && totalPixels * 4L <= int.MaxValue)
            {
                SwapRbPixels(src, dst, (int)totalPixels, forceOpaqueAlpha);
                return;
            }
        }

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            SwapRbPixels(
                src.Slice(y * srcStride, rowBytes),
                dst.Slice(dstY * dstStride, rowBytes),
                width,
                forceOpaqueAlpha);
        }
    }

    private static void ForceOpaque32Rows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        bool flipVertically)
    {
        int rowBytes = width * 4;
        if (!flipVertically && srcStride == rowBytes && dstStride == rowBytes)
        {
            long totalPixels = (long)width * height;
            if (totalPixels <= int.MaxValue && totalPixels * 4L <= int.MaxValue)
            {
                ForceOpaque32Pixels(src, dst, (int)totalPixels);
                return;
            }
        }

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            ForceOpaque32Pixels(
                src.Slice(y * srcStride, rowBytes),
                dst.Slice(dstY * dstStride, rowBytes),
                width);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SwapRbPixels(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount, bool forceOpaqueAlpha)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            if (Avx2.IsSupported && pixelCount >= 8)
            {
                Vector256<byte> mask256 = Vector256.Create(
                    (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                    2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                if (!forceOpaqueAlpha)
                {
                    for (; i <= pixelCount - 8; i += 8)
                    {
                        int off = i << 2;
                        Vector256<byte> v = Vector256.Create<byte>(src.Slice(off, 32));
                        Avx2.Shuffle(v, mask256).CopyTo(dst.Slice(off, 32));
                    }
                }
                else
                {
                    Vector256<byte> alpha256 = Vector256.Create(0xFF000000u).AsByte();
                    for (; i <= pixelCount - 8; i += 8)
                    {
                        int off = i << 2;
                        Vector256<byte> v = Vector256.Create<byte>(src.Slice(off, 32));
                        Avx2.Or(Avx2.Shuffle(v, mask256), alpha256).CopyTo(dst.Slice(off, 32));
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated && i <= pixelCount - 4)
            {
                Vector128<byte> mask128 = Vector128.Create(
                    (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                if (!forceOpaqueAlpha)
                {
                    for (; i <= pixelCount - 4; i += 4)
                    {
                        int off = i << 2;
                        Vector128<byte> v = Vector128.Create<byte>(src.Slice(off, 16));
                        Vector128.Shuffle(v, mask128).CopyTo(dst.Slice(off, 16));
                    }
                }
                else
                {
                    Vector128<byte> alpha128 = Vector128.Create(0xFF000000u).AsByte();
                    for (; i <= pixelCount - 4; i += 4)
                    {
                        int off = i << 2;
                        Vector128<byte> v = Vector128.Create<byte>(src.Slice(off, 16));
                        (Vector128.Shuffle(v, mask128) | alpha128).CopyTo(dst.Slice(off, 16));
                    }
                }
            }
        }

        if (!forceOpaqueAlpha)
        {
            for (; i < pixelCount; i++)
            {
                int off = i << 2;
                byte b0 = src[off];
                byte b1 = src[off + 1];
                byte b2 = src[off + 2];
                byte b3 = src[off + 3];
                dst[off] = b2;
                dst[off + 1] = b1;
                dst[off + 2] = b0;
                dst[off + 3] = b3;
            }
        }
        else
        {
            for (; i < pixelCount; i++)
            {
                int off = i << 2;
                byte b0 = src[off];
                byte b1 = src[off + 1];
                byte b2 = src[off + 2];
                dst[off] = b2;
                dst[off + 1] = b1;
                dst[off + 2] = b0;
                dst[off + 3] = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ForceOpaque32Pixels(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            if (Avx2.IsSupported && pixelCount >= 8)
            {
                Vector256<byte> alpha256 = Vector256.Create(0xFF000000u).AsByte();
                for (; i <= pixelCount - 8; i += 8)
                {
                    int off = i << 2;
                    Avx2.Or(Vector256.Create<byte>(src.Slice(off, 32)), alpha256).CopyTo(dst.Slice(off, 32));
                }
            }

            if (Vector128.IsHardwareAccelerated && i <= pixelCount - 4)
            {
                Vector128<byte> alpha128 = Vector128.Create(0xFF000000u).AsByte();
                for (; i <= pixelCount - 4; i += 4)
                {
                    int off = i << 2;
                    (Vector128.Create<byte>(src.Slice(off, 16)) | alpha128).CopyTo(dst.Slice(off, 16));
                }
            }
        }

        for (; i < pixelCount; i++)
        {
            int off = i << 2;
            dst[off] = src[off];
            dst[off + 1] = src[off + 1];
            dst[off + 2] = src[off + 2];
            dst[off + 3] = 255;
        }
    }

    private static void SwapRgb24Rows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        bool flipVertically)
    {
        int rowBytes = width * 3;
        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            ReadOnlySpan<byte> sRow = src.Slice(y * srcStride, rowBytes);
            Span<byte> dRow = dst.Slice(dstY * dstStride, rowBytes);
            for (int x = 0; x < rowBytes; x += 3)
            {
                byte c0 = sRow[x];
                byte c1 = sRow[x + 1];
                byte c2 = sRow[x + 2];
                dRow[x] = c2;
                dRow[x + 1] = c1;
                dRow[x + 2] = c0;
            }
        }
    }

    private static void ExpandRgb24To32Rows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        bool flipVertically,
        bool swapRb)
    {
        int sRowBytes = width * 3;
        int dRowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            ReadOnlySpan<byte> sRow = src.Slice(y * srcStride, sRowBytes);
            Span<byte> dRow = dst.Slice(dstY * dstStride, dRowBytes);
            if (!swapRb)
            {
                for (int x = 0, si = 0, di = 0; x < width; x++, si += 3, di += 4)
                {
                    dRow[di] = sRow[si];
                    dRow[di + 1] = sRow[si + 1];
                    dRow[di + 2] = sRow[si + 2];
                    dRow[di + 3] = 255;
                }
            }
            else
            {
                for (int x = 0, si = 0, di = 0; x < width; x++, si += 3, di += 4)
                {
                    dRow[di] = sRow[si + 2];
                    dRow[di + 1] = sRow[si + 1];
                    dRow[di + 2] = sRow[si];
                    dRow[di + 3] = 255;
                }
            }
        }
    }

    private static void Pack32ToRgb24Rows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        bool flipVertically,
        bool swapRb)
    {
        int sRowBytes = width * 4;
        int dRowBytes = width * 3;
        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            ReadOnlySpan<byte> sRow = src.Slice(y * srcStride, sRowBytes);
            Span<byte> dRow = dst.Slice(dstY * dstStride, dRowBytes);
            if (!swapRb)
            {
                for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += 3)
                {
                    dRow[di] = sRow[si];
                    dRow[di + 1] = sRow[si + 1];
                    dRow[di + 2] = sRow[si + 2];
                }
            }
            else
            {
                for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += 3)
                {
                    dRow[di] = sRow[si + 2];
                    dRow[di + 1] = sRow[si + 1];
                    dRow[di + 2] = sRow[si];
                }
            }
        }
    }

    private static void ConvertViaPixelConverter(
        ReadOnlySpan<byte> src,
        PixelFormat srcFormat,
        AlphaType srcAlpha,
        ColorSpace srcColorSpace,
        int srcStride,
        Span<byte> dst,
        PixelFormat dstFormat,
        AlphaType dstAlpha,
        ColorSpace dstColorSpace,
        int dstStride,
        int width,
        int height,
        bool flipVertically)
    {
        if (!flipVertically)
        {
            var fullSrcInfo = new PixmapInfo(width, height, srcFormat, srcAlpha, srcColorSpace);
            var fullDstInfo = new PixmapInfo(width, height, dstFormat, dstAlpha, dstColorSpace);
            PixelConverter.Convert(src, in fullSrcInfo, dst, in fullDstInfo, srcStride, dstStride);
            return;
        }

        var rowSrcInfo = new PixmapInfo(width, 1, srcFormat, srcAlpha, srcColorSpace);
        var rowDstInfo = new PixmapInfo(width, 1, dstFormat, dstAlpha, dstColorSpace);
        int sRowBytes = width * rowSrcInfo.BytesPerPixel;
        int dRowBytes = width * rowDstInfo.BytesPerPixel;

        for (int y = 0; y < height; y++)
        {
            int dstY = height - 1 - y;
            PixelConverter.Convert(
                src.Slice(y * srcStride, sRowBytes),
                in rowSrcInfo,
                dst.Slice(dstY * dstStride, dRowBytes),
                in rowDstInfo,
                sRowBytes,
                dRowBytes);
        }
    }

    private static int GetPixelFormatBpp(PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgba1010102 or PixelFormat.GrayF32 => 4,
        PixelFormat.Rgb565 or PixelFormat.Gray16 => 2,
        PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
        PixelFormat.Gray8 or PixelFormat.Alpha8 => 1,
        PixelFormat.Rgb161616 or PixelFormat.Bgr161616 => 6,
        PixelFormat.RgbaF16 or PixelFormat.Rgba16161616 => 8,
        PixelFormat.RgbF32 => 12,
        PixelFormat.RgbaF32 => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };
}
