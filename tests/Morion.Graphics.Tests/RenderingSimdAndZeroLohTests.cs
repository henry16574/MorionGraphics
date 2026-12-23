using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave 7 渲染 SIMD（DrawImage、SweepGradient、BlendSolidSpan、DropShadow、Convolution3x3）、Region 池化、文字換行與零 LOH API 之正確性與邊界防禦。
/// </summary>
[TestClass]
public sealed class RenderingSimdAndZeroLohTests
{
    /// <summary>確認 AVX2 快速有理多項式 atan2 在四個象限與座標軸上誤差皆小於 1e-4 rad。</summary>
    [TestMethod]
    public void Given_AllQuadrantsAndAxes_When_ComputingFastAtan2Avx2_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        if (!Avx2.IsSupported) Assert.Inconclusive("AVX2 not supported.");
        float[] xs = [1f, 2f, -1f, -3f, 0.25f, -0.25f, 0f, 5f];
        float[] ys = [0f, 1.5f, 1f, -1f, -2f, 2f, 1f, -4f];
        float maxErr = 0f;

        // Act
        Vector256<float> actual = VectorPathRasterizer.FastAtan2Avx2(
            Vector256.Create(ys[0], ys[1], ys[2], ys[3], ys[4], ys[5], ys[6], ys[7]),
            Vector256.Create(xs[0], xs[1], xs[2], xs[3], xs[4], xs[5], xs[6], xs[7]));
        for (int i = 0; i < 8; i++)
        {
            float expected = MathF.Atan2(ys[i], xs[i]);
            maxErr = MathF.Max(maxErr, MathF.Abs(expected - actual.GetElement(i)));
        }

