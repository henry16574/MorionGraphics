using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

/// <summary>
/// 零第三方相依 WPF <see cref="FrameworkElement"/> 畫布控制項：透過 <see cref="WriteableBitmap"/> 呈現 Morion 軟硬體 2D 畫面與局部放大影像。
/// </summary>
public sealed partial class MorionWpfView : FrameworkElement, IMorionSurfaceHost, IDisposable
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
        Dispatcher.ShutdownStarted += OnDispatcherShutdownStarted;
    }

    /// <summary>控制項觸發 <c>Unloaded</c>（例如切換分頁或移除視圖樹）時是否自動釋放底層 GPU 表面；重新載入或下次繪製時將自動重建。</summary>
    public bool AutoReleaseSurfaceOnUnload { get => (bool)GetValue(AutoReleaseSurfaceOnUnloadProperty); set => SetValue(AutoReleaseSurfaceOnUnloadProperty, value); }

    public event Action<FrameCanvas>? PaintSurface;

    public bool UseHardware { get => (bool)GetValue(UseHardwareProperty); set => SetValue(UseHardwareProperty, value); }

    public Action<FrameCanvas>? RenderCallback
    {
        get => _renderCallback;
        set
        {
            _renderCallback = value;
            _controller.ResumeCanvasRendering();
            InvalidateVisual();
        }
    }

    public int PixelWidth
    {
        get
        {
            if (_disposed || !CheckAccess()) return Math.Max(1, _controller.PresentedWidth);
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            return Math.Max(1, (int)MathF.Ceiling((float)(ActualWidth * dpi.DpiScaleX)));
        }
    }

    public int PixelHeight
    {
        get
        {
            if (_disposed || !CheckAccess()) return Math.Max(1, _controller.PresentedHeight);
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            return Math.Max(1, (int)MathF.Ceiling((float)(ActualHeight * dpi.DpiScaleY)));
        }
    }

    public float DpiScale
    {
        get
        {
            if (_disposed || !CheckAccess()) return 1f;
            float s = (float)VisualTreeHelper.GetDpi(this).DpiScaleX;
            return float.IsFinite(s) ? MathF.Max(0.25f, s) : 1f;
        }
    }

    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (_disposed || !CheckAccess() || rgbaPixels is null || width <= 0 || height <= 0) return;

        int needed = checked(width * height * 4);
        if (rgbaPixels.Length < needed) return;
        if (_bgraBuffer.Length != needed) _bgraBuffer = new byte[needed];

        bool recreated = false;
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96.0 * DpiScale, 96.0 * DpiScale, PixelFormats.Pbgra32, null);
            recreated = true;
        }

        Int32Rect rect;
        if (!recreated && dirtyRect.HasValue)
        {
            RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
            if (clamped.IsEmpty) return;
            rect = new Int32Rect(clamped.Left, clamped.Top, clamped.Width, clamped.Height);
        }
        else
        {
            rect = new Int32Rect(0, 0, width, height);
        }

        int rowBytes = width * 4;
        Imaging.PixelConverter.ConvertRgbaToBgraSubRect(rgbaPixels, _bgraBuffer, width, height, rect.X, rect.Y, rect.Width, rect.Height, premultiplyAlpha: true);

        int offset = ((rect.Y * width) + rect.X) * 4;
        _bitmap.WritePixels(rect, _bgraBuffer, rowBytes, offset);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_disposed || ActualWidth <= 0 || ActualHeight <= 0) return;

        drawingContext.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        bool preserveDirect = _controller.IsDirectPixmapActive && !IsAnimating;
        if (!preserveDirect && (_renderCallback is not null || PaintSurface is not null || HasTickSubscribers))
        {
            _controller.RenderFrame(canvas => { InvokeTickFrame(canvas); _renderCallback?.Invoke(canvas); PaintSurface?.Invoke(canvas); });
        }
        if (_bitmap is not null)
        {
            RenderOptions.SetBitmapScalingMode(this, _controller.IsDirectPixmapActive ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Linear);
            drawingContext.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        DetachAnimationHook();
        if (!AutoReleaseSurfaceOnUnload || _disposed) return;
        _controller.ReleaseSurface(); _bgraBuffer = [];
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        SyncAnimationHook();
        InvalidateVisual();
    }

    private void OnDispatcherShutdownStarted(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachAnimationHook();
        Unloaded -= OnViewUnloaded;
        Loaded -= OnViewLoaded;
        Dispatcher.ShutdownStarted -= OnDispatcherShutdownStarted;
        _bitmap = null;
        _bgraBuffer = [];
        _controller.Dispose();
    }
}
