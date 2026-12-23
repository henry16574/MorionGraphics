using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Android Vulkan (<c>libvulkan.so</c>) 硬體 GPU 偵測與後端工廠（提供 Extract-and-Override 測試接縫，
/// 並共用 <see cref="LinuxVulkanGraphicsBackend"/> 之 Vulkan 1.0 SDF 離屏管線）。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
public class AndroidVulkanGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private bool? _available;
    private uint _physicalDeviceCount;

    public string BackendName => "Android.Vulkan.GPU";

    public bool IsAvailable
    {
        get
        {
            if (!IsAndroidPlatform()) return false;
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

    protected virtual bool IsAndroidPlatform() => AndroidHostEnvironment.IsAndroidRuntime();

    protected virtual bool TryProbeVulkanDevice(out uint deviceCount) =>
        LinuxVulkanGraphicsBackendFactory.ProbeVulkanDevice(out deviceCount);

    protected virtual IGraphicsBackend CreateVulkanBackend(int width, int height) =>
        new LinuxVulkanGraphicsBackend(width, height, "Android");
}

/// <summary>
/// Android EGL + OpenGL ES 3.00 (<c>libEGL.so</c> / <c>libGLESv3.so</c>) 離屏渲染後端工廠
/// （提供 Extract-and-Override 測試接縫，並共用 <see cref="LinuxOpenGlGraphicsBackend"/> 之 GLES 3.00 SDF 管線）。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
public class AndroidOpenGlGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private bool? _available;

    public string BackendName => "Android.EGL.GLES3";

    public bool IsAvailable
    {
        get
        {
            if (!IsAndroidPlatform()) return false;
            if (_available.HasValue) return _available.Value;
            _available = TryProbeEglContext();
            return _available.Value;
        }
    }

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!IsAvailable) return false;
        try
        {
            backend = CreateEglBackend(width, height);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    protected virtual bool IsAndroidPlatform() => AndroidHostEnvironment.IsAndroidRuntime();

    protected virtual bool TryProbeEglContext()
    {
        try
        {
            AndroidNativeLibraryResolver.EnsureRegistered();
            if (!LinuxEglContext.TryGetDisplay(out _)) return false;
            using LinuxEglContext probe = LinuxEglContext.Create();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    protected virtual IGraphicsBackend CreateEglBackend(int width, int height) =>
        new LinuxOpenGlGraphicsBackend(width, height, "Android");
}

/// <summary>
/// Android 複合 GPU 渲染後端工廠：優先探測 Vulkan，其次 EGL/GLES 3.00；
/// 雙雙不可用時安全回報 <c>false</c>，由 <see cref="GraphicsSurface"/> 自動回退純軟體光柵管線。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
public class AndroidHardwareGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private readonly IHardwareGraphicsBackendFactory _vulkanFactory;
    private readonly IHardwareGraphicsBackendFactory _eglFactory;

    public AndroidHardwareGraphicsBackendFactory()
        : this(
            HardwareFeatureSwitches.EnableAndroidVulkan ? new AndroidVulkanGraphicsBackendFactory() : UnavailableAndroidBackendFactory.Instance,
            HardwareFeatureSwitches.EnableAndroidEgl ? new AndroidOpenGlGraphicsBackendFactory() : UnavailableAndroidBackendFactory.Instance)
    {
    }

    private sealed class UnavailableAndroidBackendFactory : IHardwareGraphicsBackendFactory
    {
        public static UnavailableAndroidBackendFactory Instance { get; } = new();
        public string BackendName => "Android.GPU.Unavailable";
        public bool IsAvailable => false;
        public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
        {
            backend = null;
            return false;
        }
    }

    protected AndroidHardwareGraphicsBackendFactory(
        IHardwareGraphicsBackendFactory vulkanFactory,
        IHardwareGraphicsBackendFactory eglFactory)
    {
        _vulkanFactory = vulkanFactory ?? throw new ArgumentNullException(nameof(vulkanFactory));
        _eglFactory = eglFactory ?? throw new ArgumentNullException(nameof(eglFactory));
    }

    public string BackendName =>
        _vulkanFactory.IsAvailable ? _vulkanFactory.BackendName
        : _eglFactory.IsAvailable ? _eglFactory.BackendName
        : "Android.GPU.Unavailable";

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
