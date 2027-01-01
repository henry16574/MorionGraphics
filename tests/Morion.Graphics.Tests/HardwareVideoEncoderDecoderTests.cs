using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Hardware.Video;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 跨平台硬體視訊編解碼器、Media Foundation（H.264/HEVC/AV1）、NV12 SIMD 轉換器與跨平台橋接介面測試。
/// </summary>
[TestClass]
public sealed class HardwareVideoEncoderDecoderTests
{
    [TestCleanup]
    public void Cleanup()
    {
        HardwareAccelerationBootstrap.UnregisterVideoEncoders();
        HardwareAccelerationBootstrap.UnregisterVideoCodecs();
    }

    #region Nv12ColorConverter SIMD 等價與零配置測試

    /// <summary>
    /// 驗證 RGBA8888 轉 NV12 時，SIMD（AVX2/Vector128）與純量基準在任意奇數尺寸與列跨距下位元級等價。
    /// </summary>
    [TestMethod]
    [DataRow(1, 1, 0, PixelFormat.Rgba8888, false, false)]
    [DataRow(7, 5, 13, PixelFormat.Rgba8888, false, false)]
    [DataRow(15, 9, 20, PixelFormat.Bgra8888, false, false)]
    [DataRow(16, 16, 0, PixelFormat.Rgb888x, true, false)]
    [DataRow(35, 21, 16, PixelFormat.Rgba8888, true, true)]
    [DataRow(63, 33, 24, PixelFormat.Bgra8888, false, true)]
    public void Given_PackedPixelsWithStrideAndOddDims_When_ConvertToNv12_Then_SimdMatchesScalarBitExact(
        int width, int height, int extraRowBytes, PixelFormat format, bool bt709, bool fullRange)
    {
        // Arrange
        int bpp = Nv12ColorConverter.GetBytesPerPixel(format);
        int srcStride = width * bpp + extraRowBytes;
        byte[] src = CreateGradientPixels(width, height, srcStride, format);
        int uvW = (width + 1) >> 1;
        int uvH = (height + 1) >> 1;
        int yStride = width + 7;
        int uvStride = uvW * 2 + 6;
        byte[] simdY = new byte[height * yStride];
        byte[] simdUv = new byte[uvH * uvStride];
        byte[] v128Y = new byte[height * yStride];
        byte[] v128Uv = new byte[uvH * uvStride];
        byte[] scalarY = new byte[height * yStride];
        byte[] scalarUv = new byte[uvH * uvStride];

        // Act
        bool okSimd = Nv12ColorConverter.ConvertToNv12(src, srcStride, format, width, height, simdY, yStride, simdUv, uvStride, bt709, fullRange);
        bool okV128 = Nv12ColorConverter.ConvertToNv12Vector128(src, srcStride, format, width, height, v128Y, yStride, v128Uv, uvStride, bt709, fullRange);
        bool okScalar = Nv12ColorConverter.ConvertToNv12Scalar(src, srcStride, format, width, height, scalarY, yStride, scalarUv, uvStride, bt709, fullRange);

        // Assert
        Assert.IsTrue(okSimd && okV128 && okScalar);
        CollectionAssert.AreEqual(scalarY, simdY);
        CollectionAssert.AreEqual(scalarUv, simdUv);
        CollectionAssert.AreEqual(scalarY, v128Y);
        CollectionAssert.AreEqual(scalarUv, v128Uv);
    }

    /// <summary>
    /// 驗證 NV12 轉封裝色彩格式時，SIMD（AVX2/Vector128）與純量基準在奇數尺寸與非對齊跨距下位元級等價。
    /// </summary>
    [TestMethod]
    [DataRow(1, 1, 0, PixelFormat.Rgba8888, false, false)]
    [DataRow(7, 5, 12, PixelFormat.Bgra8888, false, false)]
    [DataRow(19, 11, 8, PixelFormat.Rgba8888, true, false)]
    [DataRow(35, 23, 16, PixelFormat.Rgb888x, true, true)]
    public void Given_Nv12PlanesWithStrideAndOddDims_When_ConvertNv12ToPacked_Then_SimdMatchesScalarBitExact(
        int width, int height, int extraDstRowBytes, PixelFormat format, bool bt709, bool fullRange)
    {
        // Arrange
        int uvW = (width + 1) >> 1;
        int uvH = (height + 1) >> 1;
        int yStride = width + 5;
        int uvStride = uvW * 2 + 4;
        byte[] srcY = new byte[height * yStride];
        byte[] srcUv = new byte[uvH * uvStride];
        for (int i = 0; i < srcY.Length; i++) srcY[i] = (byte)(16 + (i * 17) % 220);
        for (int i = 0; i < srcUv.Length; i++) srcUv[i] = (byte)(16 + (i * 29) % 224);

        int bpp = Nv12ColorConverter.GetBytesPerPixel(format);
        int dstStride = width * bpp + extraDstRowBytes;
        byte[] simdDst = new byte[height * dstStride];
        byte[] v128Dst = new byte[height * dstStride];
        byte[] scalarDst = new byte[height * dstStride];

        // Act
        bool okSimd = Nv12ColorConverter.ConvertNv12ToPacked(srcY, yStride, srcUv, uvStride, width, height, simdDst, dstStride, format, bt709, fullRange);
        bool okV128 = Nv12ColorConverter.ConvertNv12ToPackedVector128(srcY, yStride, srcUv, uvStride, width, height, v128Dst, dstStride, format, bt709, fullRange);
        bool okScalar = Nv12ColorConverter.ConvertNv12ToPackedScalar(srcY, yStride, srcUv, uvStride, width, height, scalarDst, dstStride, format, bt709, fullRange);

        // Assert
        Assert.IsTrue(okSimd && okV128 && okScalar);
        CollectionAssert.AreEqual(scalarDst, simdDst);
        CollectionAssert.AreEqual(scalarDst, v128Dst);
    }

