using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave F AV1 濾波器（CDEF FindDirection/FilterBlock、LoopFilter 4/6/8/14-tap H/V、
/// LoopRestoration Wiener/SGR BoxSum3/5/Blend）之跨平台 Vector128 路徑與純量參考 100% 位元一致且零配置。
/// </summary>
[TestClass]
public sealed class Av1FiltersVector128Tests
{
    private static readonly int[] RestWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 AV1 CDEF FindDirectionByteVector128 在多組隨機 8x8 區塊上之方向與變異數與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Random8x8Blocks_When_FindingCdefDirection_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(91001);
        byte[] buf = new byte[16 * 8];
        bool ok = true;
        int failedIter = -1;

        // Act
        for (int iter = 0; iter < 64; iter++)
        {
            rng.NextBytes(buf);
            int actualDir = Av1CdefFilter.FindDirectionByteVector128ForTest(buf, stride: 16, out uint actualVar);
            int expectedDir = Av1CdefFilter.FindDirectionByteScalarForTest(buf, stride: 16, out uint expectedVar);
            if (actualDir != expectedDir || actualVar != expectedVar)
            {
                ok = false;
                failedIter = iter;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"CDEF FindDirection mismatch at iter={failedIter}");
    }

    /// <summary>
    /// 測試 AV1 CDEF FilterBlockByteVector128 在 8x8 與 4x4、全部 8 個方向、混合邊界遮罩與不同強度組合下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(8, 8, 9, 2)]
    [DataRow(8, 8, 15, 4)]
    [DataRow(8, 8, 6, 0)]
    [DataRow(8, 8, 0, 2)]
    [DataRow(4, 4, 11, 1)]
    [DataRow(4, 4, 5, 4)]
    public void Given_CdefBlocksAcrossDirectionsAndBorders_When_FilteringByteVector128_Then_MatchesScalarBitExact(
        int w, int h, int pri, int sec)
    {
        // Arrange
        const int srcStride = 16;
        const int srcOrigin = (2 * srcStride) + 2;
        var rng = new Random(91002 + (w * 100) + (pri * 7) + sec);
        byte[] srcBuf = new byte[srcStride * 12];
        byte[] patch = new byte[srcStride * 12];
        rng.NextBytes(srcBuf);
        srcBuf.AsSpan().CopyTo(patch);
        byte[] dstVec = new byte[w * h];
        byte[] dstRef = new byte[w * h];
        bool ok = true;
        int failedDir = -1;

        // Act
        for (int dir = 0; dir < 8; dir++)
        {
            bool haveLeft = (dir & 1) == 0;
            bool haveRight = (dir & 2) == 0;
            bool haveTop = (dir & 4) == 0;
            bool haveBottom = dir < 6;

            Av1CdefFilter.FilterBlockByteVector128ForTest(dstVec, patch, srcOrigin, w, srcStride, pri, sec, dir, damping: 5, w, h, haveLeft, haveRight, haveTop, haveBottom);
            FilterCdefBlockScalarRef(dstRef, patch, srcOrigin, w, srcStride, pri, sec, dir, damping: 5, w, h, haveLeft, haveRight, haveTop, haveBottom);

            if (!dstVec.AsSpan().SequenceEqual(dstRef))
            {
                ok = false;
                failedDir = dir;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"CDEF FilterBlock mismatch w={w} h={h} pri={pri} sec={sec} dir={failedDir}");
    }

    /// <summary>
    /// 測試 AV1 LoopFilter 水平 Vector128（wd = 4, 6, 8, 16）在平坦 14-tap、8-tap、6-tap 與銳利邊界下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(4)]
    [DataRow(6)]
    [DataRow(8)]
    [DataRow(16)]
    public void Given_FlatAndEdgeBlocks_When_FilteringHorizontalEdgeVector128_Then_MatchesScalarBitExact(int wd)
    {
        // Arrange
        const int stride = 16;
        const int rows = 16;
        const int edgeRow = 8;
        byte[] flatVec = new byte[stride * rows];
        byte[] flatRef = new byte[stride * rows];
        byte[] edgeVec = new byte[stride * rows];
        byte[] edgeRef = new byte[stride * rows];
        var rng = new Random(91003 + wd);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < stride; x++)
            {
                byte fv = (byte)(100 + (y >= edgeRow ? 1 : 0) + (x & 1));
                flatVec[(y * stride) + x] = flatRef[(y * stride) + x] = fv;
                byte ev = (byte)(80 + (y >= edgeRow ? 18 : 0) + rng.Next(-4, 5));
                edgeVec[(y * stride) + x] = edgeRef[(y * stride) + x] = ev;
            }
        }
        int off = edgeRow * stride;

