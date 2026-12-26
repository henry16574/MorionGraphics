using Morion.Graphics.Drawing;

namespace Morion.Graphics.Views;

/// <summary>
/// 固定幀率與非同步 <see cref="PeriodicTimer"/> 渲染迴圈驅動器（支援 Extract and Override 決定性時間測試）。
/// </summary>
public class MorionRenderLoop : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly MorionSurfaceController _controller;
    private readonly double _targetFps;
    private readonly Func<Action, Task>? _uiDispatcher;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private long _startTicks;
    private bool _disposed;

    public MorionRenderLoop(
        MorionSurfaceController controller,
        double targetFps = 60.0,
        Func<Action, Task>? uiDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (!double.IsFinite(targetFps) || targetFps < 1e-6 || targetFps > 1e6)
            throw new ArgumentOutOfRangeException(nameof(targetFps), targetFps, "Target FPS must be a finite number between 1e-6 and 1e6.");
        _controller = controller;
        _targetFps = targetFps;
        _uiDispatcher = uiDispatcher;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _loopTask is not null && !_loopTask.IsCompleted;
            }
        }
    }

    protected virtual TimeSpan GetElapsedTime() =>
        TimeSpan.FromSeconds((double)(System.Diagnostics.Stopwatch.GetTimestamp() - _startTicks) / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency));

    public void Start(Action<FrameCanvas, TimeSpan> onRender, CancellationToken externalToken = default)
    {
        ArgumentNullException.ThrowIfNull(onRender);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loopTask is not null && !_loopTask.IsCompleted) return;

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
                        if (_uiDispatcher is not null)
                        {
                            await _uiDispatcher(() => TickOnce(onRender)).ConfigureAwait(false);
                        }
                        else
                        {
                            TickOnce(onRender);
                        }
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // 視窗最小化時寬高暫時為 0，略過該幀繼續等待下次尺寸恢復
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            }, ct);
        }
    }

    public void TickOnce(Action<FrameCanvas, TimeSpan> onRender)
    {
        ArgumentNullException.ThrowIfNull(onRender);
        TimeSpan elapsed = GetElapsedTime();
        _controller.RenderFrame(canvas => onRender(canvas, elapsed));
    }

    /// <summary>非阻塞地請求停止渲染迴圈並於背景安全釋放取消權杖（避免 UI 執行緒 Sync-over-Async 死鎖）。</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        lock (_gate)
        {
            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is null) return;
        cts.Cancel();
        if (loopTask is null || loopTask.IsCompleted)
        {
            cts.Dispose();
            return;
        }
        _ = loopTask.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        lock (_gate)
        {
            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is null) return;
        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (loopTask is not null)
            {
                try { await loopTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
