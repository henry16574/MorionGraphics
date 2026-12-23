using Morion.Graphics.Drawing;

namespace Morion.Graphics.Views;

/// <summary>
/// 固定幀率與非同步 <see cref="PeriodicTimer"/> 渲染迴圈驅動器（支援 Extract and Override 決定性時間測試）。
/// </summary>
public class MorionRenderLoop : IAsyncDisposable
{
    private readonly MorionSurfaceController _controller;
    private readonly double _targetFps;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private long _startTicks;

    public MorionRenderLoop(MorionSurfaceController controller, double targetFps = 60.0)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetFps, 0.0);
        _controller = controller;
        _targetFps = targetFps;
    }

    public bool IsRunning => _loopTask is not null && !_loopTask.IsCompleted;

    protected virtual TimeSpan GetElapsedTime() =>
        TimeSpan.FromSeconds((double)(System.Diagnostics.Stopwatch.GetTimestamp() - _startTicks) / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency));

    public void Start(Action<FrameCanvas, TimeSpan> onRender, CancellationToken externalToken = default)
    {
        ArgumentNullException.ThrowIfNull(onRender);
        if (IsRunning) return;

        _cts?.Dispose();
        _startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        CancellationToken ct = _cts.Token;
        TimeSpan period = TimeSpan.FromSeconds(1.0 / _targetFps);

        _loopTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(period);
            while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    TickOnce(onRender);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // 視窗最小化時寬高暫時為 0，略過該幀繼續等待下次尺寸恢復
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }, ct);
    }

    public void TickOnce(Action<FrameCanvas, TimeSpan> onRender)
    {
        ArgumentNullException.ThrowIfNull(onRender);
        TimeSpan elapsed = GetElapsedTime();
        _controller.RenderFrame(canvas => onRender(canvas, elapsed));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
