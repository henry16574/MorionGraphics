using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 統一解碼檢視與真・串流讀取器（對標 <c>SKCodec</c>）：
/// 零像素解碼讀取標頭／方向／幀數／色彩空間／位元深度，支援 <see cref="Stream"/> 大檔 I/O、
/// JPEG 原生 DCT 縮放（1/8、1/4、1/2、1/1）、真・局部裁切（Subset）、高位深 <see cref="Pixmap"/> 與真・逐掃描線（Scanline/SkipScanlines）解碼。
/// </summary>
public sealed class ImageCodecReader : IDisposable
{
    private readonly byte[]? _encodedBytes;
    private readonly Stream? _stream;
    private readonly long _streamStartPos;
    private readonly bool _leaveOpen;

    private RgbaImage? _cachedDecoded;
    private Pixmap? _cachedPixmap;
    private int _scanlineRow;
    private PngScanlineDecoder? _pngScan;
    private JpegDecoder.JpegScanlineDecoder? _jpegScan;
    private BmpScanlineDecoder? _bmpScan;
    private bool _disposed;

    private ImageCodecReader(
        byte[]? encodedBytes,
        Stream? stream,
        long streamStartPos,
        bool leaveOpen,
        ImageHeaderInfo header)
    {
        _encodedBytes = encodedBytes;
        _stream = stream;
        _streamStartPos = streamStartPos;
        _leaveOpen = leaveOpen;
        Header = header;
    }

    public ImageHeaderInfo Header { get; }
    public ImageFormat Format => Header.Format;
    public int Width => Header.Width;
    public int Height => Header.Height;
    public EncodedOrigin Origin => Header.Origin;
    public int FrameCount => Header.FrameCount;
    public ColorSpace ColorSpace => Header.ColorSpace;
    public int BitsPerChannel => Header.BitsPerChannel;
    public PixelFormat RecommendedPixelFormat => Header.RecommendedFormat;
    public bool SupportsNativeScaledDecode => Format == ImageFormat.Jpeg;
    public bool SupportsTrueScanlines =>
        Format == ImageFormat.Bmp ||
        (Format == ImageFormat.Png && !Header.IsProgressive) ||
        (Format == ImageFormat.Jpeg && !Header.IsProgressive && Origin == EncodedOrigin.TopLeft);

    public static bool TryCreate(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out ImageCodecReader? reader)
    {
        reader = null;
        if (!ImageHeaderInspector.TryReadHeader(encodedBytes, out ImageHeaderInfo header))
            return false;

        reader = new ImageCodecReader(encodedBytes.ToArray(), null, 0, true, header);
        return true;
    }

    public static bool TryCreate(
        Stream stream, [NotNullWhen(true)] out ImageCodecReader? reader, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        reader = null;
        if (!stream.CanRead) return false;

        if (!stream.CanSeek)
        {
            if (!TryBufferNonSeekable(stream, out byte[]? data)) return false;
            if (!ImageHeaderInspector.TryReadHeader(data, out ImageHeaderInfo bufferedHeader)) return false;
            reader = new ImageCodecReader(data, null, 0, true, bufferedHeader);
            return true;
        }

        long startPos = stream.Position;
        if (!ImageHeaderInspector.TryReadHeader(stream, out ImageHeaderInfo header))
            return false;

        reader = new ImageCodecReader(null, stream, startPos, leaveOpen, header);
        return true;
    }

    /// <summary>回傳最接近且不小於目標比例的原生解碼尺寸（JPEG 回傳 1/8、1/4、1/2 或 1/1 DCT 尺寸）。</summary>
    public PointI GetScaledDimensions(float desiredScale)
    {
        if (Format == ImageFormat.Jpeg)
        {
            int targetW = Math.Max(1, (int)MathF.Ceiling(Width * Math.Clamp(desiredScale, 0.01f, 1f)));
            int targetH = Math.Max(1, (int)MathF.Ceiling(Height * Math.Clamp(desiredScale, 0.01f, 1f)));
            int n = JpegDecoder.SelectScaleNumerator(Width, Height, targetW, targetH);
            return JpegDecoder.GetScaledDimensions(Width, Height, n);
        }
        return new PointI(Width, Height);
    }

