using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證多視窗、多控制項並行隔離（GPU/CPU 混用、不同 Per-Monitor DPI、視窗銷毀不干擾其他視窗）、直呈幀保留以及局部像素放大鏡（MorionPixelLoupe）。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Injected mock WinUI swapchain bridge runs cross-platform.")]
public sealed class MultiWindowMultiControlLoupeTests
{
    private static string FixturePath(params string[] rel) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "RealCodecs", .. rel]);

    private static MorionWinUiView CreateMockWinUiView(int handleId, int width, int height, float dpiScale, bool useHardware)
    {
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[1] = (nint)(0x1000 + handleId); ci[2] = 0; return true; });
        bridge.TryCreateDeviceAndSwapChain(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[2] = (nint)(0x2000 + handleId); ci[3] = (nint)(0x3000 + handleId); ci[4] = (nint)(0x4000 + handleId); ci[5] = (nint)(0x5000 + handleId); ci[6] = 0; return true; });
        bridge.SetSwapChain(Arg.Any<nint>(), Arg.Any<nint>()).Returns(0);
        bridge.SetMatrixTransform(Arg.Any<nint>(), Arg.Any<float>(), Arg.Any<float>()).Returns(0);
        bridge.ResizeBuffers(Arg.Any<nint>(), Arg.Any<int>(), Arg.Any<int>()).Returns(0);
        bridge.UploadAndPresent(Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<uint>(), Arg.Any<WinUiDirtyRect?>()).Returns(0);

        var presenter = new WinUiSwapChainPanelPresenter(0x800 + handleId, width, height, dpiScale, bridge, () => true);
        presenter.UpdateCompositionScale(dpiScale, dpiScale);
        return new MorionWinUiView(presenter, useHardware);
    }

    /// <summary>驗證 3 個視窗共 6 個控制項（GPU 與 CPU 混用、1.0x/1.5x/2.0x 不同 DPI）並行渲染、跨視窗局部放大同步，且關閉中途視窗不影響其餘視窗。</summary>
    [TestMethod]
    public void Given_MultipleWindowsAndControlsWithMixedBackendsAndDpi_When_RenderingAndSyncingLoupes_Then_IsolatesStateAndMagnifiesExactTarget()
    {
        // Arrange
        HardwareAccelerationBootstrap.Register();

        // 視窗 #1 (DPI 1.0x): 主畫布 (GPU) + 同視窗側欄放大鏡 (CPU, 8x) + 導覽小地圖 (CPU)
        using MorionWinUiView win1Main = CreateMockWinUiView(1, 160, 120, 1.0f, useHardware: true);
        using MorionWinUiView win1Loupe = CreateMockWinUiView(2, 96, 96, 1.0f, useHardware: false);
        using MorionWinUiView win1Mini = CreateMockWinUiView(3, 80, 60, 1.0f, useHardware: false);

        // 視窗 #2 (DPI 1.5x): 第二主畫布 (GPU) + 同視窗放大鏡 (CPU, 16x)
        MorionWinUiView win2Main = CreateMockWinUiView(4, 180, 120, 1.5f, useHardware: true);
        MorionWinUiView win2Loupe = CreateMockWinUiView(5, 120, 120, 1.5f, useHardware: false);

        // 視窗 #3 (DPI 2.0x): 獨立跨視窗高倍浮動放大鏡 (CPU, 24x)
        using MorionWinUiView win3FloatingLoupe = CreateMockWinUiView(6, 144, 144, 2.0f, useHardware: false);

        win1Main.PaintSurface += c =>
        {
            c.Clear(Color.Rgb(16, 24, 40));
            c.FillRect(new RectF(40f, 30f, 20f, 20f), Color.Rgb(240, 64, 32));
        };
        win1Mini.PaintSurface += c => c.Clear(Color.Rgb(30, 50, 80));
        win2Main.PaintSurface += c =>
        {
            c.Clear(Color.Rgb(20, 60, 30));
            c.FillRect(new RectF(10f, 10f, 30f, 30f), Color.Rgb(40, 220, 120));
        };

        // Act
        win1Main.RenderFrame();
        win1Mini.RenderFrame();
        win2Main.RenderFrame();

        var opt8 = new MorionPixelLoupeOptions(ZoomFactor: 8, ShowPixelGrid: true, ShowCrosshair: true);
        var opt16 = new MorionPixelLoupeOptions(ZoomFactor: 16, ShowPixelGrid: true, ShowCrosshair: true);
        var opt24 = new MorionPixelLoupeOptions(ZoomFactor: 24, ShowPixelGrid: true, ShowCrosshair: true);

        bool ok1 = win1Loupe.TryPresentLoupeFrom(win1Main.Controller, new PointF(50f, 40f), in opt8, out MorionLoupeSample s1);
        bool ok2 = win2Loupe.TryPresentLoupeFrom(win2Main.Controller, new PointF(20f, 20f), in opt16, out MorionLoupeSample s2);
        bool ok3 = win3FloatingLoupe.TryPresentLoupeFrom(win1Main.Controller, new PointF(50f, 40f), in opt24, out MorionLoupeSample s3);

        // 模擬中途關閉並釋放視窗 #2，驗證視窗 #1 與視窗 #3 持續正常運作
        win2Loupe.Dispose();
        win2Main.Dispose();

        win1Main.InvalidateSurface();
        bool okAfterClose = win3FloatingLoupe.TryPresentLoupeFrom(win1Main.Controller, new PointF(10f, 10f), in opt24, out MorionLoupeSample sBackground);

        // Assert
        Assert.IsTrue(ok1 && ok2 && ok3 && okAfterClose);
        Assert.AreEqual(240, s1.CenterColor.R);
        Assert.AreEqual(64, s1.CenterColor.G);
        Assert.AreEqual(32, s1.CenterColor.B);
        Assert.AreEqual(s1.CenterColor, s3.CenterColor);
        Assert.AreEqual(24, s3.ZoomFactor);

        Assert.AreEqual(40, s2.CenterColor.R);
        Assert.AreEqual(220, s2.CenterColor.G);
        Assert.AreEqual(120, s2.CenterColor.B);

        Assert.AreEqual(16, sBackground.CenterColor.R);
        Assert.AreEqual(24, sBackground.CenterColor.G);
        Assert.AreEqual(40, sBackground.CenterColor.B);
        Assert.AreEqual(2, win1Main.FrameCount);
        Assert.AreEqual(1, win1Mini.FrameCount);
    }

    /// <summary>驗證控制項在掛有 PaintSurface 事件下呼叫 TryDisplayImage 直呈 10-bit AVIF 時，重繪不會覆蓋直呈影像，且局部放大與快照皆能正確讀取直呈影像。</summary>
    [TestMethod]
    public void Given_ViewWithPaintSurface_When_DisplayingDirect10BitAvif_Then_PreservesImageAcrossRepaintsUntilInvalidated()
    {
        // Arrange
        Av1CodecBootstrap.Register();
        using MorionWinUiView mainView = CreateMockWinUiView(10, 320, 240, 1.0f, useHardware: false);
        using MorionWinUiView loupeView = CreateMockWinUiView(11, 128, 128, 1.0f, useHardware: false);

        int paintCount = 0;
        mainView.PaintSurface += c =>
        {
            paintCount++;
            c.Clear(Color.Rgb(255, 0, 255));
        };
        mainView.RenderFrame();
        Assert.AreEqual(1, paintCount);

        byte[] avif10 = File.ReadAllBytes(FixturePath("Av1", "aom_10bit_420.avif"));

        // Act
        bool displayed = mainView.TryDisplayImage(avif10, out PixmapInfo avifInfo, out string? err);
        mainView.RenderFrame(); // 模擬視窗重繪事件，直呈模式下不應觸發 PaintSurface 覆蓋

        var opts = new MorionPixelLoupeOptions(ZoomFactor: 12);
        bool loupeOk = loupeView.TryPresentLoupeFrom(mainView.Controller, new PointF(160f, 120f), in opts, out MorionLoupeSample sample);
        bool snapOk = mainView.TryCaptureSnapshot(out RgbaImage? directSnap);

        // 呼叫 InvalidateSurface 後應自動解除直呈保留並恢復 PaintSurface
        mainView.InvalidateSurface();

        // Assert
        Assert.IsTrue(displayed, err);
        Assert.IsTrue(loupeOk);
        Assert.IsTrue(snapOk && directSnap is not null);
        Assert.AreEqual(avifInfo.Width, directSnap.Width);
        Assert.AreEqual(avifInfo.Height, directSnap.Height);
        Assert.AreEqual(avifInfo.Width / 2, sample.SourcePixel.X);
        Assert.AreEqual(avifInfo.Height / 2, sample.SourcePixel.Y);
        Assert.AreEqual(2, paintCount);
        Assert.IsFalse(mainView.Controller.IsDirectPixmapActive);
    }

    /// <summary>驗證 MorionPixelLoupe 直接放大 16-bit Rgba16161616 高色深緩衝與邊界夾取，並驗證畫布內浮動放大鏡疊層繪製。</summary>
    [TestMethod]
    public void Given_HighBitDepthRgba16161616Pixmap_When_MagnifyingWithLoupeAndCanvasOverlay_Then_PreservesExact16BitReadout()
    {
        // Arrange
        const int w = 12, h = 10;
        byte[] raw16 = new byte[w * h * 8];
        int targetOffset = ((0 * w) + 0) * 8; // 測試左上角 (0, 0) 邊界夾取與 16-bit 精確讀值
        BinaryPrimitives.WriteUInt16LittleEndian(raw16.AsSpan(targetOffset, 2), 0xABCD);
        BinaryPrimitives.WriteUInt16LittleEndian(raw16.AsSpan(targetOffset + 2, 2), 0x4321);
        BinaryPrimitives.WriteUInt16LittleEndian(raw16.AsSpan(targetOffset + 4, 2), 0x1234);
        BinaryPrimitives.WriteUInt16LittleEndian(raw16.AsSpan(targetOffset + 6, 2), 0xFFFF);
        var info16 = new PixmapInfo(w, h, PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.Srgb);

        using MorionWinUiView loupeTarget = CreateMockWinUiView(20, 96, 96, 1.0f, useHardware: false);
        using MorionWinUiView overlayHost = CreateMockWinUiView(21, 240, 180, 1.0f, useHardware: false);

        MorionLoupeSample overlaySample = default;
        bool overlayDrawn = false;
        overlayHost.PaintSurface += c =>
        {
            c.Clear(Color.Rgb(25, 45, 75));
            c.FillCircle(new PointF(120f, 90f), 24f, Color.Rgb(250, 200, 50));
            if (overlayHost.Controller.PresentedWidth > 0)
            {
                var ovOpts = new MorionPixelLoupeOptions(ZoomFactor: 8, ShowPixelGrid: true, ShowCrosshair: true);
                overlayDrawn = MorionPixelLoupe.DrawCanvasOverlay(c, overlayHost.Controller, new PointF(120f, 90f), 240f, 180f, in ovOpts, out overlaySample, lensSizeDip: 96f);
            }
        };

        // Act
        var opts = new MorionPixelLoupeOptions(ZoomFactor: 16, ShowPixelGrid: true, ShowCrosshair: true);
        bool ok16 = MorionPixelLoupe.TryPresentFromPixmap(raw16, in info16, new PointI(0, 0), loupeTarget.Controller, in opts, out MorionLoupeSample sample16, targetPixelWidth: 96, targetPixelHeight: 96);

        overlayHost.RenderFrame(); // 第 1 幀建立基準緩衝
        overlayHost.RenderFrame(); // 第 2 幀繪製畫布內浮動放大鏡疊層

        // Assert
        Assert.IsTrue(ok16);
        Assert.AreEqual((ushort)0xABCD, sample16.R16);
        Assert.AreEqual((ushort)0x4321, sample16.G16);
        Assert.AreEqual((ushort)0x1234, sample16.B16);
        Assert.AreEqual((ushort)0xFFFF, sample16.A16);
        Assert.IsTrue(loupeTarget.TryCaptureSnapshot(out RgbaImage? loupeSnap) && loupeSnap is not null && loupeSnap.Width == 96);

        Assert.IsTrue(overlayDrawn);
        Assert.AreEqual(250, overlaySample.CenterColor.R);
        Assert.AreEqual(200, overlaySample.CenterColor.G);
        Assert.AreEqual(50, overlaySample.CenterColor.B);
    }
}
