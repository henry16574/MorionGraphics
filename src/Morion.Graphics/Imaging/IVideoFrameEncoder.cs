using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>視訊影格編碼器初始化組態（與具體容器格式及編碼實作解耦）。</summary>
public readonly record struct VideoEncodeConfig(
    string CodecFourCc,
    int Width,
    int Height,
    int FpsNumerator = 30,
    int FpsDenominator = 1,
    int BitrateBps = 4_000_000,
    int Quality = 80,
    int KeyFrameInterval = 30,
    bool LowLatency = true,
    PixelFormat InputFormat = PixelFormat.Rgba8888,
    bool PreferHardware = true);

/// <summary>單一已編碼視訊影格封包與時序中繼資料。</summary>
public readonly record struct EncodedVideoFrame(
    ReadOnlyMemory<byte> Payload,
    long Pts,
    long Dts,
    bool IsKeyFrame,
    ReadOnlyMemory<byte> CodecConfiguration = default);

/// <summary>
/// 單一視訊軌逐影格編碼器契約（供硬體／軟體編碼外掛與封裝器解耦）。
/// </summary>
public interface IVideoFrameEncoder : IDisposable
{
    /// <summary>編碼器輸出之 FourCC（例如 <c>avc1</c>、<c>hvc1</c>、<c>av01</c>）。</summary>
    string CodecFourCc { get; }

    /// <summary>指示此編碼器是否為硬體加速實作。</summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>編碼器產生之容器組態資料（例如 <c>avcC</c>、<c>hvcC</c>、<c>av1C</c>）；尚未產生時為空。</summary>
    ReadOnlyMemory<byte> CodecConfiguration { get; }

    /// <summary>套用編碼組態與尺寸、影格率、位元率等參數。</summary>
    bool TryConfigure(in VideoEncodeConfig config);

    /// <summary>編碼單一輸入像素緩衝為壓縮視訊封包。</summary>
    bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded);

    /// <summary>排出編碼器內部管線中尚未輸出之延遲影格。</summary>
    bool TryFlush(out EncodedVideoFrame encoded);
}

/// <summary>建立指定 FourCC 視訊影格編碼器之工廠契約。</summary>
public interface IVideoFrameEncoderFactory
{
    /// <summary>此工廠支援之編碼器 FourCC。</summary>
    string CodecFourCc { get; }

    /// <summary>指示此工廠建立之編碼器是否為硬體加速實作。</summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>建立新的未組態 <see cref="IVideoFrameEncoder"/> 實例。</summary>
    IVideoFrameEncoder CreateEncoder();
}

/// <summary>
/// 執行緒安全、零反射且支援優先權與硬體／軟體退回（Fallback）之視訊影格編碼器註冊表（相容 NativeAOT）。
/// </summary>
public static class VideoEncoderRegistry
{
    /// <summary>硬體加速編碼器之預設註冊優先權（高於軟體編碼器）。</summary>
    public const int DefaultHardwarePriority = 100;

    /// <summary>軟體編碼器之預設註冊優先權。</summary>
    public const int DefaultSoftwarePriority = 0;

    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, List<(int Priority, long Order, IVideoFrameEncoderFactory Factory)>> Factories = new(StringComparer.Ordinal);
    private static long s_nextOrder;

    /// <summary>
    /// 依工廠是否為硬體加速使用預設優先權（硬體 <see cref="DefaultHardwarePriority"/>、軟體 <see cref="DefaultSoftwarePriority"/>）註冊編碼器工廠。
    /// </summary>
    public static void Register(IVideoFrameEncoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Register(factory, GetDefaultPriority(factory));
    }

    /// <summary>以指定優先權（數值越高越優先嘗試）註冊視訊影格編碼器工廠。</summary>
    public static void Register(IVideoFrameEncoderFactory factory, int priority)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ValidateFourCc(factory.CodecFourCc, nameof(factory));

