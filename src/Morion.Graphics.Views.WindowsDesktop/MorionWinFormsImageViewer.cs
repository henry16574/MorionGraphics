using System.ComponentModel;
using System.Windows.Forms;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using RectF = Morion.Graphics.RectF;

namespace Morion.Graphics.Views.WindowsDesktop;

/// <summary>
/// 通用互動式 WinForms 影像檢視控制項：封裝 <see cref="MorionWinFormsView"/> 與 <see cref="MorionImageViewportController"/>，
/// 支援滾輪錨點縮放、中鍵／右鍵拖曳平移與左鍵 ROI 框選。
/// </summary>
public sealed class MorionWinFormsImageViewer : UserControl
{
    private readonly MorionWinFormsView _view;
    private readonly MorionImageViewportController _viewport = new();
    private byte[] _imageRgba = [];
    private byte[] _viewportRgba = [];
    private bool _isPanning;
    private int _panLastX;
    private int _panLastY;

    /// <summary>建立 <see cref="MorionWinFormsImageViewer"/> 實例。</summary>
    public MorionWinFormsImageViewer()
    {
        BackColor = System.Drawing.Color.FromArgb(24, 24, 28);
        _view = new MorionWinFormsView { Dock = DockStyle.Fill };
        _view.MouseWheel += OnViewMouseWheel;
        _view.MouseDown += OnViewMouseDown;
        _view.MouseMove += OnViewMouseMove;
        _view.MouseUp += OnViewMouseUp;
        _view.Resize += OnViewResize;
        Controls.Add(_view);
    }

    /// <summary>使用者完成 ROI 框選時觸發（座標為來源影像像素空間）。</summary>
    public event Action<RectF>? RoiSelected;

    /// <summary>底層 <see cref="MorionWinFormsView"/> 畫布實例。</summary>
    [Browsable(false)]
    public MorionWinFormsView View => _view;

    /// <summary>底層純託管視口狀態控制器。</summary>
    [Browsable(false)]
    public MorionImageViewportController Viewport => _viewport;

    /// <summary>目前影像寬度（像素）。</summary>
    [Browsable(false)]
    public int ImageWidth => _viewport.ImageWidth;

    /// <summary>目前影像高度（像素）。</summary>
    [Browsable(false)]
    public int ImageHeight => _viewport.ImageHeight;

    /// <summary>是否啟用滑鼠左鍵 ROI 框選。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool EnableRoiSelection
    {
        get => _viewport.EnableRoiSelection;
        set
        {
            _viewport.EnableRoiSelection = value;
            RenderViewport();
        }
    }

    /// <summary>允許之最小縮放倍率。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float MinZoom
    {
        get => _viewport.MinZoom;
        set
        {
            _viewport.MinZoom = value;
            RenderViewport();
        }
    }

    /// <summary>允許之最大縮放倍率。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float MaxZoom
    {
        get => _viewport.MaxZoom;
        set
        {
            _viewport.MaxZoom = value;
            RenderViewport();
        }
    }

    /// <summary>目前相對 Fit-to-View 之縮放倍率。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float ZoomFactor
    {
        get => _viewport.ZoomFactor;
        set
        {
            _viewport.ZoomFactor = value;
            RenderViewport();
        }
    }

    /// <summary>重設縮放與平移至 Fit-to-View。</summary>
    public void ResetView()
    {
        _isPanning = false;
        _viewport.ResetView();
        RenderViewport();
    }

    /// <summary>顯示 <see cref="RgbaImage"/>。</summary>
    public void DisplayImage(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(image.Width, image.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        DisplayImage(image.RgbaPixels, in info, image.Width * 4);
    }

    /// <summary>顯示 <see cref="Pixmap"/>。</summary>
    public void DisplayImage(Pixmap pixmap)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        DisplayImage(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes);
    }

    /// <summary>顯示任意支援格式之像素資料。</summary>
    public void DisplayImage(ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0)
    {
        if (info.Width <= 0 || info.Height <= 0) return;
        int needed = checked(info.Width * info.Height * 4);
        if (_imageRgba.Length != needed) _imageRgba = new byte[needed];
        int srcStride = rowBytes <= 0 ? info.MinimumRowBytes : rowBytes;
        var dstInfo = new PixmapInfo(info.Width, info.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        PixelConverter.Convert(pixels, in info, _imageRgba.AsSpan(0, needed), in dstInfo, srcStride, info.Width * 4);
        _viewport.SetImageSize(info.Width, info.Height);
        RenderViewport();
    }

    /// <summary>清除目前顯示影像。</summary>
    public void ClearImage()
    {
        _isPanning = false;
        _viewport.ClearImage();
        _imageRgba = [];
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _view.MouseWheel -= OnViewMouseWheel;
            _view.MouseDown -= OnViewMouseDown;
            _view.MouseMove -= OnViewMouseMove;
            _view.MouseUp -= OnViewMouseUp;
            _view.Resize -= OnViewResize;
            _imageRgba = [];
            _viewportRgba = [];
        }
        base.Dispose(disposing);
    }

    private void OnViewResize(object? sender, EventArgs e) => RenderViewport();

    private void OnViewMouseWheel(object? sender, MouseEventArgs e)
    {
        if (_viewport.ApplyWheelZoomAt(e.Delta, e.X, e.Y, _view.ClientSize.Width, _view.ClientSize.Height))
            RenderViewport();
    }

    private void OnViewMouseDown(object? sender, MouseEventArgs e)
    {
        if (_viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0) return;
        _view.Focus();

        if (e.Button is MouseButtons.Middle or MouseButtons.Right)
        {
            _isPanning = true;
            _panLastX = e.X;
            _panLastY = e.Y;
            _view.Capture = true;
            return;
        }

        if (e.Button == MouseButtons.Left && _viewport.BeginRoiDrag(e.X, e.Y))
            _view.Capture = true;
    }

    private void OnViewMouseMove(object? sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            int dx = e.X - _panLastX;
            int dy = e.Y - _panLastY;
            _panLastX = e.X;
            _panLastY = e.Y;
            if (_viewport.ApplyPanDelta(dx, dy)) RenderViewport();
            return;
        }

        if (_viewport.UpdateRoiDrag(e.X, e.Y))
            RenderViewport();
    }

    private void OnViewMouseUp(object? sender, MouseEventArgs e)
    {
        if (_isPanning && e.Button is MouseButtons.Middle or MouseButtons.Right)
        {
            _isPanning = false;
            _view.Capture = false;
            return;
        }

        if (_viewport.IsSelectingRoi && e.Button == MouseButtons.Left)
        {
            _view.Capture = false;
            if (_viewport.EndRoiDrag(e.X, e.Y, _view.ClientSize.Width, _view.ClientSize.Height, out RectF roi))
                RoiSelected?.Invoke(roi);
            RenderViewport();
        }
    }

    private void RenderViewport()
    {
        if (IsDisposed || _view.IsDisposed || _viewport.ImageWidth <= 0 || _viewport.ImageHeight <= 0) return;
        int vw = _view.ClientSize.Width;
        int vh = _view.ClientSize.Height;
        if (vw <= 0 || vh <= 0) return;

        int need = checked(vw * vh * 4);
        if (_viewportRgba.Length < need) _viewportRgba = new byte[need];
        _viewport.RenderViewportInto(_imageRgba, _viewportRgba.AsSpan(0, need), vw, vh, isBgra: false);

        var info = new PixmapInfo(vw, vh, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        _view.PresentPixmap(_viewportRgba.AsSpan(0, need), in info, vw * 4);
    }
}
