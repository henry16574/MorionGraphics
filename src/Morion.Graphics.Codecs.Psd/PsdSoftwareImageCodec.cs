using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Psd;

/// <summary>
/// 純託管 <see cref="ISoftwareImageCodec"/> 外掛實作：提供 Adobe Photoshop (PSD v1 / PSB v2) 1/8/16/32-bit 解碼、零配置跨格式直寫與無損編碼。
/// </summary>
public sealed class PsdSoftwareImageCodec : ISoftwareImageCodec
{
    public static PsdSoftwareImageCodec Instance { get; } = new();

    private PsdSoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Psd;

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error) =>
        PsdCodec.TryDecode(encodedBytes, out image, out error);

    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error) =>
        PsdCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error) =>
        PsdCodec.TryDecodePixmap(encodedBytes, out pixmap, out error, targetFormat);

    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error) =>
        PsdCodec.TryDecodePixmapInto(encodedBytes, destination, out info, out error, targetFormat, destinationRowBytes);

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        if (TryDecode(encodedBytes, out RgbaImage? img, out error))
        {
            animated = new AnimatedImage(img.Width, img.Height, 0, [new ImageFrame(img, 0)]);
            return true;
        }
        animated = null;
        return false;
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        if (TryDecodeAnimated(encodedBytes.Span, out AnimatedImage? animated, out error))
        {
            decoder = new BufferedAnimatedImageDecoder(animated);
            return true;
        }
        decoder = null;
        return false;
    }

    public bool TryEncode(
        RgbaImage image,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        _ = options;
        encoded = PsdCodec.Encode(image);
        error = null;
        return true;
    }

    public bool TryEncodeRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        _ = options;
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            encoded = null;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        encoded = PsdCodec.Encode(rgba, width, height);
        error = null;
        return true;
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
        _ = options;
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorManagement.ColorSpace.Srgb);
        return PsdCodec.TryEncodePixmapInto(rgba, in info, destination, out bytesWritten, out error, PsdEncodeOptions.Default, width * 4);
    }

    public bool TryEncodeInto(
        RgbaImage image,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        _ = options;
        var info = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorManagement.ColorSpace.Srgb);
        return PsdCodec.TryEncodePixmapInto(image.Pixels, in info, destination, out bytesWritten, out error, PsdEncodeOptions.Default, image.Width * 4);
    }

    public bool TryEncodePixmap(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        _ = options;
        encoded = PsdCodec.Encode(pixmap);
        error = null;
        return true;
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
        _ = options;
        return PsdCodec.TryEncodePixmapInto(sourcePixels, in sourceInfo, destination, out bytesWritten, out error, PsdEncodeOptions.Default, sourceRowBytes);
    }
}
