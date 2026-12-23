using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public class WebPLossyPipelineConsistencyTests
{
    /// <summary>建立含平滑漸層與偽隨機細節的大型 RGBA 影像，確保編碼後同時出現多種預測模式與非零係數。</summary>
    private static byte[] CreateTexturedRgba(int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        uint seed = 0x1234ABCDu;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                seed = (seed * 1664525u) + 1013904223u;
                int noise = (int)((seed >> 24) & 0x1F) - 16;
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)Math.Clamp((x * 255 / w) + noise, 0, 255);
                rgba[o + 1] = (byte)Math.Clamp((y * 255 / h) + noise, 0, 255);
                rgba[o + 2] = (byte)Math.Clamp(((x + y) * 255 / (w + h)) + noise, 0, 255);
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }

    /// <summary>驗證大型 VP8 影像啟用後處理管線與完全單緒解碼時，輸出像素逐位元組完全一致。</summary>
    [TestMethod]
    public void Given_LargeLossyWebP_When_DecodedWithAndWithoutPipeline_Then_PixelsAreBitIdentical()
    {
        // Arrange
        const int w = 640, h = 480;
        byte[] webp = WebPEncoder.EncodeLossy(CreateTexturedRgba(w, h), w, h, quality: 75);
        ReadOnlySpan<byte> vp8Payload = webp.AsSpan(20);

        // Act
        bool serialOk = WebPLossyVp8Decoder.TryDecode(vp8Payload, allowPipeline: false, out RgbaImage? serial);
        bool pipelinedOk = WebPLossyVp8Decoder.TryDecode(vp8Payload, allowPipeline: true, out RgbaImage? pipelined);

        // Assert
        Assert.IsTrue(serialOk);
        Assert.IsTrue(pipelinedOk);
        Assert.AreEqual(serial!.Width, pipelined!.Width);
        Assert.AreEqual(serial.Height, pipelined.Height);
        CollectionAssert.AreEqual(serial.RgbaPixels, pipelined.RgbaPixels);
    }

    /// <summary>驗證反覆並行解碼大型 VP8 影像時管線不產生競爭條件，所有結果與單緒基準一致。</summary>
    [TestMethod]
    public void Given_LargeLossyWebP_When_DecodedConcurrentlyWithPipeline_Then_AllResultsMatchSerial()
    {
        // Arrange
        const int w = 576, h = 544;
        byte[] webp = WebPEncoder.EncodeLossy(CreateTexturedRgba(w, h), w, h, quality: 85);
        byte[] payload = webp.AsSpan(20).ToArray();
        WebPLossyVp8Decoder.TryDecode(payload, allowPipeline: false, out RgbaImage? baseline);

        // Act
        var results = new byte[6][];
        Parallel.For(0, results.Length, i =>
        {
            WebPLossyVp8Decoder.TryDecode(payload, allowPipeline: true, out RgbaImage? img);
            results[i] = img!.RgbaPixels;
        });

        // Assert
        for (int i = 0; i < results.Length; i++)
        {
            CollectionAssert.AreEqual(baseline!.RgbaPixels, results[i]);
        }
    }
}