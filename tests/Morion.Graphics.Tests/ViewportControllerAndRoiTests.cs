using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Tests;

/// <summary>
/// <see cref="MorionImageViewportController"/> 互動視口數學、零配置渲染與 <see cref="NativeWindowRoiSelector"/> 單元測試。
/// </summary>
[TestClass]
public sealed class ViewportControllerAndRoiTests
{
    /// <summary>驗證游標錨點縮放後錨點下方影像像素座標保持不變且 NaN 輸入被安全忽略。</summary>
    [TestMethod]
    public void Given_LoadedViewport_When_ZoomingAtAnchorAndPassingNaN_Then_AnchorStaysFixedAndNaNIgnored()
    {
        // Arrange
        var ctrl = new MorionImageViewportController();
        ctrl.SetImageSize(100, 100);
        var anchor = new PointF(120f, 80f);
        PointF beforeImg = ctrl.ViewportToImage(anchor, 400, 200);

        // Act
        bool zoomed = ctrl.ApplyWheelZoomAt(120f, anchor.X, anchor.Y, 400, 200);
        PointF afterImg = ctrl.ViewportToImage(anchor, 400, 200);
        ctrl.ZoomFactor = float.NaN;
        bool nanZoom = ctrl.ApplyZoomAt(float.PositiveInfinity, 10f, 10f, 400, 200);

        // Assert
        Assert.IsTrue(zoomed);
        Assert.IsFalse(nanZoom);
        Assert.AreEqual(beforeImg.X, afterImg.X, 1e-3f);
        Assert.AreEqual(beforeImg.Y, afterImg.Y, 1e-3f);
        Assert.AreEqual(1.25f, ctrl.ZoomFactor, 1e-4f);
    }

    /// <summary>驗證 ROI 拖曳與 RenderViewportInto 在暖機後穩態配置為 0 B。</summary>
    [TestMethod]
    public void Given_ViewportBuffers_When_RenderViewportIntoAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        var ctrl = new MorionImageViewportController();
        ctrl.SetImageSize(16, 16);
        byte[] src = new byte[16 * 16 * 4];
        byte[] dst = new byte[32 * 32 * 4];
        ctrl.BeginRoiDrag(4f, 4f);
        ctrl.UpdateRoiDrag(20f, 20f);
        ctrl.RenderViewportInto(src, dst, 32, 32);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        ctrl.RenderViewportInto(src, dst, 32, 32);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool hasRoi = ctrl.EndRoiDrag(20f, 20f, 32, 32, out RectF roi);

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(hasRoi);
        Assert.AreEqual(8f, roi.Width, 0.5f);
    }

    /// <summary>驗證 NativeWindowRoiSelector 在 INativeWindowHost 上可透過 Enter 確認並於 finally 清除回呼。</summary>
    [TestMethod]
    public void Given_NativeWindowHost_When_SelectRoiWithEnter_Then_ReturnsExpectedRectAndClearsCallback()
    {
        // Arrange
        using var host = new FakeNativeWindowHost();
        var info = new PixmapInfo(16, 16, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] pixels = new byte[16 * 16 * 4];

        // Act
        RectI roi = NativeWindowRoiSelector.SelectRoi(host, "roi", pixels, in info, showCrosshair: true);

        // Assert
        Assert.AreEqual(new RectI(2, 3, 8, 9), roi);
        Assert.IsNull(host.MouseCallback);
        Assert.IsTrue(host.ShowCount >= 2);
    }

    /// <summary>驗證 NativeWindowRoiSelector 對空視窗名稱拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_BlankWindowName_When_SelectRoi_Then_ThrowsArgumentException()
    {
        // Arrange
        using var host = new FakeNativeWindowHost();
        var info = new PixmapInfo(8, 8, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] pixels = new byte[8 * 8 * 4];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() => NativeWindowRoiSelector.SelectRoi(host, " ", pixels, in info));
    }

    private sealed class FakeNativeWindowHost : INativeWindowHost
    {
        private int _pollStep;
        public int ShowCount { get; private set; }
        public Action<NativeWindowMouseEvent>? MouseCallback { get; private set; }

        public void Show(string windowName, ReadOnlySpan<byte> pixels, in PixmapInfo info, int rowBytes = 0) => ShowCount++;
        public void Close(string windowName) { }
        public void CloseAll() { }

        public NativeWindowKeyEvent PollKey(int delayMs = 0)
        {
            _pollStep++;
            if (_pollStep == 1)
            {
                MouseCallback?.Invoke(new NativeWindowMouseEvent(NativeMouseEventKind.LeftButtonDown, 2, 3, 0, NativeMouseButtons.Left));
                MouseCallback?.Invoke(new NativeWindowMouseEvent(NativeMouseEventKind.MouseMove, 10, 12, 0, NativeMouseButtons.Left));
                MouseCallback?.Invoke(new NativeWindowMouseEvent(NativeMouseEventKind.LeftButtonUp, 10, 12, 0, NativeMouseButtons.None));
                return NativeWindowKeyEvent.None;
            }
            return new NativeWindowKeyEvent(13, 13, HasKey: true, Shift: false, Control: false, Alt: false);
        }

        public void MoveWindow(string windowName, int x, int y) { }
        public void ResizeWindow(string windowName, int width, int height) { }
        public void SetWindowTitle(string windowName, string title) { }
        public bool TryGetWindowProperty(string windowName, NativeWindowProperty property, out double value) { value = 1.0; return true; }
        public bool TrySetWindowProperty(string windowName, NativeWindowProperty property, double value) => true;
        public void SetMouseCallback(string windowName, Action<NativeWindowMouseEvent>? callback) => MouseCallback = callback;
        public void CreateTrackbar(string trackbarName, string windowName, int initialValue, int maxValue, Action<int>? onChange = null) { }
        public int GetTrackbarPos(string trackbarName, string windowName) => 0;
        public void SetTrackbarPos(string trackbarName, string windowName, int value) { }
        public void Dispose() { }
    }
}
