using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>驗證獨立 Morion.Graphics.Codecs.Psd 多圖層 Unicode、無合併預覽自動合成、外掛啟停、Indexed/CMYK 與桌面放大鏡整合。</summary>
[TestClass]
[DoNotParallelize]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Mock WinUI bridge runs cross-platform.")]
public sealed class PsdLayeredTests
{
    [TestMethod]
    public void Given_MultiLayerUnicodeAnd16BitPsd_When_InspectingExtractingAndCompositingWithoutMergedSection_Then_Succeeds()
    {
        // Arrange
        PsdCodecBootstrap.Register();
        var bg = Pixmap.Allocate(new PixmapInfo(24, 18, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 24 * 18; i++) { bg.Span[i * 4] = 20; bg.Span[(i * 4) + 1] = 40; bg.Span[(i * 4) + 2] = 200; bg.Span[(i * 4) + 3] = 255; }

        var fg = Pixmap.Allocate(new PixmapInfo(8, 6, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 8 * 6; i++) { fg.Span[i * 4] = 240; fg.Span[(i * 4) + 1] = 60; fg.Span[(i * 4) + 2] = 30; fg.Span[(i * 4) + 3] = 255; }

        var hidden = Pixmap.Allocate(new PixmapInfo(24, 18, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        hidden.Span.Fill(255);

        byte[] psd = PsdCodec.EncodeLayered(24, 18, [
            new PsdLayerInput("背景底圖", bg),
            new PsdLayerInput("缺陷標記層 🔍", fg, Left: 6, Top: 5),
            new PsdLayerInput("隱藏輔助層", hidden, IsVisible: false)
        ]);

        // Act: 截除尾端 Merged Image Data 模擬關閉最大化相容性
        uint cmLen = BinaryPrimitives.ReadUInt32BigEndian(psd.AsSpan(26, 4));
        int resPos = 30 + (int)cmLen;
        uint resLen = BinaryPrimitives.ReadUInt32BigEndian(psd.AsSpan(resPos, 4));
        int lmPos = resPos + 4 + (int)resLen;
        uint lmLen = BinaryPrimitives.ReadUInt32BigEndian(psd.AsSpan(lmPos, 4));
        byte[] psdNoMerged = psd[..(lmPos + 4 + (int)lmLen)];

        bool docOk = PsdCodec.TryReadDocumentInfo(psd, out PsdDocumentInfo? doc, out _);
        bool layerOk = PsdCodec.TryDecodeLayer(psd, 1, out RgbaImage? layerImg, out PsdLayerInfo li, out _);
        bool compOk = PsdCodec.TryDecode(psdNoMerged, out RgbaImage? comp, out string? compErr);

        var pm16 = Pixmap.Allocate(new PixmapInfo(6, 6, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        BinaryPrimitives.WriteUInt16LittleEndian(pm16.Span[..2], 0xCAFE);
        BinaryPrimitives.WriteUInt16LittleEndian(pm16.Span.Slice(6, 2), 0xFFFF);
        byte[] psd16 = PsdCodec.EncodeLayered(6, 6, [new PsdLayerInput("16位元圖層", pm16)]);
        bool l16Ok = PsdCodec.TryDecodeLayerPixmap(psd16, 0, out Pixmap? dec16, out _, out _);

        // Assert
        Assert.IsTrue(docOk && doc is not null && doc.Layers.Count == 3);
        Assert.AreEqual("缺陷標記層 🔍", doc.Layers[1].Name);
        Assert.IsTrue(layerOk && layerImg is not null && li.Bounds == new RectI(6, 5, 8, 6));
        Assert.IsTrue(compOk && comp is not null, compErr);
        Assert.AreEqual(20, comp.RgbaPixels[((1 * 24) + 1) * 4]);
        Assert.AreEqual(240, comp.RgbaPixels[((7 * 24) + 8) * 4]);
        Assert.IsTrue(l16Ok && dec16 is not null && BinaryPrimitives.ReadUInt16LittleEndian(dec16.Span[..2]) == 0xCAFE);
    }

    [TestMethod]
    public void Given_BootstrapUnregisterCmykAndDesktopView_When_DecodingAndMagnifying_Then_EnforcesPluginBoundaryAndDisplays()
    {
        // Arrange: 1x1 8-bit CMYK PSD (C=255, M=0, Y=255, K=255 => RGB(255, 0, 255))
        using var cmykMs = new MemoryStream();
        cmykMs.Write("8BPS"u8);
        cmykMs.Write([0, 1, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 1, 0, 8, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 255, 0, 255, 255]);
        byte[] cmykPsd = cmykMs.ToArray();

        PsdCodecBootstrap.Unregister();
        try
        {
            Assert.IsTrue(ImageCodec.TryReadHeader(cmykPsd, out ImageHeaderInfo hdr) && hdr.Format == ImageFormat.Psd);
            Assert.IsFalse(ImageCodec.TryDecode(cmykPsd, out _, out string? unregErr));
            StringAssert.Contains(unregErr, "PSD_CODEC_NOT_REGISTERED");
        }
        finally
        {
            PsdCodecBootstrap.Register();
        }

        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[1] = (nint)0x1100; ci[2] = 0; return true; });
        bridge.TryCreateDeviceAndSwapChain(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[2] = (nint)0x2100; ci[3] = (nint)0x2200; ci[4] = (nint)0x3100; ci[5] = (nint)0x3200; ci[6] = 0; return true; });

        using var mainView = new MorionWinUiView(new WinUiSwapChainPanelPresenter(0x900, 64, 64, 1f, bridge, () => true), false);
        using var loupeView = new MorionWinUiView(new WinUiSwapChainPanelPresenter(0x901, 48, 48, 1f, bridge, () => true), false);

        Assert.IsTrue(mainView.TryDisplayImage(cmykPsd, out _, out string? dispErr), dispErr);
        Assert.IsTrue(loupeView.TryPresentLoupeFrom(mainView.Controller, new PointI(0, 0), new MorionPixelLoupeOptions(ZoomFactor: 8), out MorionLoupeSample s));
        Assert.AreEqual(new Color(255, 0, 255, 255), s.CenterColor);
    }
}
