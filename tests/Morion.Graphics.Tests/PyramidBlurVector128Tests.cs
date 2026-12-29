using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Pyramid / Alpha / Q8 Gaussian Blur 跨平台 <c>Vector128&lt;T&gt;</c> 路徑與純量基準完全一致且熱路徑零配置。
/// </summary>
[TestClass]
public sealed class PyramidBlurVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static uint NextRand(ref uint state)
    {
        state = (state * 1664525u) + 1013904223u;
        return state;
    }

    private static byte[] MakeRandomRgba(int pixelCount, uint seed, bool mixedAlpha = true)
    {
        byte[] buf = new byte[pixelCount * 4];
        byte[] alphaPool = [0, 1, 17, 64, 127, 128, 200, 254, 255];
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            buf[o] = (byte)(NextRand(ref seed) & 0xFF);
            buf[o + 1] = (byte)(NextRand(ref seed) & 0xFF);
            buf[o + 2] = (byte)(NextRand(ref seed) & 0xFF);
            buf[o + 3] = mixedAlpha ? alphaPool[NextRand(ref seed) % (uint)alphaPool.Length] : (byte)255;
        }
        return buf;
    }

    private static void ScalarPremulPixel(byte[] src, int o, out int r, out int g, out int b, out int a)
    {
        a = src[o + 3];
        if (a == 255) { r = src[o]; g = src[o + 1]; b = src[o + 2]; }
        else if (a == 0) { r = g = b = 0; }
        else
        {
            int tr = (src[o] * a) + 128, tg = (src[o + 1] * a) + 128, tb = (src[o + 2] * a) + 128;
            r = (tr + (tr >> 8)) >> 8;
            g = (tg + (tg >> 8)) >> 8;
            b = (tb + (tb >> 8)) >> 8;
        }
    }

    private static bool ScalarUnpremulInPlace(byte[] buf, int count)
    {
        bool anyNonOpaque = false;
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            byte a = buf[o + 3];
            if (a == 255) continue;
            anyNonOpaque = true;
            if (a == 0) { buf[o] = buf[o + 1] = buf[o + 2] = 0; continue; }
            float inv = 255f / a;
            buf[o] = (byte)Math.Min(255, (int)((buf[o] * inv) + 0.5f));
            buf[o + 1] = (byte)Math.Min(255, (int)((buf[o + 1] * inv) + 0.5f));
            buf[o + 2] = (byte)Math.Min(255, (int)((buf[o + 2] * inv) + 0.5f));
        }
        return anyNonOpaque;
    }

    private static byte AvgByte(int a, int b) => (byte)((a + b + 1) >> 1);
    private static byte Avg31(int cur, int nbr) => (byte)((cur + ((cur + nbr + 1) >> 1) + 1) >> 1);

    private static void ScalarDownsample2x2(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, bool premultiply)
    {
        for (int dy = 0; dy < dh; dy++)
        {
            int sy0 = dy << 1, sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
            for (int dx = 0; dx < dw; dx++)
            {
                int sx0 = dx << 1, doff = ((dy * dw) + dx) * 4;
                if (sx0 + 1 < sw)
                {
                    int o00 = ((sy0 * sw) + sx0) * 4, o01 = o00 + 4;
                    int o10 = ((sy1 * sw) + sx0) * 4, o11 = o10 + 4;
                    if (premultiply)
                    {
                        ScalarPremulPixel(src, o00, out int r00, out int g00, out int b00, out int a00);
                        ScalarPremulPixel(src, o01, out int r01, out int g01, out int b01, out int a01);
                        ScalarPremulPixel(src, o10, out int r10, out int g10, out int b10, out int a10);
                        ScalarPremulPixel(src, o11, out int r11, out int g11, out int b11, out int a11);
                        dst[doff] = AvgByte(AvgByte(r00, r10), AvgByte(r01, r11));
                        dst[doff + 1] = AvgByte(AvgByte(g00, g10), AvgByte(g01, g11));
                        dst[doff + 2] = AvgByte(AvgByte(b00, b10), AvgByte(b01, b11));
                        dst[doff + 3] = AvgByte(AvgByte(a00, a10), AvgByte(a01, a11));
                    }
                    else
                    {
                        for (int c = 0; c < 4; c++)
                            dst[doff + c] = AvgByte(AvgByte(src[o00 + c], src[o10 + c]), AvgByte(src[o01 + c], src[o11 + c]));
                    }
                }
                else
                {
                    int o0 = ((sy0 * sw) + (sw - 1)) * 4, o1 = ((sy1 * sw) + (sw - 1)) * 4;
                    if (premultiply)
                    {
                        ScalarPremulPixel(src, o0, out int r0, out int g0, out int b0, out int a0);
                        ScalarPremulPixel(src, o1, out int r1, out int g1, out int b1, out int a1);
                        dst[doff] = AvgByte(r0, r1); dst[doff + 1] = AvgByte(g0, g1);
                        dst[doff + 2] = AvgByte(b0, b1); dst[doff + 3] = AvgByte(a0, a1);
                    }
                    else
                    {
                        for (int c = 0; c < 4; c++) dst[doff + c] = AvgByte(src[o0 + c], src[o1 + c]);
                    }
                }
            }
        }
    }

    private static void ScalarSymmetricQ8Pass(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int width, int height, ReadOnlySpan<ushort> weights, int radius, bool forceOpaqueAlpha)
    {
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                int so = (y * srcStride) + (x * 4);
                int r = (src[so] * weights[0]) + 128;
                int g = (src[so + 1] * weights[0]) + 128;
                int b = (src[so + 2] * weights[0]) + 128;
                int a = (src[so + 3] * weights[0]) + 128;
                for (int k = 1; k <= radius; k++)
                {
                    int ym = Math.Max(0, y - k), yp = Math.Min(height - 1, y + k);
                    int om = (ym * srcStride) + (x * 4), op = (yp * srcStride) + (x * 4);
                    int w = weights[k];
                    r += (src[om] + src[op]) * w;
                    g += (src[om + 1] + src[op + 1]) * w;
                    b += (src[om + 2] + src[op + 2]) * w;
                    a += (src[om + 3] + src[op + 3]) * w;
                }
                int dOff = (x * dstStride) + (y * 4);
                dstT[dOff] = (byte)(r >> 8);
                dstT[dOff + 1] = (byte)(g >> 8);
                dstT[dOff + 2] = (byte)(b >> 8);
                dstT[dOff + 3] = forceOpaqueAlpha ? (byte)255 : (byte)(a >> 8);
            }
        }
    }

    /// <summary>驗證 PremultiplyRangeVector128ForTest 在全尾端長度與混合 Alpha 下與純量位元級一致且暖機後零配置。</summary>
    [TestMethod]
    public void Given_TailWidthsAndMixedAlpha_When_PremultiplyVector128_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        byte[] warmSrc = MakeRandomRgba(65, 0x11223344u);
        byte[] warmDst = new byte[65 * 4];
        ImageFilter.PremultiplyRangeVector128ForTest(warmSrc, warmDst, 65);
        bool allMatch = true;

        // Act
        long alloc = 0;
        foreach (int w in TailWidths)
        {
            byte[] src = MakeRandomRgba(w, 0x10203040u + (uint)w);
            byte[] act = new byte[w * 4], exp = new byte[w * 4];
            long before = GC.GetAllocatedBytesForCurrentThread();
            ImageFilter.PremultiplyRangeVector128ForTest(src, act, w);
            alloc += GC.GetAllocatedBytesForCurrentThread() - before;
            for (int i = 0; i < w; i++)
            {
                ScalarPremulPixel(src, i * 4, out int r, out int g, out int b, out int a);
                int o = i * 4;
                exp[o] = (byte)r; exp[o + 1] = (byte)g; exp[o + 2] = (byte)b; exp[o + 3] = (byte)a;
            }
            if (!exp.AsSpan().SequenceEqual(act)) allMatch = false;
        }

        // Assert
        Assert.IsTrue(allMatch, "PremultiplyRangeVector128ForTest 與純量基準不一致。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 UnpremultiplyRangeVector128ForTest 在全尾端長度與全不透明/混合 Alpha 下誤差不超過 1 LSB 且零配置。</summary>
    [TestMethod]
    public void Given_TailWidthsAndOpaqueOrMixedAlpha_When_UnpremultiplyVector128_Then_Within1LsbAndZeroAlloc()
    {
        // Arrange
        byte[] warm = MakeRandomRgba(65, 0x55667788u);
        ImageFilter.UnpremultiplyRangeVector128ForTest(warm, 65);
        int maxDiff = 0;
        bool flagsMatch = true;

        // Act
        long alloc = 0;
        foreach (int w in TailWidths)
        {
            foreach (bool mixed in new[] { false, true })
            {
                byte[] act = MakeRandomRgba(w, 0x22446688u + (uint)w, mixed);
                byte[] exp = (byte[])act.Clone();
                long before = GC.GetAllocatedBytesForCurrentThread();
                bool actFlag = ImageFilter.UnpremultiplyRangeVector128ForTest(act, w);
                alloc += GC.GetAllocatedBytesForCurrentThread() - before;
                bool expFlag = ScalarUnpremulInPlace(exp, w);
                if (actFlag != expFlag) flagsMatch = false;
                for (int i = 0; i < act.Length; i++) maxDiff = Math.Max(maxDiff, Math.Abs(act[i] - exp[i]));
            }
        }

        // Assert
        Assert.IsTrue(flagsMatch, "Unpremultiply anyNonOpaque 旗標不一致。");
        Assert.IsTrue(maxDiff <= 1, $"最大誤差 {maxDiff} 超過 1 LSB。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 DownsampleBox2x2Vector128ForTest 在奇偶尾端尺寸與預乘開關下與純量誤差不超過 1 LSB（不預乘為位元級一致）。</summary>
    [TestMethod]
    public void Given_OddAndEvenSizes_When_DownsampleBox2x2Vector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        (int W, int H)[] sizes = [(1, 1), (3, 3), (4, 5), (7, 9), (8, 8), (9, 11), (15, 17), (16, 16), (17, 19), (31, 33), (33, 35), (65, 65)];
        byte[] wSrc = MakeRandomRgba(65 * 65, 0xAABBCCDDu);
        byte[] wDst = new byte[33 * 33 * 4];
        ImageFilter.DownsampleBox2x2Vector128ForTest(wSrc, 65, 65, wDst, 33, 33, false);
        ImageFilter.DownsampleBox2x2Vector128ForTest(wSrc, 65, 65, wDst, 33, 33, true);
        int maxDiffNonPremul = 0, maxDiffPremul = 0;

        // Act
        long alloc = 0;
        foreach (var (sw, sh) in sizes)
        {
            int dw = (sw + 1) >> 1, dh = (sh + 1) >> 1;
            byte[] src = MakeRandomRgba(sw * sh, (uint)(sw * 97 + sh));
            foreach (bool pm in new[] { false, true })
            {
                byte[] act = new byte[dw * dh * 4], exp = new byte[dw * dh * 4];
                long before = GC.GetAllocatedBytesForCurrentThread();
                ImageFilter.DownsampleBox2x2Vector128ForTest(src, sw, sh, act, dw, dh, pm);
                alloc += GC.GetAllocatedBytesForCurrentThread() - before;
                ScalarDownsample2x2(src, sw, sh, exp, dw, dh, pm);
                for (int i = 0; i < exp.Length; i++)
                {
                    int d = Math.Abs(act[i] - exp[i]);
                    if (pm) maxDiffPremul = Math.Max(maxDiffPremul, d);
                    else maxDiffNonPremul = Math.Max(maxDiffNonPremul, d);
                }
            }
        }

        // Assert
        Assert.IsTrue(maxDiffNonPremul <= 1, $"Non-premultiply 2x2 最大誤差 {maxDiffNonPremul} 超過 1 LSB。");
        Assert.IsTrue(maxDiffPremul <= 1, $"Premultiply 2x2 最大誤差 {maxDiffPremul} 超過 1 LSB。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 DownsampleBox2x1 與 DownsampleBox1x2 Vector128 在全尾端寬高下與純量基準一致。</summary>
    [TestMethod]
    public void Given_OddAndEvenSizes_When_Downsample2x1And1x2Vector128_Then_BitExactWithScalar()
    {
        // Arrange
        int[] dims = [1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 33, 65];
        bool allMatch = true;

        // Act
        foreach (int sw in dims)
        {
            int dw = (sw + 1) >> 1, h = 5;
            byte[] src = MakeRandomRgba(sw * h, (uint)(sw * 31));
            foreach (bool pm in new[] { false, true })
            {
                byte[] act21 = new byte[dw * h * 4], exp21 = new byte[dw * h * 4];
                ImageFilter.DownsampleBox2x1Vector128ForTest(src, sw, h, act21, dw, pm);
                for (int y = 0; y < h; y++)
                    for (int dx = 0; dx < dw; dx++)
                    {
                        int sx0 = dx << 1, doff = ((y * dw) + dx) * 4;
                        if (sx0 + 1 < sw)
                        {
                            int o0 = ((y * sw) + sx0) * 4, o1 = o0 + 4;
                            if (pm)
                            {
                                ScalarPremulPixel(src, o0, out int r0, out int g0, out int b0, out int a0);
                                ScalarPremulPixel(src, o1, out int r1, out int g1, out int b1, out int a1);
                                exp21[doff] = AvgByte(r0, r1); exp21[doff + 1] = AvgByte(g0, g1);
                                exp21[doff + 2] = AvgByte(b0, b1); exp21[doff + 3] = AvgByte(a0, a1);
                            }
                            else for (int c = 0; c < 4; c++) exp21[doff + c] = AvgByte(src[o0 + c], src[o1 + c]);
                        }
                        else
                        {
                            int o0 = ((y * sw) + sw - 1) * 4;
                            if (pm)
                            {
                                ScalarPremulPixel(src, o0, out int r0, out int g0, out int b0, out int a0);
                                exp21[doff] = (byte)r0; exp21[doff + 1] = (byte)g0; exp21[doff + 2] = (byte)b0; exp21[doff + 3] = (byte)a0;
                            }
                            else for (int c = 0; c < 4; c++) exp21[doff + c] = src[o0 + c];
                        }
                    }
                if (!exp21.AsSpan().SequenceEqual(act21)) allMatch = false;

                int sh = sw, dh = (sh + 1) >> 1, w = 9;
                byte[] src12 = MakeRandomRgba(w * sh, (uint)(sh * 53));
                byte[] act12 = new byte[w * dh * 4], exp12 = new byte[w * dh * 4];
                ImageFilter.DownsampleBox1x2Vector128ForTest(src12, w, sh, act12, dh, pm);
                for (int dy = 0; dy < dh; dy++)
                {
                    int sy0 = dy << 1, sy1 = sy0 + 1 < sh ? sy0 + 1 : sh - 1;
                    for (int x = 0; x < w; x++)
                    {
                        int o0 = ((sy0 * w) + x) * 4, o1 = ((sy1 * w) + x) * 4, doff = ((dy * w) + x) * 4;
                        if (pm)
                        {
                            ScalarPremulPixel(src12, o0, out int r0, out int g0, out int b0, out int a0);
                            ScalarPremulPixel(src12, o1, out int r1, out int g1, out int b1, out int a1);
                            exp12[doff] = AvgByte(r0, r1); exp12[doff + 1] = AvgByte(g0, g1);
                            exp12[doff + 2] = AvgByte(b0, b1); exp12[doff + 3] = AvgByte(a0, a1);
                        }
                        else for (int c = 0; c < 4; c++) exp12[doff + c] = AvgByte(src12[o0 + c], src12[o1 + c]);
                    }
                }
                if (!exp12.AsSpan().SequenceEqual(act12)) allMatch = false;
            }
        }

        // Assert
        Assert.IsTrue(allMatch, "DownsampleBox2x1 / 1x2 Vector128 與純量基準不一致。");
    }

    /// <summary>驗證 RunSymmetricQ8PassVector128 在全尾端寬高、不同半徑與 forceOpaqueAlpha 下與純量位元級一致且單執行緒零配置。</summary>
    [TestMethod]
    public void Given_TailDimensionsAndRadii_When_RunSymmetricQ8PassVector128_Then_BitExactAndZeroAlloc()
    {
        // Arrange
        Span<ushort> weights = stackalloc ushort[11];
        ImageFilter.BuildSymmetricGaussianWeightsQ8(2.4f, weights, out int radius);
        byte[] wSrc = MakeRandomRgba(33 * 17, 0x778899AAu);
        byte[] wDst = new byte[33 * 17 * 4];
        ImageFilter.RunSymmetricQ8PassVector128(wSrc, 33 * 4, wDst, 17 * 4, 33, 17, weights, radius, forceOpaqueAlpha: false);
        ImageFilter.RunSymmetricQ8PassVector128(wSrc, 33 * 4, wDst, 17 * 4, 33, 17, weights, radius, forceOpaqueAlpha: true);
        (int W, int H)[] sizes = [(4, 1), (5, 3), (7, 4), (8, 5), (9, 15), (15, 16), (16, 17), (17, 33), (33, 17), (65, 9)];
        bool allMatch = true;
        string allocInfo = "";

        // Act
        long alloc = 0;
        foreach (var (w, h) in sizes)
        {
            byte[] src = MakeRandomRgba(w * h, (uint)(w * 41 + h));
            foreach (bool opaque in new[] { false, true })
            {
                byte[] act = new byte[w * h * 4], exp = new byte[w * h * 4];
                long before = GC.GetAllocatedBytesForCurrentThread();
                ImageFilter.RunSymmetricQ8PassVector128(src, w * 4, act, h * 4, w, h, weights, radius, opaque);
                long delta = GC.GetAllocatedBytesForCurrentThread() - before;
                if (delta != 0) allocInfo += $"[{w}x{h} op={opaque}:{delta}]";
                alloc += delta;
                ScalarSymmetricQ8Pass(src, w * 4, exp, h * 4, w, h, weights, radius, opaque);
                if (!exp.AsSpan().SequenceEqual(act)) allMatch = false;
            }
        }

        // Assert
        Assert.IsTrue(allMatch, "RunSymmetricQ8PassVector128 與純量基準不一致。");
        Assert.AreEqual(0L, alloc, $"alloc={alloc} {allocInfo}");
    }

    /// <summary>驗證 UpsampleRowX2 與 UpsampleLinearY2 Vector128 在奇偶目標尺寸與反預乘下與純量一致且零配置。</summary>
    [TestMethod]
    public void Given_EvenAndOddTargetDims_When_UpsampleVector128_Then_MatchesScalarAndZeroAlloc()
    {
        // Arrange
        int[] sws = [1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        byte[] wSrc = MakeRandomRgba(65 * 4, 0x12123434u);
        byte[] wDst = new byte[130 * 8 * 4];
        ImageFilter.UpsampleRowX2Vector128ForTest(wSrc, 65, wDst, 130, false);
        ImageFilter.UpsampleRowX2Vector128ForTest(wSrc, 65, wDst, 130, true);
        ImageFilter.UpsampleLinearY2Vector128ForTest(wSrc, 65, 4, wDst, 8, false);
        ImageFilter.UpsampleLinearY2Vector128ForTest(wSrc, 65, 4, wDst, 8, true);
        int maxDiffRaw = 0, maxDiffUnp = 0;

        // Act
        long alloc = 0;
        foreach (int sw in sws)
        {
            byte[] src = MakeRandomRgba(sw, 0x55AA0000u + (uint)sw);
            foreach (int dw in new[] { sw * 2, Math.Max(1, (sw * 2) - 1) })
            {
                foreach (bool unp in new[] { false, true })
                {
                    byte[] act = new byte[dw * 4], exp = new byte[dw * 4];
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    ImageFilter.UpsampleRowX2Vector128ForTest(src, sw, act, dw, unp);
                    alloc += GC.GetAllocatedBytesForCurrentThread() - before;
                    for (int dx = 0; dx < sw; dx++)
                    {
                        int ox = dx << 1;
                        if (ox < dw)
                        {
                            for (int c = 0; c < 4; c++)
                                exp[(ox * 4) + c] = (dx == 0 || ox == dw - 1) ? src[(dx * 4) + c] : Avg31(src[(dx * 4) + c], src[((dx - 1) * 4) + c]);
                        }
                        if (ox + 1 < dw)
                        {
                            int nx = dx + 1 < sw ? dx + 1 : sw - 1;
                            for (int c = 0; c < 4; c++)
                                exp[((ox + 1) * 4) + c] = Avg31(src[(dx * 4) + c], src[(nx * 4) + c]);
                        }
                    }
                    if (unp) ScalarUnpremulInPlace(exp, dw);
                    for (int i = 0; i < exp.Length; i++)
                    {
                        int d = Math.Abs(act[i] - exp[i]);
                        if (unp) maxDiffUnp = Math.Max(maxDiffUnp, d);
                        else maxDiffRaw = Math.Max(maxDiffRaw, d);
                    }
                }
            }
        }

        foreach (int w in new[] { 1, 3, 4, 7, 8, 9, 16, 17, 33, 65 })
        {
            foreach (int sh in new[] { 1, 2, 3, 5 })
            {
                byte[] src = MakeRandomRgba(w * sh, (uint)(w * 73 + sh));
                foreach (int dh in new[] { sh * 2, Math.Max(1, (sh * 2) - 1) })
                {
                    foreach (bool unp in new[] { false, true })
                    {
                        byte[] act = new byte[w * dh * 4], exp = new byte[w * dh * 4];
                        long before = GC.GetAllocatedBytesForCurrentThread();
                        ImageFilter.UpsampleLinearY2Vector128ForTest(src, w, sh, act, dh, unp);
                        alloc += GC.GetAllocatedBytesForCurrentThread() - before;
                        bool oddH = (dh & 1) != 0;
                        for (int y = 0; y < dh; y++)
                        {
                            int sy = y >> 1;
                            int nbr = (y == 0 || (oddH && y == dh - 1)) ? sy : ((y & 1) == 0 ? sy - 1 : (sy + 1 < sh ? sy + 1 : sh - 1));
                            for (int i = 0; i < w * 4; i++)
                                exp[(y * w * 4) + i] = sy == nbr ? src[(sy * w * 4) + i] : Avg31(src[(sy * w * 4) + i], src[(nbr * w * 4) + i]);
                        }
                        if (unp) ScalarUnpremulInPlace(exp, w * dh);
                        for (int i = 0; i < exp.Length; i++)
                        {
                            int d = Math.Abs(act[i] - exp[i]);
                            if (unp) maxDiffUnp = Math.Max(maxDiffUnp, d);
                            else maxDiffRaw = Math.Max(maxDiffRaw, d);
                        }
                    }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, maxDiffRaw);
        Assert.IsTrue(maxDiffUnp <= 1, $"Unpremultiply upsample 最大誤差 {maxDiffUnp} 超過 1 LSB。");
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 MidSigma 與 TwoLevel Pyramid 高斯模糊於奇數尺寸與半透明影像下在所有 SIMD 層皆可穩定輸出。</summary>
    [TestMethod]
    public void Given_OddAndEvenImages_When_MidSigmaAndTwoLevelPyramidBlur_Then_ExpectedDispatchAndOutput()
    {
        // Arrange
        byte[] midPx = MakeRandomRgba(65 * 67, 0xCAFE1234u, mixedAlpha: true);
        var midImg = new RgbaImage(65, 67, midPx, hasNonOpaqueAlpha: true);
        byte[] midDst = new byte[65 * 67 * 4];
        byte[] twoPx = MakeRandomRgba(129 * 131, 0xBEEF5678u, mixedAlpha: false);
        var twoImg = new RgbaImage(129, 131, twoPx, hasNonOpaqueAlpha: false);
        byte[] twoDst = new byte[129 * 131 * 4];

        // Act
        bool midOk = ImageFilter.TryProcessMidSigmaPyramidGaussianBlurInto(midImg.RgbaPixels, 65, 67, true, 3.5f, 3.5f, midDst, out bool midHasAlpha);
        bool twoOk = ImageFilter.TryProcessTwoLevelPyramidGaussianBlurInto(twoImg, 129, 131, 8.5f, 8.5f, twoDst, out bool twoHasAlpha);

        // Assert
        bool expectSimd = Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;
        Assert.AreEqual(expectSimd, midOk);
        Assert.AreEqual(expectSimd, twoOk);
        if (expectSimd)
        {
            Assert.IsTrue(midHasAlpha);
            Assert.IsFalse(twoHasAlpha);
        }
    }

    /// <summary>驗證無效或過短緩衝輸入會安全返回不拋出例外或越界。</summary>
    [TestMethod]
    public void Given_ZeroOrShortBuffers_When_PyramidVector128HelpersCalled_Then_SafeNoOp()
    {
        // Arrange
        byte[] tiny = new byte[4];
        ushort[] weights = [256];

        // Act
        ImageFilter.PremultiplyRangeVector128ForTest(tiny, tiny, 4);
        bool unp = ImageFilter.UnpremultiplyRangeVector128ForTest(tiny, 4);
        ImageFilter.DownsampleBox2x2Vector128ForTest(tiny, 8, 8, tiny, 4, 4, true);
        ImageFilter.DownsampleBox2x1Vector128ForTest(tiny, 8, 2, tiny, 4, true);
        ImageFilter.DownsampleBox1x2Vector128ForTest(tiny, 4, 8, tiny, 4, true);
        ImageFilter.RunSymmetricQ8PassVector128(tiny, 16, tiny, 16, 2, 4, weights, 0, false);
        bool upx = ImageFilter.UpsampleRowX2Vector128ForTest(tiny, 8, tiny, 16, true);
        bool upy = ImageFilter.UpsampleLinearY2Vector128ForTest(tiny, 4, 4, tiny, 8, true);

        // Assert
        Assert.IsFalse(unp || upx || upy);
    }
}
