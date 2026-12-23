using System.Collections.Concurrent;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 單一 Tile 執行緒可重用之 <b>POH 固定記憶體</b>工作緩衝區（避免每幀每 Tile 重複向堆積與物件池租還）。
/// </summary>
internal sealed class Av1TileScratch<TPixel> : IDisposable where TPixel : unmanaged
{
    public readonly Av1BlockContext Left = new();
    public Av1BlockContext[] Above = [];
    public readonly Av1CdfContext Cdf = new(0, initialize: false);

    public readonly sbyte[] LastDeltaLf = GC.AllocateUninitializedArray<sbyte>(4, pinned: true);
    public readonly ushort[] DqMem = GC.AllocateUninitializedArray<ushort>(8 * 3 * 2, pinned: true);
    public readonly byte[] LfLvlMem = GC.AllocateUninitializedArray<byte>(Av1FrameState<TPixel>.LfLvlLength, pinned: true);
    public readonly short[] CompTmp0 = GC.AllocateUninitializedArray<short>(128 * 128, pinned: true);
    public readonly short[] CompTmp1 = GC.AllocateUninitializedArray<short>(128 * 128, pinned: true);
    public readonly byte[] SegMask = GC.AllocateUninitializedArray<byte>(128 * 128, pinned: true);
    public readonly Av1RestorationUnit[] LrRef = new Av1RestorationUnit[3];

    public readonly byte[] PalSzUvAbove = GC.AllocateUninitializedArray<byte>(32, pinned: true);
    public readonly byte[] PalSzUvLeft = GC.AllocateUninitializedArray<byte>(32, pinned: true);
    public readonly ushort[] AlPalAbove = GC.AllocateUninitializedArray<ushort>(3 * 32 * 8, pinned: true);
    public readonly ushort[] AlPalLeft = GC.AllocateUninitializedArray<ushort>(3 * 32 * 8, pinned: true);
    public readonly ushort[] CurPal = GC.AllocateUninitializedArray<ushort>(3 * 8, pinned: true);

    public readonly int[] Coeff = GC.AllocateUninitializedArray<int>(1024, pinned: true);
    public readonly byte[] Levels = GC.AllocateUninitializedArray<byte>(34 * 32, pinned: true);
    public readonly int[] EdgeBuf = GC.AllocateUninitializedArray<int>(257, pinned: true);
    public readonly short[] CflAc = GC.AllocateUninitializedArray<short>(32 * 32, pinned: true);
    public readonly byte[] PalIdxY = GC.AllocateUninitializedArray<byte>(64 * 64, pinned: true);
    public readonly byte[] PalIdxUv = GC.AllocateUninitializedArray<byte>(64 * 64, pinned: true);
    public readonly byte[] PalOrder = GC.AllocateUninitializedArray<byte>(64 * 8, pinned: true);
    public readonly byte[] PalCtx = GC.AllocateUninitializedArray<byte>(64, pinned: true);
    public readonly Av1TxType[] TxtpMap = GC.AllocateUninitializedArray<Av1TxType>(32 * 32, pinned: true);

    // Reusable POH transform & motion-comp intermediate buffers (eliminates per-block pool churn & GC pinning).
    public readonly int[] ItxTmp = GC.AllocateUninitializedArray<int>(64 * 64, pinned: true);
    public readonly short[] McMid = GC.AllocateUninitializedArray<short>(135 * 128, pinned: true);
    public Av1PlaneBuffer<TPixel>? ScratchPlane;

    public Av1BlockContext[] EnsureAbove(int count, bool isInterFrame)
    {
        if (Above.Length < count)
        {
            int oldLen = Above.Length;
            Array.Resize(ref Above, Math.Max(count, oldLen * 2));
            for (int i = oldLen; i < Above.Length; i++)
                Above[i] = new Av1BlockContext();
        }
        for (int i = 0; i < count; i++)
            Above[i].Reset(isInterFrame);
        return Above;
    }

    public void Dispose()
    {
        Cdf.Dispose();
        ScratchPlane?.Dispose();
        ScratchPlane = null;
    }
}

/// <summary>執行緒安全、有界容量之跨工作階段共享 <see cref="Av1TileScratch{TPixel}"/> 物件池。</summary>
internal sealed class Av1TileScratchPool<TPixel> : IDisposable where TPixel : unmanaged
{
    public static readonly Av1TileScratchPool<TPixel> Shared = new();

    private const int MaxCached = 32;
    private readonly ConcurrentBag<Av1TileScratch<TPixel>> _bag = new();
    private int _count;

    public Av1TileScratch<TPixel> Rent()
    {
        if (_bag.TryTake(out Av1TileScratch<TPixel>? scratch))
        {
            Interlocked.Decrement(ref _count);
            return scratch;
        }
        return new Av1TileScratch<TPixel>();
    }

    public void Return(Av1TileScratch<TPixel> scratch)
    {
        if (Interlocked.Increment(ref _count) <= MaxCached)
        {
            _bag.Add(scratch);
            return;
        }
        Interlocked.Decrement(ref _count);
        scratch.Dispose();
    }

    public void Dispose()
    {
        while (_bag.TryTake(out Av1TileScratch<TPixel>? scratch))
        {
            Interlocked.Decrement(ref _count);
            scratch.Dispose();
        }
    }
}
