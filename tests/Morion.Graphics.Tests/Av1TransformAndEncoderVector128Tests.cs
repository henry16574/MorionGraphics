using System.Runtime.Intrinsics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// AV1 正逆變換與幀內編碼器可攜式 <c>Vector128</c> 核心單元測試（位元級一致性、全 19 種 TxSize、邊界寬度、HBD 與零配置）。
/// </summary>
[TestClass]
public sealed class Av1TransformAndEncoderVector128Tests
{
    private static readonly Av1TxSize[] AllTxSizes =
    [
        Av1TxSize.Tx4x4, Av1TxSize.Tx4x8, Av1TxSize.Tx4x16,
        Av1TxSize.Tx8x4, Av1TxSize.Tx8x8, Av1TxSize.Tx8x16, Av1TxSize.Tx8x32,
        Av1TxSize.Tx16x4, Av1TxSize.Tx16x8, Av1TxSize.Tx16x16, Av1TxSize.Tx16x32, Av1TxSize.Tx16x64,
        Av1TxSize.Tx32x8, Av1TxSize.Tx32x16, Av1TxSize.Tx32x32, Av1TxSize.Tx32x64,
        Av1TxSize.Tx64x16, Av1TxSize.Tx64x32, Av1TxSize.Tx64x64
    ];

    private static readonly Av1TxType[] AllSpatialTxTypes =
    [
        Av1TxType.DctDct, Av1TxType.AdstDct, Av1TxType.DctAdst, Av1TxType.AdstAdst,
        Av1TxType.FlipAdstDct, Av1TxType.DctFlipAdst, Av1TxType.FlipAdstFlipAdst,
        Av1TxType.AdstFlipAdst, Av1TxType.FlipAdstAdst, Av1TxType.Idtx,
        Av1TxType.VDct, Av1TxType.HDct, Av1TxType.VAdst, Av1TxType.HAdst,
        Av1TxType.VFlipAdst, Av1TxType.HFlipAdst
    ];

    private static readonly int[] OddWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    private static bool SupportsTxType(Av1TxSize txSize, Av1TxType txType)
    {
        Av1TxDim dim = Av1Tables.TxfmDimensions[(int)txSize];
        int w = dim.W * 4;
        int h = dim.H * 4;
        if (w == 64 || h == 64) return txType == Av1TxType.DctDct;
        if (w == 32 || h == 32)
        {
            return txType is Av1TxType.DctDct or Av1TxType.Idtx or Av1TxType.VDct or Av1TxType.HDct;
        }
        return true;
    }

    private static void DecomposeForTest(Av1TxType t, out Av1InverseTransform.Transform1d h, out Av1InverseTransform.Transform1d v)
    {
        (h, v) = t switch
        {
            Av1TxType.DctDct => (Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct),
            Av1TxType.AdstDct => (Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Adst),
            Av1TxType.DctAdst => (Av1InverseTransform.Transform1d.Adst, Av1InverseTransform.Transform1d.Dct),
            Av1TxType.AdstAdst => (Av1InverseTransform.Transform1d.Adst, Av1InverseTransform.Transform1d.Adst),
            Av1TxType.FlipAdstDct => (Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.FlipAdst),
            Av1TxType.DctFlipAdst => (Av1InverseTransform.Transform1d.FlipAdst, Av1InverseTransform.Transform1d.Dct),
            Av1TxType.FlipAdstFlipAdst => (Av1InverseTransform.Transform1d.FlipAdst, Av1InverseTransform.Transform1d.FlipAdst),
            Av1TxType.AdstFlipAdst => (Av1InverseTransform.Transform1d.FlipAdst, Av1InverseTransform.Transform1d.Adst),
            Av1TxType.FlipAdstAdst => (Av1InverseTransform.Transform1d.Adst, Av1InverseTransform.Transform1d.FlipAdst),
            Av1TxType.Idtx => (Av1InverseTransform.Transform1d.Identity, Av1InverseTransform.Transform1d.Identity),
            Av1TxType.VDct => (Av1InverseTransform.Transform1d.Identity, Av1InverseTransform.Transform1d.Dct),
            Av1TxType.HDct => (Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Identity),
            Av1TxType.VAdst => (Av1InverseTransform.Transform1d.Identity, Av1InverseTransform.Transform1d.Adst),
            Av1TxType.HAdst => (Av1InverseTransform.Transform1d.Adst, Av1InverseTransform.Transform1d.Identity),
            Av1TxType.VFlipAdst => (Av1InverseTransform.Transform1d.Identity, Av1InverseTransform.Transform1d.FlipAdst),
            Av1TxType.HFlipAdst => (Av1InverseTransform.Transform1d.FlipAdst, Av1InverseTransform.Transform1d.Identity),
            _ => (Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct)
        };
    }

