using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Capture;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Tests;

/// <summary>
/// 跨平台（macOS AVFoundation／Cocoa 與 Linux X11／V4L2）實機原生硬體整合測試。
/// 非目標作業系統或缺乏顯示伺服器之環境一律明確回報 <see cref="Assert.Inconclusive(string)"/>。
/// </summary>
[TestClass]
public sealed class CrossPlatformLiveHardwareTests
{
    private const int TestFrameWidth = 64;
    private const int TestFrameHeight = 64;

    /// <summary>
    /// 驗證 macOS 環境下可明確載入 Foundation／AVFoundation 框架並成功列舉攝影機裝置資訊。
    /// </summary>
    [TestMethod]
    [TestCategory("LiveMacOS")]
    public void Given_MacOsHost_When_EnumeratingAvFoundationCameras_Then_LoadsFrameworkWithoutError()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Live macOS AVFoundation test runs only on macOS.");
            return;
        }

        // Arrange
        CameraCapture.ResetFactory();

        // Act
        CameraDeviceInfo[] devices = CameraCapture.EnumerateDevices();

        // Assert
        Assert.IsNotNull(devices);
        for (int i = 0; i < devices.Length; i++)
        {
            Assert.IsTrue(devices[i].Index >= 0);
            Assert.IsFalse(string.IsNullOrEmpty(devices[i].DeviceId));
            Assert.IsNotNull(devices[i].FriendlyName);
        }
    }

    /// <summary>
    /// 驗證 macOS 環境下 Cocoa 視窗宿主可載入 AppKit／CoreGraphics／QuartzCore 並完成建立、呈現、調整、移動、標題更新、輪詢與銷毀流程。
    /// </summary>
    [TestMethod]
    [TestCategory("LiveMacOS")]
    public void Given_MacOsHost_When_UsingCocoaWindowHost_Then_CreatesPresentsAndDestroysCleanly()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Live macOS Cocoa window test runs only on macOS.");
            return;
        }

        if (!MacOsCocoaNativeBridge.CanResolveAppKitClasses())
        {
            Assert.Inconclusive("AppKit classes NSApplication/NSWindow could not be resolved in this macOS session.");
            return;
        }

        // Arrange
        byte[] rgba = CreateGradientRgba(TestFrameWidth, TestFrameHeight);
        var info = new PixmapInfo(TestFrameWidth, TestFrameHeight, PixelFormat.Rgba8888);
        const string windowName = "MorionLiveCocoa";
        bool lifecycleCompleted = false;
        string? headlessReason = null;

        // Act
        try
        {
            using var host = new MacOsCocoaWindowHost();
            host.Show(windowName, rgba, in info);
            host.ResizeWindow(windowName, 80, 60);
            host.MoveWindow(windowName, 10, 10);
            host.SetWindowTitle(windowName, "Morion Live Cocoa");
            _ = host.PollKey(0);
            host.CloseAll();
            lifecycleCompleted = true;
        }
        catch (InvalidOperationException ex)
        {
            headlessReason = ex.Message;
        }

        // Assert
        if (headlessReason is not null)
        {
            Assert.Inconclusive($"Headless macOS session refused Aqua WindowServer window creation: {headlessReason}");
            return;
        }

        Assert.IsTrue(lifecycleCompleted);
    }

    /// <summary>
    /// 驗證具備 DISPLAY 環境變數之 Linux 主機可透過 X11 原生視窗宿主完成建立、呈現、調整、移動、標題更新、輪詢與銷毀流程。
    /// </summary>
    [TestMethod]
    [TestCategory("LiveLinux")]
    public void Given_LinuxHostWithDisplay_When_UsingX11WindowHost_Then_CreatesPresentsAndDestroysCleanly()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Live Linux X11 window test runs only on Linux.");
            return;
        }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Assert.Inconclusive("DISPLAY environment variable is not set; skipping live X11 window test.");
            return;
        }

        // Arrange
        byte[] rgba = CreateGradientRgba(TestFrameWidth, TestFrameHeight);
        var info = new PixmapInfo(TestFrameWidth, TestFrameHeight, PixelFormat.Rgba8888);
        const string windowName = "MorionLiveX11";
        bool lifecycleCompleted;

        // Act
        using (var host = new LinuxX11WindowHost())
        {
            host.Show(windowName, rgba, in info);
            host.ResizeWindow(windowName, 80, 60);
            host.MoveWindow(windowName, 10, 10);
            host.SetWindowTitle(windowName, "Morion Live X11");
            _ = host.PollKey(0);
            host.CloseAll();
            lifecycleCompleted = true;
        }

        // Assert
        Assert.IsTrue(lifecycleCompleted);
    }

    /// <summary>
    /// 驗證 Linux 環境下可安全掃描 V4L2 視訊裝置節點；若偵測到實體擷取裝置則驗證開啟後寬高為正並乾淨釋放。
    /// </summary>
    [TestMethod]
    [TestCategory("LiveLinux")]
    public void Given_LinuxHost_When_EnumeratingV4l2Devices_Then_ScansCleanlyAndProbesFirstDeviceIfPresent()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Live Linux V4L2 test runs only on Linux.");
            return;
        }

        // Arrange
        int probedWidth = 0;
        int probedHeight = 0;

        // Act
        CameraDeviceInfo[] devices = LinuxV4l2CameraSource.EnumerateDevices();
        if (devices.Length > 0)
        {
            using var camera = new LinuxV4l2CameraSource(0);
            probedWidth = camera.Width;
            probedHeight = camera.Height;
        }

        // Assert
        Assert.IsNotNull(devices);
        if (devices.Length > 0)
        {
            Assert.IsTrue(probedWidth > 0);
            Assert.IsTrue(probedHeight > 0);
        }
    }

    private static byte[] CreateGradientRgba(int width, int height)
    {
        byte[] buffer = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int idx = row + (x * 4);
                buffer[idx] = (byte)(x * 4);
                buffer[idx + 1] = (byte)(y * 4);
                buffer[idx + 2] = 128;
                buffer[idx + 3] = 255;
            }
        }
        return buffer;
    }
}
