using System.Buffers;
using System.Diagnostics;
using System.Runtime.Versioning;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux Vulkan 1.0 離屏 2D 渲染後端：持久性影格緩衝區為預乘 Alpha <c>VkImage</c>（R8G8B8A8_UNORM）。
/// 像素精確的不透明傳輸幀走 <c>vkCmdClearColorImage / vkCmdFillBuffer / vkCmdCopyBufferToImage</c> 快速路徑；
/// 其餘 2D 繪圖（Clear、半透明／圓角矩形／橢圓／描邊／線段／線性與放射漸層 ≤ 16 色標／貼圖、Transform / Opacity / 軸對齊剪裁）
/// 直接由 Vulkan SPIR-V SDF 圖形管線光柵化，複雜指令（文字、SVG、路徑、濾鏡、超過 16 色標漸層等）由軟體繪成透明疊加層後在 Vulkan 合成；
/// 僅含 <c>SaveLayer</c>／非軸對齊或遮罩剪裁等無法逐指令轉發的指令才整幀回退軟體光柵再上傳。
/// <see cref="GraphicsFrameStats.UsedGpu"/> 僅在 Vulkan 實際光柵化且實體裝置為真實硬體（非 llvmpipe / CPU）時為 true。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
public sealed class LinuxVulkanGraphicsBackend : IGraphicsBackend
{
    internal const string VulkanLib = "libvulkan.so.1";

    private readonly Lock _gate = new();
    private readonly string _platformPrefix;
    private readonly LinuxVulkanDevice _device;
    private readonly LinuxVulkanPipeline _pipeline;
    private readonly SoftwareGraphicsBackend _software;
    private readonly LinuxVulkanFramePlanner _planner = new();
    private readonly CommandBuffer _overlayBuffer = new(8);
    private readonly Morion.Graphics.Hardware.Interop.NativeMemoryPressureTracker _memoryPressure = new();
    private byte[] _overlayRgba = [];
    private byte[] _readbackCache = [];
    private bool _readbackValid;
    private bool _softwareInSync;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public LinuxVulkanGraphicsBackend(int width, int height)
        : this(width, height, "Linux")
    {
    }

    internal LinuxVulkanGraphicsBackend(int width, int height, string platformPrefix)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            throw new PlatformNotSupportedException("Vulkan backend is only supported on Linux and Android.");

        if (HardwareFeatureSwitches.EnableAndroid) AndroidNativeLibraryResolver.EnsureRegistered();
        _platformPrefix = string.IsNullOrWhiteSpace(platformPrefix) ? "Linux" : platformPrefix;

        width = Math.Max(1, width);
        height = Math.Max(1, height);
        _device = new LinuxVulkanDevice(width, height);
        try
        {
            _pipeline = new LinuxVulkanPipeline(_device);
            try
            {
                _software = new SoftwareGraphicsBackend(width, height);
            }
            catch
            {
                _pipeline.Dispose();
                throw;
            }
        }
        catch
        {
            _device.Dispose();
            throw;
        }

