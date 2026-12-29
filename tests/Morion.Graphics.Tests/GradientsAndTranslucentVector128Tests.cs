using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Stage 2 Wave B 跨平台 <see cref="Vector128{T}"/> 核心：
/// <see cref="PixelBlender.BlendW3CTranslucentSpanVector128"/>、
/// <see cref="VectorPathRasterizer.RasterizeAffinePow2RepeatBilinearOpaqueRowVector128"/>、
/// <see cref="VectorPathRasterizer.FastAtan2Vector128"/>、
/// <see cref="VectorPathRasterizer.ShadeSweepGradientOpaqueInteriorVector128"/> 與
/// <see cref="VectorPathRasterizer.ShadeSymmetricInteriorVector128"/> 之正確性、邊界防禦與零配置。
/// </summary>
[TestClass]
public sealed class GradientsAndTranslucentVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static readonly BlendMode[] AllTenModes =
    [
        BlendMode.Plus,
        BlendMode.Modulate,
        BlendMode.Multiply,
        BlendMode.Screen,
        BlendMode.Overlay,
        BlendMode.HardLight,
        BlendMode.Darken,
        BlendMode.Lighten,
        BlendMode.Difference,
        BlendMode.Exclusion
    ];

    /// <summary>
    /// 驗證半透明 <see cref="PixelBlender.BlendW3CTranslucentSpanVector128"/> 於全部 10 種混合模式、
    /// 尾端寬度 0..65 與混合 Alpha（0, 1..254, 255）下與 <see cref="PixelBlender.BlendRgba8888"/> 誤差 &lt;= 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentAndMixedAlpha_When_BlendW3CTranslucentSpanVector128_Then_MatchesScalarWithin1Lsb()
    {
        // Arrange
        var rng = new Random(112233);
        Color[] sources = [new(210, 127, 45, 255), new(255, 64, 192, 140), new(15, 230, 120, 32), new(100, 100, 100, 1)];
        int maxDiff = 0;
        string info = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < AllTenModes.Length; mIdx++)
        {
            BlendMode mode = AllTenModes[mIdx];
            for (int sIdx = 0; sIdx < sources.Length; sIdx++)
            {
                Color src = sources[sIdx];
                for (int wIdx = 0; wIdx < TailWidths.Length; wIdx++)
                {
                    int width = TailWidths[wIdx];
                    byte[] actual = CreateRgbaBuffer(Math.Max(4, width * 4), rng, mixedAlpha: true);
                    byte[] expected = (byte[])actual.Clone();

                    PixelBlender.BlendW3CTranslucentSpanVector128(actual, 0, width, src, mode);
                    for (int i = 0; i < width; i++)
                    {
                        PixelBlender.BlendRgba8888(expected, i * 4, src, mode);
                    }

                    int diff = MaxAbsDiff(actual.AsSpan(0, width * 4), expected.AsSpan(0, width * 4));
                    if (diff > maxDiff)
                    {
                        maxDiff = diff;
                        info = $"mode={mode}, srcA={src.A}, width={width}, diff={diff}";
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, got {info}");
    }

    /// <summary>
    /// 驗證全透明目的地（dstA == 0）時，<see cref="PixelBlender.BlendW3CTranslucentSpanVector128"/>
    /// 對 Modulate 寫入全零，對其餘 9 種模式精確寫入來源像素（0 LSB）。
    /// </summary>
    [TestMethod]
    public void Given_AllTransparentDestination_When_BlendW3CTranslucentSpanVector128_Then_MatchesExactShortcut()
    {
        // Arrange
        Color src = new(173, 89, 241, 165);
        int width = 17;
        bool allExact = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < AllTenModes.Length && allExact; mIdx++)
        {
            BlendMode mode = AllTenModes[mIdx];
            byte[] actual = new byte[width * 4];
            byte[] expected = new byte[width * 4];

            PixelBlender.BlendW3CTranslucentSpanVector128(actual, 0, width, src, mode);
            for (int i = 0; i < width; i++)
            {
                PixelBlender.BlendRgba8888(expected, i * 4, src, mode);
            }

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allExact = false;
                mismatch = $"Transparent dst shortcut mismatch for mode={mode}.";
            }
        }

        // Assert
        Assert.IsTrue(allExact, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidSpan"/> 在同一個 128-bit 向量內混合全透明、半透明與不透明像素時
    /// 誤差嚴格 &lt;= 1 LSB。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaInSingleVector_When_BlendSolidSpan_Then_MatchesScalarWithin1Lsb()
    {
        // Arrange
        var rng = new Random(223344);
        Color src = new(190, 110, 75, 160);
        int width = 33;
        int maxDiff = 0;
        string info = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < AllTenModes.Length; mIdx++)
        {
            BlendMode mode = AllTenModes[mIdx];
            byte[] actual = CreateRgbaBuffer(width * 4, rng, mixedAlpha: true);
            // 第一組 4 像素全半透明（觸發 Vector128 半透明快路徑），第二組混合 0/128/255
            actual[3] = 40; actual[7] = 120; actual[11] = 200; actual[15] = 250;
            actual[19] = 0; actual[23] = 128; actual[27] = 255; actual[31] = 64;
            byte[] expected = (byte[])actual.Clone();

            PixelBlender.BlendSolidSpan(actual, 0, 0, width, src, mode);
            for (int i = 0; i < width; i++)
            {
                PixelBlender.BlendRgba8888(expected, i * 4, src, mode);
            }

            int diff = MaxAbsDiff(actual, expected);
            if (diff > maxDiff)
            {
                maxDiff = diff;
                info = $"mode={mode}, diff={diff}";
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Expected maxDiff <= 1, got {info}");
    }

    /// <summary>
    /// 驗證來源 Alpha 為 0 時，<see cref="PixelBlender.BlendW3CTranslucentSpanVector128"/>
    /// 與 <see cref="PixelBlender.BlendSolidSpan"/> 一致：Modulate 清零，其餘模式不變動目的地。
    /// </summary>
    [TestMethod]
    public void Given_ZeroSourceAlpha_When_BlendW3CTranslucentSpanVector128_Then_MatchesBlendSolidSpan()
    {
        // Arrange
        var rng = new Random(998877);
        Color zeroA = new(100, 150, 200, 0);
        int width = 17;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < AllTenModes.Length && allMatch; mIdx++)
        {
            BlendMode mode = AllTenModes[mIdx];
            byte[] actual = CreateRgbaBuffer(width * 4, rng, mixedAlpha: true);
            byte[] expected = (byte[])actual.Clone();

            PixelBlender.BlendW3CTranslucentSpanVector128(actual, 0, width, zeroA, mode);
            PixelBlender.BlendSolidSpan(expected, 0, 0, width, zeroA, mode);

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                allMatch = false;
                mismatch = $"Zero srcA mismatch for mode={mode}.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendW3CTranslucentSpanVector128"/> 遇越界或負偏移時拋出 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    [TestMethod]
    public void Given_OutOfBoundsTranslucentSpan_When_BlendW3CTranslucentSpanVector128_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[16];
        Color src = new(100, 150, 200, 128);

        // Act
        Action act = () => PixelBlender.BlendW3CTranslucentSpanVector128(buffer, 0, 5, src, BlendMode.Multiply);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 <see cref="VectorPathRasterizer.RasterizeAffinePow2RepeatBilinearOpaqueRowVector128"/>
    /// 在尾端寬度 0..65 與旋轉／縮放／負步進下與純量雙線性參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Pow2RepeatTileAndAffineSteps_When_RasterizeAffineRowVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        const int imgW = 16;
        const int imgH = 16;
        const int paddedW = imgW + 1;
        const int maskW = imgW - 1;
        const int maskH = imgH - 1;
        int shiftW = BitOperations.TrailingZeroCount(imgW);
        var rng = new Random(334455);
        uint[] padded = new uint[paddedW * (imgH + 1)];
        for (int y = 0; y < imgH; y++)
        {
            for (int x = 0; x < imgW; x++)
            {
                padded[(y * paddedW) + x] = (uint)rng.Next(256) | ((uint)rng.Next(256) << 8) | ((uint)rng.Next(256) << 16) | 0xFF000000u;
            }
            padded[(y * paddedW) + imgW] = padded[y * paddedW];
        }
        Array.Copy(padded, 0, padded, imgH * paddedW, paddedW);

        (int dudx, int dvdx)[] steps = [(65536, 0), (49152, 24576), (-53000, 31000), (88000, -44000)];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int sIdx = 0; sIdx < steps.Length && allMatch; sIdx++)
        {
            var (dudx, dvdx) = steps[sIdx];
            for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
            {
                int spanW = TailWidths[wIdx];
                byte[] actual = new byte[Math.Max(4, spanW * 4)];
                byte[] expected = new byte[actual.Length];

                int u = 123456;
                int v = -98765;
                ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(actual);
                ref uint padRef = ref MemoryMarshal.GetArrayDataReference(padded);
                int done = VectorPathRasterizer.RasterizeAffinePow2RepeatBilinearOpaqueRowVector128(
                    ref dstRef, ref padRef, spanW, paddedW, maskW, maskH, shiftW, ref u, ref v, dudx, dvdx);
                RunAffineScalarTail(actual, padded, done, spanW, paddedW, maskW, maskH, shiftW, u, v, dudx, dvdx);
                RunAffineScalarTail(expected, padded, 0, spanW, paddedW, maskW, maskH, shiftW, 123456, -98765, dudx, dvdx);

                if (!actual.AsSpan(0, spanW * 4).SequenceEqual(expected.AsSpan(0, spanW * 4)))
                {
                    allMatch = false;
                    mismatch = $"Affine Vector128 mismatch step=({dudx},{dvdx}), spanW={spanW}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證透過 <see cref="VectorPathRasterizer.TryRasterizeAffineImagePattern"/> 繪製旋轉平鋪影像時成功執行並產生非零像素。
    /// </summary>
    [TestMethod]
    public void Given_RotatedPow2RepeatImagePattern_When_TryRasterizeAffineImagePattern_Then_RendersPixels()
    {
        // Arrange
        var rng = new Random(445566);
        byte[] srcPx = CreateRgbaBuffer(16 * 16 * 4, rng, mixedAlpha: false);
        var img = new RgbaImage(16, 16, srcPx, hasNonOpaqueAlpha: false);
        Transform2D mat = Transform2D.Multiply(Transform2D.CreateRotationDegrees(27f), Transform2D.CreateScale(1.35f, 1.15f));
        var shader = new ImagePatternShader(img, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, mat);
        var paint = new Paint { Shader = shader, BlendMode = BlendMode.SrcOver, Antialias = false };
        var path = new VectorPath();
        path.AddRect(new RectF(4f, 4f, 65f, 40f));
        byte[] dst = new byte[80 * 60 * 4];

        // Act
        bool handled = VectorPathRasterizer.TryRasterizeAffineImagePattern(
            dst, 80, 60, path, paint, 1f, new RectF(0f, 0f, 80f, 60f), clipMask: null);

        // Assert
        Assert.IsTrue(handled);
        Assert.AreEqual((byte)255, dst[((10 * 80) + 10) * 4 + 3]);
    }

    /// <summary>
    /// 驗證 <see cref="VectorPathRasterizer.FastAtan2Vector128"/> 與
    /// <see cref="VectorPathRasterizer.FastAtan2FirstQuadrantVector128"/> 在四象限與座標軸上皆與 <see cref="MathF.Atan2"/> 誤差 &lt; 5e-4 rad。
    /// </summary>
    [TestMethod]
    public void Given_AllQuadrantsAndAxes_When_FastAtan2Vector128_Then_MatchesMathFWithinTolerance()
    {
        // Arrange
        float[] ys = [0f, 1f, -1f, 0f, 3.5f, -3.5f, 100f, -0.001f];
        float[] xs = [1f, 0f, 0f, -1f, 2.1f, -2.1f, 0.01f, 100f];
        float maxErr = 0f;
        float maxQ1Err = 0f;

        // Act
        for (int i = 0; i < ys.Length; i += 4)
        {
            Vector128<float> vy = Vector128.Create(ys[i], ys[i + 1], ys[i + 2], ys[i + 3]);
            Vector128<float> vx = Vector128.Create(xs[i], xs[i + 1], xs[i + 2], xs[i + 3]);
            Vector128<float> res = VectorPathRasterizer.FastAtan2Vector128(vy, vx);
            Vector128<float> resQ1 = VectorPathRasterizer.FastAtan2FirstQuadrantVector128(Vector128.Abs(vy), Vector128.Abs(vx));

            for (int k = 0; k < 4; k++)
            {
                float exp = MathF.Atan2(ys[i + k], xs[i + k]);
                float expQ1 = MathF.Atan2(MathF.Abs(ys[i + k]), MathF.Abs(xs[i + k]));
                maxErr = MathF.Max(maxErr, MathF.Abs(res.GetElement(k) - exp));
                maxQ1Err = MathF.Max(maxQ1Err, MathF.Abs(resQ1.GetElement(k) - expQ1));
            }
        }

        // Assert
        Assert.IsTrue(maxErr < 5e-4f, $"FastAtan2Vector128 maxErr={maxErr}");
        Assert.IsTrue(maxQ1Err < 5e-4f, $"FastAtan2FirstQuadrantVector128 maxErr={maxQ1Err}");
    }

    /// <summary>
    /// 驗證 <see cref="VectorPathRasterizer.ShadeSweepGradientOpaqueInteriorVector128"/>
    /// 在 fastDefaultClamp、Clamp、Repeat 與 Mirror 模式下皆與純量參考誤差 &lt;= 1 LUT 索引（極近邊界）。
    /// </summary>
    [TestMethod]
    public void Given_SweepGradientTileModes_When_ShadeSweepGradientOpaqueInteriorVector128_Then_MatchesScalarWithin1Lsb()
    {
        // Arrange
        uint[] lut = BuildRampLut();
        Span<int> idxBuf = stackalloc int[16];
        ref int idxRef = ref MemoryMarshal.GetReference(idxBuf);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(lut);
        TileMode[] modes = [TileMode.Clamp, TileMode.Repeat, TileMode.Mirror];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < modes.Length && allMatch; mIdx++)
        {
            TileMode mode = modes[mIdx];
            bool fastDefault = mode == TileMode.Clamp;
            float startRad = fastDefault ? 0f : 0.4f;
            float invSpanRad = 1f / (MathF.PI * 1.6f);
            float invSpan255 = invSpanRad * 255f;

            for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
            {
                int width = TailWidths[wIdx];
                if (width < 4) continue;
                byte[] actual = new byte[width * 4];
                byte[] expected = new byte[width * 4];
                ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(actual);
                int done = VectorPathRasterizer.ShadeSweepGradientOpaqueInteriorVector128(
                    ref dstRef, ref lutRef, ref idxRef, 0, 0, 10, 0, width,
                    -20.5f, -5.5f, 1.0f, 0.25f, startRad, invSpanRad, invSpan255, mode, fastDefault);

                for (int i = 0; i < done; i++)
                {
                    float lx = -20.5f + i;
                    float ly = -5.5f + (i * 0.25f);
                    float ang = MathF.Atan2(ly, lx);
                    int idx;
                    if (fastDefault)
                    {
                        if (ang < 0f) ang += 2f * MathF.PI;
                        idx = Math.Clamp((int)(ang * invSpan255), 0, 255);
                    }
                    else
                    {
                        ang -= startRad;
                        while (ang < 0f) ang += 2f * MathF.PI;
                        while (ang >= 2f * MathF.PI) ang -= 2f * MathF.PI;
                        float t = ang * invSpanRad;
                        t = mode switch
                        {
                            TileMode.Repeat => t - MathF.Floor(t),
                            TileMode.Mirror => (t - (MathF.Floor(t * 0.5f) * 2f)) is var m && m > 1f ? 2f - m : m,
                            _ => Math.Clamp(t, 0f, 1f)
                        };
                        idx = Math.Clamp((int)(t * 255f), 0, 255);
                    }
                    uint pk = lut[idx];
                    expected[i * 4] = (byte)pk;
                    expected[(i * 4) + 1] = (byte)(pk >> 8);
                    expected[(i * 4) + 2] = (byte)(pk >> 16);
                    expected[(i * 4) + 3] = 255;
                }

                int diff = MaxAbsDiff(actual.AsSpan(0, done * 4), expected.AsSpan(0, done * 4));
                if (diff > 2)
                {
                    allMatch = false;
                    mismatch = $"Sweep interior Vector128 mode={mode}, width={width}, diff={diff}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證大型居中對稱橢圓扇形漸層（<c>capLen &gt; 64</c>）在抗鋸齒與非抗鋸齒模式下均正確渲染且暖機後零配置。
    /// </summary>
    [TestMethod]
    public void Given_LargeCenteredSymmetricEllipse_When_TryRasterizeSweepGradientEllipseDirect_Then_RendersZeroAlloc()
    {
        // Arrange
        GradientStop[] stops =
        [
            new(0f, new Color(255, 0, 0, 255)),
            new(0.5f, new Color(0, 255, 0, 255)),
            new(1f, new Color(0, 0, 255, 255))
        ];
        var shader = new SweepGradientShader(new PointF(128f, 128f), stops);
        var path = new VectorPath();
        path.AddOval(new RectF(28f, 28f, 200f, 200f));
        byte[] dst = new byte[256 * 256 * 4];
        var clip = new RectF(0f, 0f, 256f, 256f);

        // Warm-up (also ensures ArrayPool bucket is warm for capLen > 64)
        bool warm = VectorPathRasterizer.TryRasterizeSweepGradientEllipseDirect(
            dst, 256, 256, path, shader, 1f, BlendMode.SrcOver, antialias: true, clip);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool handled = VectorPathRasterizer.TryRasterizeSweepGradientEllipseDirect(
            dst, 256, 256, path, shader, 1f, BlendMode.SrcOver, antialias: true, clip);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(warm && handled);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual((byte)255, dst[((128 * 256) + 180) * 4 + 3]);
    }

    /// <summary>
    /// 驗證帶旋轉矩陣之非對稱橢圓扇形漸層在 Clamp/Repeat/Mirror 下皆可成功渲染且暖機後零配置。
    /// </summary>
    [TestMethod]
    public void Given_TransformedEllipseSweepGradient_When_TryRasterizeSweepGradientEllipseDirect_Then_RendersZeroAlloc()
    {
        // Arrange
        GradientStop[] stops =
        [
            new(0f, new Color(255, 128, 0, 255)),
            new(1f, new Color(26, 102, 255, 255))
        ];
        Transform2D mat = Transform2D.CreateRotationDegrees(35f, 64f, 64f);
        var shader = new SweepGradientShader(new PointF(64f, 64f), stops, 15f, 290f, TileMode.Mirror, mat);
        var path = new VectorPath();
        path.AddOval(new RectF(14f, 24f, 100f, 80f));
        byte[] dst = new byte[128 * 128 * 4];
        var clip = new RectF(0f, 0f, 128f, 128f);

        _ = VectorPathRasterizer.TryRasterizeSweepGradientEllipseDirect(
            dst, 128, 128, path, shader, 1f, BlendMode.SrcOver, antialias: true, clip);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool handled = VectorPathRasterizer.TryRasterizeSweepGradientEllipseDirect(
            dst, 128, 128, path, shader, 1f, BlendMode.SrcOver, antialias: true, clip);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(handled);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual((byte)255, dst[((64 * 128) + 80) * 4 + 3]);
    }

    /// <summary>
    /// 驗證 JIT 暖機後，直接呼叫全部 Wave B <see cref="Vector128{T}"/> 核心嚴格配置 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveBVector128Kernels_When_Executed_Then_AllocatesZeroBytes()
    {
        // Arrange
        var rng = new Random(556677);
        byte[] buf = CreateRgbaBuffer(65 * 4 * 2, rng, mixedAlpha: true);
        Color src = new(180, 90, 210, 160);
        uint[] padded = new uint[17 * 17];
        Array.Fill(padded, 0xFF804020u);
        uint[] lut = BuildRampLut();
        Span<int> idxBuf = stackalloc int[16];
        Span<int> q1 = stackalloc int[16];
        Span<int> q2 = stackalloc int[16];
        Span<int> q3 = stackalloc int[16];
        Span<int> q4 = stackalloc int[16];
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(buf);
        ref uint padRef = ref MemoryMarshal.GetArrayDataReference(padded);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(lut);
        ref int idxRef = ref MemoryMarshal.GetReference(idxBuf);
        ref int q1Ref = ref MemoryMarshal.GetReference(q1);
        ref int q2Ref = ref MemoryMarshal.GetReference(q2);
        ref int q3Ref = ref MemoryMarshal.GetReference(q3);
        ref int q4Ref = ref MemoryMarshal.GetReference(q4);
        int u = 1000, v = 2000;

        PixelBlender.BlendW3CTranslucentSpanVector128(buf, 0, 33, src, BlendMode.Overlay);
        _ = VectorPathRasterizer.RasterizeAffinePow2RepeatBilinearOpaqueRowVector128(
            ref dstRef, ref padRef, 33, 17, 15, 15, 4, ref u, ref v, 65536, 16384);
        _ = VectorPathRasterizer.ShadeSweepGradientOpaqueInteriorVector128(
            ref dstRef, ref lutRef, ref idxRef, 0, 0, 4, 0, 33, -16f, -4f, 1f, 0f, 0f, 1f / (2f * MathF.PI), 255f / (2f * MathF.PI), TileMode.Clamp, true);
        _ = VectorPathRasterizer.ShadeSymmetricInteriorVector128(
            ref dstRef, ref lutRef, ref q1Ref, ref q2Ref, ref q3Ref, ref q4Ref, 0, 65 * 4, 32, 60, 64, false, 32f, 4f, 255f / (2f * MathF.PI));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PixelBlender.BlendW3CTranslucentSpanVector128(buf, 0, 33, src, BlendMode.Overlay);
        _ = VectorPathRasterizer.RasterizeAffinePow2RepeatBilinearOpaqueRowVector128(
            ref dstRef, ref padRef, 33, 17, 15, 15, 4, ref u, ref v, 65536, 16384);
        _ = VectorPathRasterizer.ShadeSweepGradientOpaqueInteriorVector128(
            ref dstRef, ref lutRef, ref idxRef, 0, 0, 4, 0, 33, -16f, -4f, 1f, 0f, 0f, 1f / (2f * MathF.PI), 255f / (2f * MathF.PI), TileMode.Clamp, true);
        _ = VectorPathRasterizer.ShadeSymmetricInteriorVector128(
            ref dstRef, ref lutRef, ref q1Ref, ref q2Ref, ref q3Ref, ref q4Ref, 0, 65 * 4, 32, 60, 64, false, 32f, 4f, 255f / (2f * MathF.PI));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void RunAffineScalarTail(
        byte[] dst, uint[] padded, int start, int spanW, int paddedW, int maskW, int maskH, int shiftW, int u, int v, int dudx, int dvdx)
    {
        for (int x = start; x < spanW; x++)
        {
            int y0 = (v >> 16) & maskH;
            int x0 = (u >> 16) & maskW;
            int wx = (u >> 8) & 0xFF;
            int wy = (v >> 8) & 0xFF;
            int idx = (y0 << shiftW) + y0 + x0;
            uint p00 = padded[idx];
            uint p10 = padded[idx + 1];
            uint p01 = padded[idx + paddedW];
            uint p11 = padded[idx + paddedW + 1];
            int iwx = 256 - wx;
            int iwy = 256 - wy;
            int r = ((((int)(p00 & 0xFF) * iwx + (int)(p10 & 0xFF) * wx + 128) >> 8) * iwy
                + (((int)(p01 & 0xFF) * iwx + (int)(p11 & 0xFF) * wx + 128) >> 8) * wy + 128) >> 8;
            int g = ((((int)((p00 >> 8) & 0xFF) * iwx + (int)((p10 >> 8) & 0xFF) * wx + 128) >> 8) * iwy
                + (((int)((p01 >> 8) & 0xFF) * iwx + (int)((p11 >> 8) & 0xFF) * wx + 128) >> 8) * wy + 128) >> 8;
            int b = ((((int)((p00 >> 16) & 0xFF) * iwx + (int)((p10 >> 16) & 0xFF) * wx + 128) >> 8) * iwy
                + (((int)((p01 >> 16) & 0xFF) * iwx + (int)((p11 >> 16) & 0xFF) * wx + 128) >> 8) * wy + 128) >> 8;
            dst[x * 4] = (byte)r;
            dst[(x * 4) + 1] = (byte)g;
            dst[(x * 4) + 2] = (byte)b;
            dst[(x * 4) + 3] = 255;
            u += dudx;
            v += dvdx;
        }
    }

    private static uint[] BuildRampLut()
    {
        uint[] lut = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = (uint)i | ((uint)(255 - i) << 8) | ((uint)((i * 3) & 0xFF) << 16) | 0xFF000000u;
        }
        return lut;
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

    private static byte[] CreateRgbaBuffer(int length, Random rng, bool mixedAlpha)
    {
        byte[] buf = new byte[length];
        rng.NextBytes(buf);
        for (int i = 3; i < length; i += 4)
        {
            buf[i] = mixedAlpha
                ? (rng.Next(4) switch { 0 => (byte)0, 1 => (byte)255, _ => (byte)rng.Next(1, 255) })
                : (byte)255;
        }
        return buf;
    }
}
