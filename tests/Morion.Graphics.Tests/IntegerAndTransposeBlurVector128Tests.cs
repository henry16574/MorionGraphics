using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class IntegerAndTransposeBlurVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static byte[] CreateDeterministicRgba(int w, int h, int seed, bool opaque)
    {
        var rng = new Random(seed);
        byte[] buf = new byte[w * h * 4];
        rng.NextBytes(buf);
        if (opaque)
        {
            for (int i = 3; i < buf.Length; i += 4)
                buf[i] = 255;
        }
        return buf;
    }

    private static void GetRecip16Ref(int r, out ushort recip, out ushort half)
    {
        int k = (2 * r) + 1;
        recip = (ushort)((65536 + k - 1) / k);
        half = (ushort)r;
    }

    private static void BoxBlurHorizontal1DRef(ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int r, bool forceOpaque)
    {
        int rowBytes = w * 4;
        if (r <= 0)
        {
            src[..(h * rowBytes)].CopyTo(dst);
            if (forceOpaque)
            {
                for (int i = 3; i < h * rowBytes; i += 4) dst[i] = 255;
            }
            return;
        }

        GetRecip16Ref(r, out ushort recip, out ushort half);
        for (int y = 0; y < h; y++)
        {
            int ro = y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    if (forceOpaque && c == 3)
                    {
                        dst[ro + (x * 4) + c] = 255;
                        continue;
                    }
                    int sum = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int sx = Math.Clamp(x + k, 0, w - 1);
                        sum += src[ro + (sx * 4) + c];
                    }
                    dst[ro + (x * 4) + c] = (byte)(((sum + half) * recip) >> 16);
                }
            }
        }
    }

    private static void BoxBlurVertical1DRef(ReadOnlySpan<byte> src, Span<byte> dst, int w, int h, int r, bool forceOpaque)
    {
        int rowBytes = w * 4;
        if (r <= 0)
        {
            src[..(h * rowBytes)].CopyTo(dst);
            if (forceOpaque)
            {
                for (int i = 3; i < h * rowBytes; i += 4) dst[i] = 255;
            }
            return;
        }

        GetRecip16Ref(r, out ushort recip, out ushort half);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < rowBytes; x++)
            {
                if (forceOpaque && (x & 3) == 3)
                {
                    dst[(y * rowBytes) + x] = 255;
                    continue;
                }
                int sum = 0;
                for (int k = -r; k <= r; k++)
                {
                    int sy = Math.Clamp(y + k, 0, h - 1);
                    sum += src[(sy * rowBytes) + x];
                }
                dst[(y * rowBytes) + x] = (byte)(((sum + half) * recip) >> 16);
            }
        }
    }

    private static byte[] Blur3PassRef(byte[] src, int w, int h, int rx0, int rx1, int rx2, int ry0, int ry1, int ry2, bool forceOpaque)
    {
        byte[] a = new byte[src.Length];
        byte[] b = new byte[src.Length];
        BoxBlurVertical1DRef(src, a, w, h, ry0, false);
        BoxBlurVertical1DRef(a, b, w, h, ry1, false);
        BoxBlurVertical1DRef(b, a, w, h, ry2, false);
        BoxBlurHorizontal1DRef(a, b, w, h, rx0, false);
        BoxBlurHorizontal1DRef(b, a, w, h, rx1, false);
        BoxBlurHorizontal1DRef(a, b, w, h, rx2, forceOpaque);
        return b;
    }

    private static bool BytesEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceEqual(b);

    /// <summary>
    /// 測試 FusedTranspose 3-pass Box Blur Vector128 核心在多種尾端尺寸（含 64 列 stride 補齊）下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_TailDimensionsIncluding64_When_TryProcessFusedTranspose3PassBoxBlurVector128_Then_BitExactWithReference()
    {
        // Arrange
        (int W, int H)[] sizes = [(8, 8), (9, 15), (16, 16), (17, 31), (32, 64), (33, 17), (65, 33)];
        bool allMatch = true;

        // Act
        foreach (var (w, h) in sizes)
        {
            byte[] src = CreateDeterministicRgba(w, h, 1000 + (w * 37) + h, opaque: false);
            byte[] dst = new byte[src.Length];
            bool ran = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(src, dst, w, h, 2, 3, 4, 1, 2, 3, forceOpaqueAlpha: true);
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                byte[] expected = Blur3PassRef(src, w, h, 2, 3, 4, 1, 2, 3, forceOpaque: true);
                allMatch &= ran && BytesEqual(dst, expected);
            }
            else
            {
                allMatch &= !ran;
            }
        }

        // Assert
        Assert.IsTrue(allMatch, "FusedTranspose Vector128 在尾端尺寸下必須與純量 100% 位元一致。");
    }

    /// <summary>
    /// 測試 FusedTranspose Vector128 核心在保留 Alpha 通道（forceOpaqueAlpha=false）與大半徑（r1=r2=24）下與純量參考位元一致。
    /// </summary>
    [TestMethod]
    public void Given_MaxRadiusAndPreserveAlpha_When_TryProcessFusedTranspose3PassBoxBlurVector128_Then_BitExactWithReference()
    {
        // Arrange
        const int w = 35;
        const int h = 29;
        byte[] src = CreateDeterministicRgba(w, h, 2222, opaque: false);
        byte[] dst = new byte[src.Length];
        byte[] expected = Blur3PassRef(src, w, h, 12, 24, 24, 12, 24, 24, forceOpaque: false);

        // Act
        bool ran = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(src, dst, w, h, 12, 24, 24, 12, 24, 24, forceOpaqueAlpha: false);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(ran);
            CollectionAssert.AreEqual(expected, dst);
        }
        else
        {
            Assert.IsFalse(ran);
        }
    }

    /// <summary>
    /// 測試 FusedTranspose Vector128 核心在第一階段最大安全半徑（r0=127）下不發生 ushort 溢位且與純量參考完全一致。
    /// </summary>
    [TestMethod]
    public void Given_MaxSafeFirstStageRadius127_When_TryProcessFusedTranspose3PassBoxBlurVector128_Then_BitExactWithoutOverflow()
    {
        // Arrange
        const int w = 16;
        const int h = 16;
        byte[] src = new byte[w * h * 4];
        Array.Fill(src, (byte)255);
        byte[] dst = new byte[src.Length];

        // Act
        bool ran = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(src, dst, w, h, 127, 1, 1, 127, 1, 1, forceOpaqueAlpha: true);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(ran);
            int badIdx = -1;
            for (int i = 0; i < dst.Length; i++)
            {
                if (dst[i] != 255) { badIdx = i; break; }
            }
            Assert.IsTrue(badIdx < 0, $"全白影像在 r0=127 模糊後仍應全為 255，實際首個差異 dst[{badIdx}]={((badIdx >= 0) ? dst[badIdx] : -1)}。");
        }
        else
        {
            Assert.IsFalse(ran);
        }
    }

    /// <summary>
    /// 測試 FusedTranspose Vector128 核心在尺寸過小、半徑超出上限或緩衝過短時安全回傳 false（反面防禦測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidParamsOrShortBuffers_When_TryProcessFusedTranspose3PassBoxBlurVector128_Then_ReturnsFalseSafely()
    {
        // Arrange
        byte[] ok = new byte[16 * 16 * 4];
        byte[] tooShort = new byte[ok.Length - 1];

        // Act
        bool small = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(ok, ok, 7, 16, 1, 1, 1, 1, 1, 1, true);
        bool r0Over = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(ok, ok, 16, 16, 128, 1, 1, 1, 1, 1, true);
        bool r1Over = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(ok, ok, 16, 16, 1, 25, 1, 1, 1, 1, true);
        bool rZero = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(ok, ok, 16, 16, 0, 1, 1, 1, 1, 1, true);
        bool shortBuf = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(tooShort, ok, 16, 16, 1, 1, 1, 1, 1, 1, true);

        // Assert
        Assert.IsFalse(small || r0Over || r1Over || rZero || shortBuf);
    }

    /// <summary>
    /// 測試 FusedTranspose Vector128 核心暖機後執行維持零託管配置（小尺寸單執行緒與大尺寸緩衝重用）。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpFusedTransposeVector128_When_Processing_Then_ZeroBytesAllocated()
    {
        // Arrange
        const int w = 33;
        const int h = 33;
        byte[] src = CreateDeterministicRgba(w, h, 3333, opaque: true);
        byte[] dst = new byte[src.Length];
        _ = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(src, dst, w, h, 3, 5, 7, 3, 5, 7, forceOpaqueAlpha: true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ran = ImageFilter.TryProcessFusedTranspose3PassBoxBlurVector128(src, dst, w, h, 3, 5, 7, 3, 5, 7, forceOpaqueAlpha: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, $"FusedTranspose Vector128 穩態配置應為 0 B，實際為 {allocated} B。");
        Assert.AreEqual(Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian, ran);
    }

    /// <summary>
    /// 測試水平 4 列融合 Gather/Blur/Scatter Vector128 核心在所有非零尾端寬度下與純量 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths_When_RunOpaqueBlurHorizontalBatchVector128_Then_BitExactWithReference()
    {
        // Arrange
        const int h = 4;
        bool allMatch = true;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            byte[] src = CreateDeterministicRgba(w, h, 4000 + w, opaque: false);
            byte[] dst = new byte[src.Length];
            byte[] bufA = new byte[w * 16];
            byte[] bufB = new byte[w * 16];
            int y = 0;
            ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, dst, w * 4, w, ref y, h, 2, 3, 4, bufA, bufB);

            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                byte[] t0 = new byte[src.Length];
                byte[] t1 = new byte[src.Length];
                byte[] exp = new byte[src.Length];
                BoxBlurHorizontal1DRef(src, t0, w, h, 2, false);
                BoxBlurHorizontal1DRef(t0, t1, w, h, 3, false);
                BoxBlurHorizontal1DRef(t1, exp, w, h, 4, true);
                allMatch &= y == 4 && BytesEqual(dst, exp);
            }
            else
            {
                allMatch &= y == 0;
            }
        }

        // Assert
        Assert.IsTrue(allMatch, "水平 4 列融合 Vector128 在所有尾端寬度下應與純量 100% 位元一致。");
    }

    /// <summary>
    /// 測試水平 4 列融合 Vector128 核心在零半徑（r=0）時正確執行原樣搬移並強制 Alpha 為 255。
    /// </summary>
    [TestMethod]
    public void Given_ZeroRadii_When_RunOpaqueBlurHorizontalBatchVector128_Then_CopiesAndForcesOpaqueAlpha()
    {
        // Arrange
        const int w = 17;
        const int h = 4;
        byte[] src = CreateDeterministicRgba(w, h, 4567, opaque: false);
        byte[] dst = new byte[src.Length];
        byte[] bufA = new byte[w * 16];
        byte[] bufB = new byte[w * 16];
        int y = 0;

        // Act
        ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, dst, w * 4, w, ref y, h, 0, 0, 0, bufA, bufB);

        // Assert
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            byte[] expected = new byte[src.Length];
            BoxBlurHorizontal1DRef(src, expected, w, h, 0, forceOpaque: true);
            Assert.AreEqual(4, y);
            CollectionAssert.AreEqual(expected, dst);
        }
        else
        {
            Assert.AreEqual(0, y);
        }
    }

    /// <summary>
    /// 測試垂直條帶 Vector128 核心在完整 64-byte 與非對齊寬度（含 16B SIMD 與純量尾端）下與純量 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AlignedAndUnalignedBandLengths_When_BoxBlurVerticalBytesClampVector128_Then_BitExactWithReference()
    {
        // Arrange
        const int w = 17;
        const int h = 19;
        const int r = 5;
        int rowBytes = w * 4;
        GetRecip16Ref(r, out ushort recip, out ushort half);
        byte[] src = CreateDeterministicRgba(w, h, 5050, opaque: false);
        byte[] expected = new byte[src.Length];
        BoxBlurVertical1DRef(src, expected, w, h, r, forceOpaque: true);
        byte[] actual = new byte[src.Length];

        // Act
        ImageFilter.BoxBlurVerticalBytesClampVector128(src, rowBytes, 0, actual, rowBytes, 0, h, 64, r, recip, half, forceOpaqueAlpha: true);
        ImageFilter.BoxBlurVerticalBytesClampVector128(src, rowBytes, 64, actual, rowBytes, 64, h, rowBytes - 64, r, recip, half, forceOpaqueAlpha: true);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試水平與垂直 Vector128 核心暖機後在穩態執行時維持零託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpFastIntegerBlurVector128_When_RunningHorizontalAndVertical_Then_ZeroBytesAllocated()
    {
        // Arrange
        const int w = 32;
        const int h = 8;
        int rowBytes = w * 4;
        GetRecip16Ref(3, out ushort recip, out ushort half);
        byte[] src = CreateDeterministicRgba(w, h, 6060, opaque: true);
        byte[] mid = new byte[src.Length];
        byte[] dst = new byte[src.Length];
        byte[] bufA = new byte[w * 16];
        byte[] bufB = new byte[w * 16];
        int y = 0;
        ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, mid, rowBytes, w, ref y, h, 2, 3, 4, bufA, bufB);
        ImageFilter.BoxBlurVerticalBytesClampVector128(mid, rowBytes, 0, dst, rowBytes, 0, h, 64, 3, recip, half, forceOpaqueAlpha: true);
        y = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, mid, rowBytes, w, ref y, h, 2, 3, 4, bufA, bufB);
        ImageFilter.BoxBlurVerticalBytesClampVector128(mid, rowBytes, 0, dst, rowBytes, 0, h, 64, 3, recip, half, forceOpaqueAlpha: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, $"FastIntegerBlur Vector128 熱路徑應為 0 B 配置，實際為 {allocated} B。");
    }

    /// <summary>
    /// 測試端對端 ProcessOpaqueInteger3PassBoxBlur 在尾端寬度與小/中 sigma 下輸出尺寸正確且保持完全不透明。
    /// </summary>
    [TestMethod]
    public void Given_TailWidthsAndSigma_When_ProcessOpaqueInteger3PassBoxBlur_Then_ProducesValidOpaqueImage()
    {
        // Arrange
        bool allValid = true;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 17;
            byte[] px = CreateDeterministicRgba(w, h, 7070 + w, opaque: true);
            var img = new RgbaImage(w, h, px, hasNonOpaqueAlpha: false);
            RgbaImage blurred = ImageFilter.ProcessOpaqueInteger3PassBoxBlur(img, w, h, 2.5f, 2.5f);
            allValid &= blurred.Width == w && blurred.Height == h && !blurred.HasNonOpaqueAlpha;
            for (int i = 3; i < blurred.RgbaPixels.Length; i += 4)
            {
                if (blurred.RgbaPixels[i] != 255) { allValid = false; break; }
            }
        }

        // Assert
        Assert.IsTrue(allValid, "端對端不透明整數模糊在所有尾端寬度下必須維持尺寸正確且 Alpha 全為 255。");
    }

    /// <summary>
    /// 測試公開轉置模糊分發 TryProcessFusedTranspose3PassBoxBlurInto 在大於等於 16×16 影像與半徑超標時行為正確。
    /// </summary>
    [TestMethod]
    public void Given_ValidAndOversizedRadius_When_TryProcessFusedTranspose3PassBoxBlurInto_Then_MatchesExpectedDispatch()
    {
        // Arrange
        const int w = 24;
        const int h = 24;
        byte[] src = CreateDeterministicRgba(w, h, 8080, opaque: true);
        byte[] dst = new byte[src.Length];
        byte[] expected = Blur3PassRef(src, w, h, 2, 3, 4, 2, 3, 4, forceOpaque: true);

        // Act
        bool okValid = ImageFilter.TryProcessFusedTranspose3PassBoxBlurInto(src, dst, w, h, 2, 3, 4, 2, 3, 4, forceOpaqueAlpha: true);
        bool okOversized = ImageFilter.TryProcessFusedTranspose3PassBoxBlurInto(src, dst, w, h, 2, 30, 4, 2, 3, 4, forceOpaqueAlpha: true);

        // Assert
        Assert.IsFalse(okOversized);
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Assert.IsTrue(okValid);
            CollectionAssert.AreEqual(expected, dst);
        }
        else
        {
            Assert.IsFalse(okValid);
        }
    }

    /// <summary>
    /// 測試水平 4 列融合 Vector128 核心在寬度為 0、緩衝過短或半徑大於 127 時安全略過（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ZeroWidthOrRadiusOver127_When_RunOpaqueBlurHorizontalBatchVector128_Then_SkipsSafely()
    {
        // Arrange
        byte[] src = new byte[64];
        byte[] dst = new byte[64];
        byte[] buf = new byte[64];
        int y0 = 0;
        int y1 = 0;

        // Act
        ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, dst, 16, 0, ref y0, 4, 1, 1, 1, buf, buf);
        ImageFilter.RunOpaqueBlurHorizontalBatchVector128(src, dst, 16, 4, ref y1, 4, 128, 1, 1, buf, buf);

        // Assert
        Assert.AreEqual(0, y0);
        Assert.AreEqual(0, y1);
    }
}
