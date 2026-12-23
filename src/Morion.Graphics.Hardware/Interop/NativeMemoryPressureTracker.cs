namespace Morion.Graphics.Hardware.Interop;

/// <summary>
/// 執行緒安全且冪等之原生記憶體壓力追蹤器：封裝 <see cref="GC.AddMemoryPressure"/> 與 <see cref="GC.RemoveMemoryPressure"/>，
/// 確保建構、縮放、釋放與 Finalizer 多重路徑呼叫時皆不會重複扣除或拋出例外。
/// </summary>
internal sealed class NativeMemoryPressureTracker
{
    private long _trackedBytes;

    /// <summary>目前向 GC 登記之原生記憶體位元組數。</summary>
    internal long TrackedBytes => Volatile.Read(ref _trackedBytes);

    /// <summary>將已登記之原生記憶體壓力調整為 <paramref name="newBytes"/>（負值將夾限為 0）。</summary>
    public void Update(long newBytes)
    {
        long clamped = Math.Max(0L, newBytes);
        long prev = Interlocked.Exchange(ref _trackedBytes, clamped);
        long delta = clamped - prev;
        if (delta > 0L)
        {
            GC.AddMemoryPressure(delta);
        }
        else if (delta < 0L)
        {
            GC.RemoveMemoryPressure(-delta);
        }
    }

    /// <summary>歸零並移除所有尚存之 GC 記憶體壓力（冪等）。</summary>
    public void Release()
    {
        long prev = Interlocked.Exchange(ref _trackedBytes, 0L);
        if (prev > 0L)
        {
            GC.RemoveMemoryPressure(prev);
        }
    }
}
