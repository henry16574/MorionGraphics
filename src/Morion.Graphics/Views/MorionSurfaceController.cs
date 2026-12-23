using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Views;

/// <summary>
/// Morion.Graphics 統一 UI 畫布生命週期控制器：管理 DPI 縮放、硬體／軟體後端熱切換、局部髒矩形標記與零額外配置之複用緩衝區。
/// </summary>
public sealed class MorionSurfaceController : IDisposable
{
    private readonly Lock _sync = new();
    private readonly IMorionSurfaceHost _host;
    private GraphicsSurface? _surface;
    private byte[] _rgbaBuffer = [];
    private bool _useHardware;
    private RectI? _dirtyRect;
    private bool _hasFullDirty;
    private bool _disposed;

    public MorionSurfaceController(IMorionSurfaceHost host, bool useHardware = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _useHardware = useHardware;
    }

    public bool UseHardware
    {
        get
        {
            lock (_sync) return _useHardware;
        }
        set
        {
            lock (_sync)
            {
                if (_useHardware == value) return;
                _useHardware = value;
                _surface?.Dispose();
                _surface = null;
                _hasFullDirty = true;
                _dirtyRect = null;
            }
        }
    }

    public float DpiScale => MathF.Max(0.25f, _host.DpiScale);
    public float LogicalWidth => _host.PixelWidth / DpiScale;
    public float LogicalHeight => _host.PixelHeight / DpiScale;
    public bool HasActiveSurface
    {
        get
        {
            lock (_sync) return _surface is not null;
        }
    }
    public GraphicsFrameStats? LastStats
    {
        get
        {
            lock (_sync) return _surface?.LastStats;
        }
    }
    public long FrameCount { get; private set; }

    /// <summary>釋放目前底層繪圖表面與像素暫存緩衝，但不將控制器標記為已處置；下次 <see cref="RenderFrame"/> 將自動無縫重建。</summary>
    public void ReleaseSurface()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _surface?.Dispose();
            _surface = null;
            _rgbaBuffer = [];
            _hasFullDirty = true;
            _dirtyRect = null;
        }
    }

    public void Invalidate(RectI? dirtyRect = null)
    {
        lock (_sync)
        {
            if (dirtyRect.HasValue)
            {
                if (_hasFullDirty) return;
                _dirtyRect = _dirtyRect.HasValue
                    ? UnionRect(_dirtyRect.Value, dirtyRect.Value)
                    : dirtyRect.Value;
            }
            else
            {
                _hasFullDirty = true;
                _dirtyRect = null;
            }
        }
    }

    public void RenderFrame(Action<FrameCanvas> drawAction)
    {
        ArgumentNullException.ThrowIfNull(drawAction);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int w = _host.PixelWidth;
            int h = _host.PixelHeight;
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(w, 0);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(h, 0);

            EnsureSurfaceSize(w, h);
            using (FrameCanvas canvas = _surface!.BeginFrame())
            {
                float scale = DpiScale;
                if (MathF.Abs(scale - 1f) > 1e-4f)
                {
                    using FrameCanvas.TransformScope _ = canvas.Scale(scale, scale);
                    drawAction(canvas);
                }
                else
                {
                    drawAction(canvas);
                }
            }

            int needed = checked(w * h * 4);
            if (_rgbaBuffer.Length != needed) _rgbaBuffer = new byte[needed];
            if (!_surface.TryCopyRgba(_rgbaBuffer)) return;

            RectI? rect = _hasFullDirty ? null : _dirtyRect;
            _dirtyRect = null;
            _hasFullDirty = false;
            FrameCount++;
            _host.Present(_rgbaBuffer, w, h, rect);
        }
    }

    private static RectI UnionRect(RectI a, RectI b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        int l = Math.Min(a.Left, b.Left), t = Math.Min(a.Top, b.Top);
        int r = Math.Max(a.Right, b.Right), bt = Math.Max(a.Bottom, b.Bottom);
        return new RectI(l, t, r - l, bt - t);
    }

    private void EnsureSurfaceSize(int w, int h)
    {
        if (_surface is null)
        {
            _surface = GraphicsSurface.Create(w, h, _useHardware);
            if (!_dirtyRect.HasValue) _hasFullDirty = true;
        }
        else if (_surface.Width != w || _surface.Height != h)
        {
            _surface.Resize(w, h);
            _hasFullDirty = true;
            _dirtyRect = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _surface?.Dispose();
            _surface = null;
            _rgbaBuffer = [];
        }
    }
}
