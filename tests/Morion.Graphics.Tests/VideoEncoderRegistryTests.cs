using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <see cref="VideoEncoderRegistry"/> 之註冊、優先權排序、硬體／軟體退回、資源處置，
/// 以及 <see cref="StreamingMp4Muxer.UpdateCodecConfig"/> 之組態更新與生命週期防禦。
/// </summary>
[TestClass]
public sealed class VideoEncoderRegistryTests
{
    private readonly List<string> _registeredCodecs = [];

    [TestCleanup]
    public void Cleanup()
    {
        for (int i = 0; i < _registeredCodecs.Count; i++)
            VideoEncoderRegistry.Unregister(_registeredCodecs[i]);
        _registeredCodecs.Clear();
    }

    /// <summary>驗證預設註冊優先權下，硬體編碼器工廠優先於軟體編碼器工廠（正面測試）。</summary>
    [TestMethod]
    public void Given_HardwareAndSoftwareFactoriesWithDefaultPriority_When_TryCreateEncoder_Then_ReturnsHardwareEncoderFirst()
    {
        // Arrange
        const string codec = "ve01";
        TrackCodec(codec);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoderFactory swFactory = CreateFactorySubstitute(codec, isHardware: false, swEncoder);
        IVideoFrameEncoderFactory hwFactory = CreateFactorySubstitute(codec, isHardware: true, hwEncoder);
        VideoEncoderRegistry.Register(swFactory);
        VideoEncoderRegistry.Register(hwFactory);

        // Act
        bool created = VideoEncoderRegistry.TryCreateEncoder(codec, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        Assert.AreSame(hwEncoder, encoder);
    }

    /// <summary>驗證指定明確優先權時，較高優先權工廠覆寫預設順序且同優先權維持註冊先後。</summary>
    [TestMethod]
    public void Given_ExplicitPriorityFactories_When_TryCreateEncoder_Then_ReturnsHighestPriorityFactory()
    {
        // Arrange
        const string codec = "ve02";
        TrackCodec(codec);
        IVideoFrameEncoder lowEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoder highEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        IVideoFrameEncoder tieEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: true, lowEncoder), priority: 50);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, highEncoder), priority: 200);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, tieEncoder), priority: 200);

        // Act
        bool created = VideoEncoderRegistry.TryCreateEncoder(codec, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        Assert.AreSame(highEncoder, encoder);
    }

    /// <summary>驗證 RegisterIfUnset 在已存在註冊項目時回傳 false 且不會覆寫既有工廠。</summary>
    [TestMethod]
    public void Given_AlreadyRegisteredCodec_When_RegisterIfUnset_Then_ReturnsFalseAndPreservesOriginalFactory()
    {
        // Arrange
        const string codec = "ve03";
        TrackCodec(codec);
        IVideoFrameEncoder firstEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        IVideoFrameEncoder secondEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoderFactory firstFactory = CreateFactorySubstitute(codec, isHardware: false, firstEncoder);
        IVideoFrameEncoderFactory secondFactory = CreateFactorySubstitute(codec, isHardware: true, secondEncoder);
        bool firstInserted = VideoEncoderRegistry.RegisterIfUnset(firstFactory);

        // Act
        bool secondInserted = VideoEncoderRegistry.RegisterIfUnset(secondFactory);

        // Assert
        Assert.IsTrue(firstInserted);
        Assert.IsFalse(secondInserted);
        Assert.IsTrue(VideoEncoderRegistry.TryCreateEncoder(codec, out IVideoFrameEncoder? created));
        Assert.AreSame(firstEncoder, created);
    }

    /// <summary>驗證 Unregister 可移除單一工廠而不影響同 FourCC 之其餘備援工廠。</summary>
    [TestMethod]
    public void Given_TwoFactoriesForSameCodec_When_UnregisteringPrimaryFactory_Then_FallbackRemainsRegistered()
    {
        // Arrange
        const string codec = "ve04";
        TrackCodec(codec);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        IVideoFrameEncoderFactory hwFactory = CreateFactorySubstitute(codec, isHardware: true, hwEncoder);
        IVideoFrameEncoderFactory swFactory = CreateFactorySubstitute(codec, isHardware: false, swEncoder);
        VideoEncoderRegistry.Register(swFactory);
        VideoEncoderRegistry.Register(hwFactory);

        // Act
        bool removed = VideoEncoderRegistry.Unregister(hwFactory);

        // Assert
        Assert.IsTrue(removed);
        Assert.IsTrue(VideoEncoderRegistry.IsRegistered(codec));
        Assert.IsTrue(VideoEncoderRegistry.TryCreateEncoder(codec, out IVideoFrameEncoder? created));
        Assert.AreSame(swEncoder, created);
    }

    /// <summary>驗證 Unregister(codecFourCc) 移除該 FourCC 下所有工廠後 IsRegistered 回傳 false。</summary>
    [TestMethod]
    public void Given_RegisteredCodec_When_UnregisteringByFourCc_Then_CodecIsNoLongerRegistered()
    {
        // Arrange
        const string codec = "ve05";
        TrackCodec(codec);
        IVideoFrameEncoder encoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, encoder));

        // Act
        bool removed = VideoEncoderRegistry.Unregister(codec);

        // Assert
        Assert.IsTrue(removed);
        Assert.IsFalse(VideoEncoderRegistry.IsRegistered(codec));
        Assert.IsFalse(VideoEncoderRegistry.TryCreateEncoder(codec, out _));
    }

    /// <summary>驗證對 null 工廠或空白 FourCC 呼叫 Register 應拋出對應例外（反面測試）。</summary>
    [TestMethod]
    public void Given_NullFactory_When_Register_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IVideoFrameEncoderFactory? nullFactory = null;

        // Act
        Action act = () => VideoEncoderRegistry.Register(nullFactory!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證工廠之 CodecFourCc 為空白字串時呼叫 Register 應拋出 ArgumentException（反面測試）。</summary>
    [TestMethod]
    public void Given_FactoryWithWhitespaceFourCc_When_Register_Then_ThrowsArgumentException()
    {
        // Arrange
        IVideoFrameEncoderFactory invalidFactory = Substitute.For<IVideoFrameEncoderFactory>();
        invalidFactory.CodecFourCc.Returns("   ");

        // Act
        Action act = () => VideoEncoderRegistry.Register(invalidFactory);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證查詢未註冊或空白 FourCC 時安全回傳 false 且不拋出例外（反面測試）。</summary>
    [TestMethod]
    public void Given_UnregisteredOrEmptyCodec_When_TryCreateEncoder_Then_ReturnsFalse()
    {
        // Arrange
        const string missingCodec = "ve99";

        // Act
        bool createdMissing = VideoEncoderRegistry.TryCreateEncoder(missingCodec, out IVideoFrameEncoder? missingEncoder);
        bool createdBlank = VideoEncoderRegistry.TryCreateEncoder(" ", out IVideoFrameEncoder? blankEncoder);

        // Assert
        Assert.IsFalse(createdMissing);
        Assert.IsNull(missingEncoder);
        Assert.IsFalse(createdBlank);
        Assert.IsNull(blankEncoder);
    }

    /// <summary>驗證 PreferHardware 為 true 且硬體編碼器拒絕組態時，會處置硬體實例並退回至軟體編碼器。</summary>
    [TestMethod]
    public void Given_PreferHardwareTrueAndHardwareRejectsConfig_When_TryCreateConfiguredEncoder_Then_DisposesHardwareAndFallsBackToSoftware()
    {
        // Arrange
        const string codec = "ve06";
        TrackCodec(codec);
        var config = new VideoEncodeConfig(codec, 640, 360, PreferHardware: true);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: false);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, swEncoder));
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: true, hwEncoder));

        // Act
        bool created = VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        Assert.AreSame(swEncoder, encoder);
        hwEncoder.Received(1).Dispose();
        swEncoder.DidNotReceive().Dispose();
    }

    /// <summary>驗證 PreferHardware 為 false 時優先嘗試軟體編碼器，即使硬體編碼器擁有更高優先權。</summary>
    [TestMethod]
    public void Given_PreferHardwareFalseAndBothAcceptConfig_When_TryCreateConfiguredEncoder_Then_SelectsSoftwareFirst()
    {
        // Arrange
        const string codec = "ve07";
        TrackCodec(codec);
        var config = new VideoEncodeConfig(codec, 1280, 720, PreferHardware: false);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: true);
        IVideoFrameEncoderFactory hwFactory = CreateFactorySubstitute(codec, isHardware: true, hwEncoder);
        IVideoFrameEncoderFactory swFactory = CreateFactorySubstitute(codec, isHardware: false, swEncoder);
        VideoEncoderRegistry.Register(hwFactory);
        VideoEncoderRegistry.Register(swFactory);

        // Act
        bool created = VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        Assert.AreSame(swEncoder, encoder);
        hwFactory.DidNotReceive().CreateEncoder();
    }

    /// <summary>驗證 PreferHardware 為 false 且軟體編碼器拒絕組態時，會處置軟體實例並退回至硬體編碼器。</summary>
    [TestMethod]
    public void Given_PreferHardwareFalseAndSoftwareRejectsConfig_When_TryCreateConfiguredEncoder_Then_DisposesSoftwareAndFallsBackToHardware()
    {
        // Arrange
        const string codec = "ve08";
        TrackCodec(codec);
        var config = new VideoEncodeConfig(codec, 1920, 1080, PreferHardware: false);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: true);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: false);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: true, hwEncoder));
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, swEncoder));

        // Act
        bool created = VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsTrue(created);
        Assert.AreSame(hwEncoder, encoder);
        swEncoder.Received(1).Dispose();
        hwEncoder.DidNotReceive().Dispose();
    }

    /// <summary>驗證所有候選編碼器皆拒絕組態時，全部候選實例皆會被處置且回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_AllFactoriesRejectConfig_When_TryCreateConfiguredEncoder_Then_DisposesAllCandidatesAndReturnsFalse()
    {
        // Arrange
        const string codec = "ve09";
        TrackCodec(codec);
        var config = new VideoEncodeConfig(codec, 320, 240, PreferHardware: true);
        IVideoFrameEncoder hwEncoder = CreateEncoderSubstitute(codec, isHardware: true, configureResult: false);
        IVideoFrameEncoder swEncoder = CreateEncoderSubstitute(codec, isHardware: false, configureResult: false);
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: true, hwEncoder));
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: false, swEncoder));

        // Act
        bool created = VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out IVideoFrameEncoder? encoder);

        // Assert
        Assert.IsFalse(created);
        Assert.IsNull(encoder);
        hwEncoder.Received(1).Dispose();
        swEncoder.Received(1).Dispose();
    }

    /// <summary>驗證候選編碼器於 TryConfigure 拋出例外時，仍會確保處置該實例並向外傳遞例外。</summary>
    [TestMethod]
    public void Given_CandidateThrowsDuringConfigure_When_TryCreateConfiguredEncoder_Then_DisposesCandidateAndRethrows()
    {
        // Arrange
        const string codec = "ve10";
        TrackCodec(codec);
        var config = new VideoEncodeConfig(codec, 64, 64, PreferHardware: true);
        IVideoFrameEncoder throwingEncoder = Substitute.For<IVideoFrameEncoder>();
        throwingEncoder.CodecFourCc.Returns(codec);
        throwingEncoder.IsHardwareAccelerated.Returns(true);
        throwingEncoder.TryConfigure(in Arg.Any<VideoEncodeConfig>())
            .Returns(_ => throw new InvalidOperationException("Simulated configure fault."));
        VideoEncoderRegistry.Register(CreateFactorySubstitute(codec, isHardware: true, throwingEncoder));

        // Act
        Action act = () => VideoEncoderRegistry.TryCreateConfiguredEncoder(in config, out _);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        throwingEncoder.Received(1).Dispose();
    }

    /// <summary>驗證 StreamingMp4Muxer.UpdateCodecConfig 於寫入第一幀後更新 av1C 並正確寫入 moov（正面測試）。</summary>
    [TestMethod]
    public void Given_MuxerCreatedWithoutCodecConfig_When_UpdateCodecConfigBeforeFlush_Then_DemuxerReadsUpdatedConfig()
    {
        // Arrange
        using var ms = new MemoryStream();
        byte[] av1C = [0x81, 0x00, 0x0C, 0x00];
        byte[] sample = [0x12, 0x00, 0x0A, 0x04, 0x11, 0x22];
        byte[] mp4;

        // Act
        using (var muxer = new StreamingMp4Muxer(ms, "av01", 320, 240, 1000, leaveOpen: true))
        {
            muxer.WriteSample(sample, durationTicks: 33, isKeyFrame: true);
            muxer.UpdateCodecConfig(av1C);
            muxer.Flush();
        }
        mp4 = ms.ToArray();

        // Assert
        Assert.IsTrue(Mp4VideoDemuxer.TryOpen(mp4, out Mp4VideoDemuxer? demuxer, out string? error), error);
        using (demuxer)
        {
            Assert.IsNotNull(demuxer);
            CollectionAssert.AreEqual(av1C, demuxer.StreamInfo.CodecConfiguration);
        }
    }

    /// <summary>驗證 StreamingMp4Muxer.UpdateCodecConfig 在呼叫 Flush 後會拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_MuxerAlreadyFlushed_When_UpdateCodecConfig_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var muxer = new StreamingMp4Muxer(ms, "avc1", 160, 120, 90000, leaveOpen: true);
        muxer.WriteSample([0x00, 0x00, 0x00, 0x02, 0x65, 0x88], durationTicks: 3000, isKeyFrame: true);
        muxer.Flush();
        byte[] avcC = [0x01, 0x42, 0xC0, 0x1E, 0xFF, 0xE0, 0x00];

        // Act
        Action act = () => muxer.UpdateCodecConfig(avcC);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 StreamingMp4Muxer.UpdateCodecConfig 在 Dispose 後會拋出 ObjectDisposedException（反面測試）。</summary>
    [TestMethod]
    public void Given_DisposedMuxer_When_UpdateCodecConfig_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        using var ms = new MemoryStream();
        var muxer = new StreamingMp4Muxer(ms, "hvc1", 160, 120, 90000, leaveOpen: true);
        muxer.Dispose();
        byte[] hvcC = [0x01, 0x01, 0x60, 0x00];

        // Act
        Action act = () => muxer.UpdateCodecConfig(hvcC);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    private void TrackCodec(string codec) => _registeredCodecs.Add(codec);

    private static IVideoFrameEncoder CreateEncoderSubstitute(string codec, bool isHardware, bool configureResult)
    {
        IVideoFrameEncoder encoder = Substitute.For<IVideoFrameEncoder>();
        encoder.CodecFourCc.Returns(codec);
        encoder.IsHardwareAccelerated.Returns(isHardware);
        encoder.TryConfigure(in Arg.Any<VideoEncodeConfig>()).Returns(configureResult);
        return encoder;
    }

    private static IVideoFrameEncoderFactory CreateFactorySubstitute(
        string codec,
        bool isHardware,
        IVideoFrameEncoder encoder)
    {
        IVideoFrameEncoderFactory factory = Substitute.For<IVideoFrameEncoderFactory>();
        factory.CodecFourCc.Returns(codec);
        factory.IsHardwareAccelerated.Returns(isHardware);
        factory.CreateEncoder().Returns(encoder);
        return factory;
    }
}
