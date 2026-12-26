using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Linux EGL + OpenGL ES 3.00 離屏渲染後端工廠（探測 libEGL / libGLESv2 與可建立之 GLES 3.0 Context）。</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
public sealed partial class LinuxOpenGlGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private bool? _available;

    public string BackendName => "Linux.EGL.GLES3";

    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidBionicHost()) return false;
            if (_available.HasValue) return _available.Value;
            try
            {
                if (!LinuxEglContext.TryGetDisplay(out _)) { _available = false; return false; }
                using LinuxEglContext probe = LinuxEglContext.Create();
                _available = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                _available = false;
            }
            return _available.Value;
        }
    }

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!IsAvailable) return false;
        try
        {
            backend = new LinuxOpenGlGraphicsBackend(width, height);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>
/// Linux EGL + OpenGL ES 3.00 離屏 2D 渲染後端：持久 EGL Pbuffer Context + RGBA8 FBO，
/// 以 SDF 著色器在 GPU 光柵化 Clear／矩形／圓角矩形／橢圓／線段／線性漸層／圖片與 Transform／Opacity／軸對齊剪裁；
/// 文字／SVG／路徑／濾鏡等複雜指令先由純託管軟體光柵器繪成透明疊加層再由 GPU 合成；
/// 含圖層或非軸對齊剪裁等無法逐指令轉發之緩衝區整幀改由軟體光柵器繪製。
/// 描邊在非等比縮放 Transform 下依幾何變換（與 Direct2D 相同，線寬隨軸縮放），軟體後端軸對齊快速路徑則以裝置空間固定線寬。
/// 預設 Mesa 在 WSL2 回報 llvmpipe（CPU）；設定 <c>GALLIUM_DRIVER=d3d12</c> 後 EGL 才會走 <c>D3D12 (NVIDIA ...)</c> 真實 GPU。
/// <see cref="GraphicsFrameStats.UsedGpu"/> 僅在 GPU 實際光柵化至少一個指令，且 EGL 驅動並非 CPU 軟體光柵器（llvmpipe 等）時為 true。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
public sealed unsafe partial class LinuxOpenGlGraphicsBackend : IGraphicsBackend
{
    internal const string EglLib = LinuxGlesNative.EglLib;
    internal const string GlesLib = LinuxGlesNative.GlesLib;

    private readonly Lock _gate = new();
    private readonly SoftwareGraphicsBackend _rasterizer;
    private readonly LinuxEglContext _context;
    private readonly LinuxGlesPipeline _pipeline;
    private readonly CommandBuffer _overlayBuffer = new(8);
    private readonly Morion.Graphics.Hardware.Interop.NativeMemoryPressureTracker _memoryPressure = new();
    private byte[] _overlayRgba = [];
    private byte[] _rgbaCache = [];
    private bool _cacheValid;
    private bool _hasGpuFrame;
    private bool _softwareHoldsFrame;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public LinuxOpenGlGraphicsBackend(int width, int height)
        : this(width, height, "Linux")
    {
    }

    internal LinuxOpenGlGraphicsBackend(int width, int height, string platformPrefix)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            throw new PlatformNotSupportedException("EGL/OpenGL ES backend is only supported on Linux and Android.");

        if (HardwareFeatureSwitches.EnableAndroid) AndroidNativeLibraryResolver.EnsureRegistered();
        string prefix = string.IsNullOrWhiteSpace(platformPrefix) ? "Linux" : platformPrefix;

        _context = LinuxEglContext.Create();
        try
        {
            _context.MakeCurrent();
            try
            {
                _pipeline = new LinuxGlesPipeline(Math.Max(1, width), Math.Max(1, height));
                _pipeline.BeginFrame();
                _pipeline.EndFrame();
            }
            finally
            {
                _context.ReleaseCurrent();
            }
        }
        catch
        {
            _context.Dispose();
            throw;
        }

        _rasterizer = new SoftwareGraphicsBackend(width, height);
        _memoryPressure.Update((long)_rasterizer.Width * _rasterizer.Height * 4L);
        BackendName = _context.IsSoftwareRenderer
            ? $"{prefix}.EGL.GLES3 ({_context.Renderer}, CPU)"
            : $"{prefix}.EGL.GLES3 ({_context.Renderer})";
        LastStats = new GraphicsFrameStats(BackendName, 0, 0, UsedGpu: false);
    }

    public string BackendName { get; }
    public int Width => _rasterizer.Width;
    public int Height => _rasterizer.Height;
    public GraphicsFrameStats LastStats { get; private set; }

    /// <summary>EGL 驅動回報之 <c>GL_RENDERER</c>（例如 <c>D3D12 (NVIDIA GeForce RTX 4090)</c> 或 <c>llvmpipe</c>）。</summary>
    public string RendererName => _context.Renderer;

    /// <summary>驅動回報之 <c>GL_VERSION</c>。</summary>
    public string GlVersion => _context.Version;

    /// <summary>為 true 表示 EGL 驅動是真實 GPU（非 llvmpipe/softpipe/swrast 等 CPU 光柵器）。</summary>
    public bool IsHardwareRenderer => !_context.IsSoftwareRenderer;

    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rasterizer.Resize(width, height);
            _context.MakeCurrent();
            try
            {
                _pipeline.Resize(_rasterizer.Width, _rasterizer.Height);
                _pipeline.BeginFrame();
                _pipeline.EndFrame();
            }
            finally
            {
                _context.ReleaseCurrent();
            }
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

            if (LinuxGlesOpRouting.RequiresFullSoftwareFrame(buffer))
            {
                SubmitFullSoftwareFrame(buffer);
                usedGpu = false;
            }
            else
            {
                int gpuRasterOps = ExecuteOnGpu(buffer);
                usedGpu = gpuRasterOps > 0 && !_context.IsSoftwareRenderer;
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
        _context.MakeCurrent();
        try
        {
            _pipeline.ReadPixels(_rgbaCache);
        }
        finally
        {
            _context.ReleaseCurrent();
        }
        _cacheValid = true;
    }

    /// <summary>於 GPU 上依序執行指令，回傳由 GLES 著色器實際光柵化之繪圖指令數（含 Clear，不含狀態指令與軟體疊加）。</summary>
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

        _context.MakeCurrent();
        try
        {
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
                            if (LinuxGlesOpRouting.Route(in op) == LinuxGlesOpRoute.Gpu)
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
        }
        finally
        {
            _context.ReleaseCurrent();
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
            case DrawOpKind.DrawImage:
                _pipeline.DrawImage(in xf, buffer.GetImage(op.ResourceIndex), op.Bounds, op.SecondaryBounds, op.FlagA, op.FlagB, alpha);
                break;
        }
    }

    /// <summary>以軟體光柵器將單一複雜指令繪成透明全畫面 RGBA，再由 GPU 以預乘 Alpha 合成（剪裁由 GPU Scissor 套用）。</summary>
    private void DrawSoftwareOverlay(in DrawOp op, CommandBuffer source, in Transform2D xf, float opacity)
    {
        _overlayBuffer.Reset();
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Transparent });
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = xf });
        _overlayBuffer.AddOp(new DrawOp { Kind = DrawOpKind.PushOpacity, Opacity = opacity });
        if (!LinuxGlesOpRouting.TryForward(in op, source, _overlayBuffer))
            throw new InvalidOperationException($"Draw op {op.Kind} cannot be forwarded to the software overlay rasterizer.");

        _rasterizer.Submit(_overlayBuffer);
        int needed = Width * Height * 4;
        if (_overlayRgba.Length != needed) _overlayRgba = new byte[needed];
        if (_rasterizer.TryCopyRgba(_overlayRgba)) _pipeline.DrawOverlay(_overlayRgba);
    }

    ~LinuxOpenGlGraphicsBackend() => Dispose(disposing: false);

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
                ReleaseNativeResources(disposing: true);
                _overlayBuffer.Dispose();
                _rasterizer.Dispose();
            }
        }
        else
        {
            ReleaseNativeResources(disposing: false);
        }

        _memoryPressure.Release();
    }

    private void ReleaseNativeResources(bool disposing)
    {
        try
        {
            _context.MakeCurrent();
            _pipeline.Dispose();
            _context.ReleaseCurrent();
        }
        catch (InvalidOperationException)
        {
            // Context 已不可用時直接略過 GL 資源釋放，仍須銷毀 EGL
        }
        catch when (!disposing)
        {
            // Finalizer 路徑禁止拋出例外
        }
        finally
        {
            _context.Dispose();
        }
    }
}
