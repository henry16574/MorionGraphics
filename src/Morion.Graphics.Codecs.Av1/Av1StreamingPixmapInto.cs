using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

public sealed partial class Av1VideoTrackDecoder
{
    public bool TryReceiveFramePixmapInto(Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        info = default;
        if (!_pipeline.TryReceiveDecodedFrame(out Av1DecodedFrame? d) || d is null) return false;
        using (d) return Av1ColorConverter.TryWriteDecodedFrameInto(d, null, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, destination, targetFormat, destinationRowBytes, out info, out _);
    }
    public bool TryDecodeFramePixmapInto(ReadOnlySpan<byte> packetBytes, Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); info = default;
        if (packetBytes.IsEmpty) return false;
        if (SupportsPipelinedDecoding) return TrySubmitPacket(packetBytes.ToArray()) && TryReceiveFramePixmapInto(destination, targetFormat, destinationRowBytes, out info);
        ReadOnlySpan<byte> cfg = _config.CodecConfiguration.Length > 4 ? _config.CodecConfiguration.Span[4..] : ReadOnlySpan<byte>.Empty;
        if (!_syncSession.TryDecodeObuStream(packetBytes, out Av1DecodedFrame? d, cfg) || d is null) return false;
        using (d) return Av1ColorConverter.TryWriteDecodedFrameInto(d, null, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, destination, targetFormat, destinationRowBytes, out info, out _);
    }
}

public sealed partial class Av1SequenceDecoder
{
    public bool TryReadNextFramePixmapInto(
        Span<byte> destination, out PixmapInfo info, out int delayMs,
        PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); info = default; delayMs = 0;
        IReadOnlyList<int> order = _primaryTrack.DisplayOrderIndices;
        if ((uint)_displayCursor >= (uint)order.Count) return false;
        bool fast = _primaryTrack.CleanAperture is null && _primaryTrack.RotationDegrees == 0 && _primaryTrack.MirrorAxis is null && order[_displayCursor] == _decodeCursor;
        if (!fast)
        {
            PixelFormat fbFmt = targetFormat ?? PixelFormat.Rgba8888;
            var fbPre = new PixmapInfo(Width, Height, fbFmt);
            if (!PixelConverter.TryValidateSpan(in fbPre, destinationRowBytes, destination.Length, true, out _, out _)) return false;
            if (!TryReadNextFrame(out ImageFrame fb)) return false;
            delayMs = fb.DelayMs;
            var sInfo = new PixmapInfo(fb.Image.Width, fb.Image.Height, PixelFormat.Rgba8888, fb.Image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque);
            info = sInfo with { Format = fbFmt };
            if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, true, out int fbStr, out _)) return false;
            PixelConverter.Convert(fb.Image.Pixels, in sInfo, destination, in info, 0, fbStr);
            return true;
        }
        int idx = _decodeCursor;
        IsoBmffTrackSample smp = _primaryTrack.Samples[idx];
        ReadOnlySpan<byte> fs = _data.Span, cfg = AvifContainerCodec.ExtractConfigObus(_primaryTrack.CodecConfig);
        if (smp.FileOffset < 0 || smp.Length < 0 || smp.FileOffset + smp.Length > fs.Length) return false;
        if (targetFormat is { } tf)
        {
            var pre = new PixmapInfo(Width, Height, tf);
            if (!PixelConverter.TryValidateSpan(in pre, destinationRowBytes, destination.Length, true, out _, out _)) return false;
        }
        if (!_primarySession.TryDecodeObuStream(fs.Slice((int)smp.FileOffset, smp.Length), out Av1DecodedFrame? dec, cfg) || dec is null) return false;
        Av1DecodedFrame? af = null;
        if (_alphaTrack is not null && _alphaSession is not null && (uint)idx < (uint)_alphaTrack.Samples.Count)
        { IsoBmffTrackSample a = _alphaTrack.Samples[idx]; if (a.FileOffset >= 0 && a.Length >= 0 && a.FileOffset + a.Length <= fs.Length) _ = _alphaSession.TryDecodeObuStream(fs.Slice((int)a.FileOffset, a.Length), out af, AvifContainerCodec.ExtractConfigObus(_alphaTrack.CodecConfig)); }
        try
        {
            delayMs = Math.Max(0, (int)Math.Round(smp.Duration * 1000.0 / Math.Max(1u, _primaryTrack.Timescale)));
            if (!Av1ColorConverter.TryWriteDecodedFrameInto(dec, af, _primaryTrack.MatrixCoefficients, _primaryTrack.FullRange, _primaryTrack.HasColr, destination, targetFormat, destinationRowBytes, out info, out _))
                return false;
            _decodeCursor++;
            _displayCursor++;
            return true;
        }
        finally { af?.Dispose(); dec.Dispose(); }
    }
}
