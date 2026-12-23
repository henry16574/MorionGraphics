using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class CanvasShadersAndBlendBenchmarks : IDisposable
{
    private const int Width = 800;
    private const int Height = 600;

    private readonly record struct BlendRectItem(
        VectorPath MorionPath,
        Paint MorionPaint,
        SKRect SkRect,
        SKColor SkColor,
        SKBlendMode SkMode);

    private readonly record struct SweepCircleItem(
        VectorPath MorionPath,
        Paint MorionPaint,
        SKPoint Center,
        float Radius,
        SKShader SkShader);

    private readonly record struct RotatedCardItem(
        RectF Rect,
        SKRect SkRect,
        float Radius,
        float AngleDeg,
        float Scale,
        float Cx,
        float Cy,
        Color Fill,
        SKColor SkFill);

    private BlendRectItem[] _blendItems = [];
    private SweepCircleItem[] _sweepItems = [];
    private RotatedCardItem[] _rotatedCards = [];

    private RgbaImage? _tileImage;
    private VectorPath _fullCanvasPath = new();
    private Paint? _morionPatternPaint;
    private Paint? _morionScaledPatternPaint;
    private SKBitmap? _skTileBmp;
    private SKImage? _skTileImg;
    private SKShader? _skPatternShader;
    private SKShader? _skScaledPatternShader;
    private SKPaint? _skPatternPaint;
    private SKPaint? _skScaledPatternPaint;
    private byte[] _readbackBuffer = [];

    private GraphicsSurface? _morionSw;
    private GraphicsSurface? _morionHw;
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

        _morionSw = GraphicsSurface.CreateSoftware(Width, Height);
        _morionHw = GraphicsSurface.CreateHardware(Width, Height);
        _readbackBuffer = new byte[Width * Height * 4];
        using (FrameCanvas warm = _morionHw.BeginFrame())
        {
            warm.Clear(Color.Rgb(10, 14, 24));
        }
        if (!_morionHw.LastStats.UsedGpu)
        {
            throw new InvalidOperationException("Morion Hardware surface did not execute on GPU.");
        }

        _skSurface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skGpuSurface = _skGpu.CreateSurface(Width, Height);
            _skGpuReadback = new PinnedSkiaReadbackBuffer(Width, Height);
        }
        _skPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };

        // 1. 60 Overlapping Translucent Rectangles with Multiply / Screen / Overlay BlendModes
        RectItem[] baseRects = BenchmarkDataFactory.CreateRectItems(60, Width, Height);
        _blendItems = new BlendRectItem[baseRects.Length];
        for (int i = 0; i < baseRects.Length; i++)
        {
            (BlendMode moMode, SKBlendMode skMode) = (i % 3) switch
            {
                0 => (BlendMode.Multiply, SKBlendMode.Multiply),
                1 => (BlendMode.Screen, SKBlendMode.Screen),
                _ => (BlendMode.Overlay, SKBlendMode.Overlay)
            };
            var vp = new VectorPath();
            vp.AddRect(baseRects[i].Rect);
            var color = new Color(baseRects[i].Color.R, baseRects[i].Color.G, baseRects[i].Color.B, 190);
            var paint = new Paint
            {
                Color = color,
                BlendMode = moMode,
                Antialias = false
            };
            _blendItems[i] = new BlendRectItem(
                vp,
                paint,
                baseRects[i].SkRect,
                new SKColor(color.R, color.G, color.B, color.A),
                skMode);
        }

        // 2. 32 Sweep Gradient Circles
        _sweepItems = new SweepCircleItem[32];
        for (int i = 0; i < _sweepItems.Length; i++)
        {
            float cx = 90f + ((i % 8) * 88f);
            float cy = 90f + ((i / 8) * 130f);
            float r = 46f + ((i % 4) * 8f);
            var c0 = Color.Rgb((byte)(90 + (i * 5)), 210, 255);
            var c1 = Color.Rgb(255, (byte)(100 + (i * 4)), 140);
            var c2 = Color.Rgb(100, 240, (byte)(120 + (i * 4)));
            GradientStop[] stops = [new(0f, c0), new(0.5f, c1), new(1f, c2)];
            var vp = new VectorPath();
            vp.AddCircle(cx, cy, r);
            var paint = new Paint
            {
                Shader = Shader.CreateSweepGradient(new PointF(cx, cy), stops),
                Antialias = true
            };
            SKShader skShader = SKShader.CreateSweepGradient(
                new SKPoint(cx, cy),
                [new SKColor(c0.R, c0.G, c0.B), new SKColor(c1.R, c1.G, c1.B), new SKColor(c2.R, c2.G, c2.B)],
                [0f, 0.5f, 1f]);
            _sweepItems[i] = new SweepCircleItem(vp, paint, new SKPoint(cx, cy), r, skShader);
        }

        // 3. Tiled ImagePattern Shader across 800x600
        _tileImage = BenchmarkDataFactory.CreateRichTestImage(64, 64);
        _fullCanvasPath = new VectorPath();
        _fullCanvasPath.AddRect(new RectF(0f, 0f, Width, Height));
        _morionPatternPaint = new Paint
        {
            Shader = Shader.CreateImage(_tileImage, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear),
            Antialias = false
        };
        _skTileBmp = BenchmarkDataFactory.CreateSkBitmapFromRgba(_tileImage);
        _skTileImg = SKImage.FromBitmap(_skTileBmp);
        _skPatternShader = _skTileImg.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Linear));
        _skPatternPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skPatternShader, IsAntialias = false };

        Transform2D moScale = Transform2D.CreateScale(1.35f, 1.35f);
        Transform2D moRot = Transform2D.CreateRotationDegrees(18f);
        Transform2D moPatXf = Transform2D.Multiply(in moScale, in moRot);
        _morionScaledPatternPaint = new Paint
        {
            Shader = Shader.CreateImage(_tileImage, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, moPatXf),
            Antialias = false
        };
        SKMatrix skPatXf = SKMatrix.CreateScale(1.35f, 1.35f).PostConcat(SKMatrix.CreateRotationDegrees(18f));
        _skScaledPatternShader = _skTileImg.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Linear), skPatXf);
        _skScaledPatternPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skScaledPatternShader, IsAntialias = false };

        // 4. 64 Rotated & Scaled Rounded Rectangles with Nested Transform Stack
        _rotatedCards = new RotatedCardItem[64];
        for (int i = 0; i < _rotatedCards.Length; i++)
        {
            int col = i % 8;
            int row = i / 8;
            float x = 28f + (col * 94f);
            float y = 24f + (row * 70f);
            float w = 72f;
            float h = 48f;
            float angle = -25f + ((i * 11) % 50);
            float scale = 0.85f + ((i % 4) * 0.08f);
            var c = new Color((byte)(60 + ((i * 9) % 180)), (byte)(110 + ((i * 7) % 130)), 235, 220);
            _rotatedCards[i] = new RotatedCardItem(
                new RectF(x, y, w, h),
                SKRect.Create(x, y, w, h),
                10f,
                angle,
                scale,
                x + (w * 0.5f),
                y + (h * 0.5f),
                c,
                new SKColor(c.R, c.G, c.B, c.A));
        }
    }

    [BenchmarkCategory("BlendModes_60Rects")]
    [Benchmark(Baseline = true)]
    public void BlendModes_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(40, 60, 100, 255));
        SKPaint paint = _skPaint!;
        paint.IsAntialias = false;
        for (int i = 0; i < _blendItems.Length; i++)
        {
            ref readonly BlendRectItem item = ref _blendItems[i];
            paint.Color = item.SkColor;
            paint.BlendMode = item.SkMode;
            canvas.DrawRect(item.SkRect, paint);
        }
        paint.BlendMode = SKBlendMode.SrcOver;
        paint.IsAntialias = true;
    }

    [BenchmarkCategory("BlendModes_60Rects")]
    [Benchmark]
    public void BlendModes_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(40, 60, 100));
        for (int i = 0; i < _blendItems.Length; i++)
        {
            canvas.DrawPath(_blendItems[i].MorionPath, _blendItems[i].MorionPaint);
        }
    }

    [BenchmarkCategory("SweepGradient_32Circles")]
    [Benchmark(Baseline = true)]
    public void SweepGradient_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skPaint!;
        for (int i = 0; i < _sweepItems.Length; i++)
        {
            ref readonly SweepCircleItem item = ref _sweepItems[i];
            paint.Shader = item.SkShader;
            canvas.DrawCircle(item.Center, item.Radius, paint);
        }
        paint.Shader = null;
    }

    [BenchmarkCategory("SweepGradient_32Circles")]
    [Benchmark]
    public void SweepGradient_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _sweepItems.Length; i++)
        {
            canvas.DrawPath(_sweepItems[i].MorionPath, _sweepItems[i].MorionPaint);
        }
    }

    [BenchmarkCategory("ImagePattern_Tiled_800x600")]
    [Benchmark(Baseline = true)]
    public void ImagePattern_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.DrawRect(0f, 0f, Width, Height, _skPatternPaint!);
    }

    [BenchmarkCategory("ImagePattern_Tiled_800x600")]
    [Benchmark]
    public void ImagePattern_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.DrawPath(_fullCanvasPath, _morionPatternPaint!);
    }

    [BenchmarkCategory("ImagePattern_ScaledRotated_800x600")]
    [Benchmark(Baseline = true)]
    public void ImagePatternScaledRotated_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.DrawRect(0f, 0f, Width, Height, _skScaledPatternPaint!);
    }

    [BenchmarkCategory("ImagePattern_ScaledRotated_800x600")]
    [Benchmark]
    public void ImagePatternScaledRotated_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.DrawPath(_fullCanvasPath, _morionScaledPatternPaint!);
    }

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark(Baseline = true)]
    public void TransformStack_SkiaSharp_Cpu() => RenderSkiaTransformedCards(_skSurface!.Canvas);

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark]
    public void TransformStack_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaTransformedCards(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark]
    public bool TransformStack_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaTransformedCards(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaTransformedCards(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skPaint!;
        for (int i = 0; i < _rotatedCards.Length; i++)
        {
            ref readonly RotatedCardItem c = ref _rotatedCards[i];
            canvas.Save();
            canvas.RotateDegrees(c.AngleDeg, c.Cx, c.Cy);
            canvas.Scale(c.Scale, c.Scale, c.Cx, c.Cy);
            paint.Color = c.SkFill;
            canvas.DrawRoundRect(c.SkRect, c.Radius, c.Radius, paint);
            canvas.Restore();
        }
    }

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark]
    public void TransformStack_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        RenderMorionTransformedCards(canvas);
    }

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark]
    public void TransformStack_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        RenderMorionTransformedCards(canvas);
    }

    [BenchmarkCategory("TransformStack_64RotatedCards")]
    [Benchmark]
    public bool TransformStack_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            RenderMorionTransformedCards(canvas);
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    private void RenderMorionTransformedCards(FrameCanvas canvas)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _rotatedCards.Length; i++)
        {
            ref readonly RotatedCardItem c = ref _rotatedCards[i];
            using FrameCanvas.TransformScope _ = canvas.RotateDegrees(c.AngleDeg, c.Cx, c.Cy);
            using FrameCanvas.TransformScope __ = canvas.Scale(c.Scale, c.Scale, c.Cx, c.Cy);
            canvas.FillRoundRect(c.Rect, c.Radius, c.Fill);
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SweepCircleItem item in _sweepItems) item.SkShader.Dispose();
        _skScaledPatternPaint?.Dispose();
        _skScaledPatternShader?.Dispose();
        _skPatternPaint?.Dispose();
        _skPatternShader?.Dispose();
        _skTileImg?.Dispose();
        _skTileBmp?.Dispose();
        _skPaint?.Dispose();
        _skGpuReadback?.Dispose();
        _skGpuSurface?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skSurface?.Dispose();
        _morionHw?.Dispose();
        _morionSw?.Dispose();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing) GlobalCleanup();
    }
}
