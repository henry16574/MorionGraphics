using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Rendering;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.Charts.WindowsDesktop;

/// <summary>
/// 互動式 WPF 圖表控制項（零第三方相依）：內建 <see cref="MorionWpfView"/> 並綁定 <see cref="PlotModel"/> 與 <see cref="PlotInteractionController"/>。
/// </summary>
public sealed class MorionWpfChartView : ContentControl, IDisposable
{
    private readonly MorionWpfView _view;
    private readonly PlotInteractionController _interaction;
    private PlotModel _plot;
    private bool _disposed;

    public MorionWpfChartView(PlotModel? plot = null)
    {
        _plot = plot ?? new PlotModel();
        _interaction = new PlotInteractionController(_plot);
        _interaction.ViewChanged += Refresh;

        _view = new MorionWpfView
        {
            RenderCallback = RenderPlot
        };
        Content = _view;

        MouseDown += OnChartMouseDown;
        MouseMove += OnChartMouseMove;
        MouseUp += OnChartMouseUp;
        MouseWheel += OnChartMouseWheel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public PlotModel Plot
    {
        get => _plot;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _plot = value;
            _interaction.SetPlot(value);
            Refresh();
        }
    }

    public PlotInteractionController Interaction => _interaction;
    public PlotStyleColors? StyleOverride { get; set; }
    public bool UseHardware { get => _view.UseHardware; set => _view.UseHardware = value; }

    public void Refresh()
    {
        if (!_disposed) _view.InvalidateVisual();
    }

    private void RenderPlot(FrameCanvas canvas)
    {
        float w = MathF.Max(1f, (float)ActualWidth);
        float h = MathF.Max(1f, (float)ActualHeight);
        PlotCanvasRenderer.Render(ref canvas, _plot, new RectF(0f, 0f, w, h), StyleOverride, _interaction);
    }

    private void OnChartMouseDown(object sender, MouseButtonEventArgs e)
    {
        System.Windows.Point pt = e.GetPosition(this);
        var p = new PointF((float)pt.X, (float)pt.Y);
        if (e.ClickCount >= 2)
        {
            _interaction.OnDoubleClick(p);
            return;
        }
        if (_interaction.OnPointerDown(p, MapButton(e.ChangedButton), MapModifiers()))
            CaptureMouse();
    }

    private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        System.Windows.Point pt = e.GetPosition(this);
        _interaction.OnPointerMove(new PointF((float)pt.X, (float)pt.Y));
    }

    private void OnChartMouseUp(object sender, MouseButtonEventArgs e)
    {
        System.Windows.Point pt = e.GetPosition(this);
        _interaction.OnPointerUp(new PointF((float)pt.X, (float)pt.Y), MapButton(e.ChangedButton));
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void OnChartMouseWheel(object sender, MouseWheelEventArgs e)
    {
        System.Windows.Point pt = e.GetPosition(this);
        if (_interaction.OnWheel(new PointF((float)pt.X, (float)pt.Y), e.Delta)) e.Handled = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        _interaction.ViewChanged -= Refresh;
        _interaction.ViewChanged += Refresh;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _interaction.ViewChanged -= Refresh;

    private static ChartPointerButton MapButton(MouseButton b) => b switch
    {
        MouseButton.Left => ChartPointerButton.Left,
        MouseButton.Right => ChartPointerButton.Right,
        MouseButton.Middle => ChartPointerButton.Middle,
        _ => ChartPointerButton.None
    };

    private static ChartKeyModifiers MapModifiers()
    {
        ChartKeyModifiers m = ChartKeyModifiers.None;
        ModifierKeys k = Keyboard.Modifiers;
        if ((k & ModifierKeys.Shift) != 0) m |= ChartKeyModifiers.Shift;
        if ((k & ModifierKeys.Control) != 0) m |= ChartKeyModifiers.Control;
        if ((k & ModifierKeys.Alt) != 0) m |= ChartKeyModifiers.Alt;
        return m;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _interaction.ViewChanged -= Refresh;
        MouseDown -= OnChartMouseDown;
        MouseMove -= OnChartMouseMove;
        MouseUp -= OnChartMouseUp;
        MouseWheel -= OnChartMouseWheel;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _view.Dispose();
    }
}
