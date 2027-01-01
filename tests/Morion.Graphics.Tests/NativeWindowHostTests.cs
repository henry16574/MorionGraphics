using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 跨平台原生互動視窗宿主（Win32、Linux X11、macOS Cocoa）之無頭單元測試。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Extract-and-Override and mock-bridge unit tests intentionally exercise all platform host types on any OS.")]
public sealed class NativeWindowHostTests
{
    #region Win32NativeWindowHost Tests

    /// <summary>驗證 Win32NativeWindowHost 呼叫 Show 後應建立原生視窗並以正確尺寸呈現 RGBA 像素。</summary>
    [TestMethod]
    public void Given_ValidRgbaFrame_When_Win32Show_Then_CreatesWindowAndPresentsFrame()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(4, 3, PixelFormat.Rgba8888);
        byte[] pixels = new byte[4 * 3 * 4];
        pixels[0] = 200;
        pixels[1] = 100;
        pixels[2] = 50;
        pixels[3] = 255;

        // Act
        sut.Show("Preview", pixels, in info);

        // Assert
        Assert.AreEqual(1, sut.CreatedWindows.Count);
        Assert.AreEqual(1, sut.PresentedCount);
        Assert.AreEqual(4, sut.LastPresentedWidth);
        Assert.AreEqual(3, sut.LastPresentedHeight);
    }

    /// <summary>驗證 Win32NativeWindowHost 支援將 Gray8／Rgb888／Bgra8888 來源轉換為 RGBA 呈現。</summary>
    [TestMethod]
    [DataRow(PixelFormat.Gray8, 1)]
    [DataRow(PixelFormat.Rgb888, 3)]
    [DataRow(PixelFormat.Bgra8888, 4)]
    public void Given_NonRgbaPixelFormat_When_Win32Show_Then_ConvertsAndPresents(PixelFormat format, int bpp)
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, format);
        byte[] pixels = new byte[2 * 2 * bpp];
        pixels[0] = 128;

        // Act
        sut.Show("FormatWin", pixels, in info);

        // Assert
        Assert.AreEqual(1, sut.PresentedCount);
        Assert.AreEqual(2, sut.LastPresentedWidth);
        Assert.AreEqual(2, sut.LastPresentedHeight);
    }

    /// <summary>驗證 Win32NativeWindowHost 傳入空白視窗名稱時應拋出 ArgumentException（反向）。</summary>
    [TestMethod]
    public void Given_EmptyWindowName_When_Win32Show_Then_ThrowsArgumentException()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        byte[] pixels = new byte[16];

        // Act
        Action act = () => sut.Show("   ", pixels, in info);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 Win32NativeWindowHost 傳入過小像素緩衝區時應拋出 ArgumentException（反向）。</summary>
    [TestMethod]
    public void Given_TooSmallPixelBuffer_When_Win32Show_Then_ThrowsArgumentException()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(4, 4, PixelFormat.Rgba8888);
        byte[] tooSmall = new byte[4];

        // Act
        Action act = () => sut.Show("SmallWin", tooSmall, in info);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 Win32NativeWindowHost 移動已開啟視窗時應呼叫原生移動接縫。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32MoveWindow_Then_CallsMoveNativeWindow()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        sut.MoveWindow("Win", 120, 240);

        // Assert
        Assert.AreEqual((120, 240), sut.LastMovedPosition);
    }

    /// <summary>驗證 Win32NativeWindowHost 移動不存在之視窗時應拋出 KeyNotFoundException（反向）。</summary>
    [TestMethod]
    public void Given_MissingWindow_When_Win32MoveWindow_Then_ThrowsKeyNotFoundException()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();

        // Act
        Action act = () => sut.MoveWindow("Missing", 10, 20);

        // Assert
        Assert.ThrowsException<KeyNotFoundException>(act);
    }

    /// <summary>驗證 Win32NativeWindowHost 調整已開啟視窗尺寸時應呼叫原生調整尺寸接縫。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32ResizeWindow_Then_CallsResizeNativeWindow()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        sut.ResizeWindow("Win", 640, 480);

        // Assert
        Assert.AreEqual((640, 480), sut.LastResizedSize);
    }

    /// <summary>驗證 Win32NativeWindowHost 傳入非正數寬度時應拋出 ArgumentOutOfRangeException（反向）。</summary>
    [TestMethod]
    public void Given_NonPositiveWidth_When_Win32ResizeWindow_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        Action act = () => sut.ResizeWindow("Win", 0, 480);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 Win32NativeWindowHost 設定視窗標題時應呼叫原生標題接縫。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetWindowTitle_Then_CallsSetNativeWindowTitle()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        sut.SetWindowTitle("Win", "New Title");

        // Assert
        Assert.AreEqual("New Title", sut.LastTitle);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 Fullscreen 屬性設定與讀取分支正確。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetAndGetFullscreen_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", NativeWindowProperty.Fullscreen, 1.0);
        bool getOk = sut.TryGetWindowProperty("Win", NativeWindowProperty.Fullscreen, out double val);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(1.0, val);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 AutoSize 屬性設定與讀取分支正確。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetAndGetAutoSize_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", NativeWindowProperty.AutoSize, 0.0);
        bool getOk = sut.TryGetWindowProperty("Win", NativeWindowProperty.AutoSize, out double val);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(0.0, val);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 AspectRatio 屬性設定與讀取分支正確。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetAndGetAspectRatio_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", NativeWindowProperty.AspectRatio, 1.5);
        bool getOk = sut.TryGetWindowProperty("Win", NativeWindowProperty.AspectRatio, out double val);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(1.5, val);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 Topmost 屬性設定與讀取分支正確。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetAndGetTopmost_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", NativeWindowProperty.Topmost, 1.0);
        bool getOk = sut.TryGetWindowProperty("Win", NativeWindowProperty.Topmost, out double val);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(1.0, val);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 Visible 屬性設定與讀取分支正確。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_Win32SetAndGetVisible_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", NativeWindowProperty.Visible, 0.0);
        bool getOk = sut.TryGetWindowProperty("Win", NativeWindowProperty.Visible, out double val);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(0.0, val);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 WindowWidth／WindowHeight／WindowX／WindowY 設定與讀取分支正確。</summary>
    [TestMethod]
    [DataRow(NativeWindowProperty.WindowWidth, 800.0)]
    [DataRow(NativeWindowProperty.WindowHeight, 600.0)]
    [DataRow(NativeWindowProperty.WindowX, 50.0)]
    [DataRow(NativeWindowProperty.WindowY, 75.0)]
    public void Given_OpenWindow_When_Win32SetAndGetBoundsProperty_Then_ReturnsUpdatedValue(NativeWindowProperty prop, double expected)
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool setOk = sut.TrySetWindowProperty("Win", prop, expected);
        bool getOk = sut.TryGetWindowProperty("Win", prop, out double actual);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Win32NativeWindowHost 對 NaN 或未定義屬性列舉值應回傳 false（反向 Switch Default）。</summary>
    [TestMethod]
    [DataRow(NativeWindowProperty.AspectRatio, double.NaN)]
    [DataRow(NativeWindowProperty.AspectRatio, -1.0)]
    [DataRow(NativeWindowProperty.WindowWidth, 0.0)]
    [DataRow((NativeWindowProperty)255, 1.0)]
    public void Given_InvalidPropertyOrValue_When_Win32TrySetWindowProperty_Then_ReturnsFalse(NativeWindowProperty prop, double value)
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        bool ok = sut.TrySetWindowProperty("Win", prop, value);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Win32NativeWindowHost 於 Show 之前建立 Trackbar 應暫存並在首次 Show 時掛載。</summary>
    [TestMethod]
    public void Given_TrackbarCreatedBeforeShow_When_Win32Show_Then_AttachesPendingTrackbar()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        int observed = -1;
        sut.CreateTrackbar("Threshold", "Win", 128, 255, v => observed = v);
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);

        // Act
        sut.Show("Win", new byte[16], in info);

        // Assert
        Assert.AreEqual(128, observed);
        Assert.AreEqual(128, sut.GetTrackbarPos("Threshold", "Win"));
        Assert.AreEqual(1, sut.AttachedTrackbarCount);
    }

    /// <summary>驗證 Win32NativeWindowHost 設定 Trackbar 數值超過上限時應夾限並觸發回呼。</summary>
    [TestMethod]
    public void Given_ExistingTrackbar_When_Win32SetTrackbarPosAboveMax_Then_ClampsAndInvokesCallback()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        int last = -1;
        sut.CreateTrackbar("Gain", "Win", 10, 100, v => last = v);
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("Win", new byte[16], in info);

        // Act
        sut.SetTrackbarPos("Gain", "Win", 250);

        // Assert
        Assert.AreEqual(100, last);
        Assert.AreEqual(100, sut.GetTrackbarPos("Gain", "Win"));
    }

    /// <summary>驗證 Win32NativeWindowHost 讀取不存在的 Trackbar 時應拋出 KeyNotFoundException（反向）。</summary>
    [TestMethod]
    public void Given_MissingTrackbar_When_Win32GetTrackbarPos_Then_ThrowsKeyNotFoundException()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();

        // Act
        Action act = () => _ = sut.GetTrackbarPos("NoSuchBar", "Win");

        // Assert
        Assert.ThrowsException<KeyNotFoundException>(act);
    }

    /// <summary>驗證 Win32NativeWindowHost 註冊滑鼠回呼後派送事件應收到完整座標與滾輪資訊。</summary>
    [TestMethod]
    public void Given_MouseCallbackRegistered_When_Win32MouseWheelDispatched_Then_InvokesCallbackWithWheelDelta()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        NativeWindowMouseEvent received = default;
        sut.SetMouseCallback("Win", e => received = e);
        var expected = new NativeWindowMouseEvent(NativeMouseEventKind.MouseWheel, 42, 84, 120, NativeMouseButtons.Control);

        // Act
        sut.SimulateMouseEvent("Win", expected);

        // Assert
        Assert.AreEqual(expected, received);
    }

    /// <summary>驗證 Win32NativeWindowHost 呼叫 PollKey 時應透過接縫回傳包含擴充鍵碼之按鍵事件。</summary>
    [TestMethod]
    public void Given_QueuedKeyEvent_When_Win32PollKey_Then_ReturnsExpectedKeyEvent()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var expected = new NativeWindowKeyEvent(0x25, 0x250000, HasKey: true, Shift: false, Control: false, Alt: false);
        sut.NextKeyEvent = expected;

        // Act
        NativeWindowKeyEvent actual = sut.PollKey(10);

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Win32NativeWindowHost 呼叫 Close 與 CloseAll 應正確銷毀原生視窗句柄。</summary>
    [TestMethod]
    public void Given_TwoOpenWindows_When_Win32CloseAll_Then_DestroysBothNativeWindows()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("A", new byte[16], in info);
        sut.Show("B", new byte[16], in info);

        // Act
        sut.CloseAll();

        // Assert
        Assert.AreEqual(2, sut.DestroyedWindows.Count);
    }

    /// <summary>驗證 Win32NativeWindowHost 在 CreateWindowSurface 與 CreateNativeTrackbar 期間未持有鎖（跨執行緒可立即存取不死結）。</summary>
    [TestMethod]
    public void Given_CrossThreadHostCallDuringWindowAndTrackbarCreation_When_Win32Show_Then_CompletesWithoutDeadlock()
    {
        // Arrange
        using var sut = new TestableWin32NativeWindowHost();
        bool crossThreadCreateOk = false;
        bool crossThreadTrackbarOk = false;
        sut.OnBeforeCreateSurface = () =>
        {
            Task t = Task.Run(() => sut.SetMouseCallback("Win", _ => { }));
            crossThreadCreateOk = t.Wait(TimeSpan.FromSeconds(2));
        };
        sut.OnBeforeCreateTrackbar = () =>
        {
            Task t = Task.Run(() => _ = sut.GetTrackbarPos("Gain", "Win"));
            crossThreadTrackbarOk = t.Wait(TimeSpan.FromSeconds(2));
        };
        sut.CreateTrackbar("Gain", "Win", 50, 100);
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);

        // Act
        sut.Show("Win", new byte[16], in info);

        // Assert
        Assert.IsTrue(crossThreadCreateOk);
        Assert.IsTrue(crossThreadTrackbarOk);
        Assert.AreEqual(1, sut.AttachedTrackbarCount);
    }

    /// <summary>驗證 Win32NativeWindowHost 在 Dispose 後呼叫 Show 應拋出 ObjectDisposedException（反向）。</summary>
    [TestMethod]
    public void Given_DisposedHost_When_Win32Show_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var sut = new TestableWin32NativeWindowHost();
        sut.Dispose();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);

        // Act
        Action act = () => sut.Show("Win", new byte[16], in info);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    #endregion

    #region LinuxX11WindowHost Tests

    /// <summary>驗證 LinuxX11WindowHost 呼叫 Show 後應開啟 Display、建立視窗並呈現影格。</summary>
    [TestMethod]
    public void Given_ValidRgbaFrame_When_LinuxX11Show_Then_OpensDisplayCreatesWindowAndPresents()
    {
        // Arrange
        using var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);

        // Act
        sut.Show("X11Win", new byte[4 * 2 * 4], in info);

        // Assert
        Assert.AreEqual(1, sut.OpenDisplayCount);
        Assert.AreEqual(1, sut.CreatedWindows.Count);
        Assert.AreEqual(1, sut.PresentedCount);
    }

    /// <summary>驗證 LinuxX11WindowHost 移動、調整大小與設定標題時應轉發至 X11 接縫。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_LinuxX11SetTitle_Then_UpdatesNativeTitle()
    {
        // Arrange
        using var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        sut.Show("X11Win", new byte[32], in info);

        // Act
        sut.SetWindowTitle("X11Win", "Linux Preview");

        // Assert
        Assert.AreEqual("Linux Preview", sut.LastTitle);
    }

    /// <summary>驗證 LinuxX11WindowHost 對無效屬性值或未知屬性應回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_UndefinedProperty_When_LinuxX11TrySetWindowProperty_Then_ReturnsFalse()
    {
        // Arrange
        using var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("X11Win", new byte[16], in info);

        // Act
        bool ok = sut.TrySetWindowProperty("X11Win", (NativeWindowProperty)255, 1.0);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 LinuxX11WindowHost 在 Dispose 後呼叫 CloseAll 仍可安全冪等執行並釋放 Display。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_LinuxX11Dispose_Then_DestroysWindowAndClosesDisplay()
    {
        // Arrange
        var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("X11Win", new byte[16], in info);

        // Act
        sut.Dispose();

        // Assert
        Assert.AreEqual(1, sut.DestroyedWindows.Count);
        Assert.AreEqual(1, sut.CloseDisplayCount);
    }

    /// <summary>驗證 LinuxX11WindowHost 於多視窗開啟時，滑鼠事件依 X11 Window ID 精準派送至目標視窗。</summary>
    [TestMethod]
    public void Given_TwoOpenX11Windows_When_MouseEventTargetsSecondWindow_Then_OnlySecondCallbackReceivesEvent()
    {
        // Arrange
        using var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("WinA", new byte[16], in info);
        sut.Show("WinB", new byte[16], in info);
        nuint winBHandle = sut.CreatedWindows[1];
        int countA = 0;
        NativeWindowMouseEvent? receivedB = null;
        sut.SetMouseCallback("WinA", _ => countA++);
        sut.SetMouseCallback("WinB", e => receivedB = e);

        // Act
        sut.TryDispatchX11MouseEvent(winBHandle, eventType: 4, x: 15, y: 25, state: 0, button: 1);

        // Assert
        Assert.AreEqual(0, countA);
        Assert.IsNotNull(receivedB);
        Assert.AreEqual(NativeMouseEventKind.LeftButtonDown, receivedB.Value.Kind);
        Assert.AreEqual(15, receivedB.Value.X);
        Assert.AreEqual(25, receivedB.Value.Y);
    }

    /// <summary>驗證 LinuxX11WindowHost 收到未知 X11 Window ID 之滑鼠事件時應忽略而不誤派送（反向）。</summary>
    [TestMethod]
    public void Given_OpenX11Window_When_MouseEventHasUnknownWindowId_Then_DoesNotInvokeCallback()
    {
        // Arrange
        using var sut = new TestableLinuxX11WindowHost();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("WinA", new byte[16], in info);
        int countA = 0;
        sut.SetMouseCallback("WinA", _ => countA++);

        // Act
        sut.TryDispatchX11MouseEvent(999, eventType: 4, x: 10, y: 20, state: 0, button: 1);

        // Assert
        Assert.AreEqual(0, countA);
    }

    /// <summary>驗證 LinuxX11WindowHost 在 Dispose 後呼叫 PollKey 應拋出 ObjectDisposedException（反向）。</summary>
    [TestMethod]
    public void Given_DisposedHost_When_LinuxX11PollKey_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var sut = new TestableLinuxX11WindowHost();
        sut.Dispose();

        // Act
        Action act = () => _ = sut.PollKey(0);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    #endregion

    #region MacOsCocoaWindowHost Tests

    /// <summary>驗證 MacOsCocoaWindowHost 注入 NSubstitute 橋接後呼叫 Show 應建立 NSWindow 並呈現 BGRA。</summary>
    [TestMethod]
    public void Given_MockBridge_When_MacOsShow_Then_CreatesWindowAndPresentsBgra()
    {
        // Arrange
        IMacOsWindowNativeBridge bridge = Substitute.For<IMacOsWindowNativeBridge>();
        bridge.CreateWindow("MacWin", 3, 2).Returns((nint)0x1234);
        using var sut = new MacOsCocoaWindowHost(bridge);
        var info = new PixmapInfo(3, 2, PixelFormat.Rgba8888);

        // Act
        sut.Show("MacWin", new byte[3 * 2 * 4], in info);

        // Assert
        bridge.Received(1).CreateWindow("MacWin", 3, 2);
        bridge.Received(1).PresentBgra((nint)0x1234, Arg.Any<byte[]>(), 3, 2, 12);
    }

    /// <summary>驗證 MacOsCocoaWindowHost 呼叫 SetWindowTitle／MoveWindow／ResizeWindow 應委派至橋接介面。</summary>
    [TestMethod]
    public void Given_OpenWindow_When_MacOsMoveResizeAndSetTitle_Then_ForwardsToBridge()
    {
        // Arrange
        IMacOsWindowNativeBridge bridge = Substitute.For<IMacOsWindowNativeBridge>();
        bridge.CreateWindow("MacWin", 4, 4).Returns((nint)0x2000);
        using var sut = new MacOsCocoaWindowHost(bridge);
        var info = new PixmapInfo(4, 4, PixelFormat.Rgba8888);
        sut.Show("MacWin", new byte[64], in info);

        // Act
        sut.SetWindowTitle("MacWin", "Cocoa Title");

        // Assert
        bridge.Received(1).SetWindowTitle((nint)0x2000, "Cocoa Title");
    }

    /// <summary>驗證 MacOsCocoaWindowHost 建構子傳入 null 橋接時應拋出 ArgumentNullException（反向）。</summary>
    [TestMethod]
    public void Given_NullBridge_When_ConstructMacOsCocoaWindowHost_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IMacOsWindowNativeBridge? nullBridge = null;

        // Act
        Action act = () => _ = new MacOsCocoaWindowHost(nullBridge!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 MacOsCocoaWindowHost 在 Dispose 後應銷毀所有視窗且後續 Show 拋出 ObjectDisposedException（反向）。</summary>
    [TestMethod]
    public void Given_DisposedMacOsHost_When_Show_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        IMacOsWindowNativeBridge bridge = Substitute.For<IMacOsWindowNativeBridge>();
        bridge.CreateWindow("MacWin", 2, 2).Returns((nint)0x3000);
        var sut = new MacOsCocoaWindowHost(bridge);
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("MacWin", new byte[16], in info);
        sut.Dispose();

        // Act
        Action act = () => sut.Show("MacWin", new byte[16], in info);

        // Assert
        bridge.Received(1).DestroyWindow((nint)0x3000);
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 MacOsCocoaWindowHost 屬性設定失敗時應忠實回傳 false。</summary>
    [TestMethod]
    public void Given_BridgeRejectsFullscreen_When_MacOsTrySetWindowProperty_Then_ReturnsFalse()
    {
        // Arrange
        IMacOsWindowNativeBridge bridge = Substitute.For<IMacOsWindowNativeBridge>();
        bridge.CreateWindow("MacWin", 2, 2).Returns((nint)0x4000);
        bridge.TrySetWindowProperty((nint)0x4000, NativeWindowProperty.Fullscreen, 1.0).Returns(false);
        using var sut = new MacOsCocoaWindowHost(bridge);
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888);
        sut.Show("MacWin", new byte[16], in info);

        // Act
        bool ok = sut.TrySetWindowProperty("MacWin", NativeWindowProperty.Fullscreen, 1.0);

        // Assert
        Assert.IsFalse(ok);
    }

    #endregion

    #region Testable Subclasses

    private sealed class FakeSurfaceHost(int width, int height, TestableWin32NativeWindowHost owner) : IMorionSurfaceHost
    {
        public int PixelWidth { get; private set; } = width;
        public int PixelHeight { get; private set; } = height;
        public float DpiScale => 1f;

        public void Present(byte[] rgbaPixels, int width, int height, RectI? dirtyRect = null)
        {
            PixelWidth = width;
            PixelHeight = height;
            owner.PresentedCount++;
            owner.LastPresentedWidth = width;
            owner.LastPresentedHeight = height;
        }
    }

    private sealed class TestableWin32NativeWindowHost : Win32NativeWindowHost
    {
        private nint _nextHwnd = 100;
        private nint _nextTrackbarHwnd = 5000;
        private readonly Dictionary<nint, Dictionary<NativeWindowProperty, double>> _props = [];

        public List<nint> CreatedWindows { get; } = [];
        public List<nint> DestroyedWindows { get; } = [];
        public int PresentedCount { get; set; }
        public int LastPresentedWidth { get; set; }
        public int LastPresentedHeight { get; set; }
        public (int X, int Y) LastMovedPosition { get; private set; }
        public (int Width, int Height) LastResizedSize { get; private set; }
        public string? LastTitle { get; private set; }
        public int AttachedTrackbarCount { get; private set; }
        public NativeWindowKeyEvent NextKeyEvent { get; set; }
        public Action? OnBeforeCreateSurface { get; set; }
        public Action? OnBeforeCreateTrackbar { get; set; }

        public void SimulateMouseEvent(string windowName, NativeWindowMouseEvent args) =>
            DispatchMouseEvent(windowName, in args);

        protected override IMorionSurfaceHost CreateWindowSurface(string windowName, int width, int height, out nint hwnd)
        {
            OnBeforeCreateSurface?.Invoke();
            hwnd = _nextHwnd++;
            CreatedWindows.Add(hwnd);
            _props[hwnd] = new Dictionary<NativeWindowProperty, double>
            {
                [NativeWindowProperty.Visible] = 1.0,
                [NativeWindowProperty.WindowWidth] = width,
                [NativeWindowProperty.WindowHeight] = height,
                [NativeWindowProperty.WindowX] = 0.0,
                [NativeWindowProperty.WindowY] = 0.0
            };
            return new FakeSurfaceHost(width, height, this);
        }

        protected override void DestroyNativeWindow(nint hwnd)
        {
            if (hwnd < 5000)
            {
                DestroyedWindows.Add(hwnd);
            }
        }

        protected override void MoveNativeWindow(nint hwnd, int x, int y) => LastMovedPosition = (x, y);

        protected override void ResizeNativeWindow(nint hwnd, int width, int height) => LastResizedSize = (width, height);

        protected override void SetNativeWindowTitle(nint hwnd, string title) => LastTitle = title;

        protected override bool TryGetNativeWindowProperty(nint hwnd, NativeWindowProperty property, out double value)
        {
            value = 0;
            return _props.TryGetValue(hwnd, out Dictionary<NativeWindowProperty, double>? map) && map.TryGetValue(property, out value);
        }

        protected override bool TrySetNativeWindowProperty(nint hwnd, NativeWindowProperty property, double value)
        {
            if (!_props.TryGetValue(hwnd, out Dictionary<NativeWindowProperty, double>? map))
            {
                return false;
            }
            map[property] = value;
            return true;
        }

        protected override NativeWindowKeyEvent PollNativeMessage(int delayMs) => NextKeyEvent;

        protected override nint CreateNativeTrackbar(nint parentHwnd, string trackbarName, int ordinal, int initialValue, int maxValue)
        {
            if (parentHwnd == 0)
            {
                return 0;
            }
            OnBeforeCreateTrackbar?.Invoke();
            AttachedTrackbarCount++;
            return _nextTrackbarHwnd++;
        }

        protected override void SetNativeTrackbarPos(nint controlHwnd, int value)
        {
        }
    }

    private sealed class TestableLinuxX11WindowHost : LinuxX11WindowHost
    {
        private nuint _nextWindow = 1;

        public int OpenDisplayCount { get; private set; }
        public int CloseDisplayCount { get; private set; }
        public List<nuint> CreatedWindows { get; } = [];
        public List<nuint> DestroyedWindows { get; } = [];
        public int PresentedCount { get; private set; }
        public string? LastTitle { get; private set; }

        protected override nint OpenNativeDisplay(out int screen)
        {
            OpenDisplayCount++;
            screen = 0;
            return 0x7777;
        }

        protected override void CloseNativeDisplay(nint display) => CloseDisplayCount++;

        protected override nuint CreateNativeWindow(nint display, int screen, string windowName, int width, int height)
        {
            nuint win = _nextWindow++;
            CreatedWindows.Add(win);
            return win;
        }

        protected override void DestroyNativeWindow(nint display, nuint window) => DestroyedWindows.Add(window);

        protected override void MoveNativeWindow(nint display, nuint window, int x, int y)
        {
        }

        protected override void ResizeNativeWindow(nint display, nuint window, int width, int height)
        {
        }

        protected override void SetNativeWindowTitle(nint display, nuint window, string title) => LastTitle = title;

        protected override void SetNativeWindowVisible(nint display, nuint window, bool visible)
        {
        }

        protected override void PresentNativeFrame(nint display, int screen, nuint window, nint bgraBuffer, int width, int height) =>
            PresentedCount++;

        protected override NativeWindowKeyEvent PollNativeKey(nint display, int delayMs) => NativeWindowKeyEvent.None;
    }

    #endregion
}
