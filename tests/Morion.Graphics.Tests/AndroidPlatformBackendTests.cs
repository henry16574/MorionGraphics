using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// Android 平台後端工廠、原生編解碼映射、<see cref="AndroidNativeWindowSurfacePresenter"/> 與字型回退單元測試。
/// 透過 Extract-and-Override 測試接縫與 NSubstitute 驗證所有分支、正反路徑與邊界例外。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise Android backend classes on any host OS.")]
public sealed class AndroidPlatformBackendTests
{
    private sealed class TestableAndroidVulkanFactory(
        bool isAndroid,
        bool probeSuccess,
        uint deviceCount,
        IGraphicsBackend? fakeBackend = null,
        Exception? createException = null) : AndroidVulkanGraphicsBackendFactory
    {
        protected override bool IsAndroidPlatform() => isAndroid;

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

    private sealed class TestableAndroidOpenGlFactory(
        bool isAndroid,
        bool probeSuccess,
        IGraphicsBackend? fakeBackend = null,
        Exception? createException = null) : AndroidOpenGlGraphicsBackendFactory
    {
        protected override bool IsAndroidPlatform() => isAndroid;

        protected override bool TryProbeEglContext() => probeSuccess;

        protected override IGraphicsBackend CreateEglBackend(int width, int height)
        {
            if (createException is not null) throw createException;
            return fakeBackend ?? base.CreateEglBackend(width, height);
        }
    }

    private sealed class TestableAndroidHardwareFactory(
        IHardwareGraphicsBackendFactory vulkanFactory,
        IHardwareGraphicsBackendFactory eglFactory)
        : AndroidHardwareGraphicsBackendFactory(vulkanFactory, eglFactory);

    private sealed class TestableAndroidImageDecoderCodec(
        bool isAndroid,
        bool nativeAvailable) : AndroidImageDecoderCodec
    {
        protected override bool IsAndroidPlatform() => isAndroid;

        protected override bool TryProbeNativeLibrary() => nativeAvailable;
    }

    #region Android GPU 工廠測試

    /// <summary>驗證於非 Android 平台時 AndroidVulkanGraphicsBackendFactory 回報不可用。</summary>
    [TestMethod]
    public void Given_NonAndroidPlatform_When_CheckingAndroidVulkanIsAvailable_Then_ReturnsFalse()
    {
        // Arrange
        var factory = new TestableAndroidVulkanFactory(isAndroid: false, probeSuccess: true, deviceCount: 1);

        // Act
        bool available = factory.IsAvailable;

        // Assert
        Assert.IsFalse(available);
    }

    /// <summary>驗證 Vulkan 裝置存在但建立後端拋出例外時，AndroidVulkanGraphicsBackendFactory 安全捕捉並回傳 false。</summary>
    [TestMethod]
    public void Given_VulkanCreateThrows_When_TryingCreateAndroidVulkanBackend_Then_ReturnsFalseSafely()
    {
        // Arrange
        var factory = new TestableAndroidVulkanFactory(
            isAndroid: true, probeSuccess: true, deviceCount: 1, createException: new InvalidOperationException("No Vulkan ICD"));

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? backend);

        // Assert
        Assert.IsTrue(factory.IsAvailable);
        Assert.AreEqual(1u, factory.PhysicalDeviceCount);
        Assert.IsFalse(ok);
        Assert.IsNull(backend);
    }

    /// <summary>驗證於非 Android 平台時 AndroidOpenGlGraphicsBackendFactory 回報不可用。</summary>
    [TestMethod]
    public void Given_NonAndroidPlatform_When_CheckingAndroidOpenGlIsAvailable_Then_ReturnsFalse()
    {
        // Arrange
        var factory = new TestableAndroidOpenGlFactory(isAndroid: false, probeSuccess: true);

        // Act
        bool available = factory.IsAvailable;

        // Assert
        Assert.IsFalse(available);
    }

