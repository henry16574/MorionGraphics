using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Surface 核心 2D 跨平台 <see cref="Vector128{T}"/> 統一化路徑之位元／LSB 等價性、
/// 邊界防禦、混雜 Alpha 向量處理與穩態零堆積配置。
/// </summary>
[TestClass]
public sealed class SurfaceVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.BlendSolidSpan"/> 在不透明來源（A=255）下，
    /// 涵蓋全部尾端長度（0..65）時與純量參考位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueColorAndAllTailLengths_When_BlendSolidSpan_Then_MatchesScalarBitExactly()
    {
        // Arrange
        var src = new Color(213, 77, 149, 255);
        int mismatches = 0;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] actual = CreatePatternBuffer(len + 4, DestinationMode.Mixed, seed: 10 + len);
            byte[] expected = (byte[])actual.Clone();
            SoftwareGraphicsRasterizer.BlendSolidSpan(actual, 0, 2, 2 + len, src);
            BlendSolidSpanScalarReference(expected, 0, 2, 2 + len, src);
            mismatches += CountByteDiffs(expected, actual);
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 測試半透明 <see cref="SoftwareGraphicsRasterizer.BlendSolidSpan"/> 在全不透明、全透明與混合 Alpha 目標像素下，
    /// 跨全尾端長度（0..65）與純量參考誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentColorAndAllDestinationModes_When_BlendSolidSpan_Then_MatchesScalarBitOrOneLsb()
    {
        // Arrange
        var src = new Color(180, 95, 240, 137);
        int maxDiff = 0;

        // Act
        foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Empty, DestinationMode.Mixed })
        {
            foreach (int len in TailLengths)
            {
                byte[] actual = CreatePatternBuffer(len + 4, mode, seed: 100 + ((int)mode * 100) + len);
                byte[] expected = (byte[])actual.Clone();
                SoftwareGraphicsRasterizer.BlendSolidSpan(actual, 0, 2, 2 + len, src);
                BlendSolidSpanScalarReference(expected, 0, 2, 2 + len, src);
                int diff = MaxChannelDiff(expected, actual);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試直接呼叫跨平台 <see cref="SoftwareGraphicsRasterizer.BlendSolidSpanVector128"/> 處理同一 128-bit 向量內
    /// 混雜不透明（255）、全透明（0）與半透明（128）像素之結果與純量參考一致。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaInsideSingleVector128_When_BlendSolidSpanVector128_Then_MatchesScalarBitExactly()
    {
        // Arrange
        var src = new Color(64, 220, 110, 173);
        uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)src.A << 24);
        int sa = src.A;
        int inv = 255 - sa;
        int sr = (src.R * sa) + 128;
        int sg = (src.G * sa) + 128;
        int sb = (src.B * sa) + 128;
        byte[] actual =
        [
            20, 40, 60, 255,
            10, 30, 50, 0,
            200, 100, 50, 128,
            255, 0, 127, 255,
            0, 0, 0, 255,
            255, 255, 255, 255,
            12, 34, 56, 255,
            78, 90, 12, 255
        ];
        byte[] expected = (byte[])actual.Clone();

        // Act
        int processed = SoftwareGraphicsRasterizer.BlendSolidSpanVector128(
            actual, ref MemoryMarshal.GetArrayDataReference(actual), 0, 0, 8, src, srcPacked, sr, sg, sb, inv);
        BlendSolidSpanScalarReference(expected, 0, 0, 8, src);

        // Assert
        Assert.AreEqual(8, processed);
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.BlendSolidRectRows"/> 在越界參數下拋出 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    [TestMethod]
    public void Given_OutOfBoundsArguments_When_BlendSolidSpanAndRectRows_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buf = new byte[16 * 4];
        var src = new Color(10, 20, 30, 255);

        // Act
        Action spanAct = () => SoftwareGraphicsRasterizer.BlendSolidSpan(buf, 0, 0, 17, src);
        Action rectAct = () => SoftwareGraphicsRasterizer.BlendSolidRectRows(buf, 8, 0, 8, 0, 3, src);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(spanAct);
        Assert.ThrowsException<ArgumentOutOfRangeException>(rectAct);
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.BlendSolidRectRows"/> 於全不透明與半透明色彩跨尾端寬度時與純量參考一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueAndTranslucentRectangles_When_BlendSolidRectRows_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        foreach (byte alpha in new byte[] { 255, 129 })
        {
            var src = new Color(90, 180, 210, alpha);
            foreach (int rectW in TailLengths)
            {
                if (rectW == 0) continue;
                int stridePx = rectW + 4;
                byte[] actual = CreatePatternBuffer(stridePx * 6, DestinationMode.Opaque, seed: 300 + rectW + alpha);
                byte[] expected = (byte[])actual.Clone();
                SoftwareGraphicsRasterizer.BlendSolidRectRows(actual, stridePx, 2, 2 + rectW, 1, 5, src);
                for (int y = 1; y < 5; y++)
                    BlendSolidSpanScalarReference(expected, y * stridePx * 4, 2, 2 + rectW, src);
                int diff = MaxChannelDiff(expected, actual);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max rect diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試 <see cref="VectorPathRasterizer.SkipZeroDelta"/> 之跨平台 <see cref="Vector128{T}"/> 零值跳躍，
    /// 在各種前導零長度與邊界偏移下皆精準回傳第一個非零索引。
    /// </summary>
    [TestMethod]
    public void Given_VariousLeadingZeroRuns_When_SkipZeroDelta_Then_ReturnsExactFirstNonZeroIndex()
    {
        // Arrange
        bool allExact = true;

        // Act
        foreach (int len in TailLengths)
        {
            if (len == 0) continue;
            float[] buf = new float[len];
            int target = len - 1;
            buf[target] = 0.25f;
            int got = VectorPathRasterizer.SkipZeroDelta(ref MemoryMarshal.GetArrayDataReference(buf), 0, len - 1);
            if (got != target) allExact = false;

            buf[target] = 0f;
            int gotAllZero = VectorPathRasterizer.SkipZeroDelta(ref MemoryMarshal.GetArrayDataReference(buf), 0, len - 1);
            if (gotAllZero != len) allExact = false;
        }

        // Assert
        Assert.IsTrue(allExact);
    }

    /// <summary>
    /// 測試 <see cref="VectorPathRasterizer.BlendSolidSpanHoisted"/> 在不透明與全不透明目的地（0 LSB 位元精確）
    /// 及混合半透明目的地（Reciprocal14/NR 誤差 &lt;= 1 LSB）跨全尾端寬度之正確性。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengthsAndOpaqueOrMixedDst_When_BlendSolidSpanHoisted_Then_MatchesScalarBitOrOneLsb()
    {
        // Arrange
        int opaqueMismatches = 0;
        int maxMixedDiff = 0;

        // Act
        foreach (byte alpha in new byte[] { 255, 140 })
        {
            var src = new Color(150, 80, 220, alpha);
            bool isOpaque = alpha == 255;
            int sa = src.A;
            int inv = 255 - sa;
            int srP = (src.R * sa) + 128;
            int sgP = (src.G * sa) + 128;
            int sbP = (src.B * sa) + 128;
            uint srcPacked = src.R | ((uint)src.G << 8) | ((uint)src.B << 16) | ((uint)sa << 24);
            ulong q = (uint)srP | ((uint)sgP << 16) | ((ulong)(uint)sbP << 32);

            foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Mixed })
            {
                foreach (int len in TailLengths)
                {
                    byte[] actual = CreatePatternBuffer(len + 4, mode, seed: 500 + len + alpha + ((int)mode * 50));
                    byte[] expected = (byte[])actual.Clone();
                    VectorPathRasterizer.BlendSolidSpanHoisted(
                        actual, ref MemoryMarshal.GetArrayDataReference(actual), 0, 2, 2 + len,
                        src, isOpaque, srcPacked, srP, sgP, sbP, inv,
                        Vector512.Create(srcPacked), Vector256.Create(srcPacked), Vector128.Create(srcPacked),
                        Vector512.Create(0xFF000000u), Vector512<byte>.Zero, Vector512.Create(q).AsUInt16(), Vector512.Create((ushort)inv),
                        Vector256.Create(0xFF000000u).AsByte(), Vector256.Create(0x00FFFFFFu).AsByte(), Vector256.Create((byte)0xFF),
                        Vector256<byte>.Zero, Vector256.Create(q).AsUInt16(), Vector256.Create((ushort)inv),
                        Vector128.Create(0xFF000000u).AsByte(), Vector128.Create(q).AsUInt16(), Vector128.Create((ushort)inv));
                    BlendSolidSpanScalarReference(expected, 0, 2, 2 + len, src);
                    if (isOpaque || mode == DestinationMode.Opaque)
                        opaqueMismatches += CountByteDiffs(expected, actual);
                    else
                        maxMixedDiff = Math.Max(maxMixedDiff, MaxChannelDiff(expected, actual));
                }
            }
        }

        // Assert
        Assert.IsTrue(opaqueMismatches == 0 && maxMixedDiff <= 1, $"Expected opaqueMismatches=0 (got {opaqueMismatches}) and maxMixedDiff<=1 (got {maxMixedDiff}).");
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd"/> 改為跨平台 <see cref="Vector128{T}"/> 後，
    /// 在不透明與半透明混合模式下跨全尾端寬度（0..65）與純量參考位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueSourceAndAllTailLengths_When_TryDrawOpaqueScaledRowSimd_Then_MatchesScalarBitExactly()
    {
        // Arrange
        int srcW = 37;
        byte[] srcPx = CreatePatternBuffer(srcW * 4, DestinationMode.Opaque, seed: 707);
        int mismatches = 0;

        // Act
        foreach (bool isOpaqueSprite in new[] { true, false })
        {
            int opA = isOpaqueSprite ? 255 : 173;
            foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Mixed })
            {
                foreach (int dstW in TailLengths)
                {
                    if (dstW < 4)
                    {
                        byte[] tiny = new byte[Math.Max(4, dstW * 4)];
                        bool handledTiny = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
                            tiny, 0, 0, dstW, srcPx, srcW, 4, 0, srcW * 4, 93, 0, 65536, (srcW - 1) << 16, opA, isOpaqueSprite);
                        if (handledTiny) mismatches++;
                        continue;
                    }

                    byte[] actual = CreatePatternBuffer(dstW + 2, mode, seed: 800 + dstW + opA);
                    byte[] expected = (byte[])actual.Clone();
                    int fxStep = (int)MathF.Round(((float)srcW / dstW) * 65536f);
                    int maxFx = (srcW - 1) << 16;

                    bool handled = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
                        actual, 0, 1, 1 + dstW, srcPx, srcW, 4, srcW * 4, srcW * 8, 93, 12345, fxStep, maxFx, opA, isOpaqueSprite);
                    if (!Vector128.IsHardwareAccelerated)
                    {
                        Assert.IsFalse(handled);
                        continue;
                    }

                    Assert.IsTrue(handled);
                    DrawOpaqueRowScalarReference(expected, 0, 1, 1 + dstW, srcPx, srcW, srcW * 4, srcW * 8, 93, 12345, fxStep, maxFx, opA, isOpaqueSprite);
                    mismatches += CountByteDiffs(expected, actual);
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd"/> 改為跨平台 <see cref="Vector128{T}"/> 後，
    /// 在不透明、全透明與混合目的地上跨全尾端寬度（4..65）誤差皆不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentSourceAndAllDestinationModes_When_TryDrawTranslucentScaledRow128Simd_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int srcW = 31;
        byte[] srcPx = CreatePatternBuffer(srcW * 4, DestinationMode.Mixed, seed: 909);
        int maxDiff = 0;

        // Act
        foreach (DestinationMode mode in new[] { DestinationMode.Opaque, DestinationMode.Empty, DestinationMode.Mixed })
        {
            foreach (int dstW in TailLengths)
            {
                if (dstW < 4) continue;
                byte[] actual = CreatePatternBuffer(dstW + 2, mode, seed: 1000 + dstW + ((int)mode * 40));
                byte[] expected = (byte[])actual.Clone();
                int fxStep = (int)MathF.Round(((float)srcW / dstW) * 65536f);
                int maxFx = (srcW - 1) << 16;

                bool handled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(
                    actual, 0, 1, 1 + dstW, srcPx, srcW, srcW * 4, srcW * 8, 0.38f, 0.85f, 8192, fxStep, maxFx);
                if (!Vector128.IsHardwareAccelerated)
                {
                    Assert.IsFalse(handled);
                    continue;
                }

                Assert.IsTrue(handled);
                DrawTranslucentRowScalarReference(expected, 0, 1, 1 + dstW, srcPx, srcW, srcW * 4, srcW * 8, 0.38f, 0.85f, 8192, fxStep, maxFx);
                int diff = MaxChannelDiff(expected, actual);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected max translucent Vector128 diff <= 1 LSB, got {maxDiff}.");
    }

    /// <summary>
    /// 測試 <see cref="SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd"/> 遭遇非法參數（越界緩衝、負位移、NaN/溢位）時安全回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_InvalidOpaqueRowParameters_When_TryDrawOpaqueScaledRowSimd_Then_ReturnsFalse()
    {
        // Arrange
        byte[] src = new byte[16 * 4];
        byte[] dst = new byte[16 * 4];
        byte[] shortDst = new byte[8];

        // Act
        bool shortHandled = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
            shortDst, 0, 0, 8, src, 16, 1, 0, 0, 128, 0, 65536, 15 << 16, 200, false);
        bool badWy = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
            dst, 0, 0, 8, src, 16, 1, 0, 0, 300, 0, 65536, 15 << 16, 200, false);
        bool badOp = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
            dst, 0, 0, 8, src, 16, 1, 0, 0, 128, 0, 65536, 15 << 16, 260, false);
        bool overflow = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
            dst, 0, 0, 8, src, 16, 1, 0, 0, 128, int.MaxValue - 10, 65536, 15 << 16, 200, false);

        // Assert
        Assert.IsFalse(shortHandled || badWy || badOp || overflow);
    }

    /// <summary>
    /// 測試 JIT 暖機後，Wave A 跨平台 <see cref="Vector128{T}"/> 核心函式執行期間之託管記憶體配置嚴格為 0 bytes。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpVector128Paths_When_InvokedInHotLoop_Then_AllocatesZeroBytes()
    {
        // Arrange
        int srcW = 32;
        int dstW = 48;
        byte[] srcOpaque = CreatePatternBuffer(srcW * 4, DestinationMode.Opaque, seed: 11);
        byte[] srcTrans = CreatePatternBuffer(srcW * 4, DestinationMode.Mixed, seed: 22);
        byte[] dst = CreatePatternBuffer(dstW, DestinationMode.Opaque, seed: 33);
        float[] delta = new float[64];
        delta[63] = 1f;
        var blendClr = new Color(100, 150, 200, 180);
        int fxStep = (int)MathF.Round(((float)srcW / dstW) * 65536f);
        int maxFx = (srcW - 1) << 16;

        SoftwareGraphicsRasterizer.BlendSolidSpan(dst, 0, 0, dstW, blendClr);
        VectorPathRasterizer.SkipZeroDelta(ref MemoryMarshal.GetArrayDataReference(delta), 0, 63);
        SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(dst, 0, 0, dstW, srcOpaque, srcW, 4, 0, srcW * 4, 128, 0, fxStep, maxFx, 200, false);
        SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(dst, 0, 0, dstW, srcTrans, srcW, 0, srcW * 4, 0.5f, 0.85f, 0, fxStep, maxFx);

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SoftwareGraphicsRasterizer.BlendSolidSpan(dst, 0, 0, dstW, blendClr);
        _ = VectorPathRasterizer.SkipZeroDelta(ref MemoryMarshal.GetArrayDataReference(delta), 0, 63);
        SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(dst, 0, 0, dstW, srcOpaque, srcW, 4, 0, srcW * 4, 128, 0, fxStep, maxFx, 200, false);
        SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(dst, 0, 0, dstW, srcTrans, srcW, 0, srcW * 4, 0.5f, 0.85f, 0, fxStep, maxFx);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試自我重疊緩衝（buffer 與 pxData 指向同一陣列）時，
    /// 不透明與半透明 128-bit 單列縮放快速路徑皆安全拒絕並回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_AliasedSelfDrawBuffer_When_RowVector128MethodsInvoked_Then_BothReturnFalse()
    {
        // Arrange
        byte[] shared = CreatePatternBuffer(16 * 4, DestinationMode.Mixed, seed: 444);

        // Act
        bool opaqueHandled = SoftwareGraphicsRasterizer.TryDrawOpaqueScaledRowSimd(
            shared, 0, 0, 8, shared, 16, 4, 0, 16 * 4, 128, 0, 65536, 15 << 16, 200, false);
        bool transHandled = SoftwareGraphicsRasterizer.TryDrawTranslucentScaledRow128Simd(
            shared, 0, 0, 8, shared, 16, 0, 16 * 4, 0.5f, 0.85f, 0, 65536, 15 << 16);

        // Assert
        Assert.IsFalse(opaqueHandled || transHandled);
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

    private static void BlendSolidSpanScalarReference(byte[] buffer, int rowByteOffset, int xStart, int xEnd, Color src)
    {
        for (int x = xStart; x < xEnd; x++)
        {
            SoftwareGraphicsRasterizer.BlendPixel(buffer, rowByteOffset + (x << 2), src);
        }
    }

    private static void DrawOpaqueRowScalarReference(
        byte[] buffer, int dstRow, int x0, int x1, byte[] pxData, int iw,
        int row0, int row1, int wy, int fxStart16, int fxStep16, int maxFx16, int opA, bool isOpaqueSprite)
    {
        int wy0 = 256 - wy;
        int invOpA = 255 - opA;
        int fx = fxStart16;
        int di = dstRow + (x0 << 2);
        for (int px = x0; px < x1; px++, fx += fxStep16, di += 4)
        {
            int fc = fx < 0 ? 0 : (fx > maxFx16 ? maxFx16 : fx);
            int sx0 = fc >> 16;
            int sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
            int wx = (fc >> 8) & 0xFF;
            int wx0 = 256 - wx;
            int w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
            int o00 = row0 + (sx0 << 2), o10 = row0 + (sx1 << 2), o01 = row1 + (sx0 << 2), o11 = row1 + (sx1 << 2);

            byte r = (byte)(((pxData[o00] * w00) + (pxData[o10] * w10) + (pxData[o01] * w01) + (pxData[o11] * w11) + 32768) >> 16);
            byte g = (byte)(((pxData[o00 + 1] * w00) + (pxData[o10 + 1] * w10) + (pxData[o01 + 1] * w01) + (pxData[o11 + 1] * w11) + 32768) >> 16);
            byte b = (byte)(((pxData[o00 + 2] * w00) + (pxData[o10 + 2] * w10) + (pxData[o01 + 2] * w01) + (pxData[o11 + 2] * w11) + 32768) >> 16);

            if (isOpaqueSprite)
            {
                buffer[di] = r; buffer[di + 1] = g; buffer[di + 2] = b; buffer[di + 3] = 255;
            }
            else if (buffer[di + 3] == 255)
            {
                int rr = (r * opA) + (buffer[di] * invOpA) + 128;
                int gg = (g * opA) + (buffer[di + 1] * invOpA) + 128;
                int bb = (b * opA) + (buffer[di + 2] * invOpA) + 128;
                buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
                buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
                buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
            }
            else
            {
                SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(r, g, b, (byte)opA));
            }
        }
    }

    private static void DrawTranslucentRowScalarReference(
        byte[] buffer, int dstRow, int x0, int x1, byte[] pxData, int iw,
        int row0, int row1, float wy, float opacity, int fxStart16, int fxStep16, int maxFx16)
    {
        float wy0 = 1f - wy;
        int fx = fxStart16;
        int di = dstRow + (x0 << 2);
        for (int px = x0; px < x1; px++, fx += fxStep16, di += 4)
        {
            int fc = fx < 0 ? 0 : (fx > maxFx16 ? maxFx16 : fx);
            int sx0 = fc >> 16, sx1 = sx0 + 1 < iw ? sx0 + 1 : sx0;
            float wx = ((fc >> 8) & 0xFF) / 256f, wx0 = 1f - wx;

            int i00 = row0 + (sx0 << 2), i10 = row0 + (sx1 << 2);
            int i01 = row1 + (sx0 << 2), i11 = row1 + (sx1 << 2);
            float w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;

            float a00 = pxData[i00 + 3], a10 = pxData[i10 + 3], a01 = pxData[i01 + 3], a11 = pxData[i11 + 3];
            float aSum = (a00 * w00) + (a10 * w10) + (a01 * w01) + (a11 * w11);
            byte outA = (byte)Math.Clamp(MathF.Round(aSum * opacity), 0f, 255f);
            if (outA == 0 || aSum <= 1e-4f) continue;

            byte r = (byte)Math.Clamp(MathF.Round(((pxData[i00] * a00 * w00) + (pxData[i10] * a10 * w10) + (pxData[i01] * a01 * w01) + (pxData[i11] * a11 * w11)) / aSum), 0f, 255f);
            byte g = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 1] * a00 * w00) + (pxData[i10 + 1] * a10 * w10) + (pxData[i01 + 1] * a01 * w01) + (pxData[i11 + 1] * a11 * w11)) / aSum), 0f, 255f);
            byte b = (byte)Math.Clamp(MathF.Round(((pxData[i00 + 2] * a00 * w00) + (pxData[i10 + 2] * a10 * w10) + (pxData[i01 + 2] * a01 * w01) + (pxData[i11 + 2] * a11 * w11)) / aSum), 0f, 255f);
            SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(r, g, b, outA));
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
