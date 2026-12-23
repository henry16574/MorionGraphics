using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證 HEVC 正向 DCT SIMD 與編解碼往返、AV1 正向 WHT/DCT 與無除法量化、JXL 預設反量化快取、PNG 快速 Inflate 與 Paeth/Average SIMD，以及零 LOH <c>ImageCodec.TryDecodeInto</c> API 之正確性。</summary>
[TestClass]
public sealed class EncoderSimdPngInflateAndDecodeIntoTests
{
    private static RgbaImage CreatePatternImage(int width, int height, bool withAlpha = false)
    {
        byte[] px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                px[o] = (byte)((x * 5 + y * 3) & 0xFF);
                px[o + 1] = (byte)((x * 2 + y * 7 + 40) & 0xFF);
                px[o + 2] = (byte)(((x ^ y) * 11) & 0xFF);
                px[o + 3] = withAlpha ? (byte)(((x + y) & 1) == 0 ? 255 : 180) : (byte)255;
            }
        }
        return new RgbaImage(width, height, px, withAlpha);
    }

    /// <summary>驗證 HEVC 4×4 與 8×8 正向 DCT-II SIMD 結果在隨機殘差輸入下與純量實作位元級完全一致。</summary>
    [TestMethod]
    public void Given_Random4x4And8x8Residuals_When_HevcForwardDct2DCalled_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(20261222);
        int[] res4 = new int[16];
        int[] res8 = new int[64];
        for (int i = 0; i < res4.Length; i++) res4[i] = rng.Next(-255, 256);
        for (int i = 0; i < res8.Length; i++) res8[i] = rng.Next(-255, 256);
        int[] simd4 = new int[16];
        int[] ref4 = new int[16];
        int[] simd8 = new int[64];
        int[] ref8 = new int[64];

        // Act
        HevcTransformAndQuant.ForwardDct2D(res4, simd4, 4, 8);
        HevcTransformAndQuant.ForwardDct2DScalar(res4, ref4, 4, 8);
        HevcTransformAndQuant.ForwardDct2D(res8, simd8, 8, 8);
        HevcTransformAndQuant.ForwardDct2DScalar(res8, ref8, 8, 8);

        // Assert
        CollectionAssert.AreEqual(ref4, simd4);
        CollectionAssert.AreEqual(ref8, simd8);
    }

    /// <summary>驗證 HEVC 有損與無損編碼器在改採池化與 SIMD 後，無損往返位元級一致且有損往返維持高保真度。</summary>
    [TestMethod]
    public void Given_RgbaTestImage_When_HevcLossyAndLosslessEncoded_Then_DecodesWithHighFidelityAndBitExactLossless()
    {
        // Arrange
        HevcCodecBootstrap.Register();
        RgbaImage src = CreatePatternImage(64, 48);
        var optLossless = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        var optLossy = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);

        // Act
        byte[] losslessBytes = ImageCodec.Encode(src, ImageFormat.Heif, in optLossless, out _);
        byte[] lossyBytes = ImageCodec.Encode(src, ImageFormat.Heif, in optLossy, out _);
        bool okLossless = ImageCodec.TryDecode(losslessBytes, in optLossless, out RgbaImage? decLossless, out _, out _);
        bool okLossy = ImageCodec.TryDecode(lossyBytes, in optLossy, out RgbaImage? decLossy, out _, out _);

        // Assert
        Assert.IsTrue(okLossless && decLossless is not null);
        Assert.IsTrue(okLossy && decLossy is not null);
        Assert.IsTrue(src.Pixels.SequenceEqual(decLossless.Pixels));
        double maxErrSum = 0;
        for (int i = 0; i < src.Pixels.Length; i += 4)
            maxErrSum += Math.Abs(src.Pixels[i] - decLossy.Pixels[i]) + Math.Abs(src.Pixels[i + 1] - decLossy.Pixels[i + 1]) + Math.Abs(src.Pixels[i + 2] - decLossy.Pixels[i + 2]);
        double mae = maxErrSum / (src.Width * src.Height * 3);
        Assert.IsTrue(mae < 15.0, $"HEVC lossy MAE too high: {mae:F2}");
    }

    /// <summary>驗證 AV1 4×4 正向 WHT SIMD 位元級一致，且 4×4、8×8、16×16 與矩形 8×16 正向 DCT-II SIMD 與純量誤差在 1 LSB 以內。</summary>
    [TestMethod]
    public void Given_RandomResiduals_When_Av1ForwardWhtAndDctCalled_Then_MatchesScalarWithinTolerance()
    {
        // Arrange
        var rng = new Random(20261223);
        int[] resWht = new int[16];
        int[] res16 = new int[256];
        for (int i = 0; i < 16; i++) resWht[i] = rng.Next(-255, 256);
        for (int i = 0; i < 256; i++) res16[i] = rng.Next(-255, 256);
        int[] whtSimd = new int[16], whtRef = new int[16];
        int[] dct8Simd = new int[64], dct8Ref = new int[64];
        int[] dct16Simd = new int[256], dct16Ref = new int[256];
        int[] dct8x16Simd = new int[128], dct8x16Ref = new int[128];

        // Act
        Av1ForwardTransform.ForwardWht4x4(resWht, whtSimd);
        Av1ForwardTransform.ForwardWht4x4Scalar(resWht, whtRef);
        Av1ForwardTransform.ForwardDct(res16.AsSpan(0, 64), 8, 8, dct8Simd);
        Av1ForwardTransform.ForwardDctScalar(res16.AsSpan(0, 64), 8, 8, dct8Ref);
        Av1ForwardTransform.ForwardDct(res16, 16, 16, dct16Simd);
        Av1ForwardTransform.ForwardDctScalar(res16, 16, 16, dct16Ref);
        Av1ForwardTransform.ForwardDct(res16.AsSpan(0, 128), 8, 16, dct8x16Simd);
        Av1ForwardTransform.ForwardDctScalar(res16.AsSpan(0, 128), 8, 16, dct8x16Ref);

        // Assert
        CollectionAssert.AreEqual(whtRef, whtSimd);
        int maxDiff = 0;
        for (int i = 0; i < 64; i++) maxDiff = Math.Max(maxDiff, Math.Abs(dct8Simd[i] - dct8Ref[i]));
        for (int i = 0; i < 256; i++) maxDiff = Math.Max(maxDiff, Math.Abs(dct16Simd[i] - dct16Ref[i]));
        for (int i = 0; i < 128; i++) maxDiff = Math.Max(maxDiff, Math.Abs(dct8x16Simd[i] - dct8x16Ref[i]));
        Assert.IsTrue(maxDiff <= 1, $"AV1 ForwardDct max diff was {maxDiff}");
    }

    /// <summary>驗證 AV1 無除法 Granlund-Montgomery 量化器與精確整數除法在多種量化步階與係數符號下完全一致。</summary>
    [TestMethod]
    public void Given_QuantizerTable_When_Av1QuantizeBlockCalled_Then_MatchesExactDivision()
    {
        // Arrange
        var rng = new Random(20261224);
        int[] fwd = new int[64];
        for (int i = 0; i < 64; i++) fwd[i] = rng.Next(-50000, 50001);
        int[] qOut = new int[64];
        int dcDq = 37;
        int acDq = 113;

        // Act
        int eob = Av1ForwardTransform.QuantizeBlock(fwd, qOut, Av1TxSize.Tx8x8, dcDq, acDq);

        // Assert
        ReadOnlySpan<ushort> scan = Av1ScanTables.GetDefaultScan(Av1TxSize.Tx8x8);
        int expectedEob = -1;
        for (int i = 0; i < 64; i++)
        {
            int rc = scan[i];
            int c = fwd[rc];
            int dq = i == 0 ? dcDq : acDq;
            int round = i == 0 ? (dq >> 1) : ((dq * 3) >> 3);
            int absC = Math.Abs(c);
            int q = absC > round ? (absC + round) / dq : 0;
            q = Math.Min(q, 32767);
            int expected = q == 0 ? 0 : (c < 0 ? -q : q);
            Assert.AreEqual(expected, qOut[rc]);
            if (expected != 0) expectedEob = i;
        }
        Assert.AreEqual(expectedEob, eob);
    }

    /// <summary>驗證 JXL VarDCT 與 Modular 在共用唯讀預設反量化矩陣及 AVX2 量化後皆可正常編碼並解碼還原。</summary>
    [TestMethod]
    public void Given_RgbaTestImage_When_JxlVarDctAndModularEncoded_Then_DecodesCleanlyWithDefaultDequant()
    {
        // Arrange
        JxlCodecBootstrap.Register();
        RgbaImage src = CreatePatternImage(64, 48);
        var optLossless = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100);
        var optLossy = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);

        // Act
        byte[] modBytes = ImageCodec.Encode(src, ImageFormat.Jxl, in optLossless, out _);
        byte[] varBytes = ImageCodec.Encode(src, ImageFormat.Jxl, in optLossy, out _);
        bool okMod = ImageCodec.TryDecode(modBytes, in optLossless, out RgbaImage? decMod, out _, out _);
        bool okVar = ImageCodec.TryDecode(varBytes, in optLossy, out RgbaImage? decVar, out _, out _);

        // Assert
        Assert.IsNotNull(JxlDequantMatrices.Default);
        Assert.IsTrue(okMod && decMod is not null);
        Assert.IsTrue(okVar && decVar is not null);
        Assert.IsTrue(src.Pixels.SequenceEqual(decMod.Pixels));
        Assert.AreEqual(src.Width, decVar.Width);
        Assert.AreEqual(src.Height, decVar.Height);
    }

    /// <summary>驗證 PngFastZlib 擴充 dist=2/4/8 與 AVX 32-byte 複製路徑之解壓縮結果與 BCL <see cref="ZLibStream"/> 位元級完全一致。</summary>
    [TestMethod]
    public void Given_RepeatedPixelPatterns_When_PngFastZlibDecompresses_Then_MatchesZLibStreamBitExact()
    {
        // Arrange
        byte[] raw = new byte[4096];
        for (int i = 0; i < raw.Length; i += 4)
        {
            int band = i / 512;
            switch (band & 3)
            {
                case 0: raw[i] = 0xAA; raw[i + 1] = 0xAA; raw[i + 2] = 0xAA; raw[i + 3] = 0xAA; break; // dist=1
                case 1: raw[i] = 0x12; raw[i + 1] = 0x34; raw[i + 2] = 0x12; raw[i + 3] = 0x34; break; // dist=2
                case 2: raw[i] = 0x11; raw[i + 1] = 0x22; raw[i + 2] = 0x33; raw[i + 3] = 0x44; break; // dist=4
                default: raw[i] = (byte)(i & 0x7); raw[i + 1] = (byte)((i * 3) & 0x1F); raw[i + 2] = (byte)((i * 5) & 0x3F); raw[i + 3] = 0xFF; break;
            }
        }
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zs.Write(raw);
        byte[] compressed = ms.ToArray();
        byte[] output = new byte[raw.Length + 48];

        // Act
        bool ok = PngFastZlib.TryDecompressZlib(compressed, output, raw.Length, out int written);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(raw.Length, written);
        CollectionAssert.AreEqual(raw, output[..raw.Length]);
    }

    /// <summary>驗證 PNG 解碼在 Paeth 與 Average 濾波器及透明像素下，移除 GPR 往返之 SIMD 反濾波仍位元級正確。</summary>
    [TestMethod]
    public void Given_PaethAndAverageFilteredRows_When_PngDecoded_Then_MatchesReferencePixels()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(73, 59, withAlpha: true);
        var opts = new PngEncodeOptions(PngColorMode.Auto, CompressionLevel.SmallestSize, AdaptiveFilter: true);

        // Act
        byte[] png = PngCodec.Encode(src.Pixels, src.Width, src.Height, in opts);
        bool ok = PngCodec.TryDecode(png, out RgbaImage? dec, out string? error);

        // Assert
        Assert.IsTrue(ok && dec is not null, error);
        Assert.IsTrue(dec.HasNonOpaqueAlpha);
        Assert.IsTrue(src.Pixels.SequenceEqual(dec.Pixels));
    }

    /// <summary>驗證 <see cref="ImageCodec.TryDecodeInto(ReadOnlySpan{byte}, byte[], out int, out int, out bool, out string?)"/> 針對 PNG、JPEG 與 WebP 皆能直接寫入重複使用緩衝區且與 <c>ImageCodec.TryDecode</c> 位元級一致。</summary>
    [TestMethod]
    public void Given_ReusableDestinationBuffer_When_TryDecodeIntoCalledForPngJpegWebP_Then_MatchesTryDecodeBitExact()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(96, 72);
        byte[] png = ImageCodec.EncodePng(src.Pixels, src.Width, src.Height);
        byte[] jpg = ImageCodec.EncodeJpeg(src.Pixels, src.Width, src.Height, quality: 85);
        var webpOpts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 80);
        byte[] webp = ImageCodec.Encode(src, ImageFormat.WebP, in webpOpts, out _);
        byte[] reusable = new byte[src.Width * src.Height * 4];
        bool okRefPng = ImageCodec.TryDecode(png, out RgbaImage? refPng, out _);
        bool okRefJpg = ImageCodec.TryDecode(jpg, out RgbaImage? refJpg, out _);
        bool okRefWebp = ImageCodec.TryDecode(webp, out RgbaImage? refWebp, out _);

        // Act
        bool okPng = ImageCodec.TryDecodeInto(png, reusable, out int wp, out int hp, out _, out _);
        byte[] copyPng = (byte[])reusable.Clone();
        bool okJpg = ImageCodec.TryDecodeInto(jpg, reusable, out int wj, out int hj, out _, out _);
        byte[] copyJpg = (byte[])reusable.Clone();
        bool okWebp = ImageCodec.TryDecodeInto(webp, reusable.AsMemory(), out int ww, out int hw, out _, out _);
        byte[] copyWebp = (byte[])reusable.Clone();

        // Assert
        Assert.IsTrue(okRefPng && okRefJpg && okRefWebp && refPng is not null && refJpg is not null && refWebp is not null);
        Assert.IsTrue(okPng && okJpg && okWebp);
        Assert.AreEqual(src.Width, wp); Assert.AreEqual(src.Height, hp);
        Assert.AreEqual(src.Width, wj); Assert.AreEqual(src.Height, hj);
        Assert.AreEqual(src.Width, ww); Assert.AreEqual(src.Height, hw);
        Assert.IsTrue(refPng.Pixels.SequenceEqual(copyPng));
        Assert.IsTrue(refJpg.Pixels.SequenceEqual(copyJpg));
        Assert.IsTrue(refWebp.Pixels.SequenceEqual(copyWebp));
    }

    /// <summary>驗證當呼叫端提供的目標緩衝區容量不足時，<c>ImageCodec.TryDecodeInto</c> 回傳 <c>false</c> 並回報 <c>DECODE_BUFFER_TOO_SMALL</c>。</summary>
    [TestMethod]
    public void Given_UndersizedDestinationBuffer_When_TryDecodeIntoCalled_Then_ReturnsFalseWithError()
    {
        // Arrange
        RgbaImage src = CreatePatternImage(64, 48);
        byte[] png = ImageCodec.EncodePng(src.Pixels, src.Width, src.Height);
        byte[] tooSmall = new byte[128];

        // Act
        bool ok = ImageCodec.TryDecodeInto(png, tooSmall, out _, out _, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DECODE_BUFFER_TOO_SMALL");
    }
}
