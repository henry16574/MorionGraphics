using System.ComponentModel;
using System.Windows.Forms;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Rendering;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.Charts.WindowsDesktop;

/// <summary>
/// 互動式 Windows Forms 圖表控制項（零第三方相依）：內建 <see cref="MorionWinFormsView"/> 並綁定 <see cref="PlotModel"/> 與 <see cref="PlotInteractionController"/>。
/// </summary>
public sealed class MorionWinFormsChartView : UserControl
{
    private readonly MorionWinFormsView _view;
    private readonly PlotInteractionController _interaction;
    private PlotModel _plot;

    public MorionWinFormsChartView(PlotModel? plot = null)
    {
        _plot = plot ?? new PlotModel();
        _interaction = new PlotInteractionController(_plot);
        _interaction.ViewChanged += RefreshChart;

        _view = new MorionWinFormsView
        {
            Dock = DockStyle.Fill,
            RenderCallback = RenderPlot
        };
        Controls.Add(_view);

        _view.MouseDown += OnChartMouseDown;
        _view.MouseMove += OnChartMouseMove;
        _view.MouseUp += OnChartMouseUp;
        _view.MouseDoubleClick += OnChartMouseDoubleClick;
        _view.MouseWheel += OnChartMouseWheel;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public PlotModel Plot
    {
        get => _plot;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _plot = value;
            _interaction.SetPlot(value);
            RefreshChart();
        }
    }

    [Browsable(false)]
    public PlotInteractionController Interaction => _interaction;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public PlotStyleColors? StyleOverride { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseHardware { get => _view.UseHardware; set => _view.UseHardware = value; }

    public void RefreshChart()
    {
        if (!IsDisposed) _view.Invalidate();
    }

    private void RenderPlot(FrameCanvas canvas)
    {
        float dpi = MathF.Max(0.25f, DeviceDpi / 96f);
        float w = MathF.Max(1f, ClientSize.Width / dpi);
        float h = MathF.Max(1f, ClientSize.Height / dpi);
        PlotCanvasRenderer.Render(ref canvas, _plot, new RectF(0f, 0f, w, h), StyleOverride, _interaction);
    }

    private void OnChartMouseDown(object? sender, MouseEventArgs e)
        => _interaction.OnPointerDown(new PointF(e.X, e.Y), MapButton(e.Button), MapModifiers());

    private void OnChartMouseMove(object? sender, MouseEventArgs e)
        => _interaction.OnPointerMove(new PointF(e.X, e.Y));

    private void OnChartMouseUp(object? sender, MouseEventArgs e)
        => _interaction.OnPointerUp(new PointF(e.X, e.Y), MapButton(e.Button));

    private void OnChartMouseDoubleClick(object? sender, MouseEventArgs e)
        => _interaction.OnDoubleClick(new PointF(e.X, e.Y));

    private void OnChartMouseWheel(object? sender, MouseEventArgs e)
        => _interaction.OnWheel(new PointF(e.X, e.Y), e.Delta);

    private static ChartPointerButton MapButton(MouseButtons b) => b switch
    {
        MouseButtons.Left => ChartPointerButton.Left,
        MouseButtons.Right => ChartPointerButton.Right,
        MouseButtons.Middle => ChartPointerButton.Middle,
        _ => ChartPointerButton.None
    };

    private static ChartKeyModifiers MapModifiers()
    {
        ChartKeyModifiers m = ChartKeyModifiers.None;
        Keys k = ModifierKeys;
        if ((k & Keys.Shift) != 0) m |= ChartKeyModifiers.Shift;
        if ((k & Keys.Control) != 0) m |= ChartKeyModifiers.Control;
        if ((k & Keys.Alt) != 0) m |= ChartKeyModifiers.Alt;
        return m;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _interaction.ViewChanged -= RefreshChart;
            _view.MouseDown -= OnChartMouseDown;
            _view.MouseMove -= OnChartMouseMove;
            _view.MouseUp -= OnChartMouseUp;
            _view.MouseDoubleClick -= OnChartMouseDoubleClick;
            _view.MouseWheel -= OnChartMouseWheel;
            _view.Dispose();
        }
        base.Dispose(disposing);
    }
}
