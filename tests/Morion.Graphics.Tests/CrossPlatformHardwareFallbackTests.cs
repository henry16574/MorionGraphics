using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 跨平台硬體加速與純軟體自動回退單元測試：
/// 涵蓋 <see cref="SkslCrossCompiler"/> 全目標語言轉譯、
/// <see cref="GpuSkslExecutor"/> 統一調度與回退、
/// <see cref="LinuxVaApiHardwareCodec"/> 與 <see cref="LinuxVulkanGraphicsBackendFactory"/> 測試接縫、
/// 以及 <see cref="HardwareAcceleration.GetCapabilities"/> 與 <see cref="GraphicsSurface.Create"/> 安全回退機制。
/// </summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise platform backends on any OS.")]
public sealed class CrossPlatformHardwareFallbackTests
{
    private const string SampleSksl = """
        uniform float4 u_color;
        half4 main(float2 coord) {
            float t = clamp(coord.x / 64.0, 0.0, 1.0);
            return half4(u_color.r * t, u_color.g, u_color.b, 1.0);
        }
        """;

    private sealed class TestableLinuxVaApiCodec(
        bool isLinux,
        bool probeSuccess,
        int[] probedProfiles) : LinuxVaApiHardwareCodec
    {
        protected override bool IsLinuxPlatform() => isLinux;

        protected override bool TryProbeVaApiProfiles(out int[] profiles)
        {
            profiles = probedProfiles;
            return probeSuccess;
        }
    }

    private sealed class TestableLinuxVulkanBackendFactory(
        bool isLinux,
        bool probeSuccess,
        uint deviceCount,
        IGraphicsBackend? fakeBackend = null,
        Exception? createException = null) : LinuxVulkanGraphicsBackendFactory
    {
        protected override bool IsLinuxPlatform() => isLinux;

        protected override bool TryProbeVulkanDevice(out uint count)
        {
            count = deviceCount;
            return probeSuccess;
        }

        protected override IGraphicsBackend CreateVulkanBackend(int width, int height)
        {
            if (createException is not null) throw createException;
            return fakeBackend ?? base.CreateVulkanBackend(width, height);
        }
    }

    private sealed class TestableLinuxHardwareBackendFactory(
        IHardwareGraphicsBackendFactory vulkanFactory,
        IHardwareGraphicsBackendFactory eglFactory)
        : LinuxHardwareGraphicsBackendFactory(vulkanFactory, eglFactory);

