using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    /// <summary>將影像直接解碼寫入呼叫端任意 <see cref="PixelFormat"/> 與自訂列跨距之 <paramref name="destination"/>（零輸出陣列配置）。</summary>
    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, out PixmapInfo info,
        [NotNullWhen(false)] out string? error, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        info = default;
        ImageFormat fmt = DetectFormat(encodedBytes);
        if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? swCodec))
            return swCodec.TryDecodePixmapInto(encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error);
        PixelFormat effTarget = targetFormat ?? PixelFormat.Rgba8888;
        if (effTarget is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x &&
            fmt is ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.WebP or ImageFormat.Bmp or ImageFormat.Gif or ImageFormat.Ico &&
            TryReadHeader(encodedBytes, out ImageHeaderInfo hdr8) && hdr8.Width > 0 && hdr8.Height > 0 &&
            (fmt != ImageFormat.Jpeg || hdr8.Origin == EncodedOrigin.TopLeft) &&
            (fmt != ImageFormat.Png || (encodedBytes.Length >= 25 && encodedBytes[24] <= 8) || targetFormat is not null) &&
            (destinationRowBytes <= 0 || destinationRowBytes == checked(hdr8.Width * 4)))
        {
            if (!TryDecodeInto(encodedBytes, destination, out int dw, out int dh, out bool nonOp, out error)) return false;
            bool forceOp = effTarget == PixelFormat.Rgb888x;
            int totalPx = checked(dw * dh);
            if (effTarget == PixelFormat.Bgra8888) PixelConverter.SwapRgbaBgraInPlace(destination[..checked(totalPx * 4)], dw, dh, 0, forceOp);
            else if (forceOp && nonOp) PixelConverter.ForceOpaquePixels32(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(destination), ref System.Runtime.InteropServices.MemoryMarshal.GetReference(destination), totalPx);
            ColorSpace outCs = hdr8.ColorSpace ?? ColorSpace.Srgb;
            info = new PixmapInfo(dw, dh, effTarget, (!forceOp && nonOp) ? AlphaType.Unpremultiplied : AlphaType.Opaque, outCs);
            return true;
        }
        if (fmt == ImageFormat.Png)
        {
            if (!PngCodec.TryDecodePixmap(encodedBytes, out Pixmap? pm, out error, targetFormat) || pm is null)
            { error ??= "PNG_DECODE_FAILED"; return false; }
            return SoftwareCodecSpanFallback.CopyPixmapToSpan(pm, destination, destinationRowBytes, out info, out error);
        }
        if (fmt == ImageFormat.Pnm)
            return PnmCodec.TryDecodePixmapInto(encodedBytes, destination, out info, out error, targetFormat, destinationRowBytes);
        if (fmt == ImageFormat.Hdr)
            return RadianceHdrCodec.TryDecodePixmapInto(encodedBytes, destination, out info, out error, targetFormat, destinationRowBytes);
        if (fmt is ImageFormat.Avif or ImageFormat.Heif or ImageFormat.Jxl or ImageFormat.Dng or ImageFormat.Psd or ImageFormat.Tiff or ImageFormat.Exr or ImageFormat.Jpeg2000)
        {
            error = $"{fmt.ToString().ToUpperInvariant()}_CODEC_NOT_REGISTERED: Register Morion.Graphics.Codecs.*.";
            return false;
        }
        if (!TryDecodeFormat(encodedBytes, fmt, out RgbaImage? img, out error) || img is null)
        { error ??= "IMAGE_DECODE_FAILED: Unrecognized raster image format."; return false; }
        var srcInfo = new PixmapInfo(img.Width, img.Height, PixelFormat.Rgba8888, img.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        var dstInfo = srcInfo with { Format = targetFormat ?? PixelFormat.Rgba8888 };
        return SoftwareCodecSpanFallback.ConvertToSpanChecked(img.Pixels, in srcInfo, 0, destination, in dstInfo, destinationRowBytes, out info, out error);
    }
    /// <summary>將影像直接解碼寫入既有 <see cref="Pixmap"/>（保留其目標 <see cref="PixelFormat"/> 與 <see cref="Pixmap.RowBytes"/>）。</summary>
    public static bool TryDecodePixmapInto(ReadOnlySpan<byte> encodedBytes, Pixmap destination, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!TryDecodePixmapInto(encodedBytes, destination.Span, out PixmapInfo info, out error, destination.Info.Format, destination.RowBytes))
            return false;
        if (info.Width != destination.Width || info.Height != destination.Height)
        {
            error = $"DECODE_DIMENSIONS_MISMATCH: Decoded {info.Width}x{info.Height}, destination is {destination.Width}x{destination.Height}.";
            return false;
        }
        return true;
    }

    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, in CodecOptions options, Span<byte> destination, out PixmapInfo info,
        out CodecExecutionInfo executionInfo, [NotNullWhen(false)] out string? error, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        long t0 = Stopwatch.GetTimestamp();
        ImageFormat fmt = DetectFormat(encodedBytes);
        if (options.Mode == HardwareCodecMode.HardwareOnly ||
            options.Subset is not null ||
            options.TargetSize is not null ||
            !options.ApplyExifOrientation)
        {
            info = default;
            if (!TryDecodePixmap(encodedBytes, in options, out Pixmap? pm, out executionInfo, out error, targetFormat) || pm is null)
            {
                error ??= "IMAGE_DECODE_FAILED";
                return false;
            }
            return SoftwareCodecSpanFallback.CopyPixmapToSpan(pm, destination, destinationRowBytes, out info, out error);
        }
        bool ok = TryDecodePixmapInto(encodedBytes, destination, out info, out error, targetFormat, destinationRowBytes);
        executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", fmt, ElapsedUs(t0));
        return ok;
    }
    /// <summary>將任意 <see cref="PixelFormat"/> 與自訂列跨距之像素直接編碼寫入呼叫端 <paramref name="destination"/>（零配置中繼轉換）。</summary>
    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, ImageFormat format, Span<byte> destination,
        in CodecOptions options, out int bytesWritten, out CodecExecutionInfo executionInfo, int sourceRowBytes = 0)
    {
        long t0 = Stopwatch.GetTimestamp();
        bytesWritten = 0;
        if (!SoftwareCodecSpanFallback.TryValidateSource(sourcePixels, in sourceInfo, sourceRowBytes, out _, out _))
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return false;
        }
        if (options.Mode != HardwareCodecMode.PreferHardware && options.Mode != HardwareCodecMode.HardwareOnly &&
            TryGetSoftwareCodec(format, out ISoftwareImageCodec? swCodec))
        {
            bool okSw = swCodec.TryEncodePixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, in options, destination, out bytesWritten, out _);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okSw;
        }
        if (options.Mode != HardwareCodecMode.PreferHardware && options.Mode != HardwareCodecMode.HardwareOnly &&
            format == ImageFormat.Pnm)
        {
            bool okPnm = PnmCodec.TryEncodePixmapInto(sourcePixels, in sourceInfo, destination, out bytesWritten, out _, sourceRowBytes);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okPnm;
        }
        if (options.Mode != HardwareCodecMode.PreferHardware && options.Mode != HardwareCodecMode.HardwareOnly &&
            format == ImageFormat.Hdr)
        {
            bool okHdr = RadianceHdrCodec.TryEncodePixmapInto(sourcePixels, in sourceInfo, destination, out bytesWritten, out _, sourceRowBytes);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okHdr;
        }
        if (options.Mode != HardwareCodecMode.PreferHardware && options.Mode != HardwareCodecMode.HardwareOnly &&
            format == ImageFormat.WebP)
        {
            bool okWebp = SoftwareCodecSpanFallback.TryEncodeWebpPixmapInto(sourcePixels, in sourceInfo, sourceRowBytes, in options, destination, out bytesWritten);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return okWebp;
        }
        Pixmap pm = SoftwareCodecSpanFallback.MaterializeTempPixmap(sourcePixels, in sourceInfo, sourceRowBytes);
        try
        {
            byte[] enc = Encode(pm, format, in options, out executionInfo);
            if (destination.Length < enc.Length) return false;
            enc.CopyTo(destination);
            bytesWritten = enc.Length;
            return true;
        }
        catch (Exception) when (options.Mode == HardwareCodecMode.HardwareOnly)
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Hardware", format, ElapsedUs(t0));
            return false;
        }
        catch (NotSupportedException)
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return false;
        }
    }

    public static bool TryEncodePixmapInto(Pixmap pixmap, ImageFormat format, Span<byte> destination, in CodecOptions options, out int bytesWritten, out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return TryEncodePixmapInto(pixmap.Span, pixmap.Info, format, destination, in options, out bytesWritten, out executionInfo, pixmap.RowBytes);
    }
}

