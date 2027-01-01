using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    /// <summary>
    /// 將編碼影像解碼為高位深／指定格式 <see cref="Pixmap"/>（保留 PNG 16-bit、DNG、AVIF/HEIF/JXL 10/12/16-bit 原始精度）。
    /// </summary>
    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error,
        PixelFormat? targetFormat = null)
    {
        pixmap = null;
        ImageFormat fmt = DetectFormat(encodedBytes);
        switch (fmt)
        {
            case ImageFormat.Png:
                return PngCodec.TryDecodePixmap(encodedBytes, out pixmap, out error, targetFormat);

            case ImageFormat.Pnm:
                return PnmCodec.TryDecodePixmap(encodedBytes, out pixmap, out error, targetFormat);

            case ImageFormat.Hdr:
                return RadianceHdrCodec.TryDecodePixmap(encodedBytes, out pixmap, out error, targetFormat);

            case ImageFormat.Avif:
            case ImageFormat.Heif:
            case ImageFormat.Jxl:
            case ImageFormat.Dng:
            case ImageFormat.Psd:
            case ImageFormat.Tiff:
            case ImageFormat.Exr:
            case ImageFormat.Jpeg2000:
                if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? nextGenCodec))
                    return nextGenCodec.TryDecodePixmap(encodedBytes, targetFormat, out pixmap, out error);
                error = $"{fmt.ToString().ToUpperInvariant()}_CODEC_NOT_REGISTERED: Register the corresponding Morion.Graphics.Codecs.* package or enable Morion.Graphics.Hardware.";
                return false;

            default:
                if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? customCodec))
                    return customCodec.TryDecodePixmap(encodedBytes, targetFormat, out pixmap, out error);
                if (!TryDecodeFormat(encodedBytes, fmt, out RgbaImage? img, out error))
                    return false;
                Pixmap basePm = Pixmap.FromRgbaImage(img);
                pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
                    ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
                    : basePm;
                return true;
        }
    }

    /// <summary>
    /// 依 <see cref="CodecOptions"/> 解碼為高位深／指定格式 <see cref="Pixmap"/>（支援軟體／硬體模式切換）。
    /// </summary>
    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out CodecExecutionInfo executionInfo,
        out string? error,
        PixelFormat? targetFormat = null)
    {
        long t0 = Stopwatch.GetTimestamp();
        ImageFormat fmt = DetectFormat(encodedBytes);

        // SoftwareOnly 或需要原生高位深精度（PNG/DNG/AVIF/HEIF/JXL）優先使用純託管高位深路徑
        if (options.Mode == HardwareCodecMode.SoftwareOnly ||
            (options.Mode != HardwareCodecMode.HardwareOnly &&
             fmt is ImageFormat.Png or ImageFormat.Psd or ImageFormat.Dng or ImageFormat.Tiff or ImageFormat.Exr or ImageFormat.Jpeg2000 or ImageFormat.Hdr or ImageFormat.Pnm or ImageFormat.Avif or ImageFormat.Heif or ImageFormat.Jxl &&
             options.Subset is null && options.TargetSize is null))
        {
            if (TryDecodePixmap(encodedBytes, out pixmap, out error, targetFormat))
            {
                executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
                return true;
            }
            if (options.Mode == HardwareCodecMode.SoftwareOnly)
            {
                executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
                return false;
            }
        }

        if (!TryDecode(encodedBytes, in options, out RgbaImage? img, out executionInfo, out error))
        {
            pixmap = null;
            return false;
        }

        Pixmap basePm = Pixmap.FromRgbaImage(img);
        pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
            ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
            : basePm;
        return true;
    }

    /// <summary>
    /// 將高位深或指定格式 <see cref="Pixmap"/> 編碼為目標影像格式位元組（PNG 可完整保留 16-bit 精度）。
    /// </summary>
    public static byte[] Encode(
        Pixmap pixmap,
        ImageFormat format,
        in CodecOptions options,
        out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        long t0 = Stopwatch.GetTimestamp();

        if (format == ImageFormat.Png && options.Mode != HardwareCodecMode.HardwareOnly)
        {
            var pngOpts = new PngEncodeOptions(
                options.PngColorMode,
                options.PngCompressionLevel,
                options.PngAdaptiveFilter,
                pixmap.Info.ColorSpace,
                MaxDegreeOfParallelism: options.PngMaxDegreeOfParallelism);
            byte[] pngBytes = PngCodec.Encode(pixmap, in pngOpts);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return pngBytes;
        }

        if (format == ImageFormat.Pnm && options.Mode != HardwareCodecMode.HardwareOnly)
        {
            byte[] pnmBytes = PnmCodec.Encode(pixmap);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return pnmBytes;
        }

        if (format == ImageFormat.Hdr && options.Mode != HardwareCodecMode.HardwareOnly)
        {
            byte[] hdrBytes = RadianceHdrCodec.Encode(pixmap);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return hdrBytes;
        }

        if (options.Mode != HardwareCodecMode.HardwareOnly &&
            TryGetSoftwareCodec(format, out ISoftwareImageCodec? swCodec) &&
            swCodec.TryEncodePixmap(pixmap, in options, out byte[]? swEncoded, out string? swErr))
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return swEncoded;
        }

        return Encode(pixmap.ToRgbaImage(), format, in options, out executionInfo);
    }
}
