using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;

namespace Morion.Graphics.Tests;

/// <summary>AV1 色彩轉換、MSAC 熵解碼與幀內預測跨平台 Vector128 路徑之位元級等價與零配置單元測試。</summary>
[TestClass]
public sealed class Av1ColorMsacIntraVector128Tests
{
    private static readonly int[] TestWidths = [1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];
    private static readonly (int W, int H)[] BlockSizes = [(4, 4), (4, 8), (8, 4), (8, 8), (16, 16), (32, 32), (64, 64)];

    private static void ComputeYCbCrFixedCoeffs(
        int bitDepth, int matrixCoefficients, bool fullRange,
        out int iYScale, out int iCrToR, out int iCbToB, out int iCbToG, out int iCrToG,
        out int iYBias, out int iUvBias)
    {
        int shift = bitDepth - 8;
        (double kr, double kb) = matrixCoefficients switch
        {
            1 => (0.2126, 0.0722),
            9 or 10 => (0.2627, 0.0593),
            _ => (0.299, 0.114)
        };
        double kg = 1.0 - kr - kb;
        double yBias = fullRange ? 0.0 : (16 << shift);
        double yScale = fullRange ? (1.0 / (1 << shift)) : (255.0 / (219 << shift));
        double uvScale = fullRange ? (255.0 / ((1 << bitDepth) - 1)) : (255.0 / (224 << shift));
        double uvBias = 128 << shift;

        iYScale = (int)Math.Round(yScale * 65536.0);
        iCrToR = (int)Math.Round((2.0 * (1.0 - kr)) * uvScale * 65536.0);
        iCbToB = (int)Math.Round((2.0 * (1.0 - kb)) * uvScale * 65536.0);
        iCbToG = (int)Math.Round((-2.0 * kb * (1.0 - kb) / kg) * uvScale * 65536.0);
        iCrToG = (int)Math.Round((-2.0 * kr * (1.0 - kr) / kg) * uvScale * 65536.0);
        iYBias = (int)Math.Round(yBias);
        iUvBias = (int)Math.Round(uvBias);
    }

    private static Av1FrameBuffer<byte> CreateRandomFrame8(int w, int h, int subX, int subY, int seed)
    {
        var rng = new Random(seed);
        int alignedW = (w + 63) & ~63;
        int alignedH = (h + 63) & ~63;
        var fb = new Av1FrameBuffer<byte>(w, w, h, subX, subY, 8, false, alignedW, alignedH);
        Span<byte> y = fb.PlaneY.Span;
        for (int row = 0; row < h; row++)
            for (int col = 0; col < w; col++)
                y[fb.PlaneY.OriginOffset + (row * fb.PlaneY.Stride) + col] = (byte)rng.Next(256);
        int cw = (w + subX) >> subX;
        int ch = (h + subY) >> subY;
        Span<byte> u = fb.PlaneU!.Span;
        Span<byte> v = fb.PlaneV!.Span;
        for (int row = 0; row < ch; row++)
        {
            for (int col = 0; col < cw; col++)
            {
                int off = fb.PlaneU.OriginOffset + (row * fb.PlaneU.Stride) + col;
                u[off] = (byte)rng.Next(256);
                v[off] = (byte)rng.Next(256);
            }
        }
        fb.PlaneY.ExtendBorders(w, h);
        fb.PlaneU.ExtendBorders(cw, ch);
        fb.PlaneV.ExtendBorders(cw, ch);
        return fb;
    }

    private static Av1FrameBuffer<ushort> CreateRandomFrame16(int w, int h, int subX, int subY, int bitDepth, int seed, bool includeExtreme = false)
    {
        var rng = new Random(seed);
        int maxVal = includeExtreme ? ushort.MaxValue : ((1 << bitDepth) - 1);
        int alignedW = (w + 63) & ~63;
        int alignedH = (h + 63) & ~63;
        var fb = new Av1FrameBuffer<ushort>(w, w, h, subX, subY, bitDepth, false, alignedW, alignedH);
        Span<ushort> y = fb.PlaneY.Span;
        for (int row = 0; row < h; row++)
        {
            for (int col = 0; col < w; col++)
            {
                int val = includeExtreme && col < 4 ? (col switch { 0 => 0, 1 => (1 << bitDepth) - 1, 2 => 65534, _ => 65535 }) : rng.Next(maxVal + 1);
                y[fb.PlaneY.OriginOffset + (row * fb.PlaneY.Stride) + col] = (ushort)val;
            }
        }
        int cw = (w + subX) >> subX;
        int ch = (h + subY) >> subY;
        Span<ushort> u = fb.PlaneU!.Span;
        Span<ushort> v = fb.PlaneV!.Span;
        for (int row = 0; row < ch; row++)
        {
            for (int col = 0; col < cw; col++)
            {
                int off = fb.PlaneU.OriginOffset + (row * fb.PlaneU.Stride) + col;
                int uv = includeExtreme && col < 4 ? (col switch { 0 => 0, 1 => (1 << bitDepth) - 1, 2 => 65534, _ => 65535 }) : rng.Next(maxVal + 1);
                u[off] = (ushort)uv;
                v[off] = (ushort)rng.Next(maxVal + 1);
            }
        }
        fb.PlaneY.ExtendBorders(w, h);
        fb.PlaneU.ExtendBorders(cw, ch);
        fb.PlaneV.ExtendBorders(cw, ch);
        return fb;
    }

