using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <c>Morion.Graphics.Codecs.Dng</c> 拆包邊界、零解碼標頭獨立性、未註冊錯誤契約與高位深 <see cref="Pixmap"/> 解碼往返。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class DngCodecSplitTests
{
    [TestCleanup]
    public void RestoreRegistration()
    {
        DngCodecBootstrap.Register();
    }

    private static RgbaImage MakeSolidRgba(int w, int h, byte r, byte g, byte b)
    {
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            px[o] = r;
            px[o + 1] = g;
            px[o + 2] = b;
            px[o + 3] = 255;
        }
        return new RgbaImage(w, h, px, hasNonOpaqueAlpha: false);
    }

    /// <summary>驗證未註冊 DNG 外掛時，格式嗅探、尺寸解析與零解碼標頭讀取仍可獨立成功運作。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_DetectFormatAndReadHeader_Then_SucceedsWithoutPlugin()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(12, 8, 200, 120, 60).Pixels, 12, 8, bayerCfa: false);
        DngCodecBootstrap.Unregister();

        // Act
        bool ok = ImageCodec.TryReadHeader(dng, out ImageHeaderInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(ImageFormat.Dng, info.Format);
        Assert.AreEqual(12, info.Width);
        Assert.AreEqual(8, info.Height);
        Assert.AreEqual(16, info.BitsPerChannel);
        Assert.IsTrue(NextGenImageCodec.IsDng(dng));
        Assert.IsTrue(NextGenImageCodec.TryParseDngDimensions(dng, out int pw, out int ph));
        Assert.AreEqual(12, pw);
        Assert.AreEqual(8, ph);
    }

    /// <summary>驗證未註冊 DNG 外掛時，NextGenImageCodec.TryDecodeDng 安全回傳 false 與 null。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_NextGenTryDecodeDng_Then_ReturnsFalse()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(8, 8, 180, 90, 40).Pixels, 8, 8, bayerCfa: false);
        DngCodecBootstrap.Unregister();

        // Act
        bool ok = NextGenImageCodec.TryDecodeDng(dng, out RgbaImage? image);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
    }

    /// <summary>驗證未註冊 DNG 外掛時，ImageCodec.TryDecode SoftwareOnly 回傳 DNG_CODEC_NOT_REGISTERED 錯誤碼。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_ImageCodecTryDecodeSoftwareOnly_Then_ReturnsNotRegisteredError()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(8, 8, 180, 90, 40).Pixels, 8, 8, bayerCfa: false);
        DngCodecBootstrap.Unregister();
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(dng, in options, out RgbaImage? image, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DNG_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 DNG 外掛時，ImageCodec.TryDecodePixmap SoftwareOnly 回傳 DNG_CODEC_NOT_REGISTERED 錯誤碼。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_ImageCodecTryDecodePixmapSoftwareOnly_Then_ReturnsNotRegisteredError()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(8, 8, 180, 90, 40).Pixels, 8, 8, bayerCfa: false);
        DngCodecBootstrap.Unregister();
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecodePixmap(dng, in options, out Pixmap? pixmap, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(pixmap);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DNG_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 DNG 外掛時，NextGenImageCodec.EncodeDng 拋出含 DNG_CODEC_NOT_REGISTERED 訊息之 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_NextGenEncodeDng_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        byte[] rgba = MakeSolidRgba(8, 8, 10, 20, 30).RgbaPixels;
        DngCodecBootstrap.Unregister();

        // Act
        Action act = () => NextGenImageCodec.EncodeDng(rgba, 8, 8);

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, "DNG_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證未註冊 DNG 外掛時，ImageCodec.EncodeDng SoftwareOnly 拋出含 DNG_CODEC_NOT_REGISTERED 訊息之 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_DngCodecUnregistered_When_ImageCodecEncodeDngSoftwareOnly_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        RgbaImage img = MakeSolidRgba(8, 8, 10, 20, 30);
        DngCodecBootstrap.Unregister();
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        Action act = () => ImageCodec.EncodeDng(img, in options, out _);

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, "DNG_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證註冊自訂 ISoftwareImageCodec 後，ImageCodec.TryDecode 會正確委派至該實作。</summary>
    [TestMethod]
    public void Given_CustomDngSoftwareCodecRegistered_When_TryDecode_Then_DelegatesToCustomCodec()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(8, 8, 12, 34, 56).Pixels, 8, 8, bayerCfa: false);
        RgbaImage expected = MakeSolidRgba(2, 2, 99, 88, 77);
        var stubCodec = new StubDngSoftwareCodec(expected);
        ImageCodec.RegisterSoftwareCodec(stubCodec);

        // Act
        bool ok = ImageCodec.TryDecode(dng, out RgbaImage? actual, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, stubCodec.DecodeCallCount);
    }

    /// <summary>驗證註冊 Mock ISoftwareImageCodec 後，ImageCodec.TryOpenAnimation 會正確委派至該 Mock。</summary>
    [TestMethod]
    public void Given_MockDngSoftwareCodecRegistered_When_TryOpenAnimation_Then_DelegatesToMock()
    {
        // Arrange
        byte[] dng = DngSpecEncoder.Encode(MakeSolidRgba(8, 8, 12, 34, 56).Pixels, 8, 8, bayerCfa: false);
        IAnimatedImageDecoder mockDecoder = Substitute.For<IAnimatedImageDecoder>();
        ISoftwareImageCodec mockCodec = Substitute.For<ISoftwareImageCodec>();
        mockCodec.Format.Returns(ImageFormat.Dng);
        mockCodec.TryOpenAnimation(Arg.Any<ReadOnlyMemory<byte>>(), out Arg.Any<IAnimatedImageDecoder?>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                call[1] = mockDecoder;
                call[2] = null;
                return true;
            });
        ImageCodec.RegisterSoftwareCodec(mockCodec);

        // Act
        bool ok = ImageCodec.TryOpenAnimation(dng, out IAnimatedImageDecoder? actual, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreSame(mockDecoder, actual);
        mockCodec.Received(1).TryOpenAnimation(Arg.Any<ReadOnlyMemory<byte>>(), out Arg.Any<IAnimatedImageDecoder?>(), out Arg.Any<string?>());
    }

    private sealed class StubDngSoftwareCodec(RgbaImage result) : ISoftwareImageCodec
    {
        public int DecodeCallCount { get; private set; }
        public ImageFormat Format => ImageFormat.Dng;

        public bool TryDecode(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error)
        {
            DecodeCallCount++;
            image = result;
            error = null;
            return true;
        }

        public bool TryDecodeAnimated(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
        {
            animated = null;
            error = "NOT_IMPLEMENTED";
            return false;
        }

        public bool TryOpenAnimation(ReadOnlyMemory<byte> encodedBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder, out string? error)
        {
            decoder = null;
            error = "NOT_IMPLEMENTED";
            return false;
        }

        public bool TryEncode(RgbaImage image, in CodecOptions options, [NotNullWhen(true)] out byte[]? encoded, out string? error)
        {
            encoded = null;
            error = "NOT_IMPLEMENTED";
            return false;
        }
    }

    /// <summary>驗證已註冊 DNG 外掛時，經由 ImageCodec.TryDecodePixmap 可完整保留 16-bit Rgba16161616 高位深格式。</summary>
    [TestMethod]
    public void Given_DngCodecRegistered_When_EncodeAndDecodePixmap_Then_Preserves16BitHighBitDepth()
    {
        // Arrange
        RgbaImage src = MakeSolidRgba(8, 8, 210, 140, 70);
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        byte[] dng = ImageCodec.EncodeDng(src, in options, out _);

        // Act
        bool ok = ImageCodec.TryDecodePixmap(dng, in options, out Pixmap? pixmap, out CodecExecutionInfo execInfo, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(pixmap);
        Assert.IsFalse(execInfo.UsedHardware);
        Assert.AreEqual(ImageFormat.Dng, execInfo.Format);
        Assert.AreEqual(8, pixmap.Info.Width);
        Assert.AreEqual(8, pixmap.Info.Height);
        Assert.AreEqual(PixelFormat.Rgba16161616, pixmap.Info.Format);
        ReadOnlySpan<byte> pxBytes = pixmap.ReadOnlySpan;
        ushort r16 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pxBytes.Slice(0, 2));
        ushort g16 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pxBytes.Slice(2, 2));
        ushort b16 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pxBytes.Slice(4, 2));
        ushort a16 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pxBytes.Slice(6, 2));
        Assert.AreEqual(65535, a16);
        Assert.IsTrue(r16 > g16 && g16 > b16, $"16-bit 像素應保留 R({r16}) > G({g16}) > B({b16}) 順序。");
        Assert.IsTrue(Math.Abs((r16 / 257) - 210) <= 4, $"R16 對應 8-bit 值應接近 210，實際 {r16 / 257}。");
    }
}
