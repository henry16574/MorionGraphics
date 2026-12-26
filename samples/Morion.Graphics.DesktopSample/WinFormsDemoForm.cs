using System.Drawing;
using System.Windows.Forms;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.DesktopSample;

internal sealed class WinFormsDemoForm : Form
{
    private readonly MorionWinFormsView _view;
    private readonly MorionWinFormsView _loupeView;
    private readonly Label _loupeLabel;
    private readonly CheckBox _crossWindowCheck;
    private readonly Font _monoFont;
    private readonly Font _titleFont;
    private readonly DemoCanvasScene _scene = new("WinForms 多控件");
    private PointF _lastCursorLogical = new(180f, 130f);
    private int _loupeZoom = 12;
    private bool _localSyncPending;

    public MorionWinFormsView View => _view;
    public MorionWinFormsView LoupeView => _loupeView;
    public MorionLoupeSample LastLoupeSample { get; private set; }

    public WinFormsDemoForm()
    {
        Text = "Morion.Graphics — WinForms 多控件 / 局部放大鏡 實戰範例";
        ClientSize = new System.Drawing.Size(1080, 620);
        StartPosition = FormStartPosition.CenterScreen;

        _view = new MorionWinFormsView { Dock = DockStyle.Fill, UseHardware = true, TargetFps = 60.0, IsAnimating = true };
        _loupeView = new MorionWinFormsView { Dock = DockStyle.Fill, UseHardware = false, IsAnimating = false };
        _monoFont = new Font("Consolas", 9.5f);
        _titleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _loupeLabel = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 28,
            Text = "WinForms Loupe (12x)",
            TextAlign = ContentAlignment.MiddleLeft,
            Font = _monoFont
        };
        _crossWindowCheck = new CheckBox { Text = "接收 WPF 跨視窗放大鏡同步", Checked = true, AutoSize = true };

        _view.TickSurface += (_, tick) => _scene.OnTick(tick);
        _view.PaintSurface += c =>
        {
            _scene.Render(c, _view.LogicalWidth, _view.LogicalHeight, _view.UseHardware, _view.DpiScale, _view.FrameCount);
            if (!_crossWindowCheck.Checked && !_localSyncPending && IsHandleCreated)
            {
                _localSyncPending = true;
                BeginInvoke(() =>
                {
                    _localSyncPending = false;
                    if (!IsDisposed && !_crossWindowCheck.Checked) SyncLocalLoupe();
                });
            }
        };

        _view.PointerMovedLogical += e =>
        {
            _lastCursorLogical = e.LogicalPosition;
            _scene.OnPointerMove(e);
            if (!_view.IsAnimating && !_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface();
            SyncLocalLoupe();
        };
        _view.PointerPressedLogical += e =>
        {
            _lastCursorLogical = e.LogicalPosition;
            _scene.OnPointerPress(e);
            if (!_view.Controller.IsDirectPixmapActive) _view.InvalidateSurface();
            SyncLocalLoupe();
        };
        _view.PointerWheelLogical += e =>
        {
            if ((e.Modifiers & MorionKeyModifiers.Control) != 0 || _view.Controller.IsDirectPixmapActive)
            {
                _loupeZoom = Math.Clamp(_loupeZoom + (e.WheelDelta > 0 ? 2 : -2), 2, 48);
                SyncLocalLoupe();
            }
            else
            {
                _scene.OnWheel(e);
                _view.InvalidateSurface();
            }
        };

        _loupeView.PointerWheelLogical += e =>
        {
            _loupeZoom = Math.Clamp(_loupeZoom + (e.WheelDelta > 0 ? 2 : -2), 2, 48);
            SyncLocalLoupe();
        };

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 6, 8, 4) };
        var hwCheck = new CheckBox { Text = "GPU 硬體加速", Checked = true, AutoSize = true };
        hwCheck.CheckedChanged += (_, _) => _view.UseHardware = hwCheck.Checked;

        var animCheck = new CheckBox { Text = "60 FPS 動畫", Checked = true, AutoSize = true };
        animCheck.CheckedChanged += (_, _) => _view.IsAnimating = animCheck.Checked;

        var openBtn = new Button { Text = "載入 10/16-bit 影像", AutoSize = true };
        openBtn.Click += (_, _) => LoadImageDialog(animCheck);

        bar.Controls.Add(hwCheck);
        bar.Controls.Add(animCheck);
        bar.Controls.Add(_crossWindowCheck);
        bar.Controls.Add(openBtn);

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterDistance = 780 };
        var rightPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        var rightTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Text = "控件 #2：WinForms 局部像素放大鏡 (滾輪調倍率)",
            Font = _titleFont
        };
        rightPanel.Controls.Add(_loupeView);
        rightPanel.Controls.Add(_loupeLabel);
        rightPanel.Controls.Add(rightTitle);

        split.Panel1.Controls.Add(_view);
        split.Panel2.Controls.Add(rightPanel);

        Controls.Add(split);
        Controls.Add(bar);
    }

    public bool SyncLocalLoupe()
    {
        var opts = new MorionPixelLoupeOptions(ZoomFactor: _loupeZoom, ShowPixelGrid: true, ShowCrosshair: true);
        if (!_loupeView.TryPresentLoupeFrom(_view.Controller, _lastCursorLogical, in opts, out MorionLoupeSample sample))
            return false;
        LastLoupeSample = sample;
        _loupeLabel.Text = $"本地 ({sample.SourcePixel.X},{sample.SourcePixel.Y}) {sample.CenterColor.ToHexRgba()} | {sample.ZoomFactor}x";
        return true;
    }

    public bool SyncExternalLoupe(MorionSurfaceController externalSource, PointF externalLogicalPt)
    {
        if (IsDisposed || !_crossWindowCheck.Checked) return false;
        var opts = new MorionPixelLoupeOptions(ZoomFactor: _loupeZoom, ShowPixelGrid: true, ShowCrosshair: true);
        if (!_loupeView.TryPresentLoupeFrom(externalSource, externalLogicalPt, in opts, out MorionLoupeSample sample))
            return false;
        LastLoupeSample = sample;
        _loupeLabel.Text = $"跨視窗 ({sample.SourcePixel.X},{sample.SourcePixel.Y}) {sample.CenterColor.ToHexRgba()} | {sample.ZoomFactor}x";
        return true;
    }

    private void LoadImageDialog(CheckBox animCheck)
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "影像檔 (*.psd;*.psb;*.avif;*.heic;*.jxl;*.dng;*.png;*.jpg;*.webp)|*.psd;*.psb;*.avif;*.heic;*.heif;*.jxl;*.dng;*.png;*.jpg;*.jpeg;*.webp|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        byte[] bytes = File.ReadAllBytes(dlg.FileName);
        animCheck.Checked = false;
        _crossWindowCheck.Checked = false;
        if (_view.TryDisplayImage(bytes, out PixmapInfo info, out string? err))
        {
            Text = $"Morion.Graphics WinForms — 已零配置直呈 {Path.GetFileName(dlg.FileName)} ({info.Width}x{info.Height})";
            SyncLocalLoupe();
        }
        else
        {
            MessageBox.Show(this, err, "影像解碼失敗");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _monoFont.Dispose();
            _titleFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
