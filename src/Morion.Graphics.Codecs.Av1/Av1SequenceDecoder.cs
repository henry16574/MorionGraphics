using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 串流式 AVIF 影像序列（<c>avis</c>）逐幀解碼器：
/// 支援主軌（<c>pict</c>）與可選 Alpha 輔助軌（<c>auxv</c>）同步解碼，以及 <c>clap</c>/<c>irot</c>/<c>imir</c> 後處理變換。
/// 遇 Inter-frame 等尚未支援的樣本時誠實回傳 <c>false</c>，絕不輸出損毀像素。
/// </summary>
public sealed partial class Av1SequenceDecoder : IAnimatedImageDecoder
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly IsoBmffTrackInfo _primaryTrack;
    private readonly IsoBmffTrackInfo? _alphaTrack;
    private readonly Av1DecoderSession _primarySession = new() { AllowParallelTiles = true };
    private readonly Av1DecoderSession? _alphaSession;
    private int _displayCursor;
    private int _decodeCursor;
    private Dictionary<int, ImageFrame>? _reorderedBuffer;
    private bool _disposed;

    private Av1SequenceDecoder(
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
        _alphaSession = alphaTrack is not null ? new Av1DecoderSession { AllowParallelTiles = true } : null;
        Width = width;
        Height = height;
        FrameCount = primaryTrack.Samples.Count;
        LoopCount = movie.LoopCount;
    }

    public int Width { get; }
    public int Height { get; }
    public int FrameCount { get; }
    public int LoopCount { get; }

    /// <summary>解析 <c>avis</c> 容器並開啟串流式逐幀解碼器。</summary>
    public static bool TryOpen(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out Av1SequenceDecoder? decoder,
        out string? error)
    {
        decoder = null;
        error = null;
        if (!IsoBmffTrackParser.TryParse(data.Span, out IsoBmffMovieInfo? movie) ||
            movie.PrimaryVisualTrack is not { Samples.Count: > 0 } primary)
        {
            error = "AVIF_SEQUENCE_PARSE_FAILED: Container does not contain a valid visual track.";
            return false;
        }

        if (!string.Equals(primary.CodecFourCc, "av01", StringComparison.Ordinal))
        {
            error = $"AVIF_SEQUENCE_UNSUPPORTED_CODEC: Expected 'av01' track, got '{primary.CodecFourCc}'.";
            return false;
        }

        int outW = primary.Width;
        int outH = primary.Height;
        if (outW > 0 && outH > 0)
            IsoBmffGridHelper.ComputeOutputSize(outW, outH, primary.CleanAperture, primary.RotationDegrees, out outW, out outH);

        IsoBmffTrackInfo? alpha = movie.AlphaTrack;
        if (alpha is not null && !string.Equals(alpha.CodecFourCc, "av01", StringComparison.Ordinal))
            alpha = null;

        decoder = new Av1SequenceDecoder(data, movie, primary, alpha, outW, outH);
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
        ReadOnlySpan<byte> configObus = AvifContainerCodec.ExtractConfigObus(_primaryTrack.CodecConfig);
        while (_decodeCursor < _primaryTrack.Samples.Count)
        {
            int sampleIdx = _decodeCursor++;
            IsoBmffTrackSample sample = _primaryTrack.Samples[sampleIdx];
            if (sample.FileOffset < 0 || sample.Length < 0 || sample.FileOffset + sample.Length > fileSpan.Length)
                return false;

            ReadOnlySpan<byte> packet = fileSpan.Slice((int)sample.FileOffset, sample.Length);
            if (!_primarySession.TryDecodeObuStream(packet, out Av1DecodedFrame? decoded, configObus) || decoded is null)
                return false;

            RgbaImage rgba;
            using (decoded)
                rgba = decoded.ToRgba(_primaryTrack.MatrixCoefficients, _primaryTrack.FullRange, _primaryTrack.HasColr);

            if (_alphaTrack is not null && _alphaSession is not null && (uint)sampleIdx < (uint)_alphaTrack.Samples.Count)
            {
                IsoBmffTrackSample alphaSample = _alphaTrack.Samples[sampleIdx];
                if (alphaSample.FileOffset >= 0 && alphaSample.Length >= 0 && alphaSample.FileOffset + alphaSample.Length <= fileSpan.Length)
                {
                    ReadOnlySpan<byte> alphaPacket = fileSpan.Slice((int)alphaSample.FileOffset, alphaSample.Length);
                    ReadOnlySpan<byte> alphaConfigObus = AvifContainerCodec.ExtractConfigObus(_alphaTrack.CodecConfig);
                    if (_alphaSession.TryDecodeObuStream(alphaPacket, out Av1DecodedFrame? alphaFrame, alphaConfigObus) && alphaFrame is not null)
                    {
                        using (alphaFrame)
                            rgba = alphaFrame.ApplyAsAlphaTo(rgba, fallbackFullRange: true);
                    }
                }
            }

            rgba = IsoBmffGridHelper.ApplyPostTransforms(
                rgba, _primaryTrack.CleanAperture, _primaryTrack.RotationDegrees, _primaryTrack.MirrorAxis);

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
