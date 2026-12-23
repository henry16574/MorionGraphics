using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Adobe DNG 最佳化模組之色彩查表精度、位元解包、Bayer CFA 編解碼、EXIF 方向轉換、SOF3 Lossless JPEG 與 <c>TryDecodeInto</c> 零 LOH 路徑。
/// </summary>
[TestClass]
public sealed class DngOptimizationTests
{
    /// <summary>確認 sRGB Byte 轉 Linear 查表與標準公式完全一致。</summary>
    [TestMethod]
    public void Given_AllSrgbByteValues_When_ConvertingToLinear_Then_MatchesScalarFormula()
    {
        // Arrange
        float maxError = 0f;

        // Act
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            float expected = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
            float actual = DngDemosaicAndColor.SrgbByteToLinear((byte)i);
            maxError = MathF.Max(maxError, MathF.Abs(expected - actual));
        }

        // Assert
        Assert.IsTrue(maxError < 1e-6f, $"SrgbByteToLinear maxError={maxError}");
    }

    /// <summary>確認 Linear 轉 sRGB Byte 查表與標準公式誤差不超過 1 LSB。</summary>
    [TestMethod]
    public void Given_LinearSamples_When_ConvertingToSrgbByteFast_Then_MatchesScalarWithinOneLsb()
    {
        // Arrange
        int maxDiff = 0;

        // Act
        for (int i = 0; i <= 1024; i++)
        {
            float lin = i / 1024f;
            float s = lin <= 0.0031308f ? lin * 12.92f : (1.055f * MathF.Pow(lin, 1f / 2.4f)) - 0.055f;
            int expected = Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
            int actual = DngDemosaicAndColor.LinearToSrgbByteFast(lin);
            maxDiff = Math.Max(maxDiff, Math.Abs(expected - actual));
        }

        // Assert
        Assert.IsTrue(maxDiff <= 1, $"LinearToSrgbByteFast maxDiff={maxDiff}");
    }

    /// <summary>確認 Linear 轉 sRGB Float 查表線性插值與標準公式誤差極小。</summary>
    [TestMethod]
    public void Given_LinearSamples_When_ConvertingToSrgbFloatFast_Then_MatchesScalarWithinTolerance()
    {
        // Arrange
        float maxError = 0f;

        // Act
        for (int i = 0; i <= 512; i++)
        {
            float lin = i / 512f;
            float expected = lin <= 0.0031308f ? lin * 12.92f : (1.055f * MathF.Pow(lin, 1f / 2.4f)) - 0.055f;
            float actual = DngDemosaicAndColor.LinearToSrgbFloatFast(lin);
            maxError = MathF.Max(maxError, MathF.Abs(expected - actual));
        }

        // Assert
        Assert.IsTrue(maxError < 5e-4f, $"LinearToSrgbFloatFast maxError={maxError}");
    }

    /// <summary>確認 sRGB Byte 轉 U16 大小端查表正確反轉位元組序。</summary>
    [TestMethod]
    public void Given_SrgbByteValue_When_ConvertingToU16BigEndian_Then_MatchesReversedLittleEndian()
    {
        // Arrange
        byte sample = 180;

        // Act
        ushort le = DngDemosaicAndColor.SrgbByteToLinearU16(sample, bigEndian: false);
        ushort be = DngDemosaicAndColor.SrgbByteToLinearU16(sample, bigEndian: true);

        // Assert
        Assert.AreEqual(BinaryPrimitives.ReverseEndianness(le), be);
    }

    /// <summary>確認 10-bit、12-bit、14-bit 快速封包解包與逐位元參考解包 100% 一致。</summary>
    [TestMethod]
    [DataRow(10)]
    [DataRow(12)]
    [DataRow(14)]
    public void Given_PackedSamples_When_UnpackingRawSamplesInto_Then_MatchesBitExactReference(int bps)
    {
        // Arrange
        const int count = 64;
        int totalBytes = ((count * bps) + 7) / 8;
        byte[] raw = new byte[totalBytes];
        new Random(9100 + bps).NextBytes(raw);
        float[] actual = new float[count];
        float[] expected = new float[count];
        int mask = (1 << bps) - 1;
        for (int i = 0; i < count; i++)
        {
            int bitPos = i * bps;
            int val = 0;
            for (int b = 0; b < bps; b++)
            {
                int bp = bitPos + b;
                int bit = (raw[bp >> 3] >> (7 - (bp & 7))) & 1;
                val = (val << 1) | bit;
            }
            expected[i] = val & mask;
        }

        // Act
        DngPixelDecoder.UnpackRawSamplesInto(raw, count, bps, be: true, actual);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>確認 Bayer CFA DNG 經編碼再解碼（含 Malvar 5x5 AVX2 去馬賽克）可還原正確尺寸與高色彩還原度。</summary>
    [TestMethod]
    public void Given_BayerCfaImage_When_EncodingAndDecoding_Then_PreservesDimensionsAndHighSimilarity()
    {
        // Arrange
        const int w = 64, h = 48;
        byte[] rgba = CreateGradientRgba(w, h);
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: true, useDeflate: false);

        // Act
        bool ok = DngSoftwareImageCodec.Instance.TryDecode(dng, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        double absSum = 0;
        int interiorCount = 0;
        for (int y = 2; y < h - 2; y++)
        {
            for (int x = 2; x < w - 2; x++)
            {
                int o = ((y * w) + x) * 4;
                absSum += Math.Abs(rgba[o] - decoded.RgbaPixels[o])
                        + Math.Abs(rgba[o + 1] - decoded.RgbaPixels[o + 1])
                        + Math.Abs(rgba[o + 2] - decoded.RgbaPixels[o + 2]);
                interiorCount += 3;
            }
        }
        double mae = absSum / interiorCount;
        Assert.IsTrue(mae < 15.0, $"Bayer CFA 去馬賽克內部區域 MAE 應 < 15，實際 {mae:F2}。");
    }

    /// <summary>確認 LinearRaw 16-bit Big-Endian + Deflate DNG 可無失真往返還原。</summary>
    [TestMethod]
    public void Given_LinearRawDeflateImage_When_EncodingAndDecoding_Then_RoundTripsExactPixels()
    {
        // Arrange
        const int w = 48, h = 32;
        byte[] rgba = CreateGradientRgba(w, h);
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: false, useDeflate: true, bigEndian: true);

        // Act
        bool ok = DngSoftwareImageCodec.Instance.TryDecode(dng, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        CollectionAssert.AreEqual(rgba, decoded.RgbaPixels);
    }

    /// <summary>確認 TryDecodeInto 與 TryDecode 對有效 DNG 輸出完全相同之位元組。</summary>
    [TestMethod]
    public void Given_ValidDng_When_CallingTryDecodeInto_Then_MatchesTryDecodeByteForByte()
    {
        // Arrange
        const int w = 40, h = 30;
        byte[] rgba = CreateGradientRgba(w, h);
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: false, useDeflate: false);
        Assert.IsTrue(DngSoftwareImageCodec.Instance.TryDecode(dng, out RgbaImage? expected, out _));
        byte[] dst = new byte[w * h * 4];

        // Act
        bool ok = DngSoftwareImageCodec.Instance.TryDecodeInto(dng, dst, out int outW, out int outH, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.AreEqual(w, outW);
        Assert.AreEqual(h, outH);
        CollectionAssert.AreEqual(expected!.RgbaPixels, dst);
    }

    /// <summary>確認目標緩衝區不足時 TryDecodeInto 回傳 false 並提供明確錯誤碼。</summary>
    [TestMethod]
    public void Given_TooSmallDestinationBuffer_When_CallingTryDecodeInto_Then_ReturnsFalseWithError()
    {
        // Arrange
        const int w = 32, h = 24;
        byte[] rgba = CreateGradientRgba(w, h);
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: true, useDeflate: false);
        byte[] tooSmall = new byte[16];

        // Act
        bool ok = DngSoftwareImageCodec.Instance.TryDecodeInto(dng, tooSmall, out int outW, out int outH, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, outW);
        Assert.AreEqual(0, outH);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "DECODE_BUFFER_TOO_SMALL");
    }

    /// <summary>確認截斷或無效之 SOF3 Lossless JPEG 位元流由 DngLosslessJpegDecoder 安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidOrTruncatedSof3Stream_When_Decoding_Then_ReturnsFalse()
    {
        // Arrange
        byte[] invalidJpeg = [0x00, 0x11, 0x22, 0x33];
        float[] dst = new float[16];

        // Act
        bool ok = DngLosslessJpegDecoder.TryDecodeInto(invalidJpeg, 4, 4, 1, dst);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>確認 EXIF 方向 6（順時針 90 度）正確交換寬高並映射像素位置。</summary>
    [TestMethod]
    public void Given_OrientationSix_When_ApplyingExifOrientationFast_Then_SwapsDimensionsAndRotates()
    {
        // Arrange
        int w = 4, h = 2;
        byte[] src = new byte[w * h * 4];
        src[0] = 255; src[3] = 255; // (0,0) = Red

        // Act
        byte[] rotated = DngDemosaicAndColor.ApplyExifOrientationFast(src, ref w, ref h, ori: 6);

        // Assert
        Assert.AreEqual(2, w);
        Assert.AreEqual(4, h);
        // (0,0) after 90° CW lands at (newX = h-1 = 1, newY = 0)
        int targetIdx = ((0 * w) + 1) * 4;
        Assert.AreEqual(255, rotated[targetIdx]);
        Assert.AreEqual(255, rotated[targetIdx + 3]);
    }

    private static byte[] CreateGradientRgba(int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 255) / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)((y * 255) / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(((x + y) * 127) / Math.Max(1, w + h - 2));
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }
}
