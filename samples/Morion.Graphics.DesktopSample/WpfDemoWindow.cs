using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Views;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.DesktopSample;

internal sealed class WpfDemoWindow : Window, IDisposable
{
    private readonly MorionWpfView _view;
    private readonly MorionWpfView _loupeView;
    private readonly MorionWpfView _minimapView;
    private readonly TextBlock _loupeReadout;
    private readonly TextBlock _demoBannerText;
    private readonly Border _demoBanner;
    private System.Windows.Controls.CheckBox _overlayCheck = null!;
    private System.Windows.Controls.Button _autoDemoBtn = null!;
    private AutoDemoController? _autoDemo;
    private readonly DemoCanvasScene _scene = new("WPF 多控件/多視窗");
    private readonly List<WpfFloatingLoupeWindow> _floatingLoupes = [];
    private readonly List<WinFormsDemoForm> _linkedWinForms = [];
    private PointF _lastCursorLogical = new(200f, 140f);
    private int _dockedLoupeZoom = 10;
    private int _syncPending;
    private bool _disposed;

    public MorionWpfView View => _view;
    public MorionWpfView LoupeView => _loupeView;
    public MorionWpfView MinimapView => _minimapView;
    public bool EnableCanvasOverlayLoupe { get; set; }
    public MorionLoupeSample LastLoupeSample { get; private set; }
    public IReadOnlyList<WpfFloatingLoupeWindow> FloatingLoupes => _floatingLoupes;

