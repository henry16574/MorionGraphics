using System.Buffers;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 純託管 AV1（<c>av01</c>）逐影格視訊編碼器，封裝 <see cref="Av1IntraEncoder"/> 輸出合規 <c>av1C</c> 與 OBU 位元串。
/// 支援 <see cref="PixelFormat.Rgba8888"/>、<see cref="PixelFormat.Bgra8888"/>、<see cref="PixelFormat.Bgr888"/>、
/// <see cref="PixelFormat.Rgb888"/> 與 <see cref="PixelFormat.Gray8"/> 輸入並重用內部暫存緩衝。
/// </summary>
public sealed class Av1VideoFrameEncoder : IVideoFrameEncoder
{
    private const int MaxDimension = 65536;

    private VideoEncodeConfig _config;
    private int _quality = 80;
    private byte[] _codecConfig = [];
    private byte[]? _rgbaScratch;
    private bool _configured;
    private bool _disposed;

    /// <summary>固定回傳 <c>av01</c>。</summary>
    public string CodecFourCc => "av01";

    /// <summary>純託管軟體實作，固定回傳 <see langword="false"/>。</summary>
    public bool IsHardwareAccelerated => false;

    /// <summary>編碼首幀後產出之 <c>av1C</c> 設定記錄；尚未編碼前為空。</summary>
    public ReadOnlyMemory<byte> CodecConfiguration => _codecConfig;

    /// <summary>套用並驗證 AV1 編碼組態。</summary>
    public bool TryConfigure(in VideoEncodeConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal))
            return false;

        if (config.Width <= 0 || config.Height <= 0 || config.Width > MaxDimension || config.Height > MaxDimension)
            return false;

        if ((long)config.Width * config.Height * 4L > int.MaxValue)
            return false;

        if (config.FpsNumerator <= 0 || config.FpsDenominator <= 0)
            return false;

        if (!TryGetBytesPerPixel(config.InputFormat, out _))
            return false;

        int newRgbaLen = config.Width * config.Height * 4;
        byte[]? existingScratch = _rgbaScratch;
        if (existingScratch is not null && existingScratch.Length > 256 * 1024 && existingScratch.Length > (long)newRgbaLen * 4L)
        {
            _rgbaScratch = null;
            ArrayPool<byte>.Shared.Return(existingScratch);
        }

        _config = config;
        _quality = Math.Clamp(config.Quality, 1, 100);
        _codecConfig = [];
        _configured = true;
        return true;
    }

    /// <summary>將單一輸入影格編碼為標準 AV1 OBU 位元串（All-Intra Keyframe）。</summary>
    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        encoded = default;

        if (!_configured)
            return false;

        if (!TryGetBytesPerPixel(format, out int bpp))
            return false;

        if (rowBytes < 0)
            return false;

        int width = _config.Width;
        int height = _config.Height;
        int minRowBytes = width * bpp;
        int stride = rowBytes == 0 ? minRowBytes : rowBytes;
        if (stride < minRowBytes)
            return false;

        long requiredBytes = ((long)(height - 1) * stride) + minRowBytes;
        if (pixels.Length < requiredBytes)
            return false;

        _ = forceKeyFrame;
        ReadOnlySpan<byte> rgba = PrepareRgbaInput(pixels, width, height, stride, minRowBytes, format);

        byte[] obuStream = Av1IntraEncoder.EncodeRgbaToObuStream(
            rgba,
            width,
            height,
            _quality,
            out byte[] av1C,
            out _,
            stillPicture: false);

        if (_codecConfig.Length == 0 || !_codecConfig.AsSpan().SequenceEqual(av1C))
            _codecConfig = av1C;

        encoded = new EncodedVideoFrame(obuStream, pts, pts, IsKeyFrame: true, CodecConfiguration: _codecConfig);
        return true;
    }

    /// <summary>All-Intra 編碼器無延遲佇列，固定回傳 <see langword="false"/>。</summary>
    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        encoded = default;
        return false;
    }

    /// <summary>歸還內部暫存緩衝並標記實例已處置（可重複呼叫）。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _configured = false;
        _codecConfig = [];

        byte[]? scratch = _rgbaScratch;
        _rgbaScratch = null;
        if (scratch is not null)
            ArrayPool<byte>.Shared.Return(scratch);
    }

    private ReadOnlySpan<byte> PrepareRgbaInput(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int stride,
        int minRowBytes,
        PixelFormat format)
    {
        int rgbaLen = width * height * 4;
        if (format == PixelFormat.Rgba8888 && stride == minRowBytes)
            return pixels[..rgbaLen];

        byte[]? scratch = _rgbaScratch;
        if (scratch is null || scratch.Length < rgbaLen)
        {
            if (scratch is not null)
                ArrayPool<byte>.Shared.Return(scratch);
            scratch = ArrayPool<byte>.Shared.Rent(rgbaLen);
            _rgbaScratch = scratch;
        }

        Span<byte> dst = scratch.AsSpan(0, rgbaLen);
        var srcInfo = new PixmapInfo(width, height, format, AlphaType.Unpremultiplied);
        var dstInfo = new PixmapInfo(width, height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied);
        PixelConverter.Convert(pixels, in srcInfo, dst, in dstInfo, stride, width * 4);
        return dst;
    }

    private static bool TryGetBytesPerPixel(PixelFormat format, out int bytesPerPixel)
    {
        switch (format)
        {
            case PixelFormat.Rgba8888:
            case PixelFormat.Bgra8888:
                bytesPerPixel = 4;
                return true;
            case PixelFormat.Bgr888:
            case PixelFormat.Rgb888:
                bytesPerPixel = 3;
                return true;
            case PixelFormat.Gray8:
                bytesPerPixel = 1;
                return true;
            default:
                bytesPerPixel = 0;
                return false;
        }
    }
}

/// <summary>建立純託管 <see cref="Av1VideoFrameEncoder"/> 之工廠實作（<c>av01</c>）。</summary>
public sealed class Av1VideoFrameEncoderFactory : IVideoFrameEncoderFactory
{
    /// <summary>全域單例工廠實例。</summary>
    public static Av1VideoFrameEncoderFactory Instance { get; } = new();

    private Av1VideoFrameEncoderFactory()
    {
    }

    /// <summary>固定回傳 <c>av01</c>。</summary>
    public string CodecFourCc => "av01";

    /// <summary>純託管軟體實作，固定回傳 <see langword="false"/>。</summary>
    public bool IsHardwareAccelerated => false;

    /// <summary>建立新的未組態 <see cref="Av1VideoFrameEncoder"/> 實例。</summary>
    public IVideoFrameEncoder CreateEncoder() => new Av1VideoFrameEncoder();
}
