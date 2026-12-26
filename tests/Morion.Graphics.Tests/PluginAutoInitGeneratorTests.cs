using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證編譯期 Roslyn 增量原始碼產生器（<c>Morion.Graphics.SourceGen</c>）自動探索與
/// <c>RegisterIfUnset()</c> 不覆寫使用者自訂實作之契約。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PluginAutoInitGeneratorTests
{
    [TestCleanup]
    public void Cleanup()
    {
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
        PsdCodecBootstrap.Register();
        HardwareAccelerationBootstrap.Register();
    }

    /// <summary>驗證未保留手動 TestAssemblyBootstrap 時，AVIF/HEIF/JXL/DNG 與視訊軌外掛皆已自動註冊。</summary>
    [TestMethod]
    public void Given_CompileTimeAutoInit_When_TestAssemblyStarts_Then_AllReferencedPluginsAreRegistered()
    {
        // Assert
        Assert.IsTrue(ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out _), "AVIF software codec should be auto-registered.");
        Assert.IsTrue(ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out _), "HEIF software codec should be auto-registered.");
        Assert.IsTrue(ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out _), "JXL software codec should be auto-registered.");
        Assert.IsTrue(ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out _), "DNG software codec should be auto-registered.");
        Assert.IsTrue(ImageCodec.TryGetSoftwareCodec(ImageFormat.Psd, out _), "PSD software codec should be auto-registered.");
        Assert.IsTrue(VideoCodecRegistry.IsRegistered("av01"), "av01 video decoder should be auto-registered.");
        Assert.IsTrue(VideoCodecRegistry.IsRegistered("hvc1"), "hvc1 video decoder should be auto-registered.");
        Assert.IsTrue(VideoCodecRegistry.IsRegistered("hev1"), "hev1 video decoder should be auto-registered.");
    }

    /// <summary>驗證軟體編解碼器之 RegisterIfUnset 不會覆寫使用者已手動註冊的客製實作，但在清除後能自動補回預設。</summary>
    [TestMethod]
    public void Given_CustomSoftwareCodecRegistered_When_CallingRegisterIfUnset_Then_PreservesCustomImplementation()
    {
        // Arrange
        var customJxl = new StubSoftwareCodec(ImageFormat.Jxl);
        ImageCodec.RegisterSoftwareCodec(customJxl);

        // Act
        JxlCodecBootstrap.RegisterIfUnset();
        bool foundCustom = ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? afterIfUnset);

        JxlCodecBootstrap.Unregister();
        JxlCodecBootstrap.RegisterIfUnset();
        bool foundDefault = ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? afterReset);

        // Assert
        Assert.IsTrue(foundCustom);
        Assert.AreSame(customJxl, afterIfUnset);
        Assert.IsTrue(foundDefault);
        Assert.AreNotSame(customJxl, afterReset);
    }

    /// <summary>驗證視訊軌解碼器之 RegisterIfUnset 不會覆寫使用者已手動註冊的客製工廠。</summary>
    [TestMethod]
    public void Given_CustomVideoFactoryRegistered_When_CallingRegisterIfUnset_Then_PreservesCustomFactory()
    {
        // Arrange
        var customFactory = new StubVideoFactory("av01");
        VideoCodecRegistry.Unregister("av01");
        VideoCodecRegistry.Register(customFactory);

        // Act
        Av1CodecBootstrap.RegisterIfUnset();
        bool created = VideoCodecRegistry.TryCreateDecoder("av01", out IVideoTrackDecoder? decoder);

        // Assert
        Assert.IsFalse(created);
        Assert.IsNull(decoder);
        Assert.AreEqual(1, customFactory.CreateCallCount);
    }

    /// <summary>驗證硬體提供者之 RegisterIfUnset 不會覆寫使用者已手動註冊的客製編解碼器與繪圖後端工廠。</summary>
    [TestMethod]
    public void Given_CustomHardwareProvidersRegistered_When_CallingRegisterIfUnset_Then_PreservesCustomProviders()
    {
        // Arrange
        var customCodec = new StubHardwareCodec();
        var customBackend = new StubHardwareBackendFactory();
        HardwareAcceleration.RegisterCodecProvider(customCodec);
        HardwareAcceleration.RegisterGraphicsBackendFactory(customBackend);

        // Act
        HardwareAccelerationBootstrap.RegisterIfUnset();
        IHardwareImageCodec? activeCodec = HardwareAcceleration.GetCodecProvider();
        IHardwareGraphicsBackendFactory? activeBackend = HardwareAcceleration.GetBackendFactory();

        // Assert
        Assert.AreSame(customCodec, activeCodec);
        Assert.AreSame(customBackend, activeBackend);
    }

    private sealed class StubSoftwareCodec(ImageFormat format) : ISoftwareImageCodec
    {
        public ImageFormat Format => format;
        public bool TryDecode(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out RgbaImage? image, out string? error)
        {
            image = null;
            error = "STUB";
            return false;
        }
        public bool TryDecodeAnimated(ReadOnlySpan<byte> encodedBytes, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
        {
            animated = null;
            error = "STUB";
            return false;
        }
        public bool TryOpenAnimation(ReadOnlyMemory<byte> encodedBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder, out string? error)
        {
            decoder = null;
            error = "STUB";
            return false;
        }
        public bool TryEncode(RgbaImage image, in CodecOptions options, [NotNullWhen(true)] out byte[]? encoded, out string? error)
        {
            encoded = null;
            error = "STUB";
            return false;
        }
    }

    private sealed class StubVideoFactory(string fourCc) : IVideoTrackDecoderFactory
    {
        public int CreateCallCount { get; private set; }
        public string CodecFourCc => fourCc;
        public IVideoTrackDecoder CreateDecoder()
        {
            CreateCallCount++;
            return null!;
        }
    }

    private sealed class StubHardwareCodec : IHardwareImageCodec
    {
        public bool IsAvailable => true;
        public string BackendName => "StubCodec";
        public bool TryDecode(ReadOnlySpan<byte> encodedBytes, in CodecOptions options, [NotNullWhen(true)] out RgbaImage? image, out string? error)
        {
            image = null;
            error = "STUB";
            return false;
        }
        public bool TryDecodeAnimated(ReadOnlySpan<byte> encodedBytes, in CodecOptions options, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
        {
            animated = null;
            error = "STUB";
            return false;
        }
        public bool TryEncode(RgbaImage image, ImageFormat format, in CodecOptions options, [NotNullWhen(true)] out byte[]? encoded, out string? error)
        {
            encoded = null;
            error = "STUB";
            return false;
        }
    }

    private sealed class StubHardwareBackendFactory : IHardwareGraphicsBackendFactory
    {
        public bool IsAvailable => true;
        public string BackendName => "StubBackend";
        public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
        {
            backend = null;
            return false;
        }
    }
}
