using System.Buffers.Binary;
using System.Numerics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Video;

namespace Morion.Graphics.Tests;

/// <summary>
/// 針對真實多編碼器（libaom-av1 / libsvtav1 / librav1e / avifenc）產生的 AV1 Inter-frame 動畫與影片樣本，
/// 執行 AOMedia AV1 國際合規等級之原始 Y/U/V（含 Alpha）SHA-256 Bit-Exact 驗證，以及嚴格 RGBA maxDiff / PSNR 驗證。
/// </summary>
[TestClass]
public sealed class Av1InterConformanceTests
{
    private const string AomPFrameRawSha256 = "adb0d8175594447fe85c80290f39fc5bba07bb8b59ef98f90eb0a91455954a74";
    private const string AomAltRefRawSha256 = "c523e8160ac8f77743ddb0553a8f0717cf68b8b2df9de2e8c9f8bc4993820f51";
    private const string Aom10BitRawSha256 = "733bb1713c146e3556e9b19313329724eb36311060092890d81b87794a77bb9a";
    private const string SvtInterRawSha256 = "080454dbc19a54c85c82eac1dbcebb209ec134eae0366938d65b25de09b9be4e";
    private const string Rav1eInterRawSha256 = "07d7ebc873578796ff79e28dc4eacf3406e206076ff7a48119591ff65f35a91f";
    private const string AvisPFramePrimarySha256 = "5024989d5f8931d81fb7c6075ffe2cba184842e1cb5d665d645326405e7522da";
    private const string AvisPFrameAlphaSha256 = "762838cdac1b60828fb97807e850ff6acdd1df73023cf14989fb245f78c7f073";
    private const string AvisAltRefPrimarySha256 = "6838e098458583cc30345196fa68014911dceacfa803e5f83ba024fdfa621b7c";
    private const string AvisAltRefAlphaSha256 = "762838cdac1b60828fb97807e850ff6acdd1df73023cf14989fb245f78c7f073";
    private const string AvisAlphaPrimarySha256 = "65cd48452c8d704e45bd13a026dabd804f0f61f537285d254a71eed1380a4919";
    private const string AvisAlphaPlaneSha256 = "95fb4dddfd8f95e36c93ea9d6778086800afb03da458bf49c500c8b6348f416b";

    private static string FixtureDir =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Av1Anim");

    /// <summary>確保單獨篩選執行本測試類別時已註冊 AV1 影像與視訊編解碼器。</summary>
    [ClassInitialize]
    public static void InitializeClass(TestContext _) => Av1CodecBootstrap.Register();

