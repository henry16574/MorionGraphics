using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 Superblock-Row Wavefront 排程器（於 Tile 解碼期間同步觸發已完成 SB 列之垂直去區塊濾波 <c>LF-V</c>）。
/// <para>
/// 為保證 100% 位元精確與零競爭條件（包含多 Tile-Row 影格）：僅當 <c>sbRow</c> 與 <c>sbRow + 1</c>
/// 兩列均全數解碼完成後，才對 <c>sbRow</c> 派發一次 <c>LF-V</c>（以原子旗標確保唯一執行）。
/// </para>
/// </summary>
internal sealed unsafe class Av1WavefrontScheduler<TPixel> : IDisposable where TPixel : unmanaged
{
    private readonly Av1FrameState<TPixel> _st;
    private readonly int[] _tilesLeftInRow;
    private readonly int[] _rowDecoded;
    private readonly int[] _lfVClaimed;
    private readonly byte[] _eLut;
    private readonly byte[] _iLut;
    private readonly int _sbRows;
    private readonly int _sbStep;
    private int _pendingJobs;
    private bool _disposed;

    public static bool CanUse(Av1FrameState<TPixel> st)
    {
        Av1FrameHeader fh = st.Fh;
        return !fh.SuperresEnabled &&
               !fh.AllowIntraBc &&
               !fh.AllLossless &&
               (fh.LfLevel[0] != 0 || fh.LfLevel[1] != 0) &&
               (st.Bw4 * st.Bh4 >= 32768) &&
               fh.TileCols >= 4 &&
               st.Sbh >= 3;
    }

    public Av1WavefrontScheduler(Av1FrameState<TPixel> st)
    {
        _st = st;
        _sbRows = st.Sbh;
        _sbStep = st.SbStep;
        _tilesLeftInRow = Av1PinnedPool<int>.Rent(_sbRows);
        _rowDecoded = Av1PinnedPool<int>.Rent(_sbRows);
        _lfVClaimed = Av1PinnedPool<int>.Rent(_sbRows);
        _eLut = Av1PinnedPool<byte>.Rent(64);
        _iLut = Av1PinnedPool<byte>.Rent(64);
        Av1LoopFilter.BuildLimitLut(st.Fh.LfSharpness, _eLut.AsSpan(0, 64), _iLut.AsSpan(0, 64));

        _rowDecoded.AsSpan(0, _sbRows).Clear();
        _lfVClaimed.AsSpan(0, _sbRows).Clear();
        for (int r = 0; r < _sbRows; r++)
            _tilesLeftInRow[r] = st.Fh.TileCols;
    }

    /// <summary>當某 Tile 完成指定 <paramref name="sbRow"/> 後呼叫（零阻塞、支援多 Tile-Row 亂序完成）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnSbRowDecoded(int sbRow)
    {
        if ((uint)sbRow >= (uint)_sbRows) return;
        if (Interlocked.Decrement(ref _tilesLeftInRow[sbRow]) != 0) return;

        // Full fence publish that this SB row is fully decoded across all tile cols.
        Interlocked.Exchange(ref _rowDecoded[sbRow], 1);

        if (sbRow > 0 && Volatile.Read(ref _rowDecoded[sbRow - 1]) != 0)
            TryDispatchLfV(sbRow - 1);
        if (sbRow + 1 < _sbRows && Volatile.Read(ref _rowDecoded[sbRow + 1]) != 0)
            TryDispatchLfV(sbRow);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TryDispatchLfV(int targetRow)
    {
        if (Interlocked.Exchange(ref _lfVClaimed[targetRow], 1) != 0) return;
        Interlocked.Increment(ref _pendingJobs);
        Av1WorkerPool.Shared.SubmitGroup(1, &RunRowLfV, this, targetRow, &OnRowJobComplete);
    }

    private static void RunRowLfV(int _, object? ctx, nint rowPtr)
    {
        var self = (Av1WavefrontScheduler<TPixel>)ctx!;
        int sbRow = (int)rowPtr;
        Av1FrameState<TPixel> st = self._st;
        int byStart = sbRow * self._sbStep;
        int byEnd = Math.Min(st.Bh4, byStart + self._sbStep);
        if (byStart >= byEnd) return;

        Av1DecoderSession.FixCrossTileVerticalEdgesRowBand(st, byStart, byEnd);
        fixed (byte* eLut = self._eLut, iLut = self._iLut)
            Av1LoopFilter.ApplyRowBandV(st, byStart, byEnd, eLut, iLut);
    }

    private static void OnRowJobComplete(object? ctx)
    {
        var self = (Av1WavefrontScheduler<TPixel>)ctx!;
        Interlocked.Decrement(ref self._pendingJobs);
    }

    /// <summary>等待所有背景 <c>LF-V</c> 列工作完成（於進入 <c>LF-H</c> 前呼叫）。</summary>
    public void WaitAllPendingLfV()
    {
        var spinner = new SpinWait();
        while (Volatile.Read(ref _pendingJobs) != 0)
        {
            if (!Av1WorkerPool.Shared.TryRunOneItem())
                spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    public bool IsRowLfVDone(int sbRow) =>
        (uint)sbRow < (uint)_sbRows && Volatile.Read(ref _lfVClaimed[sbRow]) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WaitAllPendingLfV();
        Av1PinnedPool<int>.Return(_tilesLeftInRow);
        Av1PinnedPool<int>.Return(_rowDecoded);
        Av1PinnedPool<int>.Return(_lfVClaimed);
        Av1PinnedPool<byte>.Return(_eLut);
        Av1PinnedPool<byte>.Return(_iLut);
    }
}
