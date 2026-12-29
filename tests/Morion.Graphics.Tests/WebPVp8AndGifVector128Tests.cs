using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 WebP VP8 解碼轉換、編碼 SIMD 核心、迴圈濾波與 GIF 內聯 LZW 的跨平台 <c>Vector128&lt;T&gt;</c> 路徑與純量基準完全一致且熱路徑零配置。
/// </summary>
[TestClass]
public sealed class WebPVp8AndGifVector128Tests
{
    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
    private static int SignedClamp7(int v) => v < -128 ? -128 : (v > 127 ? 127 : v);
    private static int SignedClamp5(int v) => v < -16 ? -16 : (v > 15 ? 15 : v);

    private static uint NextRand(ref uint state)
    {
        state = (state * 1664525u) + 1013904223u;
        return state;
    }

    private static void ScalarInverseWht4x4Short(Span<short> input)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a = input[o] + input[o + 3];
            int b = input[o + 1] + input[o + 2];
            int c = input[o + 1] - input[o + 2];
            int d = input[o] - input[o + 3];
            tmp[o] = a + b;
            tmp[o + 1] = c + d;
            tmp[o + 2] = a - b;
            tmp[o + 3] = d - c;
        }
        for (int i = 0; i < 4; i++)
        {
            int a = tmp[i] + tmp[12 + i];
            int b = tmp[4 + i] + tmp[8 + i];
            int c = tmp[4 + i] - tmp[8 + i];
            int d = tmp[i] - tmp[12 + i];
            input[i] = (short)((a + b + 3) >> 3);
            input[4 + i] = (short)((c + d + 3) >> 3);
            input[8 + i] = (short)((a - b + 3) >> 3);
            input[12 + i] = (short)((d - c + 3) >> 3);
        }
    }

    private static void ScalarAddIdct4x4ShortAndClear(Span<short> input, byte[] plane, int stride, int px, int py)
    {
        const int cospi8 = 20091;
        const int sinpi8 = 35468;
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int i0 = input[i], i1 = input[4 + i], i2 = input[8 + i], i3 = input[12 + i];
            input[i] = input[4 + i] = input[8 + i] = input[12 + i] = 0;
            int a1 = i0 + i2, b1 = i0 - i2;
            int c1 = ((i1 * sinpi8) >> 16) - (i3 + ((i3 * cospi8) >> 16));
            int d1 = (i1 + ((i1 * cospi8) >> 16)) + ((i3 * sinpi8) >> 16);
            tmp[i] = a1 + d1;
            tmp[4 + i] = b1 + c1;
            tmp[8 + i] = b1 - c1;
            tmp[12 + i] = a1 - d1;
        }
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = tmp[o] + tmp[o + 2], b1 = tmp[o] - tmp[o + 2];
            int c1 = ((tmp[o + 1] * sinpi8) >> 16) - (tmp[o + 3] + ((tmp[o + 3] * cospi8) >> 16));
            int d1 = (tmp[o + 1] + ((tmp[o + 1] * cospi8) >> 16)) + ((tmp[o + 3] * sinpi8) >> 16);
            int row = ((py + i) * stride) + px;
            plane[row] = ClampByte(plane[row] + ((a1 + d1 + 4) >> 3));
            plane[row + 1] = ClampByte(plane[row + 1] + ((b1 + c1 + 4) >> 3));
            plane[row + 2] = ClampByte(plane[row + 2] + ((b1 - c1 + 4) >> 3));
            plane[row + 3] = ClampByte(plane[row + 3] + ((a1 - d1 + 4) >> 3));
        }
    }

    private static void ScalarLoopMacroblock(byte[] buf, int pos, int across, int along, int size, int thresh, int ithresh, int hevThresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < size; i++, pos += along)
        {
            int p3 = buf[pos - (4 * across)], p2 = buf[pos - (3 * across)], p1 = buf[pos - (2 * across)], p0 = buf[pos - across];
            int q0 = buf[pos], q1 = buf[pos + across], q2 = buf[pos + (2 * across)], q3 = buf[pos + (3 * across)];
            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;
            if (Math.Abs(p3 - p2) > ithresh || Math.Abs(p2 - p1) > ithresh || Math.Abs(p1 - p0) > ithresh ||
                Math.Abs(q3 - q2) > ithresh || Math.Abs(q2 - q1) > ithresh || Math.Abs(q1 - q0) > ithresh) continue;
            if (Math.Abs(p1 - p0) > hevThresh || Math.Abs(q1 - q0) > hevThresh)
            {
                int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
                buf[pos - across] = ClampByte(p0 + SignedClamp5((a + 3) >> 3));
                buf[pos] = ClampByte(q0 - SignedClamp5((a + 4) >> 3));
            }
            else
            {
                int a = SignedClamp7((3 * (q0 - p0)) + SignedClamp7(p1 - q1));
                int a1 = ((27 * a) + 63) >> 7, a2 = ((18 * a) + 63) >> 7, a3 = ((9 * a) + 63) >> 7;
                buf[pos - (3 * across)] = ClampByte(p2 + a3);
                buf[pos - (2 * across)] = ClampByte(p1 + a2);
                buf[pos - across] = ClampByte(p0 + a1);
                buf[pos] = ClampByte(q0 - a1);
                buf[pos + across] = ClampByte(q1 - a2);
                buf[pos + (2 * across)] = ClampByte(q2 - a3);
            }
        }
    }

    private static void ScalarLoopSubblock(byte[] buf, int pos, int across, int along, int size, int thresh, int ithresh, int hevThresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < size; i++, pos += along)
        {
            int p3 = buf[pos - (4 * across)], p2 = buf[pos - (3 * across)], p1 = buf[pos - (2 * across)], p0 = buf[pos - across];
            int q0 = buf[pos], q1 = buf[pos + across], q2 = buf[pos + (2 * across)], q3 = buf[pos + (3 * across)];
            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;
            if (Math.Abs(p3 - p2) > ithresh || Math.Abs(p2 - p1) > ithresh || Math.Abs(p1 - p0) > ithresh ||
                Math.Abs(q3 - q2) > ithresh || Math.Abs(q2 - q1) > ithresh || Math.Abs(q1 - q0) > ithresh) continue;
            if (Math.Abs(p1 - p0) > hevThresh || Math.Abs(q1 - q0) > hevThresh)
            {
                int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
                buf[pos - across] = ClampByte(p0 + SignedClamp5((a + 3) >> 3));
                buf[pos] = ClampByte(q0 - SignedClamp5((a + 4) >> 3));
            }
            else
            {
                int a = 3 * (q0 - p0);
                int a1 = SignedClamp5((a + 4) >> 3), a2 = SignedClamp5((a + 3) >> 3), a3 = (a1 + 1) >> 1;
                buf[pos - (2 * across)] = ClampByte(p1 + a3);
                buf[pos - across] = ClampByte(p0 + a2);
                buf[pos] = ClampByte(q0 - a1);
                buf[pos + across] = ClampByte(q1 - a3);
            }
        }
    }

    private static void ScalarLoopSimple(byte[] buf, int pos, int across, int along, int size, int thresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < size; i++, pos += along)
        {
            int p1 = buf[pos - (2 * across)], p0 = buf[pos - across], q0 = buf[pos], q1 = buf[pos + across];
            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;
            int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
            buf[pos - across] = ClampByte(p0 + SignedClamp5((a + 3) >> 3));
            buf[pos] = ClampByte(q0 - SignedClamp5((a + 4) >> 3));
        }
    }

    /// <summary>驗證解碼端 InverseWht4x4Vector128 與純量參考位元級一致且暖機後零配置。</summary>
    [TestMethod]
    public void Given_RandomWhtBlocks_When_InverseWht4x4Vector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        uint rng = 0x13579BDFu;
        short[] expected = new short[16];
        short[] actual = new short[16];
        for (int i = 0; i < 16; i++) expected[i] = actual[i] = (short)((int)(NextRand(ref rng) % 4096) - 2048);
        short[] warm = (short[])actual.Clone();
        WebPLossyVp8Decoder.InverseWht4x4Vector128(warm);
        ScalarInverseWht4x4Short(expected);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        WebPLossyVp8Decoder.InverseWht4x4Vector128(actual);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證解碼端 AddDcOnly4x4Vector128 在正負值與飽和邊界下與純量完全一致且零配置。</summary>
    [TestMethod]
    public void Given_SaturationDcValues_When_AddDcOnly4x4Vector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        const int stride = 12;
        byte[] expected = new byte[stride * 16];
        byte[] actual = new byte[stride * 16];
        for (int i = 0; i < expected.Length; i++) expected[i] = actual[i] = (byte)((i * 19) & 0xFF);
        int[] dcs = [0, 3, 4, -5, 2500, -2500, 128, -128];
        WebPLossyVp8Decoder.AddDcOnly4x4Vector128(8, ref MemoryMarshal.GetArrayDataReference(actual), stride, 2, 1);
        Array.Copy(expected, actual, expected.Length);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < dcs.Length; k++)
        {
            int px = (k % 2) * 4, py = (k / 2) * 4;
            WebPLossyVp8Decoder.AddDcOnly4x4Vector128(dcs[k], ref MemoryMarshal.GetArrayDataReference(actual), stride, px, py);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        for (int k = 0; k < dcs.Length; k++)
        {
            int delta = (dcs[k] + 4) >> 3;
            int px = (k % 2) * 4, py = (k / 2) * 4;
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    expected[((py + r) * stride) + px + c] = ClampByte(expected[((py + r) * stride) + px + c] + delta);
        }

        // Assert
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證解碼端稀疏 IDCT（DcAc1、DcAc2）與完整 16-bit IDCT 向量核心與純量位元級一致且歸零輸入係數。</summary>
    [TestMethod]
    public void Given_SparseAndFullVp8Residuals_When_IdctVector128_Then_BitExactAndInputCleared()
    {
        // Arrange
        const int stride = 16;
        uint rng = 0xCAFEBABEu;
        byte[] expected = new byte[stride * 16];
        byte[] actual = new byte[stride * 16];
        for (int i = 0; i < expected.Length; i++) expected[i] = actual[i] = (byte)(NextRand(ref rng) & 0xFF);
        short[] c1E = new short[16], c1A = new short[16];
        short[] c2E = new short[16], c2A = new short[16];
        short[] cFE = new short[16], cFA = new short[16];
        c1E[0] = c1A[0] = 320; c1E[1] = c1A[1] = -210;
        c2E[0] = c2A[0] = -400; c2E[1] = c2A[1] = 175; c2E[4] = c2A[4] = -333;
        for (int i = 0; i < 16; i++) cFE[i] = cFA[i] = (short)((int)(NextRand(ref rng) % 1024) - 512);

        // Act
        ScalarAddIdct4x4ShortAndClear(c1E, expected, stride, 0, 0);
        ScalarAddIdct4x4ShortAndClear(c2E, expected, stride, 4, 0);
        ScalarAddIdct4x4ShortAndClear(cFE, expected, stride, 8, 4);
        WebPLossyVp8Decoder.AddIdct4x4DcAc1Vector128(ref MemoryMarshal.GetArrayDataReference(c1A), ref MemoryMarshal.GetArrayDataReference(actual), stride, 0, 0);
        WebPLossyVp8Decoder.AddIdct4x4DcAc2Vector128(ref MemoryMarshal.GetArrayDataReference(c2A), ref MemoryMarshal.GetArrayDataReference(actual), stride, 4, 0);
        WebPLossyVp8Decoder.AddIdct4x4AndClearVector128(ref MemoryMarshal.GetArrayDataReference(cFA), ref MemoryMarshal.GetArrayDataReference(actual), stride, 8, 4);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
        Assert.IsTrue(c1A.All(v => v == 0) && c2A.All(v => v == 0) && cFA.All(v => v == 0), "IDCT 必須歸零輸入緩衝。");
    }

    /// <summary>驗證解碼端 TM 16×16 / 8×8 / 4×4 向量預測在邊界與內部區域皆與純量完全一致。</summary>
    [TestMethod]
    public void Given_InteriorAndBoundaryBlocks_When_PredictTmVector128_Then_BitExactWithScalar()
    {
        // Arrange
        const int stride = 48;
        uint rng = 0x2468ACE0u;
        byte[] src = new byte[stride * 48];
        for (int i = 0; i < src.Length; i++) src[i] = (byte)(NextRand(ref rng) & 0xFF);
        byte[] actual = (byte[])src.Clone();
        byte[] expected = (byte[])src.Clone();

        // Act
        int[] xs = [0, 16, 0, 16];
        int[] ys = [0, 0, 16, 16];
        for (int k = 0; k < xs.Length; k++)
        {
            int x = xs[k], y = ys[k];
            byte tl = y == 0 ? (byte)127 : (x == 0 ? (byte)129 : actual[((y - 1) * stride) + x - 1]);
            WebPLossyVp8Decoder.PredictTm16x16Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actual), (y * stride) + x), stride, x, y, tl);
            for (int r = 0; r < 16; r++)
                for (int c = 0; c < 16; c++)
                {
                    int topV = y > 0 ? expected[((y - 1) * stride) + x + c] : 127;
                    int leftV = x > 0 ? expected[((y + r) * stride) + x - 1] : 129;
                    expected[((y + r) * stride) + x + c] = ClampByte(leftV + topV - tl);
                }
        }
        byte tl8 = actual[(15 * stride) + 31];
        WebPLossyVp8Decoder.PredictTm8x8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actual), (16 * stride) + 32), stride, 32, 16, tl8);
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                expected[((16 + r) * stride) + 32 + c] = ClampByte(expected[((16 + r) * stride) + 31] + expected[(15 * stride) + 32 + c] - tl8);
        byte tl4 = actual[(31 * stride) + 39];
        WebPLossyVp8Decoder.Predict4x4TmVector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actual), (32 * stride) + 40), stride, 40, 32, tl4);
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                expected[((32 + r) * stride) + 40 + c] = ClampByte(expected[((32 + r) * stride) + 39] + expected[(31 * stride) + 40 + c] - tl4);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Avg3Vector128ForTest 於極值與代表性取樣組合下與 (a+2b+c+2)>>2 完全位元一致。</summary>
    [TestMethod]
    public void Given_RepresentativeByteTriples_When_Avg3Vector128_Then_MatchesScalarFormula()
    {
        // Arrange
        byte[] samples = [0, 1, 2, 63, 64, 127, 128, 191, 253, 254, 255];
        int mismatches = 0;

        // Act
        foreach (byte a in samples)
            foreach (byte b in samples)
                foreach (byte c in samples)
                {
                    int expected = (a + (2 * b) + c + 2) >> 2;
                    byte actual = WebPLossyVp8Decoder.Avg3Vector128ForTest(a, b, c);
                    if (actual != expected) mismatches++;
                }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>驗證編碼端 ConvertRgbaToYuv420RowVector128 與純量 BT.601 誤差小於等於 1 LSB。</summary>
    [TestMethod]
    public void Given_RgbaRows_When_ConvertRgbaToYuv420RowVector128_Then_Within1LsbOfScalar()
    {
        // Arrange
        const int w = 34, h = 4;
        int yStride = w, cStride = w / 2;
        uint rng = 0x55AA1199u;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(NextRand(ref rng) & 0xFF);
        byte[] yV = new byte[yStride * h], uV = new byte[cStride * (h / 2)], vV = new byte[cStride * (h / 2)];
        int maxDiff = 0;

        // Act
        for (int cy = 0; cy < h / 2; cy++)
        {
            int cx = 0;
            WebPLossyVp8Encoder.ConvertRgbaToYuv420RowVector128(
                ref MemoryMarshal.GetArrayDataReference(rgba),
                ref MemoryMarshal.GetArrayDataReference(yV),
                ref MemoryMarshal.GetArrayDataReference(uV),
                ref MemoryMarshal.GetArrayDataReference(vV),
                w, cy * 2 * w * 4, ((cy * 2) + 1) * w * 4, cy * 2 * yStride, ((cy * 2) + 1) * yStride, yStride, true, cy * cStride, ref cx);
            Assert.AreEqual(16, cx);
            for (int i = 0; i < cx; i++)
            {
                int r0 = cy * 2 * w * 4, r1 = ((cy * 2) + 1) * w * 4, x0 = i * 2, x1 = x0 + 1;
                int o00 = r0 + (x0 * 4), o01 = r0 + (x1 * 4), o10 = r1 + (x0 * 4), o11 = r1 + (x1 * 4);
                int ey00 = ClampByte((int)MathF.Round(16f + (0.256788f * rgba[o00]) + (0.504129f * rgba[o00 + 1]) + (0.097906f * rgba[o00 + 2])));
                int ey01 = ClampByte((int)MathF.Round(16f + (0.256788f * rgba[o01]) + (0.504129f * rgba[o01 + 1]) + (0.097906f * rgba[o01 + 2])));
                int ey10 = ClampByte((int)MathF.Round(16f + (0.256788f * rgba[o10]) + (0.504129f * rgba[o10 + 1]) + (0.097906f * rgba[o10 + 2])));
                int ey11 = ClampByte((int)MathF.Round(16f + (0.256788f * rgba[o11]) + (0.504129f * rgba[o11 + 1]) + (0.097906f * rgba[o11 + 2])));
                float rf = (rgba[o00] + rgba[o01] + rgba[o10] + rgba[o11]) * 0.25f;
                float gf = (rgba[o00 + 1] + rgba[o01 + 1] + rgba[o10 + 1] + rgba[o11 + 1]) * 0.25f;
                float bf = (rgba[o00 + 2] + rgba[o01 + 2] + rgba[o10 + 2] + rgba[o11 + 2]) * 0.25f;
                int eu = ClampByte((int)MathF.Round(128f - (0.148223f * rf) - (0.290993f * gf) + (0.439216f * bf)));
                int ev = ClampByte((int)MathF.Round(128f + (0.439216f * rf) - (0.367788f * gf) - (0.071427f * bf)));
                maxDiff = Math.Max(maxDiff, Math.Abs(yV[(cy * 2 * yStride) + x0] - ey00));
                maxDiff = Math.Max(maxDiff, Math.Abs(yV[(cy * 2 * yStride) + x1] - ey01));
                maxDiff = Math.Max(maxDiff, Math.Abs(yV[(((cy * 2) + 1) * yStride) + x0] - ey10));
                maxDiff = Math.Max(maxDiff, Math.Abs(yV[(((cy * 2) + 1) * yStride) + x1] - ey11));
                maxDiff = Math.Max(maxDiff, Math.Abs(uV[(cy * cStride) + i] - eu));
                maxDiff = Math.Max(maxDiff, Math.Abs(vV[(cy * cStride) + i] - ev));
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"最大誤差 {maxDiff} 超過 1 LSB。");
    }

    /// <summary>驗證編碼端 QuantizeAc15Vector128 與純量 QuantRecip 位元級一致且保留 blk[0] 與零配置。</summary>
    [TestMethod]
    public void Given_PositiveAndNegativeAcCoeffs_When_QuantizeAc15Vector128_Then_MatchesScalarAndPreservesDc()
    {
        // Arrange
        var rAc = new WebPLossyVp8Encoder.QuantRecip(37);
        int[] expected = [777, -50000, -2047, -19, -18, -1, 0, 1, 18, 19, 100, 300, 2000, 99999, -99999, 42];
        int[] actual = (int[])expected.Clone();
        for (int k = 1; k < 16; k++) expected[k] = Math.Clamp(rAc.Quantize(expected[k]), -2047, 2047);
        int[] warm = (int[])actual.Clone();
        WebPLossyVp8Encoder.QuantizeAc15Vector128(warm, rAc);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        WebPLossyVp8Encoder.QuantizeAc15Vector128(actual, rAc);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證編碼端 ComputeSadForModeSimd 與 ApplyIntraTm 向量核心於 16×16 與 8×8 下與純量一致。</summary>
    [TestMethod]
    public void Given_IntraBlocks_When_SadAndApplyTmVector128_Then_BitExactWithScalar()
    {
        // Arrange
        const int stride = 32;
        uint rng = 0x99887766u;
        byte[] orig = new byte[stride * 32], recon = new byte[stride * 32];
        for (int i = 0; i < orig.Length; i++) { orig[i] = (byte)(NextRand(ref rng) & 0xFF); recon[i] = (byte)(NextRand(ref rng) & 0xFF); }
        byte[] tmActual = (byte[])recon.Clone(), tmExpected = (byte[])recon.Clone();
        bool allSadMatch = true;

        // Act
        foreach (int n in new[] { 16, 8 })
        {
            for (int mode = 0; mode < 4; mode++)
            {
                long got = WebPLossyVp8Encoder.ComputeSadForModeSimd(orig, recon, stride, 8, 8, n, mode, hasTop: true, hasLeft: true);
                long exp = 0;
                int sum = 0, cnt = 0;
                if (mode == 0)
                {
                    for (int i = 0; i < n; i++) sum += recon[(7 * stride) + 8 + i];
                    for (int i = 0; i < n; i++) sum += recon[((8 + i) * stride) + 7];
                    cnt = n * 2;
                }
                int dc = cnt == 0 ? 128 : (sum + (cnt >> 1)) / cnt;
                int tl = recon[(7 * stride) + 7];
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++)
                    {
                        int p = mode switch
                        {
                            0 => dc,
                            1 => recon[(7 * stride) + 8 + c],
                            2 => recon[((8 + r) * stride) + 7],
                            _ => ClampByte(recon[(7 * stride) + 8 + c] + recon[((8 + r) * stride) + 7] - tl)
                        };
                        exp += Math.Abs(orig[((8 + r) * stride) + 8 + c] - p);
                    }
                if (got != exp) allSadMatch = false;
            }
        }
        short tlV = tmActual[(7 * stride) + 7];
        WebPLossyVp8Encoder.ApplyIntraTm16x16Vector128(ref MemoryMarshal.GetArrayDataReference(tmActual), (8 * stride) + 8, stride, tlV);
        for (int r = 0; r < 16; r++)
            for (int c = 0; c < 16; c++)
                tmExpected[((8 + r) * stride) + 8 + c] = ClampByte(tmExpected[(7 * stride) + 8 + c] + tmExpected[((8 + r) * stride) + 7] - tlV);
        WebPLossyVp8Encoder.ApplyIntraTm8x8Vector128(ref MemoryMarshal.GetArrayDataReference(tmActual), (8 * stride) + 8, stride, tlV);
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                tmExpected[((8 + r) * stride) + 8 + c] = ClampByte(tmExpected[(7 * stride) + 8 + c] + tmExpected[((8 + r) * stride) + 7] - tlV);

        // Assert
        Assert.IsTrue(allSadMatch, "ComputeSadForModeSimd 與純量不一致。");
        CollectionAssert.AreEqual(tmExpected, tmActual);
    }

    /// <summary>驗證迴圈濾波 8-wide 水平與垂直 Vector128 路徑（Macroblock/Subblock/Simple）與純量完全一致且零配置。</summary>
    [TestMethod]
    public void Given_MixedSmoothAndHevEdges_When_LoopFilter8Vector128_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        const int stride = 24;
        uint rng = 0x31415926u;
        byte[] src = new byte[stride * 24];
        for (int i = 0; i < src.Length; i++) src[i] = (byte)(96 + (NextRand(ref rng) % 48));
        // 強制寫入 smooth / hev / high-contrast 混合邊界
        for (int x = 0; x < 8; x++) { src[(6 * stride) + 4 + x] = 100; src[(7 * stride) + 4 + x] = 112; }
        byte[] expH = (byte[])src.Clone(), actH = (byte[])src.Clone();
        byte[] expS = (byte[])src.Clone(), actS = (byte[])src.Clone();
        byte[] expV = (byte[])src.Clone(), actV = (byte[])src.Clone();
        byte[] expSV = (byte[])src.Clone(), actSV = (byte[])src.Clone();
        byte[] expSimpV = (byte[])src.Clone(), actSimpV = (byte[])src.Clone();
        byte[] warm = (byte[])src.Clone();
        WebPLossyVp8LoopFilter.MacroblockEdgeHoriz8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(warm), (8 * stride) + 4), stride, 44, 20, 1);

        // Act
        ScalarLoopMacroblock(expH, (8 * stride) + 4, stride, 1, 8, 44, 20, 1);
        ScalarLoopSubblock(expS, (8 * stride) + 4, stride, 1, 8, 44, 20, 1);
        ScalarLoopMacroblock(expV, (4 * stride) + 8, 1, stride, 8, 44, 20, 1);
        ScalarLoopSubblock(expSV, (4 * stride) + 8, 1, stride, 8, 44, 20, 1);
        ScalarLoopSimple(expSimpV, (4 * stride) + 8, 1, stride, 8, 44);
        long before = GC.GetAllocatedBytesForCurrentThread();
        WebPLossyVp8LoopFilter.MacroblockEdgeHoriz8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actH), (8 * stride) + 4), stride, 44, 20, 1);
        WebPLossyVp8LoopFilter.SubblockEdgeHoriz8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actS), (8 * stride) + 4), stride, 44, 20, 1);
        WebPLossyVp8LoopFilter.MacroblockEdgeVert8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actV), (4 * stride) + 8), stride, 44, 20, 1);
        WebPLossyVp8LoopFilter.SubblockEdgeVert8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actSV), (4 * stride) + 8), stride, 44, 20, 1);
        WebPLossyVp8LoopFilter.SimpleEdgeVert8Vector128(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(actSimpV), (4 * stride) + 8), stride, 44);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expH, actH);
        CollectionAssert.AreEqual(expS, actS);
        CollectionAssert.AreEqual(expV, actV);
        CollectionAssert.AreEqual(expSV, actSV);
        CollectionAssert.AreEqual(expSimpV, actSimpV);
    }

    /// <summary>驗證 8-bit GIF 內聯 LZW 在長短重複序列（含 5..8 像素非重疊與重疊距離）下解碼完全正確且 TryDecodeInto 零配置。</summary>
    [TestMethod]
    public void Given_EightBitGifWithLen5To8Matches_When_TryDecodeInto_Then_PixelsMatchAndZeroAlloc()
    {
        // Arrange: 構造 16×4（64 像素）之 minCodeSize=8 GIF，含長度 6 與 8 之 LZW 字典匹配
        const int w = 16, h = 4;
        byte[] expected = new byte[w * h * 4];
        byte[] pattern = [10, 20, 30, 40, 50, 60, 70, 80];
        List<byte> pixels = new(w * h);
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
                pixels.Add(pattern[(c + r) & 7]);
        for (int i = 0; i < pixels.Count; i++)
        {
            byte idx = pixels[i];
            expected[i * 4] = idx;
            expected[(i * 4) + 1] = (byte)(idx ^ 0x55);
            expected[(i * 4) + 2] = (byte)(255 - idx);
            expected[(i * 4) + 3] = 255;
        }
        byte[] gif = BuildEightBitGif(w, h, pixels.ToArray());
        byte[] dst = new byte[w * h * 4];
        Assert.IsTrue(GifDecoder.TryDecodeInto(gif, dst, out _, out _, out _, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = GifDecoder.TryDecodeInto(gif, dst, out int dw, out int dh, out bool hasAlpha, out string? err);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok && err is null && dw == w && dh == h && !hasAlpha);
        Assert.AreEqual(0L, alloc);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>驗證 Lossy WebP 在多種奇數與非對齊邊界尺寸（1x1 至 65x65）下可穩定完成編解碼往返。</summary>
    [TestMethod]
    public void Given_TailDimensions_When_LossyWebPRoundTrip_Then_AllSucceedWithMatchingDimensions()
    {
        // Arrange
        (int W, int H)[] sizes = [(1, 1), (7, 9), (15, 17), (16, 16), (17, 31), (32, 33), (65, 65)];
        bool allOk = true;

        // Act
        foreach (var (w, h) in sizes)
        {
            byte[] rgba = new byte[w * h * 4];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = (byte)((i * 3) & 0xFF);
                rgba[i + 1] = (byte)((i * 5) & 0xFF);
                rgba[i + 2] = (byte)((i * 7) & 0xFF);
                rgba[i + 3] = 255;
            }
            byte[] webp = WebPEncoder.EncodeLossy(rgba, w, h, quality: 80);
            if (!WebPLossyVp8Decoder.TryDecode(webp.AsSpan(20), allowPipeline: false, out RgbaImage? img) ||
                img is null || img.Width != w || img.Height != h)
            {
                allOk = false;
            }
        }

        // Assert
        Assert.IsTrue(allOk, "部分尾端尺寸 VP8 編解碼往返失敗。");
    }

    private static byte[] BuildEightBitGif(int w, int h, byte[] indices)
    {
        using var ms = new MemoryStream();
        ms.Write("GIF89a"u8);
        Span<byte> hdr = stackalloc byte[7];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[..2], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], (ushort)h);
        hdr[4] = 0xF7; // GCT flag + 256 colors
        ms.Write(hdr);
        for (int i = 0; i < 256; i++)
        {
            ms.WriteByte((byte)i);
            ms.WriteByte((byte)(i ^ 0x55));
            ms.WriteByte((byte)(255 - i));
        }
        ms.WriteByte(0x2C); // Image Descriptor
        Span<byte> desc = stackalloc byte[9];
        BinaryPrimitives.WriteUInt16LittleEndian(desc[4..6], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(desc[6..8], (ushort)h);
        ms.Write(desc);
        ms.WriteByte(8); // minCodeSize = 8
        byte[] lzw = EncodeLzw8(indices);
        for (int off = 0; off < lzw.Length; off += 255)
        {
            int chunk = Math.Min(255, lzw.Length - off);
            ms.WriteByte((byte)chunk);
            ms.Write(lzw, off, chunk);
        }
        ms.WriteByte(0);
        ms.WriteByte(0x3B);
        return ms.ToArray();
    }

    private static byte[] EncodeLzw8(byte[] data)
    {
        var outBytes = new List<byte>();
        ulong bitBuf = 0;
        int bitCount = 0;
        void WriteCode(int code, int bits)
        {
            bitBuf |= (ulong)code << bitCount;
            bitCount += bits;
            while (bitCount >= 8) { outBytes.Add((byte)bitBuf); bitBuf >>= 8; bitCount -= 8; }
        }
        int codeSize = 9, nextCode = 258;
        var dict = new Dictionary<string, int>();
        WriteCode(256, codeSize);
        string cur = ((char)data[0]).ToString();
        for (int i = 1; i < data.Length; i++)
        {
            string next = cur + (char)data[i];
            if (next.Length == 1 || dict.ContainsKey(next)) { cur = next; continue; }
            WriteCode(cur.Length == 1 ? cur[0] : dict[cur], codeSize);
            if (nextCode < 4096)
            {
                dict[next] = nextCode++;
                if (nextCode == (1 << codeSize) && codeSize < 12) codeSize++;
            }
            cur = ((char)data[i]).ToString();
        }
        WriteCode(cur.Length == 1 ? cur[0] : dict[cur], codeSize);
        WriteCode(257, codeSize);
        if (bitCount > 0) outBytes.Add((byte)bitBuf);
        return outBytes.ToArray();
    }
}