    public bool TryGetPixels(
        [NotNullWhen(true)] out RgbaImage? image,
        RectI? subset = null,
        PointI? targetSize = null,
        SamplingOptions? sampling = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        image = null;

        if (Format == ImageFormat.Jpeg)
        {
            byte[]? data = GetContiguousBytes();
            if (data is null) return false;

            int scaleNum = targetSize.HasValue && subset is null
                ? JpegDecoder.SelectScaleNumerator(Width, Height, targetSize.Value.X, targetSize.Value.Y)
                : 8;

            RgbaImage? working;
            if (subset.HasValue)
            {
                if (!JpegDecoder.TryDecodeSubset(data, subset.Value, 8, applyExifOrientation: true, out working, out _))
                    return false;
            }
            else if (scaleNum < 8)
            {
                if (!JpegDecoder.TryDecodeScaled(data, scaleNum, applyExifOrientation: true, out working, out _))
                    return false;
            }
            else
            {
                working = GetOrDecodeCached(data);
                if (working is null) return false;
            }

            if (targetSize.HasValue && targetSize.Value.X > 0 && targetSize.Value.Y > 0 &&
                (targetSize.Value.X != working.Width || targetSize.Value.Y != working.Height))
            {
                working = ImageResizer.Resize(working, targetSize.Value.X, targetSize.Value.Y, sampling ?? SamplingOptions.LinearMipmap);
            }

            image = working;
            return true;
        }

        if (subset.HasValue && Format == ImageFormat.Png && !Header.IsProgressive)
        {
            Stream? s = OpenTempReadStream(out bool ownsTemp);
            if (s is not null)
            {
                try
                {
                    if (PngScanlineDecoder.TryDecodeSubset(s, _encodedBytes is not null ? 0 : _streamStartPos, subset.Value, PixelFormat.Rgba8888, out Pixmap? pm, out _) && pm is not null)
                    {
                        RgbaImage subImg = pm.ToRgbaImage();
                        if (targetSize.HasValue && targetSize.Value.X > 0 && targetSize.Value.Y > 0 &&
                            (targetSize.Value.X != subImg.Width || targetSize.Value.Y != subImg.Height))
                            subImg = ImageResizer.Resize(subImg, targetSize.Value.X, targetSize.Value.Y, sampling ?? SamplingOptions.LinearMipmap);
                        image = subImg;
                        return true;
                    }
                }
                finally
                {
                    if (ownsTemp) s.Dispose();
                }
            }
        }

        if (subset.HasValue && Format == ImageFormat.Bmp)
        {
            Stream? s = OpenTempReadStream(out bool ownsTemp);
            if (s is not null)
            {
                try
                {
                    if (BmpScanlineDecoder.TryDecodeSubset(s, _encodedBytes is not null ? 0 : _streamStartPos, subset.Value, out RgbaImage? subImg) && subImg is not null)
                    {
                        if (targetSize.HasValue && targetSize.Value.X > 0 && targetSize.Value.Y > 0 &&
                            (targetSize.Value.X != subImg.Width || targetSize.Value.Y != subImg.Height))
                            subImg = ImageResizer.Resize(subImg, targetSize.Value.X, targetSize.Value.Y, sampling ?? SamplingOptions.LinearMipmap);
                        image = subImg;
                        return true;
                    }
                }
                finally
                {
                    if (ownsTemp) s.Dispose();
                }
            }
        }

        byte[]? bytes = GetContiguousBytes();
        if (bytes is null) return false;
        RgbaImage? full = GetOrDecodeCached(bytes);
        if (full is null) return false;

        RgbaImage result = full;
        if (subset.HasValue)
        {
            RectI clamped = subset.Value.Intersect(new RectI(0, 0, result.Width, result.Height));
            if (clamped.IsEmpty) return false;
            byte[] sub = new byte[clamped.Width * clamped.Height * 4];
            for (int y = 0; y < clamped.Height; y++)
            {
                int srcOff = (((clamped.Top + y) * result.Width) + clamped.Left) * 4;
                result.RgbaPixels.AsSpan(srcOff, clamped.Width * 4).CopyTo(sub.AsSpan(y * clamped.Width * 4));
            }
            result = new RgbaImage(clamped.Width, clamped.Height, sub, RgbaImage.HasAnyNonOpaqueAlpha(sub, clamped.Width, clamped.Height));
        }

        if (targetSize.HasValue && targetSize.Value.X > 0 && targetSize.Value.Y > 0 &&
            (targetSize.Value.X != result.Width || targetSize.Value.Y != result.Height))
        {
            result = ImageResizer.Resize(result, targetSize.Value.X, targetSize.Value.Y, sampling ?? SamplingOptions.LinearMipmap);
        }

        image = result;
        return true;
    }

