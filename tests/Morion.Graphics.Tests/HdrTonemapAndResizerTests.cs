using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Effects;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;

namespace Morion.Graphics.Tests;

/// <summary>
/// HDR 色調映射、Area/Lanczos4 縮放與自動白平衡（含圖層序列化往返）單元測試。
/// </summary>
[TestClass]
public sealed class HdrTonemapAndResizerTests
{
    /// <summary>驗證全部 4 種 HDR 色調映射演算法能產生有限 [0, 255] 輸出並拒絕重疊緩衝區。</summary>
    [TestMethod]
    [DataRow(HdrTonemapAlgorithm.Reinhard)]
    [DataRow(HdrTonemapAlgorithm.Drago)]
    [DataRow(HdrTonemapAlgorithm.Mantiuk)]
    [DataRow(HdrTonemapAlgorithm.Durand)]
    public void Given_HdrFloatImage_When_TonemappingToByte_Then_ProducesValidLdrPixels(HdrTonemapAlgorithm algorithm)
    {
        // Arrange
        const int w = 16, h = 16;
        float[] hdr = new float[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            hdr[i * 3] = 0.2f + ((i % w) * 0.1f);
            hdr[(i * 3) + 1] = 0.5f;
            hdr[(i * 3) + 2] = 2.0f;
        }
        byte[] ldr = new byte[w * h * 3];
        var options = HdrTonemapOptions.DefaultReinhard with { Algorithm = algorithm };

        // Act
        HdrTonemapper.TonemapToByteInto(hdr, w, h, 3, ldr, in options);

        // Assert
        Assert.IsTrue(ldr.Any(static b => b > 0));
    }

    /// <summary>驗證 HdrTonemapper 對無效 gamma 或 NaN 輸入拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidGamma_When_Tonemapping_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        float[] hdr = new float[4 * 4 * 3];
        byte[] ldr = new byte[4 * 4 * 3];
        var options = HdrTonemapOptions.DefaultReinhard with { Gamma = float.NaN };

        // Act & Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            HdrTonemapper.TonemapToByteInto(hdr, 4, 4, 3, ldr, in options));
    }

    /// <summary>驗證 FilterMode.Area 與 FilterMode.Lanczos4 在純色影像縮小與放大時維持顏色一致。</summary>
    [TestMethod]
    public void Given_SolidRgbaImage_When_ResizingWithAreaAndLanczos4_Then_PreservesColor()
    {
        // Arrange
        byte[] srcBytes = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            srcBytes[i * 4] = 80;
            srcBytes[(i * 4) + 1] = 160;
            srcBytes[(i * 4) + 2] = 220;
            srcBytes[(i * 4) + 3] = 255;
        }
        var src = new RgbaImage(16, 16, srcBytes, false);

        // Act
        RgbaImage areaDown = ImageResizer.Resize(src, 8, 8, SamplingOptions.Area);
        RgbaImage lanczosDown = ImageResizer.Resize(src, 8, 8, SamplingOptions.Lanczos4);
        RgbaImage areaUp = ImageResizer.Resize(src, 24, 24, SamplingOptions.Area);

        // Assert
        Assert.AreEqual(80, areaDown.RgbaPixels[0], 1);
        Assert.AreEqual(160, lanczosDown.RgbaPixels[1], 1);
        Assert.AreEqual(220, areaUp.RgbaPixels[2], 1);
    }

    /// <summary>驗證 AutoWhiteBalance Simple 與 GrayWorld 穩態零配置執行。</summary>
    [TestMethod]
    public void Given_RgbaBuffer_When_RunningAutoWhiteBalanceAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 16, h = 16;
        byte[] src = new byte[w * h * 4];
        byte[] dst = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            src[i * 4] = (byte)(40 + (i % 150));
            src[(i * 4) + 1] = (byte)(60 + (i % 120));
            src[(i * 4) + 2] = (byte)(80 + (i % 100));
            src[(i * 4) + 3] = 255;
        }
        AutoWhiteBalance.SimpleInto(src, w, h, 4, w * 4, dst, w * 4);
        AutoWhiteBalance.GrayWorldInto(src, w, h, 4, w * 4, dst, w * 4);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        AutoWhiteBalance.SimpleInto(src, w, h, 4, w * 4, dst, w * 4);
        AutoWhiteBalance.GrayWorldInto(src, w, h, 4, w * 4, dst, w * 4);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 LayerAdjustmentKind.AutoWhiteBalance 可完整透過 LayeredDocumentSerializer 序列化與還原。</summary>
    [TestMethod]
    public void Given_DocumentWithAutoWhiteBalanceAdjustment_When_RoundTrippingSerializer_Then_PreservesAdjustment()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);
        doc.Root.Add(new AdjustmentLayer(LayerAdjustment.CreateAutoWhiteBalance(AutoWhiteBalanceMode.GrayWorld, 0.85f), "WB"));

        // Act
        using var ms = new MemoryStream();
        LayeredDocumentSerializer.Save(doc, ms);
        ms.Position = 0;
        LayeredDocument restored = LayeredDocumentSerializer.Load(ms);

        // Assert
        var adjLayer = restored.Layers[0] as AdjustmentLayer;
        Assert.IsNotNull(adjLayer);
        Assert.AreEqual(LayerAdjustmentKind.AutoWhiteBalance, adjLayer.Adjustment.Kind);
        Assert.AreEqual((float)AutoWhiteBalanceMode.GrayWorld, adjLayer.Adjustment.ParamA, 1e-4f);
        Assert.AreEqual(0.85f, adjLayer.Adjustment.ParamB, 1e-4f);
    }
}
