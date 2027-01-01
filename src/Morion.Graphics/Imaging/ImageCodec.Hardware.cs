using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    public static bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out CodecExecutionInfo executionInfo,
        out string? error)
    {
        long t0 = Stopwatch.GetTimestamp();
        ImageFormat fmt = DetectFormat(encodedBytes);
        IHardwareImageCodec? hw = null;
        if (options.Mode != HardwareCodecMode.SoftwareOnly && HardwareAcceleration.ShouldUseHardwareCodec(options.Mode))
        {
            hw = HardwareAcceleration.GetCodecProvider();
        }

        if (hw is not null && hw.IsAvailable && fmt != ImageFormat.Svg && fmt != ImageFormat.Unknown)
        {
            if (hw.TryDecode(encodedBytes, in options, out image, out error))
            {
                executionInfo = new CodecExecutionInfo(true, hw.BackendName, fmt, ElapsedUs(t0));
                return true;
            }
            if (options.Mode == HardwareCodecMode.HardwareOnly)
            {
                executionInfo = new CodecExecutionInfo(false, hw.BackendName, fmt, ElapsedUs(t0));
                return false;
            }
        }
        else if (options.Mode == HardwareCodecMode.HardwareOnly)
        {
            image = null;
            error = "HARDWARE_CODEC_UNAVAILABLE: No active hardware codec provider is available.";
            executionInfo = new CodecExecutionInfo(false, "None", fmt, ElapsedUs(t0));
            return false;
        }

        if (!TryDecodeSoftwareWithOptions(encodedBytes, fmt, in options, out image, out error))
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
            return false;
        }

        executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
        return true;
    }

    public static bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out CodecExecutionInfo executionInfo,
        out string? error)
    {
        long t0 = Stopwatch.GetTimestamp();
        ImageFormat fmt = DetectFormat(encodedBytes);
        IHardwareImageCodec? hw = null;
        if (options.Mode != HardwareCodecMode.SoftwareOnly && HardwareAcceleration.ShouldUseHardwareCodec(options.Mode))
        {
            hw = HardwareAcceleration.GetCodecProvider();
        }

        if (hw is not null && hw.IsAvailable)
        {
            if (hw.TryDecodeAnimated(encodedBytes, in options, out animated, out error))
            {
                executionInfo = new CodecExecutionInfo(true, hw.BackendName, fmt, ElapsedUs(t0));
                return true;
            }
            if (options.Mode == HardwareCodecMode.HardwareOnly)
            {
                executionInfo = new CodecExecutionInfo(false, hw.BackendName, fmt, ElapsedUs(t0));
                return false;
            }
        }
        else if (options.Mode == HardwareCodecMode.HardwareOnly)
        {
            animated = null;
            error = "HARDWARE_CODEC_UNAVAILABLE: No active hardware codec provider is available.";
            executionInfo = new CodecExecutionInfo(false, "None", fmt, ElapsedUs(t0));
            return false;
        }

        bool ok = TryDecodeAnimated(encodedBytes, out animated, out error);
        executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
        return ok;
    }

    public static byte[] Encode(
        RgbaImage image,
        ImageFormat format,
        in CodecOptions options,
        out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(image);
        long t0 = Stopwatch.GetTimestamp();
        bool wantHw = HardwareAcceleration.ShouldUseHardwareCodec(options.Mode);
        IHardwareImageCodec? hw = wantHw ? HardwareAcceleration.GetCodecProvider() : null;

        if (hw is not null && hw.IsAvailable)
        {
            if (hw.TryEncode(image, format, in options, out byte[]? hwBytes, out _))
            {
                executionInfo = new CodecExecutionInfo(true, hw.BackendName, format, ElapsedUs(t0));
                return hwBytes;
            }
            if (options.Mode == HardwareCodecMode.HardwareOnly)
            {
                throw new InvalidOperationException($"HARDWARE_ENCODE_FAILED: Hardware encoder '{hw.BackendName}' could not encode {format}.");
            }
        }
        else if (options.Mode == HardwareCodecMode.HardwareOnly)
        {
            throw new InvalidOperationException("HARDWARE_ENCODE_UNAVAILABLE: No active hardware codec provider is available.");
        }

        byte[] swBytes = format switch
        {
            ImageFormat.Png => PngCodec.Encode(
                image,
                new PngEncodeOptions(
                    options.PngColorMode,
                    options.PngCompressionLevel,
                    options.PngAdaptiveFilter,
                    MaxDegreeOfParallelism: options.PngMaxDegreeOfParallelism)),
            ImageFormat.Jpeg => options.JpegProgressive || options.JpegOptimizeHuffman || options.JpegSubsampling is JpegSubsampling.Yuv422 or JpegSubsampling.Grayscale
                ? JpegEncoder.Encode(image.Pixels, image.Width, image.Height, new JpegEncodeOptions(options.Quality, options.JpegSubsampling, options.JpegProgressive, options.JpegOptimizeHuffman))
                : JpegEncoder.Encode(image.Pixels, image.Width, image.Height, options.Quality, options.JpegSubsampling),
            ImageFormat.WebP => options.Quality < 100
                ? WebPEncoder.EncodeLossy(image.Pixels, image.Width, image.Height, options.Quality)
                : WebPEncoder.EncodeLossless(image.Pixels, image.Width, image.Height),
            ImageFormat.Bmp => BmpEncoder.Encode(image.Pixels, image.Width, image.Height),
            ImageFormat.Gif => GifEncoder.Encode(image.Pixels, image.Width, image.Height),
            ImageFormat.Ico => IcoCodec.Encode(image),
            ImageFormat.Psd => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Tiff => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Exr => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Jpeg2000 => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Pnm => PnmCodec.Encode(image),
            ImageFormat.Hdr => RadianceHdrCodec.Encode(image),
            ImageFormat.Avif => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Heif => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Jxl => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Dng => EncodeViaRegisteredSoftwareCodec(image, format, in options),
            ImageFormat.Wbmp => NextGenImageCodec.EncodeWbmp(image.Pixels, image.Width, image.Height),
            _ => EncodeViaRegisteredSoftwareCodec(image, format, in options)
        };

        executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
        return swBytes;
    }

    private static byte[] EncodeViaRegisteredSoftwareCodec(RgbaImage image, ImageFormat format, in CodecOptions options)
    {
        if (TryGetSoftwareCodec(format, out ISoftwareImageCodec? codec))
        {
            if (codec.TryEncode(image, in options, out byte[]? encoded, out string? error))
                return encoded;
            throw new InvalidOperationException(error ?? $"SOFTWARE_ENCODE_FAILED: Software encoder for '{format}' failed.");
        }

        if (format == ImageFormat.Avif)
        {
            throw new InvalidOperationException("AVIF software encoder is not registered. Reference Morion.Graphics.Codecs.Av1 and call Av1CodecBootstrap.Register().");
        }
        if (format == ImageFormat.Heif)
        {
            throw new InvalidOperationException("HEIF_CODEC_NOT_REGISTERED: HEIF software encoder is not registered. Reference Morion.Graphics.Codecs.Hevc and call HevcCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Jxl)
        {
            throw new InvalidOperationException("JXL_CODEC_NOT_REGISTERED: JXL software encoder is not registered. Reference Morion.Graphics.Codecs.Jxl and call JxlCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Dng)
        {
            throw new InvalidOperationException("DNG_CODEC_NOT_REGISTERED: DNG software encoder is not registered. Reference Morion.Graphics.Codecs.Dng and call DngCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Psd)
        {
            throw new InvalidOperationException("PSD_CODEC_NOT_REGISTERED: PSD software encoder is not registered. Reference Morion.Graphics.Codecs.Psd and call PsdCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Tiff)
        {
            throw new InvalidOperationException("TIFF_CODEC_NOT_REGISTERED: TIFF software encoder is not registered. Reference Morion.Graphics.Codecs.Tiff and call TiffCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Exr)
        {
            throw new InvalidOperationException("EXR_CODEC_NOT_REGISTERED: EXR software encoder is not registered. Reference Morion.Graphics.Codecs.Exr and call ExrCodecBootstrap.Register().");
        }
        if (format == ImageFormat.Jpeg2000)
        {
            throw new InvalidOperationException("JPEG2000_CODEC_NOT_REGISTERED: JPEG 2000 software encoder is not registered. Reference Morion.Graphics.Codecs.Jp2 and call Jp2CodecBootstrap.Register().");
        }

        throw new NotSupportedException($"Encoding format '{format}' is not supported.");
    }

    public static byte[] EncodePng(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Png, in options, out executionInfo);

    public static byte[] EncodeJpeg(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Jpeg, in options, out executionInfo);

    public static byte[] EncodeWebP(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.WebP, in options, out executionInfo);

    public static byte[] EncodeBmp(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Bmp, in options, out executionInfo);

    public static byte[] EncodeGif(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Gif, in options, out executionInfo);

    public static byte[] EncodeIco(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Ico, in options, out executionInfo);

    public static byte[] EncodeWbmp(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Wbmp, in options, out executionInfo);

    public static byte[] EncodePsd(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Psd, in options, out executionInfo);

    public static byte[] EncodeTiff(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Tiff, in options, out executionInfo);

    public static byte[] EncodeExr(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Exr, in options, out executionInfo);

    public static byte[] EncodeHdr(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Hdr, in options, out executionInfo);

    public static byte[] EncodePnm(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Pnm, in options, out executionInfo);

    public static byte[] EncodeAvif(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Avif, in options, out executionInfo);

    public static byte[] EncodeHeif(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Heif, in options, out executionInfo);

    public static byte[] EncodeJxl(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Jxl, in options, out executionInfo);

    /// <summary>
    /// 將 <see cref="RgbaImage"/> 直接編碼寫入呼叫端緩衝區 <paramref name="destination"/>（WebP 與已註冊次世代編解碼器支援零輸出陣列配置直寫）。
    /// 緩衝區容量不足時安全回傳 <c>false</c> 且 <paramref name="bytesWritten"/> 為 <c>0</c>。
    /// </summary>
    public static bool TryEncodeInto(
        RgbaImage image,
        ImageFormat format,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(image);
        long t0 = Stopwatch.GetTimestamp();
        bytesWritten = 0;

        bool wantHw = HardwareAcceleration.ShouldUseHardwareCodec(options.Mode);
        IHardwareImageCodec? hw = wantHw ? HardwareAcceleration.GetCodecProvider() : null;
        if (hw is not null && hw.IsAvailable)
        {
            if (hw.TryEncode(image, format, in options, out byte[]? hwBytes, out _))
            {
                executionInfo = new CodecExecutionInfo(true, hw.BackendName, format, ElapsedUs(t0));
                if (destination.Length < hwBytes.Length) return false;
                hwBytes.CopyTo(destination);
                bytesWritten = hwBytes.Length;
                return true;
            }
            if (options.Mode == HardwareCodecMode.HardwareOnly)
            {
                executionInfo = new CodecExecutionInfo(false, hw.BackendName, format, ElapsedUs(t0));
                return false;
            }
        }
        else if (options.Mode == HardwareCodecMode.HardwareOnly)
        {
            executionInfo = new CodecExecutionInfo(false, "None", format, ElapsedUs(t0));
            return false;
        }

        if (format == ImageFormat.WebP)
        {
            bool okWebp = options.Quality < 100
                ? WebPEncoder.TryEncodeLossyInto(image.Pixels, image.Width, image.Height, destination, out bytesWritten, options.Quality)
                : WebPEncoder.TryEncodeLosslessInto(image.Pixels, image.Width, image.Height, destination, out bytesWritten);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okWebp;
        }

        if (format == ImageFormat.Pnm)
        {
            var srcInfo = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque);
            bool okPnm = PnmCodec.TryEncodePixmapInto(image.Pixels, in srcInfo, destination, out bytesWritten, out _, image.Width * 4);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okPnm;
        }

        if (format == ImageFormat.Hdr)
        {
            var srcInfo = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, AlphaType.Opaque);
            bool okHdr = RadianceHdrCodec.TryEncodePixmapInto(image.Pixels, in srcInfo, destination, out bytesWritten, out _, image.Width * 4);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okHdr;
        }

        if (TryGetSoftwareCodec(format, out ISoftwareImageCodec? swCodec))
        {
            bool okPlugin = swCodec.TryEncodeInto(image, in options, destination, out bytesWritten, out _);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okPlugin;
        }

        if (format is ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.Bmp or ImageFormat.Gif or ImageFormat.Ico or ImageFormat.Wbmp)
        {
            byte[] fallback = Encode(image, format, options with { Mode = HardwareCodecMode.SoftwareOnly }, out _);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            if (destination.Length < fallback.Length) return false;
            fallback.CopyTo(destination);
            bytesWritten = fallback.Length;
            return true;
        }

        executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
        return false;
    }

    /// <summary>將 <see cref="RgbaImage"/> 以零輸出陣列配置直寫為 WebP 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeWebPInto(
        RgbaImage image,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo) =>
        TryEncodeInto(image, ImageFormat.WebP, destination, in options, out bytesWritten, out executionInfo);

    /// <summary>將原始 RGBA8 緩衝區以零輸出陣列配置直寫為 WebP 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeWebPInto(
        ReadOnlySpan<byte> rgbaBytes,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        int quality = 80) =>
        quality < 100
            ? WebPEncoder.TryEncodeLossyInto(rgbaBytes, width, height, destination, out bytesWritten, quality)
            : WebPEncoder.TryEncodeLosslessInto(rgbaBytes, width, height, destination, out bytesWritten);

    /// <summary>將 <see cref="RgbaImage"/> 以零輸出陣列配置直寫為 AVIF 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeAvifInto(
        RgbaImage image,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo) =>
        TryEncodeInto(image, ImageFormat.Avif, destination, in options, out bytesWritten, out executionInfo);

    /// <summary>將原始 RGBA8 緩衝區以零輸出陣列配置直寫為 AVIF 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeAvifInto(
        ReadOnlySpan<byte> rgbaBytes,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        int quality = 90) =>
        NextGenImageCodec.TryEncodeAvifInto(rgbaBytes, width, height, destination, out bytesWritten, quality);

    /// <summary>將 <see cref="RgbaImage"/> 直寫為 HEIF 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeHeifInto(
        RgbaImage image,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo) =>
        TryEncodeInto(image, ImageFormat.Heif, destination, in options, out bytesWritten, out executionInfo);

    /// <summary>將原始 RGBA8 緩衝區以零輸出陣列配置直寫為 HEIF 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeHeifInto(
        ReadOnlySpan<byte> rgbaBytes,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        int quality = 90) =>
        NextGenImageCodec.TryEncodeHeifInto(rgbaBytes, width, height, destination, out bytesWritten, quality);

    /// <summary>將 <see cref="RgbaImage"/> 直寫為 JPEG XL 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeJxlInto(
        RgbaImage image,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo) =>
        TryEncodeInto(image, ImageFormat.Jxl, destination, in options, out bytesWritten, out executionInfo);

    /// <summary>將原始 RGBA8 緩衝區以零輸出陣列配置直寫為 JPEG XL 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeJxlInto(
        ReadOnlySpan<byte> rgbaBytes,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        int quality = 100,
        bool wrapContainer = false) =>
        NextGenImageCodec.TryEncodeJxlInto(rgbaBytes, width, height, destination, out bytesWritten, wrapContainer, quality);

    /// <summary>將 <see cref="RgbaImage"/> 直寫為 Adobe DNG 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeDngInto(
        RgbaImage image,
        Span<byte> destination,
        in CodecOptions options,
        out int bytesWritten,
        out CodecExecutionInfo executionInfo) =>
        TryEncodeInto(image, ImageFormat.Dng, destination, in options, out bytesWritten, out executionInfo);

    /// <summary>將原始 RGBA8 緩衝區以零輸出陣列配置直寫為 Adobe DNG 至呼叫端 <paramref name="destination"/>。</summary>
    public static bool TryEncodeDngInto(
        ReadOnlySpan<byte> rgbaBytes,
        int width,
        int height,
        Span<byte> destination,
        out int bytesWritten,
        bool bayerCfa = true,
        bool useDeflate = false) =>
        NextGenImageCodec.TryEncodeDngInto(rgbaBytes, width, height, destination, out bytesWritten, bayerCfa, useDeflate);

    /// <summary>將多幀影像序列編碼為動畫格式（支援 APNG、GIF、WebP 與已註冊的 AVIF/avis）。</summary>
    public static byte[] EncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        ImageFormat format,
        int loopCount = 0,
        int quality = 90)
    {
        ArgumentNullException.ThrowIfNull(frames);
        return format switch
        {
            ImageFormat.Png => PngCodec.EncodeAnimated(frames, loopCount),
            ImageFormat.Gif => GifEncoder.EncodeAnimated(frames, loopCount),
            ImageFormat.WebP => WebPEncoder.EncodeAnimated(frames, loopCount, quality),
            _ when TryGetSoftwareCodec(format, out ISoftwareImageCodec? codec) &&
                   codec.TryEncodeAnimated(frames, loopCount, quality, out byte[]? encoded, out _) => encoded,
            _ => throw new NotSupportedException($"Animated encoding is not supported for format '{format}'.")
        };
    }

    public static byte[] EncodeDng(RgbaImage image, in CodecOptions options, out CodecExecutionInfo executionInfo) =>
        Encode(image, ImageFormat.Dng, in options, out executionInfo);

    private static bool TryDecodeSoftwareWithOptions(
        ReadOnlySpan<byte> encodedBytes,
        ImageFormat fmt,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        bool ok = fmt == ImageFormat.Jpeg
            ? JpegDecoder.TryDecode(encodedBytes, options.ApplyExifOrientation, out image, out error)
            : (fmt == ImageFormat.Png
                ? PngCodec.TryDecode(encodedBytes, out image, out error, options.PngMaxDegreeOfParallelism)
                : TryDecodeFormat(encodedBytes, fmt, out image, out error));
        if (!ok || image is null) return false;

        if (options.Subset.HasValue)
        {
            RectI clamped = options.Subset.Value.Intersect(new RectI(0, 0, image.Width, image.Height));
            if (clamped.IsEmpty)
            {
                image = null;
                error = "SUBSET_EMPTY: Requested decode subset does not intersect image bounds.";
                return false;
            }
            byte[] sub = new byte[clamped.Width * clamped.Height * 4];
            for (int y = 0; y < clamped.Height; y++)
            {
                int srcOff = (((clamped.Top + y) * image.Width) + clamped.Left) * 4;
                image.RgbaPixels.AsSpan(srcOff, clamped.Width * 4).CopyTo(sub.AsSpan(y * clamped.Width * 4));
            }
            image = new RgbaImage(clamped.Width, clamped.Height, sub, RgbaImage.HasAnyNonOpaqueAlpha(sub, clamped.Width, clamped.Height));
        }

        if (options.TargetSize.HasValue && options.TargetSize.Value.X > 0 && options.TargetSize.Value.Y > 0 &&
            (options.TargetSize.Value.X != image.Width || options.TargetSize.Value.Y != image.Height))
        {
            image = ImageResizer.Resize(image, options.TargetSize.Value.X, options.TargetSize.Value.Y, SamplingOptions.LinearMipmap);
        }

        return true;
    }

    private static long ElapsedUs(long t0) =>
        ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
}
