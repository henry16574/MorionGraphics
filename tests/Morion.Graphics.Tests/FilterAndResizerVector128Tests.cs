using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// Stage 2 Wave A 跨平台 <see cref="System.Runtime.Intrinsics.Vector128{T}"/> 濾鏡與縮放核心
/// （ColorMatrix、Morphology、Lighting、ImageResizer Bilinear/Bicubic）等價性、邊界防禦與零配置單元測試。
/// </summary>
[TestClass]
public sealed class FilterAndResizerVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static byte[] CreateRgbaPattern(int pixelCount, int seed, bool mixedAlpha = true)
    {
        byte[] buf = new byte[pixelCount * 4];
        var rng = new Random(seed);
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            buf[o] = (byte)rng.Next(0, 256);
            buf[o + 1] = (byte)rng.Next(0, 256);
            buf[o + 2] = (byte)rng.Next(0, 256);
            if (!mixedAlpha)
                buf[o + 3] = 255;
            else
                buf[o + 3] = (i % 4) switch
                {
                    0 => 255,
                    1 => 0,
                    2 => (byte)rng.Next(1, 255),
                    _ => (byte)rng.Next(0, 256)
                };
        }
        return buf;
    }

    private static int MaxAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int length)
    {
        int maxDiff = 0;
        for (int i = 0; i < length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > maxDiff) maxDiff = d;
        }
        return maxDiff;
    }

    private static bool ColorMatrixScalarReference(byte[] s, byte[] dst, int rowStart, int pixelCount, float[] m)
    {
        float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = (m[4] * 255f) + 0.5f;
        float m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8], m9 = (m[9] * 255f) + 0.5f;
        float m10 = m[10], m11 = m[11], m12 = m[12], m13 = m[13], m14 = (m[14] * 255f) + 0.5f;
        float m15 = m[15], m16 = m[16], m17 = m[17], m18 = m[18], m19 = (m[19] * 255f) + 0.5f;
        int alphaAnd = 0xFF;
        for (int i = 0; i < pixelCount; i++)
        {
            int o = rowStart + (i << 2);
            float r0 = s[o], g0 = s[o + 1], b0 = s[o + 2], a0 = s[o + 3];
            byte da = (byte)Math.Clamp((m15 * r0) + (m16 * g0) + (m17 * b0) + (m18 * a0) + m19, 0f, 255f);
            dst[o] = (byte)Math.Clamp((m0 * r0) + (m1 * g0) + (m2 * b0) + (m3 * a0) + m4, 0f, 255f);
            dst[o + 1] = (byte)Math.Clamp((m5 * r0) + (m6 * g0) + (m7 * b0) + (m8 * a0) + m9, 0f, 255f);
            dst[o + 2] = (byte)Math.Clamp((m10 * r0) + (m11 * g0) + (m12 * b0) + (m13 * a0) + m14, 0f, 255f);
            dst[o + 3] = da;
            alphaAnd &= da;
        }
        return alphaAnd != 0xFF;
    }

    private static void MorphologyScalarReference(byte[] src, byte[] dst, int w, int h, int rX, int rY, bool dilate)
    {
        byte[] mid = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - rX), x1 = Math.Min(w - 1, x + rX);
                for (int c = 0; c < 4; c++)
                {
                    byte best = src[((y * w) + x0) * 4 + c];
                    for (int sx = x0 + 1; sx <= x1; sx++)
                    {
                        byte v = src[((y * w) + sx) * 4 + c];
                        best = dilate ? Math.Max(best, v) : Math.Min(best, v);
                    }
                    mid[((y * w) + x) * 4 + c] = best;
                }
            }
        }
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - rY), y1 = Math.Min(h - 1, y + rY);
            for (int x = 0; x < w; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    byte best = mid[((y0 * w) + x) * 4 + c];
                    for (int sy = y0 + 1; sy <= y1; sy++)
                    {
                        byte v = mid[((sy * w) + x) * 4 + c];
                        best = dilate ? Math.Max(best, v) : Math.Min(best, v);
                    }
                    dst[((y * w) + x) * 4 + c] = best;
                }
            }
        }
    }

    private static void DistantDiffuseRowScalarReference(
        byte[] s, byte[] dst, int w, int h, int y, float gradScale, Point3F l, float rScale, float gScale, float bScale)
    {
        int stride = w * 4;
        int rowOff = y * stride;
        int topOff = Math.Max(0, y - 1) * stride;
        int botOff = Math.Min(h - 1, y + 1) * stride;
        for (int x = 0; x < w; x++)
        {
            int xL = x > 0 ? x - 1 : 0;
            int xR = x + 1 < w ? x + 1 : w - 1;
            float aL = s[rowOff + (xL * 4) + 3];
            float aR = s[rowOff + (xR * 4) + 3];
            float aT = s[topOff + (x * 4) + 3];
            float aB = s[botOff + (x * 4) + 3];
            float nx = gradScale * (aR - aL);
            float ny = gradScale * (aB - aT);
            float invLen = 1f / MathF.Sqrt((nx * nx) + (ny * ny) + 1f);
            float ndl = MathF.Max(0f, ((nx * l.X) + (ny * l.Y) + l.Z) * invLen);
            int di = rowOff + (x * 4);
            dst[di] = (byte)Math.Clamp(MathF.Round(ndl * rScale), 0f, 255f);
            dst[di + 1] = (byte)Math.Clamp(MathF.Round(ndl * gScale), 0f, 255f);
            dst[di + 2] = (byte)Math.Clamp(MathF.Round(ndl * bScale), 0f, 255f);
            dst[di + 3] = 255;
        }
    }

    /// <summary>
    /// 驗證 ColorMatrix 跨平台 Vector128 路徑於全尾端寬度（0..65）及混合 Alpha 像素下與純量偏差小於等於 1 LSB 且 Alpha 追蹤正確。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndMixedAlpha_When_ApplyColorMatrixVector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        float[] matrix =
        [
            0.9f, 0.2f, -0.1f, 0.05f, 0.02f,
            -0.15f, 1.1f, 0.1f, -0.05f, -0.03f,
            0.05f, -0.2f, 1.05f, 0.1f, 0.04f,
            0f, 0.05f, -0.05f, 0.95f, 0.01f
        ];
        int maxDiff = 0;
        bool alphaMismatch = false;

        // Act
        foreach (int w in TailWidths)
        {
            byte[] src = CreateRgbaPattern(w, 100 + w);
            byte[] expected = new byte[src.Length];
            byte[] actual = new byte[src.Length];
            bool expAlpha = ColorMatrixScalarReference(src, expected, 0, w, matrix);
            ImageFilter.ApplyColorMatrixVector128(src, actual, 0, w, matrix, out bool actAlpha);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(expected, actual, src.Length));
            if (expAlpha != actAlpha) alphaMismatch = true;
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}.");
        Assert.IsFalse(alphaMismatch);
    }

    /// <summary>
    /// 驗證 ColorMatrix 遇到 NaN/Infinity 矩陣權重時會安全退回純量路徑且不拋出例外或破壞輸出。
    /// </summary>
    [TestMethod]
    public void Given_NanAndInfinityColorMatrix_When_ApplyColorMatrixSimd_Then_FallsBackToScalarBitExact()
    {
        // Arrange
        byte[] src = CreateRgbaPattern(33, seed: 201);
        byte[] expected = new byte[src.Length];
        byte[] actual = new byte[src.Length];
        float[] matrix =
        [
            float.NaN, 0f, 0f, 0f, 0f,
            0f, float.PositiveInfinity, 0f, 0f, 0f,
            0f, 0f, float.NegativeInfinity, 0f, 0f,
            0f, 0f, 0f, 1f, 0f
        ];
        bool expAlpha = ColorMatrixScalarReference(src, expected, 0, 33, matrix);

        // Act
        ImageFilter.ApplyColorMatrixSimd(src, actual, 0, 33, matrix, out bool actAlpha);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
        Assert.AreEqual(expAlpha, actAlpha);
    }

    /// <summary>
    /// 驗證 ColorMatrix 緩衝區不足時於向量讀取前即拋出 ArgumentOutOfRangeException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortDestinationBuffer_When_ApplyColorMatrixVector128_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] src = CreateRgbaPattern(8, seed: 202);
        byte[] shortDst = new byte[12];
        float[] matrix = new float[20];

        // Act
        Action act = () => ImageFilter.ApplyColorMatrixVector128(src, shortDst, 0, 8, matrix, out _);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 Morphology 膨脹與侵蝕（含水平與垂直 Vector128 路徑）於全尾端寬度皆與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Given_TailWidths_When_MorphologyVector128_Then_MatchesScalarBitExact(bool dilate)
    {
        // Arrange
        int maxDiff = 0;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 9;
            byte[] src = CreateRgbaPattern(w * h, seed: 300 + w + (dilate ? 0 : 1000));
            byte[] expected = new byte[w * h * 4];
            byte[] mid = new byte[w * h * 4];
            byte[] actual = new byte[w * h * 4];
            MorphologyScalarReference(src, expected, w, h, rX: 2, rY: 2, dilate);
            for (int y = 0; y < h; y++)
                ImageFilter.MorphologyHorizontalRowVector128(src, mid, w, y * w * 4, rX: 2, dilate);
            for (int y = 0; y < h; y++)
                ImageFilter.MorphologyVerticalRowVector128(mid, actual, h, w * 4, y, rY: 2, dilate);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(expected, actual, expected.Length));
        }

        // Assert
        Assert.AreEqual(0, maxDiff);
    }

    /// <summary>
    /// 驗證 Morphology 就地寫入（dst 與 src 指向同一個陣列）時不會互相覆寫污染，結果與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_AliasedInPlaceBuffer_When_ProcessMorphologySimdInto_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int w = 33, h = 11;
        byte[] srcBytes = CreateRgbaPattern(w * h, seed: 309);
        byte[] expected = new byte[srcBytes.Length];
        MorphologyScalarReference(srcBytes, expected, w, h, rX: 3, rY: 0, dilate: true);
        byte[] inPlace = (byte[])srcBytes.Clone();
        var srcImg = new RgbaImage(w, h, inPlace, hasNonOpaqueAlpha: true);

        // Act
        ImageFilter.ProcessMorphologySimdInto(srcImg, inPlace, rx: 3, ry: 0, dilate: true);

        // Assert
        CollectionAssert.AreEqual(expected, inPlace);
    }

    /// <summary>
    /// 驗證 Lighting 平行光漫射跨平台 Vector128 路徑於全尾端寬度（0..65）與純量完全一致（&lt;= 1 LSB）。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_ProcessDistantDiffuseRowVector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int h = 5;
        var light = new Point3F(0.45f, -0.55f, 0.7035624f);
        int maxDiff = 0;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            byte[] src = CreateRgbaPattern(w * h, seed: 400 + w);
            byte[] expected = new byte[src.Length];
            byte[] actual = new byte[src.Length];
            for (int y = 0; y < h; y++)
            {
                DistantDiffuseRowScalarReference(src, expected, w, h, y, -2f / 255f, light, 230f, 195f, 160f);
                ImageFilter.ProcessDistantDiffuseRowVector128ForTest(src, actual, w, h, y, -2f / 255f, light, 230f, 195f, 160f);
            }
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(expected, actual, expected.Length));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}.");
    }

    /// <summary>
    /// 驗證 Lighting 平行光漫射遇到 NaN 光源或梯度參數時安全退回純量路徑且不拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_NanLightParameters_When_ProcessDistantDiffuseRowForTest_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int w = 33, h = 3;
        byte[] src = CreateRgbaPattern(w * h, seed: 411);
        byte[] expected = new byte[src.Length];
        byte[] actual = new byte[src.Length];
        var nanLight = new Point3F(float.NaN, 0.5f, 0.5f);
        DistantDiffuseRowScalarReference(src, expected, w, h, 1, -1f / 255f, nanLight, 255f, 255f, 255f);

        // Act
        ImageFilter.ProcessDistantDiffuseRowForTest(src, actual, w, h, 1, -1f / 255f, nanLight, 255f, 255f, 255f);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證雙線性不透明跨平台 2-px Vector128 路徑於全尾端寬度（0..65）及邊界權重（0..256）皆與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndBoundaryWeights_When_RenderBilinearOpaqueRowVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int srcW = 32;
        byte[] src = CreateRgbaPattern(srcW * 2, seed: 501, mixedAlpha: false);
        int maxDiff = 0;

        // Act
        foreach (int tw in TailWidths)
        {
            int[] x0 = new int[tw];
            int[] x1 = new int[tw];
            int[] wx = new int[tw];
            for (int i = 0; i < tw; i++)
            {
                x0[i] = i % srcW;
                x1[i] = Math.Min(srcW - 1, x0[i] + 1);
                wx[i] = i == 0 ? 0 : (i == tw - 1 ? 256 : ((i * 73) & 255));
            }
            byte[] expected = new byte[tw * 4];
            byte[] actual = new byte[tw * 4];
            int wy = 193, wy0 = 63;
            for (int x = 0; x < tw; x++)
            {
                int wx0 = 256 - wx[x];
                int w00 = wx0 * wy0, w10 = wx[x] * wy0, w01 = wx0 * wy, w11 = wx[x] * wy;
                int i00 = x0[x] << 2, i10 = x1[x] << 2, i01 = (srcW * 4) + i00, i11 = (srcW * 4) + i10;
                int di = x << 2;
                expected[di] = (byte)(((src[i00] * w00) + (src[i10] * w10) + (src[i01] * w01) + (src[i11] * w11) + 32768) >> 16);
                expected[di + 1] = (byte)(((src[i00 + 1] * w00) + (src[i10 + 1] * w10) + (src[i01 + 1] * w01) + (src[i11 + 1] * w11) + 32768) >> 16);
                expected[di + 2] = (byte)(((src[i00 + 2] * w00) + (src[i10 + 2] * w10) + (src[i01 + 2] * w01) + (src[i11 + 2] * w11) + 32768) >> 16);
                expected[di + 3] = 255;
            }
            ImageResizer.RenderBilinearOpaqueRowVector128(src, 0, srcW * 4, actual, 0, tw, x0, x1, wx, wy, wy0);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(expected, actual, expected.Length));
        }

        // Assert
        Assert.AreEqual(0, maxDiff);
    }

    /// <summary>
    /// 驗證 Bicubic 水平（不透明與含 Alpha 預乘）及垂直（不透明與含 Alpha）跨平台 Vector128 路徑與純量誤差小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndMixedAlpha_When_BicubicVector128Rows_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int srcW = 24;
        byte[] srcAlpha = CreateRgbaPattern(srcW * 4, seed: 601, mixedAlpha: true);
        byte[] srcOpaque = CreateRgbaPattern(srcW * 4, seed: 602, mixedAlpha: false);
        float w0 = -0.0625f, w1 = 0.5625f, w2 = 0.5625f, w3 = -0.0625f;
        int maxDiff = 0;

        // Act
        foreach (int tw in TailWidths)
        {
            if (tw == 0) continue;
            int[] sxOff = new int[tw * 4];
            float[] wx = new float[tw * 4];
            for (int x = 0; x < tw; x++)
            {
                int xo = x << 2;
                int baseX = x % srcW;
                sxOff[xo] = Math.Clamp(baseX - 1, 0, srcW - 1) << 2;
                sxOff[xo + 1] = baseX << 2;
                sxOff[xo + 2] = Math.Clamp(baseX + 1, 0, srcW - 1) << 2;
                sxOff[xo + 3] = Math.Clamp(baseX + 2, 0, srcW - 1) << 2;
                wx[xo] = w0; wx[xo + 1] = w1; wx[xo + 2] = w2; wx[xo + 3] = w3;
            }
            int rowFloats = tw * 4;
            float[] ringO = new float[4 * rowFloats];
            float[] ringA = new float[4 * rowFloats];
            for (int r = 0; r < 4; r++)
            {
                ImageResizer.RenderBicubicHorizontalOpaqueRowVector128(srcOpaque, r * srcW * 4, ringO, r * rowFloats, tw, sxOff, wx);
                ImageResizer.RenderBicubicHorizontalAlphaRowVector128(srcAlpha, r * srcW * 4, ringA, r * rowFloats, tw, sxOff, wx);
            }
            byte[] dstOV = new byte[tw * 4], dstOS = new byte[tw * 4];
            byte[] dstAV = new byte[tw * 4], dstAS = new byte[tw * 4];
            ImageResizer.RenderBicubicVerticalOpaqueRowVector128(ringO, rowFloats, dstOV, 0, tw, 0, 1, 2, 3, w0, w1, w2, w3);
            ImageResizer.RenderBicubicVerticalOpaqueRow(ringO, rowFloats, dstOS, 0, tw, 0, 1, 2, 3, w0, w1, w2, w3);
            ImageResizer.RenderBicubicVerticalRowVector128(ringA, dstAV, tw, 0, 0, 1, 2, 3, w0, w1, w2, w3);
            ImageResizer.RenderBicubicVerticalRow(ringA, dstAS, tw, 0, 0, 1, 2, 3, w0, w1, w2, w3);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(dstOV, dstOS, dstOV.Length));
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(dstAV, dstAS, dstAV.Length));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}.");
    }

    /// <summary>
    /// 驗證 Bicubic 垂直（含 Alpha）於 NaN 權重下安全退回純量路徑且輸出透明零像素，不拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_NanWeights_When_RenderBicubicVerticalRowVector128_Then_ReturnsAlphaTrueAndZeroPixels()
    {
        // Arrange
        const int tw = 8;
        float[] ring = new float[4 * tw * 4];
        Array.Fill(ring, 128f);
        byte[] dst = new byte[tw * 4];
        Array.Fill(dst, (byte)99);

        // Act
        bool hasAlpha = ImageResizer.RenderBicubicVerticalRowVector128(ring, dst, tw, 0, 0, 1, 2, 3, float.NaN, 0.5f, 0.5f, 0f);

        // Assert
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.All(static b => b == 0));
    }

    /// <summary>
    /// 驗證全部 Wave A 跨平台 Vector128 核心於 JIT 暖機後執行時，託管堆積配置量嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpVector128Kernels_When_Invoked_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 65, h = 4;
        byte[] src = CreateRgbaPattern(w * h, seed: 777);
        byte[] dst = new byte[src.Length];
        float[] mat = new float[20];
        mat[0] = 1f; mat[6] = 1f; mat[12] = 1f; mat[18] = 1f;
        int[] x0 = new int[w], x1 = new int[w], wx = new int[w], sxOff = new int[w * 4];
        float[] wxF = new float[w * 4], ring = new float[4 * w * 4];
        for (int i = 0; i < w; i++) { x0[i] = i; x1[i] = Math.Min(w - 1, i + 1); wx[i] = 128; sxOff[i * 4] = i * 4; wxF[i * 4] = 1f; }
        var light = new Point3F(0f, 0f, 1f);

        ImageFilter.ApplyColorMatrixVector128(src, dst, 0, w, mat, out _);
        ImageFilter.MorphologyHorizontalRowVector128(src, dst, w, 0, 2, true);
        ImageFilter.MorphologyVerticalRowVector128(src, dst, h, w * 4, 1, 1, false);
        ImageFilter.ProcessDistantDiffuseRowVector128ForTest(src, dst, w, h, 1, -1f / 255f, light, 255f, 255f, 255f);
        ImageResizer.RenderBilinearOpaqueRowVector128(src, 0, w * 4, dst, 0, w, x0, x1, wx, 128, 128);
        ImageResizer.RenderBicubicHorizontalOpaqueRowVector128(src, 0, ring, 0, w, sxOff, wxF);
        ImageResizer.RenderBicubicHorizontalAlphaRowVector128(src, 0, ring, 0, w, sxOff, wxF);
        ImageResizer.RenderBicubicVerticalOpaqueRowVector128(ring, w * 4, dst, 0, w, 0, 1, 2, 3, 0.25f, 0.25f, 0.25f, 0.25f);
        ImageResizer.RenderBicubicVerticalRowVector128(ring, dst, w, 0, 0, 1, 2, 3, 0.25f, 0.25f, 0.25f, 0.25f);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageFilter.ApplyColorMatrixVector128(src, dst, 0, w, mat, out _);
        ImageFilter.MorphologyHorizontalRowVector128(src, dst, w, 0, 2, true);
        ImageFilter.MorphologyVerticalRowVector128(src, dst, h, w * 4, 1, 1, false);
        ImageFilter.ProcessDistantDiffuseRowVector128ForTest(src, dst, w, h, 1, -1f / 255f, light, 255f, 255f, 255f);
        ImageResizer.RenderBilinearOpaqueRowVector128(src, 0, w * 4, dst, 0, w, x0, x1, wx, 128, 128);
        ImageResizer.RenderBicubicHorizontalOpaqueRowVector128(src, 0, ring, 0, w, sxOff, wxF);
        ImageResizer.RenderBicubicHorizontalAlphaRowVector128(src, 0, ring, 0, w, sxOff, wxF);
        ImageResizer.RenderBicubicVerticalOpaqueRowVector128(ring, w * 4, dst, 0, w, 0, 1, 2, 3, 0.25f, 0.25f, 0.25f, 0.25f);
        ImageResizer.RenderBicubicVerticalRowVector128(ring, dst, w, 0, 0, 1, 2, 3, 0.25f, 0.25f, 0.25f, 0.25f);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證 Morphology 目標緩衝區長度小於影像大小時於 SIMD 讀寫前拋出 ArgumentOutOfRangeException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortDestinationBuffer_When_ProcessMorphologySimdInto_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] srcBytes = CreateRgbaPattern(16 * 4, seed: 801);
        var srcImg = new RgbaImage(16, 4, srcBytes, hasNonOpaqueAlpha: true);
        byte[] shortDst = new byte[16 * 4];

        // Act
        Action act = () => ImageFilter.ProcessMorphologySimdInto(srcImg, shortDst, rx: 1, ry: 1, dilate: true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 ColorMatrix 自動分派路徑（AVX-512F / AVX2 / Vector128 / Scalar）於全尾端寬度皆與純量誤差小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_ApplyColorMatrixSimdAutoDispatch_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        float[] matrix =
        [
            1.1f, -0.1f, 0.05f, 0f, 0.01f,
            0.05f, 0.95f, -0.05f, 0f, -0.01f,
            -0.05f, 0.1f, 1.02f, 0f, 0.02f,
            0f, 0f, 0f, 1f, 0f
        ];
        int maxDiff = 0;

        // Act
        foreach (int w in TailWidths)
        {
            byte[] src = CreateRgbaPattern(w, 810 + w);
            byte[] expected = new byte[src.Length];
            byte[] actual = new byte[src.Length];
            ColorMatrixScalarReference(src, expected, 0, w, matrix);
            ImageFilter.ApplyColorMatrixSimd(src, actual, 0, w, matrix, out _);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(expected, actual, src.Length));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, actual {maxDiff}.");
    }

    /// <summary>
    /// 驗證雙線性不透明自動分派路徑（AVX-512F / AVX2 / Vector128 / Scalar）與 2-px Vector128 核心完全位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_RenderBilinearOpaqueRowAutoDispatch_Then_MatchesVector128BitExact()
    {
        // Arrange
        const int srcW = 32;
        byte[] src = CreateRgbaPattern(srcW * 2, seed: 820, mixedAlpha: false);
        int maxDiff = 0;

        // Act
        foreach (int tw in TailWidths)
        {
            int[] x0 = new int[tw], x1 = new int[tw], wx = new int[tw];
            for (int i = 0; i < tw; i++)
            {
                x0[i] = i % srcW;
                x1[i] = Math.Min(srcW - 1, x0[i] + 1);
                wx[i] = (i * 53) & 255;
            }
            byte[] autoDst = new byte[tw * 4];
            byte[] v128Dst = new byte[tw * 4];
            ImageResizer.RenderBilinearOpaqueRow(src, 0, srcW * 4, autoDst, 0, tw, x0, x1, wx, 141, 115);
            ImageResizer.RenderBilinearOpaqueRowVector128(src, 0, srcW * 4, v128Dst, 0, tw, x0, x1, wx, 141, 115);
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(autoDst, v128Dst, autoDst.Length));
        }

        // Assert
        Assert.AreEqual(0, maxDiff);
    }

    /// <summary>
    /// 驗證零寬度輸入於所有 ImageResizer 與 Lighting 跨平台核心皆提前安全返回而不拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_ZeroWidth_When_WaveAKernelsInvoked_Then_ReturnSafelyWithoutMutation()
    {
        // Arrange
        byte[] src = [1, 2, 3, 255];
        byte[] dst = [42, 42, 42, 42];
        float[] ring = [1f, 2f, 3f, 255f];

        // Act
        ImageFilter.ProcessDistantDiffuseRowVector128ForTest(src, dst, 0, 1, 0, -1f, new Point3F(0f, 0f, 1f), 255f, 255f, 255f);
        ImageResizer.RenderBilinearOpaqueRowVector128(src, 0, 0, dst, 0, 0, [], [], [], 128, 128);
        ImageResizer.RenderBicubicHorizontalOpaqueRowVector128(src, 0, ring, 0, 0, [], []);
        ImageResizer.RenderBicubicHorizontalAlphaRowVector128(src, 0, ring, 0, 0, [], []);
        ImageResizer.RenderBicubicVerticalOpaqueRowVector128(ring, 0, dst, 0, 0, 0, 0, 0, 0, 0.25f, 0.25f, 0.25f, 0.25f);
        bool hasAlpha = ImageResizer.RenderBicubicVerticalRowVector128(ring, dst, 0, 0, 0, 0, 0, 0, 0.25f, 0.25f, 0.25f, 0.25f);

        // Assert
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(new byte[] { 42, 42, 42, 42 }, dst);
    }

    /// <summary>
    /// 驗證 Morphology 僅垂直方向就地寫入（dst 與 src 為同一陣列）時不互相覆寫污染，結果與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_AliasedInPlaceVerticalBuffer_When_ProcessMorphologySimdInto_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int w = 17, h = 15;
        byte[] srcBytes = CreateRgbaPattern(w * h, seed: 830);
        byte[] expected = new byte[srcBytes.Length];
        MorphologyScalarReference(srcBytes, expected, w, h, rX: 0, rY: 3, dilate: false);
        byte[] inPlace = (byte[])srcBytes.Clone();
        var srcImg = new RgbaImage(w, h, inPlace, hasNonOpaqueAlpha: true);

        // Act
        ImageFilter.ProcessMorphologySimdInto(srcImg, inPlace, rx: 0, ry: 3, dilate: false);

        // Assert
        CollectionAssert.AreEqual(expected, inPlace);
    }

    /// <summary>
    /// 驗證 Bicubic 垂直不透明核心於 NaN 權重下安全退回純量路徑且輸出不透明黑像素（0xFF000000）。
    /// </summary>
    [TestMethod]
    public void Given_NanWeights_When_RenderBicubicVerticalOpaqueRowVector128_Then_OutputsOpaqueBlack()
    {
        // Arrange
        const int tw = 8;
        float[] ring = new float[4 * tw * 4];
        Array.Fill(ring, 128f);
        byte[] dst = new byte[tw * 4];
        byte[] expected = new byte[tw * 4];
        for (int i = 0; i < tw; i++) expected[(i * 4) + 3] = 255;

        // Act
        ImageResizer.RenderBicubicVerticalOpaqueRowVector128(ring, tw * 4, dst, 0, tw, 0, 1, 2, 3, float.NaN, 0.5f, 0.5f, 0f);

        // Assert
        CollectionAssert.AreEqual(expected, dst);
    }
}
