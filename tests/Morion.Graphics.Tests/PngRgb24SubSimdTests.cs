using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 PNG RGB24 Sub (Filter 1) 8 像素 AVX2 / 4 像素 SSSE3 / 純量反濾波之位元級正確性、邊界安全性與零配置特性。
/// </summary>
[TestClass]
public sealed class PngRgb24SubSimdTests
{
    /// <summary>
    /// 測試在精確無額外填充緩衝區長度（src = width * 3、dst = width * 4）下，各種寬度經 SIMD Sub 反濾波後與純量參考 100% 位元一致且 Alpha 恆為 255。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(10)]
    [DataRow(11)]
    [DataRow(14)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(64)]
    [DataRow(129)]
    [DataRow(1024)]
    public void Given_ExactUnpaddedRgb24Row_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact(int width)
    {
        // Arrange
        byte[] src = new byte[width * 3];
        new Random(2026 + width).NextBytes(src);
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);

        // Assert
        CollectionAssert.AreEqual(expected, actual, $"RGB24 Sub SIMD mismatch at width={width}");
    }

    /// <summary>
    /// 測試所有輸出像素在極端溢位輸入下（例如 0xFF、0x80 與進位回捲）Alpha 通道恆為 255 且 RGB 精確執行 mod 256 累加。
    /// </summary>
    [TestMethod]
    [DataRow(8)]
    [DataRow(15)]
    [DataRow(33)]
    [DataRow(257)]
    public void Given_ByteOverflowWraparoundInput_When_UnfilterRgb24SubToRgbaSimd_Then_WrapsMod256AndKeepsAlphaOpaque(int width)
    {
        // Arrange
        byte[] src = new byte[width * 3];
        for (int i = 0; i < src.Length; i++)
        {
            src[i] = (i % 5) switch
            {
                0 => 0xFF,
                1 => 0x80,
                2 => 0xC9,
                3 => 0x7F,
                _ => 0xFE,
            };
        }
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);

        // Assert
        Assert.IsTrue(
            actual.AsSpan().SequenceEqual(expected) && AllAlphaOpaque(actual),
            $"Wraparound overflow or alpha check failed at width={width}");
    }

    /// <summary>
    /// 測試當輸入為全 0xFF 邊界像素且跨 AVX2 lane0→lane1 與 SSSE3 交界時，輸出與純量結果 100% 一致。
    /// </summary>
    [TestMethod]
    public void Given_AllMaxByteInputCrossingSimdLanes_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarAndHasOpaqueAlpha()
    {
        // Arrange
        const int width = 31;
        byte[] src = new byte[width * 3];
        Array.Fill(src, (byte)0xFF);
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試當寬度為 0 且傳入空 Span 時，方法安全返回且不存取任何記憶體。
    /// </summary>
    [TestMethod]
    public void Given_EmptySpansAndZeroWidth_When_UnfilterRgb24SubToRgbaSimd_Then_NoExceptionAndZeroAllocation()
    {
        // Arrange
        byte[] warmupSrc = new byte[24];
        byte[] warmupDst = new byte[32];
        PngCodec.UnfilterRgb24SubToRgbaSimd(warmupSrc, warmupDst, 8);
        PngCodec.UnfilterRgb24SubToRgbaSimd(ReadOnlySpan<byte>.Empty, Span<byte>.Empty, 0);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PngCodec.UnfilterRgb24SubToRgbaSimd(ReadOnlySpan<byte>.Empty, Span<byte>.Empty, 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，熱路徑執行 AVX2 + SSSE3 + 純量尾端之完整反濾波必須保持 0 位元組託管記憶體配置。
    /// </summary>
    [TestMethod]
    [DataRow(15)]
    [DataRow(64)]
    [DataRow(1024)]
    public void Given_WarmedUpSimdSubUnfilter_When_InvokingOnExactRow_Then_AllocatesZeroBytes(int width)
    {
        // Arrange
        byte[] src = new byte[width * 3];
        byte[] dst = new byte[width * 4];
        new Random(9001 + width).NextBytes(src);
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>
    /// 測試當輸入像素為高隨機性且經過 AVX2 → SSSE3 → 純量三段交接（如 width = 14、15、23、30、31）時，所有進位傳遞無誤差。
    /// </summary>
    [TestMethod]
    [DataRow(14)]
    [DataRow(15)]
    [DataRow(22)]
    [DataRow(23)]
    [DataRow(30)]
    [DataRow(31)]
    public void Given_WidthsSpanningAvx2Ssse3AndScalarTail_When_UnfilterRgb24SubToRgbaSimd_Then_PreservesCarryAcrossAllStages(int width)
    {
        // Arrange
        byte[] src = new byte[width * 3];
        new Random(31415 + width).NextBytes(src);
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);

        // Assert
        Assert.IsTrue(
            actual.AsSpan().SequenceEqual(expected) && AllAlphaOpaque(actual),
            $"Stage handoff carry mismatch at width={width}");
    }

    /// <summary>
    /// 測試寬度從 0 到 35 之每一連續像素寬度（精確無額外填充緩衝區）皆與純量結果 100% 位元一致且 Alpha 恆為 255。
    /// </summary>
    [TestMethod]
    public void Given_EveryWidthFromZeroToThirtyFive_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(20261229);
        bool allExact = true;
        int failedWidth = -1;

        // Act
        for (int width = 0; width <= 35; width++)
        {
            byte[] src = new byte[width * 3];
            rng.NextBytes(src);
            byte[] actual = new byte[width * 4];
            byte[] expected = new byte[width * 4];
            UnfilterRgb24SubScalar(src, expected, width);
            PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);
            if (!actual.AsSpan().SequenceEqual(expected) || !AllAlphaOpaque(actual))
            {
                allExact = false;
                failedWidth = width;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Bit-exact mismatch at width={failedWidth}");
    }

    /// <summary>
    /// 測試跨 AVX2 → SSSE3 → 純量交界處發生 0xFF + 0x01 == 0x00 回捲進位時，結果與純量參考 100% 一致。
    /// </summary>
    [TestMethod]
    [DataRow(14)]
    [DataRow(15)]
    [DataRow(23)]
    [DataRow(31)]
    public void Given_FfPlusOneWraparoundAtSimdBoundary_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact(int width)
    {
        // Arrange
        byte[] src = new byte[width * 3];
        for (int x = 0; x < width; x++)
        {
            byte v = x switch
            {
                0 => 0xFF,
                7 => 0x01,
                8 => 0xFF,
                11 => 0x01,
                12 => 0xFF,
                _ => (byte)((x % 2 == 0) ? 0xFF : 0x01),
            };
            src[x * 3] = v;
            src[(x * 3) + 1] = unchecked((byte)(0xFF - x));
            src[(x * 3) + 2] = 0xFF;
        }
        byte[] actual = new byte[width * 4];
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, actual, width);

        // Assert
        Assert.IsTrue(
            actual.AsSpan().SequenceEqual(expected) && AllAlphaOpaque(actual),
            $"Wraparound carry mismatch at width={width}");
    }

    /// <summary>
    /// 測試傳入負寬度時，前置邊界防護立即拋出 ArgumentOutOfRangeException 且不存取任何記憶體。
    /// </summary>
    [TestMethod]
    public void Given_NegativeWidth_When_UnfilterRgb24SubToRgbaSimd_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] src = new byte[24];
        byte[] dst = new byte[32];

        // Act
        Action act = () => PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, -1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試來源緩衝區少於 width * 3 位元組時，前置邊界防護立即拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_ShortSourceBuffer_When_UnfilterRgb24SubToRgbaSimd_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const int width = 8;
        byte[] src = new byte[(width * 3) - 1];
        byte[] dst = new byte[width * 4];

        // Act
        Action act = () => PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試目標緩衝區少於 width * 4 位元組時，前置邊界防護立即拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_ShortDestinationBuffer_When_UnfilterRgb24SubToRgbaSimd_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const int width = 8;
        byte[] src = new byte[width * 3];
        byte[] dst = new byte[(width * 4) - 1];

        // Act
        Action act = () => PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試當 width * 3 或 width * 4 超過 int.MaxValue（可能造成 32 位元整數溢位回捲）時，前置檢查立即拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    [DataRow((int.MaxValue / 4) + 1)]
    [DataRow((int.MaxValue / 3) + 1)]
    public void Given_OverflowingWidth_When_UnfilterRgb24SubToRgbaSimd_Then_ThrowsArgumentOutOfRangeException(int width)
    {
        // Arrange
        byte[] src = new byte[24];
        byte[] dst = new byte[32];

        // Act
        Action act = () => PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試來源與目標於同一緩衝區完全重疊（原地展開 offset = 0，同時涵蓋 stackalloc 小尺寸與 ArrayPool 大尺寸路徑）時，輸出與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(15)]
    [DataRow(33)]
    [DataRow(512)]
    public void Given_InPlaceZeroOffsetOverlap_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact(int width)
    {
        // Arrange
        byte[] buf = new byte[width * 4];
        new Random(4242 + width).NextBytes(buf.AsSpan(0, width * 3));
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(buf.AsSpan(0, width * 3), expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(buf.AsSpan(0, width * 3), buf.AsSpan(0, width * 4), width);

        // Assert
        CollectionAssert.AreEqual(expected, buf);
    }

    /// <summary>
    /// 測試來源相對於目標右移 width 位元組（經典原地展開安全偏移）時，不毀損未讀資料且與純量結果 100% 一致。
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(8)]
    [DataRow(15)]
    [DataRow(32)]
    [DataRow(65)]
    public void Given_InPlaceOverlapOffsetByWidth_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact(int width)
    {
        // Arrange
        byte[] buf = new byte[width * 4];
        new Random(5150 + width).NextBytes(buf.AsSpan(width, width * 3));
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(buf.AsSpan(width, width * 3), expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(buf.AsSpan(width, width * 3), buf.AsSpan(0, width * 4), width);

        // Assert
        CollectionAssert.AreEqual(expected, buf);
    }

    /// <summary>
    /// 測試來源相對於目標右移不足 width（width - 1）或左移（目標位於來源之後）之危險重疊時，暫存防護仍能保證 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(16, 15)]
    [DataRow(33, 32)]
    [DataRow(33, -8)]
    public void Given_UnsafeShiftedOverlap_When_UnfilterRgb24SubToRgbaSimd_Then_MatchesScalarBitExact(int width, int srcOffsetFromDst)
    {
        // Arrange
        int srcStart = Math.Max(0, srcOffsetFromDst);
        int dstStart = Math.Max(0, -srcOffsetFromDst);
        int totalLen = Math.Max(srcStart + (width * 3), dstStart + (width * 4));
        byte[] buf = new byte[totalLen];
        new Random(6262 + width + srcStart).NextBytes(buf.AsSpan(srcStart, width * 3));
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(buf.AsSpan(srcStart, width * 3), expected, width);

        // Act
        PngCodec.UnfilterRgb24SubToRgbaSimd(buf.AsSpan(srcStart, width * 3), buf.AsSpan(dstStart, width * 4), width);

        // Assert
        CollectionAssert.AreEqual(expected, buf.AsSpan(dstStart, width * 4).ToArray());
    }

    /// <summary>
    /// 測試同一大型陣列中互不重疊之子切片經 JIT 暖機後呼叫，不誤觸重疊暫存路徑且維持 0 位元組配置。
    /// </summary>
    [TestMethod]
    public void Given_DisjointSlicesOfSameBuffer_When_UnfilterRgb24SubToRgbaSimd_Then_ZeroAllocAndBitExact()
    {
        // Arrange
        const int width = 512;
        byte[] backing = new byte[(width * 3) + (width * 4)];
        Span<byte> src = backing.AsSpan(0, width * 3);
        Span<byte> dst = backing.AsSpan(width * 3, width * 4);
        new Random(7373).NextBytes(src);
        byte[] expected = new byte[width * 4];
        UnfilterRgb24SubScalar(src, expected, width);
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PngCodec.UnfilterRgb24SubToRgbaSimd(src, dst, width);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        CollectionAssert.AreEqual(expected, dst.ToArray());
    }

    /// <summary>
    /// 純量參考實作：RGB24 Sub (Filter 1) 逐像素累加並填入 Alpha = 255。
    /// </summary>
    private static void UnfilterRgb24SubScalar(ReadOnlySpan<byte> src, Span<byte> dstRgba, int width)
    {
        byte r = 0, g = 0, b = 0;
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 3, di += 4)
        {
            r = unchecked((byte)(r + src[si]));
            g = unchecked((byte)(g + src[si + 1]));
            b = unchecked((byte)(b + src[si + 2]));
            dstRgba[di] = r;
            dstRgba[di + 1] = g;
            dstRgba[di + 2] = b;
            dstRgba[di + 3] = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AllAlphaOpaque(ReadOnlySpan<byte> rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] != 255)
            {
                return false;
            }
        }
        return true;
    }
}
