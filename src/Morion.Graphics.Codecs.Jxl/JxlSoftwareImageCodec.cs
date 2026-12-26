using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

/// <summary>
/// Pure-managed <see cref="ISoftwareImageCodec"/> plugin implementing ISO/IEC 18181-1 JPEG XL
/// (bare codestream, ISOBMFF container, Modular lossless/lossy, VarDCT, animated JXL).
/// </summary>
public sealed partial class JxlSoftwareImageCodec : ISoftwareImageCodec
{
    internal const long MaxAnimatedTotalPixels = 268_435_456L;

    public static JxlSoftwareImageCodec Instance { get; } = new();

    private JxlSoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Jxl;

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(encodedBytes.Length);
        try
        {
            encodedBytes.CopyTo(rented);
            if (!JxlAnimationDecoder.TryOpen(rented.AsMemory(0, encodedBytes.Length), out JxlAnimationDecoder? decoder, out error))
            {
                image = null;
                return false;
            }

            using (decoder)
            {
                if (decoder.TryReadNextFrame(out ImageFrame currentFrame))
                {
                    while (currentFrame.DelayMs == 0 && decoder.TryReadNextFrame(out ImageFrame nextFrame))
                        currentFrame = nextFrame;
                    image = currentFrame.Image;
                    error = null;
                    return true;
                }
                image = null;
                error = decoder.LastError ?? "JXL_DECODE_FAILED: JPEG XL codestream contains no decodable frame.";
                return false;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>零複製 <see cref="ReadOnlyMemory{T}"/> JPEG XL 解碼入口。</summary>
    public bool TryDecode(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        if (!JxlAnimationDecoder.TryOpen(encodedBytes, out JxlAnimationDecoder? decoder, out error))
        {
            image = null;
            return false;
        }

        using (decoder)
        {
            if (decoder.TryReadNextFrame(out ImageFrame currentFrame))
            {
                while (currentFrame.DelayMs == 0 && decoder.TryReadNextFrame(out ImageFrame nextFrame))
                    currentFrame = nextFrame;
                image = currentFrame.Image;
                error = null;
                return true;
            }
            image = null;
            error = decoder.LastError ?? "JXL_DECODE_FAILED: JPEG XL codestream contains no decodable frame.";
            return false;
        }
    }

    /// <summary>將 JPEG XL 影像解碼結果寫入呼叫端緩衝區 <paramref name="dstRgba"/>。</summary>
    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        byte[] dstRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(dstRgba);
        return TryDecodeInto(encodedBytes, dstRgba.AsSpan(), out width, out height, out hasNonOpaqueAlpha, out error);
    }

    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        if (JxlAnimationDecoder.TryDecodeSingleFrameSpanInto(
            encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out bool fallbackRequired, out string? fastErr))
        {
            error = null;
            return true;
        }
        if (!fallbackRequired)
        {
            error = fastErr ?? "JXL_DECODE_FAILED: Invalid or unsupported JPEG XL bitstream.";
            return false;
        }

        if (!TryDecode(encodedBytes, out RgbaImage? img, out error) || img is null)
        {
            error ??= "JXL_DECODE_FAILED: Invalid or unsupported JPEG XL bitstream.";
            return false;
        }
        int need = checked(img.Width * img.Height * 4);
        if (destinationRgba.Length < need)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {destinationRgba.Length}.";
            return false;
        }
        img.Pixels.Slice(0, need).CopyTo(destinationRgba);
        width = img.Width;
        height = img.Height;
        hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
        error = null;
        return true;
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        if (!JxlAnimationDecoder.TryOpen(encodedBytes.ToArray(), out JxlAnimationDecoder? decoder, out error))
            return false;

        using (decoder)
        {
            var frames = new List<ImageFrame>();
            long totalPixels = 0;
            while (decoder.TryReadNextFrame(out ImageFrame frame))
            {
                totalPixels += (long)frame.Image.Width * frame.Image.Height;
                if (totalPixels > MaxAnimatedTotalPixels)
                {
                    error = "JXL_ANIMATION_TOO_LARGE: Decoded RGBA frames exceed safety pixel limit; use TryOpenAnimation for streaming playback.";
                    return false;
                }
                frames.Add(frame);
            }

            if (frames.Count == 0)
            {
                error = "JXL_DECODE_FAILED: JPEG XL codestream contains no decodable frames.";
                return false;
            }

            animated = new AnimatedImage(decoder.Width, decoder.Height, decoder.LoopCount, frames);
            error = null;
            return true;
        }
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        if (JxlAnimationDecoder.TryOpen(encodedBytes, out JxlAnimationDecoder? jxlDec, out error))
        {
            decoder = jxlDec;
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
        encoded = JxlSpecEncoder.Encode(rgba, width, height, options.Quality, wrapContainer: false);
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
        if (JxlSpecEncoder.TryEncodeInto(image.Pixels, image.Width, image.Height, destination, out bytesWritten, options.Quality, wrapContainer: false))
        {
            error = null;
            return true;
        }
        error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for JPEG XL output.";
        return false;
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
        if (JxlSpecEncoder.TryEncodeInto(rgba, width, height, destination, out bytesWritten, options.Quality, wrapContainer: false))
        {
            error = null;
            return true;
        }
        error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for JPEG XL output.";
        return false;
    }

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        pixmap = null;
        if (!JxlAnimationDecoder.TryOpen(encodedBytes.ToArray(), out JxlAnimationDecoder? decoder, out error))
            return false;

        using (decoder)
        {
            return decoder.TryReadNextFramePixmap(targetFormat, out pixmap, out error);
        }
    }
}
