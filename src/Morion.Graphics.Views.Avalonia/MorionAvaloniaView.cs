using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;
using AvaloniaAlphaFormat = Avalonia.Platform.AlphaFormat;
using MorionPixelFormat = Morion.Graphics.Imaging.PixelFormat;

namespace Morion.Graphics.Views.Avalonia;

/// <summary>
/// 跨平台零 <c>unsafe</c> Avalonia <see cref="Control"/> 畫布控制項：透過 <see cref="WriteableBitmap"/> 呈現 Morion 軟硬體 2D 畫面與局部放大影像。
/// </summary>
public sealed class MorionAvaloniaView : Control, IMorionSurfaceHost, IDisposable
{
    public static readonly StyledProperty<bool> UseHardwareProperty =
        AvaloniaProperty.Register<MorionAvaloniaView, bool>(nameof(UseHardware), defaultValue: true);

    public static readonly StyledProperty<bool> AutoReleaseSurfaceOnUnloadProperty =
        AvaloniaProperty.Register<MorionAvaloniaView, bool>(nameof(AutoReleaseSurfaceOnUnload), defaultValue: true);

    private readonly MorionSurfaceController _controller;
    private WriteableBitmap? _bitmap;
    private byte[] _bgraBuffer = [];
    private Action<FrameCanvas>? _renderCallback;
    private bool _disposed;

    static MorionAvaloniaView()
    {
        AffectsRender<MorionAvaloniaView>(UseHardwareProperty);
    }

    /// <summary>初始化 <see cref="MorionAvaloniaView"/> 並建立底層 <see cref="MorionSurfaceController"/>。</summary>
    public MorionAvaloniaView()
    {
        _controller = new MorionSurfaceController(this, useHardware: true);
    }

    /// <summary>每幀重繪時觸發之繪圖事件（與 <see cref="RenderCallback"/> 可並存）。</summary>
    public event Action<FrameCanvas>? PaintSurface;

    /// <summary>取得底層統一生命週期控制器。</summary>
    public MorionSurfaceController Controller => _controller;

    /// <summary>取得或設定是否優先使用硬體加速繪圖後端。</summary>
    public bool UseHardware
    {
        get => GetValue(UseHardwareProperty);
        set => SetValue(UseHardwareProperty, value);
    }

    /// <summary>取得或設定控制項自視覺樹卸載時是否自動釋放底層繪圖表面與暫存緩衝。</summary>
    public bool AutoReleaseSurfaceOnUnload
    {
        get => GetValue(AutoReleaseSurfaceOnUnloadProperty);
        set => SetValue(AutoReleaseSurfaceOnUnloadProperty, value);
    }

    /// <summary>取得或設定每幀繪製回呼，設定時自動結束直呈像素保留狀態並請求重繪。</summary>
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

    /// <summary>取得目前畫布實體像素寬度。</summary>
    public int PixelWidth
    {
        get
        {
            if (_disposed || !Dispatcher.UIThread.CheckAccess()) return Math.Max(1, _controller.PresentedWidth);
            if (Bounds.Width <= 0) return Math.Max(1, _controller.PresentedWidth);
            return Math.Max(1, (int)MathF.Ceiling((float)(Bounds.Width * DpiScale)));
        }
    }

    /// <summary>取得目前畫布實體像素高度。</summary>
    public int PixelHeight
    {
        get
        {
            if (_disposed || !Dispatcher.UIThread.CheckAccess()) return Math.Max(1, _controller.PresentedHeight);
            if (Bounds.Height <= 0) return Math.Max(1, _controller.PresentedHeight);
            return Math.Max(1, (int)MathF.Ceiling((float)(Bounds.Height * DpiScale)));
        }
    }

    /// <summary>取得目前視窗所屬之 DPI 縮放倍率。</summary>
    public float DpiScale
    {
        get
        {
            if (_disposed || !Dispatcher.UIThread.CheckAccess()) return 1f;
            TopLevel? topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return 1f;
            float scale = (float)topLevel.RenderScaling;
            return float.IsFinite(scale) ? MathF.Max(0.25f, scale) : 1f;
        }
    }