    /// <summary>驗證 SkslCrossCompiler 針對 HLSL 目標成功產生 cbuffer 與像素著色器程式碼。</summary>
    [TestMethod]
    public void Given_RuntimeShader_When_TranspilingToHlsl_Then_EmitsCbufferAndEntrypoint()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);
        shader.SetUniform("u_color", 0.8f, 0.3f, 0.1f, 1f);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string src, out List<string> uniforms, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        StringAssert.Contains(src, "cbuffer MorionUniforms");
        CollectionAssert.Contains(uniforms, "u_color");
    }

    /// <summary>驗證 SkslCrossCompiler 針對 macOS Metal (MSL) 目標成功產生 fragment stage 程式碼。</summary>
    [TestMethod]
    public void Given_RuntimeShader_When_TranspilingToMsl_Then_EmitsMetalFragmentShader()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Msl, out string src, out List<string> uniforms, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        StringAssert.Contains(src, "using namespace metal;");
        StringAssert.Contains(src, "fragment float4 PSMain");
        CollectionAssert.Contains(uniforms, "u_color");
    }

    /// <summary>驗證 SkslCrossCompiler 針對 Linux OpenGL ES 3.00 目標成功產生 GLSL ES 300 程式碼。</summary>
    [TestMethod]
    public void Given_RuntimeShader_When_TranspilingToGlslEs300_Then_EmitsVersion300Es()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.GlslEs300, out string src, out _, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        StringAssert.Contains(src, "#version 300 es");
        StringAssert.Contains(src, "precision highp float;");
    }

    /// <summary>驗證 SkslCrossCompiler 針對 Vulkan 450 目標成功產生 layout(set=0, binding=0) UBO。</summary>
    [TestMethod]
    public void Given_RuntimeShader_When_TranspilingToGlslVulkan450_Then_EmitsVulkan450Ubo()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.GlslVulkan450, out string src, out _, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        StringAssert.Contains(src, "#version 450");
        StringAssert.Contains(src, "layout(std140, binding = 0) uniform MorionUniforms");
    }

    /// <summary>驗證 SkslCrossCompiler 對未定義的列舉目標值拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidTargetLanguage_When_TranspilingSksl_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);
        var invalidTarget = (SkslTargetLanguage)99;

        // Act
        Action act = () => _ = SkslCrossCompiler.TryTranspile(shader, invalidTarget, out _, out _, out _);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 SkslCrossCompiler 對含有子著色器之 RuntimeShader 回報需由 CPU 軟體回退。</summary>
    [TestMethod]
    public void Given_RuntimeShaderWithChildShader_When_TranspilingSksl_Then_ReturnsFalseWithChildFallbackError()
    {
        // Arrange
        var child = new LinearGradientShader(new PointF(0, 0), new PointF(16, 16), [new(0, Color.Rgb(255, 0, 0)), new(1, Color.Rgb(0, 0, 255))]);
        RuntimeShader shader = RuntimeShader.CompileSksl("""
            uniform shader u_grad;
            half4 main(float2 coord) {
                return u_grad.eval(coord);
            }
            """);
        shader.SetChild("u_grad", child);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Msl, out _, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("SKSL_CHILD_SHADER_REQUIRES_CPU_FALLBACK", error);
    }

    /// <summary>驗證關閉硬體渲染開關且允許軟體回退時，GpuSkslExecutor 無縫以軟體模式渲染並傳回有效影像。</summary>
    [TestMethod]
    public void Given_HardwareDisabledWithFallback_When_ExecutingGpuSksl_Then_RendersSoftwareImage()
    {
        // Arrange
        bool prev = HardwareAcceleration.EnableHardwareRendering;
        HardwareAcceleration.EnableHardwareRendering = false;
        try
        {
            RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);
            shader.SetUniform("u_color", 1f, 0.5f, 0.25f, 1f);

            // Act
            bool ok = GpuSkslExecutor.TryExecuteSksl(
                shader, 16, 16, out RgbaImage? img, out string backendName, out bool usedGpu, out string? error, allowSoftwareFallback: true);

            // Assert
            Assert.IsTrue(ok);
            Assert.IsNotNull(img);
            Assert.IsFalse(usedGpu);
            Assert.AreEqual("Morion.Graphics.Software", backendName);
            Assert.IsNull(error);
            Assert.AreEqual(16, img.Width);
            Assert.AreEqual(16, img.Height);
        }
        finally
        {
            HardwareAcceleration.EnableHardwareRendering = prev;
        }
    }

    /// <summary>驗證關閉硬體渲染開關且停用軟體回退時，GpuSkslExecutor 回傳 false 與 HARDWARE_RENDERING_DISABLED 錯誤碼。</summary>
    [TestMethod]
    public void Given_HardwareDisabledWithoutFallback_When_ExecutingGpuSksl_Then_ReturnsDisabledError()
    {
        // Arrange
        bool prev = HardwareAcceleration.EnableHardwareRendering;
        HardwareAcceleration.EnableHardwareRendering = false;
        try
        {
            RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

            // Act
            bool ok = GpuSkslExecutor.TryExecuteSksl(
                shader, 8, 8, out RgbaImage? img, out string backendName, out bool usedGpu, out string? error, allowSoftwareFallback: false);

            // Assert
            Assert.IsFalse(ok);
            Assert.IsNull(img);
            Assert.IsFalse(usedGpu);
            Assert.AreEqual("None", backendName);
            Assert.AreEqual("HARDWARE_RENDERING_DISABLED", error);
        }
        finally
        {
            HardwareAcceleration.EnableHardwareRendering = prev;
        }
    }

    /// <summary>驗證 GpuSkslExecutor 對無效寬高參數回傳 false 與 INVALID_ARGS。</summary>
    [TestMethod]
    public void Given_NonPositiveDimensions_When_ExecutingGpuSksl_Then_ReturnsInvalidArgsError()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = GpuSkslExecutor.TryExecuteSksl(
            shader, 0, 16, out RgbaImage? img, out string backendName, out bool usedGpu, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsFalse(usedGpu);
        Assert.AreEqual("None", backendName);
        Assert.AreEqual("INVALID_ARGS", error);
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 於非 Linux 平台回報 IsAvailable 為 false。</summary>
    [TestMethod]
    public void Given_NonLinuxPlatform_When_CheckingLinuxVaApiIsAvailable_Then_ReturnsFalse()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: false, probeSuccess: true, probedProfiles: [14, 17, 32]);

        // Act
        bool available = codec.IsAvailable;

        // Assert
        Assert.IsFalse(available);
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 於非 Linux 平台呼叫 TryDecode 回報 LINUX_VAAPI_UNAVAILABLE。</summary>
    [TestMethod]
    public void Given_NonLinuxPlatform_When_CallingLinuxVaApiTryDecode_Then_ReturnsUnavailableError()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: false, probeSuccess: true, probedProfiles: [14, 17, 32]);

        // Act
        bool decoded = codec.TryDecode([0xFF, 0xD8, 0xFF, 0xE0], CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(decoded);
        Assert.IsNull(img);
        Assert.AreEqual("LINUX_VAAPI_UNAVAILABLE", err);
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 缺少 JPEG Profile 時安全觸發軟體回退。</summary>
    [TestMethod]
    public void Given_MissingVaApiProfile_When_DecodingJpeg_Then_ReturnsProfileUnsupported()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: true, probeSuccess: true, probedProfiles: [17]);
        byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

        // Act
        bool ok = codec.TryDecode(jpegHeader, CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "LINUX_VAAPI_PROFILE_UNSUPPORTED: Jpeg");
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 缺少 HEVC Profile 時安全觸發軟體回退。</summary>
    [TestMethod]
    public void Given_MissingVaApiProfile_When_DecodingHeif_Then_ReturnsProfileUnsupported()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: true, probeSuccess: true, probedProfiles: [14]);
        byte[] fakeHeic = [0x00, 0x00, 0x00, 0x0C, 0x66, 0x74, 0x79, 0x70, 0x68, 0x65, 0x69, 0x63];

        // Act
        bool ok = codec.TryDecode(fakeHeic, CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "LINUX_VAAPI_PROFILE_UNSUPPORTED: Heif");
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 缺少 AV1 Profile 時安全觸發軟體回退。</summary>
    [TestMethod]
    public void Given_MissingVaApiProfile_When_DecodingAvif_Then_ReturnsProfileUnsupported()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: true, probeSuccess: true, probedProfiles: [14]);
        byte[] fakeAvif = [0x00, 0x00, 0x00, 0x0C, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66];

        // Act
        bool ok = codec.TryDecode(fakeAvif, CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "LINUX_VAAPI_PROFILE_UNSUPPORTED: Avif");
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 對不支援的 PNG 格式回傳 LINUX_VAAPI_UNSUPPORTED_FORMAT。</summary>
    [TestMethod]
    public void Given_UnsupportedPngFormat_When_CallingLinuxVaApiTryDecode_Then_ReturnsUnsupportedFormat()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: true, probeSuccess: true, probedProfiles: [14, 17, 32]);
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        // Act
        bool ok = codec.TryDecode(pngHeader, CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(err);
        StringAssert.Contains(err, "LINUX_VAAPI_UNSUPPORTED_FORMAT: Png");
    }

    /// <summary>驗證 LinuxVaApiHardwareCodec 呼叫 TryEncode 時安全回報 LINUX_VAAPI_ENCODE_SOFTWARE_FALLBACK。</summary>
    [TestMethod]
    public void Given_LinuxVaApiCodec_When_CallingTryEncode_Then_ReturnsSoftwareFallbackStatus()
    {
        // Arrange
        var codec = new TestableLinuxVaApiCodec(isLinux: true, probeSuccess: true, probedProfiles: [14, 17, 32]);
        var img = new RgbaImage(2, 2, new byte[16]);

        // Act
        bool ok = codec.TryEncode(img, ImageFormat.Jpeg, CodecOptions.Default, out byte[]? encoded, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(encoded);
        Assert.AreEqual("LINUX_VAAPI_ENCODE_SOFTWARE_FALLBACK", err);
    }

    /// <summary>驗證 LinuxVulkanGraphicsBackendFactory 在建立 Vulkan 後端拋出例外時安全捕捉並回傳 false。</summary>
    [TestMethod]
    public void Given_VulkanBackendCreateThrows_When_TryingCreateBackend_Then_ReturnsFalseSafely()
    {
        // Arrange
        var factory = new TestableLinuxVulkanBackendFactory(
            isLinux: true, probeSuccess: true, deviceCount: 1, createException: new InvalidOperationException("No ICD"));

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? backend);

        // Assert
        Assert.IsTrue(factory.IsAvailable);
        Assert.AreEqual(1u, factory.PhysicalDeviceCount);
        Assert.IsFalse(ok);
        Assert.IsNull(backend);
    }

    /// <summary>驗證 LinuxHardwareGraphicsBackendFactory 於 Vulkan 不可用時自動降級委派至 EGL 後端。</summary>
    [TestMethod]
    public void Given_VulkanUnavailableAndEglAvailable_When_CreatingLinuxBackend_Then_FallsBackToEgl()
    {
        // Arrange
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(false);

        var eglBackend = Substitute.For<IGraphicsBackend>();
        eglBackend.BackendName.Returns("Linux.EGL.GLES3");

        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(true);
        egl.BackendName.Returns("Linux.OpenGL.EGL");
        egl.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(call =>
        {
            call[2] = eglBackend;
            return true;
        });

        var factory = new TestableLinuxHardwareBackendFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? created);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreSame(eglBackend, created);
        Assert.AreEqual("Linux.OpenGL.EGL", factory.BackendName);
    }

    /// <summary>驗證 LinuxHardwareGraphicsBackendFactory 於 Vulkan 與 EGL 皆可用時優先採用 Vulkan 後端。</summary>
    [TestMethod]
    public void Given_VulkanAvailable_When_CreatingLinuxBackend_Then_PrefersVulkanOverEgl()
    {
        // Arrange
        var vulkanBackend = Substitute.For<IGraphicsBackend>();
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(true);
        vulkan.BackendName.Returns("Linux.Vulkan.GPU");
        vulkan.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(call =>
        {
            call[2] = vulkanBackend;
            return true;
        });

        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(true);
        egl.BackendName.Returns("Linux.OpenGL.EGL");

        var factory = new TestableLinuxHardwareBackendFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? created);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreSame(vulkanBackend, created);
        Assert.AreEqual("Linux.Vulkan.GPU", factory.BackendName);
        egl.DidNotReceiveWithAnyArgs().TryCreateBackend(default, default, out _);
    }

    /// <summary>驗證 LinuxHardwareGraphicsBackendFactory 於 Vulkan 與 EGL 皆不可用時正確回報不可用。</summary>
    [TestMethod]
    public void Given_VulkanAndEglBothUnavailable_When_CheckingLinuxBackendFactory_Then_ReportsUnavailable()
    {
        // Arrange
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(false);
        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(false);
        var factory = new TestableLinuxHardwareBackendFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? created);

        // Assert
        Assert.IsFalse(factory.IsAvailable);
        Assert.IsFalse(ok);
        Assert.IsNull(created);
        Assert.AreEqual("Linux.GPU.Unavailable", factory.BackendName);
    }

    /// <summary>驗證 HardwareAcceleration.GetCapabilities 正確反映當前系統純軟體回退就緒狀態。</summary>
    [TestMethod]
    public void Given_HardwareAcceleration_When_GetCapabilitiesCalled_Then_ReportsSoftwareFallbackReady()
    {
        // Arrange & Act
        HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();

        // Assert
        Assert.IsTrue(caps.SoftwareFallbackReady);
        Assert.IsFalse(string.IsNullOrWhiteSpace(caps.Platform));
    }

    /// <summary>驗證硬體後端工廠於 GraphicsSurface.Create 時拋出例外會安全回退至純軟體光柵管線。</summary>
    [TestMethod]
    public void Given_ThrowingHardwareBackendFactory_When_GraphicsSurfaceCreatedWithHardware_Then_FallsBackToSoftwareSafely()
    {
        // Arrange
        IHardwareGraphicsBackendFactory? prevFactory = HardwareAcceleration.GetBackendFactory();
        bool prevHw = HardwareAcceleration.EnableHardwareRendering;
        var faulty = Substitute.For<IHardwareGraphicsBackendFactory>();
        faulty.IsAvailable.Returns(true);
        faulty.BackendName.Returns("Faulty.GPU");
        faulty.TryCreateBackend(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<IGraphicsBackend?>())
            .Returns(_ => throw new InvalidOperationException("Simulated GPU init failure"));

        HardwareAcceleration.RegisterGraphicsBackendFactory(faulty);
        HardwareAcceleration.EnableHardwareRendering = true;
        try
        {
            // Act
            using GraphicsSurface surface = GraphicsSurface.Create(32, 32, useHardware: true);

            // Assert
            Assert.IsNotNull(surface);
            Assert.AreEqual("Morion.Graphics.Software", surface.BackendName);
        }
        finally
        {
            HardwareAcceleration.RegisterGraphicsBackendFactory(prevFactory);
            HardwareAcceleration.EnableHardwareRendering = prevHw;
        }
    }

    /// <summary>驗證 LinuxOpenGlGraphicsBackend 垂直翻轉 glReadPixels 由下而上緩衝區時，偶數／奇數列皆精確對調而不破壞中間列。</summary>
    [TestMethod]
    public void Given_OddHeightRgbaBuffer_When_FlippingGlesRowsVertically_Then_SwapsTopAndBottomRowsKeepingMiddleRowIntact()
    {
        // Arrange: 2x3 RGBA buffer (bottom-up from GLES -> red bottom row, green mid row, blue top row)
        byte[] rgba =
        [
            255, 0, 0, 255,   255, 0, 0, 255,   // row 0 (bottom in GL)
            0, 255, 0, 255,   0, 255, 0, 255,   // row 1 (middle)
            0, 0, 255, 255,   0, 0, 255, 255    // row 2 (top in GL)
        ];

        // Act
        LinuxOpenGlGraphicsBackend.FlipRgbaRowsVertically(rgba, 2, 3);

        // Assert
        Assert.AreEqual(255, rgba[2]);  // new row 0 is blue (top)
        Assert.AreEqual(255, rgba[9]);  // row 1 remains green
        Assert.AreEqual(255, rgba[16]); // new row 2 is red (bottom)
    }

    /// <summary>驗證 FontRegistry 可遞迴掃描 Linux 巢狀子目錄（如 /usr/share/fonts/truetype/dejavu/）內之字型。</summary>
    [TestMethod]
    public void Given_NestedLinuxFontSubdirectories_When_DiscoveringFonts_Then_FindsSubdirectoryTrueTypeFonts()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), $"morion_fonts_{Guid.NewGuid():N}");
        string nestedDir = Path.Combine(root, "truetype", "dejavu");
        Directory.CreateDirectory(nestedDir);
        string fontPath = Path.Combine(nestedDir, "DejaVuMock.ttf");
        try
        {
            byte[] nameBytes = Encoding.BigEndianUnicode.GetBytes("DejaVuMock");
            int os2Off = 44;
            int nameOff = os2Off + 64;
            int nameHeaderAndRec = 6 + 12;
            byte[] sfnt = new byte[nameOff + nameHeaderAndRec + nameBytes.Length];
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), 2);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(12, 4), 0x4F532F32u); // OS/2
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(20, 4), (uint)os2Off);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(24, 4), 64u);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(28, 4), 0x6E616D65u); // name
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(36, 4), (uint)nameOff);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(40, 4), (uint)(nameHeaderAndRec + nameBytes.Length));
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(os2Off + 4, 2), 400);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(os2Off + 6, 2), 5);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(nameOff + 2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(nameOff + 4, 2), (ushort)nameHeaderAndRec);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(nameOff + 6, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(nameOff + 12, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(nameOff + 14, 2), (ushort)nameBytes.Length);
            nameBytes.CopyTo(sfnt, nameOff + nameHeaderAndRec);
            File.WriteAllBytes(fontPath, sfnt);

            var reg = new FontRegistry(discoverSystemFonts: false);

            // Act
            int added = reg.DiscoverDirectoryCandidates(root);

            // Assert
            Assert.AreEqual(1, added);
            CollectionAssert.Contains((System.Collections.ICollection)reg.GetInstalledFamilies(), "DejaVuMock");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>驗證跨平台（Windows / Linux / macOS）註冊硬體加速後建立硬體畫布繪圖並讀回像素，於有硬體或軟體回退模式下皆能正確產出像素。</summary>
    [TestMethod]
    public void Given_DefaultHardwareBootstrap_When_DrawingOnHardwareSurface_Then_RendersExpectedPixelsCrossPlatform()
    {
        // Arrange
        bool prevHw = HardwareAcceleration.EnableHardwareRendering;
        HardwareAccelerationBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
        byte[] pixels = new byte[64 * 64 * 4];
        try
        {
            // Act
            using GraphicsSurface surface = GraphicsSurface.CreateHardware(64, 64);
            using (FrameCanvas canvas = surface.BeginFrame())
            {
                canvas.Clear(Color.Rgb(10, 20, 40));
                canvas.FillRoundRect(new RectF(10f, 10f, 44f, 44f), 6f, Color.Rgb(64, 180, 255));
            }
            bool copied = surface.TryCopyRgba(pixels);

            // Assert
            Assert.IsTrue(copied);
            Assert.IsFalse(string.IsNullOrWhiteSpace(surface.BackendName));
            Assert.AreEqual(10, pixels[0]);
            Assert.AreEqual(20, pixels[1]);
            Assert.AreEqual(40, pixels[2]);
            int centerOff = ((32 * 64) + 32) * 4;
            Assert.IsTrue(pixels[centerOff + 2] > 40);
        }
        finally
        {
            HardwareAcceleration.EnableHardwareRendering = prevHw;
        }
    }
}
