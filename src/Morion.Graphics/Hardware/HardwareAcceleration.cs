using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware;

public enum HardwareCodecMode : byte
{
    Auto = 0,
    PreferHardware = 1,
    SoftwareOnly = 2,
    HardwareOnly = 3
}

public readonly record struct CodecOptions(
    HardwareCodecMode Mode = HardwareCodecMode.Auto,
    int Quality = 90,
    JpegSubsampling JpegSubsampling = JpegSubsampling.Yuv444,
    bool ApplyExifOrientation = true,
    RectI? Subset = null,
    PointI? TargetSize = null,
    bool PngAdaptiveFilter = true,
    bool JpegProgressive = false,
    bool JpegOptimizeHuffman = false,
    PngColorMode PngColorMode = PngColorMode.Auto,
    CompressionLevel PngCompressionLevel = CompressionLevel.Optimal,
    int PngMaxDegreeOfParallelism = 1)
{
    public static CodecOptions Default => new(HardwareCodecMode.Auto, 90);
}

public readonly record struct CodecExecutionInfo(
    bool UsedHardware,
    string BackendName,
    ImageFormat Format,
    long ElapsedMicroseconds);

/// <summary>目前執行平台之硬體加速能力與純軟體自動回退狀態快照。</summary>
public readonly record struct HardwareCapabilities(
    string Platform,
    bool HardwareRenderingEnabled,
    bool HardwareRenderingAvailable,
    string RendererBackendName,
    bool HardwareCodecsEnabled,
    bool HardwareCodecsAvailable,
    string CodecBackendName,
    bool SoftwareFallbackReady,
    SkslTargetLanguage PreferredSkslTarget);

/// <summary>
/// 全域硬體加速開關與後端註冊管理員（支援即時開關切換硬體編解碼與 GPU 2D 渲染）。
/// </summary>
public static class HardwareAcceleration
{
    private static readonly Lock Sync = new();
    private static volatile bool _enableHardwareCodecs = true;
    private static volatile bool _enableHardwareRendering = true;
    private static IHardwareImageCodec? _codecProvider;
    private static IHardwareGraphicsBackendFactory? _backendFactory;

    public static bool EnableHardwareCodecs
    {
        get => _enableHardwareCodecs;
        set => _enableHardwareCodecs = value;
    }

    public static bool EnableHardwareRendering
    {
        get => _enableHardwareRendering;
        set => _enableHardwareRendering = value;
    }

    public static bool IsHardwareCodecAvailable
    {
        get
        {
            IHardwareImageCodec? p;
            lock (Sync) p = _codecProvider;
            return p is not null && p.IsAvailable;
        }
    }

    public static bool IsHardwareRenderingAvailable
    {
        get
        {
            IHardwareGraphicsBackendFactory? f;
            lock (Sync) f = _backendFactory;
            return f is not null && f.IsAvailable;
        }
    }

    public static string HardwareCodecBackendName
    {
        get
        {
            IHardwareImageCodec? p;
            lock (Sync) p = _codecProvider;
            return p is not null && p.IsAvailable ? p.BackendName : "None";
        }
    }

    public static string HardwareRendererName
    {
        get
        {
            IHardwareGraphicsBackendFactory? f;
            lock (Sync) f = _backendFactory;
            return f is not null && f.IsAvailable ? f.BackendName : "None";
        }
    }

    public static void RegisterCodecProvider(IHardwareImageCodec? provider)
    {
        lock (Sync) _codecProvider = provider;
    }

    /// <summary>僅當尚未註冊硬體影像編解碼器時才註冊，絕不覆寫使用者手動註冊的實作。</summary>
    public static bool RegisterCodecProviderIfUnset(IHardwareImageCodec? provider)
    {
        if (provider is null) return false;
        lock (Sync)
        {
            if (_codecProvider is not null) return false;
            _codecProvider = provider;
            return true;
        }
    }

    public static void RegisterGraphicsBackendFactory(IHardwareGraphicsBackendFactory? factory)
    {
        lock (Sync) _backendFactory = factory;
    }

    /// <summary>僅當尚未註冊硬體繪圖後端工廠時才註冊，絕不覆寫使用者手動註冊的實作。</summary>
    public static bool RegisterGraphicsBackendFactoryIfUnset(IHardwareGraphicsBackendFactory? factory)
    {
        if (factory is null) return false;
        lock (Sync)
        {
            if (_backendFactory is not null) return false;
            _backendFactory = factory;
            return true;
        }
    }

    public static bool ShouldUseHardwareCodec(HardwareCodecMode mode) => mode switch
    {
        HardwareCodecMode.Auto => _enableHardwareCodecs,
        HardwareCodecMode.PreferHardware => true,
        HardwareCodecMode.SoftwareOnly => false,
        HardwareCodecMode.HardwareOnly => true,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported HardwareCodecMode.")
    };

    internal static IHardwareImageCodec? GetCodecProvider()
    {
        lock (Sync) return _codecProvider;
    }

    internal static IHardwareGraphicsBackendFactory? GetBackendFactory()
    {
        lock (Sync) return _backendFactory;
    }

    public static bool TryCreateHardwareBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!_enableHardwareRendering) return false;
        IHardwareGraphicsBackendFactory? factory = GetBackendFactory();
        return factory is not null && factory.IsAvailable && factory.TryCreateBackend(width, height, out backend);
    }

    /// <summary>取得當前平台硬體繪圖／編解碼能力及純軟體回退狀態。</summary>
    public static HardwareCapabilities GetCapabilities()
    {
        string platform = OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsMacOS() ? "macOS"
            : OperatingSystem.IsAndroid() ? "Android"
            : OperatingSystem.IsLinux() ? (AndroidHostEnvironment.IsAndroidBionicHost() ? "Android" : "Linux")
            : "Other";

        SkslTargetLanguage skslTarget = OperatingSystem.IsWindows() ? SkslTargetLanguage.Hlsl
            : OperatingSystem.IsMacOS() ? SkslTargetLanguage.Msl
            : SkslTargetLanguage.GlslEs300;

        return new HardwareCapabilities(
            Platform: platform,
            HardwareRenderingEnabled: _enableHardwareRendering,
            HardwareRenderingAvailable: IsHardwareRenderingAvailable,
            RendererBackendName: HardwareRendererName,
            HardwareCodecsEnabled: _enableHardwareCodecs,
            HardwareCodecsAvailable: IsHardwareCodecAvailable,
            CodecBackendName: HardwareCodecBackendName,
            SoftwareFallbackReady: true,
            PreferredSkslTarget: skslTarget);
    }
}
