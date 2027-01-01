using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Capture;
using Morion.Graphics.Imaging;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// Android Camera2 與 iOS AVFoundation 行動平台攝影機擷取來源單元測試。
/// 透過 <see cref="IAndroidCamera2NativeBridge"/> 與 <see cref="IIosCameraNativeBridge"/> 模擬隔離原生層，
/// 涵蓋 I420/NV12/NV21 解碼精確度、跨距填充、屬性控制、生命週期清理與穩態零配置斷言。
/// </summary>
[TestClass]
public sealed class MobileCameraCaptureTests
{
    #region AndroidCamera2CameraSource — 平面 I420 與半平面 NV12/NV21 解碼

    /// <summary>驗證 Android 平面 I420（pixelStride=1）解碼為 Rgba8888 之色彩準確性（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidI420NeutralFrame_When_TryReadFramePixmapIntoRgba8888_Then_DecodesExpectedRgba()
    {
        // Arrange
        byte[] y = [16, 128, 235, 235];
        byte[] u = [128];
        byte[] v = [128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (yb, ub, vb) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        Assert.AreEqual((byte)0, dst[0]);
        Assert.AreEqual((byte)0, dst[1]);
        Assert.AreEqual((byte)0, dst[2]);
        Assert.AreEqual((byte)255, dst[3]);
        Assert.AreEqual((byte)255, dst[8]);
        Assert.AreEqual((byte)255, dst[9]);
        Assert.AreEqual((byte)255, dst[10]);
        Assert.AreEqual((byte)255, dst[11]);
    }

    /// <summary>驗證 Android 平面 I420 解碼為 Bgra8888 時紅藍通道交換正確（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidI420RedChromaFrame_When_TryReadFramePixmapIntoBgra8888_Then_SwapsRedAndBlue()
    {
        // Arrange
        // BT.601 近似純紅: Y=81, U=90, V=240
        byte[] y = [81, 81, 81, 81];
        byte[] u = [90];
        byte[] v = [240];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgra8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgra8888, info.Format);
        Assert.IsTrue(dst[2] > 235);
        Assert.IsTrue(dst[1] < 20);
        Assert.IsTrue(dst[0] < 20);
        Assert.AreEqual((byte)255, dst[3]);
    }

