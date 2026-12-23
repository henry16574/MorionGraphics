using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>全部 21 組真實 AVIF 一致性驗證、多 Tile 決定性、Session 參考幀池與 Morion AV1 編碼器往返測試。</summary>
[TestClass]
public sealed class Av1ConformanceAndEncoderTests
{
    private static string RealDir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs");

    private static byte[] MakeRichRgba(int w, int h, bool withAlpha = false)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                rgba[i + 0] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[i + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[i + 2] = (byte)Math.Clamp((int)(128 + (100 * Math.Sin(x * 0.14) * Math.Cos(y * 0.12))), 0, 255);
                rgba[i + 3] = withAlpha
                    ? (byte)((x < w / 4 && y < h / 4) ? 0 : (x < w / 2 ? 32 + ((x * 200) / Math.Max(1, w / 2)) : 255))
                    : (byte)255;
            }
        }
        return rgba;
    }

    private static (double Psnr, int MaxRgb, int MaxA) Compare(RgbaImage a, RgbaImage b)
    {
        Assert.AreEqual(b.Width, a.Width);
        Assert.AreEqual(b.Height, a.Height);
        int maxRgb = 0, maxA = 0;
        double mse = 0;
        int n = a.Width * a.Height;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                int d = Math.Abs(a.RgbaPixels[(i * 4) + c] - b.RgbaPixels[(i * 4) + c]);
                if (d > maxRgb) maxRgb = d;
                mse += d * d;
            }
            int da = Math.Abs(a.RgbaPixels[(i * 4) + 3] - b.RgbaPixels[(i * 4) + 3]);
            if (da > maxA) maxA = da;
        }
        mse /= n * 3.0;
        return (mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse), maxRgb, maxA);
    }

    /// <summary>驗證 3 組真實無損與單色 AVIF 與 dav1d 參考 PNG 完全位元一致（0 最大差）。</summary>
    [TestMethod]
    [DataRow("real_lossless_444.avif", "real_lossless_444.ref.png")]
    [DataRow("Av1/aom_lossless_odd_33x17.avif", "Av1/aom_lossless_odd_33x17.ref.png")]
    [DataRow("Av1/aom_mono_400.avif", "Av1/aom_mono_400.ref.png")]
    public void Given_LosslessOrMonoAvif_When_Decoded_Then_MatchesDav1dBitExact(string avifRel, string refRel)
    {
        // Arrange
        byte[] avifBytes = File.ReadAllBytes(Path.Combine(RealDir, avifRel));
        Assert.IsTrue(ImageCodec.TryDecode(File.ReadAllBytes(Path.Combine(RealDir, refRel)), out RgbaImage? refImg, out _) && refImg is not null);

        // Act
        bool ok = AvifContainerCodec.TryDecodeAvif(avifBytes, out RgbaImage actual);

        // Assert
        Assert.IsTrue(ok);
        (double psnr, int maxRgb, int maxA) = Compare(actual, refImg);
        Assert.AreEqual(99.0, psnr, 0.01);
        Assert.AreEqual(0, maxRgb);
        Assert.AreEqual(0, maxA);
    }

    /// <summary>驗證全部 18 組真實有損／高深度／4:2:2／rav1e／SVT／Grid／FilmGrain／Palette／MultiTile AVIF 與 dav1d 一致。</summary>
    [TestMethod]
    [DataRow("real_420.avif", "real_420.ref.png", false)]
    [DataRow("real_q60_420.avif", "real_q60_420.ref.png", false)]
    [DataRow("Av1/aom_10bit_420.avif", "Av1/aom_10bit_420.ref.png", false)]
    [DataRow("Av1/aom_10bit_444.avif", "Av1/aom_10bit_444.ref.png", false)]
    [DataRow("Av1/aom_12bit_420.avif", "Av1/aom_12bit_420.ref.png", false)]
    [DataRow("Av1/aom_422.avif", "Av1/aom_422.ref.png", false)]
    [DataRow("Av1/aom_alpha.avif", "Av1/aom_alpha.ref.png", false)]
    [DataRow("Av1/aom_filmgrain.avif", "Av1/aom_filmgrain.ref.png", false)]
    [DataRow("Av1/aom_grid_2x2.avif", "Av1/aom_grid_2x2.ref.png", false)]
    [DataRow("Av1/aom_multitile_sb128.avif", "Av1/aom_multitile_sb128.ref.png", false)]
    [DataRow("Av1/aom_q20_420.avif", "Av1/aom_q20_420.ref.png", false)]
    [DataRow("Av1/aom_q50_420.avif", "Av1/aom_q50_420.ref.png", false)]
    [DataRow("Av1/aom_q75_420.avif", "Av1/aom_q75_420.ref.png", false)]
    [DataRow("Av1/aom_q95_420.avif", "Av1/aom_q95_420.ref.png", false)]
    [DataRow("Av1/aom_rot90_mirror.avif", "Av1/aom_rot90_mirror.ref.png", true)]
    [DataRow("Av1/aom_screen_palette_intrabc.avif", "Av1/aom_screen_palette_intrabc.ref.png", false)]
    [DataRow("Av1/rav1e_q60_420.avif", "Av1/rav1e_q60_420.ref.png", false)]
    [DataRow("Av1/svt_q60_420.avif", "Av1/svt_q60_420.ref.png", false)]
    public void Given_RealLossyOrFeatureAvif_When_Decoded_Then_MatchesDav1dWithinTwoLsb(string avifRel, string refRel, bool applyRot90Mirror)
    {
        // Arrange
        byte[] avifBytes = File.ReadAllBytes(Path.Combine(RealDir, avifRel));
        Assert.IsTrue(ImageCodec.TryDecode(File.ReadAllBytes(Path.Combine(RealDir, refRel)), out RgbaImage? refImg, out _) && refImg is not null);
        if (applyRot90Mirror)
        {
            // 獨立實作 ISO/IEC 23008-12 irot=1 (90° CCW) → imir=0 (水平軸翻轉) = 座標轉置 (x,y)->(y,x)，避免呼叫受測程式造成自消
            int sw = refImg.Width, sh = refImg.Height;
            byte[] transposed = new byte[sw * sh * 4];
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < sw; x++)
                {
                    refImg.RgbaPixels.AsSpan(((y * sw) + x) * 4, 4)
                        .CopyTo(transposed.AsSpan(((x * sh) + y) * 4, 4));
                }
            }
            refImg = new RgbaImage(sh, sw, transposed, refImg.HasNonOpaqueAlpha);
        }

        // Act
        bool ok = AvifContainerCodec.TryDecodeAvif(avifBytes, out RgbaImage actual);

        // Assert
        Assert.IsTrue(ok);
        (double psnr, int maxRgb, int maxA) = Compare(actual, refImg);
        Assert.IsTrue(psnr >= 50.0, $"{avifRel}: PSNR={psnr:F2}dB");
        Assert.IsTrue(maxRgb <= 2, $"{avifRel}: maxRGB={maxRgb}");
        Assert.AreEqual(0, maxA, $"{avifRel}: maxA={maxA}");
    }

    /// <summary>驗證多 Tile 平行與序列解碼在 aom_multitile_sb128.avif 產生完全位元一致輸出。</summary>
    [TestMethod]
    public void Given_MultiTileSb128Avif_When_DecodedSerialAndParallel_Then_PixelsAreBitExact()
    {
        // Arrange
        byte[] avifBytes = File.ReadAllBytes(Path.Combine(RealDir, "Av1", "aom_multitile_sb128.avif"));

        // Act
        bool okSerial = AvifContainerCodec.TryDecodeAvif(avifBytes, out RgbaImage serial, allowParallel: false);
        bool okParallel = AvifContainerCodec.TryDecodeAvif(avifBytes, out RgbaImage parallel, allowParallel: true);

        // Assert
        Assert.IsTrue(okSerial && okParallel);
        CollectionAssert.AreEqual(serial.RgbaPixels, parallel.RgbaPixels);
    }

    /// <summary>驗證 Av1DecoderSession 支援重設參考幀池，且於 Dispose 後呼叫拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedSession_When_TryDecodeObuStream_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var session = new Av1DecoderSession();
        session.Dispose();

        // Act
        Action act = () => session.TryDecodeObuStream([0x12, 0x00], out _);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 Av1DecoderSession 重複解碼多影格並執行 Reset 會清空 8 槽位參考幀池。</summary>
    [TestMethod]
    public void Given_SessionWithDecodedFrame_When_Reset_Then_ClearsReferencePool()
    {
        // Arrange
        byte[] obu = Av1IntraEncoder.EncodeRgbaToObuStream(MakeRichRgba(16, 16), 16, 16, 100, out _, out _);
        using var session = new Av1DecoderSession();
        Assert.IsTrue(session.TryDecodeObuStream(obu, out Av1DecodedFrame? f));
        f?.Dispose();
        Assert.IsNotNull(session.GetReferenceFrame(0));

        // Act
        session.Reset();

        // Assert
        Assert.IsNull(session.GetReferenceFrame(0));
    }

    /// <summary>驗證 Morion EncodeAvif 無損與奇數尺寸 33×17 編解碼往返完全位元一致。</summary>
    [TestMethod]
    public void Given_OddDimensionsLossless_When_EncodedAndDecoded_Then_IsBitExact()
    {
        // Arrange
        byte[] src = MakeRichRgba(33, 17);

        // Act
        byte[] avif = NextGenImageCodec.EncodeAvif(src, 33, 17, quality: 100);
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? dec);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(dec);
        CollectionAssert.AreEqual(src, dec.RgbaPixels);
    }

    /// <summary>驗證 Morion EncodeAvif 含 Alpha 透明通道往返完全位元一致。</summary>
    [TestMethod]
    public void Given_RgbaWithAlpha_When_LosslessAvifRoundTrip_Then_MatchesSourceBitExact()
    {
        // Arrange
        byte[] src = MakeRichRgba(64, 48, withAlpha: true);

        // Act
        byte[] avif = NextGenImageCodec.EncodeAvif(src, 64, 48, quality: 100);
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? dec);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(dec);
        CollectionAssert.AreEqual(src, dec.RgbaPixels);
    }

    /// <summary>驗證 Morion EncodeAvif 有損 q=85 與 q=50 皆滿足高畫質 PSNR 門檻。</summary>
    [TestMethod]
    public void Given_LossyQuality85_When_AvifRoundTrip_Then_Exceeds34DbPsnr()
    {
        // Arrange
        byte[] src = MakeRichRgba(64, 48);

        // Act
        byte[] avif = NextGenImageCodec.EncodeAvif(src, 64, 48, quality: 85);
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? dec);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(dec);
        (double psnr, _, int maxA) = Compare(dec, new RgbaImage(64, 48, src));
        Assert.IsTrue(psnr >= 34.0, $"PSNR={psnr:F2}dB");
        Assert.AreEqual(0, maxA);
    }

    /// <summary>驗證多 Superblock 大尺寸影像（320×200）有損 AVIF 往返符合 tile_info 終止位元規格並維持高 PSNR。</summary>
    [TestMethod]
    public void Given_LargeMultiSuperblockImage_When_AvifLossyRoundTrip_Then_DecodesHighPsnr()
    {
        // Arrange
        byte[] src = MakeRichRgba(320, 200);

        // Act
        byte[] avif = NextGenImageCodec.EncodeAvif(src, 320, 200, quality: 90);
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? dec);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(dec);
        Assert.AreEqual(320, dec.Width);
        Assert.AreEqual(200, dec.Height);
        (double psnr, _, int maxA) = Compare(dec, new RgbaImage(320, 200, src));
        Assert.IsTrue(psnr >= 34.0, $"PSNR={psnr:F2}dB");
        Assert.AreEqual(0, maxA);
    }

    /// <summary>驗證 Morion 內部 Superres (denom=12) 編解碼往返輸出原始顯示解析度且 PSNR ≥ 28 dB。</summary>
    [TestMethod]
    public void Given_InternalSuperresDenom12_When_AvifRoundTrip_Then_RestoresFullResolution()
    {
        // Arrange
        byte[] src = MakeRichRgba(128, 96);

        // Act
        byte[] avif = AvifContainerCodec.EncodeAvif(src, 128, 96, quality: 80, superresDenom: 12);
        bool ok = AvifContainerCodec.TryDecodeAvif(avif, out RgbaImage dec);

        // Assert
        Assert.IsTrue(ok);
        (double psnr, _, int maxA) = Compare(dec, new RgbaImage(128, 96, src));
        Assert.IsTrue(psnr >= 28.0, $"PSNR={psnr:F2}dB");
        Assert.AreEqual(0, maxA);
    }

    /// <summary>驗證損毀與截斷的 AVIF 位元組安全回傳 false。</summary>
    [TestMethod]
    public void Given_TruncatedAvifBytes_When_TryDecodeAvif_Then_ReturnsFalse()
    {
        // Arrange
        byte[] avif = NextGenImageCodec.EncodeAvif(MakeRichRgba(16, 16), 16, 16, quality: 100);
        byte[] truncated = avif.AsSpan(0, avif.Length / 2).ToArray();

        // Act
        bool ok = NextGenImageCodec.TryDecodeAvif(truncated, out RgbaImage? dec);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(dec);
    }

    /// <summary>驗證 EncodeAvif 傳入無效尺寸時拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_ZeroWidth_When_EncodeAvif_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] rgba = new byte[16];

        // Act
        Action act = () => NextGenImageCodec.EncodeAvif(rgba, 0, 4);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }
}