    /// <summary>取得目前邏輯寬度（DIP）。</summary>
    public float LogicalWidth => _controller.LogicalWidth;

    /// <summary>取得目前邏輯高度（DIP）。</summary>
    public float LogicalHeight => _controller.LogicalHeight;

    /// <summary>取得已呈現之累計幀數。</summary>
    public long FrameCount => _controller.FrameCount;

    /// <summary>取得最近一幀之統計資訊。</summary>
    public GraphicsFrameStats? LastStats => _controller.LastStats;

    /// <summary>取得目前持有之 <see cref="WriteableBitmap"/>（尚未呈現或已釋放時為 <c>null</c>）。</summary>
    public WriteableBitmap? CurrentBitmap => _bitmap;

    /// <summary>標記指定實體像素矩形（或整面）為髒區並請求重繪。</summary>
    public void InvalidateSurface(RectI? dirtyRect = null)
    {
        if (_disposed) return;
        _controller.Invalidate(dirtyRect);
        InvalidateVisual();
    }

    /// <summary>以邏輯座標矩形標記髒區並請求重繪。</summary>
    public void InvalidateLogical(RectF rect)
    {
        if (_disposed) return;
        _controller.InvalidateLogical(rect);
        InvalidateVisual();
    }

    /// <summary>結束直呈像素保留狀態，恢復由 <see cref="PaintSurface"/> / <see cref="RenderCallback"/> 驅動畫面。</summary>
    public void ResumeCanvasRendering()
    {
        if (_disposed) return;
        _controller.ResumeCanvasRendering();
        InvalidateVisual();
    }

    /// <summary>以 RGBA8888 緩衝區呈現完整幀或局部髒矩形至內部 <see cref="WriteableBitmap"/>。</summary>
    public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
    {
        if (_disposed || !Dispatcher.UIThread.CheckAccess() || rgbaPixels is null || width <= 0 || height <= 0) return;

        long neededLong = (long)width * height * 4L;
        if (neededLong <= 0 || neededLong > int.MaxValue || rgbaPixels.Length < neededLong) return;

        int needed = (int)neededLong;
        if (_bgraBuffer.Length != needed) _bgraBuffer = new byte[needed];

        bool recreated = EnsureBitmapSize(width, height);
        RectI region;
        if (!recreated && dirtyRect.HasValue)
        {
            region = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
            if (region.IsEmpty) return;
        }
        else
        {
            region = new RectI(0, 0, width, height);
        }

        PixelConverter.ConvertRgbaToBgraSubRect(
            rgbaPixels,
            _bgraBuffer,
            width,
            height,
            region.Left,
            region.Top,
            region.Width,
            region.Height,
            premultiplyAlpha: true);

        AvaloniaBitmapConverter.CopyBgraRowsToBitmap(_bgraBuffer, width, height, region, _bitmap!);
    }

