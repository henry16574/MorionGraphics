using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 224×224 × 10,000 張影像批次處理效能基準測試（對標 SkiaSharp）：
/// 使用 64 張具差異性之語料池循環處理 10,000 次，涵蓋 AI/CV 縮放前處理（512→224）、
/// JPEG/PNG 編解碼、2D 畫布繪製與非破壞多圖層合成，同時量測單執行緒與多核心 Parallel.For。
/// </summary>
internal static class Batch224TenThousandBenchmark
{
    private const int Width = 224;
    private const int Height = 224;
    private const int SourceWidth = 512;
    private const int SourceHeight = 512;
    private const int ImageCount = 10_000;
    private const int CorpusPoolSize = 64;

    private readonly record struct MetricRow(
        string Group,
        string Scenario,
        double WallMs,
        double CpuMs,
        double AllocBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        bool IsBaseline);

    /// <summary>供 <c>--verify</c> 快速驗證 224×224 批次管線所有路徑之正確性。</summary>
    public static void VerifyQuick()
    {
        HardwareAccelerationBootstrap.Register();
        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        RgbaImage src512 = CreateSceneImage(SourceWidth, SourceHeight, 0);
        RgbaImage img224 = ImageResizer.Resize(src512, Width, Height, SamplingOptions.Bilinear);
        if (img224.Width != Width || img224.Height != Height)
            throw new InvalidOperationException("Resize 512->224 failed.");

        RgbaImage cat224 = ImageResizer.Resize(src512, Width, Height, SamplingOptions.CatmullRom);
        byte[] catInto = new byte[Width * Height * 4];
        ImageResizer.ResizeInto(src512, catInto, Width, Height, SamplingOptions.CatmullRom, out bool catHasAlpha);
        if (catHasAlpha != cat224.HasNonOpaqueAlpha || !catInto.AsSpan().SequenceEqual(cat224.Pixels))
            throw new InvalidOperationException("ResizeInto CatmullRom mismatch.");

        byte[] jpeg = ImageCodec.EncodeJpeg(img224.Pixels, Width, Height, quality: 85);
        byte[] reusable = new byte[Width * Height * 4];
        if (!ImageCodec.TryDecodeInto(jpeg, reusable, out int jw, out int jh, out _, out string? jErr) || jw != Width || jh != Height)
            throw new InvalidOperationException($"JPEG 224 TryDecodeInto failed: {jErr}");

        byte[] png = ImageCodec.EncodePng(img224, in swOpt, out _);
        if (!ImageCodec.TryDecodeInto(png, reusable, out int pw, out int ph, out _, out string? pErr) || pw != Width || ph != Height)
            throw new InvalidOperationException($"PNG 224 TryDecodeInto failed: {pErr}");

        using var surface = GraphicsSurface.CreateSoftware(Width, Height);
        RenderMorionCanvasFrame(surface, 3);
        if (surface.Snapshot().Width != Width)
            throw new InvalidOperationException("Canvas 224 render failed.");

        LayeredDocument doc = CreateSampleLayerDocument(img224);
        RgbaImage comp = doc.Composite();
        if (comp.Width != Width || comp.Height != Height)
            throw new InvalidOperationException("LayeredDocument 224 composite failed.");

        byte[] compInto = new byte[Width * Height * 4];
        doc.CompositeInto(compInto, out bool compHasAlpha);
        if (compHasAlpha != comp.HasNonOpaqueAlpha || !compInto.AsSpan().SequenceEqual(comp.Pixels))
            throw new InvalidOperationException("LayeredDocument 224 CompositeInto mismatch.");
    }

    public static int Run10000Images()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;
        int logicalCores = Environment.ProcessorCount;

        Console.WriteLine($"=== Batch {Width}x{Height} × {ImageCount:N0} Images Benchmark (Pool={CorpusPoolSize}) ===");
        Console.WriteLine($"Logical Cores: {logicalCores} | Raw 224x224 RGBA: {Width * Height * 4 / 1024.0:F1} KB/img | Total 10K Raw: {(long)Width * Height * 4 * ImageCount / (1024.0 * 1024.0):F1} MB");
        Console.WriteLine("Generating 64 distinct 512x512 / 224x224 corpus scenes + JPEG/PNG payloads...");

