namespace Morion.Graphics;

/// <summary>
/// 控制單張影像／單幀光柵化內部是否啟用多執行緒平行化及其最大平行度；
/// 預設為單張內單執行緒（<see cref="EnableIntraImageMultiThreading"/> = <c>false</c>），
/// 最大平行度預設自動讀取硬體核心數（<see cref="Environment.ProcessorCount"/>）。
/// </summary>
public static class MorionExecutionOptions
{
    private static int s_maxDegreeOfParallelism;
    private static ParallelOptions? s_cachedParallelOptions;
    private static int s_cachedParallelDop;

    /// <summary>單張影像或單幀操作內部是否啟用多執行緒；預設為 <c>false</c>。</summary>
    public static bool EnableIntraImageMultiThreading { get; set; }

    /// <summary>
    /// 單張影像內部平行運算之最大平行度。
    /// 讀取時若尚未手動設定（或設為 <c>&lt;= 0</c>），自動回傳 <see cref="Environment.ProcessorCount"/>（至少 1）。
    /// </summary>
    public static int MaxDegreeOfParallelism
    {
        get
        {
            int configured = Volatile.Read(ref s_maxDegreeOfParallelism);
            return configured > 0 ? configured : Math.Max(1, Environment.ProcessorCount);
        }
        set
        {
            int normalized = value > 0 ? value : 0;
            Volatile.Write(ref s_maxDegreeOfParallelism, normalized);
            Volatile.Write(ref s_cachedParallelOptions, null);
        }
    }

    /// <summary>依使用者設定／硬體核心數與工作上限計算實際工作者數量。</summary>
    internal static int ResolveWorkerCount(int maxUsefulWorkers) =>
        Math.Clamp(MaxDegreeOfParallelism, 1, Math.Max(1, maxUsefulWorkers));

    /// <summary>依使用者設定／硬體核心數計算單張影像內部分帶工作者數量（至少 2，最多不超過 <see cref="MaxDegreeOfParallelism"/>）。</summary>
    internal static int ResolveHalfCoreWorkerCount()
    {
        int dop = MaxDegreeOfParallelism;
        if (dop <= 1) return 1;
        return Math.Max(2, dop >> 1);
    }

    /// <summary>取得快取之 <see cref="ParallelOptions"/>（穩態零配置；變更 <see cref="MaxDegreeOfParallelism"/> 時自動更新）。</summary>
    internal static ParallelOptions GetParallelOptions()
    {
        int dop = MaxDegreeOfParallelism;
        ParallelOptions? cached = Volatile.Read(ref s_cachedParallelOptions);
        if (cached is not null && Volatile.Read(ref s_cachedParallelDop) == dop)
        {
            return cached;
        }
        var created = new ParallelOptions { MaxDegreeOfParallelism = dop };
        Volatile.Write(ref s_cachedParallelDop, dop);
        Volatile.Write(ref s_cachedParallelOptions, created);
        return created;
    }
}
