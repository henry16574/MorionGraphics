using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// macOS Metal GPU 後端工廠：探測 <c>Metal.framework</c> 與系統預設 <c>MTLDevice</c>。
/// 提供 <c>protected virtual</c> 測試接縫以便於非 macOS 主機透過 Extract-and-Override 完整驗證工廠分支。
/// </summary>
[SupportedOSPlatform("macos")]
public class MacOsMetalGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private bool? _available;

    public string BackendName => "macOS.Metal.GPU";

    public bool IsAvailable
    {
        get
        {
            if (!IsMacOsPlatform()) return false;
            if (_available.HasValue) return _available.Value;
            try
            {
                IMetalNativeBridge bridge = CreateBridge();
                if (!bridge.TryLoadMetalLibrary())
                {
                    _available = false;
                    return false;
                }
                nint dev = bridge.CreateSystemDefaultDevice();
                if (dev != 0) bridge.Release(dev);
                _available = dev != 0;
                return _available.Value;
            }
            catch
            {
                _available = false;
                return false;
            }
        }
    }

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!IsAvailable) return false;
        try
        {
            backend = CreateBackendInstance(width, height, CreateBridge());
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>平台判定測試接縫。</summary>
    protected virtual bool IsMacOsPlatform() => OperatingSystem.IsMacOS();

    /// <summary>建立 Metal 原生橋接實作（供 Extract-and-Override 單元測試覆寫）。</summary>
    internal virtual IMetalNativeBridge CreateBridge() => MacOsMetalNativeBridge.Instance;

    /// <summary>建立後端實例（供 Extract-and-Override 單元測試覆寫）。</summary>
    internal virtual IGraphicsBackend CreateBackendInstance(int width, int height, IMetalNativeBridge bridge) =>
        new MacOsMetalGraphicsBackend(width, height, bridge);
}

