using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 專用零配置 64 槽位無鎖工作竊取常駐執行緒池。
/// <para>
/// 支援多幀並行管線（<see cref="SubmitGroup"/>）與同步平行迴圈（<see cref="ParallelFor"/>）同時共享執行緒，
/// 採用世代戳記（Generation + CAS）消除 ABA 競態，並以 Dekker 全記憶體屏障消除 x86-64 lost-wakeup。
/// </para>
/// </summary>
internal sealed unsafe class Av1WorkerPool
{
    public static readonly Av1WorkerPool Shared = new();

    private const int MaxSlots = 64;
    private const int SpinIterationsBeforeSleep = 2500;

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct PaddedInt
    {
        [FieldOffset(0)]
        public int Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct PaddedLong
    {
        [FieldOffset(0)]
        public long Value;
    }

    private sealed class WorkerState : IDisposable
    {
        public readonly ManualResetEventSlim WakeEvent = new(false);
        public PaddedInt Sleeping;

        public void Dispose() => WakeEvent.Dispose();
    }

    private sealed class JobSlot
    {
        public int GenCounter;
        public int ActiveGen;
        public int Count;
        public bool IsSynchronous;
        public long PackedCursor; // High 32 = ActiveGen, Low 32 = next claim index
        public PaddedInt Remaining;
        public delegate*<int, object?, nint, void> Body;
        public object? Context;
        public nint State;
        public delegate*<object?, void> OnComplete;
        public Exception? Exception;
    }

    private readonly Thread[] _workers;
    private readonly WorkerState[] _workerStates;
    private readonly JobSlot[] _slots;
    private readonly int _totalWorkers;

    // Cache-line isolated atomic bitmasks:
    // _slotAllocMask tracks owned slots; _activeMask tracks slots with unclaimed work items.
    private PaddedLong _slotAllocMask;
    private PaddedLong _activeMask;

    private Av1WorkerPool()
    {
        _totalWorkers = Math.Max(1, Math.Min(Environment.ProcessorCount, 16));
        _slots = new JobSlot[MaxSlots];
        for (int i = 0; i < MaxSlots; i++)
            _slots[i] = new JobSlot();

        int workerCount = _totalWorkers - 1;
        _workers = new Thread[workerCount];
        _workerStates = new WorkerState[workerCount];

        for (int i = 0; i < workerCount; i++)
        {
            var ws = new WorkerState();
            _workerStates[i] = ws;
            int workerIndex = i;
            var thread = new Thread(() => WorkerLoop(workerIndex))
            {
                IsBackground = true,
                Name = $"Morion.Av1.Worker.{i}"
            };
            _workers[i] = thread;
            thread.Start();
        }
    }

    /// <summary>包含呼叫端在內的最大平行執行緒數。</summary>
    public int TotalWorkers => _totalWorkers;

    /// <summary>
    /// 零配置同步執行 <c>[0, count)</c> 區間迴圈（支援巢狀與多幀並發，絕不死結）。
    /// </summary>
    public void ParallelFor(int count, delegate*<int, object?, nint, void> body, object? context, nint state, int maxWorkers = 0)
    {
        if (count <= 0) return;

        int workerLimit = maxWorkers > 0 ? Math.Min(maxWorkers, _totalWorkers) : _totalWorkers;
        if (count == 1 || _workers.Length == 0 || workerLimit <= 1)
        {
            for (int i = 0; i < count; i++)
                body(i, context, state);
            return;
        }

        int slotIdx = TryAllocateSlot();
        if (slotIdx < 0)
        {
            for (int i = 0; i < count; i++)
                body(i, context, state);
            return;
        }

        JobSlot slot = _slots[slotIdx];
        int gen = PublishSlot(slotIdx, slot, count, body, context, state, onComplete: null, isSynchronous: true, Math.Min(count, workerLimit) - 1);

        // Caller immediately executes items from its own slot first.
        RunFromSlot(slotIdx, slot, gen);

        // Wait for remaining items while helping other queued work to prevent deadlock.
        var spinner = new SpinWait();
        while (Volatile.Read(ref slot.Remaining.Value) != 0)
        {
            if (!TryRunOneItem())
                spinner.SpinOnce(sleep1Threshold: -1);
        }

        Exception? captured = slot.Exception;
        ReleaseSlot(slotIdx, slot);

        if (captured is not null)
            ExceptionDispatchInfo.Throw(captured);
    }

    /// <summary>
    /// 提交非同步工作群組（零配置、不阻塞呼叫端）；當所有工作項目完成時自動觸發 <paramref name="onComplete"/>。
    /// 若工作數 ≤ 0 或 64 個槽位暫滿，立即於呼叫端內聯執行並觸發完成回呼。
    /// </summary>
    public void SubmitGroup(
        int count,
        delegate*<int, object?, nint, void> body,
        object? context,
        nint state,
        delegate*<object?, void> onComplete)
    {
        if (count <= 0)
        {
            onComplete(context);
            return;
        }

        if (_workers.Length == 0)
        {
            for (int i = 0; i < count; i++)
                body(i, context, state);
            onComplete(context);
            return;
        }

        int slotIdx = TryAllocateSlot();
        if (slotIdx < 0)
        {
            for (int i = 0; i < count; i++)
                body(i, context, state);
            onComplete(context);
            return;
        }

        JobSlot slot = _slots[slotIdx];
        PublishSlot(slotIdx, slot, count, body, context, state, onComplete, isSynchronous: false, Math.Min(count, _workers.Length));
    }

    /// <summary>嘗試竊取並執行一個待處理的工作項目；若佇列目前為空則回傳 <c>false</c>。</summary>
    public bool TryRunOneItem()
    {
        long mask = Volatile.Read(ref _activeMask.Value);
        while (mask != 0)
        {
            int slotIdx = BitOperations.TrailingZeroCount((ulong)mask);
            long bit = 1L << slotIdx;
            JobSlot slot = _slots[slotIdx];

            if (TryClaimAndExecuteOne(slotIdx, bit, slot, expectedGen: 0, out bool exhausted))
                return true;

            if (exhausted)
                mask &= ~bit;
            else
                mask = Volatile.Read(ref _activeMask.Value);
        }
        return false;
    }

    private int TryAllocateSlot()
    {
        while (true)
        {
            long alloc = Volatile.Read(ref _slotAllocMask.Value);
            long free = ~alloc;
            if (free == 0) return -1;
            int idx = BitOperations.TrailingZeroCount((ulong)free);
            long bit = 1L << idx;
            if (Interlocked.CompareExchange(ref _slotAllocMask.Value, alloc | bit, alloc) == alloc)
                return idx;
        }
    }

    private int PublishSlot(
        int slotIdx,
        JobSlot slot,
        int count,
        delegate*<int, object?, nint, void> body,
        object? context,
        nint state,
        delegate*<object?, void> onComplete,
        bool isSynchronous,
        int wakeCount)
    {
        int newGen = slot.GenCounter + 1;
        if (newGen == 0) newGen = 1;
        slot.GenCounter = newGen;
        slot.Count = count;
        slot.IsSynchronous = isSynchronous;
        slot.Body = body;
        slot.Context = context;
        slot.State = state;
        slot.OnComplete = onComplete;
        slot.Exception = null;
        Volatile.Write(ref slot.Remaining.Value, count);
        Volatile.Write(ref slot.PackedCursor, (long)newGen << 32);
        Interlocked.Exchange(ref slot.ActiveGen, newGen);

        // Full StoreLoad barrier ensures sleeping workers observe _activeMask before Dekker check.
        Interlocked.Or(ref _activeMask.Value, 1L << slotIdx);

        int woken = 0;
        for (int i = 0; i < _workerStates.Length && woken < wakeCount; i++)
        {
            WorkerState ws = _workerStates[i];
            if (Interlocked.CompareExchange(ref ws.Sleeping.Value, 0, 1) == 1)
            {
                ws.WakeEvent.Set();
                woken++;
            }
        }
        return newGen;
    }

    private void ReleaseSlot(int slotIdx, JobSlot slot)
    {
        long bit = 1L << slotIdx;
        Interlocked.And(ref _activeMask.Value, ~bit);
        Interlocked.Exchange(ref slot.ActiveGen, 0);
        Interlocked.Exchange(ref slot.PackedCursor, 0L);
        slot.Count = 0;
        slot.Body = null;
        slot.Context = null;
        slot.State = 0;
        slot.OnComplete = null;
        slot.Exception = null;
        Interlocked.And(ref _slotAllocMask.Value, ~bit);
    }

    private void RunFromSlot(int slotIdx, JobSlot slot, int expectedGen)
    {
        long bit = 1L << slotIdx;
        while (TryClaimAndExecuteOne(slotIdx, bit, slot, expectedGen, out bool exhausted) || !exhausted)
        {
            if (exhausted) break;
        }
    }

    private bool TryClaimAndExecuteOne(int slotIdx, long bit, JobSlot slot, int expectedGen, out bool exhausted)
    {
        while (true)
        {
            long cur = Volatile.Read(ref slot.PackedCursor);
            int curGen = (int)(cur >> 32);
            int activeGen = Volatile.Read(ref slot.ActiveGen);
            if (curGen == 0 || activeGen == 0 || activeGen != curGen || (expectedGen != 0 && curGen != expectedGen))
            {
                exhausted = true;
                return false;
            }

            int idx = (int)cur;
            int count = Volatile.Read(ref slot.Count);
            if (idx >= count)
            {
                exhausted = true;
                return false;
            }

            if (Interlocked.CompareExchange(ref slot.PackedCursor, cur + 1, cur) != cur)
                continue;

            // Safe/ABA-free: Remaining >= 1 until this thread executes finally below, so ReleaseSlot cannot run yet.
            if (idx == count - 1)
                Interlocked.And(ref _activeMask.Value, ~bit);

            delegate*<int, object?, nint, void> body = slot.Body;
            object? ctx = slot.Context;
            nint state = slot.State;
            bool isSynchronous = slot.IsSynchronous;
            delegate*<object?, void> onComplete = slot.OnComplete;
            try
            {
                if (body != null)
                    body(idx, ctx, state);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref slot.Exception, ex, null);
            }
            finally
            {
                if (Interlocked.Decrement(ref slot.Remaining.Value) == 0 && !isSynchronous)
                {
                    ReleaseSlot(slotIdx, slot);
                    if (onComplete != null)
                    {
                        try { onComplete(ctx); }
                        catch { /* Prevent background worker thread termination on callback faults. */ }
                    }
                }
            }

            exhausted = idx == count - 1;
            return true;
        }
    }

    private void WorkerLoop(int workerIndex)
    {
        WorkerState ws = _workerStates[workerIndex];

        while (true)
        {
            if (TryRunOneItem())
                continue;

            var spinner = new SpinWait();
            bool hasWork = false;
            for (int s = 0; s < SpinIterationsBeforeSleep; s++)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
                if (Volatile.Read(ref _activeMask.Value) != 0)
                {
                    hasWork = true;
                    break;
                }
            }
            if (hasWork) continue;

            while (Volatile.Read(ref _activeMask.Value) == 0)
            {
                ws.WakeEvent.Reset();
                Interlocked.Exchange(ref ws.Sleeping.Value, 1);
                if (Volatile.Read(ref _activeMask.Value) != 0)
                {
                    Interlocked.Exchange(ref ws.Sleeping.Value, 0);
                    break;
                }
                ws.WakeEvent.Wait();
                Interlocked.Exchange(ref ws.Sleeping.Value, 0);
            }
        }
    }
}
