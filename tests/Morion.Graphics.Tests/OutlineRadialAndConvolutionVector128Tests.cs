using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 TrueType 輪廓點縮放、RadialGradient 內跨距著色與 3×3 整數卷積（Cross5 / 一般核）之跨平台 Vector128 路徑
/// 在所有尾端長度、原地重疊、混合 Alpha、極端值與邊界防禦下與純量參考一致且維持零配置。
/// </summary>
[TestClass]
public sealed class OutlineRadialAndConvolutionVector128Tests
{
    private static readonly int[] TailLengths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 ScaleOutlinePoints 在所有尾端長度（0..65）下與純量仿射變換結果一致（FMA 與非 FMA 誤差皆小於等於 1e-4f）。
    /// </summary>
    [TestMethod]
    public void Given_AllTailLengths_When_ScaleOutlinePoints_Then_MatchesScalarWithinTolerance()
    {
        // Arrange
        var rng = new Random(10001);
        const float scale = 0.046875f;
        const float offX = 12.5f;
        const float offY = 48.25f;
        bool ok = true;
        int failedLen = -1;

        // Act
        foreach (int len in TailLengths)
        {
            PointF[] src = new PointF[len];
            PointF[] actual = new PointF[len];
            for (int i = 0; i < len; i++)
                src[i] = new PointF((float)((rng.NextDouble() * 2048.0) - 512.0), (float)((rng.NextDouble() * 2048.0) - 512.0));

            TrueTypeGlyphOutlineDecoder.ScaleOutlinePoints(src, actual, scale, offX, offY);
            for (int i = 0; i < len; i++)
            {
                float ex = offX + (src[i].X * scale);
                float ey = offY + (src[i].Y * -scale);
                if (MathF.Abs(actual[i].X - ex) > 1e-4f || MathF.Abs(actual[i].Y - ey) > 1e-4f)
                {
                    ok = false;
                    failedLen = len;
                    break;
                }
            }
            if (!ok) break;
        }

        // Assert
        Assert.IsTrue(ok, $"ScaleOutlinePoints mismatch at len={failedLen}");
    }

    /// <summary>
    /// 測試 ScaleOutlinePoints 原地縮放（src == dst）與 NaN/±Inf 極端浮點數傳播符合純量語意。
    /// </summary>
    [TestMethod]
    public void Given_InPlacePointsWithNanAndInf_When_ScaleOutlinePoints_Then_MatchesScalarSemantics()
    {
        // Arrange
        PointF[] pts =
        [
            new(float.NaN, 10f),
            new(float.PositiveInfinity, float.NegativeInfinity),
            new(-123.5f, 456.25f),
            new(0f, -0f),
            new(1024f, -512f),
        ];
        const float scale = 0.25f, offX = 3f, offY = -7f;
        PointF[] expected = new PointF[pts.Length];
        for (int i = 0; i < pts.Length; i++)
            expected[i] = new PointF(offX + (pts[i].X * scale), offY + (pts[i].Y * -scale));

        // Act
        TrueTypeGlyphOutlineDecoder.ScaleOutlinePoints(pts, pts, scale, offX, offY);

        // Assert
        bool allMatch = true;
        for (int i = 0; i < pts.Length; i++)
        {
            bool xOk = float.IsNaN(expected[i].X) ? float.IsNaN(pts[i].X) : pts[i].X == expected[i].X;
            bool yOk = float.IsNaN(expected[i].Y) ? float.IsNaN(pts[i].Y) : pts[i].Y == expected[i].Y;
            if (!xOk || !yOk) { allMatch = false; break; }
        }
        Assert.IsTrue(allMatch);
    }

    /// <summary>
    /// 測試 ScaleOutlinePoints 在目標長度小於來源時拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_ShortDestinationSpan_When_ScaleOutlinePoints_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        PointF[] src = [new(1f, 2f), new(3f, 4f)];
        PointF[] dst = new PointF[1];

