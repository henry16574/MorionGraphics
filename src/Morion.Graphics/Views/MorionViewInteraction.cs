using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Views;

[Flags]
public enum MorionPointerButtons
{
    None = 0, Left = 1, Right = 2, Middle = 4, XButton1 = 8, XButton2 = 16
}

[Flags]
public enum MorionKeyModifiers
{
    None = 0, Shift = 1, Control = 2, Alt = 4
}

public readonly record struct MorionPointerEvent(
    PointF LogicalPosition, PointF PixelPosition, float DpiScale,
    MorionPointerButtons Buttons, MorionKeyModifiers Modifiers = MorionKeyModifiers.None, int WheelDelta = 0);

public readonly record struct MorionFrameTick(TimeSpan Elapsed, TimeSpan Delta, long FrameIndex);

public sealed partial class MorionSurfaceController
{
    internal static void PresentPixmapFallback(IMorionSurfaceHost host, ReadOnlySpan<byte> px, in PixmapInfo info, int rowBytes, RectI? dirty)
    {
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, px.Length, false, out int sStr, out _)) return;
        int len = checked(info.Width * info.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var rInfo = new PixmapInfo(info.Width, info.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(px, in info, buf.AsSpan(0, len), in rInfo, sStr, info.Width * 4);
            host.Present(buf, info.Width, info.Height, dirty);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public PointF ToLogicalPoint(float pixelX, float pixelY)
    {
        float s = DpiScale;
        return new PointF(pixelX / s, pixelY / s);
    }

    public void InvalidateLogical(RectF rect)
    {
        if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) || !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height) || rect.IsEmpty)
            return;
        float s = DpiScale;
        float lf = MathF.Floor(rect.Left * s), tf = MathF.Floor(rect.Top * s);
        float rf = MathF.Ceiling(rect.Right * s), bf = MathF.Ceiling(rect.Bottom * s);
        if (!float.IsFinite(lf) || !float.IsFinite(tf) || !float.IsFinite(rf) || !float.IsFinite(bf))
            return;
        int l = (int)Math.Clamp(lf, int.MinValue / 2f, int.MaxValue / 2f);
        int t = (int)Math.Clamp(tf, int.MinValue / 2f, int.MaxValue / 2f);
        int r = (int)Math.Clamp(rf, int.MinValue / 2f, int.MaxValue / 2f);
        int b = (int)Math.Clamp(bf, int.MinValue / 2f, int.MaxValue / 2f);
        if (r > l && b > t) Invalidate(new RectI(l, t, r - l, b - t));
    }

    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null)
    {
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, false, out int srcStride, out _)) return;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int needed = checked(info.Width * info.Height * 4);
            if (_rgbaBuffer.Length < needed) _rgbaBuffer = new byte[needed];
            var dstInfo = new PixmapInfo(info.Width, info.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            PixelConverter.Convert(pixels, in info, _rgbaBuffer.AsSpan(0, needed), in dstInfo, srcStride, info.Width * 4);
            _bufferWidth = info.Width;
            _bufferHeight = info.Height;
            _isDirectPixmapActive = true;
            _frameCount++;
            _host.PresentPixmap(pixels, in info, rowBytes, dirtyRect);
        }
    }

    public void PresentPixmap(Pixmap pixmap, RectI? dirtyRect = null)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        PresentPixmap(pixmap.Span, pixmap.Info, pixmap.RowBytes, dirtyRect);
    }

    public bool TryPresentEncodedImage(ReadOnlySpan<byte> encodedBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
    {
        info = default;
        if (!ImageCodec.TryReadHeader(encodedBytes, out ImageHeaderInfo hdr) || hdr.Width <= 0 || hdr.Height <= 0)
        { error = "IMAGE_HEADER_INVALID"; return false; }
        if ((long)hdr.Width * hdr.Height > RgbaImage.MaxPixelCount)
        { error = "IMAGE_TOO_LARGE"; return false; }
        int len = checked(hdr.Width * hdr.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (!ImageCodec.TryDecodePixmapInto(encodedBytes, buf.AsSpan(0, len), out info, out error, PixelFormat.Bgra8888, 0)) return false;
            PresentPixmap(buf.AsSpan(0, len), in info, info.Width * 4);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public bool TryPresentNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs)
    {
        ArgumentNullException.ThrowIfNull(dec); delayMs = 0;
        if (dec.Width <= 0 || dec.Height <= 0 || (long)dec.Width * dec.Height > RgbaImage.MaxPixelCount) return false;
        int len = checked(dec.Width * dec.Height * 4);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (!dec.TryReadNextFramePixmapInto(buf.AsSpan(0, len), out PixmapInfo info, out delayMs, PixelFormat.Bgra8888, 0)) return false;
            PresentPixmap(buf.AsSpan(0, len), in info, info.Width * 4);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>將控制項邏輯座標映射至目前呈現緩衝區（含 <see cref="RenderFrame"/> 或縮放顯示之靜態影像）對應的來源像素座標。</summary>
    public PointI MapLogicalToPresentedPixel(PointF logicalPoint)
    {
        lock (_sync)
        {
            int bw = _bufferWidth > 0 ? _bufferWidth : Math.Max(1, _host.PixelWidth);
            int bh = _bufferHeight > 0 ? _bufferHeight : Math.Max(1, _host.PixelHeight);
            float lw = MathF.Max(1f, LogicalWidth);
            float lh = MathF.Max(1f, LogicalHeight);
            float fx = float.IsNaN(logicalPoint.X) ? 0f : (logicalPoint.X / lw) * bw;
            float fy = float.IsNaN(logicalPoint.Y) ? 0f : (logicalPoint.Y / lh) * bh;
            int px = (int)Math.Clamp(float.IsFinite(fx) ? MathF.Floor(fx) : (fx > 0f ? bw - 1 : 0f), 0f, bw - 1);
            int py = (int)Math.Clamp(float.IsFinite(fy) ? MathF.Floor(fy) : (fy > 0f ? bh - 1 : 0f), 0f, bh - 1);
            return new PointI(px, py);
        }
    }

    public bool TrySamplePixel(int pixelX, int pixelY, out Color color)
    {
        lock (_sync)
        {
            color = default;
            if (_bufferWidth <= 0 || _bufferHeight <= 0) return false;
            if ((uint)pixelX >= (uint)_bufferWidth || (uint)pixelY >= (uint)_bufferHeight) return false;
            int idx = ((pixelY * _bufferWidth) + pixelX) * 4;
            if (idx + 4 > _rgbaBuffer.Length) return false;
            color = new Color(_rgbaBuffer[idx], _rgbaBuffer[idx + 1], _rgbaBuffer[idx + 2], _rgbaBuffer[idx + 3]);
            return true;
        }
    }

    public bool TrySampleLogicalPixel(PointF logicalPoint, out PointI sourcePixel, out Color color)
    {
        sourcePixel = MapLogicalToPresentedPixel(logicalPoint);
        return TrySamplePixel(sourcePixel.X, sourcePixel.Y, out color);
    }

    /// <summary>零配置擷取指定來源像素矩形（超出邊界處填入 <paramref name="outOfBoundsFill"/>）與中心像素色彩。</summary>
    public bool TryCopyRegionRgba(RectI sourceRect, Span<byte> destinationRgba, out Color centerColor, Color? outOfBoundsFill = null)
    {
        centerColor = default;
        if (sourceRect.IsEmpty) return false;
        int rw = sourceRect.Width, rh = sourceRect.Height;
        long neededLong = (long)rw * rh * 4L;
        if (neededLong <= 0 || neededLong > int.MaxValue) return false;
        int needed = (int)neededLong;
        if (destinationRgba.Length < needed) return false;

        lock (_sync)
        {
            if (_bufferWidth <= 0 || _bufferHeight <= 0 || _rgbaBuffer.Length < _bufferWidth * _bufferHeight * 4)
                return false;

            Color bg = outOfBoundsFill ?? Color.Rgb(16, 20, 28);
            for (int dy = 0; dy < rh; dy++)
            {
                int sy = sourceRect.Y + dy;
                int dstRow = dy * rw * 4;
                if ((uint)sy >= (uint)_bufferHeight)
                {
                    FillRowColor(destinationRgba.Slice(dstRow, rw * 4), bg);
                    continue;
                }
                int srcRow = sy * _bufferWidth * 4;
                for (int dx = 0; dx < rw; dx++)
                {
                    int sx = sourceRect.X + dx;
                    int dIdx = dstRow + (dx * 4);
                    if ((uint)sx >= (uint)_bufferWidth)
                    {
                        destinationRgba[dIdx] = bg.R; destinationRgba[dIdx + 1] = bg.G;
                        destinationRgba[dIdx + 2] = bg.B; destinationRgba[dIdx + 3] = bg.A;
                    }
                    else
                    {
                        int sIdx = srcRow + (sx * 4);
                        destinationRgba[dIdx] = _rgbaBuffer[sIdx]; destinationRgba[dIdx + 1] = _rgbaBuffer[sIdx + 1];
                        destinationRgba[dIdx + 2] = _rgbaBuffer[sIdx + 2]; destinationRgba[dIdx + 3] = _rgbaBuffer[sIdx + 3];
                    }
                }
            }

            int cx = Math.Clamp(sourceRect.X + (rw / 2), 0, _bufferWidth - 1);
            int cy = Math.Clamp(sourceRect.Y + (rh / 2), 0, _bufferHeight - 1);
            int cIdx = ((cy * _bufferWidth) + cx) * 4;
            centerColor = new Color(_rgbaBuffer[cIdx], _rgbaBuffer[cIdx + 1], _rgbaBuffer[cIdx + 2], _rgbaBuffer[cIdx + 3]);
            return true;
        }
    }

    private static void FillRowColor(Span<byte> row, Color c)
    {
        for (int i = 0; i < row.Length; i += 4)
        {
            row[i] = c.R; row[i + 1] = c.G; row[i + 2] = c.B; row[i + 3] = c.A;
        }
    }

    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? snapshot)
    {
        lock (_sync)
        {
            snapshot = null;
            if (_bufferWidth > 0 && _bufferHeight > 0)
            {
                int len = checked(_bufferWidth * _bufferHeight * 4);
                if (_rgbaBuffer.Length >= len)
                {
                    byte[] copy = _rgbaBuffer.AsSpan(0, len).ToArray();
                    snapshot = new RgbaImage(_bufferWidth, _bufferHeight, copy, RgbaImage.HasAnyNonOpaqueAlpha(copy, _bufferWidth, _bufferHeight));
                    return true;
                }
            }
            if (_surface is null) return false;
            byte[] px = new byte[checked(_surface.Width * _surface.Height * 4)];
            if (!_surface.TryCopyRgba(px)) return false;
            snapshot = new RgbaImage(_surface.Width, _surface.Height, px, RgbaImage.HasAnyNonOpaqueAlpha(px, _surface.Width, _surface.Height));
            return true;
        }
    }
}
