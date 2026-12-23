using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>AV1 Deblock、ComputeFilterLevel Inter 預留參數、CDEF、Superres、Loop Restoration 與非破壞性 Film Grain 單元測試。</summary>
[TestClass]
public sealed class Av1FiltersAndFilmGrainTests
{
    private static string Av1FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", "Av1", name);

    /// <summary>驗證 BuildLimitLut 於 sharpness=0 與 sharpness=5 分支正確計算 E/I 門檻。</summary>
    [TestMethod]
    public void Given_SharpnessZeroAndFive_When_BuildLimitLut_Then_HigherSharpnessLowersInteriorLimit()
    {
        // Arrange
        Span<byte> e0 = stackalloc byte[64], i0 = stackalloc byte[64];
        Span<byte> e5 = stackalloc byte[64], i5 = stackalloc byte[64];

        // Act
        Av1LoopFilter.BuildLimitLut(0, e0, i0);
        Av1LoopFilter.BuildLimitLut(5, e5, i5);

        // Assert
        Assert.AreEqual(20, i0[20]);
        Assert.IsTrue(i5[20] < i0[20]);
        Assert.AreEqual((byte)((2 * (20 + 2)) + i0[20]), e0[20]);
    }

    /// <summary>驗證 Deblocking 4-tap FilterEdge 能平滑量化階梯邊界。</summary>
    [TestMethod]
    public void Given_StepEdge_When_FilterEdge4Tap_Then_SmoothsBoundaryPixels()
    {
        // Arrange
        byte[] buf = new byte[4 * 8];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 8; x++)
                buf[(y * 8) + x] = x < 4 ? (byte)100 : (byte)112;

        // Act
        Av1LoopFilter.FilterEdge<byte>(buf, 4, 8, 1, e: 40, iLim: 20, hThresh: 4, wd: 4, bitDepthMin8: 0, maxSample: 255);

