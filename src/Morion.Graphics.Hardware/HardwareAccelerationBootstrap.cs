using System.Runtime.CompilerServices;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Hardware.Video;
using Morion.Graphics.Imaging;

[assembly: Morion.Graphics.MorionPluginInitializer(typeof(Morion.Graphics.Hardware.HardwareAccelerationBootstrap), nameof(Morion.Graphics.Hardware.HardwareAccelerationBootstrap.RegisterIfUnset), 20)]

namespace Morion.Graphics.Hardware;

/// <summary>Windows 硬體視訊解碼後端偏好設定。</summary>
public enum VideoHardwareBackend
{
    /// <summary>自動優先挑選 D3D12 Video，若不支援則退回 D3D11 Video。</summary>
    Auto,
    /// <summary>強制使用 Direct3D 12 Video 三引擎非同步解碼管線。</summary>
    D3D12,
    /// <summary>強制使用 Direct3D 11 Video + HLSL Compute Shader 解碼管線。</summary>
    D3D11
}

/// <summary>自動依作業系統註冊硬體編解碼器（WIC / ImageIO）與 GPU 渲染後端（Direct2D+D3D11 / Metal / EGL+GLES2），並支援手動開啟或解除註冊。</summary>
public static class HardwareAccelerationBootstrap
{
    private static readonly Lock Gate = new();
    private static IHardwareImageCodec? _codec;
    private static IHardwareGraphicsBackendFactory? _backendFactory;
    private static readonly List<IVideoTrackDecoderFactory> RegisteredVideoDecoderFactories = new(4);
    private static readonly List<IVideoFrameEncoderFactory> RegisteredVideoEncoderFactories = new(4);

    public static void Register()
    {
        if (!HardwareFeatureSwitches.EnableHardwareAcceleration)
        {
            HardwareAcceleration.RegisterCodecProvider(null);
            HardwareAcceleration.RegisterGraphicsBackendFactory(null);
            return;
        }

        (IHardwareImageCodec? codec, IHardwareGraphicsBackendFactory? backendFactory) = ResolvePlatformProviders();
        HardwareAcceleration.RegisterCodecProvider(codec);
        HardwareAcceleration.RegisterGraphicsBackendFactory(backendFactory);
    }

    /// <summary>僅當硬體編解碼器與 GPU 渲染後端尚未註冊時才自動註冊，絕不覆寫使用者手動註冊的實作。</summary>
    public static void RegisterIfUnset()
    {
        if (!HardwareFeatureSwitches.EnableHardwareAcceleration)
            return;

        (IHardwareImageCodec? codec, IHardwareGraphicsBackendFactory? backendFactory) = ResolvePlatformProviders();
        HardwareAcceleration.RegisterCodecProviderIfUnset(codec);
        HardwareAcceleration.RegisterGraphicsBackendFactoryIfUnset(backendFactory);
    }

    private static (IHardwareImageCodec? Codec, IHardwareGraphicsBackendFactory? BackendFactory) ResolvePlatformProviders()
    {
        lock (Gate)
        {
            if (OperatingSystem.IsWindows() && HardwareFeatureSwitches.EnableWindows)
            {
                return (_codec ??= new WicHardwareImageCodec(), _backendFactory ??= new D2D1HardwareGraphicsBackendFactory());
            }
            if (OperatingSystem.IsMacOS() && HardwareFeatureSwitches.EnableMacOS)
            {
                return (_codec ??= new MacOsImageIOHardwareCodec(), _backendFactory ??= new MacOsMetalGraphicsBackendFactory());
            }
            if (OperatingSystem.IsAndroid() && HardwareFeatureSwitches.EnableAndroid)
            {
                return (_codec ??= new AndroidImageDecoderCodec(), _backendFactory ??= new AndroidHardwareGraphicsBackendFactory());
            }
            if (OperatingSystem.IsLinux() && HardwareFeatureSwitches.EnableAndroid && AndroidHostEnvironment.IsAndroidBionicHost())
            {
                return (_codec ??= new AndroidImageDecoderCodec(), _backendFactory ??= new AndroidHardwareGraphicsBackendFactory());
            }
            if (OperatingSystem.IsLinux() && HardwareFeatureSwitches.EnableLinux)
            {
                return (_codec ??= new LinuxNativeImageCodec(), _backendFactory ??= new LinuxHardwareGraphicsBackendFactory());
            }
            return (null, null);
        }
    }

