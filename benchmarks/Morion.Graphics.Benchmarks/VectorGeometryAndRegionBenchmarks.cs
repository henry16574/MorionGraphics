using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class VectorGeometryAndRegionBenchmarks : IDisposable
{
    private const int Width = 800;
    private const int Height = 600;

    private VectorPath _moShapeA = new();
    private VectorPath _moShapeB = new();
    private SKPath? _skShapeA;
    private SKPath? _skShapeB;

    private VectorPath _moMeasureCurve = new();
    private SKPath? _skMeasureCurve;

    private VectorPath[] _moStrokeCurves = [];
    private SKPath[] _skStrokeCurves = [];
    private Stroke _moStrokeSpec;
    private SKPaint? _skStrokeSpec;

    private VectorPath[] _moPolygons = [];
    private SKPath[] _skPolygons = [];
    private Paint? _moCornerPaint;
    private Paint? _moDiscretePaint;
    private SKPathEffect? _skCornerEffect;
    private SKPathEffect? _skDiscreteEffect;
    private SKPaint? _skCornerPaint;
    private SKPaint? _skDiscretePaint;

    private RectI[] _moRegionRects = [];
    private SKRectI[] _skRegionRects = [];
    private PointI[] _regionQueryPts = [];

    private GraphicsSurface? _morionSw;
    private SKSurface? _skSurface;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _morionSw = GraphicsSurface.CreateSoftware(Width, Height);
        _skSurface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));

        // 1. Overlapping circles for PathOps Union / Difference
        _moShapeA = new VectorPath();
        _moShapeA.AddCircle(200f, 200f, 90f);
        _moShapeB = new VectorPath();
        _moShapeB.AddCircle(265f, 200f, 90f);

        using (var sb = new SKPathBuilder())
        {
            sb.AddCircle(200f, 200f, 90f);
            _skShapeA = sb.Detach();
        }
        using (var sb = new SKPathBuilder())
        {
            sb.AddCircle(265f, 200f, 90f);
            _skShapeB = sb.Detach();
        }

        // 2. Multi-cubic curved path for PathMeasure
        _moMeasureCurve = new VectorPath();
        _moMeasureCurve.MoveTo(40f, 300f);
        using (var sb = new SKPathBuilder())
        {
            sb.MoveTo(40f, 300f);
            for (int i = 0; i < 6; i++)
            {
                float x0 = 40f + (i * 120f);
                float yPeak = (i & 1) == 0 ? 140f : 460f;
                _moMeasureCurve.CubicTo(x0 + 40f, yPeak, x0 + 80f, yPeak, x0 + 120f, 300f);
                sb.CubicTo(x0 + 40f, yPeak, x0 + 80f, yPeak, x0 + 120f, 300f);
            }
            _skMeasureCurve = sb.Detach();
        }

        // 3. 12 Cubic Curves for PathStroker outline expansion
        _moStrokeCurves = new VectorPath[12];
        _skStrokeCurves = new SKPath[12];
        for (int i = 0; i < 12; i++)
        {
            float y = 40f + (i * 42f);
            var mp = new VectorPath();
            mp.MoveTo(30f, y);
            mp.CubicTo(220f, y - 36f, 520f, y + 36f, 760f, y);
            _moStrokeCurves[i] = mp;

            using var sb = new SKPathBuilder();
            sb.MoveTo(30f, y);
            sb.CubicTo(220f, y - 36f, 520f, y + 36f, 760f, y);
            _skStrokeCurves[i] = sb.Detach();
        }
        _moStrokeSpec = new Stroke(Color.White, Width: 6f, Cap: StrokeCap.Round, Join: StrokeJoin.Round);
        _skStrokeSpec = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        };

        // 4. 12 Zig-Zag Polygons for Corner & Discrete PathEffects
        _moPolygons = new VectorPath[12];
        _skPolygons = new SKPath[12];
        for (int i = 0; i < 12; i++)
        {
            float cx = 110f + ((i % 4) * 190f);
            float cy = 110f + ((i / 4) * 185f);
            var mp = new VectorPath();
            using var sb = new SKPathBuilder();
            for (int p = 0; p < 8; p++)
            {
                float a = p * MathF.PI * 2f / 8f;
                float r = (p & 1) == 0 ? 72f : 34f;
                float px = cx + (MathF.Cos(a) * r);
                float py = cy + (MathF.Sin(a) * r);
                if (p == 0) { mp.MoveTo(px, py); sb.MoveTo(px, py); }
                else { mp.LineTo(px, py); sb.LineTo(px, py); }
            }
            mp.Close();
            sb.Close();
            _moPolygons[i] = mp;
            _skPolygons[i] = sb.Detach();
        }
        _moCornerPaint = new Paint
        {
            Color = Color.Rgb(80, 210, 255),
            IsStroke = false,
            Antialias = true,
            PathEffect = PathEffect.CreateCorner(12f)
        };
        _moDiscretePaint = new Paint
        {
            Color = Color.Rgb(255, 180, 90),
            IsStroke = true,
            StrokeWidth = 2.5f,
            Antialias = true,
            PathEffect = PathEffect.CreateDiscrete(10f, 3f, seed: 42)
        };
        _skCornerEffect = SKPathEffect.CreateCorner(12f);
        _skDiscreteEffect = SKPathEffect.CreateDiscrete(10f, 3f, seedAssist: 42);
        _skCornerPaint = new SKPaint
        {
            Color = new SKColor(80, 210, 255),
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            PathEffect = _skCornerEffect
        };
        _skDiscretePaint = new SKPaint
        {
            Color = new SKColor(255, 180, 90),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.5f,
            IsAntialias = true,
            PathEffect = _skDiscreteEffect
        };

        // 5. 32 Integer Rectangles for Region Boolean Ops + 64 Point Queries
        _moRegionRects = new RectI[32];
        _skRegionRects = new SKRectI[32];
        for (int i = 0; i < 32; i++)
        {
            int x = 20 + ((i * 47) % 520);
            int y = 20 + ((i * 31) % 380);
            int w = 90 + ((i % 5) * 24);
            int h = 70 + ((i % 4) * 20);
            _moRegionRects[i] = new RectI(x, y, w, h);
            _skRegionRects[i] = SKRectI.Create(x, y, w, h);
        }
        _regionQueryPts = new PointI[64];
        for (int i = 0; i < 64; i++)
        {
            _regionQueryPts[i] = new PointI(15 + ((i * 29) % 720), 15 + ((i * 23) % 520));
        }
    }

    [BenchmarkCategory("PathOps_Union")]
    [Benchmark(Baseline = true)]
    public int PathOps_Union_SkiaSharp()
    {
        using SKPath? res = _skShapeA!.Op(_skShapeB!, SKPathOp.Union);
        return res?.PointCount ?? 0;
    }

    [BenchmarkCategory("PathOps_Union")]
    [Benchmark]
    public int PathOps_Union_Morion()
    {
        VectorPath res = PathOps.Op(_moShapeA, _moShapeB, PathOp.Union);
        return res.PointCount;
    }

    [BenchmarkCategory("PathOps_Difference")]
    [Benchmark(Baseline = true)]
    public int PathOps_Difference_SkiaSharp()
    {
        using SKPath? res = _skShapeA!.Op(_skShapeB!, SKPathOp.Difference);
        return res?.PointCount ?? 0;
    }

    [BenchmarkCategory("PathOps_Difference")]
    [Benchmark]
    public int PathOps_Difference_Morion()
    {
        VectorPath res = PathOps.Op(_moShapeA, _moShapeB, PathOp.Difference);
        return res.PointCount;
    }

    [BenchmarkCategory("PathMeasure_PosTan_Segments")]
    [Benchmark(Baseline = true)]
    public int PathMeasure_SkiaSharp()
    {
        using var pm = new SKPathMeasure(_skMeasureCurve!, false);
        float len = pm.Length;
        float acc = 0f;
        for (int i = 0; i < 32; i++)
        {
            if (pm.GetPositionAndTangent(len * (i / 31f), out SKPoint pos, out SKPoint tan))
            {
                acc += pos.X + tan.Y;
            }
        }
        using var dst = new SKPathBuilder();
        for (int s = 0; s < 8; s++)
        {
            float d0 = len * (s / 8f);
            float d1 = len * ((s + 0.6f) / 8f);
            pm.GetSegment(d0, d1, dst, true);
        }
        using SKPath segs = dst.Detach();
        return segs.PointCount + (acc > 0f ? 1 : 0);
    }

    [BenchmarkCategory("PathMeasure_PosTan_Segments")]
    [Benchmark]
    public int PathMeasure_Morion()
    {
        var pm = new PathMeasure(_moMeasureCurve, forceClosed: false);
        float len = pm.Length;
        float acc = 0f;
        for (int i = 0; i < 32; i++)
        {
            if (pm.GetPositionAndTangent(len * (i / 31f), out PointF pos, out PointF tan))
            {
                acc += pos.X + tan.Y;
            }
        }
        var dst = new VectorPath();
        for (int s = 0; s < 8; s++)
        {
            float d0 = len * (s / 8f);
            float d1 = len * ((s + 0.6f) / 8f);
            pm.GetSegment(d0, d1, dst, startWithMoveTo: true);
        }
        return dst.PointCount + (acc > 0f ? 1 : 0);
    }

    [BenchmarkCategory("PathStroker_12Curves")]
    [Benchmark(Baseline = true)]
    public int PathStroker_SkiaSharp()
    {
        int totalPts = 0;
        SKPaint stroke = _skStrokeSpec!;
        for (int i = 0; i < _skStrokeCurves.Length; i++)
        {
            using SKPath fill = stroke.GetFillPath(_skStrokeCurves[i]);
            totalPts += fill.PointCount;
        }
        return totalPts;
    }

    [BenchmarkCategory("PathStroker_12Curves")]
    [Benchmark]
    public int PathStroker_Morion()
    {
        int totalPts = 0;
        for (int i = 0; i < _moStrokeCurves.Length; i++)
        {
            VectorPath fill = PathStroker.StrokeToFillPath(_moStrokeCurves[i], in _moStrokeSpec);
            totalPts += fill.PointCount;
        }
        return totalPts;
    }

    [BenchmarkCategory("PathEffect_CornerAndDiscrete")]
    [Benchmark(Baseline = true)]
    public void PathEffect_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(10, 14, 24));
        for (int i = 0; i < _skPolygons.Length; i++)
        {
            canvas.DrawPath(_skPolygons[i], (i & 1) == 0 ? _skCornerPaint! : _skDiscretePaint!);
        }
    }

    [BenchmarkCategory("PathEffect_CornerAndDiscrete")]
    [Benchmark]
    public void PathEffect_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        for (int i = 0; i < _moPolygons.Length; i++)
        {
            canvas.DrawPath(_moPolygons[i], (i & 1) == 0 ? _moCornerPaint! : _moDiscretePaint!);
        }
    }

    [BenchmarkCategory("Region_BooleanOps_32Rects")]
    [Benchmark(Baseline = true)]
    public int RegionOps_SkiaSharp()
    {
        using var reg = new SKRegion(_skRegionRects[0]);
        for (int i = 1; i < 16; i++) reg.Op(_skRegionRects[i], SKRegionOperation.Union);
        for (int i = 16; i < 24; i++) reg.Op(_skRegionRects[i], SKRegionOperation.Difference);
        for (int i = 24; i < 32; i++) reg.Op(_skRegionRects[i], SKRegionOperation.XOR);
        reg.Op(SKRectI.Create(40, 40, 620, 460), SKRegionOperation.Intersect);
        int hits = 0;
        for (int i = 0; i < _regionQueryPts.Length; i++)
        {
            if (reg.Contains(_regionQueryPts[i].X, _regionQueryPts[i].Y)) hits++;
        }
        return hits;
    }

    [BenchmarkCategory("Region_BooleanOps_32Rects")]
    [Benchmark]
    public int RegionOps_Morion()
    {
        using var reg = new Region(_moRegionRects[0]);
        for (int i = 1; i < 16; i++) reg.Op(_moRegionRects[i], RegionOp.Union);
        for (int i = 16; i < 24; i++) reg.Op(_moRegionRects[i], RegionOp.Difference);
        for (int i = 24; i < 32; i++) reg.Op(_moRegionRects[i], RegionOp.Xor);
        reg.Op(new RectI(40, 40, 620, 460), RegionOp.Intersect);
        int hits = 0;
        for (int i = 0; i < _regionQueryPts.Length; i++)
        {
            if (reg.Contains(_regionQueryPts[i].X, _regionQueryPts[i].Y)) hits++;
        }
        return hits;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SKPath p in _skStrokeCurves) p.Dispose();
        foreach (SKPath p in _skPolygons) p.Dispose();
        _skDiscretePaint?.Dispose();
        _skCornerPaint?.Dispose();
        _skDiscreteEffect?.Dispose();
        _skCornerEffect?.Dispose();
        _skStrokeSpec?.Dispose();
        _skMeasureCurve?.Dispose();
        _skShapeB?.Dispose();
        _skShapeA?.Dispose();
        _skSurface?.Dispose();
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
