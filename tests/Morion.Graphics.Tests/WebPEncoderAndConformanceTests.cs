using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// WebP VP8L <c>cwebp</c> 一致性驗證、無損壓縮編碼器、有損 <c>VP8X</c>+<c>ALPH</c> 多模式編碼器與動畫 WebP 編碼器單元測試。
/// </summary>
[TestClass]
public sealed class WebPEncoderAndConformanceTests
{
    private static string FixtureDir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Conformance", "WebP");

    private static double ComputePsnr(byte[] a, byte[] b)
    {
        double mse = 0;
        int n = a.Length / 4;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = a[(i * 4) + c] - b[(i * 4) + c];
                mse += d * d;
            }
        }
        mse /= n * 3.0;
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    /// <summary>驗證純託管 <see cref="WebPDecoder.TryDecode"/> 對所有 <c>cwebp -lossless</c> 語料與 <c>dwebp</c> 參考輸出 0 位元組差異。</summary>
    [TestMethod]
    [DataRow("grad_20x20_q100")]
    [DataRow("grad_20x20_m6")]
    [DataRow("grad_20x20_z9")]
    [DataRow("grad_20x20_z0")]
    [DataRow("size_1x1")]
    [DataRow("size_13x1")]
    [DataRow("size_1x13")]
    [DataRow("grad_33x17")]
    [DataRow("grad_257x193")]
    [DataRow("pal_1")]
    [DataRow("pal_2")]
    [DataRow("pal_4")]
    [DataRow("pal_16")]
    [DataRow("pal_17")]
    [DataRow("pal_256")]
    [DataRow("alpha_40x40_exact")]
    [DataRow("alpha_40x40_def")]
    [DataRow("multi_512x512_m6")]
    [DataRow("multi_512x512_m0")]
    public void Given_CwebpLosslessFixture_When_DecodingWithManagedWebPDecoder_Then_MatchesDwebpBitExact(string name)
    {
        // Arrange
        byte[] webp = File.ReadAllBytes(Path.Combine(FixtureDir, name + ".webp"));
        byte[] refPng = File.ReadAllBytes(Path.Combine(FixtureDir, name + ".ref.png"));
        bool refOk = PngCodec.TryDecode(refPng, out RgbaImage? refImg, out string? refErr);

        // Act
        bool ok = WebPDecoder.TryDecode(webp, out RgbaImage? img);

        // Assert
        Assert.IsTrue(refOk, $"{name}.ref.png 解碼失敗: {refErr}");
        Assert.IsTrue(ok, $"{name}.webp 解碼失敗");
        Assert.IsNotNull(img);
        byte[] refRgba = refImg!.RgbaPixels;
        Assert.AreEqual(refRgba.Length, img.RgbaPixels.Length, $"{name} 尺寸不符");
        int firstDiff = -1;
        for (int i = 0; i < refRgba.Length; i++)
        {
            if (refRgba[i] != img.RgbaPixels[i]) { firstDiff = i; break; }
        }
        Assert.AreEqual(-1, firstDiff, firstDiff >= 0
            ? $"{name} 第 {firstDiff} 位元組不符 (px {firstDiff / 4} ch {firstDiff % 4}): 預期 {refRgba[firstDiff]} 實際 {img.RgbaPixels[firstDiff]}"
            : string.Empty);
    }

    /// <summary>驗證新版 VP8L 無損編碼器對漸層影像可實際壓縮（遠小於原始 RGBA）並無損往返。</summary>
    [TestMethod]
    public void Given_GradientImage_When_EncodeLosslessWebP_Then_CompressesAndRoundTripsBitExact()
    {
        // Arrange
        int w = 64, h = 64;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 4);
                rgba[o + 1] = (byte)(y * 4);
                rgba[o + 2] = (byte)((x + y) * 2);
                rgba[o + 3] = 255;
            }
        }

        // Act
        byte[] webp = WebPEncoder.EncodeLossless(rgba, w, h);
        bool ok = WebPDecoder.TryDecode(webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(webp.Length < rgba.Length / 2, $"壓縮比不足: {webp.Length} vs raw {rgba.Length}");
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>驗證 VP8L 無損編碼器對調色盤影像（&lt;=16 色）啟用壓縮並無損往返。</summary>
    [TestMethod]
    public void Given_PaletteImage_When_EncodeLosslessWebP_Then_CompressesStronglyAndRoundTrips()
    {
        // Arrange
        int w = 64, h = 48;
        byte[] rgba = new byte[w * h * 4];
        byte[][] pal = [[255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255], [255, 255, 0, 128]];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Array.Copy(pal[((x / 4) + (y / 4)) % 4], 0, rgba, ((y * w) + x) * 4, 4);
            }
        }

        // Act
        byte[] webp = WebPEncoder.EncodeLossless(rgba, w, h);
        bool ok = WebPDecoder.TryDecode(webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(webp.Length < 1024, $"調色盤影像壓縮後過大: {webp.Length} bytes");
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(rgba, decoded!.RgbaPixels);
    }

    /// <summary>驗證有損 WebP 編碼含透明通道影像時自動封裝 <c>VP8X</c>+<c>ALPH</c>+<c>VP8 </c> 並保留 Alpha 資訊。</summary>
    [TestMethod]
    public void Given_TranslucentImage_When_EncodeLossyWebP_Then_EmitsVp8XAndAlphAndPreservesAlpha()
    {
        // Arrange
        int w = 32, h = 32;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 8);
                rgba[o + 1] = (byte)(y * 8);
                rgba[o + 2] = 180;
                rgba[o + 3] = (byte)((x * 8) & 0xFF);
            }
        }

        // Act
        byte[] webp = WebPEncoder.EncodeLossy(rgba, w, h, quality: 85);
        bool headerOk = ImageCodec.TryReadHeader(webp, out ImageHeaderInfo hdr);
        bool decOk = WebPDecoder.TryDecode(webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(headerOk);
        Assert.AreNotEqual(AlphaType.Opaque, hdr.AlphaType);
        Assert.IsTrue(decOk);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(decoded.HasNonOpaqueAlpha);
        Assert.AreEqual(rgba[3], decoded.RgbaPixels[3]);
        Assert.AreEqual(rgba[(31 * 4) + 3], decoded.RgbaPixels[(31 * 4) + 3]);
    }

    /// <summary>驗證多模式有損 WebP 編碼不透明影像具備良好 PSNR 且可被解碼。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_EncodeLossyWebP_Then_DecodesWithHighPsnr()
    {
        // Arrange
        int w = 64, h = 64;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 4) % 256);
                rgba[o + 1] = (byte)((y * 4) % 256);
                rgba[o + 2] = (byte)(((x + y) * 2) % 256);
                rgba[o + 3] = 255;
            }
        }

        // Act
        byte[] webp = WebPEncoder.EncodeLossy(rgba, w, h, quality: 85);
        bool ok = WebPDecoder.TryDecode(webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        double psnr = ComputePsnr(rgba, decoded.RgbaPixels);
        Assert.IsTrue(psnr >= 30.0, $"Lossy WebP PSNR={psnr:F2} dB");
    }

    /// <summary>驗證無損動畫 WebP 編碼（含局部 dirty sub-rect）可完整解碼還原所有影格與循環次數。</summary>
    [TestMethod]
    public void Given_MultipleFrames_When_EncodeAnimatedWebPLossless_Then_DecodesAllFramesBitExact()
    {
        // Arrange
        int w = 32, h = 24;
        byte[] f0 = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { f0[i * 4] = 40; f0[i * 4 + 1] = 80; f0[i * 4 + 2] = 160; f0[i * 4 + 3] = 255; }
        byte[] f1 = (byte[])f0.Clone();
        for (int y = 6; y < 16; y++)
        {
            for (int x = 8; x < 22; x++)
            {
                int o = ((y * w) + x) * 4;
                f1[o] = 240; f1[o + 1] = 50; f1[o + 2] = 30; f1[o + 3] = 255;
            }
        }
        ImageFrame[] frames = [new(new RgbaImage(w, h, f0, false), 80), new(new RgbaImage(w, h, f1, false), 120)];

        // Act
        byte[] webp = WebPEncoder.EncodeAnimated(frames, loopCount: 3, quality: 100);
        bool ok = ImageCodec.TryDecodeAnimated(webp, out AnimatedImage? anim, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(anim);
        Assert.AreEqual(2, anim.Frames.Count);
        Assert.AreEqual(3, anim.LoopCount);
        Assert.AreEqual(80, anim.Frames[0].DelayMs);
        Assert.AreEqual(120, anim.Frames[1].DelayMs);
        CollectionAssert.AreEqual(f0, anim.Frames[0].Image.RgbaPixels);
        CollectionAssert.AreEqual(f1, anim.Frames[1].Image.RgbaPixels);
    }

    /// <summary>驗證傳入空幀集合給 <c>WebPEncoder.EncodeAnimated</c> 時拋出 <see cref="ArgumentException"/>。</summary>
    [TestMethod]
    public void Given_EmptyFrames_When_EncodeAnimatedWebP_Then_ThrowsArgumentException()
    {
        // Arrange
        ImageFrame[] frames = [];

        // Act
        Action act = () => WebPEncoder.EncodeAnimated(frames);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }
}
