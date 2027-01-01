using System.IO;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using PointF = Morion.Graphics.PointF;
using RectF = Morion.Graphics.RectF;

namespace Morion.Graphics.Views.Maui;

/// <summary>
/// 通用互動式 .NET MAUI 影像檢視控制項：封裝 <see cref="Image"/> 與 <see cref="MorionImageViewportController"/>，
/// 整合縮放手勢、平移手勢、ROI 框選、座標雙向換算與零重複緩衝 BMP32 渲染。
/// </summary>
public sealed class MorionMauiImageViewer : ContentView, IDisposable
{
    private readonly Image _image;
    private readonly PinchGestureRecognizer _pinchRecognizer;
    private readonly PanGestureRecognizer _panRecognizer;
    private readonly MorionImageViewportController _viewport = new();

    private byte[] _imageRgba = [];
    private byte[] _viewportRgba = [];
    private byte[] _bmpBuffer = [];
    private int _viewportWidth;
    private int _viewportHeight;
    private double _pinchLastScale = 1.0;
    private double _panLastTotalX;
    private double _panLastTotalY;
    private ImageSource? _currentImageSource;
    private bool _disposed;

    /// <summary>建立 <see cref="MorionMauiImageViewer"/> 實例。</summary>
    public MorionMauiImageViewer()
    {
        BackgroundColor = Microsoft.Maui.Graphics.Color.FromRgb(24, 24, 28);
        _image = new Image { Aspect = Aspect.Fill };
        _pinchRecognizer = new PinchGestureRecognizer();
        _panRecognizer = new PanGestureRecognizer();
        _pinchRecognizer.PinchUpdated += OnPinchUpdated;
        _panRecognizer.PanUpdated += OnPanUpdated;
        GestureRecognizers.Add(_pinchRecognizer);
        GestureRecognizers.Add(_panRecognizer);
        Content = _image;
    }

    /// <summary>使用者完成 ROI 框選時觸發（座標為來源影像像素空間）。</summary>
    public event Action<RectF>? RoiSelected;

    /// <summary>底層純託管視口狀態控制器。</summary>
    public MorionImageViewportController Viewport => _viewport;

    /// <summary>目前影像寬度（像素）。</summary>
    public int ImageWidth => _viewport.ImageWidth;

    /// <summary>目前影像高度（像素）。</summary>
    public int ImageHeight => _viewport.ImageHeight;

    /// <summary>目前顯示於內嵌 <see cref="Image"/> 之 <see cref="ImageSource"/>。</summary>
    public ImageSource? CurrentImageSource => _currentImageSource;

    /// <summary>是否啟用 ROI 框選模式。</summary>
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

    /// <summary>目前水平平移偏移（視口像素）。</summary>
    public float PanX
    {
        get => _viewport.PanX;
        set { _viewport.PanX = value; RenderViewport(); }
    }

    /// <summary>目前垂直平移偏移（視口像素）。</summary>
    public float PanY
    {
        get => _viewport.PanY;
        set { _viewport.PanY = value; RenderViewport(); }
    }

    /// <summary>顯示 <see cref="RgbaImage"/>。</summary>
    public void DisplayImage(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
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
        if (_disposed || info.Width <= 0 || info.Height <= 0) return;
        int needed = checked(info.Width * info.Height * 4);
        if (_imageRgba.Length != needed) _imageRgba = new byte[needed];
        int srcStride = rowBytes <= 0 ? info.MinimumRowBytes : rowBytes;
        var dstInfo = new PixmapInfo(info.Width, info.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        PixelConverter.Convert(pixels, in info, _imageRgba.AsSpan(0, needed), in dstInfo, srcStride, info.Width * 4);
        _viewport.SetImageSize(info.Width, info.Height);
        RenderViewport();
    }

    /// <summary>清除目前載入影像。</summary>
    public void ClearImage()
    {
        if (_disposed) return;
        _viewport.ClearImage();
        _viewport.ResetView();
        _currentImageSource = null;
        _image.Source = null;
    }

    /// <summary>更新檢視區尺寸（像素）並重新渲染目前影像。</summary>
    public void UpdateViewportSize(double width, double height)
    {
        if (_disposed || !double.IsFinite(width) || !double.IsFinite(height) || !(width > 0.0) || !(height > 0.0))
            return;
        double ceilW = Math.Ceiling(width);
        double ceilH = Math.Ceiling(height);
        if (!double.IsFinite(ceilW) || !double.IsFinite(ceilH)) return;
        _viewportWidth = Math.Max(1, (int)Math.Min(int.MaxValue, ceilW));
        _viewportHeight = Math.Max(1, (int)Math.Min(int.MaxValue, ceilH));
        RenderViewport();
    }

    /// <summary>重設縮放與平移至 Fit-to-View。</summary>
    public void ZoomToFit()
    {
        if (_disposed) return;
        _viewport.ResetView();
        RenderViewport();
    }

    /// <summary>重設檢視狀態至 Fit-to-View。</summary>
    public void ResetView() => ZoomToFit();

    /// <summary>將來源影像像素座標轉換為視口座標。</summary>
    public PointF ImageToViewport(PointF imagePoint) => _viewport.ImageToViewport(imagePoint, _viewportWidth, _viewportHeight);

    /// <summary>將視口座標轉換為來源影像像素座標。</summary>
    public PointF ViewportToImage(PointF viewportPoint) => _viewport.ViewportToImage(viewportPoint, _viewportWidth, _viewportHeight);

    /// <summary>以指定視口錨點套用相對縮放倍率。</summary>
    public void ApplyZoomAt(float zoomMultiplier, float anchorX, float anchorY)
    {
        if (!_disposed && _viewport.ApplyZoomAt(zoomMultiplier, anchorX, anchorY, _viewportWidth, _viewportHeight))
            RenderViewport();
    }

    /// <summary>套用平移位移增量。</summary>
    public void ApplyPanDelta(float deltaX, float deltaY)
    {
        if (!_disposed && _viewport.ApplyPanDelta(deltaX, deltaY))
            RenderViewport();
    }

    /// <summary>開始 ROI 拖曳框選。</summary>
    public void BeginRoiDrag(float x, float y)
    {
        if (!_disposed) _ = _viewport.BeginRoiDrag(x, y);
    }

    /// <summary>更新 ROI 拖曳框選並重繪外框。</summary>
    public void UpdateRoiDrag(float x, float y)
    {
        if (!_disposed && _viewport.UpdateRoiDrag(x, y))
            RenderViewport();
    }

    /// <summary>結束 ROI 拖曳框選；若選區有效則觸發 <see cref="RoiSelected"/>。</summary>
    public void EndRoiDrag(float x, float y)
    {
        if (_disposed) return;
        if (_viewport.EndRoiDrag(x, y, _viewportWidth, _viewportHeight, out RectF roi))
            RoiSelected?.Invoke(roi);
        RenderViewport();
    }

    /// <inheritdoc />
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        UpdateViewportSize(width, height);
    }