    /// <summary>驗證 ForwardWht4x4 Vector128 與標量參考 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_RandomResiduals_When_ForwardWht4x4Vector128_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(101);
        int[] residual = new int[16];
        int[] expected = new int[16];
        int[] actual = new int[16];
        for (int i = 0; i < 16; i++) residual[i] = rng.Next(-255, 256);
        Av1ForwardTransform.ForwardWht4x4Scalar(residual, expected);

        // Act
        Av1ForwardTransform.ForwardWht4x4Vector128(residual, actual);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 ForwardDct Vector128 於方形與矩形尺寸與標量參考誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_SquareAndRectSizes_When_ForwardDctVector128_Then_WithinOneLsbOfScalar()
    {
        // Arrange
        (int W, int H)[] sizes = [(4, 4), (8, 8), (16, 16), (4, 8), (8, 4), (8, 16), (16, 8)];
        var rng = new Random(202);
        int maxDiff = 0;

        // Act
        foreach ((int w, int h) in sizes)
        {
            int n = w * h;
            int[] residual = new int[n];
            int[] expected = new int[n];
            int[] actual = new int[n];
            for (int i = 0; i < n; i++) residual[i] = rng.Next(-255, 256);
            Av1ForwardTransform.ForwardDctScalar(residual, w, h, expected);
            Av1ForwardTransform.ForwardDctVector128(residual, w, h, actual);
            for (int i = 0; i < n; i++)
            {
                int diff = Math.Abs(expected[i] - actual[i]);
                if (diff > maxDiff) maxDiff = diff;
            }
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"ForwardDctVector128 max diff={maxDiff}");
    }

    /// <summary>驗證全 19 種 TxSize 與支援之 TxType 在 Vector128 逆變換路徑下與主派發路徑 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_All19TxSizesAndSupportedTypes_When_InverseTransformVector128_Then_MatchesDispatchBitExact()
    {
        // Arrange
        var rng = new Random(303);
        int[] scratch = new int[64 * 64];
        bool allMatch = true;
        string mismatch = string.Empty;

        // Act
        foreach (Av1TxSize txSize in AllTxSizes)
        {
            Av1TxDim dim = Av1Tables.TxfmDimensions[(int)txSize];
            int w = dim.W * 4, h = dim.H * 4;
            int sw = Math.Min(w, 32), sh = Math.Min(h, 32);
            int stride = w + 13;
            bool isRect2 = (w * 2 == h) || (h * 2 == w);
            int shift = Av1InverseTransform.GetRowShift(txSize);
            int rnd = (1 << shift) >> 1;

            foreach (Av1TxType txType in AllSpatialTxTypes)
            {
                if (!SupportsTxType(txSize, txType)) continue;
                int[] coeffA = new int[sw * sh];
                int[] coeffB = new int[sw * sh];
                for (int i = 0; i < coeffA.Length; i++)
                {
                    int val = (i % 5 == 0) ? rng.Next(-4095, 4096) : rng.Next(-300, 301);
                    coeffA[i] = val;
                    coeffB[i] = val;
                }
                int dstLen = (h * stride) + 7;
                byte[] dstRef = new byte[dstLen];
                byte[] dstV128 = new byte[dstLen];
                for (int i = 0; i < dstLen; i++)
                {
                    byte b = (byte)rng.Next(0, 256);
                    dstRef[i] = b;
                    dstV128[i] = b;
                }

                Av1InverseTransform.AddInverseTransform(dstRef.AsSpan(), 3, stride, coeffA, (sw * sh) - 1, txSize, txType, 8, scratch);
                DecomposeForTest(txType, out var hKind, out var vKind);
                bool handled = false;
                if (w == 4 && h == 4)
                    handled = Av1InverseTransform.TryAddInverseTransform4x4ByteVector128(dstV128, 3, stride, coeffB, shift, rnd, hKind, vKind);
                else if ((w == 4 && (h == 8 || h == 16)) || ((w == 8 || w == 16) && h == 4))
                    handled = Av1InverseTransform.TryAddInverseTransformRect4ByteVector128(dstV128, 3, stride, coeffB, w, h, shift, rnd, isRect2, hKind, vKind);
                else if (w > 32 || h > 32)
                    handled = Av1InverseTransform.TryAddInverseTransformLargeDctByteVector128(dstV128, 3, stride, coeffB, w, h, shift, rnd, isRect2, scratch);
                else
                    handled = Av1InverseTransform.TryAddInverseTransformByteVector128(dstV128, 3, stride, coeffB, w, h, shift, rnd, isRect2, hKind, vKind, scratch);

                bool expectFastHandled = !((w == 16 && h == 64) || (w == 64 && h == 16));
                if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && expectFastHandled && !handled)
                {
                    allMatch = false;
                    mismatch = $"Vector128 did not handle {txSize}/{txType}";
                    break;
                }
                if (handled && !dstRef.AsSpan().SequenceEqual(dstV128))
                {
                    allMatch = false;
                    mismatch = $"Pixel mismatch on {txSize}/{txType}";
                    break;
                }
                if (handled && coeffB.Any(static c => c != 0))
                {
                    allMatch = false;
                    mismatch = $"Coeff not cleared on {txSize}/{txType}";
                    break;
                }
            }
            if (!allMatch) break;
        }

