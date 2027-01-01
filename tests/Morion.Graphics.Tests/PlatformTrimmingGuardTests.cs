using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Documents;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Hardware.Cuda;
using Morion.Graphics.Hardware.Video;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Photo;
using Morion.Graphics.Shaders;
using Morion.Graphics.Video;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Tests;

/// <summary>
/// 平台裁剪防線與功能開關單元測試：
/// 驗證原始碼不得使用 ILLink 無法常數折疊之 <c>RuntimeInformation.IsOSPlatform</c>、
/// 各程式庫皆標記 <c>IsTrimmable=True</c>、平台實作型別皆具備對應之 <see cref="SupportedOSPlatformAttribute"/>，
/// 以及 <see cref="HardwareFeatureSwitches"/> 開關能正確控制註冊與回退行為。
/// </summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Platform trimming guard tests intentionally inspect and verify platform-specific types across all OS targets.")]
public sealed class PlatformTrimmingGuardTests
{
    private const string SampleSksl = """
        uniform float4 u_color;
        half4 main(float2 coord) {
            return u_color;
        }
        """;

    [TestCleanup]
    public void Cleanup()
    {
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableHardwareAccelerationSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableWindowsSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableMacOsSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxVulkanSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxEglSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidVulkanSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidEglSwitch, true);
        HardwareAcceleration.EnableHardwareRendering = true;
        HardwareAcceleration.EnableHardwareCodecs = true;
        HardwareAccelerationBootstrap.Register();
    }

    /// <summary>
    /// 掃描 src 目錄下所有 C# 原始檔，確認零處使用 ILLink 不會常數折疊之 RuntimeInformation.IsOSPlatform。
    /// </summary>
    [TestMethod]
    public void Given_AllSrcCSharpFiles_When_ScanningPlatformGuards_Then_ZeroRuntimeInformationIsOSPlatformCallsExist()
    {
        // Arrange
        if (!TryFindRepoRoot(out string repoRoot))
        {
            Assert.Inconclusive("目前執行環境不含原始碼樹（例如目標裝置端測試），略過原始碼掃描。");
        }
        string srcRoot = Path.Combine(repoRoot, "src");
        string[] sourceFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(static path =>
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Act
        List<string> offendingFiles = [];
        foreach (string file in sourceFiles)
        {
            string content = File.ReadAllText(file);
            if (content.Contains("RuntimeInformation.IsOSPlatform(", StringComparison.Ordinal))
            {
                offendingFiles.Add(Path.GetRelativePath(repoRoot, file));
            }
        }

        // Assert
        Assert.IsTrue(sourceFiles.Length > 0, "應至少掃描到一個原始碼檔案。");
        Assert.AreEqual(0, offendingFiles.Count, $"偵測到未改用 OperatingSystem.Is*() 的檔案：{string.Join(", ", offendingFiles)}");
    }

    /// <summary>
    /// 驗證所有標記 IsAotCompatible 的核心與擴充程式庫皆在組件中繼資料宣告 IsTrimmable=True。
    /// </summary>
    [TestMethod]
    public void Given_AotCompatibleLibraries_When_InspectingAssemblyMetadata_Then_AllDeclareIsTrimmableTrue()
    {
        // Arrange
        Assembly[] assemblies =
        [
            typeof(RgbaImage).Assembly,
            typeof(HardwareAccelerationBootstrap).Assembly,
            typeof(MorionSurfaceController).Assembly,
            typeof(Win32HwndSurfacePresenter).Assembly,
            typeof(VideoReader).Assembly,
            typeof(Av1CodecBootstrap).Assembly,
            typeof(HevcCodecBootstrap).Assembly,
            typeof(JxlCodecBootstrap).Assembly,
            typeof(DngCodecBootstrap).Assembly,
            typeof(LottieAnimation).Assembly,
            typeof(PdfDocumentWriter).Assembly,
            typeof(PhotoFilters).Assembly,
            typeof(CudaHardwareVideoBootstrap).Assembly
        ];

        // Act
        List<string> nonTrimmable = assemblies
            .Where(static asm => !asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Any(static attr =>
                    string.Equals(attr.Key, "IsTrimmable", StringComparison.Ordinal) &&
                    string.Equals(attr.Value, "True", StringComparison.OrdinalIgnoreCase)))
            .Select(static asm => asm.GetName().Name ?? asm.FullName ?? "Unknown")
            .ToList();

        // Assert
        Assert.AreEqual(0, nonTrimmable.Count, $"以下組件缺少 IsTrimmable=True：{string.Join(", ", nonTrimmable)}");
    }

    /// <summary>
    /// 驗證 Windows 專屬硬體後端與原生視窗呈現器型別皆標註 SupportedOSPlatform("windows")。
    /// </summary>
    [TestMethod]
    public void Given_WindowsPlatformBackendTypes_When_InspectingSupportedOSPlatform_Then_AllDeclareWindows()
    {
        // Arrange
        Type[] windowsTypes =
        [
            typeof(D2D1HardwareGraphicsBackendFactory),
            typeof(D2D1HardwareGraphicsBackend),
            typeof(D3D11HlslSkslExecutor),
            typeof(WicHardwareImageCodec),
            typeof(D3D11Av1VideoTrackDecoder),
            typeof(D3D11Av1VideoTrackDecoderFactory),
            typeof(D3D12Av1VideoTrackDecoder),
            typeof(D3D12Av1VideoTrackDecoderFactory),
            typeof(Win32HwndSurfacePresenter),
            typeof(WinUiSwapChainPanelPresenter)
        ];

        // Act
        List<string> missing = FindTypesMissingPlatformAttribute(windowsTypes, "windows");

        // Assert
        Assert.AreEqual(0, missing.Count, $"以下 Windows 型別缺少 SupportedOSPlatform(\"windows\")：{string.Join(", ", missing)}");
    }

    /// <summary>
    /// 驗證 Linux 專屬硬體後端與編解碼器型別皆標註 SupportedOSPlatform("linux")。
    /// </summary>
    [TestMethod]
    public void Given_LinuxPlatformBackendTypes_When_InspectingSupportedOSPlatform_Then_AllDeclareLinux()
    {
        // Arrange
        Type[] linuxTypes =
        [
            typeof(LinuxNativeImageCodec),
            typeof(LinuxVaApiHardwareCodec),
            typeof(LinuxOpenGlGraphicsBackendFactory),
            typeof(LinuxOpenGlGraphicsBackend),
            typeof(LinuxVulkanGraphicsBackendFactory),
            typeof(LinuxHardwareGraphicsBackendFactory),
            typeof(LinuxVulkanGraphicsBackend)
        ];

        // Act
        List<string> missing = FindTypesMissingPlatformAttribute(linuxTypes, "linux");

        // Assert
        Assert.AreEqual(0, missing.Count, $"以下 Linux 型別缺少 SupportedOSPlatform(\"linux\")：{string.Join(", ", missing)}");
    }

    /// <summary>
    /// 驗證 macOS 專屬硬體後端與編解碼器型別皆標註 SupportedOSPlatform("macos")。
    /// </summary>
    [TestMethod]
    public void Given_MacOsPlatformBackendTypes_When_InspectingSupportedOSPlatform_Then_AllDeclareMacOs()
    {
        // Arrange
        Type[] macTypes =
        [
            typeof(MacOsImageIOHardwareCodec),
            typeof(MacOsMetalGraphicsBackendFactory),
            typeof(MacOsMetalGraphicsBackend)
        ];

        // Act
        List<string> missing = FindTypesMissingPlatformAttribute(macTypes, "macos");

        // Assert
        Assert.AreEqual(0, missing.Count, $"以下 macOS 型別缺少 SupportedOSPlatform(\"macos\")：{string.Join(", ", missing)}");
    }

    /// <summary>
    /// 驗證 Android 專屬硬體後端、編解碼器與原生視窗呈現器型別皆標註 SupportedOSPlatform("android")。
    /// </summary>
    [TestMethod]
    public void Given_AndroidPlatformBackendTypes_When_InspectingSupportedOSPlatform_Then_AllDeclareAndroid()
    {
        // Arrange
        Type[] androidTypes =
        [
            typeof(AndroidImageDecoderCodec),
            typeof(AndroidVulkanGraphicsBackendFactory),
            typeof(AndroidOpenGlGraphicsBackendFactory),
            typeof(AndroidHardwareGraphicsBackendFactory),
            typeof(AndroidNativeWindowSurfacePresenter)
        ];

        // Act
        List<string> missing = FindTypesMissingPlatformAttribute(androidTypes, "android");

        // Assert
        Assert.AreEqual(0, missing.Count, $"以下 Android 型別缺少 SupportedOSPlatform(\"android\")：{string.Join(", ", missing)}");
    }

    /// <summary>
    /// 驗證預設狀態下所有硬體功能開關皆回傳 true（不影響預設硬體加速行為）。
    /// </summary>
    [TestMethod]
    public void Given_HardwareFeatureSwitches_When_DefaultEnabled_Then_AllSwitchesReturnTrue()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableHardwareAccelerationSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableWindowsSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableMacOsSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxVulkanSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxEglSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidVulkanSwitch, true);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidEglSwitch, true);

        // Act
        bool allEnabled =
            HardwareFeatureSwitches.EnableHardwareAcceleration &&
            HardwareFeatureSwitches.EnableWindows &&
            HardwareFeatureSwitches.EnableMacOS &&
            HardwareFeatureSwitches.EnableLinux &&
            HardwareFeatureSwitches.EnableLinuxVulkan &&
            HardwareFeatureSwitches.EnableLinuxEgl &&
            HardwareFeatureSwitches.EnableAndroid &&
            HardwareFeatureSwitches.EnableAndroidVulkan &&
            HardwareFeatureSwitches.EnableAndroidEgl;

        // Assert
        Assert.IsTrue(allEnabled);
    }

    /// <summary>
    /// 驗證關閉 EnableHardwareAcceleration 功能開關時，呼叫 HardwareAccelerationBootstrap.Register 會清除硬體提供者。
    /// </summary>
    [TestMethod]
    public void Given_EnableHardwareAccelerationSwitchFalse_When_RegisteringBootstrap_Then_UnregistersHardwareProviders()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableHardwareAccelerationSwitch, false);

        // Act
        HardwareAccelerationBootstrap.Register();

        // Assert
        Assert.IsFalse(HardwareAcceleration.IsHardwareCodecAvailable);
        Assert.IsFalse(HardwareAcceleration.IsHardwareRenderingAvailable);
        Assert.AreEqual("None", HardwareAcceleration.HardwareCodecBackendName);
        Assert.AreEqual("None", HardwareAcceleration.HardwareRendererName);
    }

    /// <summary>
    /// 驗證關閉 EnableHardwareAcceleration 功能開關時，GpuSkslExecutor.TryExecuteSksl 會安全回退純軟體執行。
    /// </summary>
    [TestMethod]
    public void Given_EnableHardwareAccelerationSwitchFalse_When_TryExecuteSksl_Then_FallsBackToSoftwareWithoutGpu()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableHardwareAccelerationSwitch, false);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl).SetUniform("u_color", 0.2f, 0.6f, 0.9f, 1f);

        // Act
        bool ok = GpuSkslExecutor.TryExecuteSksl(shader, 8, 8, out RgbaImage? image, out string backendName, out bool usedGpu, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(image);
        Assert.IsFalse(usedGpu);
        Assert.AreEqual("Morion.Graphics.Software", backendName);
        Assert.IsNull(error);
    }

    /// <summary>
    /// 驗證關閉 EnableWindows 功能開關時，RegisterVideoCodecs 應立即回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_EnableWindowsSwitchFalse_When_RegisterVideoCodecs_Then_ReturnsFalse()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableWindowsSwitch, false);

        // Act
        bool registered = HardwareAccelerationBootstrap.RegisterVideoCodecs(VideoHardwareBackend.Auto);

        // Assert
        Assert.IsFalse(registered);
    }

    /// <summary>
    /// 驗證同時關閉 EnableLinuxVulkan 與 EnableLinuxEgl 功能開關時，LinuxHardwareGraphicsBackendFactory 應回報不可用。
    /// </summary>
    [TestMethod]
    public void Given_LinuxVulkanAndEglSwitchesFalse_When_CreatingLinuxHardwareFactory_Then_ReportsUnavailable()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxVulkanSwitch, false);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableLinuxEglSwitch, false);
        var factory = new LinuxHardwareGraphicsBackendFactory();

        // Act
        bool available = factory.IsAvailable;

        // Assert
        Assert.IsFalse(available);
        Assert.AreEqual("Linux.GPU.Unavailable", factory.BackendName);
    }

    /// <summary>
    /// 驗證同時關閉 EnableAndroidVulkan 與 EnableAndroidEgl 功能開關時，AndroidHardwareGraphicsBackendFactory 應回報不可用。
    /// </summary>
    [TestMethod]
    public void Given_AndroidVulkanAndEglSwitchesFalse_When_CreatingAndroidHardwareFactory_Then_ReportsUnavailable()
    {
        // Arrange
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidVulkanSwitch, false);
        AppContext.SetSwitch(HardwareFeatureSwitches.EnableAndroidEglSwitch, false);
        var factory = new AndroidHardwareGraphicsBackendFactory();

        // Act
        bool available = factory.IsAvailable;

        // Assert
        Assert.IsFalse(available);
        Assert.AreEqual("Android.GPU.Unavailable", factory.BackendName);
    }

    private static List<string> FindTypesMissingPlatformAttribute(Type[] types, string expectedPlatform) =>
        types
            .Where(t => !t.GetCustomAttributes<SupportedOSPlatformAttribute>(inherit: false)
                .Any(a => string.Equals(a.PlatformName, expectedPlatform, StringComparison.OrdinalIgnoreCase)))
            .Select(static t => t.FullName ?? t.Name)
            .ToList();

    internal static bool TryFindRepoRoot(out string repoRoot)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MorionGraphics.sln")))
            {
                repoRoot = dir.FullName;
                return true;
            }
            dir = dir.Parent;
        }
        repoRoot = string.Empty;
        return false;
    }

    internal static string FindRepoRoot() =>
        TryFindRepoRoot(out string repoRoot)
            ? repoRoot
            : throw new DirectoryNotFoundException("無法從 AppContext.BaseDirectory 向上定位 MorionGraphics.sln。");
}
