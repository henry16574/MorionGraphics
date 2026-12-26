using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// 串流式 HEIF 影像序列（<c>msf1</c>/<c>hevc</c>/<c>heix</c>）逐幀解碼器：
/// 支援主軌（<c>pict</c>）與可選 Alpha 輔助軌（<c>auxv</c>）同步解碼、Inter-frame（P/B）DPB 與 <c>clap</c>/<c>irot</c>/<c>imir</c> 後處理變換。
/// </summary>
public sealed partial class HevcSequenceDecoder : IAnimatedImageDecoder
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly IsoBmffTrackInfo _primaryTrack;
    private readonly IsoBmffTrackInfo? _alphaTrack;
    private readonly HevcDecoderSession _primarySession = new();
    private readonly HevcDecoderSession? _alphaSession;
    private int _displayCursor;
    private int _decodeCursor;
    private Dictionary<int, ImageFrame>? _reorderedBuffer;
    private bool _disposed;

    private HevcSequenceDecoder(
        ReadOnlyMemory<byte> data,
        IsoBmffMovieInfo movie,
        IsoBmffTrackInfo primaryTrack,
        IsoBmffTrackInfo? alphaTrack,
        int width,
        int height)
    {
        _data = data;
        _primaryTrack = primaryTrack;
        _alphaTrack = alphaTrack;
        _alphaSession = alphaTrack is not null ? new HevcDecoderSession() : null;
        Width = width;
        Height = height;
        FrameCount = primaryTrack.Samples.Count;
        LoopCount = movie.LoopCount;

        if (primaryTrack.CodecConfig is { Length: > 0 } cfg)
            _primarySession.ConfigureFromHvcC(cfg);
        if (alphaTrack?.CodecConfig is { Length: > 0 } aCfg)
            _alphaSession?.ConfigureFromHvcC(aCfg);
    }

    public int Width { get; }
    public int Height { get; }
    public int FrameCount { get; }
    public int LoopCount { get; }

    public static bool TryOpen(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out HevcSequenceDecoder? decoder,
        out string? error)
    {
        decoder = null;
        error = null;
        if (!IsoBmffTrackParser.TryParse(data.Span, out IsoBmffMovieInfo? movie) ||
            movie.PrimaryVisualTrack is not { Samples.Count: > 0 } primary)
        {
            error = "HEIF_SEQUENCE_PARSE_FAILED: Container does not contain a valid visual track.";
            return false;
        }

        if (primary.CodecFourCc is not ("hvc1" or "hev1"))
        {
            error = $"HEIF_SEQUENCE_UNSUPPORTED_CODEC: Expected 'hvc1' or 'hev1' track, got '{primary.CodecFourCc}'.";
            return false;
        }

        int outW = primary.Width;
        int outH = primary.Height;
        if (outW > 0 && outH > 0)
            IsoBmffGridHelper.ComputeOutputSize(outW, outH, primary.CleanAperture, primary.RotationDegrees, out outW, out outH);

        IsoBmffTrackInfo? alpha = movie.AlphaTrack;
        if (alpha is not null && alpha.CodecFourCc is not ("hvc1" or "hev1"))
            alpha = null;

        decoder = new HevcSequenceDecoder(data, movie, primary, alpha, outW, outH);
        return true;
    }

    public bool TryReadNextFrame(out ImageFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = default;

        IReadOnlyList<int> order = _primaryTrack.DisplayOrderIndices;
        if ((uint)_displayCursor >= (uint)order.Count)
            return false;

        int targetSampleIdx = order[_displayCursor];
        if (_reorderedBuffer is not null && _reorderedBuffer.Remove(targetSampleIdx, out ImageFrame buffered))
        {
            _displayCursor++;
            frame = buffered;
            return true;
        }

        ReadOnlySpan<byte> fileSpan = _data.Span;
        ReadOnlySpan<byte> hvcC = _primaryTrack.CodecConfig is null ? ReadOnlySpan<byte>.Empty : _primaryTrack.CodecConfig.AsSpan();
        while (_decodeCursor < _primaryTrack.Samples.Count)
        {
            int sampleIdx = _decodeCursor++;
            IsoBmffTrackSample sample = _primaryTrack.Samples[sampleIdx];
            if (sample.FileOffset < 0 || sample.Length < 0 || sample.FileOffset + sample.Length > fileSpan.Length)
                return false;

            ReadOnlySpan<byte> packet = fileSpan.Slice((int)sample.FileOffset, sample.Length);
            if (!_primarySession.TryDecodeAccessUnit(packet, out HevcFrameBuffer? decoded, hvcC) || decoded is null)
                return false;

            RgbaImage rgba = HevcColorConverter.ToRgba(
                decoded, _primaryTrack.MatrixCoefficients, _primaryTrack.FullRange, _primaryTrack.HasColr);

            if (_alphaTrack is not null && _alphaSession is not null && (uint)sampleIdx < (uint)_alphaTrack.Samples.Count)
            {
                IsoBmffTrackSample alphaSample = _alphaTrack.Samples[sampleIdx];
                if (alphaSample.FileOffset >= 0 && alphaSample.Length >= 0 && alphaSample.FileOffset + alphaSample.Length <= fileSpan.Length)
                {
                    ReadOnlySpan<byte> alphaPacket = fileSpan.Slice((int)alphaSample.FileOffset, alphaSample.Length);
                    ReadOnlySpan<byte> alphaCfg = _alphaTrack.CodecConfig is null ? ReadOnlySpan<byte>.Empty : _alphaTrack.CodecConfig.AsSpan();
                    if (_alphaSession.TryDecodeAccessUnit(alphaPacket, out HevcFrameBuffer? alphaFrame, alphaCfg) && alphaFrame is not null)
                        rgba = HevcColorConverter.ApplyAsAlpha(alphaFrame, rgba, fallbackFullRange: true);
                }
            }

            IsoBmffCleanAperture? effectiveClap = _primaryTrack.CleanAperture is { } clap &&
                decoded.Sps.ConformanceWindowFlag && rgba.Width == clap.Width && rgba.Height == clap.Height
                ? null
                : _primaryTrack.CleanAperture;
            rgba = IsoBmffGridHelper.ApplyPostTransforms(rgba, effectiveClap, _primaryTrack.RotationDegrees, _primaryTrack.MirrorAxis);

            int delayMs = (int)Math.Round(sample.Duration * 1000.0 / Math.Max(1u, _primaryTrack.Timescale));
            var imgFrame = new ImageFrame(rgba, Math.Max(0, delayMs), FrameDisposalMethod.None);
            if (sampleIdx == targetSampleIdx)
            {
                _displayCursor++;
                frame = imgFrame;
                return true;
            }
            (_reorderedBuffer ??= new Dictionary<int, ImageFrame>())[sampleIdx] = imgFrame;
        }
        return false;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _displayCursor = 0;
        _decodeCursor = 0;
        _reorderedBuffer?.Clear();
        _primarySession.Reset();
        _alphaSession?.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _primarySession.Dispose();
        _alphaSession?.Dispose();
    }
}
