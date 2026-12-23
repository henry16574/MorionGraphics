using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class AdvancedRenderingBenchmarks : IDisposable
{
    private const int Width = 800;
    private const int Height = 600;

    private readonly record struct RadialCircle(
        float Cx, float Cy, float Radius, RectF Bounds, SKPoint Center, GradientStop[] MorionStops, SKShader SkShader);

    private readonly record struct SpriteDraw(RectF Dst, SKRect SkDst);

    private RadialCircle[] _radials = [];
    private RgbaImage? _morionSprite;
    private SKBitmap? _skSpriteBmp;
    private SKImage? _skSpriteImg;
    private SKImage? _skGpuSpriteImg;
    private SpriteDraw[] _sprites = [];
    private SKSamplingOptions _skBilinear = new(SKFilterMode.Linear);

    private PointF[] _triPts = [];
    private Color[] _triColors = [];
    private SKPoint[] _skTriPts = [];
    private SKColor[] _skTriColors = [];
    private SKVertices? _skVertices;
    private SKPaint? _skVerticesPaint;
    private Paint? _morionVerticesPaint;
    private byte[] _readbackBuffer = [];

    private VectorPath[] _curvePaths = [];
    private SKPath[] _skCurvePaths = [];
    private Paint? _morionDashPaint;
    private SKPathEffect? _skDashEffect;
    private SKPaint? _skDashPaint;

    private RectF[] _layerCards = [];
    private RoundRect[] _morionCardRRects = [];
    private SKRoundRect[] _skCardRRects = [];
    private LayerPaint? _morionLayerPaint;
    private SKPaint? _skLayerAlphaPaint;

    private GraphicsSurface? _morionSw;
    private GraphicsSurface? _morionHw;
    private SKSurface? _skSurface;
    private SkiaGpuContext? _skGpu;
    private SKSurface? _skGpuSurface;
    private PinnedSkiaReadbackBuffer? _skGpuReadback;
    private SKPaint? _skPaint;
    private SKPaint? _skSpritePaint;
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

        // 1. 32 Radial Gradient Circles
        _radials = new RadialCircle[32];
        for (int i = 0; i < _radials.Length; i++)
        {
            float cx = 90f + ((i % 8) * 88f);
            float cy = 90f + ((i / 8) * 130f);
            float r = 48f + ((i % 4) * 10f);
            var c0 = new Color((byte)(120 + (i * 4)), 220, 255, 220);
            var c1 = new Color(30, (byte)(60 + (i * 5)), 180, 160);
            var c2 = new Color(10, 16, 42, 0);
            GradientStop[] stops = [new(0f, c0), new(0.55f, c1), new(1f, c2)];
            SKShader skShader = SKShader.CreateRadialGradient(
                new SKPoint(cx, cy), r,
                [new SKColor(c0.R, c0.G, c0.B, c0.A), new SKColor(c1.R, c1.G, c1.B, c1.A), new SKColor(c2.R, c2.G, c2.B, c2.A)],
                [0f, 0.55f, 1f], SKShaderTileMode.Clamp);
            _radials[i] = new RadialCircle(cx, cy, r, new RectF(cx - r, cy - r, r * 2f, r * 2f), new SKPoint(cx, cy), stops, skShader);
        }

        // 2. 100 Scaled Translucent Sprites
        _morionSprite = BenchmarkDataFactory.CreateRichTestImage(128, 128);
        _skSpriteBmp = BenchmarkDataFactory.CreateSkBitmapFromRgba(_morionSprite);
        _skSpriteImg = SKImage.FromBitmap(_skSpriteBmp);
        if (OperatingSystem.IsWindows() && _skGpu is not null)
        {
            _skGpuSpriteImg = _skGpu.UploadTextureImage(_skSpriteImg);
        }
        _skSpritePaint = new SKPaint { Color = new SKColor(255, 255, 255, 217), IsAntialias = true };
        _sprites = new SpriteDraw[100];
        for (int i = 0; i < _sprites.Length; i++)
        {
            float col = i % 10;
            float row = i / 10;
            float x = 18f + (col * 72f);
            float y = 14f + (row * 56f);
            float size = 64f + ((i % 5) * 10f);
            _sprites[i] = new SpriteDraw(new RectF(x, y, size, size), SKRect.Create(x, y, size, size));
        }

        // 3. 200 Vertex-Colored Triangles
        const int triCount = 200;
        _triPts = new PointF[triCount * 3];
        _triColors = new Color[triCount * 3];
        _skTriPts = new SKPoint[triCount * 3];
        _skTriColors = new SKColor[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            float x = 25f + ((t % 20) * 37f);
            float y = 25f + ((t / 20) * 55f);
            _triPts[t * 3] = new PointF(x, y);
            _triPts[(t * 3) + 1] = new PointF(x + 34f, y + 12f);
            _triPts[(t * 3) + 2] = new PointF(x + 14f, y + 46f);
            _skTriPts[t * 3] = new SKPoint(x, y);
            _skTriPts[(t * 3) + 1] = new SKPoint(x + 34f, y + 12f);
            _skTriPts[(t * 3) + 2] = new SKPoint(x + 14f, y + 46f);

            var c0 = Color.Rgb((byte)(80 + (t % 150)), 210, 255);
            var c1 = Color.Rgb(255, (byte)(90 + (t % 140)), 140);
            var c2 = Color.Rgb(120, 240, (byte)(100 + (t % 140)));
            _triColors[t * 3] = c0;
            _triColors[(t * 3) + 1] = c1;
            _triColors[(t * 3) + 2] = c2;
            _skTriColors[t * 3] = new SKColor(c0.R, c0.G, c0.B, 255);
            _skTriColors[(t * 3) + 1] = new SKColor(c1.R, c1.G, c1.B, 255);
            _skTriColors[(t * 3) + 2] = new SKColor(c2.R, c2.G, c2.B, 255);
        }
        _skVertices = SKVertices.CreateCopy(SKVertexMode.Triangles, _skTriPts, _skTriColors);
        _skVerticesPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
        _morionVerticesPaint = new Paint { Color = Color.White, Antialias = false };

        // 4. 24 Dashed Stroked Cubic Bezier Curves
        _curvePaths = new VectorPath[24];
        _skCurvePaths = new SKPath[24];
        for (int i = 0; i < _curvePaths.Length; i++)
        {
            float y = 24f + (i * 23f);
            var mp = new VectorPath();
            mp.MoveTo(30f, y);
            mp.CubicTo(230f, y - 40f, 540f, y + 40f, 770f, y);
            _curvePaths[i] = mp;

            using var pb = new SKPathBuilder();
            pb.MoveTo(30f, y);
            pb.CubicTo(230f, y - 40f, 540f, y + 40f, 770f, y);
            _skCurvePaths[i] = pb.Detach();
        }
        _morionDashPaint = new Paint
        {
            IsStroke = true,
            StrokeWidth = 3f,
            Color = Color.Rgb(110, 220, 255),
            Antialias = true,
            PathEffect = PathEffect.CreateDash([10f, 6f], 0f)
        };
        _skDashEffect = SKPathEffect.CreateDash([10f, 6f], 0f);
        _skDashPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3f,
            Color = new SKColor(110, 220, 255),
            IsAntialias = true,
            PathEffect = _skDashEffect
        };

        // 5. 12 SaveLayer + ClipRoundRect Cards
        _layerCards = new RectF[12];
        _morionCardRRects = new RoundRect[12];
        _skCardRRects = new SKRoundRect[12];
        for (int i = 0; i < 12; i++)
        {
            int col = i % 4;
            int row = i / 4;
            var r = new RectF(20f + (col * 192f), 20f + (row * 188f), 176f, 168f);
            _layerCards[i] = r;
            _morionCardRRects[i] = new RoundRect(r, 16f);
            _skCardRRects[i] = new SKRoundRect(SKRect.Create(r.X, r.Y, r.Width, r.Height), 16f);
        }
        _morionLayerPaint = new LayerPaint { Opacity = 0.75f };
        _skLayerAlphaPaint = new SKPaint { Color = new SKColor(255, 255, 255, 191) };
    }

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark(Baseline = true)]
    public void RadialGradient_SkiaSharp_Cpu() => RenderSkiaRadials(_skSurface!.Canvas);

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark]
    public void RadialGradient_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaRadials(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark]
    public bool RadialGradient_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaRadials(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaRadials(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skPaint!;
        for (int i = 0; i < _radials.Length; i++)
        {
            ref readonly RadialCircle item = ref _radials[i];
            paint.Shader = item.SkShader;
            canvas.DrawCircle(item.Center, item.Radius, paint);
        }
        paint.Shader = null;
    }

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark]
    public void RadialGradient_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        RenderMorionRadials(canvas);
    }

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark]
    public void RadialGradient_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        RenderMorionRadials(canvas);
    }

    [BenchmarkCategory("RadialGradient_32Circles")]
    [Benchmark]
    public bool RadialGradient_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            RenderMorionRadials(canvas);
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    private void RenderMorionRadials(FrameCanvas canvas)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        var centerNorm = new PointF(0.5f, 0.5f);
        for (int i = 0; i < _radials.Length; i++)
        {
            ref readonly RadialCircle item = ref _radials[i];
            canvas.FillRadialGradient(item.Bounds, centerNorm, 0.5f, item.Radius, item.MorionStops);
        }
    }

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark(Baseline = true)]
    public void SpriteBlit_SkiaSharp_Cpu() => RenderSkiaSprites(_skSurface!.Canvas, _skSpriteImg!);

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark]
    public void SpriteBlit_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaSprites(_skGpuSurface!.Canvas, _skGpuSpriteImg!);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark]
    public bool SpriteBlit_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaSprites(_skGpuSurface!.Canvas, _skGpuSpriteImg!);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaSprites(SKCanvas canvas, SKImage img)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skSpritePaint!;
        for (int i = 0; i < _sprites.Length; i++)
        {
            canvas.DrawImage(img, _sprites[i].SkDst, _skBilinear, paint);
        }
    }

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark]
    public void SpriteBlit_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        RenderMorionSprites(canvas);
    }

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark]
    public void SpriteBlit_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        RenderMorionSprites(canvas);
    }

    [BenchmarkCategory("SpriteBlit_100Images")]
    [Benchmark]
    public bool SpriteBlit_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            RenderMorionSprites(canvas);
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    private void RenderMorionSprites(FrameCanvas canvas)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        RgbaImage sprite = _morionSprite!;
        for (int i = 0; i < _sprites.Length; i++)
        {
            canvas.DrawImage(sprite, _sprites[i].Dst, opacity: 0.85f);
        }
    }

    [BenchmarkCategory("DrawVertices_200Triangles")]
    [Benchmark(Baseline = true)]
    public void DrawVertices_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(10, 14, 24));
        canvas.DrawVertices(_skVertices!, SKBlendMode.Dst, _skVerticesPaint!);
    }

    [BenchmarkCategory("DrawVertices_200Triangles")]
    [Benchmark]
    public void DrawVertices_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        canvas.DrawVertices(VertexMode.Triangles, _triPts, _triColors, default, default, _morionVerticesPaint!);
    }

    [BenchmarkCategory("DashStroke_24Curves")]
    [Benchmark(Baseline = true)]
    public void DashStroke_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skDashPaint!;
        for (int i = 0; i < _skCurvePaths.Length; i++)
        {
            canvas.DrawPath(_skCurvePaths[i], paint);
        }
    }

    [BenchmarkCategory("DashStroke_24Curves")]
    [Benchmark]
    public void DashStroke_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        Paint paint = _morionDashPaint!;
        for (int i = 0; i < _curvePaths.Length; i++)
        {
            canvas.DrawPath(_curvePaths[i], paint);
        }
    }

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark(Baseline = true)]
    public void SaveLayerClip_SkiaSharp_Cpu() => RenderSkiaSaveLayerClip(_skSurface!.Canvas);

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark]
    public void SaveLayerClip_SkiaSharp_Gpu_Submit()
    {
        RenderSkiaSaveLayerClip(_skGpuSurface!.Canvas);
        _skGpuSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark]
    public bool SaveLayerClip_SkiaSharp_Gpu_WithReadback()
    {
        RenderSkiaSaveLayerClip(_skGpuSurface!.Canvas);
        return _skGpuReadback!.ReadFrom(_skGpuSurface);
    }

    private void RenderSkiaSaveLayerClip(SKCanvas canvas)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint fill = _skPaint!;
        for (int i = 0; i < _layerCards.Length; i++)
        {
            RectF r = _layerCards[i];
            canvas.Save();
            canvas.ClipRoundRect(_skCardRRects[i], SKClipOperation.Intersect, true);
            canvas.SaveLayer(SKRect.Create(r.X, r.Y, r.Width, r.Height), _skLayerAlphaPaint!);
            fill.Color = new SKColor(36, 70, 140, 255);
            canvas.DrawRect(SKRect.Create(r.X - 8f, r.Y - 8f, r.Width + 16f, r.Height + 16f), fill);
            fill.Color = new SKColor(90, 200, 255, 220);
            canvas.DrawRect(SKRect.Create(r.X + 16f, r.Y + 20f, r.Width - 32f, 44f), fill);
            canvas.Restore();
            canvas.Restore();
        }
    }

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark]
    public void SaveLayerClip_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        RenderMorionSaveLayerClip(canvas);
    }

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark]
    public void SaveLayerClip_Morion_HwD2D1_Submit()
    {
        using FrameCanvas canvas = _morionHw!.BeginFrame();
        RenderMorionSaveLayerClip(canvas);
    }

    [BenchmarkCategory("SaveLayer_ClipRoundRect")]
    [Benchmark]
    public bool SaveLayerClip_Morion_HwD2D1_WithReadback()
    {
        using (FrameCanvas canvas = _morionHw!.BeginFrame())
        {
            RenderMorionSaveLayerClip(canvas);
        }
        return _morionHw.TryCopyRgba(_readbackBuffer);
    }

    private void RenderMorionSaveLayerClip(FrameCanvas canvas)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _layerCards.Length; i++)
        {
            RectF r = _layerCards[i];
            using FrameCanvas.ClipScope _ = canvas.ClipRoundRect(in _morionCardRRects[i]);
            using FrameCanvas.LayerScope __ = canvas.SaveLayer(r, _morionLayerPaint);
            canvas.FillRect(new RectF(r.X - 8f, r.Y - 8f, r.Width + 16f, r.Height + 16f), Color.Rgb(36, 70, 140));
            canvas.FillRect(new RectF(r.X + 16f, r.Y + 20f, r.Width - 32f, 44f), Color.Rgba(90, 200, 255, 220));
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (RadialCircle item in _radials) item.SkShader.Dispose();
        foreach (SKPath p in _skCurvePaths) p.Dispose();
        foreach (SKRoundRect rr in _skCardRRects) rr.Dispose();
        _skLayerAlphaPaint?.Dispose();
        _skDashPaint?.Dispose();
        _skDashEffect?.Dispose();
        _skSpritePaint?.Dispose();
        _skGpuSpriteImg?.Dispose();
        _skSpriteImg?.Dispose();
        _skSpriteBmp?.Dispose();
        _skVerticesPaint?.Dispose();
        _skVertices?.Dispose();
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
        if (disposing)
        {
            GlobalCleanup();
        }
    }
}
