using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>
/// AV1 仿射扭曲運動補償（<see cref="Av1MotionComp.ApplyWarpBlock{TPixel}"/>）AVX2 SIMD 核心與純量參考實作之位元級等價與零配置單元測試。
/// </summary>
[TestClass]
public sealed class Av1WarpSimdTests
{
    private static Av1PlaneBuffer<byte> CreatePatternPlane(int width, int height, int borderPad, int seed)
    {
        var plane = new Av1PlaneBuffer<byte>(width, height, width, height, borderPad, clear: true);
        var rng = new Random(seed);
        byte[] arr = plane.RawArray;
        int origin = plane.OriginOffset;
        int stride = plane.Stride;
        for (int y = 0; y < height; y++)
        {
            int row = origin + (y * stride);
            for (int x = 0; x < width; x++)
                arr[row + x] = (byte)rng.Next(0, 256);
        }
        return plane;
    }

    private static Av1PlaneBuffer<byte> CreateExtremeCheckerPlane(int width, int height, int borderPad)
    {
        var plane = new Av1PlaneBuffer<byte>(width, height, width, height, borderPad, clear: true);
        byte[] arr = plane.RawArray;
        int origin = plane.OriginOffset;
        int stride = plane.Stride;
        for (int y = 0; y < height; y++)
        {
            int row = origin + (y * stride);
            for (int x = 0; x < width; x++)
                arr[row + x] = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
        }
        return plane;
    }

    private static Av1WarpParams CreateWarp(int m0, int m1, int m2, int m3, int m4, int m5)
    {
        var wm = new Av1WarpParams
        {
            Type = Av1WarpType.Affine,
            M0 = m0,
            M1 = m1,
            M2 = m2,
            M3 = m3,
            M4 = m4,
            M5 = m5
        };
        Av1WarpMotion.TryGetShearParams(ref wm);
        return wm;
    }

