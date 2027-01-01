using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using MorionPixelFormat = Morion.Graphics.Imaging.PixelFormat;
using AvaloniaAlphaFormat = Avalonia.Platform.AlphaFormat;
using PointF = Morion.Graphics.PointF;
using RectF = Morion.Graphics.RectF;

namespace Morion.Graphics.Views.Avalonia;

/// <summary>
/// 通用跨平台互動式 Avalonia 影像檢視控制項：封裝 <see cref="MorionImageViewportController"/> 與 <see cref="WriteableBitmap"/>，
/// 支援滾輪錨點縮放、中鍵／右鍵拖曳平移與左鍵 ROI 框選。
/// </summary>
public sealed class MorionAvaloniaImageViewer : Control, IDisposable
{
    private static readonly Vector DefaultDpi = new(96.0, 96.0);
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(global::Avalonia.Media.Color.FromArgb(255, 24, 24, 28));

    private readonly MorionImageViewportController _viewport = new();
    private WriteableBitmap? _bitmap;
    private byte[] _imageBgra = [];
    private byte[] _viewportBgra = [];
    private bool _isPanning;
    private double _panLastX;
    private double _panLastY;
    private bool _disposed;

    /// <summary>建立 <see cref="MorionAvaloniaImageViewer"/> 實例。</summary>
    public MorionAvaloniaImageViewer()
    {
        Focusable = true;
    }

    /// <summary>使用者完成 ROI 框選時觸發（座標為來源影像像素空間）。</summary>
    public event Action<RectF>? RoiSelected;

    /// <summary>底層純託管視口狀態控制器。</summary>
    public MorionImageViewportController Viewport => _viewport;

    /// <summary>目前持有之視口點陣圖。</summary>
    public WriteableBitmap? CurrentBitmap => _bitmap;

    /// <summary>目前影像寬度（像素）。</summary>
    public int ImageWidth => _viewport.ImageWidth;

    /// <summary>目前影像高度（像素）。</summary>
    public int ImageHeight => _viewport.ImageHeight;

    /// <summary>是否啟用滑鼠左鍵 ROI 框選。</summary>
    public bool EnableRoiSelection
    {
        get => _viewport.EnableRoiSelection;
        set { _viewport.EnableRoiSelection = value; RenderViewport(); }
    }

    /// <summary>允許之最小縮放倍率。</summary>
    public float MinZoom
    {
        get => _viewport.MinZoom;
        set { _viewport.MinZoom = value; RenderViewport(); }
    }

    /// <summary>允許之最大縮放倍率。</summary>
    public float MaxZoom
    {
        get => _viewport.MaxZoom;
        set { _viewport.MaxZoom = value; RenderViewport(); }
    }

    /// <summary>目前相對 Fit-to-View 之縮放倍率。</summary>
    public float ZoomFactor
    {
        get => _viewport.ZoomFactor;
        set { _viewport.ZoomFactor = value; RenderViewport(); }
    }

    /// <summary>目前水平平移偏移量。</summary>
    public float PanX
    {
        get => _viewport.PanX;
        set { _viewport.PanX = value; RenderViewport(); }
    }

    /// <summary>目前垂直平移偏移量。</summary>
    public float PanY
    {
        get => _viewport.PanY;
        set { _viewport.PanY = value; RenderViewport(); }
    }

    /// <summary>將縮放與平移重設為符合視口。</summary>
    public void ZoomToFit() => ResetView();

    /// <summary>重設檢視狀態至 Fit-to-View。</summary>
    public void ResetView()
    {
        _isPanning = false;
        _viewport.ResetView();
        RenderViewport();
    }

    /// <summary>清除目前顯示影像與點陣圖。</summary>
    public void ClearImage()
    {
        _isPanning = false;
        _viewport.ClearImage();
        _bitmap?.Dispose();
        _bitmap = null;
        if (!_disposed && Dispatcher.UIThread.CheckAccess())
            InvalidateVisual();
    }

    /// <summary>顯示 <see cref="RgbaImage"/>。</summary>
    public void DisplayImage(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(image.Width, image.Height, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        DisplayImage(image.RgbaPixels, in info, image.Width * 4);
    }

    /// <summary>顯示 <see cref="Pixmap"/>。</summary>
    public void DisplayImage(Pixmap pixmap)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        DisplayImage(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes);
    }

    /// <summary>顯示任意支援格式之像素資料。</summary>
    public void DisplayImage(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (info.Width <= 0 || info.Height <= 0) return;
        int needed = checked(info.Width * info.Height * 4);
        if (_imageBgra.Length != needed) _imageBgra = new byte[needed];
        int srcStride = rowBytes <= 0 ? info.MinimumRowBytes : rowBytes;
        var dstInfo = new PixmapInfo(info.Width, info.Height, MorionPixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);
        PixelConverter.Convert(pixels, in info, _imageBgra.AsSpan(0, needed), in dstInfo, srcStride, info.Width * 4);
        _viewport.SetImageSize(info.Width, info.Height);
        RenderViewport();
    }

    /// <summary>將來源影像像素座標轉換為視口座標。</summary>
    public PointF ImageToViewport(PointF imagePoint) =>
        TryGetViewportSize(out int vw, out int vh) ? _viewport.ImageToViewport(imagePoint, vw, vh) : default;

