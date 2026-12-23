using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Tests;

/// <summary>
/// 純託管次世代影像格式擴充、外部規格位元流解碼回退與 Adobe DNG 解碼單元測試：
/// 涵蓋 DNG (Bayer CFA / LinearRaw / Deflate / Big-Endian / EXIF Orientation / SOF3 Lossless JPEG / ImageCodecReader)、
/// ISOBMFF Grid 分塊拼貼與 clap/irot/imir 後處理、外部規格 AV1/HEVC 4:2:0 解碼以及 JPEG XL VarDCT 有損 XYB 管線。
/// </summary>
[TestClass]
public sealed class NextGenExternalFallbackAndDngTests
{
    private static byte[] CreateQuadrantPattern(int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                bool right = x >= w / 2;
                bool bottom = y >= h / 2;
                if (!right && !bottom) { rgba[o] = 225; rgba[o + 1] = 45; rgba[o + 2] = 40; }
                else if (right && !bottom) { rgba[o] = 40; rgba[o + 1] = 215; rgba[o + 2] = 60; }
                else if (!right && bottom) { rgba[o] = 45; rgba[o + 1] = 90; rgba[o + 2] = 230; }
                else { rgba[o] = 230; rgba[o + 1] = 210; rgba[o + 2] = 50; }
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }

