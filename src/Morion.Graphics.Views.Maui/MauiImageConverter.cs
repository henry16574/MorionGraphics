using System.Buffers.Binary;
using System.IO;
using Microsoft.Maui.Controls;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views.Maui;

/// <summary>
/// 零第三方相依之 .NET MAUI 影像轉換工具：以 <c>BITMAPV4HEADER</c>（<c>BI_BITFIELDS</c>、top-down 32-bit BGRA、保留 Alpha 與 sRGB 色彩標籤）進行零配置編碼並建立 <see cref="ImageSource"/>。
/// </summary>
public static class MauiImageConverter
{
    /// <summary>BMP 檔案標頭（14 bytes）與 <c>BITMAPV4HEADER</c>（108 bytes）之總長度。</summary>
    public const int Bmp32HeaderSize = 122;

    private const int BitmapFileHeaderSize = 14;
    private const int BitmapV4HeaderSize = 108;
    private const uint BiBitfields = 3u;
    private const uint RedMask = 0x00FF0000u;
    private const uint GreenMask = 0x0000FF00u;
    private const uint BlueMask = 0x000000FFu;
    private const uint AlphaMask = 0xFF000000u;
    private const uint LcsSrgb = 0x73524742u;

    /// <summary>計算指定寬高之 BMP32（<c>BITMAPV4HEADER</c> + top-down BGRA32 像素）總位元組數。</summary>
    /// <exception cref="ArgumentOutOfRangeException">寬或高小於等於 0。</exception>
    /// <exception cref="OverflowException">計算總位元組數時發生整數溢位。</exception>
    public static int GetBmp32ByteCount(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        return checked(Bmp32HeaderSize + checked(checked(width * height) * 4));
    }

    /// <summary>將 RGBA8888 像素以嚴格零配置方式編碼為 top-down <c>BITMAPV4HEADER</c> BGRA32 BMP。</summary>
    /// <param name="rgbaPixels">來源 RGBA8888 像素資料。</param>
    /// <param name="width">影像寬度（像素）。</param>
    /// <param name="height">影像高度（像素）。</param>
    /// <param name="destination">輸出緩衝區，長度須至少為 <see cref="GetBmp32ByteCount(int, int)"/>。</param>
    /// <param name="bytesWritten">實際寫入的位元組數；失敗時為 0。</param>
    /// <param name="rowBytes">來源列跨距（0 表示緊密排列 <c>width * 4</c>）。</param>
    /// <returns>成功編碼回傳 <see langword="true"/>；參數無效、溢位、緩衝區重疊或空間不足回傳 <see langword="false"/>。</returns>
    public static bool TryEncodeBmp32Into(
        ReadOnlySpan<byte> rgbaPixels,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        int rowBytes = 0)
    {
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        return TryEncodePixmapBmp32Into(rgbaPixels, in info, destination, out bytesWritten, rowBytes);
    }

