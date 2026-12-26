using System.ComponentModel;
using System.Diagnostics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

public sealed partial class MorionWinFormsView
{
    private System.Windows.Forms.Timer? _animTimer;
    private bool _isAnimating;
    private double _targetFps = 60.0;
    private long _animStartTicks, _animLastTicks;

    public event Action<FrameCanvas, MorionFrameTick>? TickSurface;
    private bool HasTickSubscribers => TickSurface is not null;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsAnimating { get => _isAnimating; set { if (_isAnimating == value) return; _isAnimating = value; SyncTimer(resetClock: value); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double TargetFps
    {
        get => _targetFps;
        set
        {
            if (!double.IsFinite(value)) return;
            _targetFps = Math.Clamp(value, 1.0, 240.0);
            SyncTimer(resetClock: false);
        }
    }

    private void SyncTimer(bool resetClock)
    {
        if (IsDisposed || !_isAnimating) { _animTimer?.Stop(); return; }
        _animTimer ??= CreateTimer();
        _animTimer.Interval = Math.Max(1, (int)Math.Round(1000.0 / _targetFps));
        if (resetClock || _animStartTicks == 0)
            _animStartTicks = _animLastTicks = Stopwatch.GetTimestamp();
        _animTimer.Start();
    }

    private System.Windows.Forms.Timer CreateTimer() { var t = new System.Windows.Forms.Timer(); t.Tick += (_, _) => Invalidate(); return t; }
    private void StopAndDisposeTimer() { _isAnimating = false; _animTimer?.Stop(); _animTimer?.Dispose(); _animTimer = null; }
    private void InvokeTickFrame(FrameCanvas c) { if (TickSurface is null) return; long now = Stopwatch.GetTimestamp(); TimeSpan dt = _animLastTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animLastTicks, now); TimeSpan el = _animStartTicks == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_animStartTicks, now); _animLastTicks = now; TickSurface(c, new MorionFrameTick(el, dt, _controller.FrameCount)); }
}
