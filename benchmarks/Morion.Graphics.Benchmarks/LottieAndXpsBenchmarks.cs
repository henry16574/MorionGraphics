using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Lottie;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// Lottie 向量動畫（2D 圖形、JS 表達式與 3D 相機深度投影）與 OpenXPS 文件匯出（與 PDF/SVG 及 SkiaSharp 對照）基準測試。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class LottieAndXpsBenchmarks : IDisposable
{
    private const int LottieSize = 256;

    private string _lottieVectorJson = string.Empty;
    private string _lottie3DExprJson = string.Empty;
    private LottieAnimation _lottieVectorAnim = null!;
    private LottieAnimation _lottie3DExprAnim = null!;
    private GraphicsSurface? _lottieSurface;

    private VectorPath _starPath = new();
    private SKPath? _skStarPath;
    private GradientStop[] _gradStops = [];
    private SKShader? _skGradShader;
    private DocumentMetadata _docMeta = null!;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _lottieVectorJson = BuildRichVectorLottieJson();
        _lottie3DExprJson = Build3DExpressionLottieJson();
        _lottieVectorAnim = LottieAnimation.Parse(_lottieVectorJson);
        _lottie3DExprAnim = LottieAnimation.Parse(_lottie3DExprJson);
        _lottieSurface = GraphicsSurface.CreateSoftware(LottieSize, LottieSize);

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
        _docMeta = new DocumentMetadata("Morion Graphics Benchmark Report", "Morion", "Vector Document Export", "Morion.Graphics.Documents");
    }

    // --- Lottie Vector & 3D + Expressions ---

    [BenchmarkCategory("Lottie_Vector2D_256x256")]
    [Benchmark]
    public int Lottie_Parse_VectorJson_Morion() =>
        LottieAnimation.Parse(_lottieVectorJson).Layers.Count;

    [BenchmarkCategory("Lottie_Vector2D_256x256")]
    [Benchmark]
    public int Lottie_RenderFrame_Vector2D_Morion()
    {
        FrameCanvas canvas = _lottieSurface!.BeginFrame();
        try
        {
            canvas.Clear(Color.Transparent);
            LottieRenderer.RenderFrame(ref canvas, _lottieVectorAnim, 15f, new RectF(0f, 0f, LottieSize, LottieSize));
        }
        finally
        {
            canvas.Dispose();
        }
        return LottieSize;
    }

    [BenchmarkCategory("Lottie_3D_Expressions_256x256")]
    [Benchmark]
    public int Lottie_RenderFrame_3DAndExpressions_Morion()
    {
        FrameCanvas canvas = _lottieSurface!.BeginFrame();
        try
        {
            canvas.Clear(Color.Transparent);
            LottieRenderer.RenderFrame(ref canvas, _lottie3DExprAnim, 20f, new RectF(0f, 0f, LottieSize, LottieSize));
        }
        finally
        {
            canvas.Dispose();
        }
        return LottieSize;
    }

    [BenchmarkCategory("Lottie_3D_Expressions_256x256")]
    [Benchmark]
    public int Lottie_RenderSequence_10Frames_Morion()
    {
        int count = 0;
        for (int f = 0; f < 10; f++)
        {
            FrameCanvas canvas = _lottieSurface!.BeginFrame();
            try
            {
                canvas.Clear(Color.Transparent);
                LottieRenderer.RenderFrame(ref canvas, _lottie3DExprAnim, f * 3f, new RectF(0f, 0f, LottieSize, LottieSize));
            }
            finally
            {
                canvas.Dispose();
            }
            count++;
        }
        return count;
    }

    // --- Single-Page Vector Document Export (XPS vs PDF vs SVG vs SkiaSharp) ---

    [BenchmarkCategory("Document_Export_SinglePage")]
    [Benchmark(Baseline = true)]
    public long PdfExport_SinglePage_SkiaSharp()
    {
        using var ms = new MemoryStream(8192);
        using (SKDocument doc = SKDocument.CreatePdf(ms))
        {
            SKCanvas c = doc.BeginPage(595f, 842f);
            DrawSinglePageSkia(c);
            doc.EndPage();
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_SinglePage")]
    [Benchmark]
    public long SvgExport_SinglePage_SkiaSharp()
    {
        using var ms = new MemoryStream(8192);
        using (SKCanvas c = SKSvgCanvas.Create(SKRect.Create(0f, 0f, 595f, 842f), ms))
        {
            DrawSinglePageSkia(c);
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_SinglePage")]
    [Benchmark]
    public long PdfExport_SinglePage_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new PdfDocumentWriter(ms, _docMeta, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
                DrawSinglePageMorion(c);
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_SinglePage")]
    [Benchmark]
    public long SvgExport_SinglePage_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new SvgDocumentWriter(ms))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
                DrawSinglePageMorion(c);
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_SinglePage")]
    [Benchmark]
    public long XpsExport_SinglePage_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new XpsDocumentWriter(ms, _docMeta, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
                DrawSinglePageMorion(c);
            doc.Close();
        }
        return ms.Length;
    }

    // --- 5-Page Multi-Page Document Export (XPS vs PDF vs SkiaSharp) ---

    [BenchmarkCategory("Document_Export_5Pages")]
    [Benchmark(Baseline = true)]
    public long PdfExport_5Pages_SkiaSharp()
    {
        using var ms = new MemoryStream(16384);
        using (SKDocument doc = SKDocument.CreatePdf(ms))
        {
            for (int page = 0; page < 5; page++)
            {
                SKCanvas c = doc.BeginPage(595f, 842f);
                DrawSinglePageSkia(c, page);
                doc.EndPage();
            }
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_5Pages")]
    [Benchmark]
    public long PdfExport_5Pages_Morion()
    {
        using var ms = new MemoryStream(16384);
        using (var doc = new PdfDocumentWriter(ms, _docMeta, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            for (int page = 0; page < 5; page++)
            {
                using FrameCanvas c = doc.BeginPage(595f, 842f);
                DrawSinglePageMorion(c, page);
            }
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("Document_Export_5Pages")]
    [Benchmark]
    public long XpsExport_5Pages_Morion()
    {
        using var ms = new MemoryStream(16384);
        using (var doc = new XpsDocumentWriter(ms, _docMeta, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            for (int page = 0; page < 5; page++)
            {
                using FrameCanvas c = doc.BeginPage(595f, 842f);
                DrawSinglePageMorion(c, page);
            }
            doc.Close();
        }
        return ms.Length;
    }

    private void DrawSinglePageSkia(SKCanvas c, int pageOffset = 0)
    {
        using var gradPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skGradShader };
        c.DrawRoundRect(SKRect.Create(40f, 40f, 515f, 80f), 10f, 10f, gradPaint);
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < 16; i++)
        {
            float y = 390f + (i * 22f);
            fill.Color = new SKColor((byte)(40 + ((i + pageOffset) * 8)), 130, 220, 220);
            c.DrawRoundRect(SKRect.Create(48f, y, 499f, 14f), 4f, 4f, fill);
        }
        fill.Color = new SKColor(255, 200, 64, 255);
        c.DrawPath(_skStarPath!, fill);
    }

    private void DrawSinglePageMorion(FrameCanvas c, int pageOffset = 0)
    {
        c.FillLinearGradient(new RectF(40f, 40f, 515f, 80f), 0f, 10f, _gradStops);
        for (int i = 0; i < 16; i++)
        {
            float y = 390f + (i * 22f);
            c.FillRoundRect(new RectF(48f, y, 499f, 14f), 4f, new Color((byte)(40 + ((i + pageOffset) * 8)), 130, 220, 220));
        }
        var starPaint = new Paint { Color = Color.Rgb(255, 200, 64), Antialias = true };
        c.DrawPath(_starPath, starPaint);
    }

    internal static string BuildRichVectorLottieJson() => """
    {
      "v": "5.7.0", "fr": 30, "ip": 0, "op": 60, "w": 256, "h": 256,
      "layers": [
        {
          "ind": 1, "ty": 4, "nm": "OrbitalRing", "ip": 0, "op": 60,
          "ks": {
            "a": { "a": 0, "k": [0, 0] },
            "p": { "a": 0, "k": [128, 128] },
            "s": { "a": 1, "k": [ { "t": 0, "s": [85, 85], "e": [110, 110] }, { "t": 30, "s": [110, 110], "e": [85, 85] }, { "t": 60, "s": [85, 85] } ] },
            "r": { "a": 1, "k": [ { "t": 0, "s": [0], "e": [360] }, { "t": 60, "s": [360] } ] },
            "o": { "a": 0, "k": 100 }
          },
          "shapes": [
            {
              "ty": "gr",
              "it": [
                { "ty": "el", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [160, 160] } },
                { "ty": "st", "c": { "a": 0, "k": [0.22, 0.74, 0.97, 1] }, "o": { "a": 0, "k": 90 }, "w": { "a": 0, "k": 8 } },
                { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
              ]
            },
            {
              "ty": "gr",
              "it": [
                { "ty": "rc", "p": { "a": 0, "k": [64, 0] }, "s": { "a": 0, "k": [36, 36] }, "r": { "a": 0, "k": 8 } },
                { "ty": "fl", "c": { "a": 0, "k": [0.98, 0.78, 0.24, 1] }, "o": { "a": 0, "k": 100 } },
                { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
              ]
            }
          ]
        },
        {
          "ind": 2, "ty": 4, "nm": "CenterBadge", "ip": 0, "op": 60,
          "ks": {
            "a": { "a": 0, "k": [0, 0] },
            "p": { "a": 1, "k": [ { "t": 0, "s": [108, 128], "e": [148, 128] }, { "t": 30, "s": [148, 128], "e": [108, 128] }, { "t": 60, "s": [108, 128] } ] },
            "s": { "a": 0, "k": [100, 100] },
            "r": { "a": 0, "k": 0 },
            "o": { "a": 0, "k": 92 }
          },
          "shapes": [
            {
              "ty": "gr",
              "it": [
                { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [96, 68] }, "r": { "a": 0, "k": 16 } },
                { "ty": "fl", "c": { "a": 0, "k": [0.38, 0.36, 0.96, 1] }, "o": { "a": 0, "k": 100 } },
                { "ty": "st", "c": { "a": 0, "k": [1, 1, 1, 1] }, "o": { "a": 0, "k": 85 }, "w": { "a": 0, "k": 3 } },
                { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
              ]
            }
          ]
        }
      ]
    }
    """;

    internal static string Build3DExpressionLottieJson() => """
    {
      "v": "5.7.0", "fr": 30, "ip": 0, "op": 60, "w": 256, "h": 256,
      "layers": [
        {
          "ind": 1, "ty": 4, "ddd": 1, "nm": "FarCard", "ip": 0, "op": 60,
          "ks": {
            "a": { "a": 0, "k": [0, 0, 0] },
            "p": { "a": 0, "k": [128, 128, 110], "x": "$bm_rt = [value[0] + Math.sin(time * 3) * 18, value[1], value[2]];" },
            "s": { "a": 0, "k": [100, 100, 100] },
            "ry": { "a": 0, "k": 0, "x": "$bm_rt = linear(time, 0, 2, -28, 28);" }
          },
          "shapes": [{
            "ty": "gr",
            "it": [
              { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [130, 100] }, "r": { "a": 0, "k": 14 } },
              { "ty": "fl", "c": { "a": 0, "k": [0.92, 0.24, 0.34, 1] }, "o": { "a": 0, "k": 95 } },
              { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
            ]
          }]
        },
        {
          "ind": 2, "ty": 4, "ddd": 1, "nm": "MidCard", "ip": 0, "op": 60,
          "ks": {
            "a": { "a": 0, "k": [0, 0, 0] },
            "p": {
              "a": 1,
              "k": [ { "t": 0, "s": [100, 128, 10], "e": [156, 128, 10] }, { "t": 15, "s": [156, 128, 10] } ],
              "x": "$bm_rt = loopOut('pingpong');"
            },
            "s": { "a": 0, "k": [100, 100, 100] },
            "ry": { "a": 0, "k": 18 }
          },
          "shapes": [{
            "ty": "gr",
            "it": [
              { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [104, 86] }, "r": { "a": 0, "k": 12 } },
              { "ty": "fl", "c": { "a": 0, "k": [0.16, 0.78, 0.56, 1] }, "o": { "a": 0, "k": 95 } },
              { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
            ]
          }]
        },
        {
          "ind": 3, "ty": 4, "ddd": 1, "nm": "NearOrb", "ip": 0, "op": 60,
          "ks": {
            "a": { "a": 0, "k": [0, 0, 0] },
            "p": { "a": 0, "k": [128, 128, -75], "x": "$bm_rt = wiggle(3, 14);" },
            "s": { "a": 0, "k": [100, 100, 100] },
            "ry": { "a": 0, "k": -22 }
          },
          "shapes": [{
            "ty": "gr",
            "it": [
              { "ty": "el", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [76, 76] } },
              { "ty": "fl", "c": { "a": 0, "k": [0.22, 0.48, 0.98, 1] }, "o": { "a": 0, "k": 100 } },
              { "ty": "st", "c": { "a": 0, "k": [1, 1, 1, 1] }, "o": { "a": 0, "k": 90 }, "w": { "a": 0, "k": 3 } },
              { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
            ]
          }]
        },
        {
          "ind": 4, "ty": 13, "nm": "MainCamera", "ip": 0, "op": 60, "pe": 420,
          "ks": {
            "a": { "a": 0, "k": [128, 128, 0] },
            "p": { "a": 0, "k": [128, 128, -420] }
          }
        }
      ]
    }
    """;

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _lottieSurface?.Dispose();
        _skGradShader?.Dispose();
        _skStarPath?.Dispose();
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
