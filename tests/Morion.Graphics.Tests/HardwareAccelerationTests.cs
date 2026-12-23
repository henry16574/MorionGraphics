using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using NSubstitute;

namespace Morion.Graphics.Tests;

[TestClass]
[DoNotParallelize]
public sealed class HardwareAccelerationTests
{
    private static RgbaImage CreateSampleImage(int w = 32, int h = 32)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                rgba[i] = (byte)(x * 8);
                rgba[i + 1] = (byte)(y * 8);
                rgba[i + 2] = 180;
                rgba[i + 3] = 255;
            }
        }
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
    }

    [TestInitialize]
    public void Setup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;
        HardwareAcceleration.EnableHardwareRendering = true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareCodecs = true;
        HardwareAcceleration.EnableHardwareRendering = true;
    }

    /// <summary>
    /// 測試在 Auto 模式下開啟全域硬體編解碼開關時，ShouldUseHardwareCodec 應回傳 true
    /// </summary>
    [TestMethod]
    public void Given_AutoModeAndGlobalEnabled_When_ShouldUseHardwareCodec_Then_ReturnsTrue()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = true;

        // Act
        bool useHw = HardwareAcceleration.ShouldUseHardwareCodec(HardwareCodecMode.Auto);

        // Assert
        Assert.IsTrue(useHw);
    }

    /// <summary>
    /// 測試在 Auto 模式下關閉全域硬體編解碼開關時，ShouldUseHardwareCodec 應回傳 false
    /// </summary>
    [TestMethod]
    public void Given_AutoModeAndGlobalDisabled_When_ShouldUseHardwareCodec_Then_ReturnsFalse()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = false;

        // Act
        bool useHw = HardwareAcceleration.ShouldUseHardwareCodec(HardwareCodecMode.Auto);

        // Assert
        Assert.IsFalse(useHw);
    }

    /// <summary>
    /// 測試 PreferHardware 模式即使關閉全域開關時仍應優先使用硬體（Switch 分支 2）
    /// </summary>
    [TestMethod]
    public void Given_PreferHardwareModeAndGlobalDisabled_When_ShouldUseHardwareCodec_Then_ReturnsTrue()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = false;

        // Act
        bool useHw = HardwareAcceleration.ShouldUseHardwareCodec(HardwareCodecMode.PreferHardware);

        // Assert
        Assert.IsTrue(useHw);
    }

    /// <summary>
    /// 測試 SoftwareOnly 模式即使開啟全域硬體開關仍應強制使用純軟體（Switch 分支 3）
    /// </summary>
    [TestMethod]
    public void Given_SoftwareOnlyModeAndGlobalEnabled_When_ShouldUseHardwareCodec_Then_ReturnsFalse()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = true;

        // Act
        bool useHw = HardwareAcceleration.ShouldUseHardwareCodec(HardwareCodecMode.SoftwareOnly);

        // Assert
        Assert.IsFalse(useHw);
    }

    /// <summary>
    /// 測試 HardwareOnly 模式應強制回傳使用硬體（Switch 分支 4）
    /// </summary>
    [TestMethod]
    public void Given_HardwareOnlyMode_When_ShouldUseHardwareCodec_Then_ReturnsTrue()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = false;

        // Act
        bool useHw = HardwareAcceleration.ShouldUseHardwareCodec(HardwareCodecMode.HardwareOnly);

        // Assert
        Assert.IsTrue(useHw);
    }

    /// <summary>
    /// 測試傳入未定義之 HardwareCodecMode 列舉值時應拋出 ArgumentOutOfRangeException（Switch Default 防禦）
    /// </summary>
    [TestMethod]
    public void Given_UndefinedHardwareCodecMode_When_ShouldUseHardwareCodec_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var invalidMode = (HardwareCodecMode)99;

        // Act
        Action act = () => HardwareAcceleration.ShouldUseHardwareCodec(invalidMode);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試在 Windows 環境開啟硬體編解碼時，PNG 編碼與解碼應走真實 WIC/D2D1 硬體管線並正確還原像素
    /// </summary>
    [TestMethod]
    public void Given_WindowsHardwareEnabled_When_EncodeAndDecodePng_Then_UsesHardwareAndRoundTripsPixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows WIC/D2D1 hardware codec test requires Windows.");
        }

        RgbaImage src = CreateSampleImage(32, 32);
        var opts = new CodecOptions(HardwareCodecMode.HardwareOnly);

        // Act
        byte[] encoded = ImageCodec.EncodePng(src, in opts, out CodecExecutionInfo encInfo);
        bool decodedOk = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? dst, out CodecExecutionInfo decInfo, out string? error);

        // Assert
        Assert.IsTrue(encInfo.UsedHardware);
        Assert.IsTrue(decodedOk, error);
        Assert.IsNotNull(dst);
        Assert.IsTrue(decInfo.UsedHardware);
        Assert.AreEqual(32, dst.Width);
        Assert.AreEqual(32, dst.Height);
        Assert.AreEqual(src.RgbaPixels[100], dst.RgbaPixels[100]);
    }

    /// <summary>
    /// 測試在 Windows 環境關閉硬體編解碼開關時，應切換為純軟體路徑並回報 UsedHardware 為 false
    /// </summary>
    [TestMethod]
    public void Given_HardwareDisabled_When_EncodeAndDecodeJpeg_Then_UsesSoftwarePath()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareCodecs = false;
        RgbaImage src = CreateSampleImage(32, 32);

        // Act
        byte[] encoded = ImageCodec.EncodeJpeg(src, CodecOptions.Default, out CodecExecutionInfo encInfo);
        bool decodedOk = ImageCodec.TryDecode(encoded, CodecOptions.Default, out RgbaImage? dst, out CodecExecutionInfo decInfo, out _);

        // Assert
        Assert.IsFalse(encInfo.UsedHardware);
        Assert.AreEqual("Morion.Graphics.Software", encInfo.BackendName);
        Assert.IsTrue(decodedOk);
        Assert.IsNotNull(dst);
        Assert.IsFalse(decInfo.UsedHardware);
    }

    /// <summary>
    /// 測試模擬硬體編解碼失敗且模式為 Auto 時，應無縫回退純軟體解碼成功
    /// </summary>
    [TestMethod]
    public void Given_FailingHardwareCodecInAutoMode_When_TryDecode_Then_FallsBackToSoftware()
    {
        // Arrange
        RgbaImage src = CreateSampleImage(16, 16);
        byte[] png = PngCodec.Encode(src.Pixels, src.Width, src.Height);
        HardwareAcceleration.RegisterCodecProvider(new FailingHardwareCodecStub());

        // Act
        bool ok = ImageCodec.TryDecode(png, CodecOptions.Default, out RgbaImage? decoded, out CodecExecutionInfo info, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        Assert.IsFalse(info.UsedHardware);
        Assert.AreEqual("Morion.Graphics.Software", info.BackendName);
    }

    /// <summary>
    /// 測試使用 NSubstitute 模擬硬體繪圖後端工廠停用時，GraphicsSurface.Create 應回退至軟體渲染後端
    /// </summary>
    [TestMethod]
    public void Given_UnavailableHardwareFactoryMock_When_GraphicsSurfaceCreate_Then_FallsBackToSoftwareBackend()
    {
        // Arrange
        var factory = Substitute.For<IHardwareGraphicsBackendFactory>();
        factory.IsAvailable.Returns(false);
        HardwareAcceleration.RegisterGraphicsBackendFactory(factory);

        // Act
        using GraphicsSurface surface = GraphicsSurface.Create(24, 24);

        // Assert
        Assert.AreEqual("Morion.Graphics.Software", surface.BackendName);
        _ = factory.Received(1).IsAvailable;
    }

    /// <summary>
    /// 測試在 HardwareOnly 模式下無可用硬體提供者時，編碼應拋出 InvalidOperationException（反面測試）
    /// </summary>
    [TestMethod]
    public void Given_NoHardwareProviderInHardwareOnlyMode_When_EncodePng_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        HardwareAccelerationBootstrap.Unregister();
        RgbaImage src = CreateSampleImage(8, 8);
        var opts = new CodecOptions(HardwareCodecMode.HardwareOnly);

        // Act
        Action act = () => ImageCodec.EncodePng(src, in opts, out _);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>
    /// 測試在 Windows 硬體 GPU 環境建立 Direct2D/D3D11 畫布並繪圖後，LastStats 應回報 UsedGpu 為 true 且正確讀回像素
    /// </summary>
    [TestMethod]
    public void Given_HardwareRenderingEnabled_When_DrawOnHardwareSurface_Then_ReportsUsedGpuTrueAndRendersPixels()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Direct2D/D3D11 hardware GPU surface test requires Windows.");
        }

        using GraphicsSurface surface = GraphicsSurface.CreateHardware(64, 64);

        // Act
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Rgb(10, 20, 40));
            canvas.FillRoundRect(new RectF(10f, 10f, 44f, 44f), 6f, Color.Rgb(64, 180, 255));
            canvas.DrawText("GPU", new RectF(10f, 20f, 44f, 24f), new TextStyle("Segoe UI", 14f, Color.White, Align: TextAlign.Center));
        }

        byte[] pixels = new byte[64 * 64 * 4];
        bool copied = surface.TryCopyRgba(pixels);

        // Assert
        Assert.IsTrue(surface.LastStats.UsedGpu);
        StringAssert.Contains(surface.BackendName, "Direct2D.D3D11");
        Assert.IsTrue(copied);
        Assert.AreEqual(10, pixels[0]);
        Assert.AreEqual(20, pixels[1]);
        Assert.AreEqual(40, pixels[2]);
        int centerOff = ((32 * 64) + 32) * 4;
        Assert.IsTrue(pixels[centerOff + 2] > 40);
    }

    /// <summary>
    /// 測試切換 EnableHardwareRendering 開關為 false 時，GraphicsSurface.Create 應自動建立軟體渲染後端
    /// </summary>
    [TestMethod]
    public void Given_HardwareRenderingDisabled_When_GraphicsSurfaceCreate_Then_UsesSoftwareBackend()
    {
        // Arrange
        HardwareAcceleration.EnableHardwareRendering = false;

        // Act
        using GraphicsSurface surface = GraphicsSurface.Create(32, 32);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Black);
        }

        // Assert
        Assert.IsFalse(surface.LastStats.UsedGpu);
        Assert.AreEqual("Morion.Graphics.Software", surface.BackendName);
    }

    private sealed class FailingHardwareCodecStub : IHardwareImageCodec
    {
        public string BackendName => "FailingMockHW";
        public bool IsAvailable => true;
        public bool TryDecode(ReadOnlySpan<byte> encodedBytes, in CodecOptions options, [NotNullWhen(true)] out RgbaImage? image, out string? error)
        {
            image = null; error = "MOCK_FAIL"; return false;
        }
        public bool TryDecodeAnimated(ReadOnlySpan<byte> encodedBytes, in CodecOptions options, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
        {
            animated = null; error = "MOCK_FAIL"; return false;
        }
        public bool TryEncode(RgbaImage image, ImageFormat format, in CodecOptions options, [NotNullWhen(true)] out byte[]? encoded, out string? error)
        {
            encoded = null; error = "MOCK_FAIL"; return false;
        }
    }
}
