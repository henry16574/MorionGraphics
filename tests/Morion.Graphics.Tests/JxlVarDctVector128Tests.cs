using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 JPEG XL VarDCT 編碼器、快速正/反 DCT 與反量化/CfL 之跨平台 <c>Vector128&lt;T&gt;</c> 路徑正確性與零配置。
/// </summary>
[TestClass]
public sealed class JxlVarDctVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 64, 65, 256];

    private static uint NextRand(ref uint state)
    {
        state = (state * 1664525u) + 1013904223u;
        return state;
    }

    private static float NextSignedFloat(ref uint state, float scale) =>
        ((((float)(NextRand(ref state) & 0xFFFFu) / 32768f) - 1f) * scale);

    private static void ScalarDequantAndCfl(
        int n, int[] q0, int[] q1, int[] q2, float[] dqX, float[] dqY, float[] dqB,
        float scaleX, float scaleY, float scaleB, float yToX, float yToB,
        float b0, float b1, float b2, float b3,
        float[] o0, float[] o1, float[] o2)
    {
        static float Adj(int q, float bc, float b3) =>
            q == 0 ? 0f : (q == 1 ? bc : (q == -1 ? -bc : MathF.FusedMultiplyAdd(-b3, JxlFastMath.ApproximateReciprocal(q), q)));

        for (int k = 0; k < n; k++)
        {
            float dX = Adj(q0[k], b0, b3) * (dqX[k] * scaleX);
            float dY = Adj(q1[k], b1, b3) * (dqY[k] * scaleY);
            float dB = Adj(q2[k], b2, b3) * (dqB[k] * scaleB);
            o0[k] = MathF.FusedMultiplyAdd(yToX, dY, dX);
            o1[k] = dY;
            o2[k] = MathF.FusedMultiplyAdd(yToB, dY, dB);
        }
    }

    /// <summary>驗證 QuantizeAcNaturalVector128 在全尾端長度與正負邊界係數下與純量基準一致且暖機後零配置。</summary>
    [TestMethod]
    public void Given_TailLengthsAndMixedCoeffs_When_QuantizeAcNaturalVector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        const float qScale = 0.2f, invQs = 5f, qScaleX = 0.25f, qScaleB = 0.18f;
        uint rng = 0x13572468u;
        float[] wf0 = new float[256], wf1 = new float[256], wf2 = new float[256];
        float[] ix = new float[256], iy = new float[256], ib = new float[256], dy = new float[256];
        int[] wx = new int[256], wy = new int[256], wb = new int[256];
        for (int i = 0; i < 256; i++)
        {
            wf0[i] = NextSignedFloat(ref rng, 15f);
            wf1[i] = NextSignedFloat(ref rng, 15f);
            wf2[i] = NextSignedFloat(ref rng, 15f);
            ix[i] = 1f + ((i % 7) * 0.2f);
            iy[i] = 0.8f + ((i % 5) * 0.15f);
            ib[i] = 0.9f + ((i % 9) * 0.12f);
            dy[i] = 1f / iy[i];
        }
        // 強制覆蓋 0、±0.5*bias、±1、±1.5 門檻附近
        wf1[0] = 0f; wf1[1] = 0.46f / qScale; wf1[2] = -0.46f / qScale; wf1[3] = 1.5f / qScale;
        JxlVarDctEncoder.QuantizeAcNaturalVector128(wf0, wf1, wf2, ix, iy, ib, dy, qScale, invQs, qScaleX, qScaleB, 256, wx, wy, wb);

        // Act
        long alloc = 0;
        int maxDiff = 0;
        foreach (int n in TailLengths)
        {
            int[] ax = new int[n], ay = new int[n], ab = new int[n];
            long before = GC.GetAllocatedBytesForCurrentThread();
            JxlVarDctEncoder.QuantizeAcNaturalVector128(wf0, wf1, wf2, ix, iy, ib, dy, qScale, invQs, qScaleX, qScaleB, n, ax, ay, ab);
            alloc += GC.GetAllocatedBytesForCurrentThread() - before;
            for (int k = 0; k < n; k++)
            {
                int ey = JxlVarDctEncoder.QuantizeAcScalarForTest(wf1[k] * qScale * iy[k], 1);
                float yRec = JxlVarDctEncoder.AdjustQuantBiasScalarForTest(ey, 1) * dy[k] * invQs;
                int ex = JxlVarDctEncoder.QuantizeAcScalarForTest(wf0[k] * qScaleX * ix[k], 0);
                int eb = JxlVarDctEncoder.QuantizeAcScalarForTest((wf2[k] - yRec) * qScaleB * ib[k], 2);
                maxDiff = Math.Max(maxDiff, Math.Abs(ay[k] - ey));
                maxDiff = Math.Max(maxDiff, Math.Abs(ax[k] - ex));
                maxDiff = Math.Max(maxDiff, Math.Abs(ab[k] - eb));
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"QuantizeAcNaturalVector128 最大整數差異 {maxDiff} 超過 1。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 BlockVarianceVector128 在常數、漸層與雜訊 16×16 區塊下與純量誤差小於 1e-4 且零配置。</summary>
    [TestMethod]
    public void Given_ConstantAndNoisyBlocks_When_BlockVarianceVector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        const int padW = 48;
        uint rng = 0x24681357u;
        float[] plane = new float[padW * 48];
        for (int y = 0; y < 48; y++)
            for (int x = 0; x < 48; x++)
                plane[(y * padW) + x] = (x < 16 && y < 16) ? 0.5f : NextSignedFloat(ref rng, 2f);
        _ = JxlVarDctEncoder.BlockVarianceVector128(plane, padW, 0, 0);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        float vConst = JxlVarDctEncoder.BlockVarianceVector128(plane, padW, 0, 0);
        float vNoise = JxlVarDctEncoder.BlockVarianceVector128(plane, padW, 16, 16);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        float eConst = JxlVarDctEncoder.BlockVarianceScalarForTest(plane, padW, 0, 0);
        float eNoise = JxlVarDctEncoder.BlockVarianceScalarForTest(plane, padW, 16, 16);

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(MathF.Abs(vConst - eConst) <= 1e-4f, $"Constant variance diff: {vConst} vs {eConst}");
        Assert.IsTrue(MathF.Abs(vNoise - eNoise) <= 1e-4f, $"Noise variance diff: {vNoise} vs {eNoise}");
    }

    /// <summary>驗證 ComputeScaledDct8x8Vector128 與 ComputeScaledIdct8x8Vector128 具可逆性且支援非連續步幅與零配置。</summary>
    [TestMethod]
    public void Given_Random8x8BlockWithPadding_When_ForwardAndInverseDct8x8Vector128_Then_RoundTripsAndZeroAlloc()
    {
        // Arrange
        const int stride = 12;
        uint rng = 0xCAFEBABEu;
        float[] src = new float[8 * stride];
        float[] coeff = new float[64];
        float[] recon = new float[8 * stride];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                src[(y * stride) + x] = NextSignedFloat(ref rng, 1f);
        JxlVarDctFastDctForward.ComputeScaledDct8x8Vector128(src, stride, coeff);
        JxlVarDctFastDct.ComputeScaledIdct8x8Vector128(coeff, recon, stride);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        JxlVarDctFastDctForward.ComputeScaledDct8x8Vector128(src, stride, coeff);
        JxlVarDctFastDct.ComputeScaledIdct8x8Vector128(coeff, recon, stride);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        float maxErr = 0f;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                maxErr = MathF.Max(maxErr, MathF.Abs(src[(y * stride) + x] - recon[(y * stride) + x]));

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(maxErr <= 1e-3f, $"8x8 Vector128 DCT/IDCT 最大誤差 {maxErr} 超過 1e-3。");
    }

    /// <summary>驗證 ComputeScaledDct16x16Vector128 與 ComputeScaledIdct16x16Vector128 具可逆性且支援非連續步幅與零配置。</summary>
    [TestMethod]
    public void Given_Random16x16BlockWithPadding_When_ForwardAndInverseDct16x16Vector128_Then_RoundTripsAndZeroAlloc()
    {
        // Arrange
        const int stride = 20;
        uint rng = 0xDEADBEEFu;
        float[] src = new float[16 * stride];
        float[] coeff = new float[256];
        float[] recon = new float[16 * stride];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                src[(y * stride) + x] = NextSignedFloat(ref rng, 1f);
        JxlVarDctFastDctForward.ComputeScaledDct16x16Vector128(src, stride, coeff);
        JxlVarDctFastDct.ComputeScaledIdct16x16Vector128(coeff, recon, stride);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        JxlVarDctFastDctForward.ComputeScaledDct16x16Vector128(src, stride, coeff);
        JxlVarDctFastDct.ComputeScaledIdct16x16Vector128(coeff, recon, stride);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        float maxErr = 0f;
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                maxErr = MathF.Max(maxErr, MathF.Abs(src[(y * stride) + x] - recon[(y * stride) + x]));

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(maxErr <= 1e-3f, $"16x16 Vector128 DCT/IDCT 最大誤差 {maxErr} 超過 1e-3。");
    }

    /// <summary>驗證 DequantizeAndCflBlockVector128 在全尾端長度與特殊係數（0、±1、±2、極大值）下與純量誤差極小且零配置。</summary>
    [TestMethod]
    public void Given_TailLengthsAndSpecialQuants_When_DequantizeAndCflVector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        const float b0 = 0.945f, b1 = 0.93f, b2 = 0.95f, b3 = 0.145f;
        const float sx = 0.12f, sy = 0.08f, sb = 0.15f, yToX = 0.25f, yToB = -0.35f;
        uint rng = 0x55AA9966u;
        int[] q0 = new int[256], q1 = new int[256], q2 = new int[256];
        float[] dx = new float[256], dy = new float[256], db = new float[256];
        int[] specials = [0, 1, -1, 2, -2, 17, -100, 1000, -1000];
        for (int i = 0; i < 256; i++)
        {
            q0[i] = i < specials.Length ? specials[i] : (int)(NextRand(ref rng) % 400) - 200;
            q1[i] = i < specials.Length ? specials[(i + 1) % specials.Length] : (int)(NextRand(ref rng) % 400) - 200;
            q2[i] = i < specials.Length ? specials[(i + 2) % specials.Length] : (int)(NextRand(ref rng) % 400) - 200;
            dx[i] = 0.5f + ((i % 11) * 0.1f);
            dy[i] = 0.4f + ((i % 7) * 0.13f);
            db[i] = 0.6f + ((i % 9) * 0.11f);
        }
        float[] wo0 = new float[256], wo1 = new float[256], wo2 = new float[256];
        JxlVarDctFastDequant.DequantizeAndCflBlockVector128(256, q0, q1, q2, dx, dy, db, sx, sy, sb, yToX, yToB, b0, b1, b2, b3, wo0, wo1, wo2);

        // Act
        long alloc = 0;
        float maxErr = 0f;
        foreach (int n in TailLengths)
        {
            float[] a0 = new float[n], a1 = new float[n], a2 = new float[n];
            float[] e0 = new float[n], e1 = new float[n], e2 = new float[n];
            long before = GC.GetAllocatedBytesForCurrentThread();
            JxlVarDctFastDequant.DequantizeAndCflBlockVector128(n, q0, q1, q2, dx, dy, db, sx, sy, sb, yToX, yToB, b0, b1, b2, b3, a0, a1, a2);
            alloc += GC.GetAllocatedBytesForCurrentThread() - before;
            ScalarDequantAndCfl(n, q0, q1, q2, dx, dy, db, sx, sy, sb, yToX, yToB, b0, b1, b2, b3, e0, e1, e2);
            for (int k = 0; k < n; k++)
            {
                maxErr = MathF.Max(maxErr, MathF.Abs(a0[k] - e0[k]));
                maxErr = MathF.Max(maxErr, MathF.Abs(a1[k] - e1[k]));
                maxErr = MathF.Max(maxErr, MathF.Abs(a2[k] - e2[k]));
            }
        }

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(maxErr <= 1e-3f, $"DequantizeAndCflBlockVector128 最大誤差 {maxErr} 超過 1e-3。");
    }

    /// <summary>驗證 FillConstant8x8 在連續與帶填充步幅緩衝下精確填入目標常數且不越界與零配置。</summary>
    [TestMethod]
    public void Given_PaddedStrideBuffer_When_FillConstant8x8_Then_ExactFillAndZeroAlloc()
    {
        // Arrange
        const int stride = 12;
        const float val = -3.25f;
        float[] dst = new float[8 * stride];
        Array.Fill(dst, 99f);
        JxlVarDctFastDequant.FillConstant8x8(val, dst, stride);
        Array.Fill(dst, 99f);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        JxlVarDctFastDequant.FillConstant8x8(val, dst, stride);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        bool ok = true;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < stride; x++)
                if (dst[(y * stride) + x] != (x < 8 ? val : 99f)) ok = false;

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(ok, "FillConstant8x8 填入結果或邊界保護錯誤。");
    }

    /// <summary>驗證無效、過短緩衝或超大步幅溢位輸入會拋出 ArgumentException 或安全返回不越界。</summary>
    [TestMethod]
    public void Given_ShortBuffers_When_VarDctVector128Called_Then_SafeOrThrowsArgumentException()
    {
        // Arrange
        float[] tinyF = new float[4];
        int[] tinyI = new int[4];
        float[] blockF = new float[256];
        const int hugeStride = int.MaxValue / 2;

        // Act
        JxlVarDctEncoder.QuantizeAcNaturalVector128(tinyF, tinyF, tinyF, tinyF, tinyF, tinyF, tinyF, 1f, 1f, 1f, 1f, 16, tinyI, tinyI, tinyI);
        JxlVarDctFastDequant.DequantizeAndCflBlockVector128(16, tinyI, tinyI, tinyI, tinyF, tinyF, tinyF, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 1f, 0.1f, tinyF, tinyF, tinyF);
        bool dctThrew = false, idctThrew = false, dctOverflowThrew = false, idctOverflowThrew = false;
        try { JxlVarDctFastDctForward.ComputeScaledDct8x8Vector128(tinyF, 8, tinyF); } catch (ArgumentException) { dctThrew = true; }
        try { JxlVarDctFastDct.ComputeScaledIdct8x8Vector128(tinyF, tinyF, 8); } catch (ArgumentException) { idctThrew = true; }
        try { JxlVarDctFastDctForward.ComputeScaledDct16x16Vector128(blockF, hugeStride, blockF); } catch (ArgumentException) { dctOverflowThrew = true; }
        try { JxlVarDctFastDct.ComputeScaledIdct16x16Vector128(blockF, blockF, hugeStride); } catch (ArgumentException) { idctOverflowThrew = true; }

        // Assert
        Assert.IsTrue(dctThrew && idctThrew && dctOverflowThrew && idctOverflowThrew);
    }

    /// <summary>驗證 JXL VarDCT 編碼與解碼往返在奇偶邊界尺寸（8×8 至 65×65）下皆可穩定完成。</summary>
    [TestMethod]
    public void Given_OddAndEvenDimensions_When_JxlVarDctRoundTrip_Then_MatchesDimensions()
    {
        // Arrange
        (int W, int H)[] sizes = [(8, 8), (15, 17), (16, 16), (33, 35), (65, 65)];
        bool allOk = true;

        // Act
        foreach (var (w, h) in sizes)
        {
            byte[] rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = ((y * w) + x) * 4;
                    rgba[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                    rgba[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                    rgba[o + 2] = (byte)(((x + y) * 128) / Math.Max(1, w + h - 2));
                    rgba[o + 3] = 255;
                }
            byte[] jxl = JxlVarDctEncoder.EncodeVarDct(rgba.AsSpan(), w, h, quality: 85);
            if (!JxlSoftwareImageCodec.Instance.TryDecode(jxl.AsSpan(), out RgbaImage? img, out _) || img.Width != w || img.Height != h)
            {
                allOk = false;
            }
        }

        // Assert
        Assert.IsTrue(allOk, "部分尾端尺寸 JXL VarDCT 編解碼往返失敗。");
    }
}
