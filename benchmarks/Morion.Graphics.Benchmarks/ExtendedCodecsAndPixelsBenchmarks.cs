using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ExtendedCodecsAndPixelsBenchmarks : IDisposable
{
    private const int LargeW = 1024;
    private const int LargeH = 768;
    private const int MidSize = 512;

    private byte[] _bmpBytes = [];
    private byte[] _gifBytes = [];
    private byte[] _icoBytes = [];
    private byte[] _webpLosslessBytes = [];
    private byte[] _decodeDstLarge = [];
    private byte[] _decodeDstMid = [];

    private Pixmap? _moSrcRgba;
    private Pixmap? _moDstBgra;
    private Pixmap? _moDst565;

    private SKBitmap? _skSrcRgbaBmp;
    private SKBitmap? _skDstBgraBmp;
    private SKBitmap? _skDst565Bmp;

    private readonly CodecOptions _swOnly = new(HardwareCodecMode.SoftwareOnly);
    private readonly CodecOptions _hwOnly = new(HardwareCodecMode.HardwareOnly);
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;

        RgbaImage largeImg = BenchmarkDataFactory.CreateRichTestImage(LargeW, LargeH);
        RgbaImage midImg = BenchmarkDataFactory.CreateRichTestImage(MidSize, MidSize);
        _decodeDstLarge = new byte[LargeW * LargeH * 4];
        _decodeDstMid = new byte[MidSize * MidSize * 4];

        // 1. 1024x768 32-bit BMP
        _bmpBytes = BmpEncoder.Encode(largeImg.Pixels, LargeW, LargeH);

        // 2. 512x512 GIF89a (256-color LZW)
        _gifBytes = GifEncoder.Encode(midImg.Pixels, MidSize, MidSize);

        // 3. Multi-size ICO (256 / 64 / 32 / 16 — largest frame first so both decoders pick 256x256)
        RgbaImage ico16 = ImageResizer.ResizeBilinear(midImg, 16, 16);
        RgbaImage ico32 = ImageResizer.ResizeBilinear(midImg, 32, 32);
        RgbaImage ico64 = ImageResizer.ResizeBilinear(midImg, 64, 64);
        RgbaImage ico256 = ImageResizer.ResizeBilinear(midImg, 256, 256);
        _icoBytes = IcoCodec.EncodeMultiple([ico256, ico64, ico32, ico16]);

        // 4. 512x512 WebP Lossless (VP8L) encoded by SkiaSharp libwebp
        using (SKBitmap skMid = BenchmarkDataFactory.CreateSkBitmapFromRgba(midImg))
        using (SKPixmap midPix = skMid.PeekPixels())
        using (SKData? vp8l = midPix.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75f)))
        {
            _webpLosslessBytes = vp8l?.ToArray() ?? throw new InvalidOperationException("SkiaSharp failed to encode lossless WebP.");
        }

        // Verify both engines decode all 4 formats cleanly
        using (SKBitmap sb = SKBitmap.Decode(_bmpBytes))
            if (sb is null || sb.Width != LargeW) throw new InvalidOperationException("SkiaSharp failed BMP decode.");
        using (SKBitmap sg = SKBitmap.Decode(_gifBytes))
            if (sg is null || sg.Width != MidSize) throw new InvalidOperationException("SkiaSharp failed GIF decode.");
        using (SKBitmap si = SKBitmap.Decode(_icoBytes))
            if (si is null || si.Width != 256) throw new InvalidOperationException($"SkiaSharp ICO decode returned {si?.Width}px instead of 256px.");
        using (SKBitmap sw = SKBitmap.Decode(_webpLosslessBytes))
            if (sw is null || sw.Width != MidSize) throw new InvalidOperationException("SkiaSharp failed VP8L decode.");

        if (!ImageCodec.TryDecode(_bmpBytes, in _swOnly, out RgbaImage? mb, out _, out string? e1) || mb.Width != LargeW)
            throw new InvalidOperationException($"Morion SW failed BMP decode: {e1}");
        if (!ImageCodec.TryDecode(_gifBytes, in _swOnly, out RgbaImage? mg, out _, out string? e2) || mg.Width != MidSize)
            throw new InvalidOperationException($"Morion SW failed GIF decode: {e2}");
        if (!ImageCodec.TryDecode(_icoBytes, in _swOnly, out RgbaImage? mi, out _, out string? e3) || mi.Width != 256)
            throw new InvalidOperationException($"Morion SW failed ICO decode: {e3}");
        if (!ImageCodec.TryDecode(_webpLosslessBytes, in _swOnly, out RgbaImage? mw, out _, out string? e4) || mw.Width != MidSize)
            throw new InvalidOperationException($"Morion SW failed VP8L decode: {e4}");
        if (!ImageCodec.TryDecode(_bmpBytes, in _hwOnly, out _, out CodecExecutionInfo hbInfo, out string? e5) || !hbInfo.UsedHardware)
            throw new InvalidOperationException($"Morion WIC failed BMP decode: {e5}");
        if (!ImageCodec.TryDecode(_gifBytes, in _hwOnly, out _, out CodecExecutionInfo hgInfo, out string? e6) || !hgInfo.UsedHardware)
            throw new InvalidOperationException($"Morion WIC failed GIF decode: {e6}");

        // 5. Pixel Format Conversion Pixmaps (1024x768)
        _moSrcRgba = Pixmap.FromRgbaImage(largeImg);
        _moDstBgra = Pixmap.Allocate(new PixmapInfo(LargeW, LargeH, PixelFormat.Bgra8888, AlphaType.Opaque));
        _moDst565 = Pixmap.Allocate(new PixmapInfo(LargeW, LargeH, PixelFormat.Rgb565, AlphaType.Opaque));

        _skSrcRgbaBmp = BenchmarkDataFactory.CreateSkBitmapFromRgba(largeImg);
        _skDstBgraBmp = new SKBitmap(new SKImageInfo(LargeW, LargeH, SKColorType.Bgra8888, SKAlphaType.Opaque));
        _skDst565Bmp = new SKBitmap(new SKImageInfo(LargeW, LargeH, SKColorType.Rgb565, SKAlphaType.Opaque));
    }

    [BenchmarkCategory("Decode_Bmp_1024x768")]
    [Benchmark(Baseline = true)]
    public int DecodeBmp_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_bmpBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_Bmp_1024x768")]
    [Benchmark]
    public int DecodeBmp_Morion_Software() =>
        ImageCodec.TryDecodeInto(_bmpBytes, _decodeDstLarge, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Decode_Bmp_1024x768")]
    [Benchmark]
    public int DecodeBmp_Morion_HwWic() =>
        ImageCodec.TryDecode(_bmpBytes, in _hwOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("Decode_Gif_512x512")]
    [Benchmark(Baseline = true)]
    public int DecodeGif_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_gifBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_Gif_512x512")]
    [Benchmark]
    public int DecodeGif_Morion_Software() =>
        ImageCodec.TryDecodeInto(_gifBytes, _decodeDstMid, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Decode_Gif_512x512")]
    [Benchmark]
    public int DecodeGif_Morion_HwWic() =>
        ImageCodec.TryDecode(_gifBytes, in _hwOnly, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("Decode_Ico_MultiSize")]
    [Benchmark(Baseline = true)]
    public int DecodeIco_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_icoBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_Ico_MultiSize")]
    [Benchmark]
    public int DecodeIco_Morion_Software() =>
        ImageCodec.TryDecodeInto(_icoBytes, _decodeDstMid, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Decode_WebP_Lossless_512x512")]
    [Benchmark(Baseline = true)]
    public int DecodeWebPLossless_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_webpLosslessBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_WebP_Lossless_512x512")]
    [Benchmark]
    public int DecodeWebPLossless_Morion_Software() =>
        ImageCodec.TryDecodeInto(_webpLosslessBytes, _decodeDstMid, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("PixelConvert_RgbaToBgra_1024x768")]
    [Benchmark(Baseline = true)]
    public bool PixelConvert_RgbaToBgra_SkiaSharp()
    {
        using SKPixmap src = _skSrcRgbaBmp!.PeekPixels();
        using SKPixmap dst = _skDstBgraBmp!.PeekPixels();
        return src.ReadPixels(dst);
    }

    [BenchmarkCategory("PixelConvert_RgbaToBgra_1024x768")]
    [Benchmark]
    public int PixelConvert_RgbaToBgra_Morion()
    {
        PixelConverter.Convert(_moSrcRgba!, _moDstBgra!);
        return _moDstBgra!.Width;
    }

    [BenchmarkCategory("PixelConvert_RgbaToRgb565_1024x768")]
    [Benchmark(Baseline = true)]
    public bool PixelConvert_RgbaToRgb565_SkiaSharp()
    {
        using SKPixmap src = _skSrcRgbaBmp!.PeekPixels();
        using SKPixmap dst = _skDst565Bmp!.PeekPixels();
        return src.ReadPixels(dst);
    }

    [BenchmarkCategory("PixelConvert_RgbaToRgb565_1024x768")]
    [Benchmark]
    public int PixelConvert_RgbaToRgb565_Morion()
    {
        PixelConverter.Convert(_moSrcRgba!, _moDst565!);
        return _moDst565!.Width;
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _skDst565Bmp?.Dispose();
        _skDstBgraBmp?.Dispose();
        _skSrcRgbaBmp?.Dispose();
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
