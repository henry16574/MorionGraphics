using System.Runtime.Versioning;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Rendering;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Charts.Native;

/// <summary>
/// WinUI 3 <c>SwapChainPanel</c> 互動式圖表視圖控制器（Zero-reflection、NativeAOT 相容）：
/// 將 <see cref="PlotModel"/> 與 <see cref="PlotInteractionController"/> 綁定至 <see cref="MorionWinUiView"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MorionWinUiChartView : IDisposable, IAsyncDisposable
{
    private readonly MorionWinUiView _view;
    private PlotModel _plot;
    private readonly PlotInteractionController _interaction;
    private bool _disposed;

    public MorionWinUiChartView(MorionWinUiView view, PlotModel? plot = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        _view = view;
        _plot = plot ?? new PlotModel();
        _interaction = new PlotInteractionController(_plot);
        _interaction.ViewChanged += OnInteractionChanged;
        _view.PointerPressedLogical += OnPointerPressed;
        _view.PointerMovedLogical += OnPointerMoved;
        _view.PointerReleasedLogical += OnPointerReleased;
        _view.PointerWheelLogical += OnPointerWheel;
        _view.RenderCallback = RenderPlot;
    }

    public MorionWinUiView View => _view;
    public PlotModel Plot { get => _plot; set { ArgumentNullException.ThrowIfNull(value); _plot = value; _interaction.SetPlot(value); Refresh(); } }
    public PlotInteractionController Interaction => _interaction;
    public PlotStyleColors? StyleOverride { get; set; }

    public static MorionWinUiChartView FromHandle(
        nint swapChainPanelUnknown,
        double actualWidth,
        double actualHeight,
        PlotModel? plot = null,
        float scaleX = 1f,
        float scaleY = 1f,
        bool useHardware = true)
    {
        MorionWinUiView view = MorionWinUiView.FromHandle(swapChainPanelUnknown, actualWidth, actualHeight, scaleX, scaleY, useHardware);
        return new MorionWinUiChartView(view, plot);
    }

    public void Refresh()
    {
        if (!_disposed) _view.InvalidateSurface(renderNow: true);
    }

    private void RenderPlot(FrameCanvas canvas)
    {
        if (_disposed) return;
        float w = MathF.Max(1f, _view.LogicalWidth);
        float h = MathF.Max(1f, _view.LogicalHeight);
        PlotCanvasRenderer.Render(ref canvas, _plot, new RectF(0f, 0f, w, h), StyleOverride, _interaction);
    }

    private void OnInteractionChanged()
    {
        if (!_disposed) _view.InvalidateSurface(renderNow: true);
    }

    private void OnPointerPressed(MorionPointerEvent e) => _interaction.OnPointerDown(e.LogicalPosition, MapButtons(e.Buttons), MapModifiers(e.Modifiers));
    private void OnPointerMoved(MorionPointerEvent e) => _interaction.OnPointerMove(e.LogicalPosition);
    private void OnPointerReleased(MorionPointerEvent e) => _interaction.OnPointerUp(e.LogicalPosition, MapButtons(e.Buttons));
    private void OnPointerWheel(MorionPointerEvent e) => _interaction.OnWheel(e.LogicalPosition, e.WheelDelta);

    internal static ChartPointerButton MapButtons(MorionPointerButtons b)
    {
        ChartPointerButton result = ChartPointerButton.None;
        if ((b & MorionPointerButtons.Left) != 0) result |= ChartPointerButton.Left;
        if ((b & MorionPointerButtons.Right) != 0) result |= ChartPointerButton.Right;
        if ((b & MorionPointerButtons.Middle) != 0) result |= ChartPointerButton.Middle;
        return result;
    }

    internal static ChartKeyModifiers MapModifiers(MorionKeyModifiers m)
    {
        ChartKeyModifiers result = ChartKeyModifiers.None;
        if ((m & MorionKeyModifiers.Shift) != 0) result |= ChartKeyModifiers.Shift;
        if ((m & MorionKeyModifiers.Control) != 0) result |= ChartKeyModifiers.Control;
        if ((m & MorionKeyModifiers.Alt) != 0) result |= ChartKeyModifiers.Alt;
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _interaction.ViewChanged -= OnInteractionChanged;
        _view.PointerPressedLogical -= OnPointerPressed;
        _view.PointerMovedLogical -= OnPointerMoved;
        _view.PointerReleasedLogical -= OnPointerReleased;
        _view.PointerWheelLogical -= OnPointerWheel;
        _view.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _interaction.ViewChanged -= OnInteractionChanged;
        _view.PointerPressedLogical -= OnPointerPressed;
        _view.PointerMovedLogical -= OnPointerMoved;
        _view.PointerReleasedLogical -= OnPointerReleased;
        _view.PointerWheelLogical -= OnPointerWheel;
        await _view.DisposeAsync().ConfigureAwait(false);
    }
}
