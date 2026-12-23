using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 純託管次世代影像編解碼器（AVIF/AV1、HEIF/HEVC、JPEG XL Modular/VarDCT、Adobe DNG/TIFF-EP）實測解碼與編碼基準。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class NextGenParsingBenchmarks
{
    private byte[] _avifLossyData = [];
    private byte[] _avifLosslessData = [];
    private byte[] _avif10BitData = [];
    private byte[] _heicLossyData = [];
    private byte[] _heicLosslessData = [];
    private byte[] _heic10BitData = [];
    private byte[] _jxlModularLosslessData = [];
    private byte[] _jxlVarDctLossyData = [];
    private byte[] _jxlVarDctMultiGroupData = [];
    private byte[] _dngBayerData = [];
    private byte[] _dngLinearRawDeflateData = [];
    private RgbaImage _sourceImage = null!;

    private readonly CodecOptions _swOnly = new(HardwareCodecMode.SoftwareOnly);
    private readonly CodecOptions _swLossy85 = new(HardwareCodecMode.SoftwareOnly, Quality: 85);
    private readonly CodecOptions _swLossless = new(HardwareCodecMode.SoftwareOnly, Quality: 100);

    [GlobalSetup]
    public void Setup()
    {
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();

        string fixturesDir = Vp8DeblockingBenchmarks.FindFixturesDir();
        _avifLossyData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_q60_420.avif"));
        _avifLosslessData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossless_444.avif"));
        _avif10BitData = File.ReadAllBytes(Path.Combine(fixturesDir, "Av1", "aom_10bit_420.avif"));

        _heicLossyData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_q70.heic"));
        _heicLosslessData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossless_444.heic"));
        _heic10BitData = File.ReadAllBytes(Path.Combine(fixturesDir, "Hevc", "hevc_10bit_main10.heic"));

        _jxlModularLosslessData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossless.jxl"));
        _jxlVarDctLossyData = File.ReadAllBytes(Path.Combine(fixturesDir, "real_lossy.jxl"));
        _jxlVarDctMultiGroupData = File.ReadAllBytes(Path.Combine(fixturesDir, "Jxl", "vardct_multigroup.jxl"));

        byte[] sourcePng = File.ReadAllBytes(Path.Combine(fixturesDir, "source.png"));
        if (!ImageCodec.TryDecode(sourcePng, in _swOnly, out RgbaImage? src, out _, out string? srcErr) || src is null)
            throw new InvalidOperationException($"Failed to decode source.png: {srcErr}");
        _sourceImage = src;

        _dngBayerData = NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: true, useDeflate: false);
        _dngLinearRawDeflateData = NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: false, useDeflate: true);
    }

    // --- AVIF / AV1 ---

    [BenchmarkCategory("NextGen_AVIF_Decode")]
    [Benchmark]
    public int Avif_Decode_420Q60_Morion() =>
        ImageCodec.TryDecode(_avifLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_AVIF_Decode")]
    [Benchmark]
    public int Avif_Decode_Lossless444_Morion() =>
        ImageCodec.TryDecode(_avifLosslessData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_AVIF_Decode")]
    [Benchmark]
    public int Avif_Decode_10Bit420_Morion() =>
        ImageCodec.TryDecode(_avif10BitData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_AVIF_Encode")]
    [Benchmark]
    public int Avif_Encode_LossyQ85_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Avif, in _swLossy85, out _).Length;

    [BenchmarkCategory("NextGen_AVIF_Encode")]
    [Benchmark]
    public int Avif_Encode_Lossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Avif, in _swLossless, out _).Length;

    // --- HEIF / HEVC ---

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcQ70_Morion() =>
        ImageCodec.TryDecode(_heicLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcLossless444_Morion() =>
        ImageCodec.TryDecode(_heicLosslessData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_Hevc10Bit_Morion() =>
        ImageCodec.TryDecode(_heic10BitData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_HEIF_Encode")]
    [Benchmark]
    public int Heif_Encode_HevcLossyQ85_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Heif, in _swLossy85, out _).Length;

    [BenchmarkCategory("NextGen_HEIF_Encode")]
    [Benchmark]
    public int Heif_Encode_HevcLossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Heif, in _swLossless, out _).Length;

    // --- JPEG XL (ISO/IEC 18181-1) ---

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_ModularLossless_Morion() =>
        ImageCodec.TryDecode(_jxlModularLosslessData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctLossy_Morion() =>
        ImageCodec.TryDecode(_jxlVarDctLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctMultiGroup_300x280_Morion() =>
        ImageCodec.TryDecode(_jxlVarDctMultiGroupData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_ModularLossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Jxl, in _swLossless, out _).Length;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_VarDctLossyQ85_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Jxl, in _swLossy85, out _).Length;

    // --- Adobe DNG / TIFF-EP ---

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_BayerCfa_Morion() =>
        ImageCodec.TryDecode(_dngBayerData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_LinearRawDeflate_Morion() =>
        ImageCodec.TryDecode(_dngLinearRawDeflateData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_Pixmap16Bit_Morion() =>
        ImageCodec.TryDecodePixmap(_dngBayerData, in _swOnly, out Pixmap? pm, out _, out _) ? pm.Width : 0;

    [BenchmarkCategory("NextGen_DNG_Encode")]
    [Benchmark]
    public int Dng_Encode_BayerCfa_Morion() =>
        NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: true, useDeflate: false).Length;

    [BenchmarkCategory("NextGen_DNG_Encode")]
    [Benchmark]
    public int Dng_Encode_LinearRawDeflate_Morion() =>
        NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: false, useDeflate: true).Length;
}