        // Assert
        Assert.IsTrue(buf[3] > 100 && buf[4] < 112);
    }

    /// <summary>驗證 ComputeFilterLevel 於 IntraFrame 不套用 modeDelta，但於非 Intra refFrame 同時套用 refDelta 與 modeDelta。</summary>
    [TestMethod]
    public void Given_RefAndModeDeltas_When_ComputeFilterLevel_Then_AppliesModeDeltaOnlyForInter()
    {
        // Arrange
        var fh = new Av1FrameHeader { LfDeltaEnabled = true };
        fh.LfLevel[0] = 20;
        fh.LfRefDeltas[Av1Constants.IntraFrame] = 2;
        fh.LfRefDeltas[1] = 3; // LAST_FRAME
        fh.LfModeDeltas[0] = -4;
        fh.LfModeDeltas[1] = 5;
        sbyte[] dlf = [0, 0, 0, 0];

        // Act
        byte intraLvl = Av1FrameState<byte>.ComputeFilterLevel(fh, 0, dlf, 0, Av1Constants.IntraFrame, modeDeltaIdx: 1);
        byte interLvl = Av1FrameState<byte>.ComputeFilterLevel(fh, 0, dlf, 0, refFrame: 1, modeDeltaIdx: 1);

        // Assert
        Assert.AreEqual((byte)22, intraLvl);
        Assert.AreEqual((byte)28, interLvl);
    }

    /// <summary>驗證 CDEF FindDirection 對垂直條紋區塊輸出垂直方向與非零變異數。</summary>
    [TestMethod]
    public void Given_VerticalStripeBlock_When_FindDirection_Then_DetectsNonZeroVariance()
    {
        // Arrange
        byte[] block = new byte[64];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                block[(y * 8) + x] = (x & 1) == 0 ? (byte)60 : (byte)200;

        // Act
        int dir = Av1CdefFilter.FindDirection<byte>(block, 0, 8, 0, out uint variance);

        // Assert
        Assert.AreEqual(6, dir);
        Assert.IsTrue(variance > 0);
    }

    /// <summary>驗證 Av1PreCdefBoundaries.Capture 在 y=54..57 精確截取 Luma 4 行 Stripe 邊界。</summary>
    [TestMethod]
    public void Given_GradientFrame_When_CapturePreCdefBoundaries_Then_CapturesRows54To57()
    {
        // Arrange
        using var fb = new Av1FrameBuffer<byte>(64, 64, 64, 1, 1, 8, isMono: true, alignedLumaWidth: 64, alignedLumaHeight: 64);
        Span<byte> ySpan = fb.PlaneY.Span;
        for (int y = 0; y < 64; y++)
            ySpan.Slice(fb.PlaneY.OriginOffset + (y * fb.PlaneY.Stride), 64).Fill((byte)y);

        // Act
        Av1PreCdefBoundaries<byte> snap = Av1PreCdefBoundaries<byte>.Capture(fb);

        // Assert
        Assert.AreEqual((byte)54, snap.LinesY[0]);
        Assert.AreEqual((byte)55, snap.LinesY[64]);
        Assert.AreEqual((byte)56, snap.LinesY[128]);
        Assert.AreEqual((byte)57, snap.LinesY[192]);
    }

    /// <summary>驗證 Superres 8-tap 水平放大器於常數平面保持精確常數值。</summary>
    [TestMethod]
    public void Given_ConstantCodedFrame_When_SuperresUpscaled_Then_PreservesExactConstantValue()
    {
        // Arrange
        var seq = new Av1SequenceHeader { BitDepth = 8, Monochrome = true, SubsamplingX = 1, SubsamplingY = 1 };
        var fh = new Av1FrameHeader { SuperresEnabled = true, SuperresDenom = 12, FrameWidth = 42, UpscaledWidth = 64, FrameHeight = 32 };
        using var st = new Av1FrameState<byte>(seq, fh);
        st.PlaneY.Span.Fill(137);
        Av1PreCdefBoundaries<byte>? pre = Av1PreCdefBoundaries<byte>.Capture(st.FrameBuffer);

        // Act
        Av1SuperresUpscaler.Apply(st, ref pre);

        // Assert
        Assert.AreEqual(64, st.FrameBuffer.UpscaledWidth);
        Assert.AreEqual((byte)137, st.PlaneY.Span[st.PlaneY.OriginOffset + 32]);
    }

    /// <summary>驗證 Loop Restoration Wiener 濾波器對單位衝激權重保持像素不變。</summary>
    [TestMethod]
    public void Given_IdentityWienerParams_When_ApplyWienerStripe_Then_PreservesPixels()
    {
        // Arrange
        const int stride = 390;
        int[] tmp = new int[14 * stride];
        byte[] dst = new byte[8 * 8];
        for (int j = 0; j < 14; j++)
            for (int i = 0; i < 14; i++)
                tmp[(j * stride) + i] = 100;
        var lr = new Av1RestorationUnit { Type = Av1RestorationType.Wiener };

        // Act
        Av1LoopRestoration.ApplyWienerStripe<byte>(dst, 0, 8, tmp, 0, 0, 8, 8, lr, 8, 255);

        // Assert
        Assert.IsTrue(dst.All(p => p == 100));
    }

    /// <summary>驗證 Loop Restoration SGR 混合模式於常數平面保持精確常數。</summary>
    [TestMethod]
    public void Given_ConstantPlane_When_ApplySgrStripe_Then_PreservesConstantValue()
    {
        // Arrange
        const int stride = 390;
        int[] tmp = new int[14 * stride];
        Array.Fill(tmp, 145);
        byte[] dst = new byte[8 * 8];
        Array.Fill(dst, (byte)145);
        var lr = new Av1RestorationUnit { Type = Av1RestorationType.Sgrproj, SgrIdx = 0, SgrX0 = 32, SgrX1 = 32 };

        // Act
        Av1LoopRestoration.ApplySgrStripe<byte>(dst, 0, 8, tmp, 0, 0, 8, 8, lr, 8, 255);

        // Assert
        Assert.IsTrue(dst.All(p => p == 145));
    }

    /// <summary>驗證 Film Grain 合成嚴格為非破壞性：DisplayBuffer 具差異，但 ReconstructedBuffer 參考幀完全不被修改。</summary>
    [TestMethod]
    public void Given_RealFilmGrainAvif_When_DecodedBySession_Then_ReconstructedBufferRemainsUntouched()
    {
        // Arrange
        byte[] avifBytes = File.ReadAllBytes(Av1FixturePath("aom_filmgrain.avif"));
        Assert.IsTrue(IsoBmffContainer.TryParse(avifBytes, out IsoBmffParsedItem? item) && item is not null);
        using var session = new Av1DecoderSession();

        // Act
        bool ok = session.TryDecodeObuStream(item.PrimaryBitstream, out Av1DecodedFrame? frame, item.CodecConfig.AsSpan(4));

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(frame);
        using (frame)
        {
            Assert.IsTrue(frame.FrameHeader.FilmGrain.ApplyGrain);
            Assert.IsFalse(ReferenceEquals(frame.ReconstructedBuffer, frame.DisplayBuffer));
            var recon = (Av1FrameBuffer<byte>)frame.ReconstructedBuffer;
            var disp = (Av1FrameBuffer<byte>)frame.DisplayBuffer;
            int diffs = 0;
            for (int y = 0; y < frame.Height; y++)
            {
                ReadOnlySpan<byte> rRow = recon.PlaneY.Span.Slice(recon.PlaneY.OriginOffset + (y * recon.PlaneY.Stride), frame.Width);
                ReadOnlySpan<byte> dRow = disp.PlaneY.Span.Slice(disp.PlaneY.OriginOffset + (y * disp.PlaneY.Stride), frame.Width);
                for (int x = 0; x < frame.Width; x++)
                    if (rRow[x] != dRow[x]) diffs++;
            }
            Assert.IsTrue(diffs > 0, "Film Grain 應該在 DisplayBuffer 上產生雜訊，而非留空。");
            Assert.AreSame(recon, session.GetReferenceFrame(0));
        }
    }
}