    /// <summary>驗證簡單 P-frame IVF 樣本透過 VideoReader 解碼之 RGB 輸出逐像素零誤差。</summary>
    [TestMethod]
    public void Given_AomInterPFrameIvf_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] ivfBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.ivf"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_pframe_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, bool hasInter) = DecodeAllViaVideoReaderAndCompare(ivfBytes, refDir, compareAlpha: false);

        // Assert
        Assert.IsTrue(hasInter, "aom_inter_pframe.ivf should contain Inter frames.");
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證簡單 P-frame MP4 樣本透過 VideoReader 解碼之 RGB 輸出逐像素零誤差。</summary>
    [TestMethod]
    public void Given_AomInterPFrameMp4_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] mp4Bytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.mp4"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_pframe_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, _) = DecodeAllViaVideoReaderAndCompare(mp4Bytes, refDir, compareAlpha: false);

        // Assert
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證簡單 P-frame AVIS 動態圖與 avifdec 參考輸出一致（PSNR >= 54 dB、RGB 誤差 &lt;= 1、Alpha 零誤差）。</summary>
    [TestMethod]
    public void Given_AomInterPFrameAvis_When_DecodedAnimated_Then_MatchesAvifdecReferences()
    {
        // Arrange
        byte[] avisBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.avif"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_pframe_avif_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, int maxAlphaDiff, string? error) = DecodeAvisAndCompare(avisBytes, refDir, compareAlpha: true);

        // Assert
        Assert.IsNull(error, error);
        Assert.AreEqual(8, frameCount);
        Assert.IsTrue(minPsnr >= 54.0, $"Expected min RGBA PSNR >= 54.0 dB, actual {minPsnr:F2} dB (maxRgbDiff={maxRgbDiff}, maxAlphaDiff={maxAlphaDiff}).");
        Assert.IsTrue(maxRgbDiff <= 1, $"Expected maxRgbDiff <= 1 against avifdec, actual {maxRgbDiff}.");
        Assert.AreEqual(0, maxAlphaDiff, $"Expected bit-exact Alpha (maxAlphaDiff=0) against avifdec, actual {maxAlphaDiff}.");
    }

    /// <summary>驗證啟用 Alt-Ref、Compound、Warp、OBMC、MFMV 與 LR 之 MP4 樣本解碼 RGB 零誤差。</summary>
    [TestMethod]
    public void Given_AomInterAltRefToolsMp4_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] mp4Bytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_altref_tools.mp4"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_altref_tools_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, bool hasInter) = DecodeAllViaVideoReaderAndCompare(mp4Bytes, refDir, compareAlpha: false);

        // Assert
        Assert.IsTrue(hasInter, "aom_inter_altref_tools.mp4 should contain Inter frames.");
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證啟用 Alt-Ref 之 AVIS 動態圖與 avifdec 參考輸出一致（PSNR >= 54 dB、RGB 誤差 &lt;= 1、Alpha 零誤差）。</summary>
    [TestMethod]
    public void Given_AomInterAltRefToolsAvis_When_DecodedAnimated_Then_MatchesAvifdecReferences()
    {
        // Arrange
        byte[] avisBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_altref_tools.avif"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_altref_tools_avif_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, int maxAlphaDiff, string? error) = DecodeAvisAndCompare(avisBytes, refDir, compareAlpha: true);

        // Assert
        Assert.IsNull(error, error);
        Assert.AreEqual(8, frameCount);
        Assert.IsTrue(minPsnr >= 54.0, $"Expected min RGBA PSNR >= 54.0 dB, actual {minPsnr:F2} dB (maxRgbDiff={maxRgbDiff}, maxAlphaDiff={maxAlphaDiff}).");
        Assert.IsTrue(maxRgbDiff <= 1, $"Expected maxRgbDiff <= 1 against avifdec, actual {maxRgbDiff}.");
        Assert.AreEqual(0, maxAlphaDiff, $"Expected bit-exact Alpha (maxAlphaDiff=0) against avifdec, actual {maxAlphaDiff}.");
    }

    /// <summary>驗證含 Inter 輔助 Alpha 軌道之 AVIS 動態圖與 avifdec 參考輸出一致（PSNR >= 54 dB、RGB 誤差 &lt;= 1、Alpha 零誤差）。</summary>
    [TestMethod]
    public void Given_AomInterAlphaAvis_When_DecodedAnimated_Then_MatchesAvifdecRgbaIncludingAlpha()
    {
        // Arrange
        byte[] avisBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_alpha.avif"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_alpha_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, int maxAlphaDiff, string? error) = DecodeAvisAndCompare(avisBytes, refDir, compareAlpha: true);

        // Assert
        Assert.IsNull(error, error);
        Assert.AreEqual(8, frameCount);
        Assert.IsTrue(minPsnr >= 54.0, $"Expected min RGBA PSNR >= 54.0 dB, actual {minPsnr:F2} dB (maxRgbDiff={maxRgbDiff}, maxAlphaDiff={maxAlphaDiff}).");
        Assert.IsTrue(maxRgbDiff <= 1, $"Expected maxRgbDiff <= 1 against avifdec, actual {maxRgbDiff}.");
        Assert.AreEqual(0, maxAlphaDiff, $"Expected bit-exact Alpha (maxAlphaDiff=0) against avifdec, actual {maxAlphaDiff}.");
    }

    /// <summary>驗證 10-bit 4:2:0 Inter IVF 樣本透過 VideoReader 解碼之 RGB 輸出逐像素零誤差。</summary>
    [TestMethod]
    public void Given_AomInter10BitIvf_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] ivfBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_10bit.ivf"));
        string refDir = Path.Combine(FixtureDir, "aom_inter_10bit_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, _) = DecodeAllViaVideoReaderAndCompare(ivfBytes, refDir, compareAlpha: false);

        // Assert
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證 SVT-AV1 編碼之 MP4 Inter 樣本透過 VideoReader 解碼之 RGB 輸出逐像素零誤差。</summary>
    [TestMethod]
    public void Given_SvtInterMp4_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] mp4Bytes = File.ReadAllBytes(Path.Combine(FixtureDir, "svt_inter.mp4"));
        string refDir = Path.Combine(FixtureDir, "svt_inter_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, _) = DecodeAllViaVideoReaderAndCompare(mp4Bytes, refDir, compareAlpha: false);

        // Assert
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證 rav1e 編碼之 IVF Inter 樣本透過 VideoReader 解碼之 RGB 輸出逐像素零誤差。</summary>
    [TestMethod]
    public void Given_Rav1eInterIvf_When_DecodedWithVideoReader_Then_MatchesDav1dReferences()
    {
        // Arrange
        byte[] ivfBytes = File.ReadAllBytes(Path.Combine(FixtureDir, "rav1e_inter.ivf"));
        string refDir = Path.Combine(FixtureDir, "rav1e_inter_ref");

        // Act
        (int frameCount, double minPsnr, int maxRgbDiff, _, _) = DecodeAllViaVideoReaderAndCompare(ivfBytes, refDir, compareAlpha: false);

        // Assert
        Assert.AreEqual(8, frameCount);
        Assert.AreEqual(0, maxRgbDiff, $"Expected bit-exact RGB (maxRgbDiff=0), actual maxRgbDiff={maxRgbDiff} (minPsnr={minPsnr:F2} dB).");
        Assert.IsTrue(minPsnr >= 99.0, $"Expected min PSNR >= 99.0 dB, actual {minPsnr:F2} dB.");
    }

    /// <summary>驗證簡單 P-frame IVF 原始 Y/U/V 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterPFrameIvf_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.ivf"));

        // Act
        (int count, string sha256) = ComputeIvfRawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(AomPFrameRawSha256, sha256);
    }

    /// <summary>驗證簡單 P-frame MP4 原始 Y/U/V 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterPFrameMp4_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.mp4"));

        // Act
        (int count, string sha256) = ComputeMp4RawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(AomPFrameRawSha256, sha256);
    }

    /// <summary>驗證 Alt-Ref 多工具 MP4 原始 Y/U/V 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterAltRefToolsMp4_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_altref_tools.mp4"));

        // Act
        (int count, string sha256) = ComputeMp4RawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(AomAltRefRawSha256, sha256);
    }

    /// <summary>驗證 10-bit 4:2:0 Inter IVF 原始 yuv420p10le 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInter10BitIvf_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_10bit.ivf"));

        // Act
        (int count, string sha256) = ComputeIvfRawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(Aom10BitRawSha256, sha256);
    }

    /// <summary>驗證 SVT-AV1 MP4 原始 Y/U/V 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_SvtInterMp4_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "svt_inter.mp4"));

        // Act
        (int count, string sha256) = ComputeMp4RawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(SvtInterRawSha256, sha256);
    }

    /// <summary>驗證 rav1e IVF 原始 Y/U/V 解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_Rav1eInterIvf_When_DecodedRawYuv_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "rav1e_inter.ivf"));

        // Act
        (int count, string sha256) = ComputeIvfRawYuvSha256(data);

        // Assert
        Assert.AreEqual(8, count);
        Assert.AreEqual(Rav1eInterRawSha256, sha256);
    }

    /// <summary>驗證簡單 P-frame AVIS 主軌與 Alpha 軌原始平面解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterPFrameAvis_When_DecodedRawYuvAndAlpha_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_pframe.avif"));

        // Act
        (int primaryCount, string primarySha, int alphaCount, string alphaSha) = ComputeAvisRawSha256(data);

        // Assert
        Assert.AreEqual(8, primaryCount);
        Assert.AreEqual(8, alphaCount);
        Assert.AreEqual(AvisPFramePrimarySha256, primarySha);
        Assert.AreEqual(AvisPFrameAlphaSha256, alphaSha);
    }

    /// <summary>驗證 Alt-Ref 多工具 AVIS 主軌與 Alpha 軌原始平面解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterAltRefToolsAvis_When_DecodedRawYuvAndAlpha_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_altref_tools.avif"));

        // Act
        (int primaryCount, string primarySha, int alphaCount, string alphaSha) = ComputeAvisRawSha256(data);

        // Assert
        Assert.AreEqual(8, primaryCount);
        Assert.AreEqual(8, alphaCount);
        Assert.AreEqual(AvisAltRefPrimarySha256, primarySha);
        Assert.AreEqual(AvisAltRefAlphaSha256, alphaSha);
    }

    /// <summary>驗證含 Inter Alpha 軌道 AVIS 主軌與 Alpha 軌原始平面解碼結果與 libdav1d SHA-256 位元完全一致。</summary>
    [TestMethod]
    public void Given_AomInterAlphaAvis_When_DecodedRawYuvAndAlpha_Then_MatchesDav1dBitExactSha256()
    {
        // Arrange
        byte[] data = File.ReadAllBytes(Path.Combine(FixtureDir, "aom_inter_alpha.avif"));

        // Act
        (int primaryCount, string primarySha, int alphaCount, string alphaSha) = ComputeAvisRawSha256(data);

        // Assert
        Assert.AreEqual(8, primaryCount);
        Assert.AreEqual(8, alphaCount);
        Assert.AreEqual(AvisAlphaPrimarySha256, primarySha);
        Assert.AreEqual(AvisAlphaPlaneSha256, alphaSha);
    }

    private static (int Count, string Sha256) ComputeIvfRawYuvSha256(byte[] data)
    {
        Assert.IsTrue(IvfDemuxer.TryOpen(data, out IvfDemuxer? ivf, out string? err), err);
        using (ivf)
        using (var session = new Av1DecoderSession { AllowParallelTiles = false })
        {
            var hasher = new ManagedIncrementalSha256();
            int count = 0;
            byte[] rowBuf = [];
            while (ivf.TryReadNextPacket(out VideoPacket? pkt))
            {
                Assert.IsTrue(session.TryDecodeObuStream(pkt.Payload.Span, out Av1DecodedFrame? df) && df is not null, $"IVF frame {count} decode failed.");
                using (df)
                    AppendRawFrame(hasher, df, ref rowBuf);
                count++;
            }
            return (count, Convert.ToHexStringLower(hasher.GetHashAndReset()));
        }
    }

    private static (int Count, string Sha256) ComputeMp4RawYuvSha256(byte[] data)
    {
        Assert.IsTrue(Mp4VideoDemuxer.TryOpen(data, out Mp4VideoDemuxer? mp4, out string? err), err);
        using (mp4)
        using (var session = new Av1DecoderSession { AllowParallelTiles = false })
        {
            var hasher = new ManagedIncrementalSha256();
            ReadOnlySpan<byte> cfg = mp4.StreamInfo.CodecConfiguration.Length > 4
                ? mp4.StreamInfo.CodecConfiguration.AsSpan(4)
                : [];
            int count = 0;
            byte[] rowBuf = [];
            while (mp4.TryReadNextPacket(out VideoPacket? pkt))
            {
                Assert.IsTrue(session.TryDecodeObuStream(pkt.Payload.Span, out Av1DecodedFrame? df, cfg) && df is not null, $"MP4 frame {count} decode failed.");
                using (df)
                    AppendRawFrame(hasher, df, ref rowBuf);
                count++;
            }
            return (count, Convert.ToHexStringLower(hasher.GetHashAndReset()));
        }
    }

    private static (int PrimaryCount, string PrimarySha256, int AlphaCount, string AlphaSha256) ComputeAvisRawSha256(byte[] data)
    {
        Assert.IsTrue(IsoBmffTrackParser.TryParse(data, out IsoBmffMovieInfo? movie) && movie?.PrimaryVisualTrack is not null, "Failed to parse AVIS movie.");
        Assert.IsNotNull(movie.AlphaTrack, "AVIS fixture is expected to contain an Alpha auxiliary track.");
        (int pCount, string pSha) = HashIsoBmffTrack(data, movie.PrimaryVisualTrack);
        (int aCount, string aSha) = HashIsoBmffTrack(data, movie.AlphaTrack);
        return (pCount, pSha, aCount, aSha);
    }

    private static (int Count, string Sha256) HashIsoBmffTrack(byte[] data, IsoBmffTrackInfo track)
    {
        using var session = new Av1DecoderSession { AllowParallelTiles = false };
        var hasher = new ManagedIncrementalSha256();
        ReadOnlySpan<byte> cfg = AvifContainerCodec.ExtractConfigObus(track.CodecConfig);
        IReadOnlyList<int> order = track.DisplayOrderIndices;
        byte[] rowBuf = [];
        for (int i = 0; i < order.Count; i++)
        {
            IsoBmffTrackSample sample = track.Samples[order[i]];
            ReadOnlySpan<byte> packet = data.AsSpan((int)sample.FileOffset, sample.Length);
            Assert.IsTrue(session.TryDecodeObuStream(packet, out Av1DecodedFrame? df, cfg) && df is not null, $"AVIS track frame {i} decode failed.");
            using (df)
                AppendRawFrame(hasher, df, ref rowBuf);
        }
        return (order.Count, Convert.ToHexStringLower(hasher.GetHashAndReset()));
    }

    internal static void AppendRawFrame(ManagedIncrementalSha256 hasher, Av1DecodedFrame df, ref byte[] rowBuf)
    {
        int w = df.Width;
        int h = df.Height;
        if (df.DisplayBuffer is Av1FrameBuffer<byte> b8)
        {
            AppendPlane8(hasher, b8.PlaneY, w, h);
            if (!b8.IsMono && b8.PlaneU is not null && b8.PlaneV is not null)
            {
                int uvW = (w + b8.SubX) >> b8.SubX;
                int uvH = (h + b8.SubY) >> b8.SubY;
                AppendPlane8(hasher, b8.PlaneU, uvW, uvH);
                AppendPlane8(hasher, b8.PlaneV, uvW, uvH);
            }
        }
        else if (df.DisplayBuffer is Av1FrameBuffer<ushort> b16)
        {
            AppendPlane16Le(hasher, b16.PlaneY, w, h, ref rowBuf);
            if (!b16.IsMono && b16.PlaneU is not null && b16.PlaneV is not null)
            {
                int uvW = (w + b16.SubX) >> b16.SubX;
                int uvH = (h + b16.SubY) >> b16.SubY;
                AppendPlane16Le(hasher, b16.PlaneU, uvW, uvH, ref rowBuf);
                AppendPlane16Le(hasher, b16.PlaneV, uvW, uvH, ref rowBuf);
            }
        }
        else
        {
            Assert.Fail($"Unsupported DisplayBuffer type: {df.DisplayBuffer.GetType().Name}");
        }
    }

    private static void AppendPlane8(ManagedIncrementalSha256 hasher, Av1PlaneBuffer<byte> plane, int width, int height)
    {
        ReadOnlySpan<byte> span = plane.Span;
        for (int y = 0; y < height; y++)
            hasher.AppendData(span.Slice(plane.OriginOffset + (y * plane.Stride), width));
    }

    private static void AppendPlane16Le(ManagedIncrementalSha256 hasher, Av1PlaneBuffer<ushort> plane, int width, int height, ref byte[] rowBuf)
    {
        int byteLen = width * 2;
        if (rowBuf.Length < byteLen)
            rowBuf = new byte[byteLen];
        ReadOnlySpan<ushort> span = plane.Span;
        for (int y = 0; y < height; y++)
        {
            int srcRow = plane.OriginOffset + (y * plane.Stride);
            for (int x = 0; x < width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(rowBuf.AsSpan(x * 2, 2), span[srcRow + x]);
            hasher.AppendData(rowBuf.AsSpan(0, byteLen));
        }
    }

    private static (int Count, double MinPsnr, int MaxRgbDiff, int MaxAlphaDiff, bool HasInter) DecodeAllViaVideoReaderAndCompare(
        byte[] bytes,
        string refDir,
        bool compareAlpha)
    {
        Assert.IsTrue(VideoReader.TryOpen(bytes, out VideoReader? reader, out string? error), error);
        string[] refFiles = Directory.GetFiles(refDir, "frame_*.png").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        using (reader)
        {
            int idx = 0;
            double minPsnr = double.MaxValue;
            int maxRgbDiff = 0;
            int maxAlphaDiff = 0;
            bool hasInter = false;
            while (reader.TryReadNextFrame(out VideoFrame? frame))
            {
                if (!frame.IsKeyFrame) hasInter = true;
                Assert.IsTrue(idx < refFiles.Length, $"Extra decoded frame {idx} beyond {refFiles.Length} ref PNGs.");
                RgbaImage refImg = LoadPng(refFiles[idx]);
                (double psnr, int rgbDiff, int alphaDiff) = ComputeMetrics(frame.Image, refImg, compareAlpha);
                if (psnr < minPsnr) minPsnr = psnr;
                if (rgbDiff > maxRgbDiff) maxRgbDiff = rgbDiff;
                if (alphaDiff > maxAlphaDiff) maxAlphaDiff = alphaDiff;
                idx++;
            }
            return (idx, minPsnr, maxRgbDiff, maxAlphaDiff, hasInter);
        }
    }

    private static (int Count, double MinPsnr, int MaxRgbDiff, int MaxAlphaDiff, string? Error) DecodeAvisAndCompare(
        byte[] avisBytes,
        string refDir,
        bool compareAlpha)
    {
        if (!Av1SoftwareImageCodec.Instance.TryDecodeAnimated(avisBytes, out AnimatedImage? anim, out string? error))
            return (0, 0, int.MaxValue, int.MaxValue, error);

        string[] refFiles = Directory.GetFiles(refDir, "frame_*.png").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        double minPsnr = double.MaxValue;
        int maxRgbDiff = 0;
        int maxAlphaDiff = 0;
        for (int i = 0; i < anim.Frames.Count; i++)
        {
            Assert.IsTrue(i < refFiles.Length, $"Extra decoded frame {i} beyond {refFiles.Length} ref PNGs.");
            RgbaImage refImg = LoadPng(refFiles[i]);
            (double psnr, int rgbDiff, int alphaDiff) = ComputeMetrics(anim.Frames[i].Image, refImg, compareAlpha);
            if (psnr < minPsnr) minPsnr = psnr;
            if (rgbDiff > maxRgbDiff) maxRgbDiff = rgbDiff;
            if (alphaDiff > maxAlphaDiff) maxAlphaDiff = alphaDiff;
        }
        return (anim.Frames.Count, minPsnr, maxRgbDiff, maxAlphaDiff, null);
    }

    private static RgbaImage LoadPng(string path)
    {
        byte[] png = File.ReadAllBytes(path);
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        Assert.IsTrue(ImageCodec.TryDecode(png, in opts, out RgbaImage? img, out _, out string? err), $"Failed to load ref PNG {path}: {err}");
        return img!;
    }

    private static (double Psnr, int MaxRgbDiff, int MaxAlphaDiff) ComputeMetrics(RgbaImage actual, RgbaImage expected, bool compareAlpha)
    {
        Assert.AreEqual(expected.Width, actual.Width, "Frame width mismatch.");
        Assert.AreEqual(expected.Height, actual.Height, "Frame height mismatch.");
        ReadOnlySpan<byte> a = actual.Pixels;
        ReadOnlySpan<byte> e = expected.Pixels;
        int channels = compareAlpha ? 4 : 3;
        long sumSq = 0;
        int maxRgbDiff = 0;
        int maxAlphaDiff = 0;
        int count = actual.Width * actual.Height * channels;
        for (int i = 0; i < a.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                int d = Math.Abs(a[i + c] - e[i + c]);
                if (d > maxRgbDiff) maxRgbDiff = d;
                sumSq += d * d;
            }
            if (compareAlpha)
            {
                int da = Math.Abs(a[i + 3] - e[i + 3]);
                if (da > maxAlphaDiff) maxAlphaDiff = da;
                sumSq += da * da;
            }
        }
        if (sumSq == 0) return (99.0, 0, 0);
        double mse = (double)sumSq / count;
        return (10.0 * Math.Log10((255.0 * 255.0) / mse), maxRgbDiff, maxAlphaDiff);
    }

    /// <summary>純託管增量 FIPS 180-4 SHA-256（避免 Android Bionic BoringSSL 缺少 OpenSSL 符號導致崩潰）。</summary>
    internal sealed class ManagedIncrementalSha256
    {
        private static readonly uint[] RoundConstants =
        [
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
        ];

        private readonly uint[] _state = new uint[8];
        private readonly byte[] _buffer = new byte[64];
        private readonly uint[] _schedule = new uint[64];
        private int _buffered;
        private ulong _totalBytes;

        public ManagedIncrementalSha256() => Reset();

        public void Reset()
        {
            _state[0] = 0x6a09e667u; _state[1] = 0xbb67ae85u; _state[2] = 0x3c6ef372u; _state[3] = 0xa54ff53au;
            _state[4] = 0x510e527fu; _state[5] = 0x9b05688cu; _state[6] = 0x1f83d9abu; _state[7] = 0x5be0cd19u;
            _buffered = 0;
            _totalBytes = 0;
        }

        public void AppendData(ReadOnlySpan<byte> data)
        {
            _totalBytes += (ulong)data.Length;
            int offset = 0;
            if (_buffered > 0)
            {
                int need = 64 - _buffered;
                int take = Math.Min(need, data.Length);
                data.Slice(0, take).CopyTo(_buffer.AsSpan(_buffered));
                _buffered += take;
                offset += take;
                if (_buffered == 64)
                {
                    Compress(_buffer);
                    _buffered = 0;
                }
            }

            while (offset + 64 <= data.Length)
            {
                Compress(data.Slice(offset, 64));
                offset += 64;
            }

            int remaining = data.Length - offset;
            if (remaining > 0)
            {
                data.Slice(offset, remaining).CopyTo(_buffer.AsSpan(0));
                _buffered = remaining;
            }
        }

        public byte[] GetHashAndReset()
        {
            ulong bitLength = _totalBytes * 8UL;
            _buffer[_buffered++] = 0x80;
            if (_buffered > 56)
            {
                _buffer.AsSpan(_buffered, 64 - _buffered).Clear();
                Compress(_buffer);
                _buffered = 0;
            }
            _buffer.AsSpan(_buffered, 56 - _buffered).Clear();
            BinaryPrimitives.WriteUInt64BigEndian(_buffer.AsSpan(56, 8), bitLength);
            Compress(_buffer);

            byte[] digest = new byte[32];
            for (int i = 0; i < 8; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4, 4), _state[i]);
            }
            Reset();
            return digest;
        }

        private void Compress(ReadOnlySpan<byte> block)
        {
            for (int i = 0; i < 16; i++)
            {
                _schedule[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
            }
            for (int i = 16; i < 64; i++)
            {
                uint s0 = BitOperations.RotateRight(_schedule[i - 15], 7) ^ BitOperations.RotateRight(_schedule[i - 15], 18) ^ (_schedule[i - 15] >> 3);
                uint s1 = BitOperations.RotateRight(_schedule[i - 2], 17) ^ BitOperations.RotateRight(_schedule[i - 2], 19) ^ (_schedule[i - 2] >> 10);
                _schedule[i] = _schedule[i - 16] + s0 + _schedule[i - 7] + s1;
            }

            uint a = _state[0], b = _state[1], c = _state[2], d = _state[3];
            uint e = _state[4], f = _state[5], g = _state[6], h = _state[7];
            for (int i = 0; i < 64; i++)
            {
                uint sum1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
                uint ch = (e & f) ^ (~e & g);
                uint temp1 = h + sum1 + ch + RoundConstants[i] + _schedule[i];
                uint sum0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint temp2 = sum0 + maj;

                h = g; g = f; f = e; e = d + temp1;
                d = c; c = b; b = a; a = temp1 + temp2;
            }

            _state[0] += a; _state[1] += b; _state[2] += c; _state[3] += d;
            _state[4] += e; _state[5] += f; _state[6] += g; _state[7] += h;
        }
    }
}
