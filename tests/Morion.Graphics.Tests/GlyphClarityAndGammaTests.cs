using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <see cref="GlyphClarityAndGamma"/> 前景亮度感知 Gamma 混色查表、光學筆劃微增與垂直筆劃像素網格對齊。
/// </summary>
[TestClass]
public sealed class GlyphClarityAndGammaTests
{
    /// <summary>
    /// 驗證白色前景 Gamma 查表會拉升半覆蓋率像素（避免黑底白字發灰發暗）並保留端點 0 與 255。
    /// </summary>
    [TestMethod]
    public void Given_WhiteForegroundColor_When_GetCoverageLutRef_Then_LiftsMidCoverageAndPreservesEndpoints()
    {
        // Arrange
        const int r = 255, g = 255, b = 255;

        // Act
        ref byte lut = ref GlyphClarityAndGamma.GetCoverageLutRef(r, g, b);
        byte v0 = lut;
        byte vMid = System.Runtime.CompilerServices.Unsafe.Add(ref lut, 128);
        byte v255 = System.Runtime.CompilerServices.Unsafe.Add(ref lut, 255);

        // Assert
        Assert.AreEqual(0, v0);
        Assert.IsTrue(vMid >= 170, $"Expected white mid-coverage >= 170, got {vMid}.");
        Assert.AreEqual(255, v255);
    }

    /// <summary>
    /// 驗證黑色前景 Gamma 查表採用暗字增強對比曲線（避免白底黑字發毛變糊）並保留端點 0 與 255。
    /// </summary>
    [TestMethod]
    public void Given_BlackForegroundColor_When_GetCoverageLutRef_Then_UsesDarkCalibratedCurveAndPreservesEndpoints()
    {
        // Arrange
        const int r = 0, g = 0, b = 0;

        // Act
        ref byte lut = ref GlyphClarityAndGamma.GetCoverageLutRef(r, g, b);
        byte v0 = lut;
        byte vMid = System.Runtime.CompilerServices.Unsafe.Add(ref lut, 128);
        byte v255 = System.Runtime.CompilerServices.Unsafe.Add(ref lut, 255);

        // Assert
        Assert.AreEqual(0, v0);
        Assert.IsTrue(vMid is >= 125 and <= 150, $"Expected balanced dark mid-coverage in [125, 150], got {vMid}.");
        Assert.AreEqual(255, v255);
    }

    /// <summary>
    /// 驗證中間亮度前景顏色之查表輸出介於黑字曲線與白字曲線之間。
    /// </summary>
    [TestMethod]
    public void Given_MidGrayForegroundColor_When_GetCoverageLutRef_Then_MonotonicallyBetweenBlackAndWhiteCurves()
    {
        // Arrange
        ref byte darkLut = ref GlyphClarityAndGamma.GetCoverageLutRef(0, 0, 0);
        ref byte lightLut = ref GlyphClarityAndGamma.GetCoverageLutRef(255, 255, 255);

        // Act
        ref byte midLut = ref GlyphClarityAndGamma.GetCoverageLutRef(128, 128, 128);
        byte darkVal = System.Runtime.CompilerServices.Unsafe.Add(ref darkLut, 128);
        byte midVal = System.Runtime.CompilerServices.Unsafe.Add(ref midLut, 128);
        byte lightVal = System.Runtime.CompilerServices.Unsafe.Add(ref lightLut, 128);

        // Assert
        Assert.IsTrue(darkVal < midVal && midVal < lightVal,
            $"Expected {darkVal} < {midVal} < {lightVal}.");
    }

    /// <summary>
    /// 驗證小字號 14px 會啟用正向光學筆劃微增、20px 會線性遞減，且大字號或無效字號回傳 0。
    /// </summary>
    [TestMethod]
    public void Given_SmallMediumAndLargeFontSizes_When_ComputeHorizontalStemDarkenHalfPx_Then_TapersToZero()
    {
        // Arrange
        const float small = 14f;
        const float medium = 20f;
        const float large = 32f;
        const float invalid = 0f;

        // Act
        float dSmall = GlyphClarityAndGamma.ComputeHorizontalStemDarkenHalfPx(small);
        float dMedium = GlyphClarityAndGamma.ComputeHorizontalStemDarkenHalfPx(medium);
        float dLarge = GlyphClarityAndGamma.ComputeHorizontalStemDarkenHalfPx(large);
        float dInvalid = GlyphClarityAndGamma.ComputeHorizontalStemDarkenHalfPx(invalid);

        // Assert
        Assert.IsTrue(dSmall > 0f);
        Assert.IsTrue(dMedium > 0f && dMedium < dSmall);
        Assert.AreEqual(0f, dLarge);
        Assert.AreEqual(0f, dInvalid);
    }

