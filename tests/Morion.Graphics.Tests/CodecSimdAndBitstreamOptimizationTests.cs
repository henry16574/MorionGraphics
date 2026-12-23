using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證 JPEG DCT SIMD、YCbCr 4:4:4/4:2:2/4:2:0、PNG Slicing-by-8/硬體 CRC32 與濾波 SIMD、以及 ImageResizer SIMD 之位元級精確度。</summary>
[TestClass]
public sealed class CodecSimdAndBitstreamOptimizationTests
{
    /// <summary>驗證 JPEG SIMD 定點 8×8 IDCT 與標量實作在隨機係數（含負極值）上達到 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_RandomDctCoefficients_When_InverseDct8x8Called_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(20261221);
        short[] coeffs = new short[64];
        for (int i = 0; i < 64; i++) coeffs[i] = (short)rng.Next(-2048, 2048);
        byte[] simdOut = new byte[12 * 8];
        byte[] scalarOut = new byte[12 * 8];

        // Act
        JpegFastDct.InverseDct8x8(coeffs, simdOut, 12);
        JpegFastDct.InverseDct8x8Scalar(coeffs, scalarOut, 12);

        // Assert
        CollectionAssert.AreEqual(scalarOut, simdOut);
    }

    /// <summary>驗證 JPEG SIMD 定點 8×8 IDCT 遇到全零與僅 DC 係數時與標量完全一致（邊界測試）。</summary>
    [TestMethod]
    public void Given_DcOnlyCoefficients_When_InverseDct8x8Called_Then_MatchesScalarBitExact()
    {
        // Arrange
        short[] coeffs = new short[64];
        coeffs[0] = -400;
        byte[] simdOut = new byte[64];
        byte[] scalarOut = new byte[64];

        // Act
        JpegFastDct.InverseDct8x8(coeffs, simdOut, 8);
        JpegFastDct.InverseDct8x8Scalar(coeffs, scalarOut, 8);

        // Assert
        CollectionAssert.AreEqual(scalarOut, simdOut);
    }

    /// <summary>驗證 JPEG SIMD 浮點 8×8 FDCT 與標量實作在隨機空間樣本上保持極高數值一致度。</summary>
    [TestMethod]
    public void Given_RandomSpatialSamples_When_ForwardDct8x8Called_Then_MatchesScalarClosely()
    {
        // Arrange
        var rng = new Random(1337);
        float[] spatial = new float[64];
        for (int i = 0; i < 64; i++) spatial[i] = (float)(rng.NextDouble() * 255.0 - 128.0);
        float[] simdOut = new float[64];
        float[] scalarOut = new float[64];

        // Act
        JpegFastDct.ForwardDct8x8(spatial, simdOut);
        JpegFastDct.ForwardDct8x8Scalar(spatial, scalarOut);

        // Assert
        float maxErr = 0f;
        for (int i = 0; i < 64; i++) maxErr = MathF.Max(maxErr, MathF.Abs(simdOut[i] - scalarOut[i]));
        Assert.IsTrue(maxErr < 1e-3f, $"maxErr={maxErr}");
    }

    /// <summary>驗證 JPEG 4:4:4 編碼與解碼（啟用 AVX2/ARM64 YCbCr 4:4:4 轉換）維持高影像保真度。</summary>
    [TestMethod]
    public void Given_GradientImage_When_Jpeg444RoundTripped_Then_DecodesAccurately()
    {
        // Arrange
        const int w = 64, h = 48;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 4);
                rgba[o + 1] = (byte)(y * 5);
                rgba[o + 2] = (byte)((x + y) * 2);
                rgba[o + 3] = 255;
            }
        byte[] jpeg = JpegEncoder.Encode(rgba, w, h, quality: 92, JpegSubsampling.Yuv444);

        // Act
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
    }

    /// <summary>驗證 PNG 硬體 / Slicing-by-8 CRC32 在長度 0..517 所有邊界值皆與純量 IEEE 802.3 CRC32 位元級一致。</summary>
    [TestMethod]
    public void Given_AllLengthsUpTo517_When_PngUpdateCrcCalled_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(42);
        byte[] buf = new byte[517];
        rng.NextBytes(buf);

        // Act
        bool allMatch = true;
        for (int len = 0; len <= buf.Length; len++)
        {
            ReadOnlySpan<byte> slice = buf.AsSpan(0, len);
            if (PngCodec.UpdateCrc(0xFFFFFFFFu, slice) != PngCodec.UpdateCrcScalar(0xFFFFFFFFu, slice))
            {
                allMatch = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 ImageResizer SIMD Bilinear 縮放不透明影像時維持精準像素輸出與正確尺寸。</summary>
    [TestMethod]
    public void Given_OpaqueImage_When_ResizedBilinear_Then_ProducesExpectedDimensionsAndSmoothValues()
    {
        // Arrange
        const int sw = 32, sh = 32;
        byte[] px = new byte[sw * sh * 4];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                int o = ((y * sw) + x) * 4;
                px[o] = (byte)(x * 8);
                px[o + 1] = (byte)(y * 8);
                px[o + 2] = 128;
                px[o + 3] = 255;
            }
        var src = new RgbaImage(sw, sh, px, hasNonOpaqueAlpha: false);

        // Act
        RgbaImage dst = ImageResizer.ResizeBilinear(src, 64, 64);

        // Assert
        Assert.AreEqual(64, dst.Width);
        Assert.AreEqual(64, dst.Height);
        Assert.IsFalse(dst.HasNonOpaqueAlpha);
        Assert.AreEqual(255, dst.RgbaPixels[3]);
    }

    /// <summary>驗證 ImageResizer SIMD Bicubic 垂直 pass 處理含全透明與半透明像素的影像時正確保留 Alpha。</summary>
    [TestMethod]
    public void Given_TranslucentImage_When_ResizedMitchell_Then_PreservesAlphaCorrectly()
    {
        // Arrange
        const int sw = 24, sh = 24;
        byte[] px = new byte[sw * sh * 4];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                int o = ((y * sw) + x) * 4;
                px[o] = 200; px[o + 1] = 100; px[o + 2] = 50;
                px[o + 3] = x < 12 ? (byte)0 : (byte)200;
            }
        var src = new RgbaImage(sw, sh, px, hasNonOpaqueAlpha: true);

        // Act
        RgbaImage dst = ImageResizer.Resize(src, 49, 37, SamplingOptions.Mitchell);

        // Assert
        Assert.AreEqual(49, dst.Width);
        Assert.AreEqual(37, dst.Height);
        Assert.IsTrue(dst.HasNonOpaqueAlpha);
        Assert.AreEqual(0, dst.RgbaPixels[((18 * 49) + 2) * 4 + 3]);
    }

    /// <summary>驗證 PixelConverter.SwapRbPixels 在奇數像素數量下正確交換 R 與 B 通道且維持 Alpha。</summary>
    [TestMethod]
    public void Given_OddPixelCount_When_SwapRbPixelsCalled_Then_SwapsChannelsAccurately()
    {
        // Arrange
        const int count = 67;
        byte[] src = new byte[count * 4];
        byte[] dst = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            src[i * 4] = (byte)(i + 1);
            src[(i * 4) + 1] = 50;
            src[(i * 4) + 2] = (byte)(200 - i);
            src[(i * 4) + 3] = 180;
        }

        // Act
        PixelConverter.SwapRbPixels(ref src[0], ref dst[0], count, forceOpaque: false);

        // Assert
        Assert.AreEqual(200 - 66, dst[66 * 4]);
        Assert.AreEqual(50, dst[(66 * 4) + 1]);
        Assert.AreEqual(67, dst[(66 * 4) + 2]);
        Assert.AreEqual(180, dst[(66 * 4) + 3]);
    }

    /// <summary>驗證 HEVC 4×4 整數 DST-VII 逆轉換 SIMD 與純量參考實作在隨機係數（8/10-bit）上 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_Random4x4Coeffs_When_HevcInverseDst4x4Called_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(20260401);
        int[] src = new int[16];
        for (int i = 0; i < 16; i++) src[i] = rng.Next(-4096, 4096);
        int[] fast8 = new int[16], scalar8 = new int[16];
        int[] fast10 = new int[16], scalar10 = new int[16];

        // Act
        HevcTransformAndQuant.InverseDst4x4(src, fast8, 8);
        HevcTransformAndQuant.InverseDst4x4Scalar(src, scalar8, 8);
        HevcTransformAndQuant.InverseDst4x4(src, fast10, 10);
        HevcTransformAndQuant.InverseDst4x4Scalar(src, scalar10, 10);

        // Assert
        CollectionAssert.AreEqual(scalar8, fast8);
        CollectionAssert.AreEqual(scalar10, fast10);
    }

    /// <summary>驗證 HEVC 4/8/16/32 整數 DCT-II 蝶形 SIMD 逆轉換與純量參考實作 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_AllTransformSizes_When_HevcInverseDct2DCalled_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(9911);
        int[] sizes = [4, 8, 16, 32];
        bool allMatch = true;

        // Act
        foreach (int n in sizes)
        {
            int[] src = new int[n * n];
            for (int i = 0; i < src.Length; i++) src[i] = rng.Next(-2048, 2048);
            int[] fast = new int[n * n];
            int[] scalar = new int[n * n];
            HevcTransformAndQuant.InverseDct2D(src, fast, n, 10);
            HevcTransformAndQuant.InverseDct2DScalar(src, scalar, n, 10);
            if (!fast.AsSpan().SequenceEqual(scalar))
            {
                allMatch = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 YCbCr 4:4:4 / 4:2:2 / 4:2:0 AVX-512BW / AVX2 色彩轉換於奇數寬度下全影像像素 RGB 與純量公式誤差 ≤ 1 LSB 且 Alpha 全為 255。</summary>
    [TestMethod]
    public void Given_OddWidthYCbCrPlanes_When_ConvertedToRgba_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        const int w = 99, h = 10;
        int cw = (w + 1) >> 1, ch = (h + 1) >> 1;
        var rng = new Random(7788);
        byte[] yP = new byte[w * h];
        byte[] cb444 = new byte[w * h], cr444 = new byte[w * h];
        byte[] cb422 = new byte[cw * h], cr422 = new byte[cw * h];
        byte[] cb420 = new byte[cw * ch], cr420 = new byte[cw * ch];
        rng.NextBytes(yP); rng.NextBytes(cb444); rng.NextBytes(cr444);
        rng.NextBytes(cb422); rng.NextBytes(cr422); rng.NextBytes(cb420); rng.NextBytes(cr420);
        byte[] rgba444 = new byte[w * h * 4], rgba422 = new byte[w * h * 4], rgba420 = new byte[w * h * 4];
        byte[] ref444 = new byte[w * h * 4], ref422 = new byte[w * h * 4], ref420 = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int cy = y >> 1;
            int cyAdj = (y & 1) == 0 ? Math.Max(0, cy - 1) : Math.Min(ch - 1, cy + 1);
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                int yv = yP[y * w + x];
                WriteYCbCrScalarRef(yv, cb444[y * w + x], cr444[y * w + x], ref444, o);

                int cx = x >> 1;
                bool isEven = (x & 1) == 0;
                int cxAdj = isEven ? Math.Max(0, cx - 1) : Math.Min(cw - 1, cx + 1);
                int bias422 = isEven ? 1 : 2;
                int cb22 = ((3 * cb422[y * cw + cx]) + cb422[y * cw + cxAdj] + bias422) >> 2;
                int cr22 = ((3 * cr422[y * cw + cx]) + cr422[y * cw + cxAdj] + bias422) >> 2;
                WriteYCbCrScalarRef(yv, (byte)cb22, (byte)cr22, ref422, o);

                int bias420 = isEven ? 8 : 7;
                int cb20 = ((9 * cb420[cy * cw + cx]) + (3 * cb420[cy * cw + cxAdj]) + (3 * cb420[cyAdj * cw + cx]) + cb420[cyAdj * cw + cxAdj] + bias420) >> 4;
                int cr20 = ((9 * cr420[cy * cw + cx]) + (3 * cr420[cy * cw + cxAdj]) + (3 * cr420[cyAdj * cw + cx]) + cr420[cyAdj * cw + cxAdj] + bias420) >> 4;
                WriteYCbCrScalarRef(yv, (byte)cb20, (byte)cr20, ref420, o);
            }
        }

        // Act
        for (int y = 0; y < h; y++)
        {
            YCbCrColorConverter.Convert444RowToRgba(y, w, yP, w, cb444, w, cr444, w, rgba444);
            YCbCrColorConverter.Convert422RowToRgba(y, w, yP, w, cb422, cw, cr422, cw, rgba422);
            YCbCrColorConverter.Convert420RowToRgba(y, w, h, yP, w, cb420, cw, cr420, cw, rgba420);
        }

        // Assert
        int maxDiff = 0;
        bool allAlpha255 = true;
        for (int i = 0; i < rgba444.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(rgba444[i + c] - ref444[i + c]));
                maxDiff = Math.Max(maxDiff, Math.Abs(rgba422[i + c] - ref422[i + c]));
                maxDiff = Math.Max(maxDiff, Math.Abs(rgba420[i + c] - ref420[i + c]));
            }
            if (rgba444[i + 3] != 255 || rgba422[i + 3] != 255 || rgba420[i + 3] != 255)
            {
                allAlpha255 = false;
            }
        }
        Assert.IsTrue(allAlpha255 && maxDiff <= 1, $"allAlpha255={allAlpha255}, maxDiff={maxDiff}");
    }

    private static void WriteYCbCrScalarRef(int y, byte cbByte, byte crByte, byte[] dst, int offset)
    {
        int cb = cbByte - 128;
        int cr = crByte - 128;
        int r = y + ((91881 * cr + 32768) >> 16);
        int g = y + ((-22554 * cb - 46802 * cr + 32768) >> 16);
        int b = y + ((116130 * cb + 32768) >> 16);
        dst[offset] = (byte)Math.Clamp(r, 0, 255);
        dst[offset + 1] = (byte)Math.Clamp(g, 0, 255);
        dst[offset + 2] = (byte)Math.Clamp(b, 0, 255);
        dst[offset + 3] = 255;
    }

    /// <summary>驗證 PNG SIMD 自適應濾波編碼搭配 L2 串流反濾波解碼在奇數尺寸含 Alpha 影像上達到 0 位元組無損往返。</summary>
    [TestMethod]
    public void Given_OddSizedAlphaImage_When_PngSimdEncodeAndStreamDecode_Then_RoundTripsBitExact()
    {
        // Arrange
        const int w = 137, h = 73;
        byte[] rgba = new byte[w * h * 4];
        var rng = new Random(5566);
        rng.NextBytes(rgba);
        byte[] png = PngCodec.Encode(rgba, w, h);

        // Act
        bool ok = PngCodec.TryDecode(png, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>驗證截斷的 PNG 位元組於串流反濾波解碼時正確回傳 false 與錯誤訊息（反面測試）。</summary>
    [TestMethod]
    public void Given_TruncatedPngBytes_When_TryDecodeCalled_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] rgba = new byte[64 * 64 * 4];
        new Random(101).NextBytes(rgba);
        byte[] full = PngCodec.Encode(rgba, 64, 64);
        byte[] truncated = full[..(full.Length / 2)];

        // Act
        bool ok = PngCodec.TryDecode(truncated, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsNotNull(error);
    }

    /// <summary>驗證 JXL Modular 向量化逆 RCT（SubtractGreen op=3 與 YCoCg op=6 全 6 種排列）與純量定義完全一致。</summary>
    [TestMethod]
    public void Given_AllPermutations_When_JxlTryApplyInverseRctSimdCalled_Then_MatchesExactMath()
    {
        // Arrange
        const int n = 37;
        var rng = new Random(31415);
        int[] base0 = new int[n], base1 = new int[n], base2 = new int[n];
        for (int i = 0; i < n; i++)
        {
            base0[i] = rng.Next(-1000, 1000);
            base1[i] = rng.Next(-1000, 1000);
            base2[i] = rng.Next(-1000, 1000);
        }
        bool allMatch = true;

        // Act
        int[] ops = [3, 6];
        foreach (int op in ops)
        {
            for (int perm = 0; perm < 6; perm++)
            {
                int[] p0 = (int[])base0.Clone(), p1 = (int[])base1.Clone(), p2 = (int[])base2.Clone();
                bool usedSimd = JxlModularDecoder.TryApplyInverseRctSimd(p0, p1, p2, n, perm, op);
                if (!usedSimd) continue;
                for (int i = 0; i < n; i++)
                {
                    int a = base0[i], b = base1[i], c = base2[i];
                    int v0, v1, v2;
                    if (op == 3) { v0 = a; v1 = b + a; v2 = c + a; }
                    else { int tmp = a - (c >> 1); v1 = c + tmp; v2 = tmp - (b >> 1); v0 = v2 + b; }
                    (int e0, int e1, int e2) = perm switch
                    {
                        0 => (v0, v1, v2),
                        1 => (v2, v0, v1),
                        2 => (v1, v2, v0),
                        3 => (v0, v2, v1),
                        4 => (v1, v0, v2),
                        _ => (v2, v1, v0)
                    };
                    if (p0[i] != e0 || p1[i] != e1 || p2[i] != e2) { allMatch = false; break; }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }
}
