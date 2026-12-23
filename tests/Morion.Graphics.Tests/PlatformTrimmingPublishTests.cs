using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Tests;

/// <summary>
/// 端對端 ILLink（<c>PublishTrimmed=true</c>）發佈裁剪迴歸測試：
/// 驗證 <c>win-x64</c> 與 <c>linux-x64</c> 發佈產物自動移除非目標平台型別與系統字型路徑字串，
/// 並驗證 MSBuild 功能開關（<c>MorionEnableHardwareAcceleration</c>、<c>MorionEnableLinuxVulkan</c>）確實觸發裁剪。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlatformTrimmingPublishTests
{
    private static readonly Dictionary<string, string> PublishedOutputCache = new(StringComparer.Ordinal);
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "MorionTrimTests", Guid.NewGuid().ToString("N"));

    [ClassCleanup]
    public static void ClassCleanup()
    {
        PublishedOutputCache.Clear();
        try
        {
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 驗證 win-x64 Trimmed 發佈產物保留 Windows 後端型別，且完全不包含任何 Linux 或 macOS 型別。
    /// </summary>
    [TestMethod]
    public void Given_WinX64TrimmedPublish_When_InspectingHardwareAssembly_Then_ContainsZeroLinuxOrMacOsTypes()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("win-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");
        string[] forbiddenMarkers = ["Linux", "MacOs", "Metal", "Vulkan", "OpenGl", "Egl", "Gles", "VaApi", "ImageIO", "Android"];

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leaked = types
            .Where(t => forbiddenMarkers.Any(m => t.Contains(m, StringComparison.Ordinal)))
            .ToList();

        // Assert
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.D2D1HardwareGraphicsBackend");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.WicHardwareImageCodec");
        Assert.AreEqual(0, leaked.Count, $"win-x64 殘留非 Windows 型別：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證 win-x64 Trimmed 發佈之核心組件完全不包含 Linux 或 macOS 專屬系統字型路徑字串。
    /// </summary>
    [TestMethod]
    public void Given_WinX64TrimmedPublish_When_InspectingCoreAssembly_Then_ContainsZeroLinuxOrMacOsSystemFontPaths()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("win-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.dll");
        string[] forbiddenPaths =
        [
            "/System/Library/Fonts",
            "/Library/Fonts",
            "/usr/share/fonts",
            "/usr/local/share/fonts",
            "/system/fonts",
            "/product/fonts",
            "/vendor/fonts",
            "STHeiti Light.ttc",
            "Arial Unicode.ttf"
        ];

        // Act
        List<string> strings = ReadUserStrings(dllPath);
        List<string> leaked = strings
            .Where(s => forbiddenPaths.Any(p => s.Contains(p, StringComparison.Ordinal)))
            .ToList();

        // Assert
        Assert.AreEqual(0, leaked.Count, $"win-x64 核心組件殘留非 Windows 字型路徑：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證 linux-x64 Trimmed 發佈產物保留 Linux 後端型別，且完全不包含任何 Windows 或 macOS 型別。
    /// </summary>
    [TestMethod]
    public void Given_LinuxX64TrimmedPublish_When_InspectingHardwareAssembly_Then_ContainsZeroWindowsOrMacOsTypes()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");
        string[] forbiddenMarkers = ["D2D1", "D3D11", "D3D12", "Wic", "ComNative", "MacOs", "Metal", "ImageIO", "Win32"];

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leaked = types
            .Where(t => forbiddenMarkers.Any(m => t.Contains(m, StringComparison.Ordinal)))
            .ToList();

        // Assert
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.LinuxNativeImageCodec");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.LinuxHardwareGraphicsBackendFactory");
        Assert.AreEqual(0, leaked.Count, $"linux-x64 殘留非 Linux 型別：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證 linux-x64 Trimmed 發佈之核心組件完全不包含 Windows 或 macOS 專屬系統字型路徑字串。
    /// </summary>
    [TestMethod]
    public void Given_LinuxX64TrimmedPublish_When_InspectingCoreAssembly_Then_ContainsZeroWindowsOrMacOsSystemFontPaths()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.dll");
        string[] forbiddenPaths =
        [
            "mingliu.ttc",
            "simsun.ttc",
            "msyh.ttc",
            "/System/Library/Fonts",
            "/Library/Fonts",
            "STHeiti Light.ttc",
            "Arial Unicode.ttf"
        ];

        // Act
        List<string> strings = ReadUserStrings(dllPath);
        List<string> leaked = strings
            .Where(s => forbiddenPaths.Any(p => s.Contains(p, StringComparison.Ordinal)))
            .ToList();

        // Assert
        Assert.AreEqual(0, leaked.Count, $"linux-x64 核心組件殘留非 Linux 字型路徑：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證以 MorionEnableHardwareAcceleration=false 發佈 win-x64 時，所有平台硬體後端型別皆被完全裁剪。
    /// </summary>
    [TestMethod]
    public void Given_WinX64TrimmedPublishWithHardwareSwitchDisabled_When_InspectingHardwareAssembly_Then_TrimsAllPlatformBackends()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("win-x64", extraArgs: "-p:MorionEnableHardwareAcceleration=false");
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");
        string[] backendMarkers =
        [
            "D2D1", "D3D11", "D3D12", "Wic", "ComNative",
            "Linux", "Vulkan", "OpenGl", "Egl", "Gles", "VaApi",
            "MacOs", "Metal", "ImageIO", "Android"
        ];

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leaked = types
            .Where(t => backendMarkers.Any(m => t.Contains(m, StringComparison.Ordinal)))
            .ToList();

        // Assert
        Assert.AreEqual(0, leaked.Count, $"停用硬體加速開關後仍殘留後端型別：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證以 MorionEnableLinuxVulkan=false 發佈 linux-x64 時，Vulkan 型別被完全裁剪且 EGL 與原生編解碼仍保留。
    /// </summary>
    [TestMethod]
    public void Given_LinuxX64TrimmedPublishWithVulkanSwitchDisabled_When_InspectingHardwareAssembly_Then_TrimsVulkanWhileKeepingEgl()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-x64", extraArgs: "-p:MorionEnableLinuxVulkan=false");
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leakedVulkan = types
            .Where(static t =>
                t.Contains("Vulkan", StringComparison.Ordinal) ||
                t.StartsWith("Vk", StringComparison.Ordinal) ||
                t.Contains(".Vk", StringComparison.Ordinal))
            .ToList();

        // Assert
        Assert.AreEqual(0, leakedVulkan.Count, $"停用 Linux Vulkan 後仍殘留型別：{string.Join(", ", leakedVulkan)}");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.LinuxOpenGlGraphicsBackend");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.LinuxNativeImageCodec");
    }

    /// <summary>
    /// 驗證桌面 linux-x64 Trimmed 發佈產物會自動裁剪 Android 專屬型別。
    /// </summary>
    [TestMethod]
    public void Given_LinuxX64TrimmedPublish_When_InspectingHardwareAssembly_Then_ContainsZeroAndroidTypes()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leaked = types
            .Where(static t => t.Contains("Android", StringComparison.Ordinal))
            .ToList();

        // Assert
        Assert.AreEqual(0, leaked.Count, $"linux-x64 殘留 Android 專屬型別：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證 linux-bionic-x64 Trimmed 發佈產物保留 Android 後端與編解碼器型別，且移除 Windows、macOS 與桌面 Linux 編解碼器型別。
    /// </summary>
    [TestMethod]
    public void Given_LinuxBionicX64TrimmedPublish_When_InspectingHardwareAssembly_Then_ContainsOnlyAndroidBackends()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-bionic-x64", extraArgs: string.Empty);
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");
        string[] forbiddenMarkers =
        [
            "D2D1", "D3D11", "D3D12", "Wic", "ComNative", "MacOs", "Metal", "ImageIO", "Win32",
            "LinuxNativeImageCodec", "LinuxVaApiHardwareCodec", "LinuxHardwareGraphicsBackendFactory"
        ];

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leaked = types
            .Where(t => forbiddenMarkers.Any(m => t.Contains(m, StringComparison.Ordinal)))
            .ToList();

        // Assert
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.AndroidImageDecoderCodec");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.AndroidHardwareGraphicsBackendFactory");
        Assert.AreEqual(0, leaked.Count, $"linux-bionic-x64 殘留非 Android 型別：{string.Join(", ", leaked)}");
    }

    /// <summary>
    /// 驗證以 MorionEnableAndroidVulkan=false 發佈 linux-bionic-x64 時，Vulkan 型別被完全裁剪且保留 Android EGL 與 ImageDecoder。
    /// </summary>
    [TestMethod]
    public void Given_LinuxBionicX64TrimmedPublishWithVulkanSwitchDisabled_When_InspectingHardwareAssembly_Then_TrimsVulkanWhileKeepingAndroidEglAndImageDecoder()
    {
        // Arrange
        string outDir = GetOrPublishShowcase("linux-bionic-x64", extraArgs: "-p:MorionEnableAndroidVulkan=false");
        string dllPath = Path.Combine(outDir, "Morion.Graphics.Hardware.dll");

        // Act
        List<string> types = ReadTypeNames(dllPath);
        List<string> leakedVulkan = types
            .Where(static t =>
                t.Contains("Vulkan", StringComparison.Ordinal) ||
                t.StartsWith("Vk", StringComparison.Ordinal) ||
                t.Contains(".Vk", StringComparison.Ordinal))
            .ToList();

        // Assert
        Assert.AreEqual(0, leakedVulkan.Count, $"停用 Android Vulkan 後仍殘留型別：{string.Join(", ", leakedVulkan)}");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.AndroidOpenGlGraphicsBackendFactory");
        CollectionAssert.Contains(types, "Morion.Graphics.Hardware.CrossPlatform.AndroidImageDecoderCodec");
    }

    private static string GetOrPublishShowcase(string rid, string extraArgs)
    {
        string key = $"{rid}|{extraArgs}";
        if (PublishedOutputCache.TryGetValue(key, out string? cached) && Directory.Exists(cached))
        {
            return cached;
        }

        if (!PlatformTrimmingGuardTests.TryFindRepoRoot(out string repoRoot))
        {
            Assert.Inconclusive("目前執行環境不含原始碼樹或 .NET SDK（例如目標裝置端測試），略過發佈裁剪測試。");
        }
        string showcaseDir = Path.Combine(repoRoot, "samples", "Morion.Graphics.Showcase");
        string showcaseCsproj = Path.Combine(showcaseDir, "Morion.Graphics.Showcase.csproj");

        // 清除 ILLink 快取避免不同功能開關組合沿用舊的已裁剪組件。
        string linkedDir = Path.Combine(showcaseDir, "obj", "Release", "net10.0", rid, "linked");
        if (Directory.Exists(linkedDir))
        {
            Directory.Delete(linkedDir, recursive: true);
        }

        string safeKey = $"{rid}_{Math.Abs(StringComparer.Ordinal.GetHashCode(extraArgs))}";
        string outDir = Path.Combine(TempRoot, safeKey);
        Directory.CreateDirectory(outDir);

        string arguments = string.IsNullOrWhiteSpace(extraArgs)
            ? $"publish \"{showcaseCsproj}\" -c Release -r {rid} --self-contained true -p:PublishTrimmed=true -p:UseSharedCompilation=false -nodeReuse:false -o \"{outDir}\" --nologo"
            : $"publish \"{showcaseCsproj}\" -c Release -r {rid} --self-contained true -p:PublishTrimmed=true -p:UseSharedCompilation=false -nodeReuse:false -o \"{outDir}\" --nologo {extraArgs}";

        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 dotnet publish 處理程序。");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
        {
            string combined = stdout + Environment.NewLine + stderr;
            bool isNonHostRid = !IsHostRid(rid);
            if (isNonHostRid && (combined.Contains("NU1301", StringComparison.Ordinal) || combined.Contains("NETSDK1047", StringComparison.Ordinal)))
            {
                Assert.Inconclusive($"離線環境缺少 {rid} Runtime Pack，略過交叉發佈測試。{Environment.NewLine}{combined}");
            }
            Assert.Fail($"dotnet publish ({key}) 失敗（ExitCode={proc.ExitCode}）：{Environment.NewLine}{combined}");
        }

        PublishedOutputCache[key] = outDir;
        return outDir;
    }

    private static bool IsHostRid(string rid) =>
        (OperatingSystem.IsWindows() && rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase)) ||
        (OperatingSystem.IsLinux() && !AndroidHostEnvironment.IsAndroidRuntime() && rid.StartsWith("linux-", StringComparison.OrdinalIgnoreCase) && !rid.Contains("bionic", StringComparison.OrdinalIgnoreCase)) ||
        (OperatingSystem.IsMacOS() && rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase));

    private static List<string> ReadTypeNames(string assemblyPath)
    {
        using FileStream fs = File.OpenRead(assemblyPath);
        using var pe = new PEReader(fs);
        MetadataReader mr = pe.GetMetadataReader();
        var types = new List<string>(mr.TypeDefinitions.Count);
        foreach (TypeDefinitionHandle handle in mr.TypeDefinitions)
        {
            TypeDefinition td = mr.GetTypeDefinition(handle);
            string ns = mr.GetString(td.Namespace);
            string name = mr.GetString(td.Name);
            if (name == "<Module>") continue;
            types.Add(string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}");
        }
        types.Sort(StringComparer.Ordinal);
        return types;
    }

    private static List<string> ReadUserStrings(string assemblyPath)
    {
        using FileStream fs = File.OpenRead(assemblyPath);
        using var pe = new PEReader(fs);
        MetadataReader mr = pe.GetMetadataReader();
        var result = new List<string>();
        if (mr.GetHeapSize(HeapIndex.UserString) <= 0)
        {
            return result;
        }

        UserStringHandle handle = MetadataTokens.UserStringHandle(1);
        while (!handle.IsNil)
        {
            result.Add(mr.GetUserString(handle));
            handle = mr.GetNextHandle(handle);
        }
        return result;
    }
}
