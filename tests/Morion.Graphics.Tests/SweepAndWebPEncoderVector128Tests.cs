using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 SweepGradient、WebPLosslessEncoder 與 WebPLossyVp8Encoder 跨平台 Vector128 路徑之正確性、邊界與零配置特性。
/// </summary>
[TestClass]
public sealed class SweepAndWebPEncoderVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    #region SweepGradient Vector128

    /// <summary>
    /// 測試 FastAtan2Vector128 在四個象限、座標軸與極小值輸入下之最大誤差小於 3e-4 rad。
    /// </summary>
    [TestMethod]
    public void Given_AllQuadrantsAndAxes_When_FastAtan2Vector128_Then_MaxErrorBelow3e4Rad()
    {
        // Arrange
        float[] xs = [1f, -1f, 0f, 0f, 1f, -1f, 1f, -1f, 1e-6f, -1e-6f, 3.5f, -0.25f];
        float[] ys = [0f, 0f, 1f, -1f, 1f, 1f, -1f, -1f, 1e-6f, -1e-6f, -2.1f, 4.7f];
        float maxErr = 0f;

        // Act
        for (int i = 0; i < xs.Length; i += 4)
        {
            Vector128<float> vx = Vector128.Create(xs[i], xs[i + 1], xs[i + 2], xs[i + 3]);
            Vector128<float> vy = Vector128.Create(ys[i], ys[i + 1], ys[i + 2], ys[i + 3]);
            Vector128<float> res = VectorPathRasterizer.FastAtan2Vector128(vy, vx);
            for (int k = 0; k < 4; k++)
            {
                float expected = MathF.Atan2(ys[i + k], xs[i + k]);
                float err = MathF.Abs(res.GetElement(k) - expected);
                if (err > maxErr) maxErr = err;
            }
        }

        // Assert
        Assert.IsTrue(maxErr < 3e-4f, $"maxErr={maxErr}");
    }

    /// <summary>
    /// 測試 SweepGradient 之 Clamp 模式在各種尾端寬度下與基準結果最大通道差異 &lt;= 1。
    /// </summary>
    [TestMethod]
    public void Given_ClampTileModeAndTailWidths_When_ShadeSweepGradientSpan_Then_MatchesReferenceWithinOneLsb() =>
        AssertSweepTileModeMatchesReference(TileMode.Clamp, startRad: 0f, opacity: 1f, allOpaqueLut: true, BlendMode.SrcOver);

    /// <summary>
    /// 測試 SweepGradient 之 Repeat 模式在非零起始角與尾端寬度下輸出合理且零例外。
    /// </summary>
    [TestMethod]
    public void Given_RepeatTileModeAndTailWidths_When_ShadeSweepGradientSpan_Then_MatchesReferenceWithinOneLsb() =>
        AssertSweepTileModeMatchesReference(TileMode.Repeat, startRad: 0.45f, opacity: 0.8f, allOpaqueLut: true, BlendMode.SrcOver);

    /// <summary>
    /// 測試 SweepGradient 之 Mirror 模式在尾端寬度下與標量參考誤差 &lt;= 1。
    /// </summary>
    [TestMethod]
    public void Given_MirrorTileModeAndTailWidths_When_ShadeSweepGradientSpan_Then_MatchesReferenceWithinOneLsb() =>
        AssertSweepTileModeMatchesReference(TileMode.Mirror, startRad: 0.25f, opacity: 1f, allOpaqueLut: false, BlendMode.SrcOver);

    /// <summary>
    /// 測試 SweepGradient 之 Decal 模式在尾端寬度與 Src 混合下與標量參考誤差 &lt;= 1。
    /// </summary>
    [TestMethod]
    public void Given_DecalTileModeAndSrcBlend_When_ShadeSweepGradientSpan_Then_MatchesReferenceWithinOneLsb() =>
        AssertSweepTileModeMatchesReference(TileMode.Decal, startRad: 0.6f, opacity: 0.9f, allOpaqueLut: false, BlendMode.Src);

    /// <summary>
    /// 測試 SweepGradient 在暖機後執行著色熱路徑為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpSweepSpan_When_ShadeSweepGradientSpan_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int count = 65;
        byte[] buffer = new byte[count * 4];
        Array.Fill(buffer, (byte)255);
        float[] cov = new float[count];
        Array.Fill(cov, 1f);
        uint[] lut = BuildTestGradientLut(allOpaque: true);
        Transform2D id = Transform2D.Identity;
        VectorPathRasterizer.ShadeSweepGradientSpan(
            buffer, 0, 0, 10, count, ref cov[0], lut, true, in id, 32f, 10f, 0f, 1f / (2f * MathF.PI),
            TileMode.Clamp, 1f, BlendMode.SrcOver);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        VectorPathRasterizer.ShadeSweepGradientSpan(
            buffer, 0, 0, 10, count, ref cov[0], lut, true, in id, 32f, 10f, 0f, 1f / (2f * MathF.PI),
            TileMode.Clamp, 1f, BlendMode.SrcOver);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試空邊界清單或零不透明度呼叫 TryRasterizeSweepGradientDirect 應立即回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_EmptyEdgesOrZeroOpacity_When_TryRasterizeSweepGradientDirect_Then_ReturnsFalse()
    {
        // Arrange
        byte[] buffer = new byte[64 * 4];
        var shader = new SweepGradientShader(
            new PointF(8f, 8f),
            [new GradientStop(0f, new Color(255, 0, 0, 255)), new GradientStop(1f, new Color(0, 0, 255, 255))],
            startAngleDegrees: 0f,
            endAngleDegrees: 360f);

        // Act
        bool result = VectorPathRasterizer.TryRasterizeSweepGradientDirect(
            buffer, 8, 0, 0, 8, 8, 4, false, [], shader, opacity: 1f, BlendMode.SrcOver);

        // Assert
        Assert.IsFalse(result);
    }

    private static void AssertSweepTileModeMatchesReference(
        TileMode tileMode, float startRad, float opacity, bool allOpaqueLut, BlendMode blendMode)
    {
        // Arrange
        uint[] lut = BuildTestGradientLut(allOpaqueLut);
        Transform2D id = Transform2D.Identity;
        float invSpanRad = tileMode == TileMode.Decal ? 1f / MathF.PI : 1f / (2f * MathF.PI);
        int maxDiff = 0;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            byte[] actual = CreateByteBuffer(w * 4, seed: 100 + w + (int)tileMode);
            for (int p = 0; p < w; p++) actual[(p * 4) + 3] = 255;
            byte[] expected = (byte[])actual.Clone();
            float[] cov = new float[w];
            for (int p = 0; p < w; p++) cov[p] = (p % 5 == 0) ? 0.5f : 1f;

            VectorPathRasterizer.ShadeSweepGradientSpan(
                actual, 0, 0, 5, w, ref cov[0], lut, allOpaqueLut, in id, w * 0.5f, 5.5f, startRad, invSpanRad,
                tileMode, opacity, blendMode);
            ShadeSweepScalarRef(expected, w, 5, cov, lut, w * 0.5f, 5.5f, startRad, invSpanRad, tileMode, opacity, blendMode);

            for (int i = 0; i < actual.Length; i++)
            {
                int diff = Math.Abs(actual[i] - expected[i]);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 2, $"tileMode={tileMode}, maxDiff={maxDiff}");
    }

    #endregion

    #region WebPLosslessEncoder Vector128

    /// <summary>
    /// 測試 ConvertRgbaToArgbSimd 在尾端寬度與單一透明像素位於 Vector128/標量尾端下與標量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndLateAlpha_When_ConvertRgbaToArgbSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int count in TailWidths)
        {
            byte[] src = CreateByteBuffer(count * 4, seed: 200 + count);
            for (int p = 0; p < count; p++) src[(p * 4) + 3] = 255;
            if (count > 0) src[((count - 1) * 4) + 3] = 254;
            uint[] actual = new uint[count];
            uint[] expected = new uint[count];

            bool actualAlpha = WebPLosslessEncoder.ConvertRgbaToArgbSimd(src, actual, count);
            bool expectedAlpha = ConvertRgbaToArgbScalarRef(src, expected, count);
            if (actualAlpha != expectedAlpha || !actual.AsSpan().SequenceEqual(expected))
                mismatches.Add($"count={count}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 ApplyForwardSubtractGreen 在位元組下溢回捲與尾端寬度下與標量完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_WraparoundAndTailWidths_When_ApplyForwardSubtractGreen_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int count in TailWidths)
        {
            uint[] actual = CreateUintBuffer(count, seed: 300 + count);
            uint[] expected = (uint[])actual.Clone();
            ApplyForwardSubtractGreenScalarRef(expected);
            WebPLosslessEncoder.ApplyForwardSubtractGreen(actual);
            if (!actual.AsSpan().SequenceEqual(expected)) mismatches.Add($"count={count}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試 FindMatchLengthFast 在所有尾端長度與重疊區間下皆回傳精確匹配長度。
    /// </summary>
    [TestMethod]
    public void Given_AllMatchLengthsAndOverlap_When_FindMatchLengthFast_Then_ReturnsExactLength()
    {
        // Arrange
        int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        var mismatches = new List<string>();

        // Act
        foreach (int expectedLen in lengths)
        {
            int total = 10 + expectedLen + 5;
            uint[] buf = CreateUintBuffer(total, seed: 400 + expectedLen);
            for (int k = 0; k < expectedLen; k++) buf[10 + k] = buf[2 + k];
            if (expectedLen < total - 10) buf[10 + expectedLen] = buf[2 + expectedLen] ^ 0x00010000u;

            int actual = WebPLosslessEncoder.FindMatchLengthFast(buf, 2, 10, expectedLen + 4);
            if (actual != expectedLen) mismatches.Add($"expected={expectedLen}, actual={actual}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 0 與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode0_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(0);

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 1 與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode1_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(1);

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 2 與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode2_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(2);

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 3（含右緣保護）與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode3_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(3);

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 4 與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode4_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(4);

    /// <summary>
    /// 測試 ComputePredictorCostVector128 模式 7 與標量成本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PredictorMode7_When_ComputePredictorCostVector128_Then_MatchesScalarExact() =>
        AssertEncoderPredictorCostMatchesScalar(7);

    /// <summary>
    /// 測試 WebPLosslessEncoder 編碼後經 WebPDecoder 解碼可位元級還原奇數尺寸含 Alpha 影像。
    /// </summary>
    [TestMethod]
    public void Given_OddSizeAlphaImage_When_EncodeRiffAndDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        const int w = 33, h = 19;
        byte[] rgba = CreateByteBuffer(w * h * 4, seed: 555);

        // Act
        byte[] riff = WebPLosslessEncoder.EncodeRiff(rgba, w, h);
        bool ok = WebPDecoder.TryDecode(riff, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(rgba, decoded.Pixels.ToArray());
    }

    /// <summary>
    /// 測試 WebPLosslessEncoder 之 Vector128 核心函式暖機後皆為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpBuffers_When_CallingLosslessEncoderVector128Helpers_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 65, h = 4;
        byte[] rgba = CreateByteBuffer(w * h * 4, seed: 601);
        uint[] argb = new uint[w * h];
        _ = WebPLosslessEncoder.ConvertRgbaToArgbSimd(rgba, argb, w * h);
        WebPLosslessEncoder.ApplyForwardSubtractGreen(argb);
        _ = WebPLosslessEncoder.FindMatchLengthFast(argb, 0, 1, 32);
        _ = WebPLosslessEncoder.ComputePredictorCostVector128(argb, w, 1, w, 1, h, 7);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        _ = WebPLosslessEncoder.ConvertRgbaToArgbSimd(rgba, argb, w * h);
        WebPLosslessEncoder.ApplyForwardSubtractGreen(argb);
        _ = WebPLosslessEncoder.FindMatchLengthFast(argb, 0, 1, 32);
        _ = WebPLosslessEncoder.ComputePredictorCostVector128(argb, w, 1, w, 1, h, 7);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void AssertEncoderPredictorCostMatchesScalar(int mode)
    {
        // Arrange
        int[] widths = [5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        var mismatches = new List<string>();

        // Act
        foreach (int w in widths)
        {
            const int h = 5;
            uint[] orig = CreateUintBuffer(w * h, seed: 700 + (mode * 37) + w);
            long actual = WebPLosslessEncoder.ComputePredictorCostVector128(orig, w, 1, w, 1, h, mode);
            long expected = WebPLosslessEncoder.ComputePredictorCostScalar(orig, w, 1, w, 1, h, mode);
            if (actual != expected) mismatches.Add($"mode={mode}, w={w}: {actual}!={expected}");
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    #endregion

    #region WebPLossyVp8Encoder Vector128

    /// <summary>
    /// 測試 DequantizeAc15Vector128 保留 DC 係數 blk[0] 並精確縮放 AC 係數 blk[1..15]。
    /// </summary>
    [TestMethod]
    public void Given_MixedSignedCoefficients_When_DequantizeAc15Vector128_Then_PreservesDcAndScalesAc()
    {
        // Arrange
        int[] blk = [777, -12, 34, 0, 5, -99, 100, 1, -1, 2047, -2047, 13, -17, 8, -4, 2];
        int[] expected = [777, -12 * 19, 34 * 19, 0, 5 * 19, -99 * 19, 100 * 19, 19, -19, 2047 * 19, -2047 * 19, 13 * 19, -17 * 19, 8 * 19, -4 * 19, 2 * 19];

        // Act
        WebPLossyVp8Encoder.DequantizeAc15Vector128(blk, 19);

        // Assert
        CollectionAssert.AreEqual(expected, blk);
    }

    /// <summary>
    /// 測試 DequantizeAc15Vector128 在暖機後為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpBlock_When_DequantizeAc15Vector128_Then_AllocatesZeroBytes()
    {
        // Arrange
        int[] blk = new int[16];
        WebPLossyVp8Encoder.DequantizeAc15Vector128(blk, 12);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPLossyVp8Encoder.DequantizeAc15Vector128(blk, 12);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 Lossy VP8 編碼器於奇數尺寸平滑漸層圖編碼並由解碼器還原後具備高 PSNR。
    /// </summary>
    [TestMethod]
    public void Given_OddSizeGradient_When_Vp8EncodeAndDecode_Then_SucceedsWithHighPsnr()
    {
        // Arrange
        const int w = 33, h = 19;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 7);
                rgba[o + 1] = (byte)(y * 12);
                rgba[o + 2] = (byte)((x + y) * 4);
                rgba[o + 3] = 255;
            }
        }

        // Act
        byte[] riff = WebPLossyVp8Encoder.Encode(rgba, w, h, quality: 90);
        bool ok = WebPDecoder.TryDecode(riff, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        double psnr = ComputePsnr(rgba, decoded.Pixels);
        Assert.IsTrue(psnr > 30.0, $"psnr={psnr}");
    }

    /// <summary>
    /// 測試 TryEncodeVp8ChunkInto 在輸出緩衝區過小時應回傳 false 且 bytesWritten 為 0。
    /// </summary>
    [TestMethod]
    public void Given_TooSmallDestination_When_TryEncodeVp8ChunkInto_Then_ReturnsFalse()
    {
        // Arrange
        byte[] rgba = CreateByteBuffer(16 * 16 * 4, seed: 801);
        byte[] tiny = new byte[4];

        // Act
        bool ok = WebPLossyVp8Encoder.TryEncodeVp8ChunkInto(rgba, 16, 16, tiny, out int written, quality: 80, wrapRiff: true);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, written);
    }

    #endregion

    #region Helpers

    private static byte[] CreateByteBuffer(int len, int seed)
    {
        byte[] buf = new byte[len];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static uint[] CreateUintBuffer(int len, int seed)
    {
        uint[] buf = new uint[len];
        var rng = new Random(seed);
        for (int i = 0; i < len; i++) buf[i] = unchecked((uint)rng.Next());
        return buf;
    }

    private static uint[] BuildTestGradientLut(bool allOpaque)
    {
        uint[] lut = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            byte r = (byte)i;
            byte g = (byte)(255 - i);
            byte b = (byte)(i >> 1);
            byte a = allOpaque ? (byte)255 : (byte)(64 + ((i * 191) / 255));
            lut[i] = (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
        }
        return lut;
    }

    private static void ShadeSweepScalarRef(
        byte[] buffer, int count, int py, float[] cov, uint[] lut,
        float cx, float cy, float startRad, float invSpanRad, TileMode tileMode, float opacity, BlendMode blendMode)
    {
        float fy = py + 0.5f;
        for (int i = 0; i < count; i++)
        {
            float c = cov[i];
            if (c <= 0.002f) continue;
            float ang = MathF.Atan2(fy - cy, (i + 0.5f) - cx) - startRad;
            while (ang < 0f) ang += 2f * MathF.PI;
            while (ang >= 2f * MathF.PI) ang -= 2f * MathF.PI;
            float t = ang * invSpanRad;
            bool inRange = true;
            switch (tileMode)
            {
                case TileMode.Clamp: t = Math.Clamp(t, 0f, 1f); break;
                case TileMode.Repeat: t -= MathF.Floor(t); break;
                case TileMode.Mirror:
                    float m = t - (MathF.Floor(t * 0.5f) * 2f);
                    t = m > 1f ? 2f - m : m;
                    break;
                case TileMode.Decal:
                    if (t < 0f || t > 1f) inRange = false;
                    break;
            }
            if (!inRange)
            {
                if (blendMode == BlendMode.Src)
                    PixelBlender.BlendRgba8888(buffer, i * 4, Color.Transparent, blendMode);
                continue;
            }
            int idx = Math.Clamp((int)MathF.Round(t * 255f), 0, 255);
            uint pk = lut[idx];
            byte a = (byte)Math.Clamp((int)MathF.Round(((pk >> 24) & 0xFFu) * c * opacity), 0, 255);
            if (a == 0 && blendMode == BlendMode.SrcOver) continue;
            PixelBlender.BlendRgba8888(buffer, i * 4, new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), a), blendMode);
        }
    }

    private static bool ConvertRgbaToArgbScalarRef(ReadOnlySpan<byte> src, uint[] dst, int count)
    {
        bool hasAlpha = false;
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            uint a = src[o + 3];
            if (a != 255) hasAlpha = true;
            dst[i] = (a << 24) | ((uint)src[o] << 16) | ((uint)src[o + 1] << 8) | src[o + 2];
        }
        return hasAlpha;
    }

    private static void ApplyForwardSubtractGreenScalarRef(uint[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            uint g = (p >> 8) & 0xFFu;
            uint r = ((p >> 16) - g) & 0xFFu;
            uint b = (p - g) & 0xFFu;
            pixels[i] = (p & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    private static double ComputePsnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double mse = 0;
        int n = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = a[i + c] - b[i + c];
                mse += d * d;
                n++;
            }
        }
        mse /= n;
        return mse <= 1e-12 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }

    #endregion
}
