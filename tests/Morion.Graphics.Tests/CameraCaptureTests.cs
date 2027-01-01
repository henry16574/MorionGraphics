using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Capture;
using Morion.Graphics.Imaging;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 跨平台攝影機擷取門面、Windows Media Foundation、Linux V4L2 與 macOS AVFoundation 後端單元測試。
/// 透過 Extract-and-Override 測試接縫與 NSubstitute 隔離硬體相依，涵蓋正反路徑、邊界與零配置驗證。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform Extract-and-Override and bridge unit tests intentionally verify Windows, Linux, and macOS backends on any host OS.")]
public sealed class CameraCaptureTests
{
    [TestCleanup]
    public void Cleanup()
    {
        CameraCapture.ResetFactory();
    }

    #region CameraCapture 門面與工廠覆寫

    /// <summary>驗證註冊自訂列舉委派時，EnumerateDevices 回傳自訂裝置清單（正面測試）。</summary>
    [TestMethod]
    public void Given_CustomEnumeratorRegistered_When_EnumerateDevices_Then_ReturnsCustomDevices()
    {
        // Arrange
        var expected = new[]
        {
            new CameraDeviceInfo(0, "Virtual Cam A", "cam-a"),
            new CameraDeviceInfo(1, "Virtual Cam B", "cam-b")
        };
        var dummySource = Substitute.For<ICameraCaptureSource>();
        CameraCapture.RegisterFactory((_, _) => dummySource, () => expected);

        // Act
        CameraDeviceInfo[] actual = CameraCapture.EnumerateDevices();

        // Assert
        Assert.AreEqual(2, actual.Length);
        Assert.AreEqual("Virtual Cam A", actual[0].FriendlyName);
        Assert.AreEqual("cam-b", actual[1].DeviceId);
    }

    /// <summary>驗證註冊自訂工廠時，Open 會路由至該工廠並傳遞索引與選項（正面測試）。</summary>
    [TestMethod]
    public void Given_CustomFactoryRegistered_When_Open_Then_InvokesFactoryWithExpectedArguments()
    {
        // Arrange
        var expectedSource = Substitute.For<ICameraCaptureSource>();
        int capturedIndex = -1;
        CameraCaptureOptions capturedOptions = default;
        CameraCapture.RegisterFactory((idx, opts) =>
        {
            capturedIndex = idx;
            capturedOptions = opts;
            return expectedSource;
        });
        var options = new CameraCaptureOptions(1280, 720, 60.0, PixelFormat.Rgba8888);

        // Act
        ICameraCaptureSource actual = CameraCapture.Open(2, in options);

        // Assert
        Assert.AreSame(expectedSource, actual);
        Assert.AreEqual(2, capturedIndex);
        Assert.AreEqual(1280, capturedOptions.Width);
        Assert.AreEqual(720, capturedOptions.Height);
        Assert.AreEqual(60.0, capturedOptions.Fps);
        Assert.AreEqual(PixelFormat.Rgba8888, capturedOptions.PreferredFormat);
    }

    /// <summary>驗證傳入 null 工廠委派給 RegisterFactory 時應拋出 ArgumentNullException（反面測試）。</summary>
    [TestMethod]
    public void Given_NullFactory_When_RegisterFactory_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Func<int, CameraCaptureOptions, ICameraCaptureSource> nullFactory = null!;

        // Act
        Action act = () => CameraCapture.RegisterFactory(nullFactory);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證傳入負數裝置索引給 Open 時應拋出 ArgumentOutOfRangeException（反面測試）。</summary>
    [TestMethod]
    public void Given_NegativeDeviceIndex_When_Open_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var options = new CameraCaptureOptions(640, 480);

