using System.Runtime.Versioning;
using System.Text;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Vulkan 1.0 離屏裝置：實體裝置 / 佇列家族選擇、<c>VkDevice</c>、命令池、命令緩衝區、柵欄、
/// R8G8B8A8_UNORM 離屏影像與主機可見暫存緩衝區（清除、填滿、上傳、回讀）。所有 <c>VkResult</c> 皆檢查，失敗拋出 <see cref="InvalidOperationException"/>。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal sealed unsafe partial class LinuxVulkanDevice : IDisposable
{
    private const ulong FenceTimeoutNanoseconds = 10_000_000_000UL;

    private struct HostBuffer
    {
        public ulong Buffer;
        public ulong Memory;
        public byte* Mapped;
        public long Size;
    }

    private nint _instance;
    private nint _physicalDevice;
    private nint _device;
    private nint _queue;
    private nint _commandBuffer;
    private ulong _commandPool;
    private ulong _fence;
    private uint _queueFamilyIndex;
    private uint[] _memoryTypeFlags = [];
    private ulong _image;
    private ulong _imageMemory;
    private uint _imageLayout;
    private HostBuffer _scratch;
    private HostBuffer _upload;
    private HostBuffer _readback;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public LinuxVulkanDevice(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        PhysicalDeviceName = string.Empty;
        try
        {
            CreateInstance();
            PickPhysicalDevice();
            CreateLogicalDevice();
            CreateCommandInfrastructure();
            AllocateFrameResources(0);
        }
        catch (InvalidOperationException)
        {
            Dispose();
            throw;
        }
        catch (Exception ex)
        {
            Dispose();
            throw new InvalidOperationException("Failed to initialize Vulkan device: " + ex.Message, ex);
        }
    }

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>實際選用的 <c>VkPhysicalDevice</c> 名稱（例如 <c>llvmpipe (LLVM ...)</c>）。</summary>
    public string PhysicalDeviceName { get; private set; }

    /// <summary><c>VkPhysicalDeviceType</c> 數值（4 = CPU）。</summary>
    public uint PhysicalDeviceType { get; private set; }

    /// <summary>是否為真實硬體 GPU（<c>deviceType != CPU</c> 且名稱非 llvmpipe / lavapipe / swiftshader / softpipe）。</summary>
    public bool IsHardwareDevice { get; private set; }

    /// <summary>暫存上傳緩衝區的持續映射指標（容量至少為整幀大小）。</summary>
    public byte* UploadPointer => _upload.Mapped;

    internal nint DeviceHandle => _device;
    internal nint CommandBuffer => _commandBuffer;
    internal ulong ColorImageHandle => _image;
    internal uint ColorImageLayout { get => _imageLayout; set => _imageLayout = value; }

    internal static void Check(int result, string call)
    {
        if (result != VkConst.Success)
            throw new InvalidOperationException($"Vulkan {call} failed (VkResult={result}).");
    }

    private void CreateInstance()
    {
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
            nint instance = 0;
            Check(LinuxVulkanInterop.vkCreateInstance(&createInfo, 0, &instance), nameof(LinuxVulkanInterop.vkCreateInstance));
            if (instance == 0) throw new InvalidOperationException("Vulkan instance handle is null.");
            _instance = instance;
        }
    }

    private void PickPhysicalDevice()
    {
        uint count = 0;
        Check(LinuxVulkanInterop.vkEnumeratePhysicalDevices(_instance, &count, null), nameof(LinuxVulkanInterop.vkEnumeratePhysicalDevices));
        if (count == 0) throw new InvalidOperationException("No Vulkan physical device found.");

        nint[] devices = new nint[count];
        fixed (nint* pDevices = devices)
        {
            int r = LinuxVulkanInterop.vkEnumeratePhysicalDevices(_instance, &count, pDevices);
            if (r != VkConst.Success && r != 5) Check(r, nameof(LinuxVulkanInterop.vkEnumeratePhysicalDevices)); // 5 = VK_INCOMPLETE
        }

        int bestScore = -1;
        byte* props = stackalloc byte[1024];
        for (int i = 0; i < count; i++)
        {
            uint family = FindQueueFamily(devices[i]);
            if (family == uint.MaxValue) continue;

            LinuxVulkanInterop.vkGetPhysicalDeviceProperties(devices[i], props);
            uint type = *(uint*)(props + 16);
            string name = ReadDeviceName(props + 20);
            int score = ScoreDevice(type, name);
            if (score <= bestScore) continue;

            bestScore = score;
            _physicalDevice = devices[i];
            _queueFamilyIndex = family;
            PhysicalDeviceType = type;
            PhysicalDeviceName = name;
            IsHardwareDevice = IsHardwareType(type, name);
        }

        if (_physicalDevice == 0)
            throw new InvalidOperationException("No Vulkan physical device exposes a graphics/transfer queue family.");

        byte* memProps = stackalloc byte[1024];
        LinuxVulkanInterop.vkGetPhysicalDeviceMemoryProperties(_physicalDevice, memProps);
        uint typeCount = Math.Min(*(uint*)memProps, 32u);
        _memoryTypeFlags = new uint[typeCount];
        for (int i = 0; i < typeCount; i++) _memoryTypeFlags[i] = *(uint*)(memProps + 4 + (i * 8));
    }

    private static uint FindQueueFamily(nint physicalDevice)
    {
        uint count = 0;
        LinuxVulkanInterop.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, null);
        if (count == 0) return uint.MaxValue;

        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* pFamilies = families)
            LinuxVulkanInterop.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, pFamilies);

        const uint both = VkConst.QueueGraphicsBit | VkConst.QueueTransferBit;
        uint graphicsOnly = uint.MaxValue;
        for (uint i = 0; i < count; i++)
        {
            if (families[i].queueCount == 0 || (families[i].queueFlags & VkConst.QueueGraphicsBit) == 0) continue;
            if ((families[i].queueFlags & both) == both) return i;
            if (graphicsOnly == uint.MaxValue) graphicsOnly = i; // GRAPHICS 佇列依規格隱含支援傳輸操作
        }
        return graphicsOnly;
    }

    private static string ReadDeviceName(byte* pName)
    {
        int len = 0;
        while (len < 256 && pName[len] != 0) len++;
        return Encoding.UTF8.GetString(pName, len);
    }

    private static bool IsHardwareType(uint type, string name) =>
        type != VkConst.DeviceTypeCpu &&
        !name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("lavapipe", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("swiftshader", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("softpipe", StringComparison.OrdinalIgnoreCase);

    private static int ScoreDevice(uint type, string name)
    {
        if (!IsHardwareType(type, name)) return 1;
        return type switch
        {
            VkConst.DeviceTypeDiscreteGpu => 100,
            VkConst.DeviceTypeIntegratedGpu => 90,
            VkConst.DeviceTypeVirtualGpu => 80,
            _ => 50
        };
    }

    private void CreateLogicalDevice()
    {
        float priority = 1f;
        var queueInfo = new VkDeviceQueueCreateInfo
        {
            sType = VkConst.StructDeviceQueueCreateInfo,
            queueFamilyIndex = _queueFamilyIndex,
            queueCount = 1,
            pQueuePriorities = (nint)(&priority)
        };
        var deviceInfo = new VkDeviceCreateInfo
        {
            sType = VkConst.StructDeviceCreateInfo,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = (nint)(&queueInfo)
        };
        nint device = 0;
        Check(LinuxVulkanInterop.vkCreateDevice(_physicalDevice, &deviceInfo, 0, &device), nameof(LinuxVulkanInterop.vkCreateDevice));
        _device = device;

        nint queue = 0;
        LinuxVulkanInterop.vkGetDeviceQueue(_device, _queueFamilyIndex, 0, &queue);
        if (queue == 0) throw new InvalidOperationException("vkGetDeviceQueue returned a null queue.");
        _queue = queue;
    }

    private void CreateCommandInfrastructure()
    {
        var poolInfo = new VkCommandPoolCreateInfo
        {
            sType = VkConst.StructCommandPoolCreateInfo,
            flags = VkConst.CommandPoolResetCommandBufferBit,
            queueFamilyIndex = _queueFamilyIndex
        };
        ulong pool = 0;
        Check(LinuxVulkanInterop.vkCreateCommandPool(_device, &poolInfo, 0, &pool), nameof(LinuxVulkanInterop.vkCreateCommandPool));
        _commandPool = pool;

        var allocInfo = new VkCommandBufferAllocateInfo
        {
            sType = VkConst.StructCommandBufferAllocateInfo,
            commandPool = _commandPool,
            level = VkConst.CommandBufferLevelPrimary,
            commandBufferCount = 1
        };
        nint cb = 0;
        Check(LinuxVulkanInterop.vkAllocateCommandBuffers(_device, &allocInfo, &cb), nameof(LinuxVulkanInterop.vkAllocateCommandBuffers));
        _commandBuffer = cb;

        var fenceInfo = new VkFenceCreateInfo { sType = VkConst.StructFenceCreateInfo };
        ulong fence = 0;
        Check(LinuxVulkanInterop.vkCreateFence(_device, &fenceInfo, 0, &fence), nameof(LinuxVulkanInterop.vkCreateFence));
        _fence = fence;
    }

    private uint FindMemoryType(uint typeBits, uint preferred, uint required)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            uint want = pass == 0 ? preferred | required : required;
            for (int i = 0; i < _memoryTypeFlags.Length; i++)
            {
                if ((typeBits & (1u << i)) != 0 && (_memoryTypeFlags[i] & want) == want) return (uint)i;
            }
        }
        throw new InvalidOperationException("No suitable Vulkan memory type found.");
    }

    private ulong AllocateMemory(in VkMemoryRequirements req, uint preferred, uint required)
    {
        var info = new VkMemoryAllocateInfo
        {
            sType = VkConst.StructMemoryAllocateInfo,
            allocationSize = req.size,
            memoryTypeIndex = FindMemoryType(req.memoryTypeBits, preferred, required)
        };
        ulong memory = 0;
        Check(LinuxVulkanInterop.vkAllocateMemory(_device, &info, 0, &memory), nameof(LinuxVulkanInterop.vkAllocateMemory));
        return memory;
    }

    private HostBuffer CreateHostBuffer(long size, uint usage)
    {
        var buf = new HostBuffer { Size = size };
        try
        {
            var info = new VkBufferCreateInfo
            {
                sType = VkConst.StructBufferCreateInfo,
                size = (ulong)size,
                usage = usage
            };
            ulong buffer = 0;
            Check(LinuxVulkanInterop.vkCreateBuffer(_device, &info, 0, &buffer), nameof(LinuxVulkanInterop.vkCreateBuffer));
            buf.Buffer = buffer;

            VkMemoryRequirements req;
            LinuxVulkanInterop.vkGetBufferMemoryRequirements(_device, buf.Buffer, &req);
            const uint hostFlags = VkConst.MemoryHostVisibleBit | VkConst.MemoryHostCoherentBit;
            buf.Memory = AllocateMemory(in req, hostFlags, hostFlags);
            Check(LinuxVulkanInterop.vkBindBufferMemory(_device, buf.Buffer, buf.Memory, 0), nameof(LinuxVulkanInterop.vkBindBufferMemory));

            void* mapped = null;
            Check(LinuxVulkanInterop.vkMapMemory(_device, buf.Memory, 0, VkConst.WholeSize, 0, &mapped), nameof(LinuxVulkanInterop.vkMapMemory));
            buf.Mapped = (byte*)mapped;
            return buf;
        }
        catch
        {
            DestroyHostBuffer(_device, ref buf);
            throw;
        }
    }

    private static void DestroyHostBuffer(nint dev, ref HostBuffer buf)
    {
        if (dev != 0)
        {
            if (buf.Mapped != null) LinuxVulkanInterop.vkUnmapMemory(dev, buf.Memory);
            if (buf.Buffer != 0) LinuxVulkanInterop.vkDestroyBuffer(dev, buf.Buffer, 0);
            if (buf.Memory != 0) LinuxVulkanInterop.vkFreeMemory(dev, buf.Memory, 0);
        }
        buf = default;
    }

    /// <summary>建立整幀大小的離屏影像與三個暫存緩衝區；<paramref name="minUploadBytes"/> 為上傳緩衝區最小容量。</summary>
    private void AllocateFrameResources(long minUploadBytes)
    {
        long frameBytes = (long)Width * Height * 4;
        CreateImage();
        _scratch = CreateHostBuffer(frameBytes, VkConst.BufferUsageTransferSrcBit | VkConst.BufferUsageTransferDstBit);
        _upload = CreateHostBuffer(Math.Max(frameBytes, minUploadBytes), VkConst.BufferUsageTransferSrcBit);
        _readback = CreateHostBuffer(frameBytes, VkConst.BufferUsageTransferDstBit);
        InitializeImageToTransparent();
    }

    private void FreeFrameResources(nint dev)
    {
        DestroyHostBuffer(dev, ref _scratch);
        DestroyHostBuffer(dev, ref _upload);
        DestroyHostBuffer(dev, ref _readback);
        if (dev != 0)
        {
            if (_image != 0) LinuxVulkanInterop.vkDestroyImage(dev, _image, 0);
            if (_imageMemory != 0) LinuxVulkanInterop.vkFreeMemory(dev, _imageMemory, 0);
        }
        _image = 0;
        _imageMemory = 0;
        _imageLayout = VkConst.LayoutUndefined;
    }

    internal (ulong Buffer, ulong Memory) CreateHostBufferRaw(long size, uint usage, out byte* mapped)
    {
        HostBuffer buf = CreateHostBuffer(size, usage);
        mapped = buf.Mapped;
        return (buf.Buffer, buf.Memory);
    }

    internal (ulong Image, ulong Memory) CreateDeviceImage(int width, int height, uint usage)
    {
        var info = new VkImageCreateInfo
        {
            sType = VkConst.StructImageCreateInfo,
            imageType = 1, // VK_IMAGE_TYPE_2D
            format = VkConst.FormatR8G8B8A8Unorm,
            extentWidth = (uint)Math.Max(1, width),
            extentHeight = (uint)Math.Max(1, height),
            extentDepth = 1,
            mipLevels = 1,
            arrayLayers = 1,
            samples = 1, // VK_SAMPLE_COUNT_1_BIT
            tiling = 0, // VK_IMAGE_TILING_OPTIMAL
            usage = usage,
            sharingMode = 0,
            initialLayout = VkConst.LayoutUndefined
        };
        ulong image = 0;
        Check(LinuxVulkanInterop.vkCreateImage(_device, &info, 0, &image), nameof(LinuxVulkanInterop.vkCreateImage));
        ulong memory = 0;
        try
        {
            VkMemoryRequirements req;
            LinuxVulkanInterop.vkGetImageMemoryRequirements(_device, image, &req);
            memory = AllocateMemory(in req, VkConst.MemoryDeviceLocalBit, 0);
            Check(LinuxVulkanInterop.vkBindImageMemory(_device, image, memory, 0), nameof(LinuxVulkanInterop.vkBindImageMemory));
            return (image, memory);
        }
        catch
        {
            if (image != 0) LinuxVulkanInterop.vkDestroyImage(_device, image, 0);
            if (memory != 0) LinuxVulkanInterop.vkFreeMemory(_device, memory, 0);
            throw;
        }
    }

    private void CreateImage()
    {
        const uint usage = VkConst.ImageUsageTransferSrcBit | VkConst.ImageUsageTransferDstBit | VkConst.ImageUsageColorAttachmentBit;
        (_image, _imageMemory) = CreateDeviceImage(Width, Height, usage);
        _imageLayout = VkConst.LayoutUndefined;
    }

    /// <summary>重新配置離屏影像（尺寸改變時呼叫）；新影像內容為全透明，並重設所有緩存。</summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height) return;

        long keepUpload = _upload.Size;
        Check(LinuxVulkanInterop.vkDeviceWaitIdle(_device), nameof(LinuxVulkanInterop.vkDeviceWaitIdle));
        FreeFrameResources(_device);
        Width = width;
        Height = height;
        AllocateFrameResources(keepUpload);
    }

    /// <summary>確保暫存上傳緩衝區容量至少 <paramref name="bytes"/>（不足時重新配置）。</summary>
    public void EnsureUploadCapacity(long bytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_upload.Size >= bytes) return;
        Check(LinuxVulkanInterop.vkDeviceWaitIdle(_device), nameof(LinuxVulkanInterop.vkDeviceWaitIdle));
        DestroyHostBuffer(_device, ref _upload);
        _upload = CreateHostBuffer(bytes, VkConst.BufferUsageTransferSrcBit);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        nint dev = Interlocked.Exchange(ref _device, 0);
        nint instance = Interlocked.Exchange(ref _instance, 0);
        if (dev != 0)
        {
            _ = LinuxVulkanInterop.vkDeviceWaitIdle(dev);
            FreeFrameResources(dev);
            if (_fence != 0) LinuxVulkanInterop.vkDestroyFence(dev, _fence, 0);
            if (_commandPool != 0) LinuxVulkanInterop.vkDestroyCommandPool(dev, _commandPool, 0);
            LinuxVulkanInterop.vkDestroyDevice(dev, 0);
        }
        if (instance != 0) LinuxVulkanInterop.vkDestroyInstance(instance, 0);
        _fence = 0;
        _commandPool = 0;
        _commandBuffer = 0;
        _queue = 0;
    }
}
