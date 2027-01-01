using System.Diagnostics.CodeAnalysis;
using System.IO;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Maui;

/// <summary>
/// 零第三方相依之跨平台 .NET MAUI <see cref="ContentView"/> 畫布控制項：透過 BMP32 串流式 <see cref="Microsoft.Maui.Controls.ImageSource"/> 呈現 Morion 軟硬體 2D 畫面與直呈像素影像。
/// </summary>
public sealed class MorionMauiView : ContentView, IMorionSurfaceHost, IDisposable
{
    private readonly MorionSurfaceController _controller;
    private readonly Image _image;
    private Action<FrameCanvas>? _renderCallback;
    private ImageSource? _currentImageSource;
    private int _pixelWidth = 1;
    private int _pixelHeight = 1;
    private int _presentedWidth;
    private int _presentedHeight;
    private float _dpiScale = 1f;
    private bool _disposed;

    /// <summary>建立 <see cref="MorionMauiView"/> 並初始化內嵌影像視圖與繪圖控制器。</summary>
    public MorionMauiView()
    {
        _controller = new MorionSurfaceController(this, useHardware: true);
        _image = new Image { Aspect = Aspect.Fill };
        Content = _image;
    }

    /// <summary>畫布重繪事件。</summary>
    public event Action<FrameCanvas>? PaintSurface;

    /// <summary>底層統一畫布生命週期控制器。</summary>
    public MorionSurfaceController Controller => _controller;

    /// <summary>是否啟用硬體加速繪圖後端。</summary>
    public bool UseHardware
    {
        get => _controller.UseHardware;
        set => _controller.UseHardware = value;
    }

    /// <summary>每幀繪製回呼委派；設定後會恢復畫布繪製模式並於視口就緒時觸發重繪。</summary>
    public Action<FrameCanvas>? RenderCallback
    {
        get => _renderCallback;
        set
        {
            _renderCallback = value;
            if (_disposed)
            {
                return;
            }

            _controller.ResumeCanvasRendering();
            RenderIfReady();
        }
    }

    /// <summary>目前視口實體像素寬度。</summary>
    public int PixelWidth => _disposed ? Math.Max(1, _controller.PresentedWidth) : _pixelWidth;

    /// <summary>目前視口實體像素高度。</summary>
    public int PixelHeight => _disposed ? Math.Max(1, _controller.PresentedHeight) : _pixelHeight;

    /// <summary>目前 DPI 縮放倍率。</summary>
    public float DpiScale => _disposed ? 1f : _dpiScale;

    /// <summary>目前視口邏輯寬度。</summary>
    public float LogicalWidth => _controller.LogicalWidth;

    /// <summary>目前視口邏輯高度。</summary>
    public float LogicalHeight => _controller.LogicalHeight;

    /// <summary>累積已呈現幀數。</summary>
    public long FrameCount => _controller.FrameCount;

    /// <summary>最近一次繪製幀之統計資訊。</summary>
    public GraphicsFrameStats? LastStats => _controller.LastStats;

    /// <summary>目前顯示於內嵌 <see cref="Image"/> 之 <see cref="Microsoft.Maui.Controls.ImageSource"/>。</summary>
    public ImageSource? ImageSource => _currentImageSource;

    /// <summary>更新視口邏輯尺寸與 DPI 縮放倍率並換算實體像素大小。</summary>
    /// <param name="width">視口邏輯寬度（必須為有限正數）。</param>
    /// <param name="height">視口邏輯高度（必須為有限正數）。</param>
    /// <param name="dpiScale">DPI 縮放倍率（非有限值回退為 1，最小值鉗制為 0.25）。</param>
    public void UpdateViewportSize(double width, double height, float dpiScale = 1f)
    {
        if (_disposed || !double.IsFinite(width) || !double.IsFinite(height) || !(width > 0.0) || !(height > 0.0))
        {
            return;
        }

        float scale = float.IsFinite(dpiScale) ? MathF.Max(0.25f, dpiScale) : 1f;
        double scaledW = Math.Ceiling(width * scale);
        double scaledH = Math.Ceiling(height * scale);
        if (!double.IsFinite(scaledW) || !double.IsFinite(scaledH))
        {
            return;
        }

        _dpiScale = scale;
        _pixelWidth = Math.Max(1, (int)Math.Min(int.MaxValue, scaledW));
        _pixelHeight = Math.Max(1, (int)Math.Min(int.MaxValue, scaledH));
    }

    /// <summary>標記指定實體像素矩形（或全畫面）為髒區並觸發重繪。</summary>
    public void InvalidateSurface(RectI? dirtyRect = null)
    {
        if (_disposed)
        {
            return;
        }

        _controller.Invalidate(dirtyRect);
        RenderIfReady();
    }

    /// <summary>標記指定邏輯座標矩形為髒區並觸發重繪。</summary>
    public void InvalidateLogical(RectF rect)
    {
        if (_disposed)
        {
            return;
        }

        _controller.InvalidateLogical(rect);
        RenderIfReady();
    }

    /// <summary>結束直呈像素保留狀態，恢復由 <see cref="PaintSurface"/> / <see cref="RenderCallback"/> 驅動畫面。</summary>
    public void ResumeCanvasRendering()
    {
        if (_disposed)
        {
            return;
        }

        _controller.ResumeCanvasRendering();
        RenderIfReady();
    }

    /// <summary>將 RGBA8888 緩衝區編碼為 BMP32 並更新內嵌 <see cref="Image"/> 來源。</summary>
    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (_disposed || rgbaPixels is null || width <= 0 || height <= 0)
        {
            return;
        }

