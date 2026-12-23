using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// 統一跨平台 SkSL GPU 執行器與純軟體自動回退調度層：
/// 優先於各作業系統原生 GPU 後端（Windows D3D11 HLSL / macOS Metal MSL / Linux GLES 3.00）編譯執行；
/// 當硬體渲染停用、GPU 驅動不可用或著色器包含 <c>child.eval</c>／C# Delegate 核函式時，無縫切換至 <see cref="RuntimeShader.RenderToImage"/> 純託管軟體管線。
/// </summary>
public static class GpuSkslExecutor
{
    public static bool TryExecuteSksl(
        RuntimeShader shader,
        int width,
        int height,
        [NotNullWhen(true)] out RgbaImage? result,
        out string backendName,
        out bool usedGpu,
        out string? error,
        bool allowSoftwareFallback = true,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        result = null;
        usedGpu = false;
        error = null;

        if (shader is null || width <= 0 || height <= 0)
        {
            backendName = "None";
            error = "INVALID_ARGS";
            return false;
        }

        if (HardwareFeatureSwitches.EnableHardwareAcceleration && HardwareAcceleration.EnableHardwareRendering)
        {
            if (OperatingSystem.IsWindows() && HardwareFeatureSwitches.EnableWindows &&
                D3D11HlslSkslExecutor.TryExecuteSkslOnGpu(shader, width, height, out result, out error, offsetX, offsetY))
            {
                backendName = "Windows.D3D11.HLSL";
                usedGpu = true;
                return true;
            }
            if (OperatingSystem.IsMacOS() && HardwareFeatureSwitches.EnableMacOS &&
                MacOsMetalGraphicsBackend.TryExecuteSkslOnGpu(shader, width, height, out result, out error, offsetX, offsetY))
            {
                backendName = "macOS.Metal.MSL";
                usedGpu = true;
                return true;
            }
            if (OperatingSystem.IsAndroid() && HardwareFeatureSwitches.EnableAndroid && HardwareFeatureSwitches.EnableAndroidEgl &&
                LinuxOpenGlGraphicsBackend.TryExecuteSkslOnGpu(shader, width, height, out result, out error, offsetX, offsetY))
            {
                backendName = "Android.GLES3.GLSL";
                usedGpu = true;
                return true;
            }
            if (OperatingSystem.IsLinux() && HardwareFeatureSwitches.EnableAndroid && HardwareFeatureSwitches.EnableAndroidEgl &&
                AndroidHostEnvironment.IsAndroidBionicHost() &&
                LinuxOpenGlGraphicsBackend.TryExecuteSkslOnGpu(shader, width, height, out result, out error, offsetX, offsetY))
            {
                backendName = "Android.GLES3.GLSL";
                usedGpu = true;
                return true;
            }
            if (OperatingSystem.IsLinux() && HardwareFeatureSwitches.EnableLinux && HardwareFeatureSwitches.EnableLinuxEgl &&
                !AndroidHostEnvironment.IsAndroidBionicHost() &&
                LinuxOpenGlGraphicsBackend.TryExecuteSkslOnGpu(shader, width, height, out result, out error, offsetX, offsetY))
            {
                backendName = "Linux.GLES3.GLSL";
                usedGpu = true;
                return true;
            }
        }
        else
        {
            error = "HARDWARE_RENDERING_DISABLED";
        }

        if (!allowSoftwareFallback)
        {
            backendName = "None";
            error ??= "GPU_SKSL_UNAVAILABLE";
            return false;
        }

        result = shader.RenderToImage(width, height, offsetX, offsetY);
        backendName = "Morion.Graphics.Software";
        usedGpu = false;
        error = null;
        return true;
    }
}
