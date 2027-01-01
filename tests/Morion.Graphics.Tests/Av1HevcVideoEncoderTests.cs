using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證純託管 <see cref="Av1VideoFrameEncoder"/> 與 <see cref="HevcVideoFrameEncoder"/>（<c>hvc1</c>／<c>hev1</c>）
/// 透過 <see cref="StreamingMp4Muxer"/> 與 <see cref="VideoReader"/> 之完整編解碼往返、像素格式轉換、
/// <see cref="VideoEncoderRegistry"/> 優先權與退回行為，以及各項邊界／反面防禦。
/// </summary>
[TestClass]
public sealed class Av1HevcVideoEncoderTests
{
    private const int TestWidth = 32;
    private const int TestHeight = 32;
    private readonly List<IVideoFrameEncoderFactory> _tempFactories = [];

    [TestInitialize]
    public void Setup()
    {
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
    }

    [TestCleanup]
    public void Cleanup()
    {
        for (int i = 0; i < _tempFactories.Count; i++)
            VideoEncoderRegistry.Unregister(_tempFactories[i]);
        _tempFactories.Clear();

        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
    }

    #region AV1 與 HEVC MP4 完整往返測試

    /// <summary>驗證 AV1 有損編碼經 StreamingMp4Muxer（UpdateCodecConfig）封裝後，可由 VideoReader 正確讀回且畫質達標。</summary>
    [TestMethod]
    public void Given_Av1LossyFrames_When_MuxedAndReadWithVideoReader_Then_DecodesAllFramesWithAcceptablePsnr()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 0), CreateGradientImage(TestWidth, TestHeight, 37)];
        var config = new VideoEncodeConfig("av01", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 80);

        // Act
        List<RgbaImage> decoded = RoundTripThroughMp4(new Av1VideoFrameEncoder(), config, sources);

        // Assert
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.IsTrue(report.PsnrDb >= 24.0, $"AV1 lossy frame {i} PSNR too low: {report.PsnrDb:F2} dB");
        }
    }

    /// <summary>驗證 AV1 無損編碼（Quality=100）經 StreamingMp4Muxer 封裝並由 VideoReader 解碼後，RGB 像素完全位元一致。</summary>
    [TestMethod]
    public void Given_Av1LosslessFrames_When_MuxedAndReadWithVideoReader_Then_RoundTripsExactRgbPixels()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 11), CreateGradientImage(TestWidth, TestHeight, 73)];
        var config = new VideoEncodeConfig("av01", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 100);

        // Act
        List<RgbaImage> decoded = RoundTripThroughMp4(new Av1VideoFrameEncoder(), config, sources);

        // Assert
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.AreEqual(0, report.MaxDiff, $"AV1 lossless frame {i} max diff={report.MaxDiff}, psnr={report.PsnrDb:F2}");
        }
    }

    /// <summary>驗證 HEVC hvc1 有損編碼經 StreamingMp4Muxer（UpdateCodecConfig）封裝後，可由 VideoReader 正確讀回且畫質達標。</summary>
    [TestMethod]
    public void Given_HevcHvc1LossyFrames_When_MuxedAndReadWithVideoReader_Then_DecodesAllFramesWithAcceptablePsnr()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 5), CreateGradientImage(TestWidth, TestHeight, 41)];
        var config = new VideoEncodeConfig("hvc1", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 80);

        // Act
        List<RgbaImage> decoded = RoundTripThroughMp4(new HevcVideoFrameEncoder("hvc1"), config, sources);

        // Assert
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.IsTrue(report.PsnrDb >= 24.0, $"HEVC hvc1 lossy frame {i} PSNR too low: {report.PsnrDb:F2} dB");
        }
    }

    /// <summary>驗證 HEVC hvc1 無損編碼（Quality=100）經 StreamingMp4Muxer 封裝並由 VideoReader 解碼後，RGB 像素完全位元一致。</summary>
    [TestMethod]
    public void Given_HevcHvc1LosslessFrames_When_MuxedAndReadWithVideoReader_Then_RoundTripsExactRgbPixels()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 19), CreateGradientImage(TestWidth, TestHeight, 89)];
        var config = new VideoEncodeConfig("hvc1", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 100);

        // Act
        List<RgbaImage> decoded = RoundTripThroughMp4(new HevcVideoFrameEncoder("hvc1"), config, sources);

        // Assert
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.AreEqual(0, report.MaxDiff, $"HEVC hvc1 lossless frame {i} max diff={report.MaxDiff}");
        }
    }

    /// <summary>驗證 HEVC hev1 有損編碼包含帶內 VPS／SPS／PPS，且可直接以 hev1 封裝至 MP4 並由 VideoReader 正確讀回。</summary>
    [TestMethod]
    public void Given_HevcHev1LossyFrames_When_EncodedAndReadWithVideoReader_Then_ContainsInBandParameterSetsAndDecodes()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 7), CreateGradientImage(TestWidth, TestHeight, 53)];
        var config = new VideoEncodeConfig("hev1", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 80);

        // Act
        using var encoder = new HevcVideoFrameEncoder("hev1");
        Assert.IsTrue(encoder.TryConfigure(in config));
        bool encodedFirst = encoder.TryEncodeFrame(sources[0].Pixels, 0, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame firstPacket);
        bool hasInBandVpsSpsPps = ContainsLengthPrefixedNalType(firstPacket.Payload.Span, 32)
            && ContainsLengthPrefixedNalType(firstPacket.Payload.Span, 33)
            && ContainsLengthPrefixedNalType(firstPacket.Payload.Span, 34);
        List<RgbaImage> decoded = RoundTripThroughMp4(new HevcVideoFrameEncoder("hev1"), config, sources);

        // Assert
        Assert.IsTrue(encodedFirst);
        Assert.IsTrue(hasInBandVpsSpsPps);
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.IsTrue(report.PsnrDb >= 24.0, $"HEVC hev1 lossy frame {i} PSNR too low: {report.PsnrDb:F2} dB");
        }
    }

    /// <summary>驗證 HEVC hev1 無損編碼（Quality=100）可直接以 hev1 封裝至 MP4 並由 VideoReader 解碼後 RGB 像素完全一致。</summary>
    [TestMethod]
    public void Given_HevcHev1LosslessFrames_When_EncodedAndReadWithVideoReader_Then_RoundTripsExactRgbPixels()
    {
        // Arrange
        RgbaImage[] sources = [CreateGradientImage(TestWidth, TestHeight, 23), CreateGradientImage(TestWidth, TestHeight, 97)];
        var config = new VideoEncodeConfig("hev1", TestWidth, TestHeight, FpsNumerator: 30, FpsDenominator: 1, Quality: 100);

        // Act
        List<RgbaImage> decoded = RoundTripThroughMp4(new HevcVideoFrameEncoder("hev1"), config, sources);

        // Assert
        Assert.AreEqual(sources.Length, decoded.Count);
        for (int i = 0; i < sources.Length; i++)
        {
            ImageQualityReport report = ImageQualityMetrics.Compute(decoded[i], sources[i], includeAlpha: false);
            Assert.AreEqual(0, report.MaxDiff, $"HEVC hev1 lossless frame {i} max diff={report.MaxDiff}");
        }
    }

    #endregion

    #region 像素格式轉換測試

    /// <summary>驗證 AV1 無損編碼器可正確轉換 BGRA8888／BGR888／RGB888／Gray8（含列跨距填補）並精確往返。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Bgra8888)]
    [DataRow(PixelFormat.Bgr888)]
    [DataRow(PixelFormat.Rgb888)]
    [DataRow(PixelFormat.Gray8)]
    public void Given_NonRgbaInputFormat_When_Av1EncodesLosslessWithStride_Then_RoundTripsExactExpectedRgb(PixelFormat format)
    {
        // Arrange
        RgbaImage expected = CreateGradientImage(TestWidth, TestHeight, 17, grayscale: format == PixelFormat.Gray8);
        byte[] input = ConvertToStridedBuffer(expected, format, extraRowBytes: 16, out int rowBytes);
        var config = new VideoEncodeConfig("av01", TestWidth, TestHeight, Quality: 100, InputFormat: format);
        using var encoder = new Av1VideoFrameEncoder();
        Assert.IsTrue(encoder.TryConfigure(in config));

        // Act
        bool ok = encoder.TryEncodeFrame(input, rowBytes, format, 0, true, out EncodedVideoFrame packet);
        RgbaImage? decoded = DecodeSingleFrame("av01", TestWidth, TestHeight, encoder.CodecConfiguration, packet.Payload);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, expected, includeAlpha: false);
        Assert.AreEqual(0, report.MaxDiff, $"AV1 format {format} max diff={report.MaxDiff}");
    }

    /// <summary>驗證 HEVC 無損編碼器可正確轉換 BGRA8888／BGR888／RGB888／Gray8（含列跨距填補）並精確往返。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Bgra8888)]
    [DataRow(PixelFormat.Bgr888)]
    [DataRow(PixelFormat.Rgb888)]
    [DataRow(PixelFormat.Gray8)]
    public void Given_NonRgbaInputFormat_When_HevcEncodesLosslessWithStride_Then_RoundTripsExactExpectedRgb(PixelFormat format)
    {
        // Arrange
        RgbaImage expected = CreateGradientImage(TestWidth, TestHeight, 29, grayscale: format == PixelFormat.Gray8);
        byte[] input = ConvertToStridedBuffer(expected, format, extraRowBytes: 12, out int rowBytes);
        var config = new VideoEncodeConfig("hvc1", TestWidth, TestHeight, Quality: 100, InputFormat: format);
        using var encoder = new HevcVideoFrameEncoder("hvc1");
        Assert.IsTrue(encoder.TryConfigure(in config));

        // Act
        bool ok = encoder.TryEncodeFrame(input, rowBytes, format, 0, true, out EncodedVideoFrame packet);
        RgbaImage? decoded = DecodeSingleFrame("hvc1", TestWidth, TestHeight, encoder.CodecConfiguration, packet.Payload);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        ImageQualityReport report = ImageQualityMetrics.Compute(decoded, expected, includeAlpha: false);
        Assert.AreEqual(0, report.MaxDiff, $"HEVC format {format} max diff={report.MaxDiff}");
    }

    #endregion

    #region VideoEncoderRegistry 優先權與退回測試

    /// <summary>驗證 Av1CodecBootstrap 與 HevcCodecBootstrap 正確註冊 av01／hvc1／hev1 軟體編碼器且優先權為 DefaultSoftwarePriority。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    [DataRow("hev1")]
    public void Given_BootstrappedCodecs_When_PreferHardwareFalseWithMockHardwareRegistered_Then_SelectsPureManagedSoftwareEncoder(string fourCc)
    {
        // Arrange
        IVideoFrameEncoder mockHwEncoder = Substitute.For<IVideoFrameEncoder>();
        mockHwEncoder.CodecFourCc.Returns(fourCc);
        mockHwEncoder.IsHardwareAccelerated.Returns(true);
        mockHwEncoder.TryConfigure(in Arg.Any<VideoEncodeConfig>()).Returns(true);

        IVideoFrameEncoderFactory mockHwFactory = Substitute.For<IVideoFrameEncoderFactory>();
        mockHwFactory.CodecFourCc.Returns(fourCc);
        mockHwFactory.IsHardwareAccelerated.Returns(true);
        mockHwFactory.CreateEncoder().Returns(mockHwEncoder);
        VideoEncoderRegistry.Register(mockHwFactory, VideoEncoderRegistry.DefaultHardwarePriority);
        _tempFactories.Add(mockHwFactory);

        var config = new VideoEncodeConfig(fourCc, TestWidth, TestHeight, PreferHardware: false);

        // Act
        bool created = VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        using (encoder)
        {
            Assert.IsNotNull(encoder);
            Assert.IsFalse(encoder.IsHardwareAccelerated);
            Assert.AreEqual(fourCc, encoder.CodecFourCc);
            mockHwFactory.DidNotReceive().CreateEncoder();
        }
    }

    /// <summary>驗證高優先權硬體編碼器在 PreferHardware=true 下會優先勝出，而 Bootstrap.Unregister 不會誤刪該硬體工廠。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    [DataRow("hev1")]
    public void Given_HardwareAndSoftwareRegistered_When_UnregisteringSoftwareBootstrap_Then_HardwareRemainsRegistered(string fourCc)
    {
        // Arrange
        IVideoFrameEncoder mockHwEncoder = Substitute.For<IVideoFrameEncoder>();
        mockHwEncoder.CodecFourCc.Returns(fourCc);
        mockHwEncoder.IsHardwareAccelerated.Returns(true);
        mockHwEncoder.TryConfigure(in Arg.Any<VideoEncodeConfig>()).Returns(true);

        IVideoFrameEncoderFactory mockHwFactory = Substitute.For<IVideoFrameEncoderFactory>();
        mockHwFactory.CodecFourCc.Returns(fourCc);
        mockHwFactory.IsHardwareAccelerated.Returns(true);
        mockHwFactory.CreateEncoder().Returns(mockHwEncoder);
        VideoEncoderRegistry.Register(mockHwFactory, VideoEncoderRegistry.DefaultHardwarePriority);
        _tempFactories.Add(mockHwFactory);

        // Act
        if (fourCc == "av01") Av1CodecBootstrap.Unregister();
        else HevcCodecBootstrap.Unregister();
        bool stillRegistered = VideoEncoderRegistry.IsRegistered(fourCc);
        bool created = VideoEncoderRegistry.TryCreateEncoder(fourCc, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(stillRegistered);
        Assert.IsTrue(created);
        Assert.AreSame(mockHwEncoder, encoder);
    }

    #endregion

    #region 反面與邊界測試

    /// <summary>驗證 AV1 與 HEVC 編碼器在尺寸無效時 TryConfigure 應回傳 false。</summary>
    [TestMethod]
    [DataRow("av01", 0, 16)]
    [DataRow("av01", 16, -4)]
    [DataRow("av01", 65537, 16)]
    [DataRow("hvc1", 0, 16)]
    [DataRow("hvc1", 16, -4)]
    [DataRow("hvc1", 65537, 16)]
    [DataRow("hev1", 0, 16)]
    public void Given_InvalidDimensions_When_TryConfigure_Then_ReturnsFalse(string fourCc, int width, int height)
    {
        // Arrange
        using IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        var config = new VideoEncodeConfig(fourCc, width, height);

        // Act
        bool configured = encoder.TryConfigure(in config);

        // Assert
        Assert.IsFalse(configured);
    }

    /// <summary>驗證未組態之 AV1 與 HEVC 編碼器呼叫 TryEncodeFrame 時應回傳 false。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    [DataRow("hev1")]
    public void Given_UnconfiguredEncoder_When_TryEncodeFrame_Then_ReturnsFalse(string fourCc)
    {
        // Arrange
        using IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        byte[] pixels = new byte[TestWidth * TestHeight * 4];

        // Act
        bool encoded = encoder.TryEncodeFrame(pixels, 0, PixelFormat.Rgba8888, 0, true, out EncodedVideoFrame packet);

        // Assert
        Assert.IsFalse(encoded);
        Assert.IsTrue(packet.Payload.IsEmpty);
    }

    /// <summary>驗證 AV1 與 HEVC 編碼器在 Dispose 後呼叫 TryConfigure／TryEncodeFrame／TryFlush 應拋出 ObjectDisposedException。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    [DataRow("hev1")]
    public void Given_DisposedEncoder_When_InvokingMethods_Then_ThrowsObjectDisposedException(string fourCc)
    {
        // Arrange
        IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        var config = new VideoEncodeConfig(fourCc, TestWidth, TestHeight);
        byte[] pixels = new byte[TestWidth * TestHeight * 4];
        encoder.Dispose();
        encoder.Dispose(); // idempotent

        // Act
        Action configureAct = () => encoder.TryConfigure(in config);
        Action encodeAct = () => encoder.TryEncodeFrame(pixels, 0, PixelFormat.Rgba8888, 0, true, out _);
        Action flushAct = () => encoder.TryFlush(out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(configureAct);
        Assert.ThrowsException<ObjectDisposedException>(encodeAct);
        Assert.ThrowsException<ObjectDisposedException>(flushAct);
    }

    /// <summary>驗證不支援之像素格式於 TryConfigure 與 TryEncodeFrame 皆會安全回傳 false。</summary>
    [TestMethod]
    [DataRow("av01", PixelFormat.Rgb565)]
    [DataRow("av01", PixelFormat.RgbaF32)]
    [DataRow("hvc1", PixelFormat.Rgb565)]
    [DataRow("hvc1", (PixelFormat)255)]
    [DataRow("hev1", PixelFormat.Alpha8)]
    public void Given_UnsupportedPixelFormat_When_ConfiguringOrEncoding_Then_ReturnsFalse(string fourCc, PixelFormat unsupported)
    {
        // Arrange
        using IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        var badConfig = new VideoEncodeConfig(fourCc, TestWidth, TestHeight, InputFormat: unsupported);
        var goodConfig = new VideoEncodeConfig(fourCc, TestWidth, TestHeight, InputFormat: PixelFormat.Rgba8888);
        byte[] pixels = new byte[TestWidth * TestHeight * 16];

        // Act
        bool configOk = encoder.TryConfigure(in badConfig);
        bool validConfigOk = encoder.TryConfigure(in goodConfig);
        bool encodeOk = encoder.TryEncodeFrame(pixels, 0, unsupported, 0, true, out _);

        // Assert
        Assert.IsFalse(configOk);
        Assert.IsTrue(validConfigOk);
        Assert.IsFalse(encodeOk);
    }

    /// <summary>驗證 HevcVideoFrameEncoder 建構子拒絕不支援之 FourCC（反面測試）。</summary>
    [TestMethod]
    public void Given_UnsupportedFourCc_When_ConstructingHevcVideoFrameEncoder_Then_ThrowsArgumentException()
    {
        // Arrange
        const string invalidFourCc = "avc1";

        // Act
        Action act = () => _ = new HevcVideoFrameEncoder(invalidFourCc);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證純託管 All-Intra 編碼器呼叫 TryFlush 時回傳 false。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    public void Given_ConfiguredIntraEncoder_When_TryFlush_Then_ReturnsFalse(string fourCc)
    {
        // Arrange
        using IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        var config = new VideoEncodeConfig(fourCc, TestWidth, TestHeight);
        Assert.IsTrue(encoder.TryConfigure(in config));

        // Act
        bool flushed = encoder.TryFlush(out EncodedVideoFrame packet);

        // Assert
        Assert.IsFalse(flushed);
        Assert.IsTrue(packet.Payload.IsEmpty);
    }

    /// <summary>驗證 AV1 與 HEVC 編碼器在負值 rowBytes 時回傳 false（反面測試）。</summary>
    [TestMethod]
    [DataRow("av01")]
    [DataRow("hvc1")]
    [DataRow("hev1")]
    public void Given_NegativeRowBytes_When_TryEncodeFrame_Then_ReturnsFalse(string fourCc)
    {
        // Arrange
        using IVideoFrameEncoder encoder = CreateEncoder(fourCc);
        var config = new VideoEncodeConfig(fourCc, TestWidth, TestHeight);
        byte[] pixels = new byte[TestWidth * TestHeight * 4];
        Assert.IsTrue(encoder.TryConfigure(in config));

        // Act
        bool ok = encoder.TryEncodeFrame(pixels, -16, PixelFormat.Rgba8888, 0, true, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    #endregion

    private static IVideoFrameEncoder CreateEncoder(string fourCc) => fourCc switch
    {
        "av01" => Av1VideoFrameEncoderFactory.Instance.CreateEncoder(),
        "hvc1" => HevcVideoFrameEncoderFactory.Hvc1Instance.CreateEncoder(),
        "hev1" => HevcVideoFrameEncoderFactory.Hev1Instance.CreateEncoder(),
        _ => throw new ArgumentOutOfRangeException(nameof(fourCc))
    };

    private static List<RgbaImage> RoundTripThroughMp4(
        IVideoFrameEncoder encoder,
        in VideoEncodeConfig config,
        RgbaImage[] frames)
    {
        byte[] mp4;
        using (encoder)
        {
            Assert.IsTrue(encoder.TryConfigure(in config));
            using var ms = new MemoryStream();
            using (var muxer = new StreamingMp4Muxer(ms, config.CodecFourCc, config.Width, config.Height, 1000, leaveOpen: true))
            {
                for (int i = 0; i < frames.Length; i++)
                {
                    Assert.IsTrue(encoder.TryEncodeFrame(frames[i].Pixels, 0, PixelFormat.Rgba8888, i * 33L, i == 0, out EncodedVideoFrame pkt));
                    if (i == 0 && !pkt.CodecConfiguration.IsEmpty)
                        muxer.UpdateCodecConfig(pkt.CodecConfiguration.Span);
                    muxer.WriteSample(pkt.Payload.Span, durationTicks: 33, isKeyFrame: pkt.IsKeyFrame);
                }
                muxer.Flush();
            }
            mp4 = ms.ToArray();
        }

        Assert.IsTrue(VideoReader.TryOpen(mp4, out VideoReader? reader, out string? error), error);
        var results = new List<RgbaImage>(frames.Length);
        using (reader)
        {
            Assert.AreEqual(config.CodecFourCc, reader.StreamInfo.CodecFourCc);
            while (reader.TryReadNextFrame(out VideoFrame? frame))
                results.Add(frame.Image);
        }
        return results;
    }

    private static RgbaImage? DecodeSingleFrame(
        string fourCc,
        int width,
        int height,
        ReadOnlyMemory<byte> codecConfig,
        ReadOnlyMemory<byte> payload)
    {
        Assert.IsTrue(VideoCodecRegistry.TryCreateDecoder(fourCc, out IVideoTrackDecoder? decoder));
        using (decoder)
        {
            var trackCfg = new VideoTrackConfig(fourCc, width, height, codecConfig);
            Assert.IsTrue(decoder.TryConfigure(in trackCfg));
            Assert.IsTrue(decoder.TryDecodeFrame(payload.Span, out RgbaImage? image));
            return image;
        }
    }

    private static RgbaImage CreateGradientImage(int width, int height, int seed, bool grayscale = false)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                byte r = (byte)Math.Clamp((x * 5) + (y * 2) + (seed & 31), 0, 255);
                if (grayscale)
                {
                    rgba[i] = r;
                    rgba[i + 1] = r;
                    rgba[i + 2] = r;
                }
                else
                {
                    rgba[i] = r;
                    rgba[i + 1] = (byte)Math.Clamp((y * 6) + (x * 1) + ((seed * 3) & 31), 0, 255);
                    rgba[i + 2] = (byte)Math.Clamp(220 - (x * 4) - (y * 2) + (seed & 31), 0, 255);
                }
                rgba[i + 3] = 255;
            }
        }
        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
    }

    private static byte[] ConvertToStridedBuffer(
        RgbaImage source,
        PixelFormat targetFormat,
        int extraRowBytes,
        out int rowBytes)
    {
        var srcInfo = new PixmapInfo(source.Width, source.Height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied);
        var dstInfo = new PixmapInfo(source.Width, source.Height, targetFormat, AlphaType.Unpremultiplied);
        rowBytes = dstInfo.MinimumRowBytes + extraRowBytes;
        var buffer = new byte[rowBytes * source.Height];
        buffer.AsSpan().Fill(0xAB);
        PixelConverter.Convert(source.Pixels, in srcInfo, buffer, in dstInfo, source.Width * 4, rowBytes);
        return buffer;
    }

    private static bool ContainsLengthPrefixedNalType(ReadOnlySpan<byte> accessUnit, int expectedNalType)
    {
        int pos = 0;
        while (4 <= accessUnit.Length - pos)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(accessUnit.Slice(pos, 4));
            pos += 4;
            if (len < 2 || len > (uint)(accessUnit.Length - pos))
                return false;
            int nalType = (accessUnit[pos] >> 1) & 0x3F;
            if (nalType == expectedNalType)
                return true;
            pos += (int)len;
        }
        return false;
    }
}