    /// <summary>釋放手勢訂閱、影像來源與內部緩衝區（冪等）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pinchRecognizer.PinchUpdated -= OnPinchUpdated;
        _panRecognizer.PanUpdated -= OnPanUpdated;
        GestureRecognizers.Clear();
        RoiSelected = null;
        _viewport.ClearImage();
        _viewportWidth = 0;
        _viewportHeight = 0;
        _currentImageSource = null;
        _image.Source = null;
        Content = null;
        _imageRgba = [];
        _viewportRgba = [];
        _bmpBuffer = [];
    }

    private void OnPinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        if (_disposed) return;
        switch (e.Status)
        {
            case GestureStatus.Started:
                _pinchLastScale = 1.0;
                break;
            case GestureStatus.Running:
                if (double.IsFinite(e.Scale) && e.Scale > 0.0 && _pinchLastScale > 0.0)
                {
                    float step = (float)(e.Scale / _pinchLastScale);
                    _pinchLastScale = e.Scale;
                    float ax = double.IsFinite(e.ScaleOrigin.X) ? (float)(e.ScaleOrigin.X * _viewportWidth) : _viewportWidth * 0.5f;
                    float ay = double.IsFinite(e.ScaleOrigin.Y) ? (float)(e.ScaleOrigin.Y * _viewportHeight) : _viewportHeight * 0.5f;
                    ApplyZoomAt(step, ax, ay);
                }
                break;
            default:
                _pinchLastScale = 1.0;
                break;
        }
    }

    private void OnPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        if (_disposed || _viewport.IsSelectingRoi) return;
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _panLastTotalX = 0.0;
                _panLastTotalY = 0.0;
                break;
            case GestureStatus.Running:
                if (double.IsFinite(e.TotalX) && double.IsFinite(e.TotalY))
                {
                    float dx = (float)(e.TotalX - _panLastTotalX);
                    float dy = (float)(e.TotalY - _panLastTotalY);
                    _panLastTotalX = e.TotalX;
                    _panLastTotalY = e.TotalY;
                    ApplyPanDelta(dx, dy);
                }
                break;
            default:
                _panLastTotalX = 0.0;
                _panLastTotalY = 0.0;
                break;
        }
    }

    private void RenderViewport()
    {
        if (_disposed || _viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0 || _viewportWidth <= 0 || _viewportHeight <= 0)
            return;

        int vw = _viewportWidth, vh = _viewportHeight;
        int pixelBytes = checked(vw * vh * 4);
        int bmpBytesNeeded = MauiImageConverter.GetBmp32ByteCount(vw, vh);

        if (_viewportRgba.Length < pixelBytes) _viewportRgba = new byte[pixelBytes];
        if (_bmpBuffer.Length < bmpBytesNeeded) _bmpBuffer = new byte[bmpBytesNeeded];

        _viewport.RenderViewportInto(_imageRgba, _viewportRgba.AsSpan(0, pixelBytes), vw, vh, isBgra: false);

        if (!MauiImageConverter.TryEncodeBmp32Into(
                _viewportRgba.AsSpan(0, pixelBytes), vw, vh,
                _bmpBuffer.AsSpan(0, bmpBytesNeeded), out int bytesWritten, checked(vw * 4)))
        {
            return;
        }

        byte[] snapshot = GC.AllocateUninitializedArray<byte>(bytesWritten);
        _bmpBuffer.AsSpan(0, bytesWritten).CopyTo(snapshot);
        ImageSource source = ImageSource.FromStream(() => new MemoryStream(snapshot, writable: false));
        _currentImageSource = source;
        _image.Source = source;
    }
}