    /// <summary>驗證 EGL 建立後端拋出 InvalidOperationException 時，AndroidOpenGlGraphicsBackendFactory 安全回傳 false。</summary>
    [TestMethod]
    public void Given_EglCreateThrows_When_TryingCreateAndroidOpenGlBackend_Then_ReturnsFalseSafely()
    {
        // Arrange
        var factory = new TestableAndroidOpenGlFactory(
            isAndroid: true, probeSuccess: true, createException: new InvalidOperationException("EGL failed"));

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? backend);

        // Assert
        Assert.IsTrue(factory.IsAvailable);
        Assert.IsFalse(ok);
        Assert.IsNull(backend);
    }

    /// <summary>驗證 AndroidHardwareGraphicsBackendFactory 在 Vulkan 與 EGL 皆可用時優先採用 Vulkan 後端。</summary>
    [TestMethod]
    public void Given_VulkanAndEglBothAvailable_When_CreatingAndroidBackend_Then_PrefersVulkan()
    {
        // Arrange
        var vulkanBackend = Substitute.For<IGraphicsBackend>();
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(true);
        vulkan.BackendName.Returns("Android.Vulkan.GPU");
        vulkan.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(call =>
        {
            call[2] = vulkanBackend;
            return true;
        });

        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(true);
        egl.BackendName.Returns("Android.EGL.GLES3");

        var factory = new TestableAndroidHardwareFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? created);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreSame(vulkanBackend, created);
        Assert.AreEqual("Android.Vulkan.GPU", factory.BackendName);
        egl.DidNotReceiveWithAnyArgs().TryCreateBackend(default, default, out _);
    }

    /// <summary>驗證 AndroidHardwareGraphicsBackendFactory 在 Vulkan 不可用時自動降級至 EGL 後端。</summary>
    [TestMethod]
    public void Given_VulkanUnavailableAndEglAvailable_When_CreatingAndroidBackend_Then_FallsBackToEgl()
    {
        // Arrange
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(false);

        var eglBackend = Substitute.For<IGraphicsBackend>();
        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(true);
        egl.BackendName.Returns("Android.EGL.GLES3");
        egl.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(call =>
        {
            call[2] = eglBackend;
            return true;
        });

        var factory = new TestableAndroidHardwareFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? created);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreSame(eglBackend, created);
        Assert.AreEqual("Android.EGL.GLES3", factory.BackendName);
    }

    /// <summary>驗證 AndroidHardwareGraphicsBackendFactory 在 Vulkan 建立失敗時自動降級至 EGL 後端。</summary>
    [TestMethod]
    public void Given_VulkanCreateFailsAndEglAvailable_When_CreatingAndroidBackend_Then_FallsBackToEgl()
    {
        // Arrange
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(true);
        vulkan.BackendName.Returns("Android.Vulkan.GPU");
        vulkan.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(false);

        var eglBackend = Substitute.For<IGraphicsBackend>();
        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(true);
        egl.BackendName.Returns("Android.EGL.GLES3");
        egl.TryCreateBackend(64, 64, out Arg.Any<IGraphicsBackend?>()).Returns(call =>
        {
            call[2] = eglBackend;
            return true;
        });

        var factory = new TestableAndroidHardwareFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(64, 64, out IGraphicsBackend? created);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreSame(eglBackend, created);
    }

    /// <summary>驗證 AndroidHardwareGraphicsBackendFactory 在 Vulkan 與 EGL 皆不可用時回報 Android.GPU.Unavailable。</summary>
    [TestMethod]
    public void Given_VulkanAndEglBothUnavailable_When_CheckingAndroidHardwareFactory_Then_ReportsUnavailable()
    {
        // Arrange
        var vulkan = Substitute.For<IHardwareGraphicsBackendFactory>();
        vulkan.IsAvailable.Returns(false);
        var egl = Substitute.For<IHardwareGraphicsBackendFactory>();
        egl.IsAvailable.Returns(false);
        var factory = new TestableAndroidHardwareFactory(vulkan, egl);

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? created);

        // Assert
        Assert.IsFalse(factory.IsAvailable);
        Assert.IsFalse(ok);
        Assert.IsNull(created);
        Assert.AreEqual("Android.GPU.Unavailable", factory.BackendName);
    }

    #endregion

    #region AndroidImageDecoderCodec 測試與格式 Switch 全分支覆蓋

    /// <summary>驗證於非 Android 平台時 AndroidImageDecoderCodec.IsAvailable 回傳 false。</summary>
    [TestMethod]
    public void Given_NonAndroidPlatform_When_CheckingAndroidImageDecoderIsAvailable_Then_ReturnsFalse()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: false, nativeAvailable: true);

        // Act
        bool available = codec.IsAvailable;

        // Assert
        Assert.IsFalse(available);
    }

    /// <summary>驗證不可用時呼叫 TryDecode 回傳 ANDROID_NATIVE_CODEC_UNAVAILABLE 錯誤碼。</summary>
    [TestMethod]
    public void Given_UnavailableCodec_When_CallingTryDecode_Then_ReturnsUnavailableError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: false, nativeAvailable: false);

        // Act
        bool ok = codec.TryDecode([0x89, 0x50, 0x4E, 0x47], CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.AreEqual("ANDROID_NATIVE_CODEC_UNAVAILABLE", err);
    }

    /// <summary>驗證空位元組輸入呼叫 TryDecode 時回傳 ANDROID_NATIVE_EMPTY_INPUT。</summary>
    [TestMethod]
    public void Given_EmptyInput_When_CallingTryDecode_Then_ReturnsEmptyInputError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: true, nativeAvailable: true);

        // Act
        bool ok = codec.TryDecode([], CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.AreEqual("ANDROID_NATIVE_EMPTY_INPUT", err);
    }

    /// <summary>驗證 AVIF 輸入在 AndroidImageDecoderCodec 會主動回退至純託管 AV1 解碼器以避免 Android 原生色偏。</summary>
    [TestMethod]
    public void Given_AvifInput_When_CallingTryDecode_Then_ReturnsAvifFallbackError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: true, nativeAvailable: true);
        byte[] fakeAvif = [0x00, 0x00, 0x00, 0x0C, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66];

        // Act
        bool ok = codec.TryDecode(fakeAvif, CodecOptions.Default, out RgbaImage? img, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.AreEqual("ANDROID_NATIVE_AVIF_FALLBACK_TO_MANAGED", err);
    }

    /// <summary>驗證空位元組輸入呼叫 TryDecodeAnimated 時回傳 ANDROID_NATIVE_EMPTY_INPUT。</summary>
    [TestMethod]
    public void Given_EmptyInput_When_CallingTryDecodeAnimated_Then_ReturnsEmptyInputError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: true, nativeAvailable: true);

        // Act
        bool ok = codec.TryDecodeAnimated([], CodecOptions.Default, out AnimatedImage? anim, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(anim);
        Assert.AreEqual("ANDROID_NATIVE_EMPTY_INPUT", err);
    }

    /// <summary>驗證呼叫 TryEncode 傳入 null 影像時拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullImage_When_CallingTryEncode_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: true, nativeAvailable: true);

        // Act
        Action act = () => _ = codec.TryEncode(null!, ImageFormat.Png, CodecOptions.Default, out _, out _);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證不可用時呼叫 TryEncode 回傳 ANDROID_NATIVE_CODEC_UNAVAILABLE。</summary>
    [TestMethod]
    public void Given_UnavailableCodec_When_CallingTryEncode_Then_ReturnsUnavailableError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: false, nativeAvailable: false);
        var image = new RgbaImage(2, 2, new byte[16]);

        // Act
        bool ok = codec.TryEncode(image, ImageFormat.Png, CodecOptions.Default, out byte[]? encoded, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(encoded);
        Assert.AreEqual("ANDROID_NATIVE_CODEC_UNAVAILABLE", err);
    }

    /// <summary>驗證呼叫 TryEncode 傳入不支援之 Jxl 格式時回報 ANDROID_NATIVE_ENCODE_UNSUPPORTED。</summary>
    [TestMethod]
    public void Given_UnsupportedJxlFormat_When_CallingTryEncode_Then_ReturnsUnsupportedError()
    {
        // Arrange
        var codec = new TestableAndroidImageDecoderCodec(isAndroid: true, nativeAvailable: true);
        var image = new RgbaImage(2, 2, new byte[16]);

        // Act
        bool ok = codec.TryEncode(image, ImageFormat.Jxl, CodecOptions.Default, out byte[]? encoded, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(encoded);
        Assert.AreEqual("ANDROID_NATIVE_ENCODE_UNSUPPORTED: Jxl", err);
    }

    /// <summary>驗證 TryMapCompressFormat 對 Jpeg 格式映射正確的原生常數與品質夾限（Switch 分支 1）。</summary>
    [TestMethod]
    public void Given_JpegFormat_When_MappingCompressFormat_Then_ReturnsJpegAndClampedQuality()
    {
        // Arrange
        int requestedQuality = 150;

        // Act
        bool ok = AndroidImageDecoderCodec.TryMapCompressFormat(ImageFormat.Jpeg, requestedQuality, out int nativeFmt, out int quality);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(AndroidImageDecoderNative.CompressFormatJpeg, nativeFmt);
        Assert.AreEqual(100, quality);
    }

    /// <summary>驗證 TryMapCompressFormat 對 Png 格式映射無損 PNG 常數（Switch 分支 2）。</summary>
    [TestMethod]
    public void Given_PngFormat_When_MappingCompressFormat_Then_ReturnsPngWithQuality100()
    {
        // Arrange
        int requestedQuality = 40;

        // Act
        bool ok = AndroidImageDecoderCodec.TryMapCompressFormat(ImageFormat.Png, requestedQuality, out int nativeFmt, out int quality);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(AndroidImageDecoderNative.CompressFormatPng, nativeFmt);
        Assert.AreEqual(100, quality);
    }

    /// <summary>驗證 TryMapCompressFormat 對品質 100 之 WebP 映射為無損 WEBP_LOSSLESS（Switch 分支 3a）。</summary>
    [TestMethod]
    public void Given_WebPFormatWithQuality100_When_MappingCompressFormat_Then_ReturnsWebPLossless()
    {
        // Arrange
        int requestedQuality = 100;

        // Act
        bool ok = AndroidImageDecoderCodec.TryMapCompressFormat(ImageFormat.WebP, requestedQuality, out int nativeFmt, out int quality);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(AndroidImageDecoderNative.CompressFormatWebPLossless, nativeFmt);
        Assert.AreEqual(100, quality);
    }

    /// <summary>驗證 TryMapCompressFormat 對品質小於 100 之 WebP 映射為有損 WEBP_LOSSY（Switch 分支 3b）。</summary>
    [TestMethod]
    public void Given_WebPFormatWithQuality80_When_MappingCompressFormat_Then_ReturnsWebPLossy()
    {
        // Arrange
        int requestedQuality = 80;

        // Act
        bool ok = AndroidImageDecoderCodec.TryMapCompressFormat(ImageFormat.WebP, requestedQuality, out int nativeFmt, out int quality);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(AndroidImageDecoderNative.CompressFormatWebPLossy, nativeFmt);
        Assert.AreEqual(80, quality);
    }

    /// <summary>驗證 TryMapCompressFormat 對未支援之 Avif 格式回傳 false（Switch Default 分支）。</summary>
    [TestMethod]
    public void Given_UnsupportedAvifFormat_When_MappingCompressFormat_Then_ReturnsFalse()
    {
        // Arrange
        int requestedQuality = 90;

        // Act
        bool ok = AndroidImageDecoderCodec.TryMapCompressFormat(ImageFormat.Avif, requestedQuality, out int nativeFmt, out int quality);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(-1, nativeFmt);
        Assert.AreEqual(0, quality);
    }

    #endregion

    #region AndroidNativeWindowSurfacePresenter 測試

    private sealed class FakeAndroidNativeWindowBridge : IAndroidNativeWindowBridge
    {
        public int SetGeometryResult { get; set; }
        public int LockResult { get; set; }
        public AndroidNativeWindowBuffer BufferToReturn { get; set; }
        public int SetGeometryCalls { get; private set; }
        public int LockCalls { get; private set; }
        public int UnlockCalls { get; private set; }
        public nint LastUnlockedWindow { get; private set; }
        public bool LastHasDirtyBounds { get; private set; }
        public AndroidRect LastDirtyBounds { get; private set; }
        public List<(int SourceOffset, nint DestinationRow, int ByteCount)> CopiedRows { get; } = [];

        public int SetBuffersGeometry(nint window, int width, int height, int format)
        {
            SetGeometryCalls++;
            return SetGeometryResult;
        }

        public int Lock(nint window, out AndroidNativeWindowBuffer buffer, ref AndroidRect dirtyBounds, bool hasDirtyBounds)
        {
            LockCalls++;
            LastHasDirtyBounds = hasDirtyBounds;
            LastDirtyBounds = dirtyBounds;
            buffer = BufferToReturn;
            return LockResult;
        }

        public int UnlockAndPost(nint window)
        {
            UnlockCalls++;
            LastUnlockedWindow = window;
            return 0;
        }

        public void CopyRow(byte[] source, int sourceOffset, nint destinationRow, int byteCount)
        {
            CopiedRows.Add((sourceOffset, destinationRow, byteCount));
        }
    }

    /// <summary>驗證傳入零原生視窗句柄時建構子拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_ZeroWindowHandle_When_ConstructingPresenter_Then_ThrowsArgumentException()
    {
        // Arrange
        var bridge = new FakeAndroidNativeWindowBridge();

        // Act
        Action act = () => _ = new AndroidNativeWindowSurfacePresenter(0, 100, 100, 1f, bridge, () => true);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證傳入非正整數寬度時建構子拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_NonPositiveWidth_When_ConstructingPresenter_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var bridge = new FakeAndroidNativeWindowBridge();

        // Act
        Action act = () => _ = new AndroidNativeWindowSurfacePresenter((nint)0x1234, 0, 100, 1f, bridge, () => true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證於非 Android 宿主呼叫 Present 時應安全忽略且不調用原生橋接。</summary>
    [TestMethod]
    public void Given_NonAndroidHost_When_Presenting_Then_DoesNotInvokeBridge()
    {
        // Arrange
        var bridge = new FakeAndroidNativeWindowBridge();
        var presenter = new AndroidNativeWindowSurfacePresenter((nint)0x1234, 4, 4, 2f, bridge, () => false);
        byte[] pixels = new byte[4 * 4 * 4];

        // Act
        presenter.Present(pixels, 4, 4);

        // Assert
        Assert.AreEqual(0, bridge.SetGeometryCalls);
        Assert.AreEqual(0, bridge.LockCalls);
        Assert.AreEqual(0, bridge.UnlockCalls);
    }

    /// <summary>驗證 Present 遇到 Stride 大於 Width 之緩衝區時，會逐列按正確位移複製並呼叫 UnlockAndPost。</summary>
    [TestMethod]
    public void Given_BufferWithLargerStride_When_Presenting_Then_CopiesRowsByDestinationStrideAndPosts()
    {
        // Arrange
        nint window = 0x55AA;
        nint bits = 0x8000;
        var bridge = new FakeAndroidNativeWindowBridge
        {
            BufferToReturn = new AndroidNativeWindowBuffer { Width = 4, Height = 2, Stride = 8, Format = 1, Bits = bits }
        };
        var presenter = new AndroidNativeWindowSurfacePresenter(window, 4, 2, 1f, bridge, () => true);
        byte[] pixels = new byte[4 * 2 * 4];

        // Act
        presenter.Present(pixels, 4, 2);

        // Assert
        Assert.AreEqual(2, bridge.CopiedRows.Count);
        Assert.AreEqual((0, bits, 16), bridge.CopiedRows[0]);
        Assert.AreEqual((16, bits + 32, 16), bridge.CopiedRows[1]);
        Assert.AreEqual(1, bridge.UnlockCalls);
        Assert.AreEqual(window, bridge.LastUnlockedWindow);
    }

    /// <summary>驗證 Present 傳入超出邊界之髒矩形時會先夾限再傳給 ANativeWindow_lock。</summary>
    [TestMethod]
    public void Given_OutOfBoundsDirtyRect_When_Presenting_Then_ClampsDirtyRectBeforeLock()
    {
        // Arrange
        nint window = 0x7777;
        var bridge = new FakeAndroidNativeWindowBridge
        {
            BufferToReturn = new AndroidNativeWindowBuffer { Width = 10, Height = 10, Stride = 10, Format = 1, Bits = 0x9000 }
        };
        var presenter = new AndroidNativeWindowSurfacePresenter(window, 10, 10, 1f, bridge, () => true);
        byte[] pixels = new byte[10 * 10 * 4];

        // Act
        presenter.Present(pixels, 10, 10, new RectI(-5, 2, 20, 4));

        // Assert
        Assert.IsTrue(bridge.LastHasDirtyBounds);
        Assert.AreEqual(0, bridge.LastDirtyBounds.Left);
        Assert.AreEqual(2, bridge.LastDirtyBounds.Top);
        Assert.AreEqual(10, bridge.LastDirtyBounds.Right);
        Assert.AreEqual(6, bridge.LastDirtyBounds.Bottom);
        Assert.AreEqual(1, bridge.UnlockCalls);
    }

    /// <summary>驗證 ANativeWindow_lock 失敗時不進行複製且不呼叫 UnlockAndPost。</summary>
    [TestMethod]
    public void Given_LockFailure_When_Presenting_Then_SkipsCopyAndUnlock()
    {
        // Arrange
        nint window = 0x8888;
        var bridge = new FakeAndroidNativeWindowBridge { LockResult = -1 };
        var presenter = new AndroidNativeWindowSurfacePresenter(window, 4, 4, 1f, bridge, () => true);
        byte[] pixels = new byte[4 * 4 * 4];

        // Act
        presenter.Present(pixels, 4, 4);

        // Assert
        Assert.AreEqual(0, bridge.CopiedRows.Count);
        Assert.AreEqual(0, bridge.UnlockCalls);
    }

    #endregion

    #region Android 字型回退目錄測試

    /// <summary>驗證跨平台無襯線字型回退目錄已包含 Android 系統字型 Roboto 與 Droid Sans。</summary>
    [TestMethod]
    public void Given_UiSansFallbacks_When_InspectingCatalog_Then_IncludesRobotoAndDroidSans()
    {
        // Arrange
        string[] fallbacks = FontFamilyFallbackCatalog.UiSansFallbacks;

        // Act
        bool hasRoboto = fallbacks.Contains("Roboto", StringComparer.OrdinalIgnoreCase);
        bool hasDroidSans = fallbacks.Contains("Droid Sans", StringComparer.OrdinalIgnoreCase);

        // Assert
        Assert.IsTrue(hasRoboto);
        Assert.IsTrue(hasDroidSans);
    }

    /// <summary>驗證跨平台等寬字型回退目錄已包含 Android 系統字型 Droid Sans Mono。</summary>
    [TestMethod]
    public void Given_MonoFallbacks_When_InspectingCatalog_Then_IncludesDroidSansMono()
    {
        // Arrange
        string[] fallbacks = FontFamilyFallbackCatalog.MonoFallbacks;

        // Act
        bool hasDroidSansMono = fallbacks.Contains("Droid Sans Mono", StringComparer.OrdinalIgnoreCase);

        // Assert
        Assert.IsTrue(hasDroidSansMono);
    }

    #endregion
}