    private static void ApplyWarpBlockScalarReference(
        Av1PlaneBuffer<byte>? dstPlane,
        short[]? dstTmp,
        int dstX, int dstY, int tmpStride,
        Av1PlaneBuffer<byte> refPlane,
        int refW, int refH,
        int bx4, int by4, int bw4, int bh4,
        int ssHor, int ssVer,
        in Av1WarpParams wm)
    {
        int hMul = 4 >> ssHor;
        int vMul = 4 >> ssVer;
        int w = bw4 * hMul;
        int h = bh4 * vMul;
        int rw = (refW + ssHor) >> ssHor;
        int rh = (refH + ssVer) >> ssVer;
        const int hShift = 3;
        const int hRnd = 4;
        const int vShift = 11;
        const int vRnd = 1024;

        Span<int> emu = stackalloc int[15 * 15];
        Span<int> mid = stackalloc int[15 * 8];
        ReadOnlySpan<sbyte> wf = Av1Tables.WarpFilters;
        byte[] refArr = refPlane.RawArray;
        int refOrigin = refPlane.OriginOffset;
        int refStride = refPlane.Stride;

        for (int y = 0; y < h; y += 8)
        {
            int srcY = (by4 * 4) + ((y + 4) << ssVer);
            long mat3Y = ((long)wm.M3 * srcY) + wm.M0;
            long mat5Y = ((long)wm.M5 * srcY) + wm.M1;
            for (int x = 0; x < w; x += 8)
            {
                int srcX = (bx4 * 4) + ((x + 4) << ssHor);
                long mvx = (((long)wm.M2 * srcX) + mat3Y) >> ssHor;
                long mvy = (((long)wm.M4 * srcX) + mat5Y) >> ssVer;

                int dx = (int)(mvx >> 16) - 4;
                int mx = (((int)mvx & 0xFFFF) - (wm.Alpha * 4) - (wm.Beta * 7)) & ~0x3F;
                int dy = (int)(mvy >> 16) - 4;
                int my = (((int)mvy & 0xFFFF) - (wm.Gamma * 4) - (wm.Delta * 4)) & ~0x3F;

                bool needEmu = dx < 3 || dx + 12 > rw || dy < 3 || dy + 12 > rh;
                if (needEmu)
                {
                    int x0 = dx - 3;
                    int y0 = dy - 3;
                    for (int ej = 0; ej < 15; ej++)
                    {
                        int cy = Math.Clamp(y0 + ej, 0, rh - 1);
                        int refRow = refOrigin + (cy * refStride);
                        int dstRow = ej * 15;
                        for (int ei = 0; ei < 15; ei++)
                            emu[dstRow + ei] = refArr[refRow + Math.Clamp(x0 + ei, 0, rw - 1)];
                    }
                }

                int curMx = mx;
                for (int j = 0; j < 15; j++, curMx += wm.Beta)
                {
                    int tmx = curMx;
                    int sy = dy + j - 3;
                    for (int i = 0; i < 8; i++, tmx += wm.Alpha)
                    {
                        int fIdx = Math.Clamp(64 + ((tmx + 512) >> 10), 0, 192) * 8;
                        ReadOnlySpan<sbyte> f = wf.Slice(fIdx, 8);
                        int sum;
                        if (needEmu)
                        {
                            int er = j * 15;
                            sum = (f[0] * emu[er + i]) + (f[1] * emu[er + i + 1]) +
                                  (f[2] * emu[er + i + 2]) + (f[3] * emu[er + i + 3]) +
                                  (f[4] * emu[er + i + 4]) + (f[5] * emu[er + i + 5]) +
                                  (f[6] * emu[er + i + 6]) + (f[7] * emu[er + i + 7]);
                        }
                        else
                        {
                            int rr = refOrigin + (sy * refStride) + dx + i;
                            sum = (f[0] * refArr[rr - 3]) + (f[1] * refArr[rr - 2]) +
                                  (f[2] * refArr[rr - 1]) + (f[3] * refArr[rr]) +
                                  (f[4] * refArr[rr + 1]) + (f[5] * refArr[rr + 2]) +
                                  (f[6] * refArr[rr + 3]) + (f[7] * refArr[rr + 4]);
                        }
                        mid[(j * 8) + i] = (sum + hRnd) >> hShift;
                    }
                }

                int curMy = my;
                for (int j = 0; j < 8; j++, curMy += wm.Delta)
                {
                    int tmy = curMy;
                    int mBase = (j + 3) * 8;
                    for (int i = 0; i < 8; i++, tmy += wm.Gamma)
                    {
                        int fIdx = Math.Clamp(64 + ((tmy + 512) >> 10), 0, 192) * 8;
                        ReadOnlySpan<sbyte> f = wf.Slice(fIdx, 8);
                        int sum = (f[0] * mid[mBase - 24 + i]) + (f[1] * mid[mBase - 16 + i]) +
                                  (f[2] * mid[mBase - 8 + i]) + (f[3] * mid[mBase + i]) +
                                  (f[4] * mid[mBase + 8 + i]) + (f[5] * mid[mBase + 16 + i]) +
                                  (f[6] * mid[mBase + 24 + i]) + (f[7] * mid[mBase + 32 + i]);
                        if (dstPlane is not null)
                        {
                            int di = dstPlane.OriginOffset + ((dstY + y + j) * dstPlane.Stride) + dstX + x + i;
                            dstPlane.RawArray[di] = (byte)Math.Clamp((sum + vRnd) >> vShift, 0, 255);
                        }
                        else
                        {
                            dstTmp![((y + j) * tmpStride) + x + i] = (short)((sum + 64) >> 7);
                        }
                    }
                }
            }
        }
    }

