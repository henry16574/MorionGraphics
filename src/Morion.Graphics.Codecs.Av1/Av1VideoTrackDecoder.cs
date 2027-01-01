using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 實作 <see cref="IVideoTrackDecoder"/> 之純託管 AV1 視訊軌解碼器（供 <c>Morion.Graphics.Video</c> 透過註冊表呼叫）。
/// 支援透過 <see cref="Av1FramePipeline"/> 啟用事件驅動幀級並行預取，並維持與 <c>TrySeekToFrame</c> 一致的 DPB 狀態。
/// </summary>
public sealed partial class Av1VideoTrackDecoder : IVideoTrackDecoder
{
    private readonly Av1FramePipeline _pipeline = new();
    private readonly Av1DecoderSession _syncSession = new() { AllowParallelTiles = true };
    private readonly Av1DecoderSession _alphaSession = new() { AllowParallelTiles = true };
    private VideoTrackConfig _config;
    private bool _pipelineActive;
    private bool _disposed;

    public string CodecFourCc => "av01";

    public bool SupportsPipelinedDecoding => (long)_config.Width * _config.Height >= 400_000;

    public bool SupportsAlphaPlane => true;

    public int PreferredPrefetchDepth => 6;

    public bool TryConfigure(in VideoTrackConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(config.CodecFourCc, CodecFourCc, StringComparison.Ordinal))
            return false;

        _config = config;
        _pipelineActive = false;
        _pipeline.Reset();
        _pipeline.MatrixCoefficients = config.MatrixCoefficients;
        _pipeline.FullRange = config.FullRange;
        _pipeline.HasColorInfo = config.HasColorInfo;
        _syncSession.Reset();
        _alphaSession.Reset();
        return true;
    }

    public bool TrySubmitPacket(ReadOnlyMemory<byte> packetBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (packetBytes.IsEmpty) return false;

        ReadOnlySpan<byte> configObus = _config.CodecConfiguration.Length > 4
            ? _config.CodecConfiguration.Span[4..]
            : ReadOnlySpan<byte>.Empty;

        _pipelineActive = true;
        return _pipeline.TrySubmitPacket(packetBytes, configObus);
    }

    public bool TryReceiveFrame([NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (!_pipeline.TryReceiveDecodedFrameWithRgba(out Av1DecodedFrame? decoded, out RgbaImage? preconverted) || decoded is null)
            return false;

        using (decoded)
            frame = preconverted ?? decoded.ToRgba(_config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo);
        return true;
    }

    public bool TryReceiveFrameInto(RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (!_pipeline.TryReceiveDecodedFrame(out Av1DecodedFrame? decoded) || decoded is null)
            return false;

        using (decoded)
            return decoded.TryWriteRgbaInto(destination, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo);
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty) return false;

        if (_pipelineActive)
            return TrySubmitPacket(packetBytes.ToArray()) && TryReceiveFrame(out frame);

        ReadOnlySpan<byte> configObus = _config.CodecConfiguration.Length > 4
            ? _config.CodecConfiguration.Span[4..]
            : ReadOnlySpan<byte>.Empty;

        if (!_syncSession.TryDecodeObuStream(packetBytes, out Av1DecodedFrame? decoded, configObus) || decoded is null)
            return false;

        using (decoded)
            frame = decoded.ToRgba(_config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo);
        return true;
    }

    public bool TryDecodeFramePixmap(ReadOnlySpan<byte> packetBytes, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty) return false;

        if (_pipelineActive)
        {
            if (!TrySubmitPacket(packetBytes.ToArray()))
                return false;
            if (!_pipeline.TryReceiveDecodedFrame(out Av1DecodedFrame? pipeDecoded) || pipeDecoded is null)
                return false;
            using (pipeDecoded)
                frame = pipeDecoded.ToPixmap(_config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, targetFormat);
            return true;
        }

        ReadOnlySpan<byte> configObus = _config.CodecConfiguration.Length > 4
            ? _config.CodecConfiguration.Span[4..]
            : ReadOnlySpan<byte>.Empty;

        if (!_syncSession.TryDecodeObuStream(packetBytes, out Av1DecodedFrame? decoded, configObus) || decoded is null)
            return false;

        using (decoded)
            frame = decoded.ToPixmap(_config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, targetFormat);
        return true;
    }

    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (packetBytes.IsEmpty) return false;

        if (_pipelineActive)
            return TrySubmitPacket(packetBytes.ToArray()) && TryReceiveFrameInto(destination);

        ReadOnlySpan<byte> configObus = _config.CodecConfiguration.Length > 4
            ? _config.CodecConfiguration.Span[4..]
            : ReadOnlySpan<byte>.Empty;

        if (!_syncSession.TryDecodeObuStream(packetBytes, out Av1DecodedFrame? decoded, configObus) || decoded is null)
            return false;

        using (decoded)
            return decoded.TryWriteRgbaInto(destination, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo);
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);
        if (packetBytes.IsEmpty) return false;

        if (!_alphaSession.TryDecodeObuStream(packetBytes, out Av1DecodedFrame? alphaFrame) || alphaFrame is null)
            return false;

        using (alphaFrame)
            alphaFrame.ApplyAsAlphaTo(target, fallbackFullRange: fullRange);
        return true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pipelineActive = false;
        _pipeline.Reset();
        _syncSession.Reset();
        _alphaSession.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pipeline.Dispose();
        _syncSession.Dispose();
        _alphaSession.Dispose();
    }
}

/// <summary>建立 <see cref="Av1VideoTrackDecoder"/> 之工廠實作。</summary>
public sealed class Av1VideoTrackDecoderFactory : IVideoTrackDecoderFactory
{
    public static Av1VideoTrackDecoderFactory Instance { get; } = new();

    private Av1VideoTrackDecoderFactory()
    {
    }

    public string CodecFourCc => "av01";

    public IVideoTrackDecoder CreateDecoder() => new Av1VideoTrackDecoder();
}