        if (ShouldSkipEmptyDirtyUpdate(width, height, dirtyRect))
        {
            return;
        }

        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied);
        PresentEncoded(rgbaPixels, in info, rowBytes: 0);
    }

    /// <summary>以指定 <see cref="PixmapInfo"/> 直接呈現像素資料。</summary>
    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null)
    {
        if (_disposed)
        {
            return;
        }

        _controller.PresentPixmap(pixels, in info, rowBytes, dirtyRect);
    }

    /// <summary>直接顯示指定的 <see cref="Pixmap"/>。</summary>
    public void DisplayPixmap(Pixmap pm)
    {
        ArgumentNullException.ThrowIfNull(pm);
        if (_disposed)
        {
            return;
        }

        _controller.PresentPixmap(pm);
    }

    /// <summary>解碼並顯示壓縮影像資料。</summary>
    public bool TryDisplayImage(ReadOnlySpan<byte> encoded, out PixmapInfo info, [NotNullWhen(false)] out string? err)
    {
        if (_disposed)
        {
            info = default;
            err = "VIEW_DISPOSED";
            return false;
        }

        return _controller.TryPresentEncodedImage(encoded, out info, out err);
    }

    /// <summary>讀取並顯示動畫解碼器之下一個影格。</summary>
    public bool TryDisplayNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs)
    {
        ArgumentNullException.ThrowIfNull(dec);
        if (_disposed)
        {
            delayMs = 0;
            return false;
        }

        return _controller.TryPresentNextAnimationFrame(dec, out delayMs);
    }

    /// <summary>從來源控制器之邏輯座標擷取局部像素放大鏡並呈現於此視圖。</summary>
    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointF sourceLogicalPoint, in MorionPixelLoupeOptions options, out MorionLoupeSample sample)
    {
        if (_disposed)
        {
            sample = default;
            return false;
        }

        return MorionPixelLoupe.TryPresentFromLogicalPoint(source, sourceLogicalPoint, _controller, in options, out sample, PixelWidth, PixelHeight);
    }

    /// <summary>從來源控制器之實體像素座標擷取局部像素放大鏡並呈現於此視圖。</summary>
    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointI centerPixel, in MorionPixelLoupeOptions options, out MorionLoupeSample sample)
    {
        if (_disposed)
        {
            sample = default;
            return false;
        }

        return MorionPixelLoupe.TryPresentFromController(source, centerPixel, _controller, in options, out sample, PixelWidth, PixelHeight);
    }

    /// <summary>擷取目前呈現畫面之 <see cref="RgbaImage"/> 快照。</summary>
    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? img)
    {
        if (_disposed)
        {
            img = null;
            return false;
        }

        return _controller.TryCaptureSnapshot(out img);
    }

    void IMorionSurfaceHost.PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes, RectI? dirtyRect)
    {
        if (_disposed || info.Width <= 0 || info.Height <= 0)
        {
            return;
        }

        if (ShouldSkipEmptyDirtyUpdate(info.Width, info.Height, dirtyRect))
        {
            return;
        }

        PresentEncoded(pixels, in info, rowBytes);
    }

    /// <inheritdoc />
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (_disposed || !(width > 0.0) || !(height > 0.0))
        {
            return;
        }

        UpdateViewportSize(width, height, _dpiScale);
        if (!_controller.IsDirectPixmapActive)
        {
            RenderIfReady();
        }
    }

    /// <summary>釋放控制器資源並清除目前影像來源。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _renderCallback = null;
        PaintSurface = null;
        _currentImageSource = null;
        _image.Source = null;
        _presentedWidth = 0;
        _presentedHeight = 0;
        _controller.Dispose();
    }

    private bool ShouldSkipEmptyDirtyUpdate(int width, int height, RectI? dirtyRect)
    {
        if (_currentImageSource is null || _presentedWidth != width || _presentedHeight != height || !dirtyRect.HasValue)
        {
            return false;
        }

        return dirtyRect.Value.Intersect(new RectI(0, 0, width, height)).IsEmpty;
    }

    private void PresentEncoded(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes)
    {
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out _, out _))
        {
            return;
        }

        long totalLong = MauiImageConverter.Bmp32HeaderSize + ((long)info.Width * info.Height * 4L);
        if (totalLong <= MauiImageConverter.Bmp32HeaderSize || totalLong > int.MaxValue)
        {
            return;
        }

        byte[] bmpBytes = GC.AllocateUninitializedArray<byte>((int)totalLong);
        if (!MauiImageConverter.TryEncodePixmapBmp32Into(pixels, in info, bmpBytes, out int bytesWritten, rowBytes))
        {
            return;
        }

        byte[] encoded = bytesWritten == bmpBytes.Length ? bmpBytes : bmpBytes[..bytesWritten];
        ImageSource source = ImageSource.FromStream(() => new MemoryStream(encoded, writable: false));
        _presentedWidth = info.Width;
        _presentedHeight = info.Height;
        _currentImageSource = source;
        _image.Source = source;
    }

    private void RenderIfReady()
    {
        if (_disposed || _pixelWidth <= 0 || _pixelHeight <= 0 || _controller.IsDirectPixmapActive)
        {
            return;
        }

        if (_renderCallback is null && PaintSurface is null)
        {
            return;
        }

        _controller.RenderFrame(canvas =>
        {
            _renderCallback?.Invoke(canvas);
            PaintSurface?.Invoke(canvas);
        });
    }
}
