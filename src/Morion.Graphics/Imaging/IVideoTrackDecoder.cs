using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging;

/// <summary>視訊／影像序列軌解碼器初始化設定（與具體容器格式解耦）。</summary>
public readonly record struct VideoTrackConfig(
    string CodecFourCc,
    int Width,
    int Height,
    ReadOnlyMemory<byte> CodecConfiguration,
    int MatrixCoefficients = 6,
    bool FullRange = true,
    bool HasColorInfo = false);

/// <summary>
/// 單一視訊／影像序列軌逐封包解碼器契約（供 <c>Morion.Graphics.Video</c> 與編解碼外掛解耦）。
/// </summary>
public interface IVideoTrackDecoder : IDisposable
{
    string CodecFourCc { get; }

    /// <summary>套用軌道設定與編解碼器組態資料（例如 <c>av1C</c>）。</summary>
    bool TryConfigure(in VideoTrackConfig config);

    /// <summary>解碼單一壓縮影格封包為 <see cref="RgbaImage"/>。</summary>
    bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame);

    /// <summary>解碼單一壓縮影格封包為高位深／指定格式 <see cref="Pixmap"/>（保留 10/12-bit 視訊精度）。</summary>
    bool TryDecodeFramePixmap(ReadOnlySpan<byte> packetBytes, PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? frame)
    {
        frame = null;
        if (!TryDecodeFrame(packetBytes, out RgbaImage? rgba) || rgba is null) return false;
        Pixmap basePm = Pixmap.FromRgbaImage(rgba);
        frame = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
            ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
            : basePm;
        return true;
    }

    /// <summary>解碼單一壓縮影格封包並直接寫入呼叫端提供之重用 <see cref="RgbaImage"/> 緩衝區（零 RGBA 配置）。</summary>
    bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        if (!TryDecodeFrame(packetBytes, out RgbaImage? frame) || frame is null) return false;
        if (frame.Width != destination.Width || frame.Height != destination.Height) return false;
        frame.RgbaPixels.CopyTo(destination.RgbaPixels, 0);
        return true;
    }

    /// <summary>指示解碼器是否支援單色輔助 Alpha 平面解碼（如軟體 AV1 <c>avis</c> 透明軌）。</summary>
    bool SupportsAlphaPlane => false;

    /// <summary>解碼單色輔助 Alpha 封包並套用至目標影像的 Alpha 通道。</summary>
    bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true);

    /// <summary>重置內部參考影格池與解碼上下文。</summary>
    void Reset();

    /// <summary>指示解碼器是否支援非同步多幀管線預取（Submit / Receive）。</summary>
    bool SupportsPipelinedDecoding => false;

    /// <summary>管線預取之建議佇列深度（僅在 <see cref="SupportsPipelinedDecoding"/> 為 <c>true</c> 時生效）。</summary>
    int PreferredPrefetchDepth => 1;

    /// <summary>將封包提交至背景解碼管線（零阻塞）。</summary>
    bool TrySubmitPacket(ReadOnlyMemory<byte> packetBytes) => false;

    /// <summary>將封包提交至背景解碼管線，並回報該封包是否實際產出可見輸出影格（隱藏 AltRef 幀為 <c>false</c>）。</summary>
    bool TrySubmitPacket(ReadOnlyMemory<byte> packetBytes, out bool producedVisibleFrame)
    {
        bool ok = TrySubmitPacket(packetBytes);
        producedVisibleFrame = ok;
        return ok;
    }

    /// <summary>依提交順序取得下一個已完成解碼之 <see cref="RgbaImage"/>。</summary>
    bool TryReceiveFrame([NotNullWhen(true)] out RgbaImage? frame)
    {
        frame = null;
        return false;
    }

    /// <summary>依提交順序取得下一個已完成解碼之影格並寫入重用緩衝區（零 RGBA 配置）。</summary>
    bool TryReceiveFrameInto(RgbaImage destination) => false;

    /// <summary>解碼單一影格封包並直接寫入呼叫端任意 <see cref="PixelFormat"/> 與列跨距之 <paramref name="destination"/>（零每幀配置）。</summary>
    bool TryDecodeFramePixmapInto(
        ReadOnlySpan<byte> packetBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info) =>
        SoftwareCodecSpanFallback.TryDecodeVideoFramePixmapIntoDefault(this, packetBytes, destination, targetFormat, destinationRowBytes, out info);
    /// <summary>從非同步管線取得下一個已完成影格並直寫呼叫端任意 <see cref="PixelFormat"/> 與列跨距之 <paramref name="destination"/>。</summary>
    bool TryReceiveFramePixmapInto(Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
    {
        info = default;
        return false;
    }
}

/// <summary>建立指定 FourCC 視訊軌解碼器之工廠契約。</summary>
public interface IVideoTrackDecoderFactory
{
    string CodecFourCc { get; }
    IVideoTrackDecoder CreateDecoder();
}