    /// <summary>透過控制器直接以任意 <see cref="MorionPixelFormat"/> 呈現像素資料。</summary>
    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null)
    {
        if (_disposed) return;
        _controller.PresentPixmap(pixels, in info, rowBytes, dirtyRect);
    }

    /// <summary>透過控制器直接呈現 <see cref="Pixmap"/>。</summary>
    public void DisplayPixmap(Pixmap pm)
    {
        ArgumentNullException.ThrowIfNull(pm);
        if (_disposed) return;
        _controller.PresentPixmap(pm);
    }

    void IMorionSurfaceHost.PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes, RectI? dirtyRect)
    {
        if (_disposed || !Dispatcher.UIThread.CheckAccess()) return;
        if (!PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, isDecode: false, out int srcStride, out _)) return;

        int width = info.Width;
        int height = info.Height;
        long neededLong = (long)width * height * 4L;
        if (neededLong <= 0 || neededLong > int.MaxValue) return;

        int needed = (int)neededLong;
        if (_bgraBuffer.Length != needed) _bgraBuffer = new byte[needed];

        bool recreated = EnsureBitmapSize(width, height);
        var dstInfo = new PixmapInfo(width, height, MorionPixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);
        PixelConverter.Convert(pixels, in info, _bgraBuffer.AsSpan(0, needed), in dstInfo, srcStride, width * 4);

        RectI? region = null;
        if (!recreated && dirtyRect.HasValue)
        {
            RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, width, height));
            if (clamped.IsEmpty) return;
            region = clamped;
        }

        AvaloniaBitmapConverter.CopyBgraRowsToBitmap(_bgraBuffer, width, height, region, _bitmap!);
        InvalidateVisual();
    }

    /// <summary>解碼編碼影像位元組並直接呈現。</summary>
    public bool TryDisplayImage(ReadOnlySpan<byte> encoded, out PixmapInfo info, [NotNullWhen(false)] out string? err) =>
        _controller.TryPresentEncodedImage(encoded, out info, out err);

    /// <summary>解碼並呈現下一幀動畫影像。</summary>
    public bool TryDisplayNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs) =>
        _controller.TryPresentNextAnimationFrame(dec, out delayMs);

    /// <summary>從來源控制器之邏輯座標擷取局部像素並放大呈現。</summary>
    public bool TryPresentLoupeFrom(
        MorionSurfaceController source,
        PointF sourceLogicalPoint,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromLogicalPoint(source, sourceLogicalPoint, _controller, in options, out sample, PixelWidth, PixelHeight);

    /// <summary>從來源控制器之實體像素中心擷取局部像素並放大呈現。</summary>
    public bool TryPresentLoupeFrom(
        MorionSurfaceController source,
        PointI centerPixel,
        in MorionPixelLoupeOptions options,
        out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromController(source, centerPixel, _controller, in options, out sample, PixelWidth, PixelHeight);

    /// <summary>擷取目前畫面之 RGBA8888 快照影像。</summary>
    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? img) =>
        _controller.TryCaptureSnapshot(out img);

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        if (!_controller.IsDirectPixmapActive && (_renderCallback is not null || PaintSurface is not null))
        {
            _controller.RenderFrame(canvas =>
            {
                _renderCallback?.Invoke(canvas);
                PaintSurface?.Invoke(canvas);
            });
        }

        if (_bitmap is not null)
        {
            BitmapInterpolationMode mode = _controller.IsDirectPixmapActive
                ? BitmapInterpolationMode.None
                : BitmapInterpolationMode.LowQuality;
            if (RenderOptions.GetBitmapInterpolationMode(this) != mode)
            {
                RenderOptions.SetBitmapInterpolationMode(this, mode);
            }
            context.DrawImage(_bitmap, new Rect(0, 0, Bounds.Width, Bounds.Height));
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == UseHardwareProperty)
        {
            _controller.UseHardware = change.GetNewValue<bool>();
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        new(
            double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0.0 : availableSize.Height);

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed) return;
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (!AutoReleaseSurfaceOnUnload || _disposed) return;
        _controller.ReleaseSurface();
        _bitmap?.Dispose();
        _bitmap = null;
        _bgraBuffer = [];
    }

    /// <summary>釋放底層 <see cref="WriteableBitmap"/>、暫存緩衝與 <see cref="MorionSurfaceController"/>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap?.Dispose();
        _bitmap = null;
        _bgraBuffer = [];
        _controller.Dispose();
    }

    private bool EnsureBitmapSize(int width, int height)
    {
        if (_bitmap is not null && _bitmap.PixelSize.Width == width && _bitmap.PixelSize.Height == height)
        {
            return false;
        }

        _bitmap?.Dispose();
        double dpi = 96.0 * DpiScale;
        _bitmap = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(dpi, dpi),
            PixelFormats.Bgra8888,
            AvaloniaAlphaFormat.Premul);
        return true;
    }
}