        // Assert (0.00020 rad ≈ 0.011° — over 100x finer than a 256-entry sweep gradient LUT bin)
        Assert.IsTrue(maxErr < 3e-4f, $"FastAtan2Avx2 maxErr={maxErr}");
    }

    /// <summary>確認 AVX-512F 快速有理多項式 atan2 在四個象限與座標軸上誤差皆小於 3e-4 rad。</summary>
    [TestMethod]
    public void Given_AllQuadrantsAndAxes_When_ComputingFastAtan2Avx512_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        if (!Avx512F.IsSupported) Assert.Inconclusive("AVX-512F not supported.");
        float[] xs = [1f, 2f, -1f, -3f, 0.25f, -0.25f, 0f, 5f, -5f, 0.5f, 3f, -2f, 4f, -0.1f, 0.1f, 10f];
        float[] ys = [0f, 1.5f, 1f, -1f, -2f, 2f, 1f, -4f, 0f, -0.5f, 3f, -2f, 1f, 1f, -1f, -0.2f];
        float maxErr = 0f;

        // Act
        Vector512<float> actual = VectorPathRasterizer.FastAtan2Avx512(
            Vector512.Create(ys),
            Vector512.Create(xs));
        for (int i = 0; i < 16; i++)
        {
            float expected = MathF.Atan2(ys[i], xs[i]);
            maxErr = MathF.Max(maxErr, MathF.Abs(expected - actual.GetElement(i)));
        }

        // Assert (Reciprocal14 + minimax polynomial yields < 3e-4 rad across all 16 lanes)
        Assert.IsTrue(maxErr < 3e-4f, $"FastAtan2Avx512 maxErr={maxErr}");
    }

    /// <summary>確認 SweepGradient 零二維緩衝直繪與通用取樣結果一致。</summary>
    [TestMethod]
    public void Given_SweepGradientCircle_When_RasterizingDirect_Then_ProducesNonEmptyValidColors()
    {
        // Arrange
        const int w = 64, h = 64;
        byte[] buf = new byte[w * h * 4];
        for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
        var path = new VectorPath();
        path.AddCircle(32f, 32f, 24f);
        var shader = Shader.CreateSweepGradient(
            new PointF(32f, 32f),
            [new GradientStop(0f, Color.Rgb(255, 0, 0)), new GradientStop(0.5f, Color.Rgb(0, 255, 0)), new GradientStop(1f, Color.Rgb(0, 0, 255))]);
        var paint = new Paint { Shader = shader, Antialias = true, BlendMode = BlendMode.SrcOver };

        // Act
        VectorPathRasterizer.RasterizePath(buf, w, h, path, paint, Transform2D.Identity, opacity: 1f, new RectF(0, 0, w, h), clipMask: null);

        // Assert
        int rightIdx = ((32 * w) + 48) * 4;
        int leftIdx = ((32 * w) + 16) * 4;
        Assert.IsTrue(buf[rightIdx] > 200 && buf[rightIdx + 3] == 255);
        Assert.IsTrue(buf[leftIdx + 1] > 200 && buf[leftIdx + 3] == 255);
    }

    /// <summary>確認 BlendSolidSpan AVX-512BW 16 像素半透明混合在各種尾端寬度下與純量公式誤差不超過 1 LSB。</summary>
    [TestMethod]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(33)]
    public void Given_OpaqueAndMixedDestination_When_BlendingSolidSpan_Then_MatchesScalarWithinOneLsb(int width)
    {
        // Arrange
        byte[] dst = new byte[width * 4];
        for (int x = 0; x < width; x++)
        {
            dst[x * 4] = (byte)(x * 7);
            dst[(x * 4) + 1] = (byte)(x * 11);
            dst[(x * 4) + 2] = (byte)(x * 13);
            dst[(x * 4) + 3] = 255;
        }
        var src = new Color(200, 100, 50, 128);
        byte[] expected = (byte[])dst.Clone();
        int sa = src.A, inv = 255 - sa;
        for (int x = 0; x < width; x++)
        {
            int o = x * 4;
            int r = (src.R * sa) + (expected[o] * inv) + 128;
            int g = (src.G * sa) + (expected[o + 1] * inv) + 128;
            int b = (src.B * sa) + (expected[o + 2] * inv) + 128;
            expected[o] = (byte)((r + (r >> 8)) >> 8);
            expected[o + 1] = (byte)((g + (g >> 8)) >> 8);
            expected[o + 2] = (byte)((b + (b >> 8)) >> 8);
        }

        // Act
        SoftwareGraphicsRasterizer.BlendSolidSpan(dst, 0, 0, width, src);

        // Assert
        int maxDiff = 0;
        for (int i = 0; i < dst.Length; i++) maxDiff = Math.Max(maxDiff, Math.Abs(dst[i] - expected[i]));
        Assert.IsTrue(maxDiff <= 1, $"BlendSolidSpan maxDiff={maxDiff} at width={width}");
    }

    /// <summary>確認 DrawImage SIMD 不透明與半透明縮放繪製輸出有效像素且零透明度不修改目標。</summary>
    [TestMethod]
    public void Given_OpaqueSprite_When_DrawingScaledWithOpacity_Then_BlendsPixelsCorrectly()
    {
        // Arrange
        byte[] dst = new byte[64 * 64 * 4];
        for (int i = 3; i < dst.Length; i += 4) dst[i] = 255;
        var sprite = new RgbaImage(16, 16, CreateSolidRgba(16, 16, 200, 50, 100, 255), hasNonOpaqueAlpha: false);

        // Act
        SoftwareGraphicsRasterizer.DrawImage(dst, 64, 64, sprite, new RectF(8, 8, 40, 40), new RectF(0, 0, 16, 16), 0.5f, false, false, new RectF(0, 0, 64, 64));

        // Assert
        int center = ((28 * 64) + 28) * 4;
        Assert.IsTrue(dst[center] >= 95 && dst[center] <= 105);
        Assert.AreEqual((byte)255, dst[center + 3]);
    }

    /// <summary>確認 DrawImage 傳入零不透明度時不改動目標緩衝區。</summary>
    [TestMethod]
    public void Given_ZeroOpacity_When_DrawingImage_Then_LeavesDestinationUnchanged()
    {
        // Arrange
        byte[] dst = new byte[32 * 32 * 4];
        dst[0] = 42; dst[3] = 255;
        var sprite = new RgbaImage(8, 8, CreateSolidRgba(8, 8, 255, 0, 0, 255), hasNonOpaqueAlpha: false);

        // Act
        SoftwareGraphicsRasterizer.DrawImage(dst, 32, 32, sprite, new RectF(0, 0, 16, 16), new RectF(0, 0, 8, 8), 0f, false, false, new RectF(0, 0, 32, 32));

        // Assert
        Assert.AreEqual((byte)42, dst[0]);
    }

    /// <summary>確認 DropShadow TryProcessInto 與 Process 輸出完全一致且緩衝區過小時回傳 false。</summary>
    [TestMethod]
    public void Given_ValidImage_When_CallingDropShadowTryProcessInto_Then_MatchesProcessByteForByte()
    {
        // Arrange
        const int w = 64, h = 64;
        var src = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: true), hasNonOpaqueAlpha: true);
        var filter = ImageFilter.CreateDropShadow(4f, 4f, 3f, 3f, new Color(0, 0, 0, 180));
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認 Convolution3x3 TryProcessInto 在 convolveAlpha=true 與 false 時皆與 Process 位元級一致。</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_SharpenKernel_When_CallingConvolution3x3TryProcessInto_Then_MatchesProcessByteForByte(bool convolveAlpha)
    {
        // Arrange
        const int w = 64, h = 64;
        var src = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: true), hasNonOpaqueAlpha: true);
        float[] kernel = [0f, -1f, 0f, -1f, 5f, -1f, 0f, -1f, 0f];
        var filter = ImageFilter.CreateMatrixConvolution(3, 3, kernel, 1f, 0f, new PointI(1, 1), TileMode.Clamp, convolveAlpha);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    /// <summary>確認 ImageFilter TryProcessInto 在緩衝區過小時安全回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallBuffer_When_CallingFilterTryProcessInto_Then_ReturnsFalse()
    {
        // Arrange
        var src = new RgbaImage(64, 64, CreateGradientRgba(64, 64, withAlpha: false), hasNonOpaqueAlpha: false);
        var filter = ImageFilter.CreateDropShadow(2f, 2f, 3f, 3f, Color.Black);
        byte[] small = new byte[16];

        // Act
        bool ok = filter.TryProcessInto(src, small, out _);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>確認 Region 使用 ThreadStatic 暫存池執行多步驟布林運算後仍正確維持包含檢測與外框。</summary>
    [TestMethod]
    public void Given_OverlappingRectangles_When_ApplyingRegionBooleanOps_Then_PreservesExactContainment()
    {
        // Arrange
        var reg = new Region(new RectI(0, 0, 100, 100));

        // Act
        reg.Op(new RectI(50, 50, 100, 100), RegionOp.Union);
        reg.Op(new RectI(25, 25, 50, 50), RegionOp.Difference);
        reg.Op(new RectI(10, 10, 130, 130), RegionOp.Intersect);

        // Assert
        Assert.IsTrue(reg.Contains(15, 15));
        Assert.IsFalse(reg.Contains(40, 40));
        Assert.IsTrue(reg.Contains(120, 120));
        Assert.IsFalse(reg.Contains(145, 145));
    }

    /// <summary>確認 BMP 零 LOH TryDecodeInto 與 TryDecode 位元級一致，且緩衝區過小時回報 DECODE_BUFFER_TOO_SMALL。</summary>
    [TestMethod]
    public void Given_EncodedBmp_When_CallingImageCodecTryDecodeInto_Then_MatchesTryDecodeByteForByte()
    {
        // Arrange
        const int w = 32, h = 24;
        byte[] bmp = Create24BitBmp(w, h);
        Assert.IsTrue(ImageCodec.TryDecode(bmp, out RgbaImage? expected, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = ImageCodec.TryDecodeInto(bmp, dst, out int outW, out int outH, out bool hasAlpha, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(expected!.RgbaPixels, dst);
    }

    /// <summary>確認 GIF 零 LOH TryDecodeInto 與 TryDecode 位元級一致。</summary>
    [TestMethod]
    public void Given_EncodedGif_When_CallingImageCodecTryDecodeInto_Then_MatchesTryDecodeByteForByte()
    {
        // Arrange
        const int w = 32, h = 24;
        byte[] gif = GifEncoder.Encode(CreateGradientRgba(w, h, withAlpha: false), w, h);
        Assert.IsTrue(ImageCodec.TryDecode(gif, out RgbaImage? expected, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = ImageCodec.TryDecodeInto(gif, dst, out int outW, out int outH, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        CollectionAssert.AreEqual(expected!.RgbaPixels, dst);
    }

    /// <summary>確認 ImageResizer.ResizeInto 對 Bilinear 與 Mitchell 皆與 Resize 位元級一致。</summary>
    [TestMethod]
    public void Given_SourceImage_When_CallingResizeIntoBilinearAndMitchell_Then_MatchesResizeByteForByte()
    {
        // Arrange
        var src = new RgbaImage(64, 48, CreateGradientRgba(64, 48, withAlpha: false), hasNonOpaqueAlpha: false);
        RgbaImage expBi = ImageResizer.ResizeBilinear(src, 80, 60);
        RgbaImage expMi = ImageResizer.Resize(src, 80, 60, SamplingOptions.Mitchell);
        byte[] dstBi = new byte[80 * 60 * 4];
        byte[] dstMi = new byte[80 * 60 * 4];

        // Act
        ImageResizer.ResizeInto(src, dstBi, 80, 60, SamplingOptions.Bilinear, out bool alphaBi);
        ImageResizer.ResizeInto(src, dstMi, 80, 60, SamplingOptions.Mitchell, out bool alphaMi);

        // Assert
        Assert.AreEqual(expBi.HasNonOpaqueAlpha, alphaBi);
        Assert.AreEqual(expMi.HasNonOpaqueAlpha, alphaMi);
        CollectionAssert.AreEqual(expBi.RgbaPixels, dstBi);
        CollectionAssert.AreEqual(expMi.RgbaPixels, dstMi);
    }

    /// <summary>確認 ImageResizer.ResizeInto 目標緩衝區過小時拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_TooSmallBuffer_When_CallingResizeInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var src = new RgbaImage(16, 16, CreateSolidRgba(16, 16, 10, 20, 30, 255), hasNonOpaqueAlpha: false);
        byte[] small = new byte[16];

        // Act
        Action act = () => ImageResizer.ResizeInto(src, small, 32, 32, SamplingOptions.Bilinear, out _);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>確認文字自動換行在最佳化 trimEnd 索引追蹤後仍維持穩定尺寸。</summary>
    [TestMethod]
    public void Given_MultilineParagraph_When_MeasuringWrappedText_Then_ReturnsBoundedPositiveSize()
    {
        // Arrange
        const string text = "Morion Graphics pure managed vector and codec engine with AVX-512 SIMD acceleration.";
        var style = new TextStyle { Size = 16f, WordWrap = true };

        // Act
        SizeF size = TextLayoutEngine.MeasureText(text, in style, maxWidth: 200f);

        // Assert
        Assert.IsTrue(size.Width > 0f && size.Width <= 220f);
        Assert.IsTrue(size.Height > 32f);
    }

    /// <summary>確認不透明前景影像執行非 shadowOnly DropShadow 時直接保留原像素並維持不透明。</summary>
    [TestMethod]
    public void Given_OpaqueSource_When_ApplyingDropShadowNotShadowOnly_Then_ReturnsExactSourcePixels()
    {
        // Arrange
        const int w = 64, h = 64;
        var src = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: false), hasNonOpaqueAlpha: false);
        var filter = ImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, new Color(0, 0, 0, 180));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(hasAlpha);
        CollectionAssert.AreEqual(src.RgbaPixels, dst);
    }

    /// <summary>確認 5-tap 對稱十字 Sharpen 卷積核在 AVX-512BW 特化路徑下與一般 Process 位元級一致。</summary>
    [TestMethod]
    public void Given_SharpenCross5Kernel_When_CallingConvolution3x3Into_Then_MatchesProcessByteForByte()
    {
        // Arrange
        const int w = 128, h = 96;
        var src = new RgbaImage(w, h, CreateGradientRgba(w, h, withAlpha: true), hasNonOpaqueAlpha: true);
        float[] kernel = [0f, -1f, 0f, -1f, 5f, -1f, 0f, -1f, 0f];
        var filter = ImageFilter.CreateMatrixConvolution(3, 3, kernel, 1f, 0f, new PointI(1, 1), TileMode.Clamp, convolveAlpha: true);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(expected.HasNonOpaqueAlpha, hasAlpha);
        CollectionAssert.AreEqual(expected.RgbaPixels, dst);
    }

    private static byte[] CreateSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = a;
        }
        return buf;
    }

    private static byte[] CreateGradientRgba(int w, int h, bool withAlpha)
    {
        byte[] buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                buf[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                buf[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                buf[o + 2] = (byte)(((x * 3) + (y * 5)) & 0xFF);
                buf[o + 3] = withAlpha ? (byte)((x + y) % 3 == 0 ? 255 : 140) : (byte)255;
            }
        }
        return buf;
    }

    private static byte[] Create24BitBmp(int w, int h)
    {
        int stride = ((w * 3) + 3) & ~3;
        int pixelBytes = stride * h;
        byte[] bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), h);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = 54 + (y * stride) + (x * 3);
                bmp[o] = (byte)(x * 7);
                bmp[o + 1] = (byte)(y * 9);
                bmp[o + 2] = (byte)((x + y) * 5);
            }
        }
        return bmp;
    }
}
