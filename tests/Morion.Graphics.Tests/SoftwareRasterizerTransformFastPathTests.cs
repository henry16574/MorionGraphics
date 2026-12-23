using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>驗證 2D 軟體光柵器變換快速路徑（旋轉圓、非等比縮放橢圓、無分支旋轉圓角矩形與子圖層偏移回退）之正確性。</summary>
[TestClass]
public sealed class SoftwareRasterizerTransformFastPathTests
{
    /// <summary>驗證旋轉後的實心圓應與未旋轉軸對齊實心圓產生完全一致的像素結果（正面）。</summary>
    [TestMethod]
    public void Given_RotatedTransform_When_FillCircleCalled_Then_MatchesUnrotatedCirclePixels()
    {
        // Arrange
        using var expectedSurface = GraphicsSurface.CreateSoftware(64, 64);
        using var actualSurface = GraphicsSurface.CreateSoftware(64, 64);
        Color bg = Color.Rgb(14, 18, 28);
        Color circleColor = Color.Rgba(248, 250, 252, 220);

        expectedSurface.Draw(c =>
        {
            c.Clear(bg);
            c.FillCircle(32f, 32f, 16f, circleColor);
        });

        // Act
        actualSurface.Draw(c =>
        {
            c.Clear(bg);
            int saved = c.Save();
            c.Translate(32f, 32f);
            c.RotateDegrees(37f);
            c.FillCircle(0f, 0f, 16f, circleColor);
            c.RestoreToCount(saved);
        });
        RgbaImage expected = expectedSurface.Snapshot();
        RgbaImage actual = actualSurface.Snapshot();

        // Assert
        CollectionAssert.AreEqual(expected.RgbaPixels, actual.RgbaPixels);
    }

    /// <summary>驗證非等比縮放並旋轉之圓形不會誤走正圓快路，應渲染為長軸明顯大於短軸之橢圓（分支覆蓋）。</summary>
    [TestMethod]
    public void Given_NonUniformScaleAndRotation_When_FillCircleCalled_Then_RendersStretchedEllipse()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(96, 96);

        // Act
        surface.Draw(c =>
        {
            c.Clear(Color.Rgb(0, 0, 0));
            int saved = c.Save();
            c.Translate(48f, 48f);
            c.Scale(2.5f, 0.5f);
            c.FillCircle(0f, 0f, 12f, Color.Rgb(255, 100, 40));
            c.RestoreToCount(saved);
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int farHorizontal = ((48 * 96) + 74) * 4;
        int farVertical = ((74 * 96) + 48) * 4;
        Assert.AreEqual(255, snap.RgbaPixels[farHorizontal]);
        Assert.AreEqual(0, snap.RgbaPixels[farVertical]);
    }

    /// <summary>驗證半徑為 0 之圓形不會修改背景像素（反向邊界）。</summary>
    [TestMethod]
    public void Given_ZeroRadiusCircle_When_FillCircleCalled_Then_LeavesBackgroundUnchanged()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(32, 32);
        Color bg = Color.Rgb(20, 40, 60);

        // Act
        surface.Draw(c =>
        {
            c.Clear(bg);
            c.Translate(16f, 16f);
            c.RotateDegrees(45f);
            c.FillCircle(0f, 0f, 0f, Color.Rgb(255, 255, 255));
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int center = ((16 * 32) + 16) * 4;
        Assert.AreEqual(20, snap.RgbaPixels[center]);
        Assert.AreEqual(40, snap.RgbaPixels[center + 1]);
        Assert.AreEqual(60, snap.RgbaPixels[center + 2]);
    }

    /// <summary>驗證一般角度旋轉圓角矩形（bothDirs 無分支區間裁切路徑）能正確繪製中心實心與外部留白（正面）。</summary>
    [TestMethod]
    public void Given_ObliqueRotation_When_FillRoundRectCalled_Then_FillsInteriorAndPreservesOutside()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(128, 128);
        Color bg = Color.Rgb(10, 15, 25);
        Color fill = Color.Rgb(14, 165, 233);

        // Act
        surface.Draw(c =>
        {
            c.Clear(bg);
            int saved = c.Save();
            c.Translate(64f, 64f);
            c.RotateDegrees(36f);
            c.FillRoundRect(new RectF(-36f, -24f, 72f, 48f), 10f, fill);
            c.RestoreToCount(saved);
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int center = ((64 * 128) + 64) * 4;
        int outer = ((4 * 128) + 4) * 4;
        Assert.AreEqual(14, snap.RgbaPixels[center]);
        Assert.AreEqual(165, snap.RgbaPixels[center + 1]);
        Assert.AreEqual(233, snap.RgbaPixels[center + 2]);
        Assert.AreEqual(10, snap.RgbaPixels[outer]);
    }

    /// <summary>驗證 90 度直角旋轉矩形（單軸退化回退分支）能正確交換寬高比例並著色（分支覆蓋）。</summary>
    [TestMethod]
    public void Given_NinetyDegreeRotation_When_FillRectCalled_Then_SwapsWidthAndHeightCorrectly()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(96, 96);

        // Act
        surface.Draw(c =>
        {
            c.Clear(Color.Rgb(0, 0, 0));
            int saved = c.Save();
            c.Translate(48f, 48f);
            c.RotateDegrees(90f);
            c.FillRect(new RectF(-30f, -8f, 60f, 16f), Color.Rgb(80, 220, 120));
            c.RestoreToCount(saved);
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int verticalArm = ((24 * 96) + 48) * 4;
        int horizontalOutside = ((48 * 96) + 24) * 4;
        Assert.AreEqual(80, snap.RgbaPixels[verticalArm]);
        Assert.AreEqual(220, snap.RgbaPixels[verticalArm + 1]);
        Assert.AreEqual(0, snap.RgbaPixels[horizontalOutside]);
    }

    /// <summary>驗證具偏移範圍之 SaveLayer 內繪製旋轉圓與圓角矩形時，熱／冷分支能正確交由複雜路徑並對齊偏移座標（分支覆蓋）。</summary>
    [TestMethod]
    public void Given_OffsetSaveLayer_When_DrawingRotatedShapes_Then_CompositesAtExpectedLayerOffset()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(128, 128);
        var layerBounds = new RectF(32f, 32f, 64f, 64f);

        // Act
        surface.Draw(c =>
        {
            c.Clear(Color.Rgb(0, 0, 0));
            using (c.SaveLayer(layerBounds, new LayerPaint { Opacity = 0.5f }))
            {
                int saved = c.Save();
                c.Translate(64f, 64f);
                c.RotateDegrees(45f);
                c.FillRoundRect(new RectF(-20f, -14f, 40f, 28f), 6f, Color.Rgb(200, 0, 0));
                c.FillCircle(0f, 0f, 8f, Color.Rgb(0, 0, 200));
                c.RestoreToCount(saved);
            }
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int center = ((64 * 128) + 64) * 4;
        int outsideLayer = ((8 * 128) + 8) * 4;
        Assert.IsTrue(snap.RgbaPixels[center + 2] >= 90 && snap.RgbaPixels[center + 2] <= 110);
        Assert.AreEqual(0, snap.RgbaPixels[outsideLayer + 2]);
    }
}
