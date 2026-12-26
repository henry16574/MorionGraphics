using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ArchitectureAndAuditRegressionTests
{
    /// <summary>驗證 RecordedPicture v4 涵蓋 SaveLayer、Region、濾鏡與色域序列化還原像素一致。</summary>
    [TestMethod]
    public void Given_PictureWithLayerRegionAndFilters_When_Serialized_Then_ReplaysIdenticalPixels()
    {
        using var rec = new PictureRecorder();
        FrameCanvas c = rec.BeginRecording(32f, 32f); c.Clear(Color.Rgb(20, 30, 40));
        var rgn = new Region(new RectI(2, 2, 20, 20)); rgn.Op(new RectI(10, 10, 16, 16), RegionOp.Union);
        c.DrawRegion(rgn, new Paint { Color = Color.Rgb(80, 160, 240), ColorFilter = ColorFilter.CreateSrgbToLinearGamma() });
        FrameCanvas.LayerScope ls = c.SaveLayer(new RectF(4f, 4f, 24f, 24f), new LayerPaint { Opacity = 0.8f, ColorFilter = ColorFilter.CreateLumaColor(), ImageFilter = ImageFilter.CreateDropShadow(1f, 1f, 1f, 1f, Color.Black) });
        var vp = new VectorPath(); vp.AddRect(new RectF(6f, 6f, 14f, 14f));
        c.DrawPath(vp, new Paint { Color = Color.Rgb(250, 90, 50), PathEffect = new CornerPathEffect(3f), ColorSpace = ColorSpace.DisplayP3 });
        ls.Dispose();
        RecordedPicture pic = rec.EndRecording(); using var ms = new MemoryStream(); pic.Serialize(ms); ms.Position = 0;
        RecordedPicture res = RecordedPicture.Deserialize(ms);
        byte[] p1 = new byte[4096], p2 = new byte[4096];
        using (var s1 = new GraphicsSurface(new SoftwareGraphicsBackend(32, 32)))
        {
            using (FrameCanvas f1 = s1.BeginFrame())
            {
                FrameCanvas r1 = f1;
                pic.Playback(ref r1, new RectF(0, 0, 32, 32));
            }
            Assert.IsTrue(s1.TryCopyRgba(p1));
        }
        using (var s2 = new GraphicsSurface(new SoftwareGraphicsBackend(32, 32)))
        {
            using (FrameCanvas f2 = s2.BeginFrame())
            {
                FrameCanvas r2 = f2;
                res.Playback(ref r2, new RectF(0, 0, 32, 32));
            }
            Assert.IsTrue(s2.TryCopyRgba(p2));
        }
        Assert.IsTrue(p1.Any(static b => b != 0), "Rendered picture buffer should not be all zeros.");
        CollectionAssert.AreEqual(p1, p2);
    }

    /// <summary>驗證奇數尺寸 HEIC 有損編碼走真實 4:4:4 CABAC 量化壓縮而非未壓縮 I_PCM。</summary>
    [TestMethod]
    public void Given_OddDimensionImage_When_LossyHeicEncoded_Then_CompressesViaCabacAndDecodesValidly()
    {
        byte[] px = new byte[65 * 49 * 4]; Array.Fill<byte>(px, 180); for (int i = 3; i < px.Length; i += 4) px[i] = 255;
        byte[] heic = HeifContainerCodec.EncodeHeic(px, 65, 49, 75);
        bool ok = ImageCodec.TryDecode(heic, out RgbaImage? dec, out string? err); Assert.IsTrue(heic.Length < 2048 && ok && dec is { Width: 65, Height: 49 }, $"len={heic.Length}, ok={ok}, err={err}, w={dec?.Width}, h={dec?.Height}");
    }

    /// <summary>驗證超過 4096 像素寬度影像透過 AV1 多 Tile 網格編解碼還原。</summary>
    [TestMethod]
    public void Given_WideOver4096Image_When_AvifEncoded_Then_MultiTileRoundTripsCleanly()
    {
        byte[] px = new byte[4160 * 16 * 4]; Array.Fill<byte>(px, 210);
        byte[] avif = AvifCodec.EncodeAvif(px, 4160, 16, quality: 85);
        Assert.IsTrue(ImageCodec.TryDecode(avif, out RgbaImage? dec, out _) && dec is { Width: 4160, Height: 16 });
    }

    /// <summary>驗證零 Regex SkslCrossCompiler 支援註解、int/mat4 Uniform 與區域變數遮蔽保護。</summary>
    [TestMethod]
    public void Given_SkslWithCommentsIntMat4AndShadowing_When_Transpiled_Then_ProducesValidHlsl()
    {
        RuntimeShader sh = RuntimeShader.CompileSksl("/* c */ uniform int uMode; uniform mat4 uM; half4 main(float2 p) { int uMode = 2; return half4(float(uMode), 0.0, 0.0, 1.0); }");
        Assert.IsTrue(SkslCrossCompiler.TryTranspile(sh, SkslTargetLanguage.Hlsl, out string hlsl, out List<string> u, out _));
        Assert.AreEqual(2, u.Count); StringAssert.Contains(hlsl, "float4x4"); StringAssert.Contains(hlsl, "int uMode = 2;");
    }

    /// <summary>驗證 VideoReader 於 B-Frame 亂序封包輸入時依 PTS 顯示順序輸出影格。</summary>
    [TestMethod]
    public void Given_BFrameOutOfOrderPackets_When_ReadViaVideoReader_Then_EmitsAscendingPtsOrder()
    {
        var pkts = new[] { new VideoPacket(0, new byte[]{1}, TimeSpan.Zero, TimeSpan.FromMilliseconds(30), true), new VideoPacket(2, new byte[]{2}, TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(30), false), new VideoPacket(1, new byte[]{3}, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30), false) };
        int idx = 0; var dmx = Substitute.For<IVideoDemuxer>();
        dmx.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "hvc1", Width = 2, Height = 2, FrameCount = 3, ReorderWindowDepth = 1 });
        dmx.TryReadNextPacket(out Arg.Any<VideoPacket?>()).Returns(x => { if (idx >= pkts.Length) { x[0] = null; return false; } x[0] = pkts[idx++]; return true; });
        using var vr = new VideoReader(dmx, new FakeDec(), ownsDemuxer: false);
        Assert.IsTrue(vr.TryReadNextFrame(out VideoFrame? f0) && Math.Abs(f0.Pts.TotalMilliseconds - 0) < 0.1);
        Assert.IsTrue(vr.TryReadNextFrame(out VideoFrame? f1) && Math.Abs(f1.Pts.TotalMilliseconds - 30) < 0.1);
        Assert.IsTrue(vr.TryReadNextFrame(out VideoFrame? f2) && Math.Abs(f2.Pts.TotalMilliseconds - 60) < 0.1);
    }

    /// <summary>驗證 WebP、AVIF、HEIF、JPEG XL 與 DNG 之 TryEncode*Into 直寫輸出與配置版完全一致且過小緩衝區安全回傳 false。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_TryEncodeIntoCalledAcrossCodecs_Then_MatchesByteForByteAndRejectsUndersizedBuffer()
    {
        // Arrange
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
        byte[] rgba = new byte[48 * 32 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (byte)((i * 7) & 255);
            rgba[i + 1] = (byte)((i * 13) & 255);
            rgba[i + 2] = (byte)((i * 19) & 255);
            rgba[i + 3] = 255;
        }
        var img = new RgbaImage(48, 32, rgba);
        var lossy = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);
        var lossless = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        byte[] dst = new byte[65536];

        // Act & Assert
        VerifyFormat(img, ImageFormat.WebP, in lossy, dst);
        VerifyFormat(img, ImageFormat.WebP, in lossless, dst);
        VerifyFormat(img, ImageFormat.Avif, in lossy, dst);
        VerifyFormat(img, ImageFormat.Avif, in lossless, dst);
        VerifyFormat(img, ImageFormat.Heif, in lossy, dst);
        VerifyFormat(img, ImageFormat.Heif, in lossless, dst);
        VerifyFormat(img, ImageFormat.Jxl, in lossy, dst);
        VerifyFormat(img, ImageFormat.Jxl, in lossless, dst);
        VerifyFormat(img, ImageFormat.Dng, in lossless, dst);
        VerifyFormat(img, ImageFormat.Psd, in lossless, dst);

        byte[] avifExpected = AvifCodec.EncodeAvif(rgba, 48, 32, quality: 85);
        Assert.IsTrue(AvifCodec.TryEncodeAvifInto(rgba, 48, 32, dst, out int avifWritten, quality: 85));
        CollectionAssert.AreEqual(avifExpected, dst[..avifWritten]);
        Assert.IsFalse(AvifCodec.TryEncodeAvifInto(rgba, 48, 32, dst.AsSpan(0, avifExpected.Length - 1), out int avifFail, quality: 85));
        Assert.AreEqual(0, avifFail);
    }

    private static void VerifyFormat(RgbaImage img, ImageFormat fmt, in CodecOptions opts, byte[] dst)
    {
        byte[] expected = ImageCodec.Encode(img, fmt, in opts, out _);
        bool ok = ImageCodec.TryEncodeInto(img, fmt, dst, in opts, out int written, out _);
        Assert.IsTrue(ok, $"TryEncodeInto failed for {fmt} Q={opts.Quality}");
        Assert.AreEqual(expected.Length, written, $"Length mismatch for {fmt} Q={opts.Quality}");
        CollectionAssert.AreEqual(expected, dst[..written]);

        bool smallOk = ImageCodec.TryEncodeInto(img, fmt, dst.AsSpan(0, expected.Length - 1), in opts, out int smallWritten, out _);
        Assert.IsFalse(smallOk, $"Expected false on undersized buffer for {fmt}");
        Assert.AreEqual(0, smallWritten);

        Assert.IsTrue(ImageCodec.TryDecode(dst.AsSpan(0, written), in opts, out RgbaImage? dec1, out _, out string? err1) && dec1 is not null, err1);
        Assert.IsTrue(ImageCodec.TryDecode(dst.AsSpan(0, written), in opts, out RgbaImage? dec2, out _, out string? err2) && dec2 is not null, err2);
        CollectionAssert.AreEqual(dec1.RgbaPixels, dec2.RgbaPixels);
    }

    private sealed class FakeDec : IVideoTrackDecoder { public string CodecFourCc => "hvc1"; public bool TryConfigure(in VideoTrackConfig c) => true; public bool TryDecodeFrame(ReadOnlySpan<byte> p, [NotNullWhen(true)] out RgbaImage? f) { f = new RgbaImage(2, 2, new byte[16]); return !p.IsEmpty; } public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> p, RgbaImage t, bool fr = true) => false; public void Reset() { } public void Dispose() { } }
}
