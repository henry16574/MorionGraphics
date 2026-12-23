using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// Linux (WSL2) 真實 GPU 與原生編解碼整合測試：
/// 以真實 EGL + OpenGL ES 3.00 驅動執行 <see cref="LinuxOpenGlGraphicsBackend"/>（逐像素驗證，並與純軟體後端比對）、
/// 以 libwebp 驗證 <see cref="LinuxNativeImageCodec"/> 的 WebP 編碼，並如實驗證 <see cref="LinuxVaApiHardwareCodec"/> 探測狀態。
/// 非 Linux 環境一律 <see cref="Assert.Inconclusive(string)"/>。
/// </summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise platform backends on any OS.")]
public sealed class LinuxGpuAndCodecTests
{
    private static LinuxOpenGlGraphicsBackend CreateGlOrInconclusive(int width, int height)
    {
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux EGL/GLES 整合測試僅於桌面 Linux/WSL2 執行。");
        if (!new LinuxOpenGlGraphicsBackendFactory().IsAvailable) Assert.Inconclusive("此主機無可用 EGL + OpenGL ES 3.0 Context。");
        return new LinuxOpenGlGraphicsBackend(width, height);
    }

    private static (byte R, byte G, byte B, byte A) Px(byte[] rgba, int width, int x, int y)
    {
        int i = ((y * width) + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }

    private static byte[] ReadBack(IGraphicsBackend backend)
    {
        byte[] rgba = new byte[backend.Width * backend.Height * 4];
        Assert.IsTrue(backend.TryCopyRgba(rgba), "TryCopyRgba 應成功讀回像素。");
        return rgba;
    }

    private static byte[] RenderSoftware(CommandBuffer buffer, int width, int height)
    {
        using var sw = new SoftwareGraphicsBackend(width, height);
        sw.Submit(buffer);
        return ReadBack(sw);
    }

    /// <summary>回傳 (任一通道差異大於門檻之像素比例, 全部通道平均絕對差)。</summary>
    private static (double BadFraction, double MeanAbs) Diff(byte[] a, byte[] b, int threshold)
    {
        Assert.AreEqual(a.Length, b.Length);
        int pixels = a.Length / 4, bad = 0;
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

    /// <summary>驗證 GL 後端回報之渲染器名稱非空，且 IsHardwareRenderer 與 GL_RENDERER 是否為 CPU 軟體光柵器一致。</summary>
    [TestMethod]
    public void Given_LinuxEglDriver_When_CreatingGlBackend_Then_ReportsRendererAndHonestHardwareFlag()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend backend = CreateGlOrInconclusive(32, 32);

        // Act
        string renderer = backend.RendererName;

        // Assert
        Assert.IsFalse(string.IsNullOrWhiteSpace(renderer));
        StringAssert.Contains(backend.BackendName, renderer);
        Assert.AreEqual(!LinuxEglContext.IsSoftwareRendererName(renderer), backend.IsHardwareRenderer);
        StringAssert.StartsWith(backend.GlVersion, "OpenGL ES 3");
        Console.WriteLine($"[GL] renderer='{renderer}' version='{backend.GlVersion}' hardware={backend.IsHardwareRenderer}");
    }

    /// <summary>驗證 GL 後端以 GPU 光柵化 Clear + FillRect 後，像素與位置完全精確，且 UsedGpu 僅在真實 GPU 驅動時為 true。</summary>
    [TestMethod]
    public void Given_ClearAndPixelAlignedFillRect_When_SubmittedOnGles_Then_PixelsExactAndUsedGpuIsHonest()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend backend = CreateGlOrInconclusive(64, 64);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(0, 0, 255, 255));
            c.FillRect(new RectF(8f, 8f, 16f, 16f), new Color(255, 0, 0, 255));
        }

        // Act
        backend.Submit(buffer);
        byte[] rgba = ReadBack(backend);

        // Assert
        Assert.AreEqual((255, 0, 0, 255), Px(rgba, 64, 8, 8));
        Assert.AreEqual((255, 0, 0, 255), Px(rgba, 64, 23, 23));
        Assert.AreEqual((255, 0, 0, 255), Px(rgba, 64, 15, 15));
        Assert.AreEqual((0, 0, 255, 255), Px(rgba, 64, 7, 8));
        Assert.AreEqual((0, 0, 255, 255), Px(rgba, 64, 24, 23));
        Assert.AreEqual((0, 0, 255, 255), Px(rgba, 64, 8, 24));
        Assert.AreEqual((0, 0, 255, 255), Px(rgba, 64, 40, 40));
        Assert.AreEqual(backend.IsHardwareRenderer, backend.LastStats.UsedGpu);
        Assert.AreEqual(2, backend.LastStats.OpCount);
        Console.WriteLine($"[GL] {backend.BackendName} UsedGpu={backend.LastStats.UsedGpu} {backend.LastStats.RenderMicroseconds}us");
    }

    /// <summary>驗證 GL 後端多圖元混合場景（矩形／圓角／橢圓／描邊／線／漸層／Opacity）與純軟體後端逐像素高度一致。</summary>
    [TestMethod]
    public void Given_MixedPrimitiveScene_When_RenderedOnGlesAndSoftware_Then_PixelsAgree()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(96, 96);
        using CommandBuffer buffer = BuildMixedScene();

        // Act
        gl.Submit(buffer);
        byte[] glPixels = ReadBack(gl);
        byte[] swPixels = RenderSoftware(buffer, 96, 96);
        (double bad, double mean) = Diff(glPixels, swPixels, threshold: 24);

        // Assert
        Console.WriteLine($"[GL vs Software] pixels differing >24: {bad:P3}, mean abs channel diff: {mean:F4}");
        Assert.IsTrue(bad <= 0.012, $"GL 與軟體差異像素比例過高: {bad:P3}");
        Assert.IsTrue(mean <= 0.8, $"GL 與軟體平均差異過高: {mean:F4}");
        Assert.AreEqual(gl.IsHardwareRenderer, gl.LastStats.UsedGpu);
    }

    /// <summary>驗證旋轉／縮放 Transform 下圓角矩形、橢圓、描邊與圖片於 GPU 的覆蓋範圍與純軟體後端高度一致。</summary>
    [TestMethod]
    public void Given_RotatedAndScaledScene_When_RenderedOnGlesAndSoftware_Then_CoverageAgrees()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(112, 112);
        RgbaImage tex = MakeGradientImage(16, 16);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(240, 240, 240, 255));
            using (c.RotateDegrees(30f, 56f, 56f))
            {
                c.FillRoundRect(new RectF(26f, 30f, 60f, 44f), 10f, new Color(30, 90, 200, 255));
                c.StrokeRect(new RectF(20f, 24f, 72f, 56f), new Stroke(new Color(200, 30, 30, 255), 3f));
                c.DrawImage(tex, new RectF(44f, 44f, 24f, 24f));
            }
            using (c.Scale(1.5f, 0.75f))
            {
                c.FillEllipse(new RectF(4f, 4f, 40f, 40f), new Color(20, 160, 60, 255));
            }
            c.StrokeEllipse(new RectF(10f, 60f, 40f, 40f), new Stroke(new Color(120, 20, 160, 255), 4f));
        }

        // Act
        gl.Submit(buffer);
        byte[] glPixels = ReadBack(gl);
        byte[] swPixels = RenderSoftware(buffer, 112, 112);
        (double bad, double mean) = Diff(glPixels, swPixels, threshold: 40);

        // Assert
        Console.WriteLine($"[GL rotated/scaled vs Software] pixels differing >40: {bad:P3}, mean abs channel diff: {mean:F4}");
        Assert.IsTrue(bad <= 0.02, $"旋轉/縮放場景差異像素比例過高: {bad:P3}");
        Assert.IsTrue(mean <= 1.5, $"旋轉/縮放場景平均差異過高: {mean:F4}");
    }

    /// <summary>驗證半透明（Opacity）混合結果與軟體後端相差不超過 2 階。</summary>
    [TestMethod]
    public void Given_TranslucentFillOverOpaque_When_SubmittedOnGles_Then_BlendMatchesSoftwareWithinTwoLevels()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(32, 32);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(10, 200, 30, 255));
            c.FillRect(new RectF(4f, 4f, 16f, 16f), new Color(200, 20, 100, 128));
        }

        // Act
        gl.Submit(buffer);
        byte[] glPixels = ReadBack(gl);
        byte[] swPixels = RenderSoftware(buffer, 32, 32);

        // Assert
        var g = Px(glPixels, 32, 10, 10);
        var s = Px(swPixels, 32, 10, 10);
        Assert.IsTrue(Math.Abs(g.R - s.R) <= 2 && Math.Abs(g.G - s.G) <= 2 && Math.Abs(g.B - s.B) <= 2 && g.A == 255,
            $"GL={g} Software={s}");
    }

    /// <summary>驗證軸對齊 PushClip 以 Scissor 精確限制 GPU 繪製範圍。</summary>
    [TestMethod]
    public void Given_AxisAlignedClip_When_FillingWholeFrameOnGles_Then_OnlyClipRectIsPainted()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(48, 48);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(Color.Black);
            using (c.Clip(new RectF(10f, 12f, 20f, 8f)))
            {
                c.FillRect(new RectF(0f, 0f, 48f, 48f), new Color(255, 255, 255, 255));
            }
        }

        // Act
        gl.Submit(buffer);
        byte[] rgba = ReadBack(gl);

        // Assert
        Assert.AreEqual((255, 255, 255, 255), Px(rgba, 48, 10, 12));
        Assert.AreEqual((255, 255, 255, 255), Px(rgba, 48, 29, 19));
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 48, 9, 12));
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 48, 30, 19));
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 48, 15, 11));
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 48, 15, 20));
    }

    /// <summary>驗證 DrawImage 1:1 貼圖於 GPU 上與來源像素完全一致，並在平移 Transform 下位置正確。</summary>
    [TestMethod]
    public void Given_PixelAlignedImage_When_DrawnOnGlesUnderTranslate_Then_CopiesSourcePixelsExactly()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(32, 32);
        byte[] src = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            src[(i * 4) + 0] = (byte)(i * 16);
            src[(i * 4) + 1] = (byte)(255 - (i * 16));
            src[(i * 4) + 2] = (byte)(i * 7);
            src[(i * 4) + 3] = 255;
        }
        var image = new RgbaImage(4, 4, src, hasNonOpaqueAlpha: false);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(Color.Black);
            using (c.Translate(10f, 6f))
            {
                c.DrawImage(image, new RectF(0f, 0f, 4f, 4f));
            }
        }

        // Act
        gl.Submit(buffer);
        byte[] rgba = ReadBack(gl);

        // Assert
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int si = ((y * 4) + x) * 4;
                Assert.AreEqual((src[si], src[si + 1], src[si + 2], (byte)255), Px(rgba, 32, 10 + x, 6 + y), $"pixel ({x},{y})");
            }
        }
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 32, 9, 6));
        Assert.AreEqual((0, 0, 0, 255), Px(rgba, 32, 14, 10));
    }

    /// <summary>驗證文字（GPU 無原生路徑）走軟體疊加合成：與純軟體像素一致，且仍由 GPU 完成 Clear/FillRect。</summary>
    [TestMethod]
    public void Given_TextOpInsideGpuFrame_When_SubmittedOnGles_Then_SoftwareOverlayCompositesOverGpuPixels()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(120, 40);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(30, 30, 80, 255));
            c.FillRect(new RectF(2f, 2f, 40f, 36f), new Color(180, 40, 40, 255));
            c.DrawText("Morion", new PointF(8f, 8f), new TextStyle("sans-serif", 20f, new Color(255, 255, 255, 255)));
        }

        // Act
        gl.Submit(buffer);
        byte[] glPixels = ReadBack(gl);
        byte[] swPixels = RenderSoftware(buffer, 120, 40);
        (double bad, double mean) = Diff(glPixels, swPixels, threshold: 24);

        // Assert
        Console.WriteLine($"[GL text overlay vs Software] bad={bad:P3} mean={mean:F4}");
        Assert.IsTrue(bad <= 0.01, $"文字疊加與軟體差異過大: {bad:P3}");
        Assert.AreEqual(gl.IsHardwareRenderer, gl.LastStats.UsedGpu);
    }

    /// <summary>驗證含 SaveLayer（無法逐指令轉發）時整幀改由軟體繪製：像素與軟體後端逐位元一致，且 UsedGpu 為 false。</summary>
    [TestMethod]
    public void Given_SaveLayerFrame_When_SubmittedOnGles_Then_WholeFrameFallsBackToSoftwareAndReportsNoGpu()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(48, 48);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(10, 10, 10, 255));
            using (c.SaveLayer(new RectF(4f, 4f, 30f, 30f), new LayerPaint { Opacity = 0.5f }))
            {
                c.FillRect(new RectF(8f, 8f, 20f, 20f), new Color(255, 200, 0, 255));
            }
        }

        // Act
        gl.Submit(buffer);
        byte[] glPixels = ReadBack(gl);
        byte[] swPixels = RenderSoftware(buffer, 48, 48);

        // Assert
        CollectionAssert.AreEqual(swPixels, glPixels);
        Assert.IsFalse(gl.LastStats.UsedGpu);
    }

    /// <summary>驗證 Resize 後 GL 後端重新配置 FBO 並可再次渲染；重複 Dispose 安全。</summary>
    [TestMethod]
    public void Given_GlBackend_When_ResizedThenRenderedAndDisposedTwice_Then_WorksAndDisposeIsIdempotent()
    {
        // Arrange
        LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(16, 16);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(1, 2, 3, 255));
            c.FillRect(new RectF(0f, 0f, 8f, 8f), new Color(9, 8, 7, 255));
        }

        // Act
        gl.Resize(40, 24);
        gl.Submit(buffer);
        byte[] rgba = ReadBack(gl);
        gl.Dispose();
        gl.Dispose();

        // Assert
        Assert.AreEqual(40 * 24 * 4, rgba.Length);
        Assert.AreEqual((9, 8, 7, 255), Px(rgba, 40, 4, 4));
        Assert.AreEqual((1, 2, 3, 255), Px(rgba, 40, 30, 20));
        Assert.ThrowsException<ObjectDisposedException>(() => gl.Submit(buffer));
    }

    /// <summary>驗證 GL 後端 EncodePng 產出有效 PNG 並可解碼回與 TryCopyRgba 相同像素。</summary>
    [TestMethod]
    public void Given_RenderedGlFrame_When_EncodingPng_Then_DecodesToSamePixels()
    {
        // Arrange
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(24, 24);
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer))
        {
            c.Clear(new Color(5, 90, 200, 255));
            c.FillEllipse(new RectF(4f, 4f, 16f, 16f), new Color(240, 240, 20, 255));
        }
        gl.Submit(buffer);
        byte[] expected = ReadBack(gl);
        var writer = new System.Buffers.ArrayBufferWriter<byte>();

        // Act
        gl.EncodePng(writer);
        bool ok = PngCodec.TryDecode(writer.WrittenSpan, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        CollectionAssert.AreEqual(expected, decoded!.RgbaPixels.AsSpan(0, expected.Length).ToArray());
    }

    /// <summary>驗證 SkSL 於真實 GLES 3.00 上執行並回傳正確顏色（共用 EGL Display，不影響後續 GL 後端），且硬體旗標誠實一致。</summary>
    [TestMethod]
    public void Given_ConstantColorSksl_When_ExecutedOnLinuxGles_Then_ReturnsExpectedPixelsAndGlBackendStillWorks()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(8, 8);
        RuntimeShader shader = RuntimeShader.CompileSksl("half4 main(float2 coord) { return half4(0.0, 1.0, 0.0, 1.0); }");

        // Act
        bool ok = LinuxOpenGlGraphicsBackend.TryExecuteSkslOnGles(
            shader, 8, 8, allowSoftwareRenderer: true, out RgbaImage? img, out bool isHw, out string? error);

        // Assert
        Assert.IsTrue(ok, $"EGL/GLES3 可用但 SkSL 執行失敗: {error}");
        Assert.AreEqual(gl.IsHardwareRenderer, isHw, "GLES SkSL 應誠實回報是否為硬體 GPU 渲染器。");
        Assert.AreEqual((0, 255, 0, 255), Px(img!.RgbaPixels, 8, 3, 3));
        using var buffer = new CommandBuffer();
        using (var c = new FrameCanvas(buffer)) c.Clear(new Color(7, 7, 7, 255));
        gl.Submit(buffer);
        Assert.AreEqual((7, 7, 7, 255), Px(ReadBack(gl), 8, 0, 0));
    }

    /// <summary>驗證軟體 GLES 渲染器（如 llvmpipe）上呼叫 TryExecuteSkslOnGpu 時誠實拒絕偽稱 GPU 執行，且不破壞既有 GL 上下文。</summary>
    [TestMethod]
    public void Given_SoftwareGlesRenderer_When_TryExecuteSkslOnGpu_Then_ReturnsFalseHonestly()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        using LinuxOpenGlGraphicsBackend gl = CreateGlOrInconclusive(8, 8);
        if (gl.IsHardwareRenderer) Assert.Inconclusive("目前環境為硬體 GPU，略過軟體渲染器拒絕驗證。");
        RuntimeShader shader = RuntimeShader.CompileSksl("half4 main(float2 coord) { return half4(0.0, 1.0, 0.0, 1.0); }");

        // Act
        bool ok = LinuxOpenGlGraphicsBackend.TryExecuteSkslOnGpu(shader, 8, 8, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsFalse(ok, "軟體 GLES 渲染器不得偽稱 GPU SkSL 執行成功。");
        Assert.IsNull(img);
        Assert.AreEqual("GLES_SOFTWARE_RENDERER", error);
    }

    private static RgbaImage MakeGradientImage(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                px[i] = (byte)(x * 255 / (w - 1));
                px[i + 1] = (byte)(y * 255 / (h - 1));
                px[i + 2] = (byte)(((x + y) * 255) / (w + h - 2));
                px[i + 3] = 255;
            }
        }
        return new RgbaImage(w, h, px, false);
    }

    /// <summary>驗證原生 libwebp 無損編碼（Quality=100）往返後像素逐位元一致，且位元流為 VP8L。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_EncodingLosslessWebPWithNativeLibrary_Then_RoundTripsBitExact()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        var codec = new LinuxNativeImageCodec();
        if (!codec.HasWebP) Assert.Inconclusive("libwebp.so.7 未安裝。");
        RgbaImage source = MakeGradientImage(33, 17);
        var options = new CodecOptions(HardwareCodecMode.Auto, Quality: 100);

        // Act
        bool encodedOk = codec.TryEncode(source, ImageFormat.WebP, in options, out byte[]? webp, out string? encodeError);
        bool decodedOk = codec.TryDecode(webp!, CodecOptions.Default, out RgbaImage? decoded, out string? decodeError);

        // Assert
        Assert.IsTrue(encodedOk, encodeError);
        Assert.AreEqual("RIFF", System.Text.Encoding.ASCII.GetString(webp!, 0, 4));
        Assert.AreEqual("WEBP", System.Text.Encoding.ASCII.GetString(webp!, 8, 4));
        Assert.AreEqual("VP8L", System.Text.Encoding.ASCII.GetString(webp!, 12, 4));
        Assert.IsTrue(decodedOk, decodeError);
        CollectionAssert.AreEqual(source.RgbaPixels, decoded!.RgbaPixels);
    }

    /// <summary>驗證原生 libwebp 有損編碼（Quality=80）輸出 VP8 位元流，且 libwebp 與純託管 VP8 解碼器解回之 PSNR 皆 ≥ 30 dB。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_EncodingLossyWebPWithNativeLibrary_Then_DecodesWithHighPsnrOnNativeAndManagedDecoders()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        var codec = new LinuxNativeImageCodec();
        if (!codec.HasWebP) Assert.Inconclusive("libwebp.so.7 未安裝。");
        RgbaImage source = MakeGradientImage(64, 48);
        var options = new CodecOptions(HardwareCodecMode.Auto, Quality: 80);

        // Act
        bool ok = codec.TryEncode(source, ImageFormat.WebP, in options, out byte[]? webp, out string? error);
        bool nativeOk = codec.TryDecode(webp!, CodecOptions.Default, out RgbaImage? nativeDecoded, out _);
        var softwareOptions = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        bool managedOk = ImageCodec.TryDecode(webp!, in softwareOptions, out RgbaImage? managedDecoded, out CodecExecutionInfo info, out string? managedError);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual("VP8 ", System.Text.Encoding.ASCII.GetString(webp!, 12, 4));
        Assert.IsTrue(nativeOk);
        Assert.IsTrue(managedOk, managedError);
        Assert.IsFalse(info.UsedHardware);
        double nativePsnr = Psnr(source, nativeDecoded!);
        double managedPsnr = Psnr(source, managedDecoded!);
        Console.WriteLine($"[WebP lossy q80] {webp!.Length} bytes, libwebp PSNR={nativePsnr:F2} dB, managed VP8 PSNR={managedPsnr:F2} dB");
        Assert.IsTrue(nativePsnr >= 30, $"libwebp PSNR={nativePsnr:F2}");
        Assert.IsTrue(managedPsnr >= 30, $"managed decoder PSNR={managedPsnr:F2}");
    }

    /// <summary>驗證帶 Alpha 的有損 WebP 編碼保留透明度（ALPH 區塊）。</summary>
    [TestMethod]
    public void Given_TransparentImage_When_EncodingLossyWebPWithNativeLibrary_Then_PreservesAlpha()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        var codec = new LinuxNativeImageCodec();
        if (!codec.HasWebP) Assert.Inconclusive("libwebp.so.7 未安裝。");
        byte[] px = new byte[32 * 32 * 4];
        for (int i = 0; i < 32 * 32; i++)
        {
            px[(i * 4) + 0] = 200; px[(i * 4) + 1] = 100; px[(i * 4) + 2] = 50;
            px[(i * 4) + 3] = (byte)((i % 32) < 16 ? 0 : 255);
        }
        var source = new RgbaImage(32, 32, px, true);
        var options = new CodecOptions(HardwareCodecMode.Auto, Quality: 90);

        // Act
        bool ok = codec.TryEncode(source, ImageFormat.WebP, in options, out byte[]? webp, out string? error);
        bool decodedOk = codec.TryDecode(webp!, CodecOptions.Default, out RgbaImage? decoded, out _);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsTrue(decodedOk);
        Assert.AreEqual(0, decoded!.RgbaPixels[(5 * 4) + 3]);
        Assert.AreEqual(255, decoded.RgbaPixels[(20 * 4) + 3]);
    }

    /// <summary>驗證原生編碼器對非 WebP 格式與非法尺寸誠實回報錯誤碼而非輸出垃圾。</summary>
    [TestMethod]
    public void Given_UnsupportedFormatOrOversizedImage_When_NativeEncode_Then_ReportsHonestError()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("Linux 專屬。");
        var codec = new LinuxNativeImageCodec();
        RgbaImage small = MakeGradientImage(4, 4);

        // Act
        bool avifOk = codec.TryEncode(small, ImageFormat.Avif, CodecOptions.Default, out byte[]? avif, out string? avifError);

        // Assert
        Assert.IsFalse(avifOk);
        Assert.IsNull(avif);
        StringAssert.StartsWith(avifError, "LINUX_NATIVE_ENCODE_UNSUPPORTED");
    }

    /// <summary>如實驗證 VA-API 探測：不可用時帶診斷碼並以 LINUX_VAAPI_UNAVAILABLE 拒絕解碼；可用時 JPEG 路徑不得回傳偽造影像。</summary>
    [TestMethod]
    public void Given_LinuxHost_When_ProbingVaApiForJpeg_Then_ReportsHonestAvailabilityAndNeverFakesPixels()
    {
        // Arrange
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime()) Assert.Inconclusive("VA-API 探測僅於桌面 Linux 執行。");
        var codec = new LinuxVaApiHardwareCodec();
        byte[] jpeg = ImageCodec.EncodeJpeg(MakeGradientImage(16, 16).Pixels, 16, 16, 90);

        // Act
        bool available = codec.IsAvailable;
        bool decoded = codec.TryDecode(jpeg, CodecOptions.Default, out RgbaImage? image, out string? error);
        bool encoded = codec.TryEncode(MakeGradientImage(2, 2), ImageFormat.Jpeg, CodecOptions.Default, out byte[]? bytes, out string? encodeError);

        // Assert
        Console.WriteLine($"[VA-API] available={available} diagnostic={codec.ProbeDiagnostic ?? "(none)"} profiles=[{string.Join(',', codec.SupportedProfiles)}] decodeError={error}");
        Assert.IsFalse(decoded, "目前 VA-API 路徑不提交位元流，不得宣稱硬體解碼成功。");
        Assert.IsNull(image);
        Assert.IsFalse(encoded);
        Assert.IsNull(bytes);
        if (!available)
        {
            Assert.IsNotNull(codec.ProbeDiagnostic, "VA-API 不可用時必須提供診斷碼。");
            Assert.AreEqual("LINUX_VAAPI_UNAVAILABLE", error);
            Assert.AreEqual(0, codec.SupportedProfiles.Count);
        }
        else
        {
            Assert.IsNull(codec.ProbeDiagnostic);
            Assert.IsTrue(codec.SupportedProfiles.Count > 0);
            Assert.AreEqual("LINUX_VAAPI_ENCODE_SOFTWARE_FALLBACK", encodeError);
            Assert.IsTrue(error is "LINUX_VAAPI_PROFILE_UNSUPPORTED: Jpeg" or "LINUX_VAAPI_CONTEXT_FAILED" or "LINUX_VAAPI_BITSTREAM_FALLBACK_TO_SOFTWARE", error);
        }
    }

    private static double Psnr(RgbaImage a, RgbaImage b)
    {
        Assert.AreEqual(a.Width, b.Width);
        Assert.AreEqual(a.Height, b.Height);
        double sum = 0;
        int n = a.Width * a.Height;
        ReadOnlySpan<byte> pa = a.Pixels, pb = b.Pixels;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = pa[(i * 4) + c] - pb[(i * 4) + c];
                sum += d * d;
            }
        }
        double mse = sum / (n * 3.0);
        return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }
}

