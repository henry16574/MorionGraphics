using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證 Google WebP Lossless (<c>VP8L</c>) 預測器模式 11 平手決勝規則與奇數尺寸半透明無損往返一致性。</summary>
[TestClass]
public class WebPLosslessPredictorTests
{
    /// <summary>測試當左方與上方預測距離完全平手（distL == distT）時，SelectPredictor 須依 RFC 9649 §3.7.1 回傳上方像素 T（重現 (91, 1) 回歸數值）。</summary>
    [TestMethod]
    public void Given_TieBetweenLeftAndTopDistance_When_SelectPredictor_Then_ReturnsTopPixel()
    {
        // Arrange
        const uint tl = 0xFF46A1D4u;
        const uint t = 0xFF47A1D3u;
        const uint l = 0xFF46A1D2u;

        // Act
        uint result = WebPDecoder.SelectPredictor(l, t, tl);

        // Assert
        Assert.AreEqual(t, result);
    }

    /// <summary>測試當左方預測距離嚴格小於上方距離（distL &lt; distT）時，SelectPredictor 須回傳左方像素 L。</summary>
    [TestMethod]
    public void Given_LeftDistanceStrictlySmallerThanTopDistance_When_SelectPredictor_Then_ReturnsLeftPixel()
    {
        // Arrange
        const uint tl = 0xFF404040u;
        const uint t = 0xFF414040u;
        const uint l = 0xFF604040u;

        // Act
        uint result = WebPDecoder.SelectPredictor(l, t, tl);

        // Assert
        Assert.AreEqual(l, result);
    }

    /// <summary>測試當上方預測距離嚴格小於左方距離（distL &gt; distT）時，SelectPredictor 須回傳上方像素 T。</summary>
    [TestMethod]
    public void Given_TopDistanceStrictlySmallerThanLeftDistance_When_SelectPredictor_Then_ReturnsTopPixel()
    {
        // Arrange
        const uint tl = 0xFF404040u;
        const uint t = 0xFF604040u;
        const uint l = 0xFF414040u;

        // Act
        uint result = WebPDecoder.SelectPredictor(l, t, tl);

        // Assert
        Assert.AreEqual(t, result);
    }

    /// <summary>測試當包含 Alpha 通道差異且純量路徑計算出平手距離（sDistL == sDistT）時，SelectPredictorScalar 須回傳上方像素 T。</summary>
    [TestMethod]
    public void Given_TieBetweenLeftAndTopDistanceWithAlpha_When_SelectPredictorScalar_Then_ReturnsTopPixel()
    {
        // Arrange
        const uint tl = 0x80405060u;
        const uint t = 0x85405060u;
        const uint l = 0x80455060u;

        // Act
        uint result = WebPDecoder.SelectPredictorScalar(l, t, tl);

        // Assert
        Assert.AreEqual(t, result);
    }

    /// <summary>測試奇數非 16 對齊尺寸（643x477）之半透明 RGBA 影像經 WebP 無損編解碼往返後，所有像素與 Alpha 旗標須完全一致。</summary>
    [TestMethod]
    public void Given_OddDimensionTranslucentImage_When_EncodedAndDecodedLossless_Then_PixelsMatchExactly()
    {
        // Arrange
        const int w = 643;
        const int h = 477;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int o = row + (x * 4);
                rgba[o] = (byte)((x * 3 + y) & 0xFF);
                rgba[o + 1] = (byte)((y * 5 + x) & 0xFF);
                rgba[o + 2] = (byte)((x ^ y) & 0xFF);
                rgba[o + 3] = (byte)((x + y) % 256);
            }
        }
        byte[] encoded = WebPEncoder.EncodeLossless(rgba, w, h);

        // Act
        bool ok = WebPDecoder.TryDecode(encoded, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        Assert.IsTrue(decoded.HasNonOpaqueAlpha);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>測試無效的 WebP 檔頭簽章傳入 TryDecode 時，應回傳 false 並輸出 null 影像。</summary>
    [TestMethod]
    public void Given_InvalidWebPSignature_When_TryDecode_Then_ReturnsFalseAndNullImage()
    {
        // Arrange
        byte[] invalidData = "NOT_A_WEBP_PAYLOAD"u8.ToArray();

        // Act
        bool ok = WebPDecoder.TryDecode(invalidData, out RgbaImage? decoded);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
    }
}
