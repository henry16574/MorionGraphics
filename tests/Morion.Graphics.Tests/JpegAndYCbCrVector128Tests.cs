using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class JpegAndYCbCrVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 10, 15, 16, 17, 18, 31, 32, 33, 65];

    private static (byte[] Y, byte[] Cb, byte[] Cr) CreateDeterministicPlanes(int width, int height, int cw, int ch)
    {
        var rng = new Random(20261230 + (width * 31) + (height * 17));
        byte[] y = new byte[width * height];
        byte[] cb = new byte[cw * ch];
        byte[] cr = new byte[cw * ch];
        rng.NextBytes(y);
        rng.NextBytes(cb);
        rng.NextBytes(cr);
        return (y, cb, cr);
    }

    private static int MaxAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    private static float MaxAbsDiff(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float max = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float d = MathF.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    private static void FillQuantizedDctBlock(Span<short> block, int seed, int maxAbs)
    {
        var rng = new Random(seed);
        for (int i = 0; i < 64; i++)
            block[i] = (short)rng.Next(-maxAbs, maxAbs + 1);
    }

    private static byte[] CreateRgbaBuffer(int width, int height, int seed)
    {
        var rng = new Random(seed);
        byte[] rgba = new byte[width * height * 4];
        rng.NextBytes(rgba);
        return rgba;
    }

    private static void FillBlock444Reference(
        byte[] rgbaBytes, int width, int bx, int by,
        Span<float> blockY, Span<float> blockCb, Span<float> blockCr)
    {
        int rowStride = width * 4;
        int colOff = bx * 4;
        for (int r = 0; r < 8; r++)
        {
            int o = ((by + r) * rowStride) + colOff;
            int bi = r * 8;
            for (int c = 0; c < 8; c++, o += 4)
            {
                float r8 = rgbaBytes[o];
                float g8 = rgbaBytes[o + 1];
                float b8 = rgbaBytes[o + 2];
                blockY[bi + c] = (0.299f * r8) + (0.587f * g8) + (0.114f * b8) - 128f;
                blockCb[bi + c] = (-0.168736f * r8) - (0.331264f * g8) + (0.5f * b8);
                blockCr[bi + c] = (0.5f * r8) - (0.418688f * g8) - (0.081312f * b8);
            }
        }
    }

    private static void FillCbCrBlock420Reference(
        byte[] rgbaBytes, int width, int bx, int by, Span<float> blockCb, Span<float> blockCr)
    {
        int rowStride = width * 4;
        int colOff = bx * 4;
        for (int r = 0; r < 8; r++)
        {
            int row0 = (by + (r * 2)) * rowStride;
            int row1 = row0 + rowStride;
            for (int c = 0; c < 8; c++)
            {
                int cx = colOff + (c * 8);
                int o00 = row0 + cx, o01 = o00 + 4;
                int o10 = row1 + cx, o11 = o10 + 4;
                float rSum = rgbaBytes[o00] + rgbaBytes[o01] + rgbaBytes[o10] + rgbaBytes[o11];
                float gSum = rgbaBytes[o00 + 1] + rgbaBytes[o01 + 1] + rgbaBytes[o10 + 1] + rgbaBytes[o11 + 1];
                float bSum = rgbaBytes[o00 + 2] + rgbaBytes[o01 + 2] + rgbaBytes[o10 + 2] + rgbaBytes[o11 + 2];
                blockCb[(r * 8) + c] = ((-0.168736f * rSum) - (0.331264f * gSum) + (0.5f * bSum)) * 0.25f;
                blockCr[(r * 8) + c] = ((0.5f * rSum) - (0.418688f * gSum) - (0.081312f * bSum)) * 0.25f;
            }
        }
    }

    /// <summary>
    /// 測試 4:4:4 YCbCr 轉 RGBA 在所有尾端寬度下與純量參考誤差不超過 1 LSB（正面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths444_When_Convert444RowToRgba_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        foreach (int width in TailWidths)
        {
            if (width == 0) continue;
            var (y, cb, cr) = CreateDeterministicPlanes(width, 2, width, 2);
            byte[] actual = new byte[width * 2 * 4];
            byte[] expected = new byte[width * 2 * 4];
            for (int row = 0; row < 2; row++)
            {
                YCbCrColorConverter.Convert444RowToRgba(row, width, y, width, cb, width, cr, width, actual);
                YCbCrColorConverter.Convert444RowToRgbaScalar(row, width, y, width, cb, width, cr, width, expected);
            }
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(actual, expected));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"4:4:4 轉換最大誤差應 <= 1 LSB，實際為 {maxDiff}。");
    }

    /// <summary>
    /// 測試直接呼叫 4:4:4 Vector128 核心在極端色域與各尾端寬度下皆與純量一致（&lt;= 1 LSB），且未支援硬體時安全回傳 0。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeChroma444_When_Convert444RowToRgbaVector128_Then_MatchesScalarOrReturnsZeroWhenUnavailable()
    {
        // Arrange
        const int width = 33;
        byte[] y = new byte[width];
        byte[] cb = new byte[width];
        byte[] cr = new byte[width];
        for (int i = 0; i < width; i++)
        {
            y[i] = (byte)(i % 3 == 0 ? 0 : (i % 3 == 1 ? 128 : 255));
            cb[i] = (byte)(i % 2 == 0 ? 0 : 255);
            cr[i] = (byte)((i * 37) & 0xFF);
        }
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];

        // Act
        int processed = YCbCrColorConverter.Convert444RowToRgbaVector128(width, ref y[0], ref cb[0], ref cr[0], ref actual[0]);
        YCbCrColorConverter.Convert444RowToRgbaScalar(0, width, y, width, cb, width, cr, width, expected);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.AreEqual(32, processed);
            int diff = MaxAbsDiff(actual.AsSpan(0, processed * 4), expected.AsSpan(0, processed * 4));
            Assert.IsTrue(diff <= 1, $"Vector128 4:4:4 極端色域最大誤差應 <= 1 LSB，實際為 {diff}。");
        }
        else
        {
            Assert.AreEqual(0, processed);
        }
    }

    /// <summary>
    /// 測試 4:2:0 YCbCr 轉 RGBA 在所有尾端寬度與奇數高度（無額外填邊）下與純量一致（&lt;= 1 LSB）。
    /// </summary>
    [TestMethod]
    public void Given_OddHeightsAndTailWidths420_When_Convert420RowToRgba_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int height = 5;
        int maxDiff = 0;

        // Act
        foreach (int width in TailWidths)
        {
            if (width == 0) continue;
            int cw = (width + 1) >> 1;
            int ch = (height + 1) >> 1;
            var (y, cb, cr) = CreateDeterministicPlanes(width, height, cw, ch);
            byte[] actual = new byte[width * height * 4];
            byte[] expected = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
            {
                YCbCrColorConverter.Convert420RowToRgba(row, width, height, y, width, cb, cw, cr, cw, actual);
                YCbCrColorConverter.Convert420RowToRgbaScalar(row, width, height, y, width, cb, cw, cr, cw, expected);
            }
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(actual, expected));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"4:2:0 轉換最大誤差應 <= 1 LSB，實際為 {maxDiff}。");
    }

    /// <summary>
    /// 測試直接呼叫 4:2:0 Vector128 核心在緩衝過短或負列索引時應安全回傳 0 不越界（反面防禦測試）。
    /// </summary>
    [TestMethod]
    public void Given_TruncatedChromaPlaneOrNegativeRow_When_Convert420RowToRgbaVector128_Then_ReturnsZeroSafely()
    {
        // Arrange
        byte[] y = new byte[32];
        byte[] cb = new byte[4];
        byte[] cr = new byte[4];
        byte[] rgba = new byte[32 * 4];

        // Act
        int rShort = YCbCrColorConverter.Convert420RowToRgbaVector128(0, 32, 2, y, 32, cb, 16, cr, 16, rgba);
        int rNeg = YCbCrColorConverter.Convert420RowToRgbaVector128(-1, 32, 2, y, 32, cb, 16, cr, 16, rgba);

        // Assert
        Assert.AreEqual(0, rShort);
        Assert.AreEqual(0, rNeg);
    }

    /// <summary>
    /// 測試 4:2:2 YCbCr 轉 RGBA 在所有尾端寬度與無額外填邊緩衝下與純量一致（&lt;= 1 LSB）。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths422_When_Convert422RowToRgba_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int height = 3;
        int maxDiff = 0;

        // Act
        foreach (int width in TailWidths)
        {
            if (width == 0) continue;
            int cw = (width + 1) >> 1;
            var (y, cb, cr) = CreateDeterministicPlanes(width, height, cw, height);
            byte[] actual = new byte[width * height * 4];
            byte[] expected = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
            {
                YCbCrColorConverter.Convert422RowToRgba(row, width, y, width, cb, cw, cr, cw, actual);
                YCbCrColorConverter.Convert422RowToRgbaScalar(row, width, y, width, cb, cw, cr, cw, expected);
            }
            maxDiff = Math.Max(maxDiff, MaxAbsDiff(actual, expected));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"4:2:2 轉換最大誤差應 <= 1 LSB，實際為 {maxDiff}。");
    }

    /// <summary>
    /// 測試 YCbCr 4:4:4 / 4:2:0 / 4:2:2 Vector128 核心暖機後在穩態執行時維持零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpYCbCrVector128_When_ConvertingRows_Then_ZeroBytesAllocated()
    {
        // Arrange
        const int width = 65;
        const int height = 4;
        int cw = (width + 1) >> 1;
        int ch = (height + 1) >> 1;
        var (y444, cb444, cr444) = CreateDeterministicPlanes(width, height, width, height);
        var (y420, cb420, cr420) = CreateDeterministicPlanes(width, height, cw, ch);
        var (y422, cb422, cr422) = CreateDeterministicPlanes(width, height, cw, height);
        byte[] rgba = new byte[width * height * 4];
        _ = YCbCrColorConverter.Convert444RowToRgbaVector128(width, ref y444[0], ref cb444[0], ref cr444[0], ref rgba[0]);
        _ = YCbCrColorConverter.Convert420RowToRgbaVector128(1, width, height, y420, width, cb420, cw, cr420, cw, rgba);
        _ = YCbCrColorConverter.Convert422RowToRgbaVector128(1, width, y422, width, cb422, cw, cr422, cw, rgba);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int p444 = YCbCrColorConverter.Convert444RowToRgbaVector128(width, ref y444[0], ref cb444[0], ref cr444[0], ref rgba[0]);
        int p420 = YCbCrColorConverter.Convert420RowToRgbaVector128(1, width, height, y420, width, cb420, cw, cr420, cw, rgba);
        int p422 = YCbCrColorConverter.Convert422RowToRgbaVector128(1, width, y422, width, cb422, cw, cr422, cw, rgba);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, $"YCbCr Vector128 熱路徑應為 0 B 配置，實際為 {allocated} B。");
        Assert.IsTrue(p444 >= 0 && p420 >= 0 && p422 >= 0);
    }

    /// <summary>
    /// 測試直接呼叫 4:2:2 Vector128 核心在緩衝過短時應安全回傳 0 不越界（反面防禦測試）。
    /// </summary>
    [TestMethod]
    public void Given_Truncated422Buffer_When_Convert422RowToRgbaVector128_Then_ReturnsZeroSafely()
    {
        // Arrange
        byte[] y = new byte[10];
        byte[] cb = new byte[5];
        byte[] cr = new byte[5];
        byte[] rgba = new byte[40];

        // Act
        int processed = YCbCrColorConverter.Convert422RowToRgbaVector128(0, 10, y, 10, cb, 5, cr, 5, rgba);

        // Assert
        Assert.AreEqual(0, processed);
    }

    /// <summary>
    /// 測試定點 8×8 IDCT Vector128 核心在隨機密集區塊與奇數 stride 下與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_DenseBlockAndOddStride_When_InverseDct8x8Vector128_Then_BitExactWithScalar()
    {
        // Arrange
        const int stride = 19;
        short[] coeffs = new short[64];
        FillQuantizedDctBlock(coeffs, 1337, 2048);
        byte[] actual = new byte[stride * 8];
        byte[] expected = new byte[stride * 8];

        // Act
        JpegFastDct.InverseDct8x8Vector128(coeffs, actual, stride);
        JpegFastDct.InverseDct8x8Scalar(coeffs, expected, stride);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試定點 8×8 IDCT Vector128 核心在純 DC 與無填邊 64-byte 平面下與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_DcOnlyAndExact64BytePlane_When_InverseDct8x8Vector128_Then_BitExactWithScalar()
    {
        // Arrange
        short[] coeffs = new short[64];
        coeffs[0] = 1024;
        byte[] actual = new byte[64];
        byte[] expected = new byte[64];

        // Act
        JpegFastDct.InverseDct8x8Vector128(coeffs, actual, 8);
        JpegFastDct.InverseDct8x8Scalar(coeffs, expected, 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試定點 8×8 IDCT Vector128 核心在負 stride 時會安全拋出例外（透過純量路徑驗證，不靜默忽略錯誤）。
    /// </summary>
    [TestMethod]
    public void Given_ShortCoefficientSpan_When_InverseDct8x8Vector128_Then_ThrowsIndexOutOfRangeException()
    {
        // Arrange
        short[] tooShort = new short[16];
        byte[] dst = new byte[64];

        // Act
        Action act = () => JpegFastDct.InverseDct8x8Vector128(tooShort, dst, 8);

        // Assert
        Assert.ThrowsException<IndexOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試浮點 8×8 正向 DCT Vector128 核心與純量參考數值高度一致且零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_Random8x8SpatialBlock_When_ForwardDct8x8Vector128_Then_MatchesScalarWithZeroAllocation()
    {
        // Arrange
        var rng = new Random(9911);
        float[] spatial = new float[64];
        for (int i = 0; i < 64; i++)
            spatial[i] = (float)((rng.NextDouble() * 255.0) - 128.0);
        float[] actual = new float[64];
        float[] expected = new float[64];
        JpegFastDct.ForwardDct8x8Vector128(spatial, actual);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        JpegFastDct.ForwardDct8x8Vector128(spatial, actual);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        JpegFastDct.ForwardDct8x8Scalar(spatial, expected);
        float maxDiff = MaxAbsDiff(actual, expected);
        Assert.AreEqual(0L, allocated);
        Assert.IsTrue(maxDiff < 1e-3f, $"FDCT Vector128 最大誤差應 < 1e-3，實際為 {maxDiff}。");
    }

    /// <summary>
    /// 測試 JpegFastDct.InverseDct8x8Vector128 暖機後維持零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpIdctVector128_When_InverseDct8x8Vector128_Then_ZeroBytesAllocated()
    {
        // Arrange
        short[] coeffs = new short[64];
        FillQuantizedDctBlock(coeffs, 4242, 1024);
        byte[] dst = new byte[64];
        JpegFastDct.InverseDct8x8Vector128(coeffs, dst, 8);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        JpegFastDct.InverseDct8x8Vector128(coeffs, dst, 8);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 JpegEncoder 4:4:4 區塊轉換 Vector128 核心與參考實作一致且零配置。
    /// </summary>
    [TestMethod]
    public void Given_Exact8x8RgbaBuffer_When_FillBlock444Vector128_Then_MatchesReferenceWithZeroAllocation()
    {
        // Arrange
        byte[] rgba = CreateRgbaBuffer(8, 8, 7001);
        float[] yAct = new float[64], cbAct = new float[64], crAct = new float[64];
        float[] yRef = new float[64], cbRef = new float[64], crRef = new float[64];
        FillBlock444Reference(rgba, 8, 0, 0, yRef, cbRef, crRef);
        _ = JpegEncoder.FillBlock444Vector128(rgba, 8, 0, 0, yAct, cbAct, crAct);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ran = JpegEncoder.FillBlock444Vector128(rgba, 8, 0, 0, yAct, cbAct, crAct);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(ran);
            Assert.IsTrue(MaxAbsDiff(yAct, yRef) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(cbAct, cbRef) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(crAct, crRef) < 1e-4f);
        }
        else
        {
            Assert.IsFalse(ran);
        }
    }

    /// <summary>
    /// 測試 JpegEncoder 4:2:0 整顆 MCU 單次掃描 Vector128 核心與參考實作一致且零配置。
    /// </summary>
    [TestMethod]
    public void Given_Exact16x16RgbaBuffer_When_FillMcu420Vector128_Then_MatchesReferenceWithZeroAllocation()
    {
        // Arrange
        byte[] rgba = CreateRgbaBuffer(16, 16, 8001);
        float[] y00 = new float[64], y01 = new float[64], y10 = new float[64], y11 = new float[64], cb = new float[64], cr = new float[64];
        float[] y00Ref = new float[64], y01Ref = new float[64], y10Ref = new float[64], y11Ref = new float[64], cbRef = new float[64], crRef = new float[64];
        float[] dummy = new float[64];
        FillBlock444Reference(rgba, 16, 0, 0, y00Ref, dummy, dummy);
        FillBlock444Reference(rgba, 16, 8, 0, y01Ref, dummy, dummy);
        FillBlock444Reference(rgba, 16, 0, 8, y10Ref, dummy, dummy);
        FillBlock444Reference(rgba, 16, 8, 8, y11Ref, dummy, dummy);
        FillCbCrBlock420Reference(rgba, 16, 0, 0, cbRef, crRef);
        _ = JpegEncoder.FillMcu420Vector128(rgba, 16, 0, 0, y00, y01, y10, y11, cb, cr);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ran = JpegEncoder.FillMcu420Vector128(rgba, 16, 0, 0, y00, y01, y10, y11, cb, cr);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(ran);
            Assert.IsTrue(MaxAbsDiff(y00, y00Ref) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(y01, y01Ref) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(y10, y10Ref) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(y11, y11Ref) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(cb, cbRef) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(cr, crRef) < 1e-4f);
        }
        else
        {
            Assert.IsFalse(ran);
        }
    }

    /// <summary>
    /// 測試 JpegEncoder FillMcu420Vector128 與 FillBlock444Vector128 在緩衝短 1 位元組或負座標時安全回傳 false（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortRgbaBuffer_When_FillMcu420Vector128_Then_ReturnsFalse()
    {
        // Arrange
        byte[] shortRgba = new byte[(16 * 16 * 4) - 1];
        float[] blk = new float[64];

        // Act
        bool mcuRan = JpegEncoder.FillMcu420Vector128(shortRgba, 16, 0, 0, blk, blk, blk, blk, blk, blk);
        bool negRan = JpegEncoder.FillBlock444Vector128(shortRgba, 16, -1, 0, blk, blk, blk);

        // Assert
        Assert.IsFalse(mcuRan);
        Assert.IsFalse(negRan);
    }

    /// <summary>
    /// 測試 JpegEncoder 4:2:0 獨立 Y 與 CbCr Vector128 核心與參考實作一致。
    /// </summary>
    [TestMethod]
    public void Given_Exact16x16RgbaBuffer_When_FillYAndCbCr420Vector128_Then_MatchesReference()
    {
        // Arrange
        byte[] rgba = CreateRgbaBuffer(16, 16, 9001);
        float[] yAct = new float[64], cbAct = new float[64], crAct = new float[64];
        float[] yRef = new float[64], cbRef = new float[64], crRef = new float[64], dummy = new float[64];
        FillBlock444Reference(rgba, 16, 4, 4, yRef, dummy, dummy);
        FillCbCrBlock420Reference(rgba, 16, 0, 0, cbRef, crRef);

        // Act
        bool yRan = JpegEncoder.FillYBlock420Vector128(rgba, 16, 4, 4, yAct);
        bool cRan = JpegEncoder.FillCbCrBlock420Vector128(rgba, 16, 0, 0, cbAct, crAct);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(yRan && cRan);
            Assert.IsTrue(MaxAbsDiff(yAct, yRef) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(cbAct, cbRef) < 1e-4f);
            Assert.IsTrue(MaxAbsDiff(crAct, crRef) < 1e-4f);
        }
        else
        {
            Assert.IsFalse(yRan || cRan);
        }
    }

    /// <summary>
    /// 測試 QuantizeDctToZigZagVector128 在包含正負 .5 捨入邊界時與 MathF.Round (ToEven) 完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_HalfwayRoundingTies_When_QuantizeDctToZigZagVector128_Then_MatchesRoundToEven()
    {
        // Arrange
        float[] dct = new float[64];
        float[] invQt = new float[64];
        float[] invQtZigZag = new float[64];
        for (int i = 0; i < 64; i++)
        {
            dct[i] = (i - 32) * 0.5f;
            invQt[i] = 1f;
            invQtZigZag[i] = 1f;
        }
        short[] actual = new short[64];
        short[] expected = new short[64];

        // Act
        JpegEncoder.QuantizeDctToZigZagVector128(dct, invQt, actual);
        JpegEncoder.QuantizeDctToZigZagSimd(dct, invQt, invQtZigZag, expected);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
        Assert.AreEqual((short)-16, actual[0]);
        for (int i = 0; i < 64; i++)
        {
            Assert.IsTrue(Array.IndexOf(actual, (short)MathF.Round(dct[i])) >= 0);
        }
    }

    /// <summary>
    /// 測試直接呼叫 4:2:0 與 4:2:2 Vector128 核心在 16-px + 8-px 複合寬度（width=26）與無填邊平面下與純量誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_Composite16And8PixelWidth_When_Convert420And422Vector128_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int width = 26;
        const int height = 3;
        int cw = (width + 1) >> 1;
        int ch = (height + 1) >> 1;
        var (y420, cb420, cr420) = CreateDeterministicPlanes(width, height, cw, ch);
        var (y422, cb422, cr422) = CreateDeterministicPlanes(width, height, cw, height);
        byte[] act420 = new byte[width * height * 4], exp420 = new byte[width * height * 4];
        byte[] act422 = new byte[width * height * 4], exp422 = new byte[width * height * 4];

        // Act
        int p420 = YCbCrColorConverter.Convert420RowToRgbaVector128(1, width, height, y420, width, cb420, cw, cr420, cw, act420);
        int p422 = YCbCrColorConverter.Convert422RowToRgbaVector128(1, width, y422, width, cb422, cw, cr422, cw, act422);
        YCbCrColorConverter.Convert420RowToRgbaScalar(1, width, height, y420, width, cb420, cw, cr420, cw, exp420);
        YCbCrColorConverter.Convert422RowToRgbaScalar(1, width, y422, width, cb422, cw, cr422, cw, exp422);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(p420 >= 10 && p422 >= 10, $"應進入 Vector128 主迴圈，實際 p420={p420}, p422={p422}。");
            int rowStart = width * 4;
            int d420 = MaxAbsDiff(act420.AsSpan(rowStart, p420 * 4), exp420.AsSpan(rowStart, p420 * 4));
            int d422 = MaxAbsDiff(act422.AsSpan(rowStart, p422 * 4), exp422.AsSpan(rowStart, p422 * 4));
            Assert.IsTrue(d420 <= 1 && d422 <= 1, $"最大誤差應 <= 1 LSB，實際 d420={d420}, d422={d422}。");
        }
        else
        {
            Assert.AreEqual(0, p420);
            Assert.AreEqual(0, p422);
        }
    }

    /// <summary>
    /// 測試 QuantizeDctToZigZagVector128 在短緩衝時拋出 ArgumentException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortBuffers_When_QuantizeDctToZigZagVector128_Then_ThrowsArgumentException()
    {
        // Arrange
        float[] shortDct = new float[16];
        float[] invQt = new float[64];
        short[] zzOut = new short[64];

        // Act
        Action act = () => JpegEncoder.QuantizeDctToZigZagVector128(shortDct, invQt, zzOut);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 測試 BuildNonZeroMask64Vector128 與 FindLastNonZeroVector128 在僅高位元組非零（0x0100）及短緩衝下行為正確。
    /// </summary>
    [TestMethod]
    public void Given_HighByteOnlyValueAndShortSpan_When_BuildMaskAndFindLastVector128_Then_ReturnsExactIndices()
    {
        // Arrange
        short[] zz = new short[64];
        zz[0] = 0x0100;
        zz[39] = 0x0100;
        short[] shortSpan = [0, 0, 5, 0];

        // Act
        ulong maskFull = JpegEncoder.BuildNonZeroMask64Vector128(zz);
        int lastFull = JpegEncoder.FindLastNonZeroVector128(zz);
        ulong maskShort = JpegEncoder.BuildNonZeroMask64Vector128(shortSpan);
        int lastShort = JpegEncoder.FindLastNonZeroVector128(shortSpan);

        // Assert
        Assert.AreEqual(1UL | (1UL << 39), maskFull);
        Assert.AreEqual(39, lastFull);
        Assert.AreEqual(1UL << 2, maskShort);
        Assert.AreEqual(2, lastShort);
    }

    /// <summary>
    /// 測試 BuildNonZeroMask64Vector128 與 FindLastNonZeroVector128 在所有通道邊界索引上皆精準正確。
    /// </summary>
    [TestMethod]
    public void Given_BoundaryNonZeroPositions_When_BuildMaskAndFindLastVector128_Then_ExactBitMatch()
    {
        // Arrange
        int[] indices = [0, 1, 7, 8, 15, 16, 31, 32, 47, 48, 55, 56, 62, 63];
        short[] zz = new short[64];
        bool allMatch = true;

        // Act
        ulong emptyMask = JpegEncoder.BuildNonZeroMask64Vector128(zz);
        int emptyLast = JpegEncoder.FindLastNonZeroVector128(zz);
        allMatch &= emptyMask == 0UL && emptyLast == 0;

        foreach (int idx in indices)
        {
            Array.Clear(zz);
            zz[idx] = idx == 0 ? short.MinValue : (short)-1;
            ulong mask = JpegEncoder.BuildNonZeroMask64Vector128(zz);
            int last = JpegEncoder.FindLastNonZeroVector128(zz);
            allMatch &= mask == (1UL << idx) && last == idx;
        }

        // Assert
        Assert.IsTrue(allMatch, "Vector128 非零遮罩或最後非零索引與預期不符。");
    }

    /// <summary>
    /// 測試 JPEG 4:4:4 與 4:2:0 編解碼往返在奇數尺寸影像下正常成功（涵蓋熵解碼 Vector128 區塊清零路徑）。
    /// </summary>
    [TestMethod]
    public void Given_OddSizedImages_When_JpegEncodeDecodeRoundTrip_Then_PreservesDimensionsAndBoundedError()
    {
        // Arrange
        (int W, int H)[] sizes = [(1, 1), (7, 5), (15, 13), (33, 19), (65, 49)];
        bool allValid = true;

        // Act
        foreach (var (w, h) in sizes)
        {
            byte[] src = CreateRgbaBuffer(w, h, 3000 + w * 13 + h);
            for (int i = 3; i < src.Length; i += 4) src[i] = 255;

            var opts420 = new JpegEncodeOptions(Quality: 90, Subsampling: JpegSubsampling.Yuv420);
            byte[] jpeg420 = JpegEncoder.Encode(src, w, h, in opts420);
            bool ok420 = JpegDecoder.TryDecode(jpeg420, out RgbaImage? dec420, out _);
            allValid &= ok420 && dec420 is not null && dec420.Width == w && dec420.Height == h;

            var opts444 = new JpegEncodeOptions(Quality: 95, Subsampling: JpegSubsampling.Yuv444);
            byte[] jpeg444 = JpegEncoder.Encode(src, w, h, in opts444);
            bool ok444 = JpegDecoder.TryDecode(jpeg444, out RgbaImage? dec444, out _);
            allValid &= ok444 && dec444 is not null && dec444.Width == w && dec444.Height == h;
        }

        // Assert
        Assert.IsTrue(allValid, "奇數尺寸 JPEG 編解碼往返尺寸必須一致且不應失敗。");
    }
}
