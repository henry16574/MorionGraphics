using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 幀層級中繼資料之平行初始化與清零輔助器（避免 4K 每幀單執行緒 6–10 MB memset 瓶頸）。
/// </summary>
internal static unsafe class Av1FrameStatePool
{
    private const int ParallelThresholdBytes = 131_072;

    private struct MemsetJob
    {
        public byte* Base;
        public byte Value;
        public int TotalBytes;
        public int ChunkBytes;
    }

    public static void ClearBytes(byte[] buffer, int length)
    {
        if (length <= 0) return;
        if (length < ParallelThresholdBytes)
        {
            buffer.AsSpan(0, length).Clear();
            return;
        }
        FillBytes(buffer, 0, length);
    }

    public static void FillBytes(byte[] buffer, byte value, int length)
    {
        if (length <= 0) return;
        if (length < ParallelThresholdBytes)
        {
            buffer.AsSpan(0, length).Fill(value);
            return;
        }
        fixed (byte* p = buffer)
        {
            const int chunk = 65_536;
            int nChunks = (length + chunk - 1) / chunk;
            var job = new MemsetJob { Base = p, Value = value, TotalBytes = length, ChunkBytes = chunk };
            Av1WorkerPool.Shared.ParallelFor(nChunks, &RunMemsetChunk, null, (nint)(&job));
        }
    }

    public static void ClearBlocks(Av1RefMvBlock[] buffer, int count)
    {
        int totalBytes = count * sizeof(Av1RefMvBlock);
        if (totalBytes <= 0) return;
        if (totalBytes < ParallelThresholdBytes)
        {
            buffer.AsSpan(0, count).Clear();
            return;
        }
        fixed (Av1RefMvBlock* p = buffer)
        {
            const int chunk = 65_536;
            int nChunks = (totalBytes + chunk - 1) / chunk;
            var job = new MemsetJob { Base = (byte*)p, Value = 0, TotalBytes = totalBytes, ChunkBytes = chunk };
            Av1WorkerPool.Shared.ParallelFor(nChunks, &RunMemsetChunk, null, (nint)(&job));
        }
    }

    public static void FillSBytes(sbyte[] buffer, sbyte value, int length)
    {
        if (length <= 0) return;
        if (length < ParallelThresholdBytes)
        {
            buffer.AsSpan(0, length).Fill(value);
            return;
        }
        fixed (sbyte* p = buffer)
        {
            const int chunk = 65_536;
            int nChunks = (length + chunk - 1) / chunk;
            var job = new MemsetJob { Base = (byte*)p, Value = unchecked((byte)value), TotalBytes = length, ChunkBytes = chunk };
            Av1WorkerPool.Shared.ParallelFor(nChunks, &RunMemsetChunk, null, (nint)(&job));
        }
    }

    public static void ClearFourLfMasks(byte[] yv, byte[] yh, byte[] uvv, byte[] uvh, int nY, int nUv)
    {
        int total = (nY * 2) + (nUv * 2);
        if (total < ParallelThresholdBytes)
        {
            yv.AsSpan(0, nY).Clear();
            yh.AsSpan(0, nY).Clear();
            uvv.AsSpan(0, nUv).Clear();
            uvh.AsSpan(0, nUv).Clear();
            return;
        }
        fixed (byte* pYv = yv, pYh = yh, pUvv = uvv, pUvh = uvh)
        {
            var job = new MultiZeroJob { Yv = pYv, Yh = pYh, Uvv = pUvv, Uvh = pUvh, NY = nY, NUv = nUv };
            Av1WorkerPool.Shared.ParallelFor(4, &RunMultiZero, null, (nint)(&job));
        }
    }

    private struct MultiZeroJob
    {
        public byte* Yv, Yh, Uvv, Uvh;
        public int NY, NUv;
    }

    private static void RunMultiZero(int idx, object? _, nint statePtr)
    {
        MultiZeroJob* j = (MultiZeroJob*)statePtr;
        switch (idx)
        {
            case 0: Unsafe.InitBlockUnaligned(j->Yv, 0, (uint)j->NY); break;
            case 1: Unsafe.InitBlockUnaligned(j->Yh, 0, (uint)j->NY); break;
            case 2: Unsafe.InitBlockUnaligned(j->Uvv, 0, (uint)j->NUv); break;
            case 3: Unsafe.InitBlockUnaligned(j->Uvh, 0, (uint)j->NUv); break;
        }
    }

    private static void RunMemsetChunk(int idx, object? _, nint statePtr)
    {
        MemsetJob* j = (MemsetJob*)statePtr;
        int start = idx * j->ChunkBytes;
        int len = Math.Min(j->ChunkBytes, j->TotalBytes - start);
        if (len > 0)
            Unsafe.InitBlockUnaligned(j->Base + start, j->Value, (uint)len);
    }

    /// <summary>同時平行清零 `LfMask` 4 陣列與 `RefMvs._blocks`。</summary>
    public static void InitFrameMetadataParallel(
        byte[] yv, byte[] yh, byte[] uvv, byte[] uvh, int nY, int nUv,
        Av1RefMvBlock[]? refBlocks, int nRefBlocks)
    {
        if (refBlocks is null || nRefBlocks <= 0)
        {
            ClearFourLfMasks(yv, yh, uvv, uvh, nY, nUv);
            return;
        }
        int totalBytes = (nY * 2) + (nUv * 2) + (nRefBlocks * sizeof(Av1RefMvBlock));
        if (totalBytes < ParallelThresholdBytes)
        {
            yv.AsSpan(0, nY).Clear();
            yh.AsSpan(0, nY).Clear();
            uvv.AsSpan(0, nUv).Clear();
            uvh.AsSpan(0, nUv).Clear();
            refBlocks.AsSpan(0, nRefBlocks).Clear();
            return;
        }
        fixed (byte* pYv = yv, pYh = yh, pUvv = uvv, pUvh = uvh)
        fixed (Av1RefMvBlock* pRef = refBlocks)
        {
            var job = new InitAllJob { Yv = pYv, Yh = pYh, Uvv = pUvv, Uvh = pUvh, Ref = (byte*)pRef, NY = nY, NUv = nUv, RefBytes = nRefBlocks * sizeof(Av1RefMvBlock) };
            Av1WorkerPool.Shared.ParallelFor(8, &RunInitAll, null, (nint)(&job));
        }
    }

    private struct InitAllJob
    {
        public byte* Yv, Yh, Uvv, Uvh, Ref;
        public int NY, NUv, RefBytes;
    }

    private static void RunInitAll(int idx, object? _, nint statePtr)
    {
        InitAllJob* j = (InitAllJob*)statePtr;
        switch (idx)
        {
            case 0: Unsafe.InitBlockUnaligned(j->Yv, 0, (uint)j->NY); break;
            case 1: Unsafe.InitBlockUnaligned(j->Yh, 0, (uint)j->NY); break;
            case 2: Unsafe.InitBlockUnaligned(j->Uvv, 0, (uint)j->NUv); break;
            case 3: Unsafe.InitBlockUnaligned(j->Uvh, 0, (uint)j->NUv); break;
            default:
            {
                // Split RefMvs._blocks across 4 tasks (indices 4..7)
                int slice = idx - 4;
                int part = (j->RefBytes + 3) / 4;
                int start = slice * part;
                int len = Math.Min(part, j->RefBytes - start);
                if (len > 0)
                    Unsafe.InitBlockUnaligned(j->Ref + start, 0, (uint)len);
                break;
            }
        }
    }
}
