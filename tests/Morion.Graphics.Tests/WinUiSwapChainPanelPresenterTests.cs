using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// <see cref="WinUiSwapChainPanelPresenter"/> 與 <see cref="WinUiDirectXSwapChainBridge"/> 單元測試。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform unit tests inject mock IWinUiSwapChainBridge and guard live DXGI smoke tests with OperatingSystem.IsWindows().")]
public sealed class WinUiSwapChainPanelPresenterTests
{
    private const nint FakePanelUnknown = 0x1001;
    private const nint FakePanelNative = 0x1002;
    private const nint FakeDevice = 0x2001;
    private const nint FakeContext = 0x2002;
    private const nint FakeSwapChain1 = 0x3001;
    private const nint FakeSwapChain2 = 0x3002;

    private static IWinUiSwapChainBridge CreateSucceedingBridge()
    {
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(FakePanelUnknown, out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                ci[1] = FakePanelNative;
                ci[2] = 0;
                return true;
            });
        bridge.TryCreateDeviceAndSwapChain(
                Arg.Any<int>(),
                Arg.Any<int>(),
                out Arg.Any<nint>(),
                out Arg.Any<nint>(),
                out Arg.Any<nint>(),
                out Arg.Any<nint>(),
                out Arg.Any<int>())
            .Returns(ci =>
            {
                ci[2] = FakeDevice;
                ci[3] = FakeContext;
                ci[4] = FakeSwapChain1;
                ci[5] = FakeSwapChain2;
                ci[6] = 0;
                return true;
            });
        bridge.SetSwapChain(Arg.Any<nint>(), Arg.Any<nint>()).Returns(0);
        bridge.SetMatrixTransform(Arg.Any<nint>(), Arg.Any<float>(), Arg.Any<float>()).Returns(0);
        bridge.ResizeBuffers(Arg.Any<nint>(), Arg.Any<int>(), Arg.Any<int>()).Returns(0);
        bridge.UploadAndPresent(
                Arg.Any<nint>(),
                Arg.Any<nint>(),
                Arg.Any<byte[]>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<uint>(),
                Arg.Any<WinUiDirtyRect?>())
            .Returns(0);
        return bridge;
    }

    /// <summary>驗證傳入零指標 SwapChainPanel 句柄時建構子應拋出 ArgumentException（反向）。</summary>
    [TestMethod]
    public void Given_ZeroPanelHandle_When_ConstructingPresenter_Then_ThrowsArgumentException()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();

        // Act
        Action act = () => _ = new WinUiSwapChainPanelPresenter(0, 100, 100, 1f, bridge, () => true);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證傳入非正整數寬度時建構子應拋出 ArgumentOutOfRangeException（邊界反向）。</summary>
    [TestMethod]
    public void Given_NonPositiveWidth_When_ConstructingPresenter_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();

        // Act
        Action act = () => _ = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 0, 100, 1f, bridge, () => true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證傳入非正整數高度時建構子應拋出 ArgumentOutOfRangeException（邊界反向）。</summary>
    [TestMethod]
    public void Given_NonPositiveHeight_When_ConstructingPresenter_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();

        // Act
        Action act = () => _ = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, -1, 1f, bridge, () => true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證非 Windows 執行環境應略過原生初始化且 Present 安全無副作用。</summary>
    [TestMethod]
    public void Given_NonWindowsHost_When_ConstructingAndPresenting_Then_SkipsNativeCalls()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 16, 16, 1.5f, bridge, () => false);
        byte[] rgba = new byte[16 * 16 * 4];

        // Act
        presenter.Present(rgba, 16, 16);

        // Assert
        Assert.IsFalse(presenter.IsSwapChainAttached);
        bridge.DidNotReceive().TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>());
        bridge.DidNotReceive().TryCreateDeviceAndSwapChain(
            Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>());
        bridge.DidNotReceive().UploadAndPresent(
            Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<uint>(), Arg.Any<WinUiDirtyRect?>());
    }

    /// <summary>驗證 Windows 環境初始化成功時應查詢介面、建立交換鏈、套用反向 DPI 矩陣並綁定 SwapChainPanel（正面）。</summary>
    [TestMethod]
    public void Given_WindowsHostAndValidPanel_When_ConstructingPresenter_Then_AttachesSwapChainAndSetsInverseScale()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();

        // Act
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 640, 360, 2f, bridge, () => true);

        // Assert
        Assert.IsTrue(presenter.IsSwapChainAttached);
        Assert.AreEqual(FakeSwapChain1, presenter.SwapChainHandle);
        Assert.IsNull(presenter.LastError);
        bridge.Received(1).TryQueryPanelNative(FakePanelUnknown, out Arg.Any<nint>(), out Arg.Any<int>());
        bridge.Received(1).SetMatrixTransform(FakeSwapChain2, 0.5f, 0.5f);
        bridge.Received(1).SetSwapChain(FakePanelNative, FakeSwapChain1);
    }

    /// <summary>驗證以已取得的 ISwapChainPanelNative 指標建立時應呼叫 AddRef 而非 QueryInterface。</summary>
    [TestMethod]
    public void Given_AlreadyPanelNativeHandle_When_ConstructingPresenter_Then_CallsAddRefInsteadOfQueryInterface()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();

        // Act
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelNative, 320, 240, 1f, bridge, () => true, alreadyPanelNative: true);

        // Assert
        Assert.IsTrue(presenter.IsSwapChainAttached);
        bridge.Received(1).AddRef(FakePanelNative);
        bridge.DidNotReceive().TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>());
        bridge.Received(1).SetSwapChain(FakePanelNative, FakeSwapChain1);
    }

    /// <summary>驗證 QueryInterface 失敗時不應建立交換鏈並記錄錯誤訊息（反向）。</summary>
    [TestMethod]
    public void Given_QueryPanelNativeFails_When_ConstructingPresenter_Then_LeavesDetachedAndRecordsLastError()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(FakePanelUnknown, out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                ci[1] = (nint)0;
                ci[2] = unchecked((int)0x80004002);
                return false;
            });

        // Act
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, 100, 1f, bridge, () => true);

        // Assert
        Assert.IsFalse(presenter.IsSwapChainAttached);
        StringAssert.Contains(presenter.LastError ?? string.Empty, "QueryInterface");
        bridge.DidNotReceive().TryCreateDeviceAndSwapChain(
            Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>());
    }

    /// <summary>驗證建立 D3D11/DXGI 交換鏈失敗時應釋放已取得的面板指標並記錄錯誤（反向）。</summary>
    [TestMethod]
    public void Given_CreateSwapChainFails_When_ConstructingPresenter_Then_ReleasesPanelNativeAndRecordsError()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        bridge.TryCreateDeviceAndSwapChain(
                Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                ci[2] = (nint)0; ci[3] = (nint)0; ci[4] = (nint)0; ci[5] = (nint)0;
                ci[6] = unchecked((int)0x887A0001);
                return false;
            });

        // Act
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, 100, 1f, bridge, () => true);

        // Assert
        Assert.IsFalse(presenter.IsSwapChainAttached);
        StringAssert.Contains(presenter.LastError ?? string.Empty, "CreateSwapChainForComposition");
        bridge.Received(1).Release(FakePanelNative);
    }

    /// <summary>驗證 SetSwapChain 失敗時應釋放全部 COM 資源並記錄錯誤（反向）。</summary>
    [TestMethod]
    public void Given_SetSwapChainFails_When_ConstructingPresenter_Then_ReleasesAllHandlesAndRecordsError()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        bridge.SetSwapChain(FakePanelNative, FakeSwapChain1).Returns(unchecked((int)0x8001010E));

        // Act
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, 100, 1f, bridge, () => true);

        // Assert
        Assert.IsFalse(presenter.IsSwapChainAttached);
        StringAssert.Contains(presenter.LastError ?? string.Empty, "SetSwapChain");
        bridge.Received(1).Release(FakeSwapChain2);
        bridge.Received(1).Release(FakeSwapChain1);
        bridge.Received(1).Release(FakePanelNative);
        bridge.Received(1).Release(FakeContext);
        bridge.Received(1).Release(FakeDevice);
    }

    /// <summary>驗證首幀即使傳入髒矩形也應強制全幀呈現並正確執行 Straight RGBA 轉 Premultiplied BGRA。</summary>
    [TestMethod]
    public void Given_FirstFrameWithDirtyRect_When_Presenting_Then_ForcesFullFrameAndPremultipliesBgra()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        byte[] captured = [];
        WinUiDirtyRect? capturedDirty = new(99, 99, 99, 99);
        bridge.UploadAndPresent(
                FakeContext, FakeSwapChain1, Arg.Any<byte[]>(), 2, 1, 1u, Arg.Any<WinUiDirtyRect?>())
            .Returns(ci =>
            {
                captured = ((byte[])ci[2]).ToArray();
                capturedDirty = (WinUiDirtyRect?)ci[6];
                return 0;
            });
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 2, 1, 1f, bridge, () => true);
        byte[] rgba = [200, 100, 50, 128, 10, 20, 30, 255];

        // Act
        presenter.Present(rgba, 2, 1, new RectI(0, 0, 1, 1));

        // Assert
        Assert.IsNull(capturedDirty);
        Assert.AreEqual(8, captured.Length);
        Assert.AreEqual((byte)((50 * 128 + 127) / 255), captured[0]);
        Assert.AreEqual((byte)((100 * 128 + 127) / 255), captured[1]);
        Assert.AreEqual((byte)((200 * 128 + 127) / 255), captured[2]);
        Assert.AreEqual((byte)128, captured[3]);
        Assert.AreEqual((byte)30, captured[4]);
        Assert.AreEqual((byte)20, captured[5]);
        Assert.AreEqual((byte)10, captured[6]);
        Assert.AreEqual((byte)255, captured[7]);
    }

    /// <summary>驗證第二幀傳入超出邊界之髒矩形時應正確夾限後傳給 DXGI Present1。</summary>
    [TestMethod]
    public void Given_SecondFrameWithOutOfBoundsDirtyRect_When_Presenting_Then_ClampsDirtyRectToBounds()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        WinUiDirtyRect? lastDirty = null;
        bridge.UploadAndPresent(
                FakeContext, FakeSwapChain1, Arg.Any<byte[]>(), 10, 10, 1u, Arg.Any<WinUiDirtyRect?>())
            .Returns(ci =>
            {
                lastDirty = (WinUiDirtyRect?)ci[6];
                return 0;
            });
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 10, 10, 1f, bridge, () => true);
        byte[] rgba = new byte[10 * 10 * 4];
        presenter.Present(rgba, 10, 10);

        // Act
        presenter.Present(rgba, 10, 10, new RectI(-4, 2, 20, 5));

        // Assert
        Assert.IsTrue(lastDirty.HasValue);
        Assert.AreEqual(0, lastDirty.Value.Left);
        Assert.AreEqual(2, lastDirty.Value.Top);
        Assert.AreEqual(10, lastDirty.Value.Right);
        Assert.AreEqual(7, lastDirty.Value.Bottom);
    }

    /// <summary>驗證畫面尺寸變更時應呼叫 ResizeBuffers、重套反向縮放矩陣並強制全幀呈現。</summary>
    [TestMethod]
    public void Given_ResizedFrame_When_Presenting_Then_ResizesSwapChainAndResetsFullFrame()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        WinUiDirtyRect? lastDirty = new(1, 1, 2, 2);
        bridge.UploadAndPresent(
                FakeContext, FakeSwapChain1, Arg.Any<byte[]>(), 20, 12, 1u, Arg.Any<WinUiDirtyRect?>())
            .Returns(ci =>
            {
                lastDirty = (WinUiDirtyRect?)ci[6];
                return 0;
            });
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 10, 10, 2f, bridge, () => true);
        presenter.Present(new byte[10 * 10 * 4], 10, 10);
        bridge.ClearReceivedCalls();

        // Act
        presenter.Present(new byte[20 * 12 * 4], 20, 12, new RectI(0, 0, 5, 5));

        // Assert
        bridge.Received(1).ResizeBuffers(FakeSwapChain1, 20, 12);
        bridge.Received(1).SetMatrixTransform(FakeSwapChain2, 0.5f, 0.5f);
        Assert.IsNull(lastDirty);
    }

    /// <summary>驗證更新合成縮放比時應同步更新屬性與反向 DXGI 矩陣。</summary>
    [TestMethod]
    public void Given_NewCompositionScale_When_UpdateCompositionScale_Then_AppliesInverseMatrixTransform()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, 100, 1f, bridge, () => true);
        bridge.ClearReceivedCalls();

        // Act
        presenter.UpdateCompositionScale(1.25f, 2f);

        // Assert
        Assert.AreEqual(1.25f, presenter.CompositionScaleX);
        Assert.AreEqual(2f, presenter.CompositionScaleY);
        Assert.AreEqual(1.25f, presenter.DpiScale);
        bridge.Received(1).SetMatrixTransform(FakeSwapChain2, 0.8f, 0.5f);
    }

    /// <summary>驗證重新掛載視覺樹時 TryRebindSwapChain 應再次呼叫 SetSwapChain 並回傳 true。</summary>
    [TestMethod]
    public void Given_AttachedPresenter_When_TryRebindSwapChain_Then_RebindsAndReturnsTrue()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        using var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 100, 100, 1f, bridge, () => true);
        bridge.ClearReceivedCalls();

        // Act
        bool ok = presenter.TryRebindSwapChain();

        // Assert
        Assert.IsTrue(ok);
        bridge.Received(1).SetSwapChain(FakePanelNative, FakeSwapChain1);
    }

    /// <summary>驗證重複呼叫 Dispose 僅應解除綁定並釋放 COM 資源一次，後續 Present 安全無作用。</summary>
    [TestMethod]
    public void Given_DisposedPresenter_When_DisposeAgainAndPresent_Then_ReleasesOnceAndIgnoresPresent()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = CreateSucceedingBridge();
        var presenter = new WinUiSwapChainPanelPresenter(FakePanelUnknown, 10, 10, 1f, bridge, () => true);
        byte[] rgba = new byte[10 * 10 * 4];

        // Act
        presenter.Dispose();
        presenter.Dispose();
        presenter.Present(rgba, 10, 10);

        // Assert
        Assert.IsFalse(presenter.IsSwapChainAttached);
        bridge.Received(1).SetSwapChain(FakePanelNative, 0);
        bridge.Received(1).Release(FakeSwapChain2);
        bridge.Received(1).Release(FakeSwapChain1);
        bridge.Received(1).Release(FakePanelNative);
        bridge.Received(1).Release(FakeContext);
        bridge.Received(1).Release(FakeDevice);
        bridge.DidNotReceive().UploadAndPresent(
            Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<uint>(), Arg.Any<WinUiDirtyRect?>());
    }

    /// <summary>驗證 Windows 實機上可建立真實 D3D11/DXGI Composition 交換鏈並執行縮放矩陣、上傳呈現與 ResizeBuffers。</summary>
    [TestMethod]
    public void Given_WindowsHost_When_CreatingRealDirectXSwapChainForComposition_Then_CreatesResizesAndPresentsWithoutError()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows D3D11/DXGI runtime required.");
        }
        WinUiDirectXSwapChainBridge bridge = WinUiDirectXSwapChainBridge.Instance;
        nint device = 0, context = 0, sc1 = 0, sc2 = 0;

        // Act
        bool created = false;
        int createHr = 0, matrixHr = -1, fullHr = -1, dirtyHr = -1, resizeHr = -1;
        try
        {
            created = bridge.TryCreateDeviceAndSwapChain(32, 32, out device, out context, out sc1, out sc2, out createHr);
            if (created)
            {
                matrixHr = bridge.SetMatrixTransform(sc2, 0.5f, 0.5f);
                byte[] frame = new byte[32 * 32 * 4];
                fullHr = bridge.UploadAndPresent(context, sc1, frame, 32, 32, 0u, null);
                dirtyHr = bridge.UploadAndPresent(context, sc1, frame, 32, 32, 0u, new WinUiDirtyRect(0, 0, 16, 16));
                resizeHr = bridge.ResizeBuffers(sc1, 64, 48);
            }
        }
        finally
        {
            bridge.Release(sc2);
            bridge.Release(sc1);
            bridge.Release(context);
            bridge.Release(device);
        }

        // Assert
        Assert.IsTrue(created, $"TryCreateDeviceAndSwapChain failed: 0x{createHr:X8}");
        Assert.IsTrue(matrixHr >= 0, $"SetMatrixTransform failed: 0x{matrixHr:X8}");
        Assert.IsTrue(fullHr >= 0, $"Full Present1 failed: 0x{fullHr:X8}");
        Assert.IsTrue(dirtyHr >= 0, $"Dirty Present1 failed: 0x{dirtyHr:X8}");
        Assert.IsTrue(resizeHr >= 0, $"ResizeBuffers failed: 0x{resizeHr:X8}");
    }
}
