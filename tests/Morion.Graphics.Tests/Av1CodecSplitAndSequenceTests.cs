using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>驗證方案 3 拆包邊界、註冊表解耦、AVIF <c>avis</c> 序列編解碼與串流式逐幀介面。</summary>
[TestClass]
[DoNotParallelize]
public sealed class Av1CodecSplitAndSequenceTests
{
    [TestCleanup]
    public void RestoreRegistration()
    {
        Av1CodecBootstrap.Register();
    }

    private static RgbaImage MakeSolidRgba(int w, int h, byte r, byte g, byte b, byte a = 255)
    {
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            px[o] = r;
            px[o + 1] = g;
            px[o + 2] = b;
            px[o + 3] = a;
        }
        return new RgbaImage(w, h, px);
    }

    private static ImageFrame[] MakeThreeColorFrames(int w, int h, bool withAlpha = false) =>
    [
        new(MakeSolidRgba(w, h, 220, 40, 40, withAlpha ? (byte)200 : (byte)255), DelayMs: 40),
        new(MakeSolidRgba(w, h, 40, 220, 40, withAlpha ? (byte)120 : (byte)255), DelayMs: 80),
        new(MakeSolidRgba(w, h, 40, 40, 220, withAlpha ? (byte)255 : (byte)255), DelayMs: 120)
    ];

    // ───────────────────────── Bootstrap 與註冊表 ─────────────────────────

    /// <summary>驗證未註冊 AV1 軟體編解碼器時，NextGenImageCodec.TryDecodeAvif 安全回傳 false。</summary>
    [TestMethod]
    public void Given_Av1CodecUnregistered_When_NextGenTryDecodeAvif_Then_ReturnsFalse()
    {
        // Arrange
        byte[] avif = AvifCodec.EncodeAvif(MakeSolidRgba(16, 16, 200, 100, 50).Pixels, 16, 16, quality: 100);
        Av1CodecBootstrap.Unregister();

        // Act
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? image);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
    }

    /// <summary>驗證未註冊 AV1 軟體編解碼器時，NextGenImageCodec.EncodeAvif 拋出明確 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_Av1CodecUnregistered_When_NextGenEncodeAvif_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        byte[] rgba = MakeSolidRgba(16, 16, 10, 20, 30).RgbaPixels;
        Av1CodecBootstrap.Unregister();

        // Act
        Action act = () => NextGenImageCodec.EncodeAvif(rgba, 16, 16, quality: 90);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證未註冊 AV1 軟體編解碼器時，ImageCodec.TryDecode SoftwareOnly 回傳 AVIF_CODEC_NOT_REGISTERED 錯誤。</summary>
    [TestMethod]
    public void Given_Av1CodecUnregistered_When_ImageCodecTryDecodeSoftwareOnly_Then_ReportsNotRegisteredError()
    {
        // Arrange
        byte[] avif = AvifCodec.EncodeAvif(MakeSolidRgba(16, 16, 200, 100, 50).Pixels, 16, 16, quality: 100);
        Av1CodecBootstrap.Unregister();
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);

        // Act
        bool ok = ImageCodec.TryDecode(avif, in options, out RgbaImage? image, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "AVIF_CODEC_NOT_REGISTERED");
    }

    /// <summary>驗證註冊 Mock ISoftwareImageCodec 後，ImageCodec.TryOpenAnimation 會正確委派至該 Mock。</summary>
    [TestMethod]
    public void Given_MockSoftwareCodecRegistered_When_TryOpenAnimation_Then_DelegatesToMock()
    {
        // Arrange
        byte[] avif = AvifCodec.EncodeAvif(MakeSolidRgba(16, 16, 12, 34, 56).Pixels, 16, 16, quality: 100);
        IAnimatedImageDecoder mockDecoder = Substitute.For<IAnimatedImageDecoder>();
        ISoftwareImageCodec mockCodec = Substitute.For<ISoftwareImageCodec>();
        mockCodec.Format.Returns(ImageFormat.Avif);
        mockCodec.TryOpenAnimation(Arg.Any<ReadOnlyMemory<byte>>(), out Arg.Any<IAnimatedImageDecoder?>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                call[1] = mockDecoder;
                call[2] = null;
                return true;
            });
        ImageCodec.RegisterSoftwareCodec(mockCodec);

        // Act
        bool ok = ImageCodec.TryOpenAnimation(avif, out IAnimatedImageDecoder? actual, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreSame(mockDecoder, actual);
        mockCodec.Received(1).TryOpenAnimation(Arg.Any<ReadOnlyMemory<byte>>(), out Arg.Any<IAnimatedImageDecoder?>(), out Arg.Any<string?>());
    }

    /// <summary>驗證 VideoCodecRegistry 在註冊 Av1 後可建立 av01 解碼器，且未知 FourCC 回傳 false。</summary>
    [TestMethod]
    public void Given_Av1CodecRegistered_When_VideoCodecRegistryTryCreateDecoder_Then_CreatesAv1Decoder()
    {
        // Arrange
        Av1CodecBootstrap.Register();

        // Act
        bool ok = VideoCodecRegistry.TryCreateDecoder("av01", out IVideoTrackDecoder? decoder);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoder);
        using (decoder)
            Assert.AreEqual("av01", decoder.CodecFourCc);
    }

    /// <summary>驗證 VideoCodecRegistry 面對未註冊 FourCC 時安全回傳 false。</summary>
    [TestMethod]
    public void Given_UnknownFourCc_When_VideoCodecRegistryTryCreateDecoder_Then_ReturnsFalse()
    {
        // Arrange
        const string unknownFourCc = "zzzz";

        // Act
        bool ok = VideoCodecRegistry.TryCreateDecoder(unknownFourCc, out IVideoTrackDecoder? decoder);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoder);
    }

    /// <summary>驗證 VideoCodecRegistry.Register 傳入 null 時拋出 ArgumentNullException（反面測試）。</summary>
    [TestMethod]
    public void Given_NullFactory_When_VideoCodecRegistryRegister_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IVideoTrackDecoderFactory? nullFactory = null;

        // Act
        Action act = () => VideoCodecRegistry.Register(nullFactory!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 VideoCodecRegistry 註冊自訂 Mock 工廠後可取消註冊且不再建立實例。</summary>
    [TestMethod]
    public void Given_CustomVideoFactoryUnregistered_When_TryCreateDecoder_Then_ReturnsFalse()
    {
        // Arrange
        IVideoTrackDecoderFactory mockFactory = Substitute.For<IVideoTrackDecoderFactory>();
        mockFactory.CodecFourCc.Returns("mock");
        VideoCodecRegistry.Register(mockFactory);
        bool removed = VideoCodecRegistry.Unregister("mock");

        // Act
        bool ok = VideoCodecRegistry.TryCreateDecoder("mock", out IVideoTrackDecoder? decoder);

        // Assert
        Assert.IsTrue(removed);
        Assert.IsFalse(ok);
        Assert.IsNull(decoder);
        mockFactory.DidNotReceive().CreateDecoder();
    }

    // ───────────────────────── AVIS 序列編解碼與串流 ─────────────────────────

    /// <summary>驗證 3 幀無損含 Alpha 之 avis 序列透過 ImageCodec.TryDecodeAnimated 可精確還原 RGBA、延遲與循環次數。</summary>
    [TestMethod]
    public void Given_ThreeLosslessFramesWithAlpha_When_EncodeAndDecodeAvisAnimated_Then_RestoresExactPixelsAndTiming()
    {
        // Arrange
        ImageFrame[] srcFrames = MakeThreeColorFrames(16, 16, withAlpha: true);
        byte[] avis = AvifCodec.EncodeAvifAnimated(srcFrames, loopCount: 2, quality: 100);

        // Act
        bool ok = ImageCodec.TryDecodeAnimated(avis, out AnimatedImage? animated, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(animated);
        Assert.AreEqual(16, animated.Width);
        Assert.AreEqual(16, animated.Height);
        Assert.AreEqual(2, animated.LoopCount);
        Assert.AreEqual(3, animated.Frames.Count);
        Assert.AreEqual(40, animated.Frames[0].DelayMs);
        Assert.AreEqual(80, animated.Frames[1].DelayMs);
        Assert.AreEqual(120, animated.Frames[2].DelayMs);
        CollectionAssert.AreEqual(srcFrames[0].Image.RgbaPixels, animated.Frames[0].Image.RgbaPixels);
        CollectionAssert.AreEqual(srcFrames[1].Image.RgbaPixels, animated.Frames[1].Image.RgbaPixels);
        CollectionAssert.AreEqual(srcFrames[2].Image.RgbaPixels, animated.Frames[2].Image.RgbaPixels);
    }

    /// <summary>驗證 ImageCodec.TryOpenAnimation 對 avis 回傳 Av1SequenceDecoder，且對 GIF 回傳 BufferedAnimatedImageDecoder。</summary>
    [TestMethod]
    public void Given_AvisBytes_When_ImageCodecTryOpenAnimation_Then_ReturnsAv1SequenceDecoder()
    {
        // Arrange
        byte[] avis = AvifCodec.EncodeAvifAnimated(MakeThreeColorFrames(16, 16), loopCount: 0, quality: 100);

        // Act
        bool ok = ImageCodec.TryOpenAnimation(avis, out IAnimatedImageDecoder? decoder, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsInstanceOfType<Av1SequenceDecoder>(decoder);
        using (decoder)
        {
            Assert.AreEqual(3, decoder!.FrameCount);
            Assert.AreEqual(0, decoder.LoopCount);
        }
    }

    /// <summary>驗證 GIF 動畫透過統一 ImageCodec.TryOpenAnimation 會回傳緩衝式逐幀解碼器。</summary>
    [TestMethod]
    public void Given_GifBytes_When_ImageCodecTryOpenAnimation_Then_ReturnsBufferedAnimatedImageDecoder()
    {
        // Arrange
        byte[] gif = GifEncoder.EncodeAnimated(MakeThreeColorFrames(8, 8), loopCount: 0);

        // Act
        bool ok = ImageCodec.TryOpenAnimation(gif, out IAnimatedImageDecoder? decoder, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsInstanceOfType<BufferedAnimatedImageDecoder>(decoder);
        using (decoder)
            Assert.AreEqual(3, decoder!.FrameCount);
    }

    /// <summary>驗證 Av1SequenceDecoder 讀完最後一幀後回傳 false，且 Reset() 後可重新讀出第 0 幀。</summary>
    [TestMethod]
    public void Given_ExhaustedSequenceDecoder_When_ResetAndReadFirstFrame_Then_RestoresFirstFrame()
    {
        // Arrange
        ImageFrame[] srcFrames = MakeThreeColorFrames(16, 16);
        byte[] avis = AvifCodec.EncodeAvifAnimated(srcFrames, loopCount: 0, quality: 100);
        Assert.IsTrue(Av1SequenceDecoder.TryOpen(avis, out Av1SequenceDecoder? decoder, out _));
        using (decoder)
        {
            while (decoder!.TryReadNextFrame(out _)) { }

            // Act
            decoder.Reset();
            bool readOk = decoder.TryReadNextFrame(out ImageFrame firstAgain);

            // Assert
            Assert.IsTrue(readOk);
            CollectionAssert.AreEqual(srcFrames[0].Image.RgbaPixels, firstAgain.Image.RgbaPixels);
        }
    }

    /// <summary>驗證 Av1SequenceDecoder 在 Dispose 後呼叫 TryReadNextFrame 拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedSequenceDecoder_When_TryReadNextFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        byte[] avis = AvifCodec.EncodeAvifAnimated(MakeThreeColorFrames(16, 16), loopCount: 0, quality: 100);
        Assert.IsTrue(Av1SequenceDecoder.TryOpen(avis, out Av1SequenceDecoder? decoder, out _));
        decoder!.Dispose();

        // Act
        Action act = () => decoder.TryReadNextFrame(out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 Av1SequenceDecoder 面對無效 AV1 OBU 樣本時誠實失敗且不輸出損毀像素（反面測試）。</summary>
    [TestMethod]
    public void Given_AvisWithInvalidObuSamples_When_DecodeAnimated_Then_ReturnsFalseHonestly()
    {
        // Arrange
        byte[] dummyCfg = [0x81, 0x0C, 0x0C, 0x00];
        Imaging.NextGen.IsoBmffTrackFrameInput[] badFrames =
        [
            new([0xDE, 0xAD, 0xBE, 0xEF], null, DelayMs: 50),
            new([0xCA, 0xFE, 0xBA, 0xBE], null, DelayMs: 50)
        ];
        byte[] badAvis = Imaging.NextGen.IsoBmffTrackBuilder.BuildAvifSequenceContainer(16, 16, dummyCfg, badFrames);

        // Act
        bool ok = AvifCodec.TryDecodeAvifAnimated(badAvis, out AnimatedImage? animated, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(animated);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "AVIF_DECODE_FAILED");
    }

    // ───────────────────────── Av1VideoTrackDecoder ─────────────────────────

    /// <summary>驗證 Av1VideoTrackDecoder 可正確設定並解碼單一 AV1 OBU 封包。</summary>
    [TestMethod]
    public void Given_ConfiguredAv1VideoTrackDecoder_When_TryDecodeFrame_Then_RestoresExactPixels()
    {
        // Arrange
        RgbaImage src = MakeSolidRgba(16, 16, 80, 160, 240);
        byte[] obu = Av1IntraEncoder.EncodeRgbaToObuStream(src.Pixels, 16, 16, 100, out byte[] av1C, out _, stillPicture: false);
        using var decoder = new Av1VideoTrackDecoder();
        Assert.IsTrue(decoder.TryConfigure(new VideoTrackConfig("av01", 16, 16, av1C)));

        // Act
        bool ok = decoder.TryDecodeFrame(obu, out RgbaImage? frame);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(frame);
        CollectionAssert.AreEqual(src.RgbaPixels, frame.RgbaPixels);
    }

    /// <summary>驗證 Av1VideoTrackDecoder.TryDecodeAlphaPlane 可將單色 AV1 封包套用至目標 Alpha 通道。</summary>
    [TestMethod]
    public void Given_AlphaObuPacket_When_TryDecodeAlphaPlane_Then_AppliesAlphaToTarget()
    {
        // Arrange
        RgbaImage src = MakeSolidRgba(16, 16, 200, 100, 50, a: 123);
        byte[] alphaObu = Av1IntraEncoder.EncodeAlphaToObuStream(src.Pixels, 16, 16, out _, stillPicture: false);
        RgbaImage target = MakeSolidRgba(16, 16, 200, 100, 50, a: 255);
        using var decoder = new Av1VideoTrackDecoder();

        // Act
        bool ok = decoder.TryDecodeAlphaPlane(alphaObu, target);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(123, target.RgbaPixels[3]);
    }

    /// <summary>驗證 Av1VideoTrackDecoder 傳入非 av01 FourCC 時 TryConfigure 回傳 false。</summary>
    [TestMethod]
    public void Given_NonAv1Config_When_Av1VideoTrackDecoderTryConfigure_Then_ReturnsFalse()
    {
        // Arrange
        using var decoder = new Av1VideoTrackDecoder();

        // Act
        bool ok = decoder.TryConfigure(new VideoTrackConfig("hvc1", 16, 16, ReadOnlyMemory<byte>.Empty));

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Av1VideoTrackDecoder 在 Dispose 後呼叫 TryDecodeFrame 拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedAv1VideoTrackDecoder_When_TryDecodeFrame_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var decoder = new Av1VideoTrackDecoder();
        decoder.Dispose();

        // Act
        Action act = () => decoder.TryDecodeFrame([0x12, 0x00], out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }
}
