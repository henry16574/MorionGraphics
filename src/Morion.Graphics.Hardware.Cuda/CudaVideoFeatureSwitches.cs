using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>
/// 編譯期與裁剪期 CUDA 視訊功能開關（搭配 <c>buildTransitive\Morion.Graphics.Hardware.Cuda.targets</c>）。
/// </summary>
public static class CudaVideoFeatureSwitches
{
    /// <summary>啟用或裁切 CUDA NVDEC/NVENC 硬體視訊編解碼支援之開關名稱。</summary>
    public const string EnableCudaVideoSwitch = "Morion.Graphics.Hardware.Cuda.EnableCudaVideo";

    /// <summary>是否啟用 NVIDIA CUDA 硬體視訊編解碼（在非 NVIDIA RID 之 AOT/Trim 發佈時可自動折疊為 <c>false</c>）。</summary>
    [FeatureSwitchDefinition(EnableCudaVideoSwitch)]
    public static bool EnableCudaVideo =>
        AppContext.TryGetSwitch(EnableCudaVideoSwitch, out bool enabled) ? enabled : true;
}
