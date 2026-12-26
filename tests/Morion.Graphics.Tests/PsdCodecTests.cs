using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證獨立 Morion.Graphics.Codecs.Psd 外掛註冊、四種壓縮演算法、PSB 大檔與 16/32-bit 高色深零截斷往返。</summary>
[TestClass]
public sealed class PsdCodecTests
{
    [TestMethod]
    [DataRow(PsdCompression.Raw, false)]
    [DataRow(PsdCompression.RlePackBits, false)]
    [DataRow(PsdCompression.ZipNoPrediction, false)]
    [DataRow(PsdCompression.ZipPrediction, false)]
    [DataRow(PsdCompression.RlePackBits, true)]
    public void Given_Rgba8AcrossCompressionsAndPsb_When_RoundTripAndDecodeIntoStridedBgra_Then_MatchesBitExact(
        PsdCompression compression, bool isPsb)
    {
        // Arrange
        PsdCodecBootstrap.Register();
        const int w = 19, h = 11, paddedStride = 96;
        byte[] src = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            src[i * 4] = (byte)(i * 13); src[(i * 4) + 1] = (byte)(i * 7);
            src[(i * 4) + 2] = (byte)(250 - (i % 200)); src[(i * 4) + 3] = (i == 5) ? (byte)80 : (byte)255;
        }
        var opts = new PsdEncodeOptions(compression, IsPsb: isPsb, Dpi: 144f);

        // Act
        byte[] psd = PsdCodec.Encode(new RgbaImage(w, h, src, true), in opts);
        using var ms = new MemoryStream(psd, writable: false);
        bool streamHdrOk = ImageCodec.TryReadHeader(ms, out ImageHeaderInfo streamHdr);
        bool decOk = ImageCodec.TryDecode(psd, out RgbaImage? dec, out string? err);

        byte[] bgra = new byte[paddedStride * h];
        bool intoOk = ImageCodec.TryDecodePixmapInto(psd, bgra, out PixmapInfo info, out string? intoErr, PixelFormat.Bgra8888, paddedStride);

        // Assert
        Assert.AreEqual(ImageFormat.Psd, ImageCodec.DetectFormat(psd));
        Assert.IsTrue(streamHdrOk && streamHdr.Width == w && streamHdr.Height == h);
        Assert.IsTrue(decOk && dec is not null, err);
        CollectionAssert.AreEqual(src, dec.RgbaPixels);

        Assert.IsTrue(intoOk, intoErr);
        Assert.AreEqual(PixelFormat.Bgra8888, info.Format);
        Assert.AreEqual(src[2], bgra[0]);
        Assert.AreEqual(src[0], bgra[2]);
    }

    [TestMethod]
    public void Given_16BitAnd32BitHdrFloatPixmaps_When_RoundTripViaImageCodec_Then_PreservesExactPrecision()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        var pm16 = Pixmap.Allocate(new PixmapInfo(6, 4, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 6 * 4; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pm16.Span.Slice(i * 8, 2), (ushort)(0x1234 + (i * 257)));
            BinaryPrimitives.WriteUInt16LittleEndian(pm16.Span.Slice((i * 8) + 6, 2), 0x7FFF);
        }

        var pmF32 = Pixmap.Allocate(new PixmapInfo(5, 4, PixelFormat.RgbaF32, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 5 * 4; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(pmF32.Span.Slice(i * 16, 4), 0.25f + (i * 0.15f)); // > 3.0f HDR
            BinaryPrimitives.WriteSingleLittleEndian(pmF32.Span.Slice((i * 16) + 12, 4), 0.875f);
        }

        // Act
        byte[] psd16 = ImageCodec.Encode(pm16, ImageFormat.Psd, CodecOptions.Default, out _);
        bool ok16 = ImageCodec.TryDecodePixmap(psd16, out Pixmap? dec16, out string? e16);

        byte[] psd32 = PsdCodec.Encode(pmF32, new PsdEncodeOptions(PsdCompression.ZipPrediction));
        byte[] dst32 = new byte[5 * 4 * 16];
        bool ok32 = ImageCodec.TryDecodePixmapInto(psd32, dst32, out PixmapInfo i32, out string? e32);

        // Assert
        Assert.IsTrue(ok16 && dec16 is not null, e16);
        Assert.AreEqual(PixelFormat.Rgba16161616, dec16.Info.Format);
        CollectionAssert.AreEqual(pm16.Span.ToArray(), dec16.Span.ToArray());

        Assert.IsTrue(ok32, e32);
        Assert.AreEqual(PixelFormat.RgbaF32, i32.Format);
        CollectionAssert.AreEqual(pmF32.Span.ToArray(), dst32);
    }
}