        // Act
        Action act = () => TrueTypeGlyphOutlineDecoder.ScaleOutlinePoints(src, dst, 1f, 0f, 0f);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 BlendRadialInteriorSpanVector128ForTest 在所有尾端長度、不透明與半透明 LUT 及同向量混合目標 Alpha 下與純量結果相差不超過 1 LSB。
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Given_AllTailLengthsAndMixedDstAlpha_When_BlendRadialInteriorSpanVector128_Then_MatchesScalarWithinOneLsb(
        bool allOpaqueLut)
    {
        // Arrange
        CreateRadialLut(allOpaqueLut, out Color[] lut, out uint[] packed);
        var rng = new Random(20002 + (allOpaqueLut ? 1 : 0));
        int maxDiff = 0;

        // Act
        foreach (int len in TailLengths)
        {
            byte[] dstVec = new byte[len * 4];
            byte[] dstSc = new byte[len * 4];
            for (int i = 0; i < len; i++)
            {
                dstVec[i * 4] = (byte)rng.Next(256);
                dstVec[(i * 4) + 1] = (byte)rng.Next(256);
                dstVec[(i * 4) + 2] = (byte)rng.Next(256);
                dstVec[(i * 4) + 3] = (i % 5 == 0) ? (byte)128 : ((i % 7 == 0) ? (byte)0 : (byte)255);
            }
            dstVec.AsSpan().CopyTo(dstSc);

            SoftwareGraphicsRasterizer.BlendRadialInteriorSpanVector128ForTest(
                dstVec, packed, lut, 0, 0, len, ry2: 9.25f, gradCx: len * 0.4f, invGradR255: 255f / MathF.Max(1f, len * 0.7f), allOpaqueLut);
            BlendRadialSpanScalar(
                dstSc, packed, lut, 0, 0, len, ry2: 9.25f, gradCx: len * 0.4f, invGradR255: 255f / MathF.Max(1f, len * 0.7f), allOpaqueLut);

            for (int i = 0; i < dstVec.Length; i++)
            {
                int diff = Math.Abs(dstVec[i] - dstSc[i]);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"Radial Vector128 max LSB diff={maxDiff}, allOpaqueLut={allOpaqueLut}");
    }

    /// <summary>
    /// 測試 RadialGradient Vector128 路徑遇見 NaN、負 ry2 或 invGradR255 == 0 時安全退回純量路徑不發生越界或例外。
    /// </summary>
    [TestMethod]
    [DataRow(float.NaN, 5f, 1f)]
    [DataRow(-1f, 5f, 1f)]
    [DataRow(4f, float.PositiveInfinity, 1f)]
    [DataRow(4f, 5f, 0f)]
    public void Given_NonFiniteOrZeroScaleParameters_When_BlendRadialInteriorSpanVector128_Then_FallsBackSafely(
        float ry2, float gradCx, float invGradR255)
    {
        // Arrange
        CreateRadialLut(allOpaque: false, out Color[] lut, out uint[] packed);
        byte[] dst = new byte[16 * 4];
        Array.Fill(dst, (byte)200);

        // Act
        SoftwareGraphicsRasterizer.BlendRadialInteriorSpanVector128ForTest(
            dst, packed, lut, 0, 0, 16, ry2, gradCx, invGradR255, allOpaqueLut: false);

        // Assert
        Assert.AreEqual(64, dst.Length);
    }

    /// <summary>
    /// 測試 BlendRadialInteriorSpanVector128ForTest 在目標緩衝區或 LUT 不足時拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_ShortBufferOrLut_When_BlendRadialInteriorSpanVector128_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        CreateRadialLut(allOpaque: true, out Color[] lut, out uint[] packed);
        byte[] shortDst = new byte[12];

        // Act
        Action act = () => SoftwareGraphicsRasterizer.BlendRadialInteriorSpanVector128ForTest(
            shortDst, packed, lut, 0, 0, 4, 1f, 1f, 1f, allOpaqueLut: true);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 Cross5 3×3 卷積（負鄰居 Sharpen 與正鄰居權重）在所有尾端寬度及 convolveAlpha 切換下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(5, -1, false)]
    [DataRow(5, -1, true)]
    [DataRow(1, 2, false)]
    [DataRow(1, 2, true)]
    public void Given_Cross5KernelAndAllTailWidths_When_ConvolvingVector128_Then_MatchesScalarBitExact(
        int centerW, int neighborW, bool convolveAlpha)
    {
        // Arrange
        float[] kernel = [0, neighborW, 0, neighborW, centerW, neighborW, 0, neighborW, 0];
        var offset = new PointI(1, 1);
        var rng = new Random(30003 + centerW + (convolveAlpha ? 10 : 0));
        int[] widths = [1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in widths)
        {
            const int h = 5;
            byte[] src = new byte[w * h * 4];
            rng.NextBytes(src);
            for (int i = 3; i < src.Length; i += 4)
                src[i] = (i % 20 == 3) ? (byte)128 : ((i % 28 == 3) ? (byte)0 : (byte)255);

            byte[] actual = new byte[src.Length];
            byte[] expected = new byte[src.Length];
            bool aActual = ImageFilter.ProcessSimd3x3Cross5RowVector128ForTest(
                src, actual, w, h, 2, kernel, 1f, offset, TileMode.Clamp, convolveAlpha, (short)centerW, (short)neighborW);
            bool aExpected = Convolve3x3RowScalar(
                src, expected, w, h, 2, kernel, 1f, offset, TileMode.Clamp, convolveAlpha);

            if (!actual.AsSpan().SequenceEqual(expected) || aActual != aExpected)
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"Cross5 Vector128 mismatch at w={failedW}, center={centerW}, neighbor={neighborW}, convolveAlpha={convolveAlpha}");
    }

