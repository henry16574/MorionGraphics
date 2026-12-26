using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Dng;

/// <summary>
/// 純託管 <see cref="IDngSoftwareImageCodec"/> 外掛實作：提供 Adobe DNG / TIFF-EP 解碼（含高位深 <see cref="Pixmap"/>）與 DNG 1.4 編碼。
/// </summary>
public sealed partial class DngSoftwareImageCodec : IDngSoftwareImageCodec
{
    public static DngSoftwareImageCodec Instance { get; } = new();

    private DngSoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Dng;

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        if (DngPixelDecoder.TryDecodeDng(encodedBytes, out image))
        {
            error = null;
            return true;
        }
        error = "DNG_DECODE_FAILED: Invalid or unsupported Adobe DNG bitstream.";
        return false;
    }

    /// <summary>將 Adobe DNG 直接解碼至呼叫端預配置 RGBA8 緩衝區以消除 LOH 配置。</summary>
    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        byte[] dstRgba,
        out int width,
        out int height,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(dstRgba);
        return DngPixelDecoder.TryDecodeDngInto(encodedBytes, dstRgba, out width, out height, out error);
    }

    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        hasNonOpaqueAlpha = false;
        return DngPixelDecoder.TryDecodeDngInto(encodedBytes, destinationRgba, out width, out height, out error);
    }

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        if (DngPixelDecoder.TryDecodeDngPixmap(encodedBytes, targetFormat, out pixmap))
        {
            error = null;
            return true;
        }
        error = "DNG_DECODE_FAILED: Invalid or unsupported Adobe DNG bitstream.";
        return false;
    }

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
        return TryEncodeRgba(image.Pixels, image.Width, image.Height, in options, out encoded, out error);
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
        encoded = DngSpecEncoder.Encode(rgba, width, height);
        error = null;
        return true;
    }

    public bool TryEncodeInto(
        RgbaImage image,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        return TryEncodeRgbaInto(image.Pixels, image.Width, image.Height, in options, destination, out bytesWritten, out error);
    }

    public bool TryEncodeRgbaInto(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        out string? error)
    {
        _ = options;
        if (DngSpecEncoder.TryEncodeInto(rgba, width, height, destination, out bytesWritten))
        {
            error = null;
            return true;
        }
        error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for Adobe DNG output.";
        return false;
    }

    public byte[] EncodeDng(
        ReadOnlySpan<byte> rgba, int width, int height,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1) =>
        DngSpecEncoder.Encode(rgba, width, height, bayerCfa, useDeflate, bigEndian, orientation);

    public bool TryEncodeDngInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1) =>
        DngSpecEncoder.TryEncodeInto(rgba, width, height, destination, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
}
