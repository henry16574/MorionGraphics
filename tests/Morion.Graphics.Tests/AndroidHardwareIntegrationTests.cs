using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// Android 實機／模擬器整合測試：
/// 驗證真實 Vulkan 1.0 SDF 管線、EGL + OpenGL ES 3.x SDF 管線、SkSL→GLES3 GPU 著色器執行、
/// NDK <c>libjnigraphics.so</c>（<c>AImageDecoder</c> 與 <c>AndroidBitmap_compress</c>）、
/// <c>/system/fonts</c> 系統字型探測及 PDF 字型內嵌。
/// 非 Android 環境一律回報 <see cref="Assert.Inconclusive(string)"/>。
/// </summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Android integration tests guard every entry point with AndroidHostEnvironment.IsAndroidRuntime().")]
public sealed class AndroidHardwareIntegrationTests
{
    private static void EnsureAndroidOrInconclusive()
    {
        if (!AndroidHostEnvironment.IsAndroidRuntime())
        {
            Assert.Inconclusive("Android 整合測試僅於 Android 實機或模擬器執行。");
        }
    }

    private static RgbaImage MakeGradientImage(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                px[i] = (byte)((x * 255) / Math.Max(1, w - 1));
                px[i + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                px[i + 2] = (byte)(((x + y) * 255) / Math.Max(1, w + h - 2));
                px[i + 3] = 255;
            }
        }
        return new RgbaImage(w, h, px, hasNonOpaqueAlpha: false);
    }

    private static RgbaImage MakeTranslucentImage(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                px[i] = 220;
                px[i + 1] = 80;
                px[i + 2] = 40;
                px[i + 3] = (byte)(x < (w / 3) ? 0 : (x < ((2 * w) / 3) ? 128 : 255));
            }
        }
        return new RgbaImage(w, h, px, hasNonOpaqueAlpha: true);
    }

    private static (double BadFraction, double MeanAbs) Diff(byte[] a, byte[] b, int threshold)
    {
        Assert.AreEqual(a.Length, b.Length);
        int pixels = a.Length / 4;
        int bad = 0;
        long sum = 0;
        for (int p = 0; p < pixels; p++)
        {
            int maxD = 0;
            for (int c = 0; c < 4; c++)
            {
                int d = Math.Abs(a[(p * 4) + c] - b[(p * 4) + c]);
                maxD = Math.Max(maxD, d);
                sum += d;
            }
            if (maxD > threshold) bad++;
        }
        return ((double)bad / pixels, (double)sum / a.Length);
    }

    private static double Psnr(RgbaImage a, RgbaImage b)
    {
        Assert.AreEqual(a.Width, b.Width);
        Assert.AreEqual(a.Height, b.Height);
        double sum = 0;
        int n = a.Width * a.Height;
        ReadOnlySpan<byte> pa = a.RgbaPixels;
        ReadOnlySpan<byte> pb = b.RgbaPixels;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = pa[(i * 4) + c] - pb[(i * 4) + c];
                sum += d * d;
            }
        }
        double mse = sum / (n * 3.0);
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }

    private static CommandBuffer BuildMixedScene()
    {
        var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(20, 24, 48, 255));
            c.FillRect(new RectF(6f, 6f, 40f, 30f), new Color(220, 40, 40, 255));
            c.FillRoundRect(new RectF(50f, 8f, 40f, 30f), 9f, new Color(40, 200, 90, 255));
            c.FillEllipse(new RectF(8f, 44f, 36f, 40f), new Color(250, 210, 40, 255));
            c.StrokeRect(new RectF(52f, 46f, 36f, 34f), new Stroke(new Color(255, 255, 255, 255), 3f));
            c.StrokeRoundRect(new RectF(56f, 50f, 28f, 26f), 8f, new Stroke(new Color(255, 120, 0, 255), 2f));
            c.DrawLine(new PointF(4f, 90f), new PointF(92f, 60f), new Stroke(new Color(0, 220, 255, 255), 3f, StrokeCap.Round));
            c.FillLinearGradient(new RectF(10f, 10f, 20f, 20f), 90f, 4f,
                new GradientStop(0f, new Color(255, 255, 255, 255)), new GradientStop(1f, new Color(0, 0, 0, 255)));
            using (c.Opacity(0.5f))
            {
                c.FillRect(new RectF(30f, 30f, 36f, 36f), new Color(255, 0, 255, 255));
            }
        }
        return buffer;
    }

    private static string FixturePath(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", fileName);

    /// <summary>驗證 Android 執行期正確回報 Platform 為 Android、SkSL 目標為 GlslEs300 且硬體與編解碼皆可用。</summary>
    [TestMethod]
    public void Given_AndroidRuntime_When_GetCapabilitiesCalled_Then_ReportsAndroidPlatformAndAvailableBackends()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        HardwareAccelerationBootstrap.Register();

        // Act
        HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();

        // Assert
        Console.WriteLine($"[Android Caps] Platform={caps.Platform} Renderer={caps.RendererBackendName} Codec={caps.CodecBackendName} SkSL={caps.PreferredSkslTarget}");
        Assert.AreEqual("Android", caps.Platform);
        Assert.AreEqual(SkslTargetLanguage.GlslEs300, caps.PreferredSkslTarget);
        Assert.IsTrue(caps.HardwareRenderingAvailable);
        Assert.IsTrue(caps.HardwareCodecsAvailable);
        Assert.AreEqual("Android.Ndk.ImageDecoder", caps.CodecBackendName);
        Assert.IsTrue(caps.SoftwareFallbackReady);
    }

    /// <summary>驗證 FontRegistry 在 Android 上可自動探測 /system/fonts 內的 Roboto 與 Noto/Droid 系統字型。</summary>
    [TestMethod]
    public void Given_AndroidSystemFonts_When_InitializingFontRegistry_Then_DiscoversRobotoAndSystemFamilies()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var registry = new FontRegistry(discoverSystemFonts: true);

        // Act
        IReadOnlyCollection<string> families = registry.GetInstalledFamilies();

        // Assert
        Console.WriteLine($"[Android Fonts] Discovered {families.Count} families.");
        Assert.IsTrue(families.Count > 0, "應至少探測到一個 Android 系統字型。");
        Assert.IsTrue(
            families.Any(static f => f.Contains("Roboto", StringComparison.OrdinalIgnoreCase)) ||
            families.Any(static f => f.Contains("Droid", StringComparison.OrdinalIgnoreCase)),
            $"應包含 Roboto 或 Droid 字型，實際找到前 10 個：{string.Join(", ", families.Take(10))}");
    }

    /// <summary>驗證預設 Android 硬體註冊下 GraphicsSurface.CreateHardware 可成功建立畫布並正確繪圖讀回。</summary>
    [TestMethod]
    public void Given_AndroidHardwareBootstrap_When_DrawingOnHardwareSurface_Then_RendersExpectedPixels()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
        byte[] rgba = new byte[64 * 64 * 4];

        // Act
        using GraphicsSurface surface = GraphicsSurface.CreateHardware(64, 64);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Rgb(12, 24, 48));
            canvas.FillRoundRect(new RectF(10f, 10f, 44f, 44f), 6f, Color.Rgb(64, 180, 255));
        }
        bool copied = surface.TryCopyRgba(rgba);

        // Assert
        Console.WriteLine($"[Android Default Surface] Backend={surface.BackendName} UsedGpu={surface.LastStats.UsedGpu}");
        Assert.IsTrue(copied);
        StringAssert.StartsWith(surface.BackendName, "Android.");
        Assert.AreEqual(12, rgba[0]);
        Assert.AreEqual(24, rgba[1]);
        Assert.AreEqual(48, rgba[2]);
        int centerOff = ((32 * 64) + 32) * 4;
        Assert.AreEqual(64, rgba[centerOff]);
        Assert.AreEqual(180, rgba[centerOff + 1]);
        Assert.AreEqual(255, rgba[centerOff + 2]);
    }

    /// <summary>驗證 Android Vulkan 後端可於真實裝置上渲染混合 SDF 場景、與純軟體一致且誠實回報 UsedGpu。</summary>
    [TestMethod]
    public void Given_AndroidVulkanDevice_When_SubmittingMixedScene_Then_MatchesSoftwareAndReportsHonestGpuFlag()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var factory = new AndroidVulkanGraphicsBackendFactory();
        if (!factory.IsAvailable) Assert.Inconclusive("此 Android 環境無可用 Vulkan 實體裝置。");
        Assert.IsTrue(factory.TryCreateBackend(96, 96, out IGraphicsBackend? backend));
        using var vk = (LinuxVulkanGraphicsBackend)backend!;
        using var sw = new SoftwareGraphicsBackend(96, 96);
        using CommandBuffer buffer = BuildMixedScene();
        byte[] vkPx = new byte[96 * 96 * 4];
        byte[] swPx = new byte[96 * 96 * 4];

        // Act
        vk.Submit(buffer);
        sw.Submit(buffer);
        Assert.IsTrue(vk.TryCopyRgba(vkPx));
        Assert.IsTrue(sw.TryCopyRgba(swPx));
        (double bad, double mean) = Diff(vkPx, swPx, threshold: 24);

        // Assert
        Console.WriteLine($"[Android Vulkan] {vk.BackendName} UsedGpu={vk.LastStats.UsedGpu} bad>24={bad:P3} mean={mean:F4}");
        StringAssert.StartsWith(vk.BackendName, "Android.Vulkan");
        Assert.IsTrue(vk.LastFrameRenderedOnVulkan);
        Assert.AreEqual(vk.IsHardwareDevice, vk.LastStats.UsedGpu);
        Assert.IsTrue(bad <= 0.015, $"Android Vulkan 與軟體差異像素比例過高：{bad:P3}");
        Assert.IsTrue(mean <= 1.0, $"Android Vulkan 與軟體平均誤差過高：{mean:F4}");
    }

    /// <summary>驗證 Android Vulkan 後端之 Resize、軟體文字疊加合成與再次讀回皆正常。</summary>
    [TestMethod]
    public void Given_AndroidVulkanBackend_When_ResizingAndDrawingTextOverlay_Then_SucceedsWithoutCorruption()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var factory = new AndroidVulkanGraphicsBackendFactory();
        if (!factory.IsAvailable) Assert.Inconclusive("此 Android 環境無可用 Vulkan 實體裝置。");
        Assert.IsTrue(factory.TryCreateBackend(64, 64, out IGraphicsBackend? backend));
        using var vk = (LinuxVulkanGraphicsBackend)backend!;
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(Color.Rgb(10, 20, 30));
            c.FillRect(new RectF(8f, 8f, 16f, 16f), Color.Rgb(255, 80, 40));
            c.DrawText("Hi", new RectF(8f, 32f, 80f, 32f), new TextStyle("Roboto", 18f, Color.White));
        }

        // Act
        vk.Resize(96, 80);
        vk.Submit(buffer);
        byte[] rgba = new byte[96 * 80 * 4];
        bool ok = vk.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(96, vk.Width);
        Assert.AreEqual(80, vk.Height);
        int insideOff = ((12 * 96) + 12) * 4;
        Assert.AreEqual(255, rgba[insideOff]);
    }

    /// <summary>驗證 Android EGL + OpenGL ES 3.x 後端可正確渲染混合 2D 場景並與純軟體高度一致。</summary>
    [TestMethod]
    public void Given_AndroidEglGles3_When_SubmittingMixedScene_Then_MatchesSoftwareAndReportsRenderer()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var factory = new AndroidOpenGlGraphicsBackendFactory();
        if (!factory.IsAvailable) Assert.Inconclusive("此 Android 環境無可用 EGL + OpenGL ES 3 Context。");
        Assert.IsTrue(factory.TryCreateBackend(96, 96, out IGraphicsBackend? backend));
        using var gl = (LinuxOpenGlGraphicsBackend)backend!;
        using var sw = new SoftwareGraphicsBackend(96, 96);
        using CommandBuffer buffer = BuildMixedScene();
        byte[] glPx = new byte[96 * 96 * 4];
        byte[] swPx = new byte[96 * 96 * 4];

        // Act
        gl.Submit(buffer);
        sw.Submit(buffer);
        Assert.IsTrue(gl.TryCopyRgba(glPx));
        Assert.IsTrue(sw.TryCopyRgba(swPx));
        (double bad, double mean) = Diff(glPx, swPx, threshold: 24);

        // Assert
        Console.WriteLine($"[Android EGL] {gl.BackendName} GL='{gl.GlVersion}' UsedGpu={gl.LastStats.UsedGpu} bad>24={bad:P3} mean={mean:F4}");
        StringAssert.StartsWith(gl.BackendName, "Android.EGL.GLES3");
        StringAssert.StartsWith(gl.GlVersion, "OpenGL ES 3");
        Assert.AreEqual(gl.IsHardwareRenderer, gl.LastStats.UsedGpu);
        Assert.IsTrue(bad <= 0.015, $"Android EGL 與軟體差異像素比例過高：{bad:P3}");
        Assert.IsTrue(mean <= 1.0, $"Android EGL 與軟體平均誤差過高：{mean:F4}");
    }

    /// <summary>驗證 GpuSkslExecutor 於 Android 上走 Android.GLES3.GLSL 路徑並與 CPU RuntimeShader 結果一致。</summary>
    [TestMethod]
    public void Given_SkslShaderOnAndroid_When_ExecutingViaGpuSkslExecutor_Then_UsesAndroidGles3AndMatchesCpu()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float u = clamp(coord.x / u_res.x, 0.0, 1.0);
                float v = clamp(coord.y / u_res.y, 0.0, 1.0);
                return half4(u, v, 0.5, 1.0);
            }
            """).SetUniform("u_res", 32f, 32f);

        // Act
        bool ok = GpuSkslExecutor.TryExecuteSksl(
            shader, 32, 32, out RgbaImage? gpuImg, out string backendName, out bool usedGpu, out string? error, allowSoftwareFallback: false);

        // Assert
        Console.WriteLine($"[Android SkSL] ok={ok} backend={backendName} usedGpu={usedGpu} error={error}");
        Assert.IsTrue(ok, error);
        Assert.IsTrue(usedGpu);
        Assert.AreEqual("Android.GLES3.GLSL", backendName);
        var cpuCenter = shader.Sample(16.5f, 16.5f);
        int off = ((16 * 32) + 16) * 4;
        Assert.IsTrue(Math.Abs(gpuImg!.RgbaPixels[off] - MathF.Round(cpuCenter.R * 255f)) <= 4);
        Assert.IsTrue(Math.Abs(gpuImg.RgbaPixels[off + 1] - MathF.Round(cpuCenter.G * 255f)) <= 4);
        Assert.IsTrue(Math.Abs(gpuImg.RgbaPixels[off + 2] - MathF.Round(cpuCenter.B * 255f)) <= 4);
    }

    /// <summary>驗證 Android NDK 原生 PNG 往返編解碼（含透明與半透明 Alpha）像素精確保留。</summary>
    [TestMethod]
    public void Given_TranslucentImage_When_RoundTrippingPngViaAndroidNdk_Then_PreservesRgbAndAlpha()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        RgbaImage source = MakeTranslucentImage(30, 16);
        var opts = new CodecOptions(HardwareCodecMode.Auto, Quality: 100);

        // Act
        bool encOk = codec.TryEncode(source, ImageFormat.Png, in opts, out byte[]? png, out string? encErr);
        bool decOk = codec.TryDecode(png!, CodecOptions.Default, out RgbaImage? decoded, out string? decErr);

        // Assert
        Assert.IsTrue(encOk, encErr);
        Assert.IsTrue(decOk, decErr);
        Assert.AreEqual(0, decoded!.RgbaPixels[3]);
        int midOff = (15) * 4;
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[midOff + 3] - 128) <= 2);
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[midOff] - 220) <= 3);
        int opaqueOff = (25) * 4;
        Assert.AreEqual(255, decoded.RgbaPixels[opaqueOff + 3]);
    }

    /// <summary>驗證 Android NDK 原生 JPEG 編解碼往返具備高 PSNR。</summary>
    [TestMethod]
    public void Given_GradientImage_When_RoundTrippingJpegViaAndroidNdk_Then_HighPsnr()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        RgbaImage source = MakeGradientImage(64, 48);
        var opts = new CodecOptions(HardwareCodecMode.Auto, Quality: 90);

        // Act
        bool encOk = codec.TryEncode(source, ImageFormat.Jpeg, in opts, out byte[]? jpeg, out string? encErr);
        bool decOk = codec.TryDecode(jpeg!, CodecOptions.Default, out RgbaImage? decoded, out string? decErr);

        // Assert
        Assert.IsTrue(encOk, encErr);
        Assert.IsTrue(decOk, decErr);
        double psnr = Psnr(source, decoded!);
        Console.WriteLine($"[Android JPEG q90] bytes={jpeg!.Length} PSNR={psnr:F2} dB");
        Assert.IsTrue(psnr >= 35.0, $"Android JPEG PSNR 過低：{psnr:F2} dB");
    }

    /// <summary>驗證 Android NDK 原生 WebP 無損（Q=100）編解碼往返逐位元組一致。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_RoundTrippingLosslessWebPViaAndroidNdk_Then_BitExact()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        RgbaImage source = MakeGradientImage(33, 17);
        var opts = new CodecOptions(HardwareCodecMode.Auto, Quality: 100);

        // Act
        bool encOk = codec.TryEncode(source, ImageFormat.WebP, in opts, out byte[]? webp, out string? encErr);
        bool decOk = codec.TryDecode(webp!, CodecOptions.Default, out RgbaImage? decoded, out string? decErr);

        // Assert
        Assert.IsTrue(encOk, encErr);
        Assert.IsTrue(decOk, decErr);
        CollectionAssert.AreEqual(source.RgbaPixels, decoded!.RgbaPixels);
    }

    /// <summary>驗證 Android NDK 原生 WebP 有損（Q=80）編解碼往返具備高 PSNR。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_RoundTrippingLossyWebPViaAndroidNdk_Then_HighPsnr()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        RgbaImage source = MakeGradientImage(64, 48);
        var opts = new CodecOptions(HardwareCodecMode.Auto, Quality: 80);

        // Act
        bool encOk = codec.TryEncode(source, ImageFormat.WebP, in opts, out byte[]? webp, out string? encErr);
        bool decOk = codec.TryDecode(webp!, CodecOptions.Default, out RgbaImage? decoded, out string? decErr);

        // Assert
        Assert.IsTrue(encOk, encErr);
        Assert.IsTrue(decOk, decErr);
        double psnr = Psnr(source, decoded!);
        Console.WriteLine($"[Android WebP q80] bytes={webp!.Length} PSNR={psnr:F2} dB");
        Assert.IsTrue(psnr >= 30.0, $"Android WebP PSNR 過低：{psnr:F2} dB");
    }

    /// <summary>驗證 AndroidImageDecoderCodec 套用 Subset 與 TargetSize 時能輸出正確裁切縮放尺寸。</summary>
    [TestMethod]
    public void Given_SubsetAndTargetSize_When_DecodingPngViaAndroidNdk_Then_ReturnsExpectedDimensions()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        RgbaImage source = MakeGradientImage(64, 48);
        byte[] png = ImageCodec.EncodePng(source.RgbaPixels, 64, 48);
        var opts = new CodecOptions(HardwareCodecMode.Auto, Subset: new RectI(8, 8, 32, 24), TargetSize: new PointI(16, 12));

        // Act
        bool ok = codec.TryDecode(png, in opts, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.AreEqual(16, decoded!.Width);
        Assert.AreEqual(12, decoded.Height);
    }

    /// <summary>驗證 Android NDK API 31+ AImageDecoder 可正確解碼多影格動畫 GIF。</summary>
    [TestMethod]
    public void Given_AnimatedGif_When_DecodingAnimatedViaAndroidNdk_Then_ReturnsMultipleFrames()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        var codec = new AndroidImageDecoderCodec();
        var f1 = new ImageFrame(MakeGradientImage(16, 16), 100);
        var f2 = new ImageFrame(new RgbaImage(16, 16, Enumerable.Repeat((byte)255, 16 * 16 * 4).ToArray(), false), 150);
        byte[] gif = GifEncoder.EncodeAnimated([f1, f2], loopCount: 0);

        // Act
        bool ok = codec.TryDecodeAnimated(gif, CodecOptions.Default, out AnimatedImage? anim, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsTrue(anim!.Frames.Count >= 2, $"預期至少 2 影格，實際 {anim.Frames.Count}");
        Assert.AreEqual(16, anim.Width);
        Assert.AreEqual(16, anim.Height);
    }

    /// <summary>驗證 Android 上解碼真實 WebP / HEIC 檔案可經由 Android.Ndk.ImageDecoder 或純託管回退成功解碼且 PSNR ≥ 35 dB。</summary>
    [TestMethod]
    [DataRow("real_lossy_segments.webp", "real_lossy_segments.ref.png")]
    [DataRow("real_q70.heic", "real_q70.heic.ref.png")]
    [DataRow("real_q60_420.avif", "real_q60_420.ref.png")]
    [DataRow("real_lossless_444.avif", "real_lossless_444.ref.png")]
    [DataRow("real_420.avif", "real_420.ref.png")]
    public void Given_RealWorldCodecFileOnAndroid_When_DecodingAutoMode_Then_DecodesWithHighPsnr(string fixture, string reference)
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        HardwareAccelerationBootstrap.Register();
        string encPath = FixturePath(fixture);
        string refPath = FixturePath(reference);
        if (!File.Exists(encPath) || !File.Exists(refPath)) Assert.Inconclusive($"缺少測試檔案：{fixture}");
        byte[] encoded = File.ReadAllBytes(encPath);
        byte[] refBytes = File.ReadAllBytes(refPath);
        Assert.IsTrue(ImageCodec.TryDecode(refBytes, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? refImg, out _, out _));

        // Act
        bool ok = ImageCodec.TryDecode(encoded, new CodecOptions(HardwareCodecMode.Auto), out RgbaImage? decoded, out CodecExecutionInfo info, out string? err);

        // Assert
        Console.WriteLine($"[Android RealCodec] {fixture}: ok={ok} backend={info.BackendName} err={err}");
        Assert.IsTrue(ok, $"{fixture} failed on {info.BackendName}: {err}");
        double psnr = Psnr(decoded!, refImg!);
        Console.WriteLine($"[Android RealCodec] {fixture}: PSNR={psnr:F2} dB");
        Assert.IsTrue(psnr >= 35.0, $"{fixture} PSNR={psnr:F2} dB on {info.BackendName}");
    }

    /// <summary>驗證 PdfDocumentWriter 於 Android 上可載入系統字型並產生有效的 PDF 1.7 位元流。</summary>
    [TestMethod]
    public void Given_AndroidSystemFonts_When_ExportingPdfDocument_Then_ProducesValidPdf17()
    {
        // Arrange
        EnsureAndroidOrInconclusive();
        using var ms = new MemoryStream();
        using (var writer = new PdfDocumentWriter(ms))
        {
            using (FrameCanvas canvas = writer.BeginPage(320f, 180f))
            {
                canvas.Clear(Color.White);
                canvas.FillRoundRect(new RectF(16f, 16f, 288f, 148f), 12f, Color.Rgb(14, 116, 144));
                canvas.DrawText("Android PDF 測試", new RectF(24f, 64f, 272f, 48f), new TextStyle("Roboto", 20f, Color.White));
            }
            writer.EndPage();
            writer.Close();
        }

        // Act
        byte[] pdf = ms.ToArray();

        // Assert
        Assert.IsTrue(pdf.Length > 200);
        StringAssert.StartsWith(System.Text.Encoding.ASCII.GetString(pdf, 0, 8), "%PDF-1.7");
    }
}
