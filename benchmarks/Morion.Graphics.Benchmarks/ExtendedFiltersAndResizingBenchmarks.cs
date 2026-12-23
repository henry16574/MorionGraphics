using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ExtendedFiltersAndResizingBenchmarks : IDisposable
{
    private const int ImgSize = 512;
    private const int CanvasW = 800;
    private const int CanvasH = 600;

    private RgbaImage? _morionSrc512;
    private RgbaImage? _morionAlpha512;
    private byte[] _moCatmullDst = [];
    private byte[] _moFilterDst512 = [];
    private ImageFilter? _moDilate3;
    private ImageFilter? _moDistantLit;
    private ImageFilter? _moTableLut;
    private ImageFilter? _moComposed;

    private VectorPath[] _moMaskShapes = [];
    private Paint? _moMaskBlurPaint;
    private GraphicsSurface? _morionSw;

    private SKBitmap? _skSrc512;
    private SKBitmap? _skCatmullDst;
    private SKImage? _skImg512;
    private SKBitmap? _skAlpha512;
    private SKImage? _skAlphaImg512;
    private SKSurface? _skFilterSurface;
    private SKSurface? _skMaskSurface;

    private SKImageFilter? _skDilate3;
    private SKImageFilter? _skDistantLit;
    private SKColorFilter? _skTableLut;
    private SKImageFilter? _skBlur3;
    private SKColorFilter? _skSepiaCf;
    private SKImageFilter? _skSepiaIf;
    private SKImageFilter? _skComposed;

    private SKPaint? _skDilatePaint;
    private SKPaint? _skLitPaint;
    private SKPaint? _skTablePaint;
    private SKPaint? _skComposedPaint;

    private SKRoundRect[] _skMaskRRects = [];
    private SKMaskFilter? _skMaskBlur;
    private SKPaint? _skMaskBlurPaint;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _morionSrc512 = BenchmarkDataFactory.CreateRichTestImage(ImgSize, ImgSize);
        _moCatmullDst = new byte[768 * 768 * 4];
        _moFilterDst512 = new byte[ImgSize * ImgSize * 4];

        // Create an alpha-varying heightmap image so DistantLitDiffuse exercises non-trivial surface normals
        byte[] alphaBuf = new byte[ImgSize * ImgSize * 4];
        for (int y = 0; y < ImgSize; y++)
        {
            float dy = (y - (ImgSize * 0.5f)) / (ImgSize * 0.45f);
            for (int x = 0; x < ImgSize; x++)
            {
                float dx = (x - (ImgSize * 0.5f)) / (ImgSize * 0.45f);
                float r2 = (dx * dx) + (dy * dy);
                byte a = r2 < 1f ? (byte)Math.Clamp(MathF.Round((1f - r2) * 255f), 0f, 255f) : (byte)0;
                int o = ((y * ImgSize) + x) * 4;
                alphaBuf[o] = 200;
                alphaBuf[o + 1] = 220;
                alphaBuf[o + 2] = 255;
                alphaBuf[o + 3] = a;
            }
        }
        _morionAlpha512 = new RgbaImage(ImgSize, ImgSize, alphaBuf, hasNonOpaqueAlpha: true);

        _moDilate3 = ImageFilter.CreateDilate(3, 3);
        _moDistantLit = ImageFilter.CreateDistantLitDiffuse(new Point3F(0.6f, 0.5f, 0.8f), Color.Rgb(255, 245, 220), surfaceScale: 4f, kd: 1.0f);

        byte[] gammaLut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            gammaLut[i] = (byte)Math.Clamp(MathF.Round(MathF.Pow(i / 255f, 0.8f) * 255f), 0f, 255f);
        }
        _moTableLut = ImageFilter.CreateColorFilter(ColorFilter.CreateTable(gammaLut));

        float[] sepia20 =
        [
            0.393f, 0.769f, 0.189f, 0f, 0f,
            0.349f, 0.686f, 0.168f, 0f, 0f,
            0.272f, 0.534f, 0.131f, 0f, 0f,
            0f,     0f,     0f,     1f, 0f
        ];
        _moComposed = ImageFilter.CreateCompose(
            ImageFilter.CreateColorFilter(ColorFilter.CreateColorMatrix(sepia20)),
            ImageFilter.CreateBlur(3f, 3f, TileMode.Clamp));

        _skSrc512 = BenchmarkDataFactory.CreateSkBitmapFromRgba(_morionSrc512);
        _skCatmullDst = new SKBitmap(new SKImageInfo(768, 768, SKColorType.Rgba8888, SKAlphaType.Opaque));
        _skImg512 = SKImage.FromBitmap(_skSrc512);

        _skAlpha512 = new SKBitmap(new SKImageInfo(ImgSize, ImgSize, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(alphaBuf, 0, _skAlpha512.GetPixels(), alphaBuf.Length);
        _skAlphaImg512 = SKImage.FromBitmap(_skAlpha512);

        _skFilterSurface = SKSurface.Create(new SKImageInfo(ImgSize, ImgSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        _skDilate3 = SKImageFilter.CreateDilate(3f, 3f);
        _skDistantLit = SKImageFilter.CreateDistantLitDiffuse(new SKPoint3(0.6f, 0.5f, 0.8f), new SKColor(255, 245, 220), 4f, 1.0f);
        _skTableLut = SKColorFilter.CreateTable(gammaLut);
        _skBlur3 = SKImageFilter.CreateBlur(3f, 3f, SKShaderTileMode.Clamp);
        _skSepiaCf = SKColorFilter.CreateColorMatrix(sepia20);
        _skSepiaIf = SKImageFilter.CreateColorFilter(_skSepiaCf);
        _skComposed = SKImageFilter.CreateCompose(_skSepiaIf, _skBlur3);

        _skDilatePaint = new SKPaint { ImageFilter = _skDilate3 };
        _skLitPaint = new SKPaint { ImageFilter = _skDistantLit };
        _skTablePaint = new SKPaint { ColorFilter = _skTableLut };
        _skComposedPaint = new SKPaint { ImageFilter = _skComposed };

        // 16 Rounded Shapes with BlurMaskFilter
        _morionSw = GraphicsSurface.CreateSoftware(CanvasW, CanvasH);
        _skMaskSurface = SKSurface.Create(new SKImageInfo(CanvasW, CanvasH, SKColorType.Rgba8888, SKAlphaType.Premul));
        _moMaskShapes = new VectorPath[16];
        _skMaskRRects = new SKRoundRect[16];
        for (int i = 0; i < 16; i++)
        {
            int col = i % 4;
            int row = i / 4;
            float x = 36f + (col * 190f);
            float y = 28f + (row * 140f);
            var r = new RectF(x, y, 130f, 92f);
            var vp = new VectorPath();
            vp.AddRoundRect(new RoundRect(r, 14f));
            _moMaskShapes[i] = vp;
            _skMaskRRects[i] = new SKRoundRect(SKRect.Create(x, y, 130f, 92f), 14f);
        }
        _moMaskBlurPaint = new Paint
        {
            Color = Color.Rgba(70, 190, 255, 230),
            Antialias = true,
            MaskFilter = MaskFilter.CreateBlur(BlurStyle.Normal, 4f)
        };
        _skMaskBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4f);
        _skMaskBlurPaint = new SKPaint
        {
            Color = new SKColor(70, 190, 255, 230),
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            MaskFilter = _skMaskBlur
        };
    }

    [BenchmarkCategory("Resize_CatmullRom_512_To_768")]
    [Benchmark(Baseline = true)]
    public int ResizeCatmullRom_SkiaSharp_Cpu()
    {
        _skSrc512!.ScalePixels(_skCatmullDst!, new SKSamplingOptions(SKCubicResampler.CatmullRom));
        return _skCatmullDst!.Width;
    }

    [BenchmarkCategory("Resize_CatmullRom_512_To_768")]
    [Benchmark]
    public int ResizeCatmullRom_Morion_Software()
    {
        ImageResizer.ResizeInto(_morionSrc512!, _moCatmullDst, 768, 768, SamplingOptions.CatmullRom, out _);
        return 768;
    }

    [BenchmarkCategory("Morphology_Dilate_512x512_R3")]
    [Benchmark(Baseline = true)]
    public void Dilate_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImg512!, 0f, 0f, SKSamplingOptions.Default, _skDilatePaint!);
    }

    [BenchmarkCategory("Morphology_Dilate_512x512_R3")]
    [Benchmark]
    public int Dilate_Morion_Software() => _moDilate3!.TryProcessInto(_morionSrc512!, _moFilterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("Lighting_DistantDiffuse_512x512")]
    [Benchmark(Baseline = true)]
    public void DistantLit_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skAlphaImg512!, 0f, 0f, SKSamplingOptions.Default, _skLitPaint!);
    }

    [BenchmarkCategory("Lighting_DistantDiffuse_512x512")]
    [Benchmark]
    public int DistantLit_Morion_Software() => _moDistantLit!.TryProcessInto(_morionAlpha512!, _moFilterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("ColorFilter_TableLut_512x512")]
    [Benchmark(Baseline = true)]
    public void TableLut_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImg512!, 0f, 0f, SKSamplingOptions.Default, _skTablePaint!);
    }

    [BenchmarkCategory("ColorFilter_TableLut_512x512")]
    [Benchmark]
    public int TableLut_Morion_Software() => _moTableLut!.TryProcessInto(_morionSrc512!, _moFilterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("ComposedFilter_BlurAndColorMatrix")]
    [Benchmark(Baseline = true)]
    public void ComposedFilter_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skFilterSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImg512!, 0f, 0f, SKSamplingOptions.Default, _skComposedPaint!);
    }

    [BenchmarkCategory("ComposedFilter_BlurAndColorMatrix")]
    [Benchmark]
    public int ComposedFilter_Morion_Software() => _moComposed!.TryProcessInto(_morionSrc512!, _moFilterDst512, out _) ? ImgSize : 0;

    [BenchmarkCategory("MaskFilter_BlurNormal_16Shapes")]
    [Benchmark(Baseline = true)]
    public void MaskFilterBlur_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skMaskSurface!.Canvas;
        canvas.Clear(new SKColor(10, 14, 24));
        SKPaint paint = _skMaskBlurPaint!;
        for (int i = 0; i < _skMaskRRects.Length; i++)
        {
            canvas.DrawRoundRect(_skMaskRRects[i], paint);
        }
    }

    [BenchmarkCategory("MaskFilter_BlurNormal_16Shapes")]
    [Benchmark]
    public void MaskFilterBlur_Morion_Software()
    {
        using FrameCanvas canvas = _morionSw!.BeginFrame();
        canvas.Clear(Color.Rgb(10, 14, 24));
        Paint paint = _moMaskBlurPaint!;
        for (int i = 0; i < _moMaskShapes.Length; i++)
        {
            canvas.DrawPath(_moMaskShapes[i], paint);
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SKRoundRect rr in _skMaskRRects) rr.Dispose();
        _skMaskBlurPaint?.Dispose();
        _skMaskBlur?.Dispose();
        _skMaskSurface?.Dispose();
        _skComposedPaint?.Dispose();
        _skTablePaint?.Dispose();
        _skLitPaint?.Dispose();
        _skDilatePaint?.Dispose();
        _skComposed?.Dispose();
        _skSepiaIf?.Dispose();
        _skSepiaCf?.Dispose();
        _skBlur3?.Dispose();
        _skTableLut?.Dispose();
        _skDistantLit?.Dispose();
        _skDilate3?.Dispose();
        _skFilterSurface?.Dispose();
        _skAlphaImg512?.Dispose();
        _skAlpha512?.Dispose();
        _skImg512?.Dispose();
        _skCatmullDst?.Dispose();
        _skSrc512?.Dispose();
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
