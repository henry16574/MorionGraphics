using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using Morion.Graphics.Video;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證視訊 B-Frame 跳轉重排、管線解碼回退、PDF/XPS 文件匯出與桌面／WinUI 視圖控制器審查修復項目。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Mock host and WinUI bridges run cross-platform.")]
public sealed class AuditVideoDocsViewsRegressionTests
{
    /// <summary>驗證 B-Frame 串流於 TrySeekToFrame 後透過 TryReadNextFramePixmapInto 準確輸出目標顯示幀序且不遺失影格。</summary>
    [TestMethod]
    public void Given_BFrameStream_When_SeekingToMiddleFrameAndReadingPixmapInto_Then_ReturnsTargetFrameIndex()
    {
        // Arrange
        var packets = new[]
        {
            new VideoPacket(0, new byte[] { 10 }, TimeSpan.Zero, TimeSpan.FromMilliseconds(33), true),
            new VideoPacket(2, new byte[] { 30 }, TimeSpan.FromMilliseconds(66), TimeSpan.FromMilliseconds(33), false),
            new VideoPacket(1, new byte[] { 20 }, TimeSpan.FromMilliseconds(33), TimeSpan.FromMilliseconds(33), false)
        };
        int cursor = 0;
        var demuxer = Substitute.For<IVideoDemuxer>();
        demuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "hvc1", Width = 2, Height = 2, FrameCount = 3, ReorderWindowDepth = 1 });
        demuxer.SeekToFrameIndex(Arg.Any<int>()).Returns(ci => { cursor = 0; return true; });
        demuxer.TryReadNextPacket(out Arg.Any<VideoPacket?>()).Returns(ci =>
        {
            if (cursor >= packets.Length) { ci[0] = null; return false; }
            ci[0] = packets[cursor++];
            return true;
        });
        using var reader = new VideoReader(demuxer, new ByteMarkerVideoDecoder(), ownsDemuxer: false);
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool seekOk = reader.TrySeekToFrame(1);
        bool readOk = reader.TryReadNextFramePixmapInto(dst, out VideoSpanFrameInfo info);

        // Assert
        Assert.IsTrue(seekOk);
        Assert.IsTrue(readOk);
        Assert.AreEqual(1, info.FrameIndex);
        Assert.AreEqual((byte)20, dst[0]);
    }

    /// <summary>驗證管線解碼器之 TryReceiveFramePixmapInto 回傳 false 時 VideoReader 安全回退且不破壞佇列順序。</summary>
    [TestMethod]
    public void Given_PipelinedDecoderFailingPixmapReadback_When_ReadingPixmapInto_Then_FallsBackWithoutDroppingFrame()
    {
        // Arrange
        var packets = new[]
        {
            new VideoPacket(0, new byte[] { 42 }, TimeSpan.Zero, TimeSpan.FromMilliseconds(33), true)
        };
        int cursor = 0;
        var demuxer = Substitute.For<IVideoDemuxer>();
        demuxer.StreamInfo.Returns(new VideoStreamInfo { CodecFourCc = "av01", Width = 2, Height = 2, FrameCount = 1 });
        demuxer.TryReadNextPacket(out Arg.Any<VideoPacket?>()).Returns(ci =>
        {
            if (cursor >= packets.Length) { ci[0] = null; return false; }
            ci[0] = packets[cursor++];
            return true;
        });
        using var reader = new VideoReader(demuxer, new FailingPixmapPipelinedDecoder(), ownsDemuxer: false);
        byte[] dst = new byte[2 * 2 * 4];

        // Act
        bool ok = reader.TryReadNextFramePixmapInto(dst, out VideoSpanFrameInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(0, info.FrameIndex);
        Assert.AreEqual((byte)42, dst[0]);
    }

    /// <summary>驗證 PDF 寫入器處理斜體文字、自訂行高與翻轉影像裁切時產出有效 PDF 1.7 文件。</summary>
    [TestMethod]
    public void Given_ItalicMultilineTextAndFlippedCroppedImage_When_WrittenToPdf_Then_ProducesValidPdf()
    {
        // Arrange
        using var ms = new MemoryStream();
        var img = new RgbaImage(8, 8, new byte[8 * 8 * 4]);

        // Act
        using (var pdf = new PdfDocumentWriter(ms, leaveOpen: true, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = pdf.BeginPage(200f, 150f))
            {
                c.DrawText("Line1\nLine2", new RectF(10f, 10f, 180f, 80f), new TextStyle("Helvetica", 12f, Color.Black, Italic: true, LineHeight: 1.5f));
                c.DrawImage(img, new RectF(1f, 1f, 4f, 4f), new RectF(10f, 90f, 40f, 40f), flipHorizontal: true, flipVertical: true);
            }
            pdf.Close();
        }
        string text = Encoding.Latin1.GetString(ms.ToArray());

        // Assert
        StringAssert.StartsWith(text, "%PDF-1.7");
        StringAssert.Contains(text, "%%EOF");
    }

    /// <summary>驗證 XPS 寫入器於 StringBuilder 區塊邊界遇到代理字組（Surrogate Pair）時產出合法 UTF-8 XML。</summary>
    [TestMethod]
    public void Given_TextWithSurrogatePairsAcrossLongDocument_When_WrittenToXps_Then_ProducesValidUtf8FixedPage()
    {
        // Arrange
        using var ms = new MemoryStream();
        string longEmojiText = new string('A', 7999) + "😀" + new string('B', 50);

        // Act
        using (var xps = new XpsDocumentWriter(ms, metadata: null, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = xps.BeginPage(400f, 400f))
            {
                c.DrawText(longEmojiText, new RectF(10f, 10f, 380f, 200f), new TextStyle("Segoe UI", 12f, Color.Black));
            }
            xps.Close();
        }
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        ZipArchiveEntry? pageEntry = zip.GetEntry("Documents/1/Pages/1.fpage");

        // Assert
        Assert.IsNotNull(pageEntry);
        using var sr = new StreamReader(pageEntry.Open(), new UTF8Encoding(false, throwOnInvalidBytes: true));
        string xml = sr.ReadToEnd();
        StringAssert.Contains(xml, "FixedPage");
    }

    /// <summary>驗證 MorionWinUiView.Attach 接收非 SwapChainPanel 託管物件時不誤綁定且回報明確錯誤訊息。</summary>
    [TestMethod]
    public void Given_NonSwapChainPanelObject_When_MorionWinUiViewAttach_Then_LeavesSwapChainUnattachedOrThrows()
    {
        // Arrange
        object plainObject = new();
        MorionWinUiView? view = null;
        NotSupportedException? caught = null;

        // Act
        try
        {
            view = MorionWinUiView.Attach(plainObject, 320, 240);
        }
        catch (NotSupportedException ex)
        {
            caught = ex;
        }

        // Assert
        if (caught is not null)
        {
            StringAssert.Contains(caught.Message, "FromHandle");
        }
        else
        {
            Assert.IsNotNull(view);
            using (view)
            {
                Assert.IsFalse(view.Presenter.IsSwapChainAttached);
                if (OperatingSystem.IsWindows())
                {
                    Assert.IsNotNull(view.Presenter.LastError);
                    StringAssert.Contains(view.Presenter.LastError, "ISwapChainPanelNative");
                }
            }
        }
    }

    /// <summary>驗證 MorionWinUiView 尺寸更新保留非等比 ScaleY 並支援非同步 DisposeAsync。</summary>
    [TestMethod]
    public async Task Given_NonUniformCompositionScale_When_NotifySizeChangedAndDisposeAsync_Then_PreservesScaleY()
    {
        // Arrange
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[1] = (nint)0x1100; ci[2] = 0; return true; });
        bridge.TryCreateDeviceAndSwapChain(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[2] = (nint)0x2100; ci[3] = (nint)0x2200; ci[4] = (nint)0x3100; ci[5] = (nint)0x3200; ci[6] = 0; return true; });
        var presenter = new WinUiSwapChainPanelPresenter(0x900, 100, 100, 1f, bridge, () => true);
        presenter.UpdateCompositionScale(1.5f, 2.0f);
        var view = new MorionWinUiView(presenter, useHardware: false);

        // Act
        view.NotifySizeChanged(200, 100, renderNow: false);
        float actualScaleY = presenter.CompositionScaleY;
        await view.DisposeAsync();

        // Assert
        Assert.AreEqual(2.0f, actualScaleY, 1e-4f);
    }

    /// <summary>驗證 MorionRenderLoop 拒絕 NaN 或 Infinity 之 targetFps。</summary>
    [TestMethod]
    public void Given_NaNTargetFps_When_ConstructingMorionRenderLoop_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        host.DpiScale.Returns(1f);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);

        // Act
        Action act = () => _ = new MorionRenderLoop(ctrl, double.NaN);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 MorionRenderLoop 於 DisposeAsync 後禁止再次 Start。</summary>
    [TestMethod]
    public async Task Given_DisposedMorionRenderLoop_When_StartCalled_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        host.DpiScale.Returns(1f);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);
        var loop = new MorionRenderLoop(ctrl, 60.0);
        await loop.DisposeAsync();

        // Act
        Action act = () => loop.Start((_, _) => { });

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 MorionSurfaceController.TryPresentEncodedImage 拒絕超過 MaxPixelCount 之巨型 BMP 標頭。</summary>
    [TestMethod]
    public void Given_OversizedBmpHeader_When_TryPresentEncodedImage_Then_ReturnsFalseWithImageTooLarge()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        host.DpiScale.Returns(1f);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);
        byte[] bmp = new byte[54];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 30_000);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 30_000);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 32);

        // Act
        bool ok = ctrl.TryPresentEncodedImage(bmp, out _, out string? err);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("IMAGE_TOO_LARGE", err);
    }

    /// <summary>驗證 MorionPixelLoupe.DrawCanvasOverlay 收到非有限或負值 lensSizeDip 時安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidLensSizeDip_When_DrawCanvasOverlay_Then_ReturnsFalse()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        host.DpiScale.Returns(1f);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);
        using var buf = new CommandBuffer(4);
        using var canvas = new FrameCanvas(buf);

        // Act
        bool ok = MorionPixelLoupe.DrawCanvasOverlay(canvas, ctrl, new PointF(8, 8), 16, 16, MorionPixelLoupeOptions.Default, out _, lensSizeDip: float.NaN);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證 InvalidateLogical 收到 NaN 矩形時安全忽略而不拋出例外。</summary>
    [TestMethod]
    public void Given_NaNLogicalRect_When_InvalidateLogical_Then_DoesNotThrow()
    {
        // Arrange
        IMorionSurfaceHost host = Substitute.For<IMorionSurfaceHost>();
        host.PixelWidth.Returns(16);
        host.PixelHeight.Returns(16);
        host.DpiScale.Returns(1f);
        using var ctrl = new MorionSurfaceController(host, useHardware: false);

        // Act
        Action act = () => ctrl.InvalidateLogical(new RectF(float.NaN, 0f, 10f, 10f));

        // Assert
        act();
    }

    private sealed class ByteMarkerVideoDecoder : IVideoTrackDecoder
    {
        public string CodecFourCc => "hvc1";
        public bool TryConfigure(in VideoTrackConfig config) => true;
        public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
        {
            byte v = packetBytes.IsEmpty ? (byte)0 : packetBytes[0];
            byte[] px = new byte[16];
            Array.Fill(px, v);
            frame = new RgbaImage(2, 2, px);
            return !packetBytes.IsEmpty;
        }
        public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => false;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class FailingPixmapPipelinedDecoder : IVideoTrackDecoder
    {
        private readonly Queue<byte> _queue = new();
        public string CodecFourCc => "av01";
        public bool SupportsPipelinedDecode => true;
        public bool TryConfigure(in VideoTrackConfig config) => true;
        public bool TrySubmitPacket(ReadOnlySpan<byte> packetBytes, TimeSpan pts, TimeSpan duration, bool isKeyFrame)
        {
            if (packetBytes.IsEmpty) return false;
            _queue.Enqueue(packetBytes[0]);
            return true;
        }
        public bool TryReceiveFramePixmapInto(Span<byte> destination, PixelFormat? targetFormat, int destinationRowBytes, out PixmapInfo info)
        {
            info = default;
            return false;
        }
        public bool TryReceiveFrame([NotNullWhen(true)] out RgbaImage? frame)
        {
            if (_queue.Count == 0) { frame = null; return false; }
            byte v = _queue.Dequeue();
            byte[] px = new byte[16];
            Array.Fill(px, v);
            frame = new RgbaImage(2, 2, px);
            return true;
        }
        public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
        {
            byte v = packetBytes.IsEmpty ? (byte)0 : packetBytes[0];
            byte[] px = new byte[16];
            Array.Fill(px, v);
            frame = new RgbaImage(2, 2, px);
            return !packetBytes.IsEmpty;
        }
        public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => false;
        public void Reset() => _queue.Clear();
        public void Dispose() => _queue.Clear();
    }
}
