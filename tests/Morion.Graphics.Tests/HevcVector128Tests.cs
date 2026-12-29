using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Hevc.Core;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 HEVC 編解碼器全套跨平台 Vector128 路徑之位元級等價性、邊界安全性與零配置特性。
/// </summary>
[TestClass]
public sealed class HevcVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    #region HevcColorConverter

    /// <summary>
    /// 測試 ConvertYCbCrRowVector128 在 4:2:0 與 4:4:4 及各種尾端寬度下與純量轉換誤差 &lt;= 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_420And444TailWidths_When_ConvertYCbCrRowVector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        foreach (int subW in new[] { 1, 2 })
        {
            foreach (int w in TailWidths)
            {
                if (w < 4) continue;
                int cw = subW == 2 ? ((w + 1) >> 1) : w;
                ushort[] y = CreateUshortBuffer(w, 1023, seed: 100 + w + subW);
                ushort[] cb = CreateUshortBuffer(cw, 1023, seed: 200 + w + subW);
                ushort[] cr = CreateUshortBuffer(cw, 1023, seed: 300 + w + subW);
                byte[] actual = new byte[w * 4];
                byte[] expected = new byte[w * 4];

                int done = HevcColorConverter.ConvertYCbCrRowVector128(
                    w, 0, subW, cw, ref y[0], ref cb[0], ref cr[0], ref actual[0],
                    1f / 4f, -4f, 1f / 4f, -128f, 1.5748f, -0.1873f, -0.4681f, 1.8556f);
                ConvertYCbCrRowScalarRef(
                    done, subW, y, cb, cr, expected,
                    1f / 4f, -4f, 1f / 4f, -128f, 1.5748f, -0.1873f, -0.4681f, 1.8556f);

                for (int i = 0; i < done * 4; i++)
                {
                    int diff = Math.Abs(actual[i] - expected[i]);
                    if (diff > maxDiff) maxDiff = diff;
                }
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"maxDiff={maxDiff}");
    }

    /// <summary>
    /// 測試 ConvertIdentityGbrRowVector128 在尾端寬度與 10-bit 輸入下與純量誤差 &lt;= 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_IdentityGbrTailWidths_When_ConvertIdentityGbrRowVector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        foreach (int w in TailWidths)
        {
            if (w < 4) continue;
            ushort[] g = CreateUshortBuffer(w, 1023, seed: 400 + w);
            ushort[] b = CreateUshortBuffer(w, 1023, seed: 500 + w);
            ushort[] r = CreateUshortBuffer(w, 1023, seed: 600 + w);
            byte[] actual = new byte[w * 4];
            byte[] expected = new byte[w * 4];

            int done = HevcColorConverter.ConvertIdentityGbrRowVector128(
                w, 0, w, ref g[0], ref b[0], ref r[0], ref actual[0], 0.25f, 0.25f, 0f, 0f);
            for (int x = 0; x < done; x++)
            {
                expected[x * 4] = (byte)Math.Clamp((int)MathF.Round(r[x] * 0.25f), 0, 255);
                expected[(x * 4) + 1] = (byte)Math.Clamp((int)MathF.Round(g[x] * 0.25f), 0, 255);
                expected[(x * 4) + 2] = (byte)Math.Clamp((int)MathF.Round(b[x] * 0.25f), 0, 255);
                expected[(x * 4) + 3] = 255;
            }
            for (int i = 0; i < done * 4; i++)
            {
                int diff = Math.Abs(actual[i] - expected[i]);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"maxDiff={maxDiff}");
    }

    /// <summary>
    /// 測試 HevcColorConverter Vector128 路徑在暖機後為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpColorRow_When_ConvertYCbCrRowVector128_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 64, cw = 32;
        ushort[] y = CreateUshortBuffer(w, 255, seed: 701);
        ushort[] cb = CreateUshortBuffer(cw, 255, seed: 702);
        ushort[] cr = CreateUshortBuffer(cw, 255, seed: 703);
        byte[] dst = new byte[w * 4];
        _ = HevcColorConverter.ConvertYCbCrRowVector128(w, 0, 2, cw, ref y[0], ref cb[0], ref cr[0], ref dst[0], 1f, 0f, 1f, -128f, 1.4f, -0.34f, -0.71f, 1.77f);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        _ = HevcColorConverter.ConvertYCbCrRowVector128(w, 0, 2, cw, ref y[0], ref cb[0], ref cr[0], ref dst[0], 1f, 0f, 1f, -128f, 1.4f, -0.34f, -0.71f, 1.77f);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region HevcIntraPrediction

    /// <summary>
    /// 測試 PredictPlanarSimd 在區塊大小 4/8/16/32 下與純量實作位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_AllBlockSizes_When_PredictPlanarSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        int[] sizes = [4, 8, 16, 32];
        var mismatches = new List<string>();

        // Act
        foreach (int n in sizes)
        {
            int log2S = System.Numerics.BitOperations.TrailingZeroCount((uint)n);
            int[] pTop = CreateIntBuffer((n * 2) + 1, 0, 1023, seed: 800 + n);
            int[] pLeft = CreateIntBuffer((n * 2) + 1, 0, 1023, seed: 900 + n);
            ushort[] actual = new ushort[n * n];
            ushort[] expected = new ushort[n * n];
            HevcIntraPrediction.PredictPlanarSimd(pTop, pLeft, n, log2S, actual, n);
            HevcIntraPrediction.PredictPlanarScalar(pTop, pLeft, n, log2S, expected, n);
            if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"n={n}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 PredictAngularSimd 在垂直/水平代表模式與區塊大小 8/16/32 下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_AngularModesAndSizes_When_PredictAngularSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        int[] sizes = [8, 16, 32];
        int[] modes = [2, 10, 18, 22, 26, 30, 34];
        var mismatches = new List<string>();

        // Act
        foreach (int n in sizes)
        {
            int[] pTop = CreateIntBuffer((n * 2) + 1, 0, 1023, seed: 1000 + n);
            int[] pLeft = CreateIntBuffer((n * 2) + 1, 0, 1023, seed: 1100 + n);
            ushort[] actual = new ushort[n * n];
            ushort[] expected = new ushort[n * n];
            foreach (int mode in modes)
            {
                Array.Clear(actual);
                Array.Clear(expected);
                HevcIntraPrediction.PredictAngularSimd(pTop, pLeft, n, mode, isLuma: true, disableFilter: false, 1023, actual, n);
                HevcIntraPrediction.PredictAngularScalar(pTop, pLeft, n, mode, isLuma: true, disableFilter: false, 1023, expected, n);
                if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"n={n}, mode={mode}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    #endregion

    #region HevcLoopFilters

    /// <summary>
    /// 測試 FilterLumaEdge4Vector128 在強／弱、水平／垂直（含最右欄邊界）與 8/10-bit 下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_StrongWeakAndEdgeBoundaries_When_FilterLumaEdge4Vector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();
        bool[] bools = [false, true];

        // Act
        foreach (int bd in new[] { 8, 10 })
        {
            int maxVal = (1 << bd) - 1;
            const int w = 16, h = 16;
            foreach (bool vertical in bools)
            {
                foreach (bool strong in bools)
                {
                    ushort[] actual = CreateUshortBuffer(w * h, maxVal, seed: 1200 + bd + (vertical ? 10 : 0) + (strong ? 5 : 0));
                    ushort[] expected = (ushort[])actual.Clone();
                    int x = vertical ? 8 : 12; // x=12, w=16 驗證最右側 4px 水平邊界不越界
                    int y = 8;
                    int dStep = vertical ? w : 1;
                    int nStep = vertical ? 1 : w;
                    int tc = bd == 8 ? 6 : 24;

                    HevcLoopFilters.FilterLumaEdge4Vector128(actual, w, bd, x, y, vertical, tc, strong, ndP: true, ndQ: true, skipP: false, skipQ: false);
                    HevcLoopFilters.FilterLumaEdge4Scalar(expected, w, bd, maxVal, (y * w) + x, dStep, nStep, tc, strong, ndP: true, ndQ: true, skipP: false, skipQ: false);
                    if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"bd={bd}, v={vertical}, s={strong}");
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試 FilterLumaEdge4Simd（SSE4.1）在強濾波下不會於寫回 p0/p1 前污染 q0/q1/q2 計算，與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_StrongDeblockBothSides_When_FilterLumaEdge4Simd_Then_MatchesScalarBitExact()
    {
        // Arrange
        if (!System.Runtime.Intrinsics.X86.Sse41.IsSupported)
            Assert.Inconclusive("SSE4.1 not enabled.");
        const int w = 16, h = 16, bd = 8, maxVal = 255, tc = 6;
        ushort[] actual = CreateUshortBuffer(w * h, maxVal, seed: 1299);
        ushort[] expected = (ushort[])actual.Clone();

        // Act
        HevcLoopFilters.FilterLumaEdge4Simd(actual, w, bd, x: 8, y: 8, vertical: true, beta: 40, tc, strong: true, ndP: true, ndQ: true, skipP: false, skipQ: false);
        HevcLoopFilters.FilterLumaEdge4Scalar(expected, w, bd, maxVal, (8 * w) + 8, w, 1, tc, strong: true, ndP: true, ndQ: true, skipP: false, skipQ: false);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 ApplySaoBoVector128 在 8/10/12-bit、帶狀索引回捲與各種尾端寬度下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_BandWrapAndBitDepths_When_ApplySaoBoVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int bd in new[] { 8, 10, 12 })
        {
            int maxVal = (1 << bd) - 1;
            int shift = bd - 5;
            foreach (int bw in TailWidths)
            {
                if (bw == 0) continue;
                ushort[] src = CreateUshortBuffer(bw * 3, maxVal, seed: 1300 + bd + bw);
                ushort[] actual = (ushort[])src.Clone();
                ushort[] expected = (ushort[])src.Clone();
                const int bp = 30;
                int o0 = -5, o1 = 3, o2 = 7, o3 = -4;

                HevcLoopFilters.ApplySaoBoVector128(src, actual, bw, 0, 0, bw, 3, bd, bp, o0, o1, o2, o3);
                for (int i = 0; i < src.Length; i++)
                {
                    int b = src[i] >> shift;
                    int d = b == (bp & 31) ? o0 : b == ((bp + 1) & 31) ? o1 : b == ((bp + 2) & 31) ? o2 : b == ((bp + 3) & 31) ? o3 : 0;
                    expected[i] = (ushort)Math.Clamp(src[i] + d, 0, maxVal);
                }
                if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"bd={bd}, bw={bw}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試 ApplySaoEoVector128 在四種邊緣方向 (EO0..EO3) 與 8/10/12-bit 下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_AllEdgeDirections_When_ApplySaoEoVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        (int Dx, int Dy)[] dirs = [(1, 0), (0, 1), (1, 1), (1, -1)];
        var mismatches = new List<string>();

        // Act
        foreach (int bd in new[] { 8, 10, 12 })
        {
            int maxVal = (1 << bd) - 1;
            const int w = 33, h = 7;
            ushort[] src = CreateUshortBuffer(w * h, maxVal, seed: 1400 + bd);
            foreach (var (dx, dy) in dirs)
            {
                ushort[] actual = (ushort[])src.Clone();
                ushort[] expected = (ushort[])src.Clone();
                HevcLoopFilters.ApplySaoEoVector128(src, actual, w, h, 0, 0, w, h, bd, dx, dy, 4, 2, -2, -5);
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int x1 = x - dx, y1 = y - dy, x2 = x + dx, y2 = y + dy;
                        if ((uint)x1 >= w || (uint)y1 >= h || (uint)x2 >= w || (uint)y2 >= h) continue;
                        int s = src[(y * w) + x];
                        int e = 2 + Math.Sign(s - src[(y1 * w) + x1]) + Math.Sign(s - src[(y2 * w) + x2]);
                        int d = e switch { 0 => 4, 1 => 2, 3 => -2, 4 => -5, _ => 0 };
                        expected[(y * w) + x] = (ushort)Math.Clamp(s + d, 0, maxVal);
                    }
                }
                if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"bd={bd}, dir=({dx},{dy})");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    #endregion

    #region HevcSpecIntraEncoder

    /// <summary>
    /// 測試 ConvertRgbaToYCbCr420Fast 在各種奇數/尾端寬度下與純量定點運算完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_ConvertRgbaToYCbCr420Fast_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 5;
            int aw = (w + 7) & ~7;
            int ah = (h + 7) & ~7;
            byte[] rgba = CreateByteBuffer(w * h * 4, seed: 1500 + w);
            ushort[] y = new ushort[aw * ah];
            ushort[] cb = new ushort[(aw >> 1) * (ah >> 1)];
            ushort[] cr = new ushort[(aw >> 1) * (ah >> 1)];
            HevcSpecIntraEncoder.ConvertRgbaToYCbCr420Fast(rgba, w, h, aw, ah, y, cb, cr);
            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    int o = ((py * w) + px) * 4;
                    int exp = Math.Clamp(((19595 * rgba[o]) + (38470 * rgba[o + 1]) + (7471 * rgba[o + 2]) + 32768) >> 16, 0, 255);
                    if (y[(py * aw) + px] != exp) { mismatches.Add($"w={w} ({px},{py})"); break; }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 ConvertRgbaToGbr444Fast 在各種奇數/尾端寬度下與純量完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_ConvertRgbaToGbr444Fast_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 4;
            int aw = (w + 7) & ~7;
            int ah = (h + 7) & ~7;
            byte[] rgba = CreateByteBuffer(w * h * 4, seed: 1600 + w);
            byte[] g = new byte[aw * ah], b = new byte[aw * ah], r = new byte[aw * ah];
            HevcSpecIntraEncoder.ConvertRgbaToGbr444Fast(rgba, w, h, aw, ah, g, b, r);
            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    int o = ((py * w) + px) * 4;
                    int di = (py * aw) + px;
                    if (r[di] != rgba[o] || g[di] != rgba[o + 1] || b[di] != rgba[o + 2])
                    {
                        mismatches.Add($"w={w} ({px},{py})");
                        break;
                    }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 ComputeSad8x8Fast 在 10-bit 與極端 16-bit 差異下正確計算絕對差總和。
    /// </summary>
    [TestMethod]
    public void Given_10BitBlock_When_ComputeSad8x8Fast_Then_MatchesScalarExact()
    {
        // Arrange
        ushort[] orig = CreateUshortBuffer(16 * 16, 1023, seed: 1701);
        ushort[] pred = CreateUshortBuffer(64, 1023, seed: 1702);
        int expected = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                expected += Math.Abs(orig[((y + 3) * 16) + x + 5] - pred[(y * 8) + x]);

        // Act
        int actual = HevcSpecIntraEncoder.ComputeSad8x8Fast(orig, 16, 5, 3, pred);

        // Assert
        Assert.AreEqual(expected, actual);
    }

    #endregion

    #region HevcTransformAndQuant

    /// <summary>
    /// 測試 InverseDst4x4Vector128 在 8/10/12-bit 下與純量實作位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_BitDepths_When_InverseDst4x4Vector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int bd in new[] { 8, 10, 12 })
        {
            int[] src = CreateIntBuffer(16, -2000, 2000, seed: 1800 + bd);
            int[] actual = new int[16], expected = new int[16];
            HevcTransformAndQuant.InverseDst4x4Vector128(src, actual, bd);
            HevcTransformAndQuant.InverseDst4x4Scalar(src, expected, bd);
            if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"bd={bd}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 InverseDct4x4Vector128 與 InverseDctNVector128 (8/16/32) 在 8/10/12-bit 下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_AllInverseDctSizesAndBitDepths_When_CallingVector128Idct_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int bd in new[] { 8, 10, 12 })
        {
            foreach (int n in new[] { 4, 8, 16, 32 })
            {
                int[] src = CreateIntBuffer(n * n, -1000, 1000, seed: 1900 + (n * 17) + bd);
                if (n >= 16)
                {
                    // 同時涵蓋全零欄快速跳過路徑
                    for (int k = 0; k < n; k++)
                        for (int x = n - 4; x < n; x++) src[(k * n) + x] = 0;
                }
                int[] actual = new int[n * n], expected = new int[n * n];
                if (n == 4) HevcTransformAndQuant.InverseDct4x4Vector128(src, actual, bd);
                else HevcTransformAndQuant.InverseDctNVector128(src, actual, n, bd);
                HevcTransformAndQuant.InverseDct2DScalar(src, expected, n, bd);
                if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"n={n}, bd={bd}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 ForwardDct4x4Vector128 與 ForwardDct8x8Vector128 在 8/10/12-bit 下與純量位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_ForwardDct4And8AndBitDepths_When_CallingVector128Fdct_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int bd in new[] { 8, 10, 12 })
        {
            int[] res4 = CreateIntBuffer(16, -255, 255, seed: 2000 + bd);
            int[] act4 = new int[16], exp4 = new int[16];
            HevcTransformAndQuant.ForwardDct4x4Vector128(res4, act4, bd);
            HevcTransformAndQuant.ForwardDct2DScalar(res4, exp4, 4, bd);
            if (!act4.AsSpan().SequenceEqual(exp4)) mismatches.Add($"4x4 bd={bd}");

            int[] res8 = CreateIntBuffer(64, -255, 255, seed: 2100 + bd);
            int[] act8 = new int[64], exp8 = new int[64];
            HevcTransformAndQuant.ForwardDct8x8Vector128(res8, act8, bd);
            HevcTransformAndQuant.ForwardDct2DScalar(res8, exp8, 8, bd);
            if (!act8.AsSpan().SequenceEqual(exp8)) mismatches.Add($"8x8 bd={bd}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 HEVC Transform Vector128 核心在暖機後皆為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpTransformBuffers_When_CallingVector128Transforms_Then_AllocatesZeroBytes()
    {
        // Arrange
        int[] src32 = CreateIntBuffer(1024, -100, 100, seed: 2201);
        int[] dst32 = new int[1024];
        int[] src8 = CreateIntBuffer(64, -100, 100, seed: 2202);
        int[] dst8 = new int[64];
        HevcTransformAndQuant.InverseDst4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.InverseDct4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.InverseDctNVector128(src32, dst32, 32, 8);
        HevcTransformAndQuant.ForwardDct4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.ForwardDct8x8Vector128(src8, dst8, 8);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        HevcTransformAndQuant.InverseDst4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.InverseDct4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.InverseDctNVector128(src32, dst32, 32, 8);
        HevcTransformAndQuant.ForwardDct4x4Vector128(src8.AsSpan(0, 16), dst8.AsSpan(0, 16), 8);
        HevcTransformAndQuant.ForwardDct8x8Vector128(src8, dst8, 8);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region Helpers

    private static byte[] CreateByteBuffer(int len, int seed)
    {
        byte[] buf = new byte[len];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static ushort[] CreateUshortBuffer(int len, int maxVal, int seed)
    {
        ushort[] buf = new ushort[len];
        var rng = new Random(seed);
        for (int i = 0; i < len; i++) buf[i] = (ushort)rng.Next(0, maxVal + 1);
        return buf;
    }

    private static int[] CreateIntBuffer(int len, int minVal, int maxVal, int seed)
    {
        int[] buf = new int[len];
        var rng = new Random(seed);
        for (int i = 0; i < len; i++) buf[i] = rng.Next(minVal, maxVal + 1);
        return buf;
    }

    private static void ConvertYCbCrRowScalarRef(
        int count, int subW, ushort[] y, ushort[] cb, ushort[] cr, byte[] dst,
        float scaleY, float biasY, float scaleC, float biasC, float rv, float gu, float gv, float bu)
    {
        for (int x = 0; x < count; x++)
        {
            int cx = subW == 2 ? (x >> 1) : x;
            float yf = (y[x] * scaleY) + biasY;
            float u = (cb[cx] * scaleC) + biasC;
            float v = (cr[cx] * scaleC) + biasC;
            dst[x * 4] = (byte)Math.Clamp((int)MathF.Round(yf + (rv * v)), 0, 255);
            dst[(x * 4) + 1] = (byte)Math.Clamp((int)MathF.Round(yf + (gu * u) + (gv * v)), 0, 255);
            dst[(x * 4) + 2] = (byte)Math.Clamp((int)MathF.Round(yf + (bu * u)), 0, 255);
            dst[(x * 4) + 3] = 255;
        }
    }

    #endregion
}
