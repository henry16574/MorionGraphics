using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ImagingAndFilterBenchmarks : IDisposable
{
    private const int SrcSize = 512;

    private RgbaImage? _morionSrc512;
    private byte[] _morionBlurDst = [];
    private byte[] _morionBilinearDst = [];
    private byte[] _morionMitchellDst = [];
    private ImageFilter? _morionBlurFilter;
    private D2D1HardwareGraphicsBackend? _d2dBackend;

    private SKBitmap? _skSrc512;
    private SKBitmap? _skBilinearDst;
    private SKBitmap? _skMitchellDst;
    private SKImage? _skImage512;
    private SKSurface? _skBlurSurface;
    private SkiaGpuContext? _skGpu;
    private SKImage? _skGpuImage512;
    private SKSurface? _skGpuBlurSurface;
    private PinnedSkiaReadbackBuffer? _skGpuBlurReadback;
    private SKImageFilter? _skBlurFilter;
    private SKPaint? _skBlurPaint;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;

        _morionSrc512 = BenchmarkDataFactory.CreateRichTestImage(SrcSize, SrcSize);
        _morionBlurDst = new byte[SrcSize * SrcSize * 4];
        _morionBilinearDst = new byte[1024 * 1024 * 4];
        _morionMitchellDst = new byte[768 * 768 * 4];
        _morionBlurFilter = ImageFilter.CreateBlur(4f, 4f, TileMode.Clamp);
        if (OperatingSystem.IsWindows())
        {
            _d2dBackend = new D2D1HardwareGraphicsBackend(SrcSize, SrcSize);
            if (!_d2dBackend.TryApplyGpuGaussianBlurInto(_morionSrc512, 4f, _morionBlurDst))
            {
                throw new InvalidOperationException("D2D1 GPU GaussianBlur failed in GlobalSetup.");
            }
        }

        _skSrc512 = BenchmarkDataFactory.CreateSkBitmapFromRgba(_morionSrc512);
        _skBilinearDst = new SKBitmap(new SKImageInfo(1024, 1024, SKColorType.Rgba8888, SKAlphaType.Opaque));
        _skMitchellDst = new SKBitmap(new SKImageInfo(768, 768, SKColorType.Rgba8888, SKAlphaType.Opaque));
        _skImage512 = SKImage.FromBitmap(_skSrc512);
        _skBlurSurface = SKSurface.Create(new SKImageInfo(SrcSize, SrcSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skGpuImage512 = _skGpu.UploadTextureImage(_skImage512);
            _skGpuBlurSurface = _skGpu.CreateSurface(SrcSize, SrcSize);
            _skGpuBlurReadback = new PinnedSkiaReadbackBuffer(SrcSize, SrcSize);
        }
        _skBlurFilter = SKImageFilter.CreateBlur(4f, 4f, SKShaderTileMode.Clamp);
        _skBlurPaint = new SKPaint { ImageFilter = _skBlurFilter };
    }

    [BenchmarkCategory("Resize_Bilinear_512_To_1024")]
    [Benchmark(Baseline = true)]
    public int ResizeBilinear_SkiaSharp_Cpu()
    {
        _skSrc512!.ScalePixels(_skBilinearDst!, new SKSamplingOptions(SKFilterMode.Linear));
        return _skBilinearDst!.Width;
    }

    [BenchmarkCategory("Resize_Bilinear_512_To_1024")]
    [Benchmark]
    public int ResizeBilinear_Morion_Software()
    {
        ImageResizer.ResizeInto(_morionSrc512!, _morionBilinearDst, 1024, 1024, SamplingOptions.Bilinear, out _);
        return 1024;
    }

    [BenchmarkCategory("Resize_Mitchell_512_To_768")]
    [Benchmark(Baseline = true)]
    public int ResizeMitchell_SkiaSharp_Cpu()
    {
        _skSrc512!.ScalePixels(_skMitchellDst!, new SKSamplingOptions(SKCubicResampler.Mitchell));
        return _skMitchellDst!.Width;
    }

    [BenchmarkCategory("Resize_Mitchell_512_To_768")]
    [Benchmark]
    public int ResizeMitchell_Morion_Software()
    {
        ImageResizer.ResizeInto(_morionSrc512!, _morionMitchellDst, 768, 768, SamplingOptions.Mitchell, out _);
        return 768;
    }

    [BenchmarkCategory("GaussianBlur_512x512_Sigma4")]
    [Benchmark(Baseline = true)]
    public void GaussianBlur_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skBlurSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skImage512!, 0f, 0f, SKSamplingOptions.Default, _skBlurPaint!);
    }

    [BenchmarkCategory("GaussianBlur_512x512_Sigma4")]
    [Benchmark]
    public void GaussianBlur_SkiaSharp_Gpu_Submit()
    {
        SKCanvas canvas = _skGpuBlurSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(_skGpuImage512!, 0f, 0f, SKSamplingOptions.Default, _skBlurPaint!);
        _skGpuBlurSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("GaussianBlur_512x512_Sigma4")]
    [Benchmark]
    public int GaussianBlur_SkiaSharp_Gpu_WithReadback()
    {
        using SKImage uploaded = SKImage.FromPixels(_skSrc512!.PeekPixels());
        SKCanvas canvas = _skGpuBlurSurface!.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(uploaded, 0f, 0f, SKSamplingOptions.Default, _skBlurPaint!);
        return _skGpuBlurReadback!.ReadFrom(_skGpuBlurSurface) ? SrcSize : 0;
    }

    [BenchmarkCategory("GaussianBlur_512x512_Sigma4")]
    [Benchmark]
    public int GaussianBlur_Morion_Software() =>
        _morionBlurFilter!.TryProcessInto(_morionSrc512!, _morionBlurDst, out _) ? SrcSize : 0;

    [BenchmarkCategory("GaussianBlur_512x512_Sigma4")]
    [Benchmark]
    public int GaussianBlur_Morion_HwD2D1() =>
        OperatingSystem.IsWindows() && _d2dBackend!.TryApplyGpuGaussianBlurInto(_morionSrc512!, 4f, _morionBlurDst) ? SrcSize : 0;

    internal bool VerifySkiaGpuMatchesCpu(out double mae) =>
        _skGpuBlurReadback!.VerifyMatchesCpuSurface(_skBlurSurface!, out mae);

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        if (OperatingSystem.IsWindows())
        {
            _d2dBackend?.Dispose();
        }
        _skBlurPaint?.Dispose();
        _skBlurFilter?.Dispose();
        _skGpuBlurReadback?.Dispose();
        _skGpuBlurSurface?.Dispose();
        _skGpuImage512?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skBlurSurface?.Dispose();
        _skImage512?.Dispose();
        _skMitchellDst?.Dispose();
        _skBilinearDst?.Dispose();
        _skSrc512?.Dispose();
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