    /// <summary>將視口座標轉換為來源影像像素座標。</summary>
    public PointF ViewportToImage(PointF viewportPoint) =>
        TryGetViewportSize(out int vw, out int vh) ? _viewport.ViewportToImage(viewportPoint, vw, vh) : default;

    /// <summary>以指定視口座標為錨點套用滾輪縮放。</summary>
    public void ApplyZoomAt(PointF viewportPoint, float wheelDelta)
    {
        if (!_disposed && TryGetViewportSize(out int vw, out int vh) &&
            _viewport.ApplyWheelZoomAt(wheelDelta, viewportPoint.X, viewportPoint.Y, vw, vh))
        {
            RenderViewport();
        }
    }

    /// <summary>套用平移位移增量。</summary>
    public void ApplyPanDelta(float deltaX, float deltaY)
    {
        if (!_disposed && _viewport.ApplyPanDelta(deltaX, deltaY))
            RenderViewport();
    }

    /// <summary>開始 ROI 框選拖曳。</summary>
    public void BeginRoiDrag(PointF viewportPoint)
    {
        if (!_disposed) _ = _viewport.BeginRoiDrag(viewportPoint.X, viewportPoint.Y);
    }

    /// <summary>更新 ROI 框選拖曳並重繪外框。</summary>
    public void UpdateRoiDrag(PointF viewportPoint)
    {
        if (!_disposed && _viewport.UpdateRoiDrag(viewportPoint.X, viewportPoint.Y))
            RenderViewport();
    }

    /// <summary>結束 ROI 框選拖曳；若選區有效則觸發 <see cref="RoiSelected"/>。</summary>
    public void EndRoiDrag(PointF viewportPoint)
    {
        if (_disposed) return;
        if (TryGetViewportSize(out int vw, out int vh) &&
            _viewport.EndRoiDrag(viewportPoint.X, viewportPoint.Y, vw, vh, out RectF roi))
        {
            RoiSelected?.Invoke(roi);
        }
        RenderViewport();
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var destRect = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (_bitmap is not null)
        {
            if (RenderOptions.GetBitmapInterpolationMode(this) != BitmapInterpolationMode.None)
                RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
            context.DrawImage(_bitmap, destRect);
        }
        else
        {
            context.FillRectangle(BackgroundBrush, destRect);
        }
    }

    /// <summary>釋放內部 <see cref="WriteableBitmap"/> 與可重用緩衝區。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isPanning = false;
        _viewport.ClearImage();
        _bitmap?.Dispose();
        _bitmap = null;
        _imageBgra = [];
        _viewportBgra = [];
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        RenderViewport();
    }

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0 || e.Delta.Y == 0.0) return;
        Point pos = e.GetPosition(this);
        ApplyZoomAt(new PointF((float)pos.X, (float)pos.Y), (float)e.Delta.Y);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_disposed || _viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0) return;
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        Point pos = point.Position;
        if (point.Properties.IsMiddleButtonPressed || point.Properties.IsRightButtonPressed)
        {
            _isPanning = true;
            _panLastX = pos.X;
            _panLastY = pos.Y;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (point.Properties.IsLeftButtonPressed && _viewport.BeginRoiDrag((float)pos.X, (float)pos.Y))
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_disposed) return;
        Point pos = e.GetPosition(this);
        if (_isPanning)
        {
            float dx = (float)(pos.X - _panLastX);
            float dy = (float)(pos.Y - _panLastY);
            _panLastX = pos.X;
            _panLastY = pos.Y;
            ApplyPanDelta(dx, dy);
            e.Handled = true;
            return;
        }
        if (_viewport.IsSelectingRoi)
        {
            UpdateRoiDrag(new PointF((float)pos.X, (float)pos.Y));
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_disposed) return;
        if (_isPanning && e.InitialPressMouseButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = false;
            if (e.Pointer.Captured == this) e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (_viewport.IsSelectingRoi && e.InitialPressMouseButton == MouseButton.Left)
        {
            Point pos = e.GetPosition(this);
            if (e.Pointer.Captured == this) e.Pointer.Capture(null);
            EndRoiDrag(new PointF((float)pos.X, (float)pos.Y));
            e.Handled = true;
        }
    }

    private bool TryGetViewportSize(out int width, out int height)
    {
        double w = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) && Width > 0 ? Width : 0);
        double h = Bounds.Height > 0 ? Bounds.Height : (double.IsFinite(Height) && Height > 0 ? Height : 0);
        width = (int)Math.Round(w);
        height = (int)Math.Round(h);
        return width > 0 && height > 0;
    }

    private void RenderViewport()
    {
        if (_disposed || _viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0 || !Dispatcher.UIThread.CheckAccess())
            return;
        if (!TryGetViewportSize(out int vw, out int vh)) return;

        int need = checked(vw * vh * 4);
        if (_viewportBgra.Length < need) _viewportBgra = new byte[need];
        _viewport.RenderViewportInto(_imageBgra, _viewportBgra.AsSpan(0, need), vw, vh, isBgra: true);

        if (_bitmap is null || _bitmap.PixelSize.Width != vw || _bitmap.PixelSize.Height != vh)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(vw, vh), DefaultDpi, PixelFormats.Bgra8888, AvaloniaAlphaFormat.Premul);
        }
        AvaloniaBitmapConverter.CopyBgraRowsToBitmap(_viewportBgra, vw, vh, dirtyRect: null, _bitmap);
        InvalidateVisual();
    }
}
