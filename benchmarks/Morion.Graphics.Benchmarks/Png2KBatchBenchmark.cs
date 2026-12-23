using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 2K (2560×1440) 連續 50 張影像 PNG 編解碼基準測試：
/// 同步量測 Wall-Clock 時間、吞吐量、Process CPU Time、平均系統 CPU 使用率、平均活躍核心數、輸出檔案大小與託管配置。
/// </summary>
internal static class Png2KBatchBenchmark
{
    private const int Width = 2560;
    private const int Height = 1440;
    private const int FrameCount = 50;

    private readonly record struct MetricRow(
        string Scenario,
        double WallMs,
        double CpuMs,
        double AvgBytes,
        double AllocBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        bool IsEncode,
        bool IsBaseline);

    /// <summary>供 <c>--verify</c> 快速驗證 2K 批次產生器與對等壓縮設定之無損往返。</summary>
    public static void VerifyQuick()
    {
        HardwareAccelerationBootstrap.Register();
        const int w = 256, h = 144;
        RgbaImage img0 = CreateFrameImage(w, h, 0);
        RgbaImage img1 = CreateFrameImage(w, h, 1);
        using SKBitmap skBmp0 = BenchmarkDataFactory.CreateSkBitmapFromRgba(img0);
        using SKImage skImg0 = SKImage.FromBitmap(skBmp0);
        using SKData skPng0 = skImg0.Encode(SKEncodedImageFormat.Png, 100);
        var swAuto = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var sw1T = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 1);

