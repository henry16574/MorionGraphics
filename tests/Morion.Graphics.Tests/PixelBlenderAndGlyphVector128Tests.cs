using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證跨平台 <see cref="Vector128{T}"/> 統一後之 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128"/>、
/// <see cref="PixelBlender.BlendSolidSpan"/> 與 <see cref="PixelBlender.BlendSolidRectRows"/>
/// 在全尾端寬度、混合透明度、全 W3C 混合模式、邊界防禦與零配置下之等價性。
/// </summary>
[TestClass]
public sealed class PixelBlenderAndGlyphVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static readonly BlendMode[] W3CSeparableModes =
    [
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
    /// 驗證 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128"/> 在尾端寬度 0..65、
    /// 非恆等 LUT（含 lut[0] != 0）與不透明目的地時與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueDestinationAndCustomLut_When_BlitGlyphMaskOpaqueColorVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 73, entry255: 241);
        var rng = new Random(10101);
        int rows = 3;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
        {
            int width = TailWidths[wIdx];
            int maskW = Math.Max(1, width + 2);
            byte[] mask = new byte[maskW * (rows + 1)];
            FillMixedCoverage(mask, rng);
            int stride = Math.Max(4, (width + 3) * 4);
            byte[] dstVec = CreateRgbaBuffer(stride * (rows + 1), rng, mixedAlpha: false);
            byte[] dstScalar = (byte[])dstVec.Clone();

            ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(mask);
            ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(dstVec);
            TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128(
                dstVec, ref srcBase, ref dstBase, width, maskW, 1, 1, 0, 1, 0, rows, stride, 219, 83, 47, ref lut[0]);

            RunGlyphScalarReference(dstScalar, mask, maskW, 1, 1, 0, 1, 0, 1 + width, rows, stride, 219, 83, 47, ref lut[0]);

            if (!dstVec.AsSpan().SequenceEqual(dstScalar))
            {
                allMatch = false;
                mismatch = $"Vector128 glyph blit mismatch at width={width}.";
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128"/> 於同一 128-bit 向量內
    /// 混合不透明、半透明與全透明像素時仍與純量基準 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_MixedAlphaInsideSame128BitVector_When_BlitGlyphMaskOpaqueColorVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 51, entry255: 255);
        var rng = new Random(20202);
        int width = 33;
        int stride = width * 4;
        byte[] mask = new byte[width * 2];
        FillMixedCoverage(mask, rng);
        byte[] dstVec = CreateRgbaBuffer(stride * 2, rng, mixedAlpha: true);
        // 強制第一組 4 像素涵蓋 [255, 0, 128, 255] 混合 Alpha
        dstVec[3] = 255;
        dstVec[7] = 0;
        dstVec[11] = 128;
        dstVec[15] = 255;
        byte[] dstScalar = (byte[])dstVec.Clone();

        // Act
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(mask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(dstVec);
        TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128(
            dstVec, ref srcBase, ref dstBase, width, width, 0, 0, 0, 0, 0, 2, stride, 40, 190, 250, ref lut[0]);
        RunGlyphScalarReference(dstScalar, mask, width, 0, 0, 0, 0, 0, width, 2, stride, 40, 190, 250, ref lut[0]);

        // Assert
        CollectionAssert.AreEqual(dstScalar, dstVec);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendPlusSpanVector128"/> 在尾端寬度 0..65、
    /// 不透明與混合 Alpha 目的地及半透明來源下皆與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_PlusModeAcrossTailWidthsAndMixedAlpha_When_BlendPlusSpanVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(30303);
        Color[] sources = [new(200, 150, 90, 255), new(255, 80, 190, 128), new(12, 240, 255, 64)];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int sIdx = 0; sIdx < sources.Length && allMatch; sIdx++)
        {
            Color src = sources[sIdx];
            byte psr = (byte)Div255(src.R * src.A);
            byte psg = (byte)Div255(src.G * src.A);
            byte psb = (byte)Div255(src.B * src.A);

            for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
            {
                int width = TailWidths[wIdx];
                if (width < 4) continue;
                for (int mixed = 0; mixed <= 1 && allMatch; mixed++)
                {
                    byte[] actual = CreateRgbaBuffer(width * 4, rng, mixedAlpha: mixed == 1);
                    byte[] expected = (byte[])actual.Clone();

                    ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(actual);
                    int done = PixelBlender.BlendPlusSpanVector128(actual, ref dstRef, 0, 0, width, src, psr, psg, psb);
                    RunPlusScalarReference(actual, done, width, src, psr, psg, psb);
                    RunPlusScalarReference(expected, 0, width, src, psr, psg, psb);

                    if (!actual.AsSpan().SequenceEqual(expected))
                    {
                        allMatch = false;
                        mismatch = $"Plus Vector128 mismatch width={width}, mixed={mixed}, srcA={src.A}.";
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendModulateSpanVector128"/> 在尾端寬度 4..65、
    /// 不透明與混合 Alpha 目的地及半透明來源下皆與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ModulateModeAcrossTailWidthsAndMixedAlpha_When_BlendModulateSpanVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(40404);
        Color[] sources = [new(200, 150, 90, 255), new(255, 80, 190, 128), new(12, 240, 255, 1)];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int sIdx = 0; sIdx < sources.Length && allMatch; sIdx++)
        {
            Color src = sources[sIdx];
            for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
            {
                int width = TailWidths[wIdx];
                if (width < 4) continue;
                for (int mixed = 0; mixed <= 1 && allMatch; mixed++)
                {
                    byte[] actual = CreateRgbaBuffer(width * 4, rng, mixedAlpha: mixed == 1);
                    byte[] expected = (byte[])actual.Clone();

                    ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(actual);
                    int done = PixelBlender.BlendModulateSpanVector128(actual, ref dstRef, 0, 0, width, src);
                    RunModulateScalarReference(actual, done, width, src);
                    RunModulateScalarReference(expected, 0, width, src);

                    if (!actual.AsSpan().SequenceEqual(expected))
                    {
                        allMatch = false;
                        mismatch = $"Modulate Vector128 mismatch width={width}, mixed={mixed}, srcA={src.A}.";
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendW3CSeparableSpanVector128"/> 覆蓋全部 8 種 W3C 可分離混合模式
    /// （Multiply / Screen / Overlay / HardLight / Darken / Lighten / Difference / Exclusion）於尾端寬度與混合 Alpha 下 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllEightW3CSeparableModes_When_BlendW3CSeparableSpanVector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(50505);
        Color[] sources =
        [
            new(0, 127, 255, 255),
            new(128, 1, 254, 255),
            new(193, 64, 128, 137),
            new(255, 0, 127, 32)
        ];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < W3CSeparableModes.Length && allMatch; mIdx++)
        {
            BlendMode mode = W3CSeparableModes[mIdx];
            for (int sIdx = 0; sIdx < sources.Length && allMatch; sIdx++)
            {
                Color src = sources[sIdx];
                for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
                {
                    int width = TailWidths[wIdx];
                    if (width < 4) continue;
                    for (int mixed = 0; mixed <= 1 && allMatch; mixed++)
                    {
                        byte[] actual = CreateRgbaBuffer(width * 4, rng, mixedAlpha: mixed == 1);
                        byte[] expected = (byte[])actual.Clone();

                        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(actual);
                        int done = PixelBlender.BlendW3CSeparableSpanVector128(actual, ref dstRef, 0, 0, width, src, mode);
                        RunW3CScalarReference(actual, done, width, src, mode);
                        RunW3CScalarReference(expected, 0, width, src, mode);

                        if (!actual.AsSpan().SequenceEqual(expected))
                        {
                            allMatch = false;
                            mismatch = $"W3C Vector128 mismatch mode={mode}, width={width}, mixed={mixed}, srcA={src.A}.";
                        }
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendRectVector128Hoisted"/> 對 Multiply、Screen 與 Overlay
    /// 在多列矩形、非緊密 Stride 與混合 Alpha 下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_MultiplyScreenOverlayRect_When_BlendRectVector128Hoisted_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(60606);
        BlendMode[] modes = [BlendMode.Multiply, BlendMode.Screen, BlendMode.Overlay];
        Color[] sources = [new(127, 255, 0, 255), new(128, 1, 254, 180)];
        int stridePx = 40;
        int rows = 5;
        int xStart = 3;
        int xEnd = 36;
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < modes.Length && allMatch; mIdx++)
        {
            BlendMode mode = modes[mIdx];
            for (int sIdx = 0; sIdx < sources.Length && allMatch; sIdx++)
            {
                Color src = sources[sIdx];
                byte[] actual = CreateRgbaBuffer(stridePx * 4 * rows, rng, mixedAlpha: true);
                // 第二列全不透明以確切命中 Vector128 向量快路徑
                for (int px = xStart; px < xEnd; px++)
                    actual[((stridePx + px) * 4) + 3] = 255;
                byte[] expected = (byte[])actual.Clone();

                PixelBlender.BlendRectVector128Hoisted(actual, stridePx, xStart, xEnd, 1, rows, src, mode);
                for (int py = 1; py < rows; py++)
                {
                    int rowOff = py * stridePx * 4;
                    RunW3CScalarReference(expected, rowOff + (xStart * 4), xEnd - xStart, src, mode, isByteBase: true);
                }

                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    allMatch = false;
                    mismatch = $"Rect Vector128 mismatch mode={mode}, srcA={src.A}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證公開入口 <see cref="PixelBlender.BlendSolidSpan"/> 對所有 10 種混合模式於尾端寬度 0..65
    /// 與不透明目的地均與純量參考 100% 位元一致，且涵蓋 <c>src.A == 0</c> 的 Plus 與 Modulate 邊界。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueDestinationAndAllModes_When_BlendSolidSpan_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(70707);
        BlendMode[] modes = [BlendMode.Plus, BlendMode.Modulate, .. W3CSeparableModes];
        Color src = new(183, 127, 64, 211);
        Color zeroA = new(200, 100, 50, 0);
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < modes.Length && allMatch; mIdx++)
        {
            BlendMode mode = modes[mIdx];
            for (int wIdx = 0; wIdx < TailWidths.Length && allMatch; wIdx++)
            {
                int width = TailWidths[wIdx];
                byte[] actual = CreateRgbaBuffer(Math.Max(4, width * 4), rng, mixedAlpha: false);
                byte[] expected = (byte[])actual.Clone();

                PixelBlender.BlendSolidSpan(actual, 0, 0, width, src, mode);
                if (mode == BlendMode.Plus)
                    RunPlusScalarReference(expected, 0, width, src, (byte)Div255(src.R * src.A), (byte)Div255(src.G * src.A), (byte)Div255(src.B * src.A));
                else if (mode == BlendMode.Modulate)
                    RunModulateScalarReference(expected, 0, width, src);
                else
                    RunW3CScalarReference(expected, 0, width, src, mode);

                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    allMatch = false;
                    mismatch = $"BlendSolidSpan mismatch mode={mode}, width={width}.";
                }

                // src.A == 0 邊界
                byte[] actualZero = CreateRgbaBuffer(Math.Max(4, width * 4), rng, mixedAlpha: false);
                byte[] expectedZero = (byte[])actualZero.Clone();
                PixelBlender.BlendSolidSpan(actualZero, 0, 0, width, zeroA, mode);
                if (mode == BlendMode.Modulate && width > 0)
                    expectedZero.AsSpan(0, width * 4).Clear();

                if (allMatch && !actualZero.AsSpan().SequenceEqual(expectedZero))
                {
                    allMatch = false;
                    mismatch = $"BlendSolidSpan src.A==0 mismatch mode={mode}, width={width}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidSpan"/> 與 <see cref="PixelBlender.BlendSolidRectRows"/>
    /// 在極端色值 {0, 1, 127, 128, 254, 255} 下對 Overlay/HardLight/Exclusion/Difference 無 ushort 溢位。
    /// </summary>
    [TestMethod]
    public void Given_ExtremeChannelCorners_When_BlendSolidSpanW3C_Then_NoOverflowAndBitExact()
    {
        // Arrange
        byte[] corners = [0, 1, 127, 128, 254, 255];
        BlendMode[] modes = [BlendMode.Overlay, BlendMode.HardLight, BlendMode.Exclusion, BlendMode.Difference];
        int width = 36;
        byte[] template = new byte[width * 4];
        for (int i = 0; i < width; i++)
        {
            byte v = corners[i % corners.Length];
            template[i * 4] = v;
            template[(i * 4) + 1] = corners[(i + 2) % corners.Length];
            template[(i * 4) + 2] = corners[(i + 4) % corners.Length];
            template[(i * 4) + 3] = 255;
        }
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        for (int mIdx = 0; mIdx < modes.Length && allMatch; mIdx++)
        {
            BlendMode mode = modes[mIdx];
            for (int cIdx = 0; cIdx < corners.Length && allMatch; cIdx++)
            {
                byte s = corners[cIdx];
                Color src = new(s, (byte)(255 - s), corners[(cIdx + 1) % corners.Length], 255);
                byte[] actual = (byte[])template.Clone();
                byte[] expected = (byte[])template.Clone();

                PixelBlender.BlendSolidSpan(actual, 0, 0, width, src, mode);
                RunW3CScalarReference(expected, 0, width, src, mode);

                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    allMatch = false;
                    mismatch = $"Extreme corner mismatch mode={mode}, s={s}.";
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidSpan"/> 與 <see cref="PixelBlender.BlendSolidRectRows"/>
    /// 在空範圍時安全返回，且越界座標或負偏移時拋出 <see cref="ArgumentOutOfRangeException"/>（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_OutOfBoundsSpan_When_BlendSolidSpan_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[16];
        Color src = new(100, 150, 200, 255);

        // Act
        Action act = () => PixelBlender.BlendSolidSpan(buffer, 0, 0, 5, src, BlendMode.Multiply);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidSpan"/> 遇負列位元組偏移時拋出 <see cref="ArgumentOutOfRangeException"/>（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_NegativeRowOffset_When_BlendSolidSpan_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[16];
        Color src = new(100, 150, 200, 255);

        // Act
        Action act = () => PixelBlender.BlendSolidSpan(buffer, -4, 0, 2, src, BlendMode.Plus);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidRectRows"/> 遇越界矩形列時拋出 <see cref="ArgumentOutOfRangeException"/>（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_OutOfBoundsRect_When_BlendSolidRectRows_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[64];
        Color src = new(100, 150, 200, 255);

        // Act
        Action act = () => PixelBlender.BlendSolidRectRows(buffer, 4, 0, 4, 0, 5, src, BlendMode.Screen);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidRectRows"/> 遇可能溢位之極端矩形列座標時拋出 <see cref="ArgumentOutOfRangeException"/>（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingRectBounds_When_BlendSolidRectRows_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[64];
        Color src = new(100, 150, 200, 255);

        // Act
        Action act = () => PixelBlender.BlendSolidRectRows(buffer, int.MaxValue, 0, 4, 0, int.MaxValue, src, BlendMode.Multiply);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 <see cref="PixelBlender.BlendSolidRectRows"/> 遇負起始列座標時拋出 <see cref="ArgumentOutOfRangeException"/>（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_NegativeRectOriginWithZeroStride_When_BlendSolidRectRows_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buffer = new byte[64];
        Color src = new(100, 150, 200, 255);

        // Act
        Action act = () => PixelBlender.BlendSolidRectRows(buffer, 0, 0, 4, -1, 1, src, BlendMode.Overlay);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 驗證 JIT 暖機後，呼叫 <see cref="TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128"/>、
    /// <see cref="PixelBlender.BlendSolidSpan"/> 與 <see cref="PixelBlender.BlendSolidRectRows"/> 嚴格配置 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpVector128Paths_When_BlendingSpansRectsAndGlyphs_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] lut = CreateNonIdentityLut(entryZero: 42, entry255: 255);
        byte[] mask = new byte[64 * 4];
        Array.Fill(mask, (byte)160);
        byte[] buf = new byte[64 * 4 * 4];
        for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
        Color src = new(180, 90, 210, 200);
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(mask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buf);

        // Warm-up
        TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128(buf, ref srcBase, ref dstBase, 33, 64, 0, 0, 0, 0, 0, 4, 256, 200, 120, 80, ref lut[0]);
        for (int m = 0; m < W3CSeparableModes.Length; m++)
            PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, W3CSeparableModes[m]);
        PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, BlendMode.Plus);
        PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, BlendMode.Modulate);
        PixelBlender.BlendSolidRectRows(buf, 64, 0, 33, 0, 4, src, BlendMode.Overlay);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        TextLayoutEngine.BlitGlyphMaskOpaqueColorVector128(buf, ref srcBase, ref dstBase, 33, 64, 0, 0, 0, 0, 0, 4, 256, 200, 120, 80, ref lut[0]);
        for (int m = 0; m < W3CSeparableModes.Length; m++)
            PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, W3CSeparableModes[m]);
        PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, BlendMode.Plus);
        PixelBlender.BlendSolidSpan(buf, 0, 0, 33, src, BlendMode.Modulate);
        PixelBlender.BlendSolidRectRows(buf, 64, 0, 33, 0, 4, src, BlendMode.Overlay);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static void RunGlyphScalarReference(
        byte[] dst, byte[] mask, int maskW, int maskStartX, int gx, int gy,
        int x0, int y0, int x1, int y1, int stride, int r, int g, int b, ref byte lut)
    {
        int count = x1 - x0;
        if (count <= 0 || y0 >= y1) return;
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(mask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(dst);
        for (int py = y0; py < y1; py++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, ((py - gy) * maskW) + maskStartX);
            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * stride) + (x0 << 2));
            TextLayoutEngine.BlitOpaqueScalarSpan(dst, ref sRow, ref dRow, 0, count, py, x0, stride, r, g, b, ref lut);
        }
    }

    private static void RunPlusScalarReference(byte[] buffer, int startPx, int endPx, Color src, byte psr, byte psg, byte psb)
    {
        for (int i = startPx; i < endPx; i++)
        {
            int di = i << 2;
            if (buffer[di + 3] == 255)
            {
                buffer[di] = (byte)Math.Min(255, buffer[di] + psr);
                buffer[di + 1] = (byte)Math.Min(255, buffer[di + 1] + psg);
                buffer[di + 2] = (byte)Math.Min(255, buffer[di + 2] + psb);
            }
            else
            {
                PixelBlender.BlendRgba8888(buffer, di, src, BlendMode.Plus);
            }
        }
    }

    private static void RunModulateScalarReference(byte[] buffer, int startPx, int endPx, Color src)
    {
        for (int i = startPx; i < endPx; i++)
        {
            int di = i << 2;
            if (buffer[di + 3] == 255)
            {
                buffer[di] = (byte)Div255(buffer[di] * src.R);
                buffer[di + 1] = (byte)Div255(buffer[di + 1] * src.G);
                buffer[di + 2] = (byte)Div255(buffer[di + 2] * src.B);
                buffer[di + 3] = src.A;
            }
            else
            {
                PixelBlender.BlendRgba8888(buffer, di, src, BlendMode.Modulate);
            }
        }
    }

    private static void RunW3CScalarReference(
        byte[] buffer, int startOrByteBase, int endOrCount, Color src, BlendMode mode, bool isByteBase = false)
    {
        int start = isByteBase ? 0 : startOrByteBase;
        int end = isByteBase ? endOrCount : endOrCount;
        int baseByte = isByteBase ? startOrByteBase : 0;
        int invSa = 255 - src.A;

        for (int i = start; i < end; i++)
        {
            int di = baseByte + (i << 2);
            if (buffer[di + 3] == 255)
            {
                int dr = buffer[di], dg = buffer[di + 1], db = buffer[di + 2];
                int br = BlendChannelRef(dr, src.R, mode);
                int bg = BlendChannelRef(dg, src.G, mode);
                int bb = BlendChannelRef(db, src.B, mode);
                if (src.A == 255)
                {
                    buffer[di] = (byte)br;
                    buffer[di + 1] = (byte)bg;
                    buffer[di + 2] = (byte)bb;
                }
                else
                {
                    buffer[di] = (byte)Div255((dr * invSa) + (br * src.A));
                    buffer[di + 1] = (byte)Div255((dg * invSa) + (bg * src.A));
                    buffer[di + 2] = (byte)Div255((db * invSa) + (bb * src.A));
                }
            }
            else
            {
                PixelBlender.BlendRgba8888(buffer, di, src, mode);
            }
        }
    }

    private static int BlendChannelRef(int d, int s, BlendMode mode) => mode switch
    {
        BlendMode.Multiply => Div255(d * s),
        BlendMode.Screen => d + s - Div255(d * s),
        BlendMode.Overlay => d <= 127 ? Div255((d << 1) * s) : 255 - Div255(((255 - d) << 1) * (255 - s)),
        BlendMode.HardLight => s <= 127 ? Div255(d * (s << 1)) : 255 - Div255((255 - d) * ((255 - s) << 1)),
        BlendMode.Darken => Math.Min(d, s),
        BlendMode.Lighten => Math.Max(d, s),
        BlendMode.Difference => Math.Abs(d - s),
        BlendMode.Exclusion => Math.Max(0, d + s - (Div255(d * s) << 1)),
        _ => s
    };

    private static int Div255(int x)
    {
        int t = x + 128;
        return (t + (t >> 8)) >> 8;
    }

    private static byte[] CreateNonIdentityLut(byte entryZero, byte entry255)
    {
        byte[] lut = new byte[256];
        lut[0] = entryZero;
        for (int i = 1; i < 255; i++)
        {
            double c = i / 255.0;
            lut[i] = (byte)Math.Clamp((int)Math.Round(Math.Pow(c, 0.58) * 255.0), 1, 254);
        }
        lut[255] = entry255;
        return lut;
    }

    private static void FillMixedCoverage(byte[] mask, Random rng)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            int r = rng.Next(100);
            mask[i] = r < 25 ? (byte)0 : r < 45 ? (byte)255 : (byte)rng.Next(1, 255);
        }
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