    /// <summary>將任意 <see cref="PixelFormat"/> 像素以零配置方式編碼為 top-down <c>BITMAPV4HEADER</c> BGRA32 BMP。</summary>
    /// <param name="pixels">來源像素資料。</param>
    /// <param name="info">來源像素格式與尺寸描述。</param>
    /// <param name="destination">輸出緩衝區。</param>
    /// <param name="bytesWritten">實際寫入的位元組數；失敗時為 0。</param>
    /// <param name="rowBytes">來源列跨距（0 表示緊密排列）。</param>
    /// <returns>成功編碼回傳 <see langword="true"/>；參數無效、溢位、緩衝區重疊或空間不足回傳 <see langword="false"/>。</returns>
    public static bool TryEncodePixmapBmp32Into(
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        Span<byte> destination,
        out int bytesWritten,
        int rowBytes = 0)
    {
        bytesWritten = 0;
        if (info.Width <= 0 || info.Height <= 0)
        {
            return false;
        }

        int width = info.Width;
        int height = info.Height;

        if (!TryComputeByteCounts(width, height, out int dstRowBytes, out int pixelBytes, out int totalBytes))
        {
            return false;
        }

        if (destination.Length < totalBytes)
        {
            return false;
        }

        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out int srcStride, out _))
        {
            return false;
        }

        Span<byte> target = destination.Slice(0, totalBytes);
        if (pixels.Overlaps(target))
        {
            return false;
        }

        AlphaType targetAlpha = info.AlphaType == AlphaType.Opaque ? AlphaType.Opaque : AlphaType.Unpremultiplied;
        var dstInfo = new PixmapInfo(width, height, PixelFormat.Bgra8888, targetAlpha, ColorSpace.Srgb);

        WriteBmpV4Header(target.Slice(0, Bmp32HeaderSize), width, height, pixelBytes, totalBytes);
        PixelConverter.Convert(pixels, in info, target.Slice(Bmp32HeaderSize, pixelBytes), in dstInfo, srcStride, dstRowBytes);

        bytesWritten = totalBytes;
        return true;
    }

    /// <summary>將指定像素資料編碼為 BMP32 並建立 <see cref="ImageSource"/>。</summary>
    /// <param name="pixels">來源像素資料。</param>
    /// <param name="info">來源像素格式與尺寸描述。</param>
    /// <param name="rowBytes">來源列跨距（0 表示緊密排列）。</param>
    /// <returns>可由 MAUI <see cref="Image"/> 顯示的串流式 <see cref="ImageSource"/>。</returns>
    public static ImageSource ToImageSource(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0)
    {
        if (info.Width <= 0 || info.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(info), "Image dimensions must be positive.");
        }

        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out _, out string? error))
        {
            throw new ArgumentException(error, nameof(pixels));
        }

        int totalBytes = GetBmp32ByteCount(info.Width, info.Height);
        byte[] bytes = GC.AllocateUninitializedArray<byte>(totalBytes);
        if (!TryEncodePixmapBmp32Into(pixels, in info, bytes, out int bytesWritten, rowBytes))
        {
            throw new ArgumentException("Failed to encode pixel buffer into BMP32.", nameof(pixels));
        }

        byte[] encoded = bytesWritten == bytes.Length ? bytes : bytes[..bytesWritten];
        return ImageSource.FromStream(() => new MemoryStream(encoded, writable: false));
    }

    /// <summary>將 <see cref="Pixmap"/> 編碼為 BMP32 並建立 <see cref="ImageSource"/>。</summary>
    /// <param name="pixmap">來源像素圖。</param>
    /// <returns>可由 MAUI <see cref="Image"/> 顯示的串流式 <see cref="ImageSource"/>。</returns>
    public static ImageSource ToImageSource(Pixmap pixmap)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return ToImageSource(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes);
    }

    private static bool TryComputeByteCounts(int width, int height, out int dstRowBytes, out int pixelBytes, out int totalBytes)
    {
        dstRowBytes = 0;
        pixelBytes = 0;
        totalBytes = 0;

        long rowBytesLong = (long)width * 4L;
        long pixelBytesLong = rowBytesLong * height;
        long totalBytesLong = Bmp32HeaderSize + pixelBytesLong;

        if (rowBytesLong <= 0 || rowBytesLong > int.MaxValue || pixelBytesLong <= 0 || totalBytesLong > int.MaxValue)
        {
            return false;
        }

        dstRowBytes = (int)rowBytesLong;
        pixelBytes = (int)pixelBytesLong;
        totalBytes = (int)totalBytesLong;
        return true;
    }

    private static void WriteBmpV4Header(Span<byte> header, int width, int height, int pixelBytes, int totalBytes)
    {
        header.Clear();

        // BITMAPFILEHEADER (14 bytes)
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(header[2..], (uint)totalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header[10..], Bmp32HeaderSize);

        // BITMAPV4HEADER (108 bytes, starts at offset 14)
        Span<byte> dib = header.Slice(BitmapFileHeaderSize, BitmapV4HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[0..], BitmapV4HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(dib[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(dib[8..], -height); // Negative height = top-down scanline order
        BinaryPrimitives.WriteUInt16LittleEndian(dib[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib[14..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[16..], BiBitfields);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[20..], (uint)pixelBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[40..], RedMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[44..], GreenMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[48..], BlueMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[52..], AlphaMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dib[56..], LcsSrgb);
    }
}