    /// <summary>解碼為高位深／指定格式 <see cref="Pixmap"/>（保留 PNG 16-bit、DNG、AVIF/HEIF/JXL 原始位深）。</summary>
    public bool TryDecodePixmap(
        [NotNullWhen(true)] out Pixmap? pixmap,
        PixelFormat? targetFormat = null,
        RectI? subset = null,
        PointI? targetSize = null,
        SamplingOptions? sampling = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        pixmap = null;

        if (subset.HasValue && Format == ImageFormat.Png && !Header.IsProgressive)
        {
            Stream? s = OpenTempReadStream(out bool ownsTemp);
            if (s is not null)
            {
                try
                {
                    if (PngScanlineDecoder.TryDecodeSubset(s, _encodedBytes is not null ? 0 : _streamStartPos, subset.Value, targetFormat, out Pixmap? subPm, out _) && subPm is not null)
                    {
                        if (targetSize.HasValue && targetSize.Value.X > 0 && targetSize.Value.Y > 0 &&
                            (targetSize.Value.X != subPm.Width || targetSize.Value.Y != subPm.Height))
                        {
                            RgbaImage resized = ImageResizer.Resize(subPm.ToRgbaImage(), targetSize.Value.X, targetSize.Value.Y, sampling ?? SamplingOptions.LinearMipmap);
                            Pixmap resPm = Pixmap.FromRgbaImage(resized, subPm.Info.ColorSpace);
                            subPm = targetFormat.HasValue && targetFormat.Value != resPm.Info.Format
                                ? resPm.ConvertTo(resPm.Info with { Format = targetFormat.Value })
                                : resPm;
                        }
                        pixmap = subPm;
                        return true;
                    }
                }
                finally
                {
                    if (ownsTemp) s.Dispose();
                }
            }
        }

        if (subset is null && targetSize is null)
        {
            byte[]? bytes = GetContiguousBytes();
            if (bytes is null) return false;
            if (_cachedPixmap is null || (targetFormat.HasValue && _cachedPixmap.Info.Format != targetFormat.Value))
            {
                if (!ImageCodec.TryDecodePixmap(bytes, out Pixmap? decoded, out _, targetFormat))
                    return false;
                if (targetFormat is null) _cachedPixmap = decoded;
                pixmap = decoded;
                return true;
            }
            pixmap = _cachedPixmap;
            return true;
        }

        if (!TryGetPixels(out RgbaImage? img, subset, targetSize, sampling))
            return false;
        Pixmap pm = Pixmap.FromRgbaImage(img, ColorSpace);
        pixmap = targetFormat.HasValue && targetFormat.Value != pm.Info.Format
            ? pm.ConvertTo(pm.Info with { Format = targetFormat.Value })
            : pm;
        return true;
    }

    public bool StartScanlines()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DisposeScanlineDecoders();
        _scanlineRow = 0;

        if (Format == ImageFormat.Png && !Header.IsProgressive)
        {
            Stream? s = _stream ?? (_encodedBytes is not null ? new MemoryStream(_encodedBytes, writable: false) : null);
            if (s is not null && PngScanlineDecoder.TryOpen(s, _stream is not null ? _streamStartPos : 0, out _pngScan, out _))
                return true;
            if (_stream is null) s?.Dispose();
        }
        else if (Format == ImageFormat.Bmp)
        {
            Stream? s = _stream ?? (_encodedBytes is not null ? new MemoryStream(_encodedBytes, writable: false) : null);
            if (s is not null && BmpScanlineDecoder.TryOpen(s, _stream is not null ? _streamStartPos : 0, out _bmpScan))
                return true;
            if (_stream is null) s?.Dispose();
        }
        else if (Format == ImageFormat.Jpeg && !Header.IsProgressive && Origin == EncodedOrigin.TopLeft)
        {
            byte[]? bytes = GetContiguousBytes();
            if (bytes is not null && JpegDecoder.JpegScanlineDecoder.TryOpen(bytes, 8, out _jpegScan, out _))
                return true;
        }