    public WpfDemoWindow(bool startAutoDemo = false)
    {
        Title = "Morion.Graphics — WPF 多視窗 / 多控件 / 局部放大鏡 實戰範例";
        Width = 1160;
        Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _view = new MorionWpfView { UseHardware = true, TargetFps = 60.0, IsAnimating = true };
        _loupeView = new MorionWpfView { UseHardware = false, IsAnimating = false };
        _minimapView = new MorionWpfView { UseHardware = false, IsAnimating = false };
        _loupeReadout = new TextBlock
        {
            Text = "Pixel Loupe (10x)",
            Margin = new Thickness(6, 4, 6, 6),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5
        };
        _demoBannerText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        _demoBanner = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 84, 142)),
            Padding = new Thickness(12, 6, 12, 6),
            Visibility = Visibility.Collapsed,
            Child = _demoBannerText
        };

        _view.TickSurface += (_, tick) => _scene.OnTick(tick);
        _view.PaintSurface += c =>
        {
            _scene.Render(c, _view.LogicalWidth, _view.LogicalHeight, _view.UseHardware, _view.DpiScale, _view.FrameCount);
            if (EnableCanvasOverlayLoupe)
            {
                var opts = new MorionPixelLoupeOptions(ZoomFactor: _dockedLoupeZoom, ShowPixelGrid: true, ShowCrosshair: true);
                MorionPixelLoupe.DrawCanvasOverlay(c, _view.Controller, _lastCursorLogical, _view.LogicalWidth, _view.LogicalHeight, in opts, out _);
            }
            if (Interlocked.Exchange(ref _syncPending, 1) == 0)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref _syncPending, 0);
                    if (!_disposed) SyncAllDependentViews();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
        };

        _view.PointerMovedLogical += e =>
        {
            _lastCursorLogical = e.LogicalPosition;
            _scene.OnPointerMove(e);
            if (!_view.IsAnimating && !_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface();
            SyncAllDependentViews();
        };
        _view.PointerPressedLogical += e =>
        {
            _lastCursorLogical = e.LogicalPosition;
            _scene.OnPointerPress(e);
            if (!_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface();
            SyncAllDependentViews();
        };
        _view.PointerWheelLogical += e =>
        {
            if ((e.Modifiers & MorionKeyModifiers.Control) != 0 || _view.Controller.IsDirectPixmapActive)
            {
                _dockedLoupeZoom = Math.Clamp(_dockedLoupeZoom + (e.WheelDelta > 0 ? 2 : -2), 2, 48);
                SyncAllDependentViews();
            }
            else
            {
                _scene.OnWheel(e);
                _view.InvalidateSurface();
            }
        };

        _loupeView.PointerWheelLogical += e =>
        {
            _dockedLoupeZoom = Math.Clamp(_dockedLoupeZoom + (e.WheelDelta > 0 ? 2 : -2), 2, 48);
            SyncAllDependentViews();
        };

        _minimapView.PaintSurface += RenderMinimap;
        _minimapView.PointerPressedLogical += JumpFromMinimap;
        _minimapView.PointerMovedLogical += e =>
        {
            if ((e.Buttons & MorionPointerButtons.Left) != 0) JumpFromMinimap(e);
        };

        Content = BuildLayout();
        if (startAutoDemo)
            Loaded += (_, _) => StartAutoDemo();
        Closed += (_, _) => Dispose();
    }

    private void StartAutoDemo()
    {
        _autoDemo ??= new AutoDemoController(this);
        _autoDemo.Start();
    }

    private void StopAutoDemo() => _autoDemo?.Stop();

    internal void SetDemoButtonText(string text) => _autoDemoBtn.Content = text;

    internal void SetDemoBanner(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _demoBanner.Visibility = Visibility.Collapsed;
            _demoBannerText.Text = string.Empty;
            return;
        }
        _demoBannerText.Text = text;
        _demoBanner.Visibility = Visibility.Visible;
    }

    internal void SetOverlayLoupeChecked(bool enabled)
    {
        EnableCanvasOverlayLoupe = enabled;
        _overlayCheck.IsChecked = enabled;
    }

    internal void SetDemoZoom(float zoom) => _scene.SetZoom(zoom);

    internal void SetDockedLoupeZoom(int zoom)
    {
        _dockedLoupeZoom = Math.Clamp(zoom, 2, 64);
        SyncAllDependentViews();
    }

    internal void SetDemoCursor(PointF logicalPt, bool triggerRipple = false)
    {
        _lastCursorLogical = logicalPt;
        _scene.SetPointerAndRipple(logicalPt, triggerRipple);
        if (!_view.IsAnimating && !_view.Controller.IsDirectPixmapActive)
            _view.InvalidateSurface();
        SyncAllDependentViews();
    }

    internal bool DisplayDemoEncodedImage(string label, ReadOnlySpan<byte> bytes)
    {
        _view.IsAnimating = false;
        if (!_view.TryDisplayImage(bytes, out PixmapInfo info, out _))
            return false;
        Title = $"Morion.Graphics WPF — 自動演示直呈 {label} ({info.Width}x{info.Height})";
        SyncAllDependentViews();
        return true;
    }

    internal void DisplayDemoPixmap(string label, Pixmap pixmap)
    {
        _view.IsAnimating = false;
        _view.DisplayPixmap(pixmap);
        Title = $"Morion.Graphics WPF — 自動演示直呈 {label} ({pixmap.Width}x{pixmap.Height})";
        SyncAllDependentViews();
    }

    internal void PositionDemoWindows(WpfFloatingLoupeWindow? loupe1, WpfFloatingLoupeWindow? loupe2, WinFormsDemoForm? winForms)
    {
        Rect wa = SystemParameters.WorkArea;
        Left = wa.Left + 12;
        Top = wa.Top + 12;
        Width = Math.Min(1080, Math.Max(780, wa.Width * 0.64));
        Height = Math.Min(680, Math.Max(500, wa.Height * 0.68));

        double rightX = Left + Width + 10;
        if (rightX + 320 > wa.Right)
            rightX = Math.Max(wa.Left + 12, wa.Right - 340);

        if (loupe1 is not null && loupe1.IsLoaded)
        {
            loupe1.Left = rightX;
            loupe1.Top = wa.Top + 12;
            loupe1.Width = Math.Max(280, Math.Min(360, wa.Right - rightX - 10));
            loupe1.Height = Math.Max(260, Math.Min(340, (wa.Height - 40) * 0.48));
        }

        if (loupe2 is not null && loupe2.IsLoaded)
        {
            loupe2.Left = rightX;
            loupe2.Top = wa.Top + 20 + Math.Max(260, Math.Min(340, (wa.Height - 40) * 0.48));
            loupe2.Width = Math.Max(280, Math.Min(360, wa.Right - rightX - 10));
            loupe2.Height = Math.Max(260, Math.Min(340, (wa.Height - 40) * 0.48));
        }

        if (winForms is not null && !winForms.IsDisposed)
        {
            int wfX = (int)(wa.Left + 12);
            int wfW = (int)Math.Min(Math.Max(680, Width), wa.Width - 24);
            int wfH = (int)Math.Min(360, Math.Max(220, wa.Bottom - (Top + Height) - 18));
            int wfY = wfH >= 220 ? (int)(Top + Height + 10) : (int)Math.Max(wa.Top + 40, wa.Bottom - 360);
            winForms.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
            winForms.SetBounds(wfX, wfY, wfW, Math.Max(280, wfH));
        }
    }

    private DockPanel BuildLayout()
    {
        var bar = new WrapPanel { Margin = new Thickness(8, 6, 8, 6) };

        var hwCheck = new System.Windows.Controls.CheckBox { Content = "GPU 硬體加速", Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        hwCheck.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(MorionWpfView.UseHardware)) { Source = _view, Mode = BindingMode.TwoWay });

        var animCheck = new System.Windows.Controls.CheckBox { Content = "60 FPS 動畫", Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        animCheck.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(MorionWpfView.IsAnimating)) { Source = _view, Mode = BindingMode.TwoWay });

        _overlayCheck = new System.Windows.Controls.CheckBox { Content = "畫布內浮動放大鏡", Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        _overlayCheck.Checked += (_, _) => { EnableCanvasOverlayLoupe = true; if (!_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface(); };
        _overlayCheck.Unchecked += (_, _) => { EnableCanvasOverlayLoupe = false; if (!_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface(); };

        var openBtn = new System.Windows.Controls.Button { Content = "載入 10/16-bit 影像", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        openBtn.Click += (_, _) => LoadImageDialog();

        var loupeWinBtn = new System.Windows.Controls.Button { Content = "新開獨立放大鏡視窗 (多視窗)", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        loupeWinBtn.Click += (_, _) => SpawnFloatingLoupeWindow(initialZoom: 12 + (_floatingLoupes.Count * 8));

        var wfBtn = new System.Windows.Controls.Button { Content = "開啟同步 WinForms 多控件視窗", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        wfBtn.Click += (_, _) => SpawnLinkedWinFormsWindow();

        _autoDemoBtn = new System.Windows.Controls.Button { Content = "自動演示全部功能", Padding = new Thickness(10, 4, 10, 4), FontWeight = FontWeights.SemiBold };
        _autoDemoBtn.Click += (_, _) =>
        {
            if (_autoDemo is { IsRunning: true }) StopAutoDemo();
            else StartAutoDemo();
        };

        bar.Children.Add(hwCheck);
        bar.Children.Add(animCheck);
        bar.Children.Add(_overlayCheck);
        bar.Children.Add(openBtn);
        bar.Children.Add(loupeWinBtn);
        bar.Children.Add(wfBtn);
        bar.Children.Add(_autoDemoBtn);

        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });

        var sideGrid = new Grid { Margin = new Thickness(6, 0, 6, 6) };
        sideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sideGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.15, GridUnitType.Star) });
        sideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sideGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.85, GridUnitType.Star) });

        var loupeTitle = new TextBlock { Text = "控件 #2：即時局部像素放大鏡 (滾輪調倍率)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 4) };
        var miniTitle = new TextBlock { Text = "控件 #3：全幅導覽小地圖 (點擊跳轉取樣點)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 8, 4, 4) };

        Grid.SetRow(loupeTitle, 0);
        Grid.SetRow(_loupeView, 1);
        Grid.SetRow(_loupeReadout, 2);
        Grid.SetRow(miniTitle, 3);
        var miniHost = new DockPanel();
        DockPanel.SetDock(miniTitle, Dock.Top);
        miniHost.Children.Add(miniTitle);
        miniHost.Children.Add(_minimapView);
        Grid.SetRow(miniHost, 3);

        sideGrid.Children.Add(loupeTitle);
        sideGrid.Children.Add(_loupeView);
        sideGrid.Children.Add(_loupeReadout);
        sideGrid.Children.Add(miniHost);

        Grid.SetColumn(_view, 0);
        Grid.SetColumn(sideGrid, 1);
        bodyGrid.Children.Add(_view);
        bodyGrid.Children.Add(sideGrid);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_demoBanner, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_demoBanner);
        root.Children.Add(bodyGrid);
        return root;
    }

    public WpfFloatingLoupeWindow SpawnFloatingLoupeWindow(int initialZoom = 16, bool showWindow = true)
    {
        var win = new WpfFloatingLoupeWindow(initialZoom, _floatingLoupes.Count + 1);
        win.Closed += (_, _) => _floatingLoupes.Remove(win);
        _floatingLoupes.Add(win);
        if (showWindow) win.Show();
        win.UpdateFromSource(_view.Controller, _lastCursorLogical);
        return win;
    }

    public WinFormsDemoForm SpawnLinkedWinFormsWindow(bool showWindow = true)
    {
        var form = new WinFormsDemoForm();
        form.FormClosed += (_, _) => _linkedWinForms.Remove(form);
        _linkedWinForms.Add(form);
        if (showWindow) form.Show();
        return form;
    }

    public void SyncAllDependentViews()
    {
        if (_disposed) return;
        var opts = new MorionPixelLoupeOptions(ZoomFactor: _dockedLoupeZoom, ShowPixelGrid: true, ShowCrosshair: true);
        if (_loupeView.TryPresentLoupeFrom(_view.Controller, _lastCursorLogical, in opts, out MorionLoupeSample sample))
        {
            LastLoupeSample = sample;
            _loupeReadout.Text = $"({sample.SourcePixel.X},{sample.SourcePixel.Y}) {sample.CenterColor.ToHexRgba()} | {sample.ZoomFactor}x";
        }

        _minimapView.InvalidateSurface();

        for (int i = _floatingLoupes.Count - 1; i >= 0; i--)
            _floatingLoupes[i].UpdateFromSource(_view.Controller, _lastCursorLogical);

        for (int i = _linkedWinForms.Count - 1; i >= 0; i--)
            _linkedWinForms[i].SyncExternalLoupe(_view.Controller, _lastCursorLogical);
    }

    private void JumpFromMinimap(MorionPointerEvent e)
    {
        float nx = Math.Clamp(e.LogicalPosition.X / MathF.Max(1f, _minimapView.LogicalWidth), 0f, 1f);
        float ny = Math.Clamp(e.LogicalPosition.Y / MathF.Max(1f, _minimapView.LogicalHeight), 0f, 1f);
        _lastCursorLogical = new PointF(nx * MathF.Max(1f, _view.LogicalWidth), ny * MathF.Max(1f, _view.LogicalHeight));
        SyncAllDependentViews();
    }

    private void RenderMinimap(FrameCanvas c)
    {
        float w = MathF.Max(16f, _minimapView.LogicalWidth);
        float h = MathF.Max(16f, _minimapView.LogicalHeight);
        c.Clear(Color.Rgb(16, 22, 34));
        c.FillRect(new RectF(2f, 2f, w - 4f, h - 4f), Color.Rgb(24, 34, 52));

        float nx = Math.Clamp(_lastCursorLogical.X / MathF.Max(1f, _view.LogicalWidth), 0f, 1f);
        float ny = Math.Clamp(_lastCursorLogical.Y / MathF.Max(1f, _view.LogicalHeight), 0f, 1f);
        float tx = 4f + (nx * (w - 8f));
        float ty = 4f + (ny * (h - 8f));
        float box = Math.Clamp(180f / MathF.Max(2f, _dockedLoupeZoom), 8f, 36f);

        c.FillRect(new RectF(0f, ty - 0.6f, w, 1.2f), Color.Rgba(72, 224, 255, 110));
        c.FillRect(new RectF(tx - 0.6f, 0f, 1.2f, h), Color.Rgba(72, 224, 255, 110));
        c.FillRect(new RectF(tx - (box * 0.5f), ty - (box * 0.5f), box, box), Color.Rgba(255, 224, 64, 90));
        c.FillCircle(new PointF(tx, ty), 3.5f, Color.Rgb(255, 230, 72));
        c.DrawText($"ROI ({LastLoupeSample.SourcePixel.X}, {LastLoupeSample.SourcePixel.Y})",
            new RectF(8f, h - 22f, w - 16f, 18f), new TextStyle("Segoe UI", 10.5f, Color.Rgb(185, 224, 255)));
    }

    private void LoadImageDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "影像檔 (*.psd;*.psb;*.avif;*.heic;*.jxl;*.dng;*.png;*.jpg;*.webp)|*.psd;*.psb;*.avif;*.heic;*.heif;*.jxl;*.dng;*.png;*.jpg;*.jpeg;*.webp|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        byte[] bytes = File.ReadAllBytes(dlg.FileName);
        _view.IsAnimating = false;
        if (_view.TryDisplayImage(bytes, out PixmapInfo info, out string? err))
        {
            Title = $"Morion.Graphics WPF — 已零配置直呈 {Path.GetFileName(dlg.FileName)} ({info.Width}x{info.Height}) | 移動滑鼠即時局部放大";
            SyncAllDependentViews();
        }
        else
        {
            System.Windows.MessageBox.Show(this, err, "影像解碼失敗");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _autoDemo?.Dispose();
        _autoDemo = null;
        foreach (WpfFloatingLoupeWindow f in _floatingLoupes.ToArray()) f.Close();
        foreach (WinFormsDemoForm wf in _linkedWinForms.ToArray()) wf.Close();
        _view.Dispose();
        _loupeView.Dispose();
        _minimapView.Dispose();
    }
}
