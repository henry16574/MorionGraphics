using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class TextAndSkslBenchmarks : IDisposable
{
    private const int TextWidth = 800;
    private const int TextHeight = 600;
    private const int SkslSize = 256;

    private const string SkslSource = """
        uniform float2 u_res;
        half4 main(float2 coord) {
            float2 n = coord / u_res;
            float2 uv = float2((0.866 * n.x) - (0.5 * n.y), (0.5 * n.x) + (0.866 * n.y));
            float bands = 0.0;
            for (int i = 0; i < 3; i++) {
                bands += 0.25 * sin((uv.x + float(i) * 0.2) * 8.0);
            }
            if (uv.y > 0.35) {
                return half4(clamp(uv.x, 0.0, 1.0), clamp(0.45 + bands, 0.0, 1.0), 0.92, 1.0);
            }
            return half4(clamp(0.5 + bands, 0.0, 1.0), 0.35, 0.85, 1.0);
        }
        """;

    private string[] _lines = [];
    private TextStyle _morionTextStyle;
    private GraphicsSurface? _morionTextSurface;

    private SKSurface? _skTextSurface;
    private SKTypeface? _skTypeface;
    private SKFont? _skFont;
    private SKPaint? _skTextPaint;

    private RuntimeShader? _morionSksl;
    private byte[] _skslDst = [];
    private SKSurface? _skSkslSurface;
    private SkiaGpuContext? _skGpu;
    private SKSurface? _skGpuSkslSurface;
    private PinnedSkiaReadbackBuffer? _skGpuSkslReadback;
    private SKRuntimeEffect? _skEffect;
    private SKRuntimeEffectUniforms? _skUniforms;
    private SKPaint? _skSkslPaint;
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;

        _lines = BenchmarkDataFactory.CreateTextLines(30);
        _morionTextStyle = new TextStyle("Segoe UI", 18f, Color.White, Weight: 400);
        _morionTextSurface = GraphicsSurface.CreateSoftware(TextWidth, TextHeight);

        _skTextSurface = SKSurface.Create(new SKImageInfo(TextWidth, TextHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        _skTypeface = SKTypeface.FromFamilyName("Segoe UI");
        _skFont = new SKFont(_skTypeface, 18f);
        _skTextPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

        _morionSksl = RuntimeShader.CompileSksl(SkslSource).SetUniform("u_res", (float)SkslSize, (float)SkslSize);
        _skslDst = new byte[SkslSize * SkslSize * 4];
        if (!GpuSkslExecutor.TryExecuteSksl(_morionSksl, SkslSize, SkslSize, out _, out _, out bool usedGpu, out string? gpuErr, allowSoftwareFallback: false) || !usedGpu)
        {
            throw new InvalidOperationException($"Morion GPU HLSL SkSL execution failed: {gpuErr}");
        }

        _skSkslSurface = SKSurface.Create(new SKImageInfo(SkslSize, SkslSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (OperatingSystem.IsWindows())
        {
            _skGpu = SkiaGpuContext.Create();
            _skGpuSkslSurface = _skGpu.CreateSurface(SkslSize, SkslSize);
            _skGpuSkslReadback = new PinnedSkiaReadbackBuffer(SkslSize, SkslSize);
        }
        _skEffect = SKRuntimeEffect.CreateShader(SkslSource, out string? skslErr);
        if (_skEffect is null)
        {
            throw new InvalidOperationException($"SkiaSharp SKRuntimeEffect compilation failed: {skslErr}");
        }
        _skUniforms = new SKRuntimeEffectUniforms(_skEffect);
        _skUniforms["u_res"] = new[] { (float)SkslSize, (float)SkslSize };
        _skSkslPaint = new SKPaint();
    }

    [BenchmarkCategory("DrawText_30Lines_800x600")]
    [Benchmark(Baseline = true)]
    public void DrawText_SkiaSharp_Cpu()
    {
        SKCanvas canvas = _skTextSurface!.Canvas;
        canvas.Clear(new SKColor(12, 16, 26));
        SKFont font = _skFont!;
        SKPaint paint = _skTextPaint!;
        for (int i = 0; i < _lines.Length; i++)
        {
            canvas.DrawText(_lines[i], 20f, 24f + (i * 19f), SKTextAlign.Left, font, paint);
        }
    }

    [BenchmarkCategory("DrawText_30Lines_800x600")]
    [Benchmark]
    public void DrawText_Morion_Software()
    {
        using FrameCanvas canvas = _morionTextSurface!.BeginFrame();
        canvas.Clear(Color.Rgb(12, 16, 26));
        for (int i = 0; i < _lines.Length; i++)
        {
            canvas.DrawText(_lines[i], new RectF(20f, 8f + (i * 19f), TextWidth - 40f, 22f), in _morionTextStyle);
        }
    }

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark(Baseline = true)]
    public void Sksl_SkiaSharp_Cpu() => RenderSkiaSksl(_skSkslSurface!.Canvas);

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark]
    public void Sksl_SkiaSharp_Gpu_Submit()
    {
        if (_skGpuSkslSurface is null) return;
        RenderSkiaSksl(_skGpuSkslSurface.Canvas);
        _skGpuSkslSurface.Flush(submit: true, synchronous: false);
    }

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark]
    public bool Sksl_SkiaSharp_Gpu_WithReadback()
    {
        if (_skGpuSkslSurface is null || _skGpuSkslReadback is null) return false;
        RenderSkiaSksl(_skGpuSkslSurface.Canvas);
        return _skGpuSkslReadback.ReadFrom(_skGpuSkslSurface);
    }

    private void RenderSkiaSksl(SKCanvas canvas)
    {
        using SKShader shader = _skEffect!.ToShader(_skUniforms!);
        _skSkslPaint!.Shader = shader;
        canvas.DrawRect(0f, 0f, SkslSize, SkslSize, _skSkslPaint);
        _skSkslPaint.Shader = null;
    }

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark]
    public int Sksl_Morion_Software() =>
        _morionSksl!.RenderInto(_skslDst, SkslSize, SkslSize, out _) ? SkslSize : 0;

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark]
    public bool Sksl_Morion_HwHlsl_Submit() =>
        GpuSkslExecutor.TrySubmitSksl(_morionSksl!, SkslSize, SkslSize, out _, out _, out _);

    [BenchmarkCategory("Sksl_Shader_256x256")]
    [Benchmark]
    public bool Sksl_Morion_HwHlsl() =>
        GpuSkslExecutor.TryExecuteSkslInto(_morionSksl!, _skslDst, SkslSize, SkslSize, out _, out _, out _, allowSoftwareFallback: false);

    internal bool VerifySkiaGpuMatchesCpu(out double mae) =>
        _skGpuSkslReadback!.VerifyMatchesCpuSurface(_skSkslSurface!, out mae);

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _skSkslPaint?.Dispose();
        _skUniforms?.Dispose();
        _skEffect?.Dispose();
        _skGpuSkslReadback?.Dispose();
        _skGpuSkslSurface?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            _skGpu?.Dispose();
        }
        _skSkslSurface?.Dispose();
        _skTextPaint?.Dispose();
        _skFont?.Dispose();
        _skTypeface?.Dispose();
        _skTextSurface?.Dispose();
        _morionTextSurface?.Dispose();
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
