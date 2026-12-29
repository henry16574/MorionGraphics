using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 PixelConverter 跨平台 Vector128 統一實作（SwapRb、ForceOpaque、Rgb565、Rgba16、Gray8/Alpha8、Rgb888、RgbaF32）
/// 在所有尾端長度、原地重疊、極端浮點數（NaN/±Inf）與填充跨距下皆與純量參考 100% 位元一致且零配置。
/// </summary>
[TestClass]
public sealed class PixelConverterVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 SwapRbPixels 在所有尾端長度及 forceOpaque 切換下（獨立緩衝區）與純量交換 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_AllTailLengths_When_SwapRbPixels_Then_MatchesScalarBitExact(bool forceOpaque)
    {
        // Arrange
        var rng = new Random(1001 + (forceOpaque ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 4];
            byte[] expected = new byte[len * 4];
            SwapRbScalar(src, expected, len, forceOpaque);
            PixelConverter.SwapRbPixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                forceOpaque);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"SwapRbPixels mismatch at len={failedLen}, forceOpaque={forceOpaque}");
    }

    /// <summary>
    /// 測試 SwapRbPixels 在原地重疊（src == dst）呼叫時不毀損相鄰像素且與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_InPlaceBuffer_When_SwapRbPixels_Then_MatchesScalarBitExact(bool forceOpaque)
    {
        // Arrange
        var rng = new Random(1020 + (forceOpaque ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] buf = new byte[len * 4];
            rng.NextBytes(buf);
            byte[] expected = new byte[len * 4];
            SwapRbScalar(buf, expected, len, forceOpaque);
            PixelConverter.SwapRbPixels(
                ref MemoryMarshal.GetArrayDataReference(buf),
                ref MemoryMarshal.GetArrayDataReference(buf),
                len,
                forceOpaque);
            if (!buf.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"In-place SwapRbPixels mismatch at len={failedLen}, forceOpaque={forceOpaque}");
    }

    /// <summary>
    /// 測試 ForceOpaquePixels32 在所有尾端長度（含原地重疊與獨立緩衝區）下將 Alpha 設為 255 且 RGB 保持不變。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengths_When_ForceOpaquePixels32_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(2002);
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 4];
            byte[] expected = new byte[len * 4];
            for (int i = 0; i < len; i++)
            {
                expected[i * 4] = src[i * 4];
                expected[(i * 4) + 1] = src[(i * 4) + 1];
                expected[(i * 4) + 2] = src[(i * 4) + 2];
                expected[(i * 4) + 3] = 255;
            }
            PixelConverter.ForceOpaquePixels32(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"ForceOpaquePixels32 mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 Pack8888ToRgb565Pixels 在 RGBA 與 BGRA 來源與所有尾端長度下與純量定點公式 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_AllTailLengths_When_Pack8888ToRgb565Pixels_Then_MatchesScalarBitExact(bool srcIsBgra)
    {
        // Arrange
        var rng = new Random(3003 + (srcIsBgra ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 2];
            byte[] expected = new byte[len * 2];
            Pack8888ToRgb565Scalar(src, expected, len, srcIsBgra);
            PixelConverter.Pack8888ToRgb565Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                srcIsBgra);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Pack8888ToRgb565Pixels mismatch at len={failedLen}, srcIsBgra={srcIsBgra}");
    }

    /// <summary>
    /// 測試 PackRgba16To8888Pixels 在所有尾端長度、BGRA 交換與強制不透明組合下（含極端 16-bit 邊界值）與純量除法 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Given_AllTailLengthsAndEdgeUshortValues_When_PackRgba16To8888Pixels_Then_MatchesScalarBitExact(
        bool dstIsBgra, bool forceOpaque)
    {
        // Arrange
        ushort[] edges = [0, 1, 127, 128, 129, 256, 257, 32767, 32768, 65280, 65534, 65535];
        var rng = new Random(4004 + (dstIsBgra ? 2 : 0) + (forceOpaque ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 8];
            Span<ushort> srcU16 = MemoryMarshal.Cast<byte, ushort>(src.AsSpan());
            for (int i = 0; i < srcU16.Length; i++)
                srcU16[i] = i < edges.Length ? edges[i] : (ushort)rng.Next(0, 65536);

            byte[] actual = new byte[len * 4];
            byte[] expected = new byte[len * 4];
            PackRgba16To8888Scalar(srcU16, expected, len, dstIsBgra, forceOpaque);
            PixelConverter.PackRgba16To8888Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                dstIsBgra,
                forceOpaque);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"PackRgba16To8888Pixels mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 Unpack8888ToRgba16Pixels 在所有尾端長度、BGRA 與強制不透明組合下與純量乘法（× 257）100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Given_AllTailLengths_When_Unpack8888ToRgba16Pixels_Then_MatchesScalarBitExact(
        bool srcIsBgra, bool forceOpaque)
    {
        // Arrange
        var rng = new Random(5005 + (srcIsBgra ? 2 : 0) + (forceOpaque ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 8];
            byte[] expected = new byte[len * 8];
            Unpack8888ToRgba16Scalar(src, MemoryMarshal.Cast<byte, ushort>(expected.AsSpan()), len, srcIsBgra, forceOpaque);
            PixelConverter.Unpack8888ToRgba16Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                srcIsBgra,
                forceOpaque);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Unpack8888ToRgba16Pixels mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 UnpackRgb565To8888Pixels 在所有尾端長度與 RGBA/BGRA 目標下與純量展開 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_AllTailLengths_When_UnpackRgb565To8888Pixels_Then_MatchesScalarBitExact(bool dstIsBgra)
    {
        // Arrange
        var rng = new Random(6006 + (dstIsBgra ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 2];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 4];
            byte[] expected = new byte[len * 4];
            UnpackRgb565To8888Scalar(MemoryMarshal.Cast<byte, ushort>(src), expected, len, dstIsBgra);
            PixelConverter.UnpackRgb565To8888Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                dstIsBgra);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"UnpackRgb565To8888Pixels mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 Expand8BitSingleTo8888Pixels 與 Pack8888ToSingle8Pixels（Gray8 / Alpha8）在所有尾端長度下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_AllTailLengths_When_Expand8BitSingleTo8888Pixels_Then_MatchesScalarBitExact(bool isAlphaOnly)
    {
        // Arrange
        var rng = new Random(7007 + (isAlphaOnly ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 4];
            byte[] expected = new byte[len * 4];
            for (int i = 0; i < len; i++)
            {
                uint v = src[i];
                uint px = isAlphaOnly ? (v << 24) : (v | (v << 8) | (v << 16) | 0xFF000000u);
                BinaryPrimitivesWriteUInt32Le(expected.AsSpan(i * 4, 4), px);
            }
            PixelConverter.Expand8BitSingleTo8888Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                isAlphaOnly);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Expand8BitSingleTo8888Pixels mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 Pack8888ToSingle8Pixels 在 RGBA/BGRA 與 Gray8/Alpha8 所有組合及尾端長度下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Given_AllTailLengths_When_Pack8888ToSingle8Pixels_Then_MatchesScalarBitExact(bool bgra, bool alphaOnly)
    {
        // Arrange
        var rng = new Random(8008 + (bgra ? 2 : 0) + (alphaOnly ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len];
            byte[] expected = new byte[len];
            int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
            for (int i = 0; i < len; i++)
            {
                int s = i * 4;
                expected[i] = alphaOnly
                    ? src[s + 3]
                    : (byte)(((13933 * src[s + rOff]) + (46871 * src[s + 1]) + (4732 * src[s + bOff]) + 32768) >> 16);
            }
            PixelConverter.Pack8888ToSingle8Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                bgra,
                alphaOnly);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Pack8888ToSingle8Pixels mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 UnpackRgb888To8888Pixels 與 Pack8888ToRgb888Pixels 在精確無填充緩衝區與所有尾端長度下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_ExactUnpaddedRgb888Buffers_When_RoundTrippingRgb888And8888_Then_MatchesScalarBitExact(bool isBgra)
    {
        // Arrange
        var rng = new Random(9009 + (isBgra ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] rgb = new byte[len * 3];
            rng.NextBytes(rgb);
            byte[] actual8888 = new byte[len * 4];
            byte[] expected8888 = new byte[len * 4];
            byte[] actualRgb = new byte[len * 3];
            byte[] expectedRgb = new byte[len * 3];

            int rOff = isBgra ? 2 : 0, bOff = isBgra ? 0 : 2;
            for (int i = 0; i < len; i++)
            {
                expected8888[(i * 4) + rOff] = rgb[i * 3];
                expected8888[(i * 4) + 1] = rgb[(i * 3) + 1];
                expected8888[(i * 4) + bOff] = rgb[(i * 3) + 2];
                expected8888[(i * 4) + 3] = 255;

                expectedRgb[i * 3] = expected8888[(i * 4) + rOff];
                expectedRgb[(i * 3) + 1] = expected8888[(i * 4) + 1];
                expectedRgb[(i * 3) + 2] = expected8888[(i * 4) + bOff];
            }

            PixelConverter.UnpackRgb888To8888Pixels(
                ref MemoryMarshal.GetArrayDataReference(rgb),
                ref MemoryMarshal.GetArrayDataReference(actual8888),
                len,
                isBgra);
            PixelConverter.Pack8888ToRgb888Pixels(
                ref MemoryMarshal.GetArrayDataReference(actual8888),
                ref MemoryMarshal.GetArrayDataReference(actualRgb),
                len,
                isBgra);

            if (!actual8888.AsSpan().SequenceEqual(expected8888) || !actualRgb.AsSpan().SequenceEqual(expectedRgb))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"Rgb888 <-> 8888 mismatch at len={failedLen}, isBgra={isBgra}");
    }

    /// <summary>
    /// 測試 TransferF32And8888Pixels（RgbaF32 -> 8888）遇到 NaN、-Inf、+Inf、負數與超界值時皆正確映射至 [0..255] 且與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Given_SpecialFloatValuesIncludingNanAndInf_When_TransferF32To8888_Then_MatchesScalarBitExact(
        bool bgra, bool forceOpaque)
    {
        // Arrange
        float[] specials =
        [
            float.NaN, float.NegativeInfinity, float.PositiveInfinity, -0.5f,
            0.0f, -0.0f, 0.5f, 1.0f,
            1.5f, 127.5f / 255f, 128.5f / 255f, 0.25f,
            float.Epsilon, 1f / 510f, 254.5f / 255f, float.MaxValue,
        ];
        var rng = new Random(10101);
        const int len = 33;
        byte[] src = new byte[len * 16];
        Span<float> srcF = MemoryMarshal.Cast<byte, float>(src.AsSpan());
        for (int i = 0; i < srcF.Length; i++)
            srcF[i] = i < specials.Length ? specials[i] : (float)((rng.NextDouble() * 1.4) - 0.2);

        byte[] actual = new byte[len * 4];
        byte[] expected = new byte[len * 4];
        int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
        for (int i = 0; i < len; i++)
        {
            expected[(i * 4) + rOff] = ToByteScalar(srcF[i * 4]);
            expected[(i * 4) + 1] = ToByteScalar(srcF[(i * 4) + 1]);
            expected[(i * 4) + bOff] = ToByteScalar(srcF[(i * 4) + 2]);
            expected[(i * 4) + 3] = forceOpaque ? (byte)255 : ToByteScalar(srcF[(i * 4) + 3]);
        }

        // Act
        PixelConverter.TransferF32And8888Pixels(
            ref MemoryMarshal.GetArrayDataReference(src),
            ref MemoryMarshal.GetArrayDataReference(actual),
            len,
            to8888: true,
            bgra,
            forceOpaque);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 TransferF32And8888Pixels（8888 -> RgbaF32）在所有尾端長度、BGRA 與強制不透明組合下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Given_AllTailLengths_When_Transfer8888ToF32_Then_MatchesScalarBitExact(bool bgra, bool forceOpaque)
    {
        // Arrange
        var rng = new Random(11111 + (bgra ? 2 : 0) + (forceOpaque ? 1 : 0));
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] src = new byte[len * 4];
            rng.NextBytes(src);
            byte[] actual = new byte[len * 16];
            byte[] expected = new byte[len * 16];
            Span<float> expF = MemoryMarshal.Cast<byte, float>(expected.AsSpan());
            int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
            for (int i = 0; i < len; i++)
            {
                expF[i * 4] = src[(i * 4) + rOff] / 255f;
                expF[(i * 4) + 1] = src[(i * 4) + 1] / 255f;
                expF[(i * 4) + 2] = src[(i * 4) + bOff] / 255f;
                expF[(i * 4) + 3] = forceOpaque ? 1f : (src[(i * 4) + 3] / 255f);
            }
            PixelConverter.TransferF32And8888Pixels(
                ref MemoryMarshal.GetArrayDataReference(src),
                ref MemoryMarshal.GetArrayDataReference(actual),
                len,
                to8888: false,
                bgra,
                forceOpaque);
            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"8888 -> F32 mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，連續呼叫所有 PixelConverter Vector128 統一核心必須保持 0 位元組託管記憶體配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpPixelConverterKernels_When_Converting65Pixels_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int len = 65;
        byte[] b4a = new byte[len * 4];
        byte[] b4b = new byte[len * 4];
        byte[] b2 = new byte[len * 2];
        byte[] b3 = new byte[len * 3];
        byte[] b1 = new byte[len];
        byte[] b8 = new byte[len * 8];
        byte[] b16 = new byte[len * 16];
        new Random(12345).NextBytes(b4a);

        ref byte r4a = ref MemoryMarshal.GetArrayDataReference(b4a);
        ref byte r4b = ref MemoryMarshal.GetArrayDataReference(b4b);
        ref byte r2 = ref MemoryMarshal.GetArrayDataReference(b2);
        ref byte r3 = ref MemoryMarshal.GetArrayDataReference(b3);
        ref byte r1 = ref MemoryMarshal.GetArrayDataReference(b1);
        ref byte r8 = ref MemoryMarshal.GetArrayDataReference(b8);
        ref byte r16 = ref MemoryMarshal.GetArrayDataReference(b16);

        PixelConverter.SwapRbPixels(ref r4a, ref r4b, len, true);
        PixelConverter.ForceOpaquePixels32(ref r4a, ref r4b, len);
        PixelConverter.Pack8888ToRgb565Pixels(ref r4a, ref r2, len, false);
        PixelConverter.UnpackRgb565To8888Pixels(ref r2, ref r4b, len, false);
        PixelConverter.Unpack8888ToRgba16Pixels(ref r4a, ref r8, len, false, false);
        PixelConverter.PackRgba16To8888Pixels(ref r8, ref r4b, len, false, false);
        PixelConverter.Pack8888ToSingle8Pixels(ref r4a, ref r1, len, false, false);
        PixelConverter.Expand8BitSingleTo8888Pixels(ref r1, ref r4b, len, false);
        PixelConverter.Pack8888ToRgb888Pixels(ref r4a, ref r3, len, false);
        PixelConverter.UnpackRgb888To8888Pixels(ref r3, ref r4b, len, false);
        PixelConverter.TransferF32And8888Pixels(ref r4a, ref r16, len, to8888: false, bgra: false, forceOpaque: false);
        PixelConverter.TransferF32And8888Pixels(ref r16, ref r4b, len, to8888: true, bgra: false, forceOpaque: false);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PixelConverter.SwapRbPixels(ref r4a, ref r4b, len, true);
        PixelConverter.ForceOpaquePixels32(ref r4a, ref r4b, len);
        PixelConverter.Pack8888ToRgb565Pixels(ref r4a, ref r2, len, false);
        PixelConverter.UnpackRgb565To8888Pixels(ref r2, ref r4b, len, false);
        PixelConverter.Unpack8888ToRgba16Pixels(ref r4a, ref r8, len, false, false);
        PixelConverter.PackRgba16To8888Pixels(ref r8, ref r4b, len, false, false);
        PixelConverter.Pack8888ToSingle8Pixels(ref r4a, ref r1, len, false, false);
        PixelConverter.Expand8BitSingleTo8888Pixels(ref r1, ref r4b, len, false);
        PixelConverter.Pack8888ToRgb888Pixels(ref r4a, ref r3, len, false);
        PixelConverter.UnpackRgb888To8888Pixels(ref r3, ref r4b, len, false);
        PixelConverter.TransferF32And8888Pixels(ref r4a, ref r16, len, to8888: false, bgra: false, forceOpaque: false);
        PixelConverter.TransferF32And8888Pixels(ref r16, ref r4b, len, to8888: true, bgra: false, forceOpaque: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試跨格式轉換於奇數寬度且含額外填充列跨距（padded stride）時不越界污染哨兵位元組。
    /// </summary>
    [TestMethod]
    public void Given_OddWidthWithPaddedStride_When_ConvertingViaPublicConvertApi_Then_PreservesPaddingCanaries()
    {
        // Arrange
        const int w = 17, h = 5;
        int srcStride = (w * 4) + 13;
        int dstStride = (w * 3) + 11;
        byte[] src = new byte[srcStride * h];
        byte[] dst = new byte[dstStride * h];
        new Random(13579).NextBytes(src);
        Array.Fill(dst, (byte)0xA5);
        var srcInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        var dstInfo = new PixmapInfo(w, h, PixelFormat.Rgb888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        PixelConverter.Convert(src, in srcInfo, dst, in dstInfo, srcStride, dstStride);

        // Assert
        bool canariesIntact = true;
        for (int y = 0; y < h && canariesIntact; y++)
        {
            for (int pad = w * 3; pad < dstStride; pad++)
            {
                if (dst[(y * dstStride) + pad] != 0xA5)
                {
                    canariesIntact = false;
                    break;
                }
            }
        }
        Assert.IsTrue(canariesIntact);
    }

    /// <summary>
    /// 測試 ForceOpaquePixels32 在原地重疊（src == dst）與所有尾端長度下皆安全將 Alpha 設為 255 且保持 RGB 不變。
    /// </summary>
    [TestMethod]
    public void Given_InPlaceBuffer_When_ForceOpaquePixels32_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(14141);
        bool allExact = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] buf = new byte[len * 4];
            rng.NextBytes(buf);
            byte[] expected = (byte[])buf.Clone();
            for (int i = 0; i < len; i++)
                expected[(i * 4) + 3] = 255;
            PixelConverter.ForceOpaquePixels32(
                ref MemoryMarshal.GetArrayDataReference(buf),
                ref MemoryMarshal.GetArrayDataReference(buf),
                len);
            if (!buf.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                failedLen = len;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allExact, $"In-place ForceOpaquePixels32 mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 Pack8888ToRgb565Pixels 遍歷全數 0..255 通道值時與 MathF.Round((c / 255f) * 31/63) 100% 位元精確相等。
    /// </summary>
    [TestMethod]
    public void Given_All256ChannelValues_When_Pack8888ToRgb565Pixels_Then_MatchesMathFRoundBitExact()
    {
        // Arrange
        const int len = 256;
        byte[] src = new byte[len * 4];
        byte[] actual = new byte[len * 2];
        byte[] expected = new byte[len * 2];
        Span<ushort> expU16 = MemoryMarshal.Cast<byte, ushort>(expected.AsSpan());
        for (int c = 0; c < len; c++)
        {
            src[c * 4] = (byte)c;
            src[(c * 4) + 1] = (byte)(255 - c);
            src[(c * 4) + 2] = (byte)c;
            src[(c * 4) + 3] = (byte)c;
            uint r5 = (uint)MathF.Round((c / 255f) * 31f);
            uint g6 = (uint)MathF.Round(((255 - c) / 255f) * 63f);
            uint b5 = (uint)MathF.Round((c / 255f) * 31f);
            expU16[c] = (ushort)((r5 << 11) | (g6 << 5) | b5);
        }

        // Act
        PixelConverter.Pack8888ToRgb565Pixels(
            ref MemoryMarshal.GetArrayDataReference(src),
            ref MemoryMarshal.GetArrayDataReference(actual),
            len,
            srcIsBgra: false);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試所有統一核心在 pixelCount 小於等於 0 時安全返回且不異動哨兵位元組。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(int.MinValue)]
    public void Given_NonPositivePixelCount_When_CallingUnifiedKernels_Then_DoesNotMutateSentinelBuffer(int count)
    {
        // Arrange
        byte[] src = [0x11, 0x22, 0x33, 0x44];
        byte[] dst = [0xAA, 0xBB, 0xCC, 0xDD];
        ref byte s = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte d = ref MemoryMarshal.GetArrayDataReference(dst);

        // Act
        PixelConverter.SwapRbPixels(ref s, ref d, count, true);
        PixelConverter.ForceOpaquePixels32(ref s, ref d, count);
        PixelConverter.Pack8888ToRgb565Pixels(ref s, ref d, count, false);
        PixelConverter.UnpackRgb565To8888Pixels(ref s, ref d, count, false);
        PixelConverter.Unpack8888ToRgba16Pixels(ref s, ref d, count, false, false);
        PixelConverter.PackRgba16To8888Pixels(ref s, ref d, count, false, false);
        PixelConverter.Pack8888ToSingle8Pixels(ref s, ref d, count, false, false);
        PixelConverter.Expand8BitSingleTo8888Pixels(ref s, ref d, count, false);
        PixelConverter.Pack8888ToRgb888Pixels(ref s, ref d, count, false);
        PixelConverter.UnpackRgb888To8888Pixels(ref s, ref d, count, false);
        PixelConverter.TransferF32And8888Pixels(ref s, ref d, count, true, false, false);
        PixelConverter.TransferF32And8888Pixels(ref s, ref d, count, false, false, false);

        // Assert
        CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, dst);
    }

    private static void SwapRbScalar(ReadOnlySpan<byte> src, Span<byte> dst, int count, bool forceOpaque)
    {
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            byte r = src[o];
            byte g = src[o + 1];
            byte b = src[o + 2];
            byte a = forceOpaque ? (byte)255 : src[o + 3];
            dst[o] = b;
            dst[o + 1] = g;
            dst[o + 2] = r;
            dst[o + 3] = a;
        }
    }

    private static void Pack8888ToRgb565Scalar(ReadOnlySpan<byte> src, Span<byte> dst, int count, bool srcIsBgra)
    {
        Span<ushort> d16 = MemoryMarshal.Cast<byte, ushort>(dst);
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            uint r = src[o + (srcIsBgra ? 2 : 0)];
            uint g = src[o + 1];
            uint b = src[o + (srcIsBgra ? 0 : 2)];
            uint r5 = ((r * 31u + 128u) * 257u) >> 16;
            uint g6 = ((g * 63u + 128u) * 257u) >> 16;
            uint b5 = ((b * 31u + 128u) * 257u) >> 16;
            d16[i] = (ushort)((r5 << 11) | (g6 << 5) | b5);
        }
    }

    private static void PackRgba16To8888Scalar(ReadOnlySpan<ushort> src, Span<byte> dst, int count, bool dstIsBgra, bool forceOpaque)
    {
        int rOff = dstIsBgra ? 2 : 0, bOff = dstIsBgra ? 0 : 2;
        for (int i = 0; i < count; i++)
        {
            int s = i * 4, d = i * 4;
            dst[d + rOff] = (byte)((src[s] + 128) / 257);
            dst[d + 1] = (byte)((src[s + 1] + 128) / 257);
            dst[d + bOff] = (byte)((src[s + 2] + 128) / 257);
            dst[d + 3] = forceOpaque ? (byte)255 : (byte)((src[s + 3] + 128) / 257);
        }
    }

    private static void Unpack8888ToRgba16Scalar(ReadOnlySpan<byte> src, Span<ushort> dst, int count, bool srcIsBgra, bool forceOpaque)
    {
        int rOff = srcIsBgra ? 2 : 0, bOff = srcIsBgra ? 0 : 2;
        for (int i = 0; i < count; i++)
        {
            int s = i * 4, d = i * 4;
            dst[d] = (ushort)(src[s + rOff] * 257);
            dst[d + 1] = (ushort)(src[s + 1] * 257);
            dst[d + 2] = (ushort)(src[s + bOff] * 257);
            dst[d + 3] = forceOpaque ? (ushort)65535 : (ushort)(src[s + 3] * 257);
        }
    }

    private static void UnpackRgb565To8888Scalar(ReadOnlySpan<ushort> src, Span<byte> dst, int count, bool dstIsBgra)
    {
        int rOff = dstIsBgra ? 2 : 0, bOff = dstIsBgra ? 0 : 2;
        for (int i = 0; i < count; i++)
        {
            uint p = src[i];
            dst[(i * 4) + rOff] = (byte)(((((p >> 11) & 0x1Fu) * 527u) + 23u) >> 6);
            dst[(i * 4) + 1] = (byte)(((((p >> 5) & 0x3Fu) * 259u) + 33u) >> 6);
            dst[(i * 4) + bOff] = (byte)((((p & 0x1Fu) * 527u) + 23u) >> 6);
            dst[(i * 4) + 3] = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToByteScalar(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BinaryPrimitivesWriteUInt32Le(Span<byte> dst, uint value) =>
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(dst), value);
}
