using System.Windows;
using System.Windows.Controls;
using Morion.Graphics.Views;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.DesktopSample;

/// <summary>
/// 獨立多視窗局部像素放大鏡（Floating Pixel Loupe Window）：可同時開啟多個不同倍率視窗並與主視窗即時同步。
/// </summary>
internal sealed class WpfFloatingLoupeWindow : Window, IDisposable
{
    private readonly MorionWpfView _loupeView;
    private readonly TextBlock _readout;
    private int _zoomFactor;
    private bool _showGrid = true;
    private MorionSurfaceController? _lastSource;
    private PointF _lastSourceLogicalPoint;

    public MorionWpfView LoupeView => _loupeView;
    public MorionLoupeSample LastSample { get; private set; }
    public int ZoomFactor
    {
        get => _zoomFactor;
        set => _zoomFactor = Math.Clamp(value, 2, 64);
    }

    public WpfFloatingLoupeWindow(int initialZoom = 16, int windowIndex = 1)
    {
        _zoomFactor = Math.Clamp(initialZoom, 2, 64);
        Title = $"Morion 獨立放大鏡視窗 #{windowIndex} ({_zoomFactor}x)";
        Width = 360;
        Height = 400;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 120 + ((windowIndex - 1) * 44);
        Top = 120 + ((windowIndex - 1) * 44);

        var topBar = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(8, 6, 8, 6) };
        var zoomSlider = new Slider { Minimum = 2, Maximum = 64, Value = _zoomFactor, Width = 130, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        bool syncingSlider = false;
        zoomSlider.ValueChanged += (_, e) =>
        {
            if (syncingSlider) return;
            _zoomFactor = Math.Clamp((int)Math.Round(e.NewValue), 2, 64);
            Title = $"Morion 獨立放大鏡視窗 #{windowIndex} ({_zoomFactor}x)";
            RefreshFromLastSource();
        };

        _loupeView = new MorionWpfView { UseHardware = false, IsAnimating = false };
        _loupeView.PointerWheelLogical += e =>
        {
            _zoomFactor = Math.Clamp(_zoomFactor + (e.WheelDelta > 0 ? 2 : -2), 2, 64);
            syncingSlider = true;
            try { zoomSlider.Value = _zoomFactor; }
            finally { syncingSlider = false; }
            Title = $"Morion 獨立放大鏡視窗 #{windowIndex} ({_zoomFactor}x)";
            RefreshFromLastSource();
        };

        var gridCheck = new System.Windows.Controls.CheckBox { Content = "像素格線", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        gridCheck.Checked += (_, _) => { _showGrid = true; RefreshFromLastSource(); };
        gridCheck.Unchecked += (_, _) => { _showGrid = false; RefreshFromLastSource(); };

        topBar.Children.Add(new TextBlock { Text = "倍率:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        topBar.Children.Add(zoomSlider);
        topBar.Children.Add(gridCheck);

        _readout = new TextBlock
        {
            Text = "移動主視窗游標以即時同步局部放大...",
            Margin = new Thickness(8, 6, 8, 6),
            FontFamily = new System.Windows.Media.FontFamily("Consolas")
        };

        var root = new DockPanel();
        DockPanel.SetDock(topBar, Dock.Top);
        DockPanel.SetDock(_readout, Dock.Bottom);
        root.Children.Add(topBar);
        root.Children.Add(_readout);
        root.Children.Add(_loupeView);
        Content = root;

        Closed += (_, _) => _loupeView.Dispose();
    }

    private void RefreshFromLastSource()
    {
        if (_lastSource is not null)
            UpdateFromSource(_lastSource, _lastSourceLogicalPoint);
    }

    public bool UpdateFromSource(MorionSurfaceController source, PointF sourceLogicalPoint)
    {
        _lastSource = source;
        _lastSourceLogicalPoint = sourceLogicalPoint;
        var opts = new MorionPixelLoupeOptions(ZoomFactor: _zoomFactor, ShowPixelGrid: _showGrid, ShowCrosshair: true);
        if (!_loupeView.TryPresentLoupeFrom(source, sourceLogicalPoint, in opts, out MorionLoupeSample sample))
            return false;
        LastSample = sample;
        _readout.Text = $"XY=({sample.SourcePixel.X},{sample.SourcePixel.Y})  {sample.CenterColor.ToHexRgba()}  16b=({sample.R16},{sample.G16},{sample.B16})";
        return true;
    }

    public void Dispose() => _loupeView.Dispose();
}
