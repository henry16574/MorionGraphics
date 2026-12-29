using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 WebP Lossless 與 VP8 YUV 跨平台 Vector128 路徑之位元級等價性、邊界安全性與零配置特性。
/// </summary>
[TestClass]
public sealed class WebPVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
    private static readonly int[] YuvWidths = [1, 2, 3, 4, 7, 8, 9, 10, 12, 15, 16, 17, 18, 19, 31, 32, 33, 34, 35, 65];
    private static readonly int[] YuvHeights = [1, 2, 3, 5, 7];

    #region ConvertArgbU32ToRgbaInPlace

    /// <summary>
    /// 測試在忽略 Alpha 模式下，所有尾端寬度之 ARGB 轉 RGBA 結果與標量參考完全位元一致且強制 Alpha=255。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueModeAndTailWidths_When_ConvertArgbU32ToRgbaInPlace_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int count in TailWidths)
        {
            byte[] actual = CreateArgbBytes(count, seed: 100 + count, forceOpaqueAlpha: false);
            byte[] expected = (byte[])actual.Clone();
            bool expectedHasAlpha = ConvertArgbToRgbaScalarRef(expected, count, alphaUsed: false);
            bool actualHasAlpha = WebPDecoder.ConvertArgbU32ToRgbaInPlace(actual, count, alphaUsed: false);

            if (actualHasAlpha != expectedHasAlpha || !actual.AsSpan().SequenceEqual(expected))
            {
                mismatches.Add($"count={count}, alpha={actualHasAlpha}/{expectedHasAlpha}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試在啟用 Alpha 模式下，所有尾端寬度與混合透明像素之轉換與標量參考位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AlphaUsedAndTailWidths_When_ConvertArgbU32ToRgbaInPlace_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int count in TailWidths)
        {
            byte[] actual = CreateArgbBytes(count, seed: 200 + count, forceOpaqueAlpha: false);
            byte[] expected = (byte[])actual.Clone();
            bool expectedHasAlpha = ConvertArgbToRgbaScalarRef(expected, count, alphaUsed: true);
            bool actualHasAlpha = WebPDecoder.ConvertArgbU32ToRgbaInPlace(actual, count, alphaUsed: true);

            if (actualHasAlpha != expectedHasAlpha || !actual.AsSpan().SequenceEqual(expected))
            {
                mismatches.Add($"count={count}, alpha={actualHasAlpha}/{expectedHasAlpha}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試在啟用 Alpha 模式下，若僅尾端單一像素（位於 Vector128 / 標量尾端區段）為半透明，仍正確回傳 true。
    /// </summary>
    [TestMethod]
    public void Given_OnlyLastPixelTransparent_When_ConvertArgbU32ToRgbaInPlace_Then_ReturnsTrue()
    {
        // Arrange
        const int count = 21; // 16 (AVX-512) + 4 (Vector128) + 1 (scalar)
        byte[] buf = CreateArgbBytes(count, seed: 301, forceOpaqueAlpha: true);
        buf[((count - 1) * 4) + 3] = 254;

        // Act
        bool hasNonOpaque = WebPDecoder.ConvertArgbU32ToRgbaInPlace(buf, count, alphaUsed: true);

        // Assert
        Assert.IsTrue(hasNonOpaque);
    }

    /// <summary>
    /// 測試在啟用 Alpha 模式下，若單一 128-bit 向量內第 4 像素半透明，Vector128 路徑仍正確偵測。
    /// </summary>
    [TestMethod]
    public void Given_FourthPixelInVector128Transparent_When_ConvertArgbU32ToRgbaInPlace_Then_ReturnsTrue()
    {
        // Arrange
        const int count = 20; // 16 (AVX-512) + 4 (Vector128)
        byte[] buf = CreateArgbBytes(count, seed: 302, forceOpaqueAlpha: true);
        buf[((count - 1) * 4) + 3] = 128;

        // Act
        bool hasNonOpaque = WebPDecoder.ConvertArgbU32ToRgbaInPlace(buf, count, alphaUsed: true);

        // Assert
        Assert.IsTrue(hasNonOpaque);
    }

    /// <summary>
    /// 測試在啟用 Alpha 模式下且全像素完全不透明時，回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_AllOpaquePixelsWithAlphaUsed_When_ConvertArgbU32ToRgbaInPlace_Then_ReturnsFalse()
    {
        // Arrange
        const int count = 33;
        byte[] buf = CreateArgbBytes(count, seed: 303, forceOpaqueAlpha: true);

        // Act
        bool hasNonOpaque = WebPDecoder.ConvertArgbU32ToRgbaInPlace(buf, count, alphaUsed: true);

        // Assert
        Assert.IsFalse(hasNonOpaque);
    }

    /// <summary>
    /// 測試 ARGB 轉 RGBA 在暖機後執行熱路徑為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpBuffer_When_ConvertArgbU32ToRgbaInPlace_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] buf = CreateArgbBytes(65, seed: 304, forceOpaqueAlpha: false);
        _ = WebPDecoder.ConvertArgbU32ToRgbaInPlace(buf, 65, alphaUsed: true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        _ = WebPDecoder.ConvertArgbU32ToRgbaInPlace(buf, 65, alphaUsed: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region ApplyInverseSubtractGreen

    /// <summary>
    /// 測試反向 SubtractGreen 在各種尾端寬度與位元組溢位回捲情境下與標量參考位元一致。
    /// </summary>
    [TestMethod]
    public void Given_WraparoundAndTailWidths_When_ApplyInverseSubtractGreen_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int count in TailWidths)
        {
            uint[] actual = CreateArgbPixels(count, seed: 400 + count);
            uint[] expected = (uint[])actual.Clone();
            ApplyInverseSubtractGreenScalarRef(expected);
            WebPDecoder.ApplyInverseSubtractGreen(actual);

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                mismatches.Add($"count={count}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試反向 SubtractGreen 在暖機後對空陣列與大陣列維持零託管配置且空陣列不拋錯。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpBuffer_When_ApplyInverseSubtractGreen_Then_AllocatesZeroBytes()
    {
        // Arrange
        uint[] buf = CreateArgbPixels(65, seed: 450);
        WebPDecoder.ApplyInverseSubtractGreen(Span<uint>.Empty);
        WebPDecoder.ApplyInverseSubtractGreen(buf);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPDecoder.ApplyInverseSubtractGreen(buf);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region ApplyInverseColorTransform

    /// <summary>
    /// 測試反向色彩轉換在正負有號乘數、零乘數跳過及非對齊尾端寬度下與標量參考位元一致。
    /// </summary>
    [TestMethod]
    public void Given_SignedMultipliersAndOddWidths_When_ApplyInverseColorTransform_Then_MatchesScalarBitExact()
    {
        // Arrange
        int[] widths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        int[] sizeBitsList = [2, 3, 4, 5];
        var mismatches = new List<string>();

        // Act
        foreach (int sizeBits in sizeBitsList)
        {
            foreach (int w in widths)
            {
                int h = w == 0 ? 0 : 7;
                int bw = w == 0 ? 0 : ((w + (1 << sizeBits) - 1) >> sizeBits);
                int bh = h == 0 ? 0 : ((h + (1 << sizeBits) - 1) >> sizeBits);
                uint[] actual = CreateArgbPixels(w * h, seed: 500 + w + (sizeBits * 31));
                uint[] expected = (uint[])actual.Clone();
                uint[] tData = CreateColorTransformData(bw * bh, seed: 600 + w + sizeBits);
                if (tData.Length > 1) tData[1] = 0u; // 涵蓋 (g2r | g2b | r2b) == 0 跳過分支

                ApplyInverseColorTransformScalarRef(expected, w, h, sizeBits, tData);
                WebPDecoder.ApplyInverseColorTransform(actual, w, h, sizeBits, tData);

                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    mismatches.Add($"sizeBits={sizeBits}, w={w}, h={h}");
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    /// <summary>
    /// 測試反向色彩轉換在暖機後為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpBuffer_When_ApplyInverseColorTransform_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 33, h = 9, sizeBits = 3;
        int bw = (w + 7) >> 3, bh = (h + 7) >> 3;
        uint[] buf = CreateArgbPixels(w * h, seed: 699);
        uint[] tData = CreateColorTransformData(bw * bh, seed: 700);
        WebPDecoder.ApplyInverseColorTransform(buf, w, h, sizeBits, tData);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPDecoder.ApplyInverseColorTransform(buf, w, h, sizeBits, tData);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region ApplyInversePredictorTransform（模式 0..13 獨立覆蓋）

    /// <summary>測試 Predictor 模式 0（Black）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode0_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(0);

    /// <summary>測試 Predictor 模式 1（Left 前綴和）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode1_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(1);

    /// <summary>測試 Predictor 模式 2（Top）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode2_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(2);

    /// <summary>測試 Predictor 模式 3（TopRight）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode3_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(3);

    /// <summary>測試 Predictor 模式 4（TopLeft）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode4_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(4);

    /// <summary>測試 Predictor 模式 5（Average2(Average2(L, TR), T)）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode5_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(5);

    /// <summary>測試 Predictor 模式 6（Average2(L, TL)）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode6_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(6);

    /// <summary>測試 Predictor 模式 7（Average2(L, T)）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode7_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(7);

    /// <summary>測試 Predictor 模式 8（Average2(TL, T)）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode8_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(8);

    /// <summary>測試 Predictor 模式 9（Average2(T, TR)）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode9_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(9);

    /// <summary>測試 Predictor 模式 10（雙層 Average2）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode10_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(10);

    /// <summary>測試 Predictor 模式 11（SelectPredictor，含平手情境）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode11_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(11);

    /// <summary>測試 Predictor 模式 12（ClampAddSubtractFull）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode12_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(12);

    /// <summary>測試 Predictor 模式 13（ClampAddSubtractHalf）與標量參考位元一致。</summary>
    [TestMethod]
    public void Given_PredictorMode13_When_ApplyInversePredictorTransform_Then_MatchesScalarBitExact() =>
        AssertPredictorModeMatchesScalar(13);

    /// <summary>
    /// 測試空白緩衝區呼叫 ApplyInversePredictorTransform 不會拋出例外且零配置。
    /// </summary>
    [TestMethod]
    public void Given_EmptyBuffer_When_ApplyInversePredictorTransform_Then_NoOpAndZeroAlloc()
    {
        // Arrange
        WebPDecoder.ApplyInversePredictorTransform(Span<uint>.Empty, 0, 0, 2, ReadOnlySpan<uint>.Empty);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPDecoder.ApplyInversePredictorTransform(Span<uint>.Empty, 0, 0, 2, ReadOnlySpan<uint>.Empty);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 Predictor Transform 在暖機後執行多區塊解碼為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpPredictorBuffer_When_ApplyInversePredictorTransform_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 33, h = 6, sizeBits = 3;
        int bw = (w + 7) >> 3, bh = (h + 7) >> 3;
        uint[] buf = CreateArgbPixels(w * h, seed: 800);
        uint[] tData = new uint[bw * bh];
        for (int i = 0; i < tData.Length; i++) tData[i] = (uint)(i % 14) << 8;
        WebPDecoder.ApplyInversePredictorTransform(buf, w, h, sizeBits, tData);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPDecoder.ApplyInversePredictorTransform(buf, w, h, sizeBits, tData);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void AssertPredictorModeMatchesScalar(int mode)
    {
        // Arrange
        int[] widths = [1, 2, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        var mismatches = new List<string>();

        // Act
        foreach (int w in widths)
        {
            const int h = 5;
            const int sizeBits = 5; // 32x32 區塊涵蓋跨區塊邊界與尾端
            int bw = (w + 31) >> 5;
            int bh = (h + 31) >> 5;
            uint[] actual = CreateArgbPixels(w * h, seed: 1000 + (mode * 97) + w);
            uint[] expected = (uint[])actual.Clone();
            uint[] tData = new uint[bw * bh];
            Array.Fill(tData, (uint)mode << 8);

            ApplyInversePredictorTransformScalarRef(expected, w, h, sizeBits, tData);
            WebPDecoder.ApplyInversePredictorTransform(actual, w, h, sizeBits, tData);

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                mismatches.Add($"mode={mode}, w={w}");
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join("; ", mismatches));
    }

    #endregion

    #region SelectPredictor / ClampAddSubtractFull / ClampAddSubtractHalf

    /// <summary>
    /// 測試 SelectPredictor 在嚴格小於選擇 Left、平手或大於選擇 Top 之 RFC 9649 規格。
    /// </summary>
    [TestMethod]
    public void Given_TieAndStrictDistanceCases_When_SelectPredictor_Then_MatchesScalarSpec()
    {
        // Arrange
        (uint L, uint T, uint TL)[] cases =
        [
            (0xFF102030u, 0xFF102030u, 0xFF000000u), // 平手 -> T
            (0x00FF0000u, 0xFF000000u, 0x00000000u), // distL=255, distT=255 平手 -> T
            (0xFF101010u, 0xFF111010u, 0xFF101010u), // distL=1, distT=0 -> T
            (0xFF111010u, 0xFF101010u, 0xFF101010u), // distL=0, distT=1 -> L
            (0x8000FF00u, 0x7F0000FFu, 0x7F0000FEu)  // 含 Alpha 距離差
        ];
        bool allMatch = true;

        // Act
        foreach (var (l, t, tl) in cases)
        {
            if (WebPDecoder.SelectPredictor(l, t, tl) != WebPDecoder.SelectPredictorScalar(l, t, tl))
            {
                allMatch = false;
            }
        }
        uint tieResult = WebPDecoder.SelectPredictor(0x11223344u, 0x55667788u, 0x33445566u);

        // Assert
        Assert.IsTrue(allMatch);
        Assert.AreEqual(0x55667788u, tieResult);
    }

    /// <summary>
    /// 測試 ClampAddSubtractFull 在負數飽和為 0 與溢位飽和為 255 之邊界行為。
    /// </summary>
    [TestMethod]
    public void Given_SaturationExtremes_When_ClampAddSubtractFull_Then_ClampsToByteRange()
    {
        // Arrange
        uint l = 0xFF00C880u;
        uint t = 0xFF00C87Fu;
        uint tl = 0x00FF0001u;

        // Act
        uint actual = WebPDecoder.ClampAddSubtractFull(l, t, tl);

        // Assert
        Assert.AreEqual(0xFF00FFFEu, actual);
    }

    /// <summary>
    /// 測試 ClampAddSubtractHalf 在奇數負差值（向零截斷）與飽和極端值下與純量一致。
    /// </summary>
    [TestMethod]
    public void Given_OddNegativeDiffAndExtremes_When_ClampAddSubtractHalf_Then_TruncatesTowardZeroAndClamps()
    {
        // Arrange
        uint a = 0xFF0A0DFFu; // A=255, R=10, G=13, B=255
        uint b = 0x000D0A00u; // A=0,   R=13, G=10, B=0

        // Act
        uint actual = WebPDecoder.ClampAddSubtractHalf(a, b);

        // Assert
        // A: 255 + 255/2 -> clamp 255; R: 10 + (-3/2=-1) = 9; G: 13 + (3/2=1) = 14; B: 255 + 255/2 -> clamp 255
        Assert.AreEqual(0xFF090EFFu, actual);
    }

    #endregion

    #region ConvertVp8Yuv420RowsToRgba

    /// <summary>
    /// 測試無尾端墊片（精確長度緩衝區）時，所有寬高組合之 VP8 YUV420 轉 RGBA 與標量完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ExactUnpaddedBuffers_When_ConvertVp8Yuv420RowsToRgba_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int h in YuvHeights)
        {
            foreach (int w in YuvWidths)
            {
                if (!VerifyYuvConversion(w, h, hasTailPadding: false))
                {
                    mismatches.Add($"{w}x{h}");
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試具 16-byte 尾端墊片時，所有寬高組合之 VP8 YUV420 轉 RGBA 與標量完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_PaddedTailBuffers_When_ConvertVp8Yuv420RowsToRgba_Then_MatchesScalarBitExact()
    {
        // Arrange
        var mismatches = new List<string>();

        // Act
        foreach (int h in YuvHeights)
        {
            foreach (int w in YuvWidths)
            {
                if (!VerifyYuvConversion(w, h, hasTailPadding: true))
                {
                    mismatches.Add($"{w}x{h}");
                }
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches.Count, string.Join(", ", mismatches));
    }

    /// <summary>
    /// 測試極端 Y/U/V 值（0, 15, 16, 235, 240, 255）之飽和裁切結果與標量完全位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeYuvSaturationValues_When_ConvertVp8Yuv420RowsToRgba_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int w = 35, h = 5;
        int cw = (w + 1) >> 1;
        int ch = (h + 1) >> 1;
        byte[] extremes = [0, 15, 16, 128, 235, 240, 255];
        byte[] y = new byte[w * h];
        byte[] u = new byte[cw * ch];
        byte[] v = new byte[cw * ch];
        for (int i = 0; i < y.Length; i++) y[i] = extremes[i % extremes.Length];
        for (int i = 0; i < u.Length; i++) u[i] = extremes[(i * 3) % extremes.Length];
        for (int i = 0; i < v.Length; i++) v[i] = extremes[(i * 5 + 2) % extremes.Length];
        byte[] actual = new byte[w * h * 4];
        byte[] expected = new byte[w * h * 4];

        // Act
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsScalarForTest(0, h, w, h, y, w, u, cw, v, cw, expected);
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(0, h, w, h, y, w, u, cw, v, cw, actual, hasTailPadding: false);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試空列範圍（startY >= endY）不會修改輸出緩衝區且為零配置。
    /// </summary>
    [TestMethod]
    public void Given_EmptyRowRange_When_ConvertVp8Yuv420RowsToRgba_Then_NoOpAndZeroAlloc()
    {
        // Arrange
        byte[] dst = [0xAA, 0xBB, 0xCC, 0xDD];
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(2, 2, 1, 1, [16], 1, [128], 1, [128], 1, dst);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(2, 2, 1, 1, [16], 1, [128], 1, [128], 1, dst);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual((byte)0xAA, dst[0]);
    }

    /// <summary>
    /// 測試 VP8 YUV420 轉 RGBA 在暖機後執行熱路徑為零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpYuvBuffers_When_ConvertVp8Yuv420RowsToRgba_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 65, h = 4;
        int cw = (w + 1) >> 1;
        int ch = (h + 1) >> 1;
        byte[] y = CreateBytes(w * h, seed: 901);
        byte[] u = CreateBytes(cw * ch, seed: 902);
        byte[] v = CreateBytes(cw * ch, seed: 903);
        byte[] rgba = new byte[w * h * 4];
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(0, h, w, h, y, w, u, cw, v, cw, rgba, hasTailPadding: false);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(0, h, w, h, y, w, u, cw, v, cw, rgba, hasTailPadding: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static bool VerifyYuvConversion(int w, int h, bool hasTailPadding)
    {
        int cw = (w + 1) >> 1;
        int ch = (h + 1) >> 1;
        int pad = hasTailPadding ? 16 : 0;
        byte[] y = CreateBytes((w * h) + pad, seed: 1000 + w + (h * 7));
        byte[] u = CreateBytes((cw * ch) + pad, seed: 2000 + w + (h * 11));
        byte[] v = CreateBytes((cw * ch) + pad, seed: 3000 + w + (h * 13));
        byte[] actual = new byte[w * h * 4];
        byte[] expected = new byte[w * h * 4];

        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsScalarForTest(0, h, w, h, y, w, u, cw, v, cw, expected);
        WebPLossyVp8Decoder.ConvertVp8Yuv420RowsToRgba(0, h, w, h, y, w, u, cw, v, cw, actual, hasTailPadding);
        return actual.AsSpan().SequenceEqual(expected);
    }

    #endregion

    #region 測試資料與標量參考實作

    private static byte[] CreateArgbBytes(int pixelCount, int seed, bool forceOpaqueAlpha)
    {
        byte[] buf = new byte[pixelCount * 4];
        var rng = new Random(seed);
        rng.NextBytes(buf);
        if (forceOpaqueAlpha)
        {
            for (int i = 0; i < pixelCount; i++) buf[(i * 4) + 3] = 255;
        }
        return buf;
    }

    private static uint[] CreateArgbPixels(int count, int seed)
    {
        uint[] arr = new uint[count];
        var rng = new Random(seed);
        for (int i = 0; i < count; i++) arr[i] = unchecked((uint)rng.Next());
        return arr;
    }

    private static byte[] CreateBytes(int len, int seed)
    {
        byte[] buf = new byte[len];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static uint[] CreateColorTransformData(int count, int seed)
    {
        uint[] arr = new uint[count];
        var rng = new Random(seed);
        for (int i = 0; i < count; i++)
        {
            uint g2r = (uint)(byte)rng.Next(-128, 128);
            uint g2b = (uint)(byte)rng.Next(-128, 128);
            uint r2b = (uint)(byte)rng.Next(-128, 128);
            arr[i] = g2r | (g2b << 8) | (r2b << 16);
        }
        return arr;
    }

    private static bool ConvertArgbToRgbaScalarRef(byte[] rgba, int pixelCount, bool alphaUsed)
    {
        bool hasNonOpaque = false;
        for (int i = 0; i < pixelCount; i++)
        {
            int di = i * 4;
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(rgba.AsSpan(di, 4));
            byte a = alphaUsed ? (byte)(p >> 24) : (byte)255;
            if (a < 255) hasNonOpaque = true;
            rgba[di] = (byte)(p >> 16);
            rgba[di + 1] = (byte)(p >> 8);
            rgba[di + 2] = (byte)p;
            rgba[di + 3] = a;
        }
        return hasNonOpaque;
    }

    private static void ApplyInverseSubtractGreenScalarRef(Span<uint> pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            uint g = (p >> 8) & 0xFFu;
            uint r = ((p >> 16) + g) & 0xFFu;
            uint b = (p + g) & 0xFFu;
            pixels[i] = (p & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    private static void ApplyInverseColorTransformScalarRef(Span<uint> pixels, int width, int height, int sizeBits, ReadOnlySpan<uint> tData)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0) return;
        int blockSize = 1 << sizeBits;
        int bw = (width + blockSize - 1) >> sizeBits;
        for (int by = 0, y0 = 0; y0 < height; by++, y0 += blockSize)
        {
            int y1 = Math.Min(y0 + blockSize, height);
            for (int bx = 0, x0 = 0; x0 < width; bx++, x0 += blockSize)
            {
                uint c = tData[(by * bw) + bx];
                int g2r = (sbyte)(c & 0xFFu);
                int g2b = (sbyte)((c >> 8) & 0xFFu);
                int r2b = (sbyte)((c >> 16) & 0xFFu);
                if ((g2r | g2b | r2b) == 0) continue;
                int x1 = Math.Min(x0 + blockSize, width);
                for (int y = y0; y < y1; y++)
                {
                    int row = y * width;
                    for (int x = x0; x < x1; x++)
                    {
                        uint p = pixels[row + x];
                        int g = (sbyte)(p >> 8);
                        int r = ((int)(p >> 16) + ((g2r * g) >> 5)) & 0xFF;
                        int b = ((int)p + ((g2b * g) >> 5) + ((r2b * (sbyte)r) >> 5)) & 0xFF;
                        pixels[row + x] = (p & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddArgbRef(uint a, uint b)
    {
        uint lo = ((a & 0x00FF00FFu) + (b & 0x00FF00FFu)) & 0x00FF00FFu;
        uint hi = (((a >> 8) & 0x00FF00FFu) + ((b >> 8) & 0x00FF00FFu)) & 0x00FF00FFu;
        return lo | (hi << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Avg2Ref(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    private static uint ClampFullRef(uint l, uint t, uint tl)
    {
        int b = Math.Clamp((int)(l & 0xFFu) + (int)(t & 0xFFu) - (int)(tl & 0xFFu), 0, 255);
        int g = Math.Clamp((int)((l >> 8) & 0xFFu) + (int)((t >> 8) & 0xFFu) - (int)((tl >> 8) & 0xFFu), 0, 255);
        int r = Math.Clamp((int)((l >> 16) & 0xFFu) + (int)((t >> 16) & 0xFFu) - (int)((tl >> 16) & 0xFFu), 0, 255);
        int a = Math.Clamp((int)(l >> 24) + (int)(t >> 24) - (int)(tl >> 24), 0, 255);
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private static uint ClampHalfRef(uint a, uint b)
    {
        int c0 = (int)(a & 0xFFu); c0 = Math.Clamp(c0 + ((c0 - (int)(b & 0xFFu)) / 2), 0, 255);
        int c1 = (int)((a >> 8) & 0xFFu); c1 = Math.Clamp(c1 + ((c1 - (int)((b >> 8) & 0xFFu)) / 2), 0, 255);
        int c2 = (int)((a >> 16) & 0xFFu); c2 = Math.Clamp(c2 + ((c2 - (int)((b >> 16) & 0xFFu)) / 2), 0, 255);
        int c3 = (int)(a >> 24); c3 = Math.Clamp(c3 + ((c3 - (int)(b >> 24)) / 2), 0, 255);
        return ((uint)c3 << 24) | ((uint)c2 << 16) | ((uint)c1 << 8) | (uint)c0;
    }

    private static void ApplyInversePredictorTransformScalarRef(Span<uint> pixels, int width, int height, int sizeBits, ReadOnlySpan<uint> tData)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0) return;
        int bw = (width + (1 << sizeBits) - 1) >> sizeBits;
        pixels[0] = AddArgbRef(pixels[0], 0xFF000000u);
        for (int x = 1; x < width; x++) pixels[x] = AddArgbRef(pixels[x], pixels[x - 1]);
        for (int y = 1; y < height; y++)
        {
            int row = y * width;
            pixels[row] = AddArgbRef(pixels[row], pixels[row - width]);
            for (int x = 1; x < width; x++)
            {
                int mode = (int)((tData[((y >> sizeBits) * bw) + (x >> sizeBits)] >> 8) & 0xFu);
                uint l = pixels[row + x - 1];
                uint t = pixels[row - width + x];
                uint tl = pixels[row - width + x - 1];
                uint tr = pixels[row - width + x + 1];
                uint pred = mode switch
                {
                    0 => 0xFF000000u,
                    1 => l,
                    2 => t,
                    3 => tr,
                    4 => tl,
                    5 => Avg2Ref(Avg2Ref(l, tr), t),
                    6 => Avg2Ref(l, tl),
                    7 => Avg2Ref(l, t),
                    8 => Avg2Ref(tl, t),
                    9 => Avg2Ref(t, tr),
                    10 => Avg2Ref(Avg2Ref(l, tl), Avg2Ref(t, tr)),
                    11 => WebPDecoder.SelectPredictorScalar(l, t, tl),
                    12 => ClampFullRef(l, t, tl),
                    13 => ClampHalfRef(Avg2Ref(l, t), tl),
                    _ => 0xFF000000u
                };
                pixels[row + x] = AddArgbRef(pixels[row + x], pred);
            }
        }
    }

    #endregion
}
