using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Exr;

/// <summary>
/// 純託管 OpenEXR 2.0 Scanline 便捷門面（零外部依賴、相容 NativeAOT）。
/// </summary>
public static class ExrCodec
{
    /// <summary>判斷位元組序列是否具有 OpenEXR 魔術簽章。</summary>
    public static bool IsExr(ReadOnlySpan<byte> data) => ExrHeaderParser.IsExr(data);

    /// <summary>將 OpenEXR 影像解碼並以 Reinhard 色調映射與 sRGB 轉換為 8-bit <see cref="RgbaImage"/>。</summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error) =>
        ExrScanlineDecoder.TryDecode(encodedBytes, out image, out error);

    /// <summary>將 OpenEXR 影像直接解碼寫入呼叫端 RGBA8888 緩衝區（零輸出陣列配置）。</summary>
    public static bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error) =>
        ExrScanlineDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

    /// <summary>將 OpenEXR 影像解碼為保留完整線性浮點動態範圍之 <see cref="Pixmap"/>。</summary>
    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error,
        PixelFormat? targetFormat = null) =>
        ExrScanlineDecoder.TryDecodePixmap(encodedBytes, targetFormat, out pixmap, out error);

    /// <summary>將 OpenEXR 影像直接解碼寫入呼叫端緩衝區（零輸出陣列配置，保留 HDR 浮點值與自訂列跨距）。</summary>
    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0) =>
        ExrScanlineDecoder.TryDecodePixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error);

    /// <summary>將 <see cref="RgbaImage"/> 編碼為 OpenEXR 位元組陣列。</summary>
    public static byte[] Encode(RgbaImage image, ExrEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ExrEncodeOptions opts = options ?? ExrEncodeOptions.Default;
        var info = new PixmapInfo(
            image.Width, image.Height, PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        if (!ExrScanlineEncoder.TryEncode(image.Pixels, in info, image.Width * 4, in opts, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "EXR_ENCODE_FAILED");
        return encoded;
    }

    /// <summary>將 <see cref="Pixmap"/> 編碼為 OpenEXR 位元組陣列（支援 HDR 浮點無損輸出）。</summary>
    public static byte[] Encode(Pixmap pixmap, ExrEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ExrEncodeOptions opts = options ?? ExrEncodeOptions.Default;
        if (!ExrScanlineEncoder.TryEncode(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, in opts, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "EXR_ENCODE_FAILED");
        return encoded;
    }

    /// <summary>嘗試將 <see cref="RgbaImage"/> 編碼為 OpenEXR 位元組陣列。</summary>
    public static bool TryEncode(
        RgbaImage image,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error,
        ExrEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ExrEncodeOptions opts = options ?? ExrEncodeOptions.Default;
        var info = new PixmapInfo(
            image.Width, image.Height, PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        return ExrScanlineEncoder.TryEncode(image.Pixels, in info, image.Width * 4, in opts, out encoded, out error);
    }

    /// <summary>嘗試將任意像素格式資料直接編碼寫入呼叫端緩衝區。</summary>
    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error,
        ExrEncodeOptions? options = null,
        int sourceRowBytes = 0)
    {
        ExrEncodeOptions opts = options ?? ExrEncodeOptions.Default;
        return ExrScanlineEncoder.TryEncodePixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, in opts, destination, out bytesWritten, out error);
    }
}

/// <summary>
/// 純託管 <see cref="ISoftwareImageCodec"/> 外掛實作：提供 OpenEXR 2.0 Scanline（UINT/HALF/FLOAT、None/RLE/ZIPS/ZIP）解碼與編碼。
/// </summary>
public sealed class ExrSoftwareImageCodec : ISoftwareImageCodec
{
    public static ExrSoftwareImageCodec Instance { get; } = new();

    private ExrSoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Exr;

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error) =>
        ExrScanlineDecoder.TryDecode(encodedBytes, out image, out error);

    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error) =>
        ExrScanlineDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error) =>
        ExrScanlineDecoder.TryDecodePixmap(encodedBytes, targetFormat, out pixmap, out error);

    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error) =>
        ExrScanlineDecoder.TryDecodePixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error);

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        _ = encodedBytes;
        animated = null;
        error = "EXR_ANIMATION_UNSUPPORTED: OpenEXR scanline codec does not support animated decoding.";
        return false;
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        _ = encodedBytes;
        decoder = null;
        error = "EXR_ANIMATION_UNSUPPORTED: OpenEXR scanline codec does not support animated streaming.";
        return false;
    }

    private static ExrEncodeOptions ResolveExrOptions(in CodecOptions options)
    {
        if (options.PngCompressionLevel == System.IO.Compression.CompressionLevel.NoCompression)
            return new ExrEncodeOptions(ExrCompression.None);
        if (options.PngCompressionLevel == System.IO.Compression.CompressionLevel.Fastest || options.Quality is > 0 and <= 30)
            return new ExrEncodeOptions(ExrCompression.Rle);
        return ExrEncodeOptions.Default;
    }

    public bool TryEncode(
        RgbaImage image,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        return ExrCodec.TryEncode(image, out encoded, out error, ResolveExrOptions(in options));
    }

    public bool TryEncodeRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            encoded = null;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(
            width, height, PixelFormat.Rgba8888,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        ExrEncodeOptions opts = ResolveExrOptions(in options);
        return ExrScanlineEncoder.TryEncode(rgba, in info, width * 4, in opts, out encoded, out error);
    }

    public bool TryEncodeRgbaInto(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            bytesWritten = 0;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(
            width, height, PixelFormat.Rgba8888,
            hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        ExrEncodeOptions opts = ResolveExrOptions(in options);
        return ExrScanlineEncoder.TryEncodePixmapInto(rgba, in info, width * 4, in opts, destination, out bytesWritten, out error);
    }

    public bool TryEncodeInto(
        RgbaImage image,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width, image.Height, PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        ExrEncodeOptions opts = ResolveExrOptions(in options);
        return ExrScanlineEncoder.TryEncodePixmapInto(image.Pixels, in info, image.Width * 4, in opts, destination, out bytesWritten, out error);
    }

    public bool TryEncodePixmap(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ExrEncodeOptions opts = ResolveExrOptions(in options);
        return ExrScanlineEncoder.TryEncode(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, in opts, out encoded, out error);
    }

    public bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        ExrEncodeOptions opts = ResolveExrOptions(in options);
        return ExrScanlineEncoder.TryEncodePixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, in opts, destination, out bytesWritten, out error);
    }
}