        var morion512 = new RgbaImage[CorpusPoolSize];
        var skBitmaps512 = new SKBitmap[CorpusPoolSize];
        var morion224 = new RgbaImage[CorpusPoolSize];
        var skBitmaps224 = new SKBitmap[CorpusPoolSize];
        var skImages224 = new SKImage[CorpusPoolSize];
        var jpegCorpus = new byte[CorpusPoolSize][];
        var pngCorpus = new byte[CorpusPoolSize][];
        var layerDocs = new LayeredDocument[CorpusPoolSize];

        try
        {
            var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
            Parallel.For(0, CorpusPoolSize, i =>
            {
                RgbaImage s512 = CreateSceneImage(SourceWidth, SourceHeight, i);
                RgbaImage i224 = ImageResizer.Resize(s512, Width, Height, SamplingOptions.CatmullRom);
                SKBitmap sk512 = BenchmarkDataFactory.CreateSkBitmapFromRgba(s512);
                SKBitmap sk224 = BenchmarkDataFactory.CreateSkBitmapFromRgba(i224);
                SKImage skImg224 = SKImage.FromBitmap(sk224);
                using SKData jpg = skImg224.Encode(SKEncodedImageFormat.Jpeg, 85);
                using SKData png = skImg224.Encode(SKEncodedImageFormat.Png, 100);

                morion512[i] = s512;
                skBitmaps512[i] = sk512;
                morion224[i] = i224;
                skBitmaps224[i] = sk224;
                skImages224[i] = skImg224;
                jpegCorpus[i] = jpg.ToArray();
                pngCorpus[i] = png.ToArray();
                layerDocs[i] = CreateSampleLayerDocument(i224);
            });

            Console.WriteLine($"Corpus ready (JPEG avg={jpegCorpus.Average(b => b.Length) / 1024.0:F1} KB, PNG avg={pngCorpus.Average(b => b.Length) / 1024.0:F1} KB). Warming up...");

            var hwOpt = new CodecOptions(HardwareCodecMode.HardwareOnly);
            bool hasHwJpeg = ImageCodec.TryDecode(jpegCorpus[0], in hwOpt, out _, out CodecExecutionInfo hjInfo, out _) && hjInfo.UsedHardware;
            bool hasHwPng = ImageCodec.TryDecode(pngCorpus[0], in hwOpt, out _, out CodecExecutionInfo hpInfo, out _) && hpInfo.UsedHardware;

            // Warmup JIT & pools
            var info224 = new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            byte[] warmBuf = new byte[Width * Height * 4];
            using (var _ = skBitmaps512[0].Resize(info224, new SKSamplingOptions(SKFilterMode.Linear))) { }
            _ = ImageResizer.Resize(morion512[0], Width, Height, SamplingOptions.Bilinear);
            ImageResizer.ResizeInto(morion512[0], warmBuf, Width, Height, SamplingOptions.Bilinear, out _);
            ImageResizer.ResizeInto(morion512[0], warmBuf, Width, Height, SamplingOptions.CatmullRom, out _);
            using (var _ = SKBitmap.Decode(jpegCorpus[0])) { }
            _ = ImageCodec.TryDecodeInto(jpegCorpus[0], warmBuf, out _, out _, out _, out _);
            using (var _ = SKBitmap.Decode(pngCorpus[0])) { }
            _ = ImageCodec.TryDecodeInto(pngCorpus[0], warmBuf, out _, out _, out _, out _);
            _ = ImageCodec.EncodePng(morion224[0], in swOpt, out _);
            using (SKData _ = skImages224[0].Encode(SKEncodedImageFormat.Png, 100)) { }
            using (var surf = GraphicsSurface.CreateSoftware(Width, Height))
            {
                for (int w = 0; w < 256; w++) RenderMorionCanvasFrame(surf, w);
            }
            using (var skSurf = SKSurface.Create(info224))
            {
                for (int w = 0; w < 256; w++) RenderSkiaCanvasFrame(skSurf, w);
            }
            _ = layerDocs[0].Composite();
            layerDocs[0].CompositeInto(warmBuf, out _);

            var rows = new List<MetricRow>();

            // 1. Resize 512x512 -> 224x224 (Bilinear & CatmullRom)
            rows.Add(Measure("Resize 512→224 Bilinear", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                long sum = 0;
                var samp = new SKSamplingOptions(SKFilterMode.Linear);
                for (int i = 0; i < ImageCount; i++)
                {
                    using SKBitmap? r = skBitmaps512[i & 63].Resize(info224, samp);
                    sum += r?.Width ?? 0;
                }
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 Bilinear", "Seq 1T: Morion SW", false, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                    sum += ImageResizer.Resize(morion512[i & 63], Width, Height, SamplingOptions.Bilinear).Width;
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 Bilinear", "Seq 1T: Morion SW (ResizeInto Zero-GC)", false, () =>
            {
                byte[] dst = new byte[Width * Height * 4];
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    ImageResizer.ResizeInto(morion512[i & 63], dst, Width, Height, SamplingOptions.Bilinear, out _);
                    sum += dst[0];
                }
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 Bilinear", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                var samp = new SKSamplingOptions(SKFilterMode.Linear);
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                {
                    using SKBitmap? r = skBitmaps512[i & 63].Resize(info224, samp);
                    return local + (r?.Width ?? 0);
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("Resize 512→224 Bilinear", "Par All: Morion SW", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                    local + ImageResizer.Resize(morion512[i & 63], Width, Height, SamplingOptions.Bilinear).Width,
                    local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("Resize 512→224 Bilinear", "Par All: Morion SW (ResizeInto Zero-GC)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount,
                    () => (Buf: new byte[Width * Height * 4], Sum: 0L),
                    (i, state, local) =>
                    {
                        ImageResizer.ResizeInto(morion512[i & 63], local.Buf, Width, Height, SamplingOptions.Bilinear, out _);
                        local.Sum += local.Buf[0];
                        return local;
                    },
                    local => Interlocked.Add(ref total, local.Sum));
                return total;
            }));

            rows.Add(Measure("Resize 512→224 CatmullRom", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                long sum = 0;
                var samp = new SKSamplingOptions(SKCubicResampler.CatmullRom);
                for (int i = 0; i < ImageCount; i++)
                {
                    using SKBitmap? r = skBitmaps512[i & 63].Resize(info224, samp);
                    sum += r?.Width ?? 0;
                }
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 CatmullRom", "Seq 1T: Morion SW", false, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                    sum += ImageResizer.Resize(morion512[i & 63], Width, Height, SamplingOptions.CatmullRom).Width;
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 CatmullRom", "Seq 1T: Morion SW (ResizeInto Zero-GC)", false, () =>
            {
                byte[] dst = new byte[Width * Height * 4];
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    ImageResizer.ResizeInto(morion512[i & 63], dst, Width, Height, SamplingOptions.CatmullRom, out _);
                    sum += dst[0];
                }
                return sum;
            }));
            rows.Add(Measure("Resize 512→224 CatmullRom", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                var samp = new SKSamplingOptions(SKCubicResampler.CatmullRom);
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                {
                    using SKBitmap? r = skBitmaps512[i & 63].Resize(info224, samp);
                    return local + (r?.Width ?? 0);
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("Resize 512→224 CatmullRom", "Par All: Morion SW", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                    local + ImageResizer.Resize(morion512[i & 63], Width, Height, SamplingOptions.CatmullRom).Width,
                    local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("Resize 512→224 CatmullRom", "Par All: Morion SW (ResizeInto Zero-GC)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount,
                    () => (Buf: new byte[Width * Height * 4], Sum: 0L),
                    (i, state, local) =>
                    {
                        ImageResizer.ResizeInto(morion512[i & 63], local.Buf, Width, Height, SamplingOptions.CatmullRom, out _);
                        local.Sum += local.Buf[0];
                        return local;
                    },
                    local => Interlocked.Add(ref total, local.Sum));
                return total;
            }));

            // 2. JPEG Decode 224x224
            rows.Add(Measure("JPEG Decode 224×224", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    using SKBitmap bmp = SKBitmap.Decode(jpegCorpus[i & 63]);
                    sum += bmp.Width;
                }
                return sum;
            }));
            rows.Add(Measure("JPEG Decode 224×224", "Seq 1T: Morion SW (TryDecode)", false, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    if (ImageCodec.TryDecode(jpegCorpus[i & 63], in swOpt, out RgbaImage? img, out _, out _))
                        sum += img.Width;
                }
                return sum;
            }));
            rows.Add(Measure("JPEG Decode 224×224", "Seq 1T: Morion SW (TryDecodeInto)", false, () =>
            {
                byte[] dst = new byte[Width * Height * 4];
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    if (ImageCodec.TryDecodeInto(jpegCorpus[i & 63], dst, out int dw, out _, out _, out _))
                        sum += dw;
                }
                return sum;
            }));
            if (hasHwJpeg)
            {
                rows.Add(Measure("JPEG Decode 224×224", "Seq 1T: Morion HwWic", false, () =>
                {
                    long sum = 0;
                    for (int i = 0; i < ImageCount; i++)
                    {
                        if (ImageCodec.TryDecode(jpegCorpus[i & 63], in hwOpt, out RgbaImage? img, out _, out _))
                            sum += img.Width;
                    }
                    return sum;
                }));
            }
            rows.Add(Measure("JPEG Decode 224×224", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                {
                    using SKBitmap bmp = SKBitmap.Decode(jpegCorpus[i & 63]);
                    return local + bmp.Width;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("JPEG Decode 224×224", "Par All: Morion SW (TryDecodeInto)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => (Buf: new byte[Width * Height * 4], Sum: 0L), (i, state, local) =>
                {
                    if (ImageCodec.TryDecodeInto(jpegCorpus[i & 63], local.Buf, out int dw, out _, out _, out _))
                        local.Sum += dw;
                    return local;
                }, local => Interlocked.Add(ref total, local.Sum));
                return total;
            }));

            // 3. PNG Encode & Decode 224x224
            rows.Add(Measure("PNG Encode 224×224", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    using SKData d = skImages224[i & 63].Encode(SKEncodedImageFormat.Png, 100);
                    sum += d.Size;
                }
                return sum;
            }));
            rows.Add(Measure("PNG Encode 224×224", "Seq 1T: Morion SW", false, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                    sum += ImageCodec.EncodePng(morion224[i & 63], in swOpt, out _).Length;
                return sum;
            }));
            rows.Add(Measure("PNG Encode 224×224", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                {
                    using SKData d = skImages224[i & 63].Encode(SKEncodedImageFormat.Png, 100);
                    return local + d.Size;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("PNG Encode 224×224", "Par All: Morion SW", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, state, local) =>
                    local + ImageCodec.EncodePng(morion224[i & 63], in swOpt, out _).Length,
                    local => Interlocked.Add(ref total, local));
                return total;
            }));

            rows.Add(Measure("PNG Decode 224×224", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    using SKBitmap bmp = SKBitmap.Decode(pngCorpus[i & 63]);
                    sum += bmp.Width;
                }
                return sum;
            }));
            rows.Add(Measure("PNG Decode 224×224", "Seq 1T: Morion SW (TryDecodeInto)", false, () =>
            {
                byte[] dst = new byte[Width * Height * 4];
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    if (ImageCodec.TryDecodeInto(pngCorpus[i & 63], dst, out int dw, out _, out _, out _))
                        sum += dw;
                }
                return sum;
            }));
            if (hasHwPng)
            {
                rows.Add(Measure("PNG Decode 224×224", "Seq 1T: Morion HwWic", false, () =>
                {
                    long sum = 0;
                    for (int i = 0; i < ImageCount; i++)
                    {
                        if (ImageCodec.TryDecode(pngCorpus[i & 63], in hwOpt, out RgbaImage? img, out _, out _))
                            sum += img.Width;
                    }
                    return sum;
                }));
            }
            rows.Add(Measure("PNG Decode 224×224", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                {
                    using SKBitmap bmp = SKBitmap.Decode(pngCorpus[i & 63]);
                    return local + bmp.Width;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("PNG Decode 224×224", "Par All: Morion SW (TryDecodeInto)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => (Buf: new byte[Width * Height * 4], Sum: 0L), (i, state, local) =>
                {
                    if (ImageCodec.TryDecodeInto(pngCorpus[i & 63], local.Buf, out int dw, out _, out _, out _))
                        local.Sum += dw;
                    return local;
                }, local => Interlocked.Add(ref total, local.Sum));
                return total;
            }));

            // 4. 2D Canvas Render 224x224 (symmetric 3-stage warmup matching BenchmarkDotNet Jitting+Tier-1 PGO settle)
            using (var warmSk = SKSurface.Create(info224))
            using (var warmMo = GraphicsSurface.CreateSoftware(Width, Height))
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    for (int w = 0; w < 2000; w++) RenderSkiaCanvasFrame(warmSk, w);
                    for (int w = 0; w < 2000; w++) RenderMorionCanvasFrame(warmMo, w);
                    Thread.Sleep(150);
                }
            }
            rows.Add(Measure("Canvas 2D Render 224×224", "Seq 1T: SkiaSharp CPU", true, () =>
            {
                using var skSurf = SKSurface.Create(info224);
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    RenderSkiaCanvasFrame(skSurf, i);
                    sum += 1;
                }
                return sum;
            }));
            rows.Add(Measure("Canvas 2D Render 224×224", "Seq 1T: Morion SW (Draw+Save/Restore)", false, () =>
            {
                using var surf = GraphicsSurface.CreateSoftware(Width, Height);
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    RenderMorionCanvasFrame(surf, i);
                    sum += 1;
                }
                return sum;
            }));
            rows.Add(Measure("Canvas 2D Render 224×224", "Par All: SkiaSharp CPU", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount,
                    () => (Surf: SKSurface.Create(info224), Sum: 0L),
                    (i, _, local) => { RenderSkiaCanvasFrame(local.Surf, i); local.Sum++; return local; },
                    local => { local.Surf.Dispose(); Interlocked.Add(ref total, local.Sum); });
                return total;
            }));
            rows.Add(Measure("Canvas 2D Render 224×224", "Par All: Morion SW (Draw+Save/Restore)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount,
                    () => (Surf: GraphicsSurface.CreateSoftware(Width, Height), Sum: 0L),
                    (i, _, local) => { RenderMorionCanvasFrame(local.Surf, i); local.Sum++; return local; },
                    local => { local.Surf.Dispose(); Interlocked.Add(ref total, local.Sum); });
                return total;
            }));

            // 5. Non-Destructive Multi-Layer Composite 224x224
            rows.Add(Measure("Multi-Layer Composite 224×224", "Seq 1T: Morion Layers (4 layers+mask+adj)", true, () =>
            {
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                    sum += layerDocs[i & 63].Composite().Width;
                return sum;
            }));
            rows.Add(Measure("Multi-Layer Composite 224×224", "Seq 1T: Morion Layers (CompositeInto Zero-GC)", false, () =>
            {
                byte[] dst = new byte[Width * Height * 4];
                long sum = 0;
                for (int i = 0; i < ImageCount; i++)
                {
                    layerDocs[i & 63].CompositeInto(dst, out _);
                    sum += dst[0];
                }
                return sum;
            }));
            rows.Add(Measure("Multi-Layer Composite 224×224", "Par All: Morion Layers (4 layers+mask+adj)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount, () => 0L, (i, _, local) =>
                    local + layerDocs[i & 63].Composite().Width,
                    local => Interlocked.Add(ref total, local));
                return total;
            }));
            rows.Add(Measure("Multi-Layer Composite 224×224", "Par All: Morion Layers (CompositeInto Zero-GC)", false, () =>
            {
                long total = 0;
                Parallel.For(0, ImageCount,
                    () => (Buf: new byte[Width * Height * 4], Sum: 0L),
                    (i, state, local) =>
                    {
                        layerDocs[i & 63].CompositeInto(local.Buf, out _);
                        local.Sum += local.Buf[0];
                        return local;
                    },
                    local => Interlocked.Add(ref total, local.Sum));
                return total;
            }));

            string report = FormatReport(rows, logicalCores);
            Console.WriteLine();
            Console.WriteLine(report);

            string outPath = ResolveReportPath();
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, report, Encoding.UTF8);
            Console.WriteLine($"Report saved: {outPath}");
            return 0;
        }
        finally
        {
            for (int i = 0; i < CorpusPoolSize; i++)
            {
                skImages224[i]?.Dispose();
                skBitmaps224[i]?.Dispose();
                skBitmaps512[i]?.Dispose();
            }
        }
    }

    private static void RenderMorionCanvasFrame(GraphicsSurface surface, int frameIdx)
    {
        float cx = 48f + ((frameIdx * 7) % 128);
        float cy = 48f + ((frameIdx * 5) % 128);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Rgb(14, 18, 28));
            int saved = canvas.Save();
            canvas.Translate(cx, cy);
            canvas.RotateDegrees((frameIdx * 9) % 360);
            canvas.FillRoundRect(new RectF(-36f, -24f, 72f, 48f), 10f, Color.Rgb(14, 165, 233));
            canvas.FillCircle(0f, 0f, 16f, Color.Rgba(248, 250, 252, 220));
            canvas.RestoreToCount(saved);
        });
    }

    private static void RenderSkiaCanvasFrame(SKSurface surface, int frameIdx)
    {
        float cx = 48f + ((frameIdx * 7) % 128);
        float cy = 48f + ((frameIdx * 5) % 128);
        SKCanvas c = surface.Canvas;
        c.Clear(new SKColor(14, 18, 28));
        int saved = c.Save();
        c.Translate(cx, cy);
        c.RotateDegrees((frameIdx * 9) % 360);
        using var fillA = new SKPaint { Color = new SKColor(14, 165, 233), IsAntialias = true };
        using var fillB = new SKPaint { Color = new SKColor(248, 250, 252, 220), IsAntialias = true };
        c.DrawRoundRect(new SKRect(-36f, -24f, 36f, 24f), 10f, 10f, fillA);
        c.DrawCircle(0f, 0f, 16f, fillB);
        c.RestoreToCount(saved);
    }

    private static LayeredDocument CreateSampleLayerDocument(RgbaImage baseImg)
    {
        var doc = new LayeredDocument(Width, Height, Color.Rgb(16, 20, 30));
        RasterLayer baseLayer = doc.AddRasterLayer("Base");
        baseLayer.CopyFrom(baseImg);

        FillLayer tint = doc.AddFillLayer(Color.Rgba(56, 189, 248, 96), "Clipped Tint");
        tint.ClipToBelow = true;
        tint.BlendMode = BlendMode.Screen;

        byte[] maskBytes = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            byte ma = (byte)((y * 255) / (Height - 1));
            int row = y * Width * 4;
            for (int x = 0; x < Width; x++) maskBytes[row + (x * 4) + 3] = ma;
        }
        tint.Mask = new LayerMask { RasterMask = new RgbaImage(Width, Height, maskBytes, true), Mode = LayerMaskMode.Alpha };

        doc.AddAdjustmentLayer(LayerAdjustment.CreateBrightnessContrast(0.05f, 0.1f), "Tone Adj");
        return doc;
    }

    private static MetricRow Measure(string group, string scenario, bool isBaseline, Func<long> action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Process proc = Process.GetCurrentProcess();
        int g0b = GC.CollectionCount(0), g1b = GC.CollectionCount(1), g2b = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        TimeSpan cpuBefore = proc.TotalProcessorTime;
        long t0 = Stopwatch.GetTimestamp();

        _ = action();

        long t1 = Stopwatch.GetTimestamp();
        proc.Refresh();
        double wallMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        double cpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        long allocBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(true) - allocBefore);
        int g0 = GC.CollectionCount(0) - g0b;
        int g1 = GC.CollectionCount(1) - g1b;
        int g2 = GC.CollectionCount(2) - g2b;

        Console.WriteLine($"  [{group}] {scenario,-42} | {wallMs,8:F1} ms | {ImageCount / Math.Max(0.001, wallMs / 1000.0),9:F0} img/s | Alloc={allocBytes / (1024.0 * 1024.0),7:F1} MB");
        return new MetricRow(group, scenario, wallMs, cpuMs, allocBytes, g0, g1, g2, isBaseline);
    }

    private static string FormatReport(List<MetricRow> rows, int logicalCores)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Batch {Width}×{Height} × {ImageCount:N0} Images Benchmark Report");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Date: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | Logical cores: `{logicalCores}` | Runtime: `{RuntimeInformation.FrameworkDescription}` ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Image count: `{ImageCount:N0}` | Corpus pool: `{CorpusPoolSize}` distinct images | Raw frame: `{Width * Height * 4 / 1024.0:F1} KB`");
        sb.AppendLine();
        sb.AppendLine("| Workload | Scenario | Total Time (ms) | ms/img | Throughput (img/s) | Speedup vs Baseline | CPU Time (ms) | Active Cores | Alloc (MB) | GC (0/1/2) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");

        var baselines = rows.Where(r => r.IsBaseline).ToDictionary(r => r.Group, r => r.WallMs);
        foreach (MetricRow r in rows)
        {
            double baseMs = baselines.GetValueOrDefault(r.Group, r.WallMs);
            double msPerImg = r.WallMs / ImageCount;
            double ips = ImageCount / Math.Max(0.001, r.WallMs / 1000.0);
            double speedup = baseMs / Math.Max(0.001, r.WallMs);
            double activeCores = r.CpuMs / Math.Max(0.001, r.WallMs);
            double allocMb = r.AllocBytes / (1024.0 * 1024.0);
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {r.Group} | {r.Scenario} | {r.WallMs:F1} | {msPerImg:F4} | {ips:F0} | {speedup:F2}× | {r.CpuMs:F1} | {activeCores:F2} | {allocMb:F1} | {r.Gen0}/{r.Gen1}/{r.Gen2} |");
        }
        return sb.ToString();
    }

    private static RgbaImage CreateSceneImage(int width, int height, int seed)
    {
        byte[] rgba = new byte[width * height * 4];
        float invW = 1f / Math.Max(1, width - 1);
        float invH = 1f / Math.Max(1, height - 1);
        float ph = seed * 0.31f;
        float cx = 0.25f + (0.5f * ((seed * 17 % 100) / 100f));
        float cy = 0.25f + (0.5f * ((seed * 29 % 100) / 100f));
        for (int y = 0; y < height; y++)
        {
            float v = y * invH;
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                float u = x * invW;
                float dx = u - cx, dy = v - cy;
                float d = MathF.Sqrt((dx * dx) + (dy * dy));
                float r = (u * 0.7f) + (0.3f * MathF.Sin((v * 10f) + ph));
                float g = (v * 0.7f) + (0.3f * MathF.Cos((u * 12f) + ph));
                float b = 0.35f + (0.55f * MathF.Cos((d * 16f) + ph));
                if (d < 0.18f) { r = 0.95f; g = 0.72f; b = 0.2f; }
                int o = row + (x * 4);
                rgba[o] = (byte)Math.Clamp(r * 255f, 0f, 255f);
                rgba[o + 1] = (byte)Math.Clamp(g * 255f, 0f, 255f);
                rgba[o + 2] = (byte)Math.Clamp(b * 255f, 0f, 255f);
                rgba[o + 3] = 255;
            }
        }
        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
    }

    private static string ResolveReportPath()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MorionGraphics.sln")))
                return Path.Combine(dir.FullName, "artifacts", "benchmarks", "results", "Batch224x10000-report.md");
            dir = dir.Parent;
        }
        return Path.Combine(Environment.CurrentDirectory, "artifacts", "benchmarks", "results", "Batch224x10000-report.md");
    }
}