    private static byte[] CreateSolidRgba(int w, int h, byte r, byte g, byte b)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = 255;
        }
        return rgba;
    }

    private static byte[] BuildMinimalSof3Dng()
    {
        // Minimal valid 4x4 8-bit 1-component ITU-T T.81 SOF3 Lossless JPEG (predictor=1, SSSS=0 -> diff=0 -> recon=128)
        byte[] sof3Jpeg =
        [
            0xFF, 0xD8,                                                 // SOI
            0xFF, 0xC3, 0x00, 0x0A, 0x08, 0x00, 0x04, 0x00, 0x04, 0x01, // SOF3 8-bit 4x4 1 comp
            0x01, 0x11,                                                 // comp 1
            0xFF, 0xC4, 0x00, 0x14, 0x00,                               // DHT table 0
            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,             // BITS[1..8]
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,             // BITS[9..16]
            0x00,                                                       // Symbol: SSSS = 0
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x01, 0x00, 0x00, // SOS ns=1 predictor=1
            0x00, 0x00,                                                 // 16 zero bits (diff=0 for 16 px)
            0xFF, 0xD9                                                  // EOI
        ];

        // Minimal Little-Endian TIFF-EP / DNG container with Compression=7 (Lossless JPEG)
        const ushort tagCount = 11;
        int ifdOffset = 8;
        int stripOffset = ifdOffset + 2 + (tagCount * 12) + 4;
        using var ms = new MemoryStream(stripOffset + sof3Jpeg.Length);
        ms.Write("II\x2A\x00"u8);
        WriteU32Le(ms, (uint)ifdOffset);
        WriteU16Le(ms, tagCount);

        void WriteTag(ushort tag, ushort type, uint count, uint val)
        {
            WriteU16Le(ms, tag);
            WriteU16Le(ms, type);
            WriteU32Le(ms, count);
            WriteU32Le(ms, val);
        }

        WriteTag(0x0100, 4, 1, 4);                        // ImageWidth = 4
        WriteTag(0x0101, 4, 1, 4);                        // ImageLength = 4
        WriteTag(0x0102, 3, 1, 8);                        // BitsPerSample = 8
        WriteTag(0x0103, 3, 1, 7);                        // Compression = 7 (JPEG Lossless)
        WriteTag(0x0106, 3, 1, 34892);                    // PhotometricInterpretation = LinearRaw
        WriteTag(0x0111, 4, 1, (uint)stripOffset);        // StripOffsets
        WriteTag(0x0115, 3, 1, 1);                        // SamplesPerPixel = 1
        WriteTag(0x0116, 4, 1, 4);                        // RowsPerStrip = 4
        WriteTag(0x0117, 4, 1, (uint)sof3Jpeg.Length);    // StripByteCounts
        WriteTag(0xC612, 1, 4, 0x00000401);               // DNGVersion = 1.4.0.0
        WriteTag(0xC61D, 4, 1, 255);                      // WhiteLevel = 255
        WriteU32Le(ms, 0);                                // Next IFD = 0
        ms.Write(sof3Jpeg);
        return ms.ToArray();

        static void WriteU16Le(MemoryStream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            s.Write(b);
        }

        static void WriteU32Le(MemoryStream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }
    }

    /// <summary>驗證 Adobe DNG Bayer CFA 編碼可被偵測為 ImageFormat.Dng 並純軟體去馬賽克還原色彩。</summary>
    [TestMethod]
    public void Given_RgbaQuadrantImage_When_EncodedAndDecodedAsBayerDng_Then_PreservesQuadrantColors()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(16, 16);
        byte[] dng = NextGenImageCodec.EncodeDng(src, 16, 16, bayerCfa: true, useDeflate: false, bigEndian: false, orientation: 1);

        // Act
        ImageFormat detected = ImageCodec.DetectFormat(dng);
        bool ok = ImageCodec.TryDecode(dng, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? img, out CodecExecutionInfo info, out string? err);

        // Assert
        Assert.AreEqual(ImageFormat.Dng, detected);
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(img);
        Assert.IsFalse(info.UsedHardware);
        Assert.AreEqual(16, img.Width);
        Assert.AreEqual(16, img.Height);
        int tl = ((3 * 16) + 3) * 4;
        int tr = ((3 * 16) + 12) * 4;
        Assert.IsTrue(img.RgbaPixels[tl] > img.RgbaPixels[tl + 2] + 60);
        Assert.IsTrue(img.RgbaPixels[tr + 1] > img.RgbaPixels[tr] + 60);
    }

    /// <summary>驗證 Adobe DNG LinearRaw (SamplesPerPixel=3) 格式可精確無損失還原三通道色彩。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodedAndDecodedAsLinearRawDng_Then_RestoresAccurateRgb()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(8, 8);
        byte[] dng = NextGenImageCodec.EncodeDng(src, 8, 8, bayerCfa: false);

        // Act
        bool ok = NextGenImageCodec.TryDecodeDng(dng, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(8, img.Width);
        Assert.AreEqual(8, img.Height);
        int bl = ((6 * 8) + 2) * 4;
        Assert.IsTrue(Math.Abs(img.RgbaPixels[bl + 2] - 230) <= 3);
    }

    /// <summary>驗證 Adobe DNG ZLib/Deflate 壓縮條帶與 Big-Endian (MM) 標頭皆可正確解碼。</summary>
    [TestMethod]
    public void Given_DeflateBigEndianDng_When_Decoded_Then_RestoresValidImage()
    {
        // Arrange
        byte[] src = CreateSolidRgba(8, 8, 200, 120, 40);
        byte[] dng = NextGenImageCodec.EncodeDng(src, 8, 8, bayerCfa: false, useDeflate: true, bigEndian: true, orientation: 1);

        // Act
        bool ok = NextGenImageCodec.TryDecodeDng(dng, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(8, img.Width);
        Assert.IsTrue(Math.Abs(img.RgbaPixels[0] - 200) <= 3);
        Assert.IsTrue(Math.Abs(img.RgbaPixels[1] - 120) <= 3);
    }

    /// <summary>驗證 Adobe DNG EXIF Orientation=6 (順時針 90 度) 於尺寸嗅探與像素解碼時皆交換寬高。</summary>
    [TestMethod]
    public void Given_RotatedOrientation6Dng_When_ParsingDimensionsAndDecoding_Then_SwapsWidthAndHeight()
    {
        // Arrange
        byte[] src = CreateSolidRgba(12, 6, 180, 90, 60);
        byte[] dng = NextGenImageCodec.EncodeDng(src, 12, 6, bayerCfa: false, orientation: 6);

        // Act
        bool dimOk = NextGenImageCodec.TryParseDngDimensions(dng, out int parsedW, out int parsedH);
        bool decOk = NextGenImageCodec.TryDecodeDng(dng, out RgbaImage? img);

        // Assert
        Assert.IsTrue(dimOk);
        Assert.AreEqual(6, parsedW);
        Assert.AreEqual(12, parsedH);
        Assert.IsTrue(decOk);
        Assert.IsNotNull(img);
        Assert.AreEqual(6, img.Width);
        Assert.AreEqual(12, img.Height);
    }

    /// <summary>驗證 Adobe DNG Compression=7 (ITU-T T.81 SOF3 Lossless JPEG) 條帶純軟體無失真解碼。</summary>
    [TestMethod]
    public void Given_Sof3LosslessJpegDng_When_Decoded_Then_DecodesMidGrayLinearPixels()
    {
        // Arrange
        byte[] dng = BuildMinimalSof3Dng();

        // Act
        bool ok = NextGenImageCodec.TryDecodeDng(dng, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(4, img.Width);
        Assert.AreEqual(4, img.Height);
        // recon=128 / white=255 -> linear ~0.502 -> sRGB ~188
        Assert.IsTrue(img.RgbaPixels[0] >= 180 && img.RgbaPixels[0] <= 196);
    }

    /// <summary>驗證 ImageCodecReader 對 DNG 支援不完整解碼先讀標頭及子區域裁切讀取。</summary>
    [TestMethod]
    public void Given_DngBytes_When_OpenedWithImageCodecReaderSubset_Then_ReadsMetadataAndCroppedRegion()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(16, 16);
        byte[] dng = NextGenImageCodec.EncodeDng(src, 16, 16, bayerCfa: false);

        // Act
        RgbaImage? subImg = null;
        bool created = ImageCodecReader.TryCreate(dng, out ImageCodecReader? reader);
        bool gotSubset = created && reader!.TryGetPixels(out subImg, subset: new RectI(0, 0, 8, 8));

        // Assert
        Assert.IsTrue(created);
        Assert.IsNotNull(reader);
        Assert.AreEqual(ImageFormat.Dng, reader.Format);
        Assert.AreEqual(16, reader.Width);
        Assert.IsTrue(gotSubset);
        Assert.IsNotNull(subImg);
        Assert.AreEqual(8, subImg.Width);
        Assert.AreEqual(8, subImg.Height);
    }

    /// <summary>驗證損毀或截斷的 DNG 位元組串流可安全回傳 false 而不拋出未處理例外。</summary>
    [TestMethod]
    public void Given_CorruptedDngBytes_When_DecodingDng_Then_ReturnsFalseGracefully()
    {
        // Arrange
        byte[] invalid = [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x99];

        // Act
        bool ok = NextGenImageCodec.TryDecodeDng(invalid, out RgbaImage? img);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證 ISOBMFF AVIF 2x2 Grid (iref dimg + grid descriptor) 容器可精確拼貼四塊獨立色彩瓦片。</summary>
    [TestMethod]
    public void Given_Avif2x2GridContainer_When_Decoded_Then_StitchesAllFourTilesIntoFullImage()
    {
        // Arrange
        byte[] red = Av1IntraEncoder.EncodeRgbaToObuStream(CreateSolidRgba(16, 16, 220, 40, 40), 16, 16, quality: 100, out byte[] av1C, out _);
        byte[] green = Av1IntraEncoder.EncodeRgbaToObuStream(CreateSolidRgba(16, 16, 40, 220, 40), 16, 16, quality: 100, out _, out _);
        byte[] blue = Av1IntraEncoder.EncodeRgbaToObuStream(CreateSolidRgba(16, 16, 40, 40, 220), 16, 16, quality: 100, out _, out _);
        byte[] yellow = Av1IntraEncoder.EncodeRgbaToObuStream(CreateSolidRgba(16, 16, 225, 225, 40), 16, 16, quality: 100, out _, out _);

        byte[] gridAvif = IsoBmffContainer.BuildGridContainer(
            "avif", "mif1", "av01", "av1C", av1C,
            rows: 2, cols: 2, tileWidth: 16, tileHeight: 16, outputWidth: 32, outputHeight: 32,
            [red, green, blue, yellow]);

        // Act
        bool ok = ImageCodec.TryDecode(gridAvif, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? img, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(img);
        Assert.AreEqual(32, img.Width);
        Assert.AreEqual(32, img.Height);
        int tl = ((4 * 32) + 4) * 4;
        int br = ((24 * 32) + 24) * 4;
        Assert.IsTrue(img.RgbaPixels[tl] > 170 && img.RgbaPixels[tl + 2] < 90);
        Assert.IsTrue(img.RgbaPixels[br] > 170 && img.RgbaPixels[br + 1] > 170 && img.RgbaPixels[br + 2] < 90);
    }

    /// <summary>驗證 ISOBMFF HEIC 2x2 Grid 容器可透過外部規格 HEVC IDR 解碼器拼貼四塊瓦片。</summary>
    [TestMethod]
    public void Given_Heif2x2GridContainer_When_Decoded_Then_StitchesAllFourHevcTiles()
    {
        // Arrange
        byte[][] rawColors =
        [
            CreateSolidRgba(16, 16, 210, 50, 50),
            CreateSolidRgba(16, 16, 50, 210, 50),
            CreateSolidRgba(16, 16, 50, 50, 210),
            CreateSolidRgba(16, 16, 210, 210, 50)
        ];
        var tileStreams = new List<byte[]>(4);
        byte[]? hvcC = null;
        for (int i = 0; i < 4; i++)
        {
            byte[] single = HeifContainerCodec.EncodeHeic(rawColors[i], 16, 16, quality: 100);
            Assert.IsTrue(IsoBmffContainer.TryParse(single, out IsoBmffParsedItem? parsed));
            tileStreams.Add(parsed!.PrimaryBitstream);
            hvcC ??= parsed.CodecConfig;
        }

        byte[] gridHeif = IsoBmffContainer.BuildGridContainer(
            "heic", "mif1", "hvc1", "hvcC", hvcC!,
            rows: 2, cols: 2, tileWidth: 16, tileHeight: 16, outputWidth: 32, outputHeight: 32,
            tileStreams);

        // Act
        bool ok = ImageCodec.TryDecode(gridHeif, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? img, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(img);
        Assert.AreEqual(32, img.Width);
        Assert.AreEqual(32, img.Height);
        int tr = ((4 * 32) + 24) * 4;
        Assert.IsTrue(img.RgbaPixels[tr + 1] > img.RgbaPixels[tr] + 80);
    }

    /// <summary>驗證 IsoBmffGridHelper clap 乾淨孔徑裁切正確裁剪輸出邊界並保留目標區域像素。</summary>
    [TestMethod]
    public void Given_IsoBmffCleanAperture_When_ApplyingPostTransforms_Then_CropsExpectedRegion()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(8, 8);
        var clap = new IsoBmffCleanAperture(4, 4, -2, -2);
        int w = 8, h = 8;

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap, rotDeg: 0, mirrorAxis: null);

        // Assert
        Assert.AreEqual(4, w);
        Assert.AreEqual(4, h);
        Assert.IsTrue(res[0] > 180 && res[1] < 80);
    }

    /// <summary>驗證 IsoBmffGridHelper irot=90 (逆時針 90 度) 交換寬高並正確重定位像素。</summary>
    [TestMethod]
    public void Given_IsoBmffRotation90_When_ApplyingPostTransforms_Then_RotatesCounterClockwise90Degrees()
    {
        // Arrange
        int w = 2, h = 1;
        byte[] src = [255, 0, 0, 255, 0, 0, 255, 255];

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap: null, rotDeg: 90, mirrorAxis: null);

        // Assert
        Assert.AreEqual(1, w);
        Assert.AreEqual(2, h);
        Assert.AreEqual(255, res[2]); // (1,0) Blue -> (0,0)
        Assert.AreEqual(255, res[4]); // (0,0) Red  -> (0,1)
    }

    /// <summary>驗證 IsoBmffGridHelper irot=180 旋轉像素反轉而不改變寬高。</summary>
    [TestMethod]
    public void Given_IsoBmffRotation180_When_ApplyingPostTransforms_Then_FlipsBothAxes()
    {
        // Arrange
        int w = 2, h = 1;
        byte[] src = [255, 0, 0, 255, 0, 255, 0, 255];

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap: null, rotDeg: 180, mirrorAxis: null);

        // Assert
        Assert.AreEqual(2, w);
        Assert.AreEqual(1, h);
        Assert.AreEqual(255, res[1]); // Green first
        Assert.AreEqual(255, res[4]); // Red second
    }

    /// <summary>驗證 IsoBmffGridHelper irot=270 交換寬高並順時針 90 度定位像素。</summary>
    [TestMethod]
    public void Given_IsoBmffRotation270_When_ApplyingPostTransforms_Then_RotatesClockwise90Degrees()
    {
        // Arrange
        int w = 2, h = 1;
        byte[] src = [255, 0, 0, 255, 0, 0, 255, 255];

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap: null, rotDeg: 270, mirrorAxis: null);

        // Assert
        Assert.AreEqual(1, w);
        Assert.AreEqual(2, h);
        Assert.AreEqual(255, res[0]); // Red first
        Assert.AreEqual(255, res[6]); // Blue second
    }

    /// <summary>驗證 IsoBmffGridHelper imir=0 執行垂直上下翻轉。</summary>
    [TestMethod]
    public void Given_IsoBmffMirrorVertical_When_ApplyingPostTransforms_Then_FlipsRowsVertically()
    {
        // Arrange
        int w = 1, h = 2;
        byte[] src = [255, 0, 0, 255, 0, 255, 0, 255];

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap: null, rotDeg: 0, mirrorAxis: 0);

        // Assert
        Assert.AreEqual(255, res[1]);
        Assert.AreEqual(255, res[4]);
    }

    /// <summary>驗證 IsoBmffGridHelper imir=1 執行水平左右鏡射。</summary>
    [TestMethod]
    public void Given_IsoBmffMirrorHorizontal_When_ApplyingPostTransforms_Then_FlipsColumnsHorizontally()
    {
        // Arrange
        int w = 2, h = 1;
        byte[] src = [255, 0, 0, 255, 0, 0, 255, 255];

        // Act
        byte[] res = IsoBmffGridHelper.ApplyPostTransforms(src, ref w, ref h, clap: null, rotDeg: 0, mirrorAxis: 1);

        // Assert
        Assert.AreEqual(255, res[2]);
        Assert.AreEqual(255, res[4]);
    }

    /// <summary>驗證標準 AV1 4:2:0 OBU 串流可透過 Av1DecoderSession 純軟體解碼並還原影像。</summary>
    [TestMethod]
    public void Given_ExternalSpecAv1Stream420_When_DecodingAvif_Then_DecodesViaAv1DecoderSession()
    {
        // Arrange
        byte[] src = CreateSolidRgba(16, 16, 60, 170, 220);
        byte[] avif = AvifContainerCodec.EncodeAvif(src, 16, 16, quality: 90);

        // Act
        bool ok = NextGenImageCodec.TryDecodeAvif(avif, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(16, img.Width);
        int center = ((8 * 16) + 8) * 4;
        Assert.IsTrue(img.RgbaPixels[center + 2] > img.RgbaPixels[center] + 80);
    }

    /// <summary>驗證標準 HEVC 4:2:0 H.265 IDR 容器可透過 Morion.Graphics.Codecs.Hevc 外掛解碼。</summary>
    [TestMethod]
    public void Given_SpecHevcContainer_When_DecodingHeif_Then_DecodesViaHevcPlugin()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(16, 16);
        byte[] heic = HeifContainerCodec.EncodeHeic(src, 16, 16, quality: 85);

        // Act
        bool ok = NextGenImageCodec.TryDecodeHeif(heic, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(16, img.Width);
        Assert.AreEqual(16, img.Height);
    }

    /// <summary>驗證無效的 AV1 OBU 位元組於 Av1DecoderSession 安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidAv1SpecPayload_When_DecodingSpecBitstreams_Then_ReturnsFalseGracefully()
    {
        // Arrange
        byte[] garbage = [0x01, 0x02, 0x03, 0x04, 0x05];
        using var session = new Av1DecoderSession();

        // Act
        bool av1Ok = session.TryDecodeObuStream(garbage, out _);

        // Assert
        Assert.IsFalse(av1Ok);
    }

    /// <summary>驗證無效的 HEVC NALU 位元組於 HevcDecoderSession 安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidHevcSpecPayload_When_DecodingSpecIdr_Then_ReturnsFalseGracefully()
    {
        // Arrange
        byte[] garbage = [0x01, 0x02, 0x03, 0x04, 0x05];
        using var session = new HevcDecoderSession();

        // Act
        bool hevcOk = session.TryDecodeAccessUnit(garbage, out _);

        // Assert
        Assert.IsFalse(hevcOk);
    }

    /// <summary>驗證 JPEG XL 規格合規 VarDCT 有損（Quality=85）裸碼流可完成編解碼並保留色彩分布。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodedAndDecodedAsJxlVarDctLossyRaw_Then_RestoresRecognizableImage()
    {
        // Arrange
        byte[] src = CreateQuadrantPattern(16, 16);
        byte[] jxl = NextGenImageCodec.EncodeJxl(src, 16, 16, wrapContainer: false, quality: 85);

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(jxl, out RgbaImage? img);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(img);
        Assert.AreEqual(16, img.Width);
        Assert.AreEqual(16, img.Height);
        int tl = ((4 * 16) + 4) * 4;
        int br = ((12 * 16) + 12) * 4;
        Assert.IsTrue(img.RgbaPixels[tl] > img.RgbaPixels[tl + 2] + 50);
        Assert.IsTrue(img.RgbaPixels[br] > 140 && img.RgbaPixels[br + 1] > 140);
    }

    /// <summary>驗證 JPEG XL 規格合規 VarDCT（Quality=85）封裝於 ISOBMFF 容器可透過 ImageCodec 完成純軟體編解碼往返。</summary>
    [TestMethod]
    public void Given_RgbaImage_When_EncodedViaImageCodecJxlVarDctContainer_Then_RoundTripsCleanly()
    {
        // Arrange
        var imgIn = new RgbaImage(16, 16, CreateSolidRgba(16, 16, 40, 180, 90), hasNonOpaqueAlpha: false);
        byte[] jxl = ImageCodec.EncodeJxl(imgIn, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85), out _);

        // Act
        bool ok = ImageCodec.TryDecode(jxl, new CodecOptions(HardwareCodecMode.SoftwareOnly), out RgbaImage? imgOut, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(imgOut);
        Assert.AreEqual(16, imgOut.Width);
        Assert.IsTrue(imgOut.RgbaPixels[1] > imgOut.RgbaPixels[0] + 50);
    }

    /// <summary>驗證截斷的 JXL 碼流於 TryDecodeJxl 安全回傳 false 而不崩潰。</summary>
    [TestMethod]
    public void Given_TruncatedJxlBytes_When_DecodingJxl_Then_ReturnsFalseGracefully()
    {
        // Arrange
        byte[] bad = [0xFF, 0x0A, 0x00, 0x10];

        // Act
        bool ok = NextGenImageCodec.TryDecodeJxl(bad, out RgbaImage? img);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }
}
