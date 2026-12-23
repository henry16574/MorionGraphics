using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Linux Vulkan (<c>libvulkan.so.1</c>) 硬體 GPU 偵測與後端工廠（提供 Extract-and-Override 測試接縫）。</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
public partial class LinuxVulkanGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private bool? _available;
    private uint _physicalDeviceCount;

    public string BackendName => "Linux.Vulkan.GPU";

    public bool IsAvailable
    {
        get
        {
            if (!IsLinuxPlatform()) return false;
            if (_available.HasValue) return _available.Value;
            _available = TryProbeVulkanDevice(out uint count);
            _physicalDeviceCount = count;
            return _available.Value;
        }
    }

    public uint PhysicalDeviceCount => _physicalDeviceCount;

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!IsAvailable) return false;
        try
        {
            backend = CreateVulkanBackend(width, height);
            return true;
        }
        catch
        {
            return false;
        }
    }

    protected virtual bool IsLinuxPlatform() => OperatingSystem.IsLinux() && !AndroidHostEnvironment.IsAndroidBionicHost();

    protected virtual IGraphicsBackend CreateVulkanBackend(int width, int height) =>
        new LinuxVulkanGraphicsBackend(width, height);

    protected virtual bool TryProbeVulkanDevice(out uint deviceCount) => ProbeVulkanDevice(out deviceCount);

    internal static unsafe bool ProbeVulkanDevice(out uint deviceCount)
    {
        deviceCount = 0;
        nint instance = 0;
        try
        {
            if (HardwareFeatureSwitches.EnableAndroid)
            {
                AndroidNativeLibraryResolver.EnsureRegistered();
                if (!AndroidNativeLibraryResolver.TryLoadVulkan(out _)) return false;
            }
            else
            {
                if (!NativeLibrary.TryLoad(LinuxVulkanGraphicsBackend.VulkanLib, out _)) return false;
            }

            var appName = "Morion.Graphics\0"u8;
            fixed (byte* pApp = appName)
            {
                var appInfo = new VkApplicationInfo
                {
                    sType = VkConst.StructApplicationInfo,
                    pApplicationName = (nint)pApp,
                    applicationVersion = 1,
                    pEngineName = (nint)pApp,
                    engineVersion = 1,
                    apiVersion = VkConst.ApiVersion1_0
                };
                var createInfo = new VkInstanceCreateInfo
                {
                    sType = VkConst.StructInstanceCreateInfo,
                    pApplicationInfo = (nint)(&appInfo)
                };

                if (LinuxVulkanInterop.vkCreateInstance(&createInfo, 0, &instance) != VkConst.Success || instance == 0)
                    return false;
            }

            uint count = 0;
            if (LinuxVulkanInterop.vkEnumeratePhysicalDevices(instance, &count, null) != VkConst.Success || count == 0)
                return false;

            deviceCount = count;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (instance != 0) LinuxVulkanInterop.vkDestroyInstance(instance, 0);
        }
    }
}

/// <summary>Linux 複合 GPU 渲染後端工廠：優先探測 Vulkan，其次 EGL/GLES；雙雙不可用時安全回報 false 由 <see cref="GraphicsSurface"/> 回退純軟體。</summary>
[SupportedOSPlatform("linux")]
public class LinuxHardwareGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private readonly IHardwareGraphicsBackendFactory _vulkanFactory;
    private readonly IHardwareGraphicsBackendFactory _eglFactory;

    public LinuxHardwareGraphicsBackendFactory()
        : this(
            HardwareFeatureSwitches.EnableLinuxVulkan ? new LinuxVulkanGraphicsBackendFactory() : UnavailableLinuxBackendFactory.Instance,
            HardwareFeatureSwitches.EnableLinuxEgl ? new LinuxOpenGlGraphicsBackendFactory() : UnavailableLinuxBackendFactory.Instance)
    {
    }

    private sealed class UnavailableLinuxBackendFactory : IHardwareGraphicsBackendFactory
    {
        public static UnavailableLinuxBackendFactory Instance { get; } = new();
        public string BackendName => "Linux.GPU.Unavailable";
        public bool IsAvailable => false;
        public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
        {
            backend = null;
            return false;
        }
    }

    protected LinuxHardwareGraphicsBackendFactory(
        IHardwareGraphicsBackendFactory vulkanFactory,
        IHardwareGraphicsBackendFactory eglFactory)
    {
        _vulkanFactory = vulkanFactory ?? throw new ArgumentNullException(nameof(vulkanFactory));
        _eglFactory = eglFactory ?? throw new ArgumentNullException(nameof(eglFactory));
    }

    public string BackendName =>
        _vulkanFactory.IsAvailable ? _vulkanFactory.BackendName
        : _eglFactory.IsAvailable ? _eglFactory.BackendName
        : "Linux.GPU.Unavailable";

    public bool IsAvailable => _vulkanFactory.IsAvailable || _eglFactory.IsAvailable;

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        if (_vulkanFactory.IsAvailable && _vulkanFactory.TryCreateBackend(width, height, out backend))
            return true;
        if (_eglFactory.IsAvailable && _eglFactory.TryCreateBackend(width, height, out backend))
            return true;
        backend = null;
        return false;
    }
}
