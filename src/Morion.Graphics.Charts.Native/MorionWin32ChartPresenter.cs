using System.Runtime.Versioning;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Rendering;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Charts.Native;

/// <summary>
/// Win32 HWND 原生視窗圖表呈現器（NativeAOT 相容、零第三方相依）：
/// 整合 <see cref="Win32HwndSurfacePresenter"/>、<see cref="MorionSurfaceController"/>、<see cref="PlotModel"/> 與 <see cref="PlotInteractionController"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MorionWin32ChartPresenter : IDisposable
{
    private readonly IMorionSurfaceHost _host;
    private readonly MorionSurfaceController _controller;
    private readonly PlotModel _plot;
    private readonly PlotInteractionController _interaction;
    private bool _disposed;

    public MorionWin32ChartPresenter(nint hwnd, int pixelWidth, int pixelHeight, PlotModel? plot = null, float dpiScale = 1f, bool useHardware = false)
        : this(new Win32HwndSurfacePresenter(hwnd, pixelWidth, pixelHeight, dpiScale), plot, useHardware)
    {
    }

    internal MorionWin32ChartPresenter(IMorionSurfaceHost host, PlotModel? plot = null, bool useHardware = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _controller = new MorionSurfaceController(host, useHardware);
        _plot = plot ?? new PlotModel();
        _interaction = new PlotInteractionController(_plot);
    }

    public PlotModel Plot => _plot;
    public PlotInteractionController Interaction => _interaction;
    public MorionSurfaceController Controller => _controller;
    public PlotStyleColors? StyleOverride { get; set; }

    public void Resize(int pixelWidth, int pixelHeight, float dpiScale = 1f)
    {
        if (_host is Win32HwndSurfacePresenter win32) win32.UpdateBounds(pixelWidth, pixelHeight, dpiScale);
        _controller.Invalidate();
    }

    public void RenderFrame()
    {
        if (_disposed) return;
        _controller.RenderFrame(canvas =>
        {
            float w = MathF.Max(1f, _controller.LogicalWidth);
            float h = MathF.Max(1f, _controller.LogicalHeight);
            PlotCanvasRenderer.Render(ref canvas, _plot, new RectF(0f, 0f, w, h), StyleOverride, _interaction);
        });
    }

    public void HandlePointerDown(float logicalX, float logicalY, ChartPointerButton button, ChartKeyModifiers modifiers = ChartKeyModifiers.None)
        => _interaction.OnPointerDown(new PointF(logicalX, logicalY), button, modifiers);

    public void HandlePointerMove(float logicalX, float logicalY)
        => _interaction.OnPointerMove(new PointF(logicalX, logicalY));

    public void HandlePointerUp(float logicalX, float logicalY, ChartPointerButton button)
        => _interaction.OnPointerUp(new PointF(logicalX, logicalY), button);

    public void HandleWheel(float logicalX, float logicalY, float delta)
        => _interaction.OnWheel(new PointF(logicalX, logicalY), delta);

    public void HandleDoubleClick(float logicalX, float logicalY)
        => _interaction.OnDoubleClick(new PointF(logicalX, logicalY));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.Dispose();
    }
}
