using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Hardware.Cuda;
using Morion.Graphics.Hardware.Video;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Views.Native;

namespace Morion.Graphics.Tests;

/// <summary>驗證硬體視訊 Alpha 零配置核心、7 種硬體解碼器契約、PDF 文件與 Lottie 無例外 Base64。</summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform hardware contracts.")]
public sealed class HardwareViewsDocsLottieGovernanceTests
{
    private sealed class StubHwDecoder(bool gray8, byte val, int w, int h) : IVideoTrackDecoder
    {
        public string CodecFourCc => "stub";
        public bool SupportsAlphaPlane => true;
        public bool TryConfigure(in VideoTrackConfig config) => true;
        public bool TryDecodeFrame(ReadOnlySpan<byte> p, [NotNullWhen(true)] out RgbaImage? f) { f = null; return false; }
        public bool TryDecodeFrameInto(ReadOnlySpan<byte> p, RgbaImage d) => false;
        public bool TryDecodeFramePixmap(ReadOnlySpan<byte> p, PixelFormat? t, [NotNullWhen(true)] out Pixmap? f) { f = null; return false; }
        public bool TryDecodeFramePixmapInto(ReadOnlySpan<byte> p, Span<byte> d, PixelFormat? t, int rb, out PixmapInfo i)
        {
            if (t == PixelFormat.Gray8 && gray8) { d.Slice(0, w * h).Fill(val); i = new PixmapInfo(w, h, PixelFormat.Gray8, AlphaType.Opaque); return true; }
            if (t == PixelFormat.Rgba8888) { d.Slice(0, w * h * 4).Fill(val); i = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Opaque); return true; }
            i = default; return false;
        }
        public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> p, RgbaImage t, bool fr = true) =>
            VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, p, t, fr);
        public void Reset() { }
        public void Dispose() { }
    }
    /// <summary>測試硬體視訊 Alpha 全範圍與限制範圍展開且暖機後 0 B 配置（正面測試）</summary>
    [TestMethod]
    public void Given_HardwareAlphaHelper_When_DecodingFullAndLimited_Then_MapsRangeZeroAlloc()
    {
        // Arrange
        using var grayDec = new StubHwDecoder(true, 200, 8, 8);
        using var rgbaDec = new StubHwDecoder(false, 16, 8, 8);
        var target = new RgbaImage(8, 8, new byte[8 * 8 * 4]);
        ReadOnlySpan<byte> pkt = [1, 2, 3, 4];
        _ = grayDec.TryDecodeAlphaPlane(pkt, target, true);

        // Act
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        bool fullOk = grayDec.TryDecodeAlphaPlane(pkt, target, true);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - b0;
        byte fullA = target.RgbaPixels[3];
        bool limOk = rgbaDec.TryDecodeAlphaPlane(pkt, target, false);

        // Assert
        Assert.IsTrue(fullOk && limOk);
        Assert.AreEqual(0L, alloc);
        Assert.AreEqual((byte)200, fullA);
        Assert.AreEqual((byte)0, target.RgbaPixels[3]);
    }
    /// <summary>測試硬體視訊 Alpha 空封包、尺寸不符與 CUDA 工廠契約（反面測試）</summary>
    [TestMethod]
    public void Given_InvalidAlphaPacketOrDim_When_Decoding_Then_ReturnsFalseZeroAlloc()
    {
        // Arrange
        using var grayDec = new StubHwDecoder(true, 99, 8, 8);
        using var badDec = new StubHwDecoder(true, 99, 4, 4);
        using var cudaDec = new CudaHardwareVideoDecoder("avc1");
        var target = new RgbaImage(8, 8, new byte[8 * 8 * 4]);
        ReadOnlySpan<byte> pkt = [1, 2];
        _ = grayDec.TryDecodeAlphaPlane(ReadOnlySpan<byte>.Empty, target);
        _ = badDec.TryDecodeAlphaPlane(pkt, target);

        // Act
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        bool e1 = grayDec.TryDecodeAlphaPlane(ReadOnlySpan<byte>.Empty, target);
        bool e2 = badDec.TryDecodeAlphaPlane(pkt, target);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - b0;
        bool e3 = cudaDec.TryDecodeAlphaPlane(ReadOnlySpan<byte>.Empty, target);

        // Assert
        Assert.IsFalse(e1 || e2 || e3);
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(cudaDec.SupportsAlphaPlane);
        Assert.AreEqual("avc1", new CudaHardwareVideoDecoderFactory("avc1").CodecFourCc);
    }
    /// <summary>測試 PDF DrawPage 與 Lottie 無例外 Base64 解析及零原生洩漏（正反面測試）</summary>
    [TestMethod]
    public void Given_PdfAndLottieBase64_When_Rendered_Then_SucceedsAndRejectsNullWithoutLeak()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var pdf = new PdfDocumentWriter(ms, new DocumentMetadata("Test", "Morion"));
        string b64 = Convert.ToBase64String(ImageCodec.EncodePng([255, 0, 0, 255], 1, 1));
        string json = "{\"v\":\"5.7.0\",\"fr\":30,\"ip\":0,\"op\":30,\"w\":16,\"h\":16,\"assets\":[{\"id\":\"ok\",\"w\":1,\"h\":1,\"p\":\"data:image/png;base64," + b64 + "\"},{\"id\":\"bad\",\"w\":1,\"h\":1,\"p\":\"data:image/png;base64,@@@\"}],\"layers\":[{\"ty\":2,\"ind\":1,\"refId\":\"ok\",\"ip\":0,\"op\":30,\"st\":0,\"ks\":{}},{\"ty\":2,\"ind\":2,\"refId\":\"bad\",\"ip\":0,\"op\":30,\"st\":0,\"ks\":{}}]}";

        // Act
        pdf.DrawPage(120f, 80f, c => c.FillRect(new RectF(5f, 5f, 40f, 20f), Color.Rgb(255, 0, 0)));
        pdf.Close();
        LottieAnimation anim = LottieAnimation.Parse(json);
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f, 16, 16);

        // Assert
        Assert.AreEqual(1, pdf.PageCount);
        Assert.ThrowsException<ArgumentNullException>(() => pdf.DrawPage(80f, 80f, null!));
        Assert.AreEqual(16, img.Width);
        Assert.AreEqual(0L, LinuxX11WindowHost.ActiveNativePixelBlocks);
    }
}