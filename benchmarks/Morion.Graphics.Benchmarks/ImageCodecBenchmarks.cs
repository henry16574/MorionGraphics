using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ImageCodecBenchmarks : IDisposable
{
    private const int Width = 1024;
    private const int Height = 768;

    private RgbaImage? _morionImage;
    private SKBitmap? _skBitmap;
    private SKImage? _skImage;

    private byte[] _pngBytes = [];
    private byte[] _jpegBytes = [];
    private byte[] _webpBytes = [];
    private byte[] _decodeDst = [];
    private byte[] _webpEncodeDst = [];

    private readonly CodecOptions _swDefault = new(HardwareCodecMode.SoftwareOnly);
    private readonly CodecOptions _swQ85 = new(HardwareCodecMode.SoftwareOnly, Quality: 85, JpegSubsampling: JpegSubsampling.Yuv420);
    private readonly CodecOptions _hwDefault = new(HardwareCodecMode.HardwareOnly);
    private readonly CodecOptions _hwQ85 = new(HardwareCodecMode.HardwareOnly, Quality: 85);
    private bool _disposed;

    [GlobalSetup]
    public void GlobalSetup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;

        _morionImage = BenchmarkDataFactory.CreateRichTestImage(Width, Height);
        _decodeDst = new byte[Width * Height * 4];
        _webpEncodeDst = new byte[Width * Height * 4];
        _skBitmap = BenchmarkDataFactory.CreateSkBitmapFromRgba(_morionImage);
        _skImage = SKImage.FromBitmap(_skBitmap);

        using SKData pngData = _skImage.Encode(SKEncodedImageFormat.Png, 100);
        _pngBytes = pngData.ToArray();

        using SKData jpgData = _skImage.Encode(SKEncodedImageFormat.Jpeg, 85);
        _jpegBytes = jpgData.ToArray();

        using SKData webpData = _skImage.Encode(SKEncodedImageFormat.Webp, 85);
        byte[] skWebp = webpData.ToArray();
        if (ImageCodec.TryDecode(skWebp, in _swDefault, out RgbaImage? decodedWebp, out _, out _) &&
            decodedWebp.Width == Width && decodedWebp.Height == Height)
        {
            _webpBytes = skWebp;
        }
        else
        {
            _webpBytes = ImageCodec.EncodeWebP(_morionImage, in _swQ85, out _);
        }

        // Sanity checks on WIC hardware codec
        _ = ImageCodec.EncodePng(_morionImage, in _hwDefault, out CodecExecutionInfo hwPngInfo);
        if (!hwPngInfo.UsedHardware)
        {
            throw new InvalidOperationException("WIC hardware PNG encoder did not report UsedHardware=true.");
        }
        if (!ImageCodec.TryDecode(_pngBytes, in _hwDefault, out _, out CodecExecutionInfo hwDecInfo, out string? decErr) || !hwDecInfo.UsedHardware)
        {
            throw new InvalidOperationException($"WIC hardware PNG decoder failed: {decErr}");
        }
    }

    [BenchmarkCategory("Encode_Png_1024x768")]
    [Benchmark(Baseline = true)]
    public long EncodePng_SkiaSharp_Cpu()
    {
        using SKData data = _skImage!.Encode(SKEncodedImageFormat.Png, 100);
        return data.Size;
    }

    [BenchmarkCategory("Encode_Png_1024x768")]
    [Benchmark]
    public int EncodePng_Morion_Software() =>
        ImageCodec.EncodePng(_morionImage!, in _swDefault, out _).Length;

    [BenchmarkCategory("Encode_Png_1024x768")]
    [Benchmark]
    public int EncodePng_Morion_HwWic() =>
        ImageCodec.EncodePng(_morionImage!, in _hwDefault, out _).Length;

    [BenchmarkCategory("Decode_Png_1024x768")]
    [Benchmark(Baseline = true)]
    public int DecodePng_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_pngBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_Png_1024x768")]
    [Benchmark]
    public int DecodePng_SkiaSharp_Cpu_Prealloc()
    {
        GCHandle hs = GCHandle.Alloc(_pngBytes, GCHandleType.Pinned);
        GCHandle hd = GCHandle.Alloc(_decodeDst, GCHandleType.Pinned);
        try
        {
            using var d = SKData.Create(hs.AddrOfPinnedObject(), _pngBytes.Length);
            using var c = SKCodec.Create(d);
            return c.GetPixels(new SKImageInfo(1024, 768, SKColorType.Rgba8888, SKAlphaType.Unpremul), hd.AddrOfPinnedObject()) == SKCodecResult.Success ? 1024 : 0;
        }
        finally
        {
            hd.Free();
            hs.Free();
        }
    }

    [BenchmarkCategory("Decode_Png_1024x768")]
    [Benchmark]
    public int DecodePng_Morion_Software() =>
        ImageCodec.TryDecodeInto(_pngBytes, _decodeDst, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Decode_Png_1024x768")]
    [Benchmark]
    public int DecodePng_Morion_HwWic() =>
        ImageCodec.TryDecode(_pngBytes, in _hwDefault, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("Encode_Jpeg_1024x768_Q85")]
    [Benchmark(Baseline = true)]
    public long EncodeJpeg_SkiaSharp_Cpu()
    {
        using SKData data = _skImage!.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.Size;
    }

    [BenchmarkCategory("Encode_Jpeg_1024x768_Q85")]
    [Benchmark]
    public int EncodeJpeg_Morion_Software() =>
        ImageCodec.EncodeJpeg(_morionImage!, in _swQ85, out _).Length;

    [BenchmarkCategory("Encode_Jpeg_1024x768_Q85")]
    [Benchmark]
    public int EncodeJpeg_Morion_HwWic() =>
        ImageCodec.EncodeJpeg(_morionImage!, in _hwQ85, out _).Length;

    [BenchmarkCategory("Decode_Jpeg_1024x768_Q85")]
    [Benchmark(Baseline = true)]
    public int DecodeJpeg_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_jpegBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_Jpeg_1024x768_Q85")]
    [Benchmark]
    public int DecodeJpeg_Morion_Software() =>
        ImageCodec.TryDecodeInto(_jpegBytes, _decodeDst, out int w, out _, out _, out _) ? w : 0;

    [BenchmarkCategory("Decode_Jpeg_1024x768_Q85")]
    [Benchmark]
    public int DecodeJpeg_Morion_HwWic() =>
        ImageCodec.TryDecode(_jpegBytes, in _hwDefault, out RgbaImage? img, out _, out _) ? img.Width : 0;

    [BenchmarkCategory("Encode_WebP_1024x768_Q85")]
    [Benchmark(Baseline = true)]
    public long EncodeWebP_SkiaSharp_Cpu()
    {
        using SKData data = _skImage!.Encode(SKEncodedImageFormat.Webp, 85);
        return data.Size;
    }

    [BenchmarkCategory("Encode_WebP_1024x768_Q85")]
    [Benchmark]
    public int EncodeWebP_Morion_Software() =>
        ImageCodec.EncodeWebP(_morionImage!, in _swQ85, out _).Length;

    [BenchmarkCategory("Encode_WebP_1024x768_Q85")]
    [Benchmark]
    public int EncodeWebP_Morion_Software_Into() =>
        ImageCodec.TryEncodeWebPInto(_morionImage!, _webpEncodeDst, in _swQ85, out int written, out _) ? written : 0;

    [BenchmarkCategory("Decode_WebP_1024x768_Q85")]
    [Benchmark(Baseline = true)]
    public int DecodeWebP_SkiaSharp_Cpu()
    {
        using SKBitmap bmp = SKBitmap.Decode(_webpBytes);
        return bmp.Width;
    }

    [BenchmarkCategory("Decode_WebP_1024x768_Q85")]
    [Benchmark]
    public int DecodeWebP_Morion_Software() =>
        ImageCodec.TryDecodeInto(_webpBytes, _decodeDst, out int w, out _, out _, out _) ? w : 0;

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _skImage?.Dispose();
        _skBitmap?.Dispose();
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
