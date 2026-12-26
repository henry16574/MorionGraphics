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

    private static readonly object PohMarker = new();
    private static readonly ConditionalWeakTable<T[], object> PohArrays = new();
    private static readonly Bucket[] Buckets = CreateBuckets();

    static Av1PinnedPool()
    {
        Gen2GcTrimCallback.Register(TrimLargeBucketsOnGen2);
    }

    private sealed class Bucket(int capacity, bool isLargeLoh)
    {
        public readonly Lock Sync = new();
        public readonly T[]?[] Items = capacity > 0 ? new T[capacity][] : [];
        public readonly bool IsLargeLoh = isLargeLoh;
        public int Count;
    }

    private sealed class Gen2GcTrimCallback
    {
        private readonly Action _callback;
        private Gen2GcTrimCallback(Action callback) => _callback = callback;
        public static void Register(Action callback) => _ = new Gen2GcTrimCallback(callback);

        ~Gen2GcTrimCallback()
        {
            if (!Environment.HasShutdownStarted && !AppDomain.CurrentDomain.IsFinalizingForUnload())
            {
                _callback();
                GC.ReRegisterForFinalize(this);
            }
        }
    }

    private static Bucket[] CreateBuckets()
    {
        var arr = new Bucket[BucketCount];
        int elemSize = Unsafe.SizeOf<T>();
        for (int i = 0; i < BucketCount; i++)
        {
            long bucketBytes = (1L << (MinLog2 + i)) * elemSize;
            int cap = bucketBytes < PohMaxBytes ? 32
                    : bucketBytes <= 262_144 ? 16
                    : bucketBytes <= 4_194_304 ? 12
                    : bucketBytes <= 16_777_216 ? 6
                    : bucketBytes <= 67_108_864 ? 2
                    : 0;
            arr[i] = new Bucket(cap, isLargeLoh: bucketBytes >= PohMaxBytes);
        }
        return arr;
    }

    private static void TrimLargeBucketsOnGen2()
    {
        for (int i = 0; i < Buckets.Length; i++)
        {
            Bucket b = Buckets[i];
            if (!b.IsLargeLoh || b.Items.Length == 0) continue;
            if (!b.Sync.TryEnter()) continue;
            try
            {
                int target = b.Count >> 1;
                while (b.Count > target)
                {
                    b.Items[--b.Count] = null;
                }
            }
            finally
            {
                b.Sync.Exit();
            }
        }
    }

    /// <summary>主動釋放池中閒置緩衝區，避免偶發高解析度尖峰永久佔用記憶體水位。</summary>
    public static void Trim(bool includePoh = false)
    {
        for (int i = 0; i < Buckets.Length; i++)
        {
            Bucket b = Buckets[i];
            if (!includePoh && !b.IsLargeLoh) continue;
            if (b.Items.Length == 0) continue;
            lock (b.Sync)
            {
                while (b.Count > 0)
                {
                    b.Items[--b.Count] = null;
                }
            }
        }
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

    /// <summary>向物件池租用至少包含 <paramref name="minLength"/> 個元素之陣列（小於 85 KB 配置於 POH，不自動歸零）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T[] Rent(int minLength)
    {
        if (minLength <= 0) return [];
        int idx = GetBucketIndex(minLength);
        if ((uint)idx >= BucketCount)
        {
            bool pinOversized = (long)minLength * Unsafe.SizeOf<T>() < PohMaxBytes;
            T[] oversized = GC.AllocateUninitializedArray<T>(minLength, pinned: pinOversized);
            if (pinOversized) PohArrays.TryAdd(oversized, PohMarker);
            return oversized;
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
        T[] allocated = GC.AllocateUninitializedArray<T>(size, pinned: pinOnPoh);
        if (pinOnPoh) PohArrays.TryAdd(allocated, PohMarker);
        return allocated;
    }

    /// <summary>歸還由 <see cref="Rent"/> 取得之陣列；非 2 的冪次、非 POH（針對小尺寸桶）或超過上限之陣列將安全忽略。</summary>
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
        if (!bucket.IsLargeLoh && !PohArrays.TryGetValue(array, out _)) return;

        lock (bucket.Sync)
        {
            if (bucket.Count < bucket.Items.Length)
                bucket.Items[bucket.Count++] = array;
        }
    }

    /// <summary>取得固定陣列之原生指標（強制驗證陣列確實由 POH 釘選配置，防止傳入一般 SOH 可搬移陣列造成 GC 指標懸空）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe T* GetPinnedPointer(T[] array)
    {
        ArgumentNullException.ThrowIfNull(array);
        if ((long)array.Length * Unsafe.SizeOf<T>() >= PohMaxBytes || !PohArrays.TryGetValue(array, out _))
        {
            throw new InvalidOperationException(
                $"Array (length {array.Length}) was not allocated on the Pinned Object Heap via Av1PinnedPool<{typeof(T).Name}>.Rent.");
        }
        return (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
    }
}
