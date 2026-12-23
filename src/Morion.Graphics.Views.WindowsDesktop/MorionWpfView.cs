using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

/// <summary>
/// 零第三方相依 WPF <see cref="FrameworkElement"/> 畫布控制項：透過 <see cref="WriteableBitmap"/> 呈現 Morion 軟硬體 2D 畫面。
/// </summary>
public sealed class MorionWpfView : FrameworkElement, IMorionSurfaceHost, IDisposable
{
    private readonly MorionSurfaceController _controller;
    private WriteableBitmap? _bitmap;
    private byte[] _bgraBuffer = [];
    private Action<FrameCanvas>? _renderCallback;
    private bool _disposed;

    public MorionWpfView()
    {
        _controller = new MorionSurfaceController(this, useHardware: true);
        Unloaded += OnViewUnloaded;
        Loaded += OnViewLoaded;
    }

    /// <summary>控制項觸發 <c>Unloaded</c>（例如切換分頁或移除視圖樹）時是否自動釋放底層 GPU 表面；重新載入或下次繪製時將自動重建。</summary>
    public bool AutoReleaseSurfaceOnUnload { get; set; } = true;

    public event Action<FrameCanvas>? PaintSurface;

    public bool UseHardware
    {
        get => _controller.UseHardware;
        set
        {
            _controller.UseHardware = value;
            InvalidateVisual();
        }
    }

    public Action<FrameCanvas>? RenderCallback
    {
        get => _renderCallback;
        set
        {
            _renderCallback = value;
            InvalidateVisual();
        }
    }

    public int PixelWidth
    {
        get
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            return Math.Max(1, (int)MathF.Ceiling((float)(ActualWidth * dpi.DpiScaleX)));
        }
    }

    public int PixelHeight
    {
        get
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            return Math.Max(1, (int)MathF.Ceiling((float)(ActualHeight * dpi.DpiScaleY)));
        }
    }

    public float DpiScale => (float)VisualTreeHelper.GetDpi(this).DpiScaleX;

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = width * height * 4;
        if (rgbaPixels.Length < needed) return;
        if (_bgraBuffer.Length != needed) _bgraBuffer = new byte[needed];

        // Straight RGBA -> Premultiplied BGRA32 for WPF WriteableBitmap
        for (int i = 0; i < needed; i += 4)
        {
            byte a = rgbaPixels[i + 3];
            _bgraBuffer[i] = (byte)((rgbaPixels[i + 2] * a + 127) / 255);
            _bgraBuffer[i + 1] = (byte)((rgbaPixels[i + 1] * a + 127) / 255);
            _bgraBuffer[i + 2] = (byte)((rgbaPixels[i] * a + 127) / 255);
            _bgraBuffer[i + 3] = a;
        }

        bool recreated = false;
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96.0 * DpiScale, 96.0 * DpiScale, PixelFormats.Pbgra32, null);
            recreated = true;
        }

        Int32Rect rect;
        if (!recreated && dirtyRect.HasValue && !dirtyRect.Value.IsEmpty)
        {
            int rx = Math.Clamp(dirtyRect.Value.Left, 0, width - 1);
            int ry = Math.Clamp(dirtyRect.Value.Top, 0, height - 1);
            int rw = Math.Clamp(dirtyRect.Value.Width, 1, width - rx);
            int rh = Math.Clamp(dirtyRect.Value.Height, 1, height - ry);
            rect = new Int32Rect(rx, ry, rw, rh);
        }
        else
        {
            rect = new Int32Rect(0, 0, width, height);
        }

        int offset = ((rect.Y * width) + rect.X) * 4;
        _bitmap.WritePixels(rect, _bgraBuffer, width * 4, offset);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_disposed || ActualWidth <= 0 || ActualHeight <= 0) return;

        if (_renderCallback is not null || PaintSurface is not null)
        {
            _controller.RenderFrame(canvas =>
            {
                _renderCallback?.Invoke(canvas);
                PaintSurface?.Invoke(canvas);
            });
        }

        if (_bitmap is not null)
        {
            drawingContext.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (!AutoReleaseSurfaceOnUnload || _disposed) return;
        _controller.ReleaseSurface();
        _bgraBuffer = [];
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        InvalidateVisual();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unloaded -= OnViewUnloaded;
        Loaded -= OnViewLoaded;
        _controller.Dispose();
    }
}
