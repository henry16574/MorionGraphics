using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// 專供 AV1 解碼引擎使用之有界混合式緩衝區物件池（小型熱資料配置於 <b>POH</b>，大型平面配置於非歸零 <b>LOH</b>）。
/// <para>
/// 以 <see cref="GC.AllocateUninitializedArray{T}(int, bool)"/> 跳過預設清零成本：
/// 小於 85 KB 之熱陣列設為 <c>pinned: true</c>（POH 永不搬移、零 Pinning Handle）；
/// 大於等於 85 KB 之影像平面設為 <c>pinned: false</c>（避免大量 POH 記憶體壓縮 .NET Workstation GC 之動態 Gen2/LOH 預算）。
/// 桶容量依據 8 槽位 DPB + 6 幀管線深度調校，避免高解析度串流溢桶觸發重複配置。
/// </para>
/// </summary>
internal static class Av1PinnedPool<T> where T : unmanaged
{
    private const int MinLog2 = 6;   // 64 elements
    private const int MaxLog2 = 27;  // 134,217,728 elements
    private const int BucketCount = MaxLog2 - MinLog2 + 1;
    private const long PohMaxBytes = 85_000;

    private static readonly Bucket[] Buckets = CreateBuckets();

    private sealed class Bucket(int capacity)
    {
        public readonly Lock Sync = new();
        public readonly T[]?[] Items = capacity > 0 ? new T[capacity][] : [];
        public int Count;
    }

    private static Bucket[] CreateBuckets()
    {
        var arr = new Bucket[BucketCount];
        int elemSize = Unsafe.SizeOf<T>();
        for (int i = 0; i < BucketCount; i++)
        {
            long bucketBytes = (1L << (MinLog2 + i)) * elemSize;
            int cap = bucketBytes <= 262_144 ? 48
                    : bucketBytes <= 4_194_304 ? 32
                    : bucketBytes <= 16_777_216 ? 24
                    : bucketBytes <= 67_108_864 ? 8
                    : 0;
            arr[i] = new Bucket(cap);
        }
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetBucketIndex(int minLength)
    {
        if (minLength <= 0) return 0;
        uint v = (uint)minLength;
        int log2 = 31 - BitOperations.LeadingZeroCount(v);
        if ((v & (v - 1)) != 0) log2++;
        int idx = log2 - MinLog2;
        return idx < 0 ? 0 : idx;
    }

    /// <summary>向 POH 物件池租用至少包含 <paramref name="minLength"/> 個元素之固定記憶體陣列（不自動歸零）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T[] Rent(int minLength)
    {
        if (minLength <= 0) return [];
        int idx = GetBucketIndex(minLength);
        if ((uint)idx >= BucketCount)
        {
            bool pinOversized = (long)minLength * Unsafe.SizeOf<T>() < PohMaxBytes;
            return GC.AllocateUninitializedArray<T>(minLength, pinned: pinOversized);
        }

        Bucket bucket = Buckets[idx];
        if (bucket.Items.Length != 0)
        {
            lock (bucket.Sync)
            {
                if (bucket.Count > 0)
                {
                    int top = --bucket.Count;
                    T[]? rented = bucket.Items[top];
                    bucket.Items[top] = null;
                    if (rented is not null)
                        return rented;
                }
            }
        }

        int size = 1 << (MinLog2 + idx);
        bool pinOnPoh = (long)size * Unsafe.SizeOf<T>() < PohMaxBytes;
        return GC.AllocateUninitializedArray<T>(size, pinned: pinOnPoh);
    }

    /// <summary>歸還由 <see cref="Rent"/> 取得之固定記憶體陣列；非 2 的冪次或超過上限之陣列將安全忽略。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(T[]? array)
    {
        if (array is null || array.Length == 0) return;
        uint len = (uint)array.Length;
        if ((len & (len - 1)) != 0) return;
        int idx = BitOperations.TrailingZeroCount(len) - MinLog2;
        if ((uint)idx >= BucketCount) return;

        Bucket bucket = Buckets[idx];
        if (bucket.Items.Length == 0) return;

        lock (bucket.Sync)
        {
            if (bucket.Count < bucket.Items.Length)
                bucket.Items[bucket.Count++] = array;
        }
    }

    /// <summary>取得固定陣列之原生指標（僅限小於 85 KB 之 POH 陣列於存活期間無需 <c>fixed</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe T* GetPinnedPointer(T[] array)
    {
        if ((long)array.Length * Unsafe.SizeOf<T>() >= PohMaxBytes)
            throw new InvalidOperationException($"Array length {array.Length} exceeds POH pinned pool threshold ({PohMaxBytes} bytes).");
        return (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
    }
}
