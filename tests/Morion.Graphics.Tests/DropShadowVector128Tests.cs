using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// Stage 2 Wave B 跨平台 <see cref="System.Runtime.Intrinsics.Vector128{T}"/> 陰影濾鏡
/// （FastDropShadow 與 PyramidDropShadow）位元級等價性、邊界防禦與零配置單元測試。
/// </summary>
[TestClass]
public sealed class DropShadowVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static RgbaImage CreateAlphaSprite(int w, int h, int seed, bool mixedAlpha = true)
    {
        byte[] buf = new byte[w * h * 4];
        var rng = new Random(seed);
        for (int i = 0; i < w * h; i++)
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
        return new RgbaImage(w, h, buf, hasNonOpaqueAlpha: mixedAlpha);
    }

    private static void BoxBlurHorizontal1ByteScalar(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (r <= 0)
        {
            src[..w].CopyTo(dst);
            return;
        }
        int k = (2 * r) + 1;
        ushort recip = (ushort)((65536 + k - 1) / k);
        ushort half = (ushort)(k >> 1);
        for (int x = 0; x < w; x++)
        {
            int acc = 0;
            for (int t = Math.Max(0, x - r); t <= Math.Min(w - 1, x + r); t++)
                acc += src[t];
            dst[x] = (byte)(((acc + half) * recip) >> 16);
        }
    }

    private static void BoxBlurVertical1ByteScalar(ReadOnlySpan<byte> src, Span<byte> dst, int stride, int h, int colLen, int r)
    {
        if (r <= 0)
        {
            src[..(h * stride)].CopyTo(dst);
            return;
        }
        int k = (2 * r) + 1;
        ushort recip = (ushort)((65536 + k - 1) / k);
        ushort half = (ushort)(k >> 1);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < colLen; x++)
            {
                int acc = 0;
                for (int t = Math.Max(0, y - r); t <= Math.Min(h - 1, y + r); t++)
                    acc += src[(t * stride) + x];
                dst[(y * stride) + x] = (byte)(((acc + half) * recip) >> 16);
            }
        }
    }

    /// <summary>
    /// 驗證 FastDropShadow 16 列 Vector128 水平 Box 模糊於全尾端寬度（0..65）與純量完全位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidths_When_BoxBlurHorizontalQuad16DecalVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(101);
        int mismatches = 0;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            byte[] src = new byte[w * 16];
            byte[] actual = new byte[w * 16];
            rng.NextBytes(src);
            int r = Math.Min(3, w - 1);
            ImageFilter.BoxBlurHorizontalQuad16DecalVector128(src, actual, w, r);
            byte[] rowIn = new byte[w], rowOut = new byte[w];
            for (int row = 0; row < 16; row++)
            {
                for (int x = 0; x < w; x++) rowIn[x] = src[(x * 16) + row];
                BoxBlurHorizontal1ByteScalar(rowIn, rowOut, w, r);
                for (int x = 0; x < w; x++)
                    if (actual[(x * 16) + row] != rowOut[x]) mismatches++;
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 驗證 FastDropShadow Vector128 垂直 Box 模糊於多寬度（含 16 對齊與尾端）皆與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    [DataRow(1, 12)]
    [DataRow(16, 12)]
    [DataRow(17, 12)]
    [DataRow(33, 12)]
    [DataRow(64, 15)]
    public void Given_ColumnLengths_When_BoxBlurVerticalBytesDecalVector128_Then_MatchesScalarBitExact(int colLen, int h)
    {
        // Arrange
        byte[] src = new byte[h * colLen];
        new Random(200 + colLen).NextBytes(src);
        byte[] expected = new byte[src.Length];
        byte[] actual = new byte[src.Length];
        int r = Math.Min(3, h - 1);
        BoxBlurVertical1ByteScalar(src, expected, colLen, h, colLen, r);

        // Act
        ImageFilter.BoxBlurVerticalBytesDecalVector128(src, colLen, 0, actual, colLen, 0, h, colLen, r);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證 FastDropShadow Vector128 垂直模糊＋合成於 r=0 及半透明陰影色下與純量路徑完全一致。
    /// </summary>
    [TestMethod]
    [DataRow(0, 255, false)]
    [DataRow(2, 180, false)]
    [DataRow(3, 128, true)]
    public void Given_RadiusAndShadowAlpha_When_BoxBlurVerticalBytesDecalAndCompositeVector128_Then_MatchesScalarBitExact(int r, int colorA, bool shadowOnly)
    {
        // Arrange
        const int w = 37, h = 12;
        RgbaImage sprite = CreateAlphaSprite(w, h, seed: 300 + r + colorA);
        byte[] mid = new byte[w * h];
        new Random(399).NextBytes(mid);
        byte[] dstVec = new byte[w * h * 4];
        byte[] dstRef = new byte[w * h * 4];
        var color = new Color(24, 96, 210, (byte)colorA);
        uint rgb = (uint)color.R | ((uint)color.G << 8) | ((uint)color.B << 16);
        byte[] blurred = new byte[w * h];
        BoxBlurVertical1ByteScalar(mid, blurred, w, h, w, r);
        bool expAlpha = false;
        for (int y = 0; y < h; y++)
        {
            byte[] row = new byte[w];
            for (int x = 0; x < w; x++)
            {
                byte a = blurred[(y * w) + x];
                row[x] = colorA < 255 ? (byte)((((a * colorA) + 128) * 257) >> 16) : a;
            }
            if (ImageFilter.CompositeShadowRowSimd(sprite.RgbaPixels, dstRef, w, y, ref MemoryMarshal.GetArrayDataReference(row), rgb, color, shadowOnly, 0, w))
                expAlpha = true;
        }

        // Act
        bool actAlpha = ImageFilter.BoxBlurVerticalBytesDecalAndCompositeVector128(
            mid, w, sprite.RgbaPixels, dstVec, w, 0, h, w, r, color, shadowOnly);

        // Assert
        Assert.AreEqual(expAlpha, actAlpha);
        CollectionAssert.AreEqual(dstRef, dstVec);
    }

    /// <summary>
    /// 驗證 BoxBlurVerticalBytesDecalAndCompositeVector128 在 colLen &gt; 64 時拋出 ArgumentOutOfRangeException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ColLenGreaterThan64_When_BoxBlurVerticalBytesDecalAndCompositeVector128_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] src = new byte[4 * 65];
        byte[] img = new byte[4 * 65 * 4];

        // Act
        Action act = () => ImageFilter.BoxBlurVerticalBytesDecalAndCompositeVector128(
            src, 65, img, img, 65, 0, 4, 65, 1, new Color(0, 0, 0, 255), shadowOnly: true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 ProcessFastDropShadowInto 在目標緩衝區不足時拋出 ArgumentOutOfRangeException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortDestinationBuffer_When_ProcessFastDropShadowInto_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        RgbaImage sprite = CreateAlphaSprite(32, 32, seed: 401);
        byte[] shortDst = new byte[32];

        // Act
        Action act = () => ImageFilter.ProcessFastDropShadowInto(sprite, shortDst, 2f, 2f, 1.5f, 1.5f, new Color(0, 0, 0, 128), shadowOnly: false);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 TryProcessPyramidDropShadowInto 遇到 NaN 參數時安全返回 false（反面 NaN 防禦測試）。
    /// </summary>
    [TestMethod]
    public void Given_NanSigmaOrOffset_When_TryProcessPyramidDropShadowInto_Then_ReturnsFalse()
    {
        // Arrange
        RgbaImage sprite = CreateAlphaSprite(96, 96, seed: 402);
        byte[] dst = new byte[96 * 96 * 4];

        // Act
        bool handled = ImageFilter.TryProcessPyramidDropShadowInto(
            sprite, dst, float.NaN, 0f, float.NaN, 4f, new Color(0, 0, 0, 180), shadowOnly: false, out _);

        // Assert
        Assert.IsFalse(handled);
    }

    /// <summary>
    /// 驗證金字塔陰影 2×2 Alpha 降採樣、Q8 水平/垂直高斯、Avg31 混色、2× 升採樣與合成之 Vector128 核心皆與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_VariousWidthsAndMixedAlpha_When_PyramidDropShadowVector128Kernels_Then_MatchScalarBitExact()
    {
        // Arrange
        const int sw = 66, sh = 18, dw = 33, dh = 9, rad = 2;
        RgbaImage sprite = CreateAlphaSprite(sw, sh, seed: 501);
        ushort[] weights = [100, 60, 18]; // sum = 256
        byte[] downVec = new byte[dw], downRef = new byte[dw];
        byte[] vSrc = new byte[dw * dh], vVec = new byte[dw * dh], vRef = new byte[dw * dh];
        new Random(502).NextBytes(vSrc);
        byte[] pad = new byte[dw + (rad * 2)];
        vSrc.AsSpan(0, dw).CopyTo(pad.AsSpan(rad, dw));
        byte[] hVec = new byte[dw], hRef = new byte[dw];
        byte[] bNbr = new byte[dw], bVec = new byte[dw], bRef = new byte[dw];
        new Random(503).NextBytes(bNbr);
        byte[] upVec = new byte[sw], upRef = new byte[sw];
        byte[] compVec = new byte[sw * 4], compRef = new byte[sw * 4];
        var color = new Color(10, 20, 30, 190);
        uint rgb = (uint)color.R | ((uint)color.G << 8) | ((uint)color.B << 16);

        // Act
        int gx = ImageFilter.DownsampleAlpha2x2Vector128Core(
            ref sprite.RgbaPixels[0], ref sprite.RgbaPixels[sw * 4], ref downVec[0], 0, 0, dw);
        for (int i = gx; i < dw; i++)
        {
            int o = (i << 1) << 2;
            downVec[i] = (byte)((sprite.RgbaPixels[o + 3] + sprite.RgbaPixels[o + 7] + sprite.RgbaPixels[(sw * 4) + o + 3] + sprite.RgbaPixels[(sw * 4) + o + 7] + 2) >> 2);
        }
        for (int i = 0; i < dw; i++)
        {
            int o = (i << 1) << 2;
            downRef[i] = (byte)((sprite.RgbaPixels[o + 3] + sprite.RgbaPixels[o + 7] + sprite.RgbaPixels[(sw * 4) + o + 3] + sprite.RgbaPixels[(sw * 4) + o + 7] + 2) >> 2);
        }

        int vx = ImageFilter.BlurVerticalAlphaQ8Vector128Core(ref vSrc[0], ref vVec[0], dw, dh, weights, rad, 0);
        for (int x = vx; x < dw; x++)
            for (int y = 0; y < dh; y++)
            {
                int acc = (vSrc[(y * dw) + x] * weights[0]) + 128;
                for (int k = 1; k <= rad; k++)
                    acc += ((y - k >= 0 ? vSrc[((y - k) * dw) + x] : 0) + (y + k < dh ? vSrc[((y + k) * dw) + x] : 0)) * weights[k];
                vVec[(y * dw) + x] = (byte)(acc >> 8);
            }
        for (int x = 0; x < dw; x++)
            for (int y = 0; y < dh; y++)
            {
                int acc = (vSrc[(y * dw) + x] * weights[0]) + 128;
                for (int k = 1; k <= rad; k++)
                    acc += ((y - k >= 0 ? vSrc[((y - k) * dw) + x] : 0) + (y + k < dh ? vSrc[((y + k) * dw) + x] : 0)) * weights[k];
                vRef[(y * dw) + x] = (byte)(acc >> 8);
            }

        int hx = ImageFilter.BlurHorizontalAlphaQ8RowVector128Core(ref pad[0], ref hVec[0], dw, weights, rad, color.A);
        for (int x = hx; x < dw; x++)
        {
            int acc = (pad[x + rad] * weights[0]) + 128;
            for (int k = 1; k <= rad; k++) acc += (pad[x + rad - k] + pad[x + rad + k]) * weights[k];
            hVec[x] = (byte)(((((acc >> 8) * color.A) + 128) * 257) >> 16);
        }
        for (int x = 0; x < dw; x++)
        {
            int acc = (pad[x + rad] * weights[0]) + 128;
            for (int k = 1; k <= rad; k++) acc += (pad[x + rad - k] + pad[x + rad + k]) * weights[k];
            hRef[x] = (byte)(((((acc >> 8) * color.A) + 128) * 257) >> 16);
        }

        int bi = ImageFilter.BlendBytesAvg31Vector128Core(ref vSrc[0], ref bNbr[0], ref bVec[0], 0, dw);
        for (int i = bi; i < dw; i++) bVec[i] = (byte)((vSrc[i] + ((vSrc[i] + bNbr[i] + 1) >> 1) + 1) >> 1);
        for (int i = 0; i < dw; i++) bRef[i] = (byte)((vSrc[i] + ((vSrc[i] + bNbr[i] + 1) >> 1) + 1) >> 1);

        int ux = ImageFilter.UpsampleAlphaRowX2Vector128Core(ref vSrc[0], dw, ref upVec[0], 1);
        for (int dx = ux; dx < dw - 1; dx++)
        {
            upVec[dx << 1] = (byte)((vSrc[dx] + ((vSrc[dx] + vSrc[dx - 1] + 1) >> 1) + 1) >> 1);
            upVec[(dx << 1) + 1] = (byte)((vSrc[dx] + ((vSrc[dx] + vSrc[dx + 1] + 1) >> 1) + 1) >> 1);
        }
        for (int dx = 1; dx < dw - 1; dx++)
        {
            upRef[dx << 1] = (byte)((vSrc[dx] + ((vSrc[dx] + vSrc[dx - 1] + 1) >> 1) + 1) >> 1);
            upRef[(dx << 1) + 1] = (byte)((vSrc[dx] + ((vSrc[dx] + vSrc[dx + 1] + 1) >> 1) + 1) >> 1);
        }

        bool refAlpha = ImageFilter.CompositeShadowRowSimd(sprite.RgbaPixels, compRef, sw, 0, ref upRef[0], rgb, color, shadowOnly: false, 0, sw);
        bool vecAlpha = false;
        int cx = ImageFilter.CompositeShadowRowVector128Core(
            sprite.RgbaPixels, compVec, 0, ref sprite.RgbaPixels[0], ref compVec[0], ref upRef[0],
            rgb, color, shadowOnly: false, 0, sw, ref vecAlpha);

        // Assert
        CollectionAssert.AreEqual(downRef, downVec);
        CollectionAssert.AreEqual(vRef, vVec);
        CollectionAssert.AreEqual(hRef, hVec);
        CollectionAssert.AreEqual(bRef, bVec);
        CollectionAssert.AreEqual(upRef, upVec);
        CollectionAssert.AreEqual(compRef.AsSpan(0, cx * 4).ToArray(), compVec.AsSpan(0, cx * 4).ToArray());
        Assert.IsTrue(vecAlpha == refAlpha || cx < sw);
    }

    /// <summary>
    /// 驗證完整 FastDropShadow 與 PyramidDropShadow 管線（含 σ=1.5 與 σ=6.0）於暖機後執行時，託管堆積配置量嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    [DataRow(1.5f, false)]
    [DataRow(6.0f, false)]
    [DataRow(6.0f, true)]
    public void Given_WarmedUpDropShadowPipelines_When_ProcessFastDropShadowInto_Then_AllocatesZeroBytes(float sigma, bool shadowOnly)
    {
        // Arrange
        RgbaImage sprite = CreateAlphaSprite(96, 96, seed: 601);
        byte[] dst = new byte[96 * 96 * 4];
        var color = new Color(0, 0, 0, 180);
        ImageFilter.ProcessFastDropShadowInto(sprite, dst, 4f, 4f, sigma, sigma, color, shadowOnly);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageFilter.ProcessFastDropShadowInto(sprite, dst, 4f, 4f, sigma, sigma, color, shadowOnly);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證完整 PyramidDropShadow 管線（混合不透明/半透明/全透明像素及奇數寬高 97×95）依硬體向量支援狀態正確處理且不越界。
    /// </summary>
    [TestMethod]
    public void Given_OddSizedMixedAlphaImage_When_TryProcessPyramidDropShadowInto_Then_MatchesHardwareContract()
    {
        // Arrange
        RgbaImage sprite = CreateAlphaSprite(97, 95, seed: 701);
        byte[] dst = new byte[97 * 95 * 4];
        var color = new Color(16, 32, 64, 200);
        bool expectHandled = System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated;

        // Act
        bool handled = ImageFilter.TryProcessPyramidDropShadowInto(
            sprite, dst, 3f, -2f, 5.5f, 4.5f, color, shadowOnly: false, out bool anyAlpha);

        // Assert
        Assert.AreEqual(expectHandled, handled);
        if (expectHandled) Assert.IsTrue(anyAlpha);
    }

    /// <summary>
    /// 驗證最小有效 1×1 影像執行 ProcessFastDropShadowInto（shadowOnly = true）時安全完成且不發生越界。
    /// </summary>
    [TestMethod]
    public void Given_SinglePixelImage_When_ProcessFastDropShadowInto_Then_ComputesShadowSafely()
    {
        // Arrange
        var single = new RgbaImage(1, 1, [255, 0, 0, 200], hasNonOpaqueAlpha: true);
        byte[] dst = new byte[4];

        // Act
        bool hasAlpha = ImageFilter.ProcessFastDropShadowInto(single, dst, 0f, 0f, 1.5f, 1.5f, new Color(10, 20, 30, 255), shadowOnly: true);

        // Assert
        Assert.IsTrue(hasAlpha);
        Assert.AreEqual(10, dst[0]);
        Assert.AreEqual(20, dst[1]);
        Assert.AreEqual(30, dst[2]);
    }
}