    private static byte[] ScalarConvert420Centered<TPixel>(
        Av1FrameBuffer<TPixel> fb, int cropX, int cropY, int w, int h, int matrixCoefficients, bool fullRange)
        where TPixel : unmanaged
    {
        ComputeYCbCrFixedCoeffs(fb.BitDepth, matrixCoefficients, fullRange,
            out int iYScale, out int iCrToR, out int iCbToB, out int iCbToG, out int iCrToG, out int iYBias, out int iUvBias);
        int maxX = ((fb.UpscaledWidth + 1) >> 1) - 1;
        int maxY = ((fb.Height + 1) >> 1) - 1;
        byte[] dst = new byte[w * h * 4];
        Span<TPixel> yS = fb.PlaneY.Span;
        Span<TPixel> uS = fb.PlaneU!.Span;
        Span<TPixel> vS = fb.PlaneV!.Span;
        for (int y = 0; y < h; y++)
        {
            int sy = cropY + y;
            int yPos = (sy * 2) - 1;
            int uy0 = Math.Clamp(yPos >> 2, 0, maxY);
            int uy1 = Math.Clamp(uy0 + 1, 0, maxY);
            int wy = Math.Clamp(yPos - (uy0 << 2), 0, 4);
            int iwy = 4 - wy;
            for (int x = 0; x < w; x++)
            {
                int sx = cropX + x;
                int xPos = (sx * 2) - 1;
                int ux0 = Math.Clamp(xPos >> 2, 0, maxX);
                int ux1 = Math.Clamp(ux0 + 1, 0, maxX);
                int wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
                int iwx = 4 - wx;
                int w00 = iwx * iwy, w01 = wx * iwy, w10 = iwx * wy, w11 = wx * wy;
                int u00 = typeof(TPixel) == typeof(byte) ? ((byte)(object)uS[fb.PlaneU.OriginOffset + (uy0 * fb.PlaneU.Stride) + ux0]) : ((ushort)(object)uS[fb.PlaneU.OriginOffset + (uy0 * fb.PlaneU.Stride) + ux0]);
                int u01 = typeof(TPixel) == typeof(byte) ? ((byte)(object)uS[fb.PlaneU.OriginOffset + (uy0 * fb.PlaneU.Stride) + ux1]) : ((ushort)(object)uS[fb.PlaneU.OriginOffset + (uy0 * fb.PlaneU.Stride) + ux1]);
                int u10 = typeof(TPixel) == typeof(byte) ? ((byte)(object)uS[fb.PlaneU.OriginOffset + (uy1 * fb.PlaneU.Stride) + ux0]) : ((ushort)(object)uS[fb.PlaneU.OriginOffset + (uy1 * fb.PlaneU.Stride) + ux0]);
                int u11 = typeof(TPixel) == typeof(byte) ? ((byte)(object)uS[fb.PlaneU.OriginOffset + (uy1 * fb.PlaneU.Stride) + ux1]) : ((ushort)(object)uS[fb.PlaneU.OriginOffset + (uy1 * fb.PlaneU.Stride) + ux1]);
                int v00 = typeof(TPixel) == typeof(byte) ? ((byte)(object)vS[fb.PlaneV.OriginOffset + (uy0 * fb.PlaneV.Stride) + ux0]) : ((ushort)(object)vS[fb.PlaneV.OriginOffset + (uy0 * fb.PlaneV.Stride) + ux0]);
                int v01 = typeof(TPixel) == typeof(byte) ? ((byte)(object)vS[fb.PlaneV.OriginOffset + (uy0 * fb.PlaneV.Stride) + ux1]) : ((ushort)(object)vS[fb.PlaneV.OriginOffset + (uy0 * fb.PlaneV.Stride) + ux1]);
                int v10 = typeof(TPixel) == typeof(byte) ? ((byte)(object)vS[fb.PlaneV.OriginOffset + (uy1 * fb.PlaneV.Stride) + ux0]) : ((ushort)(object)vS[fb.PlaneV.OriginOffset + (uy1 * fb.PlaneV.Stride) + ux0]);
                int v11 = typeof(TPixel) == typeof(byte) ? ((byte)(object)vS[fb.PlaneV.OriginOffset + (uy1 * fb.PlaneV.Stride) + ux1]) : ((ushort)(object)vS[fb.PlaneV.OriginOffset + (uy1 * fb.PlaneV.Stride) + ux1]);
                int yRaw = typeof(TPixel) == typeof(byte) ? ((byte)(object)yS[fb.PlaneY.OriginOffset + (sy * fb.PlaneY.Stride) + sx]) : ((ushort)(object)yS[fb.PlaneY.OriginOffset + (sy * fb.PlaneY.Stride) + sx]);
                int cb = (((w00 * u00) + (w01 * u01) + (w10 * u10) + (w11 * u11) + 8) >> 4) - iUvBias;
                int cr = (((w00 * v00) + (w01 * v01) + (w10 * v10) + (w11 * v11) + 8) >> 4) - iUvBias;
                int yVal = (yRaw - iYBias) * iYScale;
                int di = ((y * w) + x) * 4;
                dst[di] = (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255);
                dst[di + 1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255);
                dst[di + 2] = (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255);
                dst[di + 3] = 255;
            }
        }
        return dst;
    }

