using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

/// <summary>
/// 零第三方相依 Windows Forms <see cref="Control"/> 畫布控制項：透過 <see cref="Bitmap"/> + <see cref="BitmapData"/> 零 Unsafe 呈現 2D 畫面與局部放大影像。
/// </summary>
public sealed partial class MorionWinFormsView : Control, IMorionSurfaceHost
{
    private readonly Lock _bitmapSync = new();
    private readonly MorionSurfaceController _controller;
    private Bitmap? _bitmap;
    private byte[] _bgraBuffer = [];
    private Action<FrameCanvas>? _renderCallback;

    public MorionWinFormsView()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        _controller = new MorionSurfaceController(this, useHardware: true);
    }

    public event Action<FrameCanvas>? PaintSurface;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseHardware
    {
        get => _controller.UseHardware;
        set
        {
            _controller.UseHardware = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Action<FrameCanvas>? RenderCallback
    {
        get => _renderCallback;
        set
        {
            _renderCallback = value;
            _controller.ResumeCanvasRendering();
            Invalidate();
        }
    }

    public int PixelWidth => Math.Max(1, ClientSize.Width);
    public int PixelHeight => Math.Max(1, ClientSize.Height);
    public float DpiScale => DeviceDpi / 96f;

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (IsDisposed || InvokeRequired || rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = checked(width * height * 4);
        if (rgbaPixels.Length < needed) return;

        lock (_bitmapSync)
        {
            if (IsDisposed) return;
            if (_bgraBuffer.Length != needed) _bgraBuffer = new byte[needed];

            bool recreated = false;
            if (_bitmap is null || _bitmap.Width != width || _bitmap.Height != height)
            {
                _bitmap?.Dispose();
                _bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                float dpi = MathF.Max(96f, DeviceDpi);
                _bitmap.SetResolution(dpi, dpi);
                recreated = true;
            }

            int rx = 0, ry = 0, rw = width, rh = height;
            if (!recreated && dirtyRect.HasValue)
            {
                RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
                if (clamped.IsEmpty) return;
                rx = clamped.Left;
                ry = clamped.Top;
                rw = clamped.Width;
                rh = clamped.Height;
            }

            int rowBytes = width * 4;
            Imaging.PixelConverter.ConvertRgbaToBgraSubRect(rgbaPixels, _bgraBuffer, width, height, rx, ry, rw, rh, premultiplyAlpha: false);

            var lockRect = new Rectangle(rx, ry, rw, rh);
            BitmapData bd = _bitmap.LockBits(lockRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int copyBytes = rw * 4;
                if (rx == 0 && rw == width && bd.Stride == rowBytes)
                {
                    Marshal.Copy(_bgraBuffer, ry * rowBytes, bd.Scan0, copyBytes * rh);
                }
                else
                {
                    for (int y = 0; y < rh; y++)
                    {
                        Marshal.Copy(_bgraBuffer, ((ry + y) * rowBytes) + (rx * 4), bd.Scan0 + (y * bd.Stride), copyBytes);
                    }
                }
            }
            finally
            {
                _bitmap.UnlockBits(bd);
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (IsDisposed || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

        bool preserveDirect = _controller.IsDirectPixmapActive && !IsAnimating;
        if (!preserveDirect && (_renderCallback is not null || PaintSurface is not null || HasTickSubscribers))
            _controller.RenderFrame(c => { InvokeTickFrame(c); _renderCallback?.Invoke(c); PaintSurface?.Invoke(c); });

        lock (_bitmapSync)
        {
            if (_bitmap is not null)
            {
                if (_controller.IsDirectPixmapActive)
                {
                    e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                    e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                }
                e.Graphics.DrawImage(_bitmap, 0, 0, ClientSize.Width, ClientSize.Height);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopAndDisposeTimer();
            lock (_bitmapSync)
            {
                _bitmap?.Dispose();
                _bitmap = null;
                _bgraBuffer = [];
            }
            _controller.Dispose();
        }
        base.Dispose(disposing);
    }
}
