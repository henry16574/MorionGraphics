using System.Buffers;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using AvaloniaAlphaFormat = Avalonia.Platform.AlphaFormat;
using AvaloniaPixelFormat = Avalonia.Platform.PixelFormat;
using MorionPixelFormat = Morion.Graphics.Imaging.PixelFormat;

namespace Morion.Graphics.Views.Avalonia;

/// <summary>
/// 零 <c>unsafe</c> 之 Morion <see cref="Pixmap"/> 與 Avalonia <see cref="WriteableBitmap"/> 雙向轉換橋接器。
/// </summary>
public static class AvaloniaBitmapConverter
{
    private static readonly Vector DefaultDpi = new(96.0, 96.0);

    /// <summary>
    /// 將任意像素格式緩衝區轉換為 <c>Bgra8888</c>（<c>Premul</c> / <c>sRGB</c>）之 Avalonia <see cref="WriteableBitmap"/>；
    /// 當 <paramref name="reusable"/> 尺寸與格式相符時直接就地覆寫重用。
    /// </summary>
    public static WriteableBitmap ToWriteableBitmap(
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        int rowBytes = 0,
        WriteableBitmap? reusable = null)
    {
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out int srcStride, out string? error))
        {
            if (info.Width <= 0 || info.Height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(info), error);
            }
            if (rowBytes > 0 && rowBytes < info.MinimumRowBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(rowBytes), error);
            }
            throw new ArgumentException(error, nameof(pixels));
        }

        int width = info.Width;
        int height = info.Height;
        long totalBytesLong = (long)width * height * 4L;
        if (totalBytesLong <= 0 || totalBytesLong > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(info), "Bitmap byte size exceeds supported limit.");
        }

        int dstLength = (int)totalBytesLong;
        int dstRowBytes = width * 4;
        var dstInfo = new PixmapInfo(width, height, MorionPixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);

        WriteableBitmap? target = null;
        if (reusable is not null && reusable.PixelSize.Width == width && reusable.PixelSize.Height == height)
        {
            using (ILockedFramebuffer probe = reusable.Lock())
            {
                if (probe.Size.Width == width
                    && probe.Size.Height == height
                    && probe.Format == PixelFormats.Bgra8888
                    && probe.AlphaFormat == AvaloniaAlphaFormat.Premul)
                {
                    target = reusable;
                }
            }
        }

        target ??= new WriteableBitmap(
            new PixelSize(width, height),
            DefaultDpi,
            PixelFormats.Bgra8888,
            AvaloniaAlphaFormat.Premul);

        byte[] scratch = ArrayPool<byte>.Shared.Rent(dstLength);
        try
        {
            PixelConverter.Convert(pixels, in info, scratch.AsSpan(0, dstLength), in dstInfo, srcStride, dstRowBytes);
            CopyBgraRowsToBitmap(scratch, width, height, dirtyRect: null, target);
            return target;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// 將 <see cref="Pixmap"/> 轉換為 Avalonia <see cref="WriteableBitmap"/>，尺寸與格式相符時重用 <paramref name="reusable"/>。
    /// </summary>
    public static WriteableBitmap ToWriteableBitmap(Pixmap pixmap, WriteableBitmap? reusable = null)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return ToWriteableBitmap(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, reusable);
    }

    /// <summary>
    /// 以零 <c>unsafe</c> 方式鎖定 Avalonia <see cref="WriteableBitmap"/> 並複製像素資料為 Morion <see cref="Pixmap"/>。
    /// </summary>
    public static Pixmap ToPixmap(WriteableBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        using ILockedFramebuffer fb = bitmap.Lock();
        int width = fb.Size.Width;
        int height = fb.Size.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("WriteableBitmap has invalid dimensions.", nameof(bitmap));
        }

        MorionPixelFormat format = MapPixelFormat(fb.Format);
        AlphaType alphaType = MapAlphaType(fb.AlphaFormat);
        var info = new PixmapInfo(width, height, format, alphaType, ColorSpace.Srgb);

        int minRowBytes = info.MinimumRowBytes;
        if (fb.RowBytes < minRowBytes)
        {
            throw new InvalidOperationException($"Locked framebuffer RowBytes ({fb.RowBytes}) is smaller than required ({minRowBytes}).");
        }

        long totalLong = (long)height * minRowBytes;
        if (totalLong <= 0 || totalLong > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(bitmap), "Bitmap byte size exceeds supported limit.");
        }

        byte[] buffer = new byte[(int)totalLong];
        if (fb.RowBytes == minRowBytes)
        {
            Marshal.Copy(fb.Address, buffer, 0, buffer.Length);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                IntPtr srcRow = IntPtr.Add(fb.Address, checked(y * fb.RowBytes));
                Marshal.Copy(srcRow, buffer, y * minRowBytes, minRowBytes);
            }
        }

        return new Pixmap(info, buffer, minRowBytes);
    }

    internal static void CopyBgraRowsToBitmap(
        byte[] bgraPixels,
        int width,
        int height,
        RectI? dirtyRect,
        WriteableBitmap target)
    {
        int srcRowBytes = checked(width * 4);
        RectI region;
        if (dirtyRect.HasValue)
        {
            region = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
            if (region.IsEmpty) return;
        }
        else
        {
            region = new RectI(0, 0, width, height);
        }

        using ILockedFramebuffer fb = target.Lock();
        if (fb.RowBytes < srcRowBytes)
        {
            throw new InvalidOperationException($"Locked framebuffer RowBytes ({fb.RowBytes}) is smaller than required ({srcRowBytes}).");
        }

        int copyRowBytes = region.Width * 4;
        if (region.Left == 0 && region.Top == 0 && region.Width == width && region.Height == height && fb.RowBytes == srcRowBytes)
        {
            Marshal.Copy(bgraPixels, 0, fb.Address, checked(srcRowBytes * height));
            return;
        }

        for (int row = 0; row < region.Height; row++)
        {
            int y = region.Top + row;
            int srcOffset = (y * srcRowBytes) + (region.Left * 4);
            IntPtr dstPtr = IntPtr.Add(fb.Address, checked((y * fb.RowBytes) + (region.Left * 4)));
            Marshal.Copy(bgraPixels, srcOffset, dstPtr, copyRowBytes);
        }
    }

    private static MorionPixelFormat MapPixelFormat(AvaloniaPixelFormat format)
    {
        if (format == PixelFormats.Bgra8888) return MorionPixelFormat.Bgra8888;
        if (format == PixelFormats.Rgba8888) return MorionPixelFormat.Rgba8888;
        if (format == PixelFormats.Rgb565) return MorionPixelFormat.Rgb565;
        if (format == PixelFormats.Rgb32) return MorionPixelFormat.Rgb888x;
        if (format == PixelFormats.Gray8) return MorionPixelFormat.Gray8;
        if (format == PixelFormats.Gray16) return MorionPixelFormat.Gray16;
        if (format == PixelFormats.Rgb24) return MorionPixelFormat.Rgb888;
        if (format == PixelFormats.Bgr24) return MorionPixelFormat.Bgr888;
        if (format == PixelFormats.Rgba64) return MorionPixelFormat.Rgba16161616;
        throw new NotSupportedException($"Unsupported Avalonia pixel format: {format}.");
    }

    private static AlphaType MapAlphaType(AvaloniaAlphaFormat alphaFormat) => alphaFormat switch
    {
        AvaloniaAlphaFormat.Premul => AlphaType.Premultiplied,
        AvaloniaAlphaFormat.Unpremul => AlphaType.Unpremultiplied,
        AvaloniaAlphaFormat.Opaque => AlphaType.Opaque,
        _ => AlphaType.Premultiplied
    };
}
