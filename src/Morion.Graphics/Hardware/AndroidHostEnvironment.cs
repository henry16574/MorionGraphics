namespace Morion.Graphics.Hardware;

/// <summary>
/// 偵測目前執行期是否處於 Android 環境（包含 <c>net10.0-android</c> 之 <c>OperatingSystem.IsAndroid()</c>
/// 以及獨立 .NET 10 Bionic CoreCLR <c>linux-bionic-*</c> 宿主，後者回報 <c>OperatingSystem.IsLinux() == true</c>）。
/// </summary>
internal static class AndroidHostEnvironment
{
    private static int _isAndroidBionicHost; // 0 = unknown, 1 = false, 2 = true

    /// <summary>判斷目前是否為以 Linux Bionic CoreCLR 執行之 Android 宿主。</summary>
    internal static bool IsAndroidBionicHost()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        int cached = Volatile.Read(ref _isAndroidBionicHost);
        if (cached != 0)
        {
            return cached == 2;
        }

        bool detected = File.Exists("/system/build.prop") ||
                        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ROOT"));
        Volatile.Write(ref _isAndroidBionicHost, detected ? 2 : 1);
        return detected;
    }

    /// <summary>判斷目前是否為 Android 執行環境（原生 Android TFM 或 linux-bionic 宿主）。</summary>
    internal static bool IsAndroidRuntime() => OperatingSystem.IsAndroid() || IsAndroidBionicHost();
}
