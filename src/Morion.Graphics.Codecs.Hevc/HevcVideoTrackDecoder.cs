using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// 實作 <see cref="IVideoTrackDecoder"/> 之純託管 ITU-T H.265 視訊軌解碼器（支援 <c>hvc1</c> 與 <c>hev1</c>）。
/// </summary>
public sealed partial class HevcVideoTrackDecoder : IVideoTrackDecoder
{
    private readonly HevcDecoderSession _session = new();
    private readonly HevcDecoderSession _alphaSession = new();
    private readonly string _fourCc;
    private VideoTrackConfig _config;
    private bool _disposed;

    public HevcVideoTrackDecoder(string fourCc = "hvc1")
    {
        _fourCc = fourCc;
    }

    public string CodecFourCc => _fourCc;

    public bool SupportsAlphaPlane => true;

    public bool TryConfigure(in VideoTrackConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (config.CodecFourCc is not ("hvc1" or "hev1"))
            return false;

        _config = config;
        _session.Reset();
        _alphaSession.Reset();
        if (!config.CodecConfiguration.IsEmpty)
        {
            _session.ConfigureFromHvcC(config.CodecConfiguration.Span);
            _alphaSession.ConfigureFromHvcC(config.CodecConfiguration.Span);
        }
        return true;
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty) return false;

        if (!_session.TryDecodeAccessUnit(packetBytes, out HevcFrameBuffer? decoded, _config.CodecConfiguration.Span) || decoded is null)
            return false;

        frame = HevcColorConverter.ToRgba(decoded, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo);
        return true;
    }

    public bool TryDecodeFramePixmap(ReadOnlySpan<byte> packetBytes, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty) return false;

        if (!_session.TryDecodeAccessUnit(packetBytes, out HevcFrameBuffer? decoded, _config.CodecConfiguration.Span) || decoded is null)
            return false;

        frame = HevcColorConverter.ToPixmap(decoded, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, targetFormat);
        return true;
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);
        if (packetBytes.IsEmpty) return false;

        if (!_alphaSession.TryDecodeAccessUnit(packetBytes, out HevcFrameBuffer? alphaFrame, _config.CodecConfiguration.Span) || alphaFrame is null)
            return false;

        HevcColorConverter.ApplyAsAlpha(alphaFrame, target, fallbackFullRange: fullRange);
        return true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _session.Reset();
        _alphaSession.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
        _alphaSession.Dispose();
    }
}

/// <summary>建立 <see cref="HevcVideoTrackDecoder"/> 之工廠實作（分別註冊 <c>hvc1</c> 與 <c>hev1</c>）。</summary>
public sealed class HevcVideoTrackDecoderFactory : IVideoTrackDecoderFactory
{
    public static HevcVideoTrackDecoderFactory Hvc1Instance { get; } = new("hvc1");
    public static HevcVideoTrackDecoderFactory Hev1Instance { get; } = new("hev1");

    private HevcVideoTrackDecoderFactory(string fourCc)
    {
        CodecFourCc = fourCc;
    }

    public string CodecFourCc { get; }

    public IVideoTrackDecoder CreateDecoder() => new HevcVideoTrackDecoder(CodecFourCc);
}