    private static byte[] ScalarConvert444<TPixel>(
        Av1FrameBuffer<TPixel> fb, int cropX, int cropY, int w, int h, int matrixCoefficients, bool fullRange)
        where TPixel : unmanaged
    {
        ComputeYCbCrFixedCoeffs(fb.BitDepth, matrixCoefficients, fullRange,
            out int iYScale, out int iCrToR, out int iCbToB, out int iCbToG, out int iCrToG, out int iYBias, out int iUvBias);
        byte[] dst = new byte[w * h * 4];
        Span<TPixel> yS = fb.PlaneY.Span;
        Span<TPixel> uS = fb.PlaneU!.Span;
        Span<TPixel> vS = fb.PlaneV!.Span;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sy = cropY + y, sx = cropX + x;
                int yRaw = typeof(TPixel) == typeof(byte) ? ((byte)(object)yS[fb.PlaneY.OriginOffset + (sy * fb.PlaneY.Stride) + sx]) : ((ushort)(object)yS[fb.PlaneY.OriginOffset + (sy * fb.PlaneY.Stride) + sx]);
                int uRaw = typeof(TPixel) == typeof(byte) ? ((byte)(object)uS[fb.PlaneU.OriginOffset + (sy * fb.PlaneU.Stride) + sx]) : ((ushort)(object)uS[fb.PlaneU.OriginOffset + (sy * fb.PlaneU.Stride) + sx]);
                int vRaw = typeof(TPixel) == typeof(byte) ? ((byte)(object)vS[fb.PlaneV.OriginOffset + (sy * fb.PlaneV.Stride) + sx]) : ((ushort)(object)vS[fb.PlaneV.OriginOffset + (sy * fb.PlaneV.Stride) + sx]);
                int yVal = (yRaw - iYBias) * iYScale;
                int cb = uRaw - iUvBias;
                int cr = vRaw - iUvBias;
                int di = ((y * w) + x) * 4;
                dst[di] = (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255);
                dst[di + 1] = (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255);
                dst[di + 2] = (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255);
                dst[di + 3] = 255;
            }
        }
        return dst;
    }

    private static ushort[] MakeValidCdf(int nSymbols, Random rng, int count)
    {
        ushort[] cdf = new ushort[16];
        int cur = 32768;
        for (int i = 0; i < nSymbols; i++)
        {
            int step = rng.Next(1, Math.Max(2, cur / (nSymbols - i + 1)));
            cur = Math.Max(0, cur - step);
            cdf[i] = (ushort)cur;
        }
        cdf[nSymbols] = (ushort)count;
        return cdf;
    }

    private static void ScalarUpdateCdf(ushort[] cdf, int val, int nSymbols)
    {
        uint count = cdf[nSymbols];
        int rate = 4 + (int)(count >> 4) + (nSymbols > 2 ? 1 : 0);
        int i = 0;
        for (; i < val; i++)
            cdf[i] = (ushort)(cdf[i] + ((32768 - cdf[i]) >> rate));
        for (; i < nSymbols; i++)
            cdf[i] = (ushort)(cdf[i] - (cdf[i] >> rate));
        cdf[nSymbols] = (ushort)(count + (count < 32 ? 1u : 0u));
    }

    /// <summary>驗證 8-bit 4:2:0 置中色度轉換在各種寬度與奇偶裁切位移下與純量基準完全位元級一致。</summary>
    [TestMethod]
    public void Given_EightBit420Frames_When_ConvertToRgbaInto_Then_MatchesScalarBitExact()
    {
        // Arrange
        bool allMatch = true;

        // Act
        foreach (int w in TestWidths)
        {
            foreach (int cropX in new[] { 0, 1, 2 })
            {
                using Av1FrameBuffer<byte> fb = CreateRandomFrame8(w + cropX + 3, 9, 1, 1, 1000 + (w * 7) + cropX);
                byte[] expected = ScalarConvert420Centered(fb, cropX, cropX & 1, w, 7, 1, false);
                byte[] actual = new byte[w * 7 * 4];
                bool ok = Av1ColorConverter.ConvertToRgbaInto(fb, cropX, cropX & 1, w, 7, 1, 1, 1, false, 0, actual);
                if (!ok || !expected.AsSpan().SequenceEqual(actual))
                {
                    allMatch = false;
                    break;
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 8-bit 與 10/12-bit Identity RGB（含極端 ushort 邊界）轉換與純量基準位元級一致。</summary>
    [TestMethod]
    public void Given_IdentityRgbFrames_When_ConvertToRgbaInto_Then_MatchesScalarBitExact()
    {
        // Arrange
        bool allMatch = true;

        // Act
        foreach (int w in TestWidths)
        {
            using Av1FrameBuffer<byte> fb8 = CreateRandomFrame8(w, 5, 0, 0, 2000 + w);
            byte[] actual8 = new byte[w * 5 * 4];
            Av1ColorConverter.ConvertToRgbaInto(fb8, 0, 0, w, 5, 1, 13, 0, true, 0, actual8);
            for (int y = 0; y < 5 && allMatch; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int di = ((y * w) + x) * 4;
                    byte g = fb8.PlaneY.Span[fb8.PlaneY.OriginOffset + (y * fb8.PlaneY.Stride) + x];
                    byte b = fb8.PlaneU!.Span[fb8.PlaneU.OriginOffset + (y * fb8.PlaneU.Stride) + x];
                    byte r = fb8.PlaneV!.Span[fb8.PlaneV.OriginOffset + (y * fb8.PlaneV.Stride) + x];
                    if (actual8[di] != r || actual8[di + 1] != g || actual8[di + 2] != b || actual8[di + 3] != 255)
                        allMatch = false;
                }
            }

            foreach (int bd in new[] { 10, 12 })
            {
                int shift = bd - 8;
                int half = 1 << (shift - 1);
                using Av1FrameBuffer<ushort> fb16 = CreateRandomFrame16(w, 5, 0, 0, bd, 3000 + (w * 3) + bd, includeExtreme: true);
                byte[] actual16 = new byte[w * 5 * 4];
                Av1ColorConverter.ConvertToRgbaInto(fb16, 0, 0, w, 5, 1, 13, 0, true, 0, actual16);
                for (int y = 0; y < 5 && allMatch; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int di = ((y * w) + x) * 4;
                        int g = Math.Clamp((fb16.PlaneY.Span[fb16.PlaneY.OriginOffset + (y * fb16.PlaneY.Stride) + x] + half) >> shift, 0, 255);
                        int b = Math.Clamp((fb16.PlaneU!.Span[fb16.PlaneU.OriginOffset + (y * fb16.PlaneU.Stride) + x] + half) >> shift, 0, 255);
                        int r = Math.Clamp((fb16.PlaneV!.Span[fb16.PlaneV.OriginOffset + (y * fb16.PlaneV.Stride) + x] + half) >> shift, 0, 255);
                        if (actual16[di] != r || actual16[di + 1] != g || actual16[di + 2] != b || actual16[di + 3] != 255)
                            allMatch = false;
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 8-bit 4:4:4 與 10/12-bit 4:2:0 / 4:4:4 YCbCr 轉換與純量基準完全位元級一致。</summary>
    [TestMethod]
    public void Given_FullChromaAndHbdFrames_When_ConvertToRgbaInto_Then_MatchesScalarBitExact()
    {
        // Arrange
        bool allMatch = true;

        // Act
        foreach (int w in TestWidths)
        {
            using Av1FrameBuffer<byte> fb444 = CreateRandomFrame8(w, 5, 0, 0, 4000 + w);
            byte[] exp444 = ScalarConvert444(fb444, 0, 0, w, 5, 1, false);
            byte[] act444 = new byte[w * 5 * 4];
            Av1ColorConverter.ConvertToRgbaInto(fb444, 0, 0, w, 5, 1, 1, 1, false, 0, act444);
            if (!exp444.AsSpan().SequenceEqual(act444)) allMatch = false;

            foreach (int bd in new[] { 10, 12 })
            {
                using Av1FrameBuffer<ushort> hbd444 = CreateRandomFrame16(w, 5, 0, 0, bd, 5000 + (w * 5) + bd);
                byte[] expH444 = ScalarConvert444(hbd444, 0, 0, w, 5, 9, true);
                byte[] actH444 = new byte[w * 5 * 4];
                Av1ColorConverter.ConvertToRgbaInto(hbd444, 0, 0, w, 5, 9, 16, 9, true, 0, actH444);
                if (!expH444.AsSpan().SequenceEqual(actH444)) allMatch = false;

                foreach (int cropX in new[] { 0, 1, 2 })
                {
                    using Av1FrameBuffer<ushort> hbd420 = CreateRandomFrame16(w + cropX + 3, 7, 1, 1, bd, 6000 + (w * 7) + bd + cropX);
                    byte[] expH420 = ScalarConvert420Centered(hbd420, cropX, cropX & 1, w, 5, 9, false);
                    byte[] actH420 = new byte[w * 5 * 4];
                    Av1ColorConverter.ConvertToRgbaInto(hbd420, cropX, cropX & 1, w, 5, 9, 16, 9, false, 0, actH420);
                    if (!expH420.AsSpan().SequenceEqual(actH420)) allMatch = false;
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證輸出緩衝區過小時 ConvertToRgbaInto 安全回傳 false 且不越界寫入。</summary>
    [TestMethod]
    public void Given_ShortOutputBuffer_When_ConvertToRgbaInto_Then_ReturnsFalse()
    {
        // Arrange
        using Av1FrameBuffer<byte> fb = CreateRandomFrame8(16, 8, 1, 1, 7001);
        byte[] tooSmall = new byte[(16 * 8 * 4) - 1];

        // Act
        bool ok = Av1ColorConverter.ConvertToRgbaInto(fb, 0, 0, 16, 8, 1, 1, 1, false, 0, tooSmall);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證暖機後 Av1ColorConverter.ConvertToRgbaInto 零託管堆積配置。</summary>
    [TestMethod]
    public void Given_WarmedUp420Frame_When_ConvertToRgbaInto_Then_AllocatesZeroBytes()
    {
        // Arrange
        using Av1FrameBuffer<byte> fb = CreateRandomFrame8(64, 16, 1, 1, 7002);
        byte[] dst = new byte[64 * 16 * 4];
        Av1ColorConverter.ConvertToRgbaInto(fb, 0, 0, 64, 16, 1, 1, 1, false, 0, dst);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = Av1ColorConverter.ConvertToRgbaInto(fb, 0, 0, 64, 16, 1, 1, 1, false, 0, dst);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok && allocated == 0L);
    }

    /// <summary>驗證 Av1MsacEncoder 與 Av1MsacDecoder 在符號數 1..15 與 CDF 更新開關下完整往返位元級一致。</summary>
    [TestMethod]
    public void Given_RandomSymbols1To15_When_MsacRoundTrip_Then_MatchesExactSymbolsAndCdfs()
    {
        // Arrange
        var rng = new Random(8001);
        bool allMatch = true;

        // Act
        foreach (bool allowUpdate in new[] { true, false })
        {
            for (int nSym = 1; nSym <= 15; nSym++)
            {
                ushort[] encCdf = MakeValidCdf(nSym, rng, rng.Next(0, 33));
                ushort[] decCdf = (ushort[])encCdf.Clone();
                int[] symbols = new int[40];
                var enc = new Av1MsacEncoder(allowUpdate);
                for (int i = 0; i < symbols.Length; i++)
                {
                    symbols[i] = rng.Next(0, nSym + 1);
                    enc.WriteSymbolAdapt(encCdf, symbols[i], nSym);
                }
                byte[] bitstream = enc.Flush();

                var dec = new Av1MsacDecoder(bitstream, allowUpdate);
                for (int i = 0; i < symbols.Length; i++)
                {
                    int got = dec.ReadSymbolAdapt(decCdf, nSym);
                    if (got != symbols[i])
                        allMatch = false;
                }
                if (!encCdf.AsSpan().SequenceEqual(decCdf))
                    allMatch = false;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 ReadHiTok 與 UpdateCdfSimd 對全範圍參數與純量參考完全位元級一致。</summary>
    [TestMethod]
    public void Given_HiTokAndAllCdfUpdateCases_When_Executed_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(8002);
        bool allMatch = true;

        // Act
        for (int nSym = 1; nSym <= 7; nSym++)
        {
            foreach (int count in new[] { 0, 15, 16, 31, 32 })
            {
                ushort[] baseCdf = MakeValidCdf(nSym, rng, count);
                for (int val = 0; val <= nSym; val++)
                {
                    ushort[] simdCdf = (ushort[])baseCdf.Clone();
                    ushort[] scalarCdf = (ushort[])baseCdf.Clone();
                    Av1MsacEncoder.UpdateCdfSimd(simdCdf, val, nSym);
                    ScalarUpdateCdf(scalarCdf, val, nSym);
                    if (!simdCdf.AsSpan().SequenceEqual(scalarCdf))
                        allMatch = false;
                }
            }
        }

        ushort[] encHi = MakeValidCdf(3, rng, 0);
        ushort[] decHi = (ushort[])encHi.Clone();
        int[] toks = [3, 4, 5, 6, 7, 10, 14, 15];
        var enc = new Av1MsacEncoder(true);
        foreach (int t in toks) enc.WriteHiTok(encHi, t);
        byte[] bs = enc.Flush();
        var dec = new Av1MsacDecoder(bs, true);
        foreach (int t in toks)
        {
            if (dec.ReadHiTok(decHi) != t)
                allMatch = false;
        }
        if (!encHi.AsSpan().SequenceEqual(decHi)) allMatch = false;

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證暖機後 MSAC 解碼與 CDF 更新熱路徑零託管堆積配置。</summary>
    [TestMethod]
    public void Given_WarmedUpMsacStream_When_ReadSymbolsAndUpdateCdf_Then_AllocatesZeroBytes()
    {
        // Arrange
        var rng = new Random(8003);
        ushort[] encCdf3 = MakeValidCdf(3, rng, 0);
        ushort[] encCdf12 = MakeValidCdf(12, rng, 0);
        var enc = new Av1MsacEncoder(true);
        for (int i = 0; i < 16; i++)
        {
            enc.WriteSymbolAdapt(encCdf3, i & 3, 3);
            enc.WriteSymbolAdapt(encCdf12, i % 13, 12);
        }
        byte[] bs = enc.Flush();
        ushort[] decCdf3 = MakeValidCdf(3, new Random(8003), 0);
        ushort[] decCdf12 = MakeValidCdf(12, new Random(8003), 0);
        ushort[] updCdf = MakeValidCdf(6, rng, 8);
        var warm = new Av1MsacDecoder(bs, true);
        _ = warm.ReadSymbolAdapt(decCdf3, 3);
        _ = warm.ReadSymbolAdapt(decCdf12, 12);
        Av1MsacEncoder.UpdateCdfSimd(updCdf, 2, 6);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        var dec = new Av1MsacDecoder(bs, true);
        int s3 = dec.ReadSymbolAdapt(decCdf3, 3);
        int s12 = dec.ReadSymbolAdapt(decCdf12, 12);
        Av1MsacEncoder.UpdateCdfSimd(updCdf, 3, 6);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(s3 >= 0 && s12 >= 0 && allocated == 0L);
    }

    /// <summary>驗證幀內預測 Paeth / Smooth / SmoothV / SmoothH 在全區塊尺寸下與純量基準完全位元級一致。</summary>
    [TestMethod]
    public void Given_RandomEdgesAndBlockSizes_When_PredictPaethAndSmooth_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(9001);
        int[] edge = new int[257];
        for (int i = 0; i < edge.Length; i++) edge[i] = rng.Next(256);
        const int tl = 128;
        bool allMatch = true;

        // Act
        foreach (var (w, h) in BlockSizes)
        {
            byte[] dst = new byte[w * h];
            ReadOnlySpan<byte> wH = Av1Tables.SmWeights.Slice(w, w);
            ReadOnlySpan<byte> wV = Av1Tables.SmWeights.Slice(h, h);
            int right = edge[tl + w], bottom = edge[tl - h];

            Av1IntraPrediction.Predict(dst, 0, w, edge, tl, w, h, Av1IntraPrediction.ModePaeth, 0, w, h, 8, false, false);
            for (int y = 0; y < h && allMatch; y++)
            {
                int left = edge[tl - 1 - y];
                for (int x = 0; x < w; x++)
                {
                    int top = edge[tl + 1 + x], tlV = edge[tl];
                    int bp = left + top - tlV;
                    int dl = Math.Abs(left - bp), dt = Math.Abs(top - bp), dtl = Math.Abs(tlV - bp);
                    byte exp = (byte)(dl <= dt && dl <= dtl ? left : (dt <= dtl ? top : tlV));
                    if (dst[(y * w) + x] != exp) allMatch = false;
                }
            }

            Av1IntraPrediction.Predict(dst, 0, w, edge, tl, w, h, Av1IntraPrediction.ModeSmooth, 0, w, h, 8, false, false);
            for (int y = 0; y < h && allMatch; y++)
            {
                int wv = wV[y], iwv = 256 - wv, left = edge[tl - 1 - y];
                for (int x = 0; x < w; x++)
                {
                    int wh = wH[x];
                    byte exp = (byte)(((wv * edge[tl + 1 + x]) + (iwv * bottom) + (wh * left) + ((256 - wh) * right) + 256) >> 9);
                    if (dst[(y * w) + x] != exp) allMatch = false;
                }
            }

            Av1IntraPrediction.Predict(dst, 0, w, edge, tl, w, h, Av1IntraPrediction.ModeSmoothV, 0, w, h, 8, false, false);
            for (int y = 0; y < h && allMatch; y++)
            {
                int wv = wV[y], iwv = 256 - wv;
                for (int x = 0; x < w; x++)
                {
                    byte exp = (byte)(((wv * edge[tl + 1 + x]) + (iwv * bottom) + 128) >> 8);
                    if (dst[(y * w) + x] != exp) allMatch = false;
                }
            }

            Av1IntraPrediction.Predict(dst, 0, w, edge, tl, w, h, Av1IntraPrediction.ModeSmoothH, 0, w, h, 8, false, false);
            for (int y = 0; y < h && allMatch; y++)
            {
                int left = edge[tl - 1 - y];
                for (int x = 0; x < w; x++)
                {
                    int wh = wH[x];
                    byte exp = (byte)(((wh * left) + ((256 - wh) * right) + 128) >> 8);
                    if (dst[(y * w) + x] != exp) allMatch = false;
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 CfL PredictCfl 與 BuildCflAc 在不同取樣格式與 alpha 下與純量基準完全位元級一致。</summary>
    [TestMethod]
    public void Given_RandomLumaAndAlpha_When_BuildCflAcAndPredictCfl_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(9002);
        int[] edge = new int[257];
        for (int i = 0; i < edge.Length; i++) edge[i] = rng.Next(256);
        byte[] yPlane = new byte[64 * 64];
        rng.NextBytes(yPlane);
        bool allMatch = true;

        // Act
        foreach (var (ssX, ssY) in new[] { (1, 1), (1, 0), (0, 1), (0, 0) })
        {
            foreach (var (cw, ch) in new[] { (4, 4), (8, 8), (16, 16) })
            {
                short[] ac = new short[cw * ch];
                Av1IntraPrediction.BuildCflAc(ac, yPlane, 0, 64, 0, 0, cw, ch, ssX, ssY);
                short[] expAc = new short[cw * ch];
                int shift = 1 + (ssY == 0 ? 1 : 0) + (ssX == 0 ? 1 : 0);
                int sum = (1 << (Av1Constants.FloorLog2(cw) + Av1Constants.FloorLog2(ch))) >> 1;
                for (int y = 0; y < ch; y++)
                {
                    for (int x = 0; x < cw; x++)
                    {
                        int ys = y << ssY, xs = x << ssX;
                        int s = yPlane[(ys * 64) + xs];
                        if (ssX != 0) s += yPlane[(ys * 64) + xs + 1];
                        if (ssY != 0)
                        {
                            s += yPlane[((ys + 1) * 64) + xs];
                            if (ssX != 0) s += yPlane[((ys + 1) * 64) + xs + 1];
                        }
                        expAc[(y * cw) + x] = (short)(s << shift);
                        sum += expAc[(y * cw) + x];
                    }
                }
                int avg = sum >> (Av1Constants.FloorLog2(cw) + Av1Constants.FloorLog2(ch));
                for (int i = 0; i < expAc.Length; i++) expAc[i] = (short)(expAc[i] - avg);
                if (!ac.AsSpan().SequenceEqual(expAc)) allMatch = false;

                byte[] dst = new byte[cw * ch];
                foreach (int alpha in new[] { -16, -5, 0, 5, 16 })
                {
                    Av1IntraPrediction.PredictCfl(dst, 0, cw, edge, 128, cw, ch, Av1IntraPrediction.ModeDc128, ac, alpha, 8);
                    for (int i = 0; i < dst.Length; i++)
                    {
                        int diff = alpha * ac[i];
                        int mag = (Math.Abs(diff) + 32) >> 6;
                        byte exp = (byte)Math.Clamp(diff < 0 ? 128 - mag : 128 + mag, 0, 255);
                        if (dst[i] != exp) allMatch = false;
                    }
                }
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證方向性預測 Z1 / Z2 在多尺寸與邊界濾波組合下與 16-bit（同純量演算法）參考完全一致。</summary>
    [TestMethod]
    public void Given_DirectionalAnglesAndSizes_When_PredictZ1AndZ2_Then_MatchesScalarReferenceBitExact()
    {
        // Arrange
        var rng = new Random(9003);
        int[] edge = new int[257];
        for (int i = 0; i < edge.Length; i++) edge[i] = rng.Next(256);
        bool allMatch = true;

        // Act
        foreach (var (w, h) in BlockSizes)
        {
            byte[] dst8 = new byte[w * h];
            ushort[] dst16 = new ushort[w * h];
            foreach (int angle in new[] { 45, 58, 67, 81 })
            {
                Av1IntraPrediction.Predict(dst8, 0, w, edge, 128, w, h, Av1IntraPrediction.ModeZ1, angle, w, h, 8, false, true);
                Av1IntraPrediction.Predict(dst16, 0, w, edge, 128, w, h, Av1IntraPrediction.ModeZ1, angle, w, h, 8, false, true);
                for (int i = 0; i < dst8.Length; i++)
                    if (dst8[i] != dst16[i]) allMatch = false;
            }
            foreach (int angle in new[] { 99, 113, 135, 157, 171 })
            {
                Av1IntraPrediction.Predict(dst8, 0, w, edge, 128, w, h, Av1IntraPrediction.ModeZ2, angle, w, h, 8, false, true);
                Av1IntraPrediction.Predict(dst16, 0, w, edge, 128, w, h, Av1IntraPrediction.ModeZ2, angle, w, h, 8, false, true);
                for (int i = 0; i < dst8.Length; i++)
                    if (dst8[i] != dst16[i]) allMatch = false;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證暖機後 Av1IntraPrediction 主要向量化預測路徑零託管堆積配置。</summary>
    [TestMethod]
    public void Given_WarmedUpIntraBlock_When_PredictPaethSmoothDirectionalAndCfl_Then_AllocatesZeroBytes()
    {
        // Arrange
        var rng = new Random(9004);
        int[] edge = new int[257];
        for (int i = 0; i < edge.Length; i++) edge[i] = rng.Next(256);
        byte[] dst = new byte[32 * 32];
        byte[] yPlane = new byte[64 * 64];
        short[] ac = new short[32 * 32];
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModePaeth, 0, 32, 32, 8, false, false);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeSmooth, 0, 32, 32, 8, false, false);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeZ1, 67, 32, 32, 8, false, true);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeZ2, 135, 32, 32, 8, false, true);
        Av1IntraPrediction.BuildCflAc(ac, yPlane, 0, 64, 0, 0, 32, 32, 1, 1);
        Av1IntraPrediction.PredictCfl(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeDc, ac, 8, 8);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModePaeth, 0, 32, 32, 8, false, false);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeSmooth, 0, 32, 32, 8, false, false);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeZ1, 67, 32, 32, 8, false, true);
        Av1IntraPrediction.Predict(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeZ2, 135, 32, 32, 8, false, true);
        Av1IntraPrediction.BuildCflAc(ac, yPlane, 0, 64, 0, 0, 32, 32, 1, 1);
        Av1IntraPrediction.PredictCfl(dst, 0, 32, edge, 128, 32, 32, Av1IntraPrediction.ModeDc, ac, 8, 8);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(allocated == 0L);
    }
}
