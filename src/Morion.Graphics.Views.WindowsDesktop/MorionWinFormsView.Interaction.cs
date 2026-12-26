using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

public sealed partial class MorionWinFormsView
{
    [Browsable(false)] public MorionSurfaceController Controller => _controller;
    [Browsable(false)] public float LogicalWidth => _controller.LogicalWidth;
    [Browsable(false)] public float LogicalHeight => _controller.LogicalHeight;
    [Browsable(false)] public long FrameCount => _controller.FrameCount;
    [Browsable(false)] public GraphicsFrameStats? LastStats => _controller.LastStats;

    public void InvalidateSurface(RectI? dirty = null)
    {
        _controller.Invalidate(dirty);
        if (dirty.HasValue && !dirty.Value.IsEmpty)
            Invalidate(new Rectangle(dirty.Value.Left, dirty.Value.Top, dirty.Value.Width, dirty.Value.Height));
        else
            Invalidate();
    }

    public void InvalidateLogical(RectF rect) { _controller.InvalidateLogical(rect); Invalidate(); }
    public void ResumeCanvasRendering() { _controller.ResumeCanvasRendering(); Invalidate(); }

    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null) =>
        _controller.PresentPixmap(pixels, in info, rowBytes, dirtyRect);

    public void DisplayPixmap(Pixmap pm) => _controller.PresentPixmap(pm);

    public bool TryDisplayImage(ReadOnlySpan<byte> enc, out PixmapInfo info, [NotNullWhen(false)] out string? err) =>
        _controller.TryPresentEncodedImage(enc, out info, out err);

    public bool TryDisplayNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs) =>
        _controller.TryPresentNextAnimationFrame(dec, out delayMs);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointF sourceLogicalPoint, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromLogicalPoint(source, sourceLogicalPoint, _controller, in options, out sample, PixelWidth, PixelHeight);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointI centerPixel, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromController(source, centerPixel, _controller, in options, out sample, PixelWidth, PixelHeight);

    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? img) => _controller.TryCaptureSnapshot(out img);

    void IMorionSurfaceHost.PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes, RectI? dirtyRect)
    {
        if (IsDisposed || InvokeRequired || !Imaging.PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, false, out int sStr, out _)) return;
        int w = info.Width, h = info.Height, need = checked(w * h * 4);
        lock (_bitmapSync)
        {
            if (IsDisposed) return;
            if (_bgraBuffer.Length != need) _bgraBuffer = new byte[need];
            bool recreated = false;
            if (_bitmap is null || _bitmap.Width != w || _bitmap.Height != h)
            {
                _bitmap?.Dispose();
                _bitmap = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                _bitmap.SetResolution(MathF.Max(96f, DeviceDpi), MathF.Max(96f, DeviceDpi));
                recreated = true;
            }
            int rx = 0, ry = 0, rw = w, rh = h;
            if (!recreated && dirtyRect.HasValue)
            {
                RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, w, h));
                if (clamped.IsEmpty) return;
                rx = clamped.Left; ry = clamped.Top; rw = clamped.Width; rh = clamped.Height;
            }
            var dInfo = new PixmapInfo(w, h, Morion.Graphics.Imaging.PixelFormat.Bgra8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            Morion.Graphics.Imaging.PixelConverter.Convert(pixels, in info, _bgraBuffer.AsSpan(0, need), in dInfo, sStr, w * 4);
            BitmapData bd = _bitmap.LockBits(new Rectangle(rx, ry, rw, rh), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int rowBytesOut = w * 4;
                if (rx == 0 && rw == w && bd.Stride == rowBytesOut)
                    Marshal.Copy(_bgraBuffer, ry * rowBytesOut, bd.Scan0, rw * 4 * rh);
                else
                    for (int y = 0; y < rh; y++)
                        Marshal.Copy(_bgraBuffer, ((ry + y) * rowBytesOut) + (rx * 4), bd.Scan0 + (y * bd.Stride), rw * 4);
            }
            finally { _bitmap.UnlockBits(bd); }
        }
        if (!IsDisposed && !InvokeRequired) Invalidate();
    }
}
