using System;
using System.IO;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class Vp8DeblockingBenchmarks
{
    private byte[] _normalWebpData = [];
    private byte[] _simpleWebpData = [];
    private byte[] _largeWebpData = [];
    private byte[] _smallDst = [];
    private byte[] _largeDst = [];

    private readonly CodecOptions _swOnly = new(HardwareCodecMode.SoftwareOnly);

    [GlobalSetup]
    public void Setup()
    {
        string fixturesDir = FindFixturesDir();
        _normalWebpData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossy_deblock_normal.webp"));
        _simpleWebpData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossy_deblock_simple.webp"));

        RgbaImage rich = BenchmarkDataFactory.CreateRichTestImage(1024, 768);
        using SKBitmap skBitmap = BenchmarkDataFactory.CreateSkBitmapFromRgba(rich);
        using SKImage skImage = SKImage.FromBitmap(skBitmap);
        using SKData encoded = skImage.Encode(SKEncodedImageFormat.Webp, 85);
        _largeWebpData = encoded.ToArray();
        _smallDst = new byte[64 * 48 * 4];
        _largeDst = new byte[1024 * 768 * 4];

        // Sanity checks: both decoders must succeed on all three WebP inputs
        if (!ImageCodec.TryDecode(_normalWebpData, in _swOnly, out RgbaImage? nImg, out _, out string? nErr) || nImg.Width != 64)
            throw new InvalidOperationException($"Morion failed normal VP8 fixture: {nErr}");
        if (!ImageCodec.TryDecode(_simpleWebpData, in _swOnly, out RgbaImage? sImg, out _, out string? sErr) || sImg.Width != 64)
            throw new InvalidOperationException($"Morion failed simple VP8 fixture: {sErr}");
        if (!ImageCodec.TryDecode(_largeWebpData, in _swOnly, out RgbaImage? lImg, out _, out string? lErr) || lImg.Width != 1024)
            throw new InvalidOperationException($"Morion failed 1024x768 VP8 image: {lErr}");
    }

    [BenchmarkCategory("VP8_NormalDeblock_64x48")]
    [Benchmark(Baseline = true)]
    public int DecodeNormalDeblock_SkiaSharp()
    {
        using SKBitmap bmp = SKBitmap.Decode(_normalWebpData);
        return bmp.Width;
    }

    [BenchmarkCategory("VP8_NormalDeblock_64x48")]
    [Benchmark]
    public int DecodeNormalDeblock_Morion_Software() =>
        ImageCodec.TryDecodeInto(_normalWebpData, _smallDst, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("VP8_SimpleDeblock_64x48")]
    [Benchmark(Baseline = true)]
    public int DecodeSimpleDeblock_SkiaSharp()
    {
        using SKBitmap bmp = SKBitmap.Decode(_simpleWebpData);
        return bmp.Width;
    }

    [BenchmarkCategory("VP8_SimpleDeblock_64x48")]
    [Benchmark]
    public int DecodeSimpleDeblock_Morion_Software() =>
        ImageCodec.TryDecodeInto(_simpleWebpData, _smallDst, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("VP8_LossyQ85_1024x768")]
    [Benchmark(Baseline = true)]
    public int DecodeLargeVp8_SkiaSharp()
    {
        using SKBitmap bmp = SKBitmap.Decode(_largeWebpData);
        return bmp.Width;
    }

    [BenchmarkCategory("VP8_LossyQ85_1024x768")]
    [Benchmark]
    public int DecodeLargeVp8_Morion_Software() =>
        ImageCodec.TryDecodeInto(_largeWebpData, _largeDst, out int w, out _, out _, out _) ? w : 0;

    internal static string FindFixturesDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "tests", "Morion.Graphics.Tests", "Fixtures", "RealCodecs");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate tests/Morion.Graphics.Tests/Fixtures/RealCodecs.");
    }
}