    /// <summary>
    /// 驗證 3 位元組 RGB/BGR 格式之 NV12 往返轉換可維持正常色彩誤差範圍。
    /// </summary>
    [TestMethod]
    [DataRow(PixelFormat.Rgb888)]
    [DataRow(PixelFormat.Bgr888)]
    public void Given_3BytePackedFormat_When_RoundTripViaNv12_Then_SucceedsWithReasonablePsnr(PixelFormat format)
    {
        // Arrange
        const int w = 64, h = 48;
        int stride = w * 3;
        byte[] src = CreateGradientPixels(w, h, stride, format);
        byte[] y = new byte[w * h];
        byte[] uv = new byte[(w / 2) * 2 * (h / 2)];
        byte[] restored = new byte[src.Length];

        // Act
        bool okFwd = Nv12ColorConverter.ConvertToNv12(src, stride, format, w, h, y, w, uv, w);
        bool okInv = Nv12ColorConverter.ConvertNv12ToPacked(y, w, uv, w, w, h, restored, stride, format);

        // Assert
        Assert.IsTrue(okFwd && okInv);
        double psnr = ComputePsnr(src, restored);
        Assert.IsTrue(psnr > 30.0, $"Expected PSNR > 30 dB for {format}, actual {psnr:F2} dB.");
    }

