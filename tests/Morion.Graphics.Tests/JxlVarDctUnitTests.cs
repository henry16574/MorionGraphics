using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// JPEG XL VarDCT 核心轉換（含各 AC 策略分支）、17 組反量化矩陣、CfL 關聯係數、前綴編碼器與影像品質指標單元測試。
/// </summary>
[TestClass]
public sealed class JxlVarDctUnitTests
{
    private static RgbaImage CreateGradientImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                pixels[o] = (byte)((x * 255) / Math.Max(1, width - 1));
                pixels[o + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                pixels[o + 2] = (byte)(((x + y) * 255) / Math.Max(1, width + height - 2));
                pixels[o + 3] = 255;
            }
        }
        return new RgbaImage(width, height, pixels, hasNonOpaqueAlpha: false);
    }

    private static float[] ConstantDcCoeffs(int size, float dc)
    {
        float[] coeffs = new float[size];
        coeffs[0] = dc;
        return coeffs;
    }

    private static float MaxAbsErrorFrom(float[] actual, float expected)
    {
        float maxErr = 0f;
        for (int i = 0; i < actual.Length; i++)
        {
            float err = MathF.Abs(actual[i] - expected);
            if (err > maxErr) maxErr = err;
        }
        return maxErr;
    }

    #region InverseTransform 全策略分支驗證

    /// <summary>驗證 Hornuss (IDENTITY) 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformHornuss_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.25f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Hornuss, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.25f) < 1e-5f);
    }

    /// <summary>驗證 Dct2x2 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformDct2x2_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.125f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct2x2, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.125f) < 1e-5f);
    }

    /// <summary>驗證 Dct4x4 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformDct4x4_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.25f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct4x4, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.25f) < 1e-5f);
    }

    /// <summary>驗證 Dct4x8 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformDct4x8_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct4x8, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Dct8x4 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformDct8x4_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct8x4, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Afv0 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformAfv0_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Afv0, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Afv1 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformAfv1_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Afv1, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Afv2 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformAfv2_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Afv2, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Afv3 反轉換對純常數 DC 係數應精確還原全區塊常數像素。</summary>
    [TestMethod]
    public void Given_ConstantDcCoeff_When_InverseTransformAfv3_Then_ReconstructsConstantBlock()
    {
        // Arrange
        float[] coeffs = ConstantDcCoeffs(64, 0.5f);
        float[] pixels = new float[64];

        // Act
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Afv3, coeffs, pixels, pixelStride: 8);

        // Assert
        Assert.IsTrue(MaxAbsErrorFrom(pixels, 0.5f) < 1e-5f);
    }

    /// <summary>驗證 Dct8x8 正反轉換對任意信號往返誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_SignalBlock_When_ForwardAndInverseDct8x8_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] src = new float[64];
        for (int i = 0; i < 64; i++) src[i] = MathF.Sin(i * 0.37f);
        float[] coeffs = new float[64];
        float[] dst = new float[64];

        // Act
        JxlVarDctDct.ForwardTransform(JxlAcStrategyType.Dct8x8, src, 8, coeffs);
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct8x8, coeffs, dst, 8);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 64; i++) maxErr = MathF.Max(maxErr, MathF.Abs(src[i] - dst[i]));
        Assert.IsTrue(maxErr < 1e-4f, $"Expected max error < 1e-4, got {maxErr}.");
    }

    /// <summary>驗證 Dct16x16 正反轉換對任意信號往返誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_SignalBlock_When_ForwardAndInverseDct16x16_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] src = new float[256];
        for (int i = 0; i < 256; i++) src[i] = MathF.Cos(i * 0.19f);
        float[] coeffs = new float[256];
        float[] dst = new float[256];

        // Act
        JxlVarDctDct.ForwardTransform(JxlAcStrategyType.Dct16x16, src, 16, coeffs);
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct16x16, coeffs, dst, 16);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 256; i++) maxErr = MathF.Max(maxErr, MathF.Abs(src[i] - dst[i]));
        Assert.IsTrue(maxErr < 1e-4f, $"Expected max error < 1e-4, got {maxErr}.");
    }

    /// <summary>驗證矩形轉換 Dct16x8 正反轉換往返誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_SignalBlock_When_ForwardAndInverseDct16x8_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] src = new float[128];
        for (int i = 0; i < 128; i++) src[i] = MathF.Sin(i * 0.23f);
        float[] coeffs = new float[128];
        float[] dst = new float[128];

        // Act
        JxlVarDctDct.ForwardTransform(JxlAcStrategyType.Dct16x8, src, 8, coeffs);
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct16x8, coeffs, dst, 8);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 128; i++) maxErr = MathF.Max(maxErr, MathF.Abs(src[i] - dst[i]));
        Assert.IsTrue(maxErr < 1e-4f, $"Expected max error < 1e-4, got {maxErr}.");
    }

    /// <summary>驗證矩形轉換 Dct8x16 正反轉換往返誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_SignalBlock_When_ForwardAndInverseDct8x16_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] src = new float[128];
        for (int i = 0; i < 128; i++) src[i] = MathF.Cos(i * 0.29f);
        float[] coeffs = new float[128];
        float[] dst = new float[128];

        // Act
        JxlVarDctDct.ForwardTransform(JxlAcStrategyType.Dct8x16, src, 16, coeffs);
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct8x16, coeffs, dst, 16);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 128; i++) maxErr = MathF.Max(maxErr, MathF.Abs(src[i] - dst[i]));
        Assert.IsTrue(maxErr < 1e-4f, $"Expected max error < 1e-4, got {maxErr}.");
    }

    /// <summary>驗證 Dct32x32 正反轉換往返誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_SignalBlock_When_ForwardAndInverseDct32x32_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] src = new float[1024];
        for (int i = 0; i < 1024; i++) src[i] = MathF.Sin(i * 0.07f);
        float[] coeffs = new float[1024];
        float[] dst = new float[1024];

        // Act
        JxlVarDctDct.ForwardTransform(JxlAcStrategyType.Dct32x32, src, 32, coeffs);
        JxlVarDctDct.InverseTransform(JxlAcStrategyType.Dct32x32, coeffs, dst, 32);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 1024; i++) maxErr = MathF.Max(maxErr, MathF.Abs(src[i] - dst[i]));
        Assert.IsTrue(maxErr < 1e-4f, $"Expected max error < 1e-4, got {maxErr}.");
    }

    /// <summary>驗證 LowestFrequenciesFromDC 與 ReinterpretingIdct 對 Dct32x16 矩形區塊互為逆運算。</summary>
    [TestMethod]
    public void Given_DcGrid_When_LowestFrequenciesFromDcAndReinterpretingIdct_Then_RoundTripsAccurately()
    {
        // Arrange
        float[] dc = [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.25f, 0.15f, 0.35f];
        float[] coeffs = new float[512];
        float[] recovered = new float[8];

        // Act
        JxlVarDctDct.LowestFrequenciesFromDC(JxlAcStrategyType.Dct32x16, dc, dcStride: 2, coeffs);
        JxlVarDctDct.ReinterpretingIdct(JxlAcStrategyType.Dct32x16, coeffs, recovered, dcStride: 2);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 8; i++) maxErr = MathF.Max(maxErr, MathF.Abs(dc[i] - recovered[i]));
        Assert.IsTrue(maxErr < 1e-5f, $"Expected max error < 1e-5, got {maxErr}.");
    }

    #endregion

    #region 反量化矩陣、CfL、前綴編碼器與品質指標

    /// <summary>驗證全部 27 種策略對應之 17 組反量化矩陣：AC 位置 Get * GetInv 約為 1 且 LLF 位置 GetInv 為 0。</summary>
    [TestMethod]
    public void Given_DefaultDequantMatrices_When_EnsuringAllStrategies_Then_InverseIsReciprocalOnAcAndZeroOnLlf()
    {
        // Arrange
        var matrices = new JxlDequantMatrices();
        uint allMask = (1u << JxlAcStrategyInfo.NumStrategies) - 1u;

        // Act
        bool ok = matrices.EnsureComputed(allMask);

        // Assert
        Assert.IsTrue(ok);
        for (int s = 0; s < JxlAcStrategyInfo.NumStrategies; s++)
        {
            var strat = (JxlAcStrategyType)s;
            float[] dq = matrices.Get(strat, channel: 1);
            float[] inv = matrices.GetInv(strat, channel: 1);
            Assert.AreEqual(0f, inv[0], $"LLF[0] must be zero for {strat}.");
            float product = dq[^1] * inv[^1];
            Assert.IsTrue(MathF.Abs(product - 1f) < 1e-4f, $"Expected dq*inv≈1 for {strat}, got {product}.");
        }
    }

    /// <summary>驗證 JxlColorCorrelationMap 之 ColorFactor 可正確承載 256 而不發生 byte 溢位。</summary>
    [TestMethod]
    public void Given_ColorFactor256_When_ComputingYToXAndYToB_Then_DividesBy256WithoutTruncation()
    {
        // Arrange
        var cfl = new JxlColorCorrelationMap { ColorFactor = 256, BaseCorrelationX = 0f, BaseCorrelationB = 1f };

        // Act
        float yToX = cfl.YToX(64);
        float yToB = cfl.YToB(-64);

        // Assert
        Assert.AreEqual(0.25f, yToX, 1e-6f);
        Assert.AreEqual(0.75f, yToB, 1e-6f);
    }

    /// <summary>驗證 JxlPrefixEncoder 與 JxlPrefixTable 針對多符號（>4 符號 complex prefix code）往返一致。</summary>
    [TestMethod]
    public void Given_SixSymbolHistogram_When_EncodingAndDecodingPrefixCode_Then_RoundTripsExactSymbols()
    {
        // Arrange
        int[] freqs = [50, 25, 12, 6, 3, 2];
        int[] samples = [0, 1, 2, 0, 3, 4, 5, 0, 1, 0, 2, 5];
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alpha, out uint[] lsbCodes);
        var bw = new JxlBitWriter();
        JxlPrefixEncoder.WriteAlphabetSize(bw, alpha);
        JxlPrefixEncoder.WritePrefixCode(bw, alpha, lengths);
        foreach (int s in samples)
            if (lengths[s] > 0) bw.WriteBits(lsbCodes[s], lengths[s]);
        bw.ZeroPadToByte();
        byte[] data = bw.ToArray();

        // Act
        var br = new JxlBitReader(data);
        int decodedAlpha = 1;
        if (br.ReadBool())
        {
            int n = (int)br.ReadBits(4);
            decodedAlpha = 1 + (1 << n) + (int)br.ReadBits(n);
        }
        bool ok = JxlPrefixTable.TryDecode(decodedAlpha, ref br, out JxlPrefixTable table);
        int[] decoded = new int[samples.Length];
        if (ok)
        {
            for (int i = 0; i < samples.Length; i++)
                decoded[i] = table.ReadSymbol(ref br);
        }

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(alpha, decodedAlpha);
        CollectionAssert.AreEqual(samples, decoded);
    }

    /// <summary>驗證 JxlPrefixEncoder 針對單一符號（1 符號）前綴碼可正確編解碼。</summary>
    [TestMethod]
    public void Given_SingleSymbolHistogram_When_EncodingAndDecodingPrefixCode_Then_DecodesSingleSymbol()
    {
        // Arrange
        int[] freqs = [0, 0, 10];
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alpha, out _);
        var bw = new JxlBitWriter();
        JxlPrefixEncoder.WritePrefixCode(bw, alpha, lengths);
        bw.ZeroPadToByte();
        var br = new JxlBitReader(bw.ToArray());

        // Act
        bool ok = JxlPrefixTable.TryDecode(alpha, ref br, out JxlPrefixTable table);
        int sym = ok ? table.ReadSymbol(ref br) : -1;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(2, sym);
    }

    /// <summary>驗證 JxlPrefixEncoder 針對 2 符號前綴碼可正確編解碼。</summary>
    [TestMethod]
    public void Given_TwoSymbolHistogram_When_EncodingAndDecodingPrefixCode_Then_RoundTripsBothSymbols()
    {
        // Arrange
        int[] freqs = [10, 5];
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alpha, out uint[] lsbCodes);
        var bw = new JxlBitWriter();
        JxlPrefixEncoder.WritePrefixCode(bw, alpha, lengths);
        bw.WriteBits(lsbCodes[0], lengths[0]);
        bw.WriteBits(lsbCodes[1], lengths[1]);
        bw.ZeroPadToByte();
        var br = new JxlBitReader(bw.ToArray());

        // Act
        bool ok = JxlPrefixTable.TryDecode(alpha, ref br, out JxlPrefixTable table);
        int s0 = ok ? table.ReadSymbol(ref br) : -1;
        int s1 = ok ? table.ReadSymbol(ref br) : -1;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(0, s0);
        Assert.AreEqual(1, s1);
    }

    /// <summary>驗證 JxlPrefixEncoder 針對 3 符號前綴碼可正確編解碼。</summary>
    [TestMethod]
    public void Given_ThreeSymbolHistogram_When_EncodingAndDecodingPrefixCode_Then_RoundTripsAllSymbols()
    {
        // Arrange
        int[] freqs = [20, 10, 5];
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alpha, out uint[] lsbCodes);
        var bw = new JxlBitWriter();
        JxlPrefixEncoder.WritePrefixCode(bw, alpha, lengths);
        bw.WriteBits(lsbCodes[0], lengths[0]);
        bw.WriteBits(lsbCodes[1], lengths[1]);
        bw.WriteBits(lsbCodes[2], lengths[2]);
        bw.ZeroPadToByte();
        var br = new JxlBitReader(bw.ToArray());

        // Act
        bool ok = JxlPrefixTable.TryDecode(alpha, ref br, out JxlPrefixTable table);
        int[] decoded = ok ? [table.ReadSymbol(ref br), table.ReadSymbol(ref br), table.ReadSymbol(ref br)] : [];

        // Assert
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(ExpectedThreeSymbols, decoded);
    }

    private static readonly int[] ExpectedThreeSymbols = [0, 1, 2];
    private static readonly int[] ExpectedFourSymbols = [0, 1, 2, 3];

    /// <summary>驗證 JxlPrefixEncoder 針對 4 符號前綴碼可正確編解碼。</summary>
    [TestMethod]
    public void Given_FourSymbolHistogram_When_EncodingAndDecodingPrefixCode_Then_RoundTripsAllSymbols()
    {
        // Arrange
        int[] freqs = [40, 20, 10, 5];
        int[] lengths = JxlPrefixEncoder.BuildCodeLengths(freqs, out int alpha, out uint[] lsbCodes);
        var bw = new JxlBitWriter();
        JxlPrefixEncoder.WritePrefixCode(bw, alpha, lengths);
        for (int s = 0; s < 4; s++) bw.WriteBits(lsbCodes[s], lengths[s]);
        bw.ZeroPadToByte();
        var br = new JxlBitReader(bw.ToArray());

        // Act
        bool ok = JxlPrefixTable.TryDecode(alpha, ref br, out JxlPrefixTable table);
        int[] decoded = ok
            ? [table.ReadSymbol(ref br), table.ReadSymbol(ref br), table.ReadSymbol(ref br), table.ReadSymbol(ref br)]
            : [];

        // Assert
        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(ExpectedFourSymbols, decoded);
    }

    /// <summary>驗證 ImageQualityMetrics 對相同影像回傳正無窮 PSNR、SSIM=1 與 0 差異。</summary>
    [TestMethod]
    public void Given_IdenticalImages_When_ComputingQualityMetrics_Then_ReturnsInfinityPsnrAndUnitSsim()
    {
        // Arrange
        RgbaImage img = CreateGradientImage(32, 32);

        // Act
        ImageQualityReport report = ImageQualityMetrics.Compute(img, img);

        // Assert
        Assert.IsTrue(double.IsPositiveInfinity(report.PsnrDb));
        Assert.AreEqual(1.0, report.Ssim, 1e-6);
        Assert.AreEqual(0, report.MaxDiff);
        Assert.AreEqual(0, report.MismatchBytes);
    }

    /// <summary>驗證 ImageQualityMetrics 對失真影像回傳有限 PSNR 與小於 1 的 SSIM。</summary>
    [TestMethod]
    public void Given_DistortedImage_When_ComputingQualityMetrics_Then_ReturnsFinitePsnrAndLowerSsim()
    {
        // Arrange
        RgbaImage orig = CreateGradientImage(32, 32);
        byte[] mod = orig.Pixels.ToArray();
        for (int i = 0; i < mod.Length; i += 4)
            mod[i] = (byte)Math.Min(255, mod[i] + 10);
        var distorted = new RgbaImage(32, 32, mod, hasNonOpaqueAlpha: false);

        // Act
        ImageQualityReport report = ImageQualityMetrics.Compute(distorted, orig);

        // Assert
        Assert.IsTrue(double.IsFinite(report.PsnrDb) && report.PsnrDb > 20.0 && report.PsnrDb < 40.0);
        Assert.IsTrue(report.Ssim > 0.5 && report.Ssim < 1.0);
        Assert.AreEqual(10, report.MaxDiff);
    }

    /// <summary>驗證 ImageQualityMetrics 對尺寸不一致影像回傳無效負值指標。</summary>
    [TestMethod]
    public void Given_MismatchedDimensions_When_ComputingQualityMetrics_Then_ReturnsInvalidSentinel()
    {
        // Arrange
        RgbaImage a = CreateGradientImage(16, 16);
        RgbaImage b = CreateGradientImage(32, 16);

        // Act
        ImageQualityReport report = ImageQualityMetrics.Compute(a, b);

        // Assert
        Assert.AreEqual(-1.0, report.PsnrDb);
        Assert.AreEqual(-1.0, report.Ssim);
        Assert.AreEqual(int.MaxValue, report.MismatchBytes);
    }

    #endregion
}
