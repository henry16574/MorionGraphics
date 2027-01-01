using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Tiff.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Tiff;

/// <summary>
/// 純託管 <see cref="ISoftwareImageCodec"/> 外掛實作：提供 TIFF 6.0 / BigTIFF 解碼、零配置跨格式直寫、多頁串流讀取與無損編碼。
/// </summary>
public sealed class TiffSoftwareImageCodec : ISoftwareImageCodec
{
    public static TiffSoftwareImageCodec Instance { get; } = new();

    private TiffSoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Tiff;

    private static void ResolveTiffOptions(in CodecOptions options, PixelFormat format, out Core.TiffCompression compression, out Core.TiffPredictor predictor)
    {
        if (options.PngCompressionLevel == System.IO.Compression.CompressionLevel.NoCompression)
        {
            compression = Core.TiffCompression.None;
            predictor = Core.TiffPredictor.None;
            return;
        }
        if (options.PngCompressionLevel == System.IO.Compression.CompressionLevel.Fastest || options.Quality is > 0 and <= 30)
        {
            compression = Core.TiffCompression.PackBits;
            predictor = Core.TiffPredictor.None;
            return;
        }
        compression = Core.TiffCompression.Deflate;
        predictor = !options.PngAdaptiveFilter
            ? Core.TiffPredictor.None
            : (format is PixelFormat.RgbaF32 or PixelFormat.RgbF32 ? Core.TiffPredictor.FloatingPoint : Core.TiffPredictor.Horizontal);
    }


    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!TryDecodePixmap(encodedBytes, PixelFormat.Rgba8888, out Pixmap? pm, out error) || pm is null)
            return false;

        byte[] rgba = pm.ReadOnlySpan[..checked(pm.Width * pm.Height * 4)].ToArray();
        bool hasAlpha = pm.Info.AlphaType != AlphaType.Opaque && RgbaImage.HasAnyNonOpaqueAlpha(rgba, pm.Width, pm.Height);
        image = new RgbaImage(pm.Width, pm.Height, rgba, hasAlpha);
        error = null;
        return true;
    }

    public bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!TiffStripAndTileDecoder.TryDecodeIfd0Into(encodedBytes, destinationRgba, out PixmapInfo info, out error, PixelFormat.Rgba8888, 0))
            return false;

        width = info.Width;
        height = info.Height;
        hasNonOpaqueAlpha = info.AlphaType != AlphaType.Opaque && RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba, width, height);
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
        if (!TiffIfdParser.TryParseAllIfds(encodedBytes, out TiffHeader header, out List<TiffIfd>? ifds, out error))
            return false;

        TiffIfd ifd0 = ifds[0];
        ifd0.DetermineOutputFormat(out PixelFormat nativeFmt, out AlphaType alpha, out _, out bool isFloat);
        PixelFormat effFmt = targetFormat ?? nativeFmt;
        var outInfo = new PixmapInfo(ifd0.Width, ifd0.Height, effFmt, alpha, isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb);
        Pixmap pm = Pixmap.Allocate(outInfo);
        if (!TiffStripAndTileDecoder.TryDecodeIfdInto(encodedBytes, header.BigEndian, ifd0, pm.Span, out _, out error, effFmt, pm.RowBytes))
            return false;

        pixmap = pm;
        error = null;
        return true;
    }

    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error) =>
        TiffStripAndTileDecoder.TryDecodeIfd0Into(encodedBytes, destination, out info, out error, targetFormat, destinationRowBytes);

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        _ = encodedBytes;
        animated = null;
        error = "ANIMATED_DECODE_UNSUPPORTED: TIFF does not represent animated sequences; use TryOpenMultiPage.";
        return false;
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        _ = encodedBytes;
        decoder = null;
        error = "ANIMATED_DECODE_UNSUPPORTED: TIFF does not represent animated sequences; use TryOpenMultiPage.";
        return false;
    }

    public bool TryOpenMultiPage(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IMultiPageImageDecoder? decoder,
        out string? error)
    {
        decoder = null;
        if (!TiffIfdParser.TryParseAllIfds(encodedBytes.Span, out TiffHeader header, out List<TiffIfd>? ifds, out error))
            return false;

        decoder = new TiffMultiPageDecoder(encodedBytes, header.BigEndian, ifds);
        error = null;
        return true;
    }

    public bool TryEncode(
        RgbaImage image,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width,
            image.Height,
            PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        ResolveTiffOptions(in options, PixelFormat.Rgba8888, out var comp, out var pred);
        encoded = TiffEncoder.Encode(image.Pixels, in info, image.Width * 4, comp, pred);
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
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            encoded = null;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        ResolveTiffOptions(in options, PixelFormat.Rgba8888, out var comp, out var pred);
        encoded = TiffEncoder.Encode(rgba, in info, width * 4, comp, pred);
        error = null;
        return true;
    }

    public bool TryEncodeInto(
        RgbaImage image,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width,
            image.Height,
            PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        ResolveTiffOptions(in options, PixelFormat.Rgba8888, out var comp, out var pred);
        return TiffEncoder.TryEncodePixmapInto(image.Pixels, in info, destination, out bytesWritten, out error, image.Width * 4, comp, pred);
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
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            bytesWritten = 0;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        ResolveTiffOptions(in options, PixelFormat.Rgba8888, out var comp, out var pred); return TiffEncoder.TryEncodePixmapInto(rgba, in info, destination, out bytesWritten, out error, width * 4, comp, pred);
    }

    public bool TryEncodePixmap(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ResolveTiffOptions(in options, pixmap.Info.Format, out var comp, out var pred); encoded = TiffEncoder.Encode(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, comp, pred);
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
        ResolveTiffOptions(in options, sourceInfo.Format, out var comp, out var pred); return TiffEncoder.TryEncodePixmapInto(sourcePixels, in sourceInfo, destination, out bytesWritten, out error, sourceRowBytes, comp, pred);
    }
}

/// <summary>多頁 TIFF 文件串流式分頁解碼器（持有原始位元組參考與已解析 IFD 列表，支援逐頁零配置解碼）。</summary>
public sealed class TiffMultiPageDecoder : IMultiPageImageDecoder
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly bool _bigEndian;
    private readonly List<TiffIfd> _ifds;
    private bool _disposed;

    internal TiffMultiPageDecoder(ReadOnlyMemory<byte> data, bool bigEndian, List<TiffIfd> ifds)
    {
        _data = data;
        _bigEndian = bigEndian;
        _ifds = ifds;
    }

    public int PageCount => _disposed ? 0 : _ifds.Count;

    public bool TryGetPageInfo(int pageIndex, out ImageHeaderInfo info)
    {
        if (_disposed || (uint)pageIndex >= (uint)_ifds.Count)
        {
            info = default;
            return false;
        }
        info = _ifds[pageIndex].ToHeaderInfo(_ifds.Count);
        return true;
    }

    public bool TryDecodePagePixmapInto(
        int pageIndex,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0)
    {
        info = default;
        if (_disposed)
        {
            error = "TIFF_DECODER_DISPOSED: Multi-page TIFF decoder has been disposed.";
            return false;
        }
        if ((uint)pageIndex >= (uint)_ifds.Count)
        {
            error = $"TIFF_PAGE_OUT_OF_RANGE: Page index {pageIndex} is outside [0, {_ifds.Count - 1}].";
            return false;
        }

        return TiffStripAndTileDecoder.TryDecodeIfdInto(
            _data.Span,
            _bigEndian,
            _ifds[pageIndex],
            destination,
            out info,
            out error,
            targetFormat,
            destinationRowBytes);
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
