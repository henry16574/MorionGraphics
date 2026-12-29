using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd"/> 之 AVX-512BW+VBMI、AVX-512BW、AVX2 與 SSE4.1
/// 路徑與 <see cref="TextLayoutEngine.BlitOpaqueScalarSpan"/> 在所有寬度、目的地透明度、Gamma LUT 與邊界情境下 100% 位元一致且零配置。
/// </summary>
[TestClass]
public sealed class GlyphBlitSimdTests
{
    private const byte CanaryByte = 0xA5;

    /// <summary>
    /// 驗證寬度 0 至 35 在全不透明目的地與多列偏移情境下，SIMD 結果與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Widths0To35WithOpaqueDestination_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        var rng = new Random(12345);
        int rows = 5;
        int strideExtra = 16;
        int x0 = 3;
        int y0 = 2;
        int gx = 1;
        int gy = 1;
        int maskStartX = x0 - gx;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int width = 0; width <= 35 && allMatch; width++)
        {
            int maskW = width + maskStartX + 4;
            int maskH = rows + (y0 - gy) + 2;
            byte[] mask = new byte[maskW * maskH];
            FillMixedCoverage(mask, rng);

            int bufW = x0 + width + 7;
            int dstRowStride = (bufW * 4) + strideExtra;
            int bufH = y0 + rows + 3;
            byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * bufH, rng, allOpaque: true);
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, maskW, maskStartX, gx, gy, x0, y0, x0 + width, y0 + rows,
                dstRowStride, 213, 97, 41, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, maskW, maskStartX, gx, gy, x0, y0, x0 + width, y0 + rows,
                dstRowStride, 213, 97, 41, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Width {width} mismatch.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證寬度 0 至 35 在混合透明／半透明／不透明目的地時，SIMD 回退至純量後仍與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Widths0To35WithSemiTransparentDestination_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        var rng = new Random(23456);
        int rows = 4;
        int x0 = 2;
        int y0 = 1;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int width = 0; width <= 35 && allMatch; width++)
        {
            int maskW = width + 3;
            byte[] mask = new byte[maskW * (rows + 2)];
            FillMixedCoverage(mask, rng);

            int dstRowStride = (x0 + width + 5) * 4;
            byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * (y0 + rows + 2), rng, allOpaque: false);
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, maskW, 1, 1, 0, x0, y0, x0 + width, y0 + rows,
                dstRowStride, 19, 174, 240, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, maskW, 1, 1, 0, x0, y0, x0 + width, y0 + rows,
                dstRowStride, 19, 174, 240, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Width {width} mismatch with semi-transparent destination.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證全零覆蓋率遮罩在各寬度下均會完整略過，且即使自訂 Gamma LUT 的 lut[0] 非零亦不得修改目的地。
    /// </summary>
    [TestMethod]
    public void Given_AllZeroCoverageMask_When_BlitGlyphMaskOpaqueColorSimd_Then_LeavesDestinationUnchanged()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 99, entry255: 255);
        var rng = new Random(34567);
        int width = 35;
        int rows = 3;
        byte[] mask = new byte[width * rows];
        int dstRowStride = width * 4;
        byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * rows, rng, allOpaque: false);
        byte[] expected = (byte[])dstSimd.Clone();

        // Act
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
            dstSimd, mask, width, 0, 0, 0, 0, 0, width, rows,
            dstRowStride, 255, 128, 64, ref lut[0]);

        // Assert
        CollectionAssert.AreEqual(expected, dstSimd);
    }

    /// <summary>
    /// 驗證全 255 覆蓋率遮罩在各寬度邊界與不透明／半透明目的地均與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Full255CoverageMask_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        var rng = new Random(45678);
        int[] widths = [1, 4, 8, 15, 16, 17, 31, 32, 35];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int wIdx = 0; wIdx < widths.Length && allMatch; wIdx++)
        {
            int width = widths[wIdx];
            int rows = 3;
            byte[] mask = new byte[width * rows];
            Array.Fill(mask, (byte)255);

            int dstRowStride = width * 4;
            byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * rows, rng, allOpaque: (wIdx & 1) == 0);
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, 12, 234, 89, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, 12, 234, 89, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Full 255 coverage mismatch at width {width}.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證非恆等自訂 Gamma LUT（含非零 lut[0] 與非 255 的 lut[255]）在寬度 1 至 35 上與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_NonIdentityGammaLutWithNonZeroEntryZero_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 77, entry255: 241);
        var rng = new Random(56789);
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int width = 1; width <= 35 && allMatch; width++)
        {
            int rows = 4;
            byte[] mask = new byte[width * rows];
            FillMixedCoverage(mask, rng);

            int dstRowStride = width * 4;
            byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * rows, rng, allOpaque: true);
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, 200, 100, 50, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, 200, 100, 50, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Custom LUT mismatch at width {width}.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證使用實際 <see cref="GlyphClarityAndGamma.GetCoverageLutRef"/> 亮度分桶查表時（含純黑、中灰、純白前景）100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_RealGlyphLuminanceGammaLuts_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        (int R, int G, int B)[] colors = [(0, 0, 0), (64, 96, 128), (128, 128, 128), (220, 180, 40), (255, 255, 255)];
        var rng = new Random(67890);
        int width = 33;
        int rows = 4;
        byte[] mask = new byte[width * rows];
        FillMixedCoverage(mask, rng);
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int cIdx = 0; cIdx < colors.Length && allMatch; cIdx++)
        {
            var (r, g, b) = colors[cIdx];
            ref byte lut = ref GlyphClarityAndGamma.GetCoverageLutRef(r, g, b);
            int dstRowStride = width * 4;
            byte[] dstSimd = CreateRandomRgbaBuffer(dstRowStride * rows, rng, allOpaque: true);
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, r, g, b, ref lut);

            RunScalarReference(
                dstScalar, mask, width, 0, 0, 0, 0, 0, width, rows,
                dstRowStride, r, g, b, ref lut);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Real gamma LUT mismatch for color ({r},{g},{b}).";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證極端色值與覆蓋率組合下，模 2^16 展開算術公式無溢位誤差且與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeChannelCombinations_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        byte[] coverages = [0, 1, 2, 127, 128, 129, 253, 254, 255];
        int width = 32;
        byte[] mask = new byte[width * coverages.Length];
        for (int y = 0; y < coverages.Length; y++)
        {
            Array.Fill(mask, coverages[y], y * width, width);
        }

        int dstRowStride = width * 4;
        byte[] template = new byte[dstRowStride * coverages.Length];
        for (int i = 0; i < template.Length; i += 4)
        {
            int p = (i >> 2) & 7;
            template[i] = (byte)((p & 1) != 0 ? 255 : 0);
            template[i + 1] = (byte)((p & 2) != 0 ? 255 : 0);
            template[i + 2] = (byte)((p & 4) != 0 ? 255 : 0);
            template[i + 3] = 255;
        }

        (int R, int G, int B)[] srcColors = [(0, 0, 0), (255, 255, 255), (0, 255, 128), (255, 0, 127)];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int cIdx = 0; cIdx < srcColors.Length && allMatch; cIdx++)
        {
            var (r, g, b) = srcColors[cIdx];
            byte[] dstSimd = (byte[])template.Clone();
            byte[] dstScalar = (byte[])template.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, width, 0, 0, 0, 0, 0, width, coverages.Length,
                dstRowStride, r, g, b, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, width, 0, 0, 0, 0, 0, width, coverages.Length,
                dstRowStride, r, g, b, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Extreme corner mismatch for src ({r},{g},{b}).";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證空的或反向的繪製範圍（x1 &lt;= x0 或 y1 &lt;= y0）不會修改目的地任何位元組（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyOrInvertedBounds_When_BlitGlyphMaskOpaqueColorSimd_Then_DoesNotModifyDestination()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        byte[] mask = new byte[64];
        Array.Fill(mask, (byte)255);
        byte[] dst = new byte[64];
        Array.Fill(dst, CanaryByte);
        byte[] expected = (byte[])dst.Clone();

        // Act
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(dst, mask, 8, 0, 0, 0, 4, 0, 4, 2, 16, 10, 20, 30, ref lut[0]);
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(dst, mask, 8, 0, 0, 0, 5, 0, 2, 2, 16, 10, 20, 30, ref lut[0]);
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(dst, mask, 8, 0, 0, 0, 0, 3, 4, 3, 16, 10, 20, 30, ref lut[0]);
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(dst, mask, 8, 0, 0, 0, 0, 4, 4, 1, 16, 10, 20, 30, ref lut[0]);

        // Assert
        CollectionAssert.AreEqual(expected, dst);
    }

    /// <summary>
    /// 驗證寫入裁剪區域時不會越界修改左右與上下相鄰的哨兵位元組。
    /// </summary>
    [TestMethod]
    public void Given_CanaryBorderAroundClipRect_When_BlitGlyphMaskOpaqueColorSimd_Then_PreservesAllCanaryBytes()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        var rng = new Random(78901);
        bool allIntact = true;
        string failure = string.Empty;

        // Act
        for (int width = 1; width <= 35 && allIntact; width++)
        {
            int rows = 3;
            int padX = 2;
            int padY = 1;
            int bufW = width + (padX * 2);
            int bufH = rows + (padY * 2);
            int stride = bufW * 4;
            byte[] dst = new byte[stride * bufH];
            Array.Fill(dst, CanaryByte);
            byte[] mask = new byte[width * rows];
            FillMixedCoverage(mask, rng);

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dst, mask, width, 0, padX, padY, padX, padY, padX + width, padY + rows,
                stride, 240, 120, 60, ref lut[0]);

            for (int y = 0; y < bufH && allIntact; y++)
            {
                for (int x = 0; x < bufW && allIntact; x++)
                {
                    bool inside = x >= padX && x < padX + width && y >= padY && y < padY + rows;
                    if (!inside)
                    {
                        int off = (y * stride) + (x * 4);
                        if (dst[off] != CanaryByte || dst[off + 1] != CanaryByte || dst[off + 2] != CanaryByte || dst[off + 3] != CanaryByte)
                        {
                            allIntact = false;
                            failure = $"Canary corrupted at width={width}, (x={x}, y={y}).";
                        }
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allIntact, failure);
    }

    /// <summary>
    /// 驗證本機支援之所有個別 SIMD 核心路徑（AVX-512BW+VBMI、AVX-512BW 純量 LUT、AVX2、SSE4.1）
    /// 在寬度 0 至 35 與非恆等 LUT 下皆與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllSupportedSimdKernels_When_BlittedAcrossWidths0To35_Then_AllMatchScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 55, entry255: 243);
        var rng = new Random(89012);
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int width = 0; width <= 35 && allMatch; width++)
        {
            int rows = 3;
            byte[] mask = new byte[Math.Max(1, width * rows)];
            FillMixedCoverage(mask, rng);
            int stride = Math.Max(4, width * 4);
            byte[] initial = CreateRandomRgbaBuffer(stride * rows, rng, allOpaque: true);
            byte[] dstScalar = (byte[])initial.Clone();

            RunScalarReference(dstScalar, mask, width, 0, 0, 0, 0, 0, width, rows, stride, 91, 182, 233, ref lut[0]);

            ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(mask);
            if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && Avx512F.IsSupported && width >= 16)
            {
                if (Avx512Vbmi.IsSupported)
                {
                    byte[] dstVbmi = (byte[])initial.Clone();
                    ref byte dstBaseV = ref MemoryMarshal.GetArrayDataReference(dstVbmi);
                    TextLayoutEngine.BlitGlyphMaskOpaqueColorAvx512Vbmi(
                        dstVbmi, ref srcBase, ref dstBaseV, width, width, 0, 0, 0, 0, 0, rows, stride, 91, 182, 233, ref lut[0]);
                    if (!dstVbmi.AsSpan().SequenceEqual(dstScalar))
                    {
                        allMatch = false;
                        mismatch = $"AVX-512VBMI mismatch at width {width}.";
                    }
                }

                byte[] dstS512 = (byte[])initial.Clone();
                ref byte dstBaseS = ref MemoryMarshal.GetArrayDataReference(dstS512);
                TextLayoutEngine.BlitGlyphMaskOpaqueColorAvx512ScalarLut(
                    dstS512, ref srcBase, ref dstBaseS, width, width, 0, 0, 0, 0, 0, rows, stride, 91, 182, 233, ref lut[0]);
                if (allMatch && !dstS512.AsSpan().SequenceEqual(dstScalar))
                {
                    allMatch = false;
                    mismatch = $"AVX-512BW scalar-LUT mismatch at width {width}.";
                }
            }

            if (allMatch && BitConverter.IsLittleEndian && Avx2.IsSupported && width >= 8)
            {
                byte[] dstAvx2 = (byte[])initial.Clone();
                ref byte dstBase2 = ref MemoryMarshal.GetArrayDataReference(dstAvx2);
                TextLayoutEngine.BlitGlyphMaskOpaqueColorAvx2(
                    dstAvx2, ref srcBase, ref dstBase2, width, width, 0, 0, 0, 0, 0, rows, stride, 91, 182, 233, ref lut[0]);
                if (!dstAvx2.AsSpan().SequenceEqual(dstScalar))
                {
                    allMatch = false;
                    mismatch = $"AVX2 mismatch at width {width}.";
                }
            }

            if (allMatch && BitConverter.IsLittleEndian && Sse41.IsSupported && Ssse3.IsSupported && width >= 4)
            {
                byte[] dstSse = (byte[])initial.Clone();
                ref byte dstBaseSse = ref MemoryMarshal.GetArrayDataReference(dstSse);
                TextLayoutEngine.BlitGlyphMaskOpaqueColorSse41(
                    dstSse, ref srcBase, ref dstBaseSse, width, width, 0, 0, 0, 0, 0, rows, stride, 91, 182, 233, ref lut[0]);
                if (!dstSse.AsSpan().SequenceEqual(dstScalar))
                {
                    allMatch = false;
                    mismatch = $"SSE4.1 mismatch at width {width}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 JIT 暖機後，對各寬度級距呼叫 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd"/> 嚴格配置 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpSimdPaths_When_BlitGlyphMaskOpaqueColorSimd_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        var rng = new Random(90123);
        int[] widths = [4, 8, 12, 16, 24, 35, 64];
        int maxW = 64;
        int rows = 16;
        byte[] mask = new byte[maxW * rows];
        FillMixedCoverage(mask, rng);
        int stride = maxW * 4;
        byte[] dst = CreateRandomRgbaBuffer(stride * rows, rng, allOpaque: true);

        for (int i = 0; i < widths.Length; i++)
        {
            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dst, mask, maxW, 0, 0, 0, 0, 0, widths[i], rows, stride, 240, 240, 240, ref lut[0]);
        }

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < widths.Length; i++)
        {
            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dst, mask, maxW, 0, 0, 0, 0, 0, widths[i], rows, stride, 240, 240, 240, ref lut[0]);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證於 16-px 與 8-px 區塊精確邊界像素（0, 7, 8, 15, 16）嵌入單一非不透明目的地像素時，
    /// 各 SIMD 路徑皆正確回退並與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_SingleSemiTransparentPixelAtChunkBoundaries_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 63, entry255: 249);
        int[] boundaryPositions = [0, 7, 8, 15, 16];
        int width = 32;
        int rows = 2;
        var rng = new Random(13579);
        byte[] mask = new byte[width * rows];
        FillMixedCoverage(mask, rng);
        int stride = width * 4;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int bIdx = 0; bIdx < boundaryPositions.Length && allMatch; bIdx++)
        {
            int pos = boundaryPositions[bIdx];
            byte[] dstSimd = CreateRandomRgbaBuffer(stride * rows, rng, allOpaque: true);
            dstSimd[(pos * 4) + 3] = 128;
            dstSimd[(stride + (pos * 4)) + 3] = 0;
            byte[] dstScalar = (byte[])dstSimd.Clone();

            TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                dstSimd, mask, width, 0, 0, 0, 0, 0, width, rows,
                stride, 127, 254, 1, ref lut[0]);

            RunScalarReference(
                dstScalar, mask, width, 0, 0, 0, 0, 0, width, rows,
                stride, 127, 254, 1, ref lut[0]);

            if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Chunk boundary mismatch at pixel {pos}.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 窮舉驗證模 2^16 展開混合公式在全部 16,777,216 組 (src, dst, sa) ∈ [0..255]^3 組合下皆無溢位且與純量公式 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_All256CubedChannelCombinations_When_EvaluatingFactoredBlendFormula_Then_MatchesScalarBitExact()
    {
        // Arrange
        int mismatchCount = 0;

        // Act
        for (int sa = 0; sa < 256; sa++)
        {
            int inv = 255 - sa;
            for (int dst = 0; dst < 256; dst++)
            {
                ushort baseVal = (ushort)(((dst << 8) - dst) + 128);
                int dstTerm = (dst * inv) + 128;
                for (int src = 0; src < 256; src++)
                {
                    ushort diff = (ushort)(src - dst);
                    ushort t = (ushort)(baseVal + (ushort)(diff * sa));
                    int factored = (t + (t >> 8)) >> 8;

                    int scalarSum = (src * sa) + dstTerm;
                    int scalar = (scalarSum + (scalarSum >> 8)) >> 8;

                    if (factored != scalar)
                    {
                        mismatchCount++;
                    }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatchCount);
    }

    /// <summary>
    /// 驗證當覆蓋率遮罩與目的地緩衝區為同一陣列參考（別名）時，SIMD 入口會安全回退至純量且與純量基準一致。
    /// </summary>
    [TestMethod]
    public void Given_AliasedMaskAndDestinationBuffer_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        byte[] bufSimd = new byte[256];
        for (int i = 0; i < bufSimd.Length; i++) bufSimd[i] = (byte)((i * 37) & 0xFF);
        for (int i = 3; i < bufSimd.Length; i += 4) bufSimd[i] = 255;
        byte[] bufScalar = (byte[])bufSimd.Clone();

        // Act
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
            bufSimd, bufSimd, 32, 0, 0, 0, 0, 0, 32, 2, 128, 200, 100, 50, ref lut[0]);
        RunScalarReference(
            bufScalar, bufScalar, 32, 0, 0, 0, 0, 0, 32, 2, 128, 200, 100, 50, ref lut[0]);

        // Assert
        CollectionAssert.AreEqual(bufScalar, bufSimd);
    }

    /// <summary>
    /// 驗證傳入空遮罩或空目的地陣列時會安全提前返回而不拋出例外或越界（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyMaskOrDestinationArray_When_BlitGlyphMaskOpaqueColorSimd_Then_ReturnsSafely()
    {
        // Arrange
        byte[] lut = CreateIdentityLut();
        byte[] validDst = [1, 2, 3, 255];
        byte[] expectedDst = [1, 2, 3, 255];
        byte[] validMask = [255];

        // Act
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(validDst, [], 1, 0, 0, 0, 0, 0, 1, 1, 4, 10, 20, 30, ref lut[0]);
        TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd([], validMask, 1, 0, 0, 0, 0, 0, 1, 1, 4, 10, 20, 30, ref lut[0]);

        // Assert
        CollectionAssert.AreEqual(expectedDst, validDst);
    }

    /// <summary>
    /// 驗證色值集合 {0, 1, 127, 128, 254, 255} 與完整 0..255 覆蓋率在 16-px / 8-px / 4-px / 純量路徑下均 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_All256CoverageValuesAndEdgeColors_When_BlitGlyphMaskOpaqueColorSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 88, entry255: 237);
        int[] edgeVals = [0, 1, 127, 128, 254, 255];
        int width = 256;
        byte[] mask = new byte[width];
        for (int i = 0; i < 256; i++) mask[i] = (byte)i;
        int stride = width * 4;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int si = 0; si < edgeVals.Length && allMatch; si++)
        {
            int c = edgeVals[si];
            for (int di = 0; di < edgeVals.Length && allMatch; di++)
            {
                byte dVal = (byte)edgeVals[di];
                byte[] dstSimd = new byte[stride];
                for (int p = 0; p < stride; p += 4)
                {
                    dstSimd[p] = dVal;
                    dstSimd[p + 1] = (byte)(255 - dVal);
                    dstSimd[p + 2] = (byte)((dVal + c) & 0xFF);
                    dstSimd[p + 3] = 255;
                }
                byte[] dstScalar = (byte[])dstSimd.Clone();

                TextLayoutEngine.BlitGlyphMaskOpaqueColorSimd(
                    dstSimd, mask, width, 0, 0, 0, 0, 0, width, 1,
                    stride, c, 255 - c, (c * 3) & 0xFF, ref lut[0]);

                RunScalarReference(
                    dstScalar, mask, width, 0, 0, 0, 0, 0, width, 1,
                    stride, c, 255 - c, (c * 3) & 0xFF, ref lut[0]);

                if (!dstSimd.AsSpan().SequenceEqual(dstScalar))
                {
                    allMatch = false;
                    mismatch = $"Edge color mismatch for c={c}, d={dVal}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    private static void RunScalarReference(
        byte[] rgbaBuffer,
        byte[] alphaMask,
        int maskW,
        int maskStartX,
        int gx,
        int gy,
        int x0,
        int y0,
        int x1,
        int y1,
        int dstRowStride,
        int colorR,
        int colorG,
        int colorB,
        ref byte gammaLut)
    {
        int count = x1 - x0;
        if (count <= 0 || y0 >= y1) return;

        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(alphaMask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgbaBuffer);

        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstRowStride) + (x0 << 2));
            TextLayoutEngine.BlitOpaqueScalarSpan(
                rgbaBuffer, ref sRow, ref dRow, 0, count, py, x0, dstRowStride, colorR, colorG, colorB, ref gammaLut);
        }
    }

    private static byte[] CreateIdentityLut()
    {
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)i;
        return lut;
    }

    private static byte[] CreateNonIdentityLut(byte entryZero, byte entry255)
    {
        byte[] lut = new byte[256];
        lut[0] = entryZero;
        for (int i = 1; i < 255; i++)
        {
            double c = i / 255.0;
            lut[i] = (byte)Math.Clamp((int)Math.Round(Math.Pow(c, 0.55) * 255.0), 1, 254);
        }
        lut[255] = entry255;
        return lut;
    }

    private static void FillMixedCoverage(byte[] mask, Random rng)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            int r = rng.Next(100);
            mask[i] = r < 25 ? (byte)0 : r < 45 ? (byte)255 : (byte)rng.Next(1, 255);
        }
    }

    private static byte[] CreateRandomRgbaBuffer(int length, Random rng, bool allOpaque)
    {
        byte[] buf = new byte[length];
        rng.NextBytes(buf);
        for (int i = 3; i < length; i += 4)
        {
            buf[i] = allOpaque
                ? (byte)255
                : (rng.Next(4) switch { 0 => (byte)0, 1 => (byte)255, _ => (byte)rng.Next(1, 255) });
        }
        return buf;
    }
}
