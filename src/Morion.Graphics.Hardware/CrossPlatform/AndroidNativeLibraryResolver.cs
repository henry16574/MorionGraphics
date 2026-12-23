using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Android 原生共享函式庫解析器：
/// Android 使用無 soname 版本後綴之系統庫（<c>libvulkan.so</c>、<c>libEGL.so</c>、<c>libGLESv3.so</c>/<c>libGLESv2.so</c>），
/// 本類別透過 <see cref="NativeLibrary.SetDllImportResolver"/> 透明映射共用 Vulkan / EGL / GLES 互通層，
/// 並提供明確載入輔助函式（因 <c>NativeLibrary.TryLoad(string)</c> 不經由組件 Resolver）。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
internal static class AndroidNativeLibraryResolver
{
    private const string AndroidVulkanLib = "libvulkan.so";
    private const string AndroidEglLib = "libEGL.so";
    private const string AndroidGles3Lib = "libGLESv3.so";
    private const string AndroidGles2Lib = "libGLESv2.so";

    private static int _registered;

    /// <summary>於 Android 環境下冪等註冊 <c>Morion.Graphics.Hardware</c> 組件之原生庫解析器。</summary>
    internal static void EnsureRegistered()
    {
        if (!AndroidHostEnvironment.IsAndroidRuntime())
        {
            return;
        }

        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            NativeLibrary.SetDllImportResolver(typeof(AndroidNativeLibraryResolver).Assembly, Resolve);
        }
    }

    internal static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        switch (libraryName)
        {
            case LinuxVulkanGraphicsBackend.VulkanLib:
                return NativeLibrary.TryLoad(AndroidVulkanLib, assembly, searchPath, out nint vk) ? vk : 0;

            case LinuxGlesNative.EglLib:
                return NativeLibrary.TryLoad(AndroidEglLib, assembly, searchPath, out nint egl) ? egl : 0;

            case LinuxGlesNative.GlesLib:
                if (NativeLibrary.TryLoad(AndroidGles3Lib, assembly, searchPath, out nint gl3))
                {
                    return gl3;
                }
                return NativeLibrary.TryLoad(AndroidGles2Lib, assembly, searchPath, out nint gl2) ? gl2 : 0;

            default:
                return 0;
        }
    }

    /// <summary>載入當前平台之 Vulkan 載入器（Android: <c>libvulkan.so</c>，Linux: <c>libvulkan.so.1</c>）。</summary>
    internal static bool TryLoadVulkan(out nint handle)
    {
        string target = AndroidHostEnvironment.IsAndroidRuntime()
            ? AndroidVulkanLib
            : LinuxVulkanGraphicsBackend.VulkanLib;
        return NativeLibrary.TryLoad(target, out handle);
    }

    /// <summary>載入當前平台之 EGL 函式庫（Android: <c>libEGL.so</c>，Linux: <c>libEGL.so.1</c>）。</summary>
    internal static bool TryLoadEgl(out nint handle)
    {
        string target = AndroidHostEnvironment.IsAndroidRuntime()
            ? AndroidEglLib
            : LinuxGlesNative.EglLib;
        return NativeLibrary.TryLoad(target, out handle);
    }

    /// <summary>載入當前平台之 OpenGL ES 函式庫（Android: <c>libGLESv3.so</c> / <c>libGLESv2.so</c>，Linux: <c>libGLESv2.so.2</c>）。</summary>
    internal static bool TryLoadGles(out nint handle)
    {
        if (AndroidHostEnvironment.IsAndroidRuntime())
        {
            return NativeLibrary.TryLoad(AndroidGles3Lib, out handle) ||
                   NativeLibrary.TryLoad(AndroidGles2Lib, out handle);
        }
        return NativeLibrary.TryLoad(LinuxGlesNative.GlesLib, out handle);
    }
}
