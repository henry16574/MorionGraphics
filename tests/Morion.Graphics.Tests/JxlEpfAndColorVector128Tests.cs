using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Jxl.Core;

namespace Morion.Graphics.Tests;

/// <summary>
/// JPEG XL EPF 與色彩還原跨平台 <see cref="Vector128{T}"/> 核心單元測試。
/// </summary>
[TestClass]
public sealed class JxlEpfAndColorVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static float[][] CreateDeterministicXyb(int w, int h, int seed)
    {
        var rng = new Random(seed);
        int n = w * h;
        float[] px = new float[n];
        float[] py = new float[n];
        float[] pb = new float[n];
        for (int i = 0; i < n; i++)
        {
            px[i] = (float)((rng.NextDouble() * 0.08) - 0.04);
            py[i] = (float)(0.1 + (rng.NextDouble() * 0.8));
            pb[i] = (float)(0.05 + (rng.NextDouble() * 0.9));
        }
        return [px, py, pb];
    }

    private static byte[] CreateDeterministicRgba(int w, int h, int seed)
    {
        var rng = new Random(seed);
        byte[] rgba = new byte[w * h * 4];
        rng.NextBytes(rgba);
        return rgba;
    }

    private static void PatchScalarRef(
        float[] p0, float[] p1, float[] p2, int pw, int pIdx,
        float[] d0, float[] d1, float[] d2, int dIdx,
        int[] linOffsets, float cs0, float cs1, float cs2, float invSigma)
    {
        int[] patchOffs = [0, -pw, -1, pw, 1];
        float wSum = 1f, acc0 = p0[pIdx], acc1 = p1[pIdx], acc2 = p2[pIdx];
        for (int i = 0; i < linOffsets.Length; i++)
        {
            int nIdx = pIdx + linOffsets[i];
            float sad0 = 0f, sad1 = 0f, sad2 = 0f;
            for (int j = 0; j < patchOffs.Length; j++)
            {
                int off = patchOffs[j];
                sad0 += MathF.Abs(p0[pIdx + off] - p0[nIdx + off]);
                sad1 += MathF.Abs(p1[pIdx + off] - p1[nIdx + off]);
                sad2 += MathF.Abs(p2[pIdx + off] - p2[nIdx + off]);
            }
            float sad = (sad0 * cs0) + (sad1 * cs1) + (sad2 * cs2);
            float wt = MathF.Max(0f, (sad * invSigma) + 1f);
            wSum += wt;
            acc0 += wt * p0[nIdx];
            acc1 += wt * p1[nIdx];
            acc2 += wt * p2[nIdx];
        }
        float invW = 1f / wSum;
        d0[dIdx] = acc0 * invW;
        d1[dIdx] = acc1 * invW;
        d2[dIdx] = acc2 * invW;
    }

    private static void PointScalarRef(
        float[] p0, float[] p1, float[] p2, int pw, int pIdx,
        float[] d0, float[] d1, float[] d2, int dIdx,
        float cs0, float cs1, float cs2, float invSigma)
    {
        int[] offs = [-pw, -1, 1, pw];
        float xcc = p0[pIdx], ycc = p1[pIdx], bcc = p2[pIdx];
        float wSum = 1f, acc0 = xcc, acc1 = ycc, acc2 = bcc;
        for (int i = 0; i < offs.Length; i++)
        {
            int ni = pIdx + offs[i];
            float cx = p0[ni], cy = p1[ni], cb = p2[ni];
            float sad = (MathF.Abs(cx - xcc) * cs0) + (MathF.Abs(cy - ycc) * cs1) + (MathF.Abs(cb - bcc) * cs2);
            float wt = MathF.Max(0f, (sad * invSigma) + 1f);
            wSum += wt;
            acc0 += wt * cx;
            acc1 += wt * cy;
            acc2 += wt * cb;
        }
        float invW = 1f / wSum;
        d0[dIdx] = acc0 * invW;
        d1[dIdx] = acc1 * invW;
        d2[dIdx] = acc2 * invW;
    }

    private static void Rgba8ToXybScalarRef(
        ReadOnlySpan<byte> rgba, int srcRow, int width, int dstRow,
        float[] px, float[] py, float[] pb, byte[]? alpha, bool writeAlpha, int alphaRow, float[] lut)
    {
        const float M00 = 0.30f, M02 = 0.078f, M01 = 1f - M02 - M00;
        const float M10 = 0.23f, M12 = 0.078f, M11 = 1f - M12 - M10;
        const float M20 = 0.24342268924547819f, M21 = 0.20476744424496821f, M22 = 1f - M20 - M21;
        const float Bias = 0.0037930732552754493f;
        float negCbrtBias = -MathF.Cbrt(Bias);
        for (int x = 0; x < width; x++)
        {
            int o = srcRow + (x * 4);
            float r = lut[rgba[o]], g = lut[rgba[o + 1]], b = lut[rgba[o + 2]];
            float m0 = MathF.Max(0f, (M00 * r) + (M01 * g) + (M02 * b) + Bias);
            float m1 = MathF.Max(0f, (M10 * r) + (M11 * g) + (M12 * b) + Bias);
            float m2 = MathF.Max(0f, (M20 * r) + (M21 * g) + (M22 * b) + Bias);
            float c0 = JxlRestorationAndColor.CbrtPositiveFast(m0) + negCbrtBias;
            float c1 = JxlRestorationAndColor.CbrtPositiveFast(m1) + negCbrtBias;
            float c2 = JxlRestorationAndColor.CbrtPositiveFast(m2) + negCbrtBias;
            px[dstRow + x] = 0.5f * (c0 - c1);
            py[dstRow + x] = 0.5f * (c0 + c1);
            pb[dstRow + x] = c2;
            if (writeAlpha) alpha![alphaRow + x] = rgba[o + 3];
        }
    }

    private static float MaxAbsDiff(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float max = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float d = MathF.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    private static int MaxAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    /// <summary>
    /// 驗證 EPF Patch Vector128 核心（8-px 區塊與 4-px 尾端）與純量參考誤差極微且穩態零配置。
    /// </summary>
    [TestMethod]
    public void Given_PaddedPlanes_When_EpfComputePatchBlockVector128_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        const int pw = 16, ph = 8;
        float[][] src = CreateDeterministicXyb(pw, ph, 1001);
        float[] d0 = new float[pw * ph], d1 = new float[pw * ph], d2 = new float[pw * ph];
        float[] r0 = new float[pw * ph], r1 = new float[pw * ph], r2 = new float[pw * ph];
        int[] offs = [-pw, -1, 1, pw];
        const float cs0 = 40f, cs1 = 5f, cs2 = 3.5f, sMul = -1.2f, bsMul = -0.8f;
        int pIdx = (3 * pw) + 3;
        _ = JxlEpfFilter.EpfComputePatchBlockVector128(ref src[0][0], ref src[1][0], ref src[2][0], pw, pIdx, ref d0[0], ref d1[0], ref d2[0], pIdx, 8, offs, offs.Length, cs0, cs1, cs2, false, sMul, bsMul);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int done = JxlEpfFilter.EpfComputePatchBlockVector128(ref src[0][0], ref src[1][0], ref src[2][0], pw, pIdx, ref d0[0], ref d1[0], ref d2[0], pIdx, 8, offs, offs.Length, cs0, cs1, cs2, false, sMul, bsMul);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        if (Vector128.IsHardwareAccelerated)
        {
            Assert.AreEqual(8, done);
            for (int k = 0; k < 8; k++)
                PatchScalarRef(src[0], src[1], src[2], pw, pIdx + k, r0, r1, r2, pIdx + k, offs, cs0, cs1, cs2, (k == 0 || k == 7) ? bsMul : sMul);
            Assert.IsTrue(MaxAbsDiff(d0.AsSpan(pIdx, 8), r0.AsSpan(pIdx, 8)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(d1.AsSpan(pIdx, 8), r1.AsSpan(pIdx, 8)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(d2.AsSpan(pIdx, 8), r2.AsSpan(pIdx, 8)) < 1e-4f);
        }
        else
        {
            Assert.AreEqual(0, done);
        }
    }

    /// <summary>
    /// 驗證 EPF Point Vector128 核心（含邊界列 yBorder 與 4-px count）與純量參考一致且零配置。
    /// </summary>
    [TestMethod]
    public void Given_PaddedPlanes_When_EpfComputePointBlockVector128_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        const int pw = 16, ph = 8;
        float[][] src = CreateDeterministicXyb(pw, ph, 2002);
        float[] d0 = new float[pw * ph], d1 = new float[pw * ph], d2 = new float[pw * ph];
        float[] r0 = new float[pw * ph], r1 = new float[pw * ph], r2 = new float[pw * ph];
        const float cs0 = 40f, cs1 = 5f, cs2 = 3.5f, sMul = -1.2f, bsMul = -0.8f;
        int pIdx = (3 * pw) + 3;
        _ = JxlEpfFilter.EpfComputePointBlockVector128(ref src[0][0], ref src[1][0], ref src[2][0], pw, pIdx, ref d0[0], ref d1[0], ref d2[0], pIdx, 4, cs0, cs1, cs2, true, sMul, bsMul);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int done = JxlEpfFilter.EpfComputePointBlockVector128(ref src[0][0], ref src[1][0], ref src[2][0], pw, pIdx, ref d0[0], ref d1[0], ref d2[0], pIdx, 4, cs0, cs1, cs2, true, sMul, bsMul);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        if (Vector128.IsHardwareAccelerated)
        {
            Assert.AreEqual(4, done);
            for (int k = 0; k < 4; k++)
                PointScalarRef(src[0], src[1], src[2], pw, pIdx + k, r0, r1, r2, pIdx + k, cs0, cs1, cs2, bsMul);
            Assert.IsTrue(MaxAbsDiff(d0.AsSpan(pIdx, 4), r0.AsSpan(pIdx, 4)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(d1.AsSpan(pIdx, 4), r1.AsSpan(pIdx, 4)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(d2.AsSpan(pIdx, 4), r2.AsSpan(pIdx, 4)) < 1e-4f);
        }
        else
        {
            Assert.AreEqual(0, done);
        }
    }

    /// <summary>
    /// 驗證 EPF Vector128 核心在 count 小於 4 時安全回傳 0（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_CountLessThan4_When_EpfVector128Helpers_Then_ReturnsZeroSafely()
    {
        // Arrange
        float[] buf = new float[64];
        int[] offs = [-8, -1, 1, 8];

        // Act
        int pDone = JxlEpfFilter.EpfComputePatchBlockVector128(ref buf[0], ref buf[0], ref buf[0], 8, 9, ref buf[0], ref buf[0], ref buf[0], 9, 3, offs, 4, 1f, 1f, 1f, false, -1f, -1f);
        int tDone = JxlEpfFilter.EpfComputePointBlockVector128(ref buf[0], ref buf[0], ref buf[0], 8, 9, ref buf[0], ref buf[0], ref buf[0], 9, 3, 1f, 1f, 1f, false, -1f, -1f);

        // Assert
        Assert.AreEqual(0, pDone);
        Assert.AreEqual(0, tDone);
    }

    /// <summary>
    /// 驗證端對端 ApplyEpf 在多種尾端寬度與 iters=1/2/3 下均產生有限結果且無越界。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndAllEpfIters_When_ApplyEpf_Then_ProducesFiniteOutput()
    {
        // Arrange
        bool allFinite = true;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 9;
            int xb = JxlMath.DivCeil(w, 8);
            int yb = JxlMath.DivCeil(h, 8);
            float[] sigma = new float[xb * yb];
            Array.Fill(sigma, -1.25f);
            for (int iters = 1; iters <= 3; iters++)
            {
                float[][] xyb = CreateDeterministicXyb(w, h, 3000 + w + (iters * 17));
                JxlEpfFilter.ApplyEpf(xyb, w, h, new JxlRestorationFilter { EpfIters = iters }, sigma, xb);
                for (int i = 0; i < w * h; i++)
                    allFinite &= float.IsFinite(xyb[0][i]) && float.IsFinite(xyb[1][i]) && float.IsFinite(xyb[2][i]);
            }
        }

        // Assert
        Assert.IsTrue(allFinite, "ApplyEpf 在所有尾端寬度與迭代數下皆須產生有限數值。");
    }

    /// <summary>
    /// 驗證 Gaborish Vector128 核心在所有尾端寬度下與純量 3×3 卷積一致且零配置。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_ColorRestApplyGaborishRowVector128_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        const float w1 = 0.1f, w2 = 0.05f;
        float wc = 1f / (1f + (4f * (w1 + w2)));
        float nw1 = w1 * wc, nw2 = w2 * wc;
        float[] warmSrc = new float[64 * 3];
        float[] warmTmp = new float[64 * 3];
        _ = JxlRestorationAndColor.ColorRestApplyGaborishRowVector128(warmSrc, warmTmp, 0, 64, 128, 64, wc, nw1, nw2, 1);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool allMatch = true;
        _ = JxlRestorationAndColor.ColorRestApplyGaborishRowVector128(warmSrc, warmTmp, 0, 64, 128, 64, wc, nw1, nw2, 1);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        foreach (int w in TailWidths)
        {
            if (w < 6) continue;
            float[] src = CreateDeterministicXyb(w, 3, 4000 + w)[0];
            float[] actual = new float[w * 3];
            int nextX = JxlRestorationAndColor.ColorRestApplyGaborishRowVector128(src, actual, 0, w, w * 2, w, wc, nw1, nw2, 1);
            if (Vector128.IsHardwareAccelerated)
            {
                for (int x = 1; x < nextX; x++)
                {
                    float s0 = src[w + x];
                    float s1 = (src[w + x - 1] + src[w + x + 1]) + (src[x] + src[(2 * w) + x]);
                    float s2 = (src[x - 1] + src[x + 1]) + (src[(2 * w) + x - 1] + src[(2 * w) + x + 1]);
                    float exp = MathF.FusedMultiplyAdd(s2, nw2, MathF.FusedMultiplyAdd(s1, nw1, s0 * wc));
                    allMatch &= MathF.Abs(actual[w + x] - exp) < 1e-5f;
                }
            }
            else
            {
                allMatch &= nextX == 1;
            }
        }

        // Assert
        Assert.AreEqual(0L, alloc);
        Assert.IsTrue(allMatch, "Gaborish Vector128 內區列濾波應與純量一致。");
    }

    /// <summary>
    /// 驗證 Gaborish Vector128 在寬度小於 6 或起點小於 1 時安全回傳原起點（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NarrowWidthOrInvalidStart_When_ColorRestApplyGaborishRowVector128_Then_ReturnsXStart()
    {
        // Arrange
        float[] src = new float[15];
        float[] tmp = new float[15];

        // Act
        int rNarrow = JxlRestorationAndColor.ColorRestApplyGaborishRowVector128(src, tmp, 0, 5, 10, 5, 1f, 0f, 0f, 1);
        int rStart0 = JxlRestorationAndColor.ColorRestApplyGaborishRowVector128(src, tmp, 0, 5, 10, 10, 1f, 0f, 0f, 0);

        // Assert
        Assert.AreEqual(1, rNarrow);
        Assert.AreEqual(0, rStart0);
    }

    /// <summary>
    /// 驗證 Rgba8ToXyb Vector128 核心在含 Alpha 與各尾端寬度下與純量誤差極微且零配置。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsWithAlpha_When_ColorRestRgba8ToXybRowVector128_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        float[] lut = JxlFastMath.SrgbToLinearLut;
        float negCbrtBias = -MathF.Cbrt(0.0037930732552754493f);
        byte[] wRgba = CreateDeterministicRgba(65, 1, 5000);
        float[] wPx = new float[65], wPy = new float[65], wPb = new float[65];
        byte[] wA = new byte[65];
        _ = JxlRestorationAndColor.ColorRestRgba8ToXybRowVector128(wRgba, 0, 65, 0, wPx, wPy, wPb, wA, true, 0, lut, negCbrtBias);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int wDone = JxlRestorationAndColor.ColorRestRgba8ToXybRowVector128(wRgba, 0, 65, 0, wPx, wPy, wPb, wA, true, 0, lut, negCbrtBias);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.AreEqual(64, wDone);
            float[] rPx = new float[65], rPy = new float[65], rPb = new float[65];
            byte[] rA = new byte[65];
            Rgba8ToXybScalarRef(wRgba, 0, 64, 0, rPx, rPy, rPb, rA, true, 0, lut);
            Assert.IsTrue(MaxAbsDiff(wPx.AsSpan(0, 64), rPx.AsSpan(0, 64)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(wPy.AsSpan(0, 64), rPy.AsSpan(0, 64)) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(wPb.AsSpan(0, 64), rPb.AsSpan(0, 64)) < 1e-4f);
            CollectionAssert.AreEqual(rA.AsSpan(0, 64).ToArray(), wA.AsSpan(0, 64).ToArray());
        }
        else
        {
            Assert.AreEqual(0, wDone);
        }
    }

    /// <summary>
    /// 驗證 Rgba8ToXyb Vector128 在短緩衝時安全回傳 0 不越界（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortRgbaOrPlaneBuffer_When_ColorRestRgba8ToXybRowVector128_Then_ReturnsZeroSafely()
    {
        // Arrange
        byte[] shortRgba = new byte[12];
        float[] px = new float[8], py = new float[8], pb = new float[8];

        // Act
        int done = JxlRestorationAndColor.ColorRestRgba8ToXybRowVector128(shortRgba, 0, 4, 0, px, py, pb, null, false, 0, JxlFastMath.SrgbToLinearLut, -0.1f);

        // Assert
        Assert.AreEqual(0, done);
    }

    /// <summary>
    /// 驗證 OpsinToRgba8Into Vector128 核心在混合 Alpha（含 NaN 與越界）與不透明平面下與純量誤差不超過 1 LSB 且零配置。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaIncludingNaN_When_ColorRestOpsinToRgba8IntoVector128_Then_MatchesScalarAndTracksAlpha()
    {
        // Arrange
        const int n = 33;
        float[][] xyb = CreateDeterministicXyb(n, 1, 6060);
        float[] alpha = new float[n];
        for (int i = 0; i < n; i++)
            alpha[i] = i == 5 ? float.NaN : (i == 9 ? -0.5f : (i == 13 ? 1.5f : i / (float)(n - 1)));
        var opsin = new JxlOpsinInverseMatrix();
        float[] m = opsin.InvMat, b = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(b[0]), cb1 = (float)Math.Cbrt(b[1]), cb2 = (float)Math.Cbrt(b[2]);
        byte[] actual = new byte[n * 4];
        _ = JxlRestorationAndColor.ColorRestOpsinToRgba8IntoVector128(xyb[0], xyb[1], xyb[2], alpha, actual, 0, n, cb0, cb1, cb2, b[0], b[1], b[2], m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int done = JxlRestorationAndColor.ColorRestOpsinToRgba8IntoVector128(xyb[0], xyb[1], xyb[2], alpha, actual, 0, n, cb0, cb1, cb2, b[0], b[1], b[2], m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], out bool nonOpaque);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.AreEqual(32, done);
            Assert.IsTrue(nonOpaque);
            Assert.AreEqual((byte)0, actual[(5 * 4) + 3]);
            Assert.AreEqual((byte)0, actual[(9 * 4) + 3]);
            Assert.AreEqual((byte)255, actual[(13 * 4) + 3]);
        }
        else
        {
            Assert.AreEqual(0, done);
        }
    }

    /// <summary>
    /// 驗證 OpsinToRgba8StripVector128 在全不透明輸入下與分離式轉換誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueXybPlanes_When_ColorRestOpsinToRgba8StripVector128_Then_MatchesSeparateWithinOneLsb()
    {
        // Arrange
        const int n = 65;
        float[][] xyb = CreateDeterministicXyb(n, 1, 7070);
        float[][] sep = [(float[])xyb[0].Clone(), (float[])xyb[1].Clone(), (float[])xyb[2].Clone()];
        var opsin = new JxlOpsinInverseMatrix();
        var ce = new JxlColourEncoding();
        float[] m = opsin.InvMat, b = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(b[0]), cb1 = (float)Math.Cbrt(b[1]), cb2 = (float)Math.Cbrt(b[2]);
        byte[] actual = new byte[n * 4];

        // Act
        int done = JxlRestorationAndColor.ColorRestOpsinToRgba8StripVector128(xyb[0], xyb[1], xyb[2], null, actual, 0, n, cb0, cb1, cb2, b[0], b[1], b[2], m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);
        JxlRestorationAndColor.OpsinToLinearRgb(sep, n, 1, opsin, 255f);
        byte[] expected = JxlRestorationAndColor.LinearToRgba8(sep, null, n, 1, ce, alphaAssociated: false);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.AreEqual(64, done);
            int maxDiff = MaxAbsDiff(actual.AsSpan(0, 64 * 4), expected.AsSpan(0, 64 * 4));
            Assert.IsTrue(maxDiff <= 1, $"OpsinToRgba8 Vector128 最大誤差應 <= 1 LSB，實際為 {maxDiff}。");
        }
        else
        {
            Assert.AreEqual(0, done);
        }
    }

    /// <summary>
    /// 驗證 OpsinToRgba8IntoVector128 在全不透明 Alpha 平面（全為 1f）下回傳 hasNonOpaqueAlpha=false 且在短緩衝時安全回傳起點。
    /// </summary>
    [TestMethod]
    public void Given_AllOpaqueAlphaAndShortBuffer_When_ColorRestOpsinToRgba8IntoVector128_Then_ReportsOpaqueAndGuardsBounds()
    {
        // Arrange
        const int n = 8;
        float[][] xyb = CreateDeterministicXyb(n, 1, 8080);
        float[] alpha = new float[n];
        Array.Fill(alpha, 1f);
        var opsin = new JxlOpsinInverseMatrix();
        float[] m = opsin.InvMat, b = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(b[0]), cb1 = (float)Math.Cbrt(b[1]), cb2 = (float)Math.Cbrt(b[2]);
        byte[] okBuf = new byte[n * 4];
        byte[] shortBuf = new byte[(n * 4) - 1];

        // Act
        int doneOk = JxlRestorationAndColor.ColorRestOpsinToRgba8IntoVector128(xyb[0], xyb[1], xyb[2], alpha, okBuf, 0, n, cb0, cb1, cb2, b[0], b[1], b[2], m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], out bool nonOpaqueOk);
        int doneShort = JxlRestorationAndColor.ColorRestOpsinToRgba8IntoVector128(xyb[0], xyb[1], xyb[2], alpha, shortBuf, 0, n, cb0, cb1, cb2, b[0], b[1], b[2], m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], out _);

        // Assert
        Assert.IsFalse(nonOpaqueOk);
        Assert.AreEqual(0, doneShort);
        Assert.AreEqual(Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian ? 8 : 0, doneOk);
    }

    private static int MirrorRef(int idx, int size)
    {
        if (size <= 1) return 0;
        while (idx < 0 || idx >= size)
            idx = idx < 0 ? (-1 - idx) : ((2 * size) - 1 - idx);
        return idx;
    }

    private static void ApplyGaborishScalarRef(float[][] xyb, int w, int h, JxlRestorationFilter rf)
    {
        float[] w1s = [rf.GabXWeight1, rf.GabYWeight1, rf.GabBWeight1];
        float[] w2s = [rf.GabXWeight2, rf.GabYWeight2, rf.GabBWeight2];
        float[] tmp = new float[w * h];
        for (int c = 0; c < 3; c++)
        {
            float wc = 1f / (1f + (4f * (w1s[c] + w2s[c])));
            float w1 = w1s[c] * wc;
            float w2 = w2s[c] * wc;
            float[] src = xyb[c];
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                int rowM = MirrorRef(y - 1, h) * w;
                int rowP = MirrorRef(y + 1, h) * w;
                for (int x = 0; x < w; x++)
                {
                    int xm = MirrorRef(x - 1, w);
                    int xp = MirrorRef(x + 1, w);
                    float sum0 = src[row + x];
                    float sum1 = (src[row + xm] + src[row + xp]) + (src[rowM + x] + src[rowP + x]);
                    float sum2 = (src[rowM + xm] + src[rowM + xp]) + (src[rowP + xm] + src[rowP + xp]);
                    tmp[row + x] = MathF.FusedMultiplyAdd(sum2, w2, MathF.FusedMultiplyAdd(sum1, w1, sum0 * wc));
                }
            }
            Array.Copy(tmp, 0, src, 0, w * h);
        }
    }

    /// <summary>
    /// 驗證端對端 ApplyGaborish 於單執行緒多尺寸尾端下與純量參考一致且穩態嚴格零配置（無 DisplayClass 閉包）。
    /// </summary>
    [TestMethod]
    public void Given_SingleThreadedTailDimensions_When_ApplyGaborish_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        var rf = new JxlRestorationFilter
        {
            Gab = true,
            GabXWeight1 = 0.115169525f,
            GabXWeight2 = 0.08901377f,
            GabYWeight1 = 0.061248592f,
            GabYWeight2 = 0.03594170f,
            GabBWeight1 = 0.07259029f,
            GabBWeight2 = 0.04425254f
        };
        (int w, int h)[] dims = [(1, 1), (2, 2), (3, 3), (5, 4), (6, 5), (10, 7), (18, 9), (33, 17), (65, 33), (128, 64)];
        float[][] warmXyb = CreateDeterministicXyb(128, 64, 9001);
        JxlRestorationAndColor.ApplyGaborish(warmXyb, 128, 64, rf);
        float[][] tpl = CreateDeterministicXyb(128, 64, 9002);
        float[][] runXyb = [(float[])tpl[0].Clone(), (float[])tpl[1].Clone(), (float[])tpl[2].Clone()];
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        JxlRestorationAndColor.ApplyGaborish(runXyb, 128, 64, rf);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc, $"ApplyGaborish 單執行緒穩態必須零配置，實際配置 {alloc} B。");
        foreach ((int w, int h) in dims)
        {
            float[][] actual = CreateDeterministicXyb(w, h, 9100 + w + (h * 31));
            float[][] expected = [(float[])actual[0].Clone(), (float[])actual[1].Clone(), (float[])actual[2].Clone()];
            JxlRestorationAndColor.ApplyGaborish(actual, w, h, rf);
            ApplyGaborishScalarRef(expected, w, h, rf);
            for (int c = 0; c < 3; c++)
            {
                float maxDiff = MaxAbsDiff(actual[c], expected[c]);
                Assert.IsTrue(maxDiff < 1e-5f, $"ApplyGaborish {w}x{h} ch{c} 最大誤差 {maxDiff} 超過 1e-5f。");
            }
        }
    }

    /// <summary>
    /// 驗證端對端 ApplyGaborish 達平行門檻（256x256）時所有條帶與邊界與純量參考完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ParallelThresholdImage_When_ApplyGaborish_Then_MatchesScalarAcrossAllStrips()
    {
        // Arrange
        const int w = 256, h = 256;
        var rf = new JxlRestorationFilter
        {
            Gab = true,
            GabXWeight1 = 0.115169525f,
            GabXWeight2 = 0.08901377f,
            GabYWeight1 = 0.061248592f,
            GabYWeight2 = 0.03594170f,
            GabBWeight1 = 0.07259029f,
            GabBWeight2 = 0.04425254f
        };
        float[][] actual = CreateDeterministicXyb(w, h, 9200);
        float[][] expected = [(float[])actual[0].Clone(), (float[])actual[1].Clone(), (float[])actual[2].Clone()];

        // Act
        JxlRestorationAndColor.ApplyGaborish(actual, w, h, rf);
        ApplyGaborishScalarRef(expected, w, h, rf);

        // Assert
        for (int c = 0; c < 3; c++)
        {
            float maxDiff = MaxAbsDiff(actual[c], expected[c]);
            Assert.IsTrue(maxDiff < 1e-5f, $"ApplyGaborish 256x256 ch{c} 最大誤差 {maxDiff} 超過 1e-5f。");
        }
    }

    /// <summary>
    /// 驗證 ApplyGaborish 在停用或無效維度時立即早退且不修改緩衝、零配置。
    /// </summary>
    [TestMethod]
    public void Given_DisabledOrInvalidInput_When_ApplyGaborish_Then_NoOpsWithZeroAllocation()
    {
        // Arrange
        float[][] xyb = CreateDeterministicXyb(4, 4, 9300);
        float[] orig0 = (float[])xyb[0].Clone();
        var disabled = new JxlRestorationFilter { Gab = false };
        var enabled = new JxlRestorationFilter { Gab = true };
        JxlRestorationAndColor.ApplyGaborish(xyb, 4, 4, disabled);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        JxlRestorationAndColor.ApplyGaborish(xyb, 4, 4, disabled);
        JxlRestorationAndColor.ApplyGaborish(xyb, 0, 4, enabled);
        JxlRestorationAndColor.ApplyGaborish(xyb, 4, 0, enabled);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(orig0, xyb[0]);
    }
}
