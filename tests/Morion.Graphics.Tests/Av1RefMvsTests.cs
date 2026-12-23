using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>AV1 參考運動向量候選堆疊（<see cref="Av1RefMvsFrame"/>）擴充搜尋與精度修正單元測試。</summary>
[TestClass]
public sealed class Av1RefMvsTests
{
    private static Av1RefMvsFrame CreateFrame(bool allowHighPrecisionMv = true, bool forceIntegerMv = false)
    {
        var seq = new Av1SequenceHeader { OrderHintBits = 8 };
        var fh = new Av1FrameHeader
        {
            FrameWidth = 64,
            FrameHeight = 64,
            OrderHint = 16,
            AllowHighPrecisionMv = allowHighPrecisionMv,
            ForceIntegerMv = forceIntegerMv
        };
        var slots = new Av1ReferenceSlot?[7];
        for (int i = 0; i < 7; i++)
            slots[i] = new Av1ReferenceSlot(seq, new Av1FrameHeader { OrderHint = 15 - i }, mvCols8: 8, mvRows8: 8);

        return new Av1RefMvsFrame(seq, fh, bw4: 16, bh4: 16, slots);
    }

    /// <summary>
    /// 驗證單參考擴充搜尋在已有 1 個候選且遇到雙參考（Compound）鄰塊時，會將該鄰塊兩個相異 MV 皆加入堆疊使總數達 3，
    /// 避免提前截斷導致第二位元 DRL 上下文解碼失步（對標 AV1 §7.10.2.12 與 dav1d add_single_extended_candidate）。
    /// </summary>
    [TestMethod]
    public void Given_OneCandidateAndCompoundNeighborWithDistinctMvs_When_FindMvStack_Then_AddsBothExtendedMvsToCountThree()
    {
        // Arrange
        using Av1RefMvsFrame refMvs = CreateFrame();
        refMvs.SplatOneRef(Av1BlockSize.Block8x8, bx4: 2, by4: 2, bw4: 2, bh4: 2, ref0: 1, hasInterIntra: false, Av1InterMode.NewMv, new Av1Mv { X = 4, Y = -4 });
        refMvs.SplatTwoRef(Av1BlockSize.Block8x8, bx4: 4, by4: 2, bw4: 2, bh4: 2, ref0: 0, ref1: 2, compMode: 7, new Av1Mv { X = 12, Y = 8 }, new Av1Mv { X = -20, Y = 16 });
        refMvs.SplatIntra(Av1BlockSize.Block8x8, bx4: 2, by4: 4, bw4: 2, bh4: 2);
        Span<Av1RefMvCandidate> stack = stackalloc Av1RefMvCandidate[8];

        // Act
        refMvs.FindMvStack(stack, out int cnt, out _, ref0: 2, ref1: -1, Av1BlockSize.Block8x8, hasTopRight: false, bx4: 4, by4: 4, 0, 16, 0, 16);

        // Assert
        Assert.AreEqual(3, cnt);
        Assert.AreEqual(new Av1Mv { X = 4, Y = -4 }, stack[0].Mv0);
        Assert.AreEqual(new Av1Mv { X = 12, Y = 8 }, stack[1].Mv0);
        Assert.AreEqual(2, stack[1].Weight);
        Assert.AreEqual(new Av1Mv { X = -20, Y = 16 }, stack[2].Mv0);
        Assert.AreEqual(2, stack[2].Weight);
    }