    /// <summary>
    /// 測試一般 3×3 整數卷積（含極端權重飽和 -30600..+30600 夾取與混合 Alpha）在所有尾端寬度下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_General3x3KernelWithSaturation_When_ConvolvingVector128_Then_MatchesScalarBitExact(bool convolveAlpha)
    {
        // Arrange
        float[] kernel = [-15, -10, -15, -10, 40, -10, -10, -5, -5]; // absSum = 120 (max legal domain)
        var offset = new PointI(1, 1);
        var rng = new Random(40004 + (convolveAlpha ? 1 : 0));
        int[] widths = [1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in widths)
        {
            const int h = 5;
            byte[] src = new byte[w * h * 4];
            for (int i = 0; i < src.Length; i++)
                src[i] = (i % 7 < 3) ? (byte)255 : ((i % 7 < 5) ? (byte)0 : (byte)rng.Next(256));

            byte[] actual = new byte[src.Length];
            byte[] expected = new byte[src.Length];
            bool aActual = ImageFilter.ProcessSimd3x3GeneralRowVector128ForTest(
                src, actual, w, h, 2, kernel, 1f, offset, TileMode.Clamp, convolveAlpha);
            bool aExpected = Convolve3x3RowScalar(
                src, expected, w, h, 2, kernel, 1f, offset, TileMode.Clamp, convolveAlpha);

            if (!actual.AsSpan().SequenceEqual(expected) || aActual != aExpected)
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"General 3x3 Vector128 mismatch at w={failedW}, convolveAlpha={convolveAlpha}");
    }

    /// <summary>
    /// 測試卷積測試入口在無效列索引或過短緩衝區時立即拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_OutOfRangeRowIndex_When_CallingConvolutionVector128_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buf = new byte[16 * 5 * 4];
        float[] kernel = [0, -1, 0, -1, 5, -1, 0, -1, 0];

