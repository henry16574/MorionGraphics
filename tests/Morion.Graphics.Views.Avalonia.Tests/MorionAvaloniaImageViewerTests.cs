using Avalonia;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using PointF = Morion.Graphics.PointF;
using RectF = Morion.Graphics.RectF;

namespace Morion.Graphics.Views.Avalonia.Tests;

/// <summary>
/// <see cref="MorionAvaloniaImageViewer"/> 縮放、平移、座標換算與 ROI 框選單元測試。
/// </summary>
[TestClass]
public sealed class MorionAvaloniaImageViewerTests
{
    /// <summary>驗證載入 RgbaImage 後可執行縮放、平移與 ROI 框選並觸發 RoiSelected。</summary>
    [TestMethod]
    public void Given_LoadedRgbaImage_When_ZoomingPanningAndDraggingRoi_Then_RaisesRoiSelected()
    {
        // Arrange
        using var viewer = new MorionAvaloniaImageViewer { Width = 200, Height = 200 };
        viewer.Measure(new Size(200, 200));
        viewer.Arrange(new Rect(0, 0, 200, 200));
        var img = new RgbaImage(100, 100, new byte[100 * 100 * 4], false);
        RectF? selected = null;
        viewer.RoiSelected += r => selected = r;

        // Act
        viewer.DisplayImage(img);
        viewer.ApplyZoomAt(new PointF(100f, 100f), 120f);
        viewer.ApplyPanDelta(10f, -5f);
        viewer.BeginRoiDrag(new PointF(50f, 50f));
        viewer.UpdateRoiDrag(new PointF(150f, 150f));
        viewer.EndRoiDrag(new PointF(150f, 150f));

        // Assert
        Assert.IsNotNull(viewer.CurrentBitmap);
        Assert.AreEqual(1.25f, viewer.ZoomFactor, 1e-4f);
        Assert.IsNotNull(selected);
        Assert.IsTrue(selected.Value.Width > 0f);
    }

    /// <summary>驗證 Dispose 後呼叫 DisplayImage 會拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedViewer_When_CallingDisplayImage_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var viewer = new MorionAvaloniaImageViewer();
        viewer.Dispose();
        var img = new RgbaImage(4, 4, new byte[64], false);

        // Act & Assert
        Assert.ThrowsException<ObjectDisposedException>(() => viewer.DisplayImage(img));
    }
}