    /// <summary>驗證單參考擴充搜尋遇到雙參考鄰塊含重複 MV 時會正確去重，不重複推入堆疊。</summary>
    [TestMethod]
    public void Given_OneCandidateAndCompoundNeighborWithDuplicateMv_When_FindMvStack_Then_DeduplicatesToCountTwo()
    {
        // Arrange
        using Av1RefMvsFrame refMvs = CreateFrame();
        refMvs.SplatOneRef(Av1BlockSize.Block8x8, bx4: 2, by4: 2, bw4: 2, bh4: 2, ref0: 1, hasInterIntra: false, Av1InterMode.NewMv, new Av1Mv { X = 4, Y = -4 });
        refMvs.SplatTwoRef(Av1BlockSize.Block8x8, bx4: 4, by4: 2, bw4: 2, bh4: 2, ref0: 0, ref1: 2, compMode: 7, new Av1Mv { X = 12, Y = 8 }, new Av1Mv { X = 4, Y = -4 });
        refMvs.SplatIntra(Av1BlockSize.Block8x8, bx4: 2, by4: 4, bw4: 2, bh4: 2);
        Span<Av1RefMvCandidate> stack = stackalloc Av1RefMvCandidate[8];

        // Act
        refMvs.FindMvStack(stack, out int cnt, out _, ref0: 2, ref1: -1, Av1BlockSize.Block8x8, hasTopRight: false, bx4: 4, by4: 4, 0, 16, 0, 16);

        // Assert
        Assert.AreEqual(2, cnt);
        Assert.AreEqual(new Av1Mv { X = 4, Y = -4 }, stack[0].Mv0);
        Assert.AreEqual(new Av1Mv { X = 12, Y = 8 }, stack[1].Mv0);
    }

    /// <summary>驗證單參考擴充搜尋在第一個鄰塊已將候選數補滿至 2 以上後，外層迴圈不再掃描後續鄰塊。</summary>
    [TestMethod]
    public void Given_TwoDistinctNeighbors_When_FirstNeighborFillsTwoCandidates_Then_StopsScanningSubsequentNeighbors()
    {
        // Arrange
        using Av1RefMvsFrame refMvs = CreateFrame();
        refMvs.SplatTwoRef(Av1BlockSize.Block8x8, bx4: 4, by4: 2, bw4: 2, bh4: 2, ref0: 0, ref1: 2, compMode: 7, new Av1Mv { X = 12, Y = 8 }, new Av1Mv { X = -20, Y = 16 });
        refMvs.SplatOneRef(Av1BlockSize.Block8x8, bx4: 2, by4: 4, bw4: 2, bh4: 2, ref0: 0, hasInterIntra: false, Av1InterMode.NewMv, new Av1Mv { X = 40, Y = 40 });
        Span<Av1RefMvCandidate> stack = stackalloc Av1RefMvCandidate[8];

        // Act
        refMvs.FindMvStack(stack, out int cnt, out _, ref0: 2, ref1: -1, Av1BlockSize.Block8x8, hasTopRight: false, bx4: 4, by4: 4, 0, 16, 0, 16);

        // Assert
        Assert.AreEqual(2, cnt);
        Assert.AreEqual(new Av1Mv { X = 12, Y = 8 }, stack[0].Mv0);
        Assert.AreEqual(new Av1Mv { X = -20, Y = 16 }, stack[1].Mv0);
    }

    /// <summary>驗證停用高解析度 MV（AllowHighPrecisionMv = false）時，FixMvPrecision 將 1/8 像素奇數分量向零對齊為 1/4 像素偶數。</summary>
    [TestMethod]
    public void Given_LowPrecisionFrameHeader_When_FixMvPrecision_Then_RoundsOddEighthPelTowardZero()
    {
        // Arrange
        var fh = new Av1FrameHeader { AllowHighPrecisionMv = false, ForceIntegerMv = false };
        var mv = new Av1Mv { X = 5, Y = -7 };

        // Act
        Av1RefMvsFrame.FixMvPrecision(fh, ref mv);

        // Assert
        Assert.AreEqual(new Av1Mv { X = 4, Y = -6 }, mv);
    }

    /// <summary>驗證啟用整數 MV（ForceIntegerMv = true）時，FixMvPrecision 將分數像素分量四捨五入至整數像素（8 的倍數）。</summary>
    [TestMethod]
    public void Given_ForceIntegerMvFrameHeader_When_FixMvPrecision_Then_RoundsToFullPelMultipleOfEight()
    {
        // Arrange
        var fh = new Av1FrameHeader { AllowHighPrecisionMv = true, ForceIntegerMv = true };
        var mv = new Av1Mv { X = 5, Y = -5 };

        // Act
        Av1RefMvsFrame.FixMvPrecision(fh, ref mv);

        // Assert
        Assert.AreEqual(new Av1Mv { X = 8, Y = -8 }, mv);
    }
}
