using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>驗證原生資源生命週期防洩漏（記憶體壓力追蹤、表面釋放重建、Mock Bridge 隔離與 D2D1 複雜 SaveLayer 保真回退）。</summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests guard live D2D1 checks with OperatingSystem.IsWindows() and inject mock bridges for cross-platform checks.")]
public sealed class ResourceLifecycleSafetyTests
{
    /// <summary>驗證 NativeMemoryPressureTracker 更新正值壓力後會正確記錄 TrackedBytes，且 Release 會歸零並具冪等性。</summary>
    [TestMethod]
    public void Given_PositivePressureUpdate_When_UpdatedAndReleasedTwice_Then_TracksAndResetsToZero()
    {
        // Arrange
        var tracker = new NativeMemoryPressureTracker();
        tracker.Update(1024 * 64);

        // Act
        tracker.Release();
        tracker.Release();

        // Assert
        Assert.AreEqual(0L, tracker.TrackedBytes);
    }

    /// <summary>驗證 NativeMemoryPressureTracker 收到負值時會安全夾限為 0，不會拋出例外。</summary>
    [TestMethod]
    public void Given_NegativeByteCount_When_UpdateCalled_Then_ClampsTrackedBytesToZero()
    {
        // Arrange
        var tracker = new NativeMemoryPressureTracker();

        // Act
        tracker.Update(-4096);

        // Assert
        Assert.AreEqual(0L, tracker.TrackedBytes);
    }

    /// <summary>驗證 NativeMemoryPressureTracker 由較大壓力調降為較小壓力時會精準更新 TrackedBytes。</summary>
    [TestMethod]
    public void Given_LargerPreviousPressure_When_UpdatedToSmallerValue_Then_UpdatesTrackedBytes()
    {
        // Arrange
        var tracker = new NativeMemoryPressureTracker();
        tracker.Update(8192);

        // Act
        tracker.Update(2048);
        long tracked = tracker.TrackedBytes;
        tracker.Release();

        // Assert
        Assert.AreEqual(2048L, tracked);
    }

    /// <summary>驗證 MorionSurfaceController 呼叫 ReleaseSurface 後 HasActiveSurface 為 false，且未永久處置。</summary>
    [TestMethod]
    public void Given_RenderedSurfaceController_When_ReleaseSurfaceCalled_Then_DeactivatesSurface()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(32);
        host.PixelHeight.Returns(32);
        host.DpiScale.Returns(1f);
        using var controller = new MorionSurfaceController(host, useHardware: false);
        controller.RenderFrame(c => c.Clear(Color.Rgb(20, 40, 60)));

        // Act
        controller.ReleaseSurface();

