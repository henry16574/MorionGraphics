using Morion.Graphics.Imaging;

namespace Morion.Graphics.Video;

/// <summary>零堆積配置的逐幀視訊元資料（搭配 <see cref="VideoReader.TryReadNextFramePixmapInto"/> 使用）。</summary>
public readonly record struct VideoSpanFrameInfo(
    PixmapInfo Info, TimeSpan Pts, TimeSpan Duration, int FrameIndex, bool IsKeyFrame);

public sealed partial class VideoReader
{
    private RgbaImage? _alphaScratchImage;

    public bool TryReadNextFrameInto(Span<byte> destinationRgba, out VideoSpanFrameInfo frameInfo, int destinationRowBytes = 0) =>
        TryReadNextFramePixmapInto(destinationRgba, out frameInfo, PixelFormat.Rgba8888, destinationRowBytes);

    public bool TryReadNextFramePixmapInto(
        Span<byte> destination, out VideoSpanFrameInfo frameInfo, PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); frameInfo = default;
        if (_reorderDepth > 0 || _hasTransforms)
        {
            if (!TryReadNextFramePixmap(out VideoPixmapFrame? fb, targetFormat) || fb is null) return false;
            if (!PixelConverter.TryValidateSpan(fb.Pixmap.Info, destinationRowBytes, destination.Length, true, out int dStr, out _)) return false;
            PixelConverter.Convert(fb.Pixmap.Span, fb.Pixmap.Info, destination, fb.Pixmap.Info, fb.Pixmap.RowBytes, dStr);
            frameInfo = new VideoSpanFrameInfo(fb.Pixmap.Info, fb.Pts, fb.Duration, fb.FrameIndex, fb.IsKeyFrame);
            return true;
        }
        if (_alphaDecoder is not null)
            return TryReadNextAlphaFramePixmapInto(destination, out frameInfo, targetFormat, destinationRowBytes);
        if (_usePipeline)
        {
            FillPrefetchQueue();
            if (_prefetchedPackets.Count == 0) return false;
            VideoPacket pp = _prefetchedPackets.Peek();
            if (_decoder.TryReceiveFramePixmapInto(destination, targetFormat, destinationRowBytes, out PixmapInfo pi))
            {
                _prefetchedPackets.Dequeue();
                frameInfo = new VideoSpanFrameInfo(pi, pp.Pts, pp.Duration, _deliveredFrameIndex++, pp.IsKeyFrame);
                return true;
            }
            if (!_decoder.TryReceiveFrame(out RgbaImage? decFallback) || decFallback is null)
                return false;
            var sInfo = new PixmapInfo(decFallback.Width, decFallback.Height, PixelFormat.Rgba8888, decFallback.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque);
            var dInfo = sInfo with { Format = targetFormat ?? PixelFormat.Rgba8888 };
            if (!PixelConverter.TryValidateSpan(in dInfo, destinationRowBytes, destination.Length, true, out int dStr, out _))
            {
                _prefetchedPackets.Dequeue();
                return false;
            }
            _prefetchedPackets.Dequeue();
            PixelConverter.Convert(decFallback.Pixels, in sInfo, destination, in dInfo, 0, dStr);
            frameInfo = new VideoSpanFrameInfo(dInfo, pp.Pts, pp.Duration, _deliveredFrameIndex++, pp.IsKeyFrame);
            return true;
        }
        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null) return false;
        if (!_decoder.TryDecodeFramePixmapInto(pkt.Payload.Span, destination, targetFormat, destinationRowBytes, out PixmapInfo info)) return false;
        _deliveredFrameIndex = pkt.FrameIndex + 1;
        frameInfo = new VideoSpanFrameInfo(info, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }

    private bool TryReadNextAlphaFramePixmapInto(
        Span<byte> destination, out VideoSpanFrameInfo frameInfo, PixelFormat? targetFormat, int destinationRowBytes)
    {
        frameInfo = default;
        PixelFormat effFmt = targetFormat ?? PixelFormat.Rgba8888;
        if (effFmt is not (PixelFormat.Rgba8888 or PixelFormat.Bgra8888))
        {
            if (!TryReadNextFramePixmap(out VideoPixmapFrame? fb, targetFormat) || fb is null) return false;
            if (!PixelConverter.TryValidateSpan(fb.Pixmap.Info, destinationRowBytes, destination.Length, true, out int ds, out _)) return false;
            PixelConverter.Convert(fb.Pixmap.Span, fb.Pixmap.Info, destination, fb.Pixmap.Info, fb.Pixmap.RowBytes, ds);
            frameInfo = new VideoSpanFrameInfo(fb.Pixmap.Info, fb.Pts, fb.Duration, fb.FrameIndex, fb.IsKeyFrame);
            return true;
        }
        if (!_demuxer.TryReadNextPacket(out VideoPacket? pkt) || pkt is null) return false;
        if (!_decoder.TryDecodeFramePixmapInto(pkt.Payload.Span, destination, effFmt, destinationRowBytes, out PixmapInfo info)) return false;
        if (!pkt.AlphaPayload.IsEmpty)
        {
            int w = info.Width, h = info.Height, total = w * h;
            if (_alphaScratchImage is null || _alphaScratchImage.Width != w || _alphaScratchImage.Height != h)
                _alphaScratchImage = new RgbaImage(w, h, new byte[total * 4], hasNonOpaqueAlpha: false);
            if (_alphaDecoder!.TryDecodeAlphaPlane(pkt.AlphaPayload.Span, _alphaScratchImage, StreamInfo.FullRange))
            {
                byte[] aPx = _alphaScratchImage.RgbaPixels;
                int dStr = destinationRowBytes <= 0 ? w * 4 : destinationRowBytes;
                bool nonOp = false;
                if (dStr == w * 4)
                {
                    for (int i = 3, end = total * 4; i < end; i += 4)
                    { byte a = aPx[i]; destination[i] = a; if (a < 255) nonOp = true; }
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        int sRow = y * w * 4, dRow = y * dStr;
                        for (int x = 3; x < w * 4; x += 4)
                        { byte a = aPx[sRow + x]; destination[dRow + x] = a; if (a < 255) nonOp = true; }
                    }
                }
                info = info with { AlphaType = nonOp ? AlphaType.Unpremultiplied : AlphaType.Opaque };
            }
        }
        _deliveredFrameIndex = pkt.FrameIndex + 1;
        frameInfo = new VideoSpanFrameInfo(info, pkt.Pts, pkt.Duration, pkt.FrameIndex, pkt.IsKeyFrame);
        return true;
    }
}