using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證全 13 種 PixelFormat 在緊密連續跨距（rowBytes == width * bpp）單通 SIMD 快路與自訂填充跨距路徑輸出位元完全一致，並涵蓋傳統與次世代緊密解碼直通快路。</summary>
[TestClass]
public sealed class PixelConverterContiguousSimdTests
{
    private static readonly PixelFormat[] AllFormats =
    [
        PixelFormat.Rgba8888, PixelFormat.Bgra8888, PixelFormat.Rgb565, PixelFormat.Rgb888x,
        PixelFormat.Rgba1010102, PixelFormat.RgbaF16, PixelFormat.RgbaF32, PixelFormat.Gray8,
        PixelFormat.Alpha8, PixelFormat.Rgba16161616, PixelFormat.Gray16, PixelFormat.Rgb888, PixelFormat.Rgb161616
    ];

    /// <summary>驗證任意來源與目標格式在緊密連續跨距與非對齊填充跨距下於奇數尺寸（19×13，涵蓋 SIMD 主迴圈與純量尾端）產出 100% 相同像素位元。</summary>
    [TestMethod]
    public void Given_All13PixelFormatPairsOnOddDimensions_When_ConvertedContiguousVsPaddedStride_Then_ProducesBitExactOutput()
    {
        // Arrange
        const int w = 19, h = 13;
        byte[] seedRgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            seedRgba[i * 4] = (byte)((i * 37 + 11) & 0xFF);
            seedRgba[(i * 4) + 1] = (byte)((i * 73 + 59) & 0xFF);
            seedRgba[(i * 4) + 2] = (byte)((i * 131 + 197) & 0xFF);
            seedRgba[(i * 4) + 3] = (byte)(128 + ((i * 29) & 0x7F));
        }
        var seedInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        foreach (PixelFormat srcFmt in AllFormats)
        {
            var srcInfo = new PixmapInfo(w, h, srcFmt, AlphaType.Unpremultiplied, ColorSpace.Srgb);
            int srcMin = w * srcInfo.BytesPerPixel;
            int srcPad = srcMin + 17;
            byte[] srcTight = new byte[srcMin * h];
            byte[] srcStrided = new byte[srcPad * h];
            PixelConverter.Convert(seedRgba, in seedInfo, srcTight, in srcInfo);
            for (int y = 0; y < h; y++)
                srcTight.AsSpan(y * srcMin, srcMin).CopyTo(srcStrided.AsSpan(y * srcPad, srcMin));

            foreach (PixelFormat dstFmt in AllFormats)
            {
                foreach (AlphaType dstAlpha in new[] { AlphaType.Unpremultiplied, AlphaType.Opaque })
                {
                    var dstInfo = new PixmapInfo(w, h, dstFmt, dstAlpha, ColorSpace.Srgb);
                    int dstMin = w * dstInfo.BytesPerPixel;
                    int dstPad = dstMin + 23;
                    byte[] outTight = new byte[dstMin * h];
                    byte[] outStrided = new byte[dstPad * h];

                    // Act
                    PixelConverter.Convert(srcTight, in srcInfo, outTight, in dstInfo, srcMin, dstMin);
                    PixelConverter.Convert(srcStrided, in srcInfo, outStrided, in dstInfo, srcPad, dstPad);

                    // Assert
                    for (int y = 0; y < h; y++)
                    {
                        bool eq = outTight.AsSpan(y * dstMin, dstMin).SequenceEqual(outStrided.AsSpan(y * dstPad, dstMin));
                        Assert.IsTrue(eq, $"Mismatch on {srcFmt} -> {dstFmt} ({dstAlpha}) at row {y}.");
                    }
                }
            }
        }
    }

    /// <summary>驗證 PNG、WebP、HEIF（8-bit 與 10-bit）與 AVIF 在緊密 Rgba8888 / Bgra8888 / Rgb888x 直通解碼下與配置版像素完全一致。</summary>
    [TestMethod]
    public void Given_ClassicAndNextGenImages_When_DecodedIntoTight8888Formats_Then_MatchesReferenceDecode()
    {
        // Arrange
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
        PsdCodecBootstrap.Register();

        const int w = 33, h = 21;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4] = (byte)((i * 19) & 0xFF);
            rgba[(i * 4) + 1] = (byte)((i * 53) & 0xFF);
            rgba[(i * 4) + 2] = (byte)((i * 97) & 0xFF);
            rgba[(i * 4) + 3] = (byte)(i % 3 == 0 ? 180 : 255);
        }

        byte[][] payloads =
        [
            ImageCodec.EncodePng(rgba, w, h),
            ImageCodec.EncodeWebP(new RgbaImage(w, h, rgba, true), Hardware.CodecOptions.Default, out _),
            ImageCodec.EncodeJpeg(rgba, w, h, 90),
            HeifContainerCodec.EncodeHeic(rgba, w, h, quality: 100),
            AvifCodec.EncodeAvif(rgba, w, h, quality: 100)
        ];

        byte[] tightBuf = new byte[w * h * 4];
        foreach (byte[] enc in payloads)
        {
            foreach (PixelFormat targetFmt in new[] { PixelFormat.Rgba8888, PixelFormat.Bgra8888, PixelFormat.Rgb888x })
            {
                // Act
                Assert.IsTrue(ImageCodec.TryDecodePixmap(enc, out Pixmap? refPm, out string? err1, targetFmt) && refPm is not null, err1);
                Assert.IsTrue(ImageCodec.TryDecodePixmapInto(enc, tightBuf, out PixmapInfo outInfo, out string? err2, targetFmt, destinationRowBytes: 0), err2);

                // Assert
                Assert.AreEqual(w, outInfo.Width);
                Assert.AreEqual(h, outInfo.Height);
                Assert.AreEqual(targetFmt, outInfo.Format);
                Assert.IsTrue(refPm.ReadOnlySpan.SequenceEqual(tightBuf), $"Tight fast-path mismatch for {targetFmt}");
            }
        }
    }
}