/// <summary>執行緒安全、零反射且支援優先權與自動退回（Fallback）之視訊軌解碼器註冊表（相容 NativeAOT）。</summary>
public static class VideoCodecRegistry
{
    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, List<(int Priority, IVideoTrackDecoderFactory Factory)>> Factories = new(StringComparer.Ordinal);

    /// <summary>以預設優先權（0）註冊指定 FourCC 之視訊軌解碼器工廠。</summary>
    public static void Register(IVideoTrackDecoderFactory factory) => Register(factory, priority: 0);

    /// <summary>以指定優先權（數值越高越優先嘗試）註冊視訊軌解碼器工廠。</summary>
    public static void Register(IVideoTrackDecoderFactory factory, int priority)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (string.IsNullOrWhiteSpace(factory.CodecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", nameof(factory));

        lock (Sync)
        {
            if (!Factories.TryGetValue(factory.CodecFourCc, out var list))
            {
                list = new List<(int Priority, IVideoTrackDecoderFactory Factory)>(2);
                Factories[factory.CodecFourCc] = list;
            }
            list.RemoveAll(entry => ReferenceEquals(entry.Factory, factory));
            list.Add((priority, factory));
            list.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }
    }

    /// <summary>僅當指定 FourCC 尚未註冊任何視訊軌解碼器工廠時才註冊，絕不覆寫使用者手動註冊的實作。</summary>
    public static bool RegisterIfUnset(IVideoTrackDecoderFactory factory, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (string.IsNullOrWhiteSpace(factory.CodecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", nameof(factory));

        lock (Sync)
        {
            if (Factories.TryGetValue(factory.CodecFourCc, out var existing) && existing.Count > 0)
                return false;
            Factories[factory.CodecFourCc] = [(priority, factory)];
            return true;
        }
    }

    /// <summary>取消註冊指定工廠實例（不影響同 FourCC 之其他備援工廠）。</summary>
    public static bool Unregister(IVideoTrackDecoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (Sync)
        {
            if (!Factories.TryGetValue(factory.CodecFourCc, out var list)) return false;
            int removed = list.RemoveAll(entry => ReferenceEquals(entry.Factory, factory));
            if (list.Count == 0) Factories.Remove(factory.CodecFourCc);
            return removed > 0;
        }
    }

    /// <summary>取消註冊指定 FourCC 之所有視訊軌解碼器工廠。</summary>
    public static bool Unregister(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc)) return false;
        lock (Sync)
            return Factories.Remove(codecFourCc);
    }

    /// <summary>查詢指定 FourCC 是否已註冊。</summary>
    public static bool IsRegistered(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc)) return false;
        lock (Sync)
            return Factories.TryGetValue(codecFourCc, out var list) && list.Count > 0;
    }

    /// <summary>嘗試為指定 FourCC 建立優先權最高之視訊軌解碼器實例。</summary>
    public static bool TryCreateDecoder(string codecFourCc, [NotNullWhen(true)] out IVideoTrackDecoder? decoder)
    {
        decoder = null;
        if (string.IsNullOrWhiteSpace(codecFourCc)) return false;

        IVideoTrackDecoderFactory? factory;
        lock (Sync)
        {
            if (!Factories.TryGetValue(codecFourCc, out var list) || list.Count == 0)
                return false;
            factory = list[0].Factory;
        }

        decoder = factory.CreateDecoder();
        return decoder is not null;
    }

    /// <summary>
    /// 依優先權由高至低嘗試建立並組態符合條件之解碼器（若高優先權如硬體 GPU 拒絕 10-bit/Profile/Alpha，自動退回至備援軟體解碼器）。
    /// </summary>
    public static bool TryCreateConfiguredDecoder(
        in VideoTrackConfig config,
        [NotNullWhen(true)] out IVideoTrackDecoder? decoder,
        bool requireAlpha = false)
    {
        decoder = null;
        if (string.IsNullOrWhiteSpace(config.CodecFourCc)) return false;

        IVideoTrackDecoderFactory[] snapshot;
        lock (Sync)
        {
            if (!Factories.TryGetValue(config.CodecFourCc, out var list) || list.Count == 0)
                return false;
            snapshot = new IVideoTrackDecoderFactory[list.Count];
            for (int i = 0; i < list.Count; i++)
                snapshot[i] = list[i].Factory;
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            IVideoTrackDecoder? cand = snapshot[i].CreateDecoder();
            if (cand is null) continue;
            if ((!requireAlpha || cand.SupportsAlphaPlane) && cand.TryConfigure(in config))
            {
                decoder = cand;
                return true;
            }
            cand.Dispose();
        }
        return false;
    }
}

public interface IVisibilityReportingVideoTrackDecoder { bool LastSubmitProducedVisibleFrame { get; } }