        // Act
        Action act = () => CameraCapture.Open(-1, in options);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證呼叫 ResetFactory 後，先前註冊的自訂列舉委派不再被呼叫（正面測試）。</summary>
    [TestMethod]
    public void Given_CustomFactoryRegisteredThenReset_When_EnumerateDevices_Then_CustomEnumeratorNotInvoked()
    {
        // Arrange
        int invocations = 0;
        var dummySource = Substitute.For<ICameraCaptureSource>();
        CameraCapture.RegisterFactory((_, _) => dummySource, () =>
        {
            invocations++;
            return [new CameraDeviceInfo(0, "ShouldNotRun", "id")];
        });
        CameraCapture.ResetFactory();

        // Act
        _ = CameraCapture.EnumerateDevices();

        // Assert
        Assert.AreEqual(0, invocations);
    }

    #endregion

    #region WindowsMediaFoundationCameraSource 測試

    /// <summary>驗證 Windows 後端讀取 BGRA32 影格並轉換為 Bgr888 時通道順序精確（正面測試）。</summary>
    [TestMethod]
    public void Given_WindowsBgraFrame_When_TryReadFramePixmapIntoBgr888_Then_SwapsChannelsAndSetsInfo()
    {
        // Arrange
        // Pixel (0): B=10, G=20, R=30, A=255; Pixel (1): B=40, G=50, R=60, A=255
        byte[] bgra = [10, 20, 30, 255, 40, 50, 60, 255];
        using var sut = CreateWindowsSource(2, 1, bgra);
        byte[] dst = new byte[2 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        Assert.AreEqual(2, info.Width);
        Assert.AreEqual(1, info.Height);
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30, 40, 50, 60 }, dst);
    }

    /// <summary>驗證 Windows 後端讀取 BGRA32 影格並轉換為 Rgba8888 時紅藍通道互換正確（正面測試）。</summary>
    [TestMethod]
    public void Given_WindowsBgraFrame_When_TryReadFramePixmapIntoRgba8888_Then_SwapsRedAndBlue()
    {
        // Arrange
        byte[] bgra = [15, 25, 200, 128];
        using var sut = CreateWindowsSource(1, 1, bgra);
        byte[] dst = new byte[4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        CollectionAssert.AreEqual(new byte[] { 200, 25, 15, 255 }, dst);
    }

    /// <summary>驗證 Windows 後端讀取 BGRA32 影格並轉換為 Gray8 時輸出合理灰階亮度（正面測試）。</summary>
    [TestMethod]
    public void Given_WindowsBgraFrame_When_TryReadFramePixmapIntoGray8_Then_ConvertsLuminance()
    {
        // Arrange
        byte[] bgra = [255, 255, 255, 255, 0, 0, 0, 255];
        using var sut = CreateWindowsSource(2, 1, bgra);
        byte[] dst = new byte[2];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Gray8);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Gray8, info.Format);
        Assert.AreEqual((byte)255, dst[0]);
        Assert.AreEqual((byte)0, dst[1]);
    }

    /// <summary>驗證 Windows 後端暖機後穩態重複呼叫 TryReadFramePixmapInto 維持零託管配置（零配置測試）。</summary>
    [TestMethod]
    public void Given_WindowsSourceWarmedUp_When_TryReadFramePixmapIntoRepeated_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] bgra = new byte[4 * 2 * 4];
        using var sut = CreateWindowsSource(4, 2, bgra);
        byte[] dst = new byte[4 * 2 * 3];
        _ = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Bgr888);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Bgr888);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證目的緩衝區小於需求長度時回傳 false 且 info 為 default（反面測試）。</summary>
    [TestMethod]
    public void Given_WindowsBufferTooSmall_When_TryReadFramePixmapInto_Then_ReturnsFalseAndDefaultInfo()
    {
        // Arrange
        byte[] bgra = new byte[2 * 2 * 4];
        using var sut = CreateWindowsSource(2, 2, bgra);
        byte[] tinyDst = new byte[3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(tinyDst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證列跨距小於最小列位元組數時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_WindowsInvalidRowStride_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        byte[] bgra = new byte[4 * 1 * 4];
        using var sut = CreateWindowsSource(4, 1, bgra);
        byte[] dst = new byte[4 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Bgr888, destinationRowBytes: 4);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證重複呼叫 Dispose 具備冪等性且釋放後讀取回傳 false（反面與生命週期測試）。</summary>
    [TestMethod]
    public void Given_WindowsSourceDisposedTwice_When_ReadAttempted_Then_CloseCalledOnceAndReturnsFalse()
    {
        // Arrange
        byte[] bgra = new byte[2 * 2 * 4];
        var sut = CreateWindowsSource(2, 2, bgra);
        sut.Dispose();
        sut.Dispose();
        byte[] dst = new byte[2 * 2 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Bgr888);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsFalse(sut.IsOpened);
        Assert.AreEqual(1, sut.CloseCallCount);
    }

    /// <summary>驗證原生開啟失敗時會清理已配置資源並拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_WindowsOpenFails_When_Constructed_Then_ClosesNativeResourcesAndThrows()
    {
        // Arrange
        int closeCount = 0;

        // Act
        Action act = () => _ = CreateWindowsSource(0, 0, [], openSucceeds: false, onClose: () => closeCount++);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, closeCount);
    }

    /// <summary>驗證 Windows 後端建構子傳入負數裝置索引時應拋出 ArgumentOutOfRangeException（反面測試）。</summary>
    [TestMethod]
    public void Given_WindowsNegativeDeviceIndex_When_Constructed_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var options = new CameraCaptureOptions(640, 480);

        // Act
        Action act = () => _ = new WindowsMediaFoundationCameraSource(-1, in options);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 Windows 後端可透過接縫設定並讀取攝影機控制屬性（正面測試）。</summary>
    [TestMethod]
    public void Given_WindowsPropertySet_When_TryGetProperty_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = CreateWindowsSource(2, 2, new byte[16]);
        bool setOk = sut.TrySetProperty(CameraProperty.Brightness, 42.0);

        // Act
        bool getOk = sut.TryGetProperty(CameraProperty.Brightness, out double value);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(42.0, value);
    }

    /// <summary>驗證 Windows 後端拒絕 NaN 或無線大之非有限屬性值（反面測試）。</summary>
    [TestMethod]
    public void Given_WindowsNonFiniteValue_When_TrySetProperty_Then_ReturnsFalse()
    {
        // Arrange
        using var sut = CreateWindowsSource(2, 2, new byte[16]);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.Exposure, double.NaN);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證同執行緒且非 Finalizer 路徑時，允許配對呼叫 CoUninitialize（正面測試）。</summary>
    [TestMethod]
    public void Given_SameThreadAndNotFinalizer_When_ShouldCallCoUninitialize_Then_ReturnsTrue()
    {
        // Arrange
        int currentThreadId = Environment.CurrentManagedThreadId;

        // Act
        bool shouldUninit = WindowsMediaFoundationCameraSource.ShouldCallCoUninitialize(
            comInitialized: true,
            comInitThreadId: currentThreadId,
            currentThreadId: currentThreadId,
            inFinalizer: false);

        // Assert
        Assert.IsTrue(shouldUninit);
    }

    /// <summary>驗證跨執行緒 Dispose 時禁止呼叫 CoUninitialize，避免破壞錯誤執行緒的 COM Apartment（反面測試）。</summary>
    [TestMethod]
    public void Given_DifferentThread_When_ShouldCallCoUninitialize_Then_ReturnsFalse()
    {
        // Arrange
        int initThreadId = 10;
        int disposeThreadId = 20;

        // Act
        bool shouldUninit = WindowsMediaFoundationCameraSource.ShouldCallCoUninitialize(
            comInitialized: true,
            comInitThreadId: initThreadId,
            currentThreadId: disposeThreadId,
            inFinalizer: false);

        // Assert
        Assert.IsFalse(shouldUninit);
    }

    /// <summary>驗證 Finalizer 路徑即使執行緒編號相符也禁止呼叫 CoUninitialize（反面測試）。</summary>
    [TestMethod]
    public void Given_FinalizerPath_When_ShouldCallCoUninitialize_Then_ReturnsFalse()
    {
        // Arrange
        int threadId = Environment.CurrentManagedThreadId;

        // Act
        bool shouldUninit = WindowsMediaFoundationCameraSource.ShouldCallCoUninitialize(
            comInitialized: true,
            comInitThreadId: threadId,
            currentThreadId: threadId,
            inFinalizer: true);

        // Assert
        Assert.IsFalse(shouldUninit);
    }

    #endregion

    #region LinuxV4l2CameraSource 測試

    /// <summary>驗證 Linux V4L2 YUYV 影格可正確解碼為 Rgba8888（正面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2YuyvFrame_When_TryReadFramePixmapIntoRgba8888_Then_DecodesToExpectedRgba()
    {
        // Arrange
        // Neutral Y=128, U=128, V=128 => approximately mid-gray RGBA (~130, 130, 130, 255).
        byte[] yuyv = [128, 128, 128, 128];
        using var sut = CreateLinuxSource(2, 1, V4l2PixelEncoding.Yuyv, yuyv);
        byte[] dst = new byte[2 * 1 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        Assert.AreEqual((byte)255, dst[3]);
        Assert.IsTrue(Math.Abs(dst[0] - dst[1]) <= 3);
        Assert.IsTrue(Math.Abs(dst[1] - dst[2]) <= 3);
    }

    /// <summary>驗證 Linux V4L2 NV12 影格可正確解碼並轉換為 Bgr888（正面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2Nv12Frame_When_TryReadFramePixmapIntoBgr888_Then_DecodesAndConvertsToBgr()
    {
        // Arrange
        // 2x2 NV12: 4 Y bytes + 2 UV bytes (neutral chroma 128,128).
        byte[] nv12 = [16, 16, 235, 235, 128, 128];
        using var sut = CreateLinuxSource(2, 2, V4l2PixelEncoding.Nv12, nv12);
        byte[] dst = new byte[2 * 2 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        Assert.AreEqual((byte)0, dst[0]);
        Assert.IsTrue(dst[6] >= 250);
    }

    /// <summary>驗證 Linux V4L2 MJPEG 影格透過 ImageCodec.TryDecodePixmapInto 直接解碼至目標緩衝區（正面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2MjpegFrame_When_TryReadFramePixmapIntoRgba8888_Then_DecodesJpegDirectly()
    {
        // Arrange
        const int w = 8;
        const int h = 8;
        byte[] srcRgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            srcRgba[i * 4] = 200;
            srcRgba[(i * 4) + 1] = 40;
            srcRgba[(i * 4) + 2] = 40;
            srcRgba[(i * 4) + 3] = 255;
        }
        byte[] jpeg = ImageCodec.EncodeJpeg(srcRgba, w, h, quality: 95);
        using var sut = CreateLinuxSource(w, h, V4l2PixelEncoding.Mjpeg, jpeg);
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(w, info.Width);
        Assert.AreEqual(h, info.Height);
        Assert.IsTrue(dst[0] > 170);
        Assert.IsTrue(dst[1] < 80);
    }

    /// <summary>驗證 Linux V4L2 目的緩衝區不足時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2BufferTooSmall_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        byte[] yuyv = [128, 128, 128, 128];
        using var sut = CreateLinuxSource(2, 1, V4l2PixelEncoding.Yuyv, yuyv);
        byte[] tinyDst = new byte[2];

        // Act
        bool ok = sut.TryReadFramePixmapInto(tinyDst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證 Linux V4L2 原生開啟失敗時釋放資源並拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2OpenFails_When_Constructed_Then_ClosesNativeResourcesAndThrows()
    {
        // Arrange
        int closeCount = 0;

        // Act
        Action act = () => _ = CreateLinuxSource(0, 0, V4l2PixelEncoding.Yuyv, [], openSucceeds: false, onClose: () => closeCount++);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, closeCount);
    }

    /// <summary>驗證 Linux V4L2 屬性設定與讀取透過原生接縫正常運作（正面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2PropertySet_When_TryGetProperty_Then_ReturnsUpdatedValue()
    {
        // Arrange
        using var sut = CreateLinuxSource(2, 1, V4l2PixelEncoding.Yuyv, [128, 128, 128, 128]);
        bool setOk = sut.TrySetProperty(CameraProperty.Gain, 12.0);

        // Act
        bool getOk = sut.TryGetProperty(CameraProperty.Gain, out double value);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(12.0, value);
    }

    /// <summary>驗證 Linux V4L2 拒絕非有限數值屬性設定（反面測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2NonFiniteValue_When_TrySetProperty_Then_ReturnsFalse()
    {
        // Arrange
        using var sut = CreateLinuxSource(2, 1, V4l2PixelEncoding.Yuyv, [128, 128, 128, 128]);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.Focus, double.PositiveInfinity);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Linux V4L2 重複 Dispose 具備冪等性且釋放後讀取回傳 false（反面與生命週期測試）。</summary>
    [TestMethod]
    public void Given_LinuxV4l2DisposedTwice_When_ReadAttempted_Then_CloseCalledOnceAndReturnsFalse()
    {
        // Arrange
        var sut = CreateLinuxSource(2, 1, V4l2PixelEncoding.Yuyv, [128, 128, 128, 128]);
        sut.Dispose();
        sut.Dispose();
        byte[] dst = new byte[8];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsFalse(sut.IsOpened);
        Assert.AreEqual(1, sut.CloseCallCount);
    }

    #endregion

    #region MacOsAvFoundationCameraSource 測試

    /// <summary>驗證 macOS 後端透過 NSubstitute 橋接讀取 BGRA32 影格並轉為 Bgr888（正面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgeReturnsBgraFrame_When_TryReadFramePixmapIntoBgr888_Then_ConvertsChannels()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        bridge.TryReadFrame(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                var buf = (byte[])ci[0];
                int offset = (int)ci[1];
                byte[] sample = [11, 22, 33, 255, 44, 55, 66, 255];
                sample.CopyTo(buf, offset);
                ci[3] = sample.Length;
                return true;
            });
        using var sut = new MacOsAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[2 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        CollectionAssert.AreEqual(new byte[] { 11, 22, 33, 44, 55, 66 }, dst);
    }

    /// <summary>驗證 macOS 橋接開啟失敗時呼叫 Close 並拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgeFailsToOpen_When_Constructed_Then_CallsCloseAndThrows()
    {
        // Arrange
        var bridge = Substitute.For<IMacOsCameraNativeBridge>();
        bridge.TryOpen(
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<double>(),
            out Arg.Any<int>(),
            out Arg.Any<int>(),
            out Arg.Any<double>(),
            out Arg.Any<PixelFormat>(),
            out Arg.Any<string>())
            .Returns(false);

        // Act
        Action act = () => _ = new MacOsAvFoundationCameraSource(bridge, 0);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        bridge.Received(1).Close();
    }

    /// <summary>驗證注入 null 橋接物件時拋出 ArgumentNullException（反面測試）。</summary>
    [TestMethod]
    public void Given_MacOsNullBridge_When_Constructed_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IMacOsCameraNativeBridge nullBridge = null!;

        // Act
        Action act = () => _ = new MacOsAvFoundationCameraSource(nullBridge, 0);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 macOS 橋接讀取失敗時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgeReadReturnsFalse_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        bridge.TryReadFrame(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<int>())
            .Returns(false);
        using var sut = new MacOsAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[2 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證 macOS 橋接支援屬性讀取時回傳橋接數值（正面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgePropertySupported_When_TryGetProperty_Then_ReturnsBridgeValue()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        bridge.TryGetProperty(CameraProperty.Zoom, out Arg.Any<double>())
            .Returns(ci =>
            {
                ci[1] = 2.5;
                return true;
            });
        using var sut = new MacOsAvFoundationCameraSource(bridge, 0);

        // Act
        bool ok = sut.TryGetProperty(CameraProperty.Zoom, out double value);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(2.5, value);
    }

    /// <summary>驗證 macOS 橋接收到有效屬性設定值時轉呼叫橋接（正面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgePropertyValid_When_TrySetProperty_Then_CallsBridge()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        bridge.TrySetProperty(CameraProperty.AutoFocus, 1.0).Returns(true);
        using var sut = new MacOsAvFoundationCameraSource(bridge, 0);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.AutoFocus, 1.0);

        // Assert
        Assert.IsTrue(ok);
        bridge.Received(1).TrySetProperty(CameraProperty.AutoFocus, 1.0);
    }

    /// <summary>驗證 macOS 後端拒絕 NaN 屬性設定值且不轉呼叫橋接（反面測試）。</summary>
    [TestMethod]
    public void Given_MacOsBridgePropertyNaN_When_TrySetProperty_Then_ReturnsFalseWithoutCallingBridge()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        using var sut = new MacOsAvFoundationCameraSource(bridge, 0);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.Zoom, double.NaN);

        // Assert
        Assert.IsFalse(ok);
        bridge.DidNotReceive().TrySetProperty(Arg.Any<CameraProperty>(), Arg.Any<double>());
    }

    /// <summary>驗證 macOS 後端重複 Dispose 時橋接 Close 僅呼叫一次（生命週期測試）。</summary>
    [TestMethod]
    public void Given_MacOsSourceDisposedTwice_When_DisposeCalled_Then_BridgeCloseCalledOnce()
    {
        // Arrange
        IMacOsCameraNativeBridge bridge = CreateOpenMacOsBridge(2, 1, PixelFormat.Bgra8888, "FaceTime HD");
        var sut = new MacOsAvFoundationCameraSource(bridge, 0);

        // Act
        sut.Dispose();
        sut.Dispose();

        // Assert
        Assert.IsFalse(sut.IsOpened);
        bridge.Received(1).Close();
    }

    #endregion

    private static IMacOsCameraNativeBridge CreateOpenMacOsBridge(int width, int height, PixelFormat format, string name)
    {
        var bridge = Substitute.For<IMacOsCameraNativeBridge>();
        bridge.TryOpen(
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<double>(),
            out Arg.Any<int>(),
            out Arg.Any<int>(),
            out Arg.Any<double>(),
            out Arg.Any<PixelFormat>(),
            out Arg.Any<string>())
            .Returns(ci =>
            {
                ci[4] = width;
                ci[5] = height;
                ci[6] = 30.0;
                ci[7] = format;
                ci[8] = name;
                return true;
            });
        return bridge;
    }

    private static TestableWindowsCameraSource CreateWindowsSource(
        int width,
        int height,
        byte[] frame,
        bool openSucceeds = true,
        Action? onClose = null)
    {
        TestableContext.CurrentWindows = new(width, height, openSucceeds, onClose);
        try
        {
            return new TestableWindowsCameraSource(frame, onClose);
        }
        finally
        {
            TestableContext.CurrentWindows = default;
        }
    }

    private static TestableLinuxV4l2CameraSource CreateLinuxSource(
        int width,
        int height,
        V4l2PixelEncoding encoding,
        byte[] frame,
        bool openSucceeds = true,
        Action? onClose = null)
    {
        TestableContext.CurrentLinux = new(width, height, openSucceeds, onClose, encoding);
        try
        {
            return new TestableLinuxV4l2CameraSource(encoding, frame, onClose);
        }
        finally
        {
            TestableContext.CurrentLinux = default;
        }
    }

    private sealed class TestableWindowsCameraSource : WindowsMediaFoundationCameraSource
    {
        private readonly byte[] _frame;
        private readonly Action? _onClose;
        private readonly Dictionary<CameraProperty, double> _properties = [];

        public TestableWindowsCameraSource(byte[] frame, Action? onClose = null)
            : base(deviceIndex: 0)
        {
            _frame = frame;
            _onClose = onClose;
        }

        public int CloseCallCount { get; private set; }

        protected override bool OpenNativeCamera(
            int deviceIndex,
            int desiredWidth,
            int desiredHeight,
            double desiredFps,
            out int actualWidth,
            out int actualHeight,
            out double actualFps,
            out string deviceName)
        {
            // Base constructor invokes OpenNativeCamera before derived fields are initialized.
            TestableContext ctx = TestableContext.CurrentWindows;
            actualWidth = ctx.Width;
            actualHeight = ctx.Height;
            actualFps = 30.0;
            deviceName = "Mock MF Camera";
            return ctx.OpenSucceeds;
        }

        protected override bool ReadNativeBgraFrame(Span<byte> destinationBgra)
        {
            if (_frame.Length > destinationBgra.Length)
            {
                return false;
            }

            _frame.CopyTo(destinationBgra);
            return true;
        }

        protected override bool TryGetNativeProperty(CameraProperty property, out double value) =>
            _properties.TryGetValue(property, out value);

        protected override bool TrySetNativeProperty(CameraProperty property, double value)
        {
            _properties[property] = value;
            return true;
        }

        protected override void CloseNativeCamera()
        {
            CloseCallCount++;
            Action? cb = _onClose ?? TestableContext.CurrentWindows.OnClose;
            cb?.Invoke();
        }
    }

    private sealed class TestableLinuxV4l2CameraSource : LinuxV4l2CameraSource
    {
        private readonly V4l2PixelEncoding _encoding;
        private readonly byte[] _frame;
        private readonly Action? _onClose;
        private readonly Dictionary<CameraProperty, double> _properties = [];

        public TestableLinuxV4l2CameraSource(V4l2PixelEncoding encoding, byte[] frame, Action? onClose = null)
            : base(deviceIndex: 0)
        {
            _encoding = encoding;
            _frame = frame;
            _onClose = onClose;
        }

        public int CloseCallCount { get; private set; }

        protected override bool OpenNativeCamera(
            int deviceIndex,
            int desiredWidth,
            int desiredHeight,
            double desiredFps,
            out int actualWidth,
            out int actualHeight,
            out double actualFps,
            out V4l2PixelEncoding encoding,
            out string deviceName)
        {
            TestableContext ctx = TestableContext.CurrentLinux;
            actualWidth = ctx.Width;
            actualHeight = ctx.Height;
            actualFps = 30.0;
            encoding = ctx.Encoding;
            deviceName = "Mock V4L2 Camera";
            return ctx.OpenSucceeds;
        }

        protected override bool ReadNativeFrame(byte[] scratchBuffer, out int bytesWritten, out V4l2PixelEncoding encoding)
        {
            encoding = _encoding;
            if (_frame.Length == 0 || _frame.Length > scratchBuffer.Length)
            {
                bytesWritten = 0;
                return false;
            }

            _frame.CopyTo(scratchBuffer, 0);
            bytesWritten = _frame.Length;
            return true;
        }

        protected override bool TryGetNativeProperty(CameraProperty property, out double value) =>
            _properties.TryGetValue(property, out value);

        protected override bool TrySetNativeProperty(CameraProperty property, double value)
        {
            _properties[property] = value;
            return true;
        }

        protected override void CloseNativeCamera()
        {
            CloseCallCount++;
            Action? cb = _onClose ?? TestableContext.CurrentLinux.OnClose;
            cb?.Invoke();
        }
    }

    private readonly record struct TestableContext(
        int Width,
        int Height,
        bool OpenSucceeds,
        Action? OnClose,
        V4l2PixelEncoding Encoding = V4l2PixelEncoding.Yuyv)
    {
        [ThreadStatic]
        public static TestableContext CurrentWindows;

        [ThreadStatic]
        public static TestableContext CurrentLinux;
    }
}