    /// <summary>驗證 Android 平面 I420 解碼為 Rgb888 之通道順序正確（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidI420BlueChromaFrame_When_TryReadFramePixmapIntoRgb888_Then_DecodesRgbOrder()
    {
        // Arrange
        // BT.601 近似純藍: Y=41, U=240, V=110
        byte[] y = [41, 41, 41, 41];
        byte[] u = [240];
        byte[] v = [110];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgb888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgb888, info.Format);
        Assert.IsTrue(dst[0] < 20);
        Assert.IsTrue(dst[1] < 20);
        Assert.IsTrue(dst[2] > 235);
    }

    /// <summary>驗證 Android 半平面 NV12（pixelStride=2、含列填充跨距）解碼為 Bgr888 之準確性（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidNv12PaddedStrideFrame_When_TryReadFramePixmapIntoBgr888_Then_DecodesGreenAccurately()
    {
        // Arrange
        // 2x2 畫面但 Y 列跨距為 4（每列後填充 2 個垃圾位元組 0xEE）。
        // BT.601 近似純綠: Y=145, U=54, V=34；NV12 半平面交替 [U0, V0, pad...] / [V0, U_pad, ...]
        byte[] y = [145, 145, 0xEE, 0xEE, 145, 145, 0xEE, 0xEE];
        byte[] u = [54, 34, 0xAA, 0xBB];
        byte[] v = [34, 0xCC, 0xDD];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera Back", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 4, u, 4, 2, v, 4, 2, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        Assert.IsTrue(dst[0] < 20);
        Assert.IsTrue(dst[1] > 235);
        Assert.IsTrue(dst[2] < 20);
    }

    /// <summary>驗證 Android 半平面 NV21（pixelStride=2、含列填充跨距）解碼為 Rgba8888 之準確性（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidNv21PaddedStrideFrame_When_TryReadFramePixmapIntoRgba8888_Then_DecodesRedAccurately()
    {
        // Arrange
        // 4x2 畫面，Y 列跨距為 6（填充 2 位元組）。色度寬為 2，pixelStride=2，列跨距為 6（填充垃圾位元組）。
        // 左側色度 (cx=0) 為純紅 (Y=81, U=90, V=240)，右側色度 (cx=1) 為純藍 (Y=41, U=240, V=110)。
        byte[] y =
        [
            81, 81, 41, 41, 0xFF, 0xFF,
            81, 81, 41, 41, 0xFF, 0xFF
        ];
        byte[] u = [90, 0x77, 240, 0x77, 0x77, 0x77];
        byte[] v = [240, 0x88, 110, 0x88, 0x88, 0x88];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(4, 2, "Camera NV21", (_, _, _) =>
            new AndroidYuv420Frame(4, 2, y, 6, u, 6, 2, v, 6, 2, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[4 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        Assert.IsTrue(dst[0] > 235);
        Assert.IsTrue(dst[2] < 20);
        Assert.IsTrue(dst[8] < 20);
        Assert.IsTrue(dst[10] > 235);
    }

    /// <summary>驗證 Android 平面 I420 解碼為 Gray8 時僅擷取亮度並保持精確（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidI420Frame_When_TryReadFramePixmapIntoGray8_Then_DecodesLuminanceOnly()
    {
        // Arrange
        byte[] y = [16, 235, 16, 235];
        byte[] u = [200];
        byte[] v = [50];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Gray8);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Gray8, info.Format);
        CollectionAssert.AreEqual(new byte[] { 0, 255, 0, 255 }, dst);
    }

    /// <summary>驗證 Android 奇數解析度（3x3）YUV_420_888 解碼不會越界（邊界正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidOddDimensionsFrame_When_TryReadFramePixmapIntoGray8_Then_DecodesWithoutOverflow()
    {
        // Arrange
        byte[] y = [16, 128, 235, 16, 128, 235, 16, 128, 235];
        byte[] u = [128, 128, 128, 128];
        byte[] v = [128, 128, 128, 128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(3, 3, "Camera Odd", (_, _, _) =>
            new AndroidYuv420Frame(3, 3, y, 3, u, 2, 1, v, 2, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[9];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Gray8);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(3, info.Width);
        Assert.AreEqual(3, info.Height);
        Assert.AreEqual((byte)0, dst[0]);
        Assert.AreEqual((byte)255, dst[8]);
    }

    /// <summary>驗證 Android 寫入含填充之 destinationRowBytes 緩衝區時不破壞填充區域（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidPaddedDestinationStride_When_TryReadFramePixmapIntoGray8_Then_RespectsOutputStride()
    {
        // Arrange
        byte[] y = [235, 235, 16, 16];
        byte[] u = [128];
        byte[] v = [128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = [0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Gray8, destinationRowBytes: 4);

        // Assert
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(new byte[] { 255, 255, 0xAA, 0xAA, 0, 0, 0xAA, 0xAA }, dst);
    }

    /// <summary>驗證 Android 轉換非直寫目標格式（Rgb565）時透過可重用 RGBA 暫存緩衝正常完成（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidRgb565Target_When_TryReadFramePixmapInto_Then_ConvertsViaFallbackScratch()
    {
        // Arrange
        byte[] y = [235, 235, 235, 235];
        byte[] u = [128];
        byte[] v = [128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 2, u, 1, 1, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 2];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgb565);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgb565, info.Format);
        Assert.AreEqual((byte)0xFF, dst[0]);
        Assert.AreEqual((byte)0xFF, dst[1]);
    }

    #endregion

    #region AndroidCamera2CameraSource — 零配置、屬性、生命週期與反面守衛

    /// <summary>驗證 AndroidCamera2CameraSource 暖機後穩態呼叫 TryReadFramePixmapInto 嚴格配置 0 B（零配置測試）。</summary>
    [TestMethod]
    public void Given_AndroidSourceWarmedUp_When_TryReadFramePixmapIntoBgr888_Then_AllocatesZeroBytes()
    {
        // Arrange
        var bridge = new ZeroAllocAndroidBridge(4, 2);
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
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

    /// <summary>驗證 AndroidCamera2CameraSource 屬性讀寫正確委派給橋接介面（正面測試）。</summary>
    [TestMethod]
    public void Given_AndroidBridgePropertySupported_When_TrySetAndGetProperty_Then_DelegatesToBridge()
    {
        // Arrange
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0");
        bridge.TrySetProperty(CameraProperty.Exposure, -1.5).Returns(true);
        bridge.TryGetProperty(CameraProperty.Exposure, out Arg.Any<double>())
            .Returns(ci =>
            {
                ci[1] = -1.5;
                return true;
            });
        using var sut = new AndroidCamera2CameraSource(bridge, 0);

        // Act
        bool setOk = sut.TrySetProperty(CameraProperty.Exposure, -1.5);
        bool getOk = sut.TryGetProperty(CameraProperty.Exposure, out double value);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(-1.5, value);
    }

    /// <summary>驗證 AndroidCamera2CameraSource 拒絕 NaN 屬性設定且不呼叫原生橋接（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidNonFinitePropertyValue_When_TrySetProperty_Then_ReturnsFalseWithoutCallingBridge()
    {
        // Arrange
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0");
        using var sut = new AndroidCamera2CameraSource(bridge, 0);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.Zoom, double.NaN);

        // Assert
        Assert.IsFalse(ok);
        bridge.DidNotReceive().TrySetProperty(Arg.Any<CameraProperty>(), Arg.Any<double>());
    }

    /// <summary>驗證 AndroidCamera2CameraSource.EnumerateDevices 於非 Android 平台安全回傳空陣列（跨平台測試）。</summary>
    [TestMethod]
    public void Given_NonAndroidHost_When_AndroidEnumerateDevices_Then_ReturnsEmptyArray()
    {
        // Arrange
        bool isAndroid = OperatingSystem.IsAndroid();

        // Act
        CameraDeviceInfo[] devices = AndroidCamera2CameraSource.EnumerateDevices();

        // Assert
        if (!isAndroid)
        {
            Assert.AreEqual(0, devices.Length);
        }
        else
        {
            Assert.IsNotNull(devices);
        }
    }

    /// <summary>驗證非 Android 主機呼叫預設建構子時拋出 PlatformNotSupportedException（反面測試）。</summary>
    [TestMethod]
    public void Given_NonAndroidHost_When_DefaultAndroidConstructorCalled_Then_ThrowsPlatformNotSupportedException()
    {
        // Arrange
        if (OperatingSystem.IsAndroid())
        {
            Assert.Inconclusive("Test validates non-Android host guard.");
        }

        // Act
        Action act = () => _ = new AndroidCamera2CameraSource(0);

        // Assert
        Assert.ThrowsException<PlatformNotSupportedException>(act);
    }

    /// <summary>驗證 Android 擁有橋接時若 TryOpen 失敗，必同時呼叫 Close 與 Dispose 並拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidOwnedBridgeOpenFails_When_Constructed_Then_ClosesAndDisposesBridgeAndThrows()
    {
        // Arrange
        var bridge = Substitute.For<IAndroidCamera2NativeBridge>();
        bridge.TryOpen(
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<double>(),
            out Arg.Any<int>(),
            out Arg.Any<int>(),
            out Arg.Any<double>(),
            out Arg.Any<string>())
            .Returns(false);

        // Act
        Action act = () => _ = new AndroidCamera2CameraSource(bridge, ownsBridge: true, deviceIndex: 0, default);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        bridge.Received(1).Close();
        bridge.Received(1).Dispose();
    }

    /// <summary>驗證 Android 傳入 null 橋接物件時拋出 ArgumentNullException（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidNullBridge_When_Constructed_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IAndroidCamera2NativeBridge nullBridge = null!;

        // Act
        Action act = () => _ = new AndroidCamera2CameraSource(nullBridge, 0);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 Android 重複 Dispose 具備冪等性且釋放後讀取回傳 false 與 IsOpened 為 false（生命週期測試）。</summary>
    [TestMethod]
    public void Given_AndroidSourceDisposedTwice_When_ReadAttempted_Then_CloseCalledOnceAndReturnsFalse()
    {
        // Arrange
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0");
        var sut = new AndroidCamera2CameraSource(bridge, 0);
        sut.Dispose();
        sut.Dispose();
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsFalse(sut.IsOpened);
        Assert.AreEqual(default(PixmapInfo), info);
        bridge.Received(1).Close();
    }

    /// <summary>驗證 Android 目的緩衝區不足時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidDestinationTooSmall_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0");
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] tinyDst = new byte[3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(tinyDst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證 Android 影格跨距小於寬度或 pixelStride 為零時拒絕解碼（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidInvalidYuvStrides_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        byte[] y = [128, 128, 128, 128];
        byte[] u = [128];
        byte[] v = [128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(2, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(2, 2, y, 1, u, 1, 0, v, 1, 1, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證 Android 影格 U 平面長度不足以覆蓋色度樣本時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_AndroidTruncatedChromaPlane_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        byte[] y = [128, 128, 128, 128, 128, 128, 128, 128];
        byte[] u = [128, 128];
        byte[] v = [128, 128, 128];
        IAndroidCamera2NativeBridge bridge = CreateOpenAndroidBridge(4, 2, "Camera 0", (_, _, _) =>
            new AndroidYuv420Frame(4, 2, y, 4, u, 4, 2, v, 4, 2, y.Length, u.Length, v.Length));
        using var sut = new AndroidCamera2CameraSource(bridge, 0);
        byte[] dst = new byte[4 * 2 * 4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Rgba8888);

        // Assert
        Assert.IsFalse(ok);
    }

    #endregion

    #region IosAvFoundationCameraSource — 解碼、零配置、屬性、生命週期與反面守衛

    /// <summary>驗證 iOS 後端讀取 BGRA32 影格並轉換為 Bgr888 時通道順序正確（正面測試）。</summary>
    [TestMethod]
    public void Given_IosBgraFrame_When_TryReadFramePixmapIntoBgr888_Then_ConvertsChannels()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(2, 1, PixelFormat.Bgra8888, "Back Camera");
        bridge.TryReadFrame(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                var buf = (byte[])ci[0];
                int offset = (int)ci[1];
                byte[] sample = [12, 34, 56, 255, 78, 90, 123, 255];
                sample.CopyTo(buf, offset);
                ci[3] = sample.Length;
                return true;
            });
        using var sut = new IosAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[2 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Bgr888, info.Format);
        CollectionAssert.AreEqual(new byte[] { 12, 34, 56, 78, 90, 123 }, dst);
    }

    /// <summary>驗證 iOS 後端讀取 BGRA32 影格並轉換為 Rgba8888 時紅藍通道互換正確（正面測試）。</summary>
    [TestMethod]
    public void Given_IosBgraFrame_When_TryReadFramePixmapIntoRgba8888_Then_SwapsRedAndBlue()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(1, 1, PixelFormat.Bgra8888, "Front Camera");
        bridge.TryReadFrame(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                var buf = (byte[])ci[0];
                byte[] sample = [10, 20, 220, 128];
                sample.CopyTo(buf, (int)ci[1]);
                ci[3] = sample.Length;
                return true;
            });
        using var sut = new IosAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[4];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Rgba8888, info.Format);
        CollectionAssert.AreEqual(new byte[] { 220, 20, 10, 255 }, dst);
    }

    /// <summary>驗證 iOS 後端讀取 BGRA32 影格並轉換為 Gray8 時輸出正確灰階亮度（正面測試）。</summary>
    [TestMethod]
    public void Given_IosBgraFrame_When_TryReadFramePixmapIntoGray8_Then_ConvertsLuminance()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(2, 1, PixelFormat.Bgra8888, "Back Camera");
        bridge.TryReadFrame(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<int>())
            .Returns(ci =>
            {
                var buf = (byte[])ci[0];
                byte[] sample = [255, 255, 255, 255, 0, 0, 0, 255];
                sample.CopyTo(buf, (int)ci[1]);
                ci[3] = sample.Length;
                return true;
            });
        using var sut = new IosAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[2];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Gray8);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(PixelFormat.Gray8, info.Format);
        CollectionAssert.AreEqual(new byte[] { 255, 0 }, dst);
    }

    /// <summary>驗證 iOS 後端暖機後穩態重複呼叫 TryReadFramePixmapInto 嚴格配置 0 B（零配置測試）。</summary>
    [TestMethod]
    public void Given_IosSourceWarmedUp_When_TryReadFramePixmapIntoBgr888_Then_AllocatesZeroBytes()
    {
        // Arrange
        var bridge = new ZeroAllocIosBridge(4, 2);
        using var sut = new IosAvFoundationCameraSource(bridge, 0);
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

    /// <summary>驗證 iOS 後端屬性設定與讀取正確委派給原生橋接（正面測試）。</summary>
    [TestMethod]
    public void Given_IosBridgePropertySupported_When_TrySetAndGetProperty_Then_DelegatesToBridge()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(2, 1, PixelFormat.Bgra8888, "Back Camera");
        bridge.TrySetProperty(CameraProperty.Zoom, 2.0).Returns(true);
        bridge.TryGetProperty(CameraProperty.Zoom, out Arg.Any<double>())
            .Returns(ci =>
            {
                ci[1] = 2.0;
                return true;
            });
        using var sut = new IosAvFoundationCameraSource(bridge, 0);

        // Act
        bool setOk = sut.TrySetProperty(CameraProperty.Zoom, 2.0);
        bool getOk = sut.TryGetProperty(CameraProperty.Zoom, out double value);

        // Assert
        Assert.IsTrue(setOk);
        Assert.IsTrue(getOk);
        Assert.AreEqual(2.0, value);
    }

    /// <summary>驗證 iOS 後端拒絕非有限數值屬性設定且不呼叫橋接（反面測試）。</summary>
    [TestMethod]
    public void Given_IosNonFinitePropertyValue_When_TrySetProperty_Then_ReturnsFalseWithoutCallingBridge()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(2, 1, PixelFormat.Bgra8888, "Back Camera");
        using var sut = new IosAvFoundationCameraSource(bridge, 0);

        // Act
        bool ok = sut.TrySetProperty(CameraProperty.Focus, double.PositiveInfinity);

        // Assert
        Assert.IsFalse(ok);
        bridge.DidNotReceive().TrySetProperty(Arg.Any<CameraProperty>(), Arg.Any<double>());
    }

    /// <summary>驗證 iOS 擁有橋接時若 TryOpen 失敗，必同時呼叫 Close 與 Dispose 並拋出 InvalidOperationException（反面測試）。</summary>
    [TestMethod]
    public void Given_IosOwnedBridgeOpenFails_When_Constructed_Then_ClosesAndDisposesBridgeAndThrows()
    {
        // Arrange
        var bridge = Substitute.For<IIosCameraNativeBridge>();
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
        Action act = () => _ = new IosAvFoundationCameraSource(bridge, ownsBridge: true, deviceIndex: 0, default);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        bridge.Received(1).Close();
        bridge.Received(1).Dispose();
    }

    /// <summary>驗證 iOS 傳入 null 橋接物件時拋出 ArgumentNullException（反面測試）。</summary>
    [TestMethod]
    public void Given_IosNullBridge_When_Constructed_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IIosCameraNativeBridge nullBridge = null!;

        // Act
        Action act = () => _ = new IosAvFoundationCameraSource(nullBridge, 0);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 iOS 後端目的緩衝區小於需求長度或跨距無效時回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_IosInvalidRowStride_When_TryReadFramePixmapInto_Then_ReturnsFalse()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(4, 1, PixelFormat.Bgra8888, "Back Camera");
        using var sut = new IosAvFoundationCameraSource(bridge, 0);
        byte[] dst = new byte[4 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out PixmapInfo info, PixelFormat.Bgr888, destinationRowBytes: 4);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(default(PixmapInfo), info);
    }

    /// <summary>驗證 iOS 後端重複 Dispose 具備冪等性且釋放後讀取回傳 false（生命週期測試）。</summary>
    [TestMethod]
    public void Given_IosSourceDisposedTwice_When_ReadAttempted_Then_CloseCalledOnceAndReturnsFalse()
    {
        // Arrange
        IIosCameraNativeBridge bridge = CreateOpenIosBridge(2, 1, PixelFormat.Bgra8888, "Back Camera");
        var sut = new IosAvFoundationCameraSource(bridge, 0);
        sut.Dispose();
        sut.Dispose();
        byte[] dst = new byte[2 * 1 * 3];

        // Act
        bool ok = sut.TryReadFramePixmapInto(dst, out _, PixelFormat.Bgr888);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsFalse(sut.IsOpened);
        bridge.Received(1).Close();
    }

    /// <summary>驗證 IosAvFoundationCameraSource.EnumerateDevices 於非 iOS 平台安全回傳空陣列（跨平台測試）。</summary>
    [TestMethod]
    public void Given_NonIosHost_When_IosEnumerateDevices_Then_ReturnsEmptyArray()
    {
        // Arrange
        bool isIos = OperatingSystem.IsIOS();

        // Act
        CameraDeviceInfo[] devices = IosAvFoundationCameraSource.EnumerateDevices();

        // Assert
        if (!isIos)
        {
            Assert.AreEqual(0, devices.Length);
        }
        else
        {
            Assert.IsNotNull(devices);
        }
    }

    /// <summary>驗證非 iOS 主機呼叫預設建構子時拋出 PlatformNotSupportedException（反面測試）。</summary>
    [TestMethod]
    public void Given_NonIosHost_When_DefaultIosConstructorCalled_Then_ThrowsPlatformNotSupportedException()
    {
        // Arrange
        if (OperatingSystem.IsIOS())
        {
            Assert.Inconclusive("Test validates non-iOS host guard.");
        }

        // Act
        Action act = () => _ = new IosAvFoundationCameraSource(0);

        // Assert
        Assert.ThrowsException<PlatformNotSupportedException>(act);
    }

    #endregion

    private static IAndroidCamera2NativeBridge CreateOpenAndroidBridge(
        int width,
        int height,
        string name,
        Func<byte[], byte[], byte[], AndroidYuv420Frame>? frameProvider = null)
    {
        var bridge = Substitute.For<IAndroidCamera2NativeBridge>();
        bridge.TryOpen(
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<double>(),
            out Arg.Any<int>(),
            out Arg.Any<int>(),
            out Arg.Any<double>(),
            out Arg.Any<string>())
            .Returns(ci =>
            {
                ci[4] = width;
                ci[5] = height;
                ci[6] = 30.0;
                ci[7] = name;
                return true;
            });

        if (frameProvider is not null)
        {
            bridge.TryReadFrameYuv420(Arg.Any<byte[]>(), Arg.Any<byte[]>(), Arg.Any<byte[]>(), out Arg.Any<AndroidYuv420Frame>())
                .Returns(ci =>
                {
                    ci[3] = frameProvider((byte[])ci[0], (byte[])ci[1], (byte[])ci[2]);
                    return true;
                });
        }

        return bridge;
    }

    private static IIosCameraNativeBridge CreateOpenIosBridge(int width, int height, PixelFormat format, string name)
    {
        var bridge = Substitute.For<IIosCameraNativeBridge>();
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

    private sealed class ZeroAllocAndroidBridge(int width, int height) : IAndroidCamera2NativeBridge
    {
        public CameraDeviceInfo[] EnumerateDevices() => [];

        public bool TryOpen(
            int deviceIndex,
            int desiredWidth,
            int desiredHeight,
            double desiredFps,
            out int actualWidth,
            out int actualHeight,
            out double actualFps,
            out string deviceName)
        {
            actualWidth = width;
            actualHeight = height;
            actualFps = 30.0;
            deviceName = "ZeroAlloc Android Cam";
            return true;
        }

        public bool TryReadFrameYuv420(byte[] yBuffer, byte[] uBuffer, byte[] vBuffer, out AndroidYuv420Frame frame)
        {
            int yLen = width * height;
            int chromaW = (width + 1) >> 1;
            int chromaH = (height + 1) >> 1;
            int uvLen = chromaW * chromaH;
            yBuffer.AsSpan(0, yLen).Fill(128);
            uBuffer.AsSpan(0, uvLen).Fill(128);
            vBuffer.AsSpan(0, uvLen).Fill(128);
            frame = new AndroidYuv420Frame(
                width,
                height,
                yBuffer,
                width,
                uBuffer,
                chromaW,
                1,
                vBuffer,
                chromaW,
                1,
                yLen,
                uvLen,
                uvLen);
            return true;
        }

        public bool TryGetProperty(CameraProperty property, out double value)
        {
            value = 0.0;
            return false;
        }

        public bool TrySetProperty(CameraProperty property, double value) => false;

        public void Close()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class ZeroAllocIosBridge(int width, int height) : IIosCameraNativeBridge
    {
        public CameraDeviceInfo[] EnumerateDevices() => [];

        public bool TryOpen(
            int deviceIndex,
            int desiredWidth,
            int desiredHeight,
            double desiredFps,
            out int actualWidth,
            out int actualHeight,
            out double actualFps,
            out PixelFormat nativeFormat,
            out string deviceName)
        {
            actualWidth = width;
            actualHeight = height;
            actualFps = 30.0;
            nativeFormat = PixelFormat.Bgra8888;
            deviceName = "ZeroAlloc iOS Cam";
            return true;
        }

        public bool TryReadFrame(byte[] destination, int offset, int length, out int bytesWritten)
        {
            int required = width * height * 4;
            if (required > length)
            {
                bytesWritten = 0;
                return false;
            }

            destination.AsSpan(offset, required).Fill(128);
            bytesWritten = required;
            return true;
        }

        public bool TryGetProperty(CameraProperty property, out double value)
        {
            value = 0.0;
            return false;
        }

        public bool TrySetProperty(CameraProperty property, double value) => false;

        public void Close()
        {
        }

        public void Dispose()
        {
        }
    }
}