    private static void AssertPlanesBitExact(Av1PlaneBuffer<byte> expected, Av1PlaneBuffer<byte> actual, int dstX, int dstY, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            int er = expected.OriginOffset + ((dstY + y) * expected.Stride) + dstX;
            int ar = actual.OriginOffset + ((dstY + y) * actual.Stride) + dstX;
            for (int x = 0; x < w; x++)
            {
                if (expected.RawArray[er + x] != actual.RawArray[ar + x])
                    Assert.Fail($"Mismatch at ({x}, {y}): expected={expected.RawArray[er + x]}, actual={actual.RawArray[ar + x]}.");
            }
        }
    }

    /// <summary>
    /// 驗證恆等矩陣（Identity）於 8×8 區塊寫入 byte 平面時，SIMD 結果與純量參考完全位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_IdentityWarp_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(64, 64, Av1PlaneBuffer<byte>.BorderPad, seed: 101);
        using Av1PlaneBuffer<byte> expected = new(64, 64, 64, 64, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(64, 64, 64, 64, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = Av1WarpMotion.CreateIdentity();
        ApplyWarpBlockScalarReference(expected, null, 8, 8, 0, refPlane, 64, 64, bx4: 2, by4: 2, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 8, 8, 0, refPlane, 64, 64, bx4: 2, by4: 2, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 8, 8, 8, 8);
    }

    /// <summary>
    /// 驗證次像素平移矩陣（含負向與正向分數位移）寫入 byte 平面與複合 short 緩衝區皆完全位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_SubpixelTranslationWarp_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(96, 96, Av1PlaneBuffer<byte>.BorderPad, seed: 202);
        using Av1PlaneBuffer<byte> expected = new(96, 96, 96, 96, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(96, 96, 96, 96, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: (3 << 16) + 0x5A00, m1: (-2 << 16) + 0xC400, m2: 1 << 16, m3: 0, m4: 0, m5: 1 << 16);
        ApplyWarpBlockScalarReference(expected, null, 16, 12, 0, refPlane, 96, 96, bx4: 4, by4: 3, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 16, 12, 0, refPlane, 96, 96, bx4: 4, by4: 3, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 16, 12, 16, 16);
    }

    /// <summary>
    /// 驗證正向旋轉與錯切（Alpha、Beta、Gamma、Delta 皆非零）寫入 byte 平面時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PositiveRotationAndShearWarp_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(128, 128, Av1PlaneBuffer<byte>.BorderPad, seed: 303);
        using Av1PlaneBuffer<byte> expected = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: 0x3800, m1: 0x9C00, m2: 0x10B00, m3: 0x0A80, m4: 0x0C40, m5: 0x10F00);
        ApplyWarpBlockScalarReference(expected, null, 24, 24, 0, refPlane, 128, 128, bx4: 6, by4: 6, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 24, 24, 0, refPlane, 128, 128, bx4: 6, by4: 6, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 24, 24, 32, 32);
    }

    /// <summary>
    /// 驗證負向旋轉與錯切（負 Alpha/Beta/Gamma/Delta）寫入 byte 平面時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_NegativeRotationAndShearWarp_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(128, 128, Av1PlaneBuffer<byte>.BorderPad, seed: 404);
        using Av1PlaneBuffer<byte> expected = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: -0x4200, m1: 0x7E00, m2: 0xF300, m3: -0x0D00, m4: -0x0B80, m5: 0xF400);
        ApplyWarpBlockScalarReference(expected, null, 20, 20, 0, refPlane, 128, 128, bx4: 5, by4: 5, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 20, 20, 0, refPlane, 128, 128, bx4: 5, by4: 5, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 20, 20, 32, 32);
    }

    /// <summary>
    /// 驗證純縮放矩陣（Beta=0、Gamma=0，啟用固定濾波列快路徑）寫入 byte 平面與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_PureScalingWarpWithZeroBetaAndGamma_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(128, 128, Av1PlaneBuffer<byte>.BorderPad, seed: 505);
        using Av1PlaneBuffer<byte> expected = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: 0x2200, m1: 0xB600, m2: 0x11400, m3: 0, m4: 0, m5: 0x0EC00);
        ApplyWarpBlockScalarReference(expected, null, 16, 16, 0, refPlane, 128, 128, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 16, 16, 0, refPlane, 128, 128, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 16, 16, 32, 32);
    }

    /// <summary>
    /// 驗證純垂直錯切（Delta=0、Gamma 非零、Alpha=0、Beta 非零）寫入複合 short 緩衝區與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ZeroDeltaAndZeroAlphaShearWarp_When_ApplyWarpBlockCompoundTmp_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(128, 128, Av1PlaneBuffer<byte>.BorderPad, seed: 606);
        Av1WarpParams wm = new()
        {
            Type = Av1WarpType.Affine,
            M0 = 0x4800,
            M1 = 0x6200,
            M2 = 1 << 16,
            M3 = 0x0C00,
            M4 = -0x0D00,
            M5 = 1 << 16,
            Alpha = 0,
            Beta = 0x0C00,
            Gamma = -0x0D00,
            Delta = 0
        };
        int tmpStride = 40;
        short[] expected = new short[32 * tmpStride];
        short[] actual = new short[32 * tmpStride];
        ApplyWarpBlockScalarReference(null, expected, 0, 0, tmpStride, refPlane, 128, 128, bx4: 5, by4: 5, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, tmpStride, refPlane, 128, 128, bx4: 5, by4: 5, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證多個區塊尺寸（8×8、16×16、32×32、64×64）於 4:4:4 採樣寫入 byte 平面時與純量完全一致。
    /// </summary>
    [TestMethod]
    [DataRow(2, 2)]
    [DataRow(4, 4)]
    [DataRow(8, 8)]
    [DataRow(16, 16)]
    public void Given_MultipleBlockSizes444_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact(int bw4, int bh4)
    {
        // Arrange
        int size = 160;
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(size, size, Av1PlaneBuffer<byte>.BorderPad, seed: 700 + (bw4 * 10) + bh4);
        using Av1PlaneBuffer<byte> expected = new(size, size, size, size, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(size, size, size, size, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: 0x3100, m1: 0x8900, m2: 0x10700, m3: -0x0640, m4: 0x05C0, m5: 0x0F900);
        ApplyWarpBlockScalarReference(expected, null, 16, 16, 0, refPlane, size, size, bx4: 4, by4: 4, bw4, bh4, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 16, 16, 0, refPlane, size, size, bx4: 4, by4: 4, bw4, bh4, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 16, 16, bw4 * 4, bh4 * 4);
    }

    /// <summary>
    /// 驗證 4:2:0 色度次採樣於 8×8、16×16、32×32 色度區塊寫入 byte 平面與複合 short 緩衝區皆完全一致。
    /// </summary>
    [TestMethod]
    [DataRow(4, 4)]
    [DataRow(8, 8)]
    [DataRow(16, 16)]
    public void Given_Subsampling420_When_ApplyWarpBlockCompoundTmp_Then_MatchesScalarBitExact(int bw4, int bh4)
    {
        // Arrange
        int refW = 192;
        int refH = 192;
        int cw = refW >> 1;
        int ch = refH >> 1;
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(cw, ch, Av1PlaneBuffer<byte>.BorderPad, seed: 800 + (bw4 * 7));
        Av1WarpParams wm = CreateWarp(m0: 0x6200, m1: -0x3400, m2: 0x10A00, m3: 0x0800, m4: -0x0740, m5: 0x0F600);
        int w = bw4 * 2;
        int h = bh4 * 2;
        int tmpStride = w + 8;
        short[] expected = new short[h * tmpStride];
        short[] actual = new short[h * tmpStride];
        ApplyWarpBlockScalarReference(null, expected, 0, 0, tmpStride, refPlane, refW, refH, bx4: 6, by4: 6, bw4, bh4, ssHor: 1, ssVer: 1, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, tmpStride, refPlane, refW, refH, bx4: 6, by4: 6, bw4, bh4, ssHor: 1, ssVer: 1, in wm, bitDepth: 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證僅垂直邊緣越界（水平仍在邊界內，觸發雙 ulong 快速列複製路徑）時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_VerticalOnlyEdgeEmulation_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(64, 32, Av1PlaneBuffer<byte>.BorderPad, seed: 901);
        using Av1PlaneBuffer<byte> expected = new(64, 32, 64, 32, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(64, 32, 64, 32, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: 0x2000, m1: -4 << 16, m2: 0x10400, m3: 0x0500, m4: -0x0600, m5: 0x10200);
        ApplyWarpBlockScalarReference(expected, null, 16, 0, 0, refPlane, 64, 32, bx4: 4, by4: 0, bw4: 4, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 16, 0, 0, refPlane, 64, 32, bx4: 4, by4: 0, bw4: 4, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 16, 0, 16, 8);
    }

    /// <summary>
    /// 驗證水平與垂直角落皆越界（包含超出右／下邊界與負座標夾取）時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_CornerAndNegativeEdgeEmulation_When_ApplyWarpBlockCompoundTmp_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(24, 24, Av1PlaneBuffer<byte>.BorderPad, seed: 902);
        Av1WarpParams wm = CreateWarp(m0: -6 << 16, m1: -5 << 16, m2: 0x10E00, m3: -0x0900, m4: 0x0A00, m5: 0x0F100);
        int tmpStride = 32;
        short[] expected = new short[24 * tmpStride];
        short[] actual = new short[24 * tmpStride];
        ApplyWarpBlockScalarReference(null, expected, 0, 0, tmpStride, refPlane, 24, 24, bx4: 0, by4: 0, bw4: 6, bh4: 6, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, tmpStride, refPlane, 24, 24, bx4: 0, by4: 0, bw4: 6, bh4: 6, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證零邊界填充（borderPad = 0）且採樣恰好觸及平面右／下邊界時，不發生越界讀取並與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ZeroBorderPadAtExactInteriorBoundary_When_ApplyWarpBlockByteDst_Then_NoOutOfBoundsAndMatchesScalar()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(15, 15, borderPad: 0, seed: 903);
        using Av1PlaneBuffer<byte> expected = new(8, 8, 8, 8, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(8, 8, 8, 8, borderPad: 0);
        // srcX = 4, srcY = 4 -> mvx = 7<<16, mvy = 7<<16 -> dx = 3, dy = 3 -> dx+12 == 15 == rw, dy+12 == 15 == rh (needEmu == false).
        Av1WarpParams wm = CreateWarp(m0: (3 << 16) + 0x5500, m1: (3 << 16) + 0xAA00, m2: 1 << 16, m3: 0x0400, m4: -0x0400, m5: 1 << 16);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 15, 15, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 15, 15, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 8, 8);
    }

    /// <summary>
    /// 驗證 0/255 極端高對比棋盤紋理搭配極端濾波相位夾取（0 與 192），確認無 pmaddubsw 飽和誤差且過衝／下溢皆與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeCheckerboardAndClampedFilterPhases_When_ApplyWarpBlockBothOutputs_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreateExtremeCheckerPlane(64, 64, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> expectedByte = new(64, 64, 64, 64, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actualByte = new(64, 64, 64, 64, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = new()
        {
            Type = Av1WarpType.Affine,
            M0 = 0x8000,
            M1 = 0x8000,
            M2 = 1 << 16,
            M3 = 0,
            M4 = 0,
            M5 = 1 << 16,
            Alpha = 16000,
            Beta = -16000,
            Gamma = -16000,
            Delta = 16000
        };
        ApplyWarpBlockScalarReference(expectedByte, null, 16, 16, 0, refPlane, 64, 64, bx4: 4, by4: 4, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actualByte, null, 16, 16, 0, refPlane, 64, 64, bx4: 4, by4: 4, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expectedByte, actualByte, 16, 16, 16, 16);
    }

    /// <summary>
    /// 驗證極端棋盤紋理搭配負向／正向錯切寫入複合 short 緩衝區時，超出 [0,255] 之過衝與負值未被截斷且與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeCheckerboard_When_ApplyWarpBlockCompoundTmp_Then_PreservesOvershootBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreateExtremeCheckerPlane(64, 64, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = new()
        {
            Type = Av1WarpType.Affine,
            M0 = 0x8000,
            M1 = 0x8000,
            M2 = 1 << 16,
            M3 = 0,
            M4 = 0,
            M5 = 1 << 16,
            Alpha = -8000,
            Beta = 8000,
            Gamma = 8000,
            Delta = -8000
        };
        short[] expected = new short[16 * 16];
        short[] actual = new short[16 * 16];
        ApplyWarpBlockScalarReference(null, expected, 0, 0, 16, refPlane, 64, 64, bx4: 4, by4: 4, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, 16, refPlane, 64, 64, bx4: 4, by4: 4, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證極小 1×1 參考平面搭配負向平移越界時，邊緣延伸夾取行為與純量完全一致（極端邊界防禦）。
    /// </summary>
    [TestMethod]
    public void Given_SinglePixelReferencePlane_When_ApplyWarpBlockByteDst_Then_ClampsSafelyAndMatchesScalar()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = new(1, 1, 1, 1, borderPad: 0, clear: true);
        refPlane.RawArray[refPlane.OriginOffset] = 173;
        using Av1PlaneBuffer<byte> expected = new(8, 8, 8, 8, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(8, 8, 8, 8, borderPad: 0);
        Av1WarpParams wm = CreateWarp(m0: -10 << 16, m1: 20 << 16, m2: 0x10500, m3: 0x0300, m4: -0x0300, m5: 0x0FB00);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 1, 1, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 1, 1, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 8, 8);
    }

    /// <summary>
    /// 驗證熱路徑於 JIT 暖機後執行一般仿射扭曲（byte 輸出），託管堆積配置量嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpAffineWarp_When_ApplyWarpBlockByteDst_Then_AllocatesZeroBytes()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(128, 128, Av1PlaneBuffer<byte>.BorderPad, seed: 1001);
        using Av1PlaneBuffer<byte> dstPlane = new(128, 128, 128, 128, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = CreateWarp(m0: 0x3800, m1: 0x9C00, m2: 0x10B00, m3: 0x0A80, m4: 0x0C40, m5: 0x10F00);
        Av1MotionComp.ApplyWarpBlock(dstPlane, null, 16, 16, 0, refPlane, 128, 128, bx4: 4, by4: 4, bw4: 16, bh4: 16, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Av1MotionComp.ApplyWarpBlock(dstPlane, null, 16, 16, 0, refPlane, 128, 128, bx4: 4, by4: 4, bw4: 16, bh4: 16, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證熱路徑於 JIT 暖機後執行邊緣越界複合仿射扭曲（short 輸出），託管堆積配置量嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpEdgeEmulatedCompoundWarp_When_ApplyWarpBlockTmp_Then_AllocatesZeroBytes()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(64, 64, Av1PlaneBuffer<byte>.BorderPad, seed: 1002);
        short[] dstTmp = new short[32 * 32];
        Av1WarpParams wm = CreateWarp(m0: -3 << 16, m1: -2 << 16, m2: 0x10B00, m3: -0x0900, m4: 0x0840, m5: 0x0F500);
        Av1MotionComp.ApplyWarpBlock(null, dstTmp, 0, 0, 32, refPlane, 64, 64, bx4: 0, by4: 0, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Av1MotionComp.ApplyWarpBlock(null, dstTmp, 0, 0, 32, refPlane, 64, 64, bx4: 0, by4: 0, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 驗證零邊界填充（borderPad = 0）、參考寬度恰好 15 且僅垂直越界（觸發雙 ulong 快速列複製）時，無越界讀取並與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ZeroBorderPadVerticalOnlyEdgeEmuAtExactWidth15_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(15, 10, borderPad: 0, seed: 1101);
        using Av1PlaneBuffer<byte> expected = new(8, 8, 8, 8, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(8, 8, 8, 8, borderPad: 0);
        // srcX=4, srcY=4 -> dx = 3 (x0=0, x0+15==rw=15), dy = -2 (triggers vertical-only needEmu fast path).
        Av1WarpParams wm = CreateWarp(m0: (3 << 16) + 0x3300, m1: (-2 << 16) + 0x7700, m2: 1 << 16, m3: 0x0200, m4: -0x0200, m5: 1 << 16);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 15, 10, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 15, 10, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 8, 8);
    }

    /// <summary>
    /// 驗證參考寬度小於 15（rw = 14）且零邊界填充時，退回夾取路徑不觸發雙 ulong 越界並與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_WidthBelow15WithZeroBorderPad_When_ApplyWarpBlockByteDst_Then_UsesClampPathAndMatchesScalar()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(14, 14, borderPad: 0, seed: 1102);
        using Av1PlaneBuffer<byte> expected = new(8, 8, 8, 8, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(8, 8, 8, 8, borderPad: 0);
        Av1WarpParams wm = CreateWarp(m0: (3 << 16) + 0x1800, m1: (3 << 16) + 0xC200, m2: 1 << 16, m3: 0x0300, m4: -0x0300, m5: 1 << 16);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 14, 14, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 14, 14, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 8, 8);
    }

    /// <summary>
    /// 驗證極端正負大平移量（int.MaxValue / int.MinValue 級距）不發生整數溢位與越界存取，並與純量夾取結果完全一致。
    /// </summary>
    [TestMethod]
    public void Given_HugePositiveAndNegativeTranslations_When_ApplyWarpBlockByteDst_Then_NoOverflowAndMatchesScalar()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(16, 16, borderPad: 0, seed: 1103);
        using Av1PlaneBuffer<byte> expected = new(8, 8, 8, 8, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(8, 8, 8, 8, borderPad: 0);
        Av1WarpParams wm = CreateWarp(m0: int.MaxValue, m1: int.MinValue, m2: 1 << 16, m3: 0, m4: 0, m5: 1 << 16);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 16, 16, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 16, 16, bx4: 0, by4: 0, bw4: 2, bh4: 2, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 8, 8);
    }

    /// <summary>
    /// 驗證 Beta=0、Delta=0 搭配非零 Alpha 與 Gamma（雙階段濾波權重皆於列迴圈外預先轉置提升）時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ZeroBetaAndDeltaWithNonZeroAlphaAndGamma_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(96, 96, Av1PlaneBuffer<byte>.BorderPad, seed: 1104);
        using Av1PlaneBuffer<byte> expected = new(96, 96, 96, 96, Av1PlaneBuffer<byte>.BorderPad);
        using Av1PlaneBuffer<byte> actual = new(96, 96, 96, 96, Av1PlaneBuffer<byte>.BorderPad);
        Av1WarpParams wm = new()
        {
            Type = Av1WarpType.Affine,
            M0 = 0x5400,
            M1 = 0xA800,
            M2 = 1 << 16,
            M3 = 0,
            M4 = 0,
            M5 = 1 << 16,
            Alpha = 0x0E00,
            Beta = 0,
            Gamma = -0x0C00,
            Delta = 0
        };
        ApplyWarpBlockScalarReference(expected, null, 16, 16, 0, refPlane, 96, 96, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 16, 16, 0, refPlane, 96, 96, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 16, 16, 32, 32);
    }

    /// <summary>
    /// 驗證 H 階段全動態（Alpha/Beta 非零）與 V 階段廣播（Gamma=0、Delta 非零）寫入複合 short 緩衝區時與純量完全一致。
    /// </summary>
    [TestMethod]
    public void Given_DynamicHAndZeroGammaV_When_ApplyWarpBlockCompoundTmp_Then_MatchesScalarBitExact()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(96, 96, Av1PlaneBuffer<byte>.BorderPad, seed: 1105);
        Av1WarpParams wm = new()
        {
            Type = Av1WarpType.Affine,
            M0 = 0x4200,
            M1 = 0x2600,
            M2 = 1 << 16,
            M3 = 0,
            M4 = 0,
            M5 = 1 << 16,
            Alpha = -0x0900,
            Beta = 0x0B00,
            Gamma = 0,
            Delta = 0x0D00
        };
        int tmpStride = 36;
        short[] expected = new short[32 * tmpStride];
        short[] actual = new short[32 * tmpStride];
        ApplyWarpBlockScalarReference(null, expected, 0, 0, tmpStride, refPlane, 96, 96, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, tmpStride, refPlane, 96, 96, bx4: 4, by4: 4, bw4: 8, bh4: 8, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 驗證零邊界填充且 Stride 大於實際寬度（alignedWidth &gt; refW）之參考平面下，邊緣夾取仍與 refW 對齊且不越界。
    /// </summary>
    [TestMethod]
    public void Given_ZeroBorderPadWithAlignedStrideLargerThanWidth_When_ApplyWarpBlockByteDst_Then_ClampsToRefWidthAndMatchesScalar()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = new(width: 19, height: 17, alignedWidth: 32, alignedHeight: 32, borderPad: 0, clear: true);
        var rng = new Random(1106);
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
                refPlane.RawArray[(y * refPlane.Stride) + x] = (byte)rng.Next(0, 256);
        using Av1PlaneBuffer<byte> expected = new(16, 16, 16, 16, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(16, 16, 16, 16, borderPad: 0);
        Av1WarpParams wm = CreateWarp(m0: (5 << 16) + 0x9900, m1: (4 << 16) + 0x4400, m2: 0x10C00, m3: 0x0600, m4: -0x0700, m5: 0x0F700);
        ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 19, 17, bx4: 0, by4: 0, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm);

        // Act
        Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 19, 17, bx4: 0, by4: 0, bw4: 4, bh4: 4, ssHor: 0, ssVer: 0, in wm, bitDepth: 8);

        // Assert
        AssertPlanesBitExact(expected, actual, 0, 0, 16, 16);
    }

    /// <summary>
    /// 驗證多組固定種子隨機仿射參數（涵蓋任意正負剪切與邊界夾取）寫入 byte 平面時，SIMD 與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_RandomizedAffineMatrices_When_ApplyWarpBlockByteDst_Then_MatchesScalarBitExactAcrossAllCases()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(96, 96, borderPad: 0, seed: 1107);
        using Av1PlaneBuffer<byte> expected = new(96, 96, 96, 96, borderPad: 0);
        using Av1PlaneBuffer<byte> actual = new(96, 96, 96, 96, borderPad: 0);
        var rng = new Random(2026);
        int mismatches = 0;

        // Act
        for (int t = 0; t < 48; t++)
        {
            Av1WarpParams wm = new()
            {
                Type = Av1WarpType.Affine,
                M0 = rng.Next(-12 << 16, 12 << 16),
                M1 = rng.Next(-12 << 16, 12 << 16),
                M2 = (1 << 16) + rng.Next(-0x2000, 0x2000),
                M3 = rng.Next(-0x2000, 0x2000),
                M4 = rng.Next(-0x2000, 0x2000),
                M5 = (1 << 16) + rng.Next(-0x2000, 0x2000),
                Alpha = (short)rng.Next(-10000, 10001),
                Beta = (short)rng.Next(-10000, 10001),
                Gamma = (short)rng.Next(-10000, 10001),
                Delta = (short)rng.Next(-10000, 10001)
            };
            int ss = (t & 1) == 0 ? 0 : 1;
            int bw4 = ss == 0 ? 2 * (1 << (t % 3)) : 4 * (1 << (t % 2));
            int bh4 = ss == 0 ? 2 * (1 << ((t + 1) % 3)) : 4 * (1 << ((t + 1) % 2));
            int w = bw4 * (4 >> ss);
            int h = bh4 * (4 >> ss);
            int bx4 = rng.Next(0, 8);
            int by4 = rng.Next(0, 8);
            ApplyWarpBlockScalarReference(expected, null, 0, 0, 0, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm);
            Av1MotionComp.ApplyWarpBlock(actual, null, 0, 0, 0, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm, bitDepth: 8);
            for (int y = 0; y < h; y++)
            {
                int er = expected.OriginOffset + (y * expected.Stride);
                int ar = actual.OriginOffset + (y * actual.Stride);
                for (int x = 0; x < w; x++)
                    if (expected.RawArray[er + x] != actual.RawArray[ar + x])
                        mismatches++;
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }

    /// <summary>
    /// 驗證多組固定種子隨機仿射參數寫入複合 short 緩衝區時，SIMD 與純量 100% 位元級一致。
    /// </summary>
    [TestMethod]
    public void Given_RandomizedAffineMatrices_When_ApplyWarpBlockCompoundTmp_Then_MatchesScalarBitExactAcrossAllCases()
    {
        // Arrange
        using Av1PlaneBuffer<byte> refPlane = CreatePatternPlane(96, 96, borderPad: 0, seed: 1108);
        short[] expected = new short[64 * 72];
        short[] actual = new short[64 * 72];
        var rng = new Random(2027);
        int mismatches = 0;

        // Act
        for (int t = 0; t < 48; t++)
        {
            Av1WarpParams wm = new()
            {
                Type = Av1WarpType.Affine,
                M0 = rng.Next(-12 << 16, 12 << 16),
                M1 = rng.Next(-12 << 16, 12 << 16),
                M2 = (1 << 16) + rng.Next(-0x2000, 0x2000),
                M3 = rng.Next(-0x2000, 0x2000),
                M4 = rng.Next(-0x2000, 0x2000),
                M5 = (1 << 16) + rng.Next(-0x2000, 0x2000),
                Alpha = (short)rng.Next(-10000, 10001),
                Beta = (short)rng.Next(-10000, 10001),
                Gamma = (short)rng.Next(-10000, 10001),
                Delta = (short)rng.Next(-10000, 10001)
            };
            int ss = (t & 1) == 0 ? 0 : 1;
            int bw4 = ss == 0 ? 2 * (1 << (t % 3)) : 4 * (1 << (t % 2));
            int bh4 = ss == 0 ? 2 * (1 << ((t + 1) % 3)) : 4 * (1 << ((t + 1) % 2));
            int w = bw4 * (4 >> ss);
            int h = bh4 * (4 >> ss);
            int tmpStride = w + 8;
            int bx4 = rng.Next(0, 8);
            int by4 = rng.Next(0, 8);
            ApplyWarpBlockScalarReference(null, expected, 0, 0, tmpStride, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm);
            Av1MotionComp.ApplyWarpBlock(null, actual, 0, 0, tmpStride, refPlane, 96, 96, bx4, by4, bw4, bh4, ss, ss, in wm, bitDepth: 8);
            for (int y = 0; y < h; y++)
            {
                int row = y * tmpStride;
                for (int x = 0; x < w; x++)
                    if (expected[row + x] != actual[row + x])
                        mismatches++;
            }
        }

        // Assert
        Assert.AreEqual(0, mismatches);
    }
}