        byte[] moAuto = ImageCodec.EncodePng(img0, in swAuto, out _);
        byte[] mo1T = ImageCodec.EncodePng(img1, in sw1T, out _);
        if (!ImageCodec.TryDecode(moAuto, in swAuto, out RgbaImage? dec0, out _, out string? e0) ||
            !dec0.RgbaPixels.AsSpan().SequenceEqual(img0.RgbaPixels))
        {
            throw new InvalidOperationException($"Png2KBatchBenchmark VerifyQuick failed (auto): {e0}");
        }
        if (!ImageCodec.TryDecode(mo1T, in swAuto, out RgbaImage? dec1, out _, out string? e1) ||
            !dec1.RgbaPixels.AsSpan().SequenceEqual(img1.RgbaPixels))
        {
            throw new InvalidOperationException($"Png2KBatchBenchmark VerifyQuick failed (1T): {e1}");
        }
        if (!ImageCodec.TryDecode(skPng0.ToArray(), in swAuto, out RgbaImage? decSk, out _, out string? eSk) ||
            decSk.Width != w || decSk.Height != h)
        {
            throw new InvalidOperationException($"Png2KBatchBenchmark VerifyQuick failed (sk->mo): {eSk}");
        }
    }

    public static int Run2K50Frames()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;
        int logicalCores = Environment.ProcessorCount;

        Console.WriteLine($"=== PNG 2K ({Width}x{Height}) Continuous {FrameCount}-Frame Benchmark ===");
        Console.WriteLine($"Logical Cores: {logicalCores}, Raw Frame Size: {Width * Height * 4 / (1024.0 * 1024.0):F2} MB, Total Raw: {(long)Width * Height * 4 * FrameCount / (1024.0 * 1024.0):F1} MB");
        Console.WriteLine("Generating 50 distinct 2K scenes + SkiaSharp reference PNG corpus...");

        var morionFrames = new RgbaImage[FrameCount];
        var skBitmaps = new SKBitmap[FrameCount];
        var skImages = new SKImage[FrameCount];
        var skPngCorpus = new byte[FrameCount][];

        try
        {
            Parallel.For(0, FrameCount, i =>
            {
                RgbaImage img = CreateFrameImage(Width, Height, i);
                SKBitmap bmp = BenchmarkDataFactory.CreateSkBitmapFromRgba(img);
                SKImage skImg = SKImage.FromBitmap(bmp);
                using SKData encoded = skImg.Encode(SKEncodedImageFormat.Png, 100);
                morionFrames[i] = img;
                skBitmaps[i] = bmp;
                skImages[i] = skImg;
                skPngCorpus[i] = encoded.ToArray();
            });

            double corpusAvgKb = skPngCorpus.Average(b => b.Length) / 1024.0;
            Console.WriteLine($"Corpus ready (SkiaSharp PNG avg = {corpusAvgKb:F1} KB/img, total = {corpusAvgKb * FrameCount / 1024.0:F2} MB). Warming up...");

            var swDefault = new CodecOptions(HardwareCodecMode.SoftwareOnly);
            var swOptInParallel = new CodecOptions(HardwareCodecMode.SoftwareOnly, PngMaxDegreeOfParallelism: 0);
            var hwDefault = new CodecOptions(HardwareCodecMode.HardwareOnly);
            var swFastest = new CodecOptions(
                HardwareCodecMode.SoftwareOnly,
                PngAdaptiveFilter: false,
                PngCompressionLevel: CompressionLevel.Fastest,
                PngMaxDegreeOfParallelism: 0);

            // Warmup all paths once on frame 0
            using (SKData _ = skImages[0].Encode(SKEncodedImageFormat.Png, 100)) { }
            _ = ImageCodec.EncodePng(morionFrames[0], in swDefault, out _);
            _ = ImageCodec.EncodePng(morionFrames[0], in swOptInParallel, out _);
            _ = ImageCodec.EncodePng(morionFrames[0], in swFastest, out _);
            _ = ImageCodec.EncodePng(morionFrames[0], in hwDefault, out CodecExecutionInfo hwEncInfo);
            bool hasHw = hwEncInfo.UsedHardware;
            using (SKBitmap _ = SKBitmap.Decode(skPngCorpus[0])) { }
            _ = ImageCodec.TryDecode(skPngCorpus[0], in swDefault, out _, out _, out _);
            byte[] warmReusable = new byte[Width * Height * 4];
            _ = ImageCodec.TryDecodeInto(skPngCorpus[0], warmReusable, out _, out _, out _, out _);
            if (hasHw) _ = ImageCodec.TryDecode(skPngCorpus[0], in hwDefault, out _, out _, out _);

            var rows = new List<MetricRow>();

            // --- ENCODE SEQUENTIAL ---
            rows.Add(Measure("Enc Seq: SkiaSharp CPU (libpng L6+5F)", true, true, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                {
                    using SKData d = skImages[i].Encode(SKEncodedImageFormat.Png, 100);
                    total += d.Size;
                }
                return total;
            }));

            rows.Add(Measure("Enc Seq: Morion SW (Opt+5F, Opt-In Par)", true, false, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                    total += ImageCodec.EncodePng(morionFrames[i], in swOptInParallel, out _).Length;
                return total;
            }));

            rows.Add(Measure("Enc Seq: Morion SW (Default Opt+5F, 1T)", true, false, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                    total += ImageCodec.EncodePng(morionFrames[i], in swDefault, out _).Length;
                return total;
            }));

            if (hasHw)
            {
                rows.Add(Measure("Enc Seq: Morion HwWic", true, false, () =>
                {
                    long total = 0;
                    for (int i = 0; i < FrameCount; i++)
                        total += ImageCodec.EncodePng(morionFrames[i], in hwDefault, out _).Length;
                    return total;
                }));
            }

            rows.Add(Measure("Enc Seq: Morion SW (Fastest ref, Par)", true, false, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                    total += ImageCodec.EncodePng(morionFrames[i], in swFastest, out _).Length;
                return total;
            }));

            // --- ENCODE BATCH PARALLEL ---
            rows.Add(Measure("Enc Par: SkiaSharp CPU (Parallel.For)", true, false, () =>
            {
                long total = 0;
                Parallel.For(0, FrameCount, () => 0L, (i, _, local) =>
                {
                    using SKData d = skImages[i].Encode(SKEncodedImageFormat.Png, 100);
                    return local + d.Size;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));

            rows.Add(Measure("Enc Par: Morion SW (Parallel.For, Default 1T)", true, false, () =>
            {
                long total = 0;
                Parallel.For(0, FrameCount, () => 0L, (i, state, local) =>
                    local + ImageCodec.EncodePng(morionFrames[i], in swDefault, out _).Length,
                    local => Interlocked.Add(ref total, local));
                return total;
            }));

            // --- DECODE SEQUENTIAL ---
            rows.Add(Measure("Dec Seq: SkiaSharp CPU (SKBitmap.Decode)", false, true, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                {
                    using SKBitmap bmp = SKBitmap.Decode(skPngCorpus[i]);
                    total += skPngCorpus[i].Length;
                }
                return total;
            }));

            rows.Add(Measure("Dec Seq: Morion SW (TryDecode)", false, false, () =>
            {
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                {
                    if (!ImageCodec.TryDecode(skPngCorpus[i], in swDefault, out RgbaImage? img, out _, out _))
                        throw new InvalidOperationException($"Morion SW decode failed at frame {i}");
                    total += skPngCorpus[i].Length + (img.Width - Width);
                }
                return total;
            }));

            rows.Add(Measure("Dec Seq: Morion SW (Zero-LOH TryDecodeInto)", false, false, () =>
            {
                byte[] reusable = new byte[Width * Height * 4];
                long total = 0;
                for (int i = 0; i < FrameCount; i++)
                {
                    if (!ImageCodec.TryDecodeInto(skPngCorpus[i], reusable, out int dw, out _, out _, out _))
                        throw new InvalidOperationException($"Morion SW TryDecodeInto failed at frame {i}");
                    total += skPngCorpus[i].Length + (dw - Width);
                }
                return total;
            }));

            if (hasHw)
            {
                rows.Add(Measure("Dec Seq: Morion HwWic", false, false, () =>
                {
                    long total = 0;
                    for (int i = 0; i < FrameCount; i++)
                    {
                        if (!ImageCodec.TryDecode(skPngCorpus[i], in hwDefault, out _, out _, out _))
                            throw new InvalidOperationException($"Morion HwWic decode failed at frame {i}");
                        total += skPngCorpus[i].Length;
                    }
                    return total;
                }));
            }

            // --- DECODE BATCH PARALLEL ---
            rows.Add(Measure("Dec Par: SkiaSharp CPU (Parallel.For)", false, false, () =>
            {
                long total = 0;
                Parallel.For(0, FrameCount, () => 0L, (i, state, local) =>
                {
                    using SKBitmap bmp = SKBitmap.Decode(skPngCorpus[i]);
                    return local + skPngCorpus[i].Length;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));

            rows.Add(Measure("Dec Par: Morion SW (Parallel.For, Default 1T)", false, false, () =>
            {
                long total = 0;
                Parallel.For(0, FrameCount, () => 0L, (i, state, local) =>
                {
                    if (!ImageCodec.TryDecode(skPngCorpus[i], in swDefault, out _, out _, out _))
                        throw new InvalidOperationException($"Morion SW parallel decode failed at frame {i}");
                    return local + skPngCorpus[i].Length;
                }, local => Interlocked.Add(ref total, local));
                return total;
            }));

            rows.Add(Measure("Dec Par: Morion SW (Par, Default + TryDecodeInto)", false, false, () =>
            {
                long total = 0;
                Parallel.For(0, FrameCount, () => (Buf: new byte[Width * Height * 4], Sum: 0L), (i, state, local) =>
                {
                    if (!ImageCodec.TryDecodeInto(skPngCorpus[i], local.Buf, out int dw, out _, out _, out _))
                        throw new InvalidOperationException($"Morion SW parallel TryDecodeInto failed at frame {i}");
                    local.Sum += skPngCorpus[i].Length + (dw - Width);
                    return local;
                }, local => Interlocked.Add(ref total, local.Sum));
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
            for (int i = 0; i < FrameCount; i++)
            {
                skImages[i]?.Dispose();
                skBitmaps[i]?.Dispose();
            }
        }
    }

    private static MetricRow Measure(string scenario, bool isEncode, bool isBaseline, Func<long> action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Process proc = Process.GetCurrentProcess();
        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        TimeSpan cpuBefore = proc.TotalProcessorTime;
        long t0 = Stopwatch.GetTimestamp();

        long totalBytes = action();

        long t1 = Stopwatch.GetTimestamp();
        proc.Refresh();
        TimeSpan cpuAfter = proc.TotalProcessorTime;
        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0) - g0Before;
        int g1 = GC.CollectionCount(1) - g1Before;
        int g2 = GC.CollectionCount(2) - g2Before;

        double wallMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        double cpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
        Console.WriteLine($"  Done: {scenario,-44} | Wall={wallMs,8:F1} ms | CPU={cpuMs,8:F1} ms | Avg={(totalBytes / (double)FrameCount) / 1024.0,7:F1} KB");

        return new MetricRow(
            scenario,
            wallMs,
            cpuMs,
            totalBytes / (double)FrameCount,
            Math.Max(0, allocAfter - allocBefore),
            g0, g1, g2,
            isEncode,
            isBaseline);
    }

    private static string FormatReport(List<MetricRow> rows, int logicalCores)
    {
        MetricRow encBase = rows.First(r => r.IsEncode && r.IsBaseline);
        MetricRow decBase = rows.First(r => !r.IsEncode && r.IsBaseline);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# PNG 2K ({Width}×{Height}) Continuous {FrameCount}-Frame Benchmark");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Logical cores: `{logicalCores}` | Raw frame: `{Width * Height * 4 / (1024.0 * 1024.0):F2} MB` | Total raw (50 frames): `{(long)Width * Height * 4 * FrameCount / (1024.0 * 1024.0):F1} MB`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Runtime: `{RuntimeInformation.FrameworkDescription}` ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Wall Time (ms) | ms/img | Throughput (img/s) | Speedup | CPU Time (ms) | CPU Eff vs Skia | Avg CPU % | Active Cores | Avg Size (KB) | Size Ratio | Alloc (MB) | GC (0/1/2) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (MetricRow r in rows)
        {
            MetricRow baseRow = r.IsEncode ? encBase : decBase;
            double msPerImg = r.WallMs / FrameCount;
            double imgPerSec = FrameCount / Math.Max(0.001, r.WallMs / 1000.0);
            double speedup = baseRow.WallMs / Math.Max(0.001, r.WallMs);
            double cpuEff = baseRow.CpuMs / Math.Max(0.001, r.CpuMs);
            double avgCpuPct = (r.CpuMs / Math.Max(0.001, r.WallMs * logicalCores)) * 100.0;
            double activeCores = r.CpuMs / Math.Max(0.001, r.WallMs);
            double avgKb = r.AvgBytes / 1024.0;
            double sizeRatio = r.AvgBytes / Math.Max(1.0, baseRow.AvgBytes);
            double allocMb = r.AllocBytes / (1024.0 * 1024.0);

            sb.AppendLine(CultureInfo.InvariantCulture, $"| {r.Scenario} | {r.WallMs:F1} | {msPerImg:F2} | {imgPerSec:F2} | {speedup:F2}× | {r.CpuMs:F1} | {cpuEff:F2}× | {avgCpuPct:F1}% | {activeCores:F2} | {avgKb:F1} | {sizeRatio:F3}× | {allocMb:F1} | {r.Gen0}/{r.Gen1}/{r.Gen2} |");
        }

        return sb.ToString();
    }

    private static RgbaImage CreateFrameImage(int width, int height, int frameIndex)
    {
        byte[] rgba = new byte[width * height * 4];
        float invW = 1f / Math.Max(1, width - 1);
        float invH = 1f / Math.Max(1, height - 1);
        float phase = frameIndex * 0.27f;
        float cx = 0.35f + (0.30f * (0.5f + (0.5f * MathF.Sin(frameIndex * 0.19f))));
        float cy = 0.35f + (0.30f * (0.5f + (0.5f * MathF.Cos(frameIndex * 0.23f))));
        float shiftR = (frameIndex % 7) * 0.03f;
        float shiftG = (frameIndex % 5) * 0.04f;
        float shiftB = (frameIndex % 9) * 0.025f;
        int gridShiftX = (frameIndex * 3) & 31;
        int gridShiftY = (frameIndex * 5) & 31;

        for (int y = 0; y < height; y++)
        {
            float v = y * invH;
            float dy = v - cy;
            float dy2 = dy * dy;
            int row = y * width * 4;
            bool gridY = ((y + gridShiftY) & 31) < 2;

            for (int x = 0; x < width; x++)
            {
                float u = x * invW;
                float wave = 0.5f + (0.5f * MathF.Sin((u * 18f) + (v * 12f) + phase));
                float dx = u - cx;
                float dist = MathF.Sqrt((dx * dx) + dy2);

                float r = (u * (0.68f + shiftR)) + (wave * 0.24f);
                float g = (v * (0.64f + shiftG)) + ((1f - wave) * 0.26f);
                float b = 0.32f + shiftB + (0.42f * MathF.Cos((dist * 14f) + phase));

                if (dist is > 0.16f and < 0.28f)
                {
                    r = 0.92f - shiftR;
                    g = 0.74f + shiftG;
                    b = 0.24f + shiftB;
                }
                else if (gridY || (((x + gridShiftX) & 31) < 2))
                {
                    r *= 0.65f;
                    g *= 0.65f;
                    b = MathF.Min(1f, b + 0.18f);
                }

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
                return Path.Combine(dir.FullName, "artifacts", "benchmarks", "results", "Png2K50Frames-report.md");
            dir = dir.Parent;
        }
        return Path.Combine(Environment.CurrentDirectory, "artifacts", "benchmarks", "results", "Png2K50Frames-report.md");
    }
}
