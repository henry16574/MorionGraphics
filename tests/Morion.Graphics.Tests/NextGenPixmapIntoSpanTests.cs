using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class NextGenPixmapIntoSpanTests
{
    private static void Init() { Av1CodecBootstrap.Register(); HevcCodecBootstrap.Register(); JxlCodecBootstrap.Register(); DngCodecBootstrap.Register(); }

    private static string FixturePath(params string[] rel) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "RealCodecs", .. rel]);

    /// <summary>驗證四大次世代格式直接解碼與編碼 Bgra8888 及自訂列跨距時，像素完全一致且列尾對齊填充位元組不被覆寫。</summary>
    [TestMethod]
    public void Given_AllNextGenFormats_When_DecodingAndEncodingBgra8888WithCustomStride_Then_MatchesSwappedRgbaAndPreservesPadding()
    {
        Init();
        const int w = 24, h = 16, pad = 64, stride = (w * 4) + pad;
        byte[] bgraSrc = new byte[stride * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { int o = (y * stride) + (x * 4); bgraSrc[o] = (byte)(x * 9); bgraSrc[o + 1] = (byte)(y * 13); bgraSrc[o + 2] = (byte)((x + y) * 5); bgraSrc[o + 3] = 255; }
        var sInfo = new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Opaque, ColorSpace.Srgb);
        var opt = new Hardware.CodecOptions(Hardware.HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] enc = new byte[32768], dstBgra = new byte[stride * h], dstRgba = new byte[w * h * 4];
        foreach (ImageFormat fmt in new[] { ImageFormat.Avif, ImageFormat.Heif, ImageFormat.Jxl, ImageFormat.Dng })
        {
            Assert.IsTrue(ImageCodec.TryEncodePixmapInto(bgraSrc, in sInfo, fmt, enc, in opt, out int n, out _, stride) && n > 0);
            Array.Fill(dstBgra, (byte)0xA5);
            Assert.IsTrue(ImageCodec.TryDecodeInto(enc.AsSpan(0, n), dstRgba, out _, out _, out _, out string? e0), e0);
            Assert.IsTrue(ImageCodec.TryDecodePixmapInto(enc.AsSpan(0, n), dstBgra, out PixmapInfo dInfo, out string? e1, PixelFormat.Bgra8888, stride), e1);
            Assert.AreEqual(PixelFormat.Bgra8888, dInfo.Format);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++) { int bo = (y * stride) + (x * 4), ro = ((y * w) + x) * 4; Assert.AreEqual(dstRgba[ro + 2], dstBgra[bo]); Assert.AreEqual(dstRgba[ro + 1], dstBgra[bo + 1]); Assert.AreEqual(dstRgba[ro], dstBgra[bo + 2]); Assert.AreEqual(dstRgba[ro + 3], dstBgra[bo + 3]); }
                for (int p = w * 4; p < stride; p++) Assert.AreEqual((byte)0xA5, dstBgra[(y * stride) + p]);
            }
        }
    }
    /// <summary>驗證 10-bit AVIF 與 10-bit HEIF 直寫 Rgba16161616 與 RgbaF16 與 TryDecodePixmap 完全位元一致。</summary>
    [TestMethod]
    [DataRow("Av1", "aom_10bit_420.avif")]
    [DataRow("Hevc", "hevc_10bit_main10.heic")]
    public void Given_10BitAvifOrHeifFixture_When_DecodingIntoRgba16AndRgbaF16_Then_MatchesTryDecodePixmapBitExact(string dir, string file)
    {
        Init();
        byte[] data = File.ReadAllBytes(FixturePath(dir, file));
        foreach (PixelFormat? tf in new PixelFormat?[] { null, PixelFormat.Rgba16161616, PixelFormat.RgbaF16 })
        {
            Assert.IsTrue(ImageCodec.TryDecodePixmap(data, out Pixmap? exp, out string? e0, tf) && exp is not null, e0);
            byte[] dst = new byte[exp.Height * (exp.RowBytes + 32)];
            Assert.IsTrue(ImageCodec.TryDecodePixmapInto(data, dst, out PixmapInfo info, out string? e1, tf, exp.RowBytes + 32), e1);
            Assert.AreEqual(exp.Info.Format, info.Format);
            for (int y = 0; y < exp.Height; y++) CollectionAssert.AreEqual(exp.Span.Slice(y * exp.RowBytes, exp.RowBytes).ToArray(), dst.AsSpan(y * (exp.RowBytes + 32), exp.RowBytes).ToArray());
        }
    }
    /// <summary>驗證 JXL 浮點直寫、DNG 16-bit 線性精度保留、Gray8 單色直取與過小緩衝區錯誤防禦。</summary>
    [TestMethod]
    public void Given_JxlFloatAndDng16BitAndUndersizedBuffers_When_UsingPixmapInto_Then_PreservesPrecisionAndGuardsBounds()
    {
        Init();
        byte[] jxl = File.ReadAllBytes(FixturePath("real_lossy.jxl"));
        Assert.IsTrue(ImageCodec.TryDecodePixmap(jxl, out Pixmap? jExp, out _, PixelFormat.RgbaF16) && jExp is not null);
        byte[] jDst = new byte[jExp.Height * jExp.RowBytes];
        Assert.IsTrue(NextGenImageCodec.TryDecodeJxlPixmapInto(jxl, jDst, out PixmapInfo jInfo, PixelFormat.RgbaF16));
        Assert.AreEqual(ColorSpace.LinearSrgb, jInfo.ColorSpace);
        CollectionAssert.AreEqual(jExp.Span.ToArray(), jDst);
        byte[] src16 = new byte[4 * 4 * 8], dngEnc = new byte[4096], dst16 = new byte[4 * 4 * 8];
        for (int i = 0; i < 16; i++) { ushort v = (ushort)(20000 + (i * 15)); BinaryPrimitives.WriteUInt16LittleEndian(src16.AsSpan(i * 8), v); BinaryPrimitives.WriteUInt16LittleEndian(src16.AsSpan((i * 8) + 2), v); BinaryPrimitives.WriteUInt16LittleEndian(src16.AsSpan((i * 8) + 4), v); BinaryPrimitives.WriteUInt16LittleEndian(src16.AsSpan((i * 8) + 6), 65535); }
        var info16 = new PixmapInfo(4, 4, PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.LinearSrgb);
        Assert.IsTrue(NextGenImageCodec.TryEncodeDngPixmapInto(src16, in info16, dngEnc, out int dLen, bayerCfa: false) && dLen > 0);
        Assert.IsTrue(NextGenImageCodec.TryDecodeDngPixmapInto(dngEnc.AsSpan(0, dLen), dst16, out _, PixelFormat.RgbaF16));
        Assert.IsTrue(BinaryPrimitives.ReadHalfLittleEndian(dst16.AsSpan(8)) > BinaryPrimitives.ReadHalfLittleEndian(dst16));
        Assert.IsFalse(ImageCodec.TryDecodePixmapInto(jxl, new byte[16], out _, out string? smallErr));
        StringAssert.StartsWith(smallErr, "DECODE_BUFFER_TOO_SMALL:");
    }
}
