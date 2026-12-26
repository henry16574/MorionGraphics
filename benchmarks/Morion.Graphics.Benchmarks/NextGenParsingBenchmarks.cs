using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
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
    private byte[] _psdRgba8RleData = [];
    private RgbaImage _sourceImage = null!;
    private byte[] _encodeDst = [];
    private byte[] _decodeDst = [];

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
        PsdCodecBootstrap.Register();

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
        _encodeDst = new byte[65536];
        _decodeDst = new byte[524288];

        _dngBayerData = NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: true, useDeflate: false);
        _dngLinearRawDeflateData = NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: false, useDeflate: true);
        _psdRgba8RleData = PsdCodec.Encode(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height);
    }

    // --- AVIF / AV1 ---

    [BenchmarkCategory("NextGen_AVIF_Decode")]
    [Benchmark]
    public int Avif_Decode_420Q60_Morion() =>
        ImageCodec.TryDecode(_avifLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_AVIF_Decode")]
    [Benchmark]
    public int Avif_Decode_420Q60_Morion_Into() =>
        AvifCodec.TryDecodeAvifInto(_avifLossyData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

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
    public int Avif_Encode_LossyQ85_Morion_Into() =>
        ImageCodec.TryEncodeAvifInto(_sourceImage, _encodeDst, in _swLossy85, out int written, out _) ? written : 0;

    [BenchmarkCategory("NextGen_AVIF_Encode")]
    [Benchmark]
    public int Avif_Encode_Lossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Avif, in _swLossless, out _).Length;

    [BenchmarkCategory("NextGen_AVIF_Encode")]
    [Benchmark]
    public int Avif_Encode_Lossless_Morion_Into() =>
        ImageCodec.TryEncodeAvifInto(_sourceImage, _encodeDst, in _swLossless, out int written, out _) ? written : 0;

    // --- HEIF / HEVC ---

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcQ70_Morion() =>
        ImageCodec.TryDecode(_heicLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcQ70_Morion_Into() =>
        NextGenImageCodec.TryDecodeHeifInto(_heicLossyData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcLossless444_Morion() =>
        ImageCodec.TryDecode(_heicLosslessData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_HEIF_Decode")]
    [Benchmark]
    public int Heif_Decode_HevcLossless444_Morion_Into() =>
        NextGenImageCodec.TryDecodeHeifInto(_heicLosslessData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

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
    public int Heif_Encode_HevcLossyQ85_Morion_Into() =>
        ImageCodec.TryEncodeHeifInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, 85) ? written : 0;

    [BenchmarkCategory("NextGen_HEIF_Encode")]
    [Benchmark]
    public int Heif_Encode_HevcLossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Heif, in _swLossless, out _).Length;

    [BenchmarkCategory("NextGen_HEIF_Encode")]
    [Benchmark]
    public int Heif_Encode_HevcLossless_Morion_Into() =>
        ImageCodec.TryEncodeHeifInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, 100) ? written : 0;

    // --- JPEG XL (ISO/IEC 18181-1) ---

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_ModularLossless_Morion() =>
        ImageCodec.TryDecode(_jxlModularLosslessData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_ModularLossless_Morion_Into() =>
        NextGenImageCodec.TryDecodeJxlInto(_jxlModularLosslessData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctLossy_Morion() =>
        ImageCodec.TryDecode(_jxlVarDctLossyData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctLossy_Morion_Into() =>
        NextGenImageCodec.TryDecodeJxlInto(_jxlVarDctLossyData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctMultiGroup_300x280_Morion() =>
        ImageCodec.TryDecode(_jxlVarDctMultiGroupData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_JXL_Decode")]
    [Benchmark]
    public int Jxl_Decode_VarDctMultiGroup_300x280_Morion_Into() =>
        NextGenImageCodec.TryDecodeJxlInto(_jxlVarDctMultiGroupData, _decodeDst.AsSpan(), out int w, out _, out _) ? w : 0;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_ModularLossless_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Jxl, in _swLossless, out _).Length;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_ModularLossless_Morion_Into() =>
        ImageCodec.TryEncodeJxlInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, 100) ? written : 0;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_VarDctLossyQ85_Morion() =>
        ImageCodec.Encode(_sourceImage, ImageFormat.Jxl, in _swLossy85, out _).Length;

    [BenchmarkCategory("NextGen_JXL_Encode")]
    [Benchmark]
    public int Jxl_Encode_VarDctLossyQ85_Morion_Into() =>
        ImageCodec.TryEncodeJxlInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, 85) ? written : 0;

    // --- Adobe DNG / TIFF-EP ---

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_BayerCfa_Morion() =>
        ImageCodec.TryDecode(_dngBayerData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_BayerCfa_Morion_Into() =>
        NextGenImageCodec.TryDecodeDngInto(_dngBayerData, _decodeDst.AsSpan(), out int w, out _) ? w : 0;

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_LinearRawDeflate_Morion() =>
        ImageCodec.TryDecode(_dngLinearRawDeflateData, in _swOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("NextGen_DNG_Decode")]
    [Benchmark]
    public int Dng_Decode_LinearRawDeflate_Morion_Into() =>
        NextGenImageCodec.TryDecodeDngInto(_dngLinearRawDeflateData, _decodeDst.AsSpan(), out int w, out _) ? w : 0;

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
    public int Dng_Encode_BayerCfa_Morion_Into() =>
        ImageCodec.TryEncodeDngInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, bayerCfa: true, useDeflate: false) ? written : 0;

    [BenchmarkCategory("NextGen_DNG_Encode")]
    [Benchmark]
    public int Dng_Encode_LinearRawDeflate_Morion() =>
        NextGenImageCodec.EncodeDng(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, bayerCfa: false, useDeflate: true).Length;

    [BenchmarkCategory("NextGen_DNG_Encode")]
    [Benchmark]
    public int Dng_Encode_LinearRawDeflate_Morion_Into() =>
        ImageCodec.TryEncodeDngInto(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height, _encodeDst, out int written, bayerCfa: false, useDeflate: true) ? written : 0;

    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Avif_Decode_10Bit420_Pixmap_Morion() =>
        ImageCodec.TryDecodePixmap(_avif10BitData, in _swOnly, out Pixmap? pm, out _, out _) ? pm.Width : 0;
    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Avif_Decode_10Bit420_PixmapInto_Rgba16() =>
        NextGenImageCodec.TryDecodeAvifPixmapInto(_avif10BitData, _decodeDst, out PixmapInfo info) ? info.Width : 0;

    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Avif_Decode_420Q60_PixmapInto_Bgra8() =>
        NextGenImageCodec.TryDecodeAvifPixmapInto(_avifLossyData, _decodeDst, out PixmapInfo info, PixelFormat.Bgra8888) ? info.Width : 0;
    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Avif_Decode_420Q60_PixmapInto_Gray8() =>
        NextGenImageCodec.TryDecodeAvifPixmapInto(_avifLossyData, _decodeDst, out PixmapInfo info, PixelFormat.Gray8) ? info.Width : 0;

    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Heif_Decode_Hevc10Bit_PixmapInto_Rgba16() =>
        NextGenImageCodec.TryDecodeHeifPixmapInto(_heic10BitData, _decodeDst, out PixmapInfo info) ? info.Width : 0;
    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Jxl_Decode_VarDct_PixmapInto_RgbaF16() =>
        NextGenImageCodec.TryDecodeJxlPixmapInto(_jxlVarDctLossyData, _decodeDst, out PixmapInfo info, PixelFormat.RgbaF16) ? info.Width : 0;
    [BenchmarkCategory("NextGen_PixmapInto")]
    [Benchmark]
    public int Dng_Decode_Pixmap16Bit_Morion_Into() =>
        NextGenImageCodec.TryDecodeDngPixmapInto(_dngBayerData, _decodeDst, out PixmapInfo info) ? info.Width : 0;

    [BenchmarkCategory("NextGen_PSD")]
    [Benchmark]
    public int Psd_Decode_Rgba8Rle_Morion() =>
        PsdCodec.TryDecodePixmapInto(_psdRgba8RleData, _decodeDst, out PixmapInfo info, out _) ? info.Width : 0;

    [BenchmarkCategory("NextGen_PSD")]
    [Benchmark]
    public int Psd_Encode_Rgba8Rle_Morion() =>
        PsdCodec.Encode(_sourceImage.Pixels, _sourceImage.Width, _sourceImage.Height).Length;
}