        _softwareInSync = true; // 兩邊初始皆為全透明
        _memoryPressure.Update((long)width * height * 8L);
        LastStats = new GraphicsFrameStats(BackendName, 0, 0, UsedGpu: false);
    }

    /// <summary>實際選用的 Vulkan 實體裝置名稱（例如 <c>llvmpipe (LLVM 20.1.2, 256 bits)</c>）。</summary>
    public string PhysicalDeviceName => _device.PhysicalDeviceName;

    /// <summary>所選實體裝置是否為真實硬體 GPU（llvmpipe / lavapipe / SwiftShader 等 CPU 實作為 false）。</summary>
    public bool IsHardwareDevice => _device.IsHardwareDevice;

    /// <summary>最近一次 <see cref="Submit"/> 是否由 Vulkan 指令／圖形管線渲染（false 代表整幀軟體回退或無繪圖指令）。</summary>
    public bool LastFrameRenderedOnVulkan { get; private set; }

    public string BackendName => $"{_platformPrefix}.Vulkan ({PhysicalDeviceName}, {(IsHardwareDevice ? "GPU" : "CPU")})";
    public int Width => _device.Width;
    public int Height => _device.Height;
    public GraphicsFrameStats LastStats { get; private set; }

    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (width == Width && height == Height) return;

            _device.Resize(width, height);
            _pipeline.OnDeviceResized();
            _software.Resize(width, height);
            _softwareInSync = false; // 下次回退時由 Vulkan 影像重新灌入
            _readbackValid = false;
            _memoryPressure.Update((long)width * height * 8L);
        }
    }

    public void Submit(CommandBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long t0 = Stopwatch.GetTimestamp();

            bool renderedOnVulkan = false;
            bool hasGpuRasterOps = false;
            if (_planner.TryPlan(buffer, Width, Height))
            {
                if (_planner.Commands.Count > 0)
                {
                    _device.EnsureUploadCapacity(_planner.UploadBytes);
                    _device.ExecuteNative(_planner.Commands);
                    _softwareInSync = false;
                    _readbackValid = false;
                    renderedOnVulkan = true;
                    hasGpuRasterOps = true;
                }
            }
            else if (!LinuxVulkanOpRouting.RequiresFullSoftwareFrame(buffer))
            {
                int gpuOps = ExecuteOnVulkanPipeline(buffer);
                renderedOnVulkan = true;
                hasGpuRasterOps = gpuOps > 0;
                _softwareInSync = false;
                _readbackValid = false;
            }
            else
            {
                SubmitViaSoftwareAndUpload(buffer);
            }

            LastFrameRenderedOnVulkan = renderedOnVulkan;
            long us = ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
            LastStats = new GraphicsFrameStats(BackendName, buffer.Ops.Length, us, UsedGpu: hasGpuRasterOps && IsHardwareDevice);
        }
    }

    private int ExecuteOnVulkanPipeline(CommandBuffer buffer)
    {
        var matrixStack = new Stack<Matrix3x3>();
        var opacityStack = new Stack<float>();
        var clipStack = new Stack<RectF>();
        matrixStack.Push(Matrix3x3.Identity);
        opacityStack.Push(1f);
        clipStack.Push(new RectF(0f, 0f, Width, Height));
        int gpuOps = 0;
        bool frameOk = false;

        _pipeline.BeginFrame();
        try
        {
            _pipeline.SetScissor(clipStack.Peek());
            ReadOnlySpan<DrawOp> ops = buffer.Ops;
            for (int i = 0; i < ops.Length; i++)
            {
                ref readonly DrawOp op = ref ops[i];
                float alpha = opacityStack.Peek() * op.Opacity;
                matrixStack.Peek().TryToTransform2D(out Transform2D cur);
                switch (op.Kind)
                {
                    case DrawOpKind.Clear:
                        _pipeline.Clear(op.Color);
                        _pipeline.SetScissor(clipStack.Peek());
                        gpuOps++;
                        break;
                    case DrawOpKind.PushClip:
                        clipStack.Push(clipStack.Peek().Intersect(cur.MapRect(op.Bounds)));
                        _pipeline.SetScissor(clipStack.Peek());
                        break;
                    case DrawOpKind.PopClip:
                        if (clipStack.Count > 1) clipStack.Pop();
                        _pipeline.SetScissor(clipStack.Peek());
                        break;
                    case DrawOpKind.PushTransform:
                        matrixStack.Push(Matrix3x3.Multiply(matrixStack.Peek(), Matrix3x3.FromTransform2D(op.Transform)));
                        break;
                    case DrawOpKind.PopTransform:
                        if (matrixStack.Count > 1) matrixStack.Pop();
                        break;
                    case DrawOpKind.PushOpacity:
                        opacityStack.Push(opacityStack.Peek() * Math.Clamp(op.Opacity, 0f, 1f));
                        break;
                    case DrawOpKind.PopOpacity:
                        if (opacityStack.Count > 1) opacityStack.Pop();
                        break;
                    default:
                        if (LinuxVulkanOpRouting.Route(in op) == LinuxVulkanOpRoute.Gpu)
                        {
                            DrawPipelineOp(in op, buffer, in cur, alpha);
                            gpuOps++;
                        }
                        else
                        {
                            DrawSoftwareOverlay(in op, buffer, in cur, opacityStack.Peek());
                        }
                        break;
                }
            }
            frameOk = true;
        }
        finally
        {
            if (frameOk) _pipeline.EndFrame();
            else _pipeline.AbortFrame();
        }
        return gpuOps;
    }

    private void DrawPipelineOp(in DrawOp op, CommandBuffer buffer, in Transform2D xf, float alpha)
    {
        switch (op.Kind)
        {
            case DrawOpKind.FillRect:
                _pipeline.FillRoundRect(in xf, op.Bounds, 0f, op.Color, alpha);
                break;
            case DrawOpKind.StrokeRect:
                _pipeline.StrokeRoundRect(in xf, op.Bounds, 0f, op.StrokeWidth, op.Color, alpha);
                break;
            case DrawOpKind.FillRoundRect:
                _pipeline.FillRoundRect(in xf, op.Bounds, op.CornerRadius, op.Color, alpha);
                break;
            case DrawOpKind.StrokeRoundRect:
                _pipeline.StrokeRoundRect(in xf, op.Bounds, op.CornerRadius, op.StrokeWidth, op.Color, alpha);
                break;
            case DrawOpKind.FillEllipse:
                _pipeline.FillEllipse(in xf, op.Bounds, op.Color, alpha);
                break;
            case DrawOpKind.StrokeEllipse:
                _pipeline.StrokeEllipse(in xf, op.Bounds, op.StrokeWidth, op.Color, alpha);
                break;
            case DrawOpKind.DrawLine:
                _pipeline.DrawLine(in xf, new PointF(op.Bounds.X, op.Bounds.Y), new PointF(op.Bounds.Right, op.Bounds.Bottom),
                    op.StrokeWidth, op.StrokeCap, op.Color, alpha);
                break;
            case DrawOpKind.FillLinearGradient:
                _pipeline.FillLinearGradient(in xf, op.Bounds, op.CornerRadius, op.ScalarA,
                    buffer.GetStops(op.DataOffset, op.DataLength), alpha);
                break;
            case DrawOpKind.FillRadialGradient:
                _pipeline.FillRadialGradient(in xf, op.Bounds, op.CornerRadius, new PointF(op.ScalarA, op.ScalarB),
                    op.ScalarC, buffer.GetStops(op.DataOffset, op.DataLength), alpha);
                break;
            case DrawOpKind.DrawImage:
                _pipeline.DrawImage(in xf, buffer.GetImage(op.ResourceIndex), op.Bounds, op.SecondaryBounds, op.FlagA, op.FlagB, alpha);
                break;
        }
    }

    private void DrawSoftwareOverlay(in DrawOp op, CommandBuffer source, in Transform2D xf, float opacity)
    {
        _overlayBuffer.Reset();
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Transparent });
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = xf });
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.PushOpacity, Opacity = opacity });
        if (!LinuxVulkanOpRouting.TryForward(in op, source, _overlayBuffer))
            throw new InvalidOperationException($"Draw op {op.Kind} cannot be forwarded to the software overlay rasterizer.");

        _software.Submit(_overlayBuffer);
        int needed = Width * Height * 4;
        if (_overlayRgba.Length != needed) _overlayRgba = new byte[needed];
        if (_software.TryCopyRgba(_overlayRgba)) _pipeline.DrawOverlay(_overlayRgba);
    }

    private unsafe void SubmitViaSoftwareAndUpload(CommandBuffer buffer)
    {
        if (!_softwareInSync && !LinuxVulkanFramePlanner.StartsWithFullClear(buffer))
            SeedSoftwareFromVulkan();

        _software.Submit(buffer);
        int bytes = Width * Height * 4;
        if (!_software.TryCopyRgba(new Span<byte>(_device.UploadPointer, bytes)))
            throw new InvalidOperationException("Software rasterizer failed to expose its RGBA framebuffer.");
        _device.UploadFrameFromStaging();
        _softwareInSync = true;
        _readbackValid = false;
    }

    /// <summary>讓軟體鏡像與目前 Vulkan 影像內容相同（未以 Clear 開頭的回退幀需要正確底圖）。</summary>
    private void SeedSoftwareFromVulkan()
    {
        EnsureReadback();
        _software.LoadRgba(_readbackCache);
        _softwareInSync = true;
    }

    private void EnsureReadback()
    {
        int needed = Width * Height * 4;
        if (_readbackCache.Length != needed)
        {
            _readbackCache = new byte[needed];
            _readbackValid = false;
        }
        if (_readbackValid) return;
        _device.ReadbackFrame(_readbackCache);
        _readbackValid = true;
    }

    public bool TryCopyRgba(Span<byte> destination)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int needed = Width * Height * 4;
            if (destination.Length < needed) return false;
            EnsureReadback();
            _readbackCache.AsSpan(0, needed).CopyTo(destination);
            return true;
        }
    }

    public void EncodePng(IBufferWriter<byte> writer)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureReadback();
            PngCodec.Encode(_readbackCache.AsSpan(0, Width * Height * 4), Width, Height, writer);
        }
    }

    ~LinuxVulkanGraphicsBackend() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        if (disposing)
        {
            lock (_gate)
            {
                DisposeNativeHandles(disposing: true);
                _overlayBuffer.Dispose();
                _software.Dispose();
            }
        }
        else
        {
            DisposeNativeHandles(disposing: false);
        }
    }

    private void DisposeNativeHandles(bool disposing)
    {
        // 嚴格先銷毀 Pipeline，再銷毀 Device，避免 Finalizer 順序不定造成 Use-After-Free
        try
        {
            _pipeline.Dispose();
        }
        catch when (!disposing)
        {
        }
        try
        {
            _device.Dispose();
        }
        catch when (!disposing)
        {
        }

        _memoryPressure.Release();
        if (disposing)
        {
            _readbackCache = [];
            _overlayRgba = [];
            _readbackValid = false;
        }
    }
}
