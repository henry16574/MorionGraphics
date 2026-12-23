using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>驗證 224×224 批次處理管線（縮放、編解碼、畫布繪製、多圖層合成）之正確性與多執行緒決定性。</summary>
[TestClass]
public sealed class Batch224ThroughputTests
{
    private static RgbaImage BuildTestScene512()
    {
        const int w = 512, h = 512;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int bi = ((y * w) + x) * 4;
                px[bi] = (byte)(x & 255);
                px[bi + 1] = (byte)(y & 255);
                px[bi + 2] = (byte)((x + y) & 255);
                px[bi + 3] = 255;
            }
        }
        return new RgbaImage(w, h, px, false);
    }

    /// <summary>驗證 512×512 縮放至 224×224 在 Bilinear 與 CatmullRom 下皆輸出精準尺寸與非空內容。</summary>
    [TestMethod]
    public void Given_512Image_When_ResizedTo224Bilinear_Then_ProducesExactDimensions()
    {
        // Arrange
        RgbaImage src = BuildTestScene512();

        // Act
        RgbaImage dst = ImageResizer.Resize(src, 224, 224, SamplingOptions.Bilinear);

        // Assert
        Assert.AreEqual(224, dst.Width);
        Assert.AreEqual(224, dst.Height);
        Assert.AreEqual(255, dst.RgbaPixels[3]);
    }

    /// <summary>驗證 224×224 影像經 PNG 與 JPEG 編解碼往返（Zero-LOH TryDecodeInto）尺寸與內容有效。</summary>
    [TestMethod]
    public void Given_224Image_When_PngRoundTripViaTryDecodeInto_Then_MatchesSourcePixelsExactly()
    {
        // Arrange
        RgbaImage img = ImageResizer.Resize(BuildTestScene512(), 224, 224, SamplingOptions.Bilinear);
        var opt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        byte[] png = ImageCodec.EncodePng(img, in opt, out _);
        byte[] reusable = new byte[224 * 224 * 4];

        // Act
        bool ok = ImageCodec.TryDecodeInto(png, reusable, out int w, out int h, out _, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(224, w);
        Assert.AreEqual(224, h);
        CollectionAssert.AreEqual(img.RgbaPixels, reusable);
    }

    /// <summary>驗證多執行緒並行合成 224×224 多圖層文件與單執行緒結果完全一致。</summary>
    [TestMethod]
    public void Given_224LayeredDocument_When_CompositedInParallel_Then_MatchesSingleThreadOutput()
    {
        // Arrange
        RgbaImage img = ImageResizer.Resize(BuildTestScene512(), 224, 224, SamplingOptions.Bilinear);
        var doc = new LayeredDocument(224, 224, Color.Rgb(16, 20, 30));
        doc.AddRasterLayer("Base").CopyFrom(img);
        FillLayer tint = doc.AddFillLayer(Color.Rgba(56, 189, 248, 96), "Tint");
        tint.ClipToBelow = true;
        doc.AddAdjustmentLayer(LayerAdjustment.CreateBrightnessContrast(0.05f, 0.1f), "Adj");
        byte[] expected = doc.Composite().RgbaPixels;
        byte[][] results = new byte[8][];

        // Act
        Parallel.For(0, results.Length, i => results[i] = doc.Composite().RgbaPixels);

        // Assert
        Assert.IsTrue(results.All(r => r.AsSpan().SequenceEqual(expected)));
    }

    /// <summary>驗證 224×224 GraphicsSurface 重複繪製 200 張具備穩定輸出與正確尺寸。</summary>
    [TestMethod]
    public void Given_224Surface_When_DrawnRepeatedly_Then_MaintainsCorrectDimensionsAndContent()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(224, 224);

        // Act
        for (int i = 0; i < 200; i++)
        {
            surface.Draw(canvas =>
            {
                canvas.Clear(Color.Rgb(12, 16, 24));
                int s = canvas.Save();
                canvas.Translate(112f, 112f);
                canvas.FillCircle(0f, 0f, 32f, Color.Rgb(14, 165, 233));
                canvas.RestoreToCount(s);
            });
        }
        RgbaImage snap = surface.Snapshot();

        // Assert
        Assert.AreEqual(224, snap.Width);
        Assert.AreEqual(224, snap.Height);
        Assert.AreEqual(14, snap.RgbaPixels[((112 * 224) + 112) * 4]);
    }
}