        lock (Sync)
        {
            if (!Factories.TryGetValue(factory.CodecFourCc, out var list))
            {
                list = new List<(int Priority, long Order, IVideoFrameEncoderFactory Factory)>(2);
                Factories[factory.CodecFourCc] = list;
            }

            RemoveFactoryEntries(list, factory);
            list.Add((priority, s_nextOrder++, factory));
            list.Sort(static (a, b) =>
            {
                int cmp = b.Priority.CompareTo(a.Priority);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });
        }
    }

    /// <summary>
    /// 僅當指定 FourCC 尚未註冊任何編碼器工廠時，依硬體／軟體預設優先權註冊。
    /// </summary>
    public static bool RegisterIfUnset(IVideoFrameEncoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return RegisterIfUnset(factory, GetDefaultPriority(factory));
    }

    /// <summary>僅當指定 FourCC 尚未註冊任何視訊影格編碼器工廠時才以指定優先權註冊，絕不覆寫既有實作。</summary>
    public static bool RegisterIfUnset(IVideoFrameEncoderFactory factory, int priority)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ValidateFourCc(factory.CodecFourCc, nameof(factory));

        lock (Sync)
        {
            if (Factories.TryGetValue(factory.CodecFourCc, out var existing) && existing.Count > 0)
                return false;

            Factories[factory.CodecFourCc] = [(priority, s_nextOrder++, factory)];
            return true;
        }
    }

    /// <summary>取消註冊指定工廠實例（不影響同 FourCC 之其他備援工廠）。</summary>
    public static bool Unregister(IVideoFrameEncoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (Sync)
        {
            if (!Factories.TryGetValue(factory.CodecFourCc, out var list))
                return false;

            int removed = RemoveFactoryEntries(list, factory);
            if (list.Count == 0)
                Factories.Remove(factory.CodecFourCc);
            return removed > 0;
        }
    }

    /// <summary>取消註冊指定 FourCC 之所有視訊影格編碼器工廠。</summary>
    public static bool Unregister(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            return false;

        lock (Sync)
            return Factories.Remove(codecFourCc);
    }

    /// <summary>查詢指定 FourCC 是否已註冊任何編碼器工廠。</summary>
    public static bool IsRegistered(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            return false;

        lock (Sync)
            return Factories.TryGetValue(codecFourCc, out var list) && list.Count > 0;
    }

    /// <summary>嘗試為指定 FourCC 建立優先權最高之視訊影格編碼器實例。</summary>
    public static bool TryCreateEncoder(string codecFourCc, [NotNullWhen(true)] out IVideoFrameEncoder? encoder)
    {
        encoder = null;
        if (string.IsNullOrWhiteSpace(codecFourCc))
            return false;

        IVideoFrameEncoderFactory? factory;
        lock (Sync)
        {
            if (!Factories.TryGetValue(codecFourCc, out var list) || list.Count == 0)
                return false;
            factory = list[0].Factory;
        }

        encoder = factory.CreateEncoder();
        return encoder is not null;
    }

    /// <summary>
    /// 依 <see cref="VideoEncodeConfig.PreferHardware"/> 與優先權順序建立並組態符合條件之編碼器；
    /// 若候選編碼器拒絕組態，將立即處置並退回嘗試下一個已註冊工廠。
    /// </summary>
    public static bool TryCreateConfiguredEncoder(
        in VideoEncodeConfig config,
        [NotNullWhen(true)] out IVideoFrameEncoder? encoder)
    {
        encoder = null;
        if (string.IsNullOrWhiteSpace(config.CodecFourCc))
            return false;

        IVideoFrameEncoderFactory[] snapshot;
        lock (Sync)
        {
            if (!Factories.TryGetValue(config.CodecFourCc, out var list) || list.Count == 0)
                return false;

            snapshot = new IVideoFrameEncoderFactory[list.Count];
            for (int i = 0; i < list.Count; i++)
                snapshot[i] = list[i].Factory;
        }

        if (config.PreferHardware)
            return TryConfigureFromSnapshot(snapshot, in config, filterHardware: null, out encoder);

        if (TryConfigureFromSnapshot(snapshot, in config, filterHardware: false, out encoder))
            return true;

        return TryConfigureFromSnapshot(snapshot, in config, filterHardware: true, out encoder);
    }

    private static bool TryConfigureFromSnapshot(
        IVideoFrameEncoderFactory[] snapshot,
        in VideoEncodeConfig config,
        bool? filterHardware,
        [NotNullWhen(true)] out IVideoFrameEncoder? encoder)
    {
        encoder = null;
        for (int i = 0; i < snapshot.Length; i++)
        {
            IVideoFrameEncoderFactory factory = snapshot[i];
            if (filterHardware.HasValue && factory.IsHardwareAccelerated != filterHardware.Value)
                continue;

            IVideoFrameEncoder? candidate = factory.CreateEncoder();
            if (candidate is null)
                continue;

            try
            {
                if (candidate.TryConfigure(in config))
                {
                    encoder = candidate;
                    return true;
                }
            }
            catch
            {
                candidate.Dispose();
                throw;
            }

            candidate.Dispose();
        }

        return false;
    }

    private static int GetDefaultPriority(IVideoFrameEncoderFactory factory) =>
        factory.IsHardwareAccelerated ? DefaultHardwarePriority : DefaultSoftwarePriority;

    private static void ValidateFourCc(string? codecFourCc, string paramName)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", paramName);
    }

    private static int RemoveFactoryEntries(
        List<(int Priority, long Order, IVideoFrameEncoderFactory Factory)> list,
        IVideoFrameEncoderFactory factory)
    {
        int removed = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i].Factory, factory))
            {
                list.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }
}