internal static class SoftwareCodecSpanFallback
{
    public static bool CopyPixmapToSpan(Pixmap pm, Span<byte> dst, int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
        => ConvertToSpanChecked(pm.Span, pm.Info, pm.RowBytes, dst, pm.Info, dstRowBytes, out info, out error);

    public static bool ConvertToSpanChecked(
        ReadOnlySpan<byte> src, in PixmapInfo srcInfo, int srcRowBytes, Span<byte> dst, in PixmapInfo dstInfo,
        int dstRowBytes, out PixmapInfo outInfo, [NotNullWhen(false)] out string? error)
    {
        outInfo = dstInfo;
        int minRow = checked(dstInfo.Width * dstInfo.BytesPerPixel);
        int dStride = dstRowBytes <= 0 ? minRow : dstRowBytes;
        if (dStride < minRow) { error = $"INVALID_ROW_STRIDE: Row stride {dStride} < {minRow}."; return false; }
        long need = ((long)(dstInfo.Height - 1) * dStride) + minRow;
        if (dst.Length < need) { error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {dst.Length}."; return false; }
        PixelConverter.Convert(src, in srcInfo, dst, in dstInfo, srcRowBytes, dStride);
        error = null;
        return true;
    }
    public static bool TryDecodePixmapIntoDefault(
        ISoftwareImageCodec codec, ReadOnlySpan<byte> enc, Span<byte> dst, PixelFormat? targetFormat,
        int dstRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
    {
        info = default;
        if (!codec.TryDecodePixmap(enc, targetFormat, out Pixmap? pm, out error) || pm is null)
        { error ??= "IMAGE_DECODE_FAILED"; return false; }
        return CopyPixmapToSpan(pm, dst, dstRowBytes, out info, out error);
    }

    public static bool TryEncodePixmapIntoDefault(
        ISoftwareImageCodec codec, ReadOnlySpan<byte> src, in PixmapInfo srcInfo, int srcRowBytes,
        in CodecOptions options, Span<byte> dst, out int bytesWritten, [NotNullWhen(false)] out string? error)
    {
        if (!TryValidateSource(src, in srcInfo, srcRowBytes, out int sStride, out error)) { bytesWritten = 0; return false; }
        if (srcInfo.Format == PixelFormat.Rgba8888 &&
            srcInfo.AlphaType == AlphaType.Unpremultiplied &&
            ReferenceEquals(srcInfo.EffectiveColorSpace, ColorSpace.Srgb) &&
            sStride == srcInfo.Width * 4)
            return codec.TryEncodeRgbaInto(src[..(sStride * srcInfo.Height)], srcInfo.Width, srcInfo.Height, in options, dst, out bytesWritten, out error);
        int rgbaLen = checked(srcInfo.Width * srcInfo.Height * 4);
        byte[] rented = ArrayPool<byte>.Shared.Rent(rgbaLen);
        try
        {
            var rgbaInfo = new PixmapInfo(srcInfo.Width, srcInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(src, in srcInfo, rented.AsSpan(0, rgbaLen), in rgbaInfo, sStride, srcInfo.Width * 4);
            return codec.TryEncodeRgbaInto(rented.AsSpan(0, rgbaLen), srcInfo.Width, srcInfo.Height, in options, dst, out bytesWritten, out error);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }
    public static bool TryEncodeDngPixmapIntoDefault(
        IDngSoftwareImageCodec dng, ReadOnlySpan<byte> src, in PixmapInfo srcInfo, int srcRowBytes, Span<byte> dst, out int bytesWritten,
        bool bayerCfa, bool useDeflate, bool bigEndian, int orientation)
    {
        if (!TryValidateSource(src, in srcInfo, srcRowBytes, out int sStride, out _)) { bytesWritten = 0; return false; }
        if (srcInfo.Format == PixelFormat.Rgba8888 &&
            srcInfo.AlphaType == AlphaType.Unpremultiplied &&
            ReferenceEquals(srcInfo.EffectiveColorSpace, ColorSpace.Srgb) &&
            sStride == srcInfo.Width * 4)
            return dng.TryEncodeDngInto(src[..(sStride * srcInfo.Height)], srcInfo.Width, srcInfo.Height, dst, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
        int rgbaLen = checked(srcInfo.Width * srcInfo.Height * 4);
        byte[] rented = ArrayPool<byte>.Shared.Rent(rgbaLen);
        try
        {
            var rgbaInfo = new PixmapInfo(srcInfo.Width, srcInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(src, in srcInfo, rented.AsSpan(0, rgbaLen), in rgbaInfo, sStride, srcInfo.Width * 4);
            return dng.TryEncodeDngInto(rented.AsSpan(0, rgbaLen), srcInfo.Width, srcInfo.Height, dst, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }
    public static bool TryEncodeWebpPixmapInto(
        ReadOnlySpan<byte> src, in PixmapInfo srcInfo, int srcRowBytes, in CodecOptions options, Span<byte> dst, out int bytesWritten)
    {
        if (!TryValidateSource(src, in srcInfo, srcRowBytes, out int sStride, out _)) { bytesWritten = 0; return false; }
        int rgbaLen = checked(srcInfo.Width * srcInfo.Height * 4);
        byte[] rented = ArrayPool<byte>.Shared.Rent(rgbaLen);
        try
        {
            var rgbaInfo = new PixmapInfo(srcInfo.Width, srcInfo.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(src, in srcInfo, rented.AsSpan(0, rgbaLen), in rgbaInfo, sStride, srcInfo.Width * 4);
            return options.Quality < 100
                ? WebPEncoder.TryEncodeLossyInto(rented.AsSpan(0, rgbaLen), srcInfo.Width, srcInfo.Height, dst, out bytesWritten, options.Quality)
                : WebPEncoder.TryEncodeLosslessInto(rented.AsSpan(0, rgbaLen), srcInfo.Width, srcInfo.Height, dst, out bytesWritten);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }
    public static Pixmap MaterializeTempPixmap(ReadOnlySpan<byte> src, in PixmapInfo info, int srcRowBytes)
    {
        if (!TryValidateSource(src, in info, srcRowBytes, out int sStride, out string? err))
            throw new ArgumentException(err);
        var pm = Pixmap.Allocate(info);
        int rowLen = checked(info.Width * info.BytesPerPixel);
        for (int y = 0; y < info.Height; y++)
            src.Slice(checked(y * sStride), rowLen).CopyTo(pm.Span.Slice(checked(y * pm.RowBytes), rowLen));
        return pm;
    }
    public static bool TryValidateSource(ReadOnlySpan<byte> src, in PixmapInfo info, int srcRowBytes, out int sStride, [NotNullWhen(false)] out string? error)
    {
        sStride = 0;
        if (info.Width <= 0 || info.Height <= 0) { error = "INVALID_DIMENSIONS"; return false; }
        int minRow = checked(info.Width * info.BytesPerPixel);
        sStride = srcRowBytes <= 0 ? minRow : srcRowBytes;
        if (sStride < minRow) { error = $"INVALID_ROW_STRIDE: {sStride} < {minRow}."; return false; }
        long need = ((long)(info.Height - 1) * sStride) + minRow;
        if (src.Length < need) { error = $"SOURCE_BUFFER_TOO_SMALL: Required {need} bytes, got {src.Length}."; return false; }
        error = null;
        return true;
    }

    public static bool TryReadNextFramePixmapIntoDefault(IAnimatedImageDecoder dec, Span<byte> dst, out PixmapInfo info, out int delayMs, PixelFormat? targetFmt, int dstRowBytes)
    {
        info = default; delayMs = 0;
        var pre = new PixmapInfo(dec.Width, dec.Height, targetFmt ?? PixelFormat.Rgba8888);
        if (dec.Width > 0 && dec.Height > 0 && !PixelConverter.TryValidateSpan(in pre, dstRowBytes, dst.Length, true, out _, out _)) return false;
        if (!dec.TryReadNextFrame(out ImageFrame f)) return false;
        delayMs = f.DelayMs;
        var sInfo = new PixmapInfo(f.Image.Width, f.Image.Height, PixelFormat.Rgba8888, f.Image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        var dInfo = sInfo with { Format = targetFmt ?? PixelFormat.Rgba8888 };
        return ConvertToSpanChecked(f.Image.Pixels, in sInfo, 0, dst, in dInfo, dstRowBytes, out info, out _);
    }
    public static bool TryDecodeVideoFramePixmapIntoDefault(IVideoTrackDecoder dec, ReadOnlySpan<byte> pkt, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes, out PixmapInfo info)
    {
        info = default;
        if (!dec.TryDecodeFramePixmap(pkt, targetFmt, out Pixmap? pm) || pm is null) return false;
        return CopyPixmapToSpan(pm, dst, dstRowBytes, out info, out _);
    }
}
