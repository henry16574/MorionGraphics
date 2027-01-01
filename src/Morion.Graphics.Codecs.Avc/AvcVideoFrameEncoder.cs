using Morion.Graphics.Codecs.Avc.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Avc;

/// <summary>
/// 實作 <see cref="IVideoFrameEncoder"/> 之純託管 ITU-T H.264（<c>avc1</c>）Constrained-Baseline 視訊影格編碼器。
/// 輸出 4-byte 長度前綴 AVCC 封包與原始 <c>avcC</c> 組態資料（相容 <c>StreamingMp4Muxer</c> 與標準 H.264 解碼器）。
/// </summary>
public sealed class AvcVideoFrameEncoder : IVideoFrameEncoder
{
    private readonly AvcEncoderCore _core = new();
    private VideoEncodeConfig _config;
    private bool _configured;
    private bool _disposed;

    /// <inheritdoc />
    public string CodecFourCc => "avc1";

    /// <inheritdoc />
    public bool IsHardwareAccelerated => false;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> CodecConfiguration => _configured ? _core.AvcC : ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc />
    public bool TryConfigure(in VideoEncodeConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(config.CodecFourCc, "avc1", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!IsSupportedInputFormat(config.InputFormat))
            return false;
        if (config.FpsNumerator <= 0 || config.FpsDenominator <= 0)
            return false;

        if (!_core.Configure(config.Width, config.Height, config.Quality, config.KeyFrameInterval, fullRange: true))
        {
            _configured = false;
            return false;
        }

        _config = config;
        _configured = true;
        return true;
    }

    /// <inheritdoc />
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
        if (!_configured || !IsSupportedInputFormat(format))
            return false;

        if (!_core.TryEncodeFrame(pixels, rowBytes, format, forceKeyFrame, out byte[] payload, out bool isKeyFrame))
            return false;

        encoded = new EncodedVideoFrame(
            payload,
            pts,
            pts,
            isKeyFrame,
            isKeyFrame ? _core.AvcC : ReadOnlyMemory<byte>.Empty);
        return true;
    }

    /// <inheritdoc />
    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        encoded = default;
        return false; // Zero-latency frame-synchronous encoder.
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _configured = false;
        _core.Dispose();
    }

    private static bool IsSupportedInputFormat(PixelFormat format) =>
        format is PixelFormat.Rgba8888
            or PixelFormat.Bgra8888
            or PixelFormat.Rgb888x
            or PixelFormat.Rgb888
            or PixelFormat.Bgr888
            or PixelFormat.Gray8;
}

/// <summary>建立純託管 <see cref="AvcVideoFrameEncoder"/> 之工廠實作。</summary>
public sealed class AvcVideoFrameEncoderFactory : IVideoFrameEncoderFactory
{
    /// <summary>單例工廠實例。</summary>
    public static AvcVideoFrameEncoderFactory Instance { get; } = new();

    private AvcVideoFrameEncoderFactory() { }

    /// <inheritdoc />
    public string CodecFourCc => "avc1";

    /// <inheritdoc />
    public bool IsHardwareAccelerated => false;

    /// <inheritdoc />
    public IVideoFrameEncoder CreateEncoder() => new AvcVideoFrameEncoder();
}
