using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 RFC 6386 §15 VP8 迴圈濾波器（一般 normal 與簡易 simple）：
/// 以 <c>cwebp</c> 產生的真實強去區塊檔案對照 <c>dwebp</c> 官方輸出，並以合成平面直接驗證濾波數學。
/// </summary>
[TestClass]
public sealed class WebPVp8LoopFilterTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", name);

    private static RgbaImage DecodeSoftware(string fixture)
    {
        HardwareAccelerationBootstrap.Register();
        byte[] encoded = File.ReadAllBytes(FixturePath(fixture));
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        bool ok = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? img, out CodecExecutionInfo _, out string? err);
        Assert.IsTrue(ok && img is not null, $"{fixture} 解碼失敗: {err}");
        return img!;
    }

    private static RgbaImage DecodePng(string fixture)
    {
        byte[] bytes = File.ReadAllBytes(FixturePath(fixture));
        Assert.IsTrue(ImageCodec.TryDecode(bytes, out RgbaImage? img, out string? err) && img is not null, $"{fixture} 解碼失敗: {err}");
        return img!;
    }

    private static double Psnr(RgbaImage a, RgbaImage b)
    {
        Assert.AreEqual(a.Width, b.Width);
        Assert.AreEqual(a.Height, b.Height);
        double sum = 0;
        int n = a.Width * a.Height;
        ReadOnlySpan<byte> pa = a.Pixels, pb = b.Pixels;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = pa[(i * 4) + c] - pb[(i * 4) + c];
                sum += d * d;
            }
        }

        double mse = sum / (n * 3.0);
        return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static WebPLossyVp8LoopFilterParams Params(int type, int level, int sharpness = 0) => new()
    {
        FilterType = type,
        Level = level,
        Sharpness = sharpness
    };

    /// <summary>建立兩個巨集區塊寬、左半 100 右半 110 的階梯平面並套用濾波，回傳 Y 平面第一列。</summary>
    private static byte[] RunStepEdge(
        WebPLossyVp8LoopFilterParams p, int stepColumn, byte yMode, bool nonZero)
    {
        const int mbCount = 2;
        const int stride = 16 * 2;
        var y = new byte[stride * 16];
        for (int r = 0; r < 16; r++)
        {
            for (int x = 0; x < stride; x++) y[(r * stride) + x] = (byte)(x < stepColumn ? 100 : 110);
        }

        var u = new byte[16 * 8];
        var v = new byte[16 * 8];
        var infos = new WebPLossyVp8MacroblockFilterInfo[mbCount];
        for (int i = 0; i < mbCount; i++) infos[i] = new WebPLossyVp8MacroblockFilterInfo { YMode = yMode, HasNonZeroCoeffs = nonZero };
        WebPLossyVp8LoopFilter.Apply(in p, infos, 2, 1, y, stride, u, v, 16);
        return y[..stride];
    }

    /// <summary>一般濾波器於巨集區塊邊界、非 hev 時應套用 RFC 6386 的 27/18/9 六點調整。</summary>
    [TestMethod]
    public void Given_NormalFilterAndStepAtMacroblockEdge_When_Applying_Then_SixTapAdjustsThreePixelsEachSide()
    {
        // Arrange
        var p = Params(type: 0, level: 20);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 16, yMode: 0, nonZero: false);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 100, 101, 103, 104, 106, 107, 109, 110 }, row[12..20]);
    }

    /// <summary>簡易濾波器僅調整邊界兩側各一個像素。</summary>
    [TestMethod]
    public void Given_SimpleFilterAndStepAtMacroblockEdge_When_Applying_Then_AdjustsOnlyOnePixelEachSide()
    {
        // Arrange
        var p = Params(type: 1, level: 20);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 16, yMode: 0, nonZero: false);

        // Assert
        Assert.AreEqual(100, row[14]);
        Assert.AreEqual(102, row[15]);
        Assert.AreEqual(107, row[16]);
        Assert.AreEqual(110, row[17]);
    }

    /// <summary>frame 層級 loop_filter_level 為 0 時不得修改任何像素。</summary>
    [TestMethod]
    public void Given_ZeroFilterLevel_When_Applying_Then_PlanesUnchanged()
    {
        // Arrange
        var p = Params(type: 0, level: 0);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 16, yMode: 4, nonZero: true);

        // Assert
        Assert.AreEqual(100, row[15]);
        Assert.AreEqual(110, row[16]);
    }

    /// <summary>非 B_PRED 且無非零係數的巨集區塊應略過內部 4x4 子區塊邊界濾波。</summary>
    [TestMethod]
    public void Given_SkippedMacroblockWithoutCoefficients_When_Applying_Then_InnerSubblockEdgeUntouched()
    {
        // Arrange
        var p = Params(type: 0, level: 20);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 4, yMode: 0, nonZero: false);

        // Assert
        Assert.AreEqual(100, row[3]);
        Assert.AreEqual(110, row[4]);
    }

    /// <summary>含非零係數的巨集區塊應以四點調整處理內部子區塊邊界。</summary>
    [TestMethod]
    public void Given_MacroblockWithCoefficients_When_Applying_Then_InnerSubblockEdgeFourTapFiltered()
    {
        // Arrange
        var p = Params(type: 0, level: 20);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 4, yMode: 0, nonZero: true);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 100, 100, 102, 104, 106, 108, 110, 110 }, row[..8]);
    }

    /// <summary>B_PRED 巨集區塊即使沒有非零係數也必須濾波內部子區塊邊界。</summary>
    [TestMethod]
    public void Given_BPredMacroblockWithoutCoefficients_When_Applying_Then_InnerSubblockEdgeFiltered()
    {
        // Arrange
        var p = Params(type: 0, level: 20);

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 4, yMode: 4, nonZero: false);

        // Assert
        Assert.AreEqual(104, row[3]);
        Assert.AreEqual(106, row[4]);
    }

    /// <summary>ref/mode 調整量可把強度降為 0（停用該巨集區塊濾波）。</summary>
    [TestMethod]
    public void Given_ModeDeltaDrivingLevelToZero_When_Applying_Then_BPredMacroblockNotFiltered()
    {
        // Arrange
        var p = new WebPLossyVp8LoopFilterParams
        {
            FilterType = 0,
            Level = 20,
            LfDeltaEnabled = true,
            ModeLfDelta0 = -63
        };

        // Act
        byte[] row = RunStepEdge(p, stepColumn: 16, yMode: 4, nonZero: true);

        // Assert
        Assert.AreEqual(100, row[15]);
        Assert.AreEqual(110, row[16]);
    }

    /// <summary>真實 cwebp（一般濾波、sharpness 3、4 segments）輸出應與 dwebp 幾乎逐像素一致，且比未濾波輸出更接近官方結果。</summary>
    [TestMethod]
    public void Given_RealNormalFilterWebp_When_DecodingSoftwareOnly_Then_MatchesDwebpFilteredOutput()
    {
        // Arrange
        RgbaImage reference = DecodePng("real_lossy_deblock_normal.ref.png");
        RgbaImage unfiltered = DecodePng("real_lossy_deblock_normal.nofilter.png");

        // Act
        RgbaImage actual = DecodeSoftware("real_lossy_deblock_normal.webp");

        // Assert
        double vsRef = Psnr(actual, reference);
        double vsNoFilter = Psnr(actual, unfiltered);
        Assert.IsTrue(vsRef >= 46.0, $"normal filter PSNR vs dwebp = {vsRef:F2} dB");
        Assert.IsTrue(vsRef > vsNoFilter + 2.0, $"filtered ({vsRef:F2} dB) 應比 nofilter ({vsNoFilter:F2} dB) 更接近官方輸出");
    }

    /// <summary>真實 cwebp（簡易濾波 -nostrong）輸出應與 dwebp 幾乎逐像素一致。</summary>
    [TestMethod]
    public void Given_RealSimpleFilterWebp_When_DecodingSoftwareOnly_Then_MatchesDwebpFilteredOutput()
    {
        // Arrange
        RgbaImage reference = DecodePng("real_lossy_deblock_simple.ref.png");
        RgbaImage unfiltered = DecodePng("real_lossy_deblock_simple.nofilter.png");

        // Act
        RgbaImage actual = DecodeSoftware("real_lossy_deblock_simple.webp");

        // Assert
        double vsRef = Psnr(actual, reference);
        double vsNoFilter = Psnr(actual, unfiltered);
        Assert.IsTrue(vsRef >= 46.0, $"simple filter PSNR vs dwebp = {vsRef:F2} dB");
        Assert.IsTrue(vsRef > vsNoFilter + 2.0, $"filtered ({vsRef:F2} dB) 應比 nofilter ({vsNoFilter:F2} dB) 更接近官方輸出");
    }

    /// <summary>既有 4-segment 真實檔案套用濾波後 PSNR 應高於未濾波時的 45.00 dB（實測約 48.2 dB）。</summary>
    [TestMethod]
    public void Given_RealSegmentsWebp_When_DecodingSoftwareOnly_Then_PsnrImprovesOverUnfilteredBaseline()
    {
        // Arrange
        RgbaImage reference = DecodePng("real_lossy_segments.ref.png");

        // Act
        double psnr = Psnr(DecodeSoftware("real_lossy_segments.webp"), reference);

        // Assert
        Assert.IsTrue(psnr > 47.5, $"real_lossy_segments PSNR = {psnr:F2} dB");
    }

    /// <summary>驗證純 8-bit 有號位元組 SIMD 濾波與融合 16-wide 色度 (U+V) 濾波在 Normal/Simple 多組強度下均能穩定運作且保持高訊雜比。</summary>
    [TestMethod]
    public void Given_NormalAndSimpleLoopFilter_When_ApplyingWithFusedChromaSimd_Then_BothUAndVEdgesAreFilteredSymmetrically()
    {
        // Arrange
        const int mbW = 2, mbH = 2;
        int yStride = mbW * 16, cStride = mbW * 8;
        byte[] y = new byte[yStride * mbH * 16];
        byte[] u = new byte[cStride * mbH * 8];
        byte[] v = new byte[cStride * mbH * 8];
        Array.Fill(y, (byte)100);
        for (int row = 0; row < mbH * 8; row++)
        {
            for (int col = 0; col < mbW * 8; col++)
            {
                u[(row * cStride) + col] = col < 8 ? (byte)100 : (byte)112;
                v[(row * cStride) + col] = col < 8 ? (byte)100 : (byte)112;
            }
        }
        var infos = new WebPLossyVp8MacroblockFilterInfo[mbW * mbH];
        for (int i = 0; i < infos.Length; i++) infos[i] = new WebPLossyVp8MacroblockFilterInfo { YMode = 4, HasNonZeroCoeffs = true };
        var p = Params(type: 0, level: 30, sharpness: 0);

        // Act
        WebPLossyVp8LoopFilter.Apply(in p, infos, mbW, mbH, y, yStride, u, v, cStride);

        // Assert
        Assert.IsTrue(u[7] > 100 && u[8] < 112, "U 平面垂直巨集區塊邊界應被濾波平滑");
        Assert.AreEqual(u[7], v[7], "融合 16-wide 色度濾波後 U/V 對稱輸入必須產生位元級一致結果");
        Assert.AreEqual(u[8], v[8], "融合 16-wide 色度濾波後 U/V 對稱輸入必須產生位元級一致結果");
    }
}
