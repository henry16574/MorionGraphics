using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

public sealed partial class MorionWinUiView
{
    public bool NotifyLoaded(bool renderNow = true)
    {
        if (_disposed) return false;
        bool ok = _presenter.IsSwapChainAttached || _presenter.TryRebindSwapChain();
        if (ok && renderNow) RenderFrame();
        return ok;
    }

    public void NotifyUnloaded()
    {
        if (_disposed || !AutoReleaseSurfaceOnUnload) return;
        _controller.ReleaseSurface();
    }

    public void InvalidateSurface(RectI? dirty = null, bool renderNow = true)
    {
        if (_disposed) return;
        _controller.Invalidate(dirty);
        if (renderNow) RenderFrame();
    }

    public void InvalidateLogical(RectF rect, bool renderNow = true)
    {
        if (_disposed) return;
        _controller.InvalidateLogical(rect);
        if (renderNow) RenderFrame();
    }

    public void ResumeCanvasRendering(bool renderNow = true)
    {
        if (_disposed) return;
        _controller.ResumeCanvasRendering();
        if (renderNow) RenderFrame();
    }

    public void RenderFrame()
    {
        if (_disposed || !_presenter.IsSwapChainAttached) return;
        if (_controller.IsDirectPixmapActive && !IsAnimating) return;
        if (_renderCallback is null && PaintSurface is null && TickSurface is null) return;
        _controller.RenderFrame(c =>
        {
            if (TickSurface is not null)
            {
                long now = Stopwatch.GetTimestamp();
                TimeSpan dt = _animLastTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animLastTicks, now);
                TimeSpan el = _animStartTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animStartTicks, now);
                _animLastTicks = now;
                TickSurface(c, new MorionFrameTick(el, dt, _controller.FrameCount));
            }
            _renderCallback?.Invoke(c);
            PaintSurface?.Invoke(c);
        });
    }

    public void StartAnimation(double targetFps = 60.0, Func<Action, Task>? uiDispatcher = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _controller.ResumeCanvasRendering();
        _animStartTicks = _animLastTicks = Stopwatch.GetTimestamp();
        MorionRenderLoop newLoop;
        MorionRenderLoop? oldLoop;
        lock (_loopSync)
        {
            oldLoop = _loop;
            newLoop = new MorionRenderLoop(_controller, targetFps, uiDispatcher);
            _loop = newLoop;
        }
        oldLoop?.Stop();
        newLoop.Start((c, el) =>
        {
            long now = Stopwatch.GetTimestamp();
            TimeSpan dt = _animLastTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animLastTicks, now);
            _animLastTicks = now;
            TickSurface?.Invoke(c, new MorionFrameTick(el, dt, _controller.FrameCount));
            _renderCallback?.Invoke(c);
            PaintSurface?.Invoke(c);
        });
    }

    public async ValueTask StopAnimationAsync()
    {
        MorionRenderLoop? loop;
        lock (_loopSync)
        {
            loop = _loop;
            _loop = null;
        }
        if (loop is not null)
            await loop.DisposeAsync().ConfigureAwait(false);
    }

    public void PresentPixmap(ReadOnlySpan<byte> px, in PixmapInfo info, int rowBytes = 0, RectI? dirty = null) =>
        _controller.PresentPixmap(px, in info, rowBytes, dirty);

    public void DisplayPixmap(Pixmap pm) => _controller.PresentPixmap(pm);

    public bool TryDisplayImage(ReadOnlySpan<byte> enc, out PixmapInfo info, [NotNullWhen(false)] out string? err) =>
        _controller.TryPresentEncodedImage(enc, out info, out err);

    public bool TryDisplayNextAnimationFrame(IAnimatedImageDecoder dec, out int delayMs) =>
        _controller.TryPresentNextAnimationFrame(dec, out delayMs);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointF sourceLogicalPoint, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromLogicalPoint(source, sourceLogicalPoint, _controller, in options, out sample, _presenter.PixelWidth, _presenter.PixelHeight);

    public bool TryPresentLoupeFrom(MorionSurfaceController source, PointI centerPixel, in MorionPixelLoupeOptions options, out MorionLoupeSample sample) =>
        MorionPixelLoupe.TryPresentFromController(source, centerPixel, _controller, in options, out sample, _presenter.PixelWidth, _presenter.PixelHeight);

    public bool TryCaptureSnapshot([NotNullWhen(true)] out RgbaImage? img) => _controller.TryCaptureSnapshot(out img);

    public MorionPointerEvent CreatePointerEvent(float dipX, float dipY, MorionPointerButtons buttons, MorionKeyModifiers mods = MorionKeyModifiers.None, int wheel = 0)
    {
        float sx = _presenter.CompositionScaleX, sy = _presenter.CompositionScaleY;
        return new MorionPointerEvent(new PointF(dipX, dipY), new PointF(dipX * sx, dipY * sy), sx, buttons, mods, wheel);
    }

    public void RaisePointerPressed(float dipX, float dipY, MorionPointerButtons b, MorionKeyModifiers m = 0) =>
        PointerPressedLogical?.Invoke(CreatePointerEvent(dipX, dipY, b, m));

    public void RaisePointerMoved(float dipX, float dipY, MorionPointerButtons b, MorionKeyModifiers m = 0) =>
        PointerMovedLogical?.Invoke(CreatePointerEvent(dipX, dipY, b, m));

    public void RaisePointerReleased(float dipX, float dipY, MorionPointerButtons b, MorionKeyModifiers m = 0) =>
        PointerReleasedLogical?.Invoke(CreatePointerEvent(dipX, dipY, b, m));

    public void RaisePointerWheel(float dipX, float dipY, int delta, MorionPointerButtons b = 0, MorionKeyModifiers m = 0) =>
        PointerWheelLogical?.Invoke(CreatePointerEvent(dipX, dipY, b, m, delta));

    private static void ComputePixelSize(double aw, double ah, float sx, float sy, out int pw, out int ph)
    {
        pw = Math.Max(1, (int)MathF.Ceiling((float)Math.Max(1.0, aw) * MathF.Max(0.25f, sx)));
        ph = Math.Max(1, (int)MathF.Ceiling((float)Math.Max(1.0, ah) * MathF.Max(0.25f, sy)));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MorionRenderLoop? loop;
        lock (_loopSync)
        {
            loop = _loop;
            _loop = null;
        }
        loop?.Stop();
        _controller.Dispose();
        _presenter.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        MorionRenderLoop? loop;
        lock (_loopSync)
        {
            loop = _loop;
            _loop = null;
        }
        if (loop is not null)
            await loop.DisposeAsync().ConfigureAwait(false);
        _controller.Dispose();
        _presenter.Dispose();
    }
}
