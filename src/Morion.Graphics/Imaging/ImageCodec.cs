using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>統一影像編解碼與格式嗅探入口（支援 PNG / JPEG / BMP / GIF / WebP / ICO / SVG，以及可開關硬體加速路徑）。</summary>
public static partial class ImageCodec
{
    private static readonly Lock SoftwareCodecsSync = new();
    private static readonly Dictionary<ImageFormat, ISoftwareImageCodec> SoftwareCodecs = [];

    /// <summary>註冊指定影像格式的純託管軟體編解碼外掛（零反射、相容 NativeAOT）。</summary>
    public static void RegisterSoftwareCodec(ISoftwareImageCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        lock (SoftwareCodecsSync)
            SoftwareCodecs[codec.Format] = codec;
    }

    /// <summary>僅當指定影像格式尚未註冊時才註冊軟體編解碼外掛，絕不覆寫使用者手動註冊的實作。</summary>
    public static bool RegisterSoftwareCodecIfUnset(ISoftwareImageCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        lock (SoftwareCodecsSync)
        {
            if (SoftwareCodecs.ContainsKey(codec.Format))
                return false;
            SoftwareCodecs[codec.Format] = codec;
            return true;
        }
    }

    /// <summary>取消註冊指定影像格式的軟體編解碼外掛。</summary>
    public static bool UnregisterSoftwareCodec(ImageFormat format)
    {
        lock (SoftwareCodecsSync)
            return SoftwareCodecs.Remove(format);
    }

    /// <summary>取得已註冊之指定影像格式軟體編解碼外掛。</summary>
    public static bool TryGetSoftwareCodec(ImageFormat format, [NotNullWhen(true)] out ISoftwareImageCodec? codec)
    {
        lock (SoftwareCodecsSync)
            return SoftwareCodecs.TryGetValue(format, out codec);
    }

