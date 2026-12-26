using System.Buffers;
using System.Buffers.Binary;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Hevc;

public sealed partial class HevcVideoTrackDecoder
{
    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); ArgumentNullException.ThrowIfNull(destination);
        if (packetBytes.IsEmpty || !_session.TryDecodeAccessUnit(packetBytes, out HevcFrameBuffer? fb, _config.CodecConfiguration.Span) || fb is null)
            return false;
        HevcSps sps = fb.Sps;
        int cx = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1)), cy = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int w = Math.Clamp(sps.CroppedWidth, 1, fb.Width - cx), h = Math.Clamp(sps.CroppedHeight, 1, fb.Height - cy);
        if (w != destination.Width || h != destination.Height) return false;
        return WriteBufferInto(fb, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, destination.RgbaPixels, PixelFormat.Rgba8888, destination.Width * 4, out _);
    }
    public bool TryDecodeFramePixmapInto(ReadOnlySpan<byte> packetBytes, Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); info = default;
        if (packetBytes.IsEmpty || !_session.TryDecodeAccessUnit(packetBytes, out HevcFrameBuffer? fb, _config.CodecConfiguration.Span) || fb is null) return false;
        return WriteBufferInto(fb, _config.MatrixCoefficients, _config.FullRange, _config.HasColorInfo, destination, targetFormat, destinationRowBytes, out info);
    }
    internal static bool WriteBufferInto(HevcFrameBuffer fb, int mcCfg, bool frCfg, bool hasColr, Span<byte> dst, PixelFormat? targetFmt, int dstRowBytes, out PixmapInfo info)
    {
        HevcSps sps = fb.Sps;
        int cx = Math.Clamp(sps.CropOffsetX, 0, Math.Max(0, fb.Width - 1)), cy = Math.Clamp(sps.CropOffsetY, 0, Math.Max(0, fb.Height - 1));
        int w = Math.Clamp(sps.CroppedWidth, 1, fb.Width - cx), h = Math.Clamp(sps.CroppedHeight, 1, fb.Height - cy);
        bool hbd = fb.BitDepthLuma > 8 || fb.BitDepthChroma > 8;
        PixelFormat fmt = targetFmt ?? (hbd ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888);
        ColorSpace cs = sps.ColourDescriptionPresent && sps.ColourPrimaries == 9 ? ColorSpace.Rec2020 : sps.ColourDescriptionPresent && sps.ColourPrimaries == 12 ? ColorSpace.DisplayP3 : ColorSpace.Srgb;
        info = new PixmapInfo(w, h, fmt, AlphaType.Opaque, cs);
        if (!PixelConverter.TryValidateSpan(in info, dstRowBytes, dst.Length, true, out int dStr, out _)) return false;
        if (!hbd && fmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 && dStr == w * 4)
        {
            if (!HevcColorConverter.TryWriteRgbaInto(fb, dst, mcCfg, frCfg, hasColr, out _, out _, 0, 0, w, h)) return false;
            if (fmt == PixelFormat.Bgra8888) PixelConverter.SwapRgbaBgraInPlace(dst, w, h, dStr);
            return true;
        }
        if (fmt == PixelFormat.Rgba16161616) { HevcColorConverter.WriteRgba16Into(fb, mcCfg, frCfg, hasColr, dst, dStr, 0, 0, w, h, out _); return true; }
        int len = checked(w * h * 8); byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            HevcColorConverter.WriteRgba16Into(fb, mcCfg, frCfg, hasColr, buf.AsSpan(0, len), w * 8, 0, 0, w, h, out _);
            var sInfo = new PixmapInfo(w, h, PixelFormat.Rgba16161616, AlphaType.Opaque, cs);
            PixelConverter.Convert(buf.AsSpan(0, len), in sInfo, dst, in info, w * 8, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

public sealed partial class HevcSequenceDecoder
{
    public bool TryReadNextFramePixmapInto(
        Span<byte> destination, out PixmapInfo info, out int delayMs,
        PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); info = default; delayMs = 0;
        IReadOnlyList<int> order = _primaryTrack.DisplayOrderIndices;
        if ((uint)_displayCursor >= (uint)order.Count) return false;
        bool fast = _alphaTrack is null && _primaryTrack.CleanAperture is null && _primaryTrack.RotationDegrees == 0 && _primaryTrack.MirrorAxis is null && order[_displayCursor] == _decodeCursor;
        if (!fast)
        {
            PixelFormat fbFmt = targetFormat ?? PixelFormat.Rgba8888;
            var fbPre = new PixmapInfo(Width, Height, fbFmt);
            if (!PixelConverter.TryValidateSpan(in fbPre, destinationRowBytes, destination.Length, true, out _, out _)) return false;
            if (!TryReadNextFrame(out ImageFrame fb)) return false;
            delayMs = fb.DelayMs;
            var sI = new PixmapInfo(fb.Image.Width, fb.Image.Height, PixelFormat.Rgba8888, fb.Image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque);
            info = sI with { Format = fbFmt };
            if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, true, out int fbStr, out _)) return false;
            PixelConverter.Convert(fb.Image.Pixels, in sI, destination, in info, 0, fbStr);
            return true;
        }
        int idx = _decodeCursor;
        IsoBmffTrackSample smp = _primaryTrack.Samples[idx];
        ReadOnlySpan<byte> fs = _data.Span, hvcC = _primaryTrack.CodecConfig is null ? ReadOnlySpan<byte>.Empty : _primaryTrack.CodecConfig.AsSpan();
        if (smp.FileOffset < 0 || smp.Length < 0 || smp.FileOffset + smp.Length > fs.Length) return false;
        if (targetFormat is { } tf)
        {
            var pre = new PixmapInfo(Width, Height, tf);
            if (!PixelConverter.TryValidateSpan(in pre, destinationRowBytes, destination.Length, true, out _, out _)) return false;
        }
        if (!_primarySession.TryDecodeAccessUnit(fs.Slice((int)smp.FileOffset, smp.Length), out HevcFrameBuffer? dec, hvcC) || dec is null) return false;
        delayMs = Math.Max(0, (int)Math.Round(smp.Duration * 1000.0 / Math.Max(1u, _primaryTrack.Timescale)));
        if (!HevcVideoTrackDecoder.WriteBufferInto(dec, _primaryTrack.MatrixCoefficients, _primaryTrack.FullRange, _primaryTrack.HasColr, destination, targetFormat, destinationRowBytes, out info))
            return false;
        _decodeCursor++;
        _displayCursor++;
        return true;
    }
}
