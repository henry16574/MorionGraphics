using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>驗證 ISOBMFF 軌道容器解析與封裝器（<c>avis</c> / <c>moov</c> / <c>trak</c> / <c>stbl</c> / <c>edts</c> / <c>tref(auxl)</c>）。</summary>
[TestClass]
public sealed class IsoBmffTrackContainerTests
{
    private static readonly byte[] DummyAv1Config = [0x81, 0x0C, 0x0C, 0x00];

    /// <summary>驗證含無限循環設定（loopCount=0）且具變動幀延遲之 avis 容器可正確解析樣本、時間戳與循環次數。</summary>
    [TestMethod]
    public void Given_AvisSequenceWithInfiniteLoopAndVariableDelays_When_Parsed_Then_PreservesSamplesAndLoopCount()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0x10, 0x20, 0x30], null, DelayMs: 40),
            new([0x11, 0x21, 0x31, 0x41], null, DelayMs: 120),
            new([0x12, 0x22], null, DelayMs: 80)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(32, 24, DummyAv1Config, frames, loopCount: 0);

        // Act
        bool ok = IsoBmffTrackParser.TryParse(avis, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(movie);
        Assert.AreEqual("avis", movie.MajorBrand);
        Assert.AreEqual(0, movie.LoopCount);
        Assert.IsNotNull(movie.PrimaryVisualTrack);
        Assert.AreEqual(3, movie.PrimaryVisualTrack.Samples.Count);
        Assert.AreEqual(32, movie.PrimaryVisualTrack.Width);
        Assert.AreEqual(24, movie.PrimaryVisualTrack.Height);
        Assert.AreEqual(40u, movie.PrimaryVisualTrack.Samples[0].Duration);
        Assert.AreEqual(120u, movie.PrimaryVisualTrack.Samples[1].Duration);
        Assert.AreEqual(80u, movie.PrimaryVisualTrack.Samples[2].Duration);
        Assert.AreEqual(160L, movie.PrimaryVisualTrack.Samples[2].DecodeTimestamp);
        Assert.IsTrue(movie.PrimaryVisualTrack.Samples[0].IsSyncSample);
    }

    /// <summary>驗證有限循環次數（loopCount=3）之 avis 容器可正確換算回 LoopCount=3。</summary>
    [TestMethod]
    public void Given_AvisSequenceWithThreeLoops_When_Parsed_Then_ReturnsLoopCountThree()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0x01, 0x02], null, DelayMs: 100),
            new([0x03, 0x04], null, DelayMs: 100)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(16, 16, DummyAv1Config, frames, loopCount: 3);

        // Act
        bool ok = IsoBmffTrackParser.TryParse(avis, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(3, movie!.LoopCount);
    }

    /// <summary>驗證單次播放（loopCount=1）之 avis 容器可正確換算回 LoopCount=1。</summary>
    [TestMethod]
    public void Given_AvisSequenceWithSinglePlay_When_Parsed_Then_ReturnsLoopCountOne()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0x01, 0x02], null, DelayMs: 50),
            new([0x03, 0x04], null, DelayMs: 50)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(16, 16, DummyAv1Config, frames, loopCount: 1);

        // Act
        bool ok = IsoBmffTrackParser.TryParse(avis, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(1, movie!.LoopCount);
    }

    /// <summary>驗證含 Alpha 輔助軌（auxv + tref/auxl + auxC）之 avis 容器可正確配對主軌與 Alpha 軌。</summary>
    [TestMethod]
    public void Given_AvisSequenceWithAlphaTrack_When_Parsed_Then_LinksAlphaTrackToPrimary()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0xAA, 0xBB], [0xC1, 0xC2], DelayMs: 60),
            new([0xCC, 0xDD], [0xD1, 0xD2], DelayMs: 60)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(
            16, 16, DummyAv1Config, frames, loopCount: 0, alphaCodecConfig: DummyAv1Config);

        // Act
        bool ok = IsoBmffTrackParser.TryParse(avis, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(movie!.PrimaryVisualTrack);
        Assert.IsNotNull(movie.AlphaTrack);
        Assert.AreEqual("auxv", movie.AlphaTrack.HandlerType);
        Assert.AreEqual(movie.PrimaryVisualTrack.TrackId, movie.AlphaTrack.ReferencedTrackId);
        Assert.AreEqual(2, movie.AlphaTrack.Samples.Count);
        StringAssert.Contains(movie.AlphaTrack.AuxiliaryTypeUrn!, "alpha");
    }

    /// <summary>驗證無 meta box 的純軌道 avis 檔案仍可透過 NextGenImageCodec.TryParseIsoBmffDimensions 讀出尺寸。</summary>
    [TestMethod]
    public void Given_TrackOnlyAvisWithoutMetaBox_When_TryParseIsoBmffDimensions_Then_ReturnsTrackDimensions()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0x01, 0x02], null, DelayMs: 50),
            new([0x03, 0x04], null, DelayMs: 50)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(
            48, 36, DummyAv1Config, frames, includePrimaryMetaBox: false);

        // Act
        bool ok = NextGenImageCodec.TryParseIsoBmffDimensions(avis, out int width, out int height);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(48, width);
        Assert.AreEqual(36, height);
    }

    /// <summary>驗證無 meta box 的純軌道 avis 檔案透過 ImageCodecReader.TryCreate 可正確回報尺寸與總幀數。</summary>
    [TestMethod]
    public void Given_TrackOnlyAvisWithoutMetaBox_When_ImageCodecReaderTryCreate_Then_ReportsDimensionsAndFrameCount()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new([0x01, 0x02], null, DelayMs: 50),
            new([0x03, 0x04], null, DelayMs: 50),
            new([0x05, 0x06], null, DelayMs: 50)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(
            40, 20, DummyAv1Config, frames, includePrimaryMetaBox: false);

        // Act
        bool ok = ImageCodecReader.TryCreate(avis, out ImageCodecReader? reader);

        // Assert
        Assert.IsTrue(ok);
        using (reader)
        {
            Assert.AreEqual(ImageFormat.Avif, reader!.Format);
            Assert.AreEqual(40, reader.Width);
            Assert.AreEqual(20, reader.Height);
            Assert.AreEqual(3, reader.FrameCount);
        }
    }

    /// <summary>驗證截斷或無效之 ISOBMFF 位元組於 IsoBmffTrackParser 安全回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_TruncatedOrInvalidBytes_When_IsoBmffTrackParserTryParse_Then_ReturnsFalse()
    {
        // Arrange
        byte[] invalid = [0, 0, 0, 12, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'s'];

        // Act
        bool ok = IsoBmffTrackParser.TryParse(invalid, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(movie);
    }

    /// <summary>驗證封裝空影格清單時 IsoBmffTrackBuilder 拋出 ArgumentException（反面測試）。</summary>
    [TestMethod]
    public void Given_EmptyFrameList_When_BuildAvifSequenceContainer_Then_ThrowsArgumentException()
    {
        // Arrange
        IsoBmffTrackFrameInput[] empty = [];

        // Act
        Action act = () => IsoBmffTrackBuilder.BuildAvifSequenceContainer(16, 16, DummyAv1Config, empty);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證樣本偏移超出檔案邊界之 avis 容器會被 IsoBmffTrackParser 誠實拒絕（反面測試）。</summary>
    [TestMethod]
    public void Given_AvisWithTruncatedMdatPayload_When_Parsed_Then_ReturnsFalse()
    {
        // Arrange
        IsoBmffTrackFrameInput[] frames =
        [
            new(new byte[32], null, DelayMs: 50),
            new(new byte[32], null, DelayMs: 50)
        ];
        byte[] avis = IsoBmffTrackBuilder.BuildAvifSequenceContainer(16, 16, DummyAv1Config, frames);
        byte[] truncated = avis[..(avis.Length - 16)];

        // Act
        bool ok = IsoBmffTrackParser.TryParse(truncated, out IsoBmffMovieInfo? movie);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(movie);
    }
}