    public static ImageFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return ImageFormat.Unknown;
        switch (data[0])
        {
            case 0x00:
                if (IsJp2(data)) return ImageFormat.Jpeg2000;
                break;
            case 0x89:
                if (PngCodec.IsPng(data)) return ImageFormat.Png;
                break;
            case 0xFF:
                if (data.Length >= 2 && data[1] == 0xD8) return ImageFormat.Jpeg;
                if (NextGen.Jp2HeaderProbe.IsJ2kCodestream(data)) return ImageFormat.Jpeg2000;
                if (NextGenImageCodec.IsJxl(data)) return ImageFormat.Jxl;
                break;
            case 0x38:
                if (NextGen.PsdHeaderProbe.IsPsd(data)) return ImageFormat.Psd;
                break;
            case 0x42:
                if (BmpDecoder.IsBmp(data)) return ImageFormat.Bmp;
                break;
            case 0x47:
                if (GifDecoder.IsGif(data)) return ImageFormat.Gif;
                break;
            case 0x52:
                if (WebPDecoder.IsWebP(data)) return ImageFormat.WebP;
                break;
            case 0x76:
                if (IsExr(data)) return ImageFormat.Exr;
                break;
            case 0x23:
                if (RadianceHdrCodec.IsHdr(data)) return ImageFormat.Hdr;
                break;
            case 0x50:
                if (PnmCodec.IsPnm(data)) return ImageFormat.Pnm;
                break;
        }
        if (IcoCodec.IsIco(data)) return ImageFormat.Ico;
        if (NextGenImageCodec.TryDetectIsoBmffImageFormat(data, out ImageFormat isoFormat)) return isoFormat;
        if (NextGenImageCodec.IsJxl(data)) return ImageFormat.Jxl;
        // CRITICAL: DNG shares the TIFF header (II*\0 / MM\0*) and is distinguished by tag 0xC612.
        if (NextGenImageCodec.IsDng(data)) return ImageFormat.Dng;
        if (IsTiff(data)) return ImageFormat.Tiff;
        if (SvgInspector.IsSvg(data)) return ImageFormat.Svg;
        if (NextGenImageCodec.IsWbmp(data)) return ImageFormat.Wbmp;
        return ImageFormat.Unknown;
    }

    public static bool IsTiff(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return false;
        bool be;
        if (data[0] == (byte)'I' && data[1] == (byte)'I') be = false;
        else if (data[0] == (byte)'M' && data[1] == (byte)'M') be = true;
        else return false;

        ushort magic = be
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2))
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2));
        if (magic == 42) return true;
        if (magic == 43 && data.Length >= 16)
        {
            ushort offsetSize = be
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
            ushort reserved = be
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
            return offsetSize == 8 && reserved == 0;
        }
        return false;
    }

    public static bool IsExr(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x76 && data[1] == 0x2F && data[2] == 0x31 && data[3] == 0x01;

    /// <summary>偵測資料是否為 ISO/IEC 15444-1 JPEG 2000 容器（.jp2）或原始位元流（.j2k）。</summary>
    public static bool IsJp2(ReadOnlySpan<byte> data) =>
        NextGen.Jp2HeaderProbe.IsJp2OrJ2k(data);

    public static bool TryDecodeAnimated(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
    {
        switch (DetectFormat(encodedBytes))
        {
            case ImageFormat.Png:
                return PngCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
            case ImageFormat.Gif:
                if (GifDecoder.TryDecodeAnimated(encodedBytes, out animated)) { error = null; return true; }
                error = "GIF_DECODE_FAILED: Unsupported or corrupted animated GIF.";
                return false;
            case ImageFormat.WebP:
                if (WebPAnimationDecoder.TryDecodeAnimated(encodedBytes, out animated)) { error = null; return true; }
                error = "WEBP_DECODE_FAILED: Unsupported or corrupted animated WebP.";
                return false;
            case ImageFormat.Avif:
                if (TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? avifCodec))
                    return avifCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "AVIF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Av1 and call Av1CodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;
            case ImageFormat.Heif:
                if (TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? heifAnimCodec))
                    return heifAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "HEIF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Hevc and call HevcCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;
            case ImageFormat.Jxl:
                if (TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? jxlAnimCodec))
                    return jxlAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "JXL_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Jxl and call JxlCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;
            case ImageFormat.Dng:
                if (TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? dngAnimCodec))
                    return dngAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "DNG_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Dng and call DngCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;
            case ImageFormat.Psd:
                if (TryGetSoftwareCodec(ImageFormat.Psd, out ISoftwareImageCodec? psdAnimCodec))
                    return psdAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "PSD_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Psd and call PsdCodecBootstrap.Register().";
                return false;
            case ImageFormat.Tiff:
                if (TryGetSoftwareCodec(ImageFormat.Tiff, out ISoftwareImageCodec? tiffAnimCodec))
                    return tiffAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "TIFF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Tiff and call TiffCodecBootstrap.Register().";
                return false;
            case ImageFormat.Exr:
                if (TryGetSoftwareCodec(ImageFormat.Exr, out ISoftwareImageCodec? exrAnimCodec))
                    return exrAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "EXR_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Exr and call ExrCodecBootstrap.Register().";
                return false;
            case ImageFormat.Jpeg2000:
                if (TryGetSoftwareCodec(ImageFormat.Jpeg2000, out ISoftwareImageCodec? jp2AnimCodec))
                    return jp2AnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                animated = null;
                error = "JPEG2000_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Jp2 and call Jp2CodecBootstrap.Register().";
                return false;
            default:
                if (TryGetSoftwareCodec(DetectFormat(encodedBytes), out ISoftwareImageCodec? extAnimCodec))
                    return extAnimCodec.TryDecodeAnimated(encodedBytes, out animated, out error);
                if (TryDecode(encodedBytes, out RgbaImage? single, out error))
                {
                    animated = new AnimatedImage(single.Width, single.Height, 0, [new ImageFrame(single, 0)]);
                    return true;
                }
                animated = null;
                return false;
        }
    }

    /// <summary>
    /// 開啟串流式逐幀動畫解碼器：若格式具已註冊的 <see cref="ISoftwareImageCodec"/> 則優先委派其串流解碼器；
    /// 否則回退至 <see cref="TryDecodeAnimated(ReadOnlySpan{byte}, out AnimatedImage?, out string?)"/> 並包裝為緩衝式逐幀讀取器。
    /// </summary>
    public static bool TryOpenAnimation(ReadOnlyMemory<byte> encodedBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder, out string? error)
    {
        ImageFormat fmt = DetectFormat(encodedBytes.Span);
        if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? softwareCodec))
            return softwareCodec.TryOpenAnimation(encodedBytes, out decoder, out error);

        if (TryDecodeAnimated(encodedBytes.Span, out AnimatedImage? animated, out error))
        {
            decoder = new BufferedAnimatedImageDecoder(animated);
            return true;
        }

        decoder = null;
        return false;
    }

    /// <summary>開啟多頁影像解碼器（如多頁 TIFF；委派已註冊的 <see cref="ISoftwareImageCodec"/>）。</summary>
    public static bool TryOpenMultiPage(ReadOnlyMemory<byte> encodedBytes, [NotNullWhen(true)] out IMultiPageImageDecoder? decoder, out string? error)
    {
        ImageFormat fmt = DetectFormat(encodedBytes.Span);
        if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? softwareCodec))
            return softwareCodec.TryOpenMultiPage(encodedBytes, out decoder, out error);

        decoder = null;
        error = fmt == ImageFormat.Tiff
            ? "TIFF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Tiff and call TiffCodecBootstrap.Register()."
            : $"MULTIPAGE_UNSUPPORTED: Format '{fmt}' does not have a registered multi-page decoder.";
        return false;
    }

    public static bool TryDecode(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error) =>
        TryDecodeFormat(encodedBytes, DetectFormat(encodedBytes), out image, out error);

    private static bool TryDecodeFormat(ReadOnlySpan<byte> encodedBytes, ImageFormat format, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        switch (format)
        {
            case ImageFormat.Png:
                return PngCodec.TryDecode(encodedBytes, out image, out error);

            case ImageFormat.Jpeg:
                return JpegDecoder.TryDecode(encodedBytes, out image, out error);

            case ImageFormat.Bmp:
                if (BmpDecoder.TryDecode(encodedBytes, out image))
                {
                    error = null;
                    return true;
                }
                error = "BMP_DECODE_FAILED: Unsupported or corrupted BMP bitstream.";
                return false;

            case ImageFormat.Gif:
                if (GifDecoder.TryDecode(encodedBytes, out image))
                {
                    error = null;
                    return true;
                }
                error = "GIF_DECODE_FAILED: Unsupported or corrupted GIF bitstream.";
                return false;

            case ImageFormat.WebP:
                if (WebPDecoder.TryDecode(encodedBytes, out image))
                {
                    error = null;
                    return true;
                }
                error = "WEBP_DECODE_FAILED: Unsupported or corrupted WebP bitstream.";
                return false;

            case ImageFormat.Ico:
                return IcoCodec.TryDecode(encodedBytes, out image, out error);

            case ImageFormat.Psd:
                if (TryGetSoftwareCodec(ImageFormat.Psd, out ISoftwareImageCodec? psdCodec))
                    return psdCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "PSD_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Psd and call PsdCodecBootstrap.Register().";
                return false;

            case ImageFormat.Wbmp:
                if (NextGenImageCodec.TryDecodeWbmp(encodedBytes, out image))
                {
                    error = null;
                    return true;
                }
                error = "WBMP_DECODE_FAILED: Invalid WBMP bitstream.";
                return false;

            case ImageFormat.Avif:
                if (TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? avifCodec))
                    return avifCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "AVIF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Av1 and call Av1CodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;

            case ImageFormat.Heif:
                if (TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? heifCodec))
                    return heifCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "HEIF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Hevc and call HevcCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;

            case ImageFormat.Jxl:
                if (TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? jxlCodec))
                    return jxlCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "JXL_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Jxl and call JxlCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;

            case ImageFormat.Dng:
                if (TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? dngCodec))
                    return dngCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "DNG_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Dng and call DngCodecBootstrap.Register(), or enable Morion.Graphics.Hardware.";
                return false;

            case ImageFormat.Tiff:
                if (TryGetSoftwareCodec(ImageFormat.Tiff, out ISoftwareImageCodec? tiffCodec))
                    return tiffCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "TIFF_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Tiff and call TiffCodecBootstrap.Register().";
                return false;

            case ImageFormat.Exr:
                if (TryGetSoftwareCodec(ImageFormat.Exr, out ISoftwareImageCodec? exrCodec))
                    return exrCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "EXR_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Exr and call ExrCodecBootstrap.Register().";
                return false;

            case ImageFormat.Jpeg2000:
                if (TryGetSoftwareCodec(ImageFormat.Jpeg2000, out ISoftwareImageCodec? jp2Codec))
                    return jp2Codec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "JPEG2000_CODEC_NOT_REGISTERED: Install Morion.Graphics.Codecs.Jp2 and call Jp2CodecBootstrap.Register().";
                return false;

            case ImageFormat.Pnm:
                return PnmCodec.TryDecode(encodedBytes, out image, out error);

            case ImageFormat.Hdr:
                return RadianceHdrCodec.TryDecode(encodedBytes, out image, out error);

            default:
                if (TryGetSoftwareCodec(format, out ISoftwareImageCodec? customCodec))
                    return customCodec.TryDecode(encodedBytes, out image, out error);
                image = null;
                error = "IMAGE_DECODE_FAILED: Unrecognized raster image format (supported: PNG, JPEG, BMP, GIF, WebP, ICO, PSD, TIFF, EXR, HDR, PNM, AVIF, HEIF, JXL, DNG, WBMP).";
                return false;
        }
    }

    public static byte[] EncodePng(ReadOnlySpan<byte> rgba, int width, int height) =>
        PngCodec.Encode(rgba, width, height);

    public static void EncodePng(ReadOnlySpan<byte> rgba, int width, int height, IBufferWriter<byte> writer) =>
        PngCodec.Encode(rgba, width, height, writer);

    public static byte[] EncodeJpeg(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90) =>
        JpegEncoder.EncodeBaseline444(rgba, width, height, quality);

    public static RgbaImage ResizeBilinear(RgbaImage source, int targetWidth, int targetHeight) =>
        ImageResizer.ResizeBilinear(source, targetWidth, targetHeight);

    /// <summary>在不解碼像素資料的前提下快速讀取全格式影像標頭資訊。</summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeaderInfo info) =>
        ImageHeaderInspector.TryReadHeader(data, out info);

    /// <summary>在不解碼像素資料的前提下從串流快速讀取全格式影像標頭資訊。</summary>
    public static bool TryReadHeader(Stream stream, out ImageHeaderInfo info) =>
        ImageHeaderInspector.TryReadHeader(stream, out info);
}
