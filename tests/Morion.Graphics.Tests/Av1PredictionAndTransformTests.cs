using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>AV1 幀內預測全分支、變換矩陣調度、WHT 可逆往返與 ResolveTransformType 單元測試。</summary>
[TestClass]
public sealed class Av1PredictionAndTransformTests
{
    private static int[] MakeEdgeBuf(int topVal, int leftVal, int tlVal)
    {
        int[] buf = new int[257];
        Array.Fill(buf, leftVal, 0, 128);
        buf[128] = tlVal;
        Array.Fill(buf, topVal, 129, 128);
        return buf;
    }

    /// <summary>驗證 Dc 模式正確計算上緣與左緣平均值。</summary>
    [TestMethod]
    public void Given_TopAndLeftEdges_When_PredictDc_Then_FillsWithAverage()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(100, 140, 120);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeDc, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p == 120));
    }

    /// <summary>驗證 TopDc 模式僅依據上緣像素計算平均值。</summary>
    [TestMethod]
    public void Given_OnlyTopEdge_When_PredictTopDc_Then_FillsWithTopAverage()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(80, 200, 100);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeTopDc, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p == 80));
    }

    /// <summary>驗證 LeftDc 模式僅依據左緣像素計算平均值。</summary>
    [TestMethod]
    public void Given_OnlyLeftEdge_When_PredictLeftDc_Then_FillsWithLeftAverage()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(80, 200, 100);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeLeftDc, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p == 200));
    }

    /// <summary>驗證 Dc128 模式固定填入位元深度中位值 128（8-bit）。</summary>
    [TestMethod]
    public void Given_EightBitBlock_When_PredictDc128_Then_FillsWith128()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(10, 20, 30);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeDc128, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p == 128));
    }

    /// <summary>驗證 Vert 模式逐欄複製上緣像素。</summary>
    [TestMethod]
    public void Given_TopGradient_When_PredictVert_Then_RepeatsColumnsVertically()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(0, 0, 0);
        edge[129] = 10; edge[130] = 20; edge[131] = 30; edge[132] = 40;
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeVert, 0, 4, 4, 8, false, false);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30, 40, 10, 20, 30, 40, 10, 20, 30, 40, 10, 20, 30, 40 }, dst);
    }

    /// <summary>驗證 Horz 模式逐列複製左緣像素。</summary>
    [TestMethod]
    public void Given_LeftGradient_When_PredictHorz_Then_RepeatsRowsHorizontally()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(0, 0, 0);
        edge[127] = 15; edge[126] = 25; edge[125] = 35; edge[124] = 45;
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeHorz, 0, 4, 4, 8, false, false);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 15, 15, 15, 15, 25, 25, 25, 25, 35, 35, 35, 35, 45, 45, 45, 45 }, dst);
    }

    /// <summary>驗證 Paeth 模式於均勻邊界精確輸出邊界常數。</summary>
    [TestMethod]
    public void Given_UniformEdges_When_PredictPaeth_Then_ProducesExactConstant()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(90, 90, 90);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModePaeth, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p == 90));
    }

    /// <summary>驗證 Smooth、SmoothV 與 SmoothH 三種平滑模式皆產生合法內插結果。</summary>
    [TestMethod]
    public void Given_OppositeEdges_When_PredictSmooth_Then_InterpolatesBetweenBoundaries()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(50, 200, 125);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeSmooth, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p is >= 50 and <= 200));
    }

    /// <summary>驗證 SmoothV 模式沿垂直方向內插。</summary>
    [TestMethod]
    public void Given_TopAndLeftEdges_When_PredictSmoothV_Then_ProducesInRangeValues()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(40, 160, 100);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeSmoothV, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p is >= 40 and <= 160));
    }

    /// <summary>驗證 SmoothH 模式沿水平方向內插。</summary>
    [TestMethod]
    public void Given_TopAndLeftEdges_When_PredictSmoothH_Then_ProducesInRangeValues()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(180, 60, 120);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeSmoothH, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => p is >= 60 and <= 180));
    }

    /// <summary>驗證方向角度預測 Z1、Z2、Z3 分支皆可對合法斜角輸出正確區間像素。</summary>
    [TestMethod]
    public void Given_DirectionalAngleZ1_When_PredictZ1_Then_ProducesInRangePixels()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(120, 120, 120);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeZ1, 45, 4, 4, 8, false, true);

        // Assert
        Assert.IsTrue(dst.All(p => p == 120));
    }

    /// <summary>驗證方向角度預測 Z2 分支。</summary>
    [TestMethod]
    public void Given_DirectionalAngleZ2_When_PredictZ2_Then_ProducesExpectedConstant()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(77, 77, 77);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeZ2, 135, 4, 4, 8, false, true);

        // Assert
        Assert.IsTrue(dst.All(p => p == 77));
    }

    /// <summary>驗證方向角度預測 Z3 分支。</summary>
    [TestMethod]
    public void Given_DirectionalAngleZ3_When_PredictZ3_Then_ProducesExpectedConstant()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(95, 95, 95);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeZ3, 225, 4, 4, 8, false, true);

        // Assert
        Assert.IsTrue(dst.All(p => p == 95));
    }

    /// <summary>驗證遞迴 FilterIntra 模式（FILTER_PRED）輸出合法 8-bit 像素。</summary>
    [TestMethod]
    public void Given_ConstantEdges_When_PredictFilterIntra_Then_ProducesStableValues()
    {
        // Arrange
        int[] edge = MakeEdgeBuf(128, 128, 128);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.Predict(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeFilter, 0, 4, 4, 8, false, false);

        // Assert
        Assert.IsTrue(dst.All(p => Math.Abs(p - 128) <= 2));
    }

    /// <summary>驗證 CFL AC 建置與預測於零均值亮度區塊正確輸出 DC 值。</summary>
    [TestMethod]
    public void Given_FlatLumaAndAlpha_When_PredictCfl_Then_OutputsDcValue()
    {
        // Arrange
        byte[] yPlane = new byte[64];
        Array.Fill(yPlane, (byte)150);
        short[] ac = new short[16];
        int[] edge = MakeEdgeBuf(110, 110, 110);
        byte[] dst = new byte[16];

        // Act
        Av1IntraPrediction.BuildCflAc(ac, yPlane, 0, 8, 0, 0, 4, 4, 1, 1);
        Av1IntraPrediction.PredictCfl(dst, 0, 4, edge, 128, 4, 4, Av1IntraPrediction.ModeDc, ac, 8, 8);

        // Assert
        Assert.IsTrue(dst.All(p => p == 110));
    }

    /// <summary>驗證調色盤預測（PredictPalette）依索引精確填色。</summary>
    [TestMethod]
    public void Given_PaletteAndIndices_When_PredictPalette_Then_MapsColorsExactly()
    {
        // Arrange
        ushort[] pal = [10, 200, 0, 0, 0, 0, 0, 0];
        byte[] idx = [0, 1, 1, 0];
        byte[] dst = new byte[4];

        // Act
        Av1IntraPrediction.PredictPalette(dst, 0, 2, pal, idx, 2, 2);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 10, 200, 200, 10 }, dst);
    }

    /// <summary>驗證 ForwardWht4x4 與 InvWht4x4Add 為精確無損可逆配對（0 誤差）。</summary>
    [TestMethod]
    public void Given_MixedPositiveNegativeResiduals_When_WhtForwardAndInverse_Then_IsBitExact()
    {
        // Arrange
        int[] residual = [-12, 34, -56, 78, 9, -11, 23, -45, 0, 127, -128, 5, 19, -22, 63, -64];
        int[] qcoeff = new int[16];
        int[] dq = new int[16];
        byte[] dst = new byte[16];
        Array.Fill(dst, (byte)128);

        // Act
        Av1ForwardTransform.ForwardWht4x4(residual, qcoeff);
        for (int i = 0; i < 16; i++) dq[i] = qcoeff[i] * 4;
        Av1InverseTransform.AddInverseTransform(dst, 0, 4, dq, 15, Av1TxSize.Tx4x4, Av1TxType.WhtWht, 8);

        // Assert
        byte[] expected = residual.Select(r => (byte)Math.Clamp(128 + r, 0, 255)).ToArray();
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>驗證 GetRowShift 對代表性正方形與長方形 TxSize 回傳正確位移。</summary>
    [TestMethod]
    public void Given_VariousTxSizes_When_GetRowShift_Then_ReturnsSpecShifts()
    {
        // Arrange
        Av1TxSize[] sizes = [Av1TxSize.Tx4x4, Av1TxSize.Tx8x8, Av1TxSize.Tx16x16, Av1TxSize.Tx32x32, Av1TxSize.Tx64x64];

        // Act
        int[] shifts = sizes.Select(Av1InverseTransform.GetRowShift).ToArray();

        // Assert
        CollectionAssert.AreEqual(ExpectedShifts, shifts);
    }

    private static readonly int[] ExpectedShifts = [0, 1, 2, 2, 2];

    /// <summary>驗證 ResolveTransformType 在無損區段回傳 WhtWht。</summary>
    [TestMethod]
    public void Given_LosslessSegment_When_ResolveTransformType_Then_ReturnsWhtWht()
    {
        // Arrange
        var fh = new Av1FrameHeader();
        fh.SegLossless[0] = true;
        using var cdf = new Av1CdfContext(0);
        var msac = new Av1MsacDecoder([0, 0, 0, 0]);

        // Act
        Av1TxType tp = Av1CoeffDecoder.ResolveTransformType(
            ref msac, cdf, fh, Av1Tables.TxfmDimensions[(int)Av1TxSize.Tx4x4],
            segId: 0, isIntra: true, isChroma: false, yMode: 0, yAngle: 0, uvMode: 0, lumaTxType: Av1TxType.DctDct);

        // Assert
        Assert.AreEqual(Av1TxType.WhtWht, tp);
    }

    /// <summary>驗證 ResolveTransformType 在 Inter + ReducedTxSet 分支讀取 TxtpInter3 並回傳 DctDct 或 Idtx。</summary>
    [TestMethod]
    public void Given_InterReducedTxSet_When_ResolveTransformType_Then_ReturnsDctOrIdtx()
    {
        // Arrange
        var fh = new Av1FrameHeader { ReducedTxSet = true };
        fh.SegQIdx[0] = 64;
        using var cdf = new Av1CdfContext(64);
        var enc = new Av1MsacEncoder();
        enc.WriteBoolAdapt(cdf.TxtpInter3(0), 0); // 0 -> Idtx
        byte[] coded = enc.Flush();
        using var decCdf = new Av1CdfContext(64);
        var msac = new Av1MsacDecoder(coded);

        // Act
        Av1TxType tp = Av1CoeffDecoder.ResolveTransformType(
            ref msac, decCdf, fh, Av1Tables.TxfmDimensions[(int)Av1TxSize.Tx4x4],
            segId: 0, isIntra: false, isChroma: false, yMode: 0, yAngle: 0, uvMode: 0, lumaTxType: Av1TxType.DctDct);

        // Assert
        Assert.AreEqual(Av1TxType.Idtx, tp);
    }

    /// <summary>驗證 ResolveTransformType 在 Intra 色度平面依 TxtpFromUvMode 查表推導。</summary>
    [TestMethod]
    public void Given_IntraChromaVertMode_When_ResolveTransformType_Then_ReturnsAdstDct()
    {
        // Arrange
        var fh = new Av1FrameHeader();
        fh.SegQIdx[0] = 80;
        using var cdf = new Av1CdfContext(80);
        var msac = new Av1MsacDecoder([0, 0, 0, 0]);

        // Act
        Av1TxType tp = Av1CoeffDecoder.ResolveTransformType(
            ref msac, cdf, fh, Av1Tables.TxfmDimensions[(int)Av1TxSize.Tx8x8],
            segId: 0, isIntra: true, isChroma: true, yMode: 0, yAngle: 0, uvMode: (int)Av1IntraMode.Vert, lumaTxType: Av1TxType.DctDct);

        // Assert
        Assert.AreEqual(Av1TxType.AdstDct, tp);
    }

    /// <summary>驗證 ForwardDct 非支援尺寸時拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_UnsupportedDctSize_When_ForwardDct_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        int[] res = new int[9];
        int[] coeff = new int[9];

        // Act
        Action act = () => Av1ForwardTransform.ForwardDct(res, 3, 3, coeff);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }
}