        // Assert
        Assert.IsTrue(allMatch, mismatch);
    }

    /// <summary>驗證極端係數（±20000）與 10/12-bit HBD 以及 4×4 WHT 逆變換位元級正確性。</summary>
    [TestMethod]
    public void Given_ExtremeCoeffsAndHbdAndWht_When_AddInverseTransform_Then_ClampsAndMatchesWithoutOverflow()
    {
        // Arrange
        int[] scratch = new int[32 * 32];
        int[] coeff16 = new int[256];
        for (int i = 0; i < coeff16.Length; i++) coeff16[i] = (i & 1) == 0 ? 20000 : -20000;
        byte[] dst8 = new byte[16 * 16];
        Array.Fill(dst8, (byte)128);
        ushort[] dst10 = new ushort[16 * 16];
        Array.Fill(dst10, (ushort)512);
        int[] coeff10 = (int[])coeff16.Clone();
        int[] whtResidual = new int[16];
        Array.Fill(whtResidual, 1);
        int[] whtCoeff = new int[16];
        Av1ForwardTransform.ForwardWht4x4Scalar(whtResidual, whtCoeff);
        for (int i = 0; i < whtCoeff.Length; i++) whtCoeff[i] <<= 2;
        byte[] dstWht = new byte[16];
        Array.Fill(dstWht, (byte)100);

        // Act
        Av1InverseTransform.AddInverseTransform(dst8.AsSpan(), 0, 16, coeff16, 255, Av1TxSize.Tx16x16, Av1TxType.DctDct, 8, scratch);
        Av1InverseTransform.AddInverseTransform(dst10.AsSpan(), 0, 16, coeff10, 255, Av1TxSize.Tx16x16, Av1TxType.DctDct, 10, scratch);
        Av1InverseTransform.AddInverseTransform(dstWht.AsSpan(), 0, 4, whtCoeff, 15, Av1TxSize.Tx4x4, Av1TxType.WhtWht, 8, scratch);

        // Assert
        Assert.IsTrue(
            dst10.All(static v => v <= 1023) && coeff16.All(static c => c == 0) && dstWht.All(static v => v == 101),
            $"dst10Max={dst10.Max()} coeff16Nz={coeff16.Count(static c => c != 0)} wht0={dstWht[0]}");
    }

    /// <summary>驗證 RoundShiftClipMidVector128、AddConstantBlockByteVector128 與 AddResidualBlockByteVector128 奇偶寬度位元級一致。</summary>
    [TestMethod]
    public void Given_OddWidths_When_DispatchVector128Helpers_Then_MatchScalarBitExact()
    {
        // Arrange
        var rng = new Random(404);
        bool allMatch = true;

        // Act
        foreach (int w in OddWidths)
        {
            int count = w * 3;
            int[] midRef = new int[count];
            int[] midVec = new int[count];
            for (int i = 0; i < count; i++) { int v = rng.Next(-50000, 50001); midRef[i] = v; midVec[i] = v; }
            for (int i = 0; i < count; i++) midRef[i] = Math.Clamp((midRef[i] + 2) >> 2, -32768, 32767);
            Av1InverseTransform.RoundShiftClipMidVector128(midVec, count, 2, 2, -32768, 32767);
            if (!midRef.AsSpan().SequenceEqual(midVec)) { allMatch = false; break; }

            int stride = w + 7;
            byte[] cRef = new byte[stride * 3];
            byte[] cVec = new byte[stride * 3];
            for (int i = 0; i < cRef.Length; i++) { byte b = (byte)rng.Next(0, 256); cRef[i] = b; cVec[i] = b; }
            int dc = (w % 2 == 0) ? 73 : -91;
            for (int y = 0; y < 3; y++)
                for (int x = 0; x < w; x++)
                    cRef[(y * stride) + x] = (byte)Math.Clamp(cRef[(y * stride) + x] + dc, 0, 255);
            Av1InverseTransform.AddConstantBlockByteVector128(cVec, 0, stride, w, 3, dc);
            if (!cRef.AsSpan().SequenceEqual(cVec)) { allMatch = false; break; }

            byte[] rRef = new byte[stride * 3];
            byte[] rVec = new byte[stride * 3];
            int[] tmp = new int[count];
            for (int i = 0; i < rRef.Length; i++) { byte b = (byte)rng.Next(0, 256); rRef[i] = b; rVec[i] = b; }
            for (int i = 0; i < count; i++) tmp[i] = rng.Next(-8000, 8001);
            int ti = 0;
            for (int y = 0; y < 3; y++)
                for (int x = 0; x < w; x++)
                    rRef[(y * stride) + x] = (byte)Math.Clamp(rRef[(y * stride) + x] + ((tmp[ti++] + 8) >> 4), 0, 255);
            Av1InverseTransform.AddResidualBlockByteVector128(rVec, 0, stride, tmp, w, 3);
            if (!rRef.AsSpan().SequenceEqual(rVec)) { allMatch = false; break; }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 Av1IntraEncoder 四組 Vector128 核心於奇數寬度與全區塊大小下位元級一致於標量。</summary>
    [TestMethod]
    public void Given_OddWidthsAndModes_When_EncoderVector128Helpers_Then_MatchScalarBitExact()
    {
        // Arrange
        var rng = new Random(505);
        bool allMatch = true;

        // Act
        foreach (int w in OddWidths)
        {
            byte[] rgba = new byte[w * 4];
            rng.NextBytes(rgba);
            byte[] gRef = new byte[w], bRef = new byte[w], rRef = new byte[w], yRef = new byte[w];
            byte[] gVec = new byte[w], bVec = new byte[w], rVec = new byte[w], yVec = new byte[w];
            for (int x = 0; x < w; x++)
            {
                int o = x * 4;
                int r = rgba[o], g = rgba[o + 1], b = rgba[o + 2];
                gRef[x] = gVec[x] = 0;
                gRef[x] = (byte)g;
                bRef[x] = (byte)b;
                rRef[x] = (byte)r;
                yRef[x] = (byte)Math.Clamp(((19595 * r) + (38470 * g) + (7471 * b) + 32768) >> 16, 0, 255);
            }
            Av1IntraEncoder.ConvertIdentityRgbRowVector128(rgba, 0, gVec, bVec, rVec, 0, w);
            Av1IntraEncoder.ConvertYuv420LumaRowVector128(rgba, 0, yVec, 0, w);
            if (!gRef.AsSpan().SequenceEqual(gVec) || !bRef.AsSpan().SequenceEqual(bVec) ||
                !rRef.AsSpan().SequenceEqual(rVec) || !yRef.AsSpan().SequenceEqual(yVec))
            {
                allMatch = false;
                break;
            }

            if (w > 0)
            {
                int h = 5;
                int stride = w + 11;
                byte[] orig = new byte[(h * stride) + 5];
                byte[] recon = new byte[(h * stride) + 5];
                rng.NextBytes(orig);
                rng.NextBytes(recon);
                int[] resRef = new int[w * h];
                int[] resVec = new int[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        resRef[(y * w) + x] = orig[3 + (y * stride) + x] - recon[3 + (y * stride) + x];
                Av1IntraEncoder.ComputeResidualVector128(orig, recon, 3, stride, resVec, w, h);
                if (!resRef.AsSpan().SequenceEqual(resVec)) { allMatch = false; break; }
            }
        }

        foreach (int w in new[] { 4, 8, 16 })
        {
            int h = 13;
            int stride = w + 9;
            byte[] orig = new byte[(h * stride) + 4];
            byte[] pred = new byte[w * h];
            rng.NextBytes(orig);
            rng.NextBytes(pred);
            long expected = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    expected += Math.Abs(orig[2 + (y * stride) + x] - pred[(y * w) + x]);
            long actual = Av1IntraEncoder.ComputeModeSadVector128(orig, 2, stride, pred, w, h);
            if (expected != actual) { allMatch = false; break; }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 AV1 編碼解碼往返於奇數尺寸（17×19、33×35、65×33）與無損／有損模式下皆正確。</summary>
    [TestMethod]
    public void Given_OddImageDimensions_When_EncodeAndDecodeAv1_Then_LosslessExactAndLossyHighPsnr()
    {
        // Arrange
        (int W, int H)[] dims = [(17, 19), (33, 35), (65, 33)];
        var rng = new Random(606);
        bool allValid = true;

        // Act
        foreach ((int w, int h) in dims)
        {
            byte[] pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = ((y * w) + x) * 4;
                    pixels[o + 0] = (byte)Math.Clamp((x * 255 / Math.Max(1, w - 1)) + rng.Next(-4, 5), 0, 255);
                    pixels[o + 1] = (byte)Math.Clamp((y * 255 / Math.Max(1, h - 1)) + rng.Next(-4, 5), 0, 255);
                    pixels[o + 2] = (byte)Math.Clamp(((x + y) * 127 / Math.Max(1, w + h - 2)) + rng.Next(-4, 5), 0, 255);
                    pixels[o + 3] = 255;
                }
            }

            byte[] losslessBytes = AvifContainerCodec.EncodeAvif(pixels, w, h, quality: 100);
            bool okLossless = AvifContainerCodec.TryDecodeAvif(losslessBytes, out RgbaImage losslessDec);
            if (!okLossless || losslessDec.Width != w || losslessDec.Height != h || !losslessDec.RgbaPixels.AsSpan().SequenceEqual(pixels))
            {
                allValid = false;
                break;
            }

            byte[] lossyBytes = AvifContainerCodec.EncodeAvif(pixels, w, h, quality: 90);
            bool okLossy = AvifContainerCodec.TryDecodeAvif(lossyBytes, out RgbaImage lossyDec);
            if (!okLossy || lossyDec.Width != w || lossyDec.Height != h)
            {
                allValid = false;
                break;
            }
            double mse = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                for (int c = 0; c < 3; c++)
                {
                    int d = pixels[i + c] - lossyDec.RgbaPixels[i + c];
                    mse += d * d;
                }
            }
            mse /= (w * h * 3.0);
            double psnr = mse == 0 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
            if (psnr < 26.0)
            {
                allValid = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allValid);
    }

    /// <summary>驗證暖機後 Vector128 逆變換與編碼核心熱路徑達成零託管記憶體配置。</summary>
    [TestMethod]
    public void Given_WarmedUpKernels_When_RunVector128HotPaths_Then_AllocatesZeroBytes()
    {
        // Arrange
        int[] scratch = new int[32 * 32];
        int[] coeff4 = new int[16];
        int[] coeff16 = new int[256];
        byte[] dst = new byte[16 * 16];
        byte[] rgba = new byte[16 * 4];
        byte[] g = new byte[16], b = new byte[16], r = new byte[16], y = new byte[16];
        byte[] orig = new byte[16 * 16], recon = new byte[16 * 16], pred = new byte[16 * 16];
        int[] res = new int[16 * 16];
        coeff4[0] = 100;
        coeff16[0] = 100;

        Av1InverseTransform.TryAddInverseTransform4x4ByteVector128(dst, 0, 16, coeff4, 0, 0, Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct);
        Av1InverseTransform.TryAddInverseTransformByteVector128(dst, 0, 16, coeff16, 16, 16, 2, 2, false, Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct, scratch);
        Av1IntraEncoder.ConvertIdentityRgbRowVector128(rgba, 0, g, b, r, 0, 16);
        Av1IntraEncoder.ConvertYuv420LumaRowVector128(rgba, 0, y, 0, 16);
        _ = Av1IntraEncoder.ComputeModeSadVector128(orig, 0, 16, pred, 16, 16);
        Av1IntraEncoder.ComputeResidualVector128(orig, recon, 0, 16, res, 16, 16);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        coeff4[0] = 100;
        coeff16[0] = 100;
        Av1InverseTransform.TryAddInverseTransform4x4ByteVector128(dst, 0, 16, coeff4, 0, 0, Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct);
        Av1InverseTransform.TryAddInverseTransformByteVector128(dst, 0, 16, coeff16, 16, 16, 2, 2, false, Av1InverseTransform.Transform1d.Dct, Av1InverseTransform.Transform1d.Dct, scratch);
        Av1IntraEncoder.ConvertIdentityRgbRowVector128(rgba, 0, g, b, r, 0, 16);
        Av1IntraEncoder.ConvertYuv420LumaRowVector128(rgba, 0, y, 0, 16);
        _ = Av1IntraEncoder.ComputeModeSadVector128(orig, 0, 16, pred, 16, 16);
        Av1IntraEncoder.ComputeResidualVector128(orig, recon, 0, 16, res, 16, 16);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }
}
