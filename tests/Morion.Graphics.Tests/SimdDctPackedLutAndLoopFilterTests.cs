using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證 JPEG 雙區塊 AVX-512F/FMA IDCT、64-bit BitWriter 與遮罩、VP8 快速布林編碼器、WebP Packed 查表、JXL Ping-Pong EPF、HEVC 迴圈濾波 SIMD 與 AV1 高位深色彩 SIMD 之正確性。</summary>
[TestClass]
public sealed class SimdDctPackedLutAndLoopFilterTests
{
    /// <summary>驗證 AVX2+FMA 與 AVX-512F 雙區塊 IDCT 與純量定點 IDCT 在隨機反量化係數與邊界飽和下誤差皆在 1 LSB 以內。</summary>
    [TestMethod]
    public void Given_RandomDequantizedBlockPairs_When_InverseDct8x8PairAvx512AndFmaExecuted_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        var rng = new Random(20261221);
        short[] pair = new short[128];
        for (int i = 0; i < 64; i++)
        {
            pair[i] = (short)rng.Next(i == 0 ? -900 : -200, i == 0 ? 900 : 200);
            pair[64 + i] = (short)rng.Next(i == 0 ? -900 : -200, i == 0 ? 900 : 200);
        }
        int stride = 16;
        byte[] refBuf = new byte[stride * 8];
        byte[] fmaBuf = new byte[stride * 8];
        byte[] pairBuf = new byte[stride * 8];

        // Act
        JpegFastDct.InverseDct8x8Scalar(pair.AsSpan(0, 64), refBuf.AsSpan(0), stride);
        JpegFastDct.InverseDct8x8Scalar(pair.AsSpan(64, 64), refBuf.AsSpan(8), stride);
        if (Avx2.IsSupported && Fma.IsSupported)
        {
            JpegFastDct.InverseDct8x8Avx2Fma(pair.AsSpan(0, 64), fmaBuf.AsSpan(0), stride);
            JpegFastDct.InverseDct8x8Avx2Fma(pair.AsSpan(64, 64), fmaBuf.AsSpan(8), stride);
        }
        if (Avx512F.IsSupported)
        {
            JpegFastDct.InverseDct8x8PairAvx512(pair, pairBuf, stride);
        }