        // Assert
        Assert.IsFalse(controller.HasActiveSurface);
    }

    /// <summary>驗證 MorionSurfaceController 於 ReleaseSurface 後再次 RenderFrame 可無縫重建表面並遞增幀計數。</summary>
    [TestMethod]
    public void Given_ReleasedSurfaceController_When_RenderFrameCalledAgain_Then_RebuildsSurfaceAndPresents()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(32);
        host.PixelHeight.Returns(32);
        host.DpiScale.Returns(1f);
        using var controller = new MorionSurfaceController(host, useHardware: false);
        controller.RenderFrame(c => c.Clear(Color.Black));
        controller.ReleaseSurface();

        // Act
        controller.RenderFrame(c => c.Clear(Color.White));

        // Assert
        Assert.IsTrue(controller.HasActiveSurface);
        Assert.AreEqual(2L, controller.FrameCount);
        host.Received(2).Present(Arg.Any<byte[]>(), 32, 32, Arg.Any<RectI?>());
    }

    /// <summary>驗證 WinUiSwapChainPanelPresenter 重複呼叫 Dispose 具備冪等性且只解除一次 SwapChain 與 COM 句柄。</summary>
    [TestMethod]
    public void Given_AttachedWinUiPresenter_When_DisposedTwice_Then_UnbindsAndReleasesOnce()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(0x1001, out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[1] = (nint)0x1002; ci[2] = 0; return true; });
        bridge.TryCreateDeviceAndSwapChain(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[2] = (nint)0x2001; ci[3] = (nint)0x2002; ci[4] = (nint)0x3001; ci[5] = (nint)0x3002; ci[6] = 0; return true; });
        bridge.SetSwapChain(Arg.Any<nint>(), Arg.Any<nint>()).Returns(0);
        bridge.SetMatrixTransform(Arg.Any<nint>(), Arg.Any<float>(), Arg.Any<float>()).Returns(0);
        var presenter = new WinUiSwapChainPanelPresenter(0x1001, 64, 64, 1f, bridge, () => true);

        // Act
        presenter.Dispose();
        presenter.Dispose();

        // Assert
        bridge.Received(1).SetSwapChain(0x1002, 0);
        bridge.Received(1).Release(0x3001);
        bridge.Received(1).Release(0x3002);
        bridge.Received(1).Release(0x2001);
    }

    /// <summary>驗證在 Windows 且硬體可用時，D2D1 面對含 Multiply BlendMode 之 SaveLayer 會整幀回退軟體並與純軟體逐像素一致。</summary>
    [TestMethod]
    public void Given_D2D1BackendAndMultiplySaveLayer_When_Submitted_Then_FallsBackToSoftwareAndMatchesPixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows() || !D2D1HardwareGraphicsBackend.TryProbeHardwareGpu(out _))
        {
            Assert.Inconclusive("Windows D2D1 hardware GPU is not available.");
        }

        using var d2d = new D2D1HardwareGraphicsBackend(32, 32);
        using var sw = new SoftwareGraphicsBackend(32, 32);
        using var buf = new CommandBuffer();
        using (var c = new FrameCanvas(buf))
        {
            c.Clear(Color.Rgb(200, 100, 50));
            using (c.SaveLayer(paint: new LayerPaint { BlendMode = BlendMode.Multiply, Opacity = 0.8f }))
            {
                c.FillRect(new RectF(4, 4, 24, 24), Color.Rgb(128, 200, 255));
            }
        }
        sw.Submit(buf);
        byte[] expected = new byte[32 * 32 * 4];
        byte[] actual = new byte[32 * 32 * 4];
        Assert.IsTrue(sw.TryCopyRgba(expected));

        // Act
        d2d.Submit(buf);
        bool copied = d2d.TryCopyRgba(actual);

        // Assert
        Assert.IsTrue(copied);
        Assert.IsFalse(d2d.LastStats.UsedGpu);
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 D2D1HardwareGraphicsBackend 在已 Dispose 後再次 Dispose 具冪等性且不會拋出例外。</summary>
    [TestMethod]
    public void Given_D2D1Backend_When_DisposedMultipleTimes_Then_SucceedsIdempotently()
    {
        // Arrange
        if (!OperatingSystem.IsWindows() || !D2D1HardwareGraphicsBackend.TryProbeHardwareGpu(out _))
        {
            Assert.Inconclusive("Windows D2D1 hardware GPU is not available.");
        }
        var d2d = new D2D1HardwareGraphicsBackend(16, 16);

        // Act
        d2d.Dispose();
        d2d.Dispose();
        Action act = () => d2d.Resize(32, 32);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 MacOsMetalGraphicsBackend 以 Mock Bridge 建立並釋放時能正常釋放管線而不觸發異常。</summary>
    [TestMethod]
    public void Given_MockMetalBridge_When_BackendDisposed_Then_ReleasesDeviceAndQueueCleanly()
    {
        // Arrange
        IMetalNativeBridge bridge = Substitute.For<IMetalNativeBridge>();
        bridge.CreateSystemDefaultDevice().Returns((nint)0x5001);
        bridge.NewCommandQueue(0x5001).Returns((nint)0x5002);
        bridge.NewLibraryWithSource(0x5001, Arg.Any<string>(), out Arg.Any<string?>()).Returns((nint)0x5003);
        bridge.NewFunctionWithName(0x5003, Arg.Any<string>()).Returns((nint)0x5004);
        bridge.NewRenderPipelineState(0x5001, 0x5004, 0x5004, Arg.Any<nuint>(), Arg.Any<bool>(), out Arg.Any<string?>()).Returns((nint)0x5005);
        bridge.NewSamplerState(0x5001, Arg.Any<nuint>(), Arg.Any<nuint>()).Returns((nint)0x5006);
        bridge.NewTexture2D(0x5001, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<nuint>(), Arg.Any<nuint>()).Returns((nint)0x5007);
        var backend = new MacOsMetalGraphicsBackend(16, 16, bridge);

        // Act
        backend.Dispose();
        backend.Dispose();

        // Assert
        bridge.Received(1).Release(0x5002);
        bridge.Received(1).Release(0x5001);
    }
}