    /// <summary>顯式註冊硬體視訊解碼器（優先權 100，含 D3D12/D3D11 <c>av01</c> 與 Windows MF <c>avc1</c>/<c>hvc1</c>；若不支援 10-bit/Alpha 則自動退回純 CPU 實作）。</summary>
    public static bool RegisterVideoCodecs(VideoHardwareBackend preferred = VideoHardwareBackend.Auto)
    {
        if (!HardwareFeatureSwitches.EnableHardwareAcceleration || !OperatingSystem.IsWindows() || !HardwareFeatureSwitches.EnableWindows) return false;
        lock (Gate)
        {
            UnregisterVideoCodecsCore();
            bool anyRegistered = false;
            if (preferred is VideoHardwareBackend.Auto or VideoHardwareBackend.D3D12)
            {
                if (D3D12Av1VideoTrackDecoder.IsHardwareSupported())
                {
                    RegisterVideoDecoderCore(D3D12Av1VideoTrackDecoderFactory.Instance, priority: 100);
                    anyRegistered = true;
                }
                else if (preferred == VideoHardwareBackend.D3D12)
                {
                    return false;
                }
            }
            if (!anyRegistered && preferred is VideoHardwareBackend.Auto or VideoHardwareBackend.D3D11)
            {
                if (D3D11Av1VideoTrackDecoder.IsHardwareSupported())
                {
                    RegisterVideoDecoderCore(D3D11Av1VideoTrackDecoderFactory.Instance, priority: 100);
                    anyRegistered = true;
                }
            }

            if (WindowsMediaFoundationVideoDecoder.IsCodecSupported("avc1"))
            {
                RegisterVideoDecoderCore(new WindowsMediaFoundationVideoDecoderFactory("avc1"), priority: 100);
                anyRegistered = true;
            }
            if (WindowsMediaFoundationVideoDecoder.IsCodecSupported("hvc1"))
            {
                RegisterVideoDecoderCore(new WindowsMediaFoundationVideoDecoderFactory("hvc1"), priority: 100);
                anyRegistered = true;
            }
            return anyRegistered;
        }
    }

    /// <summary>解除註冊先前由本層註冊之硬體視訊解碼器（保留純 CPU 備援解碼器）。</summary>
    public static void UnregisterVideoCodecs()
    {
        lock (Gate)
        {
            UnregisterVideoCodecsCore();
        }
    }

    /// <summary>顯式註冊硬體／作業系統視訊編碼器（Windows MF <c>avc1</c>、<c>hvc1</c>、<c>av01</c>；依硬體支援真實回報優先權）。</summary>
    public static bool RegisterVideoEncoders(VideoHardwareBackend preferred = VideoHardwareBackend.Auto)
    {
        _ = preferred;
        if (!HardwareFeatureSwitches.EnableHardwareAcceleration || !OperatingSystem.IsWindows() || !HardwareFeatureSwitches.EnableWindows) return false;
        lock (Gate)
        {
            UnregisterVideoEncodersCore();
            bool anyRegistered = false;
            RegisterWindowsEncoderIfSupported("avc1", ref anyRegistered);
            RegisterWindowsEncoderIfSupported("hvc1", ref anyRegistered);
            RegisterWindowsEncoderIfSupported("av01", ref anyRegistered);
            return anyRegistered;
        }
    }

    /// <summary>解除註冊先前由本層註冊之視訊編碼器。</summary>
    public static void UnregisterVideoEncoders()
    {
        lock (Gate)
        {
            UnregisterVideoEncodersCore();
        }
    }

    private static void RegisterVideoDecoderCore(IVideoTrackDecoderFactory factory, int priority)
    {
        VideoCodecRegistry.Register(factory, priority);
        RegisteredVideoDecoderFactories.Add(factory);
    }

    private static void RegisterWindowsEncoderIfSupported(string fourCc, ref bool anyRegistered)
    {
        if (!OperatingSystem.IsWindows()) return;
        bool hasHw = WindowsMediaFoundationVideoEncoder.IsHardwareSupported(fourCc);
        if (!hasHw && !WindowsMediaFoundationVideoEncoder.IsCodecSupported(fourCc))
            return;

        var factory = new WindowsMediaFoundationVideoEncoderFactory(fourCc, isHardwareAccelerated: hasHw);
        int priority = hasHw ? VideoEncoderRegistry.DefaultHardwarePriority : VideoEncoderRegistry.DefaultSoftwarePriority;
        VideoEncoderRegistry.Register(factory, priority);
        RegisteredVideoEncoderFactories.Add(factory);
        anyRegistered = true;
    }

    private static void UnregisterVideoCodecsCore()
    {
        for (int i = 0; i < RegisteredVideoDecoderFactories.Count; i++)
            VideoCodecRegistry.Unregister(RegisteredVideoDecoderFactories[i]);
        RegisteredVideoDecoderFactories.Clear();
    }

    private static void UnregisterVideoEncodersCore()
    {
        for (int i = 0; i < RegisteredVideoEncoderFactories.Count; i++)
            VideoEncoderRegistry.Unregister(RegisteredVideoEncoderFactories[i]);
        RegisteredVideoEncoderFactories.Clear();
    }

    public static void Unregister()
    {
        HardwareAcceleration.RegisterCodecProvider(null);
        HardwareAcceleration.RegisterGraphicsBackendFactory(null);
    }
}
