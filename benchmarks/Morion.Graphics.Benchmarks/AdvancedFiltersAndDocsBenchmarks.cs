using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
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
public class AdvancedFiltersAndDocsBenchmarks : IDisposable
{
    private const int ImgSize = 512;
    private const int CanvasW = 800;
    private const int CanvasH = 600;

    private RgbaImage? _morionSrc512;
    private RgbaImage? _morionShadowSrc512;
    private byte[] _filterDst512 = [];
    private ImageFilter? _morionDropShadow;
    private ImageFilter? _morionConv3x3;
    private ImageFilter? _morionColorMatrix;
    private float[] _sepia20 = [];

    private D2D1HardwareGraphicsBackend? _d2dBackend;

    private SKBitmap? _skSrc512;
    private SKBitmap? _skShadowSrc512;
    private SKImage? _skImg512;
    private SKImage? _skShadowImg512;
    private SKSurface? _skFilterSurface;
    private SkiaGpuContext? _skGpu;
    private SKImage? _skGpuImg512;
    private SKSurface? _skGpuFilterSurface;
    private PinnedSkiaReadbackBuffer? _skGpuFilterReadback;
    private SKImageFilter? _skDropShadowFilter;
    private SKImageFilter? _skConvFilter;
    private SKColorFilter? _skColorFilter;
    private SKPaint? _skDropShadowPaint;
    private SKPaint? _skConvPaint;
    private SKPaint? _skColorMatrixPaint;

    private string[] _svgPaths = [];
    private RecordedPicture? _morionPicture;
    private GraphicsSurface? _morionPlaybackSurface;
    private SKPicture? _skPicture;
    private SKSurface? _skPlaybackSurface;

    private VectorPath _pdfStarPath = new();
    private SKPath? _skPdfStarPath;
    private GradientStop[] _pdfGradStops = [];
    private SKShader? _skPdfGradShader;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;

