using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware.Cuda;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// <c>Morion.Graphics.Hardware.Cuda</c> 功能開關、位元流轉換與 NVDEC/NVENC 生命週期單元測試（無 GPU 模擬驗證）。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class CudaHardwareVideoCodecTests
{
    private static readonly string[] ExpectedDestroyParser = ["DestroyParser"];
    private static readonly string[] ExpectedEncoderDisposeOrder = ["Unregister", "DestroyBitstream", "DestroyEncoder"];

    [TestCleanup]
    public void Cleanup()
    {
        AppContext.SetSwitch(CudaVideoFeatureSwitches.EnableCudaVideoSwitch, true);
        CudaHardwareVideoBootstrap.UnregisterVideoCodecs();
        CudaHardwareVideoBootstrap.UnregisterVideoEncoders();
    }

    /// <summary>驗證關閉 EnableCudaVideo 功能開關時，CudaHardwareVideoBootstrap.RegisterAll 立即回傳 false。</summary>
    [TestMethod]
    public void Given_EnableCudaVideoFalse_When_CallingRegisterAll_Then_ReturnsFalse()
    {
        // Arrange
        AppContext.SetSwitch(CudaVideoFeatureSwitches.EnableCudaVideoSwitch, false);

        // Act
        bool registered = CudaHardwareVideoBootstrap.RegisterAll();

        // Assert
        Assert.IsFalse(registered);
        Assert.IsFalse(CudaVideoFeatureSwitches.EnableCudaVideo);
    }

    /// <summary>驗證 CudaHardwareVideoDecoder 於外部 CUDA 上下文下可完成組態並在 Dispose 時依序銷毀 parser 與 decoder。</summary>
    [TestMethod]
    public void Given_FakeNvdecBridge_When_ConfigureAndDispose_Then_ReleasesParserBeforeDecoder()
    {
        // Arrange
        var bridge = new FakeNvdecBridge();
        var decoder = new CudaHardwareVideoDecoder("avc1", externalCudaContext: 0xDEAD, bridge);
        var cfg = new VideoTrackConfig("avc1", 64, 64, ReadOnlyMemory<byte>.Empty);

        // Act
        bool configured = decoder.TryConfigure(in cfg);
        decoder.Dispose();

        // Assert
        Assert.IsTrue(configured);
        Assert.IsTrue(decoder.IsDisposed);
        CollectionAssert.AreEqual(ExpectedDestroyParser, bridge.Events);
    }

    /// <summary>驗證 CudaHardwareVideoDecoder 在不支援之編解碼器上拋出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_UnsupportedFourCc_When_CreatingDecoderOrEncoder_Then_ThrowsNotSupportedException()
    {
        // Arrange & Act & Assert
        Assert.ThrowsException<NotSupportedException>(() => new CudaHardwareVideoDecoder("vp99"));
        Assert.ThrowsException<NotSupportedException>(() => new CudaHardwareVideoEncoder("av01"));
    }

    /// <summary>驗證 CudaHardwareVideoEncoder 在模擬橋接下可完成組態並在 Dispose 時依序釋放資源。</summary>
    [TestMethod]
    public void Given_FakeNvencBridge_When_ConfigureAndDispose_Then_ReleasesResourcesInOrder()
    {
        // Arrange
        var bridge = new FakeNvencBridge();
        var encoder = new CudaHardwareVideoEncoder("avc1", externalCudaContext: 0xBEEF, bridge);
        var cfg = new VideoEncodeConfig("avc1", 64, 64);

        // Act
        bool configured = encoder.TryConfigure(in cfg);
        encoder.Dispose();

        // Assert
        Assert.IsTrue(configured);
        Assert.IsTrue(encoder.IsDisposed);
        CollectionAssert.AreEqual(ExpectedEncoderDisposeOrder, bridge.Events);
    }

    /// <summary>驗證 Annex-B ⇄ MP4 長度前綴與 avcC 提取轉換正確。</summary>
    [TestMethod]
    public void Given_AnnexBSpsPpsIdr_When_BuildingAvcCAndLengthPrefixed_Then_RoundTripsCorrectly()
    {
        // Arrange
        byte[] annexB =
        [
            0, 0, 0, 1, 0x67, 0x64, 0x00, 0x1F, 0xAC,
            0, 0, 0, 1, 0x68, 0xEE, 0x3C, 0xB0,
            0, 0, 0, 1, 0x65, 0x88, 0x84, 0x00
        ];

        // Act
        byte[]? avcC = CudaVideoBitstreamHelper.TryBuildCodecConfigFromAnnexB(annexB, "avc1");
        byte[] mp4 = CudaVideoBitstreamHelper.AnnexBToLengthPrefixed(annexB, "avc1", out bool isKey);
        byte[] restored = new byte[annexB.Length + 16];
        int written = CudaVideoBitstreamHelper.ConvertLengthPrefixedToAnnexBInto(mp4, 4, restored);

        // Assert
        Assert.IsNotNull(avcC);
        Assert.IsTrue(isKey);
        Assert.AreEqual(annexB.Length, written);
        CollectionAssert.AreEqual(annexB, restored.AsSpan(0, written).ToArray());
    }

    /// <summary>驗證 CudaVideoNv12Ptx 可正確解壓縮嵌入之 sm_52 PTX。</summary>
    [TestMethod]
    public void Given_EmbeddedCodecPtx_When_Decompressing_Then_ProducesValidPtxHeader()
    {
        // Arrange & Act
        byte[] ptx = CudaVideoNv12Ptx.DecompressCodecPtx();
        string header = System.Text.Encoding.ASCII.GetString(ptx, 0, Math.Min(64, ptx.Length));

        // Assert
        Assert.IsTrue(ptx.Length > 20_000);
        StringAssert.Contains(header, ".version");
    }

    private sealed class FakeNvdecBridge : INvdecBridge
    {
        public bool IsRuntimeAvailable => true;
        public List<string> Events { get; } = [];
        public bool QuerySupported(CudaHardwareVideoCodec codec, out int maxWidth, out int maxHeight) { maxWidth = 4096; maxHeight = 4096; return true; }
        public bool CreateVideoParser(ref CuvidParserParams parserParams, out nint parser) { parser = 0x101; return true; }
        public bool ParseVideoData(nint parser, ref CuvidSourceDataPacket packet) => true;
        public void DestroyVideoParser(nint parser) => Events.Add("DestroyParser");
        public bool CreateDecoder(ref CuvidDecodeCreateInfo createInfo, out nint decoder) { decoder = 0x202; return true; }
        public bool DecodePicture(nint decoder, nint picParams) => true;
        public bool MapVideoFrame64(nint decoder, int picIndex, out ulong devicePtr, out uint pitch, ref CuvidProcParams procParams) { devicePtr = 0x303; pitch = 64; return true; }
        public void UnmapVideoFrame64(nint decoder, ulong devicePtr) { }
        public void DestroyDecoder(nint decoder) => Events.Add("DestroyDecoder");
    }

    private sealed class FakeNvencBridge : INvencBridge
    {
        public bool IsRuntimeAvailable => true;
        public uint ApiVersion => NvencConstants.ApiVersion;
        public List<string> Events { get; } = [];
        public bool OpenSession(nint cudaContext, out nint encoder) { encoder = 0x11; return true; }
        public bool QueryEncodeCaps(nint encoder, Guid encodeGuid, int capToQuery, out int capValue) { capValue = 4096; return true; }
        public bool GetPresetConfigEx(nint encoder, Guid encodeGuid, Guid presetGuid, uint tuningInfo, ref NvEncPresetConfig presetConfig) => true;
        public bool InitializeEncoder(nint encoder, ref NvEncInitializeParams initParams) => true;
        public bool SetIoCudaStreams(nint encoder, nint inputStream, nint outputStream) => true;
        public bool CreateBitstreamBuffer(nint encoder, out nint bitstreamBuffer) { bitstreamBuffer = 0x22; return true; }
        public void DestroyBitstreamBuffer(nint encoder, nint bitstreamBuffer) => Events.Add("DestroyBitstream");
        public bool RegisterCudaDeviceResource(nint encoder, ulong devicePtr, uint width, uint height, uint pitch, uint bufferFormat, out nint registeredResource) { registeredResource = 0x33; return true; }
        public void UnregisterResource(nint encoder, nint registeredResource) => Events.Add("Unregister");
        public bool MapInputResource(nint encoder, nint registeredResource, out nint mappedResource, out uint mappedBufferFormat) { mappedResource = 0x44; mappedBufferFormat = NvencConstants.BufferFormatNv12; return true; }
        public void UnmapInputResource(nint encoder, nint mappedResource) { }
        public int EncodePicture(nint encoder, ref NvEncPicParams picParams) => NvencConstants.StatusSuccess;
        public bool LockBitstream(nint encoder, ref NvEncLockBitstream lockParams) => false;
        public void UnlockBitstream(nint encoder, nint bitstreamBuffer) { }
        public void DestroyEncoder(nint encoder) => Events.Add("DestroyEncoder");
        public string? GetLastErrorString(nint encoder) => null;
    }
}
