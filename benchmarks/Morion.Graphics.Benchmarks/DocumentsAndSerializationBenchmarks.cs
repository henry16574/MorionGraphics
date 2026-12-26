using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DocumentsAndSerializationBenchmarks : IDisposable
{
    private const int CanvasW = 800;
    private const int CanvasH = 600;

    private RectItem[] _rects = [];
    private RecordedPicture? _moPicture;
    private SKPicture? _skPicture;

    private VectorPath _starPath = new();
    private SKPath? _skStarPath;
    private GradientStop[] _gradStops = [];
    private SKShader? _skGradShader;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _rects = BenchmarkDataFactory.CreateRectItems(120, CanvasW, CanvasH);

        // Pre-record pictures for serialization round-trip benchmark
        using (var rec = new PictureRecorder())
        {
            using (FrameCanvas c = rec.BeginRecording(CanvasW, CanvasH))
            {
                c.Clear(Color.Rgb(10, 14, 24));
                for (int i = 0; i < _rects.Length; i++)
                {
                    c.FillRect(_rects[i].Rect, _rects[i].Color);
                }
            }
            _moPicture = rec.EndRecording();
        }

        using (var skRec = new SKPictureRecorder())
        {
            SKCanvas c = skRec.BeginRecording(SKRect.Create(0f, 0f, CanvasW, CanvasH));
            c.Clear(new SKColor(10, 14, 24));
            using var p = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int i = 0; i < _rects.Length; i++)
            {
                p.Color = _rects[i].SkColor;
                c.DrawRect(_rects[i].SkRect, p);
            }
            _skPicture = skRec.EndRecording();
        }

        const string starSvg = "M 297 140 L 330 220 L 415 225 L 348 278 L 372 360 L 297 312 L 222 360 L 246 278 L 179 225 L 264 220 Z";
        _starPath = SvgPathParser.ParsePath(starSvg);
        _skStarPath = SKPath.ParseSvgPathData(starSvg);
        _gradStops = [new(0f, Color.Rgb(24, 42, 92)), new(1f, Color.Rgb(12, 18, 42))];
        _skGradShader = SKShader.CreateLinearGradient(
            new SKPoint(40f, 40f),
            new SKPoint(555f, 120f),
            [new SKColor(24, 42, 92), new SKColor(12, 18, 42)],
            [0f, 1f],
            SKShaderTileMode.Clamp);
    }

    [BenchmarkCategory("Picture_Record_120Ops")]
    [Benchmark(Baseline = true)]
    public int PictureRecord_SkiaSharp()
    {
        using var rec = new SKPictureRecorder();
        SKCanvas c = rec.BeginRecording(SKRect.Create(0f, 0f, CanvasW, CanvasH));
        c.Clear(new SKColor(10, 14, 24));
        using var p = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < _rects.Length; i++)
        {
            p.Color = _rects[i].SkColor;
            c.DrawRect(_rects[i].SkRect, p);
        }
        using SKPicture pic = rec.EndRecording();
        return pic.GetApproximateOperationCount(false);
    }

    [BenchmarkCategory("Picture_Record_120Ops")]
    [Benchmark]
    public int PictureRecord_Morion()
    {
        using var rec = new PictureRecorder();
        using (FrameCanvas c = rec.BeginRecording(CanvasW, CanvasH))
        {
            c.Clear(Color.Rgb(10, 14, 24));
            for (int i = 0; i < _rects.Length; i++)
            {
                c.FillRect(_rects[i].Rect, _rects[i].Color);
            }
        }
        using RecordedPicture pic = rec.EndRecording();
        return pic.OpCount;
    }

    [BenchmarkCategory("Picture_Serialize_Roundtrip")]
    [Benchmark(Baseline = true)]
    public long PictureSerialize_SkiaSharp()
    {
        using SKData data = _skPicture!.Serialize();
        using SKPicture restored = SKPicture.Deserialize(data);
        return data.Size + restored.GetApproximateOperationCount(false);
    }

    [BenchmarkCategory("Picture_Serialize_Roundtrip")]
    [Benchmark]
    public long PictureSerialize_Morion_Pooled()
    {
        using var d = _moPicture!.SerializeToPooled();
        using var r = RecordedPicture.Deserialize(d.Span);
        return d.Length + r.OpCount;
    }

    [BenchmarkCategory("Picture_Serialize_Roundtrip")]
    [Benchmark]
    public long PictureSerialize_Morion()
    {
        using var ms = new MemoryStream(4096);
        _moPicture!.Serialize(ms);
        long size = ms.Length;
        ms.Position = 0;
        using RecordedPicture restored = RecordedPicture.Deserialize(ms);
        return size + restored.OpCount;
    }

    [BenchmarkCategory("SvgExport_VectorPage")]
    [Benchmark(Baseline = true)]
    public long SvgExport_SkiaSharp()
    {
        using var ms = new MemoryStream(8192);
        using (SKCanvas c = SKSvgCanvas.Create(SKRect.Create(0f, 0f, 595f, 842f), ms))
        {
            using var gradPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skGradShader };
            c.DrawRoundRect(SKRect.Create(40f, 40f, 515f, 80f), 10f, 10f, gradPaint);
            using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int i = 0; i < 20; i++)
            {
                float y = 390f + (i * 20f);
                fill.Color = new SKColor((byte)(40 + (i * 8)), 130, 220, 220);
                c.DrawRoundRect(SKRect.Create(48f, y, 499f, 14f), 4f, 4f, fill);
            }
            fill.Color = new SKColor(255, 200, 64, 255);
            c.DrawPath(_skStarPath!, fill);
        }
        return ms.Length;
    }

    [BenchmarkCategory("SvgExport_VectorPage")]
    [Benchmark]
    public long SvgExport_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new SvgDocumentWriter(ms))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
            {
                c.FillLinearGradient(new RectF(40f, 40f, 515f, 80f), 0f, 10f, _gradStops);
                for (int i = 0; i < 20; i++)
                {
                    float y = 390f + (i * 20f);
                    c.FillRoundRect(new RectF(48f, y, 499f, 14f), 4f, new Color((byte)(40 + (i * 8)), 130, 220, 220));
                }
                var starPaint = new Paint { Color = Color.Rgb(255, 200, 64), Antialias = true };
                c.DrawPath(_starPath, starPaint);
            }
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("SvgExport_SolidVectorPage")]
    [Benchmark(Baseline = true)]
    public long SvgExportSolid_SkiaSharp()
    {
        using var ms = new MemoryStream(8192);
        using (SKCanvas c = SKSvgCanvas.Create(SKRect.Create(0f, 0f, 595f, 842f), ms))
        {
            using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true, Color = new SKColor(24, 42, 92) };
            c.DrawRoundRect(SKRect.Create(40f, 40f, 515f, 80f), 10f, 10f, fill);
            for (int i = 0; i < 20; i++)
            {
                float y = 390f + (i * 20f);
                fill.Color = new SKColor((byte)(40 + (i * 8)), 130, 220, 220);
                c.DrawRoundRect(SKRect.Create(48f, y, 499f, 14f), 4f, 4f, fill);
            }
            fill.Color = new SKColor(255, 200, 64, 255);
            c.DrawPath(_skStarPath!, fill);
        }
        return ms.Length;
    }

    [BenchmarkCategory("SvgExport_SolidVectorPage")]
    [Benchmark]
    public long SvgExportSolid_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new SvgDocumentWriter(ms))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
            {
                c.FillRoundRect(new RectF(40f, 40f, 515f, 80f), 10f, Color.Rgb(24, 42, 92));
                for (int i = 0; i < 20; i++)
                {
                    float y = 390f + (i * 20f);
                    c.FillRoundRect(new RectF(48f, y, 499f, 14f), 4f, new Color((byte)(40 + (i * 8)), 130, 220, 220));
                }
                var starPaint = new Paint { Color = Color.Rgb(255, 200, 64), Antialias = true };
                c.DrawPath(_starPath, starPaint);
            }
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("PdfExport_MultiPage_5Pages")]
    [Benchmark(Baseline = true)]
    public long PdfMultiPage_SkiaSharp()
    {
        using var ms = new MemoryStream(16384);
        using (SKDocument doc = SKDocument.CreatePdf(ms))
        {
            using var gradPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skGradShader };
            using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int page = 0; page < 5; page++)
            {
                SKCanvas c = doc.BeginPage(595f, 842f);
                c.DrawRoundRect(SKRect.Create(40f, 40f, 515f, 80f), 10f, 10f, gradPaint);
                for (int i = 0; i < 12; i++)
                {
                    float y = 390f + (i * 22f);
                    fill.Color = new SKColor((byte)(40 + ((i + page) * 10)), 130, 220, 220);
                    c.DrawRoundRect(SKRect.Create(48f, y, 499f, 14f), 4f, 4f, fill);
                }
                fill.Color = new SKColor(255, 200, 64, 255);
                c.DrawPath(_skStarPath!, fill);
                doc.EndPage();
            }
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("PdfExport_MultiPage_5Pages")]
    [Benchmark]
    public long PdfMultiPage_Morion()
    {
        using var ms = new MemoryStream(16384);
        using (var doc = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false))
        {
            var starPaint = new Paint { Color = Color.Rgb(255, 200, 64), Antialias = true };
            for (int page = 0; page < 5; page++)
            {
                using FrameCanvas c = doc.BeginPage(595f, 842f);
                c.FillLinearGradient(new RectF(40f, 40f, 515f, 80f), 0f, 10f, _gradStops);
                for (int i = 0; i < 12; i++)
                {
                    float y = 390f + (i * 22f);
                    c.FillRoundRect(new RectF(48f, y, 499f, 14f), 4f, new Color((byte)(40 + ((i + page) * 10)), 130, 220, 220));
                }
                c.DrawPath(_starPath, starPaint);
            }
            doc.Close();
        }
        return ms.Length;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _skGradShader?.Dispose();
        _skStarPath?.Dispose();
        _moPicture?.Dispose(); _skPicture?.Dispose();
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