        // Act
        Action act = () => ImageFilter.ProcessSimd3x3Cross5RowVector128ForTest(
            buf, buf, 16, 5, 5, kernel, 1f, new PointI(1, 1), TileMode.Clamp, false, 5, -1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，連續呼叫輪廓縮放、放射狀漸層與 3×3 卷積之 Vector128 核心必須保持 0 位元組託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveBKernels_When_ExecutingOn65Pixels_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 65, h = 5;
        PointF[] pts = new PointF[w];
        PointF[] ptsOut = new PointF[w];
        CreateRadialLut(allOpaque: false, out Color[] lut, out uint[] packed);
        byte[] img = new byte[w * h * 4];
        byte[] dst = new byte[w * h * 4];
        new Random(50005).NextBytes(img);
        float[] crossKernel = [0, -1, 0, -1, 5, -1, 0, -1, 0];
        var offset = new PointI(1, 1);

        TrueTypeGlyphOutlineDecoder.ScaleOutlinePoints(pts, ptsOut, 0.5f, 1f, 2f);
        SoftwareGraphicsRasterizer.BlendRadialInteriorSpanVector128ForTest(dst, packed, lut, 0, 0, w, 4f, 32f, 2f, false);
        ImageFilter.ProcessSimd3x3Cross5RowVector128ForTest(img, dst, w, h, 2, crossKernel, 1f, offset, TileMode.Clamp, false, 5, -1);
        ImageFilter.ProcessSimd3x3GeneralRowVector128ForTest(img, dst, w, h, 2, crossKernel, 1f, offset, TileMode.Clamp, true);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        TrueTypeGlyphOutlineDecoder.ScaleOutlinePoints(pts, ptsOut, 0.5f, 1f, 2f);
        SoftwareGraphicsRasterizer.BlendRadialInteriorSpanVector128ForTest(dst, packed, lut, 0, 0, w, 4f, 32f, 2f, false);
        ImageFilter.ProcessSimd3x3Cross5RowVector128ForTest(img, dst, w, h, 2, crossKernel, 1f, offset, TileMode.Clamp, false, 5, -1);
        ImageFilter.ProcessSimd3x3GeneralRowVector128ForTest(img, dst, w, h, 2, crossKernel, 1f, offset, TileMode.Clamp, true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void CreateRadialLut(bool allOpaque, out Color[] lut, out uint[] packed)
    {
        lut = new Color[256];
        packed = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            byte a = allOpaque ? (byte)255 : (byte)((i * 3) & 0xFF);
            var c = new Color((byte)i, (byte)(255 - i), (byte)((i * 5) & 0xFF), a);
            lut[i] = c;
            packed[i] = c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
        }
    }

    private static void BlendRadialSpanScalar(
        byte[] buffer, uint[] packed, Color[] lut, int rowByte, int pxStart, int pxEnd,
        float ry2, float gradCx, float invGradR255, bool allOpaqueLut)
    {
        for (int px = pxStart; px < pxEnd; px++)
        {
            float rx = (px + 0.5f) - gradCx;
            int li = Math.Clamp((int)((MathF.Sqrt((rx * rx) + ry2) * invGradR255) + 0.5f), 0, 255);
            int di = rowByte + (px << 2);
            if (allOpaqueLut)
            {
                MemoryMarshal.Write(buffer.AsSpan(di, 4), in packed[li]);
            }
            else
            {
                Color s = lut[li];
                if (s.A == 0) continue;
                if (s.A == 255)
                {
                    MemoryMarshal.Write(buffer.AsSpan(di, 4), in packed[li]);
                    continue;
                }
                byte dr = buffer[di], dg = buffer[di + 1], db = buffer[di + 2], da = buffer[di + 3];
                if (da == 255)
                {
                    int inv = 255 - s.A;
                    int rr = (s.R * s.A) + (dr * inv) + 128;
                    int gg = (s.G * s.A) + (dg * inv) + 128;
                    int bb = (s.B * s.A) + (db * inv) + 128;
                    buffer[di] = (byte)((rr + (rr >> 8)) >> 8);
                    buffer[di + 1] = (byte)((gg + (gg >> 8)) >> 8);
                    buffer[di + 2] = (byte)((bb + (bb >> 8)) >> 8);
                    buffer[di + 3] = 255;
                }
                else if (da == 0)
                {
                    MemoryMarshal.Write(buffer.AsSpan(di, 4), in packed[li]);
                }
                else
                {
                    float sa = s.A / 255f, df = da / 255f;
                    float outA = sa + (df * (1f - sa));
                    float invOut = 1f / outA;
                    buffer[di] = (byte)Math.Clamp((int)MathF.Round(((s.R * sa) + (dr * df * (1f - sa))) * invOut), 0, 255);
                    buffer[di + 1] = (byte)Math.Clamp((int)MathF.Round(((s.G * sa) + (dg * df * (1f - sa))) * invOut), 0, 255);
                    buffer[di + 2] = (byte)Math.Clamp((int)MathF.Round(((s.B * sa) + (db * df * (1f - sa))) * invOut), 0, 255);
                    buffer[di + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
                }
            }
        }
    }

    private static bool Convolve3x3RowScalar(
        byte[] s, byte[] dst, int w, int h, int y,
        float[] kernel, float gain, PointI offset, TileMode tile, bool convolveAlpha)
    {
        bool hasAlpha = false;
        for (int x = 0; x < w; x++)
        {
            if (x < offset.X || x >= w - (2 - offset.X) || y < offset.Y || y + (2 - offset.Y) >= h)
            {
                ConvolveBoundaryPixelScalar(s, dst, w, h, x, y, kernel, gain, offset, convolveAlpha);
            }
            else
            {
                int sr = 0, sg = 0, sb = 0, sa = 0;
                for (int ky = 0; ky < 3; ky++)
                {
                    for (int kx = 0; kx < 3; kx++)
                    {
                        int iw = (int)MathF.Round(kernel[(ky * 3) + kx] * gain);
                        if (iw == 0) continue;
                        int sy = y + ky - offset.Y;
                        int sx = x + kx - offset.X;
                        int si = ((sy * w) + sx) << 2;
                        sr += s[si] * iw;
                        sg += s[si + 1] * iw;
                        sb += s[si + 2] * iw;
                        if (convolveAlpha) sa += s[si + 3] * iw;
                    }
                }
                int di = ((y * w) + x) << 2;
                dst[di] = (byte)Math.Clamp(sr, 0, 255);
                dst[di + 1] = (byte)Math.Clamp(sg, 0, 255);
                dst[di + 2] = (byte)Math.Clamp(sb, 0, 255);
                dst[di + 3] = convolveAlpha ? (byte)Math.Clamp(sa, 0, 255) : s[di + 3];
            }

            if (convolveAlpha && dst[(((y * w) + x) << 2) + 3] < 255)
                hasAlpha = true;
        }
        return hasAlpha;
    }

    private static void ConvolveBoundaryPixelScalar(
        byte[] s, byte[] dst, int w, int h, int x, int y,
        float[] kernel, float gain, PointI offset, bool convolveAlpha)
    {
        float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
        for (int ky = 0; ky < 3; ky++)
        {
            int sy = Math.Clamp(y + ky - offset.Y, 0, h - 1);
            for (int kx = 0; kx < 3; kx++)
            {
                int sx = Math.Clamp(x + kx - offset.X, 0, w - 1);
                int si = ((sy * w) + sx) << 2;
                float wk = kernel[(ky * 3) + kx];
                sr += s[si] * wk;
                sg += s[si + 1] * wk;
                sb += s[si + 2] * wk;
                if (convolveAlpha) sa += s[si + 3] * wk;
            }
        }
        int di = ((y * w) + x) << 2;
        dst[di] = (byte)Math.Clamp(sr * gain, 0f, 255f);
        dst[di + 1] = (byte)Math.Clamp(sg * gain, 0f, 255f);
        dst[di + 2] = (byte)Math.Clamp(sb * gain, 0f, 255f);
        dst[di + 3] = convolveAlpha ? (byte)Math.Clamp(sa * gain, 0f, 255f) : s[di + 3];
    }
}
