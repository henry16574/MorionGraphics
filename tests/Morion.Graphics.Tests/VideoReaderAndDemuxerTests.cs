using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// <c>Morion.Graphics.Video</c> 的 IVF / MP4 解封裝器與 <see cref="VideoReader"/> 時間軸／Seek 單元測試。
/// </summary>
[TestClass]
public sealed class VideoReaderAndDemuxerTests
{
    private static string FixtureDir =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Av1Anim");

    /// <summary>驗證 IvfWriter 與 IvfDemuxer 往返序列化可完整保留尺寸、時間基準、影格數與封包位元組。</summary>
    [TestMethod]
    public void Given_ValidPackets_When_WrittenAndReadWithIvf_Then_RoundTripsExactMetadataAndPayloads()
    {
        // Arrange
        byte[] p0 = [0x12, 0x00, 0x34, 0x56];
        byte[] p1 = [0xAB, 0xCD];
        byte[] ivf = IvfWriter.Write("AV01", 64, 48, 1, 25, [(p0, 0UL), (p1, 1UL)]);

        // Act
        VideoPacket? pkt0 = null;
        VideoPacket? pkt1 = null;
        bool opened = IvfDemuxer.TryOpen(ivf, out IvfDemuxer? demuxer, out string? error);
        bool r0 = opened && demuxer!.TryReadNextPacket(out pkt0);
        bool r1 = opened && demuxer!.TryReadNextPacket(out pkt1);
        bool r2 = opened && demuxer!.TryReadNextPacket(out _);
        using (demuxer)
        {
            // Assert
            Assert.IsTrue(opened, error);
            Assert.AreEqual("av01", demuxer!.StreamInfo.CodecFourCc);
            Assert.AreEqual(64, demuxer.StreamInfo.Width);
            Assert.AreEqual(48, demuxer.StreamInfo.Height);
            Assert.AreEqual(2, demuxer.StreamInfo.FrameCount);
            Assert.IsTrue(r0 && r1 && !r2);
            CollectionAssert.AreEqual(p0, pkt0!.Payload.ToArray());
            CollectionAssert.AreEqual(p1, pkt1!.Payload.ToArray());
        }
    }

    /// <summary>驗證 IvfWriter 收到非法 FourCC 長度時拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_InvalidFourCcLength_When_IvfWriterWrite_Then_ThrowsArgumentException()
    {
        // Arrange
        var frames = new List<(byte[] Payload, ulong Pts)> { ([1, 2, 3], 0UL) };

        // Act
        Action act = () => IvfWriter.Write("AV1", 16, 16, 1, 30, frames);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證截斷之 IVF 標頭會誠實回傳 false 與錯誤碼。</summary>
    [TestMethod]
    public void Given_TruncatedIvfHeader_When_TryOpen_Then_ReturnsFalseWithInvalidHeaderError()
    {
        // Arrange
        byte[] truncated = "DKIF\0\0"u8.ToArray();

        // Act
        bool opened = IvfDemuxer.TryOpen(truncated, out IvfDemuxer? demuxer, out string? error);

        // Assert
        Assert.IsFalse(opened);
        Assert.IsNull(demuxer);
        StringAssert.Contains(error, "IVF_INVALID_HEADER");
    }

    /// <summary>驗證未註冊之 FourCC 透過 VideoReader.TryOpenWithDemuxer 開啟時誠實回傳 VIDEO_CODEC_UNREGISTERED。</summary>
    [TestMethod]
    public void Given_UnregisteredCodecFourCc_When_TryOpenWithDemuxer_Then_ReportsCodecUnregistered()
    {
        // Arrange
        IVideoDemuxer mockDemuxer = Substitute.For<IVideoDemuxer>();
        mockDemuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "zzzz", Width = 16, Height = 16, FrameCount = 1 });

        // Act
        bool opened = VideoReader.TryOpenWithDemuxer(mockDemuxer, ownsDemuxer: false, out VideoReader? reader, out string? error);

