using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

/// <summary>
/// Pure-managed <see cref="ISoftwareImageCodec"/> plugin implementing ISO/IEC 18181-1 JPEG XL
/// (bare codestream, ISOBMFF container, Modular lossless/lossy, VarDCT, animated JXL).
/// </summary>
public sealed class JxlSoftwareImageCodec : ISoftwareImageCodec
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
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!TryDecode(encodedBytes, out RgbaImage? img, out error) || img is null)
            return false;
        int need = checked(img.Width * img.Height * 4);
        if (dstRgba.Length < need)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {dstRgba.Length}.";
            return false;
        }
        img.Pixels.Slice(0, need).CopyTo(dstRgba);
        width = img.Width;
        height = img.Height;
        hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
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
        encoded = JxlSpecEncoder.Encode(image.Pixels, image.Width, image.Height, options.Quality, wrapContainer: false);
        error = null;
        return true;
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