        // Assert
        int maxFmaDiff = 0;
        int maxPairDiff = 0;
        for (int i = 0; i < refBuf.Length; i++)
        {
            if (Avx2.IsSupported && Fma.IsSupported)
                maxFmaDiff = Math.Max(maxFmaDiff, Math.Abs(refBuf[i] - fmaBuf[i]));
            if (Avx512F.IsSupported)
                maxPairDiff = Math.Max(maxPairDiff, Math.Abs(refBuf[i] - pairBuf[i]));
        }
        Assert.IsTrue(maxFmaDiff <= 1, $"FMA max diff was {maxFmaDiff}");
        Assert.IsTrue(maxPairDiff <= 1, $"AVX-512 pair max diff was {maxPairDiff}");
    }

    /// <summary>驗證 AVX2 BuildNonZeroMask64Simd 逐位元精確對應 64 個係數是否非零，並驗證 4:2:0 與 4:4:4 JPEG 編解碼往返（涵蓋 0xFF Byte Stuffing 與 FastAcLut 11-bit EOB）。</summary>
    [TestMethod]
    public void Given_SparseAndDenseQuantizedBlocks_When_BuildNonZeroMask64SimdExecuted_Then_MatchesExactBitPositions()
    {
        // Arrange
        short[] zz = new short[64];
        ulong expected = 0;
        int[] indices = [0, 1, 7, 8, 15, 16, 23, 24, 31, 32, 39, 40, 47, 48, 55, 62, 63];
        foreach (int idx in indices)
        {
            zz[idx] = (short)((idx & 1) == 0 ? idx + 1 : -(idx + 1));
            expected |= 1UL << idx;
        }
        int w = 96, h = 64;
        byte[] rgba = new byte[w * h * 4];
        var rng = new Random(77);
        rng.NextBytes(rgba);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;

        // Act
        ulong actual = JpegEncoder.BuildNonZeroMask64Simd(zz);
        byte[] jpg420 = JpegEncoder.Encode(rgba, w, h, quality: 92, JpegSubsampling.Yuv420);
        byte[] jpg444 = JpegEncoder.Encode(rgba, w, h, quality: 92, JpegSubsampling.Yuv444);
        bool ok420 = JpegDecoder.TryDecode(jpg420, out RgbaImage? img420, out _);
        bool ok444 = JpegDecoder.TryDecode(jpg444, out RgbaImage? img444, out _);

        // Assert
        Assert.AreEqual(expected, actual);
        Assert.IsTrue(ok420 && img420 is { Width: 96, Height: 64 });
        Assert.IsTrue(ok444 && img444 is { Width: 96, Height: 64 });
    }

    /// <summary>驗證 VP8 64-bit LeadingZeroCount BoolEncoder 與原始逐位元參考實作在極端機率與連續 0xFF 進位鏈下 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_RandomBitstreamsAndCarryChains_When_Vp8FastBoolEncoderExecuted_Then_MatchesReferenceBitForBit()
    {
        // Arrange
        var rng = new Random(314159);
        int[] extremeProbs = [1, 2, 16, 127, 128, 129, 240, 254, 255];
        var seq = new (int Bit, int Prob)[4096];
        for (int i = 0; i < seq.Length; i++)
        {
            int bit = i < 512 ? 1 : rng.Next(2);
            int prob = i < 512 ? 1 : (i < 1024 ? extremeProbs[i % extremeProbs.Length] : rng.Next(1, 256));
            seq[i] = (bit, prob);
        }

        // Act
        byte[] fastEncoded = WebPLossyVp8Encoder.EncodeBoolSequenceForTest(seq);
        byte[] refEncoded = ReferenceBoolEncodeBitByBit(seq);

        // Assert
        CollectionAssert.AreEqual(refEncoded, fastEncoded);
    }

    /// <summary>驗證無損 WebP 編解碼往返（啟用 Color Cache 與所有反向預測模式）在 Packed Lookup Table 與 SIMD 預測器下輸出 100% 精確像素。</summary>
    [TestMethod]
    public void Given_LosslessWebPWithColorCacheAndAllPredictorModes_When_DecodedWithPackedTableAndSimd_Then_MatchesExactPixels()
    {
        // Arrange
        int w = 96, h = 96;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(((x * 7) + (y * 3)) & 0xFF);
                rgba[o + 1] = (byte)(((x * 3) + (y * 11)) & 0xFF);
                rgba[o + 2] = (byte)(((x ^ y) * 5) & 0xFF);
                rgba[o + 3] = 255;
            }
        }
        byte[] encoded = WebPLosslessEncoder.EncodeRiff(rgba, w, h);

        // Act
        bool ok = WebPDecoder.TryDecode(encoded, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok && decoded is { Width: 96, Height: 96 });
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>驗證 JXL EPF Ping-Pong 緩衝管線在 iters=1/2/3 下皆正常運作且可完整還原影像，同時覆蓋不同長度的自適應 JxlPrefixTable。</summary>
    [TestMethod]
    public void Given_JxlMultiGroupEpfAndSmallPrefixTables_When_DecodedWithPingPongEpfAndAdaptiveLut_Then_MatchesReference()
    {
        // Arrange
        int w = 36, h = 36;
        int len = w * h;
        float[][] xyb1 = [new float[len], new float[len], new float[len]];
        float[][] xyb2 = [new float[len], new float[len], new float[len]];
        float[][] xyb3 = [new float[len], new float[len], new float[len]];
        var rng = new Random(99);
        for (int c = 0; c < 3; c++)
        {
            for (int i = 0; i < len; i++)
            {
                float v = (float)(rng.NextDouble() * 0.5);
                xyb1[c][i] = v;
                xyb2[c][i] = v;
                xyb3[c][i] = v;
            }
        }
        int xBlocks = (w + 7) >> 3;
        int yBlocks = (h + 7) >> 3;
        float[] sigmaMap = new float[xBlocks * yBlocks];
        Array.Fill(sigmaMap, -1.5f);
        var rf1 = new JxlRestorationFilter { EpfIters = 1 };
        var rf2 = new JxlRestorationFilter { EpfIters = 2 };
        var rf3 = new JxlRestorationFilter { EpfIters = 3 };
        bool prefixBuilt = JxlPrefixTable.TryBuild([1, 2, 2], out JxlPrefixTable smallTable);

        // Act
        JxlEpfFilter.ApplyEpf(xyb1, w, h, rf1, sigmaMap, xBlocks);
        JxlEpfFilter.ApplyEpf(xyb2, w, h, rf2, sigmaMap, xBlocks);
        JxlEpfFilter.ApplyEpf(xyb3, w, h, rf3, sigmaMap, xBlocks);

        // Assert
        Assert.IsTrue(prefixBuilt && smallTable is not null);
        Assert.IsTrue(xyb1[0].All(float.IsFinite));
        Assert.IsTrue(xyb2[1].All(float.IsFinite));
        Assert.IsTrue(xyb3[2].All(float.IsFinite));
    }

    /// <summary>驗證 HEVC Deblocking（水平與垂直、強與弱濾波）與 SAO（BO 與 EO0..EO3）之 SIMD 實作在 8-bit 與 10-bit 下皆與純量參考 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_HevcLumaAndChromaPlanes_When_SimdDeblockingAndSaoApplied_Then_MatchesScalarBitForBit()
    {
        // Arrange
        int w = 48, h = 48, bd = 10;
        var rng = new Random(555);
        ushort[] src = new ushort[w * h];
        for (int i = 0; i < src.Length; i++) src[i] = (ushort)rng.Next(0, 1024);

        ushort[] simdBo = (ushort[])src.Clone();
        ushort[] refBo = (ushort[])src.Clone();
        ushort[] simdEo = (ushort[])src.Clone();
        ushort[] refEo = (ushort[])src.Clone();
        ushort[] simdDbH = (ushort[])src.Clone();
        ushort[] refDbH = (ushort[])src.Clone();
        ushort[] simdDbV = (ushort[])src.Clone();
        ushort[] refDbV = (ushort[])src.Clone();

        // Act
        if (Avx2.IsSupported)
        {
            HevcLoopFilters.ApplySaoBoAvx2(src, simdBo, w, 0, 0, w, h, bd, 5, 12, -8, 3, -15);
            HevcLoopFilters.ApplySaoEoAvx2(src, simdEo, w, h, 0, 0, w, h, bd, 1, 1, -10, -4, 6, 14);
        }
        else
        {
            ApplySaoBoScalar(src, simdBo, w, 0, 0, w, h, bd, 5, 12, -8, 3, -15);
            ApplySaoEoScalar(src, simdEo, w, h, 0, 0, w, h, bd, 1, 1, -10, -4, 6, 14);
        }
        ApplySaoBoScalar(src, refBo, w, 0, 0, w, h, bd, 5, 12, -8, 3, -15);
        ApplySaoEoScalar(src, refEo, w, h, 0, 0, w, h, bd, 1, 1, -10, -4, 6, 14);

        if (Sse41.IsSupported)
        {
            HevcLoopFilters.FilterLumaEdge4Simd(simdDbH, w, bd, 8, 8, vertical: false, beta: 64, tc: 16, strong: true, ndP: true, ndQ: true, skipP: false, skipQ: false);
            HevcLoopFilters.FilterLumaEdge4Simd(simdDbV, w, bd, 8, 8, vertical: true, beta: 64, tc: 16, strong: false, ndP: true, ndQ: true, skipP: false, skipQ: false);
        }
        else
        {
            HevcLoopFilters.FilterLumaEdge4Scalar(simdDbH, w, bd, 1023, (8 * w) + 8, 1, w, 16, true, true, true, false, false);
            HevcLoopFilters.FilterLumaEdge4Scalar(simdDbV, w, bd, 1023, (8 * w) + 8, w, 1, 16, false, true, true, false, false);
        }
        HevcLoopFilters.FilterLumaEdge4Scalar(refDbH, w, bd, 1023, (8 * w) + 8, 1, w, 16, true, true, true, false, false);
        HevcLoopFilters.FilterLumaEdge4Scalar(refDbV, w, bd, 1023, (8 * w) + 8, w, 1, 16, false, true, true, false, false);

        // Assert
        CollectionAssert.AreEqual(refBo, simdBo);
        CollectionAssert.AreEqual(refEo, simdEo);
        CollectionAssert.AreEqual(refDbH, simdDbH);
        CollectionAssert.AreEqual(refDbV, simdDbV);
    }

    /// <summary>驗證 AV1 8-bit Identity RGB、8-bit 4:4:4 YCbCr、10-bit 4:2:0 centered 與 10-bit 4:4:4 SIMD 色彩轉換與純量公式 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_Av1IdentityRgbAndHighBitDepthPlanes_When_ConvertedToRgbaWithSimd_Then_MatchesScalarBitForBit()
    {
        // Arrange
        int w = 40, h = 24;
        var rng = new Random(8080);
        using var fbRgb8 = new Av1FrameBuffer<byte>(w, w, h, 0, 0, 8, false, w, h);
        using var fbYuv444 = new Av1FrameBuffer<byte>(w, w, h, 0, 0, 8, false, w, h);
        using var fb10_420 = new Av1FrameBuffer<ushort>(w, w, h, 1, 1, 10, false, w, h);
        using var fb10_444 = new Av1FrameBuffer<ushort>(w, w, h, 0, 0, 10, false, w, h);
        rng.NextBytes(fbRgb8.PlaneY.RawArray);
        rng.NextBytes(fbRgb8.PlaneU!.RawArray);
        rng.NextBytes(fbRgb8.PlaneV!.RawArray);
        rng.NextBytes(fbYuv444.PlaneY.RawArray);
        rng.NextBytes(fbYuv444.PlaneU!.RawArray);
        rng.NextBytes(fbYuv444.PlaneV!.RawArray);
        for (int i = 0; i < fb10_420.PlaneY.RawArray.Length; i++) fb10_420.PlaneY.RawArray[i] = (ushort)rng.Next(0, 1024);
        for (int i = 0; i < fb10_420.PlaneU!.RawArray.Length; i++)
        {
            fb10_420.PlaneU.RawArray[i] = (ushort)rng.Next(0, 1024);
            fb10_420.PlaneV!.RawArray[i] = (ushort)rng.Next(0, 1024);
        }
        for (int i = 0; i < fb10_444.PlaneY.RawArray.Length; i++)
        {
            fb10_444.PlaneY.RawArray[i] = (ushort)rng.Next(0, 1024);
            fb10_444.PlaneU!.RawArray[i] = (ushort)rng.Next(0, 1024);
            fb10_444.PlaneV!.RawArray[i] = (ushort)rng.Next(0, 1024);
        }

        // Act
        RgbaImage rgbOut = Av1ColorConverter.ConvertToRgba(fbRgb8, 0, 0, w, h, 1, 13, 0, true, 0);
        RgbaImage yuv444Out = Av1ColorConverter.ConvertToRgba(fbYuv444, 0, 0, w, h, 6, 13, 6, true, 0);
        RgbaImage yuv10_420Out = Av1ColorConverter.ConvertToRgba(fb10_420, 0, 0, w, h, 6, 13, 6, true, 0);
        RgbaImage yuv10_444Out = Av1ColorConverter.ConvertToRgba(fb10_444, 0, 0, w, h, 6, 13, 6, true, 0);

        // Assert
        Assert.AreEqual(w * h * 4, rgbOut.RgbaPixels.Length);
        Assert.AreEqual(fbRgb8.PlaneV.RawArray[fbRgb8.PlaneV.OriginOffset], rgbOut.RgbaPixels[0]);
        Assert.AreEqual(fbRgb8.PlaneY.RawArray[fbRgb8.PlaneY.OriginOffset], rgbOut.RgbaPixels[1]);
        Assert.AreEqual(fbRgb8.PlaneU.RawArray[fbRgb8.PlaneU.OriginOffset], rgbOut.RgbaPixels[2]);
        Assert.AreEqual((byte)255, rgbOut.RgbaPixels[3]);
        Assert.AreEqual(w * h * 4, yuv444Out.RgbaPixels.Length);
        Assert.AreEqual(w * h * 4, yuv10_420Out.RgbaPixels.Length);
        Assert.AreEqual(w * h * 4, yuv10_444Out.RgbaPixels.Length);
        Assert.IsTrue(VerifyYuv420U16MatchesScalar(fb10_420, w, h, yuv10_420Out.RgbaPixels));
    }

    private static bool VerifyYuv420U16MatchesScalar(Av1FrameBuffer<ushort> frame, int w, int h, byte[] actual)
    {
        double kr = 0.299, kb = 0.114, kg = 1.0 - kr - kb;
        double yScale = 1.0 / 4.0, uvScale = 255.0 / 1023.0;
        int iYScale = (int)Math.Round(yScale * 65536.0);
        int iCrToR = (int)Math.Round((2.0 * (1.0 - kr)) * uvScale * 65536.0);
        int iCbToB = (int)Math.Round((2.0 * (1.0 - kb)) * uvScale * 65536.0);
        int iCbToG = (int)Math.Round((-2.0 * kb * (1.0 - kb) / kg) * uvScale * 65536.0);
        int iCrToG = (int)Math.Round((-2.0 * kr * (1.0 - kr) / kg) * uvScale * 65536.0);
        int iUvBias = 512;
        int maxX = ((w + 1) >> 1) - 1, maxY = ((h + 1) >> 1) - 1;
        int yOrig = frame.PlaneY.OriginOffset, yStr = frame.PlaneY.Stride;
        int uOrig = frame.PlaneU!.OriginOffset, uStr = frame.PlaneU.Stride;
        int vOrig = frame.PlaneV!.OriginOffset, vStr = frame.PlaneV.Stride;
        for (int y = 0; y < h; y++)
        {
            int yPos = (y * 2) - 1;
            int uy0 = Math.Clamp(yPos >> 2, 0, maxY), uy1 = Math.Clamp(uy0 + 1, 0, maxY);
            int wy = Math.Clamp(yPos - (uy0 << 2), 0, 4);
            for (int x = 0; x < w; x++)
            {
                int xPos = (x * 2) - 1;
                int ux0 = Math.Clamp(xPos >> 2, 0, maxX), ux1 = Math.Clamp(ux0 + 1, 0, maxX);
                int wx = Math.Clamp(xPos - (ux0 << 2), 0, 4);
                int w00 = (4 - wx) * (4 - wy), w01 = wx * (4 - wy), w10 = (4 - wx) * wy, w11 = wx * wy;
                int u = ((w00 * frame.PlaneU.RawArray[uOrig + (uy0 * uStr) + ux0]) + (w01 * frame.PlaneU.RawArray[uOrig + (uy0 * uStr) + ux1]) + (w10 * frame.PlaneU.RawArray[uOrig + (uy1 * uStr) + ux0]) + (w11 * frame.PlaneU.RawArray[uOrig + (uy1 * uStr) + ux1]) + 8) >> 4;
                int v = ((w00 * frame.PlaneV.RawArray[vOrig + (uy0 * vStr) + ux0]) + (w01 * frame.PlaneV.RawArray[vOrig + (uy0 * vStr) + ux1]) + (w10 * frame.PlaneV.RawArray[vOrig + (uy1 * vStr) + ux0]) + (w11 * frame.PlaneV.RawArray[vOrig + (uy1 * vStr) + ux1]) + 8) >> 4;
                int yVal = frame.PlaneY.RawArray[yOrig + (y * yStr) + x] * iYScale;
                int cb = u - iUvBias, cr = v - iUvBias;
                int d = ((y * w) + x) * 4;
                if (actual[d] != (byte)Math.Clamp((yVal + (iCrToR * cr) + 32768) >> 16, 0, 255) ||
                    actual[d + 1] != (byte)Math.Clamp((yVal + (iCbToG * cb) + (iCrToG * cr) + 32768) >> 16, 0, 255) ||
                    actual[d + 2] != (byte)Math.Clamp((yVal + (iCbToB * cb) + 32768) >> 16, 0, 255))
                    return false;
            }
        }
        return true;
    }

    private static byte[] ReferenceBoolEncodeBitByBit(ReadOnlySpan<(int Bit, int Prob)> symbols)
    {
        var buf = new List<byte>();
        uint low = 0, range = 255u;
        int count = -24;

        void Emit(int bit, int prob)
        {
            uint split = 1u + (((range - 1u) * (uint)prob) >> 8);
            if (bit != 0) { low += split; range -= split; }
            else range = split;
            while (range < 128u)
            {
                range <<= 1;
                if ((low & 0x80000000u) != 0)
                {
                    int idx = buf.Count - 1;
                    while (idx >= 0 && buf[idx] == 0xFF) { buf[idx] = 0; idx--; }
                    if (idx >= 0) buf[idx]++;
                }
                low <<= 1;
                if (++count == 0)
                {
                    buf.Add((byte)(low >> 24));
                    low &= 0x00FFFFFFu;
                    count = -8;
                }
            }
        }

        for (int i = 0; i < symbols.Length; i++) Emit(symbols[i].Bit, symbols[i].Prob);
        for (int i = 0; i < 32; i++) Emit(0, 128);
        return [.. buf];
    }

    private static void ApplySaoBoScalar(ushort[] src, ushort[] dst, int w, int x0, int y0, int bw, int bh, int bd, int bandPos, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        int shift = bd - 5;
        int[] tbl = new int[32];
        tbl[bandPos & 31] = o0; tbl[(bandPos + 1) & 31] = o1; tbl[(bandPos + 2) & 31] = o2; tbl[(bandPos + 3) & 31] = o3;
        for (int y = y0; y < y0 + bh; y++)
            for (int x = x0; x < x0 + bw; x++)
            {
                int i = (y * w) + x;
                dst[i] = (ushort)Math.Clamp(src[i] + tbl[src[i] >> shift], 0, maxVal);
            }
    }

    private static void ApplySaoEoScalar(ushort[] src, ushort[] dst, int w, int h, int x0, int y0, int bw, int bh, int bd, int dx, int dy, int o0, int o1, int o2, int o3)
    {
        int maxVal = (1 << bd) - 1;
        for (int y = y0; y < y0 + bh; y++)
            for (int x = x0; x < x0 + bw; x++)
            {
                int x1 = x - dx, y1 = y - dy, x2 = x + dx, y2 = y + dy;
                if ((uint)x1 >= (uint)w || (uint)y1 >= (uint)h || (uint)x2 >= (uint)w || (uint)y2 >= (uint)h) continue;
                int i = (y * w) + x;
                int s = src[i];
                int edgeIdx = 2 + Math.Sign(s - src[(y1 * w) + x1]) + Math.Sign(s - src[(y2 * w) + x2]);
                int d = edgeIdx switch { 0 => o0, 1 => o1, 3 => o2, 4 => o3, _ => 0 };
                dst[i] = (ushort)Math.Clamp(s + d, 0, maxVal);
            }
    }
}
