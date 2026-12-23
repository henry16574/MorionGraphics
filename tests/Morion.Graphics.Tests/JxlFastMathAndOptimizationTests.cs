using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl.Core;

namespace Morion.Graphics.Tests;

/// <summary>
/// JPEG XL 快速數學、SIMD 轉換、邊界填充 EPF 與融合 XYB→RGBA8 最佳化單元測試。
/// </summary>
[TestClass]
public sealed class JxlFastMathAndOptimizationTests
{
    private static void AssertRoundTripDct(int rows, int cols, float maxTolerance)
    {
        // Arrange
        int total = rows * cols;
        float[] input = new float[total];
        float[] coeffs = new float[total];
        float[] output = new float[total];
        for (int i = 0; i < total; i++)
            input[i] = MathF.Sin(i * 0.37f) * 0.6f + MathF.Cos(i * 0.19f) * 0.3f;

        // Act
        JxlVarDctFastDct.ComputeScaledDct(rows, cols, input, cols, coeffs);
        JxlVarDctFastDct.ComputeScaledIdct(rows, cols, coeffs, output, cols);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < total; i++)
        {
            float err = MathF.Abs(output[i] - input[i]);
            if (err > maxErr) maxErr = err;
        }
        Assert.IsTrue(maxErr < maxTolerance, $"{rows}x{cols} DCT/IDCT 最大誤差過大: {maxErr}");
    }

    private static float[][] CreateTestXybPlanes(int width, int height)
    {
        int n = width * height;
        float[] px = new float[n];
        float[] py = new float[n];
        float[] pb = new float[n];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                px[i] = 0.01f * MathF.Sin(x * 0.45f) * MathF.Cos(y * 0.31f);
                py[i] = 0.25f + (0.4f * ((x + y) / (float)(width + height)));
                pb[i] = 0.2f + (0.35f * MathF.Sin((x - y) * 0.23f));
            }
        }
        return [px, py, pb];
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.FastLog2f"/> 對正浮點數輸入與標準 <see cref="MathF.Log2"/> 誤差在規格範圍內。
    /// </summary>
    [TestMethod]
    public void Given_PositiveFloats_When_FastLog2f_Then_MatchesStdLog2WithinTolerance()
    {
        // Arrange
        float[] samples = [0.001f, 0.25f, 0.5f, 0.75f, 1.0f, 1.5f, 2.0f, 3.7f, 128.0f, 1024.5f];
        float maxErr = 0f;

        // Act
        for (int i = 0; i < samples.Length; i++)
        {
            float err = MathF.Abs(JxlFastMath.FastLog2f(samples[i]) - MathF.Log2(samples[i]));
            if (err > maxErr) maxErr = err;
        }

        // Assert
        Assert.IsTrue(maxErr < 2e-5f, $"FastLog2f 最大誤差過大: {maxErr}");
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.FastPow2f"/> 對負數、零與正指數與標準 <see cref="MathF.Pow"/> 相符。
    /// </summary>
    [TestMethod]
    public void Given_Exponents_When_FastPow2f_Then_MatchesStdPow2WithinTolerance()
    {
        // Arrange
        float[] exps = [-8.5f, -3.25f, -0.5f, 0.0f, 0.37f, 1.0f, 2.75f, 6.1f];
        float maxRelErr = 0f;

        // Act
        for (int i = 0; i < exps.Length; i++)
        {
            float expected = MathF.Pow(2f, exps[i]);
            float actual = JxlFastMath.FastPow2f(exps[i]);
            float rel = MathF.Abs(actual - expected) / MathF.Max(1e-12f, MathF.Abs(expected));
            if (rel > maxRelErr) maxRelErr = rel;
        }

        // Assert
        Assert.IsTrue(maxRelErr < 5e-6f, $"FastPow2f 最大相對誤差過大: {maxRelErr}");
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.FastPowf"/> 對非整數指數計算符合 <c>libjxl</c> 誤差規格。
    /// </summary>
    [TestMethod]
    public void Given_BaseAndFractionExponent_When_FastPowf_Then_MatchesStdPowWithinTolerance()
    {
        // Arrange
        float[] bases = [0.4f, 0.8f, 1.0f, 1.25f, 2.7f];
        float[] exps = [0.15f, 0.5f, 0.85f, 1.4f];
        float maxRelErr = 0f;

        // Act
        foreach (float b in bases)
        {
            foreach (float e in exps)
            {
                float expected = MathF.Pow(b, e);
                float actual = JxlFastMath.FastPowf(b, e);
                float rel = MathF.Abs(actual - expected) / expected;
                if (rel > maxRelErr) maxRelErr = rel;
            }
        }

        // Assert
        Assert.IsTrue(maxRelErr < 1e-4f, $"FastPowf 最大相對誤差過大: {maxRelErr}");
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.ApproximateReciprocal"/> 對整數量化係數倒數精確度符合硬體近似範圍。
    /// </summary>
    [TestMethod]
    public void Given_NonZeroFloat_When_ApproximateReciprocal_Then_MatchesReciprocalWithinHardwareTolerance()
    {
        // Arrange
        float[] values = [-17f, -3f, -2f, 2f, 5f, 13f, 128f];
        float maxRelErr = 0f;

        // Act
        for (int i = 0; i < values.Length; i++)
        {
            float expected = 1f / values[i];
            float actual = JxlFastMath.ApproximateReciprocal(values[i]);
            float rel = MathF.Abs(actual - expected) / MathF.Abs(expected);
            if (rel > maxRelErr) maxRelErr = rel;
        }

        // Assert
        Assert.IsTrue(maxRelErr < 1e-3f, $"ApproximateReciprocal 相對誤差過大: {maxRelErr}");
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.TfSrgbEncodedFromDisplay"/> 在線性區段、伽瑪區段與負值對稱處理均與 sRGB 一致。
    /// </summary>
    [TestMethod]
    public void Given_LinearValuesAcrossSegments_When_TfSrgbEncodedFromDisplay_Then_MatchesExactSrgb()
    {
        // Arrange
        float[] values = [-0.5f, -0.001f, 0.0f, 0.002f, 0.0031308f, 0.02f, 0.18f, 0.5f, 0.9f, 1.0f];
        float maxErr = 0f;

        // Act
        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float expected = x < 0f
                ? -JxlMath.LinearToSrgb(-x)
                : JxlMath.LinearToSrgb(x);
            float actual = JxlFastMath.TfSrgbEncodedFromDisplay(x);
            float err = MathF.Abs(actual - expected);
            if (err > maxErr) maxErr = err;
        }

        // Assert
        Assert.IsTrue(maxErr < 2e-6f, $"TfSrgbEncodedFromDisplay 最大誤差過大: {maxErr}");
    }

    /// <summary>
    /// 驗證 AVX2+FMA 版本的 <see cref="JxlFastMath.TfSrgbEncodedFromDisplayAvx"/> 與純量版本位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_AvxSupported_When_TfSrgbEncodedFromDisplayAvx_Then_MatchesScalarBitExact()
    {
        // Arrange
        if (!Avx.IsSupported || !Fma.IsSupported)
        {
            Assert.Inconclusive("目前 CPU 不支援 AVX2/FMA，略過 SIMD 一致性驗證。");
            return;
        }

        float[] inputs = [-0.2f, 0.0f, 0.001f, 0.0031308f, 0.01f, 0.18f, 0.65f, 1.0f];
        float[] simdOut = new float[8];

        // Act
        JxlFastMath.TfSrgbEncodedFromDisplayAvx(Vector256.Create(inputs)).CopyTo(simdOut);

        // Assert
        for (int i = 0; i < 8; i++)
        {
            float scalar = JxlFastMath.TfSrgbEncodedFromDisplay(inputs[i]);
            Assert.AreEqual(BitConverter.SingleToInt32Bits(scalar), BitConverter.SingleToInt32Bits(simdOut[i]));
        }
    }

    /// <summary>
    /// 驗證 <see cref="JxlFastMath.SrgbToLinearLut"/> 涵蓋 0..255 與 <see cref="JxlMath.SrgbToLinear"/> 完全一致。
    /// </summary>
    [TestMethod]
    public void Given_SrgbByteRange_When_ReadingSrgbToLinearLut_Then_MatchesFormulaExactly()
    {
        // Arrange
        float[] lut = JxlFastMath.SrgbToLinearLut;

        // Act
        float diffSum = 0f;
        for (int i = 0; i < 256; i++)
            diffSum += MathF.Abs(lut[i] - JxlMath.SrgbToLinear(i * (1f / 255f)));

        // Assert
        Assert.AreEqual(256, lut.Length);
        Assert.AreEqual(0f, diffSum);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 4×4 正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal4x4_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(4, 4, 1e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 8×8 正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal8x8_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(8, 8, 1e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 16×16 正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal16x16_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(16, 16, 2e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 4×8 非正方形正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal4x8_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(4, 8, 2e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 8×4 非正方形正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal8x4_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(8, 4, 2e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 32×32 正反轉換 round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal32x32_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(32, 32, 3e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDct"/> 64×64（<see cref="System.Buffers.ArrayPool{T}"/> 路徑）round-trip 精確還原。
    /// </summary>
    [TestMethod]
    public void Given_Signal64x64_When_FastDctAndIdct_Then_RoundTripsAccurately()
    {
        AssertRoundTripDct(64, 64, 5e-5f);
    }

    /// <summary>
    /// 驗證 <see cref="JxlEpfFilter.ApplyEpf"/> 在低於門檻 sigma 時直接略過且保留原始像素值。
    /// </summary>
    [TestMethod]
    public void Given_SigmaBelowMinThreshold_When_ApplyEpf_Then_PreservesOriginalPixels()
    {
        // Arrange
        const int w = 19, h = 13;
        int xBlocks = JxlMath.DivCeil(w, 8);
        int yBlocks = JxlMath.DivCeil(h, 8);
        float[][] xyb = CreateTestXybPlanes(w, h);
        float[] origY = (float[])xyb[1].Clone();
        float[] sigma = new float[xBlocks * yBlocks];
        Array.Fill(sigma, -5.0f);
        var rf = new JxlRestorationFilter { EpfIters = 3 };

        // Act
        JxlEpfFilter.ApplyEpf(xyb, w, h, rf, sigma, xBlocks);

        // Assert
        CollectionAssert.AreEqual(origY, xyb[1]);
    }

    /// <summary>
    /// 驗證 <see cref="JxlEpfFilter.ApplyEpf"/> 在非 8 倍數尺寸執行 EPF0/1/2 時輸出有限且無溢位。
    /// </summary>
    [TestMethod]
    public void Given_NonMultipleOf8Dimensions_When_ApplyEpf3_Then_ProducesFiniteSmoothedPlanes()
    {
        // Arrange
        const int w = 19, h = 13;
        int xBlocks = JxlMath.DivCeil(w, 8);
        int yBlocks = JxlMath.DivCeil(h, 8);
        float[][] xyb = CreateTestXybPlanes(w, h);
        float[] origY = (float[])xyb[1].Clone();
        float[] sigma = new float[xBlocks * yBlocks];
        Array.Fill(sigma, -1.5f);
        var rf = new JxlRestorationFilter { EpfIters = 3 };

        // Act
        JxlEpfFilter.ApplyEpf(xyb, w, h, rf, sigma, xBlocks);

        // Assert
        bool anyChanged = false;
        for (int i = 0; i < w * h; i++)
        {
            Assert.IsTrue(float.IsFinite(xyb[0][i]) && float.IsFinite(xyb[1][i]) && float.IsFinite(xyb[2][i]));
            if (xyb[1][i] != origY[i]) anyChanged = true;
        }
        Assert.IsTrue(anyChanged);
    }

    /// <summary>
    /// 驗證融合 SIMD <see cref="JxlRestorationAndColor.OpsinToRgba8"/> 與分離式轉換輸出完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueXybPlanes_When_OpsinToRgba8_Then_MatchesSeparatePipelineBitExact()
    {
        // Arrange
        const int w = 19, h = 13;
        float[][] fusedInput = CreateTestXybPlanes(w, h);
        float[][] separateInput =
        [
            (float[])fusedInput[0].Clone(),
            (float[])fusedInput[1].Clone(),
            (float[])fusedInput[2].Clone()
        ];
        var opsin = new JxlOpsinInverseMatrix();
        var ce = new JxlColourEncoding();

        // Act
        byte[] fused = JxlRestorationAndColor.OpsinToRgba8(fusedInput, null, w, h, opsin, ce, alphaAssociated: false);
        JxlRestorationAndColor.OpsinToLinearRgb(separateInput, w, h, opsin, 255f);
        byte[] separate = JxlRestorationAndColor.LinearToRgba8(separateInput, null, w, h, ce, alphaAssociated: false);

        // Assert
        CollectionAssert.AreEqual(separate, fused);
    }

    /// <summary>
    /// 驗證含 Alpha 平面時融合 SIMD <see cref="JxlRestorationAndColor.OpsinToRgba8"/> 與分離式轉換完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_XybPlanesWithAlpha_When_OpsinToRgba8_Then_MatchesSeparatePipelineBitExact()
    {
        // Arrange
        const int w = 19, h = 13;
        float[][] fusedInput = CreateTestXybPlanes(w, h);
        float[][] separateInput =
        [
            (float[])fusedInput[0].Clone(),
            (float[])fusedInput[1].Clone(),
            (float[])fusedInput[2].Clone()
        ];
        float[] alpha = new float[w * h];
        for (int i = 0; i < alpha.Length; i++)
            alpha[i] = i / (float)Math.Max(1, alpha.Length - 1);
        var opsin = new JxlOpsinInverseMatrix();
        var ce = new JxlColourEncoding();

        // Act
        byte[] fused = JxlRestorationAndColor.OpsinToRgba8(fusedInput, alpha, w, h, opsin, ce, alphaAssociated: false);
        JxlRestorationAndColor.OpsinToLinearRgb(separateInput, w, h, opsin, 255f);
        byte[] separate = JxlRestorationAndColor.LinearToRgba8(separateInput, alpha, w, h, ce, alphaAssociated: false);

        // Assert
        CollectionAssert.AreEqual(separate, fused);
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDequant.DequantizeAndCflBlock"/> AVX2 路徑與純量 <c>AdjustQuantBias</c> + CfL 完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_QuantizedBlock_When_DequantizeAndCflBlock_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int n = 64;
        int[] q0 = new int[n];
        int[] q1 = new int[n];
        int[] q2 = new int[n];
        float[] dqX = new float[n];
        float[] dqY = new float[n];
        float[] dqB = new float[n];
        float[] bias = [0.9453499f, 0.9299455f, 0.9500649f, 0.145f];
        for (int k = 0; k < n; k++)
        {
            q0[k] = (k % 21) - 10;
            q1[k] = ((k * 3) % 21) - 10;
            q2[k] = ((k * 7) % 21) - 10;
            dqX[k] = 0.01f + (k * 0.002f);
            dqY[k] = 0.02f + (k * 0.001f);
            dqB[k] = 0.015f + (k * 0.003f);
        }
        const float scaleX = 0.8f, scaleY = 1.0f, scaleB = 1.25f, yToX = 0.125f, yToB = 0.875f;
        float[] o0 = new float[n], o1 = new float[n], o2 = new float[n];

        // Act
        JxlVarDctFastDequant.DequantizeAndCflBlock(
            n, q0, q1, q2, dqX, dqY, dqB, scaleX, scaleY, scaleB, yToX, yToB, bias, o0, o1, o2);

        // Assert
        for (int k = 0; k < n; k++)
        {
            static float ScalarAdj(int q, float bc, float b3) =>
                q == 0 ? 0f : q == 1 ? bc : q == -1 ? -bc :
                MathF.FusedMultiplyAdd(-b3, JxlFastMath.ApproximateReciprocal(q), q);
            float dx = ScalarAdj(q0[k], bias[0], bias[3]) * (dqX[k] * scaleX);
            float dy = ScalarAdj(q1[k], bias[1], bias[3]) * (dqY[k] * scaleY);
            float db = ScalarAdj(q2[k], bias[2], bias[3]) * (dqB[k] * scaleB);
            Assert.AreEqual(BitConverter.SingleToInt32Bits(MathF.FusedMultiplyAdd(yToX, dy, dx)), BitConverter.SingleToInt32Bits(o0[k]));
            Assert.AreEqual(BitConverter.SingleToInt32Bits(dy), BitConverter.SingleToInt32Bits(o1[k]));
            Assert.AreEqual(BitConverter.SingleToInt32Bits(MathF.FusedMultiplyAdd(yToB, dy, db)), BitConverter.SingleToInt32Bits(o2[k]));
        }
    }

    /// <summary>
    /// 驗證精簡 1-<c>ulong</c> <see cref="JxlRansTable"/> 別名查表於單符號與多符號分布皆回傳正確符號且更新狀態。
    /// </summary>
    [TestMethod]
    public void Given_CompactRansDistributions_When_ReadingSymbols_Then_ReturnsExactSymbols()
    {
        // Arrange
        JxlRansTable single = JxlRansTable.CreateForTest([4096], singleSymbol: 7);
        JxlRansTable multi = JxlRansTable.CreateForTest([1024, 2048, 512, 512]);
        var br = new JxlBitReader([0xAA, 0xBB, 0xCC, 0xDD, 0x11, 0x22, 0x33, 0x44]);
        uint s1 = 0x130000u;
        uint s2 = (128u << 12) | 1023u;

        // Act
        int symSingle = single.ReadSymbol(ref s1, ref br);
        int symMulti = multi.ReadSymbol(ref s2, ref br);

        // Assert
        Assert.AreEqual(7, symSingle);
        Assert.AreEqual(0x130000u, s1);
        Assert.IsTrue(symMulti is >= 0 and < 4);
        Assert.IsTrue(s2 >= (1u << 16));
    }

    /// <summary>
    /// 驗證 <see cref="JxlVarDctFastDequant.FillConstant8x8"/> 依指定 stride 完整填入 8×8 區塊且不越界修改鄰近欄位。
    /// </summary>
    [TestMethod]
    public void Given_StridedBuffer_When_FillConstant8x8_Then_WritesExact8x8Region()
    {
        // Arrange
        const int stride = 12;
        float[] buf = new float[stride * 8];
        Array.Fill(buf, -1f);
        const float expected = 3.25f;

        // Act
        JxlVarDctFastDequant.FillConstant8x8(expected, buf, stride);

        // Assert
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < stride; x++)
                Assert.AreEqual(x < 8 ? expected : -1f, buf[(y * stride) + x]);
        }
    }
}
