using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Surface;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class Canvas2DBenchmarks : IDisposable
{
    private const int Width = 800;
    private const int Height = 600;

    private RectItem[] _rects = [];
    private UiCardItem[] _cards = [];
    private EllipseItem[] _ellipses = [];
    private GradientStop[] _morionStops = [];
    private byte[] _readbackBuffer = [];

    private GraphicsSurface? _morionSw;
    private GraphicsSurface? _morionHw;

    private SKSurface? _skSurface;
    private SkiaGpuContext? _skGpu;
    private SKSurface? _skGpuSurface;
    private PinnedSkiaReadbackBuffer? _skGpuReadback;
    private SKPaint? _skFillPaint;
    private SKPaint? _skStrokePaint;
    private SKPaint? _skGradientPaint;
    private SKShader? _skGradientShader;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;

        _rects = BenchmarkDataFactory.CreateRectItems(500, Width, Height);
        _cards = BenchmarkDataFactory.CreateUiCards(48, Width, Height);
        _ellipses = BenchmarkDataFactory.CreateEllipses(32, Width, Height);
        _morionStops =
        [
            new GradientStop(0f, Color.Rgb(14, 24, 54)),
            new GradientStop(1f, Color.Rgb(10, 14, 28))
        ];
        _readbackBuffer = new byte[Width * Height * 4];

        _morionSw = GraphicsSurface.CreateSoftware(Width, Height);
        _morionHw = GraphicsSurface.CreateHardware(Width, Height);
        using (FrameCanvas warm = _morionHw.BeginFrame())
        {
            warm.Clear(Color.Rgb(10, 14, 24));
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
        _skFillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        _skStrokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        _skGradientShader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f),
            new SKPoint(0f, Height),
            [new SKColor(14, 24, 54), new SKColor(10, 14, 28)],
            [0f, 1f],
            SKShaderTileMode.Clamp);
        _skGradientPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skGradientShader };
    }

    [BenchmarkCategory("FillRect_500")]
    [Benchmark(Baseline = true)]
    public void FillRect_SkiaSharp_Cpu() => RenderSkiaFillRect(_skSurface!.Canvas);

    [BenchmarkCategory("FillRect_500")]
    [Benchmark]
    public void FillRect_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaFillRect(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("FillRect_500")]
    [Benchmark]
    public bool FillRect_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaFillRect(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaFillRect(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skFillPaint!;
        for (int i = 0; i < _rects.Length; i++)
        {
            paint.Color = _rects[i].SkColor;
            canvas.DrawRect(_rects[i].SkRect, paint);
        }
    }

    [BenchmarkCategory("FillRect_500")]
    [Benchmark]
    public void FillRect_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _rects.Length; i++)
        {
            canvas.FillRect(_rects[i].Rect, _rects[i].Color);
        }
    }

    [BenchmarkCategory("FillRect_500")]
    [Benchmark]
    public void FillRect_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _rects.Length; i++)
        {
            canvas.FillRect(_rects[i].Rect, _rects[i].Color);
        }
    }

    [BenchmarkCategory("FillRect_500")]
    [Benchmark]
    public bool FillRect_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            canvas.Clear(Color.Rgb(10, 14, 24));
            for (int i = 0; i < _rects.Length; i++)
            {
                canvas.FillRect(_rects[i].Rect, _rects[i].Color);
            }
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark(Baseline = true)]
    public void UiDashboard_SkiaSharp_Cpu() => RenderSkiaUiDashboard(_skSurface!.Canvas);

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark]
    public void UiDashboard_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaUiDashboard(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark]
    public bool UiDashboard_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaUiDashboard(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaUiDashboard(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        canvas.DrawRect(new SKRect(0f, 0f, Width, Height), _skGradientPaint!);

        SKPaint fill = _skFillPaint!;
        SKPaint stroke = _skStrokePaint!;
        for (int i = 0; i < _cards.Length; i++)
        {
            ref readonly UiCardItem card = ref _cards[i];
            fill.Color = card.SkFill;
            canvas.DrawRoundRect(card.SkRect, card.Radius, card.Radius, fill);
            stroke.Color = card.SkBorder;
            stroke.StrokeWidth = card.BorderWidth;
            canvas.DrawRoundRect(card.SkRect, card.Radius, card.Radius, stroke);
        }

        for (int i = 0; i < _ellipses.Length; i++)
        {
            fill.Color = _ellipses[i].SkFill;
            canvas.DrawOval(_ellipses[i].SkBounds, fill);
        }
    }

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark]
    public void UiDashboard_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        RenderMorionUiDashboard(canvas);
    }

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark]
    public void UiDashboard_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        RenderMorionUiDashboard(canvas);
    }

    [BenchmarkCategory("UiDashboard_800x600")]
    [Benchmark]
    public bool UiDashboard_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            RenderMorionUiDashboard(canvas);
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    private void RenderMorionUiDashboard(FrameCanvas canvas)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        canvas.FillLinearGradient(new RectF(0f, 0f, Width, Height), 90f, 0f, _morionStops);

        for (int i = 0; i < _cards.Length; i++)
        {
            ref readonly UiCardItem card = ref _cards[i];
            canvas.FillRoundRect(card.Rect, card.Radius, card.Fill);
            canvas.StrokeRoundRect(card.Rect, card.Radius, new Stroke(card.Border, card.BorderWidth));
        }

        for (int i = 0; i < _ellipses.Length; i++)
        {
            canvas.FillEllipse(_ellipses[i].Bounds, _ellipses[i].Fill);
        }
    }

    internal bool VerifySkiaGpuMatchesCpu(out double mae) =>
        _skGpuReadback!.VerifyMatchesCpuSurface(_skSurface!, out mae);

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _morionSw?.Dispose();
        _morionHw?.Dispose();
        _skGradientPaint?.Dispose();
        _skGradientShader?.Dispose();
        _skStrokePaint?.Dispose();
        _skFillPaint?.Dispose();
        _skGpuReadback?.Dispose();
        _skGpuSurface?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skSurface?.Dispose();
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
