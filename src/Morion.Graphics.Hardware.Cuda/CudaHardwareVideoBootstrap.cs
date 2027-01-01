using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// NVIDIA CUDA 硬體視訊編解碼器（NVDEC / NVENC）註冊與取消註冊進入點。
/// 所有操作在 <see cref="CudaVideoFeatureSwitches.EnableCudaVideo"/> 為 <c>false</c> 時直接短路回傳 <c>false</c> 以利 AOT/Trim 裁切。
/// </summary>
public static class CudaHardwareVideoBootstrap
{
    private static readonly CudaHardwareVideoDecoderFactory[] DecoderFactories =
    [
        new("avc1"),
        new("hvc1"),
        new("av01")
    ];

    private static readonly CudaHardwareVideoEncoderFactory[] EncoderFactories =
    [
        new("avc1"),
        new("hvc1")
    ];

    /// <summary>註冊 CUDA NVDEC 硬體視訊解碼器（預設優先權 110，高於一般軟體解碼器與預設硬體 MFT）。</summary>
    public static bool RegisterVideoCodecs(int priority = 110)
    {
        if (!CudaVideoFeatureSwitches.EnableCudaVideo) return false;
        if (OperatingSystem.IsAndroid()) return false;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return false;

        var bridge = new LiveNvdecBridge();
        if (!bridge.IsRuntimeAvailable) return false;

        bool any = false;
        for (int i = 0; i < DecoderFactories.Length; i++)
        {
            CudaHardwareVideoDecoderFactory factory = DecoderFactories[i];
            CudaHardwareVideoCodec codec = factory.CodecFourCc switch
            {
                "avc1" => CudaHardwareVideoCodec.H264,
                "hvc1" => CudaHardwareVideoCodec.Hevc,
                _ => CudaHardwareVideoCodec.Av1
            };
            if (bridge.QuerySupported(codec, out _, out _))
            {
                VideoCodecRegistry.Register(factory, priority);
                any = true;
            }
        }
        return any;
    }

    /// <summary>取消註冊由本程式庫註冊之 CUDA NVDEC 解碼器工廠。</summary>
    public static void UnregisterVideoCodecs()
    {
        for (int i = 0; i < DecoderFactories.Length; i++)
            VideoCodecRegistry.Unregister(DecoderFactories[i]);
    }

    /// <summary>註冊 CUDA NVENC 硬體視訊編碼器（預設優先權 110）。</summary>
    public static bool RegisterVideoEncoders(int priority = 110)
    {
        if (!CudaVideoFeatureSwitches.EnableCudaVideo) return false;
        if (OperatingSystem.IsAndroid()) return false;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return false;

        var bridge = new LiveNvencBridge();
        if (!bridge.IsRuntimeAvailable) return false;

        for (int i = 0; i < EncoderFactories.Length; i++)
            VideoEncoderRegistry.Register(EncoderFactories[i], priority);
        return true;
    }

    /// <summary>取消註冊由本程式庫註冊之 CUDA NVENC 編碼器工廠。</summary>
    public static void UnregisterVideoEncoders()
    {
        for (int i = 0; i < EncoderFactories.Length; i++)
            VideoEncoderRegistry.Unregister(EncoderFactories[i]);
    }

    /// <summary>一併註冊 CUDA NVDEC 解碼器與 NVENC 編碼器。</summary>
    public static bool RegisterAll(int priority = 110)
    {
        if (!CudaVideoFeatureSwitches.EnableCudaVideo) return false;
        bool dec = RegisterVideoCodecs(priority);
        bool enc = RegisterVideoEncoders(priority);
        return dec || enc;
    }
}
