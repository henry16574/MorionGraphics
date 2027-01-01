using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using PointF = Morion.Graphics.PointF;
using RectF = Morion.Graphics.RectF;

namespace Morion.Graphics.Views.Maui.Tests;

/// <summary>
/// <see cref="MorionMauiImageViewer"/> 縮放、平移、座標換算與 ROI 框選單元測試。
/// </summary>
[TestClass]
public sealed class MorionMauiImageViewerTests
{
    /// <summary>驗證載入 RgbaImage 後可執行縮放、平移、Fit 重設與 ROI 框選並觸發 RoiSelected。</summary>
    [TestMethod]
    public void Given_LoadedRgbaImage_When_ZoomingAndDraggingRoi_Then_ProducesImageSourceAndRoi()
    {
        // Arrange
        using var viewer = new MorionMauiImageViewer();
        viewer.UpdateViewportSize(200, 200);
        var img = new RgbaImage(100, 100, new byte[100 * 100 * 4], false);
        RectF? selected = null;
        viewer.RoiSelected += r => selected = r;

        // Act
        viewer.DisplayImage(img);
        viewer.ApplyZoomAt(1.5f, 100f, 100f);
        viewer.BeginRoiDrag(40f, 40f);
        viewer.UpdateRoiDrag(140f, 140f);
        viewer.EndRoiDrag(140f, 140f);
        PointF back = viewer.ViewportToImage(viewer.ImageToViewport(new PointF(25f, 75f)));
        viewer.ResetView();

        // Assert
        Assert.IsNotNull(viewer.CurrentImageSource);
        Assert.IsNotNull(selected);
        Assert.AreEqual(25f, back.X, 1e-3f);
        Assert.AreEqual(75f, back.Y, 1e-3f);
        Assert.AreEqual(1f, viewer.ZoomFactor, 1e-4f);
    }

    /// <summary>驗證傳入 NaN 縮放倍率時會被安全忽略。</summary>
    [TestMethod]
    public void Given_NaNZoomFactor_When_SettingZoomFactor_Then_IgnoresInvalidValue()
    {
        // Arrange
        using var viewer = new MorionMauiImageViewer();

        // Act
        viewer.ZoomFactor = float.NaN;

        // Assert
        Assert.AreEqual(1f, viewer.ZoomFactor);
    }
}
