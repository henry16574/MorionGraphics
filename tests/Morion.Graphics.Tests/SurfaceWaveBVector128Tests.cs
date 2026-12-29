using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave B 跨平台 <see cref="Vector128{T}"/> 核心（Gouraud 三角形插值、圖層合成、路徑覆蓋率著色）
/// 之位元／LSB 等價性、邊界防禦、混雜 Alpha 向量與零堆積配置。
/// </summary>
[TestClass]
public sealed class SurfaceWaveBVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 <see cref="AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128"/> 跨全尾端寬度（0..65）
    /// 與正負斜率及上下界鉗制下，與純量 16.16 定點插值位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengthsAndClampingSlopes_When_FillGouraudOpaqueSpanVector128_Then_MatchesScalarBitExactly()
    {
        // Arrange
        int r0 = -20 << 16, g0 = 128 << 16, b0 = 270 << 16;
        int dr = 6 << 16, dg = 3 << 16, db = -7 << 16;
        int mismatches = 0;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] actual = CreatePatternBuffer(len + 4, DestinationMode.Mixed, seed: 10 + len);
            byte[] expected = (byte[])actual.Clone();
            int startByte = 8;

            int done = AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128(actual, startByte, len, r0, g0, b0, dr, dg, db);
            if (!Vector128.IsHardwareAccelerated || len < 4)
            {
                if (done != 0) mismatches++;
                continue;
            }

            FillGouraudScalarReference(expected, startByte, done, r0, g0, b0, dr, dg, db);
            mismatches += CountByteDiffs(expected, actual);
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 測試 <see cref="AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128"/> 在負位移與緩衝長度不足時安全回傳 0。
    /// </summary>
    [TestMethod]
    public void Given_InvalidGouraudSpanBounds_When_FillGouraudOpaqueSpanVector128_Then_ReturnsZero()
    {
        // Arrange
        byte[] dst = new byte[16];

        // Act
        int negOffset = AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128(dst, -4, 4, 0, 0, 0, 0, 0, 0);
        int shortBuf = AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128(dst, 0, 8, 0, 0, 0, 0, 0, 0);

        // Assert
        Assert.AreEqual(0, negOffset + shortBuf);
    }

    /// <summary>
    /// 測試端對端 <c>AdvancedPrimitiveRasterizer.DrawVertices</c> 不透明 Gouraud 三角形可正常光柵化且無例外。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueGouraudTriangle_When_DrawVertices_Then_FillsInteriorPixelsOpaque()
    {
        // Arrange
        int w = 48, h = 48;
        byte[] buf = new byte[w * h * 4];
        PointF[] pts = [new(2f, 2f), new(46f, 6f), new(20f, 44f)];
        Color[] clrs = [new(255, 0, 0, 255), new(0, 255, 0, 255), new(0, 0, 255, 255)];
        var paint = new Paint { BlendMode = BlendMode.SrcOver };

        // Act
        AdvancedPrimitiveRasterizer.DrawVertices(
            buf, w, h, VertexMode.Triangles, pts, clrs, [], [], paint, Transform2D.Identity, 1f, new RectF(0f, 0f, w, h), null);

        // Assert
        int centerAlpha = buf[(((20 * w) + 20) * 4) + 3];
        Assert.AreEqual(255, centerAlpha);
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128"/> 跨全尾端寬度（0..65）、
    /// 不透明度係數 {0, 128, 255, 256} 及不透明／透明／混合目的地皆與純量參考位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengthsOpacitiesAndModes_When_CompositeLayerSpanSrcOverVector128_Then_MatchesScalarBitExactly()
    {
        // Arrange
        int[] opFixedList = [0, 128, 255, 256];
        int mismatches = 0;

        // Act
        foreach (int opFixed in opFixedList)
        {
            foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Empty, DestinationMode.Mixed })
            {
                foreach (int len in TailLengths)
                {
                    byte[] src = CreatePatternBuffer(len + 2, DestinationMode.Mixed, seed: 100 + len + opFixed);
                    byte[] actual = CreatePatternBuffer(len + 2, mode, seed: 200 + len + ((int)mode * 30));
                    byte[] expected = (byte[])actual.Clone();

                    int done = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 4, actual, 4, len, opFixed);
                    if (!Vector128.IsHardwareAccelerated || len < 4)
                    {
                        if (done != 0) mismatches++;
                        continue;
                    }

                    CompositeLayerScalarReference(src, 4, expected, 4, done, opFixed);
                    mismatches += CountByteDiffs(expected, actual);
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 測試同一 128-bit 向量內混雜全透明（0）、半透明（128）與不透明（255）目標像素，
    /// 以及全零來源 Alpha 略過行為於 <see cref="SoftwareGraphicsBackend.CompositeLayerSpanSrcOver"/> 完全正確。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaInSingleVector128AndZeroSource_When_CompositeLayerSpanSrcOver_Then_MatchesScalarBitExactly()
    {
        // Arrange
        byte[] mixedSrc =
        [
            200, 100, 50, 180,
            10, 250, 90, 0,
            255, 255, 255, 255,
            30, 60, 220, 120
        ];
        byte[] zeroSrc = new byte[16];
        byte[] actual =
        [
            10, 20, 30, 255,
            40, 50, 60, 0,
            70, 80, 90, 128,
            100, 110, 120, 255
        ];
        byte[] expected = (byte[])actual.Clone();

        // Act
        SoftwareGraphicsBackend.CompositeLayerSpanSrcOver(mixedSrc, 0, actual, 0, 4, 200);
        SoftwareGraphicsBackend.CompositeLayerSpanSrcOver(zeroSrc, 0, actual, 0, 4, 256);
        CompositeLayerScalarReference(mixedSrc, 0, expected, 0, 4, 200);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128"/> 遭遇非法 opFixed 與越界偏移時安全回傳 0。
    /// </summary>
    [TestMethod]
    public void Given_InvalidOpFixedOrBounds_When_CompositeLayerSpanSrcOverVector128_Then_ReturnsZero()
    {
        // Arrange
        byte[] src = new byte[16];
        byte[] dst = new byte[16];

        // Act
        int negOp = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 0, dst, 0, 4, -1);
        int highOp = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 0, dst, 0, 4, 257);
        int negOff = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, -4, dst, 0, 4, 256);
        int shortDst = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 0, dst, 0, 8, 256);

        // Assert
        Assert.AreEqual(0, negOp + highOp + negOff + shortDst);
    }

    /// <summary>
    /// 測試 <see cref="VectorPathRasterizer.ShadeSolidSrcOverSpanVector128"/> 跨全尾端寬度（0..65）、
    /// 全零覆蓋率、滿覆蓋率合併與部分覆蓋率於不透明／透明／混合目的地皆與純量誤差小於等於 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengthsAndCoverageModes_When_ShadeSolidSrcOverSpanVector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var baseColor = new Color(210, 90, 160, 200);
        float opacity = 0.85f;
        Color solidColor = baseColor.ScaleAlpha(opacity);
        float alphaScale = baseColor.A * opacity;
        int maxDiff = 0;

        // Act
        foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Empty, DestinationMode.Mixed })
        {
            foreach (int len in TailLengths)
            {
                float[] cov = CreateCoveragePattern(len, seed: 400 + len);
                byte[] actual = CreatePatternBuffer(len + 4, mode, seed: 500 + len + ((int)mode * 40));
                byte[] expected = (byte[])actual.Clone();

                int done = VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(
                    actual, 0, 2, len, ref MemoryMarshal.GetArrayDataReference(cov), baseColor, solidColor, alphaScale);
                if (!Vector128.IsHardwareAccelerated || len < 4)
                {
                    if (done != 0) maxDiff = 999;
                    continue;
                }

                ShadeCoverageScalarReference(expected, 0, 2, done, cov, baseColor, solidColor, alphaScale);
                int diff = MaxChannelDiff(expected, actual);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max coverage shading diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試 <see cref="VectorPathRasterizer.ShadeSolidSrcOverSpanVector128"/> 面對 NaN、±Inf 覆蓋率與無效緩衝界線時
    /// 不拋出例外且不損壞記憶體。
    /// </summary>
    [TestMethod]
    public void Given_NonFiniteCoverageAndInvalidBounds_When_ShadeSolidSrcOverSpanVector128_Then_HandlesSafely()
    {
        // Arrange
        float[] cov = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f];
        byte[] dst = CreatePatternBuffer(4, DestinationMode.Opaque, seed: 777);
        byte[] small = new byte[8];
        var baseColor = new Color(100, 150, 200, 255);

        // Act
        int nonFiniteAlpha = VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(
            dst, 0, 0, 4, ref MemoryMarshal.GetArrayDataReference(cov), baseColor, baseColor, float.NaN);
        int shortDst = VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(
            small, 0, 0, 4, ref MemoryMarshal.GetArrayDataReference(cov), baseColor, baseColor, 255f);
        int valid = VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(
            dst, 0, 0, 4, ref MemoryMarshal.GetArrayDataReference(cov), baseColor, baseColor, 255f);

        // Assert
        Assert.AreEqual(0, nonFiniteAlpha + shortDst);
        Assert.AreEqual(Vector128.IsHardwareAccelerated ? 4 : 0, valid);
    }

    /// <summary>
    /// 測試 JIT 暖機完成後，三個 Wave B 跨平台 <see cref="Vector128{T}"/> 核心執行期間之託管配置嚴格為 0 bytes。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveBVector128Kernels_When_ExecutedInHotLoop_Then_AllocatesZeroBytes()
    {
        // Arrange
        int n = 64;
        byte[] src = CreatePatternBuffer(n, DestinationMode.Mixed, seed: 11);
        byte[] dst = CreatePatternBuffer(n, DestinationMode.Opaque, seed: 22);
        float[] cov = CreateCoveragePattern(n, seed: 33);
        var clr = new Color(120, 180, 240, 200);

        AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128(dst, 0, n, 0, 64 << 16, 255 << 16, 2 << 16, 1 << 16, -2 << 16);
        SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 0, dst, 0, n, 200);
        VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(dst, 0, 0, n, ref MemoryMarshal.GetArrayDataReference(cov), clr, clr, 200f);

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        _ = AdvancedPrimitiveRasterizer.FillGouraudOpaqueSpanVector128(dst, 0, n, 0, 64 << 16, 255 << 16, 2 << 16, 1 << 16, -2 << 16);
        _ = SoftwareGraphicsBackend.CompositeLayerSpanSrcOverVector128(src, 0, dst, 0, n, 200);
        _ = VectorPathRasterizer.ShadeSolidSrcOverSpanVector128(dst, 0, 0, n, ref MemoryMarshal.GetArrayDataReference(cov), clr, clr, 200f);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private enum DestinationMode
    {
        Opaque = 0,
        Empty = 1,
        Mixed = 2
    }

    private static byte[] CreatePatternBuffer(int pixelCount, DestinationMode mode, int seed)
    {
        var rng = new Random(seed);
        byte[] buf = new byte[pixelCount * 4];
        for (int p = 0; p < pixelCount; p++)
        {
            int i = p * 4;
            buf[i] = (byte)rng.Next(256);
            buf[i + 1] = (byte)rng.Next(256);
            buf[i + 2] = (byte)rng.Next(256);
            buf[i + 3] = mode switch
            {
                DestinationMode.Opaque => 255,
                DestinationMode.Empty => 0,
                _ => (p % 3) switch
                {
                    0 => 255,
                    1 => 0,
                    _ => (byte)rng.Next(1, 255)
                }
            };
        }

        return buf;
    }

    private static float[] CreateCoveragePattern(int count, int seed)
    {
        var rng = new Random(seed);
        float[] cov = new float[count];
        for (int i = 0; i < count; i++)
        {
            cov[i] = (i % 7) switch
            {
                0 => 0f,
                1 => 0.001f,
                2 => 1f,
                3 => 0.999f,
                _ => (float)rng.NextDouble()
            };
        }

        return cov;
    }

    private static void FillGouraudScalarReference(byte[] buffer, int di, int count, int rFix, int gFix, int bFix, int dRdxFix, int dGdxFix, int dBdxFix)
    {
        for (int i = 0; i < count; i++, di += 4)
        {
            int rv = rFix >> 16;
            int gv = gFix >> 16;
            int bv = bFix >> 16;
            buffer[di] = (byte)(rv < 0 ? 0 : (rv > 255 ? 255 : rv));
            buffer[di + 1] = (byte)(gv < 0 ? 0 : (gv > 255 ? 255 : gv));
            buffer[di + 2] = (byte)(bv < 0 ? 0 : (bv > 255 ? 255 : bv));
            buffer[di + 3] = 255;
            rFix += dRdxFix;
            gFix += dGdxFix;
            bFix += dBdxFix;
        }
    }

    private static void CompositeLayerScalarReference(byte[] layerBuf, int srcOffsetBytes, byte[] dstBuf, int dstOffsetBytes, int pixelCount, int opFixed)
    {
        for (int i = 0; i < pixelCount; i++)
        {
            int si = srcOffsetBytes + (i * 4);
            byte la = layerBuf[si + 3];
            if (la == 0) continue;
            int effA = (la * opFixed + 128) >> 8;
            if (effA <= 0) continue;
            int di = dstOffsetBytes + (i * 4);
            if (effA >= 255)
            {
                dstBuf[di] = layerBuf[si];
                dstBuf[di + 1] = layerBuf[si + 1];
                dstBuf[di + 2] = layerBuf[si + 2];
                dstBuf[di + 3] = 255;
            }
            else if (dstBuf[di + 3] == 255)
            {
                int inv = 255 - effA;
                dstBuf[di] = (byte)((((layerBuf[si] * effA) + (dstBuf[di] * inv) + 128) * 257) >> 16);
                dstBuf[di + 1] = (byte)((((layerBuf[si + 1] * effA) + (dstBuf[di + 1] * inv) + 128) * 257) >> 16);
                dstBuf[di + 2] = (byte)((((layerBuf[si + 2] * effA) + (dstBuf[di + 2] * inv) + 128) * 257) >> 16);
            }
            else
            {
                SoftwareGraphicsRasterizer.BlendPixel(dstBuf, di, new Color(layerBuf[si], layerBuf[si + 1], layerBuf[si + 2], (byte)effA));
            }
        }
    }

    private static void ShadeCoverageScalarReference(
        byte[] buffer, int rowByteOffset, int x0, int count, float[] cov, Color baseColor, Color solidOpacityColor, float baseAlphaScale)
    {
        for (int rx = 0; rx < count; rx++)
        {
            float c = cov[rx];
            if (c <= 0.002f) continue;
            if (c >= 0.998f)
            {
                SoftwareGraphicsRasterizer.BlendPixel(buffer, rowByteOffset + ((x0 + rx) << 2), solidOpacityColor);
                continue;
            }

            int sa = (int)((c * baseAlphaScale) + 0.5f);
            if (sa <= 0) continue;
            if (sa > 255) sa = 255;
            SoftwareGraphicsRasterizer.BlendPixel(buffer, rowByteOffset + ((x0 + rx) << 2), new Color(baseColor.R, baseColor.G, baseColor.B, (byte)sa));
        }
    }

    private static int CountByteDiffs(byte[] expected, byte[] actual)
    {
        int diffs = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i]) diffs++;
        }

        return diffs;
    }

    private static int MaxChannelDiff(byte[] expected, byte[] actual)
    {
        int max = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            if (d > max) max = d;
        }

        return max;
    }
}