    /// <summary>
    /// 驗證分數座標之水平細筆劃會被網格對齊到整數像素列且維持相鄰垂直邊端點連續無裂縫。
    /// </summary>
    [TestMethod]
    public void Given_FractionalHorizontalBar_When_ApplyVerticalStemGridFitting_Then_SnapsToIntegerRowsWithoutCracks()
    {
        // Arrange
        var edges = new List<GlyphEdge>
        {
            new(1f, -10.45f, 11f, -10.45f), // top edge (+x)
            new(11f, -10.45f, 11f, -9.55f), // right edge
            new(11f, -9.55f, 1f, -9.55f),   // bottom edge (-x)
            new(1f, -9.55f, 1f, -10.45f),   // left edge
        };

        // Act
        List<GlyphEdge> fitted = GlyphClarityAndGamma.ApplyVerticalStemGridFitting(edges, 16f);

        // Assert
        float topY = fitted[0].Y0;
        float botY = fitted[2].Y0;
        Assert.AreEqual(MathF.Round(topY), topY, 0.001f);
        Assert.AreEqual(MathF.Round(botY), botY, 0.001f);
        Assert.IsTrue(botY - topY >= 1.0f, $"Snapped bar collapsed: {topY} -> {botY}");
        Assert.AreEqual(topY, fitted[1].Y0, 0.001f);
        Assert.AreEqual(botY, fitted[1].Y1, 0.001f);
    }

    /// <summary>
    /// 驗證堆疊多條密集橫畫（如中文字「三」結構）進行網格對齊時會維持嚴格單調遞增不互相沾黏。
    /// </summary>
    [TestMethod]
    public void Given_StackedCjkLikeHorizontalBars_When_ApplyVerticalStemGridFitting_Then_PreservesStrictMonotonicOrder()
    {
        // Arrange
        var edges = new List<GlyphEdge>();
        float[] centers = [-12.0f, -9.3f, -6.6f];
        foreach (float c in centers)
        {
            float t = c - 0.45f;
            float b = c + 0.45f;
            edges.Add(new GlyphEdge(1f, t, 13f, t));
            edges.Add(new GlyphEdge(13f, t, 13f, b));
            edges.Add(new GlyphEdge(13f, b, 1f, b));
            edges.Add(new GlyphEdge(1f, b, 1f, t));
        }

        // Act
        List<GlyphEdge> fitted = GlyphClarityAndGamma.ApplyVerticalStemGridFitting(edges, 16f);

        // Assert
        for (int bar = 0; bar < 3; bar++)
        {
            float t = fitted[bar * 4].Y0;
            float b = fitted[(bar * 4) + 2].Y0;
            Assert.IsTrue(b > t + 0.9f, $"Bar {bar} collapsed: {t}..{b}");
            if (bar > 0)
            {
                float prevBot = fitted[((bar - 1) * 4) + 2].Y0;
                Assert.IsTrue(t > prevBot + 0.4f, $"Bar {bar} fused with previous: prevBot={prevBot}, top={t}");
            }
        }
    }

    /// <summary>
    /// 驗證空輪廓邊集合傳入網格對齊時應安全回傳空集合且不拋出例外（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyEdgeList_When_ApplyVerticalStemGridFitting_Then_ReturnsEmptyWithoutThrowing()
    {
        // Arrange
        var emptyEdges = new List<GlyphEdge>();

        // Act
        List<GlyphEdge> fitted = GlyphClarityAndGamma.ApplyVerticalStemGridFitting(emptyEdges, 16f);

        // Assert
        Assert.AreEqual(0, fitted.Count);
    }
}
