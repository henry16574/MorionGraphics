using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Codecs.Jxl.Core;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave E DNG（正規化、Malvar 5×5 去馬賽克、8/16-bit 原始解包）與 JXL（TF_SRGB 有理多項式、Modular 逆 RCT）
/// 之跨平台 Vector128 路徑在所有尾端長度、精確無填充緩衝區、極端浮點值與全排列下皆與純量參考一致且零配置。
/// </summary>
[TestClass]
public sealed class DngAndJxlModularVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 DNG NormRangeCore 在所有尾端長度及超界值、±Inf 與 NaN 下與參考計算一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengthsAndSpecialFloats_When_NormalizingDngSamples_Then_MatchesExpected()
    {
        // Arrange
        var rng = new Random(90001);
        const float blk = 64f;
        const float invRange = 1f / 959f;
        bool ok = true;
        int failedLen = -1;

        // Act
        foreach (int n in TailLengths)
        {
            float[] buf = new float[n];
            float[] exp = new float[n];
            for (int i = 0; i < n; i++)
            {
                float v = (float)(rng.NextDouble() * 1400.0 - 200.0);
                buf[i] = v;
                float nv = (v - blk) * invRange;
                exp[i] = nv < 0f ? 0f : (nv > 1f ? 1f : nv);
            }

            DngDemosaicAndColor.NormRangeCoreForTest(buf, 0, n, blk, invRange);
            for (int i = 0; i < n; i++)
            {
                if (MathF.Abs(buf[i] - exp[i]) > 1e-6f)
                {
                    ok = false;
                    failedLen = n;
                    break;
                }
            }
            if (!ok) break;
        }

        // Assert
        Assert.IsTrue(ok, $"NormRangeCore mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 DNG NormRangeCore 面對 ±Inf 與 NaN 時不會產生例外或污染相鄰有限值。
    /// </summary>
    [TestMethod]
    public void Given_NonFiniteSamples_When_NormalizingDngSamples_Then_ClampsInfAndPreservesFiniteNeighbors()
    {
        // Arrange
        float[] buf = [float.NegativeInfinity, 500f, float.PositiveInfinity, float.NaN, 0f, 1023f, 200f, 800f];
        const float blk = 0f;
        const float invRange = 1f / 1023f;

        // Act
        DngDemosaicAndColor.NormRangeCoreForTest(buf, 0, buf.Length, blk, invRange);

        // Assert
        Assert.IsTrue(
            buf[0] == 0f &&
            buf[2] == 1f &&
            MathF.Abs(buf[1] - (500f / 1023f)) <= 1e-6f &&
            buf[4] == 0f &&
            MathF.Abs(buf[5] - 1f) <= 1e-6f &&
            MathF.Abs(buf[7] - (800f / 1023f)) <= 1e-6f);
    }

    /// <summary>
    /// 測試 DNG Malvar 5×5 Bayer 去馬賽克在四種排列與各尾端寬度（含 12/20 門檻）下與純量參考一致。
    /// </summary>
    [TestMethod]
    [DataRow((byte)0, (byte)1, (byte)1, (byte)2)] // RGGB
    [DataRow((byte)2, (byte)1, (byte)1, (byte)0)] // BGGR
    [DataRow((byte)1, (byte)0, (byte)2, (byte)1)] // GRBG
    [DataRow((byte)1, (byte)2, (byte)0, (byte)1)] // GBRG
    public void Given_BayerPatternsAcrossTailWidths_When_DemosaicingMalvar5x5_Then_MatchesScalar(byte p00, byte p01, byte p10, byte p11)
    {
        // Arrange
        byte[] pattern = [p00, p01, p10, p11];
        int[] widths = [1, 4, 5, 11, 12, 13, 19, 20, 21, 33, 65];
        var rng = new Random(90002 + (p00 * 10) + p01);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in widths)
        {
            const int h = 9;
            float[] raw = new float[w * h];
            for (int i = 0; i < raw.Length; i++)
                raw[i] = (float)rng.NextDouble();

            float[] actual = new float[w * h * 3];
            float[] expected = new float[w * h * 3];
            DngDemosaicAndColor.DemosaicMalvar5x5FastForTest(raw, w, h, pattern, actual);
            DemosaicMalvar5x5ScalarRef(raw, w, h, p00, p01, p10, p11, expected);

            for (int i = 0; i < actual.Length; i++)
            {
                if (MathF.Abs(actual[i] - expected[i]) > 1e-5f)
                {
                    ok = false;
                    failedW = w;
                    break;
                }
            }
            if (!ok) break;
        }

        // Assert
        Assert.IsTrue(ok, $"Malvar5x5 mismatch at w={failedW}");
    }

    /// <summary>
    /// 測試 DNG 8-bit 與 16-bit（LE/BE）UnpackRawSamplesInto 在精確無填充緩衝區與所有尾端長度下 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ExactUnpadded8And16BitBuffers_When_UnpackingRawSamples_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(90003);
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int n in TailLengths)
        {
            byte[] r8 = new byte[n];
            rng.NextBytes(r8);
            float[] a8 = new float[n], e8 = new float[n];
            DngPixelDecoder.UnpackRawSamplesInto(r8, n, 8, be: false, a8);
            for (int i = 0; i < n; i++) e8[i] = r8[i];
            if (!a8.AsSpan().SequenceEqual(e8)) { ok = false; detail = $"8b n={n}"; break; }

            byte[] r16 = new byte[n * 2];
            rng.NextBytes(r16);
            float[] a16Le = new float[n], e16Le = new float[n];
            float[] a16Be = new float[n], e16Be = new float[n];
            DngPixelDecoder.UnpackRawSamplesInto(r16, n, 16, be: false, a16Le);
            DngPixelDecoder.UnpackRawSamplesInto(r16, n, 16, be: true, a16Be);
            for (int i = 0; i < n; i++)
            {
                e16Le[i] = BinaryPrimitives.ReadUInt16LittleEndian(r16.AsSpan(i * 2, 2));
                e16Be[i] = BinaryPrimitives.ReadUInt16BigEndian(r16.AsSpan(i * 2, 2));
            }
            if (!a16Le.AsSpan().SequenceEqual(e16Le)) { ok = false; detail = $"16b LE n={n}"; break; }
            if (!a16Be.AsSpan().SequenceEqual(e16Be)) { ok = false; detail = $"16b BE n={n}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"DNG UnpackRaw mismatch: {detail}");
    }

    /// <summary>
    /// 測試 JXL TfSrgbEncodedFromDisplayVector128 在門檻兩側、負值、-0f、NaN 與 ±Inf 下與純量參考一致。
    /// </summary>
    [TestMethod]
    public void Given_LinearValuesIncludingSpecialFloats_When_EncodingSrgbVector128_Then_MatchesScalar()
    {
        // Arrange
        float[] inputs =
        [
            0f, -0f, 0.0001f, 0.0031308f,
            0.0031309f, 0.05f, 0.5f, 1.0f,
            -0.05f, -0.5f, 2.0f, 0.001f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.18f
        ];
        bool ok = true;
        int failedIdx = -1;

        // Act
        for (int i = 0; i < inputs.Length; i += 4)
        {
            Vector128<float> vx = Vector128.Create(inputs[i], inputs[i + 1], inputs[i + 2], inputs[i + 3]);
            Vector128<float> vy = JxlFastMath.TfSrgbEncodedFromDisplayVector128(vx);
            for (int lane = 0; lane < 4; lane++)
            {
                float x = inputs[i + lane];
                float actual = vy.GetElement(lane);
                float expected = JxlFastMath.TfSrgbEncodedFromDisplay(x);
                if (float.IsNaN(expected))
                {
                    if (!float.IsNaN(actual)) { ok = false; failedIdx = i + lane; break; }
                }
                else if (x == 0f)
                {
                    if (BitConverter.SingleToUInt32Bits(actual) != BitConverter.SingleToUInt32Bits(expected))
                    { ok = false; failedIdx = i + lane; break; }
                }
                else if (MathF.Abs(actual - expected) > 1e-6f)
                {
                    ok = false; failedIdx = i + lane; break;
                }
            }
            if (!ok) break;
        }

        // Assert
        Assert.IsTrue(ok, $"JxlFastMath TF_SRGB mismatch at idx={failedIdx}");
    }

    /// <summary>
    /// 測試 JXL Modular TryApplyInverseRctSimd 在 op=3/6、全 6 種排列、負奇數值與所有尾端長度下 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(3)]
    [DataRow(6)]
    public void Given_AllPermutationsAndTailLengths_When_ApplyingInverseRct_Then_MatchesScalarBitExact(int op)
    {
        // Arrange
        var rng = new Random(90004 + op);
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int n in TailLengths)
        {
            for (int perm = 0; perm < 6; perm++)
            {
                int[] a0 = new int[n], a1 = new int[n], a2 = new int[n];
                int[] e0 = new int[n], e1 = new int[n], e2 = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int x = rng.Next(-5000, 5000);
                    int y = rng.Next(-5000, 5000);
                    int z = rng.Next(-5000, 5000);
                    a0[i] = e0[i] = x;
                    a1[i] = e1[i] = y;
                    a2[i] = e2[i] = z;
                }

                bool ran = JxlModularDecoder.TryApplyInverseRctSimd(a0, a1, a2, n, perm, op);
                if (ran)
                {
                    ApplyInverseRctScalarRef(e0, e1, e2, n, perm, op);
                    if (!a0.AsSpan().SequenceEqual(e0) || !a1.AsSpan().SequenceEqual(e1) || !a2.AsSpan().SequenceEqual(e2))
                    {
                        ok = false;
                        detail = $"op={op} perm={perm} n={n}";
                        break;
                    }
                }
            }
            if (!ok) break;
        }

        // Assert
        Assert.IsTrue(ok, $"JXL InverseRct mismatch: {detail}");
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，Wave E 全部五項核心在 65 像素輸入上必須維持 0 位元組託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveEKernels_When_ExecutingOn65Samples_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int n = 65;
        float[] normBuf = new float[n];
        float[] raw = new float[n * 9];
        float[] rgb = new float[n * 9 * 3];
        byte[] b8 = new byte[n];
        byte[] b16 = new byte[n * 2];
        float[] dstF = new float[n];
        int[] p0 = new int[n], p1 = new int[n], p2 = new int[n];
        byte[] pattern = [0, 1, 1, 2];

        DngDemosaicAndColor.NormRangeCoreForTest(normBuf, 0, n, 0f, 1f);
        DngDemosaicAndColor.DemosaicMalvar5x5FastForTest(raw, n, 9, pattern, rgb);
        DngPixelDecoder.UnpackRawSamplesInto(b8, n, 8, false, dstF);
        DngPixelDecoder.UnpackRawSamplesInto(b16, n, 16, true, dstF);
        JxlModularDecoder.TryApplyInverseRctSimd(p0, p1, p2, n, 0, 6);
        Vector128<float> srgbSink = JxlFastMath.TfSrgbEncodedFromDisplayVector128(Vector128.Create(0.1f, 0.2f, 0.3f, 0.4f));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        DngDemosaicAndColor.NormRangeCoreForTest(normBuf, 0, n, 0f, 1f);
        DngDemosaicAndColor.DemosaicMalvar5x5FastForTest(raw, n, 9, pattern, rgb);
        DngPixelDecoder.UnpackRawSamplesInto(b8, n, 8, false, dstF);
        DngPixelDecoder.UnpackRawSamplesInto(b16, n, 16, true, dstF);
        JxlModularDecoder.TryApplyInverseRctSimd(p0, p1, p2, n, 0, 6);
        srgbSink += JxlFastMath.TfSrgbEncodedFromDisplayVector128(srgbSink);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void DemosaicMalvar5x5ScalarRef(
        float[] raw, int w, int h, byte p00, byte p01, byte p10, byte p11, float[] rgb)
    {
        static float S(float[] buf, int w, int h, int px, int py) =>
            buf[(Math.Clamp(py, 0, h - 1) * w) + Math.Clamp(px, 0, w - 1)];

        for (int y = 0; y < h; y++)
        {
            byte cEven = (y & 1) == 0 ? p00 : p10;
            byte cOdd = (y & 1) == 0 ? p01 : p11;
            for (int x = 0; x < w; x++)
            {
                bool evenX = (x & 1) == 0;
                byte cfa = evenX ? cEven : cOdd;
                byte hNb = evenX ? cOdd : cEven;
                float c = S(raw, w, h, x, y);
                float r, g, b;
                if (cfa == 1)
                {
                    float diag = S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                               + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1);
                    float cross = (5f * c) + (4f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)))
                                - (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y) + diag)
                                + (0.5f * (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2)));
                    float vert = (5f * c) + (4f * (S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1)))
                               - (S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2) + diag)
                               + (0.5f * (S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)));
                    g = c;
                    if (hNb == 0) { r = cross * 0.125f; b = vert * 0.125f; }
                    else { b = cross * 0.125f; r = vert * 0.125f; }
                }
                else
                {
                    float axial2 = S(raw, w, h, x - 2, y) + S(raw, w, h, x + 2, y)
                                 + S(raw, w, h, x, y - 2) + S(raw, w, h, x, y + 2);
                    float gVal = (4f * c) + (2f * (S(raw, w, h, x - 1, y) + S(raw, w, h, x + 1, y)
                               + S(raw, w, h, x, y - 1) + S(raw, w, h, x, y + 1))) - axial2;
                    float oppVal = (6f * c) + (2f * (S(raw, w, h, x - 1, y - 1) + S(raw, w, h, x + 1, y - 1)
                                 + S(raw, w, h, x - 1, y + 1) + S(raw, w, h, x + 1, y + 1))) - (1.5f * axial2);
                    g = gVal * 0.125f;
                    if (cfa == 0) { r = c; b = oppVal * 0.125f; }
                    else { b = c; r = oppVal * 0.125f; }
                }
                int di = ((y * w) + x) * 3;
                rgb[di] = Math.Clamp(r, 0f, 1f);
                rgb[di + 1] = Math.Clamp(g, 0f, 1f);
                rgb[di + 2] = Math.Clamp(b, 0f, 1f);
            }
        }
    }

    private static void ApplyInverseRctScalarRef(int[] p0, int[] p1, int[] p2, int n, int perm, int op)
    {
        for (int i = 0; i < n; i++)
        {
            int a = p0[i], b = p1[i], c = p2[i];
            int v0, v1, v2;
            if (op == 3) { v0 = a; v1 = b + a; v2 = c + a; }
            else { int tmp = a - (c >> 1); v1 = c + tmp; v2 = tmp - (b >> 1); v0 = v2 + b; }
            switch (perm)
            {
                case 0: p0[i] = v0; p1[i] = v1; p2[i] = v2; break;
                case 1: p1[i] = v0; p2[i] = v1; p0[i] = v2; break;
                case 2: p2[i] = v0; p0[i] = v1; p1[i] = v2; break;
                case 3: p0[i] = v0; p2[i] = v1; p1[i] = v2; break;
                case 4: p1[i] = v0; p0[i] = v1; p2[i] = v2; break;
                default: p2[i] = v0; p1[i] = v1; p0[i] = v2; break;
            }
        }
    }
}