/// <summary>
/// macOS Metal GPU 2D 與 SkSL 離屏渲染後端：
/// 以 MSL 2.0 SDF 著色器直接於 GPU 光柵化 Clear／矩形／圓角矩形／橢圓／線段／線性與徑向漸層／圖片，
/// 並支援 Transform、Opacity 與軸對齊剪裁；複雜指令（文字／路徑／SVG／濾鏡等）由純託管軟體光柵器繪成透明疊加層後交由 Metal 合成；
/// 含 <c>SaveLayer</c> 或非軸對齊剪裁之緩衝區則整幀回退至軟體光柵器，且 <see cref="GraphicsFrameStats.UsedGpu"/> 誠實反映實際執行路徑。
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacOsMetalGraphicsBackend : IGraphicsBackend
{
    internal const string MetalLib = MacOsMetalNativeBridge.MetalLib;

    private readonly Lock _gate = new();
    private readonly IMetalNativeBridge _bridge;
    private readonly SoftwareGraphicsBackend _rasterizer;
    private readonly MacOsMetalPipeline _pipeline;
    private readonly CommandBuffer _overlayBuffer = new(8);
    private readonly Morion.Graphics.Hardware.Interop.NativeMemoryPressureTracker _memoryPressure = new();
    private nint _mtlDevice;
    private nint _commandQueue;
    private byte[] _overlayRgba = [];
    private byte[] _rgbaCache = [];
    private bool _cacheValid;
    private bool _hasGpuFrame;
    private bool _softwareHoldsFrame;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public MacOsMetalGraphicsBackend(int width, int height)
        : this(width, height, MacOsMetalNativeBridge.Instance, enforceMacOs: true)
    {
    }

    internal MacOsMetalGraphicsBackend(int width, int height, IMetalNativeBridge bridge)
        : this(width, height, bridge, enforceMacOs: false)
    {
    }

    private MacOsMetalGraphicsBackend(int width, int height, IMetalNativeBridge bridge, bool enforceMacOs)
    {
        if (enforceMacOs && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Metal backend is only supported on macOS.");
        ArgumentNullException.ThrowIfNull(bridge);

        _bridge = bridge;
        _mtlDevice = _bridge.CreateSystemDefaultDevice();
        if (_mtlDevice == 0)
            throw new InvalidOperationException("No Metal GPU device available.");

        _commandQueue = _bridge.NewCommandQueue(_mtlDevice);
        if (_commandQueue == 0)
        {
            _bridge.Release(_mtlDevice);
            _mtlDevice = 0;
            throw new InvalidOperationException("Failed to create Metal command queue.");
        }

        try
        {
            _pipeline = new MacOsMetalPipeline(_bridge, _mtlDevice, _commandQueue, Math.Max(1, width), Math.Max(1, height));
        }
        catch
        {
            _bridge.Release(_commandQueue);
            _bridge.Release(_mtlDevice);
            _commandQueue = 0;
            _mtlDevice = 0;
            throw;
        }

        _rasterizer = new SoftwareGraphicsBackend(width, height);
        _memoryPressure.Update((long)_rasterizer.Width * _rasterizer.Height * 4L);
        LastStats = new GraphicsFrameStats(BackendName, 0, 0, UsedGpu: false);
        if (!ReferenceEquals(_bridge, MacOsMetalNativeBridge.Instance))
        {
            GC.SuppressFinalize(this);
        }
    }

    public string BackendName => "macOS.Metal.GPU";
    public int Width => _rasterizer.Width;
    public int Height => _rasterizer.Height;
    public GraphicsFrameStats LastStats { get; private set; }

    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rasterizer.Resize(width, height);
            _pipeline.Resize(_rasterizer.Width, _rasterizer.Height);
            _softwareHoldsFrame = false;
            _hasGpuFrame = false;
            _cacheValid = false;
            _memoryPressure.Update((long)_rasterizer.Width * _rasterizer.Height * 4L);
        }
    }

    public void Submit(CommandBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long t0 = Stopwatch.GetTimestamp();
            _cacheValid = false;
            int opCount = buffer.Ops.Length;
            bool usedGpu;

            if (MacOsMetalOpRouting.RequiresFullSoftwareFrame(buffer))
            {
                SubmitFullSoftwareFrame(buffer);
                usedGpu = false;
            }
            else
            {
                int gpuRasterOps = ExecuteOnGpu(buffer);
                usedGpu = gpuRasterOps > 0;
                _softwareHoldsFrame = false;
                _hasGpuFrame = true;
            }

            long us = ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
            LastStats = new GraphicsFrameStats(BackendName, opCount, us, usedGpu);
        }
    }

    public bool TryCopyRgba(Span<byte> destination)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int needed = Width * Height * 4;
            if (destination.Length < needed) return false;
            if (_softwareHoldsFrame) return _rasterizer.TryCopyRgba(destination);
            EnsureGpuReadback();
            _rgbaCache.AsSpan(0, needed).CopyTo(destination);
            return true;
        }
    }

    public void EncodePng(IBufferWriter<byte> writer)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_softwareHoldsFrame)
            {
                _rasterizer.EncodePng(writer);
                return;
            }
            EnsureGpuReadback();
            PngCodec.Encode(_rgbaCache.AsSpan(0, Width * Height * 4), Width, Height, writer);
        }
    }

    private void SubmitFullSoftwareFrame(CommandBuffer buffer)
    {
        bool startsWithClear = buffer.Ops.Length > 0 && buffer.Ops[0].Kind == DrawOpKind.Clear;
        if (!startsWithClear && !_softwareHoldsFrame && _hasGpuFrame)
        {
            EnsureGpuReadback();
            _rasterizer.LoadRgba(_rgbaCache);
        }
        else if (startsWithClear)
        {
            using var clear = new CommandBuffer(8);
            clear.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Transparent });
            _rasterizer.Submit(clear);
        }
        _rasterizer.Submit(buffer);
        _softwareHoldsFrame = true;
    }

    private void EnsureGpuReadback()
    {
        if (_cacheValid) return;
        int needed = Width * Height * 4;
        if (_rgbaCache.Length != needed) _rgbaCache = new byte[needed];
        _pipeline.ReadPixels(_rgbaCache);
        _cacheValid = true;
    }

    private int ExecuteOnGpu(CommandBuffer buffer)
    {
        var xfStack = new Stack<Transform2D>();
        var opacityStack = new Stack<float>();
        var clipStack = new Stack<RectF>();
        Transform2D cur = Transform2D.Identity;
        opacityStack.Push(1f);
        clipStack.Push(new RectF(0f, 0f, Width, Height));
        int gpuRasterOps = 0;
        bool startsWithClear = buffer.Ops.Length > 0 && buffer.Ops[0].Kind == DrawOpKind.Clear;
        bool preserveGpu = !startsWithClear && !_softwareHoldsFrame && _hasGpuFrame;

        _pipeline.BeginFrame(clearTarget: !preserveGpu);
        try
        {
            if (!startsWithClear && _softwareHoldsFrame)
            {
                int needed = Width * Height * 4;
                if (_overlayRgba.Length != needed) _overlayRgba = new byte[needed];
                if (_rasterizer.TryCopyRgba(_overlayRgba)) _pipeline.DrawOverlay(_overlayRgba);
            }

            _pipeline.SetScissor(clipStack.Peek());
            ReadOnlySpan<DrawOp> ops = buffer.Ops;
            for (int i = 0; i < ops.Length; i++)
            {
                ref readonly DrawOp op = ref ops[i];
                float alpha = opacityStack.Peek() * op.Opacity;
                switch (op.Kind)
                {
                    case DrawOpKind.Clear:
                        _pipeline.Clear(op.Color);
                        _pipeline.SetScissor(clipStack.Peek());
                        gpuRasterOps++;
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
                        xfStack.Push(cur);
                        cur = Transform2D.Multiply(op.Transform, in cur);
                        break;
                    case DrawOpKind.PopTransform:
                        if (xfStack.Count > 0) cur = xfStack.Pop();
                        break;
                    case DrawOpKind.PushOpacity:
                        opacityStack.Push(opacityStack.Peek() * Math.Clamp(op.Opacity, 0f, 1f));
                        break;
                    case DrawOpKind.PopOpacity:
                        if (opacityStack.Count > 1) opacityStack.Pop();
                        break;
                    default:
                        if (MacOsMetalOpRouting.Route(in op) == MacOsMetalOpRoute.Gpu)
                        {
                            DrawNative(in op, buffer, in cur, alpha);
                            gpuRasterOps++;
                        }
                        else
                        {
                            DrawSoftwareOverlay(in op, buffer, in cur, opacityStack.Peek());
                        }
                        break;
                }
            }
        }
        finally
        {
            _pipeline.EndFrame();
        }
        return gpuRasterOps;
    }

    private void DrawNative(in DrawOp op, CommandBuffer buffer, in Transform2D xf, float alpha)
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
                _pipeline.FillLinearGradient(in xf, op.Bounds, op.CornerRadius, op.ScalarA, buffer.GetStops(op.DataOffset, op.DataLength), alpha);
                break;
            case DrawOpKind.FillRadialGradient:
                _pipeline.FillRadialGradient(in xf, op.Bounds, op.CornerRadius, new PointF(op.ScalarA, op.ScalarB), op.ScalarC,
                    buffer.GetStops(op.DataOffset, op.DataLength), alpha);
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
        if (!MacOsMetalOpRouting.TryForward(in op, source, _overlayBuffer))
            throw new InvalidOperationException($"Draw op {op.Kind} cannot be forwarded to the software overlay rasterizer.");

        _rasterizer.Submit(_overlayBuffer);
        int needed = Width * Height * 4;
        if (_overlayRgba.Length != needed) _overlayRgba = new byte[needed];
        if (_rasterizer.TryCopyRgba(_overlayRgba)) _pipeline.DrawOverlay(_overlayRgba);
    }

    ~MacOsMetalGraphicsBackend() => Dispose(disposing: false);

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
                ReleaseMetalHandles(disposing: true);
                _overlayBuffer.Dispose();
                _rasterizer.Dispose();
            }
        }
        else
        {
            ReleaseMetalHandles(disposing: false);
        }
        _memoryPressure.Release();
    }

    private void ReleaseMetalHandles(bool disposing)
    {
        nint cmdQueue = Interlocked.Exchange(ref _commandQueue, 0);
        nint mtlDevice = Interlocked.Exchange(ref _mtlDevice, 0);
        try
        {
            _pipeline.Dispose();
            if (cmdQueue != 0) _bridge.Release(cmdQueue);
            if (mtlDevice != 0) _bridge.Release(mtlDevice);
        }
        catch when (!disposing)
        {
            // Finalizer 路徑禁止拋出例外
        }
    }
}
