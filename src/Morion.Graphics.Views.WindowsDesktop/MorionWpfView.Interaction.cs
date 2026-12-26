using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

public sealed partial class MorionWpfView
{
    public static readonly DependencyProperty UseHardwareProperty = DependencyProperty.Register(
        nameof(UseHardware), typeof(bool), typeof(MorionWpfView),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnUseHwChanged));

    public static readonly DependencyProperty AutoReleaseSurfaceOnUnloadProperty = DependencyProperty.Register(
        nameof(AutoReleaseSurfaceOnUnload), typeof(bool), typeof(MorionWpfView), new PropertyMetadata(true));

    public static readonly DependencyProperty IsAnimatingProperty = DependencyProperty.Register(
        nameof(IsAnimating), typeof(bool), typeof(MorionWpfView), new PropertyMetadata(false, OnAnimChanged));

    public static readonly DependencyProperty TargetFpsProperty = DependencyProperty.Register(
        nameof(TargetFps), typeof(double), typeof(MorionWpfView), new PropertyMetadata(60.0));

    private static void OnUseHwChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MorionWpfView v) v._controller.UseHardware = (bool)e.NewValue;
    }

    private static void OnAnimChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MorionWpfView v)
        {
            if ((bool)e.NewValue) v._controller.ResumeCanvasRendering();
            v.SyncAnimationHook();
        }
    }

    public MorionSurfaceController Controller => _controller;
    public float LogicalWidth => _controller.LogicalWidth;
    public float LogicalHeight => _controller.LogicalHeight;
    public long FrameCount => _controller.FrameCount;
    public GraphicsFrameStats? LastStats => _controller.LastStats;
    public bool IsAnimating { get => (bool)GetValue(IsAnimatingProperty); set => SetValue(IsAnimatingProperty, value); }
    public double TargetFps { get => (double)GetValue(TargetFpsProperty); set => SetValue(TargetFpsProperty, value); }

    public void InvalidateSurface(RectI? dirtyRect = null) { _controller.Invalidate(dirtyRect); InvalidateVisual(); }
    public void InvalidateLogical(RectF rect) { _controller.InvalidateLogical(rect); InvalidateVisual(); }
    public void ResumeCanvasRendering() { _controller.ResumeCanvasRendering(); InvalidateVisual(); }

    public void PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0, RectI? dirtyRect = null) =>
        _controller.PresentPixmap(pixels, in info, rowBytes, dirtyRect);

    public void DisplayPixmap(Pixmap pm) => _controller.PresentPixmap(pm);

    public bool TryDisplayImage(ReadOnlySpan<byte> encoded, out PixmapInfo info, [NotNullWhen(false)] out string? err) =>
        _controller.TryPresentEncodedImage(encoded, out info, out err);

    public bool TryDisplayNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs) =>
        _controller.TryPresentNextAnimationFrame(dec, out delayMs);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointF sourceLogicalPoint, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromLogicalPoint(source, sourceLogicalPoint, _controller, in options, out sample, PixelWidth, PixelHeight);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointI centerPixel, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromController(source, centerPixel, _controller, in options, out sample, PixelWidth, PixelHeight);

    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? img) => _controller.TryCaptureSnapshot(out img);

    void IMorionSurfaceHost.PresentPixmap(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes, RectI? dirtyRect)
    {
        if (_disposed || !CheckAccess() || !PixelConverter.TryValidateSpan(in info, rowBytes, pixels.Length, false, out int sStr, out _)) return;
        int w = info.Width, h = info.Height, need = checked(w * h * 4);
        if (_bgraBuffer.Length != need) _bgraBuffer = new byte[need];
        bool recreated = false;
        if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96.0 * DpiScale, 96.0 * DpiScale, PixelFormats.Pbgra32, null);
            recreated = true;
        }
        var dInfo = new PixmapInfo(w, h, Morion.Graphics.Imaging.PixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);
        PixelConverter.Convert(pixels, in info, _bgraBuffer.AsSpan(0, need), in dInfo, sStr, w * 4);
        Int32Rect rect = new(0, 0, w, h);
        if (!recreated && dirtyRect.HasValue)
        {
            RectI clamped = dirtyRect.Value.Intersect(new RectI(0, 0, w, h));
            if (clamped.IsEmpty) return;
            rect = new Int32Rect(clamped.Left, clamped.Top, clamped.Width, clamped.Height);
        }
        int offset = ((rect.Y * w) + rect.X) * 4;
        _bitmap.WritePixels(rect, _bgraBuffer, w * 4, offset);
        InvalidateVisual();
    }

    private bool _animHooked;
    private long _animStartTicks, _animLastTicks, _lastRenderRequestTicks;
    public event Action<FrameCanvas, MorionFrameTick>? TickSurface;
    private bool HasTickSubscribers => TickSurface is not null;

    private void SyncAnimationHook()
    {
        if (IsLoaded && IsAnimating && !_disposed)
        {
            if (!_animHooked)
            {
                _animStartTicks = _animLastTicks = _lastRenderRequestTicks = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnCompositionRendering;
                _animHooked = true;
            }
        }
        else
        {
            DetachAnimationHook();
        }
    }

    private void DetachAnimationHook()
    {
        if (_animHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _animHooked = false;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed || !IsAnimating) return;
        double fps = TargetFps;
        long now = Stopwatch.GetTimestamp();
        if (double.IsFinite(fps) && fps > 0 && Stopwatch.GetElapsedTime(_lastRenderRequestTicks, now).TotalSeconds < (0.95 / fps)) return;
        _lastRenderRequestTicks = now;
        InvalidateVisual();
    }

    private void InvokeTickFrame(FrameCanvas c)
    {
        if (TickSurface is null) return;
        long now = Stopwatch.GetTimestamp();
        TimeSpan dt = _animLastTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animLastTicks, now);
        TimeSpan el = _animStartTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animStartTicks, now);
        _animLastTicks = now;
        TickSurface(c, new MorionFrameTick(el, dt, _controller.FrameCount));
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0.0 : availableSize.Height);
}
