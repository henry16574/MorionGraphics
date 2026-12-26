using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.Native;

public sealed partial class MorionWinUiView
{
    public WinUiSwapChainPanelPresenter Presenter => _presenter;
    public MorionSurfaceController Controller => _controller;
    public bool AutoReleaseSurfaceOnUnload { get; set; } = true;
    public bool UseHardware { get => _controller.UseHardware; set { _controller.UseHardware = value; RenderFrame(); } }
    public Action<FrameCanvas>? RenderCallback { get => _renderCallback; set { _renderCallback = value; _controller.ResumeCanvasRendering(); RenderFrame(); } }
    public float LogicalWidth => _controller.LogicalWidth;
    public float LogicalHeight => _controller.LogicalHeight;
    public long FrameCount => _controller.FrameCount;
    public GraphicsFrameStats? LastStats => _controller.LastStats;
    public bool IsAnimating { get { lock (_loopSync) return _loop?.IsRunning == true; } }

    public event Action<FrameCanvas>? PaintSurface;
    public event Action<FrameCanvas, MorionFrameTick>? TickSurface;
    public event Action<MorionPointerEvent>? PointerPressedLogical;
    public event Action<MorionPointerEvent>? PointerMovedLogical;
    public event Action<MorionPointerEvent>? PointerReleasedLogical;
    public event Action<MorionPointerEvent>? PointerWheelLogical;

    public void NotifySizeChanged(double actualWidth, double actualHeight, bool renderNow = true)
    {
        if (_disposed) return;
        float sx = _presenter.CompositionScaleX;
        float sy = _presenter.CompositionScaleY;
        ComputePixelSize(actualWidth, actualHeight, sx, sy, out int pw, out int ph);
        _presenter.UpdateBounds(pw, ph, sx, sy);
        if (renderNow) RenderFrame();
    }

    public void NotifyCompositionScaleChanged(float scaleX, float scaleY, double actualWidth, double actualHeight, bool renderNow = true)
    {
        if (_disposed) return;
        ComputePixelSize(actualWidth, actualHeight, scaleX, scaleY, out int pw, out int ph);
        _presenter.UpdateBounds(pw, ph, scaleX, scaleY);
        if (renderNow) RenderFrame();
    }
}