        _morionSrc512 = BenchmarkDataFactory.CreateRichTestImage(ImgSize, ImgSize);
        _filterDst512 = new byte[ImgSize * ImgSize * 4];
        byte[] shadowSrcBytes = new byte[ImgSize * ImgSize * 4];
        for (int y = 0; y < ImgSize; y++)
        {
            for (int x = 0; x < ImgSize; x++)
            {
                bool inside = x >= 64 && x < ImgSize - 64 && y >= 64 && y < ImgSize - 64;
                if (!inside) continue;
                float dx = x - (ImgSize * 0.5f);
                float dy = y - (ImgSize * 0.5f);
                if (MathF.Abs(dx) > 156f && MathF.Abs(dy) > 156f)
                {
                    float cx = MathF.Abs(dx) - 156f;
                    float cy = MathF.Abs(dy) - 156f;
                    if ((cx * cx) + (cy * cy) > 36f * 36f) continue;
                }
                int o = ((y * ImgSize) + x) * 4;
                shadowSrcBytes[o] = _morionSrc512.RgbaPixels[o];
                shadowSrcBytes[o + 1] = _morionSrc512.RgbaPixels[o + 1];
                shadowSrcBytes[o + 2] = _morionSrc512.RgbaPixels[o + 2];
                shadowSrcBytes[o + 3] = 255;
            }
        }
        _morionShadowSrc512 = new RgbaImage(ImgSize, ImgSize, shadowSrcBytes, hasNonOpaqueAlpha: true);
        _morionDropShadow = ImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, Color.Rgba(0, 0, 0, 180));

        float[] sharpen3x3 = [0f, -1f, 0f, -1f, 5f, -1f, 0f, -1f, 0f];
        _morionConv3x3 = ImageFilter.CreateMatrixConvolution(3, 3, sharpen3x3, 1f, 0f, new PointI(1, 1), TileMode.Clamp, convolveAlpha: true);

        _sepia20 =
        [
            0.393f, 0.769f, 0.189f, 0f, 0f,
            0.349f, 0.686f, 0.168f, 0f, 0f,
            0.272f, 0.534f, 0.131f, 0f, 0f,
            0f,     0f,     0f,     1f, 0f
        ];
        _morionColorMatrix = ImageFilter.CreateColorFilter(ColorFilter.CreateColorMatrix(_sepia20));

        if (OperatingSystem.IsWindows())
        {
            _d2dBackend = new D2D1HardwareGraphicsBackend(ImgSize, ImgSize);
            if (!_d2dBackend.TryApplyGpuColorMatrixInto(_morionSrc512, _sepia20, _filterDst512))
            {
                throw new InvalidOperationException("D2D1 GPU ColorMatrix failed in GlobalSetup.");
            }
        }

        _skSrc512 = BenchmarkDataFactory.CreateSkBitmapFromRgba(_morionSrc512);
        _skImg512 = SKImage.FromBitmap(_skSrc512);
        _skShadowSrc512 = new SKBitmap(new SKImageInfo(ImgSize, ImgSize, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(shadowSrcBytes, 0, _skShadowSrc512.GetPixels(), shadowSrcBytes.Length);
        _skShadowImg512 = SKImage.FromBitmap(_skShadowSrc512);
        _skFilterSurface = SKSurface.Create(new SKImageInfo(ImgSize, ImgSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skGpuImg512 = _skGpu.UploadTextureImage(_skImg512);
            _skGpuFilterSurface = _skGpu.CreateSurface(ImgSize, ImgSize);
            _skGpuFilterReadback = new PinnedSkiaReadbackBuffer(ImgSize, ImgSize);
        }
        _skDropShadowFilter = SKImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, new SKColor(0, 0, 0, 180));
        _skConvFilter = SKImageFilter.CreateMatrixConvolution(new SKSizeI(3, 3), sharpen3x3, 1f, 0f, new SKPointI(1, 1), SKShaderTileMode.Clamp, true);
        _skColorFilter = SKColorFilter.CreateColorMatrix(_sepia20);
        _skDropShadowPaint = new SKPaint { ImageFilter = _skDropShadowFilter };
        _skConvPaint = new SKPaint { ImageFilter = _skConvFilter };
        _skColorMatrixPaint = new SKPaint { ColorFilter = _skColorFilter };

        // SVG paths covering M/L/H/V/C/S/Q/T/A/Z
        _svgPaths = new string[20];
        for (int i = 0; i < _svgPaths.Length; i++)
        {
            int o = i * 3;
            _svgPaths[i] =
                $"M {10 + o} {12 + o} L {80 + o} 18 H {120 + o} V {55 + o} " +
                $"C {135 + o} 90 95 {115 + o} 70 95 S 35 {110 + o} 25 82 " +
                $"Q 15 {60 + o} 30 42 T 55 30 A 18 12 0 1 0 90 36 Z";
        }

        // RecordedPicture / SKPicture scene (120 draw commands)
        RectItem[] rects = BenchmarkDataFactory.CreateRectItems(120, CanvasW, CanvasH);
        using (var recorder = new PictureRecorder())
        {
            using (FrameCanvas rc = recorder.BeginRecording(CanvasW, CanvasH))
            {
                rc.Clear(Color.Rgb(10, 14, 24));
                for (int i = 0; i < rects.Length; i++)
                {
                    rc.FillRect(rects[i].Rect, rects[i].Color);
                }
            }
            _morionPicture = recorder.EndRecording();
        }
        _morionPlaybackSurface = GraphicsSurface.CreateSoftware(CanvasW, CanvasH);

        using (var skRec = new SKPictureRecorder())
        {
            SKCanvas skc = skRec.BeginRecording(SKRect.Create(0f, 0f, CanvasW, CanvasH));
            skc.Clear(new SKColor(10, 14, 24));
            using var p = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int i = 0; i < rects.Length; i++)
            {
                p.Color = rects[i].SkColor;
                skc.DrawRect(rects[i].SkRect, p);
            }
            _skPicture = skRec.EndRecording();
        }
        _skPlaybackSurface = SKSurface.Create(new SKImageInfo(CanvasW, CanvasH, SKColorType.Rgba8888, SKAlphaType.Premul));

        // PDF export test data
        _pdfStarPath = SvgPathParser.ParsePath("M 297 140 L 330 220 L 415 225 L 348 278 L 372 360 L 297 312 L 222 360 L 246 278 L 179 225 L 264 220 Z");
        _skPdfStarPath = SKPath.ParseSvgPathData("M 297 140 L 330 220 L 415 225 L 348 278 L 372 360 L 297 312 L 222 360 L 246 278 L 179 225 L 264 220 Z");
        _pdfGradStops = [new(0f, Color.Rgb(24, 42, 92)), new(1f, Color.Rgb(12, 18, 42))];
        _skPdfGradShader = SKShader.CreateLinearGradient(
            new SKPoint(40f, 40f),
            new SKPoint(555f, 120f),
            [new SKColor(24, 42, 92), new SKColor(12, 18, 42)],
            [0f, 1f],
            SKShaderTileMode.Clamp);
    }

    [BenchmarkCategory("DropShadow_512x512")]
    [Benchmark(Baseline = true)]
    public void DropShadow_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skShadowImg512!, 0f, 0f, SKSamplingOptions.Default, _skDropShadowPaint!);
    }

    [BenchmarkCategory("DropShadow_512x512")]
    [Benchmark]
    public int DropShadow_Morion_Software() =>
        _morionDropShadow!.TryProcessInto(_morionShadowSrc512!, _filterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("Convolution3x3_512x512")]
    [Benchmark(Baseline = true)]
    public void Convolution3x3_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImg512!, 0f, 0f, SKSamplingOptions.Default, _skConvPaint!);
    }

    [BenchmarkCategory("Convolution3x3_512x512")]
    [Benchmark]
    public int Convolution3x3_Morion_Software() =>
        _morionConv3x3!.TryProcessInto(_morionSrc512!, _filterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("ColorMatrix_512x512")]
    [Benchmark(Baseline = true)]
    public void ColorMatrix_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImg512!, 0f, 0f, SKSamplingOptions.Default, _skColorMatrixPaint!);
    }

    [BenchmarkCategory("ColorMatrix_512x512")]
    [Benchmark]
    public void ColorMatrix_SkiaSharp_Gpu_Submit()
    {
        SKCanvas canvas = _skGpuFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skGpuImg512!, 0f, 0f, SKSamplingOptions.Default, _skColorMatrixPaint!);
        _skGpuFilterSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("ColorMatrix_512x512")]
    [Benchmark]
    public int ColorMatrix_SkiaSharp_Gpu_WithReadback()
    {
        using SKImage uploaded = SKImage.FromPixels(_skSrc512!.PeekPixels());
        SKCanvas canvas = _skGpuFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(uploaded, 0f, 0f, SKSamplingOptions.Default, _skColorMatrixPaint!);
        return _skGpuFilterReadback!.ReadFrom(_skGpuFilterSurface) ? ImgSize : 0;
    }

    [BenchmarkCategory("ColorMatrix_512x512")]
    [Benchmark]
    public int ColorMatrix_Morion_Software() =>
        _morionColorMatrix!.TryProcessInto(_morionSrc512!, _filterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("ColorMatrix_512x512")]
    [Benchmark]
    public int ColorMatrix_Morion_HwD2D1() =>
        OperatingSystem.IsWindows() && _d2dBackend!.TryApplyGpuColorMatrixInto(_morionSrc512!, _sepia20, _filterDst512) ? ImgSize : 0;

    [BenchmarkCategory("SvgPathParse_20Paths")]
    [Benchmark(Baseline = true)]
    public int SvgPathParse_SkiaSharp()
    {
        int totalPts = 0;
        for (int i = 0; i < _svgPaths.Length; i++)
        {
            using SKPath p = SKPath.ParseSvgPathData(_svgPaths[i]);
            totalPts += p.PointCount;
        }
        return totalPts;
    }

    [BenchmarkCategory("SvgPathParse_20Paths")]
    [Benchmark]
    public int SvgPathParse_Morion()
    {
        int totalPts = 0;
        for (int i = 0; i < _svgPaths.Length; i++)
        {
            VectorPath p = SvgPathParser.ParsePath(_svgPaths[i]);
            totalPts += p.PointCount;
        }
        return totalPts;
    }

    [BenchmarkCategory("RecordedPicture_Playback")]
    [Benchmark(Baseline = true)]
    public void PicturePlayback_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skPlaybackSurface!.Canvas;
        canvas.DrawPicture(_skPicture!);
    }

    [BenchmarkCategory("RecordedPicture_Playback")]
    [Benchmark]
    public int PicturePlayback_Morion_Software()
    {
        using FrameCanvas canvas = _morionPlaybackSurface!.BeginFrame();
        return canvas.DrawPicture(_morionPicture!);
    }

    [BenchmarkCategory("PdfExport_VectorPage")]
    [Benchmark(Baseline = true)]
    public long PdfExport_SkiaSharp()
    {
        using var ms = new MemoryStream(8192);
        using (SKDocument doc = SKDocument.CreatePdf(ms))
        {
            SKCanvas c = doc.BeginPage(595f, 842f);
            using var gradPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = _skPdfGradShader };
            c.DrawRoundRect(SKRect.Create(40f, 40f, 515f, 80f), 10f, 10f, gradPaint);
            using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int i = 0; i < 20; i++)
            {
                float y = 390f + (i * 20f);
                fill.Color = new SKColor((byte)(40 + (i * 8)), 130, 220, 220);
                c.DrawRoundRect(SKRect.Create(48f, y, 499f, 14f), 4f, 4f, fill);
            }
            fill.Color = new SKColor(255, 200, 64, 255);
            c.DrawPath(_skPdfStarPath!, fill);
            doc.EndPage();
            doc.Close();
        }
        return ms.Length;
    }

    [BenchmarkCategory("PdfExport_VectorPage")]
    [Benchmark]
    public long PdfExport_Morion()
    {
        using var ms = new MemoryStream(8192);
        using (var doc = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = doc.BeginPage(595f, 842f))
            {
                c.FillLinearGradient(new RectF(40f, 40f, 515f, 80f), 0f, 10f, _pdfGradStops);
                for (int i = 0; i < 20; i++)
                {
                    float y = 390f + (i * 20f);
                    c.FillRoundRect(new RectF(48f, y, 499f, 14f), 4f, new Color((byte)(40 + (i * 8)), 130, 220, 220));
                }
                var starPaint = new Paint { Color = Color.Rgb(255, 200, 64), Antialias = true };
                c.DrawPath(_pdfStarPath, starPaint);
            }
            doc.Close();
        }
        return ms.Length;
    }

    internal bool VerifySkiaGpuMatchesCpu(out double mae) =>
        _skGpuFilterReadback!.VerifyMatchesCpuSurface(_skFilterSurface!, out mae);

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _skPdfGradShader?.Dispose();
        _skPdfStarPath?.Dispose();
        _skPlaybackSurface?.Dispose();
        _skPicture?.Dispose();
        _morionPlaybackSurface?.Dispose();
        _skColorMatrixPaint?.Dispose();
        _skConvPaint?.Dispose();
        _skDropShadowPaint?.Dispose();
        _skColorFilter?.Dispose();
        _skConvFilter?.Dispose();
        _skDropShadowFilter?.Dispose();
        _skGpuFilterReadback?.Dispose();
        _skGpuFilterSurface?.Dispose();
        _skGpuImg512?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skFilterSurface?.Dispose();
        _skShadowImg512?.Dispose();
        _skShadowSrc512?.Dispose();
        _skImg512?.Dispose();
        _skSrc512?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _d2dBackend?.Dispose();
        }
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
