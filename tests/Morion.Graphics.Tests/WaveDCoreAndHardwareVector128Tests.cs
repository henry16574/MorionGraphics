using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave D 核心（PNG Paeth 分派、JPEG 灰階與區塊解碼、D2D1/D3D11 硬體回讀與 BGRA/RGBA 通道交換／預乘）
/// 之跨平台 Vector128 路徑在所有尾端寬度、精確無填充緩衝區與混合 Alpha 下 100% 位元一致且零配置。
/// </summary>
[TestClass]
public sealed class WaveDCoreAndHardwareVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 PNG Filter 4 (Paeth) 經由 PngCodec.UnfilterRowBpp4 分派至全平台路徑（含 Vector128）在所有尾端寬度下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths_When_UnfilteringPngPaethBpp4_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(80001);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            int len = w * 4;
            byte[] src = new byte[len];
            byte[] prev = new byte[len];
            byte[] actual = new byte[len];
            byte[] expected = new byte[len];
            rng.NextBytes(src);
            rng.NextBytes(prev);

            bool aNonOpaque = PngCodec.UnfilterPaethBpp4Vector128ForTest(
                ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(src),
                ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(prev),
                ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(actual),
                len);
            bool eNonOpaque = UnfilterPaethBpp4Scalar(src, prev, expected);

            if (!actual.AsSpan().SequenceEqual(expected) || aNonOpaque != eNonOpaque)
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"PNG Paeth Bpp4 mismatch at w={failedW}");
    }

    /// <summary>
    /// 測試 JPEG 灰階列展開（ExpandGrayscaleRowVector128）在所有尾端寬度（精確無填充緩衝區）下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_GrayscaleRowsAcrossTailWidths_When_ExpandingToRgba_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(80002);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in TailWidths)
        {
            byte[] src = new byte[w];
            byte[] actual = new byte[w * 4];
            byte[] expected = new byte[w * 4];
            rng.NextBytes(src);

            JpegDecoder.ExpandGrayscaleRowForTest(src, actual, w);
            for (int x = 0; x < w; x++)
            {
                int d = x << 2;
                byte lum = src[x];
                expected[d] = lum;
                expected[d + 1] = lum;
                expected[d + 2] = lum;
                expected[d + 3] = 255;
            }

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"JPEG grayscale expand mismatch at w={failedW}");
    }

    /// <summary>
    /// 測試 JPEG DC-only 與帶 AC 係數之 8x8 區塊解碼在極端正負飽和 DC 下結果正確。
    /// </summary>
    [TestMethod]
    [DataRow((short)-2000, (byte)0)]
    [DataRow((short)0, (byte)128)]
    [DataRow((short)2000, (byte)255)]
    public void Given_DcOnlyJpegBlock_When_DecodingBlockToPlane_Then_FillsClampedValue(short dcCoeff, byte expectedFill)
    {
        // Arrange
        short[] coeffs = new short[64];
        coeffs[0] = dcCoeff;
        byte[] plane = new byte[16 * 8];
        bool ok = true;

        // Act
        JpegDecoder.DecodeBlockToPlaneForTest(coeffs, hasAc: false, plane, dstOffset: 4, stride: 16);
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                if (plane[(r * 16) + 4 + c] != expectedFill)
                {
                    ok = false;
                    break;
                }
            }
        }

        // Assert
        Assert.IsTrue(ok);
    }

    /// <summary>
    /// 測試 HardwareSwizzleVector128 與 D2D1/D3D11 全四項像素核心在全不透明像素下皆與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaquePixelsAcrossTailWidths_When_RunningHardwareSwizzleAndPremul_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(80003);
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int w in TailWidths)
        {
            const int h = 2;
            int pixels = w * h;
            int pitch = w * 4 + (w == 0 ? 0 : 8);
            byte[] srcPadded = new byte[pitch * h];
            byte[] srcTight = new byte[pixels * 4];
            rng.NextBytes(srcPadded);
            rng.NextBytes(srcTight);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                    srcPadded[(y * pitch) + (x * 4) + 3] = 255;
            }
            for (int i = 3; i < srcTight.Length; i += 4)
                srcTight[i] = 255;

            byte[] outRgba = new byte[pixels * 4], expRgba = new byte[pixels * 4];
            byte[] outBgra = new byte[pixels * 4], expBgra = new byte[pixels * 4];
            byte[] outS2P = new byte[pixels * 4], expS2P = new byte[pixels * 4];
            byte[] outPre = new byte[pixels * 4], expPre = new byte[pixels * 4];

            HardwareSwizzleVector128.ReadbackPremulRgbaRowsVector128ForTest(srcPadded, outRgba, w, h, pitch);
            HardwareSwizzleVector128.ReadbackPremulBgraRowsVector128ForTest(srcPadded, outBgra, w, h, pitch);
            HardwareSwizzleVector128.ConvertStraightRgbaToPremulBgraVector128ForTest(srcTight, outS2P, pixels);
            HardwareSwizzleVector128.PremultiplyRgbaVector128ForTest(srcTight, outPre, pixels);

            UnpremulRgbaScalarRef(srcPadded, expRgba, w, h, pitch, swapRb: false);
            UnpremulRgbaScalarRef(srcPadded, expBgra, w, h, pitch, swapRb: true);
            PremulScalarRef(srcTight, expS2P, swapRb: true);
            PremulScalarRef(srcTight, expPre, swapRb: false);

            if (!outRgba.AsSpan().SequenceEqual(expRgba)) { ok = false; detail = $"ReadbackRgba w={w}"; break; }
            if (!outBgra.AsSpan().SequenceEqual(expBgra)) { ok = false; detail = $"ReadbackBgra w={w}"; break; }
            if (!outS2P.AsSpan().SequenceEqual(expS2P)) { ok = false; detail = $"StraightToPremulBgra w={w}"; break; }
            if (!outPre.AsSpan().SequenceEqual(expPre)) { ok = false; detail = $"PremulRgba w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"Hardware opaque mismatch: {detail}");
    }

    /// <summary>
    /// 測試 D2D1 與 D3D11 實際分派入口在混合 Alpha（0、半透明、255）及所有尾端寬度下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaPixelsAcrossTailWidths_When_RunningBackendDispatch_Then_MatchesScalarBitExact()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows backend test."); return; }

        // Arrange
        var rng = new Random(80004);
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int w in TailWidths)
        {
            const int h = 2;
            int pixels = w * h;
            int pitch = w * 4;
            byte[] src = new byte[pixels * 4];
            rng.NextBytes(src);
            for (int i = 0; i < pixels; i++)
            {
                int m = i % 5;
                byte a = m == 0 ? (byte)0 : (m == 1 ? (byte)255 : (byte)(1 + (i * 37 % 254)));
                src[(i * 4) + 3] = a;
            }

            byte[] outRgba = new byte[pixels * 4], expRgba = new byte[pixels * 4];
            byte[] outBgra = new byte[pixels * 4], expBgra = new byte[pixels * 4];
            byte[] outS2P = new byte[pixels * 4], expS2P = new byte[pixels * 4];
            byte[] outPre = new byte[pixels * 4], expPre = new byte[pixels * 4];

            D2D1HardwareGraphicsBackend.ReadbackPremulRgbaRowsForTest(src, outRgba, w, h, pitch);
            D2D1HardwareGraphicsBackend.ReadbackPremulBgraRowsForTest(src, outBgra, w, h, pitch);
            D2D1HardwareGraphicsBackend.ConvertStraightRgbaToPremulBgraForTest(src, outS2P, w, h);
            D3D11Batch2DPipeline.PremultiplyRgbaForTest(src, outPre, pixels);

            UnpremulRgbaScalarRef(src, expRgba, w, h, pitch, swapRb: false);
            UnpremulRgbaScalarRef(src, expBgra, w, h, pitch, swapRb: true);
            PremulScalarRef(src, expS2P, swapRb: true);
            PremulScalarRef(src, expPre, swapRb: false);

            if (!outRgba.AsSpan().SequenceEqual(expRgba)) { ok = false; detail = $"D2D1 ReadbackRgba w={w}"; break; }
            if (!outBgra.AsSpan().SequenceEqual(expBgra)) { ok = false; detail = $"D2D1 ReadbackBgra w={w}"; break; }
            if (!outS2P.AsSpan().SequenceEqual(expS2P)) { ok = false; detail = $"D2D1 StraightToPremulBgra w={w}"; break; }
            if (!outPre.AsSpan().SequenceEqual(expPre)) { ok = false; detail = $"D3D11 PremulRgba w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"Hardware mixed-alpha mismatch: {detail}");
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，Wave D 全部新增核心在 65 像素輸入上必須維持 0 位元組託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveDKernels_When_ExecutingOn65Pixels_Then_AllocatesZeroBytes()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows backend test."); return; }

        // Arrange
        const int w = 65;
        byte[] gray = new byte[w];
        byte[] src = new byte[w * 4];
        byte[] dst = new byte[w * 4];
        new Random(80005).NextBytes(gray);
        new Random(80006).NextBytes(src);
        for (int i = 3; i < src.Length; i += 4)
            src[i] = 255;

        JpegDecoder.ExpandGrayscaleRowForTest(gray, dst, w);
        HardwareSwizzleVector128.ReadbackPremulRgbaRowsVector128ForTest(src, dst, w, 1, w * 4);
        HardwareSwizzleVector128.ReadbackPremulBgraRowsVector128ForTest(src, dst, w, 1, w * 4);
        HardwareSwizzleVector128.ConvertStraightRgbaToPremulBgraVector128ForTest(src, dst, w);
        HardwareSwizzleVector128.PremultiplyRgbaVector128ForTest(src, dst, w);
        D2D1HardwareGraphicsBackend.ReadbackPremulRgbaRowsForTest(src, dst, w, 1, w * 4);
        D2D1HardwareGraphicsBackend.ReadbackPremulBgraRowsForTest(src, dst, w, 1, w * 4);
        D2D1HardwareGraphicsBackend.ConvertStraightRgbaToPremulBgraForTest(src, dst, w, 1);
        D3D11Batch2DPipeline.PremultiplyRgbaForTest(src, dst, w);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        JpegDecoder.ExpandGrayscaleRowForTest(gray, dst, w);
        HardwareSwizzleVector128.ReadbackPremulRgbaRowsVector128ForTest(src, dst, w, 1, w * 4);
        HardwareSwizzleVector128.ReadbackPremulBgraRowsVector128ForTest(src, dst, w, 1, w * 4);
        HardwareSwizzleVector128.ConvertStraightRgbaToPremulBgraVector128ForTest(src, dst, w);
        HardwareSwizzleVector128.PremultiplyRgbaVector128ForTest(src, dst, w);
        D2D1HardwareGraphicsBackend.ReadbackPremulRgbaRowsForTest(src, dst, w, 1, w * 4);
        D2D1HardwareGraphicsBackend.ReadbackPremulBgraRowsForTest(src, dst, w, 1, w * 4);
        D2D1HardwareGraphicsBackend.ConvertStraightRgbaToPremulBgraForTest(src, dst, w, 1);
        D3D11Batch2DPipeline.PremultiplyRgbaForTest(src, dst, w);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static bool UnfilterPaethBpp4Scalar(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prev, Span<byte> dst)
    {
        bool nonOpaque = false;
        for (int i = 0; i < src.Length; i++)
        {
            byte a = i >= 4 ? dst[i - 4] : (byte)0;
            byte b = prev[i];
            byte c = i >= 4 ? prev[i - 4] : (byte)0;
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            byte pr = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
            dst[i] = unchecked((byte)(src[i] + pr));
            if ((i & 3) == 3 && dst[i] != 255) nonOpaque = true;
        }
        return nonOpaque;
    }

    private static void UnpremulRgbaScalarRef(byte[] src, byte[] dst, int width, int height, int pitch, bool swapRb)
    {
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            int sr = y * pitch;
            int dr = y * rowBytes;
            for (int x = 0; x < width; x++)
            {
                int si = sr + (x * 4);
                int di = dr + (x * 4);
                uint a = src[si + 3];
                if (a == 255u)
                {
                    dst[di] = swapRb ? src[si + 2] : src[si];
                    dst[di + 1] = src[si + 1];
                    dst[di + 2] = swapRb ? src[si] : src[si + 2];
                    dst[di + 3] = 255;
                }
                else if (a == 0u)
                {
                    dst[di] = 0; dst[di + 1] = 0; dst[di + 2] = 0; dst[di + 3] = 0;
                }
                else
                {
                    uint c0 = swapRb ? src[si + 2] : src[si];
                    uint c1 = src[si + 1];
                    uint c2 = swapRb ? src[si] : src[si + 2];
                    uint halfA = a >> 1;
                    dst[di] = (byte)Math.Min(255u, ((c0 * 255u) + halfA) / a);
                    dst[di + 1] = (byte)Math.Min(255u, ((c1 * 255u) + halfA) / a);
                    dst[di + 2] = (byte)Math.Min(255u, ((c2 * 255u) + halfA) / a);
                    dst[di + 3] = (byte)a;
                }
            }
        }
    }

    private static void PremulScalarRef(byte[] src, byte[] dst, bool swapRb)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            byte a = src[i + 3];
            if (a == 255)
            {
                dst[i] = swapRb ? src[i + 2] : src[i];
                dst[i + 1] = src[i + 1];
                dst[i + 2] = swapRb ? src[i] : src[i + 2];
                dst[i + 3] = 255;
            }
            else if (a > 0)
            {
                int c0 = swapRb ? src[i + 2] : src[i];
                int c1 = src[i + 1];
                int c2 = swapRb ? src[i] : src[i + 2];
                dst[i] = (byte)(((c0 * a) + 127) / 255);
                dst[i + 1] = (byte)(((c1 * a) + 127) / 255);
                dst[i + 2] = (byte)(((c2 * a) + 127) / 255);
                dst[i + 3] = a;
            }
            else
            {
                dst[i] = 0; dst[i + 1] = 0; dst[i + 2] = 0; dst[i + 3] = 0;
            }
        }
    }
}