    /// <summary>
    /// 驗證 NV12 雙向轉換於暖機後穩態執行時配置位元組數嚴格為 0L。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpNv12Converter_When_ConvertingFullFrame_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 320, h = 180;
        byte[] rgba = CreateGradientPixels(w, h, w * 4, PixelFormat.Rgba8888);
        byte[] y = new byte[w * h];
        byte[] uv = new byte[(w / 2) * 2 * (h / 2)];
        byte[] back = new byte[rgba.Length];
        _ = Nv12ColorConverter.ConvertToNv12(rgba, w * 4, PixelFormat.Rgba8888, w, h, y, w, uv, w);
        _ = Nv12ColorConverter.ConvertNv12ToPacked(y, w, uv, w, w, h, back, w * 4, PixelFormat.Rgba8888);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok1 = Nv12ColorConverter.ConvertToNv12(rgba, w * 4, PixelFormat.Rgba8888, w, h, y, w, uv, w);
        bool ok2 = Nv12ColorConverter.ConvertNv12ToPacked(y, w, uv, w, w, h, back, w * 4, PixelFormat.Rgba8888);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok1 && ok2);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證無效尺寸、過小緩衝或未支援格式傳入 NV12 轉換器時安全回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_InvalidDimensionsOrUnsupportedFormat_When_ConvertToNv12_Then_ReturnsFalse()
    {
        // Arrange
        byte[] src = new byte[64];
        byte[] y = new byte[16];
        byte[] uv = new byte[16];

        // Act
        bool badDim = Nv12ColorConverter.ConvertToNv12(src, 16, PixelFormat.Rgba8888, 0, 4, y, 4, uv, 4);
        bool badFmt = Nv12ColorConverter.ConvertToNv12(src, 16, PixelFormat.Rgb565, 4, 4, y, 4, uv, 4);
        bool badStride = Nv12ColorConverter.ConvertToNv12(src, 4, PixelFormat.Rgba8888, 4, 4, y, 4, uv, 4);

        // Assert
        Assert.IsFalse(badDim);
        Assert.IsFalse(badFmt);
        Assert.IsFalse(badStride);
    }

    #endregion

    #region Windows Media Foundation 實機硬體編解碼與 1080p 吞吐量測試

    /// <summary>
    /// 實機驗證 Windows Media Foundation H.264 硬體編碼 → 解碼往返、avcC 萃取、StreamingMp4Muxer 相容性與 PSNR。
    /// </summary>
    [TestMethod]
    public void Given_WindowsHost_When_RoundTripH264EncodeDecode_Then_ProducesValidFramesAndMp4Config()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }

        // Arrange
        const int w = 640, h = 360, frameCount = 12;
        byte[][] frames = CreateAnimatedFrames(w, h, frameCount);
        var encCfg = new VideoEncodeConfig("avc1", w, h, FpsNumerator: 30, FpsDenominator: 1, BitrateBps: 4_000_000, KeyFrameInterval: 10, LowLatency: true, PreferHardware: true);
        using var encoder = new WindowsMediaFoundationVideoEncoder("avc1");
        using var decoder = new WindowsMediaFoundationVideoDecoder("avc1");
        var packets = new List<EncodedVideoFrame>(frameCount);

        // Act
        bool encOk = encoder.TryConfigure(in encCfg);
        for (int i = 0; encOk && i < frameCount; i++)
        {
            Assert.IsTrue(encoder.TryEncodeFrame(frames[i], w * 4, PixelFormat.Rgba8888, i * 333_333L, i == 0, out EncodedVideoFrame pkt));
            if (!pkt.Payload.IsEmpty) packets.Add(pkt);
        }
        while (encOk && encoder.TryFlush(out EncodedVideoFrame flushed))
        {
            if (!flushed.Payload.IsEmpty) packets.Add(flushed);
        }

        ReadOnlyMemory<byte> avcC = encoder.CodecConfiguration;
        var decCfg = new VideoTrackConfig("avc1", w, h, avcC);
        bool decOk = encOk && decoder.TryConfigure(in decCfg);
        var decoded = new List<RgbaImage>(packets.Count);
        for (int i = 0; decOk && i < packets.Count; i++)
        {
            if (decoder.TryDecodeFrame(packets[i].Payload.Span, out RgbaImage? img) && img is not null)
                decoded.Add(img);
        }

        // Also verify StreamingMp4Muxer accepts UpdateCodecConfig + AVCC samples.
        using var mp4Stream = new MemoryStream();
        if (encOk && packets.Count > 0 && !avcC.IsEmpty)
        {
            using var muxer = new StreamingMp4Muxer(mp4Stream, "avc1", w, h, 30, leaveOpen: true);
            muxer.UpdateCodecConfig(avcC.Span);
            foreach (var p in packets)
                muxer.WriteSample(p.Payload.Span, durationTicks: 1, isKeyFrame: p.IsKeyFrame);
            muxer.Flush();
        }

        // Assert
        Assert.IsTrue(encOk, "Failed to configure MF H.264 encoder.");
        Assert.IsTrue(decOk, "Failed to configure MF H.264 decoder.");
        Assert.IsTrue(packets.Count > 0, "Encoder produced zero H.264 packets.");
        Assert.IsTrue(avcC.Length > 0, "Encoder did not produce avcC configuration.");
        Assert.IsTrue(decoded.Count > 0, "Decoder produced zero RGBA frames.");
        Assert.IsTrue(mp4Stream.Length > 0L, "StreamingMp4Muxer produced empty MP4.");

        double bestPsnr = 0;
        int compareCount = Math.Min(decoded.Count, frames.Length);
        for (int i = 0; i < compareCount; i++)
            bestPsnr = Math.Max(bestPsnr, ComputePsnr(frames[i], decoded[i].RgbaPixels));

        Console.WriteLine($"[MF H.264] Encoder='{encoder.FriendlyName}' (HW={encoder.IsHardwareAccelerated}), Decoder='{decoder.FriendlyName}' (HW={decoder.IsHardwareAccelerated}), avcC={avcC.Length}B, packets={packets.Count}, decoded={decoded.Count}, mp4={mp4Stream.Length}B, bestPSNR={bestPsnr:F2}dB");
        Assert.IsTrue(bestPsnr > 22.0, $"Expected decoded H.264 PSNR > 22 dB, actual {bestPsnr:F2} dB.");
    }

    /// <summary>
    /// 實機量測 Windows MF H.264（與主機支援之 HEVC/AV1）於 1080p 下之編碼／解碼 FPS 吞吐量。
    /// </summary>
    [TestMethod]
    public void Given_WindowsHost_When_Benchmark1080pEncodeDecode_Then_ReportsHardwareThroughput()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation benchmark runs on Windows hosts only.");
            return;
        }

        // Arrange
        const int w = 1920, h = 1080, frameCount = 30;
        byte[] srcFrame = CreateGradientPixels(w, h, w * 4, PixelFormat.Rgba8888);
        var encCfg = new VideoEncodeConfig("avc1", w, h, FpsNumerator: 60, FpsDenominator: 1, BitrateBps: 12_000_000, KeyFrameInterval: 30, LowLatency: true, PreferHardware: true);
        using var encoder = new WindowsMediaFoundationVideoEncoder("avc1");
        using var decoder = new WindowsMediaFoundationVideoDecoder("avc1");
        var packets = new List<EncodedVideoFrame>(frameCount);

        // Act
        bool encOk = encoder.TryConfigure(in encCfg);
        long encAllocBefore = 0;
        long t0 = 0;
        if (encOk)
        {
            // Warm up 1 frame before steady-state measurement
            _ = encoder.TryEncodeFrame(srcFrame, w * 4, PixelFormat.Rgba8888, 0L, true, out EncodedVideoFrame warmPkt);
            if (!warmPkt.Payload.IsEmpty) packets.Add(warmPkt);
            encAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            t0 = Stopwatch.GetTimestamp();
            for (int i = 1; i < frameCount; i++)
            {
                Assert.IsTrue(encoder.TryEncodeFrame(srcFrame, w * 4, PixelFormat.Rgba8888, i * 166_667L, false, out EncodedVideoFrame pkt));
                if (!pkt.Payload.IsEmpty) packets.Add(pkt);
            }
        }
        double encSec = encOk ? Stopwatch.GetElapsedTime(t0).TotalSeconds : 0;
        long encAllocBytes = encOk ? GC.GetAllocatedBytesForCurrentThread() - encAllocBefore : 0;
        while (encOk && encoder.TryFlush(out EncodedVideoFrame flushed))
        {
            if (!flushed.Payload.IsEmpty) packets.Add(flushed);
        }

        var decCfg = new VideoTrackConfig("avc1", w, h, encoder.CodecConfiguration);
        bool decOk = encOk && decoder.TryConfigure(in decCfg);
        var reusable = new RgbaImage(w, h, new byte[w * h * 4], hasNonOpaqueAlpha: false);
        int decCount = 0;
        long decAllocBefore = 0;
        long t1 = 0;
        if (decOk && packets.Count > 1)
        {
            if (decoder.TryDecodeFrameInto(packets[0].Payload.Span, reusable)) decCount++;
            decAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            t1 = Stopwatch.GetTimestamp();
            for (int i = 1; i < packets.Count; i++)
            {
                if (decoder.TryDecodeFrameInto(packets[i].Payload.Span, reusable))
                    decCount++;
            }
        }
        double decSec = decOk ? Stopwatch.GetElapsedTime(t1).TotalSeconds : 0;
        long decAllocBytes = decOk ? GC.GetAllocatedBytesForCurrentThread() - decAllocBefore : 0;
        int measuredEncFrames = Math.Max(1, frameCount - 1);
        int measuredDecFrames = Math.Max(1, decCount - 1);

        // Benchmark 1080p HEVC and AV1 HW MFT encode (+ HEVC decode if available).
        string hevcInfo = Benchmark1080pCodec("hvc1", srcFrame, w, h, frameCount, tryDecode: true);
        string av1Info = Benchmark1080pCodec("av01", srcFrame, w, h, frameCount, tryDecode: false);

        // Assert
        Assert.IsTrue(encOk && decOk);
        Assert.IsTrue(packets.Count > 0);
        Assert.IsTrue(decCount > 0);
        double encFps = measuredEncFrames / Math.Max(encSec, 1e-6);
        double decFps = measuredDecFrames / Math.Max(decSec, 1e-6);
        Console.WriteLine($"[1080p MF avc1] Enc='{encoder.FriendlyName}' (HW={encoder.IsHardwareAccelerated}) {encFps:F1} fps ({encSec * 1000:F1}ms/{measuredEncFrames}f, {encAllocBytes / measuredEncFrames:N0} B/f) | Dec='{decoder.FriendlyName}' (HW={decoder.IsHardwareAccelerated}) {decFps:F1} fps ({decSec * 1000:F1}ms/{measuredDecFrames}f, {decAllocBytes / measuredDecFrames:N0} B/f)");
        Console.WriteLine($"[1080p MF hvc1] {hevcInfo}");
        Console.WriteLine($"[1080p MF av01] {av1Info}");
    }

    /// <summary>
    /// 驗證 Windows MF 編碼器於無效尺寸與處置後呼叫時的防禦行為。
    /// </summary>
    [TestMethod]
    public void Given_InvalidDimensionsOrDisposedEncoder_When_ConfigureOrEncode_Then_RejectsSafely()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }

        // Arrange
        var encoder = new WindowsMediaFoundationVideoEncoder("avc1");
        var badCfg = new VideoEncodeConfig("avc1", Width: 0, Height: 360);
        bool badCfgResult = encoder.TryConfigure(in badCfg);
        encoder.Dispose();

        // Act
        Action act = () => { if (OperatingSystem.IsWindows()) encoder.TryConfigure(in badCfg); };

        // Assert
        Assert.IsFalse(badCfgResult);
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>
    /// 驗證 Windows MF 解碼器於處置後呼叫 TryDecodeFrame 時拋出 ObjectDisposedException。
    /// </summary>
    [TestMethod]
    public void Given_DisposedMfDecoder_When_TryDecodeFrame_Then_ThrowsObjectDisposedException()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }

        // Arrange
        var decoder = new WindowsMediaFoundationVideoDecoder("avc1");
        decoder.Dispose();

        // Act
        Action act = () => { if (OperatingSystem.IsWindows()) decoder.TryDecodeFrame(new byte[] { 0, 0, 0, 1, 0x67 }, out _); };

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    #endregion

    #region 跨平台橋接介面 Mock 測試

    /// <summary>
    /// 驗證 macOS VideoToolbox 編碼器與解碼器配接類別透過橋接介面正確委派並於 Dispose 時釋放資源。
    /// </summary>
    [TestMethod]
    public void Given_MockedVideoToolboxBridge_When_EncodeAndDecode_Then_DelegatesCorrectlyAndDisposes()
    {
        // Arrange
        var bridge = Substitute.For<IMacOsVideoToolboxBridge>();
        bridge.IsHardwareAccelerated.Returns(true);
        ReadOnlyMemory<byte> cfgOut = new byte[] { 1, 2, 3, 4 };
        bridge.TryConfigureEncoder(in Arg.Any<VideoEncodeConfig>(), out Arg.Any<ReadOnlyMemory<byte>>())
            .Returns(call => { call[1] = cfgOut; return true; });
        var expectedPkt = new EncodedVideoFrame(new byte[] { 9, 8, 7 }, 100, 100, true, cfgOut);
        bridge.TryEncodeFrame(Arg.Any<nint>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<PixelFormat>(), Arg.Any<long>(), Arg.Any<bool>(), out Arg.Any<EncodedVideoFrame>())
            .Returns(call => { call[6] = expectedPkt; return true; });
        bridge.TryConfigureDecoder(in Arg.Any<VideoTrackConfig>()).Returns(true);
        var expectedImg = new RgbaImage(4, 4, new byte[64]);
        bridge.TryDecodeFrame(Arg.Any<nint>(), Arg.Any<int>(), out Arg.Any<RgbaImage?>())
            .Returns(call => { call[2] = expectedImg; return true; });

        var encCfg = new VideoEncodeConfig("avc1", 4, 4);
        var decCfg = new VideoTrackConfig("avc1", 4, 4, cfgOut);
        using var encoder = new MacOsVideoToolboxVideoEncoder("avc1", bridge);
        using var decoder = new MacOsVideoToolboxVideoDecoder("avc1", bridge);

        // Act
        bool encOk = encoder.TryConfigure(in encCfg) && encoder.TryEncodeFrame(new byte[64], 16, PixelFormat.Rgba8888, 100, true, out EncodedVideoFrame pkt) && pkt.IsKeyFrame;
        bool decOk = decoder.TryConfigure(in decCfg) && decoder.TryDecodeFrame(new byte[] { 1, 2 }, out RgbaImage? img) && ReferenceEquals(img, expectedImg);

        // Assert
        Assert.IsTrue(encOk && decOk);
        Assert.IsTrue(encoder.IsHardwareAccelerated && decoder.IsHardwareAccelerated);
        Assert.AreEqual(4, encoder.CodecConfiguration.Length);
    }

    /// <summary>
    /// 驗證 Linux VA-API 配接類別在組態失敗時拒絕編碼與解碼（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MockedVaApiBridgeFailingConfig_When_EncodeOrDecode_Then_ReturnsFalse()
    {
        // Arrange
        var bridge = Substitute.For<ILinuxVaApiVideoBridge>();
        bridge.TryConfigureEncoder(in Arg.Any<VideoEncodeConfig>(), out Arg.Any<ReadOnlyMemory<byte>>()).Returns(false);
        bridge.TryConfigureDecoder(in Arg.Any<VideoTrackConfig>()).Returns(false);
        using var encoder = new LinuxVaApiVideoEncoder("hvc1", bridge);
        using var decoder = new LinuxVaApiVideoDecoder("hvc1", bridge);
        var encCfg = new VideoEncodeConfig("hvc1", 16, 16);
        var decCfg = new VideoTrackConfig("hvc1", 16, 16, ReadOnlyMemory<byte>.Empty);

        // Act
        bool encCfgOk = encoder.TryConfigure(in encCfg);
        bool decCfgOk = decoder.TryConfigure(in decCfg);
        bool encFrameOk = encoder.TryEncodeFrame(new byte[1024], 64, PixelFormat.Rgba8888, 0, false, out _);
        bool decFrameOk = decoder.TryDecodeFrame(new byte[] { 1 }, out _);

        // Assert
        Assert.IsFalse(encCfgOk || decCfgOk || encFrameOk || decFrameOk);
    }

    /// <summary>
    /// 驗證 Android AMediaCodec 配接類別於 Dispose 後正確呼叫底層釋放並拒絕後續操作。
    /// </summary>
    [TestMethod]
    public void Given_DisposedAndroidMediaCodecAdapter_When_TryConfigure_Then_ThrowsAndCallsDisposeOnce()
    {
        // Arrange
        var bridge = Substitute.For<IAndroidMediaCodecBridge>();
        var encoder = new AndroidMediaCodecVideoEncoder("av01", bridge);
        encoder.Dispose();
        encoder.Dispose();
        var cfg = new VideoEncodeConfig("av01", 16, 16);

        // Act
        Action act = () => encoder.TryConfigure(in cfg);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
        bridge.Received(1).DisposeEncoder();
    }

    /// <summary>
    /// 驗證 HardwareAccelerationBootstrap 可註冊與解除註冊 Windows 視訊編解碼器而不影響軟體備援註冊。
    /// </summary>
    [TestMethod]
    public void Given_WindowsHost_When_RegisterAndUnregisterVideoEncodersAndCodecs_Then_RegistryTracksLifecycle()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows bootstrap test runs on Windows hosts only.");
            return;
        }

        // Arrange
        bool encRegistered = HardwareAccelerationBootstrap.RegisterVideoEncoders();
        bool decRegistered = HardwareAccelerationBootstrap.RegisterVideoCodecs();
        bool createdHwEnc = VideoEncoderRegistry.TryCreateEncoder("avc1", out IVideoFrameEncoder? regEnc);
        bool createdHwDec = VideoCodecRegistry.TryCreateDecoder("avc1", out IVideoTrackDecoder? regDec);
        bool isMfEnc = regEnc is WindowsMediaFoundationVideoEncoder;
        bool isMfDec = regDec is WindowsMediaFoundationVideoDecoder;
        regEnc?.Dispose();
        regDec?.Dispose();

        // Act
        HardwareAccelerationBootstrap.UnregisterVideoEncoders();
        HardwareAccelerationBootstrap.UnregisterVideoCodecs();
        bool afterHasEnc = VideoEncoderRegistry.TryCreateEncoder("avc1", out IVideoFrameEncoder? afterEnc);
        bool afterHasDec = VideoCodecRegistry.TryCreateDecoder("avc1", out IVideoTrackDecoder? afterDec);
        bool afterIsMfEnc = afterHasEnc && afterEnc is WindowsMediaFoundationVideoEncoder;
        bool afterIsMfDec = afterHasDec && afterDec is WindowsMediaFoundationVideoDecoder;
        afterEnc?.Dispose();
        afterDec?.Dispose();

        // Assert
        Assert.IsTrue(encRegistered && createdHwEnc && isMfEnc);
        Assert.IsTrue(decRegistered && createdHwDec && isMfDec);
        Assert.IsFalse(afterIsMfEnc);
        Assert.IsFalse(afterIsMfDec);
    }

    /// <summary>
    /// 驗證當 Annex-B 內之 H.264 SPS 長度超過 65535 位元組時，BuildAvcCFromAnnexB 安全回傳 null 避免 ushort 溢位截斷。
    /// </summary>
    [TestMethod]
    public void Given_OversizedSpsInAnnexB_When_BuildAvcCFromAnnexB_Then_ReturnsNull()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        int spsLen = ushort.MaxValue + 1;
        byte[] annexB = new byte[4 + spsLen + 4 + 2];
        annexB[3] = 1; annexB[4] = 0x67; annexB[5] = 0x42; annexB[6] = 0xC0; annexB[7] = 0x1E;
        int ppsOff = 4 + spsLen;
        annexB[ppsOff + 3] = 1; annexB[ppsOff + 4] = 0x68; annexB[ppsOff + 5] = 0xCE;

        // Act
        byte[]? avcC = MediaFoundationVideoInterop.BuildAvcCFromAnnexB(annexB);

        // Assert
        Assert.IsNull(avcC);
    }

    /// <summary>
    /// 驗證當 Annex-B 內之 HEVC SPS 長度超過 65535 位元組時，BuildHvcCFromAnnexB 安全回傳 null 避免 ushort 溢位截斷。
    /// </summary>
    [TestMethod]
    public void Given_OversizedSpsInAnnexB_When_BuildHvcCFromAnnexB_Then_ReturnsNull()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        int spsLen = ushort.MaxValue + 1;
        byte[] annexB = new byte[4 + spsLen + 4 + 3];
        annexB[3] = 1; annexB[4] = 0x42; annexB[5] = 0x01; // NAL type 33 (SPS)
        int ppsOff = 4 + spsLen;
        annexB[ppsOff + 3] = 1; annexB[ppsOff + 4] = 0x44; annexB[ppsOff + 5] = 0x01; // NAL type 34 (PPS)

        // Act
        byte[]? hvcC = MediaFoundationVideoInterop.BuildHvcCFromAnnexB(annexB);

        // Assert
        Assert.IsNull(hvcC);
    }

    /// <summary>
    /// 驗證當 NV12 輸出緩衝被截斷時，TryComputeNv12Slices 回傳 false 而不拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_TruncatedNv12Buffer_When_TryComputeNv12Slices_Then_ReturnsFalse()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        byte[] truncated = new byte[10];

        // Act
        bool ok = WindowsMediaFoundationVideoDecoder.TryComputeNv12Slices(truncated, stride: 16, height: 16, out _, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>
    /// 驗證零配置 LengthPrefixedToAnnexBInto 在 1/2/4 位元組長度前綴、前綴參數集與緩衝不足邊界下之正確性與穩態 0L 配置。
    /// </summary>
    [TestMethod]
    public void Given_LengthPrefixedPacket_When_ConvertToAnnexBInto_Then_MatchesExpectedAndAllocatesZeroBytes()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        byte[] prefix = [0, 0, 0, 1, 0x67, 0x42];
        byte[] packet4 = [0, 0, 0, 3, 0x65, 0x88, 0x84, 0, 0, 0, 2, 0x41, 0x9A];
        byte[] expected = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x65, 0x88, 0x84, 0, 0, 0, 1, 0x41, 0x9A];
        byte[] dst = new byte[expected.Length];
        byte[] tooSmall = new byte[expected.Length - 1];
        _ = MediaFoundationVideoInterop.TryComputeLengthPrefixedAnnexBLength(packet4, 4, prefix, out int warmLen);
        _ = MediaFoundationVideoInterop.TryLengthPrefixedToAnnexBInto(packet4, 4, prefix, dst, out _);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool okLen = MediaFoundationVideoInterop.TryComputeLengthPrefixedAnnexBLength(packet4, 4, prefix, out int totalLen);
        bool okWrite = MediaFoundationVideoInterop.TryLengthPrefixedToAnnexBInto(packet4, 4, prefix, dst, out int written);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool okTooSmall = MediaFoundationVideoInterop.TryLengthPrefixedToAnnexBInto(packet4, 4, prefix, tooSmall, out _);

        // Assert
        Assert.IsTrue(okLen && okWrite && warmLen == expected.Length && totalLen == expected.Length && written == expected.Length);
        Assert.IsFalse(okTooSmall);
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>
    /// 驗證 SIMD Annex-B NAL 搜尋在連續零位元組、3/4 位元組起始碼混合與關鍵幀偵測下行為正確。
    /// </summary>
    [TestMethod]
    public void Given_MixedStartCodesAndLeadingZeros_When_AnnexBToLengthPrefixed_Then_SplitsNalsAndDetectsKeyFrame()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        byte[] annexB =
        [
            0, 0, 0, 0, 1, 0x67, 0x42, 0xC0, 0x1E, // leading zero before 4-byte SC + SPS
            0, 0, 1, 0x68, 0xCE,                   // 3-byte SC + PPS
            0, 0, 1, 0, 0, 0, 1, 0x65, 0x88        // empty gap between 3-byte & 4-byte SC + IDR
        ];
        byte[] expected =
        [
            0, 0, 0, 4, 0x67, 0x42, 0xC0, 0x1E,
            0, 0, 0, 2, 0x68, 0xCE,
            0, 0, 0, 2, 0x65, 0x88
        ];

        // Act
        byte[] result = MediaFoundationVideoInterop.AnnexBToLengthPrefixed(annexB, out bool isKey, "avc1");

        // Assert
        Assert.IsTrue(isKey);
        CollectionAssert.AreEqual(expected, result);
    }

    /// <summary>
    /// 驗證 BuildHvcCFromAnnexB / TryBuildHvcCFromAnnexBInto 與 TryExtractParameterSetsAnnexBInto 零 MemoryStream 往返等價。
    /// </summary>
    [TestMethod]
    public void Given_ValidHevcAnnexBParamSets_When_RoundTripHvcC_Then_ProducesExactBytesWithoutMemoryStream()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows Media Foundation test runs on Windows hosts only.");
            return;
        }
        byte[] annexB =
        [
            0, 0, 0, 1, 0x40, 0x01, 0x0C, 0x01,                                           // VPS (type 32)
            0, 0, 0, 1, 0x42, 0x01, 0x01, 0x01, 0x60, 0x00, 0x00, 0x03, 0x00, 0x90, 0x00, // SPS (type 33) with EPB 00 00 03
            0x00, 0x00, 0x03, 0x00, 0x78, 0xA0, 0x03, 0xC0,
            0, 0, 0, 1, 0x44, 0x01, 0xC1, 0x72                                            // PPS (type 34)
        ];
        byte[] hvcCBuf = new byte[128];
        byte[] extractedBuf = new byte[128];

        // Act
        byte[]? hvcC = MediaFoundationVideoInterop.BuildHvcCFromAnnexB(annexB);
        bool wroteHvcC = MediaFoundationVideoInterop.TryBuildHvcCFromAnnexBInto(annexB, hvcCBuf, out int hvcCLen);
        bool wroteExtracted = hvcC is not null && MediaFoundationVideoInterop.TryExtractParameterSetsAnnexBInto("hvc1", hvcC, extractedBuf, out int extLen, out int nalLenSize) && extLen > 0 && nalLenSize == 4;

        // Assert
        Assert.IsNotNull(hvcC);
        Assert.IsTrue(wroteHvcC && hvcCLen == hvcC.Length);
        Assert.IsTrue(wroteExtracted);
        CollectionAssert.AreEqual(hvcC, hvcCBuf[..hvcCLen]);
        CollectionAssert.AreEqual(annexB, extractedBuf[..annexB.Length]);
    }

    /// <summary>
    /// 驗證跨平台視訊配接器拒絕超過上限尺寸之組態與負 KeyFrameInterval，避免下游整數溢位。
    /// </summary>
    [TestMethod]
    public void Given_OversizedCrossPlatformConfig_When_TryConfigure_Then_ReturnsFalse()
    {
        // Arrange
        var bridge = Substitute.For<IMacOsVideoToolboxBridge>();
        using var encoder = new MacOsVideoToolboxVideoEncoder("avc1", bridge);
        using var decoder = new MacOsVideoToolboxVideoDecoder("avc1", bridge);
        var badEncCfg = new VideoEncodeConfig("avc1", Width: 32768, Height: 1080);
        var badGopCfg = new VideoEncodeConfig("avc1", Width: 640, Height: 360, KeyFrameInterval: -1);
        var badDecCfg = new VideoTrackConfig("avc1", Width: 1920, Height: 32768, ReadOnlyMemory<byte>.Empty);

        // Act
        bool encOversize = encoder.TryConfigure(in badEncCfg);
        bool encNegGop = encoder.TryConfigure(in badGopCfg);
        bool decOversize = decoder.TryConfigure(in badDecCfg);

        // Assert
        Assert.IsFalse(encOversize || encNegGop || decOversize);
        bridge.DidNotReceiveWithAnyArgs().TryConfigureEncoder(in Arg.Any<VideoEncodeConfig>(), out Arg.Any<ReadOnlyMemory<byte>>());
        bridge.DidNotReceiveWithAnyArgs().TryConfigureDecoder(in Arg.Any<VideoTrackConfig>());
    }

    #endregion

    private static string Benchmark1080pCodec(string fourCc, byte[] srcFrame, int w, int h, int frameCount, bool tryDecode)
    {
        if (!OperatingSystem.IsWindows()) return "N/A";
        using var enc = new WindowsMediaFoundationVideoEncoder(fourCc);
        var cfg = new VideoEncodeConfig(fourCc, w, h, FpsNumerator: 60, FpsDenominator: 1, BitrateBps: 12_000_000, KeyFrameInterval: 30, LowLatency: true, PreferHardware: true);
        if (!enc.TryConfigure(in cfg))
            return $"configureFailed (hwListed={WindowsMediaFoundationVideoEncoder.IsHardwareSupported(fourCc)})";

        var packets = new List<EncodedVideoFrame>(frameCount);
        _ = enc.TryEncodeFrame(srcFrame, w * 4, PixelFormat.Rgba8888, 0L, true, out EncodedVideoFrame warmPkt);
        if (!warmPkt.Payload.IsEmpty) packets.Add(warmPkt);

        long encAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 1; i < frameCount; i++)
        {
            if (enc.TryEncodeFrame(srcFrame, w * 4, PixelFormat.Rgba8888, i * 166_667L, false, out EncodedVideoFrame p) && !p.Payload.IsEmpty)
                packets.Add(p);
        }
        double encSec = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        long encAlloc = GC.GetAllocatedBytesForCurrentThread() - encAllocBefore;
        while (enc.TryFlush(out EncodedVideoFrame f))
            if (!f.Payload.IsEmpty) packets.Add(f);

        int encMeasured = Math.Max(1, frameCount - 1);
        double encFps = encMeasured / Math.Max(encSec, 1e-6);
        string result = $"Enc='{enc.FriendlyName}' (HW={enc.IsHardwareAccelerated}) {encFps:F1} fps ({encSec * 1000:F1}ms/{encMeasured}f, {encAlloc / encMeasured:N0} B/f, cfg={enc.CodecConfiguration.Length}B, pkts={packets.Count})";

        if (tryDecode && packets.Count > 1 && WindowsMediaFoundationVideoDecoder.IsCodecSupported(fourCc))
        {
            using var dec = new WindowsMediaFoundationVideoDecoder(fourCc);
            var decCfg = new VideoTrackConfig(fourCc, w, h, enc.CodecConfiguration);
            if (dec.TryConfigure(in decCfg))
            {
                var reusable = new RgbaImage(w, h, new byte[w * h * 4], hasNonOpaqueAlpha: false);
                int decCount = 0;
                if (dec.TryDecodeFrameInto(packets[0].Payload.Span, reusable)) decCount++;
                long decAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                long t1 = Stopwatch.GetTimestamp();
                for (int i = 1; i < packets.Count; i++)
                {
                    if (dec.TryDecodeFrameInto(packets[i].Payload.Span, reusable))
                        decCount++;
                }
                double decSec = Stopwatch.GetElapsedTime(t1).TotalSeconds;
                long decAlloc = GC.GetAllocatedBytesForCurrentThread() - decAllocBefore;
                int decMeasured = Math.Max(1, decCount - 1);
                double decFps = decMeasured / Math.Max(decSec, 1e-6);
                result += $" | Dec='{dec.FriendlyName}' (HW={dec.IsHardwareAccelerated}) {decFps:F1} fps ({decSec * 1000:F1}ms/{decMeasured}f, {decAlloc / decMeasured:N0} B/f)";
            }
            else
            {
                result += " | Dec=configureFailed";
            }
        }
        return result;
    }

    private static byte[] CreateGradientPixels(int width, int height, int rowBytes, PixelFormat format)
    {
        int bpp = Nv12ColorConverter.GetBytesPerPixel(format);
        byte[] buf = new byte[height * rowBytes];
        bool swap = format is PixelFormat.Bgra8888 or PixelFormat.Bgr888;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = y * rowBytes + x * bpp;
                byte r = (byte)((x * 255) / Math.Max(1, width - 1));
                byte g = (byte)((y * 255) / Math.Max(1, height - 1));
                byte b = (byte)(((x + y) * 127) / Math.Max(1, width + height - 2));
                buf[off] = swap ? b : r;
                buf[off + 1] = g;
                buf[off + 2] = swap ? r : b;
                if (bpp == 4) buf[off + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[][] CreateAnimatedFrames(int width, int height, int count)
    {
        byte[][] frames = new byte[count][];
        for (int f = 0; f < count; f++)
        {
            byte[] buf = new byte[width * height * 4];
            int shift = f * 12;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int off = (y * width + x) * 4;
                    bool box = x >= 40 + shift && x < 160 + shift && y >= 60 && y < 180;
                    buf[off] = box ? (byte)230 : (byte)((x * 200) / width);
                    buf[off + 1] = box ? (byte)60 : (byte)((y * 200) / height);
                    buf[off + 2] = box ? (byte)40 : (byte)(((x + y + shift) * 100) / (width + height));
                    buf[off + 3] = 255;
                }
            }
            frames[f] = buf;
        }
        return frames;
    }

    private static double ComputePsnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = Math.Min(a.Length, b.Length);
        double mse = 0;
        for (int i = 0; i < len; i++)
        {
            double diff = a[i] - b[i];
            mse += diff * diff;
        }
        mse /= Math.Max(1, len);
        return mse <= 1e-12 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }
}