        byte[]? fallback = GetContiguousBytes();
        return fallback is not null && GetOrDecodeCached(fallback) is not null;
    }

    public int ReadScanlines(Span<byte> destinationRgba, int count, int dstRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0) return 0;

        if (_pngScan is not null)
        {
            int n = _pngScan.ReadScanlinesRgba8(destinationRgba, count, dstRowBytes);
            _scanlineRow += n;
            return n;
        }
        if (_jpegScan is not null)
        {
            int n = _jpegScan.ReadScanlines(destinationRgba, count, dstRowBytes);
            _scanlineRow += n;
            return n;
        }
        if (_bmpScan is not null)
        {
            int n = _bmpScan.ReadScanlinesRgba8(destinationRgba, count, dstRowBytes);
            _scanlineRow += n;
            return n;
        }

        if (_cachedDecoded is null && !StartScanlines()) return 0;
        if (_pngScan is not null || _jpegScan is not null || _bmpScan is not null)
            return ReadScanlines(destinationRgba, count, dstRowBytes);

        int avail = Math.Max(0, _cachedDecoded!.Height - _scanlineRow);
        int toRead = Math.Min(count, avail);
        int rowBytes = _cachedDecoded.Width * 4;
        int stride = dstRowBytes <= 0 ? rowBytes : dstRowBytes;
        if (destinationRgba.Length < ((toRead - 1) * stride) + rowBytes && toRead > 0) return 0;

        for (int i = 0; i < toRead; i++)
        {
            _cachedDecoded.RgbaPixels.AsSpan((_scanlineRow + i) * rowBytes, rowBytes)
                .CopyTo(destinationRgba.Slice(i * stride, rowBytes));
        }
        _scanlineRow += toRead;
        return toRead;
    }

    public int SkipScanlines(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0) return 0;

        if (_pngScan is not null)
        {
            int n = _pngScan.SkipScanlines(count);
            _scanlineRow += n;
            return n;
        }
        if (_jpegScan is not null)
        {
            int n = _jpegScan.SkipScanlines(count);
            _scanlineRow += n;
            return n;
        }
        if (_bmpScan is not null)
        {
            int n = _bmpScan.SkipScanlines(count);
            _scanlineRow += n;
            return n;
        }

        int skipped = Math.Clamp(count, 0, Math.Max(0, Height - _scanlineRow));
        _scanlineRow += skipped;
        return skipped;
    }

    public bool TryGetAnimated([NotNullWhen(true)] out AnimatedImage? animated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        animated = null;
        byte[]? bytes = GetContiguousBytes();
        return bytes is not null && ImageCodec.TryDecodeAnimated(bytes, out animated, out _);
    }

    private RgbaImage? GetOrDecodeCached(byte[] bytes)
    {
        if (_cachedDecoded is null && !ImageCodec.TryDecode(bytes, out _cachedDecoded, out _))
            return null;
        return _cachedDecoded;
    }

    private byte[]? GetContiguousBytes()
    {
        if (_encodedBytes is not null) return _encodedBytes;
        if (_stream is null || !_stream.CanSeek) return null;

        long rem = _stream.Length - _streamStartPos;
        if (rem <= 0 || rem > Array.MaxLength) return null;
        _stream.Position = _streamStartPos;
        byte[] buf = new byte[(int)rem];
        int off = 0;
        while (off < buf.Length)
        {
            int n = _stream.Read(buf, off, buf.Length - off);
            if (n <= 0) break;
            off += n;
        }
        if (off != buf.Length) Array.Resize(ref buf, off);
        return buf;
    }

    private Stream? OpenTempReadStream(out bool ownsTemp)
    {
        if (_stream is not null && _stream.CanSeek)
        {
            ownsTemp = false;
            return _stream;
        }
        if (_encodedBytes is not null)
        {
            ownsTemp = true;
            return new MemoryStream(_encodedBytes, writable: false);
        }
        ownsTemp = false;
        return null;
    }

    private static bool TryBufferNonSeekable(Stream s, [NotNullWhen(true)] out byte[]? data)
    {
        data = null;
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        long total = 0;
        while (true)
        {
            int n = s.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            total += n;
            if (total > Array.MaxLength) return false;
            ms.Write(buf, 0, n);
        }
        data = ms.ToArray();
        return total > 0;
    }

    private void DisposeScanlineDecoders()
    {
        _pngScan?.Dispose(); _pngScan = null;
        _jpegScan?.Dispose(); _jpegScan = null;
        _bmpScan?.Dispose(); _bmpScan = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeScanlineDecoders();
        _cachedDecoded = null;
        _cachedPixmap = null;
        if (_stream is not null && !_leaveOpen) _stream.Dispose();
    }
}
