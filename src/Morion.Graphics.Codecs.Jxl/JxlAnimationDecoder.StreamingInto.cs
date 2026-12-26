using System.Buffers;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

public sealed partial class JxlAnimationDecoder
{
    private byte[]? _composeBuf;
    public bool TryReadNextFramePixmapInto(
        Span<byte> destination, out PixmapInfo info, out int delayMs,
        PixelFormat? targetFormat = null, int destinationRowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); info = default; delayMs = 0;
        if (_reachedEnd) return false;
        ReadOnlySpan<byte> cs = _codestream.Span;
        while (_currentByte < cs.Length && !_reachedEnd)
        {
            var br = new JxlBitReader(cs[_currentByte..]);
            if (!JxlFrameHeader.TryRead(_size, _meta, ref br, out JxlFrameHeader fh)) { fh.ReleasePooled(); return false; }
            JxlToc toc = default;
            try
            {
                if (!JxlToc.TryRead(fh.TotalSectionCount, ref br, out toc, pooled: true)) return false;
                int ds = _currentByte + toc.DataStartOffset;
                if (ds + toc.TotalSize > cs.Length) return false;
                ReadOnlySpan<byte> sec = cs.Slice(ds, toc.TotalSize);
                if (fh.FrameType == JxlFrameType.LfFrame)
                {
                    _currentByte = ds + toc.TotalSize;
                    if (fh.IsLast) _reachedEnd = true;
                    continue;
                }
                bool full = fh.BlendingInfo.Mode == JxlBlendMode.Replace && !fh.HaveCrop && fh.FrameWidth == _size.Width && fh.FrameHeight == _size.Height && fh.CropX0 == 0 && fh.CropY0 == 0;
                PixelFormat defaultFmt = full && fh.Encoding == JxlFrameEncoding.VarDct && fh.FrameType == JxlFrameType.RegularFrame
                    ? PixelFormat.RgbaF16
                    : (_meta.BitsPerSample > 8 && fh.Encoding == JxlFrameEncoding.Modular
                        ? (_meta.ColorChannelCount == 1 && _meta.AlphaChannelIndex < 0 ? PixelFormat.Gray16 : PixelFormat.Rgba16161616)
                        : PixelFormat.Rgba8888);
                PixelFormat fmt = targetFormat ?? defaultFmt;
                ColorSpace outCs = fh.Encoding == JxlFrameEncoding.VarDct && fmt is PixelFormat.RgbaF16 or PixelFormat.RgbaF32 ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
                info = new PixmapInfo(_size.Width, _size.Height, fmt, _meta.AlphaChannelIndex >= 0 ? AlphaType.Unpremultiplied : AlphaType.Opaque, outCs);
                if (!PixelConverter.TryValidateSpan(in info, destinationRowBytes, destination.Length, true, out int dStr, out _)) return false;
                _currentByte = ds + toc.TotalSize;
                if (fh.IsLast) _reachedEnd = true;
                if (full && fh.FrameType == JxlFrameType.RegularFrame && fh.SaveAsReference <= 0 && fh.IsLast && _canvas is null)
                {
                    if (WriteJxlFrameToSpan(fh, _meta, sec, toc, destination, fmt, dStr, ref info, out bool fbReq, out _))
                    {
                        _decodedFrameCount++;
                        delayMs = _meta.HaveAnimation ? _meta.Animation.DurationMs(fh.Duration) : 0;
                        return true;
                    }
                    if (!fbReq) return false;
                    // Fall back to BlendAndWriteFrame when single-frame fast path requests full fallback (e.g., multi-group HBD Modular)
                }
                if (BlendAndWriteFrame(fh, sec, toc, full, destination, ref info, dStr, out bool emit, out delayMs)) { if (emit) return true; continue; }
                return false;
            }
            finally { toc.ReleasePooled(); fh.ReleasePooled(); }
        }
        return false;
    }

    private bool BlendAndWriteFrame(JxlFrameHeader fh, ReadOnlySpan<byte> sec, JxlToc toc, bool full, Span<byte> dst, ref PixmapInfo info, int dStr, out bool emit, out int delayMs)
    {
        emit = false; delayMs = 0;
        int fLen = checked(fh.FrameWidth * fh.FrameHeight * 4), cLen = checked(_size.Width * _size.Height * 4);
        byte[] comp = _composeBuf ??= new byte[cLen];
        byte[] fBuf = ArrayPool<byte>.Shared.Rent(fLen);
        try
        {
            if (!TryDecodeFramePixelsInto(fh, _meta, sec, toc, full ? comp.AsSpan(0, cLen) : fBuf.AsSpan(0, fLen), out _, out _)) return false;
            if (!full)
            {
                int sr = JxlMath.Clamp(fh.BlendingInfo.Source, 0, 3);
                byte[] tb = _hasSavedReference[sr] ? EnsureReference(sr) : (_decodedFrameCount == 0 ? EnsureCanvas() : EnsureReference(sr));
                if (fh.BlendingInfo.Mode != JxlBlendMode.Replace || fh.HaveCrop) tb.CopyTo(comp, 0);
                JxlRestorationAndColor.BlendFrame(comp, _size.Width, _size.Height, fBuf, fh.FrameWidth, fh.FrameHeight, fh.CropX0, fh.CropY0, fh.BlendingInfo.Mode, fh.BlendingInfo.Clamp);
            }
            if (fh.SaveAsReference is > 0 and <= 3) { comp.CopyTo(EnsureReference(fh.SaveAsReference), 0); _hasSavedReference[fh.SaveAsReference] = true; }
            if (fh.FrameType == JxlFrameType.ReferenceOnly) { if (fh.SaveAsReference is >= 0 and <= 3) { comp.CopyTo(EnsureReference(fh.SaveAsReference), 0); _hasSavedReference[fh.SaveAsReference] = true; } return true; }
            if (!fh.IsLast || _canvas is not null) comp.CopyTo(EnsureCanvas(), 0);
            _decodedFrameCount++; emit = true; delayMs = _meta.HaveAnimation ? _meta.Animation.DurationMs(fh.Duration) : 0;
            var sI = new PixmapInfo(_size.Width, _size.Height, PixelFormat.Rgba8888, info.AlphaType, ColorSpace.Srgb);
            PixelConverter.Convert(comp.AsSpan(0, cLen), in sI, dst, in info, _size.Width * 4, dStr);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(fBuf); }
    }
}
