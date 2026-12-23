using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class TypographyBenchmarks : IDisposable
{
    private const int CanvasW = 800;
    private const int CanvasH = 600;
    private const string Pangram = "The quick brown fox jumps over 123 lazy dogs & renders Vector Glyphs!";
    private const string Paragraph =
        "Morion Graphics is a pure managed .NET 10 2D vector, typography, imaging, and document rendering engine " +
        "designed for NativeAOT deployment. It supports TrueType and OpenType glyph rasterization, kerning, word wrap, " +
        "complex script shaping, SkSL shaders, RFC 6386 VP8 deblocking, and Direct2D/WIC hardware acceleration. " +
        "This paragraph exercises multi-line text breaking, line metrics, and anti-aliased glyph compositing at 18px.";

    private string[] _measureStrings = [];
    private string[] _blobLines = [];
    private byte[] _ttfBytes = [];

    private TextStyle _moStyle;
    private TextStyle _moWrapStyle;
    private TextBlob[] _moBlobs = [];
    private Paint? _moBlobPaint;
    private GraphicsSurface? _morionSw;
    private GraphicsSurface? _morionWrapSw;
    private ParsedFont? _moParsedFont;

    private SKTypeface? _skTypeface;
    private SKData? _skTtfData;
    private SKFont? _skFont;
    private SKPaint? _skTextPaint;
    private SKTextBlob[] _skBlobs = [];
    private SKSurface? _skSurface;
    private SKSurface? _skWrapSurface;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _measureStrings = BenchmarkDataFactory.CreateTextLines(100);
        _blobLines = BenchmarkDataFactory.CreateTextLines(30);

        _moStyle = new TextStyle("Segoe UI", 18f, Color.White, Weight: 400);
        _moWrapStyle = new TextStyle("Segoe UI", 18f, Color.White, Weight: 400, WordWrap: true, LineHeight: 1.35f);
        _moBlobPaint = new Paint { Color = Color.White, Antialias = true };
        _morionSw = GraphicsSurface.CreateSoftware(CanvasW, CanvasH);
        _morionWrapSw = GraphicsSurface.CreateSoftware(500, 420);

        _skTypeface = SKTypeface.FromFamilyName("Segoe UI");
        _skFont = new SKFont(_skTypeface, 18f);
        _skTextPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        _skSurface = SKSurface.Create(new SKImageInfo(CanvasW, CanvasH, SKColorType.Rgba8888, SKAlphaType.Premul));
        _skWrapSurface = SKSurface.Create(new SKImageInfo(500, 420, SKColorType.Rgba8888, SKAlphaType.Premul));

        // Pre-build 30 TextBlobs on both engines
        _moBlobs = new TextBlob[_blobLines.Length];
        _skBlobs = new SKTextBlob[_blobLines.Length];
        for (int i = 0; i < _blobLines.Length; i++)
        {
            _moBlobs[i] = new TextBlobBuilder().AddString(_blobLines[i], in _moStyle).Build();
            _skBlobs[i] = SKTextBlob.Create(_blobLines[i], _skFont)
                ?? throw new InvalidOperationException($"SKTextBlob.Create returned null for line {i}.");
        }

        // Load real TrueType font bytes from Windows Fonts (fallback to any .ttf in Fonts)
        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] candidates = ["segoeui.ttf", "arial.ttf", "calibri.ttf", "tahoma.ttf"];
        string? fontPath = null;
        foreach (string c in candidates)
        {
            string p = Path.Combine(fontsDir, c);
            if (File.Exists(p))
            {
                fontPath = p;
                break;
            }
        }
        fontPath ??= Directory.EnumerateFiles(fontsDir, "*.ttf").FirstOrDefault()
            ?? throw new FileNotFoundException("No system .ttf font found for TypographyBenchmarks.");
        _ttfBytes = File.ReadAllBytes(fontPath);
        _skTtfData = SKData.CreateCopy(_ttfBytes);
        _moParsedFont = TrueTypeFontParser.Parse(_ttfBytes);
    }

    [BenchmarkCategory("MeasureText_100Strings")]
    [Benchmark(Baseline = true)]
    public float MeasureText_SkiaSharp()
    {
        SKFont font = _skFont!;
        float sum = 0f;
        for (int i = 0; i < _measureStrings.Length; i++)
        {
            sum += font.MeasureText(_measureStrings[i]);
        }
        return sum;
    }

    [BenchmarkCategory("MeasureText_100Strings")]
    [Benchmark]
    public float MeasureText_Morion()
    {
        float sum = 0f;
        for (int i = 0; i < _measureStrings.Length; i++)
        {
            sum += TextLayoutEngine.MeasureText(_measureStrings[i], in _moStyle).Width;
        }
        return sum;
    }

    [BenchmarkCategory("TextBlob_Draw_30Lines")]
    [Benchmark(Baseline = true)]
    public void TextBlobDraw_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skSurface!.Canvas;
        canvas.Clear(new SKColor(12, 16, 26));
        SKPaint paint = _skTextPaint!;
        for (int i = 0; i < _skBlobs.Length; i++)
        {
            canvas.DrawText(_skBlobs[i], 20f, 24f + (i * 19f), paint);
        }
    }

    [BenchmarkCategory("TextBlob_Draw_30Lines")]
    [Benchmark]
    public void TextBlobDraw_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(12, 16, 26));
        Paint paint = _moBlobPaint!;
        for (int i = 0; i < _moBlobs.Length; i++)
        {
            canvas.DrawTextBlob(_moBlobs[i], new PointF(20f, 24f + (i * 19f)), paint);
        }
    }

    [BenchmarkCategory("GlyphOutline_ExtractPaths")]
    [Benchmark(Baseline = true)]
    public int GlyphOutline_SkiaSharp()
    {
        using SKPath path = _skFont!.GetTextPath(Pangram, new SKPoint(0f, 0f));
        return path.PointCount;
    }

    [BenchmarkCategory("GlyphOutline_ExtractPaths")]
    [Benchmark]
    public int GlyphOutline_Morion()
    {
        VectorPath path = TrueTypeGlyphOutlineDecoder.DecodeTextToVectorPath(_moParsedFont!, Pangram, 18f);
        return path.PointCount;
    }

    [BenchmarkCategory("WordWrap_Paragraph_Draw")]
    [Benchmark(Baseline = true)]
    public int WordWrapParagraph_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skWrapSurface!.Canvas;
        canvas.Clear(new SKColor(12, 16, 26));
        SKFont font = _skFont!;
        SKPaint paint = _skTextPaint!;
        const float maxW = 420f;
        const float lineH = 24.3f;

        int pos = 0;
        int lines = 0;
        float y = 36f;
        ReadOnlySpan<char> span = Paragraph.AsSpan();
        while (pos < span.Length && y < 400f)
        {
            while (pos < span.Length && span[pos] == ' ') pos++;
            if (pos >= span.Length) break;

            ReadOnlySpan<char> rem = span[pos..];
            int count = font.BreakText(rem, maxW, out _);
            if (count <= 0) count = 1;
            if (pos + count < span.Length && rem[count] != ' ')
            {
                int lastSpace = rem[..count].LastIndexOf(' ');
                if (lastSpace > 0) count = lastSpace;
            }
            using SKTextBlob? blob = SKTextBlob.Create(rem[..count], font);
            if (blob is not null) canvas.DrawText(blob, 24f, y, paint);
            pos += count;
            y += lineH;
            lines++;
        }
        return lines;
    }

    [BenchmarkCategory("WordWrap_Paragraph_Draw")]
    [Benchmark]
    public void WordWrapParagraph_Morion_Software()
    {
        using FrameCanvas canvas = _morionWrapSw!.BeginFrame();
        canvas.Clear(Color.Rgb(12, 16, 26));
        canvas.DrawText(Paragraph, new RectF(24f, 20f, 420f, 380f), in _moWrapStyle);
    }

    [BenchmarkCategory("FontParse_TrueType_Bytes")]
    [Benchmark(Baseline = true)]
    public int FontParse_SkiaSharp()
    {
        using SKTypeface tf = SKTypeface.FromData(_skTtfData!);
        return tf.GlyphCount;
    }

    [BenchmarkCategory("FontParse_TrueType_Bytes")]
    [Benchmark]
    public int FontParse_Morion()
    {
        ParsedFont font = TrueTypeFontParser.Parse(_ttfBytes);
        return font.NumGlyphs;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SKTextBlob b in _skBlobs) b.Dispose();
        _skWrapSurface?.Dispose();
        _skSurface?.Dispose();
        _skTextPaint?.Dispose();
        _skFont?.Dispose();
        _skTtfData?.Dispose();
        _skTypeface?.Dispose();
        _morionWrapSw?.Dispose();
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
