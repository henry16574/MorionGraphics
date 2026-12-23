using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Dng.Core;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// 新世代影像編解碼器（AV1、HEVC、JXL、DNG）邊界條件、規格合規與記憶體安全回歸測試。
/// </summary>
[TestClass]
public sealed class NextGenCodecsRegressionTests
{
    // ───────────────────────── AV1 回歸測試 ─────────────────────────

    /// <summary>驗證超過 uint32 上限之 8-byte LEB128 序列會被 Av1BitReader.TryReadLeb128 拒絕而非靜默截斷溢位。</summary>
    [TestMethod]
    public void Given_OverflowingLeb128Bytes_When_TryReadLeb128_Then_ReturnsFalse()
    {
        // Arrange: 5 bytes where bit 32 is set -> value = 2^32 > uint.MaxValue
        byte[] data = [0x80, 0x80, 0x80, 0x80, 0x10];
        int pos = 0;

        // Act
        bool ok = Av1BitReader.TryReadLeb128(data, ref pos, out uint value);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0u, value);
    }

    /// <summary>驗證 AV1 8-bit 仿射扭曲（ApplyWarpBlock）在複合預測暫存輸出（dstTmp）採用零偏移（prepBias=0）而非 8192。</summary>
    [TestMethod]
    public void Given_ConstantAv1Plane_When_ApplyWarpBlock8BitToCompoundTmp_Then_OutputsUnbiasedScaledSamples()
    {
        // Arrange
        using var refPlane = new Av1PlaneBuffer<byte>(16, 16, 16, 16, clear: false);
        refPlane.Span.Fill(100);
        var wm = new Av1WarpParams
        {
            Type = (Av1WarpType)2, // Affine
            M0 = 0,
            M1 = 0,
            M2 = 1 << 16,
            M3 = 0,
            M4 = 0,
            M5 = 1 << 16,
            Alpha = 0,
            Beta = 0,
            Gamma = 0,
            Delta = 0
        };
        short[] dstTmp = new short[8 * 8];

        // Act
        Av1MotionComp.ApplyWarpBlock<byte>(
            dstPlane: null,
            dstTmp: dstTmp,
            dstX: 0,
            dstY: 0,
            tmpStride: 8,
            refPlane: refPlane,
            refW: 16,
            refH: 16,
            bx4: 0,
            by4: 0,
            bw4: 2,
            bh4: 2,
            ssHor: 0,
            ssVer: 0,
            wm: in wm,
            bitDepth: 8);

        // Assert: interBits=4 => 100 << 4 = 1600 (if biased by 8192, would be -6592)
        Assert.AreEqual((short)1600, dstTmp[0]);
        Assert.AreEqual((short)1600, dstTmp[63]);
    }

    /// <summary>驗證 AV1 矩陣係數 MC=8（YCgCo）色彩轉換可準確還原原始 RGB 像素。</summary>
    [TestMethod]
    public void Given_Av1YcGCoMc8Frame_When_ConvertToRgba_Then_ReconstructsExpectedRgb()
    {
        // Arrange: R=200, G=120, B=60 => Co=140, tmp=130, Cg=-10, Y=125; bias 128 => U=118 (Cg+128), V=255? Use moderate RGB:
        // R=180, G=140, B=100 => t = R - B = 80 (Co=+40 in half-scale), Y = (R + 2*G + B)/4 = 140, Cg = G - (R+B)/2 = 0, Co = (R-B)/2 = 40
        // Inverse: t = Y - cg = 140, G = Y + cg = 140, B = t - co = 100, R = t + co = 180
        using var frame = new Av1FrameBuffer<byte>(4, 4, 4, subX: 0, subY: 0, bitDepth: 8, isMono: false, alignedLumaWidth: 4, alignedLumaHeight: 4);
        frame.PlaneY.Span.Fill(140);
        frame.PlaneU!.Span.Fill(128); // Cg = 0
        frame.PlaneV!.Span.Fill(168); // Co = +40

        // Act
        RgbaImage img = Av1ColorConverter.ConvertToRgba(
            frame, 0, 0, 4, 4,
            colorPrimaries: 1,
            transferCharacteristics: 13,
            matrixCoefficients: 8,
            fullRange: true,
            chromaSamplePosition: 0);

        // Assert
        Assert.AreEqual(4, img.Width);
        Assert.AreEqual(4, img.Height);
        Assert.AreEqual((byte)180, img.RgbaPixels[0]);
        Assert.AreEqual((byte)140, img.RgbaPixels[1]);
        Assert.AreEqual((byte)100, img.RgbaPixels[2]);
        Assert.AreEqual((byte)255, img.RgbaPixels[3]);
    }

    // ───────────────────────── HEVC 回歸測試 ─────────────────────────

    /// <summary>驗證 HEVC Table 8-10 4:2:0 色度 QP 衍生在 qPi=44..57 區間嚴格遵循 qPi - 6，不再停留在 37。</summary>
    [DataTestMethod]
    [DataRow(43, 37)]
    [DataRow(44, 38)]
    [DataRow(48, 42)]
    [DataRow(51, 45)]
    [DataRow(57, 51)]
    public void Given_HighQPiValues43To57_When_DeriveChromaQp420_Then_FollowsH265Table810(int qPi, int expectedQpC)
    {
        // Arrange & Act
        int actual = HevcTransformAndQuant.DeriveChromaQp(
            qpY: qPi,
            ppsOffset: 0,
            sliceOffset: 0,
            cuOffset: 0,
            chromaArrayType: 1,
            qpBdOffsetC: 0);

        // Assert
        Assert.AreEqual(expectedQpC, actual);
    }

    /// <summary>驗證奇數尺寸（17×17）影像經 HEIF 有損編解碼往返後保留精確尺寸且無色度邊界崩潰。</summary>
    [TestMethod]
    public void Given_OddDimension17x17Image_When_EncodingAndDecodingLossyHeif_Then_PreservesDimensionsAndColor()
    {
        // Arrange
        HevcCodecBootstrap.Register();
        const int w = 17, h = 17;
        byte[] src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                src[o] = 200;
                src[o + 1] = 100;
                src[o + 2] = 50;
                src[o + 3] = 255;
            }
        }
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);

        // Act
        byte[] heif = ImageCodec.Encode(new RgbaImage(w, h, src, false), ImageFormat.Heif, in opts, out _);
        bool ok = ImageCodec.TryDecode(heif, in opts, out RgbaImage? decoded, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        int center = ((8 * w) + 8) * 4;
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[center] - 200) <= 10);
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[center + 1] - 100) <= 10);
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[center + 2] - 50) <= 10);
    }

    /// <summary>驗證 HevcColorConverter.ApplyAsAlpha 在套用半透明輔助幀後會回傳 HasNonOpaqueAlpha=true 之 RgbaImage。</summary>
    [TestMethod]
    public void Given_OpaqueImageAndHalfAlphaHevcFrame_When_ApplyAsAlpha_Then_UpdatesHasNonOpaqueAlphaFlag()
    {
        // Arrange
        byte[] rgba = new byte[8 * 8 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 180; rgba[i + 1] = 90; rgba[i + 2] = 45; rgba[i + 3] = 255;
        }
        var target = new RgbaImage(8, 8, rgba, hasNonOpaqueAlpha: false);
        var sps = new HevcSps { Width = 8, Height = 8, ChromaFormatIdc = 0, BitDepthLuma = 8, BitDepthChroma = 8, Log2MinCbSize = 3, Log2CtbSize = 4, Log2MinTbSize = 2, Log2MaxTbSize = 4 };
        using var alphaFrame = new HevcFrameBuffer(sps);
        Array.Fill(alphaFrame.PlaneY, (ushort)128);

        // Act
        RgbaImage result = HevcColorConverter.ApplyAsAlpha(alphaFrame, target);

        // Assert
        Assert.IsTrue(result.HasNonOpaqueAlpha);
        Assert.AreEqual((byte)128, result.RgbaPixels[3]);
    }

    /// <summary>驗證 HEVC BitReader 面對全零畸形 Exp-Golomb 碼流時，於前導零達 31 即安全停止而不溢位。</summary>
    [TestMethod]
    public void Given_AllZeroMalformedBitstream_When_HevcBitReaderReadUe_Then_ReturnsZeroWithoutOverflow()
    {
        // Arrange
        byte[] zeros = new byte[16];
        var br = new Morion.Graphics.Codecs.Hevc.Core.HevcBitReader(zeros);

        // Act
        int value = br.ReadUe();

        // Assert
        Assert.AreEqual(0, value);
    }

    // ───────────────────────── JXL 回歸測試 ─────────────────────────

    /// <summary>驗證僅有單一 Extra Channel（numExtraChannels=1）時，JxlBlendingInfo.TryRead 不會多讀 AlphaChannel 欄位導致後續位元錯位。</summary>
    [TestMethod]
    public void Given_SingleExtraChannelBlendMode_When_ReadingJxlBlendingInfo_Then_SkipsAlphaChannelField()
    {
        // Arrange: Mode=Blend (U32 selector=2 => 2 bits: 0b10), Clamp=1 (1 bit), Source=3 (2 bits: 0b11)
        // LSB-first bit packing: [0, 1] (mode=2) + [1] (clamp=true) + [1, 1] (source=3) => 0b11110 = 0x1E
        byte[] bytes = [0x1E, 0x00];
        var br = new Morion.Graphics.Codecs.Jxl.Core.JxlBitReader(bytes);

        // Act
        bool ok = JxlBlendingInfo.TryRead(numExtraChannels: 1, isFullFrame: true, ref br, out JxlBlendingInfo info);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(JxlBlendMode.Blend, info.Mode);
        Assert.AreEqual(0, info.AlphaChannel);
        Assert.IsTrue(info.Clamp);
        Assert.AreEqual(3, info.Source);
        Assert.AreEqual(5, br.BitsRead);
    }

    /// <summary>驗證 JxlFastMath.FastPow2f 與 FastPowf 於極端指數與非正底數時安全夾限，不產生 NaN 或負數雜訊。</summary>
    [TestMethod]
    public void Given_ExtremeInputs_When_CallingJxlFastPow2fAndFastPowf_Then_ClampsSafely()
    {
        // Arrange & Act
        float underflow = JxlFastMath.FastPow2f(-200f);
        float overflow = JxlFastMath.FastPow2f(200f);
        float zeroPow = JxlFastMath.FastPowf(0f, 2.2f);
        float negPow = JxlFastMath.FastPowf(-0.5f, 0.5f);

        // Assert
        Assert.AreEqual(0f, underflow);
        Assert.IsTrue(float.IsPositiveInfinity(overflow));
        Assert.AreEqual(0f, zeroPow);
        Assert.AreEqual(0f, negPow);
    }

    /// <summary>驗證 JxlVarDctFastDct.ComputeScaledIdct 在目標緩衝區長度不足時於 SIMD StoreUnsafe 前拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UndersizedDestinationBuffer_When_CallingJxlComputeScaledIdct8x8_Then_ThrowsArgumentException()
    {
        // Arrange
        float[] src = new float[64];
        float[] tinyDst = new float[16];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() =>
            JxlVarDctFastDct.ComputeScaledIdct(8, 8, src, tinyDst, dstStride: 8));
    }

    // ───────────────────────── DNG 回歸測試 ─────────────────────────

    /// <summary>驗證寬列影像（8192×4）編碼 DNG 不會除以零，且輸出包含 DNG 1.4 必要標籤（ColorMatrix1 / AsShotNeutral）。</summary>
    [TestMethod]
    public void Given_Wide8192x4Image_When_EncodingAndParsingDng_Then_EmitsMandatoryDng14TagsWithoutDivideByZero()
    {
        // Arrange
        DngCodecBootstrap.Register();
        const int w = 8192, h = 4;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 160; rgba[i + 1] = 120; rgba[i + 2] = 80; rgba[i + 3] = 255;
        }

        // Act
        byte[] dng = DngSpecEncoder.Encode(rgba, w, h, bayerCfa: false, useDeflate: false);
        bool parsed = DngContainerParser.TrySelectPrimaryIfd(dng, out _, out DngIfdMetadata? meta);

        // Assert
        Assert.IsTrue(parsed);
        Assert.IsNotNull(meta);
        Assert.AreEqual(w, meta.Width);
        Assert.AreEqual(h, meta.Height);
        Assert.AreEqual(9, meta.ColorMatrix1.Length);
        Assert.AreEqual(3, meta.AsShotNeutral.Length);
    }

    /// <summary>驗證 DngLosslessJpegDecoder 遇到超額配置（over-subscribed）DHT 霍夫曼表時安全回傳 false。</summary>
    [TestMethod]
    public void Given_OverSubscribedDhtInSof3Jpeg_When_DecodingLosslessJpeg_Then_ReturnsFalse()
    {
        // Arrange: SOI + DHT (class 0, id 0, bits[1]=3 -> exceeds 2^1=2 codes!) + EOI
        byte[] badDhtJpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xC4, 0x00, 0x16, // DHT length = 22 (2 + 1 + 16 + 3)
            0x00,                   // tc=0, th=0
            0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 3 symbols of length 1 (invalid!)
            0x00, 0x01, 0x02,
            0xFF, 0xD9
        ];
        float[] dst = new float[16];

        // Act
        bool ok = DngLosslessJpegDecoder.TryDecodeInto(badDhtJpeg, 4, 4, 1, dst);

        // Assert
        Assert.IsFalse(ok);
    }

    /// <summary>驗證單色 LinearRaw（Photometric=1 BlackIsZero 與 0 WhiteIsZero）轉換輸出中性灰階，不會誤套 Bayer 去馬賽克彩虹。</summary>
    [TestMethod]
    public void Given_MonochromeBlackIsZeroAndWhiteIsZeroDng_When_ConvertRawToRgba_Then_ProducesNeutralGrayscale()
    {
        // Arrange
        float[] blackZeroSamples = [0f, 32768f, 65535f, 32768f];
        float[] whiteZeroSamples = [0f, 32768f, 65535f, 32768f];
        var metaBlack = new DngIfdMetadata { Width = 2, Height = 2, BitsPerSample = 16, SamplesPerPixel = 1, PhotometricInterpretation = 1 };
        var metaWhite = new DngIfdMetadata { Width = 2, Height = 2, BitsPerSample = 16, SamplesPerPixel = 1, PhotometricInterpretation = 0 };

        // Act
        RgbaImage blackImg = DngDemosaicAndColor.ConvertRawToRgba(blackZeroSamples, metaBlack);
        RgbaImage whiteImg = DngDemosaicAndColor.ConvertRawToRgba(whiteZeroSamples, metaWhite);

        // Assert
        Assert.AreEqual((byte)0, blackImg.RgbaPixels[0]);
        Assert.AreEqual((byte)255, blackImg.RgbaPixels[8]);
        Assert.AreEqual(blackImg.RgbaPixels[4], blackImg.RgbaPixels[5]);
        Assert.AreEqual(blackImg.RgbaPixels[5], blackImg.RgbaPixels[6]);
        Assert.AreEqual((byte)255, whiteImg.RgbaPixels[0]);
        Assert.AreEqual((byte)0, whiteImg.RgbaPixels[8]);
    }

    /// <summary>驗證 SubIFD 主影像缺少 Orientation / ColorMatrix1 時，會自 IFD0 繼承相機層級中繼資料。</summary>
    [TestMethod]
    public void Given_SubIfdWithoutOrientation_When_TrySelectPrimaryIfd_Then_InheritsFromIfd0()
    {
        // Arrange: Minimal Little-Endian TIFF/DNG with IFD0 (DNGVersion + Orientation=6 + SubIFDs -> SubIFD) and SubIFD (NewSubfileType=0, 4x4, 16-bit)
        byte[] dng = BuildMinimalSubIfdDng(ifd0Orientation: 6, subW: 4, subH: 4);

        // Act
        bool ok = DngContainerParser.TrySelectPrimaryIfd(dng, out _, out DngIfdMetadata? primary);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(primary);
        Assert.AreEqual(4, primary.Width);
        Assert.AreEqual(4, primary.Height);
        Assert.AreEqual(6, primary.Orientation);
    }

    private static byte[] BuildMinimalSubIfdDng(ushort ifd0Orientation, ushort subW, ushort subH)
    {
        // Header (8) + IFD0 (2 + 4*12 + 4 = 54 @ offset 8) + SubIFD (2 + 3*12 + 4 = 42 @ offset 64)
        byte[] buf = new byte[128];
        buf[0] = (byte)'I'; buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 8);

        int p = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), 4); p += 2;
        // 0x00FE NewSubfileType = 1 (thumbnail)
        WriteIfdEntry(buf, ref p, 0x00FE, 4, 1, 1);
        // 0x0112 Orientation = ifd0Orientation
        WriteIfdEntry(buf, ref p, 0x0112, 3, 1, ifd0Orientation);
        // 0x014A SubIFDs = offset 64
        WriteIfdEntry(buf, ref p, 0x014A, 4, 1, 64);
        // 0xC612 DNGVersion = 1.4.0.0
        WriteIfdEntry(buf, ref p, 0xC612, 1, 4, 0x00000401);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p), 0);

        int s = 64;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(s), 3); s += 2;
        WriteIfdEntry(buf, ref s, 0x00FE, 4, 1, 0);    // NewSubfileType = 0 (main image)
        WriteIfdEntry(buf, ref s, 0x0100, 3, 1, subW); // ImageWidth
        WriteIfdEntry(buf, ref s, 0x0101, 3, 1, subH); // ImageLength
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(s), 0);
        return buf;
    }

    private static void WriteIfdEntry(byte[] buf, ref int pos, ushort tag, ushort type, uint count, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos + 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 8), value);
        pos += 12;
    }
}