        // Act
        Av1LoopFilter.FilterEdgeHByteVector128ForTest(flatVec, off, stride, eLim: 60, iLim: 40, hThresh: 3, wd);
        FilterEdgeScalarRef(flatRef, off, 1, stride, eLim: 60, iLim: 40, hThresh: 3, wd);
        Av1LoopFilter.FilterEdgeHByteVector128ForTest(edgeVec, off, stride, eLim: 60, iLim: 40, hThresh: 3, wd);
        FilterEdgeScalarRef(edgeRef, off, 1, stride, eLim: 60, iLim: 40, hThresh: 3, wd);

        // Assert
        Assert.IsTrue(flatVec.AsSpan().SequenceEqual(flatRef) && edgeVec.AsSpan().SequenceEqual(edgeRef),
            $"LoopFilter H mismatch at wd={wd}");
    }

    /// <summary>
    /// 測試 AV1 LoopFilter 垂直快速路徑（FilterEdgeVByteFast）在 wd = 4, 6, 8, 16 下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(4)]
    [DataRow(6)]
    [DataRow(8)]
    [DataRow(16)]
    public void Given_FlatAndEdgeBlocks_When_FilteringVerticalEdgeFast_Then_MatchesScalarBitExact(int wd)
    {
        // Arrange
        const int stride = 24;
        const int rows = 8;
        const int edgeCol = 10;
        byte[] vec = new byte[stride * rows];
        byte[] exp = new byte[stride * rows];
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < stride; x++)
            {
                byte v = (byte)(120 + (x >= edgeCol ? 1 : 0));
                vec[(y * stride) + x] = exp[(y * stride) + x] = v;
            }
        }
        int off = edgeCol;

        // Act
        Av1LoopFilter.FilterEdgeVByteFastForTest(vec, off, stride, eLim: 50, iLim: 30, hThresh: 2, wd);
        FilterEdgeScalarRef(exp, off, stride, 1, eLim: 50, iLim: 30, hThresh: 2, wd);

        // Assert
        Assert.IsTrue(vec.AsSpan().SequenceEqual(exp), $"LoopFilter V mismatch at wd={wd}");
    }

    /// <summary>
    /// 測試 AV1 LoopRestoration Wiener 7-tap Vector128 在所有尾端寬度（精確無填充輸出緩衝區）下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths_When_ApplyingWienerStripeVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int restStride = 390;
        const int h = 5;
        var rng = new Random(91004);
        var lr = new Av1RestorationUnit
        {
            FilterH0 = -3, FilterH1 = 12, FilterH2 = 25,
            FilterV0 = -4, FilterV1 = 10, FilterV2 = 28
        };
        int[] tmp = new int[(h + 6) * restStride];
        for (int i = 0; i < tmp.Length; i++)
            tmp[i] = rng.Next(0, 256);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in RestWidths)
        {
            if (w == 0) continue;
            byte[] actual = new byte[w * h];
            byte[] expected = new byte[w * h];
            Av1LoopRestoration.ApplyWienerStripeVector128ForTest(actual, 0, w, tmp, 0, 0, w, h, lr);
            ApplyWienerScalarRef(expected, w, tmp, restStride, w, h, lr);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"Wiener Vector128 mismatch at w={failedW}");
    }

    /// <summary>
    /// 測試 AV1 LoopRestoration SGR BoxSum3/BoxSum5 與 BlendSgrByte Vector128 在所有尾端寬度下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths_When_RunningSgrBoxSumsAndBlendVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int restStride = 390;
        const int h = 9;
        var rng = new Random(91005);
        int[] src = new int[h * restStride];
        for (int i = 0; i < src.Length; i++)
            src[i] = rng.Next(0, 256);
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int w in RestWidths)
        {
            if (w < 6) continue;
            int bw = w + 6;
            int[] sq3V = new int[h * restStride], sum3V = new int[h * restStride];
            int[] sq3R = new int[h * restStride], sum3R = new int[h * restStride];
            Av1LoopRestoration.BoxSumVector128ForTest(sq3V, sum3V, src, bw, h, is5x5: false);
            BoxSumScalarRef(sq3R, sum3R, src, restStride, bw, h, radius: 1);
            if (!RegionEqual(sq3V, sq3R, restStride, bw, h) || !RegionEqual(sum3V, sum3R, restStride, bw, h))
            { ok = false; detail = $"BoxSum3 w={w}"; break; }

            int[] sq5V = new int[h * restStride], sum5V = new int[h * restStride];
            int[] sq5R = new int[h * restStride], sum5R = new int[h * restStride];
            Av1LoopRestoration.BoxSumVector128ForTest(sq5V, sum5V, src, bw, h, is5x5: true);
            BoxSumScalarRef(sq5R, sum5R, src, restStride, bw, h, radius: 2);
            if (!RegionEqual(sq5V, sq5R, restStride, bw, h) || !RegionEqual(sum5V, sum5R, restStride, bw, h))
            { ok = false; detail = $"BoxSum5 w={w}"; break; }

            byte[] dstV = new byte[w * 4], dstR = new byte[w * 4];
            rng.NextBytes(dstV);
            dstV.AsSpan().CopyTo(dstR);
            int[] d0 = new int[w * 4], d1 = new int[w * 4];
            for (int i = 0; i < d0.Length; i++) { d0[i] = rng.Next(-4000, 4000); d1[i] = rng.Next(-4000, 4000); }
            Av1LoopRestoration.BlendSgrByteVector128ForTest(dstV, 0, w, 0, 0, w, 4, d0, d1, w0: 35, w1: 42);
            for (int j = 0; j < 4; j++)
            {
                for (int i = 0; i < w; i++)
                {
                    int idx = (j * w) + i;
                    int v = (35 * d0[idx]) + (42 * d1[idx]);
                    dstR[idx] = (byte)Math.Clamp(dstR[idx] + ((v + 1024) >> 11), 0, 255);
                }
            }
            if (!dstV.AsSpan().SequenceEqual(dstR))
            { ok = false; detail = $"BlendSgr w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"LoopRestoration SGR mismatch: {detail}");
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，Wave F AV1 濾波器全部 Vector128 核心在穩態執行時維持 0 位元組託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpAv1FilterKernels_When_ExecutingSteadyState_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int stride = 16;
        const int restStride = 390;
        byte[] cdefSrc = new byte[stride * 12];
        byte[] cdefDst = new byte[64];
        byte[] lfBuf = new byte[stride * 16];
        int[] lrTmp = new int[16 * restStride];
        int[] lrSq = new int[16 * restStride];
        int[] lrSum = new int[16 * restStride];
        byte[] lrDst = new byte[65 * 4];
        short[] lrHor = new short[65 * 16];
        int[] d0 = new int[65 * 4], d1 = new int[65 * 4];
        var lr = new Av1RestorationUnit { FilterH0 = -3, FilterH1 = 12, FilterH2 = 25, FilterV0 = -4, FilterV1 = 10, FilterV2 = 28 };

        const int cdefOrigin = (2 * stride) + 2;
        Av1CdefFilter.FindDirectionByteVector128ForTest(cdefSrc, stride, out _);
        Av1CdefFilter.FilterBlockByteVector128ForTest(cdefDst, cdefSrc, cdefOrigin, 8, stride, 9, 2, 3, 5, 8, 8, false, true, false, true);
        Av1LoopFilter.FilterEdgeHByteVector128ForTest(lfBuf, 8 * stride, stride, 40, 20, 2, 16);
        Av1LoopFilter.FilterEdgeVByteFastForTest(lfBuf, 8, stride, 40, 20, 2, 16);
        Av1LoopRestoration.ApplyWienerStripeVector128ForTest(lrDst, 0, 65, lrTmp, 0, 0, 65, 4, lr, lrHor);
        Av1LoopRestoration.BoxSumVector128ForTest(lrSq, lrSum, lrTmp, 32, 9, is5x5: false);
        Av1LoopRestoration.BoxSumVector128ForTest(lrSq, lrSum, lrTmp, 32, 9, is5x5: true);
        Av1LoopRestoration.BlendSgrByteVector128ForTest(lrDst, 0, 65, 0, 0, 65, 4, d0, d1, 35, 42);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Av1CdefFilter.FindDirectionByteVector128ForTest(cdefSrc, stride, out _);
        Av1CdefFilter.FilterBlockByteVector128ForTest(cdefDst, cdefSrc, cdefOrigin, 8, stride, 9, 2, 3, 5, 8, 8, false, true, false, true);
        Av1LoopFilter.FilterEdgeHByteVector128ForTest(lfBuf, 8 * stride, stride, 40, 20, 2, 16);
        Av1LoopFilter.FilterEdgeVByteFastForTest(lfBuf, 8, stride, 40, 20, 2, 16);
        Av1LoopRestoration.ApplyWienerStripeVector128ForTest(lrDst, 0, 65, lrTmp, 0, 0, 65, 4, lr, lrHor);
        Av1LoopRestoration.BoxSumVector128ForTest(lrSq, lrSum, lrTmp, 32, 9, is5x5: false);
        Av1LoopRestoration.BoxSumVector128ForTest(lrSq, lrSum, lrTmp, 32, 9, is5x5: true);
        Av1LoopRestoration.BlendSgrByteVector128ForTest(lrDst, 0, 65, 0, 0, 65, 4, d0, d1, 35, 42);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void FilterCdefBlockScalarRef(
        byte[] dst, byte[] patch, int origin, int dstStride, int srcStride,
        int priStrength, int secStrength, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
    {
        static int Constrain(int diff, int str, int damp)
        {
            if (str == 0) return 0;
            int shift = Math.Max(0, damp - Av1Constants.FloorLog2(str));
            int adiff = Math.Abs(diff);
            int val = Math.Min(adiff, Math.Max(0, str - (adiff >> shift)));
            return diff < 0 ? -val : (diff > 0 ? val : 0);
        }

        bool InBounds(int x, int y) =>
            x >= (haveLeft ? -2 : 0) && x < w + (haveRight ? 2 : 0) &&
            y >= (haveTop ? -2 : 0) && y < h + (haveBottom ? 2 : 0);

        int priTap0 = 4 - (priStrength & 1);
        int priTap1 = (priTap0 & 3) | 2;
        ReadOnlySpan<sbyte> dirs = Av1Tables.CdefDirections;
        int offP0 = dirs[((dir + 2) * 2) + 0];
        int offP1 = dirs[((dir + 2) * 2) + 1];
        int offS0a = dirs[((dir + 4) * 2) + 0];
        int offS0b = dirs[(dir * 2) + 0];
        int offS1a = dirs[((dir + 4) * 2) + 1];
        int offS1b = dirs[(dir * 2) + 1];

        bool clampMinMax = priStrength != 0 && secStrength != 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int px = patch[origin + (y * srcStride) + x];
                int sum = 0, minV = px, maxV = px;
                void Tap(int off, int wt, int str, int damp)
                {
                    int dy = Math.DivRem(off + 2 * 12 + 2, 12, out int rem) - 2;
                    int dx = rem - 2;
                    if (!InBounds(x + dx, y + dy)) return;
                    int p = patch[origin + ((y + dy) * srcStride) + (x + dx)];
                    sum += wt * Constrain(p - px, str, damp);
                    if (clampMinMax) { if (p < minV) minV = p; if (p > maxV) maxV = p; }
                }
                if (priStrength != 0)
                {
                    Tap(offP0, priTap0, priStrength, damping);
                    Tap(-offP0, priTap0, priStrength, damping);
                    Tap(offP1, priTap1, priStrength, damping);
                    Tap(-offP1, priTap1, priStrength, damping);
                }
                if (secStrength != 0)
                {
                    Tap(offS0a, 2, secStrength, damping);
                    Tap(-offS0a, 2, secStrength, damping);
                    Tap(offS0b, 2, secStrength, damping);
                    Tap(-offS0b, 2, secStrength, damping);
                    Tap(offS1a, 1, secStrength, damping);
                    Tap(-offS1a, 1, secStrength, damping);
                    Tap(offS1b, 1, secStrength, damping);
                    Tap(-offS1b, 1, secStrength, damping);
                }
                int res = px + (((sum + (sum >> 31)) + 8) >> 4);
                if (clampMinMax) res = Math.Clamp(res, minV, maxV);
                dst[(y * dstStride) + x] = (byte)Math.Clamp(res, 0, 255);
            }
        }
    }

    private static void FilterEdgeScalarRef(byte[] buf, int offset, int strideA, int strideB, int eLim, int iLim, int hThresh, int wd)
    {
        for (int k = 0; k < 4; k++)
        {
            int o = offset + (k * strideA);
            int p1 = buf[o - (2 * strideB)], p0 = buf[o - strideB], q0 = buf[o], q1 = buf[o + strideB];
            if (Math.Abs(p1 - p0) > iLim || Math.Abs(q1 - q0) > iLim) continue;
            if ((Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) >> 1) > eLim) continue;
            int p2 = 0, q2 = 0, p3 = 0, q3 = 0;
            if (wd > 4)
            {
                p2 = buf[o - (3 * strideB)]; q2 = buf[o + (2 * strideB)];
                if (Math.Abs(p2 - p1) > iLim || Math.Abs(q2 - q1) > iLim) continue;
                if (wd > 6)
                {
                    p3 = buf[o - (4 * strideB)]; q3 = buf[o + (3 * strideB)];
                    if (Math.Abs(p3 - p2) > iLim || Math.Abs(q3 - q2) > iLim) continue;
                }
            }
            bool flat8In = wd >= 6 && Math.Abs(p2 - p0) <= 1 && Math.Abs(p1 - p0) <= 1 &&
                           Math.Abs(q1 - q0) <= 1 && Math.Abs(q2 - q0) <= 1 &&
                           (wd < 8 || (Math.Abs(p3 - p0) <= 1 && Math.Abs(q3 - q0) <= 1));
            if (wd >= 16 && flat8In)
            {
                int p6 = buf[o - (7 * strideB)], p5 = buf[o - (6 * strideB)], p4 = buf[o - (5 * strideB)];
                int q4 = buf[o + (4 * strideB)], q5 = buf[o + (5 * strideB)], q6 = buf[o + (6 * strideB)];
                if (Math.Abs(p6 - p0) <= 1 && Math.Abs(p5 - p0) <= 1 && Math.Abs(p4 - p0) <= 1 &&
                    Math.Abs(q4 - q0) <= 1 && Math.Abs(q5 - q0) <= 1 && Math.Abs(q6 - q0) <= 1)
                {
                    buf[o - (6 * strideB)] = (byte)((p6 * 7 + p5 * 2 + p4 * 2 + p3 + p2 + p1 + p0 + q0 + 8) >> 4);
                    buf[o - (5 * strideB)] = (byte)((p6 * 5 + p5 * 2 + p4 * 2 + p3 * 2 + p2 + p1 + p0 + q0 + q1 + 8) >> 4);
                    buf[o - (4 * strideB)] = (byte)((p6 * 4 + p5 + p4 * 2 + p3 * 2 + p2 * 2 + p1 + p0 + q0 + q1 + q2 + 8) >> 4);
                    buf[o - (3 * strideB)] = (byte)((p6 * 3 + p5 + p4 + p3 * 2 + p2 * 2 + p1 * 2 + p0 + q0 + q1 + q2 + q3 + 8) >> 4);
                    buf[o - (2 * strideB)] = (byte)((p6 * 2 + p5 + p4 + p3 + p2 * 2 + p1 * 2 + p0 * 2 + q0 + q1 + q2 + q3 + q4 + 8) >> 4);
                    buf[o - strideB]       = (byte)((p6 + p5 + p4 + p3 + p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + q2 + q3 + q4 + q5 + 8) >> 4);
                    buf[o]                 = (byte)((p5 + p4 + p3 + p2 + p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + q3 + q4 + q5 + q6 + 8) >> 4);
                    buf[o + strideB]       = (byte)((p4 + p3 + p2 + p1 + p0 + q0 * 2 + q1 * 2 + q2 * 2 + q3 + q4 + q5 + q6 * 2 + 8) >> 4);
                    buf[o + (2 * strideB)] = (byte)((p3 + p2 + p1 + p0 + q0 + q1 * 2 + q2 * 2 + q3 * 2 + q4 + q5 + q6 * 3 + 8) >> 4);
                    buf[o + (3 * strideB)] = (byte)((p2 + p1 + p0 + q0 + q1 + q2 * 2 + q3 * 2 + q4 * 2 + q5 + q6 * 4 + 8) >> 4);
                    buf[o + (4 * strideB)] = (byte)((p1 + p0 + q0 + q1 + q2 + q3 * 2 + q4 * 2 + q5 * 2 + q6 * 5 + 8) >> 4);
                    buf[o + (5 * strideB)] = (byte)((p0 + q0 + q1 + q2 + q3 + q4 * 2 + q5 * 2 + q6 * 7 + 8) >> 4);
                    continue;
                }
            }
            if (wd >= 8 && flat8In)
            {
                buf[o - (3 * strideB)] = (byte)((p3 * 3 + p2 * 2 + p1 + p0 + q0 + 4) >> 3);
                buf[o - (2 * strideB)] = (byte)((p3 * 2 + p2 + p1 * 2 + p0 + q0 + q1 + 4) >> 3);
                buf[o - strideB]       = (byte)((p3 + p2 + p1 + p0 * 2 + q0 + q1 + q2 + 4) >> 3);
                buf[o]                 = (byte)((p2 + p1 + p0 + q0 * 2 + q1 + q2 + q3 + 4) >> 3);
                buf[o + strideB]       = (byte)((p1 + p0 + q0 + q1 * 2 + q2 + q3 * 2 + 4) >> 3);
                buf[o + (2 * strideB)] = (byte)((p0 + q0 + q1 + q2 * 2 + q3 * 3 + 4) >> 3);
            }
            else if (wd == 6 && flat8In)
            {
                buf[o - (2 * strideB)] = (byte)((p2 * 3 + p1 * 2 + p0 * 2 + q0 + 4) >> 3);
                buf[o - strideB]       = (byte)((p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + 4) >> 3);
                buf[o]                 = (byte)((p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + 4) >> 3);
                buf[o + strideB]       = (byte)((p0 + q0 * 2 + q1 * 2 + q2 * 3 + 4) >> 3);
            }
            else
            {
                bool hev = Math.Abs(p1 - p0) > hThresh || Math.Abs(q1 - q0) > hThresh;
                int f = Math.Clamp((3 * (q0 - p0)) + (hev ? Math.Clamp(p1 - q1, -128, 127) : 0), -128, 127);
                int f1 = Math.Min(f + 4, 127) >> 3;
                int f2 = Math.Min(f + 3, 127) >> 3;
                buf[o - strideB] = (byte)Math.Clamp(p0 + f2, 0, 255);
                buf[o] = (byte)Math.Clamp(q0 - f1, 0, 255);
                if (!hev)
                {
                    int fh = (f1 + 1) >> 1;
                    buf[o - (2 * strideB)] = (byte)Math.Clamp(p1 + fh, 0, 255);
                    buf[o + strideB] = (byte)Math.Clamp(q1 - fh, 0, 255);
                }
            }
        }
    }

    private static void ApplyWienerScalarRef(byte[] dst, int stride, int[] tmp, int tmpStride, int w, int h, Av1RestorationUnit lr)
    {
        int fh0 = lr.FilterH0, fh1 = lr.FilterH1, fh2 = lr.FilterH2, fh3 = 128 - ((fh0 + fh1 + fh2) * 2);
        int fv0 = lr.FilterV0, fv1 = lr.FilterV1, fv2 = lr.FilterV2, fv3 = 128 - ((fv0 + fv1 + fv2) * 2);
        int[] hor = new int[(h + 6) * w];
        for (int j = 0; j < h + 6; j++)
        {
            for (int i = 0; i < w; i++)
            {
                int t = (j * tmpStride) + i;
                int sum = (1 << 14) + 4 + (tmp[t] + tmp[t + 6]) * fh0 + (tmp[t + 1] + tmp[t + 5]) * fh1 + (tmp[t + 2] + tmp[t + 4]) * fh2 + tmp[t + 3] * fh3;
                hor[(j * w) + i] = Math.Clamp(sum >> 3, 0, 8191);
            }
        }
        for (int j = 0; j < h; j++)
        {
            for (int i = 0; i < w; i++)
            {
                int sum = -262144 + 1024 + (hor[(j * w) + i] + hor[((j + 6) * w) + i]) * fv0 +
                          (hor[((j + 1) * w) + i] + hor[((j + 5) * w) + i]) * fv1 +
                          (hor[((j + 2) * w) + i] + hor[((j + 4) * w) + i]) * fv2 +
                          hor[((j + 3) * w) + i] * fv3;
                dst[(j * stride) + i] = (byte)Math.Clamp(sum >> 11, 0, 255);
            }
        }
    }

    private static bool RegionEqual(int[] actual, int[] expected, int stride, int bw, int h)
    {
        for (int y = 2; y < h - 2; y++)
        {
            for (int x = 2; x < bw - 2; x++)
            {
                if (actual[(y * stride) + x] != expected[(y * stride) + x])
                    return false;
            }
        }
        return true;
    }

    private static void BoxSumScalarRef(int[] sq, int[] sum, int[] src, int stride, int w, int h, int radius)
    {
        for (int y = 2; y < h - 2; y++)
        {
            for (int x = 2; x < w - 2; x++)
            {
                int s = 0, q = 0;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int v = src[((y + dy) * stride) + (x + dx)];
                        s += v;
                        q += v * v;
                    }
                }
                sum[(y * stride) + x] = s;
                sq[(y * stride) + x] = q;
            }
        }
    }
}
