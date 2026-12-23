using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Dng;

/// <summary>
/// 純託管 <see cref="IDngSoftwareImageCodec"/> 外掛實作：提供 Adobe DNG / TIFF-EP 解碼（含高位深 <see cref="Pixmap"/>）與 DNG 1.4 編碼。
/// </summary>
public sealed class DngSoftwareImageCodec : IDngSoftwareImageCodec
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
        out string? error) =>
        DngPixelDecoder.TryDecodeDngInto(encodedBytes, dstRgba, out width, out height, out error);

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
        encoded = DngSpecEncoder.Encode(image.Pixels, image.Width, image.Height);
        error = null;
        return true;
    }

    public byte[] EncodeDng(
        ReadOnlySpan<byte> rgba, int width, int height,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1) =>
        DngSpecEncoder.Encode(rgba, width, height, bayerCfa, useDeflate, bigEndian, orientation);
}
