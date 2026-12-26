using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>跨產出目標（HD/FHD/奇數尺寸/透明/BGRA/RGB565/PDF/SVG）與跨輸入（凹星形、曲線、多語系字型）之效能對標套件。</summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class CrossTargetComparisonBenchmarks : IDisposable
{
    private readonly CodecOptions _swOnly = new(HardwareCodecMode.SoftwareOnly);
    private readonly CodecOptions _hwOnly = new(HardwareCodecMode.HardwareOnly);

    private HdMixedSceneData? _hdData;
    private OddTransparentSceneData? _oddAlphaData;
    private GraphicsSurface? _moHdSw, _moHdHw, _moOddSw;
    private SKSurface? _skHdSurf, _skOddSurf;
    private SkiaGpuContext? _skGpu;
    private SKSurface? _skHdGpuSurf;
    private PinnedSkiaReadbackBuffer? _skHdGpuReadback;
    private byte[] _hdReadback = [];

    private VectorPath _moCircleA = new(), _moCircleB = new();
    private SKPath? _skCircleA, _skCircleB;
    private VectorPath _moStar = new(), _moLShape = new();
    private SKPath? _skStar, _skLShape;
    private VectorPath _moBlobA = new(), _moBlobB = new();
    private SKPath? _skBlobA, _skBlobB;

    private RgbaImage? _oddOpaque777, _oddAlpha513, _fhd1080, _odd333;
    private byte[] _blurDst777 = [], _blurDst513 = [], _resizeDst360 = [], _resizeDst997 = [];
    private byte[] _decodeDstOdd643 = [], _decodeDstFhd = [];
    private ImageFilter? _blur6, _blurAniso8x2;
    private SKBitmap? _skOddOpaque777, _skOddAlpha513, _skFhd1080, _skOdd333;
    private SKBitmap? _skResizeDst360, _skResizeDst997;
    private SKImage? _skImg777, _skImg513;
    private SKSurface? _skBlurSurf777, _skBlurSurf513;
    private SKPaint? _skBlurPaint6, _skBlurPaintAniso;

    private byte[] _webpOddQ55 = [], _webpFhdQ80 = [], _jpegFhdQ80 = [], _pngOddAlpha = [];
    private Pixmap? _moFhdSrc, _moFhdBgra, _moFhd565;
    private SKBitmap? _skFhdSrc, _skFhdBgra, _skFhd565;

    private MultiScriptTextSample[] _textSamples = [];
    private string[] _mixedTextLines = [];
    private int[] _mixedSampleIdx = [];
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
        HardwareAcceleration.EnableHardwareCodecs = true;

        _hdData = CrossTargetDataFactory.CreateHdMixedSceneData();
        _oddAlphaData = CrossTargetDataFactory.CreateOddTransparentSceneData();
        _moHdSw = GraphicsSurface.CreateSoftware(HdMixedSceneData.Width, HdMixedSceneData.Height);
        _moHdHw = GraphicsSurface.CreateHardware(HdMixedSceneData.Width, HdMixedSceneData.Height);
        _moOddSw = GraphicsSurface.CreateSoftware(OddTransparentSceneData.Width, OddTransparentSceneData.Height);
        _hdReadback = new byte[HdMixedSceneData.Width * HdMixedSceneData.Height * 4];
        using (FrameCanvas warm = _moHdHw.BeginFrame()) warm.Clear(Color.Black);
        _skHdSurf = SKSurface.Create(new SKImageInfo(HdMixedSceneData.Width, HdMixedSceneData.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skHdGpuSurf = _skGpu.CreateSurface(HdMixedSceneData.Width, HdMixedSceneData.Height);
            _skHdGpuReadback = new PinnedSkiaReadbackBuffer(HdMixedSceneData.Width, HdMixedSceneData.Height);
        }
        _skOddSurf = SKSurface.Create(new SKImageInfo(OddTransparentSceneData.Width, OddTransparentSceneData.Height, SKColorType.Rgba8888, SKAlphaType.Premul));

        (_moCircleA, _moCircleB, _skCircleA, _skCircleB) = CrossTargetDataFactory.CreateUnequalOffAxisCircles();
        (_moStar, _moLShape, _skStar, _skLShape) = CrossTargetDataFactory.CreateConcaveStarAndLShape();
        (_moBlobA, _moBlobB, _skBlobA, _skBlobB) = CrossTargetDataFactory.CreateCubicBezierBlobs();

        _oddOpaque777 = CrossTargetDataFactory.CreatePhotographicCheckerScene(777, 533, translucent: false);
        _oddAlpha513 = CrossTargetDataFactory.CreatePhotographicCheckerScene(513, 389, translucent: true);
        _fhd1080 = CrossTargetDataFactory.CreatePhotographicCheckerScene(1920, 1080, translucent: false);
        _odd333 = CrossTargetDataFactory.CreatePhotographicCheckerScene(333, 257, translucent: false);
        _blurDst777 = new byte[777 * 533 * 4];
        _blurDst513 = new byte[513 * 389 * 4];
        _resizeDst360 = new byte[640 * 360 * 4];
        _resizeDst997 = new byte[997 * 773 * 4];
        _decodeDstOdd643 = new byte[643 * 477 * 4];
        _decodeDstFhd = new byte[1920 * 1080 * 4];

        _blur6 = ImageFilter.CreateBlur(6f, 6f, TileMode.Clamp);
        _blurAniso8x2 = ImageFilter.CreateBlur(8f, 2f, TileMode.Clamp);

        _skOddOpaque777 = CrossTargetDataFactory.CreateSkBitmap(_oddOpaque777, SKAlphaType.Opaque);
        _skOddAlpha513 = CrossTargetDataFactory.CreateSkBitmap(_oddAlpha513, SKAlphaType.Unpremul);
        _skFhd1080 = CrossTargetDataFactory.CreateSkBitmap(_fhd1080, SKAlphaType.Opaque);
        _skOdd333 = CrossTargetDataFactory.CreateSkBitmap(_odd333, SKAlphaType.Opaque);
        _skResizeDst360 = new SKBitmap(new SKImageInfo(640, 360, SKColorType.Rgba8888, SKAlphaType.Opaque));
        _skResizeDst997 = new SKBitmap(new SKImageInfo(997, 773, SKColorType.Rgba8888, SKAlphaType.Opaque));
        _skImg777 = SKImage.FromBitmap(_skOddOpaque777);
        _skImg513 = SKImage.FromBitmap(_skOddAlpha513);
        _skBlurSurf777 = SKSurface.Create(new SKImageInfo(777, 533, SKColorType.Rgba8888, SKAlphaType.Premul));
        _skBlurSurf513 = SKSurface.Create(new SKImageInfo(513, 389, SKColorType.Rgba8888, SKAlphaType.Premul));
        _skBlurPaint6 = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(6f, 6f, SKShaderTileMode.Clamp) };
        _skBlurPaintAniso = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(8f, 2f, SKShaderTileMode.Clamp) };

        RgbaImage oddAlpha643 = CrossTargetDataFactory.CreatePhotographicCheckerScene(643, 477, translucent: true);
        RgbaImage oddOpaque643 = CrossTargetDataFactory.CreatePhotographicCheckerScene(643, 477, translucent: false);
        using (SKBitmap sb = CrossTargetDataFactory.CreateSkBitmap(oddOpaque643, SKAlphaType.Opaque))
        using (SKData d = sb.Encode(SKEncodedImageFormat.Webp, 55)) _webpOddQ55 = d.ToArray();
        using (SKData d = _skFhd1080.Encode(SKEncodedImageFormat.Webp, 80)) _webpFhdQ80 = d.ToArray();
        using (SKData d = _skFhd1080.Encode(SKEncodedImageFormat.Jpeg, 80)) _jpegFhdQ80 = d.ToArray();
        using (SKBitmap sb = CrossTargetDataFactory.CreateSkBitmap(oddAlpha643, SKAlphaType.Unpremul))
        using (SKPixmap sp = sb.PeekPixels())
        using (SKData d = sp.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("Skia PNG encode failed.")) _pngOddAlpha = d.ToArray();

        _moFhdSrc = Pixmap.FromRgbaImage(_fhd1080);
        _moFhdBgra = Pixmap.Allocate(new PixmapInfo(1920, 1080, PixelFormat.Bgra8888, AlphaType.Opaque));
        _moFhd565 = Pixmap.Allocate(new PixmapInfo(1920, 1080, PixelFormat.Rgb565, AlphaType.Opaque));
        _skFhdSrc = _skFhd1080;
        _skFhdBgra = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Opaque));
        _skFhd565 = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Rgb565, SKAlphaType.Opaque));

        _textSamples = CrossTargetDataFactory.CreateMultiScriptTextSamples();
        _mixedTextLines = new string[100];
        _mixedSampleIdx = new int[100];
        for (int i = 0; i < 100; i++)
        {
            int si = i % _textSamples.Length;
            _mixedSampleIdx[i] = si;
            _mixedTextLines[i] = $"{i + 1:D2}. {_textSamples[si].Text}";
        }
    }

    // 1. Canvas HD 1280x720 Mixed Scene
    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark(Baseline = true)]
    public void CanvasHd_SkiaSharp_Cpu() => CrossTargetFidelityVerifier.RenderHdSceneSkia(_skHdSurf!.Canvas, _hdData!);

    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark]
    public void CanvasHd_SkiaSharp_Gpu_Submit()
    {
        if (_skHdGpuSurf is null) return;
        CrossTargetFidelityVerifier.RenderHdSceneSkia(_skHdGpuSurf.Canvas, _hdData!);
        _skHdGpuSurf.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark]
    public bool CanvasHd_SkiaSharp_Gpu_Readback()
    {
        if (_skHdGpuSurf is null || _skHdGpuReadback is null) return false;
        CrossTargetFidelityVerifier.RenderHdSceneSkia(_skHdGpuSurf.Canvas, _hdData!);
        return _skHdGpuReadback.ReadFrom(_skHdGpuSurf);
    }

    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark]
    public void CanvasHd_Morion_Software() { using FrameCanvas c = _moHdSw!.BeginFrame(); CrossTargetFidelityVerifier.RenderHdSceneMorion(c, _hdData!); }

    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark]
    public void CanvasHd_Morion_HwD2D1_Submit() { using FrameCanvas c = _moHdHw!.BeginFrame(); CrossTargetFidelityVerifier.RenderHdSceneMorion(c, _hdData!); }

    [BenchmarkCategory("Canvas_HD1280x720_MixedScene"), Benchmark]
    public bool CanvasHd_Morion_HwD2D1_Readback()
    {
        using (FrameCanvas c = _moHdHw!.BeginFrame()) CrossTargetFidelityVerifier.RenderHdSceneMorion(c, _hdData!);
        return _moHdHw.TryCopyRgba(_hdReadback);
    }

    // 2. Canvas Odd 643x477 Transparent
    [BenchmarkCategory("Canvas_Odd643x477_Transparent"), Benchmark(Baseline = true)]
    public void CanvasOddAlpha_SkiaSharp_Cpu() => CrossTargetFidelityVerifier.RenderOddTransparentSkia(_skOddSurf!.Canvas, _oddAlphaData!);

    [BenchmarkCategory("Canvas_Odd643x477_Transparent"), Benchmark]
    public void CanvasOddAlpha_Morion_Software() { using FrameCanvas c = _moOddSw!.BeginFrame(); CrossTargetFidelityVerifier.RenderOddTransparentMorion(c, _oddAlphaData!); }

    // 3. PathOps Concave Star XOR (non-analytic ChainOp)
    [BenchmarkCategory("PathOps_ConcaveStar_Xor"), Benchmark(Baseline = true)]
    public int PathOpsStar_SkiaSharp_Cpu() { using SKPath r = _skStar!.Op(_skLShape!, SKPathOp.Xor); return r.PointCount; }

    [BenchmarkCategory("PathOps_ConcaveStar_Xor"), Benchmark]
    public int PathOpsStar_Morion_Software() => PathOps.Op(_moStar, _moLShape, PathOp.Xor).PointCount;

    // 4. PathOps Curved Blobs Union (flattened curved ChainOp)
    [BenchmarkCategory("PathOps_CurvedBlobs_Union"), Benchmark(Baseline = true)]
    public int PathOpsBlobs_SkiaSharp_Cpu() { using SKPath r = _skBlobA!.Op(_skBlobB!, SKPathOp.Union); return r.PointCount; }

    [BenchmarkCategory("PathOps_CurvedBlobs_Union"), Benchmark]
    public int PathOpsBlobs_Morion_Software() => PathOps.Op(_moBlobA, _moBlobB, PathOp.Union).PointCount;

    // 5. PathOps Unequal Off-Axis Circles Difference (analytic conic arcs)
    [BenchmarkCategory("PathOps_UnequalCircles_Diff"), Benchmark(Baseline = true)]
    public int PathOpsCircles_SkiaSharp_Cpu() { using SKPath r = _skCircleA!.Op(_skCircleB!, SKPathOp.Difference); return r.PointCount; }

    [BenchmarkCategory("PathOps_UnequalCircles_Diff"), Benchmark]
    public int PathOpsCircles_Morion_Software() => PathOps.Op(_moCircleA, _moCircleB, PathOp.Difference).PointCount;

    // 6. Blur Odd 777x533 Sigma 6 Opaque
    [BenchmarkCategory("Blur_Odd777x533_Sigma6_Opaque"), Benchmark(Baseline = true)]
    public void BlurOpaque777_SkiaSharp_Cpu()
    {
        SKCanvas c = _skBlurSurf777!.Canvas;
        c.Clear(SKColors.Transparent);
        c.DrawImage(_skImg777!, 0f, 0f, SKSamplingOptions.Default, _skBlurPaint6!);
    }

    [BenchmarkCategory("Blur_Odd777x533_Sigma6_Opaque"), Benchmark]
    public int BlurOpaque777_Morion_Software() => _blur6!.TryProcessInto(_oddOpaque777!, _blurDst777, out _) ? 777 : 0;

    // 7. Blur Odd 513x389 Anisotropic 8x2 Translucent
    [BenchmarkCategory("Blur_Odd513x389_Aniso8x2_Alpha"), Benchmark(Baseline = true)]
    public void BlurAniso513_SkiaSharp_Cpu()
    {
        SKCanvas c = _skBlurSurf513!.Canvas;
        c.Clear(SKColors.Transparent);
        c.DrawImage(_skImg513!, 0f, 0f, SKSamplingOptions.Default, _skBlurPaintAniso!);
    }

    [BenchmarkCategory("Blur_Odd513x389_Aniso8x2_Alpha"), Benchmark]
    public int BlurAniso513_Morion_Software() => _blurAniso8x2!.TryProcessInto(_oddAlpha513!, _blurDst513, out _) ? 513 : 0;

    // 8. Resize Downscale 1080p -> 360p Bilinear
    [BenchmarkCategory("Resize_Downscale_1080p_To_360p"), Benchmark(Baseline = true)]
    public int ResizeDown_SkiaSharp_Cpu()
    {
        _skFhd1080!.ScalePixels(_skResizeDst360!, new SKSamplingOptions(SKFilterMode.Linear));
        return _skResizeDst360!.Width;
    }

    [BenchmarkCategory("Resize_Downscale_1080p_To_360p"), Benchmark]
    public int ResizeDown_Morion_Software()
    {
        ImageResizer.ResizeInto(_fhd1080!, _resizeDst360, 640, 360, SamplingOptions.Bilinear, out _);
        return 640;
    }

    // 9. Resize Odd Upscale 333x257 -> 997x773 Mitchell
    [BenchmarkCategory("Resize_OddUpscale_333_To_997_Mitchell"), Benchmark(Baseline = true)]
    public int ResizeOddMitchell_SkiaSharp_Cpu()
    {
        _skOdd333!.ScalePixels(_skResizeDst997!, new SKSamplingOptions(SKCubicResampler.Mitchell));
        return _skResizeDst997!.Width;
    }

    [BenchmarkCategory("Resize_OddUpscale_333_To_997_Mitchell"), Benchmark]
    public int ResizeOddMitchell_Morion_Software()
    {
        ImageResizer.ResizeInto(_odd333!, _resizeDst997, 997, 773, SamplingOptions.Mitchell, out _);
        return 997;
    }

    // 10. WebP Odd 643x477 Q55 Decode
    [BenchmarkCategory("Codec_WebP_Odd643x477_Q55_Decode"), Benchmark(Baseline = true)]
    public int DecodeWebpOdd_SkiaSharp_Cpu() { using SKBitmap b = SKBitmap.Decode(_webpOddQ55); return b.Width; }

    [BenchmarkCategory("Codec_WebP_Odd643x477_Q55_Decode"), Benchmark]
    public int DecodeWebpOdd_Morion_Software() => ImageCodec.TryDecodeInto(_webpOddQ55, _decodeDstOdd643, out int w, out _, out _, out _) ? w : 0;

    // 11. WebP FHD 1920x1080 Q80 Decode
    [BenchmarkCategory("Codec_WebP_FHD1920x1080_Q80_Decode"), Benchmark(Baseline = true)]
    public int DecodeWebpFhd_SkiaSharp_Cpu() { using SKBitmap b = SKBitmap.Decode(_webpFhdQ80); return b.Width; }

    [BenchmarkCategory("Codec_WebP_FHD1920x1080_Q80_Decode"), Benchmark]
    public int DecodeWebpFhd_Morion_Software() => ImageCodec.TryDecodeInto(_webpFhdQ80, _decodeDstFhd, out int w, out _, out _, out _) ? w : 0;

    // 12. JPEG FHD 1920x1080 Q80 Decode
    [BenchmarkCategory("Codec_Jpeg_FHD1920x1080_Q80_Decode"), Benchmark(Baseline = true)]
    public int DecodeJpegFhd_SkiaSharp_Cpu() { using SKBitmap b = SKBitmap.Decode(_jpegFhdQ80); return b.Width; }

    [BenchmarkCategory("Codec_Jpeg_FHD1920x1080_Q80_Decode"), Benchmark]
    public int DecodeJpegFhd_Morion_Software() => ImageCodec.TryDecodeInto(_jpegFhdQ80, _decodeDstFhd, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Codec_Jpeg_FHD1920x1080_Q80_Decode"), Benchmark]
    public int DecodeJpegFhd_Morion_HwWic() => ImageCodec.TryDecode(_jpegFhdQ80, in _hwOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    // 13. PNG Odd 643x477 Alpha Decode
    [BenchmarkCategory("Codec_Png_Odd643x477_Alpha_Decode"), Benchmark(Baseline = true)]
    public int DecodePngOdd_SkiaSharp_Cpu() { using SKBitmap b = SKBitmap.Decode(_pngOddAlpha); return b.Width; }

    [BenchmarkCategory("Codec_Png_Odd643x477_Alpha_Decode"), Benchmark]
    public int DecodePngOdd_Morion_Software() => ImageCodec.TryDecodeInto(_pngOddAlpha, _decodeDstOdd643, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Codec_Png_Odd643x477_Alpha_Decode"), Benchmark]
    public int DecodePngOdd_Morion_HwWic() => ImageCodec.TryDecode(_pngOddAlpha, in _hwOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    // 14. PixelConvert FHD 1920x1080 BGRA + RGB565
    [BenchmarkCategory("PixelConvert_FHD1920x1080_BgraAnd565"), Benchmark(Baseline = true)]
    public int PixelConvertFhd_SkiaSharp_Cpu()
    {
        SKPixmap sp = _skFhdSrc!.PeekPixels();
        bool a = sp.ReadPixels(_skFhdBgra!.Info, _skFhdBgra.GetPixels(), _skFhdBgra.RowBytes, 0, 0);
        bool b = sp.ReadPixels(_skFhd565!.Info, _skFhd565.GetPixels(), _skFhd565.RowBytes, 0, 0);
        return (a && b) ? 1920 : 0;
    }

    [BenchmarkCategory("PixelConvert_FHD1920x1080_BgraAnd565"), Benchmark]
    public int PixelConvertFhd_Morion_Software()
    {
        PixelConverter.Convert(_moFhdSrc!, _moFhdBgra!);
        PixelConverter.Convert(_moFhdSrc!, _moFhd565!);
        return _moFhdBgra!.Info.Width;
    }

    // 15. Typography Mixed Scripts 100 Strings (Consolas + Arial Bold + Segoe UI + Microsoft JhengHei)
    [BenchmarkCategory("Typography_MixedScripts_100Strings"), Benchmark(Baseline = true)]
    public float TypographyMixed_SkiaSharp_Cpu()
    {
        float sum = 0f;
        for (int i = 0; i < _mixedTextLines.Length; i++)
        {
            sum += _textSamples[_mixedSampleIdx[i]].SkFont.MeasureText(_mixedTextLines[i]);
        }
        return sum;
    }

    [BenchmarkCategory("Typography_MixedScripts_100Strings"), Benchmark]
    public float TypographyMixed_Morion_Software()
    {
        float sum = 0f;
        for (int i = 0; i < _mixedTextLines.Length; i++)
        {
            TextStyle moStyle = _textSamples[_mixedSampleIdx[i]].MorionStyle;
            sum += TextLayoutEngine.MeasureText(_mixedTextLines[i], in moStyle).Width;
        }
        return sum;
    }

    // 16. Document Export FHD 1920x1080 PDF + SVG
    [BenchmarkCategory("Document_Export_PdfAndSvg_FHD"), Benchmark(Baseline = true)]
    public long DocumentFhd_SkiaSharp_Cpu()
    {
        using var pdfMs = new MemoryStream(8192);
        using (SKDocument doc = SKDocument.CreatePdf(pdfMs))
        {
            SKCanvas c = doc.BeginPage(1920f, 1080f);
            CrossTargetFidelityVerifier.RenderFhdDocSkia(c, _hdData!);
            doc.EndPage();
            doc.Close();
        }
        using var svgMs = new MemoryStream(8192);
        using (SKCanvas c = SKSvgCanvas.Create(SKRect.Create(0f, 0f, 1920f, 1080f), svgMs))
        {
            CrossTargetFidelityVerifier.RenderFhdDocSkia(c, _hdData!);
        }
        return pdfMs.Length + svgMs.Length;
    }

    [BenchmarkCategory("Document_Export_PdfAndSvg_FHD"), Benchmark]
    public long DocumentFhd_Morion_Software()
    {
        using var pdfMs = new MemoryStream(8192);
        using (var doc = new PdfDocumentWriter(pdfMs, autoDiscoverSystemFont: true))
        {
            using (FrameCanvas c = doc.BeginPage(1920f, 1080f)) CrossTargetFidelityVerifier.RenderFhdDocMorion(c, _hdData!);
            doc.Close();
        }
        using var svgMs = new MemoryStream(8192);
        using (var doc = new SvgDocumentWriter(svgMs))
        {
            using (FrameCanvas c = doc.BeginPage(1920f, 1080f)) CrossTargetFidelityVerifier.RenderFhdDocMorion(c, _hdData!);
            doc.Close();
        }
        return pdfMs.Length + svgMs.Length;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _moHdSw?.Dispose(); _moHdHw?.Dispose(); _moOddSw?.Dispose();
        _skHdGpuReadback?.Dispose(); _skHdGpuSurf?.Dispose();
        if (OperatingSystem.IsWindows()) { _skGpu?.Dispose(); }
        _skHdSurf?.Dispose(); _skOddSurf?.Dispose();
        _skCircleA?.Dispose(); _skCircleB?.Dispose();
        _skStar?.Dispose(); _skLShape?.Dispose();
        _skBlobA?.Dispose(); _skBlobB?.Dispose();
        _skResizeDst360?.Dispose(); _skResizeDst997?.Dispose();
        _skOddOpaque777?.Dispose(); _skOddAlpha513?.Dispose(); _skFhd1080?.Dispose(); _skOdd333?.Dispose();
        _skImg777?.Dispose(); _skImg513?.Dispose();
        _skBlurSurf777?.Dispose(); _skBlurSurf513?.Dispose();
        _skBlurPaint6?.ImageFilter?.Dispose(); _skBlurPaint6?.Dispose();
        _skBlurPaintAniso?.ImageFilter?.Dispose(); _skBlurPaintAniso?.Dispose();
        _skFhdBgra?.Dispose(); _skFhd565?.Dispose();
        foreach (MultiScriptTextSample s in _textSamples) { s.SkFont.Dispose(); s.SkTypeface.Dispose(); }
        if (_oddAlphaData is not null)
        {
            foreach (DashedPathPair d in _oddAlphaData.DashedPaths) { d.SkPath.Dispose(); d.SkPaint.Dispose(); }
        }
    }

    public void Dispose() { GlobalCleanup(); GC.SuppressFinalize(this); }
}
