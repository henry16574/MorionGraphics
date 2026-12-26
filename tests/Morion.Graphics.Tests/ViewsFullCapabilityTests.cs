using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證桌面視圖核心（SIMD 髒矩形 BGRA/Pbgra32 轉換、零回讀 PresentPixmap / 10-bit 影像與動畫直呈、MorionWinUiView 完整生命週期與邏輯座標輸入）。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Platform-specific WinUI/COM assertions are guarded or injected with mock bridges.")]
public sealed class ViewsFullCapabilityTests
{
    private static string FixturePath(params string[] rel) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "RealCodecs", .. rel]);

    /// <summary>確認 ConvertRgbaToBgraSubRect 支援非預乘與預乘 Pbgra32 向量轉換且絕不污染髒矩形外像素。</summary>
    [TestMethod]
    public void Given_OpaqueAndTranslucentSubRect_When_ConvertRgbaToBgraSubRect_Then_SwapsAndPremultipliesStrictlyInsideBounds()
    {
        // Arrange
        const int w = 16, h = 8;
        byte[] src = new byte[w * h * 4];
        byte[] dstStraight = new byte[w * h * 4];
        byte[] dstPremul = new byte[w * h * 4];
        Array.Fill(dstStraight, (byte)0xCC);
        Array.Fill(dstPremul, (byte)0xCC);

        int pOpaque = ((2 * w) + 3) * 4;
        src[pOpaque] = 200; src[pOpaque + 1] = 100; src[pOpaque + 2] = 50; src[pOpaque + 3] = 255;
        int pHalf = ((3 * w) + 4) * 4;
        src[pHalf] = 200; src[pHalf + 1] = 100; src[pHalf + 2] = 50; src[pHalf + 3] = 128;

        // Act
        PixelConverter.ConvertRgbaToBgraSubRect(src, dstStraight, w, h, 2, 2, 6, 3, premultiplyAlpha: false);
        PixelConverter.ConvertRgbaToBgraSubRect(src, dstPremul, w, h, 2, 2, 6, 3, premultiplyAlpha: true);

        // Assert
        Assert.AreEqual(50, dstStraight[pOpaque]);
        Assert.AreEqual(100, dstStraight[pOpaque + 1]);
        Assert.AreEqual(200, dstStraight[pOpaque + 2]);
        Assert.AreEqual(255, dstStraight[pOpaque + 3]);

        Assert.AreEqual(25, dstPremul[pHalf]);
        Assert.AreEqual(50, dstPremul[pHalf + 1]);
        Assert.AreEqual(100, dstPremul[pHalf + 2]);
        Assert.AreEqual(128, dstPremul[pHalf + 3]);

        Assert.AreEqual(0xCC, dstStraight[0]);
        Assert.AreEqual(0xCC, dstPremul[0]);
    }

    /// <summary>確認 MorionWinUiView 支援尺寸與合成縮放變更、10-bit AVIF 與透明動畫直呈、卸載釋放重綁、快照擷取及邏輯指標事件。</summary>
    [TestMethod]
    public async Task Given_TurnkeyMorionWinUiView_When_ExercisingFullLifecycleMediaAndInput_Then_PresentsFramesAndManagesResourcesCleanly()
    {
        // Arrange
        Av1CodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        IWinUiSwapChainBridge bridge = Substitute.For<IWinUiSwapChainBridge>();
        bridge.TryQueryPanelNative(Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[1] = (nint)0x1100; ci[2] = 0; return true; });
        bridge.TryCreateDeviceAndSwapChain(Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<nint>(), out Arg.Any<int>())
            .Returns(ci => { ci[2] = (nint)0x2100; ci[3] = (nint)0x2200; ci[4] = (nint)0x3100; ci[5] = (nint)0x3200; ci[6] = 0; return true; });
        bridge.SetSwapChain(Arg.Any<nint>(), Arg.Any<nint>()).Returns(0);
        bridge.SetMatrixTransform(Arg.Any<nint>(), Arg.Any<float>(), Arg.Any<float>()).Returns(0);
        bridge.ResizeBuffers(Arg.Any<nint>(), Arg.Any<int>(), Arg.Any<int>()).Returns(0);
        bridge.UploadAndPresent(Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<uint>(), Arg.Any<WinUiDirtyRect?>()).Returns(0);

        var presenter = new WinUiSwapChainPanelPresenter(0x1001, 80, 60, 1f, bridge, () => true);
        using var view = new MorionWinUiView(presenter, useHardware: false);
        view.PaintSurface += c => { c.Clear(Color.Rgb(20, 120, 220)); c.FillRect(new RectF(4, 4, 20, 16), Color.Rgb(250, 80, 40)); };

        // Act & Assert: 渲染、邏輯縮放、快照
        view.NotifyCompositionScaleChanged(1.5f, 1.5f, 80, 60);
        Assert.AreEqual(120, presenter.PixelWidth);
        Assert.AreEqual(90, presenter.PixelHeight);
        Assert.IsTrue(view.TryCaptureSnapshot(out RgbaImage? snap) && snap is not null);
        Assert.AreEqual(120, snap.Width);

        // Act & Assert: 10-bit AVIF 零 RgbaImage 直呈與 AVIS 透明動畫逐幀播放
        byte[] avif10 = File.ReadAllBytes(FixturePath("Av1", "aom_10bit_420.avif"));
        Assert.IsTrue(view.TryDisplayImage(avif10, out PixmapInfo imgInfo, out string? imgErr), imgErr);
        Assert.AreEqual(64, imgInfo.Width);

        byte[] avis = File.ReadAllBytes(FixturePath("Av1Anim", "aom_inter_alpha.avif"));
        Assert.IsTrue(ImageCodec.TryOpenAnimation(avis, out IAnimatedImageDecoder? anim, out _) && anim is not null);
        using (anim)
        {
            Assert.IsTrue(view.TryDisplayNextAnimationFrame(anim, out int delayMs));
            Assert.IsTrue(delayMs >= 0);
        }

        // Act & Assert: 邏輯指標與滾輪事件
        MorionPointerEvent observed = default;
        view.PointerWheelLogical += e => observed = e;
        view.RaisePointerWheel(40f, 30f, 120, MorionPointerButtons.Left, MorionKeyModifiers.Control);
        Assert.AreEqual(40f, observed.LogicalPosition.X, 1e-3f);
        Assert.AreEqual(60f, observed.PixelPosition.X, 1e-3f);
        Assert.AreEqual(120, observed.WheelDelta);

        // Act & Assert: 動畫啟動停止與 Unloaded 釋放重綁
        int ticks = 0;
        view.TickSurface += (_, _) => Interlocked.Increment(ref ticks);
        view.StartAnimation(120.0);
        await Task.Delay(35).ConfigureAwait(false);
        await view.StopAnimationAsync().ConfigureAwait(false);
        Assert.IsTrue(ticks >= 1);

        view.NotifyUnloaded();
        Assert.IsFalse(view.Controller.HasActiveSurface);
        Assert.IsTrue(view.NotifyLoaded());
        Assert.IsTrue(view.Controller.HasActiveSurface);
    }
}