        // Assert
        Assert.IsFalse(opened);
        Assert.IsNull(reader);
        StringAssert.Contains(error, "VIDEO_CODEC_UNREGISTERED");
    }

    /// <summary>驗證解碼器 TryConfigure 失敗時 VideoReader.TryOpenWithDemuxer 安全釋放解碼器並回傳 false。</summary>
    [TestMethod]
    public void Given_DecoderRejectsConfig_When_TryOpenWithDemuxer_Then_DisposesDecoderAndReturnsFalse()
    {
        // Arrange
        IVideoDemuxer mockDemuxer = Substitute.For<IVideoDemuxer>();
        mockDemuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "av01", Width = 16, Height = 16, FrameCount = 1 });
        IVideoTrackDecoder mockDecoder = Substitute.For<IVideoTrackDecoder>();
        mockDecoder.TryConfigure(in Arg.Any<VideoTrackConfig>()).Returns(false);
        IVideoTrackDecoderFactory mockFactory = Substitute.For<IVideoTrackDecoderFactory>();
        mockFactory.CreateDecoder().Returns(mockDecoder);

        // Act
        bool opened = VideoReader.TryOpenWithDemuxer(mockDemuxer, ownsDemuxer: false, out VideoReader? reader, out string? error, mockFactory);

        // Assert
        Assert.IsFalse(opened);
        Assert.IsNull(reader);
        StringAssert.Contains(error, "VIDEO_CODEC_CONFIG_FAILED");
        mockDecoder.Received(1).Dispose();
    }

    /// <summary>驗證 VideoReader 對真實 Inter IVF 樣本執行向前／向後 Seek 至非關鍵幀，像素與循序解碼完全一致。</summary>
    [TestMethod]
    public void Given_RealInterIvf_When_SeekForwardAndBackwardToNonKeyFrame_Then_MatchesSequentialDecodeBitExact()
    {
        // Arrange
        byte[] ivfBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.ivf"));
        Assert.IsTrue(VideoReader.TryOpen(ivfBytes, out VideoReader? reader, out string? err), err);
        using (reader)
        {
            var seqFrames = new List<byte[]>();
            while (reader.TryReadNextFrame(out VideoFrame? f))
                seqFrames.Add(f.Image.Pixels.ToArray());

            // Act
            bool seekFwd = reader.TryReadFrameAt(5, out VideoFrame? frame5);
            bool seekBwd = reader.TryReadFrameAt(2, out VideoFrame? frame2);

            // Assert
            Assert.IsTrue(seekFwd && frame5 is not null);
            Assert.IsTrue(seekBwd && frame2 is not null);
            Assert.AreEqual(5, frame5!.FrameIndex);
            Assert.AreEqual(2, frame2!.FrameIndex);
            CollectionAssert.AreEqual(seqFrames[5], frame5.Image.Pixels.ToArray());
            CollectionAssert.AreEqual(seqFrames[2], frame2.Image.Pixels.ToArray());
        }
    }

    /// <summary>驗證 Mp4VideoDemuxer 可正確解析真實 MP4 樣本之中繼資訊與 Sync Sample。</summary>
    [TestMethod]
    public void Given_RealInterMp4_When_OpenedWithMp4VideoDemuxer_Then_ExposesValidStreamInfoAndKeyFrame()
    {
        // Arrange
        byte[] mp4Bytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.mp4"));

        // Act
        bool opened = Mp4VideoDemuxer.TryOpen(mp4Bytes, out Mp4VideoDemuxer? demuxer, out string? error);
        using (demuxer)
        {
            // Assert
            Assert.IsTrue(opened, error);
            Assert.AreEqual("av01", demuxer!.StreamInfo.CodecFourCc);
            Assert.AreEqual(64, demuxer.StreamInfo.Width);
            Assert.AreEqual(48, demuxer.StreamInfo.Height);
            Assert.AreEqual(8, demuxer.StreamInfo.FrameCount);
            Assert.AreEqual(0, demuxer.FindPrecedingKeyFrameIndex(5));
        }
    }

    /// <summary>驗證 VideoReader.TryReadNextFrameInto 重用外部緩衝區解碼 MP4 時，每幀像素與標準配置路徑完全一致。</summary>
    [TestMethod]
    public void Given_Mp4Video_When_TryReadNextFrameIntoReusedBuffer_Then_MatchesStandardDecodePixels()
    {
        // Arrange
        byte[] mp4Bytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_altref_tools.mp4"));
        Assert.IsTrue(VideoReader.TryOpen(mp4Bytes, out VideoReader? stdReader, out string? err1), err1);
        Assert.IsTrue(VideoReader.TryOpen(mp4Bytes, out VideoReader? reuseReader, out string? err2), err2);
        using (stdReader)
        using (reuseReader)
        {
            var reusable = new RgbaImage(
                reuseReader.StreamInfo.Width,
                reuseReader.StreamInfo.Height,
                new byte[reuseReader.StreamInfo.Width * reuseReader.StreamInfo.Height * 4]);
            var expected = new List<byte[]>();
            var actual = new List<byte[]>();
            bool allSameInstance = true;

            // Act
            while (stdReader.TryReadNextFrame(out VideoFrame? sf))
                expected.Add(sf.Image.Pixels.ToArray());
            while (reuseReader.TryReadNextFrameInto(reusable, out VideoFrame? rf))
            {
                allSameInstance &= ReferenceEquals(reusable, rf.Image);
                actual.Add(rf.Image.Pixels.ToArray());
            }

            // Assert
            Assert.IsTrue(allSameInstance, "TryReadNextFrameInto must reuse the caller-provided RgbaImage buffer.");
            Assert.AreEqual(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
                CollectionAssert.AreEqual(expected[i], actual[i], $"Frame {i} pixels differed.");
        }
    }
}
