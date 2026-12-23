using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// <see cref="LinuxVulkanGraphicsBackend"/> 真實 Vulkan 1.0 離屏 2D 管線測試（於 Linux + <c>libvulkan.so.1</c> 執行；無裝置時回報 Inconclusive）。
/// 涵蓋快速傳輸路徑、SPIR-V SDF 圖形管線（半透明／圓角矩形／橢圓／描邊／線段三種端點／線性與放射漸層／縮放透明翻轉貼圖）、
/// 軟體疊加合成（文字／SVG 路徑 + Scissor）、整幀軟體回退（SaveLayer / PushClipPath / 非軸對齊剪裁）、跨幀保留、Resize、Dispose 與路由分類。
/// </summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise platform backends on any OS.")]
public sealed class LinuxVulkanBackendTests
{
    private static readonly Color Blue = new(0, 0, 255, 255);
    private static readonly Color Red = new(255, 0, 0, 255);
    private static readonly Color Green = new(0, 200, 40, 255);

    private static LinuxVulkanGraphicsBackend CreateBackendOrInconclusive(int width, int height)
    {
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime())
        {
            Assert.Inconclusive("Linux Vulkan 後端僅能於桌面 Linux 執行。");
        }

        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(LinuxVulkanGraphicsBackend.VulkanLib, out _))
        {
            Assert.Inconclusive("找不到 libvulkan.so.1 載入器。");
        }

        try
        {
            return new LinuxVulkanGraphicsBackend(width, height);
        }
        catch (InvalidOperationException ex) when (IsMissingVulkanDeviceError(ex.Message))
        {
            Assert.Inconclusive("沒有可用的 Vulkan 裝置：" + ex.Message);
            throw;
        }
    }

    private static bool IsMissingVulkanDeviceError(string message) =>
        message.Contains("No Vulkan physical device", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("vkCreateInstance", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("vkEnumeratePhysicalDevices", StringComparison.OrdinalIgnoreCase);

    private static byte[] Snapshot(IGraphicsBackend backend)
    {
        byte[] data = new byte[backend.Width * backend.Height * 4];
        Assert.IsTrue(backend.TryCopyRgba(data), "TryCopyRgba 應成功。");
        return data;
    }

    private static Color PixelAt(byte[] rgba, int width, int x, int y)
    {
        int o = ((y * width) + x) * 4;
        return new Color(rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    private static void AssertSameAsSoftware(LinuxVulkanGraphicsBackend vulkan, SoftwareGraphicsBackend software)
    {
        Assert.AreEqual(software.Width, vulkan.Width);
        Assert.AreEqual(software.Height, vulkan.Height);
        byte[] expected = Snapshot(software);
        byte[] actual = Snapshot(vulkan);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                int px = i / 4;
                Assert.Fail($"像素 ({px % vulkan.Width},{px / vulkan.Width}) 通道 {i % 4} 與軟體後端不同：expected={expected[i]} actual={actual[i]}");
            }
        }
    }

    private static void AssertVisualParity(LinuxVulkanGraphicsBackend vulkan, SoftwareGraphicsBackend software, double maxMeanDiff = 2.0, int maxChannelDiff = 160)
    {
        Assert.AreEqual(software.Width, vulkan.Width);
        Assert.AreEqual(software.Height, vulkan.Height);
        byte[] expected = Snapshot(software);
        byte[] actual = Snapshot(vulkan);
        double sumDiff = 0;
        int worst = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            sumDiff += d;
            if (d > worst) worst = d;
        }
        double mean = sumDiff / Math.Max(1, expected.Length);
        Assert.IsTrue(mean <= maxMeanDiff, $"平均通道誤差過大：mean={mean:F3} (maxAllowed={maxMeanDiff}) worst={worst}");
        Assert.IsTrue(worst <= maxChannelDiff, $"最大單通道誤差過大：worst={worst} (maxAllowed={maxChannelDiff}) mean={mean:F3}");
    }

    private static CommandBuffer BuildBlueRedFrame()
    {
        var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Blue);
            canvas.FillRect(new RectF(8f, 8f, 16f, 16f), Red);
        }
        return buffer;
    }

    private static RgbaImage CreatePatternImage(int width, int height, bool opaque)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            pixels[i * 4] = (byte)((i * 5) & 255);
            pixels[(i * 4) + 1] = (byte)((255 - (i * 3)) & 255);
            pixels[(i * 4) + 2] = (byte)((i * 7) & 255);
            pixels[(i * 4) + 3] = opaque ? (byte)255 : (byte)(100 + (i % 156));
        }
        return new RgbaImage(width, height, pixels, hasNonOpaqueAlpha: !opaque);
    }

    /// <summary>驗證 Clear + 像素對齊不透明 FillRect 完全於 Vulkan 執行，逐像素精確且 UsedGpu 誠實等於 IsHardwareDevice。</summary>
    [TestMethod]
    public void Given_ClearAndAlignedOpaqueFillRect_When_Submit_Then_PixelsExactAndRanOnVulkan()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using CommandBuffer buffer = BuildBlueRedFrame();

        // Act
        backend.Submit(buffer);
        byte[] rgba = Snapshot(backend);

        // Assert
        Assert.IsFalse(string.IsNullOrWhiteSpace(backend.PhysicalDeviceName));
        StringAssert.Contains(backend.BackendName, backend.PhysicalDeviceName);
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan, "整幀皆為原生指令，應於 Vulkan 執行。");
        Assert.AreEqual(backend.IsHardwareDevice, backend.LastStats.UsedGpu);
        Assert.AreEqual(Red, PixelAt(rgba, 64, 8, 8));
        Assert.AreEqual(Red, PixelAt(rgba, 64, 23, 23));
        Assert.AreEqual(Blue, PixelAt(rgba, 64, 24, 24));
        Assert.AreEqual(Blue, PixelAt(rgba, 64, 0, 0));
    }

    /// <summary>驗證原生 Vulkan 快速路徑結果與純軟體後端逐位元組相同。</summary>
    [TestMethod]
    public void Given_NativeFrame_When_Submit_Then_PixelsEqualSoftwareBackend()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 48);
        using var software = new SoftwareGraphicsBackend(64, 48);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(new Color(10, 20, 30, 255));
            canvas.FillRect(new RectF(0f, 0f, 20f, 20f), Red);
            canvas.FillRect(new RectF(10f, 10f, 30f, 30f), Green);
            canvas.FillRect(new RectF(60f, 40f, 20f, 20f), Blue);
            canvas.FillRect(new RectF(-5f, 5f, 8f, 3f), Color.White);
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertSameAsSoftware(backend, software);
    }

    /// <summary>驗證軸對齊裁剪與平移／縮放變換下的原生 FillRect 與軟體後端一致。</summary>
    [TestMethod]
    public void Given_ClipAndTransformStacks_When_Submit_Then_NativeAndEqualsSoftware()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            using (canvas.Clip(new RectF(10f, 10f, 20f, 20f)))
            using (canvas.Translate(4f, 4f))
            {
                canvas.FillRect(new RectF(0f, 0f, 40f, 40f), Green);
                using (canvas.Scale(2f, 2f))
                using (canvas.Opacity(1f))
                {
                    canvas.FillRect(new RectF(5f, 5f, 4f, 4f), Red);
                }
            }
            canvas.FillRect(new RectF(50f, 50f, 4f, 4f), Blue);
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertSameAsSoftware(backend, software);
    }

    /// <summary>驗證 1:1 不透明 DrawImage 走 Vulkan 快速拷貝並與軟體一致。</summary>
    [TestMethod]
    public void Given_OneToOneOpaqueImage_When_Submit_Then_NativeAndEqualsSoftware()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(40, 40);
        using var software = new SoftwareGraphicsBackend(40, 40);
        RgbaImage image = CreatePatternImage(8, 6, opaque: true);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.White);
            canvas.DrawImage(image, new RectF(5f, 7f, 8f, 6f));
            canvas.DrawImage(image, new RectF(36f, 36f, 8f, 6f));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertSameAsSoftware(backend, software);
    }

    /// <summary>驗證半透明 FillRect 直接由 Vulkan 圖形管線混合渲染，結果與軟體視覺一致且 UsedGpu 誠實等於 IsHardwareDevice。</summary>
    [TestMethod]
    public void Given_TranslucentFill_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Blue);
            canvas.FillRect(new RectF(8f, 8f, 16f, 16f), Red);
            canvas.FillRect(new RectF(16f, 16f, 20f, 20f), new Color(0, 255, 0, 128));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan, "半透明矩形應由 Vulkan SDF 圖形管線直接渲染。");
        Assert.AreEqual(backend.IsHardwareDevice, backend.LastStats.UsedGpu);
        AssertVisualParity(backend, software, maxMeanDiff: 1.0, maxChannelDiff: 4);
    }

    /// <summary>驗證圓角矩形、非對齊邊緣與旋轉矩形直接由 Vulkan 圖形管線光柵化並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_RoundedAndRotatedOps_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(80, 60);
        using var software = new SoftwareGraphicsBackend(80, 60);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(new Color(240, 240, 250, 255));
            canvas.FillRoundRect(new RectF(6f, 6f, 40f, 30f), 8f, Red);
            canvas.FillRect(new RectF(10.5f, 40.25f, 20f, 10f), Green);
            using (canvas.RotateDegrees(20f, 60f, 30f))
            {
                canvas.FillRect(new RectF(50f, 20f, 15f, 15f), Blue);
            }
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan, "圓角／非對齊／旋轉矩形應由 Vulkan SDF 圖形管線直接渲染。");
        Assert.AreEqual(backend.IsHardwareDevice, backend.LastStats.UsedGpu);
        AssertVisualParity(backend, software, maxMeanDiff: 2.0, maxChannelDiff: 160);
    }

    /// <summary>驗證 StrokeRect 與 StrokeRoundRect 由 Vulkan 圖形管線描邊並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_RectAndRoundRectStrokes_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(80, 64);
        using var software = new SoftwareGraphicsBackend(80, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.StrokeRect(new RectF(6f, 6f, 28f, 24f), new Stroke(Red, 3f));
            canvas.StrokeRoundRect(new RectF(40f, 10f, 32f, 40f), 8f, new Stroke(Green, 4f));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.5, maxChannelDiff: 160);
    }

    /// <summary>驗證 FillEllipse 與 StrokeEllipse 由 Vulkan 圖形管線渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_EllipseFillAndStroke_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(80, 64);
        using var software = new SoftwareGraphicsBackend(80, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(new Color(20, 24, 32, 255));
            canvas.FillEllipse(new RectF(6f, 8f, 30f, 44f), Blue);
            canvas.StrokeEllipse(new RectF(42f, 12f, 32f, 36f), new Stroke(Color.White, 3f));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.5, maxChannelDiff: 160);
    }

    /// <summary>驗證 DrawLine（Butt 端點）由 Vulkan 圖形管線渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_LineWithButtCap_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 48);
        using var software = new SoftwareGraphicsBackend(64, 48);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.DrawLine(new PointF(8f, 10f), new PointF(56f, 38f), new Stroke(Red, 5f, StrokeCap.Butt));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.0, maxChannelDiff: 160);
    }

    /// <summary>驗證 DrawLine（Round 端點）由 Vulkan 圖形管線渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_LineWithRoundCap_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 48);
        using var software = new SoftwareGraphicsBackend(64, 48);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.DrawLine(new PointF(10f, 12f), new PointF(54f, 36f), new Stroke(Green, 6f, StrokeCap.Round));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.0, maxChannelDiff: 160);
    }

    /// <summary>驗證 DrawLine（Square 端點）由 Vulkan 圖形管線渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_LineWithSquareCap_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 48);
        using var software = new SoftwareGraphicsBackend(64, 48);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.DrawLine(new PointF(12f, 24f), new PointF(52f, 24f), new Stroke(Blue, 8f, StrokeCap.Square));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 1.5, maxChannelDiff: 80);
    }

    /// <summary>驗證 FillLinearGradient（≤ 16 色標）由 Vulkan 圖形管線渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_LinearGradientWithinLimit_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(80, 64);
        using var software = new SoftwareGraphicsBackend(80, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.FillLinearGradient(
                new RectF(4f, 4f, 72f, 56f),
                35f,
                8f,
                new GradientStop(0f, Red),
                new GradientStop(0.5f, Green),
                new GradientStop(1f, Blue));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.5, maxChannelDiff: 60);
    }

    /// <summary>驗證 FillRadialGradient（≤ 16 色標）由 Vulkan 圖形管線直接渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_RadialGradientWithinLimit_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(80, 64);
        using var software = new SoftwareGraphicsBackend(80, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            canvas.FillRadialGradient(
                new RectF(4f, 4f, 72f, 56f),
                new PointF(0.4f, 0.5f),
                0.65f,
                10f,
                new GradientStop(0f, Color.White),
                new GradientStop(0.5f, Red),
                new GradientStop(1f, Blue));
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan, "放射漸層（≤ 16 色標）應由 Vulkan 圖形管線直接渲染。");
        AssertVisualParity(backend, software, maxMeanDiff: 3.0, maxChannelDiff: 80);
    }

    /// <summary>驗證縮放、半透明與翻轉 DrawImage 由 Vulkan 圖形管線取樣渲染並與軟體視覺一致。</summary>
    [TestMethod]
    public void Given_ScaledAlphaFlippedImage_When_Submit_Then_RenderedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        RgbaImage image = CreatePatternImage(16, 12, opaque: false);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(new Color(40, 50, 60, 255));
            canvas.DrawImage(image, new RectF(8f, 10f, 40f, 32f), opacity: 0.75f, flipHorizontal: true);
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 4.0, maxChannelDiff: 80);
    }

    /// <summary>驗證文字與 SVG 路徑經透明軟體疊加層合成至 Vulkan 且受 Scissor 裁切。</summary>
    [TestMethod]
    public void Given_TextAndSvgOverlayWithScissor_When_Submit_Then_CompositedOnVulkanWithVisualParity()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(96, 64);
        using var software = new SoftwareGraphicsBackend(96, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(new Color(16, 20, 28, 255));
            using (canvas.Clip(new RectF(8f, 6f, 80f, 50f)))
            {
                canvas.DrawText("VK", new PointF(12f, 10f), new TextStyle("sans-serif", 20f, Color.White));
                canvas.DrawSvgPath("M0,0 L20,0 L10,20 Z", new RectF(50f, 18f, 24f, 24f), 20f, 20f, Red);
            }
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 3.0, maxChannelDiff: 180);
    }

    /// <summary>驗證 SaveLayer 觸發整幀軟體回退並與軟體後端逐像素相同，UsedGpu 為 false。</summary>
    [TestMethod]
    public void Given_SaveLayer_When_Submit_Then_FullSoftwareFallbackEqualsSoftware()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Blue);
            using (canvas.SaveLayer(new RectF(0f, 0f, 64f, 64f), new LayerPaint { Opacity = 0.5f }))
            {
                canvas.FillRect(new RectF(10f, 10f, 30f, 30f), Red);
            }
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsFalse(backend.LastFrameRenderedOnVulkan, "SaveLayer 必須整幀回退軟體。");
        Assert.IsFalse(backend.LastStats.UsedGpu);
        AssertVisualParity(backend, software, maxMeanDiff: 1.0, maxChannelDiff: 3);
    }

    /// <summary>驗證 PushClipPath 觸發整幀軟體回退並與軟體後端一致。</summary>
    [TestMethod]
    public void Given_PushClipPath_When_Submit_Then_FullSoftwareFallbackEqualsSoftware()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        var path = new VectorPath();
        path.MoveTo(new PointF(32f, 8f));
        path.LineTo(new PointF(56f, 52f));
        path.LineTo(new PointF(8f, 52f));
        path.Close();
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Clear(Color.Black);
            using (canvas.ClipPath(path))
            {
                canvas.FillRect(new RectF(0f, 0f, 64f, 64f), Green);
            }
        }

        // Act
        backend.Submit(buffer);
        software.Submit(buffer);

        // Assert
        Assert.IsFalse(backend.LastFrameRenderedOnVulkan, "PushClipPath 必須整幀回退軟體。");
        Assert.IsFalse(backend.LastStats.UsedGpu);
        AssertSameAsSoftware(backend, software);
    }

    /// <summary>驗證跨幀保留：先原生幀再不以 Clear 開頭的 Vulkan 管線繪圖，與連續兩幀軟體結果一致。</summary>
    [TestMethod]
    public void Given_NativeFrameThenVulkanPipelineWithoutClear_When_Submit_Then_PersistentFramebufferMatches()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using var software = new SoftwareGraphicsBackend(64, 64);
        using CommandBuffer first = BuildBlueRedFrame();
        using var second = new CommandBuffer();
        using (var canvas = new FrameCanvas(second))
        {
            canvas.FillRoundRect(new RectF(4f, 4f, 40f, 40f), 10f, new Color(255, 255, 0, 160));
        }

        // Act
        backend.Submit(first);
        software.Submit(first);
        backend.Submit(second);
        software.Submit(second);

        // Assert
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 1.5, maxChannelDiff: 60);
    }

    /// <summary>驗證跨幀保留：先 Vulkan 半透明底圖，再不含 Clear 的 SaveLayer 回退幀，底圖仍正確還原。</summary>
    [TestMethod]
    public void Given_TranslucentBaseFrameThenSaveLayerFallback_When_Submit_Then_MatchesSoftware()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(48, 48);
        using var software = new SoftwareGraphicsBackend(48, 48);
        using var first = new CommandBuffer();
        using (var canvas = new FrameCanvas(first))
        {
            canvas.Clear(new Color(200, 50, 50, 90));
            canvas.FillRect(new RectF(4f, 4f, 10f, 10f), Green);
        }
        using var second = new CommandBuffer();
        using (var canvas = new FrameCanvas(second))
        {
            using (canvas.SaveLayer(paint: new LayerPaint { Opacity = 0.7f }))
            {
                canvas.FillRoundRect(new RectF(2f, 2f, 40f, 30f), 6f, new Color(0, 0, 255, 200));
            }
        }

        // Act
        backend.Submit(first);
        software.Submit(first);
        backend.Submit(second);
        software.Submit(second);

        // Assert
        Assert.IsFalse(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 2.0, maxChannelDiff: 8);
    }

    /// <summary>驗證 Resize 後重新配置離屏影像與 Framebuffer，原生與管線繪製皆正確。</summary>
    [TestMethod]
    public void Given_Resize_When_RedrawNativeAndPipeline_Then_SizeAndPixelsCorrect()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(32, 32);
        using var software = new SoftwareGraphicsBackend(32, 32);
        using CommandBuffer small = BuildBlueRedFrame();
        backend.Submit(small);
        software.Submit(small);

        // Act
        backend.Resize(50, 40);
        software.Resize(50, 40);
        using var native = new CommandBuffer();
        using (var canvas = new FrameCanvas(native))
        {
            canvas.Clear(Green);
            canvas.FillRect(new RectF(40f, 30f, 10f, 10f), Red);
        }
        backend.Submit(native);
        software.Submit(native);
        using var overlay = new CommandBuffer();
        using (var canvas = new FrameCanvas(overlay))
        {
            canvas.FillRoundRect(new RectF(5f, 5f, 20f, 20f), 5f, new Color(255, 255, 255, 128));
        }
        backend.Submit(overlay);
        software.Submit(overlay);

        // Assert
        Assert.AreEqual(50, backend.Width);
        Assert.AreEqual(40, backend.Height);
        Assert.IsTrue(backend.LastFrameRenderedOnVulkan);
        AssertVisualParity(backend, software, maxMeanDiff: 1.5, maxChannelDiff: 40);
    }

    /// <summary>驗證 PNG 編碼自 Vulkan 回讀的畫面，且重複 TryCopyRgba 使用快取結果一致。</summary>
    [TestMethod]
    public void Given_RenderedFrame_When_EncodePngAndCopyTwice_Then_ValidPngAndStableReadback()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(64, 64);
        using CommandBuffer buffer = BuildBlueRedFrame();
        backend.Submit(buffer);
        var writer = new System.Buffers.ArrayBufferWriter<byte>();

        // Act
        backend.EncodePng(writer);
        byte[] a = Snapshot(backend);
        byte[] b = Snapshot(backend);

        // Assert
        Assert.IsTrue(PngCodec.IsPng(writer.WrittenSpan));
        CollectionAssert.AreEqual(a, b);
        Assert.IsTrue(PngCodec.TryDecode(writer.WrittenSpan, out RgbaImage? decoded, out _));
        Assert.AreEqual(64, decoded!.Width);
        Assert.AreEqual(Red, PixelAt(decoded.RgbaPixels, 64, 10, 10));
    }

    /// <summary>驗證 TryCopyRgba 目的緩衝區過小時回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallDestination_When_TryCopyRgba_Then_ReturnsFalse()
    {
        // Arrange
        using LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(16, 16);
        byte[] small = new byte[10];

        // Act
        bool ok = backend.TryCopyRgba(small);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 Dispose 可重複呼叫，之後 Submit 會拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_Backend_When_DisposedTwice_Then_SafeAndSubmitThrows()
    {
        // Arrange
        LinuxVulkanGraphicsBackend backend = CreateBackendOrInconclusive(16, 16);
        using CommandBuffer buffer = BuildBlueRedFrame();
        backend.Submit(buffer);
        backend.Dispose();
        backend.Dispose();

        // Act
        Action act = () => backend.Submit(buffer);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證工廠於具備 Vulkan 裝置的 Linux 上可建立真實後端。</summary>
    [TestMethod]
    public void Given_LinuxWithVulkan_When_FactoryTryCreateBackend_Then_ReturnsVulkanBackend()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("僅限桌面 Linux。");
        var factory = new LinuxVulkanGraphicsBackendFactory();
        if (!factory.IsAvailable) Assert.Inconclusive("沒有 Vulkan 裝置。");

        // Act
        bool created = factory.TryCreateBackend(16, 16, out IGraphicsBackend? backend);

        // Assert
        using (backend)
        {
            Assert.IsTrue(created);
            Assert.IsInstanceOfType<LinuxVulkanGraphicsBackend>(backend);
        }
    }

    /// <summary>驗證路由：FillRadialGradient（≤ 16 色標）應判定為 Gpu 路徑。</summary>
    [TestMethod]
    public void Given_RadialGradient16Stops_When_Route_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRadialGradient, DataLength = 16 };

        // Act
        LinuxVulkanOpRoute route = LinuxVulkanOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(LinuxVulkanOpRoute.Gpu, route);
    }

    /// <summary>驗證路由：FillRadialGradient（17 色標）超過上限應判定為 Overlay 路徑。</summary>
    [TestMethod]
    public void Given_RadialGradient17Stops_When_Route_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRadialGradient, DataLength = 17 };

        // Act
        LinuxVulkanOpRoute route = LinuxVulkanOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(LinuxVulkanOpRoute.Overlay, route);
    }

    /// <summary>驗證路由：虛線 StrokeRect 應判定為 Overlay 路徑。</summary>
    [TestMethod]
    public void Given_DashedStrokeRect_When_Route_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeRect, FlagA = true };

        // Act
        LinuxVulkanOpRoute route = LinuxVulkanOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(LinuxVulkanOpRoute.Overlay, route);
    }

    /// <summary>驗證路由：SaveLayer 應判定為 Unsupported 路徑。</summary>
    [TestMethod]
    public void Given_SaveLayer_When_Route_Then_ReturnsUnsupported()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.SaveLayer };

        // Act
        LinuxVulkanOpRoute route = LinuxVulkanOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(LinuxVulkanOpRoute.Unsupported, route);
    }

    /// <summary>驗證路由：非軸對齊變換下的 PushClip 需整幀軟體回退。</summary>
    [TestMethod]
    public void Given_RotatedPushClip_When_RequiresFullSoftwareFrame_Then_ReturnsTrue()
    {
        // Arrange
        using var buffer = new CommandBuffer();
        using (var canvas = new FrameCanvas(buffer))
        {
            using (canvas.RotateDegrees(15f))
            using (canvas.Clip(new RectF(0f, 0f, 20f, 20f)))
            {
                canvas.FillRect(new RectF(0f, 0f, 10f, 10f), Red);
            }
        }

        // Act
        bool fallback = LinuxVulkanOpRouting.RequiresFullSoftwareFrame(buffer);

        // Assert
        Assert.IsTrue(fallback);
    }

    /// <summary>驗證內嵌 Vulkan 頂點與片段 SPIR-V 1.0 位元組碼之標頭、界限、標籤與結構化控制流（所有條件分支皆具對應 OpLoopMerge / OpSelectionMerge）。</summary>
    [TestMethod]
    public void Given_EmbeddedVulkanSpirvShaders_When_ValidatingStructuredControlFlow_Then_AllBranchesHaveValidMergesAndLabels()
    {
        // Arrange
        uint[][] shaders = [LinuxVulkanSpirvShaders.VertexSpirv, LinuxVulkanSpirvShaders.FragmentSpirv];

        // Act
        var violations = new List<string>();
        foreach (uint[] words in shaders)
        {
            ValidateSpirvModule(words, violations);
        }

        // Assert
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations));
    }

    private static void ValidateSpirvModule(uint[] words, List<string> violations)
    {
        if (words.Length < 5 || words[0] != 0x07230203u || words[1] != 0x00010000u)
        {
            violations.Add("SPIR-V header magic or version invalid.");
            return;
        }

        uint bound = words[3];
        var labels = new HashSet<uint>();
        var instructions = new List<(int Index, ushort Op, int WordCount)>();
        int pos = 5;
        while (pos < words.Length)
        {
            int wc = (int)(words[pos] >> 16);
            ushort op = (ushort)(words[pos] & 0xFFFFu);
            if (wc <= 0 || pos + wc > words.Length)
            {
                violations.Add($"Malformed SPIR-V instruction at word {pos}: wc={wc}.");
                return;
            }
            instructions.Add((pos, op, wc));
            if (op == 248 && wc == 2) // OpLabel
            {
                uint id = words[pos + 1];
                if (id == 0 || id >= bound) violations.Add($"Label ID %{id:X} out of bound {bound}.");
                if (!labels.Add(id)) violations.Add($"Duplicate OpLabel %{id:X}.");
            }
            pos += wc;
        }

        var mergeTargets = new HashSet<uint>();
        ushort prevOp = 0;
        for (int i = 0; i < instructions.Count; i++)
        {
            (int idx, ushort op, int wc) = instructions[i];
            if (op == 248) // OpLabel
            {
                prevOp = 0;
                continue;
            }
            if (op == 246 && wc >= 4) // OpLoopMerge
            {
                uint merge = words[idx + 1];
                uint cont = words[idx + 2];
                if (!labels.Contains(merge)) violations.Add($"OpLoopMerge merge %{merge:X} undefined.");
                if (!labels.Contains(cont)) violations.Add($"OpLoopMerge continue %{cont:X} undefined.");
                if (!mergeTargets.Add(merge)) violations.Add($"Duplicate merge block %{merge:X}.");
            }
            else if (op == 247 && wc >= 3) // OpSelectionMerge
            {
                uint merge = words[idx + 1];
                if (!labels.Contains(merge)) violations.Add($"OpSelectionMerge merge %{merge:X} undefined.");
                if (!mergeTargets.Add(merge)) violations.Add($"Duplicate merge block %{merge:X}.");
            }
            else if (op == 250 && wc >= 4) // OpBranchConditional
            {
                uint trueLbl = words[idx + 2];
                uint falseLbl = words[idx + 3];
                if (prevOp != 246 && prevOp != 247)
                    violations.Add($"OpBranchConditional at word {idx} missing preceding OpLoopMerge/OpSelectionMerge.");
                if (!labels.Contains(trueLbl) || !labels.Contains(falseLbl))
                    violations.Add($"OpBranchConditional at word {idx} targets undefined label.");
            }
            else if (op == 249 && wc >= 2) // OpBranch
            {
                uint target = words[idx + 1];
                if (!labels.Contains(target)) violations.Add($"OpBranch at word {idx} targets undefined label %{target:X}.");
            }
            else if (op == 251 && wc >= 3 && prevOp != 247) // OpSwitch
            {
                violations.Add($"OpSwitch at word {idx} missing preceding OpSelectionMerge.");
            }
            prevOp = op;
        }
    }
}
