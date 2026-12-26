using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 實作 <see cref="ISoftwareImageCodec"/> 之純託管 AVIF / AVIS 編解碼外掛。
/// </summary>
public sealed partial class Av1SoftwareImageCodec : ISoftwareImageCodec
{
    internal const long MaxAnimatedTotalPixels = 268_435_456L;

    public static Av1SoftwareImageCodec Instance { get; } = new();

    private Av1SoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Avif;

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        error = null;
        if (AvifContainerCodec.TryDecodeAvif(encodedBytes, out RgbaImage decoded))
        {
            image = decoded;
            return true;
        }

        // 無 meta box 的純軌道 avis 檔案：改由序列解碼器讀取首幀
        if (Av1SequenceDecoder.TryOpen(encodedBytes.ToArray(), out Av1SequenceDecoder? seq, out string? seqErr))
        {
            using (seq)
            {
                if (seq.TryReadNextFrame(out ImageFrame firstFrame))
                {
                    image = firstFrame.Image;
                    return true;
                }
                error = "AVIF_DECODE_FAILED: Animated AVIF track contains frames that cannot be decoded by the AV1 decoder.";
                image = null;
                return false;
            }
        }

        image = null;
        error = seqErr ?? "AVIF_DECODE_FAILED: Invalid or unsupported AVIF/AV1 bitstream.";
        return false;
    }

    /// <summary>將 AVIF 影像解碼結果寫入呼叫端緩衝區 <paramref name="dstRgba"/>。</summary>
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
        if (AvifContainerCodec.TryDecodeAvifInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out string? avifErr))
        {
            error = null;
            return true;
        }
        if (avifErr is not null && avifErr.StartsWith("DECODE_BUFFER_TOO_SMALL:", StringComparison.Ordinal))
        {
            error = avifErr;
            return false;
        }

        // 無 meta box 的純軌道 avis 檔案：改由序列解碼器讀取首幀
        if (Av1SequenceDecoder.TryOpen(encodedBytes.ToArray(), out Av1SequenceDecoder? seq, out string? seqErr))
        {
            using (seq)
            {
                if (seq.TryReadNextFrame(out ImageFrame firstFrame))
                {
                    RgbaImage img = firstFrame.Image;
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
            }
        }

        error = seqErr ?? avifErr ?? "AVIF_DECODE_FAILED: Invalid or unsupported AVIF/AV1 bitstream.";
        return false;
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        if (IsoBmffTrackParser.IsAnimatedBrandOrMultiFrame(encodedBytes, out _, out _, out _))
        {
            if (!Av1SequenceDecoder.TryOpen(encodedBytes.ToArray(), out Av1SequenceDecoder? seq, out error))
                return false;

            using (seq)
            {
                var frames = new List<ImageFrame>(Math.Max(1, Math.Min(seq.FrameCount, 1024)));
                long totalPixels = 0;
                while (seq.TryReadNextFrame(out ImageFrame frame))
                {
                    totalPixels += (long)frame.Image.Width * frame.Image.Height;
                    if (totalPixels > MaxAnimatedTotalPixels)
                    {
                        error = "AVIF_ANIMATION_TOO_LARGE: Decoded RGBA frames exceed the safety pixel limit; use TryOpenAnimation for streaming playback.";
                        return false;
                    }
                    frames.Add(frame);
                }

                if (frames.Count == 0 || (seq.FrameCount > 0 && frames.Count < seq.FrameCount))
                {
                    error = "AVIF_DECODE_FAILED: Animated AVIF contains corrupted or unsupported AV1 samples.";
                    return false;
                }

                animated = new AnimatedImage(seq.Width, seq.Height, seq.LoopCount, frames);
                error = null;
                return true;
            }
        }

        if (TryDecode(encodedBytes, out RgbaImage? single, out error))
        {
            animated = new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)]);
            return true;
        }
        return false;
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        if (IsoBmffTrackParser.IsAnimatedBrandOrMultiFrame(encodedBytes.Span, out _, out _, out _))
        {
            if (Av1SequenceDecoder.TryOpen(encodedBytes, out Av1SequenceDecoder? seq, out error))
            {
                decoder = seq;
                return true;
            }
            decoder = null;
            return false;
        }

        if (TryDecode(encodedBytes.Span, out RgbaImage? single, out error))
        {
            decoder = new BufferedAnimatedImageDecoder(
                new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)]));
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
        encoded = AvifContainerCodec.EncodeAvif(rgba, width, height, options.Quality);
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
        if (AvifContainerCodec.TryEncodeAvifInto(image.Pixels, image.Width, image.Height, destination, out bytesWritten, options.Quality))
        {
            error = null;
            return true;
        }
        error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for AVIF output.";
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
        if (AvifContainerCodec.TryEncodeAvifInto(rgba, width, height, destination, out bytesWritten, options.Quality))
        {
            error = null;
            return true;
        }
        error = "ENCODE_BUFFER_TOO_SMALL: Destination buffer is too small for AVIF output.";
        return false;
    }

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        if (AvifContainerCodec.TryDecodeAvifPixmap(encodedBytes, targetFormat, out pixmap) && pixmap is not null)
        {
            error = null;
            return true;
        }
        if (TryDecode(encodedBytes, out RgbaImage? img, out error))
        {
            Pixmap basePm = Pixmap.FromRgbaImage(img);
            pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
                ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
                : basePm;
            return true;
        }
        pixmap = null;
        return false;
    }

    public bool TryEncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        int loopCount,
        int quality,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = AvifCodec.EncodeAvifAnimated(frames, loopCount, quality);
        error = null;
        return true;
    }
}
