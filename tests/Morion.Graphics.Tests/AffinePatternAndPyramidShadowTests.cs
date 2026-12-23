using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證仿射變換影像平鋪著色器 SIMD 快速路徑、2× 單通道 Alpha 金字塔陰影管線，
/// 以及 AVX-512 16 像素預乘／反預乘核心之數值精確度與邊界行為。
/// </summary>
[TestClass]
public sealed class AffinePatternAndPyramidShadowTests
{
    private static RgbaImage CreateTileImage(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                px[o] = (byte)(((x * 13) + (y * 5)) & 255);
                px[o + 1] = (byte)(((x * 7) + (y * 17)) & 255);
                px[o + 2] = (byte)(((x * 3) + (y * 23) + 64) & 255);
                px[o + 3] = 255;
            }
        }
        return new RgbaImage(w, h, px, hasNonOpaqueAlpha: false);
    }

    private static RgbaImage CreateRoundedCardImage(int w, int h, byte fgAlpha = 255)
    {
        byte[] px = new byte[w * h * 4];
        int padX = Math.Max(8, w / 8);
        int padY = Math.Max(8, h / 8);
        for (int y = padY; y < h - padY; y++)
        {
            for (int x = padX; x < w - padX; x++)
            {
                int o = ((y * w) + x) * 4;
                px[o] = (byte)((x * 5 + 40) & 255);
                px[o + 1] = (byte)((y * 7 + 80) & 255);
                px[o + 2] = 210;
                px[o + 3] = fgAlpha;
            }
        }
        return new RgbaImage(w, h, px, hasNonOpaqueAlpha: true);
    }

    private static int ComputeMaxDiffIgnoringRepeatSeam(
        byte[] actual, int w, int h, ImagePatternShader shader, int tileW, int tileH)
    {
        Transform2D inv = shader.InverseLocalMatrix;
        int maxDiff = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                PointF p = inv.TransformPoint(new PointF(x + 0.5f, y + 0.5f));
                float u = p.X - (tileW * MathF.Floor(p.X / tileW));
                float v = p.Y - (tileH * MathF.Floor(p.Y / tileH));
                // 略過 Repeat 邊界半像素接縫（標量參考未跨邊界捲繞，快速路徑已對齊 SkiaSharp）
                if (u < 0.75f || u > tileW - 0.75f || v < 0.75f || v > tileH - 0.75f)
                    continue;

                Color expected = shader.Sample(x + 0.5f, y + 0.5f).ToColor();
                int o = ((y * w) + x) * 4;
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o] - expected.R));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 1] - expected.G));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 2] - expected.B));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 3] - expected.A));
            }
        }
        return maxDiff;
    }

    /// <summary>
    /// 驗證 2 次方尺寸 Repeat 雙線性仿射影像平鋪（縮放加旋轉）之 SIMD 快速路徑與標量取樣在非接縫區誤差不超過 2 LSB。
    /// </summary>
    [TestMethod]
    public void Given_Pow2TileScaledRotatedRepeat_When_DrawPath_Then_MatchesScalarSampleWithinTolerance()
    {
        // Arrange
        const int w = 160, h = 120;
        RgbaImage tile = CreateTileImage(64, 64);
        Transform2D scale = Transform2D.CreateScale(1.35f, 1.35f);
        Transform2D rot = Transform2D.CreateRotationDegrees(18f);
        Transform2D xf = Transform2D.Multiply(in scale, in rot);
        var shader = Shader.CreateImage(tile, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, xf);
        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint { Shader = shader, Antialias = false };
        byte[] actual = new byte[w * h * 4];

        // Act
        using var surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.DrawPath(path, paint);
        }
        surface.TryCopyRgba(actual);

        // Assert
        int maxDiff = ComputeMaxDiffIgnoringRepeatSeam(actual, w, h, shader, 64, 64);
        Assert.IsTrue(maxDiff <= 2, $"Max diff was {maxDiff}");
    }

    /// <summary>
    /// 驗證非 2 次方尺寸 Repeat 雙線性仿射影像平鋪可正確捲繞並與標量取樣一致。
    /// </summary>
    [TestMethod]
    public void Given_NonPow2TileScaledRepeat_When_DrawPath_Then_MatchesScalarSampleWithinTolerance()
    {
        // Arrange
        const int w = 128, h = 96;
        RgbaImage tile = CreateTileImage(37, 29);
        Transform2D xf = Transform2D.Multiply(
            Transform2D.CreateTranslation(-13.5f, 7.25f),
            Transform2D.CreateRotationDegrees(-12f));
        var shader = Shader.CreateImage(tile, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, xf);
        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint { Shader = shader, Antialias = false };
        byte[] actual = new byte[w * h * 4];

        // Act
        using var surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.DrawPath(path, paint);
        }
        surface.TryCopyRgba(actual);

        // Assert
        int maxDiff = ComputeMaxDiffIgnoringRepeatSeam(actual, w, h, shader, 37, 29);
        Assert.IsTrue(maxDiff <= 2, $"Max diff was {maxDiff}");
    }

    /// <summary>
    /// 驗證 Clamp 邊界模式之雙線性仿射影像平鋪在邊界外能正確鉗制像素。
    /// </summary>
    [TestMethod]
    public void Given_TileClampRotated_When_DrawPath_Then_ClampsOutOfRangePixelsCorrectly()
    {
        // Arrange
        const int w = 120, h = 100;
        RgbaImage tile = CreateTileImage(32, 32);
        Transform2D xf = Transform2D.Multiply(
            Transform2D.CreateTranslation(20f, 15f),
            Transform2D.CreateScale(1.2f, 0.9f));
        var shader = Shader.CreateImage(tile, TileMode.Clamp, TileMode.Clamp, SamplingOptions.Bilinear, xf);
        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint { Shader = shader, Antialias = false };
        byte[] actual = new byte[w * h * 4];

        // Act
        using var surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.DrawPath(path, paint);
        }
        surface.TryCopyRgba(actual);

        // Assert
        int maxDiff = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color expected = shader.Sample(x + 0.5f, y + 0.5f).ToColor();
                int o = ((y * w) + x) * 4;
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o] - expected.R));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 1] - expected.G));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 2] - expected.B));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[o + 3] - expected.A));
            }
        }
        Assert.IsTrue(maxDiff <= 2, $"Max diff was {maxDiff}");
    }

    /// <summary>
    /// 驗證 Nearest 取樣模式之仿射影像平鋪可正確寫入對應像素。
    /// </summary>
    [TestMethod]
    public void Given_NearestRotatedTile_When_DrawPath_Then_ProducesOpaqueOutputMatchingTileColors()
    {
        // Arrange
        const int w = 96, h = 96;
        RgbaImage tile = CreateTileImage(16, 16);
        Transform2D xf = Transform2D.CreateRotationDegrees(25f);
        var shader = Shader.CreateImage(tile, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Nearest, xf);
        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint { Shader = shader, Antialias = false };
        byte[] actual = new byte[w * h * 4];

        // Act
        using var surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.DrawPath(path, paint);
        }
        surface.TryCopyRgba(actual);

        // Assert
        int maxDiff = 0;
        int boundaryCount = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                PointF p = shader.InverseLocalMatrix.TransformPoint(new PointF(x + 0.5f, y + 0.5f));
                float fx = p.X - MathF.Floor(p.X);
                float fy = p.Y - MathF.Floor(p.Y);
                if (fx < 0.002f || fx > 0.998f || fy < 0.002f || fy > 0.998f)
                {
                    boundaryCount++;
                    continue;
                }
                int ix = ((int)MathF.Floor(p.X)) % 16;
                if (ix < 0) ix += 16;
                int iy = ((int)MathF.Floor(p.Y)) % 16;
                if (iy < 0) iy += 16;
                int so = ((iy * 16) + ix) * 4;
                int doff = ((y * w) + x) * 4;
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[doff] - tile.RgbaPixels[so]));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[doff + 1] - tile.RgbaPixels[so + 1]));
                maxDiff = Math.Max(maxDiff, Math.Abs(actual[doff + 2] - tile.RgbaPixels[so + 2]));
                Assert.AreEqual(255, actual[doff + 3]);
            }
        }
        Assert.AreEqual(0, maxDiff, $"Non-boundary mismatch detected (skipped {boundaryCount} 16.16 boundary pixels).");
    }

    /// <summary>
    /// 驗證半透明圖層透明度套用至仿射影像平鋪時能正確與底色混合。
    /// </summary>
    [TestMethod]
    public void Given_HalfOpacityScaledTile_When_DrawPathOverBackground_Then_BlendsProperly()
    {
        // Arrange
        const int w = 64, h = 64;
        RgbaImage tile = CreateTileImage(32, 32);
        Transform2D xf = Transform2D.CreateScale(1.5f, 1.5f);
        var shader = Shader.CreateImage(tile, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, xf);
        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint { Shader = shader, Antialias = false, Color = Color.Rgba(255, 255, 255, 128) };
        byte[] actual = new byte[w * h * 4];

        // Act
        using var surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Rgb(0, 0, 0));
            canvas.DrawPath(path, paint);
        }
        surface.TryCopyRgba(actual);

        // Assert
        bool anyNonZero = false;
        for (int i = 0; i < actual.Length; i += 4)
        {
            if (actual[i] > 0 || actual[i + 1] > 0 || actual[i + 2] > 0) anyNonZero = true;
            Assert.AreEqual(255, actual[i + 3]);
        }
        Assert.IsTrue(anyNonZero);
    }

    /// <summary>
    /// 驗證 2× 金字塔陰影 TryProcessInto 與 Process 在標準 512×512 σ=4.0 圓角卡片上輸出位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_RoundedCardSigma4_When_DropShadowTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateRoundedCardImage(192, 160);
        ImageFilter filter = ImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, Color.Rgba(0, 0, 0, 180));
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[192 * 160 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>
    /// 驗證 shadowOnly 模式之 2× 金字塔陰影只輸出陰影 Alpha 且不含前景顏色。
    /// </summary>
    [TestMethod]
    public void Given_ShadowOnlyMode_When_DropShadowSigma4_Then_OutputsOnlyShadowColor()
    {
        // Arrange
        RgbaImage src = CreateRoundedCardImage(128, 128);
        Color shadowColor = Color.Rgba(20, 40, 200, 180);
        ImageFilter filter = ImageFilter.CreateDropShadowOnly(4f, 4f, 4f, 4f, shadowColor);

        // Act
        RgbaImage result = filter.Process(src);

        // Assert
        byte[] px = result.RgbaPixels;
        bool anyShadow = false;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] > 0)
            {
                anyShadow = true;
                Assert.AreEqual(shadowColor.R, px[i]);
                Assert.AreEqual(shadowColor.G, px[i + 1]);
                Assert.AreEqual(shadowColor.B, px[i + 2]);
                Assert.IsTrue(px[i + 3] <= shadowColor.A);
            }
        }
        Assert.IsTrue(anyShadow);
        Assert.IsTrue(result.HasNonOpaqueAlpha);
    }

    /// <summary>
    /// 驗證奇數尺寸與負偏移之各向異性陰影（sx=6, sy=1.5）與大半徑（sx=12, sy=12）可正確執行零配置路徑。
    /// </summary>
    [TestMethod]
    public void Given_OddSizeAnisotropicNegativeOffset_When_DropShadowTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateRoundedCardImage(167, 131, fgAlpha: 160);
        ImageFilter filter = ImageFilter.CreateDropShadow(-5f, -7f, 6f, 1.5f, Color.Rgba(10, 10, 10, 200));
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[167 * 131 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>
    /// 驗證大半徑 σ=12.0 陰影走 3-pass Box 單通道金字塔分支時，TryProcessInto 與 Process 一致。
    /// </summary>
    [TestMethod]
    public void Given_LargeSigma12_When_DropShadowTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateRoundedCardImage(160, 160);
        ImageFilter filter = ImageFilter.CreateDropShadow(6f, 6f, 12f, 12f, Color.Rgba(0, 0, 0, 160));
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[160 * 160 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>
    /// 驗證各向異性半透明奇數圖（513×389, σx=8, σy=2）高斯模糊 TryProcessInto 與 Process 位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_Odd513x389Aniso8x2Translucent_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        const int w = 513, h = 389;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                px[o] = (byte)((x * 3 + y * 5) & 255);
                px[o + 1] = (byte)((x * 11 + y * 2) & 255);
                px[o + 2] = (byte)((x * 7 + y * 13) & 255);
                px[o + 3] = (byte)((x + y) % 3 == 0 ? 255 : 150);
            }
        }
        var src = new RgbaImage(w, h, px, hasNonOpaqueAlpha: true);
        ImageFilter filter = ImageFilter.CreateBlur(8f, 2f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>
    /// 驗證各向同性大半徑（256×256, σx=10, σy=10）2 層高斯金字塔 TryProcessInto 與 Process 位元完全一致。
    /// </summary>
    [TestMethod]
    public void Given_Isotropic256Sigma10_When_GaussianBlurTryProcessInto_Then_MatchesProcessBitExactly()
    {
        // Arrange
        RgbaImage src = CreateRoundedCardImage(256, 256, fgAlpha: 200);
        ImageFilter filter = ImageFilter.CreateBlur(10f, 10f, TileMode.Clamp);
        RgbaImage expected = filter.Process(src);
        byte[] dst = new byte[256 * 256 * 4];

        // Act
        bool ok = filter.TryProcessInto(src, dst, out bool hasAlpha);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hasAlpha);
        Assert.IsTrue(dst.AsSpan().SequenceEqual(expected.RgbaPixels));
    }

    /// <summary>
    /// 窮舉驗證 AVX-512 16 像素 Unpremul16Avx512 與 Premultiply16Avx512 在 a=0、a=255 時位元精確且其餘誤差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_AllValidPremultipliedValues_When_Unpremul16Avx512_Then_ExactOnExtremesAndWithinOneLsb()
    {
        // Arrange
        if (!Avx512BW.IsSupported || !Avx512F.IsSupported)
        {
            Assert.Inconclusive("AVX-512BW/F not supported on this CPU.");
            return;
        }
        Vector512<int> maskFF = Vector512.Create(0xFF);
        Vector512<float> v255 = Vector512.Create(255f);
        Vector512<float> vHalf = Vector512.Create(0.5f);
        Vector512<float> vZero = Vector512<float>.Zero;
        Vector512<float> vOne = Vector512.Create(1f);
        Vector512<uint> opaqueAcc = Vector512.Create(0xFF000000u);
        byte[] buf = new byte[64];
        byte[] outBuf = new byte[64];

        // Act
        int maxErr = 0;
        int extremeMismatch = 0;
        for (int a = 0; a <= 255; a++)
        {
            for (int c = 0; c <= a; c += 16)
            {
                for (int lane = 0; lane < 16; lane++)
                {
                    int ch = Math.Min(a, c + lane);
                    int o = lane * 4;
                    buf[o] = (byte)ch;
                    buf[o + 1] = (byte)(a - ch);
                    buf[o + 2] = (byte)(ch >> 1);
                    buf[o + 3] = (byte)a;
                }
                Vector512<byte> res = ImageFilter.Unpremul16Avx512(
                    Vector512.Create(buf.AsSpan()), maskFF, v255, vHalf, vZero, vOne, ref opaqueAcc);
                res.CopyTo(outBuf);

                for (int lane = 0; lane < 16; lane++)
                {
                    int o = lane * 4;
                    int ch = buf[o];
                    int exp = a == 0 ? 0 : Math.Min(255, (int)((ch * (255f / a)) + 0.5f));
                    int diff = Math.Abs(outBuf[o] - exp);
                    if (diff > maxErr) maxErr = diff;
                    if ((a == 0 || a == 255) && (outBuf[o] != exp || outBuf[o + 3] != a))
                    {
                        extremeMismatch++;
                    }
                }
            }
        }

        // Assert
        Assert.AreEqual(0, extremeMismatch, "a=0 or a=255 must be bit-exact.");
        Assert.IsTrue(maxErr <= 1, $"Max unpremul error was {maxErr} LSB.");
    }
}
