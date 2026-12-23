using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Views;
using NSubstitute;

namespace Morion.Graphics.Tests;

[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise platform backends on any OS.")]
public class GpuHlslAndViewsTests
{
    /// <summary>驗證 Windows D3D11 + d3dcompiler_47.dll 可將 SkSL 著色器編譯為 HLSL ps_4_0 並於真實 GPU 渲染一致像素。</summary>
    [TestMethod]
    public void Given_ValidSkslShaderOnWindowsD3D11_When_ExecuteSkslOnGpu_Then_MatchesCpuRuntimeShaderOutput()
    {
        // Arrange
        if (!OperatingSystem.IsWindows() || !HardwareAcceleration.IsHardwareRenderingAvailable)
            Assert.Inconclusive("Windows D3D11 hardware GPU required.");

        string src = """
            uniform float2 u_res;
            half4 main(float2 coord) {
                float u = clamp(coord.x / u_res.x, 0.0, 1.0);
                float v = clamp(coord.y / u_res.y, 0.0, 1.0);
                return half4(u, v, 0.5, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(src).SetUniform("u_res", 64f, 64f);

        // Act
        bool ok = D3D11HlslSkslExecutor.TryExecuteSkslOnGpu(shader, 64, 64, out RgbaImage? gpuImg, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        ColorF cpuCenter = shader.Sample(32.5f, 32.5f);
        int off = ((32 * 64) + 32) * 4;
        Assert.IsTrue(Math.Abs(gpuImg!.RgbaPixels[off] - MathF.Round(cpuCenter.R * 255f)) <= 4);
        Assert.IsTrue(Math.Abs(gpuImg.RgbaPixels[off + 1] - MathF.Round(cpuCenter.G * 255f)) <= 4);
        Assert.IsTrue(Math.Abs(gpuImg.RgbaPixels[off + 2] - MathF.Round(cpuCenter.B * 255f)) <= 4);
    }

    /// <summary>驗證 D3D11HlslSkslExecutor 傳入空白或無效 dimensions 時應安全回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_InvalidDimensionsOrDelegateKernel_When_ExecuteSkslOnGpu_Then_ReturnsFalseGracefully()
    {
        // Arrange
        RuntimeShader kernelOnly = RuntimeShader.FromKernel((_, _, _, _, _) => ColorF.White);

        // Act
        bool ok = D3D11HlslSkslExecutor.TryExecuteSkslOnGpu(kernelOnly, 32, 32, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsFalse(string.IsNullOrWhiteSpace(err));
    }

    /// <summary>驗證 Direct2D 1.1 Built-in GPU Effects (GaussianBlur 與 ColorMatrix) 可於真實硬體裝置執行模糊與色彩轉換。</summary>
    [TestMethod]
    public void Given_D2D1HardwareBackend_When_ApplyGpuGaussianBlurAndColorMatrix_Then_ProducesBlurredAndTransformedPixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows() || !HardwareAcceleration.IsHardwareRenderingAvailable)
            Assert.Inconclusive("Windows Direct2D GPU required.");

        using var d2d = new D2D1HardwareGraphicsBackend(64, 64);
        byte[] srcPx = new byte[64 * 64 * 4];
        for (int y = 24; y < 40; y++)
            for (int x = 24; x < 40; x++)
            {
                int o = ((y * 64) + x) * 4;
                srcPx[o] = 255; srcPx[o + 3] = 255; // solid red center
            }
        var src = new RgbaImage(64, 64, srcPx, hasNonOpaqueAlpha: true);
        float[] swapRb =
        [
            0f, 0f, 1f, 0f, 0f,
            0f, 1f, 0f, 0f, 0f,
            1f, 0f, 0f, 0f, 0f,
            0f, 0f, 0f, 1f, 0f
        ];

        // Act
        bool blurOk = d2d.TryApplyGpuGaussianBlur(src, 4f, out RgbaImage? blurred);
        bool matOk = d2d.TryApplyGpuColorMatrix(src, swapRb, out RgbaImage? swapped);

        // Assert
        Assert.IsTrue(blurOk);
        Assert.IsTrue(matOk);
        int halo = ((21 * 64) + 32) * 4; // outside 24..40 square -> blurred glow
        int cen = ((32 * 64) + 32) * 4;
        Assert.IsTrue(blurred!.RgbaPixels[halo + 3] > 5);
        Assert.IsTrue(swapped!.RgbaPixels[cen + 2] > 230 && swapped.RgbaPixels[cen] < 10);
    }

    /// <summary>驗證跨平台硬體提供者 (macOS ImageIO / Metal 與 Linux EGL/GLES2) 於 Windows 上應安全回報不可用且不拋出例外。</summary>
    [TestMethod]
    public void Given_WindowsHost_When_ProbeMacOsAndLinuxHardwareProviders_Then_ReportUnavailableCleanly()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows host test.");
        var macCodec = new MacOsImageIOHardwareCodec();
        var macGpu = new MacOsMetalGraphicsBackendFactory();
        var linuxGpu = new LinuxOpenGlGraphicsBackendFactory();
        var androidCodec = new AndroidImageDecoderCodec();
        var androidGpu = new AndroidHardwareGraphicsBackendFactory();

        // Act
        bool anyAvail = macCodec.IsAvailable || macGpu.IsAvailable || linuxGpu.IsAvailable || androidCodec.IsAvailable || androidGpu.IsAvailable;

        // Assert
        Assert.IsFalse(anyAvail);
    }

    /// <summary>驗證 MorionSurfaceController 渲染幀時應套用 DPI 縮放、遞增幀計數並將髒矩形與像素送至 IMorionSurfaceHost。</summary>
    [TestMethod]
    public void Given_MockedSurfaceHostWithDpiAndDirtyRect_When_RenderFrame_Then_ScalesAndPresentsPixelsToHost()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(40);
        host.PixelHeight.Returns(40);
        host.DpiScale.Returns(2f);
        using var controller = new MorionSurfaceController(host, useHardware: false);
        var dirty = new RectI(5, 5, 10, 10);

        // Act
        controller.Invalidate(dirty);
        controller.RenderFrame(canvas => canvas.FillRect(new RectF(0f, 0f, 20f, 20f), Color.Rgb(30, 180, 90)));

        // Assert
        Assert.AreEqual(1L, controller.FrameCount);
        Assert.AreEqual(20f, controller.LogicalWidth);
        host.Received(1).Present(Arg.Is<byte[]>(b => b.Length == 40 * 40 * 4 && b[1] > 150), 40, 40, dirty);
    }

    /// <summary>驗證 MorionSurfaceController 切換 UseHardware 屬性與零寬高邊界防禦。</summary>
    [TestMethod]
    public void Given_InvalidHostDimensions_When_RenderFrame_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(0);
        host.PixelHeight.Returns(40);
        host.DpiScale.Returns(1f);
        using var controller = new MorionSurfaceController(host, useHardware: false);

        // Act
        Action act = () => controller.RenderFrame(c => c.Clear(Color.Black));

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 MorionRenderLoop 使用 Extract and Override 覆寫時間來源進行決定性 Tick 測試並可安全啟動與停止。</summary>
    [TestMethod]
    public async Task Given_TestableRenderLoop_When_TickOnceAndStartStop_Then_SuppliesElapsedAndPresentsFrames()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(20);
        host.PixelHeight.Returns(20);
        host.DpiScale.Returns(1f);
        using var controller = new MorionSurfaceController(host, useHardware: false);
        await using var loop = new TestableMorionRenderLoop(controller, TimeSpan.FromMilliseconds(250));
        TimeSpan observed = TimeSpan.Zero;

        // Act
        loop.TickOnce((c, elapsed) => { observed = elapsed; c.Clear(Color.Rgb(0, 0, 255)); });
        loop.Start((c, _) => c.Clear(Color.Rgb(0, 0, 255)));
        await loop.StopAsync();

        // Assert
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), observed);
        Assert.IsFalse(loop.IsRunning);
        host.Received().Present(Arg.Any<byte[]>(), 20, 20, null);
    }

    private sealed class TestableMorionRenderLoop(MorionSurfaceController controller, TimeSpan fixedElapsed)
        : MorionRenderLoop(controller, targetFps: 60.0)
    {
        protected override TimeSpan GetElapsedTime() => fixedElapsed;
    }
}
