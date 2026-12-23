using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class VectorAndPathBenchmarks : IDisposable
{
    private const int Width = 800;
    private const int Height = 600;

    private PathPair[] _paths = [];
    private Paint[] _morionPaints = [];

    private VectorPath _morionCircleA = new();
    private VectorPath _morionCircleB = new();
    private SKPath? _skCircleA;
    private SKPath? _skCircleB;

    private GraphicsSurface? _morionSw;
    private GraphicsSurface? _morionHw;
    private byte[] _readbackBuffer = [];
    private SKSurface? _skSurface;
    private SkiaGpuContext? _skGpu;
    private SKSurface? _skGpuSurface;
    private PinnedSkiaReadbackBuffer? _skGpuReadback;
    private SKPaint? _skPaint;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;

        _paths = BenchmarkDataFactory.CreateComplexPaths(24, Width, Height);
        _morionPaints = new Paint[_paths.Length];
        for (int i = 0; i < _paths.Length; i++)
        {
            _morionPaints[i] = new Paint
            {
                Color = _paths[i].Fill,
                IsStroke = false,
                Antialias = true
            };
        }

        _morionCircleA = new VectorPath();
        _morionCircleA.AddCircle(200f, 200f, 90f);
        _morionCircleB = new VectorPath();
        _morionCircleB.AddCircle(265f, 200f, 90f);

        using (var sbA = new SKPathBuilder())
        {
            sbA.AddCircle(200f, 200f, 90f);
            _skCircleA = sbA.Detach();
        }
        using (var sbB = new SKPathBuilder())
        {
            sbB.AddCircle(265f, 200f, 90f);
            _skCircleB = sbB.Detach();
        }

        _morionSw = GraphicsSurface.CreateSoftware(Width, Height);
        _morionHw = GraphicsSurface.CreateHardware(Width, Height);
        _readbackBuffer = new byte[Width * Height * 4];
        using (FrameCanvas warm = _morionHw.BeginFrame())
        {
            warm.Clear(Color.Black);
        }
        if (!_morionHw.LastStats.UsedGpu)
        {
            throw new InvalidOperationException("Morion Hardware surface did not execute on GPU.");
        }

        var info = new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        _skSurface = SKSurface.Create(info);
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skGpuSurface = _skGpu.CreateSurface(Width, Height);
            _skGpuReadback = new PinnedSkiaReadbackBuffer(Width, Height);
        }
        _skPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
    }

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark(Baseline = true)]
    public void VectorPath_SkiaSharp_Cpu() => RenderSkiaVectorPaths(_skSurface!.Canvas);

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark]
    public void VectorPath_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaVectorPaths(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark]
    public bool VectorPath_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaVectorPaths(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaVectorPaths(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skPaint!;
        for (int i = 0; i < _paths.Length; i++)
        {
            paint.Color = _paths[i].SkFill;
            canvas.DrawPath(_paths[i].SkPath, paint);
        }
    }

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark]
    public void VectorPath_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _paths.Length; i++)
        {
            canvas.DrawPath(_paths[i].MorionPath, _morionPaints[i]);
        }
    }

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark]
    public void VectorPath_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _paths.Length; i++)
        {
            canvas.DrawPath(_paths[i].MorionPath, _morionPaints[i]);
        }
    }

    [BenchmarkCategory("VectorPath_24Paths")]
    [Benchmark]
    public bool VectorPath_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            canvas.Clear(Color.Rgb(10, 14, 24));
            for (int i = 0; i < _paths.Length; i++)
            {
                canvas.DrawPath(_paths[i].MorionPath, _morionPaints[i]);
            }
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    [BenchmarkCategory("PathOps_Xor")]
    [Benchmark(Baseline = true)]
    public int PathOps_Xor_SkiaSharp_Cpu()
    {
        using SKPath? result = _skCircleA!.Op(_skCircleB!, SKPathOp.Xor);
        return result?.PointCount ?? 0;
    }

    [BenchmarkCategory("PathOps_Xor")]
    [Benchmark]
    public int PathOps_Xor_Morion_Software()
    {
        VectorPath result = PathOps.Op(_morionCircleA, _morionCircleB, PathOp.Xor);
        return result.PointCount;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (PathPair p in _paths)
        {
            p.SkPath.Dispose();
        }
        _skCircleA?.Dispose();
        _skCircleB?.Dispose();
        _skPaint?.Dispose();
        _skGpuReadback?.Dispose();
        _skGpuSurface?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skSurface?.Dispose();
        _morionSw?.Dispose();
        _morionHw?.Dispose();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            GlobalCleanup();
        }
    }
}
